using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using HarmonyLib;
using MegaCrit.Sts2.Core.Assets;
using MegaCrit.Sts2.Core.Entities.Players;
using MegaCrit.Sts2.Core.Events;
using MegaCrit.Sts2.Core.Localization;
using MegaCrit.Sts2.Core.Models;
using MegaCrit.Sts2.Core.Models.Events;
using MegaCrit.Sts2.Core.Multiplayer.Game;
using MegaCrit.Sts2.Core.Nodes;
using MegaCrit.Sts2.Core.Nodes.Rooms;
using MegaCrit.Sts2.Core.Rooms;
using MegaCrit.Sts2.Core.Runs;
using MegaCrit.Sts2.Core.Saves;
using MegaCrit.Sts2.Core.Saves.Runs;

namespace Sts2RelayOptimizer;

internal static class RelayEventPageResync
{
    internal const string Capability = "sts2_relay_optimizer_event_pages-1";
    internal const string StateKey = "sts2_relay_optimizer.event_page";
    private static readonly JsonSerializerOptions JsonOptions = new() { IncludeFields = true };
    private static readonly ConditionalWeakTable<RunState, Snapshot> Restores = new();
    private static readonly AccessTools.FieldRef<EventModel, bool> CleanupCalled =
        AccessTools.FieldRefAccess<EventModel, bool>("_cleanupCalled");

    internal sealed record Snapshot(string EventId, uint PageIndex, SerializableRng VoteRng, List<PlayerPage> Players)
    {
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public RelayPendingEventChoice.Snapshot[]? PendingChoices { get; init; }
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public RelayEventRewardOffer.Snapshot[]? RewardOffers { get; init; }
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public RelayCrystalSphereRecovery.Marker[]? CrystalBoards { get; init; }
    }
    internal sealed record PlayerPage(RelayEventCombatResync.PlayerState State, string Description,
        string[] Options, bool Initial, bool Finished, bool Cleaned, EventPageData Data);

    internal static bool IsInitial(EventModel model) => !RelaySpecialEventResync.Supports(model.GetType()) && !model.IsFinished &&
        model.Description?.LocEntryKey == model.InitialDescription.LocEntryKey &&
        model.CurrentOptions.Count > 0 &&
        (model.CurrentOptions.All(option => option.TextKey.Contains(".pages.INITIAL.options.", StringComparison.Ordinal)) ||
         model is EndlessConveyor &&
         model.CurrentOptions.Any(option => option.TextKey == "ENDLESS_CONVEYOR.pages.INITIAL.options.OBSERVE_CHEF"));

    internal static string[] GetOptionKeys(EventModel model) => model.CurrentOptions
        .Select(option => RelayEventPageAdapters.OptionKey(model, option)).ToArray();

    internal static bool TryCapture(RunState run, EventRoom room, out Snapshot? snapshot)
    {
        snapshot = null;
        EventSynchronizer sync = RunManager.Instance.EventSynchronizer;
        EventModel[] models = sync.Events.ToArray();
        List<uint?> votes = RelayEventCombatResync.Votes(sync);
        var rewardOffers = RelayEventRewardOffer.Capture();
        var crystalBoards = RelayCrystalSphereRecovery.Capture();
        List<Task> tasks = RelayEventCombatResync.PendingOptions(sync);
        bool crystalStable = crystalBoards != null && !tasks.Any(task => task.IsFaulted || task.IsCanceled) &&
            tasks.Count(task => !task.IsCompleted) <= (RelayCrystalSphereRecovery.HasLocalTask() ? 1 : 0);
        RelayPendingEventChoice.Snapshot[]? pendingChoices = null;
        if (models.Length != run.Players.Count || votes.Count != models.Length ||
            rewardOffers == null && !crystalStable && !RelayPendingEventChoice.TryCapture(run, sync, out pendingChoices) ||
            !RelayEventPageAdapters.Supports(room.CanonicalEvent.GetType()))
        {
            return false;
        }
        var rewards = RelayRewardRestorer.CaptureActiveRewards();
        if (rewards.Count != run.Players.Count ||
            !rewards.SelectMany(player => player.activeSets.Select(set => (player.playerId, set.id))).ToHashSet()
                .SetEquals((rewardOffers ?? []).SelectMany(offer => offer.Nested is { } child
                    ? new[] { (offer.PlayerId, offer.SetId), (offer.PlayerId, child.SetId) } : [(offer.PlayerId, offer.SetId)])))
        {
            return false;
        }
        List<PlayerPage> pages = new(models.Length);
        for (int slot = 0; slot < models.Length; slot++)
        {
            EventModel model = models[slot];
            if (model.Owner?.NetId != run.Players[slot].NetId || model.Id != room.ModelId || model.Description == null)
            {
                return false;
            }
            var pending = pendingChoices?.SingleOrDefault(choice => choice.PlayerId == model.Owner.NetId);
            PlayerPage page = new(RelayEventCombatResync.CapturePlayer(model, votes[slot]),
                model.Description.LocEntryKey, GetOptionKeys(model), IsInitial(model), model.IsFinished,
                CleanupCalled(model), RelayEventPageAdapters.CaptureData(model, pending != null ||
                    rewardOffers?.Any(offer => offer.PlayerId == model.Owner.NetId) == true));
            if ((votes[slot] is uint vote && vote >= page.Options.Length) ||
                !RelayEventPageAdapters.CanRestore(model.GetType(), page))
            {
                return false;
            }
            pages.Add(page);
        }
        snapshot = new Snapshot(room.ModelId.Entry, RelayEventCombatResync.PageIndex(sync),
            RelayEventCombatResync.VoteRng(sync).ToSerializable(), pages)
        {
            PendingChoices = pendingChoices,
            RewardOffers = rewardOffers,
            CrystalBoards = crystalBoards
        };
        return true;
    }

    internal static bool NeedsSnapshot() =>
        RunManager.Instance.EventSynchronizer.Events.Any(model => !IsInitial(model)) ||
        RelayPendingEventChoice.HasSnapshot() || RelayEventRewardOffer.Capture() != null ||
        RelayCrystalSphereRecovery.Capture() != null;

    internal static string Encode(Snapshot snapshot) => JsonSerializer.Serialize(snapshot, JsonOptions);

    internal static Snapshot? ReadSnapshot(SerializableRoom? room, IReadOnlyList<ulong> players)
    {
        if (room?.EncounterState.TryGetValue(StateKey, out string? data) != true)
        {
            return null;
        }
        Snapshot? saved = JsonSerializer.Deserialize<Snapshot>(data!, JsonOptions);
        if (saved == null || room.RoomType != RoomType.Event || saved.EventId != room.EventId?.Entry ||
            saved.VoteRng == null || saved.Players == null ||
            saved.Players.Any(page => page?.State?.Rng == null || page.State.Variables == null ||
                page.Options == null || page.Data == null ||
                (page.State.Vote is uint vote && vote >= page.Options.Length)) ||
            !saved.Players.Select(page => page.State.PlayerId).SequenceEqual(players) ||
            !ValidPendingChoices(saved) || !ValidRewardOffers(saved) ||
            saved.CrystalBoards is { } boards && (saved.EventId != "CRYSTAL_SPHERE" || boards.Length == 0 ||
                boards.Select(board => board?.PlayerId).Distinct().Count() != boards.Length ||
                boards.Any(board => board == null || !RelayCrystalSphereRecovery.Valid(board) || !players.Contains(board.PlayerId))))
        {
            throw new InvalidDataException("事件页面快照与房间、选项或玩家席位不一致。");
        }
        room.EncounterState.Remove(StateKey);
        return saved;
    }

    internal static bool ValidPendingChoices(Snapshot snapshot) => snapshot.PendingChoices is not { } choices ||
        choices.Length > 0 && choices.Select(choice => choice?.PlayerId).Distinct().Count() == choices.Length &&
        choices.All(choice => choice != null && RelayPendingEventChoice.Valid(choice) &&
            snapshot.Players.Any(page => page.State.PlayerId == choice.PlayerId && !page.Finished &&
                page.Options.Contains(choice.Option, StringComparer.Ordinal)));

    internal static bool ValidRewardOffers(Snapshot snapshot) => snapshot.RewardOffers is not { } offers ||
        snapshot.PendingChoices == null && offers.Length > 0 &&
        offers.Select(offer => offer?.PlayerId).Distinct().Count() == offers.Length &&
        offers.All(offer => offer != null && RelayEventRewardOffer.Valid(offer) &&
            snapshot.Players.Any(page => RelayEventRewardOffer.MatchesPage(offer, page)));

    internal static RestoreScope? Prepare(RunState run, SerializableRoom? room)
    {
        Snapshot? snapshot = ReadSnapshot(room, run.Players.Select(player => player.NetId).ToArray());
        if (snapshot == null)
        {
            return null;
        }
        Restores.Add(run, snapshot);
        return new RestoreScope(run, snapshot);
    }

    internal sealed class RestoreScope(RunState run, Snapshot snapshot) : IDisposable
    {
        internal Snapshot Saved { get; } = snapshot;
        public void Dispose() => Restores.Remove(run);
    }

    internal static bool TryGetSnapshot(IRunState? state, ModelId? eventId, out Snapshot? snapshot)
    {
        snapshot = null;
        if (state is not RunState run || eventId == null ||
            !Restores.TryGetValue(run, out Snapshot? found) || found.EventId != eventId.Entry)
        {
            return false;
        }
        snapshot = found;
        return true;
    }

    internal static string Fingerprint(Snapshot snapshot) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(Encode(snapshot))));

    internal static async Task RestoreRoomAsync(EventRoom room, IRunState run, Snapshot snapshot)
    {
        EventSynchronizer sync = RunManager.Instance.EventSynchronizer;
        sync.BeginEvent(room.CanonicalEvent);
        RestoreVotes(sync, snapshot);
        RelayEventCombatResync.VoteRng(sync).LoadFromSerializable(snapshot.VoteRng);
        EventModel model = sync.GetLocalEvent();
        sync.GenerateInternalCombatStateIfNecessary(model);
        await PreloadManager.LoadRoomEventAssets(model, run);
        NEventRoom scene = NEventRoom.Create(model, run, room.IsPreFinished)
            ?? throw new InvalidDataException("无法创建恢复后的事件界面。");
        NRun.Instance?.SetCurrentRoom(scene);
        RelayEventPageAdapters.RestorePresentation(model, scene);
    }

    internal static void RestoreVotes(EventSynchronizer synchronizer, Snapshot snapshot)
    {
        List<uint?> votes = RelayEventCombatResync.Votes(synchronizer);
        if (votes.Count != snapshot.Players.Count)
        {
            throw new InvalidDataException("无法按原顺序恢复事件投票席位。");
        }
        RelayEventCombatResync.PageIndex(synchronizer) = snapshot.PageIndex;
        for (int i = 0; i < votes.Count; i++)
        {
            votes[i] = snapshot.Players[i].State.Vote;
        }
    }

    internal static void RestorePlayer(EventModel model, Player player, EventCombatSynchronizer? combat, Snapshot snapshot)
    {
        PlayerPage page = snapshot.Players.Single(entry => entry.State.PlayerId == player.NetId);
        if (!RelayEventPageAdapters.CanRestore(model.GetType(), page))
        {
            throw new InvalidDataException("当前事件页缺少已核对的恢复逻辑。");
        }
        RelayEventCombatResync.InitializeEventModel(model, player, combat, page.State);
        LocString description = new(page.Data.DescriptionTable ?? model.LocTable, page.Description);
        bool awaitingChoice = snapshot.PendingChoices?.Any(choice => choice.PlayerId == player.NetId) == true ||
            snapshot.RewardOffers?.Any(offer => offer.PlayerId == player.NetId) == true;
        IReadOnlyList<EventOption> options = RelayEventPageAdapters.RestoreOptions(model, page, description, awaitingChoice);
        // Some original option factories recalculate their displayed base values.
        RelayEventCombatResync.RestoreVariables(model, page.State);
        if (!options.Select(option => RelayEventPageAdapters.OptionKey(model, option)).SequenceEqual(page.Options))
        {
            throw new InvalidDataException("恢复后的事件选项与快照不一致。");
        }
        RelayEventCombatResync.SetEventState(model, description, options);
        CleanupCalled(model) = page.Cleaned;
    }

    [HarmonyPatch(typeof(RunManager), "EnterRoomInternal")]
    private static class SkipEventEntryEffectsPatch
    {
        private static void Prefix(RunManager __instance, AbstractRoom room, ref bool isRestoringRoomStackBase)
        {
            if (room is EventRoom && TryGetSnapshot(__instance.DebugOnlyGetState(), room.ModelId, out _))
            {
                isRestoringRoomStackBase = true;
            }
        }
    }
}
