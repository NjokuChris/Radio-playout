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


