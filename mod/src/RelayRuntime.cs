using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Text.Json;
using System.Text.Json.Nodes;
using Godot;
using MegaCrit.Sts2.Core.Entities.Multiplayer;
using MegaCrit.Sts2.Core.Multiplayer;
using MegaCrit.Sts2.Core.Multiplayer.Connection;
using MegaCrit.Sts2.Core.Multiplayer.Game;
using MegaCrit.Sts2.Core.Multiplayer.Transport.ENet;
using MegaCrit.Sts2.Core.Nodes;
using MegaCrit.Sts2.Core.Nodes.CommonUi;
using MegaCrit.Sts2.Core.Platform;
using MegaCrit.Sts2.Core.Runs;

namespace Sts2RelayOptimizer;

internal static class RelayNetworkPause
{
    private static readonly object Sync = new();
    private static Godot.Timer? _timer;
    private static bool _paused;
    private static bool _treeWasPaused;
    private static bool _relayOwnsPause;
    private static string _reason = string.Empty;
    private static int _remainingSeconds;

    public static void Set(bool paused, string reason = "", int remainingSeconds = 0)
    {
        lock (Sync)
        {
            _paused = paused;
            _reason = reason;
            _remainingSeconds = Math.Max(0, remainingSeconds);
        }
        ScheduleApply();
    }

    public static void Reset()
    {
        Set(false);
    }

    private static void ScheduleApply()
    {
        try
        {
            Callable.From(Apply).CallDeferred();
        }
        catch
        {
        }
    }

    private static void Apply()
    {
        NGame? game = NGame.Instance;
        if (game == null || !GodotObject.IsInstanceValid(game))
        {
            return;
        }

        EnsureTimer(game);
        bool paused;
        lock (Sync)
        {
            paused = _paused;
        }

        SceneTree? tree = game.GetTree();
        if (tree == null)
        {
            return;
        }

        if (paused)
        {
            if (!_relayOwnsPause)
            {
                _treeWasPaused = tree.Paused;
                _relayOwnsPause = true;
            }
            game.TimeoutOverlay.ProcessMode = Node.ProcessModeEnum.Always;
            game.TimeoutOverlay.Visible = true;
            tree.Paused = true;
        }
        else if (_relayOwnsPause)
        {
            game.TimeoutOverlay.Visible = false;
            tree.Paused = _treeWasPaused;
            _treeWasPaused = false;
            _relayOwnsPause = false;
        }
    }

    private static void EnsureTimer(NGame game)
    {
        if (_timer != null && GodotObject.IsInstanceValid(_timer))
        {
            return;
        }

        _timer = new Godot.Timer
        {
            Name = "Sts2RelayOptimizerPauseTimer",
            WaitTime = 0.2,
            Autostart = true,
            ProcessMode = Node.ProcessModeEnum.Always
        };
        _timer.Connect(Godot.Timer.SignalName.Timeout, Callable.From(Apply));
        game.AddChild(_timer);
        _timer.Start();
    }
}

internal sealed class RelayHostRuntime : IAsyncDisposable
{
    private readonly string _serverHost;
    private readonly int _serverPort;
    private readonly string _nickname;
    private readonly NetHostGameService _netService;
    private readonly CancellationTokenSource _cts = new();
    private readonly ConcurrentDictionary<uint, RelayHostPeer> _peers = new();
    private readonly SemaphoreSlim _udpSendLock = new(1, 1);
    private readonly UdpClient _serverUdp;
    private readonly IPEndPoint _gameEndpoint = new(IPAddress.Loopback, 33771);
    private RelayControlConnection? _control;
    private byte[] _roomToken = Array.Empty<byte>();
    private byte[] _hostToken = Array.Empty<byte>();
    private string _roomId = string.Empty;
    private Task? _receiveTask;
    private Task? _heartbeatTask;
    private Task? _stateTask;
    private int _disposed;
    private bool _sessionBegun;
    private static RelayHostRuntime? _active;
    private static readonly SemaphoreSlim LifecycleLock = new(1, 1);

    private RelayHostRuntime(
        string serverHost,
        int serverPort,
        string nickname,
        NetHostGameService netService)
    {
        _serverHost = serverHost;
        _serverPort = serverPort;
        _nickname = nickname;
        _netService = netService;
        _serverUdp = new UdpClient(AddressFamily.InterNetwork);
        _serverUdp.Connect(serverHost, serverPort);
    }

    public static RelayHostRuntime? Active => _active;

    internal NetHostGameService NetService => _netService;

    public static void Start(NetHostGameService netService, int maxPlayers)
    {
        if (!RelayConfig.IsUsable)
        {
            return;
        }

        string host = RelayConfig.ServerHost;
        int port = RelayConfig.ServerPort;
        string nickname = RelayConfig.EffectiveNickname;
        _ = StartAsync(netService, maxPlayers, host, port, nickname);
    }

    private static async Task StartAsync(
        NetHostGameService netService,
        int maxPlayers,
        string host,
        int port,
        string nickname)
    {
        await LifecycleLock.WaitAsync();
        try
        {
            if (_active != null)
            {
                if (ReferenceEquals(_active._netService, netService))
                {
                    return;
                }
                RelayLog.Info("检测到上一次房主中转仍存在，先清理旧会话。");
                await _active.DisposeAsync();
            }

            RelayHostRuntime runtime = new(host, port, nickname, netService);
            try
            {
                await runtime.InitializeAsync(maxPlayers);
                if (!runtime._netService.IsConnected)
                {
                    await runtime.DisposeAsync();
                    return;
                }
                _active = runtime;
                RelayLog.Info($"房主房间已发布：{host}:{port}");
            }
            catch (Exception error)
            {
                RelayLog.Error($"发布房主房间失败：{error}");
                await runtime.DisposeAsync();
                RelayUi.ShowNetworkError(
                    $"无法连接联机优化服务器：{RelayApi.DescribeConnectionError(error, host, port)}");
                try
                {
                    netService.Disconnect(NetError.NoInternet, now: true);
                }
                catch
                {
                }
            }
        }
        finally
        {
            LifecycleLock.Release();
        }
    }

    public static void Stop(NetHostGameService netService)
    {
        RelayHostRuntime? active = _active;
        if (active != null && ReferenceEquals(active._netService, netService))
        {
            _ = active.DisposeAsync();
        }
    }

    private async Task InitializeAsync(int maxPlayers)
    {
        IReadOnlyList<RelaySavedSlot> savedSlots = RelaySaveSlots.ConsumePending();
        JsonObject create = new()
        {
            ["action"] = "create_room",
            ["protocol"] = RelayBuildInfo.ProtocolVersion,
            ["roomName"] = $"{_nickname}的房间",
            ["nickname"] = _nickname,
            ["netId"] = "1",
            ["maxPlayers"] = Math.Clamp(maxPlayers, 2, 8),
            ["modVersion"] = RelayBuildInfo.ModVersion,
            ["savedSlots"] = new JsonArray(savedSlots.Select(slot => (JsonNode)new JsonObject
            {
                ["netId"] = slot.NetId.ToString(),
                ["name"] = slot.Name,
                ["character"] = slot.Character,
                ["isHost"] = slot.IsHost
            }).ToArray())
        };
        (RelayControlConnection control, JsonElement response) =
            await RelayControlConnection.EstablishAsync(
                _serverHost,
                _serverPort,
                create,
                () => new JsonObject
                {
                    ["action"] = "resume_host",
                    ["protocol"] = 1,
                    ["roomId"] = _roomId,
                    ["hostToken"] = RelayWire.TokenText(_hostToken)
                },
                _cts.Token);

        _control = control;
        _roomId = RelayApi.ReadString(response, "roomId");
        if (!RelayWire.TryParseToken(
                RelayApi.ReadString(response, "hostToken"),
                RelayWire.HostTokenBytes,
                out _hostToken) ||
            !RelayWire.TryParseToken(
                _roomId,
                RelayWire.TokenBytes,
                out _roomToken))
        {
            throw new InvalidDataException("服务器返回的房间凭据无效。");
        }

        RelayNameDirectory.BeginSession(1, _nickname);
        _sessionBegun = true;
        RelayNameDirectory.Register(1, _nickname);
        _control.EventReceived += HandleControlEvent;
        _netService.Disconnected += HandleDisconnected;

        byte[] register = RelayWire.HostRegister(_roomToken, _hostToken);
        await _serverUdp.SendAsync(register.AsMemory(), _cts.Token);

        _receiveTask = Task.Run(() => ReceiveUdpLoopAsync(_cts.Token));
        _heartbeatTask = Task.Run(() => HeartbeatLoopAsync(_cts.Token));
        _stateTask = Task.Run(() => StartedStateLoopAsync(_cts.Token));
    }

    private void HandleDisconnected(NetErrorInfo info)
    {
        _ = DisposeAsync();
    }

    private void HandleControlEvent(JsonElement element)
    {
        string eventName = RelayApi.ReadString(element, "event");
        switch (eventName)
        {
            case "roster":
                ApplyRoster(element);
                break;

            case "network_state":
                RelayNetworkPause.Set(
                    RelayApi.ReadBool(element, "paused"),
                    RelayApi.ReadString(element, "reason"),
                    RelayApi.ReadInt(element, "remainingSeconds", 0));
                break;

            case "client_expired":
                ScheduleExpiredClientDisconnect(
                    RelayApi.ReadString(element, "netId"),
                    RelayApi.ReadString(element, "name"));
                break;

            case "room_closed":
                RelayNetworkPause.Reset();
                break;
        }
    }

    private void ScheduleExpiredClientDisconnect(string netIdText, string name)
    {
        if (!ulong.TryParse(netIdText, out ulong netId))
        {
            return;
        }

        try
        {
            Callable.From(() =>
            {
                RelayNetworkPause.Reset();
                if (!_netService.IsConnected)
                {
                    return;
                }
                RelayLog.Warn($"玩家 {name} 超出重连宽限，按原版逻辑移出房间。");
                try
                {
                    _netService.DisconnectClient(netId, NetError.Timeout);
                }
                catch (Exception error)
                {
                    RelayLog.Warn($"移除超时玩家失败：{error.Message}");
                }
            }).CallDeferred();
        }
        catch
        {
        }
    }

    private static void ApplyRoster(JsonElement element)
    {
        if (!element.TryGetProperty("players", out JsonElement players) ||
            players.ValueKind != JsonValueKind.Array)
        {
            return;
        }

        List<RelayPlayerInfo> roster = new();
        foreach (JsonElement player in players.EnumerateArray())
        {
            if (ulong.TryParse(RelayApi.ReadString(player, "netId"), out ulong netId))
            {
                roster.Add(new RelayPlayerInfo(netId, RelayApi.ReadString(player, "name")));
            }
        }
        RelayRoomCatalog.ApplyRoster(roster);
    }

    private async Task ReceiveUdpLoopAsync(CancellationToken cancellationToken)
    {
        while (!cancellationToken.IsCancellationRequested)
        {
            if (!_netService.IsConnected)
            {
                _ = Task.Run(async () => await DisposeAsync());
                break;
            }
            try
            {
                UdpReceiveResult result = await _serverUdp.ReceiveAsync(cancellationToken);
                if (!RelayWire.TryParse(result.Buffer, out RelayPacket packet))
                {
                    continue;
                }

                switch (packet.Type)
                {
                    case RelayPacketType.ServerHostData:
                    {
                        RelayHostPeer peer = _peers.GetOrAdd(
                            packet.ClientId,
                            id => new RelayHostPeer(this, id));
                        await peer.SendToGameAsync(packet.Payload, cancellationToken);
                        break;
                    }
                    case RelayPacketType.ServerHostClientAlive:
                        if (_peers.TryGetValue(packet.ClientId, out RelayHostPeer? alivePeer))
                        {
                            alivePeer.Touch();
                        }
                        break;
                }
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch (ObjectDisposedException)
            {
                break;
            }
            catch (Exception error)
            {
                RelayLog.Warn($"房主中转接收失败：{error.Message}");
            }
        }
    }

    private async Task HeartbeatLoopAsync(CancellationToken cancellationToken)
    {
        while (!cancellationToken.IsCancellationRequested)
        {
            try
            {
                byte[] packet = RelayWire.HostHeartbeat(_roomToken, _hostToken);
                await SendUdpAsync(packet, cancellationToken);
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch (Exception error)
            {
                RelayLog.Warn($"房主中转心跳失败：{error.Message}");
            }

            try
            {
                await Task.Delay(1000, cancellationToken);
            }
            catch (OperationCanceledException)
            {
                break;
            }
        }
    }

    private async Task StartedStateLoopAsync(CancellationToken cancellationToken)
    {
        bool? lastStarted = null;
        bool recordedSlots = false;
        while (!cancellationToken.IsCancellationRequested)
        {
            bool started = RunManager.Instance.IsInProgress;
            if (started && !recordedSlots)
            {
                recordedSlots = true;
                try
                {
                    Callable.From(RelaySaveSlots.RecordCurrentRun).CallDeferred();
                }
                catch
                {
                }
            }
            if (lastStarted != started && _control != null)
            {
                bool sent = await _control.TrySendAsync(new JsonObject
                {
                    ["action"] = "set_started",
                    ["hostToken"] = RelayWire.TokenText(_hostToken),
                    ["started"] = started
                });
                if (sent)
                {
                    lastStarted = started;
                }
            }

            try
            {
                await Task.Delay(1000, cancellationToken);
            }
            catch (OperationCanceledException)
            {
                break;
            }
        }
    }

    internal async Task SendUdpAsync(byte[] packet, CancellationToken cancellationToken)
    {
        await _udpSendLock.WaitAsync(cancellationToken);
        try
        {
            await _serverUdp.SendAsync(packet.AsMemory(), cancellationToken);
        }
        finally
        {
            _udpSendLock.Release();
        }
    }

    private async Task ForwardFromGameAsync(uint clientId, byte[] payload)
    {
        byte[] packet = RelayWire.HostData(clientId, payload);
        await SendUdpAsync(packet, _cts.Token);
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        if (_control != null && _hostToken.Length == RelayWire.HostTokenBytes)
        {
            try
            {
                await _control.TrySendAsync(new JsonObject
                {
                    ["action"] = "close_room",
                    ["hostToken"] = RelayWire.TokenText(_hostToken)
                });
                await Task.Delay(100);
            }
            catch
            {
            }
        }

        _cts.Cancel();
        _netService.Disconnected -= HandleDisconnected;
        RelayNetworkPause.Reset();
        foreach (RelayHostPeer peer in _peers.Values)
        {
            await peer.DisposeAsync();
        }
        _peers.Clear();

        await BestEffortAsync(_receiveTask);
        await BestEffortAsync(_heartbeatTask);
        await BestEffortAsync(_stateTask);
        if (_control != null)
        {
            await _control.DisposeAsync();
        }
        _serverUdp.Dispose();
        _udpSendLock.Dispose();
        _cts.Dispose();
        if (_sessionBegun)
        {
            _sessionBegun = false;
            RelayNameDirectory.EndSession();
        }
        if (Interlocked.CompareExchange(ref _active, null, this) != null)
        {
            RelayLog.Info("房主房间已关闭。");
        }
    }

    private static async Task BestEffortAsync(Task? task)
    {
        if (task == null)
        {
            return;
        }
        try
        {
            await task;
        }
        catch
        {
        }
    }

    private sealed class RelayHostPeer : IAsyncDisposable
    {
        private readonly RelayHostRuntime _owner;
        private readonly UdpClient _localGameSocket;
        private readonly CancellationTokenSource _cts = new();
        private readonly Task _receiveTask;
        private long _lastSeenTicks;

        public RelayHostPeer(RelayHostRuntime owner, uint clientId)
        {
            _owner = owner;
            ClientId = clientId;
            _localGameSocket = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
            Touch();
            _receiveTask = Task.Run(() => ReceiveLoopAsync(_cts.Token));
        }

        public uint ClientId { get; }

        public void Touch() => Interlocked.Exchange(ref _lastSeenTicks, DateTime.UtcNow.Ticks);

        public async Task SendToGameAsync(byte[] payload, CancellationToken cancellationToken)
        {
            Touch();
            await _localGameSocket.SendAsync(payload, payload.Length, _owner._gameEndpoint);
        }

        private async Task ReceiveLoopAsync(CancellationToken cancellationToken)
        {
            while (!cancellationToken.IsCancellationRequested)
            {
                try
                {
                    UdpReceiveResult result = await _localGameSocket.ReceiveAsync(cancellationToken);
                    Touch();
                    await _owner.ForwardFromGameAsync(ClientId, result.Buffer);
                }
                catch (OperationCanceledException)
                {
                    break;
                }
                catch (ObjectDisposedException)
                {
                    break;
                }
                catch (Exception error)
                {
                    RelayLog.Warn($"房主本地玩家桥接失败：{error.Message}");
                }
            }
        }

        public async ValueTask DisposeAsync()
        {
            _cts.Cancel();
            _localGameSocket.Dispose();
            try
            {
                await _receiveTask;
            }
            catch
            {
            }
            _cts.Dispose();
        }
    }
}

internal sealed class RelayClientInitializer : IClientConnectionInitializer
{
    private readonly RelayRoomInfo _room;
    private readonly ulong _netId;
    private readonly string _nickname;

    public RelayClientInitializer(RelayRoomInfo room, ulong netId, string nickname)
    {
        _room = room;
        _netId = netId;
        _nickname = nickname;
    }

    public PlatformType Platform => PlatformType.None;

    public ulong? GetHostId() => 1;

    public async Task<NetErrorInfo?> Connect(
        INetClientGameService netService,
        CancellationToken cancelToken = default)
    {
        RelayClientRuntime? runtime = null;
        try
        {
            runtime = await RelayClientRuntime.StartAsync(
                _room,
                _netId,
                _nickname,
                cancelToken);
            runtime.AttachNetService(netService);
            ENetClient client = new(netService);
            netService.Initialize(client, PlatformType.None);
            NetErrorInfo? result = await client.ConnectToHost(
                _netId,
                IPAddress.Loopback.ToString(),
                runtime.LocalProxyPort,
                cancelToken);
            if (result.HasValue)
            {
                await runtime.DisposeAsync();
                return result;
            }
            return null;
        }
        catch (OperationCanceledException)
        {
            if (runtime != null)
            {
                await runtime.DisposeAsync();
            }
            return new NetErrorInfo(NetError.CancelledJoin, selfInitiated: true);
        }
        catch (Exception error)
        {
            if (runtime != null)
            {
                await runtime.DisposeAsync();
            }
            RelayLog.Error($"加入中转房间失败：{error}");
            return new NetErrorInfo(NetError.NoInternet, selfInitiated: false);
        }
    }
}

internal sealed class RelayClientRuntime : IAsyncDisposable
{
    private readonly RelayRoomInfo _room;
    private readonly ulong _netId;
    private readonly string _nickname;
    private readonly CancellationTokenSource _cts = new();
    private readonly UdpClient _localProxy;
    private readonly UdpClient _serverUdp;
    private readonly SemaphoreSlim _udpSendLock = new(1, 1);
    private RelayControlConnection? _control;
    private byte[] _clientToken = Array.Empty<byte>();
    private IPEndPoint? _gameEndpoint;
    private Task? _receiveTask;
    private Task? _localProxyTask;
    private Task? _heartbeatTask;
    private INetClientGameService? _netService;
    private long _lastHeartbeatTicks;
    private bool _serverPaused;
    private int _disposed;
    private bool _sessionBegun;
    private static RelayClientRuntime? _active;

    private RelayClientRuntime(
        RelayRoomInfo room,
        ulong netId,
        string nickname,
        string serverHost,
        int serverPort)
    {
        _room = room;
        _netId = netId;
        _nickname = nickname;
        _localProxy = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
        LocalProxyPort = (ushort)((IPEndPoint)_localProxy.Client.LocalEndPoint!).Port;
        _serverUdp = new UdpClient(AddressFamily.InterNetwork);
        _serverUdp.Connect(serverHost, serverPort);
    }

    public ushort LocalProxyPort { get; }

    public static async Task<RelayClientRuntime> StartAsync(
        RelayRoomInfo room,
        ulong netId,
        string nickname,
        CancellationToken cancellationToken)
    {
        if (_active != null)
        {
            throw new InvalidOperationException("已有中转联机会话正在运行。");
        }

        RelayClientRuntime runtime = new(
            room,
            netId,
            nickname,
            RelayConfig.ServerHost,
            RelayConfig.ServerPort);
        try
        {
            await runtime.InitializeAsync(cancellationToken);
            _active = runtime;
            return runtime;
        }
        catch
        {
            await runtime.DisposeAsync();
            throw;
        }
    }

    private async Task InitializeAsync(CancellationToken cancellationToken)
    {
        JsonObject join = new()
        {
            ["action"] = "join_room",
            ["protocol"] = RelayBuildInfo.ProtocolVersion,
            ["roomId"] = _room.RoomId,
            ["nickname"] = _nickname,
            ["netId"] = _netId.ToString(),
            ["modVersion"] = RelayBuildInfo.ModVersion
        };
        (RelayControlConnection control, JsonElement response) =
            await RelayControlConnection.EstablishAsync(
                RelayConfig.ServerHost,
                RelayConfig.ServerPort,
                join,
                () => new JsonObject
                {
                    ["action"] = "resume_client",
                    ["protocol"] = 1,
                    ["clientToken"] = RelayWire.TokenText(_clientToken)
                },
                cancellationToken);

        _control = control;
        if (!RelayWire.TryParseToken(
                RelayApi.ReadString(response, "clientToken"),
                RelayWire.TokenBytes,
                out _clientToken))
        {
            throw new InvalidDataException("服务器返回的玩家凭据无效。");
        }

        RelayNameDirectory.BeginSession(_netId, _nickname);
        _sessionBegun = true;
        RelayNameDirectory.Register(_netId, _nickname);
        _control.EventReceived += HandleControlEvent;
        Interlocked.Exchange(ref _lastHeartbeatTicks, DateTime.UtcNow.Ticks);
        _receiveTask = Task.Run(() => ReceiveServerLoopAsync(_cts.Token));
        _localProxyTask = Task.Run(() => LocalProxyLoopAsync(_cts.Token));
        _heartbeatTask = Task.Run(() => HeartbeatLoopAsync(_cts.Token));
    }

    public void AttachNetService(INetClientGameService netService)
    {
        _netService = netService;
        netService.Disconnected += HandleDisconnected;
        netService.ConnectionFailed += HandleConnectionFailed;
    }

    private void HandleDisconnected(NetErrorInfo info)
    {
        _ = DisposeAsync();
    }

    private void HandleConnectionFailed(NetErrorInfo info)
    {
        // Mod/version mismatches fail during the game handshake, before the transport
        // reports Disconnected. Release the server session immediately so retries can
        // use the same NetId after the player changes their mods.
        _ = DisposeAsync();
    }

    private void HandleControlEvent(JsonElement element)
    {
        string eventName = RelayApi.ReadString(element, "event");
        switch (eventName)
        {
            case "roster":
                ApplyRoster(element);
                break;

            case "network_state":
                _serverPaused = RelayApi.ReadBool(element, "paused");
                RelayNetworkPause.Set(
                    _serverPaused,
                    RelayApi.ReadString(element, "reason"),
                    RelayApi.ReadInt(element, "remainingSeconds", 0));
                break;

            case "room_closed":
                RelayNetworkPause.Reset();
                ScheduleGameDisconnect(NetError.HostAbandoned);
                break;
        }
    }

    private void ApplyRoster(JsonElement element)
    {
        if (!element.TryGetProperty("players", out JsonElement players) ||
            players.ValueKind != JsonValueKind.Array)
        {
            return;
        }
        List<RelayPlayerInfo> roster = new();
        foreach (JsonElement player in players.EnumerateArray())
        {
            if (ulong.TryParse(RelayApi.ReadString(player, "netId"), out ulong netId))
            {
                roster.Add(new RelayPlayerInfo(netId, RelayApi.ReadString(player, "name")));
            }
        }
        RelayRoomCatalog.ApplyRoster(roster);
    }

    private void ScheduleGameDisconnect(NetError reason)
    {
        try
        {
            Callable.From(() =>
            {
                try
                {
                    _netService?.Disconnect(reason);
                }
                catch
                {
                }
            }).CallDeferred();
        }
        catch
        {
        }
    }

    private async Task ReceiveServerLoopAsync(CancellationToken cancellationToken)
    {
        while (!cancellationToken.IsCancellationRequested)
        {
            try
            {
                UdpReceiveResult result = await _serverUdp.ReceiveAsync(cancellationToken);
                if (!RelayWire.TryParse(result.Buffer, out RelayPacket packet))
                {
                    continue;
                }

                if (packet.Type == RelayPacketType.ServerClientData &&
                    packet.Token.SequenceEqual(_clientToken))
                {
                    IPEndPoint? gameEndpoint = _gameEndpoint;
                    if (gameEndpoint != null)
                    {
                        await _localProxy.SendAsync(
                            packet.Payload,
                            packet.Payload.Length,
                            gameEndpoint);
                    }
                }
                else if (packet.Type == RelayPacketType.ServerClientHeartbeat &&
                         packet.Token.SequenceEqual(_clientToken))
                {
                    Interlocked.Exchange(ref _lastHeartbeatTicks, DateTime.UtcNow.Ticks);
                    if (!_serverPaused)
                    {
                        RelayNetworkPause.Set(false);
                    }
                }
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch (ObjectDisposedException)
            {
                break;
            }
            catch (Exception error)
            {
                RelayLog.Warn($"玩家中转接收失败：{error.Message}");
            }
        }
    }

    private async Task HeartbeatLoopAsync(CancellationToken cancellationToken)
    {
        while (!cancellationToken.IsCancellationRequested)
        {
            try
            {
                await _udpSendLock.WaitAsync(cancellationToken);
                try
                {
                    byte[] heartbeat = RelayWire.ClientHeartbeat(_clientToken);
                    await _serverUdp.SendAsync(heartbeat.AsMemory(), cancellationToken);
                }
                finally
                {
                    _udpSendLock.Release();
                }

                DateTime lastAck = new(Interlocked.Read(ref _lastHeartbeatTicks), DateTimeKind.Utc);
                if ((DateTime.UtcNow - lastAck).TotalMilliseconds > 1500 && !_serverPaused)
                {
                    RelayNetworkPause.Set(true, "正在重连联机服务器");
                }
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch (Exception error)
            {
                RelayNetworkPause.Set(true, "正在重连联机服务器");
                RelayLog.Warn($"玩家中转心跳失败：{error.Message}");
            }

            try
            {
                await Task.Delay(500, cancellationToken);
            }
            catch (OperationCanceledException)
            {
                break;
            }
        }
    }

    private async Task LocalProxyLoopAsync(CancellationToken cancellationToken)
    {
        while (!cancellationToken.IsCancellationRequested)
        {
            try
            {
                UdpReceiveResult result = await _localProxy.ReceiveAsync(cancellationToken);
                _gameEndpoint = result.RemoteEndPoint;
                byte[] packet = RelayWire.ClientData(_clientToken, result.Buffer);
                await _udpSendLock.WaitAsync(cancellationToken);
                try
                {
                    await _serverUdp.SendAsync(packet.AsMemory(), cancellationToken);
                }
                finally
                {
                    _udpSendLock.Release();
                }
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch (ObjectDisposedException)
            {
                break;
            }
            catch (Exception error)
            {
                RelayLog.Warn($"玩家本地中转失败：{error.Message}");
            }
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }
        if (_control != null && _clientToken.Length == RelayWire.TokenBytes)
        {
            try
            {
                await _control.TrySendAsync(new JsonObject
                {
                    ["action"] = "leave_room",
                    ["clientToken"] = RelayWire.TokenText(_clientToken)
                });
                await Task.Delay(50);
            }
            catch
            {
            }
        }

        _cts.Cancel();
        if (_netService != null)
        {
            _netService.Disconnected -= HandleDisconnected;
            _netService.ConnectionFailed -= HandleConnectionFailed;
        }
        RelayNetworkPause.Reset();
        _localProxy.Dispose();
        _serverUdp.Dispose();
        await BestEffortAsync(_receiveTask);
        await BestEffortAsync(_localProxyTask);
        await BestEffortAsync(_heartbeatTask);
        if (_control != null)
        {
            await _control.DisposeAsync();
        }
        _udpSendLock.Dispose();
        _cts.Dispose();
        if (_sessionBegun)
        {
            _sessionBegun = false;
            RelayNameDirectory.EndSession();
        }
        Interlocked.CompareExchange(ref _active, null, this);
    }

    private static async Task BestEffortAsync(Task? task)
    {
        if (task == null)
        {
            return;
        }
        try
        {
            await task;
        }
        catch
        {
        }
    }
}

internal static class RelayUi
{
    public static void ShowMessage(string title, string message)
    {
        try
        {
            Callable.From(() =>
            {
                NErrorPopup? popup = NErrorPopup.Create(title, message, showReportBugButton: false);
                if (popup != null && NModalContainer.Instance != null)
                {
                    NModalContainer.Instance.Add(popup);
                }
            }).CallDeferred();
        }
        catch
        {
        }
    }

    public static void ShowNetworkError(string message)
    {
        RelayLog.Error(message);
        try
        {
            Callable.From(() =>
            {
                NErrorPopup? popup = NErrorPopup.Create(new NetErrorInfo(NetError.NoInternet, selfInitiated: false));
                if (popup != null && NModalContainer.Instance != null)
                {
                    NModalContainer.Instance.Add(popup);
                }
            }).CallDeferred();
        }
        catch
        {
        }
    }
}

