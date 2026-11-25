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

        _hubConnection.Reconnected += _ =>
        {
            ConnectionStateChanged?.Invoke(true);
            return Task.CompletedTask;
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

    public async Task<List<AudioDeviceDto>> GetAudioDevicesAsync() =>
        await _http.GetFromJsonAsync<List<AudioDeviceDto>>("/api/v1/devices") ?? new();

    public async Task SwitchAudioDeviceAsync(AudioDeviceDto device) =>
        await _http.PostAsJsonAsync("/api/v1/devices/switch", device);

    public async Task<List<PlaybackLogDto>> GetPlaybackLogsAsync(int limit = 200) =>
        await _http.GetFromJsonAsync<List<PlaybackLogDto>>($"/api/v1/logs/playback?limit={limit}") ?? new();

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

    public async Task<Dictionary<string, string?>> GetSystemSettingsAsync() =>
        await _http.GetFromJsonAsync<Dictionary<string, string?>>("/api/v1/settings") ?? new();

    public async Task SaveSystemSettingsAsync(Dictionary<string, string> settings) =>
        await _http.PostAsJsonAsync("/api/v1/settings", settings);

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

