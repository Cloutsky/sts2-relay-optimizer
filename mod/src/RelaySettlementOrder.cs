using System.Globalization;
using Godot;
using HarmonyLib;
using MegaCrit.Sts2.Core.Combat;
using MegaCrit.Sts2.Core.Entities.Players;
using MegaCrit.Sts2.Core.Nodes.Multiplayer;
using MegaCrit.Sts2.Core.Runs;

namespace Sts2RelayOptimizer;

internal static class RelaySettlementOrder
{
    private const string BadgeName = "RelaySettlementOrder";
    private const float BadgeSize = 31;
    private const float BadgeTop = 20;
    private const float RowLeadingGutter = 36;

    private sealed record Badge(PanelContainer Frame, Label Number);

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
            if (row.HasNode(BadgeName))
            {
                continue;
            }

            PanelContainer frame = new()
            {
                Name = BadgeName,
                MouseFilter = Control.MouseFilterEnum.Ignore,
                Visible = false,
                ZIndex = 2
            };
            row.AddChild(frame);
            frame.OffsetLeft = 0;
            frame.OffsetTop = BadgeTop;
            frame.OffsetRight = BadgeSize;
            frame.OffsetBottom = BadgeTop + BadgeSize;
            Label number = new()
            {
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center,
                MouseFilter = Control.MouseFilterEnum.Ignore
            };
            number.AddThemeFontSizeOverride("font_size", 19);
            ApplySansSerifFont(number);
            frame.AddChild(number);

            // The native row starts its portrait at x=14. Reserve a leading gutter
            // so the outer-left order badge never covers any native player content.
            Control[] nativeContent =
            {
                row.GetNode<Control>("%CharacterIcon"),
                row.GetNode<Control>("TopInfoContainer"),
                row.GetNode<Control>("%HealthBar")
            };
            foreach (Control content in nativeContent)
            {
                content.Position += Vector2.Right * RowLeadingGutter;
            }
            // Let the native reticle and hitbox widen to include the shifted row.
            row.CallDeferred("UpdateSelectionReticleWidth");
            badges[row.Player.NetId] = new Badge(frame, number);
        }

        if (badges.Count == 0)
        {
            return;
        }

        StyleBoxFlat ordinary = RelaySettingsUi.MakeStyle(new Color("22292d"), new Color("ad9772"), 3, 1);
        StyleBoxFlat extra = RelaySettingsUi.MakeStyle(new Color("f4cd73"), new Color("fff0b8"), 3, 1);
        StyleBoxFlat inactive = RelaySettingsUi.MakeStyle(new Color("22292d"), new Color("665f54"), 3, 1);
        // Native navigation enumerates the direct children of the player list as player rows.
        Godot.Timer timer = new() { WaitTime = 0.12, Autostart = true };
        badges.Values.First().Frame.AddChild(timer);
        timer.Timeout += Refresh;
        Refresh();

        void Refresh()
        {
            CombatManager manager = CombatManager.Instance;
            CombatState? combat = RelayConfig.ShowSettlementOrder && manager.IsInProgress &&
                                  ReferenceEquals(RunManager.Instance.DebugOnlyGetState(), runState)
                ? manager.DebugOnlyGetState()
                : null;
            if (combat == null)
            {
                foreach (Badge badge in badges.Values)
                {
                    if (GodotObject.IsInstanceValid(badge.Frame))
                    {
                        badge.Frame.Hide();
                    }
                }
                return;
            }

            // Use the same ordered list as CombatManager's normal end-of-turn phases, not the UI order.
            IReadOnlyList<Player> players = combat.Players;
            IReadOnlyList<Player> extraPlayers = combat.CurrentSide == CombatSide.Player
                ? manager.PlayersTakingExtraTurn
                : Array.Empty<Player>();
            foreach ((ulong id, Badge badge) in badges)
            {
                if (!GodotObject.IsInstanceValid(badge.Frame))
                {
                    continue;
                }
                int position = GetSettlementPosition(players, id);
                badge.Frame.Visible = position > 0;
                if (position == 0)
                {
                    continue;
                }
                string number = position.ToString(CultureInfo.InvariantCulture);
                if (badge.Number.Text != number)
                {
                    badge.Number.Text = number;
                }
                bool participating = extraPlayers.Any(player => player.NetId == id);
                StyleBoxFlat style = extraPlayers.Count == 0 ? ordinary : participating ? extra : inactive;
                if (badge.Frame.GetThemeStylebox("panel") != style)
                {
                    badge.Frame.AddThemeStyleboxOverride("panel", style);
                    badge.Number.Modulate = participating
                        ? new Color("2c231a")
                        : extraPlayers.Count > 0 ? new Color("aba59b") : new Color("f2e2c3");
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
