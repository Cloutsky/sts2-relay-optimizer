using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using Godot;
using HarmonyLib;
using MegaCrit.Sts2.Core.Entities.Players;
using MegaCrit.Sts2.Core.Models;
using MegaCrit.Sts2.Core.Nodes.Screens.MainMenu;
using MegaCrit.Sts2.Core.Platform;
using MegaCrit.Sts2.Core.Platform.Steam;
using MegaCrit.Sts2.Core.Runs;
using MegaCrit.Sts2.Core.Saves;
using MegaCrit.Sts2.Core.Saves.Runs;

namespace Sts2RelayOptimizer;

internal static class RelaySaveSlots
{
    private static readonly object Sync = new();
    private static IReadOnlyList<RelaySavedSlot> _pending = Array.Empty<RelaySavedSlot>();
    private static long? _pendingStartTime;
    private static string? _ledgerPath;

    internal sealed class SaveLedger
    {
        public Dictionary<string, List<RelaySavedSlotEntry>> Runs { get; set; } = new();
    }

    internal sealed class RelaySavedSlotEntry
    {
        public string NetId { get; set; } = string.Empty;
        public string Name { get; set; } = string.Empty;
        public string Character { get; set; } = string.Empty;
        public bool IsHost { get; set; }
    }

    public static IReadOnlyList<RelaySavedSlot> ConsumePending()
    {
        lock (Sync)
        {
            IReadOnlyList<RelaySavedSlot> slots = _pending;
            _pending = Array.Empty<RelaySavedSlot>();
            _pendingStartTime = null;
            return slots;
        }
    }

    public static async Task<IReadOnlyList<RelaySavedSlot>> ConsumePendingResolvedAsync(
        CancellationToken cancellationToken)
    {
        IReadOnlyList<RelaySavedSlot> pending;
        long? startTime;
        lock (Sync)
        {
            pending = _pending;
            startTime = _pendingStartTime;
            _pending = Array.Empty<RelaySavedSlot>();
            _pendingStartTime = null;
        }
        if (pending.Count == 0)
        {
            return pending;
        }

        IReadOnlyDictionary<ulong, string> steamNames =
            await RelaySteamNames.ResolveAsync(
                pending.Where(slot => !slot.IsHost).Select(slot => slot.NetId),
                cancellationToken);
        string? localSteamName = RelaySteamNames.LocalNickname;
        List<RelaySavedSlot> resolved = new(pending.Count);
        foreach (RelaySavedSlot slot in pending)
        {
            string name = slot.IsHost && !string.IsNullOrWhiteSpace(localSteamName)
                ? localSteamName
                : steamNames.TryGetValue(slot.NetId, out string? steamName)
                    ? steamName
                    : slot.Name;
            RelaySavedSlot updated = slot with { Name = name };
            resolved.Add(updated);
            RelayNameDirectory.Register(updated.NetId, updated.Name);
        }

        if (startTime.HasValue)
        {
            Record(startTime.Value, resolved);
        }
        return resolved;
    }

    public static void PrepareHostSave(ref SerializableRun run)
    {
        if (!RelayConfig.IsUsable || run.Players.Count == 0)
        {
            return;
        }

        ulong currentSteamId = 0;
        try
        {
            if (SteamInitializer.Initialized)
            {
                currentSteamId = PlatformUtil.GetLocalPlayerId(PlatformType.Steam);
            }
        }
        catch
        {
        }

        SerializablePlayer? host = currentSteamId > 1
            ? run.Players.FirstOrDefault(player => player.NetId == currentSteamId)
            : null;
        host ??= run.Players.FirstOrDefault(player => player.NetId == 1);
        if (host == null)
        {
            RelayLog.Warn("多人存档中没有可映射到本机房主的玩家槽位。");
            return;
        }

        Dictionary<ulong, string> ledgerNames = LoadNames(run.StartTime);
        List<RelaySavedSlot> slots = new();
        foreach (SerializablePlayer player in run.Players)
        {
            bool isHost = player.NetId == host.NetId;
            string name = isHost
                ? RelaySteamNames.LocalNickname ?? RelayConfig.EffectiveNickname
                : ResolvePlayerName(player.NetId, ledgerNames);
            RelaySavedSlot slot = new(
                isHost ? 1 : player.NetId,
                name,
                player.CharacterId?.Entry ?? "UNKNOWN",
                isHost);
            slots.Add(slot);
            RelayNameDirectory.Register(slot.NetId, slot.Name);
            if (!isHost)
            {
                RelaySteamNames.RequestInformation(player.NetId);
            }
        }

        ulong oldHostId = host.NetId;
        if (oldHostId != 1)
        {
            try
            {
                run = RemapPlayerId(run, oldHostId, 1);
                RelayLog.Info($"多人存档房主槽位已从 {oldHostId} 映射为 1。");
            }
            catch (Exception error)
            {
                RelayLog.Error($"重映射多人存档房主 ID 失败：{error}");
                return;
            }
        }

        lock (Sync)
        {
            _pending = slots;
            _pendingStartTime = run.StartTime;
        }
        RelayNameDirectory.Register(1, RelayConfig.EffectiveNickname);
        Record(run.StartTime, slots);
    }

    public static void RecordCurrentRun()
    {
        try
        {
            RunState? state = RunManager.Instance.DebugOnlyGetState();
            if (state == null || !RunManager.Instance.IsInProgress)
            {
                return;
            }
            SerializableRun save = RunManager.Instance.ToSave(null);
            List<RelaySavedSlot> slots = new();
            ulong localId = RunManager.Instance.NetService.NetId;
            foreach (Player player in state.Players)
            {
                string name = RelayNameDirectory.TryGet(player.NetId, out string known)
                    ? known
                    : ResolvePlayerName(player.NetId, new Dictionary<ulong, string>());
                slots.Add(new RelaySavedSlot(
                    player.NetId,
                    name,
                    player.Character.Id.Entry,
                    player.NetId == localId));
            }
            Record(save.StartTime, slots);
        }
        catch (Exception error)
        {
            RelayLog.Warn($"记录多人存档槽位名称失败：{error.Message}");
        }
    }

    public static void Record(long startTime, IEnumerable<RelaySavedSlot> slots)
    {
        try
        {
            lock (Sync)
            {
                SaveLedger ledger = LoadLedgerUnsafe();
                ledger.Runs[startTime.ToString(CultureInfo.InvariantCulture)] = slots
                    .Select(slot => new RelaySavedSlotEntry
                    {
                        NetId = slot.NetId.ToString(CultureInfo.InvariantCulture),
                        Name = slot.Name,
                        Character = slot.Character,
                        IsHost = slot.IsHost
                    })
                    .ToList();
                SaveLedgerUnsafe(ledger);
            }
        }
        catch (Exception error)
        {
            RelayLog.Warn($"保存多人存档槽位名称失败：{error.Message}");
        }
    }

    private static Dictionary<ulong, string> LoadNames(long startTime)
    {
        lock (Sync)
        {
            SaveLedger ledger = LoadLedgerUnsafe();
            if (!ledger.Runs.TryGetValue(
                    startTime.ToString(CultureInfo.InvariantCulture),
                    out List<RelaySavedSlotEntry>? saved))
            {
                return new Dictionary<ulong, string>();
            }
            Dictionary<ulong, string> names = new();
            foreach (RelaySavedSlotEntry slot in saved)
            {
                if (ulong.TryParse(slot.NetId, out ulong netId) &&
                    !string.IsNullOrWhiteSpace(slot.Name))
                {
                    names[netId] = slot.Name;
                }
            }
            return names;
        }
    }

    private static string ResolvePlayerName(ulong netId, IReadOnlyDictionary<ulong, string> ledger)
    {
        if (RelaySteamNames.TryGet(netId) is { } cachedSteamName)
        {
            return cachedSteamName;
        }
        if (ledger.TryGetValue(netId, out string? known) && !string.IsNullOrWhiteSpace(known))
        {
            return known;
        }
        try
        {
            if (SteamInitializer.Initialized)
            {
                string steamName = RelayConfig.SanitizeNickname(
                    PlatformUtil.GetPlayerNameRaw(PlatformType.Steam, netId));
                if (!string.IsNullOrWhiteSpace(steamName) &&
                    !string.Equals(steamName, netId.ToString(CultureInfo.InvariantCulture), StringComparison.Ordinal))
                {
                    return steamName;
                }
            }
        }
        catch
        {
        }
        return "未知玩家";
    }

    private static SerializableRun RemapPlayerId(SerializableRun run, ulong oldId, ulong newId)
    {
        JsonNode root = JsonNode.Parse(SaveManager.ToJson(run))
            ?? throw new InvalidDataException("无法读取多人存档 JSON。");
        ReplaceIds(root, oldId, newId);
        ReadSaveResult<SerializableRun> rebuilt =
            SaveManager.FromJson<SerializableRun>(root.ToJsonString());
        if (!rebuilt.Success || rebuilt.SaveData == null)
        {
            throw new InvalidDataException(rebuilt.ErrorMessage ?? "多人存档重映射后无法读取。");
        }
        return rebuilt.SaveData;
    }

    private static void ReplaceIds(JsonNode node, ulong oldId, ulong newId)
    {
        if (node is JsonObject obj)
        {
            List<string> keys = obj.Select(pair => pair.Key).ToList();
            foreach (string key in keys)
            {
                JsonNode? child = obj[key];
                if (child is JsonValue value && IsPlayerIdProperty(key) && TryReadId(value, out ulong id) && id == oldId)
                {
                    obj[key] = JsonValue.Create(newId);
                    continue;
                }
                if (child != null)
                {
                    ReplaceIds(child, oldId, newId);
                }
            }
        }
        else if (node is JsonArray array)
        {
            foreach (JsonNode? child in array)
            {
                if (child != null)
                {
                    ReplaceIds(child, oldId, newId);
                }
            }
        }
    }

    private static bool IsPlayerIdProperty(string key)
    {
        string normalized = key.Replace("_", "", StringComparison.Ordinal).ToLowerInvariant();
        return normalized is "netid" or "playerid";
    }

    private static bool TryReadId(JsonValue value, out ulong id)
    {
        if (value.TryGetValue(out id))
        {
            return true;
        }
        return value.TryGetValue(out string? text) &&
            ulong.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out id);
    }

    private static SaveLedger LoadLedgerUnsafe()
    {
        _ledgerPath ??= Path.Combine(
            Path.GetDirectoryName(GetConfigPath())!,
            "save-slots.json");
        if (!File.Exists(_ledgerPath))
        {
            return new SaveLedger();
        }
        return JsonSerializer.Deserialize<SaveLedger>(File.ReadAllText(_ledgerPath))
            ?? new SaveLedger();
    }

    private static void SaveLedgerUnsafe(SaveLedger ledger)
    {
        _ledgerPath ??= Path.Combine(
            Path.GetDirectoryName(GetConfigPath())!,
            "save-slots.json");
        Directory.CreateDirectory(Path.GetDirectoryName(_ledgerPath)!);
        string temporary = _ledgerPath + ".tmp-" + Guid.NewGuid().ToString("N");
        File.WriteAllText(
            temporary,
            JsonSerializer.Serialize(ledger, new JsonSerializerOptions { WriteIndented = true }));
        File.Move(temporary, _ledgerPath, overwrite: true);
    }

    private static string GetConfigPath()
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
}

internal static class RelaySavePatches
{
    [HarmonyPatch(typeof(NMultiplayerSubmenu), "StartHostAsync")]
    private static class HostStartLoadPatch
    {
        private static void Prefix(ref SerializableRun run)
        {
            RelaySaveSlots.PrepareHostSave(ref run);
        }
    }

    [HarmonyPatch(typeof(RunManager), nameof(RunManager.CanonicalizeSave))]
    private static class CanonicalizeHostIdPatch
    {
        private static void Prefix(SerializableRun save, ref ulong localPlayerId)
        {
            ulong requestedId = localPlayerId;
            if (!RelayConfig.IsUsable ||
                save.Players.Any(player => player.NetId == requestedId) ||
                save.Players.All(player => player.NetId != 1))
            {
                return;
            }
            RelayLog.Info($"多人存档已迁移为中转房主 ID，使用 1 代替 {localPlayerId} 校验。");
            localPlayerId = 1;
        }
    }
}

