using MegaCrit.Sts2.Core.Logging;

namespace Sts2RelayOptimizer;

internal static class RelayLog
{
    private const string Prefix = "[STS2 Relay Optimizer] ";

    public static void Info(string message) => Log.Info(Prefix + message);
    public static void Warn(string message) => Log.Warn(Prefix + message);
    public static void Error(string message) => Log.Error(Prefix + message);
}

