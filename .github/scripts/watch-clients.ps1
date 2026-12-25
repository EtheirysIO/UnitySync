<#
  Checks every new PlayerSync, Lightless, Snowcloak and Sphene release (stable and testing) against what UnitySync needs from
  it. Reads each client's Dalamud repo feed, and for each version not in .github/client-versions.json, downloads the
  zip, runs tools/ClientCheck on it and writes a markdown report. Nothing from a client is ever run: ClientCheck reads
  its DLLs as metadata only.

  Writes the reports to -OutDir (one .md per new version, named "<Client> <version> ok|broken|error.md") and updates
  client-versions.json. Exit code 0 even when a client is broken: the workflow turns reports into issues.

  -Recheck: check the current versions even if already checked, and leave client-versions.json alone (after changing
  ClientRequirements). Exit code 1 then if any client is broken or couldn't be checked.
#>
param(
    [Parameter(Mandatory)] [string] $Checker,
    [Parameter(Mandatory)] [string] $OutDir,
    [string] $State = '.github/client-versions.json',
    [string] $Dalamud = $env:DALAMUD_HOME,
    [switch] $Recheck
)
$ErrorActionPreference = 'Stop'

$clients = @(
    @{ Kind = 'PlayerSync'; Name = 'MareSempiterne'; Feed = 'https://playersync.io/download/plugin/repo.json' }
    @{ Kind = 'Lightless'; Name = 'LightlessSync'; Feed = 'https://repo.lightless-sync.org/' }
    @{ Kind = 'Snowcloak'; Name = 'Snowcloak'; Feed = 'https://git.snowcloak-sync.com/Eauldane/ElfShelf/raw/branch/main/repo.json' }
    @{ Kind = 'Sphene'; Name = 'Sphene'; Feed = 'https://raw.githubusercontent.com/SpheneDev/repo/main/plogonmaster.json' }
)

$checked = @{}
if (Test-Path $State) {
    (Get-Content $State -Raw | ConvertFrom-Json).PSObject.Properties | ForEach-Object { $checked[$_.Name] = $_.Value }
}
New-Item -ItemType Directory -Force $OutDir | Out-Null
$failures = 0
$work = Join-Path ([IO.Path]::GetTempPath()) "client-watch-$([guid]::NewGuid().ToString('N'))"

foreach ($c in $clients) {
    try {
        # Assigned first: Invoke-RestMethod passes a JSON array down the pipeline as one item.
        $feed = Invoke-RestMethod -Uri $c.Feed -TimeoutSec 60 -MaximumRetryCount 3 -RetryIntervalSec 15
        # A feed saved with a byte-order mark (Sphene's) comes back as text, not parsed.
        if ($feed -is [string]) { $feed = $feed.TrimStart([char]0xFEFF) | ConvertFrom-Json }
        $entry = @($feed) | Where-Object { $_.InternalName -eq $c.Name } | Select-Object -First 1
    }
    catch {
        Write-Warning "$($c.Kind): feed unreadable: $($_.Exception.Message)"
        continue
    }
    if (-not $entry) {
        Write-Warning "$($c.Kind): not in its feed"
        continue
    }

    $builds = [ordered]@{ "$($entry.AssemblyVersion)" = $entry.DownloadLinkInstall }
    # A testing build only when it's newer than stable: feeds keep listing old ones (Sphene's, with a dead link).
    if ($entry.TestingAssemblyVersion -and $entry.DownloadLinkTesting -and
        [version]"$($entry.TestingAssemblyVersion)" -gt [version]"$($entry.AssemblyVersion)") {
        $builds["$($entry.TestingAssemblyVersion)"] = $entry.DownloadLinkTesting
    }

    foreach ($version in $builds.Keys) {
        $key = "$($c.Kind) $version"
        if ($checked.ContainsKey($key) -and -not $Recheck) { continue }
        $channel = if ($version -eq "$($entry.AssemblyVersion)") { 'stable' } else { 'testing' }
        Write-Host "Checking $key ($channel)"

        $dir = Join-Path $work ($key -replace ' ', '-')
        $zip = "$dir.zip"
        $result = 'error'
        try {
            New-Item -ItemType Directory -Force $dir | Out-Null
            Invoke-WebRequest -Uri $builds[$version] -OutFile $zip -TimeoutSec 300 -MaximumRetryCount 3 -RetryIntervalSec 15
            Expand-Archive -Path $zip -DestinationPath $dir -Force
            $main = Get-ChildItem $dir -Recurse -Filter "$($c.Name).dll" | Select-Object -First 1
            if (-not $main) { throw "$($c.Name).dll isn't in the zip" }
            $report = & $Checker $c.Kind $main.DirectoryName $Dalamud 2>&1 | Out-String
            $result = switch ($LASTEXITCODE) { 0 { 'ok' } 1 { 'broken' } default { 'error' } }
        }
        catch {
            $report = "**$key**: couldn't check it: $($_.Exception.Message)"
        }
        $body = "$($report.Trim())`n`nChannel: $channel. Download: $($builds[$version])`n"
        Set-Content -Path (Join-Path $OutDir "$key $result.md") -Value $body -Encoding utf8
        Write-Host $body
        # A download or inspection error is tried again tomorrow; a finished check isn't.
        if ($result -ne 'error') { $checked[$key] = $result }
        if ($result -ne 'ok') { $failures++ }
    }
}

if ($Recheck) {
    Remove-Item $work -Recurse -Force -ErrorAction SilentlyContinue
    exit ([int]($failures -gt 0))
}

$sorted = [ordered]@{}
$checked.Keys | Sort-Object | ForEach-Object { $sorted[$_] = $checked[$_] }
($sorted | ConvertTo-Json) + "`n" | Set-Content -Path $State -Encoding utf8 -NoNewline
Remove-Item $work -Recurse -Force -ErrorAction SilentlyContinue
# Explicit: otherwise the step exits with the last checker's code, 1 when that client was broken.
exit 0
