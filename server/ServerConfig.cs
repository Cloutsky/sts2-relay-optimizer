using System.Text.Json;

namespace Sts2RelayServer;

internal sealed class ServerConfigData
{
    public int ListenPort { get; set; } = 39000;
    public int RelayPortStart { get; set; } = 39001;
    public int RelayPortEnd { get; set; } = 39149;
    public string BindAddress { get; set; } = "0.0.0.0";
    public int GraceSeconds { get; set; } = 30;
    public int RejoinReservationSeconds { get; set; } = 900;
    public int DegradedAfterMilliseconds { get; set; } = 1500;
    public int MaxRooms { get; set; } = 512;
}

internal static class ServerConfig
{
    public static string DefaultPath =>
        Path.Combine(AppContext.BaseDirectory, "relay-config.json");

    public static ServerConfigData LoadOrCreate(string path, int? requestedPort)
    {
        path = Path.GetFullPath(path);
        ServerConfigData data;

        if (File.Exists(path))
        {
            data = JsonSerializer.Deserialize<ServerConfigData>(File.ReadAllText(path))
                ?? new ServerConfigData();
        }
        else
        {
            data = new ServerConfigData();
            if (!requestedPort.HasValue)
            {
                Console.WriteLine("首次启动：请输入 HTTP/WebSocket 控制端口（默认 39000）");
                Console.Write("端口：");
                string? text = Console.ReadLine()?.Trim();
                if (!string.IsNullOrWhiteSpace(text) &&
                    int.TryParse(text, out int inputPort) &&
                    inputPort is >= 1 and <= 65535)
                {
                    data.ListenPort = inputPort;
                }
            }
        }

        if (requestedPort.HasValue)
        {
            data.ListenPort = requestedPort.Value;
        }

        data.ListenPort = Math.Clamp(data.ListenPort, 1, 65535);
        data.RelayPortStart = Math.Clamp(data.RelayPortStart, 1, 65535);
        data.RelayPortEnd = Math.Clamp(data.RelayPortEnd, data.RelayPortStart, 65535);
        data.GraceSeconds = Math.Clamp(data.GraceSeconds, 5, 300);
        data.RejoinReservationSeconds = Math.Clamp(data.RejoinReservationSeconds, 60, 7200);
        data.DegradedAfterMilliseconds = Math.Clamp(data.DegradedAfterMilliseconds, 500, 5000);
        data.MaxRooms = Math.Clamp(data.MaxRooms, 1, 4096);
        if (string.IsNullOrWhiteSpace(data.BindAddress))
        {
            data.BindAddress = "0.0.0.0";
        }

        Save(path, data);
        return data;
    }

    private static void Save(string path, ServerConfigData data)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        string temporary = path + ".tmp-" + Guid.NewGuid().ToString("N");
        File.WriteAllText(
            temporary,
            JsonSerializer.Serialize(data, new JsonSerializerOptions { WriteIndented = true }));
        File.Move(temporary, path, overwrite: true);
    }
}

