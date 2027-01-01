using System.Text.Json;
using Godot;
using MegaCrit.Sts2.Core.Nodes;
using MegaCrit.Sts2.Core.Entities.TreasureRelicPicking;

namespace RelayRejoinDriver;

public static partial class Driver
{
    private static RelicPickingResult[]? awards;

    static partial void RegisterScenarioCommands(Dictionary<string, Func<JsonElement, Task<object?>>> commands)
    {
        commands["pickRelic"] = args =>
        {
            awards = null;
            var sync = Run.TreasureRoomRelicSynchronizer;
            sync.RelicsAwarded -= ObserveAwards;
            sync.RelicsAwarded += ObserveAwards;
            sync.PickRelicLocally(args.GetProperty("index").GetInt32());
            return Task.FromResult<object?>(null);
        };
        commands["treasureFight"] = args =>
        {
            var panel = NRun.Instance!.TreasureRoom!.GetNodeOrNull<Control>("RelayTreasureFight");
            var countdown = panel?.GetNodeOrNull<Label>("RelayTreasureFightCountdown");
            var buttons = panel?.FindChildren("*", "Button", owned: false).OfType<Button>()
                .Where(b => b.IsVisibleInTree() && !b.Disabled).ToArray() ?? [];
            if (args.TryGetProperty("move", out var move))
            {
                if (buttons.Length != 4) throw new InvalidOperationException("Expected four hand buttons.");
                buttons.Single(b => b.Name.ToString() == move.GetString()).EmitSignal(Button.SignalName.Pressed);
                if (buttons.Any(b => !b.Disabled)) throw new InvalidOperationException("Vote was not locked.");
            }
            var result = awards?.FirstOrDefault(r => r.relicIndex == 0);
            return Task.FromResult<object?>(new
            {
                buttons = buttons.Length, open = panel?.IsVisibleInTree() == true,
                countdown = countdown?.IsVisibleInTree() == true ? countdown.Text : null,
                winner = result?.player?.NetId.ToString(),
                received = result?.player?.Relics.Any(r => r.Id == result.relic.Id),
                rounds = result?.fight?.rounds.Select(round => string.Join(",", round.moves)).ToArray(),
                players = result?.fight?.playersInvolved.Select(p => p.NetId.ToString()).ToArray(),
                finished = awards != null && Run.TreasureRoomRelicSynchronizer.CurrentRelics == null
            });
        };
    }

    private static void ObserveAwards(List<RelicPickingResult> results, bool finished) => awards = results.ToArray();
}
