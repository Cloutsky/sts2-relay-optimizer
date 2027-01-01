[CmdletBinding()]
param(
    [ValidateSet('BugFix', 'Feature')]
    [string]$ChangeType,

    [string]$Summary,

    [string]$GameRoot = 'E:\SteamLibrary\steamapps\common\Slay the Spire 2',

    [string]$UploaderRoot = 'E:\SteamLibrary\steamapps\common\Slay the Spire 2\uploader',

    [string]$Repository = 'Cloutsky/sts2-relay-optimizer',

    [string]$SourceBranch = 'codex/automation-release',

    [switch]$DryRun,

    [switch]$SkipTests,

    [switch]$SkipSteamUpload,

    [switch]$SkipGitHubRelease,

    [switch]$NoCommit,

    [switch]$WorkshopMetadataOnly,

    [switch]$ClientCompatibilityChanged,

    [int]$ProtocolVersion = 0,

    [string[]]$IncludeFiles = @(),

    [string[]]$WorkshopNotes = @()
)

$ErrorActionPreference = 'Stop'
$projectRoot = Split-Path -Parent $PSScriptRoot
$utf8NoBom = [Text.UTF8Encoding]::new($false)
$newLine = [Environment]::NewLine

function Require-Value {
    param(
        [string]$Value,
        [string]$Name
    )

    if ([string]::IsNullOrWhiteSpace($Value)) {
        throw "Missing required value: $Name."
    }
}

function Run-Git {
    param(
        [Parameter(Mandatory)]
        [string[]]$Arguments,

        [switch]$AllowFailure
    )

    $output = & git -C $projectRoot -c core.safecrlf=false -c core.quotepath=false @Arguments 2>&1
    $exitCode = $LASTEXITCODE
    if ($exitCode -ne 0 -and -not $AllowFailure) {
        throw "git $($Arguments -join ' ') failed:`n$($output -join $newLine)"
    }
    if ($AllowFailure) {
        return [pscustomobject]@{
            ExitCode = $exitCode
            Output = @($output)
        }
    }
    return @($output)
}

function Get-ChangedFiles {
    param([string]$BaseCommit)

    $files = [Collections.Generic.HashSet[string]]::new([StringComparer]::OrdinalIgnoreCase)
    if (-not [string]::IsNullOrWhiteSpace($BaseCommit)) {
        foreach ($path in @(Run-Git @('diff', '--no-renames', '--name-only', $BaseCommit, '--'))) {
            if (-not [string]::IsNullOrWhiteSpace($path)) {
                $null = $files.Add(($path -replace '\\', '/'))
            }
        }
    }
    foreach ($path in @(Run-Git @('ls-files', '--others', '--exclude-standard'))) {
        if (-not [string]::IsNullOrWhiteSpace($path)) {
            $null = $files.Add(($path -replace '\\', '/'))
        }
    }
    return @($files | Sort-Object)
}

function Commit-ReleaseFiles {
    param(
        [string[]]$Files,
        [string[]]$ArchiveDirectories = @(),
        [string]$Message
    )

    $pending = @(Get-ChangedFiles -BaseCommit 'HEAD' | Where-Object {
        $path = $_
        $path -cin $Files -or @($ArchiveDirectories | Where-Object {
            $path.StartsWith("$_/", [StringComparison]::Ordinal)
        }).Count -gt 0
    })
    if ($pending.Count -eq 0) {
        return
    }

    Run-Git (@('--literal-pathspecs', 'add', '-A', '--') + $pending) | Out-Null
    Run-Git (@('--literal-pathspecs', 'commit', '--only', '-m', $Message, '--') + $pending) | Out-Null
    Write-Output "Committed: $Message"
}

function Increment-SemVer {
    param(
        [string]$Version,
        [string]$Type
    )

    if ($Version -notmatch '^(?<major>\d+)\.(?<minor>\d+)\.(?<patch>\d+)$') {
        throw "Unsupported semantic version: $Version."
    }

    $major = [int]$Matches.major
    $minor = [int]$Matches.minor
    $patch = [int]$Matches.patch
    if ($Type -eq 'Feature') {
        $minor++
        $patch = 0
    } else {
        $patch++
    }
    return "$major.$minor.$patch"
}

function Write-Utf8File {
    param(
        [string]$Path,
        [string]$Content
    )

    [IO.File]::WriteAllText($Path, $Content, $utf8NoBom)
}

function Set-ExactVersion {
    param(
        [string]$Path,
        [string]$Version
    )

    Write-Utf8File -Path $Path -Content $Version
}

function Update-ManifestVersion {
    param(
        [string]$Path,
        [string]$Version
    )

    $text = [IO.File]::ReadAllText($Path)
    if ($text -match ('"version"\s*:\s*"' + [regex]::Escape($Version) + '"')) {
        return
    }
    $updated = [regex]::Replace(
        $text,
        '("version"\s*:\s*")[^"]+(")',
        { param($match) $match.Groups[1].Value + $Version + $match.Groups[2].Value },
        1)
    if ($updated -eq $text) {
        throw "Could not update manifest version in $Path."
    }
    Write-Utf8File -Path $Path -Content $updated
}

function Update-BuildInfo {
    param(
        [string]$Path,
        [string]$ClientVersion,
        [int]$NewProtocolVersion
    )

    $text = [IO.File]::ReadAllText($Path)
    $text = [regex]::Replace(
        $text,
        'ModVersion\s*=\s*"[^"]+"',
        "ModVersion = `"$ClientVersion`"",
        1)
    if ($NewProtocolVersion -gt 0) {
        $text = [regex]::Replace(
            $text,
            'ProtocolVersion\s*=\s*\d+',
            "ProtocolVersion = $NewProtocolVersion",
            1)
    }
    Write-Utf8File -Path $Path -Content $text
}

function Get-WorkshopDescriptionBudget {
    param([string]$Description)

    $limit = 8000
    $usedBytes = [Text.Encoding]::UTF8.GetByteCount($Description)
    $bytesToTrim = [Math]::Max(0, $usedBytes - $limit + 1)
    if ($bytesToTrim -gt 0 -and -not $DryRun) {
        throw "创意工坊说明已用 $usedBytes/$limit 字节。至少精简 $bytesToTrim 字节才能继续发布。请通知用户并确认精简方案。"
    }
    return [pscustomobject]@{
        UsedBytes = $usedBytes
        RemainingBytes = $limit - $usedBytes
        LimitReached = $bytesToTrim -gt 0
        BytesToTrim = $bytesToTrim
    }
}

function Get-WorkshopUpdate {
    param(
        [string]$WorkshopJson,
        [string]$NewVersion,
        [string]$ChangeNote,
        [string[]]$Notes,
        [string]$ServerVersion
    )

    $workshop = Get-Content -LiteralPath $WorkshopJson -Raw | ConvertFrom-Json
    $description = [string]$workshop.description
    $description = $description -replace '(https://github\.com/Cloutsky/sts2-relay-optimizer/releases/tag/server-v)\d+\.\d+\.\d+(?=\])', ('${1}' + $ServerVersion)
    $testingNotice = '[h1]本mod还在测试阶段，欢迎提交反馈[/h1]'
    if ($description -notmatch [regex]::Escape($testingNotice)) {
        $description = $testingNotice + $newLine + $description
    }
    $description = [regex]::Replace(
        $description,
        '(\[b\]版本：)[^\[]+(\[/b\])',
        { param($match) $match.Groups[1].Value + $NewVersion + $match.Groups[2].Value },
        1)
    $description = [regex]::Replace(
        $description,
        '(\[b\]Version:\s*)[^\[]+(\[/b\])',
        { param($match) $match.Groups[1].Value + $NewVersion + $match.Groups[2].Value },
        1,
        [TimeSpan]::FromSeconds(2))
    if (-not $description.Contains("[b]版本：$NewVersion[/b]") -or
        $description -notmatch ('\[b\]Version:\s*' + [regex]::Escape($NewVersion) + '\[/b\]')) {
        throw "Could not update bilingual workshop description version in $WorkshopJson."
    }

    $items = @($Notes -split '\r?\n' | ForEach-Object {
        ($_.Trim() -replace '^\d+[.、](?!\d)\s*', '').TrimEnd('。')
    } | Where-Object { $_ })
    if ($items.Count -eq 0) {
        throw 'Workshop notes must contain at least one change.'
    }
    $lines = for ($i = 0; $i -lt $items.Count; $i++) {
        if ($items.Count -eq 1) { $items[$i] } else { "$($i + 1).$($items[$i])" }
    }
    $date = [TimeZoneInfo]::ConvertTimeBySystemTimeZoneId([DateTimeOffset]::UtcNow, 'China Standard Time')
    $stamp = $date.ToString('yy.M.d', [Globalization.CultureInfo]::InvariantCulture)
    $lf = [string][char]10
    $entry = "[b]$NewVersion $stamp[/b]" + $lf + ($lines -join $lf)
    $heading = '[h2]更新记录[/h2]'
    if (-not $description.Contains($heading)) {
        $description = $description.TrimEnd() + $lf + $lf + '[hr][/hr]' + $lf + $heading
    }
    $boundary = $description.LastIndexOf($heading, [StringComparison]::Ordinal) + $heading.Length
    $history = $description.Substring($boundary)
    # A retry may already have written this version. Only replace its own paragraph.
    $sameVersion = '(?m)^\[b\]' + [regex]::Escape($NewVersion) + ' [\d.-]+\[/b\](?:\r?\n(?!\[b\])[^\r\n]+)*'
    $history = ($history -replace $sameVersion, '').TrimStart([char[]]"`r`n")
    $workshop.description = $description.Substring(0, $boundary) + $lf + $lf + $entry
    if ($history.Length -gt 0) {
        $workshop.description += $lf + $lf + $history
    }
    $workshop.changeNote = "$NewVersion $ChangeNote"

    return [pscustomobject]@{
        Metadata = $workshop
        Entry = $entry
        Budget = Get-WorkshopDescriptionBudget -Description $workshop.description
    }
}

function Update-SimpleCurrentVersionText {
    param(
        [string]$Path,
        [string]$Pattern,
        [string]$Replacement
    )

    if (-not (Test-Path -LiteralPath $Path)) {
        return
    }
    $text = [IO.File]::ReadAllText($Path)
    $updated = [regex]::Replace($text, $Pattern, $Replacement)
    if ($updated -ne $text) {
        Write-Utf8File -Path $Path -Content $updated
    }
}

function Add-ChangelogEntry {
    param(
        [string]$Path,
        [string]$Title,
        [string]$TypeLabel,
        [string]$SummaryText,
        [string]$ModVersionText,
        [string]$ServerVersionText,
        [string]$Channels
    )

    $existing = [IO.File]::ReadAllText($Path)
    if ($existing -match "(?m)^##\s+" + [regex]::Escape($Title) + "\s*$") {
        throw "CHANGELOG already contains a $Title entry."
    }
    $entry = @(
        "## $Title - $((Get-Date).ToString('yyyy-MM-dd'))",
        '',
        "- 类型：$TypeLabel",
        "- 模组：$ModVersionText",
        "- 服务器：$ServerVersionText",
        "- 发布渠道：$Channels",
        '',
        $SummaryText,
        '',
        ''
    ) -join $newLine

    $firstSection = [regex]::Match($existing, '(?m)^##\s+')
    if (-not $firstSection.Success) {
        $updated = $existing.TrimEnd() + $newLine + $newLine + $entry
    } else {
        $updated = $existing.Insert($firstSection.Index, $entry)
    }
    Write-Utf8File -Path $Path -Content $updated
}

function Replace-DirectoryContent {
    param(
        [string]$Source,
        [string]$Target,
        [string]$RequiredParent
    )

    if (-not (Test-Path -LiteralPath $Source)) {
        throw "Source directory not found: $Source"
    }
    $resolvedTarget = [IO.Path]::GetFullPath($Target)
    $resolvedParent = [IO.Path]::GetFullPath($RequiredParent).TrimEnd('\') + '\'
    if (-not $resolvedTarget.StartsWith($resolvedParent, [StringComparison]::OrdinalIgnoreCase)) {
        throw "Refusing to replace a directory outside $resolvedParent`: $resolvedTarget"
    }
    if (Test-Path -LiteralPath $resolvedTarget) {
        Remove-Item -LiteralPath $resolvedTarget -Recurse -Force
    }
    Copy-Item -LiteralPath $Source -Destination $resolvedTarget -Recurse
}

function New-Sha256Sums {
    param(
        [string]$Root,
        [string]$OutputPath
    )

    $lines = foreach ($file in Get-ChildItem -LiteralPath $Root -File -Recurse | Sort-Object FullName) {
        $relative = [IO.Path]::GetRelativePath($Root, $file.FullName) -replace '\\', '/'
        $hash = (Get-FileHash -LiteralPath $file.FullName -Algorithm SHA256).Hash
        "$hash *$relative"
    }
    Write-Utf8File -Path $OutputPath -Content (($lines -join $newLine) + $newLine)
}

function New-WorkshopArchive {
    param(
        [string]$WorkshopRoot,
        [string]$Version
    )

    $releaseRoot = Join-Path $projectRoot "releases\workshop-$Version"
    if (Test-Path -LiteralPath $releaseRoot) {
        throw "Release archive already exists: $releaseRoot"
    }
    New-Item -ItemType Directory -Path $releaseRoot -Force | Out-Null
    Copy-Item -LiteralPath $WorkshopRoot -Destination $releaseRoot -Recurse
    New-Sha256Sums -Root $releaseRoot -OutputPath (Join-Path $releaseRoot 'SHA256SUMS.txt')
    return $releaseRoot
}

function New-ServerArchive {
    param(
        [string]$ServerVersion
    )

    $releaseRoot = Join-Path $projectRoot "releases\server-v$ServerVersion"
    if (Test-Path -LiteralPath $releaseRoot) {
        throw "Release archive already exists: $releaseRoot"
    }
    New-Item -ItemType Directory -Path $releaseRoot -Force | Out-Null
    $windowsZip = Join-Path $projectRoot "dist\sts2_relay_server-windows-x64-$ServerVersion.zip"
    $linuxZip = Join-Path $projectRoot "dist\sts2_relay_server-linux-x64-$ServerVersion.zip"
    foreach ($zip in @($windowsZip, $linuxZip)) {
        if (-not (Test-Path -LiteralPath $zip)) {
            throw "Expected server archive not found: $zip"
        }
        Copy-Item -LiteralPath $zip -Destination $releaseRoot
    }
    New-Sha256Sums -Root $releaseRoot -OutputPath (Join-Path $releaseRoot 'SHA256SUMS.txt')
    return $releaseRoot
}

function Get-GitHubCredential {
    if (-not [string]::IsNullOrWhiteSpace($env:GH_TOKEN)) {
        return $env:GH_TOKEN
    }
    if (-not [string]::IsNullOrWhiteSpace($env:GITHUB_TOKEN)) {
        return $env:GITHUB_TOKEN
    }
    if (Get-Command gh -ErrorAction SilentlyContinue) {
        $token = (& gh auth token 2>$null | Select-Object -First 1)
        if (-not [string]::IsNullOrWhiteSpace($token)) {
            return $token.Trim()
        }
    }

    $savedPrompt = $env:GIT_TERMINAL_PROMPT
    $env:GIT_TERMINAL_PROMPT = '0'
    try {
        $credentialText = "protocol=https`nhost=github.com`n`n" | git credential fill 2>$null
    } finally {
        $env:GIT_TERMINAL_PROMPT = $savedPrompt
    }
    $credential = @{}
    foreach ($line in @($credentialText)) {
        if ($line -match '^([^=]+)=(.*)$') {
            $credential[$matches[1]] = $matches[2]
        }
    }
    if ([string]::IsNullOrWhiteSpace($credential['password'])) {
        throw 'No GitHub credential found. Set GH_TOKEN/GITHUB_TOKEN or sign in with Git Credential Manager.'
    }
    return [string]$credential['password']
}

function Invoke-GitHubApi {
    param(
        [string]$Token,
        [string]$Method,
        [string]$Uri,
        [object]$Body
    )

    $headers = @{
        'Accept' = 'application/vnd.github+json'
        'Authorization' = "Bearer $Token"
        'User-Agent' = 'sts2-relay-release-automation'
        'X-GitHub-Api-Version' = '2022-11-28'
    }
    $parameters = @{
        Headers = $headers
        Method = $Method
        Uri = $Uri
    }
    if ($null -ne $Body) {
        $parameters.ContentType = 'application/json'
        $parameters.Body = ($Body | ConvertTo-Json -Depth 20 -Compress)
    }
    return Invoke-RestMethod @parameters
}

function Publish-GitHubServerRelease {
    param(
        [string]$Token,
        [string]$ServerVersion,
        [string]$ReleaseNotes,
        [string]$ArchiveRoot,
        [string]$Tag
    )

    $headers = @{
        'Accept' = 'application/vnd.github+json'
        'Authorization' = "Bearer $Token"
        'User-Agent' = 'sts2-relay-release-automation'
        'X-GitHub-Api-Version' = '2022-11-28'
    }
    $repoUri = "https://api.github.com/repos/$Repository"
    $existing = Invoke-WebRequest -Headers $headers -Method Get -Uri "$repoUri/releases/tags/$Tag" -SkipHttpErrorCheck
    if ($existing.StatusCode -eq 200) {
        throw "GitHub Release tag already exists: $Tag"
    }
    if ($existing.StatusCode -ne 404) {
        throw "GitHub Release lookup failed with HTTP $($existing.StatusCode)."
    }

    $commitSha = (Run-Git @('rev-parse', 'HEAD') | Select-Object -First 1).Trim()
    $created = Invoke-GitHubApi -Token $Token -Method Post -Uri "$repoUri/releases" -Body @{
        tag_name = $Tag
        target_commitish = $commitSha
        name = "STS2 Relay Optimizer server v$ServerVersion"
        body = $ReleaseNotes
        draft = $true
        prerelease = $false
    }

    try {
        foreach ($asset in Get-ChildItem -LiteralPath $ArchiveRoot -File -Filter '*.zip') {
            $uploadUri = "https://uploads.github.com/repos/$Repository/releases/$($created.id)/assets?name=$([Uri]::EscapeDataString($asset.Name))"
            $null = Invoke-RestMethod `
                -Headers $headers `
                -Method Post `
                -Uri $uploadUri `
                -ContentType 'application/zip' `
                -InFile $asset.FullName
        }
        return Invoke-GitHubApi -Token $Token -Method Patch -Uri "$repoUri/releases/$($created.id)" -Body @{
            draft = $false
        }
    } catch {
        try {
            $null = Invoke-GitHubApi -Token $Token -Method Delete -Uri "$repoUri/releases/$($created.id)" -Body $null
        } catch {
        }
        throw
    }
}

Require-Value -Value $ChangeType -Name 'ChangeType'
Require-Value -Value $Summary -Name 'Summary'
if ($WorkshopNotes.Count -eq 0) {
    $WorkshopNotes = @($Summary)
}
$Summary = ($Summary -replace '\s+', ' ').Trim()

$manifestPath = Join-Path $projectRoot 'sts2_relay_optimizer.json'
$clientVersionPath = Join-Path $projectRoot 'VERSION'
$serverVersionPath = Join-Path $projectRoot 'SERVER_VERSION'
$changelogPath = Join-Path $projectRoot 'CHANGELOG.md'
$workshopRoot = Join-Path $UploaderRoot 'sts2_relay_optimizer'
$workshopJson = Join-Path $workshopRoot 'workshop.json'
$workshopContent = Join-Path $workshopRoot 'content'
$builder = Join-Path $projectRoot 'scripts\build.ps1'
$uploader = Join-Path $UploaderRoot 'ModUploader.exe'

if (-not (Test-Path -LiteralPath (Join-Path $projectRoot '.git'))) {
    throw "Not a Git repository: $projectRoot"
}
foreach ($path in @($manifestPath, $clientVersionPath, $changelogPath, $workshopJson, $builder)) {
    if (-not (Test-Path -LiteralPath $path)) {
        throw "Required project file not found: $path"
    }
}
$pendingFiles = @(Get-ChangedFiles -BaseCommit 'HEAD')
$includeFiles = @($IncludeFiles | ForEach-Object { ($_ -replace '\\', '/') -replace '^\./', '' })
foreach ($file in $includeFiles) {
    if ($file -cnotin $pendingFiles) {
        throw "IncludeFiles entries must be changed repository-relative file paths: $file"
    }
}

if ($WorkshopMetadataOnly) {
    $releaseVersion = (Get-Content -LiteralPath $clientVersionPath -Raw).Trim()
    $workshop = Get-Content -LiteralPath $workshopJson -Raw | ConvertFrom-Json
    $description = [string]$workshop.description
    if ($description -notmatch [regex]::Escape($releaseVersion)) {
        throw "Workshop description does not contain version $releaseVersion."
    }
    if ($description -notmatch [regex]::Escape(
            'https://github.com/Cloutsky/sts2-relay-optimizer')) {
        throw 'Workshop description does not contain the project GitHub URL.'
    }

    $archiveRoot = Join-Path $projectRoot "releases\workshop-$releaseVersion"
    $archiveWorkshopJson = Join-Path $archiveRoot 'sts2_relay_optimizer\workshop.json'
    $metadataFiles = @(
        "releases/workshop-$releaseVersion/sts2_relay_optimizer/workshop.json"
        "releases/workshop-$releaseVersion/SHA256SUMS.txt"
    )
    $metadataConflicts = @($pendingFiles | Where-Object {
        $_ -cin $metadataFiles -and $_ -cnotin $includeFiles
    })
    $metadataPlan = [pscustomobject]@{
        Action = 'Republish workshop metadata'
        Version = $releaseVersion
        WorkshopDescription = Get-WorkshopDescriptionBudget -Description $description
        Summary = $Summary
        Steam = 'upload'
        Archive = $archiveRoot
        CommitFiles = @($metadataFiles + $includeFiles | Sort-Object -Unique)
        GeneratedFileConflicts = $metadataConflicts
        ExcludedChanges = @($pendingFiles | Where-Object { $_ -cnotin ($metadataFiles + $includeFiles) })
        SourcePush = $SourceBranch
        GitHubRelease = 'skipped'
    }
    if ($DryRun) {
        $metadataPlan | ConvertTo-Json
        return
    }

    if ($metadataConflicts.Count -gt 0) {
        throw "Workshop archive files have pending edits. Include them explicitly with -IncludeFiles or move the edits out of those files: $($metadataConflicts -join ', ')"
    }

    if (-not (Test-Path -LiteralPath $uploader)) {
        throw "ModUploader not found: $uploader"
    }
    if (-not (Test-Path -LiteralPath $archiveWorkshopJson)) {
        throw "Workshop archive not found: $archiveWorkshopJson"
    }
    $gameAssembly = Join-Path $GameRoot 'data_sts2_windows_x86_64\sts2.dll'
    if (-not (Test-Path -LiteralPath $gameAssembly)) {
        throw "Game assembly not found: $gameAssembly"
    }
    $running = Get-Process SlayTheSpire2 -ErrorAction SilentlyContinue |
        Where-Object {
            $_.Path -and $_.Path.StartsWith(
                [IO.Path]::GetFullPath($GameRoot),
                [StringComparison]::OrdinalIgnoreCase)
        }
    if ($running) {
        throw 'Slay the Spire 2 is running. Fully close the game before releasing.'
    }

    Write-Output "Republishing Steam Workshop metadata for $releaseVersion..."
    Push-Location $UploaderRoot
    try {
        & .\ModUploader.exe upload -w '.\sts2_relay_optimizer'
        if ($LASTEXITCODE -ne 0) {
            throw "ModUploader failed with exit code $LASTEXITCODE."
        }
    } finally {
        Pop-Location
    }

    Copy-Item `
        -LiteralPath $workshopJson `
        -Destination $archiveWorkshopJson `
        -Force
    New-Sha256Sums `
        -Root $archiveRoot `
        -OutputPath (Join-Path $archiveRoot 'SHA256SUMS.txt')
    Write-Output "Updated workshop archive: $archiveRoot"

    if (-not $NoCommit) {
        Commit-ReleaseFiles -Files $metadataPlan.CommitFiles -Message "docs: 更新 $releaseVersion 创意工坊说明"
    }

    $remoteUrl = "https://github.com/$Repository.git"
    Write-Output "Pushing metadata update to $SourceBranch..."
    $savedPrompt = $env:GIT_TERMINAL_PROMPT
    $env:GIT_TERMINAL_PROMPT = '0'
    try {
        Run-Git @(
            '-c', 'credential.interactive=never',
            'push', $remoteUrl,
            "HEAD:refs/heads/$SourceBranch"
        ) | Write-Output
    } finally {
        $env:GIT_TERMINAL_PROMPT = $savedPrompt
    }

    Write-Output $metadataPlan
    Write-Output 'PASS: workshop metadata update completed.'
    return
}

$baseCommitResult = Run-Git @('log', '-1', '--format=%H', '--', 'VERSION') -AllowFailure
$baseCommit = if ($baseCommitResult.ExitCode -eq 0) {
    ($baseCommitResult.Output | Select-Object -First 1).Trim()
} else {
    ''
}
$changedFiles = Get-ChangedFiles -BaseCommit $baseCommit
$modFiles = @($changedFiles | Where-Object {
    $_ -eq 'sts2_relay_optimizer.json' -or
    $_ -eq 'CLIENT_VERSION' -or
    $_ -eq 'mod/Sts2RelayOptimizer.csproj' -or
    $_ -like 'mod/*'
})
$serverFiles = @($changedFiles | Where-Object {
    $_ -like 'server/*' -or
    $_ -like 'scripts/server/*'
})
$modChanged = $modFiles.Count -gt 0
$serverChanged = $serverFiles.Count -gt 0

if (-not $modChanged -and -not $serverChanged) {
    throw "No mod or server changes were found since the last VERSION change ($baseCommit)."
}
if ($ClientCompatibilityChanged -and -not $modChanged) {
    throw 'ClientCompatibilityChanged requires a mod change.'
}
if ($ProtocolVersion -lt 0) {
    throw 'ProtocolVersion cannot be negative.'
}

$workingClientVersion = (Get-Content -LiteralPath $clientVersionPath -Raw).Trim()
$workingServerVersion = if (Test-Path -LiteralPath $serverVersionPath) {
    (Get-Content -LiteralPath $serverVersionPath -Raw).Trim()
} else {
    '1.1.0'
}
$oldClientVersion = $workingClientVersion
$oldServerVersion = $workingServerVersion
if (-not [string]::IsNullOrWhiteSpace($baseCommit)) {
    $baseClientResult = Run-Git @(
        'show',
        "$baseCommit`:VERSION"
    ) -AllowFailure
    if ($baseClientResult.ExitCode -eq 0) {
        $candidate = ($baseClientResult.Output | Select-Object -First 1).Trim()
        if (-not [string]::IsNullOrWhiteSpace($candidate)) {
            $oldClientVersion = $candidate
        }
    }
    $baseServerResult = Run-Git @(
        'show',
        "$baseCommit`:SERVER_VERSION"
    ) -AllowFailure
    if ($baseServerResult.ExitCode -eq 0) {
        $candidate = ($baseServerResult.Output | Select-Object -First 1).Trim()
        if (-not [string]::IsNullOrWhiteSpace($candidate)) {
            $oldServerVersion = $candidate
        }
    }
}

$newClientVersion = if ($modChanged) {
    if ($workingClientVersion -ne $oldClientVersion) {
        if ([version]$workingClientVersion -le [version]$oldClientVersion) {
            throw "VERSION ($workingClientVersion) must be greater than the last released version ($oldClientVersion)."
        }
        $workingClientVersion
    } else {
        Increment-SemVer $workingClientVersion $ChangeType
    }
} else {
    $oldClientVersion
}
$newServerVersion = if ($serverChanged) {
    if ($workingServerVersion -ne $oldServerVersion) {
        if ([version]$workingServerVersion -le [version]$oldServerVersion) {
            throw "SERVER_VERSION ($workingServerVersion) must be greater than the last released version ($oldServerVersion)."
        }
        $workingServerVersion
    } else {
        Increment-SemVer $workingServerVersion $ChangeType
    }
} else {
    $oldServerVersion
}
$typeLabel = if ($ChangeType -eq 'Feature') { '新增功能' } else { '缺陷修复' }

$modVersionText = if ($modChanged) { "``$oldClientVersion`` -> ``$newClientVersion``" } else { "``$oldClientVersion``（未改变）" }
$serverVersionText = if ($serverChanged) { "``$oldServerVersion`` -> ``$newServerVersion``" } else { "``$oldServerVersion``（未改变）" }
$channels = @()
if ($modChanged) { $channels += 'Steam 创意工坊' }
if ($serverChanged -and -not $SkipGitHubRelease) { $channels += "GitHub Release server-v$newServerVersion" }
if ($channels.Count -eq 0) { $channels += '仅本地归档' }

$generatedFiles = @('CHANGELOG.md', 'README.md', 'docs/VERSIONING.md', 'releases/README.md')
$archiveDirectories = @()
$workshopUpdate = $null
if ($modChanged) {
    $workshopUpdate = Get-WorkshopUpdate -WorkshopJson $workshopJson -NewVersion $newClientVersion `
        -ChangeNote $Summary -Notes $WorkshopNotes -ServerVersion $newServerVersion
    $generatedFiles += @('VERSION', 'sts2_relay_optimizer.json')
    $archiveDirectories += "releases/workshop-$newClientVersion"
    if ($ClientCompatibilityChanged) { $generatedFiles += 'CLIENT_VERSION' }
    if ($ClientCompatibilityChanged -or $ProtocolVersion -gt 0) {
        $generatedFiles += 'mod/src/RelayBuildInfo.cs'
    }
}
if ($serverChanged) {
    $generatedFiles += 'SERVER_VERSION'
    $archiveDirectories += "releases/server-v$newServerVersion"
}
if (-not (Test-Path -LiteralPath $serverVersionPath)) {
    $generatedFiles += 'SERVER_VERSION'
}
$releaseFiles = @($modFiles + $serverFiles + $includeFiles + $generatedFiles | Sort-Object -Unique)
$generatedConflicts = @($pendingFiles | Where-Object {
    $_ -cin $generatedFiles -and
    $_ -cnotin ($modFiles + $serverFiles + $includeFiles + @('VERSION', 'SERVER_VERSION'))
})

$plan = [pscustomobject]@{
    ChangeType = $ChangeType
    Summary = $Summary
    ChangedFiles = @($modFiles + $serverFiles + $includeFiles | Sort-Object -Unique)
    CommitFiles = $releaseFiles
    ArchiveDirectories = $archiveDirectories
    GeneratedFileConflicts = $generatedConflicts
    ExcludedChanges = @($pendingFiles | Where-Object { $_ -cnotin $releaseFiles })
    ModChanged = $modChanged
    ClientVersion = "$oldClientVersion -> $newClientVersion"
    WorkshopEntry = $workshopUpdate.Entry
    WorkshopDescription = $workshopUpdate.Budget
    ServerChanged = $serverChanged
    ServerVersion = "$oldServerVersion -> $newServerVersion"
    Steam = if ($modChanged) { if ($SkipSteamUpload) { 'workshop content only' } else { 'workshop upload' } } else { 'skipped' }
    GitHubRelease = if ($serverChanged -and -not $SkipGitHubRelease) { "server-v$newServerVersion" } else { 'skipped' }
}

if ($DryRun) {
    $plan | ConvertTo-Json -Depth 10
    return
}

if ($generatedConflicts.Count -gt 0) {
    throw "Release output files have pending edits. Include them explicitly with -IncludeFiles or move the edits out of those files: $($generatedConflicts -join ', ')"
}
foreach ($archive in $archiveDirectories) {
    if (Test-Path -LiteralPath (Join-Path $projectRoot $archive)) {
        throw "Release archive already exists: $archive"
    }
}

if ($modChanged -and -not $SkipSteamUpload) {
    $gameAssembly = Join-Path $GameRoot 'data_sts2_windows_x86_64\sts2.dll'
    if (-not (Test-Path -LiteralPath $gameAssembly)) {
        throw "Game assembly not found: $gameAssembly"
    }
    if (-not (Test-Path -LiteralPath $uploader)) {
        throw "ModUploader not found: $uploader"
    }
    $running = Get-Process SlayTheSpire2 -ErrorAction SilentlyContinue |
        Where-Object {
            $_.Path -and $_.Path.StartsWith(
                [IO.Path]::GetFullPath($GameRoot),
                [StringComparison]::OrdinalIgnoreCase)
        }
    if ($running) {
        throw 'Slay the Spire 2 is running. Fully close the game before releasing.'
    }
}
if ($serverChanged -and -not $SkipGitHubRelease) {
    $null = Get-GitHubCredential
}

if ($modChanged) {
    Set-ExactVersion -Path $clientVersionPath -Version $newClientVersion
    Update-ManifestVersion -Path $manifestPath -Version $newClientVersion
    if ($ClientCompatibilityChanged) {
        Set-ExactVersion -Path (Join-Path $projectRoot 'CLIENT_VERSION') -Version $newClientVersion
        Update-BuildInfo `
            -Path (Join-Path $projectRoot 'mod\src\RelayBuildInfo.cs') `
            -ClientVersion $newClientVersion `
            -NewProtocolVersion $ProtocolVersion
    } elseif ($ProtocolVersion -gt 0) {
        Update-BuildInfo `
            -Path (Join-Path $projectRoot 'mod\src\RelayBuildInfo.cs') `
            -ClientVersion (Get-Content -LiteralPath (Join-Path $projectRoot 'CLIENT_VERSION') -Raw).Trim() `
            -NewProtocolVersion $ProtocolVersion
    }
    $json = $workshopUpdate.Metadata | ConvertTo-Json -Depth 20
    Write-Utf8File -Path $workshopJson -Content ($json + $newLine)
}
if ($serverChanged -or -not (Test-Path -LiteralPath $serverVersionPath)) {
    Set-ExactVersion -Path $serverVersionPath -Version $newServerVersion
}

Add-ChangelogEntry `
    -Path $changelogPath `
    -Title $(if ($modChanged) { $newClientVersion } elseif ($serverChanged) { "server-v$newServerVersion" } else { $newClientVersion }) `
    -TypeLabel $typeLabel `
    -SummaryText $Summary `
    -ModVersionText $modVersionText `
    -ServerVersionText $serverVersionText `
    -Channels ($channels -join '、')

Update-SimpleCurrentVersionText `
    -Path (Join-Path $projectRoot 'README.md') `
    -Pattern ('(Steam 创意工坊终版：`)' + [regex]::Escape($oldClientVersion) + '(`)') `
    -Replacement ('${1}' + $newClientVersion + '${2}')
Update-SimpleCurrentVersionText `
    -Path (Join-Path $projectRoot 'README.md') `
    -Pattern '(- 当前发布版本：`)[^`]+(`)' `
    -Replacement ('${1}' + $newClientVersion + '${2}')
Update-SimpleCurrentVersionText `
    -Path $changelogPath `
    -Pattern 'releases/workshop-\d+\.\d+\.\d+/' `
    -Replacement ('releases/workshop-' + $newClientVersion + '/')
Update-SimpleCurrentVersionText `
    -Path (Join-Path $projectRoot 'docs\VERSIONING.md') `
    -Pattern '(已发布基线为 Steam 创意工坊 `)[^`]+(`)' `
    -Replacement ('${1}' + $newClientVersion + '${2}')
Update-SimpleCurrentVersionText `
    -Path (Join-Path $projectRoot 'docs\VERSIONING.md') `
    -Pattern '(当前源码工作区版本为 `)[^`]+(`)' `
    -Replacement ('${1}' + $newClientVersion + '${2}')
Update-SimpleCurrentVersionText `
    -Path (Join-Path $projectRoot 'docs\VERSIONING.md') `
    -Pattern '(创意工坊发布包版本为 `)[^`]+(`)' `
    -Replacement ('${1}' + $newClientVersion + '${2}')
Update-SimpleCurrentVersionText `
    -Path (Join-Path $projectRoot 'docs\VERSIONING.md') `
    -Pattern '(\| 创意工坊发布包 \| `)[^`]+(` \|) [^|]+\|' `
    -Replacement ('${1}' + $newClientVersion + '${2} Steam 创意工坊发布版 |')
Update-SimpleCurrentVersionText `
    -Path (Join-Path $projectRoot 'docs\VERSIONING.md') `
    -Pattern ('(当前项目终版为 Steam 创意工坊 `)' + [regex]::Escape($oldClientVersion) + '(`)') `
    -Replacement ('${1}' + $newClientVersion + '${2}')
if ($serverChanged) {
    Update-SimpleCurrentVersionText `
        -Path (Join-Path $projectRoot 'README.md') `
        -Pattern '(- 当前服务器版本：`)[^`]+(`)' `
        -Replacement ('${1}' + $newServerVersion + '${2}')
    Update-SimpleCurrentVersionText `
        -Path (Join-Path $projectRoot 'README.md') `
        -Pattern '(GitHub 服务器发布版：`v)[^`]+(`)' `
        -Replacement ('${1}' + $newServerVersion + '${2}')
    Update-SimpleCurrentVersionText `
        -Path (Join-Path $projectRoot 'README.md') `
        -Pattern ([regex]::Escape("server-v$oldServerVersion")) `
        -Replacement ("server-v$newServerVersion")
    Update-SimpleCurrentVersionText `
        -Path (Join-Path $projectRoot 'README.md') `
        -Pattern ([regex]::Escape("x64-$oldServerVersion.zip")) `
        -Replacement ("x64-$newServerVersion.zip")
    Update-SimpleCurrentVersionText `
        -Path (Join-Path $projectRoot 'README.md') `
        -Pattern ([regex]::Escape("releases/server-v$oldServerVersion")) `
        -Replacement ("releases/server-v$newServerVersion")
    Update-SimpleCurrentVersionText `
        -Path (Join-Path $projectRoot 'docs\VERSIONING.md') `
        -Pattern '(\| 中转服务器 \| `)[^`]+(` \|) [^|]+\|' `
        -Replacement ('${1}' + $newServerVersion + '${2} GitHub 公开发布版 |')
}

$assetIndex = Join-Path $projectRoot 'releases/README.md'
if ($modChanged) {
    Update-SimpleCurrentVersionText $assetIndex '(?m)^- Steam 创意工坊 `[^\r\n]+' (
        "- Steam 创意工坊 ``$newClientVersion`` 的[工作区](workshop-$newClientVersion/)与 [SHA-256 校验清单](workshop-$newClientVersion/SHA256SUMS.txt)。")
}
if ($serverChanged) {
    Update-SimpleCurrentVersionText $assetIndex '(?m)^- 服务器 `[^\r\n]+' (
        "- 服务器 ``$newServerVersion`` 的[压缩包与校验清单](server-v$newServerVersion/)。")
}

Write-Output "Preparing release: client $oldClientVersion -> $newClientVersion; server $oldServerVersion -> $newServerVersion"
Write-Output "Running build..."
& $builder -GameRoot $GameRoot
if ($LASTEXITCODE -ne 0) {
    throw 'Build failed.'
}

if (-not $SkipTests) {
    Write-Output 'Running patch probe...'
    & dotnet run --project (Join-Path $projectRoot 'tests\PatchProbe\PatchProbe.csproj') -- `
        (Join-Path $GameRoot 'data_sts2_windows_x86_64') `
        (Join-Path $projectRoot 'dist\sts2_relay_optimizer')
    if ($LASTEXITCODE -ne 0) {
        throw 'Patch probe failed.'
    }

    Write-Output 'Running server smoke test...'
    & (Join-Path $projectRoot 'tests\RelaySmoke.ps1') -Port 39231
    if ($LASTEXITCODE -ne 0) {
        throw 'Server smoke test failed.'
    }
}

$workshopArchive = $null
$serverArchive = $null
if ($modChanged) {
    Write-Output 'Synchronizing Steam Workshop content...'
    Replace-DirectoryContent `
        -Source (Join-Path $projectRoot 'dist\sts2_relay_optimizer') `
        -Target $workshopContent `
        -RequiredParent $workshopRoot

    if (-not $SkipSteamUpload) {
        Write-Output 'Uploading Steam Workshop update...'
        Push-Location $UploaderRoot
        try {
            & .\ModUploader.exe upload -w '.\sts2_relay_optimizer'
            if ($LASTEXITCODE -ne 0) {
                throw "ModUploader failed with exit code $LASTEXITCODE."
            }
        } finally {
            Pop-Location
        }
    }
    $workshopArchive = New-WorkshopArchive -WorkshopRoot $workshopRoot -Version $newClientVersion
    Write-Output "Workshop archive: $workshopArchive"
}

if ($serverChanged) {
    $serverArchive = New-ServerArchive -ServerVersion $newServerVersion
    Write-Output "Server archive: $serverArchive"
}

if (-not $NoCommit) {
    $commitPrefix = if ($ChangeType -eq 'Feature') { 'feat' } else { 'fix' }
    $commitMessage = "${commitPrefix}: $Summary"
    Commit-ReleaseFiles -Files $plan.CommitFiles -ArchiveDirectories $plan.ArchiveDirectories -Message $commitMessage
}

if ($serverChanged -and -not $SkipGitHubRelease) {
    $token = Get-GitHubCredential
    $remoteUrl = "https://github.com/$Repository.git"
    $remoteNames = @(Run-Git @('remote'))
    if ($remoteNames -contains 'origin') {
        $originUrl = (Run-Git @('remote', 'get-url', 'origin') | Select-Object -First 1).Trim()
        if ($originUrl -ne $remoteUrl) {
            Write-Output "Using explicit GitHub URL because origin points to $originUrl"
        }
    }

    Write-Output "Pushing release source to $SourceBranch..."
    $savedPrompt = $env:GIT_TERMINAL_PROMPT
    $env:GIT_TERMINAL_PROMPT = '0'
    try {
        Run-Git @(
            '-c', 'credential.interactive=never',
            'push', $remoteUrl,
            "HEAD:refs/heads/$SourceBranch"
        ) | Write-Output
    } finally {
        $env:GIT_TERMINAL_PROMPT = $savedPrompt
    }

    $hashes = Get-Content -LiteralPath (Join-Path $serverArchive 'SHA256SUMS.txt') -Raw
    $releaseNotes = @(
        "服务器版本：$newServerVersion",
        '',
        $Summary,
        '',
        '发布文件：',
        '',
        '```text',
        $hashes.TrimEnd(),
        '```',
        '',
        "服务器源码提交：``$(Run-Git @('rev-parse', 'HEAD') | Select-Object -First 1)``",
        "源码分支：``$SourceBranch``"
    ) -join $newLine

    Write-Output "Creating GitHub Release server-v$newServerVersion..."
    $release = Publish-GitHubServerRelease `
        -Token $token `
        -ServerVersion $newServerVersion `
        -ReleaseNotes $releaseNotes `
        -ArchiveRoot $serverArchive `
        -Tag "server-v$newServerVersion"
    Write-Output "GitHub Release: $($release.html_url)"
}

Write-Output $plan
Write-Output 'PASS: release update completed.'
