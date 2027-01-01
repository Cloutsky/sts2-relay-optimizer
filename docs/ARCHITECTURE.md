# 架构与联机生命周期

按故障找函数见 [维护索引](PROJECT.md)。局内游戏对象重建见 [恢复状态与约束](REJOIN.md)。

## 职责与依赖

| 边界 | 调用方向与状态所有者 |
| --- | --- |
| 原版接入 | `Entry` 注册 Harmony 补丁。建房补丁和 `RelayJoinScreen` 根据设置选择中转或原版路径，随后由原版 lobby、读档、Run、动作与同步器管理玩法。Steam 路径有独立的选择和兼容判断。 |
| 控制面 | `RelayHostRuntime` / `RelayClientRuntime` 通过 `RelayApi` 发 HTTP 控制请求，通过 `RelayControlConnection` 收发控制事件。房间、席位、开局状态和重连协商归 `WebRelayServer` 管理。目录缓存只用于展示。 |
| 数据面 | 原版 `NetHost` / `NetClient` 由 `RelayGameTransport` 适配，`RelayDataSocket` 处理 WebSocket、帧和队列。接收线程入队，游戏 `Update()` 按序交给原版。服务器路由二进制数据，玩法消息归游戏端解释。 |
| 恢复与本地记录 | `RelayRejoinCoordinator` 协调当前 Run 的恢复，`RelayRunningJoin` 驱动加载和校验，`RelayStateRestorer` 适配原版状态。客户端在本地保存配置、重连票及存档槽位/身份映射。服务器进程退出即丢失房间和席位。 |

## 三条通道

| 入口 | 契约 |
| --- | --- |
| `GET /api/health`、`POST /api/control` | 健康检查与目录、创建、加入、续接控制通道、开局状态、离开和关闭。设置页只探测 HTTP 目录。 |
| `/ws/control` | JSON 控制事件，包括名单、房间关闭、席位过期和重连协商。控制连接可独立换代，已建立的数据连接可以继续转发。 |
| `/ws/data` | JSON 连接事件（如 `data_ready`、`peer_connected`）及二进制游戏帧。客机上行是 `mode(1) + channel(4) + payload`，房主上行再前置目标 `NetId(8)`。下行均以源 `NetId(8)` 开头，房主源 ID 固定为 1。多字节整数为大端。 |

发送和关闭的顺序由连接对象约束。数据队列有条数与字节预算，溢出走失败/断开路径，关键帧需要可见的失败。转发入队保持顺序，慢端的写入等待由该连接承担，不能因它阻塞其他玩家。

## 房间、席位和连接

普通中转新房沿用 `StartSteamHost(4)`。房主开启 `LargeRooms` 或读入超过四席的存档时，`RelayLargeRooms.ConfigureHost` 申请 16 席。客户端和服务端均将 `maxPlayers` 限制在 2–16 人，含房主。服务端 1.6.1 最多 8 席。房间目录显示中继容量，游戏负载仍由双方通过中继协议 4 透明传输。

内置大房从第一名客机起就使用扩展格式。游戏握手 `PeerVersionInfo.otherMods` 中，`Capability` 声明支持，`Hosting` 标明本次房主实际启用。房主在 `HandshakeSucceeded` 放行前检查客机能力，避免把不支持的客机交给大厅。只有本次房主的写入器和协商成功的客机读取器使用 4 位席号、5 位人数。仅影响 `StartRunLobbyPlayer`、`ClientLobbyJoinResponseMessage` 和 `LobbyBeginRunMessage`。格式变动须同步升级能力标记。篝火和遗物选择沿用原版输入与结算，`RelayLargeRoomLayout` 补足位置。

检测到已加载的 Multiplayer Limit Break 时，不声明内置能力。中转补丁 `SteamHostToRelayPatch` 用 `Priority.Last`，让对方先更新人数和房主设置，避免提前跳过带 `ref` 的前缀。此时扩容与大厅准入由对方协商。原生 Steam 路径不启用内置扩容。

新建房拒绝不兼容玩家时，客机显示提示并走 `AbortJoinAsync`。针对无法主动退席的旧客机，房主发送带 `connectionId` 的 `disconnect_peer`，原有 `reason` 字段填 `relay_large_room_incompatible`。服务端仅对当前数据连接、未开局且非读档的房间回收该席位。重连仍保留原预留逻辑。

1. **创建与加入**。房主数据连接就绪后房间才可加入。加入先分配席位，再挂接连接。服务端先把 `peer_connected` 送往房主数据通道，客机收到 `data_ready` 后才进入原版握手。可选 `joinRequestId` 允许同一次 HTTP 加入在短窗内重试，数据挂接后结束这次重试资格。
2. **开局**。`WebSocketNetHost.SetHostIsClosed` 更新大厅标志，`StartedStateLoopAsync` 等 `set_started` 确认后才记下已同步状态。游戏数据连接继续服务同一 Run。开局房间只对具备有效重连资格的请求可见。
3. **离线与结束**。以数据会话实际断开作为离线计时起点。在线静默仍保留席位。意外断开按宽限或重连预留期清理，主动离房按退出处理，房主关房或超时则回收整个房间。当前服务端 `network_state` 发送未暂停，局内恢复暂停由游戏端协调。
4. **连接换代**。`NetId` 标记玩法身份，控制令牌授权升级，`connectionId` 区分同一席位的新旧数据连接，重连票用于私有发现和重新入席。升级后在服务器锁内重新校验当前房间、席位、令牌。路由、断开和异步收尾须核对当前实例。支持 `connectionId` 的房主按代际踢人，老端点省略时保留协议 4 的旧寻址行为。

房主与全部在席客机共同决定中转房间能否恢复，缺少能力字段按关闭处理。改变协议或房间兼容时交叉核对 `RelayBuildInfo`、`WebRelayServer`、`CLIENT_VERSION`、两端消息和 [版本规则](VERSIONING.md)。

房间目录的中转加入由 `RelayRunningJoin.JoinAsync` 按菜单实例管理。退出菜单会取消当前加入，原版连接及大厅握手共用 35 秒期限。界面初始化失败时断开该次连接，成功后由目标大厅继续驱动网络更新。旧会话的异步收尾只有在仍持有活动昵称会话时才重置房间的暂停和重连策略。

## 原生 Steam 房间功能协商

`RelayRoomFeatures.Advertise` 在原版 `PeerVersionInfo.otherMods` 声明支持的能力及本机选择。原生房以网络服务对象为单位保存协商结果，不读取中转的房间开关。房主在原版新局和读档开局消息发出前取参局者能力交集。读档缺少存档席位时不启用扩展。任何一端缺少 `sts2_relay_optimizer_room-1` 时不发送协商帧，强制结束、死亡就绪和断线处理沿用原版。全员支持时，房主通过现有可靠连接发送结果，客机校验来源和双方握手能力，在 Run 初始化时锁定。玩家退出不改变本局规则，清理对局时丢弃结果。

`TurnSync` 统一控制强制结束回合、补齐死亡玩家就绪和禁止撤销。`Recovery` 另需全员声明已启用 `sts2_relay_optimizer_steam_rejoin-1`。返回时房主先复查入席者身份和能力，在原版初始状态之前通知本次连接。Steam 大厅保留 `NJoinFriendScreen.JoinGameAsync`，仅获准返回时在 `JoinFlow.AttemptRejoin` 订阅扩展快照。原版网络更新循环持续到恢复结束。成功后只为这次加入跳过原版进行中提示。中转房继续使用服务器的重连策略和原有回合修复。

新功能按作用范围选择入口。本机显示选项直接读取配置。由房主发起、可逐次回退的功能沿用各自的可选能力。需要各机同步改变动作或等待行为的原生房功能在 `RelayRoomFeatures.Offered` 声明，通过开局交集统一决定。旧端缺少新能力时保留原版行为。

## 多人快速 SL

仅中转对局开放。`PeerVersionInfo.otherMods` 携带 `sts2_relay_optimizer_quick_sl-1` 或关闭标记。缺少启用标记时禁止发起。独立可靠帧由 `RelayQuickSl` 在原版解码前消费，包含魔数、操作码、请求 GUID、房主存档开始时间。通过当前网络服务对象和传输层发送者校验来源。新局各机可能独立生成时间，原连接归属以本机时间和对象判断，读档时统一使用房主时间。

房主锁定原成员并读取最近多人存档。客机收到 Prepare 后检查本机开关、原席位和返回凭据，自动回复 Ready。拒绝或超时在 Commit 前取消，清除遮罩并恢复本次暂停的动作。Commit 后只屏蔽旧连接预期的离线处理。房主等原房间关闭后用原版 `StartHostAsync` 读档，禁止创建无关新房。客机仅接受同一房间和存档的 loaded 状态，通过 `RelayRunningJoin.JoinAsync` 加入读档大厅。每个席位必须在新连接上回复本次 Returned 且正常准备，房主最后准备。超时后交还菜单或大厅控制权。

沿用协议 4、原房间返回凭据及原版存档分发，服务器不保存对局内容，无需走结算投票或局内快照重连流程。

## 宝箱猜拳

`RelayTreasureFight` 仅在本机开启时通过 `RelayRoomFeatures.Advertise` 声明可选能力。关闭时本机直接处理原版投票。旧房主沿用原版；新房主遇到未支持的在线客机时，仅向支持的客机发空结果，整房仍用原版随机。独立可靠帧复用现有游戏连接，不改变原版消息表、服务器协议或入房条件。

`LastVote` 在 `PickRelicAction.ExecuteAction` 用已确认的票和当前动作判定争抢，不使用本机预测票。等待仍属于该动作，重连沿用 `recovery.actions_pending` 门控。房主按动作编号、猜拳轮次、连接来源和席位收取每人一次选择，多组争抢同时进行。每轮限时 12 秒，超时者本次争抢余下轮次自动随机。手动最多 5 轮。没有待输入的玩家或达到上限时由原版继续随机决胜。

房主按轮次和玩家槽位发送完整手势记录。两端在同一同步器、同一批遗物上调用一次 `OnPicked`，仅在该次调用内给 `GenerateRelicFight` 提供手势，每次出拳仍消耗一次游戏随机数。原版决定胜者、补偿遗物、动画和下一轮选宝。客机只接收当前房主的结果，连续 30 秒未收到预期消息按连接超时处理，避免自行开奖导致分叉。

## 准备大厅工具

`RelayLobbyTools` 按可复用的原版界面记录当前 `StartRunLobby` 或 `LoadRunLobby`，在界面显示时挂载按钮。旧大厅的延迟挂载和清理都须核对当前实例。握手的非玩法模组清单声明 `RelayLobbyChannel` 能力，具备接收能力的玩家通过原生或中转的可靠游戏数据通道交换清单和催促。房主按传输层发送方核对席位并分发清单。点击端即时播放，房主将催促转发给其余玩家。大厅清理后丢弃迟到的大厅包。原版游戏消息编号和房间兼容版本沿用现有值。

原版界面完成打开后，`ScheduleControls` 延迟挂载附加按钮。每次挂载重新获取图标，检查 Godot 实例有效性。单个按钮外观异常时保留文字操作。本机清单不可用时标为未知，保留催促功能。清单弹窗创建失败时只撤掉本次弹窗的输入遮罩。

房间列表先调用 `JoinGameAsync`。客户端的 `join_room` 不请求 `lobbyPreview`，初始化连接时不执行预览回调。分配席位并建立控制通道后，`RelayClientInitializer.EndpointReady` 异步通知 `RelayModPreview.ObserveAsync`。预览通过独立的 `lobby_tools` 请求读取在线席位，在加入尝试结束后才创建列表页按钮。加入不等待预览，也不共享取消令牌。关闭列表或改选房间时取消旧预览，迟到的结果只有在仍属于该界面的当前尝试时才能更新界面。

关闭 `ShowModList` 时，`RelayLobbyTools` 跳过本机清单采集和上传，清单窗口仅展示已共享的条目。中转建房和加入使用可选字段 `hideModList`，服务器在清单预览中跳过关闭共享的席位。普通玩家名单继续用于房间操作。

服务器保留旧客户端的 `lobbyPreview` 响应能力，已获分配的客机可在挂接数据通道前读取预览。旧版催促由当前在线房主或客机触发，通过所在房间的控制连接分发。
