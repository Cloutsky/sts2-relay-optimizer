using System.Globalization;
using System.Runtime.CompilerServices;
using Godot;
using HarmonyLib;
using MegaCrit.Sts2.addons.mega_text;
using MegaCrit.Sts2.Core.Helpers;
using MegaCrit.Sts2.Core.Models;
using MegaCrit.Sts2.Core.Nodes.CommonUi;
using MegaCrit.Sts2.Core.Nodes.GodotExtensions;
using MegaCrit.Sts2.Core.Nodes.Screens.MainMenu;
using MegaCrit.Sts2.Core.Platform;
using MegaCrit.Sts2.Core.Saves;

namespace Sts2RelayOptimizer;

internal static class RelayMultiplayerHistoryMenu
{
    private sealed class MenuState
    {
        public required NSubmenuButton NewRun { get; init; }
        public required NJoinFriendButton History { get; init; }
        public bool Busy { get; set; }
    }

    private static readonly ConditionalWeakTable<NMultiplayerSubmenu, MenuState> Menus = new();

    [HarmonyPatch(typeof(NMultiplayerSubmenu), nameof(NMultiplayerSubmenu._Ready))]
    private static class MenuReadyPatch
    {
        private static void Postfix(NMultiplayerSubmenu __instance)
        {
            NSubmenuButton abandon = __instance.GetNode<NSubmenuButton>("ButtonContainer/AbandonButton");
            NSubmenuButton host = __instance.GetNode<NSubmenuButton>("ButtonContainer/HostButton");
            NSubmenuButton newRun = RelayReturnMenu.CloneCard(host, "RelayNewMultiplayerRun");
            Node parent = abandon.GetParent();
            parent.AddChild(newRun);
            newRun.SetLocalization("HOST");
            newRun.SetIcon("host");
            parent.MoveChild(newRun, abandon.GetIndex() + 1);
            NJoinFriendButton history = AddHistoryButton(__instance);
            MenuState state = new() { NewRun = newRun, History = history };
            Menus.Add(__instance, state);
            newRun.Connect(NClickableControl.SignalName.Released, Callable.From<NButton>(button =>
            {
                if (newRun.IsVisibleInTree() && RelayConfig.MultipleSaves(SaveManager.Instance.CurrentProfileId))
                    AccessTools.Method(typeof(NMultiplayerSubmenu), "OnHostPressed").Invoke(__instance, [button]);
            }));
            history.Connect(NClickableControl.SignalName.Released, Callable.From<NButton>(_ =>
                ShowHistory(__instance, state)));
            Refresh(__instance);
        }
    }

    [HarmonyPatch(typeof(NMultiplayerSubmenu), "UpdateButtons")]
    private static class UpdateCardsPatch
    {
        private static void Postfix(NMultiplayerSubmenu __instance) => Refresh(__instance);
    }

    [HarmonyPatch(typeof(NMultiplayerSubmenu), "OnSubmenuShown")]
    private static class MenuShownPatch
    {
        private static void Postfix(NMultiplayerSubmenu __instance)
            => _ = TaskHelper.RunSafely(RefreshSlotAsync(__instance));

        private static async Task RefreshSlotAsync(NMultiplayerSubmenu screen)
        {
            try
            {
                await RelayMultiplayerArchive.MigrateCurrentSlotAsync();
                RelayMultiplayerArchive.PromoteLatestIfEmpty();
                if (GodotObject.IsInstanceValid(screen))
                {
                    AccessTools.Method(typeof(NMultiplayerSubmenu), "UpdateButtons").Invoke(screen, null);
                }
            }
            catch (Exception error)
            {
                RelayLog.Warn($"检查多人历史存档失败：{error.Message}");
            }
        }
    }

    private static NJoinFriendButton AddHistoryButton(NMultiplayerSubmenu screen)
    {
        NJoinFriendButton button = NJoinFriendButton.Create(PlatformUtil.GetLocalPlayerId(PlatformUtil.PrimaryPlatform));
        button.Name = "RelayMultiplayerHistory";
        button.Size = button.GetCombinedMinimumSize();

        // Scale the parent to fit between Relay Settings and the modded-game footer.
        // The native button animates its own scale on hover and press.
        const float scale = 0.48f;
        Control corner = new() { MouseFilter = Control.MouseFilterEnum.Ignore, Scale = Vector2.One * scale };
        screen.AddChild(corner);
        screen.MoveChild(corner, screen.GetNode<Control>("%LoadingOverlay").GetIndex());
        corner.SetAnchorsAndOffsetsPreset(Control.LayoutPreset.BottomRight);
        corner.OffsetLeft = -32 - button.Size.X * scale;
        corner.OffsetTop = -38 - button.Size.Y * scale;
        corner.AddChild(button);

        return button;
    }

    internal static void Refresh(NMultiplayerSubmenu screen)
    {
        if (!Menus.TryGetValue(screen, out MenuState? state))
        {
            return;
        }
        bool enabled = RelayConfig.MultipleSaves(SaveManager.Instance.CurrentProfileId);
        state.NewRun.Visible = enabled && SaveManager.Instance.HasMultiplayerRunSave;
        state.History.Visible = enabled;
        var join = screen.GetNode<NSubmenuButton>("ButtonContainer/JoinButton");
        join.FocusNeighborBottom = enabled ? join.GetPathTo(state.History) : new NodePath("");
        if (!enabled) return;
        MegaLabel caption = state.NewRun.GetNode<MegaLabel>("%Title");
        caption.SetTextAutoSize(RelayText.Get("history.new"));
        RelayText.ApplyFont(caption);
        state.NewRun.GetNode<MegaRichTextLabel>("%Description").Text = RelayText.Get("history.new.help");

        MegaRichTextLabel historyLabel = state.History.GetNode<MegaRichTextLabel>("%Text");
        historyLabel.Text = $"[center]{RelayText.Get("history.title")}[/center]";
        RelayText.ApplyFont(historyLabel, themeFontName: "normal_font");
        state.History.TooltipText = RelayText.Get("history.help");
    }

    private static void ShowHistory(NMultiplayerSubmenu screen, MenuState state)
    {
        if (state.Busy || !RelayConfig.MultipleSaves(SaveManager.Instance.CurrentProfileId))
        {
            return;
        }
        RelayLobbyTools.OpenComparison(rows =>
        {
            try
            {
                IReadOnlyList<RelayMultiplayerArchive.Entry> entries = RelayMultiplayerArchive.List();
                if (entries.Count == 0)
                {
                    rows.AddChild(LabelFor(RelayText.Get("history.empty")));
                }
                foreach (RelayMultiplayerArchive.Entry entry in entries)
                {
                    AddRow(rows, screen, state, entry);
                }
            }
            catch (Exception error)
            {
                RelayLog.Warn($"读取多人历史列表失败：{error.Message}");
                rows.AddChild(LabelFor(RelayText.Get("history.failed")));
            }
        }, () => { }, "history.title");
    }

    private static void AddRow(VBoxContainer rows, NMultiplayerSubmenu screen, MenuState state,
        RelayMultiplayerArchive.Entry entry)
    {
        SerializableRun run = entry.Run;
        HBoxContainer row = new();
        row.AddThemeConstantOverride("separation", 14);
        rows.AddChild(row);
        VBoxContainer details = new() { SizeFlagsHorizontal = Control.SizeFlags.ExpandFill };
        row.AddChild(details);
        string savedAt = entry.SavedAt.ToLocalTime().ToString("g", CultureInfo.CurrentCulture);
        details.AddChild(LabelFor(RelayText.Get("history.date_floor", savedAt, run.FloorReached)));
        RelaySaveSlots.TryGetPlayerNames(run.StartTime, out IReadOnlyDictionary<ulong, string> names);
        ulong hostId = RelaySaveIdentity.GetLocalSteamPlayerId() ?? 1;
        foreach (var player in run.Players)
        {
            HBoxContainer line = new();
            line.AddThemeConstantOverride("separation", 10);
            details.AddChild(line);
            TextureRect icon = new()
            {
                Texture = player.CharacterId is { } id ? ModelDb.GetByIdOrNull<CharacterModel>(id)?.IconTexture : null,
                ExpandMode = TextureRect.ExpandModeEnum.IgnoreSize,
                StretchMode = TextureRect.StretchModeEnum.KeepAspectCentered,
                CustomMinimumSize = new Vector2(36, 36)
            };
            line.AddChild(icon);
            string name = names.GetValueOrDefault(player.NetId) ??
                (player.NetId == hostId ? names.GetValueOrDefault(1UL) ?? RelayConfig.EffectiveNickname : null) ??
                RelaySteamNames.TryGet(player.NetId) ?? RelayText.Get("default.unknown");
            line.AddChild(LabelFor(name));
        }
        VBoxContainer actions = new() { Alignment = BoxContainer.AlignmentMode.Center };
        row.AddChild(actions);
        Button load = RelaySettingsUi.MakeButton("history.load");
        Button delete = RelaySettingsUi.MakeButton("history.delete");
        load.Disabled = entry.AbandonPending;
        if (entry.AbandonPending)
        {
            delete.Text = RelayText.Get("history.finish_delete");
        }
        RelayText.ApplyFont(load);
        RelayText.ApplyFont(delete);
        actions.AddChild(load);
        actions.AddChild(delete);
        load.Pressed += () => _ = TaskHelper.RunSafely(ActAsync(screen, state, entry, delete: false));
        delete.Pressed += () => _ = TaskHelper.RunSafely(ActAsync(screen, state, entry, delete: true));
        rows.AddChild(new HSeparator());
    }

    private static async Task ActAsync(NMultiplayerSubmenu screen, MenuState state,
        RelayMultiplayerArchive.Entry entry, bool delete)
    {
        if (state.Busy)
        {
            return;
        }
        state.Busy = true;
        try
        {
            if (RelayMultiplayerArchive.LoadForHosting(entry, allowPendingAbandon: delete) is not { } run)
            {
                throw new InvalidDataException("The native save validation failed.");
            }
            if (NModalContainer.Instance is { OpenModal: Node modal } container)
            {
                container.ClearIfOpen(modal);
            }
            await screen.AwaitProcessFrame();
            if (!GodotObject.IsInstanceValid(screen) || !screen.IsVisibleInTree())
            {
                return;
            }
            if (delete)
            {
                await RelayMultiplayerArchive.WithArchiveAsync(entry, () =>
                    (Task)AccessTools.Method(typeof(NMultiplayerSubmenu), "TryAbandonMultiplayerRun")
                        .Invoke(screen, null)!);
                AccessTools.Method(typeof(NMultiplayerSubmenu), "UpdateButtons").Invoke(screen, null);
            }
            else
            {
                await (Task)AccessTools.Method(typeof(NMultiplayerSubmenu), "StartHostAsync", [typeof(SerializableRun)])
                    .Invoke(screen, [run])!;
            }
        }
        catch (Exception error)
        {
            RelayLog.Warn($"处理多人历史存档失败：{error.Message}");
            if (NModalContainer.Instance is { OpenModal: Node modal } container)
            {
                container.ClearIfOpen(modal);
            }
            RelayUi.ShowMessage(RelayText.Get("history.title"), RelayText.Get("history.failed"));
        }
        finally
        {
            state.Busy = false;
        }
    }

    private static Label LabelFor(string text)
    {
        Label label = new() { Text = text, AutowrapMode = TextServer.AutowrapMode.WordSmart };
        label.SizeFlagsHorizontal = Control.SizeFlags.ExpandFill;
        label.VerticalAlignment = VerticalAlignment.Center;
        label.AddThemeFontSizeOverride("font_size", 22);
        RelayText.ApplyFont(label);
        return label;
    }
}
