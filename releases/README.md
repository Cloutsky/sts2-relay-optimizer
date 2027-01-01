# 发布资产

## 当前发布

- Steam 创意工坊 `1.8.0` 的[工作区](workshop-1.8.0/)与 [SHA-256 校验清单](workshop-1.8.0/SHA256SUMS.txt)。
- 服务器 `1.7.0` 的[压缩包与校验清单](server-v1.7.0/)。

## 历史归档

创意工坊发布包版本是 `1.1.1`；其中 DLL 内部上报的客户端兼容版本是 `1.1.0`。这是 Steam 上实际发布的内容，不是归档错误。

## 1.1.1：Steam 创意工坊

路径：

```text
releases/workshop-1.1.1/sts2_relay_optimizer/
```

这是完整、可直接用于发布或更新的工作区，包含：

- `workshop.json`
- `mod_id.txt`
- `image.png`
- `content/sts2_relay_optimizer.json`
- `content/sts2_relay_optimizer.dll`
- `previews/`
- `SHA256SUMS.txt`

创意工坊项目：

<https://steamcommunity.com/sharedfiles/filedetails/?id=3851313491>

## 1.1.0：服务器

路径：

```text
releases/server-v1.1.0/
  sts2_relay_server-windows-x64-1.1.0.zip
  sts2_relay_server-linux-x64-1.1.0.zip
  SHA256SUMS.txt
```

GitHub Release：

<https://github.com/Cloutsky/sts2-relay-optimizer/releases/tag/v1.1.0>

## 校验

发布资产目录中的 `SHA256SUMS.txt` 使用 GNU `sha256sum` 兼容格式。Windows PowerShell 可单独校验：

```powershell
Get-FileHash -Algorithm SHA256 .\file.zip
```

Linux 可执行：

```bash
sha256sum -c SHA256SUMS.txt
```
