# Krystal Playout — Comprehensive Module Test Plan (Phase 0 Audit)

**Audit Date:** 2026-12-09  
**Current Baseline:** 28 automated tests passing (`Audio: 6`, `Core: 10`, `Scheduler: 2`, `Recovery: 2`, `Integration: 8`); **0** HTTP/API/SignalR tests; **0** WPF UI interaction tests; **0** real-contract RTMS `import-log` tests.

---

## 1. Test Pyramid & Harness Strategy

- **Unit Tests (`Core.Tests`, `Audio.Tests`, `Scheduler.Tests`):** Pure logic, SQLite repository, deterministic `VirtualBroadcastClock` audio mixing, timezone & conflict evaluation.
- **API & SignalR Integration Tests (new test class in `KrystalPlayout.Integration.Tests` using `WebApplicationFactory<Program>`):** Real HTTP status codes, JSON contracts, `X-Krystal-Api-Key` middleware, RBAC enforcement, SignalR `/hubs/playout` auth & event delivery.
- **UI Interaction Tests (WPF headless/STA ViewModel & `StudioServiceClient` mock-HTTP tests + targeted UI automation):** Verify `ApiResult<T>` error surfacing, optimistic-state prevention, drag-and-drop payload parsing, and close-dialog safety.
- **Cross-Module & Endurance Tests (`Recovery.Tests` / `Integration.Tests`):** Full integrated broadcast workflow, offline/online RTMS recovery, service restart recovery, and multi-hour soak tests.

---

## 2. Module-by-Module Test Plan

### Module 1: On-Air Studio / Stack & Audio Engine
- **Unit Tests:**
  - `PreCueSwap_StampsStartedAtUtcAtActualAirTime_NotPreCueTime`
  - `Crossfade_UsesOutgoingDeckFadeOutMs_AndPreservesIncomingFadeInMs`
  - `StopMainDeck_DoesNotStopActiveCartsOrPfl`
  - `StopAllCarts_DoesNotInterruptOrDropMainDeckAudio`
  - `LiveMicInput_DucksMainDeckOnly_NeverDucksLiveMicSignal`
  - `SilenceDetector_TriggersOnUnexpectedStoppedStateInAutomatedMode`
  - `DeckGainAndEnvelope_ConcurrentReadAndFadeOut_IsThreadSafe`
- **Service / API Integration Tests:**
  - `POST /api/v1/playout/play|pause|stop|next|mode|volume|live-input` return accurate status codes & broadcast `TelemetryUpdated`.
  - `POST /api/v1/queue/shuffle` shuffles only unlocked future items and never moves index 0 or RTMS-locked slots.
- **UI Interaction Tests:**
  - Closing `MainWindow` defaults to "Close UI Only (Keep Service Running)" and never stops audio unless explicitly confirmed.
  - Failed HTTP transport call surfaces visible error banner and does NOT show `"✔"` success.
- **Failure & Recovery Tests:**
  - Stalled WASAPI endpoint recovers using configured `_primaryDevice` and `_monitorDevice` (not silently resetting to default) and emits `OutputDeviceStateChanged`.
  - Unhandled exception in audio callback/event handler never crashes `KrystalPlayout.Service`.
- **Acceptance Criteria:** Zero audible dropouts during cart stops, accurate `StartedAtUtc` within ±50ms of actual air time, zero deadlocks under 100 rapid play/stop/crossfade transitions.

### Module 2: Playlist Manager
- **Unit Tests:**
  - `QueuePersistence_RoundTripsVoiceTrackSegLinksEomAndFadesAcrossRestart`
  - `LoadPlaylistReplace_PreservesRtmsLockedScheduledEvents`
  - `RestoreDeletedItem_PreservesCrossfadeScheduledTimeAndSource_EvenIfMediaAlreadyQueued`
  - `SegueUpdate_PersistsPerQueueItemCrossfade_WithoutMutatingGlobalMediaOutroMs`
- **Service / API Integration Tests:**
  - `POST /api/v1/queue/jump|move-batch|copy-batch|insert-at|restore` enforce RTMS locks and return `409 Conflict` when blocked.
  - `GET /api/v1/schedules/events?date={futureDate}` populates Future Schedule tab accurately.
- **UI Interaction Tests:**
  - `NOW` button from a non-live tab awaits tab switch and scrolls to active `AIR` row.
  - Double-click Cue in `BroadcastPlaylistWidget` opens and drives `PflCueDeckPanel`.
  - Station Playlists add/remove/reorder updates visible tabs immediately.
- **Cross-Module Tests:** Editing queue in Playlist Widget reflects immediately in Stack and Voice Tracker via single `QueueUpdated` push without duplicate full-library REST storms.
- **Acceptance Criteria:** 100% metadata fidelity across service restarts; RTMS-locked ads never lost on playlist/clock replace.

### Module 3: Audio Library
- **Unit Tests:**
  - `UpsertMediaItem_And_GetMediaLibrary_PreserveAllExtendedFields` (`AssetType`, `EomMs`, `StartDateUtc`, `HourlyRestrictionsJson`).
  - `CheckMediaDeletionSafety_BlocksWhenReferencedByRotatorOrVoiceTrack` (inside `_writeLock` — no TOCTOU).
  - `ExtractWaveformPeaks_DecodesWavMp3FlacAndOgg` via `BroadcastAudioDecoder`.
  - `GetMediaById_QueriesSingleRowByPrimaryKey`.
- **Service / API Integration Tests:**
  - `DELETE /api/v1/media/{id}` enforces server-side RBAC (`403` for Presenter/Viewer) and dependency checks (`409` when referenced).
- **UI Interaction Tests:**
  - `LibCtxPlayNow` plays the exact inserted `QueueItemId` and aborts cleanly if insert fails.
  - No legacy delete path bypasses safe-deletion dialog.
- **Acceptance Criteria:** Deleting media can never leave dangling references in queue, playlists, schedules, carts, rotators, or voice tracks.

### Module 4: Cartwall
- **Unit Tests:**
  - `TriggerCart_HonorsPlayToEnd_RestartOnTrigger_And_LoopUntilStopped`
  - `TriggerCart_RoutesToPflBus_WhenOutputRouteIsCueMonitor`
  - `ConcurrentDoubleClickTrigger_NeverOrphansAudioInMasterMixer`
  - `CartSlotIndex_ConsistentZeroBasedAcrossSeedingApiAndGpio`
- **Service / API Integration Tests:**
  - `POST /api/v1/cartwall/pages` & `DELETE /api/v1/cartwall/buttons/{id}` enforce server-side RBAC.
  - `POST /api/v1/gpio/trigger` with `CART_FIRE` target `1` fires Slot 1 (F1) accurately.
- **UI Interaction Tests:**
  - Drag-drop audio file onto pad assigns `CategoryId = 3` (`Jingles`), NOT `2` (`Advertisements`).
  - `F1–F8` on an empty pad does NOT fall through to any hidden legacy bank.
  - Right-click `Cue (PFL)` opens `PflCueDeckPanel` and shows error if service returns failure.
- **Acceptance Criteria:** Zero orphaned cart audio, zero misclassification as ads, 100% live countdown/meter visibility when main deck is stopped.

### Module 5: Audio Editor
- **Unit Tests:**
  - `AudioProductionService_NormalizeAndAutoCue_SupportsWavMp3FlacOgg`
  - `AudioProductionService_StopCapture_DoesNotDeadlockUnderConcurrentDataAvailable`
  - `AirDateAndHourlyRestrictions_EnforcedByOrchestratorAndFormatClock`
  - `RotatorAsset_ExemptFromMissingFileChecksInSchedulerAndQueue`
- **Service / API Integration Tests:**
  - `POST /api/v1/audio-editor/normalize` and `/auto-cue` succeed on 5-minute files without hitting 10s HTTP timeout.
- **UI Interaction Tests:**
  - `SaveBtn_Click` combines `RestStartDatePicker` + `RestStartTimeBox` and `RestEndDatePicker` + `RestEndTimeBox`.
  - Unsaved recorded take can be previewed on PFL before saving.
  - `RevertBtn_Click` reverts both metadata and `_rotatorMembers`.
- **Acceptance Criteria:** All restriction dates/times persist and enforce on air; recording never deadlocks; rotators work in Queue, Playlist, Format Clocks, and Scheduler.

### Module 6: Voice Tracker
- **Unit Tests:**
  - `VoiceTrackerTransition_PrevFadeOutAndNextFadeIn_AppliedDuringOnAirSeg`
  - `VoiceTracker_ExtractsRealWaveformPeaks_FromUnsavedTempWavFile`
- **Service / API Integration Tests:**
  - `POST /api/v1/voice-tracker/save` persists session, version, transition, updates queued slot, and survives service restart.
  - `POST /api/v1/voice-tracker/distribution` enforces server-side RBAC for override.
- **UI Interaction Tests:**
  - Switching slots via `Prev VT` or Slide-Up Playlist with `_hasUnsavedTake == true` prompts/saves instead of discarding audio.
  - `SEG Preview` auditions Pre-Cut tail → VT → Post-Cut head overlap on isolated PFL bus.
  - Embedded Cartwall `WorkflowRequested` and `InsertAssetSelected` events fire properly.
- **Acceptance Criteria:** Real waveforms (zero fake sine waves), accurate 3-track PFL segue preview, zero silent take loss.

### Module 7: Scheduler & Format Clocks
- **Unit Tests:**
  - `ExecuteSchedulerTick_QueuesDueCommercialPod_InExactPriorityAscOrder` (Priority 1 first, then 2, then 3).
  - `ExecuteSchedulerTick_MultiplePlayImmediatelyDueEvents_PlaysFirstAndQueuesRest` (no self-interruption).
  - `StationClock_EvaluatesSchedulesAndLogsUsingConfiguredTimeZoneId_NotOsLocalTime`
  - `ScheduleUpdateOrDeactivation_ReconcilesMaterializedScheduleEvents`
  - `PriorityOneConflict_AllowsMultipleNonCompetingProducts_BlocksCompetingCategoryOrExclusiveMode`
  - `PriorityOneConflict_ChecksDaysOfWeekAndWeeksOfMonthOverlap`
- **Service / API Integration Tests:**
  - Unified `POST /api/v1/schedules` validates conflicts and returns `409 Conflict` with structured conflict details.
  - `POST /api/v1/clocks` (create/edit) and `DELETE /api/v1/clocks/{id}` round-trip cleanly.
- **UI Interaction Tests:**
  - `+ CREATE SCHEDULED BREAK / EVENT` opens real validated dialog (no hardcoded dummy data).
  - `FormatClockCombo` updates summary on selection and supports create/edit/delete.
- **Acceptance Criteria:** Commercial pods air in exact Priority 1 → N order; non-competing Priority 1 products coexist per configured rules; station timezone respected regardless of Windows PC timezone.

### Module 8: RTMS Advertising Integration (Dual-Side Contract Tests)
- **Unit & Contract Tests (Playout + RTMS):**
  - `RtmsImportLog_NeverMarksMissedOrErrorAsPlayed` (RTMS `TransmissionController::importLog` honors `status` & `is_actual_playout`; CoT excludes unplayed spots).
  - `RtmsImportLog_EnforcesIdempotencyKey_PreventsDuplicateTransmissions`
  - `RtmsImportLog_PayloadIncludesRtmsScheduleId_RealFileName_ActualDuration_StationTimeZone`
  - `RtmsSchedulePull_HonorsTypeShiftOverrideCancel_AndHourPointsOverride_WithoutMutatingMasterSchedule`
  - `RtmsSchedulePull_FullyCancelledDay_DoesNotFabricate0800Spot`
  - `RtmsSchedulePull_ParsesWeeksOfMonth_RepeatOptions_AndPrunesSoftDeletedSchedules`
  - `RtmsMediaDownload_UsesAtomicTempSwap_AndValidatesChecksumOrSize_NeverCachesTruncatedFile`
  - `RtmsSync_Surfaces401And403LicenseLockdown_NeverReportsSuccessOnAuthFailure`
  - `PlayoutRepository_EnqueuesInterruptedAndPartiallyPlayedCommercialsToRtms`
- **Offline / Failure Recovery Tests:**
  - RTMS goes offline for 4 hours → Playout continues airing cached ads using local `schedules` + `schedule_exceptions`, buffers all verified `Completed`/`PartiallyPlayed`/`Interrupted`/`Missed` logs in `sync_queue` → RTMS returns online → all logs sync idempotently with zero duplicates and accurate CoT.
- **Acceptance Criteria:** Zero false `PLAYED` certifications in CoT; zero phantom `08:00` spots; zero corrupt cached audio files.

### Module 9: Playback Logs & Reports
- **Unit Tests:**
  - `RecordPlaybackLog_OnConflictUpdate_IncrementsPlayCountOnceOnly`
  - `GetPlaybackLogsByDate_QueriesSqlDateRangeWithIndex_Beyond500Rows`
- **UI Interaction Tests:**
  - `EXPORT CSV` exports the **active tab** (Activity Log OR Verified Playback Logs) respecting search/date filters with RFC-4180 escaping.
  - Search box filters both Activity Log and Playback Logs tabs.
- **Acceptance Criteria:** Accurate play counts, fast historical queries across months of logs, valid CSV exports for both tabs.

### Module 10: Settings, Security & System Diagnostics
- **Service / API Integration Tests:**
  - `X-Krystal-Api-Key` middleware enforces unified `ApiAccessKey` on **both** `/api/v1/*` and `/hubs/playout` using constant-time comparison.
  - `GET /api/v1/settings` redacts `RtmsApiKey`, `ApiAccessKey`, and any passwords.
  - `POST /api/v1/auth/login` issues signed session token; unauthenticated requests to `/admin/shutdown`, `/admin/clear-demo-records`, `/settings`, `DELETE /media/{id}` return `401`; under-privileged roles return `403`.
  - `GET /api/v1/schedules/events?date=invalid` returns `400 Bad Request` (not raw `500`).
  - `PurgeAllOperationalAndDemoRecords` clears all operational tables without leaving orphans.
- **UI Interaction Tests:**
  - `StudioServiceClient` sends `X-Krystal-Api-Key` + `Authorization: Bearer` on HTTP and SignalR; recovers automatically after a 60-second service outage.
  - `SaveStationSettings` propagates updated station name to all child widgets.
  - `TestNowPlayingExport` awaits save before testing.
- **Acceptance Criteria:** Zero plaintext secret leaks, zero client-spoofable RBAC, zero inert settings.

---

## 3. Complete Integrated Broadcast Workflow Test (End-to-End Acceptance)

**Scenario: 24/7 Live + Automated Broadcast & RTMS Reconciliation (`IntegratedBroadcastEndToEndTest`)**
1. **Auth & Sync:** Service starts with configured `TimeZoneId` (`Africa/Lagos`), authenticates to RTMS, pulls active schedules (including 2 non-competing Priority 1 products at `10:00`, 1 Priority 2 spot at `10:00`, and a same-day `cancel` exception on another spot), and atomically downloads verified commercial audio.
2. **Clock & Voice Track:** Operator generates Hour 10 from a Format Clock (enforcing Artist/Title separation, including a Rotator asset), inserts a Voice Track between Track 1 and Track 2, records a take, configures SEG overlap, and saves VT without interrupting on-air audio.
3. **Live Assist + Cartwall + PFL:** While Track 1 is on air, operator auditions Track 3 on isolated PFL bus (verifying zero bleed on main bus), fires Cartwall F1 jingle (`▶ PLAYING` + live countdown + VU meters), and stops F1 cleanly (verifying zero dropout on Track 1).
4. **Commercial Break Pod Execution:** At `10:00`, Scheduler queues the 3 due spots in exact order (`P1-A`, `P1-B`, `P2`), preserving RTMS locks even if operator loads/replaces a music playlist. All 3 air with accurate `StartedAtUtc` (not pre-cue time) and full `PlayedDurationMs`. Cancelled spot does NOT air and no phantom `08:00` spot exists.
5. **Offline Outage & Desktop Restart:** RTMS disconnects; operator closes Desktop UI (confirming default "Keep Service Running") while Track 2 → VT SEG → Track 3 plays uninterrupted; operator reopens Desktop UI and SignalR hydrates full state.
6. **Failure & RTMS Recovery:** One ad fails due to simulated missing audio (`Failed` logged, `PlayedDurationMs = 0`). RTMS reconnects → outbox pushes all 4 ad results idempotently → RTMS CoT reports **3 `PLAYED`** and **1 `ERROR/MISSED`** (never 4 `PLAYED`), and re-pushing the same batch creates **0 duplicates**.
7. **Service Restart Recovery:** Service restarts mid-track → in-flight `Started` log marked `Interrupted`, queue preserves remaining VT/EOM/Fade/RTMS-lock metadata, and SQLite hot backup verifies intact.
