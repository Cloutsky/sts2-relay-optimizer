using System.Buffers.Binary;
using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.CompilerServices;
using HarmonyLib;
using MegaCrit.Sts2.Core.Entities.CardRewardAlternatives;
using MegaCrit.Sts2.Core.Entities.Multiplayer;
using MegaCrit.Sts2.Core.Entities.Players;
using MegaCrit.Sts2.Core.GameActions;
using MegaCrit.Sts2.Core.GameActions.Multiplayer;
using MegaCrit.Sts2.Core.Hooks;
using MegaCrit.Sts2.Core.Models;
using MegaCrit.Sts2.Core.Multiplayer;
using MegaCrit.Sts2.Core.Multiplayer.Transport;
using MegaCrit.Sts2.Core.Nodes.Screens.CardSelection;
using MegaCrit.Sts2.Core.Rewards;
using MegaCrit.Sts2.Core.Runs;

namespace Sts2RelayOptimizer;

internal sealed partial class RelayPendingCardReward
{
    internal const string ProgressCapability = "sts2_relay_optimizer_reward_progress-1";
    internal sealed record ChoiceProgress(bool Rerolled, int[] ChosenDeckSlots, string[] Alternatives);
    private sealed class SelectionProgress(List<CardModel> chosen, bool resumed)
    {
        internal List<CardModel> Chosen { get; } = chosen;
        internal bool Resumed { get; } = resumed;
        internal string[] Alternatives = [];
        internal uint ChoiceId = uint.MaxValue;
        internal bool WaitingForLocalInput;
        internal bool HostContinuation;
        internal TaskCompletionSource<bool>? Decision;
        internal bool AlreadySent;
    }

    private static readonly ConditionalWeakTable<CardReward, SelectionProgress> ProgressByReward = new();
    private static readonly ConditionalWeakTable<NetClientGameService, SelectionProgress> AwaitingDecision = new();
    private static readonly AccessTools.FieldRef<CardReward, bool> RerolledField =
        AccessTools.FieldRefAccess<CardReward, bool>("_hasBeenRerolled");
    private static ReadOnlySpan<byte> DecisionMarker => "\u001fSTS2RelayReward\u0001"u8;

    private static bool WasRerolled(CardReward reward) => RerolledField(reward);

    private static ChoiceProgress? CaptureProgress(CardReward reward, SelectionProgress progress)
    {
        List<CardModel> deck = reward.Player.Deck.Cards.ToList();
        int[] taken = progress.Chosen.Select(card => deck.FindIndex(candidate => ReferenceEquals(candidate, card))).ToArray();
        bool rerolled = WasRerolled(reward);
        string[] alternatives = progress.Alternatives;
        if (rerolled)
        {
            int reroll = Array.FindIndex(alternatives, option => option.StartsWith("REROLL:", StringComparison.Ordinal));
            if (reroll >= 0)
            {
                // Existing peers still decode indices against the alternative array from before the reroll.
                if (reroll != alternatives.Length - 1)
                {
                    return null;
                }
                alternatives = alternatives[..reroll];
            }
        }
        var snapshot = new ChoiceProgress(rerolled, taken, alternatives);
        return ValidProgress(snapshot) ? snapshot : null;
    }

    internal static bool ValidProgress(ChoiceProgress progress) =>
        progress.ChosenDeckSlots is { Length: <= 32 } && progress.ChosenDeckSlots.All(slot => slot >= 0) &&
        progress.ChosenDeckSlots.Distinct().Count() == progress.ChosenDeckSlots.Length &&
        progress.Alternatives is { Length: <= 2 } && progress.Alternatives.All(option => !string.IsNullOrEmpty(option));

    internal static bool NeedsProgressSupport(Snapshot snapshot) => Choices(snapshot).Any(choice => choice.Progress != null) ||
        snapshot.Groups?.Any(group => group.Slots.Any(slot => slot?.WasRerolled == true)) == true;

    private static bool IsWaitingForHostDecision() =>
        RunManager.Instance.NetService is NetClientGameService client && AwaitingDecision.TryGetValue(client, out _);

    internal static void EnableHostContinuation(ulong peerId)
    {
        if (RunManager.Instance.DebugOnlyGetState() is not { } run || !Selections.TryGetValue(run, out var selections))
            return;
        Snapshot? choice = Capture() is { } snapshot ? Choices(snapshot).SingleOrDefault(item => item.PlayerId == peerId)
            : RelayRewardRestorer.NeedsSlots(run)
                ? RelayRewardRestorer.CaptureSlots(run)?.Where(group => group.PlayerId == peerId)
                    .Select(group => group.Choice ?? group.Nested?.Choice).SingleOrDefault()
                : RelayEventRewardOffer.Capture()?.Where(offer => offer.PlayerId == peerId)
                    .Select(offer => offer.Choice ?? offer.Nested?.Choice).SingleOrDefault() ??
                  RelayPendingDeckChoice.Capture()?.Relic?.Offer?.Group.Choice;
        if (choice?.Progress != null && selections.Select(selection => selection.Reward).OfType<CardReward>()
            .SingleOrDefault(reward => reward.Player.NetId == peerId) is { } card &&
            ProgressByReward.TryGetValue(card, out var progress) && progress.ChoiceId == choice.ChoiceId)
        {
            progress.HostContinuation = true;
        }
    }

    private static List<CardModel> InitializeChosenCards(CardReward reward)
    {
        ChoiceProgress? saved = ReferenceEquals(_starting?._reward, reward) ? _starting!.State.Progress : null;
        IReadOnlyList<CardModel> deck = reward.Player.Deck.Cards;
        if (saved?.ChosenDeckSlots.Any(index => index >= deck.Count) == true)
        {
            throw new InvalidDataException("已选择的奖励牌与当前牌组不一致。");
        }
        List<CardModel> cards = saved?.ChosenDeckSlots.Select(index => deck[index]).ToList() ?? [];
        ProgressByReward.Remove(reward);
        ProgressByReward.Add(reward, new SelectionProgress(cards, saved != null));
        return cards;
    }

    private static IReadOnlyList<CardRewardAlternative> GenerateAlternatives(CardReward reward)
    {
        var alternatives = CardRewardAlternative.Generate(reward);
        var progress = ProgressByReward.GetValue(reward, _ => throw new InvalidOperationException("选卡进度未初始化。"));
        progress.Alternatives = alternatives.Select(option => $"{option.OptionId}:{(int)option.AfterSelected}").ToArray();
        if (ReferenceEquals(_starting?._reward, reward) && _starting!.State.Progress is { } expected &&
            !progress.Alternatives.SequenceEqual(expected.Alternatives))
        {
            throw new InvalidDataException("恢复后的奖励选卡按钮与房主不一致。");
        }
        return alternatives;
    }

    private static uint ReserveChoice(PlayerChoiceSynchronizer synchronizer, Player player, CardReward reward)
    {
        uint choice = synchronizer.ReserveChoiceId(player);
        if (ProgressByReward.TryGetValue(reward, out var progress))
        {
            progress.ChoiceId = choice;
        }
        return choice;
    }

    private static async Task<int?> ReadLocalChoiceAsync(NCardRewardSelectionScreen screen, CardReward reward)
    {
        if (!ProgressByReward.TryGetValue(reward, out var progress))
        {
            return await screen.OptionSelected();
        }
        progress.WaitingForLocalInput = true;
        int? choice;
        try
        {
            choice = await screen.OptionSelected();
        }
        finally
        {
            progress.WaitingForLocalInput = false;
        }
        if (!progress.Resumed || choice == null || choice >= reward.Cards.Count() ||
            RunManager.Instance.NetService is not NetClientGameService client)
        {
            return choice;
        }

        // Send the existing native choice once. The host's live loop decides whether another pick is allowed.
        var decision = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        progress.Decision = decision;
        AwaitingDecision.Add(client, progress);
        try
        {
            RunManager.Instance.PlayerChoiceSynchronizer.SyncLocalChoice(reward.Player, progress.ChoiceId,
                PlayerChoiceResult.FromIndex(choice));
            progress.AlreadySent = true;
            await decision.Task.WaitAsync(TimeSpan.FromSeconds(15));
            return choice;
        }
        catch (TimeoutException)
        {
            client.Disconnect(NetError.Timeout);
            throw;
        }
        finally
        {
            AwaitingDecision.Remove(client);
        }
    }

    private static void SendLocalChoice(PlayerChoiceSynchronizer synchronizer, Player player, uint id,
        PlayerChoiceResult result, CardReward reward)
    {
        if (ProgressByReward.TryGetValue(reward, out var progress) && progress.AlreadySent && progress.ChoiceId == id)
        {
            progress.AlreadySent = false;
            return;
        }
        synchronizer.SyncLocalChoice(player, id, result);
    }

    private static bool ShouldContinue(IRunState run, Player player, CardReward reward)
    {
        bool local = Hook.ShouldAllowSelectingMoreCardRewards(run, player, reward);
        if (!ProgressByReward.TryGetValue(reward, out var progress))
        {
            return local;
        }
        if (progress.Resumed && progress.Decision?.Task is { IsCompletedSuccessfully: true } decision)
        {
            progress.Decision = null;
            return decision.Result;
        }
        if (progress.HostContinuation && RunManager.Instance.NetService is NetHostGameService { NetHost: { } transport })
        {
            byte[] packet = EncodeDecision(progress.ChoiceId, local);
            transport.SendMessageToClient(player.NetId, packet, packet.Length, NetTransferMode.Reliable);
        }
        return local;
    }

    internal static byte[] EncodeDecision(uint id, bool more)
    {
        byte[] packet = new byte[DecisionMarker.Length + 5];
        DecisionMarker.CopyTo(packet);
        BinaryPrimitives.WriteUInt32LittleEndian(packet.AsSpan(DecisionMarker.Length), id);
        packet[^1] = more ? (byte)1 : (byte)0;
        return packet;
    }

    internal static bool? ReadDecision(byte[] packet, uint id) =>
        packet.AsSpan().StartsWith(DecisionMarker) && packet.Length == DecisionMarker.Length + 5 &&
        packet[^1] <= 1 && BinaryPrimitives.ReadUInt32LittleEndian(packet.AsSpan(DecisionMarker.Length)) == id
            ? packet[^1] == 1 : null;

    [HarmonyPatch(typeof(NetClientGameService), nameof(NetClientGameService.OnPacketReceived))]
    private static class ReceiveDecisionPatch
    {
        private static bool Prefix(NetClientGameService __instance, ulong senderId, byte[] packetBytes)
        {
            if (!packetBytes.AsSpan().StartsWith(DecisionMarker))
            {
                return true;
            }
            if (__instance.IsConnected && senderId == __instance.HostNetId &&
                AwaitingDecision.TryGetValue(__instance, out var progress) &&
                ReadDecision(packetBytes, progress.ChoiceId) is bool more)
            {
                progress.Decision?.TrySetResult(more);
            }
            return false;
        }
    }

    [HarmonyPatch]
    private static class ResumeNativeSelectionPatch
    {
        private static MethodBase TargetMethod() =>
            AccessTools.AsyncMoveNext(AccessTools.Method(typeof(CardReward), "OnSelect"));

        private static IEnumerable<CodeInstruction> Transpiler(IEnumerable<CodeInstruction> instructions, MethodBase __originalMethod)
        {
            FieldInfo reward = AccessTools.Field(__originalMethod.DeclaringType, "<>4__this");
            var replacements = new Dictionary<MethodBase, MethodInfo>
            {
                [AccessTools.Constructor(typeof(List<CardModel>), Type.EmptyTypes)] = Replacement(nameof(InitializeChosenCards)),
                [AccessTools.Method(typeof(PlayerChoiceSynchronizer), nameof(PlayerChoiceSynchronizer.ReserveChoiceId))] = Replacement(nameof(ReserveChoice)),
                [AccessTools.Method(typeof(NCardRewardSelectionScreen), nameof(NCardRewardSelectionScreen.OptionSelected))] = Replacement(nameof(ReadLocalChoiceAsync)),
                [AccessTools.Method(typeof(PlayerChoiceSynchronizer), nameof(PlayerChoiceSynchronizer.SyncLocalChoice))] = Replacement(nameof(SendLocalChoice))
            };
            MethodInfo generate = AccessTools.Method(typeof(CardRewardAlternative), nameof(CardRewardAlternative.Generate));
            MethodInfo continueHook = AccessTools.Method(typeof(Hook), nameof(Hook.ShouldAllowSelectingMoreCardRewards));
            foreach (CodeInstruction instruction in instructions)
            {
                if (instruction.operand is MethodBase original &&
                    replacements.TryGetValue(original, out MethodInfo? replacement))
                {
                    var load = new CodeInstruction(OpCodes.Ldarg_0);
                    load.labels.AddRange(instruction.labels);
                    load.blocks.AddRange(instruction.blocks);
                    instruction.labels.Clear();
                    instruction.blocks.Clear();
                    yield return load;
                    yield return new CodeInstruction(OpCodes.Ldfld, reward);
                    instruction.opcode = OpCodes.Call;
                    instruction.operand = replacement;
                }
                else if (instruction.Calls(generate))
                {
                    instruction.operand = Replacement(nameof(GenerateAlternatives));
                }
                else if (instruction.Calls(continueHook))
                {
                    instruction.operand = Replacement(nameof(ShouldContinue));
                }
                yield return instruction;
            }
        }

        private static MethodInfo Replacement(string name) => AccessTools.Method(typeof(RelayPendingCardReward), name);
    }
}
