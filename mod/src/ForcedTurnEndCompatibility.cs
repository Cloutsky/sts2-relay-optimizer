using System.Runtime.CompilerServices;
using System.Threading.Tasks;
using HarmonyLib;
using MegaCrit.Sts2.Core.Combat;
using MegaCrit.Sts2.Core.Commands;
using MegaCrit.Sts2.Core.Context;
using MegaCrit.Sts2.Core.Entities.Players;
using MegaCrit.Sts2.Core.GameActions;
using MegaCrit.Sts2.Core.Multiplayer.Game;
using MegaCrit.Sts2.Core.Runs;

namespace Sts2RelayOptimizer;

internal static class ForcedTurnEndCompatibilityPatches
{
    [HarmonyPatch(typeof(PlayerCmd), nameof(PlayerCmd.EndTurn))]
    private static class SynchronizeForcedEndTurnPatch
    {
        private static bool Prefix(
            Player player,
            bool canBackOut,
            Func<Task>? actionDuringEnemyTurn)
        {
            if (canBackOut || actionDuringEnemyTurn != null)
            {
                return true;
            }

            RunManager? runManager = RunManager.Instance;
            if (runManager == null ||
                runManager.NetService.Type is not
                    (NetGameType.Host or NetGameType.Client) ||
                player.PlayerCombatState == null)
            {
                return true;
            }

            int turnNumber = player.PlayerCombatState.TurnNumber;
            if (turnNumber < 0)
            {
                return true;
            }

            bool firstForcedEnd = ForcedTurnEndState.TryMark(
                player,
                turnNumber);

            if (LocalContext.IsMe(player) && firstForcedEnd)
            {
                RelayLog.Info(
                    $"强制结束回合已转为同步动作：玩家 {player.NetId}，回合 {turnNumber}。");
                runManager.ActionQueueSynchronizer.RequestEnqueue(
                    new EndPlayerTurnAction(player, turnNumber));
            }

            return false;
        }
    }

    [HarmonyPatch(typeof(CombatManager), nameof(CombatManager.SetReadyToEndTurn))]
    private static class PreserveForcedEndTurnPatch
    {
        private static void Prefix(Player player, ref bool canBackOut)
        {
            if (ForcedTurnEndState.IsForcedCurrentTurn(player))
            {
                canBackOut = false;
            }
        }
    }

    [HarmonyPatch(typeof(CombatManager), nameof(CombatManager.CanUnEndTurn))]
    private static class PreventForcedEndTurnUndoPatch
    {
        private static bool Prefix(Player player, ref bool __result)
        {
            if (!ForcedTurnEndState.IsForcedCurrentTurn(player))
            {
                return true;
            }

            __result = false;
            return false;
        }
    }
}

internal static class ForcedTurnEndState
{
    private static readonly object Sync = new();
    private static readonly ConditionalWeakTable<Player, Marker> Markers = new();
    private static readonly ConditionalWeakTable<Player, Marker>.CreateValueCallback
        CreateMarker = _ => new Marker();

    private sealed class Marker
    {
        public CombatId? CombatId { get; set; }

        public int TurnNumber { get; set; } = -1;
    }

    public static bool TryMark(Player player, int turnNumber)
    {
        CombatId? combatId = CombatManager.Instance.CurrentCombatId;
        if (!combatId.HasValue)
        {
            return false;
        }

        lock (Sync)
        {
            Marker marker = Markers.GetValue(player, CreateMarker);
            if (marker.CombatId == combatId &&
                marker.TurnNumber == turnNumber)
            {
                return false;
            }

            marker.CombatId = combatId;
            marker.TurnNumber = turnNumber;
            return true;
        }
    }

    public static bool IsForcedCurrentTurn(Player player)
    {
        if (player.PlayerCombatState == null)
        {
            return false;
        }

        lock (Sync)
        {
            return Markers.TryGetValue(player, out Marker? marker) &&
                marker.CombatId == CombatManager.Instance.CurrentCombatId &&
                marker.TurnNumber == player.PlayerCombatState.TurnNumber;
        }
    }
}
