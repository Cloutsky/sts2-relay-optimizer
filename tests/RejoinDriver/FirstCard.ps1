param([string]$Card)

. (Join-Path $PSScriptRoot 'Combat.ps1')

$before = Start-TestCombat
$restored = Restore-TestClient $before
$arguments = @{}
if ($Card) { $arguments.card = $Card.ToUpperInvariant() }
$sent = Send-Game client play $arguments
$played = Confirm-TestCard $sent
@{ location = $restored.location; turn = $restored.turn; card = $played; privateRejoin = $true }
