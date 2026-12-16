# 2026-12-16 选角后开局黑屏与全房断线排查记录

## 结论

“选角结束并点击开始后，房主停在黑屏，其他玩家连接中断”的直接根因在客户端
网络适配器：游戏进入 Run 时调用 `NetHost.SetHostIsClosed(true)` 隐藏大厅，
但 `WebSocketNetHost` 把这个调用实现成了关闭房主 WebSocket 数据通道。

游戏基类契约明确说明 `SetHostIsClosed(true)` 只表示“大厅不再接受新玩家，现有
连接不受影响”。ENet 的实现是空操作，Steam 实现只是把大厅类型改为 Private。
当前模组却调用 `_data.Close("host_closed")`，因此在 `LobbyBeginRunMessage`
发出后立即切断房主数据连接。主动关闭又比底层意外关闭更隐蔽：旧数据适配器不会
向游戏回调关闭事件，房主端仍误以为自己在线，随后所有同步帧都被丢弃，最终永久
停在 `CombatStateSynchronizer.WaitForSync`；客机则先收到关闭并中断。

对实际发布的 1.5.1 模组 DLL 运行新增契约探针得到：

```text
host-close-preserves-data=False
transport-disconnect-contracts=False
```

被测旧 DLL 与本轮开始时 `dist/sts2_relay_optimizer/` 以及游戏模组目录中的
1.5.1 安装文件字节一致，SHA-256 为
`3EBBB75FD1181CD45B5226144E6DA2022BC91FBBA08EE5627E2569E2566B8000`。

修复后的相同探针为：

```text
host-close-preserves-data=True
transport-disconnect-contracts=True
```

这说明该问题不依赖公网服务器日志，也不只是概率竞态：旧的发布 DLL 本身就不满足
游戏定义的主机生命周期契约。上一轮评测只检查了“方法能定位、常规连接可建立”，
没有检查这类基类契约，因此该缺陷能够漏过。

在此根因之外，本轮继续审计又确认并修复了下列会放大故障或产生同症状的缺陷：

1. 服务端把“最近没有应用层消息”误认为“WebSocket 已离线”，在线加载中的客机
   会在宽限期后被误删。
2. 服务端向一个慢客机同步写数据会阻塞整个房间；写超时异常还可能终止房主的接收
   循环。
3. 服务端和客户端数据队列使用 `DropWrite`，满载时会静默丢失关键消息。
4. 客户端在本地主动断线或握手失败时没有按 ENet/Steam 契约回调游戏断开事件，
   并且只对 5 个错误值发送离房请求，其他终止性失败会留下幽灵席位。
5. 客户端异常关闭后不回收 runtime，控制通道和发送循环可能继续存在。
6. 已离开或已过期玩家的旧数据 WebSocket 仍能向房主注入帧；过期客机的控制通道
   也没有收到 `client_expired` 并被关闭。

这些修复都没有改变线协议、房间兼容版本或游戏玩法状态。

## 为什么上轮评测没有发现

上轮验证主要有三个盲区：

1. Patch Probe 只确认 Harmony 目标和若干数据结构存在，没有执行 `NetHost` /
   `NetClient` 的抽象方法契约。`SetHostIsClosed` 方法存在、编译也成功，但实现
   语义与游戏要求相反。
2. 自动双实例只验证最终能进入战斗，没有断言开局瞬间的传输状态；若测试使用了带
   临时观测代码或临时改动的开发 DLL，结果不能代表最终 `dist` DLL。发布物必须在
   不带任何开发钩子的情况下重新跑契约探针和真实开局。
3. 协议冒烟没有覆盖“连接仍在线但暂时无消息”“单个目标接收停顿”“离房后旧
   socket 再次发送”“重连保留时间到期”“关闭帧握手不完整”等失败路径。

因此本轮不仅增加正常连接测试，还把已发布旧 DLL 和旧服务端直接作为负向基线；
新测试必须在旧产物上失败、在候选产物上通过，避免再次出现“测试通过但发布物有
致命契约错误”。

## 现场证据

问题发生时的房主日志显示了完整卡点：

```text
[INFO] Embarking on a multiplayer run.
[DEBUG] [CombatStateSynchronizer] Broadcasting combat sync message to all peers
[DEBUG] [CombatStateSynchronizer] Waiting to receive all sync messages from all clients
```

随后约 12 秒的三名客机心跳统计都接近完全丢包：

```text
[DEBUG] [NetQualityTracker] Connection statistics at 12:23:21:
        7658888577820615484 - Ping: 101.32879. Packet Loss: 0.9999997.
        2626593481920763021 - Ping: 83.3817. Packet Loss: 0.9999981.
        130917144245108430 - Ping: 60.241505. Packet Loss: 0.9999981.
```

同一段日志中没有任何 `Received sync player message`，说明房主没有收到客机的
开局同步数据。`NetQualityTracker` 的丢包值由连续心跳超时累积而来，表现与“客机
仍在加载，游戏主线程没有处理网络消息”一致；这不等于底层 WebSocket 已经关闭。

成功开局的历史自动化日志提供了对照：客机进入 Run 后会先执行角色和公共资源预加载，
通常在数秒后发送 `CombatStateSynchronizer` 同步消息。资源较多或机器较慢时，这段
无游戏消息窗口会更长。服务器不应把这段正常加载窗口判为掉线。

同一台房主随后关闭自定义中转、改走 Steam 原版路径，仍使用同一套模组和四名玩家，
日志记录到正常完成开局同步：

```text
[DEBUG] [CombatStateSynchronizer] Received sync player message from 76561198707982461
[DEBUG] [CombatStateSynchronizer] Received sync player message from 76561199819988192
[DEBUG] [CombatStateSynchronizer] Received sync player message from 76561199534720827
[DEBUG] [CombatStateSynchronizer] All player data received. Sending RNG sync message to all peers
[DEBUG] [RunLocationTargetedMessageBuffer] Run location changed to act 0 coord (3, 0) room 0
```

Steam 路径同样出现了 `RitsuLib` 缺少 peer capability 的警告，也使用了相同的自定义
角色、卡牌和皮肤模组，但能够完成开局。这把问题范围从“某个玩法模组或角色进入 Run
失败”缩小到了中转传输及其服务器会话处理。

## 附加问题一：在线但静默的客机被误删

旧状态循环只检查：

```csharp
if ((DateTime.UtcNow - client.LastSeen).TotalSeconds >
    reservationSeconds)
```

`client.LastSeen` 只在收到该客机的二进制游戏帧时更新，不包含 WebSocket 协议层
心跳，也不代表连接是否仍打开。未启用重连时，`reservationSeconds` 等于
`GraceSeconds`，默认仅 30 秒；客机即使仍保持 WebSocket 在线，只要开局加载超过
该窗口就会被删除席位。

修复后的规则：

- 仅当 `client.Data == null`，即数据连接确实已经断开后，才开始计算席位过期。
- 数据连接断开时先把 `LastSeen` 更新为实际关闭时间，再开始重连保留倒计时。
- 仍保持打开的 WebSocket 不受应用层静默时间影响；底层失联由 WebSocket 保活和
  断开回调处理。

协议级回归中，房间设置为 5 秒宽限，客机保持数据 WebSocket 在线且 7 秒不发送任何
游戏帧，随后仍需保留在名单中并能接收房主转发的数据。

对照结果：

- 已发布的 1.5.0 服务端：用例失败，报错为
  `Server expired a connected client that was temporarily silent.`
- 修复版服务端：用例通过，静默客机仍可继续收包。

## 附加问题二：单个慢客机拖垮整间房

旧版 `RouteDataAsync` 直接等待目标客机的
`DataSession.SendBinaryAsync`。发送队列达到 10 秒上限时会抛出异常；该异常没有被
单目标转发边界捕获，而是一直返回到房主的数据接收循环，最终由外层 `catch` 结束
房主会话。一个慢客机因此变成全房故障。即使异常最终被捕获，房主循环也会在等待
该目标期间停止读取后面的帧，造成所有其他玩家最多 10 秒的队头阻塞。

修复后的发送路径：

- 每个目标 `DataSession` 的发送有明确成功/失败结果。
- 房主和客机收到的每一帧只负责把数据放入各自目标的独立发送队列，接收循环不再
  等待另一个玩家的网络写入完成；同一目标内部仍按入队顺序发送。
- 写超时、队列满载或底层发送失败时，只中止该目标的数据连接。
- 单目标转发异常被限制在当前帧内，不结束发送者的接收循环。
- 房主仍收到该慢客机的 `peer_disconnected`，可以按原版逻辑将其移出同步等待；
  其他健康客机继续使用原房间。

为了验证这一点，测试使用原始 TCP 完成 WebSocket 握手，设置很小的接收缓冲区，
握手后完全不再读取数据，再让房主连续发送两个 24 MiB 定向帧，强制触发服务器写背压
与 10 秒超时。慢客机仍在超时窗口内时，房主立即向健康客机发送一个测试帧；健康
客机必须在 3 秒内收到。超过 10 秒后，房主还必须收到慢客机的 `peer_disconnected`：

- 已发布的 1.5.0 服务端：健康客机在 3 秒内收不到测试帧，出现队头阻塞；延长等待后
  还会观察到房主 WebSocket 被服务器关闭。
- 修复版服务端：慢客机尚未超时时健康客机就立即收到测试帧；超时后慢客机被单独隔离
  并通知房主，房主和健康客机继续使用原房间。

该场景在最初的测试版本中只发送一个 24 MiB 帧，旧服务端也能“通过”，因为没有
真正触发写背压。改为原始 TCP 静默对端与双帧后，旧版稳定失败、修复版稳定通过，
因此当前结论不依赖未真正触发故障的伪通过结果。

## 附加问题三：队列满载时静默丢弃

客户端和服务端原来的有界队列配置为：

```csharp
FullMode = BoundedChannelFullMode.DropWrite
```

`DropWrite` 下 `TryWrite` 可能成功返回，但消息实际已被丢弃，等待完成通知的任务
也不会完成。开局同步、重连快照或动作消息一旦落入此窗口，会表现为对端一直等待或
状态分叉，而且日志中没有明显写入异常。

修复后改为 `FullMode.Wait`，并用 `TryWrite` 的返回值判断是否入队：

- 队列有空位：正常入队并等待发送完成。
- 队列已满：不入队，直接中止当前数据连接，让上层进入明确的断线处理。
- 不再出现“调用成功但消息消失”的第三种状态。

## 附加问题四：客户端断开契约不完整

ENet 与 Steam 客户端在主动断开时都会回调本地
`OnDisconnectedFromHost(..., selfInitiated: true)`，主机在 `StopHost` 时也会回调
`OnDisconnected`。旧 WebSocket 适配器没有回调：

- 游戏层可能仍把连接视为已建立，后续菜单或重连状态依赖不同步。
- 旧判定函数名为 `IsIntentionalDisconnect`，只覆盖 Quit、QuitGameOver、
  HostAbandoned、Kicked、CancelledJoin 五个值。
- 版本不一致、模组不一致、房间已满、Run 已开始、InvalidJoin、StateDivergence
  等终止性失败不会发送 `leave_room`。服务器因此保留一个已经不可能恢复的席位，
  在默认重连保留时间内显示幽灵玩家并占用 NetId。

修复后：

- 所有本地主动断开都按游戏契约回调一次，且重复关闭不会重复通知。
- Quit、正常结束、HostAbandoned、Kicked、所有 100–199 类加入/握手拒绝、握手
  状态分叉和 FailedToHost/SecureConnectionFailed 立即离房并撤销重连凭证。
- NoInternet、Timeout、InternalError、UnknownNetworkError、RateLimited、
  TryAgainLater 仍保留席位，允许网络恢复或客户端重启后重连。
- 连接断开后 `GetRawLobbyIdentifier()` 返回 `null`，与原生实现一致，避免已经
  离房仍向 Steam 报告旧房间号。

新增 Patch Probe 直接对已发布 DLL 和修复 DLL 执行这些行为，而不只是检查方法
是否存在。旧 DLL 为 `transport-disconnect-contracts=False`，修复版为 `True`。

## 附加问题五：会话清理和旧 socket 隔离

继续检查客户端和服务器退出路径后还确认：

1. 客户端数据连接意外关闭后，`WebSocketNetClient` 只更新了连接标志，没有释放
   `RelayClientRuntime`；控制 WebSocket、发送循环和重连状态可能继续存活。
2. 客户端本地关闭时先取消接收循环，因此可能吞掉关闭通知；远端关闭后再次 dispose
   时，旧 `_closed` 状态还可能留下未取消的发送任务。
3. 服务端 `leave_room` 只从房间删除对象和字典映射，没有关闭客户端残留的数据
   WebSocket；路由层也没有验证 sender 是否仍是房间当前会话，旧 socket 可以继续
   向房主注入二进制帧。
4. 重连席位过期时，服务端只从 `room.Clients` 删除对象，随后广播事件时已不包括
   被删玩家的控制会话，所以该玩家既收不到 `client_expired`，控制 WebSocket 也
   不会被主动关闭。
5. 服务器收到客户端 Close 帧后直接退出接收循环并 dispose，未完成 WebSocket 关闭
   握手；客户端控制连接和服务端主动关闭也有同类问题，导致对端等待关闭超时。

对应修复：

- 数据连接无论本端还是远端终止，都向 `Update` 投递终止事件；适配器只通知一次，
  并在异常断开后异步释放整个客户端 runtime。
- 服务端路由同时校验 host/client 的 `DataSession` 引用仍属于房间当前会话；离房
  会立刻关闭旧数据通道。
- 席位过期时会直接向过期控制会话发送 `client_expired` 并关闭它；客户端收到针对
  自己 NetId 的事件后删除重连凭证并关闭数据连接。
- 客户端与服务端在收到 Close 帧时回复关闭握手，控制连接使用 `CloseOutputAsync`，
  避免等待一个已经不再读取的对端直到两秒超时。

## 自动化验证

运行：

```powershell
dotnet build .\server\Sts2RelayServer.csproj -c Release
dotnet build .\mod\Sts2RelayOptimizer.csproj -c Release `
  -p:Sts2DataDir="E:\SteamLibrary\steamapps\common\Slay the Spire 2\data_sts2_windows_x86_64"
pwsh .\tests\RelaySmoke.ps1 -Port 39231
dotnet run --project .\tests\PatchProbe\PatchProbe.csproj -- `
  "E:\SteamLibrary\steamapps\common\Slay the Spire 2\data_sts2_windows_x86_64" `
  ".\mod\bin\Release\net9.0"
```

当前验证结果：

旧服务端对照使用
`releases/server-v1.5.0/sts2_relay_server-windows-x64-1.5.0.zip`；
旧客户端 DLL 对照使用本轮修改前的 `dist/sts2_relay_optimizer`。修复版使用当前
源码的 Release 构建。

| 验证 | 结果 |
| --- | --- |
| 服务端 Release 构建 | 通过，0 警告、0 错误 |
| 模组 Release 构建 | 通过，0 警告、0 错误 |
| 协议冒烟测试 | 通过，包含四玩家转发、静默在线、慢客机隔离、离房旧 socket 拒绝、过期通知、关闭握手、重连和关房 |
| 游戏程序集 Patch Probe | 通过，游戏 `0.115.0` 上 30 个补丁目标有效 |
| 旧模组 `SetHostIsClosed` 契约 | 失败：关闭了房主数据通道 |
| 新模组 `SetHostIsClosed` 契约 | 通过：只更新房间展示状态，数据通道保持在线 |
| 旧模组断开契约 | 失败：本地不回调、终止性错误不完整离房 |
| 新模组断开契约 | 通过：本端回调、完整错误分类、断线后清空 lobby 标识 |
| 旧版静默在线对照 | 失败，证明能捕获原缺陷 |
| 旧版慢客机对照 | 健康客机被慢目标阻塞并超时；延长等待可观察到房主连接被终止 |
| 旧版离房残留 socket 对照 | 失败：已离房 socket 仍能向房主注入帧 |
| 修复版静默在线对照 | 通过 |
| 修复版慢客机对照 | 通过，房主与健康客机继续中继 |
| 修复版离房残留 socket 对照 | 通过：旧会话被拒绝并关闭 |
| 修复版过期通知对照 | 通过：过期控制连接收到 `client_expired` |

## 兼容性与部署

- `ProtocolVersion` 保持 `4`。
- `CLIENT_VERSION` 保持 `1.4.0`。
- 线格式、控制消息字段和重连快照格式均未改变。
- 本次直接根因在客户端 DLL，因此必须更新所有客户端；服务端同时存在已复现的
  放大与清理缺陷，也必须部署修复版服务端。
- 不需要为了这些修复提升房间兼容基线，但不能继续使用旧的 1.5.1 客户端 DLL
  或旧 1.5.0 服务端进行客户演示。

## 明日演示前仍需完成

既有的客户端契约探针和协议级故障注入已经证明缺陷可复现且修复有效。客户端现场
演示仍必须补做一次真实双实例或三实例验收，重点观察：

1. 所有实例连接到本轮构建的同一台服务器。
2. 完成选角并点击开始后，房主在 10 秒内进入地图，客机同时进入同一 Run。
3. 房主日志出现客机同步数据，且不再长期停在
   `CombatStateSynchronizer WaitForSync`。
4. 三名客机场景下，任一客机暂时卡顿或被强制挂起，其余两人与房主仍能继续。

生成记录时工作区内已有用户正在游玩的 `SlayTheSpire2` 实例，因此没有强行关闭它
来启动隔离双实例；这项真实游戏验收应在关闭该实例后完成。
