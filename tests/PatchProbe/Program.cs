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

    patchAll.Invoke(harmony, new object[] { mod });

    Type harmonyLib = harmonyAssembly.GetType("HarmonyLib.Harmony", throwOnError: true)!;
    MethodInfo getAllPatchedMethods = harmonyLib.GetMethod(
        "GetAllPatchedMethods",
        BindingFlags.Static | BindingFlags.Public)!;
    MethodBase[] patchedMethods = ((System.Collections.IEnumerable)getAllPatchedMethods.Invoke(null, null)!)
        .Cast<MethodBase>()
        .ToArray();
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
    endRelayNames.Invoke(oldNames, null);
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
        $"forced-end-turn={forcedEndTurnPatched}; " +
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
        $"recovery-runtime-schema={recoveryRuntimeSchema}; " +
        $"save-identity-patched={saveIdentityPatched}; " +
        $"save-identity-schema={saveIdentitySchema}; " +
        $"non-gameplay-classification={nonGameplayClassificationPatched}; " +
        $"non-steam-relay-host={nonSteamHostPlatformPatched && nonSteamHostSelection}; " +
        $"name-directory={nameDirectoryHealthy}; " +
        $"join-title-restore={joinTitleRestored}; " +
        $"room-reconnect-policy={roomReconnectPolicy}; " +
        $"localization-font={localizationAndFont && englishTextIsClean}; " +
        $"room-status-labels={roomStatusLabels}; " +
        $"rich-presence-grouping={richPresenceGrouping}; " +
        $"combat-card-id-schema={combatCardIdSchema}; " +
        $"room-state-schema={roomStateSchema}; " +
        $"shop-card-readback={shopCardReadback}; " +
        $"resume-message={resumeMessageSchema && resumeRoundTrip}; " +
        $"host-close-preserves-data={hostClosePreservesData}; " +
        $"transport-disconnect-contracts={transportDisconnectContracts}; " +
        $"data-frame-contract={dataFrameContract}; inbound-queue-budget={inboundQueueBudget}; " +
        $"peer-connection-id={peerConnectionIdSupported}; " +
        $"lobby-reminder-screens={lobbyReminderScreensPatched}");
    return patchedMethods.Length > 0 &&
        forcedEndTurnPatched &&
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
        recoveryRuntimeSchema &&
        saveIdentityPatched &&
        saveIdentitySchema &&
        nonGameplayClassificationPatched &&
        nonSteamHostPlatformPatched &&
        nonSteamHostSelection &&
        nameDirectoryHealthy &&
        joinTitleRestored &&
        roomReconnectPolicy &&
        localizationAndFont &&
        englishTextIsClean &&
        roomStatusLabels &&
        richPresenceGrouping &&
        combatCardIdSchema &&
        roomStateSchema &&
        shopCardReadback &&
        resumeMessageSchema &&
        resumeRoundTrip &&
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

