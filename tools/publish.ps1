[CmdletBinding()]
param(
    [Parameter(Mandatory = $true, Position = 0)]
    [ValidatePattern("^\d+\.\d+\.\d+$")]
    [string]$Version,

    [string]$Notes = "",
    [switch]$SkipGitHub,
    [switch]$SkipLocal,
    [int]$Keep = 5
)

$ErrorActionPreference = "Stop"

$Root = [IO.Path]::GetFullPath((Join-Path $PSScriptRoot ".."))
$Dist = Join-Path $Root "dist"
$RelDir = Join-Path $Dist "releases"
$Prod = Join-Path $Dist "Triada-prod"
. (Join-Path $PSScriptRoot "lib\triada.ps1")
$DataDir = Resolve-TriadaDataDir $Prod
# Fail fast: a data folder set by TRIADA_DATA_DIR must exist; only the default
# <prod>\data may be created. Otherwise the catalog would land in the wrong place.
$configuredData = Get-TriadaMachineDataDir
if (-not $configuredData) { $configuredData = $env:TRIADA_DATA_DIR }
if ($configuredData -and -not (Test-Path -LiteralPath $DataDir)) {
    throw "Data folder from TRIADA_DATA_DIR not found: $DataDir"
}
$CatalogDir = Join-Path $DataDir "releases"
$FilesDir = Join-Path $CatalogDir "files"
$CatalogPath = Join-Path $CatalogDir "releases.json"
$Zip = Join-Path $RelDir ("Triada-" + $Version + ".zip")
$NotesFile = Join-Path $RelDir ("Triada-" + $Version + ".notes.txt")
$Repo = "rainmax777/Triada"

if (-not (Test-Path -LiteralPath $Zip)) { throw "Archive not found: $Zip" }
if (-not $Notes -and (Test-Path -LiteralPath $NotesFile)) {
    $Notes = [IO.File]::ReadAllText($NotesFile, [Text.Encoding]::UTF8).Trim()
}
$Size = (Get-Item -LiteralPath $Zip).Length
$Sha = (Get-FileHash -LiteralPath $Zip -Algorithm SHA256).Hash.ToUpperInvariant()
$ReleasedAt = (Get-Item -LiteralPath $Zip).LastWriteTime.ToString("yyyy-MM-dd")

function Read-JsonFile([string]$Path) {
    if (-not (Test-Path -LiteralPath $Path)) { return $null }
    try { return ([IO.File]::ReadAllText($Path, [Text.Encoding]::UTF8) | ConvertFrom-Json) } catch { return $null }
}

function Write-JsonFile([string]$Path, $Value) {
    $dir = Split-Path -Parent $Path
    if ($dir -and -not (Test-Path -LiteralPath $dir)) { New-Item -ItemType Directory -Path $dir -Force | Out-Null }
    $json = $Value | ConvertTo-Json -Depth 8
    [IO.File]::WriteAllText($Path, $json, (New-Object System.Text.UTF8Encoding($false)))
}

function Sort-Releases($Items) {
    return @($Items | Sort-Object { [version]([string]$_.version) } -Descending)
}

function Get-NotesFor([string]$Ver) {
    $file = Join-Path $RelDir ("Triada-" + $Ver + ".notes.txt")
    if (Test-Path -LiteralPath $file) {
        return [IO.File]::ReadAllText($file, [Text.Encoding]::UTF8).Trim()
    }
    return ""
}

Write-Host ("publish " + $Version + " (" + $Size + " bytes, sha256 " + $Sha + ")")

# ---------------------------------------------------------------- local catalog
if (-not $SkipLocal) {
    if (-not (Test-Path -LiteralPath $FilesDir)) { New-Item -ItemType Directory -Path $FilesDir -Force | Out-Null }

    $dest = Join-Path $FilesDir ("Triada-" + $Version + ".zip")
    if (Test-Path -LiteralPath $dest) {
        $same = $false
        try { $same = ((Get-FileHash -LiteralPath $dest -Algorithm SHA256).Hash -eq $Sha) } catch { $same = $false }
        if ($same) {
            # Same content in two places: keep one file and link both paths to it.
            Remove-Item -LiteralPath $dest -Force
        } else {
            Write-Warning ("Local catalog file differs, replacing: " + $dest)
            Remove-Item -LiteralPath $dest -Force
        }
    }
    try {
        New-Item -ItemType HardLink -Path $dest -Target $Zip | Out-Null
        Write-Host ("  local: hard link -> " + $dest)
    } catch {
        Copy-Item -LiteralPath $Zip -Destination $dest -Force
        Write-Host ("  local: copied -> " + $dest)
    }

    $cat = Read-JsonFile $CatalogPath
    if ($null -eq $cat) {
        $cat = [PSCustomObject]@{ name = "Triada"; generatedAt = ""; latest = ""; releases = @() }
    }
    $entries = @()
    if ($cat.releases) { $entries = @($cat.releases) }

    $existing = $entries | Where-Object { [string]$_.version -eq $Version } | Select-Object -First 1
    $released = $ReleasedAt
    $notesText = $Notes
    if ($existing) {
        if ($existing.releasedAt) { $released = [string]$existing.releasedAt }
        if (-not $notesText -and $existing.notes) { $notesText = [string]$existing.notes }
    }

    $entries = @($entries | Where-Object { [string]$_.version -ne $Version })
    $entries += [PSCustomObject]@{
        version     = $Version
        releasedAt  = $released
        notes       = $notesText
        file        = "Triada-" + $Version + ".zip"
        sizeBytes   = $Size
        sha256      = $Sha
        url         = ""
    }

    # Adopt archives that are present in the catalog folder but missing in releases.json.
    foreach ($file in (Get-ChildItem -LiteralPath $FilesDir -Filter "Triada-*.zip" -File)) {
        if ($file.Name -notmatch "^Triada-(\d+\.\d+\.\d+)\.zip$") { continue }
        $v = $Matches[1]
        if (@($entries | Where-Object { [string]$_.version -eq $v }).Count -gt 0) { continue }
        $entries += [PSCustomObject]@{
            version     = $v
            releasedAt  = $file.LastWriteTime.ToString("yyyy-MM-dd")
            notes       = (Get-NotesFor $v)
            file        = $file.Name
            sizeBytes   = $file.Length
            sha256      = (Get-FileHash -LiteralPath $file.FullName -Algorithm SHA256).Hash.ToUpperInvariant()
            url         = ""
        }
    }

    $entries = @($entries | Where-Object {
        $f = [string]$_.file
        $f -and (Test-Path -LiteralPath (Join-Path $FilesDir $f))
    })
    $entries = Sort-Releases $entries

    $cat.releases = $entries
    $cat.latest = ""
    if ($entries.Count -gt 0) { $cat.latest = [string]$entries[0].version }
    $cat.generatedAt = (Get-Date).ToString("yyyy-MM-dd HH:mm:ss")
    Write-JsonFile $CatalogPath $cat
    Write-Host ("  local: " + $entries.Count + " releases in " + $CatalogPath + ", latest " + $cat.latest)

    # The catalog must describe real files: the release server trusts it.
    $integrity = Test-TriadaCatalog $CatalogDir
    if ($integrity.Missing.Count -gt 0) {
        Write-Warning ("Local catalog has missing files: " + ($integrity.Missing -join ", "))
    }
    if ($integrity.Mismatched.Count -gt 0) {
        throw ("Local catalog has wrong size or checksum: " + ($integrity.Mismatched -join ", "))
    }
    if ($integrity.Orphans.Count -gt 0) {
        Write-Warning ("Local catalog has archives not listed in releases.json: " + ($integrity.Orphans -join ", "))
    }
    Write-Host ("  local: data folder " + $DataDir)
}

# ---------------------------------------------------------------- GitHub
if (-not $SkipGitHub) {
    $gh = Get-Command gh -ErrorAction SilentlyContinue
    if (-not $gh) {
        Write-Warning "gh CLI not found: GitHub publish skipped"
    } else {
        # Native tools write "errors" to stderr; with ErrorActionPreference=Stop that
        # would abort the script, so the GitHub part checks exit codes explicitly.
        $ErrorActionPreference = "Continue"

        $auth = & gh auth status 2>&1
        if ($LASTEXITCODE -ne 0) {
            Write-Warning "gh is not authenticated: GitHub publish skipped"
        } else {
            $tag = "v" + $Version
            $assetName = "Triada-" + $Version + ".zip"

            $view = & gh release view $tag --json assets 2>&1
            if ($LASTEXITCODE -ne 0) {
                $title = "Triada " + $Version
                if ($Notes -and (Test-Path -LiteralPath $NotesFile)) {
                    $created = & gh release create $tag $Zip --title $title --notes-file $NotesFile 2>&1
                } else {
                    $created = & gh release create $tag $Zip --title $title --notes $title 2>&1
                }
                if ($LASTEXITCODE -ne 0) {
                    Write-Host $created
                    throw "gh release create failed for $tag"
                }
                Write-Host ("  github: release " + $tag + " created")
            } else {
                $info = (($view | Out-String) | ConvertFrom-Json)
                $has = @($info.assets | Where-Object { [string]$_.name -eq $assetName }).Count -gt 0
                if ($has) {
                    Write-Host ("  github: release " + $tag + " already has " + $assetName)
                } else {
                    $uploaded = & gh release upload $tag $Zip --clobber 2>&1
                    if ($LASTEXITCODE -ne 0) {
                        Write-Host $uploaded
                        throw "gh release upload failed for $tag"
                    }
                    Write-Host ("  github: uploaded " + $assetName + " to " + $tag)
                }
            }

                        # Feed must describe the uploaded asset, not a local rebuild of the same version.
            $assetSize = $Size
            $assetSha = $Sha
            $relInfo = & gh api ("repos/" + $Repo + "/releases/tags/" + $tag) 2>&1
            if ($LASTEXITCODE -eq 0 -and $relInfo) {
                try {
                    $rel = (($relInfo | Out-String) | ConvertFrom-Json)
                    $asset = @($rel.assets | Where-Object { [string]$_.name -eq $assetName }) | Select-Object -First 1
                    if ($asset) {
                        $assetSize = [long]$asset.size
                        if ([string]$asset.digest -like "sha256:*") { $assetSha = ([string]$asset.digest).Substring(7).ToUpperInvariant() }
                        if ($assetSize -ne $Size -or $assetSha -ne $Sha) { Write-Warning "  github: asset differs from local zip, feed uses the asset" }
                    }
                } catch { }
            }

# Merge with the feed that is already published so history is not lost.
            $feed = $null
            $remote = & gh api ("repos/" + $Repo + "/contents/feed.json?ref=releases") 2>&1
            if ($LASTEXITCODE -eq 0 -and $remote) {
                try {
                    $obj = (($remote | Out-String) | ConvertFrom-Json)
                    $bytes = [Convert]::FromBase64String(([string]$obj.content -replace "\s", ""))
                    $feed = ([Text.Encoding]::UTF8.GetString($bytes) | ConvertFrom-Json)
                } catch { $feed = $null }
            }
            if ($null -eq $feed) {
                $feed = [PSCustomObject]@{ name = "Triada"; generatedAt = ""; latest = ""; releases = @() }
            }

            $feedEntries = @()
            if ($feed.releases) {
                $feedEntries = @($feed.releases | Where-Object { [string]$_.version -ne $Version })
            }
            $feedEntries += [PSCustomObject]@{
                version    = $Version
                releasedAt = $ReleasedAt
                notes      = $Notes
                file       = $assetName
                sizeBytes  = $assetSize
                sha256     = $assetSha
                url        = "https://github.com/" + $Repo + "/releases/download/" + $tag + "/" + $assetName
            }

            # Only advertise versions whose asset really exists on GitHub.
            $relJson = & gh api ("repos/" + $Repo + "/releases?per_page=50") 2>&1
            $have = @{}
            if ($LASTEXITCODE -eq 0 -and $relJson) {
                try {
                    foreach ($r in @((($relJson | Out-String) | ConvertFrom-Json))) {
                        $have[[string]$r.tag_name] = @($r.assets | ForEach-Object { [string]$_.name })
                    }
                } catch {
                    throw "cannot read GitHub releases: " + $_.Exception.Message
                }
            } else {
                Write-Host $relJson
                throw "cannot list GitHub releases"
            }

            $kept = @()
            foreach ($e in (Sort-Releases $feedEntries)) {
                $v = [string]$e.version
                $names = $have["v" + $v]
                if ($names -and ($names -contains ("Triada-" + $v + ".zip"))) {
                    $kept += $e
                } else {
                    Write-Warning ("  github: v" + $v + " has no asset, left out of feed")
                }
                if ($kept.Count -ge $Keep) { break }
            }

            $feed.releases = $kept
            $feed.latest = ""
            if ($kept.Count -gt 0) { $feed.latest = [string]$kept[0].version }
            $feed.generatedAt = (Get-Date).ToUniversalTime().ToString("yyyy-MM-ddTHH:mm:ssZ")

            $tmp = Join-Path $env:TEMP ("triada-feed-" + $Version + ".json")
            Write-JsonFile $tmp $feed
            $b64 = [Convert]::ToBase64String([Text.Encoding]::UTF8.GetBytes([IO.File]::ReadAllText($tmp, [Text.Encoding]::UTF8)))

            $shaResp = & gh api ("repos/" + $Repo + "/contents/feed.json?ref=releases") --jq ".sha" 2>&1
            $apiArgs = @("api", "--method", "PUT", ("repos/" + $Repo + "/contents/feed.json"),
                "-f", ("message=feed: " + $Version), "-f", ("content=" + $b64), "-f", "branch=releases")
            if ($LASTEXITCODE -eq 0 -and $shaResp) {
                $apiArgs += @("-f", ("sha=" + ([string]($shaResp | Select-Object -First 1)).Trim()))
            }
            $put = & gh @apiArgs 2>&1
            if ($LASTEXITCODE -ne 0) {
                Write-Host $put
                throw "failed to update feed.json in branch releases"
            }
            Remove-Item -LiteralPath $tmp -Force -ErrorAction SilentlyContinue

            Write-Host ("  github: feed.json latest " + $feed.latest + ", versions " + $kept.Count)
        }
    }
}

Write-Host "done"
