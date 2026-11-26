@echo off
title KRYSTAL PLAYOUT - Local Launcher
echo ==================================================================
echo   KRYSTAL PLAYOUT - BROADCAST AUTOMATION WORKSTATION
echo   Developer: Krystal Technologies
echo ==================================================================
echo.

set DOTNET_ROOT=%USERPROFILE%\.dotnet
set PATH=%DOTNET_ROOT%;%PATH%
set DOTNET_EXE=%DOTNET_ROOT%\dotnet.exe

echo [1/3] Building Krystal Playout Service and Studio (Clean Production Build)...
"%DOTNET_EXE%" build "%~dp0src\KrystalPlayout.Service\KrystalPlayout.Service.csproj" -c Release -o "%~dp0artifacts\ServiceClean3" --no-restore
"%DOTNET_EXE%" build "%~dp0src\KrystalPlayout.Desktop\KrystalPlayout.Desktop.csproj" -c Release -o "%~dp0artifacts\StudioApp14" --no-restore

echo [2/3] Ensuring Krystal Playout Independent Background Service is running (http://127.0.0.1:5188)...
tasklist /FI "IMAGENAME eq KrystalPlayout.Service.exe" 2>NUL | find /I /N "KrystalPlayout.Service.exe">NUL
if "%ERRORLEVEL%"=="0" (
    echo Background Service is already running.
) else (
    start "Krystal Playout Background Service" /MIN "%~dp0artifacts\ServiceClean3\KrystalPlayout.Service.exe"
    timeout /t 2 /nobreak >nul
)

echo [3/3] Launching Krystal Playout On-Air Studio Workstation...
start "Krystal Playout Studio" "%~dp0artifacts\StudioApp14\KrystalPlayout.Desktop.exe"

echo.
echo Both the Background Service and Desktop Studio are now running!




