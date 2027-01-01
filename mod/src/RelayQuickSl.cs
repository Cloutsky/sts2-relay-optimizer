using System.Buffers.Binary;
using System.Runtime.CompilerServices;
using System.Text.Json;
using Godot;
using HarmonyLib;
using MegaCrit.Sts2.Core.Entities.Multiplayer;
using MegaCrit.Sts2.Core.Helpers;
using MegaCrit.Sts2.Core.Multiplayer;
using MegaCrit.Sts2.Core.Multiplayer.Game;
using MegaCrit.Sts2.Core.Multiplayer.Game.Lobby;
using MegaCrit.Sts2.Core.Multiplayer.Transport;
using MegaCrit.Sts2.Core.Nodes;
using MegaCrit.Sts2.Core.Nodes.CommonUi;
using MegaCrit.Sts2.Core.Nodes.Multiplayer;
using MegaCrit.Sts2.Core.Nodes.Screens.MainMenu;
using MegaCrit.Sts2.Core.Runs;
using MegaCrit.Sts2.Core.Saves;
using MegaCrit.Sts2.Core.Saves.Runs;

namespace Sts2RelayOptimizer;

// The transaction outlives the original Run, but belongs to exactly one transport
// generation. Never look up a different room as a fallback for a missing return key.
internal sealed partial class RelayQuickSl
{
    internal const string Capability = "sts2_relay_optimizer_quick_sl-1";
    private const string OptedOut = "sts2_relay_optimizer_quick_sl_off-1";
    private static ReadOnlySpan<byte> Magic => "\u001fSTS2RelaySL\u0001"u8;
    private enum Signal : byte { Prepare = 1, Ready, Refuse, Cancel, Commit, Received, Returned }
    private sealed class Session
    {
        internal long Start;
        internal bool HostSupports;
        internal Guid LastRequest;
    }
    private static readonly ConditionalWeakTable<INetGameService, Session> Sessions = new();
    private static RelayQuickSl? current;
    private static RunManager Run => RunManager.Instance;
    private readonly INetGameService original;
    // New multiplayer runs sample UTC independently on each PC. Only the host
    // timestamp is authoritative for the save. Keep local time for ownership checks.
    private readonly long start, localStart;
    private readonly Guid id;
    private readonly HashSet<ulong> roster;
    private readonly HashSet<ulong> ready = new(), received = new(), returned = new();
    private bool accepted, committed, canceled;
    private LoadRunLobby? nextLobby;
    private INetGameService? nextService;
    private CanvasLayer? cover;
    private bool resumeActions;
    internal static bool Returning => current?.committed == true;
    internal static bool IsLeaving(INetGameService service) =>
        current is { committed: true } op && ReferenceEquals(op.original, service);

    private RelayQuickSl(INetGameService service, long time, Guid request)
    {
        original = service;
        start = time;
        localStart = Sessions.GetOrCreateValue(service).Start;
        id = request;
        roster = Run.DebugOnlyGetState()!.Players.Select(p => p.NetId).ToHashSet();
    }

    internal static void Advertise(List<string> mods)
    {
        string flag = RelayConfig.QuickSlEnabled ? Capability : OptedOut;
        if (!mods.Contains(flag)) mods.Add(flag);
    }

    [HarmonyPatch(typeof(NetClientGameService), nameof(NetClientGameService.HandshakeSucceeded))]
    private static class HostVersion
    {
        private static void Prefix(NetClientGameService __instance, PeerVersionInfo versionInfo) =>
            Sessions.GetOrCreateValue(__instance).HostSupports = versionInfo.otherMods?.Contains(Capability) == true;
    }

    [HarmonyPatch(typeof(RunManager), "InitializeShared")]
    private static class RunStarted
    {
        private static void Postfix(INetGameService netService, long startTime) =>
            Sessions.GetOrCreateValue(netService).Start = startTime;
    }

    private static bool Stable(INetGameService service, long time) =>
        time > 0 && ReferenceEquals(Run.NetService, service) && service.IsConnected &&
        Sessions.TryGetValue(service, out var session) && session.Start == time &&
        Run.IsInProgress && !Run.IsCleaningUp && !Run.HasRunEnded && !Run.IsChangingRooms &&
        Run.DebugOnlyGetState() is { IsGameOver: false, CurrentRoom: not null } &&
        !RelayRejoinPause.IsActive && !RelayRejoinCoordinator.RecoveryInFlight &&
        RelayConfig.QuickSlEnabled && RelayConfig.IsUsable;

    private static string? DisabledReason(RelayHostRuntime host)
    {
        if (!RelayConfig.QuickSlEnabled) return "sl.off";
        var service = host.NetService;
        if (current != null || !host.ReturnRegistered ||
            !Sessions.TryGetValue(service, out var session) || !Stable(service, session.Start) ||
            !SaveManager.Instance.HasMultiplayerRunSave || Run.RunLobby == null) return "sl.busy";
        var ids = Run.DebugOnlyGetState()!.Players.Select(p => p.NetId).ToHashSet();
        if (ids.Count < 2 || !ids.SetEquals(Run.RunLobby.PlayerIds) ||
            !ids.Remove(service.NetId) || !ids.SetEquals(service.ConnectedPeers.Select(p => p.peerId)) ||
            service.ConnectedPeers.Any(p => !p.readyForBroadcasting)) return "sl.busy";
        return service.ConnectedPeers.All(p => p.versionInfo.otherMods?.Contains(Capability) == true)
            ? null : "sl.peer";
    }

    private void Send(Signal kind, NetClientGameService? client = null)
    {
        byte[] packet = new byte[Magic.Length + 25];
        Magic.CopyTo(packet);
        packet[Magic.Length] = (byte)kind;
        id.TryWriteBytes(packet.AsSpan(Magic.Length + 1));
        BinaryPrimitives.WriteInt64LittleEndian(packet.AsSpan(Magic.Length + 17), start);
        if ((client ?? original) is NetClientGameService { NetClient: WebSocketNetClient socket })
            socket.SendMessageToHost(packet, packet.Length, NetTransferMode.Reliable, 0);
        else if (original is NetHostGameService { NetHost: WebSocketNetHost transport } host)
            foreach (var peer in host.ConnectedPeers)
                if (roster.Contains(peer.peerId) && peer.versionInfo.otherMods?.Contains(Capability) == true)
                    transport.SendMessageToClient(peer.peerId, packet, packet.Length, NetTransferMode.Reliable, 0);
    }

    [HarmonyPatch(typeof(NetHostGameService), nameof(NetHostGameService.OnPacketReceived))]
    private static class HostPacket
    {
        private static bool Prefix(NetHostGameService __instance, ulong senderId, byte[] packetBytes)
        {
            if (!packetBytes.AsSpan().StartsWith(Magic)) return true;
            if (current is { } op && packetBytes.Length == Magic.Length + 25 &&
                op.roster.Contains(senderId) && senderId != 1 &&
                __instance.ConnectedPeers.Any(p => p.peerId == senderId && p.readyForBroadcasting &&
                    p.versionInfo.otherMods?.Contains(Capability) == true))
                op.OnReply(__instance, senderId, packetBytes.AsSpan(Magic.Length));
            return false;
        }
    }

    private void OnReply(NetHostGameService service, ulong sender, ReadOnlySpan<byte> data)
    {
        if (new Guid(data.Slice(1, 16)) != id || BinaryPrimitives.ReadInt64LittleEndian(data[17..]) != start) return;
        var kind = (Signal)data[0];
        if (kind == Signal.Returned && committed && ReferenceEquals(service, nextLobby?.NetService))
            returned.Add(sender);
        if (!ReferenceEquals(service, original)) return;
        if (kind == Signal.Ready && !committed) ready.Add(sender);
        if (kind == Signal.Refuse && !committed) canceled = true;
        if (kind == Signal.Received && committed) received.Add(sender);
    }

    [HarmonyPatch(typeof(NetClientGameService), nameof(NetClientGameService.OnPacketReceived))]
    private static class GuestPacket
    {
        private static bool Prefix(NetClientGameService __instance, ulong senderId, byte[] packetBytes)
        {
            if (!packetBytes.AsSpan().StartsWith(Magic)) return true;
            if (packetBytes.Length != Magic.Length + 25 || !__instance.IsConnected ||
                __instance.NetClient is not WebSocketNetClient socket || senderId != __instance.HostNetId ||
                !Sessions.TryGetValue(__instance, out var s) || !s.HostSupports) return false;
            var data = packetBytes.AsSpan(Magic.Length);
            var kind = (Signal)data[0];
            var request = new Guid(data.Slice(1, 16));
            long time = BinaryPrimitives.ReadInt64LittleEndian(data[17..]);
            if (time <= 0 || request == Guid.Empty) return false;
            if (kind == Signal.Prepare && current == null && s.LastRequest != request &&
                Stable(__instance, s.Start) && socket.Runtime.HasReturnRun)
            {
                s.LastRequest = request;
                var op = new RelayQuickSl(__instance, time, request);
                current = op;
                _ = TaskHelper.RunSafely(op.ExecuteAsync(null));
            }
            else if (current is { } pending && ReferenceEquals(pending.original, __instance) &&
                     pending.id == request && pending.start == time && !pending.committed)
            {
                if (kind == Signal.Cancel) pending.canceled = true;
                if (kind == Signal.Commit && pending.accepted && !pending.canceled && Stable(__instance, s.Start))
                {
                    pending.committed = true;
                    pending.Send(Signal.Received);
                }
            }
            return false;
        }
    }

    private bool SamePlayers(IEnumerable<ulong> players) => roster.SetEquals(players);
    private bool AllGuests(HashSet<ulong> replies) => replies.Count == roster.Count - 1;

    private async Task WaitAsync(Func<bool> condition, int seconds, bool beforeCommit = false)
    {
        long deadline = System.Environment.TickCount64 + seconds * 1000L;
        while (!condition())
        {
            if (canceled || !ReferenceEquals(current, this) || System.Environment.TickCount64 >= deadline ||
                (beforeCommit && (!Stable(original, localStart) || Run.RunLobby == null ||
                                  !SamePlayers(Run.RunLobby.PlayerIds))))
                throw new TimeoutException("Quick SL waiting for peers or scene.");
            await Task.Delay(35);
        }
    }

    private async Task ExecuteAsync(RelayHostRuntime? host)
    {
        try
        {
            ShowCover();
            var game = NGame.Instance ?? throw new InvalidOperationException();
            if (!Run.ActionExecutor.IsPaused)
            {
                Run.ActionExecutor.Pause();
                resumeActions = true;
            }
            SerializableRun? save = null;
            RelayGuestReturn? guest = null;
            if (host != null)
            {
                var endpoint = host.LobbyEndpoint;
                if (RelayReturnStore.FindHost(endpoint.Host, endpoint.Port, start)?.RoomId != endpoint.RoomId)
                    throw new InvalidDataException("Host return record unavailable.");
                await WaitAsync(() => SaveManager.Instance.CurrentRunSaveTask == null, 4, true);
                var result = SaveManager.Instance.LoadAndCanonicalizeMultiplayerRunSave(original.NetId);
                save = result.SaveData;
                if (!result.Success || save == null || save.StartTime != start ||
                    !SamePlayers(save.Players.Select(p => p.NetId)) || save.Players.Count != roster.Count)
                    throw new InvalidDataException("Wrong save or player roster.");
                Send(Signal.Prepare);
                await WaitAsync(() => AllGuests(ready), 8, true);
                if (canceled || !Stable(original, localStart) || !SamePlayers(Run.RunLobby!.PlayerIds) ||
                    SaveManager.Instance.CurrentRunSaveTask != null) throw new InvalidOperationException();
                committed = true;
                Send(Signal.Commit);
                // Commit cannot be rolled back once a peer has started leaving.
                // Let a lost receipt fall through to the normal saved-lobby timeout.
                try { await WaitAsync(() => AllGuests(received), 5); }
                catch (TimeoutException) { RelayLog.Warn("Quick SL: missing commit receipt."); }
            }
            else
            {
                guest = RelayReturnStore.GetGuest();
                var socket = (WebSocketNetClient)((NetClientGameService)original).NetClient!;
                var endpoint = socket.Runtime.LobbyEndpoint;
                if (guest == null || guest.RoomId != endpoint.RoomId || guest.NetId != original.NetId ||
                    guest.Host != endpoint.Host || guest.Port != endpoint.Port)
                    throw new InvalidDataException("Guest return record unavailable.");
                using var check = new CancellationTokenSource(TimeSpan.FromSeconds(5));
                var status = await RelayReturnMenu.QueryAsync(guest, null, check.Token);
                if (RelayApi.ReadString(status, "reason") is not ("live_seat" or "reconnect_disabled") ||
                    canceled || !Stable(original, localStart)) throw new InvalidOperationException("Return unavailable.");
                accepted = true;
                Send(Signal.Ready);
                await WaitAsync(() => committed, 11, true);
            }
            if (!ReferenceEquals(Run.NetService, original) || !Run.IsInProgress) throw new InvalidOperationException();
            RelayLog.Info("Quick SL: returning to menu.");
            await game.ReturnToMainMenu();
            var menu = game.MainMenu ?? throw new InvalidOperationException();
            var previousPopup = NModalContainer.Instance?.OpenModal;
            var multiplayer = menu.SubmenuStack.PushSubmenuType<NMultiplayerSubmenu>();
            // A fresh profile shows the multiplayer tutorial again when internally
            // opening the submenu. Remove only this new popup, without marking it seen.
            if (NModalContainer.Instance?.OpenModal is NMultiplayerWarningPopup tutorial &&
                !ReferenceEquals(tutorial, previousPopup))
                NModalContainer.Instance.ClearIfOpen(tutorial);
            if (host != null)
                await ReloadHostAsync(host, multiplayer, save!);
            else
                await ReturnGuestAsync(multiplayer, guest!);
            await WaitAsync(() => Run.IsInProgress && ReferenceEquals(nextService, Run.NetService) &&
                Sessions.TryGetValue(Run.NetService, out var session) && session.Start == start &&
                Run.DebugOnlyGetState()?.CurrentRoom != null && !Run.IsChangingRooms, 40);
            RelayLog.Info("Quick SL: loaded.");
        }
        catch (Exception error)
        {
            RelayLog.Warn($"Quick SL: {error.GetType().Name} {error.Message}");
            if (!committed && original.IsConnected && ReferenceEquals(Run.NetService, original))
                Send(host != null ? Signal.Cancel : Signal.Refuse);
            if (committed || host != null) RelayUi.ShowMessage(RelayText.Get("sl.title"),
                RelayText.Get(committed ? "sl.failure" : "sl.cancel"));
        }
        finally
        {
            if (ReferenceEquals(current, this)) current = null;
            if (GodotObject.IsInstanceValid(cover))
            {
                NHotkeyManager.Instance?.RemoveBlockingScreen(cover!);
                cover!.QueueFree();
            }
            if (resumeActions && Run.IsInProgress && ReferenceEquals(Run.NetService, original) &&
                !RelayRejoinPause.IsActive) Run.ActionExecutor.Unpause();
        }
    }

    [HarmonyPatch(typeof(RunManager), nameof(RunManager.LocalPlayerDisconnected))]
    private static class ExpectedDisconnect
    {
        private static bool Prefix(RunManager __instance) =>
            current is not { committed: true } op || !ReferenceEquals(__instance.NetService, op.original);
    }

    [HarmonyPatch(typeof(LoadRunLobby), nameof(LoadRunLobby.AddLocalHostPlayer))]
    private static class CaptureLobby
    {
        private static void Postfix(LoadRunLobby __instance)
        {
            if (current is { committed: true, original: NetHostGameService } op &&
                op.start == __instance.Run.StartTime && !ReferenceEquals(__instance.NetService, op.original) &&
                ReferenceEquals(__instance.NetService, RelayHostRuntime.Active?.NetService))
                op.nextLobby = __instance;
        }
    }

    private async Task ReloadHostAsync(RelayHostRuntime host, NMultiplayerSubmenu menu, SerializableRun save)
    {
        await host.CloseCompleted.WaitAsync(TimeSpan.FromSeconds(10));
        if (!menu.IsInsideTree() || !menu.IsVisibleInTree() || Run.IsInProgress) throw new InvalidOperationException();
        var load = AccessTools.Method(typeof(NMultiplayerSubmenu), "StartHostAsync", [typeof(SerializableRun)]);
        await (Task)load!.Invoke(menu, [save])!;
        var lobby = nextLobby;
        if (lobby == null || RelayHostRuntime.Active?.LobbyEndpoint.RoomId != host.LobbyEndpoint.RoomId)
            throw new InvalidOperationException("Unexpected load lobby.");
        var nextHost = (NetHostGameService)lobby.NetService;
        nextService = nextHost;
        void Disconnected(ulong peer, NetErrorInfo info) => returned.Remove(peer);
        nextHost.ClientDisconnected += Disconnected;
        try
        {
            await WaitAsync(() => AllGuests(returned) && SamePlayers(lobby.PlayerIds) &&
                lobby.Players.All(p => p.id == lobby.NetService.NetId || p.isReady), 35);
        }
        finally { nextHost.ClientDisconnected -= Disconnected; }
        if (!lobby.NetService.IsConnected || !ReferenceEquals(RelayHostRuntime.Active?.NetService, lobby.NetService))
            throw new InvalidOperationException();
        lobby.SetReady(true);
    }

    private async Task ReturnGuestAsync(NMultiplayerSubmenu menu, RelayGuestReturn guest)
    {
        using var wait = new CancellationTokenSource(TimeSpan.FromSeconds(32));
        while (GodotObject.IsInstanceValid(menu) && menu.IsInsideTree() && !Run.IsInProgress)
        {
            await Task.Delay(230, wait.Token);
            JsonElement response;
            try { response = await RelayReturnMenu.QueryAsync(guest, null, wait.Token); }
            catch (Exception e) when (e is IOException or HttpRequestException) { continue; }
            string status = RelayApi.ReadString(response, "status");
            if (status is "disabled" or "ended") break;
            if (status != "loaded" || !response.TryGetProperty("room", out var data)) continue;
            var room = RelayApi.ParseRoom(data);
            if (room.RoomId != guest.RoomId || !SamePlayers(room.SavedSlots.Select(p => p.NetId)) ||
                !long.TryParse(RelayApi.ReadString(response, "startTime"), out var time) || time != start)
                throw new InvalidDataException("Wrong return room.");
            var initializer = new RelayClientInitializer(room, guest.NetId, RelayConfig.EffectiveNickname, null, guest);
            if (!GodotObject.IsInstanceValid(menu) || !menu.IsVisibleInTree() || Run.IsInProgress) break;
            if (await RelayRunningJoin.JoinAsync(menu, initializer, wait.Token, start, allowRunning: false,
                    onLoaded: service =>
                    {
                        nextService = service;
                        Send(Signal.Returned, (NetClientGameService)service);
                    })) return;
            break;
        }
        throw new InvalidOperationException("Rejoining the load lobby failed.");
    }
}
