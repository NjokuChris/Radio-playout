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
            await _repository.SaveQueueAsync(_queue, ct);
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
        if (source != PlaybackSourceType.CommercialBreak)
        {
            await _queueLock.WaitAsync(ct);
            try
            {
                bool alreadyQueued = _queue.Any(q =>
                    !q.IsVoiceTrack &&
                    (string.Equals(q.MediaId, media.Id, StringComparison.OrdinalIgnoreCase) ||
                     (!string.IsNullOrWhiteSpace(media.FilePath) && string.Equals(q.FilePath, media.FilePath, StringComparison.OrdinalIgnoreCase))));
                if (alreadyQueued) return;
            }
            finally
            {
                _queueLock.Release();
            }
        }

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
            Source = source,
            Status = PlaybackRecordStatus.Queued,
            AddedBy = addedBy
        };

        await EnqueueItemInternalAsync(item, insertNext, ct);
    }

    public async Task EnqueueItemInternalAsync(QueueItemDto item, bool insertNext = false, CancellationToken ct = default)
    {
        await _queueLock.WaitAsync(ct);
        try
        {
            if (insertNext && _queue.Count > 0)
            {
                _queue.Insert(0, item);
            }
            else
            {
                _queue.Add(item);
            }

            ReindexQueuePositions();
            await _repository.SaveQueueAsync(_queue, ct);
        }
        finally
        {
            _queueLock.Release();
        }

        QueueUpdated?.Invoke(this, _queue.ToList());
        BroadcastTelemetry();
    }

    public async Task RemoveQueueItemAsync(string queueItemId, string deletedBy = "STUDIO_OP", CancellationToken ct = default)
    {
        QueueItemDto? removed = null;
        await _queueLock.WaitAsync(ct);
        try
        {
            removed = _queue.FirstOrDefault(q => q.Id == queueItemId);
            if (removed == null || removed.IsRtmsLocked) return;

            _queue.RemoveAll(q => q.Id == queueItemId);
            ReindexQueuePositions();
            await _repository.SaveQueueAsync(_queue, ct);
        }
        finally
        {
            _queueLock.Release();
        }

        if (removed != null)
        {
            await _repository.RecordDeletedPlaylistItemAsync(new DeletedPlaylistItemDto
            {
                OriginalItemId = removed.Id,
                PlaylistId = "__ON_AIR__",
                PlaylistDate = _stationClock.TodayDateString,
                OriginalPosition = removed.Position,
                MediaId = removed.MediaId,
                MediaNumber = removed.MediaNumber,
                Title = removed.Title,
                Artist = removed.Artist,
                CategoryName = removed.CategoryName,
                DurationMs = removed.DurationMs,
                CrossfadeMs = removed.CrossfadeMs,
                ScheduledTime = removed.ScheduledTime,
                DeletedBy = deletedBy,
                DeletedAtUtc = DateTime.UtcNow
            }, ct);
            await _repository.RecordActivityLogAsync(deletedBy, "Operator", "QUEUE_DELETE", $"Deleted '{removed.Title}' (pos #{removed.Position})", "Playlist", removed.Id, ct);
        }

        QueueUpdated?.Invoke(this, _queue.ToList());
        BroadcastTelemetry();
    }

    public async Task<(bool Ok, string Message)> JumpQueueItemAsync(string queueItemId, string operatedBy = "STUDIO_OP", CancellationToken ct = default)
    {
        string? jumpedTitle = null;
        await _queueLock.WaitAsync(ct);
        try
        {
            int idx = _queue.FindIndex(q => q.Id == queueItemId);
            if (idx < 0) return (false, "Selected playlist item was not found in the active queue.");
            var item = _queue[idx];
            if (item.IsCurrentPlaying) return (false, "This item is already playing on air.");
            if (item.IsRtmsLocked) return (false, "Locked RTMS commercial/scheduled events cannot be jumped.");
            if (item.IsMissing) return (false, "Missing or unavailable media cannot be jumped to next-to-play.");

            _queue.RemoveAt(idx);
            _queue.Insert(0, item);
            jumpedTitle = item.Title;
            ReindexQueuePositions();
            await _repository.SaveQueueAsync(_queue, ct);
        }
        finally
        {
            _queueLock.Release();
        }

        await _repository.RecordActivityLogAsync(operatedBy, "Operator", "QUEUE_JUMP", $"Jumped '{jumpedTitle}' to Next-to-Play", "Playlist", queueItemId, ct);
        QueueUpdated?.Invoke(this, _queue.ToList());
        BroadcastTelemetry();
        return (true, $"Jumped '{jumpedTitle}' to Next-to-Play.");
    }

    public async Task<(bool Ok, string Message)> MoveQueueItemsAsync(IReadOnlyList<string> queueItemIds, int targetZeroBasedIndex, string operatedBy = "STUDIO_OP", CancellationToken ct = default)
    {
        if (queueItemIds == null || queueItemIds.Count == 0) return (false, "No items selected to move.");
        var movedTitles = new List<string>();
        await _queueLock.WaitAsync(ct);
        try
        {
            var idSet = new HashSet<string>(queueItemIds, StringComparer.OrdinalIgnoreCase);
            var selected = _queue.Where(q => idSet.Contains(q.Id)).ToList();
            if (selected.Count == 0) return (false, "No matching items found in queue.");
            if (selected.Any(q => q.IsRtmsLocked)) return (false, "Selection includes an RTMS-locked scheduled event that cannot be moved.");

            int insertAt = Math.Clamp(targetZeroBasedIndex, 0, _queue.Count);
            int removedBeforeInsert = 0;
            for (int i = 0; i < insertAt && i < _queue.Count; i++)
            {
                if (idSet.Contains(_queue[i].Id)) removedBeforeInsert++;
            }

            _queue.RemoveAll(q => idSet.Contains(q.Id));
            int adjustedIndex = Math.Clamp(insertAt - removedBeforeInsert, 0, _queue.Count);
            _queue.InsertRange(adjustedIndex, selected);
            movedTitles.AddRange(selected.Select(s => s.Title));

            ReindexQueuePositions();
            await _repository.SaveQueueAsync(_queue, ct);
        }
        finally
        {
            _queueLock.Release();
        }

        await _repository.RecordActivityLogAsync(operatedBy, "Operator", "QUEUE_MOVE", $"Moved {movedTitles.Count} item(s) to position #{targetZeroBasedIndex + 1}: {string.Join(", ", movedTitles.Take(3))}", "Playlist", "", ct);
        QueueUpdated?.Invoke(this, _queue.ToList());
        BroadcastTelemetry();
        return (true, $"Moved {movedTitles.Count} item(s) to position #{targetZeroBasedIndex + 1}.");
    }

    public async Task<(bool Ok, string Message)> CopyQueueItemsAsync(IReadOnlyList<string> queueItemIds, int targetZeroBasedIndex, string operatedBy = "STUDIO_OP", CancellationToken ct = default)
    {
        if (queueItemIds == null || queueItemIds.Count == 0) return (false, "No items selected to copy.");
        var copiedTitles = new List<string>();
        await _queueLock.WaitAsync(ct);
        try
        {
            var idSet = new HashSet<string>(queueItemIds, StringComparer.OrdinalIgnoreCase);
            var selected = _queue.Where(q => idSet.Contains(q.Id)).ToList();
            if (selected.Count == 0) return (false, "No matching items found to copy.");
            if (selected.Any(q => q.IsRtmsLocked)) return (false, "Protected RTMS commercial events cannot be duplicated without traffic authorization.");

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
                AddedBy = $"{operatedBy} (COPY)"
            }).ToList();

            int insertAt = Math.Clamp(targetZeroBasedIndex, 0, _queue.Count);
            _queue.InsertRange(insertAt, copies);
            copiedTitles.AddRange(copies.Select(c => c.Title));

            ReindexQueuePositions();
            await _repository.SaveQueueAsync(_queue, ct);
        }
        finally
        {
            _queueLock.Release();
        }

        await _repository.RecordActivityLogAsync(operatedBy, "Operator", "QUEUE_COPY", $"Copied {copiedTitles.Count} item(s) to position #{targetZeroBasedIndex + 1}", "Playlist", "", ct);
        QueueUpdated?.Invoke(this, _queue.ToList());
        BroadcastTelemetry();
        return (true, $"Copied {copiedTitles.Count} item(s) to position #{targetZeroBasedIndex + 1}.");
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
        bool fileMissing = string.IsNullOrWhiteSpace(media.FilePath) || !File.Exists(media.FilePath);
        var item = new QueueItemDto
        {
            Id = Guid.NewGuid().ToString("N"),
            MediaId = media.Id,
            MediaNumber = media.MediaNumber,
            Title = media.Title,
            Artist = media.Artist,
            CategoryName = isVoiceTrack ? "Voice Track" : media.CategoryName,
            FilePath = media.FilePath,
            DurationMs = media.DurationMs,
            CustomStartMs = media.CueInMs,
            CustomEndMs = media.CueOutMs,
            EomMs = media.EomMs,
            FadeInMs = media.FadeInMs,
            FadeOutMs = media.FadeOutMs,
            CrossfadeMs = media.CategoryId == (int)MediaCategoryType.Advertisements ? 0 : _audioEngine.DefaultCrossfadeMs,
            TrackGainDb = media.TrackGainDb,
            Source = source,
            Status = PlaybackRecordStatus.Queued,
            AddedBy = addedBy,
            PlayCount = media.PlayCount,
            LastPlayedUtc = media.LastPlayedUtc,
            IsMissing = fileMissing,
            UnplayableReason = fileMissing ? "Media file missing on disk" : null,
            IsVoiceTrack = isVoiceTrack,
            LinkedPrevMediaId = linkedPrevMediaId,
            LinkedNextMediaId = linkedNextMediaId
        };

        await _queueLock.WaitAsync(ct);
        try
        {
            if (!isVoiceTrack && source != PlaybackSourceType.CommercialBreak)
            {
                bool alreadyQueued = _queue.Any(q =>
                    !q.IsVoiceTrack &&
                    (string.Equals(q.MediaId, media.Id, StringComparison.OrdinalIgnoreCase) ||
                     (!string.IsNullOrWhiteSpace(media.FilePath) && string.Equals(q.FilePath, media.FilePath, StringComparison.OrdinalIgnoreCase))));
                if (alreadyQueued)
                {
                    return (false, $"'{media.Title}' is already in the active playlist queue (duplicate prevented).");
                }
            }

            int insertAt = Math.Clamp(targetZeroBasedIndex, 0, _queue.Count);
            _queue.Insert(insertAt, item);
            ReindexQueuePositions();
            await _repository.SaveQueueAsync(_queue, ct);
        }
        finally
        {
            _queueLock.Release();
        }

        string action = isVoiceTrack ? "VOICE_TRACK_INSERT" : "QUEUE_INSERT";
        await _repository.RecordActivityLogAsync(addedBy, "Operator", action, $"Inserted '{media.Title}' at position #{targetZeroBasedIndex + 1}", isVoiceTrack ? "VoiceTrack" : "Playlist", item.Id, ct);
        QueueUpdated?.Invoke(this, _queue.ToList());
        BroadcastTelemetry();
        return (true, $"Inserted '{media.Title}' at position #{targetZeroBasedIndex + 1}.");
    }

    public async Task<(bool Ok, string Message)> RestoreDeletedPlaylistItemAsync(string deletedItemId, int targetZeroBasedIndex, string operatedBy = "STUDIO_OP", CancellationToken ct = default)
    {
        var deletedList = await _repository.GetDeletedPlaylistItemsAsync(200, ct);
        var deleted = deletedList.FirstOrDefault(d => d.Id == deletedItemId);
        if (deleted == null) return (false, "Deleted item record not found or already restored.");

        var media = await _repository.GetMediaByIdAsync(deleted.MediaId, ct);
        if (media == null) return (false, $"Referenced media asset '{deleted.Title}' no longer exists in the library.");

        var (ok, msg) = await InsertMediaAtPositionAsync(media, targetZeroBasedIndex, PlaybackSourceType.LiveAssistManual, false, null, null, $"{operatedBy} (RESTORED)", ct);
        if (ok)
        {
            await _repository.MarkDeletedItemRestoredAsync(deleted.Id, ct);
            await _repository.RecordActivityLogAsync(operatedBy, "Operator", "QUEUE_RESTORE", $"Restored deleted item '{deleted.Title}' above position #{targetZeroBasedIndex + 1}", "Playlist", deleted.Id, ct);
        }
        return (ok, ok ? $"Restored '{deleted.Title}' at position #{targetZeroBasedIndex + 1}." : msg);
    }

    public async Task ReorderQueueItemAsync(string queueItemId, int newZeroBasedIndex, CancellationToken ct = default)
    {
        await _queueLock.WaitAsync(ct);
        try
        {
            int idx = _queue.FindIndex(q => q.Id == queueItemId);
            if (idx < 0) return;
            var item = _queue[idx];
            // Protect RTMS-locked scheduled commercial breaks from unauthorized manual displacement
            if (item.IsRtmsLocked) return;

            _queue.RemoveAt(idx);
            int targetIdx = Math.Clamp(newZeroBasedIndex, 0, _queue.Count);
            _queue.Insert(targetIdx, item);
            ReindexQueuePositions();
            await _repository.SaveQueueAsync(_queue, ct);
        }
        finally
        {
            _queueLock.Release();
        }

        QueueUpdated?.Invoke(this, _queue.ToList());
    }

    public async Task LoadPlaylistIntoQueueAsync(string playlistId, bool replaceExisting = false, CancellationToken ct = default)
    {
        var playlists = await _repository.GetPlaylistsAsync(ct);
        var playlist = playlists.FirstOrDefault(p => p.Id == playlistId);
        if (playlist == null) return;

        var mediaLibrary = (await _repository.GetMediaLibraryAsync(ct: ct)).ToDictionary(m => m.Id, m => m);
        var itemsToEnqueue = playlist.Items.ToList();

        if (playlist.ShuffleEnabled && itemsToEnqueue.Count > 1)
        {
            itemsToEnqueue = itemsToEnqueue.OrderBy(_ => Random.Shared.Next()).ToList();
        }

        await _queueLock.WaitAsync(ct);
        try
        {
            if (replaceExisting)
            {
                _queue.Clear();
            }

            foreach (var pi in itemsToEnqueue)
            {
                if (!mediaLibrary.TryGetValue(pi.MediaId, out var media)) continue;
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
                    CustomStartMs = pi.CustomCueInMs > 0 ? pi.CustomCueInMs : media.CueInMs,
                    CustomEndMs = pi.CustomCueOutMs > 0 ? pi.CustomCueOutMs : media.CueOutMs,
                    CrossfadeMs = pi.CrossfadeMs,
                    TrackGainDb = media.TrackGainDb,
                    Source = PlaybackSourceType.AutomatedPlaylist,
                    Status = PlaybackRecordStatus.Queued,
                    AddedBy = $"PLAYLIST:{playlist.Name}"
                });
            }

            ReindexQueuePositions();
            await _repository.SaveQueueAsync(_queue, ct);
        }
        finally
        {
            _queueLock.Release();
        }

        QueueUpdated?.Invoke(this, _queue.ToList());
        BroadcastTelemetry();
    }

    public async Task EnqueueGeneratedClockItemsAsync(IReadOnlyList<QueueItemDto> items, bool replaceExisting = false, CancellationToken ct = default)
    {
        await _queueLock.WaitAsync(ct);
        try
        {
            if (replaceExisting) _queue.Clear();
            _queue.AddRange(items);
            ReindexQueuePositions();
            await _repository.SaveQueueAsync(_queue, ct);
        }
        finally
        {
            _queueLock.Release();
        }
        QueueUpdated?.Invoke(this, _queue.ToList());
        BroadcastTelemetry();
        _ = PreCueHeadOfQueueAsync();
    }

    public void NotifyOperatorStopped()
    {
        _hasOperatorStartedAutomation = false;
    }

    public async Task ClearAllOperationalAndDemoRecordsAsync(CancellationToken ct = default)
    {
        _hasOperatorStartedAutomation = false;
        await _audioEngine.StopAsync(0, PlaybackRecordStatus.Interrupted, ct);
        await _audioEngine.StopAllCartsAsync(0, ct);
        await _audioEngine.StopPrelistenAsync(ct);

        await _queueLock.WaitAsync(ct);
        try
        {
            _queue.Clear();
            await _repository.PurgeAllOperationalAndDemoRecordsAsync(ct);
        }
        finally
        {
            _queueLock.Release();
        }

        QueueUpdated?.Invoke(this, _queue.ToList());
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
                await _audioEngine.PreCueNextItemAsync(head);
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
                        nextItem = _queue[0];
                        _queue.RemoveAt(0);
                        ReindexQueuePositions();
                        await _repository.SaveQueueAsync(_queue, ct);
                    }
                }
                finally
                {
                    _queueLock.Release();
                }

                QueueUpdated?.Invoke(this, _queue.ToList());
            }

            if (nextItem == null)
            {
                BroadcastTelemetry();
                return;
            }

            try
            {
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
                        continue;
                    }

                    if (extended.AssetType == MediaAssetType.Rotator || nextItem.FilePath.StartsWith("rotator://", StringComparison.OrdinalIgnoreCase))
                    {
                        var resolved = await _repository.ResolveNextRotatorMemberAsync(extended.Id, ct);
                        if (resolved == null)
                        {
                            _activeAlerts["ROTATOR_EMPTY"] = $"Rotator '{nextItem.Title}' has no eligible playable members.";
                            await _repository.RecordErrorLogAsync("WARNING", "PlayoutOrchestrator", $"Rotator '{nextItem.Title}' resolved no playable member.", null, ct);
                            continue;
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

                // 2. Voice-Track SEG Transition execution (non-destructive overlap & fades)
                int? customCrossfadeMs = null;
                if (nextItem.IsVoiceTrack)
                {
                    var vtSession = await _repository.GetVoiceTrackSessionByPlaylistEntryAsync(nextItem.Id, ct);
                    if (vtSession?.Transition != null)
                    {
                        var tr = vtSession.Transition;
                        customCrossfadeMs = (int)Math.Clamp(tr.PrevToVtOverlapMs, 0, 15000);
                        nextItem = nextItem with
                        {
                            CustomStartMs = tr.VtStartOffsetMs,
                            CustomEndMs = tr.VtEndOffsetMs > tr.VtStartOffsetMs ? tr.VtEndOffsetMs : nextItem.CustomEndMs,
                            FadeInMs = tr.VtFadeInMs,
                            FadeOutMs = tr.VtFadeOutMs,
                            CrossfadeMs = (int)Math.Clamp(tr.VtToNextOverlapMs, 0, 15000)
                        };
                    }
                }

                await _audioEngine.PlayItemAsync(nextItem, crossfadeFromActive: crossfade, customCrossfadeMs: customCrossfadeMs, cancellationToken: ct);
                _activeAlerts.TryRemove("PLAYBACK_ERROR", out _);
                _activeAlerts.TryRemove("ROTATOR_EMPTY", out _);
                BroadcastTelemetry();

                // 3. Pre-cue next queue item in RAM for zero-latency transition
                _ = PreCueHeadOfQueueAsync();
                return;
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
            }
        }
    }

    public async Task PlaySpecificQueueItemNowAsync(string queueItemId, bool crossfade = true, CancellationToken ct = default)
    {
        QueueItemDto? target = null;
        await _queueLock.WaitAsync(ct);
        try
        {
            int idx = _queue.FindIndex(q => q.Id == queueItemId);
            if (idx >= 0)
            {
                target = _queue[idx];
                _queue.RemoveAt(idx);
                ReindexQueuePositions();
                await _repository.SaveQueueAsync(_queue, ct);
            }
        }
        finally
        {
            _queueLock.Release();
        }

        if (target != null)
        {
            QueueUpdated?.Invoke(this, _queue.ToList());
            await _audioEngine.PlayItemAsync(target, crossfadeFromActive: crossfade, cancellationToken: ct);
            BroadcastTelemetry();
        }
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
                await _repository.SaveQueueAsync(_queue, ct);
                updated = true;
            }
        }
        finally
        {
            _queueLock.Release();
        }

        if (updated)
        {
            QueueUpdated?.Invoke(this, _queue.ToList());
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
        var dueActions = await _scheduler.EvaluateDueEventsAsync(
            stationLocalNow,
            OperatingMode,
            _audioEngine.IsLiveInputEnabled,
            ct);

        var podToQueueFront = new List<QueueItemDto>();
        bool startedImmediateInTick = false;

        foreach (var action in dueActions)
        {
            if (action.Media != null)
            {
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
                    CrossfadeMs = action.Event.EventType.Equals("Commercial", StringComparison.OrdinalIgnoreCase) ? 0 : 800,
                    TrackGainDb = action.Media.TrackGainDb,
                    Source = action.Event.EventType.Equals("Commercial", StringComparison.OrdinalIgnoreCase)
                        ? PlaybackSourceType.CommercialBreak
                        : PlaybackSourceType.ScheduledEvent,
                    ScheduleEventId = action.Event.Id,
                    ScheduleId = action.Schedule.Id,
                    RtmsScheduleId = action.Schedule.RtmsScheduleId,
                    ClientName = action.Schedule.ClientName,
                    ContractNumber = action.Schedule.ContractNumber,
                    ScheduledTime = action.Event.ScheduledTime,
                    Status = PlaybackRecordStatus.Queued,
                    AddedBy = $"SCHEDULER:{action.Event.ScheduledTime}"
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
            await _queueLock.WaitAsync(ct);
            try
            {
                _queue.InsertRange(0, podToQueueFront);
                ReindexQueuePositions();
                await _repository.SaveQueueAsync(_queue, ct);
                snapshot = _queue.ToList();
            }
            finally
            {
                _queueLock.Release();
            }

            QueueUpdated?.Invoke(this, snapshot);
            BroadcastTelemetry();
            _ = PreCueHeadOfQueueAsync();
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
                AddedBy = $"AUTO-ROTATION:{fallback.Name}"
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

            PlaybackLogged?.Invoke(this, finalLog);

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

