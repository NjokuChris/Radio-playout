using KrystalPlayout.Shared;

namespace KrystalPlayout.Core;

public sealed record AudioPlaybackStartedEventArgs(
    string PlaybackEventId,
    QueueItemDto Item,
    DateTime StartedAtUtc,
    string OutputDeviceName);

public sealed record AudioPlaybackCompletedEventArgs(
    string PlaybackEventId,
    QueueItemDto Item,
    DateTime StartedAtUtc,
    DateTime EndedAtUtc,
    long ActualPlayedDurationMs,
    PlaybackRecordStatus FinalStatus,
    string OutputDeviceName,
    string? ErrorMessage = null);

public sealed record AudioPositionChangedEventArgs(
    string PlaybackEventId,
    long ElapsedMs,
    long RemainingMs,
    long TotalDurationMs,
    double LeftPeakDb,
    double RightPeakDb);

public sealed record AudioCrossfadeTriggerEventArgs(
    string CurrentPlaybackEventId,
    QueueItemDto CurrentItem,
    long RemainingMs);

public sealed record AudioDeviceStateChangedEventArgs(
    string PreviousDevice,
    string CurrentDevice,
    bool SwitchedToBackup,
    string Reason);

public sealed record SilenceDetectedEventArgs(
    DateTime DetectedAtUtc,
    double CurrentSilenceDurationSec,
    double LevelDb,
    double ThresholdDb);

public sealed record MediaFileInspectionResult(
    bool IsValid,
    string Format,
    long DurationMs,
    int SampleRate,
    int Channels,
    long FileSizeBytes,
    string? ErrorMessage = null);

/// <summary>
/// Core Broadcast Audio Engine Abstraction.
/// Decouples Krystal Playout orchestration from the underlying audio driver/library.
/// </summary>
public interface IAudioEngine : IAsyncDisposable, IDisposable
{
    PlaybackStatus Status { get; }
    string ActivePlaybackEventId { get; }
    QueueItemDto? CurrentItem { get; }
    long ElapsedMs { get; }
    long RemainingMs { get; }
    long TotalDurationMs { get; }
    double LeftPeakDb { get; }
    double RightPeakDb { get; }
    double MasterVolumeDb { get; set; }
    int DefaultCrossfadeMs { get; set; }
    bool IsLiveInputEnabled { get; }
    string ActiveOutputDeviceName { get; }
    bool IsUsingBackupOutput { get; }
    bool IsPflSharingMainOutputDevice { get; }
    string? PreCuedQueueItemId { get; }
    bool IsMasterLimiterEnabled { get; set; }
    double MasterLimiterCeilingDb { get; set; }

    event EventHandler<AudioPlaybackStartedEventArgs>? PlaybackStarted;
    event EventHandler<AudioPlaybackCompletedEventArgs>? PlaybackCompleted;
    event EventHandler<AudioPositionChangedEventArgs>? PositionChanged;
    event EventHandler<AudioCrossfadeTriggerEventArgs>? CrossfadePointReached;
    event EventHandler<AudioDeviceStateChangedEventArgs>? OutputDeviceStateChanged;
    event EventHandler<SilenceDetectedEventArgs>? SilenceDetected;
    event EventHandler? SilenceResolved;

    Task InitializeAsync(AudioDeviceDto? primaryDevice = null, AudioDeviceDto? backupDevice = null, CancellationToken cancellationToken = default);
    MediaFileInspectionResult InspectMediaFile(string filePath);
    double[] ExtractWaveformPeaks(string filePath, int bins = 240);

    /// <summary>
    /// Pre-opens and buffers the next queue item in RAM ahead of transition time for zero-latency sample-accurate segues.
    /// </summary>
    Task PreCueNextItemAsync(QueueItemDto? nextItem, CancellationToken cancellationToken = default);

    /// <summary>
    /// Overrides the active deck's crossfade trigger window (e.g. when the queued next item is a Voice Track
    /// whose PrevToVtOverlapMs specifies a bespoke talk-up overlap over the active Pre-Cut outro).
    /// </summary>
    void ConfigureUpcomingTransitionOverlap(int? overlapLeadMs) { }

    /// <summary>
    /// Loads and starts playing a queue item on the primary deck, or crossfades from the active deck if crossfade is requested.
    /// Returns the unique PlaybackEventId.
    /// </summary>
    Task<string> PlayItemAsync(QueueItemDto item, bool crossfadeFromActive = false, int? customCrossfadeMs = null, int? outgoingFadeOutMs = null, CancellationToken cancellationToken = default);

    Task PauseAsync(CancellationToken cancellationToken = default);
    Task ResumeAsync(CancellationToken cancellationToken = default);
    Task StopAsync(int fadeOutMs = 0, PlaybackRecordStatus reason = PlaybackRecordStatus.Interrupted, CancellationToken cancellationToken = default);
    Task SeekAsync(long positionMs, CancellationToken cancellationToken = default);

    /// <summary>
    /// Triggers a Cart Wall slot immediately on an independent polyphonic mixer channel without interrupting main deck playback.
    /// </summary>
    Task<bool> TriggerCartAsync(CartWallItemDto cart, CancellationToken cancellationToken = default);
    Task StopCartAsync(string cartId, int fadeOutMs = 150, CancellationToken cancellationToken = default);
    Task StopAllCartsAsync(int fadeOutMs = 200, CancellationToken cancellationToken = default);
    IReadOnlyCollection<string> GetActiveCartIds();
    IReadOnlyList<ActiveCartPlaybackDto> GetActiveCartPlaybacks();

    /// <summary>
    /// Enables or disables live studio input routing (microphone / external mixer line-in) with optional main deck ducking.
    /// </summary>
    Task SetLiveInputAsync(bool enabled, string? inputDeviceId = null, double duckMainDeckDb = -12.0, CancellationToken cancellationToken = default);

    /// <summary>
    /// Synthesizes and plays a broadcast Time Announcement (either as a voice-over ducking active music or on the main deck).
    /// Returns the synthesized spoken phrase and duration.
    /// </summary>
    Task<(string SpokenPhrase, string FilePath, long DurationMs)> PlayTimeAnnouncementAsync(
        DateTime targetTime,
        TimeAnnouncerConfigDto config,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Returns installed speech synthesis voice names on the workstation.
    /// </summary>
    IReadOnlyList<string> GetAvailableVoiceNames();

    /// <summary>
    /// Configures silence detection thresholds.
    /// </summary>
    void ConfigureSilenceDetection(double thresholdDb, double timeoutSeconds, bool enabled = true);

    /// <summary>
    /// Enumerates all available Windows playback and recording audio devices.
    /// </summary>
    IReadOnlyList<AudioDeviceDto> GetAvailableAudioDevices();

    /// <summary>
    /// Simulates or handles an output device disconnection and triggers automatic failover to the backup device.
    /// </summary>
    Task SwitchOutputDeviceAsync(AudioDeviceDto targetDevice, bool isFailover = false, string reason = "Operator switch", CancellationToken cancellationToken = default);

    // --- Studio Prelisten / PFL (Pre-Fade Listen / Cue) Bus ---
    PrelistenStatusDto GetPrelistenStatus();
    Task StartPrelistenAsync(MediaItemDto media, long? startAtMs = null, CancellationToken cancellationToken = default);
    Task PausePrelistenAsync(CancellationToken cancellationToken = default);
    Task ResumePrelistenAsync(CancellationToken cancellationToken = default);
    Task StopPrelistenAsync(CancellationToken cancellationToken = default);
    Task SeekPrelistenAsync(long positionMs, CancellationToken cancellationToken = default);
    Task SetPrelistenVolumeAsync(double volumeDb, CancellationToken cancellationToken = default);
    Task SwitchMonitorDeviceAsync(AudioDeviceDto monitorDevice, CancellationToken cancellationToken = default);
}

