<#
.SYNOPSIS
    Krystal Playout — Self-Contained Portable Package & ZIP Builder
    Builds a standalone Windows 10/11 (x64) distribution ZIP that runs on any PC WITHOUT needing .NET installed.
#>

param(
    [string]$PackageName = "KrystalPlayout_Portable_Win64"
)

$ErrorActionPreference = "Stop"

$dotnet = if (Get-Command dotnet -ErrorAction SilentlyContinue) { "dotnet" } else { "$env:USERPROFILE\.dotnet\dotnet.exe" }
$repoRoot = Split-Path -Parent $PSScriptRoot
$distDir = Join-Path $repoRoot "dist\$PackageName"
$zipPath = Join-Path $repoRoot "dist\$PackageName.zip"

Write-Host "==================================================================" -ForegroundColor Cyan
Write-Host "  BUILDING KRYSTAL PLAYOUT SELF-CONTAINED PORTABLE PACKAGE        " -ForegroundColor Cyan
Write-Host "==================================================================" -ForegroundColor Cyan

if (Test-Path $distDir) { Remove-Item $distDir -Recurse -Force }
if (Test-Path $zipPath) { Remove-Item $zipPath -Force }
New-Item -ItemType Directory -Force -Path $distDir | Out-Null

Write-Host "[1/4] Publishing Self-Contained Background Service (win-x64)..." -ForegroundColor Yellow
& $dotnet publish "$repoRoot\src\KrystalPlayout.Service\KrystalPlayout.Service.csproj" `
    -c Release -r win-x64 --self-contained true `
    -p:PublishSingleFile=false `
    -o "$distDir\Service"

Write-Host "[2/4] Publishing Self-Contained Studio Desktop App (win-x64)..." -ForegroundColor Yellow
& $dotnet publish "$repoRoot\src\KrystalPlayout.Desktop\KrystalPlayout.Desktop.csproj" `
    -c Release -r win-x64 --self-contained true `
    -p:PublishSingleFile=false `
    -o "$distDir\Studio"

Write-Host "[3/4] Creating One-Click Start & Stop Launchers..." -ForegroundColor Yellow

$startBat = @'
@echo off
title KRYSTAL PLAYOUT - Portable Studio Launcher
echo ==================================================================
echo   KRYSTAL PLAYOUT - BROADCAST AUTOMATION WORKSTATION
echo   Developer: Krystal Technologies (SMART SOLUTIONS ^| SECURE FUTURE)
echo ==================================================================
echo.

echo [1/2] Starting Krystal Playout Background Service (http://127.0.0.1:5188)...
powershell -NoProfile -Command "try { Invoke-RestMethod -Uri 'http://127.0.0.1:5188/api/v1/health' -TimeoutSec 2 | Out-Null; exit 0 } catch { exit 1 }"
if "%ERRORLEVEL%"=="0" (
    echo Background Service is already responding on port 5188.
) else (
    start "Krystal Playout Service" /MIN "%~dp0Service\KrystalPlayout.Service.exe"
    echo Waiting for Background Service API to initialize...
    powershell -NoProfile -Command "for ($i = 0; $i -lt 24; $i++) { Start-Sleep -Milliseconds 400; try { Invoke-RestMethod -Uri 'http://127.0.0.1:5188/api/v1/health' -TimeoutSec 1 | Out-Null; exit 0 } catch {} }; exit 0"
)

echo [2/2] Launching Krystal Playout On-Air Studio...
start "Krystal Playout Studio" "%~dp0Studio\KrystalPlayout.Desktop.exe"
'@
Set-Content -Path "$distDir\Start_Krystal_Playout.bat" -Value $startBat -Encoding ASCII

$stopBat = @'
@echo off
title Stop Krystal Playout
echo Requesting graceful shutdown (flushing broadcast logs and SQLite WAL)...
powershell -NoProfile -Command "try { Invoke-RestMethod -Method Post -Uri 'http://127.0.0.1:5188/api/v1/admin/shutdown' -TimeoutSec 3 | Out-Null } catch {}"
timeout /t 2 /nobreak >nul
tasklist /FI "IMAGENAME eq KrystalPlayout.Desktop.exe" 2>NUL | find /I /N "KrystalPlayout.Desktop.exe">NUL
if "%ERRORLEVEL%"=="0" taskkill /F /IM KrystalPlayout.Desktop.exe /T 2>nul
tasklist /FI "IMAGENAME eq KrystalPlayout.Service.exe" 2>NUL | find /I /N "KrystalPlayout.Service.exe">NUL
if "%ERRORLEVEL%"=="0" taskkill /F /IM KrystalPlayout.Service.exe /T 2>nul
echo Stopped cleanly.
pause
'@
Set-Content -Path "$distDir\Stop_Krystal_Playout.bat" -Value $stopBat -Encoding ASCII

Copy-Item "$repoRoot\README.md" -Destination "$distDir\README.md" -Force

Write-Host "[4/4] Compressing into $zipPath ..." -ForegroundColor Yellow
Compress-Archive -Path "$distDir\*" -DestinationPath $zipPath -Force

$zipInfo = Get-Item $zipPath
Write-Host ""
Write-Host "SUCCESS! Portable package created:" -ForegroundColor Green
Write-Host "  Folder : $distDir" -ForegroundColor White
Write-Host "  ZIP    : $zipPath ($([Math]::Round($zipInfo.Length / 1MB, 2)) MB)" -ForegroundColor White
