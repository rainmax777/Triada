[CmdletBinding()]
param()

# Проверки скриптов: разбор всех .ps1 в tools, правило выбора папки данных и
# проверка целостности каталога релизов на временном каталоге.
# Ничего не меняет в рабочих файлах.
$ErrorActionPreference = 'Stop'
$root = [IO.Path]::GetFullPath((Join-Path $PSScriptRoot '..\..'))
. (Join-Path $root 'tools\lib\triada.ps1')

$failed = 0
function Check([string]$name, [bool]$ok, [string]$detail = '') {
    if ($ok) { Write-Host ('  [ ok ] ' + $name) }
    else { Write-Host ('  [fail] ' + $name + ' ' + $detail); $script:failed++ }
}

Write-Host '== разбор скриптов'
foreach ($file in (Get-ChildItem -LiteralPath (Join-Path $root 'tools') -Filter '*.ps1' -File)) {
    $tokens = $null
    $errors = $null
    [void][System.Management.Automation.Language.Parser]::ParseFile($file.FullName, [ref]$tokens, [ref]$errors)
    Check ('parse ' + $file.Name) ($errors.Count -eq 0) (($errors | ForEach-Object { $_.Message }) -join '; ')
}

Write-Host '== папка данных'
$app = Join-Path $env:TEMP 'triada-app'
$machine = Get-TriadaMachineDataDir
$saved = $env:TRIADA_DATA_DIR
try {
    if ($machine) {
        # На этой машине переменная уровня компьютера задана: она и главнее.
        Check 'переменная уровня компьютера главнее' `
            ((Resolve-TriadaDataDir $app) -eq [IO.Path]::GetFullPath($machine))
    } else {
        $env:TRIADA_DATA_DIR = $null
        Check 'по умолчанию <app>\data' ((Resolve-TriadaDataDir $app) -eq (Join-Path $app 'data'))

        $custom = Join-Path $env:TEMP 'triada-data-test'
        $env:TRIADA_DATA_DIR = $custom
        Check 'TRIADA_DATA_DIR процесса' ((Resolve-TriadaDataDir $app) -eq [IO.Path]::GetFullPath($custom))

        $env:TRIADA_DATA_DIR = ' ' + $custom + ' '
        Check 'пробелы вокруг пути' ((Resolve-TriadaDataDir $app) -eq [IO.Path]::GetFullPath($custom))
    }

    $base = Join-Path $env:TEMP 'triada-data-test'
    Check 'каталог релизов по умолчанию' ((Resolve-TriadaReleasesDir $app $base '') -eq (Join-Path $base 'releases'))
    Check 'относительный ReleasesDir' `
        ((Resolve-TriadaReleasesDir $app $base 'rel') -eq [IO.Path]::GetFullPath((Join-Path $app 'rel')))
}
finally { $env:TRIADA_DATA_DIR = $saved }

Write-Host '== каталог релизов'
$stage = Join-Path $env:TEMP ('triada-tests-' + [guid]::NewGuid().ToString('N'))
try {
    $files = Join-Path $stage 'files'
    New-Item -ItemType Directory -Path $files -Force | Out-Null
    $good = Join-Path $files 'Triada-1.2.3.zip'
    [IO.File]::WriteAllText($good, 'good')
    $goodSha = (Get-FileHash -LiteralPath $good -Algorithm SHA256).Hash.ToUpperInvariant()
    $goodSize = (Get-Item -LiteralPath $good).Length
    [IO.File]::WriteAllText((Join-Path $files 'Triada-1.2.2.zip'), 'bad')
    [IO.File]::WriteAllText((Join-Path $files 'Triada-9.9.9.zip'), 'extra')

    $entries = @(
        [ordered]@{ version = '1.2.3'; file = 'Triada-1.2.3.zip'; sizeBytes = $goodSize; sha256 = $goodSha }
        [ordered]@{ version = '1.2.2'; file = 'Triada-1.2.2.zip'; sizeBytes = 3; sha256 = ('A' * 64) }
        [ordered]@{ version = '1.2.1'; file = 'Triada-1.2.1.zip'; sizeBytes = 5; sha256 = ('B' * 64) }
    )
    $feed = [ordered]@{ name = 'Triada'; latest = '1.2.3'; releases = $entries } | ConvertTo-Json -Depth 5
    [IO.File]::WriteAllText((Join-Path $stage 'releases.json'), $feed, (New-Object Text.UTF8Encoding($false)))

    $check = Test-TriadaCatalog $stage
    Check 'каталог прочитан' $check.Exists
    Check 'версий 3' ($check.Count -eq 3) ('получено ' + $check.Count)
    Check 'нет файла 1.2.1' ($check.Missing -contains '1.2.1') ($check.Missing -join ',')
    Check 'не сходится SHA256 1.2.2' ($check.Mismatched -contains '1.2.2') ($check.Mismatched -join ',')
    Check 'лишний архив найден' ($check.Orphans -contains 'Triada-9.9.9.zip') ($check.Orphans -join ',')
    Check 'хорошая версия в порядке' `
        (-not ($check.Missing -contains '1.2.3') -and -not ($check.Mismatched -contains '1.2.3'))
}
finally {
    if (Test-Path -LiteralPath $stage) { Remove-Item -LiteralPath $stage -Recurse -Force }
}

Write-Host ''
if ($failed -gt 0) { Write-Host ('Проверки не прошли: ' + $failed); exit 1 }
Write-Host 'Все проверки прошли'
exit 0
