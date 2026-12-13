# 1.4.1 稳定性修复计划

本轮以“先消除错误连接和身份归属，再改善可观测性”为原则，不改变
`ProtocolVersion = 4`、客户端房间兼容版本 `1.4.0` 或存档格式。

## P0：已完成

| 问题 | 根因 | 修复 |
| --- | --- | --- |
| 重连后新会话立即中断 | 被替换的旧数据 WebSocket 退出时仍通知房主 `peer_disconnected` | 只有当前会话可以移除玩家并发送断线事件 |
| 重复玩家互相顶号 | 服务器允许未带重连凭证的重复 `ClientNetId` | 拒绝重复玩家 ID |
| 数据通道关闭后永久加载 | 客户端等待 `data_ready` 才开始握手，提前关闭不会触发失败 | WebSocket 建立后立即开始握手，并始终传播关闭事件 |
| 房间未开局却显示“重连” | 只要存在客机席位就使用重连标签 | 仅进行中且可恢复的房间显示“重连” |
| 徽章和统计归错玩家 | 保存前交换整个运行的玩家 NetId，实时 UI 与历史 ID 不一致 | 保持运行内 NetId 稳定，通过本机身份账本完成归因 |
| 玩家名称显示为数字 | 客户端不消费 `roster`，名称目录缺少远端玩家 | 加入响应和控制事件均同步玩家名称，并拒绝把 NetId 注册为名称 |
| 关闭本模组后不能加入原版房主 | 清单声明 `affects_gameplay: true` | 清单改为 `false`，握手层再强制归入非玩法模组 |
| 房主掉线后产生幽灵房间 | 服务器没有房主数据连接超时 | 超过断线宽限后关闭房间，并停止接受新加入 |
| 部分连接在高并发时丢序 | WebSocket 发送任务由多个 fire-and-forget 调用竞争信号量 | 每个数据连接使用单一有序发送队列 |
| 玩家并发加入时服务器遍历冲突 | 构建 roster 时未统一加锁 | roster 快照在服务器房间锁内生成 |

## P1：继续验证

- 使用 4 个独立客户端进行长时间加入、离开、重连和连续开房压测。
- 在丢包、延迟抖动和代理断开场景下验证控制连接恢复、房间关闭和凭证轮换。
- 自动构造通关数据，逐玩家核对伤害、治疗、金币、牌组和徽章归属。
- 为真实 Steam 房主、仅客机安装模组、仅房主安装模组三种组合增加手工验收记录。
- 为服务器增加可选的落盘日志与日志轮转；当前阶段先保证控制台生命周期日志完整。

## 验收命令

```powershell
dotnet build .\mod\Sts2RelayOptimizer.csproj -c Release `
  "-p:Sts2DataDir=E:\SteamLibrary\steamapps\common\Slay the Spire 2\data_sts2_windows_x86_64"
dotnet build .\server\Sts2RelayServer.csproj -c Release
dotnet run --project .\tests\PatchProbe\PatchProbe.csproj -c Release -- `
  "E:\SteamLibrary\steamapps\common\Slay the Spire 2\data_sts2_windows_x86_64" `
  ".\mod\bin\Release\net9.0"
pwsh .\tests\RelaySmoke.ps1 -Port 39231
```
