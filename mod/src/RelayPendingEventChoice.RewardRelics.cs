using System.Runtime.CompilerServices;
using HarmonyLib;
using MegaCrit.Sts2.Core.Models;
using MegaCrit.Sts2.Core.Rewards;
using MegaCrit.Sts2.Core.Rooms;
using MegaCrit.Sts2.Core.Runs;

namespace Sts2RelayOptimizer;

internal static partial class RelayPendingEventChoice
{
    private const string RewardRelicOption = "RewardRelic";
    private static readonly ConditionalWeakTable<RelicReward, Work> RewardRelics = new();

    internal static Snapshot? CaptureRewardRelic(RunState run, RelicReward reward) =>
        RewardRelics.TryGetValue(reward, out var work) ? CaptureWait(run, work) : null;

    internal static bool RewardRelicOpened(RelicReward reward) =>
        RewardRelics.TryGetValue(reward, out var work) && work.Opened;

    internal static RelicReward? CurrentRewardRelic(MegaCrit.Sts2.Core.Entities.Players.Player player) =>
        Current.Value is { RewardSource: { } reward } work && work.Owner == player ? reward : null;

    internal static bool ValidRewardRelic(Snapshot snapshot) =>
        snapshot.Option == RewardRelicOption && snapshot.Callback == AncientRelicCallback &&
        snapshot.Relic != null && Valid(snapshot);

    [HarmonyPatch(typeof(RelicReward), "OnSelect")]
    private static class RestoreAcquiredRewardRelicPatch
    {
        private static bool Prefix(RelicReward __instance, ref Task<bool> __result)
        {
            if (ReferenceEquals(Current.Value?.RewardSource, __instance) || __instance.GetType() != typeof(RelicReward) ||
                __instance.Player.RunState.CurrentRoom is not (CombatRoom { IsPreFinished: true } or EventRoom) ||
                __instance.Relic is not { } relic || !(SelectOnObtain.Contains(relic.GetType()) || OpensRewardOffer(relic)))
                return true;

            var player = __instance.Player;
            Snapshot? saved = RelayPendingCardReward.StartingRelic(__instance);
            RelayNestedRewards.Snapshot? nested = RelayNestedRewards.StartingFor(__instance);
            int? inventorySlot = nested?.InventorySlot ?? saved?.Relic?.Slot;
            if (inventorySlot is int slot)
            {
                var owned = player.Relics.ElementAtOrDefault(slot);
                string? expected = nested?.RelicId ?? saved?.Relic?.Id;
                if (owned == null || owned.GetType() != relic.GetType() || owned.Id.Entry != expected ||
                    saved?.Candidates.Any(index => index >= player.Deck.Cards.Count) == true ||
                    nested != null && !OpensRewardOffer(owned))
                    throw new InvalidDataException("已取得的奖励遗物与原库存槽位不一致。");
                relic = owned;
                AccessTools.Field(typeof(RelicReward), "_relic").SetValue(__instance, owned);
            }

            Work work = new(null, RewardRelicOption, AncientRelicCallback, saved, player) { Relic = relic, RewardSource = __instance };
            RewardRelics.Remove(__instance);
            RewardRelics.Add(__instance, work);
            __result = SelectAsync(__instance, work, relic, saved != null, nested);
            return false;
        }

        private static async Task<bool> SelectAsync(RelicReward reward, Work work, RelicModel relic, bool restoring,
            RelayNestedRewards.Snapshot? nested)
        {
            bool success = false;
            try
            {
                await RunTracked(work, async () =>
                {
                    if (!restoring && nested == null)
                    {
                        success = await (Task<bool>)AccessTools.Method(typeof(RelicReward), "OnSelect").Invoke(reward, null)!;
                        return;
                    }

                    // Obtain already wrote the relic to inventory, history and grab bags.
                    if (nested != null)
                    {
                        Task pending = RelayNestedRewards.Resume(reward, nested);
                        work.Opened = true;
                        await pending;
                    }
                    else
                    {
                        await relic.AfterObtained();
                    }
                    AccessTools.PropertySetter(typeof(RelicReward), nameof(RelicReward.ClaimedRelic)).Invoke(reward, [relic]);
                    AccessTools.Field(typeof(RelicReward), "_wasTaken").SetValue(reward, true);
                    success = true;
                });
                return success;
            }
            finally { RewardRelics.Remove(reward); }
        }
    }
}
