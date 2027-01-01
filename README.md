# 塔2联机优化/sts2 relay optimizer

《杀戮尖塔 2》服务器中转联机模组。房间控制与游戏数据都通过 HTTP/WebSocket 传输，不直接创建 TCP/UDP 套接字，也不依赖游戏原生 ENet 连接中转服务器。模组声明为不改变玩法，可与未安装本模组的 Steam 玩家互通。

本项目由三个部分组成：

| 组件 | 作用 | 使用方 |
| --- | --- | --- |
| 游戏模组 | 提供独立的自定义服务器开关、Steam/中转断线恢复、服务器设置和房间发现 | 所有联机玩家 |
| 中转服务器 | 提供 HTTP/WebSocket 房间控制与游戏数据中继 | 服务器管理员 |
| 创意工坊发布工作区 | 维护 Steam 创意工坊内容、封面与发布说明 | 项目维护者 |

## 当前状态

- 当前发布版本：`1.8.3`（决策历史与 Steam 混装优化）
- 目标游戏版本：`0.115.0`
- 当前服务器版本：`1.8.0`（纯 HTTP/WebSocket 中继）
- DLL 内部客户端兼容版本：`1.4.0`
- 中转协议版本：`4`
- GitHub 服务器发布版：`v1.8.0`
- 最低游戏版本：`0.115.0`

Steam 创意工坊发布游戏模组，服务器程序从 GitHub Release 单独下载。DLL 内部以 `1.4.0` 作为房间兼容版本。

中转房默认 4 人，房主可在设置中开启最多 16 人的超大型房间。9–16 人需要服务端 1.7.0 或更高版本。多人快速 SL 默认开启，房主可从暂停菜单带全队回到最近的自动存档，无需投票。任一玩家可在进房前关闭该功能。详见[使用指南](docs/USAGE.md)。

游戏仍处于抢先体验阶段。后续更新可能改变内部程序集并导致 Harmony 补丁失效。当前版本针对 `0.115.0` 构建。

## 快速开始

### 1. 准备中转服务器

准备一台拥有公网 IP 或域名的 Windows/Linux 服务器。服务器只需对外开放 HTTP/WebSocket 端口，默认 `39000/TCP`。

- [Windows 服务器发布包](https://github.com/Cloutsky/sts2-relay-optimizer/releases/download/server-v1.8.0/sts2_relay_server-windows-x64-1.8.0.zip)
- [Linux 服务器发布包](https://github.com/Cloutsky/sts2-relay-optimizer/releases/download/server-v1.8.0/sts2_relay_server-linux-x64-1.8.0.zip)
- [仓库内服务器归档](releases/server-v1.8.0/)

完整部署步骤见[玩家与服务器部署指南](docs/USAGE.md)。

### 2. 安装模组

从 [Steam 创意工坊](https://steamcommunity.com/sharedfiles/filedetails/?id=3851313491)订阅并启用模组。所有玩家应安装同一版本。

安装后启动游戏，在主菜单右下角打开“联机优化设置”，填写：

- 服务器公网 IP 或域名
- 服务器端口
- 联机昵称

先点击“测试连接”检查 HTTP 房间目录。实际创建或加入房间时还需建立 WebSocket 数据通道。

### 3. 开始联机

1. 房主使用与玩家相同的服务器设置创建房间。
2. 玩家打开原版的“加入”页面，从当前服务器返回的房间列表中选择房间。
3. 房间等待、角色选择、存档读取和对局界面继续使用游戏原版流程。
4. 意外断开后，启用且满足房间重连条件的客机可从私有入口尝试恢复进行中的对局。

房主不需要公网 IP，也不需要做路由器端口映射；服务器必须能从公网访问。

## 它解决什么

- 使用自建 HTTP/WebSocket 服务器中转游戏流量，减少 P2P 路径不稳定带来的卡顿或掉线。
- 只显示同一中转服务器上的可加入房间，便于固定群组使用。
- 为断开的房主连接和普通离线席位提供默认 30 秒的宽限。启用重连的客机席位使用独立的保留时长。
- 当前版本以实验性功能支持在保留席位内重新启动客户端并恢复进行中的对局。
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
- 服务器只监听 HTTP/WebSocket 端口，不需要额外开放游戏数据 UDP 端口。
- 服务器进程必须持续运行；重启后当前房间会清空。
- 玩家关闭游戏或主动离开房间时，仍按原版退出流程处理，不属于“网络恢复”范围。

## 遇到问题

先查看[玩家与服务器部署指南](docs/USAGE.md)中的连接测试和故障排查表。提交问题时建议附带：

- 游戏版本、模组版本、服务器版本
- 使用的是 Windows 还是 Linux 服务器
- “测试连接”的 HTTP 目录结果，以及实际建房或加入时的数据通道表现
- `godot.log`、服务器控制台输出或 `mod-uploader.log` 的相关片段

## 文档

- [按功能与故障定位源码和测试](docs/PROJECT.md)
- [更新记录](CHANGELOG.md)
- [版本记录与维护规则](docs/VERSIONING.md)
- [玩家与服务器部署指南](docs/USAGE.md)
- [架构与联机生命周期](docs/ARCHITECTURE.md)
- [已确认回归速查](docs/REGRESSIONS.md)
- [界面语言与中文字体](docs/LOCALIZATION.md)
- [恢复状态与约束（实验性）](docs/REJOIN.md)
- [开发、测试与发布指南](docs/DEVELOPMENT.md)
- [发布资产与校验值](releases/README.md)
- [项目源码](https://github.com/Cloutsky/sts2-relay-optimizer)
- [GitHub Releases](https://github.com/Cloutsky/sts2-relay-optimizer/releases)

## 许可证

源码采用 MIT License。项目不附带《杀戮尖塔 2》的游戏程序集、游戏资源、Steamworks 运行库或 Steam 登录凭据。
