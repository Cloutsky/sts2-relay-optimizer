. (Join-Path $PSScriptRoot 'LobbyHelpers.ps1')

function Start-TestCombat([string]$Seed = 'RELAYREJOIN') {
    $null = Open-TestLobby
    $null = Send-Game client ready
    $null = Send-Game host ready @{ seed = $Seed }

    $map = Wait-Game host 'travel available' { param($s) $s.canVote }
    $null = Wait-Game client 'travel available' { param($s) $s.canVote }
    $point = $map.map | Where-Object type -eq Monster | Select-Object -First 1
    if (-not $point) { throw 'The first map has no reachable combat.' }
    $vote = @{ col = $point.col; row = $point.row }
    $null = Send-Game host vote $vote
    $null = Send-Game client vote $vote
    $left = Wait-Game host 'native combat play phase' { param($s) $s.play }
    $right = Wait-Game client 'native combat play phase' { param($s) $s.play }
    if (-not $left.location -or $left.location -ne $right.location -or $left.turn -ne $right.turn -or
        $left.player -eq $right.player -or $right.player -notin $left.peers) {
        throw 'Host and client did not enter the same networked combat.'
    }
    $report.combatSeconds = [math]::Round($timer.Elapsed.TotalSeconds, 1)
    return $right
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

function Confirm-TestCard($Sent) {
    $cardId = $Sent.Card
    $left = Wait-Game host "native card $cardId completed" {
        param($s)
        $s.lastCard.Card -eq $cardId -and $s.lastCard.Peer -eq $Sent.Peer -and $s.lastCard.Index -eq $Sent.Index
    }
    $right = Wait-Game client "native card $cardId completed" {
        param($s)
        $s.lastCard.Card -eq $cardId -and $s.lastCard.Peer -eq $Sent.Peer -and $s.lastCard.Index -eq $Sent.Index
    }
    if ($null -eq $left.lastCard.ChecksumId -or $null -eq $left.lastCard.Checksum -or
        $left.lastCard.ChecksumId -ne $right.lastCard.ChecksumId -or
        $left.lastCard.Checksum -ne $right.lastCard.Checksum -or
        $left.lastCard.Target -ne $Sent.Target -or $right.lastCard.Target -ne $Sent.Target) {
        throw "Native $cardId card action differs between the peers."
    }
    return $left.lastCard
}

function Restore-TestClient($Before) {
    $previousAccepts = (Send-Game host state).hostRecoveryCount
    Restart-TestPeer client
    $null = Wait-Game host 'client disconnected' { param($s) $Before.player -notin $s.peers }
    $null = Wait-Game client 'restarted main menu' { param($s) $s.menu }
    $joined = Send-Game client join @{ port = $port; rejoin = $true }
    if (-not $joined.privateRoom) { throw 'Client did not discover a private rejoin room.' }
    $left = Wait-Game host 'relay accepted the recovered client' {
        param($s)
        $s.hostRecoveryCount -gt $previousAccepts -and $s.hostAccepted -eq $Before.player
    }
    $right = Wait-Game client 'restored native play phase' { param($s) $s.restoredCardIds -and $s.play }
    if ($right.player -ne $Before.player -or $right.location -ne $Before.location -or
        $left.location -ne $right.location -or $right.turn -ne $Before.turn -or $left.turn -ne $right.turn -or
        ($Before.hand -join ',') -ne ($right.hand -join ',')) {
        throw 'Restored client identity, room, turn or hand differs from the original combat.'
    }
    $report.rejoinSeconds = [math]::Round($timer.Elapsed.TotalSeconds - $report.combatSeconds, 1)
    return $right
}
