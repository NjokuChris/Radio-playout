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
        await Clients.Caller.SendAsync("RundownUpdated", await _orchestrator.GetRundownSnapshotAsync());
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
                PrimaryOutputAvailable = !engine.IsUsingBackupOutput
                    && !engine.ActiveOutputDeviceName.Contains("Virtual", StringComparison.OrdinalIgnoreCase),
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

        // Authentication & Role Check (issues server-verified Bearer session token)
        api.MapPost("/auth/login", async (LoginRequest req, PlayoutRepository repo, SessionTokenService sessions) =>
        {
            var (authenticated, userId, displayName, role) = await repo.AuthenticateUserAsync(req.Username, req.Password);
            if (!authenticated) return Results.Unauthorized();
            var session = sessions.IssueSession(userId, req.Username, displayName, role);
            await repo.RecordActivityLogAsync(req.Username, role.ToString(), "USER_LOGIN", $"Studio operator '{displayName}' logged in.");
            return Results.Ok(new { Token = session.Token, UserId = userId, Username = req.Username, DisplayName = displayName, Role = role.ToString() });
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

        api.MapPost("/playout/pause", async (IAudioEngine engine, PlayoutOrchestrator orchestrator, PlayoutRepository repo) =>
        {
            await engine.PauseAsync();
            await repo.RecordActivityLogAsync("STUDIO_OP", "Operator", "PLAYOUT_PAUSE", "Pause", "Transport");
            return Results.Ok(orchestrator.GetCurrentTelemetry());
        });

        api.MapPost("/playout/stop", async (int? fadeOutMs, IAudioEngine engine, PlayoutOrchestrator orchestrator, PlayoutRepository repo) =>
        {
            orchestrator.NotifyOperatorStopped();
            // Stop only the main on-air deck; independent Cartwall and PFL/Cue buses remain isolated
            await engine.StopAsync(fadeOutMs ?? 0, PlaybackRecordStatus.Interrupted);
            orchestrator.PublishTelemetryNow();
            await repo.RecordActivityLogAsync("STUDIO_OP", "Operator", "PLAYOUT_STOP", "Stop Main Deck", "Transport");
            return Results.Ok(orchestrator.GetCurrentTelemetry());
        });

        api.MapPost("/playout/next", async (bool? crossfade, PlayoutOrchestrator orchestrator, PlayoutRepository repo) =>
        {
            bool cf = crossfade ?? true;
            await repo.RecordActivityLogAsync("STUDIO_OP", "Operator", "PLAYOUT_NEXT", cf ? "Fade Next" : "Next (Hard Cut)", "Transport");
            await orchestrator.PlayNextFromQueueAsync(cf);
            return Results.Ok(orchestrator.GetCurrentTelemetry());
        });

        api.MapPost("/playout/volume", (SetVolumeRequest req, IAudioEngine engine, PlayoutOrchestrator orchestrator) =>
        {
            engine.MasterVolumeDb = req.MasterVolumeDb;
            return Results.Ok(orchestrator.GetCurrentTelemetry());
        });

        api.MapPost("/playout/live-input", async (LiveInputRequest req, IAudioEngine engine, PlayoutOrchestrator orchestrator, PlayoutRepository repo) =>
        {
            await engine.SetLiveInputAsync(req.Enabled, req.InputDeviceId, req.DuckMainDeckDb);
            await repo.RecordActivityLogAsync("STUDIO_OP", "Operator", "LIVE_INPUT", req.Enabled ? "Mic / Live Input: Enabled" : "Mic / Live Input: Disabled", "Audio");
            return Results.Ok(orchestrator.GetCurrentTelemetry());
        });

        // Authoritative Programme Rundown & Unified Command Pipeline
        api.MapGet("/rundown", async (PlayoutOrchestrator orchestrator, CancellationToken ct) =>
            Results.Ok(await orchestrator.GetRundownSnapshotAsync(ct)));

        api.MapPost("/rundown/command", async (
            HttpContext httpContext,
            RundownCommandRequestDto req,
            SessionTokenService sessions,
            PlayoutOrchestrator orchestrator,
            CancellationToken ct) =>
        {
            var (username, role, isAuth) = sessions.ResolveCommandActor(httpContext);
            string actor = isAuth
                ? username
                : (string.IsNullOrWhiteSpace(req.OperatedBy) ? username : req.OperatedBy!.Trim());
            var result = await orchestrator.ExecuteRundownCommandAsync(req, role, actor, ct);
            return Results.Json(result, statusCode: result.StatusCode);
        });

        // Queue Management (backward-compatible routes executing through the unified Rundown command pipeline)
        api.MapGet("/queue", async (PlayoutOrchestrator orchestrator) =>
            Results.Ok(await orchestrator.GetQueueSnapshotAsync()));

        api.MapPost("/queue/enqueue", async (HttpContext httpContext, EnqueueMediaRequest req, SessionTokenService sessions, PlayoutOrchestrator orchestrator, CancellationToken ct) =>
        {
            var (username, role, isAuth) = sessions.ResolveCommandActor(httpContext);
            string actor = isAuth ? username : (req.AddedBy ?? "OPERATOR");
            var res = await orchestrator.ExecuteRundownCommandAsync(new RundownCommandRequestDto
            {
                Command = RundownCommandType.Insert,
                MediaId = req.MediaId,
                PositionMode = req.InsertNext ? RundownInsertPositionMode.Next : RundownInsertPositionMode.End,
                Source = req.Source,
                OperatedBy = actor
            }, role, actor, ct);
            if (!res.Ok)
            {
                if (res.StatusCode == StatusCodes.Status404NotFound)
                    return Results.NotFound(new { Message = res.Message });
                // Preserve idempotent skip behavior for duplicate non-RTMS manual enqueue calls
                if (res.StatusCode == StatusCodes.Status409Conflict)
                    return Results.Ok(res.Snapshot?.UpcomingQueue ?? (await orchestrator.GetQueueSnapshotAsync(ct)).ToList());
                return Results.Json(res, statusCode: res.StatusCode);
            }
            return Results.Ok(res.Snapshot?.UpcomingQueue ?? (await orchestrator.GetQueueSnapshotAsync(ct)).ToList());
        });

        api.MapPost("/queue/play-item/{queueItemId}", async (HttpContext httpContext, string queueItemId, SessionTokenService sessions, PlayoutOrchestrator orchestrator, CancellationToken ct) =>
        {
            var (username, role, _) = sessions.ResolveCommandActor(httpContext);
            var res = await orchestrator.ExecuteRundownCommandAsync(new RundownCommandRequestDto
            {
                Command = RundownCommandType.PlayNow,
                TargetItemId = queueItemId,
                Crossfade = true,
                OperatedBy = username
            }, role, username, ct);
            if (!res.Ok)
                return Results.Json(res, statusCode: res.StatusCode);
            return Results.Ok(orchestrator.GetCurrentTelemetry());
        });

        api.MapDelete("/queue/{queueItemId}", async (HttpContext httpContext, string queueItemId, SessionTokenService sessions, PlayoutOrchestrator orchestrator, CancellationToken ct) =>
        {
            var (username, role, _) = sessions.ResolveCommandActor(httpContext);
            var res = await orchestrator.ExecuteRundownCommandAsync(new RundownCommandRequestDto
            {
                Command = RundownCommandType.Remove,
                TargetItemId = queueItemId,
                OperatedBy = username
            }, role, username, ct);
            if (!res.Ok)
                return Results.Json(res, statusCode: res.StatusCode);
            return Results.Ok(res.Snapshot?.UpcomingQueue ?? (await orchestrator.GetQueueSnapshotAsync(ct)).ToList());
        });

        api.MapPost("/queue/reorder", async (HttpContext httpContext, ReorderQueueRequest req, SessionTokenService sessions, PlayoutOrchestrator orchestrator, CancellationToken ct) =>
        {
            var (username, role, _) = sessions.ResolveCommandActor(httpContext);
            var res = await orchestrator.ExecuteRundownCommandAsync(new RundownCommandRequestDto
            {
                Command = RundownCommandType.Reorder,
                TargetItemId = req.QueueItemId,
                PositionMode = RundownInsertPositionMode.AtIndex,
                TargetZeroBasedIndex = req.NewZeroBasedIndex,
                OperatedBy = username
            }, role, username, ct);
            if (!res.Ok)
                return Results.Json(res, statusCode: res.StatusCode);
            return Results.Ok(res.Snapshot?.UpcomingQueue ?? (await orchestrator.GetQueueSnapshotAsync(ct)).ToList());
        });

        api.MapPost("/queue/jump/{queueItemId}", async (HttpContext httpContext, string queueItemId, SessionTokenService sessions, PlayoutOrchestrator orchestrator, CancellationToken ct) =>
        {
            var (username, role, _) = sessions.ResolveCommandActor(httpContext);
            var res = await orchestrator.ExecuteRundownCommandAsync(new RundownCommandRequestDto
            {
                Command = RundownCommandType.Jump,
                TargetItemId = queueItemId,
                OperatedBy = username
            }, role, username, ct);
            return res.Ok
                ? Results.Ok(new { Ok = true, Message = res.Message, Version = res.Version, Queue = res.Snapshot?.UpcomingQueue ?? (await orchestrator.GetQueueSnapshotAsync(ct)).ToList() })
                : Results.Json(new { Ok = false, Message = res.Message, Version = res.Version }, statusCode: res.StatusCode);
        });

        api.MapPost("/queue/move-batch", async (HttpContext httpContext, BatchQueuePositionRequest req, SessionTokenService sessions, PlayoutOrchestrator orchestrator, CancellationToken ct) =>
        {
            var (username, role, isAuth) = sessions.ResolveCommandActor(httpContext);
            string actor = isAuth ? username : (req.OperatedBy ?? "STUDIO_OP");
            var res = await orchestrator.ExecuteRundownCommandAsync(new RundownCommandRequestDto
            {
                Command = RundownCommandType.Move,
                ItemIds = req.QueueItemIds,
                PositionMode = RundownInsertPositionMode.AtIndex,
                TargetZeroBasedIndex = req.TargetZeroBasedIndex,
                OperatedBy = actor
            }, role, actor, ct);
            return res.Ok
                ? Results.Ok(new { Ok = true, Message = res.Message, Version = res.Version, Queue = res.Snapshot?.UpcomingQueue ?? (await orchestrator.GetQueueSnapshotAsync(ct)).ToList() })
                : Results.Json(new { Ok = false, Message = res.Message, Version = res.Version }, statusCode: res.StatusCode);
        });

        api.MapPost("/queue/copy-batch", async (HttpContext httpContext, BatchQueuePositionRequest req, SessionTokenService sessions, PlayoutOrchestrator orchestrator, CancellationToken ct) =>
        {
            var (username, role, isAuth) = sessions.ResolveCommandActor(httpContext);
            string actor = isAuth ? username : (req.OperatedBy ?? "STUDIO_OP");
            var res = await orchestrator.ExecuteRundownCommandAsync(new RundownCommandRequestDto
            {
                Command = RundownCommandType.Copy,
                ItemIds = req.QueueItemIds,
                PositionMode = RundownInsertPositionMode.AtIndex,
                TargetZeroBasedIndex = req.TargetZeroBasedIndex,
                OperatedBy = actor
            }, role, actor, ct);
            return res.Ok
                ? Results.Ok(new { Ok = true, Message = res.Message, Version = res.Version, Queue = res.Snapshot?.UpcomingQueue ?? (await orchestrator.GetQueueSnapshotAsync(ct)).ToList() })
                : Results.Json(new { Ok = false, Message = res.Message, Version = res.Version }, statusCode: res.StatusCode);
        });

        api.MapPost("/queue/insert-at", async (HttpContext httpContext, InsertAtPositionRequest req, SessionTokenService sessions, PlayoutOrchestrator orchestrator, CancellationToken ct) =>
        {
            var (username, role, isAuth) = sessions.ResolveCommandActor(httpContext);
            string actor = isAuth ? username : (req.AddedBy ?? "STUDIO_OP");
            var res = await orchestrator.ExecuteRundownCommandAsync(new RundownCommandRequestDto
            {
                Command = RundownCommandType.Insert,
                MediaId = req.MediaId,
                PositionMode = RundownInsertPositionMode.AtIndex,
                TargetZeroBasedIndex = req.TargetZeroBasedIndex,
                Source = req.Source,
                IsVoiceTrack = req.IsVoiceTrack,
                LinkedPrevMediaId = req.LinkedPrevMediaId,
                LinkedNextMediaId = req.LinkedNextMediaId,
                OperatedBy = actor
            }, role, actor, ct);
            return res.Ok
                ? Results.Ok(new { Ok = true, Message = res.Message, Version = res.Version, Queue = res.Snapshot?.UpcomingQueue ?? (await orchestrator.GetQueueSnapshotAsync(ct)).ToList() })
                : Results.Json(new { Ok = false, Message = res.Message, Version = res.Version, Queue = res.Snapshot?.UpcomingQueue ?? (await orchestrator.GetQueueSnapshotAsync(ct)).ToList() }, statusCode: res.StatusCode);
        });

        api.MapGet("/queue/deleted", async (int? limit, PlayoutRepository repo) =>
            Results.Ok(await repo.GetDeletedPlaylistItemsAsync(limit ?? 100)));

        api.MapPost("/queue/restore", async (RestoreDeletedItemRequest req, PlayoutOrchestrator orchestrator) =>
        {
            var (ok, msg) = await orchestrator.RestoreDeletedPlaylistItemAsync(req.DeletedItemId, req.TargetZeroBasedIndex, req.OperatedBy ?? "STUDIO_OP");
            return ok
                ? Results.Ok(new { Ok = true, Message = msg, Queue = await orchestrator.GetQueueSnapshotAsync() })
                : Results.BadRequest(new { Ok = false, Message = msg });
        });

        // Media Library
        api.MapGet("/media", async (string? search, int? categoryId, PlayoutRepository repo) =>
            Results.Ok(await repo.GetMediaLibraryAsync(search, categoryId)));

        api.MapGet("/media/categories", async (PlayoutRepository repo) =>
            Results.Ok(await repo.GetMediaCategoriesAsync()));

        api.MapGet("/media/search", async (string? q, string? sortBy, bool? desc, int? page, int? pageSize, PlayoutRepository repo) =>
            Results.Ok(await repo.SearchMediaLibraryPagedAsync(q, sortBy ?? "title", desc ?? false, page ?? 1, pageSize ?? 24)));

        api.MapGet("/media/{mediaId}/delete-check", async (string mediaId, PlayoutRepository repo) =>
            Results.Ok(await repo.CheckMediaDeletionSafetyAsync(mediaId)));

        api.MapGet("/media/{mediaId}/waveform", async (string mediaId, int? bins, IAudioEngine engine, PlayoutRepository repo) =>
        {
            var media = await repo.GetMediaByIdAsync(mediaId);
            if (media == null) return Results.NotFound(new MediaWaveformDto { MediaId = mediaId, ErrorMessage = "Media asset not found." });
            if (string.IsNullOrWhiteSpace(media.FilePath) || !File.Exists(media.FilePath))
                return Results.Ok(new MediaWaveformDto { MediaId = mediaId, DurationMs = media.DurationMs, CueInMs = media.CueInMs, CueOutMs = media.CueOutMs, FadeInMs = media.FadeInMs, FadeOutMs = media.FadeOutMs, ErrorMessage = "Media file is missing on disk." });

            var peaks = engine.ExtractWaveformPeaks(media.FilePath, Math.Clamp(bins ?? 240, 40, 600));
            return Results.Ok(new MediaWaveformDto
            {
                MediaId = media.Id,
                DurationMs = media.DurationMs,
                CueInMs = media.CueInMs,
                CueOutMs = media.CueOutMs,
                FadeInMs = media.FadeInMs,
                FadeOutMs = media.FadeOutMs,
                Peaks = peaks
            });
        });

        api.MapPost("/media/{mediaId}/quick-edit", async (string mediaId, QuickEditMediaRequest req, PlayoutRepository repo, PlayoutOrchestrator orchestrator) =>
        {
            var (ok, msg) = await repo.UpdateMediaQuickEditAsync(mediaId, req.CueInMs, req.CueOutMs, req.FadeInMs, req.FadeOutMs, req.OperatedBy ?? "STUDIO_OP");
            if (ok) orchestrator.NotifyDomainChanged("media", mediaId, msg);
            return ok
                ? Results.Ok(new { Ok = true, Message = msg })
                : Results.BadRequest(new { Ok = false, Message = msg });
        });

        api.MapGet("/media/{mediaId}/extended", async (string mediaId, PlayoutRepository repo) =>
        {
            var item = await repo.GetMediaExtendedByIdAsync(mediaId);
            return item != null ? Results.Ok(item) : Results.NotFound();
        });

        api.MapGet("/media/validate-id", async (string mediaNumber, string? excludeId, PlayoutRepository repo) =>
            Results.Ok(new { Available = await repo.IsMediaNumberAvailableAsync(mediaNumber, excludeId) }));

        api.MapPost("/media", async (MediaItemDto item, IAudioEngine engine, PlayoutRepository repo, PlayoutOrchestrator orchestrator) =>
        {
            var res = await ImportOrUpdateSingleMediaAsync(item, forceUpdateExisting: !string.IsNullOrWhiteSpace(item.Id) && (await repo.GetMediaByIdAsync(item.Id)) != null, engine, repo, orchestrator);
            if (!res.Ok)
                return Results.Json(new { Ok = false, Message = res.Message, Result = res }, statusCode: res.StatusCode);
            return Results.Ok(res.Asset);
        });

        api.MapPost("/media/import-with-result", async (MediaItemDto item, IAudioEngine engine, PlayoutRepository repo, PlayoutOrchestrator orchestrator) =>
        {
            var res = await ImportOrUpdateSingleMediaAsync(item, forceUpdateExisting: false, engine, repo, orchestrator);
            return Results.Json(res, statusCode: res.StatusCode);
        });

        api.MapPost("/media/import-batch", async (List<MediaItemDto> items, IAudioEngine engine, PlayoutRepository repo, PlayoutOrchestrator orchestrator) =>
        {
            var results = new List<MediaImportResultDto>();
            foreach (var item in items ?? new List<MediaItemDto>())
            {
                results.Add(await ImportOrUpdateSingleMediaAsync(item, forceUpdateExisting: false, engine, repo, orchestrator));
            }
            int imported = results.Count(r => r.Ok && !r.ReusedExisting);
            int reused = results.Count(r => r.Ok && r.ReusedExisting);
            int failed = results.Count(r => !r.Ok);
            string summary = $"Imported {imported}, reused {reused} existing, failed {failed} of {results.Count} file(s).";
            return Results.Ok(new BatchMediaImportResultDto
            {
                Ok = failed == 0 || imported + reused > 0,
                TotalRequested = results.Count,
                ImportedCount = imported,
                ReusedCount = reused,
                FailedCount = failed,
                Summary = summary,
                Results = results
            });
        });

        static async Task<MediaImportResultDto> ImportOrUpdateSingleMediaAsync(
            MediaItemDto item,
            bool forceUpdateExisting,
            IAudioEngine engine,
            PlayoutRepository repo,
            PlayoutOrchestrator orchestrator)
        {
            bool isRotator = item.AssetType == MediaAssetType.Rotator;
            if (!isRotator && (string.IsNullOrWhiteSpace(item.FilePath) || !File.Exists(item.FilePath)))
                return new MediaImportResultDto { Ok = false, StatusCode = 400, FilePath = item.FilePath ?? "", Message = "Cannot import: audio file does not exist or is inaccessible." };

            MediaItemDto enriched;
            if (isRotator)
            {
                string effectiveId = string.IsNullOrWhiteSpace(item.Id) ? Guid.NewGuid().ToString("N") : item.Id;
                enriched = item with
                {
                    Id = effectiveId,
                    Format = "ROTATOR",
                    FilePath = string.IsNullOrWhiteSpace(item.FilePath) ? $"rotator://{effectiveId}" : item.FilePath,
                    IsMissing = false
                };
            }
            else
            {
                var inspection = engine.InspectMediaFile(item.FilePath);
                if (!inspection.IsValid && item.DurationMs <= 0)
                    return new MediaImportResultDto { Ok = false, StatusCode = 400, FilePath = item.FilePath, Message = inspection.ErrorMessage ?? "Unsupported or unreadable audio file." };

                string sha = string.IsNullOrWhiteSpace(item.ChecksumSha256)
                    ? PlayoutRepository.ComputeFileSha256(item.FilePath)
                    : item.ChecksumSha256;

                enriched = item with
                {
                    Id = string.IsNullOrWhiteSpace(item.Id) ? Guid.NewGuid().ToString("N") : item.Id,
                    DurationMs = inspection.IsValid ? inspection.DurationMs : item.DurationMs,
                    Format = inspection.IsValid ? inspection.Format : item.Format,
                    FileSizeBytes = inspection.FileSizeBytes > 0 ? inspection.FileSizeBytes : item.FileSizeBytes,
                    ChecksumSha256 = sha,
                    IsMissing = !inspection.IsValid && !File.Exists(item.FilePath)
                };
            }

            if (forceUpdateExisting)
            {
                if (!string.IsNullOrWhiteSpace(enriched.MediaNumber) &&
                    !await repo.IsMediaNumberAvailableAsync(enriched.MediaNumber, enriched.Id))
                {
                    return new MediaImportResultDto { Ok = false, StatusCode = 409, FilePath = enriched.FilePath, Message = $"Media Asset ID '{enriched.MediaNumber}' is already assigned to another asset." };
                }

                string savedId = await repo.UpsertMediaItemAsync(enriched);
                enriched = enriched with { Id = savedId };
                await repo.UpdateAudioEditorExtendedMetadataAsync(enriched);
                await repo.RecordActivityLogAsync("STUDIO_OP", "Operator", "MEDIA_EDIT",
                    $"Updated {enriched.AssetType} asset '{enriched.Title}' ({enriched.MediaNumber})", "AudioEditor", savedId);
                orchestrator.NotifyDomainChanged("media", savedId, $"{enriched.Title} updated");
                var loaded = await repo.GetMediaExtendedByIdAsync(savedId) ?? enriched;
                return new MediaImportResultDto { Ok = true, StatusCode = 200, ReusedExisting = false, FilePath = loaded.FilePath, Message = $"Updated '{loaded.Title}'.", Asset = loaded };
            }

            var importOutcome = await repo.UpsertOrReuseMediaAssetAsync(enriched, preserveExistingMetadataOnReuse: true);
            if (!importOutcome.Ok || importOutcome.Asset == null)
                return importOutcome;

            if (!importOutcome.ReusedExisting)
            {
                await repo.UpdateAudioEditorExtendedMetadataAsync(importOutcome.Asset);
                await repo.RecordActivityLogAsync("STUDIO_OP", "Operator", "MEDIA_CREATE",
                    $"Imported {importOutcome.Asset.AssetType} asset '{importOutcome.Asset.Title}' ({importOutcome.Asset.MediaNumber})", "MediaLibrary", importOutcome.Asset.Id);
                orchestrator.NotifyDomainChanged("media", importOutcome.Asset.Id, $"{importOutcome.Asset.Title} imported");
            }

            return importOutcome with { Asset = await repo.GetMediaExtendedByIdAsync(importOutcome.Asset.Id) ?? importOutcome.Asset };
        }

        // Audio Editor: Recording, Metering, Normalization, Auto-Cue & Rotators
        api.MapGet("/audio-editor/inputs", (IAudioProductionService prod) =>
            Results.Ok(prod.GetInputDevices()));

        api.MapGet("/audio-editor/record/status", (IAudioProductionService prod) =>
            Results.Ok(prod.GetStatus()));

        api.MapPost("/audio-editor/record/start", async (StartRecordRequest req, IAudioProductionService prod, PlayoutRepository repo) =>
        {
            var st = prod.StartCapture(req.DeviceIndex, req.ArmedOnly, req.ArmedThresholdDb, req.ChaseEnabled);
            await repo.RecordActivityLogAsync("STUDIO_OP", "Operator", req.ArmedOnly ? "AUDIO_RECORD_ARM" : "AUDIO_RECORD_START",
                $"{(req.ArmedOnly ? "Armed recording" : "Started recording")} on input '{st.InputDeviceName}' (Threshold={req.ArmedThresholdDb:F0} dBFS, Chase={req.ChaseEnabled})", "AudioEditor");
            return Results.Ok(st);
        });

        api.MapPost("/audio-editor/record/stop", async (IAudioProductionService prod, PlayoutRepository repo) =>
        {
            var st = prod.StopCapture();
            await repo.RecordActivityLogAsync("STUDIO_OP", "Operator", "AUDIO_RECORD_STOP",
                $"Stopped recording ({st.RecordedDurationMs}ms) -> {st.StagingFilePath}", "AudioEditor");
            return Results.Ok(st);
        });

        api.MapPost("/audio-editor/record/chase", (bool enabled, IAudioProductionService prod) =>
            Results.Ok(prod.SetChaseMode(enabled)));

        api.MapPost("/audio-editor/normalize", async (NormalizeAudioRequest req, IAudioProductionService prod, PlayoutRepository repo) =>
        {
            var res = prod.NormalizeAudioFile(req.SourceFilePath, req.TargetPeakDb);
            if (res.Ok)
            {
                await repo.RecordActivityLogAsync("STUDIO_OP", "Operator", "AUDIO_NORMALIZE",
                    $"Normalized '{Path.GetFileName(req.SourceFilePath)}' to {req.TargetPeakDb:F1} dBFS (Peak {res.OriginalPeakDb:F1} -> {res.NormalizedPeakDb:F1} dBFS)", "AudioEditor");
            }
            return res.Ok ? Results.Ok(res) : Results.BadRequest(res);
        });

        api.MapPost("/audio-editor/auto-cue", (AutoCueRequest req, IAudioProductionService prod) =>
        {
            var res = prod.DetectCueInAndEom(req.FilePath, req.ThresholdDb);
            return res.Ok ? Results.Ok(res) : Results.BadRequest(res);
        });

        api.MapGet("/audio-editor/rotators/{rotatorId}/members", async (string rotatorId, PlayoutRepository repo) =>
            Results.Ok(await repo.GetRotatorMembersAsync(rotatorId)));

        api.MapPut("/audio-editor/rotators/{rotatorId}/members", async (string rotatorId, List<RotatorMemberDto> members, PlayoutRepository repo, PlayoutOrchestrator orchestrator) =>
        {
            await repo.SaveRotatorMembersAsync(rotatorId, members);
            orchestrator.NotifyDomainChanged("media", rotatorId, "Updated rotator members");
            return Results.Ok(await repo.GetRotatorMembersAsync(rotatorId));
        });

        api.MapPost("/audio-editor/rotators/{rotatorId}/resolve", async (string rotatorId, PlayoutRepository repo) =>
        {
            var resolved = await repo.ResolveNextRotatorMemberAsync(rotatorId);
            return resolved != null ? Results.Ok(resolved) : Results.NotFound(new { Ok = false, Message = "No eligible playable members in this Rotator." });
        });

        api.MapDelete("/media/{mediaId}", async (string mediaId, bool? deletePhysicalFile, string? operatedBy, int? role, PlayoutRepository repo, PlayoutOrchestrator orchestrator) =>
        {
            var userRole = role.HasValue && Enum.IsDefined(typeof(UserRole), role.Value) ? (UserRole)role.Value : UserRole.Administrator;
            var (ok, msg) = await repo.SafeDeleteMediaAssetAsync(mediaId, deletePhysicalFile ?? false, operatedBy ?? "STUDIO_OP", userRole);
            if (ok) orchestrator.NotifyDomainChanged("media", mediaId, msg);
            return ok
                ? Results.Ok(new { Ok = true, Message = msg })
                : Results.Conflict(new { Ok = false, Message = msg });
        });

        // Playlists
        api.MapGet("/playlists", async (PlayoutRepository repo) =>
            Results.Ok(await repo.GetPlaylistsAsync()));

        api.MapPost("/playlists", async (PlaylistDto playlist, PlayoutRepository repo, PlayoutOrchestrator orchestrator) =>
        {
            await repo.SavePlaylistAsync(playlist);
            orchestrator.NotifyDomainChanged("playlists", playlist.Id, $"Saved playlist '{playlist.Name}'");
            return Results.Ok(playlist);
        });

        api.MapPost("/playlists/{playlistId}/load", async (HttpContext httpContext, string playlistId, bool? replace, QueueReplacementPolicy? policy, SessionTokenService sessions, PlayoutOrchestrator orchestrator, CancellationToken ct) =>
        {
            var (username, role, _) = sessions.ResolveCommandActor(httpContext);
            var effectivePolicy = policy ?? ((replace ?? false)
                ? QueueReplacementPolicy.ReplaceUnlockedPreserveProtectedAndVoiceTracks
                : QueueReplacementPolicy.Append);
            var res = await orchestrator.ExecuteRundownCommandAsync(new RundownCommandRequestDto
            {
                Command = RundownCommandType.LoadPlaylist,
                PlaylistId = playlistId,
                ReplacementPolicy = effectivePolicy,
                OperatedBy = username
            }, role, username, ct);
            if (!res.Ok)
                return Results.Json(new { Ok = false, Message = res.Message, Replacement = res.Replacement, Version = res.Version }, statusCode: res.StatusCode);
            return Results.Ok(new
            {
                Ok = true,
                Message = res.Message,
                Version = res.Version,
                Replacement = res.Replacement,
                Queue = res.Snapshot?.UpcomingQueue ?? (await orchestrator.GetQueueSnapshotAsync(ct)).ToList()
            });
        });

        api.MapDelete("/playlists/{playlistId}", async (string playlistId, PlayoutRepository repo, PlayoutOrchestrator orchestrator) =>
        {
            await repo.DeletePlaylistAsync(playlistId);
            orchestrator.NotifyDomainChanged("playlists", playlistId, "Deleted playlist");
            return Results.NoContent();
        });

        // Schedules
        api.MapGet("/schedules", async (PlayoutRepository repo) =>
            Results.Ok(await repo.GetSchedulesAsync()));

        api.MapPost("/schedules", async (ScheduleDto schedule, PlayoutRepository repo, BroadcastScheduleEvaluator evaluator, PlayoutOrchestrator orchestrator) =>
        {
            var parsedWeeks = StationClock.ParseWeeksOfMonth(schedule.WeeksOfMonth);
            if (parsedWeeks.InvalidTokens.Count > 0)
                return Results.BadRequest(new { Ok = false, Message = $"Invalid WeeksOfMonth value(s): {string.Join(", ", parsedWeeks.InvalidTokens)}. Allowed values: 1st, 2nd, 3rd, 4th, 5th, Last (or 1..5)." });

            string? conflict = await evaluator.CheckPriorityOneConflictAsync(schedule);
            if (!string.IsNullOrWhiteSpace(conflict))
                return Results.Conflict(new { Ok = false, Message = conflict });

            await repo.UpsertScheduleAsync(schedule);
            var (_, cancelRes) = await evaluator.MaterializeDailyScheduleEventsWithReconciliationAsync(evaluator.Clock.Now);
            if (cancelRes.RemovedQueueItemIds.Count > 0 || cancelRes.CancelledEventIds.Count > 0)
            {
                await orchestrator.ReconcileCancelledEventsFromQueueAsync(cancelRes.RemovedQueueItemIds, cancelRes.CancelledEventIds);
            }
            orchestrator.NotifyDomainChanged("schedules", schedule.Id, $"Saved schedule '{schedule.Name}'");
            await orchestrator.PublishRundownSnapshotAsync();
            return Results.Ok(schedule);
        });

        api.MapGet("/schedules/events", async (string? date, BroadcastScheduleEvaluator evaluator) =>
        {
            DateTime target = evaluator.Clock.Now;
            if (!string.IsNullOrWhiteSpace(date) && !DateTime.TryParse(date, System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.None, out target))
                return Results.BadRequest(new { Ok = false, Message = $"Invalid date format '{date}'. Expected yyyy-MM-dd." });
            return Results.Ok(await evaluator.MaterializeDailyScheduleEventsAsync(target));
        });

        // Cartwall (Instant Playback Hotkeys)
        api.MapGet("/cartwall/pages", async (PlayoutRepository repo) =>
            Results.Ok(await repo.GetCartwallPagesAsync()));

        api.MapPost("/cartwall/pages", async (CreateCartwallPageRequest req, PlayoutRepository repo, PlayoutOrchestrator orchestrator) =>
        {
            var userRole = req.Role.HasValue && Enum.IsDefined(typeof(UserRole), req.Role.Value) ? (UserRole)req.Role.Value : UserRole.Administrator;
            var (ok, msg, page) = await repo.CreateCartwallPageAsync(req.Name, req.Description ?? "", req.OperatedBy ?? "STUDIO_OP", userRole);
            if (ok) orchestrator.NotifyDomainChanged("cartwall", page?.Id, msg);
            return ok ? Results.Ok(new { Ok = true, Message = msg, Page = page }) : Results.BadRequest(new { Ok = false, Message = msg });
        });

        api.MapPut("/cartwall/pages/{pageId}", async (string pageId, RenameCartwallPageRequest req, PlayoutRepository repo, PlayoutOrchestrator orchestrator) =>
        {
            var userRole = req.Role.HasValue && Enum.IsDefined(typeof(UserRole), req.Role.Value) ? (UserRole)req.Role.Value : UserRole.Administrator;
            var (ok, msg) = await repo.RenameCartwallPageAsync(pageId, req.NewName, req.OperatedBy ?? "STUDIO_OP", userRole);
            if (ok) orchestrator.NotifyDomainChanged("cartwall", pageId, msg);
            return ok ? Results.Ok(new { Ok = true, Message = msg }) : Results.BadRequest(new { Ok = false, Message = msg });
        });

        api.MapDelete("/cartwall/pages/{pageId}", async (string pageId, string? operatedBy, int? role, PlayoutRepository repo, PlayoutOrchestrator orchestrator) =>
        {
            var userRole = role.HasValue && Enum.IsDefined(typeof(UserRole), role.Value) ? (UserRole)role.Value : UserRole.Administrator;
            var (ok, msg) = await repo.DeleteCartwallPageAsync(pageId, operatedBy ?? "STUDIO_OP", userRole);
            if (ok) orchestrator.NotifyDomainChanged("cartwall", pageId, msg);
            return ok ? Results.Ok(new { Ok = true, Message = msg }) : Results.Conflict(new { Ok = false, Message = msg });
        });

        api.MapPost("/cartwall/buttons/swap", async (SwapCartwallButtonsRequest req, PlayoutRepository repo, PlayoutOrchestrator orchestrator) =>
        {
            var (ok, msg) = await repo.SwapCartwallButtonsAsync(req.BankNumber, req.SlotA, req.SlotB, req.OperatedBy ?? "STUDIO_OP");
            if (ok) orchestrator.NotifyDomainChanged("cartwall", null, msg);
            return ok ? Results.Ok(new { Ok = true, Message = msg }) : Results.BadRequest(new { Ok = false, Message = msg });
        });

        api.MapDelete("/cartwall/buttons/{cartId}", async (string cartId, string? operatedBy, int? role, PlayoutRepository repo, PlayoutOrchestrator orchestrator) =>
        {
            var userRole = role.HasValue && Enum.IsDefined(typeof(UserRole), role.Value) ? (UserRole)role.Value : UserRole.Administrator;
            var (ok, msg) = await repo.DeleteCartwallButtonAsync(cartId, operatedBy ?? "STUDIO_OP", userRole);
            if (ok) orchestrator.NotifyDomainChanged("cartwall", cartId, msg);
            return ok ? Results.Ok(new { Ok = true, Message = msg }) : Results.BadRequest(new { Ok = false, Message = msg });
        });

        api.MapGet("/carts", async (int? bank, PlayoutRepository repo, IAudioEngine engine) =>
        {
            var carts = await repo.GetCartWallItemsAsync(bank ?? 1);
            var activeMap = engine.GetActiveCartPlaybacks().ToDictionary(a => a.CartId, a => a);
            return Results.Ok(carts.Select(c =>
                activeMap.TryGetValue(c.Id, out var act)
                    ? c with { IsPlaying = true, IsFading = act.IsFading, RemainingMs = act.RemainingMs, DurationMs = act.TotalDurationMs > 0 ? act.TotalDurationMs : c.DurationMs }
                    : c with { IsPlaying = false, IsFading = false, RemainingMs = 0 }).ToList());
        });

        api.MapPost("/carts", async (CartWallItemDto cart, PlayoutRepository repo, PlayoutOrchestrator orchestrator) =>
        {
            await repo.SaveCartWallItemAsync(cart);
            await repo.RecordActivityLogAsync("STUDIO_OP", "Operator", "CARTWALL_BTN_SAVE", $"Saved Cartwall button '{cart.Label}' (Bank {cart.BankNumber}, Slot {cart.SlotIndex + 1})", "Cartwall", cart.Id);
            orchestrator.NotifyDomainChanged("cartwall", cart.Id, $"Saved Cartwall button '{cart.Label}'");
            return Results.Ok(cart);
        });

        api.MapPost("/carts/{cartId}/stop", async (string cartId, int? fadeOutMs, IAudioEngine engine, PlayoutRepository repo, PlayoutOrchestrator orchestrator) =>
        {
            await engine.StopCartAsync(cartId, fadeOutMs ?? 250);
            orchestrator.PublishTelemetryNow();
            await repo.RecordActivityLogAsync("STUDIO_OP", "Operator", "CARTWALL_STOP", $"Fade/Stop Cartwall button {cartId} ({fadeOutMs ?? 250}ms)", "Cartwall", cartId);
            return Results.Ok(new { Ok = true, ActiveCarts = engine.GetActiveCartPlaybacks() });
        });

        api.MapPost("/carts/{cartId}/trigger", async (string cartId, int? bank, PlayoutRepository repo, IAudioEngine engine, PlayoutOrchestrator orchestrator) =>
        {
            var carts = await repo.GetCartWallItemsAsync(bank ?? 1);
            var cart = carts.FirstOrDefault(c => c.Id == cartId);
            if (cart == null) return Results.NotFound();
            bool playing = await engine.TriggerCartAsync(cart);
            orchestrator.PublishTelemetryNow();
            await repo.RecordActivityLogAsync("STUDIO_OP", "Operator", playing ? "CART_PLAY" : "CART_STOP",
                playing ? $"Cart [{cart.ShortcutKey}] Started: {cart.Label}" : $"Cart [{cart.ShortcutKey}] Stopped: {cart.Label}", "Cart", cartId);
            return Results.Ok(new { CartId = cartId, IsPlaying = playing });
        });

        api.MapPost("/carts/stop-all", async (IAudioEngine engine, PlayoutRepository repo, PlayoutOrchestrator orchestrator) =>
        {
            await engine.StopAllCartsAsync();
            orchestrator.PublishTelemetryNow();
            await repo.RecordActivityLogAsync("STUDIO_OP", "Operator", "CART_STOP_ALL", "Stop All Carts", "Cart");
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

        // Playback Logs, Activity Log & RTMS Sync
        api.MapGet("/logs/playback", async (int? limit, PlayoutRepository repo) =>
            Results.Ok(await repo.GetPlaybackLogsAsync(limit ?? 200)));

        api.MapGet("/logs/playback-by-date", async (string date, int? limit, PlayoutRepository repo) =>
            Results.Ok(await repo.GetPlaybackLogsByDateAsync(date, limit ?? 500)));

        api.MapGet("/logs/activity", async (int? limit, PlayoutRepository repo) =>
            Results.Ok(await repo.GetActivityLogsAsync(limit ?? 300)));

        api.MapPost("/rtms/sync", async (RtmsIntegrationAdapter rtms, BroadcastScheduleEvaluator evaluator, PlayoutOrchestrator orchestrator, PlayoutRepository repo) =>
        {
            var summary = await rtms.SynchronizeAsync();
            if (summary.Success)
            {
                await orchestrator.ReconcileCancelledEventsFromQueueAsync(summary.RemovedQueueItemIds, summary.CancelledEventIds);
                var (_, matCancel) = await evaluator.MaterializeDailyScheduleEventsWithReconciliationAsync(evaluator.Clock.Now);
                await orchestrator.ReconcileCancelledEventsFromQueueAsync(matCancel.RemovedQueueItemIds, matCancel.CancelledEventIds);
                orchestrator.NotifyDomainChanged("schedules", null, summary.StatusMessage);
            }
            orchestrator.RtmsSyncStatus = summary.StatusMessage;
            orchestrator.PendingRtmsSyncCount = summary.PendingOutboundCount;
            await repo.RecordActivityLogAsync("SYSTEM", "RTMS", "RTMS_SYNC", $"RTMS Sync: {summary.StatusMessage}", "RTMS");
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
            var (spokenPhrase, durationMs) = await orchestrator.TriggerTimeAnnouncementAsync(orchestrator.StationClock.Now, "STUDIO_OP");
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
            await repo.RecordActivityLogAsync("STUDIO_OP", "Operator", "PFL_START", $"Cue / PFL: {media.Artist} - {media.Title}", "PFL", media.Id);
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

        api.MapPost("/prelisten/stop", async (IAudioEngine engine, PlayoutRepository repo) =>
        {
            await engine.StopPrelistenAsync();
            await repo.RecordActivityLogAsync("STUDIO_OP", "Operator", "PFL_STOP", "Cue / PFL: Stopped", "PFL");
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

        api.MapPost("/prelisten/cue-points", async (UpdateCuePointsRequest req, PlayoutRepository repo, IAudioEngine engine, PlayoutOrchestrator orchestrator) =>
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
            orchestrator.NotifyDomainChanged("media", updated.Id, $"Updated cue points for '{updated.Title}'");
            return Results.Ok(updated);
        });

        api.MapPost("/prelisten/device", async (AudioDeviceDto device, IAudioEngine engine) =>
        {
            await engine.SwitchMonitorDeviceAsync(device);
            return Results.Ok(engine.GetPrelistenStatus());
        });

        api.MapPost("/prelisten/start-file", async (PrelistenFileRequest req, IAudioEngine engine) =>
        {
            if (string.IsNullOrWhiteSpace(req.FilePath) || !File.Exists(req.FilePath))
                return Results.BadRequest(new { Message = "Preview file does not exist." });
            var tempMedia = new MediaItemDto
            {
                Id = $"VT-PREVIEW-{Guid.NewGuid():N}",
                Title = string.IsNullOrWhiteSpace(req.Title) ? Path.GetFileNameWithoutExtension(req.FilePath) : req.Title,
                Artist = "Voice Tracker Preview",
                CategoryId = (int)MediaCategoryType.VoiceTracks,
                CategoryName = "Voice Tracks",
                FilePath = req.FilePath,
                DurationMs = req.DurationMs
            };
            await engine.StartPrelistenAsync(tempMedia, req.StartAtMs);
            return Results.Ok(engine.GetPrelistenStatus());
        });

        api.MapPost("/prelisten/start-segue", async (SeguePreviewRenderRequestDto req, IAudioProductionService prod, IAudioEngine engine) =>
        {
            var rendered = prod.RenderSeguePreviewWav(req);
            if (!rendered.Ok || string.IsNullOrWhiteSpace(rendered.PreviewFilePath) || !File.Exists(rendered.PreviewFilePath))
                return Results.BadRequest(new { Message = rendered.Message });

            var tempMedia = new MediaItemDto
            {
                Id = $"SEG-PREVIEW-{Guid.NewGuid():N}",
                Title = string.IsNullOrWhiteSpace(req.Title) ? "3-Track SEG Preview" : req.Title!,
                Artist = "Pre-Cut → VT → Post-Cut",
                CategoryId = (int)MediaCategoryType.VoiceTracks,
                CategoryName = "Voice Tracks",
                FilePath = rendered.PreviewFilePath,
                DurationMs = rendered.DurationMs
            };
            await engine.StartPrelistenAsync(tempMedia, 0);
            return Results.Ok(engine.GetPrelistenStatus());
        });

        // ================= VOICE TRACKER ENDPOINTS =================
        api.MapGet("/voice-tracker/session/{playlistEntryId}", async (string playlistEntryId, PlayoutRepository repo) =>
        {
            var session = await repo.GetVoiceTrackSessionByPlaylistEntryAsync(playlistEntryId);
            return session == null ? Results.NotFound() : Results.Ok(session);
        });

        api.MapGet("/voice-tracker/versions/{sessionId}", async (string sessionId, PlayoutRepository repo) =>
        {
            return Results.Ok(await repo.GetVoiceTrackVersionsAsync(sessionId));
        });

        api.MapPost("/voice-tracker/save", async (SaveVoiceTrackRequestDto req, PlayoutRepository repo, PlayoutOrchestrator orchestrator) =>
        {
            var result = await repo.SaveVoiceTrackSessionAsync(req);
            if (!result.Ok)
                return Results.BadRequest(result);

            if (result.SavedMedia != null && result.Session != null)
            {
                await orchestrator.UpdateQueueItemVoiceTrackMediaAsync(req.PlaylistEntryId, result.SavedMedia, result.Session);
                orchestrator.NotifyDomainChanged("voicetracks", req.PlaylistEntryId, $"Saved VT '{result.Session.Title}'");
                orchestrator.NotifyDomainChanged("media", result.SavedMedia.Id, $"Added VT media '{result.SavedMedia.Title}'");
            }
            return Results.Ok(result);
        });

        api.MapPost("/voice-tracker/distribution", async (HttpContext ctx, SessionTokenService sessions, VoiceTrackDistributionRequest req, PlayoutRepository repo) =>
        {
            var role = sessions.ResolveEffectiveRole(ctx, req.Role);
            var (ok, msg) = await repo.UpdateVoiceTrackDistributionAsync(
                req.SessionId,
                req.DestinationStation,
                req.IsOverride,
                req.Reason ?? string.Empty,
                req.OperatedBy ?? "STUDIO_OP",
                role);
            return ok
                ? Results.Ok(new { Ok = true, Message = msg })
                : Results.Json(new { Ok = false, Message = msg }, statusCode: StatusCodes.Status403Forbidden);
        });

        api.MapPost("/voice-tracker/log-event", async (VoiceTrackLogEventRequest req, PlayoutRepository repo) =>
        {
            await repo.RecordActivityLogAsync(req.OperatedBy ?? "STUDIO_OP", "PresenterDj", req.Action, req.Details, "VoiceTracker", req.EntityId ?? "");
            return Results.Ok(new { Ok = true });
        });

        api.MapPost("/admin/shutdown", async (HttpContext ctx, SessionTokenService sessions, IAudioEngine engine, PlayoutOrchestrator orchestrator, PlayoutRepository repo, IHostApplicationLifetime lifetime) =>
        {
            var role = sessions.ResolveEffectiveRole(ctx, null);
            if (role is not (UserRole.Administrator or UserRole.StationManager or UserRole.TechnicalOperator))
                return Results.Json(new { Ok = false, Message = "Forbidden: Administrator, StationManager, or TechnicalOperator role required." }, statusCode: StatusCodes.Status403Forbidden);

            await repo.RecordActivityLogAsync("STUDIO_OP", role.ToString(), "SERVICE_EXIT", "Exit", "Service");
            orchestrator.NotifyOperatorStopped();
            await engine.StopAsync(0, PlaybackRecordStatus.Interrupted);
            await engine.StopAllCartsAsync(0);
            await engine.StopPrelistenAsync();
            lifetime.StopApplication();
            return Results.Ok(new { Message = "Shutting down KrystalPlayoutService" });
        });

        api.MapPost("/admin/clear-demo-records", async (HttpContext ctx, SessionTokenService sessions, PlayoutOrchestrator orchestrator) =>
        {
            var role = sessions.ResolveEffectiveRole(ctx, null);
            if (role is not (UserRole.Administrator or UserRole.StationManager))
                return Results.Json(new { Ok = false, Message = "Forbidden: Administrator or StationManager role required." }, statusCode: StatusCodes.Status403Forbidden);

            await orchestrator.ClearAllOperationalAndDemoRecordsAsync();
            return Results.Ok(new { Message = "All demo and operational records purged." });
        });

        api.MapGet("/settings", async (PlayoutRepository repo) =>
        {
            var all = await repo.GetAllSettingsAsync();
            // P0.6: Never expose plaintext secrets over GET /api/v1/settings
            bool hasRtmsKey = all.TryGetValue("RtmsApiKey", out var rk) && !string.IsNullOrWhiteSpace(rk);
            bool hasApiKey = (all.TryGetValue("ApiAccessKey", out var ak) && !string.IsNullOrWhiteSpace(ak)) ||
                             (all.TryGetValue("ApiKey", out var k) && !string.IsNullOrWhiteSpace(k));
            all["RtmsApiKey"] = hasRtmsKey ? "********" : string.Empty;
            all["ApiKey"] = hasApiKey ? "********" : string.Empty;
            all["ApiAccessKey"] = hasApiKey ? "********" : string.Empty;
            all["_HasRtmsApiKey"] = hasRtmsKey ? "true" : "false";
            all["_HasApiAccessKey"] = hasApiKey ? "true" : "false";
            all["_DatabasePath"] = repo.DatabaseFilePath;
            return Results.Ok(all);
        });

        api.MapPost("/settings", async (Dictionary<string, string> settings, PlayoutRepository repo, IAudioEngine engine, PlayoutOrchestrator orchestrator, RtmsIntegrationAdapter rtms) =>
        {
            if (settings.TryGetValue("TimeZoneId", out var requestedTz))
            {
                if (!StationClock.TryResolveTimeZone(requestedTz, out _))
                    return Results.BadRequest(new { Ok = false, Message = $"Invalid broadcast timezone identifier '{requestedTz}'." });
            }

            foreach (var kvp in settings)
            {
                if (kvp.Key.StartsWith('_')) continue; // skip read-only diagnostic metadata keys
                if (SecretProtection.IsSensitiveKey(kvp.Key) && kvp.Value == "********") continue; // preserve existing secret
                await repo.SetSettingAsync(kvp.Key, kvp.Value, "STUDIO_ADMIN");
            }

            if (settings.TryGetValue("TimeZoneId", out var validTz))
            {
                orchestrator.StationClock.TrySetTimeZone(validTz);
            }

            if (settings.TryGetValue("StationName", out var stName) && !string.IsNullOrWhiteSpace(stName))
            {
                await orchestrator.SaveTimeAnnouncerConfigAsync(orchestrator.TimeAnnouncerConfig with { StationName = stName.Trim() });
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

            if (settings.TryGetValue("RtmsApiKey", out var rtmsKey) && !string.IsNullOrWhiteSpace(rtmsKey))
            {
                rtms.SetBearerToken(rtmsKey.Trim());
            }

            if (settings.TryGetValue("RepeatTrackEnabled", out var rtStr) && bool.TryParse(rtStr, out bool rtVal))
            {
                orchestrator.RepeatTrackEnabled = rtVal;
            }

            if (settings.TryGetValue("RepeatPlaylistEnabled", out var rpStr) && bool.TryParse(rpStr, out bool rpVal))
            {
                orchestrator.RepeatPlaylistEnabled = rpVal;
            }

            orchestrator.NotifyDomainChanged("settings", null, "Station settings updated");
            return Results.Ok(settings);
        });

        api.MapPost("/settings/test-rtms", async (RtmsIntegrationAdapter rtms) =>
        {
            var summary = await rtms.SynchronizeAsync();
            return Results.Ok(summary);
        });

        // ================= RTMS AUTHENTICATION & AD SCHEDULING MANAGEMENT =================
        api.MapPost("/rtms/login", async (RtmsLoginRequest req, RtmsIntegrationAdapter rtms, PlayoutOrchestrator orchestrator, BroadcastScheduleEvaluator evaluator) =>
        {
            if (string.IsNullOrWhiteSpace(req.BaseUrl) || string.IsNullOrWhiteSpace(req.Email) || string.IsNullOrWhiteSpace(req.Password))
                return Results.BadRequest(new { Ok = false, Message = "RTMS URL, email, and password are required." });

            bool authOk = await rtms.AuthenticateWithRtmsAsync(req.BaseUrl, req.Email, req.Password);
            if (!authOk)
                return Results.Json(new { Ok = false, Message = rtms.LastStatusMessage }, statusCode: StatusCodes.Status401Unauthorized);

            var sync = await rtms.SynchronizeAsync();
            await orchestrator.ReconcileCancelledEventsFromQueueAsync(sync.RemovedQueueItemIds, sync.CancelledEventIds);
            var (_, matCancel) = await evaluator.MaterializeDailyScheduleEventsWithReconciliationAsync(evaluator.Clock.Now);
            await orchestrator.ReconcileCancelledEventsFromQueueAsync(matCancel.RemovedQueueItemIds, matCancel.CancelledEventIds);
            orchestrator.RtmsSyncStatus = sync.StatusMessage;
            orchestrator.PendingRtmsSyncCount = sync.PendingOutboundCount;
            orchestrator.NotifyDomainChanged("schedules", null, sync.StatusMessage);
            await orchestrator.PublishRundownSnapshotAsync();
            return Results.Ok(new { Ok = true, Message = sync.StatusMessage, Summary = sync });
        });

        api.MapPost("/schedules/create-validated", async (ScheduleDto schedule, PlayoutRepository repo, BroadcastScheduleEvaluator evaluator, PlayoutOrchestrator orchestrator) =>
        {
            var parsedWeeks = StationClock.ParseWeeksOfMonth(schedule.WeeksOfMonth);
            if (parsedWeeks.InvalidTokens.Count > 0)
                return Results.BadRequest(new { Ok = false, Message = $"Invalid WeeksOfMonth value(s): {string.Join(", ", parsedWeeks.InvalidTokens)}. Allowed values: 1st, 2nd, 3rd, 4th, 5th, Last (or 1..5)." });

            string? conflict = await evaluator.CheckPriorityOneConflictAsync(schedule);
            if (!string.IsNullOrWhiteSpace(conflict))
                return Results.Conflict(new { Ok = false, Message = conflict });

            await repo.UpsertScheduleAsync(schedule);
            var (_, cancelRes) = await evaluator.MaterializeDailyScheduleEventsWithReconciliationAsync(evaluator.Clock.Now);
            if (cancelRes.RemovedQueueItemIds.Count > 0 || cancelRes.CancelledEventIds.Count > 0)
            {
                await orchestrator.ReconcileCancelledEventsFromQueueAsync(cancelRes.RemovedQueueItemIds, cancelRes.CancelledEventIds);
            }
            await repo.RecordActivityLogAsync("STUDIO_OP", "TrafficOperator", "SCHEDULE_SAVE", $"Saved ad campaign '{schedule.Name}' ({string.Join(",", schedule.HourPoints)}, P{schedule.Priority})", "Schedule", schedule.Id);
            orchestrator.NotifyDomainChanged("schedules", schedule.Id, $"Saved campaign '{schedule.Name}'");
            await orchestrator.PublishRundownSnapshotAsync();
            return Results.Ok(new { Ok = true, Message = $"Saved campaign '{schedule.Name}' and materialized today's ad slots." });
        });

        api.MapDelete("/schedules/{id}", async (string id, PlayoutRepository repo, PlayoutOrchestrator orchestrator) =>
        {
            var removedQueueIds = await repo.DeleteScheduleAsync(id);
            await orchestrator.ReconcileCancelledEventsFromQueueAsync(removedQueueIds);
            orchestrator.NotifyDomainChanged("schedules", id, "Deleted schedule");
            await orchestrator.PublishRundownSnapshotAsync();
            return Results.Ok(new { Ok = true, Message = "Schedule deleted." });
        });

        api.MapPost("/schedules/materialize", async (BroadcastScheduleEvaluator evaluator, PlayoutOrchestrator orchestrator) =>
        {
            var (events, cancelRes) = await evaluator.MaterializeDailyScheduleEventsWithReconciliationAsync(evaluator.Clock.Now);
            if (cancelRes.RemovedQueueItemIds.Count > 0 || cancelRes.CancelledEventIds.Count > 0)
            {
                await orchestrator.ReconcileCancelledEventsFromQueueAsync(cancelRes.RemovedQueueItemIds, cancelRes.CancelledEventIds);
            }
            orchestrator.NotifyDomainChanged("schedules", null, $"Materialized {events.Count} event(s) for today.");
            await orchestrator.PublishRundownSnapshotAsync();
            return Results.Ok(events);
        });

        api.MapPost("/schedules/fire-event/{eventId}", async (string eventId, PlayoutRepository repo, PlayoutOrchestrator orchestrator) =>
        {
            var events = await repo.GetScheduleEventsForDateAsync(orchestrator.StationClock.TodayDateString);
            var ev = events.FirstOrDefault(e => e.Id == eventId);
            if (ev == null || string.IsNullOrWhiteSpace(ev.MediaId))
                return Results.NotFound(new { Ok = false, Message = "Scheduled event or audio spot not found." });

            if (ev.ExecutionStatus is PlaybackRecordStatus.Queued or PlaybackRecordStatus.Started or PlaybackRecordStatus.Completed)
                return Results.Conflict(new { Ok = false, Message = $"Scheduled event '{ev.EventName}' ({ev.ScheduledTime}) is already {ev.ExecutionStatus}." });

            var media = await repo.GetMediaByIdAsync(ev.MediaId);
            if (media == null || media.IsMissing || !File.Exists(media.FilePath))
                return Results.BadRequest(new { Ok = false, Message = "Commercial audio file is missing on disk." });

            var sch = (await repo.GetSchedulesAsync()).FirstOrDefault(s => s.Id == ev.ScheduleId);
            bool isRtms = sch?.RtmsScheduleId.HasValue == true || string.Equals(ev.EventType, "Commercial", StringComparison.OrdinalIgnoreCase);
            var qItem = new QueueItemDto
            {
                Id = Guid.NewGuid().ToString("N"),
                MediaId = media.Id,
                MediaNumber = media.MediaNumber,
                Title = media.Title,
                Artist = sch?.ClientName ?? media.Artist,
                CategoryName = "Advertisements",
                FilePath = media.FilePath,
                DurationMs = media.DurationMs,
                CrossfadeMs = 0,
                Source = isRtms ? PlaybackSourceType.CommercialBreak : PlaybackSourceType.ScheduledEvent,
                ScheduleEventId = ev.Id,
                ScheduleId = ev.ScheduleId,
                RtmsScheduleId = sch?.RtmsScheduleId,
                ClientName = sch?.ClientName ?? string.Empty,
                ContractNumber = sch?.ContractNumber ?? string.Empty,
                ScheduledTime = ev.ScheduledTime,
                Status = PlaybackRecordStatus.Queued,
                AddedBy = "MANUAL_AD_FIRE",
                LockKind = isRtms ? QueueLockKind.RtmsCommercialLocked : QueueLockKind.LocalScheduled,
                ItemOrigin = isRtms ? "RTMS" : $"LOCAL_SCHEDULE:{ev.ScheduleId}"
            };
            await orchestrator.EnqueueItemInternalAsync(qItem, insertNext: true);
            await repo.UpdateScheduleEventStatusAsync(ev.Id, PlaybackRecordStatus.Queued, null, "Queued manually from RTMS Ads console");
            await orchestrator.PublishRundownSnapshotAsync();
            return Results.Ok(new { Ok = true, Message = $"Queued commercial '{media.Title}' ({ev.ScheduledTime}) as Next-to-Play (RTMS-locked)." });
        });

        // ================= TIER 2: FORMAT CLOCKS & MUSIC SCHEDULER =================
        api.MapGet("/clocks", async (PlayoutRepository repo) =>
            Results.Ok(await repo.GetFormatClocksAsync()));

        api.MapPost("/clocks", async (FormatClockDto clock, PlayoutRepository repo, PlayoutOrchestrator orchestrator) =>
        {
            await repo.SaveFormatClockAsync(clock);
            orchestrator.NotifyDomainChanged("clocks", clock.Id, $"Saved Format Clock '{clock.Name}'");
            return Results.Ok(clock);
        });

        api.MapDelete("/clocks/{id}", async (string id, PlayoutRepository repo, PlayoutOrchestrator orchestrator) =>
        {
            await repo.DeleteFormatClockAsync(id);
            orchestrator.NotifyDomainChanged("clocks", id, "Deleted Format Clock");
            return Results.Ok(new { Ok = true });
        });

        api.MapPost("/clocks/{id}/generate", async (HttpContext httpContext, string id, bool? loadToQueue, bool? replaceQueue, QueueReplacementPolicy? policy, FormatClockGenerator generator, SessionTokenService sessions, PlayoutOrchestrator orchestrator, CancellationToken ct) =>
        {
            var result = await generator.GenerateHourLogAsync(id, ct);
            if (result.Ok && loadToQueue == true && result.Items.Count > 0)
            {
                var (username, role, _) = sessions.ResolveCommandActor(httpContext);
                var effectivePolicy = policy ?? ((replaceQueue ?? false)
                    ? QueueReplacementPolicy.ReplaceUnlockedPreserveProtectedAndVoiceTracks
                    : QueueReplacementPolicy.Append);
                var cmdRes = await orchestrator.ExecuteRundownCommandAsync(new RundownCommandRequestDto
                {
                    Command = RundownCommandType.ApplyFormatClock,
                    ClockId = id,
                    ClockGeneratedItems = result.Items,
                    ReplacementPolicy = effectivePolicy,
                    OperatedBy = username
                }, role, username, ct);
                if (!cmdRes.Ok)
                    return Results.Json(cmdRes, statusCode: cmdRes.StatusCode);

                result = result with { ReplacementResult = cmdRes.Replacement };
                orchestrator.NotifyDomainChanged("playlists", id, $"Loaded generated clock '{result.ClockName}' ({result.GeneratedCount} items)");
            }
            return Results.Ok(result);
        });

        // ================= TIER 2: NOW-PLAYING RDS / JSON / WEBHOOK EXPORT =================
        api.MapGet("/now-playing/config", (NowPlayingExporter exporter) =>
            Results.Ok(exporter.Config));

        api.MapPost("/now-playing/config", async (NowPlayingExportConfigDto cfg, NowPlayingExporter exporter, PlayoutOrchestrator orchestrator) =>
        {
            await exporter.SaveConfigAsync(cfg);
            orchestrator.NotifyDomainChanged("settings", null, "Updated Now-Playing Export config");
            return Results.Ok(exporter.Config);
        });

        api.MapPost("/now-playing/test", async (NowPlayingExporter exporter, PlayoutOrchestrator orchestrator) =>
        {
            var sample = orchestrator.GetCurrentTelemetry().NowPlaying ?? new QueueItemDto
            {
                Title = "Krystal Playout Test Signal",
                Artist = orchestrator.TimeAnnouncerConfig.StationName,
                CategoryName = "Station IDs",
                MediaNumber = "TEST-001",
                DurationMs = 15000
            };
            var (ok, summary) = await exporter.ExportNowPlayingAsync(sample, orchestrator.TimeAnnouncerConfig.StationName);
            return Results.Ok(new { Ok = ok, Message = summary, Config = exporter.Config });
        });

        // ================= TIER 3: ENTERPRISE MAINTENANCE (BACKUPS & INTEGRITY SCAN) =================
        api.MapGet("/maintenance/status", (BroadcastMaintenanceService maintenance) =>
            Results.Ok(maintenance.Status));

        api.MapPost("/maintenance/backup-now", async (BroadcastMaintenanceService maintenance) =>
            Results.Ok(await maintenance.RunOnlineBackupAsync(14, "STUDIO_OP")));

        api.MapPost("/maintenance/scan-media", async (BroadcastMaintenanceService maintenance) =>
            Results.Ok(await maintenance.RunMediaIntegrityScanAsync("STUDIO_OP")));

        // ================= TIER 3: HARDWARE / GPIO / CONSOLE FADER-START BRIDGE =================
        api.MapPost("/gpio/trigger", async (GpioTriggerRequestDto req, IAudioEngine engine, PlayoutOrchestrator orchestrator, PlayoutRepository repo) =>
        {
            string cmd = (req.Command ?? string.Empty).Trim().ToUpperInvariant();
            string src = string.IsNullOrWhiteSpace(req.Source) ? "CONSOLE_GPIO" : req.Source.Trim();
            string msg;
            bool ok = true;

            switch (cmd)
            {
                case "FADER_START":
                    if (engine.Status == PlaybackStatus.Paused)
                    {
                        await engine.ResumeAsync();
                        msg = "GPIO FADER_START: Resumed active On-Air deck.";
                    }
                    else if (engine.Status == PlaybackStatus.Stopped)
                    {
                        await orchestrator.PlayNextFromQueueAsync(crossfade: false);
                        msg = "GPIO FADER_START: Fired next queued event On-Air.";
                    }
                    else
                    {
                        await orchestrator.PlayNextFromQueueAsync(crossfade: true);
                        msg = "GPIO FADER_START: Crossfaded to next queued event.";
                    }
                    break;

                case "FADER_STOP":
                    int fadeMs = int.TryParse(req.Target, out int parsedFade) ? Math.Clamp(parsedFade, 0, 5000) : 300;
                    orchestrator.NotifyOperatorStopped();
                    await engine.StopAsync(fadeMs, PlaybackRecordStatus.Interrupted);
                    msg = $"GPIO FADER_STOP: Stopped On-Air deck ({fadeMs}ms fade).";
                    break;

                case "MIC_ON":
                    await engine.SetLiveInputAsync(true);
                    msg = "GPIO MIC_ON: Live studio microphone active (Main Deck ducked).";
                    break;

                case "MIC_OFF":
                    await engine.SetLiveInputAsync(false);
                    msg = "GPIO MIC_OFF: Live studio microphone off (Main Deck restored).";
                    break;

                case "CART_FIRE":
                    var carts = await repo.GetCartWallItemsAsync(1);
                    CartWallItemDto? targetCart = null;
                    if (int.TryParse(req.Target, out int slotNum))
                        targetCart = carts.FirstOrDefault(c => c.SlotIndex == slotNum - 1);
                    else if (!string.IsNullOrWhiteSpace(req.Target))
                        targetCart = carts.FirstOrDefault(c => string.Equals(c.ShortcutKey, req.Target.Trim(), StringComparison.OrdinalIgnoreCase));
                    targetCart ??= carts.FirstOrDefault(c => !string.IsNullOrWhiteSpace(c.FilePath) && File.Exists(c.FilePath));

                    if (targetCart == null)
                    {
                        ok = false;
                        msg = $"GPIO CART_FIRE: No playable cart matched target '{req.Target}'.";
                    }
                    else
                    {
                        ok = await engine.TriggerCartAsync(targetCart);
                        msg = ok ? $"GPIO CART_FIRE: Triggered Cart '{targetCart.Label}'." : $"GPIO CART_FIRE: Failed triggering '{targetCart.Label}'.";
                    }
                    break;

                case "TIME_CHECK":
                    var (phrase, _) = await orchestrator.TriggerTimeAnnouncementAsync(triggeredBy: src);
                    msg = $"GPIO TIME_CHECK: Announced '{phrase}'.";
                    break;

                default:
                    ok = false;
                    msg = $"Unknown GPIO command '{cmd}'. Supported: FADER_START, FADER_STOP, MIC_ON, MIC_OFF, CART_FIRE, TIME_CHECK.";
                    break;
            }

            await repo.RecordActivityLogAsync(src, "HardwareGPIO", "GPIO_TRIGGER", $"{cmd} ({req.Target ?? "-"}) -> {msg}", "GPIO", cmd);
            return ok
                ? Results.Ok(new GpioTriggerResponseDto(ok, cmd, msg, DateTime.UtcNow))
                : Results.BadRequest(new GpioTriggerResponseDto(ok, cmd, msg, DateTime.UtcNow));
        });
    }
}

public sealed record LoginRequest(string Username, string Password);
public sealed record SetModeRequest(OperatingMode Mode, string? OperatorName);
public sealed record SetVolumeRequest(double MasterVolumeDb);
public sealed record LiveInputRequest(bool Enabled, string? InputDeviceId, double DuckMainDeckDb = -12.0);
public sealed record EnqueueMediaRequest(string MediaId, PlaybackSourceType Source = PlaybackSourceType.LiveAssistManual, bool InsertNext = false, string? AddedBy = "OPERATOR");
public sealed record ReorderQueueRequest(string QueueItemId, int NewZeroBasedIndex);
public sealed record BatchQueuePositionRequest(List<string> QueueItemIds, int TargetZeroBasedIndex, string? OperatedBy = "STUDIO_OP");
public sealed record InsertAtPositionRequest(string MediaId, int TargetZeroBasedIndex, PlaybackSourceType Source = PlaybackSourceType.LiveAssistManual, bool IsVoiceTrack = false, string? LinkedPrevMediaId = null, string? LinkedNextMediaId = null, string? AddedBy = "STUDIO_OP");
public sealed record RestoreDeletedItemRequest(string DeletedItemId, int TargetZeroBasedIndex, string? OperatedBy = "STUDIO_OP");
public sealed record PrelistenStartRequest(string MediaId, long? StartAtMs = null);
public sealed record PrelistenSeekRequest(long PositionMs);
public sealed record UpdateCuePointsRequest(string MediaId, long? CueInMs = null, long? CueOutMs = null, long? IntroMs = null, long? OutroMs = null);
public sealed record QuickEditMediaRequest(long CueInMs, long CueOutMs, int FadeInMs = 0, int FadeOutMs = 1500, string? OperatedBy = "STUDIO_OP");
public sealed record CreateCartwallPageRequest(string Name, string? Description = "", string? OperatedBy = "STUDIO_OP", int? Role = null);
public sealed record RenameCartwallPageRequest(string NewName, string? OperatedBy = "STUDIO_OP", int? Role = null);
public sealed record SwapCartwallButtonsRequest(int BankNumber, int SlotA, int SlotB, string? OperatedBy = "STUDIO_OP");
public sealed record StartRecordRequest(int DeviceIndex = 0, bool ArmedOnly = false, double ArmedThresholdDb = -30.0, bool ChaseEnabled = false);
public sealed record NormalizeAudioRequest(string SourceFilePath, double TargetPeakDb = -1.0);
public sealed record AutoCueRequest(string FilePath, double ThresholdDb = -45.0);
public sealed record PrelistenFileRequest(string FilePath, string? Title = null, long DurationMs = 0, long? StartAtMs = null);
public sealed record VoiceTrackDistributionRequest(string SessionId, string DestinationStation, bool IsOverride, string? Reason = "", string? OperatedBy = "STUDIO_OP", int? Role = null);
public sealed record VoiceTrackLogEventRequest(string Action, string Details, string? EntityId = "", string? OperatedBy = "STUDIO_OP");
public sealed record RtmsLoginRequest(string BaseUrl, string Email, string Password);

