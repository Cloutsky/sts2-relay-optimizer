using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Sts2RelayServer;

internal sealed class RelayServer
{
    private const int ProtocolVersion = 2;

    private sealed class Room
    {
        public required string RoomId { get; init; }
        public required byte[] RoomToken { get; init; }
        public required byte[] HostToken { get; init; }
        public required string RoomName { get; init; }
        public required string HostName { get; init; }
        public required ulong HostNetId { get; init; }
        public required int MaxPlayers { get; init; }
        public required string ModVersion { get; init; }
        public required List<SavedSlot> SavedSlots { get; init; }
        public required DateTime CreatedAt { get; init; }
        public DateTime HostLastSeen { get; set; }
        public IPEndPoint? HostEndpoint { get; set; }
        public ControlConnection? HostControl { get; set; }
        public bool Started { get; set; }
        public bool Paused { get; set; }
        public DateTime? PauseStartedAt { get; set; }
        public DateTime LastPauseBroadcast { get; set; }
        public bool StateEventPending { get; set; }
        public uint NextClientId { get; set; } = 1;
        public List<ClientSession> Clients { get; } = new();
        public List<RejoinReservation> RejoinReservations { get; } = new();
    }

    private sealed record SavedSlot(ulong NetId, string Name, string Character, bool IsHost);

    private sealed class RejoinReservation
    {
        public required ulong NetId { get; init; }
        public required string Name { get; init; }
        public required byte[] TokenHash { get; init; }
        public DateTime ExpiresAt { get; set; }
    }

    private sealed class ClientSession
    {
        public required uint ClientId { get; init; }
        public required byte[] Token { get; init; }
        public required ulong NetId { get; init; }
        public required string Name { get; init; }
        public required byte[] RejoinTokenHash { get; init; }
        public required DateTime JoinedAt { get; init; }
        public DateTime LastSeen { get; set; }
        public IPEndPoint? Endpoint { get; set; }
        public ControlConnection? Control { get; set; }
    }

    private sealed class ControlConnection : IAsyncDisposable
    {
        private readonly TcpClient _tcp;
        private readonly StreamWriter _writer;
        private readonly SemaphoreSlim _sendLock = new(1, 1);

        public ControlConnection(TcpClient tcp)
        {
            _tcp = tcp;
            _tcp.NoDelay = true;
            NetworkStream stream = tcp.GetStream();
            _writer = new StreamWriter(stream, new UTF8Encoding(false), leaveOpen: true)
            {
                AutoFlush = true,
                NewLine = "\n"
            };
        }

        public async Task SendAsync(JsonNode node, CancellationToken cancellationToken)
        {
            string line = node.ToJsonString(new JsonSerializerOptions
            {
                Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping
            });

            await _sendLock.WaitAsync(cancellationToken);
            try
            {
                await _writer.WriteLineAsync(line.AsMemory(), cancellationToken);
            }
            finally
            {
                _sendLock.Release();
            }
        }

        public ValueTask DisposeAsync()
        {
            _sendLock.Dispose();
            _writer.Dispose();
            _tcp.Dispose();
            return ValueTask.CompletedTask;
        }
    }

    private readonly ServerConfigData _config;
    private readonly object _gate = new();
    private readonly Dictionary<string, Room> _roomsByToken = new(StringComparer.Ordinal);
    private readonly Dictionary<string, ClientSession> _clientsByToken = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<Task, byte> _connections = new();
    private readonly UdpClient _udp;
    private readonly SemaphoreSlim _udpSendLock = new(1, 1);
    private readonly TcpListener _tcp;
    private readonly CancellationTokenSource _cts = new();

    public RelayServer(ServerConfigData config)
    {
        _config = config;
        IPAddress bindAddress = IPAddress.Any;
        if (!string.Equals(config.BindAddress, "0.0.0.0", StringComparison.Ordinal) &&
            IPAddress.TryParse(config.BindAddress, out IPAddress? parsed))
        {
            bindAddress = parsed;
        }

        _udp = new UdpClient(new IPEndPoint(bindAddress, config.ListenPort));
        if (OperatingSystem.IsWindows())
        {
            // Windows otherwise reports ICMP port-unreachable replies as
            // WSAECONNRESET on subsequent UDP receives. That turns a normal
            // disconnected endpoint into a tight stream of failed receives.
            const int sioUdpConnReset = unchecked((int)0x9800000C);
            _udp.Client.IOControl(sioUdpConnReset, new byte[4], null);
        }
        _tcp = new TcpListener(bindAddress, config.ListenPort);
        _tcp.Server.NoDelay = true;
    }

    public async Task RunAsync(CancellationToken externalCancellation)
    {
        using CancellationTokenRegistration registration =
            externalCancellation.Register(() => _cts.Cancel());

        _tcp.Start();
        Console.WriteLine($"联机优化服务器已启动：TCP + UDP {_config.BindAddress}:{_config.ListenPort}");
        Console.WriteLine($"连接变差阈值：{_config.DegradedAfterMilliseconds} ms");
        Console.WriteLine($"断线宽限时间：{_config.GraceSeconds} 秒");
        Console.WriteLine($"重连席位保留：{_config.RejoinReservationSeconds} 秒");
        Console.WriteLine("按 Ctrl+C 停止。");

        Task tcpTask = AcceptTcpLoopAsync(_cts.Token);
        Task udpTask = UdpLoopAsync(_cts.Token);
        Task stateTask = StateLoopAsync(_cts.Token);

        try
        {
            await Task.Delay(Timeout.Infinite, _cts.Token);
        }
        catch (OperationCanceledException)
        {
        }
        finally
        {
            _tcp.Stop();
            _udp.Dispose();
            await BestEffortAsync(tcpTask);
            await BestEffortAsync(udpTask);
            await BestEffortAsync(stateTask);
            Console.WriteLine("服务器已停止。");
        }
    }

    private async Task AcceptTcpLoopAsync(CancellationToken cancellationToken)
    {
        while (!cancellationToken.IsCancellationRequested)
        {
            try
            {
                TcpClient tcp = await _tcp.AcceptTcpClientAsync(cancellationToken);
                Task task = RunControlConnectionAsync(tcp, cancellationToken);
                _connections.TryAdd(task, 0);
                _ = task.ContinueWith(
                    completed => _connections.TryRemove(completed, out _),
                    CancellationToken.None,
                    TaskContinuationOptions.ExecuteSynchronously,
                    TaskScheduler.Default);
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
                Console.WriteLine($"接受控制连接失败：{error.Message}");
                await Task.Delay(250, cancellationToken);
            }
        }
    }

    private async Task RunControlConnectionAsync(TcpClient tcp, CancellationToken cancellationToken)
    {
        await using ControlConnection control = new(tcp);
        using StreamReader reader = new(
            tcp.GetStream(),
            new UTF8Encoding(false),
            detectEncodingFromByteOrderMarks: false,
            leaveOpen: true);

        while (!cancellationToken.IsCancellationRequested)
        {
            string? line;
            try
            {
                line = await reader.ReadLineAsync(cancellationToken);
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch
            {
                break;
            }

            if (line == null)
            {
                break;
            }

            if (line.Length > 64 * 1024)
            {
                await SendErrorAsync(control, "请求过大", cancellationToken);
                break;
            }

            JsonDocument document;
            try
            {
                document = JsonDocument.Parse(line);
            }
            catch
            {
                await SendErrorAsync(control, "请求不是有效 JSON", cancellationToken);
                continue;
            }

            using (document)
            {
                try
                {
                    bool keepOpen = await HandleControlRequestAsync(
                        control,
                        document.RootElement,
                        cancellationToken);
                    if (!keepOpen)
                    {
                        break;
                    }
                }
                catch (Exception error)
                {
                    Console.WriteLine($"处理控制请求失败：{error}");
                    await SendErrorAsync(control, "服务器内部错误", cancellationToken);
                }
            }
        }
    }

    private async Task<bool> HandleControlRequestAsync(
        ControlConnection control,
        JsonElement request,
        CancellationToken cancellationToken)
    {
        string action = ReadString(request, "action");
        switch (action)
        {
            case "list_rooms":
                await control.SendAsync(
                    new JsonObject
                    {
                        ["ok"] = true,
                        ["action"] = action,
                        ["protocol"] = ProtocolVersion,
                        ["rooms"] = BuildRoomList(request)
                    },
                    cancellationToken);
                return false;

            case "create_room":
                return await CreateRoomAsync(control, request, cancellationToken);

            case "join_room":
                return await JoinRoomAsync(control, request, cancellationToken);

            case "resume_host":
                return await ResumeHostAsync(control, request, cancellationToken);

            case "resume_client":
                return await ResumeClientAsync(control, request, cancellationToken);

            case "set_started":
                return await SetStartedAsync(control, request, cancellationToken);

            case "leave_room":
                return await LeaveRoomAsync(control, request, cancellationToken);

            case "close_room":
                return await CloseRoomAsync(control, request, cancellationToken);

            case "ping":
                await control.SendAsync(
                    new JsonObject { ["ok"] = true, ["action"] = "ping", ["protocol"] = ProtocolVersion },
                    cancellationToken);
                return true;

            default:
                await SendErrorAsync(control, "未知操作", cancellationToken);
                return true;
        }
    }

    private async Task<bool> CreateRoomAsync(
        ControlConnection control,
        JsonElement request,
        CancellationToken cancellationToken)
    {
        int protocol = ReadInt(request, "protocol", 0);
        if (protocol != ProtocolVersion)
        {
            await SendErrorAsync(control, "模组连接协议不一致，请所有玩家更新到同一版本", cancellationToken);
            return false;
        }

        string nickname = SanitizeName(ReadString(request, "nickname"));
        if (string.IsNullOrWhiteSpace(nickname))
        {
            await SendErrorAsync(control, "昵称不能为空", cancellationToken);
            return false;
        }

        Room? room;
        int graceSeconds;
        lock (_gate)
        {
            if (_roomsByToken.Count >= _config.MaxRooms)
            {
                room = null;
                graceSeconds = 0;
            }
            else
            {
                byte[] roomToken = RelayWire.NewToken(RelayWire.TokenBytes);
                byte[] hostToken = RelayWire.NewToken(RelayWire.HostTokenBytes);
                string roomId = RelayWire.TokenText(roomToken);
                string roomName = SanitizeName(ReadString(request, "roomName"));
                if (string.IsNullOrWhiteSpace(roomName))
                {
                    roomName = $"{nickname}的房间";
                }

                room = new Room
                {
                    RoomId = roomId,
                    RoomToken = roomToken,
                    HostToken = hostToken,
                    RoomName = roomName,
                    HostName = nickname,
                    HostNetId = 1,
                    MaxPlayers = Math.Clamp(ReadInt(request, "maxPlayers", 4), 2, 8),
                    ModVersion = ReadString(request, "modVersion"),
                    SavedSlots = ParseSavedSlots(request),
                    CreatedAt = DateTime.UtcNow,
                    HostLastSeen = DateTime.UtcNow,
                    HostControl = control
                };
                _roomsByToken[roomId] = room;
                graceSeconds = _config.GraceSeconds;
            }
        }

        if (room == null)
        {
            await SendErrorAsync(control, "服务器房间数量已达上限", cancellationToken);
            return false;
        }

        Console.WriteLine($"创建房间：{room.RoomName} / {room.HostName} ({room.RoomId})");
        await control.SendAsync(
            new JsonObject
            {
                ["ok"] = true,
                ["action"] = "create_room",
                ["protocol"] = ProtocolVersion,
                ["roomId"] = room.RoomId,
                ["hostToken"] = RelayWire.TokenText(room.HostToken),
                ["roomName"] = room.RoomName,
                ["graceSeconds"] = graceSeconds
            },
            cancellationToken);
        await SendRosterAsync(room, cancellationToken);
        return true;
    }

    private async Task<bool> JoinRoomAsync(
        ControlConnection control,
        JsonElement request,
        CancellationToken cancellationToken)
    {
        int protocol = ReadInt(request, "protocol", 0);
        if (protocol != ProtocolVersion)
        {
            await SendErrorAsync(control, "模组连接协议不一致，请所有玩家更新到同一版本", cancellationToken);
            return false;
        }

        string roomId = ReadString(request, "roomId");
        string nickname = SanitizeName(ReadString(request, "nickname"));
        string modVersion = ReadString(request, "modVersion");
        if (!ulong.TryParse(ReadString(request, "netId"), out ulong netId) || netId <= 1)
        {
            await SendErrorAsync(control, "玩家网络标识无效", cancellationToken);
            return false;
        }

        ClientSession? client;
        ClientSession? replacedClient = null;
        Room? joinedRoom;
        string? rejoinTokenText = null;
        string failureCode = "join_failed";
        string failureMessage = "房间已关闭、已开始、已满或房主当前离线";
        lock (_gate)
        {
            _roomsByToken.TryGetValue(roomId, out joinedRoom);
            if (joinedRoom == null)
            {
                failureCode = "room_closed";
                client = null;
            }
            else if (joinedRoom.HostEndpoint == null)
            {
                failureCode = "host_offline";
                client = null;
            }
            else if (!string.Equals(joinedRoom.ModVersion, modVersion, StringComparison.Ordinal))
            {
                failureCode = "version_mismatch";
                failureMessage = "房主与当前模组版本不一致";
                client = null;
            }
            else
            {
                string rejoinTokenValue = ReadString(request, "rejoinToken");
                bool authorizedRejoin = TryAuthorizeRejoinLocked(
                    joinedRoom,
                    netId,
                    rejoinTokenValue,
                    out RejoinReservation? reservation);
                bool canJoinNewSeat = !joinedRoom.Started &&
                    joinedRoom.Clients.Count + 1 < joinedRoom.MaxPlayers;
                if (!authorizedRejoin && !canJoinNewSeat)
                {
                    failureCode = joinedRoom.Started
                        ? "rejoin_denied"
                        : "room_full";
                    failureMessage = joinedRoom.Started
                        ? "进行中的房间需要有效的重连凭证"
                        : "房间已满";
                    client = null;
                    joinedRoom = null;
                    goto JoinCompleted;
                }

                replacedClient = joinedRoom.Clients.FirstOrDefault(existing => existing.NetId == netId);
                if (replacedClient != null && !authorizedRejoin)
                {
                    failureCode = "rejoin_denied";
                    failureMessage = "该玩家槽位正在使用中";
                    client = null;
                    joinedRoom = null;
                    goto JoinCompleted;
                }
                if (replacedClient != null)
                {
                    joinedRoom.Clients.Remove(replacedClient);
                    _clientsByToken.Remove(RelayWire.TokenText(replacedClient.Token));
                }

                (string newRejoinToken, byte[] rejoinHash) = NewRejoinCredential();
                byte[] token = RelayWire.NewToken(RelayWire.TokenBytes);
                client = new ClientSession
                {
                    ClientId = joinedRoom.NextClientId++,
                    Token = token,
                    NetId = netId,
                    Name = nickname,
                    RejoinTokenHash = rejoinHash,
                    JoinedAt = DateTime.UtcNow,
                    LastSeen = DateTime.UtcNow,
                    Control = control
                };
                joinedRoom.Clients.Add(client);
                _clientsByToken[RelayWire.TokenText(token)] = client;
                UpdateRejoinReservationLocked(joinedRoom, client, newRejoinToken, rejoinHash);
                rejoinTokenText = newRejoinToken;
            }
        }

    JoinCompleted:
        if (client == null || joinedRoom == null)
        {
            await SendErrorAsync(
                control,
                failureMessage,
                cancellationToken,
                failureCode);
            return false;
        }

        if (replacedClient != null)
        {
            if (replacedClient.Control != null)
            {
                await replacedClient.Control.DisposeAsync();
            }
            await BroadcastEventAsync(
                joinedRoom,
                new JsonObject
                {
                    ["event"] = "client_rejoining",
                    ["netId"] = replacedClient.NetId.ToString(),
                    ["name"] = replacedClient.Name
                },
                cancellationToken,
                includeClients: false);
        }

        Console.WriteLine($"玩家加入：{client.Name} -> {joinedRoom.RoomName} ({joinedRoom.RoomId})");
        await control.SendAsync(
            new JsonObject
            {
                ["ok"] = true,
                ["action"] = "join_room",
                ["protocol"] = ProtocolVersion,
                ["clientToken"] = RelayWire.TokenText(client.Token),
                ["roomId"] = joinedRoom.RoomId,
                ["roomName"] = joinedRoom.RoomName,
                ["hostName"] = joinedRoom.HostName,
                ["graceSeconds"] = _config.GraceSeconds,
                ["rejoinToken"] = rejoinTokenText,
                ["rejoinReservationSeconds"] = _config.RejoinReservationSeconds,
                ["rejoinDelayMilliseconds"] = replacedClient == null ? 0 : 750
            },
            cancellationToken);
        await SendRosterAsync(joinedRoom, cancellationToken);
        await SendNetworkStateAsync(joinedRoom, cancellationToken);
        return true;
    }

    private async Task<bool> ResumeHostAsync(
        ControlConnection control,
        JsonElement request,
        CancellationToken cancellationToken)
    {
        Room? room;
        lock (_gate)
        {
            _roomsByToken.TryGetValue(ReadString(request, "roomId"), out room);
            if (room == null ||
                !RelayWire.TryParseToken(ReadString(request, "hostToken"), RelayWire.HostTokenBytes, out byte[] token) ||
                !token.SequenceEqual(room.HostToken))
            {
                room = null;
            }
            else
            {
                room.HostControl = control;
            }
        }

        if (room == null)
        {
            await SendErrorAsync(control, "房间已关闭", cancellationToken);
            return false;
        }

        await control.SendAsync(
            new JsonObject { ["ok"] = true, ["action"] = "resume_host", ["protocol"] = ProtocolVersion },
            cancellationToken);
        await SendRosterAsync(room, cancellationToken);
        await SendNetworkStateAsync(room, cancellationToken);
        return true;
    }

    private async Task<bool> ResumeClientAsync(
        ControlConnection control,
        JsonElement request,
        CancellationToken cancellationToken)
    {
        ClientSession? client;
        Room? room;
        lock (_gate)
        {
            if (!RelayWire.TryParseToken(ReadString(request, "clientToken"), RelayWire.TokenBytes, out byte[] token) ||
                !_clientsByToken.TryGetValue(RelayWire.TokenText(token), out client))
            {
                client = null;
                room = null;
            }
            else
            {
                client.Control = control;
                room = _roomsByToken.Values.FirstOrDefault(
                    candidate => candidate.Clients.Contains(client));
                if (room != null)
                {
                    TouchRejoinReservationLocked(room, client);
                }
                else
                {
                    client.LastSeen = DateTime.UtcNow;
                }
            }
        }

        if (client == null || room == null)
        {
            await SendErrorAsync(control, "房间已关闭或连接宽限期已结束", cancellationToken);
            return false;
        }

        await control.SendAsync(
            new JsonObject { ["ok"] = true, ["action"] = "resume_client", ["protocol"] = ProtocolVersion },
            cancellationToken);
        await SendRosterAsync(room, cancellationToken);
        await SendNetworkStateAsync(room, cancellationToken);
        return true;
    }

    private async Task<bool> SetStartedAsync(
        ControlConnection control,
        JsonElement request,
        CancellationToken cancellationToken)
    {
        Room? room = FindRoomByHostToken(ReadString(request, "hostToken"));
        if (room == null)
        {
            await SendErrorAsync(control, "房主会话不存在", cancellationToken);
            return false;
        }

        bool started = ReadBool(request, "started");
        lock (_gate)
        {
            room.Started = started;
        }

        await control.SendAsync(
            new JsonObject { ["ok"] = true, ["action"] = "set_started" },
            cancellationToken);
        await BroadcastEventAsync(
            room,
            new JsonObject
            {
                ["event"] = "room_state",
                ["started"] = started
            },
            cancellationToken);
        return true;
    }

    private async Task<bool> LeaveRoomAsync(
        ControlConnection control,
        JsonElement request,
        CancellationToken cancellationToken)
    {
        ClientSession? leavingClient = null;
        RejoinReservation? reservation = null;
        bool revokeRejoin = ReadBool(request, "revokeRejoin");
        if (RelayWire.TryParseToken(ReadString(request, "clientToken"), RelayWire.TokenBytes, out byte[] token))
        {
            string tokenText = RelayWire.TokenText(token);
            Room? room;
            lock (_gate)
            {
                if (_clientsByToken.TryGetValue(tokenText, out ClientSession? client))
                {
                    leavingClient = client;
                    room = _roomsByToken.Values.FirstOrDefault(candidate => candidate.Clients.Contains(client));
                    if (room != null)
                    {
                        room.Clients.Remove(client);
                        reservation = room.RejoinReservations.FirstOrDefault(
                            candidate => candidate.NetId == client.NetId);
                        if (revokeRejoin)
                        {
                            room.RejoinReservations.RemoveAll(
                                candidate => candidate.NetId == client.NetId);
                        }
                        else if (reservation != null)
                        {
                            reservation.ExpiresAt = DateTime.UtcNow.AddSeconds(
                                _config.RejoinReservationSeconds);
                        }
                        RecalculatePauseLocked(room);
                    }
                    else
                    {
                        room = null;
                    }

                    _clientsByToken.Remove(tokenText);
                }
                else
                {
                    room = null;
                }
            }

            if (room != null && leavingClient != null)
            {
                await BroadcastEventAsync(
                    room,
                    new JsonObject
                    {
                        ["event"] = "client_left",
                        ["netId"] = leavingClient.NetId.ToString(),
                        ["name"] = leavingClient.Name
                    },
                    cancellationToken,
                    includeClients: false);
                await BroadcastEventAsync(
                    room,
                    new JsonObject { ["event"] = "roster", ["players"] = BuildRoster(room) },
                    cancellationToken);
                await SendNetworkStateAsync(room, cancellationToken);
            }
        }

        await control.SendAsync(
            new JsonObject { ["ok"] = true, ["action"] = "leave_room" },
            cancellationToken);
        return false;
    }

    private async Task<bool> CloseRoomAsync(
        ControlConnection control,
        JsonElement request,
        CancellationToken cancellationToken)
    {
        Room? room = FindRoomByHostToken(ReadString(request, "hostToken"));
        if (room == null)
        {
            await control.SendAsync(
                new JsonObject { ["ok"] = true, ["action"] = "close_room" },
                cancellationToken);
            return false;
        }

        JsonObject closed = new()
        {
            ["event"] = "room_closed",
            ["reason"] = "房主已退出联机"
        };
        await BroadcastEventAsync(room, closed, cancellationToken);
        RemoveRoomLocked(room);
        Console.WriteLine($"关闭房间：{room.RoomName} ({room.RoomId})");
        await control.SendAsync(
            new JsonObject { ["ok"] = true, ["action"] = "close_room" },
            cancellationToken);
        return false;
    }

    private async Task UdpLoopAsync(CancellationToken cancellationToken)
    {
        while (!cancellationToken.IsCancellationRequested)
        {
            UdpReceiveResult received;
            try
            {
                received = await _udp.ReceiveAsync(cancellationToken);
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch (ObjectDisposedException)
            {
                break;
            }
            catch (SocketException error) when (
                error.SocketErrorCode is SocketError.ConnectionReset or
                    SocketError.ConnectionRefused)
            {
                await Task.Delay(20, cancellationToken);
                continue;
            }
            catch (Exception error)
            {
                Console.WriteLine($"UDP 接收失败：{error.Message}");
                continue;
            }

            if (!RelayWire.TryParse(received.Buffer, out RelayPacket packet))
            {
                continue;
            }

            try
            {
                await HandleUdpPacketAsync(packet, received.RemoteEndPoint, cancellationToken);
            }
            catch (Exception error)
            {
                Console.WriteLine($"UDP 转发失败：{error.Message}");
            }
        }
    }

    private async Task HandleUdpPacketAsync(
        RelayPacket packet,
        IPEndPoint remote,
        CancellationToken cancellationToken)
    {
        switch (packet.Type)
        {
            case RelayPacketType.ClientProbe:
            {
                byte[] reply = RelayWire.Probe(RelayPacketType.ServerProbe, packet.Payload);
                await _udp.SendAsync(reply, remote, cancellationToken);
                break;
            }

            case RelayPacketType.HostRegister:
            case RelayPacketType.HostHeartbeat:
            {
                Room? room;
                bool endpointBecameAvailable = false;
                lock (_gate)
                {
                    string roomId = RelayWire.TokenText(packet.RoomToken);
                    _roomsByToken.TryGetValue(roomId, out room);
                    if (room == null || !packet.Payload.SequenceEqual(room.HostToken))
                    {
                        room = null;
                    }
                    else
                    {
                        bool wasMissing = room.HostEndpoint == null;
                        endpointBecameAvailable = wasMissing;
                        room.HostEndpoint = remote;
                        room.HostLastSeen = DateTime.UtcNow;
                        RecalculatePauseLocked(room);
                        if (wasMissing)
                        {
                            Console.WriteLine($"房主中转已连接：{room.RoomName} <- {remote}");
                        }
                    }
                }

                if (room != null && endpointBecameAvailable)
                {
                    await BroadcastEventAsync(
                        room,
                        new JsonObject { ["event"] = "roster", ["players"] = BuildRoster(room) },
                        cancellationToken);
                }
                break;
            }

            case RelayPacketType.ClientData:
            case RelayPacketType.ClientHeartbeat:
            {
                Room? room = null;
                ClientSession? client = null;
                lock (_gate)
                {
                    string tokenText = RelayWire.TokenText(packet.Token);
                    if (_clientsByToken.TryGetValue(tokenText, out client))
                    {
                        room = _roomsByToken.Values.FirstOrDefault(candidate => candidate.Clients.Contains(client));
                        if (room != null)
                        {
                            client.Endpoint = remote;
                            TouchRejoinReservationLocked(room, client);
                            RecalculatePauseLocked(room);
                        }
                    }
                }

                if (client != null && room != null)
                {
                    if (packet.Type == RelayPacketType.ClientData && room.HostEndpoint != null)
                    {
                        byte[] outgoing = RelayWire.ServerHostData(client.ClientId, packet.Payload);
                        await _udp.SendAsync(outgoing, room.HostEndpoint, cancellationToken);
                    }
                    else if (packet.Type == RelayPacketType.ClientHeartbeat)
                    {
                        byte[] heartbeat = RelayWire.ServerClientHeartbeat(client.Token);
                        await _udp.SendAsync(heartbeat, remote, cancellationToken);
                        if (room.HostEndpoint != null)
                        {
                            byte[] alive = RelayWire.ServerHostClientAlive(client.ClientId);
                            await _udp.SendAsync(alive, room.HostEndpoint, cancellationToken);
                        }
                    }
                }
                break;
            }

            case RelayPacketType.HostData:
            {
                ClientSession? client = null;
                Room? room = null;
                IPEndPoint? clientEndpoint = null;
                lock (_gate)
                {
                    room = _roomsByToken.Values.FirstOrDefault(
                        candidate => candidate.HostEndpoint?.Equals(remote) == true);
                    if (room != null)
                    {
                        room.HostLastSeen = DateTime.UtcNow;
                        client = room.Clients.FirstOrDefault(candidate => candidate.ClientId == packet.ClientId);
                        clientEndpoint = client?.Endpoint;
                    }
                }

                if (room != null && client != null && clientEndpoint != null)
                {
                    lock (_gate)
                    {
                        TouchRejoinReservationLocked(room, client);
                    }
                    byte[] outgoing = RelayWire.ServerClientData(client.Token, packet.Payload);
                    await _udp.SendAsync(outgoing, clientEndpoint, cancellationToken);
                }
                break;
            }

            case RelayPacketType.ControlRequest:
                await HandleUdpControlRequestAsync(packet, remote, cancellationToken);
                break;
        }
    }

    private async Task HandleUdpControlRequestAsync(
        RelayPacket packet,
        IPEndPoint remote,
        CancellationToken cancellationToken)
    {
        JsonDocument document;
        try
        {
            document = JsonDocument.Parse(packet.Payload);
        }
        catch
        {
            await SendControlResponseAsync(
                packet.ClientId,
                remote,
                new JsonObject { ["ok"] = false, ["error"] = "请求不是有效 JSON" },
                cancellationToken);
            return;
        }

        using (document)
        {
            JsonElement request = document.RootElement;
            string action = ReadString(request, "action");
            try
            {
                JsonObject response = action switch
                {
                    "ping" => BuildPingResponse(),
                    "list_rooms" => new JsonObject
                    {
                        ["ok"] = true,
                        ["action"] = action,
                        ["protocol"] = ProtocolVersion,
                        ["rooms"] = BuildRoomList()
                    },
                    "create_room" => CreateRoomUdp(request, remote),
                    "join_room" => JoinRoomUdp(request, remote),
                    "resume_host" => ResumeHostUdp(request, remote),
                    "resume_client" => ResumeClientUdp(request, remote),
                    "set_started" => SetStartedUdp(request),
                    "leave_room" => LeaveRoomUdp(request),
                    "close_room" => CloseRoomUdp(request),
                    _ => new JsonObject { ["ok"] = false, ["error"] = "未知操作" }
                };
                response["requestId"] = packet.ClientId;
                await SendControlResponseAsync(
                    packet.ClientId,
                    remote,
                    response,
                    cancellationToken);
            }
            catch (Exception error)
            {
                Console.WriteLine($"UDP 控制请求失败 action={action}: {error}");
                await SendControlResponseAsync(
                    packet.ClientId,
                    remote,
                    new JsonObject { ["ok"] = false, ["error"] = "服务器内部错误" },
                    cancellationToken);
            }
        }
    }

    private static JsonObject BuildPingResponse() => new()
    {
        ["ok"] = true,
        ["action"] = "ping",
        ["protocol"] = ProtocolVersion,
        ["transport"] = "udp"
    };

    private JsonObject CreateRoomUdp(JsonElement request, IPEndPoint remote)
    {
        if (ReadInt(request, "protocol", 0) != ProtocolVersion)
        {
            return new JsonObject { ["ok"] = false, ["error"] = "模组连接协议不一致" };
        }

        string nickname = SanitizeName(ReadString(request, "nickname"));
        string modVersion = ReadString(request, "modVersion");
        Room? room;
        lock (_gate)
        {
            if (_roomsByToken.Count >= _config.MaxRooms)
            {
                room = null;
            }
            else
            {
                byte[] roomToken = RelayWire.NewToken(RelayWire.TokenBytes);
                byte[] hostToken = RelayWire.NewToken(RelayWire.HostTokenBytes);
                string roomId = RelayWire.TokenText(roomToken);
                string roomName = SanitizeName(ReadString(request, "roomName"));
                if (string.IsNullOrWhiteSpace(roomName))
                {
                    roomName = $"{nickname}的房间";
                }
                room = new Room
                {
                    RoomId = roomId,
                    RoomToken = roomToken,
                    HostToken = hostToken,
                    RoomName = roomName,
                    HostName = nickname,
                    HostNetId = 1,
                    MaxPlayers = Math.Clamp(ReadInt(request, "maxPlayers", 4), 2, 8),
                    ModVersion = modVersion,
                    SavedSlots = ParseSavedSlots(request),
                    CreatedAt = DateTime.UtcNow,
                    HostLastSeen = DateTime.UtcNow,
                    HostEndpoint = remote
                };
                _roomsByToken[roomId] = room;
            }
        }

        if (room == null)
        {
            return new JsonObject { ["ok"] = false, ["error"] = "服务器房间数量已达上限" };
        }

        Console.WriteLine($"创建房间(UDP)：{room.RoomName} / {room.HostName} ({room.RoomId}) <- {remote}");
        return new JsonObject
        {
            ["ok"] = true,
            ["action"] = "create_room",
            ["protocol"] = ProtocolVersion,
            ["roomId"] = room.RoomId,
            ["hostToken"] = RelayWire.TokenText(room.HostToken),
            ["roomName"] = room.RoomName,
            ["graceSeconds"] = _config.GraceSeconds
        };
    }

    private JsonObject JoinRoomUdp(JsonElement request, IPEndPoint remote)
    {
        if (ReadInt(request, "protocol", 0) != ProtocolVersion)
        {
            return new JsonObject { ["ok"] = false, ["error"] = "模组连接协议不一致" };
        }
        if (!ulong.TryParse(ReadString(request, "netId"), out ulong netId) || netId <= 1)
        {
            return new JsonObject { ["ok"] = false, ["error"] = "玩家网络标识无效" };
        }

        string modVersion = ReadString(request, "modVersion");
        string roomId = ReadString(request, "roomId");
        string nickname = SanitizeName(ReadString(request, "nickname"));
        Room? room;
        ClientSession? client = null;
        string? rejoinTokenText = null;
        lock (_gate)
        {
            _roomsByToken.TryGetValue(roomId, out room);
            if (room != null &&
                !room.Started &&
                room.HostEndpoint != null &&
                string.Equals(room.ModVersion, modVersion, StringComparison.Ordinal) &&
                room.Clients.Count + 1 < room.MaxPlayers &&
                room.Clients.All(existing => existing.NetId != netId))
            {
                (string newRejoinToken, byte[] rejoinHash) = NewRejoinCredential();
                byte[] token = RelayWire.NewToken(RelayWire.TokenBytes);
                client = new ClientSession
                {
                    ClientId = room.NextClientId++,
                    Token = token,
                    NetId = netId,
                    Name = nickname,
                    RejoinTokenHash = rejoinHash,
                    JoinedAt = DateTime.UtcNow,
                    LastSeen = DateTime.UtcNow,
                    Endpoint = remote
                };
                room.Clients.Add(client);
                _clientsByToken[RelayWire.TokenText(token)] = client;
                UpdateRejoinReservationLocked(room, client, newRejoinToken, rejoinHash);
                rejoinTokenText = newRejoinToken;
            }
        }

        if (room == null || client == null)
        {
            return new JsonObject { ["ok"] = false, ["error"] = "房间已关闭、已开始、已满或版本不一致" };
        }

        Console.WriteLine($"玩家加入(UDP)：{client.Name} -> {room.RoomName} ({room.RoomId}) <- {remote}");
        return new JsonObject
        {
            ["ok"] = true,
            ["action"] = "join_room",
            ["protocol"] = ProtocolVersion,
            ["clientToken"] = RelayWire.TokenText(client.Token),
            ["roomId"] = room.RoomId,
            ["roomName"] = room.RoomName,
            ["hostName"] = room.HostName,
            ["graceSeconds"] = _config.GraceSeconds,
            ["rejoinToken"] = rejoinTokenText,
            ["rejoinReservationSeconds"] = _config.RejoinReservationSeconds
        };
    }

    private JsonObject ResumeHostUdp(JsonElement request, IPEndPoint remote)
    {
        Room? room;
        lock (_gate)
        {
            _roomsByToken.TryGetValue(ReadString(request, "roomId"), out room);
            if (room == null ||
                !RelayWire.TryParseToken(ReadString(request, "hostToken"), RelayWire.HostTokenBytes, out byte[] token) ||
                !token.SequenceEqual(room.HostToken))
            {
                room = null;
            }
            else
            {
                room.HostEndpoint = remote;
                room.HostLastSeen = DateTime.UtcNow;
            }
        }
        return room == null
            ? new JsonObject { ["ok"] = false, ["error"] = "房间已关闭" }
            : new JsonObject { ["ok"] = true, ["action"] = "resume_host" };
    }

    private JsonObject ResumeClientUdp(JsonElement request, IPEndPoint remote)
    {
        ClientSession? client;
        lock (_gate)
        {
            _clientsByToken.TryGetValue(ReadString(request, "clientToken"), out client);
            if (client != null)
            {
                client.Endpoint = remote;
                Room? room = _roomsByToken.Values.FirstOrDefault(
                    candidate => candidate.Clients.Contains(client));
                if (room != null)
                {
                    TouchRejoinReservationLocked(room, client);
                }
                else
                {
                    client.LastSeen = DateTime.UtcNow;
                }
            }
        }
        return client == null
            ? new JsonObject { ["ok"] = false, ["error"] = "房间已关闭或宽限期已结束" }
            : new JsonObject { ["ok"] = true, ["action"] = "resume_client" };
    }

    private JsonObject SetStartedUdp(JsonElement request)
    {
        Room? room = FindRoomByHostToken(ReadString(request, "hostToken"));
        if (room == null)
        {
            return new JsonObject { ["ok"] = false, ["error"] = "房主会话不存在" };
        }
        lock (_gate)
        {
            room.Started = ReadBool(request, "started");
        }
        _ = SendEventUdpSafeAsync(
            room,
            new JsonObject { ["event"] = "room_state", ["started"] = room.Started });
        return new JsonObject { ["ok"] = true, ["action"] = "set_started" };
    }

    private JsonObject LeaveRoomUdp(JsonElement request)
    {
        ClientSession? client;
        Room? room;
        lock (_gate)
        {
            _clientsByToken.TryGetValue(ReadString(request, "clientToken"), out client);
            room = client == null
                ? null
                : _roomsByToken.Values.FirstOrDefault(candidate => candidate.Clients.Contains(client));
            if (client != null)
            {
                room?.Clients.Remove(client);
                _clientsByToken.Remove(ReadString(request, "clientToken"));
                if (room != null)
                {
                    RecalculatePauseLocked(room);
                }
            }
        }
        if (room != null && client != null)
        {
            _ = SendEventUdpSafeAsync(
                room,
                new JsonObject
                {
                    ["event"] = "client_left",
                    ["netId"] = client.NetId.ToString(),
                    ["name"] = client.Name
                });
            _ = SendEventUdpSafeAsync(
                room,
                new JsonObject { ["event"] = "roster", ["players"] = BuildRoster(room) });
        }
        return new JsonObject { ["ok"] = true, ["action"] = "leave_room" };
    }

    private JsonObject CloseRoomUdp(JsonElement request)
    {
        Room? room = FindRoomByHostToken(ReadString(request, "hostToken"));
        if (room != null)
        {
            _ = SendEventUdpSafeAsync(
                room,
                new JsonObject { ["event"] = "room_closed", ["reason"] = "房主已退出联机" });
            RemoveRoomLocked(room);
            Console.WriteLine($"关闭房间(UDP)：{room.RoomName} ({room.RoomId})");
        }
        return new JsonObject { ["ok"] = true, ["action"] = "close_room" };
    }

    private async Task SendControlResponseAsync(
        uint requestId,
        IPEndPoint remote,
        JsonObject response,
        CancellationToken cancellationToken)
    {
        byte[] packet = RelayWire.ControlResponse(
            requestId,
            response.ToJsonString(new JsonSerializerOptions
            {
                Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping
            }));
        await SendUdpSafeAsync(packet, remote, cancellationToken);
    }

    private async Task SendUdpSafeAsync(
        byte[] packet,
        IPEndPoint endpoint,
        CancellationToken cancellationToken)
    {
        await _udpSendLock.WaitAsync(cancellationToken);
        try
        {
            await _udp.SendAsync(packet, endpoint, cancellationToken);
        }
        finally
        {
            _udpSendLock.Release();
        }
    }

    private async Task SendEventUdpSafeAsync(Room room, JsonObject eventNode)
    {
        byte[] packet = RelayWire.ControlEvent(
            eventNode.ToJsonString(new JsonSerializerOptions
            {
                Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping
            }));
        List<IPEndPoint> endpoints = new();
        lock (_gate)
        {
            if (room.HostEndpoint != null && _roomsByToken.ContainsKey(room.RoomId))
            {
                endpoints.Add(room.HostEndpoint);
            }
            endpoints.AddRange(
                room.Clients
                    .Where(client => client.Endpoint != null)
                    .Select(client => client.Endpoint!));
        }
        foreach (IPEndPoint endpoint in endpoints)
        {
            for (int copy = 0; copy < 2; copy++)
            {
                try
                {
                    await SendUdpSafeAsync(packet, endpoint, _cts.Token);
                    await Task.Delay(15);
                }
                catch
                {
                }
            }
        }
    }

    private async Task StateLoopAsync(CancellationToken cancellationToken)
    {
        while (!cancellationToken.IsCancellationRequested)
        {
            try
            {
                await Task.Delay(250, cancellationToken);
                List<Task> sends = new();
                lock (_gate)
                {
                    DateTime now = DateTime.UtcNow;
                    foreach (Room room in _roomsByToken.Values.ToList())
                    {
                        if (!_roomsByToken.ContainsKey(room.RoomId))
                        {
                            continue;
                        }

                        bool hostExpired = (now - room.HostLastSeen).TotalSeconds > _config.GraceSeconds;
                        if (hostExpired)
                        {
                            JsonObject closed = new()
                            {
                                ["event"] = "room_closed",
                                ["reason"] = "房主连接超时，房间已关闭"
                            };
                            QueueEventLocked(room, closed, sends);
                            RemoveRoomLocked(room);
                            Console.WriteLine($"房主超时，关闭房间：{room.RoomName} ({room.RoomId})");
                            continue;
                        }

                        foreach (ClientSession client in room.Clients.ToList())
                        {
                            if ((now - client.LastSeen).TotalSeconds <= _config.GraceSeconds)
                            {
                                continue;
                            }

                            room.Clients.Remove(client);
                            _clientsByToken.Remove(RelayWire.TokenText(client.Token));
                            RejoinReservation? reservation = room.RejoinReservations.FirstOrDefault(
                                candidate => candidate.NetId == client.NetId);
                            if (reservation != null)
                            {
                                reservation.ExpiresAt = now.AddSeconds(
                                    _config.RejoinReservationSeconds);
                            }
                            QueueEventLocked(
                                room,
                                new JsonObject
                                {
                                    ["event"] = "client_expired",
                                    ["netId"] = client.NetId.ToString(),
                                    ["name"] = client.Name
                                },
                                sends,
                                includeClients: false);
                            Console.WriteLine($"玩家超时移除：{client.Name} / {room.RoomName}");
                        }

                        room.RejoinReservations.RemoveAll(reservation =>
                            reservation.ExpiresAt <= now &&
                            room.Clients.All(client =>
                                client.NetId != reservation.NetId));
                        RecalculatePauseLocked(room);
                        if (!room.Paused && room.HostEndpoint == null)
                        {
                            room.Paused = true;
                            room.PauseStartedAt ??= now;
                        }
                    }

                    foreach (Room room in _roomsByToken.Values)
                    {
                        if (room.StateEventPending ||
                            (room.Paused &&
                             (now - room.LastPauseBroadcast).TotalMilliseconds >= 1000))
                        {
                            QueueNetworkStateLocked(room, sends);
                        }
                    }
                }

                await Task.WhenAll(sends);
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch (Exception error)
            {
                Console.WriteLine($"状态检查失败：{error.Message}");
            }
        }
    }

    private void RecalculatePauseLocked(Room room)
    {
        DateTime now = DateTime.UtcNow;
        bool hostIssue = room.HostEndpoint == null
            ? (now - room.CreatedAt).TotalMilliseconds > 5000
            : (now - room.HostLastSeen).TotalMilliseconds > _config.DegradedAfterMilliseconds;
        bool clientIssue = room.Clients.Any(
            client => (now - client.LastSeen).TotalMilliseconds > _config.DegradedAfterMilliseconds);
        bool shouldPause = hostIssue || clientIssue;

        if (shouldPause && !room.Paused)
        {
            room.Paused = true;
            room.PauseStartedAt = now;
            room.LastPauseBroadcast = DateTime.MinValue;
            room.StateEventPending = true;
        }
        else if (!shouldPause && room.Paused)
        {
            room.Paused = false;
            room.PauseStartedAt = null;
            room.LastPauseBroadcast = DateTime.MinValue;
            room.StateEventPending = true;
        }
    }

    private void QueueNetworkStateLocked(Room room, List<Task> sends)
    {
        DateTime now = DateTime.UtcNow;
        room.LastPauseBroadcast = now;
        room.StateEventPending = false;
        int remaining = room.PauseStartedAt.HasValue
            ? Math.Max(0, _config.GraceSeconds - (int)(now - room.PauseStartedAt.Value).TotalSeconds)
            : _config.GraceSeconds;
        JsonObject state = new()
        {
            ["event"] = "network_state",
            ["paused"] = room.Paused,
            ["reason"] = room.Paused ? "正在等待玩家恢复连接" : "连接已恢复",
            ["remainingSeconds"] = remaining
        };
        QueueEventLocked(room, state, sends);
    }

    private async Task SendNetworkStateAsync(Room room, CancellationToken cancellationToken)
    {
        List<Task> sends;
        lock (_gate)
        {
            RecalculatePauseLocked(room);
            sends = new List<Task>();
            QueueNetworkStateLocked(room, sends);
        }
        await Task.WhenAll(sends);
    }

    private async Task SendRosterAsync(Room room, CancellationToken cancellationToken)
    {
        JsonObject roster = new()
        {
            ["event"] = "roster",
            ["players"] = BuildRoster(room)
        };
        await BroadcastEventAsync(room, roster, cancellationToken);
    }

    private async Task BroadcastEventAsync(
        Room room,
        JsonObject eventNode,
        CancellationToken cancellationToken,
        bool includeClients = true)
    {
        List<Task> sends = new();
        lock (_gate)
        {
            QueueEventLocked(room, eventNode, sends, includeClients);
        }
        await Task.WhenAll(sends);
    }

    private void QueueEventLocked(
        Room room,
        JsonObject eventNode,
        List<Task> sends,
        bool includeClients = true,
        bool includeHost = true)
    {
        _ = SendEventUdpSafeAsync(room, eventNode);
        if (includeHost && room.HostControl != null)
        {
            sends.Add(SafeSendAsync(room.HostControl, eventNode));
        }

        if (!includeClients)
        {
            return;
        }

        foreach (ClientSession client in room.Clients)
        {
            if (client.Control != null)
            {
                sends.Add(SafeSendAsync(client.Control, eventNode));
            }
        }
    }

    private async Task SafeSendAsync(ControlConnection connection, JsonObject node)
    {
        try
        {
            await connection.SendAsync(node, _cts.Token);
        }
        catch
        {
        }
    }

    private JsonArray BuildRoomList(JsonElement? request = null)
    {
        JsonArray rooms = new();
        lock (_gate)
        {
            DateTime now = DateTime.UtcNow;
            foreach (Room room in _roomsByToken.Values
                         .OrderByDescending(candidate => candidate.CreatedAt))
            {
                bool hostOnline = room.HostEndpoint != null &&
                    (now - room.HostLastSeen).TotalMilliseconds <= _config.DegradedAfterMilliseconds;
                bool joinable = !room.Started &&
                    hostOnline &&
                    room.Clients.Count + 1 < room.MaxPlayers &&
                    (now - room.CreatedAt).TotalSeconds > 0;
                RejoinReservation? authorizedReservation = FindAuthorizedRejoinLocked(
                    room,
                    request,
                    now);
                bool rejoinable = hostOnline && authorizedReservation != null;
                if (room.Started && !rejoinable)
                {
                    continue;
                }

                rooms.Add(new JsonObject
                {
                    ["roomId"] = room.RoomId,
                    ["roomName"] = room.RoomName,
                    ["hostName"] = room.HostName,
                    ["started"] = room.Started,
                    ["paused"] = room.Paused,
                    ["playerCount"] = room.Clients.Count + 1,
                    ["maxPlayers"] = room.MaxPlayers,
                    ["modVersion"] = room.ModVersion,
                    ["joinable"] = joinable,
                    ["rejoinable"] = rejoinable,
                    ["rejoinExpiresAt"] = authorizedReservation?.ExpiresAt
                        .ToString("O", System.Globalization.CultureInfo.InvariantCulture),
                    ["reservedPlayers"] = room.RejoinReservations.Count,
                    ["players"] = BuildRoster(room)
                    ,
                    ["savedSlots"] = BuildSavedSlots(room)
                });
            }
        }
        return rooms;
    }

    private JsonArray BuildRoster(Room room)
    {
        JsonArray players = new()
        {
            new JsonObject
            {
                ["netId"] = room.HostNetId.ToString(),
                ["name"] = room.HostName
            }
        };
        foreach (ClientSession client in room.Clients)
        {
            players.Add(new JsonObject
            {
                ["netId"] = client.NetId.ToString(),
                ["name"] = client.Name
            });
        }
        return players;
    }

    private static List<SavedSlot> ParseSavedSlots(JsonElement request)
    {
        List<SavedSlot> slots = new();
        if (!request.TryGetProperty("savedSlots", out JsonElement array) ||
            array.ValueKind != JsonValueKind.Array)
        {
            return slots;
        }
        foreach (JsonElement slot in array.EnumerateArray())
        {
            if (!ulong.TryParse(ReadString(slot, "netId"), out ulong netId))
            {
                continue;
            }
            slots.Add(new SavedSlot(
                netId,
                SanitizeName(ReadString(slot, "name")),
                SanitizeName(ReadString(slot, "character")),
                ReadBool(slot, "isHost")));
        }
        return slots
            .GroupBy(slot => slot.NetId)
            .Select(group => group.First())
            .Take(8)
            .ToList();
    }

    private static JsonArray BuildSavedSlots(Room room)
    {
        JsonArray slots = new();
        foreach (SavedSlot slot in room.SavedSlots)
        {
            slots.Add(new JsonObject
            {
                ["netId"] = slot.NetId.ToString(),
                ["name"] = slot.Name,
                ["character"] = slot.Character,
                ["isHost"] = slot.IsHost
            });
        }
        return slots;
    }

    private Room? FindRoomByHostToken(string hostTokenText)
    {
        lock (_gate)
        {
            if (!RelayWire.TryParseToken(hostTokenText, RelayWire.HostTokenBytes, out byte[] token))
            {
                return null;
            }
            return _roomsByToken.Values.FirstOrDefault(room => room.HostToken.SequenceEqual(token));
        }
    }

    private static (string Text, byte[] Hash) NewRejoinCredential()
    {
        byte[] token = RelayWire.NewToken(RelayWire.HostTokenBytes);
        return (RelayWire.TokenText(token), SHA256.HashData(token));
    }

    private void UpdateRejoinReservationLocked(
        Room room,
        ClientSession client,
        string tokenText,
        byte[] tokenHash)
    {
        if (!RelayWire.TryParseToken(tokenText, RelayWire.HostTokenBytes, out byte[] _))
        {
            throw new InvalidOperationException("Generated rejoin token is invalid.");
        }

        DateTime expiresAt = DateTime.UtcNow.AddSeconds(_config.RejoinReservationSeconds);
        RejoinReservation? reservation = room.RejoinReservations.FirstOrDefault(
            candidate => candidate.NetId == client.NetId);
        if (reservation == null)
        {
            room.RejoinReservations.Add(new RejoinReservation
            {
                NetId = client.NetId,
                Name = client.Name,
                TokenHash = tokenHash,
                ExpiresAt = expiresAt
            });
            return;
        }

        room.RejoinReservations.Remove(reservation);
        room.RejoinReservations.Add(new RejoinReservation
        {
            NetId = client.NetId,
            Name = client.Name,
            TokenHash = tokenHash,
            ExpiresAt = expiresAt
        });
    }

    private void TouchRejoinReservationLocked(Room room, ClientSession client)
    {
        DateTime now = DateTime.UtcNow;
        client.LastSeen = now;
        RejoinReservation? reservation = room.RejoinReservations.FirstOrDefault(
            candidate => candidate.NetId == client.NetId);
        if (reservation == null)
        {
            room.RejoinReservations.Add(new RejoinReservation
            {
                NetId = client.NetId,
                Name = client.Name,
                TokenHash = client.RejoinTokenHash,
                ExpiresAt = now.AddSeconds(_config.RejoinReservationSeconds)
            });
            return;
        }
        reservation.ExpiresAt = now.AddSeconds(_config.RejoinReservationSeconds);
    }

    private static bool TryAuthorizeRejoinLocked(
        Room room,
        ulong netId,
        string tokenText,
        out RejoinReservation? reservation)
    {
        reservation = null;
        if (!RelayWire.TryParseToken(
                tokenText,
                RelayWire.HostTokenBytes,
                out byte[] token))
        {
            return false;
        }

        byte[] hash = SHA256.HashData(token);
        DateTime now = DateTime.UtcNow;
        reservation = room.RejoinReservations.FirstOrDefault(candidate =>
            candidate.NetId == netId &&
            candidate.ExpiresAt > now &&
            CryptographicOperations.FixedTimeEquals(candidate.TokenHash, hash));
        return reservation != null;
    }

    private RejoinReservation? FindAuthorizedRejoinLocked(
        Room room,
        JsonElement? request,
        DateTime now)
    {
        if (!request.HasValue ||
            !request.Value.TryGetProperty("rejoinClaims", out JsonElement claims) ||
            claims.ValueKind != JsonValueKind.Array)
        {
            return null;
        }

        int checkedClaims = 0;
        foreach (JsonElement claim in claims.EnumerateArray())
        {
            if (++checkedClaims > 32)
            {
                break;
            }
            if (!string.Equals(
                    ReadString(claim, "roomId"),
                    room.RoomId,
                    StringComparison.Ordinal) ||
                !ulong.TryParse(ReadString(claim, "netId"), out ulong netId) ||
                !TryAuthorizeRejoinLocked(
                    room,
                    netId,
                    ReadString(claim, "rejoinToken"),
                    out RejoinReservation? reservation) ||
                reservation == null ||
                reservation.ExpiresAt <= now)
            {
                continue;
            }
            return reservation;
        }
        return null;
    }

    private void RemoveRoomLocked(Room room)
    {
        _roomsByToken.Remove(room.RoomId);
        room.RejoinReservations.Clear();
        foreach (ClientSession client in room.Clients)
        {
            _clientsByToken.Remove(RelayWire.TokenText(client.Token));
        }
    }

    private async Task SendErrorAsync(
        ControlConnection control,
        string message,
        CancellationToken cancellationToken,
        string? code = null)
    {
        JsonObject response = new()
        {
            ["ok"] = false,
            ["error"] = message
        };
        if (!string.IsNullOrWhiteSpace(code))
        {
            response["errorCode"] = code;
        }
        await control.SendAsync(response, cancellationToken);
    }

    private static string ReadString(JsonElement request, string property)
    {
        return request.TryGetProperty(property, out JsonElement value) &&
               value.ValueKind == JsonValueKind.String
            ? value.GetString()?.Trim() ?? string.Empty
            : string.Empty;
    }

    private static int ReadInt(JsonElement request, string property, int fallback)
    {
        if (!request.TryGetProperty(property, out JsonElement value))
        {
            return fallback;
        }
        if (value.ValueKind == JsonValueKind.Number && value.TryGetInt32(out int number))
        {
            return number;
        }
        return int.TryParse(value.GetString(), out number) ? number : fallback;
    }

    private static bool ReadBool(JsonElement request, string property)
    {
        if (!request.TryGetProperty(property, out JsonElement value))
        {
            return false;
        }
        return value.ValueKind == JsonValueKind.True ||
               (value.ValueKind == JsonValueKind.String &&
                bool.TryParse(value.GetString(), out bool result) &&
                result);
    }

    private static string SanitizeName(string value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return string.Empty;
        }
        string sanitized = string.Join(
            " ",
            value.Trim()
                .Split(new[] { '\r', '\n', '\t' }, StringSplitOptions.RemoveEmptyEntries));
        return sanitized.Length <= 32 ? sanitized : sanitized[..32];
    }

    private static async Task BestEffortAsync(Task task)
    {
        try
        {
            await task;
        }
        catch
        {
        }
    }
}

