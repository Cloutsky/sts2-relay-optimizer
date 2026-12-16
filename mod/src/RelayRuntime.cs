using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Net.WebSockets;
using System.Reflection;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading.Channels;
using Godot;
using HarmonyLib;
using MegaCrit.Sts2.Core.Entities.Multiplayer;
using MegaCrit.Sts2.Core.Multiplayer;
using MegaCrit.Sts2.Core.Multiplayer.Connection;
using MegaCrit.Sts2.Core.Multiplayer.Game;
using MegaCrit.Sts2.Core.Multiplayer.Transport;
using MegaCrit.Sts2.Core.Nodes;
using MegaCrit.Sts2.Core.Nodes.CommonUi;
using MegaCrit.Sts2.Core.Platform;
using MegaCrit.Sts2.Core.Runs;

namespace Sts2RelayOptimizer;

internal static class RelayRejoinPolicy
{
    private static readonly object Sync = new();
    private static int _roomEnabled = 1;
    private static string _roomReason = string.Empty;

    public static bool Enabled =>
        RelayConfig.ReconnectEnabled &&
        Volatile.Read(ref _roomEnabled) == 1;

    public static string DisabledReason
    {
        get
        {
            if (!RelayConfig.ReconnectEnabled)
            {
                return "本机未启用断线重连";
            }
            lock (Sync)
            {
                return _roomReason;
            }
        }
    }

    public static void Set(bool enabled, string? reason = null)
    {
        lock (Sync)
        {
            bool previous = _roomEnabled != 0;
            Volatile.Write(ref _roomEnabled, enabled ? 1 : 0);
            _roomReason = enabled
                ? string.Empty
                : string.IsNullOrWhiteSpace(reason)
                    ? "房间内存在未启用断线重连的玩家"
                    : reason;
            if (previous != enabled)
            {
                RelayLog.Info(
                    enabled
                        ? "房间级断线重连已启用。"
                        : $"房间级断线重连已关闭：{_roomReason}");
            }
        }
    }

    public static void Reset()
    {
        Set(true);
    }

    public static void ApplyState(JsonElement element)
    {
        bool enabled = RelayApi.ReadBool(element, "enabled");
        List<string> disabledBy = new();
        if (element.TryGetProperty("disabledBy", out JsonElement names) &&
            names.ValueKind == JsonValueKind.Array)
        {
            foreach (JsonElement name in names.EnumerateArray())
            {
                if (name.ValueKind == JsonValueKind.String &&
                    !string.IsNullOrWhiteSpace(name.GetString()))
                {
                    disabledBy.Add(name.GetString()!);
                }
            }
        }
        Set(
            enabled,
            disabledBy.Count == 0
                ? "房间内存在未启用断线重连的玩家"
                : $"未启用：{string.Join("、", disabledBy)}");
    }
}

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
    private RelayControlConnection? _control;
    private RelayDataSocket? _data;
    private WebSocketNetHost? _transport;
    private string _roomId = string.Empty;
    private string _hostToken = string.Empty;
    private Task? _stateTask;
    private int _disposed;
    private int _lobbyClosed;
    private bool _sessionBegun;
    private readonly SemaphoreSlim _stateSignal = new(0, int.MaxValue);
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
    }

    public static RelayHostRuntime? Active => _active;

    internal NetHostGameService NetService => _netService;

    public static async Task<NetErrorInfo?> StartAsync(
        NetHostGameService netService,
        int maxPlayers)
    {
        if (!RelayConfig.IsUsable)
        {
            return new NetErrorInfo(NetError.InvalidJoin, selfInitiated: true);
        }

        await LifecycleLock.WaitAsync();
        try
        {
            if (_active != null)
            {
                if (ReferenceEquals(_active._netService, netService))
                {
                    return null;
                }
                await _active.DisposeAsync();
            }

            RelayHostRuntime runtime = new(
                RelayConfig.ServerHost,
                RelayConfig.ServerPort,
                RelayConfig.EffectiveNickname,
                netService);
            try
            {
                await runtime.InitializeAsync(maxPlayers);
                _active = runtime;
                RelayLog.Info(
                    $"房主 WebSocket 房间已发布：{runtime._serverHost}:{runtime._serverPort}");
                return null;
            }
            catch (Exception error)
            {
                RelayLog.Error($"发布房主房间失败：{error}");
                await runtime.DisposeAsync();
                RelayUi.ShowNetworkError(
                    $"无法连接联机优化服务器：{RelayApi.DescribeConnectionError(
                        error,
                        RelayConfig.ServerHost,
                        RelayConfig.ServerPort)}");
                return new NetErrorInfo(NetError.NoInternet, selfInitiated: false);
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
        IReadOnlyList<RelaySavedSlot> savedSlots =
            await RelaySaveSlots.ConsumePendingResolvedAsync(_cts.Token);
        JsonObject create = new()
        {
            ["action"] = "create_room",
            ["protocol"] = RelayBuildInfo.ProtocolVersion,
            ["roomName"] = RelayText.Get("room.name", _nickname),
            ["nickname"] = _nickname,
            ["netId"] = "1",
            ["maxPlayers"] = Math.Clamp(maxPlayers, 2, 8),
            ["modVersion"] = RelayBuildInfo.ModVersion,
            ["reconnectEnabled"] = RelayConfig.ReconnectEnabled,
            ["savedSlots"] = new JsonArray(savedSlots.Select(slot =>
                (JsonNode)new JsonObject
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
                    ["protocol"] = RelayBuildInfo.ProtocolVersion,
                    ["roomId"] = _roomId,
                    ["hostToken"] = _hostToken
                },
                _cts.Token);
        _control = control;
        _roomId = RelayApi.ReadString(response, "roomId");
        _hostToken = RelayApi.ReadString(response, "hostToken");
        RelayRejoinPolicy.Set(
            RelayApi.ReadBool(response, "reconnectEnabled"));
        string controlToken = RelayApi.ReadString(response, "controlToken");
        if (string.IsNullOrWhiteSpace(_roomId) ||
            string.IsNullOrWhiteSpace(_hostToken) ||
            string.IsNullOrWhiteSpace(controlToken))
        {
            throw new InvalidDataException("服务器返回的房间凭据无效。");
        }

        _data = new RelayDataSocket(_serverHost, _serverPort, "/ws/data", controlToken);
        _transport = new WebSocketNetHost(
            _netService,
            _data,
            _roomId,
            _nickname,
            _cts,
            SetLobbyClosed);
        FieldInfo? netHostField = AccessTools.Field(
            typeof(NetHostGameService),
            "_netHost");
        if (netHostField == null)
        {
            throw new MissingFieldException(
                typeof(NetHostGameService).FullName,
                "_netHost");
        }
        netHostField.SetValue(_netService, _transport);
        AccessTools.Field(
            typeof(NetHostGameService),
            "<Platform>k__BackingField")?.SetValue(
                _netService,
                PlatformType.None);
        await _data.ConnectAsync(_cts.Token);
        _transport.MarkConnected();

        RelayNameDirectory.BeginSession(1, _nickname);
        RelayNameDirectory.Register(1, _nickname);
        _sessionBegun = true;
        _control.EventReceived += HandleControlEvent;
        _control.ResumeRejected += HandleResumeRejected;
        _stateTask = Task.Run(() => StartedStateLoopAsync(_cts.Token));
    }

    private void HandleControlEvent(JsonElement element)
    {
        string eventName = RelayApi.ReadString(element, "event");
        if (eventName == "roster")
        {
            ApplyRoster(element);
        }
        else if (eventName == "network_state")
        {
            RelayNetworkPause.Set(
                RelayApi.ReadBool(element, "paused"),
                RelayApi.ReadString(element, "reason"),
                RelayApi.ReadInt(element, "remainingSeconds", 0));
        }
        else if (eventName == "room_closed")
        {
            RelayNetworkPause.Reset();
        }
        else if (eventName == "reconnect_state")
        {
            RelayRejoinPolicy.ApplyState(element);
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
                roster.Add(new RelayPlayerInfo(
                    netId,
                    RelayApi.ReadString(player, "name")));
            }
        }
        RelayRoomCatalog.ApplyRoster(roster);
    }

    private async Task StartedStateLoopAsync(CancellationToken cancellationToken)
    {
        bool? lastStarted = null;
        bool recordedSlots = false;
        while (!cancellationToken.IsCancellationRequested)
        {
            bool runInProgress = false;
            try
            {
                runInProgress = RunManager.Instance.IsInProgress;
            }
            catch
            {
            }
            bool started =
                Volatile.Read(ref _lobbyClosed) != 0 || runInProgress;
            if (runInProgress && !recordedSlots)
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
                    ["hostToken"] = _hostToken,
                    ["started"] = started
                });
                if (sent)
                {
                    lastStarted = started;
                }
            }
            try
            {
                await _stateSignal.WaitAsync(
                    TimeSpan.FromSeconds(1),
                    cancellationToken);
            }
            catch (OperationCanceledException)
            {
                break;
            }
        }
    }

    private void SetLobbyClosed(bool isClosed)
    {
        if (Volatile.Read(ref _disposed) != 0)
        {
            return;
        }
        Volatile.Write(ref _lobbyClosed, isClosed ? 1 : 0);
        try
        {
            _stateSignal.Release();
        }
        catch (ObjectDisposedException)
        {
        }
    }

    private void HandleResumeRejected(string message)
    {
        RelayLog.Warn($"房主控制会话无法恢复：{message}");
        RelayNetworkPause.Reset();
        try
        {
            Callable.From(() =>
            {
                if (_netService.IsConnected)
                {
                    _netService.Disconnect(NetError.HostAbandoned, now: true);
                }
            }).CallDeferred();
        }
        catch
        {
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }
        if (_control != null && !string.IsNullOrWhiteSpace(_hostToken))
        {
            try
            {
                await _control.TrySendAsync(new JsonObject
                {
                    ["action"] = "close_room",
                    ["hostToken"] = _hostToken
                });
                await Task.Delay(100);
            }
            catch
            {
            }
        }
        _cts.Cancel();
        if (_control != null)
        {
            _control.EventReceived -= HandleControlEvent;
            _control.ResumeRejected -= HandleResumeRejected;
        }
        if (_data != null)
        {
            await _data.DisposeAsync();
        }
        if (_control != null)
        {
            await _control.DisposeAsync();
        }
        if (_stateTask != null)
        {
            await RelayRuntimeHelpers.BestEffortAsync(_stateTask);
        }
        _stateSignal.Dispose();
        if (_sessionBegun)
        {
            RelayNameDirectory.EndSession();
        }
        RelayNetworkPause.Reset();
        RelayRejoinPolicy.Reset();
        _cts.Dispose();
        if (ReferenceEquals(_active, this))
        {
            _active = null;
        }
    }
}

internal sealed class RelayClientInitializer : IClientConnectionInitializer
{
    private readonly RelayRoomInfo _room;
    private readonly ulong _netId;
    private readonly string _nickname;
    private readonly string? _rejoinToken;

    public RelayClientInitializer(
        RelayRoomInfo room,
        ulong netId,
        string nickname,
        string? rejoinToken)
    {
        _room = room;
        _netId = netId;
        _nickname = nickname;
        _rejoinToken = rejoinToken;
    }

    public PlatformType Platform => PlatformType.None;

    public bool IsRejoin => !string.IsNullOrWhiteSpace(_rejoinToken);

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
                _rejoinToken,
                cancelToken);
            WebSocketNetClient client = new(
                netService,
                runtime,
                _netId);
            netService.Initialize(client, PlatformType.None);
            await client.ConnectAsync(cancelToken);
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
        catch (RelayServerRejectedException error)
        {
            if (runtime != null)
            {
                await runtime.DisposeAsync();
            }
            if (!string.IsNullOrWhiteSpace(_rejoinToken) &&
                error.Code is
                    "room_closed" or
                    "rejoin_denied" or
                    "reconnect_disabled" or
                    "version_mismatch")
            {
                RelayRejoinStore.Forget(
                    RelayConfig.ServerHost,
                    RelayConfig.ServerPort,
                    _room.RoomId);
            }
            RelayLog.Warn($"服务器拒绝恢复房间：{error.Message}");
            return new NetErrorInfo(NetError.TryAgainLater, selfInitiated: false);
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
    private readonly string _serverHost;
    private readonly int _serverPort;
    private readonly string _roomId;
    private readonly CancellationTokenSource _cts = new();
    private RelayControlConnection? _control;
    private RelayDataSocket? _data;
    private string _clientToken = string.Empty;
    private ulong _netId;
    private bool _sessionBegun;
    private int _disposed;

    private RelayClientRuntime(
        string serverHost,
        int serverPort,
        string roomId)
    {
        _serverHost = serverHost;
        _serverPort = serverPort;
        _roomId = roomId;
    }

    internal RelayDataSocket Data =>
        _data ?? throw new InvalidOperationException("WebSocket 数据连接尚未建立。");

    internal string RoomId => _roomId;

    internal async Task LeaveAsync()
    {
        if (_control != null && !string.IsNullOrWhiteSpace(_clientToken))
        {
            await _control.TrySendAsync(new JsonObject
            {
                ["action"] = "leave_room",
                ["clientToken"] = _clientToken,
                ["revokeRejoin"] = true
            });
        }
        RelayRejoinStore.Forget(_serverHost, _serverPort, _roomId);
    }

    public static async Task<RelayClientRuntime> StartAsync(
        RelayRoomInfo room,
        ulong netId,
        string nickname,
        string? rejoinToken,
        CancellationToken cancellationToken)
    {
        RelayClientRuntime runtime = new(
            RelayConfig.ServerHost,
            RelayConfig.ServerPort,
            room.RoomId);
        try
        {
            await runtime.InitializeAsync(
                room,
                netId,
                nickname,
                rejoinToken,
                cancellationToken);
            return runtime;
        }
        catch
        {
            await runtime.DisposeAsync();
            throw;
        }
    }

    private async Task InitializeAsync(
        RelayRoomInfo room,
        ulong netId,
        string nickname,
        string? rejoinToken,
        CancellationToken cancellationToken)
    {
        _netId = netId;
        JsonObject join = new()
        {
            ["action"] = "join_room",
            ["protocol"] = RelayBuildInfo.ProtocolVersion,
            ["roomId"] = room.RoomId,
            ["nickname"] = nickname,
            ["netId"] = netId.ToString(),
            ["modVersion"] = RelayBuildInfo.ModVersion,
            ["reconnectEnabled"] = RelayConfig.ReconnectEnabled,
            ["rejoinToken"] = rejoinToken ?? string.Empty
        };
        (RelayControlConnection control, JsonElement response) =
            await RelayControlConnection.EstablishAsync(
                _serverHost,
                _serverPort,
                join,
                () => new JsonObject
                {
                    ["action"] = "resume_client",
                    ["protocol"] = RelayBuildInfo.ProtocolVersion,
                    ["clientToken"] = _clientToken
                },
                cancellationToken);
        _control = control;
        _clientToken = RelayApi.ReadString(response, "clientToken");
        string newRejoinToken = RelayApi.ReadString(response, "rejoinToken");
        string controlToken = RelayApi.ReadString(response, "controlToken");
        RelayRejoinPolicy.Set(
            RelayApi.ReadBool(response, "reconnectEnabled"));
        if (string.IsNullOrWhiteSpace(_clientToken) ||
            string.IsNullOrWhiteSpace(controlToken))
        {
            throw new InvalidDataException("服务器返回的玩家凭据无效。");
        }
        int rejoinReservationSeconds = RelayApi.ReadInt(
            response,
            "rejoinReservationSeconds",
            900);
        ApplyRoster(response);
        RelayRejoinStore.Remember(
            _serverHost,
            _serverPort,
            _roomId,
            room.RoomName,
            netId,
            newRejoinToken,
            rejoinReservationSeconds);
        _control.EventReceived += HandleControlEvent;
        _control.ResumeRejected += HandleResumeRejected;
        RelayNameDirectory.BeginSession(netId, nickname);
        _sessionBegun = true;
        _data = new RelayDataSocket(
            _serverHost,
            _serverPort,
            "/ws/data",
            controlToken);
    }

    private void HandleControlEvent(JsonElement element)
    {
        string eventName = RelayApi.ReadString(element, "event");
        if (eventName == "roster")
        {
            ApplyRoster(element);
        }
        else if (eventName == "network_state")
        {
            RelayNetworkPause.Set(
                RelayApi.ReadBool(element, "paused"),
                RelayApi.ReadString(element, "reason"),
                RelayApi.ReadInt(element, "remainingSeconds", 0));
        }
        else if (eventName == "room_closed")
        {
            RelayRejoinStore.Forget(_serverHost, _serverPort, _roomId);
            RelayNetworkPause.Reset();
        }
        else if (eventName == "client_expired" &&
                 ulong.TryParse(
                     RelayApi.ReadString(element, "netId"),
                     out ulong expiredNetId) &&
                 expiredNetId == _netId)
        {
            RelayRejoinStore.Forget(_serverHost, _serverPort, _roomId);
            _data?.Close("client_expired");
        }
        else if (eventName == "reconnect_state")
        {
            RelayRejoinPolicy.ApplyState(element);
        }
    }

    private void HandleResumeRejected(string message)
    {
        RelayLog.Warn($"玩家控制会话无法恢复：{message}");
        RelayRejoinStore.Forget(_serverHost, _serverPort, _roomId);
        RelayNetworkPause.Reset();
        _data?.Close("control_resume_rejected");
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
            if (ulong.TryParse(
                    RelayApi.ReadString(player, "netId"),
                    out ulong netId))
            {
                roster.Add(new RelayPlayerInfo(
                    netId,
                    RelayApi.ReadString(player, "name")));
            }
        }
        RelayRoomCatalog.ApplyRoster(roster);
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }
        _cts.Cancel();
        if (_control != null)
        {
            _control.EventReceived -= HandleControlEvent;
            _control.ResumeRejected -= HandleResumeRejected;
        }
        if (_data != null)
        {
            await _data.DisposeAsync();
        }
        if (_control != null)
        {
            await _control.DisposeAsync();
        }
        if (_sessionBegun)
        {
            RelayNameDirectory.EndSession();
            _sessionBegun = false;
        }
        RelayNetworkPause.Reset();
        RelayRejoinPolicy.Reset();
        _cts.Dispose();
    }
}

internal sealed class WebSocketNetClient : NetClient
{
    private readonly RelayClientRuntime _runtime;
    private readonly ulong _netId;
    private readonly ConcurrentQueue<RelayInboundMessage> _inbound = new();
    private bool _connected;

    public WebSocketNetClient(
        INetClientHandler handler,
        RelayClientRuntime runtime,
        ulong netId)
        : base(handler)
    {
        _runtime = runtime;
        _netId = netId;
    }

    public override bool IsConnected => _connected;
    public override ulong NetId => _netId;
    public override ulong HostNetId => 1;
    // The game passes this value to Steam as steam_player_group. Host and
    // clients must report the same room identifier so friends are grouped
    // together in Steam's "playing with" status.
    public override string? GetRawLobbyIdentifier() =>
        _connected ? _runtime.RoomId : null;

    public async Task ConnectAsync(CancellationToken cancellationToken)
    {
        _runtime.Data.MessageReceived += OnMessage;
        _runtime.Data.Closed += OnClosed;
        await _runtime.Data.ConnectAsync(cancellationToken);
        _connected = true;
        RelayLog.Info("WebSocket 游戏数据通道已连接，开始大厅握手。");
        _handler.OnConnectedToHost();
    }

    private void OnMessage(RelayInboundMessage message)
    {
        if (message.Kind == RelayInboundKind.Ready)
        {
            RelayLog.Info("WebSocket 游戏数据通道已就绪。");
            return;
        }
        _inbound.Enqueue(message);
    }

    private void OnClosed(Exception? error)
    {
        if (error != null)
        {
            RelayLog.Warn($"WebSocket 游戏数据通道异常关闭：{error.Message}");
        }
        _inbound.Enqueue(new RelayInboundMessage(
            RelayInboundKind.Closed,
            0,
            NetTransferMode.Reliable,
            0,
            Array.Empty<byte>(),
            error?.Message ?? string.Empty));
    }

    public override void Update()
    {
        while (_inbound.TryDequeue(out RelayInboundMessage message))
        {
            switch (message.Kind)
            {
                case RelayInboundKind.Data:
                    _handler.OnPacketReceived(
                        HostNetId,
                        message.Payload,
                        message.Mode,
                        message.Channel);
                    break;
                case RelayInboundKind.Closed:
                    if (!_connected)
                    {
                        break;
                    }
                    _connected = false;
                    try
                    {
                        _handler.OnDisconnectedFromHost(
                            HostNetId,
                            new NetErrorInfo(NetError.Timeout, selfInitiated: false));
                    }
                    finally
                    {
                        _ = _runtime.DisposeAsync().AsTask();
                    }
                    break;
            }
        }
    }

    public override void SendMessageToHost(
        byte[] bytes,
        int length,
        NetTransferMode mode,
        int channel)
    {
        byte[] payload = RelayDataSocket.EncodeClientFrame(
            bytes,
            length,
            mode,
            channel);
        _ = _runtime.Data.TrySendBinaryAsync(payload);
    }

    public override void DisconnectFromHost(NetError reason, bool now)
    {
        bool notifyLocally = _connected;
        _connected = false;
        bool leaveRoom = ShouldLeaveRoom(reason);
        _runtime.Data.Close(reason.ToString());
        _ = FinishDisconnectAsync(leaveRoom);
        if (notifyLocally)
        {
            _handler.OnDisconnectedFromHost(
                HostNetId,
                new NetErrorInfo(reason, selfInitiated: true));
        }
    }

    private async Task FinishDisconnectAsync(bool leaveRoom)
    {
        try
        {
            if (leaveRoom)
            {
                await _runtime.LeaveAsync();
            }
        }
        catch
        {
        }
        finally
        {
            await _runtime.DisposeAsync();
        }
    }

    private static bool ShouldLeaveRoom(NetError reason)
    {
        // Join rejects, handshake failures and run-level terminal errors must
        // release the server seat immediately. Only transport failures keep
        // the rejoin reservation alive.
        return reason is
            NetError.Quit or
            NetError.QuitGameOver or
            NetError.HostAbandoned or
            NetError.Kicked or
            NetError.InvalidJoin or
            NetError.CancelledJoin or
            NetError.FailedToHost or
            NetError.SecureConnectionFailed ||
            (int)reason is >= 100 and < 200;
    }
}

internal sealed class WebSocketNetHost : NetHost
{
    private readonly RelayDataSocket _data;
    private readonly string _roomId;
    private readonly string _nickname;
    private readonly CancellationTokenSource _lifetime;
    private readonly Action<bool> _setHostClosed;
    private readonly ConcurrentQueue<RelayInboundMessage> _inbound = new();
    private readonly HashSet<ulong> _peers = new();
    private bool _connected;

    public WebSocketNetHost(
        INetHostHandler handler,
        RelayDataSocket data,
        string roomId,
        string nickname,
        CancellationTokenSource lifetime,
        Action<bool> setHostClosed)
        : base(handler)
    {
        _data = data;
        _roomId = roomId;
        _nickname = nickname;
        _lifetime = lifetime;
        _setHostClosed = setHostClosed;
        _data.MessageReceived += _inbound.Enqueue;
        _data.Closed += OnClosed;
    }

    public override bool IsConnected => _connected;
    public override ulong NetId => 1;
    public override IEnumerable<ulong> ConnectedPeerIds => _peers;
    public override string? GetRawLobbyIdentifier() =>
        _connected ? _roomId : null;

    internal void MarkConnected()
    {
        _connected = true;
    }

    private void OnClosed(Exception? error)
    {
        _inbound.Enqueue(new RelayInboundMessage(
            RelayInboundKind.Closed,
            0,
            NetTransferMode.Reliable,
            0,
            Array.Empty<byte>(),
            error?.Message ?? string.Empty));
    }

    public override void Update()
    {
        while (_inbound.TryDequeue(out RelayInboundMessage message))
        {
            switch (message.Kind)
            {
                case RelayInboundKind.PeerConnected:
                    if (_peers.Add(message.SenderId))
                    {
                        RelayLog.Info($"WebSocket 客机已连接：{message.SenderId}。");
                        _handler.OnPeerConnected(message.SenderId);
                    }
                    break;
                case RelayInboundKind.PeerDisconnected:
                    if (_peers.Remove(message.SenderId))
                    {
                        RelayLog.Info($"WebSocket 客机已断开：{message.SenderId}。");
                        _handler.OnPeerDisconnected(
                            message.SenderId,
                            new NetErrorInfo(NetError.Timeout, selfInitiated: false));
                    }
                    break;
                case RelayInboundKind.Data:
                    _handler.OnPacketReceived(
                        message.SenderId,
                        message.Payload,
                        message.Mode,
                        message.Channel);
                    break;
                case RelayInboundKind.Closed:
                    if (!_connected)
                    {
                        break;
                    }
                    _connected = false;
                    _handler.OnDisconnected(
                        new NetErrorInfo(NetError.InternalError, selfInitiated: false));
                    break;
            }
        }
    }

    public override void SendMessageToAll(
        byte[] bytes,
        int length,
        NetTransferMode mode,
        int channel)
    {
        foreach (ulong peerId in _peers)
        {
            SendMessageToClient(peerId, bytes, length, mode, channel);
        }
    }

    public override void SendMessageToClient(
        ulong peerId,
        byte[] bytes,
        int length,
        NetTransferMode mode,
        int channel)
    {
        byte[] frame = RelayDataSocket.EncodeTargetFrame(
            peerId,
            bytes,
            length,
            mode,
            channel);
        _ = _data.TrySendBinaryAsync(frame);
    }

    public override void DisconnectClient(
        ulong peerId,
        NetError reason,
        bool now,
        string? debugReason)
    {
        if (_peers.Remove(peerId))
        {
            _handler.OnPeerDisconnected(
                peerId,
                new NetErrorInfo(reason, selfInitiated: true));
        }
        _ = _data.TrySendJsonAsync(new JsonObject
        {
            ["event"] = "disconnect_peer",
            ["netId"] = peerId.ToString(),
            ["reason"] = debugReason ?? string.Empty
        });
    }

    public override void StopHost(NetError reason, bool now)
    {
        bool notifyLocally = _connected;
        _connected = false;
        _data.Close(reason.ToString());
        if (notifyLocally)
        {
            _handler.OnDisconnected(
                new NetErrorInfo(reason, selfInitiated: true));
        }
    }

    public override void SetHostIsClosed(bool isClosed)
    {
        try
        {
            _setHostClosed(isClosed);
        }
        catch (ObjectDisposedException)
        {
        }
    }
}

internal sealed class RelayDataSocket : IAsyncDisposable
{
    private const int MaxDataMessageBytes = 64 * 1024 * 1024;
    private const int MaxQueuedMessages = 4096;
    private readonly string _host;
    private readonly int _port;
    private readonly string _path;
    private readonly string _token;
    private readonly ClientWebSocket _socket = new();
    private readonly Channel<RelayOutboundMessage> _sendQueue =
        Channel.CreateBounded<RelayOutboundMessage>(new BoundedChannelOptions(
            MaxQueuedMessages)
        {
            SingleReader = true,
            SingleWriter = false,
            AllowSynchronousContinuations = false,
            FullMode = BoundedChannelFullMode.Wait
        });
    private readonly CancellationTokenSource _cts = new();
    private Task? _receiveTask;
    private Task? _sendTask;
    private int _closed;

    public RelayDataSocket(
        string host,
        int port,
        string path,
        string token)
    {
        _host = host;
        _port = port;
        _path = path;
        _token = token;
    }

    public event Action<RelayInboundMessage>? MessageReceived;
    public event Action<Exception?>? Closed;

    public async Task ConnectAsync(CancellationToken cancellationToken)
    {
        Uri httpUri = RelayApi.BuildUri(
            _host,
            _port,
            _path + "?token=" + Uri.EscapeDataString(_token));
        Uri uri = new UriBuilder(httpUri)
        {
            Scheme = httpUri.Scheme == Uri.UriSchemeHttps ? "wss" : "ws"
        }.Uri;
        await _socket.ConnectAsync(uri, cancellationToken);
        _receiveTask = Task.Run(() => ReceiveLoopAsync(_cts.Token));
        _sendTask = Task.Run(() => SendLoopAsync(_cts.Token));
    }

    public Task<bool> TrySendBinaryAsync(byte[] bytes) =>
        EnqueueSend(bytes, WebSocketMessageType.Binary);

    public Task<bool> TrySendJsonAsync(JsonNode node)
    {
        byte[] bytes = Encoding.UTF8.GetBytes(node.ToJsonString());
        return EnqueueSend(bytes, WebSocketMessageType.Text);
    }

    private Task<bool> EnqueueSend(byte[] bytes, WebSocketMessageType type)
    {
        if (_socket.State != WebSocketState.Open ||
            Volatile.Read(ref _closed) != 0)
        {
            return Task.FromResult(false);
        }
        TaskCompletionSource<bool> completion = new(
            TaskCreationOptions.RunContinuationsAsynchronously);
        if (!_sendQueue.Writer.TryWrite(new RelayOutboundMessage(
                bytes,
                type,
                completion)))
        {
            _socket.Abort();
            _cts.Cancel();
            return Task.FromResult(false);
        }
        return completion.Task;
    }

    private async Task SendLoopAsync(CancellationToken cancellationToken)
    {
        try
        {
            await foreach (RelayOutboundMessage message in
                           _sendQueue.Reader.ReadAllAsync(cancellationToken))
            {
                try
                {
                    if (message.Type == WebSocketMessageType.Close)
                    {
                        await _socket.CloseOutputAsync(
                            WebSocketCloseStatus.NormalClosure,
                            "remote_closed",
                            cancellationToken);
                    }
                    else
                    {
                        await _socket.SendAsync(
                            message.Bytes.AsMemory(),
                            message.Type,
                            endOfMessage: true,
                            cancellationToken);
                    }
                    message.Completion.TrySetResult(true);
                }
                catch
                {
                    message.Completion.TrySetResult(false);
                    _cts.Cancel();
                    break;
                }
            }
        }
        catch (OperationCanceledException)
        {
        }
        finally
        {
            _sendQueue.Writer.TryComplete();
            while (_sendQueue.Reader.TryRead(out RelayOutboundMessage pending))
            {
                pending.Completion.TrySetResult(false);
            }
        }
    }

    public void Close(string reason)
    {
        int previous = Interlocked.Exchange(ref _closed, 1);
        if (previous != 0)
        {
            if (previous == 2)
            {
                // Let the receive loop's queued close acknowledgement reach
                // the peer before disposal cancels the send loop.
                _cts.CancelAfter(TimeSpan.FromMilliseconds(200));
            }
            else
            {
                _cts.Cancel();
            }
            return;
        }
        _cts.Cancel();
        try
        {
            if (_socket.State == WebSocketState.Open)
            {
                using CancellationTokenSource closeTimeout =
                    new(TimeSpan.FromSeconds(2));
                _socket.CloseOutputAsync(
                    WebSocketCloseStatus.NormalClosure,
                    reason,
                    closeTimeout.Token).GetAwaiter().GetResult();
            }
        }
        catch
        {
            _socket.Abort();
        }
    }

    private async Task ReceiveLoopAsync(CancellationToken cancellationToken)
    {
        Exception? failure = null;
        try
        {
            while (!cancellationToken.IsCancellationRequested)
            {
                (WebSocketMessageType type, byte[] payload) =
                    await ReceiveMessageAsync(
                        _socket,
                        MaxDataMessageBytes,
                        cancellationToken);
                if (type == WebSocketMessageType.Close)
                {
                    QueueCloseReply();
                    break;
                }
                if (type == WebSocketMessageType.Binary)
                {
                    MessageReceived?.Invoke(ParseFrame(payload));
                }
                else if (type == WebSocketMessageType.Text)
                {
                    RelayInboundMessage? eventMessage = ParseEvent(payload);
                    if (eventMessage.HasValue)
                    {
                        MessageReceived?.Invoke(eventMessage.Value);
                    }
                }
            }
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception error)
        {
            failure = error;
        }
        finally
        {
            // Queue the terminal notification even for locally requested
            // closes. Transports that initiate the close already clear their
            // connected flag and ignore the duplicate; protocol paths such as
            // client_expired rely on Update to notify game state.
            if (Interlocked.Exchange(ref _closed, 2) != 2)
            {
                Closed?.Invoke(failure);
            }
        }
    }

    private void QueueCloseReply()
    {
        if (_socket.State != WebSocketState.CloseReceived)
        {
            return;
        }
        TaskCompletionSource<bool> completion = new(
            TaskCreationOptions.RunContinuationsAsynchronously);
        if (!_sendQueue.Writer.TryWrite(new RelayOutboundMessage(
                Array.Empty<byte>(),
                WebSocketMessageType.Close,
                completion)))
        {
            _socket.Abort();
        }
    }

    private static RelayInboundMessage? ParseEvent(byte[] payload)
    {
        using JsonDocument document = JsonDocument.Parse(payload);
        JsonElement root = document.RootElement;
        string eventName = RelayApi.ReadString(root, "event");
        if (eventName == "data_ready")
        {
            return new RelayInboundMessage(
                RelayInboundKind.Ready,
                1,
                NetTransferMode.Reliable,
                0,
                Array.Empty<byte>(),
                string.Empty);
        }
        if (eventName is "peer_connected" or "peer_disconnected" &&
            ulong.TryParse(RelayApi.ReadString(root, "netId"), out ulong netId))
        {
            return new RelayInboundMessage(
                eventName == "peer_connected"
                    ? RelayInboundKind.PeerConnected
                    : RelayInboundKind.PeerDisconnected,
                netId,
                NetTransferMode.Reliable,
                0,
                Array.Empty<byte>(),
                RelayApi.ReadString(root, "name"));
        }
        return null;
    }

    private static RelayInboundMessage ParseFrame(byte[] payload)
    {
        if (payload.Length < 13)
        {
            return new RelayInboundMessage(
                RelayInboundKind.Data,
                1,
                NetTransferMode.Reliable,
                0,
                Array.Empty<byte>(),
                string.Empty);
        }
        ulong senderId = BinaryPrimitives.ReadUInt64BigEndian(payload);
        NetTransferMode mode = (NetTransferMode)payload[8];
        int channel = BinaryPrimitives.ReadInt32BigEndian(payload.AsSpan(9, 4));
        return new RelayInboundMessage(
            RelayInboundKind.Data,
            senderId,
            mode,
            channel,
            payload[13..],
            string.Empty);
    }

    internal static byte[] EncodeFrame(
        byte[] bytes,
        int length,
        NetTransferMode mode,
        int channel,
        ulong targetNetId = 0)
    {
        byte[] frame = new byte[13 + length];
        BinaryPrimitives.WriteUInt64BigEndian(frame, targetNetId);
        frame[8] = (byte)mode;
        BinaryPrimitives.WriteInt32BigEndian(frame.AsSpan(9, 4), channel);
        Buffer.BlockCopy(bytes, 0, frame, 13, length);
        return frame;
    }

    internal static byte[] EncodeClientFrame(
        byte[] bytes,
        int length,
        NetTransferMode mode,
        int channel)
    {
        byte[] frame = new byte[5 + length];
        frame[0] = (byte)mode;
        BinaryPrimitives.WriteInt32BigEndian(frame.AsSpan(1, 4), channel);
        Buffer.BlockCopy(bytes, 0, frame, 5, length);
        return frame;
    }

    internal static byte[] EncodeTargetFrame(
        ulong targetNetId,
        byte[] bytes,
        int length,
        NetTransferMode mode,
        int channel)
    {
        return EncodeFrame(bytes, length, mode, channel, targetNetId);
    }

    private static async Task<(WebSocketMessageType Type, byte[] Payload)>
        ReceiveMessageAsync(
            WebSocket socket,
            int maxBytes,
            CancellationToken cancellationToken)
    {
        byte[] buffer = new byte[16 * 1024];
        using MemoryStream message = new();
        while (true)
        {
            ValueWebSocketReceiveResult result = await socket.ReceiveAsync(
                buffer.AsMemory(),
                cancellationToken);
            if (result.MessageType == WebSocketMessageType.Close)
            {
                return (WebSocketMessageType.Close, Array.Empty<byte>());
            }
            message.Write(buffer, 0, result.Count);
            if (message.Length > maxBytes)
            {
                throw new InvalidDataException(
                    $"WebSocket message exceeded {maxBytes} bytes.");
            }
            if (!result.EndOfMessage)
            {
                continue;
            }
            return (
                result.MessageType,
                message.GetBuffer().AsSpan(0, (int)message.Length).ToArray());
        }
    }

    public async ValueTask DisposeAsync()
    {
        Close("disposed");
        if (_receiveTask != null)
        {
            await RelayRuntimeHelpers.BestEffortAsync(_receiveTask);
        }
        if (_sendTask != null)
        {
            await RelayRuntimeHelpers.BestEffortAsync(_sendTask);
        }
        _socket.Dispose();
        _cts.Dispose();
    }

    private readonly record struct RelayOutboundMessage(
        byte[] Bytes,
        WebSocketMessageType Type,
        TaskCompletionSource<bool> Completion);
}

internal enum RelayInboundKind
{
    Data,
    Ready,
    PeerConnected,
    PeerDisconnected,
    Closed
}

internal readonly record struct RelayInboundMessage(
    RelayInboundKind Kind,
    ulong SenderId,
    NetTransferMode Mode,
    int Channel,
    byte[] Payload,
    string Detail);

internal static class RelayRuntimeHelpers
{
    public static async Task BestEffortAsync(Task? task)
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
                NErrorPopup? popup = NErrorPopup.Create(
                    title,
                    message,
                    showReportBugButton: false);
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
                NErrorPopup? popup = NErrorPopup.Create(
                    new NetErrorInfo(NetError.NoInternet, selfInitiated: false));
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
