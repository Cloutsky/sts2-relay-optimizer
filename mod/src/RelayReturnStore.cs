using System.Text.Json;
using System.Text.Json.Nodes;
using Godot;
using MegaCrit.Sts2.Core.Saves;

namespace Sts2RelayOptimizer;

internal sealed record RelayGuestReturn(string Host, int Port, string RoomId, ulong NetId, string HostName, string Key);
internal sealed record RelayHostReturn(string Host, int Port, string RoomId, long StartTime, string Key);
internal sealed record RelayFinishedReturn(
    string Host, int Port, string RoomId, string HostToken, string? HostKey = null, long StartTime = 0);

internal static class RelayReturnStore
{
    private static string PathFor(string kind) => Path.Combine(
        OS.GetUserDataDir(), "sts2_relay_optimizer",
        $"{kind}-{SaveManager.Instance.CurrentProfileId}.json");

    private static readonly SemaphoreSlim FinishLock = new(1, 1);

    internal static RelayGuestReturn? GetGuest() => Read<RelayGuestReturn>("return-guest");
    internal static void RememberGuest(RelayGuestReturn guest) => Write("return-guest", guest);
    internal static void ForgetGuest(string? expectedRoom = null)
    {
        if (expectedRoom == null || GetGuest()?.RoomId == expectedRoom)
        {
            Write<RelayGuestReturn>("return-guest", null);
        }
    }

    internal static RelayHostReturn? FindHost(string host, int port, long? startTime)
    {
        return ReadHostRuns().FirstOrDefault(room => room.StartTime == startTime && room.Port == port &&
            string.Equals(room.Host, host, StringComparison.OrdinalIgnoreCase));
    }

    internal static void RememberHost(RelayHostReturn host)
    {
        List<RelayHostReturn> runs = ReadHostRuns();
        runs.RemoveAll(room => room.StartTime == host.StartTime && room.Port == host.Port &&
            string.Equals(room.Host, host.Host, StringComparison.OrdinalIgnoreCase));
        runs.Add(host);
        WriteHostRuns(runs);
    }
    internal static void ForgetHost(string roomId)
    {
        List<RelayHostReturn> runs = ReadHostRuns();
        if (runs.RemoveAll(room => room.RoomId == roomId) > 0)
        {
            WriteHostRuns(runs);
        }
    }

    internal static void EndSavedRun(long startTime)
    {
        foreach (RelayHostReturn room in ReadHostRuns().Where(room => room.StartTime == startTime))
        {
            RememberFinished(new RelayFinishedReturn(room.Host, room.Port, room.RoomId,
                string.Empty, room.Key, room.StartTime));
        }
    }

    private static List<RelayHostReturn> ReadHostRuns() =>
        Read<List<RelayHostReturn>>("return-host-runs") ??
        (Read<RelayHostReturn>("return-host") is { } old ? [old] : []);

    private static void WriteHostRuns(List<RelayHostReturn> runs) =>
        Write("return-host-runs", runs);

    internal static void RememberFinished(RelayFinishedReturn finished)
    {
        Dictionary<string, RelayFinishedReturn> pending =
            Read<Dictionary<string, RelayFinishedReturn>>("return-finished") ?? new();
        pending[finished.RoomId] = finished;
        Write("return-finished", pending);
        ForgetHost(finished.RoomId);
    }

    internal static async Task FlushFinishedAsync()
    {
        await FinishLock.WaitAsync();
        try
        {
            if (Read<Dictionary<string, RelayFinishedReturn>>("return-finished") is not { } pending)
            {
                return;
            }
            foreach (RelayFinishedReturn finished in pending.Values)
            {
                try
                {
                    using CancellationTokenSource timeout = new(TimeSpan.FromSeconds(2));
                    JsonElement response = await RelayApi.PostControlAsync(finished.Host, finished.Port,
                        new JsonObject
                        {
                            ["action"] = "finish_return_run",
                            ["roomId"] = finished.RoomId,
                            ["hostToken"] = finished.HostToken,
                            ["abandonHostKey"] = finished.HostKey,
                            ["startTime"] = finished.StartTime.ToString()
                        }, timeout.Token);
                    RelayApi.EnsureOk(response);
                }
                catch (RelayServerRejectedException error) when (error.Code == "rejoin_denied")
                {
                    // The server has no matching generation to end.
                }
                catch (Exception error)
                {
                    RelayLog.Warn($"暂时无法同步对局结束：{error.GetType().Name}");
                    continue;
                }
                Dictionary<string, RelayFinishedReturn>? latest =
                    Read<Dictionary<string, RelayFinishedReturn>>("return-finished");
                if (latest?.GetValueOrDefault(finished.RoomId) == finished)
                {
                    latest.Remove(finished.RoomId);
                    Write("return-finished", latest.Count > 0 ? latest : null);
                }
            }
        }
        finally
        {
            FinishLock.Release();
        }
    }

    private static T? Read<T>(string kind) where T : class
    {
        try
        {
            string path = PathFor(kind);
            return File.Exists(path) ? JsonSerializer.Deserialize<T>(File.ReadAllText(path)) : null;
        }
        catch (Exception error)
        {
            RelayLog.Warn($"读取返回记录失败：{error.GetType().Name}");
            return null;
        }
    }

    private static void Write<T>(string kind, T? record) where T : class
    {
        try
        {
            string path = PathFor(kind);
            if (record == null)
            {
                File.Delete(path);
                return;
            }
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            string temporary = path + ".tmp";
            File.WriteAllText(temporary, JsonSerializer.Serialize(record));
            File.Move(temporary, path, overwrite: true);
        }
        catch (Exception error)
        {
            RelayLog.Warn($"保存返回记录失败：{error.GetType().Name}");
        }
    }
}
