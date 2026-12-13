# 1.4.0 网络层重构

## 目标

移除模组客户端中的原始 TCP 控制通道和客户端 UDP 隧道，改用参考大厅模组验证过的结构：

- HTTP REST：房间列表、创建、加入、离开和关闭。
- WebSocket：房间名单、暂停、关闭、过期等异步事件。
- WebSocket 游戏数据：房主与客机都实现游戏自身的 `NetHost`/`NetClient` 抽象，将二进制游戏消息封装为 WebSocket 帧。

## 协议

- 模组版本：`1.4.0`
- 客户端房间兼容版本：`1.4.0`
- 中转协议：`4`
- 旧版 `1.2.x` 服务器与旧客户端不可混用。

## 客户端变化

- `RelayApi` 改用 `HttpClient` 和 `ClientWebSocket`。
- `RelayClientRuntime` 使用 `ClientWebSocket` 连接游戏数据通道。
- 客机通过自定义 `NetClient` 将 WebSocket 帧交给游戏消息总线。
- 房主通过自定义 `NetHost` 将游戏广播和目标消息编码为 WebSocket 帧。
- 重连、状态恢复、存档修正、玩家名称和游戏补丁逻辑保持不变。
- 移除 Steam 初始化失败后继续联机的绕过。

## 服务端变化

- `RelayServer` 替换为 `WebRelayServer`。
- HTTP 控制端口默认 `39000`。
- 服务器维护房间内房主和客机数据 WebSocket，并按 NetId 路由目标消息。
- 房间目录和广播控制事件通过 HTTP/WebSocket 完成。

## 配置变化

服务器只需放行 `ListenPort/TCP`，用于 HTTP 与 WebSocket。

## 已知限制

- 双端已完成同房间握手、大厅和开赛验证；完整战斗重连仍需继续验收。
- 旧服务器和旧客户端不兼容。
- WebSocket 控制连接断开时，需要重新建立数据连接。
