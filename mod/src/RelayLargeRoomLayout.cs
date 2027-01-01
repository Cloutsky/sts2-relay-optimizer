using Godot;
using HarmonyLib;
using MegaCrit.Sts2.Core.Multiplayer.Game.Lobby;
using MegaCrit.Sts2.Core.Nodes.Multiplayer;
using MegaCrit.Sts2.Core.Nodes.Rooms;
using MegaCrit.Sts2.Core.Nodes.Screens.TreasureRoomRelic;
using MegaCrit.Sts2.Core.Runs;

namespace Sts2RelayOptimizer;

internal static class RelayLargeRoomLayout
{
    private static bool InLargeRun => RelayLargeRooms.IsActive(RunManager.Instance.NetService);

    private const string OriginalScale = "relay_original_lobby_scale";

    // Menus can reuse the same list after leaving a large room.
    private static void FitLobby(Control list, int count)
    {
        if (count > 5)
        {
            if (!list.HasMeta(OriginalScale))
                list.SetMeta(OriginalScale, list.Scale);
            list.Scale = list.GetMeta(OriginalScale).AsVector2() * (5f / count);
        }
        else if (list.HasMeta(OriginalScale))
        {
            list.Scale = list.GetMeta(OriginalScale).AsVector2();
            list.RemoveMeta(OriginalScale);
        }
    }

    [HarmonyPatch(typeof(NRemoteLobbyPlayerContainer), "RefreshSoloLabelVisibility")]
    private static class LobbyList
    {
        private static void Postfix(StartRunLobby? ____lobby, Container ____container)
        {
            FitLobby(____container, ____lobby != null && RelayLargeRooms.IsActive(____lobby.NetService)
                ? ____lobby.Players.Count : 0);
        }
    }

    [HarmonyPatch(typeof(NRemoteLoadLobbyPlayerContainer), nameof(NRemoteLoadLobbyPlayerContainer.Initialize))]
    private static class SavedList
    {
        private static void Postfix(LoadRunLobby runLobby, Control ____container)
        {
            FitLobby(____container, RelayLargeRooms.IsActive(runLobby.NetService) ? runLobby.Run.Players.Count : 0);
        }
    }

    [HarmonyPatch(typeof(NMultiplayerPlayerStateContainer), nameof(NMultiplayerPlayerStateContainer.Initialize))]
    private static class PlayerList
    {
        private static void Postfix(NMultiplayerPlayerStateContainer __instance, RunState runState)
        {
            if (runState.Players.Count > 4 && InLargeRun)
                __instance.Scale = Vector2.One * Math.Min(1f, 6f / runState.Players.Count);
        }
    }

    [HarmonyPatch(typeof(NRestSiteRoom), nameof(NRestSiteRoom._Ready))]
    private static class Campfire
    {
        private static void Prefix(NRestSiteRoom __instance, IRunState ____runState, List<Control> ____characterContainers)
        {
            int count = ____runState.Players.Count;
            if (count <= 4 || !InLargeRun || ____characterContainers.Count != 0)
                return;

            // The native loop appends four fixed anchors before indexing this list.
            // Reserve the extra anchors up front, keeping native character setup and input.
            Control background = __instance.GetNode<Control>("BgContainer");
            for (int i = 0; i < count - 4; i++)
            {
                Control seat = new() { MouseFilter = Control.MouseFilterEnum.Ignore };
                background.AddChild(seat);
                ____characterContainers.Add(seat);
            }
        }

        private static void Postfix(List<Control> ____characterContainers)
        {
            int count = ____characterContainers.Count;
            if (count <= 4 || !InLargeRun)
                return;
            int pairs = (count + 1) / 2;
            int columns = (pairs + 1) / 2;
            float scale = Math.Min(0.78f, 2.25f / columns);
            for (int i = 0; i < count; i++)
            {
                int row = i / (2 * columns);
                int column = i / 2 % columns;
                float distance = 185f + (column + row * 0.32f) * (630f / columns);
                Control seat = ____characterContainers[i];
                seat.Scale = Vector2.One * scale;
                seat.Position = new Vector2(960f + (i % 2 == 0 ? -distance : distance), 430f + row * 145f);
            }
        }
    }

    [HarmonyPatch(typeof(NTreasureRoomRelicCollection), nameof(NTreasureRoomRelicCollection.InitializeRelics))]
    private static class TreasureGrid
    {
        private static void Prefix(Control ____relicContainer, List<Control> ____holderLayouts)
        {
            if (!InLargeRun)
                return;
            int count = RunManager.Instance.TreasureRoomRelicSynchronizer.CurrentRelics?.Count ?? 0;
            if (count <= ____holderLayouts.Count)
                return;

            // The game selects layout[count - 1] and assigns ownership, votes and focus
            // to its direct children in order. Only supply the missing scene nodes.
            var template = ____holderLayouts[0].GetChildren().OfType<NTreasureRoomRelicHolder>().First();
            while (____holderLayouts.Count < count)
            {
                Control layout = new() { Visible = false, MouseFilter = Control.MouseFilterEnum.Ignore };
                ____relicContainer.AddChild(layout);
                layout.SetAnchorsAndOffsetsPreset(Control.LayoutPreset.FullRect);
                ____holderLayouts.Add(layout);
            }
            Control grid = ____holderLayouts[count - 1];
            int columns = Math.Min(count, count <= 12 ? 6 : 8);
            int rows = (count + columns - 1) / columns;
            float spacing = Math.Min(208f, 1420f / columns);
            for (int i = 0; i < count; i++)
            {
                int row = i / columns;
                int width = Math.Min(columns, count - row * columns);
                var holder = (NTreasureRoomRelicHolder)template.Duplicate();
                grid.AddChild(holder);
                holder.SetAnchorsPreset(Control.LayoutPreset.Center);
                holder.Scale = Vector2.One * Math.Min(1f, spacing / 200f);
                Vector2 offset = new((i % columns - (width - 1) / 2f) * spacing,
                    (row - (rows - 1) / 2f) * 215f);
                holder.Position = grid.Size * 0.5f + offset - holder.Size * 0.5f;
            }
        }
    }
}
