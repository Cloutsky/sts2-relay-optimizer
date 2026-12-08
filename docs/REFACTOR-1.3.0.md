# 1.3.0 网络层重构

## 目标

移除模组客户端中的原始 TCP 控制通道和客户端 UDP 隧道，改用参考大厅模组验证过的结构：

- HTTP REST：房间列表、创建、加入、离开和关闭。
- WebSocket：房间名单、暂停、关闭、过期等异步事件。
- 游戏原生 ENet：客机直接连接服务器分配的 UDP 中继端口。
- 房主 UDP 隧道：只用于把本地 ENet 主机接入中转服务器。

## 协议

- 模组版本：`1.3.0`
- 客户端房间兼容版本：`1.3.0`
- 中转协议：`3`
- 旧版 `1.2.x` 服务器与旧客户端不可混用。

## 客户端变化

- `RelayApi` 改用 `HttpClient` 和 `ClientWebSocket`。
- `RelayClientRuntime` 不再创建本地 UDP 代理，也不再解析自定义客户端数据包。
- 客机通过 `ENetClientConnectionInitializer`/游戏 ENet 直接连接服务器返回的 `relayPort`。
- 房主继续通过本机 UDP 代理连接游戏自身的 ENet 主机，并向服务器中央 UDP 隧道注册。
- 重连、状态恢复、存档修正、玩家名称和游戏补丁逻辑保持不变。
- 移除 Steam 初始化失败后继续联机的绕过。

## 服务端变化

- `RelayServer` 替换为 `WebRelayServer`。
- HTTP 控制端口默认 `39000`。
- 每个客机获得 `RelayPortStart` 到 `RelayPortEnd` 范围内的独立 ENet UDP 中继端口。
- 房主通过中央 UDP 端口注册，并把游戏 ENet 数据映射到对应客机端口。
- 房间目录和广播控制事件通过 HTTP/WebSocket 完成。

## 配置变化

`relay-config.json` 新增：

- `RelayPortStart`：ENet 客户端中继起始端口，默认 `39001`。
- `RelayPortEnd`：ENet 客户端中继结束端口，默认 `39149`。

服务器需要放行：

- `ListenPort/TCP`：HTTP 与 WebSocket。
- `ListenPort/UDP`：房主隧道。
- `RelayPortStart-RelayPortEnd/UDP`：客机 ENet 中继。

## 已知限制

- 本轮未进行游戏内双端连接测试。
- 旧服务器和旧客户端不兼容。
- 如果云端安全组只放行一个端口，ENet 客机中继会连接失败。
