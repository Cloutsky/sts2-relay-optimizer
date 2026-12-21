using System.Reflection;
using HarmonyLib;
using MegaCrit.Sts2.Core.Assets;
using MegaCrit.Sts2.Core.Entities.Cards;
using MegaCrit.Sts2.Core.Events;
using MegaCrit.Sts2.Core.HoverTips;
using MegaCrit.Sts2.Core.Localization;
using MegaCrit.Sts2.Core.Localization.DynamicVars;
using MegaCrit.Sts2.Core.Models;
using MegaCrit.Sts2.Core.Models.Cards;
using MegaCrit.Sts2.Core.Models.Events;
using MegaCrit.Sts2.Core.Models.Enchantments;
using MegaCrit.Sts2.Core.Models.Relics;
using MegaCrit.Sts2.Core.Nodes.Rooms;
using Page = Sts2RelayOptimizer.RelayEventPageResync.PlayerPage;

namespace Sts2RelayOptimizer;

internal sealed record EventPageData(int Step = 0, int CardIndex = -1, int[]? SkippedCards = null,
    string? Model = null, string? Previous = null)
{
    public RelaySpecialEventResync.SpecialState? Special { get; init; }
    public string? DescriptionTable { get; init; }
}

internal static class RelayEventPageAdapters
{
    private readonly record struct Choice(string Key, string? Method);
    private const string ConveyorGrab = "ENDLESS_CONVEYOR.pages.GRAB_SOMETHING_OFF_THE_BELT";
    private const string ConveyorOptions = "ENDLESS_CONVEYOR.pages.ALL.options.";
    private const string TinkerType = "TINKER_TIME.pages.CHOOSE_CARD_TYPE";
    private const string TinkerRider = "TINKER_TIME.pages.CHOOSE_RIDER";
    private const string TrialFormat = "TRIAL.trialFormat";

    internal static bool Supports(Type type) =>
        type == typeof(AbyssalBaths) || type == typeof(ColossalFlower) || type == typeof(DenseVegetation) ||
        type == typeof(MuseumOfTorture) || type == typeof(PunchOff) || type == typeof(RoundTeaParty) ||
        type == typeof(SlipperyBridge) || type == typeof(TabletOfTruth) || type == typeof(TheLanternKey) ||
        type == typeof(WarHistorianRepy) || type == typeof(WaterfallOfObviousSecrets) || type == typeof(BattlewornDummy) ||
        type == typeof(DollRoom) || type == typeof(EndlessConveyor) || type == typeof(TinkerTime) || type == typeof(Trial) ||
        type == typeof(CrystalSphere) ||
        RelaySpecialEventResync.Supports(type) || RelayPendingEventChoice.Supports(type) || RelayEventRewardOffer.Supports(type);

    internal static string OptionKey(EventModel model, EventOption option) =>
        model is DollRoom && option.Title.LocTable == "relics" ? option.Title.LocEntryKey : option.TextKey;

    internal static EventPageData CaptureData(EventModel model, bool awaitingCards)
    {
        if (RelaySpecialEventResync.Supports(model.GetType()))
        {
            return new EventPageData
            {
                Special = RelaySpecialEventResync.Capture(model),
                DescriptionTable = model.Description?.LocTable
            };
        }
        if (model.IsFinished)
        {
            if (model is StoneOfAllTime && Get<PotionModel?>(model, "_drinkAndLiftPotion") is { } finishedPotion &&
                model.Description?.LocEntryKey == "STONE_OF_ALL_TIME.pages.LIFT.description")
            {
                return new EventPageData(Model: finishedPotion.Id.Entry);
            }
            return model is Trial && model.Description?.LocEntryKey == "TRIAL.trialResult"
                ? new EventPageData(Model: GetTrialResultKey(LastChoiceKey(model))) : new EventPageData();
        }
        switch (model)
        {
            case AbyssalBaths:
                return new EventPageData(Get<int>(model, "_lingerCount"));
            case ColossalFlower:
                return new EventPageData(Get<int>(model, "_numberOfDigs"));
            case TabletOfTruth:
                return new EventPageData(Get<int>(model, "_decipherCount"));
            case MuseumOfTorture:
                return new EventPageData(Model: Get<RelicModel>(model, "_offeredRelic")?.Id.Entry);
            case SlipperyBridge:
                List<CardModel> deck = model.Owner!.Deck.Cards.ToList();
                CardModel? card = Get<CardModel?>(model, "_randomCardToLose");
                HashSet<CardModel>? skipped = Get<HashSet<CardModel>?>(model, "_skippedRemovals");
                return new EventPageData(Get<int>(model, "_numberOfHoldOns"),
                    card == null ? -1 : deck.IndexOf(card),
                    skipped?.Select(ignored => deck.IndexOf(ignored)).Order().ToArray());
            case EndlessConveyor:
                object dish = Get<object>(model, "_currentDish");
                string dishId = (string)AccessTools.Field(dish.GetType(), "id").GetValue(dish)!;
                return new EventPageData(Get<int>(model, "_numOfGrabs"), Model: dishId,
                    Previous: LastChoiceKey(model, awaitingCards ? 1 : 0) is { } key && key.StartsWith(ConveyorOptions, StringComparison.Ordinal)
                        ? key[ConveyorOptions.Length..].Replace(".title", "", StringComparison.Ordinal) : null);
            case TinkerTime:
                return new EventPageData((int)Get<CardType>(model, "_chosenCardType"));
            case StoneOfAllTime:
                PotionModel? potion = Get<PotionModel?>(model, "_drinkAndLiftPotion");
                return new EventPageData(CardIndex: model.Owner!.PotionSlots.ToList().IndexOf(potion),
                    Model: potion?.Id.Entry);
            default:
                return new EventPageData();
        }
    }

    internal static bool CanRestore(Type type, Page page)
    {
        if (!Supports(type) || string.IsNullOrEmpty(page.Description))
        {
            return false;
        }
        if (RelaySpecialEventResync.Supports(type))
        {
            return RelaySpecialEventResync.CanRestore(type, page);
        }
        if (page.Finished)
        {
            return page.Options.Length == 0 &&
                (type != typeof(StoneOfAllTime) || page.Description != "STONE_OF_ALL_TIME.pages.LIFT.description" || page.Data.Model != null) &&
                (type != typeof(Trial) || page.Description != "TRIAL.trialResult" ||
                 page.Data.Model is "TRIAL.pages.MERCHANT_GUILTY.description" or "TRIAL.pages.MERCHANT_INNOCENT.description" or
                    "TRIAL.pages.NOBLE_GUILTY.description" or "TRIAL.pages.NOBLE_INNOCENT.description" or
                    "TRIAL.pages.NONDESCRIPT_GUILTY.description" or "TRIAL.pages.NONDESCRIPT_INNOCENT.description");
        }
        if (type == typeof(MuseumOfTorture) && page.Data.Model is not ("OBSIDIAN_VICE" or "THUMBSCREW" or "TORMENTOUS_COLLAR"))
        {
            return false;
        }
        if (type == typeof(SlipperyBridge) &&
            (page.Data.CardIndex < 0 || page.Data.SkippedCards?.Any(index => index < 0) == true))
        {
            return false;
        }
        if (type == typeof(EndlessConveyor) && (DishMethod(page.Data.Model) == null || page.Data.Step < 1 ||
            !page.Initial && DishMethod(page.Data.Previous) == null))
        {
            return false;
        }
        if (page.Initial && type != typeof(SlipperyBridge))
        {
            return page.Options.Length > 0;
        }
        if (type == typeof(DollRoom))
        {
            int count = page.Description switch
            {
                "DOLL_ROOM.pages.TAKE_SOME_TIME.description" => 2,
                "DOLL_ROOM.pages.EXAMINE.description" => 3,
                _ => 0
            };
            return count > 0 && page.Options.Length == count && page.Options.Distinct(StringComparer.Ordinal).Count() == count
                && page.Options.All(key => key is "DAUGHTER_OF_THE_WIND.title" or "MR_STRUGGLES.title" or "BING_BONG.title");
        }
        if (type == typeof(TinkerTime))
        {
            return page.Options.Length == 2 && page.Options.Distinct(StringComparer.Ordinal).Count() == 2 &&
                (page.Description == TinkerType + ".description"
                    ? page.Options.All(key => key is TinkerType + ".options.ATTACK" or TinkerType + ".options.SKILL" or TinkerType + ".options.POWER")
                    : page.Description == TinkerRider + ".description" &&
                      page.Options.All(key => RiderFromKey(key, (CardType)page.Data.Step) != TinkerTime.RiderEffect.None));
        }
        Choice[]? choices = Describe(type, page);
        return choices != null && choices.Select(choice => choice.Key).SequenceEqual(page.Options);
    }

    private static Choice[]? Describe(Type type, Page page)
    {
        string description = page.Description;
        int step = page.Data.Step;
        if (type == typeof(AbyssalBaths) &&
            (step == 0 && description == "ABYSSAL_BATHS.pages.IMMERSE.description" ||
             step is >= 1 and <= 9 && (description == "ABYSSAL_BATHS.pages.DEATH_WARNING.description" ||
                                       description == $"ABYSSAL_BATHS.pages.LINGER{step}.description")))
        {
            return [new("ABYSSAL_BATHS.pages.ALL.options.LINGER", "Linger"),
                new("ABYSSAL_BATHS.pages.ALL.options.EXIT_BATHS", "ExitBaths")];
        }
        if (type == typeof(ColossalFlower) && step is 1 or 2 &&
            description == $"COLOSSAL_FLOWER.pages.REACH_DEEPER_{step}.description")
        {
            const string deeper = "COLOSSAL_FLOWER.pages.REACH_DEEPER_";
            return step == 1 ? [new(deeper + "1.options.EXTRACT_CURRENT_PRIZE_2", "ExtractCurrentPrize"),
                new(deeper + "1.options.REACH_DEEPER_2", "ReachDeeper")]
                : [new(deeper + "2.options.EXTRACT_INSTEAD", "ExtractInstead"),
                    new(deeper + "2.options.POLLINOUS_CORE", "ObtainPollinousCore")];
        }
        if (type == typeof(TabletOfTruth) && step is >= 1 and <= 4 &&
            description == $"TABLET_OF_TRUTH.pages.DECIPHER_{step}.description")
        {
            return [new($"TABLET_OF_TRUTH.pages.DECIPHER_{step}.options.DECIPHER", "Decipher"),
                new("TABLET_OF_TRUTH.pages.DECIPHER.options.GIVE_UP", "GiveUp")];
        }
        if (type == typeof(SlipperyBridge) && step >= 0 &&
            description == (step == 0 ? "SLIPPERY_BRIDGE.pages.INITIAL.description"
                : $"SLIPPERY_BRIDGE.pages.HOLD_ON_{BridgeSuffix(step - 1)}.description"))
        {
            string holdOn = step == 0 ? "SLIPPERY_BRIDGE.pages.INITIAL.options.HOLD_ON_0"
                : $"SLIPPERY_BRIDGE.pages.HOLD_ON_{BridgeSuffix(step - 1)}.options.HOLD_ON_{BridgeSuffix(step)}";
            return [new("SLIPPERY_BRIDGE.pages.INITIAL.options.OVERCOME", "Overcome"), new(holdOn, "HoldOn")];
        }
        if (type == typeof(WaterfallOfObviousSecrets) && description == "WATERFALL_OF_OBVIOUS_SECRETS.pages.ENTER.description")
        {
            const string options = "WATERFALL_OF_OBVIOUS_SECRETS.pages.ENTER.options.";
            Choice negotiate = page.Options.Contains(options + "NEGOTIATE_LOCKED", StringComparer.Ordinal)
                ? new(options + "NEGOTIATE_LOCKED", null) : new(options + "NEGOTIATE", "Negotiate");
            return [new(options + "BE_NICE", "BeNice"), new(options + "BEAT_UP", "BeatUp"), negotiate];
        }
        if (type == typeof(MuseumOfTorture))
        {
            return description switch
            {
                "MUSEUM_OF_TORTURE.pages.LOCKED.description" => [new("MUSEUM_OF_TORTURE.pages.LOCKED.options.CONTINUE", "ViewDisplay")],
                "MUSEUM_OF_TORTURE.pages.DISPLAY.description" => [new("MUSEUM_OF_TORTURE.pages.DISPLAY.options.TAKE", "TakeRelic"),
                    new("MUSEUM_OF_TORTURE.pages.DISPLAY.options.BREAK_OUT", "BreakOut")],
                _ => null
            };
        }
        if (type == typeof(EndlessConveyor) && description == ConveyorGrab + ".description")
        {
            string key = page.Options.Contains(ConveyorOptions + "LOCKED", StringComparer.Ordinal)
                ? ConveyorOptions + "LOCKED" : ConveyorOptions + page.Data.Model;
            return [new(key, key.EndsWith(".LOCKED", StringComparison.Ordinal) ? null : "GrabSomethingOffTheBelt"),
                new(ConveyorGrab + ".options.LEAVE", "Leave")];
        }
        if (type == typeof(Trial))
        {
            if (description == "TRIAL.pages.REJECT.description")
            {
                return [new("TRIAL.pages.REJECT.options.ACCEPT", "Accept"), new("TRIAL.pages.REJECT.options.DOUBLE_DOWN", "DoubleDown")];
            }
            if (description == TrialFormat)
            {
                return TrialPage(page.Options) switch
                {
                    "MERCHANT" => [new("TRIAL.pages.MERCHANT.options.GUILTY", "MerchantGuilty"),
                        new("TRIAL.pages.MERCHANT.options.INNOCENT", "MerchantInnocent")],
                    "NOBLE" => [new("TRIAL.pages.NOBLE.options.GUILTY", "NobleGuilty"),
                        new("TRIAL.pages.NOBLE.options.INNOCENT", "NobleInnocent")],
                    "NONDESCRIPT" => [new("TRIAL.pages.NONDESCRIPT.options.GUILTY", "NondescriptGuilty"),
                        new("TRIAL.pages.NONDESCRIPT.options.INNOCENT", "NondescriptInnocent")],
                    _ => null
                };
            }
        }
        return description switch
        {
            "DENSE_VEGETATION.pages.REST.description" when type == typeof(DenseVegetation) =>
                [new("DENSE_VEGETATION.pages.REST.options.FIGHT", "Fight")],
            "PUNCH_OFF.pages.I_CAN_TAKE_THEM.description" when type == typeof(PunchOff) =>
                [new("PUNCH_OFF.pages.I_CAN_TAKE_THEM.options.FIGHT", "Fight")],
            "THE_LANTERN_KEY.pages.KEEP_THE_KEY.description" when type == typeof(TheLanternKey) =>
                [new("THE_LANTERN_KEY.pages.KEEP_THE_KEY.options.FIGHT", "Fight")],
            "ROUND_TEA_PARTY.pages.PICK_FIGHT.description" when type == typeof(RoundTeaParty) =>
                [new("ROUND_TEA_PARTY.pages.PICK_FIGHT.options.CONTINUE_FIGHT", "ContinueFight")],
            "WAR_HISTORIAN_REPY.pages.UNLOCK_CAGE.description" when type == typeof(WarHistorianRepy) =>
                [new("WAR_HISTORIAN_REPY.pages.INITIAL.options.UNLOCK_CHEST", "SecondUnlockChest")],
            "WAR_HISTORIAN_REPY.pages.UNLOCK_CHEST.description" when type == typeof(WarHistorianRepy) =>
                [new("WAR_HISTORIAN_REPY.pages.INITIAL.options.UNLOCK_CAGE", "SecondUnlockCage")],
            _ => null
        };
    }

    internal static IReadOnlyList<EventOption> RestoreOptions(EventModel model, Page page, LocString description, bool awaitingCards)
    {
        if (RelaySpecialEventResync.Supports(model.GetType()))
        {
            return RelaySpecialEventResync.RestoreOptions(model, page);
        }
        if (page.Finished)
        {
            if (model is Trial && page.Data.Model is { } resultKey)
            {
                description.Add(new StringVar("TrialResult", new LocString("events", resultKey).GetRawText()));
            }
            if (model is AromaOfChaos && page.Description == "AROMA_OF_CHAOS.pages.MAINTAIN_CONTROL.description")
            {
                description.Add("AromaPrinciple", new LocString("characters", model.Owner!.Character.Id.Entry + ".aromaPrinciple"));
            }
            if (model is StoneOfAllTime && page.Data.Model is { } potionId)
            {
                PotionModel potion = ModelDb.GetById<PotionModel>(new ModelId("POTION", potionId));
                Set(model, "_drinkAndLiftPotion", potion);
                description.Add("DrinkRandomPotion", potion.Title);
            }
            return [];
        }
        switch (model)
        {
            case AbyssalBaths:
                Set(model, "_lingerCount", page.Data.Step);
                break;
            case ColossalFlower:
                Set(model, "_numberOfDigs", page.Data.Step);
                break;
            case TabletOfTruth:
                Set(model, "_decipherCount", page.Data.Step);
                break;
            case SlipperyBridge:
                RestoreBridge(model, page.Data);
                break;
            case MuseumOfTorture:
                RelicModel relic = page.Data.Model switch
                {
                    "OBSIDIAN_VICE" => ModelDb.Relic<ObsidianVice>(),
                    "THUMBSCREW" => ModelDb.Relic<Thumbscrew>(),
                    _ => ModelDb.Relic<TormentousCollar>()
                };
                Set(model, "_offeredRelic", relic);
                if (page.Description == "MUSEUM_OF_TORTURE.pages.DISPLAY.description")
                {
                    description.Add("Relic", relic.Title);
                }
                break;
            case EndlessConveyor:
                RestoreConveyor(model, page.Data);
                break;
            case TinkerTime when !page.Initial:
                return RestoreTinkerOptions(model, page);
            case DollRoom when !page.Initial:
                return RestoreDollOptions(model, page);
            case Trial when page.Description == TrialFormat:
                description.Add(new StringVar("TrialStory",
                    new LocString("events", $"TRIAL.pages.{TrialPage(page.Options)}.description").GetRawText()));
                break;
            case StoneOfAllTime:
                return RestoreStoneOptions(model, page, awaitingCards);
        }
        if (awaitingCards)
        {
            return page.Options.Select(key => new EventOption(model, null, key)).ToArray();
        }
        if (page.Initial && model is not SlipperyBridge)
        {
            return RelayEventCombatResync.GenerateInitialOptions(model);
        }
        Choice[] choices = Describe(model.GetType(), page) ?? throw new InvalidDataException("未知的事件后续页。");
        return choices.Select(choice => CreateOption(model, choice, page.Data.Step)).ToArray();
    }

    private static IReadOnlyList<EventOption> RestoreStoneOptions(EventModel model, Page page, bool awaitingCards)
    {
        PotionModel? potion = page.Data.Model == null ? null : model.Owner!.PotionSlots.ElementAtOrDefault(page.Data.CardIndex);
        if (potion?.Id.Entry != page.Data.Model)
            throw new InvalidDataException("原版石碑事件的药水槽位与快照不一致。");
        Set(model, "_drinkAndLiftPotion", potion);
        model.Owner!.CanUseOrRemovePotions = false;
        if (potion != null)
        {
            ((StringVar)model.DynamicVars["DrinkRandomPotion"]).StringValue = potion.Title.GetFormattedText();
        }
        const string prefix = "STONE_OF_ALL_TIME.pages.INITIAL.options.";
        return page.Options.Select(key => (awaitingCards ? null : key) switch
        {
            prefix + "LIFT" when potion != null =>
                new EventOption(model, RelayEventCombatResync.BindOption(model, "Lift"), key, HoverTipFactory.FromPotion(potion)),
            prefix + "PUSH" => new EventOption(model, RelayEventCombatResync.BindOption(model, "Push"), key,
                HoverTipFactory.FromEnchantment<Vigorous>(model.DynamicVars["PushVigorousAmount"].IntValue))
                .ThatDoesDamage(model.DynamicVars["PushHpLoss"].BaseValue),
            _ => new EventOption(model, null, key)
        }).ToArray();
    }

    private static EventOption CreateOption(EventModel model, Choice choice, int step)
    {
        Func<Task>? action = choice.Method == null ? null : RelayEventCombatResync.BindOption(model, choice.Method);
        IEnumerable<IHoverTip> hints = choice.Method switch
        {
            "ObtainPollinousCore" => HoverTipFactory.FromRelic<PollinousCore>(),
            "Overcome" => [HoverTipFactory.FromCard(Get<CardModel>(model, "_randomCardToLose"))],
            "TakeRelic" => HoverTipFactory.FromRelic(Get<RelicModel>(model, "_offeredRelic")),
            "SecondUnlockChest" => HoverTipFactory.FromCardWithCardHoverTips<LanternKey>(),
            "SecondUnlockCage" => HoverTipFactory.FromRelic<HistoryCourse>().Concat(HoverTipFactory.FromCardWithCardHoverTips<LanternKey>()),
            "BeNice" => HoverTipFactory.FromCardWithCardHoverTips<DingyDagger>(),
            "BeatUp" => HoverTipFactory.FromCardWithCardHoverTips<Guilty>(),
            "GrabSomethingOffTheBelt" => DishHints(Get<string>(Get<object>(model, "_currentDish"), "id")),
            "MerchantGuilty" or "NobleInnocent" => HoverTipFactory.FromCardWithCardHoverTips<Regret>(),
            "MerchantInnocent" => HoverTipFactory.FromCardWithCardHoverTips<Shame>(),
            "NondescriptGuilty" => HoverTipFactory.FromCardWithCardHoverTips<Doubt>(),
            "NondescriptInnocent" => HoverTipFactory.FromCardWithCardHoverTips<Doubt>()
                .Append(HoverTipFactory.Static(StaticHoverTip.Transform)),
            _ => []
        };
        if (choice.Method == "DoubleDown")
        {
            return new EventOption(model, action, choice.Key, false, true).ThatWillKillPlayerIf(_ => true);
        }
        EventOption option = new(model, action, choice.Key, hints);
        switch (choice.Method)
        {
            case "Linger":
                return option.ThatDoesDamage(model.DynamicVars.Damage.IntValue - model.DynamicVars.MaxHp.BaseValue);
            case "ReachDeeper":
            case "ObtainPollinousCore":
                return option.ThatDoesDamage(AccessTools.StaticFieldRefAccess<int[]>(typeof(ColossalFlower), "_prizeDamage")[step]);
            case "Decipher":
                return option.ThatDecreasesMaxHp(model.DynamicVars["DecipherMaxHpLoss"].BaseValue);
            case "HoldOn":
                return option.ThatDoesDamage(model.DynamicVars["HpLoss"].BaseValue);
            case "ContinueFight":
                return option.ThatWontSaveToChoiceHistory();
            case "TakeRelic":
                option.Description.Add("Relic", Get<RelicModel>(model, "_offeredRelic").Title);
                break;
        }
        return option;
    }

    private static void RestoreBridge(EventModel model, EventPageData data)
    {
        IReadOnlyList<CardModel> cards = model.Owner!.Deck.Cards;
        if (data.CardIndex >= cards.Count || data.SkippedCards?.Any(index => index >= cards.Count) == true)
        {
            throw new InvalidDataException("滑桥事件中的卡牌不在已恢复的牌组中。");
        }
        CardModel card = cards[data.CardIndex];
        Set(model, "_numberOfHoldOns", data.Step);
        Set(model, "_randomCardToLose", card);
        Set(model, "_skippedRemovals", data.SkippedCards?.Select(index => cards[index]).ToHashSet());
        ((StringVar)model.DynamicVars["RandomCard"]).StringValue = card.Title;
    }

    private static string? DishMethod(string? id) => id switch
    {
        "CAVIAR" => "Caviar",
        "SPICY_SNAPPY" => "SpicySnappy",
        "JELLY_LIVER" => "JellyLiver",
        "FRIED_EEL" => "FriedEel",
        "SUSPICIOUS_CONDIMENT" => "SuspiciousCondiment",
        "CLAM_ROLL" => "ClamRoll",
        "GOLDEN_FYSH" => "GoldenFysh",
        "SEAPUNK_SALAD" => "SeapunkSalad",
        _ => null
    };

    private static IEnumerable<IHoverTip> DishHints(string id) => id switch
    {
        "SEAPUNK_SALAD" => HoverTipFactory.FromCardWithCardHoverTips<FeedingFrenzy>(),
        "JELLY_LIVER" => [HoverTipFactory.Static(StaticHoverTip.Transform)],
        _ => []
    };

    private static void RestoreConveyor(EventModel model, EventPageData data)
    {
        string id = data.Model!;
        Type dishType = AccessTools.Inner(typeof(EndlessConveyor), "Dish");
        object dish = Activator.CreateInstance(dishType, id, RelayEventCombatResync.BindOption(model, DishMethod(id)!),
            DishHints(id), 0f)!;
        Set(model, "_currentDish", dish);
        Set(model, "_numOfGrabs", data.Step);
        Set(model, "_lastDishId", id);
        ((StringVar)model.DynamicVars["CurrentDishTitle"]).StringValue =
            new LocString("events", $"ENDLESS_CONVEYOR.DISHES.{id}.title").GetFormattedText();
        if (data.Previous is { } previous)
        {
            ((StringVar)model.DynamicVars["LastDishTitle"]).StringValue =
                new LocString("events", $"ENDLESS_CONVEYOR.DISHES.{previous}.title").GetFormattedText();
        }
    }

    private static IReadOnlyList<EventOption> RestoreDollOptions(EventModel model, Page page)
    {
        var dolls = (Array)AccessTools.Field(typeof(DollRoom), "_dolls").GetValue(null)!;
        MethodInfo factory = AccessTools.Method(typeof(DollRoom), "OptionFromChoice");
        return page.Options.Select(key =>
        {
            object choice = dolls.Cast<object>().Single(doll => Get<RelicModel>(doll, "relic").Title.LocEntryKey == key);
            return (EventOption)factory.Invoke(model, [choice])!;
        }).ToArray();
    }

    private static TinkerTime.RiderEffect RiderFromKey(string key, CardType type)
    {
        const string prefix = TinkerRider + ".options.";
        if (!key.StartsWith(prefix, StringComparison.Ordinal) ||
            !Enum.TryParse(key[prefix.Length..], ignoreCase: true, out TinkerTime.RiderEffect rider) ||
            key != prefix + rider.ToString().ToUpperInvariant())
        {
            return TinkerTime.RiderEffect.None;
        }
        return (type, rider) switch
        {
            (CardType.Attack, TinkerTime.RiderEffect.Sapping or TinkerTime.RiderEffect.Violence or TinkerTime.RiderEffect.Choking) => rider,
            (CardType.Skill, TinkerTime.RiderEffect.Energized or TinkerTime.RiderEffect.Wisdom or TinkerTime.RiderEffect.Chaos) => rider,
            (CardType.Power, TinkerTime.RiderEffect.Expertise or TinkerTime.RiderEffect.Curious or TinkerTime.RiderEffect.Improvement) => rider,
            _ => TinkerTime.RiderEffect.None
        };
    }

    private static IReadOnlyList<EventOption> RestoreTinkerOptions(EventModel model, Page page)
    {
        CardType chosen = (CardType)page.Data.Step;
        Set(model, "_chosenCardType", chosen);
        if (page.Description == TinkerType + ".description")
        {
            MethodInfo hover = AccessTools.Method(typeof(TinkerTime), "GetCardTypeHoverTip");
            return page.Options.Select(key =>
            {
                (CardType type, string callback) = key switch
                {
                    TinkerType + ".options.ATTACK" => (CardType.Attack, "Attack"),
                    TinkerType + ".options.SKILL" => (CardType.Skill, "Skill"),
                    _ => (CardType.Power, "Power")
                };
                return new EventOption(model, RelayEventCombatResync.BindOption(model, callback), key,
                    (IHoverTip)hover.Invoke(model, [type])!);
            }).ToArray();
        }
        MethodInfo riderHover = AccessTools.Method(typeof(TinkerTime), "GetRiderHoverTip");
        MethodInfo riderChosen = AccessTools.Method(typeof(TinkerTime), "RiderChosen");
        return page.Options.Select(key =>
        {
            TinkerTime.RiderEffect rider = RiderFromKey(key, chosen);
            return new EventOption(model, () => (Task)riderChosen.Invoke(model, [rider])!, key,
                (IHoverTip)riderHover.Invoke(model, [rider])!);
        }).ToArray();
    }

    private static string? LastChoiceKey(EventModel model, int skip = 0)
    {
        var choices = model.Owner?.RunState.CurrentMapPointHistoryEntry?.GetEntry(model.Owner.NetId).EventChoices;
        return choices != null && choices.Count > skip ? choices[choices.Count - 1 - skip].Title?.LocEntryKey : null;
    }

    private static string? TrialPage(IEnumerable<string> keys)
    {
        string? first = keys.FirstOrDefault();
        return first switch
        {
            "TRIAL.pages.MERCHANT.options.GUILTY" => "MERCHANT",
            "TRIAL.pages.NOBLE.options.GUILTY" => "NOBLE",
            "TRIAL.pages.NONDESCRIPT.options.GUILTY" => "NONDESCRIPT",
            _ => null
        };
    }

    private static string? GetTrialResultKey(string? choice)
    {
        foreach (string story in new[] { "MERCHANT", "NOBLE", "NONDESCRIPT" })
        {
            foreach (string result in new[] { "GUILTY", "INNOCENT" })
            {
                if (choice == $"TRIAL.pages.{story}.options.{result}.title")
                {
                    return $"TRIAL.pages.{story}_{result}.description";
                }
            }
        }
        return null;
    }

    internal static void RestorePresentation(EventModel model, NEventRoom scene)
    {
        string? description = model.Description?.LocEntryKey;
        if (model is MuseumOfTorture && description != "MUSEUM_OF_TORTURE.pages.INITIAL.description")
        {
            int step = description == "MUSEUM_OF_TORTURE.pages.LOCKED.description" ? 2 : 3;
            AccessTools.Method(typeof(MuseumOfTorture), "SetPortrait").Invoke(model, [step]);
        }
        if (model is WaterfallOfObviousSecrets && description != "WATERFALL_OF_OBVIOUS_SECRETS.pages.INITIAL.description")
        {
            string path = (string)AccessTools.PropertyGetter(typeof(WaterfallOfObviousSecrets), "EnterWawterfallAsset").Invoke(null, null)!;
            scene.SetPortrait(PreloadManager.Cache.GetTexture2D(path));
        }
        if (model is Trial && description == TrialFormat &&
            TrialPage(model.CurrentOptions.Select(option => option.TextKey)) is { } trial)
        {
            string portrait = (string)AccessTools.PropertyGetter(typeof(Trial), "TrialStartedPath").Invoke(null, null)!;
            scene.SetPortrait(PreloadManager.Cache.GetTexture2D(portrait));
            string vfxField = trial switch
            {
                "MERCHANT" => "_trialMerchantVfx",
                "NOBLE" => "_trialNobleVfx",
                _ => "_trialNondescriptVfx"
            };
            string path = (string)AccessTools.Field(typeof(Trial), vfxField).GetValue(null)!;
            AccessTools.Method(typeof(Trial), "AddVfxAnchoredToPortrait").Invoke(model, [path]);
        }
    }

    private static string BridgeSuffix(int step) => step >= 7 ? "LOOP" : step.ToString(System.Globalization.CultureInfo.InvariantCulture);
    private static T Get<T>(object model, string field) => (T)AccessTools.Field(model.GetType(), field).GetValue(model)!;
    private static void Set(EventModel model, string field, object? value) => AccessTools.Field(model.GetType(), field).SetValue(model, value);
}
