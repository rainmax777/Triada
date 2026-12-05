[CmdletBinding(SupportsShouldProcess = $true)]
param(
    [string]$NewDataDir = '',
    [string]$ServiceName = 'TriadaSchoolServer',
    [int]$Port = 5080,
    [int]$HealthSeconds = 300
)

$ErrorActionPreference = 'Stop'
$root = [IO.Path]::GetFullPath((Join-Path $PSScriptRoot '..'))
$app = Join-Path $root 'dist\Triada-prod'
$oldData = Join-Path $app 'data'
$log = Join-Path $root 'data-move.log'
if (-not $NewDataDir) { $NewDataDir = Join-Path $root 'TriadaData' }
$NewDataDir = [IO.Path]::GetFullPath($NewDataDir)
$healthUrl = "http://127.0.0.1:$Port/api/health"

function Write-Step([string]$text) {
    $line = '[{0}] {1}' -f (Get-Date -Format 'yyyy-MM-dd HH:mm:ss'), $text
    Write-Host $line
    # -WhatIf ничего не пишет, включая журнал переноса
    if (-not $WhatIfPreference) {
        Add-Content -LiteralPath $log -Value $line -Encoding UTF8
    }
}

function Wait-Health([int]$seconds) {
    $until = (Get-Date).AddSeconds($seconds)
    while ((Get-Date) -lt $until) {
        try {
            $health = Invoke-RestMethod -Uri $healthUrl -TimeoutSec 3
            if ($health.ok) { return $health }
        }
        catch { }
        Start-Sleep -Seconds 2
    }
    return $null
}

function Start-ServiceAndWait {
    & sc.exe start $ServiceName | Out-Null
    $until = (Get-Date).AddSeconds(60)
    do {
        Start-Sleep -Milliseconds 500
        $service = Get-Service -Name $ServiceName
    } while ($service.Status -ne 'Running' -and (Get-Date) -lt $until)
    if ($service.Status -ne 'Running') { throw "Служба не запустилась: $($service.Status)" }
}

if (-not $WhatIfPreference) {
    $principal = [Security.Principal.WindowsPrincipal][Security.Principal.WindowsIdentity]::GetCurrent()
    if (-not $principal.IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)) {
        throw 'Нужны права администратора: скрипт останавливает службу и меняет переменную уровня компьютера.'
    }
}
$hasSource = Test-Path -LiteralPath (Join-Path $oldData 'triada.db')
if (-not $hasSource -and -not $WhatIfPreference) {
    throw "Нет базы: $oldData\triada.db"
}
if ([string]::Equals($NewDataDir, $oldData, [StringComparison]::OrdinalIgnoreCase)) {
    throw 'Новая папка совпадает с текущей — переносить нечего.'
}

Write-Step "перенос данных: $oldData -> $NewDataDir"

# -WhatIf показывает план и ничего не меняет: служба не останавливается.
if ($WhatIfPreference) {
    if (-not $hasSource) { Write-Step "WhatIf: базы $oldData\triada.db сейчас нет — переносить нечего" }
    Write-Step 'WhatIf: служба не останавливается, данные не копируются'
    Write-Step "WhatIf: скопировали бы $oldData -> $NewDataDir (robocopy /E)"
    Write-Step "WhatIf: проверили бы integrity_check копии базы"
    Write-Step "WhatIf: задали бы TRIADA_DATA_DIR=$NewDataDir (уровень компьютера)"
    Write-Step "WhatIf: перезапустили бы службу $ServiceName и ждали $healthUrl до $HealthSeconds с"
    Write-Step 'WhatIf: готово, изменений нет'
    exit 0
}

Write-Step 'останавливаю службу...'
& sc.exe stop $ServiceName | Out-Null
$until = (Get-Date).AddSeconds(60)
do {
    Start-Sleep -Milliseconds 500
    $service = Get-Service -Name $ServiceName -ErrorAction SilentlyContinue
} while ($service -and $service.Status -ne 'Stopped' -and (Get-Date) -lt $until)
if ($service -and $service.Status -ne 'Stopped') { throw "Служба не остановилась: $($service.Status)" }
Write-Step 'служба остановлена'

$started = $false
try {
    New-Item -ItemType Directory -Path $NewDataDir -Force | Out-Null
    & robocopy $oldData $NewDataDir /E /COPY:DAT /R:2 /W:2 /NFL /NDL /NJH /NJS /NP | Out-Null
    $rc = $LASTEXITCODE
    if ($rc -ge 8) { throw "robocopy не смог скопировать данные (код $rc)" }

    $dbCheck = Join-Path $root 'tools\Triada.DbCheck\bin\Release\net9.0\Triada.DbCheck.exe'
    if (Test-Path -LiteralPath $dbCheck) {
        & $dbCheck (Join-Path $NewDataDir 'triada.db') | Out-Host
        if ($LASTEXITCODE -ne 0) { throw 'Копия базы не прошла integrity_check' }
    }
    else {
        Write-Step 'предупреждение: Triada.DbCheck не собран, проверка целостности пропущена'
    }

    [Environment]::SetEnvironmentVariable('TRIADA_DATA_DIR', $NewDataDir, 'Machine')
    Write-Step "TRIADA_DATA_DIR=$NewDataDir (уровень компьютера)"

    Start-ServiceAndWait
    $started = $true
    $health = Wait-Health $HealthSeconds
    if ($null -eq $health) { throw "Сервер не ответил на новой папке за $HealthSeconds с" }
    Write-Step ("health: version={0}, running={1}, pid={2}" -f $health.version, $health.running, $health.pid)
    Write-Step 'готово: данные перенесены, старая папка оставлена как резервная копия'
    Write-Step "старую папку можно убрать вручную после проверки: $oldData"
}
catch {
    Write-Step ('ошибка: ' + $_.Exception.Message)
    if ($started) {
        & sc.exe stop $ServiceName | Out-Null
        Start-Sleep -Seconds 2
    }
    # возвращаем прежний путь: без переменной server.cmd снова берёт <папка сборки>\data
    [Environment]::SetEnvironmentVariable('TRIADA_DATA_DIR', $null, 'Machine')
    Write-Step 'возвращаю прежнюю папку данных и запускаю службу'
    Start-ServiceAndWait
    $health = Wait-Health $HealthSeconds
    if ($null -eq $health) {
        throw ('Откат не помог: сервер не ответил. ' + $_.Exception.Message)
    }
    Write-Step ("откат: health version={0}, running={1}, pid={2}" -f $health.version, $health.running, $health.pid)
    throw
}
