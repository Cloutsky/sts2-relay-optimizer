using System.Reflection;
using Godot;
using HarmonyLib;
using MegaCrit.Sts2.Core.Multiplayer.Game;
using MegaCrit.Sts2.Core.Nodes.CommonUi;
using MegaCrit.Sts2.Core.Nodes.Screens;
using MegaCrit.Sts2.Core.Nodes.Screens.Overlays;
using MegaCrit.Sts2.Core.Rooms;
using MegaCrit.Sts2.Core.Runs;

namespace Sts2RelayOptimizer;

internal sealed record RelayActChangeResumeState(
    int ActIndex, int LastTransitioningActIndex, List<ulong> ReadyPlayerIds);

internal static class RelayActChangeResync
{
    internal const string ResumeCapability = "sts2_relay_optimizer_act_change_resume-1";

    private static readonly FieldInfo ReadyPlayersField =
        AccessTools.Field(typeof(ActChangeSynchronizer), "_readyPlayers");
    private static readonly FieldInfo LastTransitionField =
        AccessTools.Field(typeof(ActChangeSynchronizer), "_lastTransitioningActIndex");
    private static readonly FieldInfo DisableProceedField =
        AccessTools.Field(typeof(NRewardsScreen), "_disableProceedForever");

    internal static RelayActChangeResumeState? Capture(RunState run)
    {
        if (!IsAtBossRewards(run))
        {
            return null;
        }
        RelayActChangeResumeState state = ReadState(run, RunManager.Instance.ActChangeSynchronizer);
        return state.ReadyPlayerIds.Count > 0 ? state : null;
    }

    internal static RelayActChangeResumeState ReadState(RunState run, ActChangeSynchronizer synchronizer)
    {
        List<bool> ready = GetReadyPlayers(run, synchronizer);
        return new RelayActChangeResumeState(run.CurrentActIndex,
            (int)LastTransitionField.GetValue(synchronizer)!,
            run.Players.Where((_, index) => ready[index]).Select(player => player.NetId).ToList());
    }

    internal static void Restore(RunState run, RelayActChangeResumeState state)
    {
        if (!IsAtBossRewards(run) || NOverlayStack.Instance?.Peek() is not NRewardsScreen)
        {
            throw new InvalidDataException("恢复后的房间不在首领换幕等待点。");
        }
        ApplyState(run, RunManager.Instance.ActChangeSynchronizer, state);
    }

    internal static void ApplyState(RunState run, ActChangeSynchronizer synchronizer, RelayActChangeResumeState state)
    {
        List<bool> slots = GetReadyPlayers(run, synchronizer);
        HashSet<ulong> readyIds = state.ReadyPlayerIds.ToHashSet();
        if (state.ActIndex != run.CurrentActIndex || state.LastTransitioningActIndex < -1 ||
            state.LastTransitioningActIndex >= state.ActIndex || readyIds.Count != state.ReadyPlayerIds.Count ||
            readyIds.Count == 0 || readyIds.Count >= slots.Count ||
            !readyIds.IsSubsetOf(run.Players.Select(player => player.NetId)))
        {
            throw new InvalidDataException("换幕准备状态与恢复后的幕或玩家席位不一致。");
        }

        // OnPlayerReady can start the next act. Restore the slots without replaying the votes.
        for (int i = 0; i < slots.Count; i++)
        {
            slots[i] = readyIds.Contains(run.Players[i].NetId);
        }
        LastTransitionField.SetValue(synchronizer, state.LastTransitioningActIndex);
    }

    internal static void ShowWaiting(NRewardsScreen screen)
    {
        DisableProceedField.SetValue(screen, true);
        screen.GetNode<NProceedButton>("ProceedButton").Disable();
        screen.GetNode<Control>("%WaitingForOtherPlayers").Show();
    }

    internal static string IncludeFingerprint(string roomFingerprint, RelayActChangeResumeState? state) =>
        state == null ? roomFingerprint : FormattableString.Invariant(
            $"{roomFingerprint}|act:{state.ActIndex}:{state.LastTransitioningActIndex}:{string.Join(",", state.ReadyPlayerIds.Order())}");

    private static bool IsAtBossRewards(RunState run) =>
        run.CurrentRoom is CombatRoom { IsPreFinished: true, RoomType: RoomType.Boss } &&
        run.CurrentMapPoint == (run.Map.SecondBossMapPoint ?? run.Map.BossMapPoint);

    private static List<bool> GetReadyPlayers(RunState run, ActChangeSynchronizer synchronizer) =>
        ReadyPlayersField.GetValue(synchronizer) is List<bool> ready && ready.Count == run.Players.Count
            ? ready : throw new InvalidDataException("无法读取换幕准备席位。");
}
