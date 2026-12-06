using HarmonyLib;
using MegaCrit.Sts2.Core.Modding;

namespace Sts2RelayOptimizer;

[ModInitializer(nameof(Init))]
public static class Entry
{
    public static void Init()
    {
        RelayConfig.Load();
        Harmony harmony = new("codex.sts2_relay_optimizer");
        harmony.PatchAll(typeof(Entry).Assembly);
        RelayLog.Info(
            RelayConfig.Enabled
                ? $"已加载。服务器 {RelayConfig.ServerHost}:{RelayConfig.ServerPort}"
                : "已加载，联机优化当前未开启。");
    }
}

