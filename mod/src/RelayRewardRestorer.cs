using System.Collections;
using HarmonyLib;
using MegaCrit.Sts2.Core.Context;
using MegaCrit.Sts2.Core.Entities.Players;
using MegaCrit.Sts2.Core.Helpers;
using MegaCrit.Sts2.Core.Models;
using MegaCrit.Sts2.Core.Multiplayer.Game;
using MegaCrit.Sts2.Core.Nodes.Screens;
using MegaCrit.Sts2.Core.Rewards;
using MegaCrit.Sts2.Core.Rooms;
using MegaCrit.Sts2.Core.Runs;
using MegaCrit.Sts2.Core.Saves.Runs;

namespace Sts2RelayOptimizer;

internal static class RelayRewardRestorer
{
    private static readonly object Sync = new();
    private static List<RelayPlayerRewardsResumeState>? _pending;

    public static List<RelayPlayerRewardsResumeState> CaptureActiveRewards()
    {
        RunState? runState = RunManager.Instance.DebugOnlyGetState();
        RewardsSetSynchronizer? synchronizer =
            RunManager.Instance.RewardsSetSynchronizer;
        if (runState == null || synchronizer == null ||
            AccessTools.Field(
                synchronizer.GetType(),
                "_rewardStates")?.GetValue(synchronizer) is not IList states)
        {
            return new List<RelayPlayerRewardsResumeState>();
        }

        List<RelayPlayerRewardsResumeState> result = new();
        for (int i = 0;
             i < states.Count && i < runState.Players.Count;
             i++)
        {
            object state = states[i]!;
            Player player = runState.Players[i];
            List<RelayRewardSetResumeState> activeSets = new();
            if (AccessTools.Field(state.GetType(), "rewardsStack")?.GetValue(state)
                is IList stack)
            {
                foreach (object stackState in stack)
                {
                    if (AccessTools.Field(stackState.GetType(), "set")
                            ?.GetValue(stackState) is not RewardsSet set)
                    {
                        continue;
                    }
                    activeSets.Add(new RelayRewardSetResumeState
                    {
                        id = set.Id,
                        disallowSkipping = set.DisallowSkipping,
                        terminal = set.Room is CombatRoom,
                        rewards = set.Rewards
                            .Where(reward => !reward.SuccessfullySelected)
                            .Select(reward => reward.ToSerializable())
                            .ToList()
                    });
                }
            }

            int nextRewardId =
                AccessTools.Field(state.GetType(), "nextId")?.GetValue(state)
                    is int value
                    ? value
                    : 0;
            result.Add(new RelayPlayerRewardsResumeState
            {
                playerId = player.NetId,
                nextRewardId = nextRewardId,
                activeSets = activeSets
            });
        }
        return result;
    }

    public static void Prepare(
        List<RelayPlayerRewardsResumeState>? states)
    {
        lock (Sync)
        {
            _pending = states?.Count > 0 ? states : null;
        }
    }

    public static void ClearPending()
    {
        lock (Sync)
        {
            _pending = null;
        }
    }

    public static bool TryRestore(CombatRoom room, out Task result)
    {
        List<RelayPlayerRewardsResumeState>? states;
        lock (Sync)
        {
            states = _pending;
            _pending = null;
        }
        if (states == null)
        {
            result = Task.CompletedTask;
            return false;
        }

        result = RestoreAsync(room, states);
        return true;
    }

    private static Task RestoreAsync(
        CombatRoom room,
        List<RelayPlayerRewardsResumeState> states)
    {
        RunManager runManager = RunManager.Instance;
        IRunState runState = room.CombatState.RunState;
        RewardsSetSynchronizer synchronizer =
            runManager.RewardsSetSynchronizer;

        List<int> beginIds = states
            .Select(state => state.activeSets is { Count: > 0 }
                ? state.activeSets[0].id
                : state.nextRewardId)
            .ToList();
        synchronizer.FastForwardRewardIds(beginIds);

        foreach (RelayPlayerRewardsResumeState state in states)
        {
            Player? player = runState.GetPlayer(state.playerId);
            if (player == null)
            {
                continue;
            }
            foreach (RelayRewardSetResumeState setState in
                     state.activeSets ?? new())
            {
                List<Reward> rewards = (setState.rewards ?? new())
                    .Select(reward =>
                        Reward.FromSerializable(reward, player))
                    .ToList();
                RewardsSet set = new RewardsSet(player, synchronizer)
                    .WithCustomRewards(rewards);
                if (setState.disallowSkipping)
                {
                    set.WithSkippingDisallowed();
                }

                _ = synchronizer.BeginRewardsSet(set);
                if (LocalContext.IsMe(player))
                {
                    NRewardsScreen.ShowScreen(
                        set,
                        setState.terminal,
                        runState);
                }
                RelayLog.Info(
                    $"恢复奖励组：玩家 {player.NetId}，编号 {setState.id}，剩余 {rewards.Count} 项。");
            }
        }

        synchronizer.FastForwardRewardIds(
            states.Select(state => state.nextRewardId).ToList());
        RelayLog.Info($"恢复奖励界面：{states.Count} 名玩家。");
        return Task.CompletedTask;
    }
}

internal static class RelayRewardRestorerPatches
{
    [HarmonyPatch(
        typeof(CombatRoom),
        nameof(CombatRoom.OfferRoomEndRewards))]
    private static class RestoreOfferedRewardsPatch
    {
        private static bool Prefix(
            CombatRoom __instance,
            ref Task __result)
        {
            if (!RelayRewardRestorer.TryRestore(
                    __instance,
                    out Task restore))
            {
                return true;
            }
            __result = restore;
            return false;
        }
    }
}
