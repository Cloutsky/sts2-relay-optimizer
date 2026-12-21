. (Join-Path $PSScriptRoot 'Combat.ps1')

$before = Start-TestCombat
$restored = Restore-TestClient $before
@{ privateRejoin = $true; location = $restored.location; turn = $restored.turn; hand = $restored.hand }
