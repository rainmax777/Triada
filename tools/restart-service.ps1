[CmdletBinding()]
param(
    [string]$ServiceName = 'TriadaSchoolServer',
    [int]$Port = 5080,
    [int]$StopSeconds = 60,
    [int]$HealthSeconds = 300
)

$ErrorActionPreference = 'Stop'
$root = [IO.Path]::GetFullPath((Join-Path $PSScriptRoot '..'))
$app = Join-Path $root 'dist\Triada-prod'
$healthUrl = "http://127.0.0.1:$Port/api/health"

function Write-Step([string]$text) {
    Write-Host ("[{0}] {1}" -f (Get-Date -Format 'HH:mm:ss'), $text)
}

$principal = [Security.Principal.WindowsPrincipal][Security.Principal.WindowsIdentity]::GetCurrent()
if (-not $principal.IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)) {
    throw 'Нужны права администратора: скрипт останавливает и запускает службу.'
}

$service = Get-Service -Name $ServiceName -ErrorAction SilentlyContinue
if ($null -eq $service) { throw "Служба не найдена: $ServiceName" }

Write-Step "служба: $ServiceName, состояние: $($service.Status)"
if ($service.Status -ne 'Stopped') {
    Write-Step 'останавливаю службу...'
    & sc.exe stop $ServiceName | Out-Host
    $until = (Get-Date).AddSeconds($StopSeconds)
    while ((Get-Service -Name $ServiceName).Status -ne 'Stopped' -and (Get-Date) -lt $until) {
        Start-Sleep -Milliseconds 500
    }
    $service.Refresh()
    if ($service.Status -ne 'Stopped') {
        throw "Служба не остановилась за $StopSeconds с: $($service.Status)"
    }
    Write-Step 'служба остановлена'
}

Write-Step 'запускаю службу...'
& sc.exe start $ServiceName | Out-Host
$until = (Get-Date).AddSeconds(60)
do {
    Start-Sleep -Milliseconds 500
    $service.Refresh()
} while ($service.Status -ne 'Running' -and (Get-Date) -lt $until)
if ($service.Status -ne 'Running') { throw "Служба не запустилась: $($service.Status)" }
Write-Step 'служба запущена'

Write-Step 'жду ответ /api/health...'
$until = (Get-Date).AddSeconds($HealthSeconds)
$health = $null
while ((Get-Date) -lt $until) {
    try {
        $health = Invoke-RestMethod -Uri $healthUrl -TimeoutSec 3
        if ($health.ok) { break }
    }
    catch { }
    Start-Sleep -Seconds 2
}
if ($null -eq $health -or -not $health.ok) {
    throw "Сервер не ответил за $HealthSeconds с. Смотрите $app\server.log и $app\manager.log."
}

Write-Step ("health: version={0}, running={1}, pid={2}" -f $health.version, $health.running, $health.pid)
Write-Step 'последние строки manager.log:'
Get-Content -LiteralPath (Join-Path $app 'manager.log') -Tail 15 | ForEach-Object { Write-Host ('  ' + $_) }
Write-Step 'готово'
