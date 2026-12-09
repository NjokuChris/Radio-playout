# Krystal Playout — Module Dependency Map (Phase 0 Audit)

**Audit Date:** 2026-12-09  
**Solution:** `c:\projects\radio_playout\KrystalPlayout.sln` (9 `src/` projects, 5 `tests/` projects) + Companion RTMS `c:\projects\radio_mgt\backend`.

---

## 1. Project-Level Dependency Graph

```mermaid
flowchart TD
    Shared["KrystalPlayout.Shared (DTOs, Enums)"]
    Core["KrystalPlayout.Core (IAudioEngine, IAudioProductionService, LibrarySearchParser)"]
    Data["KrystalPlayout.Data (PlayoutRepository, BroadcastMaintenanceService)"]
    Audio["KrystalPlayout.Audio (NaudioBroadcastEngine, AudioMixingChannels, AudioProductionService)"]
    Scheduler["KrystalPlayout.Scheduler (PlayoutOrchestrator, BroadcastScheduleEvaluator, FormatClockGenerator, NowPlayingExporter)"]
    RTMS["KrystalPlayout.RTMS (RtmsIntegrationAdapter)"]
    API["KrystalPlayout.API (PlayoutApiEndpoints, PlayoutHub)"]
    Service["KrystalPlayout.Service (Program, KrystalPlayoutBackgroundWorker)"]
    Desktop["KrystalPlayout.Desktop (WPF Studio, MainWindow, StudioServiceClient, 5 Controls)"]
    RtmsSrv["Krystal RTMS Laravel 10 Backend (HTTP/JSON + Sanctum)"]

    Core --> Shared
    Data --> Shared
    Audio --> Core
    Audio --> Shared
    Scheduler --> Core
    Scheduler --> Data
    Scheduler --> Shared
    RTMS --> Data
    RTMS --> Shared
    API --> Core
    API --> Data
    API --> Scheduler
    API --> RTMS
    API --> Shared
    Service --> API
    Service --> Audio
    Service --> Core
    Service --> Data
    Service --> RTMS
    Service --> Scheduler
    Desktop --> Core
    Desktop --> Shared
    Desktop -. "HTTP REST + SignalR (/hubs/playout)" .-> Service
    RTMS -. "HTTP REST + Bearer Token" .-> RtmsSrv
```

- **Project-level circular dependencies:** None. Project references form a clean DAG.
- **Architectural coupling issue:** `KrystalPlayout.Desktop` maintains an independent HTTP+SignalR boundary (good), **however** inside `KrystalPlayout.Desktop`, `MainWindow.xaml.cs` (4,802 lines) acts as a god-object mediator with tangled bidirectional callbacks and duplicated state across child widgets.

---

## 2. UI-to-Service Communication Map (`StudioServiceClient` → `PlayoutApiEndpoints`)

All Desktop modules communicate exclusively via `StudioServiceClient` (`http://127.0.0.1:5188` hardcoded in `MainWindow.xaml.cs:89`) and SignalR Hub `/hubs/playout`.

| Operator Module | Desktop Files | REST Endpoints Consumed | SignalR Events Consumed |
| :--- | :--- | :--- | :--- |
| **1. On-Air Studio / Stack & PFL** | `MainWindow.xaml/.cs` | `GET /health`, `/telemetry`, `/queue`, `/time-announcer/config`, `/prelisten/status`; `POST /playout/play`, `/pause`, `/stop`, `/next`, `/mode`, `/volume`, `/live-input`, `/queue/enqueue`, `/queue/insert-at`, `/queue/reorder`, `/queue/{id}/play-now`, `/time-announcer/trigger`, `/time-announcer/config`, `/prelisten/start`, `/start-file`, `/toggle-pause`, `/stop`, `/seek`, `/volume`, `/media/{id}/cue-points`, `/media`, `/settings`, `/admin/shutdown`; `DELETE /queue/{id}` | `TelemetryUpdated`, `QueueUpdated`, `PlaybackLogged`, `DomainStateChanged` |
| **2. Playlist Manager** | `BroadcastPlaylistWidget.xaml/.cs`, `MainWindow.xaml/.cs` (`StationPlaylistEditorPanel`) | `GET /queue`, `/queue/deleted`, `/media`, `/playlists`, `/logs/playback/by-date`; `POST /queue/jump`, `/queue/move-batch`, `/queue/copy-batch`, `/queue/insert-at`, `/queue/reorder`, `/queue/{id}/play-now`, `/queue/restore/{id}`, `/playlists`, `/playlists/{id}/load`, `/prelisten/start`, `/media/{id}/cue-points`, `/media`; `DELETE /queue/{id}`, `/playlists/{id}` | `TelemetryUpdated`, `QueueUpdated`, `DomainStateChanged("playlists" \| "voicetracks" \| "reconnect")` |
| **3. Audio Library** | `BroadcastLibraryWidget.xaml/.cs`, `MainWindow.xaml/.cs` (`LegacyMediaVaultPanel`) | `GET /media`, `/media/search`, `/media/categories`, `/media/{id}/waveform`, `/media/{id}/delete-check`, `/media/{id}/extended`; `POST /media`, `/media/{id}/quick-edit`, `/queue/insert-at`, `/queue/{id}/play-now`, `/queue/enqueue`; `DELETE /media/{id}` | `DomainStateChanged("media" \| "reconnect")` |
| **4. Cartwall** | `BroadcastCartwallWidget.xaml/.cs`, `MainWindow.xaml/.cs` (legacy) | `GET /cartwall/pages`, `/carts`, `/media`; `POST /cartwall/pages`, `/cartwall/buttons/swap`, `/carts`, `/carts/{id}/trigger`, `/carts/{id}/stop`, `/carts/stop-all`, `/media`, `/prelisten/start-file`; `PUT /cartwall/pages/{id}`; `DELETE /cartwall/pages/{id}`, `/cartwall/buttons/{id}` | `TelemetryUpdated` (`ActiveCarts`), `DomainStateChanged("cartwall" \| "reconnect")` |
| **5. Audio Editor** | `BroadcastAudioEditorWidget.xaml/.cs` | `GET /media/categories`, `/media/{id}/extended`, `/media/{id}/waveform`, `/audio-editor/rotators/{id}/members`, `/audio-editor/rotators/{id}/resolve`; `POST /media`, `/audio-editor/record/start`, `/stop`, `/chase`, `/audio-editor/normalize`, `/audio-editor/auto-cue`, `/audio-editor/rotators/{id}/members`, `/prelisten/start`, `/prelisten/stop` | `TelemetryUpdated` (PFL status) |
| **6. Voice Tracker** | `BroadcastVoiceTrackerWidget.xaml/.cs` (embeds `BroadcastCartwallWidget`) | `GET /voice-tracker/session/{id}`, `/media/{id}/waveform`, `/queue`; `POST /voice-tracker/save`, `/voice-tracker/distribution`, `/voice-tracker/audit`, `/prelisten/start`, `/prelisten/start-file`, `/prelisten/stop`, `/audio-editor/record/start`, `/stop` | `TelemetryUpdated` (PFL status), `QueueUpdated` |
| **7. Scheduler & Format Clocks** | `MainWindow.xaml/.cs` (`ViewScheduler`) | `GET /schedules`, `/schedules/events`, `/clocks`; `POST /schedules`, `/clocks/{id}/generate` (Unused client methods: `POST /clocks`, `DELETE /clocks/{id}`) | `DomainStateChanged("schedules" \| "reconnect")` |
| **8. RTMS Advertising** | `MainWindow.xaml/.cs` (`ViewRtmsAdvertising`) | `GET /schedules`, `/schedules/events`, `/media`; `POST /rtms/login`, `/rtms/sync`, `/schedules/create-validated`, `/schedules/materialize`, `/schedules/fire-event/{id}`; `DELETE /schedules/{id}` | `TelemetryUpdated` (`RtmsSyncStatus`, `PendingRtmsSyncCount`), `DomainStateChanged("schedules" \| "reconnect")` |
| **9. Playback Logs & Reports** | `MainWindow.xaml/.cs` (`ViewPlaybackLogs`) | `GET /logs/activity`, `/logs/playback` | `PlaybackLogged`, `DomainStateChanged("reconnect")` |
| **10. Settings & Diagnostics** | `MainWindow.xaml/.cs` (`ViewSettings`, `ViewAudioDiagnostics`) | `GET /devices`, `/settings`, `/now-playing/config`, `/maintenance/status` (unused in UI); `POST /devices/switch`, `/prelisten/device`, `/settings`, `/rtms/test`, `/rtms/sync`, `/now-playing/config`, `/now-playing/test`, `/maintenance/backup-now`, `/maintenance/scan-media`, `/gpio/trigger`, `/admin/clear-demo-records` | `TelemetryUpdated` (`ActiveOutputDevice`, `IsUsingBackupOutput`, `ActiveAlerts`) |

---

## 3. SignalR Real-Time Event Map (`PlayoutHub` at `/hubs/playout`)

| Event Name | Server Producer | Payload DTO | Desktop Subscribers & Side Effects |
| :--- | :--- | :--- | :--- |
| `TelemetryUpdated` | `KrystalPlayoutBackgroundWorker` (coalesced ~75ms, urgent on Status / PlaybackEventId / ActiveCarts.Count change) | `PlaybackTelemetryDto` | `MainWindow.UpdateTelemetryUi` → updates On-Air header, VU meters, PFL deck, **collapsed** `StackMetallicHeader` & `PlaylistNowPlayingRowBanner`, plus forwards to `AdvancedPlaylistWidget`, `StudioCartwallWidget`, `StudioAudioEditorWidget`, `StudioVoiceTrackerWidget`. |
| `QueueUpdated` | `PlayoutOrchestrator.QueueUpdated` | `List<QueueItemDto>` | `MainWindow.OnQueueReceived` → updates `QueueDataGrid` + forwards to `AdvancedPlaylistWidget` and `StudioVoiceTrackerWidget`. |
| `PlaybackLogged` | `PlayoutOrchestrator.PlaybackLogged` | `PlaybackLogDto` | `MainWindow.OnPlaybackLogged` → prepends to `PlaybackLogsDataGrid` AND triggers `RefreshLogsInternalAsync()` (full REST re-fetch). |
| `DomainStateChanged` | `PlayoutOrchestrator.DomainStateChanged` + `BroadcastMaintenanceService` | `DomainChangeDto` (`Domain`, `Action`, `EntityId`) | `MainWindow.OnDomainStateChanged` → dispatches REST reloads for `"media"`, `"cartwall"`, `"playlists"`, `"voicetracks"`, `"schedules"`, `"reconnect"`. |

---

## 4. Shared DTOs & Enums Inventory (`KrystalPlayout.Shared`)

- **Core DTOs (`Dtos.cs`):** `MediaItemDto`, `MediaCategoryDto`, `QueueItemDto`, `DeletedPlaylistItemDto`, `PlaybackTelemetryDto`, `ActiveCartPlaybackDto`, `PrelistenStatusDto`, `PlaybackLogDto`, `ActivityLogDto`, `PlaylistDto`, `PlaylistItemDto`, `ScheduleDto`, `ScheduleEventDto`, `CartWallItemDto`, `CartwallPageDto`, `AudioDeviceDto`, `TimeAnnouncerConfigDto`, `VoiceTrackSessionDto`, `VoiceTrackVersionDto`, `VoiceTrackTransitionDto`, `RotatorMemberDto`, `FormatClockDto`, `FormatClockSlotDto`, `NowPlayingConfigDto`, `MaintenanceStatusDto`, `DomainChangeDto`, `RtmsSyncResultDto`, `LibrarySearchResultDto`, `MediaDeleteSafetyDto`, `MediaWaveformDto`.
- **Enums (`Enums.cs`):** `OperatingMode`, `ModeTransitionPolicy` *(unused)*, `MediaCategoryType` *(missing categories 11 & 12)*, `PlaybackStatus`, `PlaybackRecordStatus`, `PlaybackSourceType`, `TimeAnnouncementInterval`, `TimeAnnouncementDeliveryMode`, `AudioDriverType`, `AudioDeviceRole`, `CartPlaybackBehavior` *(partially ignored)*, `CartwallActionType`, `MediaAssetType`, `ScheduleFrequencyType` *(unused)*, `ScheduleInterruptPolicy`, `UserRole`, `VoiceTrackSessionState`, `VoiceTrackDistributionStatus`.

---

## 5. SQLite Database Tables (23 Tables in `PlayoutRepository.cs`)

| # | Table | Primary Owners / Modules | Referential / Integrity Notes |
| :---: | :--- | :--- | :--- |
| 1 | `users` | Auth / Settings | Seeded with 5 hardcoded default accounts; static-salt SHA-256. |
| 2 | `system_settings` | Settings, RTMS, API Security, Now-Playing | Stores plaintext `ApiKey`, `ApiAccessKey`, `RtmsApiKey`. |
| 3 | `audio_devices` | Audio Diagnostics / Settings | Device role & driver preferences. |
| 4 | `media_categories` | Library, Audio Editor, Format Clocks | Seeds 12 categories (enum only has 10). |
| 5 | `media_files` | Library, Audio Editor, Stack, Cartwall, RTMS | Missing index on `file_path`; `UpsertMediaItemAsync` omits extended columns. |
| 6 | `rotator_members` | Audio Editor, Orchestrator | **Not checked** by `CheckMediaDeletionSafetyAsync`. |
| 7 | `playlists` | Station Playlists | Saved playlists. |
| 8 | `playlist_items` | Station Playlists | Checked by safe-delete. |
| 9 | `playback_queue` | On-Air Stack, Playlist Widget, Scheduler | **Missing** VT & SEG columns (`is_voice_track`, `voice_track_session_id`, `linked_prev/next_media_id`, `is_copy`). |
| 10 | `deleted_playlist_items` | Playlist Widget (Undelete) | Not cleared by `PurgeAllOperationalAndDemoRecordsAsync`. |
| 11 | `schedules` | Scheduler, RTMS Ads | `hour_points_json` mutated in-place by RTMS same-day exceptions! Missing `weeks_of_month`, `radioboss_options`, `rtms_updated_at`. |
| 12 | `schedule_events` | Scheduler, RTMS Ads | `INSERT OR IGNORE` prevents updates when parent schedule changes. No secondary index. |
| 13 | `cartwall_pages` | Cartwall | Multi-page tabs. |
| 14 | `cart_wall_items` | Cartwall, GPIO | References `media_id` (original Library asset); seeding uses 1-based `SlotIndex` while GPIO uses 0-based. |
| 15 | `playback_logs` | Orchestrator, Logs, RTMS CoT | No secondary indexes; `GetPlaybackLogsByDateAsync` slices top 500 globally. |
| 16 | `sync_queue` | RTMS Outbox | Only enqueues `Completed`/`Failed`/`Missed` (omits `Interrupted`/`PartiallyPlayed`). |
| 17 | `silence_incidents` | Silence Detector | Recorded on silence start/resolve. |
| 18 | `error_logs` | All Backend Services | Not cleared by demo purge. |
| 19 | `activity_logs` | All Modules (Audit Trail) | No secondary index; fetched twice per UI refresh. |
| 20 | `voice_track_sessions` | Voice Tracker | **Not checked** by `CheckMediaDeletionSafetyAsync`. |
| 21 | `voice_track_versions` | Voice Tracker | **Not checked** by `CheckMediaDeletionSafetyAsync`. |
| 22 | `voice_track_transitions` | Voice Tracker, Orchestrator | `PrevFadeOutMs` / `NextFadeInMs` persisted but ignored on air. |
| 23 | `format_clocks` & `format_clock_slots` | Scheduler / Format Clocks | Seeded default clock; no UI CRUD editor. |

---

## 6. Audio Engine Internal Dependencies (`KrystalPlayout.Audio`)

```mermaid
flowchart LR
    Decoder["BroadcastAudioDecoder (WAV/MP3/FLAC/OGG/AAC)"] --> Deck["ActiveDeckChannel (Main & Fading)"]
    Decoder --> Cart["ActiveCartChannel (Cartwall)"]
    Decoder --> PflDeck["ActiveDeckChannel (PFL/Cue)"]
    Mic["WaveInEvent (Live Mic - Device 0)"] --> MasterMixer["MixingSampleProvider (_masterMixer)"]
    Deck --> MasterMixer
    Cart --> MasterMixer
    MasterMixer --> MasterBus["MasterMeterAndGainSampleProvider (-1.0 dBTP Limiter + DuckingDb)"]
    MasterBus --> PrimaryOut["WASAPI / ASIO / VirtualBroadcastClock"]
    PflDeck --> PflMixer["MixingSampleProvider (_prelistenMixer)"]
    PflMixer --> PflBus["MasterMeterAndGainSampleProvider (PFL)"]
    PflBus --> MonitorOut["WASAPI Monitor / Virtual Clock"]
```

- **Key Isolation Defect:** `Mic` feeds into `MasterMixer` **before** `MasterBus.DuckingDb`, causing live mic ducking to duck the presenter's own voice.
- **Key Continuity Defect:** `StopAllCartsAsync` calls `MasterMixer.RemoveAllMixerInputs()` and re-adds `Deck`, creating an audible dropout window on `PrimaryOut`.

---

## 7. RTMS Integration Dependencies (`KrystalPlayout.RTMS` ↔ `radio_mgt/backend`)

| Integration Flow | Playout Caller | RTMS Endpoint & Controller | Status |
| :--- | :--- | :--- | :--- |
| Health Probe | `RtmsIntegrationAdapter.SynchronizeAsync` | `GET /api/health` (exempt from `VerifyLicense`) | Works, but masks `403 LICENSE_LOCKDOWN` on subsequent calls. |
| Operator Login | `RtmsIntegrationAdapter.LoginAsync` | `POST /api/auth/login` (`AuthController::login`) | Payload compatible; token never expires and has unscoped `['*']` abilities. |
| Schedule Pull | `RtmsIntegrationAdapter.PullSchedulesAsync` | `GET /api/schedules` (`ScheduleController::index`) | **Broken contract** on `exceptions` (`type` & `hour_points_override`), `weeks_of_month`, `radioboss_options`, soft-deletes, and unauthenticated route. |
| Media Download | `RtmsIntegrationAdapter.TryDownloadCommercialAudioAsync` | `GET /api/media/{id}/download` (`MediaController::download`) | **Corrupt-cache risk** (3s shared timeout, non-atomic write, no checksum/size/version). |
| Outbound Playback Log | `RtmsIntegrationAdapter.PushPendingPlaybackLogsAsync` | `POST /api/transmissions/import-log` (`TransmissionController::importLog`) | **Critical compliance defect**: RTMS ignores `status` & `is_actual_playout`, hardcoding `PLAYED`; ignores `X-Idempotency-Key` & `scheduled_time`. |
| Station Timezone | *(Not called by Playout)* | `GET /api/station-settings` (`StationSettingController::index`) | **Missing** in Playout; RTMS endpoint leaks `radioboss_password` unauthenticated. |

---

## 8. Duplicated Responsibilities Identified

1. **Live Queue Display & Control:** Duplicated between `MainWindow`'s Left Stack (`QueueDataGrid`) and `BroadcastPlaylistWidget` (`PlaylistGrid`), both maintaining independent caches and polling/refreshing separately.
2. **Audio Library Views:** Duplicated across 3 UI surfaces — `BroadcastLibraryWidget`, `LegacyMediaVaultPanel` (`MediaLibraryDataGrid`), and collapsed `RightPanelSearchLibrary` (`StudioQuickSearchGrid`, still refreshed on every mutation!).
3. **Cartwall Implementations:** Duplicated between `BroadcastCartwallWidget` and ~800 lines of collapsed legacy Cartwall code in `MainWindow.xaml/.cs` (still polling up to 12 banks on refresh and intercepting `F1–F8` fallthrough!).
4. **Playlist Tabs & Controls:** Duplicated between `StationPlaylistEditorPanel` horizontal tabs and hidden `PlaylistsListBox` + legacy `PlaylistTabsPanel` / `<WebBrowser>` code (~525 lines).
5. **Schedule Creation Endpoints:** Duplicated between unvalidated `POST /api/v1/schedules` and validated `POST /api/v1/schedules/create-validated`.
6. **Service Startup Logging:** `SERVICE_START` logged twice (`PlayoutOrchestrator.cs:69` and `Program.cs:200`).
7. **Activity Log Fetching:** `RefreshLogsInternalAsync` and `RefreshAllTabsAsync` both fetch activity logs back-to-back with different limits (500 then 400).
