[CmdletBinding()]
param([ValidateRange(1, 65535)][int]$Port = 39232)

$ErrorActionPreference = 'Stop'
$root = Join-Path ([IO.Path]::GetTempPath()) ("sts2-return-" + [guid]::NewGuid().ToString('N'))
$null = New-Item -ItemType Directory -Path $root
$config = Join-Path $root 'relay.json'
$server = Join-Path (Split-Path $PSScriptRoot -Parent) 'server/bin/Release/net9.0/Sts2RelayServer.dll'
$process = $null
$sockets = [Collections.Generic.List[IDisposable]]::new()
$timeout = [Threading.CancellationTokenSource]::new([TimeSpan]::FromSeconds(60))
$baseUrl = "http://127.0.0.1:$Port"

function Send-Control($request) {
    $request.protocol = 4
    Invoke-RestMethod "$baseUrl/api/control" -Method Post -ContentType 'application/json' `
        -Body ($request | ConvertTo-Json -Depth 8 -Compress) -TimeoutSec 5 -SkipHttpErrorCheck
}

function Start-Relay {
    $script:process = Start-Process (Get-Command dotnet).Source -PassThru -WindowStyle Hidden `
        -ArgumentList @("`"$server`"", '--config', "`"$config`"") -WorkingDirectory $root
    for ($attempt = 0; $attempt -lt 40; $attempt++) {
        if ($script:process.HasExited) { throw 'Relay exited before becoming ready.' }
        try {
            if ((Invoke-RestMethod "$baseUrl/api/health" -TimeoutSec 1).ok) { return }
        } catch {
            Start-Sleep -Milliseconds 150
        }
    }
    throw 'Relay failed to start.'
}

function Stop-Relay {
    foreach ($socket in $sockets) { $socket.Dispose() }
    $sockets.Clear()
    if ($script:process -and -not $script:process.HasExited) {
        $script:process.Kill()
        $script:process.WaitForExit()
    }
}

function Connect-Data($roomMember, [switch]$HostSocket, [switch]$PrivateHost) {
    $socket = [Net.WebSockets.ClientWebSocket]::new()
    $sockets.Add($socket)
    $null = $socket.ConnectAsync([uri]"ws://127.0.0.1:$Port/ws/data?token=$($roomMember.controlToken)",
        $timeout.Token).GetAwaiter().GetResult()
    if ($PrivateHost) {
        return
    }
    if ($HostSocket) {
        for ($attempt = 0; $attempt -lt 30; $attempt++) {
            $directory = Send-Control @{ action = 'list_rooms' }
            if ($directory.rooms | Where-Object { $_.roomId -eq $roomMember.roomId -and $_.joinable }) {
                return
            }
            Start-Sleep -Milliseconds 100
        }
        throw 'Host data connection was not published.'
    }
    $buffer = [ArraySegment[byte]]::new([byte[]]::new(4096))
    do {
        $receive = $socket.ReceiveAsync($buffer, $timeout.Token).GetAwaiter().GetResult()
        if ($receive.MessageType -eq 'Close') { throw 'Data channel closed before data_ready.' }
        $message = [Text.Encoding]::UTF8.GetString($buffer.Array, 0, $receive.Count) | ConvertFrom-Json
    } until ($message.event -eq 'data_ready')
}

function Assert-That([bool]$condition, [string]$message) {
    if (-not $condition) { throw $message }
}

function New-RematchFixture([string]$guestVersion, [string]$startTime) {
    $hostRoom = Send-Control @{
        action = 'create_room'; nickname = 'Host'; modVersion = 'return-test'
        returnSupported = $true; featureVersion = '1.6.0'
    }
    Connect-Data $hostRoom -HostSocket
    $guest = Send-Control @{
        action = 'join_room'; roomId = $hostRoom.roomId; netId = '42'
        nickname = 'Guest'; modVersion = 'return-test'; featureVersion = $guestVersion
    }
    Assert-That $guest.ok 'A guest with a differing feature version could not join.'
    Connect-Data $guest
    Assert-That (Send-Control @{
        action = 'register_return_run'; roomId = $hostRoom.roomId; hostToken = $hostRoom.hostToken
        startTime = $startTime; players = @('1', '42')
    }).ok 'Rematch registration failed.'
    Assert-That (Send-Control @{
        action = 'set_started'; hostToken = $hostRoom.hostToken; started = $true
    }).ok 'Rematch room did not start.'
    Assert-That (Send-Control @{
        action = 'finish_return_run'; roomId = $hostRoom.roomId; hostToken = $hostRoom.hostToken
    }).ok 'Rematch room did not finish.'
    @{
        Host = @{ action = 'rematch'; roomId = $hostRoom.roomId; hostToken = $hostRoom.hostToken; featureVersion = '1.6.0' }
        Guest = @{ action = 'rematch'; roomId = $hostRoom.roomId; clientToken = $guest.clientToken; featureVersion = $guestVersion }
    }
}

try {
    @{ ListenPort = $Port; BindAddress = '127.0.0.1' } | ConvertTo-Json | Set-Content -LiteralPath $config
    Start-Relay
    $create = @{
        action = 'create_room'; nickname = 'Host'; modVersion = 'return-test'
        returnSupported = $true; reconnectEnabled = $true
    }
    $hostRoom = Send-Control $create
    Connect-Data $hostRoom -HostSocket
    $join = @{
        action = 'join_room'; roomId = $hostRoom.roomId; netId = '42'
        nickname = 'Guest'; modVersion = 'return-test'; reconnectEnabled = $true
    }
    $guest = Send-Control $join
    Connect-Data $guest

    $register = @{
        action = 'register_return_run'; roomId = $hostRoom.roomId; hostToken = $hostRoom.hostToken
        startTime = '100'; players = @('1', '42')
    }
    Assert-That (Send-Control $register).ok 'Register failed.'
    Assert-That (Send-Control @{
        action = 'set_started'; hostToken = $hostRoom.hostToken; started = $true
    }).ok 'Start failed.'
    $query = @{
        action = 'return_room_status'; roomId = $hostRoom.roomId; netId = '42'
        modVersion = 'return-test'; returnKey = $guest.returnKey; rejoinToken = $guest.rejoinToken
    }
    Assert-That ((Send-Control $query).status -eq 'waiting') 'Connected seat was offered for replacement.'
    $sockets[1].Dispose()
    for ($attempt = 0; $attempt -lt 25; $attempt++) {
        $live = Send-Control $query
        if ($live.status -eq 'running') { break }
        Start-Sleep -Milliseconds 100
    }
    Assert-That ($live.status -eq 'running' -and $live.room.rejoinable) 'Running return was not discovered.'
    Stop-Relay
    Start-Relay

    Assert-That ((Send-Control $query).status -eq 'waiting') 'Offline saved room should remain recoverable.'
    $create.returnRoomId = $hostRoom.roomId
    $create.returnHostKey = 'incorrect'
    $create.returnStartTime = '100'
    $create.savedSlots = @(
        @{ netId = '1'; name = 'Host'; isHost = $true },
        @{ netId = '42'; name = 'Guest'; isHost = $false }
    )
    Assert-That ((Send-Control $create).errorCode -eq 'return_unavailable') 'Invalid host proof reused the room.'
    $create.returnHostKey = $hostRoom.returnHostKey
    $loaded = Send-Control $create
    Assert-That ($loaded.ok -and $loaded.roomId -eq $hostRoom.roomId) 'Reload did not reuse the original room ID.'
    Connect-Data $loaded -HostSocket
    Assert-That ((Send-Control $query).status -eq 'waiting') 'Return allowed before native lobby readiness.'
    Assert-That (Send-Control @{
        action = 'return_lobby_ready'; roomId = $loaded.roomId; hostToken = $loaded.hostToken
    }).ok 'Load lobby readiness failed.'
    $saved = Send-Control $query
    Assert-That ($saved.status -eq 'loaded' -and $saved.startTime -eq '100') 'Saved room was not discovered.'
    $badQuery = $query.Clone()
    $badQuery.returnKey = 'incorrect'
    Assert-That ((Send-Control $badQuery).status -eq 'waiting') 'Invalid proof exposed the private return result.'
    $join.returnKey = $guest.returnKey
    $returned = Send-Control $join
    Assert-That ($returned.ok -and $returned.returnKey -eq $guest.returnKey) 'Loaded join failed or changed the return proof.'
    $finish = @{ action = 'finish_return_run'; roomId = $loaded.roomId; hostToken = $hostRoom.hostToken }
    Assert-That (-not (Send-Control $finish).ok) 'Previous host generation terminated a new session.'
    $finish.hostToken = $loaded.hostToken
    Assert-That (Send-Control $finish).ok 'Terminal state was not accepted.'
    Stop-Relay
    Start-Relay
    Assert-That ((Send-Control $query).status -eq 'ended') 'Terminal state was not persisted.'
    Assert-That ((Send-Control $create).errorCode -eq 'return_unavailable') 'An ended room was re-opened.'
    Write-Output 'PASS: live return, restart, same room ID, saved lobby readiness, private claims, stale host, terminal state'

    $archiveHost = Send-Control @{
        action = 'create_room'; nickname = 'Host'; modVersion = 'return-test'
        returnSupported = $true; reconnectEnabled = $true
    }
    Connect-Data $archiveHost -HostSocket
    $archiveGuest = Send-Control @{
        action = 'join_room'; roomId = $archiveHost.roomId; netId = '42'
        nickname = 'Guest'; modVersion = 'return-test'; reconnectEnabled = $true
    }
    Connect-Data $archiveGuest
    Assert-That (Send-Control @{
        action = 'register_return_run'; roomId = $archiveHost.roomId; hostToken = $archiveHost.hostToken
        startTime = '200'; players = @('1','42')
    }).ok 'Archived run registration failed.'
    $abandon = @{
        action = 'finish_return_run'; roomId = $archiveHost.roomId
        abandonHostKey = $archiveHost.returnHostKey; startTime = '200'
    }
    Assert-That ((Send-Control $abandon).errorCode -eq 'return_in_use') 'A live lobby accepted archive abandonment.'
    Send-Control @{ action = 'close_room'; hostToken = $archiveHost.hostToken } | Out-Null
    $invalidAbandon = $abandon.Clone()
    $invalidAbandon.startTime = '201'
    Assert-That (-not (Send-Control $invalidAbandon).ok) 'Archive abandonment accepted a mismatched run.'
    Assert-That ((Send-Control $abandon).ok -and (Send-Control $abandon).ok) 'Archive abandonment was not idempotent.'
    Assert-That ((Send-Control @{
        action = 'return_room_status'; roomId = $archiveHost.roomId; netId = '42'
        modVersion = 'return-test'; returnKey = $archiveGuest.returnKey
    }).status -eq 'ended') 'Archive abandonment left the old return entry available.'
    Write-Output 'PASS: offline archive abandonment and return entry invalidation'

    $mixed = New-RematchFixture '' '101'
    Assert-That ((Send-Control $mixed.Host).state -eq 'unavailable') 'Mixed versions offered a rematch.'

    $left = New-RematchFixture '1.6.0' '102'
    $left.Host.vote = $true
    Assert-That ((Send-Control $left.Host).state -eq 'voting') 'One vote started the next game.'
    Send-Control @{ action = 'leave_room'; clientToken = $left.Guest.clientToken } | Out-Null
    Assert-That ((Send-Control $left.Host).state -eq 'closed') 'Leaving did not close the vote.'

    $party = New-RematchFixture '1.6.0' '103'
    $party.Host.vote = $true
    Assert-That ((Send-Control $party.Host).votes -contains '1') 'Host vote missing.'
    $party.Host.vote = $false
    Assert-That ((Send-Control $party.Host).votes -notcontains '1') 'Vote could not be withdrawn.'
    $party.Guest.vote = $true
    Assert-That ((Send-Control $party.Guest).state -eq 'voting') 'Guest vote alone committed the rematch.'
    $party.Host.vote = $true
    Assert-That ((Send-Control $party.Host).state -eq 'committed') 'Unanimous vote failed.'
    Send-Control @{ action = 'close_room'; hostToken = $party.Host.hostToken } | Out-Null
    $newRoom = Send-Control @{
        action = 'create_room'; nickname = 'Host'; modVersion = 'return-test'; featureVersion = '1.6.0'
        rematchFrom = $party.Host.roomId; rematchToken = $party.Host.hostToken
    }
    Assert-That ($newRoom.ok -and $newRoom.roomId -ne $party.Host.roomId) 'Successor room was not created.'
    Connect-Data $newRoom -PrivateHost
    $party.Host.ready = $true
    Send-Control $party.Host | Out-Null
    for ($attempt = 0; $attempt -lt 25; $attempt++) {
        $next = Send-Control $party.Guest
        if ($next.room) { break }
        Start-Sleep -Milliseconds 100
    }
    Assert-That ($next.room.roomId -eq $newRoom.roomId) 'Guest could not discover the successor.'
    $nextJoin = @{
        action = 'join_room'; roomId = $newRoom.roomId; netId = '42'
        nickname = 'Guest'; modVersion = 'return-test'; featureVersion = '1.6.0'
    }
    Assert-That ((Send-Control $nextJoin).errorCode -eq 'rematch_unavailable') 'Missing old seat proof was accepted.'
    $nextJoin.rematchToken = $party.Guest.clientToken
    Assert-That (Send-Control $nextJoin).ok 'Original guest could not join the successor.'
    Write-Output 'PASS: mixed-version fallback, vote withdrawal, player leaves, unanimous handoff and private successor'
}
finally {
    Stop-Relay
    $timeout.Dispose()
    Remove-Item -LiteralPath $config, ($config + '.return-runs.json') -ErrorAction SilentlyContinue
    [IO.Directory]::Delete($root)
}
