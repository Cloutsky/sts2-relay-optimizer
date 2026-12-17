using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Sts2RelayOptimizer;

internal sealed class RelayControlConnection : IAsyncDisposable
{
    private const int MaxControlMessageBytes = 1024 * 1024;
    private readonly string _host;
    private readonly int _port;
    private readonly Func<JsonObject> _resumeRequest;
    private readonly CancellationTokenSource _cts = new();
    private readonly SemaphoreSlim _sendLock = new(1, 1);
    private ClientWebSocket? _socket;
    private Task? _receiveTask;
    private int _disposed;

    private RelayControlConnection(
        string host,
        int port,
        Func<JsonObject> resumeRequest)
    {
        _host = host;
        _port = port;
        _resumeRequest = resumeRequest;
    }

    public event Action<JsonElement>? EventReceived;
    public event Action<string>? ResumeRejected;

    public static async Task<RelayControlConnection> OpenAsync(
        string host,
        int port,
        string controlToken,
        Func<JsonObject> resumeRequest,
        CancellationToken cancellationToken)
    {
        RelayControlConnection connection = new(host, port, resumeRequest);
        try
        {
            await connection.OpenSocketAsync(controlToken, cancellationToken);
            return connection;
        }
        catch
        {
            await connection.DisposeAsync();
            throw;
        }
    }

    public void StartReceiving() =>
        _receiveTask = ReceiveLoopAsync(_cts.Token);

    public async Task SendAsync(
        JsonObject request,
        CancellationToken cancellationToken = default)
    {
        byte[] bytes = Encoding.UTF8.GetBytes(request.ToJsonString(RelayApi.JsonOptions));
        await _sendLock.WaitAsync(cancellationToken);
        ClientWebSocket? socket = _socket;
        try
        {
            if (socket == null)
            {
                throw new IOException("WebSocket 控制连接尚未建立。");
            }
            using CancellationTokenSource sendTimeout =
                CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _cts.Token);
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

    public async Task<bool> TrySendAsync(JsonObject request)
    {
        try
        {
            await SendAsync(request, _cts.Token);
            return true;
        }
        catch
        {
            return false;
        }
    }

    private async Task OpenSocketAsync(string controlToken, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(controlToken))
        {
            throw new InvalidDataException("服务器没有返回 WebSocket 控制令牌。");
        }

        ClientWebSocket socket = new();
        Uri httpUri = RelayApi.BuildUri(
            _host,
            _port,
            "/ws/control?token=" + Uri.EscapeDataString(controlToken));
        Uri wsUri = new UriBuilder(httpUri) { Scheme = "ws" }.Uri;
        try
        {
            await socket.ConnectAsync(wsUri, cancellationToken);
            await ReplaceSocketAsync(socket);
        }
        catch
        {
            socket.Dispose();
            throw;
        }
    }

    private async Task ReceiveLoopAsync(CancellationToken cancellationToken)
    {
        byte[] buffer = new byte[8192];
        using MemoryStream message = new();
        while (!cancellationToken.IsCancellationRequested)
        {
            try
            {
                ClientWebSocket socket = _socket ??
                    throw new IOException("控制连接已丢失。");
                ValueWebSocketReceiveResult result = await socket.ReceiveAsync(
                    buffer.AsMemory(),
                    cancellationToken);
                if (result.MessageType == WebSocketMessageType.Close)
                {
                    throw new IOException("WebSocket 控制连接已关闭。");
                }
                message.Write(buffer, 0, result.Count);
                if (message.Length > MaxControlMessageBytes)
                {
                    throw new InvalidDataException(
                        $"WebSocket control message exceeded {MaxControlMessageBytes} bytes.");
                }
                if (!result.EndOfMessage)
                {
                    continue;
                }
                byte[] payload = message.GetBuffer().AsSpan(0, (int)message.Length).ToArray();
                message.SetLength(0);
                using JsonDocument document = JsonDocument.Parse(payload);
                if (document.RootElement.TryGetProperty("event", out _))
                {
                    EventReceived?.Invoke(document.RootElement.Clone());
                }
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                break;
            }
            catch
            {
                message.SetLength(0);
                await ReplaceSocketAsync(null);
                if (!await ReconnectAsync(cancellationToken))
                {
                    break;
                }
            }
        }
    }

    private async Task<bool> ReconnectAsync(CancellationToken cancellationToken)
    {
        while (!cancellationToken.IsCancellationRequested)
        {
            try
            {
                await Task.Delay(1000, cancellationToken);
                JsonElement response = await RelayApi.PostControlAsync(
                    _host,
                    _port,
                    _resumeRequest(),
                    cancellationToken);
                RelayApi.EnsureOk(response);
                await OpenSocketAsync(RelayApi.ReadString(response, "controlToken"), cancellationToken);
                return true;
            }
            catch (OperationCanceledException)
            {
                return false;
            }
            catch (RelayServerRejectedException error)
            {
                ResumeRejected?.Invoke(error.Message);
                return false;
            }
            catch
            {
            }
        }
        return false;
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }
        _cts.Cancel();
        if (_receiveTask != null)
        {
            try
            {
                await _receiveTask;
            }
            catch
            {
            }
        }
        await ReplaceSocketAsync(null);
        _cts.Dispose();
    }

    private async Task ReplaceSocketAsync(ClientWebSocket? socket)
    {
        await _sendLock.WaitAsync();
        try
        {
            await DisposeSocketAsync(_socket);
            _socket = socket;
        }
        finally
        {
            _sendLock.Release();
        }
    }

    private static async ValueTask DisposeSocketAsync(ClientWebSocket? socket)
    {
        if (socket == null)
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
                        : "client_closed",
                    closeTimeout.Token);
            }
        }
        catch
        {
            socket.Abort();
        }
        socket.Dispose();
    }
}
