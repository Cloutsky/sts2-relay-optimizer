param([switch]$UseReturnMenu)

. (Join-Path $PSScriptRoot 'Combat.ps1')

function Move-FourPlayerTestToNextTurn($Before) {
    foreach ($role in $roles) { $null = Send-Game $role endTurn }
    foreach ($role in $roles) {
        $null = Wait-Game $role 'same next combat turn' {
            param($s)
            $s.connected -and $s.play -and $s.location -eq $Before.location -and $s.turn -eq ($Before.turn + 1)
        }
    }
    $states.client2
}

$firstTurn = Start-TestCombat
$before = Move-FourPlayerTestToNextTurn $firstTurn
$stayingOnline = @('host', 'client', 'client3')
$restored = Restore-TestClient $before -Role client2 -UseReturnMenu:$UseReturnMenu -WhileOffline {
    $sent = Send-Game client3 play @{ card = 'DEFEND_IRONCLAD' }
    $report.offlineCard = Confirm-TestCard $sent -Peers $stayingOnline
    foreach ($role in $stayingOnline) {
        $state = Send-Game $role state
        if (-not $state.connected -or $state.location -ne $before.location -or $state.turn -ne $before.turn) {
            throw "$role left the shared fight while client2 was offline."
        }
    }
}
$sent = Send-Game client2 play
$played = Confirm-TestCard $sent
$next = Move-FourPlayerTestToNextTurn $restored
@{
    returnMenu = [bool]$UseReturnMenu; players = $roles.Count; restoredPlayer = $restored.player; location = $restored.location
    rejoinedTurn = $restored.turn; firstCardAfterRejoin = $played; nextTurn = $next.turn
}
