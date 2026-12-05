[CmdletBinding()]
param(
    [string]$ServiceName = 'TriadaSchoolServer',
    [int]$Port = 0,
    [int]$ReleasesPort = 0,
    [switch]$DbCheck
)

# Проверка боевой установки без изменений: служба, здоровье, папка данных,
# каталог релизов, ключ сервера обновлений и место на диске.
# Запускать можно без прав администратора; скрипт ничего не пишет.
# Проверка целостности базы включается отдельно (-DbCheck).
$ErrorActionPreference = 'Stop'
$root = [IO.Path]::GetFullPath((Join-Path $PSScriptRoot '..'))
$app = Join-Path $root 'dist\Triada-prod'
. (Join-Path $PSScriptRoot 'lib\triada.ps1')

$problems = New-Object System.Collections.Generic.List[string]
$warnings = New-Object System.Collections.Generic.List[string]

function Write-Step([string]$text) { Write-Host ('== ' + $text) }
function Add-Ok([string]$text) { Write-Host ('  [ ok ] ' + $text) }
function Add-Warning([string]$text) { Write-Host ('  [warn] ' + $text); $warnings.Add($text) }
function Add-Problem([string]$text) { Write-Host ('  [fail] ' + $text); $problems.Add($text) }

Write-Step 'служба и процессы'
$service = Get-Service -Name $ServiceName -ErrorAction SilentlyContinue
if ($null -eq $service) { Add-Problem ("служба $ServiceName не найдена") }
elseif ($service.Status -ne 'Running') { Add-Problem ("служба ${ServiceName}: " + $service.Status) }
else { Add-Ok ("служба ${ServiceName}: Running") }

$manager = @(Get-Process -Name 'Triada.Manager' -ErrorAction SilentlyContinue)
if ($manager.Count -gt 0) {
    Add-Ok ('менеджер запущен, pid ' + (($manager | ForEach-Object { $_.Id }) -join ','))
} else {
    Add-Problem 'процесс Triada.Manager не запущен'
}

$server = @(Get-Process -Name 'Triada' -ErrorAction SilentlyContinue)
if ($server.Count -gt 0) {
    Add-Ok ('сервер запущен, pid ' + (($server | ForEach-Object { $_.Id }) -join ','))
} else {
    Add-Warning 'процесс Triada не найден (смотрите server.log)'
}

Write-Step 'здоровье сервера'
if ($Port -le 0) { $Port = 5080 }
try {
    $health = Invoke-RestMethod -Uri ('http://127.0.0.1:' + $Port + '/api/health') -TimeoutSec 5
    Add-Ok ('/api/health: version=' + $health.version + ' running=' + $health.running + ' pid=' + $health.pid)
    if ($health.version -and $health.running -and [string]$health.version -ne [string]$health.running) {
        Add-Warning ('сборка ' + $health.version + ' не совпадает с запущенной ' + $health.running)
    }
} catch {
    Add-Problem ('/api/health не ответил на порту ' + $Port + ': ' + $_.Exception.Message)
}

Write-Step 'настройки менеджера и сервер обновлений'
$settingsPath = Join-Path $app 'manager.settings.json'
$configuredDir = ''
$savedPort = 0
if (-not (Test-Path -LiteralPath $settingsPath)) {
    Add-Warning ('нет файла настроек: ' + $settingsPath + ' (будут значения по умолчанию)')
} else {
    try {
        $settings = [IO.File]::ReadAllText($settingsPath, [Text.Encoding]::UTF8) | ConvertFrom-Json
        $savedPort = [int]$settings.ReleasesPort
        $configuredDir = [string]$settings.ReleasesDir
        if ([string]::IsNullOrWhiteSpace([string]$settings.ReleasesToken)) {
            Add-Warning 'ключ ReleasesToken пуст: фид отдаётся без ключа'
        } else {
            Add-Ok 'ключ ReleasesToken задан'
        }
        if ($settings.ReleasesEnabled -eq $false) {
            Add-Warning 'ReleasesEnabled=false: служба не поднимает сервер обновлений'
        }
    } catch {
        Add-Problem ('не читается ' + $settingsPath + ': ' + $_.Exception.Message)
    }
}
if ($ReleasesPort -gt 0) { $savedPort = $ReleasesPort }
if ($savedPort -le 0) { $savedPort = 5081 }
try {
    $relHealth = Invoke-RestMethod -Uri ('http://127.0.0.1:' + $savedPort + '/releases/health') -TimeoutSec 5
    $version = ''
    if ($relHealth.version) { $version = ', version ' + $relHealth.version }
    Add-Ok ('/releases/health: latest=' + $relHealth.latest + ', count=' + $relHealth.count + $version)
} catch {
    Add-Problem ('/releases/health не ответил на порту ' + $savedPort + ': ' + $_.Exception.Message)
}

Write-Step 'папка данных'
$dataDir = Resolve-TriadaDataDir $app
$machine = Get-TriadaMachineDataDir
if ($machine) {
    Add-Ok ('TRIADA_DATA_DIR (уровень компьютера): ' + $machine)
} elseif ($env:TRIADA_DATA_DIR) {
    Add-Warning ('TRIADA_DATA_DIR задана только в этом процессе: ' + $env:TRIADA_DATA_DIR)
} else {
    Add-Warning ('TRIADA_DATA_DIR не задана, данные в ' + $dataDir)
}
if (Test-Path -LiteralPath $dataDir) { Add-Ok ('папка есть: ' + $dataDir) }
else { Add-Problem ('папки нет: ' + $dataDir) }

$db = Join-Path $dataDir 'triada.db'
if (Test-Path -LiteralPath $db) {
    $dbInfo = Get-Item -LiteralPath $db
    Add-Ok ('база: ' + [math]::Round($dbInfo.Length / 1MB, 1) + ' МБ, изменена ' + $dbInfo.LastWriteTime)
} else {
    Add-Problem ('нет базы: ' + $db)
}

Write-Step 'каталог релизов'
$releasesDir = Resolve-TriadaReleasesDir $app $dataDir $configuredDir
$check = Test-TriadaCatalog $releasesDir
if (-not $check.Exists) {
    Add-Problem ('нет каталога: ' + $releasesDir)
} else {
    Add-Ok ('каталог: ' + $releasesDir + ', версий ' + $check.Count + ', latest ' + $check.Latest)
    if ($check.Missing.Count -gt 0) { Add-Warning ('нет файлов у версий: ' + ($check.Missing -join ', ')) }
    if ($check.Mismatched.Count -gt 0) { Add-Problem ('не сходятся размер или SHA256: ' + ($check.Mismatched -join ', ')) }
    if ($check.Orphans.Count -gt 0) { Add-Warning ('архивы вне releases.json: ' + ($check.Orphans -join ', ')) }
}

Write-Step 'место на диске'
try {
    $drive = New-Object IO.DriveInfo ([IO.Path]::GetPathRoot($app))
    $free = [math]::Round($drive.AvailableFreeSpace / 1GB, 1)
    if ($free -lt 1) { Add-Problem ('свободно ' + $free + ' ГБ: нужно не меньше 1 ГБ') }
    else { Add-Ok ('свободно ' + $free + ' ГБ') }
} catch {
    Add-Warning 'не удалось узнать свободное место'
}

if ($DbCheck) {
    Write-Step 'целостность базы'
    $checker = Join-Path $root 'tools\Triada.DbCheck\bin\Release\net9.0\Triada.DbCheck.exe'
    if (-not (Test-Path -LiteralPath $checker)) {
        Add-Warning ('Triada.DbCheck не собран: ' + $checker)
    } elseif (-not (Test-Path -LiteralPath $db)) {
        Add-Warning 'нет базы для проверки'
    } else {
        & $checker $db | Out-Host
        if ($LASTEXITCODE -ne 0) { Add-Problem 'integrity_check не прошёл' }
        else { Add-Ok 'integrity_check: ok' }
    }
}

Write-Host ''
if ($problems.Count -gt 0) {
    Write-Host ('Проблемы: ' + $problems.Count + ', предупреждения: ' + $warnings.Count)
    exit 1
}
Write-Host ('Проблем нет, предупреждений: ' + $warnings.Count)
exit 0
