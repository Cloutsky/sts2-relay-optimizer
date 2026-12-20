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

1. **创建与加入**。房主数据连接就绪后房间才可加入。加入先分配席位，再挂接连接。服务端先把 `peer_connected` 送往房主数据通道，客机收到 `data_ready` 后才进入原版握手。可选 `joinRequestId` 允许同一次 HTTP 加入在短窗内重试，数据挂接后结束这次重试资格。
2. **开局**。`WebSocketNetHost.SetHostIsClosed` 更新大厅标志，`StartedStateLoopAsync` 等 `set_started` 确认后才记下已同步状态。游戏数据连接继续服务同一 Run。开局房间只对具备有效重连资格的请求可见。
3. **离线与结束**。以数据会话实际断开作为离线计时起点。在线静默仍保留席位。意外断开按宽限或重连预留期清理，主动离房按退出处理，房主关房或超时则回收整个房间。当前服务端 `network_state` 发送未暂停，局内恢复暂停由游戏端协调。
4. **连接换代**。`NetId` 标记玩法身份，控制令牌授权升级，`connectionId` 区分同一席位的新旧数据连接，重连票用于私有发现和重新入席。升级后在服务器锁内重新校验当前房间、席位、令牌。路由、断开和异步收尾须核对当前实例。支持 `connectionId` 的房主按代际踢人，老端点省略时保留协议 4 的旧寻址行为。

房主与全部在席客机共同决定中转房间能否恢复，缺少能力字段按关闭处理。改变协议或房间兼容时交叉核对 `RelayBuildInfo`、`WebRelayServer`、`CLIENT_VERSION`、两端消息和 [版本规则](VERSIONING.md)。

## 准备大厅工具

`RelayLobbyTools` 按原版 `StartRunLobby` 和 `LoadRunLobby` 的生命周期挂载。握手的非玩法模组清单声明 `RelayLobbyChannel` 能力，具备接收能力的玩家通过原生或中转的可靠游戏数据通道交换清单和催促。房主按传输层发送方核对席位并分发清单。点击端即时播放，房主将催促转发给其余玩家。大厅清理后丢弃迟到的大厅包。原版游戏消息编号和房间兼容版本沿用现有值。

中转控制接口 `lobby_tools` 供加入预览和旧版客户端使用。已获分配的客机可在挂接数据通道前登记自己的清单和读取预览，目录只列出当前在线席位。旧版催促由当前在线房主或客机触发，通过所在房间的控制连接分发。
