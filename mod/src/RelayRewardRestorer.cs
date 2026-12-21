using System.Collections;
using System.Text.Json;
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
    internal const string SlotsCapability = "sts2_relay_optimizer_exact_reward_slots-1";
    private const string SlotsKey = "sts2_relay_optimizer.exact_reward_slots";
    private static readonly object Sync = new();
    private sealed record PendingRewards(
        List<RelayPlayerRewardsResumeState> Players, RelayActChangeResumeState? ActChange);
    private static PendingRewards? _pending;
    private static RelayPendingCardReward.RewardGroup[]? _slots;
    private static readonly List<Action> ExactContinuations = [];

    internal static bool NeedsSlots(RunState? run) =>
        run?.CurrentRoom is CombatRoom { IsPreFinished: true, Encounter.ShouldGiveRewards: true } &&
        RelayPendingCardReward.Capture() == null;

    internal static RelayPendingCardReward.RewardGroup[]? CaptureSlots(RunState run)
    {
        var synchronizer = RunManager.Instance.RewardsSetSynchronizer;
        if (AccessTools.Field(typeof(RewardsSetSynchronizer), "_rewardStates").GetValue(synchronizer)
                is not IList states || states.Count != run.Players.Count)
            return null;

        List<RelayPendingCardReward.RewardGroup> groups = [];
        for (int i = 0; i < states.Count; i++)
        {
            object state = states[i]!;
            if (AccessTools.Field(state.GetType(), "bufferedMessages").GetValue(state) is not IList { Count: 0 } ||
                AccessTools.Field(state.GetType(), "rewardsStack").GetValue(state) is not IList stack || stack.Count > 2)
                return null;
            if (stack.Count == 0) continue;
            if (AccessTools.Field(stack[0]!.GetType(), "set").GetValue(stack[0]) is not RewardsSet set ||
                !ReferenceEquals(set.Room, run.CurrentRoom) || set.Player != run.Players[i])
                return null;
            try
            {
                var group = new RelayPendingCardReward.RewardGroup(set.Player.NetId, set.Id,
                    set.Rewards.Select(RelayPendingCardReward.CaptureSlot).ToArray());
                if (stack.Count == 2)
                {
                    if (AccessTools.Field(stack[1]!.GetType(), "set").GetValue(stack[1]) is not RewardsSet child ||
                        RelayNestedRewards.Capture(run, set, child) is not { } nested) return null;
                    group = group with { Nested = nested };
                }
                else
                {
                    if (!RelayPendingCardReward.TryCaptureOfferChoice(run, set, out var choice)) return null;
                    group = group with { Choice = choice };
                }
                if (!ValidGroup(group)) return null;
                groups.Add(group);
            }
            catch (Exception error) when (error is InvalidDataException or NotImplementedException)
            {
                return null;
            }
        }
        var choices = groups.Select(group => group.Choice ?? group.Nested?.Choice).OfType<RelayPendingCardReward.Snapshot>().ToArray();
        return RelayPendingCardReward.MatchesActiveRewardCount(run, choices.Length + groups.Count(group => group.Nested != null)) &&
            RelayPendingCardReward.MatchesRewardWaits(run, choices) ? groups.ToArray() : null;
    }

    internal static bool ValidGroup(RelayPendingCardReward.RewardGroup group) =>
        group.PlayerId != 0 && group.SetId is >= 0 and < int.MaxValue &&
        group.Slots is { Length: > 0 and <= 64 } && group.Slots.Any(slot => slot != null) &&
        group.Slots.All(slot => slot == null || RelayPendingCardReward.ValidSlot(slot)) &&
        (group.Nested == null || group.Choice == null &&
            RelayNestedRewards.Valid(group.Nested, group.PlayerId, group.SetId, group.Slots.Length) &&
            group.Slots[group.Nested.ParentSlot]?.Relic != null) &&
        (group.Choice == null || group.Choice is { Groups: null, OtherChoices: null } choice &&
            choice.PlayerId == group.PlayerId && choice.SetId == group.SetId &&
            RelayPendingCardReward.ValidOfferChoice(choice, group.Slots));

    internal static string EncodeSlots(RelayPendingCardReward.RewardGroup[] groups) => JsonSerializer.Serialize(groups);

    internal static void SaveSlots(RunState run, SerializableRoom room)
    {
        if (!NeedsSlots(run)) return;
        var groups = CaptureSlots(run) ?? throw new InvalidDataException("当前奖励槽位已无法生成恢复快照。");
        room.EncounterState[SlotsKey] = EncodeSlots(groups);
    }

    internal static void PrepareSlots(SerializableRoom? room, RunState run)
    {
        if (room?.EncounterState.Remove(SlotsKey, out string? data) != true) return;
        var groups = JsonSerializer.Deserialize<RelayPendingCardReward.RewardGroup[]>(data!);
        if (!room.IsPreFinished || groups == null || groups.Length > run.Players.Count ||
            groups.Any(group => group == null || !ValidGroup(group) || run.GetPlayer(group.PlayerId) == null) ||
            groups.Select(group => group.PlayerId).Distinct().Count() != groups.Length)
            throw new InvalidDataException("战后奖励槽位快照无效。");
        _slots = groups;
    }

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
                            .Where(reward => !reward.SuccessfullySelected && reward is not LinkedRewardSet)
                            .Select(reward => reward is CardReward card ? RelayPendingCardReward.CardMetadata(card) : reward.ToSerializable())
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
        List<RelayPlayerRewardsResumeState>? states, RelayActChangeResumeState? actChange)
    {
        lock (Sync)
        {
            _pending = states?.Count > 0 ? new PendingRewards(states, actChange) : null;
        }
    }

    public static void ClearPending()
    {
        lock (Sync)
        {
            _pending = null;
            _slots = null;
            ExactContinuations.Clear();
        }
    }

    public static bool TryRestore(CombatRoom room, out Task result)
    {
        PendingRewards? pending;
        RelayPendingCardReward.RewardGroup[]? slots;
        lock (Sync)
        {
            pending = _pending;
            _pending = null;
            slots = _slots;
            _slots = null;
        }
        if (pending == null)
        {
            result = Task.CompletedTask;
            return false;
        }

        result = RestoreAsync(room, pending, slots);
        return true;
    }

    private static Task RestoreAsync(
        CombatRoom room,
        PendingRewards pending,
        RelayPendingCardReward.RewardGroup[]? slots)
    {
        RunManager runManager = RunManager.Instance;
        IRunState runState = room.CombatState.RunState;
        RewardsSetSynchronizer synchronizer =
            runManager.RewardsSetSynchronizer;
        List<RelayPlayerRewardsResumeState> states = pending.Players;
        if (slots != null && !slots.SelectMany(group => group.Nested is { } child
                ? new[] { (group.PlayerId, group.SetId), (group.PlayerId, child.SetId) } : [(group.PlayerId, group.SetId)])
            .ToHashSet().SetEquals(
                states.SelectMany(state => state.activeSets.Select(set => (state.playerId, set.id)))))
            throw new InvalidDataException("战后奖励槽位与奖励编号不一致。");
        RelayPendingCardReward? replay = RelayPendingCardReward.Loading;
        if (replay?.State.Groups is { } savedGroups &&
            !savedGroups.Select(group => (group.PlayerId, group.SetId)).ToHashSet().SetEquals(
                states.SelectMany(state => state.activeSets.Select(set => (state.playerId, set.id)))))
        {
            throw new InvalidDataException("战后奖励组快照不一致。");
        }
        if (pending.ActChange != null || (slots != null || replay != null) &&
            runState.GetPlayer(runManager.NetService.NetId) is { Creature.IsDead: false })
        {
            states = EnsureTerminalRewards(states, runManager.NetService.NetId);
        }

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
                if (slots?.Any(group => group.PlayerId == player.NetId && group.Nested?.SetId == setState.id) == true)
                    continue;
                RelayPendingCardReward? pendingSet = replay?.FindReplay(player.NetId, setState.id);
                List<Reward>? fullSlots = null;
                List<Reward> rewards;
                var saved = slots?.SingleOrDefault(group => group.PlayerId == player.NetId && group.SetId == setState.id);
                if (replay?.State.Groups is { } groups)
                {
                    fullSlots = replay.RestoreGroup(player, groups.Single(group =>
                        group.PlayerId == player.NetId && group.SetId == setState.id));
                    rewards = fullSlots.Where(reward => !RelayPendingCardReward.IsClaimedSlot(reward)).ToList();
                }
                else if (saved != null)
                {
                    fullSlots = saved.Slots.Select(slot => RelayPendingCardReward.RestoreSlot(player, slot)).ToList();
                    rewards = fullSlots.Where(reward => !RelayPendingCardReward.IsClaimedSlot(reward)).ToList();
                }
                else
                {
                    rewards = (setState.rewards ?? new()).Select(reward => Reward.FromSerializable(reward, player)).ToList();
                    if (pendingSet != null)
                    {
                        if (rewards is not [CardReward cardReward])
                        {
                            throw new InvalidDataException("待选卡牌奖励与已保存的奖励组不一致。");
                        }
                        pendingSet.RestoreCards(cardReward);
                        fullSlots = pendingSet.RestoreSlots(player, cardReward);
                    }
                }
                RewardsSet set = new RewardsSet(player, synchronizer)
                    .WithCustomRewards(fullSlots ?? rewards);
                if (setState.terminal)
                {
                    set.EmptyForRoom(room);
                }
                if (setState.disallowSkipping)
                {
                    set.WithSkippingDisallowed();
                }

                _ = synchronizer.BeginRewardsSet(set);
                NRewardsScreen? screen = null;
                if (LocalContext.IsMe(player))
                {
                    screen = fullSlots == null ? NRewardsScreen.ShowScreen(set, setState.terminal, runState)
                        : ShowExactScreen(set, setState.terminal, runState, fullSlots);
                    pendingSet?.SetScreen(screen);
                    if (setState.terminal && pending.ActChange?.ReadyPlayerIds.Contains(player.NetId) == true)
                    {
                        RelayActChangeResync.ShowWaiting(screen);
                    }
                }
                if (saved?.Nested is { } nested)
                    ExactContinuations.Add(() => RelayPendingCardReward.StartNestedOffer(nested, fullSlots!, screen));
                else if (saved?.Choice is { } choice)
                    ExactContinuations.Add(() => RelayPendingCardReward.StartOfferChoice(choice, fullSlots!, screen));
                RelayLog.Info(
                    $"恢复奖励组：玩家 {player.NetId}，编号 {setState.id}，剩余 {rewards.Count} 项。");
            }
        }

        synchronizer.FastForwardRewardIds(
            states.Select(state => state.nextRewardId).ToList());
        RelayLog.Info($"恢复奖励界面：{states.Count} 名玩家。");
        return Task.CompletedTask;
    }

    internal static NRewardsScreen ShowExactScreen(RewardsSet set, bool terminal, IRunState run, List<Reward> slots)
    {
        set.Rewards.Clear();
        set.Rewards.AddRange(slots.Where(reward => !RelayPendingCardReward.IsClaimedSlot(reward)));
        try { return NRewardsScreen.ShowScreen(set, terminal, run); }
        finally
        {
            set.Rewards.Clear();
            set.Rewards.AddRange(slots);
        }
    }

    internal static void StartExactContinuations()
    {
        foreach (Action start in ExactContinuations) start();
        ExactContinuations.Clear();
    }

    internal static List<RelayPlayerRewardsResumeState> EnsureTerminalRewards(
        List<RelayPlayerRewardsResumeState> states, ulong localId)
    {
        int index = states.FindIndex(state => state.playerId == localId);
        if (index < 0)
        {
            throw new InvalidDataException("换幕快照缺少本机玩家的奖励记录。");
        }
        RelayPlayerRewardsResumeState local = states[index];
        if (local.activeSets?.Any(set => set.terminal) == true)
        {
            return states;
        }

        // Claiming the final reward removes the set from the sync stack, but the native screen remains.
        // Reuse a completed reward ID for its empty screen so the next reward ID stays aligned.
        int completedId = (local.activeSets is { Count: > 0 } ? local.activeSets[0].id : local.nextRewardId) - 1;
        if (completedId < 0)
        {
            throw new InvalidDataException("换幕快照缺少可恢复的首领奖励编号。");
        }
        local.activeSets =
        [
            new RelayRewardSetResumeState { id = completedId, terminal = true, rewards = new() },
            .. local.activeSets ?? []
        ];
        List<RelayPlayerRewardsResumeState> restored = new(states);
        restored[index] = local;
        return restored;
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
