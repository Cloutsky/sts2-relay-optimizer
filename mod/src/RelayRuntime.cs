using System.Reflection;
using System.Text.Json;
using System.Text.Json.Nodes;
using Godot;
using HarmonyLib;
using MegaCrit.Sts2.Core.Entities.Multiplayer;
using MegaCrit.Sts2.Core.Multiplayer;
using MegaCrit.Sts2.Core.Multiplayer.Connection;
using MegaCrit.Sts2.Core.Multiplayer.Game;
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
    private static bool _relayShowsOverlay;
    public static void Set(bool paused)
    {
        lock (Sync)
        {
            _paused = paused;
        }
        ScheduleApply();
    }

    public static void Reset()
    {
        Set(false);
    }

    internal static void ScheduleApply()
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
            tree.Paused = true;
        }
        else if (_relayOwnsPause)
        {
            tree.Paused = _treeWasPaused;
            _treeWasPaused = false;
            _relayOwnsPause = false;
        }

        bool showOverlay = paused || RelayRejoinPause.IsActive;
        if (showOverlay)
        {
            game.TimeoutOverlay.ProcessMode = Node.ProcessModeEnum.Always;
            game.TimeoutOverlay.Visible = true;
        }
        else if (_relayShowsOverlay)
        {
            game.TimeoutOverlay.Visible = false;
        }
        _relayShowsOverlay = showOverlay;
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
    private readonly RelayLobbyEndpoint? _rematchOrigin;
    internal static readonly AsyncLocal<RelayLobbyEndpoint?> RematchOrigin = new();
    private readonly CancellationTokenSource _cts = new();
    private RelayControlConnection? _control;
    private RelayDataSocket? _data;
    private WebSocketNetHost? _transport;
    private string _roomId = string.Empty;
    private string _hostToken = string.Empty;
    private string _returnHostKey = string.Empty;
    private Task<bool>? _registerReturnRun;
    private readonly TaskCompletionSource _closeCompleted = new(TaskCreationOptions.RunContinuationsAsynchronously);
    internal Task CloseCompleted => _closeCompleted.Task;
    internal bool ReturnRegistered => _registerReturnRun is { IsCompletedSuccessfully: true, Result: true };
    private Task? _finishReturnRun;
    private Task? _stateTask;
    private int _disposed;
    private int _lobbyClosed;
    private RelayNameDirectory? _names;
    private readonly SemaphoreSlim _stateSignal = new(0, int.MaxValue);
    private static RelayHostRuntime? _active;
    private static readonly SemaphoreSlim LifecycleLock = new(1, 1);

    private RelayHostRuntime(
        string serverHost,
        int serverPort,
        string nickname,
        NetHostGameService netService,
        RelayLobbyEndpoint? rematchOrigin = null)
    {
        _serverHost = serverHost;
        _serverPort = serverPort;
        _nickname = nickname;
        _netService = netService;
        _rematchOrigin = rematchOrigin;
    }

    public static RelayHostRuntime? Active => _active;

    internal NetHostGameService NetService => _netService;
    internal RelayNameDirectory? Names => _names;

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

            RelayLobbyEndpoint? rematchOrigin = RematchOrigin.Value;
            RelayHostRuntime runtime = new(
                rematchOrigin?.Host ?? RelayConfig.ServerHost,
                rematchOrigin?.Port ?? RelayConfig.ServerPort,
                RelayConfig.EffectiveNickname,
                netService,
                rematchOrigin);
            try
            {
                await runtime.InitializeAsync(maxPlayers);
                _active = runtime;
                RelayReturnStore.ForgetGuest();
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
        long? saveStart = RelaySaveSlots.PendingStartTime;
        IReadOnlyList<RelaySavedSlot> savedSlots =
            await RelaySaveSlots.ConsumePendingResolvedAsync(_cts.Token);
        maxPlayers = RelayLargeRooms.ConfigureHost(_netService, maxPlayers, savedSlots.Count);
        JsonObject create = new()
        {
            ["action"] = "create_room",
            ["returnSupported"] = true,
            ["returnAvailability"] = true,
            ["protocol"] = RelayBuildInfo.ProtocolVersion,
            ["roomName"] = RelayText.Get("room.name", _nickname),
            ["nickname"] = _nickname,
            ["netId"] = "1",
            ["maxPlayers"] = Math.Clamp(maxPlayers, 2, RelayLargeRooms.Capacity),
            ["modVersion"] = RelayBuildInfo.ModVersion,
            ["featureVersion"] = RelayBuildInfo.FeatureVersion,
            ["reconnectEnabled"] = RelayConfig.ReconnectEnabled,
            ["hideModList"] = !RelayConfig.ShowModList,
            ["savedSlots"] = new JsonArray(savedSlots.Select(slot =>
                (JsonNode)new JsonObject
                {
                    ["netId"] = slot.NetId.ToString(),
                    ["name"] = slot.Name,
                    ["character"] = slot.Character,
                    ["isHost"] = slot.IsHost
                }).ToArray())
        };
        if (_rematchOrigin != null)
        {
            create["rematchFrom"] = _rematchOrigin.RoomId;
            create["rematchToken"] = _rematchOrigin.Token;
        }
        RelayHostReturn? previous = savedSlots.Count > 0
            ? RelayReturnStore.FindHost(_serverHost, _serverPort, saveStart)
            : null;
        if (previous != null)
        {
            create["returnRoomId"] = previous.RoomId;
            create["returnHostKey"] = previous.Key;
            create["returnStartTime"] = previous.StartTime.ToString();
        }
        JsonElement response;
        try
        {
            response = await RelayApi.PostControlAsync(_serverHost, _serverPort, create, _cts.Token);
            RelayApi.EnsureOk(response);
        }
        catch (RelayServerRejectedException error) when (previous != null && error.Code == "return_missing" && !RelayQuickSl.Returning)
        {
            create.Remove("returnRoomId");
            create.Remove("returnHostKey");
            create.Remove("returnStartTime");
            response = await RelayApi.PostControlAsync(_serverHost, _serverPort, create, _cts.Token);
        }
        RelayApi.EnsureOk(response);
        _roomId = RelayApi.ReadString(response, "roomId");
        _hostToken = RelayApi.ReadString(response, "hostToken");
        _returnHostKey = RelayApi.ReadString(response, "returnHostKey");
        string controlToken = RelayApi.ReadString(response, "controlToken");
        if (string.IsNullOrWhiteSpace(_roomId) ||
            string.IsNullOrWhiteSpace(_hostToken) ||
            string.IsNullOrWhiteSpace(controlToken))
        {
            throw new InvalidDataException("服务器返回的房间凭据无效。");
        }

        _control = await RelayControlConnection.OpenAsync(
            _serverHost,
            _serverPort,
            controlToken,
            () => new JsonObject
            {
                ["action"] = "resume_host",
                ["protocol"] = RelayBuildInfo.ProtocolVersion,
                ["roomId"] = _roomId,
                ["hostToken"] = _hostToken
            },
            _cts.Token);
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

        _names = RelayNameDirectory.BeginSession(1, _nickname);
        RelayRejoinPolicy.Set(RelayApi.ReadBool(response, "reconnectEnabled"));
        foreach (RelaySavedSlot slot in savedSlots.Where(slot => !slot.IsHost))
        {
            _names.Register(slot.NetId, slot.Name);
        }
        _control.EventReceived += HandleControlEvent;
        _control.ResumeRejected += HandleResumeRejected;
        _control.StartReceiving();
        _stateTask = Task.Run(() => StartedStateLoopAsync(_cts.Token));
    }

    internal void RegisterReturnRun(long startTime, IEnumerable<ulong> players)
    {
        if (_returnHostKey.Length == 0)
        {
            return;
        }
        RelayReturnStore.RememberHost(new RelayHostReturn(
            _serverHost, _serverPort, _roomId, startTime, _returnHostKey));
        _registerReturnRun = SendReturnHostActionAsync("register_return_run", new JsonObject
        {
            ["startTime"] = startTime.ToString(),
            ["players"] = new JsonArray(players.Select(id => (JsonNode?)JsonValue.Create(id.ToString())).ToArray())
        });
    }

    internal void ReturnLobbyReady() =>
        _ = SendReturnHostActionAsync("return_lobby_ready", new JsonObject());

    internal RelayLobbyEndpoint LobbyEndpoint =>
        new(_serverHost, _serverPort, _roomId, "hostToken", _hostToken, _control);

    internal void FinishReturnRun()
    {
        if (_returnHostKey.Length > 0 && _finishReturnRun == null)
        {
            RelayReturnStore.RememberFinished(new RelayFinishedReturn(
                _serverHost, _serverPort, _roomId, _hostToken));
            _finishReturnRun = FinishReturnRunAsync();
        }
    }

    private async Task FinishReturnRunAsync()
    {
        if (_registerReturnRun != null)
        {
            await _registerReturnRun;
        }
        await RelayReturnStore.FlushFinishedAsync();
    }

    private async Task<bool> SendReturnHostActionAsync(string action, JsonObject request)
    {
        if (_returnHostKey.Length == 0)
        {
            return false;
        }
        request["action"] = action;
        request["roomId"] = _roomId;
        request["hostToken"] = _hostToken;
        for (int attempt = 0; attempt < 3; attempt++)
        {
            try
            {
                using CancellationTokenSource timeout = new(TimeSpan.FromSeconds(2));
                JsonElement response = await RelayApi.PostControlAsync(
                    _serverHost, _serverPort, request, timeout.Token);
                RelayApi.EnsureOk(response);
                return true;
            }
            catch (RelayServerRejectedException error)
            {
                RelayLog.Warn($"更新返回房间状态失败 ({action}): {error.Code}");
                return false;
            }
            catch (Exception error)
            {
                RelayLog.Warn($"更新返回房间状态失败 ({action}): {error.GetType().Name}");
            }
        }
        return false;
    }

    private void HandleControlEvent(JsonElement element)
    {
        string eventName = RelayApi.ReadString(element, "event");
        if (eventName == "return_probe")
        {
            Callable.From(ReportReturnAvailability).CallDeferred();
            return;
        }
        if (eventName == "roster")
        {
            _names?.ApplyRoster(RelayApi.ParseRoster(element));
        }
        else if (eventName == "network_state" && _names is { IsCurrent: true })
        {
            RelayNetworkPause.Set(
                RelayApi.ReadBool(element, "paused"));
        }
        else if (eventName == "room_closed" && _names is { IsCurrent: true })
        {
            RelayNetworkPause.Reset();
        }
        else if (eventName == "reconnect_state" && _names is { IsCurrent: true })
        {
            RelayRejoinPolicy.ApplyState(element);
        }
    }

    private void ReportReturnAvailability()
    {
        RunManager run = RunManager.Instance;
        if (!ReferenceEquals(_active, this) || !ReferenceEquals(run.NetService, _netService) ||
            !run.IsInProgress || Volatile.Read(ref _disposed) != 0)
        {
            return;
        }
        RelayRecoverySupport support = RelayRecoverySupportEvaluator.Evaluate();
        _ = SendReturnHostActionAsync("return_availability", new JsonObject
        {
            ["availability"] = support.Supported ? "ready" : support.Code
        });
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
            if (lastStarted != started)
            {
                try
                {
                    JsonElement response = await RelayApi.PostControlAsync(
                        _serverHost,
                        _serverPort,
                        new JsonObject
                        {
                            ["action"] = "set_started",
                            ["hostToken"] = _hostToken,
                            ["started"] = started
                        },
                        cancellationToken);
                    RelayApi.EnsureOk(response);
                    lastStarted = started;
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    break;
                }
                catch (Exception error)
                {
                    RelayLog.Warn($"同步房间开局状态失败：{error.Message}");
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
        try
        {
            await DisposeHostAsync();
        }
        finally
        {
            _closeCompleted.TrySetResult();
        }
    }

    private async Task DisposeHostAsync()
    {
        if (_finishReturnRun != null)
        {
            await _finishReturnRun;
        }
        else if (_registerReturnRun != null)
        {
            await _registerReturnRun;
        }
        if (!string.IsNullOrWhiteSpace(_hostToken))
        {
            try
            {
                using CancellationTokenSource timeout = new(TimeSpan.FromSeconds(3));
                await RelayApi.PostControlAsync(
                    _serverHost,
                    _serverPort,
                    new JsonObject
                    {
                        ["action"] = "close_room",
                        ["hostToken"] = _hostToken
                    },
                    timeout.Token);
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
        if (_names?.EndSession() == true)
        {
            RelayNetworkPause.Reset();
            RelayRejoinPolicy.Reset();
        }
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
    private readonly RelayGuestReturn? _returnRun;
    private readonly RelayLobbyEndpoint? _rematchOrigin;
    private readonly TaskCompletionSource<RelayLobbyEndpoint> _endpointReady =
        new(TaskCreationOptions.RunContinuationsAsynchronously);

    public RelayClientInitializer(
        RelayRoomInfo room,
        ulong netId,
        string nickname,
        string? rejoinToken,
        RelayGuestReturn? returnRun = null,
        RelayLobbyEndpoint? rematchOrigin = null)
    {
        _room = room;
        _netId = netId;
        _nickname = nickname;
        _rejoinToken = rejoinToken;
        _returnRun = returnRun;
        _rematchOrigin = rematchOrigin;
    }

    public PlatformType Platform => PlatformType.None;

    public bool IsRejoin => !string.IsNullOrWhiteSpace(_rejoinToken);

    // Observers can use the assigned seat independently. Never run their code on the handshake stack.
    internal Task<RelayLobbyEndpoint> EndpointReady => _endpointReady.Task;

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
                _returnRun,
                _rematchOrigin,
                cancelToken);
            _endpointReady.TrySetResult(runtime.LobbyEndpoint with { Control = null });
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
                await runtime.AbortJoinAsync(IsRejoin);
            }
            return new NetErrorInfo(NetError.CancelledJoin, selfInitiated: true);
        }
        catch (RelayServerRejectedException error)
        {
            if (runtime != null)
            {
                await runtime.AbortJoinAsync(IsRejoin);
            }
            if (!string.IsNullOrWhiteSpace(_rejoinToken) &&
                error.Code is "room_closed" or "rejoin_denied")
            {
                RelayRejoinStore.Forget(
                    _returnRun?.Host ?? RelayConfig.ServerHost,
                    _returnRun?.Port ?? RelayConfig.ServerPort,
                    _room.RoomId,
                    _rejoinToken);
            }
            RelayLog.Warn($"服务器拒绝恢复房间：{error.Message}");
            return new NetErrorInfo(NetError.TryAgainLater, selfInitiated: false);
        }
        catch (Exception error)
        {
            if (runtime != null)
            {
                await runtime.AbortJoinAsync(IsRejoin);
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
    private string _rejoinToken = string.Empty;
    private string _returnKey = string.Empty;
    private string _hostName = string.Empty;
    private ulong _netId;
    private RelayNameDirectory? _names;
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
    internal RelayNameDirectory? Names => _names;
    internal RelayLobbyEndpoint LobbyEndpoint =>
        new(_serverHost, _serverPort, _roomId, "clientToken", _clientToken, _control);
    internal bool HasReturnRun { get; private set; }
    internal bool IsRejoining { get; private set; }
    internal void EndReturnRun()
    {
        HasReturnRun = false;
        RelayReturnStore.ForgetGuest(_roomId);
        RelayRejoinStore.Forget(_serverHost, _serverPort, _roomId, _rejoinToken);
    }
    internal void RememberRun()
    {
        if (_returnKey.Length > 0)
        {
            HasReturnRun = true;
            RelayReturnStore.RememberGuest(new RelayGuestReturn(
                _serverHost, _serverPort, _roomId, _netId, _hostName, _returnKey));
        }
    }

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
        RelayRejoinStore.Forget(_serverHost, _serverPort, _roomId, _rejoinToken);
    }

    internal async Task AbortJoinAsync(bool isRejoin)
    {
        if (!isRejoin && !string.IsNullOrWhiteSpace(_clientToken))
        {
            try
            {
                using CancellationTokenSource timeout = new(TimeSpan.FromSeconds(3));
                await RelayApi.PostControlAsync(
                    _serverHost,
                    _serverPort,
                    new JsonObject
                    {
                        ["action"] = "leave_room",
                        ["clientToken"] = _clientToken
                    },
                    timeout.Token);
            }
            catch (Exception error)
            {
                RelayLog.Warn($"清理未完成的客机加入失败：{error.Message}");
            }
            if (!string.IsNullOrWhiteSpace(_rejoinToken))
            {
                RelayRejoinStore.Forget(_serverHost, _serverPort, _roomId, _rejoinToken);
            }
        }
        await DisposeAsync();
    }

    public static async Task<RelayClientRuntime> StartAsync(
        RelayRoomInfo room,
        ulong netId,
        string nickname,
        string? rejoinToken,
        RelayGuestReturn? returnRun,
        RelayLobbyEndpoint? rematchOrigin,
        CancellationToken cancellationToken)
    {
        RelayClientRuntime runtime = new(
            rematchOrigin?.Host ?? returnRun?.Host ?? RelayConfig.ServerHost,
            rematchOrigin?.Port ?? returnRun?.Port ?? RelayConfig.ServerPort,
            room.RoomId);
        try
        {
            await runtime.InitializeAsync(
                room,
                netId,
                nickname,
                rejoinToken,
                returnRun?.Key,
                rematchOrigin?.Token,
                cancellationToken);
            return runtime;
        }
        catch
        {
            await runtime.AbortJoinAsync(!string.IsNullOrWhiteSpace(rejoinToken));
            throw;
        }
    }

    private async Task InitializeAsync(
        RelayRoomInfo room,
        ulong netId,
        string nickname,
        string? rejoinToken,
        string? returnKey,
        string? rematchToken,
        CancellationToken cancellationToken)
    {
        _netId = netId;
        IsRejoining = !string.IsNullOrEmpty(rejoinToken);
        _hostName = room.HostName;
        JsonObject join = new()
        {
            ["action"] = "join_room",
            ["protocol"] = RelayBuildInfo.ProtocolVersion,
            ["roomId"] = room.RoomId,
            ["nickname"] = nickname,
            ["netId"] = netId.ToString(),
            ["modVersion"] = RelayBuildInfo.ModVersion,
            ["featureVersion"] = RelayBuildInfo.FeatureVersion,
            ["reconnectEnabled"] = RelayConfig.ReconnectEnabled,
            ["hideModList"] = !RelayConfig.ShowModList,
            ["rejoinToken"] = rejoinToken ?? string.Empty,
            ["joinRequestId"] = Guid.NewGuid().ToString("N")
        };
        if (returnKey != null)
        {
            join["returnKey"] = returnKey;
        }
        if (rematchToken != null)
        {
            join["rematchToken"] = rematchToken;
        }
        JsonElement response;
        try
        {
            response = await RelayApi.PostControlAsync(
                _serverHost, _serverPort, join, cancellationToken);
        }
        catch (Exception error) when (!cancellationToken.IsCancellationRequested &&
            error is not RelayServerRejectedException &&
            error is HttpRequestException or IOException or OperationCanceledException)
        {
            response = await RelayApi.PostControlAsync(
                _serverHost, _serverPort, join, cancellationToken);
        }
        RelayApi.EnsureOk(response);
        _clientToken = RelayApi.ReadString(response, "clientToken");
        _rejoinToken = RelayApi.ReadString(response, "rejoinToken");
        _returnKey = RelayApi.ReadString(response, "returnKey");
        string controlToken = RelayApi.ReadString(response, "controlToken");
        RelayRejoinStore.Remember(
            _serverHost,
            _serverPort,
            _roomId,
            room.RoomName,
            netId,
            _rejoinToken);
        if (string.IsNullOrWhiteSpace(_clientToken))
        {
            throw new InvalidDataException("服务器返回的玩家凭据无效。");
        }
        _control = await RelayControlConnection.OpenAsync(
            _serverHost,
            _serverPort,
            controlToken,
            () => new JsonObject
            {
                ["action"] = "resume_client",
                ["protocol"] = RelayBuildInfo.ProtocolVersion,
                ["clientToken"] = _clientToken
            },
            cancellationToken);
        cancellationToken.ThrowIfCancellationRequested();
        _names = RelayNameDirectory.BeginSession(netId, nickname);
        RelayRejoinPolicy.Set(RelayApi.ReadBool(response, "reconnectEnabled"));
        _names.ApplyRoster(RelayApi.ParseRoster(response));
        _control.EventReceived += HandleControlEvent;
        _control.ResumeRejected += HandleResumeRejected;
        _data = new RelayDataSocket(
            _serverHost,
            _serverPort,
            "/ws/data",
            controlToken);
        _control.StartReceiving();
    }

    private void HandleControlEvent(JsonElement element)
    {
        string eventName = RelayApi.ReadString(element, "event");
        if (eventName == "roster")
        {
            _names?.ApplyRoster(RelayApi.ParseRoster(element));
        }
        else if (eventName == "network_state" && _names is { IsCurrent: true })
        {
            RelayNetworkPause.Set(
                RelayApi.ReadBool(element, "paused"));
        }
        else if (eventName == "room_closed")
        {
            RelayRejoinStore.Forget(_serverHost, _serverPort, _roomId, _rejoinToken);
            if (_names is { IsCurrent: true })
            {
                RelayNetworkPause.Reset();
            }
        }
        else if (eventName == "client_expired" &&
                 ulong.TryParse(
                     RelayApi.ReadString(element, "netId"),
                     out ulong expiredNetId) &&
                 expiredNetId == _netId)
        {
            RelayRejoinStore.Forget(_serverHost, _serverPort, _roomId, _rejoinToken);
            _data?.Close("client_expired");
        }
        else if (eventName == "reconnect_state" && _names is { IsCurrent: true })
        {
            RelayRejoinPolicy.ApplyState(element);
        }
    }

    private void HandleResumeRejected(string message)
    {
        RelayLog.Warn($"玩家控制会话无法恢复：{message}");
        RelayRejoinStore.Forget(_serverHost, _serverPort, _roomId, _rejoinToken);
        if (_names is { IsCurrent: true })
        {
            RelayNetworkPause.Reset();
        }
        _data?.Close("control_resume_rejected");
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
        if (_names?.EndSession() == true)
        {
            RelayNetworkPause.Reset();
            RelayRejoinPolicy.Reset();
        }
        _cts.Dispose();
    }
}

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
