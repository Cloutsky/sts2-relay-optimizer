using System.Reflection;
using System.Runtime.CompilerServices;
using HarmonyLib;
using MegaCrit.Sts2.Core.Entities.Multiplayer;
using MegaCrit.Sts2.Core.Multiplayer.Game;
using MegaCrit.Sts2.Core.Runs;

namespace Sts2RelayOptimizer;

/// <summary>
/// AbstractRoom.Id is deliberately not stable across save/load. A rejoining client
/// rebuilds only the active room, so a nested room can become id 0 locally while the
/// host still identifies it as id 1 or higher. During restore, accept location-
/// targeted messages for any room at the restored map coordinate; otherwise the
/// client permanently buffers every action broadcast by the host after rejoin.
/// </summary>
internal static class RelayRejoinLocationCompatibility
{
    private const int MaxRestoredRoomId = 32;
    private static readonly FieldInfo? VisitedLocationsField =
        AccessTools.Field(typeof(RunLocationTargetedMessageBuffer), "_visitedLocations");
    private static readonly ConditionalWeakTable<RunLocationTargetedMessageBuffer, LocationScope>
        Scopes = new();

    private sealed class LocationScope(MapLocation map, ISet<RunLocation> visitedLocations)
    {
        public MapLocation Map { get; } = map;
        public ISet<RunLocation> VisitedLocations { get; } = visitedLocations;
        public HashSet<RunLocation> AddedLocations { get; } = new();
    }

    public static RunLocationTargetedMessageBuffer? Arm(MapLocation restoredMapLocation)
    {
        if (RunManager.Instance.NetService.Type != NetGameType.Client)
        {
            return null;
        }
        RunLocationTargetedMessageBuffer buffer = RunManager.Instance.RunLocationTargetedBuffer;
        if (VisitedLocationsField?.GetValue(buffer) is not ISet<RunLocation> visitedLocations)
        {
            RelayLog.Warn("无法扩展重连后的房间位置兼容集合。");
            return null;
        }
        Disarm(buffer);
        LocationScope scope = new(restoredMapLocation, visitedLocations);
        Scopes.Add(buffer, scope);
        ExpandVisitedLocations(scope);
        RelayLog.Info(
            $"重连房间位置兼容：{scope.Map} 已接受 0..{MaxRestoredRoomId} 号房间。");
        return buffer;
    }

    public static void OnLocationChanged(
        RunLocationTargetedMessageBuffer buffer,
        RunLocation location)
    {
        if (!Scopes.TryGetValue(buffer, out LocationScope? scope))
        {
            return;
        }
        if (!location.mapLocation.Equals(scope.Map))
        {
            Disarm(buffer);
            return;
        }
        if (RelayRoomFeatures.CanRecoverRun)
        {
            ExpandVisitedLocations(scope);
        }
    }

    private static void ExpandVisitedLocations(LocationScope scope)
    {
        for (int roomId = 0; roomId <= MaxRestoredRoomId; roomId++)
        {
            RunLocation roomLocation = new(scope.Map, roomId);
            if (scope.VisitedLocations.Add(roomLocation))
            {
                scope.AddedLocations.Add(roomLocation);
            }
        }
    }

    public static void Disarm(RunLocationTargetedMessageBuffer? buffer)
    {
        if (buffer == null || !Scopes.TryGetValue(buffer, out LocationScope? scope))
        {
            return;
        }
        Scopes.Remove(buffer);
        foreach (RunLocation location in scope.AddedLocations)
        {
            scope.VisitedLocations.Remove(location);
        }
    }
}

internal static class RelayRejoinLocationCompatibilityPatches
{
    [HarmonyPatch(
        typeof(RunLocationTargetedMessageBuffer),
        nameof(RunLocationTargetedMessageBuffer.OnLocationChanged))]
    private static class ArmLocationCompatibilityPatch
    {
        private static void Postfix(
            RunLocationTargetedMessageBuffer __instance,
            RunLocation location)
        {
            RelayRejoinLocationCompatibility.OnLocationChanged(
                __instance,
                location);
        }
    }
}
