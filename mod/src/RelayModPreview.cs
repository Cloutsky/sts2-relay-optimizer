using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Text.Json.Nodes;
using Godot;
using MegaCrit.Sts2.Core.Nodes.CommonUi;
using MegaCrit.Sts2.Core.Nodes.Multiplayer;
using MegaCrit.Sts2.Core.Nodes.Screens.MainMenu;

namespace Sts2RelayOptimizer;

// Read-only observer of a room-list attempt. It owns no connection, seat or join cancellation token.
internal sealed class RelayModPreview(NJoinFriendScreen screen, ulong localId)
{
    private static readonly ConditionalWeakTable<NJoinFriendScreen, RelayModPreview> Previews = new();
    private readonly CancellationTokenSource _lifetime = new();
    private Button? _button;
    private NGenericPopup? _modal;
    private VBoxContainer? _rows;
    private JsonElement _players;
    private bool _expired;

    private bool IsCurrent =>
        !_lifetime.IsCancellationRequested && GodotObject.IsInstanceValid(screen) &&
        screen.IsInsideTree() && !screen.IsQueuedForDeletion() &&
        Previews.TryGetValue(screen, out var current) && ReferenceEquals(current, this);

    internal static async Task ObserveAsync(
        NJoinFriendScreen screen, Task joining, Task<RelayLobbyEndpoint>? endpointReady, ulong localId)
    {
        RelayModPreview? preview = null;
        try
        {
            if (Previews.TryGetValue(screen, out var previous))
            {
                previous.Close();
            }
            if (!RelayConfig.ShowModList || endpointReady == null || !GodotObject.IsInstanceValid(screen) || !screen.IsInsideTree())
            {
                return;
            }

            preview = new RelayModPreview(screen, localId);
            CancellationToken lifetime = preview._lifetime.Token;
            Previews.Add(screen, preview);
            screen.SubmenuClosed += preview.Close;
            screen.TreeExiting += preview.Close;

            // A rejection before seat allocation never produces an endpoint.
            await Task.WhenAny(endpointReady, joining).WaitAsync(lifetime);
            if (!preview.IsCurrent || !endpointReady.IsCompletedSuccessfully)
            {
                preview.Close();
                return;
            }

            // Fetch while the seat is valid, even if the game later rejects a mod mismatch.
            // Only the preview waits for the join. No preview UI can cover a pending handshake.
            RelayLobbyEndpoint endpoint = await endpointReady;
            preview._players = await preview.FetchAsync(endpoint);
            await joining.WaitAsync(lifetime);
            if (preview.IsCurrent)
            {
                preview.AddButton(endpoint);
            }
        }
        catch (Exception error)
        {
            if (preview?.IsCurrent == true)
            {
                RelayLog.Warn($"跳过本次 Mod 预览：{error.GetType().Name}。");
            }
            preview?.Close();
        }
    }

    private async Task<JsonElement> FetchAsync(RelayLobbyEndpoint endpoint)
    {
        JsonElement response = await RelayApi.PostControlAsync(endpoint.Host, endpoint.Port, new JsonObject
        {
            ["action"] = "lobby_tools",
            ["roomId"] = endpoint.RoomId,
            [endpoint.TokenName] = endpoint.Token,
            ["includeMods"] = true
        }, _lifetime.Token);
        RelayApi.EnsureOk(response);
        if (!response.TryGetProperty("players", out JsonElement players) || players.ValueKind != JsonValueKind.Array)
        {
            throw new InvalidDataException("Missing lobby preview roster.");
        }
        return players;
    }

    private void AddButton(RelayLobbyEndpoint endpoint)
    {
        _button = RelaySettingsUi.MakeButton("lobby.mods");
        _button.Name = "RelayModPreview";
        RelayText.ApplyFont(_button);
        screen.AddChild(_button);
        _button.SetAnchorsAndOffsetsPreset(Control.LayoutPreset.BottomRight);
        _button.OffsetLeft = -250;
        _button.OffsetRight = -38;
        _button.OffsetTop = -99;
        _button.OffsetBottom = -47;
        _button.Pressed += () => _ = OpenAsync(endpoint);
    }

    private async Task OpenAsync(RelayLobbyEndpoint endpoint)
    {
        if (!RelayConfig.ShowModList || !IsCurrent || !screen.IsVisibleInTree() || GodotObject.IsInstanceValid(_modal))
        {
            return;
        }
        try
        {
            JsonObject local = new()
            {
                ["netId"] = localId.ToString(),
                ["name"] = RelayConfig.EffectiveNickname,
                ["mods"] = RelayLobbyTools.BuildLocalManifest()
            };
            _modal = RelayLobbyTools.OpenComparison(content => _rows = content, () =>
            {
                _rows = null;
                _modal = null;
            });
            if (_modal == null || _rows is not { } rows)
            {
                return;
            }

            bool StillOpen() => IsCurrent && ReferenceEquals(_rows, rows) && GodotObject.IsInstanceValid(rows);
            Label? feedback = rows.GetParent().GetParent().GetNodeOrNull<Label>("Feedback");
            string? last = null;
            bool retrying = false;
            while (StillOpen())
            {
                string snapshot = _players.GetRawText();
                if (last != snapshot)
                {
                    Render(rows, snapshot, local);
                    last = snapshot;
                }
                if (_expired)
                {
                    if (GodotObject.IsInstanceValid(feedback))
                    {
                        feedback.Text = RelayText.Get("lobby.preview_snapshot");
                    }
                    return;
                }

                await Task.Delay(1000, _lifetime.Token);
                if (!StillOpen())
                {
                    return;
                }
                try
                {
                    JsonElement players = await FetchAsync(endpoint);
                    if (!StillOpen())
                    {
                        return;
                    }
                    _players = players;
                    if (retrying && GodotObject.IsInstanceValid(feedback))
                    {
                        feedback.Text = string.Empty;
                        retrying = false;
                    }
                }
                catch (RelayServerRejectedException error) when (error.Code is "bad_request" or "room_closed" or "unknown_action")
                {
                    // The original handshake may have failed and released this seat.
                    if (StillOpen())
                    {
                        _expired = true;
                    }
                }
                catch (Exception error) when (error is IOException or HttpRequestException or OperationCanceledException or JsonException)
                {
                    if (StillOpen() && GodotObject.IsInstanceValid(feedback))
                    {
                        retrying = true;
                        feedback.Text = RelayText.Get("lobby.connection_lost");
                    }
                }
            }
        }
        catch (OperationCanceledException) when (_lifetime.IsCancellationRequested)
        {
        }
        catch (Exception error)
        {
            RelayLog.Warn($"停止本次 Mod 预览：{error.GetType().Name}。");
            Close();
        }
    }

    private void Render(VBoxContainer rows, string snapshot, JsonObject local)
    {
        JsonArray roster = JsonNode.Parse(snapshot)!.AsArray();
        for (int index = roster.Count - 1; index >= 0; index--)
        {
            if (roster[index] is JsonObject player &&
                ulong.TryParse(player["netId"]?.ToString(), out ulong id) && id == localId)
            {
                roster.RemoveAt(index);
            }
        }
        roster.Add(local.DeepClone());
        using JsonDocument document = JsonDocument.Parse(roster.ToJsonString(RelayApi.JsonOptions));
        RelayLobbyTools.RenderModDifferences(rows, document.RootElement);
    }

    private void Close()
    {
        if (_lifetime.IsCancellationRequested)
        {
            return;
        }
        if (Previews.TryGetValue(screen, out var current) && ReferenceEquals(current, this))
        {
            Previews.Remove(screen);
        }
        try
        {
            _lifetime.Cancel();
            if (GodotObject.IsInstanceValid(screen))
            {
                screen.SubmenuClosed -= Close;
                screen.TreeExiting -= Close;
            }
            if (GodotObject.IsInstanceValid(_button))
            {
                _button.Hide();
                _button.QueueFree();
            }
            if (GodotObject.IsInstanceValid(_modal))
            {
                NModalContainer.Instance?.ClearIfOpen(_modal);
            }
        }
        catch (Exception error)
        {
            RelayLog.Warn($"清理 Mod 预览失败：{error.GetType().Name}。");
        }
        finally
        {
            _lifetime.Dispose();
        }
    }
}
