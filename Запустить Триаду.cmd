@echo off
chcp 65001 >nul
setlocal enabledelayedexpansion

cd /d "%~dp0"

if exist "dist\Triada\Triada.exe" goto dist

where dotnet >nul 2>nul
if errorlevel 1 goto nodig

echo Запуск из исходников (нужен .NET 9 SDK)...
cd /d "%~dp0Triada.Server"
dotnet run -c Release
goto end

:dist
echo Запуск ТриадА...
cd /d "%~dp0dist\Triada"
Triada.exe
goto end

:nodig
echo.
echo Не найдено ни готовой сборки (dist\Triada\Triada.exe),
echo ни установленного .NET 9 SDK.
echo.
echo Установите .NET 9 SDK с https://microsoft.com
echo либо распакуйте готовую папку dist\Triada рядом с этим файлом.
echo.
pause
exit /b 1

:end
if %errorlevel% gtr 0 (
    echo.
    echo Приложение завершилось с ошибкой. Код: !errorlevel!
    pause
)
