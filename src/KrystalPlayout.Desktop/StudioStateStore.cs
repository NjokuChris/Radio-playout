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
    private bool _disposed;

    public StudioServiceClient Client => _client;

    public PlaybackTelemetryDto? Telemetry { get; private set; }
    public IReadOnlyList<QueueItemDto> LiveQueue { get; private set; } = Array.Empty<QueueItemDto>();
    public PrelistenStatusDto? PrelistenStatus { get; private set; }
    public MediaItemDto? SelectedLibraryAsset { get; private set; }
    public IReadOnlyList<MediaItemDto> MediaLibrary { get; private set; } = Array.Empty<MediaItemDto>();
    public IReadOnlyList<PlaylistDto> StudioPlaylists { get; private set; } = Array.Empty<PlaylistDto>();
    public IReadOnlyList<ScheduleDto> Schedules { get; private set; } = Array.Empty<ScheduleDto>();
    public IReadOnlyList<ScheduleEventDto> ScheduleEvents { get; private set; } = Array.Empty<ScheduleEventDto>();
    public IReadOnlyList<PlaybackLogDto> PlaybackLogs { get; private set; } = Array.Empty<PlaybackLogDto>();
    public IReadOnlyList<PlaybackLogDto> TodayPlaybackLogs { get; private set; } = Array.Empty<PlaybackLogDto>();
    public IReadOnlyList<ActivityLogDto> ActivityLogs { get; private set; } = Array.Empty<ActivityLogDto>();
    public IReadOnlyList<AudioDeviceDto> AudioDevices { get; private set; } = Array.Empty<AudioDeviceDto>();
    public TimeAnnouncerConfigDto TimeAnnouncerConfig { get; private set; } = new();

    public bool IsConnected { get; private set; }
    public bool GlobalPreviewMode { get; private set; }
    public bool GlobalDeleteMode { get; private set; }
    public string StationName { get; private set; } = "KRYSTAL 99.5 FM";
    public string? LastErrorMessage { get; private set; }
    public UserRole CurrentRole { get; private set; } = UserRole.Administrator;

    public event Action<PlaybackTelemetryDto>? TelemetryChanged;
    public event Action<IReadOnlyList<QueueItemDto>>? QueueChanged;
    public event Action<PrelistenStatusDto>? PrelistenChanged;
    public event Action<MediaItemDto?>? SelectedLibraryAssetChanged;
    public event Action<IReadOnlyList<MediaItemDto>>? MediaLibraryChanged;
    public event Action<IReadOnlyList<PlaylistDto>>? PlaylistsChanged;
    public event Action<IReadOnlyList<ScheduleDto>, IReadOnlyList<ScheduleEventDto>>? SchedulesChanged;
    public event Action<IReadOnlyList<PlaybackLogDto>, IReadOnlyList<ActivityLogDto>>? LogsChanged;
    public event Action<IReadOnlyList<AudioDeviceDto>>? AudioDevicesChanged;
    public event Action<TimeAnnouncerConfigDto>? TimeAnnouncerConfigChanged;
    public event Action<DomainStateChangedDto>? DomainStateChanged;
    public event Action<bool>? ConnectionStateChanged;
    public event Action<bool, bool>? GlobalModesChanged;
    public event Action<string>? StationNameChanged;
    public event Action<string>? StatusErrorOccurred;

    public StudioStateStore(StudioServiceClient client)
    {
        _client = client ?? throw new ArgumentNullException(nameof(client));

        _client.TelemetryReceived += HandleTelemetryReceived;
        _client.QueueReceived += HandleQueueReceived;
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

    public void SetCurrentRole(UserRole role) => CurrentRole = role;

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

            var queue = await _client.GetQueueAsync(ct).ConfigureAwait(false);
            LiveQueue = queue;
            QueueChanged?.Invoke(queue);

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

    public async Task RefreshQueueAsync(CancellationToken ct = default)
    {
        if (_disposed) return;
        var queue = await _client.GetQueueAsync(ct).ConfigureAwait(false);
        LiveQueue = queue;
        QueueChanged?.Invoke(queue);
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
            var today = await _client.GetPlaybackLogsByDateAsync(DateTime.Now.ToString("yyyy-MM-dd"), 400, ct).ConfigureAwait(false);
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

    private void HandleQueueReceived(List<QueueItemDto> queue)
    {
        if (_disposed) return;
        LiveQueue = queue;
        QueueChanged?.Invoke(queue);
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
        _client.PlaybackLogged -= HandlePlaybackLogged;
        _client.DomainStateChanged -= HandleDomainStateChanged;
        _client.ConnectionStateChanged -= HandleConnectionStateChanged;
        _client.ApiErrorOccurred -= HandleApiErrorOccurred;
        _refreshLock.Dispose();
        _logRefreshLock.Dispose();
    }
}
