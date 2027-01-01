using Godot;
using HarmonyLib;
using MegaCrit.Sts2.addons.mega_text;
using MegaCrit.Sts2.Core.ControllerInput;
using MegaCrit.Sts2.Core.Helpers;
using MegaCrit.Sts2.Core.Nodes;
using MegaCrit.Sts2.Core.Nodes.CommonUi;
using MegaCrit.Sts2.Core.Nodes.GodotExtensions;
using MegaCrit.Sts2.Core.Nodes.Multiplayer;
using MegaCrit.Sts2.Core.Nodes.Screens.MainMenu;
using MegaCrit.Sts2.Core.Nodes.Screens.ScreenContext;

namespace Sts2RelayOptimizer;

internal static class RelaySettingsUi
{
    private const string ButtonName = "Sts2RelayOptimizerSettingsButton";
    private static readonly Color Cream = new("f2e2c3");
    private static readonly Color Gold = new("d9b875");
    private static readonly Color Muted = new("c7c7bf");
    private static readonly Color Error = new("ffad97");

    [HarmonyPatch(typeof(NMainMenu), nameof(NMainMenu._Ready))]
    private static class MainMenuReadyPatch
    {
        private static void Postfix(NMainMenu __instance)
        {
            if (__instance.GetNodeOrNull<NMainMenuTextButton>(ButtonName) != null ||
                __instance.GetNodeOrNull<NMainMenuTextButton>(
                    "MainMenuTextButtons/SettingsButton") is not { label: { } sourceLabel } source)
            {
                return;
            }

            NMainMenuTextButton button = (NMainMenuTextButton)source.Duplicate(
                (int)Node.DuplicateFlags.Scripts);
            button.Name = ButtonName;
            button.label = button.GetNode<MegaLabel>(source.GetPathTo(sourceLabel));
            button.label.HorizontalAlignment = HorizontalAlignment.Center;
            button.label.SetAnchorsAndOffsetsPreset(Control.LayoutPreset.FullRect);
            button.FocusMode = Control.FocusModeEnum.All;
            button.SetAnchorsAndOffsetsPreset(Control.LayoutPreset.BottomRight);
            button.OffsetLeft = -372;
            button.OffsetRight = -32;
            button.OffsetTop = -146;
            button.OffsetBottom = -90;
            button.Connect(
                NClickableControl.SignalName.Released,
                Callable.From<NMainMenuTextButton>(Open));
            __instance.AddChild(button);

            // A submenu can emit its update before the outgoing screen stops being active.
            // Check the settled screen while this main menu exists, including after modal transitions.
            Godot.Timer visibilityTimer = new() { WaitTime = 0.1, Autostart = true };
            visibilityTimer.Timeout += () => UpdateButton(__instance);
            __instance.AddChild(visibilityTimer);
            UpdateButton(__instance);
        }
    }

    [HarmonyPatch(typeof(ActiveScreenContext), nameof(ActiveScreenContext.Update))]
    private static class ActiveScreenChangedPatch
    {
        private static void Postfix()
        {
            if (NGame.Instance?.MainMenu is { } menu && GodotObject.IsInstanceValid(menu))
            {
                UpdateButton(menu);
            }
        }
    }

    private static void UpdateButton(NMainMenu menu)
    {
        if (menu.GetNodeOrNull<NMainMenuTextButton>(ButtonName) is not { label: { } label } button)
        {
            return;
        }

        bool visible = ReferenceEquals(NGame.Instance?.MainMenu, menu) &&
            ActiveScreenContext.Instance.GetCurrentScreen() is NMainMenu or NMultiplayerSubmenu;
        if (button.Visible != visible)
        {
            button.Visible = visible;
        }
        string text = RelayText.Get("settings.button");
        string tooltip = RelayText.Get("settings.button.tooltip");
        if (label.Text != text || button.TooltipText != tooltip)
        {
            label.SetTextAutoSize(text);
            RelayText.ApplyFont(label);
            label.PivotOffset = label.Size * 0.5f;
            button.TooltipText = tooltip;
        }
    }

    private static void Open(NMainMenuTextButton entry)
    {
        if (NModalContainer.Instance is not { OpenModal: null } modals ||
            NGenericPopup.Create() is not { } modal)
        {
            return;
        }

        modal.GetNode<NVerticalPopup>("VerticalPopup").Hide();
        modal.SetAnchorsAndOffsetsPreset(Control.LayoutPreset.FullRect);

        CenterContainer center = new();
        center.SetAnchorsAndOffsetsPreset(Control.LayoutPreset.FullRect);
        modal.AddChild(center);

        PanelContainer panel = new();
        StyleBoxFlat frameStyle = MakeStyle(new Color("27353d"), new Color("a68b60"), 32, 24);
        frameStyle.BorderWidthTop = 2;
        frameStyle.ShadowColor = new Color(0, 0, 0, 0.65f);
        frameStyle.ShadowSize = 16;
        panel.AddThemeStyleboxOverride("panel", frameStyle);
        center.AddChild(panel);

        VBoxContainer frame = new();
        frame.AddThemeConstantOverride("separation", 14);
        panel.AddChild(frame);
        Label title = MakeLabel("settings.title", Gold, 36);
        title.HorizontalAlignment = HorizontalAlignment.Center;
        frame.AddChild(title);
        frame.AddChild(MakeDivider());

        ScrollContainer scroll = new()
        {
            HorizontalScrollMode = ScrollContainer.ScrollMode.Disabled,
            FollowFocus = true
        };
        frame.AddChild(scroll);
        VBoxContainer form = new() { SizeFlagsHorizontal = Control.SizeFlags.ExpandFill };
        form.AddThemeConstantOverride("separation", 10);
        scroll.AddChild(form);

        CheckButton relay = MakeToggle("settings.enable_relay", RelayConfig.Enabled);
        form.AddChild(relay);

        HBoxContainer endpoint = new();
        endpoint.AddThemeConstantOverride("separation", 14);
        form.AddChild(endpoint);
        LineEdit host = new()
        {
            Text = RelayConfig.ServerHost,
            PlaceholderText = RelayText.Get("settings.host.placeholder")
        };
        AddField(endpoint, "settings.host_label", host);
        SpinBox port = new()
        {
            MinValue = 1,
            MaxValue = 65535,
            Step = 1,
            Value = RelayConfig.ServerPort,
            CustomMinimumSize = new Vector2(128, 42)
        };
        AddField(endpoint, "settings.port_label", port, expand: false);

        HBoxContainer diagnostics = new() { Alignment = BoxContainer.AlignmentMode.End };
        diagnostics.AddThemeConstantOverride("separation", 14);
        form.AddChild(diagnostics);

        Label status = MakeLabel(null, Muted, 21);
        status.VerticalAlignment = VerticalAlignment.Center;
        status.SizeFlagsHorizontal = Control.SizeFlags.ExpandFill;
        diagnostics.AddChild(status);
        Button test = MakeButton("settings.test");
        diagnostics.AddChild(test);

        form.AddChild(MakeDivider());
        LineEdit nickname = new()
        {
            Text = string.IsNullOrWhiteSpace(RelayConfig.ConfiguredNickname)
                ? RelayConfig.ResolveDefaultNickname()
                : RelayConfig.ConfiguredNickname,
            PlaceholderText = RelayText.Get("settings.nickname.placeholder"),
            MaxLength = 32
        };
        AddField(form, "settings.nickname_label", nickname);
        form.AddChild(MakeDivider());

        CheckButton reconnect = MakeToggle("settings.enable_rejoin", RelayConfig.ReconnectEnabled);
        form.AddChild(reconnect);
        form.AddChild(MakeLabel("settings.rejoin.help", Muted, 21));
        form.AddChild(MakeDivider());
        CheckButton largeRooms = MakeToggle("settings.large_rooms", RelayConfig.LargeRooms);
        largeRooms.Disabled = !RelayLargeRooms.Available;
        form.AddChild(largeRooms);
        form.AddChild(MakeLabel(RelayLargeRooms.External ? "settings.large_rooms.external" :
            "settings.large_rooms.help", Muted, 21));

        CheckButton settlementOrder = MakeToggle("settings.settlement_order", RelayConfig.ShowSettlementOrder);
        form.AddChild(settlementOrder);
        form.AddChild(MakeLabel("settings.settlement_order.help", Muted, 21));
        form.AddChild(MakeDivider());
        CheckButton quickSl = MakeToggle("settings.quick_sl", RelayConfig.QuickSlEnabled);
        form.AddChild(quickSl);
        form.AddChild(MakeLabel("settings.quick_sl.help", Muted, 21));

        frame.AddChild(MakeDivider());
        HBoxContainer footer = new() { Alignment = BoxContainer.AlignmentMode.End };
        footer.AddThemeConstantOverride("separation", 12);
        frame.AddChild(footer);

        Label saveError = MakeLabel(null, Error, 21);
        saveError.VerticalAlignment = VerticalAlignment.Center;
        saveError.SizeFlagsHorizontal = Control.SizeFlags.ExpandFill;
        footer.AddChild(saveError);
        Button close = MakeButton("settings.close");
        footer.AddChild(close);
        Button save = MakeButton("settings.save", primary: true);
        footer.AddChild(save);

        CancellationTokenSource? activeTest = null;

        void CancelTest()
        {
            CancellationTokenSource? pending = activeTest;
            activeTest = null;
            pending?.Cancel();
        }

        void Close()
        {
            CancelTest();
            modals.ClearIfOpen(modal);
            if (GodotObject.IsInstanceValid(entry) && entry.IsVisibleInTree())
            {
                entry.GrabFocus();
            }
        }

        void UpdateFocusOrder()
        {
            Control[] controls = relay.ButtonPressed
                ? activeTest == null
                    ? [relay, host, port.GetLineEdit(), test, nickname, reconnect, settlementOrder, quickSl, close, save]
                    : [relay, host, port.GetLineEdit(), nickname, reconnect, settlementOrder, quickSl, close, save]
                : [relay, nickname, reconnect, settlementOrder, quickSl, close, save];
            if (!largeRooms.Disabled)
            {
                List<Control> focus = controls.ToList();
                focus.Insert(focus.IndexOf(settlementOrder), largeRooms);
                controls = focus.ToArray();
            }
            for (int index = 0; index < controls.Length; index++)
            {
                Control current = controls[index];
                current.FocusNext = current.GetPathTo(controls[(index + 1) % controls.Length]);
                current.FocusPrevious = current.GetPathTo(
                    controls[(index + controls.Length - 1) % controls.Length]);
            }
        }

        void RefreshEndpoint()
        {
            largeRooms.Disabled = !relay.ButtonPressed || !RelayLargeRooms.Available;
            host.Editable = relay.ButtonPressed;
            port.Editable = relay.ButtonPressed;
            host.FocusMode = relay.ButtonPressed ? Control.FocusModeEnum.All : Control.FocusModeEnum.None;
            port.GetLineEdit().FocusMode = host.FocusMode;
            test.Disabled = !relay.ButtonPressed || activeTest != null;
            UpdateFocusOrder();
        }

        void EndpointChanged()
        {
            CancelTest();
            status.Text = string.Empty;
            saveError.Text = string.Empty;
            RefreshEndpoint();
        }

        async Task TestConnectionAsync()
        {
            port.Apply();
            if (!RelayConfig.TryNormalizeEndpoint(
                    host.Text, (int)port.Value, out string server, out int serverPort, out string error))
            {
                status.Text = error;
                status.Modulate = Error;
                return;
            }

            saveError.Text = string.Empty;
            using CancellationTokenSource attempt = new();
            activeTest = attempt;
            status.Text = RelayText.Get("settings.testing");
            status.Modulate = Muted;
            RefreshEndpoint();
            try
            {
                RelayConnectionTestResult result = await RelayApi.TestServerAsync(
                    server, serverPort, attempt.Token);
                if (!ReferenceEquals(activeTest, attempt) ||
                    !GodotObject.IsInstanceValid(modal) ||
                    !ReferenceEquals(modals.OpenModal, modal))
                {
                    return;
                }

                status.Text = result.Message;
                status.Modulate = result.DirectoryReachable ? new Color("b5d593") : Error;
            }
            finally
            {
                if (ReferenceEquals(activeTest, attempt))
                {
                    activeTest = null;
                    if (GodotObject.IsInstanceValid(modal) && ReferenceEquals(modals.OpenModal, modal))
                    {
                        RefreshEndpoint();
                    }
                }
            }
        }

        close.Pressed += Close;
        test.Pressed += () => _ = TaskHelper.RunSafely(TestConnectionAsync());
        save.Pressed += () =>
        {
            port.Apply();
            string server = host.Text.Trim();
            int serverPort = (int)port.Value;
            if ((relay.ButtonPressed || server.Length > 0) &&
                !RelayConfig.TryNormalizeEndpoint(
                    server, serverPort, out server, out serverPort, out string endpointError))
            {
                saveError.Text = endpointError;
                host.GrabFocus();
                return;
            }
            string localName = RelayConfig.SanitizeNickname(nickname.Text);
            if (localName.Length == 0)
            {
                saveError.Text = RelayText.Get("settings.nickname_required");
                nickname.GrabFocus();
                return;
            }

            RelayConfig.Save(relay.ButtonPressed, reconnect.ButtonPressed, settlementOrder.ButtonPressed,
                largeRooms.ButtonPressed, quickSl.ButtonPressed, server, serverPort, localName);
            Close();
        };

        relay.Toggled += _ => EndpointChanged();
        host.TextChanged += _ => EndpointChanged();
        port.GetLineEdit().TextChanged += _ => EndpointChanged();
        port.ValueChanged += _ => EndpointChanged();
        nickname.TextChanged += _ => saveError.Text = string.Empty;
        modals.Add(modal);
        RelayText.ApplyFonts(modal);
        RefreshEndpoint();

        NHotkeyManager? hotkeys = NHotkeyManager.Instance;
        hotkeys?.PushHotkeyReleasedBinding(MegaInput.cancel, modal, Close);
        hotkeys?.PushHotkeyReleasedBinding(MegaInput.pauseAndBack, modal, Close);
        Viewport viewport = modal.GetViewport();
        void FitToWindow()
        {
            Vector2 size = viewport.GetVisibleRect().Size;
            panel.CustomMinimumSize = new Vector2(Mathf.Clamp(size.X - 36, 0, 810), 0);
            scroll.CustomMinimumSize = new Vector2(0, Mathf.Clamp(size.Y - 210, 0, 458));
        }

        viewport.SizeChanged += FitToWindow;
        modal.TreeExiting += () =>
        {
            viewport.SizeChanged -= FitToWindow;
            if (GodotObject.IsInstanceValid(hotkeys))
            {
                hotkeys!.RemoveHotkeyReleasedBinding(MegaInput.cancel, modal, Close);
                hotkeys.RemoveHotkeyReleasedBinding(MegaInput.pauseAndBack, modal, Close);
            }
            CancelTest();
        };
        FitToWindow();
        relay.GrabFocus();
    }

    private static void AddField(BoxContainer parent, string key, Control input, bool expand = true)
    {
        VBoxContainer field = new()
        {
            SizeFlagsHorizontal = expand ? Control.SizeFlags.ExpandFill : Control.SizeFlags.Fill
        };
        field.AddThemeConstantOverride("separation", 4);
        parent.AddChild(field);
        field.AddChild(MakeLabel(key, Muted, 21));
        input.CustomMinimumSize = new Vector2(input.CustomMinimumSize.X, 48);
        LineEdit edit = input is SpinBox spin ? spin.GetLineEdit() : (LineEdit)input;
        edit.AddThemeFontSizeOverride("font_size", 23);
        edit.AddThemeColorOverride("font_color", Cream);
        edit.AddThemeColorOverride("font_uneditable_color", new Color("a29e91"));
        edit.AddThemeStyleboxOverride("normal", MakeStyle(new Color("19252c"), new Color("5c6e73"), 12, 5));
        edit.AddThemeStyleboxOverride("read_only", MakeStyle(new Color("233038"), new Color("435159"), 12, 5));
        edit.AddThemeStyleboxOverride("focus", MakeStyle(Colors.Transparent, Gold, 12, 5));
        field.AddChild(input);
    }

    private static Label MakeLabel(string? key, Color color, int fontSize)
    {
        Label label = new()
        {
            Text = key == null ? string.Empty : RelayText.Get(key),
            Modulate = color,
            AutowrapMode = TextServer.AutowrapMode.WordSmart
        };
        label.AddThemeFontSizeOverride("font_size", fontSize);
        return label;
    }

    private static HSeparator MakeDivider() => new()
    {
        Modulate = new Color(0.82f, 0.76f, 0.61f, 0.35f)
    };

    private static CheckButton MakeToggle(string key, bool enabled)
    {
        CheckButton toggle = new()
        {
            Text = RelayText.Get(key),
            ButtonPressed = enabled
        };
        toggle.AddThemeFontSizeOverride("font_size", 24);
        toggle.AddThemeColorOverride("font_color", Cream);
        toggle.AddThemeColorOverride("font_pressed_color", Gold);
        toggle.AddThemeStyleboxOverride("focus", MakeStyle(Colors.Transparent, Gold, 2, 2));
        return toggle;
    }

    internal static Button MakeButton(string key, bool primary = false)
    {
        Button button = new()
        {
            Text = RelayText.Get(key),
            CustomMinimumSize = new Vector2(primary ? 128 : 100, 46)
        };
        Color rest = new(primary ? "723b36" : "263239");
        Color border = new(primary ? "be7961" : "69787a");
        button.AddThemeFontSizeOverride("font_size", 22);
        button.AddThemeColorOverride("font_color", Cream);
        button.AddThemeStyleboxOverride("normal", MakeStyle(rest, border, 12, 7));
        button.AddThemeStyleboxOverride("hover", MakeStyle(rest.Lightened(0.12f), Gold, 12, 7));
        button.AddThemeStyleboxOverride("pressed", MakeStyle(rest.Darkened(0.18f), Gold, 12, 7));
        button.AddThemeStyleboxOverride("disabled", MakeStyle(rest.Darkened(0.12f), border.Darkened(0.3f), 12, 7));
        button.AddThemeStyleboxOverride("focus", MakeStyle(Colors.Transparent, Gold, 12, 7));
        return button;
    }

    internal static StyleBoxFlat MakeStyle(Color background, Color border, int horizontal, int vertical)
    {
        StyleBoxFlat style = new()
        {
            BgColor = background,
            BorderColor = border,
            ContentMarginLeft = horizontal,
            ContentMarginRight = horizontal,
            ContentMarginTop = vertical,
            ContentMarginBottom = vertical
        };
        style.SetBorderWidthAll(1);
        style.SetCornerRadiusAll(4);
        return style;
    }
}
