# Shared helpers for the Triada tool scripts.
# ASCII only: Windows PowerShell 5.1 reads a .ps1 without BOM as ANSI.

# Newest release archive version in a folder, compared as version numbers.
function Get-TriadaLatestReleaseVersion([string]$Dir) {
    if (-not (Test-Path -LiteralPath $Dir)) { return '' }
    $latest = Get-ChildItem -LiteralPath $Dir -Filter 'Triada-*.zip' -File |
        Where-Object { $_.Name -match '^Triada-(\d+\.\d+\.\d+)\.zip$' } |
        ForEach-Object { [pscustomobject]@{ Key = [version]$Matches[1]; Text = $Matches[1] } } |
        Sort-Object Key -Descending | Select-Object -First 1
    if ($latest) { return $latest.Text }
    return ''
}

function Get-TriadaMachineDataDir {
    try { return [Environment]::GetEnvironmentVariable('TRIADA_DATA_DIR', 'Machine') } catch { return $null }
}

# The folder set by TRIADA_DATA_DIR (machine first, then this process), or ''.
function Get-TriadaConfiguredDataDir {
    foreach ($value in @((Get-TriadaMachineDataDir), $env:TRIADA_DATA_DIR)) {
        if ($value -and $value.Trim().Length -gt 0) { return $value.Trim() }
    }
    return ''
}

# One rule for every script: the machine variable wins (the service reads that),
# then the process variable, then <app>\data.
function Resolve-TriadaDataDir([string]$AppDir, [string]$Configured = (Get-TriadaConfiguredDataDir)) {
    if ($Configured) { return [IO.Path]::GetFullPath($Configured.Trim()) }
    return [IO.Path]::GetFullPath((Join-Path $AppDir 'data'))
}

# Polls a health URL until it answers ok or the time is out; $null on timeout.
function Wait-TriadaHealth([string]$Url, [int]$Seconds) {
    $until = (Get-Date).AddSeconds($Seconds)
    while ((Get-Date) -lt $until) {
        try {
            $health = Invoke-RestMethod -Uri $Url -TimeoutSec 3
            if ($health.ok) { return $health }
        }
        catch { }
        Start-Sleep -Seconds 2
    }
    return $null
}

# Same rule as the manager: empty means <data>\releases, a relative path starts
# at the application folder (not at the current directory).
function Resolve-TriadaReleasesDir([string]$AppDir, [string]$DataDir, [string]$Configured) {
    if ($Configured -and $Configured.Trim().Length -gt 0) {
        $path = $Configured.Trim().Replace('/', '\')
        if (-not [IO.Path]::IsPathRooted($path)) { $path = Join-Path $AppDir $path }
        return [IO.Path]::GetFullPath($path)
    }
    return [IO.Path]::GetFullPath((Join-Path $DataDir 'releases'))
}

# Compares releases.json with files\: missing files, wrong sizes or checksums,
# and archives that releases.json does not list.
function Test-TriadaCatalog([string]$ReleasesDir) {
    $result = [pscustomobject]@{
        Exists = $false; Latest = ''; Count = 0
        Missing = @(); Mismatched = @(); Orphans = @()
    }
    $catalog = Join-Path $ReleasesDir 'releases.json'
    if (-not (Test-Path -LiteralPath $catalog)) { return $result }
    $result.Exists = $true
    try {
        $feed = [IO.File]::ReadAllText($catalog, [Text.Encoding]::UTF8) | ConvertFrom-Json
    }
    catch {
        $result.Mismatched += 'releases.json'
        return $result
    }

    $files = Join-Path $ReleasesDir 'files'
    $entries = @($feed.releases)
    $result.Count = $entries.Count
    $result.Latest = [string]$feed.latest
    $seen = @()
    foreach ($entry in $entries) {
        $version = [string]$entry.version
        $name = [string]$entry.file
        if (-not $name) { $result.Missing += $version; continue }
        $seen += $name
        $path = Join-Path $files $name
        if (-not (Test-Path -LiteralPath $path)) { $result.Missing += $version; continue }
        $item = Get-Item -LiteralPath $path
        if ($entry.sizeBytes -and [long]$entry.sizeBytes -ne $item.Length) {
            $result.Mismatched += $version
            continue
        }
        if ($entry.sha256) {
            $sha = (Get-FileHash -LiteralPath $path -Algorithm SHA256).Hash.ToUpperInvariant()
            if ($sha -ne ([string]$entry.sha256).ToUpperInvariant()) { $result.Mismatched += $version }
        }
    }

    if (Test-Path -LiteralPath $files) {
        foreach ($item in (Get-ChildItem -LiteralPath $files -Filter 'Triada-*.zip' -File)) {
            if ($seen -notcontains $item.Name) { $result.Orphans += $item.Name }
        }
    }
    return $result
}
