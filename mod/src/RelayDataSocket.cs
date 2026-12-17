using System.Buffers.Binary;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading.Channels;
using MegaCrit.Sts2.Core.Multiplayer.Transport;

namespace Sts2RelayOptimizer;

internal sealed class RelayDataSocket : IAsyncDisposable
{
    private const int ClientHeaderBytes = 5;
    private const int AddressedHeaderBytes = 13;
    internal const int MaxDataMessageBytes = 64 * 1024 * 1024;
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
                RelayInboundMessage? incoming = type switch
                {
                    WebSocketMessageType.Binary => ParseFrame(payload),
                    WebSocketMessageType.Text => ParseEvent(payload),
                    _ => null
                };
                if (incoming is { } message)
                {
                    MessageReceived?.Invoke(message);
                }
            }
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception error)
        {
            failure = error;
            _sendQueue.Writer.TryComplete();
            _socket.Abort();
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
                RelayApi.ReadString(root, "name"))
            {
                ConnectionId = RelayApi.ReadString(root, "connectionId")
            };
        }
        return null;
    }

    private static RelayInboundMessage? ParseFrame(byte[] payload)
    {
        if (payload.Length < AddressedHeaderBytes)
        {
            return null;
        }
        ulong senderId = BinaryPrimitives.ReadUInt64BigEndian(payload);
        NetTransferMode mode = (NetTransferMode)payload[8];
        int channel = BinaryPrimitives.ReadInt32BigEndian(payload.AsSpan(9, 4));
        return new RelayInboundMessage(
            RelayInboundKind.Data,
            senderId,
            mode,
            channel,
            payload[AddressedHeaderBytes..],
            string.Empty);
    }

    internal static byte[] EncodeTargetFrame(
        ulong targetNetId,
        byte[] bytes,
        int length,
        NetTransferMode mode,
        int channel)
    {
        byte[] frame = new byte[AddressedHeaderBytes + length];
        BinaryPrimitives.WriteUInt64BigEndian(frame, targetNetId);
        frame[8] = (byte)mode;
        BinaryPrimitives.WriteInt32BigEndian(frame.AsSpan(9, 4), channel);
        Buffer.BlockCopy(bytes, 0, frame, AddressedHeaderBytes, length);
        return frame;
    }

    internal static byte[] EncodeClientFrame(
        byte[] bytes,
        int length,
        NetTransferMode mode,
        int channel)
    {
        byte[] frame = new byte[ClientHeaderBytes + length];
        frame[0] = (byte)mode;
        BinaryPrimitives.WriteInt32BigEndian(frame.AsSpan(1, 4), channel);
        Buffer.BlockCopy(bytes, 0, frame, ClientHeaderBytes, length);
        return frame;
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
    string Detail)
{
    public string? ConnectionId { get; init; }
}

internal sealed class RelayInboundQueue
{
    private const int MaxMessages = 4096;
    private const int MaxBytes = RelayDataSocket.MaxDataMessageBytes + 1024 * 1024;
    private readonly Queue<RelayInboundMessage> _messages = new();
    private readonly object _gate = new();
    private int _pendingBytes;
    private bool _closed;

    public void Enqueue(RelayInboundMessage message)
    {
        lock (_gate)
        {
            if (_closed)
            {
                return;
            }
            int bytes = MessageBytes(message);
            if (message.Kind == RelayInboundKind.Closed)
            {
                // The receive loop reports overload through its normal close path.
                // Reserve room for that notification even when the queue is full.
                _closed = true;
            }
            else if (_messages.Count >= MaxMessages ||
                bytes > MaxBytes - _pendingBytes)
            {
                throw new IOException("游戏数据接收队列积压超过上限。");
            }
            _messages.Enqueue(message);
            _pendingBytes += bytes;
        }
    }

    public bool TryDequeue(out RelayInboundMessage message)
    {
        lock (_gate)
        {
            if (!_messages.TryDequeue(out message))
            {
                return false;
            }
            _pendingBytes -= MessageBytes(message);
            return true;
        }
    }

    private static int MessageBytes(RelayInboundMessage message) =>
        message.Payload.Length + (message.Detail.Length + (message.ConnectionId?.Length ?? 0)) * sizeof(char);
}
