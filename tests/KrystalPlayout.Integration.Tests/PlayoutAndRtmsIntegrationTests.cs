using System.Net;
using System.Text;
using System.Text.Json;
using Xunit;
using KrystalPlayout.Audio;
using KrystalPlayout.Data;
using KrystalPlayout.RTMS;
using KrystalPlayout.Scheduler;
using KrystalPlayout.Shared;

namespace KrystalPlayout.Integration.Tests;

public sealed class PlayoutAndRtmsIntegrationTests : IDisposable
{
    private readonly string _tempDir;
    private readonly PlayoutRepository _repo;

    public PlayoutAndRtmsIntegrationTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), "KrystalPlayout_IntTests_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_tempDir);
        _repo = new PlayoutRepository(Path.Combine(_tempDir, "int_playout.db"));
    }

    [Fact]
    public async Task LiveOperationAndModeSwitching_PreservesCurrentAudioAndLogsManualActions()
    {
        await _repo.InitializeDatabaseAsync();

        string track1Path = Path.Combine(_tempDir, "music1.wav");
        string track2Path = Path.Combine(_tempDir, "music2.wav");
        string cartPath = Path.Combine(_tempDir, "cart1.wav");
        BroadcastTestSignalGenerator.GenerateWavSineFile(track1Path, 5000, 440.0);
        BroadcastTestSignalGenerator.GenerateWavSineFile(track2Path, 3000, 554.37);
        BroadcastTestSignalGenerator.GenerateWavSineFile(cartPath, 300, 880.0);

        var m1 = new MediaItemDto { Id = "M1", MediaNumber = "MUS-1", Title = "Track One", Artist = "Artist A", FilePath = track1Path, DurationMs = 5000 };
        var m2 = new MediaItemDto { Id = "M2", MediaNumber = "MUS-2", Title = "Track Two", Artist = "Artist B", FilePath = track2Path, DurationMs = 3000 };
        await _repo.UpsertMediaItemAsync(m1);
        await _repo.UpsertMediaItemAsync(m2);

        await using var engine = new NaudioBroadcastEngine { SimulationSpeedFactor = 1.0, DefaultCrossfadeMs = 0 };
        await engine.InitializeAsync(new AudioDeviceDto { DriverType = AudioDriverType.VirtualBroadcastClock });

        var evaluator = new BroadcastScheduleEvaluator(_repo);
        using var orchestrator = new PlayoutOrchestrator(engine, _repo, evaluator);
        await orchestrator.InitializeAsync();

        await orchestrator.EnqueueMediaAsync(m1);
        await orchestrator.EnqueueMediaAsync(m2);

        // Start automated playback
        await orchestrator.EnsureAutomatedPlaybackRunningAsync();
        Assert.Equal(PlaybackStatus.Playing, engine.Status);
        Assert.Equal("M1", engine.CurrentItem?.MediaId);

        // Switch to Live Assist while M1 is playing -> M1 must NOT stop!
        await orchestrator.SetOperatingModeAsync(OperatingMode.LiveAssist, "PRESENTER_1");
        Assert.Equal(OperatingMode.LiveAssist, orchestrator.OperatingMode);
        Assert.Equal(PlaybackStatus.Playing, engine.Status);
        Assert.Equal("M1", engine.CurrentItem?.MediaId);

        // Trigger a manual Cart during Live Assist
        var cart = new CartWallItemDto { Id = "C1", Label = "Live Stinger", FilePath = cartPath, FadeOutMs = 150 };
        Assert.True(await engine.TriggerCartAsync(cart));
        var activeCarts = engine.GetActiveCartPlaybacks();
        Assert.Single(activeCarts);
        Assert.Equal("C1", activeCarts[0].CartId);
        Assert.True(activeCarts[0].TotalDurationMs > 0);

        // Press active cart again -> smooth fade-out state reported by real audio engine
        await engine.StopCartAsync("C1", 150);
        var fadingCarts = engine.GetActiveCartPlaybacks();
        Assert.True(fadingCarts.Count == 0 || fadingCarts[0].IsFading);

        // Return to Automated mode -> queue remains consistent
        await orchestrator.SetOperatingModeAsync(OperatingMode.Automated, "PRESENTER_1");
        var queue = await orchestrator.GetQueueSnapshotAsync();
        Assert.Single(queue);
        Assert.Equal("M2", queue[0].MediaId);

        // Verify RTMS schedule lock protection prevents reordering a locked commercial spot
        var lockedSpot = new QueueItemDto
        {
            Id = "Q-RTMS-LOCKED",
            MediaId = "M2",
            Title = "Locked Commercial Spot",
            FilePath = track2Path,
            DurationMs = 3000,
            Source = PlaybackSourceType.CommercialBreak,
            RtmsScheduleId = 999,
            ScheduledTime = "12:00"
        };
        await orchestrator.EnqueueItemInternalAsync(lockedSpot, insertNext: true);
        var beforeReorder = await orchestrator.GetQueueSnapshotAsync();
        Assert.Equal("Q-RTMS-LOCKED", beforeReorder[0].Id);
        Assert.True(beforeReorder[0].IsRtmsLocked);

        // Attempt to move locked spot to bottom -> must be rejected by RTMS lock protection!
        await orchestrator.ReorderQueueItemAsync("Q-RTMS-LOCKED", 1);
        var afterReorder = await orchestrator.GetQueueSnapshotAsync();
        Assert.Equal("Q-RTMS-LOCKED", afterReorder[0].Id);
    }

    [Fact]
    public async Task RtmsOfflineAndOnlineRecovery_BuffersPlaybackEventsOffline_AndSyncsWithoutDuplicatesWhenRestored()
    {
        await _repo.InitializeDatabaseAsync();

        var receivedIdempotencyKeys = new HashSet<string>();
        int importPostCount = 0;
        bool simulateOffline = true;

        var handler = new MockRtmsHttpMessageHandler(req =>
        {
            if (simulateOffline)
            {
                throw new HttpRequestException("Simulated internet/network disconnection.");
            }

            if (req.RequestUri!.AbsolutePath.EndsWith("/health"))
            {
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent("{\"status\":\"ok\"}", Encoding.UTF8, "application/json")
                };
            }

            if (req.RequestUri.AbsolutePath.EndsWith("/schedules"))
            {
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent("{\"data\":[]}", Encoding.UTF8, "application/json")
                };
            }

            if (req.RequestUri.AbsolutePath.EndsWith("/transmissions/import-log"))
            {
                importPostCount++;
                if (req.Headers.TryGetValues("X-Idempotency-Key", out var vals))
                {
                    foreach (var k in vals) receivedIdempotencyKeys.Add(k);
                }
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent("{\"success\":true}", Encoding.UTF8, "application/json")
                };
            }

            return new HttpResponseMessage(HttpStatusCode.NotFound);
        });

        using var httpClient = new HttpClient(handler);
        var adapter = new RtmsIntegrationAdapter(httpClient, _repo, Path.Combine(_tempDir, "Commercials"));

        // 1. Record a verified commercial playback while offline
        var commercialLog = new PlaybackLogDto
        {
            Id = "LOG-ADV-1001",
            MediaId = "MED-ADV-1",
            MediaNumber = "ADV-1001",
            MediaTitle = "Krystal Fibre Promo 30s",
            MediaArtist = "Krystal Telecom",
            MediaCategory = "Advertisements",
            RtmsScheduleId = 77,
            ClientName = "Krystal Telecom",
            ContractNumber = "CNT-77",
            ScheduledTime = "10:00",
            StartedAtUtc = DateTime.UtcNow.AddSeconds(-30),
            EndedAtUtc = DateTime.UtcNow,
            PlayedDurationMs = 30000,
            ExpectedDurationMs = 30000,
            CompletionStatus = PlaybackRecordStatus.Completed,
            PlaybackSource = PlaybackSourceType.CommercialBreak,
            OutputDevice = "Virtual Broadcast Clock"
        };

        await _repo.RecordPlaybackLogAsync(commercialLog, enqueueRtmsSyncIfCommercial: true);

        // 2. Attempt sync while internet is disconnected -> fails gracefully, item stays in sync_queue
        var offlineSummary = await adapter.SynchronizeAsync();
        Assert.False(offlineSummary.Success);
        Assert.Equal(1, offlineSummary.PendingOutboundCount);
        Assert.Equal(0, importPostCount);

        // 3. Reset retry timer and restore connectivity
        await using (var conn = new Microsoft.Data.Sqlite.SqliteConnection($"Data Source={_repo.DatabaseFilePath}"))
        {
            await conn.OpenAsync();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "UPDATE sync_queue SET next_retry_at_utc = $now;";
            cmd.Parameters.AddWithValue("$now", DateTime.UtcNow.AddMinutes(-1).ToString("O"));
            await cmd.ExecuteNonQueryAsync();
        }

        simulateOffline = false;
        var onlineSummary1 = await adapter.SynchronizeAsync();
        Assert.True(onlineSummary1.Success);
        Assert.Equal(1, onlineSummary1.OutboundLogsSynced);
        Assert.Equal(0, onlineSummary1.PendingOutboundCount);
        Assert.Equal(1, importPostCount);
        Assert.Single(receivedIdempotencyKeys);

        // 4. Sync again -> zero duplicate records sent
        var onlineSummary2 = await adapter.SynchronizeAsync();
        Assert.Equal(0, onlineSummary2.OutboundLogsSynced);
        Assert.Equal(1, importPostCount);
    }

    [Fact]
    public async Task AdvancedPlaylistWidgetOperations_JumpMoveCopyInsertVtAndUndelete_RespectRtmsLocksAndPreservePlayback()
    {
        await _repo.InitializeDatabaseAsync();

        string wav1 = Path.Combine(_tempDir, "adv1.wav");
        string wav2 = Path.Combine(_tempDir, "adv2.wav");
        string wav3 = Path.Combine(_tempDir, "adv3.wav");
        string wavVt = Path.Combine(_tempDir, "vt1.wav");
        BroadcastTestSignalGenerator.GenerateWavSineFile(wav1, 5000, 440.0);
        BroadcastTestSignalGenerator.GenerateWavSineFile(wav2, 3000, 523.25);
        BroadcastTestSignalGenerator.GenerateWavSineFile(wav3, 3000, 659.25);
        BroadcastTestSignalGenerator.GenerateWavSineFile(wavVt, 1500, 330.0);

        var m1 = new MediaItemDto { Id = "ADV-M1", MediaNumber = "MUS-101", Title = "Song Alpha", Artist = "Band A", FilePath = wav1, DurationMs = 5000 };
        var m2 = new MediaItemDto { Id = "ADV-M2", MediaNumber = "MUS-102", Title = "Song Beta", Artist = "Band B", FilePath = wav2, DurationMs = 3000 };
        var m3 = new MediaItemDto { Id = "ADV-M3", MediaNumber = "MUS-103", Title = "Song Gamma", Artist = "Band C", FilePath = wav3, DurationMs = 3000 };
        var mVt = new MediaItemDto { Id = "ADV-VT1", MediaNumber = "VT-001", Title = "Presenter Intro VT", Artist = "DJ Chris", FilePath = wavVt, DurationMs = 1500 };

        await _repo.UpsertMediaItemAsync(m1);
        await _repo.UpsertMediaItemAsync(m2);
        await _repo.UpsertMediaItemAsync(m3);
        await _repo.UpsertMediaItemAsync(mVt);

        await using var engine = new NaudioBroadcastEngine { SimulationSpeedFactor = 1.0, DefaultCrossfadeMs = 0 };
        await engine.InitializeAsync(new AudioDeviceDto { DriverType = AudioDriverType.VirtualBroadcastClock });

        var evaluator = new BroadcastScheduleEvaluator(_repo);
        using var orchestrator = new PlayoutOrchestrator(engine, _repo, evaluator);
        await orchestrator.InitializeAsync();

        await orchestrator.EnqueueMediaAsync(m1);
        await orchestrator.EnqueueMediaAsync(m2);
        await orchestrator.EnqueueMediaAsync(m3);

        // Start playback of m1 so m2 & m3 remain queued
        await orchestrator.EnsureAutomatedPlaybackRunningAsync();
        Assert.Equal("ADV-M1", engine.CurrentItem?.MediaId);

        var q0 = await orchestrator.GetQueueSnapshotAsync();
        Assert.Equal(2, q0.Count);
        Assert.Equal("ADV-M2", q0[0].MediaId);
        Assert.Equal("ADV-M3", q0[1].MediaId);

        // 1. JUMP: Make m3 next-to-play without interrupting m1
        var (jumpOk, _) = await orchestrator.JumpQueueItemAsync(q0[1].Id, "STUDIO_OP");
        Assert.True(jumpOk);
        Assert.Equal("ADV-M1", engine.CurrentItem?.MediaId);
        var qAfterJump = await orchestrator.GetQueueSnapshotAsync();
        Assert.Equal("ADV-M3", qAfterJump[0].MediaId);

        // 2. COPY: Duplicate m3 at end -> generates unique ID and marks IsCopy = true
        var (copyOk, _) = await orchestrator.CopyQueueItemsAsync(new[] { qAfterJump[0].Id }, qAfterJump.Count, "STUDIO_OP");
        Assert.True(copyOk);
        var qAfterCopy = await orchestrator.GetQueueSnapshotAsync();
        Assert.Equal(3, qAfterCopy.Count);
        Assert.True(qAfterCopy[2].IsCopy);
        Assert.NotEqual(qAfterCopy[0].Id, qAfterCopy[2].Id);

        // 3. INSERT VT: Insert linked voice track at index 1
        var (vtOk, _) = await orchestrator.InsertMediaAtPositionAsync(
            mVt, 1, PlaybackSourceType.LiveAssistManual,
            isVoiceTrack: true, linkedPrevMediaId: "ADV-M3", linkedNextMediaId: "ADV-M2", addedBy: "STUDIO_OP");
        Assert.True(vtOk);
        var qAfterVt = await orchestrator.GetQueueSnapshotAsync();
        Assert.True(qAfterVt[1].IsVoiceTrack);
        Assert.Equal("ADV-M3", qAfterVt[1].LinkedPrevMediaId);
        Assert.Equal("ADV-M2", qAfterVt[1].LinkedNextMediaId);

        // 4. DELETE -> UNDELETE RECOVERY
        string deletedId = qAfterVt[2].Id; // m2
        await orchestrator.RemoveQueueItemAsync(deletedId, "STUDIO_OP");
        var deletedPool = await _repo.GetDeletedPlaylistItemsAsync(10);
        Assert.Single(deletedPool);
        Assert.Equal("Song Beta", deletedPool[0].Title);

        var (restoreOk, _) = await orchestrator.RestoreDeletedPlaylistItemAsync(deletedPool[0].Id, 0, "STUDIO_OP");
        Assert.True(restoreOk);
        var qAfterRestore = await orchestrator.GetQueueSnapshotAsync();
        Assert.Equal("ADV-M2", qAfterRestore[0].MediaId);
        Assert.Empty(await _repo.GetDeletedPlaylistItemsAsync(10));

        // 5. RTMS LOCK PROTECTION: Locked commercial cannot be jumped or copied
        var lockedSpot = new QueueItemDto
        {
            Id = "Q-LOCKED-ADV",
            MediaId = "ADV-M2",
            Title = "Locked Sponsor Spot",
            FilePath = wav2,
            DurationMs = 3000,
            Source = PlaybackSourceType.CommercialBreak,
            RtmsScheduleId = 555,
            ScheduledTime = "14:00"
        };
        await orchestrator.EnqueueItemInternalAsync(lockedSpot, insertNext: false);
        var (lockedJumpOk, _) = await orchestrator.JumpQueueItemAsync("Q-LOCKED-ADV", "STUDIO_OP");
        Assert.False(lockedJumpOk);
        var (lockedCopyOk, _) = await orchestrator.CopyQueueItemsAsync(new[] { "Q-LOCKED-ADV" }, 0, "STUDIO_OP");
        Assert.False(lockedCopyOk);
    }

    [Fact]
    public void AudioProductionService_NormalizesRealAudioAndDetectsCueInAndEom()
    {
        string wavPath = Path.Combine(_tempDir, "prod_test.wav");
        BroadcastTestSignalGenerator.GenerateWavSineFile(wavPath, 2000, 440.0, amplitude: 0.25f);

        using var prod = new AudioProductionService(Path.Combine(_tempDir, "Staging"));

        var norm = prod.NormalizeAudioFile(wavPath, targetPeakDb: -1.0);
        Assert.True(norm.Ok);
        Assert.True(File.Exists(norm.ProcessedFilePath));
        Assert.True(norm.AppliedGainDb > 5.0); // 0.25 amplitude (~-12 dBFS) boosted toward -1 dBFS
        Assert.NotEqual(wavPath, norm.ProcessedFilePath); // Original file preserved!

        var cue = prod.DetectCueInAndEom(norm.ProcessedFilePath, thresholdDb: -45.0);
        Assert.True(cue.Ok);
        Assert.True(cue.CueInMs >= 0);
        Assert.True(cue.EomMs > cue.CueInMs);
    }

    [Fact]
    public async Task VoiceTrackerSave_UpdatesQueuedVoiceTrackToSavedWithoutInterruptingOnAir()
    {
        await _repo.InitializeDatabaseAsync();
        string wavOnAir = Path.Combine(_tempDir, "vt_onair.wav");
        string wavNext = Path.Combine(_tempDir, "vt_next.wav");
        string wavVtPlaceholder = Path.Combine(_tempDir, "vt_placeholder.wav");
        string wavVtTake = Path.Combine(_tempDir, "vt_recorded_take.wav");
        BroadcastTestSignalGenerator.GenerateWavSineFile(wavOnAir, 5000, 440.0);
        BroadcastTestSignalGenerator.GenerateWavSineFile(wavNext, 3000, 523.25);
        BroadcastTestSignalGenerator.GenerateWavSineFile(wavVtPlaceholder, 1000, 330.0);
        BroadcastTestSignalGenerator.GenerateWavSineFile(wavVtTake, 2500, 392.0);

        var mOnAir = new MediaItemDto { Id = "VT-M1", MediaNumber = "MUS-501", Title = "On-Air Song", FilePath = wavOnAir, DurationMs = 5000 };
        var mNext = new MediaItemDto { Id = "VT-M2", MediaNumber = "MUS-502", Title = "Following Song", FilePath = wavNext, DurationMs = 3000 };
        var mPlaceholder = new MediaItemDto { Id = "VT-PH", MediaNumber = "VT-000", Title = "Unrecorded VT", FilePath = wavVtPlaceholder, DurationMs = 1000 };
        await _repo.UpsertMediaItemAsync(mOnAir);
        await _repo.UpsertMediaItemAsync(mNext);
        await _repo.UpsertMediaItemAsync(mPlaceholder);

        await using var engine = new NaudioBroadcastEngine { SimulationSpeedFactor = 1.0, DefaultCrossfadeMs = 0 };
        await engine.InitializeAsync(new AudioDeviceDto { DriverType = AudioDriverType.VirtualBroadcastClock });
        using var orchestrator = new PlayoutOrchestrator(engine, _repo, new BroadcastScheduleEvaluator(_repo));
        await orchestrator.InitializeAsync();

        await orchestrator.EnqueueMediaAsync(mOnAir);
        await orchestrator.EnsureAutomatedPlaybackRunningAsync();
        Assert.Equal("VT-M1", engine.CurrentItem?.MediaId);

        await orchestrator.EnqueueMediaAsync(mNext);
        await orchestrator.InsertMediaAtPositionAsync(mPlaceholder, 0, PlaybackSourceType.LiveAssistManual, isVoiceTrack: true, linkedPrevMediaId: "VT-M1", linkedNextMediaId: "VT-M2");

        var queueBefore = await orchestrator.GetQueueSnapshotAsync();
        var vtEntry = queueBefore.First(q => q.IsVoiceTrack);
        Assert.False(vtEntry.HasSavedVoiceTrack);

        var saveRes = await _repo.SaveVoiceTrackSessionAsync(new SaveVoiceTrackRequestDto
        {
            PlaylistEntryId = vtEntry.Id,
            Title = "Live Morning VT",
            StagingFilePath = wavVtTake,
            DurationMs = 2500,
            PreviousMediaId = "VT-M1",
            FollowingMediaId = "VT-M2"
        });
        Assert.True(saveRes.Ok);

        var (updOk, _) = await orchestrator.UpdateQueueItemVoiceTrackMediaAsync(vtEntry.Id, saveRes.SavedMedia!, saveRes.Session!);
        Assert.True(updOk);

        // On-Air playback was NEVER interrupted!
        Assert.Equal("VT-M1", engine.CurrentItem?.MediaId);
        Assert.Equal(PlaybackStatus.Playing, engine.Status);

        // Queue VT entry now marked HasSavedVoiceTrack = true and remains Queued (NOT played!)
        var queueAfter = await orchestrator.GetQueueSnapshotAsync();
        var updatedVt = queueAfter.First(q => q.Id == vtEntry.Id);
        Assert.True(updatedVt.HasSavedVoiceTrack);
        Assert.Equal(PlaybackRecordStatus.Queued, updatedVt.Status);
        Assert.Equal(2500, updatedVt.DurationMs);
        Assert.Equal("Live Morning VT", updatedVt.Title);
    }

    [Fact]
    public async Task Tier1SyncAndAudio_PreCuesNextDeck_LimitsMasterBus_AndResolvesRotatorOnAir()
    {
        await _repo.InitializeDatabaseAsync();
        string wavHot = Path.Combine(_tempDir, "tier1_hot.wav");
        string wavNext = Path.Combine(_tempDir, "tier1_next.wav");
        string wavRotMember = Path.Combine(_tempDir, "tier1_rot_member.wav");
        BroadcastTestSignalGenerator.GenerateWavSineFile(wavHot, 3000, 440.0, amplitude: 0.95f);
        BroadcastTestSignalGenerator.GenerateWavSineFile(wavNext, 3000, 523.25, amplitude: 0.5f);
        BroadcastTestSignalGenerator.GenerateWavSineFile(wavRotMember, 2500, 659.25, amplitude: 0.5f);

        var mHot = new MediaItemDto { Id = "T1-HOT", MediaNumber = "MUS-801", Title = "Hot Track", FilePath = wavHot, DurationMs = 3000 };
        var mNext = new MediaItemDto { Id = "T1-NEXT", MediaNumber = "MUS-802", Title = "Pre-Cued Next Track", FilePath = wavNext, DurationMs = 3000 };
        var mRotMember = new MediaItemDto { Id = "T1-RM1", MediaNumber = "SWP-803", Title = "Actual Sweeper Member", FilePath = wavRotMember, DurationMs = 2500 };
        var mRotator = new MediaItemDto { Id = "T1-ROT", MediaNumber = "ROT-800", Title = "Top Of Hour Rotator", AssetType = MediaAssetType.Rotator, FilePath = "rotator://T1-ROT", Format = "ROTATOR", DurationMs = 2500 };

        await _repo.UpsertMediaItemAsync(mHot);
        await _repo.UpsertMediaItemAsync(mNext);
        await _repo.UpsertMediaItemAsync(mRotMember);
        await _repo.UpsertMediaItemAsync(mRotator);
        await _repo.UpdateAudioEditorExtendedMetadataAsync(mRotator);
        await _repo.SaveRotatorMembersAsync("T1-ROT", new[] { new RotatorMemberDto { MemberMediaId = "T1-RM1", SortOrder = 0, IsEnabled = true } });

        await using var engine = new NaudioBroadcastEngine { SimulationSpeedFactor = 1.0, DefaultCrossfadeMs = 0, IsMasterLimiterEnabled = true, MasterLimiterCeilingDb = -1.0, MasterVolumeDb = 12.0 };
        await engine.InitializeAsync(new AudioDeviceDto { DriverType = AudioDriverType.VirtualBroadcastClock });
        using var orchestrator = new PlayoutOrchestrator(engine, _repo, new BroadcastScheduleEvaluator(_repo));
        await orchestrator.InitializeAsync();

        await orchestrator.EnqueueMediaAsync(mHot);
        await orchestrator.EnqueueMediaAsync(mNext);
        await orchestrator.EnqueueMediaAsync(mRotator);

        var qBefore = await orchestrator.GetQueueSnapshotAsync();
        string expectedPreCueId = qBefore[1].Id;

        await orchestrator.PlayNextFromQueueAsync();
        await Task.Delay(250);

        // 1. Broadcast True-Peak Limiter holds +12dB hot signal cleanly at <= -0.9 dBTP (never clips to 0 dBFS!)
        Assert.InRange(engine.LeftPeakDb, -2.5, -0.9);
        Assert.InRange(engine.RightPeakDb, -2.5, -0.9);

        // 2. Next queue item was pre-cued in RAM automatically
        Assert.Equal(expectedPreCueId, engine.PreCuedQueueItemId);

        // 3. RepeatTrackEnabled replays T1-HOT instead of advancing
        orchestrator.RepeatTrackEnabled = true;
        await orchestrator.PlayNextFromQueueAsync();
        Assert.Equal("T1-HOT", engine.CurrentItem?.MediaId);

        // 4. Disable repeat -> advance to T1-NEXT (consuming pre-cued deck) -> advance to T1-ROT (resolving to T1-RM1 on-air!)
        orchestrator.RepeatTrackEnabled = false;
        await orchestrator.PlayNextFromQueueAsync();
        Assert.Equal("T1-NEXT", engine.CurrentItem?.MediaId);

        await orchestrator.PlayNextFromQueueAsync();
        Assert.Equal("T1-RM1", engine.CurrentItem?.MediaId);
        Assert.Equal("Actual Sweeper Member", engine.CurrentItem?.Title);
    }

    [Fact]
    public async Task Tier2FormatClockAndNowPlaying_EnforcesArtistSeparationAndExportsRdsAtomically()
    {
        await _repo.InitializeDatabaseAsync();
        string wav1 = Path.Combine(_tempDir, "clk_a1.wav");
        string wav2 = Path.Combine(_tempDir, "clk_a2.wav");
        string wav3 = Path.Combine(_tempDir, "clk_b1.wav");
        string wav4 = Path.Combine(_tempDir, "clk_c1.wav");
        BroadcastTestSignalGenerator.GenerateWavSineFile(wav1, 180_000 / 60, 440.0);
        BroadcastTestSignalGenerator.GenerateWavSineFile(wav2, 180_000 / 60, 466.0);
        BroadcastTestSignalGenerator.GenerateWavSineFile(wav3, 180_000 / 60, 523.0);
        BroadcastTestSignalGenerator.GenerateWavSineFile(wav4, 180_000 / 60, 587.0);

        await _repo.UpsertMediaItemAsync(new MediaItemDto { Id = "CLK-M1", MediaNumber = "MUS-1", Title = "Song One", Artist = "Artist Alpha", CategoryId = 1, FilePath = wav1, DurationMs = 240_000 });
        await _repo.UpsertMediaItemAsync(new MediaItemDto { Id = "CLK-M2", MediaNumber = "MUS-2", Title = "Song Two", Artist = "Artist Alpha", CategoryId = 1, FilePath = wav2, DurationMs = 240_000 });
        await _repo.UpsertMediaItemAsync(new MediaItemDto { Id = "CLK-M3", MediaNumber = "MUS-3", Title = "Song Three", Artist = "Artist Beta", CategoryId = 1, FilePath = wav3, DurationMs = 240_000 });
        await _repo.UpsertMediaItemAsync(new MediaItemDto { Id = "CLK-M4", MediaNumber = "MUS-4", Title = "Song Four", Artist = "Artist Gamma", CategoryId = 1, FilePath = wav4, DurationMs = 240_000 });

        var clock = new FormatClockDto
        {
            Id = "CLK-TEST-1",
            Name = "Morning Drive Test Clock",
            TargetDurationMinutes = 12,
            ArtistSeparationMinutes = 60,
            TitleSeparationMinutes = 120,
            Slots = new List<FormatClockSlotDto>
            {
                new() { SlotOrder = 1, CategoryId = 1, CategoryName = "Music", SlotType = "Category", CrossfadeMs = 1500 },
                new() { SlotOrder = 2, CategoryId = 10, CategoryName = "Voice Tracks", SlotType = "VoiceTrack", CrossfadeMs = 1200 },
                new() { SlotOrder = 3, CategoryId = 1, CategoryName = "Music", SlotType = "Category", CrossfadeMs = 1500 },
                new() { SlotOrder = 4, CategoryId = 1, CategoryName = "Music", SlotType = "Category", CrossfadeMs = 1500 }
            }
        };
        await _repo.SaveFormatClockAsync(clock);

        var generator = new FormatClockGenerator(_repo);
        var genRes = await generator.GenerateHourLogAsync("CLK-TEST-1");
        Assert.True(genRes.Ok);
        Assert.True(genRes.GeneratedCount >= 4);

        // Verify no consecutive music tracks share the same artist
        var musicItems = genRes.Items.Where(i => !i.IsVoiceTrack).Take(3).ToList();
        Assert.Equal(3, musicItems.Select(m => m.Artist).Distinct(StringComparer.OrdinalIgnoreCase).Count());

        // Verify generated Voice Track slot is linked to its adjacent prev/next media
        var vtSlot = genRes.Items.First(i => i.IsVoiceTrack);
        Assert.False(string.IsNullOrWhiteSpace(vtSlot.LinkedPrevMediaId));
        Assert.False(string.IsNullOrWhiteSpace(vtSlot.LinkedNextMediaId));

        // Verify Now-Playing RDS / JSON atomic export + commercial masking
        string txtPath = Path.Combine(_tempDir, "now_playing.txt");
        string jsonPath = Path.Combine(_tempDir, "now_playing.json");
        var exporter = new NowPlayingExporter(_repo);
        await exporter.SaveConfigAsync(new NowPlayingExportConfigDto
        {
            Enabled = true,
            TextFilePath = txtPath,
            JsonFilePath = jsonPath,
            TextTemplate = "{ARTIST} - {TITLE}",
            SkipCommercials = true,
            WebhookEnabled = false
        });

        var (ok1, _) = await exporter.ExportNowPlayingAsync(musicItems[0], "Krystal 99.5 FM");
        Assert.True(ok1);
        Assert.Equal($"{musicItems[0].Artist} - {musicItems[0].Title}", await File.ReadAllTextAsync(txtPath));
        Assert.Contains(musicItems[0].Title, await File.ReadAllTextAsync(jsonPath));

        var adItem = new QueueItemDto { Title = "Sponsor Spot 30s", Artist = "Client X", CategoryName = "Advertisements", Source = PlaybackSourceType.CommercialBreak };
        var (ok2, _) = await exporter.ExportNowPlayingAsync(adItem, "Krystal 99.5 FM");
        Assert.True(ok2);
        Assert.Equal("Krystal 99.5 FM - Commercial Break", await File.ReadAllTextAsync(txtPath));
    }

    [Fact]
    public async Task Tier3Maintenance_OnlineBackupAndMediaIntegrityScanner_DetectsMissingAndRecoveredFiles()
    {
        await _repo.InitializeDatabaseAsync();
        string wavPath = Path.Combine(_tempDir, "tier3_track.wav");
        BroadcastTestSignalGenerator.GenerateWavSineFile(wavPath, 1500, 440.0);

        await _repo.UpsertMediaItemAsync(new MediaItemDto
        {
            Id = "T3-M1",
            MediaNumber = "MUS-901",
            Title = "Integrity Test Track",
            FilePath = wavPath,
            DurationMs = 1500
        });

        await using var engine = new NaudioBroadcastEngine { SimulationSpeedFactor = 1.0 };
        await engine.InitializeAsync(new AudioDeviceDto { DriverType = AudioDriverType.VirtualBroadcastClock });
        using var orchestrator = new PlayoutOrchestrator(engine, _repo, new BroadcastScheduleEvaluator(_repo));
        await orchestrator.InitializeAsync();
        var maintenance = new BroadcastMaintenanceService(_repo, orchestrator);

        // 1. Online hot backup creates a real readable SQLite backup file
        var backupStatus = await maintenance.RunOnlineBackupAsync(retainCount: 3, operatedBy: "TEST");
        Assert.True(File.Exists(backupStatus.LastBackupPath));
        Assert.True(new FileInfo(backupStatus.LastBackupPath).Length > 4096);
        Assert.True(backupStatus.RetainedBackupCount >= 1);

        // 2. Delete the audio file on disk -> Integrity Scanner detects missing and updates SQLite
        File.Delete(wavPath);
        var scanMissing = await maintenance.RunMediaIntegrityScanAsync("TEST");
        Assert.Equal(1, scanMissing.MissingAssetsCount);
        var mMissing = await _repo.GetMediaByIdAsync("T3-M1");
        Assert.True(mMissing!.IsMissing);

        // 3. Restore the file on disk -> Integrity Scanner recovers it automatically
        BroadcastTestSignalGenerator.GenerateWavSineFile(wavPath, 1500, 440.0);
        var scanRecovered = await maintenance.RunMediaIntegrityScanAsync("TEST");
        Assert.Equal(0, scanRecovered.MissingAssetsCount);
        Assert.Equal(1, scanRecovered.RecoveredAssetsCount);
        var mRecovered = await _repo.GetMediaByIdAsync("T3-M1");
        Assert.False(mRecovered!.IsMissing);
    }

    public void Dispose()
    {
        _repo.Dispose();
        try { Directory.Delete(_tempDir, recursive: true); } catch { }
    }

    private sealed class MockRtmsHttpMessageHandler : HttpMessageHandler
    {
        private readonly Func<HttpRequestMessage, HttpResponseMessage> _responder;
        public MockRtmsHttpMessageHandler(Func<HttpRequestMessage, HttpResponseMessage> responder) => _responder = responder;
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(_responder(request));
    }
}

