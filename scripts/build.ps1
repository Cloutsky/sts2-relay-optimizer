param(
    [string]$GameRoot = 'E:\SteamLibrary\steamapps\common\Slay the Spire 2',
    [string]$Configuration = 'Release',
    [switch]$SkipLinuxServer,
    [string]$Snapshot = ''
)

$ErrorActionPreference = 'Stop'
$projectRoot = Split-Path -Parent $PSScriptRoot
$dataDir = Join-Path $GameRoot 'data_sts2_windows_x86_64'
$assembly = Join-Path $dataDir 'sts2.dll'
if (-not (Test-Path -LiteralPath $assembly)) {
    throw "Game assembly not found: $assembly"
}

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

$dist = Join-Path $projectRoot 'dist'
if ($Snapshot) {
    if ($Snapshot -notmatch ('^' + [regex]::Escape($version) + '\.[1-9]\d*$')) {
        throw "Snapshot must use the current version with a positive fourth number: $version.N"
    }
    $priorSnapshots = Get-ChildItem -LiteralPath $dist -Directory -Filter "beta-$version.*" -ErrorAction SilentlyContinue |
        ForEach-Object { $_.Name.Substring(5) -as [version] }
    if (@($priorSnapshots | Where-Object { $_ -ge [version]$Snapshot }).Count -gt 0) {
        throw "Snapshot must be newer than every existing snapshot for $version."
    }
    $dist = Join-Path $dist "beta-$Snapshot"
    New-Item -ItemType Directory -Path $dist | Out-Null
}
$modDist = Join-Path $dist 'sts2_relay_optimizer'
$serverRoot = Join-Path $dist 'relay-server'
$winServerDist = Join-Path $serverRoot 'windows-x64'
$linuxServerDist = Join-Path $serverRoot 'linux-x64'
if (-not $Snapshot) {
    foreach ($path in @($modDist, $serverRoot)) {
        if (Test-Path -LiteralPath $path) {
            Remove-Item -LiteralPath $path -Recurse -Force
        }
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

if ($Snapshot) {
    $modArchiveVersion = "beta-$Snapshot"
    $serverArchiveVersion = "beta-$Snapshot"
} else {
    $modArchiveVersion = $version
    $serverArchiveVersion = $serverVersion
    Get-ChildItem -LiteralPath $dist -File -Filter 'sts2_relay_optimizer-*.zip' |
        Remove-Item -Force
    Get-ChildItem -LiteralPath $dist -File -Filter 'sts2_relay_server-*-x64-*.zip' |
        Remove-Item -Force
}
$zipMod = Join-Path $dist "sts2_relay_optimizer-$modArchiveVersion.zip"
$zipWinServer = Join-Path $dist "sts2_relay_server-windows-x64-$serverArchiveVersion.zip"
Compress-Archive -Path $modDist -DestinationPath $zipMod
Compress-Archive -Path $winServerDist -DestinationPath $zipWinServer
if (-not $SkipLinuxServer) {
    $zipLinuxServer = Join-Path $dist "sts2_relay_server-linux-x64-$serverArchiveVersion.zip"
    Compress-Archive -Path $linuxServerDist -DestinationPath $zipLinuxServer
}

if ($Snapshot) {
    Get-ChildItem -LiteralPath $dist -File -Filter '*.zip' | Sort-Object Name |
        ForEach-Object { "$((Get-FileHash -LiteralPath $_.FullName).Hash)  $($_.Name)" } |
        Set-Content -LiteralPath (Join-Path $dist 'SHA256SUMS.txt') -Encoding ascii
    $dllHash = (Get-FileHash -LiteralPath (Join-Path $modDist 'sts2_relay_optimizer.dll')).Hash
    "Snapshot: beta $Snapshot", "Built: $([DateTimeOffset]::Now.ToString('o'))", "DLL SHA-256: $dllHash" |
        Set-Content -LiteralPath (Join-Path $dist 'BUILDINFO.txt') -Encoding ascii
}
Write-Output "Archives written to $dist"


