# 维护索引

先按症状选一行，从对应入口函数和验证命令开始。跨通道故障看 [架构](ARCHITECTURE.md)，游戏恢复看 [状态与约束](REJOIN.md)，怀疑回归时按症状查 [已确认根因](REGRESSIONS.md)。命令从仓库根目录运行。

| 症状或功能 | 先定位 | 最小验证与后续证据 |
| --- | --- | --- |
| 关闭额外多人存档位的警告与判负 | `RelaySettingsUi` 的存档开关、`RelayMultiplayerArchive.PreviewDisable / Disable`、`ArchivedLossPatch` 与 `RelayConfig.MultipleSaves`。 | 仅在隔离资料测试取消、确认与失败重试。核对最新档、弃局历史、失败统计、菜单显隐与资料切换。 |
| 角色列表下的历史按钮、楼层顺序、记录重复或 SL 回滚 | `RelayDecisionHistoryUi.Attach / Populate` 挂载按钮、显示弹窗，`RelayDecisionHistory.Read / Describe` 从原版 `RunState.MapPointHistory` 汇总。 | 双实例运行 `DecisionHistory`，检查本地开关、队友奖励和快速 SL 前后的楼层。 |
| 快速 SL 灰色、卡在读档或自动准备 | `RelayQuickSl.DisabledReason / ExecuteAsync / ReloadHostAsync / ReturnGuestAsync`，菜单见 `RelayQuickSlUi.cs`。检查 `return_room_status`、房主关闭完成与原席位集合。 | `QuickSl`、`QuickSlDisabled`、`RejoinQuickSl`、`LargeRoomQuickSl`。 |
| 看不到房间、满员、列表里还能加入已开局房间 | `mod/src/RelayJoinScreen.cs` → `ShowRoomsAsync`，`RelayApi.ListRoomsAsync` → `server/WebRelayServer.cs` 的 `ListRooms`、`BuildRoomSummary`。 | `pwsh -File tests/Verify.ps1`。显示或 Steam 回退问题再跑客户端探针并检查原版菜单。 |
| 扩容停在 4 或 8 人、席位重复、篝火或宝箱缺位置 | `RelayLargeRooms.ConfigureHost` → `WebRelayServer.CreateRoomAsync`。检查 `AcceptPeer`、`SelectReader`、`RewriteLobbyWidth` 和 `RelayLargeRoomLayout`。原扩容模组启用时检查 `SteamHostToRelayPatch` 顺序。 | `-Suite All` 验证中继 16 席和补丁。内置用 `LargeRoomRejoin`，读档用 `LargeRoomLoad`，同装用 `LimitBreakRejoin`，混装用 `LargeRoomMismatch`，普通房用 `FourPlayerRejoin`。 |
| 退出后房间列表正常但点击无反应 | `RelayJoinScreen.BeginJoin` → `RelayRunningJoin.JoinAsync / OpenLobbyScreen`。对照「点击中转房间」「开始加入联机对局」和重复点击记录。检查当前菜单的加入状态、握手取消和大厅初始化失败后的断开。`RelayModPreview.ObserveAsync` 独立读取预览。 | 客户端探针核对加入补丁。实机从列表点击加入，开局中途退出，同进程重建读档、再换房。模拟预览超时或异常，确认仍能进房，旧预览不覆盖新房间。 |
| 选角后房主黑屏、客机集体断线 | `mod/src/RelayGameTransport.cs` → `WebSocketNetHost.SetHostIsClosed`，`RelayHostRuntime.StartedStateLoopAsync` → `WebRelayServer.SetStarted`。首轮握手卡住看 `WebSocketNetClient.ConnectAsync` 与服务端 `HandleDataWebSocketAsync` 的 `data_ready`。 | `-Suite All`，再用真实双实例选角开局并确认首个同步动作。查[黑屏调查](INVESTIGATION-2026-12-16-START-BLACKSCREEN.md#结论)。 |
| 静默被踢、旧连接误踢新连接、四人卡顿、关房残留 | `server/WebRelayServer.cs` → `StateLoopAsync`、`HandleDataWebSocketAsync`、`RouteData`、`HandleHostDataEventAsync`。队列看 `WebRelayServer.Connections.cs` 的 `DataSession` 和客户端 `RelayDataSocket.cs`。仅控制掉线看 `RelayControlConnection.ReconnectAsync`、`ReplaceControlLocked`。 | 默认服务器套件，保留空闲、慢端、旧会话、发送任务收尾断言。涉及游戏端断开回调时加客户端探针。 |
| 重连房间消失、票轮换后失败 | `RelayRejoinStore.GetClaims / Remember / Forget` → `RelayClientRuntime.InitializeAsync`、`RelayClientInitializer.Connect` → 服务端 `FindAuthorizedRejoinClient / JoinRoom / ClientReservationActive`。 | 默认服务器套件覆盖私有发现、失效、轮换。客户端票账本和拒绝后的重试需验证客户端行为。 |
| 返回按钮消失、房主读档后仍在等待 | `RelayReturnMenu.WaitAsync` → `RelayHostRuntime.RegisterReturnRun`、`LoadRunLobby.AddLocalHostPlayer` → `ReturnRoomStatus`。 | 默认服务器套件验证跨重启房间号和已结束状态。用双实例检查原版大厅自动准备与取消握手。 |
| 返回卡在检查、等待原因不明确 | `ReturnRoomStatus` → `RelayHostRuntime.ReportReturnAvailability` → `RelayRecoverySupportEvaluator.Evaluate`。 | 双实例让房主打开并关闭全屏界面，检查客机状态和原版重连握手次序。 |
| 准备大厅缺按钮、Mod 清单缺人或催促无声 | `RelayLobbyTools.Bind / ScheduleControls / EnsureControls` 按当前大厅挂载，`CreateLobbyButton` 处理图标失效，`LobbyClosedPatch` 核对实例后清理。`RelayLobbyChannel` 通过游戏连接交换清单和催促。列表预览看 `RelayModPreview.FetchAsync` → `UpdateLobbyTools / BuildLobbyModLists`。 | `-Suite All` 检查构造与清理、游戏包接收入口和预览目录。实机核对同进程读档、换房、缺图标时两个文字按钮仍可操作，以及连续催促和双向清单。 |
| 结算后投票关闭或未进入下一局 | `RelayRematch.PollAsync / OpenNextLobbyAsync` → `UpdateRematch`、`CreateRoomAsync`。按钮随结算页查询投票状态，票齐后等待原版结算写入进度，再进入下一局。 | 服务器套件检查旧版同房、退出、撤票及新房间席位授权。双实例在怪物战败和建筑师结算时直接投票，确认进度保存及下一局选角。 |
| 玩家名旁的结算编号、卡组标题或额外回合高亮不一致 | `RelaySettlementOrder.Attach` 将编号放进原版名称行，战斗内按 `CombatState.Players`，其他场景按 `RunState.Players`。玩家栏和详情页使用 `RelayNameDirectory.GetRunPlayerName`。 | 客户端探针检查卡组标题的实际取名调用与当前连接的昵称。实机核对地图、事件及战斗中的编号和名称。 |
| 重连后等待、首张牌失败、Checksum 或回合分叉 | `mod/src/RelayRejoinCoordinator.cs` → `BeginHostResume / SendHostSnapshot / OnHostSnapshotReady`；`RelayRunningJoin.RestoreRunAsync` → `RelayStateRestorer.RestoreCombatCardDatabase / CaptureTurnControl`。重连失败先看 `RelayRecoverySupportEvaluator.Evaluate`。 | `-Suite Client` 后用 [实机入口](DEVELOPMENT.md#43-自动化联机回归) 中的 `PrivateRejoin`、`FirstCard` 或 `EndTurn` 检查双实例。四人局单客机掉线用 `FourPlayerRejoin` 或 `FourPlayerReturn`。 |
| 商店、休整、宝箱、事件、奖励或地图恢复偏差 | `RelayStateRestorer.CaptureRoomState / RestoreRoomAfterLoadAsync / CaptureRestoredRoomFingerprint`；奖励看 `RelayRewardRestorer`，地图投票看 `RelayMapVoteResync`，输入看 `RelayPeerInputResync`，恢复后位置不匹配看 `RelayRejoinLocationCompatibility`。 | 客户端探针，然后在同一房间状态和业务操作下重连，如恢复后购买、领取或投票。 |
| 楼层结束后停在地图时重连失败 | `RelayMapVoteResync.GetResumeMode / RestoreSelection / Restore` 检查房主地图和底层房间，恢复可选路线与票；`RelayStateRestorer.WaitForExpectedTurnPhasesAsync` 仅等待未结束的战斗。 | 客户端探针检查新旧快照、地图投票写回和非战斗跳过等待。实机检查已投一票的地图、重连后另一人投票，以及进入下一层。 |
| 首领打完后等待队友换幕时重连丢票 | `RelayActChangeResync.Capture / ApplyState` 按玩家恢复原版准备席位。`RelayRewardRestorer.EnsureTerminalRewards` 恢复领完奖励后的继续界面。 | 客户端探针检查快照、按玩家写回和空奖励界面的编号。实机分别用已准备和未准备的客机恢复，检查下一幕只推进一次。 |
| 事件战斗中途重连失败或战后回错页面 | `RelayEventCombatResync.SerializeRoom / Prepare / RestoreParentAsync` 恢复父子房间栈和挂起的事件状态。 | 客户端探针检查元数据及原版入栈分支。实机用 `BattlewornDummy` 恢复战斗并分别推进到胜利和超时页。 |
| 普通事件翻页后无法重连或投票丢失 | `RelayEventPageResync.TryCapture / RestoreRoomAsync` 保存与恢复后续页。`RelayEventPageAdapters` 按已核对的页面绑定原版选项。 | 客户端探针检查快照、共享投票和回调选择。实机在扣血、付费或领取物品后重连，核对已结算效果和下一次选择。 |
| 已点事件选项、选牌未确认时无法重连 | `RelayPendingEventChoice.TryCapture / Start / SkipSettledEffectsPatch`。 | 客户端探针核对待确认快照和原版选择调用。实机在事件已付费、扣血或加诅咒后断线，核对原候选、原选择及确认后的翻页。 |
| 远古遗物已获得、牌或牌包还未选完 | `RelayPendingEventChoice.PrepareRelicContinuation / RestoreGeneratedOffersPatch`。 | 客户端探针核对原选择编号及候选生成入口。实机确认原牌序、分包和遗物只入账一次。 |
| 远古或终局对白重连后重新播放或丢失选项 | `RelaySpecialEventResync.Capture / RestoreOptions` 保存特殊选项与终局对白。`RestoreLinesPatch / RememberLinePatch` 保留本机远古对白行号。 | 客户端探针检查特殊快照与原版界面入口。实机在中间台词重连、继续浏览，并核对远古治疗、遗物及终局开场效果。 |
| Blitz 商店重连后商品、领取状态或次数错误 | `RelayBlitzShopResync.CaptureEntries / BuildInventory` 与 `RelayStateRestorer.BuildRestoredShopInventories / CaptureRestoredRoomFingerprint`。 | 客户端探针检查带参数的商品、领取事务门控和库存读回。实机在双方领取不同商品后重连，核对剩余次数、下一次领取和离店。 |
| 宝箱争抢遗物时没有手势按钮、平局或胜者不一致 | `RelayTreasureFight.LastVote / CollectAsync / FollowHostAsync / ReplayMoves`，面板见 `RelayTreasureFightUi.cs`。核对握手能力、最后一票动作编号和双方的原版猜拳记录。 | 客户端探针检查多组争抢与跳过。双实例用 `TreasureFight`，四人淘汰、随机和超时用 `FourPlayerTreasureFight`。 |
| 宝箱遗物结算后停在房间时无法重连 | `RelaySettledTreasureResync.CanCapture / RestorePresentation` 与 `RelayStateRestorer.CaptureTreasureRoom`。 | 客户端探针检查结算标记、奖励门控和恢复入口。实机在遗物结算后重连，核对金币、遗物和继续选路。 |
| 战后已打开卡牌奖励时无法重连 | `RelayPendingCardReward.Capture / RestoreGroup / Start` 与 `RelayRewardRestorer.RestoreAsync`。 | 客户端探针核对未领和已领槽位、奖励组快照和选择编号。实机在队友仍保留奖励时重连，检查原候选和剩余物品。 |
| 战后重抽或多选后重连丢进度 | `RelayPendingCardReward.CaptureProgress / InitializeChosenCards / ShouldContinue`。 | 客户端探针核对已选牌槽位、重抽标记、原版循环和房主判定消息。实机检查原候选、剩余选择和领取历史。 |
| 多人并行选战后奖励，或领奖时删牌、升级未确认 | `RelayPendingCardReward.Choices / FindReplay / AttachDeckChoice`。 | 客户端探针核对各席位的选择编号、原领奖槽位和已领取占位。 |
| 领奖索引错位、组合奖励或遗物打开第二层领奖页 | `RelayRewardRestorer.CaptureSlots / ShowExactScreen` 和 `RelayNestedRewards.Capture / Resume`。 | 客户端探针校验原槽位、父子组关系、已领占位、错误父槽位及后续重抽配置。 |
| 普通商店遗物已付费，附魔或复制未确认 | `RelayPendingDeckChoice.ResumePaidRelicPatch / AttachShopRelic`。 | 客户端探针核对原交易的扣费时点和恢复入口。实机检查库存更新及遗物只入账一次。 |
| 事件领奖页断线 | `RelayEventRewardOffer.Capture / Start / FinishPage`。 | 客户端探针核对领奖快照和原版奖励入口。实机检查已领槽位及领取后回到原结果页。 |
| 转场或战斗正在结算时请求重连 | `RelayRejoinCoordinator.WaitForStableBoundaryAsync` 与 `RelayRecoverySupportEvaluator.CanWaitForStableBoundary`。 | 客户端探针区分可等待状态和缺少恢复支持的房间。实机核对在等待中断开、重试和结算后的握手。 |
| 水晶球重连丢棋盘或次数 | `RelayCrystalSphereRecovery.CaptureBoardStartPatch / JournalClickPatch / Restore`。 | 客户端探针核对同一随机种子的棋盘、设备记录及跨房间拒绝。实机检查揭示过诅咒后续玩及原版奖励结算。 |
| 商店删牌或休整点升级待确认时无法重连 | `RelayPendingDeckChoice.Capture / Start / PreserveSmithWaitPatch`。 | 客户端探针核对候选槽位顺序、选择编号及原版删牌扣费顺序。实机检查确认和取消分支、其他席位的完成状态和交易只结算一次。 |
| 强制结束回合、死人或离线玩家卡回合 | `ForcedTurnEndCompatibility.cs` → `SynchronizeForcedEndTurnPatch`；`RelayRejoinCoordinator.TryCompleteOfflineReadySignals`；`RelayStateRestorer.CompletePendingEndTurnSignalIfReady`。 | 客户端探针。卡牌强制结束回合用 `-Scenario ForcedEndTurn -Card VOID_FORM`，死亡或断线按相应触发条件推进。 |
| 存档读错角色、通关统计归属、昵称串房 | `RelaySaveSlots` 负责槽位接管；`RelaySaveIdentity.PrepareForLocalPersistence / ResolveHistoryIdentity` 负责本机进度和历史。界面名从 `RelayRoomCatalog` 查，游戏会话名从 `RelayNameDirectory` 查。 | 客户端探针，按症状加载旧 Steam 存档或客机结算。验证角色、统计、历史昵称。 |
| 多人历史入口、切换或删除后读错存档 | 多人菜单右下角入口由 `RelayMultiplayerHistoryMenu.AddHistoryButton` 创建。存档操作看 `RelayMultiplayerArchive.SaveLatestAsync / PromoteLatestIfEmpty` 和 `RelayMultiplayerHistoryMenu.ActAsync`。 | 在隔离资料下从右下角打开历史列表，检查新局保存、历史读档、原版弃局并计负，以及禁用模组后加载最新存档。 |
| Steam 混装、强制结束回合、重连开关与设置保存 | `RelayRoomFeatures.Advertise / BeforeLaunch / Receive / ReturningPeer`、`RelayRunningJoin.SteamRejoin`。本地按钮见 `RelaySettingsUi`、`RelayLobbyTools`。 | 客户端探针 `vanilla-forced-end`，双实例 `RoomFeatures`、`TreasureFightDisabled`。Steam 实机互换房主，检查原版玩家强制结束和二次重连。 |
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
