using System.Reflection;
using System.Runtime.CompilerServices;
using System.Text;
using System.Collections;
using Godot;
using HarmonyLib;
using MegaCrit.Sts2.Core.Combat;
using MegaCrit.Sts2.Core.Context;
using MegaCrit.Sts2.Core.Entities.Cards;
using MegaCrit.Sts2.Core.Entities.Creatures;
using MegaCrit.Sts2.Core.Entities.FoolArrows;
using MegaCrit.Sts2.Core.Entities.Merchant;
using MegaCrit.Sts2.Core.Entities.Multiplayer;
using MegaCrit.Sts2.Core.Entities.Orbs;
using MegaCrit.Sts2.Core.Entities.Players;
using MegaCrit.Sts2.Core.Entities.RestSite;
using MegaCrit.Sts2.Core.Events;
using MegaCrit.Sts2.Core.GameActions.Multiplayer;
using MegaCrit.Sts2.Core.Models;
using MegaCrit.Sts2.Core.Multiplayer.Game;
using MegaCrit.Sts2.Core.Multiplayer.Serialization;
using MegaCrit.Sts2.Core.MonsterMoves.MonsterMoveStateMachine;
using MegaCrit.Sts2.Core.Nodes.Cards;
using MegaCrit.Sts2.Core.Nodes.Cards.Holders;
using MegaCrit.Sts2.Core.Nodes.Combat;
using MegaCrit.Sts2.Core.Nodes;
using MegaCrit.Sts2.Core.Nodes.Rooms;
using MegaCrit.Sts2.Core.Rooms;
using MegaCrit.Sts2.Core.Runs;
using MegaCrit.Sts2.Core.Saves.Runs;

namespace Sts2RelayOptimizer;

internal static class RelayStateRestorer
{
    private static readonly object RoomSync = new();
    private static readonly ConditionalWeakTable<CombatState, List<RelayPlayerTurnPhase>>
        RestoredPhases = new();
    private static RelayRoomResumeState? _pendingRoomState;
    private static int _roomPostLoadRestored;

    private static readonly MethodInfo? TurnNumberSetter =
        typeof(PlayerCombatState).GetProperty(
            nameof(PlayerCombatState.TurnNumber))?.GetSetMethod(nonPublic: true);

    private static readonly MethodInfo? ChecksumIdSetter =
        typeof(MegaCrit.Sts2.Core.Multiplayer.Game.ChecksumTracker)
            .GetProperty("NextId")?.GetSetMethod(nonPublic: true);

    private static readonly FieldInfo? PerformedFirstMoveField =
        AccessTools.Field(
            typeof(MonsterMoveStateMachine),
            "_performedFirstMove");

    private static readonly MethodInfo? EndTurnStartedMethod =
        AccessTools.Method(typeof(NEndTurnButton), "OnTurnStarted");

    private static readonly MethodInfo? PlayerEndedTurnMethod =
        AccessTools.Method(typeof(NEndTurnButton), "AfterPlayerEndedTurn");

    private static readonly FieldInfo? CombatTurnStateField =
        AccessTools.Field(typeof(CombatManager), "_turnState");

    private static readonly MethodInfo? PlayerActionsDisabledSetter =
        typeof(CombatManager).GetProperty(
            nameof(CombatManager.PlayerActionsDisabled))?.GetSetMethod(true);

    private static readonly NetCombatCardDb CombatCardDb =
        NetCombatCardDb.Instance;

    private static readonly FieldInfo? CombatCardNextIdField =
        AccessTools.Field(typeof(NetCombatCardDb), "_nextId");

    private static readonly FieldInfo? CombatCardIdToCardField =
        AccessTools.Field(typeof(NetCombatCardDb), "_idToCard");

    private static readonly FieldInfo? CombatCardCardToIdField =
        AccessTools.Field(typeof(NetCombatCardDb), "_cardToId");

    private static readonly MethodInfo? CombatCardOnCombatEndedMethod =
        AccessTools.Method(typeof(NetCombatCardDb), "OnCombatEnded");

    public static void Restore(
        NetFullCombatState? snapshot,
        RelayRunResumeMessage resume)
    {
        ApplySynchronizationBaseline(
            resume.nextChecksumId,
            resume.nextActionId,
            resume.nextHookId);
        RunManager runManager = RunManager.Instance;

        if (snapshot == null)
        {
            return;
        }

        runManager.PlayerChoiceSynchronizer.FastForwardChoiceIds(
            snapshot.nextChoiceIds ?? new List<uint>());
        runManager.RewardsSetSynchronizer.FastForwardRewardIds(
            snapshot.nextRewardIds ?? new List<int>());
        runManager.DebugOnlyGetState()?.Rng.LoadFromSerializable(snapshot.Rng);

        CombatState? combat =
            (RunManager.Instance.DebugOnlyGetState()?.CurrentRoom as CombatRoom)
                ?.CombatState ??
            CombatManager.Instance.DebugOnlyGetState();
        if (combat == null)
        {
            return;
        }
        if (!CombatManager.Instance.IsInProgress)
        {
            RestoreFinishedCombatPlayers(combat, snapshot);
            return;
        }

        combat.RoundNumber = Math.Max(1, resume.combatRound);
        combat.CurrentSide = resume.currentSide;

        Dictionary<Creature, NetFullCombatState.CreatureState> matched =
            MatchCreatures(combat, snapshot.Creatures ?? new());
        foreach ((Creature creature, NetFullCombatState.CreatureState state) in matched)
        {
            RestoreCreature(creature, state);
        }
        foreach (Creature creature in combat.Creatures.ToList())
        {
            if (!matched.ContainsKey(creature))
            {
                combat.RemoveCreature(creature);
            }
        }

        foreach (NetFullCombatState.PlayerState state in snapshot.Players ?? new())
        {
            Player? player = combat.Players.FirstOrDefault(
                candidate => candidate.NetId == state.playerId);
            if (player?.PlayerCombatState == null)
            {
                throw new InvalidDataException(
                    $"房主状态中的玩家 {state.playerId} 无法在恢复场景中定位。");
            }
            RestorePlayer(combat, player, state);
        }

        RestoreCombatCardDatabase(combat, snapshot, resume);
        RestoreMonsterMoves(combat, resume);
        RestoreTurnControlState(combat, resume);
        RestoreActionQueueState(combat);
        RefreshCombatUi(combat);
        RememberAndApplyTurnPhases(combat, snapshot);
        Callable.From(() =>
        {
            if (ReferenceEquals(CombatManager.Instance.DebugOnlyGetState(), combat))
            {
                ApplyRememberedTurnPhases(combat);
            }
        }).CallDeferred();
    }

    private static void RestoreFinishedCombatPlayers(
        CombatState combat,
        NetFullCombatState snapshot)
    {
        foreach (NetFullCombatState.PlayerState state in
                 snapshot.Players ?? new())
        {
            Player? player = combat.Players.FirstOrDefault(
                candidate => candidate.NetId == state.playerId);
            if (player?.PlayerCombatState == null)
            {
                continue;
            }
            TurnNumberSetter?.Invoke(
                player.PlayerCombatState,
                new object[] { Math.Max(0, state.turnNumber) });
            player.PlayerCombatState.Phase = state.phase;
            player.PlayerCombatState.Energy = state.energy;
            player.PlayerCombatState.Stars = state.stars;
            player.Gold = state.gold;
        }
        RelayLog.Info("恢复已完成战斗的玩家能量和回合显示。");
    }

    public static void ReapplyRestoredTurnPhases()
    {
        if (CombatManager.Instance.DebugOnlyGetState() is { } combat)
        {
            ApplyRememberedTurnPhases(combat);
        }
    }

    internal static uint GetRecoveryChecksum(string context, RelayRunResumeMessage snapshot)
    {
        RunManager manager = RunManager.Instance;
        if (snapshot.mapResumeMode == RelayMapResumeMode.None && snapshot.actChange == null &&
            RelayPendingCardReward.Capture() == null && !RelayRewardRestorer.NeedsSlots(manager.DebugOnlyGetState()))
        {
            return manager.ChecksumTracker.GenerateChecksum(context, null).checksum;
        }
        RunState run = manager.DebugOnlyGetState()
            ?? throw new InvalidOperationException("没有可校验的对局。");
        NetFullCombatState state = NetFullCombatState.FromRun(run, null);
        // The host may still have creatures and turn display state from the previous battle.
        state.Creatures.Clear();
        foreach (Player player in run.Players)
        {
            state.Creatures.Add(new NetFullCombatState.CreatureState
            {
                playerId = player.NetId,
                currentHp = player.Creature.CurrentHp,
                maxHp = player.Creature.MaxHp,
                powers = new()
            });
        }
        for (int i = 0; i < state.Players.Count; i++)
        {
            NetFullCombatState.PlayerState player = state.Players[i];
            player.turnNumber = 0;
            player.phase = PlayerTurnPhase.None;
            player.energy = 0;
            player.stars = 0;
            state.Players[i] = player;
        }
        return manager.ChecksumTracker.GenerateChecksum(state);
    }

    internal static string GetRecoveryTurnControlFingerprint(RelayMapResumeMode mapMode) =>
        mapMode != RelayMapResumeMode.None ? string.Empty
            : RelayTurnControlSnapshot.Fingerprint(CaptureTurnControl());

    public static async Task WaitForExpectedTurnPhasesAsync(
        NetFullCombatState? snapshot)
    {
        if (RunManager.Instance.DebugOnlyGetState()?.CurrentRoom is not CombatRoom { IsPreFinished: false } ||
            snapshot?.Players is not { Count: > 0 } players)
        {
            return;
        }

        Dictionary<ulong, PlayerTurnPhase> expected = players.ToDictionary(
            player => player.playerId,
            player => player.phase);
        DateTime deadline = DateTime.UtcNow.AddSeconds(10);
        while (DateTime.UtcNow < deadline)
        {
            CombatState? combat = CombatManager.Instance.DebugOnlyGetState();
            if (combat != null &&
                CombatManager.Instance.IsInProgress &&
                !CombatManager.Instance.IsStarting &&
                expected.All(pair =>
                    combat.Players.FirstOrDefault(
                        player => player.NetId == pair.Key)?.PlayerCombatState
                            ?.Phase == pair.Value))
            {
                return;
            }
            await Task.Delay(50);
        }
        RelayLog.Warn("等待恢复战斗进入稳定回合阶段超时，将继续执行状态覆盖。");
    }

    public static (
        uint NextId,
        List<RelayCombatCardIdState> Cards,
        string Fingerprint) CaptureCombatCardState(IEnumerable<Player> players)
    {
        List<RelayCombatCardIdState> cards = new();
        foreach (Player player in players)
        {
            if (player.PlayerCombatState == null)
            {
                continue;
            }
            foreach (CardPile pile in player.PlayerCombatState.AllPiles)
            {
                for (int i = 0; i < pile.Cards.Count; i++)
                {
                    CardModel card = pile.Cards[i];
                    if (!CombatCardDb.TryGetCardId(card, out uint cardId))
                    {
                        throw new InvalidDataException(
                            $"玩家 {player.NetId} 的卡牌 {card.Id.Entry} 缺少战斗卡牌编号。");
                    }
                    cards.Add(new RelayCombatCardIdState
                    {
                        playerId = player.NetId,
                        pileType = (int)pile.Type,
                        cardIndex = i,
                        cardId = cardId
                    });
                }
            }
        }

        uint nextId = ReadCombatCardNextId();
        return (
            nextId,
            cards,
            CombatCardIdFingerprint(cards, nextId));
    }

    public static string CombatCardIdFingerprint(
        IEnumerable<RelayCombatCardIdState> cards,
        uint nextId)
    {
        string canonical = string.Join(
            "\n",
            cards
                .OrderBy(card => card.playerId)
                .ThenBy(card => card.pileType)
                .ThenBy(card => card.cardIndex)
                .Select(card =>
                    $"{card.playerId}:{card.pileType}:{card.cardIndex}:{card.cardId}"))
            + $"\nnext:{nextId}";
        byte[] bytes = System.Text.Encoding.UTF8.GetBytes(canonical);
        return Convert.ToHexString(
            System.Security.Cryptography.SHA256.HashData(bytes));
    }

    public static RelayTurnControlSnapshot CaptureTurnControl()
    {
        CombatManager manager = CombatManager.Instance;
        object? turnState = CombatTurnStateField?.GetValue(manager);
        return new RelayTurnControlSnapshot
        {
            ReadyToEndTurn = ReadPlayerIds(turnState, "PlayersReadyToEndTurn"),
            CannotUnEndTurn = ReadPlayerIds(turnState, "PlayersThatCannotUnEndTurn"),
            ReadyToBeginEnemyTurn = ReadPlayerIds(turnState, "PlayersReadyToBeginEnemyTurn"),
            TakingExtraTurn = ReadPlayerIds(turnState, "PlayersTakingExtraTurn"),
            PlayerActionsDisabled = manager.PlayerActionsDisabled,
            EndingPlayerTurnPhaseOne = manager.EndingPlayerTurnPhaseOne,
            EndingPlayerTurnPhaseTwo = manager.EndingPlayerTurnPhaseTwo,
            EnemyTurnStarted = manager.IsEnemyTurnStarted
        };
    }

    public static void ApplySynchronizationBaseline(
        uint nextChecksumId,
        uint nextActionId,
        uint nextHookId)
    {
        RunManager runManager = RunManager.Instance;
        runManager.ActionQueueSet.FastForwardNextActionId(nextActionId);
        runManager.ActionQueueSynchronizer.FastForwardHookId(nextHookId);
        if (ChecksumIdSetter != null)
        {
            ChecksumIdSetter.Invoke(
                runManager.ChecksumTracker,
                new object[] { nextChecksumId });
        }
        else
        {
            RelayLog.Warn("无法设置 Checksum 起始编号，将请求房主重新校验。");
        }
    }

    private static Dictionary<Creature, NetFullCombatState.CreatureState>
        MatchCreatures(
            CombatState combat,
            IReadOnlyList<NetFullCombatState.CreatureState> states)
    {
        Dictionary<Creature, NetFullCombatState.CreatureState> result = new();
        HashSet<Creature> used = new();
        Dictionary<string, int> monsterOccurrences = new(StringComparer.Ordinal);

        foreach (NetFullCombatState.CreatureState state in states)
        {
            Creature? match = null;
            if (state.playerId.HasValue)
            {
                match = combat.Players.FirstOrDefault(
                    player => player.NetId == state.playerId.Value)?.Creature;
            }
            else if (state.monsterId != null)
            {
                string id = state.monsterId.Entry;
                int occurrence = monsterOccurrences.TryGetValue(id, out int current)
                    ? current
                    : 0;
                match = combat.Enemies
                    .Where(creature => creature.Monster?.Id == state.monsterId)
                    .ElementAtOrDefault(occurrence);
                monsterOccurrences[id] = occurrence + 1;
            }

            if (match == null || !used.Add(match))
            {
                throw new InvalidDataException(
                    state.playerId.HasValue
                        ? $"玩家生物 {state.playerId.Value} 无法恢复。"
                        : $"怪物 {state.monsterId?.Entry ?? "UNKNOWN"} 的实例数量无法匹配。");
            }
            result[match] = state;
        }
        return result;
    }

    private static void RestoreCreature(
        Creature creature,
        NetFullCombatState.CreatureState state)
    {
        creature.RemoveAllPowersInternalExcept();
        creature.SetMaxHpInternal(state.maxHp);
        creature.SetCurrentHpInternal(state.currentHp);
        if (creature.Block > 0)
        {
            creature.LoseBlockInternal(creature.Block);
        }
        if (state.block > 0)
        {
            creature.GainBlockInternal(state.block);
        }

        foreach (NetFullCombatState.PowerState powerState in state.powers ?? new())
        {
            PowerModel power = ModelDb.GetById<PowerModel>(powerState.id)
                .ToMutable();
            power.ApplyInternal(creature, powerState.amount, silent: true);
        }
    }

    private static void RestorePlayer(
        CombatState combat,
        Player player,
        NetFullCombatState.PlayerState state)
    {
        PlayerCombatState combatState = player.PlayerCombatState!;
        TurnNumberSetter?.Invoke(
            combatState,
            new object[] { Math.Max(1, state.turnNumber) });
        combatState.Phase = state.phase;
        combatState.Energy = state.energy;
        combatState.Stars = state.stars;
        player.Gold = state.gold;
        player.PlayerRng.LoadFromSerializable(state.rngSet);
        player.RelicGrabBag.LoadFromSerializable(state.relicGrabBag);

        foreach (CardPile pile in combatState.AllPiles)
        {
            pile.Clear(silent: true);
        }
        foreach (NetFullCombatState.CombatPileState pileState in state.piles ?? new())
        {
            CardPile? pile = CardPile.Get(pileState.pileType, player);
            if (pile == null)
            {
                continue;
            }
            foreach (NetFullCombatState.CardState cardState in pileState.cards ?? new())
            {
                pile.AddInternal(
                    RestoreCard(combat, player, cardState),
                    silent: true);
            }
            pile.InvokeContentsChanged();
        }

        foreach (OrbModel orb in combatState.OrbQueue.Orbs.ToList())
        {
            combatState.OrbQueue.Remove(orb);
        }
        List<NetFullCombatState.OrbState> orbStates = state.orbs ?? new();
        if (combatState.OrbQueue.Capacity < orbStates.Count)
        {
            combatState.OrbQueue.AddCapacity(
                orbStates.Count - combatState.OrbQueue.Capacity);
        }
        for (int i = 0; i < orbStates.Count; i++)
        {
            OrbModel orb = ModelDb.GetById<OrbModel>(orbStates[i].id).ToMutable();
            orb.Owner = player;
            combatState.OrbQueue.Insert(i, orb);
        }

        List<NetFullCombatState.ArrowSlotState> arrowStates = state.arrows ?? new();
        while (combatState.Arrows.Count < arrowStates.Count)
        {
            combatState.GainArrow();
        }
        for (int i = 0; i < arrowStates.Count; i++)
        {
            combatState.Arrows[i].Status =
                (ArrowStatus)arrowStates[i].arrowStatus;
        }
    }

    private static CardModel RestoreCard(
        CombatState combat,
        Player player,
        NetFullCombatState.CardState state)
    {
        CardModel card = CardModel.FromSerializable(state.card);
        combat.AddCard(card, player);
        if (state.affliction != null)
        {
            AfflictionModel affliction =
                ModelDb.GetById<AfflictionModel>(state.affliction).ToMutable();
            card.AfflictInternal(affliction, state.afflictionCount);
        }
        foreach (CardKeyword keyword in state.keywords ?? new())
        {
            card.AddKeyword(keyword);
        }
        if (state.energyCost.HasValue)
        {
            card.EnergyCost.SetCustomBaseCost(state.energyCost.Value);
        }
        return card;
    }

    private static void RememberAndApplyTurnPhases(
        CombatState combat,
        NetFullCombatState snapshot)
    {
        List<RelayPlayerTurnPhase> phases = new();
        foreach (NetFullCombatState.PlayerState state in snapshot.Players ?? new())
        {
            phases.Add(new RelayPlayerTurnPhase(
                state.playerId,
                Math.Max(1, state.turnNumber),
                state.phase));
        }
        RestoredPhases.AddOrUpdate(combat, phases);
        ApplyRememberedTurnPhases(combat);
    }

    private static void ApplyRememberedTurnPhases(CombatState combat)
    {
        if (!RestoredPhases.TryGetValue(combat, out List<RelayPlayerTurnPhase>? phases))
        {
            return;
        }
        foreach (RelayPlayerTurnPhase phase in phases)
        {
            Player? player = combat.Players.FirstOrDefault(
                candidate => candidate.NetId == phase.PlayerId);
            if (player?.PlayerCombatState == null)
            {
                continue;
            }
            TurnNumberSetter?.Invoke(
                player.PlayerCombatState,
                new object[] { phase.TurnNumber });
            player.PlayerCombatState.Phase = phase.Phase;
        }
    }

    private static void RestoreCombatCardDatabase(
        CombatState combat,
        NetFullCombatState snapshot,
        RelayRunResumeMessage resume)
    {
        if (CombatCardNextIdField == null ||
            CombatCardIdToCardField == null ||
            CombatCardCardToIdField == null ||
            CombatCardOnCombatEndedMethod == null)
        {
            throw new InvalidOperationException(
                "无法访问战斗卡牌编号数据库，已停止恢复以避免发送错误卡牌编号。");
        }

        int expectedCardCount = snapshot.Players
            .SelectMany(player => player.piles ?? new())
            .Sum(pile => pile.cards?.Count ?? 0);
        List<RelayCombatCardIdState> cardIds =
            resume.combatCardIds ?? new List<RelayCombatCardIdState>();
        if (expectedCardCount != cardIds.Count)
        {
            throw new InvalidDataException(
                $"战斗卡牌编号数量不一致：快照 {expectedCardCount}，编号 {cardIds.Count}。");
        }

        CombatCardOnCombatEndedMethod.Invoke(
            CombatCardDb,
            new object?[] { null });
        CombatCardDb.StartCombat(combat.Players);

        if (CombatCardIdToCardField.GetValue(CombatCardDb)
                is not System.Collections.IDictionary idToCard ||
            CombatCardCardToIdField.GetValue(CombatCardDb)
                is not System.Collections.IDictionary cardToId)
        {
            throw new InvalidOperationException(
                "战斗卡牌编号数据库结构无法识别。");
        }

        idToCard.Clear();
        cardToId.Clear();
        HashSet<uint> usedIds = new();
        HashSet<CardModel> usedCards =
            new(ReferenceEqualityComparer.Instance);
        foreach (RelayCombatCardIdState state in cardIds)
        {
            Player player = combat.Players.FirstOrDefault(
                candidate => candidate.NetId == state.playerId) ??
                throw new InvalidDataException(
                    $"卡牌编号引用了未知玩家 {state.playerId}。");
            CardPile pile = CardPile.Get(
                (PileType)state.pileType,
                player) ??
                throw new InvalidDataException(
                    $"卡牌编号引用了玩家 {state.playerId} 的未知牌堆 {state.pileType}。");
            if (state.cardIndex < 0 || state.cardIndex >= pile.Cards.Count)
            {
                throw new InvalidDataException(
                    $"玩家 {state.playerId} 的牌堆 {state.pileType} 缺少卡牌索引 {state.cardIndex}。");
            }
            CardModel card = pile.Cards[state.cardIndex];
            if (!usedIds.Add(state.cardId) || !usedCards.Add(card))
            {
                throw new InvalidDataException(
                    $"战斗卡牌编号 {state.cardId} 重复。");
            }
            idToCard.Add(state.cardId, card);
            cardToId.Add(card, state.cardId);
        }

        uint highestId = usedIds.Count == 0 ? 0 : usedIds.Max();
        if (resume.nextCombatCardId <= highestId)
        {
            throw new InvalidDataException(
                $"战斗卡牌下一编号 {resume.nextCombatCardId} 未大于现有编号 {highestId}。");
        }
        CombatCardNextIdField.SetValue(
            CombatCardDb,
            resume.nextCombatCardId);
        var (actualNextId, actualCardIds, actualFingerprint) =
            CaptureCombatCardState(combat.Players);
        if (!string.Equals(
                actualFingerprint,
                resume.combatCardFingerprint,
                StringComparison.Ordinal))
        {
            throw new InvalidDataException(
                $"战斗卡牌编号恢复校验失败：{actualFingerprint} != {resume.combatCardFingerprint}");
        }
        RelayLog.Info(
            $"恢复战斗卡牌编号：{actualCardIds.Count} 张，下一编号 {actualNextId}。");
    }

    private static uint ReadCombatCardNextId()
    {
        if (CombatCardNextIdField?.GetValue(CombatCardDb) is uint nextId)
        {
            return nextId;
        }
        throw new InvalidOperationException(
            "无法读取战斗卡牌下一编号。");
    }

    private static void RestoreMonsterMoves(
        CombatState combat,
        RelayRunResumeMessage resume)
    {
        Dictionary<string, int> occurrences = new(StringComparer.Ordinal);
        foreach (RelayMonsterResumeState state in resume.monsters ?? new())
        {
            int occurrence = occurrences.TryGetValue(state.monsterId, out int current)
                ? current
                : 0;
            occurrences[state.monsterId] = occurrence + 1;
            Creature? creature = combat.Enemies
                .Where(candidate =>
                    string.Equals(
                        candidate.Monster?.Id.Entry,
                        state.monsterId,
                        StringComparison.Ordinal))
                .ElementAtOrDefault(occurrence);
            MonsterModel? monster = creature?.Monster;
            if (monster?.MoveStateMachine == null)
            {
                continue;
            }
            if (!monster.MoveStateMachine.States.TryGetValue(
                    state.nextMoveId,
                    out MonsterState? nextState) ||
                nextState is not MoveState moveState)
            {
                throw new InvalidDataException(
                    $"怪物 {state.monsterId} 的下一动作 {state.nextMoveId} 无法恢复。");
            }

            monster.MoveStateMachine.StateLog.Clear();
            foreach (string stateId in state.stateLog ?? new())
            {
                if (monster.MoveStateMachine.States.TryGetValue(
                        stateId,
                        out MonsterState? logged))
                {
                    monster.MoveStateMachine.StateLog.Add(logged);
                }
            }
            if (PerformedFirstMoveField != null)
            {
                PerformedFirstMoveField.SetValue(
                    monster.MoveStateMachine,
                    (state.stateLog?.Count ?? 0) > 1);
            }
            monster.SetMoveImmediate(moveState, forceTransition: true);
        }
    }

    private static void RefreshCombatUi(CombatState combat)
    {
        foreach (Creature creature in combat.Creatures)
        {
            creature.GetCreatureNode()?.RefreshIntents();
        }

        NCombatRoom? room = NCombatRoom.Instance;
        if (room == null || !GodotObject.IsInstanceValid(room))
        {
            return;
        }

        Player? localPlayer = LocalContext.GetMe(combat);
        if (localPlayer?.PlayerCombatState == null)
        {
            return;
        }

        NCombatUi ui = room.Ui;
        NPlayerHand hand = ui.Hand;
        foreach (NHandCardHolder holder in hand.ActiveHolders.ToList())
        {
            hand.RemoveCardHolder(holder);
        }
        int index = 0;
        foreach (CardModel card in localPlayer.PlayerCombatState.Hand.Cards)
        {
            NCard? cardNode = NCard.Create(card);
            if (cardNode != null)
            {
                hand.Add(cardNode, index++);
            }
        }
        hand.ForceRefreshCardIndices();
        hand.AnimIn();
        ui.Enable();

        if (combat.CurrentSide == CombatSide.Player)
        {
            EndTurnStartedMethod?.Invoke(
                ui.EndTurnButton,
                new object[] { combat });
        }
        if (CombatManager.Instance.IsPlayerReadyToEndTurn(localPlayer))
        {
            PlayerEndedTurnMethod?.Invoke(
                ui.EndTurnButton,
                new object[]
                {
                    localPlayer,
                    !IsPlayerForcedToEndTurn(localPlayer)
                });
        }
        ui.EndTurnButton.RefreshEnabled();
    }

    private static void RestoreActionQueueState(CombatState combat)
    {
        Player? localPlayer = LocalContext.GetMe(combat);
        ActionSynchronizerCombatState state =
            combat.CurrentSide != CombatSide.Player
                ? ActionSynchronizerCombatState.NotPlayPhase
                : localPlayer?.PlayerCombatState?.Phase == PlayerTurnPhase.Play
                    ? ActionSynchronizerCombatState.PlayPhase
                    : ActionSynchronizerCombatState.NotPlayPhase;
        RunManager.Instance.ActionQueueSynchronizer.SetCombatState(state);
        if (localPlayer != null &&
            localPlayer.PlayerCombatState?.Phase == PlayerTurnPhase.Play)
        {
            CombatManager.Instance.Unpause();
            RelayRejoinPause.ResumeRestoredActions();
        }
    }

    private static void RestoreTurnControlState(
        CombatState combat,
        RelayRunResumeMessage resume)
    {
        object? turnState = CombatTurnStateField?.GetValue(CombatManager.Instance);
        if (turnState == null)
        {
            return;
        }

        RestorePlayerIds(turnState, "PlayersReadyToEndTurn", combat, resume.readyToEndTurn);
        RestorePlayerIds(turnState, "PlayersThatCannotUnEndTurn", combat, resume.cannotUnEndTurn);
        RestorePlayerIds(turnState, "PlayersReadyToBeginEnemyTurn", combat, resume.readyToBeginEnemyTurn);
        RestorePlayerIds(turnState, "PlayersTakingExtraTurn", combat, resume.takingExtraTurn);
        Player? localPlayer = LocalContext.GetMe(combat);
        bool localActionsDisabled =
            localPlayer != null &&
            CombatManager.Instance.IsPlayerReadyToEndTurn(localPlayer);
        PlayerActionsDisabledSetter?.Invoke(
            CombatManager.Instance,
            new object[] { localActionsDisabled });
        SetTurnStateBoolean(turnState, "EndingPlayerTurnPhaseOne", resume.endingPlayerTurnPhaseOne);
        SetTurnStateBoolean(turnState, "EndingPlayerTurnPhaseTwo", resume.endingPlayerTurnPhaseTwo);
        SetTurnStateBoolean(turnState, "IsEnemyTurnStarted", resume.enemyTurnStarted);
        string actualFingerprint = RelayTurnControlSnapshot.Fingerprint(
            CaptureTurnControl());
        if (!string.IsNullOrEmpty(resume.turnControlFingerprint) &&
            !string.Equals(
                actualFingerprint,
                resume.turnControlFingerprint,
                StringComparison.Ordinal))
        {
            throw new InvalidDataException(
                $"结束回合状态恢复校验失败：{actualFingerprint} != {resume.turnControlFingerprint}");
        }
        int synchronizedDeadPlayers =
            ForcedTurnEndState.SynchronizeDeadPlayers(
                CombatManager.Instance,
                currentPlayer: null);
        if (synchronizedDeadPlayers > 0)
        {
            RelayLog.Info(
                $"重连恢复时已补齐死亡玩家的结束回合状态：{synchronizedDeadPlayers} 人。");
        }
        RelayLog.Info(
            $"恢复结束回合状态：已结束 [{string.Join(",", resume.readyToEndTurn ?? new())}]，本地玩家 {localPlayer?.NetId.ToString() ?? "未知"}。");
        NCombatRoom? room = NCombatRoom.Instance;
        if (room == null || !GodotObject.IsInstanceValid(room))
        {
            return;
        }
        if (CombatManager.Instance.AllPlayersReadyToEndTurn())
        {
            foreach (Player player in combat.Players)
            {
                if (CombatManager.Instance.IsPlayerReadyToEndTurn(player))
                {
                    PlayerEndedTurnMethod?.Invoke(
                        room.Ui.EndTurnButton,
                        new object[]
                        {
                            player,
                            !IsPlayerForcedToEndTurn(player)
                        });
                }
            }
        }
    }

    public static bool CompletePendingEndTurnSignalIfReady()
    {
        if (!CombatManager.Instance.AllPlayersReadyToEndTurn())
        {
            return false;
        }
        object? turnState = CombatTurnStateField?.GetValue(CombatManager.Instance);
        object? signalSource = turnState?.GetType()
            .GetProperty("EndTurnSignalSource")?.GetValue(turnState);
        if (signalSource == null)
        {
            return false;
        }
        object? task = signalSource.GetType().GetProperty("Task")?.GetValue(signalSource);
        if (task is Task { IsCompleted: true })
        {
            return false;
        }

        Type signalType = task?.GetType().GetGenericArguments().FirstOrDefault() ??
            throw new InvalidOperationException("无法识别结束回合信号类型。");
        Player player = LocalContext.GetMe(CombatManager.Instance.DebugOnlyGetState()) ??
            throw new InvalidOperationException("无法定位本地玩家。");
        object? signal = Activator.CreateInstance(
            signalType,
            BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic,
            binder: null,
            args: new object?[]
            {
                player.PlayerCombatState?.TurnNumber ?? -1,
                player,
                null
            },
            culture: null);
        MethodInfo? trySetResult = signalSource.GetType()
            .GetMethods(BindingFlags.Instance | BindingFlags.Public)
            .FirstOrDefault(method =>
                method.Name == "TrySetResult" &&
                method.GetParameters().Length == 1);
        return trySetResult?.Invoke(signalSource, new[] { signal }) is true;
    }

    private static bool IsPlayerForcedToEndTurn(Player player)
    {
        object? turnState = CombatTurnStateField?.GetValue(CombatManager.Instance);
        if (turnState?.GetType()
                .GetProperty("PlayersThatCannotUnEndTurn")?.GetValue(turnState)
                is not IEnumerable<Player> players)
        {
            return false;
        }
        return players.Contains(player);
    }

    public static RelayRoomResumeState CaptureRoomState(bool completedRoomMap = false)
    {
        RunState? runState = RunManager.Instance.DebugOnlyGetState();
        RelayRoomResumeState result = new()
        {
            roomType = completedRoomMap ? RoomType.Map : runState?.CurrentRoom?.RoomType ?? RoomType.Map,
            eventPlayers = new(),
            restPlayers = new(),
            shopPlayers = new(),
            treasureRelics = new(),
            treasureVotes = new()
        };
        try
        {
            switch (completedRoomMap ? null : runState?.CurrentRoom)
            {
                case EventRoom:
                    CaptureEventRoom(ref result);
                    break;
                case RestSiteRoom:
                    CaptureRestSiteRoom(ref result);
                    break;
                case MerchantRoom:
                    CaptureShopRoom(ref result);
                    break;
                case TreasureRoom:
                    CaptureTreasureRoom(ref result);
                    break;
            }
            result.fingerprint = RoomStateFingerprint(result);
            if (!completedRoomMap && RelayPendingCardReward.Capture() is { } pendingChoice)
            {
                result.fingerprint += "|" + RelayPendingCardReward.Encode(pendingChoice);
            }
            if (!completedRoomMap && RelayRewardRestorer.NeedsSlots(runState))
            {
                var slots = RelayRewardRestorer.CaptureSlots(runState!);
                result.fingerprint = slots == null ? string.Empty : result.fingerprint + "|" + RelayRewardRestorer.EncodeSlots(slots);
            }
            if (!completedRoomMap && RelayPendingDeckChoice.Capture() is { } deckChoice)
            {
                result.fingerprint += "|" + RelayPendingDeckChoice.Encode(deckChoice);
            }
            if (!completedRoomMap && runState?.CurrentRoom is CombatRoom { ParentEventId: not null } eventBattle)
            {
                result.fingerprint += "|" + RelayEventCombatResync.CaptureFingerprint(runState, eventBattle);
            }
            if (!completedRoomMap && runState?.CurrentRoom is EventRoom eventRoom && !result.eventInitialPage &&
                RelayEventPageResync.TryCapture(runState, eventRoom, out var eventPage))
            {
                result.fingerprint += "|" + RelayEventPageResync.Fingerprint(eventPage!);
            }
        }
        catch (Exception error)
        {
            RelayLog.Warn($"捕获房间恢复状态失败：{error.Message}");
            result.fingerprint = string.Empty;
            return result;
        }
        return result;
    }

    public static string? GetRoomRestoreBlockCode()
    {
        RelayRoomResumeState state = CaptureRoomState();
        if (string.IsNullOrEmpty(state.fingerprint))
        {
            return "recovery.room_unstable";
        }
        if (state.roomType == RoomType.Event && (!state.eventInitialPage ||
            RelayEventCombatResync.PendingOptions(RunManager.Instance.EventSynchronizer).Any(task => !task.IsCompletedSuccessfully)) &&
            (RunManager.Instance.DebugOnlyGetState() is not { CurrentRoom: EventRoom eventRoom } run ||
             !RelayEventPageResync.TryCapture(run, eventRoom, out _)))
        {
            return "recovery.event_advanced";
        }
        return null;
    }

    public static void PrepareRoom(RelayRoomResumeState room)
    {
        lock (RoomSync)
        {
            _pendingRoomState = room;
            _roomPostLoadRestored = 0;
        }
    }

    public static void ClearRoom()
    {
        lock (RoomSync)
        {
            _pendingRoomState = null;
            _roomPostLoadRestored = 0;
        }
    }

    public static bool TryCreateRoom(
        SerializableRoom serialized,
        IRunState? runState,
        out AbstractRoom? room)
    {
        RelayRoomResumeState? state = GetPendingRoom(serialized.RoomType);
        room = serialized.RoomType switch
        {
            RoomType.Shop when state != null => new MerchantRoom(),
            RoomType.RestSite when state != null => new RestSiteRoom(),
            RoomType.Treasure when state != null && runState != null =>
                new TreasureRoom(runState.CurrentActIndex),
            RoomType.Map when state != null => new MapRoom(),
            _ => null
        };
        return room != null;
    }

    public static bool IsAwaitingRoom(RoomType roomType) =>
        GetPendingRoom(roomType) != null;

    internal static bool IsRestoringBlitzShop() => GetPendingRoom(RoomType.Shop) is { } state &&
        state.shopPlayers is { Count: > 0 } && state.shopPlayers.All(player => player.isBlitz);

    internal static bool IsRestoringSettledTreasure() => GetPendingRoom(RoomType.Treasure) is { } state &&
        RelaySettledTreasureResync.IsSettledSnapshot(state);

    internal static List<MerchantInventory>? BuildRestoredShopInventories()
    {
        if (GetPendingRoom(RoomType.Shop) is not { } state)
        {
            return null;
        }
        RunState run = RunManager.Instance.DebugOnlyGetState()
            ?? throw new InvalidDataException("恢复商店时没有对局。");
        var byId = state.shopPlayers.ToDictionary(player => player.playerId);
        if (byId.Count != run.Players.Count)
        {
            throw new InvalidDataException("商店库存快照的玩家数不一致。");
        }
        List<MerchantInventory> inventories = new(run.Players.Count);
        foreach (Player player in run.Players)
        {
            if (!byId.TryGetValue(player.NetId, out RelayShopPlayerResumeState playerState) ||
                playerState.isBlitz != (run.GameMode == GameMode.Blitz))
            {
                throw new InvalidDataException($"商店库存快照与玩家 {player.NetId} 的房间不一致。");
            }
            inventories.Add(playerState.isBlitz
                ? RelayBlitzShopResync.BuildInventory(player, playerState)
                : BuildMerchantInventory(player, playerState));
        }
        return inventories;
    }

    public static void RestoreRestSiteState(
        RestSiteSynchronizer synchronizer)
    {
        if (GetPendingRoom(RoomType.RestSite) is not { } state)
        {
            return;
        }
        if (AccessTools.Field(
                typeof(RestSiteSynchronizer),
                "_restSites")?.GetValue(synchronizer) is not IList restSites ||
            restSites.Count == 0)
        {
            throw new InvalidDataException("休整点同步器尚未生成玩家状态。");
        }

        for (int i = 0; i < state.restPlayers.Count; i++)
        {
            RelayRestPlayerResumeState saved = state.restPlayers[i];
            object generated = restSites[i]!;
            List<RestSiteOption> generatedOptions =
                (List<RestSiteOption>)(AccessTools.Field(
                    generated.GetType(),
                    "options")?.GetValue(generated) ?? new List<RestSiteOption>());
            List<RestSiteOption> restoredOptions = saved.optionIds
                .Select(id => generatedOptions.FirstOrDefault(
                    option => option.OptionId == id) ??
                    throw new InvalidDataException(
                        $"休整点选项 {id} 无法恢复。"))
                .ToList();

            object restored = Activator.CreateInstance(
                generated.GetType(),
                nonPublic: true) ??
                throw new InvalidDataException("无法创建休整点玩家状态。");
            AccessTools.Field(generated.GetType(), "options")
                ?.SetValue(restored, restoredOptions);
            AccessTools.Field(generated.GetType(), "lastChosenOptionIndex")
                ?.SetValue(
                    restored,
                    saved.lastChosenOptionIndex >= 0
                        ? (uint)saved.lastChosenOptionIndex
                        : null);
            AccessTools.Field(generated.GetType(), "hoveredOptionIndex")
                ?.SetValue(restored, null);
            TaskCompletionSource completion = new();
            if (saved.completed)
            {
                completion.TrySetResult();
            }
            AccessTools.Field(generated.GetType(), "completionTaskSource")
                ?.SetValue(restored, completion);
            restSites[i] = restored;
        }
        RelayLog.Info($"恢复休整点状态：{state.restPlayers.Count} 名玩家。");
    }

    public static bool RestoreTreasureState(
        TreasureRoomRelicSynchronizer synchronizer)
    {
        if (GetPendingRoom(RoomType.Treasure) is not { } state)
        {
            return false;
        }
        if (RelaySettledTreasureResync.IsSettledSnapshot(state))
        {
            return true;
        }
        List<RelicModel> relics = state.treasureRelics
            .Select(id => ModelDb.GetById<RelicModel>(id).ToMutable())
            .ToList();
        AccessTools.Field(
                typeof(TreasureRoomRelicSynchronizer),
                "_currentRelics")?.SetValue(synchronizer, relics);
        AccessTools.Field(
                typeof(TreasureRoomRelicSynchronizer),
                "_predictedVote")?.SetValue(synchronizer, null);
        AccessTools.Field(
                typeof(TreasureRoomRelicSynchronizer),
                "_bufferedVotes")?.SetValue(
                    synchronizer,
                    Activator.CreateInstance(
                        AccessTools.Field(
                            typeof(TreasureRoomRelicSynchronizer),
                            "_bufferedVotes")!.FieldType)!);
        AccessTools.Field(
                typeof(TreasureRoomRelicSynchronizer),
                "_rounds")?.SetValue(synchronizer, state.treasureRounds);
        AccessTools.Field(
                typeof(TreasureRoomRelicSynchronizer),
                "_currentRound")?.SetValue(
                    synchronizer,
                    state.treasureCurrentRound);
        AccessTools.Field(
                typeof(TreasureRoomRelicSynchronizer),
                "_votes")?.SetValue(
                    synchronizer,
                    BuildTreasureVotes(state.treasureVotes));
        (AccessTools.Field(
                typeof(TreasureRoomRelicSynchronizer),
                "VotesChanged")?.GetValue(synchronizer) as Action)?.Invoke();
        RelayLog.Info(
            $"恢复宝箱遗物选择：{relics.Count} 件候选，回合 {state.treasureCurrentRound + 1}/{state.treasureRounds}。");
        return true;
    }

    public static async Task RestoreRoomAfterLoadAsync()
    {
        if (Interlocked.Exchange(ref _roomPostLoadRestored, 1) != 0)
        {
            return;
        }
        RelayRoomResumeState? pending;
        lock (RoomSync)
        {
            pending = _pendingRoomState;
        }
        if (pending is not { } state)
        {
            return;
        }

        switch (state.roomType)
        {
            case RoomType.Event when state.eventInitialPage:
                await RestoreEventStateAsync(state);
                break;
            case RoomType.Treasure when RelaySettledTreasureResync.IsSettledSnapshot(state):
                RelaySettledTreasureResync.RestorePresentation();
                break;
            case RoomType.Treasure when state.treasureCollectionOpen:
                await RestoreOpenTreasureAsync();
                break;
        }
    }

    public static string RoomStateFingerprint(RelayRoomResumeState state)
    {
        StringBuilder value = new();
        value.Append((int)state.roomType).Append('|');
        foreach (RelayEventPlayerResumeState player in
                 (state.eventPlayers ?? new())
                     .OrderBy(player => player.playerId))
        {
            value.Append(player.playerId).Append(':')
                .Append(player.finished).Append(':')
                .Append(player.descriptionKey).Append(':')
                .Append(string.Join(",", player.optionKeys ?? new()))
                .Append(':').Append(player.voteIndex)
                .Append(':').Append(player.voteReceived).Append(';');
        }
        value.Append('|');
        foreach (RelayRestPlayerResumeState player in
                 (state.restPlayers ?? new())
                     .OrderBy(player => player.playerId))
        {
            value.Append(player.playerId).Append(':')
                .Append(player.completed).Append(':')
                .Append(player.lastChosenOptionIndex).Append(':')
                .Append(string.Join(",", player.optionIds ?? new()))
                .Append(';');
        }
        value.Append('|');
        foreach (RelayShopPlayerResumeState player in
                 (state.shopPlayers ?? new())
                     .OrderBy(player => player.playerId))
        {
            value.Append(player.playerId).Append(':')
                .Append(player.isBlitz).Append(':')
                .Append(player.blitzChoicesRemaining).Append('[');
            foreach (RelayShopEntryResumeState entry in player.entries ?? new())
            {
                value.Append(entry.category).Append('/')
                    .Append(entry.index).Append('/')
                    .Append(entry.stocked).Append('/')
                    .Append(entry.onSale).Append('/')
                    .Append(entry.used).Append('/')
                    .Append(entry.cost).Append('/')
                    .Append(entry.hasCard && entry.card?.Id != null
                        ? entry.card.Id.ToString()
                        : entry.hasModel
                            ? entry.modelId.ToString()
                            : string.Empty);
                if (entry.category == RelayBlitzShopResync.EntryCategory)
                {
                    value.Append('/').Append((int)entry.blitzType).Append('/').Append(entry.blitzAmount);
                }
                value.Append(';');
            }
            value.Append(']');
        }
        value.Append('|')
            .Append(string.Join(",", (state.treasureRelics ?? new())
                .Select(id => id.ToString())))
            .Append('|')
            .Append(string.Join(",", (state.treasureVotes ?? new())
                .OrderBy(vote => vote.playerId)
                .Select(vote =>
                    $"{vote.playerId}:{vote.received}:{vote.relicIndex}")))
            .Append('|').Append(state.treasureRounds)
            .Append('|').Append(state.treasureCurrentRound)
            .Append('|').Append(state.treasureCollectionOpen);
        if (RelaySettledTreasureResync.IsSettledSnapshot(state))
        {
            value.Append("|settled");
        }
        byte[] hash = System.Security.Cryptography.SHA256.HashData(
            Encoding.UTF8.GetBytes(value.ToString()));
        return Convert.ToHexString(hash);
    }

    public static string CaptureRestoredRoomFingerprint(RelayRunResumeMessage message)
    {
        RelayRoomResumeState actual = CaptureRoomState();
        RelayRoomResumeState expected = message.room;
        if (expected.roomType == RoomType.Shop &&
            !SerializeShopInventory(actual).AsSpan().SequenceEqual(
                SerializeShopInventory(expected)))
        {
            throw new InvalidDataException("商店库存恢复校验失败。");
        }
        string fingerprint = message.mapResumeMode == RelayMapResumeMode.None ? actual.fingerprint
            : RelayMapVoteResync.CaptureSelectionFingerprint(actual.fingerprint);
        if (message.actChange != null && RunManager.Instance.DebugOnlyGetState() is { } run)
        {
            fingerprint = RelayActChangeResync.IncludeFingerprint(fingerprint, RelayActChangeResync.Capture(run));
        }
        return fingerprint;
    }

    private static byte[] SerializeShopInventory(RelayRoomResumeState room)
    {
        PacketWriter writer = new();
        List<RelayShopPlayerResumeState> inventories = room.shopPlayers ?? new();
        writer.WriteInt(inventories.Count);
        foreach (RelayShopPlayerResumeState inventory in inventories.OrderBy(p => p.playerId))
        {
            writer.Write(inventory);
        }
        // Preserve the final partially written byte in the comparison.
        writer.WriteByte(0);
        return writer.Buffer[..writer.BytePosition];
    }

    private static RelayRoomResumeState? GetPendingRoom(RoomType type)
    {
        lock (RoomSync)
        {
            return _pendingRoomState?.roomType == type
                ? _pendingRoomState
                : null;
        }
    }

    private static IReadOnlyList<EventModel>? TryGetEventModels(
        EventSynchronizer synchronizer)
    {
        if (AccessTools.Field(
                typeof(EventSynchronizer),
                "_events")?.GetValue(synchronizer) is IEnumerable<EventModel> legacyEvents)
        {
            return legacyEvents.ToList();
        }
        if (AccessTools.Field(
                typeof(EventSynchronizer),
                "_playerEvents")?.GetValue(synchronizer) is IEnumerable playerEvents)
        {
            List<EventModel> events = new();
            foreach (object? playerEvent in playerEvents)
            {
                if (playerEvent == null ||
                    AccessTools.Field(
                        playerEvent.GetType(),
                        "eventModel")?.GetValue(playerEvent) is not EventModel eventModel)
                {
                    return null;
                }
                events.Add(eventModel);
            }
            return events;
        }
        return typeof(EventSynchronizer).GetProperty("Events")
            ?.GetValue(synchronizer) is IEnumerable<EventModel> currentEvents
            ? currentEvents.ToList()
            : null;
    }

    private static void CaptureEventRoom(ref RelayRoomResumeState result)
    {
        EventSynchronizer synchronizer = RunManager.Instance.EventSynchronizer;
        if (TryGetEventModels(synchronizer) is not { } events ||
            AccessTools.Field(
                typeof(EventSynchronizer),
                "_playerVotes")?.GetValue(synchronizer) is not IList votes)
        {
            throw new InvalidDataException("无法读取事件同步器状态。");
        }
        RunState runState = RunManager.Instance.DebugOnlyGetState() ??
            throw new InvalidDataException("对局状态不存在。");
        result.eventInitialPage = true;
        for (int i = 0; i < events.Count && i < runState.Players.Count; i++)
        {
            EventModel eventModel = (EventModel)events[i]!;
            List<string> optionKeys = RelayEventPageResync.GetOptionKeys(eventModel).ToList();
            string descriptionKey =
                eventModel.Description?.LocEntryKey ?? string.Empty;
            bool initial = RelayEventPageResync.IsInitial(eventModel);
            RelayLog.Info(
                $"事件恢复检查：玩家 {runState.Players[i].NetId}，完成={eventModel.IsFinished}，选项=[{string.Join(",", optionKeys)}]。");
            result.eventInitialPage &= initial;
            object? vote = i < votes.Count ? votes[i] : null;
            result.eventPlayers.Add(new RelayEventPlayerResumeState
            {
                playerId = runState.Players[i].NetId,
                finished = eventModel.IsFinished,
                descriptionKey = descriptionKey,
                optionKeys = optionKeys,
                voteIndex = vote is uint index ? (int)index : -1,
                voteReceived = vote != null
            });
        }
        result.eventInitialPage &= !RelayPendingEventChoice.HasSnapshot() && RelayEventRewardOffer.Capture() == null &&
            RelayCrystalSphereRecovery.Capture() == null;
        if (!result.eventInitialPage)
        {
            RelayLog.Warn(
                "事件恢复检查：至少一名玩家已离开 INITIAL 页面。");
        }
    }

    private static void CaptureRestSiteRoom(ref RelayRoomResumeState result)
    {
        RestSiteSynchronizer synchronizer =
            RunManager.Instance.RestSiteSynchronizer;
        if (AccessTools.Field(
                typeof(RestSiteSynchronizer),
                "_restSites")?.GetValue(synchronizer) is not IList restSites)
        {
            throw new InvalidDataException("无法读取休整点同步器状态。");
        }
        RunState runState = RunManager.Instance.DebugOnlyGetState() ??
            throw new InvalidDataException("对局状态不存在。");
        for (int i = 0; i < restSites.Count && i < runState.Players.Count; i++)
        {
            object state = restSites[i]!;
            List<RestSiteOption> options =
                (List<RestSiteOption>)(AccessTools.Field(
                    state.GetType(),
                    "options")?.GetValue(state) ?? new List<RestSiteOption>());
            object? completion = AccessTools.Field(
                state.GetType(),
                "completionTaskSource")?.GetValue(state);
            bool completed = completion?.GetType().GetProperty("Task")
                ?.GetValue(completion) is Task { IsCompleted: true };
            object? lastChosen = AccessTools.Field(
                state.GetType(),
                "lastChosenOptionIndex")?.GetValue(state);
            result.restPlayers.Add(new RelayRestPlayerResumeState
            {
                playerId = runState.Players[i].NetId,
                completed = completed,
                lastChosenOptionIndex =
                    lastChosen is uint index ? (int)index : -1,
                optionIds = options.Select(option => option.OptionId).ToList()
            });
        }
    }

    private static void CaptureShopRoom(ref RelayRoomResumeState result)
    {
        MerchantSynchronizer synchronizer =
            RunManager.Instance.MerchantSynchronizer;
        RunState run = RunManager.Instance.DebugOnlyGetState()
            ?? throw new InvalidDataException("采集商店库存时没有对局。");
        if (AccessTools.Field(
                typeof(MerchantSynchronizer),
                "_inventories")?.GetValue(synchronizer) is not List<MerchantInventory> inventories ||
            inventories.Count != run.Players.Count ||
            inventories.Any(inventory => inventory.IsBlitzShop != (run.GameMode == GameMode.Blitz)))
        {
            throw new InvalidDataException("无法读取商店同步器状态。");
        }
        bool basePrices = RelayPendingDeckChoice.Capture() is
            { Operation: RelayPendingDeckChoice.Kind.Remove or RelayPendingDeckChoice.Kind.BuyRelic };
        foreach (MerchantInventory inventory in inventories)
        {
            RelayShopPlayerResumeState playerState = new()
            {
                playerId = inventory.Player.NetId,
                isBlitz = inventory.IsBlitzShop,
                blitzChoicesRemaining = inventory.BlitzChoicesRemaining,
                entries = inventory.IsBlitzShop ? RelayBlitzShopResync.CaptureEntries(inventory) : new()
            };
            if (playerState.isBlitz)
            {
                result.shopPlayers.Add(playerState);
                continue;
            }
            AddShopEntries(
                playerState,
                inventory.CharacterCardEntries,
                0, basePrices);
            AddShopEntries(
                playerState,
                inventory.ColorlessCardEntries,
                1, basePrices);
            AddShopEntries(playerState, inventory.RelicEntries, 2, basePrices);
            AddShopEntries(playerState, inventory.PotionEntries, 3, basePrices);
            if (inventory.CardRemovalEntry is { } removal)
            {
                playerState.entries.Add(new RelayShopEntryResumeState
                {
                    category = 4,
                    index = 0,
                    stocked = removal.IsStocked,
                    used = removal.Used,
                    cost = CaptureMerchantPrice(removal, basePrices)
                });
            }
            result.shopPlayers.Add(playerState);
        }
    }

    private static void AddShopEntries<T>(
        RelayShopPlayerResumeState playerState,
        IReadOnlyList<T> entries,
        int category,
        bool basePrices)
        where T : MerchantEntry
    {
        for (int i = 0; i < entries.Count; i++)
        {
            MerchantEntry entry = entries[i];
            RelayShopEntryResumeState state = new()
            {
                category = category,
                index = i,
                stocked = entry.IsStocked,
                cost = CaptureMerchantPrice(entry, basePrices)
            };
            switch (entry)
            {
                case MerchantCardEntry card when card.CreationResult != null:
                    state.hasCard = true;
                    state.card = card.CreationResult.Card.ToSerializable();
                    state.onSale = card.IsOnSale;
                    break;
                case MerchantRelicEntry relic when relic.Model != null:
                    state.hasModel = relic.IsStocked;
                    state.modelId = relic.Model.Id;
                    break;
                case MerchantPotionEntry potion when potion.Model != null:
                    state.hasModel = potion.IsStocked;
                    state.modelId = potion.Model.Id;
                    break;
            }
            playerState.entries.Add(state);
        }
    }

    private static int CaptureMerchantPrice(MerchantEntry entry, bool basePrice) =>
        basePrice ? (int)AccessTools.Field(typeof(MerchantEntry), "_cost").GetValue(entry)! : entry.Cost;

    private static void CaptureTreasureRoom(ref RelayRoomResumeState result)
    {
        TreasureRoomRelicSynchronizer synchronizer =
            RunManager.Instance.TreasureRoomRelicSynchronizer;
        if (synchronizer.CurrentRelics == null)
        {
            if (RunManager.Instance.DebugOnlyGetState() is not { CurrentRoom: TreasureRoom room } run ||
                !RelaySettledTreasureResync.CanCapture(room, run))
            {
                throw new InvalidDataException("宝箱奖励或结算界面尚未就绪。");
            }
            result.treasureProceedState = RelaySettledTreasureResync.ProceedStateValue;
            return;
        }
        result.treasureRelics = synchronizer.CurrentRelics
            .Select(relic => relic.Id)
            .ToList();
        result.treasureRounds =
            (int)(AccessTools.Field(
                typeof(TreasureRoomRelicSynchronizer),
                "_rounds")?.GetValue(synchronizer) ?? 0);
        result.treasureCurrentRound =
            (int)(AccessTools.Field(
                typeof(TreasureRoomRelicSynchronizer),
                "_currentRound")?.GetValue(synchronizer) ?? 0);
        if (AccessTools.Field(
                typeof(TreasureRoomRelicSynchronizer),
                "_votes")?.GetValue(synchronizer) is IList votes)
        {
            RunState runState = RunManager.Instance.DebugOnlyGetState()!;
            for (int i = 0; i < votes.Count && i < runState.Players.Count; i++)
            {
                object vote = votes[i]!;
                result.treasureVotes.Add(new RelayTreasureVoteResumeState
                {
                    playerId = runState.Players[i].NetId,
                    received =
                        AccessTools.Field(vote.GetType(), "voteReceived")
                            ?.GetValue(vote) is true,
                    relicIndex =
                        AccessTools.Field(vote.GetType(), "index")
                            ?.GetValue(vote) is int index
                            ? index
                            : -1
                });
            }
        }
        if (NRun.Instance?.TreasureRoom is { } node)
        {
            result.treasureCollectionOpen =
                AccessTools.Field(typeof(NTreasureRoom), "_isRelicCollectionOpen")
                    ?.GetValue(node) is true;
            result.treasureProceedState =
                (int)(AccessTools.Field(
                    typeof(NTreasureRoom),
                    "_proceedButtonState")?.GetValue(node) ?? 0);
        }
    }

    private static MerchantInventory BuildMerchantInventory(
        Player player,
        RelayShopPlayerResumeState state)
    {
        List<MerchantCardEntry> characterCards = new();
        List<MerchantCardEntry> colorlessCards = new();
        List<MerchantRelicEntry> relics = new();
        List<MerchantPotionEntry> potions = new();
        MerchantCardRemovalEntry? removal = null;
        foreach (RelayShopEntryResumeState entry in state.entries ?? new())
        {
            switch (entry.category)
            {
                case 0:
                case 1:
                {
                    MerchantCardEntry card = new(
                        player,
                        Array.Empty<CardModel>(),
                        CardType.Attack);
                    if (entry.hasCard)
                    {
                        AccessTools.PropertySetter(
                                typeof(MerchantCardEntry),
                                nameof(MerchantCardEntry.CreationResult))
                            ?.Invoke(card, new object[]
                            {
                                new CardCreationResult(
                                    player.RunState.LoadCard(
                                        entry.card,
                                        player))
                            });
                    }
                    if (entry.onSale)
                    {
                        AccessTools.PropertySetter(
                                typeof(MerchantCardEntry),
                                nameof(MerchantCardEntry.IsOnSale))
                            ?.Invoke(card, new object[] { true });
                    }
                    SetMerchantCost(card, entry.cost);
                    (entry.category == 0
                            ? characterCards
                            : colorlessCards)
                        .Add(card);
                    break;
                }
                case 2:
                {
                    RelicModel model = entry.hasModel
                        ? ModelDb.GetById<RelicModel>(entry.modelId).ToMutable()
                        : ModelDb.Relic<MegaCrit.Sts2.Core.Models.Relics.Anchor>()
                            .ToMutable();
                    MerchantRelicEntry relic = new(model, player);
                    if (!entry.stocked)
                    {
                        ClearMerchantEntry(relic);
                    }
                    SetMerchantCost(relic, entry.cost);
                    relics.Add(relic);
                    break;
                }
                case 3:
                {
                    PotionModel model = entry.hasModel
                        ? ModelDb.GetById<PotionModel>(entry.modelId).ToMutable()
                        : ModelDb.Potion<MegaCrit.Sts2.Core.Models.Potions.BlockPotion>()
                            .ToMutable();
                    MerchantPotionEntry potion = new(model, player);
                    if (!entry.stocked)
                    {
                        ClearMerchantEntry(potion);
                    }
                    SetMerchantCost(potion, entry.cost);
                    potions.Add(potion);
                    break;
                }
                case 4:
                {
                    removal = new MerchantCardRemovalEntry(player);
                    AccessTools.PropertySetter(
                            typeof(MerchantCardRemovalEntry),
                            nameof(MerchantCardRemovalEntry.Used))
                        ?.Invoke(removal, new object[] { entry.used });
                    SetMerchantCost(removal, entry.cost);
                    break;
                }
            }
        }
        MerchantInventory inventory = new(
            player,
            characterCards,
            colorlessCards,
            relics,
            potions,
            removal,
            new List<BlitzMerchantEntry>())
        {
            BlitzChoicesRemaining = state.blitzChoicesRemaining
        };
        WireMerchantInventory(inventory);
        return inventory;
    }

    private static void SetMerchantCost(MerchantEntry entry, int cost)
    {
        AccessTools.Field(typeof(MerchantEntry), "_cost")
            ?.SetValue(entry, cost);
    }

    private static void ClearMerchantEntry(MerchantEntry entry)
    {
        AccessTools.Method(entry.GetType(), "ClearAfterPurchase", Type.EmptyTypes)
            ?.Invoke(entry, Array.Empty<object>());
    }

    internal static void WireMerchantInventory(MerchantInventory inventory)
    {
        MethodInfo update = AccessTools.Method(
            typeof(MerchantInventory),
            "UpdateEntries") ??
            throw new InvalidDataException("无法定位商店库存刷新方法。");
        var handler = update.CreateDelegate<Action<PurchaseStatus, MerchantEntry>>(inventory);
        uint slot = 0;
        foreach (MerchantEntry entry in inventory.AllEntries)
        {
            entry.Id = slot++;
            entry.PurchaseCompleted += handler;
        }
    }

    private static List<TreasureRoomRelicSynchronizer.PlayerVote>
        BuildTreasureVotes(IReadOnlyList<RelayTreasureVoteResumeState> saved)
    {
        List<TreasureRoomRelicSynchronizer.PlayerVote> votes = new();
        foreach (RelayTreasureVoteResumeState vote in saved)
        {
            votes.Add(new TreasureRoomRelicSynchronizer.PlayerVote
            {
                index = vote.relicIndex >= 0 ? vote.relicIndex : null,
                voteReceived = vote.received
            });
        }
        return votes;
    }

    private static async Task RestoreEventStateAsync(
        RelayRoomResumeState state)
    {
        DateTime deadline = DateTime.UtcNow.AddSeconds(8);
        while (DateTime.UtcNow < deadline)
        {
            EventSynchronizer synchronizer =
                RunManager.Instance.EventSynchronizer;
            if (TryGetEventModels(synchronizer) is { } events &&
                events.Count >= state.eventPlayers.Count)
            {
                for (int i = 0; i < state.eventPlayers.Count; i++)
                {
                    EventModel eventModel = events[i];
                    RelayEventPlayerResumeState saved =
                        state.eventPlayers[i];
                    if (eventModel.CurrentOptions.Count == 0 &&
                        saved.optionKeys.Count > 0)
                    {
                        await Task.Delay(50);
                        goto Retry;
                    }
                    string description =
                        eventModel.Description?.LocEntryKey ?? string.Empty;
                    List<string> options = eventModel.CurrentOptions
                        .Select(option => option.TextKey)
                        .ToList();
                    if (description != saved.descriptionKey ||
                        !options.SequenceEqual(saved.optionKeys))
                    {
                        throw new InvalidDataException(
                            "事件初始页恢复校验失败。");
                    }
                }
                if (AccessTools.Field(
                        typeof(EventSynchronizer),
                        "_playerVotes")?.GetValue(synchronizer) is IList votes)
                {
                    for (int i = 0;
                         i < votes.Count && i < state.eventPlayers.Count;
                         i++)
                    {
                        RelayEventPlayerResumeState saved =
                            state.eventPlayers[i];
                        votes[i] = saved.voteIndex >= 0
                            ? (uint)saved.voteIndex
                            : null;
                    }
                }
                RelayLog.Info(
                    $"恢复事件初始页：{state.eventPlayers.Count} 名玩家。");
                return;
            }
        Retry:
            await Task.Delay(50);
        }
        throw new TimeoutException("等待事件初始页恢复超时。");
    }

    private static async Task RestoreOpenTreasureAsync()
    {
        await Task.Delay(100);
        if (NRun.Instance?.TreasureRoom is not { } room)
        {
            throw new InvalidDataException("宝箱房间尚未准备完成。");
        }
        MethodInfo? open = AccessTools.Method(typeof(NTreasureRoom), "OpenChest");
        if (open?.Invoke(room, Array.Empty<object>()) is Task task)
        {
            _ = MegaCrit.Sts2.Core.Helpers.TaskHelper.RunSafely(task);
        }
        await Task.Delay(100);
    }

    private static List<ulong> ReadPlayerIds(object? turnState, string property)
    {
        if (turnState?.GetType().GetProperty(property)?.GetValue(turnState)
            is not IEnumerable<Player> players)
        {
            return new List<ulong>();
        }
        return players
            .Select(player => player.NetId)
            .Distinct()
            .Order()
            .ToList();
    }

    private static void RestorePlayerIds(
        object turnState,
        string property,
        CombatState combat,
        IReadOnlyList<ulong>? playerIds)
    {
        object? value = turnState.GetType().GetProperty(property)?.GetValue(turnState);
        switch (value)
        {
            case ICollection<Player> collection:
                collection.Clear();
                foreach (ulong playerId in playerIds ?? Array.Empty<ulong>())
                {
                    Player? player = combat.Players.FirstOrDefault(
                        candidate => candidate.NetId == playerId);
                    if (player != null)
                    {
                        collection.Add(player);
                    }
                }
                break;
        }
    }

    private static void SetTurnStateBoolean(
        object turnState,
        string property,
        bool value)
    {
        turnState.GetType().GetProperty(property)?.SetValue(turnState, value);
    }
}

internal static class RelayRoomStateRestorerPatches
{
    [HarmonyPatch(
        typeof(AbstractRoom),
        nameof(AbstractRoom.FromSerializable))]
    private static class CreateRestoredRoomPatch
    {
        private static bool Prefix(
            SerializableRoom? serializableRoom,
            IRunState? runState,
            ref AbstractRoom? __result)
        {
            if (serializableRoom == null ||
                !RelayStateRestorer.TryCreateRoom(
                    serializableRoom,
                    runState,
                    out AbstractRoom? room))
            {
                return true;
            }
            __result = room;
            return false;
        }
    }

    [HarmonyPatch(
        typeof(MerchantSynchronizer),
        nameof(MerchantSynchronizer.OnMerchantEntered))]
    private static class RestoreMerchantInventoryPatch
    {
        private static void Prefix(ref List<MerchantInventory>? inventories)
        {
            if (RelayStateRestorer.BuildRestoredShopInventories() is { } restored)
            {
                inventories = restored;
                RelayLog.Info($"恢复商店库存：{restored.Count} 名玩家。");
            }
        }
    }

    [HarmonyPatch(
        typeof(RestSiteSynchronizer),
        nameof(RestSiteSynchronizer.BeginRestSite))]
    private static class RestoreRestSitePatch
    {
        private static void Postfix(RestSiteSynchronizer __instance)
        {
            RelayStateRestorer.RestoreRestSiteState(__instance);
        }
    }

    [HarmonyPatch(
        typeof(TreasureRoomRelicSynchronizer),
        nameof(TreasureRoomRelicSynchronizer.BeginRelicPicking))]
    private static class RestoreTreasureRelicsPatch
    {
        private static bool Prefix(TreasureRoomRelicSynchronizer __instance) =>
            !RelayStateRestorer.RestoreTreasureState(__instance);
    }

    [HarmonyPatch(
        typeof(TreasureRoom),
        nameof(TreasureRoom.DoNormalRewards))]
    private static class SuppressTreasureGoldPatch
    {
        private static bool Prefix(TreasureRoom __instance, ref Task<int> __result)
        {
            if (!RelayStateRestorer.IsAwaitingRoom(RoomType.Treasure) && !RelaySettledTreasureResync.IsRestored(__instance))
            {
                return true;
            }
            __result = Task.FromResult(0);
            return false;
        }
    }

    [HarmonyPatch(
        typeof(TreasureRoom),
        nameof(TreasureRoom.DoExtraRewardsIfNeeded))]
    private static class SuppressTreasureExtraRewardsPatch
    {
        private static bool Prefix(TreasureRoom __instance, ref Task __result)
        {
            if (!RelayStateRestorer.IsAwaitingRoom(RoomType.Treasure) && !RelaySettledTreasureResync.IsRestored(__instance))
            {
                return true;
            }
            __result = Task.CompletedTask;
            return false;
        }
    }
}

internal sealed class RelayTurnControlSnapshot
{
    public List<ulong> ReadyToEndTurn { get; init; } = new();
    public List<ulong> CannotUnEndTurn { get; init; } = new();
    public List<ulong> ReadyToBeginEnemyTurn { get; init; } = new();
    public List<ulong> TakingExtraTurn { get; init; } = new();
    public bool PlayerActionsDisabled { get; init; }
    public bool EndingPlayerTurnPhaseOne { get; init; }
    public bool EndingPlayerTurnPhaseTwo { get; init; }
    public bool EnemyTurnStarted { get; init; }

    public static string Fingerprint(RelayTurnControlSnapshot state)
    {
        string value = string.Join(
            "|",
            string.Join(",", state.ReadyToEndTurn),
            string.Join(",", state.CannotUnEndTurn),
            string.Join(",", state.ReadyToBeginEnemyTurn),
            string.Join(",", state.TakingExtraTurn),
            state.EndingPlayerTurnPhaseOne,
            state.EndingPlayerTurnPhaseTwo,
            state.EnemyTurnStarted);
        byte[] hash = System.Security.Cryptography.SHA256.HashData(
            System.Text.Encoding.UTF8.GetBytes(value));
        return Convert.ToHexString(hash);
    }
}

internal sealed record RelayPlayerTurnPhase(
    ulong PlayerId,
    int TurnNumber,
    PlayerTurnPhase Phase);
