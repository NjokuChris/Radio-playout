using System.Collections.Concurrent;
using KrystalPlayout.Core;
using KrystalPlayout.Data;
using KrystalPlayout.Shared;

namespace KrystalPlayout.Scheduler;

/// <summary>
/// Central Broadcast Playout Orchestrator running inside the independent Windows Background Service.
/// Coordinates Automated Playout Mode, Live Assist Mode, Queue transitions, Scheduled Events,
/// Commercial Break insertion, Silence Detection fallback recovery, and persistent Playback Logging.
/// </summary>
public sealed class PlayoutOrchestrator : IDisposable
{
    private readonly IAudioEngine _audioEngine;
    private readonly PlayoutRepository _repository;
    private readonly BroadcastScheduleEvaluator _scheduler;
    private readonly NowPlayingExporter _nowPlayingExporter;
    private readonly StationClock _stationClock;
    private readonly SemaphoreSlim _queueLock = new(1, 1);

    public StationClock StationClock => _stationClock;
    private readonly ConcurrentDictionary<string, string> _activeAlerts = new();

    private List<QueueItemDto> _queue = new();
    private SilenceIncidentDto? _activeSilenceIncident;
    private bool _hasOperatorStartedAutomation;
    private string _lastAnnouncedMinuteKey = string.Empty;
    private long _rundownVersion = 1;
    private QueueItemDto? _lastStoppedItem;
    private VoiceTrackTransitionDto? _activeVtPostTransition;

    public OperatingMode OperatingMode { get; private set; } = OperatingMode.Automated;
    public ModeTransitionPolicy TransitionPolicy { get; set; } = ModeTransitionPolicy.FinishCurrentTrackThenApply;
    public bool AutoFallbackOnSilence { get; set; } = true;
    public bool RepeatTrackEnabled { get; set; }
    public bool RepeatPlaylistEnabled { get; set; } = true;
    public TimeAnnouncerConfigDto TimeAnnouncerConfig { get; private set; } = new();
    public string RtmsSyncStatus { get; set; } = "Ready";
    public int PendingRtmsSyncCount { get; set; }

    public event EventHandler<PlaybackTelemetryDto>? TelemetryUpdated;
    public event EventHandler<IReadOnlyList<QueueItemDto>>? QueueUpdated;
    public event EventHandler<RundownSnapshotDto>? RundownUpdated;
    public event EventHandler<PlaybackLogDto>? PlaybackLogged;
    public event EventHandler<DomainStateChangedDto>? DomainStateChanged;

    public void NotifyDomainChanged(string domain, string? entityId = null, string summary = "")
    {
        DomainStateChanged?.Invoke(this, new DomainStateChangedDto(domain, entityId, summary, DateTime.UtcNow));
    }

    public PlayoutOrchestrator(
        IAudioEngine audioEngine,
        PlayoutRepository repository,
        BroadcastScheduleEvaluator scheduler,
        NowPlayingExporter? nowPlayingExporter = null,
        StationClock? stationClock = null)
    {
        _audioEngine = audioEngine;
        _repository = repository;
        _scheduler = scheduler;
        _nowPlayingExporter = nowPlayingExporter ?? new NowPlayingExporter(repository);
        _stationClock = stationClock ?? scheduler.Clock;

        _audioEngine.PlaybackStarted += OnEnginePlaybackStarted;
        _audioEngine.PlaybackCompleted += OnEnginePlaybackCompleted;
        _audioEngine.PositionChanged += OnEnginePositionChanged;
        _audioEngine.CrossfadePointReached += OnEngineCrossfadePointReached;
        _audioEngine.OutputDeviceStateChanged += OnEngineOutputDeviceStateChanged;
        _audioEngine.SilenceDetected += OnEngineSilenceDetected;
        _audioEngine.SilenceResolved += OnEngineSilenceResolved;
    }

    public async Task InitializeAsync(CancellationToken ct = default)
    {
        await _repository.InitializeDatabaseAsync(ct);
        await _repository.RecordActivityLogAsync("SYSTEM", "Service", "SERVICE_START", "Started", "Service", "", ct);

        string? savedMode = await _repository.GetSettingAsync("OperatingMode", ct);
        if (Enum.TryParse<OperatingMode>(savedMode, ignoreCase: true, out var mode))
        {
            OperatingMode = mode;
        }

        string? savedTz = await _repository.GetSettingAsync("TimeZoneId", ct);
        _stationClock.TrySetTimeZone(savedTz);

        string? repTrack = await _repository.GetSettingAsync("RepeatTrackEnabled", ct);
        if (bool.TryParse(repTrack, out bool rt)) RepeatTrackEnabled = rt;

        string? repPl = await _repository.GetSettingAsync("RepeatPlaylistEnabled", ct);
        if (bool.TryParse(repPl, out bool rp)) RepeatPlaylistEnabled = rp;

        await _nowPlayingExporter.LoadConfigAsync(ct);

        string? savedTimeConfigJson = await _repository.GetSettingAsync("TimeAnnouncerConfigJson", ct);
        if (!string.IsNullOrWhiteSpace(savedTimeConfigJson))
        {
            try
            {
                var loadedCfg = System.Text.Json.JsonSerializer.Deserialize<TimeAnnouncerConfigDto>(savedTimeConfigJson);
                if (loadedCfg != null) TimeAnnouncerConfig = loadedCfg;
            }
            catch { }
        }
        else
        {
            string? stationName = await _repository.GetSettingAsync("StationName", ct);
            if (!string.IsNullOrWhiteSpace(stationName))
            {
                TimeAnnouncerConfig = TimeAnnouncerConfig with { StationName = stationName };
            }
        }

        _rundownVersion = await _repository.GetRundownVersionAsync(ct);
        _lastStoppedItem = await _repository.GetLastStoppedNowPlayingAsync(ct);

        // Recover persistent queue from SQLite and remove any legacy duplicate tracks
        var recoveredQueue = await _repository.GetQueueAsync(ct);
        var seenQueuePaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        _queue = new List<QueueItemDto>();
        foreach (var q in recoveredQueue)
        {
            if (q.IsVoiceTrack || q.Source == PlaybackSourceType.CommercialBreak || q.IsCopy)
            {
                _queue.Add(q);
                continue;
            }
            string key = !string.IsNullOrWhiteSpace(q.FilePath) ? q.FilePath.Trim() : q.MediaId;
            if (seenQueuePaths.Add(key))
                _queue.Add(q);
        }
        if (_queue.Count != recoveredQueue.Count)
        {
            ReindexQueuePositions();
            _rundownVersion = await _repository.SaveQueueWithVersionAsync(_queue, updatedBy: "SYSTEM", ct: ct);
        }

        // Safe recovery rule: any track that was left in 'Started' state from an unexpected crash or power outage
        // is marked as 'Interrupted' rather than falsely claiming 'Completed' or resuming mid-advertisement.
        var recentLogs = await _repository.GetPlaybackLogsAsync(50, ct);
        foreach (var log in recentLogs.Where(l => l.CompletionStatus == PlaybackRecordStatus.Started))
        {
            var recoveredLog = log with
            {
                EndedAtUtc = DateTime.UtcNow,
                CompletionStatus = PlaybackRecordStatus.Interrupted,
                ErrorMessage = "Interrupted by service shutdown or power recovery; safe recovery policy applied."
            };
            await _repository.RecordPlaybackLogAsync(recoveredLog, enqueueRtmsSyncIfCommercial: false, ct);
        }
    }

    /// <summary>
    /// Safely switches between Automated Playout and Live Assist without stopping active on-air audio.
    /// </summary>
    public async Task SetOperatingModeAsync(OperatingMode targetMode, string changedBy = "OPERATOR", CancellationToken ct = default)
    {
        OperatingMode previous = OperatingMode;
        OperatingMode = targetMode;

        await _repository.SetSettingAsync("OperatingMode", targetMode.ToString(), changedBy, ct);
        await _repository.RecordActivityLogAsync(changedBy, "Operator", "SWITCH_OPERATING_MODE",
            $"Switched operating mode from {previous} to {targetMode} (Active audio preserved: {_audioEngine.Status}).",
            "PlayoutOrchestrator", targetMode.ToString(), ct);

        // If switching into Automated mode while the engine is idle, automatically start the queue or fallback playlist
        if (targetMode == OperatingMode.Automated && _audioEngine.Status == PlaybackStatus.Stopped)
        {
            await EnsureAutomatedPlaybackRunningAsync(ct);
        }

        BroadcastTelemetry();
        await PublishRundownSnapshotAsync(ct);
    }

    public async Task<RundownSnapshotDto> GetRundownSnapshotAsync(CancellationToken ct = default)
    {
        List<QueueItemDto> queueCopy;
        long version;
        QueueItemDto? lastStopped;

        await _queueLock.WaitAsync(ct);
        try
        {
            ReindexQueuePositions();
            queueCopy = _queue.ToList();
            long repoVer = await _repository.GetRundownVersionAsync(ct);
            _rundownVersion = Math.Max(_rundownVersion, repoVer);
            version = _rundownVersion;
            lastStopped = _lastStoppedItem;
        }
        finally
        {
            _queueLock.Release();
        }

        lastStopped ??= await _repository.GetLastStoppedNowPlayingAsync(ct);
        return await BuildRundownSnapshotFromQueueAsync(queueCopy, version, lastStopped, ct);
    }

    public async Task PublishRundownSnapshotAsync(CancellationToken ct = default)
    {
        var snapshot = await GetRundownSnapshotAsync(ct);
        RundownUpdated?.Invoke(this, snapshot);
    }

    private async Task<RundownSnapshotDto> BuildRundownSnapshotFromQueueAsync(
        IReadOnlyList<QueueItemDto> queueCopy,
        long version,
        QueueItemDto? lastStopped,
        CancellationToken ct)
    {
        var clockSnap = _stationClock.CaptureSnapshot();
        var stationZone = clockSnap.Zone;
        DateTime localNow = StationClock.ToStationLocal(clockSnap.UtcNow, stationZone);
        string stationDate = localNow.ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture);

        var engineStatus = _audioEngine.Status;
        var currentEngineItem = engineStatus != PlaybackStatus.Stopped ? _audioEngine.CurrentItem : null;
        string? activePlaybackEventId = engineStatus != PlaybackStatus.Stopped ? _audioEngine.ActivePlaybackEventId : null;

        var logs = await _repository.GetPlaybackLogsByStationDateAsync(stationDate, _stationClock, 500, ct);
        var events = await _repository.GetScheduleEventsForDateAsync(stationDate, ct);
        var schedules = (await _repository.GetSchedulesAsync(ct))
            .ToDictionary(s => s.Id, StringComparer.OrdinalIgnoreCase);
        var mediaMap = (await _repository.GetMediaLibraryAsync(ct: ct))
            .ToDictionary(m => m.Id, StringComparer.OrdinalIgnoreCase);

        var promotedOrActiveEventIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        RundownEntryDto? nowPlaying = null;
        if (currentEngineItem != null)
        {
            var startedLog = !string.IsNullOrWhiteSpace(activePlaybackEventId)
                ? logs.FirstOrDefault(l => string.Equals(l.Id, activePlaybackEventId, StringComparison.Ordinal))
                : null;
            DateTime startedAtUtc = startedLog?.StartedAtUtc ?? DateTime.UtcNow;

            if (!string.IsNullOrWhiteSpace(currentEngineItem.ScheduleEventId))
                promotedOrActiveEventIds.Add(currentEngineItem.ScheduleEventId);

            nowPlaying = new RundownEntryDto
            {
                EntryId = currentEngineItem.Id,
                Kind = RundownEntryKind.OnAir,
                MediaId = currentEngineItem.MediaId,
                MediaNumber = currentEngineItem.MediaNumber,
                Title = currentEngineItem.Title,
                Artist = currentEngineItem.Artist,
                CategoryName = currentEngineItem.CategoryName,
                FilePath = currentEngineItem.FilePath,
                DurationMs = currentEngineItem.DurationMs,
                ExpectedDurationMs = currentEngineItem.DurationMs,
                PlayedDurationMs = Math.Max(0, _audioEngine.ElapsedMs),
                StationDate = stationDate,
                ScheduledTime = currentEngineItem.ScheduledTime,
                EstimatedAirTime = StationClock.ToStationLocal(startedAtUtc, stationZone).ToString("HH:mm:ss"),
                ActualStartedAtUtc = startedAtUtc,
                ActualStartedStationTime = StationClock.ToStationLocal(startedAtUtc, stationZone).ToString("HH:mm:ss"),
                ItemOrigin = currentEngineItem.EffectiveOrigin,
                QueuePosition = 0,
                IsCurrentPlaying = true,
                IsNext = false,
                PlaybackState = PlaybackRecordStatus.Started,
                PlaybackSource = currentEngineItem.Source,
                LockKind = currentEngineItem.EffectiveLockKind,
                ScheduleId = currentEngineItem.ScheduleId,
                ScheduleEventId = currentEngineItem.ScheduleEventId,
                RtmsScheduleId = currentEngineItem.RtmsScheduleId,
                ClientName = currentEngineItem.ClientName,
                ContractNumber = currentEngineItem.ContractNumber,
                IsVoiceTrack = currentEngineItem.IsVoiceTrack,
                HasSavedVoiceTrack = currentEngineItem.HasSavedVoiceTrack,
                VoiceTrackSessionId = currentEngineItem.VoiceTrackSessionId,
                VoiceTrackDistributionStatus = currentEngineItem.VoiceTrackDistributionStatus,
                LinkedPrevMediaId = currentEngineItem.LinkedPrevMediaId,
                LinkedNextMediaId = currentEngineItem.LinkedNextMediaId,
                IsCopy = currentEngineItem.IsCopy,
                IsMissing = currentEngineItem.IsMissing,
                UnplayableReason = currentEngineItem.UnplayableReason,
                AddedBy = currentEngineItem.AddedBy
            };
        }

        var historicalEntries = new List<RundownEntryDto>();
        foreach (var log in logs.OrderBy(l => l.StartedAtUtc).ThenBy(l => l.Id, StringComparer.Ordinal))
        {
            // Active deck track already represented as OnAir entry
            if (currentEngineItem != null &&
                !string.IsNullOrWhiteSpace(activePlaybackEventId) &&
                string.Equals(log.Id, activePlaybackEventId, StringComparison.Ordinal) &&
                log.CompletionStatus == PlaybackRecordStatus.Started)
            {
                continue;
            }

            if (!string.IsNullOrWhiteSpace(log.ScheduleEventId) &&
                log.CompletionStatus != PlaybackRecordStatus.Scheduled &&
                log.CompletionStatus != PlaybackRecordStatus.Queued)
            {
                promotedOrActiveEventIds.Add(log.ScheduleEventId);
            }

            QueueLockKind histLock = log.RtmsScheduleId.HasValue || log.PlaybackSource == PlaybackSourceType.CommercialBreak
                ? QueueLockKind.RtmsCommercialLocked
                : (!string.IsNullOrWhiteSpace(log.ScheduleEventId) || log.PlaybackSource == PlaybackSourceType.ScheduledEvent
                    ? QueueLockKind.LocalScheduled
                    : QueueLockKind.None);

            string histOrigin = histLock == QueueLockKind.RtmsCommercialLocked
                ? "RTMS"
                : (!string.IsNullOrWhiteSpace(log.ScheduleId) ? $"LOCAL_SCHEDULE:{log.ScheduleId}" : "HISTORY");

            string startedLocal = StationClock.ToStationLocal(log.StartedAtUtc, stationZone).ToString("HH:mm:ss");
            historicalEntries.Add(new RundownEntryDto
            {
                EntryId = $"LOG:{log.Id}",
                Kind = RundownEntryKind.Historical,
                MediaId = log.MediaId,
                MediaNumber = log.MediaNumber,
                Title = log.MediaTitle,
                Artist = log.MediaArtist,
                CategoryName = log.MediaCategory,
                DurationMs = log.ExpectedDurationMs,
                ExpectedDurationMs = log.ExpectedDurationMs,
                PlayedDurationMs = log.PlayedDurationMs,
                StationDate = stationDate,
                ScheduledTime = log.ScheduledTime,
                EstimatedAirTime = startedLocal,
                ActualStartedAtUtc = log.StartedAtUtc,
                ActualEndedAtUtc = log.EndedAtUtc,
                ActualStartedStationTime = startedLocal,
                ItemOrigin = histOrigin,
                QueuePosition = null,
                IsCurrentPlaying = false,
                IsNext = false,
                PlaybackState = log.CompletionStatus,
                PlaybackSource = log.PlaybackSource,
                LockKind = histLock,
                ScheduleId = log.ScheduleId,
                ScheduleEventId = log.ScheduleEventId,
                RtmsScheduleId = log.RtmsScheduleId,
                ClientName = log.ClientName,
                ContractNumber = log.ContractNumber,
                SyncedToRtms = log.SyncedToRtms,
                ErrorMessage = log.ErrorMessage
            });
        }

        // Filter upcoming queue so active On-Air item NEVER appears inside UpcomingQueue
        var upcomingQueue = new List<QueueItemDto>();
        var queuedEntries = new List<RundownEntryDto>();
        DateTime cursorLocal = localNow.AddMilliseconds(
            engineStatus is PlaybackStatus.Playing or PlaybackStatus.Paused or PlaybackStatus.Crossfading
                ? Math.Max(0, _audioEngine.RemainingMs)
                : 0);

        int qPos = 1;
        foreach (var rawQ in queueCopy)
        {
            if (rawQ.IsCurrentPlaying ||
                (currentEngineItem != null && string.Equals(rawQ.Id, currentEngineItem.Id, StringComparison.Ordinal)))
            {
                continue;
            }

            string estAir = !string.IsNullOrWhiteSpace(rawQ.ScheduledTime)
                ? rawQ.ScheduledTime
                : cursorLocal.ToString("HH:mm:ss");
            var q = rawQ with
            {
                Position = qPos,
                EstimatedAirTime = estAir,
                IsCurrentPlaying = false
            };
            upcomingQueue.Add(q);

            if (!string.IsNullOrWhiteSpace(q.ScheduleEventId))
                promotedOrActiveEventIds.Add(q.ScheduleEventId);

            queuedEntries.Add(new RundownEntryDto
            {
                EntryId = q.Id,
                Kind = RundownEntryKind.Queued,
                MediaId = q.MediaId,
                MediaNumber = q.MediaNumber,
                Title = q.Title,
                Artist = q.Artist,
                CategoryName = q.CategoryName,
                FilePath = q.FilePath,
                DurationMs = q.DurationMs,
                ExpectedDurationMs = q.DurationMs,
                StationDate = stationDate,
                ScheduledTime = q.ScheduledTime,
                EstimatedAirTime = estAir,
                ItemOrigin = q.EffectiveOrigin,
                QueuePosition = qPos,
                IsCurrentPlaying = false,
                IsNext = qPos == 1,
                PlaybackState = PlaybackRecordStatus.Queued,
                PlaybackSource = q.Source,
                LockKind = q.EffectiveLockKind,
                ScheduleId = q.ScheduleId,
                ScheduleEventId = q.ScheduleEventId,
                RtmsScheduleId = q.RtmsScheduleId,
                ClientName = q.ClientName,
                ContractNumber = q.ContractNumber,
                IsVoiceTrack = q.IsVoiceTrack,
                HasSavedVoiceTrack = q.HasSavedVoiceTrack,
                VoiceTrackSessionId = q.VoiceTrackSessionId,
                VoiceTrackDistributionStatus = q.VoiceTrackDistributionStatus,
                LinkedPrevMediaId = q.LinkedPrevMediaId,
                LinkedNextMediaId = q.LinkedNextMediaId,
                IsCopy = q.IsCopy,
                IsMissing = q.IsMissing,
                UnplayableReason = q.UnplayableReason,
                AddedBy = q.AddedBy
            });

            long effDur = q.DurationMs > 0 ? Math.Max(500, q.DurationMs - q.CrossfadeMs) : 15000;
            cursorLocal = cursorLocal.AddMilliseconds(effDur);
            qPos++;
        }

        // Future scheduled events for stationDate not yet promoted or active/logged
        var futureEntries = new List<RundownEntryDto>();
        foreach (var ev in events
            .Where(e => e.ExecutionStatus is PlaybackRecordStatus.Scheduled or PlaybackRecordStatus.Queued)
            .Where(e => !promotedOrActiveEventIds.Contains(e.Id))
            .OrderBy(e => e.ScheduledTime, StringComparer.Ordinal)
            .ThenBy(e => e.Priority)
            .ThenBy(e => e.Id, StringComparer.Ordinal))
        {
            schedules.TryGetValue(ev.ScheduleId, out var sch);
            MediaItemDto? media = null;
            if (!string.IsNullOrWhiteSpace(ev.MediaId))
                mediaMap.TryGetValue(ev.MediaId, out media);

            bool isCommercial = string.Equals(ev.EventType, "Commercial", StringComparison.OrdinalIgnoreCase) ||
                                sch?.RtmsScheduleId.HasValue == true;
            QueueLockKind lockKind = isCommercial ? QueueLockKind.RtmsCommercialLocked : QueueLockKind.LocalScheduled;
            string origin = isCommercial ? "RTMS" : $"LOCAL_SCHEDULE:{ev.ScheduleId}";

            futureEntries.Add(new RundownEntryDto
            {
                EntryId = $"SCHEV:{ev.Id}",
                Kind = RundownEntryKind.ScheduledFuture,
                MediaId = ev.MediaId ?? string.Empty,
                MediaNumber = media?.MediaNumber ?? string.Empty,
                Title = media?.Title ?? ev.EventName,
                Artist = !string.IsNullOrWhiteSpace(sch?.ClientName) ? sch.ClientName : (media?.Artist ?? ev.EventType),
                CategoryName = isCommercial ? "Advertisements" : ev.EventType,
                FilePath = media?.FilePath ?? string.Empty,
                DurationMs = media?.DurationMs ?? 0,
                ExpectedDurationMs = media?.DurationMs ?? 0,
                StationDate = ev.ScheduledDate,
                ScheduledTime = ev.ScheduledTime,
                EstimatedAirTime = ev.ScheduledTime,
                ItemOrigin = origin,
                QueuePosition = null,
                IsCurrentPlaying = false,
                IsNext = false,
                PlaybackState = ev.ExecutionStatus,
                PlaybackSource = isCommercial ? PlaybackSourceType.CommercialBreak : PlaybackSourceType.ScheduledEvent,
                LockKind = lockKind,
                ScheduleId = ev.ScheduleId,
                ScheduleEventId = ev.Id,
                RtmsScheduleId = sch?.RtmsScheduleId,
                ClientName = sch?.ClientName ?? string.Empty,
                ContractNumber = sch?.ContractNumber ?? string.Empty,
                IsMissing = media?.IsMissing ?? false
            });
        }

        var entries = new List<RundownEntryDto>(historicalEntries.Count + 1 + queuedEntries.Count + futureEntries.Count);
        entries.AddRange(historicalEntries);
        if (nowPlaying != null) entries.Add(nowPlaying);
        entries.AddRange(queuedEntries);
        entries.AddRange(futureEntries);

        return new RundownSnapshotDto
        {
            Version = version,
            GeneratedAtUtc = DateTime.UtcNow,
            StationDate = stationDate,
            StationTimeZoneId = clockSnap.TimeZoneId,
            EngineStatus = engineStatus,
            OperatingMode = OperatingMode,
            ActivePlaybackEventId = activePlaybackEventId,
            NowPlaying = nowPlaying,
            NextItem = queuedEntries.FirstOrDefault(),
            LastStoppedItem = lastStopped,
            UpcomingQueue = upcomingQueue,
            Entries = entries
        };
    }

    public async Task<RundownCommandResultDto> ExecuteRundownCommandAsync(
        RundownCommandRequestDto request,
        UserRole actorRole = UserRole.Administrator,
        string actorUsername = "STUDIO_OP",
        CancellationToken ct = default)
    {
        if (request == null)
            return await BuildCommandFailureAsync(400, "Rundown command request cannot be empty.", ct);

        string effectiveActor = string.IsNullOrWhiteSpace(actorUsername) ? "STUDIO_OP" : actorUsername.Trim();

        // 1. Validate server-side operator permissions (never trust client role claims)
        if (!IsRoleAuthorizedForCommand(actorRole, request.Command))
        {
            return await BuildCommandFailureAsync(
                403,
                $"Role '{actorRole}' is not authorized to execute rundown command '{request.Command}'.",
                ct);
        }

        // Preload external lookup dependencies outside _queueLock
        MediaItemDto? insertMedia = null;
        string? vtPlaceholderMediaId = null;
        List<MediaItemDto>? insertBatchMedia = null;
        PlaylistDto? loadedPlaylist = null;
        Dictionary<string, MediaItemDto>? mediaLookup = null;
        IReadOnlyList<QueueItemDto>? clockItems = request.ClockGeneratedItems;
        string? clockName = null;

        if (request.Command == RundownCommandType.Insert)
        {
            if (string.IsNullOrWhiteSpace(request.MediaId))
            {
                if (!request.IsVoiceTrack)
                    return await BuildCommandFailureAsync(400, "MediaId is required for Insert command.", ct);

                vtPlaceholderMediaId = await _repository.EnsureVoiceTrackPlaceholderMediaAsync(ct);
            }
            else
            {
                insertMedia = await _repository.GetMediaByIdAsync(request.MediaId, ct);
                if (insertMedia == null)
                    return await BuildCommandFailureAsync(404, $"Media asset '{request.MediaId}' was not found in library.", ct);
            }
        }
        else if (request.Command == RundownCommandType.InsertBatch)
        {
            var requestedMediaIds = (request.MediaIds ?? new List<string>())
                .Where(id => !string.IsNullOrWhiteSpace(id))
                .ToList();
            if (requestedMediaIds.Count == 0)
                return await BuildCommandFailureAsync(400, "MediaIds is required for InsertBatch command.", ct);

            var allMedia = await _repository.GetMediaLibraryAsync(ct: ct);
            var lookup = allMedia.ToDictionary(m => m.Id, StringComparer.OrdinalIgnoreCase);
            insertBatchMedia = new List<MediaItemDto>(requestedMediaIds.Count);
            foreach (var mid in requestedMediaIds)
            {
                if (!lookup.TryGetValue(mid, out var found))
                {
                    found = await _repository.GetMediaByIdAsync(mid, ct);
                }
                if (found == null)
                    return await BuildCommandFailureAsync(404, $"Media asset '{mid}' was not found in library.", ct);
                insertBatchMedia.Add(found);
            }
        }
        else if (request.Command == RundownCommandType.LoadPlaylist)
        {
            if (string.IsNullOrWhiteSpace(request.PlaylistId))
                return await BuildCommandFailureAsync(400, "PlaylistId is required for LoadPlaylist command.", ct);

            var playlists = await _repository.GetPlaylistsAsync(ct);
            loadedPlaylist = playlists.FirstOrDefault(p => string.Equals(p.Id, request.PlaylistId, StringComparison.OrdinalIgnoreCase));
            if (loadedPlaylist == null)
                return await BuildCommandFailureAsync(404, $"Playlist '{request.PlaylistId}' not found.", ct);

            mediaLookup = (await _repository.GetMediaLibraryAsync(ct: ct)).ToDictionary(m => m.Id, StringComparer.OrdinalIgnoreCase);
        }
        else if (request.Command == RundownCommandType.ApplyFormatClock)
        {
            if (clockItems == null)
            {
                if (string.IsNullOrWhiteSpace(request.ClockId))
                    return await BuildCommandFailureAsync(400, "ClockId or ClockGeneratedItems is required for ApplyFormatClock.", ct);

                var genRes = await new FormatClockGenerator(_repository).GenerateHourLogAsync(request.ClockId, ct);
                if (!genRes.Ok)
                    return await BuildCommandFailureAsync(404, genRes.Message, ct);

                clockItems = genRes.Items;
                clockName = genRes.ClockName;
            }
        }

        QueueItemDto? playNowTarget = null;
        bool stopDeckOnEmptySkip = false;
        bool shouldClearLastStopped = false;
        List<QueueItemDto> committedQueue = new();
        long committedVersion;
        QueueItemDto? capturedLastStopped;
        List<string> affectedIds = new();
        QueueReplacementResultDto? replacementResult = null;
        string successMessage;

        await _queueLock.WaitAsync(ct);
        try
        {
            long currentVersion = Math.Max(_rundownVersion, await _repository.GetRundownVersionAsync(ct));
            if (request.ExpectedRundownVersion.HasValue && request.ExpectedRundownVersion.Value != currentVersion)
            {
                var currentCopy = _queue.ToList();
                var staleLastStopped = _lastStoppedItem;
                _queueLock.Release();
                var authoritative = await BuildRundownSnapshotFromQueueAsync(currentCopy, currentVersion, staleLastStopped, ct);
                return new RundownCommandResultDto
                {
                    Ok = false,
                    StatusCode = 409,
                    Message = $"Concurrency conflict: expected rundown version {request.ExpectedRundownVersion.Value}, but server is at version {currentVersion}.",
                    Version = currentVersion,
                    Snapshot = authoritative
                };
            }

            var candidate = _queue.ToList();
            var archiveDeleted = new List<DeletedPlaylistItemDto>();
            string stationToday = _stationClock.TodayDateString;
            string? currentPlayingId = _audioEngine.Status != PlaybackStatus.Stopped ? _audioEngine.CurrentItem?.Id : null;
            QueueLockKind? activePlayingLock = _audioEngine.Status != PlaybackStatus.Stopped
                ? _audioEngine.CurrentItem?.EffectiveLockKind
                : null;

            (string Action, string Details, string EntityType, string EntityId, string OperatedBy)? auditLog = null;

            switch (request.Command)
            {
                case RundownCommandType.Insert:
                    {
                        if (!TryResolveInsertIndex(candidate, request.PositionMode, request.AnchorItemId, request.TargetZeroBasedIndex, out int insertAt, out int errCode, out string errMsg))
                            return await BuildLockedFailureAsync(errCode, errMsg, currentVersion, candidate, ct);

                        QueueItemDto item;
                        if (insertMedia == null && request.IsVoiceTrack)
                        {
                            string prevId = request.LinkedPrevMediaId ?? (insertAt > 0 ? candidate[insertAt - 1].MediaId : _audioEngine.CurrentItem?.MediaId) ?? string.Empty;
                            string nextId = request.LinkedNextMediaId ?? (insertAt < candidate.Count ? candidate[insertAt].MediaId : string.Empty);
                            item = new QueueItemDto
                            {
                                Id = Guid.NewGuid().ToString("N"),
                                MediaId = vtPlaceholderMediaId ?? PlayoutRepository.VoiceTrackPlaceholderMediaId,
                                MediaNumber = "VT-SLOT",
                                Title = "Voice Track (Unrecorded)",
                                Artist = "Presenter Mic / VT",
                                CategoryName = "Voice Track",
                                FilePath = string.Empty,
                                DurationMs = 15000,
                                CrossfadeMs = 1200,
                                Source = PlaybackSourceType.LiveAssistManual,
                                Status = PlaybackRecordStatus.Queued,
                                AddedBy = effectiveActor,
                                IsMissing = false,
                                IsVoiceTrack = true,
                                HasSavedVoiceTrack = false,
                                LinkedPrevMediaId = string.IsNullOrWhiteSpace(prevId) ? null : prevId,
                                LinkedNextMediaId = string.IsNullOrWhiteSpace(nextId) ? null : nextId,
                                LockKind = QueueLockKind.None,
                                ItemOrigin = "VT"
                            };
                        }
                        else
                        {
                            var media = insertMedia!;
                            bool isVtAsset = request.IsVoiceTrack || media.CategoryId == (int)MediaCategoryType.VoiceTracks;
                            if (!isVtAsset && request.Source != PlaybackSourceType.CommercialBreak)
                            {
                                bool alreadyQueued = candidate.Any(q =>
                                    !q.IsVoiceTrack &&
                                    (string.Equals(q.MediaId, media.Id, StringComparison.OrdinalIgnoreCase) ||
                                     (!string.IsNullOrWhiteSpace(media.FilePath) && string.Equals(q.FilePath, media.FilePath, StringComparison.OrdinalIgnoreCase))));
                                if (alreadyQueued)
                                    return await BuildLockedFailureAsync(409, $"'{media.Title}' is already in the active playlist queue (duplicate prevented).", currentVersion, candidate, ct);
                            }

                            bool fileMissing = string.IsNullOrWhiteSpace(media.FilePath) || !File.Exists(media.FilePath);
                            item = new QueueItemDto
                            {
                                Id = Guid.NewGuid().ToString("N"),
                                MediaId = media.Id,
                                MediaNumber = media.MediaNumber,
                                Title = media.Title,
                                Artist = media.Artist,
                                CategoryName = isVtAsset ? "Voice Track" : media.CategoryName,
                                FilePath = media.FilePath,
                                DurationMs = media.DurationMs,
                                CustomStartMs = media.CueInMs,
                                CustomEndMs = media.CueOutMs,
                                EomMs = media.EomMs,
                                FadeInMs = media.FadeInMs,
                                FadeOutMs = media.FadeOutMs,
                                CrossfadeMs = media.CategoryId == (int)MediaCategoryType.Advertisements ? 0 : _audioEngine.DefaultCrossfadeMs,
                                TrackGainDb = media.TrackGainDb,
                                Source = request.Source,
                                Status = PlaybackRecordStatus.Queued,
                                AddedBy = effectiveActor,
                                PlayCount = media.PlayCount,
                                LastPlayedUtc = media.LastPlayedUtc,
                                IsMissing = fileMissing,
                                UnplayableReason = fileMissing ? "Media file missing on disk" : null,
                                IsVoiceTrack = isVtAsset,
                                HasSavedVoiceTrack = media.CategoryId == (int)MediaCategoryType.VoiceTracks
                                    && !string.Equals(media.Id, PlayoutRepository.VoiceTrackPlaceholderMediaId, StringComparison.OrdinalIgnoreCase)
                                    && !string.IsNullOrWhiteSpace(media.FilePath),
                                LinkedPrevMediaId = request.LinkedPrevMediaId,
                                LinkedNextMediaId = request.LinkedNextMediaId,
                                LockKind = request.Source == PlaybackSourceType.CommercialBreak ? QueueLockKind.RtmsCommercialLocked : QueueLockKind.None,
                                ItemOrigin = isVtAsset ? "VT" : (request.Source == PlaybackSourceType.CommercialBreak ? "RTMS" : "MANUAL")
                            };
                        }

                        candidate.Insert(insertAt, item);
                        affectedIds.Add(item.Id);
                        successMessage = $"Inserted '{item.Title}' at position #{insertAt + 1}.";
                        auditLog = (item.IsVoiceTrack ? "VOICE_TRACK_INSERT" : "QUEUE_INSERT", successMessage, item.IsVoiceTrack ? "VoiceTrack" : "Playlist", item.Id, effectiveActor);
                        break;
                    }

                case RundownCommandType.InsertBatch:
                    {
                        var batch = insertBatchMedia!;
                        if (!TryResolveInsertIndex(candidate, request.PositionMode, request.AnchorItemId, request.TargetZeroBasedIndex, out int insertAt, out int errCode, out string errMsg))
                            return await BuildLockedFailureAsync(errCode, errMsg, currentVersion, candidate, ct);

                        var existingMediaIds = candidate.Where(q => !q.IsVoiceTrack && !string.IsNullOrWhiteSpace(q.MediaId))
                            .Select(q => q.MediaId).ToHashSet(StringComparer.OrdinalIgnoreCase);
                        var existingFilePaths = candidate.Where(q => !q.IsVoiceTrack && !string.IsNullOrWhiteSpace(q.FilePath))
                            .Select(q => q.FilePath).ToHashSet(StringComparer.OrdinalIgnoreCase);

                        var insertedItems = new List<QueueItemDto>(batch.Count);
                        int skippedDuplicates = 0;

                        foreach (var media in batch)
                        {
                            bool isVtAsset = request.IsVoiceTrack || media.CategoryId == (int)MediaCategoryType.VoiceTracks;
                            if (!isVtAsset && request.Source != PlaybackSourceType.CommercialBreak)
                            {
                                bool isDup = existingMediaIds.Contains(media.Id) ||
                                    (!string.IsNullOrWhiteSpace(media.FilePath) && existingFilePaths.Contains(media.FilePath));
                                if (isDup)
                                {
                                    skippedDuplicates++;
                                    continue;
                                }
                                existingMediaIds.Add(media.Id);
                                if (!string.IsNullOrWhiteSpace(media.FilePath))
                                    existingFilePaths.Add(media.FilePath);
                            }

                            bool fileMissing = string.IsNullOrWhiteSpace(media.FilePath) || !File.Exists(media.FilePath);
                            var qItem = new QueueItemDto
                            {
                                Id = Guid.NewGuid().ToString("N"),
                                MediaId = media.Id,
                                MediaNumber = media.MediaNumber,
                                Title = media.Title,
                                Artist = media.Artist,
                                CategoryName = isVtAsset ? "Voice Track" : media.CategoryName,
                                FilePath = media.FilePath,
                                DurationMs = media.DurationMs,
                                CustomStartMs = media.CueInMs,
                                CustomEndMs = media.CueOutMs,
                                EomMs = media.EomMs,
                                FadeInMs = media.FadeInMs,
                                FadeOutMs = media.FadeOutMs,
                                CrossfadeMs = media.CategoryId == (int)MediaCategoryType.Advertisements ? 0 : _audioEngine.DefaultCrossfadeMs,
                                TrackGainDb = media.TrackGainDb,
                                Source = request.Source,
                                Status = PlaybackRecordStatus.Queued,
                                AddedBy = effectiveActor,
                                PlayCount = media.PlayCount,
                                LastPlayedUtc = media.LastPlayedUtc,
                                IsMissing = fileMissing,
                                UnplayableReason = fileMissing ? "Media file missing on disk" : null,
                                IsVoiceTrack = isVtAsset,
                                HasSavedVoiceTrack = media.CategoryId == (int)MediaCategoryType.VoiceTracks
                                    && !string.Equals(media.Id, PlayoutRepository.VoiceTrackPlaceholderMediaId, StringComparison.OrdinalIgnoreCase)
                                    && !string.IsNullOrWhiteSpace(media.FilePath),
                                LockKind = request.Source == PlaybackSourceType.CommercialBreak ? QueueLockKind.RtmsCommercialLocked : QueueLockKind.None,
                                ItemOrigin = isVtAsset ? "VT" : (request.Source == PlaybackSourceType.CommercialBreak ? "RTMS" : "MANUAL")
                            };
                            insertedItems.Add(qItem);
                        }

                        if (insertedItems.Count == 0)
                        {
                            return await BuildLockedFailureAsync(409,
                                $"All {batch.Count} selected track(s) are already in the active queue (duplicate prevented).",
                                currentVersion, candidate, ct);
                        }

                        candidate.InsertRange(insertAt, insertedItems);
                        affectedIds.AddRange(insertedItems.Select(x => x.Id));
                        successMessage = skippedDuplicates > 0
                            ? $"Inserted {insertedItems.Count} track(s) at position #{insertAt + 1}; skipped {skippedDuplicates} duplicate(s)."
                            : $"Inserted {insertedItems.Count} track(s) at position #{insertAt + 1}.";
                        auditLog = ("QUEUE_INSERT_BATCH", successMessage, "Playlist", insertedItems[0].Id, effectiveActor);
                        break;
                    }

                case RundownCommandType.UpdateSegue:
                    {
                        if (string.IsNullOrWhiteSpace(request.TargetItemId))
                            return await BuildLockedFailureAsync(400, "TargetItemId is required for UpdateSegue.", currentVersion, candidate, ct);

                        int idx = candidate.FindIndex(q => string.Equals(q.Id, request.TargetItemId, StringComparison.Ordinal));
                        if (idx < 0)
                            return await BuildLockedFailureAsync(404, "Selected queue item was not found in the active queue.", currentVersion, candidate, ct);

                        int clampedFade = Math.Clamp(request.CrossfadeMs ?? 0, 0, 15000);
                        var target = candidate[idx];
                        candidate[idx] = target with { CrossfadeMs = clampedFade };
                        affectedIds.Add(target.Id);
                        successMessage = $"Updated segue crossfade ({clampedFade} ms) for '{target.Title}'.";
                        auditLog = ("QUEUE_UPDATE_SEGUE", successMessage, "Playlist", target.Id, effectiveActor);
                        break;
                    }

                case RundownCommandType.Move:
                case RundownCommandType.Reorder:
                    {
                        var ids = CollectRequestedIds(request);
                        if (ids.Count == 0)
                            return await BuildLockedFailureAsync(400, "Target item ID(s) required.", currentVersion, candidate, ct);

                        if (!string.IsNullOrEmpty(currentPlayingId) && ids.Any(id => string.Equals(id, currentPlayingId, StringComparison.Ordinal)))
                            return await BuildLockedFailureAsync(403, "Currently playing on-air item cannot be moved or displaced.", currentVersion, candidate, ct);

                        var idSet = new HashSet<string>(ids, StringComparer.OrdinalIgnoreCase);
                        var selected = candidate.Where(q => idSet.Contains(q.Id)).ToList();
                        if (selected.Count == 0)
                            return await BuildLockedFailureAsync(404, "Target item(s) were not found in the active queue.", currentVersion, candidate, ct);

                        if (selected.Any(q => q.IsCurrentPlaying || q.IsProtected))
                        {
                            bool hasRtms = selected.Any(q => q.IsRtmsLocked);
                            return await BuildLockedFailureAsync(
                                403,
                                hasRtms
                                    ? "Locked RTMS commercial items cannot be moved."
                                    : "Protected scheduled or currently playing items cannot be moved.",
                                currentVersion, candidate, ct);
                        }

                        if ((request.PositionMode == RundownInsertPositionMode.BeforeItem || request.PositionMode == RundownInsertPositionMode.AfterItem) &&
                            !string.IsNullOrWhiteSpace(request.AnchorItemId) &&
                            idSet.Contains(request.AnchorItemId))
                        {
                            return await BuildLockedFailureAsync(400, "Anchor item cannot be inside the selection being moved.", currentVersion, candidate, ct);
                        }

                        if (request.PositionMode is RundownInsertPositionMode.BeforeItem or RundownInsertPositionMode.AfterItem)
                        {
                            if (string.IsNullOrWhiteSpace(request.AnchorItemId) || !candidate.Any(q => string.Equals(q.Id, request.AnchorItemId, StringComparison.Ordinal)))
                                return await BuildLockedFailureAsync(404, $"Anchor item '{request.AnchorItemId}' was not found in the active queue.", currentVersion, candidate, ct);
                        }
                        else if (request.PositionMode == RundownInsertPositionMode.AtIndex)
                        {
                            if (!request.TargetZeroBasedIndex.HasValue || request.TargetZeroBasedIndex.Value < 0)
                                return await BuildLockedFailureAsync(400, "A valid non-negative TargetZeroBasedIndex is required.", currentVersion, candidate, ct);
                        }

                        int rawInsertBeforeRemoval = Math.Clamp(request.TargetZeroBasedIndex ?? 0, 0, candidate.Count);
                        int removedBeforeInsert = 0;
                        for (int i = 0; i < rawInsertBeforeRemoval && i < candidate.Count; i++)
                        {
                            if (idSet.Contains(candidate[i].Id)) removedBeforeInsert++;
                        }

                        candidate.RemoveAll(q => idSet.Contains(q.Id));

                        int finalInsertAt;
                        if (request.PositionMode == RundownInsertPositionMode.Next)
                        {
                            finalInsertAt = 0;
                        }
                        else if (request.PositionMode == RundownInsertPositionMode.End)
                        {
                            finalInsertAt = candidate.Count;
                        }
                        else if (request.PositionMode == RundownInsertPositionMode.BeforeItem)
                        {
                            finalInsertAt = candidate.FindIndex(q => string.Equals(q.Id, request.AnchorItemId, StringComparison.Ordinal));
                        }
                        else if (request.PositionMode == RundownInsertPositionMode.AfterItem)
                        {
                            finalInsertAt = candidate.FindIndex(q => string.Equals(q.Id, request.AnchorItemId, StringComparison.Ordinal)) + 1;
                        }
                        else if (request.Command == RundownCommandType.Reorder)
                        {
                            finalInsertAt = Math.Clamp(request.TargetZeroBasedIndex!.Value, 0, candidate.Count);
                        }
                        else
                        {
                            finalInsertAt = Math.Clamp(rawInsertBeforeRemoval - removedBeforeInsert, 0, candidate.Count);
                        }

                        candidate.InsertRange(finalInsertAt, selected);
                        affectedIds.AddRange(selected.Select(s => s.Id));
                        successMessage = $"Moved {selected.Count} item(s) to position #{finalInsertAt + 1}.";
                        auditLog = ("QUEUE_MOVE", successMessage, "Playlist", selected[0].Id, effectiveActor);
                        break;
                    }

                case RundownCommandType.Copy:
                    {
                        var ids = CollectRequestedIds(request);
                        if (ids.Count == 0)
                            return await BuildLockedFailureAsync(400, "No items selected to copy.", currentVersion, candidate, ct);

                        if (!string.IsNullOrEmpty(currentPlayingId) && ids.Any(id => string.Equals(id, currentPlayingId, StringComparison.Ordinal)))
                            return await BuildLockedFailureAsync(403, "Currently playing on-air item cannot be copied.", currentVersion, candidate, ct);

                        var idSet = new HashSet<string>(ids, StringComparer.OrdinalIgnoreCase);
                        var selected = candidate.Where(q => idSet.Contains(q.Id)).ToList();
                        if (selected.Count == 0)
                            return await BuildLockedFailureAsync(404, "No matching items found to copy.", currentVersion, candidate, ct);

                        if (selected.Any(q => q.IsCurrentPlaying || q.IsProtected))
                            return await BuildLockedFailureAsync(403, "Protected RTMS/scheduled events cannot be duplicated.", currentVersion, candidate, ct);

                        if (!TryResolveInsertIndex(candidate, request.PositionMode, request.AnchorItemId, request.TargetZeroBasedIndex, out int insertAt, out int errCode, out string errMsg))
                            return await BuildLockedFailureAsync(errCode, errMsg, currentVersion, candidate, ct);

                        var copies = selected.Select(orig => orig with
                        {
                            Id = Guid.NewGuid().ToString("N"),
                            IsCurrentPlaying = false,
                            IsCopy = true,
                            ScheduleEventId = null,
                            ScheduleId = null,
                            RtmsScheduleId = null,
                            ScheduledTime = string.Empty,
                            Status = PlaybackRecordStatus.Queued,
                            LockKind = QueueLockKind.None,
                            ItemOrigin = orig.IsVoiceTrack ? "VT" : "MANUAL",
                            AddedBy = $"{effectiveActor} (COPY)"
                        }).ToList();

                        candidate.InsertRange(insertAt, copies);
                        affectedIds.AddRange(copies.Select(c => c.Id));
                        successMessage = $"Copied {copies.Count} item(s) to position #{insertAt + 1}.";
                        auditLog = ("QUEUE_COPY", successMessage, "Playlist", copies[0].Id, effectiveActor);
                        break;
                    }

                case RundownCommandType.Remove:
                    {
                        var ids = CollectRequestedIds(request);
                        if (ids.Count == 0)
                            return await BuildLockedFailureAsync(400, "Target item ID(s) required for removal.", currentVersion, candidate, ct);

                        if (!string.IsNullOrEmpty(currentPlayingId) && ids.Any(id => string.Equals(id, currentPlayingId, StringComparison.Ordinal)))
                            return await BuildLockedFailureAsync(403, "Currently playing on-air item cannot be removed.", currentVersion, candidate, ct);

                        var idSet = new HashSet<string>(ids, StringComparer.OrdinalIgnoreCase);
                        var targets = candidate.Where(q => idSet.Contains(q.Id)).ToList();
                        if (targets.Count == 0)
                            return await BuildLockedFailureAsync(404, "Selected item(s) were not found in the active queue.", currentVersion, candidate, ct);

                        if (targets.Any(q => q.IsCurrentPlaying || q.IsProtected))
                        {
                            bool hasRtms = targets.Any(q => q.IsRtmsLocked);
                            return await BuildLockedFailureAsync(
                                403,
                                hasRtms
                                    ? "Locked RTMS commercial items cannot be removed."
                                    : "Protected local scheduled or playing items cannot be removed.",
                                currentVersion, candidate, ct);
                        }

                        candidate.RemoveAll(q => idSet.Contains(q.Id));
                        foreach (var rem in targets)
                        {
                            affectedIds.Add(rem.Id);
                            archiveDeleted.Add(CreateArchivedDeletedItem(rem, stationToday, effectiveActor));
                        }

                        successMessage = targets.Count == 1
                            ? $"Removed '{targets[0].Title}' from queue."
                            : $"Removed {targets.Count} item(s) from queue.";
                        auditLog = ("QUEUE_DELETE", successMessage, "Playlist", targets[0].Id, effectiveActor);
                        break;
                    }

                case RundownCommandType.Jump:
                    {
                        if (string.IsNullOrWhiteSpace(request.TargetItemId))
                            return await BuildLockedFailureAsync(400, "TargetItemId is required for Jump.", currentVersion, candidate, ct);

                        if (!string.IsNullOrEmpty(currentPlayingId) && string.Equals(request.TargetItemId, currentPlayingId, StringComparison.Ordinal))
                            return await BuildLockedFailureAsync(403, "This item is already playing on air.", currentVersion, candidate, ct);

                        int idx = candidate.FindIndex(q => string.Equals(q.Id, request.TargetItemId, StringComparison.Ordinal));
                        if (idx < 0)
                            return await BuildLockedFailureAsync(404, "Selected item was not found in the active queue.", currentVersion, candidate, ct);

                        var item = candidate[idx];
                        if (item.IsCurrentPlaying || item.IsProtected)
                            return await BuildLockedFailureAsync(403, item.IsRtmsLocked
                                ? "Locked RTMS commercial/scheduled events cannot be jumped."
                                : "Protected scheduled events cannot be jumped.", currentVersion, candidate, ct);

                        if (item.IsMissing)
                            return await BuildLockedFailureAsync(400, "Missing or unavailable media cannot be jumped to next-to-play.", currentVersion, candidate, ct);

                        candidate.RemoveAt(idx);
                        candidate.Insert(0, item);
                        affectedIds.Add(item.Id);
                        successMessage = $"Jumped '{item.Title}' to Next-to-Play.";
                        auditLog = ("QUEUE_JUMP", successMessage, "Playlist", item.Id, effectiveActor);
                        break;
                    }

                case RundownCommandType.Shuffle:
                    {
                        var eligibleIndices = new List<int>();
                        var eligibleItems = new List<QueueItemDto>();
                        for (int i = 0; i < candidate.Count; i++)
                        {
                            var q = candidate[i];
                            bool isPlaying = q.IsCurrentPlaying || (!string.IsNullOrEmpty(currentPlayingId) && string.Equals(q.Id, currentPlayingId, StringComparison.Ordinal));
                            if (isPlaying || q.IsProtected || q.IsVoiceTrack)
                                continue;

                            eligibleIndices.Add(i);
                            eligibleItems.Add(q);
                        }

                        if (eligibleItems.Count > 1)
                        {
                            for (int n = eligibleItems.Count - 1; n > 0; n--)
                            {
                                int k = Random.Shared.Next(n + 1);
                                (eligibleItems[k], eligibleItems[n]) = (eligibleItems[n], eligibleItems[k]);
                            }
                            if (eligibleIndices.Select((idx, pos) => candidate[idx].Id == eligibleItems[pos].Id).All(same => same))
                            {
                                (eligibleItems[0], eligibleItems[1]) = (eligibleItems[1], eligibleItems[0]);
                            }

                            for (int p = 0; p < eligibleIndices.Count; p++)
                            {
                                candidate[eligibleIndices[p]] = eligibleItems[p];
                            }
                            affectedIds.AddRange(eligibleItems.Select(x => x.Id));
                        }

                        successMessage = $"Atomically shuffled {eligibleItems.Count} eligible item(s); protected commercials and voice tracks remained anchored.";
                        auditLog = ("QUEUE_SHUFFLE", successMessage, "Playlist", "QUEUE", effectiveActor);
                        break;
                    }

                case RundownCommandType.ClearEligibleUpcoming:
                    {
                        var clearPolicy = request.ReplacementPolicy == QueueReplacementPolicy.Append
                            ? QueueReplacementPolicy.ReplaceUnlockedPreserveProtectedAndVoiceTracks
                            : request.ReplacementPolicy;

                        var cleared = BuildReplacementQueue(
                            candidate,
                            Array.Empty<QueueItemDto>(),
                            clearPolicy,
                            currentPlayingId,
                            stationToday,
                            $"{effectiveActor} (CLEAR)",
                            out var clearDisplaced,
                            out var clearPreserved,
                            out var clearInsertedIds);

                        candidate = cleared;
                        archiveDeleted.AddRange(clearDisplaced);
                        affectedIds.AddRange(clearDisplaced.Select(d => d.OriginalItemId));
                        successMessage = $"Cleared {clearDisplaced.Count} eligible upcoming item(s); preserved {clearPreserved.Count} protected/active item(s).";
                        replacementResult = new QueueReplacementResultDto
                        {
                            Ok = true,
                            Message = successMessage,
                            PolicyUsed = clearPolicy,
                            InsertedCount = clearInsertedIds.Count,
                            PreservedCount = clearPreserved.Count,
                            DisplacedCount = clearDisplaced.Count,
                            ArchivedCount = clearDisplaced.Count,
                            InsertedIds = clearInsertedIds,
                            PreservedIds = clearPreserved.Select(p => p.Id).ToList(),
                            DisplacedIds = clearDisplaced.Select(d => d.OriginalItemId).ToList()
                        };
                        auditLog = ("QUEUE_CLEAR_ELIGIBLE", successMessage, "Playlist", "QUEUE", effectiveActor);
                        break;
                    }

                case RundownCommandType.LoadPlaylist:
                    {
                        var playlist = loadedPlaylist!;
                        var itemsToEnqueue = playlist.Items.ToList();
                        if (playlist.ShuffleEnabled && itemsToEnqueue.Count > 1)
                        {
                            itemsToEnqueue = itemsToEnqueue.OrderBy(_ => Random.Shared.Next()).ToList();
                        }

                        var existingAppendMediaIds = request.ReplacementPolicy == QueueReplacementPolicy.Append
                            ? candidate.Where(q => !q.IsVoiceTrack && !string.IsNullOrWhiteSpace(q.MediaId)).Select(q => q.MediaId).ToHashSet(StringComparer.OrdinalIgnoreCase)
                            : new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                        var existingAppendPaths = request.ReplacementPolicy == QueueReplacementPolicy.Append
                            ? candidate.Where(q => !q.IsVoiceTrack && !string.IsNullOrWhiteSpace(q.FilePath)).Select(q => q.FilePath).ToHashSet(StringComparer.OrdinalIgnoreCase)
                            : new HashSet<string>(StringComparer.OrdinalIgnoreCase);

                        int skippedAppendDupes = 0;
                        var incoming = new List<QueueItemDto>();
                        foreach (var pi in itemsToEnqueue)
                        {
                            if (!mediaLookup!.TryGetValue(pi.MediaId, out var media)) continue;
                            bool isVtAsset = media.CategoryId == (int)MediaCategoryType.VoiceTracks;

                            if (request.ReplacementPolicy == QueueReplacementPolicy.Append && !isVtAsset)
                            {
                                bool isDup = existingAppendMediaIds.Contains(media.Id) ||
                                    (!string.IsNullOrWhiteSpace(media.FilePath) && existingAppendPaths.Contains(media.FilePath));
                                if (isDup)
                                {
                                    skippedAppendDupes++;
                                    continue;
                                }
                                existingAppendMediaIds.Add(media.Id);
                                if (!string.IsNullOrWhiteSpace(media.FilePath))
                                    existingAppendPaths.Add(media.FilePath);
                            }

                            incoming.Add(new QueueItemDto
                            {
                                Id = Guid.NewGuid().ToString("N"),
                                MediaId = media.Id,
                                MediaNumber = media.MediaNumber,
                                Title = media.Title,
                                Artist = media.Artist,
                                CategoryName = media.CategoryName,
                                FilePath = media.FilePath,
                                DurationMs = media.DurationMs,
                                CustomStartMs = pi.CustomCueInMs > 0 ? pi.CustomCueInMs : media.CueInMs,
                                CustomEndMs = pi.CustomCueOutMs > 0 ? pi.CustomCueOutMs : media.CueOutMs,
                                EomMs = media.EomMs,
                                FadeInMs = media.FadeInMs,
                                FadeOutMs = media.FadeOutMs,
                                CrossfadeMs = pi.CrossfadeMs,
                                TrackGainDb = media.TrackGainDb,
                                PlayCount = media.PlayCount,
                                LastPlayedUtc = media.LastPlayedUtc,
                                IsVoiceTrack = isVtAsset,
                                HasSavedVoiceTrack = media.CategoryId == (int)MediaCategoryType.VoiceTracks
                                    && !string.Equals(media.Id, PlayoutRepository.VoiceTrackPlaceholderMediaId, StringComparison.OrdinalIgnoreCase)
                                    && !string.IsNullOrWhiteSpace(media.FilePath),
                                Source = PlaybackSourceType.AutomatedPlaylist,
                                Status = PlaybackRecordStatus.Queued,
                                AddedBy = $"PLAYLIST:{playlist.Name}",
                                LockKind = QueueLockKind.None,
                                ItemOrigin = $"PLAYLIST:{playlist.Id}"
                            });
                        }

                        candidate = BuildReplacementQueue(
                            candidate,
                            incoming,
                            request.ReplacementPolicy,
                            currentPlayingId,
                            stationToday,
                            $"{effectiveActor} ({request.ReplacementPolicy})",
                            out var plDisplaced,
                            out var plPreserved,
                            out var plInserted);

                        archiveDeleted.AddRange(plDisplaced);
                        affectedIds.AddRange(plInserted);
                        successMessage = $"Applied playlist '{playlist.Name}' ({request.ReplacementPolicy}): inserted {plInserted.Count}, preserved {plPreserved.Count}, displaced {plDisplaced.Count} (archived {plDisplaced.Count})" +
                            (skippedAppendDupes > 0 ? $", skipped {skippedAppendDupes} already queued." : ".");
                        replacementResult = new QueueReplacementResultDto
                        {
                            Ok = true,
                            Message = successMessage,
                            PolicyUsed = request.ReplacementPolicy,
                            InsertedCount = plInserted.Count,
                            PreservedCount = plPreserved.Count,
                            DisplacedCount = plDisplaced.Count,
                            ArchivedCount = plDisplaced.Count,
                            InsertedIds = plInserted,
                            PreservedIds = plPreserved.Select(p => p.Id).ToList(),
                            DisplacedIds = plDisplaced.Select(d => d.OriginalItemId).ToList()
                        };
                        auditLog = ("QUEUE_REPLACE_PLAYLIST", successMessage, "Playlist", playlist.Id, effectiveActor);
                        break;
                    }

                case RundownCommandType.ApplyFormatClock:
                    {
                        var incoming = clockItems ?? Array.Empty<QueueItemDto>();
                        candidate = BuildReplacementQueue(
                            candidate,
                            incoming,
                            request.ReplacementPolicy,
                            currentPlayingId,
                            stationToday,
                            $"{effectiveActor} ({request.ReplacementPolicy})",
                            out var clkDisplaced,
                            out var clkPreserved,
                            out var clkInserted);

                        archiveDeleted.AddRange(clkDisplaced);
                        affectedIds.AddRange(clkInserted);
                        string label = string.IsNullOrWhiteSpace(clockName) ? "Format Clock" : $"Format Clock '{clockName}'";
                        successMessage = $"Applied {label} ({request.ReplacementPolicy}): inserted {clkInserted.Count}, preserved {clkPreserved.Count}, displaced {clkDisplaced.Count} (archived {clkDisplaced.Count}).";
                        replacementResult = new QueueReplacementResultDto
                        {
                            Ok = true,
                            Message = successMessage,
                            PolicyUsed = request.ReplacementPolicy,
                            InsertedCount = clkInserted.Count,
                            PreservedCount = clkPreserved.Count,
                            DisplacedCount = clkDisplaced.Count,
                            ArchivedCount = clkDisplaced.Count,
                            InsertedIds = clkInserted,
                            PreservedIds = clkPreserved.Select(p => p.Id).ToList(),
                            DisplacedIds = clkDisplaced.Select(d => d.OriginalItemId).ToList()
                        };
                        auditLog = ("QUEUE_REPLACE_CLOCK", successMessage, "Playlist", request.ClockId ?? string.Empty, effectiveActor);
                        break;
                    }

                case RundownCommandType.PlayNow:
                    {
                        if (activePlayingLock == QueueLockKind.RtmsCommercialLocked)
                            return await BuildLockedFailureAsync(403, "Active on-air RTMS commercial spot is protected and cannot be interrupted by Play Now.", currentVersion, candidate, ct);

                        if (string.IsNullOrWhiteSpace(request.TargetItemId))
                            return await BuildLockedFailureAsync(400, "TargetItemId is required for PlayNow.", currentVersion, candidate, ct);

                        int idx = candidate.FindIndex(q => string.Equals(q.Id, request.TargetItemId, StringComparison.Ordinal));
                        if (idx < 0)
                            return await BuildLockedFailureAsync(404, "Target item was not found in the active queue.", currentVersion, candidate, ct);

                        var item = candidate[idx];
                        if (item.IsMissing)
                            return await BuildLockedFailureAsync(400, "Missing or unavailable media cannot be played on air.", currentVersion, candidate, ct);

                        playNowTarget = item;
                        candidate.RemoveAt(idx);
                        affectedIds.Add(item.Id);
                        successMessage = $"Firing '{item.Title}' On-Air now.";
                        auditLog = ("PLAYOUT_PLAY_NOW", successMessage, "Playlist", item.Id, effectiveActor);
                        break;
                    }

                case RundownCommandType.Skip:
                    {
                        if (activePlayingLock == QueueLockKind.RtmsCommercialLocked)
                            return await BuildLockedFailureAsync(403, "Active on-air RTMS commercial spot is protected and cannot be skipped.", currentVersion, candidate, ct);

                        if (candidate.Count > 0)
                        {
                            playNowTarget = candidate[0];
                            candidate.RemoveAt(0);
                            affectedIds.Add(playNowTarget.Id);
                            successMessage = $"Skipped to next queued item '{playNowTarget.Title}'.";
                        }
                        else if (_audioEngine.Status != PlaybackStatus.Stopped)
                        {
                            stopDeckOnEmptySkip = true;
                            successMessage = "Skipped active on-air item; queue is now empty.";
                        }
                        else
                        {
                            return await BuildLockedFailureAsync(404, "No currently playing or queued item is available to skip.", currentVersion, candidate, ct);
                        }

                        auditLog = ("PLAYOUT_SKIP", successMessage, "Transport", playNowTarget?.Id ?? "ON_AIR", effectiveActor);
                        break;
                    }

                case RundownCommandType.ReloadLastStopped:
                    {
                        var last = _lastStoppedItem ?? await _repository.GetLastStoppedNowPlayingAsync(ct);
                        if (last == null)
                            return await BuildLockedFailureAsync(404, "No previously stopped track is available to reload.", currentVersion, candidate, ct);

                        var reloaded = last with
                        {
                            Id = Guid.NewGuid().ToString("N"),
                            IsCurrentPlaying = false,
                            Status = PlaybackRecordStatus.Queued,
                            AddedBy = $"{effectiveActor} (RELOAD)"
                        };
                        candidate.Insert(0, reloaded);
                        shouldClearLastStopped = true;
                        affectedIds.Add(reloaded.Id);
                        successMessage = $"Reloaded last stopped track '{reloaded.Title}' to Next-to-Play.";
                        auditLog = ("QUEUE_RELOAD_LAST_STOPPED", successMessage, "Playlist", reloaded.Id, effectiveActor);
                        break;
                    }

                default:
                    return await BuildLockedFailureAsync(400, $"Unsupported rundown command '{request.Command}'.", currentVersion, candidate, ct);
            }

            RefreshVoiceTrackAdjacencyLinks(
                candidate,
                _audioEngine.CurrentItem?.MediaId,
                preserveExplicitEdgeLinks: request.Command is not (RundownCommandType.Move or RundownCommandType.Reorder or RundownCommandType.Jump or RundownCommandType.Remove));
            ReindexQueueList(candidate, _stationClock, _audioEngine.RemainingMs);
            committedVersion = await _repository.SaveQueueWithVersionAsync(
                candidate,
                archiveDeletedItems: archiveDeleted,
                auditLog: auditLog,
                updatedBy: effectiveActor,
                ct: ct);

            _queue = candidate;
            _rundownVersion = Math.Max(_rundownVersion, committedVersion);
            if (shouldClearLastStopped)
                _lastStoppedItem = null;
            committedQueue = _queue.ToList();
            capturedLastStopped = _lastStoppedItem;
        }
        finally
        {
            if (_queueLock.CurrentCount == 0)
                _queueLock.Release();
        }

        if (shouldClearLastStopped)
        {
            await _repository.SaveLastStoppedNowPlayingAsync(null, effectiveActor, ct);
        }

        if (playNowTarget != null)
        {
            await PlayResolvedQueueItemAsync(playNowTarget, crossfade: request.Crossfade, ct);
        }
        else if (stopDeckOnEmptySkip)
        {
            NotifyOperatorStopped();
            await _audioEngine.StopAsync(0, PlaybackRecordStatus.Interrupted, ct);
        }

        var snapshot = await BuildRundownSnapshotFromQueueAsync(committedQueue, committedVersion, capturedLastStopped, ct);
        RundownUpdated?.Invoke(this, snapshot);
        QueueUpdated?.Invoke(this, committedQueue);
        BroadcastTelemetry();
        _ = PreCueHeadOfQueueAsync();

        return new RundownCommandResultDto
        {
            Ok = true,
            StatusCode = 200,
            Message = successMessage,
            Version = committedVersion,
            Snapshot = snapshot,
            AffectedItemIds = affectedIds,
            Replacement = replacementResult
        };
    }

    private async Task<RundownCommandResultDto> BuildCommandFailureAsync(int statusCode, string message, CancellationToken ct)
    {
        var snapshot = await GetRundownSnapshotAsync(ct);
        return new RundownCommandResultDto
        {
            Ok = false,
            StatusCode = statusCode,
            Message = message,
            Version = snapshot.Version,
            Snapshot = snapshot
        };
    }

    private async Task<RundownCommandResultDto> BuildLockedFailureAsync(int statusCode, string message, long currentVersion, List<QueueItemDto> currentQueueSnapshot, CancellationToken ct)
    {
        var queueCopy = currentQueueSnapshot.ToList();
        var lastStopped = _lastStoppedItem;
        _queueLock.Release();
        var snapshot = await BuildRundownSnapshotFromQueueAsync(queueCopy, currentVersion, lastStopped, ct);
        return new RundownCommandResultDto
        {
            Ok = false,
            StatusCode = statusCode,
            Message = message,
            Version = currentVersion,
            Snapshot = snapshot
        };
    }

    private static bool IsRoleAuthorizedForCommand(UserRole role, RundownCommandType command)
    {
        if (role == UserRole.TechnicalOperator)
            return false;

        if (role == UserRole.TrafficOperator &&
            command is RundownCommandType.PlayNow or RundownCommandType.Skip or RundownCommandType.ClearEligibleUpcoming or RundownCommandType.Shuffle)
            return false;

        return true;
    }

    private static List<string> CollectRequestedIds(RundownCommandRequestDto request)
    {
        var ids = new List<string>();
        if (request.ItemIds != null)
        {
            foreach (var id in request.ItemIds)
            {
                if (!string.IsNullOrWhiteSpace(id))
                    ids.Add(id);
            }
        }
        if (ids.Count == 0 && !string.IsNullOrWhiteSpace(request.TargetItemId))
            ids.Add(request.TargetItemId);
        return ids;
    }

    private static bool TryResolveInsertIndex(
        List<QueueItemDto> candidate,
        RundownInsertPositionMode mode,
        string? anchorItemId,
        int? targetZeroBasedIndex,
        out int insertAt,
        out int errorCode,
        out string errorMessage)
    {
        insertAt = 0;
        errorCode = 200;
        errorMessage = string.Empty;

        switch (mode)
        {
            case RundownInsertPositionMode.Next:
                insertAt = 0;
                return true;
            case RundownInsertPositionMode.End:
                insertAt = candidate.Count;
                return true;
            case RundownInsertPositionMode.BeforeItem:
                {
                    if (string.IsNullOrWhiteSpace(anchorItemId))
                    {
                        errorCode = 400;
                        errorMessage = "AnchorItemId is required when PositionMode is BeforeItem.";
                        return false;
                    }
                    int idx = candidate.FindIndex(q => string.Equals(q.Id, anchorItemId, StringComparison.Ordinal));
                    if (idx < 0)
                    {
                        errorCode = 404;
                        errorMessage = $"Anchor item '{anchorItemId}' was not found in the active queue.";
                        return false;
                    }
                    insertAt = idx;
                    return true;
                }
            case RundownInsertPositionMode.AfterItem:
                {
                    if (string.IsNullOrWhiteSpace(anchorItemId))
                    {
                        errorCode = 400;
                        errorMessage = "AnchorItemId is required when PositionMode is AfterItem.";
                        return false;
                    }
                    int idx = candidate.FindIndex(q => string.Equals(q.Id, anchorItemId, StringComparison.Ordinal));
                    if (idx < 0)
                    {
                        errorCode = 404;
                        errorMessage = $"Anchor item '{anchorItemId}' was not found in the active queue.";
                        return false;
                    }
                    insertAt = idx + 1;
                    return true;
                }
            case RundownInsertPositionMode.AtIndex:
                {
                    if (targetZeroBasedIndex.HasValue && targetZeroBasedIndex.Value < 0)
                    {
                        errorCode = 400;
                        errorMessage = "TargetZeroBasedIndex cannot be negative.";
                        return false;
                    }
                    insertAt = Math.Clamp(targetZeroBasedIndex ?? candidate.Count, 0, candidate.Count);
                    return true;
                }
            default:
                errorCode = 400;
                errorMessage = $"Unsupported insert position mode '{mode}'.";
                return false;
        }
    }

    private static DeletedPlaylistItemDto CreateArchivedDeletedItem(QueueItemDto q, string stationDate, string deletedBy) =>
        new()
        {
            OriginalItemId = q.Id,
            PlaylistId = "__ON_AIR__",
            PlaylistDate = stationDate,
            OriginalPosition = q.Position,
            MediaId = q.MediaId,
            MediaNumber = q.MediaNumber,
            Title = q.Title,
            Artist = q.Artist,
            CategoryName = q.CategoryName,
            DurationMs = q.DurationMs,
            CrossfadeMs = q.CrossfadeMs,
            ScheduledTime = q.ScheduledTime,
            DeletedBy = deletedBy,
            DeletedAtUtc = DateTime.UtcNow
        };

    private static List<QueueItemDto> BuildReplacementQueue(
        List<QueueItemDto> currentQueue,
        IReadOnlyList<QueueItemDto> incomingItems,
        QueueReplacementPolicy policy,
        string? currentPlayingId,
        string stationDate,
        string deletedBy,
        out List<DeletedPlaylistItemDto> archivedDisplaced,
        out List<QueueItemDto> preserved,
        out List<string> insertedIds)
    {
        preserved = new List<QueueItemDto>();
        archivedDisplaced = new List<DeletedPlaylistItemDto>();
        insertedIds = new List<string>();
        var result = new List<QueueItemDto>();

        if (policy == QueueReplacementPolicy.Append)
        {
            preserved.AddRange(currentQueue);
            result.AddRange(currentQueue);
        }
        else
        {
            foreach (var q in currentQueue)
            {
                bool isPlaying = q.IsCurrentPlaying ||
                                 (!string.IsNullOrEmpty(currentPlayingId) && string.Equals(q.Id, currentPlayingId, StringComparison.Ordinal));
                bool shouldPreserve = isPlaying || q.IsProtected;

                if (!shouldPreserve)
                {
                    shouldPreserve = policy switch
                    {
                        QueueReplacementPolicy.ReplaceClockOnly => !q.IsGeneratedClockItem || q.IsVoiceTrack,
                        QueueReplacementPolicy.ReplaceAutomationOnly => q.IsVoiceTrack ||
                            (!q.IsGeneratedClockItem &&
                             !q.EffectiveOrigin.StartsWith("PLAYLIST:", StringComparison.OrdinalIgnoreCase) &&
                             !q.EffectiveOrigin.StartsWith("AUTO-ROTATION:", StringComparison.OrdinalIgnoreCase)),
                        QueueReplacementPolicy.ReplaceUnlockedIncludingVoiceTracks => false,
                        _ => q.IsVoiceTrack
                    };
                }

                if (shouldPreserve)
                {
                    preserved.Add(q);
                    result.Add(q);
                }
                else if (!string.IsNullOrWhiteSpace(q.MediaId) && !q.IsProtected)
                {
                    archivedDisplaced.Add(CreateArchivedDeletedItem(q, stationDate, deletedBy));
                }
            }
        }

        var existingIds = result.Select(q => q.Id).ToHashSet(StringComparer.Ordinal);
        foreach (var item in incomingItems)
        {
            if (existingIds.Add(item.Id))
            {
                result.Add(item);
                insertedIds.Add(item.Id);
            }
        }

        return result;
    }

    private static void RefreshVoiceTrackAdjacencyLinks(List<QueueItemDto> items, string? activeOnAirMediaId, bool preserveExplicitEdgeLinks)
    {
        for (int i = 0; i < items.Count; i++)
        {
            if (!items[i].IsVoiceTrack) continue;
            string? prevMediaId = i > 0
                ? (!string.IsNullOrWhiteSpace(items[i - 1].MediaId) ? items[i - 1].MediaId : null)
                : (!string.IsNullOrWhiteSpace(activeOnAirMediaId) ? activeOnAirMediaId : items[i].LinkedPrevMediaId);
            string? nextMediaId = i < items.Count - 1
                ? (!string.IsNullOrWhiteSpace(items[i + 1].MediaId) ? items[i + 1].MediaId : null)
                : (preserveExplicitEdgeLinks ? items[i].LinkedNextMediaId : null);

            items[i] = items[i] with
            {
                LinkedPrevMediaId = prevMediaId,
                LinkedNextMediaId = nextMediaId
            };
        }
    }

    private static void ReindexQueueList(List<QueueItemDto> items, StationClock stationClock, long engineRemainingMs)
    {
        DateTime cursor = stationClock.Now.AddMilliseconds(Math.Max(0, engineRemainingMs));
        for (int i = 0; i < items.Count; i++)
        {
            var q = items[i];
            bool missing = !string.IsNullOrWhiteSpace(q.FilePath) && !File.Exists(q.FilePath);
            string estTime = !string.IsNullOrWhiteSpace(q.ScheduledTime)
                ? q.ScheduledTime
                : cursor.ToString("HH:mm:ss");

            items[i] = q with
            {
                Position = i + 1,
                EstimatedAirTime = estTime,
                IsMissing = missing,
                IsCurrentPlaying = false
            };

            long effDur = q.DurationMs > 0 ? Math.Max(500, q.DurationMs - q.CrossfadeMs) : 15000;
            cursor = cursor.AddMilliseconds(effDur);
        }
    }

    public async Task<IReadOnlyList<QueueItemDto>> GetQueueSnapshotAsync(CancellationToken ct = default)
    {
        await _queueLock.WaitAsync(ct);
        try
        {
            ReindexQueuePositions();
            return _queue.ToList();
        }
        finally
        {
            _queueLock.Release();
        }
    }

    public async Task EnqueueMediaAsync(MediaItemDto media, PlaybackSourceType source = PlaybackSourceType.AutomatedPlaylist, bool insertNext = false, string addedBy = "OPERATOR", CancellationToken ct = default)
    {
        await ExecuteRundownCommandAsync(new RundownCommandRequestDto
        {
            Command = RundownCommandType.Insert,
            MediaId = media.Id,
            PositionMode = insertNext ? RundownInsertPositionMode.Next : RundownInsertPositionMode.End,
            Source = source,
            OperatedBy = addedBy
        }, UserRole.Administrator, addedBy, ct);
    }

    public async Task EnqueueItemInternalAsync(QueueItemDto item, bool insertNext = false, CancellationToken ct = default)
    {
        List<QueueItemDto> committedQueue;
        long committedVersion;
        QueueItemDto? lastStopped;

        await _queueLock.WaitAsync(ct);
        try
        {
            var candidate = _queue.ToList();
            if (insertNext && candidate.Count > 0)
                candidate.Insert(0, item);
            else
                candidate.Add(item);

            RefreshVoiceTrackAdjacencyLinks(candidate, _audioEngine.CurrentItem?.MediaId, preserveExplicitEdgeLinks: true);
            ReindexQueueList(candidate, _stationClock, _audioEngine.RemainingMs);
            committedVersion = await _repository.SaveQueueWithVersionAsync(candidate, updatedBy: item.AddedBy, ct: ct);
            _queue = candidate;
            _rundownVersion = Math.Max(_rundownVersion, committedVersion);
            committedQueue = _queue.ToList();
            lastStopped = _lastStoppedItem;
        }
        finally
        {
            _queueLock.Release();
        }

        var snapshot = await BuildRundownSnapshotFromQueueAsync(committedQueue, committedVersion, lastStopped, ct);
        RundownUpdated?.Invoke(this, snapshot);
        QueueUpdated?.Invoke(this, committedQueue);
        BroadcastTelemetry();
    }

    public async Task RemoveQueueItemAsync(string queueItemId, string deletedBy = "STUDIO_OP", CancellationToken ct = default)
    {
        await ExecuteRundownCommandAsync(new RundownCommandRequestDto
        {
            Command = RundownCommandType.Remove,
            TargetItemId = queueItemId,
            OperatedBy = deletedBy
        }, UserRole.Administrator, deletedBy, ct);
    }

    public async Task<(bool Ok, string Message)> JumpQueueItemAsync(string queueItemId, string operatedBy = "STUDIO_OP", CancellationToken ct = default)
    {
        var res = await ExecuteRundownCommandAsync(new RundownCommandRequestDto
        {
            Command = RundownCommandType.Jump,
            TargetItemId = queueItemId,
            OperatedBy = operatedBy
        }, UserRole.Administrator, operatedBy, ct);
        return (res.Ok, res.Message);
    }

    public async Task<(bool Ok, string Message)> MoveQueueItemsAsync(IReadOnlyList<string> queueItemIds, int targetZeroBasedIndex, string operatedBy = "STUDIO_OP", CancellationToken ct = default)
    {
        var res = await ExecuteRundownCommandAsync(new RundownCommandRequestDto
        {
            Command = RundownCommandType.Move,
            ItemIds = queueItemIds?.ToList() ?? new List<string>(),
            PositionMode = RundownInsertPositionMode.AtIndex,
            TargetZeroBasedIndex = Math.Max(0, targetZeroBasedIndex),
            OperatedBy = operatedBy
        }, UserRole.Administrator, operatedBy, ct);
        return (res.Ok, res.Message);
    }

    public async Task<(bool Ok, string Message)> CopyQueueItemsAsync(IReadOnlyList<string> queueItemIds, int targetZeroBasedIndex, string operatedBy = "STUDIO_OP", CancellationToken ct = default)
    {
        var res = await ExecuteRundownCommandAsync(new RundownCommandRequestDto
        {
            Command = RundownCommandType.Copy,
            ItemIds = queueItemIds?.ToList() ?? new List<string>(),
            PositionMode = RundownInsertPositionMode.AtIndex,
            TargetZeroBasedIndex = Math.Max(0, targetZeroBasedIndex),
            OperatedBy = operatedBy
        }, UserRole.Administrator, operatedBy, ct);
        return (res.Ok, res.Message);
    }

    public async Task<(bool Ok, string Message)> InsertMediaAtPositionAsync(
        MediaItemDto media,
        int targetZeroBasedIndex,
        PlaybackSourceType source = PlaybackSourceType.LiveAssistManual,
        bool isVoiceTrack = false,
        string? linkedPrevMediaId = null,
        string? linkedNextMediaId = null,
        string addedBy = "STUDIO_OP",
        CancellationToken ct = default)
    {
        var res = await ExecuteRundownCommandAsync(new RundownCommandRequestDto
        {
            Command = RundownCommandType.Insert,
            MediaId = media.Id,
            PositionMode = RundownInsertPositionMode.AtIndex,
            TargetZeroBasedIndex = Math.Max(0, targetZeroBasedIndex),
            Source = source,
            IsVoiceTrack = isVoiceTrack,
            LinkedPrevMediaId = linkedPrevMediaId,
            LinkedNextMediaId = linkedNextMediaId,
            OperatedBy = addedBy
        }, UserRole.Administrator, addedBy, ct);
        return (res.Ok, res.Message);
    }

    public async Task<(bool Ok, string Message)> RestoreDeletedPlaylistItemAsync(string deletedItemId, int targetZeroBasedIndex, string operatedBy = "STUDIO_OP", CancellationToken ct = default)
    {
        var deletedList = await _repository.GetDeletedPlaylistItemsAsync(200, ct);
        var deleted = deletedList.FirstOrDefault(d => d.Id == deletedItemId);
        if (deleted == null) return (false, "Deleted item record not found or already restored.");

        var media = await _repository.GetMediaByIdAsync(deleted.MediaId, ct);
        if (media == null) return (false, $"Referenced media asset '{deleted.Title}' no longer exists in the library.");

        List<QueueItemDto> committedQueue;
        long committedVersion;
        QueueItemDto? lastStopped;

        await _queueLock.WaitAsync(ct);
        try
        {
            var candidate = _queue.ToList();
            bool alreadyQueued = candidate.Any(q =>
                !q.IsVoiceTrack &&
                (string.Equals(q.MediaId, media.Id, StringComparison.OrdinalIgnoreCase) ||
                 (!string.IsNullOrWhiteSpace(media.FilePath) && string.Equals(q.FilePath, media.FilePath, StringComparison.OrdinalIgnoreCase))));
            if (alreadyQueued)
                return (false, $"'{media.Title}' is already in the active playlist queue (duplicate prevented).");

            bool fileMissing = string.IsNullOrWhiteSpace(media.FilePath) || !File.Exists(media.FilePath);
            var item = new QueueItemDto
            {
                Id = Guid.NewGuid().ToString("N"),
                MediaId = media.Id,
                MediaNumber = media.MediaNumber,
                Title = media.Title,
                Artist = media.Artist,
                CategoryName = media.CategoryName,
                FilePath = media.FilePath,
                DurationMs = media.DurationMs,
                CustomStartMs = media.CueInMs,
                CustomEndMs = media.CueOutMs,
                EomMs = media.EomMs,
                FadeInMs = media.FadeInMs,
                FadeOutMs = media.FadeOutMs,
                CrossfadeMs = media.CategoryId == (int)MediaCategoryType.Advertisements ? 0 : _audioEngine.DefaultCrossfadeMs,
                TrackGainDb = media.TrackGainDb,
                Source = PlaybackSourceType.LiveAssistManual,
                Status = PlaybackRecordStatus.Queued,
                AddedBy = $"{operatedBy} (RESTORED)",
                PlayCount = media.PlayCount,
                LastPlayedUtc = media.LastPlayedUtc,
                IsMissing = fileMissing,
                UnplayableReason = fileMissing ? "Media file missing on disk" : null,
                LockKind = QueueLockKind.None,
                ItemOrigin = "MANUAL"
            };

            int insertAt = Math.Clamp(targetZeroBasedIndex, 0, candidate.Count);
            candidate.Insert(insertAt, item);
            RefreshVoiceTrackAdjacencyLinks(candidate, _audioEngine.CurrentItem?.MediaId, preserveExplicitEdgeLinks: true);
            ReindexQueueList(candidate, _stationClock, _audioEngine.RemainingMs);
            committedVersion = await _repository.SaveQueueWithVersionAsync(
                candidate,
                markRestoredDeletedIds: new[] { deleted.Id },
                auditLog: ("QUEUE_RESTORE", $"Restored deleted item '{deleted.Title}' above position #{insertAt + 1}", "Playlist", deleted.Id, operatedBy),
                updatedBy: operatedBy,
                ct: ct);

            _queue = candidate;
            _rundownVersion = Math.Max(_rundownVersion, committedVersion);
            committedQueue = _queue.ToList();
            lastStopped = _lastStoppedItem;
        }
        finally
        {
            _queueLock.Release();
        }

        var snapshot = await BuildRundownSnapshotFromQueueAsync(committedQueue, committedVersion, lastStopped, ct);
        RundownUpdated?.Invoke(this, snapshot);
        QueueUpdated?.Invoke(this, committedQueue);
        BroadcastTelemetry();
        return (true, $"Restored '{deleted.Title}' at position #{targetZeroBasedIndex + 1}.");
    }

    public async Task ReorderQueueItemAsync(string queueItemId, int newZeroBasedIndex, CancellationToken ct = default)
    {
        await ExecuteRundownCommandAsync(new RundownCommandRequestDto
        {
            Command = RundownCommandType.Reorder,
            TargetItemId = queueItemId,
            PositionMode = RundownInsertPositionMode.AtIndex,
            TargetZeroBasedIndex = Math.Max(0, newZeroBasedIndex),
            OperatedBy = "STUDIO_OP"
        }, UserRole.Administrator, "STUDIO_OP", ct);
    }

    public Task<QueueReplacementResultDto> LoadPlaylistIntoQueueAsync(
        string playlistId,
        bool replaceExisting = false,
        CancellationToken ct = default) =>
        LoadPlaylistIntoQueueAsync(
            playlistId,
            replaceExisting ? QueueReplacementPolicy.ReplaceUnlockedPreserveProtectedAndVoiceTracks : QueueReplacementPolicy.Append,
            "STUDIO_OP",
            ct);

    public async Task<QueueReplacementResultDto> LoadPlaylistIntoQueueAsync(
        string playlistId,
        QueueReplacementPolicy policy,
        string operatedBy = "STUDIO_OP",
        CancellationToken ct = default)
    {
        var res = await ExecuteRundownCommandAsync(new RundownCommandRequestDto
        {
            Command = RundownCommandType.LoadPlaylist,
            PlaylistId = playlistId,
            ReplacementPolicy = policy,
            OperatedBy = operatedBy
        }, UserRole.Administrator, operatedBy, ct);
        return res.Replacement ?? new QueueReplacementResultDto
        {
            Ok = res.Ok,
            Message = res.Message,
            PolicyUsed = policy
        };
    }

    public Task<QueueReplacementResultDto> EnqueueGeneratedClockItemsAsync(
        IReadOnlyList<QueueItemDto> items,
        bool replaceExisting = false,
        CancellationToken ct = default) =>
        EnqueueGeneratedClockItemsAsync(
            items,
            replaceExisting ? QueueReplacementPolicy.ReplaceUnlockedPreserveProtectedAndVoiceTracks : QueueReplacementPolicy.Append,
            "STUDIO_OP",
            ct);

    public async Task<QueueReplacementResultDto> EnqueueGeneratedClockItemsAsync(
        IReadOnlyList<QueueItemDto> items,
        QueueReplacementPolicy policy,
        string operatedBy = "STUDIO_OP",
        CancellationToken ct = default)
    {
        var res = await ExecuteRundownCommandAsync(new RundownCommandRequestDto
        {
            Command = RundownCommandType.ApplyFormatClock,
            ClockGeneratedItems = items.ToList(),
            ReplacementPolicy = policy,
            OperatedBy = operatedBy
        }, UserRole.Administrator, operatedBy, ct);
        return res.Replacement ?? new QueueReplacementResultDto
        {
            Ok = res.Ok,
            Message = res.Message,
            PolicyUsed = policy
        };
    }

    public async Task<int> ReconcileCancelledEventsFromQueueAsync(
        IReadOnlyCollection<string>? removedQueueItemIds,
        IReadOnlyCollection<string>? cancelledEventIds = null,
        CancellationToken ct = default)
    {
        if ((removedQueueItemIds == null || removedQueueItemIds.Count == 0) &&
            (cancelledEventIds == null || cancelledEventIds.Count == 0))
        {
            return 0;
        }

        var idSet = removedQueueItemIds != null
            ? new HashSet<string>(removedQueueItemIds, StringComparer.Ordinal)
            : new HashSet<string>(StringComparer.Ordinal);
        var eventSet = cancelledEventIds != null
            ? new HashSet<string>(cancelledEventIds, StringComparer.Ordinal)
            : new HashSet<string>(StringComparer.Ordinal);

        int removedCount = 0;
        List<QueueItemDto>? snapshot = null;

        await _queueLock.WaitAsync(ct);
        try
        {
            string? activeId = _audioEngine.CurrentItem?.Id;
            string? activeEvId = _audioEngine.CurrentItem?.ScheduleEventId;

            removedCount = _queue.RemoveAll(q =>
            {
                if (q.IsCurrentPlaying ||
                    (!string.IsNullOrEmpty(activeId) && string.Equals(q.Id, activeId, StringComparison.Ordinal)) ||
                    (!string.IsNullOrEmpty(activeEvId) && !string.IsNullOrEmpty(q.ScheduleEventId) && string.Equals(q.ScheduleEventId, activeEvId, StringComparison.Ordinal)))
                {
                    return false;
                }

                return idSet.Contains(q.Id) ||
                       (!string.IsNullOrWhiteSpace(q.ScheduleEventId) && eventSet.Contains(q.ScheduleEventId));
            });

            if (removedCount > 0)
            {
                ReindexQueuePositions();
                long committedVer = await _repository.SaveQueueWithVersionAsync(_queue, updatedBy: "SCHEDULER", ct: ct);
                _rundownVersion = Math.Max(_rundownVersion, committedVer);
                snapshot = _queue.ToList();
            }
        }
        finally
        {
            _queueLock.Release();
        }

        if (snapshot != null)
        {
            var rundownSnap = await BuildRundownSnapshotFromQueueAsync(snapshot, Math.Max(_rundownVersion, _repository.LastCommittedRundownVersion), _lastStoppedItem, ct);
            RundownUpdated?.Invoke(this, rundownSnap);
            QueueUpdated?.Invoke(this, snapshot);
            BroadcastTelemetry();
            _ = PreCueHeadOfQueueAsync();
        }
        else if (cancelledEventIds != null && cancelledEventIds.Count > 0)
        {
            await PublishRundownSnapshotAsync(ct);
        }

        return removedCount;
    }

    public void NotifyOperatorStopped()
    {
        _hasOperatorStartedAutomation = false;
        if (_audioEngine.CurrentItem != null)
        {
            _lastStoppedItem = _audioEngine.CurrentItem;
            _ = _repository.SaveLastStoppedNowPlayingAsync(_lastStoppedItem, "STUDIO_OP");
        }
    }

    public async Task ClearAllOperationalAndDemoRecordsAsync(CancellationToken ct = default)
    {
        _hasOperatorStartedAutomation = false;
        _lastStoppedItem = null;
        await _audioEngine.StopAsync(0, PlaybackRecordStatus.Interrupted, ct);
        await _audioEngine.StopAllCartsAsync(0, ct);
        await _audioEngine.StopPrelistenAsync(ct);

        List<QueueItemDto> snapshot;
        await _queueLock.WaitAsync(ct);
        try
        {
            _queue.Clear();
            await _repository.PurgeAllOperationalAndDemoRecordsAsync(ct);
            _rundownVersion = await _repository.SaveQueueWithVersionAsync(_queue, updatedBy: "STUDIO_OP", ct: ct);
            snapshot = _queue.ToList();
        }
        finally
        {
            _queueLock.Release();
        }

        var rundownSnap = await BuildRundownSnapshotFromQueueAsync(snapshot, _rundownVersion, null, ct);
        RundownUpdated?.Invoke(this, rundownSnap);
        QueueUpdated?.Invoke(this, snapshot);
        BroadcastTelemetry();
    }

    private async Task PreCueHeadOfQueueAsync()
    {
        try
        {
            QueueItemDto? head = null;
            await _queueLock.WaitAsync();
            try { head = _queue.FirstOrDefault(); }
            finally { _queueLock.Release(); }

            if (head != null && !head.FilePath.StartsWith("rotator://", StringComparison.OrdinalIgnoreCase))
            {
                int? vtOverlapLead = null;
                if (head.IsVoiceTrack)
                {
                    var vtSession = await _repository.GetVoiceTrackSessionByPlaylistEntryAsync(head.Id);
                    if (vtSession?.Transition is { PrevToVtOverlapMs: > 0 } tr)
                    {
                        vtOverlapLead = (int)Math.Clamp(tr.PrevToVtOverlapMs, 0, 15000);
                    }
                }
                _audioEngine.ConfigureUpcomingTransitionOverlap(vtOverlapLead);
                await _audioEngine.PreCueNextItemAsync(head);
            }
            else
            {
                _audioEngine.ConfigureUpcomingTransitionOverlap(null);
            }
        }
        catch { }
    }

    public async Task PlayNextFromQueueAsync(bool crossfade = false, CancellationToken ct = default)
    {
        _hasOperatorStartedAutomation = true;
        while (true)
        {
            QueueItemDto? nextItem = null;
            List<QueueItemDto>? dequeuedSnapshot = null;
            long dequeuedVersion = _rundownVersion;

            // Honour Repeat Track mode when active
            if (RepeatTrackEnabled && _audioEngine.CurrentItem != null)
            {
                nextItem = _audioEngine.CurrentItem with { Id = Guid.NewGuid().ToString("N") };
            }
            else
            {
                await _queueLock.WaitAsync(ct);
                try
                {
                    if (_queue.Count == 0 && RepeatPlaylistEnabled)
                    {
                        await RefillQueueFromFallbackPlaylistLockedAsync(ct);
                    }

                    if (_queue.Count > 0)
                    {
                        var candidate = _queue.ToList();
                        nextItem = candidate[0];
                        candidate.RemoveAt(0);
                        RefreshVoiceTrackAdjacencyLinks(candidate, _audioEngine.CurrentItem?.MediaId, preserveExplicitEdgeLinks: true);
                        ReindexQueueList(candidate, _stationClock, _audioEngine.RemainingMs);
                        dequeuedVersion = await _repository.SaveQueueWithVersionAsync(candidate, updatedBy: "PLAYOUT", ct: ct);
                        _queue = candidate;
                        _rundownVersion = Math.Max(_rundownVersion, dequeuedVersion);
                        dequeuedSnapshot = _queue.ToList();
                    }
                }
                finally
                {
                    _queueLock.Release();
                }

                if (dequeuedSnapshot != null)
                {
                    var snap = await BuildRundownSnapshotFromQueueAsync(dequeuedSnapshot, dequeuedVersion, _lastStoppedItem, ct);
                    RundownUpdated?.Invoke(this, snap);
                    QueueUpdated?.Invoke(this, dequeuedSnapshot);
                }
            }

            if (nextItem == null)
            {
                BroadcastTelemetry();
                return;
            }

            if (await PlayResolvedQueueItemAsync(nextItem, crossfade, ct))
                return;
        }
    }

    private async Task<bool> PlayResolvedQueueItemAsync(QueueItemDto nextItem, bool crossfade, CancellationToken ct)
    {
        try
        {
            if (nextItem.IsVoiceTrack && (!nextItem.HasSavedVoiceTrack || string.IsNullOrWhiteSpace(nextItem.FilePath)))
            {
                _activeAlerts["VT_UNRECORDED"] = $"Skipped unrecorded Voice Track placeholder '{nextItem.Title}'.";
                await _repository.RecordActivityLogAsync("PLAYOUT", "Scheduler", "VT_UNRECORDED_SKIP",
                    $"Skipped unrecorded Voice Track placeholder '{nextItem.Title}' (ID {nextItem.Id}).",
                    "VoiceTrack", nextItem.Id, ct);
                if (!string.IsNullOrWhiteSpace(nextItem.ScheduleEventId))
                {
                    await _repository.UpdateScheduleEventStatusAsync(nextItem.ScheduleEventId, PlaybackRecordStatus.Skipped, null, "Voice track unrecorded.", ct);
                }
                return false;
            }

            // 1. On-air Rotator resolution & Date/Window restriction enforcement
            var extended = await _repository.GetMediaExtendedByIdAsync(nextItem.MediaId, ct);
            if (extended != null)
            {
                var nowUtc = DateTime.UtcNow;
                if ((extended.StartDateUtc.HasValue && nowUtc < extended.StartDateUtc.Value) ||
                    (extended.StopDateUtc.HasValue && nowUtc > extended.StopDateUtc.Value))
                {
                    await _repository.RecordActivityLogAsync("PLAYOUT", "Scheduler", "RESTRICTION_SKIP",
                        $"Skipped '{nextItem.Title}' outside valid air dates ({extended.StartDateUtc:yyyy-MM-dd}..{extended.StopDateUtc:yyyy-MM-dd})",
                        "Media", nextItem.MediaId, ct);
                    return false;
                }

                if (extended.AssetType == MediaAssetType.Rotator || nextItem.FilePath.StartsWith("rotator://", StringComparison.OrdinalIgnoreCase))
                {
                    var resolved = await _repository.ResolveNextRotatorMemberAsync(extended.Id, ct);
                    if (resolved == null)
                    {
                        _activeAlerts["ROTATOR_EMPTY"] = $"Rotator '{nextItem.Title}' has no eligible playable members.";
                        await _repository.RecordErrorLogAsync("WARNING", "PlayoutOrchestrator", $"Rotator '{nextItem.Title}' resolved no playable member.", null, ct);
                        return false;
                    }

                    nextItem = nextItem with
                    {
                        MediaId = resolved.Id,
                        MediaNumber = resolved.MediaNumber,
                        Title = resolved.Title,
                        Artist = resolved.Artist,
                        CategoryName = resolved.CategoryName,
                        FilePath = resolved.FilePath,
                        DurationMs = resolved.DurationMs,
                        CustomStartMs = resolved.CueInMs,
                        CustomEndMs = resolved.CueOutMs,
                        EomMs = resolved.EomMs,
                        FadeInMs = resolved.FadeInMs,
                        FadeOutMs = resolved.FadeOutMs,
                        TrackGainDb = resolved.TrackGainDb,
                        AddedBy = $"ROTATOR:{extended.MediaNumber}"
                    };
                }
                else if (nextItem.EomMs == 0 && extended.EomMs > 0)
                {
                    nextItem = nextItem with
                    {
                        EomMs = extended.EomMs,
                        FadeInMs = nextItem.FadeInMs > 0 ? nextItem.FadeInMs : extended.FadeInMs,
                        FadeOutMs = nextItem.FadeOutMs > 0 ? nextItem.FadeOutMs : extended.FadeOutMs
                    };
                }
            }

            // 2. Voice-Track SEG Transition execution (non-destructive overlap & fades across Pre-Cut -> VT -> Post-Cut)
            int? customCrossfadeMs = null;
            int? outgoingFadeOutMs = null;
            var outgoingPendingVt = _activeVtPostTransition;
            _activeVtPostTransition = null;

            if (nextItem.IsVoiceTrack)
            {
                var vtSession = await _repository.GetVoiceTrackSessionByPlaylistEntryAsync(nextItem.Id, ct);
                if (vtSession?.Transition != null)
                {
                    var tr = vtSession.Transition;
                    customCrossfadeMs = (int)Math.Clamp(tr.PrevToVtOverlapMs, 0, 15000);
                    outgoingFadeOutMs = tr.PrevFadeOutMs > 0 ? tr.PrevFadeOutMs : null;
                    nextItem = nextItem with
                    {
                        CustomStartMs = tr.VtStartOffsetMs,
                        CustomEndMs = tr.VtEndOffsetMs > tr.VtStartOffsetMs ? tr.VtEndOffsetMs : nextItem.CustomEndMs,
                        FadeInMs = tr.VtFadeInMs,
                        FadeOutMs = tr.VtFadeOutMs,
                        CrossfadeMs = (int)Math.Clamp(tr.VtToNextOverlapMs, 0, 15000)
                    };
                    _activeVtPostTransition = tr;
                }
            }
            else if (outgoingPendingVt != null && _audioEngine.CurrentItem?.IsVoiceTrack == true)
            {
                customCrossfadeMs = (int)Math.Clamp(outgoingPendingVt.VtToNextOverlapMs, 0, 15000);
                outgoingFadeOutMs = outgoingPendingVt.VtFadeOutMs > 0 ? outgoingPendingVt.VtFadeOutMs : null;
                if (outgoingPendingVt.NextFadeInMs > 0)
                {
                    nextItem = nextItem with { FadeInMs = outgoingPendingVt.NextFadeInMs };
                }
            }

            await _audioEngine.PlayItemAsync(nextItem, crossfadeFromActive: crossfade, customCrossfadeMs: customCrossfadeMs, outgoingFadeOutMs: outgoingFadeOutMs, cancellationToken: ct);
            _activeAlerts.TryRemove("PLAYBACK_ERROR", out _);
            _activeAlerts.TryRemove("ROTATOR_EMPTY", out _);
            BroadcastTelemetry();

            // 3. Pre-cue next queue item in RAM for zero-latency transition
            _ = PreCueHeadOfQueueAsync();
            return true;
        }
        catch (Exception ex)
        {
            // Pre-flight or decoder error: log failure and immediately advance to the next valid item in queue
            _activeAlerts["PLAYBACK_ERROR"] = $"Skipped invalid file '{nextItem.Title}': {ex.Message}";
            await _repository.RecordErrorLogAsync("ERROR", "PlayoutOrchestrator", $"Failed playing '{nextItem.Title}'", ex.ToString(), ct);
            if (!string.IsNullOrWhiteSpace(nextItem.ScheduleEventId))
            {
                await _repository.UpdateScheduleEventStatusAsync(nextItem.ScheduleEventId, PlaybackRecordStatus.Failed, null, ex.Message, ct);
            }
            return false;
        }
    }

    public async Task PlaySpecificQueueItemNowAsync(string queueItemId, bool crossfade = true, CancellationToken ct = default)
    {
        await ExecuteRundownCommandAsync(new RundownCommandRequestDto
        {
            Command = RundownCommandType.PlayNow,
            TargetItemId = queueItemId,
            Crossfade = crossfade,
            OperatedBy = "STUDIO_OP"
        }, UserRole.Administrator, "STUDIO_OP", ct);
    }

    public async Task<(bool Ok, string Message)> UpdateQueueItemVoiceTrackMediaAsync(
        string queueItemId,
        MediaItemDto savedMedia,
        VoiceTrackSessionDto session,
        CancellationToken ct = default)
    {
        bool updated = false;
        await _queueLock.WaitAsync(ct);
        try
        {
            int idx = _queue.FindIndex(q => q.Id == queueItemId);
            if (idx >= 0)
            {
                var existing = _queue[idx];
                _queue[idx] = existing with
                {
                    MediaId = savedMedia.Id,
                    MediaNumber = savedMedia.MediaNumber,
                    Title = savedMedia.Title,
                    Artist = savedMedia.Artist,
                    CategoryName = "Voice Tracks",
                    FilePath = savedMedia.FilePath,
                    DurationMs = savedMedia.DurationMs,
                    CustomStartMs = savedMedia.CueInMs,
                    CustomEndMs = savedMedia.CueOutMs,
                    CrossfadeMs = (int)Math.Clamp(session.Transition?.VtToNextOverlapMs ?? 1200, 0, 10000),
                    IsVoiceTrack = true,
                    HasSavedVoiceTrack = true,
                    VoiceTrackSessionId = session.Id,
                    VoiceTrackDistributionStatus = session.DistributionStatus.ToString(),
                    IsMissing = false
                };
                long committedVer = await _repository.SaveQueueWithVersionAsync(_queue, updatedBy: "VOICE_TRACKER", ct: ct);
                _rundownVersion = Math.Max(_rundownVersion, committedVer);
                updated = true;
            }
        }
        finally
        {
            _queueLock.Release();
        }

        if (updated)
        {
            var queueSnap = await GetQueueSnapshotAsync(ct);
            await PublishRundownSnapshotAsync(ct);
            QueueUpdated?.Invoke(this, queueSnap);
            BroadcastTelemetry();
            return (true, "Playlist voice-track entry updated.");
        }

        return (false, "Voice-track entry is no longer in the live queue (saved to Library and Voice Tracker history).");
    }

    public async Task EnsureAutomatedPlaybackRunningAsync(CancellationToken ct = default)
    {
        if (OperatingMode != OperatingMode.Automated) return;
        if (_audioEngine.Status is PlaybackStatus.Playing or PlaybackStatus.Crossfading or PlaybackStatus.Loading) return;
        if (_audioEngine.IsLiveInputEnabled) return;

        await PlayNextFromQueueAsync(crossfade: false, ct);
    }

    /// <summary>
    /// Periodic tick executed by the background service worker to evaluate scheduled commercial breaks,
    /// programmes, and jingles, and ensure continuous automated playback.
    /// </summary>
    public async Task ExecuteSchedulerTickAsync(DateTime stationLocalNow, CancellationToken ct = default)
    {
        var staleRemovedQueueIds = new List<string>();
        var staleCancelledEventIds = new List<string>();
        var dueActions = await _scheduler.EvaluateDueEventsWithReconciliationAsync(
            stationLocalNow,
            OperatingMode,
            _audioEngine.IsLiveInputEnabled,
            staleRemovedQueueIds,
            staleCancelledEventIds,
            ct);

        if (staleRemovedQueueIds.Count > 0 || staleCancelledEventIds.Count > 0)
        {
            await ReconcileCancelledEventsFromQueueAsync(staleRemovedQueueIds, staleCancelledEventIds, ct);
        }

        var podToQueueFront = new List<QueueItemDto>();
        bool startedImmediateInTick = false;

        foreach (var action in dueActions)
        {
            if (action.Media != null)
            {
                bool isComm = action.Event.EventType.Equals("Commercial", StringComparison.OrdinalIgnoreCase);
                bool isRtms = isComm || action.Schedule.RtmsScheduleId.HasValue;
                var scheduledQueueItem = new QueueItemDto
                {
                    Id = Guid.NewGuid().ToString("N"),
                    MediaId = action.Media.Id,
                    MediaNumber = action.Media.MediaNumber,
                    Title = action.Media.Title,
                    Artist = string.IsNullOrWhiteSpace(action.Schedule.ClientName) ? action.Media.Artist : action.Schedule.ClientName,
                    CategoryName = action.Event.EventType,
                    FilePath = action.Media.FilePath,
                    DurationMs = action.Media.DurationMs,
                    CustomStartMs = action.Media.CueInMs,
                    CustomEndMs = action.Media.CueOutMs,
                    CrossfadeMs = isComm ? 0 : 800,
                    TrackGainDb = action.Media.TrackGainDb,
                    Source = isComm
                        ? PlaybackSourceType.CommercialBreak
                        : PlaybackSourceType.ScheduledEvent,
                    ScheduleEventId = action.Event.Id,
                    ScheduleId = action.Schedule.Id,
                    RtmsScheduleId = action.Schedule.RtmsScheduleId,
                    ClientName = action.Schedule.ClientName,
                    ContractNumber = action.Schedule.ContractNumber,
                    ScheduledTime = action.Event.ScheduledTime,
                    Status = PlaybackRecordStatus.Queued,
                    AddedBy = $"SCHEDULER:{action.Event.ScheduledTime}",
                    LockKind = isRtms ? QueueLockKind.RtmsCommercialLocked : QueueLockKind.LocalScheduled,
                    ItemOrigin = isRtms ? "RTMS" : $"LOCAL_SCHEDULE:{action.Schedule.Id}"
                };

                await _repository.UpdateScheduleEventStatusAsync(action.Event.Id, PlaybackRecordStatus.Queued, null, "Queued by broadcast scheduler", ct);

                bool playImmediately = !startedImmediateInTick &&
                    OperatingMode == OperatingMode.Automated &&
                    !_audioEngine.IsLiveInputEnabled &&
                    (action.Event.InterruptPolicy is ScheduleInterruptPolicy.HardTimeInterrupt or ScheduleInterruptPolicy.SoftCrossfadeAtScheduledTime ||
                     _audioEngine.Status == PlaybackStatus.Stopped);

                if (playImmediately)
                {
                    startedImmediateInTick = true;
                    bool crossfade = action.Event.InterruptPolicy == ScheduleInterruptPolicy.SoftCrossfadeAtScheduledTime;
                    await _audioEngine.PlayItemAsync(scheduledQueueItem, crossfadeFromActive: crossfade, cancellationToken: ct);
                }
                else
                {
                    // Collect in exact Priority ASC order; batch-insert at index 0 after loop so pod order is preserved
                    podToQueueFront.Add(scheduledQueueItem);
                }
            }
            else if (action.Playlist != null)
            {
                await _repository.UpdateScheduleEventStatusAsync(action.Event.Id, PlaybackRecordStatus.Completed, null, $"Loaded scheduled playlist '{action.Playlist.Name}'", ct);
                await LoadPlaylistIntoQueueAsync(action.Playlist.Id, replaceExisting: false, ct);
            }
        }

        if (podToQueueFront.Count > 0)
        {
            List<QueueItemDto> snapshot;
            long committedVer;
            await _queueLock.WaitAsync(ct);
            try
            {
                var candidate = _queue.ToList();
                candidate.InsertRange(0, podToQueueFront);
                RefreshVoiceTrackAdjacencyLinks(candidate, _audioEngine.CurrentItem?.MediaId, preserveExplicitEdgeLinks: true);
                ReindexQueueList(candidate, _stationClock, _audioEngine.RemainingMs);
                committedVer = await _repository.SaveQueueWithVersionAsync(candidate, updatedBy: "SCHEDULER", ct: ct);
                _queue = candidate;
                _rundownVersion = Math.Max(_rundownVersion, committedVer);
                snapshot = _queue.ToList();
            }
            finally
            {
                _queueLock.Release();
            }

            var rundownSnap = await BuildRundownSnapshotFromQueueAsync(snapshot, committedVer, _lastStoppedItem, ct);
            RundownUpdated?.Invoke(this, rundownSnap);
            QueueUpdated?.Invoke(this, snapshot);
            BroadcastTelemetry();
            _ = PreCueHeadOfQueueAsync();
        }
        else if (dueActions.Count > 0 || _repository.LastCommittedRundownVersion > _rundownVersion)
        {
            await PublishRundownSnapshotAsync(ct);
        }

        // Only auto-start playback inside the periodic scheduler tick if the operator has already started automated playout
        // or if a scheduled event was just triggered.
        if (_hasOperatorStartedAutomation && OperatingMode == OperatingMode.Automated && _audioEngine.Status == PlaybackStatus.Stopped && !_audioEngine.IsLiveInputEnabled)
        {
            await EnsureAutomatedPlaybackRunningAsync(ct);
        }

        // Evaluate automatic broadcast Time Announcer boundaries (:00, :15, :30, :45)
        await EvaluateAutomaticTimeAnnouncementAsync(stationLocalNow, ct);
    }

    public async Task SaveTimeAnnouncerConfigAsync(TimeAnnouncerConfigDto config, string updatedBy = "OPERATOR", CancellationToken ct = default)
    {
        TimeAnnouncerConfig = config;
        string json = System.Text.Json.JsonSerializer.Serialize(config);
        await _repository.SetSettingAsync("TimeAnnouncerConfigJson", json, updatedBy, ct);
        await _repository.RecordActivityLogAsync(updatedBy, "Operator", "UPDATE_TIME_ANNOUNCER",
            $"Updated Time Announcer: Enabled={config.Enabled}, Interval={config.Interval}, Format={(config.Use24HourFormat ? "24h" : "12h")}, Pips={config.IncludePipsBeforeTopOfHour}",
            "TimeAnnouncer", config.Interval.ToString(), ct);
        BroadcastTelemetry();
    }

    public async Task<(string SpokenPhrase, long DurationMs)> TriggerTimeAnnouncementAsync(DateTime? customTime = null, string triggeredBy = "OPERATOR", CancellationToken ct = default)
    {
        DateTime targetTime = customTime ?? _stationClock.Now;
        DateTime startedAtUtc = DateTime.UtcNow;

        var (phrase, filePath, durationMs) = await _audioEngine.PlayTimeAnnouncementAsync(targetTime, TimeAnnouncerConfig, ct);

        TimeAnnouncerConfig = TimeAnnouncerConfig with
        {
            LastAnnouncedSlot = $"{targetTime:HH:mm:ss} ({phrase})"
        };

        var log = new PlaybackLogDto
        {
            Id = Guid.NewGuid().ToString("N"),
            MediaId = "SYSTEM-TIME-ANNOUNCER",
            MediaNumber = $"TIME-{targetTime:HHmm}",
            MediaTitle = $"Time Check: {phrase}",
            MediaArtist = TimeAnnouncerConfig.StationName,
            MediaCategory = "Station IDs",
            ScheduledTime = targetTime.ToString("HH:mm"),
            StartedAtUtc = startedAtUtc,
            EndedAtUtc = startedAtUtc.AddMilliseconds(durationMs),
            PlayedDurationMs = durationMs,
            ExpectedDurationMs = durationMs,
            CompletionStatus = PlaybackRecordStatus.Completed,
            PlaybackSource = PlaybackSourceType.TimeAnnouncement,
            OutputDevice = _audioEngine.ActiveOutputDeviceName
        };

        await _repository.RecordPlaybackLogAsync(log, enqueueRtmsSyncIfCommercial: false, ct);
        PlaybackLogged?.Invoke(this, log);
        BroadcastTelemetry();
        return (phrase, durationMs);
    }

    private async Task EvaluateAutomaticTimeAnnouncementAsync(DateTime stationLocalNow, CancellationToken ct)
    {
        if (!TimeAnnouncerConfig.Enabled || TimeAnnouncerConfig.Interval == TimeAnnouncementInterval.Disabled)
            return;

        if (_audioEngine.IsLiveInputEnabled)
            return;

        // Do not talk over an active commercial spot
        if (_audioEngine.CurrentItem?.Source == PlaybackSourceType.CommercialBreak ||
            string.Equals(_audioEngine.CurrentItem?.CategoryName, "Advertisements", StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        int intervalMin = (int)TimeAnnouncerConfig.Interval;
        if (intervalMin <= 0) return;

        // Trigger within the first 5 seconds of the matching minute boundary (:00, :15, :30, :45)
        if (stationLocalNow.Minute % intervalMin == 0 && stationLocalNow.Second <= 5)
        {
            string minuteKey = stationLocalNow.ToString("yyyyMMdd-HHmm");
            if (_lastAnnouncedMinuteKey != minuteKey)
            {
                _lastAnnouncedMinuteKey = minuteKey;
                await TriggerTimeAnnouncementAsync(stationLocalNow, "AUTO_SCHEDULER", ct);
            }
        }
    }

    private string ComputeNextTimeAnnouncementSummary()
    {
        if (!TimeAnnouncerConfig.Enabled || TimeAnnouncerConfig.Interval == TimeAnnouncementInterval.Disabled)
            return "Disabled";

        var now = _stationClock.Now;
        int intervalMin = (int)TimeAnnouncerConfig.Interval;
        int nextMin = ((now.Minute / intervalMin) + 1) * intervalMin;
        DateTime nextBoundary = nextMin >= 60
            ? new DateTime(now.Year, now.Month, now.Day, now.Hour, 0, 0).AddHours(1)
            : new DateTime(now.Year, now.Month, now.Day, now.Hour, nextMin, 0);

        return $"Next: {nextBoundary:HH:mm} ({TimeAnnouncerConfig.Interval})";
    }

    private async Task RefillQueueFromFallbackPlaylistLockedAsync(CancellationToken ct)
    {
        var playlists = await _repository.GetPlaylistsAsync(ct);
        var fallback = playlists.FirstOrDefault(p => p.IsFallback && p.Items.Count > 0)
                       ?? playlists.FirstOrDefault(p => p.Items.Count > 0);

        if (fallback == null) return;

        var mediaLibrary = (await _repository.GetMediaLibraryAsync(ct: ct)).ToDictionary(m => m.Id, m => m);
        foreach (var pi in fallback.Items)
        {
            if (!mediaLibrary.TryGetValue(pi.MediaId, out var media) || media.IsMissing || !File.Exists(media.FilePath))
                continue;

            _queue.Add(new QueueItemDto
            {
                Id = Guid.NewGuid().ToString("N"),
                MediaId = media.Id,
                MediaNumber = media.MediaNumber,
                Title = media.Title,
                Artist = media.Artist,
                CategoryName = media.CategoryName,
                FilePath = media.FilePath,
                DurationMs = media.DurationMs,
                CustomStartMs = pi.CustomCueInMs,
                CustomEndMs = pi.CustomCueOutMs,
                CrossfadeMs = pi.CrossfadeMs,
                TrackGainDb = media.TrackGainDb,
                Source = PlaybackSourceType.AutomatedPlaylist,
                Status = PlaybackRecordStatus.Queued,
                AddedBy = $"AUTO-ROTATION:{fallback.Name}",
                LockKind = QueueLockKind.None,
                ItemOrigin = $"PLAYLIST:{fallback.Id}"
            });
        }
    }

    private void ReindexQueuePositions()
    {
        DateTime cursor = _stationClock.Now.AddMilliseconds(Math.Max(0, _audioEngine.RemainingMs));
        for (int i = 0; i < _queue.Count; i++)
        {
            var q = _queue[i];
            bool missing = !string.IsNullOrWhiteSpace(q.FilePath) && !File.Exists(q.FilePath);
            string estTime = !string.IsNullOrWhiteSpace(q.ScheduledTime)
                ? q.ScheduledTime
                : cursor.ToString("HH:mm:ss");

            _queue[i] = q with
            {
                Position = i + 1,
                EstimatedAirTime = estTime,
                IsMissing = missing,
                IsCurrentPlaying = false
            };

            long effDur = q.DurationMs > 0 ? Math.Max(500, q.DurationMs - q.CrossfadeMs) : 15000;
            cursor = cursor.AddMilliseconds(effDur);
        }
    }

    private async void OnEnginePlaybackStarted(object? sender, AudioPlaybackStartedEventArgs e)
    {
        try
        {
            var startLog = new PlaybackLogDto
            {
                Id = e.PlaybackEventId,
                MediaId = e.Item.MediaId,
                MediaNumber = e.Item.MediaNumber,
                MediaTitle = e.Item.Title,
                MediaArtist = e.Item.Artist,
                MediaCategory = e.Item.CategoryName,
                ScheduleId = e.Item.ScheduleId,
                ScheduleEventId = e.Item.ScheduleEventId,
                RtmsScheduleId = e.Item.RtmsScheduleId,
                ClientName = e.Item.ClientName,
                ContractNumber = e.Item.ContractNumber,
                ScheduledTime = e.Item.ScheduledTime,
                StartedAtUtc = e.StartedAtUtc,
                ExpectedDurationMs = e.Item.DurationMs,
                CompletionStatus = PlaybackRecordStatus.Started,
                PlaybackSource = e.Item.Source,
                OutputDevice = e.OutputDeviceName
            };

            await _repository.RecordPlaybackLogAsync(startLog, enqueueRtmsSyncIfCommercial: false);
            string trackLine = string.IsNullOrWhiteSpace(e.Item.Artist)
                ? $"[{(e.Item.Position > 0 ? e.Item.Position : 1)}] {e.Item.Title}"
                : $"[{(e.Item.Position > 0 ? e.Item.Position : 1)}] {e.Item.Artist} - {e.Item.Title}";
            await _repository.RecordActivityLogAsync("PLAYOUT", "AudioEngine", "TRACK_PLAY", trackLine, "Media", e.Item.MediaId);
            if (!string.IsNullOrWhiteSpace(e.Item.ScheduleEventId))
            {
                await _repository.UpdateScheduleEventStatusAsync(e.Item.ScheduleEventId, PlaybackRecordStatus.Started, e.PlaybackEventId);
            }

            PlaybackLogged?.Invoke(this, startLog);
            BroadcastTelemetry();
            await PublishRundownSnapshotAsync();
            _ = _nowPlayingExporter.ExportNowPlayingAsync(e.Item, TimeAnnouncerConfig.StationName);
        }
        catch (Exception ex)
        {
            _activeAlerts["ORCHESTRATOR_START_ERR"] = $"Playback start logging error: {ex.Message}";
            try { await _repository.RecordErrorLogAsync("ERROR", "PlayoutOrchestrator", "OnEnginePlaybackStarted failed", ex.ToString()); } catch { }
        }
    }

    private async void OnEnginePlaybackCompleted(object? sender, AudioPlaybackCompletedEventArgs e)
    {
        try
        {
            var finalLog = new PlaybackLogDto
            {
                Id = e.PlaybackEventId,
                MediaId = e.Item.MediaId,
                MediaNumber = e.Item.MediaNumber,
                MediaTitle = e.Item.Title,
                MediaArtist = e.Item.Artist,
                MediaCategory = e.Item.CategoryName,
                ScheduleId = e.Item.ScheduleId,
                ScheduleEventId = e.Item.ScheduleEventId,
                RtmsScheduleId = e.Item.RtmsScheduleId,
                ClientName = e.Item.ClientName,
                ContractNumber = e.Item.ContractNumber,
                ScheduledTime = e.Item.ScheduledTime,
                StartedAtUtc = e.StartedAtUtc,
                EndedAtUtc = e.EndedAtUtc,
                PlayedDurationMs = e.ActualPlayedDurationMs,
                ExpectedDurationMs = e.Item.DurationMs,
                CompletionStatus = e.FinalStatus,
                PlaybackSource = e.Item.Source,
                OutputDevice = e.OutputDeviceName,
                ErrorMessage = e.ErrorMessage
            };

            await _repository.RecordPlaybackLogAsync(finalLog, enqueueRtmsSyncIfCommercial: true);

            if (!string.IsNullOrWhiteSpace(e.Item.ScheduleEventId))
            {
                await _repository.UpdateScheduleEventStatusAsync(e.Item.ScheduleEventId, e.FinalStatus, e.PlaybackEventId, e.ErrorMessage);
            }

            if (e.FinalStatus == PlaybackRecordStatus.Interrupted)
            {
                _lastStoppedItem = e.Item;
                await _repository.SaveLastStoppedNowPlayingAsync(e.Item, "PLAYOUT");
            }

            PlaybackLogged?.Invoke(this, finalLog);
            await PublishRundownSnapshotAsync();

            // If in Automated mode, operator has not stopped playback, and no other track took over, advance immediately
            if (_hasOperatorStartedAutomation &&
                OperatingMode == OperatingMode.Automated &&
                e.FinalStatus == PlaybackRecordStatus.Completed &&
                _audioEngine.Status == PlaybackStatus.Stopped)
            {
                await PlayNextFromQueueAsync(crossfade: false);
            }
            else
            {
                BroadcastTelemetry();
            }
        }
        catch (Exception ex)
        {
            _activeAlerts["ORCHESTRATOR_COMPLETE_ERR"] = $"Track completion handler error: {ex.Message}";
            try { await _repository.RecordErrorLogAsync("ERROR", "PlayoutOrchestrator", "OnEnginePlaybackCompleted failed", ex.ToString()); } catch { }
        }
    }

    private void OnEnginePositionChanged(object? sender, AudioPositionChangedEventArgs e)
    {
        BroadcastTelemetry();
    }

    private async void OnEngineCrossfadePointReached(object? sender, AudioCrossfadeTriggerEventArgs e)
    {
        try
        {
            if (_hasOperatorStartedAutomation && OperatingMode == OperatingMode.Automated)
            {
                await PlayNextFromQueueAsync(crossfade: true);
            }
        }
        catch (Exception ex)
        {
            _activeAlerts["ORCHESTRATOR_XFADE_ERR"] = $"Crossfade transition error: {ex.Message}";
            try { await _repository.RecordErrorLogAsync("ERROR", "PlayoutOrchestrator", "OnEngineCrossfadePointReached failed", ex.ToString()); } catch { }
        }
    }

    private async void OnEngineOutputDeviceStateChanged(object? sender, AudioDeviceStateChangedEventArgs e)
    {
        try
        {
            if (e.SwitchedToBackup)
            {
                _activeAlerts["AUDIO_FAILOVER"] = $"Audio failover active: switched from '{e.PreviousDevice}' to '{e.CurrentDevice}' ({e.Reason})";
            }
            else
            {
                _activeAlerts.TryRemove("AUDIO_FAILOVER", out _);
            }

            await _repository.RecordActivityLogAsync("SYSTEM", "AudioEngine", "AUDIO_DEVICE_CHANGE",
                $"Device changed from '{e.PreviousDevice}' to '{e.CurrentDevice}'. Failover={e.SwitchedToBackup}. Reason: {e.Reason}");
            BroadcastTelemetry();
        }
        catch (Exception ex)
        {
            try { await _repository.RecordErrorLogAsync("ERROR", "PlayoutOrchestrator", "OnEngineOutputDeviceStateChanged failed", ex.ToString()); } catch { }
        }
    }

    private async void OnEngineSilenceDetected(object? sender, SilenceDetectedEventArgs e)
    {
        try
        {
            string alertMsg = $"SILENCE DETECTED ({e.CurrentSilenceDurationSec:F1}s at {e.LevelDb:F1} dBFS).";
            _activeAlerts["SILENCE_ALERT"] = alertMsg;

            string recoveryAction = "Alert raised on studio dashboard.";
            if (AutoFallbackOnSilence && OperatingMode == OperatingMode.Automated && !_audioEngine.IsLiveInputEnabled)
            {
                recoveryAction = "Triggered automatic fallback recovery to next valid track/emergency playlist.";
            }

            _activeSilenceIncident = new SilenceIncidentDto
            {
                Id = Guid.NewGuid().ToString("N"),
                DetectedAtUtc = e.DetectedAtUtc,
                DurationMs = (long)(e.CurrentSilenceDurationSec * 1000),
                ThresholdDb = e.ThresholdDb,
                OperatingMode = OperatingMode,
                ActiveMediaId = _audioEngine.CurrentItem?.MediaId,
                RecoveryActionTaken = recoveryAction
            };

            await _repository.RecordSilenceIncidentAsync(_activeSilenceIncident);

            if (AutoFallbackOnSilence && OperatingMode == OperatingMode.Automated && !_audioEngine.IsLiveInputEnabled)
            {
                await PlayNextFromQueueAsync(crossfade: false);
            }

            BroadcastTelemetry();
        }
        catch (Exception ex)
        {
            try { await _repository.RecordErrorLogAsync("ERROR", "PlayoutOrchestrator", "OnEngineSilenceDetected failed", ex.ToString()); } catch { }
        }
    }

    private async void OnEngineSilenceResolved(object? sender, EventArgs e)
    {
        try
        {
            _activeAlerts.TryRemove("SILENCE_ALERT", out _);
            if (_activeSilenceIncident != null)
            {
                var resolved = _activeSilenceIncident with
                {
                    ResolvedAtUtc = DateTime.UtcNow,
                    DurationMs = (long)(DateTime.UtcNow - _activeSilenceIncident.DetectedAtUtc).TotalMilliseconds
                };
                _activeSilenceIncident = null;
                await _repository.RecordSilenceIncidentAsync(resolved);
            }
            BroadcastTelemetry();
        }
        catch (Exception ex)
        {
            try { await _repository.RecordErrorLogAsync("ERROR", "PlayoutOrchestrator", "OnEngineSilenceResolved failed", ex.ToString()); } catch { }
        }
    }

    public PlaybackTelemetryDto GetCurrentTelemetry()
    {
        var current = _audioEngine.CurrentItem;
        QueueItemDto? next = null;
        if (_queueLock.Wait(0))
        {
            try { next = _queue.FirstOrDefault(); }
            finally { _queueLock.Release(); }
        }
        else
        {
            try { next = _queue.Count > 0 ? _queue[0] : null; } catch { }
        }
        long total = _audioEngine.TotalDurationMs;
        long elapsed = _audioEngine.ElapsedMs;
        double progress = total > 0 ? Math.Clamp((double)elapsed * 100.0 / total, 0.0, 100.0) : 0.0;

        var pfl = _audioEngine.GetPrelistenStatus();
        var alerts = _activeAlerts.Values.ToList();
        if (_audioEngine.IsPflSharingMainOutputDevice && pfl.Status == PlaybackStatus.Playing)
        {
            alerts.Add("PFL / Cue is sharing the Main Program audio output device — assign a separate Headphone Monitor device in Devices.");
        }

        return new PlaybackTelemetryDto
        {
            OperatingMode = OperatingMode,
            Status = _audioEngine.Status,
            ActivePlaybackEventId = _audioEngine.ActivePlaybackEventId,
            NowPlaying = current,
            NextItem = next,
            ElapsedMs = elapsed,
            RemainingMs = _audioEngine.RemainingMs,
            TotalDurationMs = total,
            ProgressPercent = progress,
            LeftLevelDb = _audioEngine.LeftPeakDb,
            RightLevelDb = _audioEngine.RightPeakDb,
            MasterVolumeDb = _audioEngine.MasterVolumeDb,
            IsLiveInputActive = _audioEngine.IsLiveInputEnabled,
            IsTimeAnnouncerEnabled = TimeAnnouncerConfig.Enabled && TimeAnnouncerConfig.Interval != TimeAnnouncementInterval.Disabled,
            NextTimeAnnouncementSummary = ComputeNextTimeAnnouncementSummary(),
            Prelisten = pfl,
            IsSilenceDetected = _activeAlerts.ContainsKey("SILENCE_ALERT"),
            ActiveOutputDevice = _audioEngine.ActiveOutputDeviceName,
            IsUsingBackupOutput = _audioEngine.IsUsingBackupOutput,
            RtmsSyncStatus = RtmsSyncStatus,
            PendingRtmsSyncCount = PendingRtmsSyncCount,
            ServerTimestampUtc = DateTime.UtcNow,
            ActiveAlerts = alerts.ToArray(),
            ActiveCarts = _audioEngine.GetActiveCartPlaybacks()
        };
    }

    public void PublishTelemetryNow() => BroadcastTelemetry();

    private void BroadcastTelemetry()
    {
        TelemetryUpdated?.Invoke(this, GetCurrentTelemetry());
    }

    public void Dispose()
    {
        _audioEngine.PlaybackStarted -= OnEnginePlaybackStarted;
        _audioEngine.PlaybackCompleted -= OnEnginePlaybackCompleted;
        _audioEngine.PositionChanged -= OnEnginePositionChanged;
        _audioEngine.CrossfadePointReached -= OnEngineCrossfadePointReached;
        _audioEngine.OutputDeviceStateChanged -= OnEngineOutputDeviceStateChanged;
        _audioEngine.SilenceDetected -= OnEngineSilenceDetected;
        _audioEngine.SilenceResolved -= OnEngineSilenceResolved;
        _queueLock.Dispose();
    }
}

