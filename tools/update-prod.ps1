[CmdletBinding()]
param(
    [string]$Version = "",
    [string]$Url = "http://127.0.0.1:5080",
    [string]$Login = "owner",
    [string]$PasswordFile = "",
    [int]$WaitSeconds = 120
)

# Explicit update of the production install through the owner API:
# upload the release archive, install it, wait for the new running version.
# The manager keeps backups and rolls back automatically if the new build fails.
$ErrorActionPreference = "Stop"
Add-Type -AssemblyName System.Net.Http
. (Join-Path $PSScriptRoot "lib\triada.ps1")
$Root = [IO.Path]::GetFullPath((Join-Path $PSScriptRoot ".."))
$Dist = Join-Path $Root "dist"
$RelDir = Join-Path $Dist "releases"
$Prod = Join-Path $Dist "Triada-prod"

if (-not $PasswordFile) { $PasswordFile = Join-Path $Prod "owner-password.txt" }
if (-not $Version) {
    $Version = Get-TriadaLatestReleaseVersion $RelDir
    if (-not $Version) { throw "No release archive in $RelDir" }
}
if ($Version -notmatch "^\d+\.\d+\.\d+$") { throw "Version must look like 1.2.3" }
$Zip = Join-Path $RelDir ("Triada-" + $Version + ".zip")
if (-not (Test-Path -LiteralPath $Zip)) { throw "Archive not found: $Zip" }
if (-not (Test-Path -LiteralPath $PasswordFile)) { throw "Owner password file not found: $PasswordFile" }
$password = ([IO.File]::ReadAllText($PasswordFile, [Text.Encoding]::UTF8)).Trim().TrimStart([char]0xFEFF).Trim()

$base = $Url.TrimEnd("/")
$handler = New-Object System.Net.Http.HttpClientHandler
$handler.UseCookies = $true
$handler.CookieContainer = New-Object System.Net.CookieContainer
$client = New-Object System.Net.Http.HttpClient($handler)
$client.Timeout = [TimeSpan]::FromSeconds(300)

function Send-Request([System.Net.Http.HttpRequestMessage]$Request) {
    $resp = $client.SendAsync($Request).GetAwaiter().GetResult()
    try {
        $text = $resp.Content.ReadAsStringAsync().GetAwaiter().GetResult()
        if (-not $resp.IsSuccessStatusCode) {
            throw ("HTTP " + [int]$resp.StatusCode + " " + $text)
        }
        if ($text.Trim().Length -eq 0) { return $null }
        return ($text | ConvertFrom-Json)
    } finally {
        $resp.Dispose()
        $Request.Dispose()
    }
}

function Send-Json([string]$Method, [string]$Path, $Body) {
    $json = $Body | ConvertTo-Json -Depth 4 -Compress
    $req = New-Object System.Net.Http.HttpRequestMessage((New-Object System.Net.Http.HttpMethod($Method)), ($base + $Path))
    $req.Content = New-Object System.Net.Http.StringContent($json, [Text.Encoding]::UTF8, "application/json")
    return Send-Request $req
}

function Get-Health() {
    try {
        $req = New-Object System.Net.Http.HttpRequestMessage([System.Net.Http.HttpMethod]::Get, ($base + "/api/health"))
        return Send-Request $req
    } catch { return $null }
}

Write-Host ("update prod to " + $Version + " via " + $base)
$me = Send-Json "POST" "/api/auth/login" @{ login = $Login; password = $password }
if ([string]$me.role -ne "owner") { throw ("Login is not owner: " + $me.role) }
Write-Host ("  login ok: " + $me.name)

$multipart = New-Object System.Net.Http.MultipartFormDataContent
$stream = [IO.File]::OpenRead($Zip)
try {
    $fileContent = New-Object System.Net.Http.StreamContent($stream)
    $fileContent.Headers.ContentType = [System.Net.Http.Headers.MediaTypeHeaderValue]::Parse("application/zip")
    $multipart.Add($fileContent, "file", ("Triada-" + $Version + ".zip"))
    $req = New-Object System.Net.Http.HttpRequestMessage([System.Net.Http.HttpMethod]::Post, ($base + "/api/admin/update/upload"))
    $req.Content = $multipart
    $uploaded = Send-Request $req
} finally {
    $stream.Dispose()
}
$stamp = [string]$uploaded.stamp
if (-not $stamp) { throw "upload response has no stamp" }
Write-Host ("  uploaded: " + $stamp + ", version " + $uploaded.version)

# Remember the old pid: the version alone can match when the same build is reinstalled.
$health = Get-Health
$oldPid = if ($health -and $health.pid) { [int]$health.pid } else { 0 }
$install = Send-Json "POST" "/api/admin/update/install" @{ stamp = $stamp; confirm = "UPDATE" }
Write-Host ("  install: " + $install.message)

$until = (Get-Date).AddSeconds($WaitSeconds)
$ok = $false
do {
    Start-Sleep -Seconds 2
    $h = Get-Health
    if ($h -and [string]$h.running -eq $Version -and [int]$h.pid -ne $oldPid) {
        $ok = $true
        Write-Host ("  health: running " + $h.running + ", version " + $h.version + ", pid " + $h.pid)
    }
} while (-not $ok -and (Get-Date) -lt $until)
if (-not $ok) { throw ("Server did not start version " + $Version + " in " + $WaitSeconds + " s") }

Write-Host ("Prod updated: " + $Version)
exit 0
