param(
    [string]$GameRoot = 'E:\SteamLibrary\steamapps\common\Slay the Spire 2',
    [string]$Configuration = 'Release',
    [switch]$SkipLinuxServer
)

$ErrorActionPreference = 'Stop'
$projectRoot = Split-Path -Parent $PSScriptRoot
$dataDir = Join-Path $GameRoot 'data_sts2_windows_x86_64'
$assembly = Join-Path $dataDir 'sts2.dll'
if (-not (Test-Path -LiteralPath $assembly)) {
    throw "Game assembly not found: $assembly"
}

$dist = Join-Path $projectRoot 'dist'
$modDist = Join-Path $dist 'sts2_relay_optimizer'
$serverRoot = Join-Path $dist 'relay-server'
$winServerDist = Join-Path $serverRoot 'windows-x64'
$linuxServerDist = Join-Path $serverRoot 'linux-x64'
$version = (Get-Content -LiteralPath (Join-Path $projectRoot 'VERSION') -Raw).Trim()
$serverVersionFile = Join-Path $projectRoot 'SERVER_VERSION'
$serverVersion = if (Test-Path -LiteralPath $serverVersionFile) {
    (Get-Content -LiteralPath $serverVersionFile -Raw).Trim()
} else {
    $version
}
$clientVersion = (Get-Content -LiteralPath (Join-Path $projectRoot 'CLIENT_VERSION') -Raw).Trim()
$buildInfo = Get-Content -LiteralPath (Join-Path $projectRoot 'mod\src\RelayBuildInfo.cs') -Raw
if ($buildInfo -notmatch [regex]::Escape("ModVersion = `"$clientVersion`"")) {
    throw "CLIENT_VERSION ($clientVersion) does not match RelayBuildInfo.ModVersion."
}
$manifest = Get-Content -LiteralPath (Join-Path $projectRoot 'sts2_relay_optimizer.json') -Raw |
    ConvertFrom-Json
if ($manifest.version -ne $version) {
    throw "VERSION ($version) does not match sts2_relay_optimizer.json."
}

foreach ($path in @($modDist, $serverRoot)) {
    if (Test-Path -LiteralPath $path) {
        Remove-Item -LiteralPath $path -Recurse -Force
    }
}
New-Item -ItemType Directory -Path $modDist, $winServerDist -Force | Out-Null

dotnet build (Join-Path $projectRoot 'mod\Sts2RelayOptimizer.csproj') `
    -c $Configuration `
    "-p:Sts2DataDir=$dataDir"
if ($LASTEXITCODE -ne 0) { throw 'Mod build failed.' }

$modDll = Join-Path $projectRoot "mod\bin\$Configuration\net9.0\sts2_relay_optimizer.dll"
Copy-Item -LiteralPath $modDll -Destination $modDist
Copy-Item -LiteralPath (Join-Path $projectRoot 'sts2_relay_optimizer.json') -Destination $modDist

dotnet publish (Join-Path $projectRoot 'server\Sts2RelayServer.csproj') `
    -c $Configuration `
    -r win-x64 `
    --self-contained true `
    -p:PublishSingleFile=true `
    -p:DebugType=None `
    -p:DebugSymbols=false `
    -o $winServerDist
if ($LASTEXITCODE -ne 0) { throw 'Windows server publish failed.' }

Copy-Item -LiteralPath (Join-Path $PSScriptRoot 'server\run-server-windows.cmd') -Destination $winServerDist
Copy-Item -LiteralPath (Join-Path $PSScriptRoot 'server\open-firewall-windows.cmd') -Destination $winServerDist

if (-not $SkipLinuxServer) {
    New-Item -ItemType Directory -Path $linuxServerDist -Force | Out-Null
    dotnet publish (Join-Path $projectRoot 'server\Sts2RelayServer.csproj') `
        -c $Configuration `
        -r linux-x64 `
        --self-contained true `
        -p:PublishSingleFile=true `
        -p:DebugType=None `
        -p:DebugSymbols=false `
        -o $linuxServerDist
    if ($LASTEXITCODE -ne 0) { throw 'Linux server publish failed.' }
    Copy-Item -LiteralPath (Join-Path $PSScriptRoot 'server\run-server-linux.sh') -Destination $linuxServerDist
}

Write-Output "Mod package:   $modDist"
Write-Output "Windows server: $winServerDist"
if (-not $SkipLinuxServer) {
    Write-Output "Linux server:   $linuxServerDist"
}

Get-ChildItem -LiteralPath $dist -File -Filter 'sts2_relay_optimizer-*.zip' |
    Remove-Item -Force
Get-ChildItem -LiteralPath $dist -File -Filter 'sts2_relay_server-*-x64-*.zip' |
    Remove-Item -Force
$zipMod = Join-Path $dist "sts2_relay_optimizer-$version.zip"
$zipWinServer = Join-Path $dist "sts2_relay_server-windows-x64-$serverVersion.zip"
if (Test-Path -LiteralPath $zipMod) { Remove-Item -LiteralPath $zipMod -Force }
if (Test-Path -LiteralPath $zipWinServer) { Remove-Item -LiteralPath $zipWinServer -Force }
Compress-Archive -Path $modDist -DestinationPath $zipMod
Compress-Archive -Path $winServerDist -DestinationPath $zipWinServer
if (-not $SkipLinuxServer) {
    $zipLinuxServer = Join-Path $dist "sts2_relay_server-linux-x64-$serverVersion.zip"
    if (Test-Path -LiteralPath $zipLinuxServer) { Remove-Item -LiteralPath $zipLinuxServer -Force }
    Compress-Archive -Path $linuxServerDist -DestinationPath $zipLinuxServer
}

Write-Output "Release archives written to $dist"


