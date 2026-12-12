#requires -Version 5.1
<#
  Тестовый стенд Триады: отдельный порт, отдельная папка данных, метка «ТЕСТ».

  Запуск:   tools\test-stand.ps1 start
  Остановка: tools\test-stand.ps1 stop
  Состояние: tools\test-stand.ps1 status
  Сброс базы: tools\test-stand.ps1 reset   (останавливает стенд и удаляет его базу)

  Сборка перед запуском: tools\test-stand.ps1 start -Build
#>
param(
  [ValidateSet('start', 'stop', 'status', 'reset')]
  [string]$Action = 'start',
  [int]$Port = 5090,
  [string]$DataDir = '',
  [switch]$Build
)

$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $PSScriptRoot
if (-not $DataDir) { $DataDir = Join-Path $root 'TriadaData\test' }
$logDir = Join-Path $root 'TriadaData\test-logs'
$pidFile = Join-Path $DataDir 'test-stand.pid'
$serverDir = Join-Path $root 'Triada.Server'
$exe = Join-Path $serverDir 'bin\Release\net9.0\Triada.exe'
$project = Join-Path $serverDir 'Triada.Server.csproj'

function Get-StandId {
  if (Test-Path $pidFile) {
    $saved = (Get-Content $pidFile -ErrorAction SilentlyContinue | Select-Object -First 1)
    if ($saved -and (Get-Process -Id ([int]$saved) -ErrorAction SilentlyContinue)) { return [int]$saved }
  }
  $conn = Get-NetTCPConnection -LocalPort $Port -State Listen -ErrorAction SilentlyContinue |
    Select-Object -First 1
  if ($conn) { return [int]$conn.OwningProcess }
  return $null
}

function Stop-Stand {
  $id = Get-StandId
  if (-not $id) { Write-Host 'Тестовый стенд не запущен.'; return }
  Write-Host "Останавливаю стенд (процесс $id)…"
  Stop-Process -Id $id -Force -ErrorAction SilentlyContinue
  Start-Sleep -Seconds 1
  Remove-Item $pidFile -ErrorAction SilentlyContinue
  Write-Host 'Стенд остановлен.'
}

function Start-Stand {
  $running = Get-StandId
  if ($running) {
    Write-Host "Стенд уже работает: http://127.0.0.1:$Port (процесс $running)"
    return
  }
  if ($Build -or -not (Test-Path $exe)) {
    Write-Host 'Собираю сервер (Release)…'
    & dotnet build $project -c Release
    if ($LASTEXITCODE -ne 0) { throw 'Сборка не удалась.' }
  }
  New-Item -ItemType Directory -Force -Path $DataDir, $logDir | Out-Null

  # Переменные действуют только на этот запуск.
  $old = @{
    TRIADA_DATA_DIR    = $env:TRIADA_DATA_DIR
    TRIADA_URLS        = $env:TRIADA_URLS
    TRIADA_TEST_STAND  = $env:TRIADA_TEST_STAND
  }
  $env:TRIADA_DATA_DIR = $DataDir
  $env:TRIADA_URLS = "http://127.0.0.1:$Port"
  $env:TRIADA_TEST_STAND = '1'
  $log = Join-Path $logDir ("stand-{0:yyyyMMdd-HHmmss}.log" -f (Get-Date))
  try {
    $proc = Start-Process -FilePath $exe -WorkingDirectory $serverDir -PassThru `
      -WindowStyle Hidden -RedirectStandardOutput $log -RedirectStandardError "$log.err"
  } finally {
    $env:TRIADA_DATA_DIR = $old.TRIADA_DATA_DIR
    $env:TRIADA_URLS = $old.TRIADA_URLS
    $env:TRIADA_TEST_STAND = $old.TRIADA_TEST_STAND
  }
  Set-Content -Path $pidFile -Value $proc.Id

  for ($i = 0; $i -lt 40; $i++) {
    Start-Sleep -Milliseconds 500
    try {
      $res = Invoke-WebRequest -Uri "http://127.0.0.1:$Port/api/meta" -UseBasicParsing -TimeoutSec 2
      if ($res.StatusCode -eq 200) {
        Write-Host "Тестовый стенд работает: http://127.0.0.1:$Port"
        Write-Host "База: $DataDir"
        Write-Host "Журнал: $log"
        return
      }
    } catch { }
  }
  Write-Warning "Сервер не ответил за 20 секунд. Проверьте журнал: $log"
}

function Show-Status {
  $id = Get-StandId
  if ($id) {
    Write-Host "Стенд работает: http://127.0.0.1:$Port (процесс $id)"
    Write-Host "База: $DataDir"
  } else {
    Write-Host 'Стенд не запущен.'
  }
}

switch ($Action) {
  'start' { Start-Stand }
  'stop' { Stop-Stand }
  'status' { Show-Status }
  'reset' {
    Stop-Stand
    New-Item -ItemType Directory -Force -Path $DataDir | Out-Null
    $files = Get-ChildItem -Path $DataDir -Filter 'triada.db*' -ErrorAction SilentlyContinue
    if ($files) {
      $files | Remove-Item -Force
      Write-Host "База тестового стенда удалена: $DataDir"
    } else {
      Write-Host 'База тестового стенда уже пустая.'
    }
  }
}
