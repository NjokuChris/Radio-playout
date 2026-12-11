using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.SignalR;
using Microsoft.Extensions.DependencyInjection;
using Xunit;
using KrystalPlayout.API;
using KrystalPlayout.Audio;
using KrystalPlayout.Core;
using KrystalPlayout.Data;
using KrystalPlayout.Desktop;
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

    [Fact]
    public async Task P02_ExecuteSchedulerTick_QueuesDueCommercialPod_InExactPriorityAscOrder()
    {
        await _repo.InitializeDatabaseAsync();
        string ad1Wav = Path.Combine(_tempDir, "pod_p1.wav");
        string ad2Wav = Path.Combine(_tempDir, "pod_p2.wav");
        string ad3Wav = Path.Combine(_tempDir, "pod_p3.wav");
        string songWav = Path.Combine(_tempDir, "pod_song.wav");
        BroadcastTestSignalGenerator.GenerateWavSineFile(ad1Wav, 1000, 440);
        BroadcastTestSignalGenerator.GenerateWavSineFile(ad2Wav, 1000, 550);
        BroadcastTestSignalGenerator.GenerateWavSineFile(ad3Wav, 1000, 660);
        BroadcastTestSignalGenerator.GenerateWavSineFile(songWav, 6000, 330);

        var songMedia = new MediaItemDto { Id = "POD-SONG", MediaNumber = "MUS-1", Title = "Active Song", FilePath = songWav, DurationMs = 6000, CategoryId = 1, CategoryName = "Music" };
        await _repo.UpsertMediaItemAsync(songMedia);
        await _repo.UpsertMediaItemAsync(new MediaItemDto { Id = "POD-AD-1", MediaNumber = "ADV-1", Title = "P1 Pod Leader", FilePath = ad1Wav, DurationMs = 1000, CategoryId = 2, CategoryName = "Advertisements" });
        await _repo.UpsertMediaItemAsync(new MediaItemDto { Id = "POD-AD-2", MediaNumber = "ADV-2", Title = "P2 Second Spot", FilePath = ad2Wav, DurationMs = 1000, CategoryId = 2, CategoryName = "Advertisements" });
        await _repo.UpsertMediaItemAsync(new MediaItemDto { Id = "POD-AD-3", MediaNumber = "ADV-3", Title = "P3 Third Spot", FilePath = ad3Wav, DurationMs = 1000, CategoryId = 2, CategoryName = "Advertisements" });

        // Insert schedules intentionally out of priority order (P3, P1, P2)
        await _repo.UpsertScheduleAsync(new ScheduleDto { Id = "SCH-P3", Name = "P3", ScheduleType = "Commercial", MediaId = "POD-AD-3", StartDate = "2026-12-01", EndDate = "2026-12-31", DaysOfWeek = new() { "Wed" }, HourPoints = new() { "10:00" }, Priority = 3, InterruptPolicy = ScheduleInterruptPolicy.WaitForCurrentTrack, Status = "active" });
        await _repo.UpsertScheduleAsync(new ScheduleDto { Id = "SCH-P1", Name = "P1", ScheduleType = "Commercial", MediaId = "POD-AD-1", StartDate = "2026-12-01", EndDate = "2026-12-31", DaysOfWeek = new() { "Wed" }, HourPoints = new() { "10:00" }, Priority = 1, InterruptPolicy = ScheduleInterruptPolicy.WaitForCurrentTrack, Status = "active" });
        await _repo.UpsertScheduleAsync(new ScheduleDto { Id = "SCH-P2", Name = "P2", ScheduleType = "Commercial", MediaId = "POD-AD-2", StartDate = "2026-12-01", EndDate = "2026-12-31", DaysOfWeek = new() { "Wed" }, HourPoints = new() { "10:00" }, Priority = 2, InterruptPolicy = ScheduleInterruptPolicy.WaitForCurrentTrack, Status = "active" });

        await using var engine = new NaudioBroadcastEngine();
        await engine.InitializeAsync(new AudioDeviceDto { DriverType = AudioDriverType.VirtualBroadcastClock });
        var evaluator = new BroadcastScheduleEvaluator(_repo);
        using var orchestrator = new PlayoutOrchestrator(engine, _repo, evaluator);
        await orchestrator.InitializeAsync();
        await orchestrator.SetOperatingModeAsync(OperatingMode.Automated);

        // Start a song so the commercial pod queues at the top of the queue
        await orchestrator.EnqueueMediaAsync(songMedia);
        await orchestrator.PlayNextFromQueueAsync(crossfade: false);
        Assert.Equal(PlaybackStatus.Playing, engine.Status);

        // Fire scheduler tick at Wed 2026-12-09 10:00:02
        await orchestrator.ExecuteSchedulerTickAsync(new DateTime(2026, 12, 9, 10, 0, 2));

        var queue = await orchestrator.GetQueueSnapshotAsync();
        Assert.True(queue.Count >= 3);
        Assert.Equal("POD-AD-1", queue[0].MediaId); // Priority 1 MUST be first!
        Assert.Equal("POD-AD-2", queue[1].MediaId); // Priority 2 MUST be second!
        Assert.Equal("POD-AD-3", queue[2].MediaId); // Priority 3 MUST be third!
    }

    [Fact]
    public async Task P01_P05_RtmsAdapter_EnforcesAuthErrors_AtomicDownloads_AndHonestOutboundPayload()
    {
        await _repo.InitializeDatabaseAsync();
        // 1. Verify 401 on /schedules is surfaced as Success = false (never silently reported Online!)
        var authFailHandler = new MockRtmsHttpMessageHandler(req =>
        {
            if (req.RequestUri!.AbsolutePath.EndsWith("/health"))
                return new HttpResponseMessage(HttpStatusCode.OK);
            return new HttpResponseMessage(HttpStatusCode.Unauthorized);
        });
        var authAdapter = new RtmsIntegrationAdapter(new HttpClient(authFailHandler), _repo, _tempDir);
        var authRes = await authAdapter.SynchronizeAsync();
        Assert.False(authRes.Success);
        Assert.Contains("401", authRes.StatusMessage);

        // 2. Verify truncated download (Content-Length mismatch) is NOT cached at final path, and outbound payload sends exact status & 0s for MISSED
        string? capturedImportBody = null;
        var contractHandler = new MockRtmsHttpMessageHandler(req =>
        {
            string path = req.RequestUri!.AbsolutePath;
            if (path.EndsWith("/health"))
                return new HttpResponseMessage(HttpStatusCode.OK);
            if (path.EndsWith("/schedules"))
            {
                string json = """
                { "data": [{
                    "id": 99, "product_name": "Truncated Spot", "media_number": "ADV-99",
                    "media_id": 500, "media": { "filename": "spot_99.mp3" },
                    "start_date": "2026-12-01", "end_date": "2026-12-31",
                    "days_of_week": ["Wed"], "hour_points": ["11:00"], "priority": 1, "status": "active",
                    "exceptions": [{ "id": 7, "exception_date": "2026-12-09", "type": "cancel", "hour_points_override": [] }]
                }]}
                """;
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(json, Encoding.UTF8, "application/json") };
            }
            if (path.EndsWith("/media/500/download"))
            {
                // Return 5 bytes with a mismatched Content-Length header (simulating truncated download)
                var content = new ByteArrayContent(new byte[] { 1, 2, 3, 4, 5 });
                content.Headers.ContentLength = 5000;
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = content };
            }
            if (path.EndsWith("/transmissions/import-log"))
            {
                capturedImportBody = req.Content!.ReadAsStringAsync().GetAwaiter().GetResult();
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("{\"success\":true}", Encoding.UTF8, "application/json") };
            }
            return new HttpResponseMessage(HttpStatusCode.NotFound);
        });

        // Record a MISSED commercial log and an INTERRUPTED commercial log
        await _repo.RecordPlaybackLogAsync(new PlaybackLogDto
        {
            Id = "LOG-MISSED-99",
            MediaId = "RTMS-MED-500",
            MediaNumber = "ADV-99",
            MediaTitle = "Truncated Spot",
            MediaCategory = "Advertisements",
            RtmsScheduleId = 99,
            ScheduleEventId = "EV-99",
            ScheduledTime = "11:00",
            StartedAtUtc = DateTime.UtcNow,
            PlayedDurationMs = 0,
            CompletionStatus = PlaybackRecordStatus.Missed,
            PlaybackSource = PlaybackSourceType.CommercialBreak
        }, enqueueRtmsSyncIfCommercial: true);

        var contractAdapter = new RtmsIntegrationAdapter(new HttpClient(contractHandler), _repo, _tempDir);
        var syncRes = await contractAdapter.SynchronizeAsync();
        Assert.True(syncRes.Success);
        Assert.Equal(0, syncRes.MediaDownloaded);
        Assert.False(File.Exists(Path.Combine(_tempDir, "spot_99.mp3"))); // Truncated file MUST NOT be cached!
        Assert.NotNull(capturedImportBody);
        Assert.Contains("\"rtms_schedule_id\":99", capturedImportBody!);
        Assert.Contains("\"status\":\"MISSED\"", capturedImportBody!);
        Assert.Contains("\"duration\":0", capturedImportBody!);
        Assert.Contains("\"is_actual_playout\":false", capturedImportBody!);
    }

    [Fact]
    public async Task P06_Security_Pbkdf2Upgrade_DpapiProtection_AndApiKeyUnification()
    {
        await _repo.InitializeDatabaseAsync();
        // 1. PBKDF2 password hashing produces unique per-user salted hashes & verifies cleanly
        string h1 = PlayoutRepository.HashPassword("TestBroadcastPass!");
        string h2 = PlayoutRepository.HashPassword("TestBroadcastPass!");
        Assert.StartsWith("PBKDF2$100000$", h1);
        Assert.NotEqual(h1, h2);
        Assert.True(PlayoutRepository.VerifyPassword("TestBroadcastPass!", h1));
        Assert.False(PlayoutRepository.VerifyPassword("WrongPass!", h1));

        // 2. DPAPI encrypts sensitive settings at rest & unifies ApiKey / ApiAccessKey
        await _repo.SetSettingAsync("RtmsApiKey", "super-secret-rtms-token", "TEST");
        await _repo.SetSettingAsync("ApiKey", "studio-api-key-123", "TEST");

        Assert.Equal("super-secret-rtms-token", await _repo.GetSettingAsync("RtmsApiKey"));
        Assert.Equal("studio-api-key-123", await _repo.GetSettingAsync("ApiAccessKey"));
        Assert.Equal("studio-api-key-123", await _repo.GetSettingAsync("ApiKey"));

        // Verify raw SQLite value is NOT plaintext on Windows
        if (OperatingSystem.IsWindows())
        {
            await using var conn = new Microsoft.Data.Sqlite.SqliteConnection($"Data Source={_repo.DatabaseFilePath}");
            await conn.OpenAsync();
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = "SELECT value FROM system_settings WHERE key = 'RtmsApiKey';";
            string raw = (await cmd.ExecuteScalarAsync())?.ToString() ?? "";
            Assert.StartsWith("DPAPI:", raw);
            Assert.DoesNotContain("super-secret-rtms-token", raw);
        }

        // 3. HTTP endpoint test: /api/v1/settings redacts secrets & /auth/login Bearer session enforces server-side RBAC
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        builder.Services.AddSingleton(_repo);
        builder.Services.AddSingleton<IAudioEngine>(new NaudioBroadcastEngine());
        builder.Services.AddSingleton<IAudioProductionService>(new AudioProductionService(_tempDir));
        builder.Services.AddSingleton<BroadcastScheduleEvaluator>();
        builder.Services.AddSingleton<FormatClockGenerator>();
        builder.Services.AddSingleton<NowPlayingExporter>();
        builder.Services.AddSingleton<PlayoutOrchestrator>();
        builder.Services.AddSingleton<BroadcastMaintenanceService>();
        builder.Services.AddSingleton<SessionTokenService>();
        builder.Services.AddHttpClient<RtmsIntegrationAdapter>();
        builder.Services.AddSignalR();

        await using var app = builder.Build();
        app.MapKrystalPlayoutApi();
        await app.StartAsync();

        try
        {
            string baseAddress = app.Services.GetRequiredService<IServer>()
                .Features.Get<IServerAddressesFeature>()!
                .Addresses.First();

            using var http = new HttpClient { BaseAddress = new Uri(baseAddress) };

            // GET /api/v1/settings must redact RtmsApiKey and ApiAccessKey
            var settingsJson = await http.GetStringAsync("/api/v1/settings");
            Assert.DoesNotContain("super-secret-rtms-token", settingsJson);
            Assert.DoesNotContain("studio-api-key-123", settingsJson);
            Assert.Contains("\"_HasRtmsApiKey\":\"true\"", settingsJson);

            // Login as PresenterDj -> automatically upgrades legacy hash to PBKDF2, returns Bearer token, and blocks (403) admin endpoints
            var loginRes = await http.PostAsJsonAsync("/api/v1/auth/login", new LoginRequest("presenter", "KrystalLive!2026"));
            Assert.Equal(HttpStatusCode.OK, loginRes.StatusCode);
            using var loginDoc = JsonDocument.Parse(await loginRes.Content.ReadAsStringAsync());
            string token = loginDoc.RootElement.GetProperty("token").GetString()!;
            Assert.False(string.IsNullOrWhiteSpace(token));

            http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
            var forbiddenRes = await http.PostAsync("/api/v1/admin/clear-demo-records", null);
            Assert.Equal(HttpStatusCode.Forbidden, forbiddenRes.StatusCode);
        }
        finally
        {
            await app.StopAsync();
        }
    }

    [Fact]
    public async Task P11_StudioServiceClient_PropagatesHttpAndNonJsonErrors_ViaTypedApiResult_NeverCrashes()
    {
        var mockHandler = new MockRtmsHttpMessageHandler(req =>
        {
            string path = req.RequestUri!.AbsolutePath;
            if (path.StartsWith("/api/v1/settings", StringComparison.OrdinalIgnoreCase))
                return new HttpResponseMessage(HttpStatusCode.Unauthorized) { Content = new StringContent("Unauthorized: plain text 401") };
            if (path.Contains("/create-validated", StringComparison.OrdinalIgnoreCase))
                return new HttpResponseMessage(HttpStatusCode.Conflict) { Content = new StringContent("{\"ok\":false,\"message\":\"Priority 1 conflict at 10:00\"}", Encoding.UTF8, "application/json") };
            if (path.Contains("/materialize", StringComparison.OrdinalIgnoreCase))
                return new HttpResponseMessage(HttpStatusCode.InternalServerError) { Content = new StringContent("<html>Server Error</html>") };
            if (path.Contains("/schedules/SCH-ERR", StringComparison.OrdinalIgnoreCase))
                throw new HttpRequestException("Simulated network drop");
            return new HttpResponseMessage(HttpStatusCode.BadRequest) { Content = new StringContent("{\"ok\":false,\"message\":\"Invalid request payload\"}", Encoding.UTF8, "application/json") };
        });

        await using var client = new StudioServiceClient("http://127.0.0.1:5999", mockHandler);
        var errors = new List<string>();
        client.ApiErrorOccurred += msg => errors.Add(msg);

        // 1. Plain-text 401 must return ApiResult(Ok=false, StatusCode=401) and NOT throw JsonException
        var saveSettings = await client.SaveSystemSettingsWithResultAsync(new Dictionary<string, string> { ["StationName"] = "X" });
        Assert.False(saveSettings.Ok);
        Assert.Equal(401, saveSettings.StatusCode);
        Assert.True(saveSettings.IsUnauthorized);
        Assert.Contains("Unauthorized", saveSettings.Message);

        // 2. JSON 409 conflict must extract server conflict message
        var (schOk, schMsg) = await client.SaveValidatedScheduleAsync(new ScheduleDto { Id = "S1", Name = "P1 Spot" });
        Assert.False(schOk);
        Assert.Contains("Priority 1 conflict", schMsg);

        // 3. Non-JSON 500 HTML must fail cleanly via ApiResult<T>
        var matRes = await client.MaterializeTodayScheduleEventsWithResultAsync();
        Assert.False(matRes.Ok);
        Assert.Equal(500, matRes.StatusCode);
        Assert.Null(matRes.Data);

        // 4. HttpRequestException must fail cleanly without unhandled exception
        var delRes = await client.DeleteScheduleWithResultAsync("SCH-ERR");
        Assert.False(delRes.Ok);
        Assert.Contains("Simulated network drop", delRes.Message);

        Assert.True(errors.Count >= 4);
    }

    [Fact]
    public async Task P11_RealHttpAndSignalR_StandardizedStatusCodes_AndLiveHydration()
    {
        await _repo.InitializeDatabaseAsync();
        string wav = Path.Combine(_tempDir, "p11_spot.wav");
        BroadcastTestSignalGenerator.GenerateWavSineFile(wav, 1500, 440.0);
        await _repo.UpsertMediaItemAsync(new MediaItemDto { Id = "P11-MED-1", MediaNumber = "ADV-11", Title = "P11 Spot", CategoryId = 2, CategoryName = "Advertisements", FilePath = wav, DurationMs = 1500 });

        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        builder.Services.AddSingleton(_repo);
        builder.Services.AddSingleton<IAudioEngine>(new NaudioBroadcastEngine());
        builder.Services.AddSingleton<IAudioProductionService>(new AudioProductionService(_tempDir));
        builder.Services.AddSingleton<BroadcastScheduleEvaluator>();
        builder.Services.AddSingleton<FormatClockGenerator>();
        builder.Services.AddSingleton<NowPlayingExporter>();
        builder.Services.AddSingleton<PlayoutOrchestrator>();
        builder.Services.AddSingleton<BroadcastMaintenanceService>();
        builder.Services.AddSingleton<SessionTokenService>();
        builder.Services.AddHttpClient<RtmsIntegrationAdapter>();
        builder.Services.AddSignalR();

        await using var app = builder.Build();
        app.MapKrystalPlayoutApi();
        await app.StartAsync();

        try
        {
            string baseAddress = app.Services.GetRequiredService<IServer>()
                .Features.Get<IServerAddressesFeature>()!
                .Addresses.First();

            await using var client = new StudioServiceClient(baseAddress);
            Assert.True(await client.ConnectAsync());
            Assert.True(client.IsConnected);

            // 1. LoginWithResultAsync issues session token and authenticates client
            var login = await client.LoginWithResultAsync("admin", "KrystalAdmin!2026");
            Assert.True(login.Ok);
            Assert.False(string.IsNullOrWhiteSpace(login.Data?.Token));

            // 2. Invalid date query must return HTTP 400 BadRequest (not 500)
            using var rawHttp = new HttpClient { BaseAddress = new Uri(baseAddress) };
            var badDateRes = await rawHttp.GetAsync("/api/v1/schedules/events?date=not-a-date");
            Assert.Equal(HttpStatusCode.BadRequest, badDateRes.StatusCode);

            // 3. Priority 1 conflict must return HTTP 409 Conflict
            string todayDow = DateTime.Now.ToString("ddd", System.Globalization.CultureInfo.InvariantCulture);
            var p1First = new ScheduleDto
            {
                Id = "P11-SCH-1",
                Name = "P1 First",
                ScheduleType = "Commercial",
                MediaId = "P11-MED-1",
                StartDate = "2026-01-01",
                EndDate = "2027-12-31",
                DaysOfWeek = new() { todayDow },
                HourPoints = new() { "15:00" },
                CompetitorGroup = "TELCO",
                Priority = 1,
                Status = "active"
            };
            var firstSave = await client.SaveValidatedScheduleAsync(p1First);
            Assert.True(firstSave.Ok);

            var p1Second = p1First with { Id = "P11-SCH-2", Name = "P1 Second" };
            var conflictHttp = await rawHttp.PostAsJsonAsync("/api/v1/schedules/create-validated", p1Second);
            Assert.Equal(HttpStatusCode.Conflict, conflictHttp.StatusCode);
            var secondSave = await client.SaveValidatedScheduleAsync(p1Second);
            Assert.False(secondSave.Ok);

            // 4. Fire non-existent event must return 404; firing existing event twice must return 409 on duplicate
            var missingFire = await rawHttp.PostAsync("/api/v1/schedules/fire-event/DOES-NOT-EXIST", null);
            Assert.Equal(HttpStatusCode.NotFound, missingFire.StatusCode);

            var matRes = await client.MaterializeTodayScheduleEventsWithResultAsync();
            Assert.True(matRes.Ok);
            var targetEv = matRes.Data!.First(e => e.ScheduleId == "P11-SCH-1");
            var fire1 = await client.QueueScheduledAdEventNextAsync(targetEv.Id);
            Assert.True(fire1.Ok);

            var fireDupHttp = await rawHttp.PostAsync($"/api/v1/schedules/fire-event/{targetEv.Id}", null);
            Assert.Equal(HttpStatusCode.Conflict, fireDupHttp.StatusCode);
        }
        finally
        {
            await app.StopAsync();
        }
    }

    [Fact]
    public async Task P13_OrchestratorAndRepositoryRestart_PreservesExtendedMediaQueueVoiceTrackAndIndexes()
    {
        string dbPath = Path.Combine(_tempDir, "service_restart_p13.db");
        string wav = Path.Combine(_tempDir, "svc_track.wav");
        BroadcastTestSignalGenerator.GenerateWavSineFile(wav, 2000, 440.0);

        // Boot 1: Simulate active KrystalPlayout.Service writing extended media, VT queue metadata, and playback logs
        using (var repo1 = new PlayoutRepository(dbPath))
        {
            await repo1.InitializeDatabaseAsync();
            await repo1.UpsertMediaItemAsync(new MediaItemDto
            {
                Id = "SVC-MED-1",
                MediaNumber = "MUS-SVC-1",
                Title = "Service Persistence Anthem",
                Artist = "Krystal Choir",
                CategoryId = 1,
                FilePath = wav,
                DurationMs = 2000,
                IntroMs = 300,
                OutroMs = 500,
                EomMs = 1850,
                AssetType = MediaAssetType.StandardAudio,
                DistributionStatus = "Network Distributed"
            });

            await using var engine1 = new NaudioBroadcastEngine { SimulationSpeedFactor = 1.0 };
            await engine1.InitializeAsync(new AudioDeviceDto { DriverType = AudioDriverType.VirtualBroadcastClock });
            using var orch1 = new PlayoutOrchestrator(engine1, repo1, new BroadcastScheduleEvaluator(repo1));
            await orch1.InitializeAsync();

            await orch1.EnqueueGeneratedClockItemsAsync(new[]
            {
                new QueueItemDto
                {
                    Id = "SVC-Q-1", Position = 1, MediaId = "SVC-MED-1", Title = "Service Persistence Anthem",
                    FilePath = wav, DurationMs = 2000, EomMs = 1750, FadeInMs = 100, FadeOutMs = 400,
                    IsVoiceTrack = true, HasSavedVoiceTrack = true, VoiceTrackSessionId = "VTS-SVC-1",
                    LinkedPrevMediaId = "P-1", LinkedNextMediaId = "N-1", HasAcceptedSegueEdit = true, IsCopy = true
                }
            }, replaceExisting: true);

            // Record same event twice -> must increment play_count once only
            await repo1.RecordPlaybackLogAsync(new PlaybackLogDto
            {
                Id = "SVC-LOG-1",
                MediaId = "SVC-MED-1",
                MediaTitle = "Service Persistence Anthem",
                StartedAtUtc = DateTime.UtcNow,
                EndedAtUtc = DateTime.UtcNow.AddSeconds(2),
                CompletionStatus = PlaybackRecordStatus.Completed
            }, false);
            await repo1.RecordPlaybackLogAsync(new PlaybackLogDto
            {
                Id = "SVC-LOG-1",
                MediaId = "SVC-MED-1",
                MediaTitle = "Service Persistence Anthem",
                StartedAtUtc = DateTime.UtcNow,
                EndedAtUtc = DateTime.UtcNow.AddSeconds(2),
                CompletionStatus = PlaybackRecordStatus.Completed
            }, false);
        }

        // Boot 2: Simulate complete Windows Service restart on the same SQLite database
        using var repo2 = new PlayoutRepository(dbPath);
        await repo2.InitializeDatabaseAsync();
        await using var engine2 = new NaudioBroadcastEngine { SimulationSpeedFactor = 1.0 };
        await engine2.InitializeAsync(new AudioDeviceDto { DriverType = AudioDriverType.VirtualBroadcastClock });
        using var orch2 = new PlayoutOrchestrator(engine2, repo2, new BroadcastScheduleEvaluator(repo2));
        await orch2.InitializeAsync();

        var snapshot = await orch2.GetQueueSnapshotAsync();
        Assert.Single(snapshot);
        Assert.True(snapshot[0].IsVoiceTrack);
        Assert.True(snapshot[0].HasSavedVoiceTrack);
        Assert.Equal("VTS-SVC-1", snapshot[0].VoiceTrackSessionId);
        Assert.Equal("P-1", snapshot[0].LinkedPrevMediaId);
        Assert.Equal("N-1", snapshot[0].LinkedNextMediaId);
        Assert.True(snapshot[0].HasAcceptedSegueEdit);
        Assert.True(snapshot[0].IsCopy);
        Assert.Equal(1750, snapshot[0].EomMs);
        Assert.Equal(1, snapshot[0].PlayCount);

        var reloadedMedia = await repo2.GetMediaByIdAsync("SVC-MED-1");
        Assert.NotNull(reloadedMedia);
        Assert.Equal("Network Distributed", reloadedMedia!.DistributionStatus);
        Assert.Equal(PlayoutRepository.CurrentSchemaVersion, await repo2.GetSchemaUserVersionAsync());
    }

    [Fact]
    public async Task P12_StudioStateStore_SynchronizesLiveTelemetryQueuePflMicCartwallAndSchedules()
    {
        await _repo.InitializeDatabaseAsync();
        string wav = Path.Combine(_tempDir, "p12_store_spot.wav");
        BroadcastTestSignalGenerator.GenerateWavSineFile(wav, 3000, 440.0);
        await _repo.UpsertMediaItemAsync(new MediaItemDto
        {
            Id = "P12-MED-1",
            MediaNumber = "MUS-P12",
            Title = "P12 Store Track",
            Artist = "Krystal Ensemble",
            CategoryId = 1,
            FilePath = wav,
            DurationMs = 3000
        });

        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        builder.Services.AddSingleton(_repo);
        builder.Services.AddSingleton<IAudioEngine>(new NaudioBroadcastEngine { SimulationSpeedFactor = 1.0 });
        builder.Services.AddSingleton<IAudioProductionService>(new AudioProductionService(_tempDir));
        builder.Services.AddSingleton<BroadcastScheduleEvaluator>();
        builder.Services.AddSingleton<FormatClockGenerator>();
        builder.Services.AddSingleton<NowPlayingExporter>();
        builder.Services.AddSingleton<PlayoutOrchestrator>();
        builder.Services.AddSingleton<BroadcastMaintenanceService>();
        builder.Services.AddSingleton<SessionTokenService>();
        builder.Services.AddHttpClient<RtmsIntegrationAdapter>();
        builder.Services.AddSignalR();

        await using var app = builder.Build();
        app.MapKrystalPlayoutApi();
        await app.StartAsync();

        try
        {
            string baseAddress = app.Services.GetRequiredService<IServer>()
                .Features.Get<IServerAddressesFeature>()!
                .Addresses.First();

            var engine = app.Services.GetRequiredService<IAudioEngine>();
            await engine.InitializeAsync(new AudioDeviceDto { DriverType = AudioDriverType.VirtualBroadcastClock });
            var orchestrator = app.Services.GetRequiredService<PlayoutOrchestrator>();
            await orchestrator.InitializeAsync();
            var hub = app.Services.GetRequiredService<IHubContext<PlayoutHub>>();
            orchestrator.TelemetryUpdated += async (_, t) => { try { await hub.Clients.All.SendAsync("TelemetryUpdated", t); } catch { } };
            orchestrator.QueueUpdated += async (_, q) => { try { await hub.Clients.All.SendAsync("QueueUpdated", q); } catch { } };
            orchestrator.PlaybackLogged += async (_, l) => { try { await hub.Clients.All.SendAsync("PlaybackLogged", l); } catch { } };
            orchestrator.DomainStateChanged += async (_, d) => { try { await hub.Clients.All.SendAsync("DomainStateChanged", d); } catch { } };

            await using var client = new StudioServiceClient(baseAddress);
            using var store = new StudioStateStore(client);

            int queueEvents = 0;
            int telemetryEvents = 0;
            int pflEvents = 0;
            bool lastPreviewMode = false;
            bool lastDeleteMode = false;
            MediaItemDto? lastSelectedAsset = null;

            store.QueueChanged += _ => Interlocked.Increment(ref queueEvents);
            store.TelemetryChanged += _ => Interlocked.Increment(ref telemetryEvents);
            store.PrelistenChanged += _ => Interlocked.Increment(ref pflEvents);
            store.GlobalModesChanged += (p, d) => { lastPreviewMode = p; lastDeleteMode = d; };
            store.SelectedLibraryAssetChanged += a => lastSelectedAsset = a;

            Assert.True(await client.ConnectAsync());
            await store.RefreshAllAsync();

            Assert.True(store.IsConnected);
            Assert.Single(store.MediaLibrary, m => m.Id == "P12-MED-1");

            // Synchronized local UI state (library selection + global delete/preview modes + station identity)
            store.SetSelectedLibraryAsset(store.MediaLibrary[0]);
            Assert.Equal("P12-MED-1", lastSelectedAsset?.Id);
            store.SetGlobalModes(previewMode: true, deleteMode: false);
            Assert.True(lastPreviewMode);
            Assert.False(lastDeleteMode);
            store.SetStationName("KRYSTAL GOLD FM");
            Assert.Equal("KRYSTAL GOLD FM", store.StationName);

            // Live playback, PFL, Mic, and Queue changes propagate via SignalR -> StudioStateStore
            await client.EnqueueMediaWithResultAsync("P12-MED-1", PlaybackSourceType.LiveAssistManual, insertNext: false);
            await client.SetModeWithResultAsync(OperatingMode.LiveAssist);
            await client.SetLiveInputWithResultAsync(true);
            await client.StartPrelistenAsync("P12-MED-1");
            await client.StopPrelistenAsync();
            await client.SetLiveInputWithResultAsync(false);
            await client.TriggerRtmsSyncWithResultAsync();

            // Wait briefly for asynchronous SignalR dispatch
            for (int i = 0; i < 30 && (Volatile.Read(ref queueEvents) < 2 || Volatile.Read(ref telemetryEvents) < 2 || Volatile.Read(ref pflEvents) < 2 || store.LiveQueue.All(q => q.MediaId != "P12-MED-1")); i++)
            {
                await Task.Delay(100);
            }

            Assert.True(Volatile.Read(ref queueEvents) >= 1);
            Assert.True(Volatile.Read(ref telemetryEvents) >= 1);
            Assert.True(Volatile.Read(ref pflEvents) >= 1);
            Assert.Single(store.LiveQueue, q => q.MediaId == "P12-MED-1");
        }
        finally
        {
            await app.StopAsync();
        }
    }

    [Fact]
    public async Task P12_PreDeploy_OlderWidgetDirectMutations_AndClonedLiveSqliteCompatibility_RemainFullySynchronized()
    {
        // Clone the real studio database if present so we test real legacy schema upgrade & row preservation without modifying production files
        string prodDbPath = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData),
            "KrystalTechnologies",
            "KrystalPlayout",
            "krystal_playout.db");

        string clonedDbPath = Path.Combine(_tempDir, "cloned_studio_compat.db");
        bool usedRealProdDb = false;
        if (File.Exists(prodDbPath))
        {
            // Safe read-only SQLite online backup clone so an actively running P0 service is undisturbed
            using (var srcConn = new Microsoft.Data.Sqlite.SqliteConnection($"Data Source={prodDbPath};Mode=ReadOnly"))
            using (var dstConn = new Microsoft.Data.Sqlite.SqliteConnection($"Data Source={clonedDbPath}"))
            {
                await srcConn.OpenAsync();
                await dstConn.OpenAsync();
                srcConn.BackupDatabase(dstConn);
            }
            usedRealProdDb = true;
        }

        using var compatRepo = new PlayoutRepository(usedRealProdDb ? clonedDbPath : Path.Combine(_tempDir, "fallback_compat.db"));
        await compatRepo.InitializeDatabaseAsync();
        Assert.Equal(PlayoutRepository.CurrentSchemaVersion, await compatRepo.GetSchemaUserVersionAsync());

        string wav = Path.Combine(_tempDir, "p12_compat.wav");
        BroadcastTestSignalGenerator.GenerateWavSineFile(wav, 1200, 520.0);

        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        builder.Services.AddSingleton(compatRepo);
        builder.Services.AddSingleton<IAudioEngine>(new NaudioBroadcastEngine { SimulationSpeedFactor = 1.0 });
        builder.Services.AddSingleton<IAudioProductionService>(new AudioProductionService(_tempDir));
        builder.Services.AddSingleton<BroadcastScheduleEvaluator>();
        builder.Services.AddSingleton<FormatClockGenerator>();
        builder.Services.AddSingleton<NowPlayingExporter>();
        builder.Services.AddSingleton<PlayoutOrchestrator>();
        builder.Services.AddSingleton<BroadcastMaintenanceService>();
        builder.Services.AddSingleton<SessionTokenService>();
        builder.Services.AddHttpClient<RtmsIntegrationAdapter>();
        builder.Services.AddSignalR();

        await using var app = builder.Build();
        app.MapKrystalPlayoutApi();
        await app.StartAsync();

        try
        {
            string baseAddress = app.Services.GetRequiredService<IServer>()
                .Features.Get<IServerAddressesFeature>()!
                .Addresses.First();

            var engine = app.Services.GetRequiredService<IAudioEngine>();
            await engine.InitializeAsync(new AudioDeviceDto { DriverType = AudioDriverType.VirtualBroadcastClock });
            var orchestrator = app.Services.GetRequiredService<PlayoutOrchestrator>();
            await orchestrator.InitializeAsync();
            var hub = app.Services.GetRequiredService<IHubContext<PlayoutHub>>();
            orchestrator.TelemetryUpdated += async (_, t) => { try { await hub.Clients.All.SendAsync("TelemetryUpdated", t); } catch { } };
            orchestrator.QueueUpdated += async (_, q) => { try { await hub.Clients.All.SendAsync("QueueUpdated", q); } catch { } };
            orchestrator.PlaybackLogged += async (_, l) => { try { await hub.Clients.All.SendAsync("PlaybackLogged", l); } catch { } };
            orchestrator.DomainStateChanged += async (_, d) => { try { await hub.Clients.All.SendAsync("DomainStateChanged", d); } catch { } };

            // Simulate an older widget (e.g. BroadcastLibraryWidget / BroadcastPlaylistWidget / BroadcastCartwallWidget) calling StudioServiceClient directly
            await using var olderWidgetClient = new StudioServiceClient(baseAddress);
            await using var stateStoreClient = new StudioServiceClient(baseAddress);
            using var store = new StudioStateStore(stateStoreClient);

            int mediaChanges = 0;
            int playlistChanges = 0;
            int cartwallSignals = 0;
            store.MediaLibraryChanged += _ => Interlocked.Increment(ref mediaChanges);
            store.PlaylistsChanged += _ => Interlocked.Increment(ref playlistChanges);
            store.DomainStateChanged += d =>
            {
                if (string.Equals(d.Domain, "cartwall", StringComparison.OrdinalIgnoreCase))
                    Interlocked.Increment(ref cartwallSignals);
            };

            Assert.True(await stateStoreClient.ConnectAsync());
            await store.RefreshAllAsync();
            int baselineMediaCount = store.MediaLibrary.Count;

            // Older widget imports media & performs quick-edit directly through _client
            var imported = await olderWidgetClient.ImportMediaFileAsync(new MediaItemDto
            {
                Id = "P12-COMPAT-MED",
                MediaNumber = "CMP-901",
                Title = "Compat Old Title",
                Artist = "Studio Tester",
                CategoryId = 1,
                FilePath = wav,
                DurationMs = 1200
            });
            Assert.NotNull(imported);
            var (qeOk, _) = await olderWidgetClient.SaveQuickEditAsync("P12-COMPAT-MED", 100, 1100, 50, 50, "OLD_WIDGET");
            Assert.True(qeOk);

            // Older widget saves a playlist & cartwall button directly through _client
            await olderWidgetClient.SavePlaylistAsync(new PlaylistDto
            {
                Id = "P12-COMPAT-PL",
                Name = "Compat Playlist",
                Items = new List<PlaylistItemDto> { new() { MediaId = "P12-COMPAT-MED", Position = 0 } }
            });
            await olderWidgetClient.SaveCartAsync(new CartWallItemDto
            {
                Id = "P12-COMPAT-CART-1",
                BankNumber = 1,
                SlotIndex = 0,
                Label = "Compat Jingle",
                MediaId = "P12-COMPAT-MED",
                FilePath = wav,
                DurationMs = 1200
            });

            // StudioStateStore must automatically synchronize without stale state
            for (int i = 0; i < 40 && (Volatile.Read(ref cartwallSignals) < 1 || !store.MediaLibrary.Any(m => m.Id == "P12-COMPAT-MED" && m.CueInMs == 100) || !store.StudioPlaylists.Any(p => p.Id == "P12-COMPAT-PL")); i++)
                await Task.Delay(100);

            Assert.True(Volatile.Read(ref mediaChanges) >= 2);
            Assert.True(Volatile.Read(ref playlistChanges) >= 1);
            Assert.True(Volatile.Read(ref cartwallSignals) >= 1);
            Assert.Equal(baselineMediaCount + 1, store.MediaLibrary.Count);
            Assert.Contains(store.MediaLibrary, m => m.Id == "P12-COMPAT-MED" && m.CueInMs == 100 && m.CueOutMs == 1100);
            Assert.Contains(store.StudioPlaylists, p => p.Id == "P12-COMPAT-PL");
        }
        finally
        {
            await app.StopAsync();
        }
    }

    [Fact]
    public async Task P21_RtmsTimezoneSync_AndPriorityOneConflictRules_PreserveLocalTimezoneAcrossOutages()
    {
        await _repo.InitializeDatabaseAsync();
        Assert.Equal(4, await _repo.GetSchemaUserVersionAsync());

        string wav = Path.Combine(_tempDir, "p21_rtms.wav");
        BroadcastTestSignalGenerator.GenerateWavSineFile(wav, 1500, 440.0);
        await _repo.UpsertMediaItemAsync(new MediaItemDto { Id = "MED-P21-LOG", MediaNumber = "ADV-21", Title = "NY Spot", CategoryId = 2, FilePath = wav, DurationMs = 1500 });

        string currentRtmsTimezone = "America/New_York";
        bool failStationSettings = false;
        string? capturedDatePayload = null;
        string? capturedStationTzPayload = null;
        string? capturedAirTimePayload = null;
        string? capturedLocalDatePayload = null;
        string? capturedLocalTimePayload = null;
        string? capturedLocalDateTimePayload = null;

        var mockHandler = new MockRtmsHttpMessageHandler(req =>
        {
            string path = req.RequestUri!.AbsolutePath;
            if (path.EndsWith("/api/health", StringComparison.OrdinalIgnoreCase))
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("{\"status\":\"ok\"}", Encoding.UTF8, "application/json") };

            if (path.EndsWith("/api/station-settings", StringComparison.OrdinalIgnoreCase))
            {
                if (failStationSettings)
                    return new HttpResponseMessage(HttpStatusCode.ServiceUnavailable);
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(
                        JsonSerializer.Serialize(new
                        {
                            data = new
                            {
                                timezone = currentRtmsTimezone,
                                priority_one_conflict_mode = "NonCompetingCategory"
                            }
                        }),
                        Encoding.UTF8,
                        "application/json")
                };
            }

            if (path.EndsWith("/api/schedules", StringComparison.OrdinalIgnoreCase))
            {
                var schedulesJson = JsonSerializer.Serialize(new[]
                {
                    new
                    {
                        id = 2101,
                        product_name = "NY Promo",
                        media_number = "ADV-21",
                        start_date = "2026-12-01",
                        end_date = "2026-12-31",
                        duration = 30,
                        priority = 1,
                        competitor_group = "FINANCE",
                        weeks_of_month = new object[] { 2, "Last" },
                        days_of_week = new[] { "Thu" },
                        hour_points = new[] { "10:00", "14:00" },
                        status = "active",
                        client = new { name = "Atlas Bank", contract_number = "CON-2101", category_id = 3 }
                    }
                });
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(schedulesJson, Encoding.UTF8, "application/json") };
            }

            if (path.EndsWith("/api/transmissions/import-log", StringComparison.OrdinalIgnoreCase))
            {
                string body = req.Content!.ReadAsStringAsync().GetAwaiter().GetResult();
                using var doc = JsonDocument.Parse(body);
                capturedDatePayload = doc.RootElement.GetProperty("date").GetString();
                var item0 = doc.RootElement.GetProperty("items")[0];
                capturedAirTimePayload = item0.GetProperty("air_time").GetString();
                capturedLocalDatePayload = item0.GetProperty("station_local_date").GetString();
                capturedLocalTimePayload = item0.GetProperty("station_local_time").GetString();
                capturedLocalDateTimePayload = item0.GetProperty("station_local_datetime").GetString();
                capturedStationTzPayload = item0.GetProperty("station_timezone").GetString();
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("{\"success\":true}", Encoding.UTF8, "application/json") };
            }

            return new HttpResponseMessage(HttpStatusCode.NotFound);
        });

        var clock = new StationClock("Africa/Lagos");
        var adapter = new RtmsIntegrationAdapter(new HttpClient(mockHandler), _repo, _tempDir, clock);

        // Queue a playback log at a cross-midnight UTC instant: 2026-12-11 02:30:05 UTC (= 2026-12-10 21:30:05 America/New_York EST, -05:00)
        await _repo.RecordPlaybackLogAsync(new PlaybackLogDto
        {
            Id = "LOG-P21-NY",
            MediaId = "MED-P21-LOG",
            MediaNumber = "ADV-21",
            MediaTitle = "NY Spot",
            PlaybackSource = PlaybackSourceType.CommercialBreak,
            CompletionStatus = PlaybackRecordStatus.Completed,
            StartedAtUtc = new DateTime(2026, 12, 11, 2, 30, 5, DateTimeKind.Utc),
            EndedAtUtc = new DateTime(2026, 12, 11, 2, 30, 35, DateTimeKind.Utc),
            PlayedDurationMs = 30000,
            ExpectedDurationMs = 30000
        }, enqueueRtmsSyncIfCommercial: true);

        // 1. Existing playback timestamp fields (`date`, `air_time`) MUST remain canonical UTC while additional fields carry station-local date/time & timezone
        var summary1 = await adapter.SynchronizeAsync();
        Assert.True(summary1.Success);
        Assert.Equal("America/New_York", clock.CurrentTimeZoneId);
        Assert.Equal("America/New_York", await _repo.GetSettingAsync("TimeZoneId"));
        Assert.Equal("2026-12-11", capturedDatePayload);
        Assert.Equal("2026-12-11 02:30:05", capturedAirTimePayload);
        Assert.Equal("2026-12-10", capturedLocalDatePayload);
        Assert.Equal("21:30:05", capturedLocalTimePayload);
        Assert.Equal("2026-12-10 21:30:05", capturedLocalDateTimePayload);
        Assert.Equal("America/New_York", capturedStationTzPayload);

        var syncedSchedule = (await _repo.GetSchedulesAsync()).Single(s => s.Id == "RTMS-SCH-2101");
        Assert.Equal("FINANCE", syncedSchedule.CompetitorGroup);
        Assert.Equal(new List<string> { "2nd", "Last" }, syncedSchedule.WeeksOfMonth);
        Assert.Equal(3, syncedSchedule.ClientCategoryId);

        // 2. Invalid RTMS timezone OR outage must preserve last valid timezone ("America/New_York") cleanly
        currentRtmsTimezone = "Invalid/NotARealZone";
        var summary2 = await adapter.SynchronizeAsync();
        Assert.True(summary2.Success);
        Assert.Equal("America/New_York", clock.CurrentTimeZoneId);
        Assert.Equal("America/New_York", await _repo.GetSettingAsync("TimeZoneId"));

        failStationSettings = true;
        var summary3 = await adapter.SynchronizeAsync();
        Assert.True(summary3.Success);
        Assert.Equal("America/New_York", clock.CurrentTimeZoneId);
    }

    [Fact]
    public async Task P21_FlushOutboundQueueAsync_ConcurrentTimeZoneUpdate_UsesSingleAtomicSnapshotPerLogItem()
    {
        await _repo.InitializeDatabaseAsync();
        await _repo.SetSettingAsync("RtmsBaseUrl", "http://mock-rtms.local/api");
        await _repo.SetSettingAsync("RtmsApiKey", "tok-p21-atomic");

        string wav = Path.Combine(_tempDir, "p21_atomic_flush.wav");
        BroadcastTestSignalGenerator.GenerateWavSineFile(wav, 1200, 500.0);
        await _repo.UpsertMediaItemAsync(new MediaItemDto { Id = "MED-P21-ATM", MediaNumber = "ADV-ATM", Title = "Atomic Spot", CategoryId = 2, FilePath = wav, DurationMs = 1500 });

        var clock = new StationClock("Africa/Lagos");
        var capturedItems = new System.Collections.Concurrent.ConcurrentBag<(string Date, string AirTime, string LocalDate, string LocalTime, string LocalDateTime, string TimeZone)>();

        var mockHandler = new MockRtmsHttpMessageHandler(req =>
        {
            string path = req.RequestUri!.AbsolutePath;
            if (path.EndsWith("/api/health", StringComparison.OrdinalIgnoreCase))
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("{\"status\":\"ok\"}", Encoding.UTF8, "application/json") };

            if (path.EndsWith("/api/station-settings", StringComparison.OrdinalIgnoreCase))
                return new HttpResponseMessage(HttpStatusCode.ServiceUnavailable);

            if (path.EndsWith("/api/schedules", StringComparison.OrdinalIgnoreCase))
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("[]", Encoding.UTF8, "application/json") };

            if (path.EndsWith("/api/transmissions/import-log", StringComparison.OrdinalIgnoreCase))
            {
                // Flip timezone while flush is in flight to maximize overlap with snapshot reads
                clock.TrySetTimeZone(capturedItems.Count % 2 == 0 ? "America/New_York" : "Africa/Lagos");
                string body = req.Content!.ReadAsStringAsync().GetAwaiter().GetResult();
                using var doc = JsonDocument.Parse(body);
                string date = doc.RootElement.GetProperty("date").GetString()!;
                var item0 = doc.RootElement.GetProperty("items")[0];
                capturedItems.Add((
                    date,
                    item0.GetProperty("air_time").GetString()!,
                    item0.GetProperty("station_local_date").GetString()!,
                    item0.GetProperty("station_local_time").GetString()!,
                    item0.GetProperty("station_local_datetime").GetString()!,
                    item0.GetProperty("station_timezone").GetString()!));
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("{\"success\":true}", Encoding.UTF8, "application/json") };
            }

            return new HttpResponseMessage(HttpStatusCode.NotFound);
        });

        for (int i = 0; i < 40; i++)
        {
            await _repo.RecordPlaybackLogAsync(new PlaybackLogDto
            {
                Id = $"LOG-P21-ATM-{i:D2}",
                MediaId = "MED-P21-ATM",
                MediaNumber = "ADV-ATM",
                MediaTitle = "Atomic Spot",
                PlaybackSource = PlaybackSourceType.CommercialBreak,
                CompletionStatus = PlaybackRecordStatus.Completed,
                StartedAtUtc = new DateTime(2026, 12, 11, 2, 30, 5, DateTimeKind.Utc),
                EndedAtUtc = new DateTime(2026, 12, 11, 2, 30, 35, DateTimeKind.Utc),
                PlayedDurationMs = 30000,
                ExpectedDurationMs = 30000
            }, enqueueRtmsSyncIfCommercial: true);
        }

        var adapter = new RtmsIntegrationAdapter(new HttpClient(mockHandler), _repo, _tempDir, clock);
        using var cts = new CancellationTokenSource();
        var flipper = Task.Run(() =>
        {
            int flip = 0;
            while (!cts.IsCancellationRequested)
            {
                clock.TrySetTimeZone((flip++ & 1) == 0 ? "America/New_York" : "Africa/Lagos");
            }
        });

        try
        {
            var summary = await adapter.SynchronizeAsync();
            Assert.Equal(40, summary.OutboundLogsSynced);
        }
        finally
        {
            cts.Cancel();
            await flipper;
        }

        Assert.Equal(40, capturedItems.Count);
        foreach (var item in capturedItems)
        {
            Assert.Equal("2026-12-11", item.Date);
            Assert.Equal("2026-12-11 02:30:05", item.AirTime);
            Assert.Equal($"{item.LocalDate} {item.LocalTime}", item.LocalDateTime);

            if (item.TimeZone == "Africa/Lagos")
            {
                Assert.Equal("2026-12-11", item.LocalDate);
                Assert.Equal("03:30:05", item.LocalTime);
            }
            else
            {
                Assert.Equal("America/New_York", item.TimeZone);
                Assert.Equal("2026-12-10", item.LocalDate);
                Assert.Equal("21:30:05", item.LocalTime);
            }
        }
    }

    [Fact]
    public async Task P22A_StackAndPlaylistWidgets_ShareAuthoritativeStudioStateStore_AndEnforceSynchronizedUiAndRtmsLocks()
    {
        await _repo.InitializeDatabaseAsync();
        string wavMusic = Path.Combine(_tempDir, "p22a_music.wav");
        string wavMusic2 = Path.Combine(_tempDir, "p22a_music2.wav");
        string wavAd = Path.Combine(_tempDir, "p22a_ad.wav");
        BroadcastTestSignalGenerator.GenerateWavSineFile(wavMusic, 20000, 440.0);
        BroadcastTestSignalGenerator.GenerateWavSineFile(wavMusic2, 20000, 523.25);
        BroadcastTestSignalGenerator.GenerateWavSineFile(wavAd, 20000, 660.0);

        await _repo.UpsertMediaItemAsync(new MediaItemDto { Id = "MED-P22A-MUS", MediaNumber = "MUS-2201", Title = "P22A Song", Artist = "Artist One", CategoryId = 1, FilePath = wavMusic, DurationMs = 20000 });
        await _repo.UpsertMediaItemAsync(new MediaItemDto { Id = "MED-P22A-MUS2", MediaNumber = "MUS-2202", Title = "P22A Song Two", Artist = "Artist Two", CategoryId = 1, FilePath = wavMusic2, DurationMs = 20000 });
        await _repo.UpsertMediaItemAsync(new MediaItemDto { Id = "MED-P22A-AD", MediaNumber = "ADV-2201", Title = "P22A Commercial", Artist = "Client Co", CategoryId = 2, FilePath = wavAd, DurationMs = 20000 });

        string tomorrow = DateTime.Today.AddDays(1).ToString("yyyy-MM-dd");
        await _repo.UpsertScheduleAsync(new ScheduleDto
        {
            Id = "SCH-P22A-FUTURE",
            RtmsScheduleId = 9901,
            Name = "Tomorrow Sponsor",
            ScheduleType = "Commercial",
            ClientName = "Client Co",
            ContractNumber = "CON-P22A",
            MediaId = "MED-P22A-AD",
            StartDate = tomorrow,
            EndDate = tomorrow,
            DaysOfWeek = new List<string> { "Mon", "Tue", "Wed", "Thu", "Fri", "Sat", "Sun" },
            HourPoints = new List<string> { "14:00" },
            Priority = 1,
            Status = "active"
        });
        await _repo.TryInsertOrGetScheduleEventAsync(new ScheduleEventDto
        {
            Id = "EV-P22A-TOMORROW",
            ScheduleId = "SCH-P22A-FUTURE",
            EventName = "Tomorrow RTMS Break",
            EventType = "Commercial",
            ScheduledDate = tomorrow,
            ScheduledTime = "14:00",
            ScheduledTimestampUtc = DateTime.UtcNow.AddDays(1),
            MediaId = "MED-P22A-AD",
            Priority = 1,
            ExecutionStatus = PlaybackRecordStatus.Scheduled,
            Notes = "Tomorrow RTMS Break"
        });

        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        builder.Services.AddSingleton(_repo);
        builder.Services.AddSingleton<IAudioEngine>(new NaudioBroadcastEngine { SimulationSpeedFactor = 1.0 });
        builder.Services.AddSingleton<IAudioProductionService>(new AudioProductionService(_tempDir));
        builder.Services.AddSingleton<BroadcastScheduleEvaluator>();
        builder.Services.AddSingleton<FormatClockGenerator>();
        builder.Services.AddSingleton<NowPlayingExporter>();
        builder.Services.AddSingleton<PlayoutOrchestrator>();
        builder.Services.AddSingleton<BroadcastMaintenanceService>();
        builder.Services.AddSingleton<SessionTokenService>();
        builder.Services.AddHttpClient<RtmsIntegrationAdapter>();
        builder.Services.AddSignalR();

        await using var app = builder.Build();
        app.MapKrystalPlayoutApi();
        await app.StartAsync();

        try
        {
            string baseAddress = app.Services.GetRequiredService<IServer>()
                .Features.Get<IServerAddressesFeature>()!
                .Addresses.First();

            var engine = app.Services.GetRequiredService<IAudioEngine>();
            await engine.InitializeAsync(new AudioDeviceDto { DriverType = AudioDriverType.VirtualBroadcastClock });
            var orchestrator = app.Services.GetRequiredService<PlayoutOrchestrator>();
            await orchestrator.InitializeAsync();
            var hub = app.Services.GetRequiredService<IHubContext<PlayoutHub>>();
            orchestrator.TelemetryUpdated += async (_, t) => { try { await hub.Clients.All.SendAsync("TelemetryUpdated", t); } catch { } };
            orchestrator.QueueUpdated += async (_, q) => { try { await hub.Clients.All.SendAsync("QueueUpdated", q); } catch { } };
            orchestrator.PlaybackLogged += async (_, l) => { try { await hub.Clients.All.SendAsync("PlaybackLogged", l); } catch { } };

            await orchestrator.EnqueueMediaAsync(
                (await _repo.GetMediaByIdAsync("MED-P22A-MUS"))!,
                PlaybackSourceType.LiveAssistManual,
                insertNext: false,
                addedBy: "P22A_TEST");
            await orchestrator.EnqueueItemInternalAsync(new QueueItemDto
            {
                Id = "Q-P22A-RTMS",
                MediaId = "MED-P22A-AD",
                MediaNumber = "ADV-2201",
                Title = "P22A Commercial",
                Artist = "Client Co",
                CategoryName = "Advertisements",
                FilePath = wavAd,
                DurationMs = 2500,
                Source = PlaybackSourceType.CommercialBreak,
                RtmsScheduleId = 9901,
                ContractNumber = "CON-P22A",
                ClientName = "Client Co",
                AddedBy = "RTMS_SCHEDULER"
            });

            var tcs = new TaskCompletionSource<Exception?>();
            var staThread = new Thread(() =>
            {
                var dispatcher = System.Windows.Threading.Dispatcher.CurrentDispatcher;
                SynchronizationContext.SetSynchronizationContext(new System.Windows.Threading.DispatcherSynchronizationContext(dispatcher));

                if (System.Windows.Application.Current == null)
                {
                    if (System.Windows.Application.ResourceAssembly == null)
                        System.Windows.Application.ResourceAssembly = typeof(KrystalPlayout.Desktop.App).Assembly;
                    var wpfApp = new System.Windows.Application
                    {
                        ShutdownMode = System.Windows.ShutdownMode.OnExplicitShutdown
                    };
                    wpfApp.Resources.MergedDictionaries.Add(new System.Windows.ResourceDictionary
                    {
                        Source = new Uri("/KrystalPlayout.Desktop;component/Themes/StudioTheme.xaml", UriKind.Relative)
                    });
                }

                dispatcher.InvokeAsync(async () =>
                {
                    try
                    {

                        await using var client = new StudioServiceClient(baseAddress);
                        using var store = new StudioStateStore(client);
                        Assert.True(await client.ConnectAsync());
                        await store.RefreshAllAsync();

                        var stackWidget = new KrystalPlayout.Desktop.Controls.BroadcastStackWidget();
                        var playlistWidget = new KrystalPlayout.Desktop.Controls.BroadcastPlaylistWidget();

                        stackWidget.AttachStateStore(store);
                        playlistWidget.AttachStateStore(store);

                        string? cuedMediaId = null;
                        playlistWidget.CueMediaRequested += mediaId =>
                        {
                            cuedMediaId = mediaId;
                            return Task.CompletedTask;
                        };

                        var hostWindow = new System.Windows.Window
                        {
                            Width = 1400,
                            Height = 820,
                            ShowActivated = false,
                            ShowInTaskbar = false,
                            WindowStyle = System.Windows.WindowStyle.None,
                            Left = -32000,
                            Top = -32000,
                            Content = new System.Windows.Controls.Grid
                            {
                                ColumnDefinitions =
                                {
                                    new System.Windows.Controls.ColumnDefinition { Width = new System.Windows.GridLength(1, System.Windows.GridUnitType.Star) },
                                    new System.Windows.Controls.ColumnDefinition { Width = new System.Windows.GridLength(1.2, System.Windows.GridUnitType.Star) }
                                }
                            }
                        };
                        var grid = (System.Windows.Controls.Grid)hostWindow.Content;
                        System.Windows.Controls.Grid.SetColumn(stackWidget, 0);
                        System.Windows.Controls.Grid.SetColumn(playlistWidget, 1);
                        grid.Children.Add(stackWidget);
                        grid.Children.Add(playlistWidget);
                        hostWindow.Show();

                        // Allow dispatcher callbacks to materialize initial rows
                        await Task.Delay(250);
                        hostWindow.UpdateLayout();

                        Assert.True(stackWidget.ActualWidth > 200);
                        Assert.True(playlistWidget.ActualWidth > 200);

                        // Both widgets render from the single authoritative StudioStateStore queue
                        var stackItems = stackWidget.QueueDataGrid.ItemsSource!.Cast<QueueItemDto>().ToList();
                        var playlistRows = playlistWidget.PlaylistGrid.ItemsSource!.Cast<KrystalPlayout.Desktop.Controls.PlaylistGridRow>().ToList();
                        Assert.Equal(2, stackItems.Count);
                        Assert.Equal(2, playlistRows.Count(r => r.QueueIndex.HasValue));

                        // Switch to LiveAssist first (keeps queue idle during UI verification & syncs StopAfterTrackToggleBtn)
                        await client.SetModeWithResultAsync(OperatingMode.LiveAssist);
                        for (int i = 0; i < 20 && stackWidget.StopAfterTrackToggleBtn.IsChecked != true; i++)
                            await Task.Delay(50);
                        Assert.True(stackWidget.StopAfterTrackToggleBtn.IsChecked);

                        // Refresh current rows snapshot before selection check
                        var currentRows = playlistWidget.PlaylistGrid.ItemsSource!.Cast<KrystalPlayout.Desktop.Controls.PlaylistGridRow>().ToList();
                        var rtmsRow = currentRows.First(r => r.IsRtmsLocked);
                        var unlockedRow = currentRows.First(r => !r.IsRtmsLocked && r.QueueIndex.HasValue);

                        playlistWidget.PlaylistGrid.SelectedItems.Clear();
                        playlistWidget.PlaylistGrid.SelectedItem = rtmsRow;
                        playlistWidget.UpdateLayout();
                        await System.Windows.Threading.Dispatcher.Yield();
                        Assert.False(playlistWidget.JumpBtn.IsEnabled);
                        Assert.False(playlistWidget.MoveBtn.IsEnabled);
                        Assert.False(playlistWidget.CopyBtn.IsEnabled);

                        playlistWidget.PlaylistGrid.SelectedItems.Clear();
                        playlistWidget.PlaylistGrid.SelectedItem = unlockedRow;
                        playlistWidget.UpdateLayout();
                        await System.Windows.Threading.Dispatcher.Yield();
                        Assert.Single(playlistWidget.PlaylistGrid.SelectedItems);
                        Assert.False(unlockedRow.IsMissingOrUnplayable);
                        Assert.True(playlistWidget.JumpBtn.IsEnabled);
                        Assert.True(playlistWidget.MoveBtn.IsEnabled);
                        Assert.True(playlistWidget.CopyBtn.IsEnabled);

                        // Double-click cue routes through CueMediaRequested (PFL deck controller) rather than bypassing UI
                        await playlistWidget.CueSelectedRowAsync();
                        Assert.Equal("MED-P22A-MUS", cuedMediaId);

                        // Enqueue an additional distinct track and verify both Stack & Playlist update synchronously from StudioStateStore
                        await orchestrator.EnqueueMediaAsync((await _repo.GetMediaByIdAsync("MED-P22A-MUS2"))!, PlaybackSourceType.LiveAssistManual);
                        for (int i = 0; i < 25 && stackWidget.QueueDataGrid.ItemsSource!.Cast<QueueItemDto>().Count() != 3; i++)
                            await Task.Delay(50);
                        Assert.Equal(3, stackWidget.QueueDataGrid.ItemsSource!.Cast<QueueItemDto>().Count());
                        for (int i = 0; i < 25 && playlistWidget.PlaylistGrid.ItemsSource!.Cast<KrystalPlayout.Desktop.Controls.PlaylistGridRow>().Count(r => r.QueueIndex.HasValue) != 3; i++)
                            await Task.Delay(50);
                        Assert.Equal(3, playlistWidget.PlaylistGrid.ItemsSource!.Cast<KrystalPlayout.Desktop.Controls.PlaylistGridRow>().Count(r => r.QueueIndex.HasValue));

                        // Open Tomorrow's Future Schedule tab (populates ScheduleEventDto rather than empty playback logs)
                        await playlistWidget.OpenDateTabAsync(DateTime.Today.AddDays(1));
                        var futureRows = playlistWidget.PlaylistGrid.ItemsSource!.Cast<KrystalPlayout.Desktop.Controls.PlaylistGridRow>().ToList();
                        Assert.Single(futureRows);
                        Assert.True(futureRows[0].IsRtmsLocked);
                        Assert.Equal("RTMS", futureRows[0].IndicatorDisplay);

                        // FocusNowAsync switches back to __LIVE__ and selects the active/next live item after reload
                        await playlistWidget.FocusNowAsync();
                        var restoredRows = playlistWidget.PlaylistGrid.ItemsSource!.Cast<KrystalPlayout.Desktop.Controls.PlaylistGridRow>().ToList();
                        Assert.Equal(3, restoredRows.Count(r => r.QueueIndex.HasValue));
                        Assert.NotNull(playlistWidget.PlaylistGrid.SelectedItem as KrystalPlayout.Desktop.Controls.PlaylistGridRow);

                        // Mode toggle back to Automated synchronizes StopAfterTrackToggleBtn via StudioStateStore
                        await client.SetModeWithResultAsync(OperatingMode.Automated);
                        for (int i = 0; i < 20 && stackWidget.StopAfterTrackToggleBtn.IsChecked != false; i++)
                            await Task.Delay(50);
                        Assert.False(stackWidget.StopAfterTrackToggleBtn.IsChecked);
                        await client.StopWithResultAsync(0);

                        hostWindow.Close();
                        tcs.TrySetResult(null);
                    }
                    catch (Exception ex)
                    {
                        tcs.TrySetResult(ex);
                    }
                    finally
                    {
                        dispatcher.InvokeShutdown();
                    }
                });

                System.Windows.Threading.Dispatcher.Run();
            });
            staThread.SetApartmentState(ApartmentState.STA);
            staThread.Start();

            var uiException = await tcs.Task;
            Assert.Null(uiException);
            staThread.Join(TimeSpan.FromSeconds(5));
        }
        finally
        {
            await app.StopAsync();
        }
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

