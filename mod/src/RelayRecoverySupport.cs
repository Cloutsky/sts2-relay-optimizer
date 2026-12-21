using Godot;
using HarmonyLib;
using MegaCrit.Sts2.Core.Combat;
using MegaCrit.Sts2.Core.GameActions;
using MegaCrit.Sts2.Core.GameActions.Multiplayer;
using MegaCrit.Sts2.Core.Multiplayer.Game;
using MegaCrit.Sts2.Core.Nodes;
using MegaCrit.Sts2.Core.Nodes.Multiplayer;
using MegaCrit.Sts2.Core.Nodes.Rooms;
using MegaCrit.Sts2.Core.Nodes.Screens;
using MegaCrit.Sts2.Core.Nodes.Screens.Capstones;
using MegaCrit.Sts2.Core.Nodes.Screens.Map;
using MegaCrit.Sts2.Core.Nodes.Screens.Overlays;
using MegaCrit.Sts2.Core.Rooms;
using MegaCrit.Sts2.Core.Runs;

namespace Sts2RelayOptimizer;

internal sealed record RelayRecoverySupport(
    bool Supported, string Reason, string Code = "", RelayMapResumeMode MapMode = RelayMapResumeMode.None);

internal static class RelayRecoverySupportEvaluator
{
    public static RelayRecoverySupport Evaluate(bool supportsMapResume = true)
    {
        RunManager runManager = RunManager.Instance;
        if (runManager.NetService.IsGameLoading || runManager.IsChangingRooms ||
            NMapScreen.Instance is { IsTraveling: true })
        {
            return Blocked("recovery.loading");
        }
        if (runManager.ActionExecutor.IsRunning || !runManager.ActionQueueSet.IsEmpty)
        {
            return Blocked("recovery.actions_pending");
        }
        NOverlayStack? overlays = NOverlayStack.Instance;
        bool rewardScreen = overlays?.Peek() is NRewardsScreen;
        if (overlays?.ScreenCount > 0 && !rewardScreen &&
            !(overlays.Peek() is Control screen &&
                (RelayPendingEventChoice.IsWaitingScreen(screen) || RelayPendingCardReward.IsWaitingScreen(screen) ||
                 screen is MegaCrit.Sts2.Core.Nodes.Events.Custom.CrystalSphere.NCrystalSphereScreen &&
                 RelayCrystalSphereRecovery.HasLocalTask())))
        {
            return Blocked("recovery.overlay");
        }
        if (NCapstoneContainer.Instance?.CurrentCapstoneScreen is { } capstone && !IsReadOnlyCapstone(capstone.GetType()))
        {
            return Blocked("recovery.capstone");
        }
        if (HasPendingActionSynchronizationState(runManager))
        {
            return Blocked("recovery.sync_pending");
        }

        RunState? state = runManager.DebugOnlyGetState();
        if (state == null)
        {
            return Blocked("recovery.no_run");
        }

        bool pendingCardReward = RelayPendingCardReward.Capture() != null;
        RelayMapResumeMode mapMode = supportsMapResume && !RelayPendingCardReward.HasActiveSelection() &&
            RelayPendingDeckChoice.Capture() == null && !RelayPendingEventChoice.HasSnapshot() &&
            RelayEventRewardOffer.Capture() == null && RelayCrystalSphereRecovery.Capture() == null
            ? RelayMapVoteResync.GetResumeMode(state) : RelayMapResumeMode.None;
        if (mapMode == RelayMapResumeMode.CompletedRoom)
        {
            return new RelayRecoverySupport(true, string.Empty, MapMode: mapMode);
        }

        if (state.CurrentRoom is CombatRoom battle)
        {
            CombatManager combat = CombatManager.Instance;
            if (battle.ParentEventId != null && !RelayEventCombatResync.CanCapture(state, battle))
            {
                return Blocked("recovery.event_combat");
            }
            if (!combat.IsInProgress &&
                (rewardScreen || pendingCardReward || (mapMode == RelayMapResumeMode.Selection && state.CurrentRoom.IsPreFinished)))
            {
                return RelayRewardRestorer.NeedsSlots(state) && RelayRewardRestorer.CaptureSlots(state) == null
                    ? Blocked("recovery.sync_pending")
                    : new RelayRecoverySupport(true, string.Empty, MapMode: mapMode);
            }
            if (!combat.IsInProgress)
            {
                return Blocked("recovery.combat_ending");
            }
            if (combat.IsStarting ||
                combat.EndingPlayerTurnPhaseOne ||
                combat.EndingPlayerTurnPhaseTwo)
            {
                return Blocked("recovery.turn_resolving");
            }
            if (NCombatRoom.Instance == null)
            {
                return Blocked("recovery.combat_scene");
            }
            return new RelayRecoverySupport(true, string.Empty);
        }

        if (state.CurrentRoom is MapRoom)
        {
            if (NMapScreen.Instance == null ||
                !GodotObject.IsInstanceValid(NMapScreen.Instance) ||
                !NMapScreen.Instance.Visible)
            {
                return Blocked("recovery.map_scene");
            }
            return new RelayRecoverySupport(true, string.Empty, MapMode: mapMode);
        }

        if (state.CurrentRoom?.RoomType is
            RoomType.Event or RoomType.Shop or RoomType.RestSite or RoomType.Treasure)
        {
            string? roomReason = RelayStateRestorer.GetRoomRestoreBlockCode();
            return roomReason == null
                ? new RelayRecoverySupport(true, string.Empty, MapMode: mapMode)
                : Blocked(roomReason);
        }

        return Blocked("recovery.unsupported_room", state.CurrentRoom?.RoomType.ToString() ?? RelayText.Get("default.unknown"));
    }

    private static RelayRecoverySupport Blocked(string code, params object[] args) =>
        new(false, RelayText.Get(code, args), code);

    internal static bool IsReadOnlyCapstone(Type type) =>
        type == typeof(NCardPileScreen) || type == typeof(NDeckViewScreen) ||
        type == typeof(NSimpleCardsViewScreen) || type == typeof(NMultiplayerPlayerExpandedState);

    internal static bool CanWaitForStableBoundary(RelayRecoverySupport support) =>
        support.Code is "recovery.loading" or "recovery.actions_pending" or "recovery.sync_pending" or
            "recovery.turn_resolving" or "recovery.combat_ending" or "recovery.combat_scene" or "recovery.map_scene";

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
            (HasItems(
                runManager.PlayerChoiceSynchronizer,
                "_receivedChoices") || RelayPendingCardReward.HasActiveSelection() || RelayPendingDeckChoice.HasActiveOperation()) &&
                RelayPendingCardReward.Capture() == null && RelayPendingDeckChoice.Capture() == null &&
                !RelayPendingEventChoice.HasSnapshot() && RelayEventRewardOffer.Capture() == null &&
                !(runManager.DebugOnlyGetState() is { } run && RelayRewardRestorer.NeedsSlots(run) &&
                  RelayRewardRestorer.CaptureSlots(run) != null) ||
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
