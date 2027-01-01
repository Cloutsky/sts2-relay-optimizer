using System.Globalization;
using Godot;
using HarmonyLib;
using MegaCrit.Sts2.addons.mega_text;
using MegaCrit.Sts2.Core.Combat;
using MegaCrit.Sts2.Core.Entities.Players;
using MegaCrit.Sts2.Core.Helpers;
using MegaCrit.Sts2.Core.Nodes.Multiplayer;
using MegaCrit.Sts2.Core.Runs;
using MegaCrit.Sts2.Core.Platform;

namespace Sts2RelayOptimizer;

internal static class RelaySettlementOrder
{
    private const string BadgeName = "RelaySettlementOrder";
    private sealed record Badge(MegaLabel Nameplate, Label Number);

    [HarmonyPatch(typeof(NMultiplayerPlayerExpandedState), nameof(NMultiplayerPlayerExpandedState._Ready))]
    private static class ExpandedPlayerNamePatch
    {
        private static void Postfix(NMultiplayerPlayerExpandedState __instance, Player ____player)
        {
            if (__instance.GetNodeOrNull<MegaRichTextLabel>("%PlayerNameLabel") is not { } label) return;
            string title = label.Text;
            void RefreshGold()
            {
                if (GodotObject.IsInstanceValid(label))
                    label.SetTextAutoSize($"{title}    [color=#ffd875][img=top]res://images/packed/sprite_fonts/gold_icon.png[/img] {____player.Gold}[/color]");
            }
            RefreshGold();
            ____player.GoldChanged += RefreshGold;
            __instance.TreeExiting += () => ____player.GoldChanged -= RefreshGold;
        }

        private static IEnumerable<CodeInstruction> Transpiler(IEnumerable<CodeInstruction> instructions)
        {
            var native = AccessTools.Method(typeof(PlatformUtil), nameof(PlatformUtil.GetPlayerName));
            var replacement = AccessTools.Method(typeof(ExpandedPlayerNamePatch), nameof(GetPlayerName));
            bool replaced = false;
            foreach (CodeInstruction instruction in instructions)
            {
                if (instruction.Calls(native))
                {
                    instruction.operand = replacement;
                    replaced = true;
                }
                yield return instruction;
            }
            if (!replaced)
            {
                RelayLog.Warn("卡组详情的原版昵称调用已变化，未替换该调用。");
            }
        }

        private static string GetPlayerName(PlatformType platform, ulong netId) =>
            RelayNameDirectory.GetRunPlayerName(platform, netId).EscapeBbcodeTags();
    }

    [HarmonyPatch(typeof(NMultiplayerPlayerStateContainer), nameof(NMultiplayerPlayerStateContainer.Initialize))]
    private static class PlayerListPatch
    {
        private static void Postfix(NMultiplayerPlayerStateContainer __instance, RunState runState)
        {
            if (runState.Players.Count > 1)
            {
                Callable.From(() => Attach(__instance, runState)).CallDeferred();
            }
        }
    }

    private static void Attach(NMultiplayerPlayerStateContainer container, RunState runState)
    {
        if (!GodotObject.IsInstanceValid(container) || !container.IsInsideTree())
        {
            return;
        }

        Dictionary<ulong, Badge> badges = new();
        foreach (NMultiplayerPlayerState row in container.GetChildren().OfType<NMultiplayerPlayerState>())
        {
            MegaLabel nameplate = row.GetNode<MegaLabel>("%NameplateLabel");
            Control parent = (Control)nameplate.GetParent();
            if (parent.HasNode(BadgeName))
            {
                continue;
            }
            Label number = new()
            {
                Name = BadgeName,
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center,
                MouseFilter = Control.MouseFilterEnum.Ignore
            };
            number.AddThemeFontSizeOverride("font_size", 18);
            ApplySansSerifFont(number);
            parent.AddChild(number);
            parent.MoveChild(number, nameplate.GetIndex());
            nameplate.VisibilityChanged += () => number.Visible = nameplate.Visible && RelayConfig.ShowSettlementOrder;
            badges[row.Player.NetId] = new Badge(nameplate, number);
        }

        if (badges.Count == 0)
        {
            return;
        }

        // Native navigation enumerates the direct children of the player list as player rows.
        Godot.Timer timer = new() { WaitTime = 0.2, Autostart = true };
        badges.Values.First().Number.AddChild(timer);
        timer.Timeout += Refresh;
        Refresh();

        void Refresh()
        {
            CombatManager manager = CombatManager.Instance;
            CombatState? combat = manager.IsInProgress &&
                                  ReferenceEquals(RunManager.Instance.DebugOnlyGetState(), runState)
                ? manager.DebugOnlyGetState()
                : null;
            IReadOnlyList<Player> players = combat?.Players ?? runState.Players;
            IReadOnlyList<Player> extraPlayers = combat?.CurrentSide == CombatSide.Player
                ? manager.PlayersTakingExtraTurn
                : Array.Empty<Player>();
            foreach ((ulong id, Badge badge) in badges)
            {
                if (!GodotObject.IsInstanceValid(badge.Number))
                {
                    continue;
                }
                int position = GetSettlementPosition(players, id);
                if (position == 0)
                {
                    position = GetSettlementPosition(runState.Players, id);
                }
                badge.Number.Visible = RelayConfig.ShowSettlementOrder && badge.Nameplate.Visible && position > 0;
                badge.Number.Text = position.ToString(CultureInfo.InvariantCulture);
                badge.Number.Modulate = extraPlayers.Count == 0 ? new Color("f2e2c3")
                    : extraPlayers.Any(player => player.NetId == id) ? new Color("ffd976")
                    : new Color("aba59b");

                if (RunManager.Instance.NetService is { } service)
                {
                    string name = RelayNameDirectory.GetRunPlayerName(service.Platform, id);
                    if (badge.Nameplate.Text != name)
                    {
                        badge.Nameplate.SetTextAutoSize(name);
                    }
                }
            }
        }
    }

    private static void ApplySansSerifFont(Label number)
    {
        Font? font = ResourceLoader.Load<Font>(
            "res://themes/fonts/zhs/noto_sans_mono_cjksc_regular_shared.tres");
        if (font != null)
        {
            number.AddThemeFontOverride("font", font);
        }
        else
        {
            RelayText.ApplyFont(number);
        }
    }

    internal static int GetSettlementPosition(IReadOnlyList<Player> players, ulong netId)
    {
        for (int index = 0; index < players.Count; index++)
        {
            if (players[index].NetId == netId)
            {
                return index + 1;
            }
        }
        return 0;
    }
}
