using System.Globalization;
using System.Text.RegularExpressions;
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
            ["default.player_number"] = "Player {0}",
            ["default.unknown"] = "Unknown",
            ["room.name"] = "{0}'s Room",
            ["room.mode.reconnect"] = "Rejoin",
            ["room.mode.saved"] = "Save",
            ["settings.button"] = "Relay Settings",
            ["settings.button.tooltip"] = "Configure the relay server, reconnect, and multiplayer name",
            ["settings.title"] = "Multiplayer Relay",
            ["settings.enable_relay"] = "Use a custom relay server",
            ["settings.enable_rejoin"] = "In-run reconnection (experimental)",
            ["room.large_incompatible"] = "This room uses built-in expansion. Update Relay Optimizer, disable Multiplayer Limit Break and restart the game.",
            ["settings.large_rooms"] = "Host a large relay room (up to 16)",
            ["settings.large_rooms.help"] = "All players need built-in large-room support. Only the host needs this switch. Disable Multiplayer Limit Break for this mode.",
            ["settings.large_rooms.external"] = "Multiplayer Limit Break is managing player capacity. Disable it and restart to use built-in large rooms.",
            ["settings.settlement_order"] = "Show combat settlement order",
            ["settings.quick_sl"] = "Enable multiplayer Quick SL",
            ["settings.quick_sl.help"] = "Allow the host to reload the last autosave for everyone in a relay room. Any player can disable this.",
            ["sl.title"] = "Quick SL",
            ["fight.title"] = "Rock Paper Scissors",
            ["fight.rock"] = "Rock",
            ["fight.paper"] = "Paper",
            ["fight.scissors"] = "Scissors",
            ["fight.random"] = "Random",
            ["sl.busy"] = "Waiting for a stable save and all players.",
            ["sl.off"] = "Multiplayer Quick SL is disabled locally.",
            ["sl.peer"] = "A player disabled Quick SL or has an incompatible version.",
            ["sl.loading"] = "Reloading the last autosave…",
            ["sl.failure"] = "Automatic reload could not finish. Continue from the load lobby or use Return to Multiplayer.",
            ["sl.cancel"] = "Quick SL canceled. The current run is unchanged.",
            ["settings.settlement_order.help"] = "Show each player's settlement number at the far left of their row. During extra turns, highlight the players taking that turn.",
            ["settings.rejoin.help"] =
                "Also available on Steam. On a relay server, everyone in the room must enable it. Changes apply the next time you host or join.",
            ["settings.host_label"] = "Server IP or domain",
            ["settings.host.placeholder"] = "relay.example.com",
            ["settings.port_label"] = "Port",
            ["settings.nickname_label"] = "Multiplayer name",
            ["settings.nickname.placeholder"] = "Defaults to your Steam name",
            ["settings.close"] = "Cancel",
            ["settings.test"] = "Test Server",
            ["settings.save"] = "Save",
            ["settings.testing"] = "Checking the room directory…",
            ["settings.nickname_required"] = "A multiplayer name is required.",
            ["return.title"] = "Return to Multiplayer",
            ["return.description"] = "Return to your last multiplayer run.",
            ["return.waiting"] = "Waiting for host [{0}]…",
            ["return.exit"] = "Exit",
            ["return.forget"] = "Abandon Run",
            ["rematch.button"] = "Play Again",
            ["history.new"] = "New Run",
            ["history.new.help"] = "Start a new run and keep the previous run in Multiplayer History.",
            ["history.title"] = "Multiplayer History",
            ["history.help"] = "Continue or abandon a previous multiplayer save.",
            ["history.empty"] = "There are no older multiplayer saves.",
            ["history.date_floor"] = "Saved {0} · Floor {1}",
            ["history.load"] = "Continue",
            ["history.delete"] = "Abandon",
            ["history.finish_delete"] = "Finish Abandoning",
            ["history.failed"] = "Could not read or update the multiplayer save.",
            ["rematch.withdraw"] = "Cancel Vote",
            ["rematch.left"] = "A player has left the game.",
            ["rematch.failed"] = "Could not open the next lobby.",
            ["return.state.server_version"] = "The relay server needs an update to support returning.",
            ["return.state.server_offline"] = "Cannot reach the relay server. Retrying…",
            ["return.state.record_unavailable"] = "The server has not found your saved seat yet.",
            ["return.state.host_offline"] = "The host is offline.",
            ["return.state.version"] = "The room is using a different version of the relay mod.",
            ["return.state.game_version"] = "The game's version does not match the host's.",
            ["return.state.mod_mismatch"] = "The game rejected the join because your mods differ from the host's.",
            ["return.state.save_roster"] = "The host's save does not contain your player slot.",
            ["return.state.checking"] = "Checking whether the host can resume…",
            ["return.state.live_seat"] = "Your seat is unavailable in the running game. If the host loads the save, you can join again.",
            ["return.state.reconnect_disabled"] = "In-run recovery is disabled for this room. Waiting for the host to load the save.",
            ["return.state.reconnect_local"] = "In-run recovery is disabled in your settings.",
            ["return.state.loading_save"] = "The host is loading the save…",
            ["return.state.lobby_busy"] = "The loaded lobby cannot accept your seat yet.",
            ["return.state.joining_save"] = "Joining the loaded lobby and getting ready…",
            ["return.state.syncing"] = "Synchronizing the run…",
            ["return.state.retry"] = "Could not join yet. Checking again…",
            ["return.state.unsupported"] = "Waiting for the host to reach a room that supports recovery.",
            ["return.state.ended"] = "This multiplayer run has ended.",
            ["lobby.mods"] = "Compare Mods",
            ["lobby.remind"] = "Remind Players",
            ["lobby.close"] = "Close",
            ["lobby.unsupported"] = "This relay server does not support lobby tools.",
            ["lobby.connection_lost"] = "Could not get the mod lists. Retrying…",
            ["lobby.preview_snapshot"] = "Live updates have ended. Showing the last mod lists received.",
            ["lobby.no_manifest"] = "Mod list unavailable for {0}.",
            ["lobby.empty_manifest"] = "No mods loaded.",
            ["lobby.no_differences"] = "The available mod lists match.",
            ["lobby.gameplay"] = "Gameplay difference",
            ["lobby.compatibility"] = "Version or compatibility difference",
            ["lobby.cosmetic"] = "Cosmetic or asset difference",
            ["lobby.local_mod"] = "Local mod · {0}",
            ["lobby.copied_id"] = "Copied mod ID.",
            ["lobby.copied_link"] = "Copied Workshop link.",
            ["lobby.missing"] = "Missing",
            ["config.host_empty"] = "The server address is empty.",
            ["config.ipv6_invalid"] = "The IPv6 address is invalid.",
            ["config.ipv6_port_invalid"] = "The IPv6 port is invalid.",
            ["config.port_invalid"] = "The server port is not a valid number.",
            ["config.host_invalid"] = "Enter a valid server IP address or domain name.",
            ["config.port_range"] = "The server port must be between 1 and 65535.",
            ["join.title.server"] = "Select a Server Room",
            ["join.title.vanilla"] = "Select a Friend to Join",
            ["join.no_rooms"] = "No joinable rooms are available on this server",
            ["join.failed.title"] = "Could Not Join Room",
            ["join.failed.body"] = "Please try again or select another room. Details are in godot.log.",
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
                "HTTP room directory reachable. {0} rooms returned.",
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
            ["recovery.blitz_shop_version"] = "Update the mod on this client to rejoin the Blitz shop.",
            ["recovery.treasure_settled_version"] = "Update the mod on this client to rejoin a completed treasure room.",
            ["recovery.event_advanced"] = "Recovery is unavailable for the current event page.",
            ["recovery.event_page_version"] = "Update the mod on this client to rejoin the current event page.",
            ["recovery.event_combat"] = "The current parent event cannot be recovered yet.",
            ["recovery.event_combat_version"] = "Update the mod on this client to rejoin an event combat.",
            ["recovery.room_unstable"] = "The current room state is not stable yet. Try again shortly.",
            ["recovery.act_change_version"] = "This client needs a mod update to recover the vote to advance to the next act.",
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
            ["default.player_number"] = "玩家 {0}",
            ["default.unknown"] = "未知",
            ["room.name"] = "{0}的房间",
            ["room.mode.reconnect"] = "重连",
            ["room.mode.saved"] = "存档",
            ["settings.button"] = "联机优化设置",
            ["settings.button.tooltip"] = "配置自定义服务器、断线重连和联机昵称",
            ["settings.title"] = "联机优化",
            ["settings.enable_relay"] = "使用自定义服务器",
            ["settings.enable_rejoin"] = "局内断线重连（实验性）",
            ["room.large_incompatible"] = "房主使用内置扩容。请更新联机优化，停用 Multiplayer Limit Break 后重启游戏。",
            ["settings.large_rooms"] = "创建大房间（最多 16 人）",
            ["settings.large_rooms.help"] = "仅房主需要开启。所有玩家需使用支持内置扩容的联机优化版本，并停用 Multiplayer Limit Break。",
            ["settings.large_rooms.external"] = "人数由 Multiplayer Limit Break 管理。停用它并重启游戏后可使用内置扩容。",
            ["settings.settlement_order"] = "显示战斗结算顺序",
            ["settings.quick_sl"] = "启用多人快速 SL",
            ["settings.quick_sl.help"] = "允许中转房房主一键带全队回到最近的自动存档。任一玩家关闭后，全队禁用。",
            ["sl.title"] = "快速 SL",
            ["fight.title"] = "猜拳",
            ["fight.rock"] = "石头",
            ["fight.paper"] = "布",
            ["fight.scissors"] = "剪刀",
            ["fight.random"] = "随机",
            ["sl.busy"] = "等待全员在线、存档写入和转场完成。",
            ["sl.off"] = "本机已关闭多人快速 SL。",
            ["sl.peer"] = "有玩家关闭了多人快速 SL 或版本不支持。",
            ["sl.loading"] = "正在回溯游戏……",
            ["sl.failure"] = "自动回溯未完成。请在读档大厅继续，或通过「返回多人游戏」重新加入。",
            ["sl.cancel"] = "快速 SL 已取消，当前对局未回溯。",
            ["settings.settlement_order.help"] = "在每名玩家列表的最左侧显示原版结算顺序编号。额外回合会高亮参与结算的玩家。",
            ["settings.rejoin.help"] =
                "也适用于 Steam 联机。使用中转服务器时，房间内所有人都需开启。更改后，下次创建或加入房间时生效。",
            ["settings.host_label"] = "服务器 IP 或域名",
            ["settings.host.placeholder"] = "relay.example.com",
            ["settings.port_label"] = "端口",
            ["settings.nickname_label"] = "联机显示昵称",
            ["settings.nickname.placeholder"] = "默认为 Steam 用户名",
            ["settings.close"] = "取消",
            ["settings.test"] = "测试服务器",
            ["settings.save"] = "保存",
            ["settings.testing"] = "正在检查房间目录…",
            ["settings.nickname_required"] = "昵称不能为空。",
            ["return.title"] = "返回多人游戏",
            ["return.description"] = "回到上一次的多人对局。",
            ["return.waiting"] = "正在等待房主【{0}】...",
            ["return.exit"] = "退出",
            ["return.forget"] = "放弃游戏",
            ["rematch.button"] = "再来一把",
            ["history.new"] = "新开一局",
            ["history.new.help"] = "开始新对局，上一局保留在历史存档中。",
            ["history.title"] = "历史存档",
            ["history.help"] = "继续或放弃较早的多人对局。",
            ["history.empty"] = "没有较早的多人存档。",
            ["history.date_floor"] = "保存于 {0} · 第 {1} 层",
            ["history.load"] = "继续游戏",
            ["history.delete"] = "删除存档",
            ["history.finish_delete"] = "完成删除",
            ["history.failed"] = "无法读取或更新这份多人存档。",
            ["rematch.withdraw"] = "取消投票",
            ["rematch.left"] = "已有玩家离开本局。",
            ["rematch.failed"] = "无法进入下一局大厅。",
            ["return.state.server_version"] = "此中转服务器需要更新才支持返回。",
            ["return.state.server_offline"] = "无法连接中转服务器，正在重试……",
            ["return.state.record_unavailable"] = "服务器暂时未找到你的存档席位。",
            ["return.state.host_offline"] = "房主尚未上线。",
            ["return.state.version"] = "房间使用的联机优化版本与你不同。",
            ["return.state.game_version"] = "你的游戏版本与房主不一致。",
            ["return.state.mod_mismatch"] = "游戏因你和房主的 Mod 存在差异而拒绝加入。",
            ["return.state.save_roster"] = "房主当前的存档里没有你的席位。",
            ["return.state.checking"] = "正在检查房主能否恢复对局……",
            ["return.state.live_seat"] = "局内席位暂不可用。房主重新读取存档后即可加入。",
            ["return.state.reconnect_disabled"] = "本房间未开启局内重连，正在等待房主读档。",
            ["return.state.reconnect_local"] = "你尚未在设置中开启局内重连。",
            ["return.state.loading_save"] = "房主正在读取存档……",
            ["return.state.lobby_busy"] = "读档大厅暂时无法接受你的席位。",
            ["return.state.joining_save"] = "正在加入读档大厅并准备……",
            ["return.state.syncing"] = "正在同步对局数据……",
            ["return.state.retry"] = "暂时无法加入，正在重新检查……",
            ["return.state.unsupported"] = "正在等待房主进入支持恢复的场景。",
            ["return.state.ended"] = "这局多人游戏已结束。",
            ["lobby.mods"] = "查看 Mod 列表",
            ["lobby.remind"] = "催促准备",
            ["lobby.close"] = "关闭",
            ["lobby.unsupported"] = "此中转服务器暂不支持准备大厅功能。",
            ["lobby.connection_lost"] = "无法读取 Mod 列表，正在重试……",
            ["lobby.preview_snapshot"] = "实时更新已结束，当前显示最后收到的 Mod 列表。",
            ["lobby.no_manifest"] = "暂未收到以下玩家的 Mod 列表 · {0}",
            ["lobby.empty_manifest"] = "未加载模组。",
            ["lobby.no_differences"] = "已收到的 Mod 列表一致。",
            ["lobby.gameplay"] = "玩法差异",
            ["lobby.compatibility"] = "版本或兼容性差异",
            ["lobby.cosmetic"] = "外观或资源差异",
            ["lobby.local_mod"] = "本地 Mod · {0}",
            ["lobby.copied_id"] = "已复制 Mod ID。",
            ["lobby.copied_link"] = "已复制创意工坊链接。",
            ["lobby.missing"] = "未安装",
            ["config.host_empty"] = "服务器地址为空。",
            ["config.ipv6_invalid"] = "IPv6 地址格式不正确。",
            ["config.ipv6_port_invalid"] = "IPv6 端口格式不正确。",
            ["config.port_invalid"] = "服务器端口不是有效数字。",
            ["config.host_invalid"] = "请填写有效的服务器 IP 或域名。",
            ["config.port_range"] = "服务器端口必须在 1-65535 之间。",
            ["join.title.server"] = "选择服务器上的房间",
            ["join.title.vanilla"] = "请选择要加入的好友",
            ["join.no_rooms"] = "当前服务器没有可加入房间",
            ["join.failed.title"] = "加入房间失败",
            ["join.failed.body"] = "请重试或选择其他房间。详细信息已写入 godot.log。",
            ["join.connection_failed"] = "无法连接联机优化服务器\n{0}",
            ["save.only_host.title"] = "无法接替存档",
            ["save.only_host.body"] = "该多人存档只有房主槽位，没有可供加入的玩家槽位。",
            ["save.duplicate.title"] = "同名玩家冲突",
            ["save.duplicate.body"] =
                "存档中有 {0} 个玩家都叫“{1}”。为避免接管错误角色，当前不会自动加入。",
            ["save.no_match.title"] = "没有匹配的存档槽位",
            ["save.no_match.body"] = "当前昵称“{0}”没有对应的存档槽位。存档中的玩家：\n{1}",
            ["api.connected"] = "HTTP 房间目录可访问，返回了 {0} 个房间。",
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
            ["recovery.blitz_shop_version"] = "请更新本机模组后再恢复 Blitz 商店。",
            ["recovery.treasure_settled_version"] = "请更新本机模组后再恢复已结算的宝箱房。",
            ["recovery.event_advanced"] = "当前事件页面暂时无法恢复。",
            ["recovery.event_page_version"] = "请更新本机模组后再恢复当前事件页面。",
            ["recovery.event_combat"] = "当前父事件的状态暂时无法恢复。",
            ["recovery.event_combat_version"] = "请更新本机模组后再重连事件战斗。",
            ["recovery.room_unstable"] = "当前房间状态尚未稳定，请稍后重试。",
            ["recovery.act_change_version"] = "请更新本机模组后再恢复当前的换幕准备状态。",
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

    private static readonly IReadOnlyDictionary<string, string> TraditionalChinese =
        new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["default.player"] = "玩家",
            ["default.player_number"] = "玩家 {0}",
            ["settings.button"] = "連線最佳化設定",
            ["settings.button.tooltip"] = "設定自訂伺服器、斷線重連和連線暱稱",
            ["settings.title"] = "連線最佳化",
            ["settings.enable_relay"] = "使用自訂伺服器",
            ["settings.enable_rejoin"] = "遊戲中斷線重連（實驗性）",
            ["room.large_incompatible"] = "房主使用內建擴充。請更新連線最佳化，停用 Multiplayer Limit Break 後重新啟動遊戲。",
            ["settings.large_rooms"] = "建立大房間（最多 16 人）",
            ["settings.large_rooms.help"] = "僅房主需要開啟。所有玩家需使用支援內建擴充的連線最佳化版本，並停用 Multiplayer Limit Break。",
            ["settings.large_rooms.external"] = "人數由 Multiplayer Limit Break 管理。停用它並重新啟動遊戲後可使用內建擴充。",
            ["settings.settlement_order"] = "顯示戰鬥結算順序",
            ["settings.quick_sl"] = "啟用多人快速 SL",
            ["settings.quick_sl.help"] = "允許中繼房房主一鍵帶全隊回到最近的自動存檔。任一玩家關閉後，全隊停用。",
            ["sl.title"] = "快速 SL",
            ["fight.title"] = "猜拳",
            ["fight.rock"] = "石頭",
            ["fight.random"] = "隨機",
            ["sl.busy"] = "等待全員上線、存檔寫入與轉場完成。",
            ["sl.off"] = "本機已關閉多人快速 SL。",
            ["sl.peer"] = "有玩家關閉了多人快速 SL 或版本不支援。",
            ["sl.loading"] = "正在回溯遊戲……",
            ["sl.failure"] = "自動回溯未完成。請在讀檔大廳繼續，或透過「返回多人遊戲」重新加入。",
            ["sl.cancel"] = "快速 SL 已取消，當前對局未回溯。",
            ["settings.settlement_order.help"] = "在每名玩家列表的最左側顯示原版結算順序編號。額外回合會醒目標示參與結算的玩家。",
            ["settings.rejoin.help"] =
                "也適用於 Steam 連線。使用中繼伺服器時，房間內所有玩家都須開啟。變更會在下次建立或加入房間時生效。",
            ["settings.host_label"] = "伺服器 IP 或網域",
            ["settings.host.placeholder"] = "relay.example.com",
            ["settings.port_label"] = "連接埠",
            ["settings.nickname_label"] = "連線暱稱",
            ["settings.nickname.placeholder"] = "預設使用 Steam 名稱",
            ["settings.close"] = "取消",
            ["settings.test"] = "測試伺服器",
            ["settings.save"] = "儲存",
            ["settings.testing"] = "正在檢查房間列表…",
            ["settings.nickname_required"] = "請輸入暱稱。",
            ["return.title"] = "返回多人遊戲",
            ["return.description"] = "回到上一次的多人遊戲。",
            ["return.waiting"] = "正在等待房主【{0}】...",
            ["return.exit"] = "退出",
            ["return.forget"] = "放棄遊戲",
            ["rematch.button"] = "再來一場",
            ["history.new"] = "新開一局",
            ["history.new.help"] = "開始新對局，上一局保留在歷史存檔中。",
            ["history.title"] = "歷史存檔",
            ["history.help"] = "繼續或放棄先前的多人對局。",
            ["history.empty"] = "沒有先前的多人存檔。",
            ["history.date_floor"] = "儲存於 {0} · 第 {1} 層",
            ["history.load"] = "繼續遊戲",
            ["history.delete"] = "刪除存檔",
            ["history.finish_delete"] = "完成刪除",
            ["history.failed"] = "無法讀取或更新這份多人存檔。",
            ["rematch.withdraw"] = "取消投票",
            ["rematch.left"] = "已有玩家離開本局。",
            ["rematch.failed"] = "無法進入下一場大廳。",
            ["return.state.server_version"] = "此中繼伺服器需要更新才支援返回。",
            ["return.state.server_offline"] = "無法連線至中繼伺服器，正在重試……",
            ["return.state.record_unavailable"] = "伺服器暫時找不到你的存檔席位。",
            ["return.state.host_offline"] = "房主尚未上線。",
            ["return.state.version"] = "房間使用的連線最佳化版本與你不同。",
            ["return.state.game_version"] = "你的遊戲版本與房主不一致。",
            ["return.state.mod_mismatch"] = "遊戲因你和房主的 Mod 存在差異而拒絕加入。",
            ["return.state.save_roster"] = "房主目前的存檔裡沒有你的席位。",
            ["return.state.checking"] = "正在檢查房主是否可以恢復遊戲……",
            ["return.state.live_seat"] = "遊戲中的席位暫時無法使用。房主重新讀取存檔後即可加入。",
            ["return.state.reconnect_disabled"] = "此房間未開啟遊戲中重連，正在等待房主讀取存檔。",
            ["return.state.reconnect_local"] = "你尚未在設定中開啟遊戲中重連。",
            ["return.state.loading_save"] = "房主正在讀取存檔……",
            ["return.state.lobby_busy"] = "讀檔大廳暫時無法接受你的席位。",
            ["return.state.joining_save"] = "正在加入讀檔大廳並準備……",
            ["return.state.syncing"] = "正在同步遊戲資料……",
            ["return.state.retry"] = "暫時無法加入，正在重新檢查……",
            ["return.state.unsupported"] = "正在等待房主進入支援恢復的場景。",
            ["return.state.ended"] = "這場多人遊戲已結束。",
            ["recovery.loading"] = "房主正在載入遊戲。",
            ["recovery.overlay"] = "正在等待房主完成目前的選擇。",
            ["recovery.capstone"] = "正在等待房主關閉全螢幕介面。",
            ["recovery.actions_pending"] = "正在等待目前的動作結算。",
            ["recovery.sync_pending"] = "仍有待處理的動作或玩家選擇。",
            ["recovery.no_run"] = "目前沒有進行中的遊戲。",
            ["recovery.combat_ending"] = "戰鬥正在結束或切換階段。",
            ["recovery.turn_resolving"] = "正在等待目前的回合結算。",
            ["recovery.combat_scene"] = "戰鬥場景尚未就緒。",
            ["recovery.map_scene"] = "地圖畫面尚未就緒。",
            ["recovery.drawing"] = "正在等待玩家完成地圖繪圖。",
            ["recovery.room_unstable"] = "正在等待房間狀態穩定。",
            ["recovery.act_change_version"] = "請更新本機模組後再恢復目前的換幕準備狀態。",
            ["recovery.blitz_shop_version"] = "請更新本機模組後再恢復 Blitz 商店。",
            ["recovery.treasure_settled_version"] = "請更新本機模組後再恢復已結算的寶箱房。",
            ["recovery.event_advanced"] = "目前事件頁面暫時無法恢復。",
            ["recovery.event_page_version"] = "請更新本機模組後再恢復目前的事件頁面。",
            ["recovery.event_combat"] = "目前父事件的狀態暫時無法恢復。",
            ["recovery.event_combat_version"] = "請更新本機模組後再重新連線到事件戰鬥。",
            ["join.failed.title"] = "加入房間失敗",
            ["join.failed.body"] = "請重試或選擇其他房間。詳細資訊已寫入 godot.log。",
            ["lobby.mods"] = "檢視 Mod 清單",
            ["lobby.remind"] = "催促準備",
            ["lobby.close"] = "關閉",
            ["lobby.unsupported"] = "此中繼伺服器暫不支援準備大廳功能。",
            ["lobby.connection_lost"] = "無法讀取 Mod 清單，正在重試……",
            ["lobby.preview_snapshot"] = "即時更新已結束，目前顯示最後收到的 Mod 清單。",
            ["lobby.no_manifest"] = "暫未收到以下玩家的 Mod 清單 · {0}",
            ["lobby.empty_manifest"] = "未載入模組。",
            ["lobby.no_differences"] = "已收到的 Mod 清單一致。",
            ["lobby.gameplay"] = "玩法差異",
            ["lobby.compatibility"] = "版本或相容性差異",
            ["lobby.cosmetic"] = "外觀或資源差異",
            ["lobby.local_mod"] = "本機 Mod · {0}",
            ["lobby.copied_id"] = "已複製 Mod ID。",
            ["lobby.copied_link"] = "已複製工作坊連結。",
            ["lobby.missing"] = "未安裝",
            ["config.host_empty"] = "請輸入伺服器位址。",
            ["config.ipv6_invalid"] = "IPv6 位址格式不正確。",
            ["config.ipv6_port_invalid"] = "IPv6 連接埠格式不正確。",
            ["config.port_invalid"] = "請輸入有效的連接埠號碼。",
            ["config.host_invalid"] = "請輸入有效的伺服器 IP 位址或網域。",
            ["config.port_range"] = "連接埠必須介於 1 和 65535 之間。",
            ["api.connected"] = "可讀取 HTTP 房間列表，伺服器傳回 {0} 個房間。",
            ["api.control_failed"] = "HTTP 控制連線失敗：{0}",
            ["api.timeout"] = "連線至 {0}:{1} 逾時。請檢查伺服器位址、HTTP 連接埠和防火牆。",
            ["api.http_failed"] = "連線至 {0}:{1} 的 HTTP 請求失敗：{2}",
            ["api.empty_response"] = "伺服器傳回 HTTP {0}，回應內容為空。",
            ["api.rejected"] = "伺服器拒絕了請求。",
            ["server.version_mismatch"] = "中繼協定版本不相符。",
            ["server.bad_request"] = "無效的中繼請求。",
            ["server.unknown_action"] = "伺服器不支援此操作。",
            ["server.internal_error"] = "伺服器發生內部錯誤。"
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
        string template = language == "zht" && TraditionalChinese.TryGetValue(key, out string? translated)
            ? translated
            : table.GetValueOrDefault(key) ?? English.GetValueOrDefault(key, key);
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
            ? SafeMessageForLanguage(language, fallback ?? GetForLanguage(language, "api.rejected"))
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
            : Regex.Replace(message, @"(?i)STEAM_\d+:\d+:\d+|\[U:1:\d+\]|(?<![0-9])[0-9]{16,20}(?![0-9])",
                GetForLanguage(language, "default.player"));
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
