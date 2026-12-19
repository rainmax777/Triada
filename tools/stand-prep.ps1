#requires -Version 5.1
<#
  Test stand from the latest release archive with a clean test database.

  Usage:
    tools\stand-prep.ps1              # latest archive from dist\releases, clean test base
    tools\stand-prep.ps1 -Version 1.1.63
    tools\stand-prep.ps1 -KeepData    # keep the current test database

  The stand runs unpacked release files (Triada.Server\dist copies are not used),
  listens on 127.0.0.1:5090 and keeps data in TriadaData\test.
#>
param(
  [string]$Version = '',
  [int]$Port = 5090,
  [string]$DataDir = '',
  [switch]$KeepData
)

$ErrorActionPreference = 'Stop'
. (Join-Path $PSScriptRoot 'lib\triada.ps1')
$root = Split-Path -Parent $PSScriptRoot
$dist = Join-Path $root 'dist'
$relDir = Join-Path $dist 'releases'
if (-not $DataDir) { $DataDir = Join-Path $root 'TriadaData\test' }
$logDir = Join-Path $root 'TriadaData\test-logs'
$appDir = Join-Path $dist '_stand-app'
$pidFile = Join-Path $DataDir 'test-stand.pid'

if (-not $Version) {
  $Version = Get-TriadaLatestReleaseVersion $relDir
  if (-not $Version) { throw "No release archive in $relDir" }
}
if ($Version -notmatch '^\d+\.\d+\.\d+$') { throw "Version must look like 1.2.3" }
$zip = Join-Path $relDir ("Triada-" + $Version + ".zip")
if (-not (Test-Path -LiteralPath $zip)) { throw "Archive not found: $zip" }

# Stop the previous stand (dev build or release stand), both use the same port.
& (Join-Path $PSScriptRoot 'test-stand.ps1') stop -Port $Port -DataDir $DataDir | Out-Null
$conn = Get-NetTCPConnection -LocalPort $Port -State Listen -ErrorAction SilentlyContinue | Select-Object -First 1
if ($conn) { throw ("Port " + $Port + " is busy (process " + $conn.OwningProcess + ")") }

$full = [IO.Path]::GetFullPath($appDir)
if ($full -ne $dist -and $full.StartsWith($dist + [IO.Path]::DirectorySeparatorChar, [StringComparison]::OrdinalIgnoreCase)) {
  if (Test-Path -LiteralPath $full) { Remove-Item -LiteralPath $full -Recurse -Force }
} else { throw "Refusing to clean outside dist: $full" }

Write-Host ("Unpacking release " + $Version + "...")
Expand-Archive -LiteralPath $zip -DestinationPath $appDir -Force
$exe = Join-Path $appDir 'Triada.exe'
if (-not (Test-Path -LiteralPath $exe)) { throw "Triada.exe not found in archive" }

New-Item -ItemType Directory -Force -Path $DataDir, $logDir | Out-Null
if (-not $KeepData) {
  Get-ChildItem -Path $DataDir -Filter 'triada.db*' -ErrorAction SilentlyContinue | Remove-Item -Force
}

$old = @{
  TRIADA_DATA_DIR   = $env:TRIADA_DATA_DIR
  TRIADA_URLS       = $env:TRIADA_URLS
  TRIADA_TEST_STAND = $env:TRIADA_TEST_STAND
}
$env:TRIADA_DATA_DIR = $DataDir
$env:TRIADA_URLS = "http://127.0.0.1:$Port"
$env:TRIADA_TEST_STAND = '1'
$log = Join-Path $logDir ("stand-{0:yyyyMMdd-HHmmss}.log" -f (Get-Date))
try {
  $proc = Start-Process -FilePath $exe -WorkingDirectory $appDir -PassThru `
    -WindowStyle Hidden -RedirectStandardOutput $log -RedirectStandardError "$log.err"
} finally {
  $env:TRIADA_DATA_DIR = $old.TRIADA_DATA_DIR
  $env:TRIADA_URLS = $old.TRIADA_URLS
  $env:TRIADA_TEST_STAND = $old.TRIADA_TEST_STAND
}
Set-Content -Path $pidFile -Value $proc.Id

for ($i = 0; $i -lt 40; $i++) {
  Start-Sleep -Milliseconds 500
  if ($proc.HasExited) { throw ("Server exited with code " + $proc.ExitCode + ". See log: " + $log) }
  try {
    $health = Invoke-RestMethod -Uri "http://127.0.0.1:$Port/api/health" -TimeoutSec 2
    if ($health.ok -and [string]$health.running -eq $Version) {
      Write-Host ("Release stand is up: http://127.0.0.1:" + $Port)
      Write-Host ("Version: " + $health.running)
      Write-Host ("Data: " + $DataDir)
      Write-Host ("Log: " + $log)
      exit 0
    }
  } catch { }
}
throw ("Server did not answer in 20 seconds. See log: " + $log)
