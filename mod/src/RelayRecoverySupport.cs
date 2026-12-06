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
            return Blocked("对局正在加载。");
        }
        NOverlayStack? overlays = NOverlayStack.Instance;
        bool rewardScreen = overlays?.Peek() is NRewardsScreen;
        if (overlays?.ScreenCount > 0 && !rewardScreen)
        {
            return Blocked("当前存在奖励、选牌或选项界面。");
        }
        if (NCapstoneContainer.Instance?.CurrentCapstoneScreen != null)
        {
            return Blocked("当前存在全屏状态界面。");
        }
        if (runManager.ActionExecutor.IsRunning ||
            !runManager.ActionQueueSet.IsEmpty)
        {
            return Blocked("游戏动作队列尚未稳定，请稍后重试。");
        }
        if (HasPendingActionSynchronizationState(runManager))
        {
            return Blocked("仍有待处理动作或玩家选择，请稍后重试。");
        }

        RunState? state = runManager.DebugOnlyGetState();
        if (state == null)
        {
            return Blocked("当前没有进行中的对局。");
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
                return Blocked("战斗正在结束或切换阶段。");
            }
            if (combat.IsStarting ||
                combat.EndingPlayerTurnPhaseOne ||
                combat.EndingPlayerTurnPhaseTwo)
            {
                return Blocked("回合正在结算，请稍后重试。");
            }
            if (NCombatRoom.Instance == null)
            {
                return Blocked("战斗场景尚未准备完成。");
            }
            return new RelayRecoverySupport(true, string.Empty);
        }

        if (state.CurrentRoom is MapRoom)
        {
            if (NMapScreen.Instance == null ||
                !GodotObject.IsInstanceValid(NMapScreen.Instance) ||
                !NMapScreen.Instance.Visible)
            {
                return Blocked("地图界面尚未准备完成。");
            }
            if (RelayMapVoteResync.HasActiveDrawing(
                    state.Players.Select(player => player.NetId)))
            {
                return Blocked("玩家正在地图上绘制，请等待绘制结束后重试。");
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
            $"当前房间 {state.CurrentRoom?.RoomType.ToString() ?? "未知"} 尚未提供完整状态恢复。请在战斗、地图、商店、休整点、宝箱或事件初始页重试。");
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
