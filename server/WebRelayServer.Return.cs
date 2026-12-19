using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Sts2RelayServer;

internal sealed partial class WebRelayServer
{
    private sealed record ReturnRun(
        string Key, long StartTime, ulong[] Players, string HostToken, bool Ended,
        bool? FeaturesMatched = null);

    private readonly string _returnPath;
    private readonly Dictionary<string, ReturnRun> _returnRuns;
    private static string PlayerReturnKey(string key, ulong netId) =>
        Convert.ToHexString(HMACSHA256.HashData(
            Encoding.UTF8.GetBytes(key), Encoding.UTF8.GetBytes(netId.ToString(
                System.Globalization.CultureInfo.InvariantCulture))));

    private static bool MatchesReturnKey(string supplied, string expected) =>
        CryptographicOperations.FixedTimeEquals(
            Encoding.UTF8.GetBytes(supplied), Encoding.UTF8.GetBytes(expected));

    private void SaveReturnRun(string roomId, ReturnRun next)
    {
        Dictionary<string, ReturnRun> snapshot = new(_returnRuns) { [roomId] = next };
        string temporary = _returnPath + ".tmp";
        File.WriteAllText(temporary, JsonSerializer.Serialize(snapshot));
        File.Move(temporary, _returnPath, overwrite: true);
        _returnRuns[roomId] = next;
    }

    private JsonObject UpdateReturnRun(JsonObject request, string action)
    {
        string id = ReadString(request, "roomId");
        string token = ReadString(request, "hostToken");
        lock (_gate)
        {
            _roomsById.TryGetValue(id, out Room? room);
            _returnRuns.TryGetValue(id, out ReturnRun? run);
            if (action == "finish_return_run")
            {
                if (run == null)
                {
                    return Error("服务器没有原房间记录", "return_missing");
                }
                string abandonKey = ReadString(request, "abandonHostKey");
                if (abandonKey.Length > 0 && !run.Ended &&
                    MatchesReturnKey(abandonKey, run.Key) &&
                    ReadString(request, "startTime") == run.StartTime.ToString())
                {
                    if (room?.HostData != null)
                    {
                        return Error("房间仍在使用中", "return_in_use");
                    }
                }
                else if (!MatchesReturnKey(token, run.HostToken) &&
                         !(run.Ended && abandonKey.Length > 0 && MatchesReturnKey(abandonKey, run.Key)))
                {
                    return Error("房间凭据无效", "rejoin_denied");
                }
                if (!run.Ended)
                {
                    SaveReturnRun(id, run with { Ended = true });
                }
                return new JsonObject { ["ok"] = true };
            }
            if (room == null || !room.ReturnEnabled ||
                !MatchesReturnKey(token, room.HostToken) || run?.Ended == true)
            {
                return Error("房间凭据无效", "rejoin_denied");
            }
            if (action == "return_lobby_ready")
            {
                room.ReturnLobbyReady = room.SavedSlots.Count > 0;
                return new JsonObject { ["ok"] = true };
            }
            if (action == "return_availability")
            {
                string availability = ReadString(request, "availability");
                if (availability.Length is < 1 or > 64)
                {
                    return Error("恢复状态无效", "bad_request");
                }
                room.ReturnAvailability = availability;
                room.ReturnAvailabilityAt = DateTime.UtcNow;
                return new JsonObject { ["ok"] = true };
            }
            if (run == null)
            {
                if (!long.TryParse(ReadString(request, "startTime"), out long start) || start <= 0 ||
                    request["players"] is not JsonArray players)
                {
                    return Error("对局标识无效", "bad_request");
                }
                HashSet<ulong> seats = players.OfType<JsonValue>()
                    .Select(value => ulong.TryParse(value.ToString(), out ulong id) ? id : 0)
                    .Where(id => id > 1)
                    .ToHashSet();
                ulong[] members = room.Clients.Select(client => client.NetId)
                    .Concat(room.SavedSlots.Where(slot => !slot.IsHost).Select(slot => slot.NetId))
                    .Where(seats.Contains).Distinct().ToArray();
                SaveReturnRun(id, new ReturnRun(room.ReturnKey, start, members, room.HostToken, false,
                    room.FeatureVersion.Length != 0 ? HasMatchingFeatures(room) : null));
            }
            else if (!room.ReturnFeaturesCaptured && room.FeatureVersion.Length != 0)
            {
                bool matches = HasMatchingFeatures(room) && run.Players.All(id => room.Clients.Any(client =>
                    client.NetId == id && client.Data != null));
                SaveReturnRun(id, run with { FeaturesMatched = matches });
            }
            room.ReturnFeaturesCaptured = true;
            return new JsonObject { ["ok"] = true };
        }
    }

    private JsonObject ReturnRoomStatus(JsonObject request)
    {
        string id = ReadString(request, "roomId");
        string key = ReadString(request, "returnKey");
        string modVersion = ReadString(request, "modVersion");
        if (!ulong.TryParse(ReadString(request, "netId"), out ulong netId) || netId <= 1)
        {
            return Error("玩家 ID 无效", "bad_request");
        }
        lock (_gate)
        {
            JsonObject result = new() { ["ok"] = true, ["status"] = "waiting" };
            if (!_returnRuns.TryGetValue(id, out ReturnRun? run) ||
                !run.Players.Contains(netId) || !MatchesReturnKey(key, PlayerReturnKey(run.Key, netId)))
            {
                result["reason"] = "record_unavailable";
                return result;
            }
            if (run.Ended)
            {
                result["status"] = "ended";
                return result;
            }
            if (run.FeaturesMatched == false)
            {
                result["status"] = "disabled";
                return result;
            }
            if (!_roomsById.TryGetValue(id, out Room? room) || room.HostData == null)
            {
                result["reason"] = "host_offline";
                return result;
            }
            if (room.ModVersion != modVersion)
            {
                result["reason"] = "version";
                return result;
            }
            if (room.Started && FindRejoinClient(room, netId,
                    ReadString(request, "rejoinToken"), DateTime.UtcNow) is { Data: null } &&
                room.ReconnectEnabled)
            {
                DateTime now = DateTime.UtcNow;
                if (room.ReturnAvailabilitySupported && HasMatchingFeatures(room) &&
                    room.HostControl is { Socket.State: System.Net.WebSockets.WebSocketState.Open } hostControl)
                {
                    if (now - room.ReturnProbeAt >= TimeSpan.FromSeconds(1) &&
                        room.ReturnProbeSend is not { IsCompleted: false })
                    {
                        room.ReturnProbeAt = now;
                        room.ReturnProbeSend = SendReturnProbeAsync(hostControl);
                    }
                    if (now - room.ReturnAvailabilityAt > TimeSpan.FromSeconds(4))
                    {
                        result["reason"] = "checking";
                        return result;
                    }
                    if (room.ReturnAvailability != "ready")
                    {
                        result["reason"] = room.ReturnAvailability;
                        return result;
                    }
                }
                result["status"] = "running";
                result["room"] = BuildRoomSummary(room, authorizedRejoin: true);
            }
            else if (!room.Started && room.ReturnLobbyReady &&
                     room.SavedSlots.Any(slot => slot.NetId == netId && !slot.IsHost) &&
                     room.Clients.All(client => client.NetId != netId) &&
                     room.Clients.Count < room.MaxPlayers - 1)
            {
                result["status"] = "loaded";
                result["room"] = BuildRoomSummary(room);
            }
            else
            {
                result["reason"] = room.Started
                    ? room.ReconnectEnabled ? "live_seat" : "reconnect_disabled"
                    : !room.ReturnLobbyReady ? "loading_save" : "lobby_busy";
            }
            if (result["room"] != null)
            {
                result["startTime"] = run.StartTime.ToString();
            }
            return result;
        }
    }

    private async Task SendReturnProbeAsync(ControlSession host)
    {
        try
        {
            await host.SendAsync(new JsonObject { ["event"] = "return_probe" }, _cts.Token);
        }
        catch (Exception error) when (error is OperationCanceledException or System.Net.WebSockets.WebSocketException)
        {
            Log($"返回状态探测中断：{error.GetType().Name}");
        }
    }
}
