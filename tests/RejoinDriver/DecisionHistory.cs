using System.Text.Json;
using Godot;
using MegaCrit.Sts2.Core.Localization;
using MegaCrit.Sts2.Core.Map;
using MegaCrit.Sts2.Core.Models;
using MegaCrit.Sts2.Core.Models.Potions;
using MegaCrit.Sts2.Core.Models.Relics;
using MegaCrit.Sts2.Core.Nodes;
using MegaCrit.Sts2.Core.Nodes.CommonUi;
using MegaCrit.Sts2.Core.Nodes.GodotExtensions;
using MegaCrit.Sts2.Core.Rooms;
using MegaCrit.Sts2.Core.Runs.History;

namespace RelayRejoinDriver;

public static partial class Driver
{
    static partial void RegisterScenarioCommands(Dictionary<string, Func<JsonElement, Task<object?>>> commands)
    {
        commands["seedHistory"] = _ =>
        {
            // Both isolated instances receive the same fixture before the native floor autosave.
            var run = Run.DebugOnlyGetState()!;
            var host = run.Players[0];
            var guest = run.Players[1];
            var card = host.Deck.Cards.First();
            var other = host.Deck.Cards.First(c => c.Id != card.Id);
            run.AppendToMapPointHistory(MapPointType.Shop, RoomType.Shop, null);
            var shop = run.CurrentMapPointHistoryEntry!.GetEntry(host.NetId);
            var relic = ModelDb.Relic<Whetstone>().Id;
            shop.BoughtRelics.Add(relic);
            shop.RelicChoices.Add(new ModelChoiceHistoryEntry(relic, true));
            shop.UpgradedCards.AddRange([card.Id, other.Id]);
            shop.GoldSpent = 137;
            run.AppendToMapPointHistory(MapPointType.Unknown, RoomType.Event, null);
            var entry = run.CurrentMapPointHistoryEntry!;
            var choice = entry.GetEntry(guest.NetId);
            choice.EventChoices.Add(new EventOptionHistoryEntry
            {
                Title = new LocString("events", "BRAIN_LEECH.pages.INITIAL.options.SHARE_KNOWLEDGE.title")
            });
            choice.CardChoices.Add(new CardChoiceHistoryEntry(card, true));
            choice.CardChoices.Add(new CardChoiceHistoryEntry(other, false));
            choice.CardsGained.Add(card.ToSerializable());
            choice.PotionChoices.Add(new ModelChoiceHistoryEntry(ModelDb.Potion<StrengthPotion>().Id, true));
            entry.GetEntry(host.NetId).CardsTransformed.Add(new CardTransformationHistoryEntry(card, other));
            return Task.FromResult<object?>(run.TotalFloor);
        };
        commands["history"] = ReadHistory;
    }

    private static async Task<object?> ReadHistory(JsonElement args)
    {
        var list = NRun.Instance!.GlobalUi.MultiplayerPlayerContainer;
        var button = list.FindChild("RelayDecisionHistory", true, false) as Control;
        if (button == null) return new { visible = false };
        var rect = button.GetGlobalRect();
        if (!button.IsVisibleInTree() || button is not NButton || !button.HasNode("Background") ||
            button.GetNode<RichTextLabel>("Label").Text != "View History" ||
            rect.Position.Y < list.GetChild<Control>(list.GetChildCount() - 1).GetGlobalRect().End.Y ||
            !list.GetViewportRect().Encloses(rect))
            throw new Exception($"Incorrect history button appearance or position: {rect} {button.GetType().Name}");
        var viewport = button.GetViewport();
        var position = rect.GetCenter();
        viewport.PushInput(new InputEventMouseMotion { Position = position, GlobalPosition = position }, true);
        foreach (bool down in new[] { true, false })
            viewport.PushInput(new InputEventMouseButton { Position = position, GlobalPosition = position,
                ButtonIndex = MouseButton.Left, Pressed = down }, true);
        await list.ToSignal(list.GetTree(), SceneTree.SignalName.ProcessFrame);
        var modal = NModalContainer.Instance!.OpenModal as Control ??
            throw new Exception($"History click failed at {position}, hovered {viewport.GuiGetHoveredControl()?.GetPath()}");
        var rows = modal.FindChild("RelayDecisionRows", true, false)!;
        var labels = rows.FindChildren("*", "Label", owned: false).OfType<Label>().Select(l => l.Text).ToArray();
        modal.FindChildren("*", "Button", owned: false).OfType<Button>().Single(b => b.IsVisibleInTree())
            .EmitSignal(Button.SignalName.Pressed);
        if (NModalContainer.Instance.OpenModal == modal) throw new Exception("History did not close");
        return new { visible = true, labels, position = position.ToString() };
    }
}
