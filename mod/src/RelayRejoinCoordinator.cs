using Godot;
using HarmonyLib;
using MegaCrit.Sts2.Core.Combat;
using MegaCrit.Sts2.Core.Entities.Creatures;
using MegaCrit.Sts2.Core.Entities.Multiplayer;
using MegaCrit.Sts2.Core.Entities.Players;
using MegaCrit.Sts2.Core.GameActions;
using MegaCrit.Sts2.Core.Helpers;
using MegaCrit.Sts2.Core.Multiplayer;
using MegaCrit.Sts2.Core.Multiplayer.Game;
using MegaCrit.Sts2.Core.Multiplayer.Game.Lobby;
using MegaCrit.Sts2.Core.Multiplayer.Messages.Lobby;
using MegaCrit.Sts2.Core.Nodes;
using MegaCrit.Sts2.Core.Rooms;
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
    private static readonly Dictionary<ulong, DeferredRejoin> DeferredRejoins = new();
    private static readonly HashSet<ulong> OfflinePlayers = new();
    private static INetGameService? _boundService;
    private static RunState? _boundRun;
    private static int _fillingOfflineReadySignals;

    private sealed class HostRecovery(
        NetHostGameService host, RunState run, RelayMapResumeMode mapMode, bool supportsMapResume, bool supportsActChangeResume)
    {
        public NetHostGameService Host { get; } = host;
        public RunState Run { get; } = run;
        public RelayMapResumeMode MapMode { get; } = mapMode;
        public bool SupportsMapResume { get; } = supportsMapResume;
        public bool SupportsActChangeResume { get; } = supportsActChangeResume;
        public CancellationTokenSource Timeout { get; } = new();
        public ExpectedSnapshot? Snapshot { get; set; }
    }

    private sealed record ExpectedSnapshot(long RunStartTime, uint Checksum, string RoomFingerprint);
    private sealed record DeferredRejoin(RunLobby Lobby, NetHostGameService Host, RunState Run);

    public static RelayRunResumeSubscription PrepareClient(INetGameService netService) =>
        new(netService);

    internal static bool RecoveryInFlight
    {
        // PeerRecoveryRequests also retains completed requests until the next connection.
        get { lock (Sync) return HostRecoveries.Count != 0 || DeferredRejoins.Count != 0; }
    }

    public static bool TryRegisterHostRecoveryRequest(ulong peerId)
    {
        lock (Sync)
        {
            return PeerRecoveryRequests.Add(peerId);
        }
    }

    internal static bool DeferHostRequest(RunLobby lobby, NetHostGameService host, RunState run, ulong peerId,
        bool supportsMap, ClientRejoinRequestMessage message)
    {
        if (NGame.Instance is not { } game || !game.IsInsideTree()) return false;
        DeferredRejoin request = new(lobby, host, run);
        lock (Sync) DeferredRejoins.Add(peerId, request);
        _ = TaskHelper.RunSafely(WaitForStableBoundaryAsync(game.GetTree(), peerId, request, supportsMap, message));
        return true;
    }

    private static async Task WaitForStableBoundaryAsync(SceneTree tree, ulong peerId, DeferredRejoin request,
        bool supportsMap, ClientRejoinRequestMessage message)
    {
        long started = System.Diagnostics.Stopwatch.GetTimestamp();
        try
        {
            while (true)
            {
                await tree.ToSignal(tree.CreateTimer(0.2), SceneTreeTimer.SignalName.Timeout);
                if (!OwnsDeferredRejoin(peerId, request)) return;

                RelayRecoverySupport support = RelayRecoverySupportEvaluator.Evaluate(supportsMap);
                if (!support.Supported && RelayRecoverySupportEvaluator.CanWaitForStableBoundary(support) &&
                    System.Diagnostics.Stopwatch.GetElapsedTime(started) < TimeSpan.FromSeconds(12))
                    continue;

                if (support.Supported)
                {
                    lock (Sync)
                    {
                        DeferredRejoins.Remove(peerId);
                        PeerRecoveryRequests.Remove(peerId);
                    }
                    AccessTools.Method(typeof(RunLobby), "HandleClientRejoinRequestMessage").Invoke(request.Lobby, [message, peerId]);
                }
                else
                {
                    RejectRecovery(request.Host, peerId, support.Reason);
                }
                return;
            }
        }
        catch (Exception error)
        {
            if (OwnsDeferredRejoin(peerId, request))
                RejectRecovery(request.Host, peerId, RelayText.Get("recovery.room_unstable"));
            RelayLog.Warn($"等待可恢复的游戏状态失败：{error.GetBaseException().Message}");
        }
        finally
        {
            lock (Sync)
            {
                if (DeferredRejoins.TryGetValue(peerId, out var current) && ReferenceEquals(current, request))
                    DeferredRejoins.Remove(peerId);
            }
        }
    }

    private static bool OwnsDeferredRejoin(ulong peerId, DeferredRejoin request)
    {
        lock (Sync)
        {
            if (!DeferredRejoins.TryGetValue(peerId, out var current) || !ReferenceEquals(current, request))
                return false;
        }
        RunManager manager = RunManager.Instance;
        return manager.RunLobby == request.Lobby && manager.DebugOnlyGetState() == request.Run &&
            manager.NetService == request.Host && request.Host.IsConnected &&
            request.Host.ConnectedPeers.Any(peer => peer.peerId == peerId);
    }

    public static void BeginHostResume(ulong peerId)
    {
        if (!RelayRoomFeatures.CanRecoverRun ||
            RunManager.Instance.NetService is not NetHostGameService host ||
            !host.IsConnected ||
            RunManager.Instance.DebugOnlyGetState() is not { } run)
        {
            return;
        }

        List<string>? peerFeatures = host.GetVersionInfoForPeer(peerId)?.otherMods;
        bool supportsMapResume = peerFeatures?.Contains(RelayMapVoteResync.ResumeCapability, StringComparer.Ordinal) == true;
        bool supportsActChangeResume = peerFeatures?.Contains(RelayActChangeResync.ResumeCapability, StringComparer.Ordinal) == true;
        RelayRecoverySupport support = RelayRecoverySupportEvaluator.Evaluate(supportsMapResume);
        if (support.Supported && RelayPendingCardReward.Capture() is { } pendingChoice &&
            (RelayPendingCardReward.NeedsParallelSupport(pendingChoice) &&
             peerFeatures?.Contains(RelayPendingCardReward.ParallelCapability, StringComparer.Ordinal) != true ||
             RelayPendingCardReward.NeedsAcquiredRelicSupport(pendingChoice) &&
             peerFeatures?.Contains(RelayPendingCardReward.AcquiredRelicCapability, StringComparer.Ordinal) != true ||
             RelayPendingCardReward.NeedsExactSlotsSupport(pendingChoice) &&
             peerFeatures?.Contains(RelayRewardRestorer.SlotsCapability, StringComparer.Ordinal) != true ||
             pendingChoice.Groups != null &&
             peerFeatures?.Contains(RelayPendingCardReward.RewardGroupsCapability, StringComparer.Ordinal) != true ||
             RelayPendingCardReward.NeedsProgressSupport(pendingChoice) &&
             peerFeatures?.Contains(RelayPendingCardReward.ProgressCapability, StringComparer.Ordinal) != true))
        {
            support = new RelayRecoverySupport(false, RelayText.Get("recovery.sync_pending"));
        }
        if (support.Supported && !supportsActChangeResume && RelayActChangeResync.Capture(run) != null)
        {
            support = new RelayRecoverySupport(false, RelayText.Get("recovery.act_change_version"), "recovery.act_change_version");
        }
        if (support.Supported && RelayPendingDeckChoice.Capture() is { } deckChoice &&
            (deckChoice.PlayerId != peerId || peerFeatures?.Contains(RelayPendingDeckChoice.Capability, StringComparer.Ordinal) != true ||
             deckChoice.Relic != null && peerFeatures?.Contains(RelayPendingDeckChoice.ShopRelicCapability, StringComparer.Ordinal) != true ||
             deckChoice.Relic?.Offer != null && peerFeatures?.Contains(RelayPendingDeckChoice.ShopRelicOfferCapability, StringComparer.Ordinal) != true ||
             deckChoice.Operation == RelayPendingDeckChoice.Kind.Smith && host.ConnectedPeers.Any(peer =>
                 peer.readyForBroadcasting &&
                 peer.versionInfo.otherMods?.Contains(RelayPendingDeckChoice.Capability, StringComparer.Ordinal) != true)))
        {
            support = new RelayRecoverySupport(false, RelayText.Get("recovery.sync_pending"));
        }
        if (support.Supported && RelayPendingEventChoice.Capture() is { } eventChoices &&
            (eventChoices.All(choice => choice.PlayerId != peerId) ||
             peerFeatures?.Contains(RelayPendingEventChoice.Capability, StringComparer.Ordinal) != true ||
             eventChoices.Any(choice => choice.Relic != null || choice.Offers != null) &&
             peerFeatures?.Contains(RelayPendingEventChoice.RelicCapability, StringComparer.Ordinal) != true))
        {
            support = new RelayRecoverySupport(false, RelayText.Get("recovery.sync_pending"));
        }
        if (support.Supported && RelayEventRewardOffer.Capture() is { } offers &&
            (peerFeatures?.Contains(RelayEventRewardOffer.Capability, StringComparer.Ordinal) != true ||
             RelayEventRewardOffer.NeedsChoiceSupport(offers) &&
             peerFeatures?.Contains(RelayEventRewardOffer.ChoiceCapability, StringComparer.Ordinal) != true))
        {
            support = new RelayRecoverySupport(false, RelayText.Get("recovery.event_page_version"));
        }
        if (!support.Supported)
        {
            RejectRecovery(host, peerId, support.Reason);
            return;
        }

        RelayRejoinPause.Set(true);
        HostRecovery attempt = new(host, run, support.MapMode, supportsMapResume, supportsActChangeResume);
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

    internal static void RejectRecovery(NetHostGameService host, ulong peerId, string reason)
    {
        RelayLog.Warn($"拒绝中途恢复：{reason}");
        host.SendMessage(new RelayRunResumeReadyMessage
        {
            success = false,
            detail = reason
        }, peerId);
        try
        {
            host.DisconnectClient(peerId, NetError.TryAgainLater);
        }
        catch
        {
        }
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
        string currentTurnControlFingerprint = RelayStateRestorer.GetRecoveryTurnControlFingerprint(attempt.MapMode);
        string currentRoomFingerprint = CaptureExpectedRoomFingerprint(attempt);
        bool currentRoomMatches =
            (attempt.MapMode == RelayMapResumeMode.None ||
             RelayRecoverySupportEvaluator.Evaluate().MapMode == attempt.MapMode) &&
            string.Equals(currentRoomFingerprint, snapshot.RoomFingerprint, StringComparison.Ordinal);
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
        RelayPendingCardReward.EnableHostContinuation(senderId);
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
            DeferredRejoins.Remove(peerId);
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
        RelayRoomFeatures.Seal(netService);
        if (!RelayRoomFeatures.ListenForRecovery(netService))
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
            DeferredRejoins.Clear();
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
            RelayRecoverySupport support = RelayRecoverySupportEvaluator.Evaluate(attempt.SupportsMapResume);
            if (!support.Supported || support.MapMode != attempt.MapMode)
            {
                SendFailure(peerId, attempt, support.Supported ? RelayText.Get("recovery.room_unstable") : support.Reason);
                return;
            }
            RunState state = attempt.Run;
            RelayActChangeResumeState? actChange = RelayActChangeResync.Capture(state);
            if (actChange != null && !attempt.SupportsActChangeResume)
            {
                SendFailure(peerId, attempt, RelayText.Get("recovery.act_change_version"));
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
                    RelayStateRestorer.CaptureCombatCardState(state.Players);
            }
            List<RelayPlayerRewardsResumeState> rewards =
                RelayRewardRestorer.CaptureActiveRewards();
            RelayRoomResumeState roomState =
                RelayStateRestorer.CaptureRoomState(attempt.MapMode == RelayMapResumeMode.CompletedRoom);
            if (string.IsNullOrEmpty(roomState.fingerprint))
            {
                throw new InvalidDataException(RelayText.Get("recovery.room_unstable"));
            }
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
                turnControlFingerprint = attempt.MapMode == RelayMapResumeMode.None
                    ? RelayTurnControlSnapshot.Fingerprint(turnControl) : string.Empty,
                mapGenerationCount = mapGenerationCount,
                mapVoteSource = mapVoteSource,
                mapVotes = mapVotes,
                mapDrawingModes = mapDrawingModes,
                rewards = rewards,
                room = roomState,
                mapResumeMode = attempt.MapMode,
                actChange = actChange
            };
            RelayLog.Info(
                $"重连快照：房间 {message.room.roomType}，指纹 {message.room.fingerprint}，回合 {message.combatRound}，阵营 {message.currentSide}，已结束 [{string.Join(",", message.readyToEndTurn)}]。");

            uint checksum = RelayStateRestorer.GetRecoveryChecksum("before rejoin restore", message);
            string roomFingerprint = attempt.MapMode == RelayMapResumeMode.None ? roomState.fingerprint
                : RelayMapVoteResync.CaptureSelectionFingerprint(roomState.fingerprint);
            roomFingerprint = RelayActChangeResync.IncludeFingerprint(roomFingerprint, actChange);
            lock (Sync)
            {
                if (!OwnsHostRecovery(peerId, attempt))
                {
                    return;
                }
                attempt.Snapshot = new ExpectedSnapshot(
                    message.runStartTime, checksum, roomFingerprint);
            }
            attempt.Host.SendMessage(message, peerId);
        }
        catch (Exception error)
        {
            RelayLog.Error($"生成中途恢复快照失败：{error}");
            SendFailure(peerId, attempt, error.Message);
        }
    }

    private static string CaptureExpectedRoomFingerprint(HostRecovery attempt)
    {
        string fingerprint = RelayStateRestorer.CaptureRoomState(attempt.MapMode == RelayMapResumeMode.CompletedRoom).fingerprint;
        if (attempt.MapMode != RelayMapResumeMode.None)
        {
            fingerprint = RelayMapVoteResync.CaptureSelectionFingerprint(fingerprint);
        }
        return RelayActChangeResync.IncludeFingerprint(fingerprint, RelayActChangeResync.Capture(attempt.Run));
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

    public static void ResumeRestoredActions()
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
            RelayRoomFeatures.Clear(__instance.NetService);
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
            if (RelayRoomFeatures.CanRecoverRun)
            {
                RelayRejoinCoordinator.RetryOfflineReadySignals();
            }
        }
    }

    [HarmonyPatch(typeof(RunLobby), "HandleClientRejoinRequestMessage")]
    private static class HostRejoinRequestedPatch
    {
        private static bool Prefix(RunLobby __instance, ClientRejoinRequestMessage message, ulong senderId, out bool __state)
        {
            __state = false;
            if (RunManager.Instance.RunLobby != __instance || !RelayRoomFeatures.CanRecoverRun)
            {
                return true;
            }
            if (!RelayRejoinCoordinator.TryRegisterHostRecoveryRequest(senderId))
            {
                return false;
            }
            RunManager manager = RunManager.Instance;
            if (manager.DebugOnlyGetState() is { } run && manager.NetService is NetHostGameService host &&
                run.GetPlayer(senderId) != null)
            {
                List<string>? features = host.GetVersionInfoForPeer(senderId)?.otherMods;
                bool supportsMap = features?.Contains(RelayMapVoteResync.ResumeCapability, StringComparer.Ordinal) == true;
                RelayRecoverySupport support = RelayRecoverySupportEvaluator.Evaluate(supportsMap);
                if (!support.Supported)
                {
                    if (!RelayRecoverySupportEvaluator.CanWaitForStableBoundary(support) ||
                        !RelayRejoinCoordinator.DeferHostRequest(__instance, host, run, senderId, supportsMap, message))
                        RelayRejoinCoordinator.RejectRecovery(host, senderId, support.Reason);
                    return false;
                }
                if (MissingRecoveryCapability(run, senderId, features) is { } reason)
                {
                    RelayRejoinCoordinator.RejectRecovery(host, senderId, RelayText.Get(reason));
                    return false;
                }
            }
            __state = true;
            RelayRunningJoinPatches.ResetRoomSnapshotFailure();
            __instance.Players.RemoveAll(player => player.id == senderId);
            return true;
        }

        private static string? MissingRecoveryCapability(RunState run, ulong senderId, List<string>? features)
        {
            bool Supports(string feature) => features?.Contains(feature, StringComparer.Ordinal) == true;
            return run.CurrentRoom switch
            {
                CombatRoom { ParentEventId: not null } when !Supports(RelayEventCombatResync.Capability) =>
                    "recovery.event_combat_version",
                CombatRoom when RelayRewardRestorer.NeedsSlots(run) && !Supports(RelayRewardRestorer.SlotsCapability) =>
                    "recovery.sync_pending",
                CombatRoom when RelayPendingCardReward.Capture() is { } pendingReward &&
                    (!Supports(RelayPendingCardReward.Capability) ||
                     RelayPendingCardReward.NeedsParallelSupport(pendingReward) && !Supports(RelayPendingCardReward.ParallelCapability) ||
                     RelayPendingCardReward.NeedsExactSlotsSupport(pendingReward) && !Supports(RelayRewardRestorer.SlotsCapability) ||
                     RelayPendingCardReward.NeedsAcquiredRelicSupport(pendingReward) && !Supports(RelayPendingCardReward.AcquiredRelicCapability)) =>
                    "recovery.sync_pending",
                EventRoom special when RelaySpecialEventResync.Supports(special.CanonicalEvent.GetType()) &&
                    !Supports(RelaySpecialEventResync.Capability) &&
                    RelayMapVoteResync.GetResumeMode(run) != RelayMapResumeMode.CompletedRoom =>
                    "recovery.event_page_version",
                EventRoom when RelayPendingEventChoice.Capture() is { } choices &&
                    (!Supports(RelayPendingEventChoice.Capability) || choices.All(choice => choice.PlayerId != senderId) ||
                     choices.Any(choice => choice.Relic != null || choice.Offers != null) && !Supports(RelayPendingEventChoice.RelicCapability)) =>
                    "recovery.sync_pending",
                EventRoom when RelayEventRewardOffer.Capture() is { } offers &&
                    (!Supports(RelayEventRewardOffer.Capability) ||
                     RelayEventRewardOffer.NeedsChoiceSupport(offers) && !Supports(RelayEventRewardOffer.ChoiceCapability)) =>
                    "recovery.event_page_version",
                EventRoom when RelayCrystalSphereRecovery.Capture() != null &&
                    (!Supports(RelayCrystalSphereRecovery.Capability) || !Supports(RelayEventPageResync.Capability)) =>
                    "recovery.event_page_version",
                EventRoom when !Supports(RelayEventPageResync.Capability) && RelayEventPageResync.NeedsSnapshot() &&
                    RelayMapVoteResync.GetResumeMode(run) != RelayMapResumeMode.CompletedRoom =>
                    "recovery.event_page_version",
                MerchantRoom when run.GameMode == GameMode.Blitz && !Supports(RelayBlitzShopResync.Capability) =>
                    "recovery.blitz_shop_version",
                MerchantRoom or RestSiteRoom when RelayPendingDeckChoice.Capture() is { } deckChoice &&
                    (!Supports(RelayPendingDeckChoice.Capability) ||
                     deckChoice.Relic != null && !Supports(RelayPendingDeckChoice.ShopRelicCapability) ||
                     deckChoice.Relic?.Offer != null && !Supports(RelayPendingDeckChoice.ShopRelicOfferCapability)) => "recovery.sync_pending",
                TreasureRoom when !Supports(RelaySettledTreasureResync.Capability) &&
                    RelaySettledTreasureResync.HasSettledPresentation() &&
                    !(Supports(RelayMapVoteResync.ResumeCapability) &&
                      RelayMapVoteResync.GetResumeMode(run) == RelayMapResumeMode.CompletedRoom) =>
                    "recovery.treasure_settled_version",
                _ => null
            };
        }

        private static void Postfix(ulong senderId, bool __state)
        {
            if (!__state) return;
            if (RelayRunningJoinPatches.RoomSnapshotFailed && RunManager.Instance.NetService is NetHostGameService host)
            {
                RelayRejoinCoordinator.RejectRecovery(host, senderId, RelayText.Get("recovery.room_unstable"));
                return;
            }
            RelayRejoinCoordinator.BeginHostResume(senderId);
        }
    }
}
