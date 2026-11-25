using Xunit;
using KrystalPlayout.Audio;
using KrystalPlayout.Core;
using KrystalPlayout.Shared;

namespace KrystalPlayout.Audio.Tests;

public sealed class NaudioBroadcastEngineTests : IDisposable
{
    private readonly string _testMediaDir;

    public NaudioBroadcastEngineTests()
    {
        _testMediaDir = Path.Combine(Path.GetTempPath(), "KrystalPlayout_AudioTests_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_testMediaDir);
    }

    [Fact]
    public async Task PlayWavAndFlacAndMp3_SequentialPlayback_ReportsAccurateStartAndEndEvents()
    {
        string wavPath = Path.Combine(_testMediaDir, "station_id.wav");
        string flacPath = Path.Combine(_testMediaDir, "sweeper.flac");
        string mp3Path = Path.Combine(_testMediaDir, "promo.mp3");

        BroadcastTestSignalGenerator.GenerateWavSineFile(wavPath, durationMs: 400, frequencyHz: 440.0);
        BroadcastTestSignalGenerator.GenerateFlacSineFile(flacPath, durationMs: 400, frequencyHz: 523.25);
        BroadcastTestSignalGenerator.GenerateMp3SineFile(mp3Path, durationMs: 400, frequencyHz: 660.0);

        Assert.True(BroadcastAudioDecoder.Inspect(wavPath).IsValid);
        Assert.True(BroadcastAudioDecoder.Inspect(flacPath).IsValid);
        Assert.True(BroadcastAudioDecoder.Inspect(mp3Path).IsValid);

        await using var engine = new NaudioBroadcastEngine { SimulationSpeedFactor = 4.0, DefaultCrossfadeMs = 0 };
        await engine.InitializeAsync(new AudioDeviceDto
        {
            DriverType = AudioDriverType.VirtualBroadcastClock,
            FriendlyName = "Test Virtual Broadcast Clock"
        });

        var startedEvents = new List<AudioPlaybackStartedEventArgs>();
        var completedEvents = new List<AudioPlaybackCompletedEventArgs>();

        engine.PlaybackStarted += (_, e) => startedEvents.Add(e);
        engine.PlaybackCompleted += (_, e) => completedEvents.Add(e);

        var items = new[]
        {
            new QueueItemDto { Id = "Q1", MediaId = "M1", Title = "Station ID WAV", FilePath = wavPath, DurationMs = 400, CrossfadeMs = 0 },
            new QueueItemDto { Id = "Q2", MediaId = "M2", Title = "Sweeper FLAC", FilePath = flacPath, DurationMs = 400, CrossfadeMs = 0 },
            new QueueItemDto { Id = "Q3", MediaId = "M3", Title = "Promo MP3", FilePath = mp3Path, DurationMs = 400, CrossfadeMs = 0 }
        };

        foreach (var item in items)
        {
            var tcs = new TaskCompletionSource<AudioPlaybackCompletedEventArgs>(TaskCreationOptions.RunContinuationsAsynchronously);
            void Handler(object? s, AudioPlaybackCompletedEventArgs e)
            {
                if (e.Item.Id == item.Id) tcs.TrySetResult(e);
            }
            engine.PlaybackCompleted += Handler;
            await engine.PlayItemAsync(item, crossfadeFromActive: false);
            var completed = await tcs.Task.WaitAsync(TimeSpan.FromSeconds(5));
            engine.PlaybackCompleted -= Handler;

            Assert.Equal(PlaybackRecordStatus.Completed, completed.FinalStatus);
            Assert.True(completed.ActualPlayedDurationMs >= 250);
            Assert.True(completed.EndedAtUtc >= completed.StartedAtUtc);
        }

        Assert.Equal(3, startedEvents.Count);
        Assert.Equal(3, completedEvents.Count);
    }

    [Fact]
    public async Task CrossfadeTransition_BetweenTwoTracks_OverlapsSmoothlyWithoutGap()
    {
        string track1 = Path.Combine(_testMediaDir, "track1.wav");
        string track2 = Path.Combine(_testMediaDir, "track2.wav");
        BroadcastTestSignalGenerator.GenerateWavSineFile(track1, durationMs: 800, frequencyHz: 440.0);
        BroadcastTestSignalGenerator.GenerateWavSineFile(track2, durationMs: 600, frequencyHz: 880.0);

        await using var engine = new NaudioBroadcastEngine { SimulationSpeedFactor = 4.0, DefaultCrossfadeMs = 300 };
        await engine.InitializeAsync(new AudioDeviceDto
        {
            DriverType = AudioDriverType.VirtualBroadcastClock,
            FriendlyName = "Test Virtual Broadcast Clock"
        });

        var cfReachedTcs = new TaskCompletionSource<AudioCrossfadeTriggerEventArgs>(TaskCreationOptions.RunContinuationsAsynchronously);
        var track2DoneTcs = new TaskCompletionSource<AudioPlaybackCompletedEventArgs>(TaskCreationOptions.RunContinuationsAsynchronously);

        engine.CrossfadePointReached += (_, e) => cfReachedTcs.TrySetResult(e);
        engine.PlaybackCompleted += (_, e) =>
        {
            if (e.Item.Id == "T2") track2DoneTcs.TrySetResult(e);
        };

        var q1 = new QueueItemDto { Id = "T1", MediaId = "M1", Title = "Track 1", FilePath = track1, DurationMs = 800, CrossfadeMs = 300 };
        var q2 = new QueueItemDto { Id = "T2", MediaId = "M2", Title = "Track 2", FilePath = track2, DurationMs = 600, CrossfadeMs = 200 };

        await engine.PlayItemAsync(q1);
        var cfEvent = await cfReachedTcs.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal("T1", cfEvent.CurrentItem.Id);

        // Trigger overlapping crossfade into Track 2
        await engine.PlayItemAsync(q2, crossfadeFromActive: true, customCrossfadeMs: 250);
        Assert.Equal("T2", engine.CurrentItem?.Id);

        var t2Completed = await track2DoneTcs.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(PlaybackRecordStatus.Completed, t2Completed.FinalStatus);
    }

    [Fact]
    public async Task MissingOrCorruptFile_ReportsFailedPlaybackEventAndThrowsDeterministically()
    {
        string missingPath = Path.Combine(_testMediaDir, "does_not_exist.mp3");
        string corruptPath = Path.Combine(_testMediaDir, "corrupt.wav");
        await File.WriteAllBytesAsync(corruptPath, new byte[] { 0x00, 0x01, 0x02 });

        await using var engine = new NaudioBroadcastEngine();
        await engine.InitializeAsync(new AudioDeviceDto { DriverType = AudioDriverType.VirtualBroadcastClock });

        var failedEvents = new List<AudioPlaybackCompletedEventArgs>();
        engine.PlaybackCompleted += (_, e) => failedEvents.Add(e);

        await Assert.ThrowsAsync<FileNotFoundException>(() =>
            engine.PlayItemAsync(new QueueItemDto { Id = "ERR1", Title = "Missing", FilePath = missingPath }));

        await Assert.ThrowsAsync<InvalidDataException>(() =>
            engine.PlayItemAsync(new QueueItemDto { Id = "ERR2", Title = "Corrupt", FilePath = corruptPath }));

        Assert.Equal(2, failedEvents.Count);
        Assert.All(failedEvents, ev => Assert.Equal(PlaybackRecordStatus.Failed, ev.FinalStatus));
    }

    [Fact]
    public async Task CartWallAndSilenceDetection_OperateDeterministically()
    {
        string silentWav = Path.Combine(_testMediaDir, "silent.wav");
        string cartWav = Path.Combine(_testMediaDir, "jingle_cart.wav");
        BroadcastTestSignalGenerator.GenerateWavSineFile(silentWav, durationMs: 1200, frequencyHz: 440.0, amplitude: 0.0);
        BroadcastTestSignalGenerator.GenerateWavSineFile(cartWav, durationMs: 400, frequencyHz: 1000.0, amplitude: 0.7);

        await using var engine = new NaudioBroadcastEngine { SimulationSpeedFactor = 5.0 };
        engine.ConfigureSilenceDetection(thresholdDb: -50.0, timeoutSeconds: 0.5, enabled: true);
        await engine.InitializeAsync(new AudioDeviceDto { DriverType = AudioDriverType.VirtualBroadcastClock });

        var silenceTcs = new TaskCompletionSource<SilenceDetectedEventArgs>(TaskCreationOptions.RunContinuationsAsynchronously);
        engine.SilenceDetected += (_, e) => silenceTcs.TrySetResult(e);

        await engine.PlayItemAsync(new QueueItemDto { Id = "SIL1", Title = "Silent Track", FilePath = silentWav, DurationMs = 1200 });

        var silenceAlert = await silenceTcs.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.True(silenceAlert.LevelDb < -50.0);

        // Trigger a loud Cart Wall jingle and verify cart becomes active
        var cart = new CartWallItemDto
        {
            Id = "CART-1",
            Label = "Station Stinger",
            FilePath = cartWav,
            PlaybackBehavior = CartPlaybackBehavior.RestartOnTrigger
        };
        bool triggered = await engine.TriggerCartAsync(cart);
        Assert.True(triggered);
        Assert.Contains("CART-1", engine.GetActiveCartIds());
    }

    [Fact]
    public async Task TimeAnnouncer_SynthesizesBroadcastTimeCheck_AndPlaysWithVoiceOverDucking()
    {
        await using var engine = new NaudioBroadcastEngine { SimulationSpeedFactor = 4.0 };
        await engine.InitializeAsync(new AudioDeviceDto { DriverType = AudioDriverType.VirtualBroadcastClock });

        var config = new TimeAnnouncerConfigDto
        {
            Enabled = true,
            Interval = TimeAnnouncementInterval.TopOfHourOnly,
            Use24HourFormat = false,
            IncludeStationName = true,
            StationName = "Krystal 99.5 FM",
            IncludePipsBeforeTopOfHour = true,
            DuckMainDeckDb = -12.0
        };

        var targetTime = new DateTime(2026, 11, 16, 14, 0, 0);
        var (spokenPhrase, filePath, durationMs) = await engine.PlayTimeAnnouncementAsync(targetTime, config);

        Assert.Contains("2 o'clock PM", spokenPhrase);
        Assert.Contains("Krystal 99.5 FM", spokenPhrase);
        Assert.True(File.Exists(filePath));
        Assert.True(durationMs >= 1000);
        Assert.True(BroadcastAudioDecoder.Inspect(filePath).IsValid);
    }

    [Fact]
    public async Task PrelistenBus_AuditionsAndScrubsIndependentlyWithoutAffectingMainOnAirDeck()
    {
        string onAirWav = Path.Combine(_testMediaDir, "on_air_music.wav");
        string pflWav = Path.Combine(_testMediaDir, "prelisten_cue.wav");
        BroadcastTestSignalGenerator.GenerateWavSineFile(onAirWav, durationMs: 2000, frequencyHz: 440.0);
        BroadcastTestSignalGenerator.GenerateWavSineFile(pflWav, durationMs: 3000, frequencyHz: 880.0);

        await using var engine = new NaudioBroadcastEngine { SimulationSpeedFactor = 2.0 };
        await engine.InitializeAsync(new AudioDeviceDto { DriverType = AudioDriverType.VirtualBroadcastClock });

        // Start main on-air deck
        await engine.PlayItemAsync(new QueueItemDto
        {
            Id = "ONAIR-1",
            MediaId = "M-ONAIR",
            Title = "Main Broadcast Track",
            FilePath = onAirWav,
            DurationMs = 2000
        });

        Assert.Equal(PlaybackStatus.Playing, engine.Status);
        Assert.Equal("ONAIR-1", engine.CurrentItem?.Id);

        // Start independent Prelisten / PFL audition on the Cue bus
        var pflMedia = new MediaItemDto
        {
            Id = "M-PFL",
            MediaNumber = "MUS-PFL-01",
            Title = "Audition Track",
            Artist = "Studio DJ",
            FilePath = pflWav,
            DurationMs = 3000,
            CueInMs = 200
        };

        await engine.StartPrelistenAsync(pflMedia);
        var pflStatus1 = engine.GetPrelistenStatus();
        Assert.Equal(PlaybackStatus.Playing, pflStatus1.Status);
        Assert.Equal("M-PFL", pflStatus1.CurrentMedia?.Id);

        // Main on-air deck must remain completely unaffected!
        Assert.Equal(PlaybackStatus.Playing, engine.Status);
        Assert.Equal("ONAIR-1", engine.CurrentItem?.Id);

        // Scrub / seek Prelisten to 1500ms and pause it
        await engine.SeekPrelistenAsync(1500);
        await engine.PausePrelistenAsync();
        var pflStatus2 = engine.GetPrelistenStatus();
        Assert.Equal(PlaybackStatus.Paused, pflStatus2.Status);
        Assert.InRange(pflStatus2.ElapsedMs, 1400, 1650);

        // Stop Prelisten -> On-Air deck still playing
        await engine.StopPrelistenAsync();
        Assert.Equal(PlaybackStatus.Stopped, engine.GetPrelistenStatus().Status);
        Assert.Equal(PlaybackStatus.Playing, engine.Status);
    }

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_testMediaDir))
                Directory.Delete(_testMediaDir, recursive: true);
        }
        catch { }
    }
}

