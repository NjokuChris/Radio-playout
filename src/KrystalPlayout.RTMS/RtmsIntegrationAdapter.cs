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
    string StatusMessage);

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
    private readonly string _commercialMediaStorageDir;
    private string? _sanctumBearerToken;

    public bool IsOnline { get; private set; }
    public DateTime? LastSuccessfulSyncUtc { get; private set; }
    public string LastStatusMessage { get; private set; } = "Standby (Local Autonomous Mode)";

    public RtmsIntegrationAdapter(HttpClient httpClient, PlayoutRepository repository, string? commercialMediaStorageDir = null)
    {
        _httpClient = httpClient;
        _repository = repository;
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

        try
        {
            // 1. Check RTMS health endpoint: GET /api/health
            using var healthRes = await _httpClient.GetAsync($"{baseUrl}/health", ct);
            if (!healthRes.IsSuccessStatusCode)
            {
                IsOnline = false;
                var pending = await _repository.GetPendingSyncQueueItemsAsync(ct);
                LastStatusMessage = $"RTMS Offline (HTTP {(int)healthRes.StatusCode}) — {pending.Count} log(s) queued locally.";
                return new RtmsSyncSummary(false, 0, 0, 0, pending.Count, LastStatusMessage);
            }

            IsOnline = true;

            // 2. Pull Approved Advertising Schedules: GET /api/schedules
            using var schedRes = await _httpClient.GetAsync($"{baseUrl}/schedules", ct);
            if (schedRes.IsSuccessStatusCode)
            {
                using var doc = await JsonDocument.ParseAsync(await schedRes.Content.ReadAsStreamAsync(ct), cancellationToken: ct);
                JsonElement arrayEl = doc.RootElement.ValueKind == JsonValueKind.Array
                    ? doc.RootElement
                    : (doc.RootElement.TryGetProperty("data", out var dataProp) && dataProp.ValueKind == JsonValueKind.Array
                        ? dataProp
                        : default);

                if (arrayEl.ValueKind == JsonValueKind.Array)
                {
                    foreach (var item in arrayEl.EnumerateArray())
                    {
                        int rtmsScheduleId = item.TryGetProperty("id", out var idP) && idP.TryGetInt32(out int idVal) ? idVal : 0;
                        if (rtmsScheduleId <= 0) continue;

                        string productName = GetStringOrDefault(item, "product_name", $"Campaign #{rtmsScheduleId}");
                        string mediaNumber = GetStringOrDefault(item, "media_number", $"ADV-{rtmsScheduleId}");
                        string startDate = GetStringOrDefault(item, "start_date", DateTime.UtcNow.ToString("yyyy-MM-dd"))[..10];
                        string endDate = GetStringOrDefault(item, "end_date", DateTime.UtcNow.AddMonths(1).ToString("yyyy-MM-dd"))[..10];
                        int durationSec = item.TryGetProperty("duration", out var durP) && durP.TryGetInt32(out int dVal) ? dVal : 30;
                        int priority = item.TryGetProperty("priority", out var prioP) && prioP.TryGetInt32(out int pVal) ? pVal : 5;
                        string status = GetStringOrDefault(item, "status", "active");

                        string clientName = "Commercial Advertiser";
                        string contractNumber = $"CNT-{rtmsScheduleId}";
                        if (item.TryGetProperty("client", out var clientObj) && clientObj.ValueKind == JsonValueKind.Object)
                        {
                            clientName = GetStringOrDefault(clientObj, "name", clientName);
                            contractNumber = GetStringOrDefault(clientObj, "contract_number", contractNumber);
                        }

                        var days = new List<string>();
                        if (item.TryGetProperty("days_of_week", out var daysArr) && daysArr.ValueKind == JsonValueKind.Array)
                        {
                            foreach (var d in daysArr.EnumerateArray())
                            {
                                string? ds = d.GetString();
                                if (!string.IsNullOrWhiteSpace(ds)) days.Add(ds[..Math.Min(3, ds.Length)]);
                            }
                        }

                        var hours = new List<string>();
                        if (item.TryGetProperty("hour_points", out var hoursArr) && hoursArr.ValueKind == JsonValueKind.Array)
                        {
                            foreach (var h in hoursArr.EnumerateArray())
                            {
                                string? hs = h.GetString();
                                if (!string.IsNullOrWhiteSpace(hs)) hours.Add(hs);
                            }
                        }

                        // Apply RTMS per-date spot exceptions (deleted/cancelled/moved) for today
                        string todayStr = DateTime.Now.ToString("yyyy-MM-dd");
                        if (item.TryGetProperty("exceptions", out var excArr) && excArr.ValueKind == JsonValueKind.Array)
                        {
                            foreach (var ex in excArr.EnumerateArray())
                            {
                                string exDate = GetStringOrDefault(ex, "exception_date", "");
                                if (exDate.Length >= 10) exDate = exDate[..10];
                                if (!string.Equals(exDate, todayStr, StringComparison.Ordinal)) continue;

                                string exType = GetStringOrDefault(ex, "type", "").ToLowerInvariant();
                                string origTime = GetStringOrDefault(ex, "original_time", "");
                                string newTime = GetStringOrDefault(ex, "new_time", "");
                                if (exType is "deleted" or "cancelled" or "cancel")
                                {
                                    if (!string.IsNullOrWhiteSpace(origTime))
                                        hours.RemoveAll(h => h.StartsWith(origTime[..Math.Min(5, origTime.Length)], StringComparison.OrdinalIgnoreCase));
                                    else
                                        hours.Clear();
                                }
                                else if (exType is "moved" or "shifted" && !string.IsNullOrWhiteSpace(newTime))
                                {
                                    if (!string.IsNullOrWhiteSpace(origTime))
                                        hours.RemoveAll(h => h.StartsWith(origTime[..Math.Min(5, origTime.Length)], StringComparison.OrdinalIgnoreCase));
                                    string normNew = newTime[..Math.Min(5, newTime.Length)];
                                    if (!hours.Contains(normNew)) hours.Add(normNew);
                                }
                            }
                        }

                        string? localMediaId = null;
                        int? rtmsMediaId = item.TryGetProperty("media_id", out var midP) && midP.ValueKind == JsonValueKind.Number && midP.TryGetInt32(out int mVal)
                            ? mVal
                            : null;

                        if (rtmsMediaId.HasValue)
                        {
                            localMediaId = $"RTMS-MED-{rtmsMediaId.Value}";
                            string fileName = $"{mediaNumber}_{rtmsMediaId.Value}.wav";
                            if (item.TryGetProperty("media", out var mediaObj) && mediaObj.ValueKind == JsonValueKind.Object)
                            {
                                fileName = GetStringOrDefault(mediaObj, "filename", GetStringOrDefault(mediaObj, "original_filename", fileName));
                            }

                            string localFilePath = Path.Combine(_commercialMediaStorageDir, Path.GetFileName(fileName));
                            if (!File.Exists(localFilePath))
                            {
                                bool downloaded = await TryDownloadCommercialAudioAsync(baseUrl, rtmsMediaId.Value, localFilePath, ct);
                                if (downloaded) mediaDownloaded++;
                            }

                            var mediaDto = new MediaItemDto
                            {
                                Id = localMediaId,
                                MediaNumber = mediaNumber,
                                Title = productName,
                                Artist = clientName,
                                CategoryId = (int)MediaCategoryType.Advertisements,
                                CategoryName = "Advertisements",
                                FilePath = localFilePath,
                                OriginalFilename = Path.GetFileName(localFilePath),
                                FileSizeBytes = File.Exists(localFilePath) ? new FileInfo(localFilePath).Length : 0,
                                Format = Path.GetExtension(localFilePath).TrimStart('.').ToUpperInvariant(),
                                DurationMs = durationSec * 1000L,
                                IsMissing = !File.Exists(localFilePath),
                                RtmsMediaId = rtmsMediaId.Value,
                                ClientName = clientName
                            };
                            await _repository.UpsertMediaItemAsync(mediaDto, ct);
                        }

                        var scheduleDto = new ScheduleDto
                        {
                            Id = $"RTMS-SCH-{rtmsScheduleId}",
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
                            HourPoints = hours.Count > 0 ? hours : new List<string> { "08:00" },
                            Priority = priority,
                            GracePeriodSec = 900,
                            InterruptPolicy = ScheduleInterruptPolicy.WaitForCurrentTrack,
                            Status = status
                        };

                        await _repository.UpsertScheduleAsync(scheduleDto, ct);
                        schedulesPulled++;
                    }
                }
            }

            // 3. Flush Outbound Persistent Sync Queue to RTMS: POST /api/transmissions/import-log
            outboundSynced = await FlushOutboundQueueAsync(baseUrl, ct);

            var remaining = await _repository.GetPendingSyncQueueItemsAsync(ct);
            LastSuccessfulSyncUtc = DateTime.UtcNow;
            LastStatusMessage = $"Online (Synced {schedulesPulled} schedules, {outboundSynced} logs)";
            return new RtmsSyncSummary(true, schedulesPulled, mediaDownloaded, outboundSynced, remaining.Count, LastStatusMessage);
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
        try
        {
            using var res = await _httpClient.GetAsync($"{baseUrl}/media/{rtmsMediaId}/download", ct);
            if (!res.IsSuccessStatusCode) return false;

            await using var fs = new FileStream(destinationPath, FileMode.Create, FileAccess.Write, FileShare.None);
            await res.Content.CopyToAsync(fs, ct);
            return true;
        }
        catch
        {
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
                    await _repository.MarkSyncQueueItemCompletedAsync(item.Id, item.PlaybackLogId, ct);
                    continue;
                }

                string airDate = log.StartedAtUtc.ToLocalTime().ToString("yyyy-MM-dd");
                string airTime = log.StartedAtUtc.ToLocalTime().ToString("HH:mm:ss");
                string scheduledTime = string.IsNullOrWhiteSpace(log.ScheduledTime)
                    ? log.StartedAtUtc.ToLocalTime().ToString("HH:mm")
                    : log.ScheduledTime;

                var requestPayload = new
                {
                    date = airDate,
                    idempotency_key = item.IdempotencyKey,
                    items = new[]
                    {
                        new
                        {
                            air_time = $"{airDate} {airTime}",
                            scheduled_time = scheduledTime,
                            product_name = log.MediaTitle,
                            media_number = log.MediaNumber,
                            file_name = $"{log.MediaNumber}_{log.MediaTitle}.wav",
                            client_name = string.IsNullOrWhiteSpace(log.ClientName) ? log.MediaArtist : log.ClientName,
                            duration = Math.Max(1, (int)(log.PlayedDurationMs / 1000)),
                            status = log.CompletionStatus == PlaybackRecordStatus.Completed ? "PLAYED" :
                                     log.CompletionStatus == PlaybackRecordStatus.Missed ? "MISSED" : "ERROR",
                            is_actual_playout = log.CompletionStatus == PlaybackRecordStatus.Completed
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

    private static string GetStringOrDefault(JsonElement el, string propName, string defaultValue)
    {
        if (el.TryGetProperty(propName, out var p) && p.ValueKind == JsonValueKind.String)
        {
            return p.GetString() ?? defaultValue;
        }
        return defaultValue;
    }
}

