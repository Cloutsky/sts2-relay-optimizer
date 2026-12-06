param(
    [string]$GameRoot = ''
)

$ErrorActionPreference = 'Stop'
$projectRoot = Split-Path -Parent $PSScriptRoot
$source = Join-Path $projectRoot 'dist\sts2_relay_optimizer'
if (-not (Test-Path -LiteralPath (Join-Path $source 'sts2_relay_optimizer.dll'))) {
    throw 'Build output not found. Run scripts\build.ps1 first.'
}

if ([string]::IsNullOrWhiteSpace($GameRoot)) {
    $candidates = @(
        'C:\Program Files (x86)\Steam\steamapps\common\Slay the Spire 2',
        'C:\Program Files\Steam\steamapps\common\Slay the Spire 2',
        'D:\SteamLibrary\steamapps\common\Slay the Spire 2',
        'E:\SteamLibrary\steamapps\common\Slay the Spire 2',
        'F:\SteamLibrary\steamapps\common\Slay the Spire 2'
    )
    $GameRoot = $candidates | Where-Object {
        Test-Path -LiteralPath (Join-Path $_ 'data_sts2_windows_x86_64\sts2.dll')
    } | Select-Object -First 1
}

if ([string]::IsNullOrWhiteSpace($GameRoot)) {
    throw 'Game directory not found. Pass -GameRoot explicitly.'
}
$running = Get-Process SlayTheSpire2 -ErrorAction SilentlyContinue |
    Where-Object { $_.Path -and $_.Path.StartsWith([IO.Path]::GetFullPath($GameRoot), [StringComparison]::OrdinalIgnoreCase) }
if ($running) {
    throw 'Slay the Spire 2 正在运行。请先完全关闭游戏，再重新运行安装脚本。'
}
$mods = Join-Path $GameRoot 'mods'
$target = Join-Path $mods 'sts2_relay_optimizer'
New-Item -ItemType Directory -Path $mods -Force | Out-Null
if (Test-Path -LiteralPath $target) {
    $resolved = [IO.Path]::GetFullPath($target)
    $resolvedMods = [IO.Path]::GetFullPath($mods).TrimEnd('\') + '\'
    if (-not $resolved.StartsWith($resolvedMods, [StringComparison]::OrdinalIgnoreCase)) {
        throw "Refusing to replace unexpected path: $resolved"
    }
    Remove-Item -LiteralPath $resolved -Recurse -Force
}
Copy-Item -LiteralPath $source -Destination $target -Recurse
Write-Output "Installed to $target"

