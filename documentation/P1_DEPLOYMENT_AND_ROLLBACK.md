# Krystal Playout — P1 / Phase 2 Deployment Readiness, Audio Findings, Backup & Rollback Guide

## 1. Staged Self-Contained Release Package (`win-x64`)

Both deliverables are pre-published as **self-contained `.NET 8.0` (`win-x64`)** bundles under `artifacts\release_p2_win-x64\`. They do **not** require a machine-wide .NET 8 runtime or `C:\Users\CHRIS\.dotnet` at runtime.

- **Service Stage:** `artifacts\release_p2_win-x64\Service\` (`633` files; includes `KrystalPlayout.Service.exe`, `coreclr.dll`, `hostfxr.dll`, `e_sqlite3.dll`, plus bundled `Microsoft.NETCore.App 8.0.33`, `Microsoft.WindowsDesktop.App 8.0.33`, and `Microsoft.AspNetCore.App 8.0.33`).
- **Desktop Stage:** `artifacts\release_p2_win-x64\Studio\` (`483` files; includes `KrystalPlayout.Desktop.exe`, `coreclr.dll`, `wpfgfx_cor3.dll`, plus bundled `Microsoft.NETCore.App 8.0.33` and `Microsoft.WindowsDesktop.App 8.0.33`).
- **Immutable P0 Rollback Snapshot:** `artifacts\_rollback\pre_p1_20261210\` (`ServiceClean3\`, `StudioApp15\`, `Data\krystal_playout.db` — integrity `ok`, `user_version = 3`). **Never modify or overwrite this snapshot.**
- **Preserved Production v4 Baseline Backup:** `C:\ProgramData\KrystalTechnologies\KrystalPlayout\Backups\krystal_playout_backup_20261212_134911.db` (`626,688` bytes, `PRAGMA integrity_check = ok`, `PRAGMA user_version = 4`).

---

## 2. Installer Safety & Pre-Flight Gates (`installer\install_krystal_playout.ps1`)

The installer **no longer runs `dotnet publish` during installation**. It copies only verified pre-staged self-contained binaries into `C:\Program Files\KrystalTechnologies\KrystalPlayout` after passing all safety gates:

1. **Elevation Check:** Requires an elevated Administrator PowerShell session unless `-VerifyOnly` is supplied.
2. **Staged Self-Contained Validation:** Confirms `KrystalPlayout.Service.exe`, `KrystalPlayout.Desktop.exe`, `coreclr.dll`, `hostfxr.dll`, `e_sqlite3.dll`, `wpfgfx_cor3.dll`, and non-empty `runtimeOptions.includedFrameworks` exist inside `-StageDir`.
3. **Rollback Snapshot Protection:** Verifies `artifacts\_rollback\pre_p1_20261210\` assets and `C:\ProgramData\KrystalTechnologies\KrystalPlayout` exist, and blocks installing inside the rollback folder.
4. **Non-Destructive Conflict Abort (Exit Code `2`):** Checks all four conflict vectors and aborts cleanly **without killing any process or touching files/SCM** if any conflict is active:
   - Registered SCM service `KrystalPlayoutService` (running, or stopped without `-AllowServiceReplace`).
   - Standalone `KrystalPlayout.Service` or `KrystalPlayout.Desktop` processes.
   - TCP listener on port `5188` (configurable via `-ServicePort`).
   - Named single-instance mutex `KrystalPlayoutService_SingleInstance_v1`.

### Dry-Run Pre-Flight Check (Safe Anytime)
```powershell
powershell -NoProfile -ExecutionPolicy Bypass -File ".\installer\install_krystal_playout.ps1" -VerifyOnly
```

---

## 3. Session 0 (`LocalSystem`) Audio & Capture Investigation Findings

### Observed Engine & Host Behavior (`src\KrystalPlayout.Audio\NaudioBroadcastEngine.cs` & `AudioProductionService.cs`)
- **Windows Audio Services:** `AudioEndpointBuilder` and `Audiosrv` are both `Running` / `Automatic` on the host; hardware endpoints (`Speakers (Realtek(R) Audio)`, `Stereo Mix (Realtek(R) Audio)`, `Microphone Array (Realtek(R) Audio)`) are visible under an interactive user session when launching the staged self-contained `Service`.
- **Silent Startup Fallback Masking (`/api/v1/health` vs `/api/v1/telemetry`):**
  - `NaudioBroadcastEngine.InitializeOutputDevice` (`L191-265`) and `InitializePrelistenMonitorDevice` (`L143-189`) wrap `WasapiOut.Init()` / `WasapiOut.Play()` in silent `catch` blocks and fall back to `"Virtual Broadcast Clock (Auto-Fallback)"` / `"Virtual Studio Cue Bus"`.
  - When startup fallback runs with `isFailover: false` (`L131`, `L260-264`), `_usingBackupOutput` remains `false`. Consequently, `/api/v1/health` (`PlayoutApiEndpoints.cs` `L56`) still reports `primaryOutputAvailable: true` even if `WasapiOut` failed to open hardware and fell back to the virtual clock. Operators and verification scripts **must** inspect `activeOutputDeviceName` in `/api/v1/telemetry` (confirming `"WASAPI: ..."` or `"ASIO: ..."`) and `VIRTUAL-CLOCK-01.isActive` in `/api/v1/devices` rather than trusting enumeration or `primaryOutputAvailable` alone.
- **Session 0 Watchdog Failover (`RunEngineSupervisorLoopAsync`, `L1163-1188`):**
  - If an active hardware `WasapiOut` stalls (`LastReadUtc` > `1800 ms`), the engine attempts re-initialization; if `PlaybackState != PlaybackState.Playing`, it switches to `VIRTUAL-CLOCK-01` with `isFailover = true`.
- **Microphone Capture (`SetLiveInputAsync`, `L762-809` & `AudioProductionService`, `L45-145`):**
  - Both live studio mic ducking/capture and Audio Editor recording use legacy **MME `WaveInEvent`** (`WaveInEvent.DeviceCount`, `WaveInEvent.GetCapabilities(i)` with 31-char name matching) rather than `WasapiCapture` (`MMDevice`).
  - Under Session 0 (`LocalSystem`), non-interactive MME endpoints, console-bound USB headsets, Bluetooth hands-free devices, and Windows Microphone Privacy consent rules (`ConsentStore\microphone\NonPackaged`) may prevent `WaveInEvent` capture. Note that `SetLiveInputAsync` catches `WaveInEvent` exceptions silently (`L806-809`), leaving the microphone unmixed while deck ducking still activates.
- **PFL / Cue Isolation (`InitializePrelistenMonitorDevice`, `L170-189`):**
  - PFL selects WASAPI `Role.Communications ?? Role.Multimedia`. When no separate cue headphone device is registered system-wide, PFL falls back onto the same physical endpoint as Main Output (`Speakers (Realtek(R) Audio)` on the current host). Per-user interactive USB/Bluetooth headsets cannot be routed reliably from Session 0 `LocalSystem`.

### Session 0 Verification Status & Recommended Architectural Resolution
- **Unverified Live Session 0 Condition:** Actual `LocalSystem` (Session 0) WASAPI playback stream creation, hardware watchdog recovery, `WaveInEvent` microphone capture, and isolated PFL headphone routing have **not** been executed because SCM installation/startup was prohibited during preparation.
- **Recommended Resolution (No Unapproved Changes Implemented):**
  1. During the maintenance-window SCM verification, confirm `activeOutputDeviceName` starts with `"WASAPI: "` (not `"Virtual Broadcast Clock"`), confirm audible hardware playout, confirm `/api/v1/devices` shows dedicated hardware active, and test mic/PFL under `LocalSystem`.
  2. If the studio sound hardware, PFL USB cue interface, or mic fails or drops in Session 0 under `LocalSystem`, either:
     - Configure the `KrystalPlayoutService` Windows Service logon account to the dedicated interactive studio Windows account (`sc.exe config KrystalPlayoutService obj= ".\<StudioAccount>"` with `Log on as a service`), **or**
     - Isolate Audio Editor / mic capture and local operator PFL on the studio user session while dedicating persistent machine-wide WDM/ASIO outputs to the background service (deferred to a separately approved change if needed).

---

## 4. Database Backup & Strict Separation of Rollback Procedures

### A. Fresh Pre-Deployment SQLite Online Backup (`installer\backup_playout_db.ps1`)
Never copy WAL-active SQLite files with plain `Copy-Item` while writers may be active, and never overwrite `krystal_playout_backup_20261212_134911.db`. Always run a verified online backup:

```powershell
# Creates a timestamped online SQLite backup and verifies PRAGMA integrity_check=ok and PRAGMA user_version
powershell -NoProfile -ExecutionPolicy Bypass -File ".\installer\backup_playout_db.ps1" -Label "pre_p1_maintenance"
```

Verify an existing DB or backup read-only at any time:
```powershell
powershell -NoProfile -ExecutionPolicy Bypass -File ".\installer\backup_playout_db.ps1" -SourceDb "C:\ProgramData\KrystalTechnologies\KrystalPlayout\Backups\krystal_playout_backup_20261212_134911.db" -CheckOnly
```

### B. Binary Rollback Procedure (Does NOT Downgrade the Database)
Use binary rollback when the new `KrystalPlayoutService` / `KrystalPlayout.Desktop` binaries must be reverted to P0 without discarding compatible database records:
1. Confirm broadcast maintenance window; close `KrystalPlayout.Desktop`.
2. Stop the service cleanly via SCM (never force-kill during normal operation):
   ```powershell
   Stop-Service KrystalPlayoutService
   ```
3. Confirm `KrystalPlayout.Service.exe` and `KrystalPlayout.Desktop.exe` are exited and mutex `KrystalPlayoutService_SingleInstance_v1` is released.
4. Remove or archive `C:\Program Files\KrystalTechnologies\KrystalPlayout\` (or stop/unregister `KrystalPlayoutService` via `sc.exe delete KrystalPlayoutService` if returning to standalone P0 launch).
5. Restore executable binaries **only** from `artifacts\_rollback\pre_p1_20261210\ServiceClean3\` and `artifacts\_rollback\pre_p1_20261210\StudioApp15\` to a separate recovery directory (leaving `artifacts\_rollback\pre_p1_20261210\` itself untouched).
6. **Do NOT replace `C:\ProgramData\KrystalTechnologies\KrystalPlayout\krystal_playout.db` automatically** unless database corruption or incompatible schema failure is confirmed.

### C. Database Rollback Procedure (Separate, Manual Operator-Only — Never Automatic Downgrade)
- **Rule:** Never run automated schema downgrades on production SQLite databases. Schema `v4` (`user_version = 4`) is additive and must **not** be automatically stripped back to `v3`.
- **When required:** Only if a deployment migration corrupted data or a schema change prevents P0 from starting after binary rollback:
  1. Ensure **all** `KrystalPlayout.Service` and `KrystalPlayout.Desktop` processes are completely stopped and no `-wal` / `-shm` locks remain.
  2. Preserve the damaged/current database alongside its `-wal` and `-shm` files into a dated forensic quarantine folder.
  3. Select the exact matching verified backup (e.g. `krystal_playout_backup_20261212_134911.db` (`v4`) or the fresh `pre_p1_maintenance` backup (`v4`), or `artifacts\_rollback\pre_p1_20261210\Data\krystal_playout.db` (`v3`) if returning strictly to pre-P1 `v3` binaries and discarding post-snapshot history).
  4. Verify backup integrity **before** restoring (`backup_playout_db.ps1 -SourceDb <chosen_backup> -CheckOnly`), copy it to `C:\ProgramData\KrystalTechnologies\KrystalPlayout\krystal_playout.db` (removing stale `-wal`/`-shm` matching the replaced file), re-run `-CheckOnly`, and re-sync RTMS schedules/transmission logs on startup.

---

## 5. Executable Maintenance-Window Deployment & Verification Checklist

Execute **only** after explicit operator confirmation of a live broadcast maintenance window and an elevated **Administrator PowerShell** session:

- [ ] **1. Pre-Flight Installer Check:** Run `.\installer\install_krystal_playout.ps1 -VerifyOnly` -> must exit `0`.
- [ ] **2. Fresh SQLite Online Backup:** Run `.\installer\backup_playout_db.ps1 -Label "pre_p1_maintenance"` -> confirm `INTEGRITY=ok` and `USER_VERSION=4`; verify `krystal_playout_backup_20261212_134911.db` and `artifacts\_rollback\pre_p1_20261210` remain untouched.
- [ ] **3. Maintenance Window & P0 Clean Stop:** Confirm studio is safely off-air; close any running `KrystalPlayout.Desktop.exe` and stop any running `KrystalPlayout.Service.exe` cleanly via Studio shutdown / SCM. Confirm no processes, port `5188` listener, or mutex `KrystalPlayoutService_SingleInstance_v1` remain active.
- [ ] **4. Install Self-Contained Package & Register Service:**
  ```powershell
  powershell -NoProfile -ExecutionPolicy Bypass -File ".\installer\install_krystal_playout.ps1"
  ```
- [ ] **5. Start Service & Authenticate:** Run `Start-Service KrystalPlayoutService`; confirm `Status = Running` (`LocalSystem`).
- [ ] **6. Verify API, SignalR & True Hardware Audio in Session 0:**
  - Confirm `/api/v1/health` (`serviceRunning=true`, `databaseHealthy=true`).
  - Confirm `/api/v1/telemetry` reports `activeOutputDeviceName` starting with `"WASAPI: "` or `"ASIO: "` (NOT `"Virtual Broadcast Clock (Auto-Fallback)"`), and test audible hardware playback + main deck/Cartwall/PFL/mic behavior under Session 0.
- [ ] **7. Verify Desktop Independence & Service Recovery:** Close `KrystalPlayout.Desktop.exe` while playback is running and confirm on-air audio continues uninterrupted; restart `KrystalPlayoutService` cleanly via `Restart-Service KrystalPlayoutService` and confirm Desktop SignalR reconnects and hydrates queue/DB state.
- [ ] **8. Verify RTMS & Queue/DB Persistence:** Confirm schedule sync and playback log recording against `user_version = 4` database.
- [ ] **9. Emergency Binary Rollback Ready:** If any hardware audio (Session 0 WASAPI/PFL/mic), SignalR, or compliance check fails, stop `KrystalPlayoutService`, run the **Binary Rollback** (Section 4B), and follow **Database Rollback** (Section 4C) only if database state is impacted.
