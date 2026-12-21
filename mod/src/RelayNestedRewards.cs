using System.Collections;
using System.Runtime.CompilerServices;
using System.Text.Json.Serialization;
using HarmonyLib;
using MegaCrit.Sts2.Core.Context;
using MegaCrit.Sts2.Core.Entities.Players;
using MegaCrit.Sts2.Core.Multiplayer.Game;
using MegaCrit.Sts2.Core.Nodes.Screens;
using MegaCrit.Sts2.Core.Rewards;
using MegaCrit.Sts2.Core.Runs;
using RewardSlot = Sts2RelayOptimizer.RelayPendingCardReward.RewardSlot;

namespace Sts2RelayOptimizer;

internal static class RelayNestedRewards
{
    internal sealed record Snapshot(int ParentSlot, int InventorySlot, string RelicId, int SetId, bool DisallowSkipping, RewardSlot?[] Slots)
    {
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public RelayPendingCardReward.Snapshot? Choice { get; init; }
    }

    private static readonly ConditionalWeakTable<RewardsSet, RelicReward> Parents = new();
    private static readonly ConditionalWeakTable<RelicReward, Snapshot> Starting = new();

    internal static Snapshot? StartingFor(RelicReward reward) => Starting.TryGetValue(reward, out var saved) ? saved : null;

    internal static IDisposable BeginContinuation(RelicReward reward, Snapshot saved)
    {
        Starting.Add(reward, saved);
        return new Continuation(reward);
    }

    private sealed class Continuation(RelicReward reward) : IDisposable
    {
        public void Dispose() => Starting.Remove(reward);
    }

    [HarmonyPatch(typeof(RewardsSetSynchronizer), nameof(RewardsSetSynchronizer.BeginRewardsSet))]
    private static class TrackParentRewardPatch
    {
        private static void Prefix(RewardsSet set)
        {
            if (set.Room == null && RelayPendingEventChoice.CurrentRewardRelic(set.Player) is { } parent)
                Parents.GetValue(set, _ => parent);
        }
    }

    internal static Snapshot? Capture(RunState run, RewardsSet parent, RewardsSet child)
    {
        if (child.Room != null || child.Player != parent.Player || child.Id <= parent.Id ||
            !Parents.TryGetValue(child, out var relic) || relic.Relic is not { } model ||
            !RelayPendingEventChoice.OpensRewardOffer(model) || !RelayPendingCardReward.TracksActiveReward(run, relic) ||
            !RelayPendingCardReward.TryCaptureOfferChoice(run, child, out var choice))
            return null;

        int parentSlot = parent.Rewards.IndexOf(relic);
        int inventorySlot = child.Player.Relics.ToList().FindIndex(owned => ReferenceEquals(owned, model));
        RewardSlot?[] slots = child.Rewards.Select(RelayPendingCardReward.CaptureSlot).ToArray();
        Snapshot snapshot = new(parentSlot, inventorySlot, model.Id.Entry, child.Id, child.DisallowSkipping, slots) { Choice = choice };
        return Valid(snapshot, parent.Player.NetId, parent.Id, parent.Rewards.Count) ? snapshot : null;
    }

    internal static bool Valid(Snapshot saved, ulong playerId, int parentId, int parentCount) =>
        saved.ParentSlot >= 0 && saved.ParentSlot < parentCount && saved.InventorySlot >= 0 &&
        !string.IsNullOrEmpty(saved.RelicId) && saved.SetId > parentId && saved.SetId < int.MaxValue &&
        saved.Slots is { Length: > 0 and <= 64 } && saved.Slots.Any(slot => slot != null) &&
        saved.Slots.All(slot => slot == null || RelayPendingCardReward.ValidSlot(slot)) &&
        (saved.Choice == null || saved.Choice is { Groups: null, OtherChoices: null } choice &&
            choice.PlayerId == playerId && choice.SetId == saved.SetId &&
            RelayPendingCardReward.ValidOfferChoice(choice, saved.Slots));

    internal static Task Resume(RelicReward parent, Snapshot saved)
        => OpenSavedOffer(parent.Player, saved.SetId, saved.DisallowSkipping, saved.Slots, saved.Choice,
            set => Parents.Add(set, parent));

    internal static Task OpenSavedOffer(Player player, int id, bool disallowSkipping, RewardSlot?[] saved,
        RelayPendingCardReward.Snapshot? choice, Action<RewardsSet> track)
    {
        var manager = RunManager.Instance;
        var synchronizer = manager.RewardsSetSynchronizer;
        var states = (IList)AccessTools.Field(typeof(RewardsSetSynchronizer), "_rewardStates").GetValue(synchronizer)!;
        object state = states[((RunState)player.RunState).GetPlayerSlotIndex(player)]!;
        var nextId = AccessTools.Field(state.GetType(), "nextId");
        if (!Equals(nextId.GetValue(state), id + 1))
            throw new InvalidDataException("嵌套奖励的编号与原选择不一致。");

        var slots = saved.Select(slot => RelayPendingCardReward.RestoreSlot(player, slot)).ToList();
        var set = new RewardsSet(player, synchronizer).WithCustomRewards(slots);
        if (disallowSkipping) set.WithSkippingDisallowed();
        track(set);
        nextId.SetValue(state, id);
        Task claimed = synchronizer.BeginRewardsSet(set);
        NRewardsScreen? screen = LocalContext.IsMe(player) ? RelayRewardRestorer.ShowExactScreen(set, false, player.RunState, slots) : null;
        if (choice != null) RelayPendingCardReward.StartOfferChoice(choice, slots, screen);
        return claimed;
    }
}
