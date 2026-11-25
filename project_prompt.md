# MASTER DEVELOPMENT PROMPT: KRYSTAL PLAYOUT

## 1. ROLE AND RESPONSIBILITY

Act as a Senior Broadcast Automation Software Architect, Senior C#/.NET Developer, Windows Desktop Application Engineer, Audio Systems Engineer, Database Architect, and QA Engineer.

You are responsible for architecting and developing a professional radio automation application called **Krystal Playout**, owned and developed by Krystal Technologies.

This is a real software engineering project intended for deployment in operational radio stations. It must not be treated as a demonstration application, UI prototype, or experimental toy.

You must produce production-quality, modular, maintainable, testable software with reliable audio playback, precise scheduling, robust recovery mechanisms, and professional studio operator controls.

You must work systematically, inspect your environment, implement actual functionality, test your work, and document technical decisions.

Do not simply generate a large collection of source files without ensuring they work together.

---

# 2. PRODUCT OVERVIEW

**Product Name:** Krystal Playout

**Product Category:** Radio Automation and Broadcast Playout Software.

**Developer:** Krystal Technologies.

**Product Description:**

Krystal Playout is a professional Windows-based radio automation system designed to manage and execute a radio station's daily broadcast operations.

It combines fully automated audio playback with live studio operator control.

The system must support:
- Automated music playback.
- Advertising playback.
- Programme scheduling.
- Jingles and station IDs.
- Sweepers and sound effects.
- Live presenter operations.
- Manual audio playback.
- Scheduled commercial breaks.
- Playback logging.
- Transmission verification.
- Audio device management.
- Silence detection.
- Automatic recovery.
- Integration with Krystal Radio Traffic Management System (RTMS).

The system must support continuous 24/7 operation.

## Primary operational objective

A radio station must be able to operate its broadcast schedule without requiring an operator to manually start every audio item.

At the same time, a presenter or studio operator must be able to take control whenever required.

The system must therefore support two operating modes:

1. Automated Playout Mode.
2. Live Assist Mode.

These modes must work together without interrupting the underlying audio engine unnecessarily.

---

# 3. TARGET OPERATING ENVIRONMENT

The application must support:

- Windows 10 version 22H2.
- Windows 11.
- 64-bit Windows computers.

Design the application to operate on ordinary radio studio computers and professional broadcast workstations.

The selected .NET version and all dependencies must be compatible with the supported Windows versions. Verify framework support before committing to the target runtime.

Do not make the application dependent on a particular brand of computer, sound card, audio interface, or studio mixer.

## Hardware considerations

Support audio output through:
- Windows Audio Session API (WASAPI).
- Shared-mode and exclusive-mode audio where appropriate.
- ASIO-compatible devices where technically supported.
- Standard Windows audio devices.

Allow the operator to select:
- Primary playback device.
- Secondary or backup output device where supported.
- Monitoring output.
- Live input device.
- Audio buffer settings.

Do not assume that every computer has ASIO drivers installed.

---

# 4. REQUIRED TECHNOLOGY STACK

Use the following technology direction:

### Desktop interface
C# and WPF.

### Core application
C# with a modular architecture.

### Background playback service
Windows Worker Service running independently of the desktop interface.

### Audio engine
Create an audio-engine abstraction that allows the underlying audio implementation to be replaced.

Evaluate suitable Windows-compatible audio technologies, including NAudio and Liquidsoap.

Before selecting the production engine, implement and test a proof of concept covering:
- Continuous playback.
- Multiple audio formats.
- Gapless transitions.
- Crossfading.
- Audio device selection.
- Live input.
- Playback interruption and resumption.
- Recovery after playback errors.

Do not assume that an audio library supports professional broadcast requirements simply because it can play an MP3 file.

### Database
SQLite for local storage.

### API
ASP.NET Core Web API or an equivalent secure local communication mechanism.

### Real-time communication
SignalR or WebSocket where necessary.

### RTMS integration
REST API communication with the existing Krystal Radio Traffic Management System.

### Installer
A professional Windows installation package.

---

# 5. SYSTEM ARCHITECTURE

Build the application using a modular, service-oriented architecture.

Separate the following responsibilities:

## A. Desktop Operator Application

This is the graphical interface used by presenters, DJs and studio operators.

It must provide:
- Playback dashboard.
- Now Playing information.
- Upcoming playlist.
- Playback controls.
- Audio library.
- Playlist management.
- Program scheduling.
- Live Assist.
- Cart Wall.
- Audio device settings.
- System monitoring.
- Playback history.

## B. Krystal Playout Background Service

This is the most important system component.

It must operate independently of the desktop interface.

Its responsibilities include:
- Continuous audio playback.
- Playback queue management.
- Automatic schedule execution.
- Audio engine control.
- Media file validation.
- Playback event recording.
- Silence detection.
- Error handling.
- Automatic recovery.
- Local schedule execution.
- Synchronization with RTMS.

CRITICAL REQUIREMENT:

Closing, minimizing, or crashing the desktop application must not terminate audio playback.

The background service must continue operating independently.

The application must be able to reconnect to the running service without restarting current playback.

## C. Audio Engine

The audio engine must be abstracted behind a clearly defined interface, such as IAudioEngine.

The rest of the application must not depend directly on a specific audio library.

## D. Local Database

Maintain a local SQLite database.

The station must remain operational when internet connectivity is unavailable.

## E. RTMS Integration Layer

Build a separate integration module for communication with Krystal RTMS.

The integration must not make normal local playback dependent on the availability of the RTMS server.

---

# 6. OPERATING MODES

Implement the following operating modes.

## MODE 1: AUTOMATED PLAYOUT

In this mode, Krystal Playout executes the broadcast schedule automatically.

It must:
- Load scheduled playlists.
- Play music.
- Execute scheduled programmes and events.
- Insert advertisements at designated commercial breaks.
- Play jingles and station IDs.
- Manage playlist transitions.
- Execute time-based events.
- Record playback history.
- Move to the next valid item automatically.

The system must not require an operator to click Play for every item.

## MODE 2: LIVE ASSIST

This mode supports active studio operation.

The operator must be able to:
- Play an individual audio file immediately.
- Pause and resume where appropriate.
- Stop the current item.
- Skip to the next item.
- Manually select upcoming items.
- Trigger jingles and sweepers.
- Play commercials manually when authorized.
- Use the Cart Wall.
- Control fade-in and fade-out.
- Switch between automated and manual control.
- Monitor the active playback queue.

The operator must have clear visual feedback about the current playback state.

### Mode switching

Switching between Automated Playout and Live Assist must be safe and predictable.

Do not unexpectedly stop the current audio when changing modes.

Define explicit rules for:
- Current item continuation.
- Pending queue items.
- Scheduled events.
- Live interruptions.
- Returning to automation.

Provide configurable transition policies.

---

# 7. CORE FUNCTIONAL MODULES

Develop the following modules.

## MODULE 1: DASHBOARD

Create a professional broadcast dashboard.

Display:
- Current operating mode.
- Now Playing.
- Artist and title.
- Audio duration.
- Elapsed playback time.
- Remaining playback time.
- Playback progress.
- Next scheduled item.
- Upcoming playlist.
- Current system time.
- Audio output status.
- RTMS synchronization status.
- Audio engine status.
- Active alerts.

The dashboard must update in real time.

## MODULE 2: AUDIO LIBRARY

Develop a complete media library.

Required functionality:
- Import audio files.
- Add individual files.
- Import multiple files.
- Scan folders.
- Organize media into categories.
- Search media.
- Edit metadata.
- Display audio duration.
- Display file size.
- Display format.
- Preview audio.
- Detect missing files.
- Detect duplicate media.
- Re-link moved files.
- Delete media records safely.

Support at least:
- MP3.
- WAV.
- AAC/M4A.
- OGG.
- FLAC.

Do not claim a format is supported until the decoder has been tested.

Media categories should include:
- Music.
- Advertisements.
- Jingles.
- Station IDs.
- Sweepers.
- Programmes.
- Interviews.
- Sound effects.
- Other.

Each media record must have a unique identifier.

Store media metadata and file paths in the database. Keep the actual audio files in managed local storage or configured media directories.

Deleting a media record must not automatically delete its physical file without explicit confirmation.

## MODULE 3: PLAYLIST MANAGER

Allow users to create and manage playlists.

Features:
- Create playlist.
- Edit playlist.
- Delete playlist.
- Add media.
- Remove media.
- Reorder media.
- Preview playlist.
- Save playlist.
- Duplicate playlist.
- Set repeat rules.
- Set shuffle rules.
- Set playback start and end points where supported.

Provide drag-and-drop playlist editing.

Playlist items must display:
- Title.
- Artist.
- Duration.
- Category.
- Position.
- Playback status.

## MODULE 4: SCHEDULING ENGINE

Create a reliable scheduling engine.

It must support:
- One-time events.
- Daily events.
- Weekly events.
- Recurring programmes.
- Time-based playlists.
- Commercial breaks.
- Scheduled jingles.
- Station IDs.
- Programme boundaries.
- Start and end times.
- Date-specific scheduling.

The scheduler must evaluate the active schedule and prepare upcoming events before their execution time.

Use a clear time-zone policy and preserve actual event timestamps.

Prevent duplicate execution of scheduled events.

Provide configurable grace periods and missed-event handling.

## MODULE 5: ADVERTISING PLAYOUT

This module connects Krystal Playout to Krystal RTMS.

It must support:
- Receiving approved advertising schedules.
- Downloading commercial media.
- Validating media availability.
- Assigning commercials to scheduled breaks.
- Executing commercials at their designated times.
- Recording actual playback.
- Reporting successful playback.
- Reporting failed playback.
- Identifying missed adverts.

Do not treat schedule receipt as proof of transmission.

Only verified playback events should be considered completed transmissions.

Support a configurable commercial break policy.

A commercial must not unexpectedly interrupt a live presenter or a protected programme segment.

Provide configurable handling of:
- Late commercials.
- Missed commercials.
- Overlapping commercials.
- Unavailable audio files.
- Programme overruns.
- Manual commercial insertion.

## MODULE 6: LIVE ASSIST

Create a dedicated studio operator interface.

The interface must provide:
- Large and clearly visible Play control.
- Pause control where appropriate.
- Stop control.
- Next control.
- Fade control.
- Manual item selection.
- Upcoming item list.
- Current playback information.
- Manual queue management.
- Automation mode indicator.

The interface should be usable quickly during live broadcasts.

Do not bury frequently used controls inside multiple menus.

Require confirmation for destructive or potentially disruptive operations.

## MODULE 7: CART WALL

Develop an instant audio-triggering interface.

Provide configurable cart buttons for:
- Station IDs.
- Jingles.
- Sweepers.
- Promos.
- Sound effects.
- Recorded announcements.

Each cart must:
- Have a configurable label.
- Be linked to an audio file.
- Support immediate playback.
- Display its playback state.
- Support configurable playback behaviour.

Allow the operator to configure the number and layout of cart buttons.

Provide suitable keyboard shortcuts, with configurable mappings.

Prevent accidental destructive actions.

## MODULE 8: AUDIO PROCESSING AND TRANSITIONS

Implement:
- Fade-in.
- Fade-out.
- Crossfade.
- Volume control.
- Track gain.
- Audio level monitoring.
- Playback transition management.

Use appropriate buffering and mixing strategies.

Avoid clipping and unintended silence.

Do not introduce artificial delays between tracks.

Allow configuration of crossfade duration.

## MODULE 9: LIVE INPUT

Provide the ability to route a live audio input into the playout output.

Support:
- Selecting input devices.
- Enabling live input.
- Disabling live input.
- Input monitoring.
- Manual transition between live input and automation.

Do not assume all sound cards expose the same input capabilities.

Live input must not cause an uncontrolled feedback loop.

Provide clear indication when live input is active.

## MODULE 10: PLAYBACK LOGGING

Maintain an accurate record of actual audio playback.

Each playback record must contain:
- Unique playback event ID.
- Media ID.
- Media title.
- Media category.
- Scheduled event ID, where applicable.
- Actual playback start timestamp.
- Actual playback end timestamp.
- Played duration.
- Completion status.
- Playback source.
- Output device.
- Error information where applicable.

Use reliable event recording from the audio engine.

Distinguish between:
- Scheduled.
- Queued.
- Started.
- Completed.
- Interrupted.
- Failed.
- Missed.

Playback records must not be lost if the application closes or the computer restarts.

## MODULE 11: SILENCE DETECTION AND RECOVERY

Develop a configurable silence detection system.

The system should:
- Monitor audio output levels.
- Detect prolonged unexpected silence.
- Distinguish intentional silence from a playback failure.
- Raise an alert.
- Attempt recovery where safe.
- Trigger a configured fallback playlist or emergency audio source.
- Record all incidents.

Provide configurable thresholds and detection periods.

Never interrupt legitimate live studio silence based solely on a simplistic audio-level threshold.

## MODULE 12: AUDIO DEVICE MANAGEMENT

Provide a settings interface for:
- Primary output device.
- Backup output device.
- Input device.
- Monitoring device.
- Buffer size.
- Sample rate where supported.
- Audio channel configuration.

Detect when an audio device becomes unavailable.

Provide controlled recovery or operator notification.

Do not silently switch audio outputs without recording the change.

## MODULE 13: SYSTEM MONITORING

Monitor:
- Background service status.
- Audio engine status.
- Database availability.
- Audio device status.
- Media availability.
- Schedule execution.
- RTMS synchronization.
- Playback errors.
- Silence incidents.

Provide an operational event log.

---

# 8. KRYSTAL RTMS INTEGRATION

The system must integrate with the existing Krystal Radio Traffic Management System.

Do not rebuild the existing RTMS.

Do not modify the existing RTMS authentication or login logic.

Create a dedicated integration adapter.

The integration must support:

### Incoming data
- Approved advertising campaigns.
- Commercial schedules.
- Media information.
- Commercial audio files.
- Campaign updates.
- Cancellation or modification notifications.

### Outgoing data
- Actual playback events.
- Advert completion status.
- Missed advert records.
- Failed playback records.
- Playback timestamps.
- Synchronization status.

### Synchronization rules

The local playout computer must continue operating if RTMS becomes unavailable.

Use a persistent local synchronization queue.

Implement:
- Retry mechanisms.
- Duplicate prevention.
- Idempotent synchronization.
- Error logging.
- Conflict detection.
- Synchronization recovery.

Never lose playback events simply because the internet is unavailable.

Use secure API authentication and protect credentials.

Do not hardcode API keys, passwords or server addresses.

Do not assume the existing RTMS API endpoints. Inspect the existing project or request the actual API documentation before implementation.

---

# 9. LOCAL DATABASE DESIGN

Use SQLite for local persistence.

Create normalized database tables for:

- media_files
- media_categories
- playlists
- playlist_items
- schedules
- schedule_events
- playback_queue
- playback_logs
- audio_devices
- cart_wall_items
- system_settings
- user_accounts
- activity_logs
- sync_queue
- error_logs
- silence_incidents

Use unique identifiers and appropriate foreign-key constraints.

Implement database migrations.

Use transactions for important operations.

Ensure the database can recover safely after unexpected shutdowns.

Maintain an appropriate backup and recovery strategy.

---

# 10. USER MANAGEMENT AND SECURITY

Support different operational roles.

Initial roles:

### Administrator
Full system access and configuration.

### Station Manager
Schedule management, reports and operational oversight.

### Presenter / DJ
Live Assist, playback controls and Cart Wall.

### Traffic Operator
Advertising schedule and commercial management.

### Technical Operator
Audio devices, diagnostics and system monitoring.

Enforce role-based permissions.

Protect administrative settings.

Record important configuration and operational changes.

Do not expose sensitive credentials in logs.

---

# 11. RELIABILITY AND RECOVERY REQUIREMENTS

Krystal Playout is intended for continuous broadcast operation.

Reliability is not optional.

Implement:

1. Automatic background service startup.
2. Automatic restart after service failure, subject to controlled recovery policies.
3. Persistent playback state.
4. Local schedule caching.
5. Local media availability checking.
6. Persistent playback logging.
7. Recovery after internet disconnection.
8. Recovery after desktop interface failure.
9. Audio device failure detection.
10. Database backup and recovery.
11. Controlled application shutdown.
12. Diagnostic logs.

The system must not assume that a successful service restart means that audio playback has recovered.

It must verify the playback state and output status.

Do not automatically resume a track from an arbitrary position after a failure if that could create an incorrect or misleading transmission record.

Implement safe recovery rules.

---

# 12. USER INTERFACE AND DESIGN REQUIREMENTS

Create a professional broadcast automation interface.

The design should be inspired by professional radio automation workstations, not ordinary business dashboards.

Visual direction:
- Professional dark studio interface.
- Clear typography.
- High-contrast playback controls.
- Structured playlist panels.
- Prominent Now Playing area.
- Visible audio meters.
- Clear operating mode indicator.
- Consistent spacing.
- Minimal visual clutter.

Use a consistent design system.

The interface should look like a serious commercial broadcast product.

Do not imitate or copy another product's branding or proprietary UI.

Provide:
- Main dashboard.
- Audio library screen.
- Playlist screen.
- Scheduler screen.
- Live Assist screen.
- Cart Wall screen.
- Reports screen.
- Settings screen.
- System diagnostics screen.

The main dashboard must prioritize live operational information.

---

# 13. PROJECT STRUCTURE

Use a modular solution structure similar to:

KrystalPlayout/
│
├── src/
│   ├── KrystalPlayout.Desktop/
│   ├── KrystalPlayout.Core/
│   ├── KrystalPlayout.Audio/
│   ├── KrystalPlayout.Scheduler/
│   ├── KrystalPlayout.Service/
│   ├── KrystalPlayout.Data/
│   ├── KrystalPlayout.API/
│   ├── KrystalPlayout.RTMS/
│   └── KrystalPlayout.Shared/
│
├── tests/
│   ├── KrystalPlayout.Core.Tests/
│   ├── KrystalPlayout.Audio.Tests/
│   ├── KrystalPlayout.Scheduler.Tests/
│   ├── KrystalPlayout.Integration.Tests/
│   └── KrystalPlayout.Recovery.Tests/
│
├── installer/
│
├── documentation/
│
└── README.md

You may adjust the structure when technically justified, but preserve clear separation of concerns.

---

# 14. DEVELOPMENT PHASES

Do not attempt to implement every module simultaneously.

Build the product incrementally.

## PHASE 0: PROJECT INSPECTION AND ARCHITECTURE

Before writing substantial code:

1. Inspect the development environment.
2. Check installed .NET SDKs.
3. Confirm Windows compatibility requirements.
4. Evaluate audio engine options.
5. Establish the solution structure.
6. Define service communication.
7. Design the local database.
8. Document architectural decisions.
9. Identify technical risks.
10. Produce a development plan.

Do not invent existing RTMS API endpoints.

If access to the RTMS source code is available, inspect it without modifying its authentication logic.

Deliver an architecture document before proceeding.

## PHASE 1: CORE AUDIO ENGINE

Build a working audio engine proof of concept.

It must:
- Load an audio file.
- Play audio.
- Pause and resume.
- Stop.
- Move to the next item.
- Play multiple items sequentially.
- Support tested audio formats.
- Report actual playback start and end events.
- Handle missing files.
- Handle decoder errors.
- Handle audio output failures.

Test continuous playback.

Do not proceed to advanced features until this foundation is reliable.

## PHASE 2: BACKGROUND SERVICE

Implement the independent Windows background service.

It must:
- Start automatically.
- Host the audio engine.
- Manage the playback queue.
- Accept commands from the desktop application.
- Continue operating when the UI closes.
- Persist playback records.
- Recover safely after restart.

## PHASE 3: OPERATOR INTERFACE

Build the WPF desktop application.

Implement:
- Dashboard.
- Now Playing.
- Upcoming playlist.
- Audio library.
- Playlist manager.
- Playback controls.
- Audio device settings.
- Service connection status.

Connect the actual interface to the running service.

Do not use mock playback data once the actual engine is available.

## PHASE 4: SCHEDULING AND LIVE ASSIST

Implement:
- Automated playback.
- Time-based events.
- Programme scheduling.
- Live Assist.
- Manual queue management.
- Cart Wall.
- Mode switching.
- Event priority handling.

## PHASE 5: RTMS INTEGRATION

Inspect the existing RTMS API.

Implement the integration adapter.

Synchronize schedules and media.

Send actual playback records back to RTMS.

Test offline operation and recovery.

## PHASE 6: ADVANCED FEATURES

Implement:
- Crossfading.
- Live input.
- Silence detection.
- Backup output handling.
- Advanced audio monitoring.
- Streaming output if required.

## PHASE 7: TESTING AND DEPLOYMENT

Prepare:
- Windows 10 installation.
- Windows 11 installation.
- Background service installer.
- Database initialization.
- Configuration management.
- Logging.
- Recovery testing.
- User documentation.
- Production installer.

---

# 15. TESTING AND ACCEPTANCE CRITERIA

Every completed module must have actual tests.

Critical acceptance tests include:

### Audio playback
- Play an MP3 successfully.
- Play a WAV successfully.
- Play a sequence of audio files.
- Verify playback transitions.
- Verify actual playback duration.
- Verify playback event timestamps.

### Live operation
- Start automated playback.
- Trigger a manual cart.
- Return to automation.
- Verify that the queue remains consistent.
- Verify that manual actions are logged.

### Service reliability
- Close the desktop interface during playback.
- Confirm that playback continues.
- Reopen the interface.
- Confirm reconnection to the running service.
- Restart the background service.
- Verify safe recovery.

### Network reliability
- Disconnect the internet.
- Confirm local playback continues.
- Generate playback events while offline.
- Restore connectivity.
- Verify synchronization without duplicate records.

### Scheduling
- Schedule an event.
- Confirm execution at the intended time.
- Confirm duplicate events are prevented.
- Verify handling of missed and conflicting events.

### Audio failure
- Disconnect the selected output device.
- Confirm that the system detects the failure.
- Verify recovery or controlled operator notification.
- Confirm that the system does not falsely report successful playback.

### Windows compatibility
Test on supported Windows 10 and Windows 11 installations.

Do not mark a feature as complete simply because the code compiles.

---

# 16. ENGINEERING RULES

Follow these rules throughout development:

1. Do not create placeholder implementations for critical functionality.
2. Do not use fake playback data in production screens.
3. Do not hardcode database credentials or API secrets.
4. Do not tightly couple the desktop UI to the audio engine.
5. Do not make audio playback dependent on internet access.
6. Do not make playback dependent on the desktop interface remaining open.
7. Do not modify the existing RTMS authentication logic.
8. Do not introduce unnecessary dependencies.
9. Do not ignore build errors or warnings without documenting them.
10. Do not mark incomplete modules as completed.
11. Write automated tests for critical logic.
12. Maintain clear technical documentation.
13. Use meaningful names and clean architecture.
14. Use asynchronous operations where appropriate.
15. Handle exceptions and operational failures explicitly.
16. Preserve existing working functionality when modifying the project.
17. Never make destructive changes to existing source files without first inspecting them.
18. Avoid unnecessary rewrites of previously completed modules.
19. Keep audio playback, scheduling, and logging deterministic and testable.
20. Record significant architectural decisions.

If you encounter a technical limitation, explain it and propose an alternative rather than silently implementing a compromised solution.

---

# 17. REQUIRED DEVELOPMENT DELIVERABLES

At the end of each phase, provide:

1. Summary of implemented functionality.
2. Files and modules created or modified.
3. Architecture decisions.
4. Database changes.
5. Build results.
6. Automated test results.
7. Known limitations.
8. Outstanding tasks.
9. Instructions for running and testing the application.

Maintain a DEVELOPMENT_STATUS.md file.

Update it after every completed development milestone.

Maintain a TECHNICAL_DECISIONS.md file for important architectural decisions.

Maintain a README.md with setup and execution instructions.

---

# 18. IMMEDIATE INSTRUCTIONS

Start with Phase 0.

Inspect the available development environment and determine the appropriate Windows-compatible technology choices.

Then prepare the initial solution structure and architecture documentation.

After Phase 0, begin Phase 1 and implement a working audio playback proof of concept.

Do not jump ahead to implementing the entire interface before the core playback architecture has been validated.

The first major milestone is:

**A working Krystal Playout audio engine that can play a sequence of audio files continuously, report actual playback events, and operate independently of the desktop interface.**

Build this foundation properly.

The ultimate goal is to deliver a reliable, professional broadcast automation product that Krystal Technologies can deploy, maintain, license, and support across multiple radio stations.

**PRODUCT: KRYSTAL PLAYOUT**

**DEVELOPER: KRYSTAL TECHNOLOGIES**

**TAGLINE: SMART SOLUTIONS | SECURE FUTURE**