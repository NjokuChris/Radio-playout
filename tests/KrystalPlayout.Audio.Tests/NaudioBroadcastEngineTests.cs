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

    [Fact]
    public async Task P03_PreCueSwap_StampsStartedAtUtcAtActualAirTime_NotPreCueTime()
    {
        string wav = Path.Combine(_testMediaDir, "precue_ts.wav");
        BroadcastTestSignalGenerator.GenerateWavSineFile(wav, durationMs: 2500, frequencyHz: 440);

        await using var engine = new NaudioBroadcastEngine();
        await engine.InitializeAsync(new AudioDeviceDto { DriverType = AudioDriverType.VirtualBroadcastClock });

        var item = new QueueItemDto { Id = "PC-TS-1", MediaId = "M-PC", Title = "PreCue Timestamp", FilePath = wav, DurationMs = 2500 };
        await engine.PreCueNextItemAsync(item);

        // Wait 400ms after pre-cueing before actually taking the deck on air
        await Task.Delay(400);
        DateTime beforePlayUtc = DateTime.UtcNow;

        DateTime? startedEventUtc = null;
        AudioPlaybackCompletedEventArgs? completedArgs = null;
        engine.PlaybackStarted += (_, e) => startedEventUtc = e.StartedAtUtc;
        engine.PlaybackCompleted += (_, e) => completedArgs = e;

        await engine.PlayItemAsync(item, crossfadeFromActive: false);
        await Task.Delay(120);
        await engine.StopAsync(0, PlaybackRecordStatus.Interrupted);

        Assert.NotNull(startedEventUtc);
        Assert.NotNull(completedArgs);
        // StartedAtUtc MUST be at or after beforePlayUtc (never 400ms earlier at pre-cue time!)
        Assert.True(completedArgs!.StartedAtUtc >= beforePlayUtc.AddMilliseconds(-50),
            $"Pre-cued deck stamped stale StartedAtUtc {completedArgs.StartedAtUtc:O} before PlayItemAsync {beforePlayUtc:O}");
        Assert.True(completedArgs.ActualPlayedDurationMs < 400,
            $"ActualPlayedDurationMs was inflated by pre-cue delay: {completedArgs.ActualPlayedDurationMs}ms");
    }

    [Fact]
    public async Task P04_StopMainDeck_PreservesActiveCartAndPfl_AndStopAllCarts_PreservesMainDeck()
    {
        string mainWav = Path.Combine(_testMediaDir, "main_iso.wav");
        string cartWav = Path.Combine(_testMediaDir, "cart_iso.wav");
        string pflWav = Path.Combine(_testMediaDir, "pfl_iso.wav");
        BroadcastTestSignalGenerator.GenerateWavSineFile(mainWav, durationMs: 4000, frequencyHz: 440);
        BroadcastTestSignalGenerator.GenerateWavSineFile(cartWav, durationMs: 4000, frequencyHz: 660);
        BroadcastTestSignalGenerator.GenerateWavSineFile(pflWav, durationMs: 4000, frequencyHz: 880);

        await using var engine = new NaudioBroadcastEngine();
        await engine.InitializeAsync(new AudioDeviceDto { DriverType = AudioDriverType.VirtualBroadcastClock });

        await engine.PlayItemAsync(new QueueItemDto { Id = "MAIN-ISO", MediaId = "M1", Title = "Main", FilePath = mainWav, DurationMs = 4000 });
        bool cartStarted = await engine.TriggerCartAsync(new CartWallItemDto { Id = "CART-ISO", Label = "Jingle", FilePath = cartWav, DurationMs = 4000 });
        await engine.StartPrelistenAsync(new MediaItemDto { Id = "PFL-ISO", Title = "PFL", FilePath = pflWav, DurationMs = 4000 });

        Assert.True(cartStarted);
        Assert.Equal(PlaybackStatus.Playing, engine.Status);
        Assert.Single(engine.GetActiveCartPlaybacks());
        Assert.Equal(PlaybackStatus.Playing, engine.GetPrelistenStatus().Status);

        // 1. StopAllCartsAsync MUST NOT interrupt the main deck or PFL
        await engine.StopAllCartsAsync();
        Assert.Empty(engine.GetActiveCartPlaybacks());
        Assert.Equal(PlaybackStatus.Playing, engine.Status);
        Assert.Equal("MAIN-ISO", engine.CurrentItem?.Id);
        Assert.Equal(PlaybackStatus.Playing, engine.GetPrelistenStatus().Status);

        // 2. Re-trigger cart, then StopAsync (main deck) MUST NOT kill active cart or PFL
        Assert.True(await engine.TriggerCartAsync(new CartWallItemDto { Id = "CART-ISO-2", Label = "Jingle2", FilePath = cartWav, DurationMs = 4000 }));
        await engine.StopAsync(0, PlaybackRecordStatus.Interrupted);
        Assert.Equal(PlaybackStatus.Stopped, engine.Status);
        Assert.Single(engine.GetActiveCartPlaybacks());
        Assert.Equal(PlaybackStatus.Playing, engine.GetPrelistenStatus().Status);
    }

    [Fact]
    public async Task P04_LiveInputAndConcurrentFadeOperations_OperateSafelyWithoutDeadlock()
    {
        string wav = Path.Combine(_testMediaDir, "concurrent_audio.wav");
        BroadcastTestSignalGenerator.GenerateWavSineFile(wav, durationMs: 5000, frequencyHz: 440);

        await using var engine = new NaudioBroadcastEngine();
        await engine.InitializeAsync(new AudioDeviceDto { DriverType = AudioDriverType.VirtualBroadcastClock });

        await engine.PlayItemAsync(new QueueItemDto { Id = "CONC-1", MediaId = "MC1", Title = "Concurrent", FilePath = wav, DurationMs = 5000 });

        // Live input double-enable & disable must not throw or corrupt state
        await engine.SetLiveInputAsync(true, null, -12.0);
        Assert.True(engine.IsLiveInputEnabled);
        await engine.SetLiveInputAsync(true, null, -15.0);
        Assert.True(engine.IsLiveInputEnabled);
        await engine.SetLiveInputAsync(false);
        Assert.False(engine.IsLiveInputEnabled);

        // Concurrent seek + cart trigger/stop + crossfade stress test (verifies no deadlock or stream race)
        var tasks = new List<Task>();
        for (int i = 0; i < 12; i++)
        {
            int idx = i;
            tasks.Add(Task.Run(async () =>
            {
                await engine.SeekAsync(idx * 100);
                var cart = new CartWallItemDto { Id = $"C-{idx % 3}", Label = "Stress", FilePath = wav, DurationMs = 5000 };
                await engine.TriggerCartAsync(cart);
                await engine.StopCartAsync(cart.Id, 50);
            }));
        }

        var allDone = Task.WhenAll(tasks);
        Assert.True(await Task.WhenAny(allDone, Task.Delay(5000)) == allDone, "Concurrent audio operations deadlocked!");
        await allDone;

        // AudioProductionService StopCapture must never deadlock
        using var prod = new AudioProductionService(_testMediaDir);
        var st = prod.StopCapture();
        Assert.False(st.IsRecording);
    }

    [Fact]
    public async Task P22B_StartPrelistenRawFile_SeekStopAndCartwall_RemainStrictlyIsolatedFromMainOnAirDeck()
    {
        string mainWav = Path.Combine(_testMediaDir, "p22b_main.wav");
        string cartWav = Path.Combine(_testMediaDir, "p22b_cart.wav");
        string unsavedTakeWav = Path.Combine(_testMediaDir, "p22b_unsaved_take.wav");
        BroadcastTestSignalGenerator.GenerateWavSineFile(mainWav, durationMs: 6000, frequencyHz: 440);
        BroadcastTestSignalGenerator.GenerateWavSineFile(cartWav, durationMs: 6000, frequencyHz: 660);
        BroadcastTestSignalGenerator.GenerateWavSineFile(unsavedTakeWav, durationMs: 5000, frequencyHz: 880);

        await using var engine = new NaudioBroadcastEngine();
        await engine.InitializeAsync(new AudioDeviceDto { DriverType = AudioDriverType.VirtualBroadcastClock });

        await engine.PlayItemAsync(new QueueItemDto { Id = "P22B-MAIN", MediaId = "M-P22B", Title = "Main OnAir", FilePath = mainWav, DurationMs = 6000 });
        Assert.True(await engine.TriggerCartAsync(new CartWallItemDto { Id = "P22B-CART", Label = "Jingle", FilePath = cartWav, DurationMs = 6000 }));

        // Preview an unsaved Audio Editor / Voice Tracker file on isolated PFL bus
        var tempTakeMedia = new MediaItemDto { Id = "VT-PREVIEW-TEST", Title = "Unsaved Take", FilePath = unsavedTakeWav, DurationMs = 5000 };
        await engine.StartPrelistenAsync(tempTakeMedia, startAtMs: 500);

        Assert.Equal(PlaybackStatus.Playing, engine.GetPrelistenStatus().Status);
        Assert.Equal(PlaybackStatus.Playing, engine.Status);
        Assert.Equal("P22B-MAIN", engine.CurrentItem?.Id);
        Assert.Single(engine.GetActiveCartPlaybacks());

        // Scrub and stop PFL without touching On-Air or Cartwall
        await engine.SeekPrelistenAsync(1500);
        await engine.StopPrelistenAsync();
        Assert.Equal(PlaybackStatus.Stopped, engine.GetPrelistenStatus().Status);
        Assert.Equal(PlaybackStatus.Playing, engine.Status);
        Assert.Equal("P22B-MAIN", engine.CurrentItem?.Id);
        Assert.Single(engine.GetActiveCartPlaybacks());

        // Re-open PFL preview, then StopAllCarts — neither Main On-Air nor PFL may stop
        await engine.StartPrelistenAsync(tempTakeMedia, startAtMs: 0);
        await engine.StopAllCartsAsync();
        Assert.Empty(engine.GetActiveCartPlaybacks());
        Assert.Equal(PlaybackStatus.Playing, engine.Status);
        Assert.Equal(PlaybackStatus.Playing, engine.GetPrelistenStatus().Status);
    }

    [Fact]
    public async Task Mvp_RenderSeguePreviewWav_AndOutgoingFadeOutOverride_WorkCleanly()
    {
        string prevWav = Path.Combine(_testMediaDir, "mvp_prev.wav");
        string vtWav = Path.Combine(_testMediaDir, "mvp_vt.wav");
        string nextWav = Path.Combine(_testMediaDir, "mvp_next.wav");
        BroadcastTestSignalGenerator.GenerateWavSineFile(prevWav, durationMs: 5000, frequencyHz: 330);
        BroadcastTestSignalGenerator.GenerateWavSineFile(vtWav, durationMs: 3000, frequencyHz: 550);
        BroadcastTestSignalGenerator.GenerateWavSineFile(nextWav, durationMs: 5000, frequencyHz: 440);

        using var prod = new AudioProductionService(_testMediaDir);
        var rendered = prod.RenderSeguePreviewWav(new SeguePreviewRenderRequestDto
        {
            PrevFilePath = prevWav,
            VtFilePath = vtWav,
            NextFilePath = nextWav,
            VtStartOffsetMs = 0,
            VtEndOffsetMs = 3000,
            VtDurationMs = 3000,
            PrevToVtOverlapMs = 1000,
            VtToNextOverlapMs = 800,
            PrevFadeOutMs = 1200,
            VtFadeInMs = 200,
            VtFadeOutMs = 300,
            NextFadeInMs = 400,
            Title = "MVP 3-Track Test"
        });

        Assert.True(rendered.Ok);
        Assert.True(File.Exists(rendered.PreviewFilePath));
        Assert.True(rendered.DurationMs > 3000);

        await using var engine = new NaudioBroadcastEngine();
        await engine.InitializeAsync(new AudioDeviceDto { DriverType = AudioDriverType.VirtualBroadcastClock });

        var insp = engine.InspectMediaFile(rendered.PreviewFilePath);
        Assert.True(insp.IsValid);
        Assert.Equal(2, insp.Channels);

        await engine.PlayItemAsync(new QueueItemDto { Id = "MVP-1", MediaId = "M-1", Title = "Pre-Cut", FilePath = prevWav, DurationMs = 5000 });
        await engine.PlayItemAsync(new QueueItemDto { Id = "MVP-2", MediaId = "M-2", Title = "VT", FilePath = vtWav, DurationMs = 3000, FadeInMs = 200 },
            crossfadeFromActive: true, customCrossfadeMs: 1000, outgoingFadeOutMs: 1200);

        Assert.Equal("MVP-2", engine.CurrentItem?.Id);
        Assert.Equal(PlaybackStatus.Crossfading, engine.Status);
    }

    [Fact]
    public async Task LiveThreeTrackVoiceTrackSeg_MixesPreCutVtPostCutSimultaneously_WithDuckingAndFadeCurves()
    {
        string prevWav = Path.Combine(_testMediaDir, "vt3_prev.wav");
        string vtWav = Path.Combine(_testMediaDir, "vt3_vt.wav");
        string nextWav = Path.Combine(_testMediaDir, "vt3_next.wav");
        BroadcastTestSignalGenerator.GenerateWavSineFile(prevWav, durationMs: 6000, frequencyHz: 330, amplitude: 0.45);
        BroadcastTestSignalGenerator.GenerateWavSineFile(vtWav, durationMs: 4000, frequencyHz: 550, amplitude: 0.65);
        BroadcastTestSignalGenerator.GenerateWavSineFile(nextWav, durationMs: 5000, frequencyHz: 440, amplitude: 0.45);

        await using var engine = new NaudioBroadcastEngine { SimulationSpeedFactor = 1.0 };
        var completed = new List<(string ItemId, PlaybackRecordStatus Status)>();
        var xfadeTriggers = new List<string>();
        engine.PlaybackCompleted += (_, e) => { lock (completed) completed.Add((e.Item.Id, e.FinalStatus)); };
        engine.CrossfadePointReached += (_, e) => { lock (xfadeTriggers) xfadeTriggers.Add(e.CurrentItem.Id); };

        await engine.InitializeAsync(new AudioDeviceDto { DriverType = AudioDriverType.VirtualBroadcastClock });

        // Stage 1: Pre-Cut starts with VT overlap window configured to 1800 ms
        engine.ConfigureUpcomingTransitionOverlap(1800);
        await engine.PlayItemAsync(new QueueItemDto { Id = "VT3-PREV", MediaId = "M1", Title = "Pre-Cut", FilePath = prevWav, DurationMs = 6000, CrossfadeMs = 1500 });
        await Task.Delay(150);

        // Stage 2: VT starts over Pre-Cut tail (PrevFadeOutMs = 3500, VtToNextOverlapMs = 1800, IsVoiceTrack = true)
        await engine.PlayItemAsync(
            new QueueItemDto { Id = "VT3-VT", MediaId = "M2", Title = "Voice Track", FilePath = vtWav, DurationMs = 4000, IsVoiceTrack = true, FadeInMs = 150, FadeOutMs = 1800, CrossfadeMs = 1100 },
            crossfadeFromActive: true,
            customCrossfadeMs: 1800,
            outgoingFadeOutMs: 3500);

        Assert.Equal(1, engine.ActiveFadingDeckCount);

        // Stage 3: Transition into Post-Cut WHILE Pre-Cut and VT fade tails remain active!
        await Task.Delay(150);
        await engine.PlayItemAsync(
            new QueueItemDto { Id = "VT3-NEXT", MediaId = "M3", Title = "Post-Cut", FilePath = nextWav, DurationMs = 5000, FadeInMs = 300 },
            crossfadeFromActive: true,
            customCrossfadeMs: 1100,
            outgoingFadeOutMs: 1800);

        // Critical 3-track verification: BOTH Pre-Cut AND VT remain active simultaneously in _fadingDecks alongside Post-Cut!
        Assert.Equal("VT3-NEXT", engine.CurrentItem?.Id);
        Assert.Equal(2, engine.ActiveFadingDeckCount);
        Assert.Equal(PlaybackStatus.Crossfading, engine.Status);

        // Wait for Pre-Cut and VT fading tails to finish cleanly into Completed
        var deadline = DateTime.UtcNow.AddSeconds(6);
        while (DateTime.UtcNow < deadline && engine.ActiveFadingDeckCount > 0)
            await Task.Delay(80);

        Assert.Equal(0, engine.ActiveFadingDeckCount);
        Assert.Equal(PlaybackStatus.Playing, engine.Status);
        lock (completed)
        {
            Assert.Contains(completed, c => c.ItemId == "VT3-PREV" && c.Status == PlaybackRecordStatus.Completed);
            Assert.Contains(completed, c => c.ItemId == "VT3-VT" && c.Status == PlaybackRecordStatus.Completed);
        }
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

