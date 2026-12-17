[CmdletBinding()]
param(
    [Parameter(Mandatory = $true, Position = 0)]
    [ValidatePattern("^\d+\.\d+\.\d+$")]
    [string]$Version,

    [string]$HealthUrl = "http://127.0.0.1:5081/releases/health",
    [string]$Repo = "rainmax777/Triada",
    [string]$Branch = "releases",
    [int]$WaitSeconds = 20
)

# Checks that a release is published in all three places after publish.ps1:
# local catalog (TriadaData\releases), GitHub release asset and feed.json.
# Read-only; prints one line per check and exits 1 on any failure.
$ErrorActionPreference = "Stop"
$Root = [IO.Path]::GetFullPath((Join-Path $PSScriptRoot ".."))
$Dist = Join-Path $Root "dist"
$RelDir = Join-Path $Dist "releases"
$Prod = Join-Path $Dist "Triada-prod"
$Zip = Join-Path $RelDir ("Triada-" + $Version + ".zip")
. (Join-Path $PSScriptRoot "lib\triada.ps1")
$DataDir = Resolve-TriadaDataDir $Prod
$CatalogDir = Join-Path $DataDir "releases"

$failed = 0
function Check([string]$Name, [bool]$Ok, [string]$Detail = "") {
    if ($Ok) { Write-Host ("  [ ok ] " + $Name + $(if ($Detail) { " - " + $Detail } else { "" })) }
    else {
        $script:failed++
        Write-Host ("  [fail] " + $Name + $(if ($Detail) { " - " + $Detail } else { "" }))
    }
}

$size = 0L
$sha = ""
$hasZip = Test-Path -LiteralPath $Zip
if ($hasZip) {
    $size = (Get-Item -LiteralPath $Zip).Length
    $sha = (Get-FileHash -LiteralPath $Zip -Algorithm SHA256).Hash.ToUpperInvariant()
}
Check ("archive " + $Zip) $hasZip ($(if ($hasZip) { "$size bytes, sha256 $sha" } else { "not found" }))

# 1. Local catalog
$cat = Test-TriadaCatalog $CatalogDir
Check "local catalog exists" $cat.Exists $CatalogDir
Check "local catalog latest is $Version" ([string]$cat.Latest -eq $Version) ("latest " + $cat.Latest)
$localEntry = $null
$catalogPath = Join-Path $CatalogDir "releases.json"
if (Test-Path -LiteralPath $catalogPath) {
    try {
        $catalog = [IO.File]::ReadAllText($catalogPath, [Text.Encoding]::UTF8) | ConvertFrom-Json
        $localEntry = @($catalog.releases | Where-Object { [string]$_.version -eq $Version }) | Select-Object -First 1
    } catch { $localEntry = $null }
}
$localOk = $hasZip -and $localEntry -and
    ([long]$localEntry.sizeBytes -eq $size) -and
    ([string]$localEntry.sha256).ToUpperInvariant() -eq $sha
Check "local catalog entry $Version matches zip" ([bool]$localOk)

# 2. GitHub release asset
$gh = Get-Command gh -ErrorAction SilentlyContinue
if (-not $gh) {
    Check "gh CLI available" $false "gh not found"
} else {
    $tag = "v" + $Version
    $assetName = "Triada-" + $Version + ".zip"
    $ErrorActionPreference = "Continue"
    $view = & gh release view $tag --json assets 2>$null
    $viewOk = $LASTEXITCODE -eq 0
    $hasAsset = $false
    if ($viewOk) {
        try {
            $info = (($view | Out-String) | ConvertFrom-Json)
            $hasAsset = @($info.assets | Where-Object { [string]$_.name -eq $assetName }).Count -gt 0
        } catch { $hasAsset = $false }
    }
    Check ("GitHub release " + $tag + " has " + $assetName) $hasAsset

    # 3. feed.json in branch releases
    $feedOk = $false
    $feedDetail = ""
    $until = (Get-Date).AddSeconds($WaitSeconds)
    do {
        $raw = & gh api ("repos/" + $Repo + "/contents/feed.json?ref=" + $Branch) -H "Accept: application/vnd.github.raw" 2>$null
        if ($LASTEXITCODE -eq 0 -and $raw) {
            try {
                $feed = (($raw | Out-String) | ConvertFrom-Json)
                $entry = @($feed.releases | Where-Object { [string]$_.version -eq $Version }) | Select-Object -First 1
                if ([string]$feed.latest -eq $Version -and $entry -and
                    ([long]$entry.sizeBytes -eq $size) -and
                    ([string]$entry.sha256).ToUpperInvariant() -eq $sha) {
                    $feedOk = $true
                    $feedDetail = "latest $($feed.latest), versions $($feed.releases.Count)"
                } else {
                    $feedDetail = "latest $($feed.latest), entry " + $(if ($entry) { "size $($entry.sizeBytes) sha $($entry.sha256)" } else { "missing" })
                }
            } catch { $feedDetail = "not valid JSON" }
        } else { $feedDetail = "cannot read feed.json" }
        if (-not $feedOk -and (Get-Date) -lt $until) { Start-Sleep -Seconds 2 }
    } while (-not $feedOk -and (Get-Date) -lt $until)
    Check ("feed.json latest is $Version with matching zip") $feedOk $feedDetail
}

# 4. Release server health (retry: the server may reload the catalog with a delay)
$healthOk = $false
$healthDetail = ""
$until = (Get-Date).AddSeconds($WaitSeconds)
do {
    try {
        $health = Invoke-RestMethod -Uri $HealthUrl -TimeoutSec 3
        $healthDetail = "ok $($health.ok), latest $($health.latest), count $($health.count)"
        if ($health.ok -and [string]$health.latest -eq $Version) { $healthOk = $true }
    } catch { $healthDetail = $_.Exception.Message }
    if (-not $healthOk -and (Get-Date) -lt $until) { Start-Sleep -Seconds 2 }
} while (-not $healthOk -and (Get-Date) -lt $until)
Check ("release server health latest is $Version") $healthOk ($HealthUrl + " - " + $healthDetail)

Write-Host ""
if ($failed -gt 0) {
    Write-Host ("Release check FAILED: " + $Version + ", problems: " + $failed)
    exit 1
}
Write-Host ("Release check passed: " + $Version)
exit 0
