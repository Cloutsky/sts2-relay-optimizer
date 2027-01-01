using System.Globalization;
using System.Reflection;
using Godot;
using HarmonyLib;
using MegaCrit.Sts2.Core.Helpers;
using MegaCrit.Sts2.Core.Entities.Save;
using MegaCrit.Sts2.Core.Modding;
using MegaCrit.Sts2.Core.Multiplayer;
using MegaCrit.Sts2.Core.Platform;
using MegaCrit.Sts2.Core.Platform.Steam;
using MegaCrit.Sts2.Core.Runs;
using MegaCrit.Sts2.Core.Saves;
using MegaCrit.Sts2.Core.Saves.Managers;

namespace Sts2RelayOptimizer;

internal static class RelayMultiplayerArchive
{
    private const string FileName = RunSaveManager.multiplayerRunSaveFileName;
    private const string ArchiveDirectory = "relay_mp_history";
    private static readonly SemaphoreSlim WriteLock = new(1, 1);
    private static readonly AsyncLocal<string?> SelectedArchive = new();
    private static readonly FieldInfo StoreField = AccessTools.Field(typeof(SaveManager), "_saveStore");
    private static readonly FieldInfo RunStartField = AccessTools.Field(typeof(RunManager), "_startTime");

    internal sealed record Entry(string Path, SerializableRun Run, DateTimeOffset SavedAt, bool AbandonPending);

    private static ISaveStore Store => (ISaveStore)StoreField.GetValue(SaveManager.Instance)!;

    private static string PreferredPath(int profile) => RunSaveManager.GetRunSavePath(profile, FileName,
        ModManager.GetLoadedMods().Any(mod => mod.manifest?.id != "sts2_relay_optimizer") ? null : false);

    private static string GetArchiveDirectory(int profile) =>
        Path.Combine(Path.GetDirectoryName(PreferredPath(profile))!, ArchiveDirectory);

    private static string GetArchivePath(int profile, long startTime) =>
        Path.Combine(GetArchiveDirectory(profile), startTime.ToString(CultureInfo.InvariantCulture) + ".save");

    private static bool HasFile(ISaveStore store, string path) =>
        store.FileExists(path) || store.FileExists(path + ".backup");

    private static string ExistingSlot(ISaveStore store, int profile)
    {
        string preferred = PreferredPath(profile);
        string legacy = RunSaveManager.GetRunSavePath(profile, FileName);
        return !HasFile(store, preferred) && legacy != preferred && HasFile(store, legacy) ? legacy : preferred;
    }

    private static bool IsFinished(ISaveStore store, int profile, long startTime)
    {
        string name = startTime.ToString(CultureInfo.InvariantCulture) + ".run";
        return store.FileExists(Path.Combine(RunHistorySaveManager.GetHistoryPath(profile, true), name)) ||
               store.FileExists(Path.Combine(RunHistorySaveManager.GetHistoryPath(profile, false), name));
    }

    internal static IReadOnlyList<Entry> List(bool preview = false)
    {
        ISaveStore store = Store;
        int profile = SaveManager.Instance.CurrentProfileId;
        string directory = GetArchiveDirectory(profile);
        if (!store.DirectoryExists(directory))
        {
            return [];
        }

        string current = ExistingSlot(store, profile);
        long? activeId = (ReadRaw(store, current) ?? ReadRaw(store, current + ".backup"))?.StartTime;
        if (preview && activeId == null && HasFile(store, current))
            throw new InvalidDataException("无法确认最新多人存档。");
        List<Entry> entries = [];
        foreach (string name in store.GetFilesInDirectory(directory))
        {
            if (!name.EndsWith(".save", StringComparison.Ordinal) ||
                !long.TryParse(Path.GetFileNameWithoutExtension(name), NumberStyles.None,
                    CultureInfo.InvariantCulture, out long id))
            {
                continue;
            }
            string path = Path.Combine(directory, name);
            if (IsFinished(store, profile, id))
            {
                if (preview) continue;
                // A previous interruption can leave a run file alongside its finalized history.
                store.DeleteFile(path);
                store.DeleteFile(path + ".abandon-counted");
                continue;
            }
            if (id == activeId)
            {
                if (preview) continue;
                // Resume can leave this filename behind if the process stopped after publishing the new current file.
                store.DeleteFile(path);
                continue;
            }
            if (ReadRaw(store, path) is { } run && run.StartTime == id)
            {
                entries.Add(new Entry(path, run, store.GetLastModifiedTime(path),
                    store.FileExists(path + ".abandon-counted")));
            }
            else if (preview) throw new InvalidDataException("无法读取历史存档。");
        }
        return entries.OrderByDescending(entry => entry.SavedAt)
            .ThenByDescending(entry => entry.Run.StartTime).ToArray();
    }

    internal sealed record DisablePlan(int Profile, long? Latest, long[] Losses);

    internal static DisablePlan PreviewDisable()
    {
        int profile = SaveManager.Instance.CurrentProfileId;
        string path = ExistingSlot(Store, profile);
        var entries = List(preview: true);
        long? latest = (ReadRaw(Store, path) ?? ReadRaw(Store, path + ".backup"))?.StartTime
            ?? entries.FirstOrDefault(e => !e.AbandonPending)?.Run.StartTime;
        return new DisablePlan(profile, latest, entries.Select(e => e.Run.StartTime)
            .Where(id => id != latest).Order().ToArray());
    }

    internal static void Disable(DisablePlan confirmed)
    {
        if (!WriteLock.Wait(0)) throw new IOException("多人存档正在写入。");
        try
        {
            var plan = PreviewDisable();
            if (plan.Profile != confirmed.Profile || plan.Latest != confirmed.Latest ||
                !plan.Losses.SequenceEqual(confirmed.Losses) || RunManager.Instance.IsInProgress)
                throw new InvalidOperationException("多人存档已变化，请重新确认。");

            // Validate every selected file before counting the first loss.
            var pending = new List<(Entry Entry, SerializableRun Run)>();
            foreach (var entry in List(preview: true).Where(e => plan.Losses.Contains(e.Run.StartTime)))
            {
                var run = LoadForHosting(entry, allowPendingAbandon: true);
                if (run == null || run.StartTime != entry.Run.StartTime || run.StartTime == plan.Latest ||
                    run.Players.Count < 2 || run.Players.All(p => p.NetId != PlatformUtil.GetLocalPlayerId(run.PlatformType)))
                    throw new InvalidDataException("无法确认历史存档的本机席位。");
                pending.Add((entry, run));
            }
            if (pending.Count != plan.Losses.Length) throw new IOException("历史存档已变化。");
            PromoteLatestIfEmpty();
            string activePath = ExistingSlot(Store, plan.Profile);
            var active = ReadRaw(Store, activePath) ?? ReadRaw(Store, activePath + ".backup");
            if (active?.StartTime != plan.Latest) throw new IOException("最新多人存档已变化。");
            foreach (var (entry, run) in pending)
            {
                string? previous = SelectedArchive.Value;
                SelectedArchive.Value = entry.Path;
                try
                {
                    int streak = AscensionHelper.GetDreadStreak(run);
                    if (!entry.AbandonPending && !SaveManager.Instance.UpdateProgressWithRunData(run, false).success)
                        throw new IOException("写入失败统计未成功。");
                    RunHistoryUtilities.CreateRunHistoryEntry(run, false, true, streak, run.PlatformType);
                    if (!IsFinished(Store, plan.Profile, run.StartTime)) throw new IOException("弃局记录未保存。");
                    SaveManager.Instance.DeleteCurrentMultiplayerRun();
                    if (HasFile(Store, entry.Path)) throw new IOException("历史存档未清理。");
                }
                finally { SelectedArchive.Value = previous; }
            }
            RelayConfig.SetMultipleSaves(plan.Profile, false);
        }
        finally { WriteLock.Release(); }
    }

    private static SerializableRun? ReadRaw(ISaveStore store, string path) =>
        store.FileExists(path) && store.ReadFile(path) is { } json
            ? SaveManager.FromJson<SerializableRun>(json).SaveData
            : null;

    internal static async Task WithArchiveAsync(Entry entry, Func<Task> action)
    {
        string? previous = SelectedArchive.Value;
        SelectedArchive.Value = entry.Path;
        try
        {
            await action();
        }
        finally
        {
            SelectedArchive.Value = previous;
        }
    }

    internal static SerializableRun? LoadForHosting(Entry entry, bool allowPendingAbandon = false)
    {
        if (!allowPendingAbandon && Store.FileExists(entry.Path + ".abandon-counted"))
        {
            return null;
        }
        PlatformType platform = SteamInitializer.Initialized ? PlatformType.Steam : PlatformType.None;
        ulong localId = PlatformUtil.GetLocalPlayerId(platform);
        string? previous = SelectedArchive.Value;
        SelectedArchive.Value = entry.Path;
        try
        {
            return SaveManager.Instance.LoadAndCanonicalizeMultiplayerRunSave(localId).SaveData;
        }
        finally
        {
            SelectedArchive.Value = previous;
        }
    }

    internal static async Task MigrateCurrentSlotAsync()
    {
        ISaveStore store = Store;
        int profile = SaveManager.Instance.CurrentProfileId;
        string preferred = PreferredPath(profile);
        string legacy = RunSaveManager.GetRunSavePath(profile, FileName);
        if (preferred == legacy ||
            (ReadRaw(store, legacy) ?? ReadRaw(store, legacy + ".backup")) is not { } run)
        {
            return;
        }
        if (!HasFile(store, preferred))
        {
            await SaveLatestAsync(store, profile, run, null);
        }
        else if (ReadRaw(store, preferred) is { } current && current.StartTime == run.StartTime)
        {
            // The base game can copy the plain slot on first modded startup.
            if (run.SaveTime > current.SaveTime)
            {
                await SaveLatestAsync(store, profile, run, null);
            }
            store.DeleteFile(legacy);
            store.DeleteFile(legacy + ".backup");
        }
    }

    private static async Task SaveLatestAsync(
        ISaveStore store, int profile, SerializableRun incoming, Action? saved)
    {
        await WriteLock.WaitAsync();
        string? temporary = null;
        try
        {
            string destination = PreferredPath(profile);
            string source = ExistingSlot(store, profile);
            string sourceFile = source;
            SerializableRun? displaced = ReadRaw(store, source);
            if (displaced == null && HasFile(store, source))
            {
                sourceFile = source + ".backup";
                displaced = ReadRaw(store, sourceFile);
            }
            if (displaced == null && HasFile(store, source))
            {
                throw new IOException("The current multiplayer save could not be read.");
            }

            SerializableRun run = CanonicalizeHostForDisk(incoming);
            if (IsFinished(store, profile, run.StartTime))
            {
                return;
            }
            string latestFile = ProjectSettings.GlobalizePath(store.GetFullPath(destination));
            Directory.CreateDirectory(Path.GetDirectoryName(latestFile)!);
            temporary = latestFile + ".tmp";
            await File.WriteAllTextAsync(temporary, SaveManager.ToJson(run));
            using (FileStream stream = new(temporary, FileMode.Open, System.IO.FileAccess.ReadWrite))
            {
                stream.Flush(flushToDisk: true);
            }

            string? archive = RelayConfig.MultipleSaves(profile) && displaced != null && displaced.StartTime != run.StartTime &&
                              !IsFinished(store, profile, displaced.StartTime)
                ? GetArchivePath(profile, displaced.StartTime) : null;
            if (archive != null)
            {
                store.CreateDirectory(GetArchiveDirectory(profile));
            }

            // Commit the new active save and move the displaced file to its own slot in one replacement.
            if (archive != null && sourceFile == destination && File.Exists(latestFile))
            {
                File.Replace(temporary, latestFile, ProjectSettings.GlobalizePath(store.GetFullPath(archive)));
            }
            else
            {
                File.Move(temporary, latestFile, overwrite: true);
                if (archive != null)
                {
                    File.Move(ProjectSettings.GlobalizePath(store.GetFullPath(sourceFile)),
                        ProjectSettings.GlobalizePath(store.GetFullPath(archive)), overwrite: true);
                }
            }

            store.DeleteFile(destination + ".backup");
            if (source != destination)
            {
                store.DeleteFile(source);
                store.DeleteFile(source + ".backup");
            }
            // Resuming an archived run consumes that slot after the native write has succeeded.
            ISaveStore local = store is CloudSaveStore cloud ? cloud.LocalStore : store;
            local.DeleteFile(GetArchivePath(profile, run.StartTime));
            if (store is CloudSaveStore cloudStore && cloudStore.HasUserEnabledCloudSync())
            {
                await cloudStore.OverwriteCloudWithLocal(destination);
            }
            saved?.Invoke();
        }
        finally
        {
            try
            {
                if (temporary != null)
                {
                    File.Delete(temporary);
                }
            }
            finally
            {
                WriteLock.Release();
            }
        }
    }

    private static SerializableRun CanonicalizeHostForDisk(SerializableRun save)
    {
        if (save.PlatformType != PlatformType.None ||
            RelaySaveIdentity.GetLocalSteamPlayerId() is not ulong steamId ||
            save.Players.All(player => player.NetId != 1))
        {
            return save;
        }

        if (save.Players.Any(player => player.NetId == steamId))
        {
            return save;
        }
        SerializableRun remapped = RelaySaveSlots.RemapPlayerId(save, 1, steamId);
        remapped.PlatformType = PlatformType.Steam;
        return remapped;
    }

    internal static void PromoteLatestIfEmpty()
    {
        ISaveStore store = Store;
        int profile = SaveManager.Instance.CurrentProfileId;
        string destination = PreferredPath(profile);
        if (!RelayConfig.MultipleSaves(profile) || HasFile(store, ExistingSlot(store, profile)) ||
            List().FirstOrDefault(entry => !entry.AbandonPending) is not { } newest)
        {
            return;
        }
        ISaveStore local = store is CloudSaveStore cloud ? cloud.LocalStore : store;
        local.RenameFile(newest.Path, destination);
        if (store is CloudSaveStore cloudStore && cloudStore.HasUserEnabledCloudSync())
        {
            _ = MegaCrit.Sts2.Core.Helpers.TaskHelper.RunSafely(cloudStore.OverwriteCloudWithLocal(destination));
        }
    }

    [HarmonyPatch(typeof(RunSaveManager), "CurrentMultiplayerRunSavePath", MethodType.Getter)]
    private static class ResolveSlotPatch
    {
        private static void Postfix(ISaveStore ____saveStore, IProfileIdProvider ____profileIdProvider, ref string __result) =>
            __result = SelectedArchive.Value ?? ExistingSlot(____saveStore, ____profileIdProvider.CurrentProfileId);
    }

    [HarmonyPatch(typeof(RunSaveManager), nameof(RunSaveManager.SaveRun), [typeof(SerializableRun), typeof(bool)])]
    private static class SavePatch
    {
        private static bool Prefix(SerializableRun save, bool isMultiplayer, ISaveStore ____saveStore,
            IProfileIdProvider ____profileIdProvider, Action? ___Saved, ref Task __result)
        {
            if (!isMultiplayer || ____saveStore is not (GodotFileIo or CloudSaveStore))
            {
                return true;
            }
            __result = SaveLatestAsync(____saveStore, ____profileIdProvider.CurrentProfileId, save, ___Saved);
            return false;
        }
    }

    [HarmonyPatch(typeof(RunSaveManager), nameof(RunSaveManager.DeleteCurrentMultiplayerRun))]
    private static class DeletePatch
    {
        private static bool Prefix(ISaveStore ____saveStore, IProfileIdProvider ____profileIdProvider,
            out long? __state)
        {
            __state = null;
            int profile = ____profileIdProvider.CurrentProfileId;
            if (SelectedArchive.Value is { } archive)
            {
                if (long.TryParse(Path.GetFileNameWithoutExtension(archive), NumberStyles.None,
                    CultureInfo.InvariantCulture, out long id) && IsFinished(____saveStore, profile, id))
                {
                    __state = id;
                    return true;
                }
                return false;
            }
            string current = ExistingSlot(____saveStore, profile);
            SerializableRun? active = ReadRaw(____saveStore, current) ?? ReadRaw(____saveStore, current + ".backup");
            RunManager run = RunManager.Instance;
            if (run.IsInProgress && run.NetService is NetHostGameService &&
                RunStartField.GetValue(run) is long runningId)
            {
                return active == null || active.StartTime == runningId;
            }
            __state = active?.StartTime;
            return true;
        }

        private static void Postfix(ISaveStore ____saveStore, long? __state)
        {
            if (__state is long finished)
            {
                if (SelectedArchive.Value is { } archive && !____saveStore.FileExists(archive))
                {
                    ____saveStore.DeleteFile(archive + ".abandon-counted");
                }
                RelayReturnStore.EndSavedRun(finished);
                _ = MegaCrit.Sts2.Core.Helpers.TaskHelper.RunSafely(RelayReturnStore.FlushFinishedAsync());
            }
            if (SelectedArchive.Value == null && ReferenceEquals(____saveStore, Store))
            {
                PromoteLatestIfEmpty();
            }
        }
    }

    [HarmonyPatch(typeof(SaveManager), nameof(SaveManager.UpdateProgressWithRunData))]
    private static class ArchivedLossPatch
    {
        private static bool Prefix(bool victory, ref PostRunProgressUpdateResult __result, out string? __state)
        {
            __state = null;
            if (victory || SelectedArchive.Value is not { } archive)
            {
                return true;
            }
            string marker = ProjectSettings.GlobalizePath(Store.GetFullPath(archive + ".abandon-counted"));
            if (File.Exists(marker))
            {
                // The game's history write can be retried after its progress write already succeeded.
                __result = default;
                return false;
            }
            __state = marker;
            return true;
        }

        private static void Postfix(string? __state, PostRunProgressUpdateResult __result)
        {
            if (__state != null && __result.success)
            {
                using FileStream marker = new(__state, FileMode.CreateNew, System.IO.FileAccess.Write, FileShare.None);
                marker.Flush(flushToDisk: true);
            }
        }
    }
}
