using System.Globalization;
using System.Text.Json.Nodes;
using Godot;
using HarmonyLib;
using MegaCrit.Sts2.Core.Multiplayer.Game;
using MegaCrit.Sts2.Core.Nodes.Screens.RunHistoryScreen;
using MegaCrit.Sts2.Core.Platform;
using MegaCrit.Sts2.Core.Platform.Steam;
using MegaCrit.Sts2.Core.Runs;
using MegaCrit.Sts2.Core.Saves;
using MegaCrit.Sts2.Core.Saves.Managers;
using MegaCrit.Sts2.Core.Saves.Runs;

namespace Sts2RelayOptimizer;

internal static class RelaySaveIdentity
{
    private static readonly AsyncLocal<HistoryIdentity?> HistoryOverride = new();
    private static long? _canonicalizedRunStart;
    private static SerializableRun? _canonicalizedRun;

    public static IDisposable BeginHistoryScope(RunHistory history)
    {
        return new HistoryScope(ResolveHistoryIdentity(history));
    }

    public static bool TryGetHistoryPlayerName(
        ulong playerId,
        out string name)
    {
        HistoryIdentity? identity = HistoryOverride.Value;
        if (identity?.Names != null &&
            identity.Names.TryGetValue(playerId, out string? known) &&
            !string.IsNullOrWhiteSpace(known))
        {
            name = known;
            return true;
        }

        name = string.Empty;
        return false;
    }

    public static bool TryGetPlatformLocalPlayerId(
        PlatformType platformType,
        out ulong playerId)
    {
        playerId = 0;
        if (!RelayConfig.IsUsable || platformType != PlatformType.None)
        {
            return false;
        }

        if (HistoryOverride.Value?.LocalPlayerId is ulong historyPlayerId)
        {
            playerId = historyPlayerId;
            return true;
        }

        return TryGetLiveClientPlayerId(null, out playerId);
    }

    public static void CanonicalizeForLocalPersistence(ref SerializableRun run)
    {
        if (_canonicalizedRunStart == run.StartTime &&
            _canonicalizedRun != null)
        {
            run = _canonicalizedRun;
            return;
        }
        if (!RelayConfig.IsUsable ||
            run.PlatformType != PlatformType.None ||
            run.Players.Count == 0)
        {
            return;
        }

        List<ulong> playerIds = run.Players.Select(player => player.NetId).ToList();
        if (!TryGetLiveClientPlayerId(playerIds, out ulong localPlayerId) ||
            localPlayerId == 1 ||
            !playerIds.Contains(1UL))
        {
            return;
        }

        try
        {
            Dictionary<ulong, ulong> mapping = new()
            {
                [1] = localPlayerId,
                [localPlayerId] = 1
            };
            run = RemapSerializableRun(run, mapping);
            _canonicalizedRunStart = run.StartTime;
            _canonicalizedRun = run;
            RelaySaveSlots.MarkLocalHistoryCanonicalized(
                run.StartTime,
                localPlayerId);
            RelayLog.Info(
                $"客机通关记录已规范化：本机 {localPlayerId} 映射为 1，原房主 1 映射为 {localPlayerId}。");
        }
        catch (Exception error)
        {
            RelayLog.Error($"规范化客机通关记录失败：{error}");
        }
    }

    internal static JsonNode RemapPlayerIds(
        JsonNode root,
        IReadOnlyDictionary<ulong, ulong> mapping,
        bool clone = true)
    {
        JsonNode target = clone
            ? JsonNode.Parse(root.ToJsonString())
                ?? throw new InvalidDataException("无法复制多人存档 JSON。")
            : root;
        ReplaceIds(target, mapping);
        return target;
    }

    private static SerializableRun RemapSerializableRun(
        SerializableRun run,
        IReadOnlyDictionary<ulong, ulong> mapping)
    {
        JsonNode root = JsonNode.Parse(SaveManager.ToJson(run))
            ?? throw new InvalidDataException("无法读取多人存档 JSON。");
        JsonNode remapped = RemapPlayerIds(root, mapping, clone: false);
        ReadSaveResult<SerializableRun> rebuilt =
            SaveManager.FromJson<SerializableRun>(remapped.ToJsonString());
        if (!rebuilt.Success || rebuilt.SaveData == null)
        {
            throw new InvalidDataException(
                rebuilt.ErrorMessage ?? "多人存档重映射后无法读取。");
        }
        return rebuilt.SaveData;
    }

    private static HistoryIdentity? ResolveHistoryIdentity(RunHistory history)
    {
        if (!RelayConfig.IsUsable ||
            history.PlatformType != PlatformType.None ||
            history.Players.Count == 0)
        {
            return null;
        }

        List<ulong> playerIds = history.Players.Select(player => player.Id).ToList();
        RelaySaveSlots.TryGetPlayerNames(
            history.StartTime,
            out IReadOnlyDictionary<ulong, string> ledgerNames);
        ulong? rememberedPlayerId =
            RelaySaveSlots.TryGetLocalPlayerId(history.StartTime, out ulong savedPlayerId)
                ? savedPlayerId
                : null;
        bool locallyCanonicalized =
            _canonicalizedRunStart == history.StartTime ||
            RelaySaveSlots.IsLocalHistoryCanonicalized(history.StartTime);
        if (locallyCanonicalized)
        {
            return new HistoryIdentity(
                playerIds.Contains(1UL) ? 1UL : null,
                MapHistoryNames(
                    rememberedPlayerId,
                    locallyCanonicalized: true,
                    ledgerNames));
        }
        if (TryGetLiveClientPlayerId(playerIds, out ulong livePlayerId))
        {
            return new HistoryIdentity(livePlayerId, ledgerNames);
        }

        ulong? clientPlayerId =
            RelayConfig.TryGetClientNetId(out ulong configuredPlayerId)
                ? configuredPlayerId
                : null;
        ulong? steamPlayerId = GetLocalSteamPlayerId();
        if (TrySelectLocalPlayerId(
                playerIds,
                livePlayerId: null,
                rememberedPlayerId,
                clientPlayerId,
                steamPlayerId,
                out ulong selectedPlayerId))
        {
            return new HistoryIdentity(
                selectedPlayerId,
                MapHistoryNames(
                    rememberedPlayerId,
                    locallyCanonicalized: false,
                    ledgerNames));
        }

        if (!playerIds.Contains(1UL))
        {
            return null;
        }
        return new HistoryIdentity(
            1,
            MapHistoryNames(
                rememberedPlayerId,
                locallyCanonicalized: false,
                ledgerNames));
    }

    private static IReadOnlyDictionary<ulong, string>? MapHistoryNames(
        ulong? rememberedPlayerId,
        bool locallyCanonicalized,
        IReadOnlyDictionary<ulong, string> ledgerNames)
    {
        if (ledgerNames.Count == 0)
        {
            return null;
        }
        if (!locallyCanonicalized ||
            !rememberedPlayerId.HasValue ||
            rememberedPlayerId.Value == 1)
        {
            return ledgerNames;
        }

        Dictionary<ulong, string> canonicalNames = new(ledgerNames);
        if (ledgerNames.TryGetValue(rememberedPlayerId.Value, out string? localName))
        {
            canonicalNames[1] = localName;
        }
        if (ledgerNames.TryGetValue(1, out string? hostName))
        {
            canonicalNames[rememberedPlayerId.Value] = hostName;
        }
        return canonicalNames;
    }

    internal static bool TrySelectLocalPlayerId(
        IReadOnlyList<ulong> playerIds,
        ulong? livePlayerId,
        ulong? rememberedPlayerId,
        ulong? clientPlayerId,
        ulong? steamPlayerId,
        out ulong playerId)
    {
        foreach (ulong? candidate in new[]
                 {
                     livePlayerId,
                     rememberedPlayerId,
                     clientPlayerId,
                     steamPlayerId
                 })
        {
            if (candidate.HasValue && playerIds.Contains(candidate.Value))
            {
                playerId = candidate.Value;
                return true;
            }
        }

        playerId = 0;
        return false;
    }

    private static bool TryGetLiveClientPlayerId(
        IEnumerable<ulong>? playerIds,
        out ulong playerId)
    {
        playerId = 0;
        RunManager runManager = RunManager.Instance;
        if (!RelayConfig.IsUsable ||
            !runManager.IsInProgress ||
            runManager.NetService.Type != NetGameType.Client)
        {
            return false;
        }

        ulong localPlayerId = runManager.NetService.NetId;
        if (playerIds != null && !playerIds.Contains(localPlayerId))
        {
            return false;
        }

        playerId = localPlayerId;
        return playerId > 1;
    }

    private static ulong? GetLocalSteamPlayerId()
    {
        try
        {
            if (!SteamInitializer.Initialized)
            {
                return null;
            }
            ulong playerId = PlatformUtil.GetLocalPlayerId(PlatformType.Steam);
            return playerId > 1 ? playerId : null;
        }
        catch
        {
            return null;
        }
    }

    private static void ReplaceIds(
        JsonNode node,
        IReadOnlyDictionary<ulong, ulong> mapping)
    {
        if (node is JsonObject obj)
        {
            List<string> keys = obj.Select(pair => pair.Key).ToList();
            foreach (string key in keys)
            {
                JsonNode? child = obj[key];
                if (child is JsonValue value &&
                    IsPlayerIdProperty(key) &&
                    TryReadId(value, out ulong id) &&
                    mapping.TryGetValue(id, out ulong replacement))
                {
                    obj[key] = JsonValue.Create(replacement);
                    continue;
                }
                if (child != null)
                {
                    ReplaceIds(child, mapping);
                }
            }
        }
        else if (node is JsonArray array)
        {
            foreach (JsonNode? child in array)
            {
                if (child != null)
                {
                    ReplaceIds(child, mapping);
                }
            }
        }
    }

    private static bool IsPlayerIdProperty(string key)
    {
        string normalized = key
            .Replace("_", "", StringComparison.Ordinal)
            .ToLowerInvariant();
        return normalized is "netid" or "playerid";
    }

    private static bool TryReadId(JsonValue value, out ulong id)
    {
        if (value.TryGetValue(out id))
        {
            return true;
        }
        return value.TryGetValue(out string? text) &&
            ulong.TryParse(
                text,
                NumberStyles.None,
                CultureInfo.InvariantCulture,
                out id);
    }

    private sealed record HistoryIdentity(
        ulong? LocalPlayerId,
        IReadOnlyDictionary<ulong, string>? Names);

    private sealed class HistoryScope : IDisposable
    {
        private readonly HistoryIdentity? _previous;
        private int _disposed;

        public HistoryScope(HistoryIdentity? identity)
        {
            _previous = HistoryOverride.Value;
            HistoryOverride.Value = identity;
        }

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) == 0)
            {
                HistoryOverride.Value = _previous;
            }
        }
    }
}

internal static class RelaySaveIdentityPatches
{
    [HarmonyPatch(
        typeof(ProgressSaveManager),
        nameof(ProgressSaveManager.UpdateWithRunData))]
    private static class ProgressIdentityPatch
    {
        private static void Prefix(ref SerializableRun serializableRun)
        {
            RelaySaveIdentity.CanonicalizeForLocalPersistence(
                ref serializableRun);
        }
    }

    [HarmonyPatch(
        typeof(RunHistoryUtilities),
        nameof(RunHistoryUtilities.CreateRunHistoryEntry))]
    private static class HistoryIdentityPatch
    {
        private static void Prefix(ref SerializableRun run)
        {
            RelaySaveIdentity.CanonicalizeForLocalPersistence(ref run);
        }
    }

    [HarmonyPatch(typeof(NRunHistory), "DisplayRun")]
    private static class HistoryDisplayIdentityPatch
    {
        private static void Prefix(
            RunHistory history,
            out IDisposable? __state)
        {
            __state = RelaySaveIdentity.BeginHistoryScope(history);
        }

        private static void Finalizer(IDisposable? __state)
        {
            __state?.Dispose();
        }
    }

    [HarmonyPatch(
        typeof(PlatformUtil),
        nameof(PlatformUtil.GetLocalPlayerId))]
    private static class PlatformIdentityPatch
    {
        private static bool Prefix(
            PlatformType platformType,
            ref ulong __result)
        {
            if (!RelaySaveIdentity.TryGetPlatformLocalPlayerId(
                    platformType,
                    out ulong playerId))
            {
                return true;
            }
            __result = playerId;
            return false;
        }
    }

    [HarmonyPatch(typeof(RunManager), "InitializeShared")]
    private static class RecordRunIdentityPatch
    {
        private static void Postfix(RunManager __instance)
        {
            if (!RelayConfig.IsUsable ||
                __instance.NetService.Type == NetGameType.Singleplayer ||
                __instance.NetService.Platform != PlatformType.None)
            {
                return;
            }

            try
            {
                Callable.From(RelaySaveSlots.RecordCurrentRun).CallDeferred();
            }
            catch
            {
            }
        }
    }
}
