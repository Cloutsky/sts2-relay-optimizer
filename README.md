# 杀戮尖塔 2 联机优化

这是一个面向《杀戮尖塔 2》`v0.114.0` 的服务器中转联机模组，包含：

- 游戏内模组配置界面：开启联机优化、服务器地址、端口、昵称。
- 中转房间目录：联机加入页面只显示当前服务器上可加入的房间。
- 主机权威 UDP 中转：房主只主动连接服务器，不需要公网 IP 或端口映射。
- 短暂断网保护：任一玩家连接变差时暂停游戏并显示游戏原版网络超时遮罩，恢复后继续。
- 宽限超时：服务器宽限时间耗尽后才让房主按原版逻辑移除断线玩家。
- 房主退出：正常退出联机时立即关闭服务器房间。

## 安装模组

1. 关闭游戏。
2. 将 `dist/sts2_relay_optimizer` 整个目录复制到：

```text
<游戏目录>/mods/sts2_relay_optimizer
```

也可以运行：

```powershell
powershell -ExecutionPolicy Bypass -File .\scripts\install-mod.ps1
```

3. 启动游戏，在主菜单右下角、“正在加载模组运行”提示的上方点击“联机优化设置”。
4. 勾选“开启联机优化”，填写服务器公网 IP/域名与端口，先点“测试连接”，确认 TCP 与 UDP 都成功后保存。
5. 重启游戏，使 Steam 初始化兼容和网络显示名补丁完整生效。

## 1.1.0 修复

- 配置入口移到主菜单右下角。
- 支持在地址栏直接填写 `IP:端口`，并新增 TCP/UDP 分项连接测试。
- 修复房主大厅首帧显示 `Test Host` 的竞态。
- 修复房主停止、切换模式后旧中转运行时残留，导致服务器公布幽灵房间和客户端连接超时的问题。
- 旧 Steam 多人存档会先把 Steam ID 解析成用户昵称，再按昵称接替槽位；同名冲突会弹窗阻止误接管，界面不显示 ID 数字串。

开启后，多人联机的“加入”页面不再显示 Steam 好友，而显示同一中转服务器上的可加入房间。房主创建房间、加入玩家、房间等待页和局内界面仍由游戏原版负责。

## 启动服务器

### Windows

1. 将 `dist/relay-server/windows-x64` 整个目录上传到服务器。
2. 右键 `open-firewall-windows.cmd`，选择“以管理员身份运行”一次。
3. 双击 `run-server-windows.cmd`。
4. 第一次启动会询问对外开放端口，并写入同目录的 `relay-config.json`。
5. 云服务器控制台还需要放行同一端口的 TCP 和 UDP。

服务器默认建议端口为 `39000`。TCP 与 UDP 使用同一个数字端口。

### Linux

```bash
chmod +x Sts2RelayServer run-server-linux.sh
./run-server-linux.sh
```

第一次启动时输入端口，配置会保存到 `relay-config.json`。需同时在防火墙放行该端口的 TCP 与 UDP。

也可以用参数直接启动：

```bash
./Sts2RelayServer --port 39000 --config ./relay-config.json
```

## 联机规则

- 所有玩家必须在配置里填写完全相同的服务器地址和端口。
- 只有同一服务器房间目录中的房间会显示在加入页面。
- 房主不需要公网 IP；服务器必须允许房主和玩家主动访问。
- 同一房间的玩家必须使用相同游戏版本和相同模组版本。
- 游戏冷启动阶段仍需先进入可加载 MOD 的 Steam/兼容层环境；模组加载后，联机本身不检查 Steam 好友关系或联机所有权。
- 服务器地址栏可以直接填写 `IP:端口`，程序会自动拆分；端口输入框会作为未填写端口时的默认值。
- 读取旧 Steam 多人存档时，房主槽位会迁移到中转房主 ID。其他玩家优先按 Steam ID 找回槽位，其次按昵称接替；多个同名槽位会弹窗并拒绝自动接管。
- 服务器重启会清空当前房间。玩家需要重新创建房间。
- 短暂断网时，服务器宽限时间默认为 30 秒。超过宽限时间后，房主端会执行原版的断线玩家移除逻辑。

## 连接失败排查

- 在配置页点击“测试连接”。TCP 成功、UDP 失败通常表示只放行了 TCP，或者云安全组只放行了 TCP。
- TCP 直接拒绝连接通常表示服务器程序没有运行、端口填错，或服务器只监听了另一个端口。
- TCP/UDP 都超时通常表示公网 IP 填错、服务器路由不通，或安全组完全未放行。
- 服务器地址既可以在 IP 栏填写纯 IP，也可以直接粘贴 `IP:端口`；后者会自动拆出端口。
- 更新 `1.1.0` 时必须同时替换客户端 DLL 和服务器程序，否则服务器不会提供新的 UDP 探针与存档槽位数据。

## 发布包内容

```text
dist/
  sts2_relay_optimizer/
    sts2_relay_optimizer.json
    sts2_relay_optimizer.dll
  relay-server/
    windows-x64/
    linux-x64/
```

本仓库和发布包不包含游戏程序集、游戏资源、Steamworks 运行库或 Steam 登录凭据。

## 构建

```powershell
powershell -ExecutionPolicy Bypass -File .\scripts\build.ps1
```

默认游戏目录为 `E:\SteamLibrary\steamapps\common\Slay the Spire 2`，也可以通过 `-GameRoot` 指定。

