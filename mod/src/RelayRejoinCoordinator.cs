using Godot;
using HarmonyLib;
using MegaCrit.Sts2.Core.Combat;
using MegaCrit.Sts2.Core.Entities.Creatures;
using MegaCrit.Sts2.Core.Entities.Multiplayer;
using MegaCrit.Sts2.Core.Entities.Players;
using MegaCrit.Sts2.Core.GameActions;
using MegaCrit.Sts2.Core.Multiplayer;
using MegaCrit.Sts2.Core.Multiplayer.Game;
using MegaCrit.Sts2.Core.Multiplayer.Game.Lobby;
using MegaCrit.Sts2.Core.Multiplayer.Messages.Lobby;
using MegaCrit.Sts2.Core.Nodes;
using MegaCrit.Sts2.Core.Runs;

namespace Sts2RelayOptimizer;

internal sealed class RelayRunResumeSubscription : IDisposable
{
    private readonly INetGameService _netService;
    private readonly MessageHandlerDelegate<RelayRunResumeMessage> _handler;
    private readonly MessageHandlerDelegate<RelayRunResumeReadyMessage> _failureHandler;
    private readonly MessageHandlerDelegate<RelayRejoinPauseMessage> _pauseHandler;

    public RelayRunResumeSubscription(INetGameService netService)
    {
        _netService = netService;
        _handler = OnSnapshot;
        _failureHandler = OnFailure;
        _pauseHandler = OnPause;
        netService.RegisterMessageHandler(_handler);
        netService.RegisterMessageHandler(_failureHandler);
        netService.RegisterMessageHandler(_pauseHandler);
    }

    public TaskCompletionSource<RelayRunResumeMessage> Completion { get; } =
        new(TaskCreationOptions.RunContinuationsAsynchronously);

    public TaskCompletionSource<string> Failure { get; } =
        new(TaskCreationOptions.RunContinuationsAsynchronously);

    public async Task<RelayRunResumeMessage> WaitAsync(TimeSpan timeout)
    {
        Task finished = await Task.WhenAny(
            Completion.Task,
            Failure.Task,
            Task.Delay(timeout));
        if (finished == Failure.Task)
        {
            throw new InvalidOperationException(await Failure.Task);
        }
        if (finished != Completion.Task)
        {
            throw new TimeoutException("等待房主恢复状态超时。");
        }
        return await Completion.Task;
    }

    public void Dispose()
    {
        _netService.UnregisterMessageHandler(_handler);
        _netService.UnregisterMessageHandler(_failureHandler);
        _netService.UnregisterMessageHandler(_pauseHandler);
    }

    private void OnSnapshot(RelayRunResumeMessage message, ulong senderId)
    {
        Completion.TrySetResult(message);
    }

    private void OnFailure(RelayRunResumeReadyMessage message, ulong senderId)
    {
        if (!message.success)
        {
            Failure.TrySetResult(message.detail);
        }
    }

    private void OnPause(RelayRejoinPauseMessage message, ulong senderId)
    {
        if (message.paused)
        {
            RelayRejoinPause.Set(true);
        }
        else
        {
            RelayRejoinPause.Reset();
        }
    }
}

internal static class RelayRejoinCoordinator
{
    private static readonly object Sync = new();
    private static readonly Dictionary<ulong, uint> HostExpectedChecksums = new();
    private static readonly Dictionary<ulong, string> HostRoomFingerprints = new();
    private static readonly Dictionary<ulong, CancellationTokenSource> HostTimeouts = new();
    private static readonly HashSet<ulong> OfflinePlayers = new();
    private static int _fillingOfflineReadySignals;

    public static RelayRunResumeSubscription PrepareClient(INetGameService netService) =>
        new(netService);

    public static void BeginHostResume(ulong peerId)
    {
        if (!RelayRejoinPolicy.Enabled ||
            RunManager.Instance.NetService is not NetHostGameService host ||
            !host.IsConnected)
        {
            return;
        }

        RelayRecoverySupport support =
            RelayRecoverySupportEvaluator.Evaluate();
        if (!support.Supported)
        {
            RelayLog.Warn($"拒绝中途恢复：{support.Reason}");
            host.SendMessage(new RelayRunResumeReadyMessage
            {
                runStartTime = 0,
                success = false,
                checksum = 0,
                detail = support.Reason
            }, peerId);
            try
            {
                host.DisconnectClient(peerId, NetError.TryAgainLater);
            }
            catch
            {
            }
            return;
        }

        RelayRejoinPause.Set(true);
        lock (Sync)
        {
            if (HostTimeouts.Remove(peerId, out CancellationTokenSource? previous))
            {
                previous.Cancel();
                previous.Dispose();
            }
            CancellationTokenSource timeout = new();
            HostTimeouts[peerId] = timeout;
            _ = TimeoutHostRecoveryAsync(host, peerId, timeout);
        }
        host.SendMessage(new RelayRejoinPauseMessage
        {
            paused = true,
            reason = "正在恢复掉线玩家的对局状态"
        });
        Callable.From(() => SendHostSnapshot(host, peerId)).CallDeferred();
    }

    public static void OnHostSnapshotReady(RelayRunResumeReadyMessage message, ulong senderId)
    {
        if (RunManager.Instance.NetService is not NetHostGameService host)
        {
            return;
        }

        bool checksumMatches;
        bool roomFingerprintMatches;
        bool currentRoomMatches;
        string currentTurnControlFingerprint =
            RelayTurnControlSnapshot.Fingerprint(
                RelayStateRestorer.CaptureTurnControl());
        string currentRoomFingerprint =
            RelayStateRestorer.CaptureRoomState().fingerprint;
        lock (Sync)
        {
            checksumMatches =
                HostExpectedChecksums.TryGetValue(senderId, out uint expected) &&
                message.checksum == expected;
            HostRoomFingerprints.TryGetValue(
                senderId,
                out string? expectedRoom);
            roomFingerprintMatches = expectedRoom != null &&
                string.Equals(
                    message.roomStateFingerprint,
                    expectedRoom,
                    StringComparison.Ordinal);
            currentRoomMatches = expectedRoom != null &&
                string.Equals(
                    currentRoomFingerprint,
                    expectedRoom,
                    StringComparison.Ordinal);
            HostExpectedChecksums.Remove(senderId);
            HostRoomFingerprints.Remove(senderId);
            if (HostTimeouts.Remove(senderId, out CancellationTokenSource? timeout))
            {
                timeout.Cancel();
                timeout.Dispose();
            }
        }
        bool successful = message.success &&
            checksumMatches &&
            roomFingerprintMatches &&
            currentRoomMatches &&
            string.Equals(
                message.turnControlFingerprint,
                currentTurnControlFingerprint,
                StringComparison.Ordinal);
        if (!successful)
        {
            RelayLog.Warn(
                $"玩家 {senderId} 中途恢复校验失败：{message.detail}；checksum={checksumMatches}，客户端房间指纹={roomFingerprintMatches}，房主房间指纹={currentRoomMatches}。");
            SendResumeStateIfIdle(host, "恢复失败，已取消等待");
            try
            {
                host.DisconnectClient(senderId, NetError.TryAgainLater);
            }
            catch
            {
            }
            return;
        }

        RelayLog.Info($"玩家 {senderId} 已恢复并通过对局校验。");
        lock (Sync)
        {
            OfflinePlayers.Remove(senderId);
        }
        bool completedPendingEndTurn =
            RelayStateRestorer.CompletePendingEndTurnSignalIfReady();
        if (completedPendingEndTurn)
        {
            RelayLog.Info("恢复后全员已结束回合，继续推进到下一阶段。");
        }
        SendResumeStateIfIdle(
            host,
            "掉线玩家已恢复",
            completedPendingEndTurn);
    }

    public static bool MarkClientOfflineAndTryAdvance(ulong peerId)
    {
        lock (Sync)
        {
            OfflinePlayers.Add(peerId);
        }
        return TryCompleteOfflineReadySignals();
    }

    public static void RetryOfflineReadySignals()
    {
        _ = TryCompleteOfflineReadySignals();
    }

    private static bool TryCompleteOfflineReadySignals()
    {
        if (RunManager.Instance.NetService is not NetHostGameService host ||
            !host.IsConnected ||
            !CombatManager.Instance.AllPlayersReadyToEndTurn() ||
            CombatManager.Instance.EndingPlayerTurnPhaseTwo ||
            Interlocked.Exchange(ref _fillingOfflineReadySignals, 1) != 0)
        {
            return false;
        }

        try
        {
            CombatState? combat = CombatManager.Instance.DebugOnlyGetState();
            if (combat == null)
            {
                return false;
            }

            HashSet<ulong> offline;
            lock (Sync)
            {
                offline = new HashSet<ulong>(OfflinePlayers);
            }

            bool completed = false;
            foreach (Player player in combat.Players)
            {
                if (!offline.Contains(player.NetId) ||
                    !CombatManager.Instance.IsPlayerReadyToEndTurn(player))
                {
                    continue;
                }

                RelayLog.Info(
                    $"离线段玩家 {player.NetId} 已完成出牌阶段，补齐进入敌方回合信号。");
                CombatManager.Instance.SetReadyToBeginEnemyTurn(player);
                completed = true;
            }
            return completed;
        }
        finally
        {
            Interlocked.Exchange(ref _fillingOfflineReadySignals, 0);
        }
    }

    public static void OnPauseChanged(RelayRejoinPauseMessage message, ulong senderId)
    {
        if (RunManager.Instance.NetService.Type != NetGameType.Client)
        {
            return;
        }
        if (message.paused)
        {
            RelayRejoinPause.Set(true);
        }
        else
        {
            RelayRejoinPause.Reset();
        }
    }

    public static void AttachRunHandlers(RunManager runManager)
    {
        if (!RelayConfig.ReconnectEnabled)
        {
            return;
        }
        RelayRejoinPause.ApplyPendingPause();
        INetGameService netService = runManager.NetService;
        netService.RegisterMessageHandler<RelayRunResumeMessage>(OnSnapshotInRun);
        netService.RegisterMessageHandler<RelayRunResumeReadyMessage>(OnHostSnapshotReady);
        netService.RegisterMessageHandler<RelayRejoinPauseMessage>(OnPauseChanged);
        netService.RegisterMessageHandler<RelayResumeBaselineMessage>(OnResumeBaseline);
        RelayPeerInputResync.Attach();
    }

    private static void OnSnapshotInRun(RelayRunResumeMessage message, ulong senderId)
    {
        if (RunManager.Instance.NetService.Type != NetGameType.Client)
        {
            return;
        }
        // During initial restore the dedicated subscription consumes the message.
        // After the run is rebuilt this handler only validates unexpected duplicates.
        if (message.runStartTime <= 0)
        {
            return;
        }
    }

    private static void OnResumeBaseline(RelayResumeBaselineMessage message, ulong senderId)
    {
        if (RunManager.Instance.NetService.Type != NetGameType.Client)
        {
            return;
        }
        RelayStateRestorer.ApplySynchronizationBaseline(
            message.nextChecksumId,
            message.nextActionId,
            message.nextHookId);
        RelayStateRestorer.ReapplyRestoredTurnPhases();
        if (message.completePendingEndTurn)
        {
            RelayStateRestorer.CompletePendingEndTurnSignalIfReady();
        }
    }

    private static void SendHostSnapshot(NetHostGameService host, ulong peerId)
    {
        try
        {
            RunState? state = RunManager.Instance.DebugOnlyGetState();
            if (state == null)
            {
                SendFailure(host, peerId, "对局已经结束。");
                return;
            }

            List<RelayMonsterResumeState> monsters = new();
            int ordinal = 0;
            foreach (Creature creature in state.Players
                         .SelectMany(player =>
                             player.Creature.CombatState?.Creatures ??
                             Array.Empty<Creature>())
                         .Where(creature => creature.IsEnemy)
                         .Distinct())
            {
                if (creature.Monster?.MoveStateMachine is not { } machine)
                {
                    continue;
                }
                string nextMoveId = creature.Monster.NextMove.Id;
                if (string.IsNullOrWhiteSpace(nextMoveId))
                {
                    continue;
                }
                monsters.Add(new RelayMonsterResumeState
                {
                    playerId = 0,
                    monsterId = creature.Monster.Id.Entry,
                    ordinal = ordinal++,
                    nextMoveId = nextMoveId,
                    stateLog = machine.StateLog.Select(item => item.Id).ToList()
                });
            }

            CombatState? combat = CombatManager.Instance.DebugOnlyGetState();
            RelayTurnControlSnapshot turnControl =
                RelayStateRestorer.CaptureTurnControl();
            RelayMapVoteResync.Capture(
                out int mapGenerationCount,
                out MapLocation mapVoteSource,
                out List<RelayMapVoteState> mapVotes);
            RelayMapVoteResync.CaptureDrawingModes(
                state.Players.Select(player => player.NetId),
                out List<RelayMapDrawingModeState> mapDrawingModes);
            uint nextCombatCardId = 0;
            List<RelayCombatCardIdState> combatCardIds = new();
            string combatCardFingerprint = string.Empty;
            if (combat != null && CombatManager.Instance.IsInProgress)
            {
                (nextCombatCardId, combatCardIds, combatCardFingerprint) =
                    RelayStateRestorer.CaptureCombatCardState(state);
            }
            List<RelayPlayerRewardsResumeState> rewards =
                RelayRewardRestorer.CaptureActiveRewards();
            RelayRoomResumeState roomState =
                RelayStateRestorer.CaptureRoomState();
            RelayRunResumeMessage message = new()
            {
                runStartTime = RunManager.Instance.ToSave(null).StartTime,
                nextChecksumId = RunManager.Instance.ChecksumTracker.NextId,
                nextActionId = RunManager.Instance.ActionQueueSet.NextActionId,
                nextHookId = RunManager.Instance.ActionQueueSynchronizer.NextHookId,
                nextCombatCardId = nextCombatCardId,
                combatCardIds = combatCardIds,
                combatCardFingerprint = combatCardFingerprint,
                combatRound = combat?.RoundNumber ?? 0,
                currentSide = combat?.CurrentSide ?? CombatSide.Player,
                monsters = monsters,
                activePlayers = RunManager.Instance.RunLobby?.PlayerIds.ToList() ??
                    state.Players.Select(player => player.NetId).ToList(),
                readyToEndTurn = turnControl.ReadyToEndTurn,
                cannotUnEndTurn = turnControl.CannotUnEndTurn,
                readyToBeginEnemyTurn = turnControl.ReadyToBeginEnemyTurn,
                takingExtraTurn = turnControl.TakingExtraTurn,
                playerActionsDisabled = turnControl.PlayerActionsDisabled,
                endingPlayerTurnPhaseOne = turnControl.EndingPlayerTurnPhaseOne,
                endingPlayerTurnPhaseTwo = turnControl.EndingPlayerTurnPhaseTwo,
                enemyTurnStarted = turnControl.EnemyTurnStarted,
                turnControlFingerprint =
                    RelayTurnControlSnapshot.Fingerprint(turnControl),
                mapGenerationCount = mapGenerationCount,
                mapVoteSource = mapVoteSource,
                mapVotes = mapVotes,
                mapDrawingModes = mapDrawingModes,
                rewards = rewards,
                room = roomState
            };
            RelayLog.Info(
                $"重连快照：房间 {message.room.roomType}，指纹 {message.room.fingerprint}，回合 {message.combatRound}，阵营 {message.currentSide}，已结束 [{string.Join(",", message.readyToEndTurn)}]。");

            uint checksum = RunManager.Instance.ChecksumTracker.GenerateChecksum(
                "before rejoin restore",
                null).checksum;
            lock (Sync)
            {
                HostExpectedChecksums[peerId] = checksum;
                HostRoomFingerprints[peerId] = roomState.fingerprint;
            }
            host.SendMessage(message, peerId);
        }
        catch (Exception error)
        {
            RelayLog.Error($"生成中途恢复快照失败：{error}");
            SendFailure(host, peerId, error.Message);
        }
    }

    private static void SendFailure(
        NetHostGameService host,
        ulong peerId,
        string detail)
    {
        lock (Sync)
        {
            HostExpectedChecksums.Remove(peerId);
            HostRoomFingerprints.Remove(peerId);
            if (HostTimeouts.Remove(peerId, out CancellationTokenSource? timeout))
            {
                timeout.Cancel();
                timeout.Dispose();
            }
        }
        SendResumeStateIfIdle(host, "恢复失败，已取消等待");
        host.SendMessage(new RelayRunResumeReadyMessage
        {
            runStartTime = 0,
            success = false,
            checksum = 0,
            detail = detail
        }, peerId);
        try
        {
            host.DisconnectClient(peerId, NetError.TryAgainLater);
        }
        catch
        {
        }
    }

    private static void SendResumeStateIfIdle(
        NetHostGameService host,
        string reason,
        bool completePendingEndTurn = false)
    {
        bool idle;
        lock (Sync)
        {
            idle = HostTimeouts.Count == 0 && HostExpectedChecksums.Count == 0;
        }
        if (!idle)
        {
            return;
        }
        host.SendMessage(new RelayResumeBaselineMessage
        {
            nextChecksumId = RunManager.Instance.ChecksumTracker.NextId,
            nextActionId = RunManager.Instance.ActionQueueSet.NextActionId,
            nextHookId = RunManager.Instance.ActionQueueSynchronizer.NextHookId,
            completePendingEndTurn = completePendingEndTurn
        });
        host.SendMessage(new RelayRejoinPauseMessage
        {
            paused = false,
            reason = reason
        });
        RelayRejoinPause.Reset();
    }

    private static async Task TimeoutHostRecoveryAsync(
        NetHostGameService host,
        ulong peerId,
        CancellationTokenSource timeout)
    {
        try
        {
            await Task.Delay(TimeSpan.FromSeconds(20), timeout.Token);
        }
        catch (OperationCanceledException)
        {
            return;
        }

        try
        {
            Callable.From(() =>
            {
                lock (Sync)
                {
                    if (!HostTimeouts.Remove(peerId))
                    {
                        return;
                    }
                    HostExpectedChecksums.Remove(peerId);
                    HostRoomFingerprints.Remove(peerId);
                }
                RelayLog.Warn($"玩家 {peerId} 中途恢复超时。");
                SendResumeStateIfIdle(host, "掉线玩家恢复超时");
                try
                {
                    host.DisconnectClient(peerId, NetError.Timeout);
                }
                catch
                {
                }
            }).CallDeferred();
        }
        catch
        {
        }
    }
}

internal static class RelayRejoinPause
{
    private static readonly object Sync = new();
    private static bool _owned;
    private static bool _applied;
    private static bool _wasPaused;

    public static void Set(bool paused)
    {
        lock (Sync)
        {
            if (paused)
            {
                if (!_owned)
                {
                    _owned = true;
                }
                TryApplyPauseLocked();
            }
            else if (_owned)
            {
                if (_applied && !_wasPaused)
                {
                    TrySetPausedLocked(false);
                }
                _owned = false;
                _applied = false;
                _wasPaused = false;
            }
        }

        try
        {
            Callable.From(() =>
            {
                NGame? game = NGame.Instance;
                if (game == null || !GodotObject.IsInstanceValid(game))
                {
                    return;
                }
                game.TimeoutOverlay.ProcessMode = Node.ProcessModeEnum.Always;
                game.TimeoutOverlay.Visible = paused;
            }).CallDeferred();
        }
        catch
        {
        }
    }

    public static void ApplyPendingPause()
    {
        lock (Sync)
        {
            if (_owned)
            {
                TryApplyPauseLocked();
            }
        }
    }

    public static void Reset() => Set(false);

    private static void TryApplyPauseLocked()
    {
        if (_applied)
        {
            return;
        }
        try
        {
            RunManager runManager = RunManager.Instance;
            if (runManager.ActionExecutor == null)
            {
                return;
            }
            _wasPaused = runManager.ActionExecutor.IsPaused;
            runManager.ActionExecutor.Pause();
            _applied = true;
        }
        catch
        {
            // A rejoin can receive the pause message before the rebuilt run has
            // installed its action executor. AttachRunHandlers retries it.
        }
    }

    private static void TrySetPausedLocked(bool paused)
    {
        try
        {
            RunManager runManager = RunManager.Instance;
            if (runManager.ActionExecutor == null)
            {
                return;
            }
            if (paused)
            {
                runManager.ActionExecutor.Pause();
            }
            else
            {
                runManager.ActionExecutor.Unpause();
            }
        }
        catch
        {
        }
    }
}

internal static class RelayRejoinCoordinatorPatches
{
    [HarmonyPatch(typeof(RunManager), "InitializeShared")]
    private static class AttachRunHandlersPatch
    {
        private static void Postfix(RunManager __instance)
        {
            RelayRejoinCoordinator.AttachRunHandlers(__instance);
        }
    }

    [HarmonyPatch(
        typeof(CombatManager),
        nameof(CombatManager.SetReadyToBeginEnemyTurn))]
    private static class CompleteOfflineReadySignalPatch
    {
        private static void Postfix()
        {
            if (RelayRejoinPolicy.Enabled)
            {
                RelayRejoinCoordinator.RetryOfflineReadySignals();
            }
        }
    }

    [HarmonyPatch(typeof(RunLobby), "HandleClientRejoinRequestMessage")]
    private static class HostRejoinRequestedPatch
    {
        private static void Prefix(RunLobby __instance, ulong senderId)
        {
            if (!RelayRejoinPolicy.Enabled)
            {
                return;
            }
            __instance.Players.RemoveAll(player => player.id == senderId);
        }

        private static void Postfix(ulong senderId)
        {
            if (RelayRejoinPolicy.Enabled)
            {
                RelayRejoinCoordinator.BeginHostResume(senderId);
            }
        }
    }
}
