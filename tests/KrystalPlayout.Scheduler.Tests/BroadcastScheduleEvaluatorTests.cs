using Xunit;
using KrystalPlayout.Data;
using KrystalPlayout.Scheduler;
using KrystalPlayout.Shared;

namespace KrystalPlayout.Scheduler.Tests;

public sealed class BroadcastScheduleEvaluatorTests : IDisposable
{
    private readonly string _tempDir;
    private readonly PlayoutRepository _repo;
    private readonly BroadcastScheduleEvaluator _evaluator;

    public BroadcastScheduleEvaluatorTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), "KrystalPlayout_SchedTests_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_tempDir);
        _repo = new PlayoutRepository(Path.Combine(_tempDir, "sched_playout.db"));
        _evaluator = new BroadcastScheduleEvaluator(_repo);
    }

    [Fact]
    public async Task ScheduleEvaluation_PreventsDuplicateEvents_AndHandlesMissedEventsAndPriority()
    {
        await _repo.InitializeDatabaseAsync();

        string spotFile = Path.Combine(_tempDir, "spot.wav");
        await File.WriteAllBytesAsync(spotFile, new byte[128]);

        await _repo.UpsertMediaItemAsync(new MediaItemDto
        {
            Id = "MED-SPOT-1",
            MediaNumber = "ADV-500",
            Title = "Prime Bank 30s Commercial",
            Artist = "Prime Bank",
            CategoryId = (int)MediaCategoryType.Advertisements,
            FilePath = spotFile,
            DurationMs = 30000
        });

        await _repo.UpsertScheduleAsync(new ScheduleDto
        {
            Id = "SCH-PRIME-1",
            RtmsScheduleId = 500,
            Name = "Prime Bank Campaign",
            ScheduleType = "Commercial",
            ClientName = "Prime Bank",
            ProductName = "Prime Bank 30s Commercial",
            ContractNumber = "CNT-500",
            MediaId = "MED-SPOT-1",
            StartDate = "2026-11-06",
            EndDate = "2026-11-30",
            DaysOfWeek = new List<string> { "Fri" },
            HourPoints = new List<string> { "08:00", "14:00" },
            Priority = 10,
            GracePeriodSec = 600, // 10 minutes grace
            Status = "active"
        });

        var fridayMorning = new DateTime(2026, 11, 6, 8, 1, 0);

        // Materialize twice to verify duplicate prevention
        var events1 = await _evaluator.MaterializeDailyScheduleEventsAsync(fridayMorning);
        var events2 = await _evaluator.MaterializeDailyScheduleEventsAsync(fridayMorning);
        Assert.Equal(2, events1.Count);
        Assert.Equal(2, events2.Count);

        // Evaluate at 08:01 (within 10-minute grace of 08:00) -> 08:00 event should be due!
        var dueAt801 = await _evaluator.EvaluateDueEventsAsync(fridayMorning, OperatingMode.Automated, isLiveInputActive: false);
        Assert.Single(dueAt801);
        Assert.Equal("08:00", dueAt801[0].Event.ScheduledTime);

        // Mark 08:00 as Completed
        await _repo.UpdateScheduleEventStatusAsync(dueAt801[0].Event.Id, PlaybackRecordStatus.Completed);

        // Now evaluate at 14:25 (25 minutes after 14:00, exceeding the 600s grace period)
        var fridayAfternoonLate = new DateTime(2026, 11, 6, 14, 25, 0);
        var dueAt1425 = await _evaluator.EvaluateDueEventsAsync(fridayAfternoonLate, OperatingMode.Automated, isLiveInputActive: false);
        Assert.Empty(dueAt1425);

        // Verify the 14:00 event was recorded as MISSED in both schedule_events and playback_logs
        var updatedEvents = await _repo.GetScheduleEventsForDateAsync("2026-11-06");
        var ev1400 = updatedEvents.Single(e => e.ScheduledTime == "14:00");
        Assert.Equal(PlaybackRecordStatus.Missed, ev1400.ExecutionStatus);

        var logs = await _repo.GetPlaybackLogsAsync();
        Assert.Contains(logs, l => l.ScheduledTime == "14:00" && l.CompletionStatus == PlaybackRecordStatus.Missed);
    }

    [Fact]
    public async Task RtmsAdScheduling_EnforcesPriorityOneConflictAndOrdersPodLeaderFirst()
    {
        await _repo.InitializeDatabaseAsync();
        string spot1 = Path.Combine(_tempDir, "ad_leader.wav");
        string spot2 = Path.Combine(_tempDir, "ad_follow.wav");
        await File.WriteAllBytesAsync(spot1, new byte[128]);
        await File.WriteAllBytesAsync(spot2, new byte[128]);

        await _repo.UpsertMediaItemAsync(new MediaItemDto { Id = "AD-1", MediaNumber = "ADV-1", Title = "Break Opener Spot", CategoryId = 2, FilePath = spot1, DurationMs = 30000 });
        await _repo.UpsertMediaItemAsync(new MediaItemDto { Id = "AD-2", MediaNumber = "ADV-2", Title = "Second Pod Spot", CategoryId = 2, FilePath = spot2, DurationMs = 30000 });

        var leader = new ScheduleDto
        {
            Id = "SCH-P1", Name = "Pod Leader Ad", ScheduleType = "Commercial", MediaId = "AD-1",
            StartDate = "2026-12-01", EndDate = "2026-12-31", DaysOfWeek = new() { "Tue" }, HourPoints = new() { "10:00" },
            CompetitorGroup = "TELCO",
            Priority = 1, Status = "active"
        };
        await _repo.UpsertScheduleAsync(leader);

        // Another Priority 1 in the SAME CompetitorGroup at 10:00 must trigger Priority 1 Conflict Checkmate!
        var conflictCandidate = leader with { Id = "SCH-P1-DUP", Name = "Conflicting Leader", CompetitorGroup = "telco" };
        string? conflict = await _evaluator.CheckPriorityOneConflictAsync(conflictCandidate);
        Assert.NotNull(conflict);
        Assert.Contains("Priority 1 Conflict", conflict);

        // Priority 2 at 10:00 is allowed and must sort AFTER Priority 1
        var follower = new ScheduleDto
        {
            Id = "SCH-P2", Name = "Follower Ad", ScheduleType = "Commercial", MediaId = "AD-2",
            StartDate = "2026-12-01", EndDate = "2026-12-31", DaysOfWeek = new() { "Tue" }, HourPoints = new() { "10:00" },
            Priority = 2, Status = "active"
        };
        Assert.Null(await _evaluator.CheckPriorityOneConflictAsync(follower));
        await _repo.UpsertScheduleAsync(follower);

        var due = await _evaluator.EvaluateDueEventsAsync(new DateTime(2026, 12, 8, 10, 0, 5), OperatingMode.Automated, isLiveInputActive: false);
        Assert.Equal(2, due.Count);
        Assert.Equal(1, due[0].Event.Priority);
        Assert.Equal("AD-1", due[0].Media!.Id);
        Assert.Equal(2, due[1].Event.Priority);
        Assert.Equal("AD-2", due[1].Media!.Id);
    }

    [Fact]
    public async Task P05_ScheduleExceptions_CancelAndShiftPerDate_WithoutMutatingMasterSchedule_OrFabricating0800()
    {
        await _repo.InitializeDatabaseAsync();
        string spotFile = Path.Combine(_tempDir, "ex_spot.wav");
        await File.WriteAllBytesAsync(spotFile, new byte[128]);

        await _repo.UpsertMediaItemAsync(new MediaItemDto
        {
            Id = "AD-EX-1", MediaNumber = "ADV-EX", Title = "Exception Ad", Artist = "Brand",
            CategoryId = 2, CategoryName = "Advertisements", FilePath = spotFile, DurationMs = 30000
        });

        var sch = new ScheduleDto
        {
            Id = "SCH-EX-1",
            Name = "Recurring 10:00 Spot",
            ScheduleType = "Commercial",
            MediaId = "AD-EX-1",
            StartDate = "2026-12-01",
            EndDate = "2026-12-31",
            DaysOfWeek = new() { "Mon", "Tue", "Wed", "Thu", "Fri", "Sat", "Sun" },
            HourPoints = new() { "10:00" },
            Priority = 1,
            Status = "active"
        };
        await _repo.UpsertScheduleAsync(sch);

        // Today (2026-12-09) has a full cancel exception (hour_points_override = [])
        await _repo.ReplaceScheduleExceptionsAsync("SCH-EX-1", new[]
        {
            new ScheduleExceptionDto
            {
                Id = "EX-CANCEL-1",
                ScheduleId = "SCH-EX-1",
                ExceptionDate = "2026-12-09",
                ExceptionType = "cancel",
                HourPointsOverride = new List<string>()
            }
        });

        // Today must materialize 0 events (and NEVER fabricate a phantom 08:00 spot!)
        var todayEvents = await _evaluator.MaterializeDailyScheduleEventsAsync(new DateTime(2026, 12, 9, 9, 55, 0));
        Assert.Empty(todayEvents);

        // Tomorrow (2026-12-10) must STILL materialize the master schedule's normal 10:00 spot!
        var tomorrowEvents = await _evaluator.MaterializeDailyScheduleEventsAsync(new DateTime(2026, 12, 10, 9, 55, 0));
        Assert.Single(tomorrowEvents);
        Assert.Equal("10:00", tomorrowEvents[0].ScheduledTime);
    }

    [Fact]
    public async Task P21_PriorityOneRules_NonCompetingVsStrictExclusive_WeeksOfMonth_AndHourSetIntersection()
    {
        await _repo.InitializeDatabaseAsync();
        string wav = Path.Combine(_tempDir, "p21_spot.wav");
        await File.WriteAllBytesAsync(wav, new byte[128]);
        await _repo.UpsertMediaItemAsync(new MediaItemDto { Id = "AD-P21", MediaNumber = "ADV-P21", Title = "P21 Ad", CategoryId = 2, FilePath = wav, DurationMs = 30000 });

        await _repo.SetSettingAsync("PriorityOneConflictMode", "NonCompetingCategory", "TEST");

        // 1. Existing P1 with empty CompetitorGroup and ClientCategoryId = 4
        var emptyGroup1 = new ScheduleDto
        {
            Id = "P21-E1", Name = "Empty Group Brand 1", ClientName = "Client 1", ProductName = "Bread",
            MediaId = "AD-P21", StartDate = "2026-12-01", EndDate = "2026-12-31",
            DaysOfWeek = new() { "Wed" }, WeeksOfMonth = new() { "1st", "2nd" }, HourPoints = new() { "08:00", "10:00" },
            ClientCategoryId = 4, CompetitorGroup = null, Priority = 1, Status = "active"
        };
        await _repo.UpsertScheduleAsync(emptyGroup1);

        // Another P1 sharing general ClientCategoryId = 4 AND also empty CompetitorGroup -> MUST NOT conflict
        var emptyGroup2 = emptyGroup1 with { Id = "P21-E2", Name = "Empty Group Brand 2", ClientName = "Client 2", ProductName = "Soap", HourPoints = new() { "10:00", "12:00" } };
        Assert.Null(await _evaluator.CheckPriorityOneConflictAsync(emptyGroup2));
        await _repo.UpsertScheduleAsync(emptyGroup2);

        // 2. Non-competing competitor groups (TELCO vs BEVERAGE) -> ALLOWED
        var telco = new ScheduleDto
        {
            Id = "P21-TELCO", Name = "Telco 5G", ClientName = "Telco", ProductName = "5G",
            MediaId = "AD-P21", StartDate = "2026-12-01", EndDate = "2026-12-31",
            DaysOfWeek = new() { "Thu" }, WeeksOfMonth = new() { "1", "2nd" }, HourPoints = new() { "09:00", "11:00" },
            CompetitorGroup = "TELCO", Priority = 1, Status = "active"
        };
        await _repo.UpsertScheduleAsync(telco);

        var beverage = telco with { Id = "P21-BEV", Name = "Beverage Cola", CompetitorGroup = "BEVERAGE", HourPoints = new() { "11:00", "15:00" } };
        Assert.Null(await _evaluator.CheckPriorityOneConflictAsync(beverage));

        // 3. Disjoint WeeksOfMonth ([3rd, 4th] vs [1, 2nd]) -> NO conflict
        var telcoWeek3 = telco with { Id = "P21-TELCO-W3", WeeksOfMonth = new() { "3rd", "4th" }, CompetitorGroup = "telco" };
        Assert.Null(await _evaluator.CheckPriorityOneConflictAsync(telcoWeek3));

        // 4. Same CompetitorGroup intersecting only on single hour slot (11:00) -> CONFLICT
        var rivalTelco = telco with { Id = "P21-TELCO-RIVAL", CompetitorGroup = "telco", WeeksOfMonth = new() { "2", "4th" }, HourPoints = new() { "11:00", "17:00" } };
        string? groupConflict = await _evaluator.CheckPriorityOneConflictAsync(rivalTelco);
        Assert.NotNull(groupConflict);
        Assert.Contains("TELCO", groupConflict, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("11:00", groupConflict);

        // 5. StrictExclusive mode rejects intersecting Priority 1 regardless of CompetitorGroup
        await _repo.SetSettingAsync("PriorityOneConflictMode", "StrictExclusive", "TEST");
        string? strictConflict = await _evaluator.CheckPriorityOneConflictAsync(beverage);
        Assert.NotNull(strictConflict);
        Assert.Contains("StrictExclusive", strictConflict);
    }

    [Fact]
    public async Task P21_MaterializeEvents_EnforcesWeeksOfMonth_AndConvertsViaStationClock()
    {
        await _repo.InitializeDatabaseAsync();
        string wav = Path.Combine(_tempDir, "p21_tz.wav");
        await File.WriteAllBytesAsync(wav, new byte[128]);
        await _repo.UpsertMediaItemAsync(new MediaItemDto { Id = "AD-TZ", MediaNumber = "ADV-TZ", Title = "TZ Ad", CategoryId = 2, FilePath = wav, DurationMs = 30000 });

        var nyClock = new StationClock("America/New_York");
        var nyEval = new BroadcastScheduleEvaluator(_repo, nyClock);

        await _repo.UpsertScheduleAsync(new ScheduleDto
        {
            Id = "SCH-DST-WEEK2",
            Name = "Week 2 Spring Gap Spot",
            ScheduleType = "Commercial",
            MediaId = "AD-TZ",
            StartDate = "2026-03-01",
            EndDate = "2026-03-31",
            DaysOfWeek = new() { "Sun" },
            WeeksOfMonth = new() { "2nd" }, // March 8, 2026 is Sunday of Week 2; March 1 is Week 1
            HourPoints = new() { "02:30" }, // Spring-forward gap in America/New_York
            Priority = 1,
            Status = "active"
        });

        // Sunday March 1 (Week 1) must materialize 0 events
        Assert.Empty(await nyEval.MaterializeDailyScheduleEventsAsync(new DateTime(2026, 3, 1, 1, 0, 0)));

        // Sunday March 8 (Week 2) must materialize 1 event and map invalid 02:30 to 07:00 UTC without throwing
        var week2Events = await nyEval.MaterializeDailyScheduleEventsAsync(new DateTime(2026, 3, 8, 1, 0, 0));
        Assert.Single(week2Events);
        Assert.Equal(new DateTime(2026, 3, 8, 7, 0, 0, DateTimeKind.Utc), week2Events[0].ScheduledTimestampUtc);
    }

    [Fact]
    public async Task P21_WeeksOfMonth_Parity_EmptyPartialLastAndInvalidValues()
    {
        await _repo.InitializeDatabaseAsync();
        string wav = Path.Combine(_tempDir, "p21_weeks.wav");
        await File.WriteAllBytesAsync(wav, new byte[128]);
        await _repo.UpsertMediaItemAsync(new MediaItemDto { Id = "AD-W", MediaNumber = "ADV-W", Title = "Weeks Ad", CategoryId = 2, FilePath = wav, DurationMs = 30000 });
        await _repo.SetSettingAsync("PriorityOneConflictMode", "NonCompetingCategory", "TEST");

        // Partial trailing week: Feb 2026 has 28 days -> Feb 22..28 is BOTH "4th" AND "Last"
        await _repo.UpsertScheduleAsync(new ScheduleDto
        {
            Id = "SCH-LAST", Name = "Feb Last Week", ScheduleType = "Commercial", MediaId = "AD-W",
            StartDate = "2026-02-01", EndDate = "2026-02-28",
            DaysOfWeek = new() { "Wed" }, WeeksOfMonth = new() { "Last" }, HourPoints = new() { "10:00" },
            CompetitorGroup = "AUTO", Priority = 1, Status = "active"
        });

        // Invalid non-empty token must materialize ZERO events (never widen to all weeks!)
        await _repo.UpsertScheduleAsync(new ScheduleDto
        {
            Id = "SCH-INVALID-W", Name = "Invalid Week Token", ScheduleType = "Commercial", MediaId = "AD-W",
            StartDate = "2026-02-01", EndDate = "2026-02-28",
            DaysOfWeek = new() { "Wed" }, WeeksOfMonth = new() { "bogus", "99" }, HourPoints = new() { "11:00" },
            CompetitorGroup = "AUTO", Priority = 1, Status = "active"
        });

        // Empty WeeksOfMonth = matches ALL weeks
        await _repo.UpsertScheduleAsync(new ScheduleDto
        {
            Id = "SCH-EMPTY-W", Name = "All Weeks", ScheduleType = "Commercial", MediaId = "AD-W",
            StartDate = "2026-02-01", EndDate = "2026-02-28",
            DaysOfWeek = new() { "Wed" }, WeeksOfMonth = new(), HourPoints = new() { "12:00" },
            Priority = 2, Status = "active"
        });

        // Wed Feb 18 (day 18 = 3rd week): SCH-EMPTY-W matches; SCH-LAST & SCH-INVALID-W do NOT match
        var feb18 = await _evaluator.MaterializeDailyScheduleEventsAsync(new DateTime(2026, 2, 18, 9, 0, 0));
        Assert.Single(feb18);
        Assert.Equal("SCH-EMPTY-W", feb18[0].ScheduleId);

        // Wed Feb 25 (day 25 = 4th AND inside last 7 days of Feb = Last): SCH-LAST + SCH-EMPTY-W match; SCH-INVALID-W still 0
        var feb25 = await _evaluator.MaterializeDailyScheduleEventsAsync(new DateTime(2026, 2, 25, 9, 0, 0));
        Assert.Equal(2, feb25.Count);
        Assert.Contains(feb25, e => e.ScheduleId == "SCH-LAST");
        Assert.DoesNotContain(feb25, e => e.ScheduleId == "SCH-INVALID-W");

        // Conflict parity: "4th" intersects "Last" on Feb 25 -> MUST conflict!
        var feb4thCandidate = new ScheduleDto
        {
            Id = "SCH-4TH-CAND", Name = "Feb 4th Rival", ScheduleType = "Commercial", MediaId = "AD-W",
            StartDate = "2026-02-01", EndDate = "2026-02-28",
            DaysOfWeek = new() { "Wed" }, WeeksOfMonth = new() { "4th" }, HourPoints = new() { "10:00" },
            CompetitorGroup = "AUTO", Priority = 1, Status = "active"
        };
        Assert.NotNull(await _evaluator.CheckPriorityOneConflictAsync(feb4thCandidate));
    }

    [Fact]
    public async Task P21_ConcurrentTimeZoneUpdate_DuringSingleEvaluationCycle_IsAtomicAndNeverMixesZones()
    {
        await _repo.InitializeDatabaseAsync();
        string wav = Path.Combine(_tempDir, "p21_atomic.wav");
        await File.WriteAllBytesAsync(wav, new byte[128]);
        await _repo.UpsertMediaItemAsync(new MediaItemDto { Id = "AD-ATM", MediaNumber = "ADV-ATM", Title = "Atomic Ad", CategoryId = 2, FilePath = wav, DurationMs = 30000 });

        for (int s = 0; s < 15; s++)
        {
            await _repo.UpsertScheduleAsync(new ScheduleDto
            {
                Id = $"SCH-ATOMIC-{s}",
                Name = $"Atomic Spot {s}",
                ScheduleType = "Commercial",
                MediaId = "AD-ATM",
                StartDate = "2026-12-01",
                EndDate = "2026-12-31",
                DaysOfWeek = new() { "Thu" },
                HourPoints = new() { "10:00", "14:00", "18:00" },
                Priority = 2,
                Status = "active"
            });
        }

        var sharedClock = new StationClock("Africa/Lagos");
        var eval = new BroadcastScheduleEvaluator(_repo, sharedClock);
        using var stopCts = new CancellationTokenSource();

        // Concurrently mutate timezone continuously between +01:00 and -05:00 while evaluating
        var writerTask = Task.Run(() =>
        {
            int flip = 0;
            while (!stopCts.IsCancellationRequested)
            {
                sharedClock.TrySetTimeZone((flip++ % 2 == 0) ? "America/New_York" : "Africa/Lagos");
            }
        });

        try
        {
            var evalDay = new DateTime(2026, 12, 10, 9, 0, 0);
            for (int cycle = 0; cycle < 15; cycle++)
            {
                // Fresh DB or reuse unique IDs? MaterializeDailyScheduleEventsAsync uses INSERT OR IGNORE, so wipe schedule_events per pass
                await _repo.PurgeAllOperationalAndDemoRecordsAsync();
                await _repo.UpsertMediaItemAsync(new MediaItemDto { Id = "AD-ATM", MediaNumber = "ADV-ATM", Title = "Atomic Ad", CategoryId = 2, FilePath = wav, DurationMs = 30000 });
                for (int s = 0; s < 15; s++)
                {
                    await _repo.UpsertScheduleAsync(new ScheduleDto
                    {
                        Id = $"SCH-ATOMIC-{s}", Name = $"Atomic Spot {s}", ScheduleType = "Commercial", MediaId = "AD-ATM",
                        StartDate = "2026-12-01", EndDate = "2026-12-31", DaysOfWeek = new() { "Thu" },
                        HourPoints = new() { "10:00", "14:00", "18:00" }, Priority = 2, Status = "active"
                    });
                }

                var events = await eval.MaterializeDailyScheduleEventsAsync(evalDay);
                Assert.Equal(45, events.Count);

                // Every single event within this one cycle must have been converted with the EXACT SAME offset (-1h or +5h)!
                var distinctOffsets = events
                    .Select(e =>
                    {
                        var localT = evalDay.Date.Add(TimeSpan.ParseExact(e.ScheduledTime, @"hh\:mm", null));
                        return (e.ScheduledTimestampUtc - localT).TotalHours;
                    })
                    .Distinct()
                    .ToList();

                Assert.Single(distinctOffsets);
                Assert.True(distinctOffsets[0] is -1.0 or 5.0);
            }
        }
        finally
        {
            stopCts.Cancel();
            await writerTask;
        }
    }

    [Fact]
    public async Task Step1_SchedulePauseAndHourPointEdit_CancelsObsoleteScheduledEventsWithoutExceptions()
    {
        await _repo.InitializeDatabaseAsync();
        string wav = Path.Combine(_tempDir, "cancel_sched.wav");
        await File.WriteAllBytesAsync(wav, new byte[128]);
        await _repo.UpsertMediaItemAsync(new MediaItemDto { Id = "AD-ED", MediaNumber = "ADV-ED", Title = "Edited Spot", CategoryId = 2, FilePath = wav, DurationMs = 30000 });

        var sch = new ScheduleDto
        {
            Id = "SCH-ED-1", Name = "Editable Campaign", ScheduleType = "Commercial", MediaId = "AD-ED",
            StartDate = "2026-12-01", EndDate = "2026-12-31",
            DaysOfWeek = new() { "Mon" }, HourPoints = new() { "10:00", "12:00" }, Priority = 1, Status = "active"
        };
        await _repo.UpsertScheduleAsync(sch);

        var day = new DateTime(2026, 12, 14, 9, 0, 0); // Monday
        var initial = await _evaluator.MaterializeDailyScheduleEventsAsync(day);
        Assert.Equal(2, initial.Count);
        Assert.All(initial, e => Assert.Equal(PlaybackRecordStatus.Scheduled, e.ExecutionStatus));

        // Direct hour_points edit without creating any schedule_exceptions
        await _repo.UpsertScheduleAsync(sch with { HourPoints = new() { "10:00" } });
        var afterHourEdit = await _evaluator.MaterializeDailyScheduleEventsAsync(day);
        Assert.Equal(PlaybackRecordStatus.Scheduled, afterHourEdit.Single(e => e.ScheduledTime == "10:00").ExecutionStatus);
        Assert.Equal(PlaybackRecordStatus.Skipped, afterHourEdit.Single(e => e.ScheduledTime == "12:00").ExecutionStatus);

        // Pausing the schedule cancels remaining unaired Scheduled events cleanly
        await _repo.UpsertScheduleAsync(sch with { HourPoints = new() { "10:00" }, Status = "paused" });
        var afterPause = await _evaluator.MaterializeDailyScheduleEventsAsync(day);
        Assert.All(afterPause, e => Assert.Equal(PlaybackRecordStatus.Skipped, e.ExecutionStatus));

        // Re-activating re-opens the unlogged slot without duplicating schedule_events rows
        await _repo.UpsertScheduleAsync(sch with { HourPoints = new() { "10:00" }, Status = "active" });
        var afterResume = await _evaluator.MaterializeDailyScheduleEventsAsync(day);
        Assert.Equal(2, afterResume.Count);
        Assert.Equal(PlaybackRecordStatus.Scheduled, afterResume.Single(e => e.ScheduledTime == "10:00").ExecutionStatus);
    }

    public void Dispose()
    {
        _repo.Dispose();
        try { Directory.Delete(_tempDir, recursive: true); } catch { }
    }
}

