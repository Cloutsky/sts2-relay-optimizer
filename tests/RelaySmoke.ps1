[CmdletBinding()]
param(
    [ValidateRange(1, 65535)]
    [int]$Port = 39231,
    [string]$ServerExecutable = '',
    [ValidateSet(4, 16)][int]$StressPlayers = 4,
    [switch]$SkipIdleRetentionTest,
    [switch]$SkipSlowPeerIsolationTest,
    [switch]$CheckDataSessionCleanup,
    [string]$LogDirectory,
    [ValidateRange(1, 3600)]
    [int]$WebSocketTimeoutSeconds = 180
)

$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $PSScriptRoot
$publishedServer = Join-Path $root 'dist\relay-server\windows-x64\Sts2RelayServer.exe'
$serverDll = Join-Path $root 'server\bin\Release\net9.0\Sts2RelayServer.dll'
$useSpecifiedServer = -not [string]::IsNullOrWhiteSpace($ServerExecutable)
if ($useSpecifiedServer) {
    $publishedServer = [IO.Path]::GetFullPath($ServerExecutable)
}
if (-not (Test-Path -LiteralPath $publishedServer) -and
    (-not (Test-Path -LiteralPath $serverDll) -or $useSpecifiedServer)) {
    throw 'Server build not found.'
}

if ($LogDirectory) {
    $LogDirectory = $ExecutionContext.SessionState.Path.GetUnresolvedProviderPathFromPSPath($LogDirectory)
    $null = New-Item -ItemType Directory -Path $LogDirectory -Force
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
$runTimeout = [Threading.CancellationTokenSource]::new([TimeSpan]::FromSeconds($WebSocketTimeoutSeconds))
$socketToken = $runTimeout.Token
$process = $null
$serverOutput = $null
$serverError = $null
$passMessage = $null
$control = $null
$hostData = $null
$clientData = $null
$replacementData = $null
$clientControl = $null
$expiryControl = $null
$expiryHostData = $null
$idleControl = $null
$idleHostData = $null
$idleClientData = $null
$isolationControl = $null
$isolationHostData = $null
$stalledTcp = $null
$stalledStream = $null
$healthyClientData = $null
$staleControl = $null
$staleHostData = $null
$staleClientData = $null
$expiredControl = $null
$expiredHostData = $null
$expiredClientData = $null
$multiControl = $null
$multiHostData = $null
$multiClients = @()
$multiReplacement = $null
$reminderHostControl = $null
$reminderClientControl = $null
$reminderHostData = $null
$reminderClientData = $null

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
        $socketToken).GetAwaiter().GetResult()
    return [pscustomobject]@{
        Result = $result
        Text = [Text.Encoding]::UTF8.GetString($Buffer, 0, $result.Count)
    }
}

function Receive-WithTimeout($Socket, [byte[]]$Buffer, [int]$Milliseconds) {
    $timeout = [Threading.CancellationTokenSource]::new($Milliseconds)
    try {
        $segment = [ArraySegment[byte]]::new($Buffer)
        $result = $Socket.ReceiveAsync(
            $segment,
            $timeout.Token).GetAwaiter().GetResult()
        return [pscustomobject]@{
            Result = $result
            Text = [Text.Encoding]::UTF8.GetString($Buffer, 0, $result.Count)
        }
    }
    finally {
        $timeout.Dispose()
    }
}

function Receive-UntilEvent($Socket, [byte[]]$Buffer, [string]$EventName, [int]$Milliseconds) {
    $deadline = [DateTime]::UtcNow.AddMilliseconds($Milliseconds)
    while ([DateTime]::UtcNow -lt $deadline) {
        $remaining = [Math]::Max(1, [int]($deadline - [DateTime]::UtcNow).TotalMilliseconds)
        $message = Receive-WithTimeout $Socket $Buffer $remaining
        if ($message.Result.MessageType -eq [Net.WebSockets.WebSocketMessageType]::Close) {
            throw "WebSocket closed while waiting for event $EventName."
        }
        if ($message.Result.MessageType -ne [Net.WebSockets.WebSocketMessageType]::Text) {
            continue
        }
        $parsedEvent = $message.Text | ConvertFrom-Json
        if ($parsedEvent.event -eq $EventName) {
            return $message
        }
    }
    throw "Timed out waiting for WebSocket event $EventName."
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

function Connect-StalledWebSocket([Uri]$Uri) {
    $client = [Net.Sockets.TcpClient]::new()
    try {
        # Keep the advertised receive window tiny and never read WebSocket
        # frames after the upgrade response. Server writes must hit backpressure.
        $client.ReceiveBufferSize = 1024
        $client.NoDelay = $true
        $client.Connect($Uri.Host, $Uri.Port)
        $stream = $client.GetStream()
        $keyBytes = [Security.Cryptography.RandomNumberGenerator]::GetBytes(16)
        $key = [Convert]::ToBase64String($keyBytes)
        $request = @(
            "GET $($Uri.PathAndQuery) HTTP/1.1"
            "Host: $($Uri.Authority)"
            'Upgrade: websocket'
            'Connection: Upgrade'
            "Sec-WebSocket-Key: $key"
            'Sec-WebSocket-Version: 13'
            ''
            ''
        ) -join "`r`n"
        $requestBytes = [Text.Encoding]::ASCII.GetBytes($request)
        $stream.Write($requestBytes, 0, $requestBytes.Length)
        $stream.Flush()
        $header = [Text.StringBuilder]::new()
        while (-not $header.ToString().EndsWith("`r`n`r`n")) {
            $value = $stream.ReadByte()
            if ($value -lt 0) {
                throw 'Raw WebSocket connection closed during upgrade.'
            }
            $null = $header.Append([char]$value)
            if ($header.Length -gt 8192) {
                throw 'Raw WebSocket upgrade response header was too large.'
            }
        }
        if (-not $header.ToString().StartsWith('HTTP/1.1 101')) {
            throw "Raw WebSocket upgrade failed: $($header.ToString().Split("`r`n")[0])"
        }
        return [pscustomobject]@{
            Client = $client
            Stream = $stream
        }
    }
    catch {
        $client.Dispose()
        throw
    }
}

try {
    $psi = [Diagnostics.ProcessStartInfo]::new()
    if (-not $useSpecifiedServer -and (Test-Path -LiteralPath $serverDll)) {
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
    $psi.StandardOutputEncoding = [Text.Encoding]::UTF8
    $psi.StandardErrorEncoding = [Text.Encoding]::UTF8
    $process = [Diagnostics.Process]::Start($psi)
    $serverOutput = $process.StandardOutput.ReadToEndAsync()
    $serverError = $process.StandardError.ReadToEndAsync()

    $health = $null
    for ($i = 0; $i -lt 60; $i++) {
        if ($process.HasExited) {
            throw "Smoke server exited with code $($process.ExitCode). Check port $Port and the server logs."
        }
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
        $socketToken).GetAwaiter().GetResult()
    $initial = Receive-Text $control $buffer
    if ($initial.Text -notmatch '"event"\s*:\s*"roster"') {
        throw "WebSocket control did not send an initial roster: $($initial.Text)"
    }
    $hostData = [Net.WebSockets.ClientWebSocket]::new()
    $null = $hostData.ConnectAsync(
        [Uri]"ws://127.0.0.1:$Port/ws/data?token=$($created.controlToken)",
        $socketToken).GetAwaiter().GetResult()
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

    $joinRequest = @{
        action = 'join_room'
        protocol = 4
        roomId = $created.roomId
        nickname = 'Smoke Client'
        netId = '4242424242'
        modVersion = '1.4.0'
        reconnectEnabled = $true
        joinRequestId = [guid]::NewGuid().ToString('N')
    }
    $joined = Invoke-Control $joinRequest
    if (-not $joined.ok -or
        [string]::IsNullOrWhiteSpace($joined.clientToken) -or
        [string]::IsNullOrWhiteSpace($joined.rejoinToken) -or
        [string]::IsNullOrWhiteSpace($joined.controlToken) -or
        -not $joined.reconnectEnabled -or
        @($joined.players).Count -ne 2 -or
        @($joined.players | Where-Object name -eq 'Smoke Client').Count -ne 1) {
        throw "Join room failed: $($joined.error)"
    }
    $joinRetry = Invoke-Control $joinRequest
    if (-not $joinRetry.ok -or $joinRetry.clientToken -ne $joined.clientToken -or
        $joinRetry.rejoinToken -ne $joined.rejoinToken -or
        $joinRetry.controlToken -ne $joined.controlToken -or @($joinRetry.players).Count -ne 2) {
        throw 'Joining again with the same request ID changed the seat or its credentials.'
    }

    $rejoinRequest = @{
        action = 'join_room'
        protocol = 4
        roomId = $created.roomId
        nickname = 'Smoke Client'
        netId = '4242424242'
        modVersion = '1.4.0'
        rejoinToken = $joined.rejoinToken
        reconnectEnabled = $true
        joinRequestId = [guid]::NewGuid().ToString('N')
    }
    $alreadyJoined = Invoke-Control $rejoinRequest
    if (-not $alreadyJoined.ok -or
        $alreadyJoined.rejoinToken -eq $joined.rejoinToken) {
        throw 'Private rejoin credential was not rotated.'
    }
    $rejoinRetry = Invoke-Control $rejoinRequest
    if (-not $rejoinRetry.ok -or $rejoinRetry.clientToken -ne $alreadyJoined.clientToken -or
        $rejoinRetry.rejoinToken -ne $alreadyJoined.rejoinToken -or
        $rejoinRetry.controlToken -ne $alreadyJoined.controlToken) {
        throw 'Retrying a rejoin with the original request did not return the rotated credentials.'
    }
    $unrelatedRetry = $rejoinRequest.Clone()
    $unrelatedRetry.joinRequestId = [guid]::NewGuid().ToString('N')
    $deniedRetry = Invoke-Control $unrelatedRetry
    if ($deniedRetry.ok -or $deniedRetry.errorCode -ne 'rejoin_denied') {
        throw 'A different request ID reused a rotated credential.'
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
    if ($unclaimed.Count -ne 0) {
        throw 'Started room was disclosed without a rejoin credential.'
    }
    $rejoinDirectoryQuery = @{
        action = 'list_rooms'
        protocol = 4
        rejoinClaims = @(
            @{
                roomId = $created.roomId
                netId = '4242424242'
                rejoinToken = $alreadyJoined.rejoinToken
            }
        )
    }
    $authorizedPrivateRoom = Invoke-Control $rejoinDirectoryQuery
    $authorizedRejoin = @(
        $authorizedPrivateRoom.rooms |
            Where-Object roomId -eq $created.roomId)
    if ($authorizedRejoin.Count -ne 1 -or
        -not $authorizedRejoin[0].started -or
        $authorizedRejoin[0].joinable -or
        -not $authorizedRejoin[0].rejoinable) {
        throw 'Authorized rejoin claim did not expose the private room.'
    }

    $closeTimeout = [Threading.CancellationTokenSource]::new(
        [TimeSpan]::FromSeconds(3))
    try {
        $null = $hostData.CloseAsync(
            [Net.WebSockets.WebSocketCloseStatus]::NormalClosure,
            'temporary_host_disconnect',
            $closeTimeout.Token).GetAwaiter().GetResult()
    } finally {
        $closeTimeout.Dispose()
        $hostData.Dispose()
    }
    $hostHidden = $false
    for ($i = 0; $i -lt 20; $i++) {
        $listed = Invoke-Control $rejoinDirectoryQuery
        if (@($listed.rooms | Where-Object roomId -eq $created.roomId).Count -eq 0) {
            $hostHidden = $true
            break
        }
        Start-Sleep -Milliseconds 50
    }
    if (-not $hostHidden) {
        throw 'Private room stayed visible while host data was offline.'
    }
    $offlineClientData = [Net.WebSockets.ClientWebSocket]::new()
    try {
        $null = $offlineClientData.ConnectAsync(
            [Uri]"ws://127.0.0.1:$Port/ws/data?token=$($alreadyJoined.controlToken)",
            $socketToken).GetAwaiter().GetResult()
        $offlineDataResult = Receive-WithTimeout $offlineClientData $buffer 2000
        if ($offlineDataResult.Result.MessageType -ne [Net.WebSockets.WebSocketMessageType]::Close) {
            throw 'The relay reported client data ready with no host data channel.'
        }
    } finally {
        $offlineClientData.Dispose()
    }
    $hostData = [Net.WebSockets.ClientWebSocket]::new()
    $null = $hostData.ConnectAsync(
        [Uri]"ws://127.0.0.1:$Port/ws/data?token=$($created.controlToken)",
        $socketToken).GetAwaiter().GetResult()
    $hostVisible = $false
    for ($i = 0; $i -lt 20; $i++) {
        $listed = Invoke-Control $rejoinDirectoryQuery
        if (@($listed.rooms | Where-Object {
                $_.roomId -eq $created.roomId -and $_.rejoinable
            }).Count -eq 1) {
            $hostVisible = $true
            break
        }
        Start-Sleep -Milliseconds 50
    }
    if (-not $hostVisible) {
        throw 'The same claim did not rediscover the private room after host data recovered.'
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
        $socketToken).GetAwaiter().GetResult()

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
    $originalConnectionId = ($peerEvent.Text | ConvertFrom-Json).connectionId

    $completedRetry = Invoke-Control $rejoinRequest
    if ($completedRetry.ok -or $completedRetry.errorCode -ne 'rejoin_denied') {
        throw 'A completed join still exposed its retry credentials.'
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
        $socketToken).GetAwaiter().GetResult()
    $replacementReady = Receive-Text $replacementData $buffer
    if ($replacementReady.Text -notmatch '"event"\s*:\s*"data_ready"') {
        throw "Replacement data channel did not receive data_ready: $($replacementReady.Text)"
    }
    # The server has attached the replacement. The host still has the old
    # connection ID because it has not consumed the new peer event yet.
    if ([string]::IsNullOrWhiteSpace($originalConnectionId)) {
        throw 'The first peer event did not identify the data connection.'
    }
    $staleDisconnect = [Text.Encoding]::UTF8.GetBytes((@{
        event = 'disconnect_peer'
        netId = '4242424242'
        connectionId = $originalConnectionId
    } | ConvertTo-Json -Compress))
    $null = $hostData.SendAsync(
        [ArraySegment[byte]]::new($staleDisconnect),
        [Net.WebSockets.WebSocketMessageType]::Text,
        $true,
        $socketToken).GetAwaiter().GetResult()
    $replacementPeerEvent = Receive-Text $hostData $buffer
    if ($replacementPeerEvent.Text -notmatch '"event"\s*:\s*"peer_connected"' -or
        $replacementPeerEvent.Text -notmatch '4242424242') {
        throw "Host did not receive replacement peer_connected: $($replacementPeerEvent.Text)"
    }
    $replacementConnectionId = ($replacementPeerEvent.Text | ConvertFrom-Json).connectionId
    if ([string]::IsNullOrWhiteSpace($replacementConnectionId) -or
        $replacementConnectionId -eq $originalConnectionId) {
        throw 'The replacement data connection reused the first connection ID.'
    }
    $clientControl = [Net.WebSockets.ClientWebSocket]::new()
    $null = $clientControl.ConnectAsync(
        [Uri]"ws://127.0.0.1:$Port/ws/control?token=$($rejoinedAgain.controlToken)",
        $socketToken).GetAwaiter().GetResult()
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

    $currentControlToken = $rejoinedAgain.controlToken
    foreach ($attempt in 1..2) {
        $resumedControl = Invoke-Control @{
            action = 'resume_client'
            protocol = 4
            clientToken = $rejoinedAgain.clientToken
        }
        if (-not $resumedControl.ok -or
            $resumedControl.controlToken -eq $currentControlToken) {
            throw "Control resume $attempt did not replace the token."
        }
        $oldControlClose = Receive-Text $clientControl $buffer
        if ($oldControlClose.Result.MessageType -ne [Net.WebSockets.WebSocketMessageType]::Close) {
            throw "Control resume $attempt left the old socket open."
        }
        $clientControl.Dispose()
        foreach ($channel in 'control', 'data') {
            $staleSocket = [Net.WebSockets.ClientWebSocket]::new()
            $upgradeTimeout = [Threading.CancellationTokenSource]::new(3000)
            try {
                $null = $staleSocket.ConnectAsync(
                    [Uri]"ws://127.0.0.1:$Port/ws/${channel}?token=$currentControlToken",
                    $upgradeTimeout.Token).GetAwaiter().GetResult()
                throw "The retired token still accepts $channel upgrades."
            } catch [Net.WebSockets.WebSocketException] {
                if ($_.Exception.Message -notmatch '401') { throw }
            } finally {
                $staleSocket.Dispose()
                $upgradeTimeout.Dispose()
            }
        }
        $currentControlToken = $resumedControl.controlToken
        $clientControl = [Net.WebSockets.ClientWebSocket]::new()
        $null = $clientControl.ConnectAsync(
            [Uri]"ws://127.0.0.1:$Port/ws/control?token=$currentControlToken",
            $socketToken).GetAwaiter().GetResult()
        foreach ($expectedEvent in 'roster', 'network_state', 'reconnect_state') {
            $stateEvent = Receive-Text $clientControl $buffer
            if (($stateEvent.Text | ConvertFrom-Json).event -ne $expectedEvent) {
                throw "Resumed control did not receive $expectedEvent."
            }
        }
    }

    # The replaced socket must not report peer_disconnected for the new session.
    if ($clientData.State -eq [Net.WebSockets.WebSocketState]::Open) {
        $null = $clientData.CloseOutputAsync(
            [Net.WebSockets.WebSocketCloseStatus]::NormalClosure,
            'replaced',
            $socketToken).GetAwaiter().GetResult()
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
        [ArraySegment[byte]]::new($clientFrame, 0, 4),
        [Net.WebSockets.WebSocketMessageType]::Binary,
        $true,
        $socketToken).GetAwaiter().GetResult()
    $null = $replacementData.SendAsync(
        [ArraySegment[byte]]::new($clientFrame),
        [Net.WebSockets.WebSocketMessageType]::Binary,
        $true,
        $socketToken).GetAwaiter().GetResult()
    $segment = [ArraySegment[byte]]::new($buffer)
    $clientToHost = $hostData.ReceiveAsync(
        $segment,
        $socketToken).GetAwaiter().GetResult()
    if ($clientToHost.MessageType -ne [Net.WebSockets.WebSocketMessageType]::Binary -or
        $clientToHost.Count -ne 8 + $clientFrame.Length -or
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
        [ArraySegment[byte]]::new($hostFrame, 0, 12),
        [Net.WebSockets.WebSocketMessageType]::Binary,
        $true,
        $socketToken).GetAwaiter().GetResult()
    $null = $hostData.SendAsync(
        [ArraySegment[byte]]::new($hostFrame),
        [Net.WebSockets.WebSocketMessageType]::Binary,
        $true,
        $socketToken).GetAwaiter().GetResult()
    $hostToClient = $replacementData.ReceiveAsync(
        $segment,
        $socketToken).GetAwaiter().GetResult()
    if ($hostToClient.MessageType -ne [Net.WebSockets.WebSocketMessageType]::Binary -or
        $hostToClient.Count -ne $hostFrame.Length -or
        (Read-BeUInt64 $buffer 0) -ne 1 -or
        (Read-BeInt32 $buffer 9) -ne 7) {
        throw 'Host-to-client WebSocket data frame was not relayed correctly.'
    }
    $currentDisconnect = [Text.Encoding]::UTF8.GetBytes((@{
        event = 'disconnect_peer'
        netId = '4242424242'
        connectionId = $replacementConnectionId
    } | ConvertTo-Json -Compress))
    $null = $hostData.SendAsync(
        [ArraySegment[byte]]::new($currentDisconnect),
        [Net.WebSockets.WebSocketMessageType]::Text,
        $true,
        $socketToken).GetAwaiter().GetResult()
    $kicked = Receive-Text $replacementData $buffer
    if ($kicked.Result.MessageType -ne [Net.WebSockets.WebSocketMessageType]::Close) {
        throw 'A disconnect addressed to the active connection did not close it.'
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
    $closedStarted = Invoke-Control @{
        action = 'set_started'
        hostToken = $created.hostToken
        started = $true
    }
    if ($closedStarted.ok -or $closedStarted.errorCode -ne 'room_closed') {
        throw 'The closed room acknowledged a start state it could not commit.'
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
        $socketToken).GetAwaiter().GetResult()
    $null = Receive-Text $expiryControl $buffer
    $expiryHostData = [Net.WebSockets.ClientWebSocket]::new()
    $null = $expiryHostData.ConnectAsync(
        [Uri]"ws://127.0.0.1:$Port/ws/data?token=$($expiryRoom.controlToken)",
        $socketToken).GetAwaiter().GetResult()
    # Let the connected host be silent for longer than its offline grace period.
    Start-Sleep -Seconds 6
    $null = $expiryHostData.CloseOutputAsync(
        [Net.WebSockets.WebSocketCloseStatus]::NormalClosure,
        'host_expiry_test',
        $socketToken).GetAwaiter().GetResult()
    Start-Sleep -Milliseconds 1500
    $offlineJoin = Invoke-Control @{
        action = 'join_room'
        protocol = 4
        roomId = $expiryRoom.roomId
        nickname = 'Offline Join'
        netId = '99887766'
        modVersion = '1.4.0'
    }
    if ($offlineJoin.ok -or $offlineJoin.errorCode -ne 'host_offline') {
        throw 'A silent host did not get a fresh grace period on data disconnect.'
    }
    Start-Sleep -Seconds 5
    $afterHostExpiry = Invoke-Control @{
        action = 'list_rooms'
        protocol = 4
    }
    if (-not $afterHostExpiry.ok -or
        @($afterHostExpiry.rooms | Where-Object roomId -eq $expiryRoom.roomId).Count -ne 0) {
        throw 'Room remained listed after the host disconnect grace period.'
    }
    $hostExpiryNotice = $null
    for ($i = 0; $i -lt 6; $i++) {
        $hostExpiryNotice = Receive-Text $expiryControl $buffer
        if ($hostExpiryNotice.Text -match '"event"\s*:\s*"room_closed"') {
            break
        }
    }
    if ($hostExpiryNotice.Text -notmatch '"event"\s*:\s*"room_closed"' -or
        (Receive-Text $expiryControl $buffer).Result.MessageType -ne [Net.WebSockets.WebSocketMessageType]::Close) {
        throw 'Expired room did not notify and close the host control channel.'
    }

    if (-not $SkipIdleRetentionTest) {
    $idleRoom = Invoke-Control @{
        action = 'create_room'
        protocol = 4
        roomName = 'Idle Client'
        nickname = 'Idle Host'
        netId = '1'
        maxPlayers = 2
        modVersion = '1.4.0'
        reconnectEnabled = $false
    }
    $idleControl = [Net.WebSockets.ClientWebSocket]::new()
    $null = $idleControl.ConnectAsync(
        [Uri]"ws://127.0.0.1:$Port/ws/control?token=$($idleRoom.controlToken)",
        $socketToken).GetAwaiter().GetResult()
    $null = Receive-Text $idleControl $buffer
    $idleHostData = [Net.WebSockets.ClientWebSocket]::new()
    $null = $idleHostData.ConnectAsync(
        [Uri]"ws://127.0.0.1:$Port/ws/data?token=$($idleRoom.controlToken)",
        $socketToken).GetAwaiter().GetResult()
    $idleClientId = [uint64]760000000000000099
    $idleJoin = Invoke-Control @{
        action = 'join_room'
        protocol = 4
        roomId = $idleRoom.roomId
        nickname = 'Idle Client'
        netId = $idleClientId.ToString()
        modVersion = '1.4.0'
        reconnectEnabled = $false
    }
    if (-not $idleJoin.ok) {
        throw "Idle client join failed: $($idleJoin.error)"
    }
    $idleClientData = [Net.WebSockets.ClientWebSocket]::new()
    $null = $idleClientData.ConnectAsync(
        [Uri]"ws://127.0.0.1:$Port/ws/data?token=$($idleJoin.controlToken)",
        $socketToken).GetAwaiter().GetResult()
    $null = Receive-Text $idleClientData $buffer
    $null = Receive-Text $idleHostData $buffer

    # A connected data socket may legitimately carry no application payload
    # while the game is loading. It must outlive GraceSeconds and keep relaying.
    Start-Sleep -Seconds 7
    $idleList = Invoke-Control @{
        action = 'list_rooms'
        protocol = 4
    }
    $idleEntry = @($idleList.rooms | Where-Object roomId -eq $idleRoom.roomId)
    if ($idleEntry.Count -ne 1 -or
        @($idleEntry[0].players | Where-Object name -eq 'Idle Client').Count -ne 1) {
        throw 'Server expired a connected client that was temporarily silent.'
    }
    $idleFrame = [byte[]]::new(13 + 1)
    Write-BeUInt64 $idleFrame 0 $idleClientId
    $idleFrame[8] = 2
    Write-BeInt32 $idleFrame 9 0
    $idleFrame[13] = 77
    $null = $idleHostData.SendAsync(
        [ArraySegment[byte]]::new($idleFrame),
        [Net.WebSockets.WebSocketMessageType]::Binary,
        $true,
        $socketToken).GetAwaiter().GetResult()
    $idleReceiveToken = [Threading.CancellationTokenSource]::new(3000)
    $idleResult = $idleClientData.ReceiveAsync(
        [ArraySegment[byte]]::new($buffer),
        $idleReceiveToken.Token).GetAwaiter().GetResult()
    $idleReceiveToken.Dispose()
    if ($idleResult.MessageType -ne [Net.WebSockets.WebSocketMessageType]::Binary -or
        $buffer[13] -ne 77) {
        throw 'Connected idle client stopped receiving relayed data.'
    }
    $idleClosed = Invoke-Control @{
        action = 'close_room'
        hostToken = $idleRoom.hostToken
    }
    if (-not $idleClosed.ok) {
        throw "Idle room close failed: $($idleClosed.error)"
    }
    }

    if (-not $SkipSlowPeerIsolationTest) {
    $isolationRoom = Invoke-Control @{
        action = 'create_room'
        protocol = 4
        roomName = 'Slow Peer Isolation'
        nickname = 'Isolation Host'
        netId = '1'
        maxPlayers = 3
        modVersion = '1.4.0'
        reconnectEnabled = $true
    }
    $isolationControl = [Net.WebSockets.ClientWebSocket]::new()
    $null = $isolationControl.ConnectAsync(
        [Uri]"ws://127.0.0.1:$Port/ws/control?token=$($isolationRoom.controlToken)",
        $socketToken).GetAwaiter().GetResult()
    $null = Receive-Text $isolationControl $buffer
    $isolationHostData = [Net.WebSockets.ClientWebSocket]::new()
    $null = $isolationHostData.ConnectAsync(
        [Uri]"ws://127.0.0.1:$Port/ws/data?token=$($isolationRoom.controlToken)",
        $socketToken).GetAwaiter().GetResult()
    $stalledClientId = [uint64]760000000000000101
    $healthyClientId = [uint64]760000000000000102
    $stalledJoin = Invoke-Control @{
        action = 'join_room'
        protocol = 4
        roomId = $isolationRoom.roomId
        nickname = 'Stalled Client'
        netId = $stalledClientId.ToString()
        modVersion = '1.4.0'
        reconnectEnabled = $true
    }
    $healthyJoin = Invoke-Control @{
        action = 'join_room'
        protocol = 4
        roomId = $isolationRoom.roomId
        nickname = 'Healthy Client'
        netId = $healthyClientId.ToString()
        modVersion = '1.4.0'
        reconnectEnabled = $true
    }
    if (-not $stalledJoin.ok -or -not $healthyJoin.ok) {
        throw 'Slow-peer isolation clients could not join.'
    }
    # Intentionally never read WebSocket frames after the HTTP upgrade,
    # causing server-side backpressure when a large host frame is addressed
    # to it.
    $stalledSocket = Connect-StalledWebSocket(
        [Uri]"ws://127.0.0.1:$Port/ws/data?token=$($stalledJoin.controlToken)")
    $stalledTcp = $stalledSocket.Client
    $stalledStream = $stalledSocket.Stream
    $healthyClientData = [Net.WebSockets.ClientWebSocket]::new()
    $null = $healthyClientData.ConnectAsync(
        [Uri]"ws://127.0.0.1:$Port/ws/data?token=$($healthyJoin.controlToken)",
        $socketToken).GetAwaiter().GetResult()
    $null = Receive-Text $healthyClientData $buffer
    $null = Receive-Text $isolationHostData $buffer
    $null = Receive-Text $isolationHostData $buffer

    $largeFrameSize = 13 + (40 * 1024 * 1024)
    $largeFrame = [byte[]]::new($largeFrameSize)
    Write-BeUInt64 $largeFrame 0 $stalledClientId
    $largeFrame[8] = 2
    Write-BeInt32 $largeFrame 9 0
    $largeSegment = [ArraySegment[byte]]::new($largeFrame)
    for ($i = 0; $i -lt 2; $i++) {
        $null = $isolationHostData.SendAsync(
            $largeSegment,
            [Net.WebSockets.WebSocketMessageType]::Binary,
            $true,
            $socketToken).GetAwaiter().GetResult()
    }
    Remove-Variable largeFrame,largeSegment

    # The stalled destination is still inside its 10-second send timeout. A
    # host message to a different client must nevertheless arrive immediately;
    # per-peer queues must not create whole-room head-of-line blocking.
    $goodFrame = [byte[]]::new(13 + 1)
    Write-BeUInt64 $goodFrame 0 $healthyClientId
    $goodFrame[8] = 2
    Write-BeInt32 $goodFrame 9 0
    $goodFrame[13] = 88
    $null = $isolationHostData.SendAsync(
        [ArraySegment[byte]]::new($goodFrame),
        [Net.WebSockets.WebSocketMessageType]::Binary,
        $true,
        $socketToken).GetAwaiter().GetResult()
    $healthyReceive = [Threading.CancellationTokenSource]::new(3000)
    try {
        $healthyResult = $healthyClientData.ReceiveAsync(
            [ArraySegment[byte]]::new($buffer),
            $healthyReceive.Token).GetAwaiter().GetResult()
    }
    finally {
        $healthyReceive.Dispose()
    }
    if ($healthyResult.MessageType -ne [Net.WebSockets.WebSocketMessageType]::Binary -or
        $buffer[13] -ne 88) {
        throw 'A stalled peer blocked host traffic to a healthy peer.'
    }

    $afterSlowPeer = Invoke-Control @{
        action = 'list_rooms'
        protocol = 4
    }
    if (-not $afterSlowPeer.ok) {
        throw 'Server stopped responding after the slow peer was overloaded.'
    }
    $sawSlowPeerDisconnect = $false
    for ($i = 0; $i -lt 3; $i++) {
        $isolationReceive = [Threading.CancellationTokenSource]::new(12000)
        try {
            $result = $isolationHostData.ReceiveAsync(
                [ArraySegment[byte]]::new($buffer),
                $isolationReceive.Token).GetAwaiter().GetResult()
        }
        finally {
            $isolationReceive.Dispose()
        }
        if ($result.MessageType -eq [Net.WebSockets.WebSocketMessageType]::Text) {
            $eventText = [Text.Encoding]::UTF8.GetString(
                $buffer, 0, $result.Count)
            if ($eventText -match '"event"\s*:\s*"peer_disconnected"' -and
                $eventText -match $stalledClientId.ToString()) {
                $sawSlowPeerDisconnect = $true
                break
            }
        }
    }
    if (-not $sawSlowPeerDisconnect) {
        throw 'Host did not receive peer_disconnected for the isolated slow peer.'
    }
    $isolationClosed = Invoke-Control @{
        action = 'close_room'
        hostToken = $isolationRoom.hostToken
    }
    if (-not $isolationClosed.ok) {
        throw "Slow-peer room close failed: $($isolationClosed.error)"
    }
    }

    $staleRoom = Invoke-Control @{
        action = 'create_room'
        protocol = 4
        roomName = 'Stale Data Session'
        nickname = 'Stale Host'
        netId = '1'
        maxPlayers = 2
        modVersion = '1.4.0'
        reconnectEnabled = $false
    }
    $staleHostData = [Net.WebSockets.ClientWebSocket]::new()
    $null = $staleHostData.ConnectAsync(
        [Uri]"ws://127.0.0.1:$Port/ws/data?token=$($staleRoom.controlToken)",
        $socketToken).GetAwaiter().GetResult()
    $staleClientId = [uint64]760000000000000103
    $staleJoin = Invoke-Control @{
        action = 'join_room'
        protocol = 4
        roomId = $staleRoom.roomId
        nickname = 'Stale Client'
        netId = $staleClientId.ToString()
        modVersion = '1.4.0'
        reconnectEnabled = $false
    }
    if (-not $staleJoin.ok) {
        throw "Stale-session client join failed: $($staleJoin.error)"
    }
    $staleControl = [Net.WebSockets.ClientWebSocket]::new()
    $null = $staleControl.ConnectAsync(
        [Uri]"ws://127.0.0.1:$Port/ws/control?token=$($staleJoin.controlToken)",
        $socketToken).GetAwaiter().GetResult()
    $staleClientData = [Net.WebSockets.ClientWebSocket]::new()
    $null = $staleClientData.ConnectAsync(
        [Uri]"ws://127.0.0.1:$Port/ws/data?token=$($staleJoin.controlToken)",
        $socketToken).GetAwaiter().GetResult()
    $null = Receive-Text $staleClientData $buffer
    $null = Receive-Text $staleHostData $buffer
    $firstStaleFrame = [byte[]]::new(5 + 1)
    $firstStaleFrame[0] = 2
    Write-BeInt32 $firstStaleFrame 1 0
    $firstStaleFrame[5] = 11
    $null = $staleClientData.SendAsync(
        [ArraySegment[byte]]::new($firstStaleFrame),
        [Net.WebSockets.WebSocketMessageType]::Binary,
        $true,
        $socketToken).GetAwaiter().GetResult()
    $activeRelay = Receive-Text $staleHostData $buffer
    if ($activeRelay.Result.MessageType -ne [Net.WebSockets.WebSocketMessageType]::Binary -or
        $buffer[13] -ne 11) {
        throw 'Active stale-session control frame was not relayed.'
    }
    $staleLeft = Invoke-Control @{
        action = 'leave_room'
        clientToken = $staleJoin.clientToken
    }
    if (-not $staleLeft.ok) {
        throw "Stale-session leave failed: $($staleLeft.error)"
    }
    $leftEvent = Receive-Text $staleHostData $buffer
    if ($leftEvent.Text -notmatch '"event"\s*:\s*"peer_disconnected"') {
        throw "Host missed stale-session leave event: $($leftEvent.Text)"
    }
    try {
        $null = $staleClientData.SendAsync(
            [ArraySegment[byte]]::new($firstStaleFrame),
            [Net.WebSockets.WebSocketMessageType]::Binary,
            $true,
            $socketToken).GetAwaiter().GetResult()
    }
    catch {
    }
    $staleForwarded = $false
    try {
        $lateFrame = Receive-WithTimeout $staleHostData $buffer 1500
        if ($lateFrame.Result.MessageType -eq
            [Net.WebSockets.WebSocketMessageType]::Binary) {
            $staleForwarded = $true
        }
    }
    catch [Threading.Tasks.TaskCanceledException] {
    }
    catch [OperationCanceledException] {
    }
    if ($staleForwarded) {
        throw 'A socket that already left the room could still inject data.'
    }
    $staleClosed = Invoke-Control @{
        action = 'close_room'
        hostToken = $staleRoom.hostToken
    }
    if (-not $staleClosed.ok) {
        throw "Stale-session room close failed: $($staleClosed.error)"
    }

    $expiredRoom = Invoke-Control @{
        action = 'create_room'
        protocol = 4
        roomName = 'Expired Control'
        nickname = 'Expired Host'
        netId = '1'
        maxPlayers = 2
        modVersion = '1.4.0'
        reconnectEnabled = $false
    }
    $expiredHostData = [Net.WebSockets.ClientWebSocket]::new()
    $null = $expiredHostData.ConnectAsync(
        [Uri]"ws://127.0.0.1:$Port/ws/data?token=$($expiredRoom.controlToken)",
        $socketToken).GetAwaiter().GetResult()
    $expiredNetId = [uint64]760000000000000104
    $expiredJoin = Invoke-Control @{
        action = 'join_room'
        protocol = 4
        roomId = $expiredRoom.roomId
        nickname = 'Expired Client'
        netId = $expiredNetId.ToString()
        modVersion = '1.4.0'
        reconnectEnabled = $false
    }
    if (-not $expiredJoin.ok) {
        throw "Expiry-notification client join failed: $($expiredJoin.error)"
    }
    $expiredControl = [Net.WebSockets.ClientWebSocket]::new()
    $null = $expiredControl.ConnectAsync(
        [Uri]"ws://127.0.0.1:$Port/ws/control?token=$($expiredJoin.controlToken)",
        $socketToken).GetAwaiter().GetResult()
    $expiredClientData = [Net.WebSockets.ClientWebSocket]::new()
    $null = $expiredClientData.ConnectAsync(
        [Uri]"ws://127.0.0.1:$Port/ws/data?token=$($expiredJoin.controlToken)",
        $socketToken).GetAwaiter().GetResult()
    $null = Receive-Text $expiredClientData $buffer
    $null = Receive-Text $expiredHostData $buffer
    $null = $expiredClientData.CloseAsync(
        [Net.WebSockets.WebSocketCloseStatus]::NormalClosure,
        'simulate_disconnect',
        $socketToken).GetAwaiter().GetResult()
    $sawClientExpired = $false
    for ($i = 0; $i -lt 12; $i++) {
        try {
            $expiredEvent = Receive-WithTimeout $expiredControl $buffer 1000
            if ($expiredEvent.Result.MessageType -eq
                [Net.WebSockets.WebSocketMessageType]::Close) {
                try {
                    $null = $expiredControl.CloseOutputAsync(
                        [Net.WebSockets.WebSocketCloseStatus]::NormalClosure,
                        'expired_ack',
                        $socketToken).GetAwaiter().GetResult()
                }
                catch {
                }
                break
            }
            if ($expiredEvent.Result.MessageType -eq
                    [Net.WebSockets.WebSocketMessageType]::Text -and
                $expiredEvent.Text -match '"event"\s*:\s*"client_expired"' -and
                $expiredEvent.Text -match $expiredNetId.ToString()) {
                $sawClientExpired = $true
                break
            }
        }
        catch [Threading.Tasks.TaskCanceledException] {
            break
        }
        catch [OperationCanceledException] {
            break
        }
    }
    if (-not $sawClientExpired) {
        throw 'Expired client control was not notified before cleanup.'
    }
    $expiredClosed = Invoke-Control @{
        action = 'close_room'
        hostToken = $expiredRoom.hostToken
    }
    if (-not $expiredClosed.ok) {
        throw "Expiry-notification room close failed: $($expiredClosed.error)"
    }

    $multiRoom = Invoke-Control @{
        action = 'create_room'
        protocol = 4
        roomName = "$StressPlayers Player Stress"
        nickname = 'Stress Host'
        netId = '1'
        maxPlayers = $StressPlayers
        modVersion = '1.4.0'
        reconnectEnabled = $true
    }
    $multiControl = [Net.WebSockets.ClientWebSocket]::new()
    $null = $multiControl.ConnectAsync(
        [Uri]"ws://127.0.0.1:$Port/ws/control?token=$($multiRoom.controlToken)",
        $socketToken).GetAwaiter().GetResult()
    $null = Receive-Text $multiControl $buffer
    $multiHostData = [Net.WebSockets.ClientWebSocket]::new()
    $null = $multiHostData.ConnectAsync(
        [Uri]"ws://127.0.0.1:$Port/ws/data?token=$($multiRoom.controlToken)",
        $socketToken).GetAwaiter().GetResult()
    for ($i = 0; $i -lt 30; $i++) {
        $multiList = Invoke-Control @{ action = 'list_rooms'; protocol = 4 }
        $multiEntry = @($multiList.rooms | Where-Object roomId -eq $multiRoom.roomId)
        if ($multiEntry.Count -eq 1 -and $multiEntry[0].joinable) {
            break
        }
        Start-Sleep -Milliseconds 100
    }

    $multiJoins = @()
    for ($i = 1; $i -lt $StressPlayers; $i++) {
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
            throw "Multi-player join $i failed: $($join.error)"
        }
        $multiJoins += $join
        $socket = [Net.WebSockets.ClientWebSocket]::new()
        $null = $socket.ConnectAsync(
            [Uri]"ws://127.0.0.1:$Port/ws/data?token=$($join.controlToken)",
            $socketToken).GetAwaiter().GetResult()
        $multiClients += $socket
        $ready = Receive-Text $socket $buffer
        if ($ready.Text -notmatch '"event"\s*:\s*"data_ready"') {
            throw "Multi-player client $i did not receive data_ready: $($ready.Text)"
        }
        $peer = Receive-Text $multiHostData $buffer
        if ($peer.Text -notmatch '"event"\s*:\s*"peer_connected"') {
            throw "Multi-player host missed peer_connected for client ${i}: $($peer.Text)"
        }
    }

    $fullList = Invoke-Control @{ action = 'list_rooms'; protocol = 4 }
    $full = @($fullList.rooms | Where-Object roomId -eq $multiRoom.roomId)
    if ($full.Count -ne 1 -or $full[0].maxPlayers -ne $StressPlayers -or
        $full[0].playerCount -ne $StressPlayers -or $full[0].joinable) {
        throw "Incorrect directory entry for a full $StressPlayers-player room."
    }
    $overflow = Invoke-Control @{
        action = 'join_room'; protocol = 4; roomId = $multiRoom.roomId
        nickname = 'Extra'; netId = '760000000000000099'; modVersion = '1.4.0'
    }
    if ($overflow.ok -or $overflow.errorCode -ne 'room_full') {
        throw "Full $StressPlayers-player room did not refuse an extra player."
    }

    $segment = [ArraySegment[byte]]::new($buffer)
    for ($i = 0; $i -lt $multiClients.Count; $i++) {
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
            $socketToken).GetAwaiter().GetResult()
        $result = $multiClients[$i].ReceiveAsync(
            $segment,
            $socketToken).GetAwaiter().GetResult()
        if ($result.MessageType -ne [Net.WebSockets.WebSocketMessageType]::Binary -or
            (Read-BeUInt64 $buffer 0) -ne 1 -or
            $buffer[13] -ne ($i + 1)) {
            throw "Multi-player host-to-client frame $i was not relayed correctly."
        }
    }

    $sendTasks = @()
    for ($i = 0; $i -lt $multiClients.Count; $i++) {
        $frame = [byte[]]::new(5 + 1)
        $frame[0] = 2
        Write-BeInt32 $frame 1 0
        $frame[5] = [byte]($i + 1)
        $sendTasks += $multiClients[$i].SendAsync(
            [ArraySegment[byte]]::new($frame),
            [Net.WebSockets.WebSocketMessageType]::Binary,
            $true,
            $socketToken)
    }
    [Threading.Tasks.Task]::WaitAll([Threading.Tasks.Task[]]$sendTasks)
    $seenSenders = @{}
    for ($i = 0; $i -lt $multiClients.Count; $i++) {
        $result = $multiHostData.ReceiveAsync(
            $segment,
            $socketToken).GetAwaiter().GetResult()
        if ($result.MessageType -ne [Net.WebSockets.WebSocketMessageType]::Binary) {
            throw 'Multi-player client-to-host burst contained a non-binary frame.'
        }
        $sender = Read-BeUInt64 $buffer 0
        $seenSenders[$sender] = $true
    }
    for ($i = 1; $i -lt $StressPlayers; $i++) {
        $sender = [uint64](760000000000000000 + $i)
        if (-not $seenSenders.ContainsKey($sender)) {
            throw "Multi-player host did not receive the frame from client $i."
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
        throw "Multi-player replacement rejoin failed: $($rejoinJoin.error)"
    }
    $multiReplacement = [Net.WebSockets.ClientWebSocket]::new()
    $null = $multiReplacement.ConnectAsync(
        [Uri]"ws://127.0.0.1:$Port/ws/data?token=$($rejoinJoin.controlToken)",
        $socketToken).GetAwaiter().GetResult()
    $null = Receive-Text $multiReplacement $buffer
    $replacementPeer = (Receive-Text $multiHostData $buffer).Text | ConvertFrom-Json
    if ($multiClients[1].State -eq [Net.WebSockets.WebSocketState]::Open) {
        $null = $multiClients[1].CloseOutputAsync(
            [Net.WebSockets.WebSocketCloseStatus]::NormalClosure,
            'replaced',
            $socketToken).GetAwaiter().GetResult()
    }
    $frame = [byte[]]::new(5 + 1)
    $frame[0] = 2
    Write-BeInt32 $frame 1 0
    $frame[5] = 99
    $null = $multiReplacement.SendAsync(
        [ArraySegment[byte]]::new($frame),
        [Net.WebSockets.WebSocketMessageType]::Binary,
        $true,
        $socketToken).GetAwaiter().GetResult()
    $result = $multiHostData.ReceiveAsync(
        $segment,
        $socketToken).GetAwaiter().GetResult()
    if ($result.MessageType -ne [Net.WebSockets.WebSocketMessageType]::Binary -or
        $buffer[$result.Count - 1] -ne 99) {
        throw 'Replacement multi-player session was lost or reordered after restoring.'
    }

    # Simulate an older client that cannot send leave_room on a codec refusal.
    $refusal = [Text.Encoding]::UTF8.GetBytes((@{
        event = 'disconnect_peer'; netId = '760000000000000002'
        connectionId = $replacementPeer.connectionId; reason = 'relay_large_room_incompatible'
    } | ConvertTo-Json -Compress))
    $null = $multiHostData.SendAsync([ArraySegment[byte]]::new($refusal),
        [Net.WebSockets.WebSocketMessageType]::Text, $true, $socketToken).GetAwaiter().GetResult()
    $null = Receive-UntilEvent $multiHostData $buffer 'peer_disconnected' 3000
    $afterRefusal = (Invoke-Control @{ action = 'list_rooms'; protocol = 4 }).rooms |
        Where-Object roomId -eq $multiRoom.roomId
    if (-not $afterRefusal.joinable -or $afterRefusal.playerCount -ne ($StressPlayers - 1)) {
        throw 'Refused lobby peer retained a seat.'
    }

    $multiClosed = Invoke-Control @{
        action = 'close_room'
        hostToken = $multiRoom.hostToken
    }
    if (-not $multiClosed.ok) {
        throw "Multi-player room close failed: $($multiClosed.error)"
    }

    $reminderRoom = Invoke-Control @{
        action = 'create_room'
        protocol = 4
        roomName = 'Lobby Reminder'
        nickname = 'Reminder Host'
        netId = '1'
        maxPlayers = 4
        modVersion = '1.4.0'
        featureVersion = 'smoke-lobby-tools'
        reconnectEnabled = $true
    }
    if (-not $reminderRoom.ok) {
        throw "Lobby reminder room creation failed: $($reminderRoom.error)"
    }
    $reminderHostData = [Net.WebSockets.ClientWebSocket]::new()
    $null = $reminderHostData.ConnectAsync(
        [Uri]"ws://127.0.0.1:$Port/ws/data?token=$($reminderRoom.controlToken)",
        $socketToken).GetAwaiter().GetResult()
    $reminderHostReady = $false
    for ($i = 0; $i -lt 30; $i++) {
        $reminderList = Invoke-Control @{ action = 'list_rooms'; protocol = 4 }
        $reminderEntry = @($reminderList.rooms | Where-Object roomId -eq $reminderRoom.roomId)
        if ($reminderEntry.Count -eq 1 -and $reminderEntry[0].joinable) {
            $reminderHostReady = $true
            break
        }
        Start-Sleep -Milliseconds 100
    }
    if (-not $reminderHostReady) {
        throw 'Lobby reminder room did not become joinable.'
    }
    $reminderJoin = Invoke-Control @{
        action = 'join_room'
        protocol = 4
        roomId = $reminderRoom.roomId
        nickname = 'Reminder Client'
        netId = '880000000000000001'
        modVersion = '1.4.0'
        featureVersion = 'smoke-lobby-mixed'
        reconnectEnabled = $true
    }
    if (-not $reminderJoin.ok) {
        throw "Lobby reminder client join failed: $($reminderJoin.error)"
    }
    $pendingPreview = Invoke-Control @{
        action = 'lobby_tools'
        roomId = $reminderRoom.roomId
        clientToken = $reminderJoin.clientToken
        includeMods = $true
    }
    if (-not $pendingPreview.ok -or $pendingPreview.canRemind -or
        @($pendingPreview.players).Count -ne 1 -or $pendingPreview.players[0].name -ne 'Reminder Host') {
        throw 'Pending client could not preview the current lobby before its data connection.'
    }
    $reminderClientData = [Net.WebSockets.ClientWebSocket]::new()
    $null = $reminderClientData.ConnectAsync(
        [Uri]"ws://127.0.0.1:$Port/ws/data?token=$($reminderJoin.controlToken)",
        $socketToken).GetAwaiter().GetResult()
    $null = Receive-UntilEvent $reminderClientData $buffer 'data_ready' 3000
    $null = Receive-UntilEvent $reminderHostData $buffer 'peer_connected' 3000
    $reminderHostControl = [Net.WebSockets.ClientWebSocket]::new()
    $null = $reminderHostControl.ConnectAsync(
        [Uri]"ws://127.0.0.1:$Port/ws/control?token=$($reminderRoom.controlToken)",
        $socketToken).GetAwaiter().GetResult()
    $reminderClientControl = [Net.WebSockets.ClientWebSocket]::new()
    $null = $reminderClientControl.ConnectAsync(
        [Uri]"ws://127.0.0.1:$Port/ws/control?token=$($reminderJoin.controlToken)",
        $socketToken).GetAwaiter().GetResult()

    $modListBeforeRegistration = Invoke-Control @{
        action = 'lobby_tools'
        roomId = $reminderRoom.roomId
        hostToken = $reminderRoom.hostToken
        includeMods = $true
    }
    $unregisteredHost = @($modListBeforeRegistration.players | Where-Object name -eq 'Reminder Host')
    if (-not $modListBeforeRegistration.ok -or
        $unregisteredHost.Count -ne 1 -or $null -ne $unregisteredHost[0].mods) {
        throw 'Unregistered lobby member did not expose an unavailable mod list.'
    }
    $hostLobbyMods = Invoke-Control @{
        action = 'lobby_tools'
        roomId = $reminderRoom.roomId
        hostToken = $reminderRoom.hostToken
        includeMods = $true
        mods = @(
            @{
                id = 'reminder-host-mod'
                name = 'Reminder Host Mod'
                version = '1.0.0'
                kind = 1
                workshopId = '12345'
            }
        )
    }
    $hostList = @($hostLobbyMods.players | Where-Object name -eq 'Reminder Host')
    $clientListBeforeRegistration = @($hostLobbyMods.players | Where-Object name -eq 'Reminder Client')
    if (-not $hostLobbyMods.ok -or $hostList.Count -ne 1 -or
        @($hostList[0].mods).Count -ne 1 -or $hostList[0].mods[0].id -ne 'reminder-host-mod' -or
        $clientListBeforeRegistration.Count -ne 1 -or $null -ne $clientListBeforeRegistration[0].mods) {
        throw 'Host mod registration or the pending peer list was not returned correctly.'
    }
    $clientLobbyMods = Invoke-Control @{
        action = 'lobby_tools'
        roomId = $reminderRoom.roomId
        clientToken = $reminderJoin.clientToken
        includeMods = $true
        mods = @(
            @{
                id = 'reminder-client-mod'
                name = 'Reminder Client Mod'
                version = '2.0.0'
                kind = 2
                workshopId = '67890'
            }
        )
    }
    $registeredHost = @($clientLobbyMods.players | Where-Object name -eq 'Reminder Host')
    $registeredClient = @($clientLobbyMods.players | Where-Object name -eq 'Reminder Client')
    if (-not $clientLobbyMods.ok -or $registeredHost.Count -ne 1 -or $registeredClient.Count -ne 1 -or
        @($registeredHost[0].mods).Count -ne 1 -or $registeredHost[0].mods[0].id -ne 'reminder-host-mod' -or
        @($registeredClient[0].mods).Count -ne 1 -or $registeredClient[0].mods[0].id -ne 'reminder-client-mod') {
        throw 'Lobby mod lists were not available to the peer after both players registered.'
    }

    $hostReminder = Invoke-Control @{
        action = 'lobby_tools'
        roomId = $reminderRoom.roomId
        hostToken = $reminderRoom.hostToken
        remind = $true
    }
    if (-not $hostReminder.ok -or -not $hostReminder.featuresEnabled -or -not $hostReminder.canRemind) {
        throw "Host could not use lobby reminder: $($hostReminder | ConvertTo-Json -Compress)"
    }
    $null = Receive-UntilEvent $reminderHostControl $buffer 'lobby_reminder' 3000
    $null = Receive-UntilEvent $reminderClientControl $buffer 'lobby_reminder' 3000

    for ($i = 0; $i -lt 2; $i++) {
        $clientReminder = Invoke-Control @{
            action = 'lobby_tools'
            roomId = $reminderRoom.roomId
            clientToken = $reminderJoin.clientToken
            remind = $true
        }
        if (-not $clientReminder.ok -or -not $clientReminder.featuresEnabled -or -not $clientReminder.canRemind) {
            throw "Client could not use lobby reminder: $($clientReminder | ConvertTo-Json -Compress)"
        }
    }
    for ($i = 0; $i -lt 2; $i++) {
        $null = Receive-UntilEvent $reminderHostControl $buffer 'lobby_reminder' 3000
        $null = Receive-UntilEvent $reminderClientControl $buffer 'lobby_reminder' 3000
    }
    $reminderClosed = Invoke-Control @{
        action = 'close_room'
        hostToken = $reminderRoom.hostToken
    }
    if (-not $reminderClosed.ok) {
        throw "Lobby reminder room close failed: $($reminderClosed.error)"
    }

    $passMessage = 'PASS: protocol-4 enforcement, request-size limits, HTTP control, idempotent join and rejoin, duplicate NetId rejection, room-level reconnect negotiation, room discovery, saved slots, private rejoin credential rotation, multi-player concurrent relay and full-room refusal, host/client lobby mod lists and reminders, stale-session isolation, connection-scoped disconnect'
    if (-not $SkipIdleRetentionTest) {
        $passMessage += ', connected-idle retention'
    }
    if (-not $SkipSlowPeerIsolationTest) {
        $passMessage += ', slow-peer isolation'
    }
    $passMessage += ', post-leave stale-session rejection, expiry notification, host-expiry cleanup, started-room privacy, WebSocket control, control cleanup, and room close succeeded.'
} finally {
    $closeTimeout = [Threading.CancellationTokenSource]::new(3000)
    foreach ($activeSocket in @($control, $hostData, $clientData, $replacementData, $clientControl, $expiryControl, $expiryHostData, $idleControl, $idleHostData, $idleClientData, $isolationControl, $isolationHostData, $healthyClientData, $staleControl, $staleHostData, $staleClientData, $expiredControl, $expiredHostData, $expiredClientData, $multiControl, $multiHostData, $multiReplacement, $reminderHostControl, $reminderClientControl, $reminderHostData, $reminderClientData) + $multiClients) {
        if (-not $activeSocket) {
            continue
        }
        try {
            if ($activeSocket.State -eq [Net.WebSockets.WebSocketState]::Open) {
                $null = $activeSocket.CloseAsync(
                    [Net.WebSockets.WebSocketCloseStatus]::NormalClosure,
                    'smoke_complete',
                    $closeTimeout.Token).GetAwaiter().GetResult()
            }
        } catch {
        }
        $activeSocket.Dispose()
    }
    $closeTimeout.Dispose()
    $runTimeout.Dispose()
    if ($stalledStream) {
        $stalledStream.Dispose()
    }
    if ($stalledTcp) {
        $stalledTcp.Dispose()
    }
    if ($process -and -not $process.HasExited) {
        $process.Kill($true)
        $process.WaitForExit()
    }
    Remove-Item -LiteralPath $config
    [IO.Directory]::Delete($temp)
    if ($serverOutput) {
        $logs = $serverOutput.GetAwaiter().GetResult()
        $errors = $serverError.GetAwaiter().GetResult()
        if ($LogDirectory) {
            Set-Content -LiteralPath (Join-Path $LogDirectory 'server.stdout.log') -Value $logs -Encoding utf8
            Set-Content -LiteralPath (Join-Path $LogDirectory 'server.stderr.log') -Value $errors -Encoding utf8
        }
        if (-not $passMessage) {
            foreach ($stream in @($logs, $errors)) {
                $stream.TrimEnd() -split '\r?\n' | Select-Object -Last 25 |
                    Where-Object { $_ } | Write-Warning
            }
        }
    }
    if ($process) { $process.Dispose() }
}
if ($CheckDataSessionCleanup) {
    $startedTasks = [regex]::Matches($logs, '数据通道已连接').Count
    $endedTasks = [regex]::Matches($logs, '数据发送任务已结束').Count
    if ($startedTasks -eq 0 -or $startedTasks -ne $endedTasks) {
        throw "Data send tasks started=$startedTasks, ended=$endedTasks."
    }
    Write-Output "Data send tasks started=$startedTasks, ended=$endedTasks."
}
Write-Output $passMessage
