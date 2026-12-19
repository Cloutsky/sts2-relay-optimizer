using System.Text;

namespace Sts2RelayServer;

internal static class Program
{
    public static async Task<int> Main(string[] args)
    {
        Console.OutputEncoding = Encoding.UTF8;
        Console.Title = "杀戮尖塔 2 联机优化服务器";

        string configPath = ServerConfig.DefaultPath;
        int? requestedPort = null;
        for (int i = 0; i < args.Length; i++)
        {
            switch (args[i])
            {
                case "--config" when i + 1 < args.Length:
                    configPath = args[++i];
                    break;
                case "--port" when i + 1 < args.Length &&
                    int.TryParse(args[++i], out int parsed) &&
                    parsed is >= 1 and <= 65535:
                    requestedPort = parsed;
                    break;
            }
        }

        ServerConfigData config = ServerConfig.LoadOrCreate(configPath, requestedPort);
        Console.WriteLine($"配置文件：{Path.GetFullPath(configPath)}");

        using CancellationTokenSource cancellation = new();
        Console.CancelKeyPress += (_, eventArgs) =>
        {
            eventArgs.Cancel = true;
            cancellation.Cancel();
        };

        try
        {
            WebRelayServer server = new(config, Path.GetFullPath(configPath) + ".return-runs.json");
            await server.RunAsync(cancellation.Token);
            return 0;
        }
        catch (Exception error)
        {
            Console.Error.WriteLine(error);
            return 1;
        }
    }
}

