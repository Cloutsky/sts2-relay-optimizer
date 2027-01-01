using System.Reflection;
using System.Runtime.CompilerServices;
using HarmonyLib;
using MegaCrit.Sts2.Core.Entities.Multiplayer;
using MegaCrit.Sts2.Core.Multiplayer;
using MegaCrit.Sts2.Core.Multiplayer.Game;
using MegaCrit.Sts2.Core.Multiplayer.Game.Lobby;
using MegaCrit.Sts2.Core.Multiplayer.Messages.Lobby;
using MegaCrit.Sts2.Core.Multiplayer.Transport;
using MegaCrit.Sts2.Core.Platform;
using MegaCrit.Sts2.Core.Runs;

namespace Sts2RelayOptimizer;

// The Steam host knows every peer's handshake. A client only knows its host.
// Freeze the intersection at launch so losing a vanilla peer cannot change the rules mid-run.
internal static class RelayRoomFeatures
{
    private const string Capability = "sts2_relay_optimizer_room-1";
    private const string Rejoin = "sts2_relay_optimizer_steam_rejoin-1";
    private static ReadOnlySpan<byte> Magic => "\u001fSTS2RelayRoom\u0001"u8;

    [Flags]
    internal enum Features : byte { None = 0, TurnSync = 1, Recovery = 2 }

    private sealed class Session
    {
        internal Features Offered;
        internal Features Enabled;
        internal bool Sealed;
        internal HashSet<ulong>? SavedPlayers;
    }

    private static readonly ConditionalWeakTable<INetGameService, Session> Sessions = new();

    // A capability means the implementation exists. Settings that require consent use
    // a separate opt-in or omit the optional capability entirely for legacy peers.
    private static readonly string[] Capabilities =
    [
        Capability,
        RelayLobbyChannel.Capability,
        RelayMapVoteResync.ResumeCapability,
        RelayActChangeResync.ResumeCapability,
        RelayEventCombatResync.Capability,
        RelayEventPageResync.Capability,
        RelayPendingEventChoice.Capability,
        RelayPendingEventChoice.RelicCapability,
        RelayEventRewardOffer.Capability,
        RelayCrystalSphereRecovery.Capability,
        RelayBlitzShopResync.Capability,
        RelaySettledTreasureResync.Capability,
        RelaySpecialEventResync.Capability,
        RelayPendingCardReward.Capability,
        RelayPendingCardReward.RewardGroupsCapability,
        RelayPendingCardReward.ProgressCapability,
        RelayPendingDeckChoice.Capability,
        RelayPendingCardReward.ParallelCapability,
        RelayRewardRestorer.SlotsCapability,
        RelayEventRewardOffer.ChoiceCapability,
        RelayPendingCardReward.AcquiredRelicCapability,
        RelayPendingDeckChoice.ShopRelicCapability,
        RelayPendingDeckChoice.ShopRelicOfferCapability,
    ];

    internal static void Advertise(List<string> mods)
    {
        RelayQuickSl.Advertise(mods);
        foreach (string capability in Capabilities)
            if (!mods.Contains(capability)) mods.Add(capability);
        Set(RelayLargeRooms.Capability, RelayLargeRooms.Available);
        Set(Rejoin, RelayConfig.ReconnectEnabled);
        Set(RelayTreasureFight.Capability, RelayConfig.TreasureFightEnabled);

        void Set(string flag, bool enabled)
        {
            if (!enabled) mods.RemoveAll(item => item == flag);
            else if (!mods.Contains(flag)) mods.Add(flag);
        }
    }

    internal static Features Offered(PeerVersionInfo version)
    {
        if (version.otherMods?.Contains(Capability) != true) return Features.None;
        return version.otherMods.Contains(Rejoin) ? Features.TurnSync | Features.Recovery : Features.TurnSync;
    }

    private static bool IsRelay(INetGameService service) => service is
        NetHostGameService { NetHost: WebSocketNetHost } or NetClientGameService { NetClient: WebSocketNetClient };

    private static Features Active(INetGameService service) =>
        Sessions.TryGetValue(service, out var session) ? session.Enabled : Features.None;

    internal static bool SyncTurns(INetGameService? service) => service != null &&
        (IsRelay(service) || Active(service).HasFlag(Features.TurnSync));

    internal static bool CanRecover(INetGameService? service) => service != null &&
        (IsRelay(service) ? RelayRejoinPolicy.Enabled : Active(service).HasFlag(Features.Recovery));

    internal static bool CanRecoverRun => CanRecover(RunManager.Instance.NetService);

    // The relay can re-enable recovery when an opted-out seat expires. Keep its handlers
    // attached, while native rooms commit to one decision for the lifetime of the run.
    internal static bool ListenForRecovery(INetGameService service) =>
        IsRelay(service) ? RelayConfig.ReconnectEnabled : CanRecover(service);

    [HarmonyPatch(typeof(LoadRunLobby), nameof(LoadRunLobby.AddLocalHostPlayer))]
    private static class LoadedSeats
    {
        private static void Postfix(LoadRunLobby __instance)
        {
            if (__instance.NetService is NetHostGameService { Platform: PlatformType.Steam } host)
                Sessions.GetOrCreateValue(host).SavedPlayers = __instance.Run.Players.Select(p => p.NetId).ToHashSet();
        }
    }

    // Both begin messages are reliable. Send the policy immediately before the native message,
    // after the lobby has accepted the final ready check (including load confirmation).
    [HarmonyPatch]
    private static class BeforeLaunch
    {
        private static IEnumerable<MethodBase> TargetMethods()
        {
            var send = typeof(NetHostGameService).GetMethods().Single(method =>
                method.Name == nameof(NetHostGameService.SendMessage) && method.IsGenericMethodDefinition &&
                method.GetParameters().Length == 1);
            yield return send.MakeGenericMethod(typeof(LobbyBeginRunMessage));
            yield return send.MakeGenericMethod(typeof(LobbyBeginLoadedRunMessage));
        }

        private static void Prefix(NetHostGameService __instance)
        {
            if (__instance.Platform != PlatformType.Steam || !__instance.IsConnected) return;
            var session = Sessions.GetOrCreateValue(__instance);
            if (session.Sealed) return;
            session.Sealed = true;
            var peers = __instance.ConnectedPeers.Where(p => p.readyForBroadcasting).ToArray();
            if (peers.Length == 0 || session.SavedPlayers != null &&
                !session.SavedPlayers.SetEquals(peers.Select(p => p.peerId).Append(__instance.NetId))) return;

            Features enabled = Offered(__instance.LocalVersion);
            foreach (var peer in peers) enabled &= Offered(peer.versionInfo);
            if (enabled == Features.None) return;
            for (int i = 0; i < peers.Length; i++)
            {
                if (Send(__instance, peers[i].peerId, enabled)) continue;
                // Withdraw any partial offer before the game's launch message.
                for (int j = 0; j < i; j++) Send(__instance, peers[j].peerId, Features.None);
                return;
            }
            session.Enabled = enabled;
        }
    }

    private static bool Send(NetHostGameService host, ulong peer, Features enabled)
    {
        byte[] packet = [.. Magic, (byte)enabled];
        try
        {
            host.NetHost!.SendMessageToClient(peer, packet, packet.Length, NetTransferMode.Reliable);
            return true;
        }
        catch (Exception error)
        {
            RelayLog.Warn($"房间功能协商发送失败：{error.Message}");
            return false;
        }
    }

    [HarmonyPatch(typeof(NetClientGameService), nameof(NetClientGameService.HandshakeSucceeded))]
    private static class HostOffer
    {
        private static void Prefix(NetClientGameService __instance, PeerVersionInfo versionInfo)
        {
            Sessions.Remove(__instance);
            if (__instance.Platform == PlatformType.Steam)
                Sessions.GetOrCreateValue(__instance).Offered = Offered(versionInfo) & Offered(__instance.LocalVersion);
        }
    }

    [HarmonyPatch(typeof(NetClientGameService), nameof(NetClientGameService.OnPacketReceived))]
    private static class Receive
    {
        private static bool Prefix(NetClientGameService __instance, ulong senderId, byte[] packetBytes)
        {
            if (!packetBytes.AsSpan().StartsWith(Magic)) return true;
            if (packetBytes.Length == Magic.Length + 1 && __instance.IsConnected &&
                senderId == __instance.HostNetId && Sessions.TryGetValue(__instance, out var session) && !session.Sealed)
            {
                Features requested = (Features)packetBytes[^1];
                if (requested == Features.None ||
                    requested.HasFlag(Features.TurnSync) && (requested & session.Offered) == requested)
                    session.Enabled = requested;
            }
            return false;
        }
    }

    // Steam sends InitialGameInfo immediately on connect. The returning client must know
    // whether to subscribe to our snapshot before it sends the native rejoin request.
    [HarmonyPatch(typeof(RunLobby), "OnConnectedToClientAsHost")]
    private static class ReturningPeer
    {
        private static bool Prefix(RunLobby __instance, ulong playerId, INetGameService ____netService)
        {
            if (____netService is not NetHostGameService { Platform: PlatformType.Steam } host ||
                RunManager.Instance.RunLobby != __instance || !CanRecover(host) ||
                RunManager.Instance.DebugOnlyGetState()?.GetPlayer(playerId) == null) return true;
            if (host.GetVersionInfoForPeer(playerId) is not { } version || !Offered(version).HasFlag(Features.Recovery))
            {
                host.DisconnectClient(playerId, NetError.RunInProgress);
                return false;
            }
            RelayRejoinCoordinator.ResetHostPeerRecovery(playerId);
            if (Send(host, playerId, Active(host))) return true;
            host.DisconnectClient(playerId, NetError.TryAgainLater);
            return false;
        }
    }

    [HarmonyPatch(typeof(NetHostGameService), nameof(NetHostGameService.OnPeerDisconnected))]
    private static class DisconnectedPeer
    {
        private static void Postfix(NetHostGameService __instance, ulong peerId)
        {
            if (__instance.Platform != PlatformType.Steam || !ReferenceEquals(RunManager.Instance.NetService, __instance) ||
                !CanRecover(__instance) || __instance.ConnectedPeers.Any(p => p.peerId == peerId)) return;
            RelayRejoinCoordinator.ResetHostPeerRecovery(peerId);
            if (RunManager.Instance.DebugOnlyGetState()?.GetPlayer(peerId) != null)
                RelayRejoinCoordinator.MarkClientOfflineAndTryAdvance(peerId);
        }
    }

    internal static void Seal(INetGameService service)
    {
        if (service.Platform == PlatformType.Steam) Sessions.GetOrCreateValue(service).Sealed = true;
    }

    internal static void Clear(INetGameService? service)
    {
        if (service != null) Sessions.Remove(service);
    }
}
