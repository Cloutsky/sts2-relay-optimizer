function Open-TestLobby {
    $null = Wait-Game host 'main menu' { param($s) $s.menu }
    $null = Send-Game host host
    if ($Scenario -in @('LargeRoomQuickSl', 'LargeRoomRejoin', 'LimitBreakRejoin')) {
        $directory = Invoke-RestMethod -Method Post -Uri "http://127.0.0.1:$port/api/control" `
            -ContentType 'application/json' -Body '{"action":"list_rooms","protocol":4}' -TimeoutSec 5
        if ($directory.rooms.Count -ne 1 -or $directory.rooms[0].maxPlayers -ne 16) {
            throw 'Expected a 16-seat relay lobby. Check the selected expansion mode and the relay version.'
        }
    }
    foreach ($role in $clients) {
        $null = Wait-Game $role 'main menu' { param($s) $s.menu }
        $null = Send-Game $role join @{ port = $port }
        if ($Scenario -in @('LargeRoomQuickSl', 'LargeRoomRejoin', 'LimitBreakRejoin')) {
            $slot = [array]::IndexOf($roles, $role)
            $null = Wait-Game $role "lobby slot $slot" {
                param($s)
                @($s.lobbyPlayers | Where-Object { $_.id -eq $s.lobbyPlayer -and $_.slot -eq $slot }).Count -eq 1
            }
        }
    }
    $lobby = @{}
    foreach ($role in $roles) {
        $lobby[$role] = Wait-Game $role 'all players in character selection' {
            param($s)
            $s.lobbyPlayers.Count -eq $roles.Count
        }
    }
    if ($Scenario -in @('LargeRoomQuickSl', 'LargeRoomRejoin')) {
        $report.rosterRoundTrip = Send-Game host checkRoster
    }
    $ids = @($roles | ForEach-Object { $lobby[$_].lobbyPlayer } | Sort-Object -Unique)
    if ($ids.Count -ne $roles.Count) { throw 'Test players do not have distinct lobby identities.' }
    foreach ($role in $roles) {
        if ($lobby[$role].builtInLargeRoom -ne ($Scenario -in @('LargeRoomQuickSl', 'LargeRoomRejoin'))) {
            throw "$role used an unexpected lobby codec in $Scenario."
        }
        if ($Scenario -in @('LargeRoomQuickSl', 'LargeRoomRejoin') -and
            (Compare-Object (0..($roles.Count - 1)) $lobby[$role].lobbyPlayers.slot)) {
            throw "$role received an incomplete or duplicated seat list."
        }
        if (Compare-Object $ids $lobby[$role].lobbyPlayers.id) {
            throw "$role did not see the same seats in character selection."
        }
    }
    $lobby
}
