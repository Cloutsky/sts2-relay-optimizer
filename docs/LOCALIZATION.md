# 界面语言与字体

模组界面跟随游戏的 `LocManager.Instance.Language`：

- `zhs` 使用内置简体中文。`zht` 的设置入口、面板、连接测试和返回多人游戏使用繁体中文，其余界面回退到简体中文。
- 其他语言目前统一使用英语。
- 玩家昵称、房间名和服务器返回的玩家名称属于用户数据，不参与自动翻译。

## 中文字体

自定义页面先采用游戏主题字体，随后通过游戏自带的
`MegaCrit.Sts2.Core.Localization.Fonts.FontManager` 应用当前语言的字体替换。

简体中文使用：

- 常规：`res://themes/fonts/zhs/noto_sans_mono_cjksc_regular_shared.tres`
- 粗体：`res://themes/fonts/zhs/source_han_serif_sc_bold_shared.tres`
- 斜体/强调：`res://themes/fonts/zhs/source_han_serif_sc_medium_shared.tres`

这可以避免自定义控件误用日文字体后出现的日式简化字字形。

## 覆盖范围

- 主菜单和多人游戏页的“联机优化设置”入口，复用原版菜单文字按钮
- 设置面板、连接测试和配置验证错误
- 返回多人游戏入口和等待弹窗
- 中转大厅的 Mod 差异、创意工坊链接与准备催促
- 多人历史存档菜单、保存日期与层数提示
- 加入服务器房间页面
- 房间状态、存档槽位和加入错误提示
- 宝箱猜拳标题和手势按钮。倒计时只显示数字
- 断线恢复支持检查
- 进行中对局恢复失败提示
- 常见服务器拒绝错误码

日志和诊断堆栈仍保留原始语言，以便与 `godot.log` 和服务端日志对应。
