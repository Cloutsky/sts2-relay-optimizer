using System.Reflection;
using HarmonyLib;
using MegaCrit.Sts2.Core.Map;
using MegaCrit.Sts2.Core.Multiplayer.Game;
using MegaCrit.Sts2.Core.Nodes.Screens.Map;
using MegaCrit.Sts2.Core.Runs;

namespace Sts2RelayOptimizer;

internal static class RelayMapVoteResync
{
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

    public static bool HasActiveDrawing(IEnumerable<ulong> playerIds)
    {
        NMapDrawings? drawings = NMapScreen.Instance?.Drawings;
        return drawings != null && playerIds.Any(drawings.IsDrawing);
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
