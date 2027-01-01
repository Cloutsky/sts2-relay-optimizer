using Godot;
using HarmonyLib;
using MegaCrit.Sts2.addons.mega_text;
using MegaCrit.Sts2.Core.Nodes.CommonUi;
using MegaCrit.Sts2.Core.Nodes.GodotExtensions;
using MegaCrit.Sts2.Core.Nodes.Multiplayer;
using MegaCrit.Sts2.Core.Runs;

namespace Sts2RelayOptimizer;

internal static class RelayDecisionHistoryUi
{
    private const string ButtonName = "RelayDecisionHistory";

    [HarmonyPatch(typeof(NMultiplayerPlayerStateContainer), nameof(NMultiplayerPlayerStateContainer.Initialize))]
    private static class PlayerListPatch
    {
        private static void Postfix(NMultiplayerPlayerStateContainer __instance, RunState runState)
        {
            if (runState.Players.Count > 1 && RelayConfig.ShowDecisionHistory)
                Callable.From(() => Attach(__instance, runState)).CallDeferred();
        }
    }

    private static void Attach(NMultiplayerPlayerStateContainer list, RunState run)
    {
        if (!GodotObject.IsInstanceValid(list) || !list.IsInsideTree() || list.IsQueuedForDeletion() ||
            !ReferenceEquals(run, RunManager.Instance.DebugOnlyGetState())) return;

        // Native focus navigation casts each direct child of the list to a player row.
        var last = list.GetChildren().OfType<NMultiplayerPlayerState>().LastOrDefault();
        if (last == null || last.HasNode(ButtonName)) return;
        Control? button = null;
        NGenericPopup? popup = null;
        try
        {
            button = CreateButton(Open);
            button.Name = ButtonName;
            last.AddChild(button);
            button.SetAnchorsPreset(Control.LayoutPreset.BottomLeft);
            button.Scale = Vector2.One * 0.85f;
            // The visible HP fill spans the right-hand part of the row hitbox.
            float center = (last.Hitbox.Size.X + last.GetNode<Control>("%HealthBar").Position.X) / 2;
            button.Position = new Vector2(center - button.Size.X * button.Scale.X / 2, last.Size.Y + 14);
            button.TreeExiting += () =>
            {
                if (GodotObject.IsInstanceValid(popup))
                    NModalContainer.Instance?.ClearIfOpen(popup!);
            };
        }
        catch (Exception error)
        {
            if (GodotObject.IsInstanceValid(button)) button!.QueueFree();
            RelayLog.Warn($"挂载决策历史按钮失败：{error.Message}");
        }

        void Open()
        {
            if (!ReferenceEquals(run, RunManager.Instance.DebugOnlyGetState()) ||
                !GodotObject.IsInstanceValid(button) || !button!.IsVisibleInTree() ||
                GodotObject.IsInstanceValid(popup)) return;
            try
            {
                popup = RelayLobbyTools.OpenComparison(rows => Populate(rows, run), () => popup = null,
                    "decisions.title", fitContent: true);
            }
            catch (Exception error)
            {
                RelayLog.Warn($"打开决策历史失败：{error.Message}");
            }
        }
    }

    private static Control CreateButton(Action open)
    {
        Node? scene = null;
        NButton? button = null;
        try
        {
            // Use just the visuals. NInvitePlayersButton itself binds the map shortcut
            // and hides its parent when the platform cannot invite friends.
            scene = ResourceLoader.Load<PackedScene>("res://scenes/screens/character_select_screen.tscn").Instantiate();
            var source = (NInvitePlayersButton)scene.FindChild("InviteButton", recursive: true, owned: false);
            var background = source.GetNode<TextureRect>("Background");
            var label = source.GetNode<MegaRichTextLabel>("Label");
            var material = (ShaderMaterial)background.Material.Duplicate();
            background.Material = material;
            button = new NButton
            {
                Size = source.CustomMinimumSize,
                CustomMinimumSize = source.CustomMinimumSize,
                FocusMode = Control.FocusModeEnum.All,
                MouseFilter = Control.MouseFilterEnum.Stop
            };
            source.RemoveChild(background);
            button.AddChild(background);
            source.RemoveChild(label);
            button.AddChild(label);
            button.Ready += () => label.SetTextAutoSize(RelayText.Get("decisions.button"));
            void Highlight(float value)
            {
                material.SetShaderParameter("s", value);
                material.SetShaderParameter("v", value);
            }
            button.MouseEntered += () => Highlight(1.1f);
            button.MouseExited += () => Highlight(1f);
            button.FocusEntered += () => Highlight(1.1f);
            button.FocusExited += () => Highlight(1f);
            button.Connect(NClickableControl.SignalName.Released, Callable.From<NButton>(_ => open()));
            return button;
        }
        catch (Exception error)
        {
            button?.Free();
            RelayLog.Warn($"邀请按钮外观不可用，改用文字按钮：{error.Message}");
            var fallback = RelaySettingsUi.MakeButton("decisions.button");
            RelayText.ApplyFont(fallback);
            fallback.Pressed += open;
            return fallback;
        }
        finally
        {
            scene?.Free();
        }
    }

    private static void Populate(VBoxContainer rows, RunState run)
    {
        rows.Name = "RelayDecisionRows";
        var names = new Dictionary<ulong, string>();
        var platform = RunManager.Instance.NetService.Platform;
        int lastFloor = 0;
        foreach (var entry in RelayDecisionHistory.Read(run))
        {
            if (entry.Floor != lastFloor)
            {
                if (lastFloor != 0) rows.AddChild(new HSeparator());
                lastFloor = entry.Floor;
                rows.AddChild(MakeLabel(RelayText.Get("decisions.floor", lastFloor), "e4bf78", 25));
            }
            if (!names.TryGetValue(entry.PlayerId, out string? name))
            {
                name = RelayNameDirectory.GetRunPlayerName(platform, entry.PlayerId);
                names.Add(entry.PlayerId, name);
            }

            HBoxContainer row = new();
            row.AddThemeConstantOverride("separation", 18);
            Label player = MakeLabel(name, "93d9ce", 21);
            player.SizeFlagsStretchRatio = 1;
            row.AddChild(player);
            Label text = MakeLabel(entry.Text, "f2e2c3", 21);
            text.SizeFlagsStretchRatio = 4;
            row.AddChild(text);
            rows.AddChild(row);
        }
        if (lastFloor == 0) rows.AddChild(MakeLabel(RelayText.Get("decisions.empty"), "c7c7bf", 22));
    }

    private static Label MakeLabel(string text, string color, int size)
    {
        var label = new Label
        {
            Text = text,
            Modulate = new Color(color),
            SizeFlagsHorizontal = Control.SizeFlags.ExpandFill,
            AutowrapMode = TextServer.AutowrapMode.WordSmart
        };
        label.AddThemeFontSizeOverride("font_size", size);
        RelayText.ApplyFont(label);
        return label;
    }
}
