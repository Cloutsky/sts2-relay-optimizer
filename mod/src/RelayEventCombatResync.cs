using System.Reflection;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using HarmonyLib;
using MegaCrit.Sts2.Core.Assets;
using MegaCrit.Sts2.Core.Entities.Players;
using MegaCrit.Sts2.Core.Events;
using MegaCrit.Sts2.Core.Localization;
using MegaCrit.Sts2.Core.Models;
using MegaCrit.Sts2.Core.Models.Encounters;
using MegaCrit.Sts2.Core.Models.Events;
using MegaCrit.Sts2.Core.Multiplayer.Game;
using MegaCrit.Sts2.Core.Random;
using MegaCrit.Sts2.Core.Rooms;
using MegaCrit.Sts2.Core.Runs;
using MegaCrit.Sts2.Core.Saves;
using MegaCrit.Sts2.Core.Saves.Runs;

namespace Sts2RelayOptimizer;

internal static class RelayEventCombatResync
{
    internal const string Capability = "sts2_relay_optimizer_event_combat-1";
    internal const string ParentStateKey = "sts2_relay_optimizer.parent_event";
    private static readonly JsonSerializerOptions JsonOptions = new() { IncludeFields = true };
    private static readonly ConditionalWeakTable<RunState, RestoreScope> Restores = new();
    internal static readonly AccessTools.FieldRef<EventSynchronizer, uint> PageIndex =
        AccessTools.FieldRefAccess<EventSynchronizer, uint>("_pageIndex");
    internal static readonly AccessTools.FieldRef<EventSynchronizer, List<uint?>> Votes =
        AccessTools.FieldRefAccess<EventSynchronizer, List<uint?>>("_playerVotes");
    internal static readonly AccessTools.FieldRef<EventSynchronizer, List<Task>> PendingOptions =
        AccessTools.FieldRefAccess<EventSynchronizer, List<Task>>("_pendingOptionTasks");
    internal static readonly AccessTools.FieldRef<EventSynchronizer, Rng> VoteRng =
        AccessTools.FieldRefAccess<EventSynchronizer, Rng>("_multiplayerOptionSelectionRng");
    private static readonly AccessTools.FieldRef<EventSynchronizer, EventCombatSynchronizer> CombatSynchronizer =
        AccessTools.FieldRefAccess<EventSynchronizer, EventCombatSynchronizer>("_combatSynchronizer");
    private static readonly AccessTools.FieldRef<EventCombatSynchronizer, EventModel?> CanonicalEvent =
        AccessTools.FieldRefAccess<EventCombatSynchronizer, EventModel?>("_canonicalEvent");

    internal sealed record ParentState(string EventId, string EncounterId, bool ResumeAfterCombat,
        uint PageIndex, SerializableRng VoteRng, List<PlayerState> Players);

    internal sealed record PlayerState(ulong PlayerId, uint? Vote, SerializableRng Rng,
        SortedDictionary<string, decimal> Variables);

    private sealed record EventPage(string Description, string[] Options);

    private static readonly EventPage DummyPage = new("BATTLEWORN_DUMMY.pages.INITIAL.description",
        ["BATTLEWORN_DUMMY.pages.INITIAL.options.SETTING_1", "BATTLEWORN_DUMMY.pages.INITIAL.options.SETTING_2",
         "BATTLEWORN_DUMMY.pages.INITIAL.options.SETTING_3"]);
    private static readonly EventPage VegetationPage = new("DENSE_VEGETATION.pages.REST.description",
        ["DENSE_VEGETATION.pages.REST.options.FIGHT"]);
    private static readonly EventPage PunchOffPage = new("PUNCH_OFF.pages.I_CAN_TAKE_THEM.description",
        ["PUNCH_OFF.pages.I_CAN_TAKE_THEM.options.FIGHT"]);
    private static readonly EventPage LanternPage = new("THE_LANTERN_KEY.pages.KEEP_THE_KEY.description",
        ["THE_LANTERN_KEY.pages.KEEP_THE_KEY.options.FIGHT"]);

    private static EventPage? GetPage(EventModel model) => model switch
    {
        BattlewornDummy => DummyPage,
        DenseVegetation => VegetationPage,
        PunchOff => PunchOffPage,
        TheLanternKey => LanternPage,
        _ => null
    };

    private static bool MatchesEncounter(EventModel model, CombatRoom battle) => model switch
    {
        BattlewornDummy => battle is { Encounter: BattlewornDummyEventEncounter, ShouldResumeParentEventAfterCombat: true },
        DenseVegetation => battle is { Encounter: DenseVegetationEventEncounter, ShouldResumeParentEventAfterCombat: false },
        PunchOff => battle is { Encounter: PunchOffEventEncounter, ShouldResumeParentEventAfterCombat: false },
        TheLanternKey => battle is { Encounter: MysteriousKnightEventEncounter, ShouldResumeParentEventAfterCombat: false },
        _ => false
    };

    internal static bool CanCapture(RunState run, CombatRoom battle)
    {
        if (run.CurrentRoomCount != 2 || run.BaseRoom is not EventRoom parent ||
            parent.ModelId != battle.ParentEventId || !MatchesEncounter(parent.CanonicalEvent, battle) ||
            GetPage(parent.CanonicalEvent) is not { } page)
        {
            return false;
        }
        EventSynchronizer synchronizer = RunManager.Instance.EventSynchronizer;
        EventModel[] events = synchronizer.Events.ToArray();
        return PendingOptions(synchronizer).All(task => task.IsCompletedSuccessfully) &&
            events.Length == run.Players.Count && Votes(synchronizer).Count == events.Length &&
            events.Select((model, slot) => model.Owner?.NetId == run.Players[slot].NetId &&
                model.Id == parent.ModelId && !model.IsFinished &&
                model.Description?.LocEntryKey == page.Description &&
                model.CurrentOptions.Select(option => option.TextKey).SequenceEqual(page.Options)).All(matches => matches);
    }

    private static ParentState Capture(RunState run, CombatRoom battle)
    {
        if (!CanCapture(run, battle))
        {
            throw new InvalidDataException("无法确认事件战斗的父事件页面。");
        }
        EventSynchronizer synchronizer = RunManager.Instance.EventSynchronizer;
        List<PlayerState> players = synchronizer.Events.Select((model, slot) =>
            CapturePlayer(model, Votes(synchronizer)[slot])).ToList();
        return new ParentState(battle.ParentEventId!.Entry, battle.Encounter.Id.Entry,
            battle.ShouldResumeParentEventAfterCombat, PageIndex(synchronizer), VoteRng(synchronizer).ToSerializable(), players);
    }

    internal static PlayerState CapturePlayer(EventModel model, uint? vote) => new(
        model.Owner!.NetId, vote, model.Rng.ToSerializable(),
        new SortedDictionary<string, decimal>(model.DynamicVars.ToDictionary(
            variable => variable.Key, variable => variable.Value.BaseValue), StringComparer.Ordinal));

    internal static SerializableRoom SerializeRoom(RunState run, CombatRoom battle)
    {
        ParentState parent = Capture(run, battle);
        SerializableRoom room = new()
        {
            RoomType = battle.RoomType,
            EncounterId = battle.Encounter.Id,
            IsPreFinished = battle.IsPreFinished,
            GoldProportion = battle.GoldProportion,
            ParentEventId = battle.ParentEventId,
            ShouldResumeParentEvent = battle.ShouldResumeParentEventAfterCombat,
            EncounterState = new Dictionary<string, string>(battle.Encounter.SaveCustomState()),
            ExtraRewards = battle.ExtraRewards.ToDictionary(entry => entry.Key.NetId,
                entry => entry.Value.Select(reward => reward.ToSerializable()).ToList())
        };
        room.EncounterState.Add(ParentStateKey, Encode(parent));
        return room;
    }

    internal static string Encode(ParentState state) => JsonSerializer.Serialize(state, JsonOptions);

    internal static ParentState? ReadParentState(SerializableRoom? room, IReadOnlyList<ulong> players)
    {
        if (room?.EncounterState.TryGetValue(ParentStateKey, out string? data) != true)
        {
            return null;
        }
        ParentState? parent = JsonSerializer.Deserialize<ParentState>(data!, JsonOptions);
        if (parent == null || parent.EventId != room.ParentEventId?.Entry ||
            parent.EncounterId != room.EncounterId?.Entry || parent.ResumeAfterCombat != room.ShouldResumeParentEvent ||
            parent.VoteRng == null || parent.Players == null ||
            parent.Players.Any(player => player.Rng == null || player.Variables == null) ||
            !parent.Players.Select(player => player.PlayerId).SequenceEqual(players))
        {
            throw new InvalidDataException("父事件快照与战斗房间或玩家席位不一致。");
        }
        room.EncounterState.Remove(ParentStateKey);
        return parent;
    }

    internal static string CaptureFingerprint(RunState run, CombatRoom battle)
    {
        string parent = Encode(Capture(run, battle));
        string encounter = JsonSerializer.Serialize(new SortedDictionary<string, string>(
            battle.Encounter.SaveCustomState(), StringComparer.Ordinal));
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(parent + encounter)));
    }

    internal static RestoreScope? Prepare(RunState run, SerializableRoom? room)
    {
        ParentState? parent = ReadParentState(room, run.Players.Select(player => player.NetId).ToList());
        if (parent == null)
        {
            if (room?.ParentEventId != null)
            {
                throw new InvalidDataException("事件战斗快照缺少父事件状态。");
            }
            return null;
        }

        RestoreScope scope = new(run, parent);
        Restores.Add(run, scope);
        return scope;
    }

    internal sealed class RestoreScope(RunState run, ParentState parent) : IDisposable
    {
        internal ParentState Parent { get; } = parent;
        private readonly List<ModelId> _encounterHistory =
            run.CurrentMapPointHistoryEntry?.Rooms.LastOrDefault()?.MonsterIds.ToList() ?? [];

        internal void FinishLoad()
        {
            if (run.CurrentRoom is not CombatRoom battle || run.BaseRoom is not EventRoom ||
                !CanCapture(run, battle))
            {
                throw new InvalidDataException("未能重建事件战斗的父子房间。");
            }
            // The native combat entry appends monster IDs, which are already present in the save.
            if (run.CurrentMapPointHistoryEntry?.Rooms.LastOrDefault()?.MonsterIds is { } monsters)
            {
                monsters.Clear();
                monsters.AddRange(_encounterHistory);
            }
        }

        public void Dispose() => Restores.Remove(run);
    }

    internal static bool TryGetParent(IRunState? state, ModelId? eventId, out ParentState? parent)
    {
        parent = null;
        if (state is not RunState run || eventId == null || !Restores.TryGetValue(run, out RestoreScope? scope) ||
            scope.Parent.EventId != eventId.Entry)
        {
            return false;
        }
        parent = scope.Parent;
        return true;
    }

    internal static bool ShouldRebuildParentRoom(AbstractRoom room) =>
        room.IsPreFinished || (room is CombatRoom battle &&
            TryGetParent(battle.CombatState.RunState, battle.ParentEventId, out _));

    internal static async Task RestoreParentAsync(EventRoom room, IRunState run, ParentState parent)
    {
        EventSynchronizer synchronizer = RunManager.Instance.EventSynchronizer;
        synchronizer.BeginEvent(room.CanonicalEvent);
        ReadParentStateIntoSynchronizer(synchronizer, parent);
        // The child recreates the live combat scene, even for events that used a combat preview.
        CanonicalEvent(CombatSynchronizer(synchronizer)) = room.CanonicalEvent;
        if (parent.ResumeAfterCombat)
        {
            await PreloadManager.LoadRoomEventAssets(synchronizer.GetLocalEvent(), run);
        }
    }

    private static void ReadParentStateIntoSynchronizer(EventSynchronizer synchronizer, ParentState parent)
    {
        PageIndex(synchronizer) = parent.PageIndex;
        VoteRng(synchronizer).LoadFromSerializable(parent.VoteRng);
        List<uint?> votes = Votes(synchronizer);
        for (int i = 0; i < votes.Count; i++)
        {
            votes[i] = parent.Players[i].Vote;
        }
    }

    internal static void RestoreEventModel(EventModel model, Player player, EventCombatSynchronizer? combat, ParentState parent)
    {
        PlayerState saved = parent.Players.Single(entry => entry.PlayerId == player.NetId);
        EventPage page = GetPage(model) ?? throw new InvalidDataException("未知的父事件恢复页面。");
        InitializeEventModel(model, player, combat, saved);

        IReadOnlyList<EventOption> options;
        if (model is BattlewornDummy)
        {
            options = GenerateInitialOptions(model);
            RestoreVariables(model, saved);
        }
        else
        {
            options = [new EventOption(model, BindOption(model, "Fight"), page.Options[0])];
        }
        if (!options.Select(option => option.TextKey).SequenceEqual(page.Options))
        {
            throw new InvalidDataException("父事件页面结构与快照不一致。");
        }
        SetEventState(model, new LocString(model.LocTable, page.Description), options);
    }

    internal static void InitializeEventModel(EventModel model, Player player, EventCombatSynchronizer? combat, PlayerState saved)
    {
        AccessTools.PropertySetter(typeof(EventModel), nameof(EventModel.Owner)).Invoke(model, [player]);
        AccessTools.PropertySetter(typeof(EventModel), nameof(EventModel.Rng))
            .Invoke(model, [new Rng(saved.Rng)]);
        AccessTools.Field(typeof(EventModel), "_combatSynchronizer").SetValue(model, combat);

        RestoreVariables(model, saved);
    }

    internal static void RestoreVariables(EventModel model, PlayerState saved)
    {
        if (model.DynamicVars.Count != saved.Variables.Count)
        {
            throw new InvalidDataException("父事件页面结构与快照不一致。");
        }
        foreach ((string key, decimal value) in saved.Variables)
        {
            model.DynamicVars[key].BaseValue = value;
        }
    }

    internal static IReadOnlyList<EventOption> GenerateInitialOptions(EventModel model) =>
        (IReadOnlyList<EventOption>)AccessTools.Method(typeof(EventModel), "GenerateInitialOptionsWrapper").Invoke(model, null)!;

    internal static Func<Task> BindOption(EventModel model, string method) =>
        AccessTools.Method(model.GetType(), method).CreateDelegate<Func<Task>>(model);

    internal static void SetEventState(EventModel model, LocString description, IReadOnlyList<EventOption> options) =>
        AccessTools.Method(typeof(EventModel), "SetEventState").Invoke(model, [description, options]);
}

internal static class RelayEventCombatResyncPatches
{
    [HarmonyPatch]
    private static class RebuildParentRoomPatch
    {
        private static MethodBase TargetMethod() => AccessTools.AsyncMoveNext(
            AccessTools.Method(typeof(RunManager), "EnterMapPointInternal"));

        private static IEnumerable<CodeInstruction> Transpiler(IEnumerable<CodeInstruction> instructions)
        {
            MethodInfo getter = AccessTools.PropertyGetter(typeof(AbstractRoom), nameof(AbstractRoom.IsPreFinished));
            MethodInfo replacement = AccessTools.Method(typeof(RelayEventCombatResync),
                nameof(RelayEventCombatResync.ShouldRebuildParentRoom));
            foreach (CodeInstruction instruction in instructions)
            {
                if (instruction.Calls(getter))
                {
                    instruction.opcode = System.Reflection.Emit.OpCodes.Call;
                    instruction.operand = replacement;
                }
                yield return instruction;
            }
        }
    }

    [HarmonyPatch(typeof(EventRoom), nameof(EventRoom.EnterInternal))]
    private static class RestoreParentRoomPatch
    {
        private static bool Prefix(EventRoom __instance, IRunState? runState, bool isRestoringRoomStackBase, ref Task __result)
        {
            if (RelayEventPageResync.TryGetSnapshot(runState, __instance.ModelId, out var page))
            {
                __result = RelayEventPageResync.RestoreRoomAsync(__instance, runState!, page!);
                return false;
            }
            if (!isRestoringRoomStackBase ||
                !RelayEventCombatResync.TryGetParent(runState, __instance.ModelId, out var parent))
            {
                return true;
            }
            __result = RelayEventCombatResync.RestoreParentAsync(__instance, runState!, parent!);
            return false;
        }
    }

    [HarmonyPatch(typeof(EventModel), nameof(EventModel.BeginEvent))]
    private static class RestoreSuspendedEventPatch
    {
        private static bool Prefix(EventModel __instance, Player player, EventCombatSynchronizer? combatSynchronizer, ref Task __result)
        {
            if (RelayEventPageResync.TryGetSnapshot(player.RunState, __instance.Id, out var page))
            {
                RelayEventPageResync.RestorePlayer(__instance, player, combatSynchronizer, page!);
                __result = Task.CompletedTask;
                return false;
            }
            if (!RelayEventCombatResync.TryGetParent(player.RunState, __instance.Id, out var parent))
            {
                return true;
            }
            RelayEventCombatResync.RestoreEventModel(__instance, player, combatSynchronizer, parent!);
            __result = Task.CompletedTask;
            return false;
        }
    }
}
