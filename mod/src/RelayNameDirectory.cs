using System.Collections.Concurrent;
using System.Globalization;
using MegaCrit.Sts2.Core.Multiplayer;
using MegaCrit.Sts2.Core.Multiplayer.Game;
using MegaCrit.Sts2.Core.Platform;
using MegaCrit.Sts2.Core.Runs;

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

    public bool EndSession() => ReferenceEquals(Interlocked.CompareExchange(ref _active, null, this), this);

    internal bool IsCurrent => ReferenceEquals(Volatile.Read(ref _active), this);

    public void Register(ulong netId, string? name)
    {
        string sanitized = RelayConfig.SanitizeNickname(name);
        if (netId == 0 || !IsDisplayName(sanitized, netId))
        {
            return;
        }
        _names[netId] = sanitized;
    }

    internal static bool IsDisplayName(string? name, ulong netId)
    {
        if (string.IsNullOrWhiteSpace(name))
        {
            return false;
        }
        name = name.Trim();
        return !string.Equals(name, "[unknown]", StringComparison.OrdinalIgnoreCase) &&
               !name.StartsWith("STEAM_", StringComparison.OrdinalIgnoreCase) &&
               !name.StartsWith("[U:1:", StringComparison.OrdinalIgnoreCase) &&
               !string.Equals(name, netId.ToString(CultureInfo.InvariantCulture), StringComparison.Ordinal) &&
               !(name.Length >= 16 && name.All(char.IsAsciiDigit));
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

    internal static string GetRunPlayerName(PlatformType platform, ulong netId)
    {
        INetGameService? service = RunManager.Instance.NetService;
        RelayNameDirectory? directory;
        switch (service)
        {
            case NetClientGameService { NetClient: WebSocketNetClient client }:
                directory = client.Runtime.Names;
                break;
            case NetHostGameService { NetHost: WebSocketNetHost } host:
                directory = RelayHostRuntime.Active is { } runtime && ReferenceEquals(runtime.NetService, host)
                    ? runtime.Names : null;
                break;
            default:
                return PlatformUtil.GetPlayerNameRaw(platform, netId);
        }

        if (directory?._names.TryGetValue(netId, out string? name) == true ||
            RelayLobbyChannel.TryGetName(service, netId, out name))
        {
            return name;
        }
        return RelaySteamNames.TryGet(netId) ?? GetUnknownPlayerName(netId);
    }

    internal static string GetUnknownPlayerName(ulong netId)
    {
        RelaySteamNames.RequestInformation(netId);
        int position = RunManager.Instance.DebugOnlyGetState() is { } run
            ? RelaySettlementOrder.GetSettlementPosition(run.Players, netId) : 0;
        return position > 0 ? RelayText.Get("default.player_number", position) : RelayText.Get("default.player");
    }
}

