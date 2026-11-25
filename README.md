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

