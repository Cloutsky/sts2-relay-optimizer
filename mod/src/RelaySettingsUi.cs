using Godot;
using HarmonyLib;
using MegaCrit.Sts2.Core.Helpers;
using MegaCrit.Sts2.Core.Nodes;
using MegaCrit.Sts2.Core.Nodes.Screens.MainMenu;
using MegaCrit.Sts2.Core.Nodes.Screens.ScreenContext;

namespace Sts2RelayOptimizer;

internal static class RelaySettingsUi
{
    private const string ButtonName = "Sts2RelayOptimizerSettingsButton";

    [HarmonyPatch(typeof(NMainMenu), "_Ready")]
    private static class MainMenuReadyPatch
    {
        private static void Postfix(NMainMenu __instance)
        {
            if (__instance.GetNodeOrNull<Button>(ButtonName) != null)
            {
                UpdateButtonVisibility(__instance);
                ScheduleButtonVisibilityUpdate(__instance);
                return;
            }

            Button button = new()
            {
                Name = ButtonName,
                Text = RelayText.Get("settings.button"),
                FocusMode = Control.FocusModeEnum.All,
                TooltipText = RelayText.Get("settings.button.tooltip"),
                ZIndex = 20,
                AnchorLeft = 1,
                AnchorRight = 1,
                AnchorTop = 1,
                AnchorBottom = 1,
                OffsetLeft = -296,
                OffsetRight = -13,
                OffsetTop = -132,
                OffsetBottom = -82
            };
            StyleBoxFlat normal = new()
            {
                BgColor = new Color(0.13f, 0.11f, 0.09f, 0.92f),
                BorderColor = new Color(0.58f, 0.43f, 0.22f, 0.9f),
                BorderWidthLeft = 1,
                BorderWidthTop = 1,
                BorderWidthRight = 1,
                BorderWidthBottom = 1,
                CornerRadiusTopLeft = 4,
                CornerRadiusTopRight = 4,
                CornerRadiusBottomLeft = 4,
                CornerRadiusBottomRight = 4,
                ContentMarginLeft = 12,
                ContentMarginRight = 12
            };
            StyleBoxFlat hover = (StyleBoxFlat)normal.Duplicate();
            hover.BgColor = new Color(0.22f, 0.17f, 0.10f, 0.96f);
            hover.BorderColor = new Color(0.95f, 0.72f, 0.30f);
            button.AddThemeStyleboxOverride("normal", normal);
            button.AddThemeStyleboxOverride("hover", hover);
            button.AddThemeStyleboxOverride("pressed", hover);
            button.AddThemeColorOverride("font_color", new Color(0.96f, 0.91f, 0.78f));
            button.AddThemeFontSizeOverride("font_size", 16);
            Font font = __instance.GetThemeFont("font", "Label");
            if (font != null)
            {
                button.AddThemeFontOverride("font", font);
            }
            RelayText.ApplyFont(button);
            button.Connect(BaseButton.SignalName.Pressed, Callable.From(() => Open(__instance)));
            __instance.AddChild(button);
            UpdateButtonVisibility(__instance);
            ScheduleButtonVisibilityUpdate(__instance);
        }
    }

    [HarmonyPatch(typeof(NMainMenu), "OnSubmenuStackChanged")]
    private static class SubmenuStackChangedPatch
    {
        private static void Postfix(NMainMenu __instance)
        {
            UpdateButtonVisibility(__instance);
            ScheduleButtonVisibilityUpdate(__instance);
        }
    }

    [HarmonyPatch(typeof(ActiveScreenContext), nameof(ActiveScreenContext.Update))]
    private static class ActiveScreenChangedPatch
    {
        private static void Postfix()
        {
            UpdateButtonVisibility();
            ScheduleButtonVisibilityUpdate();
        }
    }

    private static void UpdateButtonVisibility(NMainMenu? mainMenu = null)
    {
        NGame? game = NGame.Instance;
        if (game == null || !GodotObject.IsInstanceValid(game))
        {
            return;
        }

        mainMenu ??= game.MainMenu;
        if (mainMenu == null || !GodotObject.IsInstanceValid(mainMenu))
        {
            return;
        }

        Button? button = mainMenu.GetNodeOrNull<Button>(ButtonName);
        if (button == null || !GodotObject.IsInstanceValid(button))
        {
            return;
        }

        button.Text = RelayText.Get("settings.button");
        button.TooltipText = RelayText.Get("settings.button.tooltip");
        RelayText.ApplyFont(button);
        button.Visible = ActiveScreenContext.Instance.GetCurrentScreen() is
            NMainMenu or NMultiplayerSubmenu;
    }

    private static void ScheduleButtonVisibilityUpdate(NMainMenu? mainMenu = null)
    {
        try
        {
            Callable.From(() =>
            {
                if (mainMenu == null || GodotObject.IsInstanceValid(mainMenu))
                {
                    UpdateButtonVisibility(mainMenu);
                }
            }).CallDeferred();
        }
        catch
        {
        }
    }

    private static void Open(Node screen)
    {
        NGame? game = NGame.Instance;
        if (game == null || !GodotObject.IsInstanceValid(game))
        {
            return;
        }

        Node? existing = game.FindChild("Sts2RelayOptimizerSettingsLayer", recursive: true, owned: false);
        if (existing != null)
        {
            return;
        }

        Font? screenFont = screen is Control control
            ? control.GetThemeFont("font", "Label")
            : null;
        CanvasLayer layer = new()
        {
            Name = "Sts2RelayOptimizerSettingsLayer",
            Layer = 1000
        };

        ColorRect shade = new()
        {
            Color = new Color(0f, 0f, 0f, 0.78f),
            MouseFilter = Control.MouseFilterEnum.Stop
        };
        shade.SetAnchorsPreset(Control.LayoutPreset.FullRect);
        layer.AddChild(shade);

        CenterContainer center = new();
        center.SetAnchorsPreset(Control.LayoutPreset.FullRect);
        layer.AddChild(center);

        PanelContainer panel = new()
        {
            CustomMinimumSize = new Vector2(760, 0)
        };
        if (screenFont != null)
        {
            panel.AddThemeFontOverride("font", screenFont);
        }
        RelayText.ApplyFont(panel);
        center.AddChild(panel);

        MarginContainer margin = new();
        margin.AddThemeConstantOverride("margin_left", 28);
        margin.AddThemeConstantOverride("margin_right", 28);
        margin.AddThemeConstantOverride("margin_top", 24);
        margin.AddThemeConstantOverride("margin_bottom", 24);
        panel.AddChild(margin);

        VBoxContainer body = new();
        body.AddThemeConstantOverride("separation", 12);
        margin.AddChild(body);

        Label title = new()
        {
            Text = RelayText.Get("settings.title"),
            HorizontalAlignment = HorizontalAlignment.Center
        };
        title.AddThemeFontSizeOverride("font_size", 26);
        body.AddChild(title);

        Label description = new()
        {
            Text = RelayText.Get("settings.description"),
            AutowrapMode = TextServer.AutowrapMode.WordSmart
        };
        body.AddChild(description);

        CheckButton customServerEnabled = new()
        {
            Text = RelayText.Get("settings.enable_relay"),
            ButtonPressed = RelayConfig.Enabled
        };
        body.AddChild(customServerEnabled);

        CheckButton reconnectEnabled = new()
        {
            Text = RelayText.Get("settings.enable_rejoin"),
            ButtonPressed = RelayConfig.ReconnectEnabled,
            TooltipText = RelayText.Get("settings.rejoin.tooltip")
        };
        body.AddChild(reconnectEnabled);

        body.AddChild(LabelText(RelayText.Get("settings.host_label")));
        LineEdit host = new()
        {
            Text = RelayConfig.ServerHost,
            PlaceholderText = RelayText.Get("settings.host.placeholder"),
            CustomMinimumSize = new Vector2(0, 38)
        };
        body.AddChild(host);

        body.AddChild(LabelText(RelayText.Get("settings.port_label")));
        SpinBox port = new()
        {
            MinValue = 1,
            MaxValue = 65535,
            Step = 1,
            Value = RelayConfig.ServerPort,
            CustomMinimumSize = new Vector2(0, 38)
        };
        body.AddChild(port);

        body.AddChild(LabelText(RelayText.Get("settings.nickname_label")));
        LineEdit nickname = new()
        {
            Text = string.IsNullOrWhiteSpace(RelayConfig.ConfiguredNickname)
                ? RelayConfig.ResolveDefaultNickname()
                : RelayConfig.ConfiguredNickname,
            PlaceholderText = RelayText.Get("settings.nickname.placeholder"),
            MaxLength = 32,
            CustomMinimumSize = new Vector2(0, 38)
        };
        body.AddChild(nickname);

        Label error = new()
        {
            Text = string.Empty,
            Modulate = new Color(1f, 0.45f, 0.45f),
            AutowrapMode = TextServer.AutowrapMode.WordSmart
        };
        body.AddChild(error);

        Label testStatus = new()
        {
            Text = string.Empty,
            AutowrapMode = TextServer.AutowrapMode.WordSmart
        };
        body.AddChild(testStatus);

        HBoxContainer actions = new()
        {
            Alignment = BoxContainer.AlignmentMode.End
        };
        actions.AddThemeConstantOverride("separation", 12);
        body.AddChild(actions);

        Button close = new()
        {
            Text = RelayText.Get("settings.close"),
            CustomMinimumSize = new Vector2(120, 42)
        };
        close.Connect(BaseButton.SignalName.Pressed, Callable.From(() => layer.QueueFree()));
        actions.AddChild(close);

        Button test = new()
        {
            Text = RelayText.Get("settings.test"),
            CustomMinimumSize = new Vector2(140, 42)
        };
        test.Connect(BaseButton.SignalName.Pressed, Callable.From(() =>
        {
            _ = TaskHelper.RunSafely(TestConnectionAsync(test, testStatus, host, port, error));
        }));
        actions.AddChild(test);

        Button save = new()
        {
            Text = RelayText.Get("settings.save"),
            CustomMinimumSize = new Vector2(120, 42)
        };
        save.Connect(BaseButton.SignalName.Pressed, Callable.From(() =>
        {
            string hostText = host.Text.Trim();
            string nicknameText = RelayConfig.SanitizeNickname(nickname.Text);
            string normalizedHost = hostText;
            int normalizedPort = (int)port.Value;
            if ((customServerEnabled.ButtonPressed || !string.IsNullOrWhiteSpace(hostText)) &&
                !RelayConfig.TryNormalizeEndpoint(
                    hostText,
                    normalizedPort,
                    out normalizedHost,
                    out normalizedPort,
                    out string endpointError))
            {
                error.Text = endpointError;
                return;
            }
            if (string.IsNullOrWhiteSpace(nicknameText))
            {
                error.Text = RelayText.Get("settings.nickname_required");
                return;
            }

            RelayConfig.Save(
                customServerEnabled.ButtonPressed,
                reconnectEnabled.ButtonPressed,
                normalizedHost,
                normalizedPort,
                nicknameText);
            layer.QueueFree();
        }));
        actions.AddChild(save);

        void UpdateServerControls()
        {
            bool serverEnabled = customServerEnabled.ButtonPressed;
            host.Editable = serverEnabled;
            port.Editable = serverEnabled;
            test.Disabled = !serverEnabled;
        }
        customServerEnabled.Toggled += _ => UpdateServerControls();
        UpdateServerControls();

        RelayText.ApplyFonts(layer);
        game.AddChild(layer);
    }

    private static async Task TestConnectionAsync(
        Button testButton,
        Label status,
        LineEdit hostInput,
        SpinBox portInput,
        Label error)
    {
        if (!RelayConfig.TryNormalizeEndpoint(
                hostInput.Text,
                (int)portInput.Value,
                out string host,
                out int port,
                out string endpointError))
        {
            error.Text = endpointError;
            return;
        }

        error.Text = string.Empty;
        status.Text = RelayText.Get("settings.testing");
        status.Modulate = new Color(0.85f, 0.85f, 0.85f);
        testButton.Disabled = true;
        try
        {
            RelayConnectionTestResult result = await RelayApi.TestServerAsync(
                host,
                port,
                CancellationToken.None);
            status.Text = result.Message;
            status.Modulate = result.ControlReachable && result.DataReachable
                ? new Color(0.55f, 1f, 0.55f)
                : new Color(1f, 0.55f, 0.45f);
        }
        catch (Exception exception)
        {
            status.Text = RelayApi.DescribeConnectionError(exception, host, port);
            status.Modulate = new Color(1f, 0.55f, 0.45f);
        }
        finally
        {
            if (GodotObject.IsInstanceValid(testButton))
            {
                testButton.Disabled = false;
            }
        }
    }

    private static Label LabelText(string text) => new()
    {
        Text = text,
        Modulate = new Color(0.88f, 0.88f, 0.88f)
    };
}

