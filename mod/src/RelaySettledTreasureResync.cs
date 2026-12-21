using System.Reflection;
using System.Runtime.CompilerServices;
using Godot;
using HarmonyLib;
using MegaCrit.Sts2.Core.Assets;
using MegaCrit.Sts2.Core.Commands;
using MegaCrit.Sts2.Core.Entities.Players;
using MegaCrit.Sts2.Core.Models;
using MegaCrit.Sts2.Core.Multiplayer.Game;
using MegaCrit.Sts2.Core.Nodes;
using MegaCrit.Sts2.Core.Nodes.CommonUi;
using MegaCrit.Sts2.Core.Nodes.Rooms;
using MegaCrit.Sts2.Core.Nodes.Screens.Map;
using MegaCrit.Sts2.Core.Nodes.Screens.ScreenContext;
using MegaCrit.Sts2.Core.Nodes.TreasureRooms;
using MegaCrit.Sts2.Core.Rooms;
using MegaCrit.Sts2.Core.Runs;

namespace Sts2RelayOptimizer;

internal static class RelaySettledTreasureResync
{
    internal const string Capability = "sts2_relay_optimizer_treasure_settled-1";
    private static readonly FieldInfo ProceedStateField = AccessTools.Field(typeof(NTreasureRoom), "_proceedButtonState");
    private static readonly object ProceedState = Enum.Parse(ProceedStateField.FieldType, "Proceed");
    internal static readonly int ProceedStateValue = Convert.ToInt32(ProceedState);
    private static readonly ConditionalWeakTable<TreasureRoom, Settlement> Settlements = new();

    private sealed class Settlement
    {
        public HashSet<ulong> GoldCompleted { get; } = new();
        public int Pending { get; set; }
        public bool Failed { get; set; }
        public bool Restored { get; set; }
    }

    private sealed record RewardWork(Settlement Settlement, ulong? GoldPlayer);

    internal static bool IsSettledSnapshot(RelayRoomResumeState state) =>
        state.roomType == RoomType.Treasure && state.treasureProceedState == ProceedStateValue &&
        !state.treasureCollectionOpen && state.treasureRounds == 0 && state.treasureCurrentRound == 0 &&
        state.treasureRelics is { Count: 0 } && state.treasureVotes is { Count: 0 };

    internal static bool HasSettledPresentation() =>
        NRun.Instance?.TreasureRoom is { } scene && Equals(ProceedStateField.GetValue(scene), ProceedState) &&
        RunManager.Instance.TreasureRoomRelicSynchronizer.CurrentRelics == null;

    internal static bool CanCapture(TreasureRoom room, RunState run)
    {
        if (!HasSettledPresentation() || !HasSettledRewards(room, run.Players.Select(player => player.NetId)))
        {
            return false;
        }
        var rewards = RelayRewardRestorer.CaptureActiveRewards();
        return rewards.Count == run.Players.Count && rewards.All(player => player.activeSets.Count == 0);
    }

    internal static bool HasSettledRewards(TreasureRoom room, IEnumerable<ulong> players)
    {
        if (!Settlements.TryGetValue(room, out Settlement? settlement))
        {
            return false;
        }
        lock (settlement)
        {
            return settlement.Pending == 0 && !settlement.Failed &&
                (settlement.Restored || players.All(settlement.GoldCompleted.Contains));
        }
    }

    internal static bool IsRestored(TreasureRoom room) =>
        Settlements.TryGetValue(room, out Settlement? settlement) && settlement.Restored;

    internal static void MarkRestored(TreasureRoom room) => Settlements.Add(room, new Settlement { Restored = true });

    private static async Task RestoreRoomAsync(TreasureRoom room, IRunState run)
    {
        // The loaded players and their history already contain the results of this chest.
        MarkRestored(room);
        AccessTools.Field(typeof(TreasureRoom), "_runState").SetValue(room, run);
        await PreloadManager.LoadRoomTreasureAssets(run.Act);
        NRun.Instance?.SetCurrentRoom(NTreasureRoom.Create(room, run));
    }

    internal static void RestorePresentation()
    {
        NTreasureRoom scene = NRun.Instance?.TreasureRoom
            ?? throw new InvalidDataException("已结算宝箱房间尚未准备完成。");
        NTreasureButton chest = scene.GetNode<NTreasureButton>("%Chest");
        chest.Disable();
        chest.MouseFilter = Control.MouseFilterEnum.Ignore;
        chest.AnimIn();
        ProceedStateField.SetValue(scene, ProceedState);
        scene.ProceedButton.UpdateText(NProceedButton.ProceedLoc);
        NMapScreen.Instance?.SetTravelEnabled(enabled: true);
        if (ActiveScreenContext.Instance.IsCurrent(scene))
        {
            scene.ProceedButton.Enable();
        }
    }

    private static RewardWork Track(TreasureRoom room, ulong? goldPlayer = null)
    {
        Settlement settlement = Settlements.GetOrCreateValue(room);
        lock (settlement)
        {
            settlement.Pending++;
        }
        return new RewardWork(settlement, goldPlayer);
    }

    private static async Task<T> TrackCompletionAsync<T>(Task<T> task, RewardWork work)
    {
        bool success = false;
        try
        {
            T result = await task;
            success = true;
            return result;
        }
        finally
        {
            Settlement settlement = work.Settlement;
            lock (settlement)
            {
                settlement.Pending--;
                settlement.Failed |= !success;
                if (success && work.GoldPlayer is ulong id)
                {
                    settlement.GoldCompleted.Add(id);
                }
            }
        }
    }

    [HarmonyPatch(typeof(RunManager), "EnterRoomInternal")]
    private static class SkipEntryEffectsPatch
    {
        private static void Prefix(AbstractRoom room, ref bool isRestoringRoomStackBase)
        {
            if (room is TreasureRoom && RelayStateRestorer.IsRestoringSettledTreasure())
            {
                isRestoringRoomStackBase = true;
            }
        }
    }

    [HarmonyPatch(typeof(TreasureRoom), nameof(TreasureRoom.EnterInternal))]
    private static class RestoreSettledRoomPatch
    {
        private static bool Prefix(TreasureRoom __instance, IRunState? runState, bool isRestoringRoomStackBase, ref Task __result)
        {
            if (!isRestoringRoomStackBase || runState == null || !RelayStateRestorer.IsRestoringSettledTreasure())
            {
                return true;
            }
            __result = RestoreRoomAsync(__instance, runState);
            return false;
        }
    }

    [HarmonyPatch(typeof(OneOffSynchronizer), "DoTreasureRoomRewards")]
    private static class TrackGoldPatch
    {
        private static bool Prefix(Player player, ref Task<int> __result, out RewardWork? __state)
        {
            __state = null;
            if (player.RunState.CurrentRoom is not TreasureRoom room)
            {
                return true;
            }
            if (IsRestored(room))
            {
                __result = Task.FromResult(0);
                return false;
            }
            __state = Track(room, player.NetId);
            return true;
        }

        private static void Postfix(ref Task<int> __result, RewardWork? __state)
        {
            if (__state != null)
            {
                __result = TrackCompletionAsync(__result, __state);
            }
        }
    }

    [HarmonyPatch(typeof(RelicCmd), nameof(RelicCmd.Obtain), [typeof(RelicModel), typeof(Player), typeof(int)])]
    private static class TrackRelicAwardsPatch
    {
        private static void Prefix(Player player, out RewardWork? __state) =>
            __state = player.RunState.CurrentRoom is TreasureRoom room ? Track(room) : null;

        private static void Postfix(ref Task<RelicModel> __result, RewardWork? __state)
        {
            if (__state != null)
            {
                __result = TrackCompletionAsync(__result, __state);
            }
        }
    }
}
