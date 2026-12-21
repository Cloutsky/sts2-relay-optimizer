. (Join-Path $PSScriptRoot 'Combat.ps1')

$before = Start-TestCombat
$restored = Restore-TestClient $before
$null = Send-Game host endTurn
$null = Send-Game client endTurn
$left = Wait-Game host 'next native play phase' { param($s) $s.play -and $s.turn -gt $restored.turn }
$right = Wait-Game client 'next native play phase' { param($s) $s.play -and $s.turn -gt $restored.turn }
if ($left.turn -ne $right.turn -or $left.location -ne $right.location) {
    throw 'The peers did not advance to the same combat turn.'
}
@{ location = $left.location; previousTurn = $restored.turn; nextTurn = $left.turn; privateRejoin = $true }
