# 维护索引

先按症状选一行，从对应入口函数和验证命令开始。跨通道故障看 [架构](ARCHITECTURE.md)，游戏恢复看 [状态与约束](REJOIN.md)，怀疑回归时按症状查 [已确认根因](REGRESSIONS.md)。命令从仓库根目录运行。

| 症状或功能 | 先定位 | 最小验证与后续证据 |
| --- | --- | --- |
| 看不到房间、满员、列表里还能加入已开局房间 | `mod/src/RelayJoinScreen.cs` → `ShowRoomsAsync`，`RelayApi.ListRoomsAsync` → `server/WebRelayServer.cs` 的 `ListRooms`、`BuildRoomSummary`。 | `pwsh -File tests/Verify.ps1`。显示或 Steam 回退问题再跑客户端探针并检查原版菜单。 |
| 选角后房主黑屏、客机集体断线 | `mod/src/RelayGameTransport.cs` → `WebSocketNetHost.SetHostIsClosed`，`RelayHostRuntime.StartedStateLoopAsync` → `WebRelayServer.SetStarted`。首轮握手卡住看 `WebSocketNetClient.ConnectAsync` 与服务端 `HandleDataWebSocketAsync` 的 `data_ready`。 | `-Suite All`，再用真实双实例选角开局并确认首个同步动作。查[黑屏调查](INVESTIGATION-2026-12-16-START-BLACKSCREEN.md#结论)。 |
| 静默被踢、旧连接误踢新连接、四人卡顿、关房残留 | `server/WebRelayServer.cs` → `StateLoopAsync`、`HandleDataWebSocketAsync`、`RouteData`、`HandleHostDataEventAsync`。队列看 `WebRelayServer.Connections.cs` 的 `DataSession` 和客户端 `RelayDataSocket.cs`。仅控制掉线看 `RelayControlConnection.ReconnectAsync`、`ReplaceControlLocked`。 | 默认服务器套件，保留空闲、慢端、旧会话、发送任务收尾断言。涉及游戏端断开回调时加客户端探针。 |
| 重连房间消失、票轮换后失败 | `RelayRejoinStore.GetClaims / Remember / Forget` → `RelayClientRuntime.InitializeAsync`、`RelayClientInitializer.Connect` → 服务端 `FindAuthorizedRejoinClient / JoinRoom / ClientReservationActive`。 | 默认服务器套件覆盖私有发现、失效、轮换。客户端票账本和拒绝后的重试需验证客户端行为。 |
| 返回按钮消失、房主读档后仍在等待 | `RelayReturnMenu.WaitAsync` → `RelayHostRuntime.RegisterReturnRun`、`LoadRunLobby.AddLocalHostPlayer` → `ReturnRoomStatus`。 | 默认服务器套件验证跨重启房间号和已结束状态。用双实例检查原版大厅自动准备与取消握手。 |
| 返回卡在检查、等待原因不明确 | `ReturnRoomStatus` → `RelayHostRuntime.ReportReturnAvailability` → `RelayRecoverySupportEvaluator.Evaluate`。 | 双实例让房主打开并关闭全屏界面，检查客机状态和原版重连握手次序。 |
| 看不到 Mod 差异、预览一直等待或准备 Ping 无声 | `RelayLobbyTools.LobbyScreenInitializedPatch` → `Attach`、`RelayModPreview`、`CreatePingButton`，以及 `UpdateLobbyTools`、`BuildLobbyModLists`。加入预览必须在控制连接建立后拿到 endpoint 并持续轮询，不能只渲染首次 `lobbyPreview` 快照。 | `-Suite Client` 核对选人/读档创建、加入入口的挂载；服务器套件核对双方登记前为 `null`、登记后返回两份真实清单及房主和客机 Ping 广播。双实例检查左下 Mod 列表、右下原版 Ping、选人已准备等待、房主读档和提醒冷却。 |
| 结算后投票关闭或未进入下一局 | `RelayRematch` → `UpdateRematch`、`CreateRoomAsync`。 | 服务器套件检查旧版同房、退出、撤票及新房间席位授权。双实例检查结算页到原版下一局选角。 |
| 玩家行最左侧的结算编号或额外回合高亮不一致 | `RelaySettlementOrder` 按 `CombatState.Players` 定序，并读取 `CombatManager.PlayersTakingExtraTurn`；`Attach` 预留列表左侧栏并移动原版头像、名称区和血条。 | 用两端不同的玩家列表顺序检查最左侧编号、无衬线数字和行内容无重叠，并在额外回合切换前后对照高亮。 |
| 重连后等待、首张牌失败、Checksum 或回合分叉 | `mod/src/RelayRejoinCoordinator.cs` → `BeginHostResume / SendHostSnapshot / OnHostSnapshotReady`；`RelayRunningJoin.RestoreRunAsync` → `RelayStateRestorer.RestoreCombatCardDatabase / CaptureTurnControl`。重连失败先看 `RelayRecoverySupportEvaluator.Evaluate`。 | `-Suite Client` 后跑 [双实例恢复首动作](DEVELOPMENT.md#43-自动化双实例重连回归)，核对两端实际动作和后续 Checksum。 |
| 商店、休整、宝箱、事件、奖励或地图恢复偏差 | `RelayStateRestorer.CaptureRoomState / RestoreRoomAfterLoadAsync / CaptureRestoredRoomFingerprint`；奖励看 `RelayRewardRestorer`，地图投票看 `RelayMapVoteResync`，输入看 `RelayPeerInputResync`，恢复后位置不匹配看 `RelayRejoinLocationCompatibility`。 | 客户端探针，然后在同一房间状态和业务操作下重连，如恢复后购买、领取或投票。 |
| 强制结束回合、死人或离线玩家卡回合 | `ForcedTurnEndCompatibility.cs` → `SynchronizeForcedEndTurnPatch`；`RelayRejoinCoordinator.TryCompleteOfflineReadySignals`；`RelayStateRestorer.CompletePendingEndTurnSignalIfReady`。 | 客户端探针，再实测双方不同结束顺序和下一回合推进。 |
| 存档读错角色、通关统计归属、昵称串房 | `RelaySaveSlots` 负责槽位接管；`RelaySaveIdentity.PrepareForLocalPersistence / ResolveHistoryIdentity` 负责本机进度和历史。界面名从 `RelayRoomCatalog` 查，游戏会话名从 `RelayNameDirectory` 查。 | 客户端探针，按症状加载旧 Steam 存档或客机结算。验证角色、统计、历史昵称。 |
| 多人历史切换或删除后读错存档 | `RelayMultiplayerArchive.SaveLatestAsync / PromoteLatestIfEmpty` 和 `RelayMultiplayerHistoryMenu.ActAsync`。 | 隔离资料下检查新局保存、历史读档、原版弃局并计负，以及禁用模组后加载最新存档。 |
| Steam 路径、好友分组、设置和本地化 | `RelayPatches.ResolveHostPlatform / ShouldSuppressFastMp`、`RelayGameTransport.GetRawLobbyIdentifier`、`RelaySettingsUi`、`RelayText`、`RelayApi.TestServerAsync`。 | 客户端探针，再按涉及场景验证 Steam/中转分流或菜单显示。字体见 [本地化](LOCALIZATION.md)。 |
| 储君出牌后只有一端延迟、漏结算或状态分叉 | `RegentFxCompatibility.UseOriginalMultiplayerEffects`。RegentFX 0.5.4 有只在卡牌持有者本机运行的卡牌和伤害替换。兼容补丁在多人 Run 中关闭该模组的卡牌与能力特效开关。 | 双实例只给一端装 RegentFX，使用储君卡牌，检查双方原版牌效和 Checksum。 |
| 包版本、构建、发布范围 | `VERSION`、`SERVER_VERSION`、`CLIENT_VERSION`、`RelayBuildInfo`、`scripts/build.ps1` 和 `scripts/release-update.ps1`。 | 普通修改用测试入口；确认发布计划时用 [发布脚本 Dry Run](DEVELOPMENT.md#6-一键提交与发布)。 |

表中 `-Suite Client` 和 `-Suite All` 是 `pwsh -File tests/Verify.ps1` 的参数。游戏目录不同于脚本默认值时加 `-GameRoot`。

## 按需阅读

- **主搜索范围**用 `mod/src`、`server`、`tests`。构建与发布问题才扩到 `scripts`、版本文件和清单。优先看符号的调用者及两端消息，核对历史用 `git log -p -- <文件>` 或 `git show <提交> -- <文件>`。
- **游戏与第三方依赖**来自 `mod/Sts2RelayOptimizer.csproj` 的 `Sts2DataDir`。Harmony 目标、私有字段或原版时序需要核对时，从当前安装的 DLL 查具体类型。反编译结果只作对应版本的契约证据，生产实现和诊断脚本仍在本仓库。第三方模组只在特定互操作故障复现时进入搜索。
- **生成文件与归档**中，`bin/obj` 用来排查编译产物，`dist/` 用来核对包、清单和哈希。遇到已发布 DLL 回归、发布包内容或版本来源问题，再看 `releases/` 和 `CHANGELOG.md`。
- **本地实验与历史证据**包括 `test-results/`、`diagnostic_probes/`、`direct_ip_mod/`、`staged_mods/`，以及工作区可能存在的 `probes_v2/`、`temporary_relay_probe/`。它们供复查复现日志或历史实验。旧审计、重构记录和 `PROJECT_AUDIT.md` 仅按指定现象或版本读取。审计中的旧行号和验证结论依赖当时快照。
- **玩家本地状态**位于游戏用户目录下的 `sts2_relay_optimizer/`。配置、`rejoin-tickets.json`、`save-slots.json` 分别用于连接设置、重连和存档身份排查。共享片段前删除凭证和私密地址。日志入口见 [开发指南](DEVELOPMENT.md#日志定位)。
