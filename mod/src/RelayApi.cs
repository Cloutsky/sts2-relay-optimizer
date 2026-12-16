using System.Net.Http.Json;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Sts2RelayOptimizer;

internal sealed record RelayPlayerInfo(ulong NetId, string Name);

internal sealed record RelaySavedSlot(
    ulong NetId,
    string Name,
    string Character,
    bool IsHost);

internal sealed record RelayRoomInfo(
    string RoomId,
    string RoomName,
    string HostName,
    int PlayerCount,
    int MaxPlayers,
    bool Joinable,
    bool Started,
    bool Rejoinable,
    bool ReconnectEnabled,
    int ReservedPlayers,
    IReadOnlyList<RelayPlayerInfo> Players,
    IReadOnlyList<RelaySavedSlot> SavedSlots);

internal sealed record RelayConnectionTestResult(
    bool ControlReachable,
    bool DataReachable,
    int RoomCount,
    string Message);

internal sealed class RelayServerRejectedException : IOException
{
    public RelayServerRejectedException(string message, string? code = null)
        : base(message)
    {
        Code = code ?? string.Empty;
    }

    public string Code { get; }
}

internal static class RelayRoomCatalog
{
    private static readonly object Sync = new();
    private static readonly Dictionary<string, RelayRoomInfo> RoomsById = new(StringComparer.Ordinal);
    private static readonly Dictionary<ulong, RelayRoomInfo> RoomsByDisplayId = new();
    private static readonly Dictionary<ulong, string> DisplayNames = new();

    public static IReadOnlyList<RelayRoomInfo> Replace(IEnumerable<RelayRoomInfo> rooms)
    {
        List<RelayRoomInfo> result = new();
        lock (Sync)
        {
            RoomsById.Clear();
            RoomsByDisplayId.Clear();
            foreach (RelayRoomInfo room in rooms)
            {
                bool canRejoin =
                    room.ReconnectEnabled &&
                    room.Rejoinable;
                if ((!room.Joinable && !canRejoin) ||
                    (room.Joinable && room.Players.Count >= room.MaxPlayers))
                {
                    continue;
                }

                result.Add(room);
                RoomsById[room.RoomId] = room;
                ulong displayId = MakeDisplayId(room.RoomId);
                RoomsByDisplayId[displayId] = room;
                string mode = room.Started && canRejoin
                    ? RelayText.Get("room.mode.reconnect")
                    : room.SavedSlots.Count > 0
                        ? RelayText.Get("room.mode.saved")
                        : string.Empty;
                DisplayNames[displayId] =
                    $"{(mode.Length > 0 ? mode + " · " : string.Empty)}{room.HostName} · {room.RoomName} · {room.PlayerCount}/{room.MaxPlayers}";
                ApplyRosterUnsafe(room.Players);
            }
        }
        return result;
    }

    public static bool TryGetRoom(ulong displayId, out RelayRoomInfo room)
    {
        lock (Sync)
        {
            return RoomsByDisplayId.TryGetValue(displayId, out room!);
        }
    }

    public static bool TryGetDisplayId(string roomId, out ulong displayId)
    {
        lock (Sync)
        {
            foreach ((ulong candidate, RelayRoomInfo room) in RoomsByDisplayId)
            {
                if (string.Equals(room.RoomId, roomId, StringComparison.Ordinal))
                {
                    displayId = candidate;
                    return true;
                }
            }
        }
        displayId = 0;
        return false;
    }

    public static bool TryGetDisplayName(ulong playerId, out string name)
    {
        lock (Sync)
        {
            return DisplayNames.TryGetValue(playerId, out name!);
        }
    }

    public static void ApplyRoster(IEnumerable<RelayPlayerInfo> players)
    {
        lock (Sync)
        {
            ApplyRosterUnsafe(players);
        }
    }

    public static void Clear()
    {
        lock (Sync)
        {
            RoomsById.Clear();
            RoomsByDisplayId.Clear();
            DisplayNames.Clear();
        }
    }

    private static void ApplyRosterUnsafe(IEnumerable<RelayPlayerInfo> players)
    {
        foreach (RelayPlayerInfo player in players)
        {
            RelayNameDirectory.Register(player.NetId, player.Name);
        }
    }

    private static ulong MakeDisplayId(string roomId)
    {
        ulong hash = 14695981039346656037UL;
        foreach (char character in roomId)
        {
            hash ^= character;
            hash *= 1099511628211UL;
        }
        hash |= 0x8000_0000_0000_0000UL;
        return hash <= 1 ? 0x8000_0000_0000_0002UL : hash;
    }
}

internal static class RelayApi
{
    private const int MaxControlResponseBytes = 8 * 1024 * 1024;
    internal static readonly JsonSerializerOptions JsonOptions = new()
    {
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    };
    private static readonly HttpClient Http = new()
    {
        Timeout = TimeSpan.FromSeconds(10)
    };

    public static async Task<IReadOnlyList<RelayRoomInfo>> ListRoomsAsync(
        string host,
        int port,
        CancellationToken cancellationToken)
    {
        IReadOnlyList<RelayRejoinClaim> claims = RelayRejoinStore.GetClaims(host, port);
        JsonArray claimNodes = new(
            claims.Select(claim => (JsonNode)new JsonObject
            {
                ["roomId"] = claim.RoomId,
                ["netId"] = claim.NetId.ToString(),
                ["rejoinToken"] = claim.RejoinToken
            }).ToArray());
        JsonElement root = await PostControlAsync(
            host,
            port,
            new JsonObject
            {
                ["action"] = "list_rooms",
                ["protocol"] = RelayBuildInfo.ProtocolVersion,
                ["rejoinClaims"] = claimNodes
            },
            cancellationToken);
        EnsureOk(root);
        if (!root.TryGetProperty("rooms", out JsonElement roomsElement) ||
            roomsElement.ValueKind != JsonValueKind.Array)
        {
            return Array.Empty<RelayRoomInfo>();
        }

        List<RelayRoomInfo> rooms = new();
        foreach (JsonElement item in roomsElement.EnumerateArray())
        {
            rooms.Add(ParseRoom(item));
        }
        return rooms;
    }

    public static async Task<RelayConnectionTestResult> TestServerAsync(
        string host,
        int port,
        CancellationToken cancellationToken)
    {
        try
        {
            IReadOnlyList<RelayRoomInfo> rooms = await ListRoomsAsync(
                host,
                port,
                cancellationToken);
            return new RelayConnectionTestResult(
                true,
                true,
                rooms.Count,
                RelayText.Get("api.connected", rooms.Count));
        }
        catch (Exception error)
        {
            return new RelayConnectionTestResult(
                false,
                false,
                0,
                RelayText.Get(
                    "api.control_failed",
                    DescribeConnectionError(error, host, port)));
        }
    }

    public static RelayRoomInfo ParseRoom(JsonElement item)
    {
        List<RelayPlayerInfo> players = new();
        if (item.TryGetProperty("players", out JsonElement playersElement) &&
            playersElement.ValueKind == JsonValueKind.Array)
        {
            foreach (JsonElement player in playersElement.EnumerateArray())
            {
                string netIdText = ReadString(player, "netId");
                if (ulong.TryParse(netIdText, out ulong netId))
                {
                    players.Add(new RelayPlayerInfo(netId, ReadString(player, "name")));
                }
            }
        }

        List<RelaySavedSlot> savedSlots = new();
        if (item.TryGetProperty("savedSlots", out JsonElement slotsElement) &&
            slotsElement.ValueKind == JsonValueKind.Array)
        {
            foreach (JsonElement slot in slotsElement.EnumerateArray())
            {
                if (ulong.TryParse(ReadString(slot, "netId"), out ulong netId))
                {
                    savedSlots.Add(new RelaySavedSlot(
                        netId,
                        ReadString(slot, "name"),
                        ReadString(slot, "character"),
                        ReadBool(slot, "isHost")));
                }
            }
        }

        return new RelayRoomInfo(
            ReadString(item, "roomId"),
            ReadString(item, "roomName"),
            ReadString(item, "hostName"),
            ReadInt(item, "playerCount", 1),
            ReadInt(item, "maxPlayers", 4),
            ReadBool(item, "joinable"),
            ReadBool(item, "started"),
            ReadBool(item, "rejoinable"),
            ReadBool(item, "reconnectEnabled"),
            ReadInt(item, "reservedPlayers", 0),
            players,
            savedSlots);
    }

    public static string DescribeConnectionError(Exception error, string host, int port)
    {
        Exception current = error;
        while (current is AggregateException aggregate && aggregate.InnerExceptions.Count == 1)
        {
            current = aggregate.InnerExceptions[0];
        }
        if (current is OperationCanceledException or TimeoutException)
        {
            return RelayText.Get("api.timeout", host, port);
        }
        if (current is HttpRequestException request)
        {
            return RelayText.Get(
                "api.http_failed",
                host,
                port,
                RelayText.SafeMessage(request.Message));
        }
        if (current is IOException)
        {
            return RelayText.SafeMessage(current.Message);
        }
        return $"{current.GetType().Name}: {RelayText.SafeMessage(current.Message)}";
    }

    public static async Task<JsonElement> PostControlAsync(
        string host,
        int port,
        JsonObject request,
        CancellationToken cancellationToken)
    {
        Uri uri = BuildUri(host, port, "/api/control");
        using HttpResponseMessage response = await Http.PostAsJsonAsync(
            uri,
            request,
            JsonOptions,
            cancellationToken);
        string body = await ReadBodyLimitedAsync(
            response.Content,
            MaxControlResponseBytes,
            cancellationToken);
        if (string.IsNullOrWhiteSpace(body))
        {
            throw new IOException(RelayText.Get(
                "api.empty_response",
                (int)response.StatusCode));
        }
        using JsonDocument document = JsonDocument.Parse(body);
        JsonElement root = document.RootElement.Clone();
        if (!response.IsSuccessStatusCode)
        {
            EnsureOk(root);
        }
        return root;
    }

    private static async Task<string> ReadBodyLimitedAsync(
        HttpContent content,
        int maxBytes,
        CancellationToken cancellationToken)
    {
        await using Stream stream =
            await content.ReadAsStreamAsync(cancellationToken);
        using MemoryStream buffer = new();
        byte[] chunk = new byte[16 * 1024];
        while (true)
        {
            int read = await stream.ReadAsync(chunk, cancellationToken);
            if (read == 0)
            {
                break;
            }
            buffer.Write(chunk, 0, read);
            if (buffer.Length > maxBytes)
            {
                throw new InvalidDataException(
                    $"Relay control response exceeded {maxBytes} bytes.");
            }
        }
        return Encoding.UTF8.GetString(
            buffer.GetBuffer(),
            0,
            (int)buffer.Length);
    }

    internal static Uri BuildUri(string host, int port, string pathAndQuery)
    {
        string authority = host.Contains(':') &&
                           !host.StartsWith("[", StringComparison.Ordinal)
            ? $"[{host}]"
            : host;
        return new Uri($"http://{authority}:{port}{pathAndQuery}");
    }

    public static void EnsureOk(JsonElement root)
    {
        if (root.ValueKind == JsonValueKind.Object &&
            root.TryGetProperty("ok", out JsonElement ok) &&
            ok.ValueKind == JsonValueKind.True)
        {
            return;
        }
        string message = root.ValueKind == JsonValueKind.Object &&
                         root.TryGetProperty("error", out JsonElement error) &&
                         error.ValueKind == JsonValueKind.String
            ? error.GetString() ?? RelayText.Get("api.rejected")
            : RelayText.Get("api.rejected");
        string code = root.ValueKind == JsonValueKind.Object &&
                      root.TryGetProperty("errorCode", out JsonElement codeValue) &&
                      codeValue.ValueKind == JsonValueKind.String
            ? codeValue.GetString() ?? string.Empty
            : string.Empty;
        throw new RelayServerRejectedException(
            RelayText.ServerError(code, message),
            code);
    }

    public static string ReadString(JsonElement value, string property) =>
        value.TryGetProperty(property, out JsonElement item) &&
        item.ValueKind == JsonValueKind.String
            ? item.GetString() ?? string.Empty
            : string.Empty;

    public static int ReadInt(JsonElement value, string property, int fallback) =>
        value.TryGetProperty(property, out JsonElement item) &&
        item.ValueKind == JsonValueKind.Number &&
        item.TryGetInt32(out int parsed)
            ? parsed
            : fallback;

    public static bool ReadBool(JsonElement value, string property) =>
        value.TryGetProperty(property, out JsonElement item) &&
        item.ValueKind == JsonValueKind.True;
}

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

    public static async Task<(RelayControlConnection Connection, JsonElement Response)> EstablishAsync(
        string host,
        int port,
        JsonObject initialRequest,
        Func<JsonObject> resumeRequest,
        CancellationToken cancellationToken)
    {
        RelayControlConnection connection = new(host, port, resumeRequest);
        JsonElement response = await connection.ConnectAsync(initialRequest, cancellationToken);
        connection._receiveTask = connection.ReceiveLoopAsync(connection._cts.Token);
        return (connection, response);
    }

    public async Task SendAsync(
        JsonObject request,
        CancellationToken cancellationToken = default)
    {
        byte[] bytes = Encoding.UTF8.GetBytes(request.ToJsonString(RelayApi.JsonOptions));
        await _sendLock.WaitAsync(cancellationToken);
        try
        {
            ClientWebSocket socket = _socket ??
                throw new IOException("WebSocket 控制连接尚未建立。");
            await socket.SendAsync(
                bytes.AsMemory(),
                WebSocketMessageType.Text,
                endOfMessage: true,
                cancellationToken)
                .AsTask()
                .WaitAsync(TimeSpan.FromSeconds(10), cancellationToken);
        }
        catch
        {
            _socket?.Abort();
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

    private async Task<JsonElement> ConnectAsync(
        JsonObject request,
        CancellationToken cancellationToken)
    {
        JsonElement response = await RelayApi.PostControlAsync(
            _host,
            _port,
            request,
            cancellationToken);
        RelayApi.EnsureOk(response);
        string controlToken = RelayApi.ReadString(response, "controlToken");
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
        await socket.ConnectAsync(wsUri, cancellationToken);
        await DisposeSocketAsync(_socket);
        _socket = socket;
        return response;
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
                    try
                    {
                        if (socket.State == WebSocketState.CloseReceived)
                        {
                            using CancellationTokenSource closeTimeout =
                                new(TimeSpan.FromSeconds(2));
                            await socket.CloseOutputAsync(
                                WebSocketCloseStatus.NormalClosure,
                                "remote_closed",
                                closeTimeout.Token);
                        }
                    }
                    catch
                    {
                    }
                    break;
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
            catch (OperationCanceledException)
            {
                break;
            }
            catch
            {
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
                JsonElement response = await ConnectAsync(
                    _resumeRequest(),
                    cancellationToken);
                _ = response;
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
        await DisposeSocketAsync(_socket);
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
        _sendLock.Dispose();
        _cts.Dispose();
    }

    private static async ValueTask DisposeSocketAsync(ClientWebSocket? socket)
    {
        if (socket == null)
        {
            return;
        }
        try
        {
            if (socket.State == WebSocketState.Open)
            {
                using CancellationTokenSource closeTimeout =
                    new(TimeSpan.FromSeconds(2));
                await socket.CloseOutputAsync(
                    WebSocketCloseStatus.NormalClosure,
                    "client_closed",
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
