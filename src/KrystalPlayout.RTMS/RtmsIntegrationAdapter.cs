using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using KrystalPlayout.Data;
using KrystalPlayout.Shared;

namespace KrystalPlayout.RTMS;

public sealed record RtmsSyncSummary(
    bool Success,
    int SchedulesPulled,
    int MediaDownloaded,
    int OutboundLogsSynced,
    int PendingOutboundCount,
    string StatusMessage,
    IReadOnlyList<string>? RemovedQueueItemIds = null,
    IReadOnlyList<string>? CancelledEventIds = null);

/// <summary>
/// Krystal RTMS Integration Adapter.
/// Connects to the existing Krystal Radio Traffic Management System (Laravel + Sanctum) without modifying RTMS authentication logic.
/// Pulls approved commercial schedules & audio files, and dispatches verified transmission records via persistent outbox queue.
/// Local playout remains 100% operational when RTMS or internet connectivity is unavailable.
/// </summary>
public sealed class RtmsIntegrationAdapter
{
    private readonly HttpClient _httpClient;
    private readonly PlayoutRepository _repository;
    private readonly StationClock _stationClock;
    private readonly string _commercialMediaStorageDir;
    private string? _sanctumBearerToken;

    public bool IsOnline { get; private set; }
    public DateTime? LastSuccessfulSyncUtc { get; private set; }
    public string LastStatusMessage { get; private set; } = "Standby (Local Autonomous Mode)";
    public StationClock Clock => _stationClock;

    public RtmsIntegrationAdapter(
        HttpClient httpClient,
        PlayoutRepository repository,
        string? commercialMediaStorageDir = null,
        StationClock? stationClock = null)
    {
        _httpClient = httpClient;
        _repository = repository;
        _stationClock = stationClock ?? new StationClock();
        _commercialMediaStorageDir = commercialMediaStorageDir ?? Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData),
            "KrystalTechnologies",
            "KrystalPlayout",
            "MediaBank",
            "Commercials");
        Directory.CreateDirectory(_commercialMediaStorageDir);
    }

    public void SetBearerToken(string token)
    {
        _sanctumBearerToken = token;
        _httpClient.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
    }

    /// <summary>
    /// Authenticates against existing Krystal RTMS POST /api/auth/login endpoint and caches the Sanctum token.
    /// </summary>
    public async Task<bool> AuthenticateWithRtmsAsync(string baseUrl, string email, string password, CancellationToken ct = default)
    {
        try
        {
            string url = $"{baseUrl.TrimEnd('/')}/auth/login";
            using var response = await _httpClient.PostAsJsonAsync(url, new
            {
                email,
                password,
                device_name = $"KrystalPlayout-{Environment.MachineName}"
            }, ct);

            if (!response.IsSuccessStatusCode)
            {
                LastStatusMessage = $"RTMS Auth HTTP {(int)response.StatusCode}";
                return false;
            }

            using var doc = await JsonDocument.ParseAsync(await response.Content.ReadAsStreamAsync(ct), cancellationToken: ct);
            if (doc.RootElement.TryGetProperty("token", out var tokenProp) && tokenProp.GetString() is { Length: > 0 } token)
            {
                SetBearerToken(token);
                await _repository.SetSettingAsync("RtmsBaseUrl", baseUrl.TrimEnd('/'), "RTMS_AUTH", ct);
                await _repository.SetSettingAsync("RtmsApiKey", token, "RTMS_AUTH", ct);
                await _repository.RecordActivityLogAsync("RTMS_AUTH", "Operator", "RTMS_LOGIN", $"Authenticated with Krystal RTMS at {baseUrl}", "RTMS", "", ct);
                IsOnline = true;
                LastStatusMessage = "Authenticated with Krystal RTMS";
                return true;
            }

            return false;
        }
        catch (Exception ex)
        {
            IsOnline = false;
            LastStatusMessage = $"RTMS Unreachable ({ex.Message})";
            return false;
        }
    }

    public async Task<RtmsSyncSummary> SynchronizeAsync(CancellationToken ct = default)
    {
        string baseUrl = (await _repository.GetSettingAsync("RtmsBaseUrl", ct)) ?? "http://127.0.0.1:8000/api";
        baseUrl = baseUrl.TrimEnd('/');

        // Auto-load persisted Sanctum Bearer Token if not yet attached in memory
        if (string.IsNullOrWhiteSpace(_sanctumBearerToken))
        {
            string? savedToken = await _repository.GetSettingAsync("RtmsApiKey", ct);
            if (!string.IsNullOrWhiteSpace(savedToken))
                SetBearerToken(savedToken.Trim());
        }

        int schedulesPulled = 0;
        int mediaDownloaded = 0;
        int outboundSynced = 0;

        // Hydrate persisted station timezone before contacting RTMS so outages/invalid responses preserve last valid config.
        string? savedTz = await _repository.GetSettingAsync("TimeZoneId", ct);
        if (!string.IsNullOrWhiteSpace(savedTz))
            _stationClock.TrySetTimeZone(savedTz);

        try
        {
            // 1. Check RTMS health endpoint: GET /api/health (short 5s timeout so offline detection stays snappy)
            using (var healthCts = CancellationTokenSource.CreateLinkedTokenSource(ct))
            {
                healthCts.CancelAfter(TimeSpan.FromSeconds(5));
                using var healthRes = await _httpClient.GetAsync($"{baseUrl}/health", healthCts.Token);
                if (!healthRes.IsSuccessStatusCode)
                {
                    IsOnline = false;
                    var pending = await _repository.GetPendingSyncQueueItemsAsync(ct);
                    LastStatusMessage = $"RTMS Offline (HTTP {(int)healthRes.StatusCode}) — {pending.Count} log(s) queued locally.";
                    return new RtmsSyncSummary(false, 0, 0, 0, pending.Count, LastStatusMessage);
                }
            }

            IsOnline = true;

            // 1b. Sync Authoritative Station Settings (Timezone + Priority 1 Conflict Mode), preserving last valid local value if unavailable or invalid.
            await SyncStationSettingsFromRtmsAsync(baseUrl, ct);

            // 2. Pull Approved Advertising Schedules: GET /api/schedules
            using var schedRes = await _httpClient.GetAsync($"{baseUrl}/schedules", ct);
            if (!schedRes.IsSuccessStatusCode)
            {
                string errBody = await schedRes.Content.ReadAsStringAsync(ct);
                var pending = await _repository.GetPendingSyncQueueItemsAsync(ct);
                bool isLicenseLock = (int)schedRes.StatusCode == 403 && errBody.Contains("LICENSE_LOCKDOWN", StringComparison.OrdinalIgnoreCase);
                LastStatusMessage = (int)schedRes.StatusCode == 401
                    ? "RTMS Authentication Required (HTTP 401) — reconnect with valid RTMS credentials."
                    : isLicenseLock
                        ? "RTMS License Lockdown (HTTP 403) — verify RTMS server license."
                        : $"RTMS Schedule Pull Failed (HTTP {(int)schedRes.StatusCode}) — {pending.Count} log(s) queued locally.";
                return new RtmsSyncSummary(false, 0, 0, 0, pending.Count, LastStatusMessage);
            }

            string rawSchedulesBody = await schedRes.Content.ReadAsStringAsync(ct);
            if (string.IsNullOrWhiteSpace(rawSchedulesBody))
            {
                var pending = await _repository.GetPendingSyncQueueItemsAsync(ct);
                LastStatusMessage = $"RTMS Schedule Pull Failed (Empty response) — {pending.Count} log(s) queued locally.";
                return new RtmsSyncSummary(false, 0, 0, 0, pending.Count, LastStatusMessage);
            }

            var removedQueueIds = new List<string>();
            var cancelledEventIds = new List<string>();
            var activeRtmsScheduleIds = new HashSet<int>();
            var syncedSchedules = new List<(ScheduleDto Schedule, List<ScheduleExceptionDto> Exceptions)>();
            bool responseIsCompleteAuthoritative = false;

            using (var doc = JsonDocument.Parse(rawSchedulesBody))
            {
                JsonElement root = doc.RootElement;
                JsonElement arrayEl = default;
                bool looksPaginatedOrIncomplete = false;

                if (root.ValueKind == JsonValueKind.Array)
                {
                    arrayEl = root;
                    responseIsCompleteAuthoritative = true;
                }
                else if (root.ValueKind == JsonValueKind.Object)
                {
                    if (root.TryGetProperty("next_page_url", out var nextPageProp) && nextPageProp.ValueKind != JsonValueKind.Null)
                        looksPaginatedOrIncomplete = true;
                    if (root.TryGetProperty("has_more", out var hasMoreProp) && hasMoreProp.ValueKind == JsonValueKind.True)
                        looksPaginatedOrIncomplete = true;
                    if (root.TryGetProperty("current_page", out var curPageProp) && curPageProp.TryGetInt32(out int curPage) &&
                        root.TryGetProperty("last_page", out var lastPageProp) && lastPageProp.TryGetInt32(out int lastPage) &&
                        curPage < lastPage)
                    {
                        looksPaginatedOrIncomplete = true;
                    }

                    if (root.TryGetProperty("data", out var dataProp) && dataProp.ValueKind == JsonValueKind.Array)
                    {
                        arrayEl = dataProp;
                        responseIsCompleteAuthoritative = !looksPaginatedOrIncomplete;
                    }
                }

                if (arrayEl.ValueKind != JsonValueKind.Array || looksPaginatedOrIncomplete)
                {
                    var pending = await _repository.GetPendingSyncQueueItemsAsync(ct);
                    LastStatusMessage = looksPaginatedOrIncomplete
                        ? $"RTMS Schedule Pull Incomplete (Paginated/Truncated response) — {pending.Count} log(s) queued locally."
                        : $"RTMS Schedule Pull Failed (Unexpected payload structure) — {pending.Count} log(s) queued locally.";
                    return new RtmsSyncSummary(false, 0, 0, 0, pending.Count, LastStatusMessage);
                }

                foreach (var item in arrayEl.EnumerateArray())
                {
                    if (item.ValueKind != JsonValueKind.Object)
                    {
                        responseIsCompleteAuthoritative = false;
                        continue;
                    }

                    int rtmsScheduleId = item.TryGetProperty("id", out var idP) && idP.TryGetInt32(out int idVal) ? idVal : 0;
                    if (rtmsScheduleId <= 0)
                    {
                        responseIsCompleteAuthoritative = false;
                        continue;
                    }

                    activeRtmsScheduleIds.Add(rtmsScheduleId);

                    string productName = GetStringOrDefault(item, "product_name", $"Campaign #{rtmsScheduleId}");
                    string mediaNumber = GetStringOrDefault(item, "media_number", $"ADV-{rtmsScheduleId}");
                    string startDate = GetStringOrDefault(item, "start_date", DateTime.UtcNow.ToString("yyyy-MM-dd"))[..10];
                    string endDate = GetStringOrDefault(item, "end_date", DateTime.UtcNow.AddMonths(1).ToString("yyyy-MM-dd"))[..10];
                    int durationSec = item.TryGetProperty("duration", out var durP) && durP.TryGetInt32(out int dVal) ? dVal : 30;
                    int priority = item.TryGetProperty("priority", out var prioP) && prioP.TryGetInt32(out int pVal) ? pVal : 5;
                    string status = GetStringOrDefault(item, "status", "active");

                    string clientName = "Commercial Advertiser";
                    string contractNumber = $"CNT-{rtmsScheduleId}";
                    int? clientCategoryId = null;
                    string? clientCategoryName = null;
                    string? competitorGroup = GetOptionalString(item, "competitor_group");
                    bool exclusivePriorityOne = TryGetBooleanProperty(item, "exclusive_priority_one");

                    if (item.TryGetProperty("client", out var clientObj) && clientObj.ValueKind == JsonValueKind.Object)
                    {
                        clientName = GetStringOrDefault(clientObj, "name", clientName);
                        contractNumber = GetStringOrDefault(clientObj, "contract_number", contractNumber);
                        if (clientObj.TryGetProperty("category_id", out var catIdP) && catIdP.TryGetInt32(out int cid))
                            clientCategoryId = cid;
                        if (clientObj.TryGetProperty("category", out var catObj) && catObj.ValueKind == JsonValueKind.Object)
                            clientCategoryName = GetOptionalString(catObj, "name");
                        if (string.IsNullOrWhiteSpace(competitorGroup))
                            competitorGroup = GetOptionalString(clientObj, "competitor_group");
                    }

                    var weeksOfMonth = new List<string>();
                    if (item.TryGetProperty("weeks_of_month", out var weeksArr) && weeksArr.ValueKind == JsonValueKind.Array)
                    {
                        foreach (var w in weeksArr.EnumerateArray())
                        {
                            if (w.ValueKind == JsonValueKind.Number && w.TryGetInt32(out int wVal))
                            {
                                string numStr = wVal.ToString(System.Globalization.CultureInfo.InvariantCulture);
                                weeksOfMonth.Add(StationClock.TryNormalizeWeekToken(numStr, out var canonical) ? canonical : numStr);
                            }
                            else if (w.ValueKind == JsonValueKind.String)
                            {
                                string? sVal = w.GetString();
                                if (!string.IsNullOrWhiteSpace(sVal))
                                    weeksOfMonth.Add(StationClock.TryNormalizeWeekToken(sVal, out var canonical) ? canonical : sVal.Trim());
                            }
                        }
                    }

                    var days = new List<string>();
                    if (item.TryGetProperty("days_of_week", out var daysArr) && daysArr.ValueKind == JsonValueKind.Array)
                    {
                        foreach (var d in daysArr.EnumerateArray())
                        {
                            string? ds = CoerceDayOfWeekToken(d);
                            if (!string.IsNullOrWhiteSpace(ds)) days.Add(ds);
                        }
                    }

                    var hours = new List<string>();
                    if (item.TryGetProperty("hour_points", out var hoursArr) && hoursArr.ValueKind == JsonValueKind.Array)
                    {
                        foreach (var h in hoursArr.EnumerateArray())
                        {
                            string? hs = CoerceJsonString(h);
                            if (!string.IsNullOrWhiteSpace(hs)) hours.Add(hs);
                        }
                    }

                    // Parse per-date RTMS schedule exceptions into dedicated schedule_exceptions table (never mutate master schedule!)
                    string localScheduleId = $"RTMS-SCH-{rtmsScheduleId}";
                    var parsedExceptions = new List<ScheduleExceptionDto>();
                    if (item.TryGetProperty("exceptions", out var excArr) && excArr.ValueKind == JsonValueKind.Array)
                    {
                        foreach (var ex in excArr.EnumerateArray())
                        {
                            string exDate = GetStringOrDefault(ex, "exception_date", "");
                            if (exDate.Length >= 10) exDate = exDate[..10];
                            if (string.IsNullOrWhiteSpace(exDate)) continue;

                            string exType = GetStringOrDefault(ex, "type", "").Trim().ToLowerInvariant();
                            string origTime = GetStringOrDefault(ex, "original_time", "");
                            string newTime = GetStringOrDefault(ex, "new_time", "");
                            string reason = GetStringOrDefault(ex, "reason", "");
                            List<string>? overrideHours = null;
                            if (ex.TryGetProperty("hour_points_override", out var ovProp) && ovProp.ValueKind == JsonValueKind.Array)
                            {
                                overrideHours = new List<string>();
                                foreach (var ov in ovProp.EnumerateArray())
                                {
                                    string? s = CoerceJsonString(ov);
                                    if (!string.IsNullOrWhiteSpace(s)) overrideHours.Add(s);
                                }
                            }

                            string exId = ex.TryGetProperty("id", out var exIdP) && exIdP.ValueKind == JsonValueKind.Number
                                ? $"RTMS-EX-{rtmsScheduleId}-{exIdP.GetInt32()}"
                                : $"RTMS-EX-{rtmsScheduleId}-{exDate}-{Guid.NewGuid():N}";

                            parsedExceptions.Add(new ScheduleExceptionDto
                            {
                                Id = exId,
                                ScheduleId = localScheduleId,
                                ExceptionDate = exDate,
                                ExceptionType = exType,
                                OriginalTime = string.IsNullOrWhiteSpace(origTime) ? null : origTime,
                                NewTime = string.IsNullOrWhiteSpace(newTime) ? null : newTime,
                                HourPointsOverride = overrideHours,
                                Reason = string.IsNullOrWhiteSpace(reason) ? null : reason
                            });
                        }
                    }

                    string? localMediaId = null;
                    int? rtmsMediaId = item.TryGetProperty("media_id", out var midP) && midP.ValueKind == JsonValueKind.Number && midP.TryGetInt32(out int mVal)
                        ? mVal
                        : null;

                    if (rtmsMediaId.HasValue)
                    {
                        localMediaId = $"RTMS-MED-{rtmsMediaId.Value}";
                        string fileName = $"{mediaNumber}_{rtmsMediaId.Value}.mp3";
                        long? expectedRemoteSize = null;
                        string? expectedRemoteChecksum = null;
                        if (item.TryGetProperty("media", out var mediaObj) && mediaObj.ValueKind == JsonValueKind.Object)
                        {
                            fileName = GetStringOrDefault(mediaObj, "filename", GetStringOrDefault(mediaObj, "original_filename", fileName));
                            if (mediaObj.TryGetProperty("file_size", out var fsP) && fsP.ValueKind == JsonValueKind.Number && fsP.TryGetInt64(out long rSize) && rSize > 0)
                                expectedRemoteSize = rSize;
                            expectedRemoteChecksum = GetOptionalString(mediaObj, "checksum") ?? GetOptionalString(mediaObj, "sha256");
                        }

                        string baseFile = Path.GetFileName(fileName);
                        string safeFileName = baseFile.StartsWith($"rtms_{rtmsMediaId.Value}_", StringComparison.OrdinalIgnoreCase)
                            ? baseFile
                            : $"rtms_{rtmsMediaId.Value}_{baseFile}";
                        string localFilePath = Path.Combine(_commercialMediaStorageDir, safeFileName);
                        var existingLocalInfo = File.Exists(localFilePath) ? new FileInfo(localFilePath) : null;
                        bool sizeMismatch = existingLocalInfo != null && expectedRemoteSize.HasValue && existingLocalInfo.Length != expectedRemoteSize.Value;
                        bool checksumMismatch = existingLocalInfo != null && !string.IsNullOrWhiteSpace(expectedRemoteChecksum) &&
                            !string.Equals(PlayoutRepository.ComputeFileSha256(localFilePath), expectedRemoteChecksum.Trim(), StringComparison.OrdinalIgnoreCase);

                        bool needsDownload = existingLocalInfo == null || existingLocalInfo.Length == 0 || sizeMismatch || checksumMismatch;
                        if (needsDownload)
                        {
                            bool downloaded = await TryDownloadCommercialAudioAsync(baseUrl, rtmsMediaId.Value, localFilePath, ct);
                            if (downloaded) mediaDownloaded++;
                        }

                        bool validLocalFile = File.Exists(localFilePath) && new FileInfo(localFilePath).Length > 0;
                        var mediaDto = new MediaItemDto
                        {
                            Id = localMediaId,
                            MediaNumber = mediaNumber,
                            Title = productName,
                            Artist = clientName,
                            CategoryId = (int)MediaCategoryType.Advertisements,
                            CategoryName = "Advertisements",
                            FilePath = localFilePath,
                            OriginalFilename = Path.GetFileName(fileName),
                            FileSizeBytes = validLocalFile ? new FileInfo(localFilePath).Length : 0,
                            Format = Path.GetExtension(localFilePath).TrimStart('.').ToUpperInvariant(),
                            DurationMs = durationSec * 1000L,
                            ChecksumSha256 = validLocalFile ? PlayoutRepository.ComputeFileSha256(localFilePath) : string.Empty,
                            IsMissing = !validLocalFile,
                            RtmsMediaId = rtmsMediaId.Value,
                            ClientName = clientName
                        };
                        await _repository.UpsertOrReuseMediaAssetAsync(mediaDto, preserveExistingMetadataOnReuse: !needsDownload, ct);
                    }

                    var scheduleDto = new ScheduleDto
                    {
                        Id = localScheduleId,
                        RtmsScheduleId = rtmsScheduleId,
                        Name = $"{clientName} - {productName}",
                        ScheduleType = "Commercial",
                        ClientName = clientName,
                        ProductName = productName,
                        ContractNumber = contractNumber,
                        MediaId = localMediaId,
                        StartDate = startDate,
                        EndDate = endDate,
                        DaysOfWeek = days.Count > 0 ? days : new List<string> { "Mon", "Tue", "Wed", "Thu", "Fri", "Sat", "Sun" },
                        WeeksOfMonth = weeksOfMonth.Distinct(StringComparer.OrdinalIgnoreCase).ToList(),
                        // Never fabricate a bogus "08:00" spot when hour_points is empty!
                        HourPoints = hours,
                        CompetitorGroup = competitorGroup,
                        ClientCategoryId = clientCategoryId,
                        ClientCategoryName = clientCategoryName,
                        ExclusivePriorityOne = exclusivePriorityOne,
                        Priority = priority,
                        GracePeriodSec = 900,
                        InterruptPolicy = ScheduleInterruptPolicy.WaitForCurrentTrack,
                        Status = status
                    };

                    await _repository.UpsertScheduleAsync(scheduleDto, ct);
                    await _repository.ReplaceScheduleExceptionsAsync(localScheduleId, parsedExceptions, ct);
                    syncedSchedules.Add((scheduleDto, parsedExceptions));
                    schedulesPulled++;
                }
            }

            var stationNow = _stationClock.Now;
            string stationTodayDate = stationNow.ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture);

            if (responseIsCompleteAuthoritative)
            {
                var delRecon = await _repository.ReconcileDeletedRtmsSchedulesAsync(activeRtmsScheduleIds, stationTodayDate, ct);
                cancelledEventIds.AddRange(delRecon.CancelledEventIds);
                removedQueueIds.AddRange(delRecon.RemovedQueueItemIds);
            }

            foreach (var (scheduleDto, exceptions) in syncedSchedules)
            {
                var todayExceptions = exceptions
                    .Where(e => string.Equals(e.ExceptionDate, stationTodayDate, StringComparison.Ordinal))
                    .ToList();
                var validTimes = StationClock.ComputeEffectiveScheduleHourPointsForDate(scheduleDto, stationNow, todayExceptions);
                string reason = !string.Equals(scheduleDto.Status, "active", StringComparison.OrdinalIgnoreCase)
                    ? $"RTMS schedule status '{scheduleDto.Status}'"
                    : "Updated or excepted by RTMS synchronization";
                var cancelRes = await _repository.CancelObsoleteScheduledEventsForDateAsync(scheduleDto.Id, stationTodayDate, validTimes, reason, ct);
                cancelledEventIds.AddRange(cancelRes.CancelledEventIds);
                removedQueueIds.AddRange(cancelRes.RemovedQueueItemIds);
            }

            // 3. Flush Outbound Persistent Sync Queue to RTMS: POST /api/transmissions/import-log
            outboundSynced = await FlushOutboundQueueAsync(baseUrl, ct);

            var remaining = await _repository.GetPendingSyncQueueItemsAsync(ct);
            LastSuccessfulSyncUtc = DateTime.UtcNow;
            LastStatusMessage = $"Online (Synced {schedulesPulled} schedules, {outboundSynced} logs)";
            return new RtmsSyncSummary(true, schedulesPulled, mediaDownloaded, outboundSynced, remaining.Count, LastStatusMessage, removedQueueIds, cancelledEventIds);
        }
        catch (Exception ex)
        {
            IsOnline = false;
            var pending = await _repository.GetPendingSyncQueueItemsAsync(ct);
            LastStatusMessage = $"Offline ({ex.Message}) — {pending.Count} log(s) buffered locally";
            return new RtmsSyncSummary(false, schedulesPulled, mediaDownloaded, outboundSynced, pending.Count, LastStatusMessage);
        }
    }

    private async Task<bool> TryDownloadCommercialAudioAsync(string baseUrl, int rtmsMediaId, string destinationPath, CancellationToken ct)
    {
        string tempPath = destinationPath + $".downloading.{Guid.NewGuid():N}";
        try
        {
            using var res = await _httpClient.GetAsync($"{baseUrl}/media/{rtmsMediaId}/download", HttpCompletionOption.ResponseHeadersRead, ct);
            if (!res.IsSuccessStatusCode) return false;

            string? contentType = res.Content.Headers.ContentType?.MediaType;
            if (!string.IsNullOrWhiteSpace(contentType) &&
                (contentType.Contains("json", StringComparison.OrdinalIgnoreCase) ||
                 contentType.Contains("html", StringComparison.OrdinalIgnoreCase)))
            {
                return false;
            }

            await using (var fs = new FileStream(tempPath, FileMode.Create, FileAccess.Write, FileShare.None))
            {
                await res.Content.CopyToAsync(fs, ct);
                await fs.FlushAsync(ct);
            }

            var info = new FileInfo(tempPath);
            if (!info.Exists || info.Length == 0)
            {
                try { File.Delete(tempPath); } catch { }
                return false;
            }

            if (res.Content.Headers.ContentLength.HasValue &&
                res.Content.Headers.ContentLength.Value > 0 &&
                info.Length != res.Content.Headers.ContentLength.Value)
            {
                try { File.Delete(tempPath); } catch { }
                return false;
            }

            File.Move(tempPath, destinationPath, overwrite: true);
            return true;
        }
        catch
        {
            try { if (File.Exists(tempPath)) File.Delete(tempPath); } catch { }
            return false;
        }
    }

    private async Task<int> FlushOutboundQueueAsync(string baseUrl, CancellationToken ct)
    {
        var pendingItems = await _repository.GetPendingSyncQueueItemsAsync(ct);
        int syncedCount = 0;

        foreach (var item in pendingItems)
        {
            try
            {
                var log = JsonSerializer.Deserialize<PlaybackLogDto>(item.PayloadJson);
                if (log == null)
                {
                    await _repository.MarkSyncQueueItemFailedAttemptAsync(item.Id, item.AttemptCount, "Invalid playback log JSON payload in sync_queue.", ct);
                    continue;
                }

                DateTime utcStartedAt = log.StartedAtUtc.Kind == DateTimeKind.Utc
                    ? log.StartedAtUtc
                    : log.StartedAtUtc.Kind == DateTimeKind.Local
                        ? log.StartedAtUtc.ToUniversalTime()
                        : DateTime.SpecifyKind(log.StartedAtUtc, DateTimeKind.Utc);

                var clockSnapshot = _stationClock.CaptureSnapshot();
                DateTime stationStartedAt = _stationClock.ToStationLocal(utcStartedAt, clockSnapshot.Zone);
                string utcDate = utcStartedAt.ToString("yyyy-MM-dd");
                string utcTime = utcStartedAt.ToString("HH:mm:ss");
                string stationLocalDate = stationStartedAt.ToString("yyyy-MM-dd");
                string stationLocalTime = stationStartedAt.ToString("HH:mm:ss");
                string scheduledTime = string.IsNullOrWhiteSpace(log.ScheduledTime)
                    ? stationStartedAt.ToString("HH:mm")
                    : log.ScheduledTime;

                string actualFileName = $"{log.MediaNumber}_{log.MediaTitle}";
                if (!string.IsNullOrWhiteSpace(log.MediaId))
                {
                    var media = await _repository.GetMediaByIdAsync(log.MediaId, ct);
                    if (media != null && !string.IsNullOrWhiteSpace(media.OriginalFilename))
                        actualFileName = media.OriginalFilename;
                    else if (media != null && !string.IsNullOrWhiteSpace(media.FilePath))
                        actualFileName = Path.GetFileName(media.FilePath);
                }

                bool actuallyAiredFull = log.CompletionStatus == PlaybackRecordStatus.Completed && log.PlayedDurationMs > 0;
                int actualDurationSec = log.CompletionStatus is PlaybackRecordStatus.Completed or PlaybackRecordStatus.PartiallyPlayed or PlaybackRecordStatus.Interrupted
                    ? Math.Max(0, (int)Math.Round(log.PlayedDurationMs / 1000.0))
                    : 0;
                string rtmsStatus = log.CompletionStatus switch
                {
                    PlaybackRecordStatus.Completed => "PLAYED",
                    PlaybackRecordStatus.Missed => "MISSED",
                    PlaybackRecordStatus.PartiallyPlayed or PlaybackRecordStatus.Interrupted => "PARTIAL",
                    _ => "ERROR"
                };

                var requestPayload = new
                {
                    date = utcDate,
                    idempotency_key = item.IdempotencyKey,
                    items = new[]
                    {
                        new
                        {
                            rtms_schedule_id = log.RtmsScheduleId,
                            schedule_event_id = log.ScheduleEventId,
                            contract_number = log.ContractNumber,
                            air_time = $"{utcDate} {utcTime}",
                            scheduled_time = scheduledTime,
                            product_name = log.MediaTitle,
                            media_number = log.MediaNumber,
                            file_name = actualFileName,
                            client_name = string.IsNullOrWhiteSpace(log.ClientName) ? log.MediaArtist : log.ClientName,
                            duration = actualDurationSec,
                            status = rtmsStatus,
                            is_actual_playout = actuallyAiredFull,
                            station_local_date = stationLocalDate,
                            station_local_time = stationLocalTime,
                            station_local_datetime = $"{stationLocalDate} {stationLocalTime}",
                            station_timezone = clockSnapshot.TimeZoneId
                        }
                    }
                };

                using var req = new HttpRequestMessage(HttpMethod.Post, $"{baseUrl}/transmissions/import-log");
                req.Headers.Add("X-Idempotency-Key", item.IdempotencyKey);
                req.Content = JsonContent.Create(requestPayload);

                using var res = await _httpClient.SendAsync(req, ct);
                if (res.IsSuccessStatusCode)
                {
                    await _repository.MarkSyncQueueItemCompletedAsync(item.Id, item.PlaybackLogId, ct);
                    syncedCount++;
                }
                else
                {
                    string errBody = await res.Content.ReadAsStringAsync(ct);
                    await _repository.MarkSyncQueueItemFailedAttemptAsync(item.Id, item.AttemptCount, $"HTTP {(int)res.StatusCode}: {errBody}", ct);
                }
            }
            catch (Exception ex)
            {
                await _repository.MarkSyncQueueItemFailedAttemptAsync(item.Id, item.AttemptCount, ex.Message, ct);
            }
        }

        return syncedCount;
    }

    private async Task SyncStationSettingsFromRtmsAsync(string baseUrl, CancellationToken ct)
    {
        try
        {
            using var res = await _httpClient.GetAsync($"{baseUrl}/station-settings", ct);
            if (!res.IsSuccessStatusCode)
                return;

            using var doc = await JsonDocument.ParseAsync(await res.Content.ReadAsStreamAsync(ct), cancellationToken: ct);
            var root = doc.RootElement;
            JsonElement container = root.TryGetProperty("data", out var dataProp) && dataProp.ValueKind == JsonValueKind.Object
                ? dataProp
                : (root.TryGetProperty("setting", out var settingProp) && settingProp.ValueKind == JsonValueKind.Object
                    ? settingProp
                    : root);

            string? rtmsTz = GetOptionalString(container, "timezone")
                             ?? (root.TryGetProperty("setting", out var sObj) && sObj.ValueKind == JsonValueKind.Object
                                 ? GetOptionalString(sObj, "timezone")
                                 : null);

            if (!string.IsNullOrWhiteSpace(rtmsTz) && StationClock.TryResolveTimeZone(rtmsTz, out var resolvedTz))
            {
                _stationClock.TrySetTimeZone(resolvedTz.Id);
                await _repository.SetSettingAsync("TimeZoneId", resolvedTz.Id, "RTMS_SYNC", ct);
            }

            string? conflictMode = GetOptionalString(container, "priority_one_conflict_mode")
                                   ?? (root.TryGetProperty("setting", out var sObj2) && sObj2.ValueKind == JsonValueKind.Object
                                       ? GetOptionalString(sObj2, "priority_one_conflict_mode")
                                       : null);

            if (!string.IsNullOrWhiteSpace(conflictMode) &&
                Enum.TryParse<PriorityOneConflictMode>(conflictMode.Trim(), ignoreCase: true, out var parsedMode))
            {
                await _repository.SetSettingAsync("PriorityOneConflictMode", parsedMode.ToString(), "RTMS_SYNC", ct);
            }
        }
        catch
        {
            // Preserve last valid local timezone and conflict mode when RTMS is unreachable or malformed.
        }
    }

    private static string GetStringOrDefault(JsonElement el, string propName, string defaultValue)
    {
        if (el.TryGetProperty(propName, out var p) && p.ValueKind == JsonValueKind.String)
        {
            return p.GetString() ?? defaultValue;
        }
        return defaultValue;
    }

    private static string? GetOptionalString(JsonElement el, string propName)
    {
        if (el.TryGetProperty(propName, out var p) && p.ValueKind == JsonValueKind.String)
        {
            string? val = p.GetString();
            return string.IsNullOrWhiteSpace(val) ? null : val.Trim();
        }
        return null;
    }

    private static string? CoerceJsonString(JsonElement el) => el.ValueKind switch
    {
        JsonValueKind.String => el.GetString(),
        JsonValueKind.Number => el.GetRawText(),
        _ => null
    };

    private static string? CoerceDayOfWeekToken(JsonElement el)
    {
        if (el.ValueKind == JsonValueKind.Number && el.TryGetInt32(out int num))
        {
            return num switch
            {
                0 or 7 => "Sun",
                1 => "Mon",
                2 => "Tue",
                3 => "Wed",
                4 => "Thu",
                5 => "Fri",
                6 => "Sat",
                _ => null
            };
        }
        if (el.ValueKind == JsonValueKind.String)
        {
            string? s = el.GetString()?.Trim();
            return string.IsNullOrWhiteSpace(s) ? null : s[..Math.Min(3, s.Length)];
        }
        return null;
    }

    private static bool TryGetBooleanProperty(JsonElement el, string propName)
    {
        if (!el.TryGetProperty(propName, out var p)) return false;
        return p.ValueKind switch
        {
            JsonValueKind.True => true,
            JsonValueKind.False => false,
            JsonValueKind.Number => p.TryGetInt32(out int i) && i != 0,
            JsonValueKind.String => bool.TryParse(p.GetString(), out bool b) ? b : string.Equals(p.GetString(), "1", StringComparison.Ordinal),
            _ => false
        };
    }
}

