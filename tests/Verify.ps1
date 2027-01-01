[CmdletBinding()]
param(
    [ValidateSet('Server', 'Client', 'All')]
    [string]$Suite = 'Server',
    [string]$GameRoot = 'E:\SteamLibrary\steamapps\common\Slay the Spire 2',
    [ValidateRange(1, 65535)]
    [int]$Port = 39231,
    [string]$LogDirectory
)

$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $PSScriptRoot

if ($Suite -in 'Client', 'All') {
    $gameData = Join-Path $GameRoot 'data_sts2_windows_x86_64'
    foreach ($assembly in 'sts2.dll', 'GodotSharp.dll', '0Harmony.dll', 'Steamworks.NET.dll') {
        if (-not (Test-Path -LiteralPath (Join-Path $gameData $assembly) -PathType Leaf)) {
            throw "Game assembly not found: $assembly in $gameData. Set -GameRoot to the game installation directory."
        }
    }

    dotnet build (Join-Path $root 'mod/Sts2RelayOptimizer.csproj') -c Release "-p:Sts2DataDir=$gameData"
    if ($LASTEXITCODE -ne 0) { throw 'Mod build failed.' }

    dotnet run --project (Join-Path $PSScriptRoot 'PatchProbe/PatchProbe.csproj') -c Release -- `
        $gameData (Join-Path $root 'mod/bin/Release/net9.0')
    if ($LASTEXITCODE -ne 0) { throw 'Patch Probe failed.' }
}

if ($Suite -in 'Server', 'All') {
    dotnet build (Join-Path $root 'server/Sts2RelayServer.csproj') -c Release
    if ($LASTEXITCODE -ne 0) { throw 'Server build failed.' }

    & (Join-Path $PSScriptRoot 'RelaySmoke.ps1') -Port $Port -StressPlayers 16 -CheckDataSessionCleanup -LogDirectory $LogDirectory
    & (Join-Path $PSScriptRoot 'RelayReturnSmoke.ps1') -Port $Port
}
