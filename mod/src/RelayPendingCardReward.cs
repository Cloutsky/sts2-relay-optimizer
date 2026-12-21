using System.Collections;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Text.Json.Serialization;
using HarmonyLib;
using MegaCrit.Sts2.Core.Context;
using MegaCrit.Sts2.Core.Entities.Cards;
using MegaCrit.Sts2.Core.Entities.Players;
using MegaCrit.Sts2.Core.GameActions.Multiplayer;
using MegaCrit.Sts2.Core.Helpers;
using MegaCrit.Sts2.Core.Models;
using MegaCrit.Sts2.Core.Multiplayer.Game;
using MegaCrit.Sts2.Core.Multiplayer.Serialization;
using MegaCrit.Sts2.Core.Nodes.Screens;
using MegaCrit.Sts2.Core.Nodes.Screens.CardSelection;
using MegaCrit.Sts2.Core.Rewards;
using MegaCrit.Sts2.Core.Rooms;
using MegaCrit.Sts2.Core.Runs;
using MegaCrit.Sts2.Core.Saves.Runs;

namespace Sts2RelayOptimizer;

internal sealed partial class RelayPendingCardReward
{
    internal const string Capability = "sts2_relay_optimizer_pending_card_reward-1";
    internal const string RewardGroupsCapability = "sts2_relay_optimizer_pending_reward_groups-1";
    internal const string ParallelCapability = "sts2_relay_optimizer_parallel_reward_choices-1";
    internal const string AcquiredRelicCapability = "sts2_relay_optimizer_reward_relic_choice-1";
    internal const string StateKey = "sts2_relay_optimizer.pending_card_reward";
    internal sealed record Snapshot(ulong PlayerId, int SetId, int Slot, int SlotCount, uint ChoiceId, string[] Cards)
    {
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public List<RewardGroup>? Groups { get; init; }
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public ChoiceProgress? Progress { get; init; }
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public Snapshot[]? OtherChoices { get; init; }
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public DeckRewardChoice? DeckChoice { get; init; }
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public RelayPendingEventChoice.Snapshot? AcquiredRelic { get; init; }
    }
    internal sealed record RewardGroup(ulong PlayerId, int SetId, RewardSlot?[] Slots)
    {
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public Snapshot? Choice { get; init; }
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public RelayNestedRewards.Snapshot? Nested { get; init; }
    }
    internal sealed record RewardSlot(string? Reward, string? Potion, string? Relic,
        string[]? Cards = null, bool CanSkip = true, bool CanReroll = false)
    {
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
        public bool WasRerolled { get; init; }
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public RewardSlot[]? Linked { get; init; }
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public CardRecipe? Recipe { get; init; }
    }
    private sealed record Selection(Reward Reward, uint ChoiceId);

    private static readonly ConditionalWeakTable<RunState, List<Selection>> Selections = new();
    private static readonly ConditionalWeakTable<Reward, object> RestoredClaimedSlots = new();
    private static readonly ConditionalWeakTable<NCardRewardSelectionScreen, object> RestoredScreens = new();
    private static readonly MethodInfo SelectFromSet = AccessTools.Method(typeof(RewardsSetSynchronizer),
        "SelectRewardForPlayer", [typeof(Player), typeof(int)]);
    private static RelayPendingCardReward? _loading;
    private static RelayPendingCardReward? _starting;
    internal Snapshot State { get; }
    private Reward? _reward;
    private NRewardsScreen? _screen;
    private bool _reserved;
    private RelayPendingCardReward[]? _otherReplays;

    internal static IEnumerable<Snapshot> Choices(Snapshot snapshot)
    {
        yield return snapshot;
        foreach (Snapshot other in snapshot.OtherChoices ?? []) yield return other;
    }

    internal RelayPendingCardReward? FindReplay(ulong player, int setId) =>
        State.PlayerId == player && State.SetId == setId ? this :
            _otherReplays?.SingleOrDefault(other => other.State.PlayerId == player && other.State.SetId == setId);

    private RelayPendingCardReward(Snapshot state) => State = state;
    internal static RelayPendingCardReward? Loading => _loading;
    internal static bool HasActiveSelection() =>
        RunManager.Instance.DebugOnlyGetState() is { } run &&
        Selections.TryGetValue(run, out var selections) && selections.Count != 0;

    internal static bool IsWaitingScreen(Godot.Control screen) =>
        LocalContext.NetId is ulong local &&
        (Capture() is { } snapshot && Choices(snapshot).Any(choice => IsWaitingScreen(choice, screen, local)) ||
         RelayEventRewardOffer.Capture()?.Any(offer => (offer.Choice ?? offer.Nested?.Choice) is { } choice &&
             IsWaitingScreen(choice, screen, local)) == true ||
         RelayPendingDeckChoice.Capture()?.Relic?.Offer?.Group.Choice is { } shop && IsWaitingScreen(shop, screen, local) ||
         RunManager.Instance.DebugOnlyGetState() is { } run && RelayRewardRestorer.NeedsSlots(run) &&
         RelayRewardRestorer.CaptureSlots(run)?.Any(group => (group.Choice ?? group.Nested?.Choice) is { } choice &&
             IsWaitingScreen(choice, screen, local)) == true);

    internal static bool TryCaptureOfferChoice(RunState run, RewardsSet set, out Snapshot? snapshot)
    {
        snapshot = null;
        if (!Selections.TryGetValue(run, out var selections)) return true;
        var matching = selections.Where(selection => set.Rewards.Contains(selection.Reward)).ToArray();
        if (matching.Length == 0) return true;
        if (matching is not [var selected] || selected.Reward.SuccessfullySelected ||
            selected.Reward.ParentRewardSet != null)
            return false;
        int index = set.Rewards.IndexOf(selected.Reward);
        if (index < 0) return false;
        snapshot = CaptureChoice(run, selected, set, index, LocalContext.IsMe(set.Player));
        return snapshot != null;
    }

    internal static bool TracksActiveReward(RunState run, Reward reward) =>
        Selections.TryGetValue(run, out var selections) && selections.Any(selection => selection.Reward == reward);

    internal static bool MatchesActiveRewardCount(RunState run, int expected) =>
        (Selections.TryGetValue(run, out var selections) ? selections.Count : 0) == expected;

    internal static bool MatchesRewardWaits(RunState run, IEnumerable<Snapshot> choices)
    {
        if (AccessTools.Field(typeof(PlayerChoiceSynchronizer), "_receivedChoices")
            .GetValue(RunManager.Instance.PlayerChoiceSynchronizer) is not IList waiting)
            return false;
        var remote = choices.Where(choice => !LocalContext.IsMe(run.GetPlayer(choice.PlayerId)!)).ToArray();
        return remote.Length == waiting.Count && remote.All(choice =>
            waiting.Cast<object>().Any(wait => MatchesWait(wait, choice.PlayerId, choice.ChoiceId)));
    }

    internal static void StartOfferChoice(Snapshot snapshot, List<Reward> slots, NRewardsScreen? screen)
    {
        var replay = new RelayPendingCardReward(snapshot) { _reward = slots[snapshot.Slot], _screen = screen };
        replay.StartSelection();
    }

    internal static void StartNestedOffer(RelayNestedRewards.Snapshot snapshot, List<Reward> slots, NRewardsScreen? screen)
    {
        if (slots[snapshot.ParentSlot] is not RelicReward reward)
            throw new InvalidDataException("嵌套奖励缺少已取得的遗物。");
        using (RelayNestedRewards.BeginContinuation(reward, snapshot))
        {
            Task selection = (Task)SelectFromSet.Invoke(RunManager.Instance.RewardsSetSynchronizer, [reward.Player, snapshot.ParentSlot])!;
            _ = TaskHelper.RunSafely(screen == null ? selection : RefreshAfterChoice(selection, reward, screen));
        }
        if (!RelayPendingEventChoice.RewardRelicOpened(reward))
            throw new InvalidDataException("嵌套奖励没有接回已取得的遗物。");
    }

    private static bool IsWaitingScreen(Snapshot choice, Godot.Control screen, ulong local) =>
        choice.PlayerId == local && (choice.DeckChoice switch
        {
            { Upgrade: true } => screen is NDeckUpgradeSelectScreen,
            { Upgrade: false } => screen is NDeckCardSelectScreen,
            _ => choice.AcquiredRelic is { } relic ? RelayPendingEventChoice.MatchesScreen(relic, screen) : screen is NCardRewardSelectionScreen
        });

    internal static bool NeedsParallelSupport(Snapshot snapshot) =>
        snapshot.OtherChoices != null || snapshot.DeckChoice != null;

    internal static bool NeedsAcquiredRelicSupport(Snapshot snapshot) =>
        Choices(snapshot).Any(choice => choice.AcquiredRelic != null) ||
        snapshot.Groups?.Any(group => group.Slots.Any(slot => slot?.Linked != null)) == true;

    internal static bool NeedsExactSlotsSupport(Snapshot snapshot) =>
        snapshot.Groups?.Any(group => group.Slots.Any(slot => slot?.Recipe != null || slot?.Linked != null)) == true;

    internal static RelayPendingEventChoice.Snapshot? StartingRelic(RelicReward reward) =>
        ReferenceEquals(_starting?._reward, reward) ? _starting!.State.AcquiredRelic : null;

    internal static uint NextChoiceId(RunState run, Player player)
    {
        IReadOnlyList<uint> ids = RunManager.Instance.PlayerChoiceSynchronizer.ChoiceIds;
        int slot = run.GetPlayerSlotIndex(player);
        return slot < ids.Count ? ids[slot] : 0;
    }

    internal static Snapshot? Capture()
    {
        RunManager manager = RunManager.Instance;
        if (manager.DebugOnlyGetState() is not { CurrentRoom: CombatRoom { IsPreFinished: true }, CurrentRoomCount: 1 } run ||
            !Selections.TryGetValue(run, out var selections) || selections.Count == 0 ||
            selections.Select(selection => selection.Reward.Player.NetId).Distinct().Count() != selections.Count ||
            AccessTools.Field(typeof(PlayerChoiceSynchronizer), "_receivedChoices")
                .GetValue(manager.PlayerChoiceSynchronizer) is not IList waiting)
        {
            return null;
        }

        var states = (IList)AccessTools.Field(typeof(RewardsSetSynchronizer), "_rewardStates")
            .GetValue(manager.RewardsSetSynchronizer)!;
        if (states.Count != run.Players.Count) return null;

        Dictionary<ulong, RewardsSet> active = new();
        for (int i = 0; i < states.Count; i++)
        {
            var stack = (IList)AccessTools.Field(states[i]!.GetType(), "rewardsStack").GetValue(states[i])!;
            if (stack.Count > 1 ||
                AccessTools.Field(states[i]!.GetType(), "bufferedMessages").GetValue(states[i]) is IList { Count: > 0 })
            {
                return null;
            }
            if (stack.Count == 0) continue;

            var set = (RewardsSet)AccessTools.Field(stack[0]!.GetType(), "set").GetValue(stack[0])!;
            if (set.Room is not CombatRoom || set.Rewards.Count is <= 0 or > 64) return null;
            active.Add(run.Players[i].NetId, set);
        }

        List<Snapshot> snapshots = [];
        int remoteWaits = 0;
        foreach (Selection selection in selections.OrderBy(choice => choice.Reward.Player.NetId))
        {
            Reward reward = selection.Reward;
            Player player = reward.Player;
            bool local = LocalContext.IsMe(player);
            if (reward.ParentRewardSet != null || reward.SuccessfullySelected ||
                !active.TryGetValue(player.NetId, out RewardsSet? set))
            {
                return null;
            }

            int index = set.Rewards.IndexOf(reward);
            if (index < 0) return null;
            Snapshot? snapshot = CaptureChoice(run, selection, set, index, local);
            if (snapshot == null) return null;
            if (!local)
            {
                remoteWaits++;
                if (!waiting.Cast<object>().Any(wait => MatchesWait(wait, player.NetId, snapshot.ChoiceId))) return null;
            }
            snapshots.Add(snapshot);
        }
        if (waiting.Count != remoteWaits) return null;

        Snapshot primary = snapshots[0];
        if (snapshots.Count > 1 || primary.DeckChoice != null || primary.AcquiredRelic != null ||
            primary.Progress != null || active.Count > 1 || selections.Any(selection =>
                selection.Reward is CardReward card && NeedsRecipe(card)) ||
            active[primary.PlayerId].Rewards.Count(item => !item.SuccessfullySelected) > 1)
        {
            try
            {
                primary = primary with
                {
                    Groups = active.Select(group => new RewardGroup(group.Key, group.Value.Id,
                        group.Value.Rewards.Select(CaptureSlot).ToArray())).ToList(),
                    OtherChoices = snapshots.Count > 1 ? snapshots.Skip(1).ToArray() : null
                };
            }
            catch (Exception error) when (error is InvalidDataException or NotImplementedException)
            {
                return null;
            }
        }
        return Valid(primary) ? primary : null;
    }

    private static Snapshot? CaptureChoice(RunState run, Selection selection, RewardsSet set, int index, bool local)
    {
        Player player = selection.Reward.Player;
        if (selection.Reward is RelicReward relic)
        {
            return RelayPendingEventChoice.CaptureRewardRelic(run, relic) is { } acquired
                ? new Snapshot(player.NetId, set.Id, index, set.Rewards.Count, acquired.ChoiceId, []) { AcquiredRelic = acquired }
                : null;
        }
        if (selection.Reward is not CardReward reward || reward.GetType() != typeof(CardReward))
            return CaptureDeckChoice(run, selection, set, index);

        if (!ProgressByReward.TryGetValue(reward, out SelectionProgress? progress) ||
            progress.ChoiceId == uint.MaxValue || NextChoiceId(run, player) != progress.ChoiceId + 1 ||
            local && (AccessTools.Field(typeof(CardReward), "_currentlyShownScreen").GetValue(reward) == null ||
                !progress.WaitingForLocalInput))
        {
            return null;
        }

        ChoiceProgress? continuation = null;
        if (progress.ChoiceId != selection.ChoiceId || progress.Chosen.Count != 0 ||
            WasRerolled(reward) || reward.CanReroll || !reward.CanSkip || progress.Resumed)
        {
            continuation = CaptureProgress(reward, progress);
            if (continuation == null) return null;
        }
        return new Snapshot(player.NetId, set.Id, index, set.Rewards.Count, progress.ChoiceId, CaptureCards(reward))
        {
            Progress = continuation
        };
    }
    internal static RewardSlot? CaptureSlot(Reward reward) => CaptureSlot(reward, null);

    private static RewardSlot? CaptureSlot(Reward reward, LinkedRewardSet? parent)
    {
        if (reward.SuccessfullySelected)
        {
            return null;
        }
        if (!reward.IsPopulated || !ReferenceEquals(reward.ParentRewardSet, parent) ||
            reward.GetType().Assembly != typeof(Reward).Assembly)
        {
            throw new InvalidDataException("奖励尚未生成或属于组合奖励。");
        }
        return reward switch
        {
            LinkedRewardSet linked when parent == null && linked.Rewards.Count is > 0 and <= 64 =>
                new RewardSlot(null, null, null) { Linked = linked.Rewards.Select(child =>
                    CaptureSlot(child, linked) ?? throw new InvalidDataException("组合奖励仍包含已领取的选项。")).ToArray() },
            PotionReward potion => new RewardSlot(null, potion.Potion!.Id.Entry, null),
            RelicReward relic => new RewardSlot(null, null, Pack(relic.Relic!.ToSerializable())),
            CardReward card when card.GetType() == typeof(CardReward) =>
                new RewardSlot(Pack(CardMetadata(card)), null, null, CaptureCards(card), card.CanSkip, card.CanReroll)
                {
                    WasRerolled = WasRerolled(card),
                    Recipe = CaptureRecipe(card)
                },
            GoldReward or SpecialCardReward or CardRemovalReward or CardUpgradeReward =>
                new RewardSlot(Pack(reward.ToSerializable()), null, null),
            _ => throw new InvalidDataException("当前奖励类型无法恢复。")
        };
    }

    private static string[] CaptureCards(CardReward reward) =>
        reward.Cards.Select(card => Pack(card.ToSerializable())).ToArray();

    internal static string Pack<T>(T value) where T : IPacketSerializable
    {
        PacketWriter writer = new();
        writer.Write(value);
        return Convert.ToBase64String(writer.Buffer, 0, writer.BytePosition);
    }

    internal static T Unpack<T>(string value) where T : IPacketSerializable, new()
    {
        PacketReader reader = new();
        reader.Reset(Convert.FromBase64String(value));
        return reader.Read<T>();
    }

    internal static bool MatchesWait(object wait, ulong playerId, uint choiceId) =>
        Equals(AccessTools.Field(wait.GetType(), "senderId").GetValue(wait), playerId) &&
        Equals(AccessTools.Field(wait.GetType(), "choiceId").GetValue(wait), choiceId) &&
        AccessTools.Field(wait.GetType(), "completionSource").GetValue(wait) is TaskCompletionSource<MegaCrit.Sts2.Core.Entities.Multiplayer.NetPlayerChoiceResult> completion &&
        !completion.Task.IsCompleted;

    internal static bool Valid(Snapshot snapshot)
    {
        if (snapshot.Groups is not { } groups)
        {
            return snapshot.OtherChoices == null && ValidChoice(snapshot, false);
        }
        if (groups.Select(group => group.PlayerId).Distinct().Count() != groups.Count ||
            groups.Any(group => group.Choice != null || group.Nested != null || group.SetId < 0 || group.Slots is not { Length: > 0 and <= 64 } ||
                group.Slots.All(slot => slot == null) || group.Slots.Any(slot => slot != null && !ValidSlot(slot))) ||
            snapshot.OtherChoices is { } others && (others.Length == 0 || others.Length >= groups.Count ||
                others.Any(other => other == null || other.Groups != null || other.OtherChoices != null)))
        {
            return false;
        }
        Snapshot[] choices = Choices(snapshot).ToArray();
        return choices.Select(choice => choice.PlayerId).Distinct().Count() == choices.Length &&
            choices.All(choice => ValidChoice(choice, true) &&
                groups.SingleOrDefault(group => group.PlayerId == choice.PlayerId && group.SetId == choice.SetId)
                    ?.Slots is { } slots && ValidOfferChoice(choice, slots));
    }

    internal static bool ValidOfferChoice(Snapshot choice, RewardSlot?[] slots) =>
        ValidChoice(choice, true) && slots.Length == choice.SlotCount && slots[choice.Slot] is { } selected &&
        selected.Linked == null && (choice.AcquiredRelic != null ? selected.Relic != null : choice.DeckChoice != null
                    ? selected is { Reward: not null, Cards: null }
                    : selected.Cards?.SequenceEqual(choice.Cards) == true &&
                      (choice.Progress == null || choice.Progress.Rerolled == selected.WasRerolled &&
                          (!choice.Progress.Rerolled || !selected.CanReroll)));

    private static bool ValidChoice(Snapshot choice, bool hasGroups) =>
        choice.SetId >= 0 && choice.ChoiceId < uint.MaxValue && choice.SlotCount is > 0 and <= 64 &&
        choice.Slot >= 0 && choice.Slot < choice.SlotCount &&
        (choice.AcquiredRelic is { } acquired
            ? hasGroups && choice.DeckChoice == null && choice.Progress == null && choice.Cards is { Length: 0 } &&
              acquired.PlayerId == choice.PlayerId && acquired.ChoiceId == choice.ChoiceId &&
              RelayPendingEventChoice.ValidRewardRelic(acquired)
            : choice.DeckChoice is { } deck
            ? hasGroups && choice.Progress == null && choice.Cards is { Length: 0 } &&
              deck.Candidates is { Length: > 0 } && deck.Candidates.All(slot => slot >= 0) &&
              deck.Candidates.Distinct().Count() == deck.Candidates.Length
            : choice.Cards is { Length: > 0 and <= 32 } &&
              (choice.Progress == null || hasGroups && ValidProgress(choice.Progress)));
    internal static bool ValidSlot(RewardSlot slot) => slot switch
    {
        { Reward: null, Potion: null, Relic: null, Cards: null, Recipe: null, Linked: { Length: > 0 and <= 64 } children } =>
            children.All(child => child is { Linked: null } && ValidSlot(child)),
        { Linked: not null } => false,
        { Reward: not null, Potion: null, Relic: null, Cards: { Length: > 0 and <= 32 }, Recipe: { } recipe } => ValidRecipe(recipe),
        { Recipe: not null } => false,
        { Reward: not null, Potion: null, Relic: null } =>
            slot.Cards == null || slot.Cards is { Length: > 0 and <= 32 },
        { Reward: null, Potion: not null, Relic: null, Cards: null } => true,
        { Reward: null, Potion: null, Relic: not null, Cards: null } => true,
        _ => false
    };

    internal static string Encode(Snapshot snapshot) => JsonSerializer.Serialize(snapshot);

    internal static RelayPendingCardReward? Prepare(SerializableRoom? room)
    {
        if (room?.EncounterState.Remove(StateKey, out string? data) != true)
        {
            return null;
        }
        Snapshot snapshot = JsonSerializer.Deserialize<Snapshot>(data!)
            ?? throw new InvalidDataException("奖励选卡快照为空。");
        if (!Valid(snapshot) || !room.IsPreFinished || room.ParentEventId != null)
        {
            throw new InvalidDataException("奖励选卡快照无效。");
        }
        return _loading = new RelayPendingCardReward(snapshot)
        {
            _otherReplays = snapshot.OtherChoices?.Select(other => new RelayPendingCardReward(other)).ToArray()
        };
    }

    internal void FinishLoading() => _loading = null;

    internal void RestoreCards(CardReward reward)
    {
        FillCards(reward, State.Cards);
        _reward = reward;
    }

    private static void FillCards(CardReward reward, string[] saved)
    {
        var cards = (List<CardCreationResult>)AccessTools.Field(typeof(CardReward), "_cards").GetValue(reward)!;
        foreach (string encoded in saved)
        {
            cards.Add(new CardCreationResult(reward.Player.RunState.LoadCard(Unpack<SerializableCard>(encoded), reward.Player)));
        }
    }

    internal List<Reward> RestoreGroup(Player player, RewardGroup group)
    {
        return group.Slots.Select((slot, index) =>
        {
            Reward reward = RestoreSlot(player, slot);
            if (FindReplay(group.PlayerId, group.SetId) is { } replay && replay.State.Slot == index)
                replay._reward = reward;
            return reward;
        }).ToList();
    }

    internal static Reward RestoreSlot(Player player, RewardSlot? slot)
    {
        if (slot == null)
        {
            return ClaimedSlot(player);
        }
        Reward reward = slot switch
        {
            { Linked: { } children } => new LinkedRewardSet(children.Select(child => RestoreSlot(player, child)).ToList(), player),
            { Potion: { } id, Reward: null, Relic: null, Cards: null } =>
                new PotionReward(ModelDb.GetById<PotionModel>(new ModelId("POTION", id)).ToMutable(), player),
            { Relic: { } data, Reward: null, Potion: null, Cards: null } =>
                new RelicReward(RelicModel.FromSerializable(Unpack<SerializableRelic>(data)), player),
            { Reward: { } data, Recipe: { } recipe, Relic: null, Potion: null } =>
                RestoreCardRecipe(player, slot, data, recipe),
            { Reward: { } data, Relic: null, Potion: null } =>
                Reward.FromSerializable(Unpack<SerializableReward>(data), player),
            _ => throw new InvalidDataException("奖励槽位快照无效。")
        };
        if (reward is CardReward card)
        {
            if (slot.Cards is not { Length: > 0 and <= 32 })
            {
                throw new InvalidDataException("奖励候选牌快照缺失。");
            }
            card.CanReroll = slot.CanReroll;
            RerolledField(card) = slot.WasRerolled;
            AccessTools.PropertySetter(typeof(CardReward), nameof(CardReward.CanSkip)).Invoke(card, [slot.CanSkip]);
            FillCards(card, slot.Cards);
        }
        return reward;
    }

    internal List<Reward> RestoreSlots(Player player, CardReward cardReward)
    {
        List<Reward> slots = new(State.SlotCount);
        for (int i = 0; i < State.SlotCount; i++)
        {
            if (i == State.Slot)
            {
                slots.Add(cardReward);
                continue;
            }
            slots.Add(ClaimedSlot(player));
        }
        return slots;
    }

    internal static bool IsClaimedSlot(Reward reward) => RestoredClaimedSlots.TryGetValue(reward, out _);

    private static Reward ClaimedSlot(Player player)
    {
        var claimed = new GoldReward(0, player, false);
        RestoredClaimedSlots.Add(claimed, new object());
        AccessTools.PropertySetter(typeof(Reward), nameof(Reward.SuccessfullySelected)).Invoke(claimed, [true]);
        return claimed;
    }

    internal void SetScreen(NRewardsScreen screen) => _screen = screen;

    internal void Start()
    {
        StartSelection();
        foreach (RelayPendingCardReward other in _otherReplays ?? []) other.StartSelection();
    }

    private void StartSelection()
    {
        Reward reward = _reward ?? throw new InvalidDataException("未恢复到待选卡牌奖励。");
        bool local = LocalContext.IsMe(reward.Player);
        if (local && _screen == null || State.DeckChoice is { } deck &&
            (!IsDeckReward(reward, deck.Upgrade) || deck.Candidates.Any(slot => slot >= reward.Player.Deck.Cards.Count)) ||
            (State.AcquiredRelic != null ? reward is not RelicReward : State.DeckChoice == null && reward is not CardReward) ||
            reward.Player.RunState is not RunState run || NextChoiceId(run, reward.Player) != State.ChoiceId + 1)
        {
            throw new InvalidDataException("待选奖励与本机席位不一致。");
        }
        _starting = this;
        try
        {
            var task = (Task)SelectFromSet.Invoke(RunManager.Instance.RewardsSetSynchronizer, [reward.Player, State.Slot])!;
            _ = TaskHelper.RunSafely(local ? RefreshAfterChoice(task, reward, _screen!) : task);
        }
        finally
        {
            _starting = null;
        }
        if (!_reserved && !(reward is RelicReward relic && RelayPendingEventChoice.RewardRelicOpened(relic)))
        {
            throw new InvalidDataException("未接回原来的奖励选卡编号。");
        }
        if (!local || reward is not CardReward) return;
        if (AccessTools.Field(typeof(CardReward), "_currentlyShownScreen").GetValue(reward) is not NCardRewardSelectionScreen screen)
        {
            throw new InvalidDataException("未能重新打开原来的奖励选卡界面。");
        }
        RestoredScreens.Add(screen, new object());
    }

    [HarmonyPatch]
    private static class WaitUntilRecoveryAcceptedPatch
    {
        private static IEnumerable<MethodBase> TargetMethods()
        {
            yield return AccessTools.Method(typeof(NCardRewardSelectionScreen), "SelectCard");
            yield return AccessTools.Method(typeof(NCardRewardSelectionScreen), "OnAlternateRewardSelected");
        }

        private static bool Prefix(NCardRewardSelectionScreen __instance) =>
            !RestoredScreens.TryGetValue(__instance, out _) ||
            (!RelayRejoinPause.IsActive && !IsWaitingForHostDecision());
    }

    private static async Task RefreshAfterChoice(Task selection, Reward reward, NRewardsScreen screen)
    {
        await selection;
        if (reward.SuccessfullySelected && Godot.GodotObject.IsInstanceValid(screen) &&
            AccessTools.Field(typeof(NRewardsScreen), "_rewardButtons").GetValue(screen) is IEnumerable buttons)
        {
            foreach (object button in buttons)
            {
                if (button is Godot.Control control &&
                    ReferenceEquals(AccessTools.Property(button.GetType(), "Reward")?.GetValue(button), reward))
                {
                    screen.RewardCollectedFrom(control);
                    break;
                }
            }
        }
    }

    [HarmonyPatch(typeof(Reward), nameof(Reward.SelectUnsynchronized))]
    private static class TrackRewardSelectionPatch
    {
        private static bool Prefix(Reward __instance, ref Task<bool> __result, out Selection? __state)
        {
            __state = null;
            if (RestoredClaimedSlots.TryGetValue(__instance, out _))
            {
                __result = Task.FromResult(false);
                return false;
            }
            if (__instance.Player.RunState is RunState run &&
                (run.CurrentRoom is CombatRoom { IsPreFinished: true } or EventRoom ||
                 run.CurrentRoom is MerchantRoom && RelayPendingDeckChoice.HasRelicOffer(__instance.Player)))
            {
                __state = new Selection(__instance, _starting?.State.ChoiceId ?? NextChoiceId(run, __instance.Player));
                Selections.GetOrCreateValue(run).Add(__state);
            }
            return true;
        }

        private static void Postfix(ref Task<bool> __result, Selection? __state)
        {
            if (__state != null)
            {
                __result = RemoveWhenDone(__result, Selections.GetOrCreateValue((RunState)__state.Reward.Player.RunState), __state);
            }
        }

        private static async Task<bool> RemoveWhenDone(Task<bool> pending, List<Selection> list, Selection selection)
        {
            try { return await pending; }
            finally { list.Remove(selection); }
        }
    }

    [HarmonyPatch(typeof(PlayerChoiceSynchronizer), nameof(PlayerChoiceSynchronizer.ReserveChoiceId))]
    private static class RestoreChoiceIdPatch
    {
        private static bool Prefix(Player player, ref uint __result)
        {
            if (_starting is not { _reserved: false, State.AcquiredRelic: null } replay || replay.State.PlayerId != player.NetId)
            {
                return true;
            }
            replay._reserved = true;
            __result = replay.State.ChoiceId;
            return false;
        }
    }
}
