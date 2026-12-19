using System.Text.Json.Nodes;

namespace Sts2RelayServer;

internal sealed partial class WebRelayServer
{
    private sealed class Rematch(Room room, Dictionary<ulong, string> clientTokens)
    {
        public string HostToken { get; } = room.HostToken;
        public string FeatureVersion { get; } = room.FeatureVersion;
        public Dictionary<ulong, string> ClientTokens { get; } = clientTokens;
        public HashSet<ulong> Votes { get; } = new();
        public bool Closed { get; set; }
        public DateTime ExpiresAt { get; set; }
        public Room? NextRoom { get; set; }
        public bool Ready { get; set; }
    }

    private readonly Dictionary<string, Rematch> _rematches = new(StringComparer.Ordinal);

    private static bool HasMatchingFeatures(Room room) =>
        room.FeatureVersion.Length > 0 &&
        room.Clients.All(client => client.FeatureVersion == room.FeatureVersion);

    private bool TryGetRematch(string oldRoomId, out Rematch rematch) =>
        _rematches.TryGetValue(oldRoomId, out rematch!) && rematch.ExpiresAt > DateTime.UtcNow;

    private JsonObject UpdateRematch(JsonObject request)
    {
        string id = ReadString(request, "roomId");
        string hostToken = ReadString(request, "hostToken");
        string clientToken = ReadString(request, "clientToken");
        string featureVersion = ReadString(request, "featureVersion");
        lock (_gate)
        {
            _roomsById.TryGetValue(id, out Room? room);
            if (!TryGetRematch(id, out Rematch rematch))
            {
                if (room == null || !_returnRuns.TryGetValue(id, out ReturnRun? run) ||
                    !run.Ended || run.FeaturesMatched != true ||
                    !HasMatchingFeatures(room) || room.FeatureVersion != featureVersion ||
                    run.Players.Length == 0 ||
                    (hostToken != room.HostToken &&
                     !room.Clients.Any(client => client.ClientToken == clientToken && client.Data != null)))
                {
                    return new JsonObject { ["ok"] = true, ["state"] = "unavailable" };
                }
                Dictionary<ulong, string> seats = room.Clients
                    .Where(client => client.Data != null && run.Players.Contains(client.NetId))
                    .ToDictionary(client => client.NetId, client => client.ClientToken);
                rematch = new Rematch(room, seats)
                {
                    Closed = seats.Count != run.Players.Length || room.HostData == null ||
                             room.Clients.Count != seats.Count,
                    ExpiresAt = DateTime.UtcNow.AddMinutes(30)
                };
                _rematches[id] = rematch;
            }

            bool host = rematch.HostToken == hostToken;
            ulong netId = host ? 1 : rematch.ClientTokens
                .FirstOrDefault(seat => seat.Value == clientToken).Key;
            if (netId == 0 || featureVersion != rematch.FeatureVersion)
            {
                return new JsonObject { ["ok"] = true, ["state"] = "unavailable" };
            }

            bool committed = rematch.Votes.Count == rematch.ClientTokens.Count + 1;
            if (committed)
            {
                if (host && ReadBool(request, "ready") && rematch.NextRoom != null)
                {
                    rematch.Ready = true;
                }
                JsonObject response = new() { ["ok"] = true, ["state"] = "committed" };
                if (rematch.Ready && rematch.NextRoom is { HostData: not null } next &&
                    _roomsById.GetValueOrDefault(next.RoomId) == next)
                {
                    response["room"] = BuildRoomSummary(next);
                }
                return response;
            }

            if (room?.HostData == null || room.Clients.Count != rematch.ClientTokens.Count ||
                room.Clients.Any(client => client.Data == null ||
                    rematch.ClientTokens.GetValueOrDefault(client.NetId) != client.ClientToken))
            {
                rematch.Closed = true;
            }
            if (rematch.Closed)
            {
                return new JsonObject { ["ok"] = true, ["state"] = "closed" };
            }
            if (request["vote"] is JsonValue)
            {
                if (ReadBool(request, "vote"))
                {
                    rematch.Votes.Add(netId);
                    if (rematch.Votes.Count == rematch.ClientTokens.Count + 1)
                    {
                        rematch.ExpiresAt = DateTime.UtcNow.AddMinutes(2);
                        return new JsonObject { ["ok"] = true, ["state"] = "committed" };
                    }
                }
                else
                {
                    rematch.Votes.Remove(netId);
                }
            }
            return new JsonObject
            {
                ["ok"] = true,
                ["state"] = "voting",
                ["votes"] = new JsonArray(rematch.Votes.Select(id => (JsonNode?)JsonValue.Create(id.ToString())).ToArray())
            };
        }
    }
}
