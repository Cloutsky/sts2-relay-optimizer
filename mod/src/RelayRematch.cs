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
    private static readonly AsyncLocal<bool> ReturningToMenu = new();
    private readonly NGameOverScreen _screen;
    private readonly NReturnToMainMenuButton _mainMenuButton;
    private readonly RelayLobbyEndpoint _endpoint;
    private readonly bool _isHost;
    private readonly ulong _playerId;
    private readonly GameMode _mode;
    private readonly bool _custom;
    private readonly Button _button;
    private readonly Dictionary<ulong, TextureRect> _portraits = new();
    private readonly CancellationTokenSource _lifetime = new();
    private bool? _pendingVote;
    private bool _voted;
    private bool _polling;
    private bool _finished;

    [HarmonyPatch(typeof(NMainMenu), "CheckCommandLineArgs")]
    private static class MenuArgumentsPatch
    {
        private static bool Prefix() => !ReturningToMenu.Value;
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
                _ = new RelayRematch(__instance, ____runState, endpoint, service.NetId);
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
        _mainMenuButton = screen.GetNode<NReturnToMainMenuButton>("%MainMenuButton");
        HBoxContainer row = new() { Alignment = BoxContainer.AlignmentMode.End };
        screen.GetNode<Control>("%Ui").AddChild(row);
        row.SetAnchorsAndOffsetsPreset(Control.LayoutPreset.BottomRight);
        row.OffsetLeft = -640;
        row.OffsetRight = -44;
        row.OffsetTop = -164;
        row.OffsetBottom = -108;
        row.AddThemeConstantOverride("separation", 10);

        foreach (var player in run.Players)
        {
            TextureRect icon = new()
            {
                Texture = player.Character.IconTexture,
                CustomMinimumSize = new Vector2(46, 46),
                ExpandMode = TextureRect.ExpandModeEnum.IgnoreSize,
                StretchMode = TextureRect.StretchModeEnum.KeepAspectCentered,
                Visible = false
            };
            row.AddChild(icon);
            _portraits.Add(player.NetId, icon);
        }
        _button = RelaySettingsUi.MakeButton("rematch.button");
        _button.Name = "RelayRematchButton";
        _button.Icon = _mainMenuButton.GetNodeOrNull<TextureRect>("Image")?.Texture;
        _button.ExpandIcon = true;
        _button.AddThemeConstantOverride("icon_max_width", 42);
        _button.Hide();
        RelayText.ApplyFont(_button);
        row.AddChild(_button);
        _button.Pressed += () =>
        {
            _pendingVote = !_voted;
            _button.Disabled = true;
            _ = TaskHelper.RunSafely(PollAsync());
        };

        Godot.Timer timer = new() { WaitTime = 0.75, Autostart = true };
        row.AddChild(timer);
        timer.Timeout += () => _ = TaskHelper.RunSafely(PollAsync());
        row.TreeExiting += () =>
        {
            _lifetime.Cancel();
            _lifetime.Dispose();
        };
    }

    private async Task PollAsync()
    {
        if (_polling || _finished || _lifetime.IsCancellationRequested || !_mainMenuButton.IsVisibleInTree())
        {
            return;
        }
        _polling = true;
        bool? vote = _pendingVote;
        _pendingVote = null;
        try
        {
            JsonElement response = await RequestAsync(_endpoint, _lifetime.Token, vote);
            if (_lifetime.IsCancellationRequested)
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
                    _button.Text = RelayText.Get(_voted ? "rematch.withdraw" : "rematch.button");
                    _button.Show();
                    _button.Disabled = _pendingVote.HasValue;
                    break;
                case "closed":
                    foreach (TextureRect portrait in _portraits.Values)
                    {
                        portrait.Hide();
                    }
                    _finished = true;
                    _button.Text = RelayText.Get("rematch.button");
                    _button.TooltipText = RelayText.Get("rematch.left");
                    _button.Disabled = true;
                    _button.Show();
                    break;
                case "committed":
                    _finished = true;
                    _button.Disabled = true;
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
                _button.Disabled = true;
            }
        }
        finally
        {
            _polling = false;
        }
    }

    private async Task OpenNextLobbyAsync()
    {
        if (!GodotObject.IsInstanceValid(_screen) || NGame.Instance is not { } game)
        {
            return;
        }
        try
        {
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
