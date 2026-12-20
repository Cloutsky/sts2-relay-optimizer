using System.Reflection;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using HarmonyLib;
using MegaCrit.Sts2.Core.Multiplayer;
using MegaCrit.Sts2.Core.Multiplayer.Game;
using MegaCrit.Sts2.Core.Multiplayer.Transport;

namespace Sts2RelayOptimizer;

internal sealed class RelayLobbyChannel(INetGameService service, Action<byte, ulong, JsonElement> receive)
{
    internal const string Capability = "sts2_relay_optimizer_lobby_channel-1";
    internal const byte Manifest = 1;
    internal const byte Roster = 2;
    internal const byte Reminder = 3;
    private const int MaxPayloadBytes = 320 * 1024;
    internal const int MaxManifestBytes = 64 * 1024;
    private static ReadOnlySpan<byte> Magic => "\u001fSTS2RelayLobby\u0001"u8;
    private static readonly ConditionalWeakTable<INetGameService, Session> Sessions = new();

    private sealed class Session
    {
        internal bool HostSupportsChannel;
        internal RelayLobbyChannel? Channel;
        internal readonly Dictionary<ulong, string> Names = new();
    }

    private static Session GetSession(INetGameService service) => Sessions.GetOrCreateValue(service);

    internal void Attach() => GetSession(service).Channel = this;

    internal void Detach()
    {
        Session session = GetSession(service);
        if (ReferenceEquals(session.Channel, this))
        {
            session.Channel = null;
        }
    }

    internal static bool TryGetName(INetGameService service, ulong playerId, out string name)
    {
        name = string.Empty;
        return Sessions.TryGetValue(service, out Session? session) && session.Names.TryGetValue(playerId, out name!);
    }

    internal void SetNames(IEnumerable<(ulong Id, string Name)> names)
    {
        Dictionary<ulong, string> directory = GetSession(service).Names;
        directory.Clear();
        foreach ((ulong id, string name) in names)
        {
            if (RelayNameDirectory.IsDisplayName(name, id))
            {
                directory[id] = name;
            }
        }
    }

    internal void Send(byte kind, JsonNode? payload = null, ulong except = 0)
    {
        if (!service.IsConnected)
        {
            return;
        }

        if (service is NetClientGameService { NetClient: { } transportClient } && GetSession(service).HostSupportsChannel)
        {
            byte[] packet = Encode(kind, payload);
            transportClient.SendMessageToHost(packet, packet.Length, NetTransferMode.Reliable);
        }
        else if (service is NetHostGameService { NetHost: { } transport } host)
        {
            byte[]? packet = null;
            foreach (var peer in host.ConnectedPeers)
            {
                if (peer.peerId != except && peer.readyForBroadcasting && SupportsChannel(peer.versionInfo))
                {
                    packet ??= Encode(kind, payload);
                    transport.SendMessageToClient(peer.peerId, packet, packet.Length, NetTransferMode.Reliable);
                }
            }
        }
    }

    private void Dispatch(byte kind, ulong senderId, JsonElement payload = default) => receive(kind, senderId, payload);

    private static byte[] Encode(byte kind, JsonNode? payload)
    {
        string? json = payload?.ToJsonString(RelayApi.JsonOptions);
        int bytes = json == null ? 0 : Encoding.UTF8.GetByteCount(json);
        byte[] packet = new byte[Magic.Length + 1 + bytes];
        Magic.CopyTo(packet);
        packet[Magic.Length] = kind;
        if (json != null)
        {
            Encoding.UTF8.GetBytes(json, packet.AsSpan(Magic.Length + 1));
        }
        return packet;
    }

    private static bool SupportsChannel(PeerVersionInfo version) =>
        version.otherMods?.Contains(Capability, StringComparer.Ordinal) == true;

    [HarmonyPatch(typeof(NetClientGameService), nameof(NetClientGameService.HandshakeSucceeded))]
    private static class HostCapabilityPatch
    {
        private static void Prefix(NetClientGameService __instance, PeerVersionInfo versionInfo)
        {
            Session session = GetSession(__instance);
            session.HostSupportsChannel = SupportsChannel(versionInfo);
            session.Names.Clear();
        }
    }

    [HarmonyPatch]
    private static class LobbyPacketPatch
    {
        private static IEnumerable<MethodBase> TargetMethods()
        {
            yield return AccessTools.Method(typeof(NetHostGameService), nameof(NetHostGameService.OnPacketReceived));
            yield return AccessTools.Method(typeof(NetClientGameService), nameof(NetClientGameService.OnPacketReceived));
        }

        private static bool Prefix(INetGameService __instance, ulong senderId, byte[] packetBytes)
        {
            if (!packetBytes.AsSpan().StartsWith(Magic))
            {
                return true;
            }

            // This optional packet is outside the game's dynamically numbered message table.
            // Consume late lobby packets even after the lobby has handed its transport to the run.
            Session session = GetSession(__instance);
            if (session.Channel is not { } channel || packetBytes.Length <= Magic.Length ||
                packetBytes.Length > Magic.Length + 1 + MaxPayloadBytes)
            {
                return false;
            }

            bool fromClient = __instance is NetHostGameService host && host.ConnectedPeers.Any(peer =>
                peer.peerId == senderId && peer.readyForBroadcasting && SupportsChannel(peer.versionInfo));
            bool fromHost = __instance is NetClientGameService client && client.IsConnected &&
                            session.HostSupportsChannel && senderId == client.HostNetId;
            byte kind = packetBytes[Magic.Length];
            ReadOnlySpan<byte> payload = packetBytes.AsSpan(Magic.Length + 1);
            if ((fromClient || fromHost) && kind == Reminder && payload.IsEmpty)
            {
                channel.Dispatch(kind, senderId);
            }
            else if ((fromClient && kind == Manifest && payload.Length <= MaxManifestBytes) ||
                     (fromHost && kind == Roster))
            {
                JsonDocument document;
                try
                {
                    document = JsonDocument.Parse(packetBytes.AsMemory(Magic.Length + 1));
                }
                catch (JsonException)
                {
                    return false;
                }
                using (document)
                {
                    channel.Dispatch(kind, senderId, document.RootElement);
                }
            }
            return false;
        }
    }
}

