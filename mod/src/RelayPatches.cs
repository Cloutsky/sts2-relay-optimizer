using System.Threading.Tasks;
using System.Diagnostics;
using System.Reflection;
using Godot;
using HarmonyLib;
using MegaCrit.Sts2.Core.Entities.Multiplayer;
using MegaCrit.Sts2.Core.Helpers;
using MegaCrit.Sts2.Core.Multiplayer;
using MegaCrit.Sts2.Core.Nodes;
using MegaCrit.Sts2.Core.Nodes.Screens.MainMenu;
using MegaCrit.Sts2.Core.Platform;
using MegaCrit.Sts2.Core.Platform.Steam;
using MegaCrit.Sts2.Core.Runs;

namespace Sts2RelayOptimizer;

internal static class RelayPatches
{
    [HarmonyPatch(typeof(PeerVersionInfo), nameof(PeerVersionInfo.LocalDefault))]
    private static class RelayVersionClassificationPatch
    {
        private const string RelayModPrefix = "sts2_relay_optimizer-";

        private static void Postfix(ref PeerVersionInfo __result)
        {
            __result.otherMods ??= new List<string>();
            if (!__result.otherMods.Contains(RelayLobbyChannel.Capability, StringComparer.Ordinal))
            {
                __result.otherMods.Add(RelayLobbyChannel.Capability);
            }

            List<string>? gameplayMods = __result.gameplayAffectingMods;
            if (gameplayMods == null)
            {
                return;
            }
            List<string> relayMods = gameplayMods
                .Where(entry => entry.StartsWith(
                    RelayModPrefix,
                    StringComparison.Ordinal))
                .ToList();
            if (relayMods.Count == 0)
            {
                return;
            }

            gameplayMods.RemoveAll(entry => entry.StartsWith(
                RelayModPrefix,
                StringComparison.Ordinal));
            __result.otherMods ??= new List<string>();
            foreach (string relayMod in relayMods)
            {
                if (!__result.otherMods.Contains(relayMod, StringComparer.Ordinal))
                {
                    __result.otherMods.Add(relayMod);
                }
            }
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
            return await RelayHostRuntime.StartAsync(netService, maxClients);
        }
    }

    [HarmonyPatch(
        typeof(SteamInitializer),
        nameof(SteamInitializer.Initialized),
        MethodType.Getter)]
    private static class NonSteamHostPlatformPatch
    {
        private static void Postfix(ref bool __result)
        {
            __result = ResolveHostPlatform(
                __result,
                RelayConfig.IsUsable,
                IsHostSubmenuStartup());
        }
    }

    [HarmonyPatch(typeof(CommandLineHelper), nameof(CommandLineHelper.HasArg))]
    private static class FastMpRelayHostPatch
    {
        private static bool Prefix(string key, ref bool __result)
        {
            if (!ShouldSuppressFastMp(
                    key,
                    RelayConfig.IsUsable,
                    IsHostSubmenuStartup()))
            {
                return true;
            }

            __result = false;
            return false;
        }
    }

    private static bool IsHostSubmenuStartup()
    {
        StackFrame[] frames = new StackTrace(false).GetFrames();
        foreach (StackFrame frame in frames.Take(16))
        {
            MethodBase? method = frame.GetMethod();
            Type? declaringType = method?.DeclaringType;
            if (declaringType == typeof(PlatformUtil))
            {
                return false;
            }
            if ((declaringType == typeof(NMultiplayerSubmenu) && method?.Name == "StartHostAsync") ||
                (declaringType?.DeclaringType == typeof(NMultiplayerSubmenu) &&
                 declaringType.Name.Contains("<StartHostAsync>", StringComparison.Ordinal)))
            {
                return true;
            }
            if (declaringType == typeof(NMultiplayerHostSubmenu) &&
                method?.Name == nameof(NMultiplayerHostSubmenu.StartHostAsync))
            {
                return true;
            }
            if (declaringType?.DeclaringType == typeof(NMultiplayerHostSubmenu) &&
                declaringType.Name.Contains(
                    nameof(NMultiplayerHostSubmenu.StartHostAsync),
                    StringComparison.Ordinal))
            {
                return true;
            }
        }
        return false;
    }

    internal static bool ResolveHostPlatform(
        bool nativeSteamInitialized,
        bool relayUsable,
        bool hostSubmenuStartup) =>
        nativeSteamInitialized ||
        relayUsable && hostSubmenuStartup;

    internal static bool ShouldSuppressFastMp(
        string key,
        bool relayUsable,
        bool hostSubmenuStartup) =>
        key == "fastmp" &&
        relayUsable &&
        hostSubmenuStartup;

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
            if (RelaySaveIdentity.TryGetHistoryPlayerName(playerId, out string historyName) &&
                RelayNameDirectory.IsDisplayName(historyName, playerId))
            {
                __result = historyName;
                return false;
            }

            if (RelayRoomCatalog.TryGetDisplayName(playerId, out string roomName))
            {
                __result = roomName;
                return false;
            }

            if (platformType == PlatformType.None && RelayNameDirectory.TryGet(playerId, out string relayName))
            {
                __result = relayName;
                return false;
            }

            if (RelayLobbyTools.TryGetPlayerName(platformType, playerId, out string name))
            {
                __result = name;
                return false;
            }

            if (RelaySteamNames.TryGet(playerId) is { } steamName)
            {
                __result = steamName;
                return false;
            }

            return true;
        }

        private static void Postfix(ulong playerId, ref string __result)
        {
            if (RelayNameDirectory.IsDisplayName(__result, playerId))
            {
                return;
            }

            RelaySteamNames.RequestInformation(playerId);
            __result = RelayText.Get("default.player");
            if (RunManager.Instance.DebugOnlyGetState() is { } run)
            {
                int position = RelaySettlementOrder.GetSettlementPosition(run.Players, playerId);
                if (position > 0)
                {
                    __result = RelayText.Get("default.player_number", position);
                }
            }
        }
    }
}
