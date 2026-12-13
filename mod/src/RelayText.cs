using System.Globalization;
using Godot;
using MegaCrit.Sts2.Core.Localization;
using MegaCrit.Sts2.Core.Localization.Fonts;

namespace Sts2RelayOptimizer;

internal static class RelayText
{
    private static readonly IReadOnlyDictionary<string, string> English =
        new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["default.player"] = "Player",
            ["default.unknown"] = "Unknown",
            ["room.name"] = "{0}'s Room",
            ["room.mode.reconnect"] = "Rejoin",
            ["room.mode.saved"] = "Save",
            ["settings.button"] = "Relay Settings",
            ["settings.button.tooltip"] = "Configure the relay server, reconnect, and multiplayer name",
            ["settings.title"] = "Slay the Spire 2 · Multiplayer Relay",
            ["settings.description"] =
                "The relay server and disconnect recovery are configured independently. When the relay is enabled, the join screen lists server rooms. Disconnect recovery also applies to Steam multiplayer. Recreate the room after changing these settings.",
            ["settings.enable_relay"] = "Enable custom relay server",
            ["settings.enable_rejoin"] = "Enable disconnect recovery (experimental)",
            ["settings.rejoin.tooltip"] =
                "Every player currently in the room must enable this option. If any player disables it, room recovery is automatically disabled until that player leaves.",
            ["settings.host_label"] = "Server IP or domain",
            ["settings.host.placeholder"] = "For example, 203.0.113.10 or relay.example.com",
            ["settings.port_label"] = "Server port",
            ["settings.nickname_label"] = "In-game multiplayer name",
            ["settings.nickname.placeholder"] = "Defaults to your Steam name",
            ["settings.close"] = "Close",
            ["settings.test"] = "Test Connection",
            ["settings.save"] = "Save",
            ["settings.testing"] = "Testing the HTTP control channel and WebSocket data channel...",
            ["settings.nickname_required"] = "A multiplayer name is required.",
            ["config.host_empty"] = "The server address is empty.",
            ["config.ipv6_invalid"] = "The IPv6 address is invalid.",
            ["config.ipv6_port_invalid"] = "The IPv6 port is invalid.",
            ["config.port_invalid"] = "The server port is not a valid number.",
            ["config.host_invalid"] = "Enter a valid server IP address or domain name.",
            ["config.port_range"] = "The server port must be between 1 and 65535.",
            ["join.title.server"] = "Select a Server Room",
            ["join.title.vanilla"] = "Select a Friend to Join",
            ["join.no_rooms"] = "No joinable rooms are available on this server",
            ["join.connection_failed"] = "Unable to connect to the relay server\n{0}",
            ["save.only_host.title"] = "Cannot Take a Save Slot",
            ["save.only_host.body"] = "This multiplayer save only contains a host slot and has no player slot available to join.",
            ["save.duplicate.title"] = "Duplicate Player Name",
            ["save.duplicate.body"] =
                "{0} players in the save are named \"{1}\". Automatic joining is disabled to avoid taking the wrong character.",
            ["save.no_match.title"] = "No Matching Save Slot",
            ["save.no_match.body"] =
                "No save slot matches \"{0}\". Players in the save:\n{1}",
            ["api.connected"] =
                "Connected: the HTTP control channel and WebSocket data channel are available. {0} joinable rooms found.",
            ["api.control_failed"] = "HTTP control connection failed: {0}",
            ["api.timeout"] =
                "Connection to {0}:{1} timed out. Check the server address, HTTP port, and firewall.",
            ["api.http_failed"] = "HTTP connection to {0}:{1} failed: {2}",
            ["api.empty_response"] = "The server returned HTTP {0} with an empty response.",
            ["api.rejected"] = "The server rejected the request.",
            ["recovery.loading"] = "The run is still loading.",
            ["recovery.overlay"] = "A reward, card selection, or option screen is open.",
            ["recovery.capstone"] = "A full-screen state is open.",
            ["recovery.actions_pending"] = "The game action queue is not stable yet. Try again shortly.",
            ["recovery.sync_pending"] = "Actions or player choices are still pending. Try again shortly.",
            ["recovery.no_run"] = "There is no active run.",
            ["recovery.combat_ending"] = "Combat is ending or changing phase.",
            ["recovery.turn_resolving"] = "The turn is still resolving. Try again shortly.",
            ["recovery.combat_scene"] = "The combat scene is not ready.",
            ["recovery.map_scene"] = "The map screen is not ready.",
            ["recovery.drawing"] = "A player is drawing on the map. Wait for drawing to finish and try again.",
            ["recovery.unsupported_room"] =
                "The current room ({0}) does not support complete recovery yet. Retry from combat, the map, a shop, a rest site, a treasure room, or the initial page of an event.",
            ["recovery.blitz_shop"] = "Blitz shop recovery is not supported yet.",
            ["recovery.event_advanced"] = "This event has advanced past its initial page.",
            ["recovery.room_unstable"] = "The current room state is not stable yet. Try again shortly.",
            ["rejoin.failed.title"] = "Rejoin Failed",
            ["rejoin.failed.body"] =
                "The current run could not be restored from the host. Confirm that the host is still in the run, both players use the same mod version, and try again.\n\n{0}",
            ["rejoin.no_snapshot"] =
                "The host did not provide a running-run snapshot. Current state: {0}. Confirm the host is still in the run and update the relay server.",
            ["rejoin.menu_stack"] = "The multiplayer menu stack is unavailable.",
            ["rejoin.unsupported_mode"] = "This multiplayer game mode is not supported.",
            ["rejoin.screen_create_failed"] = "Unable to create multiplayer screen {0}.",
            ["rejoin.local_run_active"] = "Another run is already active locally.",
            ["rejoin.missing_player"] = "The host state has no local player slot for {0}.",
            ["rejoin.game_not_initialized"] = "The game root node is not initialized.",
            ["rejoin.technical_detail"] =
                "Technical details were written to godot.log. Update the relay server and clients, then try again.",
            ["server.version_mismatch"] = "The relay protocol versions do not match.",
            ["server.room_closed"] = "The room no longer exists.",
            ["server.rejoin_denied"] = "The room cannot be rejoined.",
            ["server.reconnect_disabled"] =
                "Disconnect recovery is disabled because a player in the room has not enabled it.",
            ["server.duplicate_net_id"] =
                "This player ID is already in the room. Use the private rejoin credential.",
            ["server.room_full"] = "The room is full.",
            ["server.server_full"] = "The relay server has reached its room limit.",
            ["server.mod_version_mismatch"] = "Players in this room are using incompatible mod versions.",
            ["server.host_offline"] = "The host is temporarily offline. Try again shortly.",
            ["server.bad_request"] = "The relay request is invalid.",
            ["server.unknown_action"] = "The relay server does not support this action.",
            ["server.internal_error"] = "The relay server encountered an internal error."
        };

    private static readonly IReadOnlyDictionary<string, string> Chinese =
        new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["default.player"] = "玩家",
            ["default.unknown"] = "未知",
            ["room.name"] = "{0}的房间",
            ["room.mode.reconnect"] = "重连",
            ["room.mode.saved"] = "存档",
            ["settings.button"] = "联机优化设置",
            ["settings.button.tooltip"] = "配置自定义服务器、断线重连和联机昵称",
            ["settings.title"] = "杀戮尖塔 2 · 联机优化",
            ["settings.description"] =
                "自定义服务器与断线重连相互独立。启用自定义服务器时，加入页面显示服务器房间；断线重连同时适用于 Steam 联机和自定义服务器联机。修改设置后请重新创建房间。",
            ["settings.enable_relay"] = "启用自定义服务器",
            ["settings.enable_rejoin"] = "启用断线重连（实验性）",
            ["settings.rejoin.tooltip"] =
                "断线重连需要同一房间内的所有玩家都开启。任意一名在席玩家关闭时，全房间自动停用重连，直到该玩家离开。",
            ["settings.host_label"] = "服务器 IP 或域名",
            ["settings.host.placeholder"] = "例如 203.0.113.10 或 relay.example.com",
            ["settings.port_label"] = "服务器端口",
            ["settings.nickname_label"] = "联机显示昵称",
            ["settings.nickname.placeholder"] = "默认为 Steam 用户名",
            ["settings.close"] = "关闭",
            ["settings.test"] = "测试连接",
            ["settings.save"] = "保存",
            ["settings.testing"] = "正在测试 HTTP 控制面与 WebSocket 数据通道...",
            ["settings.nickname_required"] = "昵称不能为空。",
            ["config.host_empty"] = "服务器地址为空。",
            ["config.ipv6_invalid"] = "IPv6 地址格式不正确。",
            ["config.ipv6_port_invalid"] = "IPv6 端口格式不正确。",
            ["config.port_invalid"] = "服务器端口不是有效数字。",
            ["config.host_invalid"] = "请填写有效的服务器 IP 或域名。",
            ["config.port_range"] = "服务器端口必须在 1-65535 之间。",
            ["join.title.server"] = "选择服务器上的房间",
            ["join.title.vanilla"] = "请选择要加入的好友",
            ["join.no_rooms"] = "当前服务器没有可加入房间",
            ["join.connection_failed"] = "无法连接联机优化服务器\n{0}",
            ["save.only_host.title"] = "无法接替存档",
            ["save.only_host.body"] = "该多人存档只有房主槽位，没有可供加入的玩家槽位。",
            ["save.duplicate.title"] = "同名玩家冲突",
            ["save.duplicate.body"] =
                "存档中有 {0} 个玩家都叫“{1}”。为避免接管错误角色，当前不会自动加入。",
            ["save.no_match.title"] = "没有匹配的存档槽位",
            ["save.no_match.body"] = "当前昵称“{0}”没有对应的存档槽位。存档中的玩家：\n{1}",
            ["api.connected"] = "连接成功：HTTP 控制面与 WebSocket 数据通道可用，当前有 {0} 个可加入房间。",
            ["api.control_failed"] = "HTTP 控制面连接失败：{0}",
            ["api.timeout"] = "{0}:{1} 连接超时。检查服务器地址、HTTP 端口和防火墙。",
            ["api.http_failed"] = "{0}:{1} HTTP 连接失败：{2}",
            ["api.empty_response"] = "服务器返回 HTTP {0}，响应为空。",
            ["api.rejected"] = "服务器拒绝请求",
            ["recovery.loading"] = "对局正在加载。",
            ["recovery.overlay"] = "当前存在奖励、选牌或选项界面。",
            ["recovery.capstone"] = "当前存在全屏状态界面。",
            ["recovery.actions_pending"] = "游戏动作队列尚未稳定，请稍后重试。",
            ["recovery.sync_pending"] = "仍有待处理动作或玩家选择，请稍后重试。",
            ["recovery.no_run"] = "当前没有进行中的对局。",
            ["recovery.combat_ending"] = "战斗正在结束或切换阶段。",
            ["recovery.turn_resolving"] = "回合正在结算，请稍后重试。",
            ["recovery.combat_scene"] = "战斗场景尚未准备完成。",
            ["recovery.map_scene"] = "地图界面尚未准备完成。",
            ["recovery.drawing"] = "玩家正在地图上绘制，请等待绘制结束后重试。",
            ["recovery.unsupported_room"] =
                "当前房间 {0} 尚未提供完整状态恢复。请在战斗、地图、商店、休整点、宝箱或事件初始页重试。",
            ["recovery.blitz_shop"] = "Blitz 商店状态尚未支持中途恢复。",
            ["recovery.event_advanced"] = "事件已经进入后续页面，当前只支持初始事件页恢复。",
            ["recovery.room_unstable"] = "当前房间状态尚未稳定，请稍后重试。",
            ["rejoin.failed.title"] = "恢复联机对局失败",
            ["rejoin.failed.body"] =
                "无法从房主恢复当前对局。请确认房主仍在对局内、双方模组版本一致，并稍后重试。\n\n{0}",
            ["rejoin.no_snapshot"] =
                "房主没有返回运行中快照，当前状态为：{0}。请确认房主仍停留在对局内，并同步更新服务器。",
            ["rejoin.menu_stack"] = "无法访问联机菜单栈。",
            ["rejoin.unsupported_mode"] = "不支持的联机游戏模式。",
            ["rejoin.screen_create_failed"] = "无法创建联机界面 {0}。",
            ["rejoin.local_run_active"] = "本地已经有一局正在进行。",
            ["rejoin.missing_player"] = "房主状态中没有本地玩家槽位 {0}。",
            ["rejoin.game_not_initialized"] = "游戏主节点尚未初始化。",
            ["rejoin.technical_detail"] = "详细技术信息已写入 godot.log。请更新服务器和客户端后重试。",
            ["server.version_mismatch"] = "协议版本不一致。",
            ["server.room_closed"] = "房间不存在。",
            ["server.rejoin_denied"] = "无法恢复该房间。",
            ["server.reconnect_disabled"] = "房间内有玩家未启用断线重连，重连功能已关闭。",
            ["server.duplicate_net_id"] = "该玩家 ID 已在房间中，请使用重连凭证重新加入。",
            ["server.room_full"] = "房间已满。",
            ["server.server_full"] = "服务器房间数量已达上限。",
            ["server.mod_version_mismatch"] = "房间内玩家使用的模组版本不一致。",
            ["server.host_offline"] = "房主暂时离线，请稍后重试。",
            ["server.bad_request"] = "中转请求无效。",
            ["server.unknown_action"] = "服务器不支持该操作。",
            ["server.internal_error"] = "服务器内部错误。"
        };

    public static bool UsesChinese(string? language) =>
        language is "zhs" or "zht";

    public static string GetForLanguage(
        string? language,
        string key,
        params object[] args)
    {
        IReadOnlyDictionary<string, string> table =
            UsesChinese(language) ? Chinese : English;
        string template = table.TryGetValue(key, out string? value)
            ? value
            : English.GetValueOrDefault(key, key);
        return args.Length == 0
            ? template
            : string.Format(CultureInfo.InvariantCulture, template, args);
    }

    public static string Get(string key, params object[] args) =>
        GetForLanguage(LocManager.Instance?.Language, key, args);

    public static string ServerError(
        string? code,
        string? fallback = null)
    {
        string language = LocManager.Instance?.Language ?? "eng";
        string key = "server." + (code ?? string.Empty);
        if (English.ContainsKey(key))
        {
            return GetForLanguage(language, key);
        }
        return UsesChinese(language)
            ? fallback ?? GetForLanguage(language, "api.rejected")
            : GetForLanguage(language, "api.rejected");
    }

    public static string SafeMessage(string? message) =>
        SafeMessageForLanguage(
            LocManager.Instance?.Language,
            message);

    public static string SafeMessageForLanguage(
        string? language,
        string? message)
    {
        if (string.IsNullOrWhiteSpace(message))
        {
            return string.Empty;
        }
        return !UsesChinese(language) && ContainsChinese(message)
            ? GetForLanguage(language ?? "eng", "rejoin.technical_detail")
            : message;
    }

    public static string ExceptionDetail(Exception error) =>
        SafeMessage(error.Message);

    public static void ApplyFont(
        Control control,
        FontType type = FontType.Regular,
        StringName? themeFontName = null)
    {
        string? language = LocManager.Instance?.Language;
        Font? font = language != null
            ? FontManager.GetSubstituteFont(language, type)
            : null;
        if (font != null)
        {
            control.AddThemeFontOverride(
                themeFontName ?? "font",
                font);
        }
    }

    public static void ApplyFonts(Node root)
    {
        if (root is Control control)
        {
            ApplyFont(control);
        }
        foreach (Node child in root.GetChildren())
        {
            ApplyFonts(child);
        }
    }

    private static bool ContainsChinese(string value) =>
        value.Any(character =>
            character is >= '\u3400' and <= '\u9fff');
}
