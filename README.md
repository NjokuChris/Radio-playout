# KRYSTAL PLAYOUT

**Professional Radio Automation & 24/7 Broadcast Playout System**  
**Developer:** Krystal Technologies  
**Tagline:** *SMART SOLUTIONS | SECURE FUTURE*

---

## 1. Product Overview

**Krystal Playout** is a production-grade Windows broadcast automation and studio playout system built on **.NET 8.0 LTS** (`C#`, `WPF`, `ASP.NET Core Web API`, `SignalR`, `NAudio`, and `SQLite WAL`).

Key architectural guarantees:
- **Independent 24/7 Background Service (`KrystalPlayout.Service`)**: Audio playback, scheduling, silence recovery, and RTMS synchronization run independently of the desktop GUI. Closing, minimizing, or restarting the desktop interface never interrupts on-air audio.
- **Multi-Deck 32-Bit Float Broadcast Audio Engine (`KrystalPlayout.Audio`)**: Supports gapless transitions, overlapping crossfades, polyphonic Cart Wall instant triggers (`F1`–`F8`), **Broadcast Time Announcer** (`F9` or automatic `:00` / `:15` / `:30` / `:45` voice-over with Top-of-Hour Greenwich Time Signal pips and automatic main-deck ducking), **Dedicated Studio Prelisten / PFL (Pre-Fade Listen & Cue Editor) Bus** for off-air headphone auditioning and Cue In/Cue Out trimming, Live Input routing, stereo Peak/RMS dBFS metering, silence detection, and automatic failover to backup audio output.
- **Deterministic Broadcast Scheduler (`KrystalPlayout.Scheduler`)**: Evaluates recurring campaigns, commercial breaks, programmes, and jingles with priority resolution, duplicate prevention, and grace-period/missed-spot verification.
- **Non-Invasive Krystal RTMS Integration (`KrystalPlayout.RTMS`)**: Connects to the existing Krystal Radio Traffic Management System (`C:\projects\radio_mgt`) via Laravel Sanctum authentication, downloads approved commercial schedules and audio files, and reports verified transmissions via a persistent offline-capable SQLite outbox queue (`sync_queue`).

---

## 2. Solution Structure

```
KrystalPlayout.sln
├── src/
│   ├── KrystalPlayout.Shared/       # DTOs, Enums, Contracts
│   ├── KrystalPlayout.Core/         # IAudioEngine & Domain Contracts
│   ├── KrystalPlayout.Data/         # 16-Table SQLite WAL Repository & Online Backup
│   ├── KrystalPlayout.Audio/        # NaudioBroadcastEngine, Multi-Format Decoder, Cart & Mixer Bus
│   ├── KrystalPlayout.Scheduler/    # BroadcastScheduleEvaluator & PlayoutOrchestrator
│   ├── KrystalPlayout.RTMS/         # RtmsIntegrationAdapter (Sanctum Auth & Persistent Outbox Sync)
│   ├── KrystalPlayout.API/          # REST API Endpoints & SignalR PlayoutHub (/hubs/playout)
│   ├── KrystalPlayout.Service/      # Independent Windows Worker Service Host (http://127.0.0.1:5188)
│   └── KrystalPlayout.Desktop/      # Dark Broadcast Studio WPF Operator Workstation
├── tests/
│   ├── KrystalPlayout.Core.Tests/
│   ├── KrystalPlayout.Audio.Tests/
│   ├── KrystalPlayout.Scheduler.Tests/
│   ├── KrystalPlayout.Integration.Tests/
│   └── KrystalPlayout.Recovery.Tests/
├── installer/
│   └── install_krystal_playout.ps1  # Production Publisher & Windows Service Installer
├── documentation/
│   └── ARCHITECTURE.md
├── TECHNICAL_DECISIONS.md
└── DEVELOPMENT_STATUS.md
```

---

## 3. Building & Running Automated Tests

Using the installed .NET 8.0 SDK:

```powershell
# Build the entire solution
C:\Users\CHRIS\.dotnet\dotnet.exe build KrystalPlayout.sln

# Run all 5 automated test suites (Audio, Core/DB, Scheduler, Integration/RTMS, Recovery)
C:\Users\CHRIS\.dotnet\dotnet.exe test KrystalPlayout.sln
```

---

## 4. Running Krystal Playout

### Step 1: Start the Independent Background Playout Service
```powershell
C:\Users\CHRIS\.dotnet\dotnet.exe run --project src\KrystalPlayout.Service\KrystalPlayout.Service.csproj
```
- Listens on `http://127.0.0.1:5188` (REST API `/api/v1/*` and SignalR Hub `/hubs/playout`).
- Automatically initializes the 16-table SQLite WAL database (`C:\ProgramData\KrystalTechnologies\KrystalPlayout\krystal_playout.db`), seeds initial station audio tracks, Cart Wall slots (`F1`–`F8`), and 24/7 rotation playlist, and starts automated playout.

### Step 2: Launch the Studio Operator Desktop Application
```powershell
C:\Users\CHRIS\.dotnet\dotnet.exe run --project src\KrystalPlayout.Desktop\KrystalPlayout.Desktop.csproj
```
*(Note: If the background service is not yet running when `KrystalPlayout.Desktop` starts, the desktop app automatically launches `KrystalPlayout.Service.exe` in the background and connects to it.)*

### Default Role-Based Accounts
| Username | Password | Role |
| :--- | :--- | :--- |
| `admin` | `KrystalAdmin!2026` | Administrator |
| `manager` | `KrystalMgr!2026` | Station Manager |
| `presenter` | `KrystalLive!2026` | Presenter / DJ |
| `traffic` | `KrystalTraffic!2026` | Traffic Operator |
| `tech` | `KrystalTech!2026` | Technical Operator |

---

## 5. Core Broadcast Studio Widgets

- **Broadcast Playlist Widget:** 8-column virtualized broadcast log (`TIME`, `PLACE`, `STATUS`, `TITLE`, `ARTIST`, `LENGTH`, `MEDIA ASSET ID`, `VT / EDIT`) with `NOW`, `JUMP`, `MOVE`, `COPY`, `CLEAR`, `INSERT`, `INSERT VT`, `MORE`, Undelete recovery, Hour Navigation (`00:00–23:00`), live Hour Counter, and contextual Segue/Media Editors.
- **Broadcast Library Widget:** Database-backed virtualized media tile browser with literal and advanced search (`CATEGORY/`, `CATEGORY/1234`, `CATEGORY/ text`, `MUS/3:00-3:30`, natural duration expressions), 8-field sorting, pagination, slide-up Asset Information panel, Audio Editor (`NEW` / `FULL EDIT`), non-destructive Waveform Editor (`QUICK EDIT`), dependency-protected `DELETE`, and cross-widget insertion.
- **Cartwall Widget (Instant Playback Hotkeys):** Multi-page configurable instant-play soundboard with Page Index (Create/Rename/Delete), Previous/Next navigation, 3 operating modes (`Normal`, `Edit Mode`, `Insert Mode`), 3-tab Button Configuration (`Labels` with 4 fields, `Action` for Play Media / Jump Page / Studio Workflow, `Style` with font size & colour pickers), click-to-swap rearrangement, real-time audio-service countdown & fade-out telemetry, and Insert Mode preserving original Media Library metadata.
- **Broadcast Stack / On-Air Console:** Continuous ordered playout stack topped by a gunmetal metallic console header (Station Identity, Date/Day, real-time Countdown with light-blue PAUSED state & Intro Countdown, `AUTOMATIC`/`MANUAL` mode toggle with final-10s red EOM alert, 12h/24h Station Clock, real Back Timer, Output Indicator, Pause, Reload, and persistent Stack Configuration), Click-to-Move queue ordering, and global `Preview` (with PFL `Last 10s` & `Lock`) and `Delete` modes in the glossy bounce-animated bottom dock.
- **Audio Editor Widget:** Broadcast audio production workstation supporting `Audio`, `Multi-Station Media Asset`, and `Rotator` creation, real Windows audio recording (`Record Now`, threshold-triggered `Armed Record`, `Chase On/Off`, live L/R dBFS meters & clipping indicator), visual cue timeline (Intro Blue, EOM White, Cue In Green, Red Cursor), 0.01s precision Timers (`Jump to EOM - 5s`, `Set Cue In and EOM Automatically`), Properties, Restrictions & Hourly Dayparts, Distribution, Waveform Editor link, local/network Import Audio, two-pass peak Normalize Audio, and Save/Revert.
- **Voice Tracker Widget:** Dedicated presenter voice-tracking workstation accessible from the green white-microphone **`VOICE TRACKER`** bottom dock tile and Playlist **`Edit VT`**, featuring a 3-card Pre-Cut / Voice Track / Post-Cut layout, 4-stage Green Microphone recording workflow with automatic EOM recording trigger, `PLAY PRE-CUT COMPLETELY` music-bed mode, isolated PFL Blue Preview, non-destructive slide-up `Cartwall`, `Playlist`, **Visual 3-Track Segue Waveform Editor (`SEG`)**, and audited `Distribution` panels, versioned SQLite persistence, white saved-state Playlist row updates, and `Previous` / `Next` / `SAVE VT` workflow.
- **Format Clocks, Music Scheduler & Now-Playing Export:** Reusable hour Format Clocks enforcing Artist/Title separation and fair rotation (`⚡ GENERATE & APPEND HOUR` / `↻ REPLACE QUEUE WITH HOUR`), plus automatic atomic UTF-8 **Now-Playing RDS/OBS Text, JSON & HTTP Webhook** export with commercial-spot masking.
- **Enterprise Maintenance, Security & GPIO Hardware Bridge:** Automated daily SQLite WAL online backups (14 rolling snapshots), 15-minute background Media Integrity Scanner (detecting missing & recovered audio files), `X-Krystal-Api-Key` remote API security middleware, and `POST /api/v1/gpio/trigger` hardware console / StreamDeck fader-start bridge (`FADER_START`, `FADER_STOP`, `MIC_ON`, `MIC_OFF`, `CART_FIRE`, `TIME_CHECK`).

