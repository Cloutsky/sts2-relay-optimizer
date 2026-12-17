using System.Net.WebSockets;
using System.Text;
using System.Text.Json.Nodes;
using System.Threading.Channels;

namespace Sts2RelayServer;

internal sealed partial class WebRelayServer
{
    private const int MaxQueuedMessages = 4096;

    private sealed class ControlSession : IAsyncDisposable
    {
        private readonly SemaphoreSlim _sendLock = new(1, 1);
        public required string Token { get; init; }
        public required string Role { get; init; }
        public required string RoomId { get; init; }
        public uint ClientId { get; init; }
        public WebSocket? Socket { get; set; }

        public Task SendAsync(JsonNode node, CancellationToken cancellationToken) =>
            SendAsync(Encoding.UTF8.GetBytes(node.ToJsonString(JsonOptions)), cancellationToken);

        public async Task SendAsync(byte[] bytes, CancellationToken cancellationToken)
        {
            await _sendLock.WaitAsync(cancellationToken);
            WebSocket? socket = Socket;
            try
            {
                if (socket == null || socket.State != WebSocketState.Open)
                {
                    return;
                }
                using CancellationTokenSource sendTimeout =
                    CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                sendTimeout.CancelAfter(TimeSpan.FromSeconds(10));
                await socket.SendAsync(
                    bytes.AsMemory(),
                    WebSocketMessageType.Text,
                    endOfMessage: true,
                    sendTimeout.Token);
            }
            catch
            {
                socket?.Abort();
                throw;
            }
            finally
            {
                _sendLock.Release();
            }
        }

        public ValueTask DisposeAsync() => CloseSocketAsync();

        public async ValueTask CloseSocketAsync(WebSocket? expected = null)
        {
            await _sendLock.WaitAsync();
            try
            {
                WebSocket? socket = Socket;
                if (socket == null || (expected != null && !ReferenceEquals(expected, socket)))
                {
                    return;
                }
                try
                {
                    if (socket.State is WebSocketState.Open or WebSocketState.CloseReceived)
                    {
                        using CancellationTokenSource closeTimeout =
                            new(TimeSpan.FromSeconds(2));
                        await socket.CloseOutputAsync(
                            WebSocketCloseStatus.NormalClosure,
                            socket.State == WebSocketState.CloseReceived
                                ? "remote_closed"
                                : "server_closed",
                            closeTimeout.Token);
                    }
                }
                catch
                {
                }
                socket.Dispose();
                Socket = null;
            }
            finally
            {
                _sendLock.Release();
            }
        }
    }

    private sealed class DataSession : IAsyncDisposable
    {
        // Allow a maximum-size forwarded frame plus headroom for small messages.
        private const int MaxPendingSendBytes = MaxDataMessageBytes + sizeof(ulong) + 1024 * 1024;
        private readonly object _lifetime = new();
        private readonly Channel<OutboundMessage> _sendQueue =
            Channel.CreateBounded<OutboundMessage>(new BoundedChannelOptions(
                MaxQueuedMessages)
            {
                SingleReader = true,
                SingleWriter = false,
                AllowSynchronousContinuations = false,
                FullMode = BoundedChannelFullMode.Wait
            });
        private readonly CancellationTokenSource _cts = new();
        private Task? _sendTask;
        private Task? _disposeTask;
        private long _pendingSendBytes;
        public required string Token { get; init; }
        public required string Role { get; init; }
        public required string RoomId { get; init; }
        public required uint ClientId { get; init; }
        public required ulong NetId { get; init; }
        public Guid ConnectionId { get; } = Guid.NewGuid();
        public required WebSocket Socket { get; init; }

        public void Start()
        {
            CancellationToken cancellationToken = _cts.Token;
            _sendTask = Task.Run(() => SendLoopAsync(cancellationToken));
        }

        public Task<bool> SendJsonAsync(
            JsonNode node,
            CancellationToken cancellationToken)
        {
            byte[] bytes = Encoding.UTF8.GetBytes(node.ToJsonString(JsonOptions));
            return EnqueueSend(
                bytes,
                WebSocketMessageType.Text,
                cancellationToken);
        }

        public Task<bool> SendBinaryAsync(
            byte[] bytes,
            CancellationToken cancellationToken)
        {
            return EnqueueSend(
                bytes,
                WebSocketMessageType.Binary,
                cancellationToken);
        }

        private async Task<bool> EnqueueSend(
            byte[] bytes,
            WebSocketMessageType type,
            CancellationToken cancellationToken)
        {
            if (Socket.State != WebSocketState.Open)
            {
                return false;
            }
            if (Interlocked.Add(ref _pendingSendBytes, bytes.Length) > MaxPendingSendBytes)
            {
                Interlocked.Add(ref _pendingSendBytes, -bytes.Length);
                Log($"数据发送积压超过字节上限：角色 {Role}，房间 {ShortRoomId(RoomId)}，玩家 {NetId}。");
                Abort();
                return false;
            }
            TaskCompletionSource<bool> completion = new(
                TaskCreationOptions.RunContinuationsAsynchronously);
            if (!_sendQueue.Writer.TryWrite(new OutboundMessage(
                    bytes,
                    type,
                    completion)))
            {
                Interlocked.Add(ref _pendingSendBytes, -bytes.Length);
                Abort();
                return false;
            }
            try
            {
                return await completion.Task.WaitAsync(
                    TimeSpan.FromSeconds(10),
                    cancellationToken);
            }
            catch (OperationCanceledException)
                when (cancellationToken.IsCancellationRequested)
            {
                return false;
            }
            catch
            {
                Abort();
                return false;
            }
        }

        private void Abort()
        {
            lock (_lifetime)
            {
                if (_disposeTask == null)
                {
                    Socket.Abort();
                }
            }
        }

        private async Task SendLoopAsync(CancellationToken cancellationToken)
        {
            try
            {
                await foreach (OutboundMessage message in
                               _sendQueue.Reader.ReadAllAsync(cancellationToken))
                {
                    try
                    {
                        if (Socket.State != WebSocketState.Open)
                        {
                            message.Completion.TrySetResult(false);
                            break;
                        }
                        await Socket.SendAsync(
                            message.Bytes.AsMemory(),
                            message.Type,
                            endOfMessage: true,
                            cancellationToken);
                        message.Completion.TrySetResult(true);
                    }
                    catch
                    {
                        message.Completion.TrySetResult(false);
                        Abort();
                        break;
                    }
                    finally
                    {
                        Interlocked.Add(ref _pendingSendBytes, -message.Bytes.Length);
                    }
                }
            }
            catch (OperationCanceledException)
            {
            }
            finally
            {
                _sendQueue.Writer.TryComplete();
                while (_sendQueue.Reader.TryRead(out OutboundMessage pending))
                {
                    Interlocked.Add(ref _pendingSendBytes, -pending.Bytes.Length);
                    pending.Completion.TrySetResult(false);
                }
                Log($"数据发送任务已结束：角色 {Role}，房间 {ShortRoomId(RoomId)}，玩家 {NetId}。");
            }
        }

        public ValueTask DisposeAsync()
        {
            lock (_lifetime)
            {
                return new ValueTask(_disposeTask ??= DisposeCoreAsync());
            }
        }

        private async Task DisposeCoreAsync()
        {
            _sendQueue.Writer.TryComplete();
            _cts.Cancel();
            await BestEffortAsync(_sendTask);
            try
            {
                if (Socket.State is WebSocketState.Open or WebSocketState.CloseReceived)
                {
                    using CancellationTokenSource closeTimeout =
                        new(TimeSpan.FromSeconds(2));
                    await Socket.CloseOutputAsync(
                        WebSocketCloseStatus.NormalClosure,
                        Socket.State == WebSocketState.CloseReceived
                            ? "remote_closed"
                            : "server_closed",
                        closeTimeout.Token);
                }
            }
            catch
            {
            }
            finally
            {
                Socket.Dispose();
                _cts.Dispose();
            }
        }

        private readonly record struct OutboundMessage(
            byte[] Bytes,
            WebSocketMessageType Type,
            TaskCompletionSource<bool> Completion);
    }
}
