using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.Loader;

if (args.Length < 2)
{
    Console.Error.WriteLine("usage: PatchProbe <game-data-directory> <mod-directory>");
    return 2;
}

string gameData = Path.GetFullPath(args[0]);
string modDirectory = Path.GetFullPath(args[1]);
string modPath = Path.Combine(modDirectory, "sts2_relay_optimizer.dll");
if (!File.Exists(modPath))
{
    Console.Error.WriteLine($"mod not found: {modPath}");
    return 2;
}

AssemblyLoadContext.Default.Resolving += (_, name) =>
{
    string candidate = Path.Combine(gameData, name.Name + ".dll");
    return File.Exists(candidate)
        ? AssemblyLoadContext.Default.LoadFromAssemblyPath(candidate)
        : null;
};

try
{
    Assembly game = AssemblyLoadContext.Default.LoadFromAssemblyPath(
        Path.Combine(gameData, "sts2.dll"));
    Assembly harmonyAssembly = AssemblyLoadContext.Default.LoadFromAssemblyPath(
        Path.Combine(gameData, "0Harmony.dll"));
    Assembly mod = AssemblyLoadContext.Default.LoadFromAssemblyPath(modPath);
    Type harmonyType = harmonyAssembly.GetType("HarmonyLib.Harmony", throwOnError: true)!;
    object harmony = Activator.CreateInstance(harmonyType, "sts2-relay-optimizer-probe")!;
    MethodInfo patchAll = harmonyType.GetMethod(
        "PatchAll",
        BindingFlags.Instance | BindingFlags.Public,
        binder: null,
        types: new[] { typeof(Assembly) },
        modifiers: null)!;

    Type largeRooms = mod.GetType("Sts2RelayOptimizer.RelayLargeRooms", throwOnError: true)!;
    largeRooms.GetMethod("Install", BindingFlags.Static | BindingFlags.NonPublic)!.Invoke(null, null);
    patchAll.Invoke(harmony, new object[] { mod });

    Type harmonyLib = harmonyAssembly.GetType("HarmonyLib.Harmony", throwOnError: true)!;
    MethodInfo getAllPatchedMethods = harmonyLib.GetMethod(
        "GetAllPatchedMethods",
        BindingFlags.Static | BindingFlags.Public)!;
    MethodBase[] patchedMethods = ((System.Collections.IEnumerable)getAllPatchedMethods.Invoke(null, null)!)
        .Cast<MethodBase>()
        .ToArray();
    bool largeLobbyPatched = new[] { "StartRunLobbyPlayer", "ClientLobbyJoinResponseMessage", "LobbyBeginRunMessage" }
        .All(type => new[] { "Serialize", "Deserialize" }.All(name =>
            patchedMethods.Any(method => method.DeclaringType?.Name == type && method.Name == name)));
    Type playerCmdType = game.GetType(
        "MegaCrit.Sts2.Core.Commands.PlayerCmd",
        throwOnError: true)!;
    Type combatManagerType = game.GetType(
        "MegaCrit.Sts2.Core.Combat.CombatManager",
        throwOnError: true)!;
    Type runManagerType = game.GetType(
        "MegaCrit.Sts2.Core.Runs.RunManager",
        throwOnError: true)!;
    Type runLobbyType = game.GetType(
        "MegaCrit.Sts2.Core.Multiplayer.Game.Lobby.RunLobby",
        throwOnError: true)!;
    Type joinScreenType = game.GetType(
        "MegaCrit.Sts2.Core.Nodes.Screens.MainMenu.NJoinFriendScreen",
        throwOnError: true)!;
    Type mapSelectionType = game.GetType(
        "MegaCrit.Sts2.Core.Multiplayer.Game.MapSelectionSynchronizer",
        throwOnError: true)!;
    Type peerInputType = game.GetType(
        "MegaCrit.Sts2.Core.Multiplayer.Game.PeerInput.PeerInputSynchronizer",
        throwOnError: true)!;
    Type combatCardDbType = game.GetType(
        "MegaCrit.Sts2.Core.GameActions.Multiplayer.NetCombatCardDb",
        throwOnError: true)!;
    Type combatStateType = game.GetType(
        "MegaCrit.Sts2.Core.Combat.CombatState",
        throwOnError: true)!;
    Type checksumTrackerType = game.GetType(
        "MegaCrit.Sts2.Core.Multiplayer.Game.ChecksumTracker",
        throwOnError: true)!;
    Type cardModelType = game.GetType(
        "MegaCrit.Sts2.Core.Models.CardModel",
        throwOnError: true)!;
    Type playerType = game.GetType(
        "MegaCrit.Sts2.Core.Entities.Players.Player",
        throwOnError: true)!;
    Type creatureType = game.GetType(
        "MegaCrit.Sts2.Core.Entities.Creatures.Creature",
        throwOnError: true)!;
    FieldInfo playerCreatureField = playerType.GetField(
        "<Creature>k__BackingField",
        BindingFlags.Instance | BindingFlags.NonPublic) ??
        throw new MissingFieldException(
            playerType.FullName,
            "<Creature>k__BackingField");
    object CreateProbePlayer(int currentHp)
    {
        object player = RuntimeHelpers.GetUninitializedObject(playerType);
        object creature = Activator.CreateInstance(
            creatureType,
            BindingFlags.Instance | BindingFlags.Public |
                BindingFlags.NonPublic,
            binder: null,
            args: new object[] { player, currentHp, Math.Max(1, currentHp) },
            culture: null)!;
        playerCreatureField.SetValue(player, creature);
        return player;
    }

    object alivePlayer = CreateProbePlayer(10);
    object firstDeadPlayer = CreateProbePlayer(0);
    object secondDeadPlayer = CreateProbePlayer(0);
    Array deadTurnPlayers = Array.CreateInstance(playerType, 3);
    deadTurnPlayers.SetValue(alivePlayer, 0);
    deadTurnPlayers.SetValue(firstDeadPlayer, 1);
    deadTurnPlayers.SetValue(secondDeadPlayer, 2);
    Type playerSetType = typeof(HashSet<>).MakeGenericType(playerType);
    MethodInfo addPlayerToSet = playerSetType.GetMethod("Add")!;
    MethodInfo containsPlayer =
        playerSetType.GetMethod("Contains")!;
    Type forcedTurnEndStateType = mod.GetType(
        "Sts2RelayOptimizer.ForcedTurnEndState",
        throwOnError: true)!;
    MethodInfo addDeadPlayers = forcedTurnEndStateType.GetMethod(
        "AddDeadPlayersToEndTurnSets",
        BindingFlags.Static | BindingFlags.NonPublic | BindingFlags.Public)!;
    object readyToEndTurn = Activator.CreateInstance(playerSetType)!;
    object cannotUnEndTurn = Activator.CreateInstance(playerSetType)!;
    addPlayerToSet.Invoke(readyToEndTurn, new[] { alivePlayer });
    int synchronizedDeadPlayers = (int)addDeadPlayers.Invoke(
        null,
        new[]
        {
            deadTurnPlayers,
            readyToEndTurn,
            cannotUnEndTurn,
            null
        })!;
    object readyWithExcludedDeadPlayer =
        Activator.CreateInstance(playerSetType)!;
    object cannotUnEndWithExcludedDeadPlayer =
        Activator.CreateInstance(playerSetType)!;
    addPlayerToSet.Invoke(
        readyWithExcludedDeadPlayer,
        new[] { alivePlayer });
    int synchronizedAfterExclusion = (int)addDeadPlayers.Invoke(
        null,
        new[]
        {
            deadTurnPlayers,
            readyWithExcludedDeadPlayer,
            cannotUnEndWithExcludedDeadPlayer,
            firstDeadPlayer
        })!;
    bool deadEndTurnStateSynchronized =
        synchronizedDeadPlayers == 2 &&
        (bool)containsPlayer.Invoke(
            readyToEndTurn,
            new[] { firstDeadPlayer })! &&
        (bool)containsPlayer.Invoke(
            readyToEndTurn,
            new[] { secondDeadPlayer })! &&
        (bool)containsPlayer.Invoke(
            cannotUnEndTurn,
            new[] { firstDeadPlayer })! &&
        (bool)containsPlayer.Invoke(
            cannotUnEndTurn,
            new[] { secondDeadPlayer })! &&
        !(bool)containsPlayer.Invoke(
            cannotUnEndTurn,
            new[] { alivePlayer })! &&
        synchronizedAfterExclusion == 1 &&
        !(bool)containsPlayer.Invoke(
            readyWithExcludedDeadPlayer,
            new[] { firstDeadPlayer })! &&
        (bool)containsPlayer.Invoke(
            readyWithExcludedDeadPlayer,
            new[] { secondDeadPlayer })!;
    FieldInfo combatTurnStateField = combatManagerType.GetField(
        "_turnState",
        BindingFlags.Instance | BindingFlags.NonPublic)!;
    FieldInfo combatAlliesField = combatStateType.GetField(
        "_allies",
        BindingFlags.Instance | BindingFlags.NonPublic)!;
    object combatManager = combatManagerType
        .GetProperty("Instance")!.GetValue(null)!;
    object? originalTurnState =
        combatTurnStateField.GetValue(combatManager);
    bool liveDeadEndTurnStateSynchronized;
    bool vanillaForcedEnd = true;
    try
    {
        object combatState = Activator.CreateInstance(
            combatStateType,
            BindingFlags.Instance | BindingFlags.Public |
                BindingFlags.NonPublic,
            binder: null,
            args: new object?[] { null, null, null, null, null, null },
            culture: null)!;
        System.Collections.IList allies =
            (System.Collections.IList)combatAlliesField.GetValue(combatState)!;
        foreach (object player in deadTurnPlayers)
        {
            allies.Add(playerCreatureField.GetValue(player)!);
        }

        Type combatTurnStateType = combatTurnStateField.FieldType;
        object turnState = Activator.CreateInstance(
            combatTurnStateType,
            BindingFlags.Instance | BindingFlags.Public |
                BindingFlags.NonPublic,
            binder: null,
            args: new[] { combatState },
            culture: null)!;
        combatTurnStateType.GetProperty("IsInProgress")!
            .SetValue(turnState, true);
        combatTurnStateField.SetValue(combatManager, turnState);

        // An unmodified remote never enqueues the relay's extra end-turn action.
        // Both Steam roles must accept the immediate native signal without marking other players.
        var manager = runManagerType.GetProperty("Instance")!.GetValue(null);
        var net = runManagerType.GetProperty("NetService")!;
        var previousNet = net.GetValue(manager);
        try
        {
            foreach (string role in new[] { "Host", "Client" })
            {
                var serviceType = game.GetType($"MegaCrit.Sts2.Core.Multiplayer.Net{role}GameService", true)!;
                object service = RuntimeHelpers.GetUninitializedObject(serviceType);
                var platform = serviceType.GetProperty("Platform")!;
                platform.SetValue(service, Enum.Parse(platform.PropertyType, "Steam"));
                net.SetValue(manager, service);
                var playerState = playerType.GetProperty("PlayerCombatState")!;
                var combatPlayer = RuntimeHelpers.GetUninitializedObject(playerState.PropertyType);
                playerState.PropertyType.GetProperty("TurnNumber")!.SetValue(combatPlayer, 1);
                playerState.SetValue(alivePlayer, combatPlayer);
                playerCmdType.GetMethod("EndTurn")!.Invoke(null, [alivePlayer, false, null]);
                foreach (string fieldName in new[] { "PlayersReadyToEndTurn", "PlayersThatCannotUnEndTurn" })
                {
                    var set = combatTurnStateType.GetProperty(fieldName)!.GetValue(turnState);
                    vanillaForcedEnd &= (bool)containsPlayer.Invoke(set, [alivePlayer])! &&
                        !(bool)containsPlayer.Invoke(set, [firstDeadPlayer])!;
                    playerSetType.GetMethod("Clear")!.Invoke(set, null);
                }
            }
        }
        finally
        {
            net.SetValue(manager, previousNet);
            playerType.GetProperty("PlayerCombatState")!.SetValue(alivePlayer, null);
        }

        MethodInfo synchronizeDeadPlayers =
            forcedTurnEndStateType.GetMethod(
                "SynchronizeDeadPlayers",
                BindingFlags.Static | BindingFlags.Public |
                    BindingFlags.NonPublic)!;
        int liveSynchronizedCount = (int)synchronizeDeadPlayers.Invoke(
            null,
            new[] { combatManager, alivePlayer })!;
        int repeatedSynchronizedCount =
            (int)synchronizeDeadPlayers.Invoke(
                null,
                new[] { combatManager, alivePlayer })!;
        object liveReadyToEndTurn =
            combatTurnStateType.GetProperty("PlayersReadyToEndTurn")!
                .GetValue(turnState)!;
        object liveCannotUnEndTurn =
            combatTurnStateType.GetProperty("PlayersThatCannotUnEndTurn")!
                .GetValue(turnState)!;
        liveDeadEndTurnStateSynchronized =
            liveSynchronizedCount == 2 &&
            repeatedSynchronizedCount == 0 &&
            (bool)containsPlayer.Invoke(
                liveReadyToEndTurn,
                new[] { firstDeadPlayer })! &&
            (bool)containsPlayer.Invoke(
                liveReadyToEndTurn,
                new[] { secondDeadPlayer })! &&
            (bool)containsPlayer.Invoke(
                liveCannotUnEndTurn,
                new[] { firstDeadPlayer })! &&
            (bool)containsPlayer.Invoke(
                liveCannotUnEndTurn,
                new[] { secondDeadPlayer })! &&
            !(bool)containsPlayer.Invoke(
                liveCannotUnEndTurn,
                new[] { alivePlayer })!;
    }
    finally
    {
        combatTurnStateField.SetValue(combatManager, originalTurnState);
    }
    Type abstractRoomType = game.GetType(
        "MegaCrit.Sts2.Core.Rooms.AbstractRoom",
        throwOnError: true)!;
    Type merchantSynchronizerType = game.GetType(
        "MegaCrit.Sts2.Core.Multiplayer.Game.MerchantSynchronizer",
        throwOnError: true)!;
    Type restSiteSynchronizerType = game.GetType(
        "MegaCrit.Sts2.Core.Multiplayer.Game.RestSiteSynchronizer",
        throwOnError: true)!;
    Type treasureSynchronizerType = game.GetType(
        "MegaCrit.Sts2.Core.Multiplayer.Game.TreasureRoomRelicSynchronizer",
        throwOnError: true)!;
    Type locationBufferType = game.GetType(
        "MegaCrit.Sts2.Core.Multiplayer.Game.RunLocationTargetedMessageBuffer",
        throwOnError: true)!;
    Type eventSynchronizerType = game.GetType(
        "MegaCrit.Sts2.Core.Multiplayer.Game.EventSynchronizer",
        throwOnError: true)!;
    Type progressSaveManagerType = game.GetType(
        "MegaCrit.Sts2.Core.Saves.Managers.ProgressSaveManager",
        throwOnError: true)!;
    Type runHistoryUtilitiesType = game.GetType(
        "MegaCrit.Sts2.Core.Runs.RunHistoryUtilities",
        throwOnError: true)!;
    Type runHistoryScreenType = game.GetType(
        "MegaCrit.Sts2.Core.Nodes.Screens.RunHistoryScreen.NRunHistory",
        throwOnError: true)!;
    Type platformUtilType = game.GetType(
        "MegaCrit.Sts2.Core.Platform.PlatformUtil",
        throwOnError: true)!;
    Type peerVersionInfoType = game.GetType(
        "MegaCrit.Sts2.Core.Multiplayer.PeerVersionInfo",
        throwOnError: true)!;
    Type steamInitializerType = game.GetType(
        "MegaCrit.Sts2.Core.Platform.Steam.SteamInitializer",
        throwOnError: true)!;
    Type commandLineHelperType = game.GetType(
        "MegaCrit.Sts2.Core.Helpers.CommandLineHelper",
        throwOnError: true)!;
    bool forcedEndTurnPatched = patchedMethods.Any(method =>
        method.DeclaringType == playerCmdType &&
        method.Name == "EndTurn");
    bool endTurnStatePatched =
        patchedMethods.Any(method =>
            method.DeclaringType == combatManagerType &&
            method.Name == "SetReadyToEndTurn") &&
        patchedMethods.Any(method =>
            method.DeclaringType == combatManagerType &&
            method.Name == "CanUnEndTurn");
    bool runningJoinPatched = patchedMethods.Any(method =>
        method.DeclaringType == joinScreenType &&
        method.Name == "JoinGameAsync");
    bool rejoinSnapshotPatched = patchedMethods.Any(method =>
        method.DeclaringType == runManagerType &&
        method.Name == "GetRejoinMessage");
    bool runLobbyRejoinPatched = patchedMethods.Any(method =>
        method.DeclaringType == runLobbyType &&
        method.Name == "HandleClientRejoinRequestMessage");
    bool runInitializationPatched = patchedMethods.Any(method =>
        method.DeclaringType == runManagerType &&
        method.Name == "InitializeShared");
    bool runCleanupPatched = patchedMethods.Any(method =>
        method.DeclaringType == runManagerType &&
        method.Name == "CleanUp");
    bool roomRestorePatched =
        patchedMethods.Any(method =>
            method.DeclaringType == abstractRoomType &&
            method.Name == "FromSerializable") &&
        patchedMethods.Any(method =>
            method.DeclaringType == merchantSynchronizerType &&
            method.Name == "OnMerchantEntered") &&
        patchedMethods.Any(method =>
            method.DeclaringType == restSiteSynchronizerType &&
            method.Name == "BeginRestSite") &&
        patchedMethods.Any(method =>
            method.DeclaringType == treasureSynchronizerType &&
            method.Name == "BeginRelicPicking");
    bool rejoinLocationCompatibilityPatched =
        patchedMethods.Any(method =>
            method.DeclaringType == locationBufferType &&
            method.Name == "OnLocationChanged") &&
        locationBufferType.GetField(
            "_visitedLocations",
            BindingFlags.Instance | BindingFlags.NonPublic) != null &&
        mod.GetType(
            "Sts2RelayOptimizer.RelayRejoinLocationCompatibility",
            throwOnError: false)?.GetMethod(
                "Arm",
                BindingFlags.Static | BindingFlags.NonPublic |
                    BindingFlags.Public) != null;
    bool recoveryStateSchema =
        combatManagerType.GetField(
            "_turnState",
            BindingFlags.Instance | BindingFlags.NonPublic) != null &&
        mapSelectionType.GetField(
            "_votes",
            BindingFlags.Instance | BindingFlags.NonPublic) != null &&
        mapSelectionType.GetField(
            "_acceptingVotesFromSource",
            BindingFlags.Instance | BindingFlags.NonPublic) != null &&
        peerInputType.GetField(
            "_inputStates",
            BindingFlags.Instance | BindingFlags.NonPublic) != null &&
        peerInputType.GetMethod(
            "HandlePeerInputMessage",
            BindingFlags.Instance | BindingFlags.NonPublic) != null &&
        mod.GetType(
            "Sts2RelayOptimizer.RelayPeerInputSnapshotMessage",
            throwOnError: false) != null;
    bool eventStateSchema =
        eventSynchronizerType.GetField(
            "_events",
            BindingFlags.Instance | BindingFlags.NonPublic) != null ||
        eventSynchronizerType.GetField(
            "_playerEvents",
            BindingFlags.Instance | BindingFlags.NonPublic)?
            .FieldType.GetGenericArguments().FirstOrDefault()?
            .GetField(
                "eventModel",
                BindingFlags.Instance | BindingFlags.Public |
                    BindingFlags.NonPublic) != null ||
        eventSynchronizerType.GetProperty(
            "Events",
            BindingFlags.Instance | BindingFlags.Public |
                BindingFlags.NonPublic) != null;
    bool combatCardIdSchema =
        combatCardDbType.GetField(
            "_nextId",
            BindingFlags.Instance | BindingFlags.NonPublic) != null &&
        combatCardDbType.GetField(
            "_idToCard",
            BindingFlags.Instance | BindingFlags.NonPublic) != null &&
        combatCardDbType.GetField(
            "_cardToId",
            BindingFlags.Instance | BindingFlags.NonPublic) != null &&
        combatCardDbType.GetMethod(
            "StartCombat",
            BindingFlags.Instance | BindingFlags.Public) != null &&
        combatCardDbType.GetMethod(
            "OnCombatEnded",
            BindingFlags.Instance | BindingFlags.NonPublic) != null;
    bool recoveryRuntimeSchema =
        combatStateType.GetMethod(
            "AddCard",
            BindingFlags.Instance | BindingFlags.Public,
            binder: null,
            types: new[] { cardModelType, playerType },
            modifiers: null) != null &&
        checksumTrackerType.GetProperty("IsEnabled")?.CanWrite == true;
    bool saveIdentityPatched =
        patchedMethods.Any(method =>
            method.DeclaringType == progressSaveManagerType &&
            method.Name == "UpdateWithRunData") &&
        patchedMethods.Any(method =>
            method.DeclaringType == runHistoryUtilitiesType &&
            method.Name == "CreateRunHistoryEntry") &&
        patchedMethods.Any(method =>
            method.DeclaringType == runHistoryScreenType &&
            method.Name == "DisplayRun") &&
        patchedMethods.Any(method =>
            method.DeclaringType == platformUtilType &&
            method.Name == "GetLocalPlayerId");
    bool nonGameplayClassificationPatched =
        patchedMethods.Any(method =>
            method.DeclaringType == peerVersionInfoType &&
            method.Name == "LocalDefault");
    bool nonSteamHostPlatformPatched =
        patchedMethods.Any(method =>
            method.DeclaringType == steamInitializerType &&
            method.Name == "get_Initialized") &&
        patchedMethods.Any(method =>
            method.DeclaringType == commandLineHelperType &&
            method.Name == "HasArg");
    Type relayPatchesType = mod.GetType(
        "Sts2RelayOptimizer.RelayPatches",
        throwOnError: true)!;
    MethodInfo? resolveHostPlatform = relayPatchesType.GetMethod(
        "ResolveHostPlatform",
        BindingFlags.Static | BindingFlags.NonPublic | BindingFlags.Public);
    MethodInfo? shouldSuppressFastMp = relayPatchesType.GetMethod(
        "ShouldSuppressFastMp",
        BindingFlags.Static | BindingFlags.NonPublic | BindingFlags.Public);
    bool nonSteamHostSelection =
        resolveHostPlatform != null &&
        shouldSuppressFastMp != null &&
        (bool)resolveHostPlatform.Invoke(
            null,
            new object[] { false, true, true })! &&
        !(bool)resolveHostPlatform.Invoke(
            null,
            new object[] { false, true, false })! &&
        !(bool)resolveHostPlatform.Invoke(
            null,
            new object[] { false, false, true })! &&
        (bool)resolveHostPlatform.Invoke(
            null,
            new object[] { true, false, false })! &&
        (bool)shouldSuppressFastMp.Invoke(
            null,
            new object[] { "fastmp", true, true })! &&
        !(bool)shouldSuppressFastMp.Invoke(
            null,
            new object[] { "fastmp", true, false })! &&
        !(bool)shouldSuppressFastMp.Invoke(
            null,
            new object[] { "other", true, true })!;
    Type relayNameDirectoryType = mod.GetType(
        "Sts2RelayOptimizer.RelayNameDirectory",
        throwOnError: true)!;
    Type relayJoinScreenType = mod.GetType(
        "Sts2RelayOptimizer.RelayJoinScreen",
        throwOnError: true)!;
    MethodInfo resolveJoinTitle = relayJoinScreenType.GetMethod(
        "ResolveTitleForLanguage",
        BindingFlags.Static | BindingFlags.NonPublic | BindingFlags.Public)!;
    Type platformType = game.GetType(
        "MegaCrit.Sts2.Core.Platform.PlatformType",
        throwOnError: true)!;
    MethodInfo registerRelayName = relayNameDirectoryType.GetMethod(
        "Register",
        BindingFlags.Instance | BindingFlags.Public)!;
    MethodInfo beginRelayNames = relayNameDirectoryType.GetMethod("BeginSession")!;
    MethodInfo endRelayNames = relayNameDirectoryType.GetMethod("EndSession")!;
    MethodInfo tryGetRelayName = relayNameDirectoryType.GetMethod(
        "TryGet",
        BindingFlags.Static | BindingFlags.Public)!;
    MethodInfo getRawPlayerName = platformUtilType.GetMethod(
        "GetPlayerNameRaw",
        BindingFlags.Static | BindingFlags.Public)!;
    object platformNone = Enum.Parse(platformType, "None");
    object oldNames = beginRelayNames.Invoke(null, new object[] { 1UL, "Previous Host" })!;
    object activeNames = beginRelayNames.Invoke(null, new object[] { 1UL, "Active Host" })!;
    bool oldSessionEnded = (bool)endRelayNames.Invoke(oldNames, null)!;
    registerRelayName.Invoke(activeNames, new object[] { 999UL, "Named Client" });
    string namedPlayer = (string)getRawPlayerName.Invoke(
        null,
        new[] { platformNone, (object)999UL })!;
    registerRelayName.Invoke(
        activeNames,
        new object[] { 998UL, "998" });
    object?[] numericNameArguments = { 998UL, string.Empty };
    bool numericNameRejected =
        !(bool)tryGetRelayName.Invoke(null, numericNameArguments)!;
    Type relayApiType = mod.GetType("Sts2RelayOptimizer.RelayApi", throwOnError: true)!;
    Type relayRoomType = mod.GetType("Sts2RelayOptimizer.RelayRoomInfo", throwOnError: true)!;
    Type catalogType = mod.GetType("Sts2RelayOptimizer.RelayRoomCatalog", throwOnError: true)!;
    Array rooms = Array.CreateInstance(relayRoomType, 2);
    foreach ((int index, string room, string hostName) in new[]
             { (0, "room-a", "First Host"), (1, "room-b", "Second Host") })
    {
        using System.Text.Json.JsonDocument roomJson = System.Text.Json.JsonDocument.Parse(
            $$"""{"roomId":"{{room}}","hostName":"{{hostName}}","joinable":true,"players":[{"netId":"1","name":"{{hostName}}"}]}""");
        rooms.SetValue(relayApiType.GetMethod("ParseRoom")!.Invoke(
            null, new object[] { roomJson.RootElement }), index);
    }
    MethodInfo replaceNameTestCatalog = catalogType.GetMethod("Replace")!;
    replaceNameTestCatalog.Invoke(null, new object[] { rooms });
    object?[] roomAId = { "room-a", 0UL };
    object?[] roomBId = { "room-b", 0UL };
    MethodInfo getNameTestDisplayId = catalogType.GetMethod("TryGetDisplayId")!;
    bool bothRoomsListed = (bool)getNameTestDisplayId.Invoke(null, roomAId)! &&
        (bool)getNameTestDisplayId.Invoke(null, roomBId)!;
    object?[] roomAName = { roomAId[1], null };
    object?[] roomBName = { roomBId[1], null };
    MethodInfo getNameTestDisplayName = catalogType.GetMethod("TryGetDisplayName")!;
    bool separateDirectoryNames = bothRoomsListed &&
        (bool)getNameTestDisplayName.Invoke(null, roomAName)! &&
        (bool)getNameTestDisplayName.Invoke(null, roomBName)! &&
        ((string)roomAName[1]!).Contains("First Host") &&
        ((string)roomBName[1]!).Contains("Second Host");
    object?[] hostNameArguments = { 1UL, null };
    bool activeHostUnchanged = (bool)tryGetRelayName.Invoke(null, hostNameArguments)! &&
        (string?)hostNameArguments[1] == "Active Host";
    replaceNameTestCatalog.Invoke(null, new object[] { Array.CreateInstance(relayRoomType, 0) });
    endRelayNames.Invoke(activeNames, null);
    const ulong unknownSteamId = 76561198012345678UL;
    MethodInfo isDisplayName = relayNameDirectoryType.GetMethod(
        "IsDisplayName", BindingFlags.Static | BindingFlags.NonPublic)!;
    bool identityCodesRejected = new[] { unknownSteamId.ToString(), "STEAM_0:1:1234", "[U:1:1234]" }
        .All(value => !(bool)isDisplayName.Invoke(null, new object[] { value, unknownSteamId })!);
    bool nameDirectoryHealthy =
        namedPlayer == "Named Client" &&
        !oldSessionEnded &&
        identityCodesRejected &&
        numericNameRejected &&
        separateDirectoryNames &&
        activeHostUnchanged &&
        !(bool)getNameTestDisplayName.Invoke(null, roomAName)! &&
        !(bool)tryGetRelayName.Invoke(null, hostNameArguments)!;
    string relayJoinTitle = (string)resolveJoinTitle.Invoke(
        null,
        new object[] { true, "zhs" })!;
    string vanillaJoinTitle = (string)resolveJoinTitle.Invoke(
        null,
        new object[] { false, "zhs" })!;
    bool joinTitleRestored =
        relayJoinTitle == "选择服务器上的房间" &&
        vanillaJoinTitle != relayJoinTitle;
    Type rejoinPolicyType = mod.GetType(
        "Sts2RelayOptimizer.RelayRejoinPolicy",
        throwOnError: true)!;
    MethodInfo? setRejoinPolicy = rejoinPolicyType.GetMethod(
        "Set",
        BindingFlags.Static | BindingFlags.NonPublic | BindingFlags.Public);
    MethodInfo? applyRejoinPolicy = rejoinPolicyType.GetMethod(
        "ApplyState",
        BindingFlags.Static | BindingFlags.NonPublic | BindingFlags.Public);
    bool roomReconnectPolicy =
        setRejoinPolicy != null &&
        applyRejoinPolicy != null &&
        rejoinPolicyType.GetProperty(
            "Enabled",
            BindingFlags.Static | BindingFlags.NonPublic | BindingFlags.Public) != null;
    Type relayTextType = mod.GetType(
        "Sts2RelayOptimizer.RelayText",
        throwOnError: true)!;
    MethodInfo getLocalizedText = relayTextType.GetMethod(
        "GetForLanguage",
        BindingFlags.Static | BindingFlags.NonPublic | BindingFlags.Public)!;
    string englishSettingsText = (string)getLocalizedText.Invoke(
        null,
        new object[]
        {
            "eng",
            "settings.button",
            Array.Empty<object>()
        })!;
    string chineseSettingsText = (string)getLocalizedText.Invoke(
        null,
        new object[]
        {
            "zhs",
            "settings.button",
            Array.Empty<object>()
        })!;
    string traditionalSettingsText = (string)getLocalizedText.Invoke(
        null,
        new object[] { "zht", "settings.button", Array.Empty<object>() })!;
    string fallbackSettingsText = (string)getLocalizedText.Invoke(
        null,
        new object[] { "jpn", "settings.button", Array.Empty<object>() })!;
    Type fontManagerType = game.GetType(
        "MegaCrit.Sts2.Core.Localization.Fonts.FontManager",
        throwOnError: true)!;
    MethodInfo needsFontSubstitution = fontManagerType.GetMethod(
        "NeedsFontSubstitution",
        BindingFlags.Static | BindingFlags.Public)!;
    bool localizationAndFont =
        englishSettingsText == "Relay Settings" &&
        chineseSettingsText == "联机优化设置" &&
        traditionalSettingsText == "連線最佳化設定" &&
        fallbackSettingsText == englishSettingsText &&
        (bool)needsFontSubstitution.Invoke(null, new object[] { "zhs" })!;
    MethodInfo safeMessage = relayTextType.GetMethod(
        "SafeMessageForLanguage",
        BindingFlags.Static | BindingFlags.NonPublic | BindingFlags.Public)!;
    string englishFallback = (string)safeMessage.Invoke(
        null,
        new object[] { "eng", "内部错误" })!;
    bool englishTextIsClean = !englishFallback.Any(character =>
        character is >= '\u3400' and <= '\u9fff');

    Type resumeMessageType = mod.GetType(
        "Sts2RelayOptimizer.RelayRunResumeMessage",
        throwOnError: true)!;
    Type roomStateType = mod.GetType(
        "Sts2RelayOptimizer.RelayRoomResumeState",
        throwOnError: true)!;
    Type readyMessageType = mod.GetType(
        "Sts2RelayOptimizer.RelayRunResumeReadyMessage",
        throwOnError: true)!;
    bool resumeMessageSchema =
        resumeMessageType.GetField("nextCombatCardId") != null &&
        resumeMessageType.GetField("combatCardIds") != null &&
        resumeMessageType.GetField("combatCardFingerprint") != null &&
        resumeMessageType.GetField("room") != null &&
        readyMessageType.GetField("roomStateFingerprint") != null;
    Type relayClientRuntimeType = mod.GetType(
        "Sts2RelayOptimizer.RelayClientRuntime",
        throwOnError: true)!;
    Type webSocketNetClientType = mod.GetType(
        "Sts2RelayOptimizer.WebSocketNetClient",
        throwOnError: true)!;
    Type webSocketNetHostType = mod.GetType(
        "Sts2RelayOptimizer.WebSocketNetHost",
        throwOnError: true)!;
    const string PresenceGroupProbe = "rich-presence-room-probe";
    object presenceRuntime = RuntimeHelpers.GetUninitializedObject(
        relayClientRuntimeType);
    relayClientRuntimeType.GetField(
        "_roomId",
        BindingFlags.Instance | BindingFlags.NonPublic)!
        .SetValue(presenceRuntime, PresenceGroupProbe);
    object presenceClient = RuntimeHelpers.GetUninitializedObject(
        webSocketNetClientType);
    webSocketNetClientType.GetField(
        "_runtime",
        BindingFlags.Instance | BindingFlags.NonPublic)!
        .SetValue(presenceClient, presenceRuntime);
    webSocketNetClientType.GetField(
        "_connected",
        BindingFlags.Instance | BindingFlags.NonPublic)!
        .SetValue(presenceClient, true);
    object presenceHost = RuntimeHelpers.GetUninitializedObject(
        webSocketNetHostType);
    webSocketNetHostType.GetField(
        "_roomId",
        BindingFlags.Instance | BindingFlags.NonPublic)!
        .SetValue(presenceHost, PresenceGroupProbe);
    webSocketNetHostType.GetField(
        "_connected",
        BindingFlags.Instance | BindingFlags.NonPublic)!
        .SetValue(presenceHost, true);
    string clientPresenceGroup = (string)webSocketNetClientType.GetMethod(
        "GetRawLobbyIdentifier",
        BindingFlags.Instance | BindingFlags.Public)!
        .Invoke(presenceClient, null)!;
    string hostPresenceGroup = (string)webSocketNetHostType.GetMethod(
        "GetRawLobbyIdentifier",
        BindingFlags.Instance | BindingFlags.Public)!
        .Invoke(presenceHost, null)!;
    bool richPresenceGrouping =
        clientPresenceGroup == PresenceGroupProbe &&
        hostPresenceGroup == PresenceGroupProbe &&
        string.Equals(
            clientPresenceGroup,
            hostPresenceGroup,
            StringComparison.Ordinal);
    bool roomStateSchema =
        roomStateType.GetField("fingerprint") != null &&
        roomStateType.GetField("eventPlayers") != null &&
        roomStateType.GetField("restPlayers") != null &&
        roomStateType.GetField("shopPlayers") != null &&
        roomStateType.GetField("treasureRelics") != null &&
        roomStateType.GetField("treasureVotes") != null;
    Type playerInfoType = mod.GetType(
        "Sts2RelayOptimizer.RelayPlayerInfo",
        throwOnError: true)!;
    Type savedSlotInfoType = mod.GetType(
        "Sts2RelayOptimizer.RelaySavedSlot",
        throwOnError: true)!;
    Type roomInfoType = mod.GetType(
        "Sts2RelayOptimizer.RelayRoomInfo",
        throwOnError: true)!;
    Type roomCatalogType = mod.GetType(
        "Sts2RelayOptimizer.RelayRoomCatalog",
        throwOnError: true)!;
    System.Collections.IList roomPlayers =
        (System.Collections.IList)Activator.CreateInstance(
            typeof(List<>).MakeGenericType(playerInfoType))!;
    roomPlayers.Add(Activator.CreateInstance(
        playerInfoType,
        1UL,
        "Host"));
    roomPlayers.Add(Activator.CreateInstance(
        playerInfoType,
        123UL,
        "Client"));
    System.Collections.IList roomSavedSlots =
        (System.Collections.IList)Activator.CreateInstance(
            typeof(List<>).MakeGenericType(savedSlotInfoType))!;
    object CreateRoomInfo(bool started) =>
        Activator.CreateInstance(
            roomInfoType,
            "room-status-memory",
            "Memory Room",
            "Host",
            2,
            4,
            true,
            started,
            true,
            true,
            0,
            roomPlayers,
            roomSavedSlots)!;
    MethodInfo replaceRooms = roomCatalogType.GetMethod(
        "Replace",
        BindingFlags.Static | BindingFlags.Public)!;
    MethodInfo tryGetDisplayId = roomCatalogType.GetMethod(
        "TryGetDisplayId",
        BindingFlags.Static | BindingFlags.Public)!;
    MethodInfo tryGetDisplayName = roomCatalogType.GetMethod(
        "TryGetDisplayName",
        BindingFlags.Static | BindingFlags.Public)!;
    string RoomLabel(bool started)
    {
        Array rooms = Array.CreateInstance(roomInfoType, 1);
        rooms.SetValue(CreateRoomInfo(started), 0);
        _ = replaceRooms.Invoke(null, new object[] { rooms });
        object?[] displayArguments =
        {
            "room-status-memory",
            0UL
        };
        if (!(bool)tryGetDisplayId.Invoke(null, displayArguments)!)
        {
            return string.Empty;
        }
        object?[] nameArguments =
        {
            displayArguments[1]!,
            string.Empty
        };
        return (bool)tryGetDisplayName.Invoke(null, nameArguments)!
            ? (string)nameArguments[1]!
            : string.Empty;
    }
    string lobbyRoomLabel = RoomLabel(started: false);
    string runningRoomLabel = RoomLabel(started: true);
    roomCatalogType.GetMethod(
        "Clear",
        BindingFlags.Static | BindingFlags.Public)!.Invoke(null, null);
    bool roomStatusLabels =
        !lobbyRoomLabel.Contains("Rejoin", StringComparison.Ordinal) &&
        runningRoomLabel.Contains("Rejoin", StringComparison.Ordinal);
    Type saveIdentityType = mod.GetType(
        "Sts2RelayOptimizer.RelaySaveIdentity",
        throwOnError: true)!;
    System.Text.Json.Nodes.JsonNode identityJson =
        System.Text.Json.Nodes.JsonNode.Parse(
            """
            {
              "players": [
                { "net_id": 1 },
                { "net_id": 2463202948092868773 }
              ],
              "map_point_history": [
                { "playerId": 1 },
                { "player_id": 2463202948092868773 }
              ]
            }
            """)!;
    MethodInfo remapIdentityIds = saveIdentityType.GetMethod(
        "RemapPlayerIds",
        BindingFlags.Static | BindingFlags.NonPublic | BindingFlags.Public)!;
    System.Text.Json.Nodes.JsonNode remappedIdentity =
        (System.Text.Json.Nodes.JsonNode)remapIdentityIds.Invoke(
            null,
            new object[]
            {
                identityJson,
                new Dictionary<ulong, ulong>
                {
                    [1] = 2463202948092868773,
                    [2463202948092868773] = 1
                },
                true
            })!;
    MethodInfo selectLocalIdentity = saveIdentityType.GetMethod(
        "TrySelectLocalPlayerId",
        BindingFlags.Static | BindingFlags.NonPublic | BindingFlags.Public)!;
    object?[] identitySelectionArguments =
    {
        new ulong[] { 1, 123, 456 },
        123UL,
        456UL,
        789UL,
        null,
        0UL
    };
    bool identitySelection = (bool)selectLocalIdentity.Invoke(
        null,
        identitySelectionArguments)!;
    object?[] rememberedIdentityArguments =
    {
        new ulong[] { 1, 123, 456 },
        999UL,
        456UL,
        789UL,
        null,
        0UL
    };
    bool rememberedIdentitySelection = (bool)selectLocalIdentity.Invoke(
        null,
        rememberedIdentityArguments)!;
    MethodInfo mapHistoryNames = saveIdentityType.GetMethod(
        "MapHistoryNames",
        BindingFlags.Static | BindingFlags.NonPublic)!;
    IReadOnlyDictionary<ulong, string> mappedHistoryNames =
        (IReadOnlyDictionary<ulong, string>)mapHistoryNames.Invoke(
            null,
            new object[]
            {
                456UL,
                true,
                new Dictionary<ulong, string>
                {
                    [1] = "Host",
                    [456] = "Client"
                }
            })!;
    System.Text.Json.Nodes.JsonArray remappedPlayers =
        remappedIdentity["players"]!.AsArray();
    System.Text.Json.Nodes.JsonArray remappedMapHistory =
        remappedIdentity["map_point_history"]!.AsArray();
    bool saveIdentitySchema =
        identitySelection &&
        (ulong)identitySelectionArguments[5]! == 123 &&
        rememberedIdentitySelection &&
        (ulong)rememberedIdentityArguments[5]! == 456 &&
        mappedHistoryNames[1] == "Client" &&
        mappedHistoryNames[456] == "Host" &&
        remappedPlayers[0]!["net_id"]!.GetValue<ulong>() ==
            2463202948092868773UL &&
        remappedPlayers[1]!["net_id"]!.GetValue<ulong>() == 1UL &&
        remappedMapHistory[0]!["playerId"]!.GetValue<ulong>() ==
            2463202948092868773UL &&
        remappedMapHistory[1]!["player_id"]!.GetValue<ulong>() == 1UL;
    Type combatCardIdStateType = mod.GetType(
        "Sts2RelayOptimizer.RelayCombatCardIdState",
        throwOnError: true)!;
    object cardIdState = Activator.CreateInstance(combatCardIdStateType)!;
    combatCardIdStateType.GetField("playerId")!.SetValue(cardIdState, 123ul);
    combatCardIdStateType.GetField("pileType")!.SetValue(cardIdState, 2);
    combatCardIdStateType.GetField("cardIndex")!.SetValue(cardIdState, 3);
    combatCardIdStateType.GetField("cardId")!.SetValue(cardIdState, 4u);
    Type cardIdListType = typeof(List<>).MakeGenericType(
        combatCardIdStateType);
    System.Collections.IList cardIdList =
        (System.Collections.IList)Activator.CreateInstance(cardIdListType)!;
    cardIdList.Add(cardIdState);
    Type packetWriterType = game.GetType(
        "MegaCrit.Sts2.Core.Multiplayer.Serialization.PacketWriter",
        throwOnError: true)!;
    Type packetReaderType = game.GetType(
        "MegaCrit.Sts2.Core.Multiplayer.Serialization.PacketReader",
        throwOnError: true)!;
    object resumeMessage = Activator.CreateInstance(resumeMessageType)!;
    resumeMessageType.GetField("nextCombatCardId")!.SetValue(
        resumeMessage,
        5u);
    resumeMessageType.GetField("combatCardIds")!.SetValue(
        resumeMessage,
        cardIdList);
    resumeMessageType.GetField("combatCardFingerprint")!.SetValue(
        resumeMessage,
        "card-fingerprint");
    object roomState = Activator.CreateInstance(roomStateType)!;
    roomStateType.GetField("fingerprint")!.SetValue(
        roomState,
        "room-fingerprint");
    roomStateType.GetField("roomType")!.SetValue(
        roomState,
        Enum.Parse(
            game.GetType(
                "MegaCrit.Sts2.Core.Rooms.RoomType",
                throwOnError: true)!,
            "Shop"));
    resumeMessageType.GetField("room")!.SetValue(resumeMessage, roomState);
    object writer = Activator.CreateInstance(packetWriterType)!;
    resumeMessageType.GetMethod("Serialize")!.Invoke(resumeMessage, new[] { writer });
    byte[] packetBuffer = (byte[])packetWriterType.GetProperty("Buffer")!.GetValue(writer)!;
    int packetLength = (int)packetWriterType.GetProperty("BytePosition")!.GetValue(writer)!;
    object reader = Activator.CreateInstance(packetReaderType)!;
    packetReaderType.GetMethod("Reset")!.Invoke(reader, new object[] { packetBuffer[..packetLength] });
    object deserialized = Activator.CreateInstance(resumeMessageType)!;
    resumeMessageType.GetMethod("Deserialize")!.Invoke(deserialized, new[] { reader });
    object[] restoredCardIds = ((System.Collections.IEnumerable)resumeMessageType
        .GetField("combatCardIds")!.GetValue(deserialized)!)
        .Cast<object>()
        .ToArray();
    object restoredCardId = restoredCardIds.Single();
    bool resumeRoundTrip =
        (uint)resumeMessageType.GetField("nextCombatCardId")!
            .GetValue(deserialized)! == 5u &&
        (string)resumeMessageType.GetField("combatCardFingerprint")!
            .GetValue(deserialized)! == "card-fingerprint" &&
        (ulong)combatCardIdStateType.GetField("playerId")!
            .GetValue(restoredCardId)! == 123ul &&
        (int)combatCardIdStateType.GetField("pileType")!
            .GetValue(restoredCardId)! == 2 &&
        (int)combatCardIdStateType.GetField("cardIndex")!
            .GetValue(restoredCardId)! == 3 &&
        (uint)combatCardIdStateType.GetField("cardId")!
            .GetValue(restoredCardId)! == 4u &&
        (string)roomStateType.GetField("fingerprint")!
            .GetValue(
                resumeMessageType.GetField("room")!
                    .GetValue(deserialized))! == "room-fingerprint";

    FieldInfo mapModeField = resumeMessageType.GetField("mapResumeMode")!;
    Type mapVoteStateType = mod.GetType("Sts2RelayOptimizer.RelayMapVoteState", throwOnError: true)!;
    System.Collections.IList savedVotes = (System.Collections.IList)Activator.CreateInstance(
        typeof(List<>).MakeGenericType(mapVoteStateType))!;
    object savedVote = Activator.CreateInstance(mapVoteStateType)!;
    mapVoteStateType.GetField("hasVote")!.SetValue(savedVote, true);
    mapVoteStateType.GetField("mapGenerationCount")!.SetValue(savedVote, 3);
    mapVoteStateType.GetField("col")!.SetValue(savedVote, 2);
    mapVoteStateType.GetField("row")!.SetValue(savedVote, 1);
    savedVotes.Add(savedVote);
    savedVotes.Add(Activator.CreateInstance(mapVoteStateType)!);
    resumeMessageType.GetField("mapGenerationCount")!.SetValue(resumeMessage, 3);
    resumeMessageType.GetField("mapVotes")!.SetValue(resumeMessage, savedVotes);
    Type mapRunType = game.GetType("MegaCrit.Sts2.Core.Runs.RunState", throwOnError: true)!;
    object mapRun = RuntimeHelpers.GetUninitializedObject(mapRunType);
    const BindingFlags instanceFields = BindingFlags.Instance | BindingFlags.NonPublic;
    System.Collections.IList InitializeList(object instance, string name)
    {
        FieldInfo field = instance.GetType().GetField(name, instanceFields)!;
        var list = (System.Collections.IList)Activator.CreateInstance(field.FieldType)!;
        field.SetValue(instance, list);
        return list;
    }
    System.Collections.IList visitedCoords = InitializeList(mapRun, "_visitedMapCoords");
    visitedCoords.Add(Activator.CreateInstance(visitedCoords.GetType().GetGenericArguments()[0], 1, 0));
    System.Collections.IList mapPlayers = InitializeList(mapRun, "_players");
    mapPlayers.Add(null);
    mapPlayers.Add(null);
    System.Collections.IList mapRooms = InitializeList(mapRun, "_currentRooms");
    object voteSource = mapRunType.GetProperty("MapLocation")!.GetValue(mapRun)!;
    resumeMessageType.GetField("mapVoteSource")!.SetValue(resumeMessage, voteSource);
    object RoundTripMapMessage(string mode)
    {
        mapModeField.SetValue(resumeMessage, Enum.Parse(mapModeField.FieldType, mode));
        packetWriterType.GetMethod("Reset")!.Invoke(writer, null);
        resumeMessageType.GetMethod("Serialize")!.Invoke(resumeMessage, new[] { writer });
        int length = (int)packetWriterType.GetProperty("BytePosition")!.GetValue(writer)!;
        byte[] buffer = (byte[])packetWriterType.GetProperty("Buffer")!.GetValue(writer)!;
        packetReaderType.GetMethod("Reset")!.Invoke(reader, new object[] { buffer[..length] });
        object result = Activator.CreateInstance(resumeMessageType)!;
        resumeMessageType.GetMethod("Deserialize")!.Invoke(result, new[] { reader });
        return result;
    }
    object legacyMapMessage = RoundTripMapMessage("None");
    int legacyMapLength = (int)packetWriterType.GetProperty("BytePosition")!.GetValue(writer)!;
    object selectionMapMessage = RoundTripMapMessage("Selection");
    int selectionMapLength = (int)packetWriterType.GetProperty("BytePosition")!.GetValue(writer)!;
    object completedMapMessage = RoundTripMapMessage("CompletedRoom");
    bool mapResumePacket =
        mapModeField.GetValue(legacyMapMessage)?.ToString() == "None" &&
        mapModeField.GetValue(selectionMapMessage)?.ToString() == "Selection" &&
        mapModeField.GetValue(completedMapMessage)?.ToString() == "CompletedRoom" &&
        selectionMapLength == legacyMapLength + 1;

    FieldInfo actChangeField = resumeMessageType.GetField("actChange")!;
    Type actStateType = actChangeField.FieldType;
    object actChange = Activator.CreateInstance(actStateType, 1, 0, new List<ulong> { 101, 303 })!;
    actChangeField.SetValue(resumeMessage, actChange);
    object bossMessage = RoundTripMapMessage("None");
    actChangeField.SetValue(resumeMessage, null);
    object restoredActChange = actChangeField.GetValue(bossMessage)!;
    bool actChangePacket =
        actChangeField.GetValue(legacyMapMessage) == null &&
        actChangeField.GetValue(selectionMapMessage) == null &&
        mapModeField.GetValue(bossMessage)?.ToString() == "None" &&
        (int)actStateType.GetProperty("ActIndex")!.GetValue(restoredActChange)! == 1 &&
        (int)actStateType.GetProperty("LastTransitioningActIndex")!.GetValue(restoredActChange)! == 0 &&
        ((List<ulong>)actStateType.GetProperty("ReadyPlayerIds")!.GetValue(restoredActChange)!)
            .SequenceEqual(new[] { 101UL, 303UL });

    object bossRun = RuntimeHelpers.GetUninitializedObject(mapRunType);
    mapRunType.GetField("_currentActIndex", instanceFields)!.SetValue(bossRun, 1);
    System.Collections.IList bossPlayers = InitializeList(bossRun, "_players");
    Type bossPlayerType = bossPlayers.GetType().GetGenericArguments()[0];
    foreach (ulong id in new[] { 202UL, 303UL, 101UL })
    {
        object player = RuntimeHelpers.GetUninitializedObject(bossPlayerType);
        bossPlayerType.GetField("<NetId>k__BackingField", instanceFields)!.SetValue(player, id);
        bossPlayers.Add(player);
    }
    Type actSyncType = game.GetType("MegaCrit.Sts2.Core.Multiplayer.Game.ActChangeSynchronizer", throwOnError: true)!;
    // The native constructor initializes the Godot logger, which is unavailable in the client probe.
    object bossActSync = RuntimeHelpers.GetUninitializedObject(actSyncType);
    actSyncType.GetField("_readyPlayers", instanceFields)!.SetValue(bossActSync, new List<bool> { false, false, false });
    actSyncType.GetField("_lastTransitioningActIndex", instanceFields)!.SetValue(bossActSync, -1);
    Type actResyncType = mod.GetType("Sts2RelayOptimizer.RelayActChangeResync", throwOnError: true)!;
    const BindingFlags nonPublicStatic = BindingFlags.Static | BindingFlags.NonPublic;
    MethodInfo applyActChange = actResyncType.GetMethod("ApplyState", nonPublicStatic)!;
    applyActChange.Invoke(null, new[] { bossRun, bossActSync, restoredActChange });
    object rereadActChange = actResyncType.GetMethod("ReadState", nonPublicStatic)!
        .Invoke(null, new[] { bossRun, bossActSync })!;
    MethodInfo actFingerprint = actResyncType.GetMethod("IncludeFingerprint", nonPublicStatic)!;
    bool rejectedAllReady = false;
    object invalidActChange = Activator.CreateInstance(actStateType, 1, 0, new List<ulong> { 101, 202, 303 })!;
    try
    {
        applyActChange.Invoke(null, new[] { bossRun, bossActSync, invalidActChange });
    }
    catch (TargetInvocationException error) when (error.InnerException is InvalidDataException)
    {
        rejectedAllReady = true;
    }
    bool actChangeRestored = rejectedAllReady &&
        ((List<bool>)actSyncType.GetField("_readyPlayers", instanceFields)!.GetValue(bossActSync)!)
            .SequenceEqual(new[] { false, true, true }) &&
        Equals(actFingerprint.Invoke(null, new[] { "boss-room", rereadActChange }),
            actFingerprint.Invoke(null, new[] { "boss-room", actChange }));

    Type rewardRestorer = mod.GetType("Sts2RelayOptimizer.RelayRewardRestorer", throwOnError: true)!;
    Type bossRewardsListType = resumeMessageType.GetField("rewards")!.FieldType;
    var bossRewards = (System.Collections.IList)Activator.CreateInstance(bossRewardsListType)!;
    Type bossRewardsType = bossRewardsListType.GetGenericArguments()[0];
    object claimedRewards = Activator.CreateInstance(bossRewardsType)!;
    bossRewardsType.GetField("playerId")!.SetValue(claimedRewards, 303UL);
    bossRewardsType.GetField("nextRewardId")!.SetValue(claimedRewards, 12);
    bossRewards.Add(claimedRewards);
    var restoredBossRewards = (System.Collections.IList)rewardRestorer.GetMethod("EnsureTerminalRewards", nonPublicStatic)!
        .Invoke(null, new object[] { bossRewards, 303UL })!;
    FieldInfo activeRewardSetsField = bossRewardsType.GetField("activeSets")!;
    var bossRewardSets = (System.Collections.IList)activeRewardSetsField.GetValue(restoredBossRewards[0])!;
    object emptyTerminalSet = bossRewardSets[0]!;
    Type terminalSetType = emptyTerminalSet.GetType();
    bool bossProceedRestored = bossRewardSets.Count == 1 &&
        (bool)terminalSetType.GetField("terminal")!.GetValue(emptyTerminalSet)! &&
        (int)terminalSetType.GetField("id")!.GetValue(emptyTerminalSet)! == 11 &&
        ((System.Collections.IList)terminalSetType.GetField("rewards")!.GetValue(emptyTerminalSet)!).Count == 0 &&
        (int)bossRewardsType.GetField("nextRewardId")!.GetValue(restoredBossRewards[0])! == 12 &&
        activeRewardSetsField.GetValue(bossRewards[0]) == null;

    Type mapRestorer = mod.GetType("Sts2RelayOptimizer.RelayStateRestorer", throwOnError: true)!;
    Type mapVoteRestorer = mod.GetType("Sts2RelayOptimizer.RelayMapVoteResync", throwOnError: true)!;
    Type roomSaveType = game.GetType("MegaCrit.Sts2.Core.Saves.Runs.SerializableRoom", throwOnError: true)!;
    object mapRoomSave = Activator.CreateInstance(roomSaveType)!;
    PropertyInfo roomTypeProperty = roomSaveType.GetProperty("RoomType")!;
    object nativeMapType = Enum.Parse(roomTypeProperty.PropertyType, "Map");
    roomTypeProperty.SetValue(mapRoomSave, nativeMapType);
    object mapRoomState = Activator.CreateInstance(roomStateType)!;
    roomStateType.GetField("roomType")!.SetValue(mapRoomState, nativeMapType);
    object runManager = runManagerType.GetProperty("Instance")!.GetValue(null)!;
    PropertyInfo activeRunState = runManagerType.GetProperty("State", instanceFields)!;
    PropertyInfo activeMapSynchronizer = runManagerType.GetProperty("MapSelectionSynchronizer")!;
    object? originalRunState = activeRunState.GetValue(runManager);
    object? originalSynchronizer = activeMapSynchronizer.GetValue(runManager);
    object mapSynchronizer = RuntimeHelpers.GetUninitializedObject(mapSelectionType);
    mapSelectionType.GetField("_runState", instanceFields)!.SetValue(mapSynchronizer, mapRun);
    System.Collections.IList restoredVotes = InitializeList(mapSynchronizer, "_votes");
    bool mapResumeRestored;
    bool mapSkipsTurnWait;
    try
    {
        activeRunState.SetValue(runManager, mapRun);
        activeMapSynchronizer.SetValue(runManager, mapSynchronizer);
        mapRestorer.GetMethod("PrepareRoom")!.Invoke(null, new[] { mapRoomState });
        object restoredRoom = abstractRoomType.GetMethod("FromSerializable")!
            .Invoke(null, new[] { mapRoomSave, mapRun })!;
        mapRooms.Add(restoredRoom);
        mapVoteRestorer.GetMethod("Restore")!.Invoke(null, new[] { completedMapMessage });
        object firstVote = restoredVotes[0]!;
        object firstCoord = firstVote.GetType().GetField("coord")!.GetValue(firstVote)!;
        mapResumeRestored = restoredRoom.GetType().Name == "MapRoom" && restoredVotes.Count == 2 &&
            restoredVotes[1] == null &&
            (int)firstVote.GetType().GetField("mapGenerationCount")!.GetValue(firstVote)! == 3 &&
            Convert.ToInt32(firstCoord.GetType().GetField("col")!.GetValue(firstCoord)) == 2 &&
            Convert.ToInt32(firstCoord.GetType().GetField("row")!.GetValue(firstCoord)) == 1 &&
            (int)mapSelectionType.GetProperty("MapGenerationCount")!.GetValue(mapSynchronizer)! == 3 &&
            Equals(mapSelectionType.GetField("_acceptingVotesFromSource", instanceFields)!.GetValue(mapSynchronizer), voteSource);

        Type fullStateType = game.GetType(
            "MegaCrit.Sts2.Core.Entities.Multiplayer.NetFullCombatState", throwOnError: true)!;
        object fullState = Activator.CreateInstance(fullStateType)!;
        var players = (System.Collections.IList)fullStateType.GetProperty("Players")!.GetValue(fullState)!;
        players.Add(Activator.CreateInstance(players.GetType().GetGenericArguments()[0])!);
        var wait = (Task)mapRestorer.GetMethod("WaitForExpectedTurnPhasesAsync")!.Invoke(null, new[] { fullState })!;
        mapSkipsTurnWait = wait.IsCompletedSuccessfully;
    }
    finally
    {
        mapRestorer.GetMethod("ClearRoom")!.Invoke(null, null);
        activeRunState.SetValue(runManager, originalRunState);
        activeMapSynchronizer.SetValue(runManager, originalSynchronizer);
    }

    var shopPlayersField = roomStateType.GetField("shopPlayers")!;
    Type modelIdCache = game.GetType(
        "MegaCrit.Sts2.Core.Multiplayer.Serialization.ModelIdSerializationCache",
        throwOnError: true)!;
    const BindingFlags cacheFields = BindingFlags.Static | BindingFlags.NonPublic;
    // The probe runs without game startup. Seed the one model ID used here.
    var modelEntries = (System.Collections.IDictionary)modelIdCache
        .GetField("_entryNameToNetIdMap", cacheFields)!.GetValue(null)!;
    modelEntries["STRIKE_IRONCLAD"] = 0;
    modelIdCache.GetProperty("EntryIdBitSize")!.SetValue(null, 1);
    modelIdCache.GetField("_initialized", cacheFields)!.SetValue(null, true);
    Type shopPlayerType = shopPlayersField.FieldType.GetGenericArguments()[0];
    var shopEntriesField = shopPlayerType.GetField("entries")!;
    Type shopEntryType = shopEntriesField.FieldType.GetGenericArguments()[0];
    var shopCardField = shopEntryType.GetField("card")!;
    Type shopCardType = shopCardField.FieldType;
    var cardIdProperty = shopCardType.GetProperty("Id")!;
    var upgradeProperty = shopCardType.GetProperty("CurrentUpgradeLevel")!;
    object shopCardId = Activator.CreateInstance(cardIdProperty.PropertyType, "CARD", "STRIKE_IRONCLAD")!;
    MethodInfo serializeShopInventory = mod.GetType(
        "Sts2RelayOptimizer.RelayStateRestorer", throwOnError: true)!
        .GetMethod("SerializeShopInventory", BindingFlags.Static | BindingFlags.NonPublic)!;

    byte[] CaptureShopCard(int upgradeLevel)
    {
        object card = Activator.CreateInstance(shopCardType)!;
        cardIdProperty.SetValue(card, shopCardId);
        upgradeProperty.SetValue(card, upgradeLevel);
        object entry = Activator.CreateInstance(shopEntryType)!;
        shopEntryType.GetField("hasCard")!.SetValue(entry, true);
        shopCardField.SetValue(entry, card);
        var entries = (System.Collections.IList)Activator.CreateInstance(shopEntriesField.FieldType)!;
        entries.Add(entry);
        object inventory = Activator.CreateInstance(shopPlayerType)!;
        shopEntriesField.SetValue(inventory, entries);
        var inventories = (System.Collections.IList)Activator.CreateInstance(shopPlayersField.FieldType)!;
        inventories.Add(inventory);
        shopPlayersField.SetValue(roomState, inventories);
        return (byte[])serializeShopInventory.Invoke(null, new[] { roomState })!;
    }

    byte[] unupgradedShopCard = CaptureShopCard(0);
    bool shopCardReadback =
        unupgradedShopCard.SequenceEqual(CaptureShopCard(0)) &&
        !unupgradedShopCard.SequenceEqual(CaptureShopCard(1));

    Type blitzRecovery = mod.GetType("Sts2RelayOptimizer.RelayBlitzShopResync", throwOnError: true)!;
    FieldInfo blitzTypeField = shopEntryType.GetField("blitzType")!;
    const int blitzCategory = 5;
    object BlitzEntry(string type, int slot, bool stocked = true, bool used = false, int amount = 0, object? model = null)
    {
        object entry = Activator.CreateInstance(shopEntryType)!;
        shopEntryType.GetField("category")!.SetValue(entry, blitzCategory);
        shopEntryType.GetField("index")!.SetValue(entry, slot);
        shopEntryType.GetField("stocked")!.SetValue(entry, stocked);
        shopEntryType.GetField("used")!.SetValue(entry, used);
        shopEntryType.GetField("blitzAmount")!.SetValue(entry, amount);
        blitzTypeField.SetValue(entry, Enum.Parse(blitzTypeField.FieldType, type));
        if (model != null)
        {
            shopEntryType.GetField("hasModel")!.SetValue(entry, true);
            shopEntryType.GetField("modelId")!.SetValue(entry, model);
        }
        return entry;
    }
    object enchantmentId = Activator.CreateInstance(cardIdProperty.PropertyType, "ENCHANTMENT", "GLAM")!;
    object savedEnchant = BlitzEntry("CardEnchant", 2, stocked: false, used: true, amount: 3, model: enchantmentId);
    packetWriterType.GetMethod("Reset")!.Invoke(writer, null);
    shopEntryType.GetMethod("Serialize")!.Invoke(savedEnchant, new[] { writer });
    byte[] blitzPacketBuffer = (byte[])packetWriterType.GetProperty("Buffer")!.GetValue(writer)!;
    int blitzPacketLength = (int)packetWriterType.GetProperty("BytePosition")!.GetValue(writer)!;
    packetReaderType.GetMethod("Reset")!.Invoke(reader, new object[] { blitzPacketBuffer[..blitzPacketLength] });
    object decodedEnchant = Activator.CreateInstance(shopEntryType)!;
    shopEntryType.GetMethod("Deserialize")!.Invoke(decodedEnchant, new[] { reader });
    bool blitzShopPacket = blitzTypeField.GetValue(decodedEnchant)?.ToString() == "CardEnchant" &&
        (int)shopEntryType.GetField("index")!.GetValue(decodedEnchant)! == 2 &&
        (bool)shopEntryType.GetField("used")!.GetValue(decodedEnchant)! &&
        !(bool)shopEntryType.GetField("stocked")!.GetValue(decodedEnchant)! &&
        (int)shopEntryType.GetField("blitzAmount")!.GetValue(decodedEnchant)! == 3 &&
        Equals(shopEntryType.GetField("modelId")!.GetValue(decodedEnchant), enchantmentId);

    object shopPlayer = RuntimeHelpers.GetUninitializedObject(bossPlayerType);
    var blitzEntries = (System.Collections.IList)Activator.CreateInstance(shopEntriesField.FieldType)!;
    blitzEntries.Add(BlitzEntry("CardTransform", 0, stocked: false, used: true));
    blitzEntries.Add(BlitzEntry("CardUpgrade", 1));
    blitzEntries.Add(BlitzEntry("Potions", 2));
    blitzEntries.Add(BlitzEntry("CardRemoval", 3, stocked: false, used: true));
    blitzEntries.Add(BlitzEntry("Relic", 4));
    blitzEntries.Add(BlitzEntry("TwoMoreChoices", 5));
    object blitzPlayerState = Activator.CreateInstance(shopPlayerType)!;
    shopPlayerType.GetField("isBlitz")!.SetValue(blitzPlayerState, true);
    shopPlayerType.GetField("blitzChoicesRemaining")!.SetValue(blitzPlayerState, 1);
    shopEntriesField.SetValue(blitzPlayerState, blitzEntries);
    object restoredBlitz = blitzRecovery.GetMethod("BuildInventory", nonPublicStatic)!
        .Invoke(null, new[] { shopPlayer, blitzPlayerState })!;
    PropertyInfo balance = restoredBlitz.GetType().GetProperty("BlitzChoicesRemaining")!;
    var restoredEntries = ((System.Collections.IEnumerable)restoredBlitz.GetType().GetProperty("BlitzEntries")!
        .GetValue(restoredBlitz)!).Cast<object>().ToArray();
    string? EntryStatus(object entry) => entry.GetType().GetProperty("Status")!.GetValue(entry)?.ToString();
    bool blitzInventoryRestored = (int)balance.GetValue(restoredBlitz)! == 1 &&
        restoredEntries.Select(EntryStatus).SequenceEqual(new[] { "Used", "Available", "Available", "Used", "Available", "Available" }) &&
        restoredEntries.Select(entry => (uint)entry.GetType().GetProperty("Id")!.GetValue(entry)!)
            .SequenceEqual(new uint[] { 0, 1, 2, 3, 4, 5 });

    MethodInfo captureBlitz = blitzRecovery.GetMethod("CaptureEntries", nonPublicStatic)!;
    Type purchaseTracker = blitzRecovery.GetNestedType("TrackPurchasesPatch", BindingFlags.NonPublic)!;
    object?[] beginPurchase = [restoredEntries[1], restoredBlitz, null];
    purchaseTracker.GetMethod("Prefix", nonPublicStatic)!.Invoke(null, beginPurchase);
    TaskCompletionSource<bool> pendingPurchase = new();
    object?[] watchPurchase = [pendingPurchase.Task, beginPurchase[2]];
    purchaseTracker.GetMethod("Postfix", nonPublicStatic)!.Invoke(null, watchPurchase);
    bool blockedPendingPurchase = false;
    try
    {
        captureBlitz.Invoke(null, new[] { restoredBlitz });
    }
    catch (TargetInvocationException error) when (error.InnerException is InvalidDataException)
    {
        blockedPendingPurchase = true;
    }
    pendingPurchase.SetResult(false);
    ((Task<bool>)watchPurchase[0]!).GetAwaiter().GetResult();
    var recaptured = (System.Collections.IList)captureBlitz.Invoke(null, new[] { restoredBlitz })!;
    bool blitzPurchaseGate = blockedPendingPurchase && recaptured.Count == 6 &&
        patchedMethods.Any(method => method.DeclaringType?.Name == "MerchantEntry" &&
                                     method.Name == "OnTryPurchaseUnsynchronized");
    object lastClaim = restoredEntries[1];
    lastClaim.GetType().GetMethod("SetUsed")!.Invoke(lastClaim, null);
    lastClaim.GetType().GetMethod("InvokePurchaseCompleted")!.Invoke(lastClaim, new[] { lastClaim });
    blitzInventoryRestored &= (int)balance.GetValue(restoredBlitz)! == 0 &&
        restoredEntries.Select(EntryStatus).SequenceEqual(new[] { "Used", "Used", "Disabled", "Used", "Disabled", "Disabled" });

    MethodInfo restoreBlitzEntry = blitzRecovery.GetMethod("RestoreEntry", nonPublicStatic)!;
    object enchantModel = RuntimeHelpers.GetUninitializedObject(game.GetType("MegaCrit.Sts2.Core.Models.Enchantments.Glam", throwOnError: true)!);
    object restoredEnchant = restoreBlitzEntry.Invoke(null, new[] { shopPlayer, decodedEnchant, enchantModel })!;
    object restoredEnchantData = restoredEnchant.GetType().GetField("_enchantment", instanceFields)!.GetValue(restoredEnchant)!;
    object prismaticModel = RuntimeHelpers.GetUninitializedObject(game.GetType("MegaCrit.Sts2.Core.Models.Characters.Ironclad", throwOnError: true)!);
    object restoredPrismatic = restoreBlitzEntry.Invoke(null,
        new[] { shopPlayer, BlitzEntry("PrismaticCardReward", 4), prismaticModel })!;
    bool blitzSpecialEntries = EntryStatus(restoredEnchant) == "Used" &&
        ReferenceEquals(restoredEnchantData.GetType().GetField("Item1")!.GetValue(restoredEnchantData), enchantModel) &&
        (int)restoredEnchantData.GetType().GetField("Item2")!.GetValue(restoredEnchantData)! == 3 &&
        ReferenceEquals(restoredPrismatic.GetType().GetField("_character", instanceFields)!.GetValue(restoredPrismatic), prismaticModel);

    var shopRosterField = roomStateType.GetField("shopPlayers")!;
    var shopRoster = (System.Collections.IList)Activator.CreateInstance(shopRosterField.FieldType)!;
    object settledSlots = captureBlitz.Invoke(null, new[] { restoredBlitz })!;
    foreach ((ulong id, int remaining, object entries) in new[]
        { (101UL, 1, (object)blitzEntries), (303UL, 0, settledSlots), (202UL, 2, (object)blitzEntries) })
    {
        object state = Activator.CreateInstance(shopPlayerType)!;
        shopPlayerType.GetField("playerId")!.SetValue(state, id);
        shopPlayerType.GetField("isBlitz")!.SetValue(state, true);
        shopPlayerType.GetField("blitzChoicesRemaining")!.SetValue(state, remaining);
        shopEntriesField.SetValue(state, entries);
        shopRoster.Add(state);
    }
    object rosterRoom = Activator.CreateInstance(roomStateType)!;
    roomStateType.GetField("roomType")!.SetValue(rosterRoom, Enum.Parse(roomTypeProperty.PropertyType, "Shop"));
    shopRosterField.SetValue(rosterRoom, shopRoster);
    PropertyInfo bossRunMode = mapRunType.GetProperty("GameMode")!;
    object? originalBossRunMode = bossRunMode.GetValue(bossRun);
    bool blitzShopPlayerOrder;
    try
    {
        bossRunMode.SetValue(bossRun, Enum.Parse(bossRunMode.PropertyType, "Blitz"));
        activeRunState.SetValue(runManager, bossRun);
        mapRestorer.GetMethod("PrepareRoom")!.Invoke(null, new[] { rosterRoom });
        var orderedInventories = (System.Collections.IList)mapRestorer.GetMethod("BuildRestoredShopInventories", nonPublicStatic)!
            .Invoke(null, null)!;
        blitzShopPlayerOrder = orderedInventories.Cast<object>()
            .Select(inventory => (
                (ulong)bossPlayerType.GetProperty("NetId")!.GetValue(inventory.GetType().GetProperty("Player")!.GetValue(inventory))!,
                (int)balance.GetValue(inventory)!))
            .SequenceEqual(new[] { (202UL, 2), (303UL, 0), (101UL, 1) });
    }
    finally
    {
        mapRestorer.GetMethod("ClearRoom")!.Invoke(null, null);
        activeRunState.SetValue(runManager, originalRunState);
        bossRunMode.SetValue(bossRun, originalBossRunMode);
    }

    modelIdCache.GetMethod("ResetForTest", BindingFlags.Static | BindingFlags.Public |
        BindingFlags.NonPublic)!.Invoke(null, null);

    Type webSocketHostType = mod.GetType(
        "Sts2RelayOptimizer.WebSocketNetHost",
        throwOnError: true)!;
    Type relayDataSocketType = mod.GetType(
        "Sts2RelayOptimizer.RelayDataSocket",
        throwOnError: true)!;
    const BindingFlags FrameMethods = BindingFlags.Static | BindingFlags.NonPublic;
    MethodInfo encodeClientFrame = relayDataSocketType.GetMethod("EncodeClientFrame", FrameMethods)!;
    MethodInfo encodeTargetFrame = relayDataSocketType.GetMethod("EncodeTargetFrame", FrameMethods)!;
    MethodInfo parseDataFrame = relayDataSocketType.GetMethod("ParseFrame", FrameMethods)!;
    MethodInfo parseDataEvent = relayDataSocketType.GetMethod("ParseEvent", FrameMethods)!;
    object reliable = Enum.Parse(encodeClientFrame.GetParameters()[2].ParameterType, "Reliable");
    byte[] framePayload = { 0xCA, 0xFE };
    byte[] encodedClient = (byte[])encodeClientFrame.Invoke(
        null, new object[] { framePayload, framePayload.Length, reliable, 7 })!;
    byte[] encodedTarget = (byte[])encodeTargetFrame.Invoke(
        null, new object[] { 0x0102030405060708UL, framePayload, framePayload.Length, reliable, 7 })!;
    object? decodedFrame = parseDataFrame.Invoke(null, new object[] { encodedTarget });
    bool dataFrameContract =
        encodedClient.SequenceEqual(Convert.FromHexString("0200000007CAFE")) &&
        encodedTarget.SequenceEqual(Convert.FromHexString("01020304050607080200000007CAFE")) &&
        decodedFrame != null &&
        ((byte[])decodedFrame.GetType().GetProperty("Payload")!.GetValue(decodedFrame)!)
            .SequenceEqual(framePayload) &&
        parseDataFrame.Invoke(null, new object[] { encodedTarget[..12] }) == null;
    bool inboundQueueBudget = ProbeInboundQueue(mod, decodedFrame!, reliable);
    const string testConnectionId = "7af13476-45e5-41e1-b6eb-c93586a83e95";
    object connectedEvent = parseDataEvent.Invoke(null, new object[]
    {
        System.Text.Encoding.UTF8.GetBytes(
            $$"""{"event":"peer_connected","netId":"4242","connectionId":"{{testConnectionId}}"}""")
    })!;
    object legacyConnectedEvent = parseDataEvent.Invoke(null, new object[]
    {
        """{"event":"peer_connected","netId":"4242"}"""u8.ToArray()
    })!;
    PropertyInfo eventConnectionId = connectedEvent.GetType().GetProperty("ConnectionId")!;
    bool peerConnectionIdSupported =
        (string?)eventConnectionId.GetValue(connectedEvent) == testConnectionId &&
        string.IsNullOrEmpty((string?)eventConnectionId.GetValue(legacyConnectedEvent));
    Type recoveryCoordinator = mod.GetType("Sts2RelayOptimizer.RelayRejoinCoordinator", true)!;
    MethodInfo registerRecovery = recoveryCoordinator.GetMethod("TryRegisterHostRecoveryRequest")!;
    MethodInfo resetPeerRecovery = recoveryCoordinator.GetMethod("ResetHostPeerRecovery")!;
    object[] peer = { 4242UL };
    bool recoveryRequestDeduplicated =
        (bool)registerRecovery.Invoke(null, peer)! && !(bool)registerRecovery.Invoke(null, peer)!;
    resetPeerRecovery.Invoke(null, peer);
    Type supportType = mod.GetType("Sts2RelayOptimizer.RelayRecoverySupport", true)!;
    Type supportEvaluator = mod.GetType("Sts2RelayOptimizer.RelayRecoverySupportEvaluator", true)!;
    MethodInfo canWaitForBoundary = supportEvaluator.GetMethod("CanWaitForStableBoundary", nonPublicStatic)!;
    bool BoundaryWait(string code) => Equals(canWaitForBoundary.Invoke(null,
        [Activator.CreateInstance(supportType, false, "probe", code, Enum.ToObject(mapModeField.FieldType, 0))]), true);
    bool deferredRecovery = BoundaryWait("recovery.loading") && BoundaryWait("recovery.actions_pending") &&
        BoundaryWait("recovery.turn_resolving") && !BoundaryWait("recovery.unsupported_room") &&
        !BoundaryWait("recovery.event_advanced");
    recoveryRequestDeduplicated &= (bool)registerRecovery.Invoke(null, peer)!;
    resetPeerRecovery.Invoke(null, peer);
    object relayDataSocket = Activator.CreateInstance(
        relayDataSocketType,
        BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public,
        binder: null,
        args: new object[] { "127.0.0.1", 1, "/ws/data", "probe-token" },
        culture: null)!;
    object webSocketHost = RuntimeHelpers.GetUninitializedObject(webSocketHostType);
    webSocketHostType.GetField(
        "_data",
        BindingFlags.Instance | BindingFlags.NonPublic)!
        .SetValue(webSocketHost, relayDataSocket);
    List<bool> lobbyClosedSignals = new();
    Action<bool> onLobbyClosed = lobbyClosedSignals.Add;
    webSocketHostType.GetField(
        "_setHostClosed",
        BindingFlags.Instance | BindingFlags.NonPublic)?
        .SetValue(webSocketHost, onLobbyClosed);
    MethodInfo setHostIsClosed = webSocketHostType.GetMethod(
        "SetHostIsClosed",
        BindingFlags.Instance | BindingFlags.Public)!;
    setHostIsClosed.Invoke(webSocketHost, new object[] { true });
    setHostIsClosed.Invoke(webSocketHost, new object[] { false });
    int dataCloseRequested = (int)relayDataSocketType.GetField(
        "_closed",
        BindingFlags.Instance | BindingFlags.NonPublic)!
        .GetValue(relayDataSocket)!;
    bool hostClosePreservesData =
        dataCloseRequested == 0 &&
        lobbyClosedSignals.SequenceEqual(new[] { true, false });

    Type netHostBaseType = game.GetType(
        "MegaCrit.Sts2.Core.Multiplayer.Transport.NetHost",
        throwOnError: true)!;
    Type netClientBaseType = game.GetType(
        "MegaCrit.Sts2.Core.Multiplayer.Transport.NetClient",
        throwOnError: true)!;
    Type[] gameTypes = game.GetTypes();
    Type netHostHandlerType = gameTypes.Single(type =>
        type.Name == "INetHostHandler");
    Type netClientHandlerType = gameTypes.Single(type =>
        type.Name == "INetClientHandler");
    Type netErrorType = game.GetType(
        "MegaCrit.Sts2.Core.Entities.Multiplayer.NetError",
        throwOnError: true)!;

    ProbeDispatchProxy.Calls.Clear();
    object hostHandler = DispatchProxy.Create(
        netHostHandlerType,
        typeof(ProbeDispatchProxy));
    netHostBaseType.GetField(
        "_handler",
        BindingFlags.Instance | BindingFlags.NonPublic)!
        .SetValue(webSocketHost, hostHandler);
    webSocketHostType.GetField(
        "_connected",
        BindingFlags.Instance | BindingFlags.NonPublic)!
        .SetValue(webSocketHost, true);
    webSocketHostType.GetField(
        "_roomId",
        BindingFlags.Instance | BindingFlags.NonPublic)!
        .SetValue(webSocketHost, "probe-host-room");
    webSocketHostType.GetMethod(
        "StopHost",
        BindingFlags.Instance | BindingFlags.Public)!
        .Invoke(
            webSocketHost,
            new object[]
            {
                Enum.Parse(netErrorType, "Quit"),
                true
            });
    bool hostStopNotifiesLocally =
        ProbeDispatchProxy.Calls.Contains("OnDisconnected") &&
        (int)relayDataSocketType.GetField(
            "_closed",
            BindingFlags.Instance | BindingFlags.NonPublic)!
            .GetValue(relayDataSocket)! == 1 &&
        webSocketHostType.GetMethod(
            "GetRawLobbyIdentifier",
            BindingFlags.Instance | BindingFlags.Public)!
            .Invoke(webSocketHost, null) == null;

    ProbeDispatchProxy.Calls.Clear();
    Type webSocketClientType = mod.GetType(
        "Sts2RelayOptimizer.WebSocketNetClient",
        throwOnError: true)!;
    Type transportRuntimeType = mod.GetType(
        "Sts2RelayOptimizer.RelayClientRuntime",
        throwOnError: true)!;
    object relayClientRuntime = RuntimeHelpers.GetUninitializedObject(
        transportRuntimeType);
    transportRuntimeType.GetField(
        "_roomId",
        BindingFlags.Instance | BindingFlags.NonPublic)!
        .SetValue(relayClientRuntime, "probe-client-room");
    object relayClientDataSocket = Activator.CreateInstance(
        relayDataSocketType,
        BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public,
        binder: null,
        args: new object[] { "127.0.0.1", 1, "/ws/data", "probe-client-token" },
        culture: null)!;
    transportRuntimeType.GetField(
        "_data",
        BindingFlags.Instance | BindingFlags.NonPublic)!
        .SetValue(relayClientRuntime, relayClientDataSocket);
    object webSocketClient = RuntimeHelpers.GetUninitializedObject(
        webSocketClientType);
    netClientBaseType.GetField(
        "_handler",
        BindingFlags.Instance | BindingFlags.NonPublic)!
        .SetValue(
            webSocketClient,
            DispatchProxy.Create(
                netClientHandlerType,
                typeof(ProbeDispatchProxy)));
    webSocketClientType.GetField(
        "_runtime",
        BindingFlags.Instance | BindingFlags.NonPublic)!
        .SetValue(webSocketClient, relayClientRuntime);
    webSocketClientType.GetField(
        "_netId",
        BindingFlags.Instance | BindingFlags.NonPublic)!
        .SetValue(webSocketClient, 42ul);
    webSocketClientType.GetField(
        "_connected",
        BindingFlags.Instance | BindingFlags.NonPublic)!
        .SetValue(webSocketClient, true);
    webSocketClientType.GetMethod(
        "DisconnectFromHost",
        BindingFlags.Instance | BindingFlags.Public)!
        .Invoke(
            webSocketClient,
            new object[]
            {
                Enum.Parse(netErrorType, "Timeout"),
                true
            });
    bool clientDisconnectNotifiesLocally =
        ProbeDispatchProxy.Calls.Contains(
            "OnDisconnectedFromHost") &&
        (int)relayDataSocketType.GetField(
            "_closed",
            BindingFlags.Instance | BindingFlags.NonPublic)!
            .GetValue(relayClientDataSocket)! == 1 &&
        webSocketClientType.GetMethod(
            "GetRawLobbyIdentifier",
            BindingFlags.Instance | BindingFlags.Public)!
            .Invoke(webSocketClient, null) == null;

    Type expandedStateType = game.GetType(
        "MegaCrit.Sts2.Core.Nodes.Multiplayer.NMultiplayerPlayerExpandedState", throwOnError: true)!;
    MethodInfo expandedReady = expandedStateType.GetMethod("_Ready")!;
    Type patchProcessor = harmonyAssembly.GetType("HarmonyLib.PatchProcessor", throwOnError: true)!;
    MethodInfo readInstructions = patchProcessor.GetMethods().Single(method =>
        method.Name == "GetCurrentInstructions" && method.GetParameters() is [_, { ParameterType: var count }, _] &&
        count == typeof(int));
    var titleInstructions = (System.Collections.IEnumerable)readInstructions.Invoke(
        null, new object?[] { expandedReady, int.MaxValue, null })!;
    FieldInfo operand = harmonyAssembly.GetType("HarmonyLib.CodeInstruction", throwOnError: true)!
        .GetField("operand")!;
    Type settledTreasure = mod.GetType("Sts2RelayOptimizer.RelaySettledTreasureResync", throwOnError: true)!;
    object readyChest = Activator.CreateInstance(roomStateType)!;
    object unrevealedChest = Activator.CreateInstance(roomStateType)!;
    object treasuryType = Enum.Parse(roomTypeProperty.PropertyType, "Treasure");
    roomStateType.GetField("roomType")!.SetValue(readyChest, treasuryType);
    roomStateType.GetField("roomType")!.SetValue(unrevealedChest, treasuryType);
    foreach (string listName in new[] { "treasureRelics", "treasureVotes" })
    {
        FieldInfo field = roomStateType.GetField(listName)!;
        field.SetValue(readyChest, Activator.CreateInstance(field.FieldType));
        field.SetValue(unrevealedChest, Activator.CreateInstance(field.FieldType));
    }
    int proceedStateValue = (int)settledTreasure.GetField("ProceedStateValue", nonPublicStatic)!.GetValue(null)!;
    roomStateType.GetField("treasureProceedState")!.SetValue(readyChest, proceedStateValue);
    packetWriterType.GetMethod("Reset")!.Invoke(writer, null);
    roomStateType.GetMethod("Serialize")!.Invoke(readyChest, new[] { writer });
    byte[] treasureBuffer = (byte[])packetWriterType.GetProperty("Buffer")!.GetValue(writer)!;
    int treasureSize = (int)packetWriterType.GetProperty("BytePosition")!.GetValue(writer)!;
    packetReaderType.GetMethod("Reset")!.Invoke(reader, new object[] { treasureBuffer[..treasureSize] });
    object restoredChest = Activator.CreateInstance(roomStateType)!;
    roomStateType.GetMethod("Deserialize")!.Invoke(restoredChest, new[] { reader });
    MethodInfo isSettledSnapshot = settledTreasure.GetMethod("IsSettledSnapshot", nonPublicStatic)!;
    MethodInfo roomFingerprint = mapRestorer.GetMethod("RoomStateFingerprint")!;
    bool settledTreasurePacket =
        (bool)isSettledSnapshot.Invoke(null, new[] { restoredChest })! &&
        !(bool)isSettledSnapshot.Invoke(null, new[] { unrevealedChest })! &&
        Equals(roomFingerprint.Invoke(null, new[] { readyChest }), roomFingerprint.Invoke(null, new[] { restoredChest })) &&
        !Equals(roomFingerprint.Invoke(null, new[] { unrevealedChest }), roomFingerprint.Invoke(null, new[] { restoredChest }));

    Type treasureRoomType = game.GetType("MegaCrit.Sts2.Core.Rooms.TreasureRoom", throwOnError: true)!;
    object treasury = Activator.CreateInstance(treasureRoomType, 0)!;
    object restoredTreasury = Activator.CreateInstance(treasureRoomType, 0)!;
    MethodInfo hasSettledRewards = settledTreasure.GetMethod("HasSettledRewards", nonPublicStatic)!;
    MethodInfo trackTreasureReward = settledTreasure.GetMethod("Track", nonPublicStatic)!;
    MethodInfo awaitTreasureReward = settledTreasure.GetMethod("TrackCompletionAsync", nonPublicStatic)!.MakeGenericMethod(typeof(int));
    ulong[] treasurePlayers = [101, 202];
    bool AllRewardsSettled(object room) =>
        (bool)hasSettledRewards.Invoke(null, new object[] { room, treasurePlayers })!;
    Task<int> WatchTreasureReward(ulong? player, Task<int> pending)
    {
        object work = trackTreasureReward.Invoke(null, new object?[] { treasury, player })!;
        return (Task<int>)awaitTreasureReward.Invoke(null, new[] { pending, work })!;
    }
    WatchTreasureReward(101, Task.FromResult(47)).GetAwaiter().GetResult();
    bool onePlayerStillMissing = !AllRewardsSettled(treasury);
    TaskCompletionSource<int> finalRelicAward = new();
    var pendingAward = WatchTreasureReward(null, finalRelicAward.Task);
    WatchTreasureReward(202, Task.FromResult(48)).GetAwaiter().GetResult();
    bool relicStillPending = !AllRewardsSettled(treasury);
    finalRelicAward.SetResult(0);
    pendingAward.GetAwaiter().GetResult();
    settledTreasure.GetMethod("MarkRestored", nonPublicStatic)!.Invoke(null, new[] { restoredTreasury });
    object goldReplayPlayer = RuntimeHelpers.GetUninitializedObject(bossPlayerType);
    object goldReplayRun = RuntimeHelpers.GetUninitializedObject(mapRunType);
    InitializeList(goldReplayRun, "_currentRooms").Add(restoredTreasury);
    bossPlayerType.GetField("_runState", instanceFields)!.SetValue(goldReplayPlayer, goldReplayRun);
    Type trackGold = settledTreasure.GetNestedType("TrackGoldPatch", BindingFlags.NonPublic)!;
    object?[] lateGoldArgs = [goldReplayPlayer, null, null];
    bool lateGoldSkipped = !(bool)trackGold.GetMethod("Prefix", nonPublicStatic)!.Invoke(null, lateGoldArgs)! &&
        ((Task<int>)lateGoldArgs[1]!).GetAwaiter().GetResult() == 0;
    bool settledTreasureRewards = onePlayerStillMissing && relicStillPending && AllRewardsSettled(treasury) &&
        AllRewardsSettled(restoredTreasury) && lateGoldSkipped &&
        (bool)settledTreasure.GetMethod("IsRestored", nonPublicStatic)!.Invoke(null, new[] { restoredTreasury })!;

    MethodInfo restoredTreasuryEntry = settledTreasure.GetMethod("RestoreRoomAsync", nonPublicStatic)!;
    MethodInfo restoredTreasuryStep = restoredTreasuryEntry.GetCustomAttribute<AsyncStateMachineAttribute>()!
        .StateMachineType.GetMethod("MoveNext", instanceFields)!;
    var restoredTreasuryInstructions = (System.Collections.IEnumerable)readInstructions.Invoke(
        null, new object?[] { restoredTreasuryStep, int.MaxValue, null })!;
    string[] treasuryEntryCalls = restoredTreasuryInstructions.Cast<object>()
        .Select(instruction => operand.GetValue(instruction)).OfType<MethodInfo>().Select(method => method.Name).ToArray();
    bool settledTreasureEntry = treasuryEntryCalls.Contains("MarkRestored") &&
        treasuryEntryCalls.Contains("LoadRoomTreasureAssets") &&
        !treasuryEntryCalls.Any(name => name is "OpenChest" or "BeginRelicPicking" or "DoNormalRewards" or "DoExtraRewardsIfNeeded" or "Obtain") &&
        patchedMethods.Any(method => method.DeclaringType == treasureRoomType && method.Name == "EnterInternal") &&
        patchedMethods.Any(method => method.DeclaringType?.Name == "OneOffSynchronizer" && method.Name == "DoTreasureRoomRewards") &&
        patchedMethods.Any(method => method.DeclaringType?.Name == "RelicCmd" && method.Name == "Obtain");

    var nextThrow = mod.GetType("Sts2RelayOptimizer.RelayTreasureFight", true)!.GetMethod("NextTurn", nonPublicStatic)!;
    byte[] NextThrow(int?[] picks, byte[] active, byte[] moves) =>
        (byte[])nextThrow.Invoke(null, [picks, active, moves])!;
    int?[] fightPicks = [0, 1, 0, 1, 2, null, 0, 1];
    var firstThrow = NextThrow(fightPicks, [], []);
    // Three different hands tie on slot 0. On slot 1 two papers eliminate a rock.
    var secondThrow = NextThrow(fightPicks, firstThrow, [0, 1, 1, 0, 255, 255, 2, 1]);
    var thirdThrow = NextThrow(fightPicks, secondThrow, [2, 0, 1, 255, 255, 255, 1, 2]);
    bool treasureFight = patchedMethods.Any(m => m.DeclaringType?.Name == "PickRelicAction" && m.Name == "ExecuteAction") &&
        patchedMethods.Any(m => m.DeclaringType?.Name == "RelicPickingResult" && m.Name == "GenerateRelicFight") &&
        patchedMethods.Any(m => m.DeclaringType == treasureSynchronizerType && m.Name == "PickRelicLocally") &&
        firstThrow.AsSpan().SequenceEqual(new byte[] { 1, 1, 1, 1, 0, 0, 1, 1 }) &&
        secondThrow.AsSpan().SequenceEqual(new byte[] { 2, 1, 2, 0, 0, 0, 2, 1 }) &&
        thirdThrow.All(s => s == 0) &&
        NextThrow([0, 1, null, null], [], []).All(s => s == 0);

    MethodInfo? titleName = titleInstructions.Cast<object>().Select(instruction => operand.GetValue(instruction))
        .OfType<MethodInfo>().SingleOrDefault(method => method.DeclaringType?.FullName ==
            "Sts2RelayOptimizer.RelaySettlementOrder+ExpandedPlayerNamePatch");

    Type eventCombatRecovery = mod.GetType("Sts2RelayOptimizer.RelayEventCombatResync", throwOnError: true)!;
    Type parentStateType = eventCombatRecovery.GetNestedType("ParentState", BindingFlags.NonPublic)!;
    Type eventPlayerStateType = eventCombatRecovery.GetNestedType("PlayerState", BindingFlags.NonPublic)!;
    Type serializableRngType = game.GetType("MegaCrit.Sts2.Core.Saves.SerializableRng", throwOnError: true)!;
    object eventRng = Activator.CreateInstance(serializableRngType)!;
    serializableRngType.GetField("counter")!.SetValue(eventRng, 4);
    serializableRngType.GetField("state0")!.SetValue(eventRng, 42UL);
    var eventPlayers = (System.Collections.IList)Activator.CreateInstance(typeof(List<>).MakeGenericType(eventPlayerStateType))!;
    ulong[] eventPlayerIds = [202, 303, 101];
    foreach (ulong id in eventPlayerIds)
    {
        eventPlayers.Add(Activator.CreateInstance(eventPlayerStateType, id, (uint?)1, eventRng,
            new SortedDictionary<string, decimal> { ["Setting1Hp"] = 30m }));
    }
    const string probeEventId = "BATTLEWORN_DUMMY";
    const string probeEncounterId = "BATTLEWORN_DUMMY_EVENT_V3";
    object parentState = Activator.CreateInstance(parentStateType, probeEventId, probeEncounterId, true, 2u, eventRng, eventPlayers)!;
    string parentData = (string)eventCombatRecovery.GetMethod("Encode", nonPublicStatic)!.Invoke(null, new[] { parentState })!;
    object nestedRoom = Activator.CreateInstance(roomSaveType)!;
    PropertyInfo parentEventIdProperty = roomSaveType.GetProperty("ParentEventId")!;
    object parentEventId = Activator.CreateInstance(parentEventIdProperty.PropertyType, "EVENT", probeEventId)!;
    object parentEncounterId = Activator.CreateInstance(parentEventIdProperty.PropertyType, "ENCOUNTER", probeEncounterId)!;
    parentEventIdProperty.SetValue(nestedRoom, parentEventId);
    roomSaveType.GetProperty("EncounterId")!.SetValue(nestedRoom, parentEncounterId);
    roomTypeProperty.SetValue(nestedRoom, Enum.Parse(roomTypeProperty.PropertyType, "Monster"));
    string parentDataKey = (string)eventCombatRecovery.GetField("ParentStateKey", nonPublicStatic)!.GetRawConstantValue()!;
    var encounterData = (Dictionary<string, string>)roomSaveType.GetProperty("EncounterState")!.GetValue(nestedRoom)!;
    encounterData["RanOutOfTime"] = "False";
    encounterData[parentDataKey] = parentData;
    MethodInfo parseParent = eventCombatRecovery.GetMethod("ReadParentState", nonPublicStatic)!;
    bool rejectedWrongRoster = false;
    try
    {
        parseParent.Invoke(null, new object[] { nestedRoom, new ulong[] { 303, 202, 101 } });
    }
    catch (TargetInvocationException error) when (error.InnerException is InvalidDataException)
    {
        rejectedWrongRoster = true;
    }
    object decodedParent = parseParent.Invoke(null, new object[] { nestedRoom, eventPlayerIds })!;
    bool eventCombatPayload = rejectedWrongRoster &&
        (string)eventCombatRecovery.GetMethod("Encode", nonPublicStatic)!.Invoke(null, new[] { decodedParent })! == parentData &&
        !encounterData.ContainsKey(parentDataKey) && encounterData["RanOutOfTime"] == "False";

    Type combatRoomModelType = game.GetType("MegaCrit.Sts2.Core.Rooms.CombatRoom", throwOnError: true)!;
    object eventBattle = RuntimeHelpers.GetUninitializedObject(combatRoomModelType);
    object eventBattleState = RuntimeHelpers.GetUninitializedObject(combatStateType);
    combatRoomModelType.GetField("<CombatState>k__BackingField", instanceFields)!.SetValue(eventBattle, eventBattleState);
    combatRoomModelType.GetField("<ParentEventId>k__BackingField", instanceFields)!.SetValue(eventBattle, parentEventId);
    combatStateType.GetField("<RunState>k__BackingField", instanceFields)!.SetValue(eventBattleState, bossRun);
    InitializeList(bossRun, "_mapPointHistory");
    encounterData[parentDataKey] = parentData;
    MethodInfo shouldRebuildParent = eventCombatRecovery.GetMethod("ShouldRebuildParentRoom", nonPublicStatic)!;
    bool beforeRestore = (bool)shouldRebuildParent.Invoke(null, new[] { eventBattle })!;
    bool duringRestore;
    using ((IDisposable)eventCombatRecovery.GetMethod("Prepare", nonPublicStatic)!
               .Invoke(null, new[] { bossRun, nestedRoom })!)
    {
        duringRestore = (bool)shouldRebuildParent.Invoke(null, new[] { eventBattle })!;
    }
    bool afterRestore = (bool)shouldRebuildParent.Invoke(null, new[] { eventBattle })!;
    MethodInfo enterMapStep = runManagerType.GetMethod("EnterMapPointInternal")!
        .GetCustomAttribute<AsyncStateMachineAttribute>()!.StateMachineType
        .GetMethod("MoveNext", instanceFields)!;
    var enterMapInstructions = (System.Collections.IEnumerable)readInstructions.Invoke(
        null, new object?[] { enterMapStep, int.MaxValue, null })!;
    bool eventCombatStack = !beforeRestore && duringRestore && !afterRestore &&
        enterMapInstructions.Cast<object>().Count(instruction =>
            Equals(operand.GetValue(instruction), shouldRebuildParent)) == 1 &&
        patchedMethods.Any(method => method.DeclaringType?.Name == "EventRoom" && method.Name == "EnterInternal") &&
        patchedMethods.Any(method => method.DeclaringType?.Name == "EventModel" && method.Name == "BeginEvent");
    if (!eventCombatStack)
    {
        var roomCalls = enterMapInstructions.Cast<object>().Select(instruction => operand.GetValue(instruction))
            .OfType<MethodInfo>().Where(method => method.Name is "get_IsPreFinished" or "ShouldRebuildParentRoom");
        Console.Error.WriteLine($"Event combat restore scope {beforeRestore}/{duringRestore}/{afterRestore}. " +
            $"Room stack calls: {string.Join(", ", roomCalls.Select(method => $"{method.DeclaringType?.Name}.{method.Name}"))}.");
    }

    Type eventPageRecovery = mod.GetType("Sts2RelayOptimizer.RelayEventPageResync", throwOnError: true)!;
    Type eventPageSnapshotType = eventPageRecovery.GetNestedType("Snapshot", BindingFlags.NonPublic)!;
    Type playerPageType = eventPageRecovery.GetNestedType("PlayerPage", BindingFlags.NonPublic)!;
    Type eventPageDataType = mod.GetType("Sts2RelayOptimizer.EventPageData", throwOnError: true)!;
    const string repyId = "WAR_HISTORIAN_REPY";
    string[] cageOptions = ["WAR_HISTORIAN_REPY.pages.INITIAL.options.UNLOCK_CHEST"];
    object NewEventPage(ulong player, uint? vote, string description, string[] options, int step = 0)
    {
        object playerSnapshot = Activator.CreateInstance(eventPlayerStateType, player, vote, eventRng,
            new SortedDictionary<string, decimal>())!;
        object pageData = Activator.CreateInstance(eventPageDataType, step, -1, null, null, null)!;
        return Activator.CreateInstance(playerPageType, playerSnapshot, description, options, false, false, false, pageData)!;
    }
    var eventPages = (System.Collections.IList)Activator.CreateInstance(typeof(List<>).MakeGenericType(playerPageType))!;
    foreach (ulong id in eventPlayerIds)
    {
        eventPages.Add(NewEventPage(id, id == 202 ? 0u : null, "WAR_HISTORIAN_REPY.pages.UNLOCK_CAGE.description", cageOptions));
    }
    object repySnapshot = Activator.CreateInstance(eventPageSnapshotType, repyId, 1u, eventRng, eventPages)!;
    MethodInfo encodeEventPage = eventPageRecovery.GetMethod("Encode", nonPublicStatic)!;
    string pageDataText = (string)encodeEventPage.Invoke(null, new[] { repySnapshot })!;
    object repyRoom = Activator.CreateInstance(roomSaveType)!;
    object repyModelId = Activator.CreateInstance(parentEventIdProperty.PropertyType, "EVENT", repyId)!;
    roomSaveType.GetProperty("EventId")!.SetValue(repyRoom, repyModelId);
    roomTypeProperty.SetValue(repyRoom, Enum.Parse(roomTypeProperty.PropertyType, "Event"));
    var repyMetadata = (Dictionary<string, string>)roomSaveType.GetProperty("EncounterState")!.GetValue(repyRoom)!;
    string pageStateKey = (string)eventPageRecovery.GetField("StateKey", nonPublicStatic)!.GetRawConstantValue()!;
    MethodInfo readEventPage = eventPageRecovery.GetMethod("ReadSnapshot", nonPublicStatic)!;
    bool absentEventPage = readEventPage.Invoke(null, new object[] { repyRoom, eventPlayerIds }) == null;
    repyMetadata[pageStateKey] = pageDataText;
    object decodedEventPage = readEventPage.Invoke(null, new object[] { repyRoom, eventPlayerIds })!;
    bool eventPagePayload = absentEventPage && !repyMetadata.ContainsKey(pageStateKey) &&
        (string)encodeEventPage.Invoke(null, new[] { decodedEventPage })! == pageDataText;

    object voteSynchronizer = RuntimeHelpers.GetUninitializedObject(eventSynchronizerType);
    var restoredEventVotes = (List<uint?>)InitializeList(voteSynchronizer, "_playerVotes");
    restoredEventVotes.AddRange([null, null, 0u]);
    eventPageRecovery.GetMethod("RestoreVotes", nonPublicStatic)!.Invoke(null, new[] { voteSynchronizer, decodedEventPage });
    bool eventPageVotes = restoredEventVotes.SequenceEqual(new uint?[] { 0u, null, null }) &&
        (uint)eventSynchronizerType.GetField("_pageIndex", instanceFields)!.GetValue(voteSynchronizer)! == 1;

    Type pageAdapters = mod.GetType("Sts2RelayOptimizer.RelayEventPageAdapters", throwOnError: true)!;
    MethodInfo describePage = pageAdapters.GetMethod("Describe", nonPublicStatic)!;
    MethodInfo canRestorePage = pageAdapters.GetMethod("CanRestore", nonPublicStatic)!;
    Type repyType = game.GetType("MegaCrit.Sts2.Core.Models.Events.WarHistorianRepy", throwOnError: true)!;
    Type bathsType = game.GetType("MegaCrit.Sts2.Core.Models.Events.AbyssalBaths", throwOnError: true)!;
    string[] bathOptions = ["ABYSSAL_BATHS.pages.ALL.options.LINGER", "ABYSSAL_BATHS.pages.ALL.options.EXIT_BATHS"];
    object bathsPage = NewEventPage(303, null, "ABYSSAL_BATHS.pages.LINGER2.description", bathOptions, 2);
    object wrongOrder = NewEventPage(303, null, "ABYSSAL_BATHS.pages.LINGER2.description", bathOptions.Reverse().ToArray(), 2);
    string[] PageCallbacks(Type type, object page) =>
        ((Array)describePage.Invoke(null, new[] { type, page })!).Cast<object>()
            .Select(choice => (string)choice.GetType().GetProperty("Method")!.GetValue(choice)!)
            .ToArray();
    bool eventPageOptions =
        (bool)canRestorePage.Invoke(null, new[] { repyType, eventPages[0] })! &&
        PageCallbacks(repyType, eventPages[0]!).SequenceEqual(new[] { "SecondUnlockChest" }) &&
        (bool)canRestorePage.Invoke(null, new[] { bathsType, bathsPage })! &&
        !(bool)canRestorePage.Invoke(null, new[] { bathsType, wrongOrder })! &&
        PageCallbacks(bathsType, bathsPage).SequenceEqual(new[] { "Linger", "ExitBaths" }) &&
        patchedMethods.Any(method => method.DeclaringType == runManagerType && method.Name == "EnterRoomInternal");

    Type specialEvents = mod.GetType("Sts2RelayOptimizer.RelaySpecialEventResync", throwOnError: true)!;
    Type specialState = specialEvents.GetNestedType("SpecialState", BindingFlags.NonPublic)!;
    Type architectType = game.GetType("MegaCrit.Sts2.Core.Models.Events.TheArchitect", throwOnError: true)!;
    Type neowType = game.GetType("MegaCrit.Sts2.Core.Models.Events.Neow", throwOnError: true)!;
    PropertyInfo specialProperty = eventPageDataType.GetProperty("Special")!;
    PropertyInfo pageDetails = playerPageType.GetProperty("Data")!;
    MethodInfo canRestoreSpecial = specialEvents.GetMethod("CanRestore", nonPublicStatic)!;
    const string architectDialogue = "THE_ARCHITECT.talk.IRONCLAD.0-0.ancient";
    object architectPage = NewEventPage(202, null, "PROCEED.description", ["THE_ARCHITECT.dialogue.1"]);
    specialProperty.SetValue(pageDetails.GetValue(architectPage),
        Activator.CreateInstance(specialState, architectDialogue, 1, 220, Array.Empty<string>()));
    var architectPages = (System.Collections.IList)Activator.CreateInstance(eventPages.GetType())!;
    architectPages.Add(architectPage);
    object architectSnapshot = Activator.CreateInstance(eventPageSnapshotType, "THE_ARCHITECT", 0u, eventRng, architectPages)!;
    object architectRoom = Activator.CreateInstance(roomSaveType)!;
    roomSaveType.GetProperty("EventId")!.SetValue(architectRoom,
        Activator.CreateInstance(parentEventIdProperty.PropertyType, "EVENT", "THE_ARCHITECT"));
    roomTypeProperty.SetValue(architectRoom, Enum.Parse(roomTypeProperty.PropertyType, "Event"));
    var architectRoomData = (Dictionary<string, string>)roomSaveType.GetProperty("EncounterState")!.GetValue(architectRoom)!;
    string architectPayload = (string)encodeEventPage.Invoke(null, new[] { architectSnapshot })!;
    architectRoomData[pageStateKey] = architectPayload;
    object decodedArchitect = readEventPage.Invoke(null, new object[] { architectRoom, new ulong[] { 202 } })!;
    object wrongLine = NewEventPage(202, null, "PROCEED.description", ["THE_ARCHITECT.dialogue.2"]);
    specialProperty.SetValue(pageDetails.GetValue(wrongLine), specialProperty.GetValue(pageDetails.GetValue(architectPage)));
    object ancientPage = NewEventPage(202, null, "NEOW.EVENT.description", ["BLITZ"]);
    specialProperty.SetValue(pageDetails.GetValue(ancientPage),
        Activator.CreateInstance(specialState, null, 0, 0, new string?[] { null }));
    MethodInfo selectLine = specialEvents.GetMethod("SelectLine", nonPublicStatic)!;
    bool specialDialogueRecovery =
        (string)encodeEventPage.Invoke(null, new[] { decodedArchitect })! == architectPayload &&
        (bool)canRestoreSpecial.Invoke(null, new[] { architectType, architectPage })! &&
        !(bool)canRestoreSpecial.Invoke(null, new[] { architectType, wrongLine })! &&
        (bool)canRestoreSpecial.Invoke(null, new[] { neowType, ancientPage })! &&
        (int)selectLine.Invoke(null, new object[] { 1, 3 })! == 1 &&
        (int)selectLine.Invoke(null, new object[] { 7, 3 })! == 2 &&
        patchedMethods.Any(method => method.DeclaringType == architectType && method.Name == "OnRoomEnter") &&
        patchedMethods.Any(method => method.DeclaringType?.Name == "NAncientEventLayout" && method.Name == "SetDialogueLineAndAnimate");

    Type pendingCardRecovery = mod.GetType("Sts2RelayOptimizer.RelayPendingCardReward", throwOnError: true)!;
    Type pendingCardState = pendingCardRecovery.GetNestedType("Snapshot", BindingFlags.NonPublic)!;
    MethodInfo validPendingCard = pendingCardRecovery.GetMethod("Valid", nonPublicStatic)!;
    object cardCheckpoint = Activator.CreateInstance(pendingCardState, 202UL, 3, 1, 3, 7u, new[] { "AA==" })!;
    object invalidCardCheckpoint = Activator.CreateInstance(pendingCardState, 202UL, 3, 3, 3, 7u, new[] { "AA==" })!;
    object rewardRoom = Activator.CreateInstance(roomSaveType)!;
    roomTypeProperty.SetValue(rewardRoom, Enum.Parse(roomTypeProperty.PropertyType, "Monster"));
    roomSaveType.GetProperty("IsPreFinished")!.SetValue(rewardRoom, true);
    var cardRoomMetadata = (Dictionary<string, string>)roomSaveType.GetProperty("EncounterState")!.GetValue(rewardRoom)!;
    string cardMetadataKey = (string)pendingCardRecovery.GetField("StateKey", nonPublicStatic)!.GetRawConstantValue()!;
    cardRoomMetadata[cardMetadataKey] =
        (string)pendingCardRecovery.GetMethod("Encode", nonPublicStatic)!.Invoke(null, new[] { cardCheckpoint })!;
    object cardReplay = pendingCardRecovery.GetMethod("Prepare", nonPublicStatic)!.Invoke(null, new[] { rewardRoom })!;
    pendingCardRecovery.GetMethod("FinishLoading", instanceFields)!.Invoke(cardReplay, null);
    object replayPlayer = bossPlayers[0]!;
    object replayReward = RuntimeHelpers.GetUninitializedObject(game.GetType("MegaCrit.Sts2.Core.Rewards.CardReward", throwOnError: true)!);
    var rewardSlots = (System.Collections.IList)pendingCardRecovery.GetMethod("RestoreSlots", instanceFields)!
        .Invoke(cardReplay, new[] { replayPlayer, replayReward })!;
    bool pendingCardRewards = !cardRoomMetadata.ContainsKey(cardMetadataKey) &&
        (bool)validPendingCard.Invoke(null, new[] { cardCheckpoint })! &&
        !(bool)validPendingCard.Invoke(null, new[] { invalidCardCheckpoint })! &&
        rewardSlots.Count == 3 && ReferenceEquals(rewardSlots[1], replayReward) &&
        (bool)rewardSlots[0]!.GetType().GetProperty("SuccessfullySelected")!.GetValue(rewardSlots[0])! &&
        (bool)rewardSlots[2]!.GetType().GetProperty("SuccessfullySelected")!.GetValue(rewardSlots[2])! &&
        patchedMethods.Any(method => method.DeclaringType?.Name == "PlayerChoiceSynchronizer" && method.Name == "ReserveChoiceId") &&
        patchedMethods.Any(method => method.DeclaringType?.Name == "NCardRewardSelectionScreen" && method.Name == "SelectCard");
    FieldInfo startingCardReplay = pendingCardRecovery.GetField("_starting", nonPublicStatic)!;
    MethodInfo reserveOldChoice = pendingCardRecovery.GetNestedType("RestoreChoiceIdPatch", BindingFlags.NonPublic)!
        .GetMethod("Prefix", nonPublicStatic)!;
    try
    {
        startingCardReplay.SetValue(null, cardReplay);
        object?[] otherPlayerChoice = [bossPlayers[1], 0u];
        object?[] recoveredChoice = [replayPlayer, 0u];
        pendingCardRewards &= (bool)reserveOldChoice.Invoke(null, otherPlayerChoice)! &&
            !(bool)reserveOldChoice.Invoke(null, recoveredChoice)! && (uint)recoveredChoice[1]! == 7u &&
            (bool)reserveOldChoice.Invoke(null, recoveredChoice)!;
    }
    finally
    {
        startingCardReplay.SetValue(null, null);
    }

    Type rewardGroupType = pendingCardRecovery.GetNestedType("RewardGroup", BindingFlags.NonPublic)!;
    Type rewardSlotType = pendingCardRecovery.GetNestedType("RewardSlot", BindingFlags.NonPublic)!;
    var groups = (System.Collections.IList)Activator.CreateInstance(typeof(List<>).MakeGenericType(rewardGroupType))!;
    Array choosingSlots = Array.CreateInstance(rewardSlotType, 3);
    choosingSlots.SetValue(Activator.CreateInstance(rewardSlotType, "AA==", null, null, new[] { "AA==" }, true, false), 1);
    choosingSlots.SetValue(Activator.CreateInstance(rewardSlotType, null, "BLOCK_POTION", null, null, true, false), 2);
    groups.Add(Activator.CreateInstance(rewardGroupType, 202UL, 3, choosingSlots));

    Type goldRewardType = game.GetType("MegaCrit.Sts2.Core.Rewards.GoldReward", throwOnError: true)!;
    object gold = Activator.CreateInstance(goldRewardType, 37, bossPlayers[1], false)!;
    object serializedGold = goldRewardType.GetMethod("ToSerializable")!.Invoke(gold, null)!;
    // The native catalog's built-in empty ID is sufficient for a gold reward packet.
    modelIdCache.GetField("_initialized", cacheFields)!.SetValue(null, true);
    string goldPacket = (string)pendingCardRecovery.GetMethod("Pack", nonPublicStatic)!
        .MakeGenericMethod(serializedGold.GetType()).Invoke(null, new[] { serializedGold })!;
    Array teammateSlots = Array.CreateInstance(rewardSlotType, 2);
    teammateSlots.SetValue(Activator.CreateInstance(rewardSlotType, goldPacket, null, null, null, true, false), 1);
    groups.Add(Activator.CreateInstance(rewardGroupType, 303UL, 8, teammateSlots));

    pendingCardState.GetProperty("Groups")!.SetValue(cardCheckpoint, groups);
    cardRoomMetadata[cardMetadataKey] =
        (string)pendingCardRecovery.GetMethod("Encode", nonPublicStatic)!.Invoke(null, new[] { cardCheckpoint })!;
    object extendedReplay = pendingCardRecovery.GetMethod("Prepare", nonPublicStatic)!.Invoke(null, new[] { rewardRoom })!;
    pendingCardRecovery.GetMethod("FinishLoading", instanceFields)!.Invoke(extendedReplay, null);
    object extendedState = pendingCardRecovery.GetProperty("State", instanceFields)!.GetValue(extendedReplay)!;
    var readGroups = (System.Collections.IList)pendingCardState.GetProperty("Groups")!.GetValue(extendedState)!;
    var originalChoosingSlots = (Array)rewardGroupType.GetProperty("Slots")!.GetValue(readGroups[0])!;
    var restoredTeammateSlots = (System.Collections.IList)pendingCardRecovery.GetMethod("RestoreGroup", instanceFields)!
        .Invoke(extendedReplay, new[] { bossPlayers[1]!, readGroups[1]! })!;
    bool pendingRewardGroups = readGroups.Count == 2 &&
        originalChoosingSlots.GetValue(0) == null &&
        ((string[])rewardSlotType.GetProperty("Cards")!.GetValue(originalChoosingSlots.GetValue(1))!).SequenceEqual(new[] { "AA==" }) &&
        Equals(rewardSlotType.GetProperty("Potion")!.GetValue(originalChoosingSlots.GetValue(2)), "BLOCK_POTION") &&
        (int)goldRewardType.GetProperty("Amount")!.GetValue(restoredTeammateSlots[1])! == 37 &&
        (bool)pendingCardRecovery.GetMethod("IsClaimedSlot", nonPublicStatic)!.Invoke(null, new[] { restoredTeammateSlots[0] })! &&
        !(bool)pendingCardRecovery.GetMethod("IsClaimedSlot", nonPublicStatic)!.Invoke(null, new[] { restoredTeammateSlots[1] })!;

    object linkedSlot = Activator.CreateInstance(rewardSlotType, null, null, null, null, true, false)!;
    Array linkedChildren = Array.CreateInstance(rewardSlotType, 1);
    linkedChildren.SetValue(teammateSlots.GetValue(1), 0);
    rewardSlotType.GetProperty("Linked")!.SetValue(linkedSlot, linkedChildren);
    object restoredLinked = pendingCardRecovery.GetMethod("RestoreSlot", nonPublicStatic)!.Invoke(null, [bossPlayers[1], linkedSlot])!;
    var linkedRewards = (System.Collections.IList)restoredLinked.GetType().GetProperty("Rewards")!.GetValue(restoredLinked)!;
    bool linkedRewardSlots = linkedRewards.Count == 1 &&
        ReferenceEquals(linkedRewards[0]!.GetType().GetProperty("ParentRewardSet")!.GetValue(linkedRewards[0]), restoredLinked) &&
        Equals(goldRewardType.GetProperty("Amount")!.GetValue(linkedRewards[0]), 37);

    Type exactGroupArray = rewardGroupType.MakeArrayType();
    Array exactGroups = Array.CreateInstance(rewardGroupType, 1);
    Array rootSlots = Array.CreateInstance(rewardSlotType, 3);
    rootSlots.SetValue(Activator.CreateInstance(rewardSlotType, null, null, "AA==", null, true, false), 1);
    rootSlots.SetValue(linkedSlot, 2);
    object exactGroup = Activator.CreateInstance(rewardGroupType, 202UL, 3, rootSlots)!;
    exactGroups.SetValue(exactGroup, 0);
    Type nestedType = mod.GetType("Sts2RelayOptimizer.RelayNestedRewards+Snapshot", throwOnError: true)!;
    object nestedOffer = Activator.CreateInstance(nestedType, 1, 0, "ORRERY", 4, false, choosingSlots)!;
    rewardGroupType.GetProperty("Nested")!.SetValue(exactGroup, nestedOffer);
    MethodInfo validExactGroup = rewardRestorer.GetMethod("ValidGroup", nonPublicStatic)!;
    string exactJson = (string)rewardRestorer.GetMethod("EncodeSlots", nonPublicStatic)!.Invoke(null, [exactGroups])!;
    var exactRead = (Array)System.Text.Json.JsonSerializer.Deserialize(exactJson, exactGroupArray)!;
    object wrongParent = Activator.CreateInstance(nestedType, 0, 0, "ORRERY", 4, false, choosingSlots)!;
    rewardGroupType.GetProperty("Nested")!.SetValue(exactGroup, wrongParent);
    bool exactRewardSlots = Equals(validExactGroup.Invoke(null, [exactRead.GetValue(0)]), true) &&
        Equals(validExactGroup.Invoke(null, [exactGroup]), false) && linkedRewardSlots &&
        patchedMethods.Any(method => method.DeclaringType?.Name == "RelicReward" && method.Name == "OnSelect");

    Type creationOptionsType = game.GetType("MegaCrit.Sts2.Core.Runs.CardCreationOptions", throwOnError: true)!;
    Type poolType = game.GetType("MegaCrit.Sts2.Core.Models.CardPoolModel", throwOnError: true)!;
    var flagsType = creationOptionsType.GetProperty("Flags")!.PropertyType;
    MethodInfo makeNonCombatOptions = creationOptionsType.GetMethod("ForNonCombatWithDefaultOdds")!;
    object noUpgradeOptions = makeNonCombatOptions.Invoke(null, [Array.CreateInstance(poolType, 0), null])!;
    object sampleCardReward = RuntimeHelpers.GetUninitializedObject(replayReward.GetType());
    sampleCardReward.GetType().GetField("<OptionCount>k__BackingField", instanceFields)!.SetValue(sampleCardReward, 3);
    sampleCardReward.GetType().GetField("<Options>k__BackingField", instanceFields)!.SetValue(sampleCardReward, noUpgradeOptions);
    sampleCardReward.GetType().GetField("<RerollOptions>k__BackingField", instanceFields)!.SetValue(sampleCardReward, noUpgradeOptions);
    object recipe = pendingCardRecovery.GetMethod("CaptureRecipe", nonPublicStatic)!.Invoke(null, [sampleCardReward])!;
    bool rewardRecipe = Equals(recipe.GetType().GetProperty("Flags")!.GetValue(recipe), Enum.Parse(flagsType, "NoUpgradeRoll")) &&
        Equals(recipe.GetType().GetProperty("Reroll")!.GetValue(recipe), null);

    Type cardProgressType = pendingCardRecovery.GetNestedType("ChoiceProgress", BindingFlags.NonPublic)!;
    object savedCardProgress = Activator.CreateInstance(cardProgressType, true, new[] { 4, 2 }, new[] { "Skip:1" })!;
    pendingCardState.GetProperty("Progress")!.SetValue(cardCheckpoint, savedCardProgress);
    rewardSlotType.GetProperty("WasRerolled")!.SetValue(choosingSlots.GetValue(1), true);
    cardRoomMetadata[cardMetadataKey] =
        (string)pendingCardRecovery.GetMethod("Encode", nonPublicStatic)!.Invoke(null, new[] { cardCheckpoint })!;
    object resumedProgress = pendingCardRecovery.GetMethod("Prepare", nonPublicStatic)!.Invoke(null, new[] { rewardRoom })!;
    pendingCardRecovery.GetMethod("FinishLoading", instanceFields)!.Invoke(resumedProgress, null);
    object readProgress = pendingCardState.GetProperty("Progress")!
        .GetValue(pendingCardRecovery.GetProperty("State", instanceFields)!.GetValue(resumedProgress))!;
    bool cardRewardProgress =
        (bool)cardProgressType.GetProperty("Rerolled")!.GetValue(readProgress)! &&
        ((int[])cardProgressType.GetProperty("ChosenDeckSlots")!.GetValue(readProgress)!).SequenceEqual(new[] { 4, 2 });

    MethodInfo encodeDecision = pendingCardRecovery.GetMethod("EncodeDecision", nonPublicStatic)!;
    MethodInfo readDecision = pendingCardRecovery.GetMethod("ReadDecision", nonPublicStatic)!;
    byte[] morePacket = (byte[])encodeDecision.Invoke(null, new object[] { 71u, true })!;
    byte[] finishPacket = (byte[])encodeDecision.Invoke(null, new object[] { 71u, false })!;
    bool cardRewardDecision = Equals(readDecision.Invoke(null, new object[] { morePacket, 71u }), true) &&
        Equals(readDecision.Invoke(null, new object[] { finishPacket, 71u }), false) &&
        readDecision.Invoke(null, new object[] { morePacket, 72u }) == null &&
        readDecision.Invoke(null, new object[] { morePacket[..^1], 71u }) == null;

    MethodInfo nativeRewardSelection = replayReward.GetType().GetMethod("OnSelect", instanceFields)!;
    MethodInfo rewardSelectionStep = nativeRewardSelection.GetCustomAttribute<AsyncStateMachineAttribute>()!.StateMachineType
        .GetMethod("MoveNext", instanceFields)!;
    var rewardSelectionInstructions = (System.Collections.IEnumerable)readInstructions.Invoke(
        null, new object?[] { rewardSelectionStep, int.MaxValue, null })!;
    string[] rewardSelectionCalls = rewardSelectionInstructions.Cast<object>()
        .Select(instruction => operand.GetValue(instruction)).OfType<MethodInfo>()
        .Where(method => method.DeclaringType == pendingCardRecovery).Select(method => method.Name).ToArray();
    bool cardRewardNativeContinuation = new[]
        {
            "InitializeChosenCards", "GenerateAlternatives", "ReserveChoice", "ReadLocalChoiceAsync",
            "SendLocalChoice", "ShouldContinue"
        }.All(name => rewardSelectionCalls.Count(call => call == name) == 1);

    Type deckRewardChoice = pendingCardRecovery.GetNestedType("DeckRewardChoice", BindingFlags.NonPublic)!;
    Type upgradeRewardType = game.GetType("MegaCrit.Sts2.Core.Rewards.CardUpgradeReward", throwOnError: true)!;
    object upgradeReward = Activator.CreateInstance(upgradeRewardType, bossPlayers[1]!)!;
    object upgradeSave = upgradeRewardType.GetMethod("ToSerializable")!.Invoke(upgradeReward, null)!;
    string upgradePacket = (string)pendingCardRecovery.GetMethod("Pack", nonPublicStatic)!
        .MakeGenericMethod(upgradeSave.GetType()).Invoke(null, new[] { upgradeSave })!;
    object upgradeSlot = Activator.CreateInstance(rewardSlotType, upgradePacket, null, null, null, true, false)!;
    var parallelGroups = (System.Collections.IList)Activator.CreateInstance(typeof(List<>).MakeGenericType(rewardGroupType))!;
    parallelGroups.Add(groups[0]);
    Array upgradeSlots = Array.CreateInstance(rewardSlotType, 2);
    upgradeSlots.SetValue(upgradeSlot, 1);
    parallelGroups.Add(Activator.CreateInstance(rewardGroupType, 303UL, 8, upgradeSlots));
    object parallelPrimary = Activator.CreateInstance(pendingCardState, 202UL, 3, 1, 3, 7u, new[] { "AA==" })!;
    object parallelOther = Activator.CreateInstance(pendingCardState, 303UL, 8, 1, 2, 19u, Array.Empty<string>())!;
    pendingCardState.GetProperty("DeckChoice")!.SetValue(parallelOther,
        Activator.CreateInstance(deckRewardChoice, true, true, new[] { 4, 0, 2 }));
    Array additionalChoices = Array.CreateInstance(pendingCardState, 1);
    additionalChoices.SetValue(parallelOther, 0);
    pendingCardState.GetProperty("Groups")!.SetValue(parallelPrimary, parallelGroups);
    pendingCardState.GetProperty("OtherChoices")!.SetValue(parallelPrimary, additionalChoices);
    MethodInfo encodeCardReward = pendingCardRecovery.GetMethod("Encode", nonPublicStatic)!;
    cardRoomMetadata[cardMetadataKey] = (string)encodeCardReward.Invoke(null, new[] { parallelPrimary })!;
    object parallelReplay = pendingCardRecovery.GetMethod("Prepare", nonPublicStatic)!.Invoke(null, new[] { rewardRoom })!;
    pendingCardRecovery.GetMethod("FinishLoading", instanceFields)!.Invoke(parallelReplay, null);
    object remoteReplay = pendingCardRecovery.GetMethod("FindReplay", instanceFields)!
        .Invoke(parallelReplay, new object[] { 303UL, 8 })!;
    object remoteState = pendingCardRecovery.GetProperty("State", instanceFields)!.GetValue(remoteReplay)!;
    var parallelReadSlots = (System.Collections.IList)pendingCardRecovery.GetMethod("RestoreGroup", instanceFields)!
        .Invoke(parallelReplay, new[] { bossPlayers[1]!, parallelGroups[1]! })!;
    bool parallelRewards = Equals(pendingCardState.GetProperty("ChoiceId")!.GetValue(remoteState), 19u) &&
        parallelReadSlots[1]!.GetType() == upgradeRewardType &&
        ReferenceEquals(pendingCardRecovery.GetField("_reward", instanceFields)!.GetValue(remoteReplay), parallelReadSlots[1]) &&
        (bool)pendingCardRecovery.GetMethod("IsClaimedSlot", nonPublicStatic)!.Invoke(null, new[] { parallelReadSlots[0] })!;
    additionalChoices.SetValue(parallelPrimary, 0);
    parallelRewards &= Equals(validPendingCard.Invoke(null, new[] { parallelPrimary }), false);

    Type pendingDeckChoice = mod.GetType("Sts2RelayOptimizer.RelayPendingDeckChoice", throwOnError: true)!;
    Type deckChoiceSnapshot = pendingDeckChoice.GetNestedType("Snapshot", BindingFlags.NonPublic)!;
    Type deckChoiceKind = pendingDeckChoice.GetNestedType("Kind", BindingFlags.NonPublic)!;
    MethodInfo validDeckChoice = pendingDeckChoice.GetMethod("Valid", nonPublicStatic)!;
    MethodInfo encodeDeckChoice = pendingDeckChoice.GetMethod("Encode", nonPublicStatic)!;
    MethodInfo prepareDeckChoice = pendingDeckChoice.GetMethod("Prepare", nonPublicStatic)!;
    string deckChoiceKey = (string)pendingDeckChoice.GetField("StateKey", nonPublicStatic)!.GetRawConstantValue()!;
    object firstCopy = new(), secondCopy = new(), thirdCard = new();
    int[] candidateSlots = (int[])pendingDeckChoice.GetMethod("CandidateSlots", nonPublicStatic)!
        .MakeGenericMethod(typeof(object)).Invoke(null,
            new object[] { new[] { firstCopy, secondCopy, thirdCard }, new[] { secondCopy, firstCopy } })!;
    bool pendingDeckChoicePayload = candidateSlots.SequenceEqual(new[] { 1, 0 });
    foreach (var (operation, roomType, price) in new[] { ("Remove", "Shop", 137), ("Smith", "RestSite", 0) })
    {
        object snapshot = Activator.CreateInstance(deckChoiceSnapshot,
            new object[] { Enum.Parse(deckChoiceKind, operation), 7UL, 2, 31u, price, true, candidateSlots })!;
        object room = Activator.CreateInstance(roomSaveType)!;
        roomTypeProperty.SetValue(room, Enum.Parse(roomTypeProperty.PropertyType, roomType));
        var metadata = (Dictionary<string, string>)roomSaveType.GetProperty("EncounterState")!.GetValue(room)!;
        metadata[deckChoiceKey] = (string)encodeDeckChoice.Invoke(null, new[] { snapshot })!;
        metadata["other"] = "preserved";
        object restored = prepareDeckChoice.Invoke(null, new[] { bossRun, room })!;
        object restoredSnapshot = pendingDeckChoice.GetField("_snapshot", instanceFields)!.GetValue(restored)!;
        pendingDeckChoice.GetMethod("FinishLoading", instanceFields)!.Invoke(restored, null);
        object duplicate = Activator.CreateInstance(deckChoiceSnapshot,
            new object[] { Enum.Parse(deckChoiceKind, operation), 7UL, 2, 31u, price, true, new[] { 1, 1 } })!;
        pendingDeckChoicePayload &= !metadata.ContainsKey(deckChoiceKey) && metadata["other"] == "preserved" &&
            Equals(encodeDeckChoice.Invoke(null, new[] { snapshot }), encodeDeckChoice.Invoke(null, new[] { restoredSnapshot })) &&
            Equals(validDeckChoice.Invoke(null, new[] { duplicate }), false);
    }

    string[] AsyncCalls(MethodInfo method)
    {
        MethodInfo step = method.GetCustomAttribute<AsyncStateMachineAttribute>()!.StateMachineType
            .GetMethod("MoveNext", instanceFields)!;
        var instructions = (System.Collections.IEnumerable)readInstructions.Invoke(
            null, new object?[] { step, int.MaxValue, null })!;
        return instructions.Cast<object>().Select(instruction => operand.GetValue(instruction))
            .OfType<MethodInfo>().Select(call => call.Name).ToArray();
    }

    Type merchantRemoval = game.GetType("MegaCrit.Sts2.Core.Entities.Merchant.MerchantCardRemovalEntry", throwOnError: true)!;
    string[] removeCalls = AsyncCalls(merchantRemoval.GetMethod("OnTryPurchaseInternal", instanceFields)!);
    string[] resumeCalls = AsyncCalls(pendingDeckChoice.GetMethod("ShowPendingChoiceAsync", instanceFields)!);
    bool pendingDeckChoiceNativeContinuation = new[] { "ReadRemovalPrice", "DoCardRemoval", "LoseGold" }
        .All(name => removeCalls.Count(call => call == name) == 1) &&
        Array.IndexOf(removeCalls, "ReadRemovalPrice") < Array.IndexOf(removeCalls, "DoCardRemoval") &&
        Array.IndexOf(removeCalls, "DoCardRemoval") < Array.IndexOf(removeCalls, "LoseGold") &&
        resumeCalls.Count(call => call == "SyncLocalChoice") == 1 && !resumeCalls.Contains("ReserveChoiceId");
    Type merchantRelic = game.GetType("MegaCrit.Sts2.Core.Entities.Merchant.MerchantRelicEntry", throwOnError: true)!;
    string[] buyRelicCalls = AsyncCalls(merchantRelic.GetMethod("OnTryPurchaseInternal", instanceFields)!);
    string[] resumeRelicCalls = AsyncCalls(pendingDeckChoice.GetMethod("CompletePaidRelicAsync", nonPublicStatic)!);
    bool paidShopRelicChoice = buyRelicCalls.Count(call => call == "RecordRelicPrice") == 2 &&
        Array.IndexOf(buyRelicCalls, "LoseGold") < Array.IndexOf(buyRelicCalls, "Obtain") &&
        resumeRelicCalls.Count(call => call == "AfterObtained") == 1 &&
        !resumeRelicCalls.Contains("LoseGold") && !resumeRelicCalls.Contains("Obtain");

    Type eventRewardOffer = mod.GetType("Sts2RelayOptimizer.RelayEventRewardOffer", throwOnError: true)!;
    Type eventRewardOfferSnapshot = eventRewardOffer.GetNestedType("Snapshot", BindingFlags.NonPublic)!;
    object savedOffer = Activator.CreateInstance(eventRewardOfferSnapshot, 202UL, 3,
        "POTION_COURIER.pages.INITIAL.options.GRAB_POTIONS", false, choosingSlots)!;
    bool restoredEventRewardOffer = Equals(eventRewardOffer.GetMethod("Valid", nonPublicStatic)!
        .Invoke(null, new[] { savedOffer }), true) &&
        patchedMethods.Any(method => method.DeclaringType?.Name == "RewardsSetSynchronizer" && method.Name == "BeginRewardsSet") &&
        patchedMethods.Any(method => method.DeclaringType?.Name == "NRewardButton" && method.Name == "GetReward");
    object nestedChoice = Activator.CreateInstance(pendingCardState, 202UL, 4, 1, 3, 7u, new[] { "AA==" })!;
    nestedType.GetProperty("Choice")!.SetValue(nestedOffer, nestedChoice);
    eventRewardOfferSnapshot.GetProperty("Slots")!.SetValue(savedOffer, rootSlots);
    eventRewardOfferSnapshot.GetProperty("Nested")!.SetValue(savedOffer, nestedOffer);
    restoredEventRewardOffer &= Equals(eventRewardOffer.GetMethod("Valid", nonPublicStatic)!.Invoke(null, [savedOffer]), true);
    pendingCardState.GetProperty("PlayerId")!.SetValue(nestedChoice, 303UL);
    restoredEventRewardOffer &= Equals(eventRewardOffer.GetMethod("Valid", nonPublicStatic)!.Invoke(null, [savedOffer]), false);

    Type eventChoice = mod.GetType("Sts2RelayOptimizer.RelayPendingEventChoice", throwOnError: true)!;
    Type eventChoiceSnapshot = eventChoice.GetNestedType("Snapshot", BindingFlags.NonPublic)!;
    Type eventChoiceSelector = eventChoice.GetNestedType("Selector", BindingFlags.NonPublic)!;
    const string scriptoriumId = "WATERLOGGED_SCRIPTORIUM";
    const string scriptoriumOption = scriptoriumId + ".pages.INITIAL.options.TENTACLE_QUILL";
    var scriptoriumPages = (System.Collections.IList)Activator.CreateInstance(typeof(List<>).MakeGenericType(playerPageType))!;
    foreach (ulong id in eventPlayerIds)
    {
        scriptoriumPages.Add(NewEventPage(id, null, scriptoriumId + ".pages.INITIAL.description", [scriptoriumOption]));
    }
    object scriptoriumPage = Activator.CreateInstance(eventPageSnapshotType, scriptoriumId, 1u, eventRng, scriptoriumPages)!;
    Array pendingEventChoices = Array.CreateInstance(eventChoiceSnapshot, 1);
    object NewEventChoice(ulong player, int[] candidates) => Activator.CreateInstance(eventChoiceSnapshot, player,
        scriptoriumOption, "TentacleQuill", Enum.Parse(eventChoiceSelector, "Enchant"), 41u, candidates)!;
    pendingEventChoices.SetValue(NewEventChoice(eventPlayerIds[0], [5, 1, 3]), 0);
    eventPageSnapshotType.GetProperty("PendingChoices")!.SetValue(scriptoriumPage, pendingEventChoices);
    object scriptoriumRoom = Activator.CreateInstance(roomSaveType)!;
    roomTypeProperty.SetValue(scriptoriumRoom, Enum.Parse(roomTypeProperty.PropertyType, "Event"));
    roomSaveType.GetProperty("EventId")!.SetValue(scriptoriumRoom,
        Activator.CreateInstance(parentEventIdProperty.PropertyType, "EVENT", scriptoriumId));
    var scriptoriumMetadata = (Dictionary<string, string>)roomSaveType.GetProperty("EncounterState")!.GetValue(scriptoriumRoom)!;
    string choicePayload = (string)encodeEventPage.Invoke(null, new[] { scriptoriumPage })!;
    scriptoriumMetadata[pageStateKey] = choicePayload;
    object restoredChoicePage = readEventPage.Invoke(null, new[] { scriptoriumRoom, eventPlayerIds })!;
    MethodInfo validateEventChoices = eventPageRecovery.GetMethod("ValidPendingChoices", nonPublicStatic)!;
    bool pendingEventChoicePayload = !scriptoriumMetadata.ContainsKey(pageStateKey) &&
        Equals(encodeEventPage.Invoke(null, new[] { restoredChoicePage }), choicePayload);
    pendingEventChoices.SetValue(NewEventChoice(eventPlayerIds[0], [5, 5]), 0);
    pendingEventChoicePayload &= Equals(validateEventChoices.Invoke(null, new[] { scriptoriumPage }), false);
    pendingEventChoices.SetValue(NewEventChoice(999999UL, [5, 1, 3]), 0);
    pendingEventChoicePayload &= Equals(validateEventChoices.Invoke(null, new[] { scriptoriumPage }), false);

    bool pendingEventChoiceNative = new[]
    {
        ("WaterloggedScriptorium", "TentacleQuill", "PayForChoice", "FromDeckForEnchantment"),
        ("EndlessConveyor", "GrabSomethingOffTheBelt", "PayForChoice", "Invoke"),
        ("Trial", "MerchantInnocent", "AddChoiceCurse", "FromDeckForUpgrade"),
        ("GraveOfTheForgotten", "Confront", "AddChoiceCurse", "FromDeckForEnchantment"),
        ("StoneOfAllTime", "Push", "ApplyChoiceDamage", "FromDeckForEnchantment"),
        ("SapphireSeed", "Eat", "HealBeforeChoice", "FromDeckForUpgrade")
    }.All(test =>
    {
        var (type, callback, settled, next) = test;
        string[] calls = AsyncCalls(game.GetType("MegaCrit.Sts2.Core.Models.Events." + type, throwOnError: true)!
            .GetMethod(callback, instanceFields)!);
        return calls.Count(call => call == settled) == 1 &&
            Array.IndexOf(calls, settled) < Array.IndexOf(calls, next);
    });
    string[] eventResumeCalls = AsyncCalls(eventChoice.GetMethod("ResumeChoiceAsync", nonPublicStatic)!);
    pendingEventChoiceNative &= eventResumeCalls.Count(call => call == "SyncLocalChoice") == 1 &&
        eventResumeCalls.Count(call => call == "WaitForRemoteChoice") == 1 &&
        !eventResumeCalls.Contains("ReserveChoiceId") &&
        patchedMethods.Any(method => method.DeclaringType?.Name == "EventOption" && method.Name == "Chosen") &&
        new[] { "FromDeckGeneric", "FromDeckForUpgrade", "FromDeckForTransformation", "FromDeckForEnchantment" }
            .All(name => patchedMethods.Any(method => method.DeclaringType?.Name == "CardSelectCmd" && method.Name == name));

    Type relicChoiceData = eventChoice.GetNestedType("RelicChoice", BindingFlags.NonPublic)!;
    var ancientPick = Activator.CreateInstance(eventChoiceSnapshot, eventPlayerIds[0], "ANCIENT.pages.INITIAL.options.SCROLL_BOXES",
        "AncientRelic", Enum.Parse(eventChoiceSelector, "Bundle"), 52u, Array.Empty<int>())!;
    PropertyInfo pickRelic = eventChoiceSnapshot.GetProperty("Relic")!;
    MethodInfo validEventChoice = eventChoice.GetMethod("Valid", nonPublicStatic)!;
    string[][] bundles = [["bundle-one-A", "bundle-one-B"], ["bundle-two-A"]];
    pickRelic.SetValue(ancientPick, Activator.CreateInstance(relicChoiceData, "SCROLL_BOXES", 3, bundles));
    bool ancientRelicChoice = Equals(validEventChoice.Invoke(null, new[] { ancientPick }), true);
    pickRelic.SetValue(ancientPick, Activator.CreateInstance(relicChoiceData, "SCROLL_BOXES", -1, bundles));
    ancientRelicChoice &= Equals(validEventChoice.Invoke(null, new[] { ancientPick }), false);
    pickRelic.SetValue(ancientPick, Activator.CreateInstance(relicChoiceData, "SCROLL_BOXES", 3, new string[][] { [] }));
    ancientRelicChoice &= Equals(validEventChoice.Invoke(null, new[] { ancientPick }), false);

    Type nativeAncient = game.GetType("MegaCrit.Sts2.Core.Models.AncientEventModel", throwOnError: true)!;
    MethodInfo isNativeRelicOption = eventChoice.GetMethod("IsNativeRelicOption", nonPublicStatic)!;
    ancientRelicChoice &= nativeAncient.GetNestedTypes(BindingFlags.NonPublic).SelectMany(type => type.GetMethods(instanceFields))
        .Count(method => Equals(isNativeRelicOption.Invoke(null, new object[] { method }), true)) == 1;
    foreach (var (relic, generator, originalCount, selector) in new[]
    {
        ("HeftyTablet", "ReadOriginalOffers", 1, "FromChooseACardScreen"),
        ("LeadPaperweight", "ReadOriginalOffers", 1, "FromChooseACardScreen"),
        ("MassiveScroll", "ReadOriginalOffers", 1, "FromChooseACardScreen"),
        ("SeaGlass", "ReadOriginalOffers", 3, "FromSimpleGridForRewards"),
        ("ScrollBoxes", "ReadOriginalBundles", 1, "FromChooseABundleScreen"),
        ("RoyalStamp", "KeepOriginalEnchantOrder", 1, "FromDeckForEnchantment")
    })
    {
        Type relicType = game.GetType("MegaCrit.Sts2.Core.Models.Relics." + relic, throwOnError: true)!;
        string[] calls = AsyncCalls(relicType.GetMethod("AfterObtained")!);
        ancientRelicChoice &= calls.Count(call => call == generator) == originalCount &&
            Array.LastIndexOf(calls, generator) < Array.IndexOf(calls, selector);
    }
    ancientRelicChoice &= patchedMethods.Any(method =>
        method.DeclaringType?.Name == "PlayerChoiceSynchronizer" && method.Name == "ReserveChoiceId");
    pickRelic.SetValue(ancientPick, Activator.CreateInstance(relicChoiceData, "SCROLL_BOXES", 3, bundles));
    Type workType = eventChoice.GetNestedType("Work", BindingFlags.NonPublic)!;
    Type neowModel = game.GetType("MegaCrit.Sts2.Core.Models.Events.Neow", throwOnError: true)!;
    object ancientModel = RuntimeHelpers.GetUninitializedObject(neowModel);
    object ancientPlayer = bossPlayers[0]!;
    nativeAncient.BaseType!.GetProperty("Owner", instanceFields | BindingFlags.Public)!.SetValue(ancientModel, ancientPlayer);
    object relicWork = Activator.CreateInstance(workType, ancientModel, "ANCIENT.pages.INITIAL.options.SCROLL_BOXES",
        "AncientRelic", ancientPick)!;
    workType.GetField("Generated", instanceFields)!.SetValue(relicWork, bundles);
    object currentEventWork = eventChoice.GetField("Current", nonPublicStatic)!.GetValue(null)!;
    PropertyInfo currentWorkValue = currentEventWork.GetType().GetProperty("Value")!;
    MethodInfo reuseChoice = eventChoice.GetNestedType("ReuseGeneratedChoiceIdPatch", BindingFlags.NonPublic)!
        .GetMethod("Prefix", nonPublicStatic)!;
    currentWorkValue.SetValue(currentEventWork, relicWork);
    try
    {
        object[] firstRequest = [ancientPlayer, 0u];
        object[] secondRequest = [ancientPlayer, 0u];
        ancientRelicChoice &= Equals(reuseChoice.Invoke(null, firstRequest), false) && Equals(firstRequest[1], 52u) &&
            Equals(reuseChoice.Invoke(null, secondRequest), true);
    }
    finally
    {
        currentWorkValue.SetValue(currentEventWork, null);
    }

    MethodInfo readOnlyCapstone = mod.GetType("Sts2RelayOptimizer.RelayRecoverySupportEvaluator", throwOnError: true)!
        .GetMethod("IsReadOnlyCapstone", nonPublicStatic)!;
    bool readOnlyCapstoneRecovery = new[]
    {
        ("Screens.NCardPileScreen", true), ("Screens.NDeckViewScreen", true),
        ("Multiplayer.NMultiplayerPlayerExpandedState", true), ("Screens.NCapstoneSubmenuStack", false),
        ("Events.Custom.CrystalSphere.NCrystalSphereScreen", false)
    }.All(test => Equals(readOnlyCapstone.Invoke(null,
        new[] { game.GetType("MegaCrit.Sts2.Core.Nodes." + test.Item1, throwOnError: true)! }), test.Item2));

    Type crystalRecovery = mod.GetType("Sts2RelayOptimizer.RelayCrystalSphereRecovery", throwOnError: true)!;
    Type crystalMarker = crystalRecovery.GetNestedType("Marker", BindingFlags.NonPublic)!;
    Type crystalBoard = crystalRecovery.GetNestedType("Board", BindingFlags.NonPublic)!;
    Type crystalGame = game.GetType("MegaCrit.Sts2.Core.Events.Custom.CrystalSphereEvent.CrystalSphereMinigame", throwOnError: true)!;
    Type crystalTool = crystalGame.GetNestedType("CrystalSphereToolType")!;
    object markerA = Activator.CreateInstance(crystalMarker, 202UL, "roomA-300-10-202-1-3-5", 6, "AA==")!;
    object markerB = Activator.CreateInstance(crystalMarker, 202UL, "roomB-300-10-202-1-3-5", 6, "AA==")!;
    object BuildJournal(bool updating, int[] cells) => Activator.CreateInstance(crystalBoard, markerA, 4,
        Enum.Parse(crystalTool, "Small"), cells, new[] { 0 }, updating)!;
    MethodInfo validCrystal = crystalRecovery.GetMethod("ValidBoard", nonPublicStatic)!;
    string boardJson = System.Text.Json.JsonSerializer.Serialize(BuildJournal(false, [32, 33]), crystalBoard);
    object restoredBoard = System.Text.Json.JsonSerializer.Deserialize(boardJson, crystalBoard)!;
    bool crystalJournal = Equals(validCrystal.Invoke(null, new[] { restoredBoard, markerA }), true) &&
        Equals(validCrystal.Invoke(null, new[] { restoredBoard, markerB }), false) &&
        Equals(validCrystal.Invoke(null, new[] { BuildJournal(true, [32, 33]), markerA }), false) &&
        Equals(validCrystal.Invoke(null, new[] { BuildJournal(false, [32, 32]), markerA }), false) &&
        Equals(validCrystal.Invoke(null, new[] { BuildJournal(false, [121]), markerA }), false) &&
        patchedMethods.Any(method => method.DeclaringType == crystalGame && method.Name == "CellClicked") &&
        patchedMethods.Any(method => method.DeclaringType?.Name == "OneOffSynchronizer" &&
            method.Name == "HandleCrystalSphereRewardsMessage");

    Type crystalRng = game.GetType("MegaCrit.Sts2.Core.Random.Rng", throwOnError: true)!;
    object NewCrystalBoard() => Activator.CreateInstance(crystalGame, ancientPlayer,
        Activator.CreateInstance(crystalRng, 123456UL), 6)!;
    string[] Layout(object instance) => ((Array)crystalGame.GetField("cells")!.GetValue(instance)!).Cast<object>()
        .Select(cell => cell.GetType().GetProperty("Item")!.GetValue(cell)?.GetType().Name ?? "").ToArray();
    string[] originalCrystal = Layout(NewCrystalBoard());
    crystalJournal &= originalCrystal.Length == 121 && originalCrystal.Any(item => item.Length > 0) &&
        originalCrystal.SequenceEqual(Layout(NewCrystalBoard()));

    modelIdCache.GetMethod("ResetForTest", BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic)!
        .Invoke(null, null);

    object runNames = beginRelayNames.Invoke(null, new object[] { 1UL, "Run Host" })!;
    registerRelayName.Invoke(runNames, new object[] { unknownSteamId, "Run Guest" });
    object otherNames = beginRelayNames.Invoke(null, new object[] { 1UL, "Other Host" })!;
    transportRuntimeType.GetField("_names", BindingFlags.Instance | BindingFlags.NonPublic)!
        .SetValue(relayClientRuntime, runNames);
    Type gameClientService = game.GetType("MegaCrit.Sts2.Core.Multiplayer.NetClientGameService", throwOnError: true)!;
    object runClient = RuntimeHelpers.GetUninitializedObject(gameClientService);
    gameClientService.GetMethod("Initialize")!.Invoke(runClient, new[] { webSocketClient, platformNone });
    object currentRun = runManagerType.GetProperty("Instance")!.GetValue(null)!;
    PropertyInfo runService = runManagerType.GetProperty("NetService")!;
    object? previousService = runService.GetValue(currentRun);
    bool expandedPlayerNameHealthy;
    try
    {
        runService.SetValue(currentRun, runClient);
        MethodInfo rawRunName = relayNameDirectoryType.GetMethod("GetRunPlayerName",
            BindingFlags.Static | BindingFlags.NonPublic)!;
        expandedPlayerNameHealthy = titleName != null &&
            new[] { (Id: 1UL, Expected: "Run Host"), (Id: unknownSteamId, Expected: "Run Guest") }
                .All(player => (string?)rawRunName.Invoke(null, new[] { platformNone, (object)player.Id }) == player.Expected &&
                               (string?)titleName.Invoke(null, new[] { platformNone, (object)player.Id }) == player.Expected) &&
            (string?)titleName.Invoke(null, new[] { platformNone, (object)1000UL }) == "Player";
    }
    finally
    {
        runService.SetValue(currentRun, previousService);
        endRelayNames.Invoke(otherNames, null);
        endRelayNames.Invoke(runNames, null);
    }
    MethodInfo? shouldLeaveRoom = webSocketClientType.GetMethod(
        "ShouldLeaveRoom",
        BindingFlags.Static | BindingFlags.NonPublic);
    string[] terminalDisconnectReasons =
    {
        "InvalidJoin",
        "CancelledJoin",
        "LobbyFull",
        "RunInProgress",
        "VersionMismatch",
        "StateDivergence",
        "ModMismatch",
        "InvalidHandshake"
    };
    string[] rejoinableDisconnectReasons =
    {
        "None",
        "NoInternet",
        "Timeout",
        "InternalError",
        "UnknownNetworkError",
        "RateLimited",
        "TryAgainLater"
    };
    bool disconnectReasonClassification =
        shouldLeaveRoom != null &&
        terminalDisconnectReasons.All(name =>
            (bool)shouldLeaveRoom.Invoke(
                null,
                new object[] { Enum.Parse(netErrorType, name) })!) &&
        rejoinableDisconnectReasons.All(name =>
            !(bool)shouldLeaveRoom.Invoke(
                null,
                new object[] { Enum.Parse(netErrorType, name) })!);
    MethodInfo? finishDisconnect = webSocketClientType.GetMethod(
        "FinishDisconnectAsync",
        BindingFlags.Instance | BindingFlags.NonPublic);
    bool runtimeReleasedAfterDisconnect = finishDisconnect != null;
    bool transportDisconnectContracts =
        hostStopNotifiesLocally &&
        clientDisconnectNotifiesLocally &&
        disconnectReasonClassification &&
        runtimeReleasedAfterDisconnect;
    const string lobbyNamespace = "MegaCrit.Sts2.Core.Multiplayer.Game.Lobby.";
    bool lobbyReminderScreensPatched =
        new[] { "StartRunLobby", "LoadRunLobby" }.All(typeName =>
            patchedMethods.Count(method => method.DeclaringType?.FullName == lobbyNamespace + typeName &&
                method.IsConstructor) == 2 &&
            patchedMethods.Any(method => method.DeclaringType?.FullName == lobbyNamespace + typeName &&
                method.Name == "CleanUp")) &&
        new[] { "NetHostGameService", "NetClientGameService" }.All(typeName =>
            patchedMethods.Any(method =>
                method.DeclaringType?.FullName == "MegaCrit.Sts2.Core.Multiplayer." + typeName &&
                method.Name == "OnPacketReceived"));

    Console.WriteLine(
        $"PASS: mod assembly loaded against sts2 {game.GetName().Version}; " +
        $"target methods patched={patchedMethods.Length}; " +
        $"forced-end-turn={forcedEndTurnPatched}; vanilla-forced-end={vanillaForcedEnd}; " +
        $"end-turn-state={endTurnStatePatched}; " +
        $"dead-end-turn-sync={deadEndTurnStateSynchronized && liveDeadEndTurnStateSynchronized}; " +
        $"running-join={runningJoinPatched}; " +
        $"rejoin-snapshot={rejoinSnapshotPatched}; " +
        $"run-lobby-rejoin={runLobbyRejoinPatched}; " +
        $"recovery-request-deduplicated={recoveryRequestDeduplicated}; " +
        $"run-init={runInitializationPatched}; " +
        $"run-cleanup={runCleanupPatched}; " +
        $"room-restore={roomRestorePatched}; " +
        $"rejoin-location-compatibility={rejoinLocationCompatibilityPatched}; " +
        $"recovery-state-schema={recoveryStateSchema}; " +
        $"event-state-schema={eventStateSchema}; " +
        $"event-combat-payload={eventCombatPayload}; " +
        $"event-combat-stack={eventCombatStack}; " +
        $"event-page-payload={eventPagePayload}; " +
        $"event-page-votes={eventPageVotes}; " +
        $"event-page-options={eventPageOptions}; " +
        $"special-dialogue-recovery={specialDialogueRecovery}; " +
        $"pending-card-reward={pendingCardRewards}; " +
        $"pending-reward-groups={pendingRewardGroups}; " +
        $"exact-reward-slots={exactRewardSlots}; reward-recipe={rewardRecipe}; deferred-recovery={deferredRecovery}; " +
        $"card-reward-progress={cardRewardProgress}; " +
        $"card-reward-decision={cardRewardDecision}; " +
        $"card-reward-native-continuation={cardRewardNativeContinuation}; " +
        $"parallel-reward-choices={parallelRewards}; shop-relic-resume={paidShopRelicChoice}; event-reward-offer={restoredEventRewardOffer}; " +
        $"pending-deck-choice-payload={pendingDeckChoicePayload}; pending-deck-choice-native-continuation={pendingDeckChoiceNativeContinuation}; " +
        $"pending-event-choice-payload={pendingEventChoicePayload}; pending-event-choice-native-continuation={pendingEventChoiceNative}; " +
        $"ancient-relic-choice={ancientRelicChoice}; read-only-capstone-recovery={readOnlyCapstoneRecovery}; crystal-local-journal={crystalJournal}; " +
        $"recovery-runtime-schema={recoveryRuntimeSchema}; " +
        $"save-identity-patched={saveIdentityPatched}; " +
        $"save-identity-schema={saveIdentitySchema}; " +
        $"large-room-codec={largeLobbyPatched}; " +
        $"non-gameplay-classification={nonGameplayClassificationPatched}; " +
        $"non-steam-relay-host={nonSteamHostPlatformPatched && nonSteamHostSelection}; " +
        $"name-directory={nameDirectoryHealthy}; " +
        $"expanded-player-name={expandedPlayerNameHealthy}; " +
        $"join-title-restore={joinTitleRestored}; " +
        $"room-reconnect-policy={roomReconnectPolicy}; " +
        $"localization-font={localizationAndFont && englishTextIsClean}; " +
        $"room-status-labels={roomStatusLabels}; " +
        $"rich-presence-grouping={richPresenceGrouping}; " +
        $"combat-card-id-schema={combatCardIdSchema}; " +
        $"room-state-schema={roomStateSchema}; " +
        $"map-resume-packets={mapResumePacket}; " +
        $"map-resume-votes={mapResumeRestored}; " +
        $"map-skips-turn-wait={mapSkipsTurnWait}; " +
        $"act-change-packets={actChangePacket}; " +
        $"act-change-readiness={actChangeRestored}; " +
        $"boss-proceed-recovery={bossProceedRestored}; " +
        $"shop-card-readback={shopCardReadback}; " +
        $"blitz-shop-packet={blitzShopPacket}; " +
        $"blitz-shop-inventory={blitzInventoryRestored}; " +
        $"blitz-shop-purchase-gate={blitzPurchaseGate}; " +
        $"blitz-shop-special-entries={blitzSpecialEntries}; " +
        $"blitz-shop-player-order={blitzShopPlayerOrder}; " +
        $"settled-treasure-packet={settledTreasurePacket}; " +
        $"settled-treasure-rewards={settledTreasureRewards}; " +
        $"settled-treasure-entry={settledTreasureEntry}; treasure-fight={treasureFight}; " +
        $"resume-message={resumeMessageSchema && resumeRoundTrip}; " +
        $"host-close-preserves-data={hostClosePreservesData}; " +
        $"transport-disconnect-contracts={transportDisconnectContracts}; " +
        $"data-frame-contract={dataFrameContract}; inbound-queue-budget={inboundQueueBudget}; " +
        $"peer-connection-id={peerConnectionIdSupported}; " +
        $"lobby-reminder-screens={lobbyReminderScreensPatched}");
    return patchedMethods.Length > 0 &&
        forcedEndTurnPatched && vanillaForcedEnd &&
        endTurnStatePatched &&
        deadEndTurnStateSynchronized &&
        liveDeadEndTurnStateSynchronized &&
        runningJoinPatched &&
        rejoinSnapshotPatched &&
        runLobbyRejoinPatched &&
        recoveryRequestDeduplicated &&
        runInitializationPatched &&
        runCleanupPatched &&
        roomRestorePatched &&
        rejoinLocationCompatibilityPatched &&
        recoveryStateSchema &&
        eventStateSchema &&
        eventCombatPayload &&
        eventCombatStack &&
        eventPagePayload &&
        eventPageVotes &&
        eventPageOptions &&
        specialDialogueRecovery &&
        pendingCardRewards &&
        pendingRewardGroups &&
        exactRewardSlots && rewardRecipe && deferredRecovery &&
        cardRewardProgress &&
        cardRewardDecision &&
        cardRewardNativeContinuation &&
        parallelRewards &&
        paidShopRelicChoice &&
        restoredEventRewardOffer &&
        pendingDeckChoicePayload &&
        pendingDeckChoiceNativeContinuation &&
        pendingEventChoicePayload &&
        pendingEventChoiceNative &&
        ancientRelicChoice &&
        readOnlyCapstoneRecovery &&
        crystalJournal &&
        recoveryRuntimeSchema &&
        saveIdentityPatched &&
        saveIdentitySchema &&
        largeLobbyPatched &&
        nonGameplayClassificationPatched &&
        nonSteamHostPlatformPatched &&
        nonSteamHostSelection &&
        nameDirectoryHealthy &&
        expandedPlayerNameHealthy &&
        joinTitleRestored &&
        roomReconnectPolicy &&
        localizationAndFont &&
        englishTextIsClean &&
        roomStatusLabels &&
        richPresenceGrouping &&
        combatCardIdSchema &&
        roomStateSchema &&
        shopCardReadback &&
        blitzShopPacket &&
        blitzInventoryRestored &&
        blitzPurchaseGate &&
        blitzSpecialEntries &&
        blitzShopPlayerOrder &&
        settledTreasurePacket &&
        settledTreasureRewards &&
        settledTreasureEntry && treasureFight &&
        resumeMessageSchema &&
        resumeRoundTrip &&
        mapResumePacket &&
        mapResumeRestored &&
        mapSkipsTurnWait &&
        actChangePacket &&
        actChangeRestored &&
        bossProceedRestored &&
        hostClosePreservesData &&
        transportDisconnectContracts &&
        dataFrameContract &&
        inboundQueueBudget &&
        peerConnectionIdSupported &&
        lobbyReminderScreensPatched
        ? 0
        : 1;
}
catch (Exception error)
{
    Console.Error.WriteLine(error);
    return 1;
}

static bool ProbeInboundQueue(Assembly mod, object frame, object reliable)
{
    Type queueType = mod.GetType("Sts2RelayOptimizer.RelayInboundQueue", throwOnError: true)!;
    MethodInfo enqueue = queueType.GetMethod("Enqueue")!;
    MethodInfo dequeue = queueType.GetMethod("TryDequeue")!;
    Type messageType = frame.GetType();
    Type kindType = messageType.GetProperty("Kind")!.PropertyType;
    object close = Activator.CreateInstance(messageType, Enum.Parse(kindType, "Closed"),
        0UL, reliable, 0, Array.Empty<byte>(), string.Empty)!;
    object large = Activator.CreateInstance(messageType, Enum.Parse(kindType, "Data"),
        1UL, reliable, 0, new byte[40 * 1024 * 1024], string.Empty)!;

    bool Rejects(object queue, object message)
    {
        try
        {
            enqueue.Invoke(queue, new[] { message });
            return false;
        }
        catch (TargetInvocationException error) when (error.InnerException is IOException)
        {
            return true;
        }
    }

    bool Dequeues(object queue, object expected)
    {
        object?[] args = { null };
        return (bool)dequeue.Invoke(queue, args)! && Equals(args[0], expected);
    }

    object byBytes = Activator.CreateInstance(queueType)!;
    enqueue.Invoke(byBytes, new[] { large });
    bool bytesLimited = Rejects(byBytes, large) && Dequeues(byBytes, large);
    enqueue.Invoke(byBytes, new[] { large });
    bool capacityRestored = Dequeues(byBytes, large);

    object byCount = Activator.CreateInstance(queueType)!;
    for (int i = 0; i < 4096; i++)
    {
        enqueue.Invoke(byCount, new[] { frame });
    }
    bool countLimited = Rejects(byCount, frame);
    enqueue.Invoke(byCount, new[] { close });
    enqueue.Invoke(byCount, new[] { close });
    for (int i = 0; i < 4096; i++)
    {
        if (!Dequeues(byCount, frame))
        {
            return false;
        }
    }
    return bytesLimited && capacityRestored && countLimited && Dequeues(byCount, close) &&
        !(bool)dequeue.Invoke(byCount, new object?[] { null })!;
}

class ProbeDispatchProxy : DispatchProxy
{
    public static List<string> Calls { get; } = new();

    protected override object? Invoke(
        MethodInfo? targetMethod,
        object?[]? args)
    {
        if (targetMethod != null)
        {
            Calls.Add(targetMethod.Name);
        }
        return null;
    }
}

