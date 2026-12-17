# 联机优化项目维护入口

Windows PowerShell / .NET 9 目标框架。修改前看 `git status --short`，以当前工作树的源码和测试为准，保留已有改动。默认搜索 `rg -n '符号|消息名' mod/src server tests`。

- 按症状找函数和最小验证入口 → [维护索引](docs/PROJECT.md)
- 房间、控制与数据通道、所有权 → [架构](docs/ARCHITECTURE.md)
- 局内等待、不一致、重连拒绝 → [恢复状态与约束](docs/REJOIN.md)
- 怀疑旧 Bug 回归 → [已确认根因](docs/REGRESSIONS.md)
- 构建、实机、日志、发布脚本 → [开发指南](docs/DEVELOPMENT.md)

## 开发与验证

- 原版维护玩法状态和动作顺序。改 Harmony/反射时核对当前游戏程序集中的目标和调用语义；改网络或恢复时同时检查消息两端、失败清理和旧回调的所有权。
- 在仓库根目录运行 `pwsh -File tests/Verify.ps1` 验证服务器，`-Suite Client -GameRoot <游戏目录>` 验证模组与补丁，`-Suite All` 验证两端。联机动作与恢复需按症状补真实双实例验证。报告实际覆盖层次。
- 涉及跨模块约束、排障入口或测试入口时，同步更新对应文档。使用符号名定位。按 [维护索引的阅读范围](docs/PROJECT.md#按需阅读)访问归档、游戏依赖与产物。

## 版本与发布

- 可分发开发包用四段递增快照号（如 `beta 1.2.0.1`），所有开发包文件名含完整快照号，避免覆盖。正式发布用三段。详见 [版本规则](docs/VERSIONING.md)。
- 收到明确发布请求后，先检查最近一次 `VERSION` 变更以来的差异，判断 `BugFix` 或 `Feature`。信息不足以分类时询问。待确认或无关改动须经用户明确要求才纳入发布。
- 使用全局技能 `$sts2-relay-release` 和 [release-update.ps1](scripts/release-update.ps1) 完成发布，版本更新、文件复制与上传由脚本负责。
- 协议或房间兼容规则变化时停止自动发布，先确定 `ProtocolVersion` 和 `CLIENT_VERSION`。普通修复及新增功能保持两项兼容值。
- 报告版本、测试、Steam 更新、GitHub Release、提交和校验值。失败时同时说明已经发生的外部变更。
