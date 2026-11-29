@echo off
chcp 65001 >nul
setlocal
cd /d "%~dp0"

dotnet publish "Triada.Server\Triada.Server.csproj" -c Release -o "dist\web"
if errorlevel 1 (
  echo.
  echo Сборка веб-версии не удалась.
  pause
  exit /b 1
)

rem архив для загрузки на хостинг (по желанию)
powershell -NoProfile -Command "Compress-Archive -Path 'dist\web\*' -DestinationPath 'dist\Triada-web.zip' -Force" >nul 2>nul

echo.
echo Готово: dist\web  (архив: dist\Triada-web.zip)
echo Подробности деплоя — в DEPLOY-WEB.md
pause
