# Krystal Playout — P1 Service Verification, Deployment & Rollback Procedure

**Prepared:** 2026-12-10  
**Target Service:** `KrystalPlayoutService` (`KrystalPlayout.Service.exe`)  
**Preserve Backups Before Deployment:** `c:\projects\radio_playout\artifacts\_rollback\pre_p1_20261210\` (contains P0 `ServiceClean3`, P0 `StudioApp15`, and verified online SQLite backup `Data\krystal_playout.db`).

---

## 1. Pre-Deployment Gate & Rollback Assets

- **Verified SQLite Backup:** `artifacts\_rollback\pre_p1_20261210\Data\krystal_playout.db` (copied from online WAL hot backup `C:\ProgramData\KrystalTechnologies\KrystalPlayout\Backups\krystal_playout_backup_20261210_120604.db`, 12 assets scanned, 0 missing).
- **Automated Pre-Migration Hot Backup:** `PlayoutRepository.InitializeDatabaseAsync()` automatically takes a hot backup under `C:\ProgramData\KrystalTechnologies\KrystalPlayout\Backups\pre_migration_*.db` before applying P1.3 schema migrations `v1 -> v3`.
- **Previous P0 Binaries:** Preserved verbatim in `artifacts\_rollback\pre_p1_20261210\ServiceClean3\` and `artifacts\_rollback\pre_p1_20261210\StudioApp15\`.

---

## 2. Elevated Maintenance-Window Windows Service Verification Checklist

> Run during a scheduled non-broadcast maintenance window from an **elevated (Administrator) PowerShell** prompt because Windows Service Control Manager registration (`sc.exe`) requires Administrator rights (`OpenSCManager FAILED 5: Access is denied` under non-elevated accounts).

1. **Confirm Not Actively Broadcasting & Stop Prior User-Mode P0 Process:**
   ```powershell
   $t = Invoke-RestMethod "http://127.0.0.1:5188/api/v1/telemetry"
   if ($t.status -in 1, 2) { throw "Refusing deployment while Main Deck is Playing/Crossfading." }
   Get-Process -Name "KrystalPlayout.Desktop","KrystalPlayout.Service" -ErrorAction SilentlyContinue | Stop-Process -Force
   ```
2. **Stage P1 Release Outputs & Install Windows Service (`installer\install_krystal_playout.ps1`):**
   ```powershell
   .\installer\install_krystal_playout.ps1
   Get-Service KrystalPlayoutService | Format-List Name, Status, StartType
   ```
   Verify `Status = Running`, `StartType = Automatic`, and failure recovery actions via `sc.exe qfailure KrystalPlayoutService`.
3. **API Authentication, SignalR & Restart Recovery Checks:**
   - Verify unauthenticated access when API key enforcement is enabled returns `HTTP 401`, invalid roles return `HTTP 403`, and `/hubs/playout` negotiates & connects cleanly.
   - Restart SCM service (`Restart-Service KrystalPlayoutService`) and confirm:
     - Desktop reconnects automatically via SignalR supervisor and hydrates queue/library (`SVC: RECONNECTING -> SVC: ONLINE`).
     - Queue rows, extended media metadata, Voice Track links, and schema `PRAGMA user_version = 3` persist identically across restart.
     - Main deck playback, Cartwall channels, PFL prelisten, and Live Mic ducking remain isolated.
     - RTMS sync (`POST /api/v1/rtms/sync`) executes cleanly without duplicating playback records.
     - Closing Desktop window with default **No (Close UI Only)** keeps `Get-Service KrystalPlayoutService` running uninterrupted and Main Deck audio unaffected.

---

## 3. Documented Rollback Procedure (P1 -> P0)

If any live studio acceptance check fails after deploying P1:

1. **Stop the P1 Service & Desktop Processes (Elevated PowerShell):**
   ```powershell
   Stop-Service -Name "KrystalPlayoutService" -Force -ErrorAction SilentlyContinue
   Get-Process -Name "KrystalPlayout.Desktop","KrystalPlayout.Service" -ErrorAction SilentlyContinue | Stop-Process -Force
   ```
2. **Restore P0 Binaries from Rollback Snapshot:**
   ```powershell
   Copy-Item "c:\projects\radio_playout\artifacts\_rollback\pre_p1_20261210\ServiceClean3\*" "c:\projects\radio_playout\artifacts\ServiceClean3\" -Recurse -Force
   Copy-Item "c:\projects\radio_playout\artifacts\_rollback\pre_p1_20261210\StudioApp15\*" "c:\projects\radio_playout\artifacts\StudioApp15\" -Recurse -Force
   ```
3. **Restore SQLite Database Only If Schema Downgrade or Data Rollback Is Needed:**
   > Note: P1.3 schema migrations (`v1 -> v3`) are additive (`ALTER TABLE ADD COLUMN` + `CREATE TABLE IF NOT EXISTS schema_migrations` + `CREATE INDEX IF NOT EXISTS`) and backward-compatible with P0 binaries. Only restore the pre-P1 DB backup if reverting P1 operational data mutations:
   ```powershell
   Remove-Item "C:\ProgramData\KrystalTechnologies\KrystalPlayout\krystal_playout.db-wal","C:\ProgramData\KrystalTechnologies\KrystalPlayout\krystal_playout.db-shm" -ErrorAction SilentlyContinue
   Copy-Item "c:\projects\radio_playout\artifacts\_rollback\pre_p1_20261210\Data\krystal_playout.db" "C:\ProgramData\KrystalTechnologies\KrystalPlayout\krystal_playout.db" -Force
   ```
4. **Re-Register or Relaunch P0 Service & Studio UI:**
   - Either point SCM `KrystalPlayoutService` back (`sc.exe config KrystalPlayoutService binPath= "\"c:\projects\radio_playout\artifacts\ServiceClean3\KrystalPlayout.Service.exe\""` + `Start-Service KrystalPlayoutService`) or run `Start-Process "c:\projects\radio_playout\artifacts\ServiceClean3\KrystalPlayout.Service.exe"` and launch `artifacts\StudioApp15\KrystalPlayout.Desktop.exe`.
5. **Confirm Rollback Health:**
   ```powershell
   Invoke-RestMethod "http://127.0.0.1:5188/api/v1/health"
   ```
