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
@{
    ListenPort = $Port
    BindAddress = '127.0.0.1'
    GraceSeconds = 5
    RejoinReservationSeconds = 900
    DegradedAfterMilliseconds = 1500
    MaxRooms = 32
} | ConvertTo-Json | Set-Content -LiteralPath $config -Encoding utf8
$process = $null
$control = $null
$hostData = $null
$clientData = $null
$replacementData = $null
$clientControl = $null
$expiryControl = $null
$expiryHostData = $null
$multiControl = $null
$multiHostData = $null
$multiClients = @()
$multiReplacement = $null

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
    if (Test-Path -LiteralPath $serverDll) {
        $psi.FileName = 'dotnet'
        $psi.ArgumentList.Add($serverDll)
    } else {
        $psi.FileName = $publishedServer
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
    $oversizedBody = '{"action":"ping","protocol":4,"pad":"' +
        ('x' * (1024 * 1024 + 1024)) + '"}'
    $oversizedResponse = Invoke-WebRequest `
        -Method Post `
        -Uri "http://127.0.0.1:$Port/api/control" `
        -ContentType 'application/json' `
        -Body $oversizedBody `
        -SkipHttpErrorCheck `
        -TimeoutSec 10
    if ([int]$oversizedResponse.StatusCode -ne 413) {
        throw "Oversized HTTP control body returned $($oversizedResponse.StatusCode), expected 413."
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
        reconnectEnabled = $true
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
        [string]::IsNullOrWhiteSpace($created.controlToken) -or
        -not $created.reconnectEnabled) {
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
    $hostReady = $false
    for ($i = 0; $i -lt 30; $i++) {
        $readyList = Invoke-Control @{
            action = 'list_rooms'
            protocol = 4
        }
        $readyRoom = @($readyList.rooms | Where-Object roomId -eq $created.roomId)
        if ($readyRoom.Count -eq 1 -and $readyRoom[0].joinable) {
            $hostReady = $true
            break
        }
        Start-Sleep -Milliseconds 100
    }
    if (-not $hostReady) {
        throw 'Room did not become joinable after the host data channel connected.'
    }

    $wrongModVersion = Invoke-Control @{
        action = 'join_room'
        protocol = 4
        roomId = $created.roomId
        nickname = 'Old Client'
        netId = '4242424241'
        modVersion = '1.3.0'
    }
    if ($wrongModVersion.ok -or
        $wrongModVersion.errorCode -ne 'mod_version_mismatch') {
        throw "Unexpected incompatible-mod-version response: $($wrongModVersion | ConvertTo-Json -Compress)"
    }

    $joined = Invoke-Control @{
        action = 'join_room'
        protocol = 4
        roomId = $created.roomId
        nickname = 'Smoke Client'
        netId = '4242424242'
        modVersion = '1.4.0'
        reconnectEnabled = $true
    }
    if (-not $joined.ok -or
        [string]::IsNullOrWhiteSpace($joined.clientToken) -or
        [string]::IsNullOrWhiteSpace($joined.rejoinToken) -or
        [string]::IsNullOrWhiteSpace($joined.controlToken) -or
        -not $joined.reconnectEnabled -or
        @($joined.players).Count -ne 2 -or
        @($joined.players | Where-Object name -eq 'Smoke Client').Count -ne 1) {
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
        reconnectEnabled = $true
    }
    if (-not $alreadyJoined.ok -or
        $alreadyJoined.rejoinToken -eq $joined.rejoinToken) {
        throw 'Private rejoin credential was not rotated.'
    }
    $duplicateNetId = Invoke-Control @{
        action = 'join_room'
        protocol = 4
        roomId = $created.roomId
        nickname = 'Duplicate Client'
        netId = '4242424242'
        modVersion = '1.4.0'
        reconnectEnabled = $true
    }
    if ($duplicateNetId.ok -or
        $duplicateNetId.errorCode -ne 'duplicate_net_id') {
        throw 'Server accepted a duplicate client NetId.'
    }

    $disabledJoin = Invoke-Control @{
        action = 'join_room'
        protocol = 4
        roomId = $created.roomId
        nickname = 'Reconnect Disabled'
        netId = '5555555555'
        modVersion = '1.4.0'
        reconnectEnabled = $false
    }
    if (-not $disabledJoin.ok -or $disabledJoin.reconnectEnabled) {
        throw 'A disabled player did not disable room-level reconnect.'
    }
    $mixedRoom = Invoke-Control @{
        action = 'list_rooms'
        protocol = 4
    }
    $mixed = @($mixedRoom.rooms | Where-Object roomId -eq $created.roomId)
    if ($mixed.Count -ne 1 -or $mixed[0].reconnectEnabled) {
        throw 'Mixed reconnect preferences were not exposed as disabled.'
    }
    $deniedRejoin = Invoke-Control @{
        action = 'join_room'
        protocol = 4
        roomId = $created.roomId
        nickname = 'Reconnect Disabled'
        netId = '5555555555'
        modVersion = '1.4.0'
        rejoinToken = $disabledJoin.rejoinToken
        reconnectEnabled = $false
    }
    if ($deniedRejoin.ok -or
        $deniedRejoin.errorCode -ne 'reconnect_disabled') {
        throw 'Server accepted a rejoin while room-level reconnect was disabled.'
    }
    $null = Invoke-Control @{
        action = 'leave_room'
        clientToken = $disabledJoin.clientToken
    }
    $disabledLeaveEvent = Receive-Text $hostData $buffer
    if ($disabledLeaveEvent.Text -notmatch '"event"\s*:\s*"peer_disconnected"' -or
        $disabledLeaveEvent.Text -notmatch '5555555555') {
        throw "Host did not receive disabled player leave event: $($disabledLeaveEvent.Text)"
    }
    $restoredRoom = Invoke-Control @{
        action = 'list_rooms'
        protocol = 4
    }
    $restored = @($restoredRoom.rooms | Where-Object roomId -eq $created.roomId)
    if ($restored.Count -ne 1 -or -not $restored[0].reconnectEnabled) {
        throw 'Room-level reconnect did not recover after the disabled player left.'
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

    $rejoinedAgain = Invoke-Control @{
        action = 'join_room'
        protocol = 4
        roomId = $created.roomId
        nickname = 'Smoke Client'
        netId = '4242424242'
        modVersion = '1.4.0'
        rejoinToken = $alreadyJoined.rejoinToken
        reconnectEnabled = $true
    }
    if (-not $rejoinedAgain.ok) {
        throw "Second rejoin failed: $($rejoinedAgain.error)"
    }
    $replacementData = [Net.WebSockets.ClientWebSocket]::new()
    $null = $replacementData.ConnectAsync(
        [Uri]"ws://127.0.0.1:$Port/ws/data?token=$($rejoinedAgain.controlToken)",
        [Threading.CancellationToken]::None).GetAwaiter().GetResult()
    $replacementReady = Receive-Text $replacementData $buffer
    if ($replacementReady.Text -notmatch '"event"\s*:\s*"data_ready"') {
        throw "Replacement data channel did not receive data_ready: $($replacementReady.Text)"
    }
    $replacementPeerEvent = Receive-Text $hostData $buffer
    if ($replacementPeerEvent.Text -notmatch '"event"\s*:\s*"peer_connected"' -or
        $replacementPeerEvent.Text -notmatch '4242424242') {
        throw "Host did not receive replacement peer_connected: $($replacementPeerEvent.Text)"
    }
    $clientControl = [Net.WebSockets.ClientWebSocket]::new()
    $null = $clientControl.ConnectAsync(
        [Uri]"ws://127.0.0.1:$Port/ws/control?token=$($rejoinedAgain.controlToken)",
        [Threading.CancellationToken]::None).GetAwaiter().GetResult()
    $clientControlState = Receive-Text $clientControl $buffer
    if ($clientControlState.Text -notmatch '"event"\s*:\s*"roster"') {
        throw "Client control did not receive its current state: $($clientControlState.Text)"
    }
    $clientNetworkState = Receive-Text $clientControl $buffer
    if ($clientNetworkState.Text -notmatch '"event"\s*:\s*"network_state"') {
        throw "Client control did not receive network_state: $($clientNetworkState.Text)"
    }
    $clientReconnectState = Receive-Text $clientControl $buffer
    if ($clientReconnectState.Text -notmatch '"event"\s*:\s*"reconnect_state"') {
        throw "Client control did not receive reconnect_state: $($clientReconnectState.Text)"
    }

    # The replaced socket must not report peer_disconnected for the new session.
    if ($clientData.State -eq [Net.WebSockets.WebSocketState]::Open) {
        $null = $clientData.CloseOutputAsync(
            [Net.WebSockets.WebSocketCloseStatus]::NormalClosure,
            'replaced',
            [Threading.CancellationToken]::None).GetAwaiter().GetResult()
    }
    Start-Sleep -Milliseconds 300

    $clientFrame = [byte[]]::new(5 + 4)
    $clientFrame[0] = 2
    Write-BeInt32 $clientFrame 1 0
    $clientFrame[5] = 1
    $clientFrame[6] = 2
    $clientFrame[7] = 3
    $clientFrame[8] = 4
    $null = $replacementData.SendAsync(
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
    $hostToClient = $replacementData.ReceiveAsync(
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
    $clientControlClosed = $false
    for ($i = 0; $i -lt 2 -and -not $clientControlClosed; $i++) {
        try {
            $clientControlClose = Receive-Text $clientControl $buffer
            $clientControlClosed =
                $clientControlClose.Result.MessageType -eq
                [Net.WebSockets.WebSocketMessageType]::Close
        }
        catch {
            $clientControlClosed = $true
        }
    }
    if (-not $clientControlClosed) {
        throw 'Client control WebSocket was not closed after room close.'
    }

    $empty = Invoke-Control @{
        action = 'list_rooms'
        protocol = 4
    }
    if (-not $empty.ok -or @($empty.rooms).Count -ne 0) {
        throw 'Closed room remained in the directory.'
    }

    $expiryRoom = Invoke-Control @{
        action = 'create_room'
        protocol = 4
        roomName = 'Host Expiry'
        nickname = 'Expiry Host'
        netId = '1'
        maxPlayers = 4
        modVersion = '1.4.0'
    }
    $expiryControl = [Net.WebSockets.ClientWebSocket]::new()
    $null = $expiryControl.ConnectAsync(
        [Uri]"ws://127.0.0.1:$Port/ws/control?token=$($expiryRoom.controlToken)",
        [Threading.CancellationToken]::None).GetAwaiter().GetResult()
    $null = Receive-Text $expiryControl $buffer
    $expiryHostData = [Net.WebSockets.ClientWebSocket]::new()
    $null = $expiryHostData.ConnectAsync(
        [Uri]"ws://127.0.0.1:$Port/ws/data?token=$($expiryRoom.controlToken)",
        [Threading.CancellationToken]::None).GetAwaiter().GetResult()
    $null = $expiryHostData.CloseOutputAsync(
        [Net.WebSockets.WebSocketCloseStatus]::NormalClosure,
        'host_expiry_test',
        [Threading.CancellationToken]::None).GetAwaiter().GetResult()
    Start-Sleep -Milliseconds 300
    $offlineJoin = Invoke-Control @{
        action = 'join_room'
        protocol = 4
        roomId = $expiryRoom.roomId
        nickname = 'Offline Join'
        netId = '99887766'
        modVersion = '1.4.0'
    }
    if ($offlineJoin.ok -or $offlineJoin.errorCode -ne 'host_offline') {
        throw 'Room accepted a player while its host data channel was offline.'
    }
    Start-Sleep -Seconds 7
    $afterHostExpiry = Invoke-Control @{
        action = 'list_rooms'
        protocol = 4
    }
    if (-not $afterHostExpiry.ok -or
        @($afterHostExpiry.rooms | Where-Object roomId -eq $expiryRoom.roomId).Count -ne 0) {
        throw 'Room remained listed after the host disconnect grace period.'
    }

    $multiRoom = Invoke-Control @{
        action = 'create_room'
        protocol = 4
        roomName = 'Four Player Stress'
        nickname = 'Stress Host'
        netId = '1'
        maxPlayers = 4
        modVersion = '1.4.0'
        reconnectEnabled = $true
    }
    $multiControl = [Net.WebSockets.ClientWebSocket]::new()
    $null = $multiControl.ConnectAsync(
        [Uri]"ws://127.0.0.1:$Port/ws/control?token=$($multiRoom.controlToken)",
        [Threading.CancellationToken]::None).GetAwaiter().GetResult()
    $null = Receive-Text $multiControl $buffer
    $multiHostData = [Net.WebSockets.ClientWebSocket]::new()
    $null = $multiHostData.ConnectAsync(
        [Uri]"ws://127.0.0.1:$Port/ws/data?token=$($multiRoom.controlToken)",
        [Threading.CancellationToken]::None).GetAwaiter().GetResult()
    for ($i = 0; $i -lt 30; $i++) {
        $multiList = Invoke-Control @{ action = 'list_rooms'; protocol = 4 }
        $multiEntry = @($multiList.rooms | Where-Object roomId -eq $multiRoom.roomId)
        if ($multiEntry.Count -eq 1 -and $multiEntry[0].joinable) {
            break
        }
        Start-Sleep -Milliseconds 100
    }

    $multiJoins = @()
    for ($i = 1; $i -le 3; $i++) {
        $join = Invoke-Control @{
            action = 'join_room'
            protocol = 4
            roomId = $multiRoom.roomId
            nickname = "Stress Client $i"
            netId = (760000000000000000 + $i).ToString()
            modVersion = '1.4.0'
            reconnectEnabled = $true
        }
        if (-not $join.ok) {
            throw "Four-player join $i failed: $($join.error)"
        }
        $multiJoins += $join
        $socket = [Net.WebSockets.ClientWebSocket]::new()
        $null = $socket.ConnectAsync(
            [Uri]"ws://127.0.0.1:$Port/ws/data?token=$($join.controlToken)",
            [Threading.CancellationToken]::None).GetAwaiter().GetResult()
        $multiClients += $socket
        $ready = Receive-Text $socket $buffer
        if ($ready.Text -notmatch '"event"\s*:\s*"data_ready"') {
            throw "Four-player client $i did not receive data_ready: $($ready.Text)"
        }
        $peer = Receive-Text $multiHostData $buffer
        if ($peer.Text -notmatch '"event"\s*:\s*"peer_connected"') {
            throw "Four-player host missed peer_connected for client ${i}: $($peer.Text)"
        }
    }

    $segment = [ArraySegment[byte]]::new($buffer)
    for ($i = 0; $i -lt 3; $i++) {
        $targetId = [uint64](760000000000000000 + $i + 1)
        $frame = [byte[]]::new(13 + 1)
        Write-BeUInt64 $frame 0 $targetId
        $frame[8] = 2
        Write-BeInt32 $frame 9 0
        $frame[13] = [byte]($i + 1)
        $null = $multiHostData.SendAsync(
            [ArraySegment[byte]]::new($frame),
            [Net.WebSockets.WebSocketMessageType]::Binary,
            $true,
            [Threading.CancellationToken]::None).GetAwaiter().GetResult()
        $result = $multiClients[$i].ReceiveAsync(
            $segment,
            [Threading.CancellationToken]::None).GetAwaiter().GetResult()
        if ($result.MessageType -ne [Net.WebSockets.WebSocketMessageType]::Binary -or
            (Read-BeUInt64 $buffer 0) -ne 1 -or
            $buffer[13] -ne ($i + 1)) {
            throw "Four-player host-to-client frame $i was not relayed correctly."
        }
    }

    $sendTasks = @()
    for ($i = 0; $i -lt 3; $i++) {
        $frame = [byte[]]::new(5 + 1)
        $frame[0] = 2
        Write-BeInt32 $frame 1 0
        $frame[5] = [byte]($i + 1)
        $sendTasks += $multiClients[$i].SendAsync(
            [ArraySegment[byte]]::new($frame),
            [Net.WebSockets.WebSocketMessageType]::Binary,
            $true,
            [Threading.CancellationToken]::None)
    }
    [Threading.Tasks.Task]::WaitAll([Threading.Tasks.Task[]]$sendTasks)
    $seenSenders = @{}
    for ($i = 0; $i -lt 3; $i++) {
        $result = $multiHostData.ReceiveAsync(
            $segment,
            [Threading.CancellationToken]::None).GetAwaiter().GetResult()
        if ($result.MessageType -ne [Net.WebSockets.WebSocketMessageType]::Binary) {
            throw 'Four-player client-to-host burst contained a non-binary frame.'
        }
        $sender = Read-BeUInt64 $buffer 0
        $seenSenders[$sender] = $true
    }
    for ($i = 1; $i -le 3; $i++) {
        $sender = [uint64](760000000000000000 + $i)
        if (-not $seenSenders.ContainsKey($sender)) {
            throw "Four-player host did not receive the frame from client $i."
        }
    }

    $rejoinJoin = Invoke-Control @{
        action = 'join_room'
        protocol = 4
        roomId = $multiRoom.roomId
        nickname = 'Stress Client 2'
        netId = '760000000000000002'
        modVersion = '1.4.0'
        rejoinToken = $multiJoins[1].rejoinToken
        reconnectEnabled = $true
    }
    if (-not $rejoinJoin.ok) {
        throw "Four-player replacement rejoin failed: $($rejoinJoin.error)"
    }
    $multiReplacement = [Net.WebSockets.ClientWebSocket]::new()
    $null = $multiReplacement.ConnectAsync(
        [Uri]"ws://127.0.0.1:$Port/ws/data?token=$($rejoinJoin.controlToken)",
        [Threading.CancellationToken]::None).GetAwaiter().GetResult()
    $null = Receive-Text $multiReplacement $buffer
    $null = Receive-Text $multiHostData $buffer
    if ($multiClients[1].State -eq [Net.WebSockets.WebSocketState]::Open) {
        $null = $multiClients[1].CloseOutputAsync(
            [Net.WebSockets.WebSocketCloseStatus]::NormalClosure,
            'replaced',
            [Threading.CancellationToken]::None).GetAwaiter().GetResult()
    }
    $frame = [byte[]]::new(5 + 1)
    $frame[0] = 2
    Write-BeInt32 $frame 1 0
    $frame[5] = 99
    $null = $multiReplacement.SendAsync(
        [ArraySegment[byte]]::new($frame),
        [Net.WebSockets.WebSocketMessageType]::Binary,
        $true,
        [Threading.CancellationToken]::None).GetAwaiter().GetResult()
    $result = $multiHostData.ReceiveAsync(
        $segment,
        [Threading.CancellationToken]::None).GetAwaiter().GetResult()
    if ($result.MessageType -ne [Net.WebSockets.WebSocketMessageType]::Binary -or
        $buffer[$result.Count - 1] -ne 99) {
        throw 'Replacement four-player session was lost or reordered after restoring.'
    }

    $multiClosed = Invoke-Control @{
        action = 'close_room'
        hostToken = $multiRoom.hostToken
    }
    if (-not $multiClosed.ok) {
        throw "Four-player room close failed: $($multiClosed.error)"
    }

    Write-Output 'PASS: protocol-4 enforcement, request-size limits, HTTP control, duplicate NetId rejection, room-level reconnect negotiation, room discovery, saved slots, private rejoin credential rotation, four-player concurrent relay, stale-session isolation, host-expiry cleanup, started-room privacy, WebSocket control, control cleanup, and room close succeeded.'
} finally {
    foreach ($activeSocket in @($control, $hostData, $clientData, $replacementData, $clientControl, $expiryControl, $expiryHostData)) {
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
    foreach ($activeSocket in $multiClients) {
        if (-not $activeSocket) {
            continue
        }
        try {
            $activeSocket.Dispose()
        }
        catch {
        }
    }
    foreach ($activeSocket in @($multiControl, $multiHostData, $multiReplacement)) {
        if (-not $activeSocket) {
            continue
        }
        try {
            $activeSocket.Dispose()
        }
        catch {
        }
    }
