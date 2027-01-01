using Godot;
using HarmonyLib;
using MegaCrit.Sts2.addons.mega_text;
using MegaCrit.Sts2.Core.Helpers;
using MegaCrit.Sts2.Core.Nodes;
using MegaCrit.Sts2.Core.Nodes.CommonUi;
using MegaCrit.Sts2.Core.Nodes.GodotExtensions;
using MegaCrit.Sts2.Core.Nodes.Screens.PauseMenu;

namespace Sts2RelayOptimizer;

internal sealed partial class RelayQuickSl
{
    [HarmonyPatch(typeof(NPauseMenu), nameof(NPauseMenu._Ready))]
    private static class PauseButton
    {
        private static void Postfix(NPauseMenu __instance)
        {
            if (RelayHostRuntime.Active is not { } host || !ReferenceEquals(Run.NetService, host.NetService))
                return;
            NPauseMenuButton? button = null;
            try
            {
                var quit = __instance.GetNode<NPauseMenuButton>("%ButtonContainer/SaveAndQuit");
                var parent = quit.GetParent();
                if (parent.HasNode("RelayQuickSl")) return;
                button = (NPauseMenuButton)quit.Duplicate((int)Node.DuplicateFlags.Scripts);
                button.Name = "RelayQuickSl";
                var image = button.GetNode<TextureRect>("ButtonImage");
                image.Material = (Material)image.Material.Duplicate();
                parent.AddChild(button);
                parent.MoveChild(button, quit.GetIndex());
                var label = button.GetNode<MegaLabel>("Label");
                label.SetTextAutoSize(RelayText.Get("sl.title"));
                RelayText.ApplyFont(label);
                button.Visible = true;
                button.Connect(NClickableControl.SignalName.Released, Callable.From<NButton>(sender =>
                {
                    if (!button.IsVisibleInTree() || DisabledReason(host) != null) return;
                    var op = new RelayQuickSl(host.NetService, Sessions.GetOrCreateValue(host.NetService).Start,
                        Guid.NewGuid());
                    current = op;
                    button.Disable();
                    _ = TaskHelper.RunSafely(op.ExecuteAsync(host));
                }));
                void Refresh()
                {
                    if (!button.IsVisibleInTree()) return;
                    string? reason = DisabledReason(host);
                    button.TooltipText = reason == null ? "" : RelayText.Get(reason);
                    if (reason == null && !button.IsEnabled) button.Enable();
                    if (reason != null && button.IsEnabled) button.Disable();
                }
                var timer = new Godot.Timer { WaitTime = 0.25, Autostart = true };
                timer.Timeout += Refresh;
                button.VisibilityChanged += Refresh;
                button.AddChild(timer);
                var previous = parent.GetChildren().OfType<NPauseMenuButton>()
                    .LastOrDefault(b => b.Visible && b.GetIndex() < button.GetIndex());
                if (previous != null)
                {
                    previous.FocusNeighborBottom = button.GetPath();
                    button.FocusNeighborTop = previous.GetPath();
                }
                button.FocusNeighborBottom = quit.GetPath();
                button.FocusNeighborLeft = button.FocusNeighborRight = button.GetPath();
                quit.FocusNeighborTop = button.GetPath();
                Refresh();
            }
            catch (Exception e)
            {
                button?.QueueFree();
                RelayLog.Warn($"Quick SL menu: {e.Message}");
            }
        }
    }

    private void ShowCover()
    {
        cover = new CanvasLayer { Name = "RelayQuickSlCover", Layer = 110 };
        NGame.Instance!.AddChild(cover);
        NHotkeyManager.Instance?.AddBlockingScreen(cover);
        var backdrop = new ColorRect { Color = new Color("100e1b"), MouseFilter = Control.MouseFilterEnum.Stop };
        cover.AddChild(backdrop);
        backdrop.SetAnchorsAndOffsetsPreset(Control.LayoutPreset.FullRect);
        var text = new Label
        {
            Text = RelayText.Get("sl.loading"),
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center
        };
        text.AddThemeFontSizeOverride("font_size", 34);
        RelayText.ApplyFont(text);
        backdrop.AddChild(text);
        text.SetAnchorsAndOffsetsPreset(Control.LayoutPreset.FullRect);
    }
}
