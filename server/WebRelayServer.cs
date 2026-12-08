using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Net.WebSockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Server.Kestrel.Core;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Sts2RelayServer;

internal sealed class WebRelayServer
{
    private const int ProtocolVersion = 3;
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    };

    private sealed class Room
    {
        public required string RoomId { get; init; }
        public required byte[] RoomToken { get; init; }
        public required byte[] HostToken { get; init; }
        public required string RoomName { get; init; }
        public required string HostName { get; init; }
        public required int MaxPlayers { get; init; }
        public required string ModVersion { get; init; }
        public required List<SavedSlot> SavedSlots { get; init; }
        public DateTime HostLastSeen { get; set; } = DateTime.UtcNow;
        public IPEndPoint? HostEndpoint { get; set; }
        public ControlSession? HostControl { get; set; }
        public bool Started { get; set; }
        public bool Paused { get; set; }
        public uint NextClientId { get; set; } = 1;
        public List<ClientState> Clients { get; } = new();
    }

    private sealed record SavedSlot(ulong NetId, string Name, string Character, bool IsHost);

    private sealed class ClientState
    {
        public required uint ClientId { get; init; }
        public required ulong NetId { get; init; }
        public required string Name { get; init; }
        public required byte[] ClientToken { get; init; }
        public required string RejoinToken { get; init; }
        public required int RelayPort { get; init; }
        public required ClientRelay Relay { get; init; }
        public DateTime LastSeen { get; set; } = DateTime.UtcNow;
        public IPEndPoint? Endpoint { get; set; }
        public ControlSession? Control { get; set; }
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

    private sealed class ClientRelay : IAsyncDisposable
    {
        private readonly WebRelayServer _owner;
        private readonly UdpClient _udp;
        private readonly CancellationTokenSource _cts = new();
        private readonly Task _loop;
        public string RoomId { get; }
        public uint ClientId { get; }
        public int Port { get; }

        public ClientRelay(
            WebRelayServer owner,
            string roomId,
            uint clientId,
            int port,
            IPAddress bindAddress)
        {
            _owner = owner;
            RoomId = roomId;
            ClientId = clientId;
            Port = port;
            _udp = new UdpClient(new IPEndPoint(bindAddress, port));
            if (OperatingSystem.IsWindows())
            {
                const int sioUdpConnReset = unchecked((int)0x9800000C);
                _udp.Client.IOControl(sioUdpConnReset, new byte[4], null);
            }
            _loop = Task.Run(() => RunAsync(_cts.Token));
        }

        public async Task SendToClientAsync(
            IPEndPoint endpoint,
            ReadOnlyMemory<byte> payload,
            CancellationToken cancellationToken)
        {
            await _udp.SendAsync(payload, endpoint, cancellationToken);
        }

        private async Task RunAsync(CancellationToken cancellationToken)
        {
            while (!cancellationToken.IsCancellationRequested)
            {
                try
                {
                    UdpReceiveResult result = await _udp.ReceiveAsync(cancellationToken);
                    await _owner.HandleClientEnetDatagramAsync(
                        RoomId,
                        ClientId,
                        result.RemoteEndPoint,
                        result.Buffer,
                        cancellationToken);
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
                    Console.WriteLine($"ENet relay port {Port} failed: {error.Message}");
                }
            }
        }

        public async ValueTask DisposeAsync()
        {
            _cts.Cancel();
            try
            {
                await _loop;
            }
            catch
            {
            }
            _udp.Dispose();
            _cts.Dispose();
        }
    }

    private readonly ServerConfigData _config;
    private readonly IPAddress _bindAddress;
    private readonly object _gate = new();
    private readonly Dictionary<string, Room> _roomsById = new(StringComparer.Ordinal);
    private readonly Dictionary<string, ControlSession> _controls = new(StringComparer.Ordinal);
    private readonly Dictionary<IPEndPoint, Room> _hostEndpointRooms = new();
    private readonly HashSet<int> _relayPorts = new();
    private readonly UdpClient _hostUdp;
    private readonly CancellationTokenSource _cts = new();
    private WebApplication? _app;
    private Task? _hostUdpLoop;
    private Task? _stateLoop;

    public WebRelayServer(ServerConfigData config)
    {
        _config = config;
        _bindAddress = IPAddress.TryParse(config.BindAddress, out IPAddress? parsed)
            ? parsed
            : IPAddress.Any;
        _hostUdp = new UdpClient(new IPEndPoint(_bindAddress, config.ListenPort));
        if (OperatingSystem.IsWindows())
        {
            const int sioUdpConnReset = unchecked((int)0x9800000C);
            _hostUdp.Client.IOControl(sioUdpConnReset, new byte[4], null);
        }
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
            roomCount = SnapshotRoomCount()
        }));
        _app.MapPost("/api/control", (Delegate)HandleHttpControlAsync);
        _app.Map("/ws/control", HandleControlWebSocketAsync);
        await _app.StartAsync(_cts.Token);
        _hostUdpLoop = Task.Run(() => HostUdpLoopAsync(_cts.Token));
        _stateLoop = Task.Run(() => StateLoopAsync(_cts.Token));

        Console.WriteLine($"联机服务器已启动：HTTP {_config.BindAddress}:{_config.ListenPort}");
        Console.WriteLine($"ENet 端口范围：{_config.RelayPortStart}-{_config.RelayPortEnd}");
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
            _hostUdp.Dispose();
            await BestEffortAsync(_hostUdpLoop);
            await BestEffortAsync(_stateLoop);
            List<ClientRelay> relays;
            List<ControlSession> controls;
            lock (_gate)
            {
                relays = _roomsById.Values
                    .SelectMany(room => room.Clients)
                    .Select(client => client.Relay)
                    .ToList();
                controls = _controls.Values.Distinct().ToList();
            }
            foreach (ClientRelay relay in relays)
            {
                await relay.DisposeAsync();
            }
            foreach (ControlSession control in controls)
            {
                await control.DisposeAsync();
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
        byte[] buffer = new byte[16384];
        using MemoryStream message = new();
        while (!_cts.IsCancellationRequested &&
               socket.State == WebSocketState.Open)
        {
            ValueWebSocketReceiveResult result;
            try
            {
                result = await socket.ReceiveAsync(buffer.AsMemory(), _cts.Token);
            }
            catch
            {
                break;
            }
            if (result.MessageType == WebSocketMessageType.Close)
            {
                break;
            }
            message.Write(buffer, 0, result.Count);
            if (!result.EndOfMessage)
            {
                continue;
            }
            byte[] payload = message.GetBuffer().AsSpan(0, (int)message.Length).ToArray();
            message.SetLength(0);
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
                await control.SendAsync(Error("请求失败", "bad_request", error.Message), _cts.Token);
            }
        }
        if (ReferenceEquals(control.Socket, socket))
        {
            control.Socket = null;
        }
    }

    private async Task<JsonObject> HandleControlRequestAsync(
        JsonObject request,
        CancellationToken cancellationToken)
    {
        string action = ReadString(request, "action");
        return action switch
        {
            "list_rooms" => ListRooms(request),
            "create_room" => await CreateRoomAsync(request, cancellationToken),
            "join_room" => JoinRoomAsync(request),
            "resume_host" => ResumeHostAsync(request),
            "resume_client" => ResumeClientAsync(request),
            "leave_room" => LeaveRoom(request),
            "close_room" => CloseRoom(request),
            "set_started" => SetStarted(request),
            "ping" => new JsonObject
            {
                ["ok"] = true,
                ["action"] = "ping",
                ["protocol"] = ProtocolVersion
            },
            _ => Error("未知操作", "unknown_action")
        };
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
            await BroadcastRoomClosedIfNeeded(control.RoomId, cancellationToken);
            return response;
        }
        return new JsonObject
        {
            ["ok"] = true,
            ["action"] = action
        };
    }

    private JsonObject ListRooms(JsonObject request)
    {
        lock (_gate)
        {
            return new JsonObject
            {
                ["ok"] = true,
                ["action"] = "list_rooms",
                ["protocol"] = ProtocolVersion,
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
            byte[] roomToken = RelayWire.NewToken(RelayWire.TokenBytes);
            room = new Room
            {
                RoomId = RelayWire.TokenText(roomToken),
                RoomToken = roomToken,
                HostToken = RelayWire.NewToken(RelayWire.HostTokenBytes),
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
        await SendInitialHostStateAsync(room, cancellationToken);
        return new JsonObject
        {
            ["ok"] = true,
            ["action"] = "create_room",
            ["protocol"] = ProtocolVersion,
            ["roomId"] = room.RoomId,
            ["relayPort"] = _config.ListenPort,
            ["hostToken"] = RelayWire.TokenText(room.HostToken),
            ["controlToken"] = control.Token,
            ["graceSeconds"] = _config.GraceSeconds,
            ["rejoinReservationSeconds"] = _config.RejoinReservationSeconds
        };
    }

    private JsonObject JoinRoomAsync(JsonObject request)
    {
        string roomId = ReadString(request, "roomId");
        if (ReadInt(request, "protocol", 0) != ProtocolVersion)
        {
            return Error("协议版本不一致", "version_mismatch");
        }
        Room? room;
        lock (_gate)
        {
            _roomsById.TryGetValue(roomId, out room);
        }
        if (room == null)
        {
            return Error("房间不存在", "room_closed");
        }
        if (room.Clients.Count >= room.MaxPlayers - 1)
        {
            return Error("房间已满", "room_full");
        }

        int relayPort = AllocateRelayPort();
        if (relayPort == 0)
        {
            return Error("服务器 ENet 中继端口已用完", "relay_full");
        }

        uint clientId;
        ClientState client;
        lock (_gate)
        {
            clientId = room.NextClientId++;
            string rejoinToken = RelayWire.TokenText(RelayWire.NewToken(32));
            client = new ClientState
            {
                ClientId = clientId,
                NetId = ulong.TryParse(ReadString(request, "netId"), out ulong netId) ? netId : 0,
                Name = SanitizeName(ReadString(request, "nickname")),
                ClientToken = RelayWire.NewToken(RelayWire.TokenBytes),
                RejoinToken = rejoinToken,
                RelayPort = relayPort,
                Relay = new ClientRelay(this, room.RoomId, clientId, relayPort, _bindAddress)
            };
            room.Clients.Add(client);
        }
        ControlSession control = NewControl("client", room.RoomId, clientId);
        client.Control = control;
        _ = SendRosterAsync(room.RoomId, CancellationToken.None);
        return new JsonObject
        {
            ["ok"] = true,
            ["action"] = "join_room",
            ["protocol"] = ProtocolVersion,
            ["roomId"] = room.RoomId,
            ["relayPort"] = relayPort,
            ["clientToken"] = RelayWire.TokenText(client.ClientToken),
            ["rejoinToken"] = client.RejoinToken,
            ["controlToken"] = control.Token,
            ["rejoinDelayMilliseconds"] = 0,
            ["graceSeconds"] = _config.GraceSeconds,
            ["rejoinReservationSeconds"] = _config.RejoinReservationSeconds
        };
    }

    private JsonObject ResumeHostAsync(JsonObject request)
    {
        string roomId = ReadString(request, "roomId");
        string hostToken = ReadString(request, "hostToken");
        Room? room;
        lock (_gate)
        {
            _roomsById.TryGetValue(roomId, out room);
        }
        if (room == null ||
            hostToken != RelayWire.TokenText(room.HostToken))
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
            ["roomId"] = room.RoomId,
            ["relayPort"] = _config.ListenPort,
            ["controlToken"] = control.Token,
            ["graceSeconds"] = _config.GraceSeconds
        };
    }

    private JsonObject ResumeClientAsync(JsonObject request)
    {
        string clientToken = ReadString(request, "clientToken");
        lock (_gate)
        {
            foreach (Room room in _roomsById.Values)
            {
                ClientState? client = room.Clients.FirstOrDefault(candidate =>
                    RelayWire.TokenText(candidate.ClientToken) == clientToken);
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
                    ["roomId"] = room.RoomId,
                    ["relayPort"] = client.RelayPort,
                    ["controlToken"] = control.Token,
                    ["graceSeconds"] = _config.GraceSeconds
                };
            }
        }
        return Error("玩家凭据无效", "rejoin_denied");
    }

    private JsonObject LeaveRoom(JsonObject request)
    {
        string clientToken = ReadString(request, "clientToken");
        lock (_gate)
        {
            foreach (Room room in _roomsById.Values)
            {
                ClientState? client = room.Clients.FirstOrDefault(candidate =>
                    RelayWire.TokenText(candidate.ClientToken) == clientToken);
                if (client == null)
                {
                    continue;
                }
                room.Clients.Remove(client);
                _relayPorts.Remove(client.RelayPort);
                _ = client.Relay.DisposeAsync();
                if (!ReadBool(request, "revokeRejoin"))
                {
                    client.LastSeen = DateTime.UtcNow.AddSeconds(-_config.GraceSeconds);
                }
                break;
            }
        }
        return new JsonObject { ["ok"] = true, ["action"] = "leave_room" };
    }

    private JsonObject CloseRoom(JsonObject request)
    {
        string hostToken = ReadString(request, "hostToken");
        string? roomId = null;
        lock (_gate)
        {
            Room? room = _roomsById.Values.FirstOrDefault(candidate =>
                RelayWire.TokenText(candidate.HostToken) == hostToken);
            if (room != null)
            {
                roomId = room.RoomId;
                RemoveRoomLocked(room);
            }
        }
        if (roomId != null)
        {
            _ = BroadcastRoomClosedIfNeeded(roomId, CancellationToken.None);
        }
        return new JsonObject { ["ok"] = true, ["action"] = "close_room" };
    }

    private JsonObject SetStarted(JsonObject request)
    {
        string hostToken = ReadString(request, "hostToken");
        lock (_gate)
        {
            Room? room = _roomsById.Values.FirstOrDefault(candidate =>
                RelayWire.TokenText(candidate.HostToken) == hostToken);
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
            Token = RelayWire.TokenText(RelayWire.NewToken(32)),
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

    private int AllocateRelayPort()
    {
        lock (_gate)
        {
            for (int port = _config.RelayPortStart;
                 port <= _config.RelayPortEnd;
                 port++)
            {
                if (_relayPorts.Contains(port))
                {
                    continue;
                }
                _relayPorts.Add(port);
                return port;
            }
        }
        return 0;
    }

    private async Task HandleClientEnetDatagramAsync(
        string roomId,
        uint clientId,
        IPEndPoint endpoint,
        byte[] payload,
        CancellationToken cancellationToken)
    {
        Room? room;
        ClientState? client;
        IPEndPoint? hostEndpoint;
        lock (_gate)
        {
            _roomsById.TryGetValue(roomId, out room);
            client = room?.Clients.FirstOrDefault(candidate => candidate.ClientId == clientId);
            if (client == null || room == null)
            {
                return;
            }
            client.Endpoint = endpoint;
            client.LastSeen = DateTime.UtcNow;
            hostEndpoint = room.HostEndpoint;
        }
        if (hostEndpoint == null)
        {
            return;
        }
        byte[] packet = RelayWire.ServerHostData(clientId, payload);
        await _hostUdp.SendAsync(packet, hostEndpoint, cancellationToken);
    }

    private async Task HostUdpLoopAsync(CancellationToken cancellationToken)
    {
        while (!cancellationToken.IsCancellationRequested)
        {
            try
            {
                UdpReceiveResult result = await _hostUdp.ReceiveAsync(cancellationToken);
                if (!RelayWire.TryParse(result.Buffer, out RelayPacket packet))
                {
                    continue;
                }
                switch (packet.Type)
                {
                    case RelayPacketType.HostRegister:
                    case RelayPacketType.HostHeartbeat:
                        HandleHostHeartbeat(packet, result.RemoteEndPoint);
                        break;
                    case RelayPacketType.HostData:
                        await HandleHostDataAsync(packet, result.RemoteEndPoint, cancellationToken);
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
                Console.WriteLine($"房主 UDP 通道错误：{error.Message}");
            }
        }
    }

    private void HandleHostHeartbeat(RelayPacket packet, IPEndPoint endpoint)
    {
        string roomId = RelayWire.TokenText(packet.RoomToken);
        string hostToken = RelayWire.TokenText(packet.Payload);
        lock (_gate)
        {
            if (!_roomsById.TryGetValue(roomId, out Room? room) ||
                hostToken != RelayWire.TokenText(room.HostToken))
            {
                return;
            }
            if (room.HostEndpoint != null)
            {
                _hostEndpointRooms.Remove(room.HostEndpoint);
            }
            room.HostEndpoint = endpoint;
            room.HostLastSeen = DateTime.UtcNow;
            _hostEndpointRooms[endpoint] = room;
        }
    }

    private async Task HandleHostDataAsync(
        RelayPacket packet,
        IPEndPoint endpoint,
        CancellationToken cancellationToken)
    {
        ClientState? client;
        lock (_gate)
        {
            if (!_hostEndpointRooms.TryGetValue(endpoint, out Room? room))
            {
                return;
            }
            client = room.Clients.FirstOrDefault(candidate =>
                candidate.ClientId == packet.ClientId);
        }
        if (client?.Endpoint != null)
        {
            await client.Relay.SendToClientAsync(
                client.Endpoint,
                packet.Payload,
                cancellationToken);
        }
    }

    private async Task StateLoopAsync(CancellationToken cancellationToken)
    {
        while (!cancellationToken.IsCancellationRequested)
        {
            try
            {
                List<(Room Room, ClientState Client)> expired = new();
                List<Room> hosts = new();
                lock (_gate)
                {
                    foreach (Room room in _roomsById.Values)
                    {
                        if (room.HostEndpoint != null)
                        {
                            hosts.Add(room);
                        }
                        foreach (ClientState client in room.Clients.ToArray())
                        {
                            if ((DateTime.UtcNow - client.LastSeen).TotalSeconds >
                                _config.GraceSeconds)
                            {
                                expired.Add((room, client));
                            }
                        }
                    }
                }
                foreach (Room room in hosts)
                {
                    IPEndPoint? endpoint = room.HostEndpoint;
                    if (endpoint == null)
                    {
                        continue;
                    }
                    foreach (ClientState client in room.Clients.ToArray())
                    {
                        byte[] alive = RelayWire.ServerHostClientAlive(client.ClientId);
                        await _hostUdp.SendAsync(alive, endpoint, cancellationToken);
                    }
                }
                foreach ((Room room, ClientState client) in expired)
                {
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

    private async Task SendInitialHostStateAsync(Room room, CancellationToken cancellationToken)
    {
        await SendRosterAsync(room.RoomId, cancellationToken);
        await SendNetworkStateAsync(room, cancellationToken);
    }

    private async Task SendRosterAsync(string roomId, CancellationToken cancellationToken)
    {
        Room? room;
        lock (_gate)
        {
            _roomsById.TryGetValue(roomId, out room);
        }
        if (room != null)
        {
            await SendEventAsync(room, new JsonObject
            {
                ["event"] = "roster",
                ["players"] = BuildRoster(room)
            }, cancellationToken);
        }
    }

    private async Task SendNetworkStateAsync(Room room, CancellationToken cancellationToken)
    {
        await SendEventAsync(room, new JsonObject
        {
            ["event"] = "network_state",
            ["paused"] = room.Paused,
            ["reason"] = room.Paused ? "等待房主连接" : string.Empty,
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
            ["paused"] = room.Paused,
            ["reason"] = room.Paused ? "等待房主连接" : string.Empty,
            ["remainingSeconds"] = _config.GraceSeconds
        }, cancellationToken);
    }

    private async Task SendEventAsync(
        Room room,
        JsonObject eventNode,
        CancellationToken cancellationToken)
    {
        List<ControlSession> sessions = new();
        lock (_gate)
        {
            if (room.HostControl != null)
            {
                sessions.Add(room.HostControl);
            }
            sessions.AddRange(room.Clients
                .Select(client => client.Control)
                .Where(control => control != null)
                .Select(control => control!));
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

    private async Task BroadcastRoomClosedIfNeeded(
        string roomId,
        CancellationToken cancellationToken)
    {
        Room? room;
        lock (_gate)
        {
            _roomsById.TryGetValue(roomId, out room);
        }
        if (room != null)
        {
            await SendEventAsync(room, new JsonObject
            {
                ["event"] = "room_closed",
                ["reason"] = "房主已关闭房间"
            }, cancellationToken);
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
            ["reservedPlayers"] = room.Clients.Count(client => client.Endpoint == null),
            ["relayPort"] = 0,
            ["players"] = BuildRoster(room),
            ["savedSlots"] = new JsonArray(room.SavedSlots.Select(slot => (JsonNode)new JsonObject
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
        if (room.HostEndpoint != null)
        {
            _hostEndpointRooms.Remove(room.HostEndpoint);
        }
        foreach (ClientState client in room.Clients)
        {
            _relayPorts.Remove(client.RelayPort);
            _ = client.Relay.DisposeAsync();
            if (client.Control != null)
            {
                _controls.Remove(client.Control.Token);
            }
        }
        if (room.HostControl != null)
        {
            _controls.Remove(room.HostControl.Token);
        }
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
        request[property] is JsonValue value && value.TryGetValue(out bool parsed) && parsed;

    private static string SanitizeName(string value)
    {
        string normalized = string.Join(
            " ",
            (value ?? string.Empty).Trim()
                .Split(new[] { '\r', '\n', '\t' }, StringSplitOptions.RemoveEmptyEntries));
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
