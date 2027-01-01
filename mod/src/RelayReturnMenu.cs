using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Text.Json.Nodes;
using Godot;
using HarmonyLib;
using MegaCrit.Sts2.addons.mega_text;
using MegaCrit.Sts2.Core.Helpers;
using MegaCrit.Sts2.Core.Entities.Multiplayer;
using MegaCrit.Sts2.Core.Localization;
using MegaCrit.Sts2.Core.Multiplayer;
using MegaCrit.Sts2.Core.Multiplayer.Game;
using MegaCrit.Sts2.Core.Multiplayer.Game.Lobby;
using MegaCrit.Sts2.Core.Nodes.CommonUi;
using MegaCrit.Sts2.Core.Nodes.GodotExtensions;
using MegaCrit.Sts2.Core.Nodes.Multiplayer;
using MegaCrit.Sts2.Core.Nodes.Screens.MainMenu;
using MegaCrit.Sts2.Core.Runs;
using MegaCrit.Sts2.Core.Saves;

namespace Sts2RelayOptimizer;

internal static class RelayReturnMenu
{
    private static readonly ConditionalWeakTable<NMultiplayerSubmenu, NSubmenuButton> Buttons = new();

    [HarmonyPatch(typeof(NMultiplayerSubmenu), nameof(NMultiplayerSubmenu._Ready))]
    private static class AddButtonPatch
    {
        private static void Postfix(NMultiplayerSubmenu __instance)
        {
            NSubmenuButton source = __instance.GetNode<NSubmenuButton>("ButtonContainer/LoadButton");
            NSubmenuButton join = __instance.GetNode<NSubmenuButton>("ButtonContainer/JoinButton");
            NSubmenuButton button = CloneCard(source, "RelayReturnButton", join);
            Node parent = source.GetParent();
            parent.AddChild(button);
            parent.MoveChild(button, 0);
            button.SetLocalization("MP_LOAD");
            button.SetIcon("load");
            button.Connect(NClickableControl.SignalName.Released,
                Callable.From<NButton>(_ => Open(__instance, button)));
            Buttons.Add(__instance, button);
            Refresh(__instance);
        }
    }

    internal static NSubmenuButton CloneCard(NSubmenuButton source, string name, NSubmenuButton? colorSource = null)
    {
        NSubmenuButton button = (NSubmenuButton)source.Duplicate(
            (int)(Node.DuplicateFlags.Scripts | Node.DuplicateFlags.UseInstantiation));
        button.Name = name;
        button.Hide();
        foreach (string path in new[] { "%SubmenuPortrait", "%Title", "%Description" })
        {
            Node child = button.GetNode<Node>(source.GetPathTo(source.GetNode<Node>(path)));
            child.Owner = button;
            child.UniqueNameInOwner = true;
        }
        Control background = button.GetNode<Control>("BgPanel");
        if ((colorSource ?? source).GetNode<Control>("BgPanel").Material is { } material)
        {
            background.Material = (Material)material.Duplicate();
        }
        return button;
    }

    [HarmonyPatch(typeof(NMultiplayerSubmenu), "OnSubmenuShown")]
    private static class RefreshPatch
    {
        private static void Postfix(NMultiplayerSubmenu __instance)
        {
            Refresh(__instance);
            _ = TaskHelper.RunSafely(RelayReturnStore.FlushFinishedAsync());
        }
    }

    [HarmonyPatch(typeof(NMultiplayerSubmenu), "InitialFocusedControl", MethodType.Getter)]
    private static class FocusPatch
    {
        private static void Postfix(NMultiplayerSubmenu __instance, ref Control __result)
        {
            if (Buttons.TryGetValue(__instance, out NSubmenuButton? button) && button.Visible)
            {
                __result = button;
            }
        }
    }

    internal static void Refresh(NMultiplayerSubmenu screen)
    {
        if (!Buttons.TryGetValue(screen, out NSubmenuButton? button))
        {
            return;
        }
        button.Visible = RelayConfig.MultipleSaves(SaveManager.Instance.CurrentProfileId) &&
            RelayConfig.Enabled && RelayReturnStore.GetGuest() != null;
        if (AccessTools.Field(typeof(NSubmenuButton), "_title")?.GetValue(button) is MegaLabel title)
        {
            title.SetTextAutoSize(RelayText.Get("return.title"));
            RelayText.ApplyFont(title);
        }
        if (AccessTools.Field(typeof(NSubmenuButton), "_description")?.GetValue(button)
            is MegaRichTextLabel description)
        {
            description.Text = RelayText.Get("return.description");
        }
        if (button.Visible && RelayReturnStore.GetGuest() is { } record)
        {
            _ = TaskHelper.RunSafely(CheckEndedAsync(screen, button, record));
        }
    }

    private static async Task CheckEndedAsync(
        NMultiplayerSubmenu screen, NSubmenuButton button, RelayGuestReturn record)
    {
        try
        {
            JsonElement response = await QueryAsync(record, null, CancellationToken.None);
            if (RelayApi.ReadString(response, "status") is "ended" or "disabled")
            {
                Forget(screen, button, record);
            }
        }
        catch (Exception error)
        {
            RelayLog.Info($"暂时无法检查返回房间：{error.GetType().Name}");
        }
    }

    private static void Forget(NMultiplayerSubmenu screen, NSubmenuButton button, RelayGuestReturn record)
    {
        if (RelayReturnStore.GetGuest() != record)
        {
            return;
        }
        RelayReturnStore.ForgetGuest(record.RoomId);
        if (GodotObject.IsInstanceValid(button))
        {
            button.Hide();
        }
        if (GodotObject.IsInstanceValid(screen) && screen.IsVisibleInTree())
        {
            MegaCrit.Sts2.Core.Nodes.Screens.ScreenContext.ActiveScreenContext.Instance.FocusOnDefaultControl();
        }
    }

    private static void Open(NMultiplayerSubmenu screen, NSubmenuButton button)
    {
        if (!RelayConfig.MultipleSaves(SaveManager.Instance.CurrentProfileId) ||
            !RelayConfig.Enabled || RelayReturnStore.GetGuest() is not { } record ||
            NModalContainer.Instance is not { OpenModal: null } container ||
            NGenericPopup.Create() is not { } popup)
        {
            return;
        }
        container.Add(popup);
        NVerticalPopup panel = popup.GetNode<NVerticalPopup>("VerticalPopup");
        string hostName = record.HostName.Replace("[", "［", StringComparison.Ordinal)
            .Replace("]", "］", StringComparison.Ordinal);
        string waiting = RelayText.Get("return.waiting", hostName);
        string? displayedStatus = null;
        void SetStatus(string key)
        {
            if (key == displayedStatus || !GodotObject.IsInstanceValid(panel) ||
                !ReferenceEquals(container.OpenModal, popup))
            {
                return;
            }
            displayedStatus = key;
            string detail = RelayText.Get(key);
            panel.SetText(RelayText.Get("return.title"),
                string.IsNullOrEmpty(key) || detail == key ? waiting : waiting + "\n" + detail);
        }
        SetStatus(string.Empty);
        CancellationTokenSource cancellation = new();
        void Exit(NButton _) => cancellation.Cancel();
        panel.InitNoButton(new LocString("main_menu_ui", "GENERIC_POPUP.cancel"), Exit);
        panel.InitYesButton(new LocString("main_menu_ui", "GENERIC_POPUP.confirm"), _ =>
        {
            cancellation.Cancel();
            Forget(screen, button, record);
        });
        panel.NoButton.SetText(RelayText.Get("return.exit"));
        panel.YesButton.SetText(RelayText.Get("return.forget"));
        RelayText.ApplyFonts(panel);
        bool committed = false;
        void Commit()
        {
            committed = true;
            container.ClearIfOpen(popup);
        }
        popup.TreeExiting += () =>
        {
            if (!committed && !cancellation.IsCancellationRequested)
            {
                cancellation.Cancel();
            }
        };
        _ = TaskHelper.RunSafely(WaitAsync(screen, button, record, cancellation, Commit, SetStatus));
    }

    private static async Task WaitAsync(NMultiplayerSubmenu screen, NSubmenuButton button,
        RelayGuestReturn record, CancellationTokenSource cancellation, Action commit, Action<string> setStatus)
    {
        using (cancellation)
        {
            CancellationToken token = cancellation.Token;
            try
            {
                while (RelayReturnStore.GetGuest() == record && GodotObject.IsInstanceValid(screen))
                {
                    RelayRejoinStore.TryGet(record.Host, record.Port, record.RoomId, out RelayRejoinClaim claim);
                    JsonElement response = default;
                    try
                    {
                        response = await QueryAsync(record, claim?.RejoinToken, token);
                    }
                    catch (Exception error) when (error is IOException or HttpRequestException or OperationCanceledException)
                    {
                        token.ThrowIfCancellationRequested();
                        setStatus(error is RelayServerRejectedException { Code: "unknown_action" }
                            ? "return.state.server_version" : "return.state.server_offline");
                    }
                    token.ThrowIfCancellationRequested();
                    if (response.ValueKind == JsonValueKind.Object)
                    {
                        string status = RelayApi.ReadString(response, "status");
                        if (status is "ended" or "disabled")
                        {
                            Forget(screen, button, record);
                            commit();
                            if (status == "ended")
                            {
                                RelayUi.ShowMessage(RelayText.Get("return.title"), RelayText.Get("return.state.ended"));
                            }
                            return;
                        }
                        string reason = RelayApi.ReadString(response, "reason");
                        setStatus(reason.StartsWith("recovery.", StringComparison.Ordinal)
                            ? reason == "recovery.unsupported_room" ? "return.state.unsupported" : reason
                            : "return.state." + reason);
                        if (status is "loaded" or "running" && response.TryGetProperty("room", out JsonElement data) &&
                            long.TryParse(RelayApi.ReadString(response, "startTime"), out long startTime))
                        {
                            RelayRoomInfo room = RelayApi.ParseRoom(data);
                            bool eligible = room.RoomId == record.RoomId && (status == "loaded"
                                ? room.SavedSlots.Any(slot => !slot.IsHost && slot.NetId == record.NetId)
                                : RelayConfig.ReconnectEnabled && claim?.NetId == record.NetId &&
                                  room.Players.Any(player => player.NetId == record.NetId));
                            if (eligible && GodotObject.IsInstanceValid(screen) && screen.IsVisibleInTree())
                            {
                                setStatus(status == "loaded" ? "return.state.joining_save" : "return.state.syncing");
                                RelayClientInitializer initializer = new(room, record.NetId,
                                    RelayConfig.EffectiveNickname,
                                    status == "running" ? claim!.RejoinToken : null, record);
                                NetError rejection = NetError.None;
                                if (await RelayRunningJoin.JoinAsync(screen, initializer,
                                    token, startTime, commit, error => rejection = error))
                                {
                                    return;
                                }
                                token.ThrowIfCancellationRequested();
                                string? blocked = rejection switch
                                {
                                    NetError.VersionMismatch => "return.state.game_version",
                                    NetError.ModMismatch => "return.state.mod_mismatch",
                                    NetError.NotInSaveGame => "return.state.save_roster",
                                    _ => null
                                };
                                if (blocked != null)
                                {
                                    setStatus(blocked);
                                    await Task.Delay(Timeout.InfiniteTimeSpan, token);
                                }
                                setStatus("return.state.retry");
                            }
                            else if (status == "running" && !RelayConfig.ReconnectEnabled)
                            {
                                setStatus("return.state.reconnect_local");
                            }
                        }
                    }
                    await Task.Delay(TimeSpan.FromSeconds(2), token);
                }
                if (!token.IsCancellationRequested)
                {
                    commit();
                }
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested)
            {
            }
        }
    }

    internal static Task<JsonElement> QueryAsync(
        RelayGuestReturn record, string? ticket, CancellationToken token) =>
        RelayApi.PostControlAsync(record.Host, record.Port, new JsonObject
        {
            ["action"] = "return_room_status",
            ["protocol"] = RelayBuildInfo.ProtocolVersion,
            ["modVersion"] = RelayBuildInfo.ModVersion,
            ["roomId"] = record.RoomId,
            ["netId"] = record.NetId.ToString(),
            ["returnKey"] = record.Key,
            ["rejoinToken"] = ticket
        }, token);
}

internal static class RelayReturnPatches
{
    [HarmonyPatch(typeof(RunManager), "InitializeShared")]
    private static class StartedPatch
    {
        private static void Postfix(RunManager __instance, INetGameService netService, long startTime)
        {
            if (netService is NetClientGameService { NetClient: WebSocketNetClient client })
            {
                client.Runtime.RememberRun();
            }
            else if (RelayHostRuntime.Active is { } host && ReferenceEquals(host.NetService, netService) &&
                     __instance.DebugOnlyGetState() is { } state)
            {
                host.RegisterReturnRun(startTime, state.Players.Select(player => player.NetId));
            }
        }
    }

    [HarmonyPatch]
    private static class EndedPatch
    {
        private static IEnumerable<System.Reflection.MethodBase> TargetMethods()
        {
            yield return AccessTools.Method(typeof(RunManager), nameof(RunManager.OnEnded));
            yield return AccessTools.Method(typeof(RunManager),
                $"{typeof(IRunLobbyListener).FullName}.RunAbandoned");
        }

        private static void Prefix(RunManager __instance)
        {
            if (__instance.NetService is NetClientGameService { NetClient: WebSocketNetClient client })
            {
                client.Runtime.EndReturnRun();
            }
            else if (RelayHostRuntime.Active is { } host && ReferenceEquals(host.NetService, __instance.NetService))
            {
                host.FinishReturnRun();
            }
        }
    }

    [HarmonyPatch(typeof(LoadRunLobby), nameof(LoadRunLobby.AddLocalHostPlayer))]
    private static class LoadLobbyReadyPatch
    {
        private static void Postfix(LoadRunLobby __instance)
        {
            RelayReturnStore.ForgetGuest();
            if (RelayHostRuntime.Active is { } host && ReferenceEquals(host.NetService, __instance.NetService))
            {
                host.ReturnLobbyReady();
            }
        }
    }

    [HarmonyPatch(typeof(NetHostGameService), nameof(NetHostGameService.StartENetHost))]
    private static class EnetHostPatch
    {
        private static void Postfix(NetHostGameService __instance)
        {
            if (__instance.IsConnected)
            {
                RelayReturnStore.ForgetGuest();
            }
        }
    }

    [HarmonyPatch(typeof(JoinFlow), nameof(JoinFlow.Begin))]
    private static class JoinFlowPatch
    {
        private static void Postfix(JoinFlow __instance, ref Task<JoinResult> __result) =>
            __result = ForgetPreviousAsync(__instance, __result);

        private static async Task<JoinResult> ForgetPreviousAsync(JoinFlow flow, Task<JoinResult> pending)
        {
            JoinResult result = await pending;
            // A restored Steam run has already opened. Skip the native RunInProgress popup/disconnect.
            if (RelayRunningJoin.ConsumeRestored(flow)) result.sessionState = null;
            if (RelayReturnStore.GetGuest() is { } record &&
                (flow.NetService is not NetClientGameService { NetClient: WebSocketNetClient client } ||
                 client.Runtime.RoomId != record.RoomId))
            {
                RelayReturnStore.ForgetGuest(record.RoomId);
            }
            return result;
        }
    }
}
