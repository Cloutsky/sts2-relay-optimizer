# 开发、测试与发布指南

## 1. 开发环境

使用 PowerShell 7、可构建 `net9.0` 的 SDK 和 .NET 9 运行时。服务器套件还需要 ASP.NET Core 9 运行时。客户端套件需要已安装的游戏，以及其数据目录内的 `sts2.dll`、`GodotSharp.dll`、`0Harmony.dll` 和 `Steamworks.NET.dll`。向 `-GameRoot` 传游戏安装根目录。源码和产物范围见 [维护索引](PROJECT.md#按需阅读)。

## 2. 日常验证

在仓库根目录执行。入口从当前工作树生成 Release 构建产物，然后使用新产物测试。

```powershell
pwsh -File tests/Verify.ps1
pwsh -File tests/Verify.ps1 -Suite Client -GameRoot 'E:\SteamLibrary\steamapps\common\Slay the Spire 2'
pwsh -File tests/Verify.ps1 -Suite All -Port 39231 -LogDirectory test-results/smoke-local
```

| 套件 | 覆盖范围 |
| --- | --- |
| `Server`（默认） | 编译服务端并启动回环服务器。Smoke 验证协议、房间与席位、私有目录和换票、控制换代、数据转发、16 人并发与第 17 人拒绝、慢端隔离、静默保留、到期清理和发送任务清理。 |
| `Client` | 编译模组并运行 Patch Probe。加载实际游戏程序集并检查 Harmony、私有字段、纯逻辑和部分适配器契约。输出的程序集版本可能与游戏发行版本不同。 |
| `All` | 两套均执行。适合控制/数据格式或客户端与服务器交接变化。 |

Smoke 默认使用空闲的 `39231`，用 `-Port` 并行跑不同端口。日志目录内保存 `server.stdout.log` 和 `server.stderr.log`，重复使用目录会覆盖这两个文件。失败时终端同时输出服务器日志末尾。测试自身的错误包含触发断言的脚本行。正常运行后关闭临时服务器并删除测试配置。

## 3. 构建可分发包

日常验证用上节入口。分发开发包时，从仓库根目录生成递增的四段快照：

```powershell
pwsh -File scripts/build.ps1 -Snapshot <当前版本.N> -GameRoot <游戏目录>
```

把占位符换成完整快照号与安装目录。输出在 `dist/beta-<快照号>/`，含模组及 Windows/Linux 自包含服务器；只需要 Windows 服务器包时可加 `-SkipLinuxServer`，模组仍会构建。用 `scripts/install-mod.ps1` 安装时先关闭游戏，并确认安装的是本轮 DLL。正式发布使用 [发布脚本](#6-一键提交与发布)。快照、发布版本和兼容号的职责见 [版本规则](VERSIONING.md)。

## 4. 专项测试与调试

### 4.1 针对指定 DLL 运行 Patch Probe

```powershell
dotnet run --project tests/PatchProbe/PatchProbe.csproj -c Release -- <游戏数据目录> <模组DLL所在目录>
```

游戏数据目录为安装目录下的 `data_sts2_windows_x86_64`。比较旧发行版与修复候选时分别提供 DLL 目录，关注对应断言。真实菜单、局内状态推进与恢复结果在实机中检查。

### 4.2 针对指定服务器运行 Relay Smoke

```powershell
pwsh -File tests/RelaySmoke.ps1 -Port 39231 -ServerExecutable <服务器exe> -CheckDataSessionCleanup -LogDirectory test-results/smoke-package
```

省略 `-ServerExecutable` 时，优先使用现有的 Release DLL，其次使用 `dist/` 下的 Windows 可执行文件。修改过源码时使用 `Verify.ps1` 重建。直接执行 `RelaySmoke.ps1` 默认保留四人并发，传 `-StressPlayers 16` 可验证扩容。单独排障可跳过空闲保留或慢端用例，报告时注明跳过项。若预期消息迟迟未到，常规 WebSocket 操作共享默认 180 秒测试期限，可用 `-WebSocketTimeoutSeconds` 调整；特定时序断言使用各自更短的等待。

### 4.3 自动化联机回归

用 PowerShell 7.4 或更高版本在仓库根目录运行，并选择与改动对应的 `-Scenario`。全局技能 `$sts2-relay-rejoin-test` 使用同一入口。

```powershell
pwsh -File tests/Invoke-RejoinTest.ps1 -Scenario Lobby -ShowWindows -HoldSeconds 30
pwsh -File tests/Invoke-RejoinTest.ps1 -Scenario LobbyReady
pwsh -File tests/Invoke-RejoinTest.ps1 -Scenario RoomFeatures
pwsh -File tests/Invoke-RejoinTest.ps1 -Scenario DecisionHistory -TimeoutSeconds 50
pwsh -File tests/Invoke-RejoinTest.ps1 -Scenario TreasureFightDisabled
pwsh -File tests/Invoke-RejoinTest.ps1 -Scenario TreasureFight -TimeoutSeconds 40
pwsh -File tests/Invoke-RejoinTest.ps1 -Scenario FourPlayerTreasureFight -TimeoutSeconds 55
pwsh -File tests/Invoke-RejoinTest.ps1 -Scenario QuickSl -TimeoutSeconds 60
pwsh -File tests/Invoke-RejoinTest.ps1 -Scenario QuickSlDisabled -TimeoutSeconds 60
pwsh -File tests/Invoke-RejoinTest.ps1 -Scenario RejoinQuickSl -TimeoutSeconds 60
pwsh -File tests/Invoke-RejoinTest.ps1 -Scenario LargeRoomQuickSl -LargeRoomPlayers 5 -TimeoutSeconds 90
pwsh -File tests/Invoke-RejoinTest.ps1 -Scenario Card -Card BODY_SLAM
pwsh -File tests/Invoke-RejoinTest.ps1 -Scenario ForcedEndTurn -Card VOID_FORM
pwsh -File tests/Invoke-RejoinTest.ps1 -Scenario FourPlayerRejoin -NormalSpeed
pwsh -File tests/Invoke-RejoinTest.ps1 -Scenario FourPlayerReturn -NormalSpeed

pwsh -File tests/Invoke-RejoinTest.ps1 -Scenario LargeRoomRejoin -TimeoutSeconds 90
pwsh -File tests/Invoke-RejoinTest.ps1 -Scenario LargeRoomRejoin -LargeRoomPlayers 8 -TimeoutSeconds 120
pwsh -File tests/Invoke-RejoinTest.ps1 -Scenario LargeRoomLoad -TimeoutSeconds 90

# 在 pwsh 中传入两个已安装模组的目录，按实际 Steam 库调整。
$workshop = 'E:\SteamLibrary\steamapps\workshop\content\2868840'
& ./tests/Invoke-RejoinTest.ps1 -Scenario LimitBreakRejoin -TimeoutSeconds 90 -ExtraMod @("$workshop\3747602295", "$workshop\3747606832")
& ./tests/Invoke-RejoinTest.ps1 -Scenario LargeRoomMismatch -TimeoutSeconds 90 -ExtraMod @("$workshop\3747602295", "$workshop\3747606832")
```

| 场景 | 验证范围 |
| --- | --- |
| `DecisionHistory` | 双实例仅房主显示历史。在隔离资料中为双方注入相同的两层历史样例，进战斗由原版自动存档。实际点击按钮，检查队友选牌、事件、药水和房主购物、升级、变牌。客机用游戏控制台领取金币，房主再次打开确认新楼层置顶，快速 SL 后核对恢复到存档记录。 |
| `Lobby` | 建房并让两端停在同一个组队选角界面。用 `-ShowWindows -HoldSeconds 30` 留出窗口检查时间。 |
| `QuickSl` / `RejoinQuickSl` / `LargeRoomQuickSl` | 房主从暂停菜单触发两次回溯，第一次从第二回合返回第一回合。核对客机没有按钮，玩家、位置、手牌、遮罩、弹窗与继续出牌的校验。第二个场景先完成真实断线重连，第三个场景启用大房且关闭断线重连。 |
| `QuickSlCancel` | 清除隔离测试客机的返回凭据，检查回溯取消后双方仍在原对局、动作恢复且遮罩已移除。 |
| `QuickSlDisabled` | 客机关闭选项，确认房主按钮禁用并显示原因。 |
| `RoomFeatures` | 用游戏网络服务和内存传输模拟 Steam 三人新局及读档。核对全员开启、原版房主或队友、单端关闭、迟到帧、原版响应无需额外等待与同席二次登记。另用两个中转实例检查设置保存、重启回读、按钮显隐及隐藏玩家是否从大厅清单和中转预览中排除。真实 Steam 好友邀请仍需多账号验证。 |
| `TreasureFightDisabled` | 客机关闭手动猜拳，双方争抢同一遗物，核对原版随机结果、胜者和入账。 |
| `LobbyReady` | 通过客机的原版按钮触发准备和取消准备，核对等待面板与两端玩家状态，停在选角。 |
| `Card -Card <ID>` | 开局后通过原版网络控制台的 `card` 命令把指定牌加入手牌，验证两端看到新增卡牌，按新增的卡牌编号打出并比较实际 Checksum。 |
| `ForcedEndTurn [-Card VOID_FORM]` | 通过相同控制台链路打出强制结束回合的牌，确认客机结束回合且两端都不能撤销。房主结束后，检查双方进入同一下一回合。 |
| `PrivateRejoin` | 在真实战斗中断开客机并从私有入口恢复，到两端对齐坐标、回合、手牌与恢复校验为止。 |
| `FirstCard` | 私有重连后打出一张已恢复的手牌并核对双方动作与 Checksum。可以用 `-Card <ID>` 指定已有手牌。 |
| `EndTurn` | 私有重连后由两端按原版结束回合，核对下一回合。 |
| `FourPlayerRejoin` | 四人局第二回合强制终止并重启一名客机。其余三人保持连接并比较出牌校验值。掉线者从私有入口回到原席位，四端核对其首张牌的校验值并进入同一下一回合。 |
| `TreasureFight`、`FourPlayerTreasureFight` | 自动加载 `RejoinDriver/TreasureFight.cs`。双实例争抢同一遗物，先同出石头再布对剪刀。四人先淘汰两人，余下两人分别选随机和等待超时。各端核对原版手势记录、胜者、遗物入账及面板关闭。 |
| `LargeRoomRejoin` | 只有房主开启内置大房。用独立缓冲区往返验证 16 席的入房回复和开局消息。实机核对目录容量、所有端的席号、开局、最后一席重启重连、出牌校验和下一回合。随后用游戏控制台跳转至篝火和宝箱，核对各端人物、休息选项和遗物槽位。 |
| `LargeRoomLoad` | 两端关闭扩容开关，先开普通双人局。仅在本次测试资料中为存档补入 14 个离线席位，将真实客机放在第 16 席。重启后验证读档自动申请 16 席、客机按身份加入、两端完整名单与顺序一致。此用例只验证读档大厅，16 个进程同时开局需另跑 `LargeRoomRejoin -LargeRoomPlayers 16`。 |
| `LargeRoomMismatch` | 两端都安装原模组和 RitsuLib，仅房主停用原模组。确认客机看到冲突说明，房主大厅及中继目录都只剩一席且仍可加入。 |
| `LimitBreakRejoin` | 全员安装 RitsuLib 和 Multiplayer Limit Break，房主仍配置内置开关。核对内置格式未启用、目录 16 席、最后一席重连、出牌和下一回合。 |
| `FourPlayerReturn` | 在同一四人场景中直接断开客机的数据套接字。在原进程回到菜单后，从「返回多人游戏」恢复，执行同样的出牌和回合断言。 |

脚本构建当前工作树，启动本机中转服务和独立资料的无 Steam 游戏实例。常规场景用两个实例，四人场景用四个，扩容重连场景默认用五个，`-LargeRoomPlayers` 可设为 5–16。实际启动同等数量的游戏进程，按本机资源选择。默认在游戏所在卷创建临时硬链接。若只能写仓库，可加 `-CopyGameFiles` 将游戏文件临时复制到本次测试目录。测试资料在准备时标记地图、战斗和洗牌教学已完成，避免无输入时教学弹窗阻塞战斗。默认无渲染并使用游戏内快速模式。渲染检查加 `-ShowWindows`，原速时序用例加 `-NormalSpeed`，指定安装用 `-GameRoot`，给各实例追加测试模组用 `-ExtraMod <模组目录>`。

终端输出一条 JSON，失败返回非零退出码。使用其中的 `logs` 找到 `result.json`、`last-state.json` 及每个进程的日志。脚本随后关闭本次启动的进程并移除临时游戏目录。独立的 Patch Probe 和 Relay Smoke 仍通过第 2 节的入口运行。

#### 增加专项场景

将 PowerShell 场景文件路径传给 `-Scenario`。可从 `tests/RejoinDriver/LobbyHelpers.ps1` 复用 `Open-TestLobby`，从 `Combat.ps1` 复用 `Start-TestCombat`、`Play-TestCard` 和 `Restore-TestClient`。需要独立编排时使用以下入口。

| 入口 | 用法 |
| --- | --- |
| `Send-Game <角色> <command> [hashtable]` | 可用 `state`、`host`、`join @{ port = $port; rejoin = $true }`、`ready @{ value = $false }`、`vote @{ col = 3; row = 0 }`、`console @{ command = 'energy 3' }`、`play @{ card = 'VOID_FORM' }`、`endTurn`、`abortDataSocket`、`return`。四人场景另有 `client2`、`client3`，五人场景再加 `client4`。 |
| `Wait-Game <角色> <等待条件说明> { param($s) ... }` | 轮询真实游戏状态，成功时返回快照，出错或超时会中止。 |
| `Restart-TestPeer <角色>` | 终止并重启指定实例，保留其测试资料。 |

需要新的原版调用或状态字段时，将一个 C# 文件传给 `-DriverExtension`。在 `RelayRejoinDriver.Driver` 的 partial 类中实现 `static partial void RegisterScenarioCommands(Dictionary<string, Func<JsonElement, Task<object?>>> commands)`，向字典登记命令后即可用 `Send-Game` 调用。命令在游戏主线程执行并返回可 JSON 序列化的数据。新场景和扩展文件可以独立维护。

#### 验证已有的详细日志

```powershell
pwsh -File tests/Assert-RejoinFirstCard.ps1 -HostLog <房主日志> -ClientLog <客机日志>
```

断言基于游戏 `0.115.0` 的详细日志。提供同一次重连的两端日志，保留到第一个出牌动作结束后。脚本从最后一次恢复确认开始，检查双方的卡牌编号、目标和实际出牌日志，拒绝被取消的动作，并比较动作后 Checksum 序号、查找状态分叉信号。序号用于关联对应动作，实际 Checksum 由游戏比较。游戏更新后如日志格式改变，先核对原版日志再更新断言。

### 4.4 发布前实机验收

用两台设备、同版本模组和服务器验证建房、加入、选角开局、双方进入对局并执行首个动作。分别验证主动退出、数据连接掉线及超时、多人存档加载、局内恢复和恢复后的首张牌。记录此次测试的网络拓扑、房间开关与结果。本机同账号双实例、回环协议测试和两台真实设备的结果分别记录。

### 日志定位

- **出现黑屏或卡加入**时，收集房主和客机同一时间段的 `godot.log` 及服务器输出。从建房/加入、数据连接、客机握手、`set_started` 到原版首个同步动作逐段确认。用服务器短房间 ID 与客机 `NetId` 对齐事件。
- **恢复被拒绝或一直等**时，先找「拒绝中途恢复」「重连快照」「中途恢复校验失败」「数据连接在恢复完成前结束」「中途恢复超时」。房主的校验失败日志含 Run 开始时间、Ready 结果、Checksum、双方房间指纹和回合指纹的匹配结果，便于定位应阅读的恢复模块。发报告时附游戏版本、模组 DLL SHA-256、服务器版本和故障时间，去除凭证与隐私信息。
- **低成本后续改进**优先沿现有日志通道实现：在数据连接换代与定向断开处记录短房间 ID、`NetId` 和非授权用的 `connectionId`；在控制断线首个原因及续接最终结果处按状态变化记录；在队列超限处汇总消息条数与字节数。逐消息日志会增加带宽与读取成本，连接生命周期事件已足够定位这些故障。

## 5. 版本管理

当前版本以根目录 `VERSION` 为客户端主版本基线。发布前必须逐项检查：

| 位置 | 用途 |
| --- | --- |
| `VERSION` | 当前客户端发布版本 |
| `SERVER_VERSION` | 当前服务器发布版本 |
| `CLIENT_VERSION` | DLL 内部上报的房间兼容版本 |
| `CHANGELOG.md` | 已发布版本记录 |
| `docs/VERSIONING.md` | 组件状态与维护规则 |
| `mod/src/RelayBuildInfo.cs` | 客户端模组版本、协议版本 |
| `sts2_relay_optimizer.json` | 游戏模组清单中的版本 |
| `scripts/build.ps1` | 校验版本并生成发布压缩包 |
| 创意工坊 `workshop.json` | 页面版本、更新说明 |
| 创意工坊 `content/sts2_relay_optimizer.json` | 玩家实际下载到的清单 |
| GitHub Release 标签与附件 | 服务器与离线包版本 |

规则：

- 普通修复同步更新 `VERSION`、模组清单和发布说明。
- 只有允许所有玩家升级房间兼容版本时，才更新 `CLIENT_VERSION` 与 `RelayBuildInfo.ModVersion`。
- 修改客户端与服务器线格式时，同步更新 `ProtocolVersion`。
- 发生协议或兼容变化、需要两端联合更新时，客户端与服务器二进制必须来自同一轮验证过的构建；普通单端发布可保留已验证的另一端版本。
- 创意工坊模组、GitHub 服务器附件和页面文字按本次受影响的渠道同步更新。
- 各组件独立发布，当前值以根目录版本文件、源码常量和发布记录为准。
- 每次发布在 `CHANGELOG.md` 追加记录，并在 `releases/` 保存实际发布的不可变副本。

## 6. 一键提交与发布

日常维护不需要手工执行版本号、复制目录、上传和 GitHub Release 的整套步骤。
在确认改动可以发布后，向 Codex 说“提交模组更新”或“发布这个修复”即可；项目
`AGENTS.md` 和全局 `$sts2-relay-release` 技能使用以下入口。

```powershell
# 在 PowerShell 7 中运行
$release = @{
    ChangeType = 'BugFix'
    Summary = '修复读档后大厅按钮消失，优化再来一把。'
    WorkshopNotes = @('修复读档后大厅按钮消失的问题', '优化了再来一把功能体验')
}
& .\scripts\release-update.ps1 @release -DryRun
```

新增功能时把 `-ChangeType` 改为 `Feature`。脚本从最近一次 `VERSION` 提交后的
差异判断模组与服务端是否改变：

- 模组改变：修补丁号或功能号，同步 `VERSION`、模组清单、创意工坊说明和更新
  记录，构建并运行测试，更新发布器 `content/`，再运行 `ModUploader.exe upload`。
  发布流程不会向游戏的 `mods` 目录复制模组文件，客户端由 Steam 创意工坊订阅更新。
- 服务器改变：更新 `SERVER_VERSION`，生成 Windows/Linux 压缩包，推送到
  `codex/automation-release` 源码分支，并创建 `server-v<版本>` GitHub Release。
- 只改服务器时不上传未变化的模组；只改模组时不创建服务器 Release。

发布模组时，`WorkshopNotes` 每项填写一句玩家能看到的变化。省略时沿用 `Summary`。脚本把新版条目放到英文介绍后「更新记录」的第一条，日期用北京时间的 `yy.M.d`，单项直接写，多项自动编号。同一版本重试时替换该条记录。

预演查看 `WorkshopEntry` 和 `WorkshopDescription`。完整说明按 UTF-8 计算，包含链接、排版标签和换行。达到或超过 8,000 字节时，`LimitReached` 为真，正式执行会在写入版本和上传前停止。通知用户已用字节数和 `BytesToTrim` 给出的最少精简量，确认方案后再继续。仅更新工坊说明也检查容量。预演通过且用户已授权发布时，执行 `& .\scripts\release-update.ps1 @release`。

发布计划列出提交文件、新建的发布归档目录和排除的工作区改动。需要随发布提交测试或
维护文档时，用 `-IncludeFiles` 指定相对仓库根目录的文件。脚本生成的更新说明等文件
如果已有待提交编辑，计划会列出冲突，待把相应文件加入计划或移开现有编辑后再正式执行。

GitHub 发布优先使用 `GH_TOKEN`/`GITHUB_TOKEN`，否则读取 Git Credential
Manager 中已有的 GitHub 凭据。创建 Release 时会先上传为草稿，全部附件成功后
才公开。

只修改创意工坊标题、描述、标签或更新说明、且不改变客户端二进制时，使用
元数据重发模式：

```powershell
pwsh -NoProfile -File .\scripts\release-update.ps1 `
  -WorkshopMetadataOnly `
  -ChangeType BugFix `
  -Summary "更新创意工坊说明与链接"
```

该模式保持 `VERSION` 不变，只重新上传当前 `workshop.json`，同步更新
`releases/workshop-<版本>/` 中的页面副本与 `SHA256SUMS.txt`，提交并推送源码
分支；不会重新构建模组或创建服务器 Release。

只有排障或局部重试时才应使用 `-SkipSteamUpload`、`-SkipGitHubRelease`、
`-SkipTests` 或 `-NoCommit`。普通修复不得改变 `CLIENT_VERSION`；若协议或房间
兼容规则改变，先确定新的 `ProtocolVersion`，再显式传入
`-ClientCompatibilityChanged -ProtocolVersion <n>`。

## 7. Steam 创意工坊工作区

发布工作区至少应保持以下结构：

```text
sts2_relay_optimizer/
  workshop.json
  image.png
  previews/                可选，每张小于 1 MB
  content/
    sts2_relay_optimizer.json
    sts2_relay_optimizer.dll
  mod_id.txt               首次成功上传后生成，必须保留
```

注意：

- `workshop.json` 控制 Steam 页面，不会进入玩家游戏目录。
- `content/` 才会作为模组内容上传。
- 根目录的 DLL/JSON 副本不会被当作发布内容，避免保留第二份易失步的副本。
- `mod_id.txt` 决定后续更新哪个创意工坊项目，丢失后可能误建新项目。
- `previews/` 不存在时保留已有附加图片；目录存在但为空时可能删除已有附加图片。

上传命令：

```powershell
cd "E:\SteamLibrary\steamapps\common\Slay the Spire 2\uploader"
.\ModUploader.exe upload -w ".\sts2_relay_optimizer"
```

PowerShell 中必须写 `.\ModUploader.exe`，不能写 `.ModUploader.exe`。

## 8. 发布器重复工作区闪退

上游 `ModUploader.exe` 是命令行工具，不是双击后打开窗口的 GUI。

不带参数直接运行时，程序会尝试在默认位置创建 `NewModWorkspace`。如果该目录已经存在，复制模板时使用“不覆盖”模式，遇到同名文件（常见为 `image.png`）会抛出：

```text
System.IO.IOException: The file ... already exists.
```

处理方式：

1. 完全关闭 `ModUploader.exe`。
2. 先备份需要保留的默认工作区。
3. 将旧的 `NewModWorkspace` 改名或移动到其他目录。
4. 后续发布直接使用 `upload -w <工作区>`，不要反复双击无参数运行。

创建新工作区时显式指定目录：

```powershell
.\ModUploader.exe new -w ".\MyNewMod"
```

不要为了逃避报错而删除 `mod_id.txt`。它是现有创意工坊项目的身份文件。

### `k_EResultTimeout`

若上传在预览图或内容阶段返回 `k_EResultTimeout`，优先检查 Steam 内容 CDN、代理和加速器，而不是重复修改文件：

- 完全退出 Steam 和发布器。
- 关闭会代理 Steam CDN 的加速器，或切换到稳定节点。
- 重新启动 Steam，确认创意工坊页面可访问。
- 测试 `fastly-partner.cdn.steampipe.steamcontent.com:443` 的连通性。
- 失败后等待一段时间再试，避免高频重试。

这不是“重复文件”异常，也不代表本地模组清单一定损坏。

## 9. 发布检查表

发布前：

- [ ] 游戏兼容版本和本次新增交付物对应的组件版本已经核对；不要求客户端与服务器强行同号。
- [ ] `VERSION`、模组清单、`build.ps1` 和 `workshop.json` 的包版本一致，`CLIENT_VERSION` 与 `RelayBuildInfo.ModVersion` 的兼容版本一致。
- [ ] 补丁探针通过。
- [ ] 服务器冒烟测试通过。
- [ ] 两台真实游戏完成联机、断线和恢复验收。
- [ ] `content/` 中只有本轮正确版本的 DLL 与清单。
- [ ] 开发测试包已使用唯一的第四位快照号，且文件名、记录和实际 DLL 哈希一致。
- [ ] 封面和附加预览图均小于 1 MB。
- [ ] `mod_id.txt` 指向正确的创意工坊项目。

发布后：

- [ ] 从创意工坊重新订阅或更新，确认下载到的版本正确。
- [ ] 从 GitHub Release 下载服务器包并实际启动。
- [ ] 核对页面中的服务器下载链接。
- [ ] 检查 Windows/Linux 附件和压缩包内容。
- [ ] 记录已知兼容版本和未验证范围。

## 10. 不要发布的内容

- 游戏 `sts2.dll`、Godot 运行库、游戏资源或反编译产物
- Steamworks 运行库、Steam 登录凭据
- 玩家配置、日志中的个人信息或服务器私密地址
- 本地测试生成的工作区备份、临时目录和构建缓存
