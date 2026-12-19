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
using MegaCrit.Sts2.Core.Rooms;
using MegaCrit.Sts2.Core.Runs;
using MegaCrit.Sts2.Core.Saves;
using MegaCrit.Sts2.Core.Saves.Runs;

namespace Sts2RelayOptimizer;

internal static class RelayRunningJoin
{
    public static async Task<bool> JoinAsync(
        NSubmenu screen,
        IClientConnectionInitializer initializer,
        CancellationToken cancellationToken = default,
        long? expectedStartTime = null,
        Action? onReturnCommit = null,
        Action<NetError>? onReturnJoinRejected = null)
    {
        Control? loading = screen.GetNodeOrNull<Control>("%LoadingOverlay");
        if (loading != null)
        {
            loading.Visible = true;
        }

        JoinFlow? joinFlow = null;
        RelayRunResumeSubscription? resume = null;
        CancellationTokenSource? updateCancellation = null;
        Task? updateTask = null;
        ClientRejoinResponseMessage? responseMessage = null;
        bool readySent = false;
        bool committed = false;
        CancellationTokenRegistration cancelJoin = default;
        try
        {
            RelayLog.Info($"开始加入联机对局：{initializer}。");
            joinFlow = new JoinFlow(
                new NetClientGameService(PeerVersionInfo.LocalDefault()),
                initializer);
            cancelJoin = cancellationToken.Register(joinFlow.CancelToken.Cancel);
            resume = RelayRejoinCoordinator.PrepareClient(joinFlow.NetService);
            updateCancellation = new CancellationTokenSource();
            updateTask = RunNetworkUpdateLoopAsync(
                joinFlow.NetService,
                screen.GetTree(),
                updateCancellation.Token);
            JoinResult result = await joinFlow.Begin(sceneTree: null);
            cancellationToken.ThrowIfCancellationRequested();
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
                onReturnCommit?.Invoke();
                committed = true;
                OpenLobbyScreen(screen, joinFlow, result, expectedStartTime.HasValue);
                return true;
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

            RelayRunResumeMessage resumeMessage = await resume.WaitAsync(
                TimeSpan.FromSeconds(15)).WaitAsync(cancellationToken);
            cancellationToken.ThrowIfCancellationRequested();
            onReturnCommit?.Invoke();
            committed = true;
            uint restoredChecksum = await RestoreRunAsync(
                joinFlow.NetService,
                response,
                resumeMessage);
            joinFlow.NetService.SendMessage(new RelayRunResumeReadyMessage
            {
                runStartTime = response.serializableRun.StartTime,
                success = true,
                checksum = restoredChecksum,
                detail = string.Empty,
                turnControlFingerprint = CombatManager.Instance.IsInProgress
                    ? RelayTurnControlSnapshot.Fingerprint(
                        RelayStateRestorer.CaptureTurnControl())
                    : resumeMessage.turnControlFingerprint,
                roomStateFingerprint =
                    RelayStateRestorer.CaptureRestoredRoomFingerprint(resumeMessage.room)
            });
            readySent = true;
            return true;
        }
        catch (Exception error)
        {
            if (onReturnCommit != null && !committed)
            {
                if (!cancellationToken.IsCancellationRequested)
                {
                    if (error is ClientConnectionFailedException rejected)
                    {
                        onReturnJoinRejected?.Invoke(rejected.info.GetReason());
                    }
                    RelayLog.Info($"暂时无法返回多人对局：{error.Message}");
                }
            }
            else
            {
                RelayLog.Error($"恢复到进行中的联机对局失败：{error}");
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
                joinFlow?.NetService.Disconnect(NetError.InternalError);
            }
            catch
            {
            }
            if (onReturnCommit == null || committed)
            {
                RelayUi.ShowMessage(
                    RelayText.Get("rejoin.failed.title"),
                    RelayText.Get(
                        "rejoin.failed.body",
                        RelayText.ExceptionDetail(error)));
            }
            return committed;
        }
        finally
        {
            cancelJoin.Dispose();
            resume?.Dispose();
            if (!readySent && responseMessage.HasValue)
            {
                RelayRejoinPause.Reset();
            }
            if (updateCancellation != null)
            {
                updateCancellation.Cancel();
            }
            if (updateTask != null)
            {
                try
                {
                    await updateTask;
                }
                catch
                {
                }
            }
            updateCancellation?.Dispose();
            if (loading != null && GodotObject.IsInstanceValid(loading))
            {
                loading.Visible = false;
            }
        }
    }

    private static void OpenLobbyScreen(
        NSubmenu screen,
        JoinFlow joinFlow,
        JoinResult result,
        bool autoReady)
    {
        object stack = AccessTools.Field(
                typeof(NJoinFriendScreen),
                "_stack")?.GetValue(screen) ??
            throw new InvalidOperationException(RelayText.Get(
                "rejoin.menu_stack"));
        if (result.sessionState == RunSessionState.InLobby)
        {
            if (result.isCustom)
            {
                NCustomRunScreen target =
                    GetSubmenu<NCustomRunScreen>(stack);
                target.InitializeMultiplayerAsClient(
                    joinFlow.NetService,
                    result.joinResponse!.Value);
                PushSubmenu(stack, target);
                return;
            }
            if (result.gameMode == GameMode.Standard)
            {
                NCharacterSelectScreen target =
                    GetSubmenu<NCharacterSelectScreen>(stack);
                target.InitializeMultiplayerAsClient(
                    joinFlow.NetService,
                    result.joinResponse!.Value);
                PushSubmenu(stack, target);
                return;
            }
            if (result.gameMode == GameMode.Daily)
            {
                NDailyRunScreen target =
                    GetSubmenu<NDailyRunScreen>(stack);
                target.InitializeMultiplayerAsClient(
                    joinFlow.NetService,
                    result.joinResponse!.Value);
                PushSubmenu(stack, target);
                return;
            }
            if (result.gameMode == GameMode.Blitz)
            {
                NBlitzScreen target = GetSubmenu<NBlitzScreen>(stack);
                target.InitializeMultiplayerAsClient(
                    joinFlow.NetService,
                    result.joinResponse!.Value);
                PushSubmenu(stack, target);
                return;
            }
            if (result.gameMode == GameMode.Dread)
            {
                NDreadScreen target = GetSubmenu<NDreadScreen>(stack);
                target.InitializeMultiplayerAsClient(
                    joinFlow.NetService,
                    result.joinResponse!.Value);
                PushSubmenu(stack, target);
                return;
            }
        }
        else
        {
            if (result.isCustom)
            {
                NCustomRunLoadScreen target =
                    GetSubmenu<NCustomRunLoadScreen>(stack);
                target.InitializeAsClient(
                    joinFlow.NetService,
                    result.loadJoinResponse!.Value);
                PushSubmenu(stack, target);
                ReadyIfReturning(target, autoReady);
                return;
            }
            if (result.gameMode == GameMode.Daily)
            {
                NDailyRunLoadScreen target =
                    GetSubmenu<NDailyRunLoadScreen>(stack);
                target.InitializeAsClient(
                    joinFlow.NetService,
                    result.loadJoinResponse!.Value);
                PushSubmenu(stack, target);
                ReadyIfReturning(target, autoReady);
                return;
            }
            NMultiplayerLoadGameScreen loadTarget =
                GetSubmenu<NMultiplayerLoadGameScreen>(stack);
            loadTarget.InitializeAsClient(
                joinFlow.NetService,
                result.loadJoinResponse!.Value);
            PushSubmenu(stack, loadTarget);
            ReadyIfReturning(loadTarget, autoReady);
            return;
        }
        throw new ArgumentOutOfRangeException(
            nameof(result.gameMode),
            result.gameMode,
            RelayText.Get("rejoin.unsupported_mode"));
    }

    private static void ReadyIfReturning(Node target, bool autoReady)
    {
        if (autoReady)
        {
            AccessTools.Method(target.GetType(), "OnEmbarkPressed")!
                .Invoke(target, new object?[] { null });
        }
    }

    private static T GetSubmenu<T>(object stack) where T : Node =>
        (T)(AccessTools.Method(stack.GetType(), "GetSubmenuType")
            ?.MakeGenericMethod(typeof(T))
            .Invoke(stack, Array.Empty<object>()) ??
            throw new InvalidOperationException(RelayText.Get(
                "rejoin.screen_create_failed",
                typeof(T).Name)));

    private static void PushSubmenu(object stack, Node node)
    {
        AccessTools.Method(stack.GetType(), "Push")
            ?.Invoke(stack, new object[] { node });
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
        RunLocationTargetedMessageBuffer? compatibilityBuffer = null;
        RelayRewardRestorer.Prepare(resumeMessage.rewards);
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
                await game.LoadRun(runState, save.PreFinishedRoom);
            }
            finally
            {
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
            uint checksum = RunManager.Instance.ChecksumTracker
                .GenerateChecksum("after rejoin restore", null)
                .checksum;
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
    [HarmonyPatch(typeof(NJoinFriendScreen), nameof(NJoinFriendScreen.JoinGameAsync))]
    private static class RunningJoinScreenPatch
    {
        private static bool Prefix(
            NJoinFriendScreen __instance,
            IClientConnectionInitializer connInitializer,
            ref Task __result)
        {
            bool relayRejoin =
                RelayRejoinPolicy.Enabled &&
                connInitializer is RelayClientInitializer { IsRejoin: true };
            bool steamJoin = RelayRejoinPolicy.Enabled &&
                connInitializer is SteamClientConnectionInitializer;
            if (!relayRejoin && !steamJoin)
            {
                return true;
            }

            __result = RelayRunningJoin.JoinAsync(
                __instance,
                connInitializer);
            return false;
        }
    }

    [HarmonyPatch(typeof(RunManager), nameof(RunManager.GetRejoinMessage))]
    private static class RejoinSnapshotPatch
    {
        private static void Postfix(ref ClientRejoinResponseMessage __result)
        {
            if (!RelayRejoinPolicy.Enabled)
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
                __result.serializableRun.PreFinishedRoom = room.ToSerializable();
            }
            catch (Exception error)
            {
                RelayLog.Warn($"无法在重连快照中保存当前房间：{error.Message}");
            }
        }
    }
}
