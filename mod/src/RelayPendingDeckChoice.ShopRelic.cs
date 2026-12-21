using System.Reflection;
using System.Reflection.Emit;
using System.Text.Json.Serialization;
using HarmonyLib;
using MegaCrit.Sts2.Core.CardSelection;
using MegaCrit.Sts2.Core.Context;
using MegaCrit.Sts2.Core.Entities.Merchant;
using MegaCrit.Sts2.Core.Entities.Players;
using MegaCrit.Sts2.Core.GameActions;
using MegaCrit.Sts2.Core.Models;
using MegaCrit.Sts2.Core.Models.Relics;
using MegaCrit.Sts2.Core.Multiplayer.Game;
using MegaCrit.Sts2.Core.Nodes.Screens.CardSelection;
using MegaCrit.Sts2.Core.Rewards;
using MegaCrit.Sts2.Core.Runs;

namespace Sts2RelayOptimizer;

internal sealed partial class RelayPendingDeckChoice
{
    internal const string ShopRelicCapability = "sts2_relay_optimizer_pending_shop_relic-1";
    internal const string ShopRelicOfferCapability = "sts2_relay_optimizer_pending_shop_relic_offer-1";
    internal sealed record ShopRelicChoice(string Id, int Slot, bool Enchant)
    {
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public RelicOffer? Offer { get; init; }
    }
    internal sealed record RelicOffer(RelayPendingCardReward.RewardGroup Group, bool DisallowSkipping);

    private static bool SupportsShopRelic(RelicModel relic) =>
        relic is DollysMirror or GnarledHammer or Kifuda or PunchDagger or RoyalStamp or Cauldron or Orrery;

    internal static bool HasRelicOffer(Player player) => Find(player, Kind.BuyRelic)?.RelicOffer != null;

    [HarmonyPatch(typeof(RewardsSetSynchronizer), nameof(RewardsSetSynchronizer.BeginRewardsSet))]
    private static class TrackShopRelicOfferPatch
    {
        private static void Prefix(RewardsSet set)
        {
            if (set.Room == null && Find(set.Player, Kind.BuyRelic) is { Relic: Cauldron or Orrery, RelicOffer: null } work)
                work.RelicOffer = set;
        }
    }

    private static Snapshot? CaptureRelicOffer(RunState run, Work work)
    {
        RewardsSet set = work.RelicOffer!;
        if (work.Relic is not { } relic || !RelayPendingCardReward.TryCaptureOfferChoice(run, set, out var choice) ||
            !RelayPendingCardReward.MatchesActiveRewardCount(run, choice == null ? 0 : 1) ||
            !RelayPendingCardReward.MatchesRewardWaits(run, choice == null ? [] : [choice]))
            return null;

        int relicSlot = work.Player.Relics.ToList().FindIndex(owned => owned == relic);
        var active = RelayRewardRestorer.CaptureActiveRewards().SingleOrDefault(player => player.playerId == work.Player.NetId);
        if (relicSlot < 0 || active.activeSets is not [var matching] || matching.id != set.Id)
            return null;
        try
        {
            var group = new RelayPendingCardReward.RewardGroup(work.Player.NetId, set.Id,
                set.Rewards.Select(RelayPendingCardReward.CaptureSlot).ToArray()) { Choice = choice };
            Snapshot saved = new(Kind.BuyRelic, work.Player.NetId, work.Slot, choice?.ChoiceId ?? 0, work.Price!.Value, false, [])
            {
                Relic = new ShopRelicChoice(relic.Id.Entry, relicSlot, false) { Offer = new(group, set.DisallowSkipping) }
            };
            return Valid(saved) ? saved : null;
        }
        catch (Exception error) when (error is InvalidDataException or NotImplementedException) { return null; }
    }

    private static bool ValidRelicOffer(Snapshot saved, RelicOffer offer) =>
        saved.Relic is { Id: "CAULDRON" or "ORRERY", Enchant: false } &&
        offer.Group is { Nested: null } group && group.PlayerId == saved.PlayerId &&
        saved.ChoiceId == (group.Choice?.ChoiceId ?? 0) && RelayRewardRestorer.ValidGroup(group);

    internal static bool RestoringShopRelic => _starting?._snapshot.Operation == Kind.BuyRelic;

    private static bool IsRestoringRelicPurchase(MerchantEntry entry) =>
        _starting is { _snapshot.Operation: Kind.BuyRelic } restore &&
        ReferenceEquals(entry.Player.RunState, restore._run) && entry.Player.NetId == restore._snapshot.PlayerId &&
        entry.Id == (uint)restore._snapshot.Slot;

    [HarmonyPatch(typeof(MerchantRelicEntry), "OnTryPurchaseInternal")]
    private static class ResumePaidRelicPatch
    {
        private static bool Prefix(MerchantRelicEntry __instance, ref Task<(bool, int)> __result)
        {
            if (!IsRestoringRelicPurchase(__instance)) return true;
            var restore = _starting!;
            Work work = Find(__instance.Player, Kind.BuyRelic)
                ?? throw new InvalidDataException("未接回商店遗物的交易。");
            work.Relic = __instance.Player.Relics[restore._snapshot.Relic!.Slot];
            work.Price = restore._snapshot.Price;
            if (restore._snapshot.Relic!.Offer is { } offer)
            {
                var group = offer.Group;
                Task pending = RelayNestedRewards.OpenSavedOffer(work.Player, group.SetId, offer.DisallowSkipping,
                    group.Slots, group.Choice, set => work.RelicOffer = set);
                restore._opened = true;
                __result = CompletePaidOfferAsync(pending, restore._snapshot.Price);
            }
            else
            {
                __result = CompletePaidRelicAsync(work.Relic, restore._snapshot.Price);
            }
            return false;
        }
    }

    private static async Task<(bool, int)> CompletePaidOfferAsync(Task pending, int price)
    {
        await pending;
        return (true, price);
    }

    private static async Task<(bool, int)> CompletePaidRelicAsync(RelicModel existing, int price)
    {
        await existing.AfterObtained();
        return (true, price);
    }

    private static int RecordRelicPrice(MerchantEntry entry)
    {
        int price = entry.Cost;
        if (Find(entry.Player, Kind.BuyRelic) is { Price: null } work)
            work.Price = price;
        return price;
    }

    [HarmonyPatch]
    private static class RecordRelicPricePatch
    {
        private static MethodBase TargetMethod() =>
            AccessTools.AsyncMoveNext(AccessTools.Method(typeof(MerchantRelicEntry), "OnTryPurchaseInternal"));

        private static IEnumerable<CodeInstruction> Transpiler(IEnumerable<CodeInstruction> instructions)
        {
            MethodInfo getter = AccessTools.PropertyGetter(typeof(MerchantEntry), nameof(MerchantEntry.Cost));
            foreach (CodeInstruction instruction in instructions)
            {
                if (instruction.Calls(getter))
                {
                    instruction.opcode = OpCodes.Call;
                    instruction.operand = AccessTools.Method(typeof(RelayPendingDeckChoice), nameof(RecordRelicPrice));
                }
                yield return instruction;
            }
        }
    }

    internal static bool AttachShopRelic(Player player, CardSelectorPrefs prefs, IEnumerable<CardModel> candidates,
        EnchantmentModel? enchantment, int amount, ref Task<IEnumerable<CardModel>> result,
        out Func<Task<IEnumerable<CardModel>>, Task<IEnumerable<CardModel>>>? track)
    {
        track = null;
        if (Find(player, Kind.BuyRelic) is not { } work) return true;
        work.Enchant = enchantment != null;
        work.Cancelable = prefs.Cancelable;
        track = task => ObserveShopRelicChoiceAsync(work, task);
        if (_starting is { _snapshot.Relic: { } saved, _opened: false } restore &&
            restore._snapshot.PlayerId == player.NetId && restore._snapshot.Slot == work.Slot)
        {
            if (saved.Enchant != work.Enchant) throw new InvalidDataException("商店遗物的原选牌类型不一致。");
            work.ChoiceId = restore._snapshot.ChoiceId;
            work.Candidates = restore._snapshot.Candidates.Select(slot => player.Deck.Cards[slot]).ToArray();
            result = restore.ResumeRelicChoiceAsync(work, prefs, enchantment, amount);
            return false;
        }
        work.ChoiceId = RelayPendingCardReward.NextChoiceId((RunState)player.RunState, player);
        work.Candidates = candidates.ToArray();
        return true;
    }

    private static async Task<IEnumerable<CardModel>> ObserveShopRelicChoiceAsync(Work work, Task<IEnumerable<CardModel>> task)
    {
        work.LocalWaiting = LocalContext.IsMe(work.Player) && !task.IsCompleted;
        try { return await task; }
        finally { work.LocalWaiting = false; }
    }

    private async Task<IEnumerable<CardModel>> ResumeRelicChoiceAsync(Work work, CardSelectorPrefs prefs,
        EnchantmentModel? enchantment, int amount)
    {
        RunManager manager = RunManager.Instance;
        var synchronizer = manager.PlayerChoiceSynchronizer;
        Task<IEnumerable<CardModel>> pending;
        if (enchantment == null)
        {
            pending = OpenDeckChoice(work.Player, false, work.Candidates, prefs);
        }
        else
        {
            var screen = NDeckEnchantSelectScreen.ShowScreen(work.Candidates, enchantment, amount, prefs);
            RestoredScreens.Add(screen, new object());
            pending = screen.CardsSelected();
        }
        _opened = true;
        IEnumerable<CardModel> selected = await pending;
        if (!ReferenceEquals(manager.DebugOnlyGetState(), _run) || manager.IsCleaningUp ||
            !ReferenceEquals(manager.PlayerChoiceSynchronizer, synchronizer) || !manager.NetService.IsConnected)
        {
            throw new OperationCanceledException();
        }
        synchronizer.SyncLocalChoice(work.Player, work.ChoiceId!.Value, PlayerChoiceResult.FromMutableDeckCards(selected));
        return selected;
    }
}
