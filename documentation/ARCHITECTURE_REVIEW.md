# Krystal Playout — Architecture Review (Phase 0 Audit)

**Audit Date:** 2026-12-09  
**Baseline:** `KrystalPlayout.sln` @ commit `1faa1d8` (Release: `0 Errors`, `8 Warnings` / 4 unique nullable warnings; Tests: `28/28` passed).

---

## 1. Existing Architecture Strengths

1. **Clean Solution Separation & Process Isolation:**
   - The 9-project solution forms a clean directed acyclic graph (DAG) with zero circular project references.
   - Separating `KrystalPlayout.Service` (ASP.NET Core + NAudio + SQLite WAL + Scheduler + RTMS worker) from `KrystalPlayout.Desktop` (WPF client communicating strictly over HTTP REST + SignalR) is the right foundation for Option B (24/7 Automated Playout with Live Studio Control).
2. **Modular Widget Pattern Already Established:**
   - Five operator modules (`BroadcastPlaylistWidget`, `BroadcastLibraryWidget`, `BroadcastCartwallWidget`, `BroadcastAudioEditorWidget`, `BroadcastVoiceTrackerWidget`) are already isolated as reusable WPF `UserControl`s, demonstrating a clear target pattern for the remaining views.
3. **Deterministic Virtual Broadcast Clock for Testing:**
   - `NaudioBroadcastEngine`'s `VirtualBroadcastClock` driver enables deterministic, accelerated audio mixing, crossfade, silence-detection, and failover testing on headless machines without physical sound cards.
4. **SQLite WAL + Online Backup & Offline Outbox:**
   - `PlayoutRepository` uses SQLite WAL mode with online hot backups (`BackupDatabase`) and a persistent `sync_queue` outbox for offline RTMS resilience.
5. **Coalesced SignalR Telemetry Pump:**
   - `KrystalPlayoutBackgroundWorker` uses a single-writer coalesced broadcaster (~75ms throttle with urgent bypass on status/track/cart transitions) preventing SignalR flooding.

---

## 2. Architectural Weaknesses

### 2.1 Monolithic `MainWindow` & Dead Legacy Bloat
- `MainWindow.xaml` (**2,407 lines**) and `MainWindow.xaml.cs` (**4,802 lines**) own 10 distinct responsibilities: window chrome, SignalR orchestration, On-Air Stack, PFL/Cue deck, Station Playlists, Legacy Media Vault, Legacy Cartwall, Scheduler/Format Clocks, RTMS Ads, Logs/CSV Export, Audio Diagnostics, Settings/Maintenance/GPIO, and production-embedded CLI screenshot drivers (`--capture-*`).
- **~1,600+ lines of collapsed legacy UI and code-behind still execute in the background**:
  - `StackMetallicHeader` (`Visibility="Collapsed"`) runs `UpdateMetallicStackHeaderUi()` every 50ms, allocating brushes for invisible controls.
  - `PlaylistNowPlayingRowBanner` (`Visibility="Collapsed"`) allocates brushes every 50ms.
  - `RightPanelSearchLibrary` (`Visibility="Collapsed"`) still fires `RefreshStudioQuickSearchAsync()` on every library mutation.
  - Legacy Cartwall (`MainWindow.xaml:1085-1235` + ~800 lines in `.cs`) still probes up to 12 banks on refresh and catches `F1–F8` hotkey fallthrough.
  - Legacy `PlaylistTabsPanel` + IE `<WebBrowser>` (~525 lines) and hidden `PlaylistsListBox` still run alongside `StationPlaylistEditorPanel`.

### 2.2 Duplicated Logic & Fragmented State Ownership
- **Live Queue** is independently cached and refreshed in `MainWindow` (`_liveQueue` / `QueueDataGrid`) and `BroadcastPlaylistWidget` (`_rows` / `PlaylistGrid`).
- **Audio Library** exists in three separate UI surfaces (`BroadcastLibraryWidget`, `LegacyMediaVaultPanel`, collapsed `RightPanelSearchLibrary`), with `LegacyMediaVaultPanel.DeleteSelectedMedia_Click` bypassing safe-deletion checks.
- **Schedule creation** is split across unvalidated `POST /api/v1/schedules` and validated `POST /api/v1/schedules/create-validated`.
- **PFL / Cue triggers** in Playlist double-click and Cartwall right-click bypass `MainWindow`'s PFL panel controller.

### 2.3 Incorrect Responsibility Boundaries
- **Stack vs MainWindow:** The On-Air Stack is embedded directly inside `MainWindow` instead of following the reusable `UserControl` pattern (`BroadcastStackWidget`).
- **Desktop Close Action Owns Service Lifecycle:** `MainWindow.Window_Closing` defaults to `MessageBoxResult.Yes` (pressing Enter stops all on-air audio and calls `Process.Kill()` on `KrystalPlayout.Service`), violating the core invariant that closing the desktop UI must never interrupt on-air playback.
- **Audio Engine Side Effects:** `NaudioBroadcastEngine.StopAsync` destroys all active Cartwall channels; `StopAllCartsAsync` clears and re-adds `_masterMixer` inputs (causing audible dropout risk on the main deck).
- **UI-Only RBAC:** Operator role checks exist only as client-side `UserRole` defaults (`Administrator`) passed as untrusted query/body parameters to the API.

### 2.4 API & `StudioServiceClient` Contract Weaknesses
- **Silent Failure Swallowing:** 23+ mutating methods in `StudioServiceClient` discard `HttpResponseMessage` without checking `IsSuccessStatusCode`. UI handlers unconditionally display `"✔"` success messages even when the service rejected or failed the request.
- **Unprotected Deserialization:** ~20 methods call `ReadFromJsonAsync<T>()` without verifying `IsSuccessStatusCode` or catching `JsonException` — non-JSON 401/403/500 responses crash `async void` WPF handlers.
- **Inconsistent HTTP Status Codes:** Validation/conflict failures on `/rtms/login`, `/schedules/create-validated`, `/schedules/fire-event/{id}`, `/voice-tracker/save`, `/gpio/trigger` return `200 OK` with `{ Ok = false }` instead of `400`/`401`/`409`.
- **Timeout & Cancellation Blindness:** Hardcoded 10s `HttpClient.Timeout` with zero `CancellationToken` support on REST methods (risking timeouts on normalization, waveform extraction, backups, and integrity scans).
- **Permanent SignalR Disconnect:** `WithAutomaticReconnect` gives up after ~8 seconds (4 retries) with no background reconnect loop, leaving the studio UI stuck at `"SVC: RECONNECTING"`.

### 2.5 Data Integrity & Broadcast Compliance Risks
1. **Unplayed Ads Certified as AIRED in RTMS & CoT:** RTMS `TransmissionController::importLog` ignores `status` and `is_actual_playout` and hardcodes `status = 'PLAYED'`. Playout enqueues `MISSED` and `Failed` (`ERROR`) records, causing unplayed ads to be certified as aired.
2. **Reversed Commercial Break Pods:** `ExecuteSchedulerTickAsync` inserts Priority-ASC due events one by one at index 0 (`_queue.Insert(0, item)`), reversing Priority 1/2/3 order to 3/2/1.
3. **Pre-Cued Deck Timestamp Corruption:** `ActiveDeckChannel` sets `StartedAtUtc = DateTime.UtcNow` at pre-cue time rather than air time, corrupting playback logs and RTMS CoT.
4. **RTMS Schedule Exception Mutation & Phantom `08:00` Spots:** `RtmsIntegrationAdapter` mutates recurring `hour_points_json` with today-only exceptions, misses RTMS `type = 'override'`/`'shift'` and `hour_points_override`, and fabricates an `08:00` spot when all spots are cancelled for the day.
5. **Station TimeZone Ignored Everywhere:** `system_settings.TimeZoneId` is never applied; OS local time (`DateTime.Now` / `ToLocalTime()`) is used across Scheduler, RTMS, Logs, and DTOs.
6. **Incomplete Persistence Across Service Restarts:** `playback_queue` omits Voice Track and SEG metadata; `UpsertMediaItemAsync`/`GetMediaLibraryAsync` omit extended fields (`asset_type`, `eom_ms`, `start_date_utc`, `hourly_restrictions_json`).
7. **Media Deletion Referential Gaps:** `CheckMediaDeletionSafetyAsync` misses `rotator_members`, `voice_track_sessions`, and `voice_track_versions`, and has a TOCTOU race outside `_writeLock`.
8. **RTMS-Locked Queue Entries Wiped:** `LoadPlaylistIntoQueueAsync(replace: true)` and `EnqueueGeneratedClockItemsAsync(replace: true)` call `_queue.Clear()`, destroying RTMS-locked ads.
9. **Audio Thread-Safety & Crash Risks:** `PlayoutOrchestrator` has unhandled `async void` event handlers; `PlayItemAsync` raises `PlaybackCompleted` inside `_stateLock`; `AudioProductionService.StopCapture` holds `_lock` during `_waveIn.StopRecording()`; `WaveStream.CurrentTime` and fade envelopes are accessed across threads without synchronization.

### 2.6 Security & Repository Hygiene Issues
- **Playout Local API:** `ApiKey` vs `ApiAccessKey` key-name mismatch disables the middleware; `/hubs/playout` is completely unprotected; `GET /api/v1/settings` returns plaintext `RtmsApiKey`/`ApiKey`/`ApiAccessKey`; `StudioServiceClient.SetApiAccessKey()` is never called; hardcoded default passwords use static-salt SHA-256; zero server-side session/JWT auth.
- **RTMS API:** `routes/api.php:59-147` exposes almost all operational endpoints without `auth:sanctum` or role middleware; `GET /api/station-settings` leaks plaintext `radioboss_password`.
- **Repository Hygiene:** **4,903 of 4,987 tracked files (98.3%)** are committed build artifacts (`bin/`: 2,803, `obj/`: 768, `artifacts/`: 1,332) despite `.gitignore` rules, bloating Git history and polluting `git status`.

---

## 3. Recommended Target Architecture (Incremental, No Unnecessary Abstractions)

Keep the existing 9-project `.NET 8` solution — **do not** add new projects or heavy MVVM frameworks. Instead, establish clean internal boundaries:

1. **Extract Remaining Views from `MainWindow` into Reusable `UserControl`s** (matching existing `Controls/Broadcast*.xaml` pattern):
   - `BroadcastStackWidget` (On-Air Deck + Transport + Queue Stack + Master/Time strip)
   - `BroadcastPflDeckWidget` (Isolated PFL/Cue Bar, subscribed via a single `StudioPflCoordinator` event)
   - `BroadcastSchedulerWidget` (Schedules + Format Clock CRUD)
   - `BroadcastRtmsAdsWidget` (RTMS Login, Sync, Campaigns, Materialized Break Pods)
   - `BroadcastLogsWidget` (Activity + Verified Playback Logs + RFC-4180 CSV Export)
   - `BroadcastSettingsDiagnosticsWidget` (Audio Devices, Settings, Maintenance, GPIO)
   - Delete all ~1,600 lines of collapsed legacy XAML/C# once verified unused.
   - Move CLI `--capture-*` harness out of `MainWindow.xaml.cs` into a dedicated debug/test helper.
2. **Introduce Lightweight Typed `ApiResult<T>` Contract in `StudioServiceClient`:**
   - Replace silent `void`/`null` returns with `ApiResult<T>` (`Ok`, `StatusCode`, `Data`, `ErrorMessage`), centralizing `IsSuccessStatusCode` checks, JSON error parsing, per-operation timeouts, `CancellationToken`, and `X-Krystal-Api-Key` + `Authorization: Bearer` headers (on both HTTP and SignalR).
   - Add an exponential-backoff infinite SignalR reconnect supervisor so the desktop never stays permanently disconnected after 8s.
   - Add a central `StudioStateStore` (lightweight observable cache inside `KrystalPlayout.Desktop`) so `BroadcastStackWidget`, `BroadcastPlaylistWidget`, and `BroadcastVoiceTrackerWidget` share one synchronized live queue and telemetry state instead of firing duplicate REST fetches.
3. **Harden `KrystalPlayout.Service` & `KrystalPlayout.API` Security & Contracts:**
   - Issue signed session tokens from `POST /api/v1/auth/login` (with PBKDF2/Argon2 per-user salted hashes), enforce server-side RBAC policy attributes/filters (removing client-supplied `role` parameters), protect both `/api/v1/*` and `/hubs/playout` with unified `ApiAccessKey` (constant-time comparison), encrypt stored secrets (`RtmsApiKey`, `ApiAccessKey`) with Windows DPAPI, and redact secrets on `GET /api/v1/settings`.
   - Standardize HTTP status codes (`400`, `401`, `403`, `404`, `409`, `500` via global exception middleware).
4. **Harden `KrystalPlayout.Audio` & `KrystalPlayout.Scheduler`:**
   - Stamp `StartedAtUtc` at actual air-time swap, isolate `StopAsync` from Cartwall/PFL, remove only cart inputs in `StopAllCartsAsync`, duck only deck channels (never `_masterBus`) during Live Mic, fix crossfade outgoing `FadeOutMs`, eliminate lock-held callbacks, and make `DeckGainAndEnvelopeSampleProvider` fade transitions lock-free/atomic.
   - Fix commercial pod batch-insert ordering, add `schedule_exceptions` table + `StationClock` (`TimeZoneInfo`), implement configurable Priority 1 conflict rules (supporting multiple non-competing Priority 1 products), and persist complete queue/media metadata across restarts.
5. **Align RTMS Contract (`radio_mgt` — coordinated phase after approval):**
   - Honor `status` & `is_actual_playout` in `TransmissionController::importLog` (never mark `MISSED`/`ERROR` as `PLAYED`), add `idempotency_key` unique constraint, protect routes with `auth:sanctum` + Spatie permissions, stop leaking `radioboss_password`, expose `client.category` + media checksum/updated_at, and align configurable Priority 1 conflict rules across both systems.

---

## 4. Justification & Risk Assessment per Proposed Refactor

| Proposed Change | Concrete Justification | Refactor Risk & Mitigation |
| :--- | :--- | :--- |
| Extract `BroadcastStackWidget` & remove ~1,600 lines of dead legacy code | Shrinks `MainWindow.xaml.cs` from 4,802 lines to a thin shell (~500 lines), eliminates 50ms hidden-UI brush allocations, fixes `F1–F8` legacy fallback bug, and removes unsafe legacy media delete bypass. | **Medium:** Visual regressions or broken keyboard shortcut routing. *Mitigation:* Extract one widget at a time, preserve exact XAML styles, run automated UI/integration checks per step. |
| Typed `ApiResult<T>` in `StudioServiceClient` + infinite SignalR reconnect | Eliminates 23+ silent HTTP failure swallows, ~20 `JsonException` crashes, and permanent 8s disconnect freeze. | **Low:** Mechanical signature updates across callers. *Mitigation:* Update one module per commit; compile & test after each. |
| Audio engine thread-safety, timestamp & mixer isolation fixes | Fixes CoT timestamp corruption, on-air dropout on `StopAllCartsAsync`, mic self-ducking, and `PlayItemAsync`/`StopCapture` deadlock risks. | **High (on-air audio):** Subtle NAudio buffer/locking bugs. *Mitigation:* Expand deterministic `VirtualBroadcastClock` & concurrency unit tests before and after each change. |
| Station timezone (`StationClock`), `schedule_exceptions` table, pod ordering & configurable P1 rules | Fixes reversed commercial pods, phantom `08:00` spots, timezone drift, and meets multi-product Priority 1 business requirement. | **Medium:** Schema migration & RTMS contract coordination. *Mitigation:* Additive SQLite migrations with backward compatibility; dual-side contract tests before rollout. |
| Server-side Auth/RBAC + DPAPI secret storage + `/hubs/playout` key protection | Closes critical local & RTMS security exposures (plaintext token leaks, unauthenticated admin shutdown/purge, client-spoofed roles). | **Medium:** Breaking local dev workflow or existing desktop clients if auth is enforced abruptly. *Mitigation:* Ship Desktop login + `SetApiAccessKey` in lockstep with service middleware; document migration in installer. |
| Untrack committed `bin/`, `obj/`, `artifacts/` from Git | Removes 4,903 generated files (98.3% of repo) that pollute diffs and bloat clones. | **Low–Medium:** `run_local.bat` currently expects `artifacts\ServiceClean3` / `artifacts\StudioApp14`. *Mitigation:* Verify `run_local.bat` and `installer/` scripts build into clean output folders first, then `git rm --cached` (never delete user runtime binaries without verifying deployment). |
