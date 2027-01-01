. (Join-Path $PSScriptRoot 'Combat.ps1')
$before = Start-TestCombat
if ($Scenario -eq 'RejoinQuickSl') { $null = Restore-TestClient $before }
$null = Send-Game client pause
if ($null -ne (Send-Game client state).slTip) { throw 'SL button was added for a guest.' }
$null = Send-Game client pause
if ($Scenario -eq 'QuickSlDisabled') {
    $null = Send-Game host pause
    $state = Wait-Game host 'disabled SL' { param($s) $s.slTip -like '*incompatible*' }
    if ($state.slEnabled) { throw 'Disabled SL remained clickable.' }
    return @{ disabled = $state.slTip }
}
if ($Scenario -eq 'QuickSlCancel') {
    $original = Send-Game host state
    $null = Send-Game client forgetGuestReturn
    $null = Send-Game host pause
    $null = Wait-Game host 'enabled before preflight' { param($s) $s.slEnabled }
    $null = Send-Game host quickSl
    $hostState = Wait-Game host 'canceled SL' { param($s) $s.popup -eq 'NErrorPopup' -and !$s.slCover -and $s.play }
    $guestState = Send-Game client state
    if ($hostState.generation -ne $original.generation -or $guestState.generation -ne $before.generation -or
        !$guestState.play -or $guestState.slCover -or !$guestState.connected -or !$hostState.connected) {
        throw 'Failed preflight disrupted the active combat.'
    }
    return @{ canceled = $true; stillConnected = $true }
}
foreach ($attempt in 1..2) {
    $null = Play-TestCard BODY_SLAM
    $old = @{}
    foreach ($role in $roles) { $old[$role] = Send-Game $role state }
    if ($attempt -eq 1) {
        foreach ($role in $roles) { $null = Send-Game $role endTurn }
        foreach ($role in $roles) {
            $null = Wait-Game $role 'second combat turn' { param($s) $s.play -and $s.turn -gt $before.turn }
        }
    }
    $null = Send-Game host pause
    $null = Wait-Game host 'enabled SL' { param($s) $s.slTip -eq '' }
    $null = Send-Game host quickSl
    foreach ($role in $roles) {
        $after = Wait-Game $role 'reloaded combat' {
            param($s)
            $s.play -and $s.connected -and !$s.slCover -and $s.generation -ne $old[$role].generation
        }
        if ($after.popup -or $after.location -ne $before.location -or $after.turn -ne $before.turn -or
            $after.player -ne $old[$role].player -or $after.peers.Count -ne $roles.Count -or
            ($after.hand -join ',') -ne ($old[$role].hand -join ',')) { throw "Wrong save on $role" }
    }
}
$card = Play-TestCard BODY_SLAM
@{ reloads = 2; card = $card; location = $before.location }
