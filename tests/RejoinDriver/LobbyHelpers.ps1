function Open-TestLobby {
    $null = Wait-Game host 'main menu' { param($s) $s.menu }
    $null = Send-Game host host
    $null = Wait-Game client 'main menu' { param($s) $s.menu }
    $null = Send-Game client join @{ port = $port }
    $client = Wait-Game client 'two players in character selection' { param($s) $s.lobbyPlayers.Count -eq 2 }
    $hostState = Wait-Game host 'same two players in character selection' {
        param($s)
        $s.lobbyPlayers.Count -eq 2 -and $client.lobbyPlayer -in $s.lobbyPlayers.id -and
            $s.lobbyPlayer -in $client.lobbyPlayers.id -and $s.lobbyPlayer -ne $client.lobbyPlayer
    }
    @{ host = $hostState; client = $client }
}
