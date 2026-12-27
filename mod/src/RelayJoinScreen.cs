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
    [HarmonyPatch(typeof(NJoinFriendScreen), "OnSubmenuOpened")]
    private static class OnSubmenuOpenedPatch
    {
        private static bool Prefix(NJoinFriendScreen __instance)
        {
            SetTitle(
                __instance,
                ResolveTitle(RelayConfig.IsUsable));
            if (!RelayConfig.IsUsable)
            {
                return true;
            }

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
            // The directory only lists rooms that can be joined right now.
            // An offline host can hide a room while its rejoin ticket is still valid.
            rooms = await ResolveSavedSlotNamesAsync(rooms, CancellationToken.None);
            rooms = RelayRoomCatalog.Replace(rooms);
        }
        catch (Exception error)
        {
            RelayLog.Warn($"读取中转房间失败：{error.Message}");
            rooms = Array.Empty<RelayRoomInfo>();
            noRooms.SetTextAutoSize(
                RelayText.Get(
                    "join.connection_failed",
                    RelayApi.DescribeConnectionError(
                        error,
                        RelayConfig.ServerHost,
                        RelayConfig.ServerPort)));
            RelayText.ApplyFont(noRooms);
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
            noRooms.SetTextAutoSize(RelayText.Get("join.no_rooms"));
            RelayText.ApplyFont(noRooms);
            noRooms.Visible = true;
        }
        ActiveScreenContext.Instance.Update();
        if (buttonContainer.GetChildCount() > 0 &&
            buttonContainer.GetChild(0) is Control first)
        {
            first.TryGrabFocus();
        }
    }

    private static void BeginJoin(NJoinFriendScreen screen, RelayRoomInfo room) =>
        _ = TaskHelper.RunSafely(JoinAsync(screen, room));

    private static async Task JoinAsync(NJoinFriendScreen screen, RelayRoomInfo room)
    {
        if (RelayRunningJoin.IsJoining(screen))
        {
            RelayLog.Info("当前房间列表已有加入操作，忽略重复点击。");
            return;
        }
        try
        {
            RelayLog.Info($"点击中转房间：读档={room.SavedSlots.Count > 0}，已开局={room.Started}。");
            ulong? selectedNetId = ResolveJoinNetId(room);
            if (!selectedNetId.HasValue)
            {
                return;
            }
            ulong netId = selectedNetId.Value;
            string localName = RelayConfig.EffectiveNickname;
            string? rejoinToken =
                room.ReconnectEnabled &&
                RelayConfig.ReconnectEnabled &&
                room.Rejoinable &&
                RelayRejoinStore.TryGet(
                    RelayConfig.ServerHost,
                    RelayConfig.ServerPort,
                    room.RoomId,
                    out RelayRejoinClaim claim)
                    ? claim.RejoinToken
                    : null;
            RelayClientInitializer initializer = new(room, netId, localName, rejoinToken);
            Task joining = screen.JoinGameAsync(initializer);
            _ = RelayModPreview.ObserveAsync(screen, joining, room.Started ? null : initializer.EndpointReady, netId);
            await joining;
        }
        catch (Exception error)
        {
            RelayLog.Error($"加入中转房间失败：{error}");
            if (GodotObject.IsInstanceValid(screen) && screen.IsVisibleInTree())
            {
                RelayUi.ShowMessage(RelayText.Get("join.failed.title"), RelayText.Get("join.failed.body"));
            }
        }
    }

    private static ulong? ResolveJoinNetId(RelayRoomInfo room)
    {
        if (room.ReconnectEnabled &&
            RelayConfig.ReconnectEnabled &&
            room.Rejoinable &&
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
            return RelaySaveIdentity.GetLocalSteamPlayerId() ?? RelayConfig.GetOrCreateClientNetId();
        }

        IReadOnlyList<RelaySavedSlot> candidates = room.SavedSlots
            .Where(slot => !slot.IsHost)
            .ToList();
        if (candidates.Count == 0)
        {
            RelayUi.ShowMessage(
                RelayText.Get("save.only_host.title"),
                RelayText.Get("save.only_host.body"));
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

        if (RelayConfig.TryGetClientNetId(out ulong relayId) &&
            candidates.Any(slot => slot.NetId == relayId))
        {
            return relayId;
        }

        string nickname = RelayConfig.EffectiveNickname;
        List<RelaySavedSlot> nameMatches = candidates
            .Where(slot => string.Equals(slot.Name, nickname, StringComparison.OrdinalIgnoreCase))
            .ToList();
        if (nameMatches.Count == 0 && RelaySteamNames.LocalNickname is { } steamName)
        {
            nameMatches = candidates
                .Where(slot => string.Equals(slot.Name, steamName, StringComparison.OrdinalIgnoreCase))
                .ToList();
            if (nameMatches.Count > 0)
            {
                nickname = steamName;
            }
        }
        if (nameMatches.Count == 1)
        {
            return nameMatches[0].NetId;
        }
        if (nameMatches.Count > 1)
        {
            RelayUi.ShowMessage(
                RelayText.Get("save.duplicate.title"),
                RelayText.Get(
                    "save.duplicate.body",
                    nameMatches.Count,
                    nickname));
            return null;
        }

        string available = string.Join(
            "\n",
            candidates.Select(slot => $"· {slot.Name}（{slot.Character}）"));
        RelayUi.ShowMessage(
            RelayText.Get("save.no_match.title"),
            RelayText.Get("save.no_match.body", nickname, available));
        return null;
    }

    private static async Task<IReadOnlyList<RelayRoomInfo>> ResolveSavedSlotNamesAsync(
        IReadOnlyList<RelayRoomInfo> rooms,
        CancellationToken cancellationToken)
    {
        IReadOnlyDictionary<ulong, string> names = await RelaySteamNames.ResolveAsync(
            rooms.SelectMany(room => room.SavedSlots)
                .Where(slot => RelaySaveSlots.IsMissingPlayerName(slot.Name, slot.NetId))
                .Select(slot => slot.NetId),
            cancellationToken);
        if (names.Count == 0)
        {
            return rooms;
        }

        return rooms.Select(room => room with
        {
            SavedSlots = room.SavedSlots
                .Select(slot => RelaySaveSlots.IsMissingPlayerName(slot.Name, slot.NetId) &&
                                names.TryGetValue(slot.NetId, out string? name)
                    ? slot with { Name = name }
                    : slot)
                .ToList()
        }).ToList();
    }


    private static void SetTitle(Node screen, string text)
    {
        if (screen.GetNodeOrNull<MegaLabel>("TitleLabel") is { } title)
        {
            title.SetTextAutoSize(text);
            RelayText.ApplyFont(title);
        }
    }

    internal static string ResolveTitle(bool relayEnabled) =>
        ResolveTitleForLanguage(
            relayEnabled,
            MegaCrit.Sts2.Core.Localization.LocManager.Instance?.Language);

    internal static string ResolveTitleForLanguage(
        bool relayEnabled,
        string? language)
    {
        if (relayEnabled)
        {
            return RelayText.GetForLanguage(
                language,
                "join.title.server");
        }
        return RelayText.GetForLanguage(
            language,
            "join.title.vanilla");
    }
}

