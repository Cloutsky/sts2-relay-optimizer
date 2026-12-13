# 界面语言与字体

模组界面跟随游戏的 `LocManager.Instance.Language`：

- `zhs`、`zht` 使用模组内置简体中文。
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

- 主菜单“联机优化设置”入口
- 设置面板、连接测试和配置验证错误
- 加入服务器房间页面
- 房间状态、存档槽位和加入错误提示
- 断线恢复支持检查
- 进行中对局恢复失败提示
- 常见服务器拒绝错误码

日志和诊断堆栈仍保留原始语言，以便与 `godot.log` 和服务端日志对应。
