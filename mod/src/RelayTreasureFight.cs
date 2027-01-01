using System.Buffers.Binary;
using System.Runtime.CompilerServices;
using HarmonyLib;
using MegaCrit.Sts2.Core.Entities.Multiplayer;
using MegaCrit.Sts2.Core.Entities.Players;
using MegaCrit.Sts2.Core.Entities.TreasureRelicPicking;
using MegaCrit.Sts2.Core.GameActions;
using MegaCrit.Sts2.Core.Multiplayer;
using MegaCrit.Sts2.Core.Multiplayer.Game;
using MegaCrit.Sts2.Core.Multiplayer.Transport;
using MegaCrit.Sts2.Core.Rooms;
using MegaCrit.Sts2.Core.Runs;
using Move = MegaCrit.Sts2.Core.Entities.TreasureRelicPicking.RelicPickingFightMove;

namespace Sts2RelayOptimizer;

internal sealed partial class RelayTreasureFight
{
    internal const string Capability = "sts2_relay_optimizer_treasure_fight-1";
    private const int Seconds = 12, MaxRounds = 5;
    private const byte RandomMove = 3, Inactive = 255;
    private static ReadOnlySpan<byte> Magic => "\u001fSTS2RelayFight\u0001"u8;
    private static readonly ConditionalWeakTable<INetGameService, Session> Sessions = new();
    private static readonly AccessTools.FieldRef<TreasureRoomRelicSynchronizer, List<TreasureRoomRelicSynchronizer.PlayerVote>>
        Votes = AccessTools.FieldRefAccess<TreasureRoomRelicSynchronizer, List<TreasureRoomRelicSynchronizer.PlayerVote>>("_votes");
    private static readonly AccessTools.FieldRef<TreasureRoomRelicSynchronizer, int>
        Round = AccessTools.FieldRefAccess<TreasureRoomRelicSynchronizer, int>("_currentRound");

    private sealed class Session
    {
        internal bool HostSupports;
        internal RelayTreasureFight? Active;
        // A reliable host prompt can arrive before the preceding action finishes locally.
        internal readonly Dictionary<uint, Frame> Inbox = new();
    }

    private sealed record Frame(byte Turn, byte[] Data);
    private static RunManager Run => RunManager.Instance;
    private readonly INetGameService service = Run.NetService;
    private readonly TreasureRoomRelicSynchronizer sync = Run.TreasureRoomRelicSynchronizer;
    private readonly object? relics = Run.TreasureRoomRelicSynchronizer.CurrentRelics;
    private readonly uint actionId;
    private readonly ulong[] ids;
    private readonly int?[] picks;
    private readonly int local;
    private readonly Session session;
    private readonly byte[] answers;
    private byte turn;
    private byte[] eligible = [];
    private byte[] history = [];

    private RelayTreasureFight(uint id, ulong[] players, int?[] votes)
    {
        actionId = id;
        ids = players;
        picks = votes;
        local = Array.IndexOf(ids, service.NetId);
        session = Sessions.GetOrCreateValue(service);
        answers = new byte[ids.Length];
    }

    private bool Current => session.Active == this && ReferenceEquals(Run.NetService, service) &&
        service.IsConnected && !Run.IsCleaningUp && ReferenceEquals(Run.TreasureRoomRelicSynchronizer, sync) &&
        ReferenceEquals(sync.CurrentRelics, relics) && Run.DebugOnlyGetState()?.CurrentRoom is TreasureRoom;

    [HarmonyPatch(typeof(NetClientGameService), nameof(NetClientGameService.HandshakeSucceeded))]
    private static class HostVersion
    {
        private static void Prefix(NetClientGameService __instance, PeerVersionInfo versionInfo)
        {
            Sessions.Remove(__instance);
            Sessions.GetOrCreateValue(__instance).HostSupports = Supports(versionInfo);
        }
    }

    private static bool Supports(PeerVersionInfo version) => version.otherMods?.Contains(Capability) == true;

    [HarmonyPatch(typeof(PickRelicAction), "ExecuteAction")]
    private static class LastVote
    {
        private static bool Prefix(PickRelicAction __instance, Player ____player, int? ____relicIndex,
            int ____roundIndex, ref Task __result)
        {
            if (__instance.TestSynchronizer != null || __instance.Id is not uint id ||
                Run.NetService is not (NetHostGameService or NetClientGameService) || !Supports(Run.NetService.LocalVersion) ||
                Run.DebugOnlyGetState() is not { CurrentRoom: TreasureRoom } run ||
                Run.TreasureRoomRelicSynchronizer is not { CurrentRelics: not null } sync ||
                run.Players.Count > RelayLargeRooms.Capacity || Round(sync) != ____roundIndex || !Run.NetService.IsConnected ||
                (Run.NetService is NetClientGameService && !Sessions.GetOrCreateValue(Run.NetService).HostSupports))
                return true;

            // GetPlayerVote includes local prediction. Only confirmed votes can close this action.
            var votes = Votes(sync);
            int slot = run.GetPlayerSlotIndex(____player);
            if (votes.Count != run.Players.Count || votes.Where((_, i) => i != slot).Any(v => !v.voteReceived))
                return true;
            var picks = votes.Select(v => v.index).ToArray();
            picks[slot] = ____relicIndex;
            if (!picks.Where(p => p.HasValue).GroupBy(p => p).Any(g => g.Count() > 1))
                return true;

            var fight = new RelayTreasureFight(id, run.Players.Select(p => p.NetId).ToArray(), picks);
            __result = fight.ExecuteAsync(____player, ____relicIndex, ____roundIndex);
            return false;
        }
    }

    [HarmonyPatch(typeof(TreasureRoomRelicSynchronizer), nameof(TreasureRoomRelicSynchronizer.PickRelicLocally))]
    private static class LockPicks
    {
        private static bool Prefix(TreasureRoomRelicSynchronizer __instance) =>
            !Sessions.TryGetValue(Run.NetService, out var session) || session.Active?.sync != __instance;
    }

    private async Task ExecuteAsync(Player player, int? index, int round)
    {
        session.Active = this;
        try
        {
            try
            {
                if (service is NetHostGameService host)
                    await CollectAsync(host);
                else
                    await FollowHostAsync();
            }
            catch (Exception error)
            {
                RelayLog.Warn($"Treasure fight: {error.Message}");
                // Never roll a private result after losing the host's authoritative history.
                if (service is NetClientGameService client)
                {
                    if (Current) client.Disconnect(NetError.Timeout);
                    return;
                }
            }
            finally
            {
                ClosePanel();
            }
            if (!Current) return;
            if (service is NetHostGameService) Send(0, history);

            // Keep the final vote inside its original action. Vanilla still owns the award,
            // consolation shuffle, animation and transition to the next Blitz pick.
            replay = this;
            try { sync.OnPicked(player, index, round); }
            finally { replay = null; }
        }
        finally
        {
            session.Inbox.Remove(actionId);
            if (session.Active == this) session.Active = null;
        }
    }

    private static RelayTreasureFight? replay;

    [HarmonyPatch(typeof(RelicPickingResult), nameof(RelicPickingResult.GenerateRelicFight))]
    private static class ReplayMoves
    {
        private static void Prefix(List<Player> players, int relicIndex, ref Func<Move> generateMove)
        {
            if (replay is not { history.Length: > 0 } fight) return;
            int[] slots = players.Select(p => Array.IndexOf(fight.ids, p.NetId)).ToArray();
            if (slots.Any(i => i < 0 || fight.picks[i] != relicIndex)) return;
            Queue<Move> moves = new();
            for (int offset = 0; offset < fight.history.Length; offset += fight.ids.Length)
                foreach (int slot in slots)
                    if (fight.history[offset + slot] is byte move && move < RandomMove)
                        moves.Enqueue((Move)move);

            var roll = generateMove;
            generateMove = () =>
            {
                Move random = roll(); // Preserve one game RNG draw for every actual throw.
                return moves.TryDequeue(out var chosen) ? chosen : random;
            };
        }
    }

    // Resolve only who needs another prompt. The game's GenerateRelicFight decides the winner.
    internal static byte[] NextTurn(int?[] picks, byte[] previous, byte[] moves)
    {
        var next = new byte[picks.Length];
        foreach (var group in Enumerable.Range(0, picks.Length)
                     .Where(i => picks[i].HasValue && (previous.Length == 0 || previous[i] != 0))
                     .GroupBy(i => picks[i]))
        {
            int[] active = group.ToArray();
            if (active.Length < 2) continue;
            bool tie = false;
            if (moves.Length != 0)
            {
                var hands = active.Select(i => moves[i]).Distinct().ToArray();
                tie = hands.Length != 2;
                if (!tie)
                {
                    byte loser = (hands[0] + 1) % 3 == hands[1] ? hands[0] : hands[1];
                    active = active.Where(i => moves[i] != loser).ToArray();
                }
            }
            if (active.Length > 1)
                foreach (int i in active) next[i] = tie ? (byte)2 : (byte)1;
        }
        return next;
    }

    private async Task CollectAsync(NetHostGameService host)
    {
        if (host.ConnectedPeers.Any(p => !p.readyForBroadcasting || !Supports(p.versionInfo))) return;
        eligible = NextTurn(picks, [], []);
        var timedOut = new HashSet<ulong>();
        for (turn = 1; turn <= MaxRounds && eligible.Any(v => v != 0) && Current; turn++)
        {
            Array.Fill(answers, Inactive);
            bool Waiting(int i) => eligible[i] != 0 && answers[i] == Inactive && !timedOut.Contains(ids[i]) &&
                (i == local || host.ConnectedPeers.Any(p => p.peerId == ids[i] && p.readyForBroadcasting));
            if (!Enumerable.Range(0, ids.Length).Any(Waiting)) break;
            var prompts = eligible.Select((state, i) => timedOut.Contains(ids[i]) ? (byte)0 : state).ToArray();
            Send(turn, prompts);
            OpenPanel(turn, prompts[local]);
            long until = Environment.TickCount64 + Seconds * 1000 + 500; // Allow for round-trip latency.
            while (Current && Environment.TickCount64 < until && Enumerable.Range(0, ids.Length).Any(Waiting))
                await Task.Delay(40);
            if (!Current) return;
            for (int i = 0; i < ids.Length; i++)
            {
                if (eligible[i] == 0) continue;
                if (answers[i] == Inactive) timedOut.Add(ids[i]);
                if (answers[i] >= RandomMove) answers[i] = (byte)Random.Shared.Next(3);
            }
            history = [.. history, .. answers];
            eligible = NextTurn(picks, eligible, answers);
        }
    }

    private async Task FollowHostAsync()
    {
        long deadline = Environment.TickCount64 + 30000;
        while (Current)
        {
            if (session.Inbox.Remove(actionId, out var frame))
            {
                if (frame.Turn == 0)
                {
                    if (frame.Data.Length % ids.Length != 0 || frame.Data.Length > ids.Length * MaxRounds ||
                        frame.Data.Any(move => move >= RandomMove && move != Inactive))
                        throw new InvalidDataException("Invalid treasure fight result.");
                    history = frame.Data;
                    return;
                }
                if (frame.Turn > turn && frame.Data.Length == ids.Length)
                {
                    deadline = Environment.TickCount64 + 30000;
                    turn = frame.Turn;
                    OpenPanel(turn, frame.Data[local]);
                }
            }
            if (Environment.TickCount64 >= deadline)
                throw new TimeoutException("Missing treasure fight result.");
            await Task.Delay(40);
        }
    }

    private void Choose(byte forTurn, byte choice)
    {
        if (!Current || turn != forTurn) return;
        if (service is NetHostGameService) answers[local] = choice;
        else Send(turn, [choice]);
    }

    // Reliable host frames contain per-seat prompt states, or the complete round-major
    // history for turn zero. A client can submit only its own single move for this turn.
    private void Send(byte number, byte[] data)
    {
        byte[] packet = new byte[Magic.Length + 5 + data.Length];
        Magic.CopyTo(packet);
        BinaryPrimitives.WriteUInt32LittleEndian(packet.AsSpan(Magic.Length), actionId);
        packet[Magic.Length + 4] = number;
        data.CopyTo(packet, Magic.Length + 5);
        if (service is NetClientGameService { NetClient: { } client })
            client.SendMessageToHost(packet, packet.Length, NetTransferMode.Reliable);
        else if (service is NetHostGameService { NetHost: { } transport } host)
            foreach (var peer in host.ConnectedPeers)
                if (peer.readyForBroadcasting && Supports(peer.versionInfo))
                {
                    try { transport.SendMessageToClient(peer.peerId, packet, packet.Length, NetTransferMode.Reliable); }
                    catch (Exception error) { RelayLog.Warn($"Treasure fight send: {error.Message}"); }
                }
    }

    [HarmonyPatch(typeof(NetHostGameService), nameof(NetHostGameService.OnPacketReceived))]
    private static class ReceiveChoice
    {
        private static bool Prefix(NetHostGameService __instance, ulong senderId, byte[] packetBytes)
        {
            if (!packetBytes.AsSpan().StartsWith(Magic)) return true;
            var data = packetBytes.AsSpan(Magic.Length);
            if (data.Length != 6 || data[5] > RandomMove ||
                !Sessions.TryGetValue(__instance, out var session) || session.Active is not { } fight ||
                !fight.Current || fight.actionId != BinaryPrimitives.ReadUInt32LittleEndian(data) ||
                data[4] != fight.turn || !__instance.ConnectedPeers.Any(p => p.peerId == senderId &&
                    p.readyForBroadcasting && Supports(p.versionInfo))) return false;
            int i = Array.IndexOf(fight.ids, senderId);
            if (i >= 0 && fight.eligible[i] != 0 && fight.answers[i] == Inactive)
                fight.answers[i] = data[5];
            return false;
        }
    }

    [HarmonyPatch(typeof(NetClientGameService), nameof(NetClientGameService.OnPacketReceived))]
    private static class ReceiveRound
    {
        private static bool Prefix(NetClientGameService __instance, ulong senderId, byte[] packetBytes)
        {
            if (!packetBytes.AsSpan().StartsWith(Magic)) return true;
            var data = packetBytes.AsSpan(Magic.Length);
            if (data.Length is < 5 or > 5 + MaxRounds * RelayLargeRooms.Capacity || data[4] > MaxRounds ||
                !__instance.IsConnected || senderId != __instance.HostNetId ||
                !Sessions.TryGetValue(__instance, out var session) || !session.HostSupports) return false;
            uint id = BinaryPrimitives.ReadUInt32LittleEndian(data);
            if (session.Inbox.Count >= 4 && !session.Inbox.ContainsKey(id))
                session.Inbox.Remove(session.Inbox.Keys.First(key => key != session.Active?.actionId));
            session.Inbox[id] = new Frame(data[4], data[5..].ToArray());
            return false;
        }
    }
}
