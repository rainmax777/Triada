@echo off
chcp 65001 >nul
setlocal
cd /d "%~dp0"

echo 1/2  Windows-версия (self-contained, без .NET на ПК)...
dotnet publish "Triada.Server\Triada.Server.csproj" -c Release -r win-x64 --self-contained true -o "dist\Triada"
if errorlevel 1 goto fail

echo.
echo 2/2  Веб-версия (для хостинга)...
dotnet publish "Triada.Server\Triada.Server.csproj" -c Release -o "dist\web"
if errorlevel 1 goto fail

powershell -NoProfile -Command "Compress-Archive -Path 'dist\web\*' -DestinationPath 'dist\Triada-web.zip' -Force" >nul 2>nul

echo.
echo Готово:
echo   dist\Triada\Triada.exe   — локальная версия для Windows
echo   dist\web                 — веб-версия (DEPLOY-WEB.md)
echo   dist\Triada-web.zip      — архив веб-версии
pause
exit /b 0

:fail
echo.
echo Сборка не удалась.
pause
exit /b 1
