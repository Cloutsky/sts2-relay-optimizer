using System.Reflection;
using HarmonyLib;
using MegaCrit.Sts2.Core.CardSelection;
using MegaCrit.Sts2.Core.Commands;
using MegaCrit.Sts2.Core.Context;
using MegaCrit.Sts2.Core.Entities.Cards;
using MegaCrit.Sts2.Core.Entities.Players;
using MegaCrit.Sts2.Core.Events;
using MegaCrit.Sts2.Core.Extensions;
using MegaCrit.Sts2.Core.Factories;
using MegaCrit.Sts2.Core.GameActions.Multiplayer;
using MegaCrit.Sts2.Core.Models;
using MegaCrit.Sts2.Core.Models.Events;
using MegaCrit.Sts2.Core.Models.Relics;
using MegaCrit.Sts2.Core.Nodes.Screens.CardSelection;
using MegaCrit.Sts2.Core.Nodes.Screens.Overlays;
using MegaCrit.Sts2.Core.Random;
using MegaCrit.Sts2.Core.Runs;
using MegaCrit.Sts2.Core.Saves.Runs;

namespace Sts2RelayOptimizer;

internal static partial class RelayPendingEventChoice
{
    internal const string RelicCapability = "sts2_relay_optimizer_pending_ancient_relic_choice-1";
    private const string AncientRelicCallback = "AncientRelic";
    internal sealed record RelicChoice(string Id, int Slot, string[][]? Offers);

    private static readonly HashSet<Type> SelectOnObtain =
    [
        typeof(Astrolabe), typeof(BiiigHug), typeof(Claws), typeof(DollysMirror), typeof(ElectricShrymp), typeof(EmptyCage),
        typeof(GnarledHammer), typeof(HeftyTablet), typeof(Kifuda), typeof(LeadPaperweight), typeof(MassiveScroll),
        typeof(NewLeaf), typeof(PaelsGrowth), typeof(PaelsTooth), typeof(Pomander), typeof(PrecariousShears),
        typeof(PreciseScissors), typeof(PreservedFog), typeof(PunchDagger), typeof(RoyalStamp), typeof(ScrollBoxes),
        typeof(SeaGlass), typeof(TriBoomerang), typeof(YummyCookie)
    ];

    internal static bool OpensRewardOffer(RelicModel relic) =>
        relic is CallingBell or Cauldron or GlassEye or Kaleidoscope or LostCoffer or Orrery or SmallCapsule or ToyBox;

    internal static (string Option, RelicChoice Relic)? AncientRewardSource(Player player)
    {
        if (Current.Value is not { Model: AncientEventModel, Relic: { } relic } work ||
            !ReferenceEquals(work.Owner, player) || !OpensRewardOffer(relic) ||
            CaptureRelic(work, player) is not { Slot: >= 0 } acquired)
            return null;
        return (work.Option, acquired);
    }

    internal static bool IsNativeRelicOption(MethodInfo method) =>
        method.DeclaringType?.DeclaringType == typeof(AncientEventModel) &&
        method.Name.Contains("<RelicOption>g__OnChosen", StringComparison.Ordinal);

    private static Work? TrackAncientRelic(EventOption option, Func<Task> action)
    {
        if (option.Relic is not { } relic || !(SelectOnObtain.Contains(relic.GetType()) || OpensRewardOffer(relic)) ||
            !IsNativeRelicOption(action.Method))
            return null;

        var model = RunManager.Instance.EventSynchronizer.Events.OfType<AncientEventModel>()
            .SingleOrDefault(ancient => ancient.CurrentOptions.Contains(option));
        return model == null ? null : new Work(model, option.TextKey, AncientRelicCallback) { Relic = relic };
    }

    private static RelicChoice? CaptureRelic(Work work, Player player)
    {
        if (work.Relic is not { } relic) return null;
        int slot = player.Relics.ToList().FindIndex(owned => ReferenceEquals(owned, relic));
        return new RelicChoice(relic.Id.Entry, slot, work.Generated);
    }

    private static bool ValidCandidates(Snapshot saved)
    {
        if (saved.Candidates == null || (saved.Callback == AncientRelicCallback) != (saved.Relic != null) ||
            saved.Relic is { } relic && (relic.Slot < 0 || string.IsNullOrWhiteSpace(relic.Id)))
        {
            return false;
        }
        if (saved.Screen is Selector.Single or Selector.RewardGrid or Selector.Bundle)
        {
            return saved.Candidates.Length == 0 && (saved.Relic?.Offers ?? saved.Offers) is { Length: > 0 and <= 64 } offers &&
                (saved.Relic == null ? saved.Screen == Selector.RewardGrid : saved.Offers == null) &&
                (saved.Screen == Selector.Bundle || offers.Length == 1) &&
                offers.All(group => group is { Length: > 0 and <= 64 } && group.All(card => !string.IsNullOrEmpty(card))) &&
                (saved.Screen != Selector.Single || offers[0].Length <= 3);
        }
        return saved.Relic?.Offers == null && saved.Offers == null && saved.Candidates.Length > 0 && saved.Candidates.All(slot => slot >= 0) &&
            saved.Candidates.Distinct().Count() == saved.Candidates.Length;
    }

    private static Func<Task> PrepareRelicContinuation(Work work, Player player, EventOption selected, RelicChoice saved)
    {
        RelicModel? relic = player.Relics.ElementAtOrDefault(saved.Slot);
        if (work.Model is not AncientEventModel ancient || selected.Relic?.Id.Entry != saved.Id ||
            relic?.Id.Entry != saved.Id || !SelectOnObtain.Contains(relic.GetType()))
        {
            throw new InvalidDataException("已获得的远古遗物与原选项或存档槽位不一致。");
        }
        work.Relic = relic;
        return async () =>
        {
            // The original RelicOption already inserted the relic and wrote its acquisition history.
            await relic.AfterObtained();
            AccessTools.Method(typeof(AncientEventModel), "Done").Invoke(ancient, null);
        };
    }

    private static void BeginGeneratedChoice(Player player, Selector screen, Func<string[][]> capture, out Work? work)
    {
        work = null;
        if (Current.Value is not { } active || !ReferenceEquals(active.Owner, player) ||
            active.Relic == null && active.Model is not (BrainLeech or RoomFullOfCheese)) return;
        string[][]? savedOffers = active.Restore?.Relic?.Offers ?? active.Restore?.Offers;
        if (active.Restore is { } saved && (saved.Screen != screen || savedOffers == null))
            throw new InvalidDataException("远古遗物的选牌类型与快照不一致。");

        work = active;
        active.Screen = screen;
        active.ChoiceId = active.Restore?.ChoiceId ?? RelayPendingCardReward.NextChoiceId((RunState)player.RunState, player);
        active.Generated = capture();
        if (savedOffers is { } offers &&
            (active.Generated.Length != offers.Length ||
             active.Generated.Where((group, index) => !group.SequenceEqual(offers[index])).Any()))
        {
            throw new InvalidDataException("远古遗物的候选卡牌与快照不一致。");
        }
    }

    private static void BlockGeneratedInput(Work? work)
    {
        if (work is { Restore: not null, Opened: true } && LocalContext.IsMe(work.Owner) &&
            NOverlayStack.Instance?.Peek() is Godot.Control screen)
        {
            RecoveredScreens.GetOrCreateValue(screen);
        }
    }

    [HarmonyPatch(typeof(PlayerChoiceSynchronizer), nameof(PlayerChoiceSynchronizer.ReserveChoiceId))]
    private static class ReuseGeneratedChoiceIdPatch
    {
        private static bool Prefix(Player player, ref uint __result)
        {
            if (Current.Value is not { Restore: { } saved, Generated: not null, Opened: false } work ||
                !ReferenceEquals(work.Owner, player)) return true;

            work.Opened = true;
            __result = saved.ChoiceId;
            return false;
        }
    }

    [HarmonyPatch(typeof(CardSelectCmd), nameof(CardSelectCmd.FromChooseACardScreen))]
    private static class SingleCardPatch
    {
        private static void Prefix(IReadOnlyList<CardModel> cards, Player player, out Work? __state) =>
            BeginGeneratedChoice(player, Selector.Single, () => [PackCards(cards)], out __state);

        private static void Postfix(ref Task<CardModel?> __result, Work? __state)
        {
            if (__state == null) return;
            BlockGeneratedInput(__state);
            TrackGeneratedWait(ref __result, __state);
        }
    }

    [HarmonyPatch(typeof(CardSelectCmd), nameof(CardSelectCmd.FromSimpleGridForRewards))]
    private static class RewardGridPatch
    {
        private static void Prefix(List<CardCreationResult> cards, Player player, out Work? __state) =>
            BeginGeneratedChoice(player, Selector.RewardGrid, () => [PackCards(cards.Select(result => result.Card))], out __state);

        private static void Postfix(ref Task<IEnumerable<CardModel>> __result, Work? __state)
        {
            BlockGeneratedInput(__state);
            if (__state != null) TrackGeneratedWait(ref __result, __state);
        }
    }

    [HarmonyPatch(typeof(CardSelectCmd), nameof(CardSelectCmd.FromChooseABundleScreen))]
    private static class BundlePatch
    {
        private static void Prefix(Player player, ref IReadOnlyList<IReadOnlyList<CardModel>> bundles, out Work? __state)
        {
            if (Current.Value?.Restore?.Relic?.Offers is { } offers && ReferenceEquals(Current.Value.Owner, player))
            {
                bundles = offers.Select(group => (IReadOnlyList<CardModel>)LoadCards(player, group)).ToArray();
            }
            var source = bundles;
            BeginGeneratedChoice(player, Selector.Bundle, () => source.Select(PackCards).ToArray(), out __state);
        }

        private static void Postfix(ref Task<IEnumerable<CardModel>> __result, Work? __state)
        {
            BlockGeneratedInput(__state);
            if (__state != null) TrackGeneratedWait(ref __result, __state);
        }
    }

    private static void TrackGeneratedWait<T>(ref Task<T> task, Work work)
    {
        work.Waiting = !task.IsCompleted;
        task = FinishGeneratedWaitAsync(task, work);
    }

    private static async Task<T> FinishGeneratedWaitAsync<T>(Task<T> task, Work work)
    {
        try
        {
            T result = await task;
            EnsureGeneratedChoiceOwner(work);
            return result;
        }
        finally { work.Waiting = false; }
    }

    private static void EnsureGeneratedChoiceOwner(Work work)
    {
        RunManager manager = RunManager.Instance;
        if (work.Restore != null &&
            (!ReferenceEquals(manager.DebugOnlyGetState(), work.Owner.RunState) ||
             manager.IsCleaningUp || !manager.NetService.IsConnected))
        {
            throw new OperationCanceledException();
        }
    }

    [HarmonyPatch(typeof(PlayerChoiceSynchronizer), nameof(PlayerChoiceSynchronizer.SyncLocalChoice))]
    private static class CheckGeneratedResultOwnerPatch
    {
        private static void Prefix(Player player, uint choiceId)
        {
            if (Current.Value is { Generated: not null } work && choiceId == work.ChoiceId &&
                ReferenceEquals(work.Owner, player))
            {
                EnsureGeneratedChoiceOwner(work);
            }
        }
    }

    private static string[] PackCards(IEnumerable<CardModel> cards) =>
        cards.Select(card => RelayPendingCardReward.Pack(card.ToSerializable())).ToArray();

    private static CardModel[] LoadCards(Player player, string[] cards) => cards
        .Select(value => player.RunState.LoadCard(RelayPendingCardReward.Unpack<SerializableCard>(value), player)).ToArray();

    private static IEnumerable<CardCreationResult> ReadOriginalOffers(Player player, int count, CardCreationOptions options)
    {
        Work? work = Current.Value;
        if (work == null || !ReferenceEquals(work.Owner, player) ||
            (work.Restore?.Relic?.Offers ?? work.Restore?.Offers) is not [var cards])
            return CardFactory.CreateForReward(player, count, options);

        // Sea Glass concatenates three batches. The saved list is already in that final order.
        if (work.RestoredGeneration) return [];
        work.RestoredGeneration = true;
        return LoadCards(player, cards).Select(card => new CardCreationResult(card)).ToArray();
    }

    private static List<IReadOnlyList<CardModel>> ReadOriginalBundles(Player player, Rng rng) =>
        Current.Value?.Restore?.Relic?.Offers != null && ReferenceEquals(Current.Value.Owner, player)
            ? [] : ScrollBoxes.GenerateRandomBundles(player, rng);

    private static List<CardModel> KeepOriginalEnchantOrder(List<CardModel> cards, Rng rng) =>
        Current.Value is { Restore.Relic: not null, Opened: false } || RelayPendingDeckChoice.RestoringShopRelic
            ? cards : cards.UnstableShuffle(rng);

    [HarmonyPatch]
    private static class RestoreGeneratedOffersPatch
    {
        private static IEnumerable<MethodBase> TargetMethods()
        {
            foreach (Type type in new[] { typeof(HeftyTablet), typeof(LeadPaperweight), typeof(MassiveScroll), typeof(SeaGlass),
                         typeof(ScrollBoxes), typeof(RoyalStamp) })
            {
                yield return AccessTools.AsyncMoveNext(AccessTools.Method(type, nameof(RelicModel.AfterObtained)));
            }
            yield return AccessTools.AsyncMoveNext(AccessTools.Method(typeof(BrainLeech), "ShareKnowledge"));
            yield return AccessTools.AsyncMoveNext(AccessTools.Method(typeof(RoomFullOfCheese), "Gorge"));
        }

        private static IEnumerable<CodeInstruction> Transpiler(IEnumerable<CodeInstruction> instructions)
        {
            foreach (CodeInstruction instruction in instructions)
            {
                if (instruction.operand is MethodInfo method)
                {
                    string? replacement = method.DeclaringType == typeof(CardFactory) && method.Name == nameof(CardFactory.CreateForReward)
                        ? nameof(ReadOriginalOffers)
                        : method.DeclaringType == typeof(ScrollBoxes) && method.Name == nameof(ScrollBoxes.GenerateRandomBundles)
                            ? nameof(ReadOriginalBundles)
                            : method.DeclaringType == typeof(ListExtensions) && method.Name == nameof(ListExtensions.UnstableShuffle)
                                ? nameof(KeepOriginalEnchantOrder) : null;
                    if (replacement != null)
                        instruction.operand = AccessTools.Method(typeof(RelayPendingEventChoice), replacement);
                }
                yield return instruction;
            }
        }
    }

    private static IEnumerable<MethodBase> GeneratedScreenControls()
    {
        yield return AccessTools.Method(typeof(NChooseACardSelectionScreen), "SelectHolder");
        yield return AccessTools.Method(typeof(NChooseACardSelectionScreen), "OnSkipButtonReleased");
        yield return AccessTools.Method(typeof(NChooseABundleSelectionScreen), "ConfirmSelection");
        yield return AccessTools.Method(typeof(NChooseABundleSelectionScreen), "OnSkipButtonReleased");
        yield return AccessTools.Method(typeof(NSimpleCardSelectScreen), "CompleteSelection");
    }
}
