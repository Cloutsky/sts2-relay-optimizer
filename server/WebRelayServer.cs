using System.Buffers.Binary;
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

internal sealed partial class WebRelayServer
{
    private const int ProtocolVersion = 4;
    private const int MaxControlMessageBytes = 1024 * 1024;
    private const int MaxDataMessageBytes = 64 * 1024 * 1024;
    private const int ClientFrameHeaderBytes = 5;
    private const int HostFrameHeaderBytes = sizeof(ulong) + ClientFrameHeaderBytes;
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    };

    private sealed class Room
    {
        public required string RoomId { get; init; }
        public required string HostToken { get; init; }
        public required string ReturnKey { get; init; }
        public required bool ReturnEnabled { get; init; }
        public bool ReturnLobbyReady { get; set; }
        public bool ReturnAvailabilitySupported { get; init; }
        public bool ReturnFeaturesCaptured { get; set; }
        public string ReturnAvailability { get; set; } = string.Empty;
        public DateTime ReturnAvailabilityAt { get; set; }
        public DateTime ReturnProbeAt { get; set; }
        public Task? ReturnProbeSend { get; set; }
        public required string RoomName { get; init; }
        public required string HostName { get; init; }
        public required int MaxPlayers { get; init; }
        public required string ModVersion { get; init; }
        public string FeatureVersion { get; init; } = string.Empty;
        public Rematch? RematchLobby { get; set; }
        public required List<SavedSlot> SavedSlots { get; init; }
        public required bool HostReconnectEnabled { get; init; }
        public DateTime HostOfflineSince { get; set; } = DateTime.UtcNow;
        public ControlSession? HostControl { get; set; }
        public DataSession? HostData { get; set; }
        public bool Started { get; set; }
        public uint NextClientId { get; set; } = 1;
        public List<ClientState> Clients { get; } = new();
        public LobbyMember HostLobbyMember { get; init; } = new();
        public bool ReconnectEnabled =>
            HostReconnectEnabled &&
            Clients.All(client => client.ReconnectEnabled && client.FeatureVersion == FeatureVersion);
    }

    private sealed record SavedSlot(ulong NetId, string Name, string Character, bool IsHost);
    private sealed record JoinAttempt(Guid Id, string PreviousRejoinToken, DateTime ExpiresAt);

    private sealed class ClientState
    {
        public required uint ClientId { get; init; }
        public required ulong NetId { get; init; }
        public required string Name { get; init; }
        public required string ClientToken { get; init; }
        public required string RejoinToken { get; init; }
        public required bool ReconnectEnabled { get; init; }
        public string FeatureVersion { get; init; } = string.Empty;
        public JoinAttempt? PendingJoin { get; set; }
        public DateTime OfflineSince { get; set; } = DateTime.UtcNow;
        public ControlSession? Control { get; set; }
        public DataSession? Data { get; set; }
        public LobbyMember LobbyMember { get; init; } = new();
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

    public WebRelayServer(ServerConfigData config, string returnPath)
    {
        _config = config;
        _returnPath = returnPath;
        _returnRuns = File.Exists(returnPath)
            ? JsonSerializer.Deserialize<Dictionary<string, ReturnRun>>(File.ReadAllText(returnPath)) ?? new()
            : new();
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
            options.Limits.MaxRequestBodySize = MaxControlMessageBytes;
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

        Log($"联机服务器已启动：HTTP/WebSocket {_config.BindAddress}:{_config.ListenPort}");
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
            Log("服务器已停止。");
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
        if (context.Request.ContentLength > MaxControlMessageBytes)
        {
            return Results.Json(
                Error("请求体过大", "request_too_large"),
                JsonOptions,
                statusCode: StatusCodes.Status413PayloadTooLarge);
        }
        JsonObject request;
        try
        {
            string body = await ReadBodyLimitedAsync(
                context.Request.Body,
                MaxControlMessageBytes,
                _cts.Token);
            request = JsonNode.Parse(body) as JsonObject
                ?? throw new InvalidDataException("请求必须是 JSON 对象。");
        }
        catch (Exception error)
        {
            if (error is InvalidDataException &&
                error.Message.Contains(
                    "exceeded",
                    StringComparison.OrdinalIgnoreCase))
            {
                return Results.Json(
                    Error("请求体过大", "request_too_large"),
                    JsonOptions,
                    statusCode: StatusCodes.Status413PayloadTooLarge);
            }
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
            Log($"处理 HTTP 控制请求失败：{error}");
            return Results.Json(Error("服务器内部错误", "internal_error", error.Message));
        }
    }

    private static async Task<string> ReadBodyLimitedAsync(
        Stream stream,
        int maxBytes,
        CancellationToken cancellationToken)
    {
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
                    $"HTTP control request exceeded {maxBytes} bytes.");
            }
        }
        return Encoding.UTF8.GetString(
            buffer.GetBuffer(),
            0,
            (int)buffer.Length);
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
            "join_room" => JoinRoom(request),
            "resume_host" => ResumeHost(request),
            "resume_client" => ResumeClient(request),
            "leave_room" => LeaveRoom(request),
            "close_room" => await CloseRoomAsync(request),
            "set_started" => SetStarted(request),
            "return_room_status" => ReturnRoomStatus(request),
            "register_return_run" or "return_lobby_ready" or "finish_return_run" or "return_availability" =>
                UpdateReturnRun(request, action),
            "lobby_tools" => UpdateLobbyTools(request),
            "rematch" => UpdateRematch(request),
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

        WebSocket socket = await context.WebSockets.AcceptWebSocketAsync();
        lock (_gate)
        {
            if (!_controls.TryGetValue(token, out ControlSession? current) ||
                !ReferenceEquals(current, control) || control.Socket != null)
            {
                socket.Dispose();
                return;
            }
            control.Socket = socket;
        }
        Log($"控制通道已连接：角色 {control.Role}，房间 {ShortRoomId(control.RoomId)}，玩家 {control.ClientId}。");
        try
        {
            await SendCurrentStateAsync(control, _cts.Token);
            while (!_cts.IsCancellationRequested && socket.State == WebSocketState.Open)
            {
                (WebSocketMessageType type, byte[] payload) =
                    await ReceiveMessageAsync(
                        socket,
                        MaxControlMessageBytes,
                        _cts.Token);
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
                        JsonObject response = await HandleWebSocketControlAsync(request);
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
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception error)
        {
            Log($"控制通道异常：角色 {control.Role}，房间 {ShortRoomId(control.RoomId)}，玩家 {control.ClientId}，{error.Message}");
        }
        finally
        {
            await control.CloseSocketAsync(socket);
            Log($"控制通道已断开：角色 {control.Role}，房间 {ShortRoomId(control.RoomId)}，玩家 {control.ClientId}。");
        }
    }

    private async Task<JsonObject> HandleWebSocketControlAsync(JsonObject request)
    {
        string action = ReadString(request, "action");
        if (action == "set_started")
        {
            return SetStarted(request);
        }
        else if (action == "leave_room" || action == "close_room")
        {
            JsonObject response = action == "leave_room"
                ? LeaveRoom(request)
                : await CloseRoomAsync(request);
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

        WebSocket socket = await context.WebSockets.AcceptWebSocketAsync();
        await using DataSession session = new()
        {
            Token = token,
            Role = control.Role,
            RoomId = room.RoomId,
            ClientId = control.ClientId,
            NetId = client?.NetId ?? 1,
            Socket = socket
        };
        DataSession? replaced = null;
        Task? hostRoster = null;
        Task<bool>? hostNotified = null;
        lock (_gate)
        {
            DateTime now = DateTime.UtcNow;
            if (!_controls.TryGetValue(token, out ControlSession? currentControl) ||
                !ReferenceEquals(currentControl, control) ||
                !_roomsById.TryGetValue(room.RoomId, out Room? currentRoom) ||
                !ReferenceEquals(currentRoom, room) ||
                (client == null
                    ? !HostReservationActive(room, now)
                    : !room.Clients.Contains(client) || !ClientReservationActive(room, client, now)))
            {
                return;
            }
            session.Start();
            _dataSessions.TryGetValue(token, out replaced);
            if (control.Role == "host")
            {
                replaced ??= room.HostData;
                room.HostData = session;
            }
            else if (client != null)
            {
                replaced ??= client.Data;
                client.Data = session;
                client.PendingJoin = null;
            }
            if (replaced != null)
            {
                _dataSessions.Remove(replaced.Token);
            }
            _dataSessions[token] = session;
            if (client == null)
            {
                hostRoster = QueueHostDataRosterLocked(room, _cts.Token);
            }
            else
            {
                hostNotified = QueueHostPeerEventLocked(room, "peer_connected", client, _cts.Token);
            }
        }
        Log($"数据通道已连接：角色 {session.Role}，房间 {ShortRoomId(session.RoomId)}，玩家 {session.NetId}。");
        if (replaced != null && !ReferenceEquals(replaced, session))
        {
            _ = replaced.DisposeAsync();
        }

        try
        {
            if (hostRoster != null)
            {
                await hostRoster;
            }
            if (hostNotified != null)
            {
                if (!await hostNotified || !await session.SendJsonAsync(new JsonObject
                {
                    ["event"] = "data_ready",
                    ["hostNetId"] = "1"
                }, _cts.Token))
                {
                    return;
                }
            }

            while (!_cts.IsCancellationRequested && socket.State == WebSocketState.Open)
            {
                (WebSocketMessageType type, byte[] payload) =
                    await ReceiveMessageAsync(
                        socket,
                        MaxDataMessageBytes,
                        _cts.Token);
                if (type == WebSocketMessageType.Close)
                {
                    break;
                }
                if (type == WebSocketMessageType.Binary)
                {
                    try
                    {
                        RouteData(session, payload);
                    }
                    catch (OperationCanceledException)
                        when (_cts.IsCancellationRequested)
                    {
                        throw;
                    }
                    catch (Exception error)
                    {
                        // A failed write aborts its own DataSession. It must
                        // never terminate the sender's receive loop and take
                        // the whole room down with it.
                        Log($"转发失败：角色 {session.Role}，房间 {ShortRoomId(session.RoomId)}，玩家 {session.NetId}，{error.Message}");
                    }
                }
                else if (type == WebSocketMessageType.Text &&
                         control.Role == "host")
                {
                    await HandleHostDataEventAsync(room, session, payload);
                }
            }
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception error)
        {
            Log($"数据通道异常：角色 {session.Role}，房间 {ShortRoomId(session.RoomId)}，玩家 {session.NetId}，{error.Message}");
        }
        finally
        {
            bool notifyClientDisconnected = false;
            bool hostDisconnected = false;
            Task peerDisconnected = Task.CompletedTask;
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
                    room.HostOfflineSince = DateTime.UtcNow;
                    hostDisconnected = true;
                }
                if (client != null)
                {
                    ClientState? currentClient = room.Clients.FirstOrDefault(candidate =>
                        candidate.ClientId == session.ClientId &&
                        candidate.NetId == session.NetId);
                    if (currentClient != null &&
                        ReferenceEquals(currentClient.Data, session))
                    {
                        currentClient.Data = null;
                        currentClient.OfflineSince = DateTime.UtcNow;
                        client = currentClient;
                        notifyClientDisconnected = true;
                        if (!room.ReconnectEnabled)
                        {
                            currentClient.OfflineSince = currentClient.OfflineSince
                                .AddSeconds(-_config.GraceSeconds - 1);
                        }
                        peerDisconnected = QueueHostPeerEventLocked(
                            room, "peer_disconnected", currentClient, CancellationToken.None);
                    }
                }
            }
            await session.DisposeAsync();
            if (notifyClientDisconnected && client != null)
            {
                Log($"数据通道已断开：角色 client，房间 {ShortRoomId(session.RoomId)}，玩家 {session.NetId}。");
                await peerDisconnected;
            }
            else if (client != null)
            {
                Log($"旧数据通道已退出，不再影响新会话：房间 {ShortRoomId(session.RoomId)}，玩家 {session.NetId}。");
            }
            if (hostDisconnected)
            {
                Log($"数据通道已断开：角色 host，房间 {ShortRoomId(session.RoomId)}，玩家 {session.NetId}。");
            }
        }
    }

    private void RouteData(DataSession sender, byte[] payload)
    {
        bool fromClient = sender.Role == "client";
        if (payload.Length < (fromClient ? ClientFrameHeaderBytes : HostFrameHeaderBytes))
        {
            return;
        }
        Room? room;
        lock (_gate)
        {
            _roomsById.TryGetValue(sender.RoomId, out room);
        }
        if (room == null)
        {
            return;
        }

        if (fromClient)
        {
            byte[] forwarded = new byte[sizeof(ulong) + payload.Length];
            BinaryPrimitives.WriteUInt64BigEndian(forwarded, sender.NetId);
            Buffer.BlockCopy(payload, 0, forwarded, sizeof(ulong), payload.Length);
            lock (_gate)
            {
                if (!_roomsById.TryGetValue(sender.RoomId, out Room? currentRoom) ||
                    !ReferenceEquals(currentRoom, room) ||
                    room.HostData is not { } host ||
                    !room.Clients.Any(client => ReferenceEquals(client.Data, sender)))
                {
                    return;
                }
                // The destination channel is populated synchronously. Queue the
                // frame under the same lock as peer replacement notifications.
                _ = ForwardToHostAsync(room, sender.NetId, host, forwarded);
            }
            return;
        }

        ulong targetNetId = BinaryPrimitives.ReadUInt64BigEndian(payload);
        DataSession? targetSession;
        lock (_gate)
        {
            if (!ReferenceEquals(room.HostData, sender))
            {
                return;
            }
            ClientState? target = room.Clients.FirstOrDefault(client =>
                client.NetId == targetNetId && client.Data != null);
            targetSession = target?.Data;
        }
        if (targetSession == null)
        {
            return;
        }
        byte[] forwardedToClient = payload.ToArray();
        BinaryPrimitives.WriteUInt64BigEndian(forwardedToClient, 1);
        // The target channel is populated synchronously here. Awaiting the
        // actual socket write happens independently per destination.
        _ = ForwardToClientAsync(
            room,
            targetNetId,
            targetSession,
            forwardedToClient);
    }

    private async Task ForwardToHostAsync(
        Room room,
        ulong senderNetId,
        DataSession host,
        byte[] payload)
    {
        try
        {
            if (!await host.SendBinaryAsync(payload, _cts.Token))
            {
                Log($"转发送往房主的数据通道失败：房间 {ShortRoomId(room.RoomId)}，玩家 {senderNetId}。");
            }
        }
        catch (OperationCanceledException) when (_cts.IsCancellationRequested)
        {
        }
        catch (Exception error)
        {
            Log($"转发送往房主的任务异常：房间 {ShortRoomId(room.RoomId)}，玩家 {senderNetId}，{error.Message}");
        }
    }

    private async Task ForwardToClientAsync(
        Room room,
        ulong targetNetId,
        DataSession target,
        byte[] payload)
    {
        try
        {
            if (!await target.SendBinaryAsync(payload, _cts.Token))
            {
                Log($"转发送往客机的数据通道失败：房间 {ShortRoomId(room.RoomId)}，玩家 {targetNetId}。");
            }
        }
        catch (OperationCanceledException) when (_cts.IsCancellationRequested)
        {
        }
        catch (Exception error)
        {
            Log($"转发送往客机的任务异常：房间 {ShortRoomId(room.RoomId)}，玩家 {targetNetId}，{error.Message}");
        }
    }

    private async Task HandleHostDataEventAsync(
        Room room,
        DataSession host,
        byte[] payload)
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
            Guid? expectedConnection = null;
            if (root.TryGetProperty("connectionId", out JsonElement connectionId))
            {
                if (connectionId.ValueKind != JsonValueKind.String ||
                    !connectionId.TryGetGuid(out Guid parsedConnection))
                {
                    return;
                }
                expectedConnection = parsedConnection;
            }
            DataSession? target;
            ClientState? rejected = null;
            lock (_gate)
            {
                if (!_roomsById.TryGetValue(room.RoomId, out Room? currentRoom) ||
                    !ReferenceEquals(currentRoom, room) ||
                    !ReferenceEquals(room.HostData, host))
                {
                    return;
                }
                ClientState? peer = room.Clients.FirstOrDefault(candidate => candidate.NetId == netId);
                target = peer?.Data;
                if (expectedConnection.HasValue && target?.ConnectionId != expectedConnection)
                {
                    return;
                }
                // An older client cannot identify this first-join refusal and would
                // otherwise reserve a seat. Never revoke a running or saved slot.
                if (expectedConnection.HasValue && peer != null && !room.Started && room.SavedSlots.Count == 0 &&
                    root.TryGetProperty("reason", out JsonElement reason) &&
                    reason.ValueKind == JsonValueKind.String && reason.GetString() == "relay_large_room_incompatible")
                {
                    rejected = peer;
                    RemoveClientLocked(room, peer);
                }
            }
            if (rejected != null)
            {
                NotifyClientLeft(room, rejected);
            }
            if (target != null)
            {
                await target.DisposeAsync();
            }
        }
    }

    private static Task QueueHostDataRosterLocked(
        Room room,
        CancellationToken cancellationToken)
    {
        List<Task<bool>> sends = new();
        foreach (ClientState client in room.Clients.Where(client => client.Data != null))
        {
            sends.Add(QueueHostPeerEventLocked(room, "peer_connected", client, cancellationToken));
        }
        return Task.WhenAll(sends);
    }

    private static Task<bool> QueueHostPeerEventLocked(
        Room room,
        string eventName,
        ClientState client,
        CancellationToken cancellationToken)
    {
        DataSession? host = room.HostData;
        if (host == null)
        {
            return Task.FromResult(false);
        }
        // The queue write happens before SendJsonAsync returns. Keep peer event
        // order consistent with seat changes committed under the room lock.
        JsonObject message = new()
        {
            ["event"] = eventName,
            ["netId"] = client.NetId.ToString(),
            ["name"] = client.Name
        };
        if (eventName == "peer_connected" && client.Data is { } data)
        {
            message["connectionId"] = data.ConnectionId.ToString("D");
        }
        return host.SendJsonAsync(message, cancellationToken);
    }

    private async Task NotifyExpiredControlAsync(
        ControlSession control,
        ulong netId,
        string name)
    {
        try
        {
            await control.SendAsync(new JsonObject
            {
                ["event"] = "client_expired",
                ["netId"] = netId.ToString(),
                ["name"] = name
            }, _cts.Token);
        }
        catch
        {
        }
        finally
        {
            await control.DisposeAsync();
        }
    }

    private JsonObject ListRooms(JsonObject request)
    {
        lock (_gate)
        {
            DateTime now = DateTime.UtcNow;
            JsonArray rooms = new();
            foreach (Room room in _roomsById.Values)
            {
                if (!room.Started && room.RematchLobby is { } rematch && rematch.ExpiresAt > now)
                {
                    continue;
                }
                ClientState? authorizedRejoin = FindAuthorizedRejoinClient(
                    room,
                    request,
                    now);
                bool rejoinable =
                    room.HostData != null &&
                    room.ReconnectEnabled &&
                    authorizedRejoin != null;
                if (room.Started && !rejoinable)
                {
                    continue;
                }
                rooms.Add(BuildRoomSummary(room, rejoinable));
            }
            return new JsonObject
            {
                ["ok"] = true,
                ["action"] = "list_rooms",
                ["protocol"] = ProtocolVersion,
                ["transport"] = "websocket",
                ["rooms"] = rooms
            };
        }
    }

    private ClientState? FindAuthorizedRejoinClient(
        Room room,
        JsonObject request,
        DateTime now)
    {
        if (!room.ReconnectEnabled ||
            request["rejoinClaims"] is not JsonArray claims)
        {
            return null;
        }
        int checkedClaims = 0;
        foreach (JsonNode? node in claims)
        {
            if (++checkedClaims > 32 || node is not JsonObject claim)
            {
                break;
            }
            if (!string.Equals(
                    ReadString(claim, "roomId"),
                    room.RoomId,
                    StringComparison.Ordinal) ||
                !ulong.TryParse(
                    ReadString(claim, "netId"),
                    out ulong netId))
            {
                continue;
            }
            string token = ReadString(claim, "rejoinToken");
            ClientState? client = FindRejoinClient(room, netId, token, now);
            if (client != null)
            {
                return client;
            }
        }
        return null;
    }

    private ClientState? FindRejoinClient(Room room, ulong netId, string token, DateTime now) =>
        room.Clients.FirstOrDefault(client =>
            client.NetId == netId &&
            client.ReconnectEnabled &&
            string.Equals(client.RejoinToken, token, StringComparison.Ordinal) &&
            ClientReservationActive(room, client, now));

    private bool ClientReservationActive(Room room, ClientState client, DateTime now) =>
        client.Data != null ||
        (now - client.OfflineSince).TotalSeconds <= (room.ReconnectEnabled
            ? _config.RejoinReservationSeconds
            : _config.GraceSeconds);

    private bool HostReservationActive(Room room, DateTime now) =>
        room.HostData != null ||
        (now - room.HostOfflineSince).TotalSeconds <= _config.GraceSeconds;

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
        ControlSession control;
        lock (_gate)
        {
            if (_roomsById.Count >= _config.MaxRooms)
            {
                return Error("服务器房间数量已满", "server_full");
            }
            string previousId = ReadString(request, "returnRoomId");
            ReturnRun? previous = null;
            if (previousId.Length > 0 && !_returnRuns.TryGetValue(previousId, out previous))
            {
                return Error("服务器没有原房间记录", "return_missing");
            }
            if (previous != null &&
                (previous.Ended ||
                 !MatchesReturnKey(ReadString(request, "returnHostKey"), previous.Key) ||
                 ReadString(request, "returnStartTime") != previous.StartTime.ToString()))
            {
                return Error("无法恢复原房间", "return_unavailable");
            }
            if (previous != null && _roomsById.ContainsKey(previousId))
            {
                return Error("原房间仍在使用中", "return_in_use");
            }
            string rematchFrom = ReadString(request, "rematchFrom");
            Rematch? rematch = null;
            if (rematchFrom.Length > 0 &&
                (!TryGetRematch(rematchFrom, out rematch) ||
                 rematch.HostToken != ReadString(request, "rematchToken") ||
                 rematch.FeatureVersion != ReadString(request, "featureVersion") || rematch.NextRoom != null))
            {
                return Error("无法开启下一局", "rematch_unavailable");
            }
            room = new Room
            {
                RoomId = previous != null ? previousId : NewToken(24),
                HostToken = NewToken(32),
                ReturnKey = previous?.Key ?? NewToken(32),
                ReturnEnabled = previous != null || ReadBool(request, "returnSupported"),
                ReturnAvailabilitySupported = ReadBool(request, "returnAvailability"),
                RoomName = SanitizeName(ReadString(request, "roomName")),
                HostName = nickname,
                HostLobbyMember = new() { HideModList = ReadBool(request, "hideModList") },
                MaxPlayers = Math.Clamp(ReadInt(request, "maxPlayers", 4), 2, 16),
                ModVersion = ReadString(request, "modVersion"),
                FeatureVersion = ReadString(request, "featureVersion"),
                RematchLobby = rematch,
                SavedSlots = ParseSavedSlots(request),
                HostReconnectEnabled = ReadBool(request, "reconnectEnabled")
            };
            if (previous != null)
            {
                SaveReturnRun(room.RoomId, previous with { HostToken = room.HostToken });
            }
            control = NewControl("host", room.RoomId, 0);
            room.HostControl = control;
            _roomsById[room.RoomId] = room;
            if (rematch != null)
            {
                rematch.NextRoom = room;
            }
        }

        Log($"房间已创建：{ShortRoomId(room.RoomId)}，房主 {room.HostName}，人数上限 {room.MaxPlayers}。");
        await SendRosterAsync(room.RoomId, cancellationToken);
        return new JsonObject
        {
            ["ok"] = true,
            ["action"] = "create_room",
            ["protocol"] = ProtocolVersion,
            ["transport"] = "websocket",
            ["roomId"] = room.RoomId,
            ["hostToken"] = room.HostToken,
            ["returnHostKey"] = room.ReturnEnabled ? room.ReturnKey : null,
            ["controlToken"] = control.Token,
            ["graceSeconds"] = _config.GraceSeconds,
            ["rejoinReservationSeconds"] = _config.RejoinReservationSeconds,
            ["reconnectEnabled"] = room.ReconnectEnabled
        };
    }

    private JsonObject JoinRoom(JsonObject request)
    {
        string roomId = ReadString(request, "roomId");
        string rejoinToken = ReadString(request, "rejoinToken");
        string requestId = ReadString(request, "joinRequestId");
        Guid joinRequestId = Guid.Empty;
        if (requestId.Length != 0 &&
            (!Guid.TryParseExact(requestId, "N", out joinRequestId) || joinRequestId == Guid.Empty))
        {
            return Error("加入请求标识无效", "bad_request");
        }
        string modVersion = ReadString(request, "modVersion");
        bool reconnectEnabled = ReadBool(request, "reconnectEnabled");
        if (ReadInt(request, "protocol", 0) != ProtocolVersion)
        {
            return Error("协议版本不一致", "version_mismatch");
        }
        ulong netId = ulong.TryParse(ReadString(request, "netId"), out ulong parsedNetId)
            ? parsedNetId
            : 0;
        string nickname = SanitizeName(ReadString(request, "nickname"));
        ClientState client;
        ControlSession control;
        JsonObject response;
        Room? room;
        ControlSession? replacedControl = null;
        DataSession? replacedData = null;
        bool rejoined = false;
        lock (_gate)
        {
            if (!_roomsById.TryGetValue(roomId, out room))
            {
                return Error("房间不存在", "room_closed");
            }
            if (room.HostData == null)
            {
                return Error("房主暂时离线，请稍后重试", "host_offline");
            }
            if (!string.Equals(
                    room.ModVersion,
                    modVersion,
                    StringComparison.Ordinal))
            {
                return Error("模组版本不一致", "mod_version_mismatch");
            }
            if (netId <= 1)
            {
                return Error("玩家 ID 无效", "bad_request");
            }
            if (room.RematchLobby is { } rematch && !room.Started && rematch.ExpiresAt > DateTime.UtcNow &&
                (!rematch.Ready ||
                 !rematch.ClientTokens.TryGetValue(netId, out string? expected) ||
                 expected != ReadString(request, "rematchToken") ||
                 rematch.FeatureVersion != ReadString(request, "featureVersion")))
            {
                return Error("下一局仅向原队伍开放", "rematch_unavailable");
            }
            string returnKey = ReadString(request, "returnKey");
            if (returnKey.Length > 0 &&
                (!_returnRuns.TryGetValue(roomId, out ReturnRun? run) || run.Ended ||
                 run.FeaturesMatched == false || !run.Players.Contains(netId) ||
                 !MatchesReturnKey(returnKey, PlayerReturnKey(run.Key, netId)) ||
                 (room.Started ? rejoinToken.Length == 0 :
                    !room.ReturnLobbyReady || !room.SavedSlots.Any(slot => slot.NetId == netId && !slot.IsHost))))
            {
                return Error("无法返回原房间", "rejoin_denied");
            }
            bool hideModList = ReadBool(request, "hideModList");
            DateTime now = DateTime.UtcNow;
            ClientState? seat = room.Clients.Find(candidate => candidate.NetId == netId);
            if (joinRequestId != Guid.Empty &&
                seat?.PendingJoin is { } pending &&
                pending.Id == joinRequestId &&
                pending.ExpiresAt >= now &&
                seat.Control != null &&
                seat.Name == nickname &&
                seat.ReconnectEnabled == reconnectEnabled &&
                seat.LobbyMember.HideModList == hideModList &&
                pending.PreviousRejoinToken == rejoinToken &&
                ClientReservationActive(room, seat, now))
            {
                return BuildJoinResponse(room, seat, seat.Control, rejoinToken.Length != 0,
                    ReadBool(request, "lobbyPreview"));
            }
            ClientState? existing = null;
            if (!string.IsNullOrWhiteSpace(rejoinToken))
            {
                if (!room.ReconnectEnabled || room.FeatureVersion != ReadString(request, "featureVersion"))
                {
                    return Error(
                        "房间内存在未启用断线重连的玩家，重连功能已关闭",
                        "reconnect_disabled");
                }
                existing = FindRejoinClient(room, netId, rejoinToken, now);
                if (existing == null)
                {
                    return Error("玩家凭据无效", "rejoin_denied");
                }
            }
            else if (room.Started)
            {
                return Error("对局已经开始", "rejoin_denied");
            }
            else if (seat != null)
            {
                return Error("该玩家 ID 已在房间中，请使用重连凭证重新加入", "duplicate_net_id");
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
                    RejoinToken = NewToken(32),
                    ReconnectEnabled = reconnectEnabled,
                    LobbyMember = new() { HideModList = hideModList },
                    FeatureVersion = ReadString(request, "featureVersion")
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
                    RejoinToken = NewToken(32),
                    ReconnectEnabled = reconnectEnabled,
                    LobbyMember = new() { HideModList = hideModList },
                    FeatureVersion = ReadString(request, "featureVersion")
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
            control = NewControl("client", roomId, client.ClientId);
            client.Control = control;
            if (joinRequestId != Guid.Empty)
            {
                client.PendingJoin = new JoinAttempt(joinRequestId, rejoinToken, now.AddSeconds(30));
            }
            response = BuildJoinResponse(room, client, control, rejoined, ReadBool(request, "lobbyPreview"));
        }
        if (replacedControl != null)
        {
            _ = replacedControl.DisposeAsync();
        }
        if (replacedData != null)
        {
            _ = replacedData.DisposeAsync();
        }
        Log(rejoined
            ? $"玩家使用重连凭证加入：房间 {ShortRoomId(roomId)}，玩家 {client.NetId}，昵称 {client.Name}。"
            : $"玩家已加入房间：房间 {ShortRoomId(roomId)}，玩家 {client.NetId}，昵称 {client.Name}。");
        _ = SendRosterAsync(roomId, CancellationToken.None);
        return response;
    }

    private JsonObject BuildJoinResponse(
        Room room, ClientState client, ControlSession control, bool rejoined, bool lobbyPreview)
    {
        return new JsonObject
        {
            ["ok"] = true,
            ["action"] = "join_room",
            ["protocol"] = ProtocolVersion,
            ["transport"] = "websocket",
            ["roomId"] = room.RoomId,
            ["clientToken"] = client.ClientToken,
            ["rejoinToken"] = client.RejoinToken,
            ["returnKey"] = room.ReturnEnabled &&
                (client.FeatureVersion.Length == 0 || HasMatchingFeatures(room))
                ? PlayerReturnKey(room.ReturnKey, client.NetId) : null,
            ["controlToken"] = control.Token,
            ["players"] = BuildRoster(room),
            ["lobbyPreview"] = lobbyPreview && !room.Started ? BuildLobbyModLists(room) : null,
            ["rejoinDelayMilliseconds"] = rejoined ? 750 : 0,
            ["graceSeconds"] = _config.GraceSeconds,
            ["rejoinReservationSeconds"] = _config.RejoinReservationSeconds,
            ["reconnectEnabled"] = room.ReconnectEnabled
        };
    }

    private JsonObject ResumeHost(JsonObject request)
    {
        string roomId = ReadString(request, "roomId");
        string hostToken = ReadString(request, "hostToken");
        ControlSession? replaced;
        JsonObject response;
        lock (_gate)
        {
            if (!_roomsById.TryGetValue(roomId, out Room? room) ||
                hostToken != room.HostToken || !HostReservationActive(room, DateTime.UtcNow))
            {
                return Error("房主凭据无效", "rejoin_denied");
            }
            replaced = room.HostControl;
            ControlSession control = ReplaceControlLocked("host", roomId, 0, replaced);
            room.HostControl = control;
            response = BuildResumeResponse(room, control, "resume_host");
        }
        if (replaced != null)
        {
            _ = replaced.DisposeAsync();
        }
        return response;
    }

    private JsonObject ResumeClient(JsonObject request)
    {
        string clientToken = ReadString(request, "clientToken");
        ControlSession? replaced = null;
        JsonObject? response = null;
        lock (_gate)
        {
            foreach (Room room in _roomsById.Values)
            {
                ClientState? client = room.Clients.FirstOrDefault(candidate =>
                    candidate.ClientToken == clientToken);
                if (client == null || !ClientReservationActive(room, client, DateTime.UtcNow))
                {
                    continue;
                }
                replaced = client.Control;
                ControlSession control = ReplaceControlLocked("client", room.RoomId, client.ClientId, replaced);
                client.Control = control;
                response = BuildResumeResponse(room, control, "resume_client");
                break;
            }
        }
        if (replaced != null)
        {
            _ = replaced.DisposeAsync();
        }
        return response ?? Error("玩家凭据无效", "rejoin_denied");
    }

    private ControlSession ReplaceControlLocked(
        string role, string roomId, uint clientId, ControlSession? replaced)
    {
        if (replaced != null)
        {
            // Published data sessions keep their own registration and socket.
            _controls.Remove(replaced.Token);
        }
        return NewControl(role, roomId, clientId);
    }

    private static JsonObject BuildResumeResponse(Room room, ControlSession control, string action) =>
        new()
        {
            ["ok"] = true,
            ["action"] = action,
            ["protocol"] = ProtocolVersion,
            ["transport"] = "websocket",
            ["roomId"] = room.RoomId,
            ["controlToken"] = control.Token,
            ["reconnectEnabled"] = room.ReconnectEnabled
        };

    private JsonObject LeaveRoom(JsonObject request)
    {
        string clientToken = ReadString(request, "clientToken");
        Room? room = null;
        ClientState? leaving = null;
        DataSession? leavingData = null;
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
                leavingData = client.Data;
                RemoveClientLocked(candidate, client);
                break;
            }
        }
        if (room != null && leaving != null)
        {
            if (leavingData != null)
            {
                _ = leavingData.DisposeAsync();
            }
            NotifyClientLeft(room, leaving);
        }
        return new JsonObject { ["ok"] = true, ["action"] = "leave_room" };
    }

    private void RemoveClientLocked(Room room, ClientState client)
    {
        room.Clients.Remove(client);
        if (client.Control != null)
            _controls.Remove(client.Control.Token);
        if (client.Data != null)
        {
            _dataSessions.Remove(client.Data.Token);
            client.Data = null;
        }
        _ = QueueHostPeerEventLocked(room, "peer_disconnected", client, CancellationToken.None);
    }

    private void NotifyClientLeft(Room room, ClientState leaving)
    {
        _ = SendEventAsync(room, new JsonObject
        {
            ["event"] = "client_left",
            ["netId"] = leaving.NetId.ToString(),
            ["name"] = leaving.Name
        }, CancellationToken.None);
        _ = SendReconnectStateAsync(room, CancellationToken.None);
    }

    private async Task<JsonObject> CloseRoomAsync(JsonObject request)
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
            Log($"房间已关闭：{ShortRoomId(room.RoomId)}，房主 {room.HostName}。");
            await SendEventAsync(room, new JsonObject
            {
                ["event"] = "room_closed",
                ["reason"] = "房主已关闭房间"
            }, CancellationToken.None);
            await Task.Delay(100);
            await DisposeClientControlsAsync(room);
        }
        return new JsonObject { ["ok"] = true, ["action"] = "close_room" };
    }

    private async Task DisposeClientControlsAsync(Room room)
    {
        List<ControlSession> controls;
        lock (_gate)
        {
            controls = room.Clients
                .Select(client => client.Control)
                .Where(control => control != null)
                .Select(control => control!)
                .Distinct()
                .ToList();
        }
        foreach (ControlSession control in controls)
        {
            try
            {
                await control.DisposeAsync();
            }
            catch (Exception error)
            {
                Log($"释放客机控制通道失败：{error.Message}");
            }
        }
    }

    private JsonObject SetStarted(JsonObject request)
    {
        string hostToken = ReadString(request, "hostToken");
        bool started = ReadBool(request, "started");
        Room? room;
        lock (_gate)
        {
            room = _roomsById.Values.FirstOrDefault(candidate =>
                candidate.HostToken == hostToken);
            if (room == null)
            {
                return Error("房间不存在", "room_closed");
            }
            if (room.Started != started)
            {
                room.Started = started;
                _ = SendRosterAsync(room.RoomId, CancellationToken.None);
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
        await SendReconnectStateAsync(room, cancellationToken);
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
        await SendReconnectStateAsync(room, cancellationToken);
    }

    private async Task SendReconnectStateAsync(
        Room room,
        CancellationToken cancellationToken)
    {
        bool enabled;
        JsonArray disabledBy = new();
        lock (_gate)
        {
            enabled = room.ReconnectEnabled;
            if (!room.HostReconnectEnabled)
            {
                disabledBy.Add(room.HostName);
            }
            foreach (ClientState client in room.Clients)
            {
                if (!client.ReconnectEnabled)
                {
                    disabledBy.Add(client.Name);
                }
            }
        }
        await SendEventAsync(room, new JsonObject
        {
            ["event"] = "reconnect_state",
            ["enabled"] = enabled,
            ["disabledBy"] = disabledBy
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
            sessions = GetRoomControlsLocked(room);
        }
        await SendEventAsync(sessions, eventNode, cancellationToken);
    }

    private static List<ControlSession> GetRoomControlsLocked(Room room)
    {
        List<ControlSession> sessions = room.Clients
            .Select(client => client.Control)
            .OfType<ControlSession>()
            .ToList();
        if (room.HostControl != null)
        {
            sessions.Add(room.HostControl);
        }
        return sessions;
    }

    private static Task SendEventAsync(
        List<ControlSession> sessions,
        JsonObject eventNode,
        CancellationToken cancellationToken)
    {
        byte[] payload = Encoding.UTF8.GetBytes(eventNode.ToJsonString(JsonOptions));
        return Task.WhenAll(sessions.Select(SendToSessionAsync));

        async Task SendToSessionAsync(ControlSession session)
        {
            try
            {
                await session.SendAsync(payload, cancellationToken);
            }
            catch
            {
            }
        }
    }

    private JsonObject BuildRoomSummary(Room room, bool authorizedRejoin = false)
    {
        return new JsonObject
        {
            ["roomId"] = room.RoomId,
            ["roomName"] = room.RoomName,
            ["hostName"] = room.HostName,
            ["playerCount"] = room.Clients.Count + 1,
            ["maxPlayers"] = room.MaxPlayers,
            ["joinable"] =
                room.HostData != null &&
                !room.Started &&
                room.Clients.Count < room.MaxPlayers - 1,
            ["started"] = room.Started,
            ["rejoinable"] = authorizedRejoin,
            ["reconnectEnabled"] = room.ReconnectEnabled,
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

    private JsonArray BuildRoster(Room room)
    {
        lock (_gate)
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

    private sealed record ExpiredSeat(ClientState Client, List<ControlSession> Recipients);

    private async Task StateLoopAsync(CancellationToken cancellationToken)
    {
        Dictionary<Room, Task> pendingNotifications = new();
        while (!cancellationToken.IsCancellationRequested)
        {
            try
            {
                Dictionary<Room, List<ExpiredSeat>> expired = new();
                List<Room> expiredHosts = new();
                lock (_gate)
                {
                    DateTime now = DateTime.UtcNow;
                    foreach (string expiredRematch in _rematches.Where(entry => entry.Value.ExpiresAt <= now)
                                 .Select(entry => entry.Key).ToArray())
                    {
                        _rematches.Remove(expiredRematch);
                    }
                    foreach (Room room in _roomsById.Values.ToArray())
                    {
                        if (!HostReservationActive(room, now))
                        {
                            RemoveRoomLocked(room);
                            expiredHosts.Add(room);
                            continue;
                        }
                        foreach (ClientState client in room.Clients.ToArray())
                        {
                            if (!ClientReservationActive(room, client, now))
                            {
                                room.Clients.Remove(client);
                                if (client.Control != null)
                                {
                                    _controls.Remove(client.Control.Token);
                                }
                                if (!expired.TryGetValue(room, out List<ExpiredSeat>? seats))
                                {
                                    seats = new();
                                    expired.Add(room, seats);
                                }
                                seats.Add(new ExpiredSeat(client, GetRoomControlsLocked(room)));
                            }
                        }
                    }
                }
                foreach (Room room in pendingNotifications.Keys.ToArray())
                {
                    if (pendingNotifications[room].IsCompleted)
                    {
                        pendingNotifications.Remove(room);
                    }
                }
                foreach (Room room in expiredHosts)
                {
                    pendingNotifications[room] = NotifySweepAsync(
                        pendingNotifications.GetValueOrDefault(room), room, seats: null, cancellationToken);
                }
                foreach ((Room room, List<ExpiredSeat> seats) in expired)
                {
                    pendingNotifications[room] = NotifySweepAsync(
                        pendingNotifications.GetValueOrDefault(room), room, seats, cancellationToken);
                }
                await Task.Delay(1000, cancellationToken);
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch (Exception error)
            {
                Log($"服务器状态循环错误：{error.Message}");
            }
        }
        await Task.WhenAll(pendingNotifications.Values);
    }

    private async Task NotifySweepAsync(
        Task? previous, Room room, List<ExpiredSeat>? seats, CancellationToken cancellationToken)
    {
        try
        {
            if (previous != null)
            {
                await previous;
            }
            if (seats == null)
            {
                Log($"房主离线超过宽限，房间已关闭：{ShortRoomId(room.RoomId)}。");
                await SendEventAsync(room, new JsonObject
                {
                    ["event"] = "room_closed",
                    ["reason"] = "房主连接超时"
                }, cancellationToken);
                Task closeHost = room.HostControl?.DisposeAsync().AsTask() ?? Task.CompletedTask;
                await Task.WhenAll(closeHost, DisposeClientControlsAsync(room));
                return;
            }

            foreach (ExpiredSeat seat in seats)
            {
                ClientState client = seat.Client;
                Log($"玩家席位已过期：房间 {ShortRoomId(room.RoomId)}，玩家 {client.NetId}，昵称 {client.Name}。");
                Task notifyExpired = client.Control is { } control
                    ? NotifyExpiredControlAsync(control, client.NetId, client.Name)
                    : Task.CompletedTask;
                await SendEventAsync(seat.Recipients, new JsonObject
                {
                    ["event"] = "client_expired",
                    ["netId"] = client.NetId.ToString(),
                    ["name"] = client.Name
                }, cancellationToken);
                await SendReconnectStateAsync(room, cancellationToken);
                await notifyExpired;
            }
        }
        catch (Exception error)
        {
            Log($"发送过期通知失败：房间 {ShortRoomId(room.RoomId)}，{error.Message}");
        }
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

    private static string NewToken(int byteCount)
    {
        return Convert.ToBase64String(RandomNumberGenerator.GetBytes(byteCount))
            .TrimEnd('=')
            .Replace('+', '-')
            .Replace('/', '_');
    }

    private static string ShortRoomId(string roomId) =>
        roomId.Length <= 8 ? roomId : roomId[..8];

    private static void Log(string message) =>
        Console.WriteLine($"[{DateTime.Now:HH:mm:ss}] {message}");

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
