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
        var cart = new CartWallItemDto { Id = "C1", Label = "Live Stinger", FilePath = cartPath };
        Assert.True(await engine.TriggerCartAsync(cart));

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

