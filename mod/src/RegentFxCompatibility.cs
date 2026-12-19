using System.Reflection;
using HarmonyLib;
using MegaCrit.Sts2.Core.Multiplayer.Game;
using MegaCrit.Sts2.Core.Nodes.Screens.MainMenu;
using MegaCrit.Sts2.Core.Runs;

namespace Sts2RelayOptimizer;

internal static class RegentFxCompatibility
{
    private static bool _installed;

    [HarmonyPatch(typeof(NMainMenu), nameof(NMainMenu._Ready))]
    private static class MainMenuPatch
    {
        private static void Prefix() => Install();
    }

    private static void Install()
    {
        if (_installed)
        {
            return;
        }
        Assembly? regentFx = AppDomain.CurrentDomain.GetAssemblies()
            .FirstOrDefault(assembly => assembly.GetName().Name == "RegentFX");
        if (regentFx == null)
        {
            return;
        }

        Type? settings = regentFx.GetType("RegentFX.ThirdParty.RitsuLibModConfig");
        MethodInfo? target = settings == null ? null :
            AccessTools.DeclaredMethod(settings, "GetCore", [typeof(string)]);
        if (target is not { IsStatic: true } || target.ReturnType != typeof(object))
        {
            RelayLog.Warn("当前 RegentFX 版本的特效设置接口与联机兼容补丁不符。");
            return;
        }

        try
        {
            new Harmony("codex.sts2_relay_optimizer.regentfx").Patch(target,
                prefix: new HarmonyMethod(typeof(RegentFxCompatibility), nameof(UseOriginalMultiplayerEffects)));
            _installed = true;
            RelayLog.Info("已启用 RegentFX 多人卡牌与能力特效兼容补丁。");
        }
        catch (Exception error)
        {
            RelayLog.Warn($"无法启用 RegentFX 联机兼容补丁：{error.Message}");
        }
    }

    private static bool UseOriginalMultiplayerEffects(string __0, ref object? __result)
    {
        if (!(__0.StartsWith("card_", StringComparison.Ordinal) ||
               __0.StartsWith("power_", StringComparison.Ordinal)) ||
            RunManager.Instance is not { IsInProgress: true, NetService.Type: NetGameType.Host or NetGameType.Client })
        {
            return true;
        }

        // These switches guard RegentFX replacements of native card and power actions as well as their VFX.
        __result = false;
        return false;
    }
}
