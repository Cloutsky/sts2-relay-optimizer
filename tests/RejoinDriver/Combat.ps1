. (Join-Path $PSScriptRoot 'LobbyHelpers.ps1')

function Start-TestCombat([string]$Seed = 'RELAYREJOIN') {
    $null = Open-TestLobby
    foreach ($role in $clients) { $null = Send-Game $role ready }
    $null = Send-Game host ready @{ seed = $Seed }

    $map = Wait-Game host 'travel available' { param($s) $s.canVote }
    foreach ($role in $clients) { $null = Wait-Game $role 'travel available' { param($s) $s.canVote } }
    $point = $map.map | Where-Object type -eq Monster | Select-Object -First 1
    if (-not $point) { throw 'The first map has no reachable combat.' }
    $vote = @{ col = $point.col; row = $point.row }
    foreach ($role in $roles) { $null = Send-Game $role vote $vote }
    $left = Wait-Game host 'native combat play phase' { param($s) $s.play }
    foreach ($role in $clients) {
        $right = Wait-Game $role 'native combat play phase' { param($s) $s.play }
        if (-not $left.location -or $left.location -ne $right.location -or $left.turn -ne $right.turn -or
            $left.player -eq $right.player -or $right.player -notin $left.peers -or
            $right.combatPlayers.Count -ne $roles.Count) {
            throw "Host and $role did not enter the same networked combat."
        }
    }
    $report.combatSeconds = [math]::Round($timer.Elapsed.TotalSeconds, 1)
    return $states.client
}

function Play-TestCard([string]$Card, [ValidateSet('host','client')][string]$Role = 'client') {
    if ($Card -notmatch '^[a-zA-Z0-9_]+$') { throw 'Provide a native card ID.' }
    $cardId = $Card.ToUpperInvariant()
    $before = Send-Game $Role state
    $owner = $before.player
    $existing = @(Send-Game $Role hand @{ card = $cardId })
    $null = Send-Game $Role console @{ command = "card $cardId" }
    foreach ($peer in @('host', 'client')) {
        $null = Wait-Game $peer "console card $cardId added to the hand" {
            param($s)
            $hand = ($s.combatPlayers | Where-Object id -eq $owner).hand
            $s.play -and @($hand | Where-Object { $_ -eq $cardId }).Count -gt $existing.Count
        }
    }
    $added = @(Send-Game $Role hand @{ card = $cardId } | Where-Object { $_ -notin $existing })
    if ($added.Count -ne 1) { throw "Expected one new native card ID for $cardId." }
    $sent = Send-Game $Role play @{ card = $cardId; index = $added[0] }
    Confirm-TestCard $sent
}

function Confirm-TestCard($Sent, [string[]]$Peers = $roles) {
    $cardId = $Sent.Card
    $expected = $null
    foreach ($peer in $Peers) {
        $state = Wait-Game $peer "native card $cardId completed" {
            param($s)
            $s.lastCard.Card -eq $cardId -and $s.lastCard.Peer -eq $Sent.Peer -and $s.lastCard.Index -eq $Sent.Index
        }
        $actual = $state.lastCard
        if ($null -eq $expected) { $expected = $actual }
        if ($null -eq $actual.ChecksumId -or $null -eq $actual.Checksum -or
            $expected.ChecksumId -ne $actual.ChecksumId -or $expected.Checksum -ne $actual.Checksum -or
            $actual.Target -ne $Sent.Target) {
            throw "Native $cardId card action differs on $peer."
        }
    }
    return $expected
}

function Restore-TestClient($Before, [string]$Role = 'client', [scriptblock]$WhileOffline, [switch]$UseReturnMenu) {
    $previousAccepts = (Send-Game host state).hostRecoveryCount
    if ($UseReturnMenu) { $null = Send-Game $Role abortDataSocket }
    else { Restart-TestPeer $Role }
    $null = Wait-Game host 'client disconnected' { param($s) $Before.player -notin $s.peers }
    if ($WhileOffline) { & $WhileOffline | Out-Null }
    $null = Wait-Game $Role 'main menu after disconnect' { param($s) $s.menu -and -not $s.connected }
    if ($UseReturnMenu) {
        $null = Send-Game $Role return
    } else {
        $joined = Send-Game $Role join @{ port = $port; rejoin = $true }
        if (-not $joined.privateRoom) { throw 'Client did not discover a private rejoin room.' }
    }
    try {
        $left = Wait-Game host 'relay accepted the recovered client' {
            param($s)
            $s.hostRecoveryCount -gt $previousAccepts -and $s.hostAccepted -eq $Before.player
        }
    } catch {
        if ($UseReturnMenu) { $null = Send-Game $Role state }
        throw
    }
    $right = Wait-Game $Role 'restored native play phase' { param($s) $s.restoredCardIds -and $s.play }
    if ($right.player -ne $Before.player -or $right.location -ne $Before.location -or
        $left.location -ne $right.location -or $right.turn -ne $Before.turn -or $left.turn -ne $right.turn -or
        ($Before.hand -join ',') -ne ($right.hand -join ',')) {
        throw 'Restored client identity, room, turn or hand differs from the original combat.'
    }
    $report.rejoinSeconds = [math]::Round($timer.Elapsed.TotalSeconds - $report.combatSeconds, 1)
    return $right
}
