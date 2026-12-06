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
$stdout = Join-Path $temp 'server.out.log'
$stderr = Join-Path $temp 'server.err.log'
$process = $null

function Decode-Token([string]$text) {
    $normalized = $text.Replace('-', '+').Replace('_', '/')
    $padding = (4 - ($normalized.Length % 4)) % 4
    $normalized += ('=' * $padding)
    return [Convert]::FromBase64String($normalized)
}

function Write-Control($writer, [hashtable]$message) {
    $writer.WriteLine(($message | ConvertTo-Json -Compress))
    $writer.Flush()
}

function Read-Control($reader) {
    $task = $reader.ReadLineAsync()
    if (-not $task.Wait(5000)) {
        throw 'Timed out waiting for a control message.'
    }
    $line = $task.Result
    if ($null -eq $line) {
        throw 'Control connection closed unexpectedly.'
    }
    return $line | ConvertFrom-Json
}

function Read-ControlUntil($reader, [string]$action) {
    for ($i = 0; $i -lt 20; $i++) {
        $message = Read-Control $reader
        if ($message.PSObject.Properties.Name -contains 'action' -and $message.action -eq $action) {
            return $message
        }
    }
    throw "Did not receive control response for action $action."
}

function Read-EventUntil($reader, [string]$eventName, [object]$paused = $null) {
    for ($i = 0; $i -lt 40; $i++) {
        $message = Read-Control $reader
        Write-Verbose ("control event={0} paused={1} action={2}" -f $message.event, $message.paused, $message.action)
        if ($message.PSObject.Properties.Name -contains 'event' -and
            $message.event -eq $eventName -and
            ($null -eq $paused -or [bool]$message.paused -eq [bool]$paused)) {
            return $message
        }
    }
    throw "Did not receive event $eventName with paused=$paused."
}

function Bytes-Type([byte]$type, [byte[]]$body) {
    $magic = [Text.Encoding]::ASCII.GetBytes('STS2ROP1')
    $stream = [IO.MemoryStream]::new()
    $stream.Write($magic, 0, $magic.Length)
    $stream.WriteByte($type)
    if ($body.Length -gt 0) {
        $stream.Write($body, 0, $body.Length)
    }
    return $stream.ToArray()
}

function Receive-Packet($udp, [int]$timeoutMs = 5000) {
    $udp.Client.ReceiveTimeout = $timeoutMs
    $remote = [Net.IPEndPoint]::new([Net.IPAddress]::Any, 0)
    return $udp.Receive([ref]$remote)
}

function Receive-PacketType($udp, [byte]$type, [int]$timeoutMs = 5000) {
    $deadline = [DateTime]::UtcNow.AddMilliseconds($timeoutMs)
    while ([DateTime]::UtcNow -lt $deadline) {
        $remaining = [Math]::Max(100, [int]($deadline - [DateTime]::UtcNow).TotalMilliseconds)
        $packet = Receive-Packet $udp $remaining
        if ($packet[8] -eq $type) {
            return $packet
        }
    }
    throw "Timed out waiting for relay packet type $type."
}

function Receive-ControlEventUntil($udp, [string]$eventName, [int]$timeoutMs = 5000) {
    $deadline = [DateTime]::UtcNow.AddMilliseconds($timeoutMs)
    while ([DateTime]::UtcNow -lt $deadline) {
        $remaining = [Math]::Max(100, [int]($deadline - [DateTime]::UtcNow).TotalMilliseconds)
        $packet = Receive-Packet $udp $remaining
        if ($packet[8] -ne 22) {
            continue
        }
        $message = [Text.Encoding]::UTF8.GetString(
            $packet,
            13,
            $packet.Length - 13) | ConvertFrom-Json
        if ($message.PSObject.Properties.Name -contains 'event' -and
            $message.event -eq $eventName) {
            return $message
        }
    }
    throw "Timed out waiting for UDP control event $eventName."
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

    $ready = $false
    for ($i = 0; $i -lt 40; $i++) {
        Start-Sleep -Milliseconds 100
        try {
            $probe = [Net.Sockets.TcpClient]::new()
            $probe.Connect('127.0.0.1', $Port)
            $probe.Dispose()
            $ready = $true
            break
        } catch {
        }
    }
    if (-not $ready) {
        throw "Server did not open TCP port $Port."
    }

    $oldTcp = [Net.Sockets.TcpClient]::new('127.0.0.1', $Port)
    $oldReader = [IO.StreamReader]::new($oldTcp.GetStream())
    $oldWriter = [IO.StreamWriter]::new($oldTcp.GetStream())
    $oldWriter.NewLine = "`n"
    Write-Control $oldWriter @{
        action = 'create_room'
        protocol = 1
        roomName = 'Old Protocol'
        nickname = 'Old Client'
        netId = '1'
        maxPlayers = 4
        modVersion = '1.1.0'
    }
    $oldRejected = Read-Control $oldReader
    if ($oldRejected.ok -or $oldRejected.error -notmatch '协议不一致') {
        throw 'The server accepted a client using the obsolete relay protocol.'
    }
    $oldTcp.Dispose()

    $hostTcp = [Net.Sockets.TcpClient]::new('127.0.0.1', $Port)
    $hostReader = [IO.StreamReader]::new($hostTcp.GetStream())
    $hostWriter = [IO.StreamWriter]::new($hostTcp.GetStream())
    $hostWriter.NewLine = "`n"
    $hostWriter.AutoFlush = $false
    Write-Control $hostWriter @{
        action = 'create_room'
        protocol = 2
        roomName = 'Smoke Room'
        nickname = 'Smoke Host'
        netId = '1'
        maxPlayers = 4
        modVersion = '1.1.0'
        savedSlots = @(
            @{ netId = '1'; name = 'Smoke Host'; character = 'IRONCLAD'; isHost = $true },
            @{ netId = '4242424242'; name = 'Smoke Client'; character = 'SILENT'; isHost = $false }
        )
    }
    $created = Read-Control $hostReader
    if (-not $created.ok) { throw "Create failed: $($created.error)" }

    $hostUdp = [Net.Sockets.UdpClient]::new([Net.IPEndPoint]::new([Net.IPAddress]::Loopback, 0))
    $roomToken = Decode-Token $created.roomId
    $hostToken = Decode-Token $created.hostToken
    $registerBody = [byte[]]::new($roomToken.Length + $hostToken.Length)
    [Array]::Copy($roomToken, 0, $registerBody, 0, $roomToken.Length)
    [Array]::Copy($hostToken, 0, $registerBody, $roomToken.Length, $hostToken.Length)
    $register = Bytes-Type 3 $registerBody
    $null = $hostUdp.Send($register, $register.Length, '127.0.0.1', $Port)
    Start-Sleep -Milliseconds 150

    $listTcp = [Net.Sockets.TcpClient]::new('127.0.0.1', $Port)
    $listReader = [IO.StreamReader]::new($listTcp.GetStream())
    $listWriter = [IO.StreamWriter]::new($listTcp.GetStream())
    $listWriter.NewLine = "`n"
    Write-Control $listWriter @{ action = 'list_rooms'; protocol = 2 }
    $listed = Read-Control $listReader
    if (-not $listed.ok -or $listed.rooms.Count -lt 1) {
        throw 'Created room did not appear in the server room list.'
    }
    if ($listed.rooms[0].savedSlots.Count -ne 2) {
        throw 'Saved-run slots were not preserved in the room list.'
    }

    $probeUdp = [Net.Sockets.UdpClient]::new([Net.IPEndPoint]::new([Net.IPAddress]::Loopback, 0))
    $probePayload = [byte[]](9, 8, 7, 6)
    $probe = Bytes-Type 10 $probePayload
    $null = $probeUdp.Send($probe, $probe.Length, '127.0.0.1', $Port)
    $probeReply = Receive-Packet $probeUdp
    if ($probeReply[8] -ne 11 -or (($probeReply[9..($probeReply.Length - 1)] -join ',')) -ne ($probePayload -join ',')) {
        throw 'UDP probe did not round-trip.'
    }

    $clientTcp = [Net.Sockets.TcpClient]::new('127.0.0.1', $Port)
    $clientReader = [IO.StreamReader]::new($clientTcp.GetStream())
    $clientWriter = [IO.StreamWriter]::new($clientTcp.GetStream())
    $clientWriter.NewLine = "`n"
    Write-Control $clientWriter @{
        action = 'join_room'
        protocol = 2
        roomId = $created.roomId
        nickname = 'Smoke Client'
        netId = '4242424242'
        modVersion = '1.1.0'
    }
    $joined = Read-Control $clientReader
    if (-not $joined.ok) { throw "Join failed: $($joined.error)" }
    if ([string]::IsNullOrWhiteSpace($joined.rejoinToken)) {
        throw 'Join response did not include a rejoin credential.'
    }

    $clientUdp = [Net.Sockets.UdpClient]::new([Net.IPEndPoint]::new([Net.IPAddress]::Loopback, 0))
    $clientToken = Decode-Token $joined.clientToken
    $payload = [byte[]](1, 7, 13, 21)
    $dataBody = [byte[]]::new($clientToken.Length + $payload.Length)
    [Array]::Copy($clientToken, 0, $dataBody, 0, $clientToken.Length)
    [Array]::Copy($payload, 0, $dataBody, $clientToken.Length, $payload.Length)
    $clientPacket = Bytes-Type 1 $dataBody
    $null = $clientUdp.Send($clientPacket, $clientPacket.Length, '127.0.0.1', $Port)

    $hostPacket = Receive-PacketType $hostUdp 5
    if ($hostPacket[8] -ne 5) {
        throw "Expected ServerHostData (5), got packet type $($hostPacket[8])."
    }
    $clientIdBytesBE = [byte[]]$hostPacket[9..12]
    $forwardBody = [byte[]]::new(4 + $payload.Length)
    [Array]::Copy($clientIdBytesBE, 0, $forwardBody, 0, 4)
    [Array]::Copy($payload, 0, $forwardBody, 4, $payload.Length)
    $forwardPacket = Bytes-Type 4 $forwardBody
    $null = $hostUdp.Send($forwardPacket, $forwardPacket.Length, '127.0.0.1', $Port)

    $returned = Receive-PacketType $clientUdp 2
    if ($returned[8] -ne 2) {
        throw "Expected ServerClientData (2), got packet type $($returned[8])."
    }
    $returnedPayload = $returned[25..($returned.Length - 1)]
    if (($returnedPayload -join ',') -ne ($payload -join ',')) {
        throw "Relay payload mismatch: $($returnedPayload -join ',')."
    }

    Start-Sleep -Seconds 2
    $pausedState = Read-EventUntil $hostReader 'network_state' $true
    if (-not $pausedState.paused) {
        throw 'Server did not enter the paused state.'
    }

    $heartbeat = Bytes-Type 6 $clientToken
    $null = $clientUdp.Send($heartbeat, $heartbeat.Length, '127.0.0.1', $Port)
    $hostHeartbeat = Bytes-Type 8 $registerBody
    $null = $hostUdp.Send($hostHeartbeat, $hostHeartbeat.Length, '127.0.0.1', $Port)
    Start-Sleep -Milliseconds 700
    $resumedState = Read-EventUntil $hostReader 'network_state' $false
    if ($resumedState.paused) {
        throw 'Server did not leave the paused state.'
    }

    Write-Control $hostWriter @{
        action = 'set_started'
        hostToken = $created.hostToken
        started = $true
    }
    $started = Read-ControlUntil $hostReader 'set_started'
    if (-not $started.ok) { throw "Set started failed: $($started.error)" }

    Write-Control $clientWriter @{
        action = 'leave_room'
        clientToken = $joined.clientToken
        revokeRejoin = $false
    }
    $left = Read-ControlUntil $clientReader 'leave_room'
    if (-not $left.ok) { throw "Leave failed: $($left.error)" }

    $clientLeft = Read-EventUntil $hostReader 'client_left'
    if ($clientLeft.netId -ne '4242424242') {
        throw "Unexpected leaving NetId: $($clientLeft.netId)."
    }

    $clientTcp.Dispose()

    $hiddenListTcp = [Net.Sockets.TcpClient]::new('127.0.0.1', $Port)
    $hiddenListReader = [IO.StreamReader]::new($hiddenListTcp.GetStream())
    $hiddenListWriter = [IO.StreamWriter]::new($hiddenListTcp.GetStream())
    $hiddenListWriter.NewLine = "`n"
    Write-Control $hiddenListWriter @{ action = 'list_rooms'; protocol = 2 }
    $hiddenList = Read-Control $hiddenListReader
    if (@($hiddenList.rooms | Where-Object { $_.roomId -eq $created.roomId }).Count -ne 0) {
        throw 'Started room was exposed to a client without a rejoin credential.'
    }
    $hiddenListTcp.Dispose()

    $claimsListTcp = [Net.Sockets.TcpClient]::new('127.0.0.1', $Port)
    $claimsListReader = [IO.StreamReader]::new($claimsListTcp.GetStream())
    $claimsListWriter = [IO.StreamWriter]::new($claimsListTcp.GetStream())
    $claimsListWriter.NewLine = "`n"
    Write-Control $claimsListWriter @{
        action = 'list_rooms'
        protocol = 2
        rejoinClaims = @(
            @{
                roomId = $created.roomId
                netId = '4242424242'
                rejoinToken = $joined.rejoinToken
            }
        )
    }
    $claimsList = Read-Control $claimsListReader
    $recoverableRoom = @($claimsList.rooms | Where-Object { $_.roomId -eq $created.roomId })
    if ($recoverableRoom.Count -ne 1 -or -not $recoverableRoom[0].rejoinable) {
        throw 'Started room was not returned to the holder of a valid rejoin credential.'
    }
    $claimsListTcp.Dispose()

    $publicRejoinTcp = [Net.Sockets.TcpClient]::new('127.0.0.1', $Port)
    $publicRejoinReader = [IO.StreamReader]::new($publicRejoinTcp.GetStream())
    $publicRejoinWriter = [IO.StreamWriter]::new($publicRejoinTcp.GetStream())
    $publicRejoinWriter.NewLine = "`n"
    Write-Control $publicRejoinWriter @{
        action = 'join_room'
        protocol = 2
        roomId = $created.roomId
        nickname = 'Intruder'
        netId = '999999999'
        modVersion = '1.1.0'
    }
    $publicRejoin = Read-Control $publicRejoinReader
    if ($publicRejoin.ok) {
        throw 'Started room accepted a client without a rejoin credential.'
    }
    if ($publicRejoin.errorCode -ne 'rejoin_denied') {
        throw "Unexpected unauthenticated rejoin error code: $($publicRejoin.errorCode)."
    }
    $publicRejoinTcp.Dispose()

    $rejoinTcp = [Net.Sockets.TcpClient]::new('127.0.0.1', $Port)
    $rejoinReader = [IO.StreamReader]::new($rejoinTcp.GetStream())
    $rejoinWriter = [IO.StreamWriter]::new($rejoinTcp.GetStream())
    $rejoinWriter.NewLine = "`n"
    Write-Control $rejoinWriter @{
        action = 'join_room'
        protocol = 2
        roomId = $created.roomId
        nickname = 'Smoke Client'
        netId = '4242424242'
        modVersion = '1.1.0'
        rejoinToken = $joined.rejoinToken
    }
    $rejoined = Read-Control $rejoinReader
    if (-not $rejoined.ok) {
        throw "Started-run rejoin with a valid credential failed: $($rejoined.error)"
    }
    if ([string]::IsNullOrWhiteSpace($rejoined.rejoinToken) -or
        $rejoined.rejoinToken -eq $joined.rejoinToken) {
        throw 'Rejoin credential was not rotated.'
    }

    $rejoinUdp = [Net.Sockets.UdpClient]::new([Net.IPEndPoint]::new([Net.IPAddress]::Loopback, 0))
    $rejoinToken = Decode-Token $rejoined.clientToken
    $rejoinHeartbeat = Bytes-Type 6 $rejoinToken
    $null = $rejoinUdp.Send($rejoinHeartbeat, $rejoinHeartbeat.Length, '127.0.0.1', $Port)
    Start-Sleep -Milliseconds 100

    $replaceTcp = [Net.Sockets.TcpClient]::new('127.0.0.1', $Port)
    $replaceReader = [IO.StreamReader]::new($replaceTcp.GetStream())
    $replaceWriter = [IO.StreamWriter]::new($replaceTcp.GetStream())
    $replaceWriter.NewLine = "`n"
    Write-Control $replaceWriter @{
        action = 'join_room'
        protocol = 2
        roomId = $created.roomId
        nickname = 'Smoke Client'
        netId = '4242424242'
        modVersion = '1.1.0'
        rejoinToken = $rejoined.rejoinToken
    }
    $replacing = Read-Control $replaceReader
    if (-not $replacing.ok) {
        throw "Replacing an active rejoin session failed: $($replacing.error)"
    }
    $rejoiningEvent = Read-EventUntil $hostReader 'client_rejoining'
    if ($rejoiningEvent.netId -ne '4242424242') {
        throw "Unexpected client_rejoining NetId: $($rejoiningEvent.netId)."
    }
    $rejoinTcp.Dispose()
    $rejoinUdp.Dispose()
    $rejoined = $replacing
    $rejoinTcp = $replaceTcp
    $rejoinReader = $replaceReader
    $rejoinUdp = [Net.Sockets.UdpClient]::new([Net.IPEndPoint]::new([Net.IPAddress]::Loopback, 0))
    $rejoinToken = Decode-Token $rejoined.clientToken
    $rejoinHeartbeat = Bytes-Type 6 $rejoinToken
    $null = $rejoinUdp.Send($rejoinHeartbeat, $rejoinHeartbeat.Length, '127.0.0.1', $Port)
    Start-Sleep -Milliseconds 100

    Write-Control $hostWriter @{ action = 'close_room'; hostToken = $created.hostToken }
    $closed = Read-ControlUntil $hostReader 'close_room'
    if (-not $closed.ok) { throw "Close failed: $($closed.error)" }

    $closeEvent = Receive-ControlEventUntil $rejoinUdp 'room_closed'
    if ($closeEvent.reason -notmatch '房主') {
        throw "Unexpected room-close reason: $($closeEvent.reason)."
    }

    $resumeTcp = [Net.Sockets.TcpClient]::new('127.0.0.1', $Port)
    $resumeReader = [IO.StreamReader]::new($resumeTcp.GetStream())
    $resumeWriter = [IO.StreamWriter]::new($resumeTcp.GetStream())
    $resumeWriter.NewLine = "`n"
    Write-Control $resumeWriter @{
        action = 'resume_client'
        protocol = 2
        clientToken = $rejoined.clientToken
    }
    $resumeRejected = Read-Control $resumeReader
    if ($resumeRejected.ok -or $resumeRejected.error -notmatch '房间已关闭') {
        throw 'Closed client session was not rejected as terminal.'
    }
    $rejoinTcp.Dispose()
    $resumeTcp.Dispose()

    Write-Output 'PASS: protocol-v2 enforcement, room discovery, private started-room recovery, credential rotation, active-session replacement, saved slots, TCP/UDP probe, relay traffic, host-side client removal, pause/resume, UDP room-close fallback, terminal reconnect rejection, and host close succeeded.'
}
finally {
    if ($process -and -not $process.HasExited) {
        $process.Kill($true)
        $process.WaitForExit()
    }
}

