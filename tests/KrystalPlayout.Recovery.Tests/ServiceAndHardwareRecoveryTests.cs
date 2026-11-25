using Xunit;
using KrystalPlayout.Audio;
using KrystalPlayout.Data;
using KrystalPlayout.Scheduler;
using KrystalPlayout.Shared;

namespace KrystalPlayout.Recovery.Tests;

public sealed class ServiceAndHardwareRecoveryTests : IDisposable
{
    private readonly string _tempDir;

    public ServiceAndHardwareRecoveryTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), "KrystalPlayout_RecTests_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_tempDir);
    }

    [Fact]
    public async Task ServiceRestartRecovery_MarksInFlightStartedTracksAsInterrupted_NeverFalselyReportsCompleted()
    {
        string dbPath = Path.Combine(_tempDir, "recovery.db");
        using (var repo1 = new PlayoutRepository(dbPath))
        {
            await repo1.InitializeDatabaseAsync();

            // Simulate a commercial that started playing right before a power loss / crash
            await repo1.RecordPlaybackLogAsync(new PlaybackLogDto
            {
                Id = "CRASH-LOG-1",
                MediaId = "MED-ADV-99",
                MediaNumber = "ADV-99",
                MediaTitle = "Interrupted Commercial",
                MediaCategory = "Advertisements",
                StartedAtUtc = DateTime.UtcNow.AddSeconds(-10),
                ExpectedDurationMs = 30000,
                CompletionStatus = PlaybackRecordStatus.Started,
                PlaybackSource = PlaybackSourceType.CommercialBreak,
                OutputDevice = "Primary Sound Card"
            }, enqueueRtmsSyncIfCommercial: false);
        }

        // Now simulate service restart with a fresh orchestrator instance
        using var repo2 = new PlayoutRepository(dbPath);
        await using var engine = new NaudioBroadcastEngine();
        await engine.InitializeAsync(new AudioDeviceDto { DriverType = AudioDriverType.VirtualBroadcastClock });
        var evaluator = new BroadcastScheduleEvaluator(repo2);
        using var orchestrator = new PlayoutOrchestrator(engine, repo2, evaluator);

        await orchestrator.InitializeAsync();

        var logs = await repo2.GetPlaybackLogsAsync();
        var recovered = logs.Single(l => l.Id == "CRASH-LOG-1");
        Assert.Equal(PlaybackRecordStatus.Interrupted, recovered.CompletionStatus);
        Assert.NotNull(recovered.EndedAtUtc);
    }

    [Fact]
    public async Task AudioOutputDeviceFailover_SwitchesToBackupDeviceAndRaisesOperatorAlert()
    {
        string dbPath = Path.Combine(_tempDir, "failover.db");
        using var repo = new PlayoutRepository(dbPath);
        await repo.InitializeDatabaseAsync();

        await using var engine = new NaudioBroadcastEngine();
        await engine.InitializeAsync(
            primaryDevice: new AudioDeviceDto { FriendlyName = "Studio Primary SoundCard", DriverType = AudioDriverType.VirtualBroadcastClock },
            backupDevice: new AudioDeviceDto { FriendlyName = "Backup Broadcast Bus", DriverType = AudioDriverType.VirtualBroadcastClock });

        var evaluator = new BroadcastScheduleEvaluator(repo);
        using var orchestrator = new PlayoutOrchestrator(engine, repo, evaluator);
        await orchestrator.InitializeAsync();

        // Simulate primary device failure / failover to backup output
        await engine.SwitchOutputDeviceAsync(
            new AudioDeviceDto { FriendlyName = "Backup Broadcast Bus", DriverType = AudioDriverType.VirtualBroadcastClock },
            isFailover: true,
            reason: "Simulated sound card USB disconnect");

        Assert.True(engine.IsUsingBackupOutput);
        Assert.Equal("Backup Broadcast Bus", engine.ActiveOutputDeviceName);

        var telemetry = orchestrator.GetCurrentTelemetry();
        Assert.True(telemetry.IsUsingBackupOutput);
        Assert.Contains(telemetry.ActiveAlerts, a => a.Contains("failover", StringComparison.OrdinalIgnoreCase));
    }

    public void Dispose()
    {
        try { Directory.Delete(_tempDir, recursive: true); } catch { }
    }
}

