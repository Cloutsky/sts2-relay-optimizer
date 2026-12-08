# 杀戮尖塔 2 联机优化

《杀戮尖塔 2》服务器中转联机模组。它使用 HTTP/WebSocket 管理房间，并让客户端通过游戏原生 ENet 连接中转服务器；房主负责把本地 ENet 流量隧道到服务器，降低对 Steam 好友大厅与点对点连接的依赖。

本项目由三个部分组成：

| 组件 | 作用 | 使用方 |
| --- | --- | --- |
| 游戏模组 | 提供独立的自定义服务器开关、Steam/中转断线恢复、服务器设置和房间发现 | 所有联机玩家 |
| 中转服务器 | 提供 HTTP/WebSocket 房间控制，并为每个客户端分配 ENet 中继端口 | 服务器管理员 |
| 创意工坊发布工作区 | 维护 Steam 创意工坊内容、封面与发布说明 | 项目维护者 |

## 当前状态

- 开发工作区目标版本：`1.2.0`（尚未发布）
- 已验证游戏版本：`0.114.0`
- 当前开发版本：`1.3.0`（HTTP/WebSocket + ENet 中继）
- DLL 内部客户端兼容版本：`1.3.0`
- GitHub 服务器发布版：`v1.3.0`
- 最低模组清单版本：`0.114.0`

Steam 创意工坊只发布游戏模组，服务器程序需要从 GitHub Release 单独下载。`1.1.1` 是创意工坊发布包版本，DLL 内部仍以 `1.1.0` 作为房间兼容版本；这两个字段承担不同职责，不能为了“看起来一致”而强行统一。

游戏仍处于抢先体验阶段。`0.114.0` 之后的游戏更新可能改变内部程序集，导致 Harmony 补丁失效；不能在未重新测试的情况下把“0.114.0+”当作兼容承诺。

## 快速开始

### 1. 准备中转服务器

准备一台拥有公网 IP 或域名的 Windows/Linux 服务器。HTTP/WebSocket 使用 `39000/TCP`，ENet 中继使用 `39000/udp` 与配置中的 RelayPortStart-End 范围。

- [Windows 服务器发布包](https://github.com/Cloutsky/sts2-relay-optimizer/releases/download/v1.1.0/sts2_relay_server-windows-x64-1.1.0.zip)
- [Linux 服务器发布包](https://github.com/Cloutsky/sts2-relay-optimizer/releases/download/v1.1.0/sts2_relay_server-linux-x64-1.1.0.zip)
- [仓库内服务器归档](releases/server-v1.1.0/)

完整部署步骤见[玩家与服务器部署指南](docs/USAGE.md)。

### 2. 安装模组

从 [Steam 创意工坊](https://steamcommunity.com/sharedfiles/filedetails/?id=3851313491)订阅并启用模组。所有玩家应安装同一版本。

安装后启动游戏，在主菜单右下角打开“联机优化设置”，填写：

- 服务器公网 IP 或域名
- 服务器端口
- 联机昵称

先点击“测试连接”。服务器返回 HTTP 控制面和 ENet 中继配置可用后，才适合继续创建或加入房间。

### 3. 开始联机

1. 房主使用与玩家相同的服务器设置创建房间。
2. 玩家打开原版的“加入”页面，从当前服务器返回的房间列表中选择房间。
3. 房间等待、角色选择、存档读取和对局界面继续使用游戏原版流程。
4. 短暂断网时，游戏会暂停并显示原版网络等待界面；网络恢复后继续。

房主不需要公网 IP，也不需要做路由器端口映射；服务器必须能从公网访问。

## 它解决什么

- 使用自建服务器中转游戏流量，减少 P2P 路径不稳定带来的卡顿或掉线。
- 只显示同一中转服务器上的可加入房间，便于固定群组使用。
- 玩家短暂断网时暂停房间，而不是立即让整局失去响应。
- 默认提供 30 秒重连宽限，超时后按原版逻辑移除断线玩家。
- 开发版支持在保留席位内重新启动客户端并恢复进行中的对局。
- 保留原版建房、房间等待和局内界面。
- 支持把原 Steam 多人存档中的玩家槽位迁移到中转联机流程。

## 它不是什么

- 不是 VPN，也不会代理 Steam、浏览器或其他游戏流量。
- 不会绕过游戏冷启动所需的 Steam/兼容层环境。模组加载后，联机路径不检查 Steam 好友关系和联机所有权。
- 不包含服务器租赁、房间持久化或账号系统。
- 不解锁 DLC、角色、卡牌或其他游戏内容。
- 不是抗主动中间人攻击的认证系统。服务器和管理员仍处于信任边界内。

## 运行要求

- 同一房间的玩家使用相同的游戏版本、模组版本、服务器地址和端口。
- 服务器监听 HTTP 控制端口，并在 RelayPortStart-End 范围监听 ENet UDP 中继端口。
- 服务器进程必须持续运行；重启后当前房间会清空。
- 玩家关闭游戏或主动离开房间时，仍按原版退出流程处理，不属于“网络恢复”范围。

## 遇到问题

先查看[玩家与服务器部署指南](docs/USAGE.md)中的连接测试和故障排查表。提交问题时建议附带：

- 游戏版本、模组版本、服务器版本
- 使用的是 Windows 还是 Linux 服务器
- “测试连接”的 HTTP/ENet 结果
- `godot.log`、服务器控制台输出或 `mod-uploader.log` 的相关片段

## 文档

- [更新记录](CHANGELOG.md)
- [版本记录与维护规则](docs/VERSIONING.md)
- [玩家与服务器部署指南](docs/USAGE.md)
- [架构、协议与恢复机制](docs/ARCHITECTURE.md)
- [进行中对局恢复（开发版）](docs/REJOIN.md)
- [中途恢复状态审计](docs/RECOVERY-STATE-AUDIT.md)
- [开发、测试与发布指南](docs/DEVELOPMENT.md)
- [发布资产与校验值](releases/README.md)
- [项目源码](https://github.com/Cloutsky/sts2-relay-optimizer)
- [GitHub Releases](https://github.com/Cloutsky/sts2-relay-optimizer/releases)

## 许可证

源码采用 MIT License。项目不附带《杀戮尖塔 2》的游戏程序集、游戏资源、Steamworks 运行库或 Steam 登录凭据。
