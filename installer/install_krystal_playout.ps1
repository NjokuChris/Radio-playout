<#
.SYNOPSIS
    Krystal Playout - Production Deployment & Windows Service Installer (Pre-Staged Self-Contained Only)
    Developer: Krystal Technologies
    Tagline: SMART SOLUTIONS | SECURE FUTURE
#>

param(
    [string]$InstallDir = "C:\Program Files\KrystalTechnologies\KrystalPlayout",
    [string]$StageDir = "",
    [int]$ServicePort = 5188,
    [string]$ServiceAccount = "",
    [string]$ServicePassword = "",
    [switch]$SkipServiceRegistration,
    [switch]$AllowServiceReplace,
    [switch]$VerifyOnly
)

$ErrorActionPreference = "Stop"

$repoRoot = Split-Path -Parent $PSScriptRoot
if ([string]::IsNullOrWhiteSpace($StageDir)) {
    $StageDir = Join-Path $repoRoot "artifacts\release_p2_win-x64"
}
$rollbackDir = Join-Path $repoRoot "artifacts\_rollback\pre_p1_20261210"
$programDataDir = "C:\ProgramData\KrystalTechnologies\KrystalPlayout"
$serviceName = "KrystalPlayoutService"
$mutexName = "KrystalPlayoutService_SingleInstance_v1"

Write-Host "==================================================================" -ForegroundColor Cyan
Write-Host "  KRYSTAL PLAYOUT - STAGED PRODUCTION SERVICE INSTALLER           " -ForegroundColor Cyan
Write-Host "  Mode: $(if ($VerifyOnly) { 'VERIFY-ONLY (No File/SCM Changes)' } else { 'DEPLOYMENT INSTALL' })" -ForegroundColor Cyan
Write-Host "==================================================================" -ForegroundColor Cyan

# 1. Elevation check (required for Program Files writes and SCM service registration when not in -VerifyOnly mode)
$identity = [Security.Principal.WindowsIdentity]::GetCurrent()
$principal = [Security.Principal.WindowsPrincipal]::new($identity)
$isAdmin = $principal.IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)
if (-not $VerifyOnly -and -not $isAdmin) {
    throw "BLOCKED: Elevated Administrator PowerShell is required for deployment into '$InstallDir' and SCM registration."
}
Write-Host "[1/6] Privileges: User=$($identity.Name) | IsAdministrator=$isAdmin" -ForegroundColor Green

# 2. Verify staged self-contained win-x64 artifacts exist & do not depend on system or user-profile .NET SDKs
$stagedService = Join-Path $StageDir "Service"
$stagedStudio = Join-Path $StageDir "Studio"
$requiredServiceFiles = @(
    "KrystalPlayout.Service.exe",
    "KrystalPlayout.Service.dll",
    "KrystalPlayout.Service.runtimeconfig.json",
    "coreclr.dll",
    "hostfxr.dll",
    "e_sqlite3.dll"
)
$requiredStudioFiles = @(
    "KrystalPlayout.Desktop.exe",
    "KrystalPlayout.Desktop.dll",
    "KrystalPlayout.Desktop.runtimeconfig.json",
    "coreclr.dll",
    "wpfgfx_cor3.dll"
)

foreach ($f in $requiredServiceFiles) {
    $p = Join-Path $stagedService $f
    if (-not (Test-Path $p -PathType Leaf)) {
        throw "BLOCKED: Required staged Service artifact missing: '$p'. Stage self-contained win-x64 build first."
    }
}
foreach ($f in $requiredStudioFiles) {
    $p = Join-Path $stagedStudio $f
    if (-not (Test-Path $p -PathType Leaf)) {
        throw "BLOCKED: Required staged Studio artifact missing: '$p'. Stage self-contained win-x64 build first."
    }
}

$svcRuntimeCfg = Get-Content (Join-Path $stagedService "KrystalPlayout.Service.runtimeconfig.json") -Raw | ConvertFrom-Json
$deskRuntimeCfg = Get-Content (Join-Path $stagedStudio "KrystalPlayout.Desktop.runtimeconfig.json") -Raw | ConvertFrom-Json
if ($null -eq $svcRuntimeCfg.runtimeOptions.includedFrameworks -or $svcRuntimeCfg.runtimeOptions.includedFrameworks.Count -eq 0) {
    throw "BLOCKED: Staged KrystalPlayout.Service is NOT self-contained (missing includedFrameworks)."
}
if ($null -eq $deskRuntimeCfg.runtimeOptions.includedFrameworks -or $deskRuntimeCfg.runtimeOptions.includedFrameworks.Count -eq 0) {
    throw "BLOCKED: Staged KrystalPlayout.Desktop is NOT self-contained (missing includedFrameworks)."
}
Write-Host "[2/6] Staged Self-Contained Packages Verified: '$StageDir'" -ForegroundColor Green

# 3. Verify original P0 rollback snapshot remains intact and destination path is valid (never touch rollback snapshot)
$requiredRollbackPaths = @(
    (Join-Path $rollbackDir "ServiceClean3\KrystalPlayout.Service.dll"),
    (Join-Path $rollbackDir "StudioApp15\KrystalPlayout.Desktop.dll"),
    (Join-Path $rollbackDir "Data\krystal_playout.db")
)
foreach ($rp in $requiredRollbackPaths) {
    if (-not (Test-Path $rp -PathType Leaf)) {
        throw "BLOCKED: Pre-P1 rollback snapshot asset missing: '$rp'."
    }
}
if ([System.IO.Path]::GetFullPath($InstallDir).TrimEnd('\') -eq [System.IO.Path]::GetFullPath($rollbackDir).TrimEnd('\')) {
    throw "BLOCKED: InstallDir cannot point inside the immutable rollback snapshot directory."
}
if (-not (Test-Path $programDataDir -PathType Container)) {
    throw "BLOCKED: Expected production data directory missing: '$programDataDir'."
}
Write-Host "[3/6] Rollback Snapshot & Data Directory Verified Intact" -ForegroundColor Green

# 4. Pre-flight conflict checks - NEVER silently terminate an active broadcast process or running service
$conflicts = [System.Collections.Generic.List[string]]::new()

$existingSvc = Get-Service -Name $serviceName -ErrorAction SilentlyContinue
if ($existingSvc) {
    if ($existingSvc.Status -ne [System.ServiceProcess.ServiceControllerStatus]::Stopped) {
        $conflicts.Add("Registered Windows Service '$serviceName' is currently '$($existingSvc.Status)'. Stop it cleanly during a maintenance window before deploying.")
    }
    elseif (-not $SkipServiceRegistration -and -not $AllowServiceReplace) {
        $conflicts.Add("Registered Windows Service '$serviceName' already exists (Status=$($existingSvc.Status)). Re-run with -AllowServiceReplace during maintenance window to update registration.")
    }
}

$runningProcs = Get-Process -Name "KrystalPlayout.Service", "KrystalPlayout.Desktop" -ErrorAction SilentlyContinue
foreach ($proc in $runningProcs) {
    $procPath = try { $proc.Path } catch { "<path unavailable>" }
    $conflicts.Add("Active process detected: $($proc.ProcessName) (PID=$($proc.Id), Path='$procPath'). Close UI / confirm off-air stop cleanly first.")
}

$portListeners = Get-NetTCPConnection -LocalPort $ServicePort -State Listen -ErrorAction SilentlyContinue
if ($portListeners) {
    foreach ($l in $portListeners) {
        $conflicts.Add("TCP port $ServicePort is already bound in LISTEN state (OwningProcess PID=$($l.OwningProcess)).")
    }
}

$heldMutex = $null
if ([System.Threading.Mutex]::TryOpenExisting($mutexName, [ref]$heldMutex)) {
    try { $heldMutex.Dispose() } catch {}
    $conflicts.Add("Single-instance mutex '$mutexName' is currently held by another KrystalPlayout.Service instance.")
}

if ($conflicts.Count -gt 0) {
    Write-Host "[4/6] CONFLICT CHECK FAILED - Deployment aborted cleanly without modifying processes, files, or SCM:" -ForegroundColor Red
    foreach ($c in $conflicts) {
        Write-Host "      - $c" -ForegroundColor Red
    }
    exit 2
}
Write-Host "[4/6] Conflict Checks Passed: No conflicting SCM service, standalone processes, port $ServicePort listener, or mutex." -ForegroundColor Green

if ($VerifyOnly) {
    Write-Host "[5/6] VerifyOnly: Skipping file copy to '$InstallDir'." -ForegroundColor Yellow
    Write-Host "[6/6] VerifyOnly: Skipping Windows Service registration." -ForegroundColor Yellow
    Write-Host "VERIFY-ONLY PASSED: Installer pre-flight checks clean." -ForegroundColor Green
    exit 0
}

# 5. Copy pre-built staged publish outputs cleanly into InstallDir
$destService = Join-Path $InstallDir "Service"
$destStudio = Join-Path $InstallDir "Studio"
New-Item -ItemType Directory -Path $destService -Force | Out-Null
New-Item -ItemType Directory -Path $destStudio -Force | Out-Null

Write-Host "[5/6] Copying staged self-contained packages to '$InstallDir'..." -ForegroundColor Yellow
Copy-Item -Path (Join-Path $stagedService "*") -Destination $destService -Recurse -Force
Copy-Item -Path (Join-Path $stagedStudio "*") -Destination $destStudio -Recurse -Force

# 6. Register Windows Service cleanly (no force kill; stopped state already verified in pre-flight)
if (-not $SkipServiceRegistration) {
    $serviceExe = Join-Path $destService "KrystalPlayout.Service.exe"
    Write-Host "[6/6] Registering Windows Background Service '$serviceName' with Automatic Recovery..." -ForegroundColor Yellow

    if ($existingSvc) {
        sc.exe delete $serviceName | Out-Null
        if ($LASTEXITCODE -ne 0) { throw "Failed to remove existing stopped service '$serviceName' (sc exit=$LASTEXITCODE)." }
        Start-Sleep -Seconds 2
    }

    if (-not [string]::IsNullOrWhiteSpace($ServiceAccount)) {
        Write-Host "      Using interactive Windows account '$ServiceAccount' for full WASAPI/Mic/PFL device access..." -ForegroundColor Cyan
        sc.exe create $serviceName binPath= "`"$serviceExe`"" start= auto obj= $ServiceAccount password= $ServicePassword DisplayName= "Krystal Playout Broadcast Automation Service" | Out-Null
    }
    else {
        sc.exe create $serviceName binPath= "`"$serviceExe`"" start= auto DisplayName= "Krystal Playout Broadcast Automation Service" | Out-Null
    }
    if ($LASTEXITCODE -ne 0) { throw "Failed to register service '$serviceName' (sc exit=$LASTEXITCODE)." }

    sc.exe description $serviceName "24/7 Radio Automation, Audio Playout, Scheduling, and Krystal RTMS Synchronization Service by Krystal Technologies." | Out-Null
    sc.exe failure $serviceName reset= 86400 actions= restart/5000/restart/5000/restart/10000 | Out-Null

    Write-Host "Service '$serviceName' registered and configured for 24/7 automatic recovery. Start explicitly via 'Start-Service $serviceName'." -ForegroundColor Green
} else {
    Write-Host "[6/6] Service registration skipped (-SkipServiceRegistration)." -ForegroundColor Yellow
}

Write-Host "Deployment Staging Complete. Studio Executable: $(Join-Path $destStudio 'KrystalPlayout.Desktop.exe')" -ForegroundColor Green
