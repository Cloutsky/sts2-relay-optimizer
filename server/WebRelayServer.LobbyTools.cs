using System.Text.Json.Nodes;

namespace Sts2RelayServer;

internal sealed partial class WebRelayServer
{
    private sealed class LobbyMember
    {
        public bool HideModList { get; init; }
        public JsonArray? Mods { get; set; }
    }

    private JsonObject UpdateLobbyTools(JsonObject request)
    {
        string roomId = ReadString(request, "roomId");
        string hostToken = ReadString(request, "hostToken");
        string clientToken = ReadString(request, "clientToken");
        lock (_gate)
        {
            if (!_roomsById.TryGetValue(roomId, out Room? room) || room.Started || room.HostData == null)
            {
                return Error("准备大厅已关闭", "room_closed");
            }

            bool isHost = string.Equals(hostToken, room.HostToken, StringComparison.Ordinal);
            ClientState? client = isHost ? null : room.Clients.FirstOrDefault(candidate =>
                string.Equals(clientToken, candidate.ClientToken, StringComparison.Ordinal));
            LobbyMember? member = isHost ? room.HostLobbyMember : client?.LobbyMember;
            if (member == null)
            {
                return Error("玩家不在准备大厅内", "bad_request");
            }

            bool active = isHost || client?.Data != null;
            if (!member.HideModList && request["mods"] is JsonArray mods)
            {
                member.Mods = ReadLobbyMods(mods);
            }
            if (ReadBool(request, "remind") && active)
            {
                List<ControlSession> recipients = room.Clients.Where(candidate => candidate.Data != null)
                    .Select(candidate => candidate.Control).OfType<ControlSession>().ToList();
                if (room.HostControl is { } hostControl)
                {
                    recipients.Add(hostControl);
                }
                _ = SendEventAsync(recipients, new JsonObject { ["event"] = "lobby_reminder" }, _cts.Token);
            }

            JsonObject response = new()
            {
                ["ok"] = true,
                ["featuresEnabled"] = true,
                ["canRemind"] = active
            };
            if (ReadBool(request, "includeMods"))
            {
                response["players"] = BuildLobbyModLists(room);
            }
            return response;
        }
    }

    private static JsonArray BuildLobbyModLists(Room room)
    {
        JsonArray players = new();
        if (!room.HostLobbyMember.HideModList)
        {
            players.Add(BuildLobbyModList(1, room.HostName, room.HostLobbyMember));
        }
        foreach (ClientState client in room.Clients.Where(client => client.Data != null && !client.LobbyMember.HideModList))
        {
            players.Add(BuildLobbyModList(client.NetId, client.Name, client.LobbyMember));
        }
        return players;
    }

    private static JsonObject BuildLobbyModList(ulong id, string name, LobbyMember member) => new()
    {
        ["netId"] = id.ToString(),
        ["name"] = name,
        ["mods"] = member.Mods?.DeepClone()
    };

    private static JsonArray ReadLobbyMods(JsonArray mods)
    {
        JsonArray result = new();
        HashSet<string> ids = new(StringComparer.OrdinalIgnoreCase);
        foreach (JsonObject mod in mods.OfType<JsonObject>().Take(192))
        {
            string id = ReadLobbyText(mod, "id", 96);
            if (id.Length == 0 || !ids.Add(id))
            {
                continue;
            }
            result.Add(new JsonObject
            {
                ["id"] = id,
                ["name"] = ReadLobbyText(mod, "name", 96),
                ["version"] = ReadLobbyText(mod, "version", 48),
                ["kind"] = ReadInt(mod, "kind", 1) switch { 0 => 0, 2 => 2, _ => 1 },
                ["workshopId"] = ulong.TryParse(ReadString(mod, "workshopId"), out ulong item) && item > 0
                    ? item.ToString() : null
            });
        }
        return result;
    }

    private static string ReadLobbyText(JsonObject item, string property, int limit) =>
        new string(ReadString(item, property).Where(character => !char.IsControl(character))
            .Take(limit).ToArray()).Trim();
}
