using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.AspNetCore.SignalR;
using Microsoft.Extensions.Hosting;
using KrystalPlayout.Core;
using KrystalPlayout.Data;
using KrystalPlayout.RTMS;
using KrystalPlayout.Scheduler;
using KrystalPlayout.Shared;

namespace KrystalPlayout.API;

/// <summary>
/// SignalR Real-Time Telemetry & Studio Control Hub.
/// Broadcasts 50ms playhead telemetry, stereo VU levels, queue changes, and playback log events
/// to all connected Krystal Playout Desktop Operator sessions.
/// </summary>
public sealed class PlayoutHub : Hub
{
    private readonly PlayoutOrchestrator _orchestrator;

    public PlayoutHub(PlayoutOrchestrator orchestrator)
    {
        _orchestrator = orchestrator;
    }

    public override async Task OnConnectedAsync()
    {
        await Clients.Caller.SendAsync("TelemetryUpdated", _orchestrator.GetCurrentTelemetry());
        await Clients.Caller.SendAsync("QueueUpdated", await _orchestrator.GetQueueSnapshotAsync());
        await base.OnConnectedAsync();
    }
}

public static class PlayoutApiEndpoints
{
    public static void MapKrystalPlayoutApi(this IEndpointRouteBuilder app)
    {
        app.MapHub<PlayoutHub>("/hubs/playout");

        var api = app.MapGroup("/api/v1");

        api.MapGet("/health", async (PlayoutOrchestrator orchestrator, PlayoutRepository repo, IAudioEngine engine, RtmsIntegrationAdapter rtms) =>
        {
            var media = await repo.GetMediaLibraryAsync();
            var schedules = await repo.GetSchedulesAsync();
            var pendingSync = await repo.GetPendingSyncQueueItemsAsync();
            var logs = await repo.GetPlaybackLogsAsync(200);

            return Results.Ok(new SystemHealthDto
            {
                ServiceRunning = true,
                AudioEngineStatus = engine.Status,
                DatabaseHealthy = File.Exists(repo.DatabaseFilePath),
                PrimaryOutputAvailable = !engine.IsUsingBackupOutput,
                BackupOutputActive = engine.IsUsingBackupOutput,
                TotalMediaFiles = media.Count,
                MissingMediaFiles = media.Count(m => m.IsMissing),
                ActiveSchedulesCount = schedules.Count(s => s.Status == "active"),
                PendingSyncQueueCount = pendingSync.Count,
                PlaybackErrorsToday = logs.Count(l => l.CompletionStatus == PlaybackRecordStatus.Failed && l.StartedAtUtc.Date == DateTime.UtcNow.Date),
                RtmsConnectionState = rtms.LastStatusMessage,
                LastRtmsSyncUtc = rtms.LastSuccessfulSyncUtc
            });
        });

        api.MapGet("/telemetry", (PlayoutOrchestrator orchestrator) =>
            Results.Ok(orchestrator.GetCurrentTelemetry()));

        // Authentication & Role Check
        api.MapPost("/auth/login", async (LoginRequest req, PlayoutRepository repo) =>
        {
            var (authenticated, userId, displayName, role) = await repo.AuthenticateUserAsync(req.Username, req.Password);
            if (!authenticated) return Results.Unauthorized();
            await repo.RecordActivityLogAsync(req.Username, role.ToString(), "USER_LOGIN", $"Studio operator '{displayName}' logged in.");
            return Results.Ok(new { UserId = userId, Username = req.Username, DisplayName = displayName, Role = role.ToString() });
        });

        // Playout Transport & Mode Control
        api.MapPost("/playout/mode", async (SetModeRequest req, PlayoutOrchestrator orchestrator) =>
        {
            await orchestrator.SetOperatingModeAsync(req.Mode, req.OperatorName ?? "OPERATOR");
            return Results.Ok(orchestrator.GetCurrentTelemetry());
        });

        api.MapPost("/playout/play", async (IAudioEngine engine, PlayoutOrchestrator orchestrator) =>
        {
            if (engine.Status == PlaybackStatus.Paused)
            {
                await engine.ResumeAsync();
            }
            else if (engine.Status == PlaybackStatus.Stopped)
            {
                await orchestrator.PlayNextFromQueueAsync(crossfade: false);
            }
            return Results.Ok(orchestrator.GetCurrentTelemetry());
        });

        api.MapPost("/playout/pause", async (IAudioEngine engine, PlayoutOrchestrator orchestrator) =>
        {
            await engine.PauseAsync();
            return Results.Ok(orchestrator.GetCurrentTelemetry());
        });

        api.MapPost("/playout/stop", async (int? fadeOutMs, IAudioEngine engine, PlayoutOrchestrator orchestrator) =>
        {
            orchestrator.NotifyOperatorStopped();
            await engine.StopAsync(fadeOutMs ?? 0, PlaybackRecordStatus.Interrupted);
            return Results.Ok(orchestrator.GetCurrentTelemetry());
        });

        api.MapPost("/playout/next", async (bool? crossfade, PlayoutOrchestrator orchestrator) =>
        {
            await orchestrator.PlayNextFromQueueAsync(crossfade ?? true);
            return Results.Ok(orchestrator.GetCurrentTelemetry());
        });

        api.MapPost("/playout/volume", (SetVolumeRequest req, IAudioEngine engine, PlayoutOrchestrator orchestrator) =>
        {
            engine.MasterVolumeDb = req.MasterVolumeDb;
            return Results.Ok(orchestrator.GetCurrentTelemetry());
        });

        api.MapPost("/playout/live-input", async (LiveInputRequest req, IAudioEngine engine, PlayoutOrchestrator orchestrator) =>
        {
            await engine.SetLiveInputAsync(req.Enabled, req.InputDeviceId, req.DuckMainDeckDb);
            return Results.Ok(orchestrator.GetCurrentTelemetry());
        });

        // Queue Management
        api.MapGet("/queue", async (PlayoutOrchestrator orchestrator) =>
            Results.Ok(await orchestrator.GetQueueSnapshotAsync()));

        api.MapPost("/queue/enqueue", async (EnqueueMediaRequest req, PlayoutRepository repo, PlayoutOrchestrator orchestrator) =>
        {
            var media = await repo.GetMediaByIdAsync(req.MediaId);
            if (media == null) return Results.NotFound(new { Message = "Media item not found" });
            await orchestrator.EnqueueMediaAsync(media, req.Source, req.InsertNext, req.AddedBy ?? "OPERATOR");
            return Results.Ok(await orchestrator.GetQueueSnapshotAsync());
        });

        api.MapPost("/queue/play-item/{queueItemId}", async (string queueItemId, PlayoutOrchestrator orchestrator) =>
        {
            await orchestrator.PlaySpecificQueueItemNowAsync(queueItemId, crossfade: true);
            return Results.Ok(orchestrator.GetCurrentTelemetry());
        });

        api.MapDelete("/queue/{queueItemId}", async (string queueItemId, PlayoutOrchestrator orchestrator) =>
        {
            await orchestrator.RemoveQueueItemAsync(queueItemId);
            return Results.Ok(await orchestrator.GetQueueSnapshotAsync());
        });

        api.MapPost("/queue/reorder", async (ReorderQueueRequest req, PlayoutOrchestrator orchestrator) =>
        {
            await orchestrator.ReorderQueueItemAsync(req.QueueItemId, req.NewZeroBasedIndex);
            return Results.Ok(await orchestrator.GetQueueSnapshotAsync());
        });

        // Media Library
        api.MapGet("/media", async (string? search, int? categoryId, PlayoutRepository repo) =>
            Results.Ok(await repo.GetMediaLibraryAsync(search, categoryId)));

        api.MapPost("/media", async (MediaItemDto item, IAudioEngine engine, PlayoutRepository repo) =>
        {
            var inspection = engine.InspectMediaFile(item.FilePath);
            var enriched = item with
            {
                Id = string.IsNullOrWhiteSpace(item.Id) ? Guid.NewGuid().ToString("N") : item.Id,
                DurationMs = inspection.IsValid ? inspection.DurationMs : item.DurationMs,
                Format = inspection.IsValid ? inspection.Format : item.Format,
                FileSizeBytes = inspection.FileSizeBytes,
                IsMissing = !inspection.IsValid && !File.Exists(item.FilePath)
            };
            await repo.UpsertMediaItemAsync(enriched);
            return Results.Ok(enriched);
        });

        api.MapDelete("/media/{mediaId}", async (string mediaId, bool? deletePhysicalFile, PlayoutRepository repo) =>
        {
            bool deleted = await repo.DeleteMediaItemAsync(mediaId, deletePhysicalFile ?? false);
            return deleted ? Results.NoContent() : Results.NotFound();
        });

        // Playlists
        api.MapGet("/playlists", async (PlayoutRepository repo) =>
            Results.Ok(await repo.GetPlaylistsAsync()));

        api.MapPost("/playlists", async (PlaylistDto playlist, PlayoutRepository repo) =>
        {
            await repo.SavePlaylistAsync(playlist);
            return Results.Ok(playlist);
        });

        api.MapPost("/playlists/{playlistId}/load", async (string playlistId, bool? replace, PlayoutOrchestrator orchestrator) =>
        {
            await orchestrator.LoadPlaylistIntoQueueAsync(playlistId, replace ?? false);
            return Results.Ok(await orchestrator.GetQueueSnapshotAsync());
        });

        api.MapDelete("/playlists/{playlistId}", async (string playlistId, PlayoutRepository repo) =>
        {
            await repo.DeletePlaylistAsync(playlistId);
            return Results.NoContent();
        });

        // Schedules
        api.MapGet("/schedules", async (PlayoutRepository repo) =>
            Results.Ok(await repo.GetSchedulesAsync()));

        api.MapPost("/schedules", async (ScheduleDto schedule, PlayoutRepository repo, BroadcastScheduleEvaluator evaluator) =>
        {
            await repo.UpsertScheduleAsync(schedule);
            await evaluator.MaterializeDailyScheduleEventsAsync(DateTime.Now);
            return Results.Ok(schedule);
        });

        api.MapGet("/schedules/events", async (string? date, BroadcastScheduleEvaluator evaluator) =>
        {
            DateTime target = string.IsNullOrWhiteSpace(date) ? DateTime.Now : DateTime.Parse(date);
            return Results.Ok(await evaluator.MaterializeDailyScheduleEventsAsync(target));
        });

        // Cart Wall
        api.MapGet("/carts", async (int? bank, PlayoutRepository repo, IAudioEngine engine) =>
        {
            var carts = await repo.GetCartWallItemsAsync(bank ?? 1);
            var activeIds = engine.GetActiveCartIds();
            return Results.Ok(carts.Select(c => c with { IsPlaying = activeIds.Contains(c.Id) }).ToList());
        });

        api.MapPost("/carts", async (CartWallItemDto cart, PlayoutRepository repo) =>
        {
            await repo.SaveCartWallItemAsync(cart);
            return Results.Ok(cart);
        });

        api.MapPost("/carts/{cartId}/trigger", async (string cartId, int? bank, PlayoutRepository repo, IAudioEngine engine) =>
        {
            var carts = await repo.GetCartWallItemsAsync(bank ?? 1);
            var cart = carts.FirstOrDefault(c => c.Id == cartId);
            if (cart == null) return Results.NotFound();
            bool playing = await engine.TriggerCartAsync(cart);
            return Results.Ok(new { CartId = cartId, IsPlaying = playing });
        });

        api.MapPost("/carts/stop-all", async (IAudioEngine engine) =>
        {
            await engine.StopAllCartsAsync();
            return Results.Ok();
        });

        // Audio Devices
        api.MapGet("/devices", (IAudioEngine engine) =>
            Results.Ok(engine.GetAvailableAudioDevices()));

        api.MapPost("/devices/switch", async (AudioDeviceDto device, IAudioEngine engine) =>
        {
            await engine.SwitchOutputDeviceAsync(device, isFailover: false, reason: "Operator selected audio output device");
            return Results.Ok(new { ActiveDevice = engine.ActiveOutputDeviceName });
        });

        // Playback Logs & RTMS Sync
        api.MapGet("/logs/playback", async (int? limit, PlayoutRepository repo) =>
            Results.Ok(await repo.GetPlaybackLogsAsync(limit ?? 200)));

        api.MapPost("/rtms/sync", async (RtmsIntegrationAdapter rtms, PlayoutOrchestrator orchestrator) =>
        {
            var summary = await rtms.SynchronizeAsync();
            orchestrator.RtmsSyncStatus = summary.StatusMessage;
            orchestrator.PendingRtmsSyncCount = summary.PendingOutboundCount;
            return Results.Ok(summary);
        });

        // Time Announcer Endpoints
        api.MapGet("/time-announcer/config", (PlayoutOrchestrator orchestrator, IAudioEngine engine) =>
            Results.Ok(new
            {
                Config = orchestrator.TimeAnnouncerConfig,
                AvailableVoices = engine.GetAvailableVoiceNames()
            }));

        api.MapPost("/time-announcer/config", async (TimeAnnouncerConfigDto config, PlayoutOrchestrator orchestrator) =>
        {
            await orchestrator.SaveTimeAnnouncerConfigAsync(config);
            return Results.Ok(orchestrator.TimeAnnouncerConfig);
        });

        api.MapPost("/time-announcer/trigger", async (PlayoutOrchestrator orchestrator) =>
        {
            var (spokenPhrase, durationMs) = await orchestrator.TriggerTimeAnnouncementAsync(DateTime.Now, "STUDIO_OP");
            return Results.Ok(new
            {
                SpokenPhrase = spokenPhrase,
                DurationMs = durationMs,
                TriggeredAtUtc = DateTime.UtcNow
            });
        });

        // Prelisten / PFL (Pre-Fade Listen / Cue) Studio Headphone Bus Endpoints
        api.MapGet("/prelisten/status", (IAudioEngine engine) =>
            Results.Ok(engine.GetPrelistenStatus()));

        api.MapPost("/prelisten/start", async (PrelistenStartRequest req, PlayoutRepository repo, IAudioEngine engine) =>
        {
            var media = await repo.GetMediaByIdAsync(req.MediaId);
            if (media == null) return Results.NotFound(new { Message = "Media not found for prelisten" });
            await engine.StartPrelistenAsync(media, req.StartAtMs);
            return Results.Ok(engine.GetPrelistenStatus());
        });

        api.MapPost("/prelisten/pause", async (IAudioEngine engine) =>
        {
            if (engine.GetPrelistenStatus().Status == PlaybackStatus.Paused)
                await engine.ResumePrelistenAsync();
            else
                await engine.PausePrelistenAsync();
            return Results.Ok(engine.GetPrelistenStatus());
        });

        api.MapPost("/prelisten/stop", async (IAudioEngine engine) =>
        {
            await engine.StopPrelistenAsync();
            return Results.Ok(engine.GetPrelistenStatus());
        });

        api.MapPost("/prelisten/seek", async (PrelistenSeekRequest req, IAudioEngine engine) =>
        {
            await engine.SeekPrelistenAsync(req.PositionMs);
            return Results.Ok(engine.GetPrelistenStatus());
        });

        api.MapPost("/prelisten/volume", async (SetVolumeRequest req, IAudioEngine engine) =>
        {
            await engine.SetPrelistenVolumeAsync(req.MasterVolumeDb);
            return Results.Ok(engine.GetPrelistenStatus());
        });

        api.MapPost("/prelisten/cue-points", async (UpdateCuePointsRequest req, PlayoutRepository repo, IAudioEngine engine) =>
        {
            var media = await repo.GetMediaByIdAsync(req.MediaId);
            if (media == null) return Results.NotFound();
            var updated = media with
            {
                CueInMs = req.CueInMs ?? media.CueInMs,
                CueOutMs = req.CueOutMs ?? media.CueOutMs,
                IntroMs = req.IntroMs ?? media.IntroMs,
                OutroMs = req.OutroMs ?? media.OutroMs
            };
            await repo.UpsertMediaItemAsync(updated);
            return Results.Ok(updated);
        });

        api.MapPost("/prelisten/device", async (AudioDeviceDto device, IAudioEngine engine) =>
        {
            await engine.SwitchMonitorDeviceAsync(device);
            return Results.Ok(engine.GetPrelistenStatus());
        });

        api.MapPost("/admin/shutdown", async (IAudioEngine engine, PlayoutOrchestrator orchestrator, IHostApplicationLifetime lifetime) =>
        {
            orchestrator.NotifyOperatorStopped();
            await engine.StopAsync(0, PlaybackRecordStatus.Interrupted);
            await engine.StopAllCartsAsync(0);
            await engine.StopPrelistenAsync();
            lifetime.StopApplication();
            return Results.Ok(new { Message = "Shutting down KrystalPlayoutService" });
        });

        api.MapPost("/admin/clear-demo-records", async (PlayoutOrchestrator orchestrator) =>
        {
            await orchestrator.ClearAllOperationalAndDemoRecordsAsync();
            return Results.Ok(new { Message = "All demo and operational records purged." });
        });

        api.MapGet("/settings", async (PlayoutRepository repo) =>
        {
            return Results.Ok(new Dictionary<string, string?>
            {
                ["StationName"] = await repo.GetSettingAsync("StationName"),
                ["DefaultCrossfadeMs"] = await repo.GetSettingAsync("DefaultCrossfadeMs"),
                ["SilenceThresholdDb"] = await repo.GetSettingAsync("SilenceThresholdDb"),
                ["SilenceTimeoutSeconds"] = await repo.GetSettingAsync("SilenceTimeoutSeconds"),
                ["SilenceAutoRecoveryEnabled"] = await repo.GetSettingAsync("SilenceAutoRecoveryEnabled"),
                ["RtmsBaseUrl"] = await repo.GetSettingAsync("RtmsBaseUrl"),
                ["RtmsSyncIntervalSeconds"] = await repo.GetSettingAsync("RtmsSyncIntervalSeconds"),
                ["TimeZoneId"] = await repo.GetSettingAsync("TimeZoneId"),
                ["AutoPlayOnServiceBoot"] = await repo.GetSettingAsync("AutoPlayOnServiceBoot")
            });
        });

        api.MapPost("/settings", async (Dictionary<string, string> settings, PlayoutRepository repo, IAudioEngine engine, PlayoutOrchestrator orchestrator) =>
        {
            foreach (var kvp in settings)
            {
                await repo.SetSettingAsync(kvp.Key, kvp.Value, "STUDIO_ADMIN");
            }

            if (settings.TryGetValue("DefaultCrossfadeMs", out var cfStr) && int.TryParse(cfStr, out int cfMs))
            {
                engine.DefaultCrossfadeMs = Math.Clamp(cfMs, 0, 10000);
            }

            if (settings.TryGetValue("SilenceThresholdDb", out var thrStr) && double.TryParse(thrStr, out double thrDb) &&
                settings.TryGetValue("SilenceTimeoutSeconds", out var toStr) && double.TryParse(toStr, out double toSec))
            {
                bool autoRec = !settings.TryGetValue("SilenceAutoRecoveryEnabled", out var arStr) ||
                               !string.Equals(arStr, "false", StringComparison.OrdinalIgnoreCase);
                orchestrator.AutoFallbackOnSilence = autoRec;
                engine.ConfigureSilenceDetection(thrDb, toSec, autoRec);
            }

            return Results.Ok(settings);
        });
    }
}

public sealed record LoginRequest(string Username, string Password);
public sealed record SetModeRequest(OperatingMode Mode, string? OperatorName);
public sealed record SetVolumeRequest(double MasterVolumeDb);
public sealed record LiveInputRequest(bool Enabled, string? InputDeviceId, double DuckMainDeckDb = -12.0);
public sealed record EnqueueMediaRequest(string MediaId, PlaybackSourceType Source = PlaybackSourceType.LiveAssistManual, bool InsertNext = false, string? AddedBy = "OPERATOR");
public sealed record ReorderQueueRequest(string QueueItemId, int NewZeroBasedIndex);
public sealed record PrelistenStartRequest(string MediaId, long? StartAtMs = null);
public sealed record PrelistenSeekRequest(long PositionMs);
public sealed record UpdateCuePointsRequest(string MediaId, long? CueInMs = null, long? CueOutMs = null, long? IntroMs = null, long? OutroMs = null);

