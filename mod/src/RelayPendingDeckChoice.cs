using System.Collections;
using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Text.Json.Serialization;
using HarmonyLib;
using MegaCrit.Sts2.Core.Assets;
using MegaCrit.Sts2.Core.CardSelection;
using MegaCrit.Sts2.Core.Commands;
using MegaCrit.Sts2.Core.Context;
using MegaCrit.Sts2.Core.Entities.Cards;
using MegaCrit.Sts2.Core.Entities.Merchant;
using MegaCrit.Sts2.Core.Entities.Players;
using MegaCrit.Sts2.Core.Entities.RestSite;
using MegaCrit.Sts2.Core.GameActions;
using MegaCrit.Sts2.Core.GameActions.Multiplayer;
using MegaCrit.Sts2.Core.Helpers;
using MegaCrit.Sts2.Core.Models;
using MegaCrit.Sts2.Core.Multiplayer.Game;
using MegaCrit.Sts2.Core.Nodes;
using MegaCrit.Sts2.Core.Nodes.Rooms;
using MegaCrit.Sts2.Core.Nodes.Screens.CardSelection;
using MegaCrit.Sts2.Core.Nodes.Screens.Overlays;
using MegaCrit.Sts2.Core.Rewards;
using MegaCrit.Sts2.Core.Rooms;
using MegaCrit.Sts2.Core.Runs;
using MegaCrit.Sts2.Core.Saves.Runs;

namespace Sts2RelayOptimizer;

internal sealed partial class RelayPendingDeckChoice
{
    internal const string Capability = "sts2_relay_optimizer_pending_deck_choice-1";
    internal const string StateKey = "sts2_relay_optimizer.pending_deck_choice";
    internal enum Kind { Unsupported, Remove, Smith, BuyRelic }
    internal sealed record Snapshot(Kind Operation, ulong PlayerId, int Slot, uint ChoiceId, int Price,
        bool Cancelable, int[] Candidates)
    {
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public ShopRelicChoice? Relic { get; init; }
    }
    private sealed class Work(Player player, Kind operation, int slot, List<Work> owner)
    {
        internal Player Player { get; } = player;
        internal Kind Operation { get; } = operation;
        internal int Slot { get; } = slot;
        internal List<Work> Owner { get; } = owner;
        internal uint? ChoiceId;
        internal int? Price;
        internal bool Cancelable;
        internal bool LocalWaiting;
        internal bool DeferredDisconnect;
        internal bool Releasing;
        internal CardModel[] Candidates = [];
        internal RelicModel? Relic;
        internal bool Enchant;
        internal RewardsSet? RelicOffer;
    }

    private static readonly ConditionalWeakTable<RunState, List<Work>> Active = new();
    private static readonly ConditionalWeakTable<Godot.Control, object> RestoredScreens = new();
    private static RelayPendingDeckChoice? _loading;
    private static RelayPendingDeckChoice? _starting;
    private readonly RunState _run;
    private readonly Snapshot _snapshot;
    private bool _opened;

    private RelayPendingDeckChoice(RunState run, Snapshot snapshot)
    {
        _run = run;
        _snapshot = snapshot;
    }

    private static Work? Find(Player player, Kind kind) =>
        player.RunState is RunState run && Active.TryGetValue(run, out var works)
            ? works.LastOrDefault(work => ReferenceEquals(work.Player, player) && work.Operation == kind)
            : null;

    private static Work? Track(Player player, Kind operation, int slot)
    {
        if (player.RunState is not RunState run)
        {
            return null;
        }
        var list = Active.GetOrCreateValue(run);
        Work work = new(player, operation, slot, list);
        list.Add(work);
        return work;
    }

    private static async Task<bool> FinishAsync(Task<bool> task, Work work)
    {
        try { return await task; }
        finally { work.Owner.Remove(work); }
    }

    internal static bool HasActiveOperation() => RunManager.Instance.DebugOnlyGetState() is { } run &&
        Active.TryGetValue(run, out var works) && works.Count != 0;

    internal static Snapshot? Capture()
    {
        RunManager manager = RunManager.Instance;
        if (manager.DebugOnlyGetState() is not { CurrentRoomCount: 1 } run ||
            !Active.TryGetValue(run, out var works) || works is not [var work] ||
            work.Operation == Kind.Unsupported ||
            (work.Operation == Kind.Smith ? run.CurrentRoom is not RestSiteRoom : run.CurrentRoom is not MerchantRoom) ||
            work.Operation != Kind.Smith && work.Price == null)
            return null;
        if (work.RelicOffer != null) return CaptureRelicOffer(run, work);
        if (work.ChoiceId is not uint choice || choice == uint.MaxValue ||
            RelayPendingCardReward.NextChoiceId(run, work.Player) != choice + 1 ||
            AccessTools.Field(typeof(PlayerChoiceSynchronizer), "_receivedChoices")
                .GetValue(manager.PlayerChoiceSynchronizer) is not IList waiting)
        {
            return null;
        }
        ulong id = work.Player.NetId;
        if (LocalContext.IsMe(work.Player)
            ? waiting.Count != 0 || !work.LocalWaiting
            : waiting.Count != 1 || !RelayPendingCardReward.MatchesWait(waiting[0]!, id, choice))
        {
            return null;
        }
        int[] candidates = CandidateSlots(work.Player.Deck.Cards, work.Candidates);
        Snapshot snapshot = new(work.Operation, id, work.Slot, choice, work.Price ?? 0, work.Cancelable, candidates)
        {
            Relic = work.Relic is { } relic ? new ShopRelicChoice(relic.Id.Entry,
                work.Player.Relics.ToList().FindIndex(owned => ReferenceEquals(owned, relic)), work.Enchant) : null
        };
        return Valid(snapshot) ? snapshot : null;
    }

    internal static int[] CandidateSlots<T>(IReadOnlyList<T> deck, IEnumerable<T> candidates) where T : class
    {
        List<T> cards = deck.ToList();
        return candidates.Select(candidate => cards.FindIndex(card => ReferenceEquals(card, candidate))).ToArray();
    }

    internal static bool Valid(Snapshot snapshot) => snapshot.Operation is Kind.Remove or Kind.Smith or Kind.BuyRelic &&
        snapshot.PlayerId != 0 && snapshot.Slot >= 0 && snapshot.ChoiceId < uint.MaxValue &&
        snapshot.Price >= 0 && (snapshot.Operation != Kind.Smith || snapshot.Price == 0) &&
        (snapshot.Operation == Kind.BuyRelic ? snapshot.Relic is { Slot: >= 0, Id.Length: > 0 } : snapshot.Relic == null) &&
        (snapshot.Relic?.Offer is { } offer
            ? snapshot.Candidates is { Length: 0 } && ValidRelicOffer(snapshot, offer)
            : snapshot.Candidates is { Length: > 0 } && snapshot.Candidates.All(slot => slot >= 0) &&
              snapshot.Candidates.Distinct().Count() == snapshot.Candidates.Length);

    internal static string Encode(Snapshot snapshot) => JsonSerializer.Serialize(snapshot);

    internal static RelayPendingDeckChoice? Prepare(RunState run, SerializableRoom? room)
    {
        if (room?.EncounterState.Remove(StateKey, out string? data) != true)
        {
            return null;
        }
        Snapshot? snapshot = JsonSerializer.Deserialize<Snapshot>(data!);
        if (snapshot == null || !Valid(snapshot) ||
            room.RoomType != (snapshot.Operation == Kind.Smith ? RoomType.RestSite : RoomType.Shop))
        {
            throw new InvalidDataException("待确认的删牌或升级快照无效。");
        }
        return _loading = new RelayPendingDeckChoice(run, snapshot);
    }

    internal void FinishLoading()
    {
        if (ReferenceEquals(_loading, this))
        {
            _loading = null;
        }
    }

    internal void Start()
    {
        Player player = _run.GetPlayer(_snapshot.PlayerId)
            ?? throw new InvalidDataException("待确认选择缺少本机玩家。");
        if (!LocalContext.IsMe(player) || _snapshot.Candidates.Any(slot => slot >= player.Deck.Cards.Count))
        {
            throw new InvalidDataException("待确认选择与本机牌组不一致。");
        }
        if (_snapshot.Operation == Kind.Smith &&
            RunManager.Instance.RestSiteSynchronizer.GetOptionsForPlayer(player)
                .ElementAtOrDefault(_snapshot.Slot) is not SmithRestSiteOption)
        {
            throw new InvalidDataException("待确认的升级槽位已不可用。");
        }
        _starting = this;
        try
        {
            TaskHelper.RunSafely(_snapshot.Operation != Kind.Smith ? ResumePurchaseAsync(player) :
                (Task)AccessTools.Method(typeof(RestSiteSynchronizer), "ChooseOption")
                    .Invoke(RunManager.Instance.RestSiteSynchronizer, [player, _snapshot.Slot])!);
        }
        finally
        {
            _starting = null;
        }
        if (!_opened)
        {
            throw new InvalidDataException("没有接回房主正在等待的选择。");
        }
    }

    private async Task ResumePurchaseAsync(Player player)
    {
        MerchantSynchronizer synchronizer = RunManager.Instance.MerchantSynchronizer;
        MerchantInventory inventory = synchronizer.GetInventoryFor(player);
        MerchantEntry? entry = _snapshot.Operation == Kind.Remove ? inventory.CardRemovalEntry :
            inventory.RelicEntries.FirstOrDefault(candidate => candidate.Id == (uint)_snapshot.Slot);
        if (entry == null || entry.Id != (uint)_snapshot.Slot || entry is MerchantCardRemovalEntry { Used: true } ||
            _snapshot.Relic is { } saved && (entry is not MerchantRelicEntry { Model: { } stock } || stock.Id.Entry != saved.Id ||
                player.Relics.ElementAtOrDefault(saved.Slot)?.Id.Entry != saved.Id) || !inventory.TryBeginPurchase())
        {
            throw new InvalidDataException("待确认的删牌槽位已不可用。");
        }
        try
        {
            var map = RunManager.Instance.MapSelectionSynchronizer;
            if (map.GetVote(player) != null)
            {
                throw new InvalidDataException("待确认的删牌与地图投票不一致。");
            }
            using IDisposable voteHold = await map.HoldLocalVote()
                ?? throw new InvalidDataException("已开始移动，无法恢复删牌。");
            // PurchaseEntry applies the result without rebroadcasting the already received purchase request.
            await (Task)AccessTools.Method(typeof(MerchantSynchronizer), "PurchaseEntry")
                .Invoke(synchronizer, [player, (uint)_snapshot.Slot])!;
        }
        finally
        {
            inventory.EndPurchase();
        }
    }

    private async Task<IEnumerable<CardModel>> ShowPendingChoiceAsync(Work work, CardSelectorPrefs prefs)
    {
        RunManager manager = RunManager.Instance;
        PlayerChoiceSynchronizer synchronizer = manager.PlayerChoiceSynchronizer;
        IReadOnlyList<CardModel> deck = work.Player.Deck.Cards;
        work.Candidates = _snapshot.Candidates.Select(slot => deck[slot]).ToArray();
        work.ChoiceId = _snapshot.ChoiceId;
        work.Cancelable = _snapshot.Cancelable;
        prefs = new CardSelectorPrefs(prefs.Prompt, 1)
        {
            Cancelable = _snapshot.Cancelable,
            RequireManualConfirmation = true
        };
        work.LocalWaiting = true;
        Task<IEnumerable<CardModel>> pending = OpenDeckChoice(work.Player, work.Operation == Kind.Smith, work.Candidates, prefs);
        _opened = true;
        IEnumerable<CardModel> result;
        try { result = await pending; }
        finally { work.LocalWaiting = false; }
        if (!ReferenceEquals(manager.DebugOnlyGetState(), _run) || manager.IsCleaningUp ||
            !ReferenceEquals(manager.PlayerChoiceSynchronizer, synchronizer) || !manager.NetService.IsConnected)
        {
            throw new OperationCanceledException();
        }
        synchronizer.SyncLocalChoice(work.Player, _snapshot.ChoiceId,
            PlayerChoiceResult.FromMutableDeckCards(result));
        return result;
    }

    internal static Task<IEnumerable<CardModel>> OpenDeckChoice(Player player, bool upgrade,
        IReadOnlyList<CardModel> candidates, CardSelectorPrefs prefs)
    {
        if (upgrade)
        {
            var screen = NDeckUpgradeSelectScreen.ShowScreen(candidates, prefs, player.RunState);
            RestoredScreens.Add(screen, new object());
            return screen.CardsSelected();
        }
        var removal = NDeckCardSelectScreen.Create(candidates, prefs);
        RestoredScreens.Add(removal, new object());
        (NOverlayStack.Instance ?? throw new InvalidDataException("无法打开删牌界面。")).Push(removal);
        return removal.CardsSelected();
    }

    private static bool AttachChoice(Player player, CardSelectorPrefs prefs, Kind kind, IEnumerable<CardModel> candidates,
        ref Task<IEnumerable<CardModel>> result)
    {
        if (Find(player, kind) is not { } work || !prefs.RequireManualConfirmation || prefs.MaxSelect != 1)
        {
            return true;
        }
        if (_starting is { } restore && ReferenceEquals(restore._run, player.RunState) &&
            restore._snapshot.Operation == kind && restore._snapshot.PlayerId == player.NetId && restore._snapshot.Slot == work.Slot)
        {
            result = restore.ShowPendingChoiceAsync(work, prefs);
            return false;
        }
        work.Candidates = candidates.ToArray();
        work.ChoiceId = RelayPendingCardReward.NextChoiceId((RunState)player.RunState, player);
        work.Cancelable = prefs.Cancelable;
        return true;
    }

    [HarmonyPatch(typeof(CardSelectCmd), nameof(CardSelectCmd.FromDeckForRemoval))]
    private static class RemovalChoicePatch
    {
        private static bool Prefix(Player player, CardSelectorPrefs prefs, Func<CardModel, bool>? filter,
            ref Task<IEnumerable<CardModel>> __result, out RelayPendingCardReward.DeckWait? __state)
        {
            var candidates = player.Deck.Cards
                .Where(card => card.IsRemovable && (filter?.Invoke(card) ?? true))
                .OrderBy(card => card.Type == CardType.Curse ? 0 : 1);
            return RelayPendingCardReward.AttachDeckChoice(player, false, prefs, candidates, ref __result, out __state) &&
                AttachChoice(player, prefs, Kind.Remove, candidates, ref __result);
        }

        private static void Postfix(ref Task<IEnumerable<CardModel>> __result, RelayPendingCardReward.DeckWait? __state) =>
            RelayPendingCardReward.ObserveDeckWait(ref __result, __state);
    }

    [HarmonyPatch(typeof(CardSelectCmd), nameof(CardSelectCmd.FromDeckForUpgrade))]
    private static class SmithChoicePatch
    {
        private static bool Prefix(Player player, CardSelectorPrefs prefs, ref Task<IEnumerable<CardModel>> __result,
            out RelayPendingCardReward.DeckWait? __state)
        {
            var candidates = player.Deck.Cards.Where(card => card.IsUpgradable);
            return RelayPendingCardReward.AttachDeckChoice(player, true, prefs, candidates, ref __result, out __state) &&
                AttachChoice(player, prefs, Kind.Smith, candidates, ref __result);
        }

        private static void Postfix(ref Task<IEnumerable<CardModel>> __result, RelayPendingCardReward.DeckWait? __state) =>
            RelayPendingCardReward.ObserveDeckWait(ref __result, __state);
    }

    [HarmonyPatch(typeof(MerchantEntry), nameof(MerchantEntry.OnTryPurchaseUnsynchronized))]
    private static class TrackMerchantPatch
    {
        private static void Prefix(MerchantEntry __instance, bool ignoreCost, out Work? __state)
        {
            __state = null;
            if (__instance.Player.RunState.CurrentRoom is not MerchantRoom) return;
            RelicModel? relic = (__instance as MerchantRelicEntry)?.Model;
            Kind operation = ignoreCost ? Kind.Unsupported : __instance is MerchantCardRemovalEntry ? Kind.Remove :
                relic != null && SupportsShopRelic(relic) ? Kind.BuyRelic : Kind.Unsupported;
            __state = Track(__instance.Player, operation, (int?)__instance.Id ?? -1);
            if (__state != null && operation == Kind.BuyRelic)
                __state.Relic = relic;
        }
        private static void Postfix(ref Task<bool> __result, Work? __state)
        {
            if (__state != null) __result = FinishAsync(__result, __state);
        }
    }

    [HarmonyPatch(typeof(RestSiteSynchronizer), "ChooseOption")]
    private static class TrackRestSitePatch
    {
        private static void Prefix(RestSiteSynchronizer __instance, Player player, int optionIndex, out Work? __state) =>
            __state = Track(player,
                __instance.GetOptionsForPlayer(player).ElementAtOrDefault(optionIndex) is SmithRestSiteOption
                    ? Kind.Smith : Kind.Unsupported, optionIndex);

        private static void Postfix(ref Task<bool> __result, Work? __state)
        {
            if (__state != null) __result = FinishAsync(__result, __state);
        }
    }

    private static bool IsRestoringRemoval(MerchantEntry entry) =>
        _starting is { _snapshot.Operation: Kind.Remove } restore && ReferenceEquals(restore._run, entry.Player.RunState) &&
        restore._snapshot.PlayerId == entry.Player.NetId && entry.Id == (uint)restore._snapshot.Slot;

    [HarmonyPatch(typeof(MerchantEntry), nameof(MerchantEntry.EnoughGold), MethodType.Getter)]
    private static class SkipSecondAffordabilityCheckPatch
    {
        private static bool Prefix(MerchantEntry __instance, ref bool __result)
        {
            if (!IsRestoringRemoval(__instance) && !IsRestoringRelicPurchase(__instance)) return true;
            __result = true;
            return false;
        }
    }

    private static int ReadRemovalPrice(MerchantEntry entry)
    {
        int price = IsRestoringRemoval(entry) ? _starting!._snapshot.Price : entry.Cost;
        if (Find(entry.Player, Kind.Remove) is { } work)
        {
            work.Price = price;
        }
        return price;
    }

    [HarmonyPatch]
    private static class CaptureRemovalPricePatch
    {
        private static MethodBase TargetMethod() =>
            AccessTools.AsyncMoveNext(AccessTools.Method(typeof(MerchantCardRemovalEntry), "OnTryPurchaseInternal"));

        private static IEnumerable<CodeInstruction> Transpiler(IEnumerable<CodeInstruction> instructions)
        {
            MethodInfo getter = AccessTools.PropertyGetter(typeof(MerchantEntry), nameof(MerchantEntry.Cost));
            foreach (CodeInstruction instruction in instructions)
            {
                if (instruction.Calls(getter))
                {
                    instruction.opcode = OpCodes.Call;
                    instruction.operand = AccessTools.Method(typeof(RelayPendingDeckChoice), nameof(ReadRemovalPrice));
                }
                yield return instruction;
            }
        }
    }

    [HarmonyPatch(typeof(RestSiteSynchronizer), "OnPeerDisconnected")]
    private static class PreserveSmithWaitPatch
    {
        private static bool Prefix(ulong peerId)
        {
            RunManager manager = RunManager.Instance;
            if (!RelayRoomFeatures.CanRecoverRun || manager.IsChangingRooms ||
                manager.DebugOnlyGetState()?.GetPlayer(peerId) is not { } player ||
                Find(player, Kind.Smith) is not { ChoiceId: not null, Releasing: false } work)
            {
                return true;
            }
            work.DeferredDisconnect = true;
            return false;
        }
    }

    [HarmonyPatch]
    private static class ReleaseOfflineChoiceOnExitPatch
    {
        private static IEnumerable<MethodBase> TargetMethods()
        {
            yield return AccessTools.Method(typeof(RestSiteRoom), nameof(RestSiteRoom.Exit));
            yield return AccessTools.Method(typeof(MerchantRoom), nameof(MerchantRoom.Exit));
        }

        private static void Prefix(AbstractRoom __instance, IRunState? runState)
        {
            RunManager manager = RunManager.Instance;
            if (!RelayRoomFeatures.CanRecoverRun || runState is not RunState run ||
                manager.RunLobby is not { } lobby || !Active.TryGetValue(run, out var works))
            {
                return;
            }
            PlayerChoiceSynchronizer synchronizer = manager.PlayerChoiceSynchronizer;
            if (AccessTools.Field(typeof(PlayerChoiceSynchronizer), "_receivedChoices")
                .GetValue(synchronizer) is not IList waiting) return;
            foreach (Work work in works.Where(work => (__instance is RestSiteRoom ? work.Operation == Kind.Smith :
                work.Operation is Kind.Remove or Kind.BuyRelic) &&
                work.ChoiceId.HasValue && !LocalContext.IsMe(work.Player) &&
                !lobby.PlayerIds.Contains(work.Player.NetId)).ToArray())
            {
                uint choiceId = work.ChoiceId!.Value;
                if (work.DeferredDisconnect)
                {
                    work.Releasing = true;
                    AccessTools.Method(typeof(RestSiteSynchronizer), "OnPeerDisconnected")
                        .Invoke(manager.RestSiteSynchronizer, [work.Player.NetId]);
                }
                if (waiting.Cast<object>().Any(wait => RelayPendingCardReward.MatchesWait(wait, work.Player.NetId, choiceId)))
                {
                    // Resolve the abandoned native wait as a cancellation before the room's state is discarded.
                    synchronizer.ReceiveReplayChoice(work.Player, choiceId,
                        PlayerChoiceResult.FromMutableDeckCards(Array.Empty<CardModel>()).ToNetData());
                }
            }
        }
    }

    private static bool IsLoading(IRunState? run, AbstractRoom room) => _loading is { } restore &&
        ReferenceEquals(restore._run, run) &&
        (room is MerchantRoom && restore._snapshot.Operation is Kind.Remove or Kind.BuyRelic ||
         room is RestSiteRoom && restore._snapshot.Operation == Kind.Smith);

    [HarmonyPatch(typeof(RunManager), "EnterRoomInternal")]
    private static class SkipEntryEffectsPatch
    {
        private static void Prefix(RunManager __instance, AbstractRoom room, ref bool isRestoringRoomStackBase)
        {
            if (IsLoading(__instance.DebugOnlyGetState(), room))
            {
                isRestoringRoomStackBase = true;
            }
        }
    }

    [HarmonyPatch]
    private static class RestoreRoomPatch
    {
        private static IEnumerable<MethodBase> TargetMethods()
        {
            yield return AccessTools.Method(typeof(MerchantRoom), nameof(MerchantRoom.EnterInternal));
            yield return AccessTools.Method(typeof(RestSiteRoom), nameof(RestSiteRoom.EnterInternal));
        }
        private static bool Prefix(AbstractRoom __instance, IRunState? runState, ref Task __result)
        {
            if (!IsLoading(runState, __instance)) return true;
            __result = RestoreRoomAsync(__instance, runState!);
            return false;
        }
    }

    private static async Task RestoreRoomAsync(AbstractRoom room, IRunState run)
    {
        if (room is RestSiteRoom restSite)
        {
            RestSiteSynchronizer synchronizer = RunManager.Instance.RestSiteSynchronizer;
            AccessTools.Field(typeof(RestSiteRoom), "_synchronizer").SetValue(restSite, synchronizer);
            synchronizer.BeginRestSite();
            await PreloadManager.LoadRoomRestSite(run.Act, restSite.Options);
            NRun.Instance?.SetCurrentRoom(NRestSiteRoom.Create(restSite, run));
        }
        else
        {
            RunManager.Instance.MerchantSynchronizer.OnMerchantEntered();
            await PreloadManager.LoadRoomMerchantAssets();
            NRun.Instance?.SetCurrentRoom(NStandardMerchantRoom.Create(run.Players));
        }
    }

    [HarmonyPatch]
    private static class WaitForRecoveryPatch
    {
        private static IEnumerable<MethodBase> TargetMethods()
        {
            foreach (Type screen in new[] { typeof(NDeckCardSelectScreen), typeof(NDeckUpgradeSelectScreen), typeof(NDeckEnchantSelectScreen) })
            {
                yield return AccessTools.Method(screen, "CheckIfSelectionComplete");
                yield return AccessTools.Method(screen, "CloseSelection");
            }
        }
        private static bool Prefix(Godot.Control __instance) =>
            !RestoredScreens.TryGetValue(__instance, out _) || !RelayRejoinPause.IsActive;
    }
}
