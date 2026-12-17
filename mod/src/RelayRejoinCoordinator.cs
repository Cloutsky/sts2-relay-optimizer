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
    private static readonly Dictionary<ulong, HostRecovery> HostRecoveries = new();
    private static readonly HashSet<ulong> PeerRecoveryRequests = new();
    private static readonly HashSet<ulong> OfflinePlayers = new();
    private static INetGameService? _boundService;
    private static RunState? _boundRun;
    private static int _fillingOfflineReadySignals;

    private sealed class HostRecovery(NetHostGameService host, RunState run)
    {
        public NetHostGameService Host { get; } = host;
        public RunState Run { get; } = run;
        public CancellationTokenSource Timeout { get; } = new();
        public ExpectedSnapshot? Snapshot { get; set; }
    }

    private sealed record ExpectedSnapshot(long RunStartTime, uint Checksum, string RoomFingerprint);

    public static RelayRunResumeSubscription PrepareClient(INetGameService netService) =>
        new(netService);

    public static bool TryRegisterHostRecoveryRequest(ulong peerId)
    {
        lock (Sync)
        {
            return PeerRecoveryRequests.Add(peerId);
        }
    }

    public static void BeginHostResume(ulong peerId)
    {
        if (!RelayRejoinPolicy.Enabled ||
            RunManager.Instance.NetService is not NetHostGameService host ||
            !host.IsConnected ||
            RunManager.Instance.DebugOnlyGetState() is not { } run)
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
        HostRecovery attempt = new(host, run);
        lock (Sync)
        {
            HostRecoveries.Add(peerId, attempt);
            _ = TimeoutHostRecoveryAsync(peerId, attempt);
        }
        host.SendMessage(new RelayRejoinPauseMessage
        {
            paused = true,
            reason = "正在恢复掉线玩家的对局状态"
        });
        Callable.From(() => SendHostSnapshot(peerId, attempt)).CallDeferred();
    }

    public static void OnHostSnapshotReady(RelayRunResumeReadyMessage message, ulong senderId)
    {
        HostRecovery attempt;
        ExpectedSnapshot snapshot;
        lock (Sync)
        {
            if (!HostRecoveries.TryGetValue(senderId, out HostRecovery? current) ||
                !IsCurrentRun(current) ||
                current.Snapshot is not { } sent ||
                message.runStartTime != sent.RunStartTime)
            {
                return;
            }
            attempt = current;
            snapshot = sent;
        }

        NetHostGameService host = attempt.Host;
        bool checksumMatches = message.checksum == snapshot.Checksum;
        bool roomFingerprintMatches = string.Equals(
            message.roomStateFingerprint,
            snapshot.RoomFingerprint,
            StringComparison.Ordinal);
        string currentTurnControlFingerprint =
            RelayTurnControlSnapshot.Fingerprint(
                RelayStateRestorer.CaptureTurnControl());
        string currentRoomFingerprint =
            RelayStateRestorer.CaptureRoomState().fingerprint;
        bool currentRoomMatches = string.Equals(
            currentRoomFingerprint,
            snapshot.RoomFingerprint,
            StringComparison.Ordinal);
        bool turnControlMatches = string.Equals(
            message.turnControlFingerprint,
            currentTurnControlFingerprint,
            StringComparison.Ordinal);
        if (!TryFinishHostRecovery(senderId, attempt))
        {
            return;
        }
        bool successful = message.success &&
            checksumMatches &&
            roomFingerprintMatches &&
            currentRoomMatches &&
            turnControlMatches;
        if (!successful)
        {
            RelayLog.Warn(
                $"玩家 {senderId} 中途恢复校验失败（RunStartTime={snapshot.RunStartTime}）：" +
                $"{message.detail}；ready={message.success}，checksum={checksumMatches}，" +
                $"客户端房间指纹={roomFingerprintMatches}，房主房间指纹={currentRoomMatches}，" +
                $"回合控制指纹={turnControlMatches}。");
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

    public static void ResetHostPeerRecovery(ulong peerId)
    {
        HostRecovery? attempt;
        lock (Sync)
        {
            PeerRecoveryRequests.Remove(peerId);
            if (!HostRecoveries.Remove(peerId, out attempt))
            {
                return;
            }
            CancelTimeout(attempt);
        }
        if (!IsCurrentRun(attempt))
        {
            return;
        }

        RelayLog.Info($"玩家 {peerId} 的数据连接在恢复完成前结束，已结束本次恢复。");
        SendResumeStateIfIdle(attempt.Host, "正在恢复的玩家连接已结束");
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
        INetGameService netService = runManager.NetService;
        RunState? run = runManager.DebugOnlyGetState();
        if (ReferenceEquals(_boundService, netService) && ReferenceEquals(_boundRun, run))
        {
            return;
        }
        DetachRunHandlers();
        if (!RelayConfig.ReconnectEnabled)
        {
            return;
        }
        RelayRejoinPause.ApplyPendingPause();
        netService.RegisterMessageHandler<RelayRunResumeReadyMessage>(OnHostSnapshotReady);
        netService.RegisterMessageHandler<RelayRejoinPauseMessage>(OnPauseChanged);
        netService.RegisterMessageHandler<RelayResumeBaselineMessage>(OnResumeBaseline);
        RelayPeerInputResync.Attach();
        _boundService = netService;
        _boundRun = run;
    }

    public static void DetachRunHandlers()
    {
        if (_boundService is { } netService)
        {
            netService.UnregisterMessageHandler<RelayRunResumeReadyMessage>(OnHostSnapshotReady);
            netService.UnregisterMessageHandler<RelayRejoinPauseMessage>(OnPauseChanged);
            netService.UnregisterMessageHandler<RelayResumeBaselineMessage>(OnResumeBaseline);
            RelayPeerInputResync.Detach(netService);
            _boundService = null;
            _boundRun = null;
        }
        lock (Sync)
        {
            foreach (HostRecovery attempt in HostRecoveries.Values)
            {
                CancelTimeout(attempt);
            }
            HostRecoveries.Clear();
            PeerRecoveryRequests.Clear();
            OfflinePlayers.Clear();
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

    private static void SendHostSnapshot(ulong peerId, HostRecovery attempt)
    {
        lock (Sync)
        {
            if (!OwnsHostRecovery(peerId, attempt))
            {
                return;
            }
        }

        try
        {
            RunState state = attempt.Run;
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
                    RelayStateRestorer.CaptureCombatCardState(state.Players);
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
                if (!OwnsHostRecovery(peerId, attempt))
                {
                    return;
                }
                attempt.Snapshot = new ExpectedSnapshot(
                    message.runStartTime, checksum, roomState.fingerprint);
            }
            attempt.Host.SendMessage(message, peerId);
        }
        catch (Exception error)
        {
            RelayLog.Error($"生成中途恢复快照失败：{error}");
            SendFailure(peerId, attempt, error.Message);
        }
    }

    private static void SendFailure(
        ulong peerId,
        HostRecovery attempt,
        string detail)
    {
        if (!TryFinishHostRecovery(peerId, attempt))
        {
            return;
        }
        NetHostGameService host = attempt.Host;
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
            idle = HostRecoveries.Count == 0;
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

    private static bool IsCurrentRun(HostRecovery attempt) =>
        ReferenceEquals(RunManager.Instance.DebugOnlyGetState(), attempt.Run) &&
        ReferenceEquals(RunManager.Instance.NetService, attempt.Host);

    private static bool OwnsHostRecovery(ulong peerId, HostRecovery attempt) =>
        HostRecoveries.TryGetValue(peerId, out HostRecovery? current) &&
        ReferenceEquals(current, attempt) &&
        IsCurrentRun(attempt);

    private static bool TryFinishHostRecovery(ulong peerId, HostRecovery attempt)
    {
        lock (Sync)
        {
            if (!OwnsHostRecovery(peerId, attempt))
            {
                return false;
            }
            HostRecoveries.Remove(peerId);
            CancelTimeout(attempt);
            return true;
        }
    }

    private static void CancelTimeout(HostRecovery attempt)
    {
        attempt.Timeout.Cancel();
        attempt.Timeout.Dispose();
    }

    private static async Task TimeoutHostRecoveryAsync(ulong peerId, HostRecovery attempt)
    {
        try
        {
            await Task.Delay(TimeSpan.FromSeconds(20), attempt.Timeout.Token);
        }
        catch (OperationCanceledException)
        {
            return;
        }

        try
        {
            Callable.From(() =>
            {
                if (!TryFinishHostRecovery(peerId, attempt))
                {
                    return;
                }
                NetHostGameService host = attempt.Host;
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
    private static ActionExecutor? _executor;
    private static bool _resumeExecutor;

    public static bool IsActive
    {
        get
        {
            lock (Sync)
            {
                return _owned;
            }
        }
    }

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
                if (_resumeExecutor &&
                    _executor is { } executor &&
                    ReferenceEquals(executor, RunManager.Instance.ActionExecutor))
                {
                    executor.Unpause();
                }
                _owned = false;
                _executor = null;
                _resumeExecutor = false;
            }
            else
            {
                return;
            }
        }

        RelayNetworkPause.ScheduleApply();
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
        if (RunManager.Instance.ActionExecutor is not { } executor)
        {
            // The pause can arrive before the client has rebuilt its Run.
            return;
        }

        if (!ReferenceEquals(_executor, executor))
        {
            _executor = executor;
            _resumeExecutor = !executor.IsPaused;
        }
        if (!executor.IsPaused)
        {
            executor.Pause();
        }
    }

    public static void ResumeRestoredPlayPhase()
    {
        lock (Sync)
        {
            if (_owned)
            {
                TryApplyPauseLocked();
                _resumeExecutor = true;
            }
            else
            {
                RunManager.Instance.ActionExecutor.Unpause();
            }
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

    [HarmonyPatch(typeof(RunManager), "CleanUp")]
    private static class DetachRunHandlersPatch
    {
        private static void Prefix(RunManager __instance)
        {
            RelayRejoinLocationCompatibility.Disarm(__instance.RunLocationTargetedBuffer);
            RelayRejoinCoordinator.DetachRunHandlers();
            RelayRejoinPause.Reset();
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
        private static bool Prefix(RunLobby __instance, ulong senderId, out bool __state)
        {
            __state = false;
            if (!RelayRejoinPolicy.Enabled)
            {
                return true;
            }
            if (!RelayRejoinCoordinator.TryRegisterHostRecoveryRequest(senderId))
            {
                return false;
            }
            __state = true;
            __instance.Players.RemoveAll(player => player.id == senderId);
            return true;
        }

        private static void Postfix(ulong senderId, bool __state)
        {
            if (__state)
            {
                RelayRejoinCoordinator.BeginHostResume(senderId);
            }
        }
    }
}
