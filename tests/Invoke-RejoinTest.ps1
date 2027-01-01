[CmdletBinding()]
param(
    [string]$GameRoot = 'E:\SteamLibrary\steamapps\common\Slay the Spire 2',
    [string]$Scenario,
    [string]$Card,
    [string]$DriverExtension,
    [string[]]$ExtraMod = @(),
    [ValidateRange(5,16)][int]$LargeRoomPlayers = 5,
    [switch]$CopyGameFiles,
    [switch]$ShowWindows,
    [ValidateRange(0, 60)][int]$HoldSeconds = 0,
    [switch]$NormalSpeed,
    [ValidateRange(10, 180)][int]$TimeoutSeconds = 30
)

$ErrorActionPreference = 'Stop'
$builtInScenarios = @{
    QuickSlCancel = 'QuickSl.ps1'; RejoinQuickSl = 'QuickSl.ps1'
    QuickSl = 'QuickSl.ps1'; QuickSlDisabled = 'QuickSl.ps1'; LargeRoomQuickSl = 'QuickSl.ps1'
    RoomFeatures = 'RoomFeatures.ps1'; TreasureFightDisabled = 'TreasureFight.ps1'
    DecisionHistory = 'DecisionHistory.ps1'
    Lobby = 'Lobby.ps1'; LobbyReady = 'LobbyReady.ps1'; Card = 'Card.ps1'
    ForcedEndTurn = 'ForcedEndTurn.ps1'; PrivateRejoin = 'PrivateRejoin.ps1'
    FirstCard = 'FirstCard.ps1'; EndTurn = 'EndTurn.ps1'
    FourPlayerRejoin = 'FourPlayerRejoin.ps1'
    FourPlayerReturn = 'FourPlayerRejoin.ps1'
    LimitBreakRejoin = 'LimitBreakRejoin.ps1'
    LargeRoomRejoin = 'LimitBreakRejoin.ps1'
    LargeRoomMismatch = 'LargeRoomMismatch.ps1'
    LargeRoomLoad = 'LargeRoomLoad.ps1'
    TreasureFight = 'TreasureFight.ps1'; FourPlayerTreasureFight = 'TreasureFight.ps1'
}
if (-not $Scenario) {
    throw "Choose -Scenario: $($builtInScenarios.Keys | Sort-Object | Join-String -Separator ', ') or pass a scenario script path."
}
if ($Scenario -eq 'Card' -and -not $Card) { throw '-Scenario Card requires -Card <card-id>.' }
if ($HoldSeconds -and -not $ShowWindows) { throw '-HoldSeconds requires -ShowWindows.' }
$scenarioPath = if ($builtInScenarios.ContainsKey($Scenario)) {
    Join-Path $PSScriptRoot "RejoinDriver/$($builtInScenarios[$Scenario])"
} else {
    (Resolve-Path -LiteralPath $Scenario).Path
}
$scenarioArguments = @{}
if ($Card) { $scenarioArguments.Card = $Card }
if ($Scenario -eq 'FourPlayerReturn') { $scenarioArguments.UseReturnMenu = $true }
$clients = @('client')
if ($Scenario -in @('RoomFeatures', 'DecisionHistory') -and !$DriverExtension) {
    $DriverExtension = Join-Path $PSScriptRoot "RejoinDriver/$Scenario.cs"
}
if ($Scenario -in @('TreasureFight', 'FourPlayerTreasureFight', 'TreasureFightDisabled') -and !$DriverExtension) {
    $DriverExtension = Join-Path $PSScriptRoot 'RejoinDriver/TreasureFight.cs'
}
if ($Scenario -in @('FourPlayerRejoin', 'FourPlayerReturn', 'FourPlayerTreasureFight')) { $clients += @('client2', 'client3') }
if ($Scenario -in @('LargeRoomQuickSl', 'LargeRoomRejoin', 'LimitBreakRejoin')) {
    $clients += @(2..($LargeRoomPlayers - 1) | ForEach-Object { "client$_" })
}
$roles = @('host') + $clients
$timer = [Diagnostics.Stopwatch]::StartNew()
$project = Split-Path $PSScriptRoot
$game = (Resolve-Path -LiteralPath $GameRoot).Path
$data = Join-Path $game 'data_sts2_windows_x86_64'
$id = 'relay-rejoin-' + [Guid]::NewGuid().ToString('N').Substring(0, 12)
$logs = Join-Path $project "test-results/$id"
# Hard links require the game volume. Use a local copy when only the workspace is writable.
$stageParent = Join-Path ([IO.Path]::GetPathRoot($game)) 'CodexTest'
if ($CopyGameFiles) { $stageParent = $logs }
$stage = Join-Path $stageParent $id
$stageCreated = $false
$processes = [Collections.Generic.List[Diagnostics.Process]]::new()
$games = @{}
$mailboxes = @{}
$states = @{}
$phase = 'build'
$report = [ordered]@{ status = 'FAIL'; scenario = [IO.Path]::GetFileNameWithoutExtension($scenarioPath); logs = $logs }
if ($builtInScenarios.ContainsKey($Scenario)) { $report.scenario = $Scenario }
$speed = if ($NormalSpeed) { 'normal' } else { 'fast' }
$report.speed = $speed

function Write-Json([string]$Path, $Value) {
    [IO.File]::WriteAllText($Path, (ConvertTo-Json -InputObject $Value -Depth 24 -Compress))
}

function Build-Project([string]$Name, [string]$Path, [string[]]$Properties) {
    $buildLog = Join-Path $logs "build-$Name.log"
    & dotnet build $Path -c Release --nologo @Properties *> $buildLog
    if ($LASTEXITCODE -ne 0) { throw "Build failed. See $buildLog" }
}

function Stop-TestProcess([Diagnostics.Process]$Process) {
    if (-not $Process.HasExited) {
        try { $Process.Kill($true) }
        catch [InvalidOperationException] { if (-not $Process.HasExited) { throw } }
        if (-not $Process.WaitForExit(5000)) { throw "Test process $($Process.Id) failed to exit." }
    }
}

function Add-TestGameFile([string]$Source, [string]$Destination) {
    if ($CopyGameFiles) { Copy-Item -LiteralPath $Source -Destination $Destination }
    else { $null = New-Item -ItemType HardLink -Path $Destination -Target $Source }
}

function Start-TestPeer([string]$Role) {
    $index = [array]::IndexOf($roles, $Role.ToLowerInvariant())
    if ($index -lt 0) { throw "Unknown test peer $Role." }
    $directory = Join-Path $logs "$Role/data"
    $mailbox = Join-Path $logs "$Role/mailbox"
    $null = New-Item -ItemType Directory -Path $directory, $mailbox -Force
    $number = $index + 1
    $config = Join-Path $directory 'SlayTheSpire2/sts2_relay_optimizer'
    $settings = Join-Path $directory 'SlayTheSpire2/default/1'
    $null = New-Item -ItemType Directory -Path $config, $settings -Force
    $relayConfig = Join-Path $config 'config.json'
    $preferences = @{
        LargeRooms = $Role -eq 'host' -and $Scenario -in @('LargeRoomQuickSl', 'LargeRoomRejoin', 'LimitBreakRejoin', 'LargeRoomMismatch')
        QuickSlEnabled = $Scenario -ne 'QuickSlDisabled' -or $Role -eq 'host'
        Enabled = $true; ReconnectEnabled = $Scenario -ne 'LargeRoomQuickSl'; ServerHost = '127.0.0.1'
        ServerPort = $port; Nickname = "RelayTest-$Role"; ClientNetId = (900000000000000000L + $number).ToString()
    }
    if ($Scenario -eq 'TreasureFightDisabled' -and $Role -ne 'host') { $preferences.TreasureFightEnabled = $false }
    if ($Scenario -eq 'DecisionHistory' -and $Role -eq 'client') { $preferences.ShowDecisionHistory = $false }
    if ($Scenario -ne 'RoomFeatures' -or !(Test-Path -LiteralPath $relayConfig)) {
        Write-Json $relayConfig $preferences
    }
    $settingsFile = Join-Path $settings 'settings.save'
    if (-not (Test-Path -LiteralPath $settingsFile)) {
        $modList = @()
        if ($Role -eq 'host' -and $Scenario -eq 'LargeRoomMismatch') {
            $modList += @{ id = 'STS2-MultiplayerLimitBreak'; is_enabled = $false; source = 'mods_directory' }
        }
        Write-Json $settingsFile @{
            schema_version = 8; seen_ea_disclaimer = $true; skip_intro_logo = $true; language = 'eng'
            mod_settings = @{ mods_enabled = $true; mod_list = $modList }
        }
    }
    $saves = Join-Path $settings 'modded/profile1/saves'
    $prefs = Join-Path $saves 'prefs.save'
    if (-not (Test-Path -LiteralPath $prefs)) {
        $null = New-Item -ItemType Directory -Path $saves -Force
        Write-Json $prefs @{ schema_version = 2; fast_mode = $speed; upload_data = $false }
    }
    $gameLog = Join-Path $logs "$Role-$($processes.Count).log"
    $gameArguments = @('--log-file', "`"$gameLog`"", '--force-steam', 'off')
    $windowStyle = 'Hidden'
    if ($ShowWindows) {
        $windowStyle = 'Normal'
        $position = "$(($index % 2) * 900),$(40 + [math]::Floor($index / 2) * 570)"
        $gameArguments += @('--windowed', '--resolution', '900x540', '--position', $position)
    } else {
        $gameArguments += '--headless'
    }
    $process = Start-Process -FilePath (Join-Path $stage 'SlayTheSpire2.exe') -WorkingDirectory $stage `
        -ArgumentList $gameArguments `
        -Environment @{ APPDATA = $directory; STS2_REJOIN_DRIVER_DIR = $mailbox } -WindowStyle $windowStyle -PassThru
    $processes.Add($process)
    $games[$Role] = $process
    $mailboxes[$Role] = $mailbox
}

function Restart-TestPeer([string]$Role) {
    Stop-TestProcess $games[$Role]
    foreach ($name in @('request.json', 'request.json.tmp', 'response.json', 'response.json.tmp')) {
        $file = Join-Path $mailboxes[$Role] $name
        if (Test-Path -LiteralPath $file) { Remove-Item -LiteralPath $file }
    }
    $states.Remove($Role)
    Start-TestPeer $Role
}

function Send-Game(
    [string]$Role,
    [string]$Command,
    [hashtable]$Arguments = @{}
) {
    $process = $games[$Role]
    if ($null -eq $process) { throw "Test peer $Role has not started." }
    $directory = $mailboxes[$Role]
    $request = Join-Path $directory 'request.json'
    $response = Join-Path $directory 'response.json'
    $requestId = [Guid]::NewGuid().ToString('N')
    Write-Json "$request.tmp" @{ id = $requestId; command = $Command; args = $Arguments }
    [IO.File]::Move("$request.tmp", $request)
    $deadline = [Diagnostics.Stopwatch]::StartNew()
    while ($deadline.Elapsed.TotalSeconds -lt $TimeoutSeconds) {
        if ($process.HasExited) { throw "$Role game exited ($($process.ExitCode)) during $Command." }
        if (Test-Path -LiteralPath $response) {
            $reply = Get-Content -LiteralPath $response -Raw | ConvertFrom-Json -AsHashtable
            if ($reply.id -eq $requestId) {
                Remove-Item -LiteralPath $response
                if ($reply.error) { throw "${Role}/${Command}: $($reply.error)" }
                if ($Command -eq 'state') {
                    $states[$Role] = $reply.result
                    if ($reply.result.failure) { throw "$Role game reported $($reply.result.failure)" }
                }
                return $reply.result
            }
        }
        Start-Sleep -Milliseconds 35
    }
    throw "$Role timed out during command $Command."
}

function Wait-Game([string]$Role, [string]$Condition, [scriptblock]$Until) {
    $deadline = [Diagnostics.Stopwatch]::StartNew()
    do {
        $reading = Send-Game $Role state
        if (& $Until $reading) { return $reading }
        Start-Sleep -Milliseconds 100
    } while ($deadline.Elapsed.TotalSeconds -lt $TimeoutSeconds)
    throw "$Role timed out waiting for $Condition."
}

try {
    $null = New-Item -ItemType Directory -Path $logs -Force
    if (-not (Test-Path -LiteralPath (Join-Path $data 'sts2.dll'))) { throw "Game assembly not found in $data" }
    $dataProperty = "-p:Sts2DataDir=$data"
    Build-Project mod (Join-Path $project 'mod/Sts2RelayOptimizer.csproj') @($dataProperty)
    Build-Project server (Join-Path $project 'server/Sts2RelayServer.csproj') @()
    $driverOutput = Join-Path $logs 'driver'
    $driverProperties = @($dataProperty, '-o', $driverOutput,
        "-p:IntermediateOutputPath=$(Join-Path $driverOutput 'obj')/")
    if ($DriverExtension) {
        $driverProperties += "-p:DriverExtension=$((Resolve-Path -LiteralPath $DriverExtension).Path)"
    }
    Build-Project driver (Join-Path $PSScriptRoot 'RejoinDriver/RejoinDriver.csproj') $driverProperties
    $modDll = Join-Path $project 'mod/bin/Release/net9.0/sts2_relay_optimizer.dll'
    $report.dllSha256 = (Get-FileHash -LiteralPath $modDll).Hash.ToLowerInvariant()
    $report.gameVersion = (Get-Content -LiteralPath (Join-Path $game 'release_info.json') -Raw | ConvertFrom-Json).version
    $report.buildSeconds = [math]::Round($timer.Elapsed.TotalSeconds, 1)

    $phase = 'stage'
    $null = New-Item -ItemType Directory -Path $stage
    $stageCreated = $true
    $null = New-Item -ItemType Directory -Path (Join-Path $stage 'mods')
    $stagedData = Join-Path $stage (Split-Path $data -Leaf)
    $null = New-Item -ItemType Directory -Path $stagedData
    Get-ChildItem -LiteralPath $game -File | Where-Object {
        $_.Name -in @('SlayTheSpire2.exe', 'SlayTheSpire2.pck', 'release_info.json', 'crashpad_handler.exe') -or $_.Extension -eq '.dll'
    } | ForEach-Object {
        Add-TestGameFile $_.FullName (Join-Path $stage $_.Name)
    }
    foreach ($file in Get-ChildItem -LiteralPath $data -File -Recurse) {
        $relative = [IO.Path]::GetRelativePath($data, $file.FullName)
        $path = Join-Path $stagedData $relative
        $null = New-Item -ItemType Directory -Path (Split-Path $path) -Force
        Add-TestGameFile $file.FullName $path
    }
    foreach ($pair in @(
        @{ dll = $modDll; manifest = Join-Path $project 'sts2_relay_optimizer.json' }
        @{ dll = Join-Path $driverOutput 'relay_rejoin_driver.dll'; manifest = Join-Path $PSScriptRoot 'RejoinDriver/relay_rejoin_driver.json' }
    )) {
        $modDirectory = Join-Path $stage "mods/$([IO.Path]::GetFileNameWithoutExtension($pair.dll))"
        $null = New-Item -ItemType Directory -Path $modDirectory
        Copy-Item -LiteralPath $pair.dll, $pair.manifest -Destination $modDirectory
    }
    foreach ($extra in $ExtraMod) {
        $directory = Get-Item -LiteralPath $extra
        if (-not $directory.PSIsContainer -or (Test-Path -LiteralPath (Join-Path $stage "mods/$($directory.Name)"))) {
            throw "Expected a separate mod directory for -ExtraMod: $extra"
        }
        Copy-Item -LiteralPath $directory.FullName -Destination (Join-Path $stage 'mods') -Recurse
    }

    $phase = 'server'
    $listener = [Net.Sockets.TcpListener]::new([Net.IPAddress]::Loopback, 0)
    try {
        $listener.Start()
        $port = $listener.LocalEndpoint.Port
    }
    finally { $listener.Stop() }
    $serverConfig = Join-Path $logs 'relay-config.json'
    Write-Json $serverConfig @{ ListenPort = $port; BindAddress = '127.0.0.1'; RejoinReservationSeconds = 900 }
    $serverDll = Join-Path $project 'server/bin/Release/net9.0/Sts2RelayServer.dll'
    $server = Start-Process -FilePath (Get-Command dotnet).Source -WorkingDirectory $logs `
        -ArgumentList @("`"$serverDll`"", '--config', "`"$serverConfig`"") -WindowStyle Hidden -PassThru `
        -RedirectStandardOutput (Join-Path $logs 'server.stdout.log') -RedirectStandardError (Join-Path $logs 'server.stderr.log')
    $processes.Add($server)
    $startup = [Diagnostics.Stopwatch]::StartNew()
    do {
        if ($server.HasExited) { throw "Local relay exited ($($server.ExitCode))." }
        $health = try { Invoke-RestMethod "http://127.0.0.1:$port/api/health" -TimeoutSec 1 } catch { $null }
        if ($health) { break }
        Start-Sleep -Milliseconds 100
    } while ($startup.Elapsed.TotalSeconds -lt $TimeoutSeconds)
    if (-not $health) { throw 'Local relay health check timed out.' }

    $phase = 'scenario'
    foreach ($role in $roles) { Start-TestPeer $role }
    $report.result = & $scenarioPath @scenarioArguments
    foreach ($role in $roles) { $null = Send-Game $role state }
    if ($HoldSeconds) { Start-Sleep -Seconds $HoldSeconds }
    $report.status = 'PASS'
}
catch {
    $report.phase = $phase
    $report.error = $_.Exception.Message
    $report.errorAt = $_.ScriptStackTrace
}
finally {
    $cleanupErrors = @(
        for ($index = $processes.Count - 1; $index -ge 0; $index--) {
            try { Stop-TestProcess $processes[$index] } catch { $_.Exception.Message }
        }
        if ($stageCreated -and (Test-Path -LiteralPath $stage)) {
            try {
                $resolvedStage = Get-Item -LiteralPath $stage
                if ($resolvedStage.FullName -ne $stage -or $resolvedStage.Parent.FullName -ne $stageParent -or
                    ($resolvedStage.Attributes -band [IO.FileAttributes]::ReparsePoint)) {
                    throw "Unexpected staging path $stage"
                }
                Remove-Item -LiteralPath $resolvedStage.FullName -Recurse -Force
            }
            catch { $_.Exception.Message }
        }
    )
    if ($cleanupErrors.Count) { $report.status = 'FAIL'; $report.cleanupErrors = $cleanupErrors }
    $report.seconds = [math]::Round($timer.Elapsed.TotalSeconds, 1)
    Write-Json (Join-Path $logs 'last-state.json') $states
    Write-Json (Join-Path $logs 'result.json') $report
}

ConvertTo-Json -InputObject $report -Depth 24 -Compress
if ($report.status -ne 'PASS') { exit 1 }
