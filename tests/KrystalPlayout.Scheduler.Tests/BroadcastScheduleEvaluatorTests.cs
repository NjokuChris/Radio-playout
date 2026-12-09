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
            Priority = 1, Status = "active"
        };
        await _repo.UpsertScheduleAsync(leader);

        // Another Priority 1 at 10:00 must trigger RTMS Priority 1 Conflict Checkmate!
        var conflictCandidate = leader with { Id = "SCH-P1-DUP", Name = "Conflicting Leader" };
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

    public void Dispose()
    {
        _repo.Dispose();
        try { Directory.Delete(_tempDir, recursive: true); } catch { }
    }
}

