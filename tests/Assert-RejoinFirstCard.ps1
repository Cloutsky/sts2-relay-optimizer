[CmdletBinding()]
param(
    [Parameter(Mandatory)]
    [string]$HostLog,
    [Parameter(Mandatory)]
    [string]$ClientLog
)

$ErrorActionPreference = 'Stop'

# These markers come from the v0.115.0 verbose game logs and the relay mod.
function Find-Marker([string]$Log, [string]$Pattern, [string]$Description, [switch]$Last) {
    $options = [Text.RegularExpressions.RegexOptions]::Multiline
    if ($Last) { $options = $options -bor [Text.RegularExpressions.RegexOptions]::RightToLeft }
    $match = [regex]::Match($Log, $Pattern, $options)
    if (-not $match.Success) { throw "Missing log evidence: $Description" }
    return $match
}

$hostText = Get-Content -LiteralPath $HostLog -Raw -Encoding utf8
$clientText = Get-Content -LiteralPath $ClientLog -Raw -Encoding utf8
$failure = 'State divergence|Could not map ID|must be added to a CombatState|turn loop died'
foreach ($log in @($hostText, $clientText)) {
    if ($log -match $failure) { throw "Recovery failure in log: $($Matches[0])" }
}

$ready = Find-Marker $hostText '玩家 (\d+) 已恢复并通过对局校验' 'host accepted Ready' -Last
$peer = $ready.Groups[1].Value
$restored = Find-Marker $clientText "已返回进行中的联机对局：玩家 $peer，" 'client restored the accepted peer' -Last
$null = Find-Marker ($clientText.Substring(0, $restored.Index)) '恢复战斗卡牌编号' 'client restored combat card IDs'
$afterReady = $hostText.Substring($ready.Index + $ready.Length)
$afterRestore = $clientText.Substring($restored.Index + $restored.Length)

$request = Find-Marker $afterReady "Received request enqueue action for action NetPlayCardAction \(NetCombatCard (\d+)\) target: ([^\r\n]+?) \($peer\)" 'first native card request received for the rejoined peer'
$cardId = $request.Groups[1].Value
$target = [regex]::Escape($request.Groups[2].Value)
$accepted = Find-Marker $afterRestore "ActionEnqueuedMessage PlayerID: $peer Action: NetPlayCardAction \(NetCombatCard $cardId\) target: $target " 'client received the same card and target'

$hostAction = $afterReady.Substring($request.Index + $request.Length)
$clientAction = $afterRestore.Substring($accepted.Index + $accepted.Length)
$card = Find-Marker $hostAction "Executing action: PlayCardAction card: CARD\.([^\s]+) \([^\r\n]+?\) index: $cardId targetid: $target\s*$" 'host resolved the native card action'
$model = [regex]::Escape($card.Groups[1].Value)
$actionPattern = "PlayCardAction card: CARD\.$model \([^\r\n]+?\) index: $cardId targetid: $target"

$checksumIds = foreach ($log in @($hostAction, $clientAction)) {
    if ($log -match "$actionPattern finished execution, but was in state Canceled") {
        throw "Rejoined peer's first card was canceled (card ID $cardId)."
    }
    $played = Find-Marker $log "Player $peer playing card $model\b" 'rejoined peer played the resolved card'
    $completion = $log.Substring($played.Index + $played.Length)
    $checksum = Find-Marker $completion "Generating checksum for context: finished action execution $actionPattern action: $actionPattern id: (\d+)" 'checksum generated for the completed card action'
    $checksum.Groups[1].Value
}
if ($checksumIds[0] -ne $checksumIds[1]) {
    throw "First-card checksum sequence differs between host and client: $($checksumIds -join ', ')."
}

Write-Output "PASS: peer $peer played $($card.Groups[1].Value) (card ID $cardId) on both clients; checksum sequence $($checksumIds[0])."
