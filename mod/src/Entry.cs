using HarmonyLib;
using MegaCrit.Sts2.Core.Modding;

namespace Sts2RelayOptimizer;

[ModInitializer(nameof(Init))]
public static class Entry
{
    public static void Init()
    {
        RelayConfig.Load();
        RelayLargeRooms.Install();
        Harmony harmony = new("codex.sts2_relay_optimizer");
        harmony.PatchAll(typeof(Entry).Assembly);
        RelayLog.Info(
            RelayConfig.Enabled
                ? $"已加载。自定义服务器 {RelayConfig.ServerHost}:{RelayConfig.ServerPort}，断线重连={RelayConfig.ReconnectEnabled}。"
                : $"已加载。自定义服务器未开启，断线重连={RelayConfig.ReconnectEnabled}。");
    }
}

