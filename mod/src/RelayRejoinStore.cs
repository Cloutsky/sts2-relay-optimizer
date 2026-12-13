using System.Globalization;
using System.Text.Json;
using Godot;

namespace Sts2RelayOptimizer;

internal sealed record RelayRejoinClaim(
    string RoomId,
    ulong NetId,
    string RejoinToken,
    DateTimeOffset ExpiresAt);

internal static class RelayRejoinStore
{
    private static readonly object Sync = new();
    private static string? _path;

    internal sealed class Ledger
    {
        public Dictionary<string, List<Ticket>> Servers { get; set; } = new();
    }

    internal sealed class Ticket
    {
        public string RoomId { get; set; } = string.Empty;
        public string RoomName { get; set; } = string.Empty;
        public string NetId { get; set; } = string.Empty;
        public string RejoinToken { get; set; } = string.Empty;
        public long ExpiresAtUnixSeconds { get; set; }
    }

    public static IReadOnlyList<RelayRejoinClaim> GetClaims(string host, int port)
    {
        lock (Sync)
        {
            Ledger ledger = LoadUnsafe();
            string key = ServerKey(host, port);
            if (!ledger.Servers.TryGetValue(key, out List<Ticket>? tickets))
            {
                return Array.Empty<RelayRejoinClaim>();
            }

            DateTimeOffset now = DateTimeOffset.UtcNow;
            int removed = tickets.RemoveAll(ticket =>
                ticket.ExpiresAtUnixSeconds <= now.ToUnixTimeSeconds() ||
                !ulong.TryParse(
                    ticket.NetId,
                    NumberStyles.None,
                    CultureInfo.InvariantCulture,
                    out ulong netId) ||
                netId <= 1);
            if (removed > 0)
            {
                SaveUnsafe(ledger);
            }

            return tickets
                .Select(ticket => new RelayRejoinClaim(
                    ticket.RoomId,
                    ulong.Parse(ticket.NetId, CultureInfo.InvariantCulture),
                    ticket.RejoinToken,
                    DateTimeOffset.FromUnixTimeSeconds(ticket.ExpiresAtUnixSeconds)))
                .ToList();
        }
    }

    public static bool TryGet(
        string host,
        int port,
        string roomId,
        out RelayRejoinClaim claim)
    {
        claim = null!;
        RelayRejoinClaim? match = GetClaims(host, port)
            .FirstOrDefault(candidate => string.Equals(
                candidate.RoomId,
                roomId,
                StringComparison.Ordinal));
        if (match == null)
        {
            return false;
        }
        claim = match;
        return true;
    }

    public static void Remember(
        string host,
        int port,
        string roomId,
        string roomName,
        ulong netId,
        string rejoinToken,
        int reservationSeconds)
    {
        if (string.IsNullOrWhiteSpace(roomId) ||
            string.IsNullOrWhiteSpace(rejoinToken) ||
            netId <= 1)
        {
            return;
        }

        lock (Sync)
        {
            Ledger ledger = LoadUnsafe();
            string key = ServerKey(host, port);
            if (!ledger.Servers.TryGetValue(key, out List<Ticket>? tickets))
            {
                tickets = new List<Ticket>();
                ledger.Servers[key] = tickets;
            }
            tickets.RemoveAll(ticket => string.Equals(
                ticket.RoomId,
                roomId,
                StringComparison.Ordinal));
            tickets.Add(new Ticket
            {
                RoomId = roomId,
                RoomName = roomName,
                NetId = netId.ToString(CultureInfo.InvariantCulture),
                RejoinToken = rejoinToken,
                // The server refreshes reservations while the player remains
                // connected, so the local ticket must outlive the initial TTL.
                ExpiresAtUnixSeconds = DateTimeOffset.UtcNow
                    .AddDays(1)
                    .ToUnixTimeSeconds()
            });
            if (tickets.Count > 16)
            {
                tickets.RemoveRange(0, tickets.Count - 16);
            }
            SaveUnsafe(ledger);
        }
    }

    public static void Forget(string host, int port, string roomId)
    {
        if (string.IsNullOrWhiteSpace(roomId))
        {
            return;
        }
        lock (Sync)
        {
            Ledger ledger = LoadUnsafe();
            string key = ServerKey(host, port);
            if (!ledger.Servers.TryGetValue(key, out List<Ticket>? tickets))
            {
                return;
            }
            if (tickets.RemoveAll(ticket => string.Equals(
                    ticket.RoomId,
                    roomId,
                    StringComparison.Ordinal)) > 0)
            {
                SaveUnsafe(ledger);
            }
        }
    }

    public static void PruneMissingRooms(
        string host,
        int port,
        IEnumerable<string> activeRoomIds)
    {
        HashSet<string> active = activeRoomIds.ToHashSet(StringComparer.Ordinal);
        lock (Sync)
        {
            Ledger ledger = LoadUnsafe();
            string key = ServerKey(host, port);
            if (!ledger.Servers.TryGetValue(key, out List<Ticket>? tickets))
            {
                return;
            }
            if (tickets.RemoveAll(ticket => !active.Contains(ticket.RoomId)) > 0)
            {
                SaveUnsafe(ledger);
            }
        }
    }

    private static string ServerKey(string host, int port) =>
        $"{host.Trim().ToLowerInvariant()}:{port}";

    private static Ledger LoadUnsafe()
    {
        string path = ResolvePath();
        if (!File.Exists(path))
        {
            return new Ledger();
        }
        try
        {
            return JsonSerializer.Deserialize<Ledger>(File.ReadAllText(path))
                ?? new Ledger();
        }
        catch
        {
            return new Ledger();
        }
    }

    private static void SaveUnsafe(Ledger ledger)
    {
        try
        {
            string path = ResolvePath();
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            string temporary = path + ".tmp-" + Guid.NewGuid().ToString("N");
            File.WriteAllText(
                temporary,
                JsonSerializer.Serialize(
                    ledger,
                    new JsonSerializerOptions { WriteIndented = true }));
            File.Move(temporary, path, overwrite: true);
        }
        catch (Exception error)
        {
            RelayLog.Warn($"保存重连凭证失败：{error.Message}");
        }
    }

    private static string ResolvePath()
    {
        if (_path != null)
        {
            return _path;
        }

        string root;
        try
        {
            root = OS.GetUserDataDir();
        }
        catch
        {
            root = Path.Combine(
                System.Environment.GetFolderPath(
                    System.Environment.SpecialFolder.ApplicationData),
                "SlayTheSpire2");
        }
        _path = Path.Combine(
            root,
            "sts2_relay_optimizer",
            "rejoin-tickets.json");
        return _path;
    }
}
