. (Join-Path $PSScriptRoot 'LobbyHelpers.ps1')

$null = Open-TestLobby
$null = Send-Game client ready
$null = Send-Game host ready @{ seed = 'RELAYREJOIN' }
foreach ($role in $roles) {
    $map = Wait-Game $role 'map' { param($s) $s.canVote }
    $floor = Send-Game $role seedHistory
}
$point = $map.map | Where-Object type -eq Monster | Select-Object -First 1
foreach ($role in $roles) { $null = Send-Game $role vote @{ col = $point.col; row = $point.row } }
foreach ($role in $roles) { $null = Wait-Game $role 'combat' { param($s) $s.play } }
if ((Send-Game client history).visible) { throw 'Guest opted out but still has the history button' }
$before = Send-Game host history
$report.before = $before
$text = $before.labels -join '|'
if ($before.labels[0] -ne "Floor $floor" -or $text -notmatch 'RelayTest-client' -or
    $text -notmatch 'RelayTest-host' -or $text -notmatch 'Bought Whetstone' -or
    ([regex]::Matches($text, 'Whetstone')).Count -ne 1 -or $text -notmatch 'Upgraded .*\+' -or
    $text -notmatch 'Transformed .*→' -or $text -notmatch 'Picked ' -or
    $text -notmatch 'Chose Share Knowledge' -or $text -notmatch 'Strength Potion') {
    throw "Missing or duplicated decisions: $text"
}
$null = Send-Game client console @{ command = 'gold 321' }
$null = Wait-Game host 'gold action completed' { param($s) $s.play }
$latest = Send-Game host history
$report.latest = $latest
if ($latest.labels[0] -ne "Floor $($floor + 1)" -or ($latest.labels -join '|') -notmatch '321 gold') {
    throw 'New guest decision did not appear above the saved floors'
}
$old = $states.host.generation
$null = Send-Game host pause
$null = Wait-Game host 'SL available' { param($s) $s.slEnabled }
$null = Send-Game host quickSl
$null = Wait-Game host 'reloaded combat' { param($s) $s.generation -ne $old -and $s.play -and !$s.slCover }
$after = Send-Game host history
if (($after.labels -join '|') -ne $text) { throw "Wrong history after reload: $($after.labels)" }
@{ savedHistory = $true; rollback = $true; localSetting = $true }
