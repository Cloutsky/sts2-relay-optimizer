using System.Collections;
using System.Net.WebSockets;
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
using MegaCrit.Sts2.Core.Multiplayer;
using MegaCrit.Sts2.Core.Multiplayer.Game;
using MegaCrit.Sts2.Core.Multiplayer.Game.Lobby;
using MegaCrit.Sts2.Core.Multiplayer.Serialization;
using MegaCrit.Sts2.Core.Multiplayer.Messages.Lobby;
using MegaCrit.Sts2.Core.Nodes;
using MegaCrit.Sts2.Core.Nodes.CommonUi;
using MegaCrit.Sts2.Core.Nodes.GodotExtensions;
using MegaCrit.Sts2.Core.Nodes.Multiplayer;
using MegaCrit.Sts2.Core.Nodes.Rooms;
using MegaCrit.Sts2.Core.Nodes.Screens.TreasureRoomRelic;
using MegaCrit.Sts2.Core.Nodes.TreasureRooms;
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
        ["pause"] = _ =>
        {
            var pause = NRun.Instance!.GlobalUi.TopBar.Pause;
            pause.GetType().GetMethod("OnRelease", BindingFlags.NonPublic | BindingFlags.Instance)!.Invoke(pause, null);
            return Task.FromResult<object?>(null);
        },
        ["forgetGuestReturn"] = _ =>
        {
            RelayMethod("RelayReturnStore", "ForgetGuest").Invoke(null, [null]);
            return Task.FromResult<object?>(null);
        },
        ["quickSl"] = _ =>
        {
            var button = (Control?)NRun.Instance!.FindChild("RelayQuickSl", true, false);
            if (button == null || !button.IsVisibleInTree() || button.TooltipText != "" ||
                button.GetParent().GetChild(button.GetIndex() + 1).Name != "SaveAndQuit")
                throw new InvalidOperationException($"Quick SL unavailable or misplaced: {button?.TooltipText}");
            button.EmitSignal(NClickableControl.SignalName.Released, button);
            return Task.FromResult<object?>(null);
        },
        ["loadHost"] = LoadHostAsync,
        ["checkRoster"] = _ => Task.FromResult<object?>(CheckRosterCodec()),
        ["openChest"] = _ =>
        {
            var button = NRun.Instance!.TreasureRoom!.GetNode<NTreasureButton>("%Chest");
            button.EmitSignal(NClickableControl.SignalName.Released, button);
            return Task.FromResult<object?>(null);
        },
        ["join"] = JoinAsync,
        ["abortDataSocket"] = _ => Task.FromResult(AbortDataSocket()),
        ["return"] = ReturnToRunAsync,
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
        var loadScreen = menu?.SubmenuStack.Peek() as NMultiplayerLoadGameScreen;
        var loaded = loadScreen == null ? null : (LoadRunLobby?)typeof(NMultiplayerLoadGameScreen)
            .GetField("_runLobby", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(loadScreen);
        var popup = NModalContainer.Instance?.OpenModal;
        Player? player = state == null ? null : LocalContext.GetMe(state);
        var local = player?.PlayerCombatState;
        var map = NMapScreen.Instance;
        bool canVote = state?.CurrentRoom != null && map is { IsOpen: true, IsTravelEnabled: true };
        if (state != null)
            TrackActions();

        return new
        {
            menu = menu?.IsNodeReady() == true,
            generation = state == null ? 0 : System.Runtime.CompilerServices.RuntimeHelpers.GetHashCode(state),
            slCover = NGame.Instance?.HasNode("RelayQuickSlCover"),
            slEnabled = (NRun.Instance?.FindChild("RelayQuickSl", true, false) as NButton)?.IsEnabled,
            slTip = (NRun.Instance?.FindChild("RelayQuickSl", true, false) as Control)?.TooltipText,
            popup = popup?.GetType().Name,
            popupText = (popup as Node)?.FindChildren("*", "RichTextLabel", owned: false)
                .OfType<RichTextLabel>().Select(label => label.Text).ToArray(),
            lobby = lobby != null,
            savedPlayers = loaded?.Run.Players.Select(p => p.NetId.ToString()).ToArray(),
            loadedPeers = loaded?.PlayerIds.Select(id => id.ToString()).ToArray(),
            builtInLargeRoom = (lobby?.Lobby.NetService ?? loaded?.NetService) is { } service &&
                (bool)RelayMethod("RelayLargeRooms", "IsActive").Invoke(null, [service])!,
            lobbyPlayer = lobby?.Lobby.NetService.NetId.ToString(),
            lobbyPlayers = lobby?.Lobby.Players.Select(peer => new
            {
                id = peer.id.ToString(), slot = peer.slotId, character = peer.character?.Id.Entry, ready = peer.isReady
            }).ToArray(),
            waiting = lobby?.GetNode<Control>("ReadyAndWaitingPanel").IsVisibleInTree() == true,
            relayLobbyTools = lobby?.GetNodeOrNull<Control>("RelayLobbyTools")?.IsVisibleInTree() == true,
            connected = state != null && Run.NetService.IsConnected,
            peers = state == null ? null : Run.RunLobby?.PlayerIds.Select(id => id.ToString()).ToArray(),
            player = player?.NetId.ToString(),
            room = state?.CurrentRoom?.RoomType.ToString(),
            restSeats = NRestSiteRoom.Instance?.Characters.Count,
            restOptions = NRestSiteRoom.Instance?.Options.Count,
            treasureHolders = NRun.Instance?.TreasureRoom?
                .GetNodeOrNull<NTreasureRoomRelicCollection>("%RelicCollection")?.HoldersInUse
                .Select(holder => holder.Index).ToArray(),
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

    // Exercise the actual game serializers without sending synthetic players
    // into a running lobby or disturbing the live transport's packet buffers.
    private static int CheckRosterCodec()
    {
        var lobby = ((NCharacterSelectScreen)Stack.Peek()!).Lobby;
        var players = Enumerable.Range(0, 16).Select(index =>
        {
            var seat = lobby.Players[0];
            seat.id = (ulong)(101 + index);
            seat.slotId = index;
            return seat;
        }).ToList();
        var type = Type.GetType("Sts2RelayOptimizer.RelayLargeRooms, sts2_relay_optimizer", true)!;
        var packets = (System.Runtime.CompilerServices.ConditionalWeakTable<object, object>)
            type.GetField("LargePackets", BindingFlags.Static | BindingFlags.NonPublic)!.GetValue(null)!;
        PacketWriter writer = new();
        PacketReader reader = new();
        packets.Add(writer, lobby);
        packets.Add(reader, lobby);
        try
        {
            new ClientLobbyJoinResponseMessage { playersInLobby = players, modifiers = [], ascension = 7 }
                .Serialize(writer);
            new LobbyBeginRunMessage { playersInLobby = players, modifiers = [], seed = "CHECK", act1 = "ACT" }
                .Serialize(writer);
            reader.Reset(writer.Buffer);
            var response = reader.Read<ClientLobbyJoinResponseMessage>();
            var begin = reader.Read<LobbyBeginRunMessage>();
            foreach (var roster in new[] { response.playersInLobby, begin.playersInLobby })
            {
                if (roster == null || !roster.Select(p => (p.id, p.slotId)).SequenceEqual(players.Select(p => (p.id, p.slotId))))
                    throw new InvalidOperationException("Expanded roster does not preserve all 16 seats.");
            }
            if (reader.BitPosition != writer.BitPosition || response.ascension != 7 ||
                begin.seed != "CHECK" || begin.act1 != "ACT")
                throw new InvalidOperationException("Expanded lobby packet alignment changed.");
            return players.Count;
        }
        finally
        {
            packets.Remove(writer);
            packets.Remove(reader);
        }
    }

    private static async Task<object?> HostAsync(JsonElement _)
    {
        var setup = Stack.PushSubmenuType<NMultiplayerHostSubmenu>();
        await NMultiplayerHostSubmenu.StartHostAsync(GameMode.Standard, false,
            setup.GetNode<Control>("%LoadingOverlay"), Stack);
        if (Stack.Peek() is not NCharacterSelectScreen)
            throw new InvalidOperationException("Relay host did not open character selection.");
        return null;
    }

    private static async Task<object?> LoadHostAsync(JsonElement _)
    {
        var read = SaveManager.Instance.LoadAndCanonicalizeMultiplayerRunSave(1);
        if (!read.Success || read.SaveData == null)
            throw new InvalidOperationException($"Cannot load the staged multiplayer save: {read.Status}");
        var menu = Stack.PushSubmenuType<NMultiplayerSubmenu>();
        await (Task)typeof(NMultiplayerSubmenu).GetMethod("StartHostAsync",
            BindingFlags.Instance | BindingFlags.NonPublic, [typeof(SerializableRun)])!.Invoke(menu, [read.SaveData])!;
        if (Stack.Peek() is not NMultiplayerLoadGameScreen)
            throw new InvalidOperationException("Relay host did not open the saved game lobby.");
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

    private static object? AbortDataSocket()
    {
        if (Run.NetService is not NetClientGameService { IsConnected: true, NetClient: { } transport })
            throw new InvalidOperationException("An online relay client is required.");

        const BindingFlags flags = BindingFlags.Instance | BindingFlags.NonPublic;
        var runtime = transport.GetType().GetProperty("Runtime", flags)?.GetValue(transport);
        var data = runtime?.GetType().GetProperty("Data", flags)?.GetValue(runtime);
        if (data?.GetType().GetField("_socket", flags)?.GetValue(data) is not ClientWebSocket socket)
            throw new InvalidOperationException("The relay client data socket was not found.");

        socket.Abort();
        return null;
    }

    private static async Task<object?> ReturnToRunAsync(JsonElement _)
    {
        var container = NModalContainer.Instance ?? throw new InvalidOperationException("Missing modal container.");
        var tree = container.GetTree();
        if (container.OpenModal is NErrorPopup error)
            container.ClearIfOpen(error);
        await tree.ToSignal(tree, SceneTree.SignalName.ProcessFrame);
        if (container.OpenModal is { } open)
            throw new InvalidOperationException($"Cannot open Return to Multiplayer while {open.GetType().Name} is open.");

        var screen = Stack.PushSubmenuType<NMultiplayerSubmenu>();
        await tree.ToSignal(tree, SceneTree.SignalName.ProcessFrame);
        if (container.OpenModal is NMultiplayerWarningPopup warning)
        {
            var proceed = warning.GetNode<NVerticalPopup>("VerticalPopup").NoButton;
            proceed.EmitSignal(NClickableControl.SignalName.Released, proceed);
            await tree.ToSignal(tree, SceneTree.SignalName.ProcessFrame);
        }
        var button = screen.GetNode<NClickableControl>("ButtonContainer/RelayReturnButton");
        if (!button.IsVisibleInTree())
            throw new InvalidOperationException("Return to Multiplayer is not available.");

        button.EmitSignal(NClickableControl.SignalName.Released, button);
        await tree.ToSignal(tree, SceneTree.SignalName.ProcessFrame);
        if (container.OpenModal is not NGenericPopup)
            throw new InvalidOperationException(
                $"Return to Multiplayer left {container.OpenModal?.GetType().Name ?? "no popup"} open.");
        return null;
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
        // Fresh profiles can open conflicting tutorial overlays in the first fight.
        SaveManager.Instance.MarkFtueAsComplete("map_select_ftue");
        SaveManager.Instance.MarkFtueAsComplete("combat_rules_ftue");
        SaveManager.Instance.MarkFtueAsComplete("shuffle_ftue");
        SaveManager.Instance.MarkFtueAsComplete("rest_site_ftue");
        SaveManager.Instance.MarkFtueAsComplete("obtain_relic_ftue");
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
