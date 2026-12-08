# KRYSTAL PLAYOUT — TECHNICAL DECISIONS (ADRs)

**Product:** Krystal Playout  
**Developer:** Krystal Technologies  
**Tagline:** SMART SOLUTIONS | SECURE FUTURE  

---

## ADR-001: Target Runtime and Framework Selection (.NET 8.0 LTS)

### Context
Krystal Playout must run on Windows 10 version 22H2 (64-bit) and Windows 11 (64-bit) across standard radio studio computers and professional broadcast workstations. It requires a responsive WPF desktop client, an independent background service, local SQLite database access, ASP.NET Core Web API / SignalR for IPC, and low-level Windows audio interoperability (WASAPI / ASIO / WaveOut).

### Decision
Target **.NET 8.0 LTS** (`net8.0` for shared/backend libraries and worker service; `net8.0-windows` for WPF Desktop and Windows Audio hardware abstractions).

### Rationale
- Long-Term Support (LTS) runtime with mature performance, high-throughput `System.Threading.Channels`, and native `IHostedService` / Windows Service integration (`Microsoft.Extensions.Hosting.WindowsServices`).
- Full support for Windows 10 22H2 and Windows 11 x64.
- Supports self-contained deployment so target studio workstations do not require pre-installed runtimes.

---

## ADR-002: Decoupled Background Service Architecture & Real-Time IPC

### Context
A critical operational requirement of Krystal Playout is that **closing, minimizing, or crashing the desktop operator interface must never interrupt audio playback**. Furthermore, when the operator reopens the desktop interface, it must seamlessly reconnect to the running playout engine, synchronize active state, and display real-time VU meters, elapsed/remaining counters, and playlist state without restarting playback.

### Decision
Implement **KrystalPlayout.Service** as an independent Windows Worker Service hosting embedded **ASP.NET Core Kestrel** (bound to configurable local loopback `http://127.0.0.1:5188`) exposing both:
1. **REST API (`KrystalPlayout.API`)**: For deterministic command execution, library CRUD, playlist management, schedule updates, and historical reporting.
2. **SignalR Hub (`/hubs/playout`)**: For high-frequency real-time telemetry (50ms playhead progress, stereo peak/RMS audio levels, active deck states, silence detection alerts, and queue mutations).

### Rationale
- Running Kestrel inside the Worker Service eliminates external web server dependencies (no IIS needed).
- Loopback HTTP + SignalR works reliably across Windows session boundaries (Session 0 service to user desktop session) without Named Pipe ACL friction.
- Allows future remote studio tablet/wallboard monitoring over LAN if enabled by the station administrator.

---

## ADR-003: Audio Engine Abstraction (`IAudioEngine`) and Multi-Deck Mixing Pipeline

### Context
Broadcast automation requires gapless transitions, configurable crossfades, multi-format decoding (MP3, WAV, AAC/M4A, OGG, FLAC), independent Cart Wall instant triggers, live mic/line-in routing, real-time RMS/peak level metering, silence detection, and graceful fallback when an audio output device is disconnected or running in a headless/virtualized test environment.

### Decision
1. Abstract all audio operations behind `IAudioEngine` in `KrystalPlayout.Core`.
2. Implement `NaudioBroadcastEngine` in `KrystalPlayout.Audio` using:
   - **NAudio (`2.2.1`)** + **NAudio.Vorbis (`1.5.0`)** + Windows Media Foundation (`MediaFoundationReader`) + native FLAC/WAV/MP3 readers.
   - **Continuous 32-bit IEEE Float Mixing Pipeline (`MixingSampleProvider`)** standardized at `44.1 kHz` or `48 kHz` Stereo, ensuring the hardware output stream stays open continuously for **zero-gap transitions** and **smooth overlapping crossfades** between Deck A and Deck B, plus superimposed Cart Wall channels and Live Input routing.
   - **Master Metering & Silence Detection Tap**: A custom `ISampleProvider` wrapper at the master bus that calculates real-time Left/Right Peak and RMS dBFS levels and feeds the deterministic Silence Detector without adding latency.
   - **Hardware Output Abstraction (`IAudioOutputDevice`)**: Supports WASAPI Shared/Exclusive (`WasapiOut`), ASIO (`AsioOut`), WaveOut, and a deterministic **Null/Virtual Broadcast Output Clock (`VirtualAudioOutputDevice`)** that paces IEEE float sample consumption at exact real-time wall-clock rate when no physical sound card is available or during automated CI/recovery testing, ensuring deterministic timing and real decoding verification even on headless machines or when hardware fails.

### Rationale
- Pure Liquidsoap requires an external daemon process and OCaml scripting DSL that complicates frame-accurate C# cart wall triggers and WASAPI/ASIO device switching on Windows.
- NAudio with a persistent `MixingSampleProvider` keeps the WASAPI session open continuously, preventing sound card click/pop between tracks and enabling sample-accurate crossfades.
- Because `IAudioEngine` is strictly decoupled, a Liquidsoap or BASS adapter can also be plugged in without changing Core, Service, or UI code.

---

## ADR-004: Local Persistence with SQLite in WAL Mode

### Context
The station must operate 24/7 regardless of internet connectivity, and power failures or unexpected shutdowns must not corrupt the database or lose playback logs.

### Decision
Use **SQLite** via `Microsoft.Data.Sqlite` with **Write-Ahead Logging (`PRAGMA journal_mode=WAL;`)** and `PRAGMA synchronous=NORMAL;`, `PRAGMA foreign_keys=ON;`.

### Rationale
- WAL mode enables concurrent reads from the UI/API while the background service writes real-time playback logs and sync queue items.
- Explicit schema migration runner (`DatabaseInitializer`) ensures all 16 required normalized tables (`media_files`, `media_categories`, `playlists`, `playlist_items`, `schedules`, `schedule_events`, `playback_queue`, `playback_logs`, `audio_devices`, `cart_wall_items`, `system_settings`, `user_accounts`, `activity_logs`, `sync_queue`, `error_logs`, `silence_incidents`) and foreign-key constraints are created and versioned deterministically.

---

## ADR-005: Non-Invasive Krystal RTMS Integration Adapter

### Context
We inspected the existing **Krystal RTMS** codebase in `C:\projects\radio_mgt\backend`. It is a Laravel 10 + Sanctum application with established endpoints:
- `POST /api/auth/login` (Sanctum bearer token authentication)
- `GET /api/schedules` (returns active commercial campaigns with `client_id`, `media_id`, `product_name`, `media_number`, `start_date`, `end_date`, `days_of_week`, `hour_points`, `duration`, `priority`, `status`, and `exceptions`)
- `GET /api/media` & `GET /api/media/{id}/download` (audio commercial metadata and binary download)
- `GET /api/transmissions`, `POST /api/transmissions/import-log`, `POST /api/transmissions/sync-logs`, `PUT /api/transmissions/{id}` (transmission verification and reconciliation).

### Decision
Build `KrystalPlayout.RTMS` as an isolated adapter with:
1. **Sanctum Token Client**: Authenticates via `/api/auth/login` without modifying RTMS authentication logic.
2. **Inbound Campaign & Media Sync**: Pulls active schedules (`GET /api/schedules`), downloads missing commercial audio files (`GET /api/media/{id}/download`) into managed local media storage, verifies checksum/decodability, and populates local `schedules` and `schedule_events`.
3. **Outbound Persistent Sync Queue (`sync_queue`)**: Every verified commercial playback (`STARTED` -> `COMPLETED`, `FAILED`, or `MISSED`) is written atomically to `playback_logs` and `sync_queue` in SQLite. When RTMS is reachable, `RtmsSyncWorker` dispatches verified playout items via `POST /api/transmissions/import-log` (`items` array with `air_time`, `scheduled_time`, `product_name`, `media_number`, `file_name`, `duration`, `client_name`) and `PUT /api/transmissions/{id}` with idempotency keys and exponential backoff.

---

## ADR-006: Playlist-Centred Broadcast Workstation UI Architecture

### Context
Operational radio presenters and broadcast engineers require immediate visual clarity on the active queue, current track countdown, and instant cartwall triggers without hunting through nested tabs during a live show, while still having one-click access to Library, Playlists, Scheduler, RTMS Advertising, Playback Logs, Audio Diagnostics, and Settings.

### Decision
1. **Three-Column Resizable On-Air Studio Layout (`GridSplitter`)**:
   - **Left (~25%)**: Now Playing deck (title, artist/client, category, source, progress bar, elapsed/total/remaining counters), essential transport controls (`PLAY`, `PAUSE`, `STOP`, `NEXT`, `FADE NEXT`), Up Next strip, and Master Gain / Time Announcer controls.
   - **Centre (~48%)**: Broadcast Playlist & On-Air Log as the primary workspace component, displaying Position, Scheduled/Estimated Time (`DisplayTime`), Media Title & Artist, Category, Duration, Playback State badge (`ON AIR`, `QUEUED`, `UNAVAILABLE`, etc.), and Source, with drag-and-drop reordering that respects `IsRtmsLocked` commercial break locks.
   - **Right (~27%)**: Configurable 8-slot Cartwall with 3 switchable banks (`BANK 1 (IDs)`, `BANK 2 (SWP)`, `BANK 3 (SFX)`), `Queue Mode` vs immediate trigger toggle, right-click media/colour assignment, and `STOP ALL CARTS` isolated from main deck playback.
2. **Strict Real-State `ON AIR` Header Indicator**:
   - The header `ON AIR` indicator is driven exclusively by real audio engine transmission state (`PlaybackStatus.Playing`, `PlaybackStatus.Crossfading`, or `IsLiveInputActive`), displaying `STANDBY (OFF AIR)` or `PAUSED` when not actively transmitting.
3. **Collapsible Navigation Sidebar & Collapsible PFL/Cue Deck**:
   - Compact left sidebar switches cleanly between all 8 operational modules (`On-Air Studio`, `Audio Library`, `Playlist Manager`, `Scheduler`, `RTMS Advertising`, `Playback Logs`, `Audio Diagnostics`, `Settings`) and collapses to a 52px icon rail for compact screens (`1366×768`).
   - Bottom PFL/Cue Deck can be toggled open or collapsed at any time while preserving off-air headphone audition isolation.

---

## ADR-007: Reusable WideOrbit-Inspired Broadcast Playlist Widget, Undelete Recovery & Voice-Track Linkage

### Context
Radio automation operators need a dedicated, reusable Broadcast Playlist Widget capable of live queue manipulation (`NOW`, `JUMP`, `MOVE`, `COPY`, `INSERT`, `INSERT VT`), historical log inspection back to midnight (`00:00`), deleted-item recovery (`Undelete`), hour-by-hour navigation and duration math, and contextual editing — all strictly synchronized with the independent `KrystalPlayout.Service` playback state and RTMS commercial lock rules.

### Decision
1. **Reusable WPF UserControl (`Controls/BroadcastPlaylistWidget.xaml`)**:
   - Hosted inside `ViewPlaylistManager` (with a switcher tab preserving the existing Station Playlists editor) and fed directly by `StudioServiceClient` REST/SignalR telemetry and queue snapshots.
   - Uses a virtualized 8-column `DataGrid` (`TIME`, `PLACE`, `STATUS`, `TITLE`, `ARTIST`, `LENGTH`, `MEDIA ASSET ID`, `VT / EDIT`) distinguishing actual playback timestamps (historical/live) from projected scheduled times (queued).
   - Displays verified playback-state indicators (`●` Completed, `◐` Partial/Interrupted, `○` Skipped, `⊗` Failed, `PLAYING`, `NEXT`, `MISSING`) derived strictly from `playback_logs` and live `PlaybackTelemetryDto`.
2. **Deleted-Item Recovery Table (`deleted_playlist_items`)**:
   - Extended `PlayoutRepository` with a 17th normalized SQLite table `deleted_playlist_items` so every queue deletion captures full item metadata, original position, playlist date, actor, and timestamp without touching the physical media file on disk.
   - Added `/api/v1/queue/deleted` and `/api/v1/queue/restore` endpoints with full `activity_logs` audit trail (`QUEUE_DELETE`, `QUEUE_RESTORE`, `QUEUE_JUMP`, `QUEUE_MOVE`, `QUEUE_COPY`).
3. **RTMS Commercial Lock & Permission Enforcement**:
   - `JumpQueueItemAsync`, `MoveQueueItemsAsync`, `CopyQueueItemsAsync`, and `RemoveQueueItemAsync` enforce `IsRtmsLocked` protection server-side and preserve active audio playback without interruption.
4. **Honest Editor Scope**:
   - `Segue Transition Editor` persists crossfade timing via `/api/v1/prelisten/cue-points`, and `Edit Media` updates metadata and Cue In/Out points via `/api/v1/media`.
   - Voice-track insertion (`INSERT VT`) records `IsVoiceTrack`, `LinkedPrevMediaId`, and `LinkedNextMediaId` on the queue item and surfaces them in the dedicated Voice Track View, while live microphone voice-track recording and multi-track waveform editing remain explicitly scoped for a future audio-editing module.

---

## ADR-008: Professional Broadcast Library Widget, Database-Backed Search Parser & Cross-Widget Insertion

### Context
Radio automation operators require a fast, scalable media asset management surface capable of browsing large libraries without loading all records into memory, parsing WideOrbit-style `CATEGORY/ID`, `CATEGORY/ text`, and duration-range queries, performing safe permission-controlled deletions, and inserting selected assets cleanly into the Playlist, Stack, Player, and Cartwall (Edit Mode only).

### Decision
1. **Single Media Model & Additive SQLite Migrations**:
   - Extended `MediaItemDto` and `media_files` in-place via idempotent `ALTER TABLE` migrations (`product_name`, `description`, `keywords`, `release_year`, `stop_date_utc`, `fade_in_ms`, `fade_out_ms`) and seeded `VT` (Voice Tracks), `PRO` (Promos), and `NWS` (News) in `media_categories` without creating a second media database.
2. **Deterministic Search Parser & SQL Pagination (`LibrarySearchParser` + `SearchMediaLibraryPagedAsync`)**:
   - Parses literal searches across 11 metadata fields, dynamic station category prefixes (`CATEGORY/`, `COM/` alias for `ADV`), numeric Asset ID queries (`COM/1234`), and inclusive duration ranges (`MUS/3:00-3:30`, `MUS/3 minutes to 3 minutes 30 seconds`) while validating bad category codes and inverted duration bounds.
   - Executes all filtering, 8-field sorting (`ASC`/`DESC`), and `LIMIT`/`OFFSET` pagination directly in SQLite.
3. **Non-Destructive Waveform Quick Edit & Dependency-Protected Deletion**:
   - Added `ExtractWaveformPeaks` on `IAudioEngine` / `NaudioBroadcastEngine` and `GET /api/v1/media/{id}/waveform` + `POST /api/v1/media/{id}/quick-edit` to visualize real audio peaks, audition via PFL, and persist trim/fade boundaries without destructively overwriting the original audio file.
   - `CheckMediaDeletionSafetyAsync` and `SafeDeleteMediaAssetAsync` enforce role permissions, block deletion whenever an asset is referenced by active queue, schedules, upcoming events, playlists, or cartwall slots, preserve historical `playback_logs`, and log `MEDIA_DELETE` in `activity_logs`.
4. **Cross-Widget Selection Bridge & Cartwall Edit Mode**:
   - `BroadcastLibraryWidget.SelectedAssetChanged` notifies `BroadcastPlaylistWidget`, Left On-Air Stack, and PFL Player to display contextual insertion controls.
   - Cartwall tile assignment from Library selection is strictly gated by an explicit `✎ Edit: ON/OFF` toggle on the Cartwall header to prevent accidental live overwrites.

---

## ADR-009: Unified Professional Cartwall Widget, Real Audio-Service Countdown Telemetry & Page Persistence

### Context
Radio studios require one unified, consistently named **Cartwall** widget (using "Hotkeys" only as a secondary description/tooltip) supporting multi-page instant playback, custom 4-field display labels, styling, actions, rearrangement, and Insert Mode — while keeping all audio execution strictly inside the independent `KrystalPlayout.Service` background process so UI edits, page switches, or restarts never interrupt live audio.

### Decision
1. **Single Unified `BroadcastCartwallWidget` & Additive Schema (`cartwall_pages` + `cart_wall_items`)**:
   - Added `cartwall_pages` SQLite table and additive columns on `cart_wall_items` (`display_label_2..4`, `text_color_hex`, `font_size`, `action_type`, `action_target`, `output_route`, `fade_out_ms`) while preserving all existing button records.
   - Deleting a Cartwall button or page removes only the Cartwall assignment and never deletes underlying `media_files` or `playback_logs`.
2. **Real Audio-Service Cart Telemetry (`PlaybackTelemetryDto.ActiveCarts`)**:
   - Extended `ActiveCartChannel` and `IAudioEngine.GetActiveCartPlaybacks()` to report actual `ElapsedMs`, `RemainingMs`, `TotalDurationMs`, `IsFading`, and `OutputRoute` over SignalR every 50ms, eliminating any fake UI countdown timers.
   - Pressing an active Cartwall button triggers smooth fade-out via `StopCartAsync(cartId, fadeOutMs)`.
3. **Three Operating Modes & Metadata Preservation**:
   - **Normal Mode** triggers instant playback / page jump / supported workflows (`STOP_ALL_CARTS`, `PLAY_TIME_ANNOUNCEMENT`, `NEXT_PLAYLIST_TRACK`, `FADE_NEXT_TRACK`).
   - **Edit Mode** (unmistakable red state) enables Page Index management, Library asset assignment, click-to-swap rearrangement, 3-tab Button Configuration (`Labels` / `Action` / `Style`), and Delete Button mode.
   - **Insert Mode** selects the underlying original `MediaItemDto` from the Library (never overwriting with custom Cartwall display labels) for insertion into Playlist, Stack, or PFL Player without triggering audio playback.
4. **Output Routing Scope**:
   - Cartwall channels currently mix onto the primary broadcast output bus (`Main Program`), while independent PFL monitoring runs on the dedicated Studio Monitor bus. Multi-bus per-button hardware output assignment (e.g., routing individual carts to arbitrary 3rd/4th sound cards) is explicitly documented as a future multi-bus routing enhancement.

---

## ADR-010: Broadcast Stack / On-Air Console Upgrade (Metallic Header, Continuous Queue, Global Preview & Delete Modes)

### Context
Live studio operators need the Left On-Air / Stack section to present one continuous, ordered playout sequence without multi-tab playlist clutter, topped by a high-contrast metallic broadcast-console header with real-time countdown, Automatic/Manual mode switching, final-10s EOM transition alert, Back Timer, Pause, Reload, Click-to-Move reordering, and global Preview/Delete modes — while preserving all existing transport controls, master volume, time announcer settings, and bottom navigation.

### Decision
1. **Non-Destructive Playlist Tab Removal**:
   - Collapsed the legacy `PlaylistTabsPanel` inside the Left Stack while keeping all saved playlists intact in `playlists` / `ViewPlaylistManager` and preserving the bottom dock `On-Air` navigation button.
2. **Metallic Broadcast-Console Header & Real Timing**:
   - Styled with gunmetal/brushed-steel gradients (`#313B4A` → `#222A36` → `#161C26`).
   - Countdown, light-blue PAUSED state, Intro countdown, final-10s red EOM warning on `AUTOMATIC`/`MANUAL`, and Back Timer (`plannedMs - msUntilTopOfHour`) are driven exclusively by live `PlaybackTelemetryDto` and `_liveQueueCache` from `KrystalPlayout.Service`.
   - `Reload` restarts the last stopped on-air item from the beginning via `InsertMediaAtPositionAsync` + `PlayQueueItemNowAsync`.
3. **Click-to-Move & Global Preview / Delete Modes**:
   - Click-to-Move reorders eligible upcoming Stack events via `MoveQueueItemsAsync` while protecting `IsRtmsLocked` commercials and active playback.
   - Global `Preview` (green) auditions events on the isolated PFL/Cue bus (with `Last 10s` seek and `Lock` panel toggle); Global `Delete` (red) removes scheduled Stack instances into `deleted_playlist_items` (recoverable via Playlist Undelete) without ever deleting Library media or historical playback logs.

---

## ADR-011: Professional Audio Editor Widget, Isolated Audio Production Service & Rotator Resolution

### Context
Studio producers need a full-featured Audio Editor inside Krystal Playout supporting real recording (`Record Now`, threshold-triggered `Armed Record`, `Chase On/Off`), real L/R peak dBFS metering, cue point management (`Cue In`, `Intro`, `EOM` with 0.01s precision), two-pass audio normalization, validity/hourly restrictions, and three distinct asset types (`Audio`, `Multi-Station Media Asset`, and `Rotator`) — without duplicating the Media Library database or interrupting on-air playout.

### Decision
1. **Isolated `IAudioProductionService` / `AudioProductionService`**:
   - Keeps recording (`WaveInEvent`), staging WAV file writing (`FileShare.Read` for safe Chase On inspection), two-pass peak normalization, and sample-level Cue In/EOM detection completely separate from the on-air `NaudioBroadcastEngine` playback pipeline.
   - All recordings and normalized outputs write to safe staging files (`C:\ProgramData\KrystalTechnologies\KrystalPlayout\Staging`) so original Library files are never overwritten until explicitly committed.
2. **Additive Schema & Logical Rotators (`rotator_members`)**:
   - Extended `media_files` additively (`asset_type`, `start_date_utc`, `eom_ms`, `hourly_restrictions_json`, `station_associations_json`, `distribution_status`, `custom_fields_json`) and added `rotator_members` so logical Rotators resolve fairly to actual playable Library assets while skipping disabled/missing members and logging the actual asset played.
3. **Honest Multi-Station Distribution Scope**:
   - Multi-Station Media Assets store station associations and shared identity in SQLite with honest status `Multi-Station Local (Leader/Follower Distribution Service Pending)` until a networked leader/follower replication daemon is deployed.

---

## ADR-012: Professional Voice Tracker Widget, Isolated PFL Cueing, Auto-EOM Capture & Versioned Persistence

### Context
Presenters and producers need a dedicated Voice Tracker workspace to record, preview, trim/segue, and distribute voice tracks between scheduled preceding and following audio assets — without ever interrupting live On-Air playout, duplicating the audio engine, or modifying original adjacent station files.

### Decision
1. **Isolated PFL/Cue Playback + `AudioProductionService` Capture**:
   - All Voice Tracker cueing (Pre-Cut 10s tail, `PLAY PRE-CUT COMPLETELY`, Post-Cut start on Press 3, and Blue Preview of finalized/unsaved WAV takes via `/api/v1/prelisten/start-file`) routes strictly through `NaudioBroadcastEngine`'s isolated PFL/Cue monitor bus so On-Air playback is never interrupted.
   - Real microphone capture reuses `AudioProductionService` (`WaveInEvent`) with real L/R peak dBFS metering and clipping detection.
   - Automatic EOM recording start monitors live 50ms `PlaybackTelemetryDto.Prelisten.ElapsedMs` against the preceding asset's EOM marker with a single-fire guard and writes an audit event (`VOICE_TRACK_AUTO_EOM_START`).
2. **Versioned SQLite Persistence & Non-Destructive Segue Transitions**:
   - Added `voice_track_sessions`, `voice_track_versions`, and `voice_track_transitions` tables in `PlayoutRepository`.
   - Each save copies the finalized WAV into managed `VoiceTracks/` storage with an incrementing version number, registers a real `media_files` asset in Category `10` (`Voice Tracks`), preserves prior versions, and updates the live queued `QueueItemDto` via `PlayoutOrchestrator.UpdateQueueItemVoiceTrackMediaAsync` (`HasSavedVoiceTrack = true`, turning the Playlist row white while keeping `Status = Queued`).
3. **Honest Station Distribution Reporting**:
   - Local station saves report `VoiceTrackDistributionStatus.Distributed`. Authorized manual overrides to external stations require confirmation, log an audit entry (`VOICE_TRACK_DISTRIBUTION_OVERRIDE`), and honestly report `VoiceTrackDistributionStatus.RequiresAttention` because remote multi-station network replication is not yet configured.

---

## ADR-013: Tier 1 Seamless Broadcast Engine, Master True-Peak Limiter & Coalesced SignalR Sync

### Context
To achieve seamless, jitter-free 24/7 broadcast transitions and rock-solid UI/service synchronization, the playout engine must eliminate cold disk opens at transition points, prevent master-bus clipping during overlapping decks/carts/voice tracks, enforce saved metadata rules (Rotators, EOM, Voice-Track SEG overlaps, Repeat modes, Date restrictions) on-air, and prevent SignalR telemetry flooding or stale UI state after reconnects.

### Decision
1. **Master True-Peak Limiter & Next-Deck RAM Pre-Cueing**:
   - Added an instant-attack, 60ms smooth-release stereo-linked limiter (`-1.0 dBTP` default ceiling) to `MasterMeterAndGainSampleProvider`.
   - Added `IAudioEngine.PreCueNextItemAsync` so `PlayoutOrchestrator` pre-opens the next queue item's decoder immediately after a track starts; `PlayItemAsync` swaps the pre-cued deck in with 0ms disk I/O.
2. **On-Air Enforcement of Broadcast Rules**:
   - `PlayoutOrchestrator.PlayNextFromQueueAsync` now enforces `RepeatTrackEnabled` / `RepeatPlaylistEnabled`, `StartDateUtc` / `StopDateUtc` air-window restrictions, `MediaAssetType.Rotator` member resolution, `EomMs` trigger points, and `VoiceTrackTransitionDto` segue overlap curves.
3. **Coalesced SignalR Telemetry + Domain Events + Reconnect Hydration**:
   - `KrystalPlayoutBackgroundWorker` coalesces continuous VU/position telemetry to ~75ms while bypassing throttle immediately on track/status transitions.
   - Added `DomainStateChanged` push notifications (`media`, `cartwall`, `playlists`, `voicetracks`, `settings`) and automatic full-state re-fetch in `StudioServiceClient` on SignalR `Reconnected`.

---

## ADR-014: Tier 2 Format Clocks, Atomic Now-Playing Export & Visual 3-Track Segue Waveforms

### Context
Professional 24/7 radio stations require automated hour-log generation with artist/title separation rules, reliable external Now-Playing metadata output for RDS encoders/OBS/Icecast/websites without leaking commercial spot filenames, and visual multi-track waveform inspection when fine-tuning Voice-Track segues.

### Decision
1. **Format Clocks & Music Scheduler (`format_clocks`, `format_clock_slots`, `FormatClockGenerator`)**:
   - Seeds and persists reusable hour format clocks with configurable `ArtistSeparationMinutes` and `TitleSeparationMinutes`.
   - Seeds separation history from real recent `playback_logs`, rotates least-recently-played eligible assets, skips missing/expired assets, gracefully counts separation relaxations if the library pool is small, and auto-links generated Voice Track slots to adjacent assets.
2. **Atomic Now-Playing Exporter (`NowPlayingExporter`)**:
   - Writes UTF-8 `now_playing.txt` and `now_playing.json` via write-to-temp + `File.Move(overwrite: true)` so external RDS/OBS watchers never read partial files, masks commercial spots when `SkipCommercials = true`, and supports non-blocking HTTP JSON Webhook delivery.
3. **Visual 3-Track Segue Waveform Canvas**:
   - Renders real NAudio peaks for Pre-Cut (Amber), Voice Track (Green), and Post-Cut (Cyan) inside `BroadcastVoiceTrackerWidget`'s `SEG` panel, recalculating visual overlap positions live as transition parameters change.

---

## ADR-015: Tier 3 API Security Middleware, Automated Maintenance & GPIO Hardware Bridge

### Context
24/7 enterprise broadcast studios require automated disaster-recovery backups without pausing SQLite WAL writes, proactive detection of missing/offline NAS audio files, secure remote API access, and deterministic hardware console / StreamDeck fader-start integration.

### Decision
1. **Non-Breaking API Key Security Middleware**:
   - Inspects `/api/v1/*` requests (excluding `/api/v1/health`) and enforces `X-Krystal-Api-Key` when `ApiAccessKey` is configured for remote/LAN callers (or loopback when `ApiRequireKeyOnLoopback=true`).
2. **Automated Maintenance (`BroadcastMaintenanceService`)**:
   - Uses SQLite's native Online Backup API (`CreateDatabaseBackupAsync`) daily with automatic 14-backup retention pruning, and runs a 15-minute disk integrity scanner that updates `media_files.is_missing` and broadcasts `DomainStateChanged("media")` on any change.
3. **Hardware Console / GPIO Bridge (`POST /api/v1/gpio/trigger`)**:
   - Exposes standard broadcast automation triggers (`FADER_START`, `FADER_STOP`, `MIC_ON`, `MIC_OFF`, `CART_FIRE`, `TIME_CHECK`) for broadcast consoles, GPIO adapters, and StreamDeck controllers with full `activity_logs` auditing.






