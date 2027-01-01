using System.Reflection;
using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Text.Json.Nodes;
using Godot;
using HarmonyLib;
using MegaCrit.Sts2.Core.Entities.Multiplayer;
using MegaCrit.Sts2.Core.Helpers;
using MegaCrit.Sts2.Core.Multiplayer;
using MegaCrit.Sts2.Core.Nodes;
using MegaCrit.Sts2.Core.Nodes.Screens.GameOverScreen;
using MegaCrit.Sts2.Core.Nodes.Screens.MainMenu;
using MegaCrit.Sts2.Core.Runs;

namespace Sts2RelayOptimizer;

internal sealed class RelayRematch
{
    private const float ButtonScale = 1.5f;
    private static readonly AsyncLocal<bool> ReturningToMenu = new();
    private static readonly ConditionalWeakTable<NGameOverScreen, RelayRematch> ActiveScreens = new();
    private readonly NGameOverScreen _screen;
    private readonly RelayLobbyEndpoint _endpoint;
    private readonly bool _isHost;
    private readonly ulong _playerId;
    private readonly GameMode _mode;
    private readonly bool _custom;
    private readonly Button _button;
    private readonly Label? _buttonLabel;
    private readonly Dictionary<ulong, TextureRect> _portraits = new();
    private readonly CancellationTokenSource _lifetime = new();
    private Task? _introTask;
    private Task? _summaryTask;
    private bool? _pendingVote;
    private bool _voted;
    private bool _polling;
    private bool _finished;
    private bool _leaving;

    [HarmonyPatch(typeof(NMainMenu), "CheckCommandLineArgs")]
    private static class MenuArgumentsPatch
    {
        private static bool Prefix() => !ReturningToMenu.Value && !RelayQuickSl.Returning;
    }

    [HarmonyPatch(typeof(NGameOverScreen), nameof(NGameOverScreen._Ready))]
    private static class GameOverPatch
    {
        private static void Postfix(NGameOverScreen __instance, RunState ____runState)
        {
            if (____runState.Players.Count < 2)
            {
                return;
            }
            var service = RunManager.Instance.NetService;
            RelayLobbyEndpoint? endpoint = service switch
            {
                NetClientGameService { NetClient: WebSocketNetClient client } => client.Runtime.LobbyEndpoint,
                NetHostGameService when RelayHostRuntime.Active is { } host &&
                    ReferenceEquals(host.NetService, service) => host.LobbyEndpoint,
                _ => null
            };
            if (endpoint != null)
            {
                try
                {
                    ActiveScreens.Add(__instance, new RelayRematch(__instance, ____runState, endpoint, service.NetId));
                }
                catch (Exception error)
                {
                    RelayLog.Warn($"无法添加再来一局按钮：{error.GetType().Name}。");
                }
            }
        }
    }

    [HarmonyPatch]
    private static class SettlementTasksPatch
    {
        private static IEnumerable<MethodBase> TargetMethods()
        {
            yield return AccessTools.Method(typeof(NGameOverScreen), "AnimateIn");
            yield return AccessTools.Method(typeof(NGameOverScreen), "AnimateRunSummary");
        }

        private static void Postfix(NGameOverScreen __instance, MethodBase __originalMethod, Task __result)
        {
            if (!ActiveScreens.TryGetValue(__instance, out RelayRematch? rematch))
            {
                return;
            }
            if (__originalMethod.Name == "AnimateIn")
            {
                rematch._introTask = __result;
            }
            else
            {
                rematch._summaryTask = __result;
            }
        }
    }

    private RelayRematch(NGameOverScreen screen, RunState run, RelayLobbyEndpoint endpoint, ulong playerId)
    {
        _screen = screen;
        _endpoint = endpoint;
        _isHost = endpoint.TokenName == "hostToken";
        _playerId = playerId;
        _mode = run.GameMode;
        _custom = run.IsCustomGame;
        NReturnToMainMenuButton mainMenuButton = screen.GetNode<NReturnToMainMenuButton>("%MainMenuButton");
        Texture2D? rewardSkipTexture = ReadRewardSkipTexture();
        HBoxContainer row = new()
        {
            Alignment = BoxContainer.AlignmentMode.End,
            MouseFilter = Control.MouseFilterEnum.Ignore
        };
        row.AddThemeConstantOverride("separation", 10);

        foreach (var player in run.Players)
        {
            TextureRect icon = new()
            {
                Texture = player.Character.IconTexture,
                CustomMinimumSize = new Vector2(46, 46),
                ExpandMode = TextureRect.ExpandModeEnum.IgnoreSize,
                StretchMode = TextureRect.StretchModeEnum.KeepAspectCentered,
                SizeFlagsVertical = Control.SizeFlags.ShrinkCenter,
                MouseFilter = Control.MouseFilterEnum.Ignore,
                Visible = false
            };
            row.AddChild(icon);
            _portraits.Add(player.NetId, icon);
        }
        _button = RelaySettingsUi.MakeButton("rematch.button");
        _button.Name = "RelayRematchButton";
        if (GodotObject.IsInstanceValid(rewardSkipTexture))
        {
            ApplyRewardSkipStyle(_button, rewardSkipTexture);
            _buttonLabel = CreateRewardSkipLabel();
            _button.AddChild(_buttonLabel);
            _buttonLabel.SetAnchorsAndOffsetsPreset(Control.LayoutPreset.FullRect);
            _buttonLabel.OffsetLeft = 46 * ButtonScale;
            _buttonLabel.OffsetRight = -44 * ButtonScale;
        }
        else
        {
            _button.CustomMinimumSize = new Vector2(100, 56) * ButtonScale;
            _button.AddThemeFontSizeOverride("font_size", (int)(22 * ButtonScale));
            RelayText.ApplyFont(_button);
        }
        _button.Hide();
        row.AddChild(_button);
        // Keep the vote visible independently of the native summary fade and controls.
        screen.AddChild(row);
        row.SetAnchorsAndOffsetsPreset(Control.LayoutPreset.BottomRight);
        row.OffsetLeft = -800;
        row.OffsetRight = -44;
        row.OffsetTop = -108 - _button.CustomMinimumSize.Y;
        row.OffsetBottom = -108;
        _button.Pressed += () =>
        {
            _pendingVote = !_voted;
            SetButtonDisabled(true);
            _ = TaskHelper.RunSafely(PollAsync());
        };

        Godot.Timer timer = new() { WaitTime = 0.75, Autostart = true };
        row.AddChild(timer);
        void Refresh() => _ = TaskHelper.RunSafely(PollAsync());
        timer.Timeout += Refresh;
        screen.VisibilityChanged += Refresh;
        mainMenuButton.Released += _ => _leaving = true;
        row.TreeExiting += () =>
        {
            screen.VisibilityChanged -= Refresh;
            _lifetime.Cancel();
            _lifetime.Dispose();
        };
        Callable.From(Refresh).CallDeferred();
    }

    private async Task PollAsync()
    {
        if (_polling || _finished || _leaving || _lifetime.IsCancellationRequested || !_screen.IsVisibleInTree())
        {
            return;
        }
        _polling = true;
        bool? vote = _pendingVote;
        _pendingVote = null;
        try
        {
            JsonElement response = await RequestAsync(_endpoint, _lifetime.Token, vote);
            if (_leaving || _lifetime.IsCancellationRequested || !_screen.IsVisibleInTree())
            {
                return;
            }
            switch (RelayApi.ReadString(response, "state"))
            {
                case "voting":
                    HashSet<ulong> votes = response.GetProperty("votes").EnumerateArray()
                        .Select(value => ulong.TryParse(value.GetString(), out ulong id) ? id : 0)
                        .ToHashSet();
                    _voted = votes.Contains(_playerId);
                    foreach ((ulong id, TextureRect portrait) in _portraits)
                    {
                        portrait.Visible = votes.Contains(id);
                    }
                    SetButtonText(_voted ? "rematch.withdraw" : "rematch.button");
                    _button.Show();
                    SetButtonDisabled(_pendingVote.HasValue);
                    break;
                case "closed":
                    foreach (TextureRect portrait in _portraits.Values)
                    {
                        portrait.Hide();
                    }
                    _finished = true;
                    SetButtonText("rematch.button");
                    _button.TooltipText = RelayText.Get("rematch.left");
                    SetButtonDisabled(true);
                    _button.Show();
                    break;
                case "committed":
                    _finished = true;
                    SetButtonDisabled(true);
                    await OpenNextLobbyAsync();
                    break;
            }
        }
        catch (RelayServerRejectedException error) when (error.Code == "unknown_action")
        {
            _finished = true;
        }
        catch (Exception error) when (error is IOException or HttpRequestException or OperationCanceledException)
        {
            if (!_lifetime.IsCancellationRequested && _button.Visible)
            {
                SetButtonDisabled(true);
            }
        }
        finally
        {
            _polling = false;
        }
    }

    private static Texture2D? ReadRewardSkipTexture()
    {
        Node? scene = null;
        try
        {
            scene = ResourceLoader.Load<PackedScene>("res://scenes/ui/proceed_button.tscn")?.Instantiate();
            return scene?.GetNodeOrNull<TextureRect>("Image")?.Texture;
        }
        catch (Exception error)
        {
            RelayLog.Warn($"无法加载再来一局按钮图标：{error.GetType().Name}。");
            return null;
        }
        finally
        {
            if (GodotObject.IsInstanceValid(scene))
            {
                scene.Free();
            }
        }
    }

    private static void ApplyRewardSkipStyle(Button button, Texture2D texture)
    {
        button.Text = string.Empty;
        button.Icon = texture;
        button.ExpandIcon = true;
        button.IconAlignment = HorizontalAlignment.Center;
        button.VerticalIconAlignment = VerticalAlignment.Center;
        button.CustomMinimumSize = new Vector2(269, 108) * ButtonScale;
        StyleBoxEmpty transparent = new();
        foreach (string state in new[] { "normal", "hover", "pressed", "disabled", "focus" })
        {
            button.AddThemeStyleboxOverride(state, transparent);
        }
        button.AddThemeColorOverride("icon_normal_color", Colors.White);
        button.AddThemeColorOverride("icon_hover_color", Colors.White);
        button.AddThemeColorOverride("icon_focus_color", Colors.White);
        button.AddThemeColorOverride("icon_pressed_color", new Color(0.78f, 0.78f, 0.78f));
        button.AddThemeColorOverride("icon_hover_pressed_color", new Color(0.78f, 0.78f, 0.78f));
        button.AddThemeColorOverride("icon_disabled_color", new Color(0.55f, 0.55f, 0.55f, 0.78f));
    }

    private static Label CreateRewardSkipLabel()
    {
        Label label = new()
        {
            Text = RelayText.Get("rematch.button"),
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
            MouseFilter = Control.MouseFilterEnum.Ignore
        };
        Font? font = ResourceLoader.Load<Font>("res://themes/kreon_bold_glyph_space_one.tres");
        if (GodotObject.IsInstanceValid(font))
        {
            label.AddThemeFontOverride("font", font);
        }
        RelayText.ApplyFont(label);
        label.AddThemeFontSizeOverride("font_size", (int)(34 * ButtonScale));
        label.AddThemeColorOverride("font_color", new Color(1f, 0.964706f, 0.886275f));
        label.AddThemeColorOverride("font_shadow_color", new Color(0f, 0f, 0f, 0.12549f));
        label.AddThemeColorOverride("font_outline_color", new Color(0.34f, 0.06154f, 0.0306f));
        label.AddThemeConstantOverride("shadow_offset_x", (int)Mathf.Round(3 * ButtonScale));
        label.AddThemeConstantOverride("shadow_offset_y", (int)(2 * ButtonScale));
        label.AddThemeConstantOverride("outline_size", (int)(12 * ButtonScale));
        label.AddThemeConstantOverride("shadow_outline_size", (int)(12 * ButtonScale));
        return label;
    }

    private void SetButtonText(string key)
    {
        string text = RelayText.Get(key);
        if (_buttonLabel != null)
        {
            _buttonLabel.Text = text;
        }
        else
        {
            _button.Text = text;
        }
    }

    private void SetButtonDisabled(bool disabled)
    {
        _button.Disabled = disabled;
        if (_buttonLabel != null)
        {
            _buttonLabel.Modulate = disabled ? new Color(0.55f, 0.55f, 0.55f, 0.78f) : Colors.White;
        }
    }

    private async Task OpenNextLobbyAsync()
    {
        if (!GodotObject.IsInstanceValid(_screen) || NGame.Instance is not { } game)
        {
            return;
        }
        CancellationToken lifetime = _lifetime.Token;
        try
        {
            if (_introTask != null)
            {
                await _introTask.WaitAsync(lifetime);
            }
            if (_leaving || lifetime.IsCancellationRequested)
            {
                return;
            }
            // The native summary saves badges and unlock progress during its animations.
            if (_summaryTask == null)
            {
                AccessTools.Method(typeof(NGameOverScreen), "OpenSummaryScreen")!.Invoke(_screen, [null]);
            }
            Task summary = _summaryTask ?? throw new InvalidOperationException("Game over summary did not start.");
            await summary.WaitAsync(lifetime);
            if (_leaving || lifetime.IsCancellationRequested || !GodotObject.IsInstanceValid(_screen))
            {
                return;
            }
            if (_isHost)
            {
                RunManager.Instance.NetService.Disconnect(NetError.QuitGameOver);
            }
            ReturningToMenu.Value = true;
            try
            {
                await game.ReturnToMainMenuAfterRun();
            }
            finally
            {
                ReturningToMenu.Value = false;
            }
            if (game.MainMenu is not { } menu)
            {
                return;
            }
            if (_isHost)
            {
                var setup = menu.SubmenuStack.PushSubmenuType<NMultiplayerHostSubmenu>();
                RelayLobbyEndpoint? previous = RelayHostRuntime.RematchOrigin.Value;
                RelayHostRuntime.RematchOrigin.Value = _endpoint;
                try
                {
                    await NMultiplayerHostSubmenu.StartHostAsync(
                        _mode, _custom, setup.GetNode<Control>("%LoadingOverlay"), menu.SubmenuStack);
                }
                finally
                {
                    RelayHostRuntime.RematchOrigin.Value = previous;
                }
                using CancellationTokenSource timeout = new(TimeSpan.FromSeconds(4));
                if (RelayHostRuntime.Active is { } next && next.LobbyEndpoint.RoomId != _endpoint.RoomId)
                {
                    await RequestAsync(_endpoint, timeout.Token, ready: true);
                }
                return;
            }

            using CancellationTokenSource wait = new(TimeSpan.FromSeconds(45));
            while (GodotObject.IsInstanceValid(menu) && ReferenceEquals(game.MainMenu, menu) &&
                   !menu.SubmenuStack.SubmenusOpen)
            {
                JsonElement response = await RequestAsync(_endpoint, wait.Token);
                if (response.TryGetProperty("room", out JsonElement room))
                {
                    var multiplayer = menu.SubmenuStack.PushSubmenuType<NMultiplayerSubmenu>();
                    var join = multiplayer.OnJoinFriendsPressed();
                    await join.JoinGameAsync(new RelayClientInitializer(
                        RelayApi.ParseRoom(room), _playerId, RelayConfig.EffectiveNickname, null,
                        rematchOrigin: _endpoint));
                    return;
                }
                if (RelayApi.ReadString(response, "state") != "committed")
                {
                    break;
                }
                await Task.Delay(750, wait.Token);
            }
        }
        catch (OperationCanceledException error) when (error.CancellationToken == lifetime)
        {
            return;
        }
        catch (Exception error)
        {
            RelayLog.Warn($"无法进入下一局：{error.GetType().Name}");
        }
        RelayUi.ShowMessage(RelayText.Get("rematch.button"), RelayText.Get("rematch.failed"));
    }

    private static async Task<JsonElement> RequestAsync(
        RelayLobbyEndpoint endpoint, CancellationToken token, bool? vote = null, bool ready = false)
    {
        JsonObject request = new()
        {
            ["action"] = "rematch",
            ["roomId"] = endpoint.RoomId,
            [endpoint.TokenName] = endpoint.Token,
            ["featureVersion"] = RelayBuildInfo.FeatureVersion,
            ["ready"] = ready
        };
        if (vote.HasValue)
        {
            request["vote"] = vote.Value;
        }
        JsonElement response = await RelayApi.PostControlAsync(endpoint.Host, endpoint.Port, request, token);
        RelayApi.EnsureOk(response);
        return response;
    }
}
