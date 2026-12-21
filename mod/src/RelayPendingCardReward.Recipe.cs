using HarmonyLib;
using MegaCrit.Sts2.Core.Commands;
using MegaCrit.Sts2.Core.Entities.Players;
using MegaCrit.Sts2.Core.Models;
using MegaCrit.Sts2.Core.Models.Events;
using MegaCrit.Sts2.Core.Rewards;
using MegaCrit.Sts2.Core.Runs;
using MegaCrit.Sts2.Core.Saves.Runs;

namespace Sts2RelayOptimizer;

internal sealed partial class RelayPendingCardReward
{
    internal sealed record CardRecipe(CardCreationFlags Flags, string[]? Filter, bool Manual,
        string? Reroll, CardCreationFlags RerollFlags, string[]? RerollFilter, bool UpgradeAfterRoll);

    internal static SerializableReward CardMetadata(CardReward reward) => CardMetadata(reward, reward.Options);

    private static SerializableReward CardMetadata(CardReward reward, CardCreationOptions options) => new()
    {
        RewardType = RewardType.Card,
        Source = options.Source,
        RarityOdds = options.RarityOdds,
        CardPoolIds = options.CardPools.Select(pool => pool.Id).ToList(),
        OptionCount = (int)AccessTools.PropertyGetter(typeof(CardReward), "OptionCount").Invoke(reward, null)!
    };

    private static bool NeedsRecipe(CardReward reward) =>
        reward.Options.Flags != CardCreationFlags.IsCardReward || reward.Options.CardPoolFilter != null ||
        reward.Options.CardPools.Count == 0 || reward.Options.RngOverride != null ||
        !Equals(reward.Options, reward.RerollOptions) ||
        AccessTools.Field(typeof(CardReward), "AfterGenerated").GetValue(reward) != null;

    private static CardRecipe? CaptureRecipe(CardReward reward)
    {
        if (!NeedsRecipe(reward)) return null;
        if (reward.Options.RngOverride != null || reward.RerollOptions.RngOverride != null)
            throw new InvalidDataException("奖励重抽使用了无法恢复的随机流。");
        var afterRoll = (Delegate?)AccessTools.Field(typeof(CardReward), "AfterGenerated").GetValue(reward);
        bool upgrade = afterRoll != null;
        if (upgrade && afterRoll!.GetInvocationList().Any(callback =>
                callback.Method.DeclaringType?.DeclaringType != typeof(TheFutureOfPotions) &&
                callback.Method.DeclaringType != typeof(TheFutureOfPotions) &&
                callback.Method.DeclaringType != typeof(RewardUpgrade) ||
                !callback.Method.Name.Contains("UpgradeCardsInReward", StringComparison.Ordinal)))
            throw new InvalidDataException("奖励重抽含有未知的生成回调。");
        bool distinctReroll = !Equals(reward.Options, reward.RerollOptions);
        var recipe = new CardRecipe(reward.Options.Flags, CaptureFilter(reward.Options),
            (bool)AccessTools.Field(typeof(CardReward), "_cardsWereManuallySet").GetValue(reward)!,
            distinctReroll ? Pack(CardMetadata(reward, reward.RerollOptions)) : null,
            distinctReroll ? reward.RerollOptions.Flags : default,
            distinctReroll ? CaptureFilter(reward.RerollOptions) : null, upgrade);
        if (!ValidRecipe(recipe)) throw new InvalidDataException("奖励过滤规则超出恢复范围。");
        return recipe;
    }

    private static string[]? CaptureFilter(CardCreationOptions options)
    {
        if (options.CardPoolFilter is not { } filter) return null;
        return ModelDb.AllCards.Where(filter).Select(card => card.Id.Entry)
            .Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToArray();
    }

    private static bool ValidRecipe(CardRecipe recipe) =>
        ValidFilter(recipe.Filter) && ValidFilter(recipe.RerollFilter) &&
        (recipe.Reroll != null || recipe.RerollFilter == null);

    private static bool ValidFilter(string[]? filter) =>
        filter == null || filter.Length <= 4096 && filter.All(entry => !string.IsNullOrEmpty(entry)) &&
        filter.Distinct(StringComparer.Ordinal).Count() == filter.Length;

    private static CardCreationOptions DeckOptions(SerializableReward metadata, CardCreationFlags flags, string[]? accepted)
    {
        var allowed = accepted?.ToHashSet(StringComparer.Ordinal);
        return new CardCreationOptions(metadata.CardPoolIds.Select(ModelDb.GetById<CardPoolModel>),
            metadata.Source, metadata.RarityOdds, allowed == null ? null : card => allowed.Contains(card.Id.Entry)).WithFlags(flags);
    }

    private static CardReward RestoreCardRecipe(Player player, RewardSlot slot, string data, CardRecipe recipe)
    {
        SerializableReward metadata = Unpack<SerializableReward>(data);
        if (metadata.RewardType != RewardType.Card || metadata.OptionCount is <= 0 or > 32 || slot.Cards == null)
            throw new InvalidDataException("奖励牌生成规则与原奖励不一致。");
        CardCreationOptions options = DeckOptions(metadata, recipe.Flags, recipe.Filter);
        CardCreationOptions reroll = recipe.Reroll == null ? options
            : DeckOptions(Unpack<SerializableReward>(recipe.Reroll), recipe.RerollFlags, recipe.RerollFilter);
        // The fixed-card constructor intentionally has different relic subscriptions.
        var reward = recipe.Manual ? new CardReward(Array.Empty<CardModel>(), metadata.Source, player, reroll)
            : new CardReward(options, metadata.OptionCount, player);
        AccessTools.Field(typeof(CardReward), "<OptionCount>k__BackingField").SetValue(reward, metadata.OptionCount);
        AccessTools.Field(typeof(CardReward), "<RerollOptions>k__BackingField").SetValue(reward, reroll);
        if (recipe.UpgradeAfterRoll) reward.AfterGenerated += new RewardUpgrade(reward).UpgradeCardsInReward;
        return reward;
    }

    private sealed class RewardUpgrade(CardReward reward)
    {
        internal void UpgradeCardsInReward()
        {
            foreach (CardModel card in reward.Cards) CardCmd.Upgrade(card);
        }
    }
}
