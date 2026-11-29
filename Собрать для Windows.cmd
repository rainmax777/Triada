@echo off
chcp 65001 >nul
setlocal

cd /d "%~dp0"

where dotnet >nul 2>nul
if errorlevel 1 (
  echo "Не найден .NET SDK. Установите его: https://microsoft.com"
  pause
  exit /b 1
)

echo "Сборка ТриадА для Windows x64 (автономный режим)..."
dotnet publish "Triada.Server\Triada.Server.csproj" -c Release -r win-x64 --self-contained -p:PublishSingleFile=true -o "dist\Triada"
if errorlevel 1 (
  echo.
  echo "Сборка не удалась."
  pause
  exit /b 1
)

echo.
echo "Готово: dist\Triada\Triada.exe"
echo "Запуск: dist\Triada\Triada.exe"
pause
