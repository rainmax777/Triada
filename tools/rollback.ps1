[CmdletBinding()]
param(
    [Parameter(Mandatory = $true, Position = 0)]
    [ValidatePattern("^\d+\.\d+\.\d+$")]
    [string]$Version,

    [string]$Repo = "rainmax777/Triada",
    [string]$Branch = "releases",
    [string]$HealthUrl = "http://127.0.0.1:5081/releases/health",
    [string]$CatalogDir = "",
    [switch]$SkipGitHub,
    [switch]$SkipHealth,
    [int]$WaitSeconds = 20
)

# Rollback of published releases to an older version: removes newer versions
# from the local catalog and from feed.json on GitHub, then sets "latest" to
# the target version. GitHub release files of newer versions stay in place.
$ErrorActionPreference = "Stop"
$Root = [IO.Path]::GetFullPath((Join-Path $PSScriptRoot ".."))
$Dist = Join-Path $Root "dist"
$RelDir = Join-Path $Dist "releases"
$Prod = Join-Path $Dist "Triada-prod"
$Zip = Join-Path $RelDir ("Triada-" + $Version + ".zip")
. (Join-Path $PSScriptRoot "lib\triada.ps1")

if (-not (Test-Path -LiteralPath $Zip)) { throw "Archive not found: $Zip" }

$DataDir = Resolve-TriadaDataDir $Prod
if (-not $CatalogDir) { $CatalogDir = Join-Path $DataDir "releases" }
$FilesDir = Join-Path $CatalogDir "files"
$CatalogPath = Join-Path $CatalogDir "releases.json"
if (-not (Test-Path -LiteralPath $CatalogPath)) { throw "Local catalog not found: $CatalogPath" }

function Write-JsonFile([string]$Path, $Value) {
    $json = $Value | ConvertTo-Json -Depth 8
    [IO.File]::WriteAllText($Path, $json, (New-Object System.Text.UTF8Encoding($false)))
}

Write-Host ("rollback to " + $Version)
$target = [version]$Version

# ---------------------------------------------------------------- local catalog
$cat = [IO.File]::ReadAllText($CatalogPath, [Text.Encoding]::UTF8) | ConvertFrom-Json
$entries = @($cat.releases)
$targetEntry = @($entries | Where-Object { [string]$_.version -eq $Version }) | Select-Object -First 1
if (-not $targetEntry) { throw ("Version " + $Version + " is not in the local catalog") }

$kept = @()
foreach ($e in $entries) {
    if ([version]([string]$e.version) -le $target) { $kept += $e; continue }
    $name = [string]$e.file
    if ($name) {
        $path = Join-Path $FilesDir $name
        if (Test-Path -LiteralPath $path) {
            Remove-Item -LiteralPath $path -Force
            Write-Host ("  local: removed " + $name)
        }
    }
}
$kept = @($kept | Sort-Object { [version]([string]$_.version) } -Descending)
$newCat = [PSCustomObject]@{
    name = $(if ($cat.name) { [string]$cat.name } else { "Triada" })
    generatedAt = (Get-Date).ToString("yyyy-MM-dd HH:mm:ss")
    latest = $Version
    releases = $kept
}
Write-JsonFile $CatalogPath $newCat
Write-Host ("  local: " + $kept.Count + " releases, latest " + $newCat.latest)

$integrity = Test-TriadaCatalog $CatalogDir
if ($integrity.Mismatched.Count -gt 0) {
    throw ("Local catalog has wrong size or checksum: " + ($integrity.Mismatched -join ", "))
}

# ---------------------------------------------------------------- GitHub feed
if (-not $SkipGitHub) {
    $gh = Get-Command gh -ErrorAction SilentlyContinue
    if (-not $gh) {
        Write-Warning "gh CLI not found: GitHub feed not updated"
        exit 1
    }
    $ErrorActionPreference = "Continue"
    $raw = & gh api ("repos/" + $Repo + "/contents/feed.json?ref=" + $Branch) -H "Accept: application/vnd.github.raw" 2>&1
    if ($LASTEXITCODE -ne 0 -or -not $raw) {
        Write-Host $raw
        throw "cannot read feed.json"
    }
    $feed = (($raw | Out-String) | ConvertFrom-Json)

    $oldEntry = @($feed.releases | Where-Object { [string]$_.version -eq $Version }) | Select-Object -First 1
    $entry = $oldEntry
    if (-not $entry) {
        $size = (Get-Item -LiteralPath $Zip).Length
        $sha = (Get-FileHash -LiteralPath $Zip -Algorithm SHA256).Hash.ToUpperInvariant()
        $entry = [PSCustomObject]@{
            version    = $Version
            releasedAt = (Get-Item -LiteralPath $Zip).LastWriteTime.ToString("yyyy-MM-dd")
            notes      = ""
            file       = "Triada-" + $Version + ".zip"
            sizeBytes  = $size
            sha256     = $sha
            url        = "https://github.com/" + $Repo + "/releases/download/v" + $Version + "/Triada-" + $Version + ".zip"
        }
    }
    $feedEntries = @($feed.releases | Where-Object {
        [string]$_.version -ne $Version -and [version]([string]$_.version) -le $target
    })
    $feedEntries += $entry
    $feedEntries = @($feedEntries | Sort-Object { [version]([string]$_.version) } -Descending)
    $feed.releases = $feedEntries
    $feed.latest = $Version
    $feed.generatedAt = (Get-Date).ToUniversalTime().ToString("yyyy-MM-ddTHH:mm:ssZ")

    $tmp = Join-Path $env:TEMP ("triada-feed-rollback-" + $Version + ".json")
    Write-JsonFile $tmp $feed
    $b64 = [Convert]::ToBase64String([Text.Encoding]::UTF8.GetBytes([IO.File]::ReadAllText($tmp, [Text.Encoding]::UTF8)))
    $shaResp = & gh api ("repos/" + $Repo + "/contents/feed.json?ref=" + $Branch) --jq ".sha" 2>&1
    $apiArgs = @("api", "--method", "PUT", ("repos/" + $Repo + "/contents/feed.json"),
        "-f", ("message=feed: rollback to " + $Version), "-f", ("content=" + $b64), "-f", ("branch=" + $Branch))
    if ($LASTEXITCODE -eq 0 -and $shaResp) {
        $apiArgs += @("-f", ("sha=" + ([string]($shaResp | Select-Object -First 1)).Trim()))
    }
    $put = & gh @apiArgs 2>&1
    if ($LASTEXITCODE -ne 0) {
        Write-Host $put
        throw "failed to update feed.json in branch $Branch"
    }
    Remove-Item -LiteralPath $tmp -Force -ErrorAction SilentlyContinue
    Write-Host ("  github: feed.json latest " + $feed.latest + ", versions " + $feedEntries.Count)
}

# ---------------------------------------------------------------- release server
if (-not $SkipHealth) {
    $healthOk = $false
    $until = (Get-Date).AddSeconds($WaitSeconds)
    do {
        try {
            $health = Invoke-RestMethod -Uri $HealthUrl -TimeoutSec 3
            if ([string]$health.latest -eq $Version) {
                $healthOk = $true
                Write-Host ("  health: latest " + $health.latest + ", count " + $health.count)
            }
        } catch { }
        if (-not $healthOk -and (Get-Date) -lt $until) { Start-Sleep -Seconds 2 }
    } while (-not $healthOk -and (Get-Date) -lt $until)
    if (-not $healthOk) { throw ("Release server health is not " + $Version) }
}

Write-Host ("Rollback done: " + $Version)
exit 0
