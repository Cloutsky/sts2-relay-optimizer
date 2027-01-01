using MegaCrit.Sts2.Core.Entities.Merchant;
using MegaCrit.Sts2.Core.Helpers;
using MegaCrit.Sts2.Core.Localization;
using MegaCrit.Sts2.Core.Models;
using MegaCrit.Sts2.Core.Rooms;
using MegaCrit.Sts2.Core.Runs;
using MegaCrit.Sts2.Core.Runs.History;
using MegaCrit.Sts2.Core.Saves;
using MegaCrit.Sts2.Core.Saves.Runs;

namespace Sts2RelayOptimizer;

internal static class RelayDecisionHistory
{
    internal sealed record Entry(int Floor, ulong PlayerId, string Text);

    // Rebuild from the active run each time, including after a reload or reconnect.
    internal static IEnumerable<Entry> Read(RunState run)
    {
        int floor = run.TotalFloor;
        foreach (var act in run.MapPointHistory.Reverse())
        {
            foreach (MapPointHistoryEntry point in act.Reverse())
            {
                foreach (var stats in point.PlayerStats)
                {
                    string summary;
                    try { summary = Describe(point, stats); }
                    catch (Exception error)
                    {
                        RelayLog.Warn($"无法显示第 {floor} 层的一条历史记录：{error.Message}");
                        continue;
                    }
                    if (summary.Length > 0) yield return new Entry(floor, stats.PlayerId, summary);
                }
                floor--;
            }
        }
    }

    private static string Describe(MapPointHistoryEntry point, PlayerMapPointHistoryEntry stats)
    {
        List<string> actions = [];
        void Group(string key, IEnumerable<string> items)
        {
            string text = string.Join(RelayText.Get("decisions.separator"), items);
            if (text.Length > 0) actions.Add(RelayText.Get("decisions." + key, text));
        }

        ModelId? eventId = point.FirstRoomOfType(RoomType.Event)?.ModelId;
        if (stats.GetAncientPickedChoiceLoc() is { } ancient)
            actions.Add(RelayText.Get("decisions.choose", Title(ancient.GetFormattedText, ancient.LocEntryKey)));
        foreach (var choice in stats.EventChoices)
            actions.Add(RelayText.Get("decisions.choose", EventTitle(eventId, choice)));
        foreach (string option in stats.RestSiteChoices)
        {
            string name = Title(() => new LocString("rest_site_ui", $"OPTION_{option}.name").GetFormattedText(), option);
            actions.Add(RelayText.Get("decisions.choose", name));
        }

        // A selected card also appears in CardsGained. Consume one matching copy per choice.
        var gained = stats.CardsGained.ToList();
        List<string> picked = [];
        foreach (var choice in stats.CardChoices.Where(c => c.wasPicked))
        {
            picked.Add(Card(choice.Card));
            int index = gained.FindIndex(c => c.Id == choice.Card.Id && c.CurrentUpgradeLevel == choice.Card.CurrentUpgradeLevel);
            if (index < 0) index = gained.FindIndex(c => c.Id == choice.Card.Id);
            if (index >= 0) gained.RemoveAt(index);
        }
        Group("pick", picked);
        if (picked.Count == 0 && stats.CardChoices.Count > 0)
            actions.Add(RelayText.Get("decisions.skip"));

        List<string> purchases = [];
        purchases.AddRange(stats.BoughtRelics.Select(Relic));
        purchases.AddRange(stats.BoughtPotions.Select(Potion));
        foreach (var id in stats.BoughtColorless)
        {
            int index = gained.FindIndex(card => card.Id == id);
            purchases.Add(index < 0 ? CardTitle(id) : Card(gained[index]));
            if (index >= 0) gained.RemoveAt(index);
        }
        Group("buy", purchases);
        Group("take", stats.BlitzMerchantChoices.Where(c => c.wasPicked).Select(c =>
            Title(() => BlitzMerchantEntry.GetTitleForHistory(c).GetFormattedText(), c.Type.ToString())));
        if (stats.GoldSpent > 0) actions.Add(RelayText.Get("decisions.spend", stats.GoldSpent));
        if (stats.GoldLost > 0) actions.Add(RelayText.Get("decisions.lose", stats.GoldLost));

        // Only colorless card purchases have an explicit flag. Other shop cards could also
        // come from a relic effect, so describe the location when the source is ambiguous.
        Group(point.HasRoomOfType(RoomType.Shop) ? "shop" : "gain", gained.Select(Card));
        List<string> rewards = [];
        rewards.AddRange(OtherRewards(stats.RelicChoices, stats.BoughtRelics).Select(Relic));
        rewards.AddRange(OtherRewards(stats.PotionChoices, stats.BoughtPotions).Select(Potion));
        if (stats.GoldGained > 0) rewards.Add(RelayText.Get("decisions.gold", stats.GoldGained));
        Group("gain", rewards);

        // Upgrade history stores IDs alone. A plus denotes the upgrade without inventing a level.
        Group("upgrade", stats.UpgradedCards.Select(id => CardTitle(id) + "+"));
        Group("remove", stats.CardsRemoved.Select(Card).Concat(stats.RelicsRemoved.Select(Relic)));
        foreach (var change in stats.CardsTransformed)
            actions.Add(RelayText.Get("decisions.transform", Card(change.OriginalCard), Card(change.FinalCard)));
        foreach (var enchant in stats.CardsEnchanted)
        {
            var id = enchant.Enchantment;
            string effect = Title(() => SaveUtil.EnchantmentOrDeprecated(id).Title.GetFormattedText(), id.Entry);
            actions.Add(RelayText.Get("decisions.enchant", Card(enchant.Card), effect));
        }
        return string.Join("   ·   ", actions);
    }

    private static IEnumerable<ModelId> OtherRewards(IEnumerable<ModelChoiceHistoryEntry> choices, List<ModelId> bought)
    {
        var purchases = bought.ToList();
        foreach (var item in choices)
            if (item.wasPicked && !purchases.Remove(item.choice)) yield return item.choice;
    }

    private static string EventTitle(ModelId? eventId, EventOptionHistoryEntry choice) =>
        Title(() =>
        {
            // Format a private copy without changing the event's saved variables.
            LocString title = new(choice.Title.LocTable, choice.Title.LocEntryKey);
            if (eventId != null) SaveUtil.EventOrDeprecated(eventId).DynamicVars.AddTo(title);
            title.AddVariablesFrom(choice.Title);
            if (choice.Variables != null)
                foreach (var pair in choice.Variables) title.AddObj(pair.Key, pair.Value);
            return title.GetFormattedText();
        }, choice.Title.LocEntryKey);

    private static string Card(SerializableCard card) =>
        card.Id is { } id ? CardTitle(id, card.CurrentUpgradeLevel) : RelayText.Get("default.unknown");

    private static string CardTitle(ModelId id, int level = 0) => Title(() =>
    {
        CardModel card = SaveUtil.CardOrDeprecated(id);
        if (level == 0) return card.Title;
        return card.Title + (card.MaxUpgradeLevel > 1 ? $"+{level}" : "+");
    }, id.Entry);

    private static string Relic(ModelId id) =>
        Title(() => SaveUtil.RelicOrDeprecated(id).Title.GetFormattedText(), id.Entry);
    private static string Potion(ModelId id) =>
        Title(() => SaveUtil.PotionOrDeprecated(id).Title.GetFormattedText(), id.Entry);

    private static string Title(Func<string> read, string fallback)
    {
        try
        {
            string value = read().StripBbCode().Trim();
            return value.Length > 0 ? value : fallback;
        }
        catch (Exception)
        {
            return fallback;
        }
    }
}
