[CmdletBinding()]
param(
    [int]$Port = 0,
    [switch]$Verify
)

$ErrorActionPreference = "Stop"

$dir = $PSScriptRoot
$settingsPath = Join-Path $dir "manager.settings.json"
$exe = Join-Path $dir "Triada.Manager.exe"

$settings = $null
if (Test-Path -LiteralPath $settingsPath) {
    $settings = try { [IO.File]::ReadAllText($settingsPath, [Text.Encoding]::UTF8) | ConvertFrom-Json } catch { $null }
}

# -Port only overrides the saved port; token and the enabled flag are the
# manager's business: --releases calls AutoStart(force: true) and creates them.
if ($Port -gt 0) {
    if ($null -eq $settings) { $settings = [PSCustomObject]@{} }
    $settings | Add-Member -NotePropertyName ReleasesPort -NotePropertyValue $Port -Force
    [IO.File]::WriteAllText($settingsPath, ($settings | ConvertTo-Json -Depth 5), (New-Object Text.UTF8Encoding($false)))
}

$releasesPort = [int]$settings.ReleasesPort
if ($releasesPort -le 0) { $releasesPort = 5081 }

# Same data folder rule as the service: machine variable, then process variable,
# then <app>\data. The catalog is <data>\releases unless ReleasesDir is set.
$dataDir = [Environment]::GetEnvironmentVariable("TRIADA_DATA_DIR", "Machine")
if (-not $dataDir) { $dataDir = $env:TRIADA_DATA_DIR }
if (-not $dataDir) { $dataDir = Join-Path $dir "data" }
$dataDir = [IO.Path]::GetFullPath($dataDir)

$releasesDir = [string]$settings.ReleasesDir
if ($releasesDir) {
    $releasesDir = $releasesDir.Trim().Replace("/", "\")
    if (-not [IO.Path]::IsPathRooted($releasesDir)) { $releasesDir = Join-Path $dir $releasesDir }
} else {
    $releasesDir = Join-Path $dataDir "releases"
}
$releasesDir = [IO.Path]::GetFullPath($releasesDir)

Write-Host ("Data folder: " + $dataDir)
Write-Host ("Releases folder: " + $releasesDir)

# -Verify only reads the catalog: every listed file must exist and match its
# size and SHA256. Exit code 1 reports a broken catalog.
if ($Verify) {
    $catalog = Join-Path $releasesDir "releases.json"
    if (-not (Test-Path -LiteralPath $catalog)) { throw "Catalog not found: $catalog" }
    $feed = [IO.File]::ReadAllText($catalog, [Text.Encoding]::UTF8) | ConvertFrom-Json
    $entries = @($feed.releases)
    $problems = 0
    Write-Host ("Versions: " + $entries.Count + ", latest " + $feed.latest)
    foreach ($entry in $entries) {
        $version = [string]$entry.version
        $name = [string]$entry.file
        $path = Join-Path (Join-Path $releasesDir "files") $name
        if (-not $name -or -not (Test-Path -LiteralPath $path)) {
            Write-Host ("  missing file: " + $version + " (" + $name + ")")
            $problems++
            continue
        }
        $item = Get-Item -LiteralPath $path
        if ($entry.sizeBytes -and [long]$entry.sizeBytes -ne $item.Length) {
            Write-Host ("  size differs: " + $version + ", catalog " + $entry.sizeBytes + ", file " + $item.Length)
            $problems++
        }
        if ($entry.sha256) {
            $sha = (Get-FileHash -LiteralPath $path -Algorithm SHA256).Hash.ToUpperInvariant()
            if ($sha -ne ([string]$entry.sha256).ToUpperInvariant()) {
                Write-Host ("  sha256 differs: " + $version)
                $problems++
            }
        }
    }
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

if ($null -ne $health) {
    Write-Host ("Release server: http://127.0.0.1:$releasesPort/releases  latest=$($health.latest)  count=$($health.count)  version=$($health.version)")
} else {
    Write-Warning "Release server did not answer on port ${releasesPort}: $reason"
    exit 1
}
Write-Host "Feed (token required): http://127.0.0.1:$releasesPort/releases/feed.json"
Write-Host "Token: ReleasesToken in $settingsPath"
