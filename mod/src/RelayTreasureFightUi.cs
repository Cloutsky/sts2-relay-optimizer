using System.Globalization;
using Godot;
using MegaCrit.Sts2.Core.Nodes;
using Environment = System.Environment;
using Move = MegaCrit.Sts2.Core.Entities.TreasureRelicPicking.RelicPickingFightMove;

namespace Sts2RelayOptimizer;

internal sealed partial class RelayTreasureFight
{
    private static readonly string[] MoveKeys = ["fight.rock", "fight.paper", "fight.scissors", "fight.random"];
    private Control? panel;

    private void ClosePanel()
    {
        if (GodotObject.IsInstanceValid(panel))
        {
            panel!.Hide();
            panel.GetParent()?.RemoveChild(panel);
            panel.QueueFree();
        }
        panel = null;
    }

    private static void AddCountdown(Control backdrop, Action? onExpired = null)
    {
        var countdown = new Label
        {
            Name = "RelayTreasureFightCountdown",
            Text = Seconds.ToString(CultureInfo.InvariantCulture),
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
            MouseFilter = Control.MouseFilterEnum.Ignore
        };
        backdrop.AddChild(countdown);
        countdown.AnchorRight = 1f;
        countdown.AnchorTop = countdown.AnchorBottom = 0.76f;
        countdown.OffsetLeft = countdown.OffsetRight = 0;
        countdown.OffsetTop = -60;
        countdown.OffsetBottom = 60;
        countdown.AddThemeFontSizeOverride("font_size", 96);
        countdown.AddThemeColorOverride("font_color", new Color("ffdf97"));
        countdown.AddThemeColorOverride("font_outline_color", new Color("0d101b"));
        countdown.AddThemeConstantOverride("outline_size", 8);

        long deadline = Environment.TickCount64 + Seconds * 1000;
        var timer = new Godot.Timer { WaitTime = 0.1, IgnoreTimeScale = true };
        countdown.AddChild(timer);
        timer.Timeout += () =>
        {
            long remaining = Math.Max(0, deadline - Environment.TickCount64);
            long seconds = (remaining + 999) / 1000;
            string text = seconds.ToString(CultureInfo.InvariantCulture);
            if (countdown.Text != text) countdown.Text = text;
            if (seconds != 0) return;
            timer.Stop();
            onExpired?.Invoke();
        };
        timer.Start();
    }

    private void OpenPanel(byte number, byte state)
    {
        ClosePanel();
        try
        {
            var room = NRun.Instance!.TreasureRoom!;
            var backdrop = new ColorRect { Name = "RelayTreasureFight", Color = new Color("0d101b88") };
            panel = backdrop;
            room.AddChild(backdrop);
            backdrop.SetAnchorsAndOffsetsPreset(Control.LayoutPreset.FullRect);
            var center = new CenterContainer();
            backdrop.AddChild(center);
            center.SetAnchorsAndOffsetsPreset(Control.LayoutPreset.FullRect);
            var box = new PanelContainer();
            center.AddChild(box);
            box.AddThemeStyleboxOverride("panel",
                RelaySettingsUi.MakeStyle(new Color("16222af7"), new Color("b69864"), 32, 24));
            var column = new VBoxContainer();
            box.AddChild(column);
            column.AddThemeConstantOverride("separation", 16);
            var title = new Label
            {
                Text = RelayText.Get("fight.title"),
                HorizontalAlignment = HorizontalAlignment.Center
            };
            title.AddThemeFontSizeOverride("font_size", 30);
            title.AddThemeColorOverride("font_color", new Color("ffdf97"));
            column.AddChild(title);
            RelayText.ApplyFont(title);

            if (state == 0)
            {
                AddCountdown(backdrop);
                return;
            }

            var row = new HBoxContainer { Alignment = BoxContainer.AlignmentMode.Center };
            row.AddThemeConstantOverride("separation", 12);
            column.AddChild(row);
            bool locked = false;
            bool LockButtons()
            {
                if (locked || panel != backdrop || !Current || turn != number) return false;
                locked = true;
                foreach (Button button in row.GetChildren().OfType<Button>()) button.Disabled = true;
                return true;
            }
            foreach (byte choice in new byte[] { (byte)Move.Rock, (byte)Move.Scissors, (byte)Move.Paper, RandomMove })
            {
                var button = RelaySettingsUi.MakeButton(MoveKeys[choice], choice == RandomMove);
                button.Name = choice == RandomMove ? "Random" : ((Move)choice).ToString();
                button.CustomMinimumSize = new Vector2(144, 64);
                button.Pressed += () =>
                {
                    if (LockButtons()) Choose(number, choice);
                };
                row.AddChild(button);
            }
            RelayText.ApplyFonts(row);
            row.GetChild<Button>(0).GrabFocus();
            AddCountdown(backdrop, () => LockButtons());
        }
        catch (Exception error)
        {
            ClosePanel();
            RelayLog.Warn($"Treasure fight panel: {error.Message}");
            if (state != 0) Choose(number, RandomMove);
        }
    }
}
