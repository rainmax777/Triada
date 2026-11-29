@echo off
chcp 65001 >nul
setlocal
cd /d "%~dp0"

where dotnet >nul 2>nul
if errorlevel 1 (
  echo Не найден .NET 9 SDK. Установите его: https://dotnet.microsoft.com/download
  pause
  exit /b 1
)

echo Сборка ТриадА для Windows (x64, без установки .NET на целевой ПК)...
dotnet publish "Triada.Server\Triada.Server.csproj" -c Release -r win-x64 --self-contained true -o "dist\Triada"
if errorlevel 1 (
  echo.
  echo Сборка не удалась.
  pause
  exit /b 1
)

echo.
echo Готово: dist\Triada\Triada.exe
echo Запуск: "Запустить Триаду.cmd" или dist\Triada\Triada.exe
pause
