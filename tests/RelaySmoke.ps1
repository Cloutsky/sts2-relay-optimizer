[CmdletBinding()]
param(
    [int]$Port = 39231
)

$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $PSScriptRoot
$publishedServer = Join-Path $root 'dist\relay-server\windows-x64\Sts2RelayServer.exe'
$serverDll = Join-Path $root 'server\bin\Release\net9.0\Sts2RelayServer.dll'
if (-not (Test-Path -LiteralPath $publishedServer) -and
    -not (Test-Path -LiteralPath $serverDll)) {
    throw 'Server build not found.'
}

$temp = Join-Path $env:TEMP ("sts2-relay-smoke-" + [guid]::NewGuid().ToString('N'))
New-Item -ItemType Directory -Path $temp | Out-Null
$config = Join-Path $temp 'relay-config.json'
$process = $null
$control = $null
$hostData = $null
$clientData = $null

function Invoke-Control([hashtable]$Body) {
    $json = $Body | ConvertTo-Json -Depth 20 -Compress
    return Invoke-RestMethod `
        -Method Post `
        -Uri "http://127.0.0.1:$Port/api/control" `
        -ContentType 'application/json' `
        -Body $json `
        -SkipHttpErrorCheck `
        -TimeoutSec 10
}

function Receive-Text($Socket, [byte[]]$Buffer) {
    $segment = [ArraySegment[byte]]::new($Buffer)
    $result = $Socket.ReceiveAsync(
        $segment,
        [Threading.CancellationToken]::None).GetAwaiter().GetResult()
    return [pscustomobject]@{
        Result = $result
        Text = [Text.Encoding]::UTF8.GetString($Buffer, 0, $result.Count)
    }
}

function Write-BeUInt64([byte[]]$Buffer, [int]$Offset, [uint64]$Value) {
    for ($i = 7; $i -ge 0; $i--) {
        $Buffer[$Offset + $i] = [byte]($Value -band 0xff)
        $Value = $Value -shr 8
    }
}

function Write-BeInt32([byte[]]$Buffer, [int]$Offset, [int]$Value) {
    $Buffer[$Offset] = [byte](($Value -shr 24) -band 0xff)
    $Buffer[$Offset + 1] = [byte](($Value -shr 16) -band 0xff)
    $Buffer[$Offset + 2] = [byte](($Value -shr 8) -band 0xff)
    $Buffer[$Offset + 3] = [byte]($Value -band 0xff)
}

function Read-BeUInt64([byte[]]$Buffer, [int]$Offset) {
    [uint64]$value = 0
    for ($i = 0; $i -lt 8; $i++) {
        $value = ($value -shl 8) -bor $Buffer[$Offset + $i]
    }
    return $value
}

function Read-BeInt32([byte[]]$Buffer, [int]$Offset) {
    [uint32]$value = 0
    for ($i = 0; $i -lt 4; $i++) {
        $value = ($value -shl 8) -bor $Buffer[$Offset + $i]
    }
    return [int]$value
}

try {
    $psi = [Diagnostics.ProcessStartInfo]::new()
    if (Test-Path -LiteralPath $publishedServer) {
        $psi.FileName = $publishedServer
    } else {
        $psi.FileName = 'dotnet'
        $psi.ArgumentList.Add($serverDll)
    }
    $psi.ArgumentList.Add('--port')
    $psi.ArgumentList.Add("$Port")
    $psi.ArgumentList.Add('--config')
    $psi.ArgumentList.Add($config)
    $psi.WorkingDirectory = $root
    $psi.UseShellExecute = $false
    $psi.CreateNoWindow = $true
    $psi.RedirectStandardOutput = $true
    $psi.RedirectStandardError = $true
    $process = [Diagnostics.Process]::Start($psi)
    $null = $process.BeginOutputReadLine()
    $null = $process.BeginErrorReadLine()

    $health = $null
    for ($i = 0; $i -lt 60; $i++) {
        Start-Sleep -Milliseconds 100
        try {
            $candidate = Invoke-RestMethod `
                -Uri "http://127.0.0.1:$Port/api/health" `
                -TimeoutSec 2
            if ($candidate.ok -and
                $candidate.protocol -eq 4 -and
                $candidate.transport -eq 'websocket') {
                $health = $candidate
                break
            }
        } catch {
        }
    }
    if ($null -eq $health) {
        throw "Server health endpoint did not become ready on port $Port."
    }

    $ping = Invoke-Control @{
        action = 'ping'
        protocol = 4
    }
    if (-not $ping.ok -or
        $ping.protocol -ne 4 -or
        $ping.transport -ne 'websocket') {
        throw 'HTTP control ping did not return protocol 4 over WebSocket transport.'
    }

    $oldProtocol = Invoke-Control @{
        action = 'create_room'
        protocol = 3
        roomName = 'Old Protocol'
        nickname = 'Old Client'
        netId = '1'
        maxPlayers = 4
        modVersion = '1.3.0'
    }
    if ($oldProtocol.ok -or $oldProtocol.errorCode -ne 'version_mismatch') {
        throw 'Server accepted an obsolete protocol-3 room request.'
    }

    $created = Invoke-Control @{
        action = 'create_room'
        protocol = 4
        roomName = 'Smoke Room'
        nickname = 'Smoke Host'
        netId = '1'
        maxPlayers = 4
        modVersion = '1.4.0'
        savedSlots = @(
            @{
                netId = '1'
                name = 'Smoke Host'
                character = 'IRONCLAD'
                isHost = $true
            },
            @{
                netId = '4242424242'
                name = 'Smoke Client'
                character = 'SILENT'
                isHost = $false
            }
        )
    }
    if (-not $created.ok -or
        [string]::IsNullOrWhiteSpace($created.roomId) -or
        [string]::IsNullOrWhiteSpace($created.hostToken) -or
        [string]::IsNullOrWhiteSpace($created.controlToken)) {
        throw "Create room failed: $($created.error)"
    }

    $listed = Invoke-Control @{
        action = 'list_rooms'
        protocol = 4
    }
    $room = @($listed.rooms | Where-Object roomId -eq $created.roomId)
    if (-not $listed.ok -or
        $room.Count -ne 1 -or
        @($room[0].savedSlots).Count -ne 2 -or
        $room[0].transport -ne 'websocket') {
        throw 'Created room, transport, or saved slots were not returned correctly.'
    }

    $joined = Invoke-Control @{
        action = 'join_room'
        protocol = 4
        roomId = $created.roomId
        nickname = 'Smoke Client'
        netId = '4242424242'
        modVersion = '1.4.0'
    }
    if (-not $joined.ok -or
        [string]::IsNullOrWhiteSpace($joined.clientToken) -or
        [string]::IsNullOrWhiteSpace($joined.rejoinToken) -or
        [string]::IsNullOrWhiteSpace($joined.controlToken)) {
        throw "Join room failed: $($joined.error)"
    }

    $alreadyJoined = Invoke-Control @{
        action = 'join_room'
        protocol = 4
        roomId = $created.roomId
        nickname = 'Smoke Client'
        netId = '4242424242'
        modVersion = '1.4.0'
        rejoinToken = $joined.rejoinToken
    }
    if (-not $alreadyJoined.ok -or
        $alreadyJoined.rejoinToken -eq $joined.rejoinToken) {
        throw 'Private rejoin credential was not rotated.'
    }

    $started = Invoke-Control @{
        action = 'set_started'
        hostToken = $created.hostToken
        started = $true
    }
    if (-not $started.ok) {
        throw "Set started failed: $($started.error)"
    }

    $privateRoom = Invoke-Control @{
        action = 'list_rooms'
        protocol = 4
    }
    $unclaimed = @($privateRoom.rooms | Where-Object roomId -eq $created.roomId)
    if ($unclaimed.Count -ne 1 -or
        -not $unclaimed[0].started -or
        $unclaimed[0].joinable -or
        -not $unclaimed[0].rejoinable) {
        throw 'Started room was not marked private and rejoinable.'
    }
    $unauthorizedJoin = Invoke-Control @{
        action = 'join_room'
        protocol = 4
        roomId = $created.roomId
        nickname = 'Intruder'
        netId = '999999999'
        modVersion = '1.4.0'
    }
    if ($unauthorizedJoin.ok -or
        $unauthorizedJoin.errorCode -ne 'rejoin_denied') {
        throw 'Started room accepted a client without a rejoin credential.'
    }

    $buffer = [byte[]]::new(65536)
    $control = [Net.WebSockets.ClientWebSocket]::new()
    $null = $control.ConnectAsync(
        [Uri]"ws://127.0.0.1:$Port/ws/control?token=$($created.controlToken)",
        [Threading.CancellationToken]::None).GetAwaiter().GetResult()
    $initial = Receive-Text $control $buffer
    if ($initial.Text -notmatch '"event"\s*:\s*"roster"') {
        throw "WebSocket control did not send an initial roster: $($initial.Text)"
    }

    $hostData = [Net.WebSockets.ClientWebSocket]::new()
    $null = $hostData.ConnectAsync(
        [Uri]"ws://127.0.0.1:$Port/ws/data?token=$($created.controlToken)",
        [Threading.CancellationToken]::None).GetAwaiter().GetResult()
    $clientData = [Net.WebSockets.ClientWebSocket]::new()
    $null = $clientData.ConnectAsync(
        [Uri]"ws://127.0.0.1:$Port/ws/data?token=$($alreadyJoined.controlToken)",
        [Threading.CancellationToken]::None).GetAwaiter().GetResult()

    $clientReady = Receive-Text $clientData $buffer
    if ($clientReady.Result.MessageType -ne [Net.WebSockets.WebSocketMessageType]::Text -or
        $clientReady.Text -notmatch '"event"\s*:\s*"data_ready"') {
        throw "Client data channel did not receive data_ready: $($clientReady.Text)"
    }
    $peerEvent = Receive-Text $hostData $buffer
    if ($peerEvent.Result.MessageType -ne [Net.WebSockets.WebSocketMessageType]::Text -or
        $peerEvent.Text -notmatch '"event"\s*:\s*"peer_connected"' -or
        $peerEvent.Text -notmatch '4242424242') {
        throw "Host data channel did not receive peer_connected: $($peerEvent.Text)"
    }

    $clientFrame = [byte[]]::new(5 + 4)
    $clientFrame[0] = 2
    Write-BeInt32 $clientFrame 1 0
    $clientFrame[5] = 1
    $clientFrame[6] = 2
    $clientFrame[7] = 3
    $clientFrame[8] = 4
    $null = $clientData.SendAsync(
        [ArraySegment[byte]]::new($clientFrame),
        [Net.WebSockets.WebSocketMessageType]::Binary,
        $true,
        [Threading.CancellationToken]::None).GetAwaiter().GetResult()
    $segment = [ArraySegment[byte]]::new($buffer)
    $clientToHost = $hostData.ReceiveAsync(
        $segment,
        [Threading.CancellationToken]::None).GetAwaiter().GetResult()
    if ($clientToHost.MessageType -ne [Net.WebSockets.WebSocketMessageType]::Binary -or
        (Read-BeUInt64 $buffer 0) -ne 4242424242) {
        throw 'Client-to-host WebSocket data frame was not relayed correctly.'
    }

    $hostFrame = [byte[]]::new(13 + 3)
    Write-BeUInt64 $hostFrame 0 4242424242
    $hostFrame[8] = 2
    Write-BeInt32 $hostFrame 9 7
    $hostFrame[13] = 9
    $hostFrame[14] = 8
    $hostFrame[15] = 7
    $null = $hostData.SendAsync(
        [ArraySegment[byte]]::new($hostFrame),
        [Net.WebSockets.WebSocketMessageType]::Binary,
        $true,
        [Threading.CancellationToken]::None).GetAwaiter().GetResult()
    $hostToClient = $clientData.ReceiveAsync(
        $segment,
        [Threading.CancellationToken]::None).GetAwaiter().GetResult()
    if ($hostToClient.MessageType -ne [Net.WebSockets.WebSocketMessageType]::Binary -or
        (Read-BeUInt64 $buffer 0) -ne 1 -or
        (Read-BeInt32 $buffer 9) -ne 7) {
        throw 'Host-to-client WebSocket data frame was not relayed correctly.'
    }

    $closed = Invoke-Control @{
        action = 'close_room'
        hostToken = $created.hostToken
    }
    if (-not $closed.ok) {
        throw "Close room failed: $($closed.error)"
    }

    $empty = Invoke-Control @{
        action = 'list_rooms'
        protocol = 4
    }
    if (-not $empty.ok -or @($empty.rooms).Count -ne 0) {
        throw 'Closed room remained in the directory.'
    }

    Write-Output 'PASS: protocol-4 enforcement, HTTP control, room discovery, saved slots, private rejoin credential rotation, started-room privacy, WebSocket control, bidirectional WebSocket game data, and room close succeeded.'
} finally {
    foreach ($activeSocket in @($control, $hostData, $clientData)) {
        if (-not $activeSocket) {
            continue
        }
        try {
            if ($activeSocket.State -eq [Net.WebSockets.WebSocketState]::Open) {
                $null = $activeSocket.CloseAsync(
                    [Net.WebSockets.WebSocketCloseStatus]::NormalClosure,
                    'smoke_complete',
                    [Threading.CancellationToken]::None).GetAwaiter().GetResult()
            }
        } catch {
        }
        $activeSocket.Dispose()
    }
    if ($process -and -not $process.HasExited) {
        $process.Kill($true)
        $process.WaitForExit()
    }
}
