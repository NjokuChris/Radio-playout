using System.Globalization;
using KrystalPlayout.Data;
using KrystalPlayout.Shared;

namespace KrystalPlayout.Scheduler;

public sealed record ResolvedScheduledAction(
    ScheduleEventDto Event,
    ScheduleDto Schedule,
    MediaItemDto? Media,
    PlaylistDto? Playlist,
    bool IsOverdueWithinGrace,
    bool IsExpiredBeyondGrace);

/// <summary>
/// Deterministic Broadcast Scheduling Engine.
/// Evaluates active schedules (OneTime, Daily, Weekly, DateRangeRecurring, Commercial Breaks, Programmes, Jingles),
/// prevents duplicate execution via unique (schedule_id, scheduled_date, scheduled_time) constraints,
/// enforces grace periods, and resolves priority conflicts.
/// </summary>
public sealed class BroadcastScheduleEvaluator
{
    private readonly PlayoutRepository _repository;

    public BroadcastScheduleEvaluator(PlayoutRepository repository)
    {
        _repository = repository;
    }

    public async Task<List<ScheduleEventDto>> MaterializeDailyScheduleEventsAsync(DateTime stationLocalNow, CancellationToken ct = default)
    {
        string targetDate = stationLocalNow.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
        string dayOfWeek3 = stationLocalNow.ToString("ddd", CultureInfo.InvariantCulture); // Mon, Tue, etc.

        var schedules = await _repository.GetSchedulesAsync(ct);
        var exceptionsBySchedule = (await _repository.GetScheduleExceptionsForDateAsync(targetDate, ct))
            .GroupBy(e => e.ScheduleId, StringComparer.Ordinal)
            .ToDictionary(g => g.Key, g => g.ToList(), StringComparer.Ordinal);

        foreach (var sch in schedules)
        {
            if (!string.Equals(sch.Status, "active", StringComparison.OrdinalIgnoreCase))
                continue;

            if (string.CompareOrdinal(targetDate, sch.StartDate) < 0 || string.CompareOrdinal(targetDate, sch.EndDate) > 0)
                continue;

            if (sch.DaysOfWeek.Count > 0 && !sch.DaysOfWeek.Any(d => d.StartsWith(dayOfWeek3, StringComparison.OrdinalIgnoreCase)))
                continue;

            // Compute effective hour points for targetDate by layering per-date RTMS exceptions without mutating master schedule
            List<string> effectiveHours = new(sch.HourPoints);
            if (exceptionsBySchedule.TryGetValue(sch.Id, out var dayExceptions) && dayExceptions.Count > 0)
            {
                foreach (var ex in dayExceptions)
                {
                    if (ex.HourPointsOverride != null)
                    {
                        effectiveHours = new List<string>(ex.HourPointsOverride);
                    }
                    else
                    {
                        string exType = (ex.ExceptionType ?? string.Empty).Trim().ToLowerInvariant();
                        if (exType is "cancel" or "cancelled" or "deleted")
                        {
                            if (!string.IsNullOrWhiteSpace(ex.OriginalTime))
                            {
                                string normOrig = NormalizeTimeHhMm(ex.OriginalTime);
                                effectiveHours.RemoveAll(h => string.Equals(NormalizeTimeHhMm(h), normOrig, StringComparison.Ordinal));
                            }
                            else
                            {
                                effectiveHours.Clear();
                            }
                        }
                        else if (exType is "shift" or "moved" or "override" && !string.IsNullOrWhiteSpace(ex.NewTime))
                        {
                            if (!string.IsNullOrWhiteSpace(ex.OriginalTime))
                            {
                                string normOrig = NormalizeTimeHhMm(ex.OriginalTime);
                                effectiveHours.RemoveAll(h => string.Equals(NormalizeTimeHhMm(h), normOrig, StringComparison.Ordinal));
                            }
                            string normNew = NormalizeTimeHhMm(ex.NewTime);
                            if (TimeSpan.TryParseExact(normNew, @"hh\:mm", CultureInfo.InvariantCulture, out _) &&
                                !effectiveHours.Any(h => string.Equals(NormalizeTimeHhMm(h), normNew, StringComparison.Ordinal)))
                            {
                                effectiveHours.Add(normNew);
                            }
                        }
                    }
                }
            }

            var validTimes = new HashSet<string>(
                effectiveHours.Select(NormalizeTimeHhMm).Where(t => TimeSpan.TryParseExact(t, @"hh\:mm", CultureInfo.InvariantCulture, out _)),
                StringComparer.Ordinal);

            if (exceptionsBySchedule.ContainsKey(sch.Id))
            {
                await _repository.CancelObsoleteScheduledEventsForDateAsync(sch.Id, targetDate, validTimes, ct);
            }

            foreach (var normTime in validTimes)
            {
                if (!TimeSpan.TryParseExact(normTime, @"hh\:mm", CultureInfo.InvariantCulture, out var tod))
                    continue;

                var localDateTime = stationLocalNow.Date.Add(tod);
                var ev = new ScheduleEventDto
                {
                    Id = $"EV-{sch.Id}-{targetDate.Replace("-", "")}-{normTime.Replace(":", "")}",
                    ScheduleId = sch.Id,
                    EventName = string.IsNullOrWhiteSpace(sch.ProductName) ? sch.Name : $"{sch.Name} ({sch.ProductName})",
                    EventType = sch.ScheduleType,
                    ScheduledDate = targetDate,
                    ScheduledTime = normTime,
                    ScheduledTimestampUtc = localDateTime.ToUniversalTime(),
                    MediaId = sch.MediaId,
                    PlaylistId = sch.PlaylistId,
                    Priority = sch.Priority,
                    GracePeriodSec = sch.GracePeriodSec > 0 ? sch.GracePeriodSec : 900,
                    InterruptPolicy = sch.InterruptPolicy,
                    ExecutionStatus = PlaybackRecordStatus.Scheduled
                };

                await _repository.TryInsertOrGetScheduleEventAsync(ev, ct);
            }
        }

        return await _repository.GetScheduleEventsForDateAsync(targetDate, ct);
    }

    /// <summary>
    /// Evaluates due and overdue schedule events at the given timestamp.
    /// Marks expired events (beyond grace period) as Missed, and returns executable events ordered by Priority DESC, ScheduledTime ASC.
    /// </summary>
    public async Task<List<ResolvedScheduledAction>> EvaluateDueEventsAsync(
        DateTime stationLocalNow,
        OperatingMode currentOperatingMode,
        bool isLiveInputActive,
        CancellationToken ct = default)
    {
        var todayEvents = await MaterializeDailyScheduleEventsAsync(stationLocalNow, ct);
        var schedulesById = (await _repository.GetSchedulesAsync(ct)).ToDictionary(s => s.Id, s => s);
        var mediaById = (await _repository.GetMediaLibraryAsync(ct: ct)).ToDictionary(m => m.Id, m => m);
        var playlistsById = (await _repository.GetPlaylistsAsync(ct)).ToDictionary(p => p.Id, p => p);

        var actions = new List<ResolvedScheduledAction>();

        foreach (var ev in todayEvents)
        {
            if (ev.ExecutionStatus != PlaybackRecordStatus.Scheduled)
                continue;

            if (!schedulesById.TryGetValue(ev.ScheduleId, out var schedule))
                continue;

            if (!string.Equals(schedule.Status, "active", StringComparison.OrdinalIgnoreCase))
                continue;

            if (!TimeSpan.TryParseExact(NormalizeTimeHhMm(ev.ScheduledTime), @"hh\:mm", CultureInfo.InvariantCulture, out var tod))
                continue;

            DateTime scheduledLocal = stationLocalNow.Date.Add(tod);
            double diffSeconds = (stationLocalNow - scheduledLocal).TotalSeconds;

            // Prepare events up to 5 seconds ahead of their exact boundary or after they become due
            if (diffSeconds < -5.0)
                continue;

            int graceSec = ev.GracePeriodSec > 0 ? ev.GracePeriodSec : 900;

            if (diffSeconds > graceSec)
            {
                // Event missed its grace window! Record a MISSED playback log and update event status.
                MediaItemDto? missedMedia = ev.MediaId != null && mediaById.TryGetValue(ev.MediaId, out var mm) ? mm : null;
                var missedLog = new PlaybackLogDto
                {
                    Id = Guid.NewGuid().ToString("N"),
                    MediaId = missedMedia?.Id ?? (ev.MediaId ?? "UNASSIGNED"),
                    MediaNumber = missedMedia?.MediaNumber ?? "",
                    MediaTitle = missedMedia?.Title ?? ev.EventName,
                    MediaArtist = missedMedia?.Artist ?? schedule.ClientName,
                    MediaCategory = ev.EventType,
                    ScheduleId = schedule.Id,
                    ScheduleEventId = ev.Id,
                    RtmsScheduleId = schedule.RtmsScheduleId,
                    ClientName = schedule.ClientName,
                    ContractNumber = schedule.ContractNumber,
                    ScheduledTime = ev.ScheduledTime,
                    StartedAtUtc = DateTime.UtcNow,
                    EndedAtUtc = DateTime.UtcNow,
                    PlayedDurationMs = 0,
                    ExpectedDurationMs = missedMedia?.DurationMs ?? 30000,
                    CompletionStatus = PlaybackRecordStatus.Missed,
                    PlaybackSource = ev.EventType.Equals("Commercial", StringComparison.OrdinalIgnoreCase)
                        ? PlaybackSourceType.CommercialBreak
                        : PlaybackSourceType.ScheduledEvent,
                    OutputDevice = "NONE",
                    ErrorMessage = $"Missed scheduled window ({ev.ScheduledTime}) beyond grace period ({graceSec}s)."
                };

                await _repository.RecordPlaybackLogAsync(missedLog, enqueueRtmsSyncIfCommercial: true, ct);
                await _repository.UpdateScheduleEventStatusAsync(ev.Id, PlaybackRecordStatus.Missed, missedLog.Id, missedLog.ErrorMessage, ct);
                continue;
            }

            // Protect live studio presenter if policy dictates
            if (isLiveInputActive && ev.InterruptPolicy == ScheduleInterruptPolicy.SkipIfLivePresenterActive)
            {
                continue;
            }

            MediaItemDto? media = ev.MediaId != null && mediaById.TryGetValue(ev.MediaId, out var m) ? m : null;
            PlaylistDto? playlist = ev.PlaylistId != null && playlistsById.TryGetValue(ev.PlaylistId, out var p) ? p : null;

            // Validate media availability if this is a single-item commercial/jingle event
            if (ev.PlaylistId == null && (media == null || media.IsMissing || !File.Exists(media.FilePath)))
            {
                var failedLog = new PlaybackLogDto
                {
                    Id = Guid.NewGuid().ToString("N"),
                    MediaId = media?.Id ?? (ev.MediaId ?? "MISSING"),
                    MediaNumber = media?.MediaNumber ?? "",
                    MediaTitle = media?.Title ?? ev.EventName,
                    MediaArtist = media?.Artist ?? schedule.ClientName,
                    MediaCategory = ev.EventType,
                    ScheduleId = schedule.Id,
                    ScheduleEventId = ev.Id,
                    RtmsScheduleId = schedule.RtmsScheduleId,
                    ClientName = schedule.ClientName,
                    ContractNumber = schedule.ContractNumber,
                    ScheduledTime = ev.ScheduledTime,
                    StartedAtUtc = DateTime.UtcNow,
                    EndedAtUtc = DateTime.UtcNow,
                    PlayedDurationMs = 0,
                    ExpectedDurationMs = media?.DurationMs ?? 30000,
                    CompletionStatus = PlaybackRecordStatus.Failed,
                    PlaybackSource = PlaybackSourceType.CommercialBreak,
                    OutputDevice = "NONE",
                    ErrorMessage = $"Unavailable audio file for scheduled event '{ev.EventName}'."
                };

                await _repository.RecordPlaybackLogAsync(failedLog, enqueueRtmsSyncIfCommercial: true, ct);
                await _repository.UpdateScheduleEventStatusAsync(ev.Id, PlaybackRecordStatus.Failed, failedLog.Id, failedLog.ErrorMessage, ct);
                continue;
            }

            actions.Add(new ResolvedScheduledAction(
                ev,
                schedule,
                media,
                playlist,
                IsOverdueWithinGrace: diffSeconds > 30,
                IsExpiredBeyondGrace: false));
        }

        // Krystal RTMS Priority Order: Priority 1 = Pod Leader (Break Opener), 2..10 = Enqueued behind leader
        return actions
            .OrderBy(a => a.Event.Priority)
            .ThenBy(a => a.Event.ScheduledTime, StringComparer.Ordinal)
            .ToList();
    }

    public async Task<string?> CheckPriorityOneConflictAsync(ScheduleDto candidate, CancellationToken ct = default)
    {
        if (candidate.Priority != 1 || candidate.HourPoints.Count == 0) return null;
        var existing = await _repository.GetSchedulesAsync(ct);
        foreach (var sch in existing)
        {
            if (sch.Id == candidate.Id || !string.Equals(sch.Status, "active", StringComparison.OrdinalIgnoreCase) || sch.Priority != 1)
                continue;
            bool dateOverlap = string.CompareOrdinal(candidate.StartDate, sch.EndDate) <= 0 &&
                               string.CompareOrdinal(candidate.EndDate, sch.StartDate) >= 0;
            if (!dateOverlap) continue;
            var conflictTime = candidate.HourPoints.FirstOrDefault(hp => sch.HourPoints.Contains(hp, StringComparer.OrdinalIgnoreCase));
            if (conflictTime != null)
                return $"Priority 1 Conflict: '{sch.Name}' already holds Priority 1 (Pod Leader) at {conflictTime}. Assign Priority 2–10 to enqueue behind the leader.";
        }
        return null;
    }

    private static string NormalizeTimeHhMm(string input)
    {
        if (string.IsNullOrWhiteSpace(input)) return "00:00";
        string trimmed = input.Trim();
        if (trimmed.Length >= 5) return trimmed[..5];
        return trimmed;
    }
}

