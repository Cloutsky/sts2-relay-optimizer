# 开发、测试与发布指南

本文面向维护者，覆盖本地构建、补丁验证、服务器冒烟测试、版本同步和 Steam 创意工坊发布。

## 1. 开发环境

需要：

- Windows 开发机
- .NET 9 SDK
- PowerShell
- 一份可正常加载模组的《杀戮尖塔 2》
- 游戏数据目录中的 `sts2.dll`、`GodotSharp.dll`、`0Harmony.dll` 和 `Steamworks.NET.dll`
- 发布创意工坊时需要 Steam 客户端和已登录账号

项目不提交游戏程序集、游戏资源、Steamworks 运行库和登录凭据。

## 2. 目录结构

```text
mod/                   游戏模组源码
server/                中转服务器源码
tests/                 补丁探针与服务器冒烟测试
scripts/               构建、安装和服务器启动脚本
sts2_relay_optimizer.json
docs/                  项目文档
dist/                  构建产物，不提交源码仓库
```

`SERVER_VERSION` 独立记录 GitHub 服务器发布版本。模组与服务器分别通过 Steam
创意工坊和 GitHub Release 分发，因此不能假设两边版本号必须相同。

## 3. 构建

在项目根目录执行：

```powershell
pwsh .\scripts\build.ps1 -GameRoot "E:\SteamLibrary\steamapps\common\Slay the Spire 2"
```

脚本会：

1. 编译模组并输出 `dist/sts2_relay_optimizer/`。
2. 发布 Windows x64 自包含服务器。
3. 发布 Linux x64 自包含服务器。
4. 生成模组、Windows 服务器和 Linux 服务器压缩包。

只构建 Windows 服务器：

```powershell
pwsh .\scripts\build.ps1 `
  -GameRoot "E:\SteamLibrary\steamapps\common\Slay the Spire 2" `
  -SkipLinuxServer
```

构建输出到模组前，必须完全关闭游戏。安装构建产物：

```powershell
pwsh .\scripts\install-mod.ps1 `
  -GameRoot "E:\SteamLibrary\steamapps\common\Slay the Spire 2"
```

也可以手动复制 `dist/sts2_relay_optimizer/` 到：

```text
<游戏目录>/mods/sts2_relay_optimizer/
```

### 3.1 开发快照版本

为了避免多轮测试使用同名压缩包，每个可分发的开发构建都必须带第四位快照号：

```text
beta 1.2.0.1
beta 1.2.0.2
beta 1.2.0.3
```

- `VERSION`、游戏模组清单和正式发布记录继续使用三位版本 `1.2.0`。
- 每次重新生成开发压缩包，即使源码没有变化，也递增快照号。
- 压缩包命名为
  `sts2_relay_optimizer-beta-1.2.0.<快照号>.zip`，不得覆盖已经交付的包。
- 每轮测试记录快照号、构建时间、DLL SHA-256 和压缩包 SHA-256。
- 快照号不改变 `CLIENT_VERSION`、`ProtocolVersion` 或正式版本兼容语义。
- 交付给他人测试前，必须明确告知对方完整快照号；双方必须使用同一个快照。

在构建脚本自动维护快照号之前，由执行构建的人手动递增并记录。正式发布时由
`scripts/release-update.ps1` 使用三位正式版本，第四位不得进入 Steam 版本。

## 4. 测试

### 4.1 补丁探针

补丁探针直接加载真实游戏程序集和发布 DLL，检查 Harmony 能否定位联网入口、强制结束回合同步、断线恢复、多人存档身份规范化和运行历史目标方法。

```powershell
dotnet run --project .\tests\PatchProbe\PatchProbe.csproj -- `
  "E:\SteamLibrary\steamapps\common\Slay the Spire 2\data_sts2_windows_x86_64" `
  ".\dist\sts2_relay_optimizer"
```

预期输出应包含：

```text
PASS: mod assembly loaded against sts2 <version>; target methods patched=<count>; forced-end-turn=True; end-turn-state=True; running-join=True; rejoin-snapshot=True; run-lobby-rejoin=True; run-init=True; recovery-state-schema=True; recovery-runtime-schema=True; save-identity-patched=True; save-identity-schema=True; combat-card-id-schema=True; room-state-schema=True; resume-message=True
```

游戏更新后，如果目标方法未找到、补丁数量异常或运行时报错，不得直接发布。

### 4.2 服务器协议冒烟测试

先完成服务器构建，再运行：

```powershell
pwsh .\tests\RelaySmoke.ps1 -Port 39231
```

该测试会启动临时服务器，并验证：

- 房间创建与目录发现
- 存档槽位随房间返回
- HTTP/WebSocket 控制与数据通道
- 双向 WebSocket 游戏二进制帧转发
- 强制结束回合和死亡自动结束回合均转为同步动作
- 心跳丢失后的暂停
- 心跳恢复后的解除暂停
- 玩家 WebSocket 数据连接断开后的房主 peer 通知
- 已关闭房间的客户端恢复请求被明确拒绝
- 进行中房间只对有效重连凭证可见
- 重连凭证轮换和活动会话替换
- 旧协议服务器/客户端被明确拒绝
- 房主关闭房间

`RelaySmoke.ps1` 是协议级测试，不能替代两台真实游戏客户端的最终验收。

### 4.3 自动化双实例重连回归

该流程用于复现“战斗中掉线 → 重新加入 → 恢复后打出第一张牌”的完整路径。
正常情况下由 Codex 自动完成，不需要维护者反复手动开局。

每次运行使用独立快照号，例如 `beta 1.2.0.12`，并遵守以下规则：

需要复测时，可以直接要求 Codex：“运行自动双实例重连回归，并复测恢复后第一张牌。”
其他会话可直接调用全局技能 `$sts2-relay-rejoin-test`；该技能包含本流程、
隔离目录脚本、日志断言和临时测试钩子的接入/移除说明。

1. 关闭所有游戏和测试服务器，重新构建并安装本轮 DLL。
2. 在 `test-results/dual-<快照号>/` 下准备房主和客户端两套隔离用户目录。
3. 两套目录使用不同 `ClientNetId`，连接本机临时中转服务器，例如
   `127.0.0.1:39000`。
4. 保留原始模组列表，不要为了测试随意禁用其他模组，否则可能触发第三方
   模组的启动错误。
5. 房主和客户端按间隔顺序启动，避免同一 Steam 账号同时初始化云存档。
6. 测试配置会强制关闭游戏全屏，避免双实例遮挡桌面或干扰自动化。

测试构建允许使用仅在环境变量开启时生效的临时自动化钩子：

- 让 `fastmp host_standard` 走中转房主流程。
- 自动选择角色、准备并开始对局。
- 客户端进入首个稳定地图后通知房主。
- 房主和客户端写入同一个真实地图节点，再通过网络动作进入普通战斗。
- 客户端重连成功后自动调用原生 `PlayCardAction` 打出第一张手牌。

这些钩子只用于开发构建，必须在发布前删除，不得进入 Steam 或服务器发布包。

标准回归步骤：

1. 启动本机中转服务器、房主和客户端。
2. 确认双方进入同一场战斗，且房主与客户端的回合、手牌、敌人和 Checksum
   一致。
3. 直接结束客户端进程，模拟崩溃或断网。
4. 使用同一隔离用户目录重启客户端。
5. 确认客户端通过私有重连席位重新加入，并完成 `Restore`。
6. 恢复成功后自动打出第一张手牌，检查动作编号、目标、卡牌效果和
   Checksum 均未分叉。

发布前双实例回归还应覆盖以下顺序：

1. 房主出牌并准备，客机断线；客机重连后出牌并准备，进入下一回合。
2. 客机先断线；房主出牌并准备；客机重连后看到离线变化，再出牌并准备。
3. 客机先出牌并准备后断线；房主出牌并准备，客机未重连时也必须推进到下一回合；客机随后重连并看到新回合。
4. 客机出牌并准备后断线；房主击杀怪物并进入战斗奖励界面；客机重连后必须恢复相同奖励项、能量和 Checksum。
5. 普通商店断线重连后，库存、价格、折扣和购买状态必须一致。
6. 休整点断线重连后，每名玩家剩余选项和完成状态必须一致。
7. 宝箱断线重连后，遗物候选、投票、轮次和开启状态必须一致。
8. 事件初始页断线重连后，事件 ID、选项、说明和投票必须一致。

日志必须确认出现：

```text
重连快照
恢复战斗卡牌编号
恢复结束回合状态
已恢复并通过对局校验
NetPlayCardAction (NetCombatCard ...
```

同一轮日志不得出现：

```text
State divergence
Could not map ID
must be added to a CombatState
turn loop died
```

测试结束后必须：

1. 关闭房主、客户端和临时服务器。
2. 删除临时 `steam_appid.txt`。
3. 删除所有临时自动化钩子。
4. 重新构建、安装模组，并运行补丁探针和服务器冒烟测试。
5. 记录本轮快照号、最终 DLL SHA-256、成功日志目录和失败日志目录。
6. 只保留关键成功/失败日志，其余隔离用户目录及时清理。

自动化双实例测试能覆盖真实游戏对象、网络消息、恢复和首个动作，但仍不能替代
不同 Steam 账号、不同机器和公网服务器上的最终发布验收。

### 4.4 必做人工验收

每次发布前至少完成：

1. 两台电脑安装相同游戏和模组版本。
2. 两台电脑连接同一服务器，并确认 HTTP/WebSocket 测试成功。
3. 房主创建房间，另一名玩家从服务器列表加入。
4. 开始一局，短暂断开其中一名玩家网络 3-10 秒。
5. 确认所有端出现原版等待界面，恢复网络后继续。
6. 房主主动退出，确认房间立即从加入列表消失。
7. 使用多人存档重新加入，确认槽位映射符合预期。
8. 在战斗中强制关闭一名玩家客户端，重新启动后从私有恢复入口回到原对局。
9. 确认恢复后的手牌、牌堆顺序、生命、能力、RNG 和 Checksum 与房主一致。
10. 恢复后立即打出一张牌，确认房主可以解析对应 `NetCombatCard` 且 Checksum
    继续一致。

只在真实双端测试完成后，才能把自动测试结果表述为“完整联机通过”。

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
- 当前发布基线是客户端和服务器 `1.5.0`；各组件仍可能因独立发布而不同号，实际值以根目录版本文件、源码常量和发布记录为准。
- 每次发布在 `CHANGELOG.md` 追加记录，并在 `releases/` 保存实际发布的不可变副本。

## 6. 一键提交与发布

日常维护不需要手工执行版本号、复制目录、上传和 GitHub Release 的整套步骤。
在确认改动可以发布后，向 Codex 说“提交模组更新”或“发布这个修复”即可；项目
`AGENTS.md` 和全局 `$sts2-relay-release` 技能会调用：

```powershell
pwsh -NoProfile -File .\scripts\release-update.ps1 `
  -ChangeType BugFix `
  -Summary "用户能够观察到的修复内容"
```

新增功能时把 `-ChangeType` 改为 `Feature`。脚本从最近一次 `VERSION` 提交后的
差异判断模组与服务端是否改变：

- 模组改变：修补丁号或功能号，同步 `VERSION`、模组清单、创意工坊说明和更新
  记录，构建并运行测试，更新发布器 `content/`，再运行 `ModUploader.exe upload`。
  发布流程不会向游戏的 `mods` 目录复制模组文件，客户端由 Steam 创意工坊订阅更新。
- 服务器改变：更新 `SERVER_VERSION`，生成 Windows/Linux 压缩包，推送到
  `codex/automation-release` 源码分支，并创建 `server-v<版本>` GitHub Release。
- 只改服务器时不上传未变化的模组；只改模组时不创建服务器 Release。

发布前可先查看计划，不修改任何文件或外部状态：

```powershell
pwsh -NoProfile -File .\scripts\release-update.ps1 `
  -ChangeType BugFix `
  -Summary "计划中的修复" `
  -DryRun
```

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
