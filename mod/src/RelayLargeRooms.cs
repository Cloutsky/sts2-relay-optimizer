using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.CompilerServices;
using HarmonyLib;
using MegaCrit.Sts2.Core.Entities.Multiplayer;
using MegaCrit.Sts2.Core.Modding;
using MegaCrit.Sts2.Core.Multiplayer;
using MegaCrit.Sts2.Core.Multiplayer.Game;
using MegaCrit.Sts2.Core.Multiplayer.Game.Lobby;
using MegaCrit.Sts2.Core.Multiplayer.Messages.Lobby;
using MegaCrit.Sts2.Core.Multiplayer.Serialization;

namespace Sts2RelayOptimizer;

// An opt-in relay lobby uses a single wire format from its first handshake.
// Only the owning host writer and negotiated client reader use wider fields.
internal static class RelayLargeRooms
{
    internal const int Capacity = 16;
    internal const string Capability = "sts2_relay_optimizer_large_lobby-1";
    private const string Hosting = "sts2_relay_optimizer_large_host-1";
    private static readonly ConditionalWeakTable<object, object> LargePackets = new();
    private static bool _installed;

    internal static bool External => ModManager.Mods.Any(mod =>
        mod.state == ModLoadState.Loaded &&
        string.Equals(mod.manifest?.id, "STS2-MultiplayerLimitBreak", StringComparison.OrdinalIgnoreCase));

    internal static bool Available => _installed && !External;

    internal static bool IsActive(INetGameService? service) => service switch
    {
        NetHostGameService { NetHost: WebSocketNetHost } host => Has(host.LocalVersion, Hosting),
        NetClientGameService { NetClient: WebSocketNetClient client } => client.LargeRoom,
        _ => false
    };

    internal static void Install()
    {
        // No mandatory dependency on a particular game's serializer IL.
        // If a target changes, none of the packet objects are opted in.
        try
        {
            Harmony harmony = new("codex.sts2_relay_optimizer.large_rooms");
            HarmonyMethod rewrite = new(typeof(RelayLargeRooms), nameof(RewriteLobbyWidth));
            foreach (Type type in new[] { typeof(StartRunLobbyPlayer),
                typeof(ClientLobbyJoinResponseMessage), typeof(LobbyBeginRunMessage) })
            {
                foreach (string method in new[] { "Serialize", "Deserialize" })
                    harmony.Patch(AccessTools.DeclaredMethod(type, method), transpiler: rewrite);
            }
            _installed = true;
        }
        catch (Exception error)
        {
            RelayLog.Warn($"大房间不可用，保留普通大厅：{error}");
        }
    }

    private static IEnumerable<CodeInstruction> RewriteLobbyWidth(
        IEnumerable<CodeInstruction> instructions, MethodBase original)
    {
        List<CodeInstruction> body = instructions.ToList();
        bool slot = original.DeclaringType == typeof(StartRunLobbyPlayer);
        bool writing = original.Name == "Serialize";
        string name = slot ? (writing ? "WriteInt" : "ReadInt") : (writing ? "WriteList" : "ReadList");
        int changes = 0;
        for (int i = 0; i + 1 < body.Count; i++)
        {
            if (!body[i].LoadsConstant(slot ? 2 : 3) ||
                body[i + 1].operand is not MethodInfo call || call.Name != name ||
                call.DeclaringType != (writing ? typeof(PacketWriter) : typeof(PacketReader)) ||
                (!slot && call.GetGenericArguments().SingleOrDefault() != typeof(StartRunLobbyPlayer)))
                continue;

            body[i].opcode = OpCodes.Ldarg_1;
            body[i].operand = null;
            body.Insert(++i, CodeInstruction.Call(typeof(RelayLargeRooms),
                slot ? nameof(SlotWidth) : nameof(CountWidth)));
            changes++;
        }
        if (changes != 1)
            throw new InvalidOperationException($"Unexpected {original.DeclaringType}.{original.Name} layout.");
        return body;
    }

    private static int SlotWidth(object packet) => LargePackets.TryGetValue(packet, out _) ? 4 : 2;
    private static int CountWidth(object packet) => LargePackets.TryGetValue(packet, out _) ? 5 : 3;

    private static bool Has(PeerVersionInfo info, string tag) =>
        info.otherMods?.Contains(tag, StringComparer.Ordinal) == true;

    internal static int ConfigureHost(NetHostGameService host, int requested, int savedCount)
    {
        if (!Has(host.LocalVersion, Capability) ||
            AccessTools.Field(typeof(NetHostGameService), "_writer")?.GetValue(host) is not PacketWriter writer)
            return requested;

        // A failed start can be retried with the same game service.
        LargePackets.Remove(writer);
        host.LocalVersion.otherMods!.Remove(Hosting);
        if (!Available || (!RelayConfig.LargeRooms && savedCount <= 4))
            return requested;
        LargePackets.Add(writer, host);
        host.LocalVersion.otherMods.Add(Hosting);
        return Capacity;
    }

    [HarmonyPatch(typeof(NetHostGameService), nameof(NetHostGameService.HandshakeSucceeded))]
    private static class AcceptPeer
    {
        private static bool Prefix(NetHostGameService __instance, ulong senderId, PeerVersionInfo versionInfo)
        {
            if (__instance.NetHost is not WebSocketNetHost || !Has(__instance.LocalVersion, Hosting) ||
                Has(versionInfo, Capability))
                return true;
            RelayLog.Warn($"大房间拒绝不支持内置扩容的玩家 {senderId}。");
            __instance.DisconnectClient(senderId, NetError.VersionMismatch, debugReason: "relay_large_room_incompatible");
            return false;
        }
    }

    [HarmonyPatch(typeof(NetClientGameService), nameof(NetClientGameService.HandshakeSucceeded))]
    private static class SelectReader
    {
        private static void Prefix(NetClientGameService __instance, PeerVersionInfo versionInfo, PacketReader ____reader)
        {
            LargePackets.Remove(____reader);
            if (__instance.NetClient is not WebSocketNetClient client)
                return;
            bool largeHost = Has(versionInfo, Hosting);
            client.LargeRoom = largeHost && Has(__instance.LocalVersion, Capability);
            client.IncompatibleLargeRoom = largeHost && !client.LargeRoom;
            if (client.LargeRoom)
                LargePackets.Add(____reader, client);
        }
    }

    [HarmonyPatch]
    private static class SetLobbyCapacity
    {
        private static IEnumerable<MethodBase> TargetMethods() =>
            AccessTools.GetDeclaredConstructors(typeof(StartRunLobby));

        private static void Prefix(INetGameService netService, ref int maxPlayers)
        {
            if (netService is NetHostGameService { NetHost: WebSocketNetHost } host &&
                Has(host.LocalVersion, Hosting))
                maxPlayers = Capacity;
        }
    }
}
