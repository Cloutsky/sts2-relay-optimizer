. (Join-Path $PSScriptRoot 'Combat.ps1')

# Both peers leave the large-room setting off. Only expand this test's isolated
# save, making the real guest the last of 16 distinct saved identities.
$guest = (Start-TestCombat).player
foreach ($role in $roles) { Stop-TestProcess $games[$role] }
$path = Join-Path $logs 'host/data/SlayTheSpire2/default/1/modded/profile1/saves/current_run_mp.save'
$save = Get-Content -LiteralPath $path -Raw | ConvertFrom-Json -AsHashtable
if ($save.players.Count -ne 2 -or $save.players[1].net_id.ToString() -ne $guest) {
    throw 'Expected the two original players in the isolated save.'
}
$extra = foreach ($number in 3..16) {
    $copy = $save.players[1].Clone()
    $copy.net_id = 900000000000000000L + $number
    $copy
}
$save.players = @($save.players[0]) + $extra + @($save.players[1])
# Give this fixture its own run identity, independent of the interrupted room.
$save.start_time -= 60
Write-Json $path $save
foreach ($role in $roles) { Restart-TestPeer $role }
foreach ($role in $roles) { $null = Wait-Game $role 'main menu after restart' { param($s) $s.menu } }
$null = Send-Game host loadHost
$rooms = (Invoke-RestMethod -Method Post -Uri "http://127.0.0.1:$port/api/control" `
    -ContentType 'application/json' -Body '{"action":"list_rooms","protocol":4}' -TimeoutSec 5).rooms
$saved = @($rooms | Where-Object { $_.savedSlots.Count -eq 16 })
if ($saved.Count -ne 1 -or $saved[0].maxPlayers -ne 16 -or -not $saved[0].joinable) {
    throw 'The saved lobby did not automatically request 16 relay seats.'
}
$null = Send-Game client join @{ port = $port }
foreach ($role in $roles) {
    $state = Wait-Game $role 'both players in the saved lobby' { param($s) $s.loadedPeers.Count -eq 2 }
    if (-not $state.builtInLargeRoom -or $state.loadedPeers -notcontains $guest -or
        ($state.savedPlayers -join ',') -ne ($save.players.net_id -join ',')) {
        throw "$role lost the expanded lobby or changed the saved roster."
    }
}
@{ savedSeats = 16; onlinePeers = 2; lastSeat = $guest; automaticExpansion = $true }
