. (Join-Path $PSScriptRoot 'LobbyHelpers.ps1')

$lobby = Open-TestLobby
@{ stage = 'character-selection'; players = $lobby.host.lobbyPlayers }
