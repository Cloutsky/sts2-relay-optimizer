using System.Text.Json.Nodes;
using MegaCrit.Sts2.Core.Entities.Multiplayer;
using MegaCrit.Sts2.Core.Multiplayer;
using MegaCrit.Sts2.Core.Multiplayer.Connection;
using MegaCrit.Sts2.Core.Multiplayer.Game;
using MegaCrit.Sts2.Core.Multiplayer.Transport;

namespace Sts2RelayOptimizer;

internal sealed class WebSocketNetClient : NetClient
{
    private readonly RelayClientRuntime _runtime;
    private readonly ulong _netId;
    private readonly RelayInboundQueue _inbound = new();
    private readonly TaskCompletionSource<bool> _dataReady =
        new(TaskCreationOptions.RunContinuationsAsynchronously);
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
    internal RelayClientRuntime Runtime => _runtime;
    internal bool LargeRoom { get; set; }
    internal bool IncompatibleLargeRoom { get; set; }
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
        if (!await _dataReady.Task.WaitAsync(TimeSpan.FromSeconds(10), cancellationToken))
        {
            throw new IOException("游戏数据通道在就绪前关闭。");
        }
        cancellationToken.ThrowIfCancellationRequested();
        _connected = true;
        RelayLog.Info("WebSocket 游戏数据通道已连接，开始大厅握手。");
        _handler.OnConnectedToHost();
    }

    private void OnMessage(RelayInboundMessage message)
    {
        if (message.Kind == RelayInboundKind.Ready)
        {
            _dataReady.TrySetResult(true);
            return;
        }
        _inbound.Enqueue(message);
    }

    private void OnClosed(Exception? error)
    {
        _dataReady.TrySetResult(false);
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
                        // A host refusal also closes the data socket. Release the unfinished
                        // join instead of leaving a ghost seat until the relay timeout.
                        _ = IncompatibleLargeRoom
                            ? _runtime.AbortJoinAsync(_runtime.IsRejoining || _runtime.HasReturnRun)
                            : _runtime.DisposeAsync().AsTask();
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
        bool leaveRoom = ShouldLeaveRoom(reason) &&
            !(reason == NetError.Quit && _runtime.HasReturnRun) &&
            !(reason == NetError.CancelledJoin && _runtime.IsRejoining);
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
    private readonly RelayInboundQueue _inbound = new();
    private readonly Dictionary<ulong, string?> _peers = new();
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
    public override IEnumerable<ulong> ConnectedPeerIds => _peers.Keys;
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
                    // A replacement socket can arrive without a disconnect event.
                    RelayRejoinCoordinator.ResetHostPeerRecovery(message.SenderId);
                    bool newPeer = !_peers.ContainsKey(message.SenderId);
                    _peers[message.SenderId] = message.ConnectionId;
                    if (newPeer)
                    {
                        RelayLog.Info($"WebSocket 客机已连接：{message.SenderId}。");
                        _handler.OnPeerConnected(message.SenderId);
                    }
                    break;
                case RelayInboundKind.PeerDisconnected:
                    if (_peers.Remove(message.SenderId))
                    {
                        RelayLog.Info($"WebSocket 客机已断开：{message.SenderId}。");
                        if (RelayRejoinPolicy.Enabled &&
                            !(_handler is NetHostGameService service && RelayQuickSl.IsLeaving(service)))
                        {
                            RelayRejoinCoordinator.MarkClientOfflineAndTryAdvance(
                                message.SenderId);
                        }
                        _handler.OnPeerDisconnected(
                            message.SenderId,
                            new NetErrorInfo(NetError.Timeout, selfInitiated: false));
                    }
                    RelayRejoinCoordinator.ResetHostPeerRecovery(message.SenderId);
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
        foreach (ulong peerId in _peers.Keys)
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
        if (!_peers.Remove(peerId, out string? connectionId))
        {
            return;
        }
        _handler.OnPeerDisconnected(
            peerId,
            new NetErrorInfo(reason, selfInitiated: true));
        JsonObject request = new()
        {
            ["event"] = "disconnect_peer",
            ["netId"] = peerId.ToString(),
            ["reason"] = debugReason ?? string.Empty
        };
        if (!string.IsNullOrEmpty(connectionId))
        {
            request["connectionId"] = connectionId;
        }
        _ = _data.TrySendJsonAsync(request);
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
