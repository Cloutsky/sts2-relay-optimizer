using Godot;
using HarmonyLib;
using MegaCrit.Sts2.Core.Combat;
using MegaCrit.Sts2.Core.GameActions;
using MegaCrit.Sts2.Core.GameActions.Multiplayer;
using MegaCrit.Sts2.Core.Multiplayer.Game;
using MegaCrit.Sts2.Core.Nodes;
using MegaCrit.Sts2.Core.Nodes.Rooms;
using MegaCrit.Sts2.Core.Nodes.Screens;
using MegaCrit.Sts2.Core.Nodes.Screens.Capstones;
using MegaCrit.Sts2.Core.Nodes.Screens.Map;
using MegaCrit.Sts2.Core.Nodes.Screens.Overlays;
using MegaCrit.Sts2.Core.Rooms;
using MegaCrit.Sts2.Core.Runs;

namespace Sts2RelayOptimizer;

internal sealed record RelayRecoverySupport(bool Supported, string Reason);

internal static class RelayRecoverySupportEvaluator
{
    public static RelayRecoverySupport Evaluate()
    {
        RunManager runManager = RunManager.Instance;
        if (runManager.NetService.IsGameLoading)
        {
            return Blocked(RelayText.Get("recovery.loading"));
        }
        NOverlayStack? overlays = NOverlayStack.Instance;
        bool rewardScreen = overlays?.Peek() is NRewardsScreen;
        if (overlays?.ScreenCount > 0 && !rewardScreen)
        {
            return Blocked(RelayText.Get("recovery.overlay"));
        }
        if (NCapstoneContainer.Instance?.CurrentCapstoneScreen != null)
        {
            return Blocked(RelayText.Get("recovery.capstone"));
        }
        if (runManager.ActionExecutor.IsRunning ||
            !runManager.ActionQueueSet.IsEmpty)
        {
            return Blocked(RelayText.Get("recovery.actions_pending"));
        }
        if (HasPendingActionSynchronizationState(runManager))
        {
            return Blocked(RelayText.Get("recovery.sync_pending"));
        }

        RunState? state = runManager.DebugOnlyGetState();
        if (state == null)
        {
            return Blocked(RelayText.Get("recovery.no_run"));
        }

        if (state.CurrentRoom is CombatRoom)
        {
            CombatManager combat = CombatManager.Instance;
            if (rewardScreen && !combat.IsInProgress)
            {
                return new RelayRecoverySupport(true, string.Empty);
            }
            if (!combat.IsInProgress)
            {
                return Blocked(RelayText.Get("recovery.combat_ending"));
            }
            if (combat.IsStarting ||
                combat.EndingPlayerTurnPhaseOne ||
                combat.EndingPlayerTurnPhaseTwo)
            {
                return Blocked(RelayText.Get("recovery.turn_resolving"));
            }
            if (NCombatRoom.Instance == null)
            {
                return Blocked(RelayText.Get("recovery.combat_scene"));
            }
            return new RelayRecoverySupport(true, string.Empty);
        }

        if (state.CurrentRoom is MapRoom)
        {
            if (NMapScreen.Instance == null ||
                !GodotObject.IsInstanceValid(NMapScreen.Instance) ||
                !NMapScreen.Instance.Visible)
            {
                return Blocked(RelayText.Get("recovery.map_scene"));
            }
            if (RelayMapVoteResync.HasActiveDrawing(
                    state.Players.Select(player => player.NetId)))
            {
                return Blocked(RelayText.Get("recovery.drawing"));
            }
            return new RelayRecoverySupport(true, string.Empty);
        }

        if (state.CurrentRoom?.RoomType is
            RoomType.Event or RoomType.Shop or RoomType.RestSite or RoomType.Treasure)
        {
            string? roomReason = RelayStateRestorer.GetRoomRestoreBlockReason();
            return roomReason == null
                ? new RelayRecoverySupport(true, string.Empty)
                : Blocked(roomReason);
        }

        return Blocked(
            RelayText.Get(
                "recovery.unsupported_room",
                state.CurrentRoom?.RoomType.ToString() ??
                RelayText.Get("default.unknown")));
    }

    private static RelayRecoverySupport Blocked(string reason) =>
        new(false, reason);

    private static bool HasPendingActionSynchronizationState(
        RunManager runManager)
    {
        return HasItems(
                runManager.ActionQueueSynchronizer,
                "_requestedActionsWaitingForPlayerTurn") ||
            HasItems(
                runManager.ActionQueueSynchronizer,
                "_nonCombatActionsWaitingForCombatEnd") ||
            HasItems(
                runManager.ActionQueueSynchronizer,
                "_hookActions") ||
            HasItems(
                runManager.PlayerChoiceSynchronizer,
                "_receivedChoices") ||
            HasItems(
                runManager.RewardSynchronizer,
                "_bufferedMessages");
    }

    private static bool HasItems(object target, string fieldName)
    {
        object? value = AccessTools.Field(target.GetType(), fieldName)
            ?.GetValue(target);
        return value switch
        {
            System.Collections.ICollection collection => collection.Count > 0,
            _ => false
        };
    }
}
