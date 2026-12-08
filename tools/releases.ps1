[CmdletBinding()]
param(
    [switch]$Verify
)

$ErrorActionPreference = "Stop"

$dir = $PSScriptRoot
$settingsPath = Join-Path $dir "manager.settings.json"
$exe = Join-Path $dir "Triada.Manager.exe"
. (Join-Path $dir "lib\triada.ps1")

# Read-only: the port, the token and the enabled flag belong to the manager
# (--releases calls AutoStart(force: true) and creates the token when it is empty).
$settings = $null
if (Test-Path -LiteralPath $settingsPath) {
    $settings = try { [IO.File]::ReadAllText($settingsPath, [Text.Encoding]::UTF8) | ConvertFrom-Json } catch { $null }
}

$releasesPort = [int]$settings.ReleasesPort
if ($releasesPort -le 0) { $releasesPort = 5081 }

# Same data folder and catalog rules as the service.
$dataDir = Resolve-TriadaDataDir $dir
$releasesDir = Resolve-TriadaReleasesDir $dir $dataDir ([string]$settings.ReleasesDir)

Write-Host ("Data folder: " + $dataDir)
Write-Host ("Releases folder: " + $releasesDir)

# -Verify only reads the catalog: every listed file must exist and match its
# size and SHA256. Exit code 1 reports a broken catalog.
if ($Verify) {
    $check = Test-TriadaCatalog $releasesDir
    if (-not $check.Exists) { throw "Catalog not found: " + (Join-Path $releasesDir "releases.json") }
    Write-Host ("Versions: " + $check.Count + ", latest " + $check.Latest)
    foreach ($version in $check.Missing) { Write-Host ("  missing file: " + $version) }
    foreach ($version in $check.Mismatched) { Write-Host ("  size or sha256 differs: " + $version) }
    foreach ($name in $check.Orphans) { Write-Host ("  archive not in releases.json: " + $name) }
    $problems = $check.Missing.Count + $check.Mismatched.Count
    if ($problems -gt 0) {
        Write-Host ("Catalog check failed, problems: " + $problems)
        exit 1
    }
    Write-Host "Catalog check: ok"
    exit 0
}

if (-not (Test-Path -LiteralPath $exe)) { throw "Triada.Manager.exe not found: $exe" }

$healthUrl = "http://127.0.0.1:$releasesPort/releases/health"
$health = $null
$reason = $null
try { $health = Invoke-RestMethod -Uri $healthUrl -TimeoutSec 3 } catch { $reason = $_.Exception.Message }

# A second instance would hang on the taken port: start only when health is silent.
if ($null -eq $health) {
    Start-Process -FilePath $exe -ArgumentList "--releases" -WorkingDirectory $dir -WindowStyle Hidden
    Start-Sleep -Seconds 2
    try { $health = Invoke-RestMethod -Uri $healthUrl -TimeoutSec 5 } catch { $reason = $_.Exception.Message }
}

if ($null -eq $health) {
    Write-Warning "Release server did not answer on port ${releasesPort}: $reason"
    exit 1
}

Write-Host ("Release server: http://127.0.0.1:$releasesPort/releases  latest=$($health.latest)  count=$($health.count)  version=$($health.version)")
Write-Host "Feed (token required): http://127.0.0.1:$releasesPort/releases/feed.json"
Write-Host "Token: ReleasesToken in $settingsPath"
