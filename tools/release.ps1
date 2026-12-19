param(
    [string]$Version,
    [int]$Keep = 5,
    [string]$Notes = "",
    [switch]$CleanOnly,
    [switch]$NoPublish,
    [string]$Rollback = "",
    [switch]$SkipPush
)

$ErrorActionPreference = 'Stop'
$root = [IO.Path]::GetFullPath((Join-Path $PSScriptRoot '..'))
$dist = Join-Path $root 'dist'
$releases = Join-Path $dist 'releases'
$prodBuild = Join-Path $dist 'Triada-prod\build.json'

# Всё, что удаляем, обязано лежать внутри папки проекта.
function Remove-ProjectPath([string]$Path) {
    $full = [IO.Path]::GetFullPath($Path)
    if (-not $full.StartsWith($dist, [StringComparison]::OrdinalIgnoreCase)) {
        throw "Отказ: путь вне dist: $full"
    }
    if ($full -eq $dist) { throw "Отказ: попытка удалить dist целиком" }
    if (Test-Path -LiteralPath $full) {
        Remove-Item -LiteralPath $full -Recurse -Force
    }
}

function Get-CurrentVersion {
    if (Test-Path -LiteralPath $prodBuild) {
        $v = (Get-Content -LiteralPath $prodBuild -Raw | ConvertFrom-Json).version
        if ($v) { return [string]$v }
    }
    return '1.0.0'
}

function Step-Version([string]$v) {
    if ($v -notmatch '^\d+\.\d+\.\d+$') { throw "Версия должна быть вида 1.2.3, получено: $v" }
    $p = $v.Split('.') | ForEach-Object { [int]$_ }
    return "$($p[0]).$($p[1]).$($p[2] + 1)"
}

# Уборка временных каталогов и тестовых сборок; production, dev-сборка и копии не трогаются.
function Invoke-Cleanup {
    $keepNames = @('Triada', 'Triada-prod', 'web', 'releases', '_backup')
    $patterns = @('_publish-*', '_e2e*', '_*-test', '_migration-test', '_release-stage-*', '_manager-stage-*', '_smoke*')
    $removed = 0
    foreach ($p in $patterns) {
        Get-ChildItem -LiteralPath $dist -Filter $p -Force -ErrorAction SilentlyContinue | ForEach-Object {
            if ($keepNames -notcontains $_.Name) {
                Write-Host ("  убираю " + $_.Name)
                Remove-ProjectPath $_.FullName
                $removed++
            }
        }
    }
    return $removed
}

# В dist\releases держим только последние $Keep архивов релизов.
function Invoke-PruneReleases([int]$limit) {
    if (-not (Test-Path -LiteralPath $releases)) { return 0 }
    $all = Get-ChildItem -LiteralPath $releases -Filter 'Triada-*.zip' -File |
        ForEach-Object {
            if ($_.Name -match '^Triada-(\d+)\.(\d+)\.(\d+)\.zip$') {
                [pscustomobject]@{
                    File = $_
                    Key = [version]"$($Matches[1]).$($Matches[2]).$($Matches[3])"
                }
            }
        } | Sort-Object Key
    $extra = $all.Count - $limit
    if ($extra -le 0) { return 0 }
    $all | Select-Object -First $extra | ForEach-Object {
        Write-Host ("  удаляю старый релиз " + $_.File.Name)
        Remove-ProjectPath $_.File.FullName
    }
    return $extra
}

if (-not (Test-Path -LiteralPath $releases)) {
    New-Item -ItemType Directory -Path $releases | Out-Null
}

if ($CleanOnly) {
    Write-Host "Уборка временных файлов в dist..."
    $n = Invoke-Cleanup
    $p = Invoke-PruneReleases $Keep
    Write-Host ("Готово: удалено каталогов/файлов временных сборок: $n, старых релизов: $p")
    Write-Host ("Архивы релизов: " + $releases)
    exit 0
}

if ($Rollback) {
    & (Join-Path $PSScriptRoot 'rollback.ps1') -Version $Rollback
    exit $LASTEXITCODE
}

if (-not $Version) {
    $Version = Step-Version (Get-CurrentVersion)
    Write-Host ("Версия не указана — беру следующую: " + $Version)
}
if ($Version -notmatch '^\d+\.\d+\.\d+$') { throw "Версия должна быть вида 1.2.3, получено: $Version" }

$zip = Join-Path $releases ("Triada-" + $Version + ".zip")
$stage = Join-Path $dist ("_release-stage-" + $Version)
$managerStage = Join-Path $dist ("_manager-stage-" + $Version)

Write-Host ("Релиз " + $Version)
if (Test-Path -LiteralPath $stage) { Remove-ProjectPath $stage }
if (Test-Path -LiteralPath $managerStage) { Remove-ProjectPath $managerStage }
Write-Host "1/8  уборка временных файлов..."
Invoke-Cleanup | Out-Null

Write-Host "2/8  сборка Windows x64 (self-contained)..."
& dotnet publish (Join-Path $root 'Triada.Server\Triada.Server.csproj') -c Release -r win-x64 --self-contained true -p:Version=$Version -o $stage
if ($LASTEXITCODE -ne 0) { throw "Сборка не удалась (код $LASTEXITCODE)" }

Write-Host "3/8  сборка менеджера Triada.Manager.exe (self-contained, одним файлом)..."
& dotnet publish (Join-Path $root 'Triada.Manager\Triada.Manager.csproj') -c Release -r win-x64 --self-contained true -p:PublishSingleFile=true -p:DebugType=None -p:DebugSymbols=false -p:Version=$Version -o $managerStage
if ($LASTEXITCODE -ne 0) { throw "Сборка менеджера не удалась (код $LASTEXITCODE)" }
$managerExe = Join-Path $managerStage 'Triada.Manager.exe'
if (-not (Test-Path -LiteralPath $managerExe)) { throw "Менеджер не собрался: нет " + $managerExe }
Copy-Item -LiteralPath $managerExe -Destination (Join-Path $stage 'Triada.Manager.exe') -Force
Remove-ProjectPath $managerStage

# Файлы запуска установки. Без server.cmd чистая установка из ZIP не может
# поставить и запустить службу.
foreach ($name in @('server.cmd', 'releases.cmd', 'releases.ps1')) {
    $source = Join-Path $PSScriptRoot $name
    if (-not (Test-Path -LiteralPath $source)) { throw "Нет файла запуска: " + $source }
    Copy-Item -LiteralPath $source -Destination (Join-Path $stage $name) -Force
}
# config.cmd — файл конкретной установки (порт, внешний адрес, ключи копий):
# в пакет его не кладём, иначе распаковка обновления затирает настройки.
# Вместо него — образец, из которого server.cmd создаёт config.cmd при чистой установке.
$configSample = Join-Path $PSScriptRoot 'config.cmd'
if (-not (Test-Path -LiteralPath $configSample)) { throw "Нет образца настроек: " + $configSample }
Copy-Item -LiteralPath $configSample -Destination (Join-Path $stage 'config.sample.cmd') -Force
# releases.ps1 берёт пути и проверку каталога из общего модуля.
$libSource = Join-Path $PSScriptRoot 'lib\triada.ps1'
if (-not (Test-Path -LiteralPath $libSource)) { throw "Нет общего модуля: " + $libSource }
New-Item -ItemType Directory -Path (Join-Path $stage 'lib') -Force | Out-Null
Copy-Item -LiteralPath $libSource -Destination (Join-Path $stage 'lib\triada.ps1') -Force

Set-Content -LiteralPath (Join-Path $stage 'build.json') -Value ('{"version":"' + $Version + '"}') -Encoding ascii

# Имя кеша оболочки привязано к версии: после обновления браузер берёт свежие файлы.
$swPath = Join-Path $stage 'wwwroot\sw.js'
if (-not (Test-Path -LiteralPath $swPath)) { throw "Нет файла оболочки: " + $swPath }
$swText = [IO.File]::ReadAllText($swPath, [Text.Encoding]::UTF8)
if ($swText -notmatch "const CACHE = '[^']*';") { throw "В sw.js не найдена строка CACHE" }
$swText = ([regex]"const CACHE = '[^']*';").Replace($swText, "const CACHE = 'triada-" + $Version + "';", 1)
[IO.File]::WriteAllText($swPath, $swText, (New-Object System.Text.UTF8Encoding($false)))

Write-Host ("4/8  архив dist\releases\Triada-" + $Version + ".zip ...")
if (Test-Path -LiteralPath $zip) { Remove-Item -LiteralPath $zip -Force }
Compress-Archive -Path (Join-Path $stage '*') -DestinationPath $zip -CompressionLevel Optimal -Force

# Заметки к релизу: менеджер подхватывает их при публикации на сервере обновлений.
$notesPath = Join-Path $releases ('Triada-' + $Version + '.notes.txt')
if ($Notes -and $Notes.Trim().Length -gt 0) {
    Set-Content -LiteralPath $notesPath -Value $Notes.Trim() -Encoding utf8
    Write-Host ('  заметки к релизу: ' + $notesPath)
}

if (-not $NoPublish -and -not $SkipPush) {
    Write-Host "5/8  отправка коммита в origin..."
    & git -C $root push origin HEAD
    if ($LASTEXITCODE -ne 0) { throw "Не удалось отправить коммит в origin (код $LASTEXITCODE)" }
}

Write-Host "6/8  очистка сцены и старых версий..."
Remove-ProjectPath $stage
$pruned = Invoke-PruneReleases $Keep

if (-not $NoPublish) {
    Write-Host "7/8  публикация: локальный каталог и GitHub..."
    & (Join-Path $PSScriptRoot publish.ps1) -Version $Version -Notes $Notes
    Write-Host "8/8  проверка публикации..."
    & (Join-Path $PSScriptRoot verify-release.ps1) -Version $Version
    if ($LASTEXITCODE -ne 0) { throw "Проверка публикации не удалась (код $LASTEXITCODE)" }
}

$size = [math]::Round((Get-Item -LiteralPath $zip).Length / 1MB, 1)
Write-Host ""
Write-Host ("Готово: " + $zip + " (" + $size + " МБ)")
Write-Host ("Храним последние " + $Keep + " версий; удалено старых: " + $pruned)
