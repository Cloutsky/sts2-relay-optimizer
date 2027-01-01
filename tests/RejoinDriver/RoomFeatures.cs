using System.Reflection;
using System.Text.Json;
using System.Text.Json.Nodes;
using Godot;
using MegaCrit.Sts2.Core.Entities.Multiplayer;
using MegaCrit.Sts2.Core.Multiplayer;
using MegaCrit.Sts2.Core.Multiplayer.Connection;
using MegaCrit.Sts2.Core.Multiplayer.Game;
using MegaCrit.Sts2.Core.Multiplayer.Messages.Lobby;
using MegaCrit.Sts2.Core.Multiplayer.Transport;
using MegaCrit.Sts2.Core.Nodes;
using MegaCrit.Sts2.Core.Nodes.CommonUi;
using MegaCrit.Sts2.Core.Nodes.GodotExtensions;
using MegaCrit.Sts2.Core.Platform;

namespace RelayRejoinDriver;

public static partial class Driver
{
    static partial void RegisterScenarioCommands(Dictionary<string, Func<JsonElement, Task<object?>>> commands)
    {
        commands["roomFeatures"] = _ => Task.FromResult<object?>(CheckRoomFeatures());
        commands["settings"] = ChangeSettings;
        commands["sharedModLists"] = _ => CheckSharedModLists();
        commands["lobbyButtons"] = _ =>
        {
            var tools = Stack.Peek()!.GetNode<Control>("RelayLobbyTools");
            return Task.FromResult<object?>(new
            {
                mods = tools.GetNode<Button>("RelayMods").IsVisibleInTree(),
                remind = tools.GetNode<Button>("RelayRemind").IsVisibleInTree()
            });
        };
    }

    private static async Task<object?> CheckSharedModLists()
    {
        const string hostName = "RelayTest-host";
        const string hiddenClientName = "RelayTest-client";
        var button = Stack.Peek()!.GetNode<Button>("RelayLobbyTools/RelayMods");
        button.EmitSignal(Button.SignalName.Pressed);
        var modal = NModalContainer.Instance!.OpenModal as Control ?? throw new Exception("Missing Mod List popup");
        string[] labels = modal.FindChildren("*", "Label", owned: false).OfType<Label>()
            .Where(label => label.IsVisibleInTree()).Select(label => label.Text).ToArray();
        if (!labels.Contains(hostName) || labels.Any(label => label.Contains(hiddenClientName, StringComparison.Ordinal)))
            throw new Exception("Lobby comparison did not show only the sharing player");

        var runtime = Type.GetType("Sts2RelayOptimizer.RelayHostRuntime, sts2_relay_optimizer", throwOnError: true)!
            .GetProperty("Active")!.GetValue(null)!;
        var endpoint = runtime.GetType().GetProperty("LobbyEndpoint", BindingFlags.Instance | BindingFlags.NonPublic)!
            .GetValue(runtime)!;
        object Endpoint(string key) => endpoint.GetType().GetProperty(key)!.GetValue(endpoint)!;
        var request = new JsonObject
        {
            ["action"] = "lobby_tools",
            ["roomId"] = (string)Endpoint("RoomId"),
            ["hostToken"] = (string)Endpoint("Token"),
            ["includeMods"] = true
        };
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        while (true)
        {
            var response = await (Task<JsonElement>)RelayMethod("RelayApi", "PostControlAsync")
                .Invoke(null, [Endpoint("Host"), Endpoint("Port"), request, timeout.Token])!;
            var players = response.GetProperty("players").EnumerateArray().ToArray();
            if (players.Length != 1 || players[0].GetProperty("name").GetString() != hostName)
                throw new Exception("Relay preview exposed the hidden seat");
            if (players[0].GetProperty("mods").ValueKind == JsonValueKind.Array) break;
            await modal.ToSignal(modal.GetTree().CreateTimer(0.15), SceneTreeTimer.SignalName.Timeout);
        }
        return new { lobby = true, preview = true };
    }

    private static async Task<object?> ChangeSettings(JsonElement args)
    {
        var button = NGame.Instance!.MainMenu!.GetNode<Control>("Sts2RelayOptimizerSettingsButton");
        button.EmitSignal(NClickableControl.SignalName.Released, button);
        var modal = NModalContainer.Instance!.OpenModal as Control ?? throw new Exception("Missing settings");
        for (int i = 0; i < 3; i++) await modal.ToSignal(modal.GetTree(), SceneTree.SignalName.ProcessFrame);
        var scroll = modal.FindChildren("*", "ScrollContainer", owned: false).OfType<ScrollContainer>()
            .Single(c => c.IsVisibleInTree());
        var flags = new[] { "treasure", "mod_list", "reminders", "decisions" }.Select(key =>
            (CheckButton)modal.FindChild("settings_" + key, true, false)!).ToArray();
        if (flags.Any(b => b.ButtonPressed != args.GetProperty("expected").GetBoolean()))
            throw new Exception("Wrong default or persisted preference");
        var save = (Button)modal.FindChild("RelaySaveSettings", true, false)!;
        if (!save.IsVisibleInTree() || !modal.GetViewportRect().Encloses(save.GetGlobalRect()) ||
            scroll.Size.Y <= 0 || flags.Any(b => b.Size.X > scroll.Size.X))
            throw new Exception($"Settings outside viewport: {scroll.Size}, {save.GetGlobalRect()}");
        if (args.TryGetProperty("change", out var enabled))
            foreach (var flag in flags) flag.ButtonPressed = enabled.GetBoolean();
        var view = new { width = scroll.Size.X, height = scroll.Size.Y, toggles = flags.Length };
        save.EmitSignal(Button.SignalName.Pressed);
        if (NModalContainer.Instance.OpenModal == modal) throw new Exception("Settings did not close");
        return view;
    }

    // Real game services and serializers with in-memory transports. No Steam account or socket is involved.
    private sealed class HostWire(NetHostGameService host) : NetHost(host)
    {
        internal readonly List<(ulong Peer, byte[] Packet)> Frames = new();
        public override ulong NetId => 101;
        public override bool IsConnected => true;
        public override IEnumerable<ulong> ConnectedPeerIds => host.ConnectedPeers.Select(p => p.peerId);
        public override void SendMessageToClient(ulong id, byte[] bytes, int length, NetTransferMode mode, int channel) =>
            Frames.Add((id, bytes[..length]));
        public override void SendMessageToAll(byte[] bytes, int length, NetTransferMode mode, int channel) =>
            throw new Exception("Unfiltered broadcast");
        public override void Update() { }
        public override void SetHostIsClosed(bool value) { }
        public override void DisconnectClient(ulong id, NetError reason, bool now, string? debugReason) { }
        public override void StopHost(NetError reason, bool now) { }
        public override string? GetRawLobbyIdentifier() => null;
    }

    private sealed class ClientWire(NetClientGameService client) : NetClient(client)
    {
        public override ulong NetId => 102;
        public override ulong HostNetId => 101;
        public override bool IsConnected => true;
        internal Action? OnRequest;
        public override void SendMessageToHost(byte[] bytes, int length, NetTransferMode mode, int channel) => OnRequest?.Invoke();
        public override void Update() { }
        public override void DisconnectFromHost(NetError reason, bool now) { }
        public override string? GetRawLobbyIdentifier() => null;
    }

    private static int CheckRoomFeatures()
    {
        var full = PeerVersionInfo.LocalDefault();
        var off = full;
        off.otherMods = full.otherMods!.Where(x => x != "sts2_relay_optimizer_steam_rejoin-1").ToList();
        byte[]? stalePacket = null;
        int cases = 0;
        void Check(PeerVersionInfo owner, PeerVersionInfo other, bool turns, bool recovery, bool loaded)
        {
            NetHostGameService host = new(owner);
            HostWire wire = new(host);
            typeof(NetHostGameService).GetField("_netHost", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(host, wire);
            typeof(NetHostGameService).GetProperty("Platform")!.SetValue(host, PlatformType.Steam);
            NetClientGameService client = new(full);
            client.Initialize(new ClientWire(client), PlatformType.Steam);
            client.HandshakeSucceeded(101, owner);
            host.HandshakeSucceeded(102, full);
            host.SetPeerReadyForBroadcasting(102);
            host.HandshakeSucceeded(103, other);
            host.SetPeerReadyForBroadcasting(103);
            wire.Frames.Clear();
            if (loaded) host.SendMessage<LobbyBeginLoadedRunMessage>(default);
            else host.SendMessage(new LobbyBeginRunMessage { playersInLobby = [], seed = "TEST", act1 = "ACT", modifiers = [] });
            bool Has(object service, string feature) => (bool)RelayMethod("RelayRoomFeatures", feature).Invoke(null, [service])!;
            if (wire.Frames.Count != (turns ? 4 : 2) || Has(host, "SyncTurns") != turns || Has(host, "CanRecover") != recovery)
                throw new Exception($"Wrong policy for case {cases}: {wire.Frames.Count} frames");
            if (turns)
            {
                var packet = wire.Frames.First(f => f.Peer == 102).Packet;
                client.OnPacketReceived(103, packet, NetTransferMode.Reliable, 0);
                if (Has(client, "SyncTurns")) throw new Exception("Accepted non-host policy");
                client.OnPacketReceived(101, packet, NetTransferMode.Reliable, 0);
            }
            if (Has(client, "SyncTurns") != turns || Has(client, "CanRecover") != recovery)
                throw new Exception("Host and client policy differ");
            if (!recovery)
            {
                // Reply synchronously, as a native host with no extra snapshot. No 15-second wait.
                var flow = new JoinFlow(client, SteamClientConnectionInitializer.FromLobby(101));
                const BindingFlags flags = BindingFlags.Instance | BindingFlags.NonPublic;
                ((ClientWire)client.NetClient!).OnRequest = () =>
                    typeof(JoinFlow).GetMethod("HandleRejoinResponseMessage", flags)!.Invoke(flow,
                        [default(ClientRejoinResponseMessage), 101UL]);
                var completed = (Task)typeof(JoinFlow).GetMethod("AttemptRejoin", flags)!.Invoke(flow, null)!;
                if (!completed.IsCompletedSuccessfully) throw new Exception("Unexpected extended rejoin wait");
            }
            else
            {
                stalePacket = wire.Frames[0].Packet;
            }
            RelayMethod("RelayRoomFeatures", "Seal").Invoke(null, [client]);
            client.OnPacketReceived(101, stalePacket!, NetTransferMode.Reliable, 0);
            if (Has(client, "CanRecover") != recovery || Has(client, "SyncTurns") != turns)
                throw new Exception("Late policy changed an active run");

            var currentService = Run.GetType().GetProperty("NetService")!;
            var previous = currentService.GetValue(Run);
            var register = RelayMethod("RelayRejoinCoordinator", "TryRegisterHostRecoveryRequest");
            try
            {
                currentService.SetValue(Run, host);
                if (recovery && !(bool)register.Invoke(null, [103UL])!) throw new Exception("Stale recovery request");
                host.OnPeerDisconnected(103, new NetErrorInfo(NetError.Timeout, false));
                if (recovery && !(bool)register.Invoke(null, [103UL])!) throw new Exception("Blocked second recovery");
            }
            finally
            {
                currentService.SetValue(Run, previous);
                RelayMethod("RelayRejoinCoordinator", "ResetHostPeerRecovery").Invoke(null, [103UL]);
            }
            if (Has(host, "CanRecover") != recovery || Has(host, "SyncTurns") != turns)
                throw new Exception("Peer left and changed the negotiated policy");
            RelayMethod("RelayRoomFeatures", "Clear").Invoke(null, [client]);
            if (Has(client, "SyncTurns") || Has(client, "CanRecover")) throw new Exception("Stale policy");
            cases++;
        }
        foreach (bool loaded in new[] { false, true })
        {
            Check(full, full, true, true, loaded);
            Check(full, default, false, false, loaded);
            Check(default, full, false, false, loaded);
            Check(full, off, true, false, loaded);
            Check(off, full, true, false, loaded);
        }
        return cases;
    }
}
