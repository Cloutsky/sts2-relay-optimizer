using System.Collections;
using System.Runtime.CompilerServices;
using System.Text.Json.Serialization;
using HarmonyLib;
using MegaCrit.Sts2.Core.Commands;
using MegaCrit.Sts2.Core.Context;
using MegaCrit.Sts2.Core.Entities.Cards;
using MegaCrit.Sts2.Core.Entities.Players;
using MegaCrit.Sts2.Core.Events;
using MegaCrit.Sts2.Core.Helpers;
using MegaCrit.Sts2.Core.Localization;
using MegaCrit.Sts2.Core.Localization.DynamicVars;
using MegaCrit.Sts2.Core.Models;
using MegaCrit.Sts2.Core.Models.CardPools;
using MegaCrit.Sts2.Core.Models.Events;
using MegaCrit.Sts2.Core.Multiplayer.Game;
using MegaCrit.Sts2.Core.Nodes.Rewards;
using MegaCrit.Sts2.Core.Nodes.Screens;
using MegaCrit.Sts2.Core.Rewards;
using MegaCrit.Sts2.Core.Rooms;
using MegaCrit.Sts2.Core.Runs;
using RewardSlot = Sts2RelayOptimizer.RelayPendingCardReward.RewardSlot;

namespace Sts2RelayOptimizer;

internal static class RelayEventRewardOffer
{
    internal const string Capability = "sts2_relay_optimizer_event_reward_offer-1";
    internal const string ChoiceCapability = "sts2_relay_optimizer_event_reward_choice-1";
    internal sealed record Snapshot(ulong PlayerId, int SetId, string Option, bool DisallowSkipping, RewardSlot?[] Slots)
    {
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public RelayPendingCardReward.Snapshot? Choice { get; init; }
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
        public int RemainingSets { get; init; }
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public RelayPendingEventChoice.RelicChoice? AncientRelic { get; init; }
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public RelayNestedRewards.Snapshot? Nested { get; init; }
    }

    private static readonly Dictionary<Type, (string Option, string Result)[]> Routes = new()
    {
        [typeof(DrowningBeacon)] = [("BOTTLE", "BOTTLE")],
        [typeof(BrainLeech)] = [("RIP", "RIP")],
        [typeof(PotionCourier)] = [("GRAB_POTIONS", "GRAB_POTIONS"), ("RANSACK", "RANSACK")],
        [typeof(PunchOff)] = [("NAB", "NAB")],
        [typeof(TheFutureOfPotions)] = [("POTION", "DONE")],
        [typeof(TheLegendsWereTrue)] = [("SLOWLY_FIND_AN_EXIT", "SLOWLY_FIND_AN_EXIT")],
        [typeof(WarHistorianRepy)] = [("UNLOCK_CHEST", "UNLOCK_CHEST")],
        [typeof(Wellspring)] = [("BOTTLE", "BOTTLE")],
        [typeof(WhisperingHollow)] = [("GOLD", "GOLD")],
        [typeof(WuppyInTrouble)] = [("IGNORE", "IGNORE")]
    };

    private const string TrialOption = "TRIAL.pages.NONDESCRIPT.options.GUILTY";
    private const string CondimentOption = "ENDLESS_CONVEYOR.pages.ALL.options.SUSPICIOUS_CONDIMENT";
    private const string DummyResult = "BATTLEWORN_DUMMY.pages.VICTORY.description";
    private const string RepyResult = "WAR_HISTORIAN_REPY.pages.EXTRA_UNLOCK_CHEST.description";
    private sealed record Origin(string Option, int RemainingSets = 0, RelayPendingEventChoice.RelicChoice? AncientRelic = null);
    private sealed class Count { public int Started; }
    private static readonly ConditionalWeakTable<RewardsSet, Origin> Origins = new();
    private static readonly ConditionalWeakTable<EventModel, Count> RipOffers = new();
    private static readonly AsyncLocal<Origin?> NextOrigin = new();
    private static readonly HashSet<string> LegacyOptions = new(StringComparer.Ordinal)
    {
        "DROWNING_BEACON.pages.INITIAL.options.BOTTLE", "POTION_COURIER.pages.INITIAL.options.GRAB_POTIONS",
        "POTION_COURIER.pages.INITIAL.options.RANSACK", "THE_LEGENDS_WERE_TRUE.pages.INITIAL.options.SLOWLY_FIND_AN_EXIT",
        "WELLSPRING.pages.INITIAL.options.BOTTLE", "WHISPERING_HOLLOW.pages.INITIAL.options.GOLD",
        "WUPPY_IN_TROUBLE.pages.INITIAL.options.IGNORE"
    };

    internal static bool Supports(Type type) => Routes.ContainsKey(type) || type == typeof(ColorfulPhilosophers);

    private static string? FinishPage(EventModel model, string option)
    {
        const string prefix = ".pages.INITIAL.options.";
        string eventId = model.Id.Entry;
        if (model is Trial && option == TrialOption) return "TRIAL.pages.NONDESCRIPT_GUILTY.description";
        if (model is EndlessConveyor && option == CondimentOption)
            return "ENDLESS_CONVEYOR.pages.GRAB_SOMETHING_OFF_THE_BELT.description";
        if (model is BattlewornDummy && option == DummyResult || model is WarHistorianRepy && option == RepyResult)
            return option;
        string start = eventId + prefix;
        if (!option.StartsWith(start, StringComparison.Ordinal)) return null;
        if (model is ColorfulPhilosophers) return eventId + ".pages.DONE.description";
        if (!Routes.TryGetValue(model.GetType(), out var routes)) return null;
        string? result = routes.FirstOrDefault(route => option.AsSpan(start.Length).SequenceEqual(route.Option)).Result;
        return result == null ? null : eventId + ".pages." + result + ".description";
    }

    [HarmonyPatch(typeof(RewardsSetSynchronizer), nameof(RewardsSetSynchronizer.BeginRewardsSet))]
    private static class TrackOfferPatch
    {
        private static void Prefix(RewardsSet set)
        {
            RunManager manager = RunManager.Instance;
            if (set.Room != null || set.Player.RunState.CurrentRoom is not EventRoom ||
                manager.EventSynchronizer.GetEventForPlayer(set.Player) is not { } model)
            {
                return;
            }
            if (NextOrigin.Value is { } next)
            {
                Origins.GetValue(set, _ => next);
                return;
            }
            if (RelayPendingEventChoice.AncientRewardSource(set.Player) is { } ancient)
            {
                Origins.GetValue(set, _ => new Origin(ancient.Option, AncientRelic: ancient.Relic));
                return;
            }
            if (model.IsFinished)
            {
                string? finished = model.Description?.LocEntryKey;
                if (finished is DummyResult or RepyResult && FinishPage(model, finished) != null)
                    Origins.GetValue(set, _ => new Origin(finished));
                return;
            }
            var options = model.CurrentOptions.Where(option => option.WasChosen && FinishPage(model, option.TextKey) != null).ToArray();
            if (options is not [var chosen]) return;
            Origins.GetValue(set, _ => new Origin(chosen.TextKey, model is BrainLeech
                ? model.DynamicVars["RewardCount"].IntValue - ++RipOffers.GetValue(model, _ => new Count()).Started : 0));
        }
    }

    internal static Snapshot[]? Capture()
    {
        RunManager manager = RunManager.Instance;
        if (manager.DebugOnlyGetState() is not { CurrentRoom: EventRoom, CurrentRoomCount: 1 } run ||
            AccessTools.Field(typeof(RewardsSetSynchronizer), "_rewardStates").GetValue(manager.RewardsSetSynchronizer)
                is not IList states || states.Count != run.Players.Count)
        {
            return null;
        }

        EventSynchronizer sync = manager.EventSynchronizer;
        List<Snapshot> offers = [];
        for (int i = 0; i < states.Count; i++)
        {
            object state = states[i]!;
            if (AccessTools.Field(state.GetType(), "bufferedMessages").GetValue(state) is IList { Count: > 0 } ||
                AccessTools.Field(state.GetType(), "rewardsStack").GetValue(state) is not IList stack || stack.Count > 2)
                return null;
            if (stack.Count == 0) continue;

            Player player = run.Players[i];
            EventModel model = sync.GetEventForPlayer(player);
            if (AccessTools.Field(stack[0]!.GetType(), "set").GetValue(stack[0]) is not RewardsSet set ||
                !Origins.TryGetValue(set, out var origin) || !KnownOrigin(model, origin))
                return null;

            RewardSlot?[] slots;
            RelayNestedRewards.Snapshot? nested = null;
            RelayPendingCardReward.Snapshot? choice = null;
            try
            {
                if (stack.Count == 2)
                {
                    if (AccessTools.Field(stack[1]!.GetType(), "set").GetValue(stack[1]) is not RewardsSet child ||
                        (nested = RelayNestedRewards.Capture(run, set, child)) == null)
                        return null;
                }
                else if (!RelayPendingCardReward.TryCaptureOfferChoice(run, set, out choice))
                {
                    return null;
                }
                slots = set.Rewards.Select(RelayPendingCardReward.CaptureSlot).ToArray();
            }
            catch (Exception error) when (error is InvalidDataException or NotImplementedException) { return null; }
            Snapshot snapshot = new(player.NetId, set.Id, origin.Option, set.DisallowSkipping, slots)
            {
                Choice = choice,
                RemainingSets = origin.RemainingSets,
                AncientRelic = origin.AncientRelic,
                Nested = nested
            };
            if (!Valid(snapshot)) return null;
            offers.Add(snapshot);
        }
        List<Task> pending = RelayEventCombatResync.PendingOptions(sync);
        var choices = offers.Select(offer => offer.Choice ?? offer.Nested?.Choice).OfType<RelayPendingCardReward.Snapshot>().ToArray();
        return offers.Count != 0 &&
            RelayPendingCardReward.MatchesActiveRewardCount(run, choices.Length + offers.Count(offer => offer.Nested != null)) &&
            RelayPendingCardReward.MatchesRewardWaits(run, choices) &&
            !pending.Any(task => task.IsFaulted || task.IsCanceled) &&
            pending.Count(task => !task.IsCompleted) == offers.Count(offer => offer.Option != DummyResult) ? offers.ToArray() : null;
    }

    internal static bool Valid(Snapshot offer) => offer.PlayerId != 0 && offer.SetId >= 0 && offer.SetId < int.MaxValue &&
        !string.IsNullOrEmpty(offer.Option) && offer.Slots is { Length: > 0 and <= 64 } &&
        offer.Slots.Any(slot => slot != null) && offer.Slots.All(slot => slot == null || RelayPendingCardReward.ValidSlot(slot)) &&
        offer.RemainingSets is >= 0 and <= 8 &&
        (offer.RemainingSets == 0 || offer.Option == "BRAIN_LEECH.pages.INITIAL.options.RIP") &&
        (offer.AncientRelic == null || offer.AncientRelic is { Slot: >= 0, Offers: null } relic &&
            !string.IsNullOrEmpty(relic.Id) && offer.RemainingSets == 0) &&
        (offer.Nested == null || offer.Choice == null &&
            RelayNestedRewards.Valid(offer.Nested, offer.PlayerId, offer.SetId, offer.Slots.Length) &&
            offer.Slots[offer.Nested.ParentSlot]?.Relic != null) &&
        (offer.Choice == null || offer.Choice is { Groups: null, OtherChoices: null } choice &&
            choice.PlayerId == offer.PlayerId && choice.SetId == offer.SetId &&
            RelayPendingCardReward.ValidOfferChoice(choice, offer.Slots));

    internal static bool NeedsChoiceSupport(Snapshot[] offers) =>
        offers.Any(offer => offer.Choice != null || offer.Nested != null || offer.AncientRelic != null ||
            offer.Slots.Any(slot => slot?.Linked != null || slot?.Recipe != null) ||
            !LegacyOptions.Contains(offer.Option) &&
            !offer.Option.StartsWith("COLORFUL_PHILOSOPHERS.", StringComparison.Ordinal));

    internal static bool MatchesPage(Snapshot offer, RelayEventPageResync.PlayerPage page) =>
        page.State.PlayerId == offer.PlayerId && (page.Finished
            ? offer.Option is DummyResult or RepyResult && offer.Option == page.Description
            : page.Options.Contains(offer.Option, StringComparer.Ordinal));

    private static bool KnownOrigin(EventModel model, Origin origin) =>
        origin.AncientRelic is { } saved
            ? model is AncientEventModel && model.CurrentOptions.Any(option => option.TextKey == origin.Option &&
                option.Relic?.Id.Entry == saved.Id) &&
              model.Owner?.Relics.ElementAtOrDefault(saved.Slot) is { } owned &&
                owned.Id.Entry == saved.Id && RelayPendingEventChoice.OpensRewardOffer(owned)
            : FinishPage(model, origin.Option) != null;

    internal static void Start(RunState run, Snapshot[]? offers)
    {
        if (offers == null) return;
        RunManager manager = RunManager.Instance;
        var rewards = manager.RewardsSetSynchronizer;
        var events = manager.EventSynchronizer;
        if (AccessTools.Field(typeof(RewardsSetSynchronizer), "_rewardStates").GetValue(rewards) is not IList states ||
            states.Count != run.Players.Count)
            throw new InvalidDataException("事件奖励同步器与原席位不一致。");

        foreach (Snapshot offer in offers)
        {
            Player player = run.GetPlayer(offer.PlayerId) ?? throw new InvalidDataException("事件奖励找不到原玩家。");
            EventModel model = events.GetEventForPlayer(player);
            Origin origin = new(offer.Option, offer.RemainingSets, offer.AncientRelic);
            if (!KnownOrigin(model, origin)) throw new InvalidDataException("未知的事件奖励回调。");
            string? finish = FinishPage(model, offer.Option);
            object state = states[run.GetPlayerSlotIndex(player)]!;
            var nextId = AccessTools.Field(state.GetType(), "nextId");
            int savedNextId = (offer.Nested?.SetId ?? offer.SetId) + 1;
            if (!Equals(nextId.GetValue(state), savedNextId))
                throw new InvalidDataException("事件奖励组编号与房主不一致。");

            var slots = offer.Slots.Select(slot => RelayPendingCardReward.RestoreSlot(player, slot)).ToList();
            RewardsSet set = new RewardsSet(player, rewards).WithCustomRewards(slots);
            if (offer.DisallowSkipping) set.WithSkippingDisallowed();
            Origins.Add(set, origin);
            nextId.SetValue(state, offer.SetId);
            Task claimed = rewards.BeginRewardsSet(set);
            nextId.SetValue(state, savedNextId);
            NRewardsScreen? screen = LocalContext.IsMe(player) ? RelayRewardRestorer.ShowExactScreen(set, false, run, slots) : null;

            object eventState = AccessTools.Method(typeof(EventSynchronizer), "GetPlayerEventState").Invoke(events, [player])!;
            Task continuation = TaskHelper.RunSafely(FinishAsync(claimed, model, offer, finish));
            if (offer.Option != DummyResult)
                AccessTools.Method(typeof(EventSynchronizer), "TrackOptionTask").Invoke(events, [eventState, continuation]);
            if (offer.Nested is { } nested) RelayPendingCardReward.StartNestedOffer(nested, slots, screen);
            else if (offer.Choice is { } choice) RelayPendingCardReward.StartOfferChoice(choice, slots, screen);
        }
    }

    private static bool StillInRoom(EventModel model) =>
        ReferenceEquals(RunManager.Instance.DebugOnlyGetState(), model.Owner?.RunState) &&
        !RunManager.Instance.IsCleaningUp && RunManager.Instance.NetService.IsConnected &&
        RunManager.Instance.EventSynchronizer.Events.Contains(model);

    private static async Task FinishAsync(Task claimed, EventModel model, Snapshot offer, string? description)
    {
        await claimed;
        if (!StillInRoom(model) || model.IsFinished) return;
        for (int remaining = offer.RemainingSets - 1; remaining >= 0; remaining--)
        {
            var player = model.Owner!;
            var options = CardCreationOptions.ForNonCombatWithDefaultOdds([ModelDb.CardPool<ColorlessCardPool>()])
                .WithFlags(CardCreationFlags.NoRarityModification | CardCreationFlags.NoCardPoolModifications);
            Origin? previous = NextOrigin.Value;
            NextOrigin.Value = new Origin(offer.Option, remaining);
            try { await RewardsCmd.OfferCustom(player, [new CardReward(options, 3, player)]); }
            finally { NextOrigin.Value = previous; }
            if (!StillInRoom(model)) return;
        }
        if (offer.AncientRelic != null)
            AccessTools.Method(typeof(AncientEventModel), "Done").Invoke(model, null);
        else if (model is Trial)
            AccessTools.Method(typeof(Trial), "SetTrialFinished").Invoke(model, [description]);
        else if (model is EndlessConveyor conveyor)
            ContinueConveyor(conveyor, description!);
        else
            AccessTools.Method(typeof(EventModel), "SetEventFinished").Invoke(model, [new LocString(model.LocTable, description!)]);
    }

    private static void ContinueConveyor(EndlessConveyor model, string description)
    {
        AccessTools.Method(typeof(EndlessConveyor), "RollDish").Invoke(model, null);
        object dish = AccessTools.Field(typeof(EndlessConveyor), "_currentDish").GetValue(model)!;
        var title = (LocString)AccessTools.Field(dish.GetType(), "title").GetValue(dish)!;
        var current = (StringVar)model.DynamicVars["CurrentDishTitle"];
        ((StringVar)model.DynamicVars["LastDishTitle"]).StringValue = current.StringValue;
        current.StringValue = title.GetFormattedText();
        var next = (EventOption)AccessTools.Method(typeof(EndlessConveyor), "GenerateGrabSomethingOffTheBeltOption").Invoke(model, null)!;
        var leave = new EventOption(model, RelayEventCombatResync.BindOption(model, "Leave"),
            "ENDLESS_CONVEYOR.pages.GRAB_SOMETHING_OFF_THE_BELT.options.LEAVE");
        RelayEventCombatResync.SetEventState(model, new LocString(model.LocTable, description), [next, leave]);
    }

    [HarmonyPatch(typeof(NRewardsScreen), "OnProceedButtonPressed")]
    private static class BlockProceedDuringRecoveryPatch
    {
        private static bool Prefix() => !RelayRejoinPause.IsActive;
    }

    [HarmonyPatch(typeof(NRewardButton), "GetReward")]
    private static class BlockRewardDuringRecoveryPatch
    {
        private static bool Prefix(ref Task __result)
        {
            if (!RelayRejoinPause.IsActive) return true;
            __result = Task.CompletedTask;
            return false;
        }
    }
}
