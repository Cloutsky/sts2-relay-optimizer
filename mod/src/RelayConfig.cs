using System.Globalization;
using System.Net;
using System.Security.Cryptography;
using System.Text.Json;
using Godot;
using Steamworks;

namespace Sts2RelayOptimizer;

internal sealed class RelayConfigData
{
    public bool Enabled { get; set; }
    public bool ReconnectEnabled { get; set; }
    public bool ShowSettlementOrder { get; set; } = true;
    public string ServerHost { get; set; } = string.Empty;
    public int ServerPort { get; set; } = 39000;
    public string Nickname { get; set; } = string.Empty;
    public string ClientNetId { get; set; } = string.Empty;
}

internal static class RelayConfig
{
    private static readonly object Sync = new();
    private static RelayConfigData _data = new();
    private static string? _path;

    public static event Action? Changed;

    public static bool Enabled
    {
        get
        {
            lock (Sync)
            {
                return _data.Enabled;
            }
        }
    }

    public static bool IsUsable
    {
        get
        {
            lock (Sync)
            {
                return _data.Enabled &&
                    TryNormalizeEndpoint(
                        _data.ServerHost,
                        _data.ServerPort,
                        out _,
                        out _,
                        out _);
            }
        }
    }

    public static bool ReconnectEnabled
    {
        get
        {
            lock (Sync)
            {
                return _data.ReconnectEnabled;
            }
        }
    }

    public static bool ShowSettlementOrder
    {
        get
        {
            lock (Sync)
            {
                return _data.ShowSettlementOrder;
            }
        }
    }

    public static string ServerHost
    {
        get
        {
            lock (Sync)
            {
                TryNormalizeEndpoint(
                    _data.ServerHost,
                    _data.ServerPort,
                    out string host,
                    out _,
                    out _);
                return host;
            }
        }
    }

    public static int ServerPort
    {
        get
        {
            lock (Sync)
            {
                TryNormalizeEndpoint(
                    _data.ServerHost,
                    _data.ServerPort,
                    out _,
                    out int port,
                    out _);
                return port;
            }
        }
    }

    public static string ConfiguredNickname
    {
        get
        {
            lock (Sync)
            {
                return _data.Nickname;
            }
        }
    }

    public static string EffectiveNickname
    {
        get
        {
            string configured = SanitizeNickname(ConfiguredNickname);
            if (!string.IsNullOrWhiteSpace(configured))
            {
                return configured;
            }

            try
            {
                if (SteamAPI.IsSteamRunning())
                {
                    string steamName = SanitizeNickname(SteamFriends.GetPersonaName());
                    if (!string.IsNullOrWhiteSpace(steamName))
                    {
                        return steamName;
                    }
                }
            }
            catch
            {
            }

            return RelayText.Get("default.player");
        }
    }

    public static void Load()
    {
        lock (Sync)
        {
            _path = ResolveConfigPath();
            try
            {
                if (File.Exists(_path))
                {
                    _data = JsonSerializer.Deserialize<RelayConfigData>(File.ReadAllText(_path))
                        ?? new RelayConfigData();
                }
            }
            catch (Exception error)
            {
                RelayLog.Error($"读取配置失败，使用默认配置：{error.Message}");
                _data = new RelayConfigData();
            }

            NormalizeUnsafe();
        }
    }

    public static void Save(
        bool enabled,
        bool reconnectEnabled,
        bool showSettlementOrder,
        string serverHost,
        int serverPort,
        string nickname)
    {
        lock (Sync)
        {
            _data.Enabled = enabled;
            _data.ReconnectEnabled = reconnectEnabled;
            _data.ShowSettlementOrder = showSettlementOrder;
            if (TryNormalizeEndpoint(
                    serverHost,
                    Math.Clamp(serverPort, 1, 65535),
                    out string normalizedHost,
                    out int normalizedPort,
                    out _))
            {
                _data.ServerHost = normalizedHost;
                _data.ServerPort = normalizedPort;
            }
            else
            {
                _data.ServerHost = serverHost.Trim();
                _data.ServerPort = Math.Clamp(serverPort, 1, 65535);
            }
            _data.Nickname = SanitizeNickname(nickname);
            NormalizeUnsafe();
            SaveUnsafe();
        }
        Changed?.Invoke();
    }

    public static ulong GetOrCreateClientNetId()
    {
        lock (Sync)
        {
            if (!ulong.TryParse(_data.ClientNetId, NumberStyles.None, CultureInfo.InvariantCulture, out ulong parsed) ||
                parsed <= 1)
            {
                _data.ClientNetId = GenerateClientNetId();
                SaveUnsafe();
            }

            return ulong.Parse(_data.ClientNetId, CultureInfo.InvariantCulture);
        }
    }

    public static bool TryGetClientNetId(out ulong netId)
    {
        lock (Sync)
        {
            return ulong.TryParse(
                    _data.ClientNetId,
                    NumberStyles.None,
                    CultureInfo.InvariantCulture,
                    out netId) &&
                netId > 1;
        }
    }

    public static string ResolveDefaultNickname()
    {
        try
        {
            if (SteamAPI.IsSteamRunning())
            {
                string value = SanitizeNickname(SteamFriends.GetPersonaName());
                if (!string.IsNullOrWhiteSpace(value))
                {
                    return value;
                }
            }
        }
        catch
        {
        }
        return RelayText.Get("default.player");
    }

    public static string SanitizeNickname(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return string.Empty;
        }
        string normalized = string.Join(
            " ",
            value.Trim()
                .Split(new[] { '\r', '\n', '\t' }, StringSplitOptions.RemoveEmptyEntries));
        return normalized.Length <= 32 ? normalized : normalized[..32];
    }

    public static bool IsValidHost(string host)
    {
        return TryNormalizeEndpoint(host, ServerPort, out _, out _, out _);
    }

    public static bool TryNormalizeEndpoint(
        string? input,
        int fallbackPort,
        out string host,
        out int port,
        out string error)
    {
        host = string.Empty;
        port = Math.Clamp(fallbackPort, 1, 65535);
        error = string.Empty;
        string value = (input?.Trim() ?? string.Empty)
            .Replace('：', ':')
            .Replace('　', ' ');
        if (string.IsNullOrWhiteSpace(value))
        {
            error = RelayText.Get("config.host_empty");
            return false;
        }

        int scheme = value.IndexOf("://", StringComparison.Ordinal);
        if (scheme >= 0)
        {
            value = value[(scheme + 3)..];
        }
        int path = value.IndexOfAny(new[] { '/', '\\', '?' });
        if (path >= 0)
        {
            value = value[..path];
        }

        if (value.StartsWith('['))
        {
            int closing = value.IndexOf(']');
            if (closing <= 1)
            {
                error = RelayText.Get("config.ipv6_invalid");
                return false;
            }
            host = value[1..closing].Trim();
            if (closing + 1 < value.Length)
            {
                if (value[closing + 1] != ':' ||
                    !int.TryParse(value[(closing + 2)..], out port))
                {
                    error = RelayText.Get("config.ipv6_port_invalid");
                    return false;
                }
            }
        }
        else
        {
            int firstColon = value.IndexOf(':');
            int lastColon = value.LastIndexOf(':');
            if (firstColon > 0 && firstColon == lastColon)
            {
                string possibleHost = value[..firstColon].Trim();
                string possiblePort = value[(firstColon + 1)..].Trim();
                if (int.TryParse(possiblePort, out int parsedPort))
                {
                    host = possibleHost;
                    port = parsedPort;
                }
                else
                {
                    error = RelayText.Get("config.port_invalid");
                    return false;
                }
            }
            else
            {
                host = value.Trim();
            }
        }

        while (host.Length > 0 && host.EndsWith('.'))
        {
            host = host[..^1];
        }
        if (host.Length == 0 ||
            host.Contains(':', StringComparison.Ordinal) && !IPAddress.TryParse(host, out _) ||
            host.Contains('/') ||
            host.Contains('\\') ||
            Uri.CheckHostName(host) == UriHostNameType.Unknown && !IPAddress.TryParse(host, out _))
        {
            error = RelayText.Get("config.host_invalid");
            return false;
        }
        if (port is < 1 or > 65535)
        {
            error = RelayText.Get("config.port_range");
            return false;
        }
        return true;
    }

    private static void NormalizeUnsafe()
    {
        if (TryNormalizeEndpoint(
                _data.ServerHost,
                _data.ServerPort,
                out string host,
                out int port,
                out _))
        {
            _data.ServerHost = host;
            _data.ServerPort = port;
        }
        _data.Nickname = SanitizeNickname(_data.Nickname);
    }

    private static void SaveUnsafe()
    {
        try
        {
            _path ??= ResolveConfigPath();
            Directory.CreateDirectory(Path.GetDirectoryName(_path)!);
            string temporary = _path + ".tmp-" + Guid.NewGuid().ToString("N");
            File.WriteAllText(
                temporary,
                JsonSerializer.Serialize(_data, new JsonSerializerOptions { WriteIndented = true }));
            File.Move(temporary, _path, overwrite: true);
        }
        catch (Exception error)
        {
            RelayLog.Error($"保存配置失败：{error.Message}");
        }
    }

    private static string ResolveConfigPath()
    {
        string root;
        try
        {
            root = OS.GetUserDataDir();
        }
        catch
        {
            root = Path.Combine(
                System.Environment.GetFolderPath(System.Environment.SpecialFolder.ApplicationData),
                "SlayTheSpire2");
        }
        return Path.Combine(root, "sts2_relay_optimizer", "config.json");
    }

    private static string GenerateClientNetId()
    {
        Span<byte> bytes = stackalloc byte[8];
        do
        {
            System.Security.Cryptography.RandomNumberGenerator.Fill(bytes);
        }
        while (BitConverter.ToUInt64(bytes) <= 1);

        ulong value = BitConverter.ToUInt64(bytes) & 0x7FFF_FFFF_FFFF_FFFFUL;
        if (value <= 1)
        {
            value = 0x4A00_0000_0000_0001UL;
        }
        return value.ToString(CultureInfo.InvariantCulture);
    }
}

