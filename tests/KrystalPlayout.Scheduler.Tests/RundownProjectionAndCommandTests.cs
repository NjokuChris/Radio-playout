using KrystalPlayout.Core;
using KrystalPlayout.Data;
using KrystalPlayout.Scheduler;
using KrystalPlayout.Shared;
using Microsoft.Data.Sqlite;
using Xunit;

namespace KrystalPlayout.Scheduler.Tests;

public sealed class RundownProjectionAndCommandTests : IDisposable
{
    private readonly string _tempDir;
    private readonly PlayoutRepository _repo;

    public RundownProjectionAndCommandTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), $"kp_rundown_tests_{Guid.NewGuid():N}");
        Directory.CreateDirectory(_tempDir);
        _repo = new PlayoutRepository(Path.Combine(_tempDir, "rundown_test.db"));
    }

    [Fact]
    public async Task Projection_CombinesHistoryOnAirQueueFuture_WithoutDuplicates_AndPreservesVtAndRtms()
    {
        await _repo.InitializeDatabaseAsync();
        string audio1 = CreateDummyAudioFile("song1.wav");
        string audio2 = CreateDummyAudioFile("song2.wav");
        string audio3 = CreateDummyAudioFile("ad_promoted.wav");
        string audio4 = CreateDummyAudioFile("ad_future.wav");
        string audioVt = CreateDummyAudioFile("vt_take.wav");

        await _repo.UpsertMediaItemAsync(new MediaItemDto { Id = "M1", MediaNumber = "MUS-1", Title = "History Song", Artist = "Artist 1", FilePath = audio1, DurationMs = 120000 });
        await _repo.UpsertMediaItemAsync(new MediaItemDto { Id = "M2", MediaNumber = "MUS-2", Title = "On Air Song", Artist = "Artist 2", FilePath = audio2, DurationMs = 180000 });
        await _repo.UpsertMediaItemAsync(new MediaItemDto { Id = "M3", MediaNumber = "ADV-1", Title = "Promoted Ad", Artist = "Sponsor A", CategoryId = 2, FilePath = audio3, DurationMs = 30000 });
        await _repo.UpsertMediaItemAsync(new MediaItemDto { Id = "M4", MediaNumber = "ADV-2", Title = "Future Ad", Artist = "Sponsor B", CategoryId = 2, FilePath = audio4, DurationMs = 30000 });
        await _repo.UpsertMediaItemAsync(new MediaItemDto { Id = "MVT", MediaNumber = "VT-1", Title = "DJ Link", Artist = "Presenter", CategoryId = 10, FilePath = audioVt, DurationMs = 15000 });

        var utcNow = new DateTime(2026, 12, 15, 13, 0, 0, DateTimeKind.Utc);
        var clock = new StationClock("Africa/Lagos", () => utcNow); // UTC+1 -> 14:00:00 station local, 2026-12-15
        string stationDate = clock.TodayDateString;

        await _repo.UpsertScheduleAsync(new ScheduleDto
        {
            Id = "SCH-PROMOTED", RtmsScheduleId = 101, Name = "Promoted Commercial", ScheduleType = "Commercial",
            ClientName = "Sponsor A", MediaId = "M3", StartDate = stationDate, EndDate = stationDate, HourPoints = new() { "14:05" }, Priority = 1
        });
        await _repo.UpsertScheduleAsync(new ScheduleDto
        {
            Id = "SCH-FUTURE", RtmsScheduleId = 102, Name = "Future Commercial", ScheduleType = "Commercial",
            ClientName = "Sponsor B", MediaId = "M4", StartDate = stationDate, EndDate = stationDate, HourPoints = new() { "14:30" }, Priority = 2
        });

        await _repo.TryInsertOrGetScheduleEventAsync(new ScheduleEventDto
        {
            Id = "EV-PROMOTED", ScheduleId = "SCH-PROMOTED", EventName = "Promoted Commercial", EventType = "Commercial",
            ScheduledDate = stationDate, ScheduledTime = "14:05", ScheduledTimestampUtc = utcNow.AddMinutes(5), MediaId = "M3",
            ExecutionStatus = PlaybackRecordStatus.Queued, Priority = 1
        });
        await _repo.TryInsertOrGetScheduleEventAsync(new ScheduleEventDto
        {
            Id = "EV-FUTURE", ScheduleId = "SCH-FUTURE", EventName = "Future Commercial", EventType = "Commercial",
            ScheduledDate = stationDate, ScheduledTime = "14:30", ScheduledTimestampUtc = utcNow.AddMinutes(30), MediaId = "M4",
            ExecutionStatus = PlaybackRecordStatus.Scheduled, Priority = 2
        });

        // Historical track played at 12:30 UTC (13:30 station local)
        await _repo.RecordPlaybackLogAsync(new PlaybackLogDto
        {
            Id = "LOG-HIST-1", MediaId = "M1", MediaNumber = "MUS-1", MediaTitle = "History Song", MediaArtist = "Artist 1",
            StartedAtUtc = utcNow.AddMinutes(-30), EndedAtUtc = utcNow.AddMinutes(-28), PlayedDurationMs = 120000, ExpectedDurationMs = 120000,
            CompletionStatus = PlaybackRecordStatus.Completed, PlaybackSource = PlaybackSourceType.AutomatedPlaylist
        });

        var engine = new FakeAudioEngine();
        var evaluator = new BroadcastScheduleEvaluator(_repo, clock);
        using var orchestrator = new PlayoutOrchestrator(engine, _repo, evaluator, stationClock: clock);
        await orchestrator.InitializeAsync();

        await orchestrator.InsertMediaAtPositionAsync((await _repo.GetMediaByIdAsync("M2"))!, 0);
        await orchestrator.EnqueueItemInternalAsync(new QueueItemDto
        {
            Id = "Q-PROMOTED", MediaId = "M3", MediaNumber = "ADV-1", Title = "Promoted Ad", FilePath = audio3,
            DurationMs = 30000, Source = PlaybackSourceType.CommercialBreak, ScheduleId = "SCH-PROMOTED",
            ScheduleEventId = "EV-PROMOTED", RtmsScheduleId = 101, ScheduledTime = "14:05",
            LockKind = QueueLockKind.RtmsCommercialLocked, ItemOrigin = "RTMS"
        });
        await orchestrator.InsertMediaAtPositionAsync(
            (await _repo.GetMediaByIdAsync("MVT"))!, 2, PlaybackSourceType.LiveAssistManual,
            isVoiceTrack: true, linkedPrevMediaId: "M3", linkedNextMediaId: "M4");

        // Start playback of head item (M2) -> leaves Q-PROMOTED and VT in UpcomingQueue
        await orchestrator.PlayNextFromQueueAsync();
        Assert.Equal("M2", engine.CurrentItem?.MediaId);

        var rundown = await orchestrator.GetRundownSnapshotAsync();
        Assert.Equal("2026-12-15", rundown.StationDate);
        Assert.NotNull(rundown.NowPlaying);
        Assert.Equal(RundownEntryKind.OnAir, rundown.NowPlaying!.Kind);
        Assert.Equal("M2", rundown.NowPlaying.MediaId);

        // Active on-air track must NEVER appear in UpcomingQueue or Historical
        Assert.DoesNotContain(rundown.UpcomingQueue, q => q.MediaId == "M2");
        Assert.DoesNotContain(rundown.Entries, e => e.Kind == RundownEntryKind.Historical && e.EntryId == $"LOG:{engine.ActivePlaybackEventId}");

        // Historical log uses station-local HH:mm:ss (12:30 UTC == 13:30:00 in Africa/Lagos)
        var hist = Assert.Single(rundown.Entries, e => e.Kind == RundownEntryKind.Historical);
        Assert.Equal("13:30:00", hist.ActualStartedStationTime);

        // Promoted EV-PROMOTED appears ONCE (as Queued) and is NOT duplicated as ScheduledFuture
        Assert.Equal(1, rundown.Entries.Count(e => e.ScheduleEventId == "EV-PROMOTED"));
        var promotedEntry = rundown.Entries.Single(e => e.ScheduleEventId == "EV-PROMOTED");
        Assert.Equal(RundownEntryKind.Queued, promotedEntry.Kind);
        Assert.True(promotedEntry.IsRtmsLocked);
        Assert.True(promotedEntry.IsNext);

        // Voice track preserves linkage
        var vtEntry = Assert.Single(rundown.Entries, e => e.Kind == RundownEntryKind.Queued && e.IsVoiceTrack);
        Assert.Equal("M3", vtEntry.LinkedPrevMediaId);
        Assert.Equal("M4", vtEntry.LinkedNextMediaId);

        // Unpromoted EV-FUTURE appears cleanly as ScheduledFuture
        var futureEntry = Assert.Single(rundown.Entries, e => e.ScheduleEventId == "EV-FUTURE");
        Assert.Equal(RundownEntryKind.ScheduledFuture, futureEntry.Kind);
        Assert.Equal("14:30", futureEntry.ScheduledTime);
    }

    [Fact]
    public async Task Projection_MidnightStationDateTransition_UpdatesStationDateAndLogs()
    {
        await _repo.InitializeDatabaseAsync();
        string audio1 = CreateDummyAudioFile("late_show.wav");
        await _repo.UpsertMediaItemAsync(new MediaItemDto { Id = "M-LATE", Title = "Late Show", FilePath = audio1, DurationMs = 60000 });

        // UTC 22:55 on 2026-12-15 -> Africa/Lagos (UTC+1) is 23:55 on 2026-12-15
        DateTime fakeUtcNow = new DateTime(2026, 12, 15, 22, 55, 0, DateTimeKind.Utc);
        var clock = new StationClock("Africa/Lagos", () => fakeUtcNow);

        await _repo.RecordPlaybackLogAsync(new PlaybackLogDto
        {
            Id = "LOG-DAY1", MediaId = "M-LATE", MediaTitle = "Day 1 Finale",
            StartedAtUtc = new DateTime(2026, 12, 15, 22, 50, 0, DateTimeKind.Utc), // 23:50 local Day 1
            EndedAtUtc = new DateTime(2026, 12, 15, 22, 51, 0, DateTimeKind.Utc),
            PlayedDurationMs = 60000, ExpectedDurationMs = 60000, CompletionStatus = PlaybackRecordStatus.Completed
        });

        await _repo.UpsertScheduleAsync(new ScheduleDto
        {
            Id = "SCH-DAY2", Name = "Midnight Hour Ad", ScheduleType = "Commercial",
            StartDate = "2026-12-16", EndDate = "2026-12-16", HourPoints = new() { "00:05" }
        });
        await _repo.TryInsertOrGetScheduleEventAsync(new ScheduleEventDto
        {
            Id = "EV-DAY2", ScheduleId = "SCH-DAY2", EventName = "Midnight Ad", EventType = "Commercial",
            ScheduledDate = "2026-12-16", ScheduledTime = "00:05",
            ScheduledTimestampUtc = new DateTime(2026, 12, 15, 23, 5, 0, DateTimeKind.Utc),
            ExecutionStatus = PlaybackRecordStatus.Scheduled
        });

        var engine = new FakeAudioEngine();
        using var orchestrator = new PlayoutOrchestrator(engine, _repo, new BroadcastScheduleEvaluator(_repo, clock), stationClock: clock);
        await orchestrator.InitializeAsync();

        var snapDay1 = await orchestrator.GetRundownSnapshotAsync();
        Assert.Equal("2026-12-15", snapDay1.StationDate);
        Assert.Contains(snapDay1.Entries, e => e.EntryId == "LOG:LOG-DAY1");
        Assert.DoesNotContain(snapDay1.Entries, e => e.ScheduleEventId == "EV-DAY2");

        // Advance 10 minutes across midnight in station time -> 23:05 UTC == 00:05 local on 2026-12-16
        fakeUtcNow = new DateTime(2026, 12, 15, 23, 5, 0, DateTimeKind.Utc);
        var snapDay2 = await orchestrator.GetRundownSnapshotAsync();
        Assert.Equal("2026-12-16", snapDay2.StationDate);
        Assert.DoesNotContain(snapDay2.Entries, e => e.EntryId == "LOG:LOG-DAY1");
        Assert.Contains(snapDay2.Entries, e => e.ScheduleEventId == "EV-DAY2" && e.Kind == RundownEntryKind.ScheduledFuture);
    }

    [Fact]
    public async Task ConcurrencyAndAnchors_EnforcesExpectedVersionAndAnchorExistenceAndAtomicShuffle()
    {
        await _repo.InitializeDatabaseAsync();
        var tracks = new List<MediaItemDto>();
        for (int i = 1; i <= 5; i++)
        {
            string f = CreateDummyAudioFile($"t{i}.wav");
            var m = new MediaItemDto { Id = $"M-{i}", Title = $"Track {i}", FilePath = f, DurationMs = 60000 };
            tracks.Add(m);
            await _repo.UpsertMediaItemAsync(m);
        }

        var engine = new FakeAudioEngine();
        using var orchestrator = new PlayoutOrchestrator(engine, _repo, new BroadcastScheduleEvaluator(_repo));
        await orchestrator.InitializeAsync();

        // Simultaneous concurrent insertions must preserve every track and strictly increment RundownVersion
        var results = await Task.WhenAll(
            orchestrator.ExecuteRundownCommandAsync(new RundownCommandRequestDto { Command = RundownCommandType.Insert, MediaId = "M-1", PositionMode = RundownInsertPositionMode.End }),
            orchestrator.ExecuteRundownCommandAsync(new RundownCommandRequestDto { Command = RundownCommandType.Insert, MediaId = "M-2", PositionMode = RundownInsertPositionMode.End }),
            orchestrator.ExecuteRundownCommandAsync(new RundownCommandRequestDto { Command = RundownCommandType.Insert, MediaId = "M-3", PositionMode = RundownInsertPositionMode.End }));
        Assert.All(results, r => Assert.True(r.Ok));
        var versions = results.Select(r => r.Version).OrderBy(v => v).ToList();
        Assert.Equal(3, versions.Distinct().Count());

        // Add locked RTMS item at index 1 and VT item at index 3
        await orchestrator.EnqueueItemInternalAsync(new QueueItemDto
        {
            Id = "Q-RTMS-PIN", MediaId = "M-4", Title = "Pinned Ad", FilePath = tracks[3].FilePath, DurationMs = 30000,
            Source = PlaybackSourceType.CommercialBreak, RtmsScheduleId = 999, LockKind = QueueLockKind.RtmsCommercialLocked
        });
        await orchestrator.InsertMediaAtPositionAsync(tracks[4], 2, isVoiceTrack: true);

        var preSnap = await orchestrator.GetRundownSnapshotAsync();
        int rtmsIdxBefore = preSnap.UpcomingQueue.FindIndex(q => q.Id == "Q-RTMS-PIN");
        int vtIdxBefore = preSnap.UpcomingQueue.FindIndex(q => q.IsVoiceTrack);

        // Stale ExpectedRundownVersion -> HTTP 409 Conflict with current authoritative snapshot
        var staleRes = await orchestrator.ExecuteRundownCommandAsync(new RundownCommandRequestDto
        {
            Command = RundownCommandType.Move,
            TargetItemId = preSnap.UpcomingQueue[0].Id,
            PositionMode = RundownInsertPositionMode.End,
            ExpectedRundownVersion = preSnap.Version - 1
        });
        Assert.False(staleRes.Ok);
        Assert.Equal(409, staleRes.StatusCode);
        Assert.Equal(preSnap.Version, staleRes.Version);

        // Conflicting anchor item (missing anchor) -> HTTP 404 Not Found without modifying queue
        var missingAnchor = await orchestrator.ExecuteRundownCommandAsync(new RundownCommandRequestDto
        {
            Command = RundownCommandType.Move,
            TargetItemId = preSnap.UpcomingQueue[0].Id,
            AnchorItemId = "NON_EXISTENT_ANCHOR",
            PositionMode = RundownInsertPositionMode.BeforeItem
        });
        Assert.False(missingAnchor.Ok);
        Assert.Equal(404, missingAnchor.StatusCode);

        // Atomic Shuffle must keep RTMS locked commercial & VT pinned while advancing version once
        var shuffleRes = await orchestrator.ExecuteRundownCommandAsync(new RundownCommandRequestDto
        {
            Command = RundownCommandType.Shuffle,
            ExpectedRundownVersion = preSnap.Version
        });
        Assert.True(shuffleRes.Ok);
        Assert.Equal(preSnap.Version + 1, shuffleRes.Version);
        Assert.Equal(rtmsIdxBefore, shuffleRes.Snapshot!.UpcomingQueue.FindIndex(q => q.Id == "Q-RTMS-PIN"));
        Assert.Equal(vtIdxBefore, shuffleRes.Snapshot.UpcomingQueue.FindIndex(q => q.IsVoiceTrack));
    }

    [Fact]
    public async Task CommercialProtectionAndRestart_ProtectsOnAirRtmsSpot_AndContinuouslyPersistsVersionAndReload()
    {
        await _repo.InitializeDatabaseAsync();
        string fAd = CreateDummyAudioFile("active_ad.wav");
        string fSong = CreateDummyAudioFile("next_song.wav");
        await _repo.UpsertMediaItemAsync(new MediaItemDto { Id = "M-AD", Title = "Sponsored Break", CategoryId = 2, FilePath = fAd, DurationMs = 30000 });
        await _repo.UpsertMediaItemAsync(new MediaItemDto { Id = "M-SONG", Title = "Regular Song", FilePath = fSong, DurationMs = 120000 });

        var engine = new FakeAudioEngine();
        long verBeforeRestart;

        using (var orch1 = new PlayoutOrchestrator(engine, _repo, new BroadcastScheduleEvaluator(_repo)))
        {
            await orch1.InitializeAsync();
            await orch1.EnqueueItemInternalAsync(new QueueItemDto
            {
                Id = "Q-ACTIVE-AD", MediaId = "M-AD", Title = "Sponsored Break", FilePath = fAd, DurationMs = 30000,
                Source = PlaybackSourceType.CommercialBreak, RtmsScheduleId = 321, LockKind = QueueLockKind.RtmsCommercialLocked
            });
            await orch1.EnqueueMediaAsync((await _repo.GetMediaByIdAsync("M-SONG"))!);

            // Start RTMS commercial on air
            await orch1.PlayNextFromQueueAsync();
            Assert.Equal("M-AD", engine.CurrentItem?.MediaId);

            // PlayNow & Skip must be rejected while active RTMS commercial is On-Air
            var songItem = (await orch1.GetQueueSnapshotAsync()).Single(q => q.MediaId == "M-SONG");
            var playNowBlocked = await orch1.ExecuteRundownCommandAsync(new RundownCommandRequestDto
            {
                Command = RundownCommandType.PlayNow,
                TargetItemId = songItem.Id
            }, UserRole.Administrator);
            Assert.False(playNowBlocked.Ok);
            Assert.Equal(403, playNowBlocked.StatusCode);

            var skipBlocked = await orch1.ExecuteRundownCommandAsync(new RundownCommandRequestDto
            {
                Command = RundownCommandType.Skip
            }, UserRole.Administrator);
            Assert.False(skipBlocked.Ok);
            Assert.Equal(403, skipBlocked.StatusCode);

            // Stop song cleanly so it becomes LastStoppedItem
            await engine.StopAsync(0, PlaybackRecordStatus.Interrupted);
            await Task.Delay(50);

            verBeforeRestart = (await orch1.GetRundownSnapshotAsync()).Version;
        }

        // Simulate service restart with a brand new repository + orchestrator reading same SQLite database
        using var repo2 = new PlayoutRepository(Path.Combine(_tempDir, "rundown_test.db"));
        var engine2 = new FakeAudioEngine();
        using var orch2 = new PlayoutOrchestrator(engine2, repo2, new BroadcastScheduleEvaluator(repo2));
        await orch2.InitializeAsync();

        var snapAfterRestart = await orch2.GetRundownSnapshotAsync();
        Assert.Equal(verBeforeRestart, snapAfterRestart.Version);
        Assert.NotNull(snapAfterRestart.LastStoppedItem);
        Assert.Equal("M-AD", snapAfterRestart.LastStoppedItem!.MediaId);

        var reloadRes = await orch2.ExecuteRundownCommandAsync(new RundownCommandRequestDto
        {
            Command = RundownCommandType.ReloadLastStopped,
            ExpectedRundownVersion = verBeforeRestart
        });
        Assert.True(reloadRes.Ok);
        Assert.True(reloadRes.Version > verBeforeRestart);
        Assert.Equal("M-AD", reloadRes.Snapshot!.UpcomingQueue[0].MediaId);
    }

    [Fact]
    public async Task FailedDatabaseTransaction_DoesNotAdvanceVersionOrMutateQueueOrPublishRundownUpdated()
    {
        await _repo.InitializeDatabaseAsync();
        string f1 = CreateDummyAudioFile("rollback1.wav");
        string f2 = CreateDummyAudioFile("rollback2.wav");
        await _repo.UpsertMediaItemAsync(new MediaItemDto { Id = "M-R1", Title = "Rollback Track 1", FilePath = f1, DurationMs = 60000 });
        await _repo.UpsertMediaItemAsync(new MediaItemDto { Id = "M-R2", Title = "Rollback Track 2", FilePath = f2, DurationMs = 60000 });

        var engine = new FakeAudioEngine();
        using var orch = new PlayoutOrchestrator(engine, _repo, new BroadcastScheduleEvaluator(_repo));
        await orch.InitializeAsync();
        await orch.EnqueueMediaAsync((await _repo.GetMediaByIdAsync("M-R1"))!);

        var baseline = await orch.GetRundownSnapshotAsync();
        int publishedRundownCount = 0;
        int publishedQueueCount = 0;
        orch.RundownUpdated += (_, _) => publishedRundownCount++;
        orch.QueueUpdated += (_, _) => publishedQueueCount++;

        // Install SQLite BEFORE INSERT trigger forcing rollback inside transaction
        using (var conn = new SqliteConnection($"Data Source={_repo.DatabaseFilePath}"))
        {
            await conn.OpenAsync();
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = "CREATE TRIGGER fail_queue_insert BEFORE INSERT ON playback_queue BEGIN SELECT RAISE(ABORT, 'Simulated SQLite commit failure'); END;";
            await cmd.ExecuteNonQueryAsync();
        }

        await Assert.ThrowsAsync<SqliteException>(() =>
            orch.ExecuteRundownCommandAsync(new RundownCommandRequestDto
            {
                Command = RundownCommandType.Insert,
                MediaId = "M-R2",
                PositionMode = RundownInsertPositionMode.End
            }));

        Assert.Equal(0, publishedRundownCount);
        Assert.Equal(0, publishedQueueCount);
        var afterFailure = await orch.GetRundownSnapshotAsync();
        Assert.Equal(baseline.Version, afterFailure.Version);
        Assert.Single(afterFailure.UpcomingQueue);
        Assert.Equal("M-R1", afterFailure.UpcomingQueue[0].MediaId);
    }

    [Fact]
    public async Task Commands_ClearEligibleAndConcurrentMoveWithAdvance_PreserveProtectedAndSerializeCleanly()
    {
        await _repo.InitializeDatabaseAsync();
        string f1 = CreateDummyAudioFile("clr1.wav");
        string f2 = CreateDummyAudioFile("clr2.wav");
        string f3 = CreateDummyAudioFile("clr3.wav");
        string fAd = CreateDummyAudioFile("clr_ad.wav");
        await _repo.UpsertMediaItemAsync(new MediaItemDto { Id = "MC-1", Title = "Song C1", FilePath = f1, DurationMs = 60000 });
        await _repo.UpsertMediaItemAsync(new MediaItemDto { Id = "MC-2", Title = "Song C2", FilePath = f2, DurationMs = 60000 });
        await _repo.UpsertMediaItemAsync(new MediaItemDto { Id = "MC-3", Title = "Song C3", FilePath = f3, DurationMs = 60000 });
        await _repo.UpsertMediaItemAsync(new MediaItemDto { Id = "MC-AD", Title = "Protected Spot", CategoryId = 2, FilePath = fAd, DurationMs = 30000 });

        var engine = new FakeAudioEngine();
        using var orch = new PlayoutOrchestrator(engine, _repo, new BroadcastScheduleEvaluator(_repo));
        await orch.InitializeAsync();

        await orch.EnqueueMediaAsync((await _repo.GetMediaByIdAsync("MC-1"))!);
        await orch.EnqueueMediaAsync((await _repo.GetMediaByIdAsync("MC-2"))!);
        await orch.EnqueueMediaAsync((await _repo.GetMediaByIdAsync("MC-3"))!);
        await orch.EnqueueItemInternalAsync(new QueueItemDto
        {
            Id = "Q-CLR-RTMS", MediaId = "MC-AD", Title = "Protected Spot", FilePath = fAd, DurationMs = 30000,
            Source = PlaybackSourceType.CommercialBreak, RtmsScheduleId = 808, LockKind = QueueLockKind.RtmsCommercialLocked
        });
        await orch.InsertMediaAtPositionAsync((await _repo.GetMediaByIdAsync("MC-3"))!, 2, isVoiceTrack: true);

        var qInit = (await orch.GetRundownSnapshotAsync()).UpcomingQueue;
        string moveTargetId = qInit.Last(q => q.MediaId == "MC-3" && !q.IsVoiceTrack).Id;

        // Concurrent move and playback advancement serialize cleanly without exception or lost items
        await Task.WhenAll(
            orch.ExecuteRundownCommandAsync(new RundownCommandRequestDto { Command = RundownCommandType.Move, TargetItemId = moveTargetId, PositionMode = RundownInsertPositionMode.Next }),
            orch.PlayNextFromQueueAsync());

        Assert.NotNull(engine.CurrentItem);

        // ClearEligibleUpcoming removes unlocked items, preserves RTMS & Voice Track, archives displaced recoverable items
        var clearRes = await orch.ExecuteRundownCommandAsync(new RundownCommandRequestDto
        {
            Command = RundownCommandType.ClearEligibleUpcoming
        }, UserRole.PresenterDj);
        Assert.True(clearRes.Ok);
        Assert.Contains(clearRes.Snapshot!.UpcomingQueue, q => q.Id == "Q-CLR-RTMS");
        Assert.Contains(clearRes.Snapshot.UpcomingQueue, q => q.IsVoiceTrack);
        Assert.DoesNotContain(clearRes.Snapshot.UpcomingQueue, q => !q.IsProtected && !q.IsVoiceTrack);
        Assert.True(clearRes.Replacement!.ArchivedCount >= 1);
    }

    [Fact]
    public async Task M2_InsertBatch_PreservesSelectionOrderSkipsDuplicatesAndPopulatesMetadata()
    {
        await _repo.InitializeDatabaseAsync();
        string f1 = CreateDummyAudioFile("batch1.wav");
        string f2 = CreateDummyAudioFile("batch2.wav");
        string f3 = CreateDummyAudioFile("batch3.wav");

        await _repo.UpsertMediaItemAsync(new MediaItemDto { Id = "MB-1", Title = "Batch Song 1", FilePath = f1, DurationMs = 60000, EomMs = 58500, FadeInMs = 150, FadeOutMs = 1400 });
        await _repo.UpsertMediaItemAsync(new MediaItemDto { Id = "MB-2", Title = "Batch Song 2", FilePath = f2, DurationMs = 60000, EomMs = 57000, FadeInMs = 200, FadeOutMs = 1100 });
        await _repo.UpsertMediaItemAsync(new MediaItemDto { Id = "MB-3", Title = "Batch Song 3", FilePath = f3, DurationMs = 60000, EomMs = 59000 });

        var engine = new FakeAudioEngine();
        using var orch = new PlayoutOrchestrator(engine, _repo, new BroadcastScheduleEvaluator(_repo));
        await orch.InitializeAsync();

        // Pre-insert MB-2 first
        await orch.ExecuteRundownCommandAsync(new RundownCommandRequestDto { Command = RundownCommandType.Insert, MediaId = "MB-2", PositionMode = RundownInsertPositionMode.End });

        // InsertBatch with MB-3, MB-2 (dup), MB-1 in explicit order before MB-2
        var snapshot = await orch.GetRundownSnapshotAsync();
        string anchorId = snapshot.UpcomingQueue[0].Id;

        var res = await orch.ExecuteRundownCommandAsync(new RundownCommandRequestDto
        {
            Command = RundownCommandType.InsertBatch,
            MediaIds = new List<string> { "MB-3", "MB-2", "MB-1" },
            PositionMode = RundownInsertPositionMode.BeforeItem,
            AnchorItemId = anchorId,
            ExpectedRundownVersion = snapshot.Version
        });

        Assert.True(res.Ok);
        Assert.Equal(2, res.AffectedItemIds.Count);
        Assert.Contains("skipped 1 duplicate", res.Message, StringComparison.OrdinalIgnoreCase);

        var queue = res.Snapshot!.UpcomingQueue;
        Assert.Equal(new[] { "MB-3", "MB-1", "MB-2" }, queue.Select(q => q.MediaId).ToArray());
        Assert.Equal(59000, queue[0].EomMs);
        Assert.Equal(58500, queue[1].EomMs);
        Assert.Equal(150, queue[1].FadeInMs);
        Assert.Equal(1400, queue[1].FadeOutMs);
    }

    [Fact]
    public async Task M2_UpdateSegue_UpdatesOccurrenceCrossfadeWithoutMutatingLibraryMetadata()
    {
        await _repo.InitializeDatabaseAsync();
        string f1 = CreateDummyAudioFile("seg1.wav");
        await _repo.UpsertMediaItemAsync(new MediaItemDto { Id = "MS-1", Title = "Segue Song", FilePath = f1, DurationMs = 60000, OutroMs = 1200 });

        var engine = new FakeAudioEngine();
        using var orch = new PlayoutOrchestrator(engine, _repo, new BroadcastScheduleEvaluator(_repo));
        await orch.InitializeAsync();

        var ins = await orch.ExecuteRundownCommandAsync(new RundownCommandRequestDto { Command = RundownCommandType.Insert, MediaId = "MS-1", PositionMode = RundownInsertPositionMode.End });
        string targetId = ins.AffectedItemIds.Single();

        var upd = await orch.ExecuteRundownCommandAsync(new RundownCommandRequestDto
        {
            Command = RundownCommandType.UpdateSegue,
            TargetItemId = targetId,
            CrossfadeMs = 4200,
            ExpectedRundownVersion = ins.Version
        });

        Assert.True(upd.Ok);
        Assert.Equal(4200, upd.Snapshot!.UpcomingQueue.Single(q => q.Id == targetId).CrossfadeMs);

        var libraryItem = await _repo.GetMediaByIdAsync("MS-1");
        Assert.Equal(1200, libraryItem!.OutroMs);
    }

    [Fact]
    public async Task M2_LoadPlaylistAppend_DeduplicatesExistingAndHydratesMetadata()
    {
        await _repo.InitializeDatabaseAsync();
        string f1 = CreateDummyAudioFile("pl_a.wav");
        string f2 = CreateDummyAudioFile("pl_b.wav");
        await _repo.UpsertMediaItemAsync(new MediaItemDto { Id = "MPL-1", Title = "Playlist A", FilePath = f1, DurationMs = 60000, EomMs = 58000, FadeInMs = 100, FadeOutMs = 900 });
        await _repo.UpsertMediaItemAsync(new MediaItemDto { Id = "MPL-2", Title = "Playlist B", FilePath = f2, DurationMs = 60000, EomMs = 56500, FadeInMs = 250, FadeOutMs = 1500 });

        await _repo.SavePlaylistAsync(new PlaylistDto
        {
            Id = "PL-M2",
            Name = "M2 Append Show",
            Items = new List<PlaylistItemDto>
            {
                new() { Id = "PI-1", PlaylistId = "PL-M2", MediaId = "MPL-1", Position = 1, CrossfadeMs = 1500 },
                new() { Id = "PI-2", PlaylistId = "PL-M2", MediaId = "MPL-2", Position = 2, CrossfadeMs = 1500 }
            }
        });

        var engine = new FakeAudioEngine();
        using var orch = new PlayoutOrchestrator(engine, _repo, new BroadcastScheduleEvaluator(_repo));
        await orch.InitializeAsync();
        await orch.ExecuteRundownCommandAsync(new RundownCommandRequestDto { Command = RundownCommandType.Insert, MediaId = "MPL-1", PositionMode = RundownInsertPositionMode.End });

        var res = await orch.ExecuteRundownCommandAsync(new RundownCommandRequestDto
        {
            Command = RundownCommandType.LoadPlaylist,
            PlaylistId = "PL-M2",
            ReplacementPolicy = QueueReplacementPolicy.Append
        });

        Assert.True(res.Ok);
        var queue = res.Snapshot!.UpcomingQueue;
        Assert.Equal(new[] { "MPL-1", "MPL-2" }, queue.Select(q => q.MediaId).ToArray());
        Assert.Equal(56500, queue[1].EomMs);
        Assert.Equal(250, queue[1].FadeInMs);
        Assert.Equal(1500, queue[1].FadeOutMs);
        Assert.Contains("skipped 1 already queued", res.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task M2_UnrecordedVoiceTrackPlaceholder_InsertsSafelyAndSkipsUnrecordedOnPlayout()
    {
        await _repo.InitializeDatabaseAsync();
        string fMusic = CreateDummyAudioFile("after_vt.wav");
        await _repo.UpsertMediaItemAsync(new MediaItemDto { Id = "MVT-NEXT", Title = "Real Song After VT", FilePath = fMusic, DurationMs = 60000 });

        var engine = new FakeAudioEngine();
        using var orch = new PlayoutOrchestrator(engine, _repo, new BroadcastScheduleEvaluator(_repo));
        await orch.InitializeAsync();

        // Insert unrecorded VT placeholder WITHOUT supplying any MediaId
        var vtRes = await orch.ExecuteRundownCommandAsync(new RundownCommandRequestDto
        {
            Command = RundownCommandType.Insert,
            IsVoiceTrack = true,
            Source = PlaybackSourceType.LiveAssistManual,
            PositionMode = RundownInsertPositionMode.End
        });
        Assert.True(vtRes.Ok);
        var vtItem = vtRes.Snapshot!.UpcomingQueue.Single();
        Assert.True(vtItem.IsVoiceTrack);
        Assert.False(vtItem.HasSavedVoiceTrack);
        Assert.Equal(PlayoutRepository.VoiceTrackPlaceholderMediaId, vtItem.MediaId);
        Assert.DoesNotContain(await _repo.GetMediaLibraryAsync(), m => m.Id == PlayoutRepository.VoiceTrackPlaceholderMediaId);

        // Append a real song after it
        await orch.ExecuteRundownCommandAsync(new RundownCommandRequestDto
        {
            Command = RundownCommandType.Insert,
            MediaId = "MVT-NEXT",
            PositionMode = RundownInsertPositionMode.End
        });

        // Advance automation: unrecorded VT must be skipped cleanly and real song plays
        await orch.PlayNextFromQueueAsync(crossfade: false);
        Assert.NotNull(engine.CurrentItem);
        Assert.Equal("MVT-NEXT", engine.CurrentItem!.MediaId);

        var logs = await _repo.GetActivityLogsAsync(20);
        Assert.Contains(logs, l => l.Action == "VT_UNRECORDED_SKIP");
    }

    private string CreateDummyAudioFile(string name)
    {
        string path = Path.Combine(_tempDir, name);
        File.WriteAllBytes(path, new byte[] { 0x52, 0x49, 0x46, 0x46 });
        return path;
    }

    public void Dispose()
    {
        _repo.Dispose();
        try { Directory.Delete(_tempDir, recursive: true); } catch { }
    }

    private sealed class FakeAudioEngine : IAudioEngine
    {
        public PlaybackStatus Status { get; private set; } = PlaybackStatus.Stopped;
        public string ActivePlaybackEventId { get; private set; } = string.Empty;
        public QueueItemDto? CurrentItem { get; private set; }
        public long ElapsedMs => 0;
        public long RemainingMs => Status == PlaybackStatus.Playing && CurrentItem != null ? CurrentItem.DurationMs : 0;
        public long TotalDurationMs => CurrentItem?.DurationMs ?? 0;
        public double LeftPeakDb => -96;
        public double RightPeakDb => -96;
        public double MasterVolumeDb { get; set; }
        public int DefaultCrossfadeMs { get; set; }
        public bool IsLiveInputEnabled => false;
        public string ActiveOutputDeviceName => "FakeVirtualDeck";
        public bool IsUsingBackupOutput => false;
        public bool IsPflSharingMainOutputDevice => false;
        public string? PreCuedQueueItemId => null;
        public bool IsMasterLimiterEnabled { get; set; }
        public double MasterLimiterCeilingDb { get; set; } = -0.3;

        public event EventHandler<AudioPlaybackStartedEventArgs>? PlaybackStarted;
        public event EventHandler<AudioPlaybackCompletedEventArgs>? PlaybackCompleted;
        public event EventHandler<AudioPositionChangedEventArgs>? PositionChanged { add { } remove { } }
        public event EventHandler<AudioCrossfadeTriggerEventArgs>? CrossfadePointReached { add { } remove { } }
        public event EventHandler<AudioDeviceStateChangedEventArgs>? OutputDeviceStateChanged { add { } remove { } }
        public event EventHandler<SilenceDetectedEventArgs>? SilenceDetected { add { } remove { } }
        public event EventHandler? SilenceResolved { add { } remove { } }

        public Task InitializeAsync(AudioDeviceDto? primaryDevice = null, AudioDeviceDto? backupDevice = null, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public MediaFileInspectionResult InspectMediaFile(string filePath) => new(true, "WAV", 60000, 44100, 2, 1024);
        public double[] ExtractWaveformPeaks(string filePath, int bins = 240) => Array.Empty<double>();
        public Task PreCueNextItemAsync(QueueItemDto? nextItem, CancellationToken cancellationToken = default) => Task.CompletedTask;

        public Task<string> PlayItemAsync(QueueItemDto item, bool crossfadeFromActive = false, int? customCrossfadeMs = null, int? outgoingFadeOutMs = null, CancellationToken cancellationToken = default)
        {
            CurrentItem = item;
            Status = PlaybackStatus.Playing;
            ActivePlaybackEventId = Guid.NewGuid().ToString("N");
            PlaybackStarted?.Invoke(this, new AudioPlaybackStartedEventArgs(ActivePlaybackEventId, item, DateTime.UtcNow, ActiveOutputDeviceName));
            return Task.FromResult(ActivePlaybackEventId);
        }

        public Task PauseAsync(CancellationToken cancellationToken = default) { Status = PlaybackStatus.Paused; return Task.CompletedTask; }
        public Task ResumeAsync(CancellationToken cancellationToken = default) { Status = PlaybackStatus.Playing; return Task.CompletedTask; }
        public Task StopAsync(int fadeOutMs = 0, PlaybackRecordStatus reason = PlaybackRecordStatus.Interrupted, CancellationToken cancellationToken = default)
        {
            var prev = CurrentItem;
            string evId = ActivePlaybackEventId;
            Status = PlaybackStatus.Stopped;
            CurrentItem = null;
            ActivePlaybackEventId = string.Empty;
            if (prev != null)
            {
                PlaybackCompleted?.Invoke(this, new AudioPlaybackCompletedEventArgs(evId, prev, DateTime.UtcNow.AddSeconds(-5), DateTime.UtcNow, 5000, reason, ActiveOutputDeviceName));
            }
            return Task.CompletedTask;
        }

        public Task SeekAsync(long positionMs, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task<bool> TriggerCartAsync(CartWallItemDto cart, CancellationToken cancellationToken = default) => Task.FromResult(true);
        public Task StopCartAsync(string cartId, int fadeOutMs = 150, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task StopAllCartsAsync(int fadeOutMs = 200, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public IReadOnlyCollection<string> GetActiveCartIds() => Array.Empty<string>();
        public IReadOnlyList<ActiveCartPlaybackDto> GetActiveCartPlaybacks() => Array.Empty<ActiveCartPlaybackDto>();
        public Task SetLiveInputAsync(bool enabled, string? inputDeviceId = null, double duckMainDeckDb = -12.0, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task<(string SpokenPhrase, string FilePath, long DurationMs)> PlayTimeAnnouncementAsync(DateTime targetTime, TimeAnnouncerConfigDto config, CancellationToken cancellationToken = default) => Task.FromResult(("Time check", string.Empty, 1000L));
        public IReadOnlyList<string> GetAvailableVoiceNames() => Array.Empty<string>();
        public void ConfigureSilenceDetection(double thresholdDb, double timeoutSeconds, bool enabled = true) { }
        public IReadOnlyList<AudioDeviceDto> GetAvailableAudioDevices() => Array.Empty<AudioDeviceDto>();
        public Task SwitchOutputDeviceAsync(AudioDeviceDto targetDevice, bool isFailover = false, string reason = "Switch", CancellationToken cancellationToken = default) => Task.CompletedTask;
        public PrelistenStatusDto GetPrelistenStatus() => new();
        public Task StartPrelistenAsync(MediaItemDto media, long? startAtMs = null, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task PausePrelistenAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task ResumePrelistenAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task StopPrelistenAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task SeekPrelistenAsync(long positionMs, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task SetPrelistenVolumeAsync(double volumeDb, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task SwitchMonitorDeviceAsync(AudioDeviceDto monitorDevice, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public void Dispose() { }
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
}
