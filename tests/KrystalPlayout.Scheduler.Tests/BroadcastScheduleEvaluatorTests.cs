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

    public void Dispose()
    {
        _repo.Dispose();
        try { Directory.Delete(_tempDir, recursive: true); } catch { }
    }
}

