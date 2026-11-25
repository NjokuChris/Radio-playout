# KRYSTAL PLAYOUT — SYSTEM ARCHITECTURE SPECIFICATION

**Product:** Krystal Playout  
**Developer:** Krystal Technologies  
**Tagline:** SMART SOLUTIONS | SECURE FUTURE  

---

## 1. Executive Summary

**Krystal Playout** is a mission-critical 24/7 radio automation and broadcast playout system for Windows 10 (22H2+) and Windows 11 (64-bit). It separates the real-time broadcast engine and background automation service from the studio operator desktop interface so that studio UI restarts or operator session switches never interrupt on-air audio.

---

## 2. Layered & Service-Oriented Architecture

```
+-----------------------------------------------------------------------------------+
|                        KRYSTAL PLAYOUT DESKTOP (WPF UI)                           |
|  [Dashboard] [Live Assist] [Cart Wall] [Audio Library] [Playlists] [Scheduler]    |
|  [Advertising / RTMS] [Audio Devices] [Reports & Logs] [System Diagnostics]       |
+------------------------------------+----------------------------------------------+
                                     |
              REST API (HTTP/JSON)   |   SignalR Real-Time Telemetry (/hubs/playout)
              http://127.0.0.1:5188  |   (50ms Playhead, Peak/RMS VU, Queue, Alerts)
                                     v
+-----------------------------------------------------------------------------------+
|                  KRYSTAL PLAYOUT BACKGROUND SERVICE (Worker + Kestrel)            |
|                                                                                   |
|  +-----------------------+  +------------------------+  +----------------------+  |
|  | PlayoutOrchestrator   |  | SchedulingEngine       |  | RtmsSyncWorker       |  |
|  | (Auto / Live Assist,  |  | (Time Events, Breaks,  |  | (Sanctum Auth,       |  |
|  |  Queue, Transitions)  |  |  Programmes, Grace)    |  |  Offline Queue Sync) |  |
|  +-----------+-----------+  +------------+-----------+  +----------+-----------+  |
|              |                           |                         |              |
|              v                           v                         v              |
|  +-----------------------------------------------+  +--------------------------+  |
|  |         IAudioEngine (NaudioBroadcastEngine)  |  | SQLite Local Database    |  |
|  |  - Deck A / Deck B Gapless & Crossfade Mixer  |  | (WAL Mode, 16 Normalized |  |
|  |  - Multi-Slot Instant Cart Wall Engine        |  |  Tables, Migrations,     |  |
|  |  - Live Input Router & Master VU / Silence    |  |  Automated Backups)      |  |
|  |  - WASAPI / ASIO / WaveOut / Virtual Clock    |  +--------------------------+  |
|  +-----------------------------------------------+                                |
+-----------------------------------------------------------------------------------+
```

---

## 3. Solution Structure

```
KrystalPlayout/
├── KrystalPlayout.sln
├── src/
│   ├── KrystalPlayout.Shared/       # DTOs, Enums, Contracts, SignalR Events, Constants
│   ├── KrystalPlayout.Core/         # Domain Entities, Interfaces (IAudioEngine, IPlayoutOrchestrator, etc.)
│   ├── KrystalPlayout.Data/         # SQLite WAL Database, Migrations, Repositories, Backup Service
│   ├── KrystalPlayout.Audio/        # NaudioBroadcastEngine, Multi-Deck Mixer, Cart Engine, Silence Detector, Format Decoders
│   ├── KrystalPlayout.Scheduler/    # Deterministic Broadcast Scheduler, Commercial Break Resolver, Priority Engine
│   ├── KrystalPlayout.RTMS/         # Krystal RTMS REST Client, Sanctum Auth, Media Downloader, Persistent Outbox Sync
│   ├── KrystalPlayout.API/          # Controllers, SignalR PlayoutHub, Role-Based Security Middleware
│   ├── KrystalPlayout.Service/      # Independent Windows Worker Service Host, Recovery Watchdog
│   └── KrystalPlayout.Desktop/      # Professional Dark Studio WPF Operator Application
├── tests/
│   ├── KrystalPlayout.Core.Tests/
│   ├── KrystalPlayout.Audio.Tests/
│   ├── KrystalPlayout.Scheduler.Tests/
│   ├── KrystalPlayout.Integration.Tests/
│   └── KrystalPlayout.Recovery.Tests/
├── installer/                       # Windows Service & Desktop Deployment Scripts + Inno Setup / WiX Packaging
├── documentation/                   # Architecture, Operator Manual, RTMS Integration Guide
├── TECHNICAL_DECISIONS.md
├── DEVELOPMENT_STATUS.md
└── README.md
```

---

## 4. Database Schema (16 Normalized SQLite Tables)

1. `media_categories`: `id`, `name`, `code`, `color_hex`, `default_fade_in_ms`, `default_fade_out_ms`, `is_system`, `created_at`
2. `media_files`: `id`, `media_number`, `title`, `artist`, `album`, `category_id`, `file_path`, `original_filename`, `file_size_bytes`, `format`, `duration_ms`, `cue_in_ms`, `cue_out_ms`, `intro_ms`, `outro_ms`, `track_gain_db`, `checksum_sha256`, `is_missing`, `rtms_media_id`, `client_name`, `created_at`, `updated_at`
3. `playlists`: `id`, `name`, `description`, `repeat_mode`, `shuffle_enabled`, `valid_from`, `valid_to`, `is_fallback`, `created_at`, `updated_at`
4. `playlist_items`: `id`, `playlist_id`, `media_id`, `position`, `custom_cue_in_ms`, `custom_cue_out_ms`, `crossfade_ms`, `created_at`
5. `schedules`: `id`, `rtms_schedule_id`, `name`, `schedule_type`, `client_name`, `product_name`, `contract_number`, `media_id`, `playlist_id`, `start_date`, `end_date`, `days_of_week_json`, `hour_points_json`, `priority`, `grace_period_sec`, `interrupt_policy`, `status`, `created_at`, `updated_at`
6. `schedule_events`: `id`, `schedule_id`, `event_type`, `scheduled_date`, `scheduled_time`, `scheduled_timestamp_utc`, `media_id`, `playlist_id`, `priority`, `grace_period_sec`, `execution_status`, `executed_at_utc`, `playback_log_id`, `notes`, `created_at`
7. `playback_queue`: `id`, `position`, `media_id`, `schedule_event_id`, `source`, `queue_status`, `custom_start_ms`, `custom_end_ms`, `crossfade_ms`, `added_by`, `created_at`
8. `playback_logs`: `id`, `media_id`, `media_number`, `media_title`, `media_artist`, `media_category`, `schedule_id`, `schedule_event_id`, `rtms_schedule_id`, `client_name`, `contract_number`, `scheduled_time`, `started_at_utc`, `ended_at_utc`, `played_duration_ms`, `expected_duration_ms`, `completion_status`, `playback_source`, `output_device`, `error_message`, `synced_to_rtms`, `created_at`
9. `audio_devices`: `id`, `device_role`, `driver_type`, `device_identifier`, `friendly_name`, `channels`, `sample_rate`, `buffer_ms`, `exclusive_mode`, `is_active`, `is_available`, `last_verified_at`
10. `cart_wall_items`: `id`, `bank_number`, `slot_index`, `label`, `color_hex`, `shortcut_key`, `media_id`, `playback_behavior`, `volume_db`, `updated_at`
11. `system_settings`: `key`, `value`, `category`, `description`, `updated_by`, `updated_at`
12. `user_accounts`: `id`, `username`, `display_name`, `password_hash`, `role`, `is_active`, `last_login_at`, `created_at`
13. `activity_logs`: `id`, `user_id`, `username`, `role`, `action`, `entity_type`, `entity_id`, `details`, `created_at`
14. `sync_queue`: `id`, `idempotency_key`, `operation_type`, `payload_json`, `playback_log_id`, `status`, `attempt_count`, `next_retry_at_utc`, `last_error`, `created_at`, `updated_at`
15. `error_logs`: `id`, `severity`, `module`, `message`, `exception_detail`, `resolved`, `created_at`
16. `silence_incidents`: `id`, `detected_at_utc`, `resolved_at_utc`, `duration_ms`, `threshold_db`, `operating_mode`, `active_media_id`, `recovery_action_taken`, `notes`

---

## 5. Operating Modes & Safe Transition Rules

- **Automated Playout Mode (`Automated`)**:
  - Continuously monitors `playback_queue` and `schedule_events`.
  - Automatically loads the next queued track into the standby deck and triggers gapless or crossfade transition at `duration - crossfade_ms` (or `cue_out_ms`).
  - Automatically injects scheduled commercial breaks, station IDs, and time-based playlists according to priority and interrupt policy (`WaitForCurrentTrack`, `SoftCrossfadeAtTime`, or `ImmediateHardTime`).
  - If the queue runs dry, pulls from the active scheduled programme playlist or station fallback playlist.
- **Live Assist Mode (`LiveAssist`)**:
  - Current playing track **continues uninterrupted** when switching from Automated to Live Assist.
  - When the current track finishes in Live Assist, playback stops cleanly at the end of the track (auto-advance is paused unless the operator enables `AutoNextInLiveAssist` on a specific sequence).
  - Scheduled commercial breaks and events appear with visual countdown alerts in the Live Assist queue so the presenter can trigger them manually or re-enable Automation.
- **Switching from Live Assist to Automated**:
  - If a track is currently playing, it continues smoothly to completion and the engine automatically transitions into the next item in `playback_queue`.
  - If no track is playing, the engine immediately starts the top item in `playback_queue` (or fallback rotation).

---

## 6. Technical Risks & Mitigations

| Risk | Impact | Mitigation |
| :--- | :--- | :--- |
| Sound card disconnection mid-broadcast | Loss of on-air audio | `NaudioBroadcastEngine` catches device output exceptions immediately, logs the device event, switches to the configured Backup Output Device (or Virtual Broadcast Clock so timing/logging continues accurately), and raises a high-priority Dashboard alert. |
| Corrupted or missing audio file in queue | Dead air / stalled automation | Pre-flight media validation checks file existence and header readability before cueing; if a file fails on load, the engine logs a `FAILED` / `NO_AUDIO` playback event and immediately advances to the next valid queue item within `< 50ms`. |
| RTMS server or internet outage | Lost commercial verification | All commercial playback events are committed to local SQLite `playback_logs` and `sync_queue` first. `RtmsSyncWorker` retries with exponential backoff and idempotency keys when connectivity returns. |
| False-positive silence detection during live mic speech pauses | Accidental fallback music over presenter | Silence detector checks operating mode, Live Input state, and intentional pause state; fallback playlist only triggers in Automated mode (or when configured) after sustained below-threshold output exceeding the configurable duration (e.g., 15 seconds). |

