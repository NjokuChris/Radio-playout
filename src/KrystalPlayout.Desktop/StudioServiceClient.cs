using System.Net.Http;
using System.Net.Http.Json;
using Microsoft.AspNetCore.SignalR.Client;
using KrystalPlayout.Shared;

namespace KrystalPlayout.Desktop;

/// <summary>
/// Connects the WPF Studio Operator Workstation to the independent Krystal Playout Background Service
/// via REST API + SignalR real-time hub. Automatically reconnects if the service restarts or UI reopens.
/// </summary>
public sealed class StudioServiceClient : IAsyncDisposable
{
    private readonly HttpClient _http;
    private readonly HubConnection _hubConnection;
    private readonly string _baseUrl;

    public bool IsConnected => _hubConnection.State == HubConnectionState.Connected;

    public event Action<PlaybackTelemetryDto>? TelemetryReceived;
    public event Action<List<QueueItemDto>>? QueueReceived;
    public event Action<PlaybackLogDto>? PlaybackLogged;
    public event Action<DomainStateChangedDto>? DomainStateChanged;
    public event Action<bool>? ConnectionStateChanged;

    public StudioServiceClient(string baseUrl = "http://127.0.0.1:5188")
    {
        _baseUrl = baseUrl.TrimEnd('/');
        _http = new HttpClient { BaseAddress = new Uri(_baseUrl), Timeout = TimeSpan.FromSeconds(10) };

        _hubConnection = new HubConnectionBuilder()
            .WithUrl($"{_baseUrl}/hubs/playout")
            .WithAutomaticReconnect(new[] { TimeSpan.Zero, TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(2), TimeSpan.FromSeconds(5) })
            .Build();

        _hubConnection.On<PlaybackTelemetryDto>("TelemetryUpdated", t => TelemetryReceived?.Invoke(t));
        _hubConnection.On<List<QueueItemDto>>("QueueUpdated", q => QueueReceived?.Invoke(q));
        _hubConnection.On<PlaybackLogDto>("PlaybackLogged", l => PlaybackLogged?.Invoke(l));
        _hubConnection.On<DomainStateChangedDto>("DomainStateChanged", d => DomainStateChanged?.Invoke(d));

        _hubConnection.Reconnected += async _ =>
        {
            ConnectionStateChanged?.Invoke(true);
            try
            {
                var telemetry = await GetTelemetryAsync();
                if (telemetry != null) TelemetryReceived?.Invoke(telemetry);
                var queue = await GetQueueAsync();
                QueueReceived?.Invoke(queue);
                DomainStateChanged?.Invoke(new DomainStateChangedDto("reconnect", null, "Reconnected to KrystalPlayoutService", DateTime.UtcNow));
            }
            catch { }
        };

        _hubConnection.Closed += _ =>
        {
            ConnectionStateChanged?.Invoke(false);
            return Task.CompletedTask;
        };
    }

    public async Task<bool> ConnectAsync(CancellationToken ct = default)
    {
        try
        {
            if (_hubConnection.State == HubConnectionState.Disconnected)
            {
                await _hubConnection.StartAsync(ct);
            }
            ConnectionStateChanged?.Invoke(true);
            return true;
        }
        catch
        {
            ConnectionStateChanged?.Invoke(false);
            return false;
        }
    }

    public async Task<PlaybackTelemetryDto?> GetTelemetryAsync() =>
        await _http.GetFromJsonAsync<PlaybackTelemetryDto>("/api/v1/telemetry");

    public async Task<SystemHealthDto?> GetHealthAsync() =>
        await _http.GetFromJsonAsync<SystemHealthDto>("/api/v1/health");

    public async Task<List<QueueItemDto>> GetQueueAsync() =>
        await _http.GetFromJsonAsync<List<QueueItemDto>>("/api/v1/queue") ?? new();

    public async Task<List<MediaItemDto>> GetMediaAsync(string? search = null, int? categoryId = null)
    {
        string url = "/api/v1/media";
        var query = new List<string>();
        if (!string.IsNullOrWhiteSpace(search)) query.Add($"search={Uri.EscapeDataString(search)}");
        if (categoryId.HasValue && categoryId.Value > 0) query.Add($"categoryId={categoryId.Value}");
        if (query.Count > 0) url += "?" + string.Join("&", query);
        return await _http.GetFromJsonAsync<List<MediaItemDto>>(url) ?? new();
    }

    public async Task<MediaItemDto?> ImportMediaFileAsync(MediaItemDto item)
    {
        var res = await _http.PostAsJsonAsync("/api/v1/media", item);
        res.EnsureSuccessStatusCode();
        return await res.Content.ReadFromJsonAsync<MediaItemDto>();
    }

    public async Task DeleteMediaAsync(string mediaId, bool deletePhysicalFile = false) =>
        await _http.DeleteAsync($"/api/v1/media/{mediaId}?deletePhysicalFile={deletePhysicalFile}");

    public async Task PlayAsync() => await _http.PostAsync("/api/v1/playout/play", null);
    public async Task PauseAsync() => await _http.PostAsync("/api/v1/playout/pause", null);
    public async Task StopAsync(int fadeOutMs = 0) => await _http.PostAsync($"/api/v1/playout/stop?fadeOutMs={fadeOutMs}", null);
    public async Task NextAsync(bool crossfade = true) => await _http.PostAsync($"/api/v1/playout/next?crossfade={crossfade}", null);

    public async Task SetModeAsync(OperatingMode mode, string operatorName = "STUDIO_OP") =>
        await _http.PostAsJsonAsync("/api/v1/playout/mode", new { Mode = mode, OperatorName = operatorName });

    public async Task SetVolumeAsync(double masterVolumeDb) =>
        await _http.PostAsJsonAsync("/api/v1/playout/volume", new { MasterVolumeDb = masterVolumeDb });

    public async Task SetLiveInputAsync(bool enabled, string? inputDeviceId = null, double duckDb = -12.0) =>
        await _http.PostAsJsonAsync("/api/v1/playout/live-input", new { Enabled = enabled, InputDeviceId = inputDeviceId, DuckMainDeckDb = duckDb });

    public async Task EnqueueMediaAsync(string mediaId, PlaybackSourceType source = PlaybackSourceType.LiveAssistManual, bool insertNext = false) =>
        await _http.PostAsJsonAsync("/api/v1/queue/enqueue", new { MediaId = mediaId, Source = source, InsertNext = insertNext, AddedBy = "STUDIO_OP" });

    public async Task PlayQueueItemNowAsync(string queueItemId) =>
        await _http.PostAsync($"/api/v1/queue/play-item/{queueItemId}", null);

    public async Task RemoveQueueItemAsync(string queueItemId) =>
        await _http.DeleteAsync($"/api/v1/queue/{queueItemId}");

    public async Task<List<QueueItemDto>> ReorderQueueItemAsync(string queueItemId, int newZeroBasedIndex)
    {
        var res = await _http.PostAsJsonAsync("/api/v1/queue/reorder", new { QueueItemId = queueItemId, NewZeroBasedIndex = newZeroBasedIndex });
        res.EnsureSuccessStatusCode();
        return await res.Content.ReadFromJsonAsync<List<QueueItemDto>>() ?? new();
    }

    public async Task<(bool Ok, string Message)> JumpQueueItemAsync(string queueItemId)
    {
        var res = await _http.PostAsync($"/api/v1/queue/jump/{queueItemId}", null);
        var body = await res.Content.ReadFromJsonAsync<QueueActionResult>();
        return (res.IsSuccessStatusCode && (body?.Ok ?? true), body?.Message ?? res.ReasonPhrase ?? "Done");
    }

    public async Task<(bool Ok, string Message)> MoveQueueItemsAsync(List<string> queueItemIds, int targetZeroBasedIndex, string operatedBy = "STUDIO_OP")
    {
        var res = await _http.PostAsJsonAsync("/api/v1/queue/move-batch", new { QueueItemIds = queueItemIds, TargetZeroBasedIndex = targetZeroBasedIndex, OperatedBy = operatedBy });
        var body = await res.Content.ReadFromJsonAsync<QueueActionResult>();
        return (res.IsSuccessStatusCode && (body?.Ok ?? true), body?.Message ?? res.ReasonPhrase ?? "Done");
    }

    public async Task<(bool Ok, string Message)> CopyQueueItemsAsync(List<string> queueItemIds, int targetZeroBasedIndex, string operatedBy = "STUDIO_OP")
    {
        var res = await _http.PostAsJsonAsync("/api/v1/queue/copy-batch", new { QueueItemIds = queueItemIds, TargetZeroBasedIndex = targetZeroBasedIndex, OperatedBy = operatedBy });
        var body = await res.Content.ReadFromJsonAsync<QueueActionResult>();
        return (res.IsSuccessStatusCode && (body?.Ok ?? true), body?.Message ?? res.ReasonPhrase ?? "Done");
    }

    public async Task<(bool Ok, string Message)> InsertMediaAtPositionAsync(string mediaId, int targetZeroBasedIndex, PlaybackSourceType source = PlaybackSourceType.LiveAssistManual, bool isVoiceTrack = false, string? linkedPrevMediaId = null, string? linkedNextMediaId = null, string addedBy = "STUDIO_OP")
    {
        var res = await _http.PostAsJsonAsync("/api/v1/queue/insert-at", new
        {
            MediaId = mediaId,
            TargetZeroBasedIndex = targetZeroBasedIndex,
            Source = source,
            IsVoiceTrack = isVoiceTrack,
            LinkedPrevMediaId = linkedPrevMediaId,
            LinkedNextMediaId = linkedNextMediaId,
            AddedBy = addedBy
        });
        var body = await res.Content.ReadFromJsonAsync<QueueActionResult>();
        return (res.IsSuccessStatusCode && (body?.Ok ?? true), body?.Message ?? res.ReasonPhrase ?? "Done");
    }

    public async Task<List<DeletedPlaylistItemDto>> GetDeletedPlaylistItemsAsync(int limit = 100) =>
        await _http.GetFromJsonAsync<List<DeletedPlaylistItemDto>>($"/api/v1/queue/deleted?limit={limit}") ?? new();

    public async Task<(bool Ok, string Message)> RestoreDeletedPlaylistItemAsync(string deletedItemId, int targetZeroBasedIndex, string operatedBy = "STUDIO_OP")
    {
        var res = await _http.PostAsJsonAsync("/api/v1/queue/restore", new { DeletedItemId = deletedItemId, TargetZeroBasedIndex = targetZeroBasedIndex, OperatedBy = operatedBy });
        var body = await res.Content.ReadFromJsonAsync<QueueActionResult>();
        return (res.IsSuccessStatusCode && (body?.Ok ?? true), body?.Message ?? res.ReasonPhrase ?? "Done");
    }

    public async Task<List<PlaybackLogDto>> GetPlaybackLogsByDateAsync(string dateYyyyMmDd, int limit = 500) =>
        await _http.GetFromJsonAsync<List<PlaybackLogDto>>($"/api/v1/logs/playback-by-date?date={Uri.EscapeDataString(dateYyyyMmDd)}&limit={limit}") ?? new();

    public async Task<List<MediaCategoryDto>> GetMediaCategoriesAsync() =>
        await _http.GetFromJsonAsync<List<MediaCategoryDto>>("/api/v1/media/categories") ?? new();

    public async Task<LibrarySearchResultDto> SearchMediaLibraryPagedAsync(string? query = null, string sortBy = "title", bool descending = false, int page = 1, int pageSize = 24)
    {
        string url = $"/api/v1/media/search?q={Uri.EscapeDataString(query ?? string.Empty)}&sortBy={Uri.EscapeDataString(sortBy)}&desc={descending.ToString().ToLowerInvariant()}&page={page}&pageSize={pageSize}";
        return await _http.GetFromJsonAsync<LibrarySearchResultDto>(url) ?? new LibrarySearchResultDto();
    }

    public async Task<MediaDeleteSafetyDto> CheckMediaDeletionSafetyAsync(string mediaId) =>
        await _http.GetFromJsonAsync<MediaDeleteSafetyDto>($"/api/v1/media/{Uri.EscapeDataString(mediaId)}/delete-check") ?? new MediaDeleteSafetyDto { CanDelete = false, Reason = "Unable to verify asset dependencies." };

    public async Task<(bool Ok, string Message)> SafeDeleteMediaAssetAsync(string mediaId, bool deletePhysicalFile = false, string operatedBy = "STUDIO_OP", UserRole role = UserRole.Administrator)
    {
        var res = await _http.DeleteAsync($"/api/v1/media/{Uri.EscapeDataString(mediaId)}?deletePhysicalFile={deletePhysicalFile.ToString().ToLowerInvariant()}&operatedBy={Uri.EscapeDataString(operatedBy)}&role={(int)role}");
        try
        {
            var body = await res.Content.ReadFromJsonAsync<QueueActionResult>();
            return (res.IsSuccessStatusCode && (body?.Ok ?? true), body?.Message ?? res.ReasonPhrase ?? "Done");
        }
        catch
        {
            return (res.IsSuccessStatusCode, res.ReasonPhrase ?? "Done");
        }
    }

    public async Task<MediaWaveformDto> GetMediaWaveformAsync(string mediaId, int bins = 240) =>
        await _http.GetFromJsonAsync<MediaWaveformDto>($"/api/v1/media/{Uri.EscapeDataString(mediaId)}/waveform?bins={bins}") ?? new MediaWaveformDto { MediaId = mediaId, ErrorMessage = "Unable to load waveform." };

    public async Task<(bool Ok, string Message)> SaveQuickEditAsync(string mediaId, long cueInMs, long cueOutMs, int fadeInMs, int fadeOutMs, string operatedBy = "STUDIO_OP")
    {
        var res = await _http.PostAsJsonAsync($"/api/v1/media/{Uri.EscapeDataString(mediaId)}/quick-edit", new { CueInMs = cueInMs, CueOutMs = cueOutMs, FadeInMs = fadeInMs, FadeOutMs = fadeOutMs, OperatedBy = operatedBy });
        var body = await res.Content.ReadFromJsonAsync<QueueActionResult>();
        return (res.IsSuccessStatusCode && (body?.Ok ?? true), body?.Message ?? res.ReasonPhrase ?? "Done");
    }

    public async Task<MediaItemDto?> GetMediaExtendedByIdAsync(string mediaId) =>
        await _http.GetFromJsonAsync<MediaItemDto>($"/api/v1/media/{Uri.EscapeDataString(mediaId)}/extended");

    public async Task<List<AudioInputDeviceDto>> GetAudioInputDevicesAsync() =>
        await _http.GetFromJsonAsync<List<AudioInputDeviceDto>>("/api/v1/audio-editor/inputs") ?? new();

    public async Task<RecorderStatusDto> GetRecorderStatusAsync() =>
        await _http.GetFromJsonAsync<RecorderStatusDto>("/api/v1/audio-editor/record/status") ?? new RecorderStatusDto();

    public async Task<RecorderStatusDto> StartRecordingAsync(int deviceIndex, bool armedOnly, double armedThresholdDb = -30.0, bool chaseEnabled = false)
    {
        var res = await _http.PostAsJsonAsync("/api/v1/audio-editor/record/start", new { DeviceIndex = deviceIndex, ArmedOnly = armedOnly, ArmedThresholdDb = armedThresholdDb, ChaseEnabled = chaseEnabled });
        return await res.Content.ReadFromJsonAsync<RecorderStatusDto>() ?? new RecorderStatusDto { ErrorMessage = "Failed to start capture." };
    }

    public async Task<RecorderStatusDto> StopRecordingAsync()
    {
        var res = await _http.PostAsync("/api/v1/audio-editor/record/stop", null);
        return await res.Content.ReadFromJsonAsync<RecorderStatusDto>() ?? new RecorderStatusDto();
    }

    public async Task<RecorderStatusDto> SetRecorderChaseAsync(bool enabled)
    {
        var res = await _http.PostAsync($"/api/v1/audio-editor/record/chase?enabled={enabled.ToString().ToLowerInvariant()}", null);
        return await res.Content.ReadFromJsonAsync<RecorderStatusDto>() ?? new RecorderStatusDto();
    }

    public async Task<NormalizeAudioResultDto> NormalizeAudioAsync(string sourceFilePath, double targetPeakDb = -1.0)
    {
        var res = await _http.PostAsJsonAsync("/api/v1/audio-editor/normalize", new { SourceFilePath = sourceFilePath, TargetPeakDb = targetPeakDb });
        return await res.Content.ReadFromJsonAsync<NormalizeAudioResultDto>() ?? new NormalizeAudioResultDto { Ok = false, Message = "Normalization request failed." };
    }

    public async Task<AutoCueResultDto> DetectAutoCueAsync(string filePath, double thresholdDb = -45.0)
    {
        var res = await _http.PostAsJsonAsync("/api/v1/audio-editor/auto-cue", new { FilePath = filePath, ThresholdDb = thresholdDb });
        return await res.Content.ReadFromJsonAsync<AutoCueResultDto>() ?? new AutoCueResultDto { Ok = false, Message = "Auto-cue analysis failed." };
    }

    public async Task<List<RotatorMemberDto>> GetRotatorMembersAsync(string rotatorId) =>
        await _http.GetFromJsonAsync<List<RotatorMemberDto>>($"/api/v1/audio-editor/rotators/{Uri.EscapeDataString(rotatorId)}/members") ?? new();

    public async Task<List<RotatorMemberDto>> SaveRotatorMembersAsync(string rotatorId, List<RotatorMemberDto> members)
    {
        var res = await _http.PutAsJsonAsync($"/api/v1/audio-editor/rotators/{Uri.EscapeDataString(rotatorId)}/members", members);
        res.EnsureSuccessStatusCode();
        return await res.Content.ReadFromJsonAsync<List<RotatorMemberDto>>() ?? new();
    }

    public async Task<MediaItemDto?> ResolveNextRotatorMemberAsync(string rotatorId)
    {
        var res = await _http.PostAsync($"/api/v1/audio-editor/rotators/{Uri.EscapeDataString(rotatorId)}/resolve", null);
        return res.IsSuccessStatusCode ? await res.Content.ReadFromJsonAsync<MediaItemDto>() : null;
    }

    public async Task<List<PlaylistDto>> GetPlaylistsAsync() =>
        await _http.GetFromJsonAsync<List<PlaylistDto>>("/api/v1/playlists") ?? new();

    public async Task SavePlaylistAsync(PlaylistDto playlist) =>
        await _http.PostAsJsonAsync("/api/v1/playlists", playlist);

    public async Task LoadPlaylistToQueueAsync(string playlistId, bool replace = false) =>
        await _http.PostAsync($"/api/v1/playlists/{playlistId}/load?replace={replace}", null);

    public async Task DeletePlaylistAsync(string playlistId) =>
        await _http.DeleteAsync($"/api/v1/playlists/{playlistId}");

    public async Task<List<ScheduleDto>> GetSchedulesAsync() =>
        await _http.GetFromJsonAsync<List<ScheduleDto>>("/api/v1/schedules") ?? new();

    public async Task SaveScheduleAsync(ScheduleDto schedule) =>
        await _http.PostAsJsonAsync("/api/v1/schedules", schedule);

    public async Task<List<ScheduleEventDto>> GetScheduleEventsAsync(string? date = null) =>
        await _http.GetFromJsonAsync<List<ScheduleEventDto>>($"/api/v1/schedules/events?date={date ?? DateTime.Now.ToString("yyyy-MM-dd")}") ?? new();

    public async Task<List<CartWallItemDto>> GetCartsAsync(int bank = 1) =>
        await _http.GetFromJsonAsync<List<CartWallItemDto>>($"/api/v1/carts?bank={bank}") ?? new();

    public async Task<CartWallItemDto?> SaveCartAsync(CartWallItemDto cart)
    {
        var res = await _http.PostAsJsonAsync("/api/v1/carts", cart);
        res.EnsureSuccessStatusCode();
        return await res.Content.ReadFromJsonAsync<CartWallItemDto>();
    }

    public async Task TriggerCartAsync(string cartId, int bank = 1) =>
        await _http.PostAsync($"/api/v1/carts/{cartId}/trigger?bank={bank}", null);

    public async Task StopAllCartsAsync() =>
        await _http.PostAsync("/api/v1/carts/stop-all", null);

    public async Task StopCartAsync(string cartId, int fadeOutMs = 250) =>
        await _http.PostAsync($"/api/v1/carts/{Uri.EscapeDataString(cartId)}/stop?fadeOutMs={fadeOutMs}", null);

    public async Task<List<CartwallPageDto>> GetCartwallPagesAsync() =>
        await _http.GetFromJsonAsync<List<CartwallPageDto>>("/api/v1/cartwall/pages") ?? new();

    public async Task<(bool Ok, string Message, CartwallPageDto? Page)> CreateCartwallPageAsync(string name, string description = "", string operatedBy = "STUDIO_OP", UserRole role = UserRole.Administrator)
    {
        var res = await _http.PostAsJsonAsync("/api/v1/cartwall/pages", new { Name = name, Description = description, OperatedBy = operatedBy, Role = (int)role });
        var body = await res.Content.ReadFromJsonAsync<CartwallPageActionResult>();
        return (res.IsSuccessStatusCode && (body?.Ok ?? true), body?.Message ?? res.ReasonPhrase ?? "Done", body?.Page);
    }

    public async Task<(bool Ok, string Message)> RenameCartwallPageAsync(string pageId, string newName, string operatedBy = "STUDIO_OP", UserRole role = UserRole.Administrator)
    {
        var res = await _http.PutAsJsonAsync($"/api/v1/cartwall/pages/{Uri.EscapeDataString(pageId)}", new { NewName = newName, OperatedBy = operatedBy, Role = (int)role });
        var body = await res.Content.ReadFromJsonAsync<QueueActionResult>();
        return (res.IsSuccessStatusCode && (body?.Ok ?? true), body?.Message ?? res.ReasonPhrase ?? "Done");
    }

    public async Task<(bool Ok, string Message)> DeleteCartwallPageAsync(string pageId, string operatedBy = "STUDIO_OP", UserRole role = UserRole.Administrator)
    {
        var res = await _http.DeleteAsync($"/api/v1/cartwall/pages/{Uri.EscapeDataString(pageId)}?operatedBy={Uri.EscapeDataString(operatedBy)}&role={(int)role}");
        var body = await res.Content.ReadFromJsonAsync<QueueActionResult>();
        return (res.IsSuccessStatusCode && (body?.Ok ?? true), body?.Message ?? res.ReasonPhrase ?? "Done");
    }

    public async Task<(bool Ok, string Message)> SwapCartwallButtonsAsync(int bankNumber, int slotA, int slotB, string operatedBy = "STUDIO_OP")
    {
        var res = await _http.PostAsJsonAsync("/api/v1/cartwall/buttons/swap", new { BankNumber = bankNumber, SlotA = slotA, SlotB = slotB, OperatedBy = operatedBy });
        var body = await res.Content.ReadFromJsonAsync<QueueActionResult>();
        return (res.IsSuccessStatusCode && (body?.Ok ?? true), body?.Message ?? res.ReasonPhrase ?? "Done");
    }

    public async Task<(bool Ok, string Message)> DeleteCartwallButtonAsync(string cartId, string operatedBy = "STUDIO_OP", UserRole role = UserRole.Administrator)
    {
        var res = await _http.DeleteAsync($"/api/v1/cartwall/buttons/{Uri.EscapeDataString(cartId)}?operatedBy={Uri.EscapeDataString(operatedBy)}&role={(int)role}");
        var body = await res.Content.ReadFromJsonAsync<QueueActionResult>();
        return (res.IsSuccessStatusCode && (body?.Ok ?? true), body?.Message ?? res.ReasonPhrase ?? "Done");
    }

    private sealed record CartwallPageActionResult(bool Ok, string Message, CartwallPageDto? Page);

    public async Task<List<AudioDeviceDto>> GetAudioDevicesAsync() =>
        await _http.GetFromJsonAsync<List<AudioDeviceDto>>("/api/v1/devices") ?? new();

    public async Task SwitchAudioDeviceAsync(AudioDeviceDto device) =>
        await _http.PostAsJsonAsync("/api/v1/devices/switch", device);

    public async Task<List<PlaybackLogDto>> GetPlaybackLogsAsync(int limit = 200) =>
        await _http.GetFromJsonAsync<List<PlaybackLogDto>>($"/api/v1/logs/playback?limit={limit}") ?? new();

    public async Task<List<ActivityLogDto>> GetActivityLogsAsync(int limit = 300) =>
        await _http.GetFromJsonAsync<List<ActivityLogDto>>($"/api/v1/logs/activity?limit={limit}") ?? new();

    public async Task TriggerRtmsSyncAsync() =>
        await _http.PostAsync("/api/v1/rtms/sync", null);

    public async Task<TimeAnnouncerStateResponse?> GetTimeAnnouncerConfigAsync() =>
        await _http.GetFromJsonAsync<TimeAnnouncerStateResponse>("/api/v1/time-announcer/config");

    public async Task<TimeAnnouncerConfigDto?> SaveTimeAnnouncerConfigAsync(TimeAnnouncerConfigDto config)
    {
        var res = await _http.PostAsJsonAsync("/api/v1/time-announcer/config", config);
        res.EnsureSuccessStatusCode();
        return await res.Content.ReadFromJsonAsync<TimeAnnouncerConfigDto>();
    }

    public async Task<TimeAnnouncerTriggerResponse?> TriggerTimeAnnouncementNowAsync()
    {
        var res = await _http.PostAsync("/api/v1/time-announcer/trigger", null);
        res.EnsureSuccessStatusCode();
        return await res.Content.ReadFromJsonAsync<TimeAnnouncerTriggerResponse>();
    }

    // --- Studio Prelisten / PFL (Pre-Fade Listen / Cue) Methods ---
    public async Task<PrelistenStatusDto?> GetPrelistenStatusAsync() =>
        await _http.GetFromJsonAsync<PrelistenStatusDto>("/api/v1/prelisten/status");

    public async Task<PrelistenStatusDto?> StartPrelistenAsync(string mediaId, long? startAtMs = null)
    {
        var res = await _http.PostAsJsonAsync("/api/v1/prelisten/start", new { MediaId = mediaId, StartAtMs = startAtMs });
        res.EnsureSuccessStatusCode();
        return await res.Content.ReadFromJsonAsync<PrelistenStatusDto>();
    }

    public async Task<PrelistenStatusDto?> TogglePausePrelistenAsync()
    {
        var res = await _http.PostAsync("/api/v1/prelisten/pause", null);
        res.EnsureSuccessStatusCode();
        return await res.Content.ReadFromJsonAsync<PrelistenStatusDto>();
    }

    public async Task<PrelistenStatusDto?> StopPrelistenAsync()
    {
        var res = await _http.PostAsync("/api/v1/prelisten/stop", null);
        res.EnsureSuccessStatusCode();
        return await res.Content.ReadFromJsonAsync<PrelistenStatusDto>();
    }

    public async Task<PrelistenStatusDto?> SeekPrelistenAsync(long positionMs)
    {
        var res = await _http.PostAsJsonAsync("/api/v1/prelisten/seek", new { PositionMs = positionMs });
        res.EnsureSuccessStatusCode();
        return await res.Content.ReadFromJsonAsync<PrelistenStatusDto>();
    }

    public async Task<PrelistenStatusDto?> SetPrelistenVolumeAsync(double volumeDb)
    {
        var res = await _http.PostAsJsonAsync("/api/v1/prelisten/volume", new { MasterVolumeDb = volumeDb });
        res.EnsureSuccessStatusCode();
        return await res.Content.ReadFromJsonAsync<PrelistenStatusDto>();
    }

    public async Task<MediaItemDto?> SaveCuePointsAsync(string mediaId, long? cueInMs = null, long? cueOutMs = null, long? introMs = null, long? outroMs = null)
    {
        var res = await _http.PostAsJsonAsync("/api/v1/prelisten/cue-points", new
        {
            MediaId = mediaId,
            CueInMs = cueInMs,
            CueOutMs = cueOutMs,
            IntroMs = introMs,
            OutroMs = outroMs
        });
        res.EnsureSuccessStatusCode();
        return await res.Content.ReadFromJsonAsync<MediaItemDto>();
    }

    public async Task SwitchMonitorDeviceAsync(AudioDeviceDto device) =>
        await _http.PostAsJsonAsync("/api/v1/prelisten/device", device);

    public async Task<PrelistenStatusDto?> StartPrelistenFileAsync(string filePath, string? title = null, long durationMs = 0, long? startAtMs = null)
    {
        var res = await _http.PostAsJsonAsync("/api/v1/prelisten/start-file", new { FilePath = filePath, Title = title, DurationMs = durationMs, StartAtMs = startAtMs });
        if (!res.IsSuccessStatusCode) return null;
        return await res.Content.ReadFromJsonAsync<PrelistenStatusDto>();
    }

    // --- Voice Tracker Methods ---
    public async Task<VoiceTrackSessionDto?> GetVoiceTrackSessionAsync(string playlistEntryId)
    {
        var res = await _http.GetAsync($"/api/v1/voice-tracker/session/{Uri.EscapeDataString(playlistEntryId)}");
        if (!res.IsSuccessStatusCode) return null;
        return await res.Content.ReadFromJsonAsync<VoiceTrackSessionDto>();
    }

    public async Task<List<VoiceTrackVersionDto>> GetVoiceTrackVersionsAsync(string sessionId) =>
        await _http.GetFromJsonAsync<List<VoiceTrackVersionDto>>($"/api/v1/voice-tracker/versions/{Uri.EscapeDataString(sessionId)}") ?? new();

    public async Task<SaveVoiceTrackResponseDto?> SaveVoiceTrackAsync(SaveVoiceTrackRequestDto req)
    {
        var res = await _http.PostAsJsonAsync("/api/v1/voice-tracker/save", req);
        if (!res.IsSuccessStatusCode)
            return new SaveVoiceTrackResponseDto { Ok = false, Message = $"HTTP {(int)res.StatusCode}: {res.ReasonPhrase}" };
        return await res.Content.ReadFromJsonAsync<SaveVoiceTrackResponseDto>();
    }

    public async Task<(bool Ok, string Message)> UpdateVoiceTrackDistributionAsync(string sessionId, string destinationStation, bool isOverride, string reason, string operatedBy = "STUDIO_OP", UserRole role = UserRole.Administrator)
    {
        var res = await _http.PostAsJsonAsync("/api/v1/voice-tracker/distribution", new
        {
            SessionId = sessionId,
            DestinationStation = destinationStation,
            IsOverride = isOverride,
            Reason = reason,
            OperatedBy = operatedBy,
            Role = (int)role
        });
        var body = await res.Content.ReadFromJsonAsync<QueueActionResult>();
        return body != null ? (body.Ok, body.Message) : (res.IsSuccessStatusCode, res.ReasonPhrase ?? "Error");
    }

    public async Task LogVoiceTrackEventAsync(string action, string details, string entityId = "", string operatedBy = "STUDIO_OP")
    {
        try
        {
            await _http.PostAsJsonAsync("/api/v1/voice-tracker/log-event", new { Action = action, Details = details, EntityId = entityId, OperatedBy = operatedBy });
        }
        catch { }
    }

    public async Task<Dictionary<string, string?>> GetSystemSettingsAsync() =>
        await _http.GetFromJsonAsync<Dictionary<string, string?>>("/api/v1/settings") ?? new();

    public async Task SaveSystemSettingsAsync(Dictionary<string, string> settings) =>
        await _http.PostAsJsonAsync("/api/v1/settings", settings);

    public async Task<(bool Online, string Message)> TestLocalApiAsync()
    {
        try
        {
            var res = await _http.GetAsync("/api/v1/telemetry");
            return res.IsSuccessStatusCode
                ? (true, $"HTTP {(int)res.StatusCode} OK — Service online at {_baseUrl}")
                : (false, $"HTTP {(int)res.StatusCode} ({res.ReasonPhrase})");
        }
        catch (Exception ex)
        {
            return (false, $"Unreachable: {ex.Message}");
        }
    }

    public async Task<RtmsTestResponse?> TestRtmsConnectionAsync()
    {
        var res = await _http.PostAsync("/api/v1/settings/test-rtms", null);
        if (!res.IsSuccessStatusCode) return null;
        return await res.Content.ReadFromJsonAsync<RtmsTestResponse>();
    }

    // --- Tier 2: Format Clocks & Now-Playing Export ---
    public async Task<List<FormatClockDto>> GetFormatClocksAsync() =>
        await _http.GetFromJsonAsync<List<FormatClockDto>>("/api/v1/clocks") ?? new();

    public async Task<FormatClockDto?> SaveFormatClockAsync(FormatClockDto clock)
    {
        var res = await _http.PostAsJsonAsync("/api/v1/clocks", clock);
        res.EnsureSuccessStatusCode();
        return await res.Content.ReadFromJsonAsync<FormatClockDto>();
    }

    public async Task DeleteFormatClockAsync(string clockId) =>
        await _http.DeleteAsync($"/api/v1/clocks/{Uri.EscapeDataString(clockId)}");

    public async Task<GenerateClockLogResultDto?> GenerateFormatClockLogAsync(string clockId, bool loadToQueue = true, bool replaceQueue = false)
    {
        var res = await _http.PostAsync($"/api/v1/clocks/{Uri.EscapeDataString(clockId)}/generate?loadToQueue={loadToQueue.ToString().ToLowerInvariant()}&replaceQueue={replaceQueue.ToString().ToLowerInvariant()}", null);
        if (!res.IsSuccessStatusCode) return null;
        return await res.Content.ReadFromJsonAsync<GenerateClockLogResultDto>();
    }

    public async Task<NowPlayingExportConfigDto?> GetNowPlayingConfigAsync() =>
        await _http.GetFromJsonAsync<NowPlayingExportConfigDto>("/api/v1/now-playing/config");

    public async Task<NowPlayingExportConfigDto?> SaveNowPlayingConfigAsync(NowPlayingExportConfigDto cfg)
    {
        var res = await _http.PostAsJsonAsync("/api/v1/now-playing/config", cfg);
        res.EnsureSuccessStatusCode();
        return await res.Content.ReadFromJsonAsync<NowPlayingExportConfigDto>();
    }

    public async Task<(bool Ok, string Message)> TestNowPlayingExportAsync()
    {
        var res = await _http.PostAsync("/api/v1/now-playing/test", null);
        var body = await res.Content.ReadFromJsonAsync<QueueActionResult>();
        return body != null ? (body.Ok, body.Message) : (res.IsSuccessStatusCode, res.ReasonPhrase ?? "Done");
    }

    // --- Tier 3: Maintenance (Online Backups & Integrity Scanner) + GPIO Bridge ---
    public void SetApiAccessKey(string? apiKey)
    {
        _http.DefaultRequestHeaders.Remove("X-Krystal-Api-Key");
        if (!string.IsNullOrWhiteSpace(apiKey))
            _http.DefaultRequestHeaders.Add("X-Krystal-Api-Key", apiKey.Trim());
    }

    public async Task<MaintenanceStatusDto?> GetMaintenanceStatusAsync() =>
        await _http.GetFromJsonAsync<MaintenanceStatusDto>("/api/v1/maintenance/status");

    public async Task<MaintenanceStatusDto?> RunDatabaseBackupNowAsync()
    {
        var res = await _http.PostAsync("/api/v1/maintenance/backup-now", null);
        return res.IsSuccessStatusCode ? await res.Content.ReadFromJsonAsync<MaintenanceStatusDto>() : null;
    }

    public async Task<MaintenanceStatusDto?> RunMediaIntegrityScanAsync()
    {
        var res = await _http.PostAsync("/api/v1/maintenance/scan-media", null);
        return res.IsSuccessStatusCode ? await res.Content.ReadFromJsonAsync<MaintenanceStatusDto>() : null;
    }

    public async Task<GpioTriggerResponseDto?> TriggerGpioCommandAsync(string command, string? target = null, string source = "STUDIO_GPIO_TEST")
    {
        var res = await _http.PostAsJsonAsync("/api/v1/gpio/trigger", new GpioTriggerRequestDto(command, target, source));
        return res.IsSuccessStatusCode ? await res.Content.ReadFromJsonAsync<GpioTriggerResponseDto>() : null;
    }

    // --- RTMS Auth & Ad Campaign Scheduling ---
    public async Task<(bool Ok, string Message)> LoginToRtmsAsync(string baseUrl, string email, string password)
    {
        var res = await _http.PostAsJsonAsync("/api/v1/rtms/login", new { BaseUrl = baseUrl, Email = email, Password = password });
        var body = await res.Content.ReadFromJsonAsync<QueueActionResult>();
        return body != null ? (body.Ok, body.Message) : (res.IsSuccessStatusCode, res.ReasonPhrase ?? "Done");
    }

    public async Task<(bool Ok, string Message)> SaveValidatedScheduleAsync(ScheduleDto schedule)
    {
        var res = await _http.PostAsJsonAsync("/api/v1/schedules/create-validated", schedule);
        var body = await res.Content.ReadFromJsonAsync<QueueActionResult>();
        return body != null ? (body.Ok, body.Message) : (res.IsSuccessStatusCode, res.ReasonPhrase ?? "Done");
    }

    public async Task DeleteScheduleAsync(string scheduleId) =>
        await _http.DeleteAsync($"/api/v1/schedules/{Uri.EscapeDataString(scheduleId)}");

    public async Task<List<ScheduleEventDto>> MaterializeTodayScheduleEventsAsync()
    {
        var res = await _http.PostAsync("/api/v1/schedules/materialize", null);
        return res.IsSuccessStatusCode ? (await res.Content.ReadFromJsonAsync<List<ScheduleEventDto>>() ?? new()) : new();
    }

    public async Task<(bool Ok, string Message)> QueueScheduledAdEventNextAsync(string eventId)
    {
        var res = await _http.PostAsync($"/api/v1/schedules/fire-event/{Uri.EscapeDataString(eventId)}", null);
        var body = await res.Content.ReadFromJsonAsync<QueueActionResult>();
        return body != null ? (body.Ok, body.Message) : (res.IsSuccessStatusCode, res.ReasonPhrase ?? "Done");
    }

    public async Task ClearAllDemoRecordsAsync() =>
        await _http.PostAsync("/api/v1/admin/clear-demo-records", null);

    public async Task ShutdownServiceAsync() =>
        await _http.PostAsync("/api/v1/admin/shutdown", null);

    public async ValueTask DisposeAsync()
    {
        await _hubConnection.DisposeAsync();
        _http.Dispose();
    }
}

public sealed record TimeAnnouncerStateResponse(TimeAnnouncerConfigDto Config, List<string> AvailableVoices);
public sealed record TimeAnnouncerTriggerResponse(string SpokenPhrase, long DurationMs, DateTime TriggeredAtUtc);
public sealed record RtmsTestResponse(bool Online, int SchedulesPulled, int MediaDownloaded, int OutboundLogsSynced, int PendingOutboundCount, string StatusMessage);
public sealed record QueueActionResult(bool Ok, string Message);

