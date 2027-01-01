using System.Runtime.CompilerServices;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using HarmonyLib;
using MegaCrit.Sts2.Core.Combat;
using MegaCrit.Sts2.Core.Commands;
using MegaCrit.Sts2.Core.Context;
using MegaCrit.Sts2.Core.Entities.Players;
using MegaCrit.Sts2.Core.GameActions;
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
                !RelayRoomFeatures.SyncTurns(runManager.NetService) ||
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
        private static void Prefix(
            Player player,
            ref bool canBackOut,
            out int __state)
        {
            __state = 0;
            if (!RelayRoomFeatures.SyncTurns(RunManager.Instance.NetService)) return;
            if (player.Creature.IsDead)
            {
                canBackOut = false;
            }

            __state = ForcedTurnEndState.SynchronizeDeadPlayers(
                CombatManager.Instance,
                player);
            if (__state > 0)
            {
                RelayLog.Info(
                    $"已补齐死亡玩家的结束回合状态：玩家 {player.NetId}，补齐 {__state} 人。");
            }

            if (ForcedTurnEndState.IsForcedCurrentTurn(player))
            {
                canBackOut = false;
            }
        }

        private static void Postfix(int __state)
        {
            if (__state > 0)
            {
                RelayStateRestorer.CompletePendingEndTurnSignalIfReady();
            }
        }
    }

    [HarmonyPatch(typeof(CombatManager), nameof(CombatManager.CanUnEndTurn))]
    private static class PreventForcedEndTurnUndoPatch
    {
        private static bool Prefix(Player player, ref bool __result)
        {
            if (!RelayRoomFeatures.SyncTurns(RunManager.Instance.NetService) ||
                !ForcedTurnEndState.IsForcedCurrentTurn(player))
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
    private static readonly FieldInfo? CombatTurnStateField =
        AccessTools.Field(typeof(CombatManager), "_turnState");
    private static readonly PropertyInfo? ReadyLockProperty =
        CombatTurnStateField?.FieldType.GetProperty("ReadyLock");
    private static readonly PropertyInfo? PlayersReadyToEndTurnProperty =
        CombatTurnStateField?.FieldType.GetProperty("PlayersReadyToEndTurn");
    private static readonly PropertyInfo? PlayersThatCannotUnEndTurnProperty =
        CombatTurnStateField?.FieldType.GetProperty(
            "PlayersThatCannotUnEndTurn");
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

    public static int SynchronizeDeadPlayers(
        CombatManager manager,
        Player? currentPlayer)
    {
        CombatState? combat = manager.DebugOnlyGetState();
        object? turnState = CombatTurnStateField?.GetValue(manager);
        if (!manager.IsInProgress ||
            combat?.CurrentSide != CombatSide.Player ||
            turnState == null ||
            ReadyLockProperty?.GetValue(turnState) is not Lock readyLock ||
            PlayersReadyToEndTurnProperty?.GetValue(turnState)
                is not ISet<Player> readyToEndTurn ||
            PlayersThatCannotUnEndTurnProperty?.GetValue(turnState)
                is not ISet<Player> cannotUnEndTurn)
        {
            return 0;
        }

        using (readyLock.EnterScope())
        {
            return AddDeadPlayersToEndTurnSets(
                combat.Players,
                readyToEndTurn,
                cannotUnEndTurn,
                currentPlayer);
        }
    }

    internal static int AddDeadPlayersToEndTurnSets(
        IEnumerable<Player> players,
        ISet<Player> readyToEndTurn,
        ISet<Player> cannotUnEndTurn,
        Player? excludedPlayer = null)
    {
        int synchronized = 0;
        foreach (Player player in players)
        {
            if (ReferenceEquals(player, excludedPlayer) ||
                !player.Creature.IsDead)
            {
                continue;
            }

            if (readyToEndTurn.Add(player))
            {
                synchronized++;
            }
            cannotUnEndTurn.Add(player);
        }
        return synchronized;
    }
}
