using System.Collections.Concurrent;
using System.Globalization;
using Steamworks;

namespace Sts2RelayOptimizer;

internal static class RelaySteamNames
{
    private const ulong IndividualAccountBase = 76561197960265728UL;
    private const ulong IndividualAccountMaximum = IndividualAccountBase + uint.MaxValue;
    private static readonly ConcurrentDictionary<ulong, string> Cache = new();

    public static string? LocalNickname
    {
        get
        {
            try
            {
                if (!SteamAPI.IsSteamRunning())
                {
                    return null;
                }
                return SanitizeSteamName(
                    SteamFriends.GetPersonaName(),
                    SteamUser.GetSteamID().m_SteamID);
            }
            catch
            {
                return null;
            }
        }
    }

    public static bool IsSteamAccount(ulong netId) =>
        netId >= IndividualAccountBase && netId <= IndividualAccountMaximum;

    public static string? TryGet(ulong netId)
    {
        if (!IsSteamAccount(netId))
        {
            return null;
        }
        if (Cache.TryGetValue(netId, out string? cached))
        {
            return cached;
        }

        try
        {
            if (!SteamAPI.IsSteamRunning())
            {
                return null;
            }
            string? name = SanitizeSteamName(
                SteamFriends.GetFriendPersonaName(new CSteamID(netId)),
                netId);
            if (name != null)
            {
                Cache[netId] = name;
            }
            return name;
        }
        catch
        {
            return null;
        }
    }

    public static void RequestInformation(ulong netId)
    {
        if (!IsSteamAccount(netId))
        {
            return;
        }
        try
        {
            if (SteamAPI.IsSteamRunning())
            {
                SteamFriends.RequestUserInformation(new CSteamID(netId), true);
            }
        }
        catch
        {
        }
    }

    public static async Task<IReadOnlyDictionary<ulong, string>> ResolveAsync(
        IEnumerable<ulong> netIds,
        CancellationToken cancellationToken = default)
    {
        ulong[] steamIds = netIds
            .Where(IsSteamAccount)
            .Distinct()
            .ToArray();
        if (steamIds.Length == 0)
        {
            return new Dictionary<ulong, string>();
        }
        if (!IsAvailable())
        {
            return new Dictionary<ulong, string>();
        }

        foreach (ulong netId in steamIds)
        {
            RequestInformation(netId);
        }

        Dictionary<ulong, string> resolved = new();
        DateTime deadline = DateTime.UtcNow.AddSeconds(3);
        while (true)
        {
            foreach (ulong netId in steamIds)
            {
                if (!resolved.ContainsKey(netId) &&
                    TryGet(netId) is { } name)
                {
                    resolved[netId] = name;
                }
            }
            if (resolved.Count == steamIds.Length || DateTime.UtcNow >= deadline)
            {
                return resolved;
            }

            try
            {
                await Task.Delay(100, cancellationToken);
            }
            catch (OperationCanceledException)
            {
                return resolved;
            }
        }
    }

    private static string? SanitizeSteamName(string? value, ulong netId)
    {
        string name = RelayConfig.SanitizeNickname(value);
        if (string.IsNullOrWhiteSpace(name) ||
            string.Equals(name, netId.ToString(CultureInfo.InvariantCulture), StringComparison.Ordinal) ||
            string.Equals(name, "[unknown]", StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }
        return name;
    }

    private static bool IsAvailable()
    {
        try
        {
            return SteamAPI.IsSteamRunning();
        }
        catch
        {
            return false;
        }
    }
}
