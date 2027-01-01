using System.Runtime.CompilerServices;
using Godot;
using HarmonyLib;
using MegaCrit.Sts2.Core.Combat;
using MegaCrit.Sts2.Core.Entities.Multiplayer;
using MegaCrit.Sts2.Core.Context;
using MegaCrit.Sts2.Core.Multiplayer;
using MegaCrit.Sts2.Core.Multiplayer.Connection;
using MegaCrit.Sts2.Core.Multiplayer.Game;
using MegaCrit.Sts2.Core.Multiplayer.Game.Lobby;
using MegaCrit.Sts2.Core.Multiplayer.Messages.Lobby;
using MegaCrit.Sts2.Core.Nodes;
using MegaCrit.Sts2.Core.Nodes.Cards;
using MegaCrit.Sts2.Core.Nodes.CommonUi;
using MegaCrit.Sts2.Core.Nodes.Combat;
using MegaCrit.Sts2.Core.Nodes.Rooms;
using MegaCrit.Sts2.Core.Nodes.Screens.Blitz;
using MegaCrit.Sts2.Core.Nodes.Screens.CharacterSelect;
using MegaCrit.Sts2.Core.Nodes.Screens.CustomRun;
using MegaCrit.Sts2.Core.Nodes.Screens.DailyRun;
using MegaCrit.Sts2.Core.Nodes.Screens.Dread;
using MegaCrit.Sts2.Core.Nodes.Screens.MainMenu;
using MegaCrit.Sts2.Core.Platform;
using MegaCrit.Sts2.Core.Rooms;
using MegaCrit.Sts2.Core.Runs;
using MegaCrit.Sts2.Core.Saves;
using MegaCrit.Sts2.Core.Saves.Runs;

namespace Sts2RelayOptimizer;

internal static class RelayRunningJoin
{
    private static readonly ConditionalWeakTable<NSubmenu, CancellationTokenSource> PendingJoins = new();
    private static readonly TimeSpan JoinTimeout = TimeSpan.FromSeconds(35);

    internal static bool IsJoining(NSubmenu screen) => PendingJoins.TryGetValue(screen, out _);

    public static async Task<bool> JoinAsync(
        NSubmenu screen,
        IClientConnectionInitializer initializer,
        CancellationToken cancellationToken = default,
        long? expectedStartTime = null,
        Action? onReturnCommit = null,
        Action<NetError>? onReturnJoinRejected = null,
        bool allowRunning = true,
        Action<INetClientGameService>? onLoaded = null)
    {
        using CancellationTokenSource attempt = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        if (!PendingJoins.TryAdd(screen, attempt))
        {
            return false;
        }

        Control? loading = null;
        JoinFlow? joinFlow = null;
        RelayRunResumeSubscription? resume = null;
        CancellationTokenSource? updateCancellation = null;
        Task? updateTask = null;
        ClientRejoinResponseMessage? responseMessage = null;
        bool readySent = false;
        bool committed = false;
        bool timedOut = false;
        void CancelAttempt() => attempt.Cancel();
        try
        {
            attempt.Token.ThrowIfCancellationRequested();
            screen.SubmenuClosed += CancelAttempt;
            screen.TreeExiting += CancelAttempt;
            loading = screen.GetNodeOrNull<Control>("%LoadingOverlay");
            if (loading != null)
            {
                loading.Visible = true;
            }
            RelayLog.Info($"开始加入联机对局：{initializer}。");
            joinFlow = new JoinFlow(
                new NetClientGameService(PeerVersionInfo.LocalDefault()),
                initializer);
            if (allowRunning)
            {
                resume = RelayRejoinCoordinator.PrepareClient(joinFlow.NetService);
            }
            updateCancellation = new CancellationTokenSource();
            updateTask = RunNetworkUpdateLoopAsync(
                joinFlow.NetService,
                screen.GetTree(),
                updateCancellation.Token);
            JoinResult result;
            using (CancellationTokenSource handshake = CancellationTokenSource.CreateLinkedTokenSource(attempt.Token))
            {
                handshake.CancelAfter(JoinTimeout);
                handshake.Token.ThrowIfCancellationRequested();
                Task<JoinResult> pending = joinFlow.Begin(sceneTree: null);
                try
                {
                    if (resume != null && await Task.WhenAny(pending, resume.Failure.Task).WaitAsync(handshake.Token) == resume.Failure.Task)
                    {
                        joinFlow.CancelToken.Cancel();
                        _ = RelayRuntimeHelpers.BestEffortAsync(pending);
                        throw new InvalidOperationException(await resume.Failure.Task);
                    }
                    result = await pending.WaitAsync(handshake.Token);
                    handshake.Token.ThrowIfCancellationRequested();
                }
                catch (OperationCanceledException) when (handshake.IsCancellationRequested)
                {
                    timedOut = !attempt.IsCancellationRequested;
                    joinFlow.CancelToken.Cancel();
                    _ = RelayRuntimeHelpers.BestEffortAsync(pending);
                    throw;
                }
            }
            if (expectedStartTime.HasValue &&
                (result.sessionState == RunSessionState.InLobby ||
                 (result.loadJoinResponse?.serializableRun ?? result.rejoinResponse?.serializableRun) is not { } run ||
                 run.StartTime != expectedStartTime.Value ||
                 run.Players.All(player => player.NetId != joinFlow.NetService.NetId)))
            {
                throw new InvalidDataException("Return handshake does not match the original save.");
            }
            if (result.sessionState is
                RunSessionState.InLobby or RunSessionState.InLoadedLobby)
            {
                OpenLobbyScreen(screen, joinFlow, result, expectedStartTime.HasValue, () =>
                {
                    committed = true;
                    onReturnCommit?.Invoke();
                    onLoaded?.Invoke(joinFlow.NetService);
                });
                return true;
            }
            if (!allowRunning)
            {
                throw new ClientConnectionFailedException("The run is already in progress.",
                    new NetErrorInfo(NetError.RunInProgress, selfInitiated: false));
            }
            if (result.sessionState != RunSessionState.Running ||
                result.rejoinResponse is not { } response)
            {
                throw new InvalidOperationException(
                    RelayText.Get(
                        "rejoin.no_snapshot",
                        result.sessionState?.ToString() ??
                        RelayText.Get("default.unknown")));
            }
            RelayLog.Info(
                $"收到运行中恢复快照：玩家 {joinFlow.NetService.NetId}。");
            responseMessage = response;

            RelayRunResumeMessage resumeMessage = await resume!.WaitAsync(
                TimeSpan.FromSeconds(15)).WaitAsync(attempt.Token);
            attempt.Token.ThrowIfCancellationRequested();
            onReturnCommit?.Invoke();
            committed = true;
            await RestoreAndConfirmAsync(joinFlow.NetService, response, resumeMessage);
            readySent = true;
            return true;
        }
        catch (Exception error)
        {
            if (onReturnCommit != null && !committed)
            {
                if (!attempt.IsCancellationRequested)
                {
                    if (error is ClientConnectionFailedException rejected)
                    {
                        onReturnJoinRejected?.Invoke(rejected.info.GetReason());
                    }
                    RelayLog.Info($"暂时无法返回多人对局：{error.Message}");
                }
            }
            else if (!attempt.IsCancellationRequested || committed)
            {
                RelayLog.Error($"加入联机对局失败：{error}");
            }
            if (!readySent &&
                responseMessage.HasValue &&
                joinFlow?.NetService.IsConnected == true)
            {
                joinFlow.NetService.SendMessage(new RelayRunResumeReadyMessage
                {
                    runStartTime = responseMessage.Value.serializableRun.StartTime,
                    success = false,
                    checksum = 0,
                    detail = error.Message,
                    turnControlFingerprint = string.Empty
                });
            }
            try
            {
                joinFlow?.NetService.Disconnect(initializer is RelayClientInitializer { IsRejoin: false }
                    ? NetError.Quit : NetError.InternalError);
            }
            catch
            {
            }
            if (!attempt.IsCancellationRequested && (onReturnCommit == null || committed))
            {
                if (joinFlow?.NetService is NetClientGameService
                    { NetClient: WebSocketNetClient { IncompatibleLargeRoom: true } })
                {
                    RelayUi.ShowMessage(RelayText.Get("settings.large_rooms"),
                        RelayText.Get("room.large_incompatible"));
                }
                else if (timedOut || !allowRunning || error is ClientConnectionFailedException)
                {
                    var info = timedOut ? new NetErrorInfo(NetError.Timeout, selfInitiated: false)
                        : error is ClientConnectionFailedException failed ? failed.info
                        : new NetErrorInfo(NetError.InternalError, selfInitiated: false);
                    if (NModalContainer.Instance is { OpenModal: null } container &&
                        NErrorPopup.Create(info) is { } popup)
                    {
                        container.Add(popup);
                    }
                }
                else
                {
                    RelayUi.ShowMessage(
                        RelayText.Get("rejoin.failed.title"),
                        RelayText.Get("rejoin.failed.body", RelayText.ExceptionDetail(error)));
                }
            }
            return committed;
        }
        finally
        {
            try
            {
                resume?.Dispose();
                if (!readySent && responseMessage.HasValue)
                {
                    RelayRejoinPause.Reset();
                }
                updateCancellation?.Cancel();
                if (updateTask != null)
                {
                    await RelayRuntimeHelpers.BestEffortAsync(updateTask);
                }
                updateCancellation?.Dispose();
                if (GodotObject.IsInstanceValid(loading))
                {
                    loading!.Visible = false;
                }
                if (GodotObject.IsInstanceValid(screen))
                {
                    screen.SubmenuClosed -= CancelAttempt;
                    screen.TreeExiting -= CancelAttempt;
                }
            }
            finally
            {
                PendingJoins.Remove(screen);
            }
        }
    }

    private static void OpenLobbyScreen(
        NSubmenu screen,
        JoinFlow joinFlow,
        JoinResult result,
        bool autoReady,
        Action commit)
    {
        NSubmenuStack stack = AccessTools.Field(typeof(NSubmenu), "_stack").GetValue(screen) as NSubmenuStack
            ?? throw new InvalidOperationException(RelayText.Get("rejoin.menu_stack"));
        INetClientGameService service = joinFlow.NetService;
        if (result.sessionState == RunSessionState.InLobby)
        {
            ClientLobbyJoinResponseMessage message = result.joinResponse!.Value;
            if (result.isCustom)
            {
                Open<NCustomRunScreen>(target => target.InitializeMultiplayerAsClient(service, message));
                return;
            }
            switch (result.gameMode)
            {
                case GameMode.Standard:
                    Open<NCharacterSelectScreen>(target => target.InitializeMultiplayerAsClient(service, message));
                    return;
                case GameMode.Daily:
                    Open<NDailyRunScreen>(target => target.InitializeMultiplayerAsClient(service, message));
                    return;
                case GameMode.Blitz:
                    Open<NBlitzScreen>(target => target.InitializeMultiplayerAsClient(service, message));
                    return;
                case GameMode.Dread:
                    Open<NDreadScreen>(target => target.InitializeMultiplayerAsClient(service, message));
                    return;
            }
        }
        else
        {
            ClientLoadJoinResponseMessage message = result.loadJoinResponse!.Value;
            if (result.isCustom)
            {
                Open<NCustomRunLoadScreen>(target => target.InitializeAsClient(service, message));
                return;
            }
            if (result.gameMode == GameMode.Daily)
            {
                Open<NDailyRunLoadScreen>(target => target.InitializeAsClient(service, message));
                return;
            }
            if (result.gameMode is GameMode.Standard or GameMode.Blitz or GameMode.Dread)
            {
                Open<NMultiplayerLoadGameScreen>(target => target.InitializeAsClient(service, message));
                return;
            }
        }
        throw new ArgumentOutOfRangeException(
            nameof(result.gameMode),
            result.gameMode,
            RelayText.Get("rejoin.unsupported_mode"));

        void Open<T>(Action<T> initialize) where T : NSubmenu
        {
            T target = stack.GetSubmenuType<T>();
            try
            {
                initialize(target);
                stack.Push(target);
                commit();
                if (autoReady)
                {
                    AccessTools.Method(target.GetType(), "OnEmbarkPressed")!
                        .Invoke(target, new object?[] { null });
                }
            }
            catch
            {
                if (ReferenceEquals(stack.Peek(), target))
                {
                    stack.Pop();
                }
                throw;
            }
        }
    }


    private static async Task RunNetworkUpdateLoopAsync(
        INetGameService netService,
        SceneTree tree,
        CancellationToken cancellationToken)
    {
        while (!cancellationToken.IsCancellationRequested)
        {
            try
            {
                netService.Update();
            }
            catch (Exception error)
            {
                RelayLog.Warn($"恢复重连网络更新失败：{error.Message}");
            }

            try
            {
                await tree.ToSignal(tree, SceneTree.SignalName.ProcessFrame);
            }
            catch (OperationCanceledException)
            {
                break;
            }
        }
    }

    // Steam keeps the game's JoinGameAsync, including its normal lobby screens and errors.
    // Only a returning seat in a negotiated run needs extra work inside the native update loop.
    [HarmonyPatch(typeof(JoinFlow), "AttemptRejoin")]
    private static class SteamRejoin
    {
        private static void Prefix(JoinFlow __instance, out RelayRunResumeSubscription? __state) =>
            __state = __instance.NetService.Platform == PlatformType.Steam &&
                RelayRoomFeatures.CanRecover(__instance.NetService)
                ? RelayRejoinCoordinator.PrepareClient(__instance.NetService) : null;

        private static void Postfix(JoinFlow __instance, RelayRunResumeSubscription? __state,
            ref Task<ClientRejoinResponseMessage> __result)
        {
            if (__state != null) __result = ResumeAsync(__instance, __state, __result);
        }

        private static async Task<ClientRejoinResponseMessage> ResumeAsync(JoinFlow flow,
            RelayRunResumeSubscription resume, Task<ClientRejoinResponseMessage> native)
        {
            using (resume)
            {
                try
                {
                    var token = flow.CancelToken.Token;
                    var response = await native.WaitAsync(JoinTimeout, token);
                    var message = await resume.WaitAsync(TimeSpan.FromSeconds(15)).WaitAsync(token);
                    if (!flow.NetService.IsConnected) throw new OperationCanceledException();
                    await RestoreAndConfirmAsync(flow.NetService, response, message);
                    Restored.Add(flow, new object());
                    return response;
                }
                catch (Exception error)
                {
                    if (!RunManager.Instance.IsInProgress || ReferenceEquals(RunManager.Instance.NetService, flow.NetService))
                        RelayRejoinPause.Reset();
                    if (error is OperationCanceledException or ClientConnectionFailedException) throw;
                    RelayLog.Warn($"Steam 重连失败：{error.Message}");
                    throw new ClientConnectionFailedException(error.Message,
                        new NetErrorInfo(NetError.TryAgainLater, selfInitiated: false));
                }
            }
        }
    }

    private static readonly ConditionalWeakTable<JoinFlow, object> Restored = new();
    internal static bool ConsumeRestored(JoinFlow flow) => Restored.Remove(flow);

    private static async Task RestoreAndConfirmAsync(INetClientGameService service,
        ClientRejoinResponseMessage response, RelayRunResumeMessage resumeMessage)
    {
        uint checksum = await RestoreRunAsync(service, response, resumeMessage);
        service.SendMessage(new RelayRunResumeReadyMessage
        {
            runStartTime = response.serializableRun.StartTime,
            success = true,
            checksum = checksum,
            detail = string.Empty,
            turnControlFingerprint = CombatManager.Instance.IsInProgress
                ? RelayStateRestorer.GetRecoveryTurnControlFingerprint(resumeMessage.mapResumeMode)
                : resumeMessage.turnControlFingerprint,
            roomStateFingerprint = RelayStateRestorer.CaptureRestoredRoomFingerprint(resumeMessage)
        });
    }

    private static async Task<uint> RestoreRunAsync(
        INetClientGameService netService,
        ClientRejoinResponseMessage response,
        RelayRunResumeMessage resumeMessage)
    {
        if (RunManager.Instance.IsInProgress)
        {
            throw new InvalidOperationException(RelayText.Get(
                "rejoin.local_run_active"));
        }

        SerializableRun save = response.serializableRun;
        if (resumeMessage.runStartTime != save.StartTime)
        {
            throw new InvalidDataException("原版存档与重连扩展快照来自不同对局。");
        }
        if (save.Players.All(player => player.NetId != netService.NetId))
        {
            throw new InvalidOperationException(
                RelayText.Get(
                    "rejoin.missing_player",
                    netService.NetId));
        }

        RunState runState = RunState.FromSerializable(save);
        RejoinLoadLobbyListener listener = new();
        LoadRunLobby lobby = new(netService, listener, save);
        IEnumerable<ulong> activePlayerIds =
            resumeMessage.activePlayers is { Count: > 0 }
                ? resumeMessage.activePlayers
                : save.Players.Select(player => player.NetId);
        foreach (ulong playerId in activePlayerIds.Distinct())
        {
            lobby.Players.Add(new LoadRunLobbyPlayer
            {
                id = playerId,
                isModded = true,
                isReady = true
            });
        }

        bool? checksumWasEnabled = null;
        bool restoredEventPage = false;
        RelayPendingEventChoice.Snapshot[]? pendingEventChoices = null;
        RelayEventRewardOffer.Snapshot[]? pendingEventRewards = null;
        RelayCrystalSphereRecovery.Marker[]? crystalBoards = null;
        RelayPendingCardReward? pendingCardReward = null;
        RelayPendingDeckChoice? pendingDeckChoice = null;
        RunLocationTargetedMessageBuffer? compatibilityBuffer = null;
        if (resumeMessage.actChange != null && resumeMessage.rewards?.Count != runState.Players.Count)
        {
            throw new InvalidDataException("换幕准备快照缺少玩家奖励状态。");
        }
        RelayRewardRestorer.Prepare(resumeMessage.rewards, resumeMessage.actChange);
        RelayStateRestorer.PrepareRoom(resumeMessage.room);
        try
        {
            await RunManager.Instance.SetUpSavedMultiplayer(runState, lobby);
            checksumWasEnabled =
                RunManager.Instance.ChecksumTracker.IsEnabled;
            RunManager.Instance.ChecksumTracker.IsEnabled = false;
            NGame game = NGame.Instance ??
                throw new InvalidOperationException(RelayText.Get(
                    "rejoin.game_not_initialized"));
            game.RemoteCursorContainer.Initialize(
                lobby.InputSynchronizer,
                activePlayerIds);
            game.ReactionContainer.InitializeNetworking(netService);
            RunManager.Instance.CombatStateSynchronizer.IsDisabled = true;
            try
            {
                SerializableRoom? room = resumeMessage.mapResumeMode == RelayMapResumeMode.CompletedRoom
                    ? new SerializableRoom { RoomType = RoomType.Map } : save.PreFinishedRoom;
                using RelayEventCombatResync.RestoreScope? parentEvent = RelayEventCombatResync.Prepare(runState, room);
                using RelayEventPageResync.RestoreScope? eventPage = RelayEventPageResync.Prepare(runState, room);
                pendingCardReward = RelayPendingCardReward.Prepare(room);
                RelayRewardRestorer.PrepareSlots(room, runState);
                pendingDeckChoice = RelayPendingDeckChoice.Prepare(runState, room);
                await game.LoadRun(runState, room);
                parentEvent?.FinishLoad();
                restoredEventPage = eventPage != null;
                pendingEventChoices = eventPage?.Saved.PendingChoices;
                pendingEventRewards = eventPage?.Saved.RewardOffers;
                crystalBoards = eventPage?.Saved.CrystalBoards;
            }
            finally
            {
                pendingCardReward?.FinishLoading();
                pendingDeckChoice?.FinishLoading();
                RunManager.Instance.CombatStateSynchronizer.IsDisabled = false;
            }
            compatibilityBuffer = RelayRejoinLocationCompatibility.Arm(runState.MapLocation);
            await RelayStateRestorer.RestoreRoomAfterLoadAsync();
            await RelayStateRestorer.WaitForExpectedTurnPhasesAsync(
                response.combatState);
            RelayStateRestorer.Restore(
                response.combatState,
                resumeMessage);
            RunManager.Instance.ChecksumTracker.IsEnabled =
                checksumWasEnabled.Value;
            RelayMapVoteResync.Restore(resumeMessage);
            RelayMapVoteResync.RestoreDrawingModes(
                resumeMessage,
                netService.NetId);
            RelayMapVoteResync.RestoreSelection(resumeMessage.mapResumeMode);
            pendingCardReward?.Start();
            RelayRewardRestorer.StartExactContinuations();
            pendingDeckChoice?.Start();
            RelayPendingEventChoice.Start(runState, pendingEventChoices);
            RelayEventRewardOffer.Start(runState, pendingEventRewards);
            RelayCrystalSphereRecovery.Restore(runState, crystalBoards);
            if (resumeMessage.actChange is { } actChange)
            {
                RelayActChangeResync.Restore(runState, actChange);
            }
            if (resumeMessage.mapResumeMode != RelayMapResumeMode.None || resumeMessage.actChange != null ||
                restoredEventPage || pendingCardReward != null || pendingDeckChoice != null || RelayStateRestorer.IsRestoringBlitzShop() ||
                RelayStateRestorer.IsRestoringSettledTreasure())
            {
                RelayRejoinPause.ResumeRestoredActions();
            }
            uint checksum = RelayStateRestorer.GetRecoveryChecksum("after rejoin restore", resumeMessage);
            foreach (ulong playerId in activePlayerIds)
            {
                if (playerId != netService.NetId)
                {
                    lobby.InputSynchronizer.GetControlSpaceFocusPosition(
                        playerId,
                        game);
                }
            }
            RelayPeerInputResync.RequestFullRefresh();
            RelayLog.Info(
                $"已返回进行中的联机对局：玩家 {netService.NetId}，房间 {runState.CurrentRoom?.RoomType.ToString() ?? "Map"}。");
            return checksum;
        }
        catch
        {
            RelayRejoinLocationCompatibility.Disarm(compatibilityBuffer);
            throw;
        }
        finally
        {
            if (checksumWasEnabled.HasValue)
            {
                RunManager.Instance.ChecksumTracker.IsEnabled =
                    checksumWasEnabled.Value;
            }
            RelayRewardRestorer.ClearPending();
            RelayStateRestorer.ClearRoom();
            lobby.CleanUp(disconnectSession: false);
        }
    }

    private sealed class RejoinLoadLobbyListener : ILoadRunLobbyListener
    {
        public void PlayerConnected(LoadRunLobbyPlayer player)
        {
        }

        public void RemotePlayerDisconnected(ulong playerId)
        {
        }

        public Task<bool> ShouldAllowRunToBegin() => Task.FromResult(true);

        public void BeginRun()
        {
        }

        public void PlayerReadyChanged(ulong playerId)
        {
        }

        public void LocalPlayerDisconnected(NetErrorInfo info)
        {
            RelayLog.Warn($"恢复期间连接中断：{info.GetReason()}");
        }
    }
}

internal static class RelayRunningJoinPatches
{
    [ThreadStatic]
    private static bool _roomSnapshotFailed;

    internal static void ResetRoomSnapshotFailure() => _roomSnapshotFailed = false;
    internal static bool RoomSnapshotFailed => _roomSnapshotFailed;

    [HarmonyPatch(typeof(NJoinFriendScreen), nameof(NJoinFriendScreen.JoinGameAsync))]
    private static class RunningJoinScreenPatch
    {
        private static bool Prefix(
            NJoinFriendScreen __instance,
            IClientConnectionInitializer connInitializer,
            ref Task __result)
        {
            if (connInitializer is not RelayClientInitializer relay)
            {
                return true;
            }

            __result = RelayRunningJoin.JoinAsync(
                __instance,
                connInitializer,
                allowRunning: RelayRejoinPolicy.Enabled && relay.IsRejoin);
            return false;
        }
    }

    [HarmonyPatch(typeof(RunManager), nameof(RunManager.GetRejoinMessage))]
    private static class RejoinSnapshotPatch
    {
        private static void Postfix(ref ClientRejoinResponseMessage __result)
        {
            if (!RelayRoomFeatures.CanRecoverRun)
            {
                return;
            }
            RunState? state = RunManager.Instance.DebugOnlyGetState();
            if (state?.CurrentRoom is not { } room ||
                room.RoomType is not
                    (RoomType.Monster or
                     RoomType.Elite or
                     RoomType.Boss or
                     RoomType.Event or
                     RoomType.Shop or
                     RoomType.RestSite or
                     RoomType.Treasure))
            {
                return;
            }

            try
            {
                SerializableRoom snapshot = room is CombatRoom { ParentEventId: not null } eventBattle
                    ? RelayEventCombatResync.SerializeRoom(state, eventBattle) : room.ToSerializable();
                if (room is EventRoom eventRoom && RelayEventPageResync.NeedsSnapshot())
                {
                    if (RelayEventPageResync.TryCapture(state, eventRoom, out var eventPage))
                        snapshot.EncounterState.Add(RelayEventPageResync.StateKey, RelayEventPageResync.Encode(eventPage!));
                    else if (RelayMapVoteResync.GetResumeMode(state) != RelayMapResumeMode.CompletedRoom)
                        throw new InvalidDataException("当前事件页已无法生成恢复快照。");
                }
                if (RelayPendingCardReward.Capture() is { } pendingChoice)
                {
                    snapshot.EncounterState[RelayPendingCardReward.StateKey] = RelayPendingCardReward.Encode(pendingChoice);
                }
                RelayRewardRestorer.SaveSlots(state, snapshot);
                if (RelayPendingDeckChoice.Capture() is { } deckChoice)
                {
                    snapshot.EncounterState[RelayPendingDeckChoice.StateKey] = RelayPendingDeckChoice.Encode(deckChoice);
                }
                __result.serializableRun.PreFinishedRoom = snapshot;
            }
            catch (Exception error)
            {
                _roomSnapshotFailed = true;
                RelayLog.Warn($"无法在重连快照中保存当前房间：{error.Message}");
            }
        }
    }
}
