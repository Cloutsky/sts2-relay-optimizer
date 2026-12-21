using System.Reflection;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Godot;
using HarmonyLib;
using MegaCrit.Sts2.Core.Audio.Debug;
using MegaCrit.Sts2.Core.ControllerInput;
using MegaCrit.Sts2.Core.Helpers;
using MegaCrit.Sts2.Core.Modding;
using MegaCrit.Sts2.Core.Multiplayer;
using MegaCrit.Sts2.Core.Multiplayer.Game;
using MegaCrit.Sts2.Core.Multiplayer.Game.Lobby;
using MegaCrit.Sts2.Core.Nodes.CommonUi;
using MegaCrit.Sts2.Core.Nodes.Multiplayer;
using MegaCrit.Sts2.Core.Platform;
using MegaCrit.Sts2.Core.Runs;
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
    private static Texture2D? _modsIcon;
    private static Texture2D? _reminderIcon;

    private static readonly ConditionalWeakTable<Control, ScreenLobby> ScreenLobbies = new();
    private static readonly ConditionalWeakTable<Button, RelayModPreview> Previews = new();
    private static RelayLobbyTools? _active;

    private sealed class ScreenLobby
    {
        internal LobbyBinding? Current;
    }

    private sealed record LobbyBinding(object Lobby, INetGameService Service, Func<IEnumerable<ulong>> PlayerIds)
    {
        internal RelayLobbyTools? Tools;
    }

    private readonly INetGameService _service;
    private readonly Func<IEnumerable<ulong>> _playerIds;
    private readonly RelayLobbyChannel _channel;
    private readonly JsonArray _manifest;
    private readonly Control _controls;
    private readonly RelayLobbyEndpoint? _endpoint;
    private readonly CancellationTokenSource _lifetime = new();
    private readonly Dictionary<ulong, JsonObject> _manifests = new();
    private ulong _retryPreviewAt;
    private bool _publishingPreview;
    private bool _previewRegistered;
    private bool _manifestAcknowledged;
    private bool _closed;
    private NGenericPopup? _modal;
    private VBoxContainer? _rows;
    private string? _lastSnapshot;
    private string? _lastBroadcast;

    internal static Action<JsonElement, RelayLobbyEndpoint> PrepareJoinPreview(Control screen, ulong localId)
    {
        const string buttonName = "RelayModPreview";
        Button button = screen.GetNodeOrNull<Button>(buttonName) ?? AddPreviewButton(screen, buttonName);
        button.Disabled = true;
        if (Previews.TryGetValue(button, out RelayModPreview? previous))
        {
            previous.Close();
            Previews.Remove(button);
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
                ["netId"] = localId.ToString(),
                ["name"] = RelayConfig.EffectiveNickname,
                ["mods"] = BuildLocalManifest()
            });
            button.Disabled = false;
            Previews.Add(button, new RelayModPreview(button, endpoint, roster, localId));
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
    private static class LobbyCreatedPatch
    {
        private static IEnumerable<MethodBase> TargetMethods() =>
            AccessTools.GetDeclaredConstructors(typeof(StartRunLobby))
                .Concat(AccessTools.GetDeclaredConstructors(typeof(LoadRunLobby)));

        private static void Postfix(object __instance)
        {
            switch (__instance)
            {
                case StartRunLobby lobby when lobby.LobbyListener is Control screen:
                    Bind(lobby, screen, lobby.NetService, () => lobby.Players.Select(player => player.id));
                    break;
                case LoadRunLobby lobby when lobby.LobbyListener is Control screen:
                    Bind(lobby, screen, lobby.NetService, () => lobby.PlayerIds);
                    break;
            }
        }
    }

    [HarmonyPatch]
    private static class LobbyClosedPatch
    {
        private static IEnumerable<MethodBase> TargetMethods()
        {
            yield return AccessTools.Method(typeof(StartRunLobby), nameof(StartRunLobby.CleanUp));
            yield return AccessTools.Method(typeof(LoadRunLobby), nameof(LoadRunLobby.CleanUp));
        }

        private static void Prefix(object __instance)
        {
            Control? screen = __instance switch
            {
                StartRunLobby lobby => lobby.LobbyListener as Control,
                LoadRunLobby lobby => lobby.LobbyListener as Control,
                _ => null
            };
            if (screen != null && ScreenLobbies.TryGetValue(screen, out ScreenLobby? owner) &&
                ReferenceEquals(owner.Current?.Lobby, __instance))
            {
                LobbyBinding binding = owner.Current!;
                owner.Current = null;
                binding.Tools?.Close();
            }
        }
    }

    private static void Bind(object lobby, Control screen, INetGameService service, Func<IEnumerable<ulong>> playerIds)
    {
        if (service is not (NetHostGameService or NetClientGameService))
        {
            return;
        }

        ScreenLobby owner = ScreenLobbies.GetValue(screen, static control =>
        {
            ScreenLobby state = new();
            control.VisibilityChanged += () => EnsureControls(control, state);
            return state;
        });
        if (ReferenceEquals(owner.Current?.Lobby, lobby))
        {
            return;
        }
        LobbyBinding? previous = owner.Current;
        LobbyBinding binding = new(lobby, service, playerIds);
        owner.Current = binding;
        previous?.Tools?.Close();
        Callable.From(() =>
        {
            if (ReferenceEquals(owner.Current, binding))
            {
                EnsureControls(screen, owner);
            }
        }).CallDeferred();
    }

    private static void EnsureControls(Control screen, ScreenLobby owner)
    {
        if (owner.Current is not { } binding || !binding.Service.IsConnected ||
            binding.Tools is { _closed: false } || !GodotObject.IsInstanceValid(screen) ||
            screen.IsQueuedForDeletion() || !screen.IsVisibleInTree())
        {
            return;
        }

        binding.Tools = _active = new RelayLobbyTools(screen, binding.Service, binding.PlayerIds);
        binding.Tools.UpdateRoster();
    }

    internal static bool TryGetPlayerName(PlatformType platform, ulong id, out string name)
    {
        name = string.Empty;
        INetGameService? service = _active?._service ?? RunManager.Instance.NetService;
        return service is { IsConnected: true } && service.Platform == platform &&
               RelayLobbyChannel.TryGetName(service, id, out name);
    }

    private RelayLobbyTools(Control screen, INetGameService service, Func<IEnumerable<ulong>> playerIds)
    {
        _service = service;
        _playerIds = playerIds;
        _manifest = BuildLocalManifest();
        _endpoint = service switch
        {
            NetClientGameService { NetClient: WebSocketNetClient client } => client.Runtime.LobbyEndpoint,
            NetHostGameService when RelayHostRuntime.Active is { } host &&
                                    ReferenceEquals(host.NetService, service) => host.LobbyEndpoint,
            _ => null
        };
        _channel = new RelayLobbyChannel(service, Receive);
        _controls = new Control
        {
            Name = ControlsName,
            MouseFilter = Control.MouseFilterEnum.Ignore
        };
        _modsIcon ??= ReadNativeButtonTexture(NSettingsScreen.AssetPaths[0], "ModdingButton", "Image");
        _reminderIcon ??= ReadNativeButtonTexture("res://scenes/rooms/combat_room.tscn", "PingButton", "Visuals/Image");
        Button modsButton = CreateLobbyButton("lobby.mods", _modsIcon);
        modsButton.Name = "RelayMods";
        _controls.AddChild(modsButton);
        modsButton.SetAnchorsAndOffsetsPreset(Control.LayoutPreset.BottomLeft);
        modsButton.OffsetLeft = 38;
        modsButton.OffsetTop = -99;
        modsButton.OffsetRight = 238;
        modsButton.OffsetBottom = -47;
        modsButton.Pressed += OpenModList;

        Button remindButton = CreatePingButton(_reminderIcon);
        remindButton.Name = "RelayRemind";
        _controls.AddChild(remindButton);
        remindButton.SetAnchorsAndOffsetsPreset(Control.LayoutPreset.BottomRight);
        remindButton.OffsetLeft = -188;
        remindButton.OffsetTop = -108;
        remindButton.OffsetRight = -38;
        remindButton.OffsetBottom = -38;
        remindButton.Pressed += () =>
        {
            PlayReminder();
            _channel.Send(RelayLobbyChannel.Reminder);
        };

        Godot.Timer timer = new() { WaitTime = 0.5, Autostart = true };
        _controls.AddChild(timer);
        timer.Timeout += UpdateRoster;
        screen.AddChild(_controls);
        _controls.SetAnchorsAndOffsetsPreset(Control.LayoutPreset.FullRect);
        _controls.TreeExiting += () => Close(removeControls: false);
        _service.Disconnected += OnDisconnected;
        _channel.Attach();
    }

    private void OnDisconnected(MegaCrit.Sts2.Core.Entities.Multiplayer.NetErrorInfo _) => Close();

    private void Close(bool removeControls = true)
    {
        if (_closed)
        {
            return;
        }
        _closed = true;
        _channel.Detach();
        _service.Disconnected -= OnDisconnected;
        if (ReferenceEquals(_active, this))
        {
            _active = null;
        }
        _lifetime.Cancel();
        _lifetime.Dispose();
        if (GodotObject.IsInstanceValid(_modal))
        {
            NModalContainer.Instance?.ClearIfOpen(_modal!);
        }
        if (removeControls && GodotObject.IsInstanceValid(_controls))
        {
            _controls.Hide();
            _controls.GetParent()?.RemoveChild(_controls);
            _controls.QueueFree();
        }
    }

    private static void PlayReminder() =>
        NDebugAudioManager.Instance?.Play("map_ping.mp3", 1f, PitchVariance.Medium);

    private void Receive(byte kind, ulong senderId, JsonElement data)
    {
        switch (kind)
        {
            case RelayLobbyChannel.Reminder:
                PlayReminder();
                if (_service is NetHostGameService)
                {
                    _channel.Send(RelayLobbyChannel.Reminder, except: senderId);
                }
                break;
            case RelayLobbyChannel.Manifest when data.ValueKind == JsonValueKind.Object &&
                 _playerIds().Contains(senderId):
                _manifests[senderId] = ReadPlayerManifest(data);
                _lastBroadcast = null;
                UpdateRoster();
                break;
            case RelayLobbyChannel.Roster when data.ValueKind == JsonValueKind.Array:
                _manifests.Clear();
                foreach (JsonElement player in data.EnumerateArray())
                {
                    if (player.ValueKind == JsonValueKind.Object &&
                        ulong.TryParse(RelayApi.ReadString(player, "netId"), out ulong id))
                    {
                        _manifests[id] = ReadPlayerManifest(player);
                    }
                }
                _manifestAcknowledged = _manifests.TryGetValue(_service.NetId, out JsonObject? local) &&
                                        local["mods"] is JsonArray;
                UpdateRoster(publish: false);
                break;
        }
    }

    private static JsonObject ReadPlayerManifest(JsonElement player) => new()
    {
        ["name"] = RelayConfig.SanitizeNickname(RelayApi.ReadString(player, "name")),
        ["mods"] = player.TryGetProperty("mods", out JsonElement mods) && mods.ValueKind == JsonValueKind.Array
            ? JsonNode.Parse(mods.GetRawText())
            : null
    };

    private static string GetName(JsonObject? player, ulong id)
    {
        string? name = (player?["name"] as JsonValue)?.TryGetValue<string>(out string? value) == true
            ? RelayConfig.SanitizeNickname(value)
            : null;
        return RelayNameDirectory.IsDisplayName(name, id) ? name! : string.Empty;
    }

    private static bool TryGetPlayerId(JsonObject player, out ulong id) =>
        ulong.TryParse((player["netId"] as JsonValue)?.ToString(), out id) && id != 0;

    private void UpdateRoster() => UpdateRoster(publish: true);

    private void UpdateRoster(bool publish)
    {
        if (_closed || !_service.IsConnected)
        {
            return;
        }
        ulong localId = _service.NetId;
        ulong[] ids = _playerIds().Append(localId).Distinct().ToArray();
        JsonObject local = new()
        {
            ["name"] = RelayConfig.EffectiveNickname,
            ["mods"] = _manifest.DeepClone()
        };
        if (_service is NetHostGameService)
        {
            foreach (ulong departed in _manifests.Keys.Except(ids).ToArray())
            {
                _manifests.Remove(departed);
            }
            _manifests[localId] = local;
        }

        _channel.SetNames(ids.Select(id => (id, GetName(id == localId ? local : _manifests.GetValueOrDefault(id), id))));
        JsonArray roster = new();
        foreach (ulong id in ids)
        {
            JsonObject? player = id == localId ? local : _manifests.GetValueOrDefault(id);
            string name = GetName(player, id);
            roster.Add(new JsonObject
            {
                ["netId"] = id.ToString(),
                ["name"] = name.Length > 0 ? name : PlatformUtil.GetPlayerNameRaw(_service.Platform, id),
                ["mods"] = player?["mods"]?.DeepClone()
            });
        }

        string snapshot = roster.ToJsonString(RelayApi.JsonOptions);
        if (_service is NetHostGameService && snapshot != _lastBroadcast)
        {
            _lastBroadcast = snapshot;
            _channel.Send(RelayLobbyChannel.Roster, roster);
        }
        else if (_service is NetClientGameService && publish && !_manifestAcknowledged)
        {
            _channel.Send(RelayLobbyChannel.Manifest, local);
        }
        if (_rows is { } rows && GodotObject.IsInstanceValid(rows) && snapshot != _lastSnapshot)
        {
            _lastSnapshot = snapshot;
            using JsonDocument document = JsonDocument.Parse(snapshot);
            RenderModDifferences(rows, document.RootElement);
        }
        if (_endpoint != null && !_previewRegistered && !_publishingPreview && Time.GetTicksMsec() >= _retryPreviewAt)
        {
            _ = TaskHelper.RunSafely(RegisterPreviewAsync(_endpoint));
        }
    }

    // The room browser's pre-join preview still reads the server directory.
    private async Task RegisterPreviewAsync(RelayLobbyEndpoint endpoint)
    {
        _publishingPreview = true;
        try
        {
            JsonObject request = new()
            {
                ["action"] = "lobby_tools",
                ["roomId"] = endpoint.RoomId,
                [endpoint.TokenName] = endpoint.Token,
                ["mods"] = _manifest.DeepClone()
            };
            JsonElement response = await RelayApi.PostControlAsync(endpoint.Host, endpoint.Port, request, _lifetime.Token);
            RelayApi.EnsureOk(response);
            _previewRegistered = true;
        }
        catch (RelayServerRejectedException error) when (error.Code == "unknown_action")
        {
            _previewRegistered = true;
        }
        catch (Exception error) when (error is IOException or HttpRequestException or OperationCanceledException or JsonException)
        {
            _retryPreviewAt = Time.GetTicksMsec() + 2_000;
        }
        finally
        {
            _publishingPreview = false;
        }
    }

    private static Button CreatePingButton(Texture2D? texture)
    {
        string text = RelayText.Get("lobby.remind");
        Button button = RelaySettingsUi.MakeButton("lobby.remind");
        if (texture == null)
        {
            button.Text = text;
            button.CustomMinimumSize = new Vector2(150, 70);
            RelayText.ApplyFont(button);
            return button;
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
        return button;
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
        Node? scene = null;
        try
        {
            scene = ResourceLoader.Load<PackedScene>(path)?.Instantiate();
            return scene?.FindChild(buttonName, recursive: true, owned: false)
                ?.GetNodeOrNull<TextureRect>(imagePath)?.Texture;
        }
        catch (Exception error)
        {
            RelayLog.Warn($"无法加载大厅按钮图标：{error.Message}");
            return null;
        }
        finally
        {
            scene?.Free();
        }
    }

    private static JsonArray BuildLocalManifest()
    {
        JsonArray result = new();
        int bytesRemaining = RelayLobbyChannel.MaxManifestBytes - 512;
        foreach (Mod mod in ModManager.Mods.Where(mod =>
                     mod.state == ModLoadState.Loaded && !string.IsNullOrWhiteSpace(mod.manifest?.id)).Take(192))
        {
            ModManifest manifest = mod.manifest!;
            bool relay = manifest.id == "sts2_relay_optimizer";
            int kind = !relay && manifest.affectsGameplay ? Gameplay
                : !relay && !manifest.hasDll && manifest.hasPck ? Cosmetic : Compatibility;
            JsonObject entry = new()
            {
                ["id"] = manifest.id,
                ["name"] = manifest.name ?? manifest.id,
                ["version"] = manifest.version ?? string.Empty,
                ["kind"] = kind,
                ["workshopId"] = mod.workshopId?.ToString()
            };
            bytesRemaining -= Encoding.UTF8.GetByteCount(entry.ToJsonString(RelayApi.JsonOptions)) + 1;
            if (bytesRemaining < 0)
            {
                break;
            }
            result.Add(entry);
        }
        return result;
    }

    private void OpenModList()
    {
        _modal = OpenComparison(rows =>
        {
            _rows = rows;
            _lastSnapshot = null;
            UpdateRoster();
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

    private static void RenderModDifferences(VBoxContainer rows, JsonElement roster)
    {
        ClearRows(rows);
        List<(string Name, Dictionary<string, LobbyMod>? Mods)> players = roster.EnumerateArray()
            .Where(player => player.ValueKind == JsonValueKind.Object)
            .Select(player =>
            {
                ulong.TryParse(RelayApi.ReadString(player, "netId"), out ulong id);
                string name = RelayApi.ReadString(player, "name");
                return (RelayNameDirectory.IsDisplayName(name, id) ? name : RelayText.Get("default.player"), ReadMods(player));
            }).ToList();
        var comparable = players.Where(player => player.Mods != null).ToList();
        string[] unavailable = players.Where(player => player.Mods == null).Select(player => player.Name).ToArray();
        if (unavailable.Length > 0)
        {
            rows.AddChild(MakeLabel(RelayText.Get("lobby.no_manifest", string.Join(", ", unavailable))));
        }
        foreach ((string name, Dictionary<string, LobbyMod>? mods) in comparable)
        {
            rows.AddChild(MakeLabel(name, new Color("d9b875"), 21));
            if (mods!.Count == 0)
            {
                rows.AddChild(MakeLabel(RelayText.Get("lobby.empty_manifest"), size: 19));
            }
            foreach (LobbyMod mod in mods.Values.OrderBy(mod => mod.Name, StringComparer.CurrentCultureIgnoreCase))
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
        if (comparable.Count < 2)
        {
            return;
        }
        rows.AddChild(new HSeparator());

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
        private readonly ulong _localId;
        private readonly Godot.Timer _timer;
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
            JsonArray initialRoster,
            ulong localId)
        {
            _button = button;
            _endpoint = endpoint;
            _initialRoster = initialRoster;
            _localId = localId;
            button.Pressed += Open;
            _timer = new Godot.Timer { WaitTime = 1, Autostart = true };
            button.AddChild(_timer);
            _timer.Timeout += () =>
            {
                if (_modal != null && GodotObject.IsInstanceValid(_modal))
                {
                    _ = TaskHelper.RunSafely(PollAsync());
                }
            };
            button.TreeExiting += Close;
        }

        internal void Close()
        {
            _button.Pressed -= Open;
            _button.TreeExiting -= Close;
            _timer.Stop();
            _timer.QueueFree();
            _lifetime.Cancel();
            _lifetime.Dispose();
            if (GodotObject.IsInstanceValid(_modal))
            {
                NModalContainer.Instance?.ClearIfOpen(_modal!);
            }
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
                    ["mods"] = _initialRoster[^1]!["mods"]!.DeepClone()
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
                    JsonArray roster = (JsonArray)JsonNode.Parse(snapshot)!;
                    if (!roster.OfType<JsonObject>().Any(player => TryGetPlayerId(player, out ulong id) && id == _localId))
                    {
                        roster.Add(_initialRoster[^1]!.DeepClone());
                    }
                    using JsonDocument document = JsonDocument.Parse(roster.ToJsonString(RelayApi.JsonOptions));
                    RenderModDifferences(rows, document.RootElement);
                    SetFeedback(string.Empty);
                }
            }
            catch (RelayServerRejectedException error) when (error.Code == "unknown_action")
            {
                _unsupported = true;
                SetFeedback(RelayText.Get("lobby.unsupported"));
            }
            catch (Exception error) when (error is IOException or HttpRequestException or OperationCanceledException or JsonException)
            {
                SetFeedback(RelayText.Get("lobby.connection_lost"));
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

        private void SetFeedback(string text)
        {
            if (_rows is { } rows && GodotObject.IsInstanceValid(rows) &&
                rows.GetParent().GetParent().GetNodeOrNull<Label>("Feedback") is { } feedback)
            {
                feedback.Text = text;
            }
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
        foreach (JsonElement item in mods.EnumerateArray().Take(192))
        {
            if (item.ValueKind != JsonValueKind.Object)
            {
                continue;
            }
            string id = RelayApi.ReadString(item, "id");
            if (string.IsNullOrWhiteSpace(id))
            {
                continue;
            }
            string name = RelayApi.ReadString(item, "name");
            string version = RelayApi.ReadString(item, "version");
            ulong.TryParse(RelayApi.ReadString(item, "workshopId"), out ulong workshopId);
            values[id] = new LobbyMod(id, name.Length > 0 ? name : id,
                version.Length > 0 ? version : "?", RelayApi.ReadInt(item, "kind", Compatibility), workshopId);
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
