$null = Wait-Game host 'host main menu' { param($s) $s.menu }
$null = Send-Game host host
$null = Wait-Game host 'built-in expansion' { param($s) $s.builtInLargeRoom }
$null = Wait-Game client 'client main menu' { param($s) $s.menu }
$null = Send-Game client join @{ port = $port }
$null = Wait-Game client 'incompatible expansion notice' {
    param($s)
    $s.popup -and (-not $s.lobby) -and ($s.popupText -join ' ') -match 'Multiplayer Limit Break'
}
$state = Send-Game host state
$deadline = [Diagnostics.Stopwatch]::StartNew()
do {
    $directory = Invoke-RestMethod -Method Post -Uri "http://127.0.0.1:$port/api/control" `
        -ContentType 'application/json' -Body '{"action":"list_rooms","protocol":4}' -TimeoutSec 5
    if ($directory.rooms[0].playerCount -eq 1) { break }
    Start-Sleep -Milliseconds 75
} while ($deadline.Elapsed.TotalSeconds -lt 4)
if (-not $state.builtInLargeRoom -or $state.lobbyPlayers.Count -ne 1 -or
    $directory.rooms[0].playerCount -ne 1 -or -not $directory.rooms[0].joinable) {
    throw 'The incompatible peer occupied a seat or disrupted the lobby.'
}
@{ incompatibleClientRefused = $true; roomStillJoinable = $true }
