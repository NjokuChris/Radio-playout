namespace KrystalPlayout.Shared;

public sealed record MediaItemDto
{
    public string Id { get; init; } = Guid.NewGuid().ToString("N");
    public string MediaNumber { get; init; } = string.Empty;
    public string Title { get; init; } = string.Empty;
    public string Artist { get; init; } = string.Empty;
    public string Album { get; init; } = string.Empty;
    public int CategoryId { get; init; } = (int)MediaCategoryType.Music;
    public string CategoryName { get; init; } = "Music";
    public string FilePath { get; init; } = string.Empty;
    public string OriginalFilename { get; init; } = string.Empty;
    public long FileSizeBytes { get; init; }
    public string Format { get; init; } = string.Empty;
    public long DurationMs { get; init; }
    public long CueInMs { get; init; }
    public long CueOutMs { get; init; }
    public long IntroMs { get; init; }
    public long OutroMs { get; init; }
    public double TrackGainDb { get; init; }
    public string ChecksumSha256 { get; init; } = string.Empty;
    public bool IsMissing { get; init; }
    public bool IsDuplicate { get; init; }
    public int? RtmsMediaId { get; init; }
    public string ClientName { get; init; } = string.Empty;
    public DateTime CreatedAtUtc { get; init; } = DateTime.UtcNow;

    public string FormattedDuration => TimeSpan.FromMilliseconds(Math.Max(0, DurationMs)).ToString(@"mm\:ss");
    public string FormattedFileSize => FileSizeBytes >= 1048576
        ? $"{FileSizeBytes / 1048576.0:F2} MB"
        : $"{Math.Max(1, FileSizeBytes / 1024)} KB";
}

public sealed record QueueItemDto
{
    public string Id { get; init; } = Guid.NewGuid().ToString("N");
    public int Position { get; init; }
    public string MediaId { get; init; } = string.Empty;
    public string MediaNumber { get; init; } = string.Empty;
    public string Title { get; init; } = string.Empty;
    public string Artist { get; init; } = string.Empty;
    public string CategoryName { get; init; } = "Music";
    public string FilePath { get; init; } = string.Empty;
    public long DurationMs { get; init; }
    public long CustomStartMs { get; init; }
    public long CustomEndMs { get; init; }
    public int CrossfadeMs { get; init; } = 1500;
    public double TrackGainDb { get; init; }
    public PlaybackSourceType Source { get; init; } = PlaybackSourceType.AutomatedPlaylist;
    public string? ScheduleEventId { get; init; }
    public string? ScheduleId { get; init; }
    public int? RtmsScheduleId { get; init; }
    public string ClientName { get; init; } = string.Empty;
    public string ContractNumber { get; init; } = string.Empty;
    public string ScheduledTime { get; init; } = string.Empty;
    public PlaybackRecordStatus Status { get; init; } = PlaybackRecordStatus.Queued;
    public string AddedBy { get; init; } = "SYSTEM";
    public string EstimatedAirTime { get; init; } = string.Empty;
    public bool IsMissing { get; init; }
    public bool IsCurrentPlaying { get; init; }
    public bool IsRtmsLocked => Source == PlaybackSourceType.CommercialBreak || RtmsScheduleId.HasValue || !string.IsNullOrWhiteSpace(ScheduleEventId);
    public string DisplayTime => !string.IsNullOrWhiteSpace(ScheduledTime) ? ScheduledTime : (string.IsNullOrWhiteSpace(EstimatedAirTime) ? "--:--:--" : EstimatedAirTime);
    public string StateBadgeText => IsMissing ? "UNAVAILABLE" : (IsCurrentPlaying ? "ON AIR" : Status.ToString().ToUpperInvariant());

    public string FormattedDuration => TimeSpan.FromMilliseconds(Math.Max(0, DurationMs)).ToString(@"mm\:ss");
}

public sealed record TimeAnnouncerConfigDto
{
    public bool Enabled { get; init; } = true;
    public TimeAnnouncementInterval Interval { get; init; } = TimeAnnouncementInterval.TopOfHourOnly;
    public TimeAnnouncementDeliveryMode DeliveryMode { get; init; } = TimeAnnouncementDeliveryMode.VoiceOverDucking;
    public bool Use24HourFormat { get; init; } = false;
    public bool IncludeStationName { get; init; } = true;
    public string StationName { get; init; } = "Krystal 99.5 FM";
    public bool IncludePipsBeforeTopOfHour { get; init; } = true;
    public double DuckMainDeckDb { get; init; } = -11.0;
    public string CustomPhraseTemplate { get; init; } = "The time is {TIME} on {STATION}.";
    public string? VoiceFolderOverride { get; init; }
    public string? SelectedVoiceName { get; init; }
    public string? LastAnnouncedSlot { get; init; }
}

public sealed record PrelistenStatusDto
{
    public PlaybackStatus Status { get; init; } = PlaybackStatus.Stopped;
    public MediaItemDto? CurrentMedia { get; init; }
    public long ElapsedMs { get; init; }
    public long RemainingMs { get; init; }
    public long TotalDurationMs { get; init; }
    public double ProgressPercent { get; init; }
    public double LeftLevelDb { get; init; } = -96.0;
    public double RightLevelDb { get; init; } = -96.0;
    public double VolumeDb { get; init; } = 0.0;
    public string MonitorDeviceName { get; init; } = "Studio Cue / Headphone Bus";
    public long CueInMs { get; init; }
    public long CueOutMs { get; init; }
    public long IntroMs { get; init; }
    public long OutroMs { get; init; }
}

public sealed record PlaybackTelemetryDto
{
    public OperatingMode OperatingMode { get; init; } = OperatingMode.Automated;
    public PlaybackStatus Status { get; init; } = PlaybackStatus.Stopped;
    public string ActivePlaybackEventId { get; init; } = string.Empty;
    public QueueItemDto? NowPlaying { get; init; }
    public QueueItemDto? NextItem { get; init; }
    public long ElapsedMs { get; init; }
    public long RemainingMs { get; init; }
    public long TotalDurationMs { get; init; }
    public double ProgressPercent { get; init; }
    public double LeftLevelDb { get; init; } = -96.0;
    public double RightLevelDb { get; init; } = -96.0;
    public double MasterVolumeDb { get; init; } = 0.0;
    public bool IsLiveInputActive { get; init; }
    public bool IsTimeAnnouncerEnabled { get; init; } = true;
    public string NextTimeAnnouncementSummary { get; init; } = "Top of Hour";
    public PrelistenStatusDto Prelisten { get; init; } = new();
    public bool IsSilenceDetected { get; init; }
    public double CurrentSilenceSeconds { get; init; }
    public string ActiveOutputDevice { get; init; } = "Default Output";
    public bool IsUsingBackupOutput { get; init; }
    public string RtmsSyncStatus { get; init; } = "Ready";
    public int PendingRtmsSyncCount { get; init; }
    public DateTime ServerTimestampUtc { get; init; } = DateTime.UtcNow;
    public IReadOnlyList<string> ActiveAlerts { get; init; } = Array.Empty<string>();
}

public sealed record PlaybackLogDto
{
    public string Id { get; init; } = Guid.NewGuid().ToString("N");
    public string MediaId { get; init; } = string.Empty;
    public string MediaNumber { get; init; } = string.Empty;
    public string MediaTitle { get; init; } = string.Empty;
    public string MediaArtist { get; init; } = string.Empty;
    public string MediaCategory { get; init; } = string.Empty;
    public string? ScheduleId { get; init; }
    public string? ScheduleEventId { get; init; }
    public int? RtmsScheduleId { get; init; }
    public string ClientName { get; init; } = string.Empty;
    public string ContractNumber { get; init; } = string.Empty;
    public string ScheduledTime { get; init; } = string.Empty;
    public DateTime StartedAtUtc { get; init; }
    public DateTime? EndedAtUtc { get; init; }
    public long PlayedDurationMs { get; init; }
    public long ExpectedDurationMs { get; init; }
    public PlaybackRecordStatus CompletionStatus { get; init; }
    public PlaybackSourceType PlaybackSource { get; init; }
    public string OutputDevice { get; init; } = string.Empty;
    public string? ErrorMessage { get; init; }
    public bool SyncedToRtms { get; init; }
}

public sealed record PlaylistDto
{
    public string Id { get; init; } = Guid.NewGuid().ToString("N");
    public string Name { get; init; } = string.Empty;
    public string Description { get; init; } = string.Empty;
    public string RepeatMode { get; init; } = "Loop";
    public bool ShuffleEnabled { get; init; }
    public bool IsFallback { get; init; }
    public List<PlaylistItemDto> Items { get; init; } = new();
    public DateTime UpdatedAtUtc { get; init; } = DateTime.UtcNow;
}

public sealed record PlaylistItemDto
{
    public string Id { get; init; } = Guid.NewGuid().ToString("N");
    public string PlaylistId { get; init; } = string.Empty;
    public string MediaId { get; init; } = string.Empty;
    public int Position { get; init; }
    public string Title { get; init; } = string.Empty;
    public string Artist { get; init; } = string.Empty;
    public string CategoryName { get; init; } = "Music";
    public long DurationMs { get; init; }
    public long CustomCueInMs { get; init; }
    public long CustomCueOutMs { get; init; }
    public int CrossfadeMs { get; init; } = 1500;
}

public sealed record ScheduleDto
{
    public string Id { get; init; } = Guid.NewGuid().ToString("N");
    public int? RtmsScheduleId { get; init; }
    public string Name { get; init; } = string.Empty;
    public string ScheduleType { get; init; } = "Commercial"; // Commercial, Programme, Jingle, Playlist
    public string ClientName { get; init; } = string.Empty;
    public string ProductName { get; init; } = string.Empty;
    public string ContractNumber { get; init; } = string.Empty;
    public string? MediaId { get; init; }
    public string? PlaylistId { get; init; }
    public string StartDate { get; init; } = DateTime.UtcNow.ToString("yyyy-MM-dd");
    public string EndDate { get; init; } = DateTime.UtcNow.AddMonths(1).ToString("yyyy-MM-dd");
    public List<string> DaysOfWeek { get; init; } = new() { "Mon", "Tue", "Wed", "Thu", "Fri", "Sat", "Sun" };
    public List<string> HourPoints { get; init; } = new() { "08:00" };
    public int Priority { get; init; } = 5;
    public int GracePeriodSec { get; init; } = 900; // 15 min default grace period
    public ScheduleInterruptPolicy InterruptPolicy { get; init; } = ScheduleInterruptPolicy.WaitForCurrentTrack;
    public string Status { get; init; } = "active";
}

public sealed record ScheduleEventDto
{
    public string Id { get; init; } = Guid.NewGuid().ToString("N");
    public string ScheduleId { get; init; } = string.Empty;
    public string EventName { get; init; } = string.Empty;
    public string EventType { get; init; } = "Commercial";
    public string ScheduledDate { get; init; } = string.Empty;
    public string ScheduledTime { get; init; } = string.Empty;
    public DateTime ScheduledTimestampUtc { get; init; }
    public string? MediaId { get; init; }
    public string? PlaylistId { get; init; }
    public int Priority { get; init; } = 5;
    public int GracePeriodSec { get; init; } = 900;
    public ScheduleInterruptPolicy InterruptPolicy { get; init; } = ScheduleInterruptPolicy.WaitForCurrentTrack;
    public PlaybackRecordStatus ExecutionStatus { get; init; } = PlaybackRecordStatus.Scheduled;
    public DateTime? ExecutedAtUtc { get; init; }
    public string? PlaybackLogId { get; init; }
    public string Notes { get; init; } = string.Empty;
}

public sealed record CartWallItemDto
{
    public string Id { get; init; } = Guid.NewGuid().ToString("N");
    public int BankNumber { get; init; } = 1;
    public int SlotIndex { get; init; }
    public string Label { get; init; } = string.Empty;
    public string ColorHex { get; init; } = "#1E88E5";
    public string ShortcutKey { get; init; } = string.Empty;
    public string? MediaId { get; init; }
    public string MediaTitle { get; init; } = string.Empty;
    public string FilePath { get; init; } = string.Empty;
    public long DurationMs { get; init; }
    public CartPlaybackBehavior PlaybackBehavior { get; init; } = CartPlaybackBehavior.PlayToEnd;
    public double VolumeDb { get; init; } = 0.0;
    public bool IsPlaying { get; init; }
    public string FormattedDuration => TimeSpan.FromMilliseconds(Math.Max(0, DurationMs)).ToString(@"mm\:ss");
    public string StateLabel => IsPlaying ? "▶ PLAYING" : "READY";
}

public sealed record AudioDeviceDto
{
    public string Id { get; init; } = Guid.NewGuid().ToString("N");
    public AudioDeviceRole DeviceRole { get; init; }
    public AudioDriverType DriverType { get; init; }
    public string DeviceIdentifier { get; init; } = string.Empty;
    public string FriendlyName { get; init; } = string.Empty;
    public int Channels { get; init; } = 2;
    public int SampleRate { get; init; } = 44100;
    public int BufferMs { get; init; } = 100;
    public bool ExclusiveMode { get; init; }
    public bool IsActive { get; init; }
    public bool IsAvailable { get; init; } = true;
}

public sealed record SilenceIncidentDto
{
    public string Id { get; init; } = Guid.NewGuid().ToString("N");
    public DateTime DetectedAtUtc { get; init; }
    public DateTime? ResolvedAtUtc { get; init; }
    public long DurationMs { get; init; }
    public double ThresholdDb { get; init; }
    public OperatingMode OperatingMode { get; init; }
    public string? ActiveMediaId { get; init; }
    public string RecoveryActionTaken { get; init; } = string.Empty;
    public string Notes { get; init; } = string.Empty;
}

public sealed record SystemHealthDto
{
    public bool ServiceRunning { get; init; } = true;
    public PlaybackStatus AudioEngineStatus { get; init; }
    public bool DatabaseHealthy { get; init; } = true;
    public bool PrimaryOutputAvailable { get; init; } = true;
    public bool BackupOutputActive { get; init; }
    public int TotalMediaFiles { get; init; }
    public int MissingMediaFiles { get; init; }
    public int ActiveSchedulesCount { get; init; }
    public int PendingSyncQueueCount { get; init; }
    public int SilenceIncidentsToday { get; init; }
    public int PlaybackErrorsToday { get; init; }
    public string RtmsConnectionState { get; init; } = "Online";
    public DateTime? LastRtmsSyncUtc { get; init; }
}

