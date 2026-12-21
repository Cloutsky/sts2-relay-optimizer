. (Join-Path $PSScriptRoot 'LobbyHelpers.ps1')

$lobby = Open-TestLobby
$guest = $lobby.client.lobbyPlayer
$null = Send-Game client ready
$null = Wait-Game client 'ready and waiting panel' {
    param($s)
    $s.waiting -and ($s.lobbyPlayers | Where-Object id -eq $guest).ready
}
$null = Wait-Game host 'guest readiness propagated' {
    param($s)
    ($s.lobbyPlayers | Where-Object id -eq $guest).ready
}
$null = Send-Game client ready @{ value = $false }
$clientState = Wait-Game client 'ready canceled and waiting panel hidden' {
    param($s)
    $s.lobby -and -not $s.waiting -and ($s.lobbyPlayers | Where-Object id -eq $guest).ready -eq $false
}
$hostState = Wait-Game host 'guest cancellation propagated' {
    param($s)
    $s.lobby -and ($s.lobbyPlayers | Where-Object id -eq $guest).ready -eq $false
}
@{
    stage = 'character-selection'; readyAndCancel = $true; players = $hostState.lobbyPlayers
    relayControls = @{ host = $hostState.relayLobbyTools; client = $clientState.relayLobbyTools }
}
