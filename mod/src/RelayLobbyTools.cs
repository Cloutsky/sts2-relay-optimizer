using System.Reflection;
using System.Text.Json;
using System.Text.Json.Nodes;
using Godot;
using HarmonyLib;
using MegaCrit.Sts2.Core.Audio.Debug;
using MegaCrit.Sts2.Core.ControllerInput;
using MegaCrit.Sts2.Core.Helpers;
using MegaCrit.Sts2.Core.Localization;
using MegaCrit.Sts2.Core.Modding;
using MegaCrit.Sts2.Core.Multiplayer;
using MegaCrit.Sts2.Core.Multiplayer.Game;
using MegaCrit.Sts2.Core.Multiplayer.Game.Lobby;
using MegaCrit.Sts2.Core.Nodes.CommonUi;
using MegaCrit.Sts2.Core.Nodes.Multiplayer;
using MegaCrit.Sts2.Core.Nodes.Screens.CharacterSelect;
using MegaCrit.Sts2.Core.Nodes.Screens.Settings;

namespace Sts2RelayOptimizer;

internal sealed record RelayLobbyEndpoint(
    string Host, int Port, string RoomId, string TokenName, string Token, RelayControlConnection? Control);

internal sealed class RelayLobbyTools
{
    private const string ControlsName = "RelayLobbyTools";
    private const int Cosmetic = 0;
    private const int Compatibility = 1;
    private const int Gameplay = 2;
    private const ulong MapPingDebounceMs = 200;
    private static Texture2D? _modsIcon;
    private static Texture2D? _reminderIcon;

    private readonly INetGameService _service;
    private readonly RelayLobbyEndpoint _endpoint;
    private readonly JsonArray _manifest;
    private readonly Button _modsButton;
    private readonly Button _remindButton;
    private readonly Label? _reminderLabel;
    private readonly CancellationTokenSource _lifetime = new();
    private bool _requestInFlight;
    private bool _pollAgain;
    private bool _registered;
    private bool _unsupported;
    private ulong _nextReminderAt;
    private NGenericPopup? _modal;
    private VBoxContainer? _rows;
    private string? _lastSnapshot;

    internal static Action<JsonElement, RelayLobbyEndpoint> PrepareJoinPreview(Control screen)
    {
        const string buttonName = "RelayModPreview";
        Button button = screen.GetNodeOrNull<Button>(buttonName) ?? AddPreviewButton(screen, buttonName);
        button.Disabled = true;
        if (button.HasMeta("preview"))
        {
            button.RemoveMeta("preview");
        }
        return (players, endpoint) =>
        {
            if (!GodotObject.IsInstanceValid(button))
            {
                return;
            }
            JsonArray roster = (JsonArray)JsonNode.Parse(players.GetRawText())!;
            roster.Add(new JsonObject
            {
                ["name"] = RelayConfig.EffectiveNickname,
                ["mods"] = BuildLocalManifest()
            });
            button.Disabled = false;
            _ = new RelayModPreview(button, endpoint, roster);
        };
    }

    private static Button AddPreviewButton(Control screen, string buttonName)
    {
        _modsIcon ??= ReadNativeButtonTexture(NSettingsScreen.AssetPaths[0], "ModdingButton", "Image");
        Button button = CreateLobbyButton("lobby.mods", _modsIcon);
        button.Name = buttonName;
        screen.AddChild(button);
        button.SetAnchorsAndOffsetsPreset(Control.LayoutPreset.BottomRight);
        button.OffsetLeft = -250;
        button.OffsetRight = -38;
        button.OffsetTop = -99;
        button.OffsetBottom = -47;
        return button;
    }

    [HarmonyPatch]
    private static class LobbyScreenInitializedPatch
    {
        private static IEnumerable<MethodBase> TargetMethods() =>
            new[]
            {
                AccessTools.Method(
                    typeof(NCharacterSelectScreen),
                    nameof(NCharacterSelectScreen.InitializeMultiplayerAsHost)),
                AccessTools.Method(
                    typeof(NCharacterSelectScreen),
                    nameof(NCharacterSelectScreen.InitializeMultiplayerAsClient)),
                AccessTools.Method(
                    typeof(NMultiplayerLoadGameScreen),
                    nameof(NMultiplayerLoadGameScreen.InitializeAsHost)),
                AccessTools.Method(
                    typeof(NMultiplayerLoadGameScreen),
                    nameof(NMultiplayerLoadGameScreen.InitializeAsClient))
            }.Where(method => method != null)!;

        private static void Postfix(Control __instance, object[] __args)
        {
            if (__args.OfType<INetGameService>().FirstOrDefault() is not { } service)
            {
                return;
            }
            // The lobby objects do not receive their Godot screen in their constructors.
            // These multiplayer initializers create the lobby for the screen that owns it.
            Callable.From(() => Attach(__instance, service)).CallDeferred();
        }
    }

    private static void Attach(Control screen, INetGameService service)
    {
        if (!GodotObject.IsInstanceValid(screen) || screen.HasNode(ControlsName))
        {
            return;
        }
        RelayLobbyEndpoint? endpoint = service switch
        {
            NetClientGameService { NetClient: WebSocketNetClient client } => client.Runtime.LobbyEndpoint,
            NetHostGameService when RelayHostRuntime.Active is { } host &&
                                    ReferenceEquals(host.NetService, service) => host.LobbyEndpoint,
            _ => null
        };
        if (endpoint?.Control != null)
        {
            _ = new RelayLobbyTools(screen, service, endpoint);
        }
    }

    private RelayLobbyTools(Control screen, INetGameService service, RelayLobbyEndpoint endpoint)
    {
        _service = service;
        _endpoint = endpoint;
        _manifest = BuildLocalManifest();

        Control controls = new()
        {
            Name = ControlsName,
            MouseFilter = Control.MouseFilterEnum.Ignore
        };
        screen.AddChild(controls);
        controls.SetAnchorsAndOffsetsPreset(Control.LayoutPreset.FullRect);

        _modsIcon ??= ReadNativeButtonTexture(NSettingsScreen.AssetPaths[0], "ModdingButton", "Image");
        _reminderIcon ??= ReadNativeButtonTexture("res://scenes/rooms/combat_room.tscn", "PingButton", "Visuals/Image");
        _modsButton = CreateLobbyButton("lobby.mods", _modsIcon);
        controls.AddChild(_modsButton);
        _modsButton.SetAnchorsAndOffsetsPreset(Control.LayoutPreset.BottomLeft);
        _modsButton.OffsetLeft = 38;
        _modsButton.OffsetTop = -99;
        _modsButton.OffsetRight = 198;
        _modsButton.OffsetBottom = -47;

        (_remindButton, _reminderLabel) = CreatePingButton(_reminderIcon);
        controls.AddChild(_remindButton);
        _remindButton.SetAnchorsAndOffsetsPreset(Control.LayoutPreset.BottomRight);
        _remindButton.OffsetLeft = -188;
        _remindButton.OffsetTop = -108;
        _remindButton.OffsetRight = -38;
        _remindButton.OffsetBottom = -38;
        SetReminderDisabled(true);
        _remindButton.Hide();
        _modsButton.Pressed += OpenModList;
        _remindButton.Pressed += () => _ = TaskHelper.RunSafely(SendReminderAsync());
        RelayControlConnection control = endpoint.Control!;
        control.EventReceived += OnControlEvent;

        Godot.Timer timer = new() { WaitTime = 2, Autostart = true };
        controls.AddChild(timer);
        timer.Timeout += () =>
        {
            if (controls.IsVisibleInTree() ||
                _modal != null && GodotObject.IsInstanceValid(_modal))
            {
                _ = TaskHelper.RunSafely(PollAsync());
            }
        };
        controls.TreeExiting += () =>
        {
            control.EventReceived -= OnControlEvent;
            _lifetime.Cancel();
            _lifetime.Dispose();
            if (GodotObject.IsInstanceValid(_modal))
            {
                NModalContainer.Instance?.ClearIfOpen(_modal!);
            }
        };
        _ = TaskHelper.RunSafely(PollAsync());
    }

    private void OnControlEvent(JsonElement message)
    {
        if (RelayApi.ReadString(message, "event") != "lobby_reminder")
        {
            return;
        }
        Callable.From(() =>
        {
            if (!_lifetime.IsCancellationRequested && _service.IsConnected &&
                GodotObject.IsInstanceValid(_remindButton) && _remindButton.IsVisibleInTree())
            {
                NDebugAudioManager.Instance?.Play("map_ping.mp3", 1f, PitchVariance.Medium);
            }
        }).CallDeferred();
    }

    private async Task SendReminderAsync()
    {
        ulong now = Time.GetTicksMsec();
        if (now < _nextReminderAt || _lifetime.IsCancellationRequested || !_service.IsConnected)
        {
            return;
        }
        _nextReminderAt = now + MapPingDebounceMs;
        JsonObject request = new()
        {
            ["action"] = "lobby_tools",
            ["roomId"] = _endpoint.RoomId,
            [_endpoint.TokenName] = _endpoint.Token,
            ["remind"] = true
        };
        try
        {
            JsonElement response = await RelayApi.PostControlAsync(_endpoint.Host, _endpoint.Port, request, _lifetime.Token);
            RelayApi.EnsureOk(response);
        }
        catch (Exception error) when (error is IOException or HttpRequestException or OperationCanceledException)
        {
            if (!_lifetime.IsCancellationRequested)
            {
                RelayLog.Info($"准备大厅催促发送失败：{error.GetType().Name}");
            }
        }
    }

    private static (Button Button, Label? Label) CreatePingButton(Texture2D? texture)
    {
        string text = new LocString("gameplay_ui", "PING_BUTTON").GetFormattedText();
        Button button = RelaySettingsUi.MakeButton("lobby.remind");
        if (texture == null)
        {
            button.Text = text;
            button.CustomMinimumSize = new Vector2(150, 70);
            RelayText.ApplyFont(button);
            return (button, null);
        }

        button.Text = string.Empty;
        button.Icon = texture;
        button.ExpandIcon = true;
        button.IconAlignment = HorizontalAlignment.Center;
        button.VerticalIconAlignment = VerticalAlignment.Center;
        button.CustomMinimumSize = new Vector2(150, 70);
        StyleBoxEmpty transparent = new();
        foreach (string state in new[] { "normal", "hover", "pressed", "disabled", "focus" })
        {
            button.AddThemeStyleboxOverride(state, transparent);
        }
        button.AddThemeColorOverride("icon_normal_color", Colors.White);
        button.AddThemeColorOverride("icon_hover_color", Colors.White);
        button.AddThemeColorOverride("icon_focus_color", Colors.White);
        button.AddThemeColorOverride("icon_pressed_color", Colors.DarkGray);
        button.AddThemeColorOverride("icon_hover_pressed_color", Colors.DarkGray);
        button.AddThemeColorOverride("icon_disabled_color", StsColors.gray);

        Label label = new()
        {
            Text = text,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
            MouseFilter = Control.MouseFilterEnum.Ignore
        };
        Font? font = ResourceLoader.Load<Font>("res://themes/kreon_bold_glyph_space_one.tres");
        if (font != null)
        {
            label.AddThemeFontOverride("font", font);
        }
        RelayText.ApplyFont(label);
        label.AddThemeFontSizeOverride("font_size", 24);
        label.AddThemeColorOverride("font_color", new Color(1f, 0.964706f, 0.886275f));
        label.AddThemeColorOverride("font_shadow_color", new Color(0f, 0f, 0f, 0.188235f));
        label.AddThemeColorOverride("font_outline_color", new Color(0.0756f, 0.12084f, 0.18f));
        label.AddThemeConstantOverride("shadow_offset_x", 3);
        label.AddThemeConstantOverride("shadow_offset_y", 2);
        label.AddThemeConstantOverride("outline_size", 12);
        label.AddThemeConstantOverride("shadow_outline_size", 12);
        button.AddChild(label);
        label.SetAnchorsAndOffsetsPreset(Control.LayoutPreset.FullRect);
        return (button, label);
    }

    private void SetReminderDisabled(bool disabled)
    {
        _remindButton.Disabled = disabled;
        if (_reminderLabel != null)
        {
            _reminderLabel.Modulate = disabled ? StsColors.gray : StsColors.cream;
        }
    }

    private static Button CreateLobbyButton(string key, Texture2D? icon)
    {
        Button button = RelaySettingsUi.MakeButton(key);
        button.Icon = icon;
        button.ExpandIcon = true;
        button.AddThemeConstantOverride("icon_max_width", 42);
        button.CustomMinimumSize = new Vector2(160, 50);
        RelayText.ApplyFont(button);
        return button;
    }

    private static Texture2D? ReadNativeButtonTexture(string path, string buttonName, string imagePath)
    {
        if (ResourceLoader.Load<PackedScene>(path)?.Instantiate() is not { } scene)
        {
            return null;
        }
        try
        {
            return scene.FindChild(buttonName, recursive: true, owned: false)
                ?.GetNodeOrNull<TextureRect>(imagePath)?.Texture;
        }
        finally
        {
            scene.Free();
        }
    }

    private static JsonArray BuildLocalManifest() => new(ModManager.Mods
        .Where(mod => mod.state == ModLoadState.Loaded && !string.IsNullOrWhiteSpace(mod.manifest?.id))
        .Take(192)
        .Select(mod =>
        {
            ModManifest manifest = mod.manifest!;
            bool relay = manifest.id == "sts2_relay_optimizer";
            int kind = !relay && manifest.affectsGameplay ? Gameplay
                : !relay && !manifest.hasDll && manifest.hasPck ? Cosmetic : Compatibility;
            return (JsonNode)new JsonObject
            {
                ["id"] = manifest.id,
                ["name"] = manifest.name ?? manifest.id,
                ["version"] = manifest.version ?? string.Empty,
                ["kind"] = kind,
                ["workshopId"] = mod.workshopId?.ToString()
            };
        }).ToArray());

    private async Task PollAsync()
    {
        if (_unsupported || _lifetime.IsCancellationRequested || !_service.IsConnected)
        {
            return;
        }
        if (_requestInFlight)
        {
            _pollAgain = true;
            return;
        }

        _requestInFlight = true;
        bool includeMods = _rows != null && GodotObject.IsInstanceValid(_rows);
        try
        {
            JsonObject request = new()
            {
                ["action"] = "lobby_tools",
                ["roomId"] = _endpoint.RoomId,
                [_endpoint.TokenName] = _endpoint.Token,
                ["includeMods"] = includeMods
            };
            if (!_registered)
            {
                request["mods"] = _manifest.DeepClone();
            }
            JsonElement response = await RelayApi.PostControlAsync(_endpoint.Host, _endpoint.Port, request, _lifetime.Token);
            RelayApi.EnsureOk(response);
            if (_lifetime.IsCancellationRequested)
            {
                return;
            }
            _registered = true;
            _remindButton.Visible = RelayApi.ReadBool(response, "featuresEnabled");
            SetReminderDisabled(!RelayApi.ReadBool(response, "canRemind"));
            if (_rows is { } rows && GodotObject.IsInstanceValid(rows) &&
                response.TryGetProperty("players", out JsonElement players))
            {
                string snapshot = players.GetRawText();
                if (snapshot != _lastSnapshot)
                {
                    _lastSnapshot = snapshot;
                    RenderModDifferences(rows, players);
                }
            }
        }
        catch (RelayServerRejectedException error) when (error.Code == "unknown_action")
        {
            _unsupported = true;
            ShowListStatus("lobby.unsupported");
        }
        catch (Exception error) when (error is RelayServerRejectedException or HttpRequestException or IOException or OperationCanceledException)
        {
            if (!_lifetime.IsCancellationRequested)
            {
                SetReminderDisabled(true);
                ShowListStatus("lobby.connection_lost");
            }
        }
        finally
        {
            _requestInFlight = false;
            bool pollAgain = _pollAgain;
            _pollAgain = false;
            if (pollAgain && !_unsupported && !_lifetime.IsCancellationRequested && _service.IsConnected)
            {
                _ = TaskHelper.RunSafely(PollAsync());
            }
        }
    }

    private void OpenModList()
    {
        _modal = OpenComparison(rows =>
        {
            _rows = rows;
            _lastSnapshot = null;
            ShowListStatus(_unsupported ? "lobby.unsupported" : "lobby.loading");
            _ = TaskHelper.RunSafely(PollAsync());
        }, () =>
        {
            _rows = null;
            _modal = null;
            _lastSnapshot = null;
        });
    }

    internal static NGenericPopup? OpenComparison(
        Action<VBoxContainer> populate, Action closeList, string titleKey = "lobby.mods")
    {
        if (NModalContainer.Instance is not { OpenModal: null } container ||
            NGenericPopup.Create() is not { } modal)
        {
            return null;
        }

        modal.GetNode<NVerticalPopup>("VerticalPopup").Hide();
        modal.SetAnchorsAndOffsetsPreset(Control.LayoutPreset.FullRect);
        CenterContainer center = new();
        modal.AddChild(center);
        center.SetAnchorsAndOffsetsPreset(Control.LayoutPreset.FullRect);
        PanelContainer panel = new();
        panel.AddThemeStyleboxOverride("panel", RelaySettingsUi.MakeStyle(new Color("27353d"), new Color("a68b60"), 32, 24));
        center.AddChild(panel);
        VBoxContainer frame = new();
        frame.AddThemeConstantOverride("separation", 14);
        panel.AddChild(frame);
        Label title = MakeLabel(RelayText.Get(titleKey), new Color("d9b875"), 34);
        title.HorizontalAlignment = HorizontalAlignment.Center;
        frame.AddChild(title);
        ScrollContainer scroll = new() { HorizontalScrollMode = ScrollContainer.ScrollMode.Disabled, FollowFocus = true };
        frame.AddChild(scroll);
        VBoxContainer rows = new() { SizeFlagsHorizontal = Control.SizeFlags.ExpandFill };
        rows.AddThemeConstantOverride("separation", 10);
        scroll.AddChild(rows);
        Label feedback = MakeLabel(string.Empty, new Color("d9b875"), 20);
        feedback.Name = "Feedback";
        frame.AddChild(feedback);
        Button close = RelaySettingsUi.MakeButton("lobby.close");
        close.SizeFlagsHorizontal = Control.SizeFlags.ShrinkEnd;
        frame.AddChild(close);
        void Close() => container.ClearIfOpen(modal);
        close.Pressed += Close;

        container.Add(modal);
        RelayText.ApplyFont(close);
        Viewport viewport = modal.GetViewport();
        void Resize()
        {
            Vector2 size = viewport.GetVisibleRect().Size;
            panel.CustomMinimumSize = new Vector2(Mathf.Clamp(size.X - 60, 0, 1180), 0);
            scroll.CustomMinimumSize = new Vector2(0, Mathf.Clamp(size.Y - 220, 0, 660));
        }
        Resize();
        viewport.SizeChanged += Resize;
        NHotkeyManager? hotkeys = NHotkeyManager.Instance;
        hotkeys?.PushHotkeyReleasedBinding(MegaInput.cancel, modal, Close);
        hotkeys?.PushHotkeyReleasedBinding(MegaInput.pauseAndBack, modal, Close);
        modal.TreeExiting += () =>
        {
            viewport.SizeChanged -= Resize;
            if (GodotObject.IsInstanceValid(hotkeys))
            {
                hotkeys!.RemoveHotkeyReleasedBinding(MegaInput.cancel, modal, Close);
                hotkeys.RemoveHotkeyReleasedBinding(MegaInput.pauseAndBack, modal, Close);
            }
            closeList();
        };
        close.GrabFocus();
        populate(rows);
        return modal;
    }

    private void ShowListStatus(string key)
    {
        if (_rows is not { } rows || !GodotObject.IsInstanceValid(rows))
        {
            return;
        }
        ClearRows(rows);
        _lastSnapshot = null;
        rows.AddChild(MakeLabel(RelayText.Get(key)));
    }

    private static void RenderModDifferences(VBoxContainer rows, JsonElement roster)
    {
        ClearRows(rows);
        List<(string Name, Dictionary<string, LobbyMod>? Mods)> players = roster.EnumerateArray()
            .Select(player => (RelayApi.ReadString(player, "name"), ReadMods(player))).ToList();
        var comparable = players.Where(player => player.Mods != null).ToList();
        string[] unavailable = players.Where(player => player.Mods == null).Select(player => player.Name).ToArray();
        if (unavailable.Length > 0)
        {
            rows.AddChild(MakeLabel(RelayText.Get("lobby.no_manifest", string.Join(", ", unavailable))));
        }
        if (comparable.Count < 2)
        {
            rows.AddChild(MakeLabel(RelayText.Get("lobby.need_players")));
            foreach ((string name, Dictionary<string, LobbyMod>? mods) in comparable)
            {
                rows.AddChild(MakeLabel(name, new Color("d9b875"), 21));
                foreach (LobbyMod mod in mods!.Values
                             .OrderBy(mod => mod.Name, StringComparer.CurrentCultureIgnoreCase))
                {
                    Color color = new(mod.Kind switch
                    {
                        Gameplay => "ff8c83",
                        Compatibility => "ffb077",
                        _ => "f4dc86"
                    });
                    rows.AddChild(MakeLabel($"  {mod.Name}  {mod.Version}", color, 19));
                }
            }
            return;
        }

        List<(LobbyMod Mod, int Severity)> differences = new();
        foreach (string id in comparable.SelectMany(player => player.Mods!.Keys).Distinct(StringComparer.OrdinalIgnoreCase))
        {
            LobbyMod[] installed = comparable.Select(player => player.Mods!.GetValueOrDefault(id)).OfType<LobbyMod>().ToArray();
            bool missing = installed.Length < comparable.Count;
            bool versionsDiffer = installed.Select(mod => mod.Version).Distinct(StringComparer.OrdinalIgnoreCase).Skip(1).Any();
            if (missing || versionsDiffer)
            {
                int kind = installed.Max(mod => mod.Kind);
                int severity = missing && kind == Gameplay ? Gameplay : versionsDiffer || kind != Cosmetic ? Compatibility : Cosmetic;
                differences.Add((installed.FirstOrDefault(mod => mod.WorkshopId > 0) ?? installed[0], severity));
            }
        }
        if (differences.Count == 0)
        {
            rows.AddChild(MakeLabel(RelayText.Get("lobby.no_differences")));
            return;
        }
        foreach ((LobbyMod mod, int severity) in differences.OrderByDescending(row => row.Severity)
                     .ThenBy(row => row.Mod.Name, StringComparer.CurrentCultureIgnoreCase))
        {
            string severityKey = severity switch
            {
                Gameplay => "lobby.gameplay",
                Compatibility => "lobby.compatibility",
                _ => "lobby.cosmetic"
            };
            Color color = new(severity switch { Gameplay => "ff8c83", Compatibility => "ffb077", _ => "f4dc86" });
            string? link = mod.WorkshopId > 0 ? $"https://steamcommunity.com/sharedfiles/filedetails/?id={mod.WorkshopId}" : null;
            Button name = new()
            {
                Text = mod.Name,
                Alignment = HorizontalAlignment.Left,
                Flat = true,
                TooltipText = link ?? RelayText.Get("lobby.local_mod", mod.Id)
            };
            name.AddThemeFontSizeOverride("font_size", 23);
            name.AddThemeColorOverride("font_color", color);
            RelayText.ApplyFont(name);
            name.Pressed += () =>
            {
                DisplayServer.ClipboardSet(link ?? mod.Id);
                if (rows.GetParent().GetParent().GetNodeOrNull<Label>("Feedback") is { } feedback)
                {
                    feedback.Text = RelayText.Get(link == null ? "lobby.copied_id" : "lobby.copied_link");
                }
            };
            rows.AddChild(name);
            string detail = string.Join("  ·  ", comparable.Select(player =>
                $"{player.Name}  {player.Mods!.GetValueOrDefault(mod.Id)?.Version ?? RelayText.Get("lobby.missing")}"));
            rows.AddChild(MakeLabel(RelayText.Get(severityKey) + "  ·  " + detail, color, 19));
            rows.AddChild(new HSeparator());
        }
    }

    private sealed class RelayModPreview
    {
        private readonly Button _button;
        private readonly RelayLobbyEndpoint _endpoint;
        private readonly JsonArray _initialRoster;
        private readonly CancellationTokenSource _lifetime = new();
        private bool _requestInFlight;
        private bool _pollAgain;
        private bool _unsupported;
        private NGenericPopup? _modal;
        private VBoxContainer? _rows;
        private string? _lastSnapshot;

        internal RelayModPreview(
            Button button,
            RelayLobbyEndpoint endpoint,
            JsonArray initialRoster)
        {
            _button = button;
            _endpoint = endpoint;
            _initialRoster = initialRoster;
            button.Pressed += Open;
            Godot.Timer timer = new() { WaitTime = 1, Autostart = true };
            button.AddChild(timer);
            timer.Timeout += () =>
            {
                if (_modal != null && GodotObject.IsInstanceValid(_modal))
                {
                    _ = TaskHelper.RunSafely(PollAsync());
                }
            };
            button.TreeExiting += () =>
            {
                _lifetime.Cancel();
                _lifetime.Dispose();
                if (GodotObject.IsInstanceValid(_modal))
                {
                    NModalContainer.Instance?.ClearIfOpen(_modal!);
                }
            };
        }

        private void Open()
        {
            if (_modal != null && GodotObject.IsInstanceValid(_modal))
            {
                return;
            }
            _modal = OpenComparison(rows =>
            {
                _rows = rows;
                _lastSnapshot = null;
                using (JsonDocument initial = JsonDocument.Parse(_initialRoster.ToJsonString()))
                {
                    RenderModDifferences(rows, initial.RootElement);
                }
                _ = TaskHelper.RunSafely(PollAsync());
            }, () =>
            {
                _rows = null;
                _modal = null;
                _lastSnapshot = null;
            });
        }

        private async Task PollAsync()
        {
            if (_unsupported || _lifetime.IsCancellationRequested)
            {
                return;
            }
            if (_requestInFlight)
            {
                _pollAgain = true;
                return;
            }
            _requestInFlight = true;
            try
            {
                JsonObject request = new()
                {
                    ["action"] = "lobby_tools",
                    ["roomId"] = _endpoint.RoomId,
                    [_endpoint.TokenName] = _endpoint.Token,
                    ["includeMods"] = true,
                    ["mods"] = BuildLocalManifest()
                };
                JsonElement response = await RelayApi.PostControlAsync(
                    _endpoint.Host, _endpoint.Port, request, _lifetime.Token);
                RelayApi.EnsureOk(response);
                if (_lifetime.IsCancellationRequested ||
                    response.TryGetProperty("players", out JsonElement players) is false ||
                    _rows is not { } rows || !GodotObject.IsInstanceValid(rows))
                {
                    return;
                }
                string snapshot = players.GetRawText();
                if (snapshot != _lastSnapshot)
                {
                    _lastSnapshot = snapshot;
                    RenderModDifferences(rows, players);
                }
            }
            catch (RelayServerRejectedException error) when (error.Code == "unknown_action")
            {
                _unsupported = true;
                ShowStatus("lobby.unsupported");
            }
            catch (RelayServerRejectedException error) when (error.Code == "bad_request")
            {
                if (!_lifetime.IsCancellationRequested)
                {
                    ShowStatus("lobby.loading");
                }
            }
            catch (Exception error) when (error is RelayServerRejectedException or HttpRequestException or IOException or OperationCanceledException)
            {
                if (!_lifetime.IsCancellationRequested)
                {
                    ShowStatus("lobby.connection_lost");
                }
            }
            finally
            {
                _requestInFlight = false;
                bool pollAgain = _pollAgain;
                _pollAgain = false;
                if (pollAgain && !_unsupported && !_lifetime.IsCancellationRequested)
                {
                    _ = TaskHelper.RunSafely(PollAsync());
                }
            }
        }

        private void ShowStatus(string key)
        {
            if (_rows is not { } rows || !GodotObject.IsInstanceValid(rows))
            {
                return;
            }
            ClearRows(rows);
            _lastSnapshot = null;
            rows.AddChild(MakeLabel(RelayText.Get(key)));
        }
    }

    private sealed record LobbyMod(string Id, string Name, string Version, int Kind, ulong WorkshopId);

    private static Dictionary<string, LobbyMod>? ReadMods(JsonElement player)
    {
        if (!player.TryGetProperty("mods", out JsonElement mods) || mods.ValueKind != JsonValueKind.Array)
        {
            return null;
        }
        Dictionary<string, LobbyMod> values = new(StringComparer.OrdinalIgnoreCase);
        foreach (JsonElement item in mods.EnumerateArray())
        {
            string id = RelayApi.ReadString(item, "id");
            string name = RelayApi.ReadString(item, "name");
            string version = RelayApi.ReadString(item, "version");
            ulong.TryParse(RelayApi.ReadString(item, "workshopId"), out ulong workshopId);
            values[id] = new LobbyMod(id, name.Length > 0 ? name : id,
                version.Length > 0 ? version : "?", item.GetProperty("kind").GetInt32(), workshopId);
        }
        return values;
    }

    private static void ClearRows(VBoxContainer rows)
    {
        foreach (Node row in rows.GetChildren())
        {
            rows.RemoveChild(row);
            row.QueueFree();
        }
    }

    private static Label MakeLabel(string content, Color? color = null, int size = 22)
    {
        Label label = new() { Text = content, AutowrapMode = TextServer.AutowrapMode.WordSmart };
        label.AddThemeFontSizeOverride("font_size", size);
        label.Modulate = color ?? new Color("f2e2c3");
        RelayText.ApplyFont(label);
        return label;
    }
}
