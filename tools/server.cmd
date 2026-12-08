@echo off
setlocal EnableExtensions EnableDelayedExpansion
cd /d "%~dp0"

rem config.cmd — файл конкретной установки: в пакет он не входит, поэтому при чистой
rem установке создаём его из образца config.sample.cmd.
if not exist "%~dp0config.cmd" (
  if exist "%~dp0config.sample.cmd" (
    copy /y "%~dp0config.sample.cmd" "%~dp0config.cmd" >nul
    echo config.cmd created from config.sample.cmd
  ) else (
    echo config.cmd not found next to server.cmd
    if /i not "%~1"=="/quiet" pause
    exit /b 1
  )
)
call "%~dp0config.cmd"

if not defined TRIADA_PORT set "TRIADA_PORT=5080"
if not defined TRIADA_OWNER_LOGIN set "TRIADA_OWNER_LOGIN=owner"

rem Папка данных: заранее заданная TRIADA_DATA_DIR или <папка>\data (сервер создаст её сам).
if not defined TRIADA_DATA_DIR set "TRIADA_DATA_DIR=%~dp0data"

rem Owner password is created once and travels with the folder.
set "TRIADA_PW_FILE=%~dp0owner-password.txt"
if not exist "%TRIADA_PW_FILE%" (
  powershell -NoProfile -Command "$c='0123456789ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz';$p='';1..24|ForEach-Object{$p+=$c[(Get-Random -Maximum $c.Length)]};[IO.File]::WriteAllText($env:TRIADA_PW_FILE,$p+[Environment]::NewLine)"
)
if not exist "%TRIADA_PW_FILE%" (
  echo Could not create owner-password.txt
  if /i not "%~1"=="/quiet" pause
  exit /b 1
)
set "TRIADA_OWNER_PASSWORD="
set /p TRIADA_OWNER_PASSWORD=<"%TRIADA_PW_FILE%"
if not defined TRIADA_OWNER_PASSWORD (
  echo owner-password.txt is empty
  if /i not "%~1"=="/quiet" pause
  exit /b 1
)

rem Allowed host names: local ones plus TRIADA_EXTERNAL_HOST from config.cmd.
set "TRIADA_ALLOWED_HOSTS=localhost;127.0.0.1"
if defined COMPUTERNAME set "TRIADA_ALLOWED_HOSTS=!TRIADA_ALLOWED_HOSTS!;%COMPUTERNAME%"
if defined TRIADA_EXTERNAL_HOST set "TRIADA_ALLOWED_HOSTS=!TRIADA_ALLOWED_HOSTS!;%TRIADA_EXTERNAL_HOST%"

set "ASPNETCORE_ENVIRONMENT=Production"
set "TRIADA_SEED=none"
set "TRIADA_URLS=http://127.0.0.1:%TRIADA_PORT%"
set "TRIADA_TRUST_PROXY=1"

echo.
echo  Triada - production mode
echo  Local: http://localhost:%TRIADA_PORT%
if defined TRIADA_EXTERNAL_HOST echo  Public: https://%TRIADA_EXTERNAL_HOST%
echo  Login: %TRIADA_OWNER_LOGIN%, password in owner-password.txt
echo.

if /i "%~1"=="/quiet" goto quiet

"%~dp0Triada.exe" --no-browser
set "RC=%ERRORLEVEL%"
echo.
pause
exit /b %RC%

:quiet
call :rotate_log
echo [%DATE% %TIME%] start >> "%~dp0server.log"
"%~dp0Triada.exe" --no-browser >> "%~dp0server.log" 2>&1
exit /b %ERRORLEVEL%

:rotate_log
for %%A in ("%~dp0server.log") do if %%~zA GTR 5242880 (
  if exist "%~dp0server.log.1" del /q "%~dp0server.log.1"
  move /y "%~dp0server.log" "%~dp0server.log.1" >nul
)
exit /b 0
