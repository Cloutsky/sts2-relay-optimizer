using System.Text.Json;
using Godot;
using HarmonyLib;
using MegaCrit.Sts2.addons.mega_text;
using MegaCrit.Sts2.Core.Helpers;
using MegaCrit.Sts2.Core.Nodes.GodotExtensions;
using MegaCrit.Sts2.Core.Nodes.Screens.MainMenu;
using MegaCrit.Sts2.Core.Nodes.Screens.ScreenContext;

namespace Sts2RelayOptimizer;

internal static class RelayJoinScreen
{
    private static int _joinInProgress;

    [HarmonyPatch(typeof(NJoinFriendScreen), "OnSubmenuOpened")]
    private static class OnSubmenuOpenedPatch
    {
        private static bool Prefix(NJoinFriendScreen __instance)
        {
            if (!RelayConfig.IsUsable)
            {
                return true;
            }

            SetTitle(__instance, "选择服务器上的房间");
            __instance.GetNode<Control>("%LoadingOverlay").Visible = false;
            _ = TaskHelper.RunSafely(ShowRoomsAsync(__instance));
            return false;
        }
    }

    [HarmonyPatch(typeof(NJoinFriendScreen), "ShowFriends")]
    private static class ShowFriendsPatch
    {
        private static bool Prefix(NJoinFriendScreen __instance, ref Task __result)
        {
            if (!RelayConfig.IsUsable)
            {
                return true;
            }
            __result = ShowRoomsAsync(__instance);
            return false;
        }
    }

    private static async Task ShowRoomsAsync(NJoinFriendScreen screen)
    {
        Control buttonContainer = screen.GetNode<Control>("%ButtonContainer");
        Control indicator = screen.GetNode<Control>("%LoadingIndicator");
        MegaLabel noRooms = screen.GetNode<MegaLabel>("%NoFriendsText");
        indicator.Visible = true;
        noRooms.Visible = false;

        foreach (Node child in buttonContainer.GetChildren())
        {
            child.QueueFree();
        }

        IReadOnlyList<RelayRoomInfo> rooms;
        try
        {
            rooms = await RelayApi.ListRoomsAsync(
                RelayConfig.ServerHost,
                RelayConfig.ServerPort,
                CancellationToken.None);
            rooms = await ResolveSavedSlotNamesAsync(rooms, CancellationToken.None);
            rooms = RelayRoomCatalog.Replace(rooms);
        }
        catch (Exception error)
        {
            RelayLog.Warn($"读取中转房间失败：{error.Message}");
            rooms = Array.Empty<RelayRoomInfo>();
            noRooms.SetTextAutoSize(
                $"无法连接联机优化服务器\n{RelayApi.DescribeConnectionError(error, RelayConfig.ServerHost, RelayConfig.ServerPort)}");
        }

        if (!GodotObject.IsInstanceValid(screen) || !screen.IsInsideTree())
        {
            return;
        }

        foreach (RelayRoomInfo room in rooms)
        {
            if (!RelayRoomCatalog.TryGetDisplayId(room.RoomId, out ulong displayId))
            {
                continue;
            }

            NJoinFriendButton button = NJoinFriendButton.Create(displayId);
            buttonContainer.AddChild(button);
            button.Connect(
                NClickableControl.SignalName.Released,
                Callable.From<NButton>(_ => BeginJoin(screen, room)));
        }

        indicator.Visible = false;
        noRooms.Visible = buttonContainer.GetChildCount() == 0 && rooms.Count == 0;
        if (!noRooms.Visible && buttonContainer.GetChildCount() == 0)
        {
            noRooms.SetTextAutoSize("当前服务器没有可加入房间");
            noRooms.Visible = true;
        }
        ActiveScreenContext.Instance.Update();
        if (buttonContainer.GetChildCount() > 0 &&
            buttonContainer.GetChild(0) is Control first)
        {
            first.TryGrabFocus();
        }
    }

    private static void BeginJoin(NJoinFriendScreen screen, RelayRoomInfo room)
    {
        if (Interlocked.CompareExchange(ref _joinInProgress, 1, 0) != 0)
        {
            return;
        }
        _ = JoinAsync(screen, room);
    }

    private static async Task JoinAsync(NJoinFriendScreen screen, RelayRoomInfo room)
    {
        try
        {
            RefreshNames(room.Players);
            ulong? selectedNetId = ResolveJoinNetId(room);
            if (!selectedNetId.HasValue)
            {
                return;
            }
            ulong netId = selectedNetId.Value;
            string localName = RelaySteamNames.LocalNickname ??
                RelayConfig.EffectiveNickname;
            RelayNameDirectory.Register(netId, localName);
            string? rejoinToken =
                room.Rejoinable &&
                RelayRejoinStore.TryGet(
                    RelayConfig.ServerHost,
                    RelayConfig.ServerPort,
                    room.RoomId,
                    out RelayRejoinClaim claim)
                    ? claim.RejoinToken
                    : null;
            RelayClientInitializer initializer = new(
                room,
                netId,
                localName,
                rejoinToken);
            await screen.JoinGameAsync(initializer);
        }
        catch (Exception error)
        {
            RelayLog.Error($"加入中转房间失败：{error}");
        }
        finally
        {
            Interlocked.Exchange(ref _joinInProgress, 0);
        }
    }

    private static ulong? ResolveJoinNetId(RelayRoomInfo room)
    {
        if (room.Rejoinable &&
            RelayRejoinStore.TryGet(
                RelayConfig.ServerHost,
                RelayConfig.ServerPort,
                room.RoomId,
                out RelayRejoinClaim rejoinClaim))
        {
            return rejoinClaim.NetId;
        }

        if (room.SavedSlots.Count == 0)
        {
            return RelayConfig.GetOrCreateClientNetId();
        }

        IReadOnlyList<RelaySavedSlot> candidates = room.SavedSlots
            .Where(slot => !slot.IsHost)
            .ToList();
        if (candidates.Count == 0)
        {
            RelayUi.ShowMessage("无法接替存档", "该多人存档只有房主槽位，没有可供加入的玩家槽位。");
            return null;
        }

        ulong localSteamId = 0;
        try
        {
            if (MegaCrit.Sts2.Core.Platform.Steam.SteamInitializer.Initialized)
            {
                localSteamId = MegaCrit.Sts2.Core.Platform.PlatformUtil.GetLocalPlayerId(
                    MegaCrit.Sts2.Core.Platform.PlatformType.Steam);
            }
        }
        catch
        {
        }

        if (localSteamId > 1)
        {
            RelaySavedSlot? idMatch = candidates.FirstOrDefault(slot => slot.NetId == localSteamId);
            if (idMatch != null)
            {
                return idMatch.NetId;
            }
        }

        string nickname = RelaySteamNames.LocalNickname ??
            RelayConfig.EffectiveNickname;
        List<RelaySavedSlot> nameMatches = candidates
            .Where(slot => string.Equals(slot.Name, nickname, StringComparison.OrdinalIgnoreCase))
            .ToList();
        if (nameMatches.Count == 1)
        {
            return nameMatches[0].NetId;
        }
        if (nameMatches.Count > 1)
        {
            RelayUi.ShowMessage(
                "同名玩家冲突",
                $"存档中有 {nameMatches.Count} 个玩家都叫“{nickname}”。为避免接管错误角色，当前不会自动加入。");
            return null;
        }

        string available = string.Join(
            "\n",
            candidates.Select(slot => $"· {slot.Name}（{slot.Character}）"));
        RelayUi.ShowMessage(
            "没有匹配的存档槽位",
            $"当前昵称“{nickname}”没有对应的存档槽位。存档中的玩家：\n{available}");
        return null;
    }

    private static async Task<IReadOnlyList<RelayRoomInfo>> ResolveSavedSlotNamesAsync(
        IReadOnlyList<RelayRoomInfo> rooms,
        CancellationToken cancellationToken)
    {
        IReadOnlyDictionary<ulong, string> names = await RelaySteamNames.ResolveAsync(
            rooms.SelectMany(room => room.SavedSlots).Select(slot => slot.NetId),
            cancellationToken);
        if (names.Count == 0)
        {
            return rooms;
        }

        return rooms.Select(room => room with
        {
            Players = room.Players
                .Select(player => names.TryGetValue(player.NetId, out string? name)
                    ? player with { Name = name }
                    : player)
                .ToList(),
            SavedSlots = room.SavedSlots
                .Select(slot => names.TryGetValue(slot.NetId, out string? name)
                    ? slot with { Name = name }
                    : slot)
                .ToList()
        }).ToList();
    }

    private static void RefreshNames(IEnumerable<RelayPlayerInfo> players)
    {
        foreach (RelayPlayerInfo player in players)
        {
            RelayNameDirectory.Register(player.NetId, player.Name);
        }
    }

    private static void SetTitle(Node screen, string text)
    {
        if (screen.GetNodeOrNull<MegaLabel>("TitleLabel") is { } title)
        {
            title.SetTextAutoSize(text);
        }
    }
}

