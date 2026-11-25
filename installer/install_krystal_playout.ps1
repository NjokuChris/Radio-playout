<#
.SYNOPSIS
    Krystal Playout — Production Windows Installer & Service Registration Script
    Developer: Krystal Technologies
    Tagline: SMART SOLUTIONS | SECURE FUTURE
#>

param(
    [string]$InstallDir = "C:\Program Files\KrystalTechnologies\KrystalPlayout",
    [switch]$SkipServiceRegistration
)

$ErrorActionPreference = "Stop"

Write-Host "==================================================================" -ForegroundColor Cyan
Write-Host "  KRYSTAL PLAYOUT — PRODUCTION DEPLOYMENT & SERVICE INSTALLER     " -ForegroundColor Cyan
Write-Host "  Developer: Krystal Technologies                                 " -ForegroundColor Cyan
Write-Host "==================================================================" -ForegroundColor Cyan

$dotnet = if (Get-Command dotnet -ErrorAction SilentlyContinue) { "dotnet" } else { "$env:USERPROFILE\.dotnet\dotnet.exe" }
$repoRoot = Split-Path -Parent $PSScriptRoot

Write-Host "[1/4] Publishing KrystalPlayout.Service (Windows Worker Service)..." -ForegroundColor Yellow
& $dotnet publish "$repoRoot\src\KrystalPlayout.Service\KrystalPlayout.Service.csproj" -c Release -r win-x64 --self-contained false -o "$InstallDir\Service"

Write-Host "[2/4] Publishing KrystalPlayout.Desktop (WPF Studio Workstation)..." -ForegroundColor Yellow
& $dotnet publish "$repoRoot\src\KrystalPlayout.Desktop\KrystalPlayout.Desktop.csproj" -c Release -r win-x64 --self-contained false -o "$InstallDir\Studio"

if (-not $SkipServiceRegistration) {
    $serviceName = "KrystalPlayoutService"
    $serviceExe = "$InstallDir\Service\KrystalPlayout.Service.exe"

    Write-Host "[3/4] Registering Windows Background Service '$serviceName' with Automatic Recovery..." -ForegroundColor Yellow
    if (Get-Service -Name $serviceName -ErrorAction SilentlyContinue) {
        Stop-Service -Name $serviceName -Force -ErrorAction SilentlyContinue
        sc.exe delete $serviceName | Out-Null
        Start-Sleep -Seconds 2
    }

    sc.exe create $serviceName binPath= "`"$serviceExe`"" start= auto DisplayName= "Krystal Playout Broadcast Automation Service" | Out-Null
    sc.exe description $serviceName "24/7 Radio Automation, Audio Playout, Scheduling, and Krystal RTMS Synchronization Service by Krystal Technologies." | Out-Null
    # Configure automatic restart on service failure (restart after 5 seconds)
    sc.exe failure $serviceName reset= 86400 actions= restart/5000/restart/5000/restart/10000 | Out-Null

    Start-Service -Name $serviceName
    Write-Host "Service '$serviceName' started and configured for 24/7 automatic recovery." -ForegroundColor Green
}

Write-Host "[4/4] Installation Complete! Studio executable is located at:" -ForegroundColor Green
Write-Host "      $InstallDir\Studio\KrystalPlayout.Desktop.exe" -ForegroundColor White

