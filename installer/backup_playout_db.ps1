<#
.SYNOPSIS
    Krystal Playout - Pre-Deployment SQLite Online Backup & Integrity Verification
    Developer: Krystal Technologies
    Notes:
      - Performs a read-only SQLite online backup (sqlite3 Connection.backup)
      - Verifies PRAGMA integrity_check == 'ok' and reports PRAGMA user_version
      - Never overwrites or deletes existing backups (including verified v4 baseline)
      - Never downgrades or mutates the source database
#>

param(
    [string]$SourceDb = "C:\ProgramData\KrystalTechnologies\KrystalPlayout\krystal_playout.db",
    [string]$BackupDir = "C:\ProgramData\KrystalTechnologies\KrystalPlayout\Backups",
    [string]$Label = "pre_deployment",
    [switch]$CheckOnly
)

$ErrorActionPreference = "Stop"

if (-not (Test-Path $SourceDb -PathType Leaf)) {
    throw "BLOCKED: Source SQLite database not found: '$SourceDb'."
}

$pyCmd = Get-Command python -ErrorAction SilentlyContinue
if (-not $pyCmd) {
    throw "BLOCKED: Python (with built-in sqlite3 module) is required to run online backup & PRAGMA verification."
}

$pyCheckScript = @'
import sqlite3, sys, os
path = sys.argv[1]
conn = sqlite3.connect(f"file:{os.path.abspath(path)}?mode=ro", uri=True, timeout=10.0)
try:
    integrity = conn.execute("PRAGMA integrity_check;").fetchone()[0]
    user_ver = conn.execute("PRAGMA user_version;").fetchone()[0]
    journal = conn.execute("PRAGMA journal_mode;").fetchone()[0]
    print(f"INTEGRITY={integrity}")
    print(f"USER_VERSION={user_ver}")
    print(f"JOURNAL_MODE={journal}")
    if integrity != "ok":
        sys.exit(3)
finally:
    conn.close()
'@

if ($CheckOnly) {
    Write-Host "Verifying SQLite database read-only: '$SourceDb'" -ForegroundColor Cyan
    $out = $pyCheckScript | & $pyCmd.Source - $SourceDb
    $out | ForEach-Object { Write-Host "  $_" }
    if ($LASTEXITCODE -ne 0) {
        throw "FAILED: SQLite integrity check failed for '$SourceDb'."
    }
    Write-Host "CHECK PASSED: '$SourceDb' verified ok." -ForegroundColor Green
    exit 0
}

New-Item -ItemType Directory -Path $BackupDir -Force | Out-Null

# Preserve the existing verified v4 baseline backup if operating in default Backups folder
$v4Baseline = Join-Path $BackupDir "krystal_playout_backup_20261212_134911.db"
if (Test-Path $v4Baseline -PathType Leaf) {
    Write-Host "[Pre-Check] Existing v4 baseline preserved: '$v4Baseline'" -ForegroundColor Green
}

$timestamp = (Get-Date).ToUniversalTime().ToString("yyyyMMdd_HHmmss")
$safeLabel = ($Label -replace '[^A-Za-z0-9_-]', '_')
$destBackup = Join-Path $BackupDir "krystal_playout_${safeLabel}_${timestamp}.db"
if (Test-Path $destBackup) {
    throw "BLOCKED: Target backup file already exists (refusing overwrite): '$destBackup'."
}

$pyBackupScript = @'
import sqlite3, sys, os
src_path = os.path.abspath(sys.argv[1])
dst_path = os.path.abspath(sys.argv[2])
src = sqlite3.connect(f"file:{src_path}?mode=ro", uri=True, timeout=30.0)
dst = sqlite3.connect(dst_path)
try:
    src.backup(dst)
    dst.commit()
    integrity = dst.execute("PRAGMA integrity_check;").fetchone()[0]
    user_ver = dst.execute("PRAGMA user_version;").fetchone()[0]
    page_count = dst.execute("PRAGMA page_count;").fetchone()[0]
    print(f"BACKUP_FILE={dst_path}")
    print(f"SIZE_BYTES={os.path.getsize(dst_path)}")
    print(f"PAGE_COUNT={page_count}")
    print(f"INTEGRITY={integrity}")
    print(f"USER_VERSION={user_ver}")
    if integrity != "ok":
        sys.exit(3)
finally:
    dst.close()
    src.close()
'@

Write-Host "Creating online SQLite backup from '$SourceDb' -> '$destBackup'..." -ForegroundColor Yellow
$backupOut = $pyBackupScript | & $pyCmd.Source - $SourceDb $destBackup
$backupOut | ForEach-Object { Write-Host "  $_" }
if ($LASTEXITCODE -ne 0) {
    throw "FAILED: Backup or PRAGMA integrity_check failed for '$destBackup'."
}

Write-Host "BACKUP VERIFIED: '$destBackup' passed PRAGMA integrity_check=ok." -ForegroundColor Green
