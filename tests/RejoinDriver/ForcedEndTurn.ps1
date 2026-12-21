param([string]$Card = 'VOID_FORM')

. (Join-Path $PSScriptRoot 'Combat.ps1')

$before = Start-TestCombat
$owner = $before.player
$played = Play-TestCard $Card
foreach ($peer in @('host', 'client')) {
    $null = Wait-Game $peer 'card owner ended the turn and cannot undo it' {
        param($s)
        $role = $s.combatPlayers | Where-Object id -eq $owner
        $s.turn -eq $before.turn -and $role.ready -and -not $role.canUndo
    }
}
$null = Send-Game host endTurn
$left = Wait-Game host 'next native play phase' { param($s) $s.play -and $s.turn -gt $before.turn }
$right = Wait-Game client 'next native play phase' { param($s) $s.play -and $s.turn -gt $before.turn }
if ($left.turn -ne $right.turn -or $left.location -ne $right.location) {
    throw 'The peers did not advance to the same combat turn after the forced end.'
}
@{
    card = $played; previousTurn = $before.turn; nextTurn = $left.turn; location = $left.location
    forcedEndTurn = $true
}
