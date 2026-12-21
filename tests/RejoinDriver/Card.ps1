param([string]$Card)

. (Join-Path $PSScriptRoot 'Combat.ps1')

if (-not $Card) { throw 'Provide -Card <card-id>.' }
$before = Start-TestCombat
$played = Play-TestCard $Card
@{ location = $before.location; turn = $before.turn; card = $played }
