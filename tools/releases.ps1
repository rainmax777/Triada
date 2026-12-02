[CmdletBinding()]
param(
    [int]$Port = 0
)

$ErrorActionPreference = "Stop"

$dir = $PSScriptRoot
$settingsPath = Join-Path $dir "manager.settings.json"
$settings = $null
if (Test-Path -LiteralPath $settingsPath) {
    try { $settings = [IO.File]::ReadAllText($settingsPath, [Text.Encoding]::UTF8) | ConvertFrom-Json } catch { $settings = $null }
}
if ($null -eq $settings) {
    $settings = [PSCustomObject]@{
        AutoLog          = $true
        ReleasesEnabled  = $true
        ReleasesPort     = 5081
        ReleasesPublicUrl = ""
        ReleasesToken    = ""
        ReleasesDir      = "data\releases"
    }
}

if ($Port -gt 0) { $settings.ReleasesPort = $Port }
$settings.ReleasesEnabled = $true
if (-not $settings.ReleasesDir) { $settings.ReleasesDir = "data\releases" }
if (-not $settings.ReleasesToken) {
    $bytes = New-Object byte[] 24
    [Security.Cryptography.RandomNumberGenerator]::Create().GetBytes($bytes)
    $settings.ReleasesToken = -join ($bytes | ForEach-Object { $_.ToString("x2") })
}

[IO.File]::WriteAllText($settingsPath, ($settings | ConvertTo-Json -Depth 5), (New-Object Text.UTF8Encoding($false)))

$exe = Join-Path $dir "Triada.Manager.exe"
if (-not (Test-Path -LiteralPath $exe)) { throw "Triada.Manager.exe not found: $exe" }

Start-Process -FilePath $exe -ArgumentList "--releases" -WorkingDirectory $dir -WindowStyle Hidden
Start-Sleep -Seconds 2

$port = [int]$settings.ReleasesPort
try {
    $health = Invoke-RestMethod -Uri ("http://127.0.0.1:" + $port + "/releases/health") -TimeoutSec 5
    Write-Host ("Release server: http://127.0.0.1:" + $port + "/releases  latest=" + $health.latest + "  count=" + $health.count)
} catch {
    Write-Warning ("Release server did not answer on port " + $port + ": " + $_.Exception.Message)
}
Write-Host ("Feed (token required): http://127.0.0.1:" + $port + "/releases/feed.json")
Write-Host ("Token: ReleasesToken in " + $settingsPath)
