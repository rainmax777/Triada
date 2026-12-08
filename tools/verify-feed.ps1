[CmdletBinding()]
param(
    [string]$Path = ''
)

# Validates feed.json from branch releases: versions, order, assets and links.
# Read-only; exits 1 with a list of problems.
$ErrorActionPreference = 'Stop'
# $PSScriptRoot is empty in a param default, so the repo feed is resolved here.
if (-not $Path) { $Path = Join-Path (Split-Path -Parent $PSScriptRoot) 'feed.json' }
$errors = New-Object System.Collections.Generic.List[string]

if (-not (Test-Path -LiteralPath $Path)) { throw "Feed not found: $Path" }
try { $feed = [IO.File]::ReadAllText($Path, [Text.Encoding]::UTF8) | ConvertFrom-Json }
catch { throw "Feed is not valid JSON: $Path ($($_.Exception.Message))" }

if (-not $feed.name) { $errors.Add('name is empty') }
$entries = @($feed.releases)
if ($entries.Count -eq 0) { $errors.Add('releases is empty') }

$versions = @()
foreach ($entry in $entries) {
    $version = [string]$entry.version
    if ($version -notmatch '^\d+\.\d+\.\d+$') { $errors.Add("bad version: '$version'"); continue }
    if ($versions -contains $version) { $errors.Add("duplicate version: $version") }
    $versions += $version

    $file = [string]$entry.file
    if ($file -ne ('Triada-' + $version + '.zip')) { $errors.Add("$version file is '$file'") }
    if ([string]$entry.sha256 -notmatch '^[0-9A-F]{64}$') { $errors.Add("$version sha256 is not uppercase SHA256") }
    if ([long]$entry.sizeBytes -le 0) { $errors.Add("$version sizeBytes is not positive") }
    if ([string]$entry.releasedAt -notmatch '^\d{4}-\d{2}-\d{2}$') { $errors.Add("$version releasedAt is not a date") }
    $expected = '^https://github\.com/.+/releases/download/v' + [regex]::Escape($version) + '/'
    if ([string]$entry.url -notmatch $expected) { $errors.Add("$version url does not point at its GitHub release") }
}

# Newest first, and latest names the first entry.
$sorted = @($versions | Sort-Object { [version]$_ } -Descending)
for ($i = 0; $i -lt $sorted.Count; $i++) {
    if ($sorted[$i] -ne $versions[$i]) { $errors.Add('releases are not newest first'); break }
}
if ($errors.Count -eq 0 -and [string]$feed.latest -ne [string]$sorted[0]) {
    $errors.Add("latest is '$($feed.latest)', newest is '$($sorted[0])'")
}

if ($errors.Count -gt 0) {
    foreach ($message in $errors) { Write-Host ('  feed: ' + $message) }
    Write-Host ('Feed check failed: ' + $Path + ', problems: ' + $errors.Count)
    exit 1
}
Write-Host ('Feed is valid: ' + $Path + ', versions: ' + $versions.Count + ', latest ' + $feed.latest)
exit 0
