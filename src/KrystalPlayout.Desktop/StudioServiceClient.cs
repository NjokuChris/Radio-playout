using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.AspNetCore.SignalR.Client;
using KrystalPlayout.Shared;

namespace KrystalPlayout.Desktop;

/// <summary>
/// Connects the WPF Studio Operator Workstation to the independent Krystal Playout Background Service
/// via REST API + SignalR real-time hub. Propagates HTTP errors cleanly via ApiResult and runs a
/// background reconnect supervisor so the workstation recovers automatically from any service outage.
/// </summary>
public sealed class StudioServiceClient : IAsyncDisposable
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);
    private static readonly TimeSpan DefaultTimeout = TimeSpan.FromSeconds(15);
    private static readonly TimeSpan HeavyOperationTimeout = TimeSpan.FromSeconds(90);

    private readonly HttpClient _http;
    private readonly HubConnection _hubConnection;
    private readonly string _baseUrl;
    private readonly CancellationTokenSource _disposeCts = new();

    private string? _apiAccessKey;
    private string? _sessionToken;
    private int _reconnectLoopActive;

    public bool IsConnected => _hubConnection.State == HubConnectionState.Connected;
    public string? LastErrorMessage { get; private set; }

    public event Action<PlaybackTelemetryDto>? TelemetryReceived;
    public event Action<List<QueueItemDto>>? QueueReceived;
    public event Action<RundownSnapshotDto>? RundownReceived;
    public event Action<PlaybackLogDto>? PlaybackLogged;
    public event Action<DomainStateChangedDto>? DomainStateChanged;
    public event Action<bool>? ConnectionStateChanged;
    public event Action<string>? ApiErrorOccurred;

    public StudioServiceClient(string baseUrl = "http://127.0.0.1:5188", HttpMessageHandler? httpHandler = null)
    {
        _baseUrl = baseUrl.TrimEnd('/');
        _http = httpHandler != null
            ? new HttpClient(httpHandler, disposeHandler: false) { BaseAddress = new Uri(_baseUrl), Timeout = TimeSpan.FromSeconds(120) }
            : new HttpClient { BaseAddress = new Uri(_baseUrl), Timeout = TimeSpan.FromSeconds(120) };

        _hubConnection = new HubConnectionBuilder()
            .WithUrl($"{_baseUrl}/hubs/playout", opts =>
            {
                opts.AccessTokenProvider = () => Task.FromResult(_sessionToken ?? _apiAccessKey);
                if (!string.IsNullOrWhiteSpace(_apiAccessKey))
                    opts.Headers["X-Krystal-Api-Key"] = _apiAccessKey;
            })
            .WithAutomaticReconnect(new[]
            {
                TimeSpan.Zero,
                TimeSpan.FromSeconds(1),
                TimeSpan.FromSeconds(2),
                TimeSpan.FromSeconds(5),
                TimeSpan.FromSeconds(10),
                TimeSpan.FromSeconds(15),
                TimeSpan.FromSeconds(30)
            })
            .Build();

        _hubConnection.On<PlaybackTelemetryDto>("TelemetryUpdated", t => TelemetryReceived?.Invoke(t));
        _hubConnection.On<List<QueueItemDto>>("QueueUpdated", q => QueueReceived?.Invoke(q));
        _hubConnection.On<RundownSnapshotDto>("RundownUpdated", rd => RundownReceived?.Invoke(rd));
        _hubConnection.On<PlaybackLogDto>("PlaybackLogged", l => PlaybackLogged?.Invoke(l));
        _hubConnection.On<DomainStateChangedDto>("DomainStateChanged", d => DomainStateChanged?.Invoke(d));

        _hubConnection.Reconnecting += _ =>
        {
            ConnectionStateChanged?.Invoke(false);
            return Task.CompletedTask;
        };

        _hubConnection.Reconnected += async _ =>
        {
            ConnectionStateChanged?.Invoke(true);
            await HydrateFullStateAsync();
        };

        _hubConnection.Closed += closedException =>
        {
            ConnectionStateChanged?.Invoke(false);
            if (!_disposeCts.IsCancellationRequested)
            {
                _ = StartBackgroundReconnectSupervisorAsync();
            }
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
        catch (Exception ex)
        {
            RecordError($"SignalR connect failed: {ex.Message}");
            ConnectionStateChanged?.Invoke(false);
            if (!_disposeCts.IsCancellationRequested)
            {
                _ = StartBackgroundReconnectSupervisorAsync();
            }
            return false;
        }
    }

    private async Task HydrateFullStateAsync()
    {
        try
        {
            var telemetry = await GetTelemetryAsync(ct: default);
            if (telemetry != null) TelemetryReceived?.Invoke(telemetry);
            var rundown = await GetRundownSnapshotAsync();
            if (rundown != null)
            {
                RundownReceived?.Invoke(rundown);
                QueueReceived?.Invoke(rundown.UpcomingQueue);
            }
            else
            {
                var queue = await GetQueueAsync();
                QueueReceived?.Invoke(queue);
            }
            DomainStateChanged?.Invoke(new DomainStateChangedDto("reconnect", null, "Reconnected to KrystalPlayoutService", DateTime.UtcNow));
        }
        catch (Exception ex)
        {
            RecordError($"State re-hydration failed after reconnect: {ex.Message}");
        }
    }

    private async Task StartBackgroundReconnectSupervisorAsync()
    {
        if (Interlocked.CompareExchange(ref _reconnectLoopActive, 1, 0) != 0)
            return;

        try
        {
            int attempt = 0;
            while (!_disposeCts.IsCancellationRequested && _hubConnection.State == HubConnectionState.Disconnected)
            {
                int delaySeconds = attempt < 3 ? 5 : (attempt < 8 ? 10 : 20);
                attempt++;
                try { await Task.Delay(TimeSpan.FromSeconds(delaySeconds), _disposeCts.Token); }
                catch (OperationCanceledException) { break; }

                if (_disposeCts.IsCancellationRequested) break;

                try
                {
                    await _hubConnection.StartAsync(_disposeCts.Token);
                    ConnectionStateChanged?.Invoke(true);
                    await HydrateFullStateAsync();
                    break;
                }
                catch
                {
                    ConnectionStateChanged?.Invoke(false);
                }
            }
        }
        finally
        {
            Interlocked.Exchange(ref _reconnectLoopActive, 0);
        }
    }

    public void SetApiAccessKey(string? apiKey)
    {
        _apiAccessKey = string.IsNullOrWhiteSpace(apiKey) ? null : apiKey.Trim();
        _http.DefaultRequestHeaders.Remove("X-Krystal-Api-Key");
        if (!string.IsNullOrWhiteSpace(_apiAccessKey))
            _http.DefaultRequestHeaders.Add("X-Krystal-Api-Key", _apiAccessKey);
    }

    public void SetSessionToken(string? bearerToken)
    {
        _sessionToken = string.IsNullOrWhiteSpace(bearerToken) ? null : bearerToken.Trim();
        _http.DefaultRequestHeaders.Authorization = _sessionToken != null
            ? new AuthenticationHeaderValue("Bearer", _sessionToken)
            : null;
    }

    private void RecordError(string message)
    {
        LastErrorMessage = message;
        ApiErrorOccurred?.Invoke(message);
    }

    // ================= CORE TYPED HTTP PIPELINE (NO SILENT FAILURES / NO JSON CRASHES) =================

    private async Task<ApiResult> ExecuteCommandAsync(
        Func<CancellationToken, Task<HttpResponseMessage>> sendAsync,
        string fallbackSuccessMessage = "OK",
        TimeSpan? timeout = null,
        CancellationToken ct = default)
    {
        using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(ct, _disposeCts.Token);
        TimeSpan effectiveTimeout = timeout ?? DefaultTimeout;
        linkedCts.CancelAfter(effectiveTimeout);

        try
        {
            using var res = await sendAsync(linkedCts.Token).ConfigureAwait(false);
            string rawBody = await res.Content.ReadAsStringAsync(linkedCts.Token).ConfigureAwait(false);
            int code = (int)res.StatusCode;

            bool? okFlag = null;
            string? msg = TryExtractMessageFromBody(rawBody, out okFlag);

            if (!res.IsSuccessStatusCode)
            {
                string err = !string.IsNullOrWhiteSpace(msg) ? msg : $"HTTP {code} ({res.ReasonPhrase ?? "Error"})";
                RecordError(err);
                return ApiResult.Fail(err, code);
            }

            if (okFlag == false)
            {
                string err = !string.IsNullOrWhiteSpace(msg) ? msg : "Operation rejected by server.";
                RecordError(err);
                return ApiResult.Fail(err, code);
            }

            return ApiResult.Success(msg ?? fallbackSuccessMessage, code);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested && !_disposeCts.IsCancellationRequested)
        {
            string err = $"Request timed out after {(int)effectiveTimeout.TotalSeconds}s.";
            RecordError(err);
            return ApiResult.Fail(err, 408);
        }
        catch (HttpRequestException ex)
        {
            string err = $"Service communication error: {ex.Message}";
            RecordError(err);
            return ApiResult.Fail(err, ex.StatusCode.HasValue ? (int)ex.StatusCode.Value : 0);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            string err = $"Unexpected API error: {ex.Message}";
            RecordError(err);
            return ApiResult.Fail(err, 0);
        }
    }

    private async Task<ApiResult<T>> ExecuteJsonAsync<T>(
        Func<CancellationToken, Task<HttpResponseMessage>> sendAsync,
        TimeSpan? timeout = null,
        CancellationToken ct = default)
    {
        using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(ct, _disposeCts.Token);
        TimeSpan effectiveTimeout = timeout ?? DefaultTimeout;
        linkedCts.CancelAfter(effectiveTimeout);

        try
        {
            using var res = await sendAsync(linkedCts.Token).ConfigureAwait(false);
            string rawBody = await res.Content.ReadAsStringAsync(linkedCts.Token).ConfigureAwait(false);
            int code = (int)res.StatusCode;

            bool? okFlag = null;
            string? extractedMsg = TryExtractMessageFromBody(rawBody, out okFlag);

            if (!res.IsSuccessStatusCode)
            {
                string err = !string.IsNullOrWhiteSpace(extractedMsg) ? extractedMsg : $"HTTP {code} ({res.ReasonPhrase ?? "Error"})";
                RecordError(err);
                return ApiResult<T>.Fail(err, code);
            }

            if (string.IsNullOrWhiteSpace(rawBody))
            {
                string err = "Service returned an empty JSON response.";
                RecordError(err);
                return ApiResult<T>.Fail(err, code);
            }

            T? data = JsonSerializer.Deserialize<T>(rawBody, JsonOptions);
            if (data == null)
            {
                string err = "Service returned null payload.";
                RecordError(err);
                return ApiResult<T>.Fail(err, code);
            }

            if (okFlag == false)
            {
                string err = !string.IsNullOrWhiteSpace(extractedMsg) ? extractedMsg : "Operation rejected by server.";
                RecordError(err);
                return new ApiResult<T>(false, code, data, err);
            }

            return ApiResult<T>.Success(data, extractedMsg ?? "OK", code);
        }
        catch (JsonException ex)
        {
            string err = $"Invalid JSON from service: {ex.Message}";
            RecordError(err);
            return ApiResult<T>.Fail(err, 502);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested && !_disposeCts.IsCancellationRequested)
        {
            string err = $"Request timed out after {(int)effectiveTimeout.TotalSeconds}s.";
            RecordError(err);
            return ApiResult<T>.Fail(err, 408);
        }
        catch (HttpRequestException ex)
        {
            string err = $"Service communication error: {ex.Message}";
            RecordError(err);
            return ApiResult<T>.Fail(err, ex.StatusCode.HasValue ? (int)ex.StatusCode.Value : 0);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            string err = $"Unexpected API error: {ex.Message}";
            RecordError(err);
            return ApiResult<T>.Fail(err, 0);
        }
    }

    private static string? TryExtractMessageFromBody(string? rawBody, out bool? okFlag)
    {
        okFlag = null;
        if (string.IsNullOrWhiteSpace(rawBody)) return null;
        string trimmed = rawBody.Trim();

        if (!trimmed.StartsWith('{'))
            return trimmed.Length > 240 ? trimmed[..240] : trimmed;

        try
        {
            using var doc = JsonDocument.Parse(trimmed);
            var root = doc.RootElement;
            if (root.TryGetProperty("ok", out var okLower) && okLower.ValueKind is JsonValueKind.True or JsonValueKind.False)
                okFlag = okLower.GetBoolean();
            else if (root.TryGetProperty("Ok", out var okUpper) && okUpper.ValueKind is JsonValueKind.True or JsonValueKind.False)
                okFlag = okUpper.GetBoolean();

            foreach (string key in new[] { "message", "Message", "errorMessage", "ErrorMessage", "detail", "title" })
            {
                if (root.TryGetProperty(key, out var prop) && prop.ValueKind == JsonValueKind.String)
                {
                    string? val = prop.GetString();
                    if (!string.IsNullOrWhiteSpace(val)) return val;
                }
            }
        }
        catch { }

        return null;
    }

    // ================= AUTHENTICATION =================
    public async Task<ApiResult<OperatorLoginResponse>> LoginWithResultAsync(string username, string password, CancellationToken ct = default)
    {
        var res = await ExecuteJsonAsync<OperatorLoginResponse>(
            token => _http.PostAsJsonAsync("/api/v1/auth/login", new { Username = username, Password = password }, token),
            DefaultTimeout,
            ct);
        if (res.Ok && !string.IsNullOrWhiteSpace(res.Data?.Token))
            SetSessionToken(res.Data.Token);
        return res;
    }

    // ================= HEALTH, TELEMETRY, QUEUE =================
    public async Task<ApiResult<PlaybackTelemetryDto>> GetTelemetryWithResultAsync(CancellationToken ct = default) =>
        await ExecuteJsonAsync<PlaybackTelemetryDto>(t => _http.GetAsync("/api/v1/telemetry", t), DefaultTimeout, ct);

    public async Task<PlaybackTelemetryDto?> GetTelemetryAsync(CancellationToken ct = default) =>
        (await GetTelemetryWithResultAsync(ct)).Data;

    public async Task<ApiResult<SystemHealthDto>> GetHealthWithResultAsync(CancellationToken ct = default) =>
        await ExecuteJsonAsync<SystemHealthDto>(t => _http.GetAsync("/api/v1/health", t), DefaultTimeout, ct);

    public async Task<SystemHealthDto?> GetHealthAsync() =>
        (await GetHealthWithResultAsync()).Data;

    public async Task<ApiResult<List<QueueItemDto>>> GetQueueWithResultAsync(CancellationToken ct = default) =>
        await ExecuteJsonAsync<List<QueueItemDto>>(t => _http.GetAsync("/api/v1/queue", t), DefaultTimeout, ct);

    public async Task<List<QueueItemDto>> GetQueueAsync(CancellationToken ct = default) =>
        (await GetQueueWithResultAsync(ct)).Data ?? new();

    // ================= MEDIA LIBRARY =================
    public async Task<ApiResult<List<MediaItemDto>>> GetMediaWithResultAsync(string? search = null, int? categoryId = null, CancellationToken ct = default)
    {
        string url = "/api/v1/media";
        var query = new List<string>();
        if (!string.IsNullOrWhiteSpace(search)) query.Add($"search={Uri.EscapeDataString(search)}");
        if (categoryId.HasValue && categoryId.Value > 0) query.Add($"categoryId={categoryId.Value}");
        if (query.Count > 0) url += "?" + string.Join("&", query);
        return await ExecuteJsonAsync<List<MediaItemDto>>(t => _http.GetAsync(url, t), DefaultTimeout, ct);
    }

    public async Task<List<MediaItemDto>> GetMediaAsync(string? search = null, int? categoryId = null, CancellationToken ct = default) =>
        (await GetMediaWithResultAsync(search, categoryId, ct)).Data ?? new();

    public async Task<ApiResult<MediaItemDto>> ImportMediaFileWithResultAsync(MediaItemDto item, CancellationToken ct = default) =>
        await ExecuteJsonAsync<MediaItemDto>(t => _http.PostAsJsonAsync("/api/v1/media", item, t), DefaultTimeout, ct);

    public async Task<MediaItemDto?> ImportMediaFileAsync(MediaItemDto item) =>
        (await ImportMediaFileWithResultAsync(item)).Data;

    public async Task<ApiResult<MediaImportResultDto>> ImportMediaWithOutcomeAsync(MediaItemDto item, CancellationToken ct = default) =>
        await ExecuteJsonAsync<MediaImportResultDto>(t => _http.PostAsJsonAsync("/api/v1/media/import-with-result", item, t), DefaultTimeout, ct);

    public async Task<ApiResult<BatchMediaImportResultDto>> ImportMediaBatchAsync(IReadOnlyList<MediaItemDto> items, CancellationToken ct = default) =>
        await ExecuteJsonAsync<BatchMediaImportResultDto>(t => _http.PostAsJsonAsync("/api/v1/media/import-batch", items, t), HeavyOperationTimeout, ct);

    public async Task<ApiResult> DeleteMediaWithResultAsync(string mediaId, bool deletePhysicalFile = false, CancellationToken ct = default) =>
        await ExecuteCommandAsync(t => _http.DeleteAsync($"/api/v1/media/{Uri.EscapeDataString(mediaId)}?deletePhysicalFile={deletePhysicalFile}", t), "Deleted media asset.", DefaultTimeout, ct);

    public async Task DeleteMediaAsync(string mediaId, bool deletePhysicalFile = false) =>
        await DeleteMediaWithResultAsync(mediaId, deletePhysicalFile);

    // ================= PLAYOUT TRANSPORT =================
    public Task<ApiResult> PlayWithResultAsync(CancellationToken ct = default) =>
        ExecuteCommandAsync(t => _http.PostAsync("/api/v1/playout/play", null, t), "Playback started.", DefaultTimeout, ct);
    public Task PlayAsync() => PlayWithResultAsync();

    public Task<ApiResult> PauseWithResultAsync(CancellationToken ct = default) =>
        ExecuteCommandAsync(t => _http.PostAsync("/api/v1/playout/pause", null, t), "Playback paused.", DefaultTimeout, ct);
    public Task PauseAsync() => PauseWithResultAsync();

    public Task<ApiResult> StopWithResultAsync(int fadeOutMs = 0, CancellationToken ct = default) =>
        ExecuteCommandAsync(t => _http.PostAsync($"/api/v1/playout/stop?fadeOutMs={fadeOutMs}", null, t), "Playback stopped.", DefaultTimeout, ct);
    public Task StopAsync(int fadeOutMs = 0) => StopWithResultAsync(fadeOutMs);

    public Task<ApiResult> NextWithResultAsync(bool crossfade = true, CancellationToken ct = default) =>
        ExecuteCommandAsync(t => _http.PostAsync($"/api/v1/playout/next?crossfade={crossfade}", null, t), "Advanced to next track.", DefaultTimeout, ct);
    public Task NextAsync(bool crossfade = true) => NextWithResultAsync(crossfade);

    public Task<ApiResult> SetModeWithResultAsync(OperatingMode mode, string operatorName = "STUDIO_OP", CancellationToken ct = default) =>
        ExecuteCommandAsync(t => _http.PostAsJsonAsync("/api/v1/playout/mode", new { Mode = mode, OperatorName = operatorName }, t), $"Mode set to {mode}.", DefaultTimeout, ct);
    public Task SetModeAsync(OperatingMode mode, string operatorName = "STUDIO_OP") => SetModeWithResultAsync(mode, operatorName);

    public Task<ApiResult> SetVolumeWithResultAsync(double masterVolumeDb, CancellationToken ct = default) =>
        ExecuteCommandAsync(t => _http.PostAsJsonAsync("/api/v1/playout/volume", new { MasterVolumeDb = masterVolumeDb }, t), "Master volume updated.", DefaultTimeout, ct);
    public Task SetVolumeAsync(double masterVolumeDb) => SetVolumeWithResultAsync(masterVolumeDb);

    public Task<ApiResult> SetLiveInputWithResultAsync(bool enabled, string? inputDeviceId = null, double duckDb = -12.0, CancellationToken ct = default) =>
        ExecuteCommandAsync(t => _http.PostAsJsonAsync("/api/v1/playout/live-input", new { Enabled = enabled, InputDeviceId = inputDeviceId, DuckMainDeckDb = duckDb }, t), enabled ? "Live Mic active." : "Live Mic off.", DefaultTimeout, ct);
    public Task SetLiveInputAsync(bool enabled, string? inputDeviceId = null, double duckDb = -12.0) => SetLiveInputWithResultAsync(enabled, inputDeviceId, duckDb);

    // ================= AUTHORITATIVE RUNDOWN PROJECTION & COMMANDS =================
    public async Task<RundownSnapshotDto?> GetRundownSnapshotAsync(CancellationToken ct = default) =>
        (await ExecuteJsonAsync<RundownSnapshotDto>(t => _http.GetAsync("/api/v1/rundown", t), DefaultTimeout, ct)).Data;

    public async Task<RundownCommandResultDto> ExecuteRundownCommandAsync(RundownCommandRequestDto req, CancellationToken ct = default)
    {
        using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(ct, _disposeCts.Token);
        linkedCts.CancelAfter(DefaultTimeout);

        try
        {
            using var res = await _http.PostAsJsonAsync("/api/v1/rundown/command", req, linkedCts.Token).ConfigureAwait(false);
            string rawBody = await res.Content.ReadAsStringAsync(linkedCts.Token).ConfigureAwait(false);
            int code = (int)res.StatusCode;

            RundownCommandResultDto? parsed = null;
            if (!string.IsNullOrWhiteSpace(rawBody))
            {
                try { parsed = JsonSerializer.Deserialize<RundownCommandResultDto>(rawBody, JsonOptions); }
                catch { }
            }

            if (parsed != null)
            {
                if (parsed.Snapshot != null)
                    RundownReceived?.Invoke(parsed.Snapshot);

                if (!parsed.Ok && !string.IsNullOrWhiteSpace(parsed.Message))
                    RecordError(parsed.Message);

                return parsed;
            }

            string errMsg = $"HTTP {code} ({res.ReasonPhrase ?? "Error"})";
            RecordError(errMsg);
            return new RundownCommandResultDto
            {
                Ok = false,
                StatusCode = code,
                Message = errMsg
            };
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested && !_disposeCts.IsCancellationRequested)
        {
            const string timeoutErr = "Rundown command timed out after 15s.";
            RecordError(timeoutErr);
            return new RundownCommandResultDto { Ok = false, StatusCode = 408, Message = timeoutErr };
        }
        catch (HttpRequestException ex)
        {
            string err = $"Service communication error: {ex.Message}";
            RecordError(err);
            return new RundownCommandResultDto
            {
                Ok = false,
                StatusCode = ex.StatusCode.HasValue ? (int)ex.StatusCode.Value : 0,
                Message = err
            };
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            string err = $"Unexpected rundown command error: {ex.Message}";
            RecordError(err);
            return new RundownCommandResultDto { Ok = false, StatusCode = 0, Message = err };
        }
    }

    // ================= QUEUE OPERATIONS =================
    public Task<ApiResult> EnqueueMediaWithResultAsync(string mediaId, PlaybackSourceType source = PlaybackSourceType.LiveAssistManual, bool insertNext = false, CancellationToken ct = default) =>
        ExecuteCommandAsync(t => _http.PostAsJsonAsync("/api/v1/queue/enqueue", new { MediaId = mediaId, Source = source, InsertNext = insertNext, AddedBy = "STUDIO_OP" }, t), "Track queued.", DefaultTimeout, ct);
    public Task EnqueueMediaAsync(string mediaId, PlaybackSourceType source = PlaybackSourceType.LiveAssistManual, bool insertNext = false) =>
        EnqueueMediaWithResultAsync(mediaId, source, insertNext);

    public Task<ApiResult> PlayQueueItemNowWithResultAsync(string queueItemId, CancellationToken ct = default) =>
        ExecuteCommandAsync(t => _http.PostAsync($"/api/v1/queue/play-item/{Uri.EscapeDataString(queueItemId)}", null, t), "Playing queued item now.", DefaultTimeout, ct);
    public Task PlayQueueItemNowAsync(string queueItemId) => PlayQueueItemNowWithResultAsync(queueItemId);

    public Task<ApiResult> RemoveQueueItemWithResultAsync(string queueItemId, CancellationToken ct = default) =>
        ExecuteCommandAsync(t => _http.DeleteAsync($"/api/v1/queue/{Uri.EscapeDataString(queueItemId)}", t), "Removed item from queue.", DefaultTimeout, ct);
    public Task RemoveQueueItemAsync(string queueItemId) => RemoveQueueItemWithResultAsync(queueItemId);

    public async Task<ApiResult<List<QueueItemDto>>> ReorderQueueItemWithResultAsync(string queueItemId, int newZeroBasedIndex, CancellationToken ct = default) =>
        await ExecuteJsonAsync<List<QueueItemDto>>(t => _http.PostAsJsonAsync("/api/v1/queue/reorder", new { QueueItemId = queueItemId, NewZeroBasedIndex = newZeroBasedIndex }, t), DefaultTimeout, ct);

    public async Task<List<QueueItemDto>> ReorderQueueItemAsync(string queueItemId, int newZeroBasedIndex) =>
        (await ReorderQueueItemWithResultAsync(queueItemId, newZeroBasedIndex)).Data ?? await GetQueueAsync();

    public async Task<(bool Ok, string Message)> JumpQueueItemAsync(string queueItemId, CancellationToken ct = default)
    {
        var r = await ExecuteJsonAsync<QueueActionResult>(t => _http.PostAsync($"/api/v1/queue/jump/{Uri.EscapeDataString(queueItemId)}", null, t), DefaultTimeout, ct);
        return (r.Ok && (r.Data?.Ok ?? true), r.Ok ? (r.Data?.Message ?? r.Message) : r.Message);
    }

    public async Task<(bool Ok, string Message)> MoveQueueItemsAsync(List<string> queueItemIds, int targetZeroBasedIndex, string operatedBy = "STUDIO_OP", CancellationToken ct = default)
    {
        var r = await ExecuteJsonAsync<QueueActionResult>(t => _http.PostAsJsonAsync("/api/v1/queue/move-batch", new { QueueItemIds = queueItemIds, TargetZeroBasedIndex = targetZeroBasedIndex, OperatedBy = operatedBy }, t), DefaultTimeout, ct);
        return (r.Ok && (r.Data?.Ok ?? true), r.Ok ? (r.Data?.Message ?? r.Message) : r.Message);
    }

    public async Task<(bool Ok, string Message)> CopyQueueItemsAsync(List<string> queueItemIds, int targetZeroBasedIndex, string operatedBy = "STUDIO_OP", CancellationToken ct = default)
    {
        var r = await ExecuteJsonAsync<QueueActionResult>(t => _http.PostAsJsonAsync("/api/v1/queue/copy-batch", new { QueueItemIds = queueItemIds, TargetZeroBasedIndex = targetZeroBasedIndex, OperatedBy = operatedBy }, t), DefaultTimeout, ct);
        return (r.Ok && (r.Data?.Ok ?? true), r.Ok ? (r.Data?.Message ?? r.Message) : r.Message);
    }

    public async Task<(bool Ok, string Message)> InsertMediaAtPositionAsync(string mediaId, int targetZeroBasedIndex, PlaybackSourceType source = PlaybackSourceType.LiveAssistManual, bool isVoiceTrack = false, string? linkedPrevMediaId = null, string? linkedNextMediaId = null, string addedBy = "STUDIO_OP", CancellationToken ct = default)
    {
        var r = await ExecuteJsonAsync<QueueActionResult>(t => _http.PostAsJsonAsync("/api/v1/queue/insert-at", new
        {
            MediaId = mediaId,
            TargetZeroBasedIndex = targetZeroBasedIndex,
            Source = source,
            IsVoiceTrack = isVoiceTrack,
            LinkedPrevMediaId = linkedPrevMediaId,
            LinkedNextMediaId = linkedNextMediaId,
            AddedBy = addedBy
        }, t), DefaultTimeout, ct);
        return (r.Ok && (r.Data?.Ok ?? true), r.Ok ? (r.Data?.Message ?? r.Message) : r.Message);
    }

    public async Task<List<DeletedPlaylistItemDto>> GetDeletedPlaylistItemsAsync(int limit = 100, CancellationToken ct = default) =>
        (await ExecuteJsonAsync<List<DeletedPlaylistItemDto>>(t => _http.GetAsync($"/api/v1/queue/deleted?limit={limit}", t), DefaultTimeout, ct)).Data ?? new();

    public async Task<(bool Ok, string Message)> RestoreDeletedPlaylistItemAsync(string deletedItemId, int targetZeroBasedIndex, string operatedBy = "STUDIO_OP", CancellationToken ct = default)
    {
        var r = await ExecuteJsonAsync<QueueActionResult>(t => _http.PostAsJsonAsync("/api/v1/queue/restore", new { DeletedItemId = deletedItemId, TargetZeroBasedIndex = targetZeroBasedIndex, OperatedBy = operatedBy }, t), DefaultTimeout, ct);
        return (r.Ok && (r.Data?.Ok ?? true), r.Ok ? (r.Data?.Message ?? r.Message) : r.Message);
    }

    // ================= SEARCH, WAVEFORMS & QUICK EDIT =================
    public async Task<List<PlaybackLogDto>> GetPlaybackLogsByDateAsync(string dateYyyyMmDd, int limit = 500, CancellationToken ct = default) =>
        (await ExecuteJsonAsync<List<PlaybackLogDto>>(t => _http.GetAsync($"/api/v1/logs/playback-by-date?date={Uri.EscapeDataString(dateYyyyMmDd)}&limit={limit}", t), DefaultTimeout, ct)).Data ?? new();

    public async Task<List<MediaCategoryDto>> GetMediaCategoriesAsync(CancellationToken ct = default) =>
        (await ExecuteJsonAsync<List<MediaCategoryDto>>(t => _http.GetAsync("/api/v1/media/categories", t), DefaultTimeout, ct)).Data ?? new();

    public async Task<LibrarySearchResultDto> SearchMediaLibraryPagedAsync(string? query = null, string sortBy = "title", bool descending = false, int page = 1, int pageSize = 24, CancellationToken ct = default)
    {
        string url = $"/api/v1/media/search?q={Uri.EscapeDataString(query ?? string.Empty)}&sortBy={Uri.EscapeDataString(sortBy)}&desc={descending.ToString().ToLowerInvariant()}&page={page}&pageSize={pageSize}";
        return (await ExecuteJsonAsync<LibrarySearchResultDto>(t => _http.GetAsync(url, t), DefaultTimeout, ct)).Data ?? new LibrarySearchResultDto();
    }

    public async Task<MediaDeleteSafetyDto> CheckMediaDeletionSafetyAsync(string mediaId, CancellationToken ct = default)
    {
        var r = await ExecuteJsonAsync<MediaDeleteSafetyDto>(t => _http.GetAsync($"/api/v1/media/{Uri.EscapeDataString(mediaId)}/delete-check", t), DefaultTimeout, ct);
        return r.Data ?? new MediaDeleteSafetyDto { CanDelete = false, Reason = r.Message };
    }

    public async Task<(bool Ok, string Message)> SafeDeleteMediaAssetAsync(string mediaId, bool deletePhysicalFile = false, string operatedBy = "STUDIO_OP", UserRole role = UserRole.Administrator, CancellationToken ct = default)
    {
        var r = await ExecuteJsonAsync<QueueActionResult>(t => _http.DeleteAsync($"/api/v1/media/{Uri.EscapeDataString(mediaId)}?deletePhysicalFile={deletePhysicalFile.ToString().ToLowerInvariant()}&operatedBy={Uri.EscapeDataString(operatedBy)}&role={(int)role}", t), DefaultTimeout, ct);
        return (r.Ok && (r.Data?.Ok ?? true), r.Ok ? (r.Data?.Message ?? r.Message) : r.Message);
    }

    public async Task<MediaWaveformDto> GetMediaWaveformAsync(string mediaId, int bins = 240, CancellationToken ct = default)
    {
        var r = await ExecuteJsonAsync<MediaWaveformDto>(t => _http.GetAsync($"/api/v1/media/{Uri.EscapeDataString(mediaId)}/waveform?bins={bins}", t), HeavyOperationTimeout, ct);
        return r.Data ?? new MediaWaveformDto { MediaId = mediaId, ErrorMessage = r.Message };
    }

    public async Task<(bool Ok, string Message)> SaveQuickEditAsync(string mediaId, long cueInMs, long cueOutMs, int fadeInMs, int fadeOutMs, string operatedBy = "STUDIO_OP", CancellationToken ct = default)
    {
        var r = await ExecuteJsonAsync<QueueActionResult>(t => _http.PostAsJsonAsync($"/api/v1/media/{Uri.EscapeDataString(mediaId)}/quick-edit", new { CueInMs = cueInMs, CueOutMs = cueOutMs, FadeInMs = fadeInMs, FadeOutMs = fadeOutMs, OperatedBy = operatedBy }, t), DefaultTimeout, ct);
        return (r.Ok && (r.Data?.Ok ?? true), r.Ok ? (r.Data?.Message ?? r.Message) : r.Message);
    }

    public async Task<MediaItemDto?> GetMediaExtendedByIdAsync(string mediaId, CancellationToken ct = default) =>
        (await ExecuteJsonAsync<MediaItemDto>(t => _http.GetAsync($"/api/v1/media/{Uri.EscapeDataString(mediaId)}/extended", t), DefaultTimeout, ct)).Data;

    // ================= AUDIO EDITOR & ROTATORS =================
    public async Task<List<AudioInputDeviceDto>> GetAudioInputDevicesAsync(CancellationToken ct = default) =>
        (await ExecuteJsonAsync<List<AudioInputDeviceDto>>(t => _http.GetAsync("/api/v1/audio-editor/inputs", t), DefaultTimeout, ct)).Data ?? new();

    public async Task<RecorderStatusDto> GetRecorderStatusAsync(CancellationToken ct = default) =>
        (await ExecuteJsonAsync<RecorderStatusDto>(t => _http.GetAsync("/api/v1/audio-editor/record/status", t), DefaultTimeout, ct)).Data ?? new RecorderStatusDto();

    public async Task<RecorderStatusDto> StartRecordingAsync(int deviceIndex, bool armedOnly, double armedThresholdDb = -30.0, bool chaseEnabled = false, CancellationToken ct = default)
    {
        var r = await ExecuteJsonAsync<RecorderStatusDto>(t => _http.PostAsJsonAsync("/api/v1/audio-editor/record/start", new { DeviceIndex = deviceIndex, ArmedOnly = armedOnly, ArmedThresholdDb = armedThresholdDb, ChaseEnabled = chaseEnabled }, t), DefaultTimeout, ct);
        return r.Data ?? new RecorderStatusDto { ErrorMessage = r.Message };
    }

    public async Task<RecorderStatusDto> StopRecordingAsync(CancellationToken ct = default)
    {
        var r = await ExecuteJsonAsync<RecorderStatusDto>(t => _http.PostAsync("/api/v1/audio-editor/record/stop", null, t), DefaultTimeout, ct);
        return r.Data ?? new RecorderStatusDto { ErrorMessage = r.Ok ? null : r.Message };
    }

    public async Task<RecorderStatusDto> SetRecorderChaseAsync(bool enabled, CancellationToken ct = default)
    {
        var r = await ExecuteJsonAsync<RecorderStatusDto>(t => _http.PostAsync($"/api/v1/audio-editor/record/chase?enabled={enabled.ToString().ToLowerInvariant()}", null, t), DefaultTimeout, ct);
        return r.Data ?? new RecorderStatusDto { ErrorMessage = r.Ok ? null : r.Message };
    }

    public async Task<NormalizeAudioResultDto> NormalizeAudioAsync(string sourceFilePath, double targetPeakDb = -1.0, CancellationToken ct = default)
    {
        var r = await ExecuteJsonAsync<NormalizeAudioResultDto>(t => _http.PostAsJsonAsync("/api/v1/audio-editor/normalize", new { SourceFilePath = sourceFilePath, TargetPeakDb = targetPeakDb }, t), HeavyOperationTimeout, ct);
        return r.Data ?? new NormalizeAudioResultDto { Ok = false, Message = r.Message };
    }

    public async Task<AutoCueResultDto> DetectAutoCueAsync(string filePath, double thresholdDb = -45.0, CancellationToken ct = default)
    {
        var r = await ExecuteJsonAsync<AutoCueResultDto>(t => _http.PostAsJsonAsync("/api/v1/audio-editor/auto-cue", new { FilePath = filePath, ThresholdDb = thresholdDb }, t), HeavyOperationTimeout, ct);
        return r.Data ?? new AutoCueResultDto { Ok = false, Message = r.Message };
    }

    public async Task<List<RotatorMemberDto>> GetRotatorMembersAsync(string rotatorId, CancellationToken ct = default) =>
        (await ExecuteJsonAsync<List<RotatorMemberDto>>(t => _http.GetAsync($"/api/v1/audio-editor/rotators/{Uri.EscapeDataString(rotatorId)}/members", t), DefaultTimeout, ct)).Data ?? new();

    public async Task<ApiResult<List<RotatorMemberDto>>> SaveRotatorMembersWithResultAsync(string rotatorId, List<RotatorMemberDto> members, CancellationToken ct = default) =>
        await ExecuteJsonAsync<List<RotatorMemberDto>>(t => _http.PutAsJsonAsync($"/api/v1/audio-editor/rotators/{Uri.EscapeDataString(rotatorId)}/members", members, t), DefaultTimeout, ct);

    public async Task<List<RotatorMemberDto>> SaveRotatorMembersAsync(string rotatorId, List<RotatorMemberDto> members) =>
        (await SaveRotatorMembersWithResultAsync(rotatorId, members)).Data ?? new();

    public async Task<MediaItemDto?> ResolveNextRotatorMemberAsync(string rotatorId, CancellationToken ct = default) =>
        (await ExecuteJsonAsync<MediaItemDto>(t => _http.PostAsync($"/api/v1/audio-editor/rotators/{Uri.EscapeDataString(rotatorId)}/resolve", null, t), DefaultTimeout, ct)).Data;

    // ================= PLAYLISTS & SCHEDULES =================
    public async Task<List<PlaylistDto>> GetPlaylistsAsync(CancellationToken ct = default) =>
        (await ExecuteJsonAsync<List<PlaylistDto>>(t => _http.GetAsync("/api/v1/playlists", t), DefaultTimeout, ct)).Data ?? new();

    public Task<ApiResult> SavePlaylistWithResultAsync(PlaylistDto playlist, CancellationToken ct = default) =>
        ExecuteCommandAsync(t => _http.PostAsJsonAsync("/api/v1/playlists", playlist, t), $"Saved playlist '{playlist.Name}'.", DefaultTimeout, ct);
    public Task SavePlaylistAsync(PlaylistDto playlist) => SavePlaylistWithResultAsync(playlist);

    public Task<ApiResult> LoadPlaylistToQueueWithResultAsync(string playlistId, bool replace = false, QueueReplacementPolicy? policy = null, CancellationToken ct = default)
    {
        string url = $"/api/v1/playlists/{Uri.EscapeDataString(playlistId)}/load?replace={replace.ToString().ToLowerInvariant()}";
        if (policy.HasValue) url += $"&policy={(int)policy.Value}";
        return ExecuteCommandAsync(t => _http.PostAsync(url, null, t), "Loaded playlist to queue.", DefaultTimeout, ct);
    }
    public Task LoadPlaylistToQueueAsync(string playlistId, bool replace = false) => LoadPlaylistToQueueWithResultAsync(playlistId, replace);

    public Task<ApiResult> DeletePlaylistWithResultAsync(string playlistId, CancellationToken ct = default) =>
        ExecuteCommandAsync(t => _http.DeleteAsync($"/api/v1/playlists/{Uri.EscapeDataString(playlistId)}", t), "Deleted playlist.", DefaultTimeout, ct);
    public Task DeletePlaylistAsync(string playlistId) => DeletePlaylistWithResultAsync(playlistId);

    public async Task<List<ScheduleDto>> GetSchedulesAsync(CancellationToken ct = default) =>
        (await ExecuteJsonAsync<List<ScheduleDto>>(t => _http.GetAsync("/api/v1/schedules", t), DefaultTimeout, ct)).Data ?? new();

    public Task<ApiResult> SaveScheduleWithResultAsync(ScheduleDto schedule, CancellationToken ct = default) =>
        ExecuteCommandAsync(t => _http.PostAsJsonAsync("/api/v1/schedules", schedule, t), $"Saved schedule '{schedule.Name}'.", DefaultTimeout, ct);
    public Task SaveScheduleAsync(ScheduleDto schedule) => SaveScheduleWithResultAsync(schedule);

    public async Task<List<ScheduleEventDto>> GetScheduleEventsAsync(string? date = null, CancellationToken ct = default)
    {
        string url = string.IsNullOrWhiteSpace(date)
            ? "/api/v1/schedules/events"
            : $"/api/v1/schedules/events?date={Uri.EscapeDataString(date)}";
        return (await ExecuteJsonAsync<List<ScheduleEventDto>>(t => _http.GetAsync(url, t), DefaultTimeout, ct)).Data ?? new();
    }

    // ================= CARTWALL =================
    public async Task<List<CartWallItemDto>> GetCartsAsync(int bank = 1, CancellationToken ct = default) =>
        (await ExecuteJsonAsync<List<CartWallItemDto>>(t => _http.GetAsync($"/api/v1/carts?bank={bank}", t), DefaultTimeout, ct)).Data ?? new();

    public async Task<ApiResult<CartWallItemDto>> SaveCartWithResultAsync(CartWallItemDto cart, CancellationToken ct = default) =>
        await ExecuteJsonAsync<CartWallItemDto>(t => _http.PostAsJsonAsync("/api/v1/carts", cart, t), DefaultTimeout, ct);

    public async Task<CartWallItemDto?> SaveCartAsync(CartWallItemDto cart) =>
        (await SaveCartWithResultAsync(cart)).Data;

    public Task<ApiResult> TriggerCartWithResultAsync(string cartId, int bank = 1, CancellationToken ct = default) =>
        ExecuteCommandAsync(t => _http.PostAsync($"/api/v1/carts/{Uri.EscapeDataString(cartId)}/trigger?bank={bank}", null, t), "Cart triggered.", DefaultTimeout, ct);
    public Task TriggerCartAsync(string cartId, int bank = 1) => TriggerCartWithResultAsync(cartId, bank);

    public Task<ApiResult> StopAllCartsWithResultAsync(CancellationToken ct = default) =>
        ExecuteCommandAsync(t => _http.PostAsync("/api/v1/carts/stop-all", null, t), "Stopped all Cartwall channels.", DefaultTimeout, ct);
    public Task StopAllCartsAsync() => StopAllCartsWithResultAsync();

    public Task<ApiResult> StopCartWithResultAsync(string cartId, int fadeOutMs = 250, CancellationToken ct = default) =>
        ExecuteCommandAsync(t => _http.PostAsync($"/api/v1/carts/{Uri.EscapeDataString(cartId)}/stop?fadeOutMs={fadeOutMs}", null, t), "Cart stopped.", DefaultTimeout, ct);
    public Task StopCartAsync(string cartId, int fadeOutMs = 250) => StopCartWithResultAsync(cartId, fadeOutMs);

    public async Task<List<CartwallPageDto>> GetCartwallPagesAsync(CancellationToken ct = default) =>
        (await ExecuteJsonAsync<List<CartwallPageDto>>(t => _http.GetAsync("/api/v1/cartwall/pages", t), DefaultTimeout, ct)).Data ?? new();

    public async Task<(bool Ok, string Message, CartwallPageDto? Page)> CreateCartwallPageAsync(string name, string description = "", string operatedBy = "STUDIO_OP", UserRole role = UserRole.Administrator, CancellationToken ct = default)
    {
        var r = await ExecuteJsonAsync<CartwallPageActionResult>(t => _http.PostAsJsonAsync("/api/v1/cartwall/pages", new { Name = name, Description = description, OperatedBy = operatedBy, Role = (int)role }, t), DefaultTimeout, ct);
        return (r.Ok && (r.Data?.Ok ?? true), r.Ok ? (r.Data?.Message ?? r.Message) : r.Message, r.Data?.Page);
    }

    public async Task<(bool Ok, string Message)> RenameCartwallPageAsync(string pageId, string newName, string operatedBy = "STUDIO_OP", UserRole role = UserRole.Administrator, CancellationToken ct = default)
    {
        var r = await ExecuteJsonAsync<QueueActionResult>(t => _http.PutAsJsonAsync($"/api/v1/cartwall/pages/{Uri.EscapeDataString(pageId)}", new { NewName = newName, OperatedBy = operatedBy, Role = (int)role }, t), DefaultTimeout, ct);
        return (r.Ok && (r.Data?.Ok ?? true), r.Ok ? (r.Data?.Message ?? r.Message) : r.Message);
    }

    public async Task<(bool Ok, string Message)> DeleteCartwallPageAsync(string pageId, string operatedBy = "STUDIO_OP", UserRole role = UserRole.Administrator, CancellationToken ct = default)
    {
        var r = await ExecuteJsonAsync<QueueActionResult>(t => _http.DeleteAsync($"/api/v1/cartwall/pages/{Uri.EscapeDataString(pageId)}?operatedBy={Uri.EscapeDataString(operatedBy)}&role={(int)role}", t), DefaultTimeout, ct);
        return (r.Ok && (r.Data?.Ok ?? true), r.Ok ? (r.Data?.Message ?? r.Message) : r.Message);
    }

    public async Task<(bool Ok, string Message)> SwapCartwallButtonsAsync(int bankNumber, int slotA, int slotB, string operatedBy = "STUDIO_OP", CancellationToken ct = default)
    {
        var r = await ExecuteJsonAsync<QueueActionResult>(t => _http.PostAsJsonAsync("/api/v1/cartwall/buttons/swap", new { BankNumber = bankNumber, SlotA = slotA, SlotB = slotB, OperatedBy = operatedBy }, t), DefaultTimeout, ct);
        return (r.Ok && (r.Data?.Ok ?? true), r.Ok ? (r.Data?.Message ?? r.Message) : r.Message);
    }

    public async Task<(bool Ok, string Message)> DeleteCartwallButtonAsync(string cartId, string operatedBy = "STUDIO_OP", UserRole role = UserRole.Administrator, CancellationToken ct = default)
    {
        var r = await ExecuteJsonAsync<QueueActionResult>(t => _http.DeleteAsync($"/api/v1/cartwall/buttons/{Uri.EscapeDataString(cartId)}?operatedBy={Uri.EscapeDataString(operatedBy)}&role={(int)role}", t), DefaultTimeout, ct);
        return (r.Ok && (r.Data?.Ok ?? true), r.Ok ? (r.Data?.Message ?? r.Message) : r.Message);
    }

    private sealed record CartwallPageActionResult(bool Ok, string Message, CartwallPageDto? Page);

    // ================= DEVICES, LOGS, RTMS & TIME ANNOUNCER =================
    public async Task<List<AudioDeviceDto>> GetAudioDevicesAsync(CancellationToken ct = default) =>
        (await ExecuteJsonAsync<List<AudioDeviceDto>>(t => _http.GetAsync("/api/v1/devices", t), DefaultTimeout, ct)).Data ?? new();

    public Task<ApiResult> SwitchAudioDeviceWithResultAsync(AudioDeviceDto device, CancellationToken ct = default) =>
        ExecuteCommandAsync(t => _http.PostAsJsonAsync("/api/v1/devices/switch", device, t), $"Switched primary output to {device.FriendlyName}.", DefaultTimeout, ct);
    public Task SwitchAudioDeviceAsync(AudioDeviceDto device) => SwitchAudioDeviceWithResultAsync(device);

    public async Task<List<PlaybackLogDto>> GetPlaybackLogsAsync(int limit = 200, CancellationToken ct = default) =>
        (await ExecuteJsonAsync<List<PlaybackLogDto>>(t => _http.GetAsync($"/api/v1/logs/playback?limit={limit}", t), DefaultTimeout, ct)).Data ?? new();

    public async Task<List<ActivityLogDto>> GetActivityLogsAsync(int limit = 300, CancellationToken ct = default) =>
        (await ExecuteJsonAsync<List<ActivityLogDto>>(t => _http.GetAsync($"/api/v1/logs/activity?limit={limit}", t), DefaultTimeout, ct)).Data ?? new();

    public Task<ApiResult<RtmsSyncResponse>> TriggerRtmsSyncWithResultAsync(CancellationToken ct = default) =>
        ExecuteJsonAsync<RtmsSyncResponse>(t => _http.PostAsync("/api/v1/rtms/sync", null, t), HeavyOperationTimeout, ct);
    public Task TriggerRtmsSyncAsync() => TriggerRtmsSyncWithResultAsync();

    public async Task<TimeAnnouncerStateResponse?> GetTimeAnnouncerConfigAsync(CancellationToken ct = default) =>
        (await ExecuteJsonAsync<TimeAnnouncerStateResponse>(t => _http.GetAsync("/api/v1/time-announcer/config", t), DefaultTimeout, ct)).Data;

    public async Task<TimeAnnouncerConfigDto?> SaveTimeAnnouncerConfigAsync(TimeAnnouncerConfigDto config, CancellationToken ct = default) =>
        (await ExecuteJsonAsync<TimeAnnouncerConfigDto>(t => _http.PostAsJsonAsync("/api/v1/time-announcer/config", config, t), DefaultTimeout, ct)).Data;

    public async Task<TimeAnnouncerTriggerResponse?> TriggerTimeAnnouncementNowAsync(CancellationToken ct = default) =>
        (await ExecuteJsonAsync<TimeAnnouncerTriggerResponse>(t => _http.PostAsync("/api/v1/time-announcer/trigger", null, t), DefaultTimeout, ct)).Data;

    // --- Studio Prelisten / PFL (Pre-Fade Listen / Cue) Methods ---
    public async Task<PrelistenStatusDto?> GetPrelistenStatusAsync(CancellationToken ct = default) =>
        (await ExecuteJsonAsync<PrelistenStatusDto>(t => _http.GetAsync("/api/v1/prelisten/status", t), DefaultTimeout, ct)).Data;

    public async Task<PrelistenStatusDto?> StartPrelistenAsync(string mediaId, long? startAtMs = null, CancellationToken ct = default) =>
        (await ExecuteJsonAsync<PrelistenStatusDto>(t => _http.PostAsJsonAsync("/api/v1/prelisten/start", new { MediaId = mediaId, StartAtMs = startAtMs }, t), DefaultTimeout, ct)).Data;

    public async Task<PrelistenStatusDto?> TogglePausePrelistenAsync(CancellationToken ct = default) =>
        (await ExecuteJsonAsync<PrelistenStatusDto>(t => _http.PostAsync("/api/v1/prelisten/pause", null, t), DefaultTimeout, ct)).Data;

    public async Task<PrelistenStatusDto?> StopPrelistenAsync(CancellationToken ct = default) =>
        (await ExecuteJsonAsync<PrelistenStatusDto>(t => _http.PostAsync("/api/v1/prelisten/stop", null, t), DefaultTimeout, ct)).Data;

    public async Task<PrelistenStatusDto?> SeekPrelistenAsync(long positionMs, CancellationToken ct = default) =>
        (await ExecuteJsonAsync<PrelistenStatusDto>(t => _http.PostAsJsonAsync("/api/v1/prelisten/seek", new { PositionMs = positionMs }, t), DefaultTimeout, ct)).Data;

    public async Task<PrelistenStatusDto?> SetPrelistenVolumeAsync(double volumeDb, CancellationToken ct = default) =>
        (await ExecuteJsonAsync<PrelistenStatusDto>(t => _http.PostAsJsonAsync("/api/v1/prelisten/volume", new { MasterVolumeDb = volumeDb }, t), DefaultTimeout, ct)).Data;

    public async Task<MediaItemDto?> SaveCuePointsAsync(string mediaId, long? cueInMs = null, long? cueOutMs = null, long? introMs = null, long? outroMs = null, CancellationToken ct = default) =>
        (await ExecuteJsonAsync<MediaItemDto>(t => _http.PostAsJsonAsync("/api/v1/prelisten/cue-points", new
        {
            MediaId = mediaId,
            CueInMs = cueInMs,
            CueOutMs = cueOutMs,
            IntroMs = introMs,
            OutroMs = outroMs
        }, t), DefaultTimeout, ct)).Data;

    public Task<ApiResult> SwitchMonitorDeviceWithResultAsync(AudioDeviceDto device, CancellationToken ct = default) =>
        ExecuteCommandAsync(t => _http.PostAsJsonAsync("/api/v1/prelisten/device", device, t), $"Switched PFL monitor to {device.FriendlyName}.", DefaultTimeout, ct);
    public Task SwitchMonitorDeviceAsync(AudioDeviceDto device) => SwitchMonitorDeviceWithResultAsync(device);

    public async Task<ApiResult<PrelistenStatusDto>> StartPrelistenFileWithResultAsync(string filePath, string? title = null, long durationMs = 0, long? startAtMs = null, CancellationToken ct = default) =>
        await ExecuteJsonAsync<PrelistenStatusDto>(t => _http.PostAsJsonAsync("/api/v1/prelisten/start-file", new { FilePath = filePath, Title = title, DurationMs = durationMs, StartAtMs = startAtMs }, t), DefaultTimeout, ct);

    public async Task<PrelistenStatusDto?> StartPrelistenFileAsync(string filePath, string? title = null, long durationMs = 0, long? startAtMs = null) =>
        (await StartPrelistenFileWithResultAsync(filePath, title, durationMs, startAtMs)).Data;

    public async Task<ApiResult<PrelistenStatusDto>> StartPrelistenSegueWithResultAsync(SeguePreviewRenderRequestDto req, CancellationToken ct = default) =>
        await ExecuteJsonAsync<PrelistenStatusDto>(t => _http.PostAsJsonAsync("/api/v1/prelisten/start-segue", req, t), HeavyOperationTimeout, ct);

    // --- Voice Tracker Methods ---
    public async Task<VoiceTrackSessionDto?> GetVoiceTrackSessionAsync(string playlistEntryId, CancellationToken ct = default) =>
        (await ExecuteJsonAsync<VoiceTrackSessionDto>(t => _http.GetAsync($"/api/v1/voice-tracker/session/{Uri.EscapeDataString(playlistEntryId)}", t), DefaultTimeout, ct)).Data;

    public async Task<List<VoiceTrackVersionDto>> GetVoiceTrackVersionsAsync(string sessionId, CancellationToken ct = default) =>
        (await ExecuteJsonAsync<List<VoiceTrackVersionDto>>(t => _http.GetAsync($"/api/v1/voice-tracker/versions/{Uri.EscapeDataString(sessionId)}", t), DefaultTimeout, ct)).Data ?? new();

    public async Task<SaveVoiceTrackResponseDto?> SaveVoiceTrackAsync(SaveVoiceTrackRequestDto req, CancellationToken ct = default)
    {
        var r = await ExecuteJsonAsync<SaveVoiceTrackResponseDto>(t => _http.PostAsJsonAsync("/api/v1/voice-tracker/save", req, t), DefaultTimeout, ct);
        return r.Data ?? new SaveVoiceTrackResponseDto { Ok = false, Message = r.Message };
    }

    public async Task<(bool Ok, string Message)> UpdateVoiceTrackDistributionAsync(string sessionId, string destinationStation, bool isOverride, string reason, string operatedBy = "STUDIO_OP", UserRole role = UserRole.Administrator, CancellationToken ct = default)
    {
        var r = await ExecuteJsonAsync<QueueActionResult>(t => _http.PostAsJsonAsync("/api/v1/voice-tracker/distribution", new
        {
            SessionId = sessionId,
            DestinationStation = destinationStation,
            IsOverride = isOverride,
            Reason = reason,
            OperatedBy = operatedBy,
            Role = (int)role
        }, t), DefaultTimeout, ct);
        return (r.Ok && (r.Data?.Ok ?? true), r.Ok ? (r.Data?.Message ?? r.Message) : r.Message);
    }

    public Task<ApiResult> LogVoiceTrackEventAsync(string action, string details, string entityId = "", string operatedBy = "STUDIO_OP", CancellationToken ct = default) =>
        ExecuteCommandAsync(t => _http.PostAsJsonAsync("/api/v1/voice-tracker/log-event", new { Action = action, Details = details, EntityId = entityId, OperatedBy = operatedBy }, t), "Logged event.", DefaultTimeout, ct);

    // ================= SETTINGS =================
    public async Task<Dictionary<string, string?>> GetSystemSettingsAsync(CancellationToken ct = default) =>
        (await ExecuteJsonAsync<Dictionary<string, string?>>(t => _http.GetAsync("/api/v1/settings", t), DefaultTimeout, ct)).Data ?? new();

    public Task<ApiResult> SaveSystemSettingsWithResultAsync(Dictionary<string, string> settings, CancellationToken ct = default) =>
        ExecuteCommandAsync(t => _http.PostAsJsonAsync("/api/v1/settings", settings, t), "Settings saved.", DefaultTimeout, ct);
    public Task SaveSystemSettingsAsync(Dictionary<string, string> settings) => SaveSystemSettingsWithResultAsync(settings);

    public async Task<(bool Online, string Message)> TestLocalApiAsync(CancellationToken ct = default)
    {
        var r = await ExecuteJsonAsync<PlaybackTelemetryDto>(t => _http.GetAsync("/api/v1/telemetry", t), DefaultTimeout, ct);
        return r.Ok
            ? (true, $"HTTP {r.StatusCode} OK — Service online at {_baseUrl}")
            : (false, r.Message);
    }

    public async Task<ApiResult<RtmsTestResponse>> TestRtmsConnectionWithResultAsync(CancellationToken ct = default) =>
        await ExecuteJsonAsync<RtmsTestResponse>(t => _http.PostAsync("/api/v1/settings/test-rtms", null, t), HeavyOperationTimeout, ct);

    public async Task<RtmsTestResponse?> TestRtmsConnectionAsync() =>
        (await TestRtmsConnectionWithResultAsync()).Data;

    // --- Tier 2: Format Clocks & Now-Playing Export ---
    public async Task<List<FormatClockDto>> GetFormatClocksAsync(CancellationToken ct = default) =>
        (await ExecuteJsonAsync<List<FormatClockDto>>(t => _http.GetAsync("/api/v1/clocks", t), DefaultTimeout, ct)).Data ?? new();

    public async Task<FormatClockDto?> SaveFormatClockAsync(FormatClockDto clock, CancellationToken ct = default) =>
        (await ExecuteJsonAsync<FormatClockDto>(t => _http.PostAsJsonAsync("/api/v1/clocks", clock, t), DefaultTimeout, ct)).Data;

    public Task<ApiResult> DeleteFormatClockWithResultAsync(string clockId, CancellationToken ct = default) =>
        ExecuteCommandAsync(t => _http.DeleteAsync($"/api/v1/clocks/{Uri.EscapeDataString(clockId)}", t), "Format clock deleted.", DefaultTimeout, ct);
    public Task DeleteFormatClockAsync(string clockId) => DeleteFormatClockWithResultAsync(clockId);

    public async Task<ApiResult<GenerateClockLogResultDto>> GenerateFormatClockLogWithResultAsync(string clockId, bool loadToQueue = true, bool replaceQueue = false, QueueReplacementPolicy? policy = null, CancellationToken ct = default)
    {
        string url = $"/api/v1/clocks/{Uri.EscapeDataString(clockId)}/generate?loadToQueue={loadToQueue.ToString().ToLowerInvariant()}&replaceQueue={replaceQueue.ToString().ToLowerInvariant()}";
        if (policy.HasValue) url += $"&policy={(int)policy.Value}";
        return await ExecuteJsonAsync<GenerateClockLogResultDto>(t => _http.PostAsync(url, null, t), DefaultTimeout, ct);
    }

    public async Task<GenerateClockLogResultDto?> GenerateFormatClockLogAsync(string clockId, bool loadToQueue = true, bool replaceQueue = false) =>
        (await GenerateFormatClockLogWithResultAsync(clockId, loadToQueue, replaceQueue)).Data;

    public async Task<NowPlayingExportConfigDto?> GetNowPlayingConfigAsync(CancellationToken ct = default) =>
        (await ExecuteJsonAsync<NowPlayingExportConfigDto>(t => _http.GetAsync("/api/v1/now-playing/config", t), DefaultTimeout, ct)).Data;

    public async Task<ApiResult<NowPlayingExportConfigDto>> SaveNowPlayingConfigWithResultAsync(NowPlayingExportConfigDto cfg, CancellationToken ct = default) =>
        await ExecuteJsonAsync<NowPlayingExportConfigDto>(t => _http.PostAsJsonAsync("/api/v1/now-playing/config", cfg, t), DefaultTimeout, ct);

    public async Task<NowPlayingExportConfigDto?> SaveNowPlayingConfigAsync(NowPlayingExportConfigDto cfg) =>
        (await SaveNowPlayingConfigWithResultAsync(cfg)).Data;

    public async Task<(bool Ok, string Message)> TestNowPlayingExportAsync(CancellationToken ct = default)
    {
        var r = await ExecuteJsonAsync<QueueActionResult>(t => _http.PostAsync("/api/v1/now-playing/test", null, t), DefaultTimeout, ct);
        return (r.Ok && (r.Data?.Ok ?? true), r.Ok ? (r.Data?.Message ?? r.Message) : r.Message);
    }

    // --- Tier 3: Maintenance (Online Backups & Integrity Scanner) + GPIO Bridge ---
    public async Task<ApiResult<MaintenanceStatusDto>> GetMaintenanceStatusWithResultAsync(CancellationToken ct = default) =>
        await ExecuteJsonAsync<MaintenanceStatusDto>(t => _http.GetAsync("/api/v1/maintenance/status", t), DefaultTimeout, ct);

    public async Task<MaintenanceStatusDto?> GetMaintenanceStatusAsync() =>
        (await GetMaintenanceStatusWithResultAsync()).Data;

    public async Task<ApiResult<MaintenanceStatusDto>> RunDatabaseBackupNowWithResultAsync(CancellationToken ct = default) =>
        await ExecuteJsonAsync<MaintenanceStatusDto>(t => _http.PostAsync("/api/v1/maintenance/backup-now", null, t), HeavyOperationTimeout, ct);

    public async Task<MaintenanceStatusDto?> RunDatabaseBackupNowAsync() =>
        (await RunDatabaseBackupNowWithResultAsync()).Data;

    public async Task<ApiResult<MaintenanceStatusDto>> RunMediaIntegrityScanWithResultAsync(CancellationToken ct = default) =>
        await ExecuteJsonAsync<MaintenanceStatusDto>(t => _http.PostAsync("/api/v1/maintenance/scan-media", null, t), HeavyOperationTimeout, ct);

    public async Task<MaintenanceStatusDto?> RunMediaIntegrityScanAsync() =>
        (await RunMediaIntegrityScanWithResultAsync()).Data;

    public async Task<ApiResult<GpioTriggerResponseDto>> TriggerGpioCommandWithResultAsync(string command, string? target = null, string source = "STUDIO_GPIO_TEST", CancellationToken ct = default) =>
        await ExecuteJsonAsync<GpioTriggerResponseDto>(t => _http.PostAsJsonAsync("/api/v1/gpio/trigger", new GpioTriggerRequestDto(command, target, source), t), DefaultTimeout, ct);

    public async Task<GpioTriggerResponseDto?> TriggerGpioCommandAsync(string command, string? target = null, string source = "STUDIO_GPIO_TEST") =>
        (await TriggerGpioCommandWithResultAsync(command, target, source)).Data;

    // --- RTMS Auth & Ad Campaign Scheduling ---
    public async Task<(bool Ok, string Message)> LoginToRtmsAsync(string baseUrl, string email, string password, CancellationToken ct = default)
    {
        var r = await ExecuteJsonAsync<QueueActionResult>(t => _http.PostAsJsonAsync("/api/v1/rtms/login", new { BaseUrl = baseUrl, Email = email, Password = password }, t), HeavyOperationTimeout, ct);
        return (r.Ok && (r.Data?.Ok ?? true), r.Ok ? (r.Data?.Message ?? r.Message) : r.Message);
    }

    public async Task<(bool Ok, string Message)> SaveValidatedScheduleAsync(ScheduleDto schedule, CancellationToken ct = default)
    {
        var r = await ExecuteJsonAsync<QueueActionResult>(t => _http.PostAsJsonAsync("/api/v1/schedules/create-validated", schedule, t), DefaultTimeout, ct);
        return (r.Ok && (r.Data?.Ok ?? true), r.Ok ? (r.Data?.Message ?? r.Message) : r.Message);
    }

    public Task<ApiResult> DeleteScheduleWithResultAsync(string scheduleId, CancellationToken ct = default) =>
        ExecuteCommandAsync(t => _http.DeleteAsync($"/api/v1/schedules/{Uri.EscapeDataString(scheduleId)}", t), "Schedule deleted.", DefaultTimeout, ct);
    public Task DeleteScheduleAsync(string scheduleId) => DeleteScheduleWithResultAsync(scheduleId);

    public async Task<ApiResult<List<ScheduleEventDto>>> MaterializeTodayScheduleEventsWithResultAsync(CancellationToken ct = default) =>
        await ExecuteJsonAsync<List<ScheduleEventDto>>(t => _http.PostAsync("/api/v1/schedules/materialize", null, t), DefaultTimeout, ct);

    public async Task<List<ScheduleEventDto>> MaterializeTodayScheduleEventsAsync() =>
        (await MaterializeTodayScheduleEventsWithResultAsync()).Data ?? new();

    public async Task<(bool Ok, string Message)> QueueScheduledAdEventNextAsync(string eventId, CancellationToken ct = default)
    {
        var r = await ExecuteJsonAsync<QueueActionResult>(t => _http.PostAsync($"/api/v1/schedules/fire-event/{Uri.EscapeDataString(eventId)}", null, t), DefaultTimeout, ct);
        return (r.Ok && (r.Data?.Ok ?? true), r.Ok ? (r.Data?.Message ?? r.Message) : r.Message);
    }

    public Task<ApiResult> ClearAllDemoRecordsWithResultAsync(CancellationToken ct = default) =>
        ExecuteCommandAsync(t => _http.PostAsync("/api/v1/admin/clear-demo-records", null, t), "Cleared operational and demo records.", DefaultTimeout, ct);
    public Task ClearAllDemoRecordsAsync() => ClearAllDemoRecordsWithResultAsync();

    public Task<ApiResult> ShutdownServiceWithResultAsync(CancellationToken ct = default) =>
        ExecuteCommandAsync(t => _http.PostAsync("/api/v1/admin/shutdown", null, t), "Service shutdown initiated.", TimeSpan.FromSeconds(5), ct);
    public Task ShutdownServiceAsync() => ShutdownServiceWithResultAsync();

    public async ValueTask DisposeAsync()
    {
        _disposeCts.Cancel();
        await _hubConnection.DisposeAsync();
        _http.Dispose();
        _disposeCts.Dispose();
    }
}

public sealed record OperatorLoginResponse(string Token, string UserId, string Username, string DisplayName, string Role);
public sealed record TimeAnnouncerStateResponse(TimeAnnouncerConfigDto Config, List<string> AvailableVoices);
public sealed record TimeAnnouncerTriggerResponse(string SpokenPhrase, long DurationMs, DateTime TriggeredAtUtc);
public sealed record RtmsTestResponse(bool Online, int SchedulesPulled, int MediaDownloaded, int OutboundLogsSynced, int PendingOutboundCount, string StatusMessage);
public sealed record RtmsSyncResponse(bool Success, int SchedulesPulled, int MediaDownloaded, int OutboundLogsSynced, int PendingOutboundCount, string StatusMessage);
public sealed record QueueActionResult(bool Ok, string Message);
