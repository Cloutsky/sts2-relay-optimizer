# 1.4.4 发布前审计

## 已完成的发布阻断修复

- HTTP 控制请求最大 1 MiB。
- 控制 WebSocket 单条消息最大 1 MiB。
- 游戏数据 WebSocket 单条消息最大 64 MiB。
- 客户端 HTTP 控制响应最大 8 MiB。
- 服务端和客户端发送队列均有容量上限；队列满时主动断开，避免无限增长。
- 单次 WebSocket 发送超过 10 秒未完成时中止连接，避免慢客户端阻塞房间状态循环。
- WebSocket 正常关闭最多等待 2 秒，超时强制中止，避免退出时卡死。
- 客机主动退出会发送 `leave_room`，不会继续占用重连席位。
- 房主关房时广播 `room_closed` 后释放客机控制 WebSocket。
- 房间级重连能力、旧连接隔离、重复 NetId、房主超时和模组版本检查均有协议回归。
- 自动协议回归已覆盖 1 房主 + 3 客机并发收发，以及替换旧数据连接后继续收发。

## 自动验证

```powershell
dotnet build .\mod\Sts2RelayOptimizer.csproj -c Release `
  "-p:Sts2DataDir=E:\SteamLibrary\steamapps\common\Slay the Spire 2\data_sts2_windows_x86_64"
dotnet build .\server\Sts2RelayServer.csproj -c Release
dotnet build .\tests\PatchProbe\PatchProbe.csproj -c Release
dotnet run --no-build --project .\tests\PatchProbe\PatchProbe.csproj -c Release -- `
  "E:\SteamLibrary\steamapps\common\Slay the Spire 2\data_sts2_windows_x86_64" `
  ".\mod\bin\Release\net9.0"
pwsh .\tests\RelaySmoke.ps1 -Port 39231
```

## 发布前仍需完成

1. 关闭当前游戏进程，安装本轮 DLL。
2. 运行双客户端真实战斗断线、私密重连和恢复后首张牌回归。
3. 至少运行一次 4 人长时间加入、离开、重连和关房压测。
4. 验证中文与英语界面、简体中文字体没有缺字或布局溢出。
5. 验证 Steam 原版房主 + 仅客机安装模组、仅房主安装模组两种组合。
6. 生成带第四位快照号的开发测试包并记录 SHA-256。
7. 用户明确要求发布后，才能使用 `sts2-relay-release` 执行上传、归档、提交和 Release。

## 发布结果

`1.5.0` 已于 2026-12-13 发布到 Steam 创意工坊和 GitHub Releases。发布前通过自动构建、Patch Probe、协议冒烟和四人并发中继测试；真实游戏内双客户端重连和视觉验收仍未作为本次发布阻断项执行，后续反馈应优先关注断线恢复与四人大厅场景。
