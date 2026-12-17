using System.Collections.Concurrent;
using System.Diagnostics;
using NAudio.CoreAudioApi;
using NAudio.Wave;
using NAudio.Wave.SampleProviders;
using KrystalPlayout.Core;
using KrystalPlayout.Shared;

namespace KrystalPlayout.Audio;

/// <summary>
/// Production Broadcast Audio Engine built on a continuous 32-bit IEEE Float Master Mixing Bus.
/// Supports Deck A/B gapless & crossfade transitions, polyphonic Cart Wall, Live Input ducking,
/// real-time stereo peak/RMS dBFS metering, silence detection, and automatic backup output failover.
/// </summary>
public sealed class NaudioBroadcastEngine : IAudioEngine
{
    private const int MasterSampleRate = 44100;
    private const int MasterChannels = 2;

    private readonly object _stateLock = new();
    private readonly MixingSampleProvider _masterMixer;
    private readonly MasterMeterAndGainSampleProvider _masterBus;
    private readonly MixingSampleProvider _prelistenMixer;
    private readonly MasterMeterAndGainSampleProvider _prelistenBus;
    private readonly ConcurrentDictionary<string, ActiveCartChannel> _activeCarts = new();
    private readonly BroadcastTimeAnnouncer _timeAnnouncer = new();

    private IWavePlayer? _hardwarePlayer;
    private IWavePlayer? _prelistenHardwarePlayer;
    private CancellationTokenSource? _engineLoopCts;
    private Task? _engineLoopTask;

    private ActiveDeckChannel? _activeDeck;
    private readonly List<ActiveDeckChannel> _fadingDecks = new();
    private ActiveDeckChannel? _preCuedDeck;
    private ActiveDeckChannel? _prelistenDeck;
    private volatile int _upcomingTransitionOverlapLeadMs;
    private const double VoiceTrackBedDuckDb = -9.0;
    private MediaItemDto? _prelistenMedia;
    private PlaybackStatus _prelistenStatus = PlaybackStatus.Stopped;
    private string _monitorOutputDeviceName = "Studio Headphone / Cue Monitor";
    private string _mainOutputDeviceId = string.Empty;
    private string _monitorOutputDeviceId = string.Empty;

    private WaveInEvent? _liveInputDevice;
    private BufferedWaveProvider? _liveInputBuffer;
    private ISampleProvider? _liveInputSampleProvider;
    private double _liveInputDuckDb;

    private AudioDeviceDto? _primaryDevice;
    private AudioDeviceDto? _backupDevice;
    private bool _usingBackupOutput;
    private string _activeOutputDeviceName = "Default Broadcast Output";

    private double _silenceThresholdDb = -55.0;
    private double _silenceTimeoutSeconds = 15.0;
    private bool _silenceDetectionEnabled = true;
    private DateTime? _silenceBeganAtUtc;
    private bool _isInSilenceAlertState;

    public PlaybackStatus Status { get; private set; } = PlaybackStatus.Stopped;
    public string ActivePlaybackEventId => _activeDeck?.PlaybackEventId ?? string.Empty;
    public QueueItemDto? CurrentItem => _activeDeck?.Item;
    public long ElapsedMs => _activeDeck?.ElapsedMs ?? 0;
    public long RemainingMs => _activeDeck?.RemainingMs ?? 0;
    public long TotalDurationMs => _activeDeck?.EffectiveDurationMs ?? 0;
    public double LeftPeakDb => _masterBus.LeftPeakDb;
    public double RightPeakDb => _masterBus.RightPeakDb;

    public double MasterVolumeDb
    {
        get => _masterBus.MasterGainDb;
        set => _masterBus.MasterGainDb = Math.Clamp(value, -60.0, 12.0);
    }

    public int DefaultCrossfadeMs { get; set; } = 1500;
    public bool IsLiveInputEnabled { get; private set; }
    public string ActiveOutputDeviceName => _activeOutputDeviceName;
    public bool IsUsingBackupOutput => _usingBackupOutput;
    public bool IsPflSharingMainOutputDevice =>
        !string.IsNullOrWhiteSpace(_mainOutputDeviceId) &&
        string.Equals(_mainOutputDeviceId, _monitorOutputDeviceId, StringComparison.OrdinalIgnoreCase);
    public string? PreCuedQueueItemId
    {
        get { lock (_stateLock) return _preCuedDeck?.Item.Id; }
    }
    public bool IsMasterLimiterEnabled
    {
        get => _masterBus.IsLimiterEnabled;
        set => _masterBus.IsLimiterEnabled = value;
    }
    public double MasterLimiterCeilingDb
    {
        get => _masterBus.LimiterCeilingDb;
        set => _masterBus.LimiterCeilingDb = value;
    }

    /// <summary>
    /// Time acceleration factor for deterministic automated testing (1.0 = exact real-time wall-clock).
    /// </summary>
    public double SimulationSpeedFactor { get; set; } = 1.0;

    public event EventHandler<AudioPlaybackStartedEventArgs>? PlaybackStarted;
    public event EventHandler<AudioPlaybackCompletedEventArgs>? PlaybackCompleted;
    public event EventHandler<AudioPositionChangedEventArgs>? PositionChanged;
    public event EventHandler<AudioCrossfadeTriggerEventArgs>? CrossfadePointReached;
    public event EventHandler<AudioDeviceStateChangedEventArgs>? OutputDeviceStateChanged;
    public event EventHandler<SilenceDetectedEventArgs>? SilenceDetected;
    public event EventHandler? SilenceResolved;

    public NaudioBroadcastEngine()
    {
        var waveFormat = WaveFormat.CreateIeeeFloatWaveFormat(MasterSampleRate, MasterChannels);
        _masterMixer = new MixingSampleProvider(waveFormat)
        {
            ReadFully = true
        };
        _masterBus = new MasterMeterAndGainSampleProvider(_masterMixer);

        _prelistenMixer = new MixingSampleProvider(waveFormat)
        {
            ReadFully = true
        };
        _prelistenBus = new MasterMeterAndGainSampleProvider(_prelistenMixer);
    }

    public Task InitializeAsync(AudioDeviceDto? primaryDevice = null, AudioDeviceDto? backupDevice = null, CancellationToken cancellationToken = default)
    {
        _primaryDevice = primaryDevice;
        _backupDevice = backupDevice;

        InitializeOutputDevice(primaryDevice, isFailover: false);
        InitializePrelistenMonitorDevice(null);

        if (_engineLoopCts == null)
        {
            _engineLoopCts = new CancellationTokenSource();
            _engineLoopTask = Task.Run(() => RunEngineSupervisorLoopAsync(_engineLoopCts.Token), CancellationToken.None);
        }

        return Task.CompletedTask;
    }

    private void InitializePrelistenMonitorDevice(AudioDeviceDto? monitorDevice)
    {
        try
        {
            _prelistenHardwarePlayer?.Stop();
            _prelistenHardwarePlayer?.Dispose();
            _prelistenHardwarePlayer = null;
        }
        catch { }

        if (monitorDevice?.DriverType == AudioDriverType.VirtualBroadcastClock ||
            _primaryDevice?.DriverType == AudioDriverType.VirtualBroadcastClock)
        {
            _monitorOutputDeviceName = monitorDevice?.FriendlyName ?? "Virtual Studio Cue Bus";
            return;
        }

        try
        {
            using var enumerator = new MMDeviceEnumerator();
            MMDevice? mmDevice = null;
            if (!string.IsNullOrWhiteSpace(monitorDevice?.DeviceIdentifier))
            {
                mmDevice = enumerator.EnumerateAudioEndPoints(DataFlow.Render, DeviceState.Active)
                    .FirstOrDefault(d => d.ID == monitorDevice.DeviceIdentifier || d.FriendlyName.Contains(monitorDevice.FriendlyName, StringComparison.OrdinalIgnoreCase));
            }

            // Default to Communications / Headphone endpoint if available, or default multimedia shared WASAPI session
            mmDevice ??= enumerator.GetDefaultAudioEndpoint(DataFlow.Render, Role.Communications)
                         ?? enumerator.GetDefaultAudioEndpoint(DataFlow.Render, Role.Multimedia);

            if (mmDevice != null)
            {
                var wasapi = new WasapiOut(mmDevice, AudioClientShareMode.Shared, true, 80);
                wasapi.Init(_prelistenBus);
                wasapi.Play();
                _prelistenHardwarePlayer = wasapi;
                _monitorOutputDeviceId = mmDevice.ID;
                _monitorOutputDeviceName = $"CUE/PFL: {mmDevice.FriendlyName}";
                return;
            }
        }
        catch { }

        _prelistenHardwarePlayer = null;
        _monitorOutputDeviceName = "Virtual Studio Cue Bus";
    }

    private void InitializeOutputDevice(AudioDeviceDto? targetDevice, bool isFailover)
    {
        try
        {
            _hardwarePlayer?.Stop();
            _hardwarePlayer?.Dispose();
            _hardwarePlayer = null;
        }
        catch
        {
            // Ignore cleanup exceptions on faulted device
        }

        if (targetDevice?.DriverType == AudioDriverType.VirtualBroadcastClock)
        {
            _activeOutputDeviceName = string.IsNullOrWhiteSpace(targetDevice.FriendlyName)
                ? "Virtual Broadcast Clock (Deterministic PCM Bus)"
                : targetDevice.FriendlyName;
            _usingBackupOutput = isFailover;
            return;
        }

        try
        {
            if (targetDevice != null && targetDevice.DriverType == AudioDriverType.Asio && AsioOut.isSupported())
            {
                var asio = string.IsNullOrWhiteSpace(targetDevice.DeviceIdentifier)
                    ? new AsioOut()
                    : new AsioOut(targetDevice.DeviceIdentifier);
                asio.Init(_masterBus);
                asio.Play();
                _hardwarePlayer = asio;
                _activeOutputDeviceName = $"ASIO: {asio.DriverName}";
                _usingBackupOutput = isFailover;
                return;
            }

            using var enumerator = new MMDeviceEnumerator();
            MMDevice? mmDevice = null;
            if (!string.IsNullOrWhiteSpace(targetDevice?.DeviceIdentifier))
            {
                mmDevice = enumerator.EnumerateAudioEndPoints(DataFlow.Render, DeviceState.Active)
                    .FirstOrDefault(d => d.ID == targetDevice.DeviceIdentifier || d.FriendlyName.Contains(targetDevice.FriendlyName, StringComparison.OrdinalIgnoreCase));
            }

            mmDevice ??= enumerator.GetDefaultAudioEndpoint(DataFlow.Render, Role.Multimedia);

            if (mmDevice != null)
            {
                var shareMode = targetDevice?.DriverType == AudioDriverType.WasapiExclusive
                    ? AudioClientShareMode.Exclusive
                    : AudioClientShareMode.Shared;
                int latency = Math.Clamp(targetDevice?.BufferMs ?? 100, 20, 500);
                var wasapi = new WasapiOut(mmDevice, shareMode, true, latency);
                wasapi.Init(_masterBus);
                wasapi.Play();
                _hardwarePlayer = wasapi;
                _mainOutputDeviceId = mmDevice.ID;
                _activeOutputDeviceName = $"WASAPI: {mmDevice.FriendlyName}";
                _usingBackupOutput = isFailover;
                return;
            }
        }
        catch
        {
            // If physical sound card initialization fails (e.g. headless server or unplugged audio interface),
            // gracefully fall back to the deterministic Virtual Broadcast Clock so playout timing and decoding continue without crashing.
        }

        _hardwarePlayer = null;
        _activeOutputDeviceName = isFailover
            ? (_backupDevice?.FriendlyName ?? "Backup Virtual Broadcast Bus")
            : "Virtual Broadcast Clock (Auto-Fallback)";
        _usingBackupOutput = isFailover;
    }

    public MediaFileInspectionResult InspectMediaFile(string filePath)
    {
        return BroadcastAudioDecoder.Inspect(filePath);
    }

    public double[] ExtractWaveformPeaks(string filePath, int bins = 240)
    {
        bins = Math.Clamp(bins, 20, 600);
        var peaks = new double[bins];
        if (string.IsNullOrWhiteSpace(filePath) || !File.Exists(filePath))
            return peaks;

        try
        {
            using var reader = new AudioFileReader(filePath);
            long totalSamples = reader.Length / (reader.WaveFormat.BitsPerSample / 8);
            if (totalSamples <= 0) return peaks;

            int channels = Math.Max(1, reader.WaveFormat.Channels);
            long samplesPerBin = Math.Max(channels, totalSamples / bins);
            float[] buffer = new float[Math.Min(16384, Math.Max(channels * 256, (int)Math.Min(samplesPerBin, 16384)))];

            long sampleCursor = 0;
            int read;
            while ((read = reader.Read(buffer, 0, buffer.Length)) > 0)
            {
                for (int i = 0; i < read; i++)
                {
                    int bin = (int)Math.Min(bins - 1, (sampleCursor + i) * bins / totalSamples);
                    double abs = Math.Abs(buffer[i]);
                    if (abs > peaks[bin]) peaks[bin] = abs;
                }
                sampleCursor += read;
            }
        }
        catch
        {
            // Return zeroed peaks gracefully if file cannot be decoded
        }

        return peaks;
    }

    public int ActiveFadingDeckCount
    {
        get
        {
            lock (_stateLock) return _fadingDecks.Count;
        }
    }

    public void ConfigureUpcomingTransitionOverlap(int? overlapLeadMs)
    {
        _upcomingTransitionOverlapLeadMs = overlapLeadMs is > 0
            ? Math.Clamp(overlapLeadMs.Value, 100, 15000)
            : 0;
    }

    public Task PreCueNextItemAsync(QueueItemDto? nextItem, CancellationToken cancellationToken = default)
    {
        if (nextItem == null || string.IsNullOrWhiteSpace(nextItem.FilePath) || !File.Exists(nextItem.FilePath))
        {
            lock (_stateLock)
            {
                _preCuedDeck?.Dispose();
                _preCuedDeck = null;
            }
            return Task.CompletedTask;
        }

        lock (_stateLock)
        {
            if (_preCuedDeck != null && string.Equals(_preCuedDeck.Item.Id, nextItem.Id, StringComparison.Ordinal))
                return Task.CompletedTask;
        }

        return Task.Run(() =>
        {
            try
            {
                var stream = BroadcastAudioDecoder.OpenAudioStream(nextItem.FilePath);
                var deck = new ActiveDeckChannel(Guid.NewGuid().ToString("N"), nextItem, stream, MasterSampleRate, MasterChannels);
                lock (_stateLock)
                {
                    _preCuedDeck?.Dispose();
                    _preCuedDeck = deck;
                }
            }
            catch
            {
                // Pre-cue failure will be surfaced cleanly if/when PlayItemAsync attempts playback
            }
        }, cancellationToken);
    }

    public Task<string> PlayItemAsync(QueueItemDto item, bool crossfadeFromActive = false, int? customCrossfadeMs = null, int? outgoingFadeOutMs = null, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(item);

        DateTime startedAtUtc = DateTime.UtcNow;
        ActiveDeckChannel? newDeck = null;

        // Zero-latency swap: consume pre-cued deck only if identity, file path, cue window, and fade settings still match
        ActiveDeckChannel? stalePreCued = null;
        lock (_stateLock)
        {
            if (_preCuedDeck != null &&
                string.Equals(_preCuedDeck.Item.Id, item.Id, StringComparison.Ordinal) &&
                string.Equals(_preCuedDeck.Item.FilePath, item.FilePath, StringComparison.OrdinalIgnoreCase) &&
                _preCuedDeck.Item.CustomStartMs == item.CustomStartMs &&
                _preCuedDeck.Item.CustomEndMs == item.CustomEndMs &&
                _preCuedDeck.Item.FadeInMs == item.FadeInMs &&
                _preCuedDeck.Item.FadeOutMs == item.FadeOutMs)
            {
                newDeck = _preCuedDeck;
                _preCuedDeck = null;
            }
            else if (_preCuedDeck != null &&
                     string.Equals(_preCuedDeck.Item.Id, item.Id, StringComparison.Ordinal))
            {
                stalePreCued = _preCuedDeck;
                _preCuedDeck = null;
            }
        }
        stalePreCued?.Dispose();

        string playbackEventId = newDeck?.PlaybackEventId ?? Guid.NewGuid().ToString("N");

        if (newDeck == null)
        {
            if (string.IsNullOrWhiteSpace(item.FilePath) || !File.Exists(item.FilePath))
            {
                string err = $"Audio file missing on disk: '{item.FilePath}'";
                PlaybackCompleted?.Invoke(this, new AudioPlaybackCompletedEventArgs(
                    playbackEventId,
                    item,
                    startedAtUtc,
                    DateTime.UtcNow,
                    0,
                    PlaybackRecordStatus.Failed,
                    _activeOutputDeviceName,
                    err));
                throw new FileNotFoundException(err, item.FilePath);
            }

            WaveStream waveStream;
            try
            {
                waveStream = BroadcastAudioDecoder.OpenAudioStream(item.FilePath);
            }
            catch (Exception ex)
            {
                string err = $"Decoder error for '{item.FilePath}': {ex.Message}";
                PlaybackCompleted?.Invoke(this, new AudioPlaybackCompletedEventArgs(
                    playbackEventId,
                    item,
                    startedAtUtc,
                    DateTime.UtcNow,
                    0,
                    PlaybackRecordStatus.Failed,
                    _activeOutputDeviceName,
                    err));
                throw new InvalidDataException(err, ex);
            }

            newDeck = new ActiveDeckChannel(playbackEventId, item, waveStream, MasterSampleRate, MasterChannels);
        }

        int outgoingFadeMs = 0;
        ActiveDeckChannel? interruptedDeck = null;
        List<ActiveDeckChannel>? overflowFadingDecks = null;

        lock (_stateLock)
        {
            if (_activeDeck != null)
            {
                outgoingFadeMs = customCrossfadeMs ?? (_activeDeck.Item.FadeOutMs > 0
                    ? _activeDeck.Item.FadeOutMs
                    : (_activeDeck.Item.CrossfadeMs > 0 ? _activeDeck.Item.CrossfadeMs : DefaultCrossfadeMs));

                if (crossfadeFromActive && (Status == PlaybackStatus.Playing || Status == PlaybackStatus.Crossfading) && outgoingFadeMs > 0)
                {
                    // Allow multiple overlapping fading decks (e.g. Pre-Cut fading while VT talks over into Post-Cut).
                    // Cap at 4 concurrent tails only to guard runaway rapid-skip floods.
                    while (_fadingDecks.Count >= 4)
                    {
                        var oldest = _fadingDecks[0];
                        _fadingDecks.RemoveAt(0);
                        oldest.ForceStop();
                        _masterMixer.RemoveMixerInput(oldest.SampleProvider);
                        (overflowFadingDecks ??= new List<ActiveDeckChannel>()).Add(oldest);
                    }

                    int effectiveFadeOutMs = outgoingFadeOutMs.HasValue && outgoingFadeOutMs.Value > 0
                        ? outgoingFadeOutMs.Value
                        : outgoingFadeMs;
                    if (item.IsVoiceTrack && !_activeDeck.Item.IsVoiceTrack)
                    {
                        // Duck Pre-Cut music bed smoothly underneath the incoming Voice Track
                        _activeDeck.SetDuckGainDb(VoiceTrackBedDuckDb);
                    }
                    _activeDeck.BeginFadeOut(effectiveFadeOutMs);
                    _fadingDecks.Add(_activeDeck);
                    if (item.FadeInMs <= 0)
                    {
                        newDeck.BeginFadeIn(Math.Min(outgoingFadeMs / 2, 800));
                    }
                    Status = PlaybackStatus.Crossfading;
                }
                else
                {
                    interruptedDeck = _activeDeck;
                    _activeDeck.ForceStop();
                    _masterMixer.RemoveMixerInput(_activeDeck.SampleProvider);
                }
            }

            // Stamp actual air-time UTC right when the deck goes live on _masterMixer (critical for pre-cued decks!)
            startedAtUtc = DateTime.UtcNow;
            newDeck.MarkStartedNow(startedAtUtc);
            if (IsLiveInputEnabled)
            {
                newDeck.SetDuckGainDb(_liveInputDuckDb);
            }
            else if (crossfadeFromActive && !item.IsVoiceTrack && _fadingDecks.Any(fd => fd.Item.IsVoiceTrack && !fd.IsFinished))
            {
                // Duck Post-Cut intro bed while outgoing Voice Track completes its closing words, then restore automatically
                newDeck.SetDuckGainDb(VoiceTrackBedDuckDb);
            }
            _activeDeck = newDeck;
            _upcomingTransitionOverlapLeadMs = 0;
            _masterMixer.AddMixerInput(newDeck.SampleProvider);
            if (Status != PlaybackStatus.Crossfading)
            {
                Status = PlaybackStatus.Playing;
            }
        }

        if (overflowFadingDecks != null)
        {
            foreach (var done in overflowFadingDecks)
                FinalizeDeck(done, PlaybackRecordStatus.Completed);
        }

        if (interruptedDeck != null)
        {
            FinalizeDeck(interruptedDeck, PlaybackRecordStatus.Interrupted);
        }

        PlaybackStarted?.Invoke(this, new AudioPlaybackStartedEventArgs(
            playbackEventId,
            item,
            startedAtUtc,
            _activeOutputDeviceName));

        return Task.FromResult(playbackEventId);
    }

    public Task PauseAsync(CancellationToken cancellationToken = default)
    {
        lock (_stateLock)
        {
            if (_activeDeck != null && (Status == PlaybackStatus.Playing || Status == PlaybackStatus.Crossfading))
            {
                _activeDeck.IsPaused = true;
                Status = PlaybackStatus.Paused;
            }
        }
        return Task.CompletedTask;
    }

    public Task ResumeAsync(CancellationToken cancellationToken = default)
    {
        lock (_stateLock)
        {
            if (_activeDeck != null && Status == PlaybackStatus.Paused)
            {
                _activeDeck.IsPaused = false;
                Status = PlaybackStatus.Playing;
            }
        }
        return Task.CompletedTask;
    }

    public async Task StopAsync(int fadeOutMs = 0, PlaybackRecordStatus reason = PlaybackRecordStatus.Interrupted, CancellationToken cancellationToken = default)
    {
        ActiveDeckChannel? deckToFinalize = null;
        List<ActiveDeckChannel>? fadingToFinalize = null;

        if (fadeOutMs > 0)
        {
            lock (_stateLock)
            {
                _activeDeck?.BeginFadeOut(fadeOutMs);
            }
            int waitMs = (int)Math.Max(10, fadeOutMs / Math.Max(1.0, SimulationSpeedFactor));
            await Task.Delay(Math.Min(waitMs, 2000), cancellationToken);
        }

        lock (_stateLock)
        {
            // Decoupled Main Deck Stop: stop only main & fading decks without killing independent Cartwall or PFL channels
            if (_fadingDecks.Count > 0)
            {
                fadingToFinalize = new List<ActiveDeckChannel>(_fadingDecks);
                foreach (var fd in _fadingDecks)
                {
                    fd.ForceStop();
                    _masterMixer.RemoveMixerInput(fd.SampleProvider);
                }
                _fadingDecks.Clear();
            }

            if (_activeDeck != null)
            {
                _activeDeck.ForceStop();
                _masterMixer.RemoveMixerInput(_activeDeck.SampleProvider);
                deckToFinalize = _activeDeck;
                _activeDeck = null;
            }

            _upcomingTransitionOverlapLeadMs = 0;
            Status = PlaybackStatus.Stopped;
        }

        if (fadingToFinalize != null)
        {
            foreach (var fd in fadingToFinalize)
                FinalizeDeck(fd, reason);
        }

        if (deckToFinalize != null)
        {
            FinalizeDeck(deckToFinalize, reason);
        }

        PositionChanged?.Invoke(this, new AudioPositionChangedEventArgs(
            string.Empty,
            0,
            0,
            0,
            _activeCarts.IsEmpty && !IsLiveInputEnabled ? -96.0 : _masterBus.LeftPeakDb,
            _activeCarts.IsEmpty && !IsLiveInputEnabled ? -96.0 : _masterBus.RightPeakDb));
    }

    public Task SeekAsync(long positionMs, CancellationToken cancellationToken = default)
    {
        lock (_stateLock)
        {
            _activeDeck?.SeekToMs(positionMs);
        }
        return Task.CompletedTask;
    }

    public Task<bool> TriggerCartAsync(CartWallItemDto cart, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(cart);

        ActiveCartChannel? stoppedCart = null;
        lock (_stateLock)
        {
            if (_activeCarts.TryRemove(cart.Id, out var existingCart))
            {
                // Second click on any playing cart stops it immediately
                existingCart.ForceStop();
                _masterMixer.RemoveMixerInput(existingCart.SampleProvider);
                stoppedCart = existingCart;
            }
        }

        if (stoppedCart != null)
        {
            try { stoppedCart.Dispose(); } catch { }
            return Task.FromResult(false);
        }

        if (string.IsNullOrWhiteSpace(cart.FilePath) || !File.Exists(cart.FilePath))
            return Task.FromResult(false);

        try
        {
            var stream = BroadcastAudioDecoder.OpenAudioStream(cart.FilePath);
            var cartChannel = new ActiveCartChannel(cart, stream, MasterSampleRate, MasterChannels);
            ActiveCartChannel? replacedCart = null;

            lock (_stateLock)
            {
                // Guard against concurrent double-click race: never orphan a previous mixer input for the same cart ID
                if (_activeCarts.TryRemove(cart.Id, out var racedCart))
                {
                    racedCart.ForceStop();
                    _masterMixer.RemoveMixerInput(racedCart.SampleProvider);
                    replacedCart = racedCart;
                }

                _activeCarts[cart.Id] = cartChannel;
                _masterMixer.AddMixerInput(cartChannel.SampleProvider);
            }

            if (replacedCart != null)
            {
                try { replacedCart.Dispose(); } catch { }
            }

            return Task.FromResult(true);
        }
        catch
        {
            return Task.FromResult(false);
        }
    }

    public Task StopCartAsync(string cartId, int fadeOutMs = 150, CancellationToken cancellationToken = default)
    {
        ActiveCartChannel? removedCart = null;
        lock (_stateLock)
        {
            if (_activeCarts.TryGetValue(cartId, out var cart))
            {
                if (fadeOutMs > 0 && !cart.IsFading)
                {
                    cart.StartFadeOut(fadeOutMs);
                }
                else if (_activeCarts.TryRemove(cartId, out var removed))
                {
                    removed.ForceStop();
                    _masterMixer.RemoveMixerInput(removed.SampleProvider);
                    removedCart = removed;
                }
            }
        }

        if (removedCart != null)
        {
            try { removedCart.Dispose(); } catch { }
        }
        return Task.CompletedTask;
    }

    public Task StopAllCartsAsync(int fadeOutMs = 200, CancellationToken cancellationToken = default)
    {
        List<ActiveCartChannel> cartsToDispose = new();
        lock (_stateLock)
        {
            foreach (var kvp in _activeCarts.ToArray())
            {
                if (_activeCarts.TryRemove(kvp.Key, out var cart))
                {
                    cart.ForceStop();
                    _masterMixer.RemoveMixerInput(cart.SampleProvider);
                    cartsToDispose.Add(cart);
                }
            }

            // Never clear _masterMixer when a main deck is playing (would cause an audible on-air dropout!).
            // Only clear stray inputs if no main/fading deck is active.
            if (_activeDeck == null && _fadingDecks.Count == 0)
            {
                _masterMixer.RemoveAllMixerInputs();
                if (IsLiveInputEnabled && _liveInputSampleProvider != null)
                    _masterMixer.AddMixerInput(_liveInputSampleProvider);
            }
        }

        foreach (var cart in cartsToDispose)
        {
            try { cart.Dispose(); } catch { }
        }

        PositionChanged?.Invoke(this, new AudioPositionChangedEventArgs(
            _activeDeck?.PlaybackEventId ?? string.Empty,
            _activeDeck?.ElapsedMs ?? 0,
            _activeDeck?.RemainingMs ?? 0,
            _activeDeck?.EffectiveDurationMs ?? 0,
            _activeDeck != null ? _masterBus.LeftPeakDb : -96.0,
            _activeDeck != null ? _masterBus.RightPeakDb : -96.0));

        return Task.CompletedTask;
    }

    public IReadOnlyCollection<string> GetActiveCartIds()
    {
        return _activeCarts.Keys.ToArray();
    }

    public IReadOnlyList<ActiveCartPlaybackDto> GetActiveCartPlaybacks()
    {
        return _activeCarts.Values
            .Where(c => !c.IsFinished)
            .Select(c => new ActiveCartPlaybackDto
            {
                CartId = c.CartId,
                Label = c.Label,
                ShortcutKey = c.ShortcutKey,
                ElapsedMs = c.ElapsedMs,
                RemainingMs = c.RemainingMs,
                TotalDurationMs = c.TotalDurationMs,
                IsFading = c.IsFading,
                OutputRoute = c.OutputRoute
            })
            .ToArray();
    }

    public Task SetLiveInputAsync(bool enabled, string? inputDeviceId = null, double duckMainDeckDb = -12.0, CancellationToken cancellationToken = default)
    {
        WaveInEvent? oldDevice = null;
        lock (_stateLock)
        {
            if (!enabled)
            {
                if (_liveInputSampleProvider != null)
                {
                    _masterMixer.RemoveMixerInput(_liveInputSampleProvider);
                    _liveInputSampleProvider = null;
                }
                oldDevice = _liveInputDevice;
                _liveInputDevice = null;
                _liveInputBuffer = null;
                IsLiveInputEnabled = false;
                _liveInputDuckDb = 0.0;
                // Restore ducking on main decks only (never duck _masterBus)
                _activeDeck?.SetDuckGainDb(0.0);
                foreach (var fd in _fadingDecks) fd.SetDuckGainDb(0.0);
                _masterBus.DuckingDb = 0.0;
            }
            else
            {
                // Guard double-enable: cleanly detach prior mic device before opening a new one
                if (_liveInputSampleProvider != null)
                {
                    _masterMixer.RemoveMixerInput(_liveInputSampleProvider);
                    _liveInputSampleProvider = null;
                }
                oldDevice = _liveInputDevice;
                _liveInputDevice = null;
                _liveInputBuffer = null;

                IsLiveInputEnabled = true;
                _liveInputDuckDb = Math.Clamp(duckMainDeckDb, -40.0, 0.0);
                // Duck ONLY music/program decks — NEVER _masterBus, which would duck the presenter's own live mic!
                _masterBus.DuckingDb = 0.0;
                _activeDeck?.SetDuckGainDb(_liveInputDuckDb);
                foreach (var fd in _fadingDecks) fd.SetDuckGainDb(_liveInputDuckDb);

                try
                {
                    int deviceCount = WaveInEvent.DeviceCount;
                    if (deviceCount > 0)
                    {
                        int deviceNumber = 0;
                        if (!string.IsNullOrWhiteSpace(inputDeviceId))
                        {
                            if (int.TryParse(inputDeviceId, out int parsed) && parsed >= 0 && parsed < deviceCount)
                            {
                                deviceNumber = parsed;
                            }
                            else
                            {
                                for (int i = 0; i < deviceCount; i++)
                                {
                                    var caps = WaveInEvent.GetCapabilities(i);
                                    if (!string.IsNullOrWhiteSpace(caps.ProductName) &&
                                        inputDeviceId.Contains(caps.ProductName, StringComparison.OrdinalIgnoreCase))
                                    {
                                        deviceNumber = i;
                                        break;
                                    }
                                }
                            }
                        }

                        var waveIn = new WaveInEvent
                        {
                            DeviceNumber = deviceNumber,
                            WaveFormat = new WaveFormat(MasterSampleRate, 16, MasterChannels),
                            BufferMilliseconds = 50
                        };
                        _liveInputBuffer = new BufferedWaveProvider(waveIn.WaveFormat)
                        {
                            DiscardOnBufferOverflow = true
                        };
                        waveIn.DataAvailable += (_, e) => _liveInputBuffer?.AddSamples(e.Buffer, 0, e.BytesRecorded);
                        _liveInputSampleProvider = _liveInputBuffer.ToSampleProvider();
                        _masterMixer.AddMixerInput(_liveInputSampleProvider);
                        waveIn.StartRecording();
                        _liveInputDevice = waveIn;
                    }
                }
                catch
                {
                    // Even if no physical mic is plugged in, keep LiveInput state & deck ducking active for operator workflow
                }
            }
        }

        if (oldDevice != null)
        {
            try { oldDevice.StopRecording(); } catch { }
            try { oldDevice.Dispose(); } catch { }
        }
        return Task.CompletedTask;
    }

    public async Task<(string SpokenPhrase, string FilePath, long DurationMs)> PlayTimeAnnouncementAsync(
        DateTime targetTime,
        TimeAnnouncerConfigDto config,
        CancellationToken cancellationToken = default)
    {
        var generated = await Task.Run(() => _timeAnnouncer.SynthesizeTimeAnnouncementFile(targetTime, config), cancellationToken);

        if (config.DeliveryMode == TimeAnnouncementDeliveryMode.InsertAsQueueTrack && Status == PlaybackStatus.Stopped)
        {
            var queueItem = new QueueItemDto
            {
                Id = $"TIME-{targetTime:HHmmss}",
                MediaId = "SYSTEM-TIME-ANNOUNCER",
                MediaNumber = $"TIME-{targetTime:HHmm}",
                Title = $"Time Check ({targetTime:t}): {generated.SpokenText}",
                Artist = config.StationName,
                CategoryName = "Station IDs",
                FilePath = generated.FilePath,
                DurationMs = generated.DurationMs,
                CrossfadeMs = 0,
                Source = PlaybackSourceType.TimeAnnouncement,
                AddedBy = "TIME_ANNOUNCER"
            };
            await PlayItemAsync(queueItem, crossfadeFromActive: false, cancellationToken: cancellationToken);
            return (generated.SpokenText, generated.FilePath, generated.DurationMs);
        }

        // Voice-Over Ducking mode: duck the active main deck track, play the time announcement over the mix, and restore gain on completion
        string cartId = $"TIME-VO-{Guid.NewGuid():N}";
        lock (_stateLock)
        {
            _activeDeck?.SetDuckGainDb(config.DuckMainDeckDb);
        }

        var timeCart = new CartWallItemDto
        {
            Id = cartId,
            Label = $"Time Check {targetTime:t}",
            FilePath = generated.FilePath,
            DurationMs = generated.DurationMs,
            PlaybackBehavior = CartPlaybackBehavior.RestartOnTrigger,
            VolumeDb = 1.5
        };

        await TriggerCartAsync(timeCart, cancellationToken);

        _ = Task.Run(async () =>
        {
            try
            {
                int waitMs = (int)Math.Max(200, generated.DurationMs / Math.Max(1.0, SimulationSpeedFactor));
                await Task.Delay(Math.Min(waitMs + 150, 15000), CancellationToken.None);
            }
            finally
            {
                lock (_stateLock)
                {
                    _activeDeck?.SetDuckGainDb(0.0);
                }
            }
        }, CancellationToken.None);

        return (generated.SpokenText, generated.FilePath, generated.DurationMs);
    }

    public IReadOnlyList<string> GetAvailableVoiceNames() => BroadcastTimeAnnouncer.GetInstalledVoices();

    public void ConfigureSilenceDetection(double thresholdDb, double timeoutSeconds, bool enabled = true)
    {
        _silenceThresholdDb = Math.Clamp(thresholdDb, -90.0, -20.0);
        _silenceTimeoutSeconds = Math.Clamp(timeoutSeconds, 1.0, 300.0);
        _silenceDetectionEnabled = enabled;
    }

    public IReadOnlyList<AudioDeviceDto> GetAvailableAudioDevices()
    {
        var devices = new List<AudioDeviceDto>();

        try
        {
            using var enumerator = new MMDeviceEnumerator();
            foreach (var endpoint in enumerator.EnumerateAudioEndPoints(DataFlow.Render, DeviceState.Active))
            {
                devices.Add(new AudioDeviceDto
                {
                    Id = endpoint.ID,
                    DeviceIdentifier = endpoint.ID,
                    FriendlyName = endpoint.FriendlyName,
                    DeviceRole = AudioDeviceRole.PrimaryOutput,
                    DriverType = AudioDriverType.WasapiShared,
                    Channels = 2,
                    SampleRate = MasterSampleRate,
                    BufferMs = 100,
                    IsAvailable = true,
                    IsActive = _activeOutputDeviceName.Contains(endpoint.FriendlyName, StringComparison.OrdinalIgnoreCase)
                });
            }

            foreach (var rec in enumerator.EnumerateAudioEndPoints(DataFlow.Capture, DeviceState.Active))
            {
                devices.Add(new AudioDeviceDto
                {
                    Id = rec.ID,
                    DeviceIdentifier = rec.ID,
                    FriendlyName = rec.FriendlyName,
                    DeviceRole = AudioDeviceRole.LiveInput,
                    DriverType = AudioDriverType.WasapiShared,
                    Channels = 2,
                    SampleRate = MasterSampleRate,
                    BufferMs = 60,
                    IsAvailable = true
                });
            }
        }
        catch
        {
            // Ignore WASAPI enumeration errors on systems without audio service
        }

        try
        {
            if (AsioOut.isSupported())
            {
                foreach (var asioName in AsioOut.GetDriverNames())
                {
                    devices.Add(new AudioDeviceDto
                    {
                        Id = $"ASIO:{asioName}",
                        DeviceIdentifier = asioName,
                        FriendlyName = $"ASIO: {asioName}",
                        DeviceRole = AudioDeviceRole.PrimaryOutput,
                        DriverType = AudioDriverType.Asio,
                        Channels = 2,
                        SampleRate = MasterSampleRate,
                        BufferMs = 50,
                        IsAvailable = true
                    });
                }
            }
        }
        catch
        {
            // Ignore ASIO enumeration errors
        }

        // Always expose the Virtual Broadcast Clock device for backup/failover & studio monitoring
        devices.Add(new AudioDeviceDto
        {
            Id = "VIRTUAL-CLOCK-01",
            DeviceIdentifier = "VIRTUAL-CLOCK-01",
            FriendlyName = "Krystal Virtual Broadcast Clock (Failover Bus)",
            DeviceRole = AudioDeviceRole.BackupOutput,
            DriverType = AudioDriverType.VirtualBroadcastClock,
            Channels = 2,
            SampleRate = MasterSampleRate,
            BufferMs = 50,
            IsAvailable = true,
            IsActive = _hardwarePlayer == null
        });

        return devices;
    }

    public Task SwitchOutputDeviceAsync(AudioDeviceDto targetDevice, bool isFailover = false, string reason = "Operator switch", CancellationToken cancellationToken = default)
    {
        string previous = _activeOutputDeviceName;
        InitializeOutputDevice(targetDevice, isFailover);

        OutputDeviceStateChanged?.Invoke(this, new AudioDeviceStateChangedEventArgs(
            previous,
            _activeOutputDeviceName,
            isFailover,
            reason));

        return Task.CompletedTask;
    }

    public PrelistenStatusDto GetPrelistenStatus()
    {
        lock (_stateLock)
        {
            long total = _prelistenDeck?.EffectiveDurationMs ?? (_prelistenMedia?.DurationMs ?? 0);
            long elapsed = _prelistenDeck?.ElapsedMs ?? 0;
            long remaining = _prelistenDeck?.RemainingMs ?? 0;
            double progress = total > 0 ? Math.Clamp((double)elapsed * 100.0 / total, 0.0, 100.0) : 0.0;

            return new PrelistenStatusDto
            {
                Status = _prelistenStatus,
                CurrentMedia = _prelistenMedia,
                ElapsedMs = elapsed,
                RemainingMs = remaining,
                TotalDurationMs = total,
                ProgressPercent = progress,
                LeftLevelDb = _prelistenBus.LeftPeakDb,
                RightLevelDb = _prelistenBus.RightPeakDb,
                VolumeDb = _prelistenBus.MasterGainDb,
                MonitorDeviceName = _monitorOutputDeviceName,
                CueInMs = _prelistenMedia?.CueInMs ?? 0,
                CueOutMs = _prelistenMedia?.CueOutMs ?? 0,
                IntroMs = _prelistenMedia?.IntroMs ?? 0,
                OutroMs = _prelistenMedia?.OutroMs ?? 0
            };
        }
    }

    public Task StartPrelistenAsync(MediaItemDto media, long? startAtMs = null, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(media);

        if (string.IsNullOrWhiteSpace(media.FilePath) || !File.Exists(media.FilePath))
            throw new FileNotFoundException($"Prelisten audio file not found: '{media.FilePath}'", media.FilePath);

        var stream = BroadcastAudioDecoder.OpenAudioStream(media.FilePath);
        var cueQueueItem = new QueueItemDto
        {
            Id = $"PFL-{media.Id}",
            MediaId = media.Id,
            MediaNumber = media.MediaNumber,
            Title = media.Title,
            Artist = media.Artist,
            CategoryName = media.CategoryName,
            FilePath = media.FilePath,
            DurationMs = media.DurationMs,
            CustomStartMs = 0, // Allow full file scrubbing in Prelisten/PFL deck
            CustomEndMs = 0,
            TrackGainDb = media.TrackGainDb
        };

        var newPflDeck = new ActiveDeckChannel($"PFL-{Guid.NewGuid():N}", cueQueueItem, stream, MasterSampleRate, MasterChannels);
        if (startAtMs.HasValue && startAtMs.Value > 0)
        {
            newPflDeck.SeekToMs(startAtMs.Value);
        }
        else if (media.CueInMs > 0)
        {
            newPflDeck.SeekToMs(media.CueInMs);
        }

        lock (_stateLock)
        {
            if (_prelistenDeck != null)
            {
                _prelistenMixer.RemoveMixerInput(_prelistenDeck.SampleProvider);
                _prelistenDeck.Dispose();
            }

            _prelistenDeck = newPflDeck;
            _prelistenMedia = media;
            _prelistenMixer.AddMixerInput(newPflDeck.SampleProvider);
            _prelistenStatus = PlaybackStatus.Playing;
        }

        return Task.CompletedTask;
    }

    public Task PausePrelistenAsync(CancellationToken cancellationToken = default)
    {
        lock (_stateLock)
        {
            if (_prelistenDeck != null && _prelistenStatus == PlaybackStatus.Playing)
            {
                _prelistenDeck.IsPaused = true;
                _prelistenStatus = PlaybackStatus.Paused;
            }
        }
        return Task.CompletedTask;
    }

    public Task ResumePrelistenAsync(CancellationToken cancellationToken = default)
    {
        lock (_stateLock)
        {
            if (_prelistenDeck != null && _prelistenStatus == PlaybackStatus.Paused)
            {
                _prelistenDeck.IsPaused = false;
                _prelistenStatus = PlaybackStatus.Playing;
            }
        }
        return Task.CompletedTask;
    }

    public Task StopPrelistenAsync(CancellationToken cancellationToken = default)
    {
        lock (_stateLock)
        {
            if (_prelistenDeck != null)
            {
                _prelistenMixer.RemoveMixerInput(_prelistenDeck.SampleProvider);
                _prelistenDeck.Dispose();
                _prelistenDeck = null;
            }
            _prelistenMixer.RemoveAllMixerInputs();
            _prelistenStatus = PlaybackStatus.Stopped;
        }
        return Task.CompletedTask;
    }

    public Task SeekPrelistenAsync(long positionMs, CancellationToken cancellationToken = default)
    {
        lock (_stateLock)
        {
            _prelistenDeck?.SeekToMs(positionMs);
        }
        return Task.CompletedTask;
    }

    public Task SetPrelistenVolumeAsync(double volumeDb, CancellationToken cancellationToken = default)
    {
        _prelistenBus.MasterGainDb = Math.Clamp(volumeDb, -60.0, 12.0);
        return Task.CompletedTask;
    }

    public Task SwitchMonitorDeviceAsync(AudioDeviceDto monitorDevice, CancellationToken cancellationToken = default)
    {
        InitializePrelistenMonitorDevice(monitorDevice);
        return Task.CompletedTask;
    }

    private async Task RunEngineSupervisorLoopAsync(CancellationToken token)
    {
        const int TickMs = 25;
        int samplesPerTick = (MasterSampleRate * MasterChannels * TickMs) / 1000;
        float[] virtualBuffer = new float[samplesPerTick * 4];
        var sw = Stopwatch.StartNew();
        long lastTickMs = sw.ElapsedMilliseconds;

        while (!token.IsCancellationRequested)
        {
            try
            {
                await Task.Delay(TickMs, token);
            }
            catch (OperationCanceledException)
            {
                break;
            }

            long nowMs = sw.ElapsedMilliseconds;
            long deltaMs = Math.Max(1, nowMs - lastTickMs);
            lastTickMs = nowMs;

            // Detect stalled WASAPI endpoint (e.g., headset plugged/unplugged or Multistreaming toggled)
            // where PlaybackState still reports Playing but Windows stopped pulling audio buffers.
            if (_hardwarePlayer != null &&
                _hardwarePlayer.PlaybackState == PlaybackState.Playing &&
                (DateTime.UtcNow - _masterBus.LastReadUtc).TotalMilliseconds > 1800)
            {
                InitializeOutputDevice(null, isFailover: false);
                InitializePrelistenMonitorDevice(null);
            }

            // If running without a physical hardware pull thread (or if hardware player stopped/faulted),
            // pull samples deterministically from _masterBus at exact wall-clock rate (multiplied by SimulationSpeedFactor).
            if (_hardwarePlayer == null || _hardwarePlayer.PlaybackState != PlaybackState.Playing)
            {
                if (_hardwarePlayer != null && _hardwarePlayer.PlaybackState != PlaybackState.Playing)
                {
                    // Hardware output device faulted or disconnected! Failover to backup output device immediately.
                    var fallback = _backupDevice ?? new AudioDeviceDto
                    {
                        DeviceIdentifier = "VIRTUAL-CLOCK-01",
                        FriendlyName = "Backup Virtual Broadcast Bus",
                        DriverType = AudioDriverType.VirtualBroadcastClock
                    };
                    await SwitchOutputDeviceAsync(fallback, isFailover: true, reason: "Primary audio output device disconnected or stopped unexpectedly.");
                }

                int framesToPull = (int)((MasterSampleRate * deltaMs * SimulationSpeedFactor) / 1000.0);
                int floatsToPull = Math.Clamp(framesToPull * MasterChannels, MasterChannels, virtualBuffer.Length);
                _masterBus.Read(virtualBuffer, 0, floatsToPull);
            }

            if (_prelistenHardwarePlayer == null || _prelistenHardwarePlayer.PlaybackState != PlaybackState.Playing)
            {
                int framesToPull = (int)((MasterSampleRate * deltaMs * SimulationSpeedFactor) / 1000.0);
                int floatsToPull = Math.Clamp(framesToPull * MasterChannels, MasterChannels, virtualBuffer.Length);
                _prelistenBus.Read(virtualBuffer, 0, floatsToPull);
            }

            ActiveDeckChannel? completedDeck = null;
            List<ActiveDeckChannel>? completedFadingDecks = null;
            AudioPositionChangedEventArgs? positionArgs = null;
            AudioCrossfadeTriggerEventArgs? crossfadeArgs = null;

            lock (_stateLock)
            {
                for (int i = _fadingDecks.Count - 1; i >= 0; i--)
                {
                    var fd = _fadingDecks[i];
                    if (fd.IsFinished)
                    {
                        _masterMixer.RemoveMixerInput(fd.SampleProvider);
                        _fadingDecks.RemoveAt(i);
                        (completedFadingDecks ??= new List<ActiveDeckChannel>()).Add(fd);
                    }
                }

                // When outgoing Voice Track completes, release bed ducking on any Post-Cut track smoothly
                if (completedFadingDecks != null &&
                    _activeDeck != null &&
                    !_activeDeck.Item.IsVoiceTrack &&
                    !IsLiveInputEnabled &&
                    !_fadingDecks.Any(fd => fd.Item.IsVoiceTrack))
                {
                    _activeDeck.SetDuckGainDb(0.0);
                }

                if (_fadingDecks.Count == 0 && _activeDeck != null && Status == PlaybackStatus.Crossfading)
                {
                    Status = PlaybackStatus.Playing;
                }

                if (_prelistenDeck != null && _prelistenDeck.IsFinished)
                {
                    _prelistenMixer.RemoveMixerInput(_prelistenDeck.SampleProvider);
                    _prelistenDeck.Dispose();
                    _prelistenDeck = null;
                    _prelistenStatus = PlaybackStatus.Stopped;
                }

                if (_activeDeck != null)
                {
                    if (_activeDeck.IsFinished)
                    {
                        _masterMixer.RemoveMixerInput(_activeDeck.SampleProvider);
                        completedDeck = _activeDeck;
                        _activeDeck = null;
                        Status = PlaybackStatus.Stopped;
                    }
                    else
                    {
                        positionArgs = new AudioPositionChangedEventArgs(
                            _activeDeck.PlaybackEventId,
                            _activeDeck.ElapsedMs,
                            _activeDeck.RemainingMs,
                            _activeDeck.EffectiveDurationMs,
                            _masterBus.LeftPeakDb,
                            _masterBus.RightPeakDb);

                        int overlapOverride = _upcomingTransitionOverlapLeadMs;
                        int cfMs = overlapOverride > 0
                            ? overlapOverride
                            : (_activeDeck.Item.CrossfadeMs > 0 ? _activeDeck.Item.CrossfadeMs : DefaultCrossfadeMs);
                        long eomRemainingMs = Math.Max(0, (_activeDeck.EomPositionMs - _activeDeck.Item.CustomStartMs) - _activeDeck.ElapsedMs);
                        bool hitExplicitEom = _activeDeck.Item.EomMs > 0 && eomRemainingMs <= 25;
                        bool hitCrossfadeWindow = cfMs > 0 &&
                            _activeDeck.RemainingMs <= cfMs &&
                            ((overlapOverride > 0 || _activeDeck.Item.IsVoiceTrack)
                                ? _activeDeck.ElapsedMs >= 150
                                : _activeDeck.EffectiveDurationMs > cfMs * 2);
                        if (!_activeDeck.CrossfadeEventRaised &&
                            (hitExplicitEom || hitCrossfadeWindow) &&
                            (Status == PlaybackStatus.Playing || (Status == PlaybackStatus.Crossfading && _activeDeck.Item.IsVoiceTrack)))
                        {
                            _activeDeck.CrossfadeEventRaised = true;
                            crossfadeArgs = new AudioCrossfadeTriggerEventArgs(
                                _activeDeck.PlaybackEventId,
                                _activeDeck.Item,
                                _activeDeck.RemainingMs);
                        }
                    }
                }
            }

            // Cleanup finished carts
            bool anyCartFinished = false;
            foreach (var kvp in _activeCarts.ToArray())
            {
                if (kvp.Value.IsFinished)
                {
                    if (_activeCarts.TryRemove(kvp.Key, out var cart))
                    {
                        _masterMixer.RemoveMixerInput(cart.SampleProvider);
                        cart.Dispose();
                        anyCartFinished = true;
                    }
                }
            }

            // Even when the main deck is stopped, keep emitting live telemetry while any Cartwall pad,
            // PFL cue deck, or Live Input is active (or on the tick a cart finishes) so UI countdowns & VU meters stay live.
            if (positionArgs == null &&
                (!_activeCarts.IsEmpty || anyCartFinished || _prelistenStatus == PlaybackStatus.Playing || IsLiveInputEnabled))
            {
                positionArgs = new AudioPositionChangedEventArgs(
                    string.Empty,
                    0,
                    0,
                    0,
                    _masterBus.LeftPeakDb,
                    _masterBus.RightPeakDb);
            }

            if (completedFadingDecks != null)
            {
                foreach (var fd in completedFadingDecks)
                    FinalizeDeck(fd, PlaybackRecordStatus.Completed);
            }

            if (completedDeck != null)
            {
                FinalizeDeck(completedDeck, PlaybackRecordStatus.Completed);
            }

            if (positionArgs != null)
            {
                PositionChanged?.Invoke(this, positionArgs);
            }

            if (crossfadeArgs != null)
            {
                CrossfadePointReached?.Invoke(this, crossfadeArgs);
            }

            EvaluateSilenceDetection();
        }
    }

    private void EvaluateSilenceDetection()
    {
        if (!_silenceDetectionEnabled) return;

        // Do not raise false silence alarms when Live Input presenter is active or when intentionally paused
        if (IsLiveInputEnabled || Status == PlaybackStatus.Paused || Status == PlaybackStatus.Stopped)
        {
            if (_isInSilenceAlertState)
            {
                _isInSilenceAlertState = false;
                _silenceBeganAtUtc = null;
                SilenceResolved?.Invoke(this, EventArgs.Empty);
            }
            return;
        }

        double maxPeakDb = Math.Max(_masterBus.LeftPeakDb, _masterBus.RightPeakDb);
        if (maxPeakDb < _silenceThresholdDb)
        {
            _silenceBeganAtUtc ??= DateTime.UtcNow;
            double elapsedSilenceSec = (DateTime.UtcNow - _silenceBeganAtUtc.Value).TotalSeconds * SimulationSpeedFactor;
            if (elapsedSilenceSec >= _silenceTimeoutSeconds && !_isInSilenceAlertState)
            {
                _isInSilenceAlertState = true;
                SilenceDetected?.Invoke(this, new SilenceDetectedEventArgs(
                    _silenceBeganAtUtc.Value,
                    elapsedSilenceSec,
                    maxPeakDb,
                    _silenceThresholdDb));
            }
        }
        else
        {
            _silenceBeganAtUtc = null;
            if (_isInSilenceAlertState)
            {
                _isInSilenceAlertState = false;
                SilenceResolved?.Invoke(this, EventArgs.Empty);
            }
        }
    }

    private void FinalizeDeck(ActiveDeckChannel deck, PlaybackRecordStatus status)
    {
        try
        {
            DateTime endedAtUtc = DateTime.UtcNow;
            long playedMs = Math.Max(deck.ElapsedMs, (long)((endedAtUtc - deck.StartedAtUtc).TotalMilliseconds * SimulationSpeedFactor));
            playedMs = Math.Min(playedMs, deck.EffectiveDurationMs);

            PlaybackCompleted?.Invoke(this, new AudioPlaybackCompletedEventArgs(
                deck.PlaybackEventId,
                deck.Item,
                deck.StartedAtUtc,
                endedAtUtc,
                playedMs,
                status,
                _activeOutputDeviceName));
        }
        finally
        {
            deck.Dispose();
        }
    }

    public async ValueTask DisposeAsync()
    {
        Dispose();
        if (_engineLoopTask != null)
        {
            try { await _engineLoopTask; } catch { }
        }
    }

    public void Dispose()
    {
        _engineLoopCts?.Cancel();
        _hardwarePlayer?.Stop();
        _hardwarePlayer?.Dispose();
        _prelistenHardwarePlayer?.Stop();
        _prelistenHardwarePlayer?.Dispose();
        _liveInputDevice?.StopRecording();
        _liveInputDevice?.Dispose();
        _activeDeck?.Dispose();
        foreach (var fd in _fadingDecks) fd.Dispose();
        _fadingDecks.Clear();
        _preCuedDeck?.Dispose();
        _preCuedDeck = null;
        _prelistenDeck?.Dispose();
        foreach (var cart in _activeCarts.Values) cart.Dispose();
        _activeCarts.Clear();
        _engineLoopCts?.Dispose();
        _engineLoopCts = null;
    }
}

