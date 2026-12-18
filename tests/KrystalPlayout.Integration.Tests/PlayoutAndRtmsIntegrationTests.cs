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
using Microsoft.AspNetCore.SignalR.Client;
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
        Assert.Equal(PlayoutRepository.CurrentSchemaVersion, await _repo.GetSchemaUserVersionAsync());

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

    [Fact]
    public async Task P22B_CartwallAudioEditorVoiceTrackerAndPfl_ShareStateStore_RemainIsolatedFromOnAirDeck()
    {
        await _repo.InitializeDatabaseAsync();
        string wavOnAir = Path.Combine(_tempDir, "p22b_onair.wav");
        string wavMusic2 = Path.Combine(_tempDir, "p22b_mus2.wav");
        string wavMusic3 = Path.Combine(_tempDir, "p22b_mus3.wav");
        string wavJingle = Path.Combine(_tempDir, "p22b_jingle.wav");
        string wavUnsavedTake = Path.Combine(_tempDir, "p22b_editor_take.wav");
        string wavVtTake = Path.Combine(_tempDir, "p22b_vt_take.wav");

        BroadcastTestSignalGenerator.GenerateWavSineFile(wavOnAir, 30000, 440.0);
        BroadcastTestSignalGenerator.GenerateWavSineFile(wavMusic2, 20000, 523.25);
        BroadcastTestSignalGenerator.GenerateWavSineFile(wavMusic3, 20000, 587.33);
        BroadcastTestSignalGenerator.GenerateWavSineFile(wavJingle, 20000, 659.25);
        BroadcastTestSignalGenerator.GenerateWavSineFile(wavUnsavedTake, 15000, 783.99);
        BroadcastTestSignalGenerator.GenerateWavSineFile(wavVtTake, 4000, 880.0);

        await _repo.UpsertMediaItemAsync(new MediaItemDto { Id = "MED-P22B-AIR", MediaNumber = "MUS-2211", Title = "On-Air Anchor", Artist = "Live Band", CategoryId = 1, FilePath = wavOnAir, DurationMs = 30000 });
        await _repo.UpsertMediaItemAsync(new MediaItemDto { Id = "MED-P22B-MUS2", MediaNumber = "MUS-2212", Title = "Pre-Cut Track", Artist = "Artist Two", CategoryId = 1, FilePath = wavMusic2, DurationMs = 20000 });
        await _repo.UpsertMediaItemAsync(new MediaItemDto { Id = "MED-P22B-MUS3", MediaNumber = "MUS-2213", Title = "Post-Cut Track", Artist = "Artist Three", CategoryId = 1, FilePath = wavMusic3, DurationMs = 20000 });
        await _repo.UpsertMediaItemAsync(new MediaItemDto { Id = "MED-P22B-VT-PLACEHOLDER", MediaNumber = "VT-2214", Title = "VT Link Slot", Artist = "Presenter", CategoryId = 5, FilePath = wavMusic2, DurationMs = 1500 });

        // Verify real WAV peak extraction produces actual audio waveform envelope on unsaved takes
        double[] realPeaks = KrystalPlayout.Desktop.Controls.BroadcastVoiceTrackerWidget.ExtractLocalWavPeaks(wavUnsavedTake, 48);
        Assert.Equal(48, realPeaks.Length);
        Assert.All(realPeaks, p => Assert.InRange(p, 0.05, 1.0));

        // Verify Audio Editor date+time restriction helper preserves selected local HH:mm
        var utcStart = KrystalPlayout.Desktop.Controls.BroadcastAudioEditorWidget.CombineLocalDateAndTimeToUtc(new DateTime(2026, 12, 20), "08:30", defaultEndOfDay: false);
        var utcEnd = KrystalPlayout.Desktop.Controls.BroadcastAudioEditorWidget.CombineLocalDateAndTimeToUtc(new DateTime(2026, 12, 20), "17:45", defaultEndOfDay: true);
        Assert.NotNull(utcStart);
        Assert.NotNull(utcEnd);
        Assert.Equal(TimeSpan.FromMinutes(9 * 60 + 15), utcEnd!.Value - utcStart!.Value);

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

            await orchestrator.EnqueueMediaAsync((await _repo.GetMediaByIdAsync("MED-P22B-AIR"))!, PlaybackSourceType.LiveAssistManual, false, "P22B");
            await orchestrator.EnqueueMediaAsync((await _repo.GetMediaByIdAsync("MED-P22B-MUS2"))!, PlaybackSourceType.LiveAssistManual, false, "P22B");
            await orchestrator.InsertMediaAtPositionAsync((await _repo.GetMediaByIdAsync("MED-P22B-VT-PLACEHOLDER"))!, 2, PlaybackSourceType.LiveAssistManual, isVoiceTrack: true, linkedPrevMediaId: "MED-P22B-MUS2", linkedNextMediaId: "MED-P22B-MUS3", addedBy: "P22B");
            await orchestrator.EnqueueMediaAsync((await _repo.GetMediaByIdAsync("MED-P22B-MUS3"))!, PlaybackSourceType.LiveAssistManual, false, "P22B");

            var qSnapshot = await orchestrator.GetQueueSnapshotAsync();
            string vtQueueItemId = qSnapshot.First(q => q.IsVoiceTrack).Id;

            await orchestrator.PlayNextFromQueueAsync(crossfade: false);
            Assert.Equal("MED-P22B-AIR", engine.CurrentItem?.MediaId);
            Assert.Equal(PlaybackStatus.Playing, engine.Status);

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

                        var cartwall = new KrystalPlayout.Desktop.Controls.BroadcastCartwallWidget();
                        var pflDeck = new KrystalPlayout.Desktop.Controls.BroadcastPflDeckWidget();
                        var audioEditor = new KrystalPlayout.Desktop.Controls.BroadcastAudioEditorWidget();
                        var voiceTracker = new KrystalPlayout.Desktop.Controls.BroadcastVoiceTrackerWidget();

                        cartwall.AttachStateStore(store);
                        pflDeck.AttachStateStore(store);
                        audioEditor.AttachStateStore(store);
                        voiceTracker.AttachStateStore(store);

                        cartwall.CueFileRequested += (fp, title, dur) => pflDeck.StartPrelistenFileAsync(fp, title, dur);
                        voiceTracker.CueFileRequested += (fp, title, dur) => pflDeck.StartPrelistenFileAsync(fp, title, dur);

                        string? vtWorkflowCode = null;
                        voiceTracker.EmbeddedCartWorkflowRequested += code =>
                        {
                            vtWorkflowCode = code;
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
                            Content = new System.Windows.Controls.StackPanel
                            {
                                Children = { pflDeck, cartwall, audioEditor, voiceTracker }
                            }
                        };
                        hostWindow.Show();
                        await Task.Delay(200);

                        // 1. CARTWALL: Jingle import resolves CategoryId 3 (never Advertisements=2), hotkey triggers independently, PFL cue opens PflDeck
                        var importedJingle = await cartwall.ImportAudioFileToLibraryAsync(wavJingle);
                        Assert.NotNull(importedJingle);
                        Assert.Equal(3, importedJingle!.CategoryId);

                        await cartwall.RefreshAsync();
                        var bank1 = await client.GetCartsAsync(1);
                        var slot1 = bank1.OrderBy(c => c.SlotIndex).FirstOrDefault() ?? new CartWallItemDto { BankNumber = 1, SlotIndex = 0 };
                        await client.SaveCartAsync(slot1 with
                        {
                            MediaId = importedJingle.Id,
                            MediaTitle = importedJingle.Title,
                            Label = "Station Jingle F1",
                            FilePath = importedJingle.FilePath,
                            DurationMs = importedJingle.DurationMs,
                            ShortcutKey = "F1"
                        });
                        await cartwall.RefreshAsync();

                        bool fired = await cartwall.TriggerByHotkeySlotAsync(1);
                        Assert.True(fired);
                        for (int i = 0; i < 20 && cartwall.ActiveCartsCountText.Text != "1 PLAYING"; i++)
                            await Task.Delay(50);
                        Assert.Equal("1 PLAYING", cartwall.ActiveCartsCountText.Text);
                        Assert.Equal("MED-P22B-AIR", engine.CurrentItem?.MediaId);
                        Assert.Equal(PlaybackStatus.Playing, engine.Status);

                        // Trigger right-click PFL cue on Cartwall -> opens PFL deck while Cartwall and Main On-Air both keep playing
                        var refreshedBank1 = await client.GetCartsAsync(1);
                        await cartwall.CueCartItemAsync(refreshedBank1.OrderBy(c => c.SlotIndex).First(), "Station Jingle F1");
                        for (int i = 0; i < 20 && store.PrelistenStatus?.Status != PlaybackStatus.Playing; i++)
                            await Task.Delay(50);
                        Assert.Equal(System.Windows.Visibility.Visible, pflDeck.Visibility);
                        Assert.Equal("PLAYING", pflDeck.PrelistenStateBadgeText.Text);
                        Assert.Equal("MED-P22B-AIR", engine.CurrentItem?.MediaId);
                        Assert.Single(engine.GetActiveCartPlaybacks());

                        // Stopping all carts preserves both On-Air Main Deck AND PFL Monitor
                        await client.StopAllCartsWithResultAsync();
                        for (int i = 0; i < 20 && cartwall.ActiveCartsCountText.Text != "0 ACTIVE"; i++)
                            await Task.Delay(50);
                        Assert.Equal("0 ACTIVE", cartwall.ActiveCartsCountText.Text);
                        Assert.Equal(PlaybackStatus.Playing, engine.Status);
                        Assert.Equal(PlaybackStatus.Playing, store.PrelistenStatus?.Status);
                        await pflDeck.StopPrelistenAsync();

                        // 2. AUDIO EDITOR: Previews unsaved audio file on isolated PFL, reindexes & reverts Rotator members without touching On-Air
                        await audioEditor.StartNewAssetAsync(MediaAssetType.StandardAudio);
                        audioEditor.StageWorkingAudioFile(wavUnsavedTake, 15000);
                        await audioEditor.PreviewWorkingAssetAsync();
                        Assert.Equal(PlaybackStatus.Playing, store.PrelistenStatus?.Status);
                        Assert.Equal("MED-P22B-AIR", engine.CurrentItem?.MediaId);
                        Assert.Equal(PlaybackStatus.Playing, engine.Status);
                        await pflDeck.StopPrelistenAsync();

                        await audioEditor.StartNewAssetAsync(MediaAssetType.Rotator);
                        var mus2 = store.MediaLibrary.First(m => m.Id == "MED-P22B-MUS2");
                        var mus3 = store.MediaLibrary.First(m => m.Id == "MED-P22B-MUS3");
                        audioEditor.AddRotatorMember(mus2);
                        audioEditor.AddRotatorMember(mus3);
                        audioEditor.MoveRotatorMemberUp(1);
                        Assert.Equal("MED-P22B-MUS3", audioEditor.RotatorMembers[0].MemberMediaId);
                        Assert.Equal(0, audioEditor.RotatorMembers[0].SortOrder);
                        Assert.Equal(1, audioEditor.RotatorMembers[1].SortOrder);
                        audioEditor.RemoveRotatorMemberAt(0);
                        Assert.Single(audioEditor.RotatorMembers);
                        Assert.Equal(0, audioEditor.RotatorMembers[0].SortOrder);
                        audioEditor.RevertUnsavedChanges();
                        Assert.Empty(audioEditor.RotatorMembers);

                        // 3. VOICE TRACKER: Loads queued VT, fires embedded workflow, saves recorded take non-disruptively while On-Air keeps playing
                        await voiceTracker.EmbeddedCartwallWidget.InvokeWorkflowAsync("STOP_ALL_CARTS");
                        Assert.Equal("STOP_ALL_CARTS", vtWorkflowCode);

                        await voiceTracker.LoadVoiceTrackEntryAsync(vtQueueItemId);
                        voiceTracker.StageRecordedTakeForTest(wavVtTake, 4000);
                        bool vtSaved = await voiceTracker.TriggerSaveForTestAsync();
                        Assert.True(vtSaved);
                        Assert.Equal(VoiceTrackSessionState.Saved, voiceTracker.CurrentState);
                        Assert.True(store.LiveQueue.First(q => q.Id == vtQueueItemId).HasSavedVoiceTrack);

                        // Confirm Main On-Air Deck remained completely uninterrupted across all Cartwall, PFL, Audio Editor, and VT actions
                        Assert.Equal("MED-P22B-AIR", engine.CurrentItem?.MediaId);
                        Assert.Equal(PlaybackStatus.Playing, engine.Status);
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

    [Fact]
    public async Task P22C_SchedulerAndFormatClocks_StationLocalConflictRulesStatusTransitionsAndQueueCorrespondence()
    {
        await _repo.InitializeDatabaseAsync();
        await _repo.SetSettingAsync("TimeZoneId", "America/New_York");

        string wavMusic = Path.Combine(_tempDir, "p22c_music.wav");
        string wavAd = Path.Combine(_tempDir, "p22c_ad.wav");
        BroadcastTestSignalGenerator.GenerateWavSineFile(wavMusic, 25000, 440.0);
        BroadcastTestSignalGenerator.GenerateWavSineFile(wavAd, 15000, 660.0);

        await _repo.UpsertMediaItemAsync(new MediaItemDto
        {
            Id = "MED-P22C-MUS1",
            MediaNumber = "MUS-2201",
            Title = "Station Rotation Hit",
            Artist = "Studio Band",
            CategoryId = (int)MediaCategoryType.Music,
            CategoryName = "Music",
            FilePath = wavMusic,
            DurationMs = 25000
        });
        await _repo.UpsertMediaItemAsync(new MediaItemDto
        {
            Id = "MED-P22C-AD1",
            MediaNumber = "ADV-2202",
            Title = "Telecom Morning Promo",
            Artist = "Telecom Sponsor",
            CategoryId = (int)MediaCategoryType.Advertisements,
            CategoryName = "Advertisements",
            FilePath = wavAd,
            DurationMs = 15000
        });

        var clock = new FormatClockDto
        {
            Id = "CLK-P22C-1",
            Name = "Drive Time Wheel",
            Description = "Music + Jingle + VT Rotation",
            TargetDurationMinutes = 10,
            ArtistSeparationMinutes = 30,
            TitleSeparationMinutes = 60,
            Slots = new List<FormatClockSlotDto>
            {
                new() { ClockId = "CLK-P22C-1", SlotOrder = 1, CategoryId = (int)MediaCategoryType.Music, CategoryName = "Music", SlotType = "Category", CrossfadeMs = 1500 },
                new() { ClockId = "CLK-P22C-1", SlotOrder = 2, CategoryId = (int)MediaCategoryType.VoiceTracks, CategoryName = "Voice Tracks", SlotType = "VoiceTrack", CrossfadeMs = 1000 }
            }
        };
        await _repo.SaveFormatClockAsync(clock);

        var nyZone = TimeZoneInfo.FindSystemTimeZoneById("America/New_York");
        var nyNow = TimeZoneInfo.ConvertTimeFromUtc(DateTime.UtcNow, nyZone);
        var nyToday = nyNow.ToString("yyyy-MM-dd");
        var nyDays = new List<string> { "Mon", "Wed", "Fri" };
        string nyDow3 = nyNow.ToString("ddd", System.Globalization.CultureInfo.InvariantCulture);
        if (!nyDays.Contains(nyDow3, StringComparer.OrdinalIgnoreCase))
            nyDays.Add(nyDow3);
        var nyWeeks = new List<string> { "1st", "3rd" };
        foreach (var wt in StationClock.GetWeekTokensForDate(nyNow))
        {
            if (!nyWeeks.Contains(wt, StringComparer.OrdinalIgnoreCase))
                nyWeeks.Add(wt);
        }

        var strictSchedule = new ScheduleDto
        {
            Id = "SCH-P22C-P1",
            RtmsScheduleId = 9101,
            Name = "Telecom Break Opener",
            ScheduleType = "Commercial",
            ClientName = "Telecom Corp",
            ProductName = "5G Fiber",
            ContractNumber = "CNT-9101",
            MediaId = "MED-P22C-AD1",
            StartDate = nyToday,
            EndDate = DateTime.UtcNow.AddDays(14).ToString("yyyy-MM-dd"),
            DaysOfWeek = nyDays,
            WeeksOfMonth = nyWeeks,
            HourPoints = new List<string> { "10:00", "10:05" },
            CompetitorGroup = "Telecom",
            ExclusivePriorityOne = true,
            Priority = 1,
            Status = "active"
        };
        await _repo.UpsertScheduleAsync(strictSchedule);

        // Seed 4 events showing every required execution status transition and a UTC timestamp converted to station-local (America/New_York = UTC-5 in Dec)
        var utc1500 = new DateTime(2026, 12, 11, 15, 0, 0, DateTimeKind.Utc);
        foreach (var ev in new[]
        {
            new ScheduleEventDto { Id = "EVT-P22C-SCH", ScheduleId = strictSchedule.Id, EventName = "Spot A (Scheduled)", EventType = "Commercial", ScheduledDate = nyToday, ScheduledTime = "10:00", ScheduledTimestampUtc = utc1500, Priority = 1, ExecutionStatus = PlaybackRecordStatus.Scheduled, Notes = "Upcoming pod" },
            new ScheduleEventDto { Id = "EVT-P22C-QUE", ScheduleId = strictSchedule.Id, EventName = "Spot B (Queued)", EventType = "Commercial", ScheduledDate = nyToday, ScheduledTime = "10:05", ScheduledTimestampUtc = utc1500.AddMinutes(5), Priority = 1, ExecutionStatus = PlaybackRecordStatus.Queued, Notes = "In live queue" },
            new ScheduleEventDto { Id = "EVT-P22C-MIS", ScheduleId = strictSchedule.Id, EventName = "Spot C (Missed)", EventType = "Commercial", ScheduledDate = nyToday, ScheduledTime = "09:00", ScheduledTimestampUtc = utc1500.AddHours(-1), Priority = 2, ExecutionStatus = PlaybackRecordStatus.Missed, Notes = "Grace window expired" },
            new ScheduleEventDto { Id = "EVT-P22C-PLY", ScheduleId = strictSchedule.Id, EventName = "Spot D (Played)", EventType = "Commercial", ScheduledDate = nyToday, ScheduledTime = "08:00", ScheduledTimestampUtc = utc1500.AddHours(-2), Priority = 1, ExecutionStatus = PlaybackRecordStatus.Completed, Notes = "Verified airplay" }
        })
        {
            await _repo.TryInsertOrGetScheduleEventAsync(ev);
        }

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

            // Pre-enqueue an RTMS-locked spot so we verify clock replace preserves RTMS commercial items
            await orchestrator.EnqueueItemInternalAsync(new QueueItemDto
            {
                Id = "Q-RTMS-LOCK-P22C",
                MediaId = "MED-P22C-AD1",
                MediaNumber = "ADV-2202",
                Title = "Telecom Locked Commercial",
                Artist = "Telecom Sponsor",
                CategoryName = "Advertisements",
                FilePath = wavAd,
                DurationMs = 15000,
                Source = PlaybackSourceType.CommercialBreak,
                ScheduleEventId = "EVT-P22C-QUE",
                ScheduleId = strictSchedule.Id,
                RtmsScheduleId = 9101,
                AddedBy = "RTMS_SCHEDULER"
            });

            await using var client = new KrystalPlayout.Desktop.StudioServiceClient(baseAddress);
            await client.ConnectAsync();

            // Verify Priority 1 conflict rule enforcement through client API (409 rejection for overlapping StrictExclusive P1)
            var overlappingP1 = new ScheduleDto
            {
                Id = "SCH-P22C-CONFLICT",
                Name = "Non-Competing Beverage Spot",
                ScheduleType = "Commercial",
                ClientName = "Beverage Brand",
                StartDate = nyToday,
                EndDate = DateTime.UtcNow.AddDays(14).ToString("yyyy-MM-dd"),
                DaysOfWeek = new List<string> { "Mon" },
                WeeksOfMonth = new List<string> { "3rd" },
                HourPoints = new List<string> { "10:00" },
                CompetitorGroup = "Beverages",
                Priority = 1,
                Status = "active"
            };
            var conflictResult = await client.SaveValidatedScheduleAsync(overlappingP1);
            Assert.False(conflictResult.Ok);
            Assert.Contains("Priority 1 Conflict", conflictResult.Message, StringComparison.OrdinalIgnoreCase);

            // Generate & replace queue with clock -> verifies Format Clock correspondence + RTMS protection
            var clockGenResult = await client.GenerateFormatClockLogWithResultAsync("CLK-P22C-1", loadToQueue: true, replaceQueue: true);
            Assert.True(clockGenResult.Ok);
            Assert.NotNull(clockGenResult.Data);
            Assert.True(clockGenResult.Data!.Ok);

            var tcs = new TaskCompletionSource<Exception?>();
            var staThread = new Thread(() =>
            {
                var dispatcher = System.Windows.Threading.Dispatcher.CurrentDispatcher;
                SynchronizationContext.SetSynchronizationContext(new System.Windows.Threading.DispatcherSynchronizationContext(dispatcher));
                if (System.Windows.Application.Current == null)
                {
                    if (System.Windows.Application.ResourceAssembly == null)
                        System.Windows.Application.ResourceAssembly = typeof(KrystalPlayout.Desktop.App).Assembly;
                    var wpfApp = new System.Windows.Application { ShutdownMode = System.Windows.ShutdownMode.OnExplicitShutdown };
                    wpfApp.Resources.MergedDictionaries.Add(new System.Windows.ResourceDictionary
                    {
                        Source = new Uri("/KrystalPlayout.Desktop;component/Themes/StudioTheme.xaml", UriKind.Relative)
                    });
                }
                _ = dispatcher.InvokeAsync(async () =>
                {
                    try
                    {
                        using var store = new KrystalPlayout.Desktop.StudioStateStore(client);
                        await store.RefreshAllAsync();

                        Assert.Equal("America/New_York", store.StationTimeZoneId);
                        Assert.Single(store.FormatClocks);

                        var schedulerWidget = new KrystalPlayout.Desktop.Controls.BroadcastSchedulerWidget();
                        var rtmsWidget = new KrystalPlayout.Desktop.Controls.BroadcastRtmsAdsWidget();
                        schedulerWidget.AttachStateStore(store);
                        rtmsWidget.AttachStateStore(store);

                        var hostWindow = new System.Windows.Window
                        {
                            Width = 1000,
                            Height = 760,
                            ShowInTaskbar = false,
                            WindowStyle = System.Windows.WindowStyle.None,
                            Left = -32000,
                            Top = -32000,
                            Content = new System.Windows.Controls.StackPanel
                            {
                                Children = { schedulerWidget, rtmsWidget }
                            }
                        };
                        hostWindow.Show();
                        hostWindow.UpdateLayout();

                        // Wait briefly for Dispatcher BeginInvoke UI bindings
                        await Task.Delay(120);

                        // 1. Scheduler exposes DaysOfWeek, WeeksOfMonth, and Priority 1 conflict rule
                        var schRows = schedulerWidget.SchedulesOverviewDataGrid.ItemsSource
                            .Cast<KrystalPlayout.Desktop.Controls.BroadcastSchedulerWidget.ScheduleOverviewRow>()
                            .ToList();
                        Assert.Single(schRows);
                        Assert.Contains("Mon", schRows[0].DaysSummary);
                        Assert.Contains("1st", schRows[0].WeeksSummary);
                        Assert.Contains("Strict Exclusive", schRows[0].ConflictSummary);
                        Assert.Contains("Telecom", schRows[0].ConflictSummary);

                        // 2. Materialized events show station-local NY time (15:00 UTC -> 10:00:00 EST) and distinct statuses
                        var evtRows = schedulerWidget.ScheduleEventsDataGrid.ItemsSource
                            .Cast<KrystalPlayout.Desktop.Controls.BroadcastSchedulerWidget.ScheduleEventRow>()
                            .ToList();
                        Assert.Equal(4, evtRows.Count);
                        var scheduledEvt = evtRows.First(r => r.Event.Id == "EVT-P22C-SCH");
                        Assert.Equal("10:00:00", scheduledEvt.StationLocalTime);
                        Assert.Equal("15:00:00", scheduledEvt.UtcTime);
                        Assert.Equal("Scheduled", scheduledEvt.StatusLabel);
                        Assert.Equal("Queued", evtRows.First(r => r.Event.Id == "EVT-P22C-QUE").StatusLabel);
                        Assert.Equal("Missed", evtRows.First(r => r.Event.Id == "EVT-P22C-MIS").StatusLabel);
                        Assert.Equal("Played", evtRows.First(r => r.Event.Id == "EVT-P22C-PLY").StatusLabel);

                        // Filter to Missed only
                        schedulerWidget.EventStatusFilterCombo.SelectedIndex = 3; // Missed
                        var missedFiltered = schedulerWidget.ScheduleEventsDataGrid.ItemsSource
                            .Cast<KrystalPlayout.Desktop.Controls.BroadcastSchedulerWidget.ScheduleEventRow>()
                            .ToList();
                        Assert.Single(missedFiltered);
                        Assert.Equal("EVT-P22C-MIS", missedFiltered[0].Event.Id);

                        // 3. Format Clock wheel & Queue correspondence
                        Assert.Contains("#1 Music", schedulerWidget.ClockSlotBreakdownText.Text);
                        Assert.Contains("[VT]", schedulerWidget.ClockSlotBreakdownText.Text);
                        Assert.Contains("Live Queue Match:", schedulerWidget.ClockQueueCorrespondenceText.Text);
                        Assert.DoesNotContain("0 item", schedulerWidget.ClockQueueCorrespondenceText.Text);
                        Assert.Contains(store.LiveQueue, q => q.Id == "Q-RTMS-LOCK-P22C");

                        // 4. RTMS Ads grid matches authoritative StudioStateStore
                        var rtmsSchRows = rtmsWidget.SchedulesDataGrid.ItemsSource
                            .Cast<KrystalPlayout.Desktop.Controls.BroadcastRtmsAdsWidget.RtmsScheduleRow>()
                            .ToList();
                        Assert.Single(rtmsSchRows);
                        Assert.Contains("Strict Exclusive", rtmsSchRows[0].ConflictSummary);
                        Assert.Equal("TZ: America/New_York", rtmsWidget.RtmsStationTzText.Text);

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

    [Fact]
    public async Task P22C_BroadcastLogs_CanonicalUtcPreservedStationLocalRenderedStatusDistinguishedDateFilteredAndCsvExported()
    {
        await _repo.InitializeDatabaseAsync();
        await _repo.SetSettingAsync("TimeZoneId", "America/New_York");

        var dec10Utc = new DateTime(2026, 12, 10, 23, 30, 0, DateTimeKind.Utc); // 18:30:00 in America/New_York
        var nov15Utc = new DateTime(2026, 11, 15, 16, 15, 0, DateTimeKind.Utc); // 11:15:00 in America/New_York

        await _repo.RecordPlaybackLogAsync(new PlaybackLogDto
        {
            Id = "LOG-P22C-PLAYED",
            MediaNumber = "ADV-3001",
            MediaTitle = "MTN Promo, \"Morning\" Spot",
            ClientName = "MTN Nigeria",
            ContractNumber = "CNT-3001",
            RtmsScheduleId = 501,
            StartedAtUtc = dec10Utc,
            EndedAtUtc = dec10Utc.AddSeconds(30),
            PlayedDurationMs = 30000,
            ExpectedDurationMs = 30000,
            CompletionStatus = PlaybackRecordStatus.Completed,
            PlaybackSource = PlaybackSourceType.CommercialBreak,
            OutputDevice = "VirtualBroadcastClock",
            SyncedToRtms = true
        }, enqueueRtmsSyncIfCommercial: false);
        await _repo.RecordPlaybackLogAsync(new PlaybackLogDto
        {
            Id = "LOG-P22C-PARTIAL",
            MediaNumber = "MUS-3002",
            MediaTitle = "Fade Out Early Track",
            MediaArtist = "Artist Alpha",
            StartedAtUtc = dec10Utc.AddMinutes(-10),
            EndedAtUtc = dec10Utc.AddMinutes(-9),
            PlayedDurationMs = 60000,
            ExpectedDurationMs = 180000,
            CompletionStatus = PlaybackRecordStatus.PartiallyPlayed,
            PlaybackSource = PlaybackSourceType.AutomatedPlaylist,
            OutputDevice = "VirtualBroadcastClock",
            SyncedToRtms = false
        }, enqueueRtmsSyncIfCommercial: false);
        await _repo.RecordPlaybackLogAsync(new PlaybackLogDto
        {
            Id = "LOG-P22C-MISSED",
            MediaNumber = "ADV-3003",
            MediaTitle = "Missed Grace Spot",
            ClientName = "Beta Client",
            StartedAtUtc = dec10Utc.AddMinutes(-20),
            ExpectedDurationMs = 30000,
            CompletionStatus = PlaybackRecordStatus.Missed,
            PlaybackSource = PlaybackSourceType.ScheduledEvent,
            OutputDevice = "VirtualBroadcastClock",
            ErrorMessage = "Missed grace window"
        }, enqueueRtmsSyncIfCommercial: false);
        await _repo.RecordPlaybackLogAsync(new PlaybackLogDto
        {
            Id = "LOG-P22C-FAILED",
            MediaNumber = "ADV-3004",
            MediaTitle = "Corrupt Spot Failed",
            ClientName = "Gamma Client",
            StartedAtUtc = dec10Utc.AddMinutes(-30),
            ExpectedDurationMs = 30000,
            CompletionStatus = PlaybackRecordStatus.Failed,
            PlaybackSource = PlaybackSourceType.CommercialBreak,
            OutputDevice = "VirtualBroadcastClock",
            ErrorMessage = "File decode failure"
        }, enqueueRtmsSyncIfCommercial: false);
        await _repo.RecordPlaybackLogAsync(new PlaybackLogDto
        {
            Id = "LOG-P22C-CANCELLED",
            MediaNumber = "JNG-3005",
            MediaTitle = "Cancelled Override Jingle",
            MediaArtist = "Station Imaging",
            StartedAtUtc = dec10Utc.AddMinutes(-40),
            ExpectedDurationMs = 15000,
            CompletionStatus = PlaybackRecordStatus.Cancelled,
            PlaybackSource = PlaybackSourceType.ScheduledEvent,
            OutputDevice = "VirtualBroadcastClock"
        }, enqueueRtmsSyncIfCommercial: false);
        await _repo.RecordPlaybackLogAsync(new PlaybackLogDto
        {
            Id = "LOG-P22C-HIST-NOV15",
            MediaNumber = "MUS-1999",
            MediaTitle = "Historical November Track",
            MediaArtist = "Legacy Artist",
            StartedAtUtc = nov15Utc,
            EndedAtUtc = nov15Utc.AddMinutes(3),
            PlayedDurationMs = 180000,
            ExpectedDurationMs = 180000,
            CompletionStatus = PlaybackRecordStatus.Completed,
            PlaybackSource = PlaybackSourceType.AutomatedPlaylist,
            OutputDevice = "VirtualBroadcastClock"
        }, enqueueRtmsSyncIfCommercial: false);

        await _repo.RecordActivityLogAsync(
            "STUDIO_OP",
            "Administrator",
            "SYNC",
            "Synced RTMS Commercial Schedules",
            "RTMS",
            "ACT-P22C-1");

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
            await app.Services.GetRequiredService<PlayoutOrchestrator>().InitializeAsync();

            await using var client = new KrystalPlayout.Desktop.StudioServiceClient(baseAddress);
            await client.ConnectAsync();

            var tcs = new TaskCompletionSource<Exception?>();
            var staThread = new Thread(() =>
            {
                var dispatcher = System.Windows.Threading.Dispatcher.CurrentDispatcher;
                SynchronizationContext.SetSynchronizationContext(new System.Windows.Threading.DispatcherSynchronizationContext(dispatcher));
                if (System.Windows.Application.Current == null)
                {
                    if (System.Windows.Application.ResourceAssembly == null)
                        System.Windows.Application.ResourceAssembly = typeof(KrystalPlayout.Desktop.App).Assembly;
                    var wpfApp = new System.Windows.Application { ShutdownMode = System.Windows.ShutdownMode.OnExplicitShutdown };
                    wpfApp.Resources.MergedDictionaries.Add(new System.Windows.ResourceDictionary
                    {
                        Source = new Uri("/KrystalPlayout.Desktop;component/Themes/StudioTheme.xaml", UriKind.Relative)
                    });
                }
                _ = dispatcher.InvokeAsync(async () =>
                {
                    try
                    {
                        using var store = new KrystalPlayout.Desktop.StudioStateStore(client);
                        await store.RefreshAllAsync();

                        var logsWidget = new KrystalPlayout.Desktop.Controls.BroadcastLogsWidget();
                        logsWidget.AttachStateStore(store);

                        var hostWindow = new System.Windows.Window
                        {
                            Width = 1000,
                            Height = 720,
                            ShowInTaskbar = false,
                            WindowStyle = System.Windows.WindowStyle.None,
                            Left = -32000,
                            Top = -32000,
                            Content = logsWidget
                        };
                        hostWindow.Show();
                        hostWindow.UpdateLayout();
                        await Task.Delay(120);

                        // 1. Activity Log converts CreatedAtUtc to configured Station Local (America/New_York)
                        var nyTz = TimeZoneInfo.FindSystemTimeZoneById("America/New_York");
                        var actRows = logsWidget.GetDisplayedActivityRows();
                        var actRow = actRows.First(r => r.Activity.Title.Contains("Synced RTMS Commercial Schedules"));
                        var expectedNyLocal = StationClock.TryResolveTimeZone("America/New_York", out var resolvedNy)
                            ? TimeZoneInfo.ConvertTimeFromUtc(DateTime.SpecifyKind(actRow.Activity.CreatedAtUtc, DateTimeKind.Utc), resolvedNy)
                            : DateTime.SpecifyKind(actRow.Activity.CreatedAtUtc, DateTimeKind.Utc);
                        Assert.Equal(expectedNyLocal.ToString("yyyy-MM-dd"), actRow.StationDate);
                        Assert.Equal(expectedNyLocal.ToString("HH:mm:ss"), actRow.StationTime);

                        // Switch to Playback Logs tab
                        logsWidget.ActivatePlaybackLogsTab();
                        var allPlayRows = logsWidget.GetDisplayedPlaybackRows();
                        Assert.True(allPlayRows.Count >= 6);

                        // 2. Canonical UTC preserved + Station-Local converted + All 5 outcomes distinguished
                        var playedRow = allPlayRows.First(r => r.Log.Id == "LOG-P22C-PLAYED");
                        Assert.Equal("2026-12-10 18:30:00", playedRow.StationLocalDisplay);
                        Assert.Equal("2026-12-10 23:30:00", playedRow.UtcTimestampDisplay);
                        Assert.Equal("Played", playedRow.StatusLabel);
                        Assert.True(playedRow.SyncedToRtms);

                        Assert.Equal("Partially Played", allPlayRows.First(r => r.Log.Id == "LOG-P22C-PARTIAL").StatusLabel);
                        Assert.Equal("Missed", allPlayRows.First(r => r.Log.Id == "LOG-P22C-MISSED").StatusLabel);
                        Assert.Equal("Failed", allPlayRows.First(r => r.Log.Id == "LOG-P22C-FAILED").StatusLabel);
                        Assert.Equal("Cancelled", allPlayRows.First(r => r.Log.Id == "LOG-P22C-CANCELLED").StatusLabel);

                        // 3. Outcome filter + Search filter + Active Tab CSV Export (RFC-4180 escaping)
                        logsWidget.PlaybackStatusFilterCombo.SelectedIndex = 1; // Played
                        logsWidget.ActivityLogSearchBox.Text = "CNT-3001";
                        var filteredRows = logsWidget.GetDisplayedPlaybackRows();
                        Assert.Single(filteredRows);
                        Assert.Equal("LOG-P22C-PLAYED", filteredRows[0].Log.Id);

                        var playbackCsv = logsWidget.BuildActiveTabCsvLines();
                        Assert.Equal(2, playbackCsv.Count);
                        Assert.Contains("StartedAtUtc", playbackCsv[0]);
                        Assert.Contains("StationLocalTime", playbackCsv[0]);
                        Assert.Contains("America/New_York", playbackCsv[1]);
                        Assert.Contains("2026-12-10T23:30:00", playbackCsv[1]);
                        Assert.Contains("\"MTN Promo, \"\"Morning\"\" Spot\"", playbackCsv[1]);

                        // 4. Historical Date Filter queries GetPlaybackLogsByDateAsync cleanly
                        logsWidget.ActivityLogSearchBox.Text = string.Empty;
                        logsWidget.PlaybackStatusFilterCombo.SelectedIndex = 0; // ALL
                        logsWidget.PlaybackDatePicker.SelectedDate = new DateTime(2026, 11, 15);
                        logsWidget.FilterByDateCheck.IsChecked = true;
                        await logsWidget.LoadFilteredPlaybackDateAsync();

                        var nov15Rows = logsWidget.GetDisplayedPlaybackRows();
                        Assert.Single(nov15Rows);
                        Assert.Equal("LOG-P22C-HIST-NOV15", nov15Rows[0].Log.Id);
                        Assert.Equal("2026-11-15 11:15:00", nov15Rows[0].StationLocalDisplay);
                        Assert.Equal("2026-11-15 16:15:00", nov15Rows[0].UtcTimestampDisplay);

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

    [Fact]
    public async Task P22A_MergedStationPlaylistsTabAndSafePerRowPlayTrigger()
    {
        await _repo.InitializeDatabaseAsync();
        string wav1 = Path.Combine(_tempDir, "pl_row1.wav");
        string wav2 = Path.Combine(_tempDir, "pl_row2.wav");
        string wav3 = Path.Combine(_tempDir, "pl_row3.wav");
        BroadcastTestSignalGenerator.GenerateWavSineFile(wav1, 20000, 440.0);
        BroadcastTestSignalGenerator.GenerateWavSineFile(wav2, 20000, 523.25);
        BroadcastTestSignalGenerator.GenerateWavSineFile(wav3, 20000, 659.25);

        await _repo.UpsertMediaItemAsync(new MediaItemDto { Id = "MED-PL-1", MediaNumber = "MUS-701", Title = "First Queued", Artist = "Artist 1", CategoryId = 1, FilePath = wav1, DurationMs = 20000 });
        await _repo.UpsertMediaItemAsync(new MediaItemDto { Id = "MED-PL-2", MediaNumber = "MUS-702", Title = "Second Activated", Artist = "Artist 2", CategoryId = 1, FilePath = wav2, DurationMs = 20000 });
        await _repo.UpsertMediaItemAsync(new MediaItemDto { Id = "MED-PL-3", MediaNumber = "MUS-703", Title = "Third Promoted", Artist = "Artist 3", CategoryId = 1, FilePath = wav3, DurationMs = 20000 });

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

            await orchestrator.EnqueueMediaAsync((await _repo.GetMediaByIdAsync("MED-PL-1"))!, PlaybackSourceType.LiveAssistManual, false, "TEST");
            await orchestrator.EnqueueMediaAsync((await _repo.GetMediaByIdAsync("MED-PL-2"))!, PlaybackSourceType.LiveAssistManual, false, "TEST");
            await orchestrator.EnqueueMediaAsync((await _repo.GetMediaByIdAsync("MED-PL-3"))!, PlaybackSourceType.LiveAssistManual, false, "TEST");

            await using var client = new KrystalPlayout.Desktop.StudioServiceClient(baseAddress);
            await client.ConnectAsync();

            var tcs = new TaskCompletionSource<Exception?>();
            var staThread = new Thread(() =>
            {
                var dispatcher = System.Windows.Threading.Dispatcher.CurrentDispatcher;
                SynchronizationContext.SetSynchronizationContext(new System.Windows.Threading.DispatcherSynchronizationContext(dispatcher));
                if (System.Windows.Application.Current == null)
                {
                    if (System.Windows.Application.ResourceAssembly == null)
                        System.Windows.Application.ResourceAssembly = typeof(KrystalPlayout.Desktop.App).Assembly;
                    var wpfApp = new System.Windows.Application { ShutdownMode = System.Windows.ShutdownMode.OnExplicitShutdown };
                    wpfApp.Resources.MergedDictionaries.Add(new System.Windows.ResourceDictionary
                    {
                        Source = new Uri("/KrystalPlayout.Desktop;component/Themes/StudioTheme.xaml", UriKind.Relative)
                    });
                }

                _ = dispatcher.InvokeAsync(async () =>
                {
                    try
                    {
                        using var store = new KrystalPlayout.Desktop.StudioStateStore(client);
                        await store.RefreshAllAsync();

                        var playlistWidget = new KrystalPlayout.Desktop.Controls.BroadcastPlaylistWidget();
                        playlistWidget.AttachStateStore(store);

                        var hostWindow = new System.Windows.Window
                        {
                            Width = 900,
                            Height = 620,
                            ShowInTaskbar = false,
                            WindowStyle = System.Windows.WindowStyle.None,
                            Left = -32000,
                            Top = -32000,
                            Content = playlistWidget
                        };
                        hostWindow.Show();
                        hostWindow.UpdateLayout();
                        await Task.Delay(120);

                        // 1. Live Air Log tab strip separates Templates into Quick Load menu + Manage Saved Playlists event
                        bool managePlaylistsTriggered = false;
                        playlistWidget.ManagePlaylistsRequested += () => managePlaylistsTriggered = true;
                        var quickMenu = playlistWidget.BuildQuickLoadPlaylistMenu();
                        Assert.Contains(quickMenu.Items.OfType<System.Windows.Controls.MenuItem>(),
                            m => m.Header?.ToString()?.Contains("Manage Saved Playlists", StringComparison.OrdinalIgnoreCase) == true);
                        var manageMenuItem = quickMenu.Items.OfType<System.Windows.Controls.MenuItem>()
                            .Last(m => m.Header?.ToString()?.Contains("Manage Saved Playlists", StringComparison.OrdinalIgnoreCase) == true);
                        manageMenuItem.RaiseEvent(new System.Windows.RoutedEventArgs(System.Windows.Controls.MenuItem.ClickEvent));
                        Assert.True(managePlaylistsTriggered);

                        // 2. Per-row Play button visibility & immediate play when Standby
                        var rows = playlistWidget.PlaylistGrid.ItemsSource
                            .Cast<KrystalPlayout.Desktop.Controls.PlaylistGridRow>()
                            .ToList();
                        var targetRow2 = rows.First(r => r.MediaId == "MED-PL-2");
                        Assert.True(targetRow2.CanTriggerPlay);
                        Assert.Equal(System.Windows.Visibility.Visible, targetRow2.PlayButtonVisibility);

                        var (playOk, _) = await playlistWidget.ActivateQueueRowPlaySafeAsync(targetRow2);
                        Assert.True(playOk);
                        await Task.Delay(180);
                        Assert.Equal("MED-PL-2", engine.CurrentItem?.MediaId);
                        Assert.Equal(PlaybackStatus.Playing, engine.Status);

                        // 3. Safe guard when already On-Air: choosing QueueNext promotes MED-PL-3 without cutting MED-PL-2
                        await store.RefreshAllAsync();
                        await Task.Delay(120);
                        rows = playlistWidget.PlaylistGrid.ItemsSource
                            .Cast<KrystalPlayout.Desktop.Controls.PlaylistGridRow>()
                            .ToList();
                        var activeRow = rows.FirstOrDefault(r => r.IsCurrentPlaying);
                        Assert.NotNull(activeRow);
                        Assert.False(activeRow!.CanTriggerPlay);
                        Assert.Equal(System.Windows.Visibility.Collapsed, activeRow.PlayButtonVisibility);

                        var targetRow3 = rows.First(r => r.MediaId == "MED-PL-3");
                        var (queueOk, _) = await playlistWidget.ActivateQueueRowPlaySafeAsync(
                            targetRow3,
                            KrystalPlayout.Desktop.Controls.OnAirInterruptChoice.QueueNext);
                        Assert.True(queueOk);
                        Assert.Equal("MED-PL-2", engine.CurrentItem?.MediaId); // still on air uninterrupted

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

    [Fact]
    public async Task P22C_StationTimezoneIsolation_WorkstationTimeDoesNotAffectStationDisplay()
    {
        await _repo.InitializeDatabaseAsync();
        await _repo.SetSettingAsync("TimeZoneId", "Pacific/Auckland");

        string wav1 = Path.Combine(_tempDir, "tz_iso_1.wav");
        BroadcastTestSignalGenerator.GenerateWavSineFile(wav1, 20000, 440.0);

        // 10:15 UTC on Dec 11 = 23:15 in Pacific/Auckland (UTC+13 NZDT), 05:15 in America/New_York (UTC-5 EST)
        var lastPlayedUtc = new DateTime(2026, 12, 11, 10, 15, 0, DateTimeKind.Utc);
        await _repo.UpsertMediaItemAsync(new MediaItemDto
        {
            Id = "MED-TZ-1",
            MediaNumber = "MUS-901",
            Title = "Station Clock Verification Track",
            Artist = "Clock Artist",
            CategoryId = 1,
            CategoryName = "Music",
            FilePath = wav1,
            DurationMs = 20000,
            CreatedAtUtc = lastPlayedUtc,
            UpdatedAtUtc = lastPlayedUtc
        });
        await _repo.RecordPlaybackLogAsync(new PlaybackLogDto
        {
            Id = "LOG-TZ-HIST",
            MediaId = "MED-TZ-1",
            MediaNumber = "MUS-901",
            MediaTitle = "Station Clock Verification Track",
            MediaArtist = "Clock Artist",
            MediaCategory = "Music",
            StartedAtUtc = lastPlayedUtc,
            EndedAtUtc = lastPlayedUtc.AddSeconds(20),
            PlayedDurationMs = 20000,
            ExpectedDurationMs = 20000,
            CompletionStatus = PlaybackRecordStatus.Completed,
            PlaybackSource = PlaybackSourceType.AutomatedPlaylist,
            OutputDevice = "VirtualBroadcastClock"
        }, enqueueRtmsSyncIfCommercial: false);

        // DTO default LastPlayedDisplay must remain UTC-grounded (no implicit workstation ToLocalTime)
        var rawQueueDto = new QueueItemDto { MediaId = "MED-TZ-1", Title = "Check", LastPlayedUtc = lastPlayedUtc };
        Assert.Equal("11 Dec 10:15 UTC", rawQueueDto.LastPlayedDisplay);
        var nzTz = TimeZoneInfo.FindSystemTimeZoneById("Pacific/Auckland");
        Assert.Equal("11 Dec 23:15", rawQueueDto.FormatLastPlayed(nzTz));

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
            Assert.Equal("Pacific/Auckland", orchestrator.StationClock.CurrentTimeZoneId);

            await orchestrator.EnqueueMediaAsync((await _repo.GetMediaByIdAsync("MED-TZ-1"))!, PlaybackSourceType.LiveAssistManual, false, "TZ_TEST");
            var expectedNzHourPrefix = orchestrator.StationClock.Now.Hour.ToString("00");
            var qSnap = await orchestrator.GetQueueSnapshotAsync();
            Assert.StartsWith(expectedNzHourPrefix, qSnap[0].EstimatedAirTime);

            await using var client = new KrystalPlayout.Desktop.StudioServiceClient(baseAddress);
            await client.ConnectAsync();

            var tcs = new TaskCompletionSource<Exception?>();
            var staThread = new Thread(() =>
            {
                var dispatcher = System.Windows.Threading.Dispatcher.CurrentDispatcher;
                SynchronizationContext.SetSynchronizationContext(new System.Windows.Threading.DispatcherSynchronizationContext(dispatcher));
                if (System.Windows.Application.Current == null)
                {
                    if (System.Windows.Application.ResourceAssembly == null)
                        System.Windows.Application.ResourceAssembly = typeof(KrystalPlayout.Desktop.App).Assembly;
                    var wpfApp = new System.Windows.Application { ShutdownMode = System.Windows.ShutdownMode.OnExplicitShutdown };
                    wpfApp.Resources.MergedDictionaries.Add(new System.Windows.ResourceDictionary
                    {
                        Source = new Uri("/KrystalPlayout.Desktop;component/Themes/StudioTheme.xaml", UriKind.Relative)
                    });
                }

                _ = dispatcher.InvokeAsync(async () =>
                {
                    try
                    {
                        using var store = new KrystalPlayout.Desktop.StudioStateStore(client);
                        await store.RefreshAllAsync();
                        Assert.Equal("Pacific/Auckland", store.StationTimeZoneId);

                        var playlistWidget = new KrystalPlayout.Desktop.Controls.BroadcastPlaylistWidget();
                        var mediaVaultWidget = new KrystalPlayout.Desktop.Controls.BroadcastMediaVaultWidget();
                        var libraryWidget = new KrystalPlayout.Desktop.Controls.BroadcastLibraryWidget();
                        playlistWidget.AttachStateStore(store);
                        mediaVaultWidget.AttachStateStore(store);
                        libraryWidget.AttachServiceClient(client, "KRYSTAL 99.5 FM", stateStore: store);

                        var hostWindow = new System.Windows.Window
                        {
                            Width = 980,
                            Height = 640,
                            ShowInTaskbar = false,
                            WindowStyle = System.Windows.WindowStyle.None,
                            Left = -32000,
                            Top = -32000,
                            Content = new System.Windows.Controls.StackPanel
                            {
                                Children = { playlistWidget, mediaVaultWidget }
                            }
                        };
                        hostWindow.Show();
                        hostWindow.UpdateLayout();
                        await Task.Delay(150);

                        // PlaylistGrid & MediaVault render Pacific/Auckland time (11 Dec 23:15), ignoring workstation timezone
                        var plRows = playlistWidget.PlaylistGrid.ItemsSource
                            .Cast<KrystalPlayout.Desktop.Controls.PlaylistGridRow>()
                            .ToList();
                        Assert.Equal("11 Dec 23:15", plRows.First(r => r.MediaId == "MED-TZ-1").LastPlayedDisplay);

                        var mvObj = mediaVaultWidget.MediaLibraryDataGrid.ItemsSource.Cast<object>().First();
                        string? mvLastPlayed = mvObj.GetType().GetProperty("LastPlayedDisplay")?.GetValue(mvObj) as string;
                        Assert.Equal("11 Dec 23:15", mvLastPlayed);

                        // Switch live station timezone to America/New_York -> immediate update to 11 Dec 05:15
                        Assert.True(store.SetStationTimeZone("America/New_York"));
                        await Task.Delay(150);

                        plRows = playlistWidget.PlaylistGrid.ItemsSource
                            .Cast<KrystalPlayout.Desktop.Controls.PlaylistGridRow>()
                            .ToList();
                        Assert.Equal("11 Dec 05:15", plRows.First(r => r.MediaId == "MED-TZ-1").LastPlayedDisplay);
                        var mvObjNy = mediaVaultWidget.MediaLibraryDataGrid.ItemsSource.Cast<object>().First();
                        string? mvLastPlayedNy = mvObjNy.GetType().GetProperty("LastPlayedDisplay")?.GetValue(mvObjNy) as string;
                        Assert.Equal("11 Dec 05:15", mvLastPlayedNy);

                        // Storage remains canonical UTC
                        var persistedMedia = await _repo.GetMediaByIdAsync("MED-TZ-1");
                        Assert.Equal(lastPlayedUtc, persistedMedia!.LastPlayedUtc);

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

    [Fact]
    public async Task P22C_ModalWorkflowVerification_ScheduleAndFormatClockDialogs()
    {
        await _repo.InitializeDatabaseAsync();
        await _repo.SetSettingAsync("TimeZoneId", "America/New_York");

        string wavMusic = Path.Combine(_tempDir, "modal_mus.wav");
        BroadcastTestSignalGenerator.GenerateWavSineFile(wavMusic, 20000, 440.0);
        await _repo.UpsertMediaItemAsync(new MediaItemDto
        {
            Id = "MED-MOD-1",
            MediaNumber = "MUS-801",
            Title = "Modal Audio Asset",
            Artist = "Modal Artist",
            CategoryId = 1,
            FilePath = wavMusic,
            DurationMs = 20000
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
            await app.Services.GetRequiredService<PlayoutOrchestrator>().InitializeAsync();

            await using var client = new KrystalPlayout.Desktop.StudioServiceClient(baseAddress);
            await client.ConnectAsync();

            var tcs = new TaskCompletionSource<Exception?>();
            var staThread = new Thread(() =>
            {
                var dispatcher = System.Windows.Threading.Dispatcher.CurrentDispatcher;
                SynchronizationContext.SetSynchronizationContext(new System.Windows.Threading.DispatcherSynchronizationContext(dispatcher));
                if (System.Windows.Application.Current == null)
                {
                    if (System.Windows.Application.ResourceAssembly == null)
                        System.Windows.Application.ResourceAssembly = typeof(KrystalPlayout.Desktop.App).Assembly;
                    var wpfApp = new System.Windows.Application { ShutdownMode = System.Windows.ShutdownMode.OnExplicitShutdown };
                    wpfApp.Resources.MergedDictionaries.Add(new System.Windows.ResourceDictionary
                    {
                        Source = new Uri("/KrystalPlayout.Desktop;component/Themes/StudioTheme.xaml", UriKind.Relative)
                    });
                }

                _ = dispatcher.InvokeAsync(async () =>
                {
                    try
                    {
                        using var store = new KrystalPlayout.Desktop.StudioStateStore(client);
                        await store.RefreshAllAsync();

                        // 1. ScheduleEditorDialog CREATE
                        var createDlg = new KrystalPlayout.Desktop.ScheduleEditorDialog(store, existing: null, defaultScheduleType: "Commercial");
                        createDlg.Left = -32000; createDlg.Top = -32000; createDlg.Show();
                        createDlg._nameBox.Text = "Strict Exclusive Telecom Pod";
                        createDlg._clientBox.Text = "Telecom Giant";
                        createDlg._hourPointsBox.Text = "11:30";
                        foreach (var cb in createDlg._dayChecks.Values) cb.IsChecked = false;
                        createDlg._dayChecks["Tue"].IsChecked = true;
                        createDlg._dayChecks["Thu"].IsChecked = true;
                        createDlg._weekChecks["2nd"].IsChecked = true;
                        createDlg._weekChecks["4th"].IsChecked = true;
                        createDlg._priorityCombo.SelectedItem = "1";
                        createDlg._competitorGroupBox.Text = "Telecom";
                        createDlg._strictExclusiveCheck.IsChecked = true;

                        bool createdOk = await createDlg.TrySaveAsync();
                        Assert.True(createdOk);
                        Assert.NotNull(createDlg.SavedSchedule);
                        Assert.Contains(store.Schedules, s => s.Id == createDlg.SavedSchedule!.Id && s.ExclusivePriorityOne);

                        // 2. ScheduleEditorDialog HTTP 409 CONFLICT -> preserves all entered form values
                        var conflictDlg = new KrystalPlayout.Desktop.ScheduleEditorDialog(store, existing: null, defaultScheduleType: "Commercial");
                        conflictDlg.Left = -32000; conflictDlg.Top = -32000; conflictDlg.Show();
                        conflictDlg._nameBox.Text = "Overlapping Beverage Spot";
                        conflictDlg._hourPointsBox.Text = "11:30";
                        foreach (var cb in conflictDlg._dayChecks.Values) cb.IsChecked = false;
                        conflictDlg._dayChecks["Tue"].IsChecked = true;
                        conflictDlg._weekChecks["2nd"].IsChecked = true;
                        conflictDlg._priorityCombo.SelectedItem = "1";
                        conflictDlg._competitorGroupBox.Text = "Beverages";
                        conflictDlg._strictExclusiveCheck.IsChecked = false;

                        bool conflictOk = await conflictDlg.TrySaveAsync();
                        Assert.False(conflictOk);
                        Assert.Null(conflictDlg.SavedSchedule);
                        Assert.Equal(System.Windows.Visibility.Visible, conflictDlg._validationBanner.Visibility);
                        Assert.Contains("Priority 1 Conflict", conflictDlg._validationBanner.Text);
                        Assert.Equal("Overlapping Beverage Spot", conflictDlg._nameBox.Text);
                        Assert.Equal("11:30", conflictDlg._hourPointsBox.Text);
                        Assert.Equal("Beverages", conflictDlg._competitorGroupBox.Text);
                        Assert.True(conflictDlg._dayChecks["Tue"].IsChecked);
                        Assert.True(conflictDlg._weekChecks["2nd"].IsChecked);
                        conflictDlg.Close();

                        // 3. ScheduleEditorDialog EDIT existing schedule
                        var editDlg = new KrystalPlayout.Desktop.ScheduleEditorDialog(store, existing: createDlg.SavedSchedule, defaultScheduleType: "Commercial");
                        editDlg.Left = -32000; editDlg.Top = -32000; editDlg.Show();
                        Assert.Equal("Strict Exclusive Telecom Pod", editDlg._nameBox.Text);
                        Assert.True(editDlg._dayChecks["Tue"].IsChecked);
                        Assert.True(editDlg._weekChecks["2nd"].IsChecked);
                        editDlg._nameBox.Text = "Strict Telecom Pod Edited";
                        editDlg._dayChecks["Fri"].IsChecked = true;
                        bool editOk = await editDlg.TrySaveAsync();
                        Assert.True(editOk);
                        var updatedSched = (await client.GetSchedulesAsync()).First(s => s.Id == createDlg.SavedSchedule!.Id);
                        Assert.Equal("Strict Telecom Pod Edited", updatedSched.Name);
                        Assert.Contains("Fri", updatedSched.DaysOfWeek);

                        // 4. FormatClockEditorDialog CREATE + segment add / reorder / remove + EDIT + persistence
                        var clkCreate = new KrystalPlayout.Desktop.FormatClockEditorDialog(store, existing: null);
                        clkCreate.Left = -32000; clkCreate.Top = -32000; clkCreate.Show();
                        clkCreate._nameBox.Text = "Evening Rotation Wheel";
                        clkCreate._durationBox.Text = "45";
                        clkCreate._artistSepBox.Text = "45";
                        clkCreate._titleSepBox.Text = "90";
                        int initialSlots = clkCreate._slots.Count; // 2 default slots: Music, Jingles
                        clkCreate._slotTypeCombo.SelectedItem = "VoiceTrack";
                        clkCreate.AddSlot(); // slot #3 VoiceTrack
                        clkCreate._slotTypeCombo.SelectedItem = "Category";
                        clkCreate.AddSlot(); // slot #4 Music
                        Assert.Equal(initialSlots + 2, clkCreate._slots.Count);

                        // Move last slot (#4) up above #3 -> becomes #3
                        clkCreate._slotsListBox.SelectedIndex = 3;
                        clkCreate.MoveSelectedSlot(-1);
                        Assert.Equal("Category", clkCreate._slots[2].SlotType);
                        Assert.Equal(3, clkCreate._slots[2].SlotOrder);

                        // Remove slot #2 (Jingles) and verify renumbering 1..3
                        clkCreate._slotsListBox.SelectedIndex = 1;
                        clkCreate.RemoveSelectedSlot();
                        Assert.Equal(3, clkCreate._slots.Count);
                        Assert.Equal(new[] { 1, 2, 3 }, clkCreate._slots.Select(s => s.SlotOrder).ToArray());

                        bool clkSaved = await clkCreate.TrySaveAsync();
                        Assert.True(clkSaved);
                        Assert.NotNull(clkCreate.SavedClock);

                        var persistedClk = (await client.GetFormatClocksAsync()).First(c => c.Id == clkCreate.SavedClock!.Id);
                        Assert.Equal("Evening Rotation Wheel", persistedClk.Name);
                        Assert.Equal(45, persistedClk.TargetDurationMinutes);
                        Assert.Equal(3, persistedClk.Slots.Count);

                        // Edit saved Format Clock & persist changes
                        var clkEdit = new KrystalPlayout.Desktop.FormatClockEditorDialog(store, existing: persistedClk);
                        clkEdit.Left = -32000; clkEdit.Top = -32000; clkEdit.Show();
                        clkEdit._artistSepBox.Text = "50";
                        clkEdit.AddSlot();
                        bool clkEdited = await clkEdit.TrySaveAsync();
                        Assert.True(clkEdited);
                        var reLoadedClk = (await client.GetFormatClocksAsync()).First(c => c.Id == persistedClk.Id);
                        Assert.Equal(50, reLoadedClk.ArtistSeparationMinutes);
                        Assert.Equal(4, reLoadedClk.Slots.Count);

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

    [Fact]
    public async Task P22C_FormatClockQueueReplacement_ProtectsPlayingAndRtmsRemovesOldClockOrdersNewNoDuplicates()
    {
        await _repo.InitializeDatabaseAsync();
        string wavPlaying = Path.Combine(_tempDir, "fc_playing.wav");
        string wavMusicA = Path.Combine(_tempDir, "fc_mus_a.wav");
        string wavMusicB = Path.Combine(_tempDir, "fc_mus_b.wav");
        string wavAd = Path.Combine(_tempDir, "fc_ad.wav");
        BroadcastTestSignalGenerator.GenerateWavSineFile(wavPlaying, 30000, 440.0);
        BroadcastTestSignalGenerator.GenerateWavSineFile(wavMusicA, 25000, 523.25);
        BroadcastTestSignalGenerator.GenerateWavSineFile(wavMusicB, 25000, 587.33);
        BroadcastTestSignalGenerator.GenerateWavSineFile(wavAd, 15000, 659.25);

        await _repo.UpsertMediaItemAsync(new MediaItemDto { Id = "MED-FC-AIR", MediaNumber = "MUS-1", Title = "Currently Airing Track", Artist = "Live Band", CategoryId = 1, FilePath = wavPlaying, DurationMs = 30000 });
        await _repo.UpsertMediaItemAsync(new MediaItemDto { Id = "MED-FC-A", MediaNumber = "MUS-2", Title = "Clock Song Alpha", Artist = "Artist A", CategoryId = 1, FilePath = wavMusicA, DurationMs = 25000 });
        await _repo.UpsertMediaItemAsync(new MediaItemDto { Id = "MED-FC-B", MediaNumber = "MUS-3", Title = "Clock Song Beta", Artist = "Artist B", CategoryId = 1, FilePath = wavMusicB, DurationMs = 25000 });
        await _repo.UpsertMediaItemAsync(new MediaItemDto { Id = "MED-FC-AD", MediaNumber = "ADV-9", Title = "RTMS Protected Spot", Artist = "Sponsor", CategoryId = 2, FilePath = wavAd, DurationMs = 15000 });

        var newClock = new FormatClockDto
        {
            Id = "CLK-REPLACE-TEST",
            Name = "Clean Replacement Hour",
            TargetDurationMinutes = 5,
            ArtistSeparationMinutes = 30,
            TitleSeparationMinutes = 60,
            Slots = new List<FormatClockSlotDto>
            {
                new() { ClockId = "CLK-REPLACE-TEST", SlotOrder = 1, CategoryId = 1, CategoryName = "Music", SlotType = "Category", CrossfadeMs = 1500 },
                new() { ClockId = "CLK-REPLACE-TEST", SlotOrder = 2, CategoryId = 10, CategoryName = "Voice Tracks", SlotType = "VoiceTrack", CrossfadeMs = 1000 }
            }
        };
        await _repo.SaveFormatClockAsync(newClock);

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

            await using var client = new KrystalPlayout.Desktop.StudioServiceClient(baseAddress);
            await client.ConnectAsync();

            // 1. Start playing anchor track on-air
            await orchestrator.EnqueueMediaAsync((await _repo.GetMediaByIdAsync("MED-FC-AIR"))!, PlaybackSourceType.LiveAssistManual, false, "AIR_SEED");
            await client.PlayWithResultAsync();
            await Task.Delay(250);
            Assert.Equal(PlaybackStatus.Playing, engine.Status);
            Assert.Equal("MED-FC-AIR", engine.CurrentItem?.MediaId);

            // 2. Populate queue with old generated clock item + RTMS-locked ad + unlocked manual track
            await orchestrator.EnqueueItemInternalAsync(new QueueItemDto
            {
                Id = "Q-OLD-CLK-1",
                MediaId = "MED-FC-A",
                Title = "Stale Generated Track",
                FilePath = wavMusicA,
                DurationMs = 25000,
                Source = PlaybackSourceType.AutomatedPlaylist,
                AddedBy = "CLOCK:Previous Hour"
            });
            await orchestrator.EnqueueItemInternalAsync(new QueueItemDto
            {
                Id = "Q-RTMS-KEEP-1",
                MediaId = "MED-FC-AD",
                Title = "RTMS Protected Spot",
                FilePath = wavAd,
                DurationMs = 15000,
                Source = PlaybackSourceType.CommercialBreak,
                ScheduleEventId = "EVT-RTMS-KEEP",
                RtmsScheduleId = 888,
                AddedBy = "RTMS_SCHEDULER"
            });
            await orchestrator.EnqueueItemInternalAsync(new QueueItemDto
            {
                Id = "Q-OLD-REG-1",
                MediaId = "MED-FC-B",
                Title = "Unlocked Old Queue Item",
                FilePath = wavMusicB,
                DurationMs = 25000,
                Source = PlaybackSourceType.LiveAssistManual,
                AddedBy = "OPERATOR"
            });

            // 3. Replace queue with newly generated clock log
            var genRes = await client.GenerateFormatClockLogWithResultAsync("CLK-REPLACE-TEST", loadToQueue: true, replaceQueue: true);
            Assert.True(genRes.Ok);
            Assert.NotNull(genRes.Data);
            Assert.True(genRes.Data!.Ok);
            Assert.NotEmpty(genRes.Data.Items);

            // Playing item remains actively on air untouched
            Assert.Equal(PlaybackStatus.Playing, engine.Status);
            Assert.Equal("MED-FC-AIR", engine.CurrentItem?.MediaId);

            var finalQueue = await client.GetQueueAsync();

            // RTMS-locked item remains protected at head of remaining queue, old unlocked/clock items removed
            Assert.Contains(finalQueue, q => q.Id == "Q-RTMS-KEEP-1");
            Assert.DoesNotContain(finalQueue, q => q.Id == "Q-OLD-CLK-1");
            Assert.DoesNotContain(finalQueue, q => q.Id == "Q-OLD-REG-1");

            // New clock items appear in exact generated order & contiguous Positions with no duplicate IDs
            var expectedNewIds = genRes.Data.Items.Select(i => i.Id).ToList();
            var actualNewItems = finalQueue.Where(q => q.AddedBy == "CLOCK:Clean Replacement Hour").ToList();
            Assert.Equal(expectedNewIds, actualNewItems.Select(q => q.Id).ToList());
            Assert.Equal(finalQueue.Select(q => q.Id).Distinct().Count(), finalQueue.Count);
            Assert.Equal(Enumerable.Range(1, finalQueue.Count).ToList(), finalQueue.Select(q => q.Position).ToList());

            await client.StopWithResultAsync(0);
        }
        finally
        {
            await app.StopAsync();
        }
    }

    [Fact]
    public async Task AudioEditor_RestrictionDateTimeConversion_UsesStationTimezoneIndependentOfWorkstationClock()
    {
        // 1. Direct static conversion under non-workstation station timezones (Dec 20, 2026: NY = UTC-5, Auckland = UTC+13)
        var nyStartUtc = KrystalPlayout.Desktop.Controls.BroadcastAudioEditorWidget.CombineLocalDateAndTimeToUtc(
            new DateTime(2026, 12, 20), "08:30", defaultEndOfDay: false, stationTimeZoneId: "America/New_York");
        var nzStartUtc = KrystalPlayout.Desktop.Controls.BroadcastAudioEditorWidget.CombineLocalDateAndTimeToUtc(
            new DateTime(2026, 12, 20), "08:30", defaultEndOfDay: false, stationTimeZoneId: "Pacific/Auckland");

        Assert.NotNull(nyStartUtc);
        Assert.NotNull(nzStartUtc);
        Assert.Equal(DateTimeKind.Utc, nyStartUtc!.Value.Kind);
        Assert.Equal(DateTimeKind.Utc, nzStartUtc!.Value.Kind);
        Assert.Equal(new DateTime(2026, 12, 20, 13, 30, 0, DateTimeKind.Utc), nyStartUtc.Value);
        Assert.Equal(new DateTime(2026, 12, 19, 19, 30, 0, DateTimeKind.Utc), nzStartUtc.Value);

        // 2. End-to-end persistence check: saving restriction via BroadcastAudioEditorWidget with StudioStateStore in Pacific/Auckland
        await _repo.InitializeDatabaseAsync();
        await _repo.SetSettingAsync("TimeZoneId", "Pacific/Auckland");

        string wavPath = Path.Combine(_tempDir, "ae_tz_rest.wav");
        BroadcastTestSignalGenerator.GenerateWavSineFile(wavPath, 15000, 440.0);
        await _repo.UpsertMediaItemAsync(new MediaItemDto
        {
            Id = "MED-AE-TZ-1",
            MediaNumber = "MUS-990",
            Title = "Audio Editor Restriction Asset",
            Artist = "TZ Test",
            CategoryId = 1,
            CategoryName = "Music",
            FilePath = wavPath,
            DurationMs = 15000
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
            await app.Services.GetRequiredService<PlayoutOrchestrator>().InitializeAsync();

            await using var client = new KrystalPlayout.Desktop.StudioServiceClient(baseAddress);
            await client.ConnectAsync();

            var tcs = new TaskCompletionSource<Exception?>();
            var staThread = new Thread(() =>
            {
                var dispatcher = System.Windows.Threading.Dispatcher.CurrentDispatcher;
                SynchronizationContext.SetSynchronizationContext(new System.Windows.Threading.DispatcherSynchronizationContext(dispatcher));
                if (System.Windows.Application.Current == null)
                {
                    if (System.Windows.Application.ResourceAssembly == null)
                        System.Windows.Application.ResourceAssembly = typeof(KrystalPlayout.Desktop.App).Assembly;
                    var wpfApp = new System.Windows.Application { ShutdownMode = System.Windows.ShutdownMode.OnExplicitShutdown };
                    wpfApp.Resources.MergedDictionaries.Add(new System.Windows.ResourceDictionary
                    {
                        Source = new Uri("/KrystalPlayout.Desktop;component/Themes/StudioTheme.xaml", UriKind.Relative)
                    });
                }

                _ = dispatcher.InvokeAsync(async () =>
                {
                    try
                    {
                        using var store = new KrystalPlayout.Desktop.StudioStateStore(client);
                        await store.RefreshAllAsync();
                        Assert.Equal("Pacific/Auckland", store.StationTimeZoneId);

                        var editor = new KrystalPlayout.Desktop.Controls.BroadcastAudioEditorWidget();
                        editor.AttachStateStore(store);
                        await editor.LoadExistingAssetAsync("MED-AE-TZ-1");

                        editor.RestStartDatePicker.SelectedDate = new DateTime(2026, 12, 20);
                        editor.RestStartTimeBox.Text = "08:30";
                        editor.RestEndDatePicker.SelectedDate = new DateTime(2026, 12, 21);
                        editor.RestEndTimeBox.Text = "23:45";

                        // Invoke SaveBtn click handler directly via internal helper / Save path
                        var saveMethod = typeof(KrystalPlayout.Desktop.Controls.BroadcastAudioEditorWidget)
                            .GetMethod("SaveBtn_Click", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic);
                        Assert.NotNull(saveMethod);
                        saveMethod!.Invoke(editor, new object[] { editor, new System.Windows.RoutedEventArgs() });

                        MediaItemDto? persisted = null;
                        for (int attempt = 0; attempt < 40; attempt++)
                        {
                            await Task.Delay(75);
                            persisted = await _repo.GetMediaByIdAsync("MED-AE-TZ-1");
                            if (persisted?.StartDateUtc != null)
                                break;
                        }
                        Assert.NotNull(persisted);
                        // 08:30 NZDT (UTC+13) on Dec 20 = 19:30 UTC Dec 19; 23:45 NZDT on Dec 21 = 10:45 UTC Dec 21
                        Assert.Equal(new DateTime(2026, 12, 19, 19, 30, 0, DateTimeKind.Utc), persisted!.StartDateUtc);
                        Assert.Equal(new DateTime(2026, 12, 21, 10, 45, 0, DateTimeKind.Utc), persisted.StopDateUtc);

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

    [Fact]
    public async Task Step1_RtmsReconciliation_HandlesDeletePauseTimeEditExceptionsAndProtectsOnFailure()
    {
        await _repo.InitializeDatabaseAsync();
        string wavDir = Path.Combine(_tempDir, "rtms_media");
        Directory.CreateDirectory(wavDir);
        string wavSong = Path.Combine(_tempDir, "song.wav");
        string wavAd1 = Path.Combine(wavDir, "ADV-101_101.wav");
        string wavAd2 = Path.Combine(wavDir, "ADV-102_102.wav");
        string wavAd3 = Path.Combine(wavDir, "ADV-103_103.wav");
        BroadcastTestSignalGenerator.GenerateWavSineFile(wavSong, 4000, 440.0);
        BroadcastTestSignalGenerator.GenerateWavSineFile(wavAd1, 2000, 550.0);
        BroadcastTestSignalGenerator.GenerateWavSineFile(wavAd2, 2000, 660.0);
        BroadcastTestSignalGenerator.GenerateWavSineFile(wavAd3, 2000, 770.0);

        await _repo.UpsertMediaItemAsync(new MediaItemDto { Id = "MED-MANUAL", MediaNumber = "MUS-1", Title = "Manual Track", CategoryId = 1, FilePath = wavSong, DurationMs = 4000 });
        await _repo.UpsertMediaItemAsync(new MediaItemDto { Id = "MED-LOCAL", MediaNumber = "PRG-1", Title = "Local Programme", CategoryId = 6, FilePath = wavSong, DurationMs = 4000 });
        await _repo.UpsertScheduleAsync(new ScheduleDto { Id = "LOCAL-PROG-1", Name = "Local Noon", ScheduleType = "Programme", MediaId = "MED-LOCAL", StartDate = "2026-12-01", EndDate = "2026-12-31", HourPoints = new() { "12:00" }, Status = "active" });

        await using var engine = new NaudioBroadcastEngine { SimulationSpeedFactor = 1.0 };
        await engine.InitializeAsync(new AudioDeviceDto { DriverType = AudioDriverType.VirtualBroadcastClock });
        var clock = new StationClock("Africa/Lagos");
        var evaluator = new BroadcastScheduleEvaluator(_repo, clock);
        using var orchestrator = new PlayoutOrchestrator(engine, _repo, evaluator, stationClock: clock);
        await orchestrator.InitializeAsync();

        string today = clock.TodayDateString;
        string mode = "INITIAL";

        using var httpClient = new HttpClient(new MockRtmsHttpMessageHandler(req =>
        {
            string path = req.RequestUri!.AbsolutePath;
            if (path.EndsWith("/health"))
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("{\"ok\":true}", Encoding.UTF8, "application/json") };
            if (path.EndsWith("/station-settings"))
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("{\"data\":{\"timezone\":\"Africa/Lagos\"}}", Encoding.UTF8, "application/json") };
            if (path.EndsWith("/media/101/download"))
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(File.ReadAllBytes(wavAd1)) };
            if (path.EndsWith("/media/102/download"))
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(File.ReadAllBytes(wavAd2)) };
            if (path.EndsWith("/media/103/download"))
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(File.ReadAllBytes(wavAd3)) };
            if (path.EndsWith("/schedules"))
            {
                return mode switch
                {
                    "AUTH_401" => new HttpResponseMessage(HttpStatusCode.Unauthorized),
                    "TIMEOUT" => throw new TaskCanceledException("Simulated RTMS timeout"),
                    "PARTIAL_PAGINATED" => new HttpResponseMessage(HttpStatusCode.OK)
                    {
                        Content = new StringContent("{\"data\":[{\"id\":102,\"product_name\":\"Ad 102\"}],\"next_page_url\":\"http://rtms/api/schedules?page=2\"}", Encoding.UTF8, "application/json")
                    },
                    "DELETE_101_PAUSE_102_ADD_103" => new HttpResponseMessage(HttpStatusCode.OK)
                    {
                        Content = new StringContent(JsonSerializer.Serialize(new
                        {
                            data = new object[]
                            {
                                new { id = 102, product_name = "Ad 102 Paused", media_number = "ADV-102", media_id = 102, start_date = today, end_date = today, priority = 2, status = "paused", days_of_week = new[] { "Mon", "Tue", "Wed", "Thu", "Fri", "Sat", "Sun" }, hour_points = new[] { "11:00" }, media = new { filename = "ADV-102_102.wav" } },
                                new { id = 103, product_name = "Ad 103 New", media_number = "ADV-103", media_id = 103, start_date = today, end_date = today, priority = 1, status = "active", days_of_week = new[] { "Mon", "Tue", "Wed", "Thu", "Fri", "Sat", "Sun" }, hour_points = new[] { "15:00", "16:00" }, exceptions = new object[] { new { id = 9, exception_date = today, type = "cancel", original_time = "16:00" } }, media = new { filename = "ADV-103_103.wav" } }
                            }
                        }), Encoding.UTF8, "application/json")
                    },
                    _ => new HttpResponseMessage(HttpStatusCode.OK)
                    {
                        Content = new StringContent(JsonSerializer.Serialize(new
                        {
                            data = new object[]
                            {
                                new { id = 101, product_name = "Ad 101", media_number = "ADV-101", media_id = 101, start_date = today, end_date = today, priority = 1, status = "active", days_of_week = new[] { "Mon", "Tue", "Wed", "Thu", "Fri", "Sat", "Sun" }, hour_points = new[] { "10:00", "14:00" }, media = new { filename = "ADV-101_101.wav" } },
                                new { id = 102, product_name = "Ad 102", media_number = "ADV-102", media_id = 102, start_date = today, end_date = today, priority = 2, status = "active", days_of_week = new[] { "Mon", "Tue", "Wed", "Thu", "Fri", "Sat", "Sun" }, hour_points = new[] { "11:00" }, media = new { filename = "ADV-102_102.wav" } }
                            }
                        }), Encoding.UTF8, "application/json")
                    }
                };
            }
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("{}", Encoding.UTF8, "application/json") };
        }));

        var rtms = new RtmsIntegrationAdapter(httpClient, _repo, wavDir, clock);
        var s1 = await rtms.SynchronizeAsync();
        Assert.True(s1.Success);
        await evaluator.MaterializeDailyScheduleEventsAsync(clock.Now);

        // Seed completed historical log & event on #101, plus promoted future queue entry for #101 14:00, plus manual + local + VT queue items
        string ev101CompletedId = $"EV-RTMS-SCH-101-{today.Replace("-", "")}-1000";
        string ev101QueuedId = $"EV-RTMS-SCH-101-{today.Replace("-", "")}-1400";
        await _repo.UpdateScheduleEventStatusAsync(ev101CompletedId, PlaybackRecordStatus.Completed, "LOG-101-DONE", "Aired cleanly");
        await _repo.UpdateScheduleEventStatusAsync(ev101QueuedId, PlaybackRecordStatus.Queued, null, "Promoted");
        await _repo.RecordPlaybackLogAsync(new PlaybackLogDto
        {
            Id = "LOG-101-DONE",
            MediaId = "RTMS-MED-101",
            MediaTitle = "Ad 101",
            MediaCategory = "Advertisements",
            ScheduleId = "RTMS-SCH-101",
            ScheduleEventId = ev101CompletedId,
            RtmsScheduleId = 101,
            StartedAtUtc = DateTime.UtcNow.AddHours(-1),
            EndedAtUtc = DateTime.UtcNow.AddHours(-1).AddSeconds(30),
            PlayedDurationMs = 30000,
            ExpectedDurationMs = 30000,
            CompletionStatus = PlaybackRecordStatus.Completed,
            PlaybackSource = PlaybackSourceType.CommercialBreak,
            SyncedToRtms = true
        }, enqueueRtmsSyncIfCommercial: false);

        await orchestrator.EnqueueItemInternalAsync(new QueueItemDto { Id = "Q-RTMS-101-14", MediaId = "RTMS-MED-101", Title = "Ad 101 14:00", FilePath = wavAd1, Source = PlaybackSourceType.CommercialBreak, ScheduleId = "RTMS-SCH-101", ScheduleEventId = ev101QueuedId, RtmsScheduleId = 101, LockKind = QueueLockKind.RtmsCommercialLocked });
        await orchestrator.EnqueueItemInternalAsync(new QueueItemDto { Id = "Q-MAN-KEEP", MediaId = "MED-MANUAL", Title = "Manual Keep", FilePath = wavSong, Source = PlaybackSourceType.LiveAssistManual, AddedBy = "OPERATOR" });
        await orchestrator.EnqueueItemInternalAsync(new QueueItemDto { Id = "Q-LOC-KEEP", MediaId = "MED-LOCAL", Title = "Local Keep", FilePath = wavSong, Source = PlaybackSourceType.ScheduledEvent, ScheduleId = "LOCAL-PROG-1", ScheduleEventId = "EV-LOC-KEEP", LockKind = QueueLockKind.LocalScheduled });
        await orchestrator.EnqueueItemInternalAsync(new QueueItemDto { Id = "Q-VT-KEEP", MediaId = "MED-MANUAL", Title = "VT Keep", FilePath = wavSong, IsVoiceTrack = true, ItemOrigin = "VT" });

        // Guard: Auth 401, Timeout, and Partial/Paginated payloads must NEVER reconcile deletions!
        foreach (var badMode in new[] { "AUTH_401", "TIMEOUT", "PARTIAL_PAGINATED" })
        {
            mode = badMode;
            var failRes = await rtms.SynchronizeAsync();
            Assert.False(failRes.Success);
            var schs = await _repo.GetSchedulesAsync();
            Assert.Equal("active", schs.Single(s => s.Id == "RTMS-SCH-101").Status);
            Assert.Contains(await orchestrator.GetQueueSnapshotAsync(), q => q.Id == "Q-RTMS-101-14");
        }

        // Authoritative sync removing #101, pausing #102, and adding #103 (with 16:00 cancelled by exception)
        mode = "DELETE_101_PAUSE_102_ADD_103";
        var s2 = await rtms.SynchronizeAsync();
        Assert.True(s2.Success);
        await orchestrator.ReconcileCancelledEventsFromQueueAsync(s2.RemovedQueueItemIds, s2.CancelledEventIds);
        await evaluator.MaterializeDailyScheduleEventsAsync(clock.Now);

        // Repeat identical sync -> no duplicates created
        var s3 = await rtms.SynchronizeAsync();
        Assert.True(s3.Success);
        await orchestrator.ReconcileCancelledEventsFromQueueAsync(s3.RemovedQueueItemIds, s3.CancelledEventIds);
        var eventsAfter = await evaluator.MaterializeDailyScheduleEventsAsync(clock.Now);

        var schAll = await _repo.GetSchedulesAsync();
        Assert.Equal("cancelled", schAll.Single(s => s.Id == "RTMS-SCH-101").Status);
        Assert.Equal("paused", schAll.Single(s => s.Id == "RTMS-SCH-102").Status);
        Assert.Equal("active", schAll.Single(s => s.Id == "LOCAL-PROG-1").Status);

        // Historical completed #101 10:00 event and playback log must remain intact!
        Assert.Equal(PlaybackRecordStatus.Completed, eventsAfter.Single(e => e.Id == ev101CompletedId).ExecutionStatus);
        Assert.Contains(await _repo.GetPlaybackLogsAsync(20), l => l.Id == "LOG-101-DONE");

        // Cancelled unaired #101 14:00 & #102 11:00 events are Skipped; #103 has 15:00 Scheduled only
        Assert.Equal(PlaybackRecordStatus.Skipped, eventsAfter.Single(e => e.Id == ev101QueuedId).ExecutionStatus);
        Assert.Equal(PlaybackRecordStatus.Skipped, eventsAfter.Single(e => e.ScheduleId == "RTMS-SCH-102").ExecutionStatus);
        Assert.Single(eventsAfter, e => e.ScheduleId == "RTMS-SCH-103");
        Assert.Equal("15:00", eventsAfter.Single(e => e.ScheduleId == "RTMS-SCH-103").ScheduledTime);

        // Promoted stale queue entry Q-RTMS-101-14 removed cleanly from SQLite and Orchestrator, unrelated entries preserved
        var liveQ = await orchestrator.GetQueueSnapshotAsync();
        Assert.DoesNotContain(liveQ, q => q.Id == "Q-RTMS-101-14");
        Assert.Contains(liveQ, q => q.Id == "Q-MAN-KEEP");
        Assert.Contains(liveQ, q => q.Id == "Q-LOC-KEEP");
        Assert.Contains(liveQ, q => q.Id == "Q-VT-KEEP");
    }

    [Fact]
    public async Task Step1_SafePlaylistAndClockReplacement_PreservesProtectedAndArchivesDisplaced()
    {
        await _repo.InitializeDatabaseAsync();
        string wavAir = Path.Combine(_tempDir, "rep_air.wav");
        string wavMus = Path.Combine(_tempDir, "rep_mus.wav");
        string wavMan = Path.Combine(_tempDir, "rep_man.wav");
        string wavAd = Path.Combine(_tempDir, "rep_ad.wav");
        BroadcastTestSignalGenerator.GenerateWavSineFile(wavAir, 20000, 330.0);
        BroadcastTestSignalGenerator.GenerateWavSineFile(wavMus, 10000, 440.0);
        BroadcastTestSignalGenerator.GenerateWavSineFile(wavMan, 10000, 495.0);
        BroadcastTestSignalGenerator.GenerateWavSineFile(wavAd, 5000, 660.0);

        await _repo.UpsertMediaItemAsync(new MediaItemDto { Id = "M-AIR", MediaNumber = "MUS-A", Title = "On Air Song", CategoryId = 1, FilePath = wavAir, DurationMs = 20000 });
        await _repo.UpsertMediaItemAsync(new MediaItemDto { Id = "M-MUS1", MediaNumber = "MUS-1", Title = "Music One", CategoryId = 1, FilePath = wavMus, DurationMs = 10000 });
        await _repo.UpsertMediaItemAsync(new MediaItemDto { Id = "M-MAN", MediaNumber = "MUS-M", Title = "Manual Pick", CategoryId = 1, FilePath = wavMan, DurationMs = 10000 });
        await _repo.UpsertMediaItemAsync(new MediaItemDto { Id = "M-LOC", MediaNumber = "PRG-1", Title = "Local News", CategoryId = 6, FilePath = wavMus, DurationMs = 10000 });
        await _repo.UpsertMediaItemAsync(new MediaItemDto { Id = "M-AD1", MediaNumber = "ADV-1", Title = "Protected Spot", CategoryId = 2, FilePath = wavAd, DurationMs = 5000 });

        await _repo.SavePlaylistAsync(new PlaylistDto
        {
            Id = "PL-SAFE-1",
            Name = "Safe Playlist",
            Items = new()
            {
                new PlaylistItemDto { Id = "PI-1", PlaylistId = "PL-SAFE-1", MediaId = "M-MUS1", Position = 1, Title = "Music One", DurationMs = 10000 }
            }
        });

        await _repo.SaveFormatClockAsync(new FormatClockDto
        {
            Id = "CLK-SAFE-1",
            Name = "Safe Clock",
            TargetDurationMinutes = 10,
            Slots = new() { new FormatClockSlotDto { Id = "S1", SlotOrder = 1, CategoryId = 1, CategoryName = "Music", SlotType = "Category" } }
        });

        await using var engine = new NaudioBroadcastEngine { SimulationSpeedFactor = 1.0, DefaultCrossfadeMs = 0 };
        await engine.InitializeAsync(new AudioDeviceDto { DriverType = AudioDriverType.VirtualBroadcastClock });
        var evaluator = new BroadcastScheduleEvaluator(_repo);
        using var orchestrator = new PlayoutOrchestrator(engine, _repo, evaluator);
        await orchestrator.InitializeAsync();

        await orchestrator.EnqueueMediaAsync((await _repo.GetMediaByIdAsync("M-AIR"))!, PlaybackSourceType.LiveAssistManual, false, "AIR");
        await orchestrator.PlayNextFromQueueAsync();
        Assert.Equal(PlaybackStatus.Playing, engine.Status);

        await orchestrator.EnqueueItemInternalAsync(new QueueItemDto { Id = "Q-RTMS", MediaId = "M-AD1", Title = "RTMS Spot", FilePath = wavAd, Source = PlaybackSourceType.CommercialBreak, RtmsScheduleId = 77, LockKind = QueueLockKind.RtmsCommercialLocked });
        await orchestrator.EnqueueItemInternalAsync(new QueueItemDto { Id = "Q-LOC", MediaId = "M-LOC", Title = "Local Spot", FilePath = wavMus, Source = PlaybackSourceType.ScheduledEvent, ScheduleId = "SCH-LOC", LockKind = QueueLockKind.LocalScheduled });
        await orchestrator.EnqueueItemInternalAsync(new QueueItemDto { Id = "Q-VT", MediaId = "M-MUS1", Title = "Saved VT", FilePath = wavMus, IsVoiceTrack = true, ItemOrigin = "VT" });
        await orchestrator.EnqueueItemInternalAsync(new QueueItemDto { Id = "Q-OLD-CLK", MediaId = "M-MUS1", Title = "Old Clock Song", FilePath = wavMus, AddedBy = "CLOCK:Prev", ItemOrigin = "CLOCK:OLD" });
        await orchestrator.EnqueueItemInternalAsync(new QueueItemDto { Id = "Q-MAN", MediaId = "M-MAN", Title = "Manual Pick", FilePath = wavMan, Source = PlaybackSourceType.LiveAssistManual, AddedBy = "PRESENTER", ItemOrigin = "MANUAL" });

        // 1. ReplaceClockOnly replaces ONLY Q-OLD-CLK; preserves RTMS, Local, VT, and Manual
        var clockGen = await new FormatClockGenerator(_repo).GenerateHourLogAsync("CLK-SAFE-1");
        var clkRes = await orchestrator.EnqueueGeneratedClockItemsAsync(clockGen.Items, QueueReplacementPolicy.ReplaceClockOnly, "OP_CLOCK");
        Assert.True(clkRes.Ok);
        Assert.Single(clkRes.DisplacedIds);
        Assert.Contains("Q-OLD-CLK", clkRes.DisplacedIds);

        var qAfterClk = await orchestrator.GetQueueSnapshotAsync();
        Assert.Contains(qAfterClk, q => q.Id == "Q-RTMS");
        Assert.Contains(qAfterClk, q => q.Id == "Q-LOC");
        Assert.Contains(qAfterClk, q => q.Id == "Q-VT");
        Assert.Contains(qAfterClk, q => q.Id == "Q-MAN");
        Assert.DoesNotContain(qAfterClk, q => q.Id == "Q-OLD-CLK");

        // 2. Safe Playlist replacement (replaceExisting: true) preserves RTMS, Local, VT, replaces unlocked items & archives Q-MAN cleanly
        var plRes = await orchestrator.LoadPlaylistIntoQueueAsync("PL-SAFE-1", replaceExisting: true);
        Assert.True(plRes.Ok);
        Assert.Contains("Q-MAN", plRes.DisplacedIds);
        Assert.True(plRes.ArchivedCount >= 1);

        var qAfterPl = await orchestrator.GetQueueSnapshotAsync();
        Assert.Contains(qAfterPl, q => q.Id == "Q-RTMS");
        Assert.Contains(qAfterPl, q => q.Id == "Q-LOC");
        Assert.Contains(qAfterPl, q => q.Id == "Q-VT");
        Assert.DoesNotContain(qAfterPl, q => q.Id == "Q-MAN");
        Assert.Equal(Enumerable.Range(1, qAfterPl.Count).ToList(), qAfterPl.Select(q => q.Position).ToList());

        // Displaced manual item is recoverable via Undelete mechanism
        var deleted = await _repo.GetDeletedPlaylistItemsAsync(250);
        var archivedManual = deleted.FirstOrDefault(d => d.OriginalItemId == "Q-MAN");
        Assert.NotNull(archivedManual);
        var (restoredOk, _) = await orchestrator.RestoreDeletedPlaylistItemAsync(archivedManual!.Id, qAfterPl.Count);
        Assert.True(restoredOk);

        // 3. Explicit ReplaceUnlockedIncludingVoiceTracks replaces VT & archives it, still preserving RTMS and LocalScheduled
        var vtReplaceRes = await orchestrator.LoadPlaylistIntoQueueAsync("PL-SAFE-1", QueueReplacementPolicy.ReplaceUnlockedIncludingVoiceTracks, "OP_VT_RESET");
        Assert.True(vtReplaceRes.Ok);
        Assert.Contains("Q-VT", vtReplaceRes.DisplacedIds);
        var qFinal = await orchestrator.GetQueueSnapshotAsync();
        Assert.Contains(qFinal, q => q.Id == "Q-RTMS");
        Assert.Contains(qFinal, q => q.Id == "Q-LOC");
        Assert.DoesNotContain(qFinal, q => q.Id == "Q-VT");
        Assert.Equal(PlaybackStatus.Playing, engine.Status);
        Assert.Equal("M-AIR", engine.CurrentItem?.MediaId);
    }

    [Fact]
    public async Task RundownHttpAndSignalREndToEnd_EnforcesRolesConcurrencyAndMonotonicEvents()
    {
        await _repo.InitializeDatabaseAsync();

        string wav1 = Path.Combine(_tempDir, "rd_s1.wav");
        string wav2 = Path.Combine(_tempDir, "rd_s2.wav");
        string wav3 = Path.Combine(_tempDir, "rd_s3.wav");
        BroadcastTestSignalGenerator.GenerateWavSineFile(wav1, 4000, 440.0);
        BroadcastTestSignalGenerator.GenerateWavSineFile(wav2, 4000, 523.25);
        BroadcastTestSignalGenerator.GenerateWavSineFile(wav3, 4000, 659.25);

        await _repo.UpsertMediaItemAsync(new MediaItemDto { Id = "RD-M1", MediaNumber = "MUS-R1", Title = "Rundown Song 1", FilePath = wav1, DurationMs = 4000 });
        await _repo.UpsertMediaItemAsync(new MediaItemDto { Id = "RD-M2", MediaNumber = "MUS-R2", Title = "Rundown Song 2", FilePath = wav2, DurationMs = 4000 });
        await _repo.UpsertMediaItemAsync(new MediaItemDto { Id = "RD-M3", MediaNumber = "MUS-R3", Title = "Rundown Song 3", FilePath = wav3, DurationMs = 4000 });

        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        builder.Services.AddSingleton(_repo);
        builder.Services.AddSingleton<StationClock>();
        builder.Services.AddSingleton<IAudioEngine>(_ => new NaudioBroadcastEngine { SimulationSpeedFactor = 0.25, DefaultCrossfadeMs = 0 });
        builder.Services.AddSingleton<IAudioProductionService>(_ => new AudioProductionService(Path.Combine(_tempDir, "Staging")));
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

            long lastPushedVer = 0;
            object pushLock = new();
            orchestrator.QueueUpdated += async (_, q) => { try { await hub.Clients.All.SendAsync("QueueUpdated", q); } catch { } };
            orchestrator.RundownUpdated += async (_, rd) =>
            {
                try
                {
                    lock (pushLock)
                    {
                        if (rd.Version <= lastPushedVer) return;
                        lastPushedVer = rd.Version;
                    }
                    await hub.Clients.All.SendAsync("RundownUpdated", rd);
                }
                catch { }
            };

            var receivedRundowns = new List<RundownSnapshotDto>();
            var receivedQueues = new List<List<QueueItemDto>>();
            await using var connection = new HubConnectionBuilder()
                .WithUrl($"{baseAddress}/hubs/playout")
                .Build();
            connection.On<RundownSnapshotDto>("RundownUpdated", rd =>
            {
                lock (receivedRundowns) receivedRundowns.Add(rd);
            });
            connection.On<List<QueueItemDto>>("QueueUpdated", q =>
            {
                lock (receivedQueues) receivedQueues.Add(q);
            });
            await connection.StartAsync();

            using var http = new HttpClient { BaseAddress = new Uri(baseAddress) };
            var sessions = app.Services.GetRequiredService<SessionTokenService>();

            string techToken = sessions.IssueSession("USR-TECH", "techop_step2", "Tech Op", UserRole.TechnicalOperator).Token;
            string trafficToken = sessions.IssueSession("USR-TRAF", "traffic_step2", "Traffic Desk", UserRole.TrafficOperator).Token;

            // Login via real /auth/login as seeded presenter DJ
            var djLogin = await http.PostAsJsonAsync("/api/v1/auth/login", new LoginRequest("presenter", "KrystalLive!2026"));
            djLogin.EnsureSuccessStatusCode();
            using var djDoc = JsonDocument.Parse(await djLogin.Content.ReadAsStringAsync());
            string djToken = djDoc.RootElement.GetProperty("token").GetString()!;

            // 1. Role enforcement: TechnicalOperator cannot mutate rundown even on loopback
            using (var techReq = new HttpRequestMessage(HttpMethod.Post, "/api/v1/rundown/command")
            {
                Content = JsonContent.Create(new RundownCommandRequestDto
                {
                    Command = RundownCommandType.Insert,
                    MediaId = "RD-M1",
                    PositionMode = RundownInsertPositionMode.End,
                    OperatedBy = "ADMIN_SPOOF"
                })
            })
            {
                techReq.Headers.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", techToken);
                var techResp = await http.SendAsync(techReq);
                Assert.Equal(HttpStatusCode.Forbidden, techResp.StatusCode);
            }

            // 2. PresenterDJ inserts RD-M1 and RD-M2 via /api/v1/rundown/command
            using (var djInsert1 = new HttpRequestMessage(HttpMethod.Post, "/api/v1/rundown/command")
            {
                Content = JsonContent.Create(new RundownCommandRequestDto { Command = RundownCommandType.Insert, MediaId = "RD-M1", PositionMode = RundownInsertPositionMode.End })
            })
            {
                djInsert1.Headers.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", djToken);
                var r1 = await http.SendAsync(djInsert1);
                Assert.Equal(HttpStatusCode.OK, r1.StatusCode);
            }

            using (var djInsert2 = new HttpRequestMessage(HttpMethod.Post, "/api/v1/rundown/command")
            {
                Content = JsonContent.Create(new RundownCommandRequestDto { Command = RundownCommandType.Insert, MediaId = "RD-M2", PositionMode = RundownInsertPositionMode.End })
            })
            {
                djInsert2.Headers.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", djToken);
                var r2 = await http.SendAsync(djInsert2);
                Assert.Equal(HttpStatusCode.OK, r2.StatusCode);
            }

            // 3. GET /api/v1/rundown returns authoritative snapshot with both items
            var snap = await http.GetFromJsonAsync<RundownSnapshotDto>("/api/v1/rundown");
            Assert.NotNull(snap);
            Assert.Equal(2, snap!.UpcomingQueue.Count);
            Assert.True(snap.Version >= 3);

            // 4. TrafficOperator cannot execute PlayNow -> 403 Forbidden
            using (var trafficPlay = new HttpRequestMessage(HttpMethod.Post, "/api/v1/rundown/command")
            {
                Content = JsonContent.Create(new RundownCommandRequestDto
                {
                    Command = RundownCommandType.PlayNow,
                    TargetItemId = snap.UpcomingQueue[0].Id,
                    ExpectedRundownVersion = snap.Version
                })
            })
            {
                trafficPlay.Headers.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", trafficToken);
                var tResp = await http.SendAsync(trafficPlay);
                Assert.Equal(HttpStatusCode.Forbidden, tResp.StatusCode);
            }

            // 5. Stale version returns 409 Conflict over HTTP
            using (var staleMove = new HttpRequestMessage(HttpMethod.Post, "/api/v1/rundown/command")
            {
                Content = JsonContent.Create(new RundownCommandRequestDto
                {
                    Command = RundownCommandType.Move,
                    TargetItemId = snap.UpcomingQueue[1].Id,
                    PositionMode = RundownInsertPositionMode.Next,
                    ExpectedRundownVersion = snap.Version - 1
                })
            })
            {
                staleMove.Headers.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", djToken);
                var sResp = await http.SendAsync(staleMove);
                Assert.Equal(HttpStatusCode.Conflict, sResp.StatusCode);
            }

            // 6. Anchor insert BeforeItem via /api/v1/rundown/command and legacy /api/v1/queue/reorder compatibility
            using (var beforeAnchor = new HttpRequestMessage(HttpMethod.Post, "/api/v1/rundown/command")
            {
                Content = JsonContent.Create(new RundownCommandRequestDto
                {
                    Command = RundownCommandType.Insert,
                    MediaId = "RD-M3",
                    AnchorItemId = snap.UpcomingQueue[1].Id,
                    PositionMode = RundownInsertPositionMode.BeforeItem,
                    ExpectedRundownVersion = snap.Version
                })
            })
            {
                beforeAnchor.Headers.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", djToken);
                var bResp = await http.SendAsync(beforeAnchor);
                Assert.Equal(HttpStatusCode.OK, bResp.StatusCode);
                var bResult = await bResp.Content.ReadFromJsonAsync<RundownCommandResultDto>();
                Assert.Equal(3, bResult!.Snapshot!.UpcomingQueue.Count);
                Assert.Equal("RD-M3", bResult.Snapshot.UpcomingQueue[1].MediaId);
            }

            await Task.Delay(150);
            lock (receivedRundowns)
            {
                Assert.True(receivedRundowns.Count >= 3);
                for (int i = 1; i < receivedRundowns.Count; i++)
                {
                    Assert.True(receivedRundowns[i].Version > receivedRundowns[i - 1].Version);
                }
            }
            lock (receivedQueues)
            {
                Assert.True(receivedQueues.Count >= 3);
            }
        }
        finally
        {
            await app.StopAsync();
        }
    }

    [Fact]
    public async Task Step3_UnifiedRundownDesktopProjections_AndPlaylistNavigationWorkflows()
    {
        await _repo.InitializeDatabaseAsync();

        string wavAir = Path.Combine(_tempDir, "s3_air.wav");
        string wav1 = Path.Combine(_tempDir, "s3_song1.wav");
        string wav2 = Path.Combine(_tempDir, "s3_song2.wav");
        string wavAd = Path.Combine(_tempDir, "s3_ad.wav");
        BroadcastTestSignalGenerator.GenerateWavSineFile(wavAir, 6000, 440.0);
        BroadcastTestSignalGenerator.GenerateWavSineFile(wav1, 5000, 523.25);
        BroadcastTestSignalGenerator.GenerateWavSineFile(wav2, 5000, 587.33);
        BroadcastTestSignalGenerator.GenerateWavSineFile(wavAd, 3000, 659.25);

        var mAir = new MediaItemDto { Id = "S3-AIR", MediaNumber = "MUS-S0", Title = "Midnight Intro", Artist = "Band A", CategoryId = 1, FilePath = wavAir, DurationMs = 6000 };
        var m1 = new MediaItemDto { Id = "S3-M1", MediaNumber = "MUS-S1", Title = "Sunrise Song", Artist = "Artist One", CategoryId = 1, FilePath = wav1, DurationMs = 5000 };
        var m2 = new MediaItemDto { Id = "S3-M2", MediaNumber = "MUS-S2", Title = "Midday Rhythm", Artist = "Artist Two", CategoryId = 1, FilePath = wav2, DurationMs = 5000 };
        var mAd = new MediaItemDto { Id = "S3-AD", MediaNumber = "ADV-S1", Title = "Sponsor Commercial", Artist = "Krystal Telecom", CategoryId = 2, FilePath = wavAd, DurationMs = 3000 };
        await _repo.UpsertMediaItemAsync(mAir);
        await _repo.UpsertMediaItemAsync(m1);
        await _repo.UpsertMediaItemAsync(m2);
        await _repo.UpsertMediaItemAsync(mAd);

        var clock = new StationClock("Africa/Lagos");
        string stationToday = clock.TodayDateString;

        await _repo.RecordPlaybackLogAsync(new PlaybackLogDto
        {
            Id = "S3-HIST-LOG",
            MediaId = "S3-M1",
            MediaNumber = "MUS-S1",
            MediaTitle = "Earlier Played Track",
            MediaArtist = "Artist Past",
            MediaCategory = "Music",
            StartedAtUtc = DateTime.UtcNow.AddMinutes(-20),
            EndedAtUtc = DateTime.UtcNow.AddMinutes(-15),
            PlayedDurationMs = 5000,
            ExpectedDurationMs = 5000,
            CompletionStatus = PlaybackRecordStatus.Completed,
            PlaybackSource = PlaybackSourceType.AutomatedPlaylist
        });

        string futureHour = $"{(clock.Now.AddHours(2).Hour):D2}:15";
        await _repo.UpsertScheduleAsync(new ScheduleDto
        {
            Id = "S3-SCH-AD",
            RtmsScheduleId = 909,
            Name = "Future RTMS Commercial",
            ScheduleType = "Commercial",
            ClientName = "Krystal Telecom",
            MediaId = "S3-AD",
            StartDate = stationToday,
            EndDate = stationToday,
            HourPoints = new() { futureHour },
            Priority = 1
        });
        await _repo.TryInsertOrGetScheduleEventAsync(new ScheduleEventDto
        {
            Id = "S3-EV-FUTURE",
            ScheduleId = "S3-SCH-AD",
            EventName = "Future RTMS Commercial",
            EventType = "Commercial",
            ScheduledDate = stationToday,
            ScheduledTime = futureHour,
            ScheduledTimestampUtc = DateTime.UtcNow.AddHours(2),
            MediaId = "S3-AD",
            ExecutionStatus = PlaybackRecordStatus.Scheduled,
            Priority = 1
        });

        await _repo.SavePlaylistAsync(new PlaylistDto
        {
            Id = "S3-PL-1",
            Name = "Step 3 Rotation",
            Items = new()
            {
                new PlaylistItemDto { Id = "S3-PI-1", PlaylistId = "S3-PL-1", MediaId = "S3-M1", Position = 1, Title = m1.Title, Artist = m1.Artist, DurationMs = m1.DurationMs, CategoryName = "Music" }
            }
        });

        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        builder.Services.AddSingleton(_repo);
        builder.Services.AddSingleton(clock);
        builder.Services.AddSingleton<IAudioEngine>(_ => new NaudioBroadcastEngine { SimulationSpeedFactor = 0.25, DefaultCrossfadeMs = 0 });
        builder.Services.AddSingleton<IAudioProductionService>(_ => new AudioProductionService(Path.Combine(_tempDir, "Staging")));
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

            long lastPushedVer = 0;
            object pushLock = new();
            orchestrator.TelemetryUpdated += async (_, t) => { try { await hub.Clients.All.SendAsync("TelemetryUpdated", t); } catch { } };
            orchestrator.QueueUpdated += async (_, q) => { try { await hub.Clients.All.SendAsync("QueueUpdated", q); } catch { } };
            orchestrator.RundownUpdated += async (_, rd) =>
            {
                try
                {
                    lock (pushLock)
                    {
                        if (rd.Version <= lastPushedVer) return;
                        lastPushedVer = rd.Version;
                    }
                    await hub.Clients.All.SendAsync("RundownUpdated", rd);
                }
                catch { }
            };

            await orchestrator.EnqueueMediaAsync(mAir);
            await orchestrator.EnqueueMediaAsync(m1);
            await orchestrator.EnqueueMediaAsync(m2);
            await orchestrator.EnqueueItemInternalAsync(new QueueItemDto
            {
                Id = "S3-Q-AD",
                MediaId = "S3-AD",
                MediaNumber = "ADV-S1",
                Title = mAd.Title,
                Artist = mAd.Artist,
                FilePath = wavAd,
                DurationMs = 3000,
                Source = PlaybackSourceType.CommercialBreak,
                RtmsScheduleId = 909,
                ClientName = "Krystal Telecom",
                ScheduledTime = futureHour,
                LockKind = QueueLockKind.RtmsCommercialLocked,
                ItemOrigin = "RTMS"
            });

            await orchestrator.SetOperatingModeAsync(OperatingMode.LiveAssist, "STEP3_TEST");
            await orchestrator.PlayNextFromQueueAsync();
            Assert.Equal("S3-AIR", engine.CurrentItem?.MediaId);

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
                        Source = new Uri("pack://application:,,,/KrystalPlayout.Desktop;component/Themes/BroadcastDarkTheme.xaml", UriKind.Absolute)
                    });
                }

                _ = dispatcher.InvokeAsync(async () =>
                {
                    try
                    {
                        await using var client = new StudioServiceClient(baseAddress);
                        using var store = new StudioStateStore(client);
                        Assert.True(await client.ConnectAsync());
                        await store.RefreshAllAsync();

                        Assert.NotNull(store.CurrentRundown);
                        Assert.True(store.RundownVersion >= 1);

                        var stackWidget = new KrystalPlayout.Desktop.Controls.BroadcastStackWidget();
                        var playlistWidget = new KrystalPlayout.Desktop.Controls.BroadcastPlaylistWidget();
                        stackWidget.AttachStateStore(store);
                        playlistWidget.AttachStateStore(store);

                        var hostWindow = new System.Windows.Window
                        {
                            Width = 1440,
                            Height = 820,
                            ShowActivated = false,
                            ShowInTaskbar = false,
                            WindowStyle = System.Windows.WindowStyle.None,
                            Left = -32000,
                            Top = -32000,
                            Background = new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromRgb(10, 15, 24)),
                            Content = new System.Windows.Controls.Grid
                            {
                                ColumnDefinitions =
                                {
                                    new System.Windows.Controls.ColumnDefinition { Width = new System.Windows.GridLength(1, System.Windows.GridUnitType.Star) },
                                    new System.Windows.Controls.ColumnDefinition { Width = new System.Windows.GridLength(1.25, System.Windows.GridUnitType.Star) }
                                }
                            }
                        };
                        var grid = (System.Windows.Controls.Grid)hostWindow.Content;
                        System.Windows.Controls.Grid.SetColumn(stackWidget, 0);
                        System.Windows.Controls.Grid.SetColumn(playlistWidget, 1);
                        grid.Children.Add(stackWidget);
                        grid.Children.Add(playlistWidget);
                        hostWindow.Show();
                        await Task.Delay(250);
                        hostWindow.UpdateLayout();

                        // 1. Active On-Air track NEVER appears in Stack upcoming queue, while appearing as OnAir in Playlist
                        var stackItems = stackWidget.QueueDataGrid.ItemsSource!.Cast<QueueItemDto>().ToList();
                        var plRowsAll = playlistWidget.PlaylistGrid.ItemsSource!.Cast<KrystalPlayout.Desktop.Controls.PlaylistGridRow>().ToList();
                        Assert.DoesNotContain(stackItems, q => q.MediaId == "S3-AIR");
                        Assert.Equal(3, stackItems.Count);
                        Assert.Single(plRowsAll, r => r.IsCurrentPlaying && r.MediaId == "S3-AIR");
                        Assert.Single(plRowsAll, r => r.IsHistorical);
                        Assert.Single(plRowsAll, r => r.IsScheduledFuture && r.MediaId == "S3-AD");
                        Assert.Equal(stackItems.Select(s => s.Id).ToList(), plRowsAll.Where(r => r.QueueIndex.HasValue).Select(r => r.Id).ToList());

                        // Render visual smoke PNG #1: Stack + Today (On-Air) with Hour Jump Strip & Search
                        string smokeDir = Environment.GetEnvironmentVariable("KRYSTAL_SMOKE_STEP3_DIR") ?? _tempDir;
                        string livePng = Path.Combine(smokeDir, "step3_live_rundown.png");
                        await StudioScreenshotHarness.CaptureSingleViewPngAsync(hostWindow, livePng, 1440, 820);
                        Assert.True(new FileInfo(livePng).Length > 10_000);

                        // 2. Navigation Filters & Search & Hour Jump
                        playlistWidget.SetRundownFilterMode("UPCOMING");
                        await Task.Delay(60);
                        var upcomingOnly = playlistWidget.PlaylistGrid.ItemsSource!.Cast<KrystalPlayout.Desktop.Controls.PlaylistGridRow>().ToList();
                        Assert.DoesNotContain(upcomingOnly, r => r.IsHistorical);

                        playlistWidget.SetRundownFilterMode("ADS");
                        await Task.Delay(60);
                        var adsOnly = playlistWidget.PlaylistGrid.ItemsSource!.Cast<KrystalPlayout.Desktop.Controls.PlaylistGridRow>().ToList();
                        Assert.All(adsOnly, r => Assert.True(r.IsRtmsLocked || r.MediaAssetDisplay.StartsWith("ADV", StringComparison.OrdinalIgnoreCase)));

                        playlistWidget.SetRundownFilterMode("ALL");
                        playlistWidget.SetRundownSearchFilter("Midday");
                        await Task.Delay(60);
                        var searched = playlistWidget.PlaylistGrid.ItemsSource!.Cast<KrystalPlayout.Desktop.Controls.PlaylistGridRow>().ToList();
                        var matchMidday = Assert.Single(searched);
                        Assert.Equal("S3-M2", matchMidday.MediaId);
                        playlistWidget.SetRundownSearchFilter(string.Empty);

                        int futureHr = int.Parse(futureHour[..2]);
                        playlistWidget.JumpToHour(futureHr);
                        Assert.Contains($"{futureHr:D2}:00", playlistWidget.HourCounterLabelText.Text);

                        // 3. Stale version 409 Conflict automatically reconciles StudioStateStore + both UI projections
                        string jumpTargetId = stackItems.First(q => q.MediaId == "S3-M2").Id;
                        var staleAttempt = await store.ExecuteRundownCommandAsync(new RundownCommandRequestDto
                        {
                            Command = RundownCommandType.Jump,
                            TargetItemId = jumpTargetId,
                            ExpectedRundownVersion = store.RundownVersion - 1
                        });
                        Assert.False(staleAttempt.Ok);
                        Assert.Equal(409, staleAttempt.StatusCode);

                        var jumpOk = await store.ExecuteRundownCommandAsync(new RundownCommandRequestDto
                        {
                            Command = RundownCommandType.Jump,
                            TargetItemId = jumpTargetId
                        });
                        Assert.True(jumpOk.Ok);
                        await Task.Delay(180);

                        var syncedStack = stackWidget.QueueDataGrid.ItemsSource!.Cast<QueueItemDto>().ToList();
                        var syncedPlaylistQueued = playlistWidget.PlaylistGrid.ItemsSource!.Cast<KrystalPlayout.Desktop.Controls.PlaylistGridRow>()
                            .Where(r => r.QueueIndex.HasValue).ToList();
                        Assert.Equal("S3-M2", syncedStack[0].MediaId);
                        Assert.Equal(syncedStack.Select(s => s.Id).ToList(), syncedPlaylistQueued.Select(r => r.Id).ToList());

                        // 4. Dedicated Saved Station Playlists workspace + Quick Load Menu & Searchable Library Picker
                        bool manageNavRequested = false;
                        playlistWidget.ManagePlaylistsRequested += () => manageNavRequested = true;
                        var quickMenu = playlistWidget.BuildQuickLoadPlaylistMenu();
                        var menuPlaylistItem = quickMenu.Items.OfType<System.Windows.Controls.MenuItem>()
                            .First(m => m.Header?.ToString()?.Contains("Step 3 Rotation", StringComparison.OrdinalIgnoreCase) == true);
                        Assert.Equal(2, menuPlaylistItem.Items.Count); // Append & Replace Unlocked
                        quickMenu.Items.OfType<System.Windows.Controls.MenuItem>()
                            .Last(m => m.Header?.ToString()?.Contains("Manage Saved Playlists", StringComparison.OrdinalIgnoreCase) == true)
                            .RaiseEvent(new System.Windows.RoutedEventArgs(System.Windows.Controls.MenuItem.ClickEvent));
                        Assert.True(manageNavRequested);

                        var stationPlaylistsWidget = new KrystalPlayout.Desktop.Controls.BroadcastStationPlaylistsWidget();
                        stationPlaylistsWidget.AttachStateStore(store);
                        playlistWidget.Visibility = System.Windows.Visibility.Collapsed;
                        System.Windows.Controls.Grid.SetColumn(stationPlaylistsWidget, 1);
                        grid.Children.Add(stationPlaylistsWidget);

                        stationPlaylistsWidget.SetLibraryPickerSearch("Sunrise", expandResults: true);
                        await stationPlaylistsWidget.PlaylistMediaBrowser.RefreshAsync();
                        await Task.Delay(120);
                        hostWindow.UpdateLayout();

                        Assert.Equal(System.Windows.Visibility.Visible, stationPlaylistsWidget.PlaylistMediaBrowserHost.Visibility);
                        var matches = stationPlaylistsWidget.PlaylistMediaBrowser.AssetTilesListBox.ItemsSource!
                            .Cast<KrystalPlayout.Desktop.Controls.LibraryTileVm>()
                            .Select(vm => vm.Media)
                            .ToList();
                        Assert.Single(matches);
                        Assert.Equal("S3-M1", matches[0].Id);

                        string plPng = Path.Combine(smokeDir, "step3_station_playlists.png");
                        await StudioScreenshotHarness.CaptureSingleViewPngAsync(hostWindow, plPng, 1440, 820);
                        Assert.True(new FileInfo(plPng).Length > 10_000);

                        await stationPlaylistsWidget.AddMediaToSelectedPlaylistAsync(matches[0]);
                        await Task.Delay(120);
                        Assert.Equal(2, store.StudioPlaylists.Single(p => p.Id == "S3-PL-1").Items.Count);

                        // Quick-load saved playlist directly into Live Air Log via unified rundown command pipeline
                        var quickLoadRes = await playlistWidget.QuickLoadPlaylistAsync("S3-PL-1", "Step 3 Rotation", QueueReplacementPolicy.Append);
                        Assert.True(quickLoadRes.Ok);
                        await Task.Delay(150);
                        Assert.Contains(store.LiveQueue, q => q.MediaId == "S3-M1");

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

    [Fact]
    public async Task Mvp_CartwallPageSeeds8Pads_HealthReportsVirtualOutput_AndSegPreviewEndpointPlaysIsolatedPfl()
    {
        await _repo.InitializeDatabaseAsync();

        // 1. Atomic 8-slot seeding when creating any new Cartwall page
        var (pageOk, _, createdPage) = await _repo.CreateCartwallPageAsync("Morning FX Bank");
        Assert.True(pageOk);
        Assert.NotNull(createdPage);
        var seededPads = await _repo.GetCartWallItemsAsync(createdPage!.BankNumber);
        Assert.Equal(8, seededPads.Count);
        Assert.Equal(Enumerable.Range(0, 8), seededPads.Select(p => p.SlotIndex));
        Assert.Equal(Enumerable.Range(1, 8).Select(i => $"F{i}"), seededPads.Select(p => p.ShortcutKey));

        // 2. Host full API + Orchestrator + AudioProductionService
        string prevWav = Path.Combine(_tempDir, "mvp_seg_prev.wav");
        string vtWav = Path.Combine(_tempDir, "mvp_seg_vt.wav");
        string nextWav = Path.Combine(_tempDir, "mvp_seg_next.wav");
        BroadcastTestSignalGenerator.GenerateWavSineFile(prevWav, durationMs: 4000, frequencyHz: 330);
        BroadcastTestSignalGenerator.GenerateWavSineFile(vtWav, durationMs: 2500, frequencyHz: 520);
        BroadcastTestSignalGenerator.GenerateWavSineFile(nextWav, durationMs: 4000, frequencyHz: 440);

        var prevMedia = new MediaItemDto { Id = "MVP-PREV", MediaNumber = "MUS-P", Title = "Prev Song", Artist = "Artist A", CategoryId = 1, CategoryName = "Music", FilePath = prevWav, DurationMs = 4000 };
        var nextMedia = new MediaItemDto { Id = "MVP-NEXT", MediaNumber = "MUS-N", Title = "Next Song", Artist = "Artist B", CategoryId = 1, CategoryName = "Music", FilePath = nextWav, DurationMs = 4000 };
        await _repo.UpsertMediaItemAsync(prevMedia);
        await _repo.UpsertMediaItemAsync(nextMedia);

        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        builder.Services.AddSingleton(_repo);
        builder.Services.AddSingleton(new StationClock());
        builder.Services.AddSingleton<IAudioEngine>(_ => new NaudioBroadcastEngine { SimulationSpeedFactor = 0.25, DefaultCrossfadeMs = 0 });
        builder.Services.AddSingleton<IAudioProductionService>(_ => new AudioProductionService(Path.Combine(_tempDir, "Staging")));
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

            await using var client = new StudioServiceClient(baseAddress);
            using var store = new StudioStateStore(client);
            Assert.True(await client.ConnectAsync());

            // 3. Health reports PrimaryOutputAvailable == false when running on VirtualBroadcastClock
            var health = await client.GetHealthAsync();
            Assert.NotNull(health);
            Assert.False(health!.PrimaryOutputAvailable);

            // 4. Operator login + session role switch works cleanly
            var loginRes = await client.LoginWithResultAsync("presenter", "KrystalLive!2026");
            Assert.True(loginRes.Ok);
            Assert.NotNull(loginRes.Data);
            Assert.Equal("PresenterDj", loginRes.Data!.Role);
            store.SetOperatorSession(loginRes.Data.Username, loginRes.Data.DisplayName, UserRole.PresenterDj);
            Assert.Equal("presenter", store.CurrentUsername);
            Assert.Equal(UserRole.PresenterDj, store.CurrentRole);

            // 5. Queue Pre-Cut -> VT -> Post-Cut, start On-Air playback, and fire isolated 3-track SEG preview endpoint
            await orchestrator.InsertMediaAtPositionAsync(prevMedia, 0);
            await orchestrator.InsertMediaAtPositionAsync(prevMedia, 1, isVoiceTrack: true, linkedPrevMediaId: "MVP-PREV", linkedNextMediaId: "MVP-NEXT");
            await orchestrator.InsertMediaAtPositionAsync(nextMedia, 2);
            var vtSlot = (await orchestrator.GetQueueSnapshotAsync()).Single(q => q.IsVoiceTrack);

            var saveVtRes = await client.SaveVoiceTrackAsync(new SaveVoiceTrackRequestDto
            {
                PlaylistEntryId = vtSlot.Id,
                StagingFilePath = vtWav,
                DurationMs = 2500,
                Title = "MVP Live VT",
                OperatedBy = "presenter",
                PreviousMediaId = "MVP-PREV",
                FollowingMediaId = "MVP-NEXT",
                Transition = new VoiceTrackTransitionDto
                {
                    VtStartOffsetMs = 0,
                    VtEndOffsetMs = 2500,
                    PrevToVtOverlapMs = 900,
                    VtToNextOverlapMs = 700,
                    PrevFadeOutMs = 1100,
                    VtFadeInMs = 150,
                    VtFadeOutMs = 250,
                    NextFadeInMs = 350
                }
            });
            Assert.NotNull(saveVtRes);
            Assert.True(saveVtRes!.Ok);

            await orchestrator.SetOperatingModeAsync(OperatingMode.LiveAssist, "MVP_TEST");
            await orchestrator.PlayNextFromQueueAsync(crossfade: false);
            Assert.Equal("MVP-PREV", engine.CurrentItem?.MediaId);

            // Trigger 3-track SEG preview on isolated PFL — active Pre-Cut stays uninterrupted on Main deck
            var segPreview = await client.StartPrelistenSegueWithResultAsync(new SeguePreviewRenderRequestDto
            {
                PrevFilePath = prevWav,
                VtFilePath = vtWav,
                NextFilePath = nextWav,
                VtDurationMs = 2500,
                PrevToVtOverlapMs = 900,
                VtToNextOverlapMs = 700,
                PrevFadeOutMs = 1100,
                VtFadeInMs = 150,
                VtFadeOutMs = 250,
                NextFadeInMs = 350,
                Title = "SEG Preview Test"
            });
            Assert.True(segPreview.Ok);
            Assert.Equal(PlaybackStatus.Playing, segPreview.Data?.Status);
            Assert.Equal("MVP-PREV", engine.CurrentItem?.MediaId);

            // Live Pre-Cut -> VT -> Post-Cut advance applies FadeInMs overrides
            await orchestrator.PlayNextFromQueueAsync(crossfade: true);
            Assert.True(engine.CurrentItem?.IsVoiceTrack);
            await orchestrator.PlayNextFromQueueAsync(crossfade: true);
            Assert.Equal("MVP-NEXT", engine.CurrentItem?.MediaId);
            Assert.Equal(350, engine.CurrentItem?.FadeInMs);

            await client.StopPrelistenAsync();
            await client.StopWithResultAsync(0);
        }
        finally
        {
            await app.StopAsync();
        }
    }

    [Fact]
    public async Task M4_RtmsCollisionProtection_TwoCampaignsSameFilename_DownloadIntoIsolatedFiles()
    {
        await _repo.InitializeDatabaseAsync();
        string adDir = Path.Combine(_tempDir, "RtmsCollisionAds");
        Directory.CreateDirectory(adDir);

        string wav1Src = Path.Combine(_tempDir, "src_spot1.wav");
        string wav2Src = Path.Combine(_tempDir, "src_spot2.wav");
        BroadcastTestSignalGenerator.GenerateWavSineFile(wav1Src, 1200, 440.0);
        BroadcastTestSignalGenerator.GenerateWavSineFile(wav2Src, 1600, 660.0);
        byte[] bytes1 = await File.ReadAllBytesAsync(wav1Src);
        byte[] bytes2 = await File.ReadAllBytesAsync(wav2Src);

        var mockHandler = new MockRtmsHttpMessageHandler(req =>
        {
            string path = req.RequestUri!.AbsolutePath;
            if (path.EndsWith("/api/health", StringComparison.OrdinalIgnoreCase))
            {
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent("{\"status\":\"ok\"}", Encoding.UTF8, "application/json")
                };
            }
            if (path.EndsWith("/api/station-settings", StringComparison.OrdinalIgnoreCase))
            {
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent("{\"data\":{\"station_name\":\"KRYSTAL 99.5 FM\",\"timezone\":\"Africa/Lagos\"}}", Encoding.UTF8, "application/json")
                };
            }
            if (path.EndsWith("/api/schedules", StringComparison.OrdinalIgnoreCase))
            {
                string json = JsonSerializer.Serialize(new[]
                {
                    new
                    {
                        id = 701,
                        media_id = 501,
                        title = "Campaign One",
                        product_name = "Brand A",
                        media_number = "ADV-501",
                        start_date = "2026-12-01",
                        end_date = "2026-12-31",
                        duration = 30,
                        priority = 2,
                        hour_points = new[] { "11:00" },
                        status = "active",
                        media = new { id = 501, filename = "spot.wav", download_url = "http://rtms.local/cdn/501/spot.wav", file_size = bytes1.Length },
                        client = new { name = "Client A", contract_number = "CON-501", category_id = 1 }
                    },
                    new
                    {
                        id = 702,
                        media_id = 502,
                        title = "Campaign Two",
                        product_name = "Brand B",
                        media_number = "ADV-502",
                        start_date = "2026-12-01",
                        end_date = "2026-12-31",
                        duration = 30,
                        priority = 2,
                        hour_points = new[] { "12:00" },
                        status = "active",
                        media = new { id = 502, filename = "spot.wav", download_url = "http://rtms.local/cdn/502/spot.wav", file_size = bytes2.Length },
                        client = new { name = "Client B", contract_number = "CON-502", category_id = 2 }
                    }
                });
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(json, Encoding.UTF8, "application/json") };
            }
            if (path.EndsWith("/api/media/501/download", StringComparison.OrdinalIgnoreCase))
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(bytes1) };
            if (path.EndsWith("/api/media/502/download", StringComparison.OrdinalIgnoreCase))
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(bytes2) };

            return new HttpResponseMessage(HttpStatusCode.NotFound);
        });

        var clock = new StationClock("Africa/Lagos");
        var adapter = new RtmsIntegrationAdapter(new HttpClient(mockHandler), _repo, adDir, clock);
        var summary = await adapter.SynchronizeAsync();
        Assert.True(summary.Success);

        var mediaList = await _repo.GetMediaLibraryAsync();
        var m501 = Assert.Single(mediaList, m => m.RtmsMediaId == 501);
        var m502 = Assert.Single(mediaList, m => m.RtmsMediaId == 502);

        Assert.NotEqual(m501.FilePath, m502.FilePath);
        Assert.Equal("rtms_501_spot.wav", Path.GetFileName(m501.FilePath));
        Assert.Equal("rtms_502_spot.wav", Path.GetFileName(m502.FilePath));
        Assert.Equal(PlayoutRepository.ComputeFileSha256(wav1Src), m501.ChecksumSha256);
        Assert.Equal(PlayoutRepository.ComputeFileSha256(wav2Src), m502.ChecksumSha256);
    }

    [Fact]
    public async Task M4_FullOperatorJourney_10FilesImportFilterMultiSelectPflStackAirLogPlaylistCartwallAndRestartRecovery()
    {
        await _repo.InitializeDatabaseAsync();
        string dbPath = _repo.DatabaseFilePath;

        string importFolder = Path.Combine(_tempDir, "M4JourneyAudio");
        Directory.CreateDirectory(importFolder);
        var trackPaths = new List<string>();
        for (int i = 1; i <= 10; i++)
        {
            string p = Path.Combine(importFolder, $"Artist {i:D2} - Journey Track {i:D2}.wav");
            BroadcastTestSignalGenerator.GenerateWavSineFile(p, 1400 + i * 50, 320.0 + i * 25.0);
            trackPaths.Add(p);
        }

        string duplicateCopy = Path.Combine(_tempDir, "duplicate_of_track03.wav");
        File.Copy(trackPaths[2], duplicateCopy, overwrite: true);

        string corruptFile = Path.Combine(_tempDir, "corrupt_file.wav");
        await File.WriteAllBytesAsync(corruptFile, new byte[] { 0x00, 0x01, 0x02, 0x03 });
        string missingFile = Path.Combine(_tempDir, "does_not_exist.wav");

        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        builder.Services.AddSingleton(_repo);
        builder.Services.AddSingleton<StationClock>(_ => new StationClock("Africa/Lagos"));
        builder.Services.AddSingleton<IAudioEngine>(_ => new NaudioBroadcastEngine { SimulationSpeedFactor = 0.25, DefaultCrossfadeMs = 0 });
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
            await orchestrator.SetOperatingModeAsync(OperatingMode.LiveAssist, "M4_OP");

            await using var client = new KrystalPlayout.Desktop.StudioServiceClient(baseAddress);
            await client.ConnectAsync();

            var tcs = new TaskCompletionSource<Exception?>();
            var staThread = new Thread(() =>
            {
                var dispatcher = System.Windows.Threading.Dispatcher.CurrentDispatcher;
                SynchronizationContext.SetSynchronizationContext(new System.Windows.Threading.DispatcherSynchronizationContext(dispatcher));
                if (System.Windows.Application.Current == null)
                {
                    if (System.Windows.Application.ResourceAssembly == null)
                        System.Windows.Application.ResourceAssembly = typeof(KrystalPlayout.Desktop.App).Assembly;
                    var wpfApp = new System.Windows.Application { ShutdownMode = System.Windows.ShutdownMode.OnExplicitShutdown };
                    wpfApp.Resources.MergedDictionaries.Add(new System.Windows.ResourceDictionary
                    {
                        Source = new Uri("/KrystalPlayout.Desktop;component/Themes/StudioTheme.xaml", UriKind.Relative)
                    });
                }

                _ = dispatcher.InvokeAsync(async () =>
                {
                    try
                    {
                        using var store = new KrystalPlayout.Desktop.StudioStateStore(client);
                        await store.RefreshAllAsync();

                        var browser = new KrystalPlayout.Desktop.Controls.BroadcastMediaBrowserControl();
                        var stackWidget = new KrystalPlayout.Desktop.Controls.BroadcastStackWidget();
                        var playlistWidget = new KrystalPlayout.Desktop.Controls.BroadcastPlaylistWidget();
                        var stationPlaylists = new KrystalPlayout.Desktop.Controls.BroadcastStationPlaylistsWidget();
                        var cartwall = new KrystalPlayout.Desktop.Controls.BroadcastCartwallWidget();

                        browser.AttachStateStore(store);
                        stackWidget.AttachStateStore(store);
                        playlistWidget.AttachStateStore(store);
                        stationPlaylists.AttachStateStore(store);
                        cartwall.AttachStateStore(store);

                        string? previewTriggeredId = null;
                        browser.CueAssetRequested += async asset =>
                        {
                            previewTriggeredId = asset.Id;
                            await client.StartPrelistenAsync(asset.Id);
                        };

                        var hostWindow = new System.Windows.Window
                        {
                            Width = 1280,
                            Height = 760,
                            ShowInTaskbar = false,
                            WindowStyle = System.Windows.WindowStyle.None,
                            Left = -32000,
                            Top = -32000,
                            Content = new System.Windows.Controls.Grid
                            {
                                Children = { browser, stackWidget, playlistWidget, stationPlaylists, cartwall }
                            }
                        };
                        hostWindow.Show();
                        hostWindow.UpdateLayout();
                        await Task.Delay(250);

                        // 1. Import 8 tracks as Music + 2 tracks as Jingles via Universal Media Browser
                        var musicBatch = await browser.ImportPathsAsync(trackPaths.Take(8), (int)MediaCategoryType.Music, "Music", enqueueAfterImport: false);
                        Assert.NotNull(musicBatch);
                        Assert.Equal(8, musicBatch!.ImportedCount);
                        Assert.Equal(0, musicBatch.FailedCount);

                        var jingleBatch = await browser.ImportPathsAsync(trackPaths.Skip(8), (int)MediaCategoryType.Jingles, "Jingles", enqueueAfterImport: false);
                        Assert.NotNull(jingleBatch);
                        Assert.Equal(2, jingleBatch!.ImportedCount);

                        // Critical rule: Importing MUST NOT start Main Program playback
                        Assert.Equal(PlaybackStatus.Stopped, engine.Status);

                        await browser.RefreshAsync();
                        Assert.Equal(10, store.MediaLibrary.Count);
                        var allMediaNumbers = store.MediaLibrary.Select(m => m.MediaNumber).ToHashSet(StringComparer.OrdinalIgnoreCase);
                        Assert.Equal(10, allMediaNumbers.Count);

                        // 2. Category filter -> Jingles (2 items), then All Categories + Search -> 07
                        var catCombo = browser.CategoryFilterCombo;
                        var jinglesCat = catCombo.ItemsSource!.Cast<MediaCategoryDto>().First(c => c.Id == (int)MediaCategoryType.Jingles);
                        catCombo.SelectedItem = jinglesCat;
                        await Task.Delay(260);
                        var filteredJingles = browser.AssetTilesListBox.ItemsSource!.Cast<KrystalPlayout.Desktop.Controls.LibraryTileVm>().ToList();
                        Assert.Equal(2, filteredJingles.Count);

                        var allCat = catCombo.ItemsSource!.Cast<MediaCategoryDto>().First(c => c.Id == 0);
                        catCombo.SelectedItem = allCat;
                        await Task.Delay(260);

                        // 3. Multi-select 3 tracks in explicit non-display order: Track 07, Track 02, Track 09
                        var vms = browser.AssetTilesListBox.ItemsSource!.Cast<KrystalPlayout.Desktop.Controls.LibraryTileVm>().ToList();
                        var vm07 = vms.Single(v => v.Title == "Journey Track 07");
                        var vm02 = vms.Single(v => v.Title == "Journey Track 02");
                        var vm09 = vms.Single(v => v.Title == "Journey Track 09");
                        browser.AssetTilesListBox.SelectedItems.Clear();
                        browser.AssetTilesListBox.SelectedItems.Add(vm07);
                        await Task.Delay(20);
                        browser.AssetTilesListBox.SelectedItems.Add(vm02);
                        await Task.Delay(20);
                        browser.AssetTilesListBox.SelectedItems.Add(vm09);
                        await Task.Delay(50);

                        var orderedSel = browser.SelectedAssetsOrdered;
                        Assert.Equal(new[] { "Journey Track 07", "Journey Track 02", "Journey Track 09" }, orderedSel.Select(x => x.Title).ToArray());

                        string smokeM4Dir = @"C:\Users\CHRIS\.gemini\antigravity\brain\369d2046-2507-40a3-96c3-5be469e29ba4\smoke_m4";
                        Directory.CreateDirectory(smokeM4Dir);
                        stackWidget.Visibility = System.Windows.Visibility.Collapsed;
                        playlistWidget.Visibility = System.Windows.Visibility.Collapsed;
                        stationPlaylists.Visibility = System.Windows.Visibility.Collapsed;
                        cartwall.Visibility = System.Windows.Visibility.Collapsed;
                        browser.Visibility = System.Windows.Visibility.Visible;
                        hostWindow.UpdateLayout();
                        await StudioScreenshotHarness.CaptureSingleViewPngAsync(hostWindow, Path.Combine(smokeM4Dir, "01_browser_tiles.png"), 1280, 760);
                        browser.SetViewMode(false);
                        await Task.Delay(80);
                        await StudioScreenshotHarness.CaptureSingleViewPngAsync(hostWindow, Path.Combine(smokeM4Dir, "02_browser_table.png"), 1280, 760);
                        browser.SetViewMode(true);

                        // 4. Isolated PFL Preview of primary selected track (On-Air remains Stopped)
                        browser.PflPreviewBtn.RaiseEvent(new System.Windows.RoutedEventArgs(System.Windows.Controls.Button.ClickEvent));
                        await Task.Delay(200);
                        Assert.Equal(vm07.Media.Id, previewTriggeredId);
                        Assert.Equal(PlaybackStatus.Playing, engine.GetPrelistenStatus().Status);
                        Assert.Equal(PlaybackStatus.Stopped, engine.Status);
                        await client.StopPrelistenAsync();

                        // 5. Bulk insert into Stack preserving [07, 02, 09] order -> Stack & Air Log stay in lockstep
                        var batchRes = await store.ExecuteRundownCommandAsync(new RundownCommandRequestDto
                        {
                            Command = RundownCommandType.InsertBatch,
                            MediaIds = orderedSel.Select(m => m.Id).ToList(),
                            PositionMode = RundownInsertPositionMode.End,
                            ExpectedRundownVersion = store.RundownVersion
                        });
                        Assert.True(batchRes.Ok);
                        await Task.Delay(200);
                        Assert.Equal(new[] { "Journey Track 07", "Journey Track 02", "Journey Track 09" }, store.LiveQueue.Select(q => q.Title).ToArray());

                        // 6. Move Journey Track 09 before Journey Track 07 in Stack, then Insert Journey Track 01 at Anchor (Journey Track 02)
                        var q09 = store.LiveQueue.Single(q => q.Title == "Journey Track 09");
                        var q07 = store.LiveQueue.Single(q => q.Title == "Journey Track 07");
                        var moveRes = await store.ExecuteRundownCommandAsync(new RundownCommandRequestDto
                        {
                            Command = RundownCommandType.Move,
                            TargetItemId = q09.Id,
                            AnchorItemId = q07.Id,
                            PositionMode = RundownInsertPositionMode.BeforeItem,
                            ExpectedRundownVersion = store.RundownVersion
                        });
                        Assert.True(moveRes.Ok);

                        var track01 = vms.Single(v => v.Title == "Journey Track 01").Media;
                        var q02 = store.LiveQueue.Single(q => q.Title == "Journey Track 02");
                        var insAnchorRes = await store.ExecuteRundownCommandAsync(new RundownCommandRequestDto
                        {
                            Command = RundownCommandType.Insert,
                            MediaId = track01.Id,
                            AnchorItemId = q02.Id,
                            PositionMode = RundownInsertPositionMode.BeforeItem,
                            ExpectedRundownVersion = store.RundownVersion
                        });
                        Assert.True(insAnchorRes.Ok);
                        await Task.Delay(220);

                        var expectedOrder = new[] { "Journey Track 09", "Journey Track 07", "Journey Track 01", "Journey Track 02" };
                        Assert.Equal(expectedOrder, store.LiveQueue.Select(q => q.Title).ToArray());
                        var airLogTitles = playlistWidget.PlaylistGrid.ItemsSource!.Cast<KrystalPlayout.Desktop.Controls.PlaylistGridRow>()
                            .Where(r => !r.IsHistorical)
                            .Select(r => r.Title)
                            .ToArray();
                        Assert.Equal(expectedOrder, airLogTitles);

                        browser.Visibility = System.Windows.Visibility.Collapsed;
                        stackWidget.Visibility = System.Windows.Visibility.Visible;
                        playlistWidget.Visibility = System.Windows.Visibility.Visible;
                        var splitGrid = new System.Windows.Controls.Grid();
                        splitGrid.ColumnDefinitions.Add(new System.Windows.Controls.ColumnDefinition { Width = new System.Windows.GridLength(48, System.Windows.GridUnitType.Star) });
                        splitGrid.ColumnDefinitions.Add(new System.Windows.Controls.ColumnDefinition { Width = new System.Windows.GridLength(52, System.Windows.GridUnitType.Star) });
                        if (hostWindow.Content is System.Windows.Controls.Grid g)
                        {
                            g.Children.Remove(stackWidget);
                            g.Children.Remove(playlistWidget);
                            System.Windows.Controls.Grid.SetColumn(stackWidget, 0);
                            System.Windows.Controls.Grid.SetColumn(playlistWidget, 1);
                            splitGrid.Children.Add(stackWidget);
                            splitGrid.Children.Add(playlistWidget);
                            g.Children.Add(splitGrid);
                            await Task.Delay(80);
                            await StudioScreenshotHarness.CaptureSingleViewPngAsync(hostWindow, Path.Combine(smokeM4Dir, "03_stack_airlog_sync.png"), 1280, 760);
                        }

                        // 7. Save into a Station Playlist preserving exact order + capture Clean & Split Views
                        await client.SavePlaylistWithResultAsync(new PlaylistDto { Id = "PL-JOURNEY", Name = "Journey Show", Items = new() });
                        await store.RefreshPlaylistsAsync();
                        await stationPlaylists.AddMediaBatchToSelectedPlaylistAsync(orderedSel);
                        await Task.Delay(150);
                        var savedPl = (await client.GetPlaylistsAsync()).Single(p => p.Id == "PL-JOURNEY" || p.Name == "Journey Show");
                        Assert.Equal(3, savedPl.Items.Count);
                        Assert.Equal(new[] { "Journey Track 07", "Journey Track 02", "Journey Track 09" }, savedPl.Items.Select(x => x.Title).ToArray());

                        if (hostWindow.Content is System.Windows.Controls.Grid gMain)
                        {
                            var plSplitGrid = gMain.Children.OfType<System.Windows.Controls.Grid>().FirstOrDefault();
                            if (plSplitGrid != null) plSplitGrid.Visibility = System.Windows.Visibility.Collapsed;

                            var savedSplitGrid = new System.Windows.Controls.Grid();
                            savedSplitGrid.ColumnDefinitions.Add(new System.Windows.Controls.ColumnDefinition { Width = new System.Windows.GridLength(44, System.Windows.GridUnitType.Star) });
                            savedSplitGrid.ColumnDefinitions.Add(new System.Windows.Controls.ColumnDefinition { Width = new System.Windows.GridLength(56, System.Windows.GridUnitType.Star) });
                            if (stackWidget.Parent is System.Windows.Controls.Panel oldParent) oldParent.Children.Remove(stackWidget);
                            if (stationPlaylists.Parent is System.Windows.Controls.Panel spOldParent) spOldParent.Children.Remove(stationPlaylists);
                            stationPlaylists.Visibility = System.Windows.Visibility.Visible;
                            stackWidget.Visibility = System.Windows.Visibility.Visible;
                            System.Windows.Controls.Grid.SetColumn(stackWidget, 0);
                            System.Windows.Controls.Grid.SetColumn(stationPlaylists, 1);
                            savedSplitGrid.Children.Add(stackWidget);
                            savedSplitGrid.Children.Add(stationPlaylists);
                            gMain.Children.Add(savedSplitGrid);
                            await Task.Delay(100);
                            await StudioScreenshotHarness.CaptureSingleViewPngAsync(hostWindow, Path.Combine(smokeM4Dir, "04_saved_playlists_clean.png"), 1280, 760);

                            stationPlaylists.SetLibraryPickerSearch("", expandResults: true);
                            await stationPlaylists.PlaylistMediaBrowser.RefreshAsync();
                            await Task.Delay(150);
                            await StudioScreenshotHarness.CaptureSingleViewPngAsync(hostWindow, Path.Combine(smokeM4Dir, "05_saved_playlists_split.png"), 1280, 760);
                        }

                        // 7b. Voice Tracker standard "+ New VT Slot" creates & loads unrecorded VT placeholder safely
                        var vtWidget = new KrystalPlayout.Desktop.Controls.BroadcastVoiceTrackerWidget();
                        vtWidget.AttachStateStore(store);
                        vtWidget.EmptyNewVtSlotBtn.RaiseEvent(new System.Windows.RoutedEventArgs(System.Windows.Controls.Button.ClickEvent));
                        for (int w = 0; w < 25 && !store.LiveQueue.Any(q => q.IsVoiceTrack && !q.HasSavedVoiceTrack); w++)
                            await Task.Delay(100);
                        Assert.Contains(store.LiveQueue, q => q.IsVoiceTrack && !q.HasSavedVoiceTrack);
                        // Remove synthetic VT slot again so step 11 queue assertion remains exact 4 music tracks
                        var syntheticVt = store.LiveQueue.First(q => q.IsVoiceTrack && !q.HasSavedVoiceTrack);
                        await store.ExecuteRundownCommandAsync(new RundownCommandRequestDto
                        {
                            Command = RundownCommandType.Remove,
                            TargetItemId = syntheticVt.Id,
                            OperatedBy = "TEST_CLEANUP"
                        });
                        await Task.Delay(120);

                        // 8. Assign to Cartwall (new seeded bank gives 8 blank pads cleanly)
                        var (cwOk, _, cwPage) = await client.CreateCartwallPageAsync("Journey Carts", "M4 Cart Bank");
                        Assert.True(cwOk);
                        await cartwall.RefreshAsync();
                        var bankSlots = (await client.GetCartsAsync(cwPage!.BankNumber)).OrderBy(b => b.SlotIndex).ToList();
                        Assert.True(bankSlots.Count >= 8);
                        var jingle1 = filteredJingles[0].Media;
                        await cartwall.AssignLibraryAssetToSlotAsync(bankSlots[0], jingle1);
                        var updatedSlot = (await client.GetCartsAsync(cwPage.BankNumber)).OrderBy(b => b.SlotIndex).First();
                        Assert.Equal(jingle1.Id, updatedSlot.MediaId);

                        // 9. Duplicate bytes reuse metadata without inflating Library count + corrupt/missing report explicit errors
                        var origT03 = vms.Single(v => v.Title == "Journey Track 03").Media;
                        await client.ImportMediaFileWithResultAsync(origT03 with { Title = "Curated Track Three Title", CueInMs = 300 });
                        var dupRes = await client.ImportMediaBatchAsync(new[]
                        {
                            StudioUiHelpers.BuildMediaDtoFromFilePath(duplicateCopy, 1, "Music"),
                            StudioUiHelpers.BuildMediaDtoFromFilePath(corruptFile, 1, "Music"),
                            StudioUiHelpers.BuildMediaDtoFromFilePath(missingFile, 1, "Music")
                        });
                        Assert.True(dupRes.Ok);
                        Assert.NotNull(dupRes.Data);
                        Assert.Equal(1, dupRes.Data!.ReusedCount);
                        Assert.Equal(2, dupRes.Data.FailedCount);
                        Assert.Equal(0, dupRes.Data.ImportedCount);
                        var t03After = (await client.GetMediaAsync()).Single(m => m.Id == origT03.Id);
                        Assert.Equal("Curated Track Three Title", t03After.Title);
                        Assert.Equal(300, t03After.CueInMs);
                        Assert.Equal(10, (await client.GetMediaAsync()).Count);

                        // 10. Stale ExpectedRundownVersion returns HTTP 409 Conflict without mutating queue
                        var staleRes = await client.ExecuteRundownCommandAsync(new RundownCommandRequestDto
                        {
                            Command = RundownCommandType.Move,
                            TargetItemId = q09.Id,
                            PositionMode = RundownInsertPositionMode.End,
                            ExpectedRundownVersion = Math.Max(0, store.RundownVersion - 1)
                        });
                        Assert.False(staleRes.Ok);
                        Assert.Equal(409, staleRes.StatusCode);
                        Assert.Equal(expectedOrder, staleRes.Snapshot!.UpcomingQueue.Select(q => q.Title).ToArray());

                        hostWindow.Close();
                        tcs.TrySetResult(null);
                    }
                    catch (Exception ex)
                    {
                        tcs.TrySetResult(ex);
                    }
                    finally
                    {
                        dispatcher.BeginInvokeShutdown(System.Windows.Threading.DispatcherPriority.Background);
                    }
                });
                System.Windows.Threading.Dispatcher.Run();
            });

            staThread.SetApartmentState(ApartmentState.STA);
            staThread.Start();
            var staErr = await tcs.Task;
            staThread.Join(5000);
            Assert.Null(staErr);
        }
        finally
        {
            await app.StopAsync();
        }

        // 11. Simulate Service / Orchestrator restart on same SQLite database and verify durable recovery
        using var repoReloaded = new PlayoutRepository(dbPath);
        await repoReloaded.InitializeDatabaseAsync();
        await using var engine2 = new NaudioBroadcastEngine { SimulationSpeedFactor = 1.0 };
        await engine2.InitializeAsync(new AudioDeviceDto { DriverType = AudioDriverType.VirtualBroadcastClock });
        using var orch2 = new PlayoutOrchestrator(engine2, repoReloaded, new BroadcastScheduleEvaluator(repoReloaded));
        await orch2.InitializeAsync();

        var snap2 = await orch2.GetRundownSnapshotAsync();
        Assert.Equal(new[] { "Journey Track 09", "Journey Track 07", "Journey Track 01", "Journey Track 02" },
            snap2.UpcomingQueue.Select(q => q.Title).ToArray());
        Assert.Equal(10, (await repoReloaded.GetMediaLibraryAsync()).Count);
    }

    [Fact]
    public async Task FinalVisual_WorkspacePreferencesHeroArtworkVisualizerAndDensity_Verified()
    {
        // 1. Isolated WorkspacePreferencesStore persistence + clamping check
        string prefsPath = Path.Combine(_tempDir, "nested", "workspace_prefs.json");
        var prefsStore = new KrystalPlayout.Desktop.WorkspacePreferencesStore(prefsPath);
        Assert.Equal(KrystalPlayout.Desktop.WorkspaceDensity.Standard, prefsStore.Current.Density);
        prefsStore.SetDensity(KrystalPlayout.Desktop.WorkspaceDensity.Compact);
        prefsStore.SetLeftPaneRatio(0.92); // Clamped to [0.30..0.65]
        Assert.Equal(0.65, prefsStore.Current.LeftPaneRatio, 2);
        prefsStore.SetLeftPaneRatio(0.38);

        var reloadedPrefs = new KrystalPlayout.Desktop.WorkspacePreferencesStore(prefsPath);
        Assert.Equal(KrystalPlayout.Desktop.WorkspaceDensity.Compact, reloadedPrefs.Current.Density);
        Assert.Equal(0.38, reloadedPrefs.Current.LeftPaneRatio, 2);

        // 2. Seed sidecar cover art next to an audio asset so TryLoadEmbeddedArtwork loads real bitmap
        string artFolder = Path.Combine(_tempDir, "album_art_track");
        Directory.CreateDirectory(artFolder);
        string trackPath = Path.Combine(artFolder, "hero_song.wav");
        await File.WriteAllBytesAsync(trackPath, new byte[256]);
        byte[] png1x1 = Convert.FromBase64String("iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAQAAAC1HAwCAAAAC0lEQVR42mP8/x8AAwMCAO+ip1sAAAAASUVORK5CYII=");
        await File.WriteAllBytesAsync(Path.Combine(artFolder, "cover.png"), png1x1);

        var tcs = new TaskCompletionSource<Exception?>();
        var staThread = new Thread(() =>
        {
            var dispatcher = System.Windows.Threading.Dispatcher.CurrentDispatcher;
            SynchronizationContext.SetSynchronizationContext(new System.Windows.Threading.DispatcherSynchronizationContext(dispatcher));
            if (System.Windows.Application.Current == null)
            {
                if (System.Windows.Application.ResourceAssembly == null)
                    System.Windows.Application.ResourceAssembly = typeof(KrystalPlayout.Desktop.App).Assembly;
                var wpfApp = new System.Windows.Application { ShutdownMode = System.Windows.ShutdownMode.OnExplicitShutdown };
                wpfApp.Resources.MergedDictionaries.Add(new System.Windows.ResourceDictionary
                {
                    Source = new Uri("/KrystalPlayout.Desktop;component/Themes/StudioTheme.xaml", UriKind.Relative)
                });
            }

            _ = dispatcher.InvokeAsync(() =>
            {
                try
                {
                    // 3. Density DynamicResources toggle cleanly between Standard & Compact
                    KrystalPlayout.Desktop.StudioUiHelpers.ApplyWorkspaceDensityResources(KrystalPlayout.Desktop.WorkspaceDensity.Standard);
                    Assert.Equal(31.0, (double)System.Windows.Application.Current!.Resources["StudioAirLogRowHeight"]);
                    Assert.Equal(34.0, (double)System.Windows.Application.Current.Resources["StudioStackPlaySize"]);

                    KrystalPlayout.Desktop.StudioUiHelpers.ApplyWorkspaceDensityResources(KrystalPlayout.Desktop.WorkspaceDensity.Compact);
                    Assert.Equal(25.0, (double)System.Windows.Application.Current.Resources["StudioAirLogRowHeight"]);
                    Assert.Equal(28.0, (double)System.Windows.Application.Current.Resources["StudioStackPlaySize"]);
                    KrystalPlayout.Desktop.StudioUiHelpers.ApplyWorkspaceDensityResources(KrystalPlayout.Desktop.WorkspaceDensity.Standard);

                    // 4. Hero On-Air Deck artwork + EOM warning + 12-bar visualizer response inside a loaded WPF Window
                    var stackWidget = new KrystalPlayout.Desktop.Controls.BroadcastStackWidget();
                    var playlistWidget = new KrystalPlayout.Desktop.Controls.BroadcastPlaylistWidget();
                    var hostWindow = new System.Windows.Window
                    {
                        Width = 1100,
                        Height = 760,
                        ShowInTaskbar = false,
                        WindowStyle = System.Windows.WindowStyle.None,
                        Left = -32000,
                        Top = -32000,
                        Content = new System.Windows.Controls.StackPanel
                        {
                            Children = { stackWidget, playlistWidget }
                        }
                    };
                    hostWindow.Show();
                    hostWindow.UpdateLayout();

                    Assert.Equal(31.0, playlistWidget.PlaylistGrid.RowHeight);
                    // Verify RowHeight tracks dynamic resource cleanly!
                    KrystalPlayout.Desktop.StudioUiHelpers.ApplyWorkspaceDensityResources(KrystalPlayout.Desktop.WorkspaceDensity.Compact);
                    hostWindow.UpdateLayout();
                    Assert.Equal(25.0, playlistWidget.PlaylistGrid.RowHeight);
                    KrystalPlayout.Desktop.StudioUiHelpers.ApplyWorkspaceDensityResources(KrystalPlayout.Desktop.WorkspaceDensity.Standard);
                    hostWindow.UpdateLayout();
                    Assert.Equal(31.0, playlistWidget.PlaylistGrid.RowHeight);

                    stackWidget.ApplyTelemetry(new PlaybackTelemetryDto
                    {
                        Status = PlaybackStatus.Playing,
                        LeftLevelDb = -6.0,
                        RightLevelDb = -8.0,
                        ElapsedMs = 176000,
                        TotalDurationMs = 180000,
                        RemainingMs = 4000, // Final 5s triggers red EOM alert
                        ProgressPercent = 97.7,
                        NowPlaying = new QueueItemDto
                        {
                            Id = "Q-HERO-1",
                            MediaId = "MED-HERO-1",
                            MediaNumber = "MUS-909",
                            Title = "Grace Morning Anthem",
                            Artist = "Krystal Choir",
                            CategoryName = "Music",
                            FilePath = trackPath,
                            DurationMs = 180000
                        }
                    });

                    Assert.Equal("MUS-909", stackWidget.NowPlayingMediaBadgeText.Text);
                    Assert.Equal(System.Windows.Visibility.Visible, stackWidget.NowPlayingArtworkImage.Visibility);
                    Assert.Equal(System.Windows.Visibility.Collapsed, stackWidget.NowPlayingArtworkGlyph.Visibility);
                    Assert.Equal(System.Windows.Visibility.Collapsed, stackWidget.PlayPausePlayGlyph.Visibility);
                    Assert.Equal(System.Windows.Visibility.Visible, stackWidget.PlayPausePauseGlyph.Visibility);
                    Assert.Equal(14, stackWidget.AudioVisualizerPanel.Children.Count);
                    Assert.Contains(stackWidget.AudioVisualizerPanel.Children.Cast<System.Windows.Controls.Border>(),
                        b => b.RenderTransform is System.Windows.Media.ScaleTransform st && st.ScaleY > 0.25);
                    var remBrush = Assert.IsType<System.Windows.Media.SolidColorBrush>(stackWidget.RemainingTimeText.Foreground);
                    Assert.Equal(System.Windows.Media.Color.FromRgb(248, 113, 113), remBrush.Color);

                    // Clicking nested <Run> inside TextBlock must resolve parent visual safely without throwing InvalidOperationException
                    var runElement = new System.Windows.Documents.Run("Sample Artist");
                    var hostTextBlock = new System.Windows.Controls.TextBlock();
                    hostTextBlock.Inlines.Add(runElement);
                    var resolvedStack = KrystalPlayout.Desktop.StudioUiHelpers.FindVisualParent<KrystalPlayout.Desktop.Controls.BroadcastStackWidget>(runElement);
                    Assert.Null(resolvedStack);
                    stackWidget.StackInsertSelectedBtn.Visibility = System.Windows.Visibility.Visible;
                    stackWidget.StackInsertSelectedBtn.Content = hostTextBlock;
                    hostWindow.UpdateLayout();
                    Assert.Same(stackWidget, KrystalPlayout.Desktop.StudioUiHelpers.FindVisualParent<KrystalPlayout.Desktop.Controls.BroadcastStackWidget>(runElement));

                    // Silence / Stopped drops visualizer bars to resting 0.2 scale & restores fallback icon without locked files
                    stackWidget.ApplyTelemetry(new PlaybackTelemetryDto
                    {
                        Status = PlaybackStatus.Stopped,
                        LeftLevelDb = -96.0,
                        RightLevelDb = -96.0,
                        NowPlaying = null
                    });
                    Assert.Equal(System.Windows.Visibility.Collapsed, stackWidget.NowPlayingArtworkImage.Visibility);
                    Assert.Equal(System.Windows.Visibility.Visible, stackWidget.NowPlayingArtworkGlyph.Visibility);
                    Assert.Equal(System.Windows.Visibility.Visible, stackWidget.PlayPausePlayGlyph.Visibility);
                    Assert.Equal(System.Windows.Visibility.Collapsed, stackWidget.PlayPausePauseGlyph.Visibility);
                    Assert.All(stackWidget.AudioVisualizerPanel.Children.Cast<System.Windows.Controls.Border>(),
                        b => Assert.Equal(0.2, Assert.IsType<System.Windows.Media.ScaleTransform>(b.RenderTransform).ScaleY, 2));

                    hostWindow.Close();
                    tcs.TrySetResult(null);
                }
                catch (Exception ex)
                {
                    tcs.TrySetResult(ex);
                }
                finally
                {
                    dispatcher.BeginInvokeShutdown(System.Windows.Threading.DispatcherPriority.Background);
                }
            });
            System.Windows.Threading.Dispatcher.Run();
        });
        staThread.SetApartmentState(ApartmentState.STA);
        staThread.Start();
        var err = await tcs.Task;
        staThread.Join(5000);
        Assert.Null(err);
    }

    [Fact]
    public async Task FinalVisual_FullMainWindowHeroStackAirLogCompactAndSavedPlaylists_CapturesVisualProof()
    {
        await _repo.InitializeDatabaseAsync();
        await _repo.SetSettingAsync("StationName", "KRYSTAL 99.5 FM");

        string artFolder = Path.Combine(_tempDir, "hero_art");
        Directory.CreateDirectory(artFolder);

        var songs = new[]
        {
            ("MED-VIS-1", "MUS-801", "Song Of Angels (Live)", "Judikay", MediaCategoryType.Music, "Music", 300000L, PlaybackSourceType.AutomatedPlaylist),
            ("MED-VIS-2", "MUS-802", "See What The Lord Has Done", "Nathaniel Bassey", MediaCategoryType.Music, "Music", 451000L, PlaybackSourceType.AutomatedPlaylist),
            ("MED-VIS-3", "ADV-803", "MTN 5G Ultra Broadcast Spot", "MTN Communications", MediaCategoryType.Advertisements, "Advertisements", 30000L, PlaybackSourceType.CommercialBreak),
            ("MED-VIS-4", "MUS-804", "Good God (Official Anthem)", "Moses Bliss", MediaCategoryType.Music, "Music", 346000L, PlaybackSourceType.AutomatedPlaylist)
        };
        foreach (var s in songs)
        {
            string fp = Path.Combine(artFolder, $"{s.Item2}.wav");
            await File.WriteAllBytesAsync(fp, new byte[256]);
            await _repo.UpsertMediaItemAsync(new MediaItemDto
            {
                Id = s.Item1,
                MediaNumber = s.Item2,
                Title = s.Item3,
                Artist = s.Item4,
                CategoryId = (int)s.Item5,
                CategoryName = s.Item6,
                FilePath = fp,
                DurationMs = s.Item7
            });
        }

        await _repo.SavePlaylistAsync(new PlaylistDto
        {
            Id = "PL-VIS-1",
            Name = "Morning Praise Drive",
            Description = "Curated morning template",
            Items = new List<PlaylistItemDto>
            {
                new() { MediaId = "MED-VIS-1", Position = 0 },
                new() { MediaId = "MED-VIS-2", Position = 1 },
                new() { MediaId = "MED-VIS-4", Position = 2 }
            }
        });

        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        builder.Services.AddSingleton(_repo);
        builder.Services.AddSingleton<StationClock>();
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

        string screenshotOut = @"C:\Users\CHRIS\.gemini\antigravity\brain\369d2046-2507-40a3-96c3-5be469e29ba4\smoke_final";
        Directory.CreateDirectory(screenshotOut);

        try
        {
            string baseAddress = app.Services.GetRequiredService<IServer>()
                .Features.Get<IServerAddressesFeature>()!
                .Addresses.First();

            var engine = app.Services.GetRequiredService<IAudioEngine>();
            await engine.InitializeAsync(new AudioDeviceDto { DriverType = AudioDriverType.VirtualBroadcastClock });
            var orchestrator = app.Services.GetRequiredService<PlayoutOrchestrator>();
            await orchestrator.InitializeAsync();

            foreach (var s in songs)
            {
                string fp = Path.Combine(artFolder, $"{s.Item2}.wav");
                await orchestrator.EnqueueItemInternalAsync(new QueueItemDto
                {
                    Id = $"Q-{s.Item2}",
                    MediaId = s.Item1,
                    MediaNumber = s.Item2,
                    Title = s.Item3,
                    Artist = s.Item4,
                    CategoryName = s.Item6,
                    FilePath = fp,
                    DurationMs = s.Item7,
                    Source = s.Item8,
                    RtmsScheduleId = s.Item8 == PlaybackSourceType.CommercialBreak ? 8801 : null,
                    AddedBy = s.Item8 == PlaybackSourceType.CommercialBreak ? "RTMS_SCHEDULER" : "Morning Praise Drive"
                });
            }

            string isolatedPrefs = Path.Combine(_tempDir, "win_prefs.json");
            var tcs = new TaskCompletionSource<Exception?>();
            var staThread = new Thread(() =>
            {
                var dispatcher = System.Windows.Threading.Dispatcher.CurrentDispatcher;
                SynchronizationContext.SetSynchronizationContext(new System.Windows.Threading.DispatcherSynchronizationContext(dispatcher));
                if (System.Windows.Application.Current == null)
                {
                    if (System.Windows.Application.ResourceAssembly == null)
                        System.Windows.Application.ResourceAssembly = typeof(KrystalPlayout.Desktop.App).Assembly;
                    var wpfApp = new System.Windows.Application { ShutdownMode = System.Windows.ShutdownMode.OnExplicitShutdown };
                    wpfApp.Resources.MergedDictionaries.Add(new System.Windows.ResourceDictionary
                    {
                        Source = new Uri("/KrystalPlayout.Desktop;component/Themes/StudioTheme.xaml", UriKind.Relative)
                    });
                }

                _ = dispatcher.InvokeAsync(async () =>
                {
                    try
                    {
                        // Render a clean 128x128 gradient broadcast cover art image locally for the test track
                        var dv = new System.Windows.Media.DrawingVisual();
                        using (var dc = dv.RenderOpen())
                        {
                            var brush = new System.Windows.Media.LinearGradientBrush(
                                System.Windows.Media.Color.FromRgb(16, 185, 129),
                                System.Windows.Media.Color.FromRgb(30, 58, 138),
                                45);
                            dc.DrawRectangle(brush, null, new System.Windows.Rect(0, 0, 128, 128));
                            dc.DrawEllipse(new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromArgb(70, 255, 255, 255)), null, new System.Windows.Point(64, 64), 38, 38);
                            dc.DrawEllipse(new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromRgb(10, 17, 28)), null, new System.Windows.Point(64, 64), 12, 12);
                        }
                        var rtb = new System.Windows.Media.Imaging.RenderTargetBitmap(128, 128, 96, 96, System.Windows.Media.PixelFormats.Pbgra32);
                        rtb.Render(dv);
                        var enc = new System.Windows.Media.Imaging.PngBitmapEncoder();
                        enc.Frames.Add(System.Windows.Media.Imaging.BitmapFrame.Create(rtb));
                        using (var fs = File.Create(Path.Combine(artFolder, "cover.png")))
                            enc.Save(fs);

                        var mainWin = new KrystalPlayout.Desktop.MainWindow(baseAddress, isolatedPrefs)
                        {
                            Width = 1366,
                            Height = 768,
                            Left = -32000,
                            Top = -32000,
                            ShowInTaskbar = false
                        };
                        mainWin.Show();
                        await Task.Delay(750);

                        // Apply simulated active playback telemetry so Hero Deck renders live artwork + visualizer + EOM bar
                        mainWin.StudioStackWidget.ApplyTelemetry(new PlaybackTelemetryDto
                        {
                            Status = PlaybackStatus.Playing,
                            LeftLevelDb = -5.5,
                            RightLevelDb = -7.0,
                            ElapsedMs = 82500,
                            TotalDurationMs = 300000,
                            RemainingMs = 217500,
                            ProgressPercent = 27.5,
                            NowPlaying = new QueueItemDto
                            {
                                Id = "Q-MUS-801",
                                MediaId = "MED-VIS-1",
                                MediaNumber = "MUS-801",
                                Title = "Song Of Angels (Live)",
                                Artist = "Judikay",
                                CategoryName = "Music",
                                FilePath = Path.Combine(artFolder, "MUS-801.wav"),
                                DurationMs = 300000
                            },
                            NextItem = new QueueItemDto
                            {
                                Id = "Q-MUS-802",
                                MediaId = "MED-VIS-2",
                                MediaNumber = "MUS-802",
                                Title = "See What The Lord Has Done",
                                Artist = "Nathaniel Bassey",
                                CategoryName = "Music",
                                FilePath = Path.Combine(artFolder, "MUS-802.wav"),
                                DurationMs = 451000,
                                EstimatedAirTime = "12:04:15"
                            }
                        });

                        async Task CaptureScreenAsync(string name, int w = 1600, int h = 900)
                        {
                            mainWin.Width = w;
                            mainWin.Height = h;
                            mainWin.UpdateLayout();
                            string p = Path.Combine(screenshotOut, name);
                            await KrystalPlayout.Desktop.StudioScreenshotHarness.CaptureSingleViewPngAsync(mainWin, p, w, h);
                            Assert.True(File.Exists(p), $"Screenshot {name} was not created");
                            Assert.True(new FileInfo(p).Length > 10_000, $"Screenshot {name} looked empty");
                        }

                        await CaptureScreenAsync("01_hero_standard.png", 1600, 900);

                        mainWin.SetWorkspaceDensity(KrystalPlayout.Desktop.WorkspaceDensity.Compact, persist: true);
                        await CaptureScreenAsync("02_hero_compact.png", 1366, 768);
                        mainWin.SetWorkspaceDensity(KrystalPlayout.Desktop.WorkspaceDensity.Standard, persist: false);

                        mainWin.NavPlaylistsRadio.IsChecked = true;
                        await Task.Delay(120);
                        await CaptureScreenAsync("03_saved_playlists.png", 1600, 900);

                        mainWin.NavLibraryRadio.IsChecked = true;
                        await Task.Delay(120);
                        await CaptureScreenAsync("04_media_library.png", 1600, 900);

                        mainWin.NavCartwallRadio.IsChecked = true;
                        await Task.Delay(120);
                        await CaptureScreenAsync("05_cartwall.png", 1600, 900);

                        mainWin.NavAudioEditorRadio.IsChecked = true;
                        await Task.Delay(120);
                        await CaptureScreenAsync("06_audio_editor.png", 1600, 900);

                        mainWin.NavVoiceTrackerRadio.IsChecked = true;
                        await Task.Delay(120);
                        await CaptureScreenAsync("07_voice_tracker.png", 1600, 900);

                        mainWin.NavSchedulerRadio.IsChecked = true;
                        await Task.Delay(120);
                        await CaptureScreenAsync("08_scheduler.png", 1600, 900);

                        mainWin.NavRtmsRadio.IsChecked = true;
                        await Task.Delay(120);
                        await CaptureScreenAsync("09_rtms_ads.png", 1600, 900);

                        mainWin.NavLogsRadio.IsChecked = true;
                        await Task.Delay(120);
                        await CaptureScreenAsync("10_logs.png", 1600, 900);

                        mainWin.NavDiagnosticsRadio.IsChecked = true;
                        await Task.Delay(120);
                        await CaptureScreenAsync("11_devices.png", 1600, 900);

                        mainWin.NavSettingsRadio.IsChecked = true;
                        await Task.Delay(120);
                        await CaptureScreenAsync("12_settings.png", 1600, 900);

                        mainWin.CloseWithoutPrompt();
                        tcs.TrySetResult(null);
                    }
                    catch (Exception ex)
                    {
                        tcs.TrySetResult(ex);
                    }
                    finally
                    {
                        dispatcher.BeginInvokeShutdown(System.Windows.Threading.DispatcherPriority.Background);
                    }
                });
                System.Windows.Threading.Dispatcher.Run();
            });
            staThread.SetApartmentState(ApartmentState.STA);
            staThread.Start();
            var err = await tcs.Task;
            staThread.Join(10000);
            Assert.Null(err);
        }
        finally
        {
            await app.StopAsync();
        }
    }

    [Fact]
    public async Task RefinementPass_ArtworkSidecarAirLogStatusesStackHierarchyAndMultiResolution_Verified()
    {
        await _repo.InitializeDatabaseAsync();
        await _repo.SetSettingAsync("StationName", "KRYSTAL 99.5 FM");

        string artFolder = Path.Combine(_tempDir, "refined_art");
        Directory.CreateDirectory(artFolder);

        // 1. Track-specific PNG sidecar (MUS-REF-1.png) + FLAC METADATA_BLOCK_PICTURE (FLAC-REF-1.flac)
        string sidecarTrack = Path.Combine(artFolder, "MUS-REF-1.wav");
        await File.WriteAllBytesAsync(sidecarTrack, new byte[256]);
        string sidecarPng = Path.Combine(artFolder, "MUS-REF-1.png");
        byte[] encodedPng;
        {
            var dv = new System.Windows.Media.DrawingVisual();
            using (var dc = dv.RenderOpen())
            {
                var brush = new System.Windows.Media.LinearGradientBrush(
                    System.Windows.Media.Color.FromRgb(37, 99, 235),
                    System.Windows.Media.Color.FromRgb(16, 185, 129),
                    45);
                dc.DrawRectangle(brush, null, new System.Windows.Rect(0, 0, 128, 128));
                dc.DrawEllipse(new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromArgb(90, 255, 255, 255)), null, new System.Windows.Point(64, 64), 40, 40);
                dc.DrawEllipse(new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromRgb(15, 23, 42)), null, new System.Windows.Point(64, 64), 14, 14);
            }
            var rtb = new System.Windows.Media.Imaging.RenderTargetBitmap(128, 128, 96, 96, System.Windows.Media.PixelFormats.Pbgra32);
            rtb.Render(dv);
            var enc = new System.Windows.Media.Imaging.PngBitmapEncoder();
            enc.Frames.Add(System.Windows.Media.Imaging.BitmapFrame.Create(rtb));
            using var ms = new MemoryStream();
            enc.Save(ms);
            encodedPng = ms.ToArray();
            await File.WriteAllBytesAsync(sidecarPng, encodedPng);
        }

        // Minimal valid FLAC stream with METADATA_BLOCK_PICTURE (type 6, last block)
        string flacPath = Path.Combine(artFolder, "FLAC-REF-1.flac");
        {
            byte[] mime = System.Text.Encoding.ASCII.GetBytes("image/png");
            int picBlockLen = 4 + 4 + mime.Length + 4 + 16 + 4 + encodedPng.Length;
            await using var fs = File.Create(flacPath);
            fs.Write(System.Text.Encoding.ASCII.GetBytes("fLaC"));
            fs.WriteByte(0x86); // Last=1, Type=6 (PICTURE)
            fs.WriteByte((byte)((picBlockLen >> 16) & 0xFF));
            fs.WriteByte((byte)((picBlockLen >> 8) & 0xFF));
            fs.WriteByte((byte)(picBlockLen & 0xFF));
            void WriteBeInt32(int v)
            {
                fs.WriteByte((byte)((v >> 24) & 0xFF));
                fs.WriteByte((byte)((v >> 16) & 0xFF));
                fs.WriteByte((byte)((v >> 8) & 0xFF));
                fs.WriteByte((byte)(v & 0xFF));
            }
            WriteBeInt32(3); // Cover (front)
            WriteBeInt32(mime.Length);
            fs.Write(mime);
            WriteBeInt32(0); // description len
            WriteBeInt32(128); // width
            WriteBeInt32(128); // height
            WriteBeInt32(32);  // depth
            WriteBeInt32(0);   // colors
            WriteBeInt32(encodedPng.Length);
            fs.Write(encodedPng);
        }

        // Track with NO artwork to exercise polished fallback vinyl layer
        string noArtTrack = Path.Combine(artFolder, "MUS-NOART-2.wav");
        await File.WriteAllBytesAsync(noArtTrack, new byte[256]);
        string vtPath = Path.Combine(artFolder, "VT-101.wav");
        await File.WriteAllBytesAsync(vtPath, new byte[256]);
        string adPath = Path.Combine(artFolder, "ADV-501.wav");
        await File.WriteAllBytesAsync(adPath, new byte[256]);

        await _repo.UpsertMediaItemAsync(new MediaItemDto { Id = "MED-R-1", MediaNumber = "MUS-801", Title = "Song Of Angels (Live)", Artist = "Judikay", CategoryId = 1, CategoryName = "Music", FilePath = sidecarTrack, DurationMs = 267000, PlayCount = 7 });
        await _repo.UpsertMediaItemAsync(new MediaItemDto { Id = "MED-R-2", MediaNumber = "MUS-802", Title = "See What The Lord Has Done", Artist = "Nathaniel Bassey", CategoryId = 1, CategoryName = "Music", FilePath = noArtTrack, DurationMs = 451000, PlayCount = 3 });
        await _repo.UpsertMediaItemAsync(new MediaItemDto { Id = "MED-R-3", MediaNumber = "ADV-501", Title = "MTN 5G Ultra Promo Spot", Artist = "MTN Communications", CategoryId = 2, CategoryName = "Advertisements", FilePath = adPath, DurationMs = 30000, PlayCount = 12 });
        await _repo.UpsertMediaItemAsync(new MediaItemDto { Id = "MED-R-4", MediaNumber = "VT-101", Title = "Drive Show Mic Link #1", Artist = "Presenter Chris", CategoryId = 4, CategoryName = "VoiceTracks", FilePath = vtPath, DurationMs = 28000, PlayCount = 1 });

        // Historical Air Log rows covering Completed, Partial, Missed (staying within station today even right after midnight)
        var nowUtc = DateTime.UtcNow;
        foreach (var (idx, status, title) in new[]
        {
            (1, PlaybackRecordStatus.Completed, "Good God (Official Anthem)"),
            (2, PlaybackRecordStatus.PartiallyPlayed, "Idinma (Studio Cut)"),
            (3, PlaybackRecordStatus.Missed, "Top-of-Hour Network Sponsor")
        })
        {
            await _repo.RecordPlaybackLogAsync(new PlaybackLogDto
            {
                Id = $"LOG-REF-{idx}",
                MediaId = "MED-R-1",
                MediaNumber = $"LOG-0{idx}",
                MediaTitle = title,
                MediaArtist = idx == 3 ? "MTN Communications" : "Judikay",
                MediaCategory = idx == 3 ? "Advertisements" : "Music",
                StartedAtUtc = nowUtc.AddSeconds(-45 + idx * 10),
                ExpectedDurationMs = 180000,
                PlayedDurationMs = status == PlaybackRecordStatus.Completed ? 180000 : (status == PlaybackRecordStatus.Missed ? 0 : 72000),
                CompletionStatus = status,
                PlaybackSource = PlaybackSourceType.AutomatedPlaylist
            });
        }

        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        builder.Services.AddSingleton(_repo);
        builder.Services.AddSingleton<StationClock>();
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

        string screenshotOut = @"C:\Users\CHRIS\.gemini\antigravity\brain\369d2046-2507-40a3-96c3-5be469e29ba4\smoke_refined";
        Directory.CreateDirectory(screenshotOut);

        try
        {
            string baseAddress = app.Services.GetRequiredService<IServer>()
                .Features.Get<IServerAddressesFeature>()!
                .Addresses.First();

            var engine = app.Services.GetRequiredService<IAudioEngine>();
            await engine.InitializeAsync(new AudioDeviceDto { DriverType = AudioDriverType.VirtualBroadcastClock });
            var orchestrator = app.Services.GetRequiredService<PlayoutOrchestrator>();
            await orchestrator.InitializeAsync();

            await orchestrator.EnqueueItemInternalAsync(new QueueItemDto { Id = "Q-REF-1", MediaId = "MED-R-1", MediaNumber = "MUS-801", Title = "Song Of Angels (Live)", Artist = "Judikay", CategoryName = "Music", FilePath = sidecarTrack, DurationMs = 267000, AddedBy = "Afternoon Drive" });
            await orchestrator.EnqueueItemInternalAsync(new QueueItemDto { Id = "Q-REF-2", MediaId = "MED-R-2", MediaNumber = "MUS-802", Title = "See What The Lord Has Done", Artist = "Nathaniel Bassey", CategoryName = "Music", FilePath = noArtTrack, DurationMs = 451000, AddedBy = "Afternoon Drive" });
            await orchestrator.EnqueueItemInternalAsync(new QueueItemDto { Id = "Q-REF-3", MediaId = "MED-R-3", MediaNumber = "ADV-501", Title = "MTN 5G Ultra Promo Spot", Artist = "MTN Communications", CategoryName = "Advertisements", FilePath = adPath, DurationMs = 30000, Source = PlaybackSourceType.CommercialBreak, RtmsScheduleId = 9001, LockKind = QueueLockKind.RtmsCommercialLocked, AddedBy = "RTMS_SCHEDULER" });
            await orchestrator.EnqueueItemInternalAsync(new QueueItemDto { Id = "Q-REF-4", MediaId = "MED-R-4", MediaNumber = "VT-101", Title = "Drive Show Mic Link #1", Artist = "Presenter Chris", CategoryName = "VoiceTracks", FilePath = vtPath, DurationMs = 28000, IsVoiceTrack = true, HasSavedVoiceTrack = true, ItemOrigin = "VT", AddedBy = "VOICE_TRACKER" });

            string isolatedPrefs = Path.Combine(_tempDir, "win_prefs_refined.json");
            var tcs = new TaskCompletionSource<Exception?>();
            var staThread = new Thread(() =>
            {
                var dispatcher = System.Windows.Threading.Dispatcher.CurrentDispatcher;
                SynchronizationContext.SetSynchronizationContext(new System.Windows.Threading.DispatcherSynchronizationContext(dispatcher));
                if (System.Windows.Application.Current == null)
                {
                    if (System.Windows.Application.ResourceAssembly == null)
                        System.Windows.Application.ResourceAssembly = typeof(KrystalPlayout.Desktop.App).Assembly;
                    var wpfApp = new System.Windows.Application { ShutdownMode = System.Windows.ShutdownMode.OnExplicitShutdown };
                    wpfApp.Resources.MergedDictionaries.Add(new System.Windows.ResourceDictionary
                    {
                        Source = new Uri("/KrystalPlayout.Desktop;component/Themes/StudioTheme.xaml", UriKind.Relative)
                    });
                }

                _ = dispatcher.InvokeAsync(async () =>
                {
                    try
                    {
                        // Assert upgraded artwork extraction directly on STA
                        Assert.NotNull(KrystalPlayout.Desktop.StudioUiHelpers.TryLoadEmbeddedArtwork(sidecarTrack));
                        Assert.NotNull(KrystalPlayout.Desktop.StudioUiHelpers.TryLoadEmbeddedArtwork(flacPath));
                        Assert.Null(KrystalPlayout.Desktop.StudioUiHelpers.TryLoadEmbeddedArtwork(noArtTrack));

                        var mainWin = new KrystalPlayout.Desktop.MainWindow(baseAddress, isolatedPrefs)
                        {
                            Width = 1600,
                            Height = 900,
                            Left = -32000,
                            Top = -32000,
                            ShowInTaskbar = false
                        };
                        mainWin.Show();
                        await Task.Delay(800);

                        // Apply live telemetry WITH track-specific artwork (MUS-REF-1.png)
                        mainWin.StudioStackWidget.ApplyTelemetry(new PlaybackTelemetryDto
                        {
                            Status = PlaybackStatus.Playing,
                            LeftLevelDb = -4.5,
                            RightLevelDb = -6.0,
                            ElapsedMs = 82500,
                            TotalDurationMs = 267000,
                            RemainingMs = 184500,
                            ProgressPercent = 30.9,
                            NowPlaying = new QueueItemDto
                            {
                                Id = "Q-REF-NP",
                                MediaId = "MED-R-1",
                                MediaNumber = "MUS-801",
                                Title = "Song Of Angels (Live)",
                                Artist = "Judikay",
                                CategoryName = "Music",
                                FilePath = sidecarTrack,
                                DurationMs = 267000,
                                AddedBy = "Afternoon Drive"
                            },
                            NextItem = new QueueItemDto
                            {
                                Id = "Q-REF-2",
                                MediaId = "MED-R-2",
                                MediaNumber = "MUS-802",
                                Title = "See What The Lord Has Done",
                                Artist = "Nathaniel Bassey",
                                CategoryName = "Music",
                                FilePath = noArtTrack,
                                DurationMs = 451000,
                                EstimatedAirTime = "23:44:10"
                            }
                        });

                        // Verify Air Log columns & filter modes (All / Upcoming / Ads / History)
                        var grid = mainWin.AdvancedPlaylistWidget.PlaylistGrid;
                        Assert.Equal(11, grid.Columns.Count);
                        mainWin.AdvancedPlaylistWidget.SetRundownFilterMode("ADS");
                        await Task.Delay(60);
                        mainWin.AdvancedPlaylistWidget.SetRundownFilterMode("HISTORY");
                        await Task.Delay(60);
                        mainWin.AdvancedPlaylistWidget.SetRundownFilterMode("ALL");
                        await Task.Delay(120);

                        await KrystalPlayout.Desktop.StudioScreenshotHarness.CaptureSingleViewPngAsync(
                            mainWin, Path.Combine(screenshotOut, "01_onair_refined_1600.png"), 1600, 900);

                        // Switch NowPlaying to track with NO artwork to verify polished fallback rings
                        mainWin.StudioStackWidget.ApplyTelemetry(new PlaybackTelemetryDto
                        {
                            Status = PlaybackStatus.Playing,
                            LeftLevelDb = -8.0,
                            RightLevelDb = -9.0,
                            ElapsedMs = 31200,
                            TotalDurationMs = 451000,
                            RemainingMs = 419800,
                            ProgressPercent = 6.9,
                            NowPlaying = new QueueItemDto
                            {
                                Id = "Q-REF-2",
                                MediaId = "MED-R-2",
                                MediaNumber = "MUS-802",
                                Title = "See What The Lord Has Done",
                                Artist = "Nathaniel Bassey",
                                CategoryName = "Music",
                                FilePath = noArtTrack,
                                DurationMs = 451000,
                                AddedBy = "Afternoon Drive"
                            }
                        });
                        await KrystalPlayout.Desktop.StudioScreenshotHarness.CaptureSingleViewPngAsync(
                            mainWin, Path.Combine(screenshotOut, "02_onair_fallback_1600.png"), 1600, 900);

                        // Assert enlarged Hero artwork border (134x134) and responsive Air Log column auto-fitting
                        Assert.Equal(134.0, mainWin.StudioStackWidget.NowPlayingArtworkBorder.Width);
                        mainWin.AdvancedPlaylistWidget.ApplyResponsiveAirLogColumns(900);
                        Assert.Equal(System.Windows.Visibility.Visible, mainWin.AdvancedPlaylistWidget.ColMediaId.Visibility);
                        mainWin.SetWorkspaceDensity(KrystalPlayout.Desktop.WorkspaceDensity.Compact, persist: true);
                        await KrystalPlayout.Desktop.StudioScreenshotHarness.CaptureSingleViewPngAsync(
                            mainWin, Path.Combine(screenshotOut, "03_onair_refined_1366.png"), 1366, 768);

                        mainWin.SetWorkspaceDensity(KrystalPlayout.Desktop.WorkspaceDensity.Standard, persist: false);
                        await KrystalPlayout.Desktop.StudioScreenshotHarness.CaptureSingleViewPngAsync(
                            mainWin, Path.Combine(screenshotOut, "04_onair_refined_1280.png"), 1280, 720);
                        Assert.Equal(System.Windows.Visibility.Collapsed, mainWin.AdvancedPlaylistWidget.ColMediaId.Visibility);

                        foreach (var png in new[] { "01_onair_refined_1600.png", "02_onair_fallback_1600.png", "03_onair_refined_1366.png", "04_onair_refined_1280.png" })
                        {
                            var full = Path.Combine(screenshotOut, png);
                            Assert.True(File.Exists(full), $"Expected refined screenshot {png}");
                            Assert.True(new FileInfo(full).Length > 15_000, $"Screenshot {png} looks empty");
                        }

                        mainWin.CloseWithoutPrompt();
                        tcs.TrySetResult(null);
                    }
                    catch (Exception ex)
                    {
                        tcs.TrySetResult(ex);
                    }
                    finally
                    {
                        dispatcher.BeginInvokeShutdown(System.Windows.Threading.DispatcherPriority.Background);
                    }
                });
                System.Windows.Threading.Dispatcher.Run();
            });
            staThread.SetApartmentState(ApartmentState.STA);
            staThread.Start();
            var err = await tcs.Task;
            staThread.Join(12000);
            Assert.Null(err);
        }
        finally
        {
            await app.StopAsync();
        }
    }

    [Fact]
    public async Task MvpValidation_ContinuousBackgroundPlayout_RealPcmMetering_FadeAndRestartIntegrity_Verified()
    {
        static void WriteAsymmetricStereoWav(string path, int durationMs, double leftAmp, double rightAmp)
        {
            const int sampleRate = 44100;
            const short channels = 2;
            const short bitsPerSample = 16;
            int totalFrames = (sampleRate * durationMs) / 1000;
            int dataBytes = totalFrames * channels * (bitsPerSample / 8);

            using var bw = new BinaryWriter(File.Create(path));
            bw.Write(System.Text.Encoding.ASCII.GetBytes("RIFF"));
            bw.Write(36 + dataBytes);
            bw.Write(System.Text.Encoding.ASCII.GetBytes("WAVE"));
            bw.Write(System.Text.Encoding.ASCII.GetBytes("fmt "));
            bw.Write(16);
            bw.Write((short)1); // PCM
            bw.Write(channels);
            bw.Write(sampleRate);
            bw.Write(sampleRate * channels * (bitsPerSample / 8));
            bw.Write((short)(channels * (bitsPerSample / 8)));
            bw.Write(bitsPerSample);
            bw.Write(System.Text.Encoding.ASCII.GetBytes("data"));
            bw.Write(dataBytes);

            for (int f = 0; f < totalFrames; f++)
            {
                double sine = Math.Sin(2.0 * Math.PI * 1000.0 * f / sampleRate);
                short l = (short)Math.Clamp(sine * leftAmp * 32767.0, short.MinValue, short.MaxValue);
                short r = (short)Math.Clamp(sine * rightAmp * 32767.0, short.MinValue, short.MaxValue);
                bw.Write(l);
                bw.Write(r);
            }
        }

        string track1Path = Path.Combine(_tempDir, "tone_track1.wav");
        string track2Path = Path.Combine(_tempDir, "tone_track2.wav");
        // Track 1: Left = -6 dBFS (~0.501), Right = -18 dBFS (~0.126) for 3600 ms
        WriteAsymmetricStereoWav(track1Path, 3600, 0.501187, 0.125892);
        // Track 2: Left = -3 dBFS (~0.708), Right = -3 dBFS (~0.708) for 3600 ms
        WriteAsymmetricStereoWav(track2Path, 3600, 0.707945, 0.707945);

        await _repo.InitializeDatabaseAsync();
        await _repo.UpsertMediaItemAsync(new MediaItemDto { Id = "MED-VAL-1", MediaNumber = "VAL-01", Title = "Validation Track One", Artist = "Test Sine L-6/R-18", CategoryId = 1, CategoryName = "Music", FilePath = track1Path, DurationMs = 3600, PlayCount = 0 });
        await _repo.UpsertMediaItemAsync(new MediaItemDto { Id = "MED-VAL-2", MediaNumber = "VAL-02", Title = "Validation Track Two", Artist = "Test Sine L-3/R-3", CategoryId = 1, CategoryName = "Music", FilePath = track2Path, DurationMs = 3600, PlayCount = 0 });

        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        builder.Services.AddSingleton(_repo);
        builder.Services.AddSingleton<StationClock>();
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

            await orchestrator.EnqueueItemInternalAsync(new QueueItemDto { Id = "Q-VAL-1", MediaId = "MED-VAL-1", MediaNumber = "VAL-01", Title = "Validation Track One", Artist = "Test Sine L-6/R-18", CategoryName = "Music", FilePath = track1Path, DurationMs = 3600, CrossfadeMs = 400 });
            await orchestrator.EnqueueItemInternalAsync(new QueueItemDto { Id = "Q-VAL-2", MediaId = "MED-VAL-2", MediaNumber = "VAL-02", Title = "Validation Track Two", Artist = "Test Sine L-3/R-3", CategoryName = "Music", FilePath = track2Path, DurationMs = 3600, CrossfadeMs = 400 });

            await orchestrator.PlayNextFromQueueAsync();
            await Task.Delay(350);

            // 1. Verify REAL PCM sample-level peak metering (-6 dBFS Left vs -18 dBFS Right)
            double measuredL = engine.LeftPeakDb;
            double measuredR = engine.RightPeakDb;
            Assert.InRange(measuredL, -8.5, -4.0);
            Assert.InRange(measuredR, -20.5, -15.5);
            Assert.True(measuredL - measuredR >= 9.0, $"Expected >=9 dB L/R stereo meter spread, got L={measuredL:F1}, R={measuredR:F1}");

            // 2. Verify Desktop MainWindow receives live telemetry & reflects true Left > Right VU bars, THEN CLOSE MainWindow!
            var tcs = new TaskCompletionSource<Exception?>();
            var staThread = new Thread(() =>
            {
                var dispatcher = System.Windows.Threading.Dispatcher.CurrentDispatcher;
                SynchronizationContext.SetSynchronizationContext(new System.Windows.Threading.DispatcherSynchronizationContext(dispatcher));
                if (System.Windows.Application.Current == null)
                {
                    if (System.Windows.Application.ResourceAssembly == null)
                        System.Windows.Application.ResourceAssembly = typeof(KrystalPlayout.Desktop.App).Assembly;
                    var wpfApp = new System.Windows.Application { ShutdownMode = System.Windows.ShutdownMode.OnExplicitShutdown };
                    wpfApp.Resources.MergedDictionaries.Add(new System.Windows.ResourceDictionary
                    {
                        Source = new Uri("/KrystalPlayout.Desktop;component/Themes/StudioTheme.xaml", UriKind.Relative)
                    });
                }

                _ = dispatcher.InvokeAsync(async () =>
                {
                    try
                    {
                        var mainWin = new KrystalPlayout.Desktop.MainWindow(baseAddress, Path.Combine(_tempDir, "win_val_prefs.json"))
                        {
                            Width = 1280,
                            Height = 720,
                            Left = -32000,
                            Top = -32000,
                            ShowInTaskbar = false
                        };
                        mainWin.Show();
                        await Task.Delay(600);

                        var leftVu = Assert.IsType<System.Windows.Controls.ProgressBar>(mainWin.FindName("LeftVuBar"));
                        var rightVu = Assert.IsType<System.Windows.Controls.ProgressBar>(mainWin.FindName("RightVuBar"));
                        // Wait for live SignalR telemetry tick from background engine (real -6 dBFS L / -18 dBFS R samples)
                        var meterDeadline = DateTime.UtcNow.AddSeconds(3);
                        while (DateTime.UtcNow < meterDeadline && leftVu.Value <= rightVu.Value + 10.0)
                            await Task.Delay(100);
                        Assert.True(leftVu.Value > rightVu.Value + 10.0, $"Expected LeftVuBar ({leftVu.Value:F1}) > RightVuBar ({rightVu.Value:F1})");

                        // Close Desktop window cleanly while audio service keeps playing
                        mainWin.CloseWithoutPrompt();
                        tcs.TrySetResult(null);
                    }
                    catch (Exception ex)
                    {
                        tcs.TrySetResult(ex);
                    }
                    finally
                    {
                        dispatcher.BeginInvokeShutdown(System.Windows.Threading.DispatcherPriority.Background);
                    }
                });
                System.Windows.Threading.Dispatcher.Run();
            });
            staThread.SetApartmentState(ApartmentState.STA);
            staThread.Start();
            Assert.Null(await tcs.Task);
            staThread.Join(10000);

            // 3. Verify Continuous Background Playout & Auto-Advance/Crossfade AFTER Desktop closed!
            Assert.Equal(PlaybackStatus.Playing, engine.Status);
            var advanceDeadline = DateTime.UtcNow.AddSeconds(6);
            string? currentNowPlayingMedia = null;
            while (DateTime.UtcNow < advanceDeadline)
            {
                currentNowPlayingMedia = (await orchestrator.GetRundownSnapshotAsync()).NowPlaying?.MediaId;
                if (currentNowPlayingMedia == "MED-VAL-2")
                    break;
                await Task.Delay(120);
            }

            Assert.Equal("MED-VAL-2", currentNowPlayingMedia);
            Assert.True(engine.Status is PlaybackStatus.Playing or PlaybackStatus.Crossfading,
                $"Expected Playing or Crossfading after auto-advance, got {engine.Status}");

            // Allow Track 1's 400 ms outgoing crossfade tail to finish naturally into Completed before stopping
            await Task.Delay(650);
            await engine.StopAsync();
            await Task.Delay(120);
            Assert.True(engine.LeftPeakDb <= -90.0 && engine.RightPeakDb <= -90.0);

            // 4. Verify SQLite WAL restart integrity & exact play_count == 1 for Track 1 (no double increment)
            var dbPath = _repo.DatabaseFilePath;
            using var reopenedRepo = new PlayoutRepository(dbPath);
            await reopenedRepo.InitializeDatabaseAsync();
            await using (var checkConn = new Microsoft.Data.Sqlite.SqliteConnection($"Data Source={dbPath}"))
            {
                await checkConn.OpenAsync();
                await using var checkCmd = checkConn.CreateCommand();
                checkCmd.CommandText = "PRAGMA integrity_check;";
                var integrityResult = Convert.ToString(await checkCmd.ExecuteScalarAsync());
                Assert.Equal("ok", integrityResult);
            }
            var logs = await reopenedRepo.GetPlaybackLogsAsync(50);
            Assert.Contains(logs, l => l.MediaId == "MED-VAL-1" && l.CompletionStatus == PlaybackRecordStatus.Completed);
            var media1 = await reopenedRepo.GetMediaByIdAsync("MED-VAL-1");
            Assert.NotNull(media1);
            Assert.Equal(1, media1!.PlayCount);
        }
        finally
        {
            await app.StopAsync();
        }
    }

    [Fact]
    public async Task ReleaseAudit_ThreeTrackLiveVoiceTracking_AutoTriggersOverlapDucksPreCutAndTransitionsToPostCut()
    {
        string preWav = Path.Combine(_tempDir, "vt_pre_song.wav");
        string vtWav = Path.Combine(_tempDir, "vt_voice.wav");
        string postWav = Path.Combine(_tempDir, "vt_post_song.wav");
        BroadcastTestSignalGenerator.GenerateWavSineFile(preWav, durationMs: 3600, frequencyHz: 330, amplitude: 0.45);
        BroadcastTestSignalGenerator.GenerateWavSineFile(vtWav, durationMs: 2400, frequencyHz: 550, amplitude: 0.65);
        BroadcastTestSignalGenerator.GenerateWavSineFile(postWav, durationMs: 3600, frequencyHz: 440, amplitude: 0.45);

        await _repo.InitializeDatabaseAsync();
        await _repo.UpsertMediaItemAsync(new MediaItemDto { Id = "MED-VT3-PRE", MediaNumber = "MUS-VT1", Title = "Pre-Cut Song", Artist = "Artist A", CategoryId = 1, CategoryName = "Music", FilePath = preWav, DurationMs = 3600 });
        await _repo.UpsertMediaItemAsync(new MediaItemDto { Id = "MED-VT3-POST", MediaNumber = "MUS-VT2", Title = "Post-Cut Song", Artist = "Artist B", CategoryId = 1, CategoryName = "Music", FilePath = postWav, DurationMs = 3600 });
        var savedVtMedia = new MediaItemDto { Id = "MED-VT3-VO", MediaNumber = "VT-900", Title = "Drive Segue VT", Artist = "Presenter", CategoryId = 4, CategoryName = "Voice Tracks", FilePath = vtWav, DurationMs = 2400 };
        await _repo.UpsertMediaItemAsync(savedVtMedia);

        var builder = WebApplication.CreateBuilder();
        builder.Services.AddSingleton(_repo);
        builder.Services.AddSingleton<StationClock>();
        builder.Services.AddSingleton<IAudioEngine>(new NaudioBroadcastEngine { SimulationSpeedFactor = 2.0 });
        builder.Services.AddSingleton<BroadcastScheduleEvaluator>();
        builder.Services.AddSingleton<FormatClockGenerator>();
        builder.Services.AddSingleton<NowPlayingExporter>();
        builder.Services.AddSingleton<PlayoutOrchestrator>();
        await using var app = builder.Build();

        var audio = (NaudioBroadcastEngine)app.Services.GetRequiredService<IAudioEngine>();
        await audio.InitializeAsync(new AudioDeviceDto { DriverType = AudioDriverType.VirtualBroadcastClock });
        var orchestrator = app.Services.GetRequiredService<PlayoutOrchestrator>();
        await orchestrator.InitializeAsync();
        await orchestrator.SetOperatingModeAsync(OperatingMode.Automated, "VALIDATION");

        await orchestrator.EnqueueItemInternalAsync(new QueueItemDto { Id = "Q-PRE", MediaId = "MED-VT3-PRE", MediaNumber = "MUS-VT1", Title = "Pre-Cut Song", FilePath = preWav, DurationMs = 3600, CrossfadeMs = 500 });
        await orchestrator.EnqueueItemInternalAsync(new QueueItemDto { Id = "Q-VT", MediaId = "MED-VT3-VO", MediaNumber = "VT-900", Title = "Drive Segue VT", FilePath = vtWav, DurationMs = 2400, IsVoiceTrack = true, HasSavedVoiceTrack = true });
        await orchestrator.EnqueueItemInternalAsync(new QueueItemDto { Id = "Q-POST", MediaId = "MED-VT3-POST", MediaNumber = "MUS-VT2", Title = "Post-Cut Song", FilePath = postWav, DurationMs = 3600, CrossfadeMs = 500 });

        var saveVtResp = await _repo.SaveVoiceTrackSessionAsync(new SaveVoiceTrackRequestDto
        {
            PlaylistEntryId = "Q-VT",
            Title = "Drive Segue VT",
            StagingFilePath = vtWav,
            DurationMs = 2400,
            PreviousMediaId = "MED-VT3-PRE",
            Transition = new VoiceTrackTransitionDto
            {
                VtStartOffsetMs = 0,
                VtEndOffsetMs = 2400,
                PrevToVtOverlapMs = 1800,
                VtToNextOverlapMs = 1100,
                PrevFadeOutMs = 1800,
                VtFadeInMs = 150,
                VtFadeOutMs = 700,
                NextFadeInMs = 300
            }
        });
        Assert.True(saveVtResp.Ok);
        await orchestrator.UpdateQueueItemVoiceTrackMediaAsync("Q-VT", saveVtResp.SavedMedia!, saveVtResp.Session!);

        // Start Pre-Cut cleanly and let Orchestrator execute ALL 3 automated transitions seamlessly
        await orchestrator.PlayNextFromQueueAsync(crossfade: false);

        var reachedPostCutDeadline = DateTime.UtcNow.AddSeconds(7);
        string? curMedia = null;
        bool sawVtOnAir = false;
        bool sawMultiDeckOverlap = false;
        while (DateTime.UtcNow < reachedPostCutDeadline)
        {
            curMedia = audio.CurrentItem?.MediaId;
            if (curMedia == saveVtResp.SavedMedia!.Id || curMedia == "MED-VT3-VO") sawVtOnAir = true;
            if (audio.ActiveFadingDeckCount >= 2 || (sawVtOnAir && audio.ActiveFadingDeckCount >= 1))
                sawMultiDeckOverlap = true;
            if (curMedia == "MED-VT3-POST" && audio.ActiveFadingDeckCount == 0)
                break;
            await Task.Delay(75);
        }

        Assert.True(sawVtOnAir, "Expected Voice Track to air between Pre-Cut and Post-Cut.");
        Assert.True(sawMultiDeckOverlap, "Expected simultaneous overlap/fading deck during 3-track VT SEG.");
        Assert.Equal("MED-VT3-POST", curMedia);
        await audio.StopAsync();

        var logs = await _repo.GetPlaybackLogsAsync(20);
        Assert.Contains(logs, l => l.MediaId == "MED-VT3-PRE" && l.CompletionStatus == PlaybackRecordStatus.Completed);
        Assert.Contains(logs, l => (l.MediaId == saveVtResp.SavedMedia!.Id || l.MediaId == "MED-VT3-VO") && l.CompletionStatus == PlaybackRecordStatus.Completed);
    }

    [Fact]
    public async Task ReleaseAudit_LiveLaravelStaging_WhenConfigured_ExecutesRealHttpAuthSyncOutboxAndReconciliation()
    {
        string? stagingApiUrl = Environment.GetEnvironmentVariable("KRYSTAL_RTMS_STAGING_URL");
        if (string.IsNullOrWhiteSpace(stagingApiUrl))
        {
            // No external Laravel staging server started for standalone unit run; real staging test is executed via run_rtms_staging.ps1
            return;
        }

        string baseUrl = stagingApiUrl.TrimEnd('/');
        await _repo.InitializeDatabaseAsync();
        await _repo.SetSettingAsync("RtmsBaseUrl", baseUrl);

        string dlDir = Path.Combine(_tempDir, "rtms_staging_downloads");
        Directory.CreateDirectory(dlDir);

        // 1. Unauthenticated schedule pull must be rejected (HTTP 401)
        using var unauthHttp = new HttpClient { Timeout = TimeSpan.FromSeconds(10) };
        unauthHttp.DefaultRequestHeaders.Accept.ParseAdd("application/json");
        using (var unauthResp = await unauthHttp.GetAsync($"{baseUrl}/schedules"))
        {
            Assert.Equal(System.Net.HttpStatusCode.Unauthorized, unauthResp.StatusCode);
        }

        // 2. Real Sanctum login via RtmsIntegrationAdapter
        using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(15) };
        var clock = new StationClock();
        var adapter = new RtmsIntegrationAdapter(http, _repo, dlDir, clock);

        bool loggedIn = await adapter.AuthenticateWithRtmsAsync(baseUrl, "staging-op@krystal.fm", "StagingPass123!");
        Assert.True(loggedIn, $"Expected real Laravel Sanctum login to succeed: {adapter.LastStatusMessage}");

        // 3. Real inbound sync: station timezone + active schedule + physical audio download
        var summary1 = await adapter.SynchronizeAsync();
        Assert.True(summary1.Success, $"Initial staging sync failed: {summary1.StatusMessage}");
        Assert.True(summary1.SchedulesPulled >= 1, "Expected at least 1 active RTMS staging schedule pulled.");
        Assert.True(summary1.MediaDownloaded >= 1, "Expected commercial audio downloaded from Laravel /media/{id}/download.");
        Assert.True(clock.CurrentTimeZoneId is "Africa/Lagos" or "W. Central Africa Standard Time", $"Unexpected timezone: {clock.CurrentTimeZoneId}");

        var pulledSchedules = await _repo.GetSchedulesAsync();
        var rtmsSched = pulledSchedules.FirstOrDefault(s => s.RtmsScheduleId.HasValue);
        Assert.NotNull(rtmsSched);

        string todayStr = clock.Now.ToString("yyyy-MM-dd");
        var evaluator = new BroadcastScheduleEvaluator(_repo, clock);
        var materialized = await evaluator.MaterializeDailyScheduleEventsAsync(clock.Now);
        var eventsToday = await _repo.GetScheduleEventsForDateAsync(todayStr);
        var rtmsEv = eventsToday.FirstOrDefault(e => e.ScheduleId == rtmsSched!.Id);
        Assert.NotNull(rtmsEv);

        var schedMedia = await _repo.GetMediaByIdAsync(rtmsSched!.MediaId!);
        Assert.NotNull(schedMedia);
        Assert.True(File.Exists(schedMedia!.FilePath), "Downloaded commercial audio file missing on disk.");

        // Enqueue unstarted RTMS spot to test Queue protection + cancellation reconciliation later
        using var audio = new NaudioBroadcastEngine();
        await audio.InitializeAsync(new AudioDeviceDto { DriverType = AudioDriverType.VirtualBroadcastClock });
        using var orch = new PlayoutOrchestrator(audio, _repo, evaluator, new NowPlayingExporter(_repo), clock);
        await orch.InitializeAsync();
        await orch.EnqueueItemInternalAsync(new QueueItemDto
        {
            Id = "Q-RTMS-STG-1",
            MediaId = schedMedia.Id,
            MediaNumber = schedMedia.MediaNumber,
            Title = schedMedia.Title,
            FilePath = schedMedia.FilePath,
            DurationMs = 30000,
            ScheduleId = rtmsSched.Id,
            ScheduleEventId = rtmsEv!.Id,
            RtmsScheduleId = rtmsSched.RtmsScheduleId,
            LockKind = QueueLockKind.RtmsCommercialLocked,
            ItemOrigin = "RTMS"
        });

        // 4. Record verified playback -> Outbound import-log flush -> Idempotency re-flush check
        string playbackId = "LOG-STG-" + Guid.NewGuid().ToString("N")[..8];
        await _repo.RecordPlaybackLogAsync(new PlaybackLogDto
        {
            Id = playbackId,
            MediaId = schedMedia.Id,
            MediaNumber = schedMedia.MediaNumber,
            MediaTitle = schedMedia.Title,
            MediaArtist = rtmsSched.ClientName,
            MediaCategory = "Advertisements",
            ScheduleId = rtmsSched.Id,
            ScheduleEventId = rtmsEv.Id,
            RtmsScheduleId = rtmsSched.RtmsScheduleId,
            ClientName = rtmsSched.ClientName,
            ContractNumber = rtmsSched.ContractNumber,
            ScheduledTime = rtmsEv.ScheduledTime,
            StartedAtUtc = DateTime.UtcNow.AddSeconds(-30),
            EndedAtUtc = DateTime.UtcNow,
            PlayedDurationMs = 30000,
            ExpectedDurationMs = 30000,
            CompletionStatus = PlaybackRecordStatus.Completed,
            PlaybackSource = PlaybackSourceType.CommercialBreak,
            OutputDevice = "Virtual Broadcast Clock"
        }, enqueueRtmsSyncIfCommercial: true);

        var summary2 = await adapter.SynchronizeAsync();
        Assert.True(summary2.Success, $"Outbound sync failed: {summary2.StatusMessage}");
        Assert.True(summary2.OutboundLogsSynced >= 1, $"Expected >=1 outbound log synced, got {summary2.OutboundLogsSynced} ({summary2.StatusMessage})");
        Assert.Equal(0, summary2.PendingOutboundCount);

        // Verify transmission exists in Laravel via GET /api/transmissions
        using (var txResp = await http.GetAsync($"{baseUrl}/transmissions"))
        {
            Assert.True(txResp.IsSuccessStatusCode);
            string txJson = await txResp.Content.ReadAsStringAsync();
            Assert.Contains(rtmsSched.ContractNumber, txJson);
        }

        // 5. Pause schedule on live Laravel (PUT /api/schedules/{id}) -> Reconcile cancellation & queue cleanup!
        using (var pauseReq = JsonContent.Create(new { status = "paused" }))
        using (var pauseResp = await http.PutAsync($"{baseUrl}/schedules/{rtmsSched.RtmsScheduleId}", pauseReq))
        {
            Assert.True(pauseResp.IsSuccessStatusCode, $"Failed pausing schedule on Laravel HTTP {(int)pauseResp.StatusCode}");
        }

        var summary3 = await adapter.SynchronizeAsync();
        Assert.True(summary3.Success);
        Assert.Contains("Q-RTMS-STG-1", summary3.RemovedQueueItemIds ?? Array.Empty<string>());
    }

    [Fact]
    public async Task VisualRedesign_AllModulesMultiResolutionResponsive_Verified()
    {
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        builder.Services.AddSingleton(_repo);
        builder.Services.AddSingleton<StationClock>();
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

        string outDir = @"C:\Users\CHRIS\.gemini\antigravity\brain\369d2046-2507-40a3-96c3-5be469e29ba4\smoke_redesign";
        Directory.CreateDirectory(outDir);

        try
        {
            string baseAddress = app.Services.GetRequiredService<IServer>()
                .Features.Get<IServerAddressesFeature>()!
                .Addresses.First();

            var engine = app.Services.GetRequiredService<IAudioEngine>();
            await engine.InitializeAsync(new AudioDeviceDto { DriverType = AudioDriverType.VirtualBroadcastClock });
            var orchestrator = app.Services.GetRequiredService<PlayoutOrchestrator>();
            await orchestrator.InitializeAsync();

            var media = new MediaItemDto
            {
                Id = "MED-RED-1",
                MediaNumber = "MUS-901",
                Title = "Great Is Thy Faithfulness (Live)",
                Artist = "Krystal Choir",
                CategoryId = 1,
                CategoryName = "Music",
                DurationMs = 240000,
                FilePath = Path.Combine(_tempDir, "redesign_test.wav")
            };
            await File.WriteAllBytesAsync(media.FilePath, new byte[256]);
            await _repo.UpsertMediaItemAsync(media);
            await orchestrator.EnqueueItemInternalAsync(new QueueItemDto
            {
                Id = "Q-RED-1",
                MediaId = media.Id,
                MediaNumber = media.MediaNumber,
                Title = media.Title,
                Artist = media.Artist,
                CategoryName = media.CategoryName,
                FilePath = media.FilePath,
                DurationMs = media.DurationMs,
                AddedBy = "Morning Drive"
            });

            string isolatedPrefs = Path.Combine(_tempDir, "redesign_prefs.json");
            var tcs = new TaskCompletionSource<Exception?>();
            var staThread = new Thread(() =>
            {
                var dispatcher = System.Windows.Threading.Dispatcher.CurrentDispatcher;
                SynchronizationContext.SetSynchronizationContext(new System.Windows.Threading.DispatcherSynchronizationContext(dispatcher));
                if (System.Windows.Application.Current == null)
                {
                    if (System.Windows.Application.ResourceAssembly == null)
                        System.Windows.Application.ResourceAssembly = typeof(KrystalPlayout.Desktop.App).Assembly;
                    var wpfApp = new System.Windows.Application { ShutdownMode = System.Windows.ShutdownMode.OnExplicitShutdown };
                    wpfApp.Resources.MergedDictionaries.Add(new System.Windows.ResourceDictionary
                    {
                        Source = new Uri("/KrystalPlayout.Desktop;component/Themes/StudioTheme.xaml", UriKind.Relative)
                    });
                }

                _ = dispatcher.InvokeAsync(async () =>
                {
                    try
                    {
                        var mainWin = new KrystalPlayout.Desktop.MainWindow(baseAddress, isolatedPrefs)
                        {
                            Width = 1280,
                            Height = 720,
                            Left = -32000,
                            Top = -32000,
                            ShowInTaskbar = false
                        };
                        mainWin.Show();
                        await Task.Delay(700);

                        var modules = new (string Key, System.Windows.Controls.RadioButton Radio)[]
                        {
                            ("onair", mainWin.NavStudioRadio),
                            ("library", mainWin.NavLibraryRadio),
                            ("playlists", mainWin.NavPlaylistsRadio),
                            ("cartwall", mainWin.NavCartwallRadio),
                            ("editor", mainWin.NavAudioEditorRadio),
                            ("voicetracker", mainWin.NavVoiceTrackerRadio),
                            ("scheduler", mainWin.NavSchedulerRadio),
                            ("rtms", mainWin.NavRtmsRadio),
                            ("logs", mainWin.NavLogsRadio),
                            ("devices", mainWin.NavDiagnosticsRadio),
                            ("settings", mainWin.NavSettingsRadio)
                        };
                        Assert.NotNull(mainWin.NavDockScrollViewer);

                        var resolutions = new (int W, int H)[] { (1280, 720), (1366, 768), (1600, 900) };

                        foreach (var (w, h) in resolutions)
                        {
                            foreach (var (key, radio) in modules)
                            {
                                radio.IsChecked = true;
                                await Task.Delay(55);
                                string path = Path.Combine(outDir, $"{key}_{w}x{h}.png");
                                await KrystalPlayout.Desktop.StudioScreenshotHarness.CaptureSingleViewPngAsync(mainWin, path, w, h);
                                Assert.True(File.Exists(path));
                                Assert.True(new FileInfo(path).Length > 10_000, $"Empty capture for {key} at {w}x{h}");
                            }
                        }

                        // Verify DensityToggleBtn stays within viewport even at compact laptop height 1280x680 & 1280x720
                        foreach (int checkH in new[] { 680, 720 })
                        {
                            mainWin.Width = 1280;
                            mainWin.Height = checkH;
                            mainWin.UpdateLayout();
                            var densityTopLeft = mainWin.DensityToggleBtn.TransformToAncestor(mainWin).Transform(new System.Windows.Point(0, 0));
                            Assert.True(densityTopLeft.X + mainWin.DensityToggleBtn.ActualWidth <= mainWin.ActualWidth + 2.0,
                                $"Header right edge clipped at 1280x{checkH}: button end={densityTopLeft.X + mainWin.DensityToggleBtn.ActualWidth}, windowWidth={mainWin.ActualWidth}");
                        }

                        // Verify startup bounds clamp safely inside typical laptop & DPI-scaled WorkArea sizes
                        foreach (var wa in new[]
                        {
                            new System.Windows.Rect(0, 0, 1280, 680),   // 1080p @ 150% DPI with taskbar
                            new System.Windows.Rect(0, 0, 1366, 720),   // 768p laptop with taskbar
                            new System.Windows.Rect(0, 0, 1536, 824),   // 1080p @ 125% DPI with taskbar
                            new System.Windows.Rect(100, 40, 1920, 1040) // Secondary offset monitor
                        })
                        {
                            var b = KrystalPlayout.Desktop.MainWindow.ComputeStartupWindowBounds(wa, 1600, 900);
                            Assert.True(b.Width <= wa.Width && b.Height <= wa.Height, $"Exceeded WorkArea {wa}: got {b.Width}x{b.Height}");
                            Assert.True(b.Left >= wa.Left && b.Left + b.Width <= wa.Right);
                            Assert.True(b.Top >= wa.Top && b.Top + b.Height <= wa.Bottom);
                            Assert.True(b.ShouldMaximize);
                        }

                        mainWin.CloseWithoutPrompt();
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

            var err = await tcs.Task;
            if (err != null) throw err;
            staThread.Join(TimeSpan.FromSeconds(10));
        }
        finally
        {
            await app.StopAsync();
        }
    }

    [Fact]
    public async Task StationLogoUpload_ValidAndInvalidFiles_PersistsToServiceAndUpdatesMainWindowHeaderAndResets()
    {
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        builder.Services.AddSingleton(_repo);
        builder.Services.AddSingleton<StationClock>();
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

        string isolatedPrefs = Path.Combine(_tempDir, "logo_prefs.json");
        string logoPng = Path.Combine(_tempDir, "station_custom_logo.png");
        string corruptFile = Path.Combine(_tempDir, "not_an_image.png");
        await File.WriteAllBytesAsync(corruptFile, System.Text.Encoding.UTF8.GetBytes("not a valid image"));

        // Generate a real 320x160 PNG to verify scaling (<=256px max dimension), persistence, reload, and reset
        var rtb = new System.Windows.Media.Imaging.RenderTargetBitmap(320, 160, 96, 96, System.Windows.Media.PixelFormats.Pbgra32);
        var dv = new System.Windows.Media.DrawingVisual();
        using (var dc = dv.RenderOpen())
        {
            dc.DrawRectangle(System.Windows.Media.Brushes.DeepSkyBlue, null, new System.Windows.Rect(0, 0, 320, 160));
        }
        rtb.Render(dv);
        var encoder = new System.Windows.Media.Imaging.PngBitmapEncoder();
        encoder.Frames.Add(System.Windows.Media.Imaging.BitmapFrame.Create(rtb));
        await using (var fs = File.Create(logoPng))
            encoder.Save(fs);

        try
        {
            string baseAddress = app.Services.GetRequiredService<IServer>()
                .Features.Get<IServerAddressesFeature>()!
                .Addresses.First();

            var orchestrator = app.Services.GetRequiredService<PlayoutOrchestrator>();
            await orchestrator.InitializeAsync();

            var tcs = new TaskCompletionSource<Exception?>();
            var staThread = new Thread(() =>
            {
                var dispatcher = System.Windows.Threading.Dispatcher.CurrentDispatcher;
                SynchronizationContext.SetSynchronizationContext(new System.Windows.Threading.DispatcherSynchronizationContext(dispatcher));
                if (System.Windows.Application.Current == null)
                {
                    if (System.Windows.Application.ResourceAssembly == null)
                        System.Windows.Application.ResourceAssembly = typeof(KrystalPlayout.Desktop.App).Assembly;
                    var wpfApp = new System.Windows.Application { ShutdownMode = System.Windows.ShutdownMode.OnExplicitShutdown };
                    wpfApp.Resources.MergedDictionaries.Add(new System.Windows.ResourceDictionary
                    {
                        Source = new Uri("/KrystalPlayout.Desktop;component/Themes/StudioTheme.xaml", UriKind.Relative)
                    });
                }

                _ = dispatcher.InvokeAsync(async () =>
                {
                    try
                    {
                        var mainWin = new KrystalPlayout.Desktop.MainWindow(baseAddress, isolatedPrefs)
                        {
                            Width = 1280,
                            Height = 720,
                            Left = -32000,
                            Top = -32000,
                            ShowInTaskbar = false
                        };
                        mainWin.Show();
                        await Task.Delay(500);

                        mainWin.NavSettingsRadio.IsChecked = true;
                        await Task.Delay(80);

                        // Invalid image must be rejected cleanly with clear error
                        Assert.False(mainWin.StudioSettingsWidget.ApplyUploadedLogoFile(corruptFile, out string errMsg));
                        Assert.False(string.IsNullOrWhiteSpace(errMsg));

                        // Valid oversized PNG scales down to <=256px max dimension, updates header on save, and persists in DB
                        Assert.True(mainWin.StudioSettingsWidget.ApplyUploadedLogoFile(logoPng, out string okErr), okErr);
                        Assert.Equal("Custom station logo active", mainWin.StudioSettingsWidget.SettingStationLogoStatusText.Text);
                        Assert.True(mainWin.StudioSettingsWidget.SettingResetLogoBtn.IsEnabled);

                        await mainWin.StudioSettingsWidget.SaveSettingsAsync();
                        await Task.Delay(120);

                        var stored = await _repo.GetAllSettingsAsync();
                        Assert.True(stored.TryGetValue("StationLogoBase64", out var savedB64) && !string.IsNullOrWhiteSpace(savedB64));
                        var decoded = KrystalPlayout.Desktop.StudioUiHelpers.TryDecodeBase64Bitmap(savedB64);
                        Assert.NotNull(decoded);
                        Assert.True(decoded.PixelWidth <= 256 && decoded.PixelHeight <= 256);

                        var headerBmp = Assert.IsType<System.Windows.Media.Imaging.BitmapImage>(mainWin.StationLogoImage.Source);
                        Assert.Equal(decoded.PixelWidth, headerBmp.PixelWidth);

                        // Reset restores default emblem and clears stored custom logo
                        mainWin.StudioSettingsWidget.ResetStationLogo_Click(mainWin.StudioSettingsWidget.SettingResetLogoBtn, new System.Windows.RoutedEventArgs());
                        await mainWin.StudioSettingsWidget.SaveSettingsAsync();
                        await Task.Delay(120);

                        var afterReset = await _repo.GetAllSettingsAsync();
                        Assert.True(afterReset.TryGetValue("StationLogoBase64", out var cleared) && string.IsNullOrEmpty(cleared));
                        Assert.Equal("Default Krystal emblem", mainWin.StudioSettingsWidget.SettingStationLogoStatusText.Text);
                        Assert.False(mainWin.StudioSettingsWidget.SettingResetLogoBtn.IsEnabled);

                        mainWin.CloseWithoutPrompt();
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

            var err = await tcs.Task;
            if (err != null) throw err;
            staThread.Join(TimeSpan.FromSeconds(10));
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

