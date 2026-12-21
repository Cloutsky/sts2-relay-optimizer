using System.Collections;
using System.Reflection;
using System.Runtime.CompilerServices;
using HarmonyLib;
using MegaCrit.Sts2.Core.CardSelection;
using MegaCrit.Sts2.Core.Commands;
using MegaCrit.Sts2.Core.Context;
using MegaCrit.Sts2.Core.Entities.Cards;
using MegaCrit.Sts2.Core.Entities.Creatures;
using MegaCrit.Sts2.Core.Entities.Gold;
using MegaCrit.Sts2.Core.Entities.Players;
using MegaCrit.Sts2.Core.Events;
using MegaCrit.Sts2.Core.GameActions;
using MegaCrit.Sts2.Core.GameActions.Multiplayer;
using MegaCrit.Sts2.Core.Helpers;
using MegaCrit.Sts2.Core.Models;
using MegaCrit.Sts2.Core.Models.Events;
using MegaCrit.Sts2.Core.Multiplayer.Game;
using MegaCrit.Sts2.Core.Nodes.Screens.CardSelection;
using MegaCrit.Sts2.Core.Nodes.Screens.Overlays;
using MegaCrit.Sts2.Core.Rewards;
using MegaCrit.Sts2.Core.Rooms;
using MegaCrit.Sts2.Core.Runs;
using MegaCrit.Sts2.Core.ValueProps;

namespace Sts2RelayOptimizer;

internal static partial class RelayPendingEventChoice
{
    internal const string Capability = "sts2_relay_optimizer_pending_event_choice-1";
    internal enum Selector { Deck, Upgrade, Transform, Enchant, Single, RewardGrid, Bundle }
    internal sealed record Snapshot(ulong PlayerId, string Option, string Callback, Selector Screen,
        uint ChoiceId, int[] Candidates)
    {
        [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
        public RelicChoice? Relic { get; init; }
        [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
        public string[][]? Offers { get; init; }
    }

    private static readonly Dictionary<Type, string[]> Callbacks = new()
    {
        [typeof(Amalgamator)] = ["CombineStrikes", "CombineDefends"],
        [typeof(AromaOfChaos)] = ["LetGo", "MaintainControl"],
        [typeof(BrainLeech)] = ["ShareKnowledge"],
        [typeof(DoorsOfLightAndDark)] = ["Light", "Dark"],
        [typeof(EndlessConveyor)] = ["GrabSomethingOffTheBelt"],
        [typeof(FieldOfManSizedHoles)] = ["Resist", "EnterYourHole"],
        [typeof(GraveOfTheForgotten)] = ["Confront"],
        [typeof(LuminousChoir)] = ["ReachIntoTheFlesh"],
        [typeof(MorphicGrove)] = ["Group"],
        [typeof(RoomFullOfCheese)] = ["Gorge"],
        [typeof(SapphireSeed)] = ["Eat", "Plant"],
        [typeof(SelfHelpBook)] = ["ReadTheBack", "ReadPassage", "ReadEntireBook"],
        [typeof(SpiralingWhirlpool)] = ["ObserveTheSpiral"],
        [typeof(SpiritGrafter)] = ["Rejection"],
        [typeof(StoneOfAllTime)] = ["Push"],
        [typeof(Symbiote)] = ["Approach", "KillWithFire"],
        [typeof(Trial)] = ["MerchantInnocent", "NondescriptInnocent"],
        [typeof(WaterloggedScriptorium)] = ["PricklySponge", "TentacleQuill"],
        [typeof(Wellspring)] = ["Bathe"],
        [typeof(WhisperingHollow)] = ["Hug"],
        [typeof(WoodCarvings)] = ["Bird", "Snake", "Torus"],
        [typeof(ZenWeaver)] = ["EmotionalAwareness", "ArachnidAcupuncture"]
    };

    private sealed class Work(EventModel? model, string option, string callback, Snapshot? restore, Player? owner)
    {
        public Work(EventModel model, string option, string callback, Snapshot? restore = null)
            : this(model, option, callback, restore, null) { }

        internal EventModel? Model { get; } = model;
        internal Player Owner { get; } = owner ?? model!.Owner!;
        internal string Option { get; } = option;
        internal string Callback { get; } = callback;
        internal Snapshot? Restore { get; } = restore;
        internal Selector Screen;
        internal uint ChoiceId;
        internal CardModel[]? Candidates;
        internal bool Opened;
        internal bool Waiting;
        internal RelicModel? Relic;
        internal RelicReward? RewardSource;
        internal string[][]? Generated;
        internal bool RestoredGeneration;
    }

    private static readonly AsyncLocal<Work?> Current = new();
    private static readonly ConditionalWeakTable<RunState, List<Work>> Active = new();
    private static readonly ConditionalWeakTable<Godot.Control, object> RecoveredScreens = new();

    internal static bool Supports(Type type) => Callbacks.ContainsKey(type);
    private static bool Supports(Type type, string callback) =>
        Callbacks.TryGetValue(type, out string[]? names) && names.Contains(callback, StringComparer.Ordinal);

    internal static bool Valid(Snapshot saved) => saved.PlayerId != 0 && !string.IsNullOrEmpty(saved.Option) &&
        !string.IsNullOrEmpty(saved.Callback) && Enum.IsDefined(saved.Screen) && saved.ChoiceId < uint.MaxValue &&
        ValidCandidates(saved);

    internal static bool TryCapture(RunState run, EventSynchronizer sync, out Snapshot[]? snapshots)
    {
        snapshots = null;
        List<Task> pending = RelayEventCombatResync.PendingOptions(sync);
        if (pending.All(task => task.IsCompletedSuccessfully))
        {
            return true;
        }
        if (pending.Any(task => task.IsFaulted || task.IsCanceled) ||
            !Active.TryGetValue(run, out var works) || works.Count != pending.Count(task => !task.IsCompleted) ||
            AccessTools.Field(typeof(PlayerChoiceSynchronizer), "_receivedChoices")
                .GetValue(RunManager.Instance.PlayerChoiceSynchronizer) is not IList waiting)
        {
            return false;
        }

        List<Snapshot> result = [];
        int remoteWaits = 0;
        foreach (Work work in works)
        {
            Player player = work.Owner;
            if (work.Model is not { IsFinished: false } model || sync.GetEventForPlayer(player) != model ||
                !model.CurrentOptions.Any(option => option.TextKey == work.Option) ||
                CaptureWait(run, work) is not { } snapshot)
            {
                return false;
            }
            if (!LocalContext.IsMe(player))
            {
                remoteWaits++;
                if (!waiting.Cast<object>().Any(wait => RelayPendingCardReward.MatchesWait(wait, player.NetId, work.ChoiceId)))
                {
                    return false;
                }
            }
            result.Add(snapshot);
        }
        if (waiting.Count != remoteWaits || result.Select(saved => saved.PlayerId).Distinct().Count() != result.Count)
        {
            return false;
        }
        snapshots = result.OrderBy(saved => saved.PlayerId).ToArray();
        return true;
    }

    internal static Snapshot[]? Capture() => RunManager.Instance.DebugOnlyGetState() is { CurrentRoom: EventRoom } run &&
        TryCapture(run, RunManager.Instance.EventSynchronizer, out var choices) ? choices : null;

    internal static bool HasSnapshot() => Capture() is { Length: > 0 };

    private static Snapshot? CaptureWait(RunState run, Work work)
    {
        Player player = work.Owner;
        if (!work.Waiting || work.Candidates == null && work.Generated == null || work.ChoiceId == uint.MaxValue ||
            RelayPendingCardReward.NextChoiceId(run, player) != work.ChoiceId + 1)
            return null;
        int[] candidates = work.Candidates == null ? [] : RelayPendingDeckChoice.CandidateSlots(player.Deck.Cards, work.Candidates);
        Snapshot snapshot = new(player.NetId, work.Option, work.Callback, work.Screen, work.ChoiceId, candidates)
        {
            Relic = CaptureRelic(work, player),
            Offers = work.Relic == null ? work.Generated : null
        };
        return Valid(snapshot) ? snapshot : null;
    }

    internal static bool IsWaitingScreen(Godot.Control screen) =>
        LocalContext.NetId is ulong local && Capture()?.Any(choice => choice.PlayerId == local && MatchesScreen(choice, screen)) == true;

    internal static bool MatchesScreen(Snapshot choice, Godot.Control screen) => choice.Screen switch
        {
            Selector.Deck => screen is NDeckCardSelectScreen,
            Selector.Upgrade => screen is NDeckUpgradeSelectScreen,
            Selector.Transform => screen is NDeckTransformSelectScreen,
            Selector.Enchant => screen is NDeckEnchantSelectScreen,
            Selector.Single => screen is NChooseACardSelectionScreen,
            Selector.RewardGrid => screen is NSimpleCardSelectScreen,
            Selector.Bundle => screen is NChooseABundleSelectionScreen,
            _ => false
        };

    internal static void Start(RunState run, Snapshot[]? snapshots)
    {
        if (snapshots == null) return;
        EventSynchronizer sync = RunManager.Instance.EventSynchronizer;
        foreach (Snapshot saved in snapshots)
        {
            Player player = run.GetPlayer(saved.PlayerId) ?? throw new InvalidDataException("待确认的事件选牌缺少玩家。");
            EventModel model = sync.GetEventForPlayer(player);
            EventOption? selected = model.CurrentOptions.FirstOrDefault(option => option.TextKey == saved.Option);
            if (selected == null || saved.Relic == null && !Supports(model.GetType(), saved.Callback) ||
                saved.Candidates.Any(slot => slot >= player.Deck.Cards.Count) ||
                RelayPendingCardReward.NextChoiceId(run, player) != saved.ChoiceId + 1)
            {
                throw new InvalidDataException("待确认的事件选牌与原选项、牌组或选择编号不一致。");
            }
            Work work = new(model, saved.Option, saved.Callback, saved);
            Func<Task> resume = saved.Relic == null ? RelayEventCombatResync.BindOption(model, saved.Callback)
                : PrepareRelicContinuation(work, player, selected, saved.Relic);
            EventOption continuation = new(model, resume, selected.Title, selected.Description, saved.Option, selected.HoverTips);
            Task task = TaskHelper.RunSafely(RunTracked(work, () =>
                (Task)AccessTools.Method(typeof(EventSynchronizer), "ChooseOrFinish").Invoke(null, [model, continuation])!));
            object playerState = AccessTools.Method(typeof(EventSynchronizer), "GetPlayerEventState").Invoke(sync, [player])!;
            AccessTools.Method(typeof(EventSynchronizer), "TrackOptionTask").Invoke(sync, [playerState, task]);
            if (!work.Opened)
            {
                throw new InvalidDataException("事件回调没有接回原版选牌。");
            }
        }
    }

    private static async Task RunTracked(Work work, Func<Task> callback)
    {
        var works = work.Model == null ? null : Active.GetOrCreateValue((RunState)work.Owner.RunState);
        works?.Add(work);
        Work? previous = Current.Value;
        Current.Value = work;
        try { await callback(); }
        finally
        {
            Current.Value = previous;
            works?.Remove(work);
        }
    }

    [HarmonyPatch(typeof(EventOption), nameof(EventOption.Chosen))]
    private static class TrackOptionPatch
    {
        private static bool Prefix(EventOption __instance, ref Task __result)
        {
            if (Current.Value != null || RunManager.Instance.DebugOnlyGetState()?.CurrentRoom is not EventRoom ||
                AccessTools.PropertyGetter(typeof(EventOption), "OnChosen").Invoke(__instance, null) is not Func<Task> action)
            {
                return true;
            }
            Work? work = action.Target is EventModel model && Supports(model.GetType(), action.Method.Name)
                ? new(model, __instance.TextKey, action.Method.Name)
                : TrackAncientRelic(__instance, action);
            if (work == null) return true;
            // Reenter with the context installed so the native option and its UI callbacks run once.
            __result = RunTracked(work, __instance.Chosen);
            return false;
        }
    }

    private static bool BeginChoice(Player player, Selector screen, Func<CardModel[]> getCandidates,
        Func<IReadOnlyList<CardModel>, Godot.Control> open, ref Task<IEnumerable<CardModel>> result, out Work? work)
    {
        work = null;
        if (Current.Value is not { } active || !ReferenceEquals(active.Owner, player)) return true;
        work = active;
        active.Screen = screen;
        if (active.Restore is { } saved && !active.Opened)
        {
            if (saved.Screen != screen) throw new InvalidDataException("原事件选牌类型不一致。");
            active.Candidates = saved.Candidates.Select(slot => player.Deck.Cards[slot]).ToArray();
            active.ChoiceId = saved.ChoiceId;
            result = ResumeChoiceAsync(active, player, open);
            return false;
        }
        active.ChoiceId = RelayPendingCardReward.NextChoiceId((RunState)player.RunState, player);
        active.Candidates = getCandidates();
        return true;
    }

    private static void FinishChoice(ref Task<IEnumerable<CardModel>> result, Work? work)
    {
        if (work == null) return;
        work.Waiting = !result.IsCompleted;
        result = AwaitChoiceAsync(result, work);
    }

    private static async Task<IEnumerable<CardModel>> AwaitChoiceAsync(Task<IEnumerable<CardModel>> result, Work work)
    {
        try { return await result; }
        finally { work.Waiting = false; }
    }

    private static async Task<IEnumerable<CardModel>> ResumeChoiceAsync(Work work, Player player,
        Func<IReadOnlyList<CardModel>, Godot.Control> open)
    {
        RunManager manager = RunManager.Instance;
        var sync = manager.PlayerChoiceSynchronizer;
        var run = player.RunState;
        if (!LocalContext.IsMe(player))
        {
            work.Opened = true;
            return (await sync.WaitForRemoteChoice(player, work.ChoiceId)).AsDeckCards();
        }

        Godot.Control screen = open(work.Candidates!);
        RecoveredScreens.Add(screen, new object());
        Task<IEnumerable<CardModel>> selection = screen switch
        {
            NDeckCardSelectScreen deck => deck.CardsSelected(),
            NDeckUpgradeSelectScreen upgrade => upgrade.CardsSelected(),
            NDeckTransformSelectScreen transform => transform.CardsSelected(),
            NDeckEnchantSelectScreen enchant => enchant.CardsSelected(),
            _ => throw new InvalidDataException("未知的事件选牌界面。")
        };
        work.Opened = true;
        var cards = await selection;
        if (!ReferenceEquals(manager.DebugOnlyGetState(), run) || manager.IsCleaningUp ||
            !ReferenceEquals(manager.PlayerChoiceSynchronizer, sync) || !manager.NetService.IsConnected)
        {
            throw new OperationCanceledException();
        }
        sync.SyncLocalChoice(player, work.ChoiceId, PlayerChoiceResult.FromMutableDeckCards(cards));
        return cards;
    }

    [HarmonyPatch(typeof(CardSelectCmd), nameof(CardSelectCmd.FromDeckGeneric))]
    private static class DeckPatch
    {
        private static bool Prefix(Player player, CardSelectorPrefs prefs, Func<CardModel, bool>? filter,
            Func<CardModel, int>? sortingOrder, ref Task<IEnumerable<CardModel>> __result,
            out (Work? Event, Func<Task<IEnumerable<CardModel>>, Task<IEnumerable<CardModel>>>? Shop) __state)
        {
            __state = default;
            var deck = player.Deck.Cards.Where(card => filter?.Invoke(card) ?? true);
            var candidates = sortingOrder == null ? deck : deck.OrderBy(sortingOrder);
            if (!RelayPendingDeckChoice.AttachShopRelic(player, prefs, candidates, null, 0, ref __result, out __state.Shop))
                return false;
            return BeginChoice(player, Selector.Deck, () => candidates.ToArray(), cards =>
            {
                var screen = NDeckCardSelectScreen.Create(cards, prefs);
                (NOverlayStack.Instance ?? throw new InvalidDataException("无法打开事件选牌界面。")).Push(screen);
                return screen;
            }, ref __result, out __state.Event);
        }

        private static void Postfix(ref Task<IEnumerable<CardModel>> __result,
            (Work? Event, Func<Task<IEnumerable<CardModel>>, Task<IEnumerable<CardModel>>>? Shop) __state)
        {
            if (__state.Shop != null) __result = __state.Shop(__result);
            FinishChoice(ref __result, __state.Event);
        }
    }

    [HarmonyPatch(typeof(CardSelectCmd), nameof(CardSelectCmd.FromDeckForUpgrade))]
    private static class UpgradePatch
    {
        private static bool Prefix(Player player, CardSelectorPrefs prefs,
            ref Task<IEnumerable<CardModel>> __result, out Work? __state) =>
            BeginChoice(player, Selector.Upgrade, () => player.Deck.Cards.Where(card => card.IsUpgradable).ToArray(),
                cards => NDeckUpgradeSelectScreen.ShowScreen(cards, prefs, player.RunState), ref __result, out __state);

        private static void Postfix(ref Task<IEnumerable<CardModel>> __result, Work? __state) => FinishChoice(ref __result, __state);
    }

    [HarmonyPatch(typeof(CardSelectCmd), nameof(CardSelectCmd.FromDeckForTransformation))]
    private static class TransformPatch
    {
        private static bool Prefix(Player player, CardSelectorPrefs prefs, Func<CardModel, CardTransformation>? cardToTransformation,
            ref Task<IEnumerable<CardModel>> __result, out Work? __state) =>
            BeginChoice(player, Selector.Transform,
                () => player.Deck.Cards.Where(card => card.Type != CardType.Quest && card.IsTransformable).ToArray(),
                cards => NDeckTransformSelectScreen.ShowScreen(cards,
                    cardToTransformation ?? (card => new CardTransformation(card)), prefs), ref __result, out __state);

        private static void Postfix(ref Task<IEnumerable<CardModel>> __result, Work? __state) => FinishChoice(ref __result, __state);
    }

    [HarmonyPatch(typeof(CardSelectCmd), nameof(CardSelectCmd.FromDeckForEnchantment),
        [typeof(IReadOnlyList<CardModel>), typeof(EnchantmentModel), typeof(int), typeof(CardSelectorPrefs)])]
    private static class EnchantPatch
    {
        private static bool Prefix(IReadOnlyList<CardModel> cards, EnchantmentModel enchantment, int amount, CardSelectorPrefs prefs,
            ref Task<IEnumerable<CardModel>> __result,
            out (Work? Event, Func<Task<IEnumerable<CardModel>>, Task<IEnumerable<CardModel>>>? Shop) __state)
        {
            __state = default;
            if (cards.Count == 0) return true;
            Player player = cards[0].Owner;
            var candidates = player.Deck.Cards.Where(cards.Contains);
            return RelayPendingDeckChoice.AttachShopRelic(player, prefs, candidates, enchantment, amount, ref __result, out __state.Shop) &&
                BeginChoice(player, Selector.Enchant, () => candidates.ToArray(),
                    options => NDeckEnchantSelectScreen.ShowScreen(options, enchantment, amount, prefs), ref __result, out __state.Event);
        }

        private static void Postfix(ref Task<IEnumerable<CardModel>> __result,
            (Work? Event, Func<Task<IEnumerable<CardModel>>, Task<IEnumerable<CardModel>>>? Shop) __state)
        {
            if (__state.Shop != null) __result = __state.Shop(__result);
            FinishChoice(ref __result, __state.Event);
        }
    }

    private static bool SkipSettledEffect(Player player) =>
        Current.Value is { Model: not null, Restore: not null, Opened: false } work && ReferenceEquals(work.Owner, player);

    private static Task PayForChoice(decimal amount, Player player, GoldLossType type) =>
        SkipSettledEffect(player) ? Task.CompletedTask : PlayerCmd.LoseGold(amount, player, type);

    private static Task<CardModel?> AddChoiceCurse<T>(Player player) where T : CardModel =>
        SkipSettledEffect(player) ? Task.FromResult<CardModel?>(null) : CardPileCmd.AddCurseToDeck<T>(player);

    private static Task<IEnumerable<DamageResult>> ApplyChoiceDamage(PlayerChoiceContext context, Creature target,
        decimal amount, ValueProp props, CardModel? cardSource, CardPlay? cardPlay) =>
        Current.Value is { Model: not null, Restore: not null, Opened: false } work && ReferenceEquals(work.Owner.Creature, target)
            ? Task.FromResult<IEnumerable<DamageResult>>([])
            : CreatureCmd.Damage(context, target, amount, props, cardSource, cardPlay);

    private static Task HealBeforeChoice(Creature target, decimal amount, bool playAnim) =>
        Current.Value is { Model: not null, Restore: not null, Opened: false } work && ReferenceEquals(work.Owner.Creature, target)
            ? Task.CompletedTask : CreatureCmd.Heal(target, amount, playAnim);

    [HarmonyPatch]
    private static class SkipSettledEffectsPatch
    {
        private static IEnumerable<MethodBase> TargetMethods()
        {
            foreach (var (type, name) in new[]
            {
                (typeof(EndlessConveyor), "GrabSomethingOffTheBelt"), (typeof(MorphicGrove), "Group"),
                (typeof(WaterloggedScriptorium), "PricklySponge"), (typeof(WaterloggedScriptorium), "TentacleQuill"),
                (typeof(GraveOfTheForgotten), "Confront"), (typeof(Trial), "MerchantInnocent"),
                (typeof(Trial), "NondescriptInnocent"), (typeof(StoneOfAllTime), "Push"), (typeof(SapphireSeed), "Eat")
            })
            {
                yield return AccessTools.AsyncMoveNext(AccessTools.Method(type, name));
            }
        }

        private static IEnumerable<CodeInstruction> Transpiler(IEnumerable<CodeInstruction> instructions)
        {
            foreach (CodeInstruction instruction in instructions)
            {
                if (instruction.operand is MethodInfo method)
                {
                    if (method.DeclaringType == typeof(PlayerCmd) && method.Name == nameof(PlayerCmd.LoseGold))
                        instruction.operand = AccessTools.Method(typeof(RelayPendingEventChoice), nameof(PayForChoice));
                    else if (method.DeclaringType == typeof(CardPileCmd) && method.Name == nameof(CardPileCmd.AddCurseToDeck))
                        instruction.operand = AccessTools.Method(typeof(RelayPendingEventChoice), nameof(AddChoiceCurse), null,
                            method.GetGenericArguments());
                    else if (method.DeclaringType == typeof(CreatureCmd) && method.Name == nameof(CreatureCmd.Damage))
                        instruction.operand = AccessTools.Method(typeof(RelayPendingEventChoice), nameof(ApplyChoiceDamage));
                    else if (method.DeclaringType == typeof(CreatureCmd) && method.Name == nameof(CreatureCmd.Heal))
                        instruction.operand = AccessTools.Method(typeof(RelayPendingEventChoice), nameof(HealBeforeChoice));
                }
                yield return instruction;
            }
        }
    }

    [HarmonyPatch]
    private static class WaitForAcceptancePatch
    {
        private static IEnumerable<MethodBase> TargetMethods()
        {
            foreach (Type screen in new[] { typeof(NDeckCardSelectScreen), typeof(NDeckUpgradeSelectScreen), typeof(NDeckEnchantSelectScreen) })
            {
                yield return AccessTools.Method(screen, "CloseSelection");
                yield return AccessTools.Method(screen, "CheckIfSelectionComplete");
            }
            yield return AccessTools.Method(typeof(NDeckTransformSelectScreen), "CloseSelection");
            yield return AccessTools.Method(typeof(NDeckTransformSelectScreen), "CompleteSelection");
            foreach (MethodBase method in GeneratedScreenControls()) yield return method;
        }

        private static bool Prefix(Godot.Control __instance) =>
            !RecoveredScreens.TryGetValue(__instance, out _) || !RelayRejoinPause.IsActive;
    }
}
