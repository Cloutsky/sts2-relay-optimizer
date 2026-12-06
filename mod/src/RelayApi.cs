using System.Net.Sockets;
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
    int ReservedPlayers,
    IReadOnlyList<RelayPlayerInfo> Players,
    IReadOnlyList<RelaySavedSlot> SavedSlots);

internal sealed record RelayConnectionTestResult(
    bool TcpReachable,
    bool UdpReachable,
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
                if ((!room.Joinable && !room.Rejoinable) ||
                    (room.Joinable && room.Players.Count >= room.MaxPlayers))
                {
                    continue;
                }

                result.Add(room);
                RoomsById[room.RoomId] = room;
                ulong displayId = MakeDisplayId(room.RoomId);
                RoomsByDisplayId[displayId] = room;
                string mode = room.Rejoinable
                    ? "重连"
                    : room.SavedSlots.Count > 0
                        ? "存档"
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
        if (hash <= 1)
        {
            hash = 0x8000_0000_0000_0002UL;
        }
        return hash;
    }
}

internal static class RelayApi
{
    internal static readonly JsonSerializerOptions JsonOptions = new()
    {
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    };

    public static async Task<IReadOnlyList<RelayRoomInfo>> ListRoomsAsync(
        string host,
        int port,
        CancellationToken cancellationToken)
    {
        using CancellationTokenSource timeout =
            CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(6));
        using TcpClient tcp = await ConnectTcpAsync(host, port, timeout.Token);
        using StreamReader reader = NewReader(tcp);
        IReadOnlyList<RelayRejoinClaim> claims = RelayRejoinStore.GetClaims(host, port);
        JsonArray claimNodes = new(
            claims.Select(claim => (JsonNode)new JsonObject
            {
                ["roomId"] = claim.RoomId,
                ["netId"] = claim.NetId.ToString(),
                ["rejoinToken"] = claim.RejoinToken
            }).ToArray());
        await SendRequestAsync(
            tcp,
            new JsonObject
            {
                ["action"] = "list_rooms",
                ["protocol"] = 2,
                ["rejoinClaims"] = claimNodes
            },
            timeout.Token);
        string? line = await reader.ReadLineAsync(timeout.Token);
        if (line == null)
        {
            throw new IOException("服务器没有返回房间列表。");
        }
        using JsonDocument document = JsonDocument.Parse(line);
        EnsureOk(document.RootElement);
        if (!document.RootElement.TryGetProperty("rooms", out JsonElement roomsElement) ||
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
        bool udpReachable = false;
        int roomCount = 0;
        try
        {
            IReadOnlyList<RelayRoomInfo> rooms = await ListRoomsAsync(
                host,
                port,
                cancellationToken);
            roomCount = rooms.Count;
        }
        catch (Exception error)
        {
            return new RelayConnectionTestResult(
                false,
                false,
                0,
                $"TCP 房间目录连接失败：{DescribeConnectionError(error, host, port)}");
        }

        try
        {
            using CancellationTokenSource timeout =
                CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeout.CancelAfter(TimeSpan.FromSeconds(4));
            using UdpClient udp = new(AddressFamily.InterNetwork);
            udp.Connect(host, port);
            byte[] nonce = new byte[8];
            System.Security.Cryptography.RandomNumberGenerator.Fill(nonce);
            byte[] probe = RelayWire.Probe(RelayPacketType.ClientProbe, nonce);
            await udp.SendAsync(probe.AsMemory(), timeout.Token);
            UdpReceiveResult result = await udp.ReceiveAsync(timeout.Token);
            udpReachable = RelayWire.TryParse(result.Buffer, out RelayPacket packet) &&
                packet.Type == RelayPacketType.ServerProbe &&
                packet.Payload.SequenceEqual(nonce);
        }
        catch (Exception error)
        {
            return new RelayConnectionTestResult(
                true,
                false,
                roomCount,
                $"TCP 正常，但 UDP 转发端口不可达：{DescribeConnectionError(error, host, port)}");
        }

        return udpReachable
            ? new RelayConnectionTestResult(
                true,
                true,
                roomCount,
                $"连接成功：TCP/UDP 均可达，当前有 {roomCount} 个可加入房间。")
            : new RelayConnectionTestResult(
                true,
                false,
                roomCount,
                "TCP 正常，但 UDP 探针返回无效；请确认 TCP 与 UDP 使用同一端口且未被代理拦截。");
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
            return $"{host}:{port} 连接超时。检查公网 IP、端口和安全组。";
        }
        if (current is SocketException socket)
        {
            return socket.SocketErrorCode switch
            {
                SocketError.ConnectionRefused =>
                    $"{host}:{port} 拒绝连接。服务器程序未运行、监听端口不同，或 TCP 端口被防火墙拦截。",
                SocketError.HostNotFound or SocketError.NoData =>
                    $"无法解析服务器地址 {host}。请核对 IP/域名。",
                SocketError.NetworkUnreachable or SocketError.HostUnreachable =>
                    $"{host}:{port} 网络不可达。请检查服务器公网路由和云安全组。",
                SocketError.TimedOut =>
                    $"{host}:{port} 连接超时。检查 UDP/TCP 端口和安全组。",
                _ => $"{host}:{port} 连接失败：{socket.SocketErrorCode}（{socket.Message}）"
            };
        }
        if (current is IOException)
        {
            return current.Message;
        }
        return $"{current.GetType().Name}: {current.Message}";
    }

    public static async Task<TcpClient> ConnectTcpAsync(
        string host,
        int port,
        CancellationToken cancellationToken)
    {
        TcpClient tcp = new()
        {
            NoDelay = true
        };
        try
        {
            await tcp.ConnectAsync(host, port, cancellationToken);
            return tcp;
        }
        catch
        {
            tcp.Dispose();
            throw;
        }
    }

    public static StreamReader NewReader(TcpClient tcp) =>
        new(
            tcp.GetStream(),
            new UTF8Encoding(false),
            detectEncodingFromByteOrderMarks: false,
            leaveOpen: true);

    public static StreamWriter NewWriter(TcpClient tcp) =>
        new(
            tcp.GetStream(),
            new UTF8Encoding(false),
            leaveOpen: true)
        {
            AutoFlush = true,
            NewLine = "\n"
        };

    public static async Task SendRequestAsync(
        TcpClient tcp,
        JsonObject request,
        CancellationToken cancellationToken)
    {
        StreamWriter writer = NewWriter(tcp);
        await writer.WriteLineAsync(
            request.ToJsonString(JsonOptions).AsMemory(),
            cancellationToken);
    }

    public static void EnsureOk(JsonElement root)
    {
        if (!root.TryGetProperty("ok", out JsonElement ok) ||
            ok.ValueKind != JsonValueKind.True)
        {
            string message = root.TryGetProperty("error", out JsonElement error) &&
                             error.ValueKind == JsonValueKind.String
                ? error.GetString() ?? "服务器拒绝请求"
                : "服务器拒绝请求";
            string code = root.TryGetProperty("errorCode", out JsonElement codeValue) &&
                          codeValue.ValueKind == JsonValueKind.String
                ? codeValue.GetString() ?? string.Empty
                : string.Empty;
            throw new RelayServerRejectedException(message, code);
        }
    }

    public static string ReadString(JsonElement value, string property)
    {
        return value.TryGetProperty(property, out JsonElement item) &&
               item.ValueKind == JsonValueKind.String
            ? item.GetString() ?? string.Empty
            : string.Empty;
    }

    public static int ReadInt(JsonElement value, string property, int fallback)
    {
        return value.TryGetProperty(property, out JsonElement item) &&
               item.ValueKind == JsonValueKind.Number &&
               item.TryGetInt32(out int number)
            ? number
            : fallback;
    }

    public static bool ReadBool(JsonElement value, string property)
    {
        return value.TryGetProperty(property, out JsonElement item) &&
               item.ValueKind == JsonValueKind.True;
    }
}

internal sealed class RelayControlConnection : IAsyncDisposable
{
    private readonly string _host;
    private readonly int _port;
    private readonly Func<JsonObject> _resumeRequest;
    private readonly CancellationTokenSource _cts = new();
    private readonly SemaphoreSlim _sendLock = new(1, 1);
    private TcpClient? _tcp;
    private StreamReader? _reader;
    private StreamWriter? _writer;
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
        try
        {
            JsonElement response = await connection.ConnectAndHandshakeAsync(
                initialRequest,
                cancellationToken);
            connection._receiveTask = Task.Run(
                () => connection.ReceiveLoopAsync(connection._cts.Token));
            return (connection, response);
        }
        catch
        {
            await connection.DisposeAsync();
            throw;
        }
    }

    public async Task SendAsync(JsonObject request, CancellationToken cancellationToken = default)
    {
        await _sendLock.WaitAsync(cancellationToken);
        try
        {
            StreamWriter writer = _writer ?? throw new IOException("控制连接尚未建立。");
            await writer.WriteLineAsync(
                request.ToJsonString(RelayApi.JsonOptions).AsMemory(),
                cancellationToken);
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

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }
        _cts.Cancel();
        _tcp?.Dispose();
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
        _reader?.Dispose();
        _writer?.Dispose();
        _sendLock.Dispose();
        _cts.Dispose();
    }

    private async Task<JsonElement> ConnectAndHandshakeAsync(
        JsonObject request,
        CancellationToken cancellationToken)
    {
        TcpClient tcp = await RelayApi.ConnectTcpAsync(_host, _port, cancellationToken);
        StreamReader reader = RelayApi.NewReader(tcp);
        StreamWriter writer = RelayApi.NewWriter(tcp);
        try
        {
            await writer.WriteLineAsync(
                request.ToJsonString(RelayApi.JsonOptions).AsMemory(),
                cancellationToken);
            string? line = await reader.ReadLineAsync(cancellationToken);
            if (line == null)
            {
                throw new IOException("服务器关闭了连接。");
            }
            using JsonDocument document = JsonDocument.Parse(line);
            RelayApi.EnsureOk(document.RootElement);
            if (document.RootElement.TryGetProperty("event", out _))
            {
                throw new IOException("服务器没有返回连接确认。");
            }
            _tcp = tcp;
            _reader = reader;
            _writer = writer;
            return document.RootElement.Clone();
        }
        catch
        {
            reader.Dispose();
            writer.Dispose();
            tcp.Dispose();
            throw;
        }
    }

    private async Task ReceiveLoopAsync(CancellationToken cancellationToken)
    {
        while (!cancellationToken.IsCancellationRequested)
        {
            try
            {
                StreamReader reader = _reader ?? throw new IOException("控制连接已丢失。");
                string? line = await reader.ReadLineAsync(cancellationToken);
                if (line == null)
                {
                    throw new IOException("控制连接已断开。");
                }
                using JsonDocument document = JsonDocument.Parse(line);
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
                _tcp?.Dispose();
                _reader?.Dispose();
                _writer?.Dispose();
                _tcp = null;
                _reader = null;
                _writer = null;

                JsonElement response = await ConnectAndHandshakeAsync(
                    _resumeRequest(),
                    cancellationToken);
                _ = response;
                RelayLog.Info($"控制连接已恢复：{_host}:{_port}");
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
}

