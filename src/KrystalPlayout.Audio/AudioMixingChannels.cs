using NAudio.Wave;
using NAudio.Wave.SampleProviders;
using KrystalPlayout.Shared;

namespace KrystalPlayout.Audio;

internal sealed class ActiveDeckChannel : IDisposable
{
    private readonly object _streamLock = new();
    private readonly WaveStream _sourceStream;
    private readonly DeckGainAndEnvelopeSampleProvider _envelopeProvider;
    private readonly long _startOffsetMs;
    private readonly long _endPositionMs;

    public string PlaybackEventId { get; }
    public QueueItemDto Item { get; }
    public DateTime StartedAtUtc { get; private set; }
    public ISampleProvider SampleProvider => _envelopeProvider;
    public long EomPositionMs { get; }
    public bool CrossfadeEventRaised { get; set; }

    public bool IsPaused
    {
        get => _envelopeProvider.IsPaused;
        set => _envelopeProvider.IsPaused = value;
    }

    public bool IsFinished => _envelopeProvider.IsFinished || CurrentStreamMs >= _endPositionMs;

    private long CurrentStreamMs
    {
        get
        {
            lock (_streamLock)
            {
                try { return (long)_sourceStream.CurrentTime.TotalMilliseconds; }
                catch { return _endPositionMs; }
            }
        }
    }

    public long ElapsedMs => Math.Max(0, CurrentStreamMs - _startOffsetMs);
    public long EffectiveDurationMs => Math.Max(1, _endPositionMs - _startOffsetMs);
    public long RemainingMs => Math.Max(0, _endPositionMs - CurrentStreamMs);

    public ActiveDeckChannel(
        string playbackEventId,
        QueueItemDto item,
        WaveStream sourceStream,
        int targetSampleRate,
        int targetChannels)
    {
        PlaybackEventId = playbackEventId;
        Item = item;
        StartedAtUtc = DateTime.UtcNow;
        _sourceStream = sourceStream;

        long totalStreamMs = (long)Math.Max(1, sourceStream.TotalTime.TotalMilliseconds);
        _startOffsetMs = Math.Clamp(item.CustomStartMs, 0, Math.Max(0, totalStreamMs - 50));
        _endPositionMs = item.CustomEndMs > _startOffsetMs && item.CustomEndMs <= totalStreamMs
            ? item.CustomEndMs
            : totalStreamMs;
        EomPositionMs = item.EomMs > _startOffsetMs && item.EomMs <= _endPositionMs
            ? item.EomMs
            : _endPositionMs;

        if (_startOffsetMs > 0)
        {
            _sourceStream.CurrentTime = TimeSpan.FromMilliseconds(_startOffsetMs);
        }

        ISampleProvider pipeline = _sourceStream.ToSampleProvider();
        pipeline = NormalizeFormat(pipeline, targetSampleRate, targetChannels);

        float linearGain = (float)Math.Pow(10.0, item.TrackGainDb / 20.0);
        _envelopeProvider = new DeckGainAndEnvelopeSampleProvider(pipeline, linearGain, () => CurrentStreamMs >= _endPositionMs);
        if (item.FadeInMs > 0)
        {
            _envelopeProvider.BeginFadeIn(item.FadeInMs);
        }
    }

    public void MarkStartedNow(DateTime utcNow) => StartedAtUtc = utcNow;
    public void BeginFadeIn(int durationMs) => _envelopeProvider.BeginFadeIn(durationMs);
    public void BeginFadeOut(int durationMs) => _envelopeProvider.BeginFadeOut(durationMs);
    public void SetDuckGainDb(double duckDb) => _envelopeProvider.SetDuckGainDb(duckDb);

    public void SeekToMs(long positionMs)
    {
        long target = Math.Clamp(_startOffsetMs + positionMs, _startOffsetMs, _endPositionMs);
        lock (_streamLock)
        {
            _sourceStream.CurrentTime = TimeSpan.FromMilliseconds(target);
        }
    }

    internal static ISampleProvider NormalizeFormat(ISampleProvider input, int targetSampleRate, int targetChannels)
    {
        ISampleProvider current = input;
        if (current.WaveFormat.Channels == 1 && targetChannels == 2)
        {
            current = new MonoToStereoSampleProvider(current);
        }
        else if (current.WaveFormat.Channels > 2 && targetChannels == 2)
        {
            var multi = new MultiplexingSampleProvider(new[] { current }, 2);
            multi.ConnectInputToOutput(0, 0);
            multi.ConnectInputToOutput(1, 1);
            current = multi;
        }

        if (current.WaveFormat.SampleRate != targetSampleRate)
        {
            current = new WdlResamplingSampleProvider(current, targetSampleRate);
        }

        return current;
    }

    public void ForceStop()
    {
        _envelopeProvider.ForceStop();
    }

    public void Dispose()
    {
        _envelopeProvider.ForceStop();
        _sourceStream.Dispose();
    }
}

internal sealed class ActiveCartChannel : IDisposable
{
    private readonly WaveStream _sourceStream;
    private readonly DeckGainAndEnvelopeSampleProvider _envelopeProvider;
    private readonly CartWallItemDto _cart;

    public ISampleProvider SampleProvider => _envelopeProvider;
    public bool IsFinished => _envelopeProvider.IsFinished;
    public bool IsFading { get; private set; }
    public string CartId => _cart.Id;
    public string Label => string.IsNullOrWhiteSpace(_cart.Label) ? _cart.MediaTitle : _cart.Label;
    public string ShortcutKey => _cart.ShortcutKey;
    public string OutputRoute => string.IsNullOrWhiteSpace(_cart.OutputRoute) ? "Main Program" : _cart.OutputRoute;
    public long TotalDurationMs => (long)_sourceStream.TotalTime.TotalMilliseconds;
    public long ElapsedMs => Math.Clamp((long)_sourceStream.CurrentTime.TotalMilliseconds, 0, Math.Max(0, TotalDurationMs));
    public long RemainingMs => Math.Max(0, TotalDurationMs - ElapsedMs);

    public void StartFadeOut(int fadeOutMs)
    {
        IsFading = true;
        _envelopeProvider.BeginFadeOut(Math.Max(50, fadeOutMs));
    }

    public ActiveCartChannel(CartWallItemDto cart, WaveStream sourceStream, int targetSampleRate, int targetChannels)
    {
        _cart = cart;
        _sourceStream = sourceStream;
        ISampleProvider pipeline = _sourceStream.ToSampleProvider();
        pipeline = ActiveDeckChannel.NormalizeFormat(pipeline, targetSampleRate, targetChannels);

        float linearGain = (float)Math.Pow(10.0, cart.VolumeDb / 20.0);
        _envelopeProvider = new DeckGainAndEnvelopeSampleProvider(
            pipeline,
            linearGain,
            () => false,
            loopStream: cart.PlaybackBehavior == CartPlaybackBehavior.LoopUntilStopped ? _sourceStream : null);
    }

    public void ForceStop()
    {
        _envelopeProvider.ForceStop();
    }

    public void Dispose()
    {
        _envelopeProvider.ForceStop();
        _sourceStream.Dispose();
    }
}

internal sealed class DeckGainAndEnvelopeSampleProvider : ISampleProvider
{
    private readonly ISampleProvider _source;
    private readonly float _baseGain;
    private readonly Func<bool> _hasReachedEndBoundary;
    private readonly WaveStream? _loopStream;

    private readonly object _fadeLock = new();
    private volatile float _targetDuckMultiplier = 1.0f;
    private float _currentDuckMultiplier = 1.0f;
    private readonly float _duckSlewCoeff;
    private int _fadeTotalSamples;
    private int _fadeCurrentSample;
    private float _fadeStartMultiplier = 1.0f;
    private float _fadeEndMultiplier = 1.0f;
    private bool _isFadingOutToComplete;

    private volatile bool _isFinished;
    public WaveFormat WaveFormat => _source.WaveFormat;
    public bool IsPaused { get; set; }
    public bool IsFinished
    {
        get => _isFinished;
        private set => _isFinished = value;
    }

    public void ForceStop()
    {
        _isFinished = true;
    }

    public DeckGainAndEnvelopeSampleProvider(
        ISampleProvider source,
        float baseGain,
        Func<bool> hasReachedEndBoundary,
        WaveStream? loopStream = null)
    {
        _source = source;
        _baseGain = baseGain;
        _hasReachedEndBoundary = hasReachedEndBoundary;
        _loopStream = loopStream;
        // ~120 ms smooth duck slew per interleaved sample so Voice Track / Live Mic ducking never clicks
        int totalRate = Math.Max(8000, source.WaveFormat.SampleRate * Math.Max(1, source.WaveFormat.Channels));
        _duckSlewCoeff = 1.0f - MathF.Exp(-1.0f / (totalRate * 0.120f));
    }

    public void SetDuckGainDb(double duckDb)
    {
        _targetDuckMultiplier = (float)Math.Pow(10.0, Math.Clamp(duckDb, -40.0, 0.0) / 20.0);
    }

    public void BeginFadeIn(int durationMs)
    {
        lock (_fadeLock)
        {
            _fadeTotalSamples = Math.Max(1, (WaveFormat.SampleRate * WaveFormat.Channels * durationMs) / 1000);
            _fadeCurrentSample = 0;
            _fadeStartMultiplier = 0.0f;
            _fadeEndMultiplier = 1.0f;
            _isFadingOutToComplete = false;
        }
    }

    public void BeginFadeOut(int durationMs)
    {
        lock (_fadeLock)
        {
            _fadeTotalSamples = Math.Max(1, (WaveFormat.SampleRate * WaveFormat.Channels * durationMs) / 1000);
            _fadeCurrentSample = 0;
            _fadeStartMultiplier = 1.0f;
            _fadeEndMultiplier = 0.0f;
            _isFadingOutToComplete = true;
        }
    }

    public int Read(float[] buffer, int offset, int count)
    {
        if (IsFinished)
        {
            Array.Clear(buffer, offset, count);
            return 0;
        }

        if (IsPaused)
        {
            Array.Clear(buffer, offset, count);
            return count;
        }

        if (_hasReachedEndBoundary())
        {
            IsFinished = true;
            Array.Clear(buffer, offset, count);
            return 0;
        }

        int read = _source.Read(buffer, offset, count);
        if (read == 0 && _loopStream != null)
        {
            _loopStream.Position = 0;
            read = _source.Read(buffer, offset, count);
        }

        if (read == 0)
        {
            IsFinished = true;
            return 0;
        }

        int fadeTotal;
        int fadeCurrent;
        float fadeStart;
        float fadeEnd;
        bool fadeOutComplete;
        lock (_fadeLock)
        {
            fadeTotal = _fadeTotalSamples;
            fadeCurrent = _fadeCurrentSample;
            fadeStart = _fadeStartMultiplier;
            fadeEnd = _fadeEndMultiplier;
            fadeOutComplete = _isFadingOutToComplete;
        }

        for (int i = 0; i < read; i++)
        {
            float env = 1.0f;
            if (fadeTotal > 0)
            {
                if (fadeCurrent < fadeTotal)
                {
                    float t = (float)fadeCurrent / fadeTotal;
                    env = fadeStart + (fadeEnd - fadeStart) * t;
                    fadeCurrent++;
                }
                else
                {
                    env = fadeEnd;
                    if (fadeOutComplete)
                    {
                        IsFinished = true;
                    }
                }
            }

            float targetDuck = _targetDuckMultiplier;
            _currentDuckMultiplier += (targetDuck - _currentDuckMultiplier) * _duckSlewCoeff;
            buffer[offset + i] = Math.Clamp(buffer[offset + i] * _baseGain * _currentDuckMultiplier * env, -1.0f, 1.0f);
        }

        if (fadeTotal > 0)
        {
            lock (_fadeLock)
            {
                // Only advance if a new fade hasn't reset _fadeCurrentSample concurrently
                if (_fadeTotalSamples == fadeTotal && _isFadingOutToComplete == fadeOutComplete)
                {
                    _fadeCurrentSample = fadeCurrent;
                }
            }
        }

        return read;
    }
}

internal sealed class MasterMeterAndGainSampleProvider : ISampleProvider
{
    private readonly ISampleProvider _source;
    private float _masterLinearGain = 1.0f;
    private double _masterGainDb;
    private float _duckingLinearGain = 1.0f;
    private double _duckingDb;
    private float _limiterCeilingLinear = 0.89125f; // -1.0 dBTP broadcast ceiling
    private double _limiterCeilingDb = -1.0;
    private float _limiterGain = 1.0f;

    public WaveFormat WaveFormat => _source.WaveFormat;
    public bool IsLimiterEnabled { get; set; } = true;

    public double LimiterCeilingDb
    {
        get => _limiterCeilingDb;
        set
        {
            _limiterCeilingDb = Math.Clamp(value, -12.0, -0.1);
            _limiterCeilingLinear = (float)Math.Pow(10.0, _limiterCeilingDb / 20.0);
        }
    }

    public double MasterGainDb
    {
        get => _masterGainDb;
        set
        {
            _masterGainDb = value;
            _masterLinearGain = (float)Math.Pow(10.0, value / 20.0);
        }
    }

    public double DuckingDb
    {
        get => _duckingDb;
        set
        {
            _duckingDb = value;
            _duckingLinearGain = (float)Math.Pow(10.0, value / 20.0);
        }
    }

    public double LeftPeakDb { get; private set; } = -96.0;
    public double RightPeakDb { get; private set; } = -96.0;
    public DateTime LastReadUtc { get; private set; } = DateTime.UtcNow;

    public MasterMeterAndGainSampleProvider(ISampleProvider source)
    {
        _source = source;
    }

    public int Read(float[] buffer, int offset, int count)
    {
        LastReadUtc = DateTime.UtcNow;
        int read = _source.Read(buffer, offset, count);
        if (read <= 0)
        {
            LeftPeakDb = -96.0;
            RightPeakDb = -96.0;
            return read;
        }

        float maxLeft = 0f;
        float maxRight = 0f;
        float gain = _masterLinearGain * _duckingLinearGain;
        bool limit = IsLimiterEnabled;
        float ceiling = _limiterCeilingLinear;
        float releaseCoeff = 1.0f - MathF.Exp(-1.0f / (Math.Max(8000, WaveFormat.SampleRate) * 0.060f)); // 60ms smooth broadcast release

        for (int i = 0; i < read; i += 2)
        {
            float l = buffer[offset + i] * gain;
            float r = (i + 1 < read) ? buffer[offset + i + 1] * gain : l;

            if (limit)
            {
                float framePeak = MathF.Max(MathF.Abs(l), MathF.Abs(r));
                float desiredGain = framePeak > ceiling ? (ceiling / framePeak) : 1.0f;
                // Instant attack, smooth broadcast release to eliminate pumping and hard clipping
                if (desiredGain < _limiterGain)
                    _limiterGain = desiredGain;
                else
                    _limiterGain += (desiredGain - _limiterGain) * releaseCoeff;

                l = Math.Clamp(l * _limiterGain, -ceiling, ceiling);
                r = Math.Clamp(r * _limiterGain, -ceiling, ceiling);
            }
            else
            {
                l = Math.Clamp(l, -1.0f, 1.0f);
                r = Math.Clamp(r, -1.0f, 1.0f);
            }

            buffer[offset + i] = l;
            float absL = MathF.Abs(l);
            if (absL > maxLeft) maxLeft = absL;

            if (i + 1 < read)
            {
                buffer[offset + i + 1] = r;
                float absR = MathF.Abs(r);
                if (absR > maxRight) maxRight = absR;
            }
        }

        LeftPeakDb = maxLeft > 0.000015f ? Math.Max(-96.0, 20.0 * Math.Log10(maxLeft)) : -96.0;
        RightPeakDb = maxRight > 0.000015f ? Math.Max(-96.0, 20.0 * Math.Log10(maxRight)) : -96.0;

        return read;
    }
}

