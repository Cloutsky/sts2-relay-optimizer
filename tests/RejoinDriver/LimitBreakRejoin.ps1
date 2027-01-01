. (Join-Path $PSScriptRoot 'Combat.ps1')

$null = Start-TestCombat
$lastClient = $clients[-1]
$before = Send-Game $lastClient state
$restored = Restore-TestClient $before -Role $lastClient
$sent = Send-Game $lastClient play
$played = Confirm-TestCard $sent
foreach ($role in $roles) { $null = Send-Game $role endTurn }
foreach ($role in $roles) {
    $null = Wait-Game $role 'all players on the next combat turn' {
        param($s)
        $s.connected -and $s.play -and $s.location -eq $before.location -and
            $s.combatPlayers.Count -eq $roles.Count -and $s.turn -eq ($before.turn + 1)
    }
}
if ($Scenario -eq 'LargeRoomRejoin') {
    $null = Send-Game host console @{ command = 'room RestSite' }
    foreach ($role in $roles) {
        $null = Wait-Game $role 'all campfire characters and local options' {
            param($s)
            $s.restSeats -eq $roles.Count -and $s.restOptions -gt 0
        }
    }
    $report.campfire = $true
    $null = Send-Game host console @{ command = 'room Treasure' }
    foreach ($role in $roles) {
        $null = Wait-Game $role 'treasure room' { param($s) $s.room -eq 'Treasure' -and $null -ne $s.treasureHolders }
        $null = Send-Game $role openChest
    }
    foreach ($role in $roles) {
        $null = Wait-Game $role 'a selectable relic for every seat' {
            param($s)
            ($s.treasureHolders -join ',') -eq (0..($roles.Count - 1) -join ',')
        }
    }
    $report.treasure = $true
}
@{
    players = $roles.Count; restoredPlayer = $restored.player
    firstCardAfterRejoin = $played; nextTurn = $before.turn + 1
}
