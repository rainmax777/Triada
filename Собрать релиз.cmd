@echo off
chcp 65001 >nul
setlocal
cd /d "%~dp0"

where dotnet >nul 2>nul
if errorlevel 1 (
  echo Не найден .NET SDK. Установите его с https://microsoft.com
  pause
  exit /b 1
)

powershell -NoProfile -ExecutionPolicy Bypass -File "tools\release.ps1" %*
if errorlevel 1 (
  echo.
  echo Сборка релиза не удалась.
  pause
  exit /b 1
)

echo.
echo Архивы релизов: dist\releases
pause
exit /b 0
