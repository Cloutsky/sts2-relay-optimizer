using System.Runtime.CompilerServices;
using System.Text.Json;
using Godot;
using HarmonyLib;
using MegaCrit.Sts2.Core.Context;
using MegaCrit.Sts2.Core.Entities.Players;
using MegaCrit.Sts2.Core.Events.Custom.CrystalSphereEvent;
using MegaCrit.Sts2.Core.Helpers;
using MegaCrit.Sts2.Core.Localization;
using MegaCrit.Sts2.Core.Models;
using MegaCrit.Sts2.Core.Models.Events;
using MegaCrit.Sts2.Core.Multiplayer;
using MegaCrit.Sts2.Core.Multiplayer.Game;
using MegaCrit.Sts2.Core.Nodes.Events.Custom.CrystalSphere;
using MegaCrit.Sts2.Core.Random;
using MegaCrit.Sts2.Core.Rooms;
using MegaCrit.Sts2.Core.Runs;
using MegaCrit.Sts2.Core.Saves;
using MegaCrit.Sts2.Core.Saves.Runs;
using Tool = MegaCrit.Sts2.Core.Events.Custom.CrystalSphereEvent.CrystalSphereMinigame.CrystalSphereToolType;

namespace Sts2RelayOptimizer;

internal static class RelayCrystalSphereRecovery
{
    internal const string Capability = "sts2_relay_optimizer_crystal_local-1";
    internal sealed record Marker(ulong PlayerId, string Key, int InitialCount, string InitialRng);
    internal sealed record Board(Marker Marker, int Remaining, Tool Tool, int[] Cleared, int[] Revealed, bool Updating);
    private static readonly ConditionalWeakTable<RunState, Dictionary<ulong, Marker>> Pending = new();
    private static readonly ConditionalWeakTable<CrystalSphereMinigame, Marker> LocalBoards = new();
    private static readonly ConditionalWeakTable<CrystalSphereMinigame, object> Clicking = new();
    private static bool _rebuilding;

    private static bool InSphere(RunState run) => run.CurrentRoom is EventRoom { CanonicalEvent: CrystalSphere };
    private static string? Key(RunState run, Player player)
    {
        RunManager manager = RunManager.Instance;
        string? room = manager.NetService switch
        {
            NetClientGameService { NetClient: WebSocketNetClient client } => client.Runtime.RoomId,
            NetHostGameService { NetHost: WebSocketNetHost host } => host.GetRawLobbyIdentifier(),
            _ => null
        };
        if (room == null) return null;
        long started = (long)AccessTools.Field(typeof(RunManager), "_startTime").GetValue(manager)!;
        var location = run.MapLocation;
        return FormattableString.Invariant($"{room}-{started}-{run.Rng.Seed}-{player.NetId}-{location.actIndex}-{location.coord?.col}-{location.coord?.row}");
    }

    internal static Marker[]? Capture()
    {
        if (RunManager.Instance.DebugOnlyGetState() is not { } run || !InSphere(run) ||
            !Pending.TryGetValue(run, out var pending)) return null;
        Marker[] current = run.Players.Where(player => pending.TryGetValue(player.NetId, out var entry) &&
            entry.Key == Key(run, player)).Select(player => pending[player.NetId]).OrderBy(entry => entry.PlayerId).ToArray();
        return current.Length == 0 ? null : current;
    }

    internal static bool HasLocalTask() => LocalContext.NetId is ulong id && Capture()?.Any(entry => entry.PlayerId == id) == true;

    internal static bool Valid(Marker marker) => marker.PlayerId != 0 && marker.InitialCount is 3 or 6 &&
        !string.IsNullOrEmpty(marker.InitialRng) && !string.IsNullOrEmpty(marker.Key) && marker.Key.Length < 128 &&
        marker.Key.All(character => char.IsAsciiLetterOrDigit(character) || character is '-' or '_');

    internal static bool ValidBoard(Board board, Marker marker) => board.Marker == marker && !board.Updating &&
        board.Remaining >= 0 && board.Remaining <= marker.InitialCount && board.Tool is Tool.Big or Tool.Small &&
        board.Cleared != null && board.Cleared.All(cell => cell is >= 0 and < 121) &&
        board.Cleared.Distinct().Count() == board.Cleared.Length &&
        board.Revealed != null && board.Revealed.All(index => index >= 0) &&
        board.Revealed.Distinct().Count() == board.Revealed.Length;

    private static string FilePath(Marker marker) => Path.Combine(OS.GetUserDataDir(), "sts2_relay_optimizer",
        $"crystal-{SaveManager.Instance.CurrentProfileId}-{marker.Key}.json");

    private static void Write(CrystalSphereMinigame game, Marker marker, bool updating)
    {
        string path = FilePath(marker);
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            var items = game.Items.ToList();
            List<CrystalSphereItem> revealed = Revealed(game);
            Board board = new(marker, game.DivinationCount, game.CrystalSphereTool,
                game.cells.Cast<CrystalSphereCell>().Where(cell => !cell.IsHidden).Select(cell => cell.X * 11 + cell.Y).ToArray(),
                revealed.Select(item => items.IndexOf(item)).ToArray(), updating);
            File.WriteAllText(path + ".tmp", JsonSerializer.Serialize(board));
            File.Move(path + ".tmp", path, overwrite: true);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            RelayLog.Warn($"水晶球进度写入失败：{error.Message}");
        }
    }

    private static List<CrystalSphereItem> Revealed(CrystalSphereMinigame game) =>
        (List<CrystalSphereItem>)AccessTools.Field(typeof(CrystalSphereMinigame), "_revealed").GetValue(game)!;

    [HarmonyPatch(typeof(CrystalSphereMinigame), MethodType.Constructor, [typeof(Player), typeof(Rng), typeof(int)])]
    private static class CaptureBoardStartPatch
    {
        private static void Prefix(Player owner, Rng rng, int divinationCount, out Marker? __state) =>
            __state = !_rebuilding && owner.RunState is RunState run && InSphere(run) && Key(run, owner) is { } key
                ? new Marker(owner.NetId, key, divinationCount, RelayPendingCardReward.Pack(rng.ToSerializable())) : null;

        private static void Postfix(CrystalSphereMinigame __instance, Player owner, Marker? __state)
        {
            if (__state == null || !Valid(__state) || owner.RunState is not RunState run) return;
            Pending.GetOrCreateValue(run)[owner.NetId] = __state;
            if (LocalContext.IsMe(owner))
            {
                LocalBoards.Add(__instance, __state);
                Write(__instance, __state, false);
            }
        }
    }

    [HarmonyPatch(typeof(CrystalSphereMinigame), nameof(CrystalSphereMinigame.CellClicked))]
    private static class JournalClickPatch
    {
        private static bool Prefix(CrystalSphereMinigame __instance, ref Task __result, out Marker? __state)
        {
            __state = null;
            if (!LocalBoards.TryGetValue(__instance, out var marker)) return true;
            if (RelayRejoinPause.IsActive || __instance.IsFinished || Clicking.TryGetValue(__instance, out _))
            {
                __result = Task.CompletedTask;
                return false;
            }
            Clicking.Add(__instance, new object());
            __state = marker;
            Write(__instance, marker, true);
            return true;
        }

        private static void Postfix(CrystalSphereMinigame __instance, Marker? __state, ref Task __result)
        {
            if (__state != null) __result = CommitClickAsync(__instance, __state, __result);
        }
    }

    private static async Task CommitClickAsync(CrystalSphereMinigame game, Marker marker, Task clicked)
    {
        try
        {
            await clicked;
            Write(game, marker, false);
        }
        finally { Clicking.Remove(game); }
    }

    [HarmonyPatch(typeof(CrystalSphereMinigame), nameof(CrystalSphereMinigame.SetTool))]
    private static class JournalToolPatch
    {
        private static void Postfix(CrystalSphereMinigame __instance)
        {
            if (LocalBoards.TryGetValue(__instance, out var marker) && !Clicking.TryGetValue(__instance, out _))
                Write(__instance, marker, false);
        }
    }

    [HarmonyPatch(typeof(OneOffSynchronizer), "HandleCrystalSphereRewardsMessage")]
    private static class RemoteSettledPatch
    {
        private static void Postfix(ulong senderId) => Clear(senderId);
    }

    [HarmonyPatch(typeof(OneOffSynchronizer), nameof(OneOffSynchronizer.DoLocalCrystalSphereRewards))]
    private static class LocalSettledPatch
    {
        private static void Postfix(Player owner) => Clear(owner.NetId);
    }

    private static void Clear(ulong playerId)
    {
        if (RunManager.Instance.DebugOnlyGetState() is { } run && InSphere(run) &&
            Pending.TryGetValue(run, out var pending))
        {
            // Keep the journal until the authoritative snapshot no longer expects this board.
            pending.Remove(playerId);
        }
    }

    internal static void Restore(RunState run, Marker[]? markers)
    {
        if (markers == null) return;
        var pending = Pending.GetOrCreateValue(run);
        foreach (Marker marker in markers)
        {
            Player player = run.GetPlayer(marker.PlayerId) ?? throw new InvalidDataException("水晶球缺少原玩家席位。");
            if (!Valid(marker) || marker.Key != Key(run, player) || !pending.TryAdd(marker.PlayerId, marker))
                throw new InvalidDataException("水晶球进度与原对局不一致。");
            if (LocalContext.IsMe(player)) RestoreLocal(run, player, marker);
        }
    }

    private static void RestoreLocal(RunState run, Player player, Marker marker)
    {
        string path = FilePath(marker);
        if (!File.Exists(path) || JsonSerializer.Deserialize<Board>(File.ReadAllText(path)) is not { } board ||
            !ValidBoard(board, marker))
            throw new InvalidDataException("这台设备缺少完整的水晶球进度，或上次揭示尚未结算。");

        EventModel model = RunManager.Instance.EventSynchronizer.GetEventForPlayer(player);
        CrystalSphereMinigame game;
        _rebuilding = true;
        try
        {
            game = new CrystalSphereMinigame(player,
                new Rng(RelayPendingCardReward.Unpack<SerializableRng>(marker.InitialRng)), marker.InitialCount);
        }
        finally { _rebuilding = false; }
        if (board.Revealed.Any(index => index >= game.Items.Count) ||
            RelayPendingCardReward.Pack(game.Rng.ToSerializable()) != RelayPendingCardReward.Pack(model.Rng.ToSerializable()))
            throw new InvalidDataException("本地水晶球棋盘与房主的随机状态不一致。");

        AccessTools.PropertySetter(typeof(CrystalSphereMinigame), nameof(CrystalSphereMinigame.Rng)).Invoke(game, [model.Rng]);
        foreach (int cell in board.Cleared) game.cells[cell / 11, cell % 11].IsHidden = false;
        var revealed = board.Revealed.Select(index => game.Items[index]).ToArray();
        if (revealed.Any(item => !(bool)AccessTools.Method(typeof(CrystalSphereMinigame), "AreAllOccupiedCellsClear")
            .Invoke(game, [item])!))
            throw new InvalidDataException("水晶球揭示记录与棋盘不一致。");
        Revealed(game).AddRange(revealed);
        game.DivinationCount = board.Remaining;
        LocalBoards.Add(game, marker);
        Task playing = game.PlayMinigame();
        if (playing.IsCompleted || MegaCrit.Sts2.Core.Nodes.Screens.Overlays.NOverlayStack.Instance?.Peek() is not NCrystalSphereScreen screen)
            throw new InvalidDataException("无法打开恢复后的水晶球界面。", playing.Exception);
        AccessTools.Method(typeof(NCrystalSphereScreen), board.Tool == Tool.Small ? "SetSmallDivination" : "SetBigDivination")
            .Invoke(screen, [null]);
        foreach (Node node in screen.FindChildren("*", owned: false))
        {
            if (node is NCrystalSphereItem view &&
                AccessTools.Field(typeof(NCrystalSphereItem), "_item").GetValue(view) is CrystalSphereItem item &&
                revealed.Contains(item))
                AccessTools.Method(typeof(NCrystalSphereItem), "OnRevealed").Invoke(view, [item]);
        }
        TaskHelper.RunSafely(ResumeBoardAsync(run, game, playing));
    }

    private static async Task ResumeBoardAsync(RunState run, CrystalSphereMinigame game, Task playing)
    {
        if (game.IsFinished)
        {
            while (RelayRejoinPause.IsActive && !playing.IsCompleted &&
                   ReferenceEquals(RunManager.Instance.DebugOnlyGetState(), run) && RunManager.Instance.NetService.IsConnected)
                await Task.Delay(50);
            if (!ReferenceEquals(RunManager.Instance.DebugOnlyGetState(), run) || !RunManager.Instance.NetService.IsConnected)
                return;
            ((TaskCompletionSource)AccessTools.Field(typeof(CrystalSphereMinigame), "_completionSource").GetValue(game)!).TrySetResult();
        }
        await playing;
        if (ReferenceEquals(RunManager.Instance.DebugOnlyGetState(), run) &&
            RunManager.Instance.EventSynchronizer.GetEventForPlayer(game.Owner) is { IsFinished: false } model)
            AccessTools.Method(typeof(EventModel), "SetEventFinished").Invoke(model,
                [new LocString(model.LocTable, "CRYSTAL_SPHERE.pages.FINISH.description")]);
    }
}
