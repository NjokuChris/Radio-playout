using KrystalPlayout.Shared;

namespace KrystalPlayout.Desktop;

/// <summary>
/// Single authoritative shared client-side studio state store inside KrystalPlayout.Desktop.
/// Subscribes once to StudioServiceClient SignalR & error streams and broadcasts synchronized
/// state updates to MainWindow and all modular operator UserControls without duplicate polling.
/// </summary>
public sealed class StudioStateStore : IDisposable
{
    private readonly StudioServiceClient _client;
    private readonly SemaphoreSlim _refreshLock = new(1, 1);
    private readonly SemaphoreSlim _logRefreshLock = new(1, 1);
    private readonly StationClock _stationClock = new();
    private readonly object _rundownLock = new();
    private long _rundownVersion;
    private bool _disposed;

    public StudioServiceClient Client => _client;

    public PlaybackTelemetryDto? Telemetry { get; private set; }
    public RundownSnapshotDto? CurrentRundown { get; private set; }
    public long RundownVersion { get { lock (_rundownLock) return _rundownVersion; } }
    public IReadOnlyList<QueueItemDto> LiveQueue { get; private set; } = Array.Empty<QueueItemDto>();
    public PrelistenStatusDto? PrelistenStatus { get; private set; }
    public MediaItemDto? SelectedLibraryAsset { get; private set; }
    public IReadOnlyList<MediaItemDto> MediaLibrary { get; private set; } = Array.Empty<MediaItemDto>();
    public IReadOnlyList<PlaylistDto> StudioPlaylists { get; private set; } = Array.Empty<PlaylistDto>();
    public IReadOnlyList<ScheduleDto> Schedules { get; private set; } = Array.Empty<ScheduleDto>();
    public IReadOnlyList<ScheduleEventDto> ScheduleEvents { get; private set; } = Array.Empty<ScheduleEventDto>();
    public IReadOnlyList<FormatClockDto> FormatClocks { get; private set; } = Array.Empty<FormatClockDto>();
    public IReadOnlyList<PlaybackLogDto> PlaybackLogs { get; private set; } = Array.Empty<PlaybackLogDto>();
    public IReadOnlyList<PlaybackLogDto> TodayPlaybackLogs { get; private set; } = Array.Empty<PlaybackLogDto>();
    public IReadOnlyList<ActivityLogDto> ActivityLogs { get; private set; } = Array.Empty<ActivityLogDto>();
    public IReadOnlyList<AudioDeviceDto> AudioDevices { get; private set; } = Array.Empty<AudioDeviceDto>();
    public TimeAnnouncerConfigDto TimeAnnouncerConfig { get; private set; } = new();
    public string StationTimeZoneId => _stationClock.CurrentTimeZoneId;
    public TimeZoneInfo StationTimeZone => _stationClock.CurrentTimeZone;

    public bool IsConnected { get; private set; }
    public bool GlobalPreviewMode { get; private set; }
    public bool GlobalDeleteMode { get; private set; }
    public string StationName { get; private set; } = "KRYSTAL 99.5 FM";
    public string StationLogoBase64 { get; private set; } = string.Empty;
    public string? LastErrorMessage { get; private set; }
    public string CurrentUsername { get; private set; } = "admin";
    public string CurrentDisplayName { get; private set; } = "Studio Administrator";
    public UserRole CurrentRole { get; private set; } = UserRole.Administrator;

    public event Action<PlaybackTelemetryDto>? TelemetryChanged;
    public event Action<IReadOnlyList<QueueItemDto>>? QueueChanged;
    public event Action<RundownSnapshotDto>? RundownChanged;
    public event Action<PrelistenStatusDto>? PrelistenChanged;
    public event Action<MediaItemDto?>? SelectedLibraryAssetChanged;
    public event Action<IReadOnlyList<MediaItemDto>>? MediaLibraryChanged;
    public event Action<IReadOnlyList<PlaylistDto>>? PlaylistsChanged;
    public event Action<IReadOnlyList<ScheduleDto>, IReadOnlyList<ScheduleEventDto>>? SchedulesChanged;
    public event Action<IReadOnlyList<FormatClockDto>>? FormatClocksChanged;
    public event Action<IReadOnlyList<PlaybackLogDto>, IReadOnlyList<ActivityLogDto>>? LogsChanged;
    public event Action<IReadOnlyList<AudioDeviceDto>>? AudioDevicesChanged;
    public event Action<TimeAnnouncerConfigDto>? TimeAnnouncerConfigChanged;
    public event Action<string>? StationTimeZoneChanged;
    public event Action<DomainStateChangedDto>? DomainStateChanged;
    public event Action<bool>? ConnectionStateChanged;
    public event Action<bool, bool>? GlobalModesChanged;
    public event Action<string>? StationNameChanged;
    public event Action<string>? StationLogoChanged;
    public event Action<string>? StatusErrorOccurred;
    public event Action<string, string, UserRole>? OperatorSessionChanged;

    public StudioStateStore(StudioServiceClient client)
    {
        _client = client ?? throw new ArgumentNullException(nameof(client));

        _client.TelemetryReceived += HandleTelemetryReceived;
        _client.QueueReceived += HandleQueueReceived;
        _client.RundownReceived += HandleRundownReceived;
        _client.PlaybackLogged += HandlePlaybackLogged;
        _client.DomainStateChanged += HandleDomainStateChanged;
        _client.ConnectionStateChanged += HandleConnectionStateChanged;
        _client.ApiErrorOccurred += HandleApiErrorOccurred;
    }

    public void SetStationName(string stationName)
    {
        if (string.IsNullOrWhiteSpace(stationName)) return;
        StationName = stationName.Trim();
        StationNameChanged?.Invoke(StationName);
    }

    public void SetStationLogoBase64(string? logoBase64)
    {
        string normalized = (logoBase64 ?? string.Empty).Trim();
        if (string.Equals(StationLogoBase64, normalized, StringComparison.Ordinal))
            return;
        StationLogoBase64 = normalized;
        StationLogoChanged?.Invoke(StationLogoBase64);
    }

    public bool SetStationTimeZone(string? timeZoneId)
    {
        if (!_stationClock.TrySetTimeZone(timeZoneId))
            return false;

        StationTimeZoneChanged?.Invoke(_stationClock.CurrentTimeZoneId);
        SchedulesChanged?.Invoke(Schedules, ScheduleEvents);
        LogsChanged?.Invoke(PlaybackLogs, ActivityLogs);
        return true;
    }

    public DateTime GetStationNow() => _stationClock.Now;
    public DateTime ToStationLocal(DateTime utcTimestamp) => _stationClock.ToStationLocal(utcTimestamp);
    public string FormatStationLocal(DateTime utcTimestamp, string format = "yyyy-MM-dd HH:mm:ss") =>
        _stationClock.ToStationLocal(utcTimestamp).ToString(format);

    public void SetCurrentRole(UserRole role)
    {
        CurrentRole = role;
        OperatorSessionChanged?.Invoke(CurrentUsername, CurrentDisplayName, CurrentRole);
    }

    public void SetOperatorSession(string username, string displayName, UserRole role)
    {
        CurrentUsername = string.IsNullOrWhiteSpace(username) ? "operator" : username.Trim();
        CurrentDisplayName = string.IsNullOrWhiteSpace(displayName) ? CurrentUsername : displayName.Trim();
        CurrentRole = role;
        OperatorSessionChanged?.Invoke(CurrentUsername, CurrentDisplayName, CurrentRole);
    }

    public void SetSelectedLibraryAsset(MediaItemDto? asset)
    {
        SelectedLibraryAsset = asset;
        SelectedLibraryAssetChanged?.Invoke(asset);
    }

    public void SetGlobalModes(bool previewMode, bool deleteMode)
    {
        GlobalPreviewMode = previewMode;
        GlobalDeleteMode = deleteMode;
        GlobalModesChanged?.Invoke(previewMode, deleteMode);
    }

    public void UpdatePrelistenStatus(PrelistenStatusDto status)
    {
        PrelistenStatus = status;
        PrelistenChanged?.Invoke(status);
    }

    public async Task RefreshAllAsync(CancellationToken ct = default)
    {
        if (_disposed) return;
        await _refreshLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var telemetry = await _client.GetTelemetryAsync(ct).ConfigureAwait(false);
            if (telemetry != null)
            {
                Telemetry = telemetry;
                TelemetryChanged?.Invoke(telemetry);
                if (telemetry.Prelisten != null)
                {
                    PrelistenStatus = telemetry.Prelisten;
                    PrelistenChanged?.Invoke(telemetry.Prelisten);
                }
            }

            var rundown = await _client.GetRundownSnapshotAsync(ct).ConfigureAwait(false);
            if (rundown != null)
            {
                ApplyAuthoritativeRundown(rundown, allowSameVersionRefresh: true);
            }
            else
            {
                var queue = await _client.GetQueueAsync(ct).ConfigureAwait(false);
                LiveQueue = queue;
                QueueChanged?.Invoke(queue);
            }

            var media = await _client.GetMediaAsync(ct: ct).ConfigureAwait(false);
            MediaLibrary = media;
            MediaLibraryChanged?.Invoke(media);

            var playlists = await _client.GetPlaylistsAsync(ct).ConfigureAwait(false);
            StudioPlaylists = playlists;
            PlaylistsChanged?.Invoke(playlists);

            var schedules = await _client.GetSchedulesAsync(ct).ConfigureAwait(false);
            var scheduleEvents = await _client.GetScheduleEventsAsync(ct: ct).ConfigureAwait(false);
            Schedules = schedules;
            ScheduleEvents = scheduleEvents;
            SchedulesChanged?.Invoke(schedules, scheduleEvents);

            var clocks = await _client.GetFormatClocksAsync(ct).ConfigureAwait(false);
            FormatClocks = clocks;
            FormatClocksChanged?.Invoke(clocks);

            var settings = await _client.GetSystemSettingsAsync(ct).ConfigureAwait(false);
            if (settings.TryGetValue("TimeZoneId", out var tzId) && !string.IsNullOrWhiteSpace(tzId))
            {
                if (_stationClock.TrySetTimeZone(tzId))
                    StationTimeZoneChanged?.Invoke(_stationClock.CurrentTimeZoneId);
            }
            if (settings.TryGetValue("StationName", out var stName) && !string.IsNullOrWhiteSpace(stName))
                SetStationName(stName);
            SetStationLogoBase64(settings.TryGetValue("StationLogoBase64", out var stLogo) ? stLogo : string.Empty);

            await RefreshLogsInternalAsync(ct).ConfigureAwait(false);

            var devices = await _client.GetAudioDevicesAsync(ct).ConfigureAwait(false);
            AudioDevices = devices;
            AudioDevicesChanged?.Invoke(devices);

            var timeState = await _client.GetTimeAnnouncerConfigAsync(ct).ConfigureAwait(false);
            if (timeState?.Config != null)
            {
                TimeAnnouncerConfig = timeState.Config;
                TimeAnnouncerConfigChanged?.Invoke(timeState.Config);
            }
        }
        finally
        {
            _refreshLock.Release();
        }
    }

    public async Task RefreshRundownAsync(CancellationToken ct = default, bool forceNotify = false)
    {
        if (_disposed) return;
        var rundown = await _client.GetRundownSnapshotAsync(ct).ConfigureAwait(false);
        if (rundown != null)
        {
            ApplyAuthoritativeRundown(rundown, allowSameVersionRefresh: forceNotify);
        }
    }

    public async Task<RundownCommandResultDto> ExecuteRundownCommandAsync(RundownCommandRequestDto req, CancellationToken ct = default)
    {
        if (_disposed)
            return new RundownCommandResultDto { Ok = false, StatusCode = 0, Message = "Store is disposed." };

        var effectiveReq = req.ExpectedRundownVersion.HasValue || RundownVersion <= 0
            ? req
            : req with { ExpectedRundownVersion = RundownVersion };

        var result = await _client.ExecuteRundownCommandAsync(effectiveReq, ct).ConfigureAwait(false);
        if (result.Snapshot != null)
        {
            ApplyAuthoritativeRundown(result.Snapshot, allowSameVersionRefresh: result.StatusCode == 409);
        }
        return result;
    }

    public async Task RefreshQueueAsync(CancellationToken ct = default)
    {
        if (_disposed) return;
        await RefreshRundownAsync(ct).ConfigureAwait(false);
        if (CurrentRundown == null)
        {
            var queue = await _client.GetQueueAsync(ct).ConfigureAwait(false);
            LiveQueue = queue;
            QueueChanged?.Invoke(queue);
        }
    }

    public async Task RefreshMediaAsync(CancellationToken ct = default)
    {
        if (_disposed) return;
        var media = await _client.GetMediaAsync(ct: ct).ConfigureAwait(false);
        MediaLibrary = media;
        MediaLibraryChanged?.Invoke(media);
    }

    public async Task RefreshPlaylistsAsync(CancellationToken ct = default)
    {
        if (_disposed) return;
        var playlists = await _client.GetPlaylistsAsync(ct).ConfigureAwait(false);
        StudioPlaylists = playlists;
        PlaylistsChanged?.Invoke(playlists);
    }

    public async Task RefreshSchedulesAsync(CancellationToken ct = default)
    {
        if (_disposed) return;
        var schedules = await _client.GetSchedulesAsync(ct).ConfigureAwait(false);
        var events = await _client.GetScheduleEventsAsync(ct: ct).ConfigureAwait(false);
        Schedules = schedules;
        ScheduleEvents = events;
        SchedulesChanged?.Invoke(schedules, events);
    }

    public async Task RefreshFormatClocksAsync(CancellationToken ct = default)
    {
        if (_disposed) return;
        var clocks = await _client.GetFormatClocksAsync(ct).ConfigureAwait(false);
        FormatClocks = clocks;
        FormatClocksChanged?.Invoke(clocks);
    }

    public async Task RefreshStationTimeZoneAsync(CancellationToken ct = default)
    {
        if (_disposed) return;
        var settings = await _client.GetSystemSettingsAsync(ct).ConfigureAwait(false);
        if (settings.TryGetValue("TimeZoneId", out var tzId) && !string.IsNullOrWhiteSpace(tzId))
            SetStationTimeZone(tzId);
        if (settings.TryGetValue("StationName", out var stName) && !string.IsNullOrWhiteSpace(stName))
            SetStationName(stName);
        if (settings.TryGetValue("StationLogoBase64", out var stLogo))
            SetStationLogoBase64(stLogo);
        else
            SetStationLogoBase64(string.Empty);
    }

    public Task RefreshLogsAsync(CancellationToken ct = default) => RefreshLogsInternalAsync(ct);

    public async Task RefreshAudioDevicesAsync(CancellationToken ct = default)
    {
        if (_disposed) return;
        var devices = await _client.GetAudioDevicesAsync(ct).ConfigureAwait(false);
        AudioDevices = devices;
        AudioDevicesChanged?.Invoke(devices);
    }

    private async Task RefreshLogsInternalAsync(CancellationToken ct)
    {
        if (_disposed) return;
        await _logRefreshLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var playback = await _client.GetPlaybackLogsAsync(200, ct).ConfigureAwait(false);
            var stationDate = _stationClock.TodayDateString;
            var today = await _client.GetPlaybackLogsByDateAsync(stationDate, 400, ct).ConfigureAwait(false);
            var activity = await _client.GetActivityLogsAsync(400, ct).ConfigureAwait(false);
            PlaybackLogs = playback;
            TodayPlaybackLogs = today;
            ActivityLogs = activity;
            LogsChanged?.Invoke(playback, activity);
        }
        finally
        {
            _logRefreshLock.Release();
        }
    }

    private void HandleTelemetryReceived(PlaybackTelemetryDto telemetry)
    {
        if (_disposed) return;
        Telemetry = telemetry;
        TelemetryChanged?.Invoke(telemetry);
        if (telemetry.Prelisten != null)
        {
            PrelistenStatus = telemetry.Prelisten;
            PrelistenChanged?.Invoke(telemetry.Prelisten);
        }
    }

    private void HandleRundownReceived(RundownSnapshotDto snapshot)
    {
        if (_disposed || snapshot == null) return;
        ApplyAuthoritativeRundown(snapshot, allowSameVersionRefresh: false);
    }

    private void ApplyAuthoritativeRundown(RundownSnapshotDto snapshot, bool allowSameVersionRefresh)
    {
        lock (_rundownLock)
        {
            if (snapshot.Version < _rundownVersion)
                return;
            if (!allowSameVersionRefresh && CurrentRundown != null && snapshot.Version == _rundownVersion)
                return;

            _rundownVersion = snapshot.Version;
            CurrentRundown = snapshot;
            LiveQueue = snapshot.UpcomingQueue?.ToList() ?? new List<QueueItemDto>();
        }

        RundownChanged?.Invoke(snapshot);
        QueueChanged?.Invoke(LiveQueue);
    }

    private void HandleQueueReceived(List<QueueItemDto> queue)
    {
        if (_disposed) return;
        // When the unified Rundown projection is active, avoid overriding LiveQueue from legacy unversioned pushes;
        // instead refresh the authoritative versioned Rundown snapshot cleanly.
        if (CurrentRundown == null)
        {
            LiveQueue = queue;
            QueueChanged?.Invoke(queue);
        }
        _ = Task.Run(async () =>
        {
            try { await RefreshRundownAsync().ConfigureAwait(false); } catch { }
        });
    }

    private void HandlePlaybackLogged(PlaybackLogDto log)
    {
        if (_disposed) return;
        _ = RefreshLogsSafeAsync();
    }

    private void HandleDomainStateChanged(DomainStateChangedDto change)
    {
        if (_disposed) return;
        DomainStateChanged?.Invoke(change);

        _ = Task.Run(async () =>
        {
            try
            {
                switch (change.Domain.ToLowerInvariant())
                {
                    case "media":
                        await RefreshMediaAsync().ConfigureAwait(false);
                        break;
                    case "playlists":
                    case "voicetracks":
                        await RefreshQueueAsync().ConfigureAwait(false);
                        await RefreshPlaylistsAsync().ConfigureAwait(false);
                        break;
                    case "schedules":
                        await RefreshSchedulesAsync().ConfigureAwait(false);
                        await RefreshStationTimeZoneAsync().ConfigureAwait(false);
                        await RefreshRundownAsync().ConfigureAwait(false);
                        break;
                    case "clocks":
                        await RefreshFormatClocksAsync().ConfigureAwait(false);
                        break;
                    case "settings":
                        await RefreshStationTimeZoneAsync().ConfigureAwait(false);
                        break;
                    case "reconnect":
                        await RefreshAllAsync().ConfigureAwait(false);
                        break;
                }
            }
            catch { }
        });
    }

    private void HandleConnectionStateChanged(bool connected)
    {
        if (_disposed) return;
        IsConnected = connected;
        ConnectionStateChanged?.Invoke(connected);
    }

    private void HandleApiErrorOccurred(string message)
    {
        if (_disposed) return;
        LastErrorMessage = message;
        StatusErrorOccurred?.Invoke(message);
    }

    private async Task RefreshLogsSafeAsync()
    {
        try { await RefreshLogsInternalAsync(CancellationToken.None).ConfigureAwait(false); } catch { }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _client.TelemetryReceived -= HandleTelemetryReceived;
        _client.QueueReceived -= HandleQueueReceived;
        _client.RundownReceived -= HandleRundownReceived;
        _client.PlaybackLogged -= HandlePlaybackLogged;
        _client.DomainStateChanged -= HandleDomainStateChanged;
        _client.ConnectionStateChanged -= HandleConnectionStateChanged;
        _client.ApiErrorOccurred -= HandleApiErrorOccurred;
        _refreshLock.Dispose();
        _logRefreshLock.Dispose();
    }
}
