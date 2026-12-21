using MegaCrit.Sts2.Core.Combat;
using MegaCrit.Sts2.Core.Entities.Merchant;
using MegaCrit.Sts2.Core.Logging;
using MegaCrit.Sts2.Core.Models;
using MegaCrit.Sts2.Core.Multiplayer.Serialization;
using MegaCrit.Sts2.Core.Multiplayer.Transport;
using MegaCrit.Sts2.Core.Rooms;
using MegaCrit.Sts2.Core.Runs;
using MegaCrit.Sts2.Core.Saves.Runs;

namespace Sts2RelayOptimizer;

internal struct RelayMonsterResumeState : IPacketSerializable
{
    public ulong playerId;
    public string monsterId;
    public int ordinal;
    public string nextMoveId;
    public List<string> stateLog;

    public void Serialize(PacketWriter writer)
    {
        writer.WriteULong(playerId);
        writer.WriteString(monsterId ?? string.Empty);
        writer.WriteInt(ordinal);
        writer.WriteString(nextMoveId ?? string.Empty);
        List<string> log = stateLog ?? new List<string>();
        writer.WriteInt(log.Count);
        foreach (string stateId in log)
        {
            writer.WriteString(stateId);
        }
    }

    public void Deserialize(PacketReader reader)
    {
        playerId = reader.ReadULong();
        monsterId = reader.ReadString();
        ordinal = reader.ReadInt();
        nextMoveId = reader.ReadString();
        int count = reader.ReadInt();
        stateLog = new List<string>(Math.Max(0, count));
        for (int i = 0; i < count; i++)
        {
            stateLog.Add(reader.ReadString());
        }
    }
}

internal struct RelayMapVoteState : IPacketSerializable
{
    public bool hasVote;
    public int mapGenerationCount;
    public int col;
    public int row;

    public void Serialize(PacketWriter writer)
    {
        writer.WriteBool(hasVote);
        writer.WriteInt(mapGenerationCount);
        writer.WriteInt(col);
        writer.WriteInt(row);
    }

    public void Deserialize(PacketReader reader)
    {
        hasVote = reader.ReadBool();
        mapGenerationCount = reader.ReadInt();
        col = reader.ReadInt();
        row = reader.ReadInt();
    }
}

internal struct RelayMapDrawingModeState : IPacketSerializable
{
    public ulong playerId;
    public int mode;

    public void Serialize(PacketWriter writer)
    {
        writer.WriteULong(playerId);
        writer.WriteInt(mode);
    }

    public void Deserialize(PacketReader reader)
    {
        playerId = reader.ReadULong();
        mode = reader.ReadInt();
    }
}

internal struct RelayCombatCardIdState : IPacketSerializable
{
    public ulong playerId;
    public int pileType;
    public int cardIndex;
    public uint cardId;

    public void Serialize(PacketWriter writer)
    {
        writer.WriteULong(playerId);
        writer.WriteInt(pileType);
        writer.WriteInt(cardIndex);
        writer.WriteUInt(cardId);
    }

    public void Deserialize(PacketReader reader)
    {
        playerId = reader.ReadULong();
        pileType = reader.ReadInt();
        cardIndex = reader.ReadInt();
        cardId = reader.ReadUInt();
    }
}

internal struct RelayRewardSetResumeState : IPacketSerializable
{
    public int id;
    public bool disallowSkipping;
    public bool terminal;
    public List<SerializableReward> rewards;

    public void Serialize(PacketWriter writer)
    {
        writer.WriteInt(id);
        writer.WriteBool(disallowSkipping);
        writer.WriteBool(terminal);
        List<SerializableReward> values = rewards ?? new();
        writer.WriteInt(values.Count);
        foreach (SerializableReward reward in values)
        {
            writer.Write(reward);
        }
    }

    public void Deserialize(PacketReader reader)
    {
        id = reader.ReadInt();
        disallowSkipping = reader.ReadBool();
        terminal = reader.ReadBool();
        int count = reader.ReadInt();
        rewards = new List<SerializableReward>(Math.Max(0, count));
        for (int i = 0; i < count; i++)
        {
            rewards.Add(reader.Read<SerializableReward>());
        }
    }
}

internal struct RelayPlayerRewardsResumeState : IPacketSerializable
{
    public ulong playerId;
    public int nextRewardId;
    public List<RelayRewardSetResumeState> activeSets;

    public void Serialize(PacketWriter writer)
    {
        writer.WriteULong(playerId);
        writer.WriteInt(nextRewardId);
        List<RelayRewardSetResumeState> values = activeSets ?? new();
        writer.WriteInt(values.Count);
        foreach (RelayRewardSetResumeState value in values)
        {
            writer.Write(value);
        }
    }

    public void Deserialize(PacketReader reader)
    {
        playerId = reader.ReadULong();
        nextRewardId = reader.ReadInt();
        int count = reader.ReadInt();
        activeSets = new List<RelayRewardSetResumeState>(
            Math.Max(0, count));
        for (int i = 0; i < count; i++)
        {
            activeSets.Add(reader.Read<RelayRewardSetResumeState>());
        }
    }
}

internal struct RelayRestPlayerResumeState : IPacketSerializable
{
    public ulong playerId;
    public bool completed;
    public int lastChosenOptionIndex;
    public List<string> optionIds;

    public void Serialize(PacketWriter writer)
    {
        writer.WriteULong(playerId);
        writer.WriteBool(completed);
        writer.WriteInt(lastChosenOptionIndex);
        List<string> values = optionIds ?? new();
        writer.WriteInt(values.Count);
        foreach (string value in values)
        {
            writer.WriteString(value ?? string.Empty);
        }
    }

    public void Deserialize(PacketReader reader)
    {
        playerId = reader.ReadULong();
        completed = reader.ReadBool();
        lastChosenOptionIndex = reader.ReadInt();
        int count = reader.ReadInt();
        optionIds = new List<string>(Math.Max(0, count));
        for (int i = 0; i < count; i++)
        {
            optionIds.Add(reader.ReadString());
        }
    }
}

internal struct RelayShopEntryResumeState : IPacketSerializable
{
    public int category;
    public int index;
    public bool stocked;
    public bool onSale;
    public bool used;
    public bool hasCard;
    public bool hasModel;
    public int cost;
    public ModelId modelId;
    public SerializableCard card;
    public BlitzMerchantEntryType blitzType;
    public int blitzAmount;

    public void Serialize(PacketWriter writer)
    {
        writer.WriteInt(category);
        writer.WriteInt(index);
        writer.WriteBool(stocked);
        writer.WriteBool(onSale);
        writer.WriteBool(used);
        writer.WriteBool(hasCard);
        writer.WriteBool(hasModel);
        writer.WriteInt(cost);
        if (hasModel)
        {
            writer.WriteString(modelId.Category ?? string.Empty);
            writer.WriteString(modelId.Entry ?? string.Empty);
        }
        if (hasCard)
        {
            writer.Write(card);
        }
        if (category == RelayBlitzShopResync.EntryCategory)
        {
            writer.WriteEnum(blitzType);
            writer.WriteInt(blitzAmount);
        }
    }

    public void Deserialize(PacketReader reader)
    {
        category = reader.ReadInt();
        index = reader.ReadInt();
        stocked = reader.ReadBool();
        onSale = reader.ReadBool();
        used = reader.ReadBool();
        hasCard = reader.ReadBool();
        hasModel = reader.ReadBool();
        cost = reader.ReadInt();
        if (hasModel)
        {
            modelId = new ModelId(
                reader.ReadString(),
                reader.ReadString());
        }
        if (hasCard)
        {
            card = reader.Read<SerializableCard>();
        }
        if (category == RelayBlitzShopResync.EntryCategory)
        {
            blitzType = reader.ReadEnum<BlitzMerchantEntryType>();
            blitzAmount = reader.ReadInt();
        }
    }
}

internal struct RelayShopPlayerResumeState : IPacketSerializable
{
    public ulong playerId;
    public bool isBlitz;
    public int blitzChoicesRemaining;
    public List<RelayShopEntryResumeState> entries;

    public void Serialize(PacketWriter writer)
    {
        writer.WriteULong(playerId);
        writer.WriteBool(isBlitz);
        writer.WriteInt(blitzChoicesRemaining);
        List<RelayShopEntryResumeState> values = entries ?? new();
        writer.WriteInt(values.Count);
        foreach (RelayShopEntryResumeState value in values)
        {
            writer.Write(value);
        }
    }

    public void Deserialize(PacketReader reader)
    {
        playerId = reader.ReadULong();
        isBlitz = reader.ReadBool();
        blitzChoicesRemaining = reader.ReadInt();
        int count = reader.ReadInt();
        entries = new List<RelayShopEntryResumeState>(
            Math.Max(0, count));
        for (int i = 0; i < count; i++)
        {
            entries.Add(reader.Read<RelayShopEntryResumeState>());
        }
    }
}

internal struct RelayTreasureVoteResumeState : IPacketSerializable
{
    public ulong playerId;
    public bool received;
    public int relicIndex;

    public void Serialize(PacketWriter writer)
    {
        writer.WriteULong(playerId);
        writer.WriteBool(received);
        writer.WriteInt(relicIndex);
    }

    public void Deserialize(PacketReader reader)
    {
        playerId = reader.ReadULong();
        received = reader.ReadBool();
        relicIndex = reader.ReadInt();
    }
}

internal struct RelayEventPlayerResumeState : IPacketSerializable
{
    public ulong playerId;
    public bool finished;
    public string descriptionKey;
    public List<string> optionKeys;
    public int voteIndex;
    public bool voteReceived;

    public void Serialize(PacketWriter writer)
    {
        writer.WriteULong(playerId);
        writer.WriteBool(finished);
        writer.WriteString(descriptionKey ?? string.Empty);
        List<string> options = optionKeys ?? new();
        writer.WriteInt(options.Count);
        foreach (string option in options)
        {
            writer.WriteString(option ?? string.Empty);
        }
        writer.WriteInt(voteIndex);
        writer.WriteBool(voteReceived);
    }

    public void Deserialize(PacketReader reader)
    {
        playerId = reader.ReadULong();
        finished = reader.ReadBool();
        descriptionKey = reader.ReadString();
        int count = reader.ReadInt();
        optionKeys = new List<string>(Math.Max(0, count));
        for (int i = 0; i < count; i++)
        {
            optionKeys.Add(reader.ReadString());
        }
        voteIndex = reader.ReadInt();
        voteReceived = reader.ReadBool();
    }
}

internal struct RelayRoomResumeState : IPacketSerializable
{
    public RoomType roomType;
    public string fingerprint;
    public bool eventInitialPage;
    public List<RelayEventPlayerResumeState> eventPlayers;
    public List<RelayRestPlayerResumeState> restPlayers;
    public List<RelayShopPlayerResumeState> shopPlayers;
    public List<ModelId> treasureRelics;
    public List<RelayTreasureVoteResumeState> treasureVotes;
    public int treasureRounds;
    public int treasureCurrentRound;
    public bool treasureCollectionOpen;
    public int treasureProceedState;

    public void Serialize(PacketWriter writer)
    {
        writer.WriteEnum(roomType);
        writer.WriteString(fingerprint ?? string.Empty);
        writer.WriteBool(eventInitialPage);
        List<RelayEventPlayerResumeState> events = eventPlayers ?? new();
        writer.WriteInt(events.Count);
        foreach (RelayEventPlayerResumeState value in events)
        {
            writer.Write(value);
        }
        List<RelayRestPlayerResumeState> rests = restPlayers ?? new();
        writer.WriteInt(rests.Count);
        foreach (RelayRestPlayerResumeState value in rests)
        {
            writer.Write(value);
        }
        List<RelayShopPlayerResumeState> shops = shopPlayers ?? new();
        writer.WriteInt(shops.Count);
        foreach (RelayShopPlayerResumeState value in shops)
        {
            writer.Write(value);
        }
        List<ModelId> relics = treasureRelics ?? new();
        writer.WriteInt(relics.Count);
        foreach (ModelId relic in relics)
        {
            writer.WriteString(relic.Category ?? string.Empty);
            writer.WriteString(relic.Entry ?? string.Empty);
        }
        List<RelayTreasureVoteResumeState> votes =
            treasureVotes ?? new();
        writer.WriteInt(votes.Count);
        foreach (RelayTreasureVoteResumeState value in votes)
        {
            writer.Write(value);
        }
        writer.WriteInt(treasureRounds);
        writer.WriteInt(treasureCurrentRound);
        writer.WriteBool(treasureCollectionOpen);
        writer.WriteInt(treasureProceedState);
    }

    public void Deserialize(PacketReader reader)
    {
        roomType = reader.ReadEnum<RoomType>();
        fingerprint = reader.ReadString();
        eventInitialPage = reader.ReadBool();
        int eventCount = reader.ReadInt();
        eventPlayers = new List<RelayEventPlayerResumeState>(
            Math.Max(0, eventCount));
        for (int i = 0; i < eventCount; i++)
        {
            eventPlayers.Add(reader.Read<RelayEventPlayerResumeState>());
        }
        int restCount = reader.ReadInt();
        restPlayers = new List<RelayRestPlayerResumeState>(
            Math.Max(0, restCount));
        for (int i = 0; i < restCount; i++)
        {
            restPlayers.Add(reader.Read<RelayRestPlayerResumeState>());
        }
        int shopCount = reader.ReadInt();
        shopPlayers = new List<RelayShopPlayerResumeState>(
            Math.Max(0, shopCount));
        for (int i = 0; i < shopCount; i++)
        {
            shopPlayers.Add(reader.Read<RelayShopPlayerResumeState>());
        }
        int relicCount = reader.ReadInt();
        treasureRelics = new List<ModelId>(Math.Max(0, relicCount));
        for (int i = 0; i < relicCount; i++)
        {
            treasureRelics.Add(new ModelId(
                reader.ReadString(),
                reader.ReadString()));
        }
        int voteCount = reader.ReadInt();
        treasureVotes = new List<RelayTreasureVoteResumeState>(
            Math.Max(0, voteCount));
        for (int i = 0; i < voteCount; i++)
        {
            treasureVotes.Add(reader.Read<RelayTreasureVoteResumeState>());
        }
        treasureRounds = reader.ReadInt();
        treasureCurrentRound = reader.ReadInt();
        treasureCollectionOpen = reader.ReadBool();
        treasureProceedState = reader.ReadInt();
    }
}

internal enum RelayMapResumeMode : byte
{
    None,
    Selection,
    CompletedRoom
}

internal struct RelayRunResumeMessage : INetMessage
{
    public long runStartTime;
    public uint nextChecksumId;
    public uint nextActionId;
    public uint nextHookId;
    public uint nextCombatCardId;
    public List<RelayCombatCardIdState> combatCardIds;
    public string combatCardFingerprint;
    public int combatRound;
    public CombatSide currentSide;
    public List<RelayMonsterResumeState> monsters;
    public List<ulong> activePlayers;
    public List<ulong> readyToEndTurn;
    public List<ulong> cannotUnEndTurn;
    public List<ulong> readyToBeginEnemyTurn;
    public List<ulong> takingExtraTurn;
    public bool playerActionsDisabled;
    public bool endingPlayerTurnPhaseOne;
    public bool endingPlayerTurnPhaseTwo;
    public bool enemyTurnStarted;
    public string turnControlFingerprint;
    public int mapGenerationCount;
    public MapLocation mapVoteSource;
    public List<RelayMapVoteState> mapVotes;
    public List<RelayMapDrawingModeState> mapDrawingModes;
    public List<RelayPlayerRewardsResumeState> rewards;
    public RelayRoomResumeState room;
    public RelayMapResumeMode mapResumeMode;
    public RelayActChangeResumeState? actChange;

    public bool ShouldBroadcast => false;

    public NetTransferMode Mode => NetTransferMode.Reliable;

    public LogLevel LogLevel => LogLevel.Info;

    public bool ShouldBuffer => false;

    public void Serialize(PacketWriter writer)
    {
        writer.WriteLong(runStartTime);
        writer.WriteUInt(nextChecksumId);
        writer.WriteUInt(nextActionId);
        writer.WriteUInt(nextHookId);
        writer.WriteUInt(nextCombatCardId);
        List<RelayCombatCardIdState> cardIds = combatCardIds ?? new();
        writer.WriteInt(cardIds.Count);
        foreach (RelayCombatCardIdState cardId in cardIds)
        {
            writer.Write(cardId);
        }
        writer.WriteString(combatCardFingerprint ?? string.Empty);
        writer.WriteInt(combatRound);
        writer.WriteEnum(currentSide);
        List<RelayMonsterResumeState> values = monsters ?? new();
        writer.WriteInt(values.Count);
        foreach (RelayMonsterResumeState value in values)
        {
            writer.Write(value);
        }
        List<ulong> players = activePlayers ?? new();
        writer.WriteInt(players.Count);
        foreach (ulong playerId in players)
        {
            writer.WriteULong(playerId);
        }
        WriteIds(writer, readyToEndTurn);
        WriteIds(writer, cannotUnEndTurn);
        WriteIds(writer, readyToBeginEnemyTurn);
        WriteIds(writer, takingExtraTurn);
        writer.WriteBool(playerActionsDisabled);
        writer.WriteBool(endingPlayerTurnPhaseOne);
        writer.WriteBool(endingPlayerTurnPhaseTwo);
        writer.WriteBool(enemyTurnStarted);
        writer.WriteString(turnControlFingerprint ?? string.Empty);
        writer.WriteInt(mapGenerationCount);
        writer.Write(mapVoteSource);
        List<RelayMapVoteState> votes = mapVotes ?? new();
        writer.WriteInt(votes.Count);
        foreach (RelayMapVoteState vote in votes)
        {
            writer.Write(vote);
        }
        List<RelayMapDrawingModeState> modes = mapDrawingModes ?? new();
        writer.WriteInt(modes.Count);
        foreach (RelayMapDrawingModeState mode in modes)
        {
            writer.Write(mode);
        }
        List<RelayPlayerRewardsResumeState> rewardStates = rewards ?? new();
        writer.WriteInt(rewardStates.Count);
        foreach (RelayPlayerRewardsResumeState state in rewardStates)
        {
            writer.Write(state);
        }
        writer.Write(room);
        if (mapResumeMode != RelayMapResumeMode.None || actChange != null)
        {
            writer.WriteByte((byte)mapResumeMode);
        }
        if (actChange is { } change)
        {
            writer.WriteInt(change.ActIndex);
            writer.WriteInt(change.LastTransitioningActIndex);
            WriteIds(writer, change.ReadyPlayerIds);
        }
    }

    public void Deserialize(PacketReader reader)
    {
        runStartTime = reader.ReadLong();
        nextChecksumId = reader.ReadUInt();
        nextActionId = reader.ReadUInt();
        nextHookId = reader.ReadUInt();
        nextCombatCardId = reader.ReadUInt();
        int cardIdCount = reader.ReadInt();
        combatCardIds = new List<RelayCombatCardIdState>(
            Math.Max(0, cardIdCount));
        for (int i = 0; i < cardIdCount; i++)
        {
            combatCardIds.Add(reader.Read<RelayCombatCardIdState>());
        }
        combatCardFingerprint = reader.ReadString();
        combatRound = reader.ReadInt();
        currentSide = reader.ReadEnum<CombatSide>();
        int count = reader.ReadInt();
        monsters = new List<RelayMonsterResumeState>(Math.Max(0, count));
        for (int i = 0; i < count; i++)
        {
            monsters.Add(reader.Read<RelayMonsterResumeState>());
        }
        int playerCount = reader.ReadInt();
        activePlayers = new List<ulong>(Math.Max(0, playerCount));
        for (int i = 0; i < playerCount; i++)
        {
            activePlayers.Add(reader.ReadULong());
        }
        readyToEndTurn = ReadIds(reader);
        cannotUnEndTurn = ReadIds(reader);
        readyToBeginEnemyTurn = ReadIds(reader);
        takingExtraTurn = ReadIds(reader);
        playerActionsDisabled = reader.ReadBool();
        endingPlayerTurnPhaseOne = reader.ReadBool();
        endingPlayerTurnPhaseTwo = reader.ReadBool();
        enemyTurnStarted = reader.ReadBool();
        turnControlFingerprint = reader.ReadString();
        mapGenerationCount = reader.ReadInt();
        mapVoteSource = reader.Read<MapLocation>();
        int voteCount = reader.ReadInt();
        mapVotes = new List<RelayMapVoteState>(Math.Max(0, voteCount));
        for (int i = 0; i < voteCount; i++)
        {
            mapVotes.Add(reader.Read<RelayMapVoteState>());
        }
        int modeCount = reader.ReadInt();
        mapDrawingModes = new List<RelayMapDrawingModeState>(
            Math.Max(0, modeCount));
        for (int i = 0; i < modeCount; i++)
        {
            mapDrawingModes.Add(reader.Read<RelayMapDrawingModeState>());
        }
        int rewardCount = reader.ReadInt();
        rewards = new List<RelayPlayerRewardsResumeState>(
            Math.Max(0, rewardCount));
        for (int i = 0; i < rewardCount; i++)
        {
            rewards.Add(reader.Read<RelayPlayerRewardsResumeState>());
        }
        room = reader.Read<RelayRoomResumeState>();
        // Legacy messages end here with at most seven padding bits.
        mapResumeMode = reader.Buffer.Length * 8L - reader.BitPosition >= 8
            ? (RelayMapResumeMode)reader.ReadByte() : RelayMapResumeMode.None;
        if (!Enum.IsDefined(mapResumeMode))
        {
            throw new InvalidDataException("未知的地图恢复模式。");
        }
        actChange = null;
        long remainingBits = reader.Buffer.Length * 8L - reader.BitPosition;
        if (remainingBits >= 8)
        {
            const int headerBits = 3 * 32;
            if (remainingBits < headerBits)
            {
                throw new InvalidDataException("换幕准备快照不完整。");
            }
            int actIndex = reader.ReadInt();
            int lastTransition = reader.ReadInt();
            int readyCount = reader.ReadInt();
            if (readyCount <= 0 || readyCount > (remainingBits - headerBits) / 64)
            {
                throw new InvalidDataException("换幕准备快照的玩家数无效。");
            }
            List<ulong> ready = new(readyCount);
            for (int i = 0; i < readyCount; i++)
            {
                ready.Add(reader.ReadULong());
            }
            actChange = new RelayActChangeResumeState(actIndex, lastTransition, ready);
        }
    }

    private static void WriteIds(PacketWriter writer, List<ulong>? ids)
    {
        List<ulong> values = ids ?? new List<ulong>();
        writer.WriteInt(values.Count);
        foreach (ulong id in values)
        {
            writer.WriteULong(id);
        }
    }

    private static List<ulong> ReadIds(PacketReader reader)
    {
        int count = reader.ReadInt();
        List<ulong> ids = new(Math.Max(0, count));
        for (int i = 0; i < count; i++)
        {
            ids.Add(reader.ReadULong());
        }
        return ids;
    }
}

internal struct RelayRunResumeReadyMessage : INetMessage
{
    public long runStartTime;
    public bool success;
    public uint checksum;
    public string detail;
    public string turnControlFingerprint;
    public string roomStateFingerprint;

    public bool ShouldBroadcast => false;

    public NetTransferMode Mode => NetTransferMode.Reliable;

    public LogLevel LogLevel => LogLevel.Info;

    public bool ShouldBuffer => false;

    public void Serialize(PacketWriter writer)
    {
        writer.WriteLong(runStartTime);
        writer.WriteBool(success);
        writer.WriteUInt(checksum);
        writer.WriteString(detail ?? string.Empty);
        writer.WriteString(turnControlFingerprint ?? string.Empty);
        writer.WriteString(roomStateFingerprint ?? string.Empty);
    }

    public void Deserialize(PacketReader reader)
    {
        runStartTime = reader.ReadLong();
        success = reader.ReadBool();
        checksum = reader.ReadUInt();
        detail = reader.ReadString();
        turnControlFingerprint = reader.ReadString();
        roomStateFingerprint = reader.ReadString();
    }
}

internal struct RelayRejoinPauseMessage : INetMessage
{
    public bool paused;
    public string reason;

    public bool ShouldBroadcast => false;

    public NetTransferMode Mode => NetTransferMode.Reliable;

    public LogLevel LogLevel => LogLevel.Info;

    public bool ShouldBuffer => false;

    public void Serialize(PacketWriter writer)
    {
        writer.WriteBool(paused);
        writer.WriteString(reason ?? string.Empty);
    }

    public void Deserialize(PacketReader reader)
    {
        paused = reader.ReadBool();
        reason = reader.ReadString();
    }
}

internal struct RelayResumeBaselineMessage : INetMessage
{
    public uint nextChecksumId;
    public uint nextActionId;
    public uint nextHookId;
    public bool completePendingEndTurn;

    public bool ShouldBroadcast => false;

    public NetTransferMode Mode => NetTransferMode.Reliable;

    public LogLevel LogLevel => LogLevel.Info;

    public bool ShouldBuffer => false;

    public void Serialize(PacketWriter writer)
    {
        writer.WriteUInt(nextChecksumId);
        writer.WriteUInt(nextActionId);
        writer.WriteUInt(nextHookId);
        writer.WriteBool(completePendingEndTurn);
    }

    public void Deserialize(PacketReader reader)
    {
        nextChecksumId = reader.ReadUInt();
        nextActionId = reader.ReadUInt();
        nextHookId = reader.ReadUInt();
        completePendingEndTurn = reader.ReadBool();
    }
}
