using System.Runtime.CompilerServices;
using MegaCrit.Sts2.Core.CardSelection;
using MegaCrit.Sts2.Core.Context;
using MegaCrit.Sts2.Core.Entities.Players;
using MegaCrit.Sts2.Core.GameActions;
using MegaCrit.Sts2.Core.Models;
using MegaCrit.Sts2.Core.Rewards;
using MegaCrit.Sts2.Core.Runs;

namespace Sts2RelayOptimizer;

internal sealed partial class RelayPendingCardReward
{
    internal sealed record DeckRewardChoice(bool Upgrade, bool Cancelable, int[] Candidates);
    internal sealed record DeckWait(uint ChoiceId, IReadOnlyList<CardModel> Candidates, bool Cancelable)
    {
        internal bool Waiting;
    }

    private static readonly ConditionalWeakTable<Reward, DeckWait> DeckWaits = new();

    private static bool IsDeckReward(Reward reward, bool upgrade) =>
        upgrade ? reward is CardUpgradeReward : reward is CardRemovalReward;

    private static Snapshot? CaptureDeckChoice(RunState run, Selection selection, RewardsSet set, int index)
    {
        Reward reward = selection.Reward;
        if (!DeckWaits.TryGetValue(reward, out DeckWait? wait) || !wait.Waiting ||
            wait.ChoiceId == uint.MaxValue || NextChoiceId(run, reward.Player) != wait.ChoiceId + 1)
        {
            return null;
        }
        return new Snapshot(reward.Player.NetId, set.Id, index, set.Rewards.Count, wait.ChoiceId, [])
        {
            DeckChoice = new(reward is CardUpgradeReward, wait.Cancelable,
                RelayPendingDeckChoice.CandidateSlots(reward.Player.Deck.Cards, wait.Candidates))
        };
    }

    internal static bool AttachDeckChoice(Player player, bool upgrade, CardSelectorPrefs prefs, IEnumerable<CardModel> candidates,
        ref Task<IEnumerable<CardModel>> result, out DeckWait? wait)
    {
        wait = null;
        if (!prefs.RequireManualConfirmation || prefs.MinSelect != 1 || prefs.MaxSelect != 1 ||
            player.RunState is not RunState run || !Selections.TryGetValue(run, out var selections))
        {
            return true;
        }
        Reward? reward = selections.LastOrDefault(selection => ReferenceEquals(selection.Reward.Player, player) &&
            IsDeckReward(selection.Reward, upgrade))?.Reward;
        if (reward == null) return true;

        if (_starting is { _reserved: false, State.DeckChoice: { } saved } resume && ReferenceEquals(resume._reward, reward))
        {
            wait = new DeckWait(resume.State.ChoiceId, saved.Candidates.Select(slot => player.Deck.Cards[slot]).ToArray(),
                saved.Cancelable);
            DeckWaits.Remove(reward);
            DeckWaits.Add(reward, wait);
            resume._reserved = true;
            result = RestoreDeckChoiceAsync(run, player, upgrade, prefs, wait);
            return false;
        }

        wait = new DeckWait(NextChoiceId(run, player), candidates.ToArray(), prefs.Cancelable);
        DeckWaits.Remove(reward);
        DeckWaits.Add(reward, wait);
        return true;
    }

    internal static void ObserveDeckWait(ref Task<IEnumerable<CardModel>> result, DeckWait? wait)
    {
        if (wait == null) return;
        wait.Waiting = !result.IsCompleted;
        result = FinishDeckWaitAsync(result, wait);
    }

    private static async Task<IEnumerable<CardModel>> FinishDeckWaitAsync(Task<IEnumerable<CardModel>> result, DeckWait wait)
    {
        try { return await result; }
        finally { wait.Waiting = false; }
    }

    private static async Task<IEnumerable<CardModel>> RestoreDeckChoiceAsync(RunState run, Player player, bool upgrade,
        CardSelectorPrefs prefs, DeckWait wait)
    {
        RunManager manager = RunManager.Instance;
        var synchronizer = manager.PlayerChoiceSynchronizer;
        bool local = LocalContext.IsMe(player);
        IEnumerable<CardModel> cards = local
            ? await RelayPendingDeckChoice.OpenDeckChoice(player, upgrade, wait.Candidates, new CardSelectorPrefs(prefs.Prompt, 1)
            {
                RequireManualConfirmation = true,
                Cancelable = wait.Cancelable
            })
            : (await synchronizer.WaitForRemoteChoice(player, wait.ChoiceId)).AsDeckCards();
        if (!ReferenceEquals(manager.DebugOnlyGetState(), run) || manager.IsCleaningUp ||
            !ReferenceEquals(manager.PlayerChoiceSynchronizer, synchronizer) || !manager.NetService.IsConnected)
        {
            throw new OperationCanceledException();
        }
        if (local)
        {
            synchronizer.SyncLocalChoice(player, wait.ChoiceId, PlayerChoiceResult.FromMutableDeckCards(cards));
        }
        return cards;
    }
}
