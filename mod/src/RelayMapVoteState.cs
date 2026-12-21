using System.Reflection;
using Godot;
using HarmonyLib;
using MegaCrit.Sts2.Core.Combat;
using MegaCrit.Sts2.Core.Map;
using MegaCrit.Sts2.Core.Multiplayer.Game;
using MegaCrit.Sts2.Core.Nodes;
using MegaCrit.Sts2.Core.Nodes.Screens.Map;
using MegaCrit.Sts2.Core.Rooms;
using MegaCrit.Sts2.Core.Runs;

namespace Sts2RelayOptimizer;

internal static class RelayMapVoteResync
{
    internal const string ResumeCapability = "sts2_relay_optimizer_map_resume-1";

    private static readonly FieldInfo? VotesField =
        AccessTools.Field(typeof(MapSelectionSynchronizer), "_votes");

    private static readonly FieldInfo? SourceField =
        AccessTools.Field(
            typeof(MapSelectionSynchronizer),
            "_acceptingVotesFromSource");

    private static readonly MethodInfo? GenerationSetter =
        typeof(MapSelectionSynchronizer)
            .GetProperty(nameof(MapSelectionSynchronizer.MapGenerationCount))
            ?.GetSetMethod(true);

    private static readonly MethodInfo? InitVotesMethod =
        AccessTools.Method(typeof(NMapScreen), "InitMapVotes");

    private static readonly MethodInfo? GetDrawingStateMethod =
        AccessTools.Method(typeof(NMapDrawings), "GetDrawingStateForPlayer");

    private static readonly MethodInfo? SetDrawingModeMethod =
        AccessTools.Method(typeof(NMapDrawings), "SetDrawingMode");

    private static readonly MethodInfo? UpdateDrawingButtonsMethod =
        AccessTools.Method(typeof(NMapScreen), "UpdateDrawingButtonStates");

    internal static RelayMapResumeMode GetResumeMode(RunState state)
    {
        if (NMapScreen.Instance is not { IsOpen: true, IsTravelEnabled: true, IsTraveling: false } screen ||
            !GodotObject.IsInstanceValid(screen) || !screen.IsVisibleInTree() ||
            state.CurrentMapPoint is { Children.Count: 0 } ||
            CombatManager.Instance.IsInProgress || RunManager.Instance.IsChangingRooms)
        {
            return RelayMapResumeMode.None;
        }

        if (state.CurrentRoom is TreasureRoom treasure && state.CurrentMapCoord.HasValue &&
            RelaySettledTreasureResync.CanCapture(treasure, state))
        {
            return RelayMapResumeMode.CompletedRoom;
        }

        bool roomCompleted = false;
        if (state.CurrentRoom is EventRoom)
        {
            var events = RunManager.Instance.EventSynchronizer.Events.ToArray();
            roomCompleted = events.Length == state.Players.Count && events.All(model => model.IsFinished);
        }
        if (roomCompleted && state.CurrentMapCoord.HasValue)
        {
            var rewards = RelayRewardRestorer.CaptureActiveRewards();
            if (rewards.Count == state.Players.Count && rewards.All(player => player.activeSets.Count == 0))
            {
                return RelayMapResumeMode.CompletedRoom;
            }
        }
        return RelayMapResumeMode.Selection;
    }

    internal static void RestoreSelection(RelayMapResumeMode mode)
    {
        if (mode == RelayMapResumeMode.None)
        {
            return;
        }
        NMapScreen screen = NMapScreen.Instance
            ?? throw new InvalidDataException("找不到需要恢复的地图界面。");
        screen.SetTravelEnabled(enabled: true);
        screen.Open();
        if (mode == RelayMapResumeMode.CompletedRoom)
        {
            // This MapRoom can be closed because the restored floor is above zero.
            NRun.Instance?.GlobalUi.TopBar.Map.Enable();
        }
    }

    internal static string CaptureSelectionFingerprint(string roomFingerprint)
    {
        Capture(out int generation, out MapLocation source, out List<RelayMapVoteState> votes);
        NMapScreen? screen = NMapScreen.Instance;
        string selections = string.Join(";", votes.Select(vote => vote.hasVote
            ? FormattableString.Invariant($"{vote.mapGenerationCount}:{vote.col}:{vote.row}") : "-"));
        return FormattableString.Invariant(
            $"{roomFingerprint}|{screen?.IsOpen}|{screen?.IsTravelEnabled}|{generation}|{source.actIndex}:{source.coord?.col}:{source.coord?.row}|{selections}");
    }

    public static void Capture(
        out int generationCount,
        out MapLocation source,
        out List<RelayMapVoteState> votes)
    {
        MapSelectionSynchronizer synchronizer =
            RunManager.Instance.MapSelectionSynchronizer;
        generationCount = synchronizer.MapGenerationCount;
        source = SourceField?.GetValue(synchronizer) is MapLocation location
            ? location
            : default;
        votes = new List<RelayMapVoteState>();
        if (VotesField?.GetValue(synchronizer) is not List<MapVote?> values)
        {
            return;
        }
        foreach (MapVote? vote in values)
        {
            votes.Add(vote.HasValue
                ? new RelayMapVoteState
                {
                    hasVote = true,
                    mapGenerationCount = vote.Value.mapGenerationCount,
                    col = vote.Value.coord.col,
                    row = vote.Value.coord.row
                }
                : new RelayMapVoteState());
        }
    }

    public static void Restore(RelayRunResumeMessage message)
    {
        if (message.mapResumeMode != RelayMapResumeMode.None &&
            (RunManager.Instance.DebugOnlyGetState() is not { } run ||
             message.mapVotes?.Count != run.Players.Count || !message.mapVoteSource.Equals(run.MapLocation)))
        {
            throw new InvalidDataException("地图投票与恢复后的楼层或玩家席位不一致。");
        }
        if (message.mapVotes == null || message.mapVotes.Count == 0)
        {
            return;
        }

        MapSelectionSynchronizer synchronizer =
            RunManager.Instance.MapSelectionSynchronizer;
        synchronizer.OnLocationChanged(message.mapVoteSource);
        GenerationSetter?.Invoke(
            synchronizer,
            new object[] { message.mapGenerationCount });
        if (VotesField?.GetValue(synchronizer) is not List<MapVote?> votes)
        {
            throw new InvalidDataException("无法定位地图投票状态。");
        }
        votes.Clear();
        foreach (RelayMapVoteState state in message.mapVotes)
        {
            votes.Add(state.hasVote
                ? new MapVote
                {
                    mapGenerationCount = state.mapGenerationCount,
                    coord = new MapCoord(state.col, state.row)
                }
                : null);
        }
        if (NMapScreen.Instance != null)
        {
            InitVotesMethod?.Invoke(NMapScreen.Instance, Array.Empty<object>());
        }
    }

    public static void CaptureDrawingModes(
        IEnumerable<ulong> playerIds,
        out List<RelayMapDrawingModeState> modes)
    {
        modes = new List<RelayMapDrawingModeState>();
        NMapDrawings? drawings = NMapScreen.Instance?.Drawings;
        if (drawings == null)
        {
            return;
        }
        foreach (ulong playerId in playerIds)
        {
            modes.Add(new RelayMapDrawingModeState
            {
                playerId = playerId,
                mode = (int)drawings.GetDrawingMode(playerId)
            });
        }
    }

    public static void RestoreDrawingModes(
        RelayRunResumeMessage message,
        ulong localPlayerId)
    {
        NMapScreen? screen = NMapScreen.Instance;
        if (screen == null || message.mapDrawingModes == null)
        {
            return;
        }
        foreach (RelayMapDrawingModeState state in message.mapDrawingModes)
        {
            DrawingMode mode = (DrawingMode)state.mode;
            if (state.playerId == localPlayerId)
            {
                screen.Drawings.SetDrawingModeLocal(mode);
                continue;
            }
            object? drawingState = GetDrawingStateMethod?.Invoke(
                screen.Drawings,
                new object[] { state.playerId });
            if (drawingState != null)
            {
                SetDrawingModeMethod?.Invoke(
                    screen.Drawings,
                    new[] { drawingState, mode });
            }
        }
        UpdateDrawingButtonsMethod?.Invoke(screen, Array.Empty<object>());
    }
}
