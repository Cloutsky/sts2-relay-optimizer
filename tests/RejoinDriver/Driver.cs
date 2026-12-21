using System.Collections;
using System.Reflection;
using System.Text.Json;
using System.Text.RegularExpressions;
using Godot;
using MegaCrit.Sts2.Core.Combat;
using MegaCrit.Sts2.Core.Context;
using MegaCrit.Sts2.Core.DevConsole;
using MegaCrit.Sts2.Core.Entities.Creatures;
using MegaCrit.Sts2.Core.Entities.Multiplayer;
using MegaCrit.Sts2.Core.Entities.Players;
using MegaCrit.Sts2.Core.GameActions;
using MegaCrit.Sts2.Core.GameActions.Multiplayer;
using MegaCrit.Sts2.Core.Helpers;
using MegaCrit.Sts2.Core.Logging;
using MegaCrit.Sts2.Core.Map;
using MegaCrit.Sts2.Core.Modding;
using MegaCrit.Sts2.Core.Multiplayer.Game;
using MegaCrit.Sts2.Core.Multiplayer.Serialization;
using MegaCrit.Sts2.Core.Nodes;
using MegaCrit.Sts2.Core.Nodes.GodotExtensions;
using MegaCrit.Sts2.Core.Nodes.Screens.CharacterSelect;
using MegaCrit.Sts2.Core.Nodes.Screens.MainMenu;
using MegaCrit.Sts2.Core.Nodes.Screens.Map;
using MegaCrit.Sts2.Core.Runs;
using MegaCrit.Sts2.Core.Saves;

namespace RelayRejoinDriver;

[ModInitializer(nameof(Init))]
public static partial class Driver
{
    private static readonly Dictionary<string, Func<JsonElement, Task<object?>>> Commands = new()
    {
        ["state"] = _ => Task.FromResult<object?>(Snapshot()),
        ["host"] = HostAsync,
        ["join"] = JoinAsync,
        ["ready"] = args => Task.FromResult(Ready(args)),
        ["vote"] = args => Task.FromResult(Vote(args)),
        ["console"] = args => Task.FromResult(ConsoleCommand(args)),
        ["hand"] = args => Task.FromResult<object?>(Hand(args)),
        ["play"] = args => Task.FromResult<object?>(Play(args)),
        ["endTurn"] = _ => Task.FromResult(EndTurn())
    };

    private static RunManager Run => RunManager.Instance;
    private static NSubmenuStack Stack => NGame.Instance!.MainMenu!.SubmenuStack;
    private static ChecksumTracker? _tracker;
    private static ActionExecutor? _executor;
    private static (string Context, uint Id, uint Value)? _checksum;
    private static CardResult? _lastCard;
    private static string? _hostAccepted;
    private static int _hostRecoveryCount;
    private static bool _restoredCardIds;
    private static string? _failure;

    private sealed record CardResult(
        string Peer, string Card, uint Index, uint? Target, uint? ChecksumId, uint? Checksum);

    public static void Init()
    {
        if (System.Environment.GetEnvironmentVariable("STS2_REJOIN_DRIVER_DIR") is not { } directory)
            return;

        RegisterScenarioCommands(Commands);
        Log.LogCallback += ObserveLog;
        Callable.From(() => { _ = TaskHelper.RunSafely(RunMailboxAsync(directory)); }).CallDeferred();
    }

    static partial void RegisterScenarioCommands(Dictionary<string, Func<JsonElement, Task<object?>>> commands);

    private static async Task RunMailboxAsync(string directory)
    {
        var tree = (SceneTree)Engine.GetMainLoop();
        string request = Path.Combine(directory, "request.json");
        string response = Path.Combine(directory, "response.json");
        while (true)
        {
            if (File.Exists(request))
            {
                string id = "";
                object reply;
                try
                {
                    byte[] bytes = File.ReadAllBytes(request);
                    File.Delete(request);
                    using var message = JsonDocument.Parse(bytes);
                    id = message.RootElement.GetProperty("id").GetString()!;
                    string command = message.RootElement.GetProperty("command").GetString()!;
                    object? result = await Commands[command](message.RootElement.GetProperty("args"));
                    reply = new { id, result };
                }
                catch (Exception error)
                {
                    reply = new { id, error = error.GetBaseException().Message };
                    GD.PrintErr(error);
                }
                File.WriteAllBytes(response + ".tmp", JsonSerializer.SerializeToUtf8Bytes(reply));
                File.Move(response + ".tmp", response, overwrite: true);
            }
            await tree.ToSignal(tree.CreateTimer(0.05, ignoreTimeScale: true), SceneTreeTimer.SignalName.Timeout);
        }
    }

    private static void ObserveLog(LogLevel _, string message, int __)
    {
        // These are relay decisions. Combat state and card completion come from the native objects.
        if (message.Contains("已恢复并通过对局校验", StringComparison.Ordinal))
        {
            _hostAccepted = Regex.Match(message, @"玩家 (\d+) 已恢复并通过对局校验").Groups[1].Value;
            _hostRecoveryCount++;
        }
        if (message.Contains("恢复战斗卡牌编号", StringComparison.Ordinal))
            _restoredCardIds = true;
        if (message.Contains("State divergence", StringComparison.OrdinalIgnoreCase) ||
            message.Contains("Could not map ID", StringComparison.OrdinalIgnoreCase) ||
            message.Contains("must be added to a CombatState", StringComparison.OrdinalIgnoreCase) ||
            message.Contains("turn loop died", StringComparison.OrdinalIgnoreCase) ||
            message.Contains("中途恢复校验失败", StringComparison.Ordinal) ||
            message.Contains("恢复到进行中的联机对局失败", StringComparison.Ordinal))
            _failure = message.Split('\n')[0];
    }

    private static void TrackActions()
    {
        if (Run.ActionExecutor is not { } executor || ReferenceEquals(_executor, executor))
            return;
        if (_executor != null)
            _executor.AfterActionExecuted -= ObserveAction;
        if (_tracker != null)
            _tracker.ChecksumGenerated -= ObserveChecksum;
        _tracker = Run.ChecksumTracker;
        _tracker.ChecksumGenerated += ObserveChecksum;
        executor.AfterActionExecuted += ObserveAction;
        _executor = executor;
        _checksum = null;
        _lastCard = null;
    }

    private static void ObserveChecksum(NetChecksumData data, string context, NetFullCombatState _) =>
        _checksum = (context, data.id, data.checksum);

    private static void ObserveAction(GameAction action)
    {
        if (action is not PlayCardAction { PlayerChoiceContext: not null } card)
            return;
        var matched = _checksum is { } sum && sum.Context == $"finished action execution {card}" ? _checksum : null;
        _lastCard = new(card.OwnerId.ToString(), card.CardModelId.Entry, card.NetCombatCard.CombatCardIndex,
            card.TargetId, matched?.Id, matched?.Value);
    }

    private static object Snapshot()
    {
        var state = Run.DebugOnlyGetState();
        var combat = CombatManager.Instance;
        var combatState = combat.DebugOnlyGetState();
        var menu = NGame.Instance?.MainMenu;
        var lobby = menu?.SubmenuStack.Peek() as NCharacterSelectScreen;
        Player? player = state == null ? null : LocalContext.GetMe(state);
        var local = player?.PlayerCombatState;
        var map = NMapScreen.Instance;
        bool canVote = state?.CurrentRoom != null && map is { IsOpen: true, IsTravelEnabled: true };
        if (state != null)
            TrackActions();

        return new
        {
            menu = menu?.IsNodeReady() == true,
            lobby = lobby != null,
            lobbyPlayer = lobby?.Lobby.NetService.NetId.ToString(),
            lobbyPlayers = lobby?.Lobby.Players.Select(peer => new
            {
                id = peer.id.ToString(), character = peer.character?.Id.Entry, ready = peer.isReady
            }).ToArray(),
            waiting = lobby?.GetNode<Control>("ReadyAndWaitingPanel").IsVisibleInTree() == true,
            relayLobbyTools = lobby?.GetNodeOrNull<Control>("RelayLobbyTools")?.IsVisibleInTree() == true,
            connected = state != null && Run.NetService.IsConnected,
            peers = state == null ? null : Run.RunLobby?.PlayerIds.Select(id => id.ToString()).ToArray(),
            player = player?.NetId.ToString(),
            room = state?.CurrentRoom?.RoomType.ToString(),
            location = state?.CurrentMapCoord == null ? null : state.RunLocation.ToString(),
            canVote,
            map = canVote ? MapChoices(state!).Select(point =>
                new { col = point.coord.col, row = point.coord.row, type = point.PointType.ToString() }).ToArray() : null,
            phase = local?.Phase.ToString(),
            turn = local?.TurnNumber,
            play = local?.Phase == PlayerTurnPhase.Play && combat.IsInProgress && !combat.PlayerActionsDisabled &&
                Run.ActionQueueSynchronizer.CombatState == ActionSynchronizerCombatState.PlayPhase &&
                !Run.ActionExecutor.IsPaused && !Run.ActionExecutor.IsRunning,
            hand = local?.Hand.Cards.Select(card => card.Id.Entry).ToArray(),
            combatPlayers = combatState?.Players.Select(peer => new
            {
                id = peer.NetId.ToString(),
                ready = combat.IsPlayerReadyToEndTurn(peer),
                canUndo = combat.CanUnEndTurn(peer),
                hand = peer.PlayerCombatState?.Hand.Cards.Select(card => card.Id.Entry).ToArray()
            }).ToArray(),
            enemies = combatState?.Enemies.Select(enemy =>
                new { id = enemy.CombatId, hp = enemy.CurrentHp }).ToArray(),
            lastCard = _lastCard,
            hostAccepted = _hostAccepted,
            hostRecoveryCount = _hostRecoveryCount,
            restoredCardIds = _restoredCardIds,
            failure = _failure
        };
    }

    private static IEnumerable<MapPoint> MapChoices(RunState state) =>
        state.CurrentMapPoint is { } point ? point.Children : [state.Map.StartingMapPoint];

    private static async Task<object?> HostAsync(JsonElement _)
    {
        var setup = Stack.PushSubmenuType<NMultiplayerHostSubmenu>();
        await NMultiplayerHostSubmenu.StartHostAsync(GameMode.Standard, false,
            setup.GetNode<Control>("%LoadingOverlay"), Stack);
        if (Stack.Peek() is not NCharacterSelectScreen)
            throw new InvalidOperationException("Relay host did not open character selection.");
        return null;
    }

    private static MethodInfo RelayMethod(string type, string method) =>
        Type.GetType($"Sts2RelayOptimizer.{type}, sts2_relay_optimizer", throwOnError: true)!
            .GetMethod(method, BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic)
        ?? throw new MissingMethodException(type, method);

    private static async Task<object?> JoinAsync(JsonElement args)
    {
        bool rejoin = args.TryGetProperty("rejoin", out var flag) && flag.GetBoolean();
        var listRooms = RelayMethod("RelayApi", "ListRoomsAsync");
        var beginJoin = RelayMethod("RelayJoinScreen", "BeginJoin");
        var tree = (SceneTree)Engine.GetMainLoop();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        while (true)
        {
            var list = (Task)listRooms.Invoke(null, ["127.0.0.1", args.GetProperty("port").GetInt32(), timeout.Token])!;
            await list;
            var rooms = (IEnumerable)list.GetType().GetProperty("Result")!.GetValue(list)!;
            foreach (object room in rooms)
            {
                bool Flag(string name) => (bool)room.GetType().GetProperty(name)!.GetValue(room)!;
                if (Flag("Started") == rejoin && Flag(rejoin ? "Rejoinable" : "Joinable"))
                {
                    var screen = Stack.PushSubmenuType<NJoinFriendScreen>();
                    beginJoin.Invoke(null, [screen, room]);
                    return new { privateRoom = rejoin };
                }
            }
            timeout.Token.ThrowIfCancellationRequested();
            await tree.ToSignal(tree.CreateTimer(0.2, ignoreTimeScale: true), SceneTreeTimer.SignalName.Timeout);
        }
    }

    private static object? Ready(JsonElement args)
    {
        var screen = Stack.Peek() as NCharacterSelectScreen
            ?? throw new InvalidOperationException("Character selection is not open.");
        if (args.TryGetProperty("value", out var value) && !value.GetBoolean())
        {
            var unready = screen.GetNode<NClickableControl>("UnreadyButton");
            unready.EmitSignal(NClickableControl.SignalName.Released, unready);
            return null;
        }

        string? character = args.TryGetProperty("character", out var entry) ? entry.GetString() : null;
        var button = screen.GetNode<Control>("CharSelectButtons/ButtonContainer").GetChildren()
            .OfType<NCharacterSelectButton>()
            .First(candidate => candidate.Visible && !candidate.IsLocked &&
                (character == null || candidate.Character?.Id.Entry == character));
        screen.SelectCharacter(button);
        if (args.TryGetProperty("seed", out var seed))
            NGame.Instance!.DebugSeedOverride = seed.GetString();
        SaveManager.Instance.MarkFtueAsComplete("accept_tutorials_ftue");
        var confirm = screen.GetNode<NClickableControl>("ConfirmButton");
        confirm.EmitSignal(NClickableControl.SignalName.Released, confirm);
        return null;
    }

    private static object? ConsoleCommand(JsonElement args)
    {
        string? command = args.GetProperty("command").GetString();
        if (string.IsNullOrWhiteSpace(command) || Run.DebugOnlyGetState() is not { } state ||
            LocalContext.GetMe(state) is not { } player)
            throw new InvalidOperationException("A console command and a local player in an active run are required.");
        Run.ActionQueueSynchronizer.RequestEnqueue(
            new ConsoleCmdGameAction(player, command, CombatManager.Instance.IsInProgress));
        return null;
    }

    private static object? Vote(JsonElement args)
    {
        var coord = new MapCoord(args.GetProperty("col").GetInt32(), args.GetProperty("row").GetInt32());
        Run.MapSelectionSynchronizer.OnLocalPlayerVotedFor(coord);
        return null;
    }

    private static object Play(JsonElement args)
    {
        var combat = CombatManager.Instance.DebugOnlyGetState()!;
        Player player = LocalContext.GetMe(combat)!;
        string? name = args.TryGetProperty("card", out var entry) ? entry.GetString() : null;
        uint? index = args.TryGetProperty("index", out var cardIndex) ? cardIndex.GetUInt32() : null;
        foreach (var card in player.PlayerCombatState!.Hand.Cards)
        {
            if ((name != null && card.Id.Entry != name) ||
                (index.HasValue && NetCombatCard.FromModel(card).CombatCardIndex != index) ||
                !card.CanPlay())
                continue;
            Creature? target = null;
            if (!card.IsValidTarget(null))
            {
                target = combat.Creatures.FirstOrDefault(card.IsValidTarget);
                if (target == null)
                    continue;
            }
            var action = new PlayCardAction(card, target);
            Run.ActionQueueSynchronizer.RequestEnqueue(action);
            return new CardResult(player.NetId.ToString(), card.Id.Entry, action.NetCombatCard.CombatCardIndex,
                action.TargetId, null, null);
        }
        throw new InvalidOperationException($"No playable hand card matching '{name ?? "any"}'.");
    }

    private static uint[] Hand(JsonElement args)
    {
        var combat = CombatManager.Instance.DebugOnlyGetState()!;
        Player player = LocalContext.GetMe(combat)!;
        string? name = args.GetProperty("card").GetString();
        return player.PlayerCombatState!.Hand.Cards.Where(card => card.Id.Entry == name)
            .Select(card => NetCombatCard.FromModel(card).CombatCardIndex).ToArray();
    }

    private static object? EndTurn()
    {
        Player player = LocalContext.GetMe(Run.DebugOnlyGetState())!;
        Run.ActionQueueSynchronizer.RequestEnqueue(new EndPlayerTurnAction(player, player.PlayerCombatState!.TurnNumber));
        return null;
    }
}
