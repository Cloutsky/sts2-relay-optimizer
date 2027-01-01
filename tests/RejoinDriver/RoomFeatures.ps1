. (Join-Path $PSScriptRoot 'LobbyHelpers.ps1')

$null = Wait-Game host 'main menu' { param($s) $s.menu }
$null = Wait-Game client 'main menu' { param($s) $s.menu }
$cases = Send-Game host roomFeatures
$layout = Send-Game client settings @{ expected = $true; change = $false }
Restart-TestPeer client
$null = Wait-Game client 'main menu after changing settings' { param($s) $s.menu }
$null = Send-Game client settings @{ expected = $false }
$null = Open-TestLobby
foreach ($role in $roles) {
    $null = Wait-Game $role 'lobby tools' { param($s) $s.relayLobbyTools }
    $buttons = Send-Game $role lobbyButtons
    if ($buttons.mods -ne ($role -eq 'host') -or $buttons.remind -ne ($role -eq 'host')) {
        throw "Lobby options did not stay local on $role"
    }
}
$shared = Send-Game host sharedModLists
@{ simulatedSteamCases = $cases; savedSettings = $layout; localButtons = $true; modListPrivacy = $shared }
