using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Net.WebSockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Server.Kestrel.Core;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Sts2RelayServer;

internal sealed class WebRelayServer
{
    private const int ProtocolVersion = 4;
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    };

    private sealed class Room
    {
        public required string RoomId { get; init; }
        public required string HostToken { get; init; }
        public required string RoomName { get; init; }
        public required string HostName { get; init; }
        public required int MaxPlayers { get; init; }
        public required string ModVersion { get; init; }
        public required List<SavedSlot> SavedSlots { get; init; }
        public ControlSession? HostControl { get; set; }
        public DataSession? HostData { get; set; }
        public bool Started { get; set; }
        public uint NextClientId { get; set; } = 1;
        public List<ClientState> Clients { get; } = new();
    }

    private sealed record SavedSlot(ulong NetId, string Name, string Character, bool IsHost);

    private sealed class ClientState
    {
        public required uint ClientId { get; init; }
        public required ulong NetId { get; init; }
        public required string Name { get; init; }
        public required string ClientToken { get; init; }
        public required string RejoinToken { get; init; }
        public DateTime LastSeen { get; set; } = DateTime.UtcNow;
        public ControlSession? Control { get; set; }
        public DataSession? Data { get; set; }
    }

    private sealed class ControlSession : IAsyncDisposable
    {
        private readonly SemaphoreSlim _sendLock = new(1, 1);
        public required string Token { get; init; }
        public required string Role { get; init; }
        public required string RoomId { get; init; }
        public uint ClientId { get; init; }
        public WebSocket? Socket { get; set; }

        public async Task SendAsync(JsonNode node, CancellationToken cancellationToken)
        {
            WebSocket? socket = Socket;
            if (socket == null || socket.State != WebSocketState.Open)
            {
                return;
            }
            byte[] bytes = Encoding.UTF8.GetBytes(node.ToJsonString(JsonOptions));
            await _sendLock.WaitAsync(cancellationToken);
            try
            {
                await socket.SendAsync(
                    bytes.AsMemory(),
                    WebSocketMessageType.Text,
                    endOfMessage: true,
                    cancellationToken);
            }
            finally
            {
                _sendLock.Release();
            }
        }

        public async ValueTask DisposeAsync()
        {
            _sendLock.Dispose();
            if (Socket != null)
            {
                try
                {
                    if (Socket.State == WebSocketState.Open)
                    {
                        await Socket.CloseAsync(
                            WebSocketCloseStatus.NormalClosure,
                            "server_closed",
                            CancellationToken.None);
                    }
                }
                catch
                {
                }
                Socket.Dispose();
            }
        }
    }

    private sealed class DataSession : IAsyncDisposable
    {
        private readonly SemaphoreSlim _sendLock = new(1, 1);
        public required string Token { get; init; }
        public required string Role { get; init; }
        public required string RoomId { get; init; }
        public required uint ClientId { get; init; }
        public required ulong NetId { get; init; }
        public WebSocket? Socket { get; set; }

        public async Task SendJsonAsync(JsonNode node, CancellationToken cancellationToken)
        {
            byte[] bytes = Encoding.UTF8.GetBytes(node.ToJsonString(JsonOptions));
            await SendAsync(bytes, WebSocketMessageType.Text, cancellationToken);
        }

        public async Task SendBinaryAsync(byte[] bytes, CancellationToken cancellationToken)
        {
            await SendAsync(bytes, WebSocketMessageType.Binary, cancellationToken);
        }

        private async Task SendAsync(
            byte[] bytes,
            WebSocketMessageType type,
            CancellationToken cancellationToken)
        {
            WebSocket? socket = Socket;
            if (socket == null || socket.State != WebSocketState.Open)
            {
                return;
            }
            await _sendLock.WaitAsync(cancellationToken);
            try
            {
                await socket.SendAsync(
                    bytes.AsMemory(),
                    type,
                    endOfMessage: true,
                    cancellationToken);
            }
            finally
            {
                _sendLock.Release();
            }
        }

        public async ValueTask DisposeAsync()
        {
            _sendLock.Dispose();
            WebSocket? socket = Socket;
            Socket = null;
            if (socket == null)
            {
                return;
            }
            try
            {
                if (socket.State == WebSocketState.Open)
                {
                    await socket.CloseAsync(
                        WebSocketCloseStatus.NormalClosure,
                        "server_closed",
                        CancellationToken.None);
                }
            }
            catch
            {
            }
            socket.Dispose();
        }
    }

    private readonly ServerConfigData _config;
    private readonly System.Net.IPAddress _bindAddress;
    private readonly object _gate = new();
    private readonly Dictionary<string, Room> _roomsById = new(StringComparer.Ordinal);
    private readonly Dictionary<string, ControlSession> _controls = new(StringComparer.Ordinal);
    private readonly Dictionary<string, DataSession> _dataSessions = new(StringComparer.Ordinal);
    private readonly CancellationTokenSource _cts = new();
    private WebApplication? _app;
    private Task? _stateLoop;

    public WebRelayServer(ServerConfigData config)
    {
        _config = config;
        _bindAddress = System.Net.IPAddress.TryParse(config.BindAddress, out System.Net.IPAddress? parsed)
            ? parsed
            : System.Net.IPAddress.Any;
    }

    public async Task RunAsync(CancellationToken externalCancellation)
    {
        using CancellationTokenRegistration registration =
            externalCancellation.Register(() => _cts.Cancel());
        WebApplicationBuilder builder = WebApplication.CreateSlimBuilder();
        builder.Logging.ClearProviders();
        builder.WebHost.ConfigureKestrel(options =>
        {
            options.Listen(_bindAddress, _config.ListenPort);
        });
        _app = builder.Build();
        _app.UseWebSockets();
        _app.MapGet("/api/health", () => Results.Json(new
        {
            ok = true,
            protocol = ProtocolVersion,
            transport = "websocket",
            roomCount = SnapshotRoomCount()
        }));
        _app.MapPost("/api/control", (Delegate)HandleHttpControlAsync);
        _app.Map("/ws/control", HandleControlWebSocketAsync);
        _app.Map("/ws/data", HandleDataWebSocketAsync);
        await _app.StartAsync(_cts.Token);
        _stateLoop = Task.Run(() => StateLoopAsync(_cts.Token));

        Console.WriteLine($"联机服务器已启动：HTTP/WebSocket {_config.BindAddress}:{_config.ListenPort}");
        Console.WriteLine("游戏数据传输：WebSocket");
        Console.WriteLine($"断线宽限：{_config.GraceSeconds} 秒；重连席位：{_config.RejoinReservationSeconds} 秒");
        Console.WriteLine("按 Ctrl+C 停止。");
        try
        {
            await Task.Delay(Timeout.Infinite, _cts.Token);
        }
        catch (OperationCanceledException)
        {
        }
        finally
        {
            _cts.Cancel();
            if (_app != null)
            {
                await _app.StopAsync(CancellationToken.None);
                await _app.DisposeAsync();
            }
            await BestEffortAsync(_stateLoop);
            List<ControlSession> controls;
            List<DataSession> data;
            lock (_gate)
            {
                controls = _controls.Values.Distinct().ToList();
                data = _dataSessions.Values.Distinct().ToList();
            }
            foreach (DataSession session in data)
            {
                await session.DisposeAsync();
            }
            foreach (ControlSession session in controls)
            {
                await session.DisposeAsync();
            }
            Console.WriteLine("服务器已停止。");
        }
    }

    private int SnapshotRoomCount()
    {
        lock (_gate)
        {
            return _roomsById.Count;
        }
    }

    private async Task<IResult> HandleHttpControlAsync(HttpContext context)
    {
        JsonObject request;
        try
        {
            request = await JsonNode.ParseAsync(context.Request.Body) as JsonObject
                ?? throw new InvalidDataException("请求必须是 JSON 对象。");
        }
        catch (Exception error)
        {
            return Results.Json(Error("请求不是有效 JSON", "bad_request", error.Message));
        }

        try
        {
            JsonObject response = await HandleControlRequestAsync(request, _cts.Token);
            int status = response["ok"]?.GetValue<bool>() == true ? 200 : 400;
            return Results.Json(response, JsonOptions, statusCode: status);
        }
        catch (Exception error)
        {
            Console.WriteLine($"处理 HTTP 控制请求失败：{error}");
            return Results.Json(Error("服务器内部错误", "internal_error", error.Message));
        }
    }

    private async Task<JsonObject> HandleControlRequestAsync(
        JsonObject request,
        CancellationToken cancellationToken)
    {
        string action = ReadString(request, "action");
        return action switch
        {
            "list_rooms" => ListRooms(),
            "create_room" => await CreateRoomAsync(request, cancellationToken),
            "join_room" => JoinRoom(request),
            "resume_host" => ResumeHost(request),
            "resume_client" => ResumeClient(request),
            "leave_room" => LeaveRoom(request),
            "close_room" => CloseRoom(request),
            "set_started" => SetStarted(request),
            "ping" => new JsonObject
            {
                ["ok"] = true,
                ["action"] = "ping",
                ["protocol"] = ProtocolVersion,
                ["transport"] = "websocket"
            },
            _ => Error("未知操作", "unknown_action")
        };
    }

    private async Task HandleControlWebSocketAsync(HttpContext context)
    {
        if (!context.WebSockets.IsWebSocketRequest)
        {
            context.Response.StatusCode = StatusCodes.Status400BadRequest;
            return;
        }
        string token = context.Request.Query["token"].ToString();
        ControlSession? control;
        lock (_gate)
        {
            _controls.TryGetValue(token, out control);
        }
        if (control == null)
        {
            context.Response.StatusCode = StatusCodes.Status401Unauthorized;
            return;
        }

        using WebSocket socket = await context.WebSockets.AcceptWebSocketAsync();
        control.Socket = socket;
        await SendCurrentStateAsync(control, _cts.Token);
        while (!_cts.IsCancellationRequested && socket.State == WebSocketState.Open)
        {
            (WebSocketMessageType type, byte[] payload) =
                await ReceiveMessageAsync(socket, _cts.Token);
            if (type == WebSocketMessageType.Close)
            {
                break;
            }
            if (type != WebSocketMessageType.Text)
            {
                continue;
            }
            try
            {
                if (JsonNode.Parse(payload) is JsonObject request)
                {
                    JsonObject response = await HandleWebSocketControlAsync(
                        control,
                        request,
                        _cts.Token);
                    await control.SendAsync(response, _cts.Token);
                }
            }
            catch (Exception error)
            {
                await control.SendAsync(
                    Error("请求失败", "bad_request", error.Message),
                    _cts.Token);
            }
        }
        if (ReferenceEquals(control.Socket, socket))
        {
            control.Socket = null;
        }
    }

    private async Task<JsonObject> HandleWebSocketControlAsync(
        ControlSession control,
        JsonObject request,
        CancellationToken cancellationToken)
    {
        string action = ReadString(request, "action");
        if (action == "set_started")
        {
            SetStarted(request);
            await SendRosterAsync(control.RoomId, cancellationToken);
        }
        else if (action == "leave_room" || action == "close_room")
        {
            JsonObject response = action == "leave_room"
                ? LeaveRoom(request)
                : CloseRoom(request);
            return response;
        }
        return new JsonObject
        {
            ["ok"] = true,
            ["action"] = action
        };
    }

    private async Task HandleDataWebSocketAsync(HttpContext context)
    {
        if (!context.WebSockets.IsWebSocketRequest)
        {
            context.Response.StatusCode = StatusCodes.Status400BadRequest;
            return;
        }
        string token = context.Request.Query["token"].ToString();
        ControlSession? control;
        lock (_gate)
        {
            _controls.TryGetValue(token, out control);
        }
        if (control == null)
        {
            context.Response.StatusCode = StatusCodes.Status401Unauthorized;
            return;
        }

        Room? room;
        ClientState? client = null;
        lock (_gate)
        {
            _roomsById.TryGetValue(control.RoomId, out room);
            if (room != null && control.Role == "client")
            {
                client = room.Clients.FirstOrDefault(item =>
                    item.ClientId == control.ClientId);
            }
        }
        if (room == null || (control.Role == "client" && client == null))
        {
            context.Response.StatusCode = StatusCodes.Status404NotFound;
            return;
        }

        using WebSocket socket = await context.WebSockets.AcceptWebSocketAsync();
        DataSession session = new()
        {
            Token = token,
            Role = control.Role,
            RoomId = room.RoomId,
            ClientId = control.ClientId,
            NetId = client?.NetId ?? 1,
            Socket = socket
        };
        DataSession? replaced = null;
        lock (_gate)
        {
            _dataSessions.TryGetValue(token, out replaced);
            _dataSessions[token] = session;
            if (control.Role == "host")
            {
                replaced ??= room.HostData;
                room.HostData = session;
            }
            else if (client != null)
            {
                replaced ??= client.Data;
                client.Data = session;
                client.LastSeen = DateTime.UtcNow;
            }
        }
        if (replaced != null && !ReferenceEquals(replaced, session))
        {
            _ = replaced.DisposeAsync();
        }

        if (control.Role == "host")
        {
            await SendHostDataRosterAsync(room, session, _cts.Token);
        }
        else if (client != null)
        {
            await NotifyHostPeerAsync(
                room,
                "peer_connected",
                client.NetId,
                client.Name,
                _cts.Token);
            await session.SendJsonAsync(new JsonObject
            {
                ["event"] = "data_ready",
                ["hostNetId"] = "1"
            }, _cts.Token);
        }

        try
        {
            while (!_cts.IsCancellationRequested && socket.State == WebSocketState.Open)
            {
                (WebSocketMessageType type, byte[] payload) =
                    await ReceiveMessageAsync(socket, _cts.Token);
                if (type == WebSocketMessageType.Close)
                {
                    break;
                }
                if (type == WebSocketMessageType.Binary)
                {
                    await RouteDataAsync(session, payload, _cts.Token);
                    if (control.Role == "client" && client != null)
                    {
                        client.LastSeen = DateTime.UtcNow;
                    }
                }
                else if (type == WebSocketMessageType.Text &&
                         control.Role == "host")
                {
                    await HandleHostDataEventAsync(room, payload, _cts.Token);
                }
            }
        }
        finally
        {
            lock (_gate)
            {
                if (_dataSessions.TryGetValue(token, out DataSession? current) &&
                    ReferenceEquals(current, session))
                {
                    _dataSessions.Remove(token);
                }
                if (control.Role == "host" && ReferenceEquals(room.HostData, session))
                {
                    room.HostData = null;
                }
                if (client != null && ReferenceEquals(client.Data, session))
                {
                    client.Data = null;
                }
            }
            if (client != null)
            {
                await NotifyHostPeerAsync(
                    room,
                    "peer_disconnected",
                    client.NetId,
                    client.Name,
                    CancellationToken.None);
            }
        }
    }

    private async Task RouteDataAsync(
        DataSession sender,
        byte[] payload,
        CancellationToken cancellationToken)
    {
        Room? room;
        lock (_gate)
        {
            _roomsById.TryGetValue(sender.RoomId, out room);
        }
        if (room == null)
        {
            return;
        }

        if (sender.Role == "client")
        {
            DataSession? host = room.HostData;
            if (host == null)
            {
                return;
            }
            byte[] forwarded = new byte[8 + payload.Length];
            BinaryPrimitives.WriteUInt64BigEndian(forwarded, sender.NetId);
            Buffer.BlockCopy(payload, 0, forwarded, 8, payload.Length);
            await host.SendBinaryAsync(forwarded, cancellationToken);
            return;
        }

        if (payload.Length < 8)
        {
            return;
        }
        ulong targetNetId = BinaryPrimitives.ReadUInt64BigEndian(payload);
        ClientState? target;
        lock (_gate)
        {
            target = room.Clients.FirstOrDefault(client =>
                client.NetId == targetNetId && client.Data != null);
        }
        if (target?.Data == null)
        {
            return;
        }
        byte[] forwardedToClient = payload.ToArray();
        BinaryPrimitives.WriteUInt64BigEndian(forwardedToClient, 1);
        await target.Data.SendBinaryAsync(forwardedToClient, cancellationToken);
    }

    private async Task HandleHostDataEventAsync(
        Room room,
        byte[] payload,
        CancellationToken cancellationToken)
    {
        using JsonDocument document = JsonDocument.Parse(payload);
        JsonElement root = document.RootElement;
        if (root.TryGetProperty("event", out JsonElement eventValue) &&
            eventValue.GetString() == "disconnect_peer" &&
            ulong.TryParse(
                root.TryGetProperty("netId", out JsonElement netIdValue)
                    ? netIdValue.GetString()
                    : null,
                out ulong netId))
        {
            ClientState? client;
            lock (_gate)
            {
                client = room.Clients.FirstOrDefault(candidate =>
                    candidate.NetId == netId);
            }
            if (client?.Data != null)
            {
                await client.Data.DisposeAsync();
            }
        }
    }

    private async Task SendHostDataRosterAsync(
        Room room,
        DataSession host,
        CancellationToken cancellationToken)
    {
        List<ClientState> clients;
        lock (_gate)
        {
            clients = room.Clients.Where(client => client.Data != null).ToList();
        }
        foreach (ClientState client in clients)
        {
            await host.SendJsonAsync(new JsonObject
            {
                ["event"] = "peer_connected",
                ["netId"] = client.NetId.ToString(),
                ["name"] = client.Name
            }, cancellationToken);
        }
    }

    private async Task NotifyHostPeerAsync(
        Room room,
        string eventName,
        ulong netId,
        string name,
        CancellationToken cancellationToken)
    {
        DataSession? host = room.HostData;
        if (host == null)
        {
            return;
        }
        await host.SendJsonAsync(new JsonObject
        {
            ["event"] = eventName,
            ["netId"] = netId.ToString(),
            ["name"] = name
        }, cancellationToken);
    }

    private JsonObject ListRooms()
    {
        lock (_gate)
        {
            return new JsonObject
            {
                ["ok"] = true,
                ["action"] = "list_rooms",
                ["protocol"] = ProtocolVersion,
                ["transport"] = "websocket",
                ["rooms"] = new JsonArray(_roomsById.Values.Select(BuildRoomSummary).ToArray())
            };
        }
    }

    private async Task<JsonObject> CreateRoomAsync(
        JsonObject request,
        CancellationToken cancellationToken)
    {
        if (ReadInt(request, "protocol", 0) != ProtocolVersion)
        {
            return Error("协议版本不一致", "version_mismatch");
        }
        string nickname = SanitizeName(ReadString(request, "nickname"));
        if (string.IsNullOrWhiteSpace(nickname))
        {
            return Error("昵称不能为空", "bad_request");
        }

        Room room;
        lock (_gate)
        {
            if (_roomsById.Count >= _config.MaxRooms)
            {
                return Error("服务器房间数量已满", "server_full");
            }
            room = new Room
            {
                RoomId = NewToken(24),
                HostToken = NewToken(32),
                RoomName = SanitizeName(ReadString(request, "roomName")),
                HostName = nickname,
                MaxPlayers = Math.Clamp(ReadInt(request, "maxPlayers", 4), 2, 8),
                ModVersion = ReadString(request, "modVersion"),
                SavedSlots = ParseSavedSlots(request)
            };
            _roomsById[room.RoomId] = room;
        }

        ControlSession control = NewControl("host", room.RoomId, 0);
        room.HostControl = control;
        await SendRosterAsync(room.RoomId, cancellationToken);
        return new JsonObject
        {
            ["ok"] = true,
            ["action"] = "create_room",
            ["protocol"] = ProtocolVersion,
            ["transport"] = "websocket",
            ["roomId"] = room.RoomId,
            ["hostToken"] = room.HostToken,
            ["controlToken"] = control.Token,
            ["graceSeconds"] = _config.GraceSeconds,
            ["rejoinReservationSeconds"] = _config.RejoinReservationSeconds
        };
    }

    private JsonObject JoinRoom(JsonObject request)
    {
        string roomId = ReadString(request, "roomId");
        string rejoinToken = ReadString(request, "rejoinToken");
        if (ReadInt(request, "protocol", 0) != ProtocolVersion)
        {
            return Error("协议版本不一致", "version_mismatch");
        }
        ulong netId = ulong.TryParse(ReadString(request, "netId"), out ulong parsedNetId)
            ? parsedNetId
            : 0;
        string nickname = SanitizeName(ReadString(request, "nickname"));
        ClientState client;
        ControlSession? replacedControl = null;
        DataSession? replacedData = null;
        bool rejoined = false;
        lock (_gate)
        {
            if (!_roomsById.TryGetValue(roomId, out Room? room))
            {
                return Error("房间不存在", "room_closed");
            }
            ClientState? existing = null;
            if (!string.IsNullOrWhiteSpace(rejoinToken))
            {
                existing = room.Clients.FirstOrDefault(candidate =>
                    candidate.NetId == netId &&
                    candidate.RejoinToken == rejoinToken);
                if (existing == null)
                {
                    return Error("玩家凭据无效", "rejoin_denied");
                }
            }
            else if (room.Started)
            {
                return Error("对局已经开始", "rejoin_denied");
            }
            else if (room.Clients.Count >= room.MaxPlayers - 1)
            {
                return Error("房间已满", "room_full");
            }

            if (existing != null)
            {
                rejoined = true;
                replacedControl = existing.Control;
                replacedData = existing.Data;
                client = new ClientState
                {
                    ClientId = existing.ClientId,
                    NetId = existing.NetId,
                    Name = nickname,
                    ClientToken = NewToken(32),
                    RejoinToken = NewToken(32)
                };
                int index = room.Clients.IndexOf(existing);
                room.Clients[index] = client;
            }
            else
            {
                uint clientId = room.NextClientId++;
                client = new ClientState
                {
                    ClientId = clientId,
                    NetId = netId,
                    Name = nickname,
                    ClientToken = NewToken(32),
                    RejoinToken = NewToken(32)
                };
                room.Clients.Add(client);
            }
            if (replacedControl != null)
            {
                _controls.Remove(replacedControl.Token);
            }
            if (replacedData != null)
            {
                _dataSessions.Remove(replacedData.Token);
            }
        }
        if (replacedControl != null)
        {
            _ = replacedControl.DisposeAsync();
        }
        if (replacedData != null)
        {
            _ = replacedData.DisposeAsync();
        }
        ControlSession control = NewControl("client", roomId, client.ClientId);
        client.Control = control;
        _ = SendRosterAsync(roomId, CancellationToken.None);
        return new JsonObject
        {
            ["ok"] = true,
            ["action"] = "join_room",
            ["protocol"] = ProtocolVersion,
            ["transport"] = "websocket",
            ["roomId"] = roomId,
            ["clientToken"] = client.ClientToken,
            ["rejoinToken"] = client.RejoinToken,
            ["controlToken"] = control.Token,
            ["rejoinDelayMilliseconds"] = rejoined ? 750 : 0,
            ["graceSeconds"] = _config.GraceSeconds,
            ["rejoinReservationSeconds"] = _config.RejoinReservationSeconds
        };
    }

    private JsonObject ResumeHost(JsonObject request)
    {
        string roomId = ReadString(request, "roomId");
        string hostToken = ReadString(request, "hostToken");
        Room? room;
        lock (_gate)
        {
            _roomsById.TryGetValue(roomId, out room);
        }
        if (room == null || hostToken != room.HostToken)
        {
            return Error("房主凭据无效", "rejoin_denied");
        }
        ControlSession control = NewControl("host", room.RoomId, 0);
        room.HostControl = control;
        return new JsonObject
        {
            ["ok"] = true,
            ["action"] = "resume_host",
            ["protocol"] = ProtocolVersion,
            ["transport"] = "websocket",
            ["roomId"] = room.RoomId,
            ["controlToken"] = control.Token
        };
    }

    private JsonObject ResumeClient(JsonObject request)
    {
        string clientToken = ReadString(request, "clientToken");
        lock (_gate)
        {
            foreach (Room room in _roomsById.Values)
            {
                ClientState? client = room.Clients.FirstOrDefault(candidate =>
                    candidate.ClientToken == clientToken);
                if (client == null)
                {
                    continue;
                }
                ControlSession control = NewControl("client", room.RoomId, client.ClientId);
                client.Control = control;
                return new JsonObject
                {
                    ["ok"] = true,
                    ["action"] = "resume_client",
                    ["protocol"] = ProtocolVersion,
                    ["transport"] = "websocket",
                    ["roomId"] = room.RoomId,
                    ["controlToken"] = control.Token
                };
            }
        }
        return Error("玩家凭据无效", "rejoin_denied");
    }

    private JsonObject LeaveRoom(JsonObject request)
    {
        string clientToken = ReadString(request, "clientToken");
        Room? room = null;
        ClientState? leaving = null;
        lock (_gate)
        {
            foreach (Room candidate in _roomsById.Values)
            {
                ClientState? client = candidate.Clients.FirstOrDefault(item =>
                    item.ClientToken == clientToken);
                if (client == null)
                {
                    continue;
                }
                room = candidate;
                leaving = client;
                candidate.Clients.Remove(client);
                if (client.Control != null)
                {
                    _controls.Remove(client.Control.Token);
                }
                if (client.Data != null)
                {
                    _dataSessions.Remove(client.Data.Token);
                }
                break;
            }
        }
        if (room != null && leaving != null)
        {
            _ = NotifyHostPeerAsync(
                room,
                "peer_disconnected",
                leaving.NetId,
                leaving.Name,
                CancellationToken.None);
            _ = SendEventAsync(room, new JsonObject
            {
                ["event"] = "client_left",
                ["netId"] = leaving.NetId.ToString(),
                ["name"] = leaving.Name
            }, CancellationToken.None);
        }
        return new JsonObject { ["ok"] = true, ["action"] = "leave_room" };
    }

    private JsonObject CloseRoom(JsonObject request)
    {
        string hostToken = ReadString(request, "hostToken");
        Room? room;
        lock (_gate)
        {
            room = _roomsById.Values.FirstOrDefault(candidate =>
                candidate.HostToken == hostToken);
            if (room != null)
            {
                RemoveRoomLocked(room);
            }
        }
        if (room != null)
        {
            _ = SendEventAsync(room, new JsonObject
            {
                ["event"] = "room_closed",
                ["reason"] = "房主已关闭房间"
            }, CancellationToken.None);
        }
        return new JsonObject { ["ok"] = true, ["action"] = "close_room" };
    }

    private JsonObject SetStarted(JsonObject request)
    {
        string hostToken = ReadString(request, "hostToken");
        lock (_gate)
        {
            Room? room = _roomsById.Values.FirstOrDefault(candidate =>
                candidate.HostToken == hostToken);
            if (room != null)
            {
                room.Started = ReadBool(request, "started");
            }
        }
        return new JsonObject { ["ok"] = true, ["action"] = "set_started" };
    }

    private ControlSession NewControl(string role, string roomId, uint clientId)
    {
        ControlSession session = new()
        {
            Token = NewToken(32),
            Role = role,
            RoomId = roomId,
            ClientId = clientId
        };
        lock (_gate)
        {
            _controls[session.Token] = session;
        }
        return session;
    }

    private async Task SendRosterAsync(string roomId, CancellationToken cancellationToken)
    {
        Room? room;
        lock (_gate)
        {
            _roomsById.TryGetValue(roomId, out room);
        }
        if (room == null)
        {
            return;
        }
        await SendEventAsync(room, new JsonObject
        {
            ["event"] = "roster",
            ["players"] = BuildRoster(room)
        }, cancellationToken);
        await SendEventAsync(room, new JsonObject
        {
            ["event"] = "network_state",
            ["paused"] = false,
            ["reason"] = string.Empty,
            ["remainingSeconds"] = _config.GraceSeconds
        }, cancellationToken);
    }

    private async Task SendCurrentStateAsync(
        ControlSession control,
        CancellationToken cancellationToken)
    {
        Room? room;
        lock (_gate)
        {
            _roomsById.TryGetValue(control.RoomId, out room);
        }
        if (room == null)
        {
            return;
        }
        await control.SendAsync(new JsonObject
        {
            ["event"] = "roster",
            ["players"] = BuildRoster(room)
        }, cancellationToken);
        await control.SendAsync(new JsonObject
        {
            ["event"] = "network_state",
            ["paused"] = false,
            ["reason"] = string.Empty,
            ["remainingSeconds"] = _config.GraceSeconds
        }, cancellationToken);
    }

    private async Task SendEventAsync(
        Room room,
        JsonObject eventNode,
        CancellationToken cancellationToken)
    {
        List<ControlSession> sessions;
        lock (_gate)
        {
            sessions = room.Clients
                .Select(client => client.Control)
                .Where(control => control != null)
                .Select(control => control!)
                .ToList();
            if (room.HostControl != null)
            {
                sessions.Add(room.HostControl);
            }
        }
        foreach (ControlSession session in sessions.Distinct())
        {
            try
            {
                await session.SendAsync(eventNode.DeepClone(), cancellationToken);
            }
            catch
            {
            }
        }
    }

    private JsonObject BuildRoomSummary(Room room)
    {
        return new JsonObject
        {
            ["roomId"] = room.RoomId,
            ["roomName"] = room.RoomName,
            ["hostName"] = room.HostName,
            ["playerCount"] = room.Clients.Count + 1,
            ["maxPlayers"] = room.MaxPlayers,
            ["joinable"] = !room.Started && room.Clients.Count < room.MaxPlayers - 1,
            ["started"] = room.Started,
            ["rejoinable"] = room.Clients.Count > 0,
            ["reservedPlayers"] = room.Clients.Count(client => client.Data == null),
            ["transport"] = "websocket",
            ["players"] = BuildRoster(room),
            ["savedSlots"] = new JsonArray(room.SavedSlots.Select(slot =>
                (JsonNode)new JsonObject
                {
                    ["netId"] = slot.NetId.ToString(),
                    ["name"] = slot.Name,
                    ["character"] = slot.Character,
                    ["isHost"] = slot.IsHost
                }).ToArray())
        };
    }

    private static JsonArray BuildRoster(Room room)
    {
        JsonArray players = new(
            new JsonObject
            {
                ["netId"] = "1",
                ["name"] = room.HostName
            });
        foreach (ClientState client in room.Clients)
        {
            players.Add(new JsonObject
            {
                ["netId"] = client.NetId.ToString(),
                ["name"] = client.Name
            });
        }
        return players;
    }

    private static List<SavedSlot> ParseSavedSlots(JsonObject request)
    {
        List<SavedSlot> slots = new();
        if (request["savedSlots"] is not JsonArray array)
        {
            return slots;
        }
        foreach (JsonNode? node in array)
        {
            if (node is not JsonObject slot ||
                !ulong.TryParse(ReadString(slot, "netId"), out ulong netId))
            {
                continue;
            }
            slots.Add(new SavedSlot(
                netId,
                SanitizeName(ReadString(slot, "name")),
                ReadString(slot, "character"),
                ReadBool(slot, "isHost")));
        }
        return slots;
    }

    private void RemoveRoomLocked(Room room)
    {
        _roomsById.Remove(room.RoomId);
        foreach (ClientState client in room.Clients)
        {
            if (client.Control != null)
            {
                _controls.Remove(client.Control.Token);
            }
            if (client.Data != null)
            {
                _dataSessions.Remove(client.Data.Token);
                _ = client.Data.DisposeAsync();
            }
        }
        if (room.HostControl != null)
        {
            _controls.Remove(room.HostControl.Token);
        }
        if (room.HostData != null)
        {
            _dataSessions.Remove(room.HostData.Token);
            _ = room.HostData.DisposeAsync();
        }
    }

    private async Task StateLoopAsync(CancellationToken cancellationToken)
    {
        while (!cancellationToken.IsCancellationRequested)
        {
            try
            {
                List<(Room Room, ClientState Client)> expired = new();
                lock (_gate)
                {
                    foreach (Room room in _roomsById.Values)
                    {
                        foreach (ClientState client in room.Clients.ToArray())
                        {
                            if ((DateTime.UtcNow - client.LastSeen).TotalSeconds >
                                _config.RejoinReservationSeconds)
                            {
                                expired.Add((room, client));
                            }
                        }
                    }
                }
                foreach ((Room room, ClientState client) in expired)
                {
                    lock (_gate)
                    {
                        room.Clients.Remove(client);
                        if (client.Control != null)
                        {
                            _controls.Remove(client.Control.Token);
                        }
                        if (client.Data != null)
                        {
                            _dataSessions.Remove(client.Data.Token);
                        }
                    }
                    await SendEventAsync(room, new JsonObject
                    {
                        ["event"] = "client_expired",
                        ["netId"] = client.NetId.ToString(),
                        ["name"] = client.Name
                    }, cancellationToken);
                }
                await Task.Delay(1000, cancellationToken);
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch (Exception error)
            {
                Console.WriteLine($"服务器状态循环错误：{error.Message}");
            }
        }
    }

    private static async Task<(WebSocketMessageType Type, byte[] Payload)>
        ReceiveMessageAsync(WebSocket socket, CancellationToken cancellationToken)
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
            if (!result.EndOfMessage)
            {
                continue;
            }
            return (
                result.MessageType,
                message.GetBuffer().AsSpan(0, (int)message.Length).ToArray());
        }
    }

    private static string NewToken(int byteCount)
    {
        return Convert.ToBase64String(RandomNumberGenerator.GetBytes(byteCount))
            .TrimEnd('=')
            .Replace('+', '-')
            .Replace('/', '_');
    }

    private static JsonObject Error(
        string message,
        string code,
        string? detail = null)
    {
        JsonObject value = new()
        {
            ["ok"] = false,
            ["error"] = message,
            ["errorCode"] = code
        };
        if (!string.IsNullOrWhiteSpace(detail))
        {
            value["detail"] = detail;
        }
        return value;
    }

    private static string ReadString(JsonObject request, string property) =>
        request[property]?.GetValue<string>() ?? string.Empty;

    private static int ReadInt(JsonObject request, string property, int fallback) =>
        request[property] is JsonValue value && value.TryGetValue(out int parsed)
            ? parsed
            : fallback;

    private static bool ReadBool(JsonObject request, string property) =>
        request[property] is JsonValue value &&
        value.TryGetValue(out bool parsed) &&
        parsed;

    private static string SanitizeName(string value)
    {
        string normalized = string.Join(
            " ",
            (value ?? string.Empty)
                .Trim()
                .Split(
                    new[] { '\r', '\n', '\t' },
                    StringSplitOptions.RemoveEmptyEntries));
        return normalized.Length <= 32 ? normalized : normalized[..32];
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
