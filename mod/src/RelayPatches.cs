using System.Reflection;
using System.Text.Json;
using System.Threading.Tasks;
using Godot;
using HarmonyLib;
using MegaCrit.Sts2.Core.Entities.Multiplayer;
using MegaCrit.Sts2.Core.Multiplayer;
using MegaCrit.Sts2.Core.Nodes;
using MegaCrit.Sts2.Core.Platform;
using MegaCrit.Sts2.Core.Platform.Steam;

namespace Sts2RelayOptimizer;

internal static class RelayPatches
{
    [HarmonyPatch(typeof(NGame), "InitializePlatform")]
    private static class SteamInitializationPatch
    {
        private static bool Prefix(NGame __instance, ref Task<bool> __result)
        {
            if (!RelayConfig.Enabled)
            {
                return true;
            }

            bool initialized = false;
            try
            {
                initialized = SteamInitializer.Initialize(__instance);
            }
            catch (Exception error)
            {
                RelayLog.Warn($"Steam 初始化失败，联机优化继续使用本地平台：{error.Message}");
            }

            if (!initialized)
            {
                RelayLog.Warn("Steam 不可用；联机优化将使用“非正版玩家”默认昵称，但仍可通过服务器联机。");
            }
            __result = Task.FromResult(true);
            return false;
        }
    }

    [HarmonyPatch(typeof(NetHostGameService), nameof(NetHostGameService.StartSteamHost))]
    private static class SteamHostToRelayPatch
    {
        private static bool Prefix(
            NetHostGameService __instance,
            int maxClients,
            ref Task<NetErrorInfo?> __result)
        {
            if (!RelayConfig.IsUsable)
            {
                return true;
            }

            __result = StartRelayHostAsync(__instance, maxClients);
            return false;
        }

        private static async Task<NetErrorInfo?> StartRelayHostAsync(
            NetHostGameService netService,
            int maxClients)
        {
            NetErrorInfo? error = netService.StartENetHost(33771, maxClients);
            if (error.HasValue)
            {
                return error;
            }
            await RelayHostRuntime.WaitForStartupAsync();
            return null;
        }
    }

    [HarmonyPatch(typeof(NetHostGameService), nameof(NetHostGameService.StartENetHost))]
    private static class ENetHostStartedPatch
    {
        private static void Postfix(
            NetHostGameService __instance,
            int maxClients,
            NetErrorInfo? __result)
        {
            if (!RelayConfig.IsUsable || __result.HasValue)
            {
                return;
            }
            _ = RelayHostRuntime.Start(__instance, maxClients);
        }
    }

    [HarmonyPatch(typeof(NetHostGameService), nameof(NetHostGameService.Disconnect))]
    private static class HostDisconnectPatch
    {
        private static void Prefix(NetHostGameService __instance)
        {
            RelayHostRuntime.Stop(__instance);
        }
    }

    [HarmonyPatch(typeof(PlatformUtil), nameof(PlatformUtil.GetPlayerNameRaw))]
    private static class RelayNamePatch
    {
        private static bool Prefix(
            PlatformType platformType,
            ulong playerId,
            ref string __result)
        {
            if (RelaySaveIdentity.TryGetHistoryPlayerName(
                    playerId,
                    out string historyName))
            {
                __result = historyName;
                return false;
            }

            if (RelayRoomCatalog.TryGetDisplayName(playerId, out string roomName))
            {
                __result = roomName;
                return false;
            }

            if (RelayNameDirectory.TryGet(playerId, out string name))
            {
                __result = name;
                return false;
            }

            if (RelaySteamNames.TryGet(playerId) is { } steamName)
            {
                __result = steamName;
                return false;
            }

            if (RelayConfig.IsUsable &&
                platformType == PlatformType.None &&
                playerId == 1)
            {
                __result = RelayConfig.EffectiveNickname;
                return false;
            }
            return true;
        }
    }

    [HarmonyPatch]
    private static class ENetTimeoutPatch
    {
        private static MethodBase? TargetMethod()
        {
            Type? peerType = typeof(ENetPacketPeer);
            return peerType.GetMethod(
                "SetTimeout",
                BindingFlags.Instance | BindingFlags.Public,
                binder: null,
                types: new[] { typeof(int), typeof(int), typeof(int) },
                modifiers: null);
        }

        private static bool Prefix(
            MethodBase __originalMethod,
            ref int timeout,
            ref int timeoutMin,
            ref int timeoutMax)
        {
            _ = __originalMethod;
            if (!RelayConfig.IsUsable)
            {
                return true;
            }
            timeout = Math.Max(timeout, 32);
            timeoutMin = Math.Max(timeoutMin, 15000);
            timeoutMax = Math.Max(timeoutMax, 90000);
            return true;
        }
    }
}

