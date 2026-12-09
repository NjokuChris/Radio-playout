# Krystal Playout — Prioritised Implementation Roadmap (Phase 0 Audit)

**Audit Date:** 2026-12-09  
**Prerequisites:** Phase 0 Audit approval before modifying any production code, schema, API contract, or RTMS repository.

---

## Priority Tiers

- **P0 — Critical Broadcast Compliance, On-Air Safety & Security Defects** (Must fix first; live broadcast / billing / crash risks)
- **P1 — Core Architectural & Communication Corrections** (Fix silent errors, SignalR reliability, `MainWindow` decomposition, dead code removal)
- **P2 — Module Functional Completion** (Finish incomplete/placeholder/broken module features)
- **P3 — Cross-Module Integration & RTMS Contract Alignment** (Full dual-repo alignment, timezone, Priority 1 multi-product rules)
- **P4 — Usability & Polish** (Streamline workflows, eliminate inert settings, clean repository artifacts)
- **P5 — Regression, API/SignalR & 24-Hour Endurance Testing** (Close test gaps and verify production readiness)

---

## P0 — Critical Defects

### P0.1 Fix RTMS `import-log` False `PLAYED` Certification & Playout Outbox Payload
- **Description:** Stop RTMS `TransmissionController::importLog` from hardcoding `status = 'PLAYED'` for `MISSED`/`ERROR` items; add `idempotency_key` unique index in RTMS `transmissions`; update Playout `RtmsIntegrationAdapter` to send `rtms_schedule_id`, `schedule_event_id`, real `file_name`, actual `duration` (`0` for unplayed), and station timezone; enqueue `Interrupted`/`PartiallyPlayed` commercials in `PlayoutRepository.RecordPlaybackLogAsync`.
- **Affected Files:** `radio_mgt/backend/app/Http/Controllers/TransmissionController.php`, `radio_mgt/backend/database/migrations/*`, `radio_mgt/backend/app/Http/Controllers/CotController.php`, `src/KrystalPlayout.RTMS/RtmsIntegrationAdapter.cs`, `src/KrystalPlayout.Data/PlayoutRepository.cs`.
- **Dependencies:** Approval to modify RTMS repository alongside Playout.
- **Expected Behaviour:** Only verified played spots count as `PLAYED` in CoT; `MISSED`/`ERROR` spots are recorded accurately; duplicate pushes are rejected idempotently.
- **Acceptance Criteria:** Pushing a batch containing 1 `PLAYED`, 1 `MISSED`, and 1 `ERROR` twice results in exactly 1 `PLAYED`, 1 `MISSED`, 1 `ERROR` in RTMS and CoT.
- **Tests Required:** Dual-side `import-log` contract test + CoT calculation test + idempotency retry test.

### P0.2 Fix Reversed Commercial Break Pod Ordering & Multi-Due Interruption
- **Description:** Fix `PlayoutOrchestrator.ExecuteSchedulerTickAsync` so due events ordered by `Priority ASC` are batch-inserted at the top of the queue preserving `Priority 1 → 2 → N` order, and only the first event triggers `playImmediately` while subsequent due events queue immediately behind it.
- **Affected Files:** `src/KrystalPlayout.Scheduler/PlayoutOrchestrator.cs`.
- **Dependencies:** None.
- **Expected Behaviour:** Priority 1 (Pod Leader) always airs first, followed by Priority 2, 3, etc.
- **Acceptance Criteria:** Queuing 3 due ads (P1, P2, P3) results in queue order `[P1, P2, P3]`.
- **Tests Required:** `ExecuteSchedulerTick_QueuesDueCommercialPod_InExactPriorityAscOrder`, `ExecuteSchedulerTick_MultiplePlayImmediatelyDueEvents_PlaysFirstAndQueuesRest`.

### P0.3 Fix Pre-Cued Deck `StartedAtUtc` & `PlayedDurationMs` Corruption
- **Description:** Add `MarkStartedNow()` on `ActiveDeckChannel` and invoke it in `NaudioBroadcastEngine.PlayItemAsync` when a pre-cued deck is swapped onto `_masterMixer`, instead of using constructor pre-cue timestamp.
- **Affected Files:** `src/KrystalPlayout.Audio/AudioMixingChannels.cs`, `src/KrystalPlayout.Audio/NaudioBroadcastEngine.cs`.
- **Dependencies:** None.
- **Expected Behaviour:** `PlaybackLogDto.StartedAtUtc` and `PlayedDurationMs` reflect exact actual air time.
- **Acceptance Criteria:** Pre-cueing a track 10s before playing produces `StartedAtUtc` within ±50ms of actual `PlayItemAsync` execution.
- **Tests Required:** `PreCueSwap_StampsStartedAtUtcAtActualAirTime_NotPreCueTime`.

### P0.4 Fix On-Air Audio Safety, Thread-Safety & Service Crash Hazards
- **Description:**
  1. Remove `_masterMixer.RemoveAllMixerInputs()` from `StopAllCartsAsync` (remove only cart inputs so main deck never glitches).
  2. Decouple `StopAsync` (main deck) from killing active Cartwall/PFL channels.
  3. Duck only `_activeDeck`/`_fadingOutDeck` (never `_masterBus`) during Live Mic; honor `inputDeviceId` and guard double-enable.
  4. Move `FinalizeDeck` outside `_stateLock` in `PlayItemAsync`; use outgoing deck's `FadeOutMs`; preserve incoming `FadeInMs`.
  5. Synchronize `DeckGainAndEnvelopeSampleProvider` fade transitions and `WaveStream` access; fix `AudioProductionService.StopCapture` lock deadlock.
  6. Wrap all `async void` event handlers in `PlayoutOrchestrator` with `try/catch` and snapshot `_queue` inside `_queueLock`; unsubscribe in `Dispose()`.
  7. Fix `MainWindow.Window_Closing` so default action closes Desktop UI only and never interrupts/kills `KrystalPlayout.Service`.
- **Affected Files:** `src/KrystalPlayout.Audio/NaudioBroadcastEngine.cs`, `AudioMixingChannels.cs`, `AudioProductionService.cs`, `src/KrystalPlayout.Scheduler/PlayoutOrchestrator.cs`, `src/KrystalPlayout.API/PlayoutApiEndpoints.cs`, `src/KrystalPlayout.Desktop/MainWindow.xaml.cs`.
- **Dependencies:** None.
- **Expected Behaviour:** Zero dropouts, zero deadlocks, zero accidental service kills, isolated main/cart/PFL buses.
- **Acceptance Criteria:** All 7 safety tests in `MODULE_TEST_PLAN.md` Module 1 pass; closing Desktop UI leaves on-air audio running.
- **Tests Required:** Audio isolation, mic ducking, concurrency, `StopCapture` deadlock, and window-close tests.

### P0.5 Fix RTMS Schedule Exception Handling, Phantom `08:00` Spots & Atomic Media Downloads
- **Description:**
  1. Add local `schedule_exceptions` table; store RTMS `exceptions` per date without mutating master `schedules.hour_points_json`.
  2. Support RTMS `type` (`shift`, `override`, `cancel`) and `hour_points_override`; never fabricate `08:00` when a day is cancelled.
  3. Support `weeks_of_month`, `radioboss_options.repeat_enabled`, `updated_at`, and soft-deleted schedule pruning; reconcile already-materialized `schedule_events`.
  4. Use dedicated download timeout (60s), temp-file + decoder validation + atomic rename, and checksum/size/`updated_at` check in `TryDownloadCommercialAudioAsync`.
  5. Surface `401`/`403 LICENSE_LOCKDOWN` errors instead of reporting `Success = true`.
- **Affected Files:** `src/KrystalPlayout.RTMS/RtmsIntegrationAdapter.cs`, `src/KrystalPlayout.Data/PlayoutRepository.cs`, `src/KrystalPlayout.Scheduler/BroadcastScheduleEvaluator.cs`, `src/KrystalPlayout.Service/Program.cs`.
- **Dependencies:** P0.1 (for RTMS contract alignment).
- **Expected Behaviour:** Schedule exceptions apply only to their exact dates; cancelled days air zero spots; corrupt partial downloads are never cached.
- **Acceptance Criteria:** Cancelling all spots for today produces 0 events today and retains normal spots tomorrow; interrupted download retries cleanly.
- **Tests Required:** Exception contract tests, cancelled-day test, truncated-download atomic retry test, 401/403 status test.

### P0.6 Close Critical Security Gaps (Playout Service + RTMS Auth & Secret Protection)
- **Description:**
  1. Unify `ApiKey` / `ApiAccessKey` in `Program.cs` & `PlayoutRepository.cs`; protect `/hubs/playout` alongside `/api/v1/*`; use `CryptographicOperations.FixedTimeEquals`; wire `StudioServiceClient.SetApiAccessKey()` on HTTP + SignalR.
  2. Implement real session/JWT tokens in `POST /api/v1/auth/login`, enforce server-side RBAC (stop trusting client-supplied `role`), migrate password hashing to PBKDF2/Argon2 with per-user random salt, remove hardcoded default passwords.
  3. Encrypt stored `RtmsApiKey`/`ApiAccessKey` via Windows DPAPI and redact secrets in `GET /api/v1/settings`.
  4. In RTMS (`radio_mgt`), protect operational routes in `routes/api.php` with `auth:sanctum` + Spatie permissions and stop exposing `radioboss_password` in `GET /api/station-settings`.
- **Affected Files:** `src/KrystalPlayout.Service/Program.cs`, `src/KrystalPlayout.API/PlayoutApiEndpoints.cs`, `src/KrystalPlayout.Data/PlayoutRepository.cs`, `src/KrystalPlayout.Desktop/StudioServiceClient.cs`, `MainWindow.xaml.cs`, `radio_mgt/backend/routes/api.php`, `StationSettingController.php`.
- **Dependencies:** Coordinate Desktop login dialog + API key wiring in same release.
- **Expected Behaviour:** Unauthenticated requests return `401`, unauthorized roles return `403`, secrets never leak over API or plaintext DB.
- **Acceptance Criteria:** Security integration test suite passes for both REST and SignalR.
- **Tests Required:** `WebApplicationFactory` auth/RBAC/API-key/redaction integration tests.

---

## P1 — Architectural & Communication Corrections

### P1.1 Typed `ApiResult<T>` Contract & Resilient SignalR Reconnect in `StudioServiceClient`
- **Description:** Refactor all `StudioServiceClient` methods to return `ApiResult<T>` checking `IsSuccessStatusCode`, catching `JsonException`/`HttpRequestException`, supporting `CancellationToken` & per-operation timeouts, and replacing the 4-retry SignalR backoff with an infinite exponential-backoff reconnect supervisor. Standardize API error status codes (`400`/`401`/`403`/`404`/`409`) and add global `UseExceptionHandler` in `Program.cs`.
- **Affected Files:** `src/KrystalPlayout.Desktop/StudioServiceClient.cs`, `src/KrystalPlayout.API/PlayoutApiEndpoints.cs`, `src/KrystalPlayout.Service/Program.cs`, all Desktop callers.
- **Dependencies:** P0.6 (auth headers).
- **Expected Behaviour:** No UI action ever shows `"✔"` on failed HTTP execution; Desktop always reconnects after any length of service outage.
- **Acceptance Criteria:** Simulated 500/401/409/timeout responses display clear error messages without crashing; UI recovers after 60s service stop/start.
- **Tests Required:** Mock-HTTP `StudioServiceClient` unit tests + reconnect recovery test.

### P1.2 Decompose `MainWindow` & Purge ~1,600 Lines of Dead Legacy Code
- **Description:** Extract `BroadcastStackWidget`, `BroadcastPflDeckWidget`, `BroadcastSchedulerWidget`, `BroadcastRtmsAdsWidget`, `BroadcastLogsWidget`, and `BroadcastSettingsDiagnosticsWidget` into `Controls/`; introduce lightweight `StudioStateStore` for shared queue/telemetry; remove collapsed legacy panels (`StackMetallicHeader`, `PlaylistTabsPanel` + IE `<WebBrowser>`, `RightPanelSearchLibrary`, Legacy Cartwall, Legacy `MediaLibraryDataGrid` delete bypass, hidden `PlaylistsListBox`); move `--capture-*` CLI harness out of `MainWindow.xaml.cs`; resolve all 4 nullable compiler warnings (`CS8602`/`CS8600`).
- **Affected Files:** `src/KrystalPlayout.Desktop/MainWindow.xaml`, `MainWindow.xaml.cs`, new `Controls/Broadcast*.xaml/.cs`.
- **Dependencies:** P1.1.
- **Expected Behaviour:** `MainWindow.xaml.cs` reduced from 4,802 lines to ~500-line shell; zero 50ms hidden-UI brush allocations; zero legacy `F1–F8` fallback; `0 Warnings, 0 Errors` build.
- **Acceptance Criteria:** All 10 modules function cleanly with zero dead code and zero compiler warnings.
- **Tests Required:** Full smoke & UI interaction verification across all 10 modules.

### P1.3 Complete Database Persistence Fidelity, Referential Safety & Indexing
- **Description:**
  1. Persist and select all extended `media_files` columns in `UpsertMediaItemAsync` & `GetMediaLibraryAsync`; optimize `GetMediaByIdAsync` to single-row SQL lookup.
  2. Persist Voice Track & SEG columns (`is_voice_track`, `has_saved_voice_track`, `voice_track_session_id`, `linked_prev/next_media_id`, `is_copy`) in `playback_queue` and select `eom_ms`, `fade_in_ms`, `fade_out_ms`, `is_missing` in `GetQueueAsync`.
  3. Add `rotator_members`, `voice_track_sessions`, `voice_track_versions` to `CheckMediaDeletionSafetyAsync` inside `_writeLock`.
  4. Fix `RecordPlaybackLogAsync` double `play_count` increment; rewrite `GetPlaybackLogsByDateAsync` to query SQL date range; add SQLite indexes on `playback_logs`, `schedule_events`, `playback_queue`, `sync_queue`, `activity_logs`, `media_files(file_path)`.
  5. Complete `PurgeAllOperationalAndDemoRecordsAsync` to clear all operational tables cleanly.
- **Affected Files:** `src/KrystalPlayout.Data/PlayoutRepository.cs`.
- **Dependencies:** None.
- **Expected Behaviour:** Zero metadata loss across restarts; safe delete protects all references; fast date-range log queries.
- **Acceptance Criteria:** All DB integrity & restart round-trip tests pass.
- **Tests Required:** Extended media round-trip, queue restart round-trip, rotator/VT delete-safety, play-count idempotency, >500-row date query tests.

---

## P2 — Module Functional Completion

### P2.1 Station TimeZone (`StationClock`) & Configurable Priority 1 Multi-Product Conflict Rules
- **Description:** Introduce a `StationClock` helper using `TimeZoneInfo.FindSystemTimeZoneById(TimeZoneId)` (synced from RTMS `GET /api/station-settings` with local fallback) across Scheduler, Orchestrator, RTMS Adapter, and Logs. Replace the blanket Priority 1 conflict check on both Playout and RTMS with configurable conflict rules supporting multiple non-competing Priority 1 products (per product category / competitor group / optional exclusive mode) with full `DaysOfWeek` and `WeeksOfMonth` overlap checks.
- **Affected Files:** `src/KrystalPlayout.Shared/*`, `src/KrystalPlayout.Scheduler/BroadcastScheduleEvaluator.cs`, `PlayoutOrchestrator.cs`, `src/KrystalPlayout.RTMS/RtmsIntegrationAdapter.cs`, `radio_mgt/backend/app/Http/Controllers/ScheduleController.php`.
- **Dependencies:** P0.2, P0.5.
- **Expected Behaviour:** Two non-competing Priority 1 products at `10:00` are allowed and air in deterministic tie-break order; competing products in the same category/group are flagged with `409`/`422`.
- **Acceptance Criteria:** Multi-product P1 & timezone unit/integration tests pass across simulated non-station OS timezones.
- **Tests Required:** `StationClock` timezone tests + Priority 1 competing vs non-competing rule tests.

### P2.2 Fix Broken Module Workflows (Playlist, Cartwall, Audio Editor, Voice Tracker, Scheduler, Logs)
- **Description:**
  - **Stack/Playlist:** Fix `StackHeaderReloadBtn`, atomic server-side Shuffle, per-queue-item Segue editor (stop mutating global `OutroMs`), Future Schedule date tab (load from `/schedules/events`), RTMS-lock preservation on playlist/clock replace, Undelete preserving metadata, `PlaySpecificQueueItemNowAsync` using full rotator/air-date/SEG pipeline, unified PFL panel opening.
  - **Cartwall:** Fix drag-drop `CategoryId = 3` (`Jingles`), honor `CartPlaybackBehavior` & `OutputRoute`, fix GPIO 0-based `SlotIndex`.
  - **Audio Editor:** Combine `RestStartDatePicker` + `RestStartTimeBox` (and End) on save, enforce `HourlyRestrictionsJson`, use `BroadcastAudioDecoder` in waveform/normalize/auto-cue (OGG/FLAC support), preview unsaved takes, re-index rotator `SortOrder`, revert `_rotatorMembers`, exempt `rotator://` in Scheduler & Queue.
  - **Voice Tracker:** Extract real waveform peaks from unsaved temp WAV (remove fake sine wave), implement real 3-track PFL SEG preview, apply `PrevFadeOutMs`/`NextFadeInMs` on air, guard unsaved take on `Prev VT`/playlist switch, wire embedded Cartwall events.
  - **Scheduler & Format Clocks:** Replace hardcoded `CreateQuickSchedule_Click` with real validated dialog; add Format Clock CRUD editor + `SelectionChanged` summary update.
  - **Logs:** Fix `EXPORT CSV` to export active tab with active filters + RFC-4180 escaping; filter Playback Logs tab in search box; eliminate duplicate activity log fetch.
- **Affected Files:** `Controls/Broadcast*.xaml/.cs`, `src/KrystalPlayout.Audio/AudioProductionService.cs`, `NaudioBroadcastEngine.cs`, `src/KrystalPlayout.Scheduler/PlayoutOrchestrator.cs`, `FormatClockGenerator.cs`.
- **Dependencies:** P1.1, P1.2, P1.3.
- **Expected Behaviour:** Every visible button/dialog/toggle executes real, verified, persisted functionality.
- **Acceptance Criteria:** Zero `BROKEN` or unlabelled `PLACEHOLDER` rows remain in `MODULE_FUNCTIONALITY_MATRIX.md`.
- **Tests Required:** All module unit & UI interaction tests from `MODULE_TEST_PLAN.md`.

---

## P3 — Usability, Settings & Repository Hygiene

### P3.1 Wire or Clean Inert Settings, Station Identity Sync & Maintenance Status
- **Description:** Load `GetMaintenanceStatusAsync()` when opening Maintenance settings; await save before `TestNowPlayingExport`; propagate `UpdateStationIdentity` to all child widgets; wire `ApiHost`/`ApiPort`/`ApiCorsEnabled`/`RtmsSyncIntervalSeconds`/`RtmsAutoSyncEnabled` or remove truly inert toggles (`StartWithWindows`, `VolumeScale`, `KeepScheduled`) so every visible setting has real effect; preserve `_primaryDevice` & `_monitorDevice` on stalled WASAPI recovery.
- **Affected Files:** `src/KrystalPlayout.Service/Program.cs`, `src/KrystalPlayout.Audio/NaudioBroadcastEngine.cs`, `src/KrystalPlayout.Desktop/Controls/BroadcastSettingsDiagnosticsWidget.xaml/.cs`.
- **Dependencies:** P1.2.
- **Expected Behaviour:** Every setting visibly takes effect; device recovery preserves operator hardware choices.
- **Acceptance Criteria:** Settings round-trip and device-recovery tests pass.
- **Tests Required:** Settings persistence & WASAPI recovery tests.

### P3.2 Repository & Deployment Hygiene
- **Description:** Verify `run_local.bat` and `installer/` scripts build into clean non-tracked folders, update `Stop_Krystal_Playout.bat` to request graceful shutdown before fallback kill, update `documentation/ARCHITECTURE.md` to reflect all 23 SQLite tables, and untrack the 4,903 committed build artifacts (`bin/`, `obj/`, `artifacts/`) via `git rm --cached` after verifying zero deployment impact.
- **Affected Files:** `run_local.bat`, `installer/build_portable_zip.ps1`, `documentation/ARCHITECTURE.md`, Git index.
- **Dependencies:** Operator confirmation before `git rm --cached`.
- **Expected Behaviour:** Clean `git status`, small repository footprint, accurate architecture docs.
- **Acceptance Criteria:** `git ls-files bin/ obj/ artifacts/` returns 0 files; Release build and portable ZIP build succeed cleanly.
- **Tests Required:** Portable ZIP & Windows Service install smoke test.

---

## P4 — Regression, API/SignalR & Endurance Verification

### P4.1 Build `WebApplicationFactory` API/SignalR Suite & End-to-End Workflow Test
- **Description:** Implement the full API/SignalR integration suite and the 7-stage `IntegratedBroadcastEndToEndTest` defined in `documentation/MODULE_TEST_PLAN.md`, plus a 24-hour accelerated (`SimulationSpeedFactor`) endurance soak test verifying zero memory/handle leaks, zero orphaned mixer inputs, and 100% playback log & RTMS CoT accuracy.
- **Affected Files:** `tests/KrystalPlayout.Integration.Tests/*`, `tests/KrystalPlayout.Audio.Tests/*`, `tests/KrystalPlayout.Core.Tests/*`, `tests/KrystalPlayout.Scheduler.Tests/*`, `tests/KrystalPlayout.Recovery.Tests/*`.
- **Dependencies:** P0–P3.
- **Expected Behaviour:** All automated suites pass in Release with 0 warnings, 0 errors, and deterministic runtime.
- **Acceptance Criteria:** 100% pass rate across all unit, API, SignalR, recovery, RTMS contract, and endurance tests.
