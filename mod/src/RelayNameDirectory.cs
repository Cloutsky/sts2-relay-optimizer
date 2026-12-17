using System.Collections.Concurrent;
using System.Globalization;

namespace Sts2RelayOptimizer;

internal sealed class RelayNameDirectory
{
    private static RelayNameDirectory? _active;
    private readonly ConcurrentDictionary<ulong, string> _names = new();

    public static RelayNameDirectory BeginSession(ulong localNetId, string localName)
    {
        RelayNameDirectory directory = new();
        directory.Register(localNetId, localName);
        Volatile.Write(ref _active, directory);
        return directory;
    }

    public void EndSession() => Interlocked.CompareExchange(ref _active, null, this);

    public void Register(ulong netId, string? name)
    {
        string sanitized = RelayConfig.SanitizeNickname(name);
        if (netId == 0 ||
            string.IsNullOrWhiteSpace(sanitized) ||
            string.Equals(
                sanitized,
                netId.ToString(CultureInfo.InvariantCulture),
                StringComparison.Ordinal))
        {
            return;
        }
        _names[netId] = sanitized;
    }

    public void ApplyRoster(IEnumerable<RelayPlayerInfo> players)
    {
        foreach (RelayPlayerInfo player in players)
        {
            Register(player.NetId, player.Name);
        }
    }

    public static bool TryGet(ulong netId, out string name)
    {
        name = string.Empty;
        return Volatile.Read(ref _active) is { } directory &&
            directory._names.TryGetValue(netId, out name!);
    }
}

