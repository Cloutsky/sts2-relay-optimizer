. (Join-Path $PSScriptRoot 'Combat.ps1')

function Wait-TreasureFight($Role, [switch]$Finished) {
    $watch = [Diagnostics.Stopwatch]::StartNew()
    do {
        $view = Send-Game $Role treasureFight @{}
        if ($Finished) {
            if ($view.finished -and !$view.open -and $null -eq $view.countdown -and $view.received) { return $view }
        } elseif ($view.buttons -eq 4 -and $view.countdown -cmatch '^(?:[1-9]|1[0-2])$') { return $view }
        Start-Sleep -Milliseconds 100
    } while ($watch.Elapsed.TotalSeconds -lt $TimeoutSeconds)
    throw "$Role unexpected fight state: $($view | ConvertTo-Json -Compress)"
}

$null = Start-TestCombat
$null = Send-Game host console @{ command = 'room Treasure' }
foreach ($role in $roles) {
    $null = Wait-Game $role 'treasure room' { param($s) $s.room -eq 'Treasure' -and $null -ne $s.treasureHolders }
    $null = Send-Game $role openChest
}
foreach ($role in $roles) {
    $null = Wait-Game $role 'relic choices' { param($s) $s.treasureHolders.Count -eq $roles.Count }
    $null = Send-Game $role pickRelic @{ index = 0 }
}
if ($Scenario -eq 'TreasureFightDisabled') {
    $left = Wait-TreasureFight host -Finished
    $right = Wait-TreasureFight client -Finished
    if (!$left.winner -or $left.winner -ne $right.winner -or
        ($left.rounds -join '/') -ne ($right.rounds -join '/')) {
        throw 'Opting out did not produce one native treasure result.'
    }
    return @{ automatic = $true; winner = $left.winner; rounds = $left.rounds }
}
if ($roles.Count -eq 4) {
    foreach ($role in $roles) {
        $null = Wait-TreasureFight $role
        $move = if ($role -in @('host','client')) { 'Rock' } else { 'Scissors' }
        $null = Send-Game $role treasureFight @{ move = $move }
    }
    $null = Wait-TreasureFight host
    $null = Wait-TreasureFight client
    $null = Send-Game host treasureFight @{ move = 'Random' }
    # Leave the second survivor idle. A tie may require another throw.
    $start = $timer.Elapsed.TotalSeconds
    $expected = $null
    foreach ($role in $roles) {
        $view = Wait-TreasureFight $role -Finished
        $actual = $view.rounds -join '/'
        if ($timer.Elapsed.TotalSeconds - $start -lt 10 -or
            $actual -notmatch '^Rock,Rock,Scissors,Scissors(/(Rock|Paper|Scissors),(Rock|Paper|Scissors),,)+$' -or
            $view.winner -notin @($states.host.player, $states.client.player) -or
            ($expected -and $expected -ne "$actual-$($view.winner)")) {
            throw "Unexpected elimination or timeout on $role : $($view | ConvertTo-Json -Compress)"
        }
        $expected = "$actual-$($view.winner)"
    }
    return $view
}
$null = Wait-TreasureFight host
$null = Send-Game host treasureFight @{ move = 'Rock' }
$before = Send-Game host treasureFight
if ($before.buttons -ne 0 -or $before.countdown -cnotmatch '^(?:[1-9]|1[0-2])$') {
    throw 'The countdown should remain visible after only the host has chosen.'
}
Start-Sleep -Milliseconds 1200
$after = Send-Game host treasureFight
if ($after.countdown -cnotmatch '^(?:[1-9]|1[0-2])$' -or [int]$after.countdown -ge [int]$before.countdown) {
    throw 'The countdown should keep ticking after the local player has chosen.'
}
$null = Wait-TreasureFight client
$null = Send-Game client treasureFight @{ move = 'Rock' }
foreach ($role in $roles) {
    $null = Wait-TreasureFight $role
    $move = if ($role -eq 'host') { 'Paper' } else { 'Scissors' }
    $null = Send-Game $role treasureFight @{ move = $move }
}
foreach ($role in $roles) {
    $view = Wait-TreasureFight $role -Finished
    if ($view.winner -ne $states.client.player -or ($view.players -join ',') -ne "$($states.host.player),$($states.client.player)" -or
        ($view.rounds -join '/') -ne 'Rock,Rock/Paper,Scissors') {
        throw "Unexpected award on $role : $($view | ConvertTo-Json -Compress)"
    }
}
$view
