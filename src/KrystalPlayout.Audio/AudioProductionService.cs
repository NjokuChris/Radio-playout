using NAudio.Wave;
using KrystalPlayout.Core;
using KrystalPlayout.Shared;

namespace KrystalPlayout.Audio;

/// <summary>
/// Dedicated studio audio production service for the Audio Editor Widget:
/// - Real Windows audio capture via NAudio WaveInEvent (Record Now, Armed Record with dBFS threshold, Chase On/Off)
/// - Real Left/Right peak dBFS input metering & clipping detection
/// - Two-pass peak audio normalization to safe staging WAV files (preserving originals)
/// - Real sample-level automatic Cue In & EOM detection
/// Isolated completely from main broadcast playout so recording/processing never interrupts On-Air audio.
/// </summary>
public sealed class AudioProductionService : IAudioProductionService
{
    private readonly object _lock = new();
    private readonly string _stagingDir;
    private WaveInEvent? _waveIn;
    private WaveFileWriter? _writer;
    private FileStream? _sharedFileStream;

    private bool _isArmed;
    private bool _isRecording;
    private bool _chaseEnabled;
    private double _armedThresholdDb = -30.0;
    private long _bytesRecorded;
    private int _bytesPerSecond = 44100 * 2 * 2;
    private double _leftPeakDb = -96.0;
    private double _rightPeakDb = -96.0;
    private bool _isClipping;
    private string _stagingFilePath = string.Empty;
    private string _inputDeviceName = string.Empty;
    private string? _lastError;

    public AudioProductionService(string? stagingRootDir = null)
    {
        _stagingDir = stagingRootDir ?? Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData),
            "KrystalTechnologies", "KrystalPlayout", "Staging");
        Directory.CreateDirectory(_stagingDir);
    }

    public IReadOnlyList<AudioInputDeviceDto> GetInputDevices()
    {
        var list = new List<AudioInputDeviceDto>();
        try
        {
            int count = WaveInEvent.DeviceCount;
            for (int i = 0; i < count; i++)
            {
                var caps = WaveInEvent.GetCapabilities(i);
                list.Add(new AudioInputDeviceDto
                {
                    DeviceIndex = i,
                    Name = caps.ProductName,
                    Channels = Math.Clamp(caps.Channels, 1, 2)
                });
            }
        }
        catch { }
        return list;
    }

    public RecorderStatusDto GetStatus()
    {
        lock (_lock)
        {
            long durMs = _bytesPerSecond > 0 ? (_bytesRecorded * 1000L) / _bytesPerSecond : 0;
            return new RecorderStatusDto
            {
                IsArmed = _isArmed,
                IsRecording = _isRecording,
                ChaseEnabled = _chaseEnabled,
                ArmedThresholdDb = _armedThresholdDb,
                RecordedDurationMs = durMs,
                LeftPeakDb = _leftPeakDb,
                RightPeakDb = _rightPeakDb,
                IsClipping = _isClipping,
                StagingFilePath = _stagingFilePath,
                InputDeviceName = _inputDeviceName,
                ErrorMessage = _lastError
            };
        }
    }

    public RecorderStatusDto SetChaseMode(bool enabled)
    {
        lock (_lock)
        {
            _chaseEnabled = enabled;
        }
        return GetStatus();
    }

    public RecorderStatusDto StartCapture(int deviceIndex, bool armedOnly, double armedThresholdDb = -30.0, bool chaseEnabled = false)
    {
        lock (_lock)
        {
            StopInternal();
            _lastError = null;
            _chaseEnabled = chaseEnabled;
            _armedThresholdDb = Math.Clamp(armedThresholdDb, -60.0, -3.0);

            int count = WaveInEvent.DeviceCount;
            if (count == 0)
            {
                _lastError = "No recording input device detected on this workstation.";
                return GetStatus();
            }

            int idx = Math.Clamp(deviceIndex, 0, count - 1);
            var caps = WaveInEvent.GetCapabilities(idx);
            _inputDeviceName = caps.ProductName;
            int channels = Math.Clamp(caps.Channels, 1, 2);
            var format = new WaveFormat(44100, 16, channels);
            _bytesPerSecond = format.AverageBytesPerSecond;
            _bytesRecorded = 0;

            _stagingFilePath = Path.Combine(_stagingDir, $"rec_{DateTime.UtcNow:yyyyMMdd_HHmmss}_{Guid.NewGuid().ToString("N")[..6]}.wav");

            try
            {
                if (!armedOnly)
                {
                    OpenStagingWriter(format);
                }

                _waveIn = new WaveInEvent
                {
                    DeviceNumber = idx,
                    WaveFormat = format,
                    BufferMilliseconds = 50
                };
                _waveIn.DataAvailable += OnWaveInDataAvailable;
                _waveIn.RecordingStopped += OnWaveInStopped;

                _isArmed = armedOnly;
                _isRecording = !armedOnly;
                _waveIn.StartRecording();
            }
            catch (Exception ex)
            {
                _lastError = $"Failed to start recording input '{_inputDeviceName}': {ex.Message}";
                StopInternal();
            }

            return GetStatus();
        }
    }

    private void OpenStagingWriter(WaveFormat format)
    {
        // FileShare.Read allows safe Chase On inspection while writer appends samples
        _sharedFileStream = new FileStream(_stagingFilePath, FileMode.Create, FileAccess.Write, FileShare.Read);
        _writer = new WaveFileWriter(_sharedFileStream, format);
    }

    private void OnWaveInDataAvailable(object? sender, WaveInEventArgs e)
    {
        lock (_lock)
        {
            if (_waveIn == null) return;
            int channels = _waveIn.WaveFormat.Channels;
            double maxL = 0.0, maxR = 0.0;
            for (int i = 0; i + 1 < e.BytesRecorded; i += 2 * channels)
            {
                short sL = BitConverter.ToInt16(e.Buffer, i);
                double absL = Math.Abs(sL) / 32768.0;
                if (absL > maxL) maxL = absL;

                if (channels > 1 && i + 3 < e.BytesRecorded)
                {
                    short sR = BitConverter.ToInt16(e.Buffer, i + 2);
                    double absR = Math.Abs(sR) / 32768.0;
                    if (absR > maxR) maxR = absR;
                }
                else
                {
                    maxR = maxL;
                }
            }

            _leftPeakDb = maxL > 0.000015 ? Math.Max(-96.0, 20.0 * Math.Log10(maxL)) : -96.0;
            _rightPeakDb = maxR > 0.000015 ? Math.Max(-96.0, 20.0 * Math.Log10(maxR)) : -96.0;
            _isClipping = _leftPeakDb >= -0.5 || _rightPeakDb >= -0.5;

            // Armed Record threshold trigger
            if (_isArmed && !_isRecording && Math.Max(_leftPeakDb, _rightPeakDb) >= _armedThresholdDb)
            {
                try
                {
                    OpenStagingWriter(_waveIn.WaveFormat);
                    _isArmed = false;
                    _isRecording = true;
                }
                catch (Exception ex)
                {
                    _lastError = $"Armed trigger failed to open staging file: {ex.Message}";
                    StopInternal();
                    return;
                }
            }

            if (_isRecording && _writer != null)
            {
                try
                {
                    _writer.Write(e.Buffer, 0, e.BytesRecorded);
                    _bytesRecorded += e.BytesRecorded;
                    if (_chaseEnabled) _writer.Flush();
                }
                catch (Exception ex)
                {
                    _lastError = $"Recording write error: {ex.Message}";
                    StopInternal();
                }
            }
        }
    }

    private void OnWaveInStopped(object? sender, StoppedEventArgs e)
    {
        if (e.Exception != null)
        {
            lock (_lock)
            {
                _lastError = $"Input device disconnected or stopped: {e.Exception.Message}";
                StopInternal();
            }
        }
    }

    public RecorderStatusDto StopCapture()
    {
        WaveInEvent? waveInToStop;
        WaveFileWriter? writerToDispose;
        FileStream? streamToDispose;
        RecorderStatusDto status;

        lock (_lock)
        {
            (waveInToStop, writerToDispose, streamToDispose) = DetachCaptureResourcesUnderLock();
            status = GetStatus();
        }

        // Stop/dispose WaveInEvent OUTSIDE _lock to prevent NAudio DataAvailable/RecordingStopped callback deadlock
        DisposeDetachedCaptureResources(waveInToStop, writerToDispose, streamToDispose);
        return status;
    }

    private void StopInternal()
    {
        var (waveIn, writer, stream) = DetachCaptureResourcesUnderLock();
        // When invoked from an internal error path already holding _lock, dispose asynchronously off-lock
        _ = Task.Run(() => DisposeDetachedCaptureResources(waveIn, writer, stream));
    }

    private (WaveInEvent? WaveIn, WaveFileWriter? Writer, FileStream? Stream) DetachCaptureResourcesUnderLock()
    {
        _isArmed = false;
        _isRecording = false;
        _leftPeakDb = -96.0;
        _rightPeakDb = -96.0;
        _isClipping = false;

        var waveIn = _waveIn;
        _waveIn = null;
        var writer = _writer;
        _writer = null;
        var stream = _sharedFileStream;
        _sharedFileStream = null;

        if (waveIn != null)
        {
            try { waveIn.DataAvailable -= OnWaveInDataAvailable; } catch { }
            try { waveIn.RecordingStopped -= OnWaveInStopped; } catch { }
        }

        return (waveIn, writer, stream);
    }

    private static void DisposeDetachedCaptureResources(WaveInEvent? waveIn, WaveFileWriter? writer, FileStream? stream)
    {
        if (waveIn != null)
        {
            try { waveIn.StopRecording(); } catch { }
            try { waveIn.Dispose(); } catch { }
        }
        if (writer != null)
        {
            try { writer.Flush(); writer.Dispose(); } catch { }
        }
        if (stream != null)
        {
            try { stream.Dispose(); } catch { }
        }
    }

    /// <summary>
    /// Two-pass true-peak normalization into a safe staging WAV file (original source file is never overwritten).
    /// </summary>
    public NormalizeAudioResultDto NormalizeAudioFile(string sourceFilePath, double targetPeakDb = -1.0)
    {
        if (string.IsNullOrWhiteSpace(sourceFilePath) || !File.Exists(sourceFilePath))
            return new NormalizeAudioResultDto { Ok = false, Message = "Source audio file does not exist or is inaccessible." };

        targetPeakDb = Math.Clamp(targetPeakDb, -24.0, -0.1);
        try
        {
            // Pass 1: Measure actual peak amplitude
            float maxAbs = 0f;
            long durationMs;
            WaveFormat waveFormat;
            using (var reader = new AudioFileReader(sourceFilePath))
            {
                waveFormat = reader.WaveFormat;
                durationMs = (long)reader.TotalTime.TotalMilliseconds;
                float[] buf = new float[16384];
                int read;
                while ((read = reader.Read(buf, 0, buf.Length)) > 0)
                {
                    for (int i = 0; i < read; i++)
                    {
                        float a = Math.Abs(buf[i]);
                        if (a > maxAbs) maxAbs = a;
                    }
                }
            }

            if (maxAbs < 0.00001f)
                return new NormalizeAudioResultDto { Ok = false, Message = "Cannot normalize silent audio (peak below -100 dBFS)." };

            double origPeakDb = 20.0 * Math.Log10(maxAbs);
            float targetLinear = (float)Math.Pow(10.0, targetPeakDb / 20.0);
            float gainLinear = targetLinear / maxAbs;
            double appliedGainDb = 20.0 * Math.Log10(gainLinear);

            // Pass 2: Render normalized audio to safe staging WAV with hard ceiling protection
            string outPath = Path.Combine(_stagingDir, $"norm_{DateTime.UtcNow:yyyyMMdd_HHmmss}_{Guid.NewGuid().ToString("N")[..6]}.wav");
            using (var reader = new AudioFileReader(sourceFilePath))
            using (var writer = new WaveFileWriter(outPath, WaveFormat.CreateIeeeFloatWaveFormat(reader.WaveFormat.SampleRate, reader.WaveFormat.Channels)))
            {
                float[] buf = new float[16384];
                int read;
                while ((read = reader.Read(buf, 0, buf.Length)) > 0)
                {
                    for (int i = 0; i < read; i++)
                    {
                        buf[i] = Math.Clamp(buf[i] * gainLinear, -0.999f, 0.999f);
                    }
                    writer.WriteSamples(buf, 0, read);
                }
            }

            return new NormalizeAudioResultDto
            {
                Ok = true,
                Message = $"Normalized to {targetPeakDb:F1} dBFS (applied {appliedGainDb:+0.0;-0.0} dB). Original file preserved until saved.",
                ProcessedFilePath = outPath,
                OriginalPeakDb = Math.Round(origPeakDb, 2),
                NormalizedPeakDb = Math.Round(targetPeakDb, 2),
                AppliedGainDb = Math.Round(appliedGainDb, 2),
                DurationMs = durationMs
            };
        }
        catch (Exception ex)
        {
            return new NormalizeAudioResultDto { Ok = false, Message = $"Normalization failed: {ex.Message}" };
        }
    }

    /// <summary>
    /// Scans actual decoded audio samples from head and tail using a configurable silence threshold (dBFS)
    /// to compute Cue In and EOM (End of Message) positions.
    /// </summary>
    public AutoCueResultDto DetectCueInAndEom(string filePath, double thresholdDb = -45.0)
    {
        if (string.IsNullOrWhiteSpace(filePath) || !File.Exists(filePath))
            return new AutoCueResultDto { Ok = false, Message = "Audio file does not exist or is inaccessible." };

        float thresholdLinear = (float)Math.Pow(10.0, Math.Clamp(thresholdDb, -70.0, -10.0) / 20.0);
        try
        {
            using var reader = new AudioFileReader(filePath);
            int sampleRate = reader.WaveFormat.SampleRate;
            int channels = Math.Max(1, reader.WaveFormat.Channels);
            long totalDurationMs = (long)reader.TotalTime.TotalMilliseconds;

            long firstAboveSample = -1;
            long lastAboveSample = -1;
            long frameIndex = 0;

            float[] buf = new float[16384];
            int read;
            while ((read = reader.Read(buf, 0, buf.Length)) > 0)
            {
                for (int i = 0; i < read; i += channels)
                {
                    float peak = 0f;
                    for (int c = 0; c < channels && i + c < read; c++)
                    {
                        float a = Math.Abs(buf[i + c]);
                        if (a > peak) peak = a;
                    }
                    if (peak >= thresholdLinear)
                    {
                        if (firstAboveSample < 0) firstAboveSample = frameIndex;
                        lastAboveSample = frameIndex;
                    }
                    frameIndex++;
                }
            }

            long cueInMs = firstAboveSample >= 0 ? (firstAboveSample * 1000L) / sampleRate : 0;
            long eomMs = lastAboveSample >= 0 ? Math.Min(totalDurationMs, (lastAboveSample * 1000L) / sampleRate) : totalDurationMs;
            if (eomMs <= cueInMs) eomMs = totalDurationMs;

            return new AutoCueResultDto
            {
                Ok = true,
                Message = $"Detected Cue In ({cueInMs / 1000.0:F2}s) & EOM ({eomMs / 1000.0:F2}s) at {thresholdDb:F0} dBFS threshold.",
                CueInMs = cueInMs,
                EomMs = eomMs,
                DurationMs = totalDurationMs
            };
        }
        catch (Exception ex)
        {
            return new AutoCueResultDto { Ok = false, Message = $"Auto-cue analysis failed: {ex.Message}" };
        }
    }

    public void Dispose()
    {
        lock (_lock)
        {
            StopInternal();
        }
    }
}
