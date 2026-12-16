using System.Text.Json;
using System.Text.Json.Serialization;

namespace KrystalPlayout.Shared;

public sealed class FlexibleStringListJsonConverter : JsonConverter<List<string>>
{
    public override List<string> Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
    {
        var list = new List<string>();
        if (reader.TokenType == JsonTokenType.Null)
            return list;
        if (reader.TokenType != JsonTokenType.StartArray)
            throw new JsonException("Expected JSON array.");

        while (reader.Read())
        {
            if (reader.TokenType == JsonTokenType.EndArray)
                return list;
            if (reader.TokenType == JsonTokenType.String)
            {
                string? s = reader.GetString();
                if (!string.IsNullOrWhiteSpace(s)) list.Add(s.Trim());
            }
            else if (reader.TokenType == JsonTokenType.Number && reader.TryGetInt64(out long num))
            {
                list.Add(num.ToString(System.Globalization.CultureInfo.InvariantCulture));
            }
        }
        return list;
    }

    public override void Write(Utf8JsonWriter writer, List<string> value, JsonSerializerOptions options)
    {
        writer.WriteStartArray();
        foreach (var item in value)
            writer.WriteStringValue(item);
        writer.WriteEndArray();
    }
}

public sealed record MediaItemDto
{
    public string Id { get; init; } = Guid.NewGuid().ToString("N");
    public string MediaNumber { get; init; } = string.Empty;
    public string Title { get; init; } = string.Empty;
    public string Artist { get; init; } = string.Empty;
    public string Album { get; init; } = string.Empty;
    public int CategoryId { get; init; } = (int)MediaCategoryType.Music;
    public string CategoryName { get; init; } = "Music";
    public string CategoryCode { get; init; } = "MUS";
    public string CategoryColorHex { get; init; } = "#1E88E5";
    public string ProductName { get; init; } = string.Empty;
    public string Description { get; init; } = string.Empty;
    public string Keywords { get; init; } = string.Empty;
    public int? Year { get; init; }
    public DateTime? StopDateUtc { get; init; }
    public DateTime? StartDateUtc { get; init; }
    public long EomMs { get; init; }
    public MediaAssetType AssetType { get; init; } = MediaAssetType.StandardAudio;
    public string HourlyRestrictionsJson { get; init; } = string.Empty;
    public string StationAssociationsJson { get; init; } = string.Empty;
    public string DistributionStatus { get; init; } = "Local Station Ready";
    public string CustomFieldsJson { get; init; } = string.Empty;
    public int FadeInMs { get; init; }
    public int FadeOutMs { get; init; } = 1500;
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
    public int PlayCount { get; init; }
    public DateTime? LastPlayedUtc { get; init; }
    public DateTime CreatedAtUtc { get; init; } = DateTime.UtcNow;
    public DateTime UpdatedAtUtc { get; init; } = DateTime.UtcNow;

    public string FormattedDuration => TimeSpan.FromMilliseconds(Math.Max(0, DurationMs)).ToString(@"mm\:ss");
    public string LastPlayedDisplay => LastPlayedUtc.HasValue
        ? DateTime.SpecifyKind(LastPlayedUtc.Value, DateTimeKind.Utc).ToString("dd MMM HH:mm 'UTC'")
        : "Never";
    public string FormatLastPlayed(TimeZoneInfo stationZone) => LastPlayedUtc.HasValue
        ? TimeZoneInfo.ConvertTimeFromUtc(DateTime.SpecifyKind(LastPlayedUtc.Value, DateTimeKind.Utc), stationZone).ToString("dd MMM HH:mm")
        : "Never";
    public string FormattedFileSize => FileSizeBytes >= 1048576
        ? $"{FileSizeBytes / 1048576.0:F2} MB"
        : $"{Math.Max(1, FileSizeBytes / 1024)} KB";
    public string AvailabilityLabel => IsMissing ? "MISSING" : "READY";
}

public sealed record MediaCategoryDto
{
    public int Id { get; init; }
    public string Name { get; init; } = string.Empty;
    public string Code { get; init; } = string.Empty;
    public string ColorHex { get; init; } = "#1E88E5";
}

public sealed record LibrarySearchResultDto
{
    public List<MediaItemDto> Items { get; init; } = new();
    public int TotalLibraryCount { get; init; }
    public int FilteredCount { get; init; }
    public int Page { get; init; } = 1;
    public int PageSize { get; init; } = 24;
    public int TotalPages => Math.Max(1, (int)Math.Ceiling((double)FilteredCount / Math.Max(1, PageSize)));
    public string? ValidationMessage { get; init; }
    public string? AppliedCategoryCode { get; init; }
    public double? MinDurationSeconds { get; init; }
    public double? MaxDurationSeconds { get; init; }
}

public sealed record MediaDeleteSafetyDto
{
    public bool CanDelete { get; init; }
    public string Reason { get; init; } = string.Empty;
    public List<string> ActiveReferences { get; init; } = new();
}

public sealed record MediaWaveformDto
{
    public string MediaId { get; init; } = string.Empty;
    public long DurationMs { get; init; }
    public long CueInMs { get; init; }
    public long CueOutMs { get; init; }
    public int FadeInMs { get; init; }
    public int FadeOutMs { get; init; }
    public double[] Peaks { get; init; } = Array.Empty<double>();
    public string? ErrorMessage { get; init; }
}

public sealed record RotatorMemberDto
{
    public string Id { get; init; } = Guid.NewGuid().ToString("N");
    public string RotatorMediaId { get; init; } = string.Empty;
    public string MemberMediaId { get; init; } = string.Empty;
    public string MemberTitle { get; init; } = string.Empty;
    public string MemberArtist { get; init; } = string.Empty;
    public string MemberMediaNumber { get; init; } = string.Empty;
    public long MemberDurationMs { get; init; }
    public bool MemberIsMissing { get; init; }
    public int SortOrder { get; init; }
    public bool IsEnabled { get; init; } = true;
    public DateTime? LastPlayedUtc { get; init; }
    public string FormattedDuration => TimeSpan.FromMilliseconds(Math.Max(0, MemberDurationMs)).ToString(@"mm\:ss");
}

public sealed record AudioInputDeviceDto
{
    public int DeviceIndex { get; init; }
    public string Name { get; init; } = string.Empty;
    public int Channels { get; init; } = 2;
}

public sealed record RecorderStatusDto
{
    public bool IsArmed { get; init; }
    public bool IsRecording { get; init; }
    public bool ChaseEnabled { get; init; }
    public double ArmedThresholdDb { get; init; } = -30.0;
    public long RecordedDurationMs { get; init; }
    public double LeftPeakDb { get; init; } = -96.0;
    public double RightPeakDb { get; init; } = -96.0;
    public bool IsClipping { get; init; }
    public string StagingFilePath { get; init; } = string.Empty;
    public string InputDeviceName { get; init; } = string.Empty;
    public string? ErrorMessage { get; init; }
}

public sealed record NormalizeAudioResultDto
{
    public bool Ok { get; init; }
    public string Message { get; init; } = string.Empty;
    public string ProcessedFilePath { get; init; } = string.Empty;
    public double OriginalPeakDb { get; init; } = -96.0;
    public double NormalizedPeakDb { get; init; } = -96.0;
    public double AppliedGainDb { get; init; }
    public long DurationMs { get; init; }
}

public sealed record AutoCueResultDto
{
    public bool Ok { get; init; }
    public string Message { get; init; } = string.Empty;
    public long CueInMs { get; init; }
    public long EomMs { get; init; }
    public long DurationMs { get; init; }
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
    public long EomMs { get; init; }
    public int FadeInMs { get; init; }
    public int FadeOutMs { get; init; }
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
    public int PlayCount { get; init; }
    public DateTime? LastPlayedUtc { get; init; }
    public string LastPlayedDisplay => LastPlayedUtc.HasValue
        ? DateTime.SpecifyKind(LastPlayedUtc.Value, DateTimeKind.Utc).ToString("dd MMM HH:mm 'UTC'")
        : "Never";
    public string FormatLastPlayed(TimeZoneInfo stationZone) => LastPlayedUtc.HasValue
        ? TimeZoneInfo.ConvertTimeFromUtc(DateTime.SpecifyKind(LastPlayedUtc.Value, DateTimeKind.Utc), stationZone).ToString("dd MMM HH:mm")
        : "Never";
    public bool IsMissing { get; init; }
    public bool IsCurrentPlaying { get; init; }
    public bool IsVoiceTrack { get; init; }
    public bool HasSavedVoiceTrack { get; init; }
    public string? VoiceTrackSessionId { get; init; }
    public string? VoiceTrackDistributionStatus { get; init; }
    public string? LinkedPrevMediaId { get; init; }
    public string? LinkedNextMediaId { get; init; }
    public bool HasAcceptedSegueEdit { get; init; }
    public bool HasAcceptedMediaEdit { get; init; }
    public bool IsCopy { get; init; }
    public string? UnplayableReason { get; init; }
    public QueueLockKind LockKind { get; init; } = QueueLockKind.None;
    public string ItemOrigin { get; init; } = string.Empty;

    public QueueLockKind EffectiveLockKind => LockKind != QueueLockKind.None
        ? LockKind
        : ((Source == PlaybackSourceType.CommercialBreak || RtmsScheduleId.HasValue)
            ? QueueLockKind.RtmsCommercialLocked
            : ((!string.IsNullOrWhiteSpace(ScheduleEventId) || !string.IsNullOrWhiteSpace(ScheduleId) || Source == PlaybackSourceType.ScheduledEvent)
                ? QueueLockKind.LocalScheduled
                : QueueLockKind.None));

    public string EffectiveOrigin
    {
        get
        {
            if (!string.IsNullOrWhiteSpace(ItemOrigin))
                return ItemOrigin;
            if (IsVoiceTrack)
                return "VT";
            if (EffectiveLockKind == QueueLockKind.RtmsCommercialLocked)
                return "RTMS";
            if (EffectiveLockKind == QueueLockKind.LocalScheduled)
                return !string.IsNullOrWhiteSpace(ScheduleId) ? $"LOCAL_SCHEDULE:{ScheduleId}" : "LOCAL_SCHEDULE";
            if (AddedBy.StartsWith("CLOCK:", StringComparison.OrdinalIgnoreCase))
                return AddedBy;
            if (AddedBy.StartsWith("PLAYLIST:", StringComparison.OrdinalIgnoreCase) ||
                AddedBy.StartsWith("AUTO-ROTATION:", StringComparison.OrdinalIgnoreCase))
                return AddedBy;
            return "MANUAL";
        }
    }

    public bool IsProtected => EffectiveLockKind != QueueLockKind.None;
    public bool IsLocalScheduledLocked => EffectiveLockKind == QueueLockKind.LocalScheduled;
    public bool IsRtmsLocked => EffectiveLockKind == QueueLockKind.RtmsCommercialLocked;
    public bool IsGeneratedClockItem => EffectiveOrigin.StartsWith("CLOCK:", StringComparison.OrdinalIgnoreCase);
    public string DisplayTime => !string.IsNullOrWhiteSpace(ScheduledTime) ? ScheduledTime : (string.IsNullOrWhiteSpace(EstimatedAirTime) ? "--:--:--" : EstimatedAirTime);
    public string StateBadgeText => IsMissing ? "MISSING MEDIA" : (IsCurrentPlaying ? "ON AIR" : Status.ToString().ToUpperInvariant());

    public string FormattedDuration => TimeSpan.FromMilliseconds(Math.Max(0, DurationMs)).ToString(@"mm\:ss");
}

public sealed record DeletedPlaylistItemDto
{
    public string Id { get; init; } = Guid.NewGuid().ToString("N");
    public string OriginalItemId { get; init; } = string.Empty;
    public string PlaylistId { get; init; } = "__ON_AIR__";
    public string PlaylistDate { get; init; } = DateTime.Now.ToString("yyyy-MM-dd");
    public int OriginalPosition { get; init; }
    public string MediaId { get; init; } = string.Empty;
    public string MediaNumber { get; init; } = string.Empty;
    public string Title { get; init; } = string.Empty;
    public string Artist { get; init; } = string.Empty;
    public string CategoryName { get; init; } = "Music";
    public long DurationMs { get; init; }
    public int CrossfadeMs { get; init; } = 1500;
    public string ScheduledTime { get; init; } = string.Empty;
    public string DeletedBy { get; init; } = "STUDIO_OP";
    public DateTime DeletedAtUtc { get; init; } = DateTime.UtcNow;
    public bool IsRestored { get; init; }
    public string LocalDeletedTime => DateTime.SpecifyKind(DeletedAtUtc, DateTimeKind.Utc).ToString("yyyy-MM-dd HH:mm:ss 'UTC'");
    public string FormatDeletedTime(TimeZoneInfo stationZone) =>
        TimeZoneInfo.ConvertTimeFromUtc(DateTime.SpecifyKind(DeletedAtUtc, DateTimeKind.Utc), stationZone).ToString("yyyy-MM-dd HH:mm:ss");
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
    public IReadOnlyList<ActiveCartPlaybackDto> ActiveCarts { get; init; } = Array.Empty<ActiveCartPlaybackDto>();
}

public sealed record ActiveCartPlaybackDto
{
    public string CartId { get; init; } = string.Empty;
    public string Label { get; init; } = string.Empty;
    public string ShortcutKey { get; init; } = string.Empty;
    public long ElapsedMs { get; init; }
    public long RemainingMs { get; init; }
    public long TotalDurationMs { get; init; }
    public bool IsFading { get; init; }
    public string OutputRoute { get; init; } = "Main Program";
}

public sealed record CartwallPageDto
{
    public string Id { get; init; } = Guid.NewGuid().ToString("N");
    public int BankNumber { get; init; } = 1;
    public string Name { get; init; } = "Page 1";
    public string Description { get; init; } = string.Empty;
    public int SortOrder { get; init; } = 1;
    public bool IsDefault { get; init; }
    public string CreatedBy { get; init; } = "SYSTEM";
    public DateTime CreatedAtUtc { get; init; } = DateTime.UtcNow;
    public DateTime UpdatedAtUtc { get; init; } = DateTime.UtcNow;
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
    public string FormattedDuration => TimeSpan.FromMilliseconds(Math.Max(0, DurationMs)).ToString(@"mm\:ss");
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
    [JsonConverter(typeof(FlexibleStringListJsonConverter))]
    public List<string> WeeksOfMonth { get; init; } = new();
    public List<string> HourPoints { get; init; } = new() { "08:00" };
    public string? CompetitorGroup { get; init; }
    public int? ClientCategoryId { get; init; }
    public string? ClientCategoryName { get; init; }
    public bool ExclusivePriorityOne { get; init; }
    public int Priority { get; init; } = 5;
    public int GracePeriodSec { get; init; } = 900; // 15 min default grace period
    public ScheduleInterruptPolicy InterruptPolicy { get; init; } = ScheduleInterruptPolicy.WaitForCurrentTrack;
    public string Status { get; init; } = "active";
}

public sealed record ScheduleExceptionDto
{
    public string Id { get; init; } = Guid.NewGuid().ToString("N");
    public string ScheduleId { get; init; } = string.Empty;
    public string ExceptionDate { get; init; } = string.Empty; // yyyy-MM-dd
    public string ExceptionType { get; init; } = string.Empty; // shift | override | cancel
    public string? OriginalTime { get; init; }
    public string? NewTime { get; init; }
    public List<string>? HourPointsOverride { get; init; }
    public string? Reason { get; init; }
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
    public string DisplayLabel2 { get; init; } = string.Empty;
    public string DisplayLabel3 { get; init; } = string.Empty;
    public string DisplayLabel4 { get; init; } = string.Empty;
    public string ColorHex { get; init; } = "#1E3A5F";
    public string TextColorHex { get; init; } = "#FFFFFF";
    public double FontSize { get; init; } = 12.0;
    public string ShortcutKey { get; init; } = string.Empty;
    public string? MediaId { get; init; }
    public string MediaTitle { get; init; } = string.Empty;
    public string FilePath { get; init; } = string.Empty;
    public long DurationMs { get; init; }
    public CartPlaybackBehavior PlaybackBehavior { get; init; } = CartPlaybackBehavior.PlayToEnd;
    public CartwallActionType ActionType { get; init; } = CartwallActionType.PlayMediaAsset;
    public string ActionTarget { get; init; } = string.Empty;
    public string OutputRoute { get; init; } = "Main Program";
    public int FadeOutMs { get; init; } = 250;
    public double VolumeDb { get; init; } = 0.0;
    public bool IsPlaying { get; init; }
    public bool IsFading { get; init; }
    public bool IsMissing { get; init; }
    public long RemainingMs { get; init; }
    public string FormattedDuration => TimeSpan.FromMilliseconds(Math.Max(0, DurationMs)).ToString(@"mm\:ss");
    public string StateLabel => IsMissing
        ? "⚠ MISSING"
        : (IsFading ? "FADING..." : (IsPlaying ? "▶ PLAYING" : (ActionType == CartwallActionType.JumpToPage ? "↪ PAGE" : (ActionType == CartwallActionType.ExecuteWorkflow ? "⚡ ACTION" : "READY"))));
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

public sealed record ActivityLogDto
{
    public string Id { get; init; } = string.Empty;
    public DateTime CreatedAtUtc { get; init; }
    public string LocalTime => DateTime.SpecifyKind(CreatedAtUtc, DateTimeKind.Utc).ToString("HH:mm:ss 'UTC'");
    public string LocalDate => DateTime.SpecifyKind(CreatedAtUtc, DateTimeKind.Utc).ToString("yyyy-MM-dd");
    public string Action { get; init; } = string.Empty;
    public string Title { get; init; } = string.Empty;
    public string Username { get; init; } = "SYSTEM";
    public string EntityType { get; init; } = string.Empty;
}

public sealed record VoiceTrackTransitionDto
{
    public string Id { get; init; } = Guid.NewGuid().ToString("N");
    public string SessionId { get; init; } = string.Empty;
    public long VtStartOffsetMs { get; init; }
    public long VtEndOffsetMs { get; init; }
    public long PrevToVtOverlapMs { get; init; } = 1200;
    public long VtToNextOverlapMs { get; init; } = 1200;
    public int VtFadeInMs { get; init; } = 100;
    public int VtFadeOutMs { get; init; } = 300;
    public int PrevFadeOutMs { get; init; } = 1000;
    public int NextFadeInMs { get; init; } = 200;
    public DateTime UpdatedAtUtc { get; init; } = DateTime.UtcNow;
}

public sealed record VoiceTrackVersionDto
{
    public string Id { get; init; } = Guid.NewGuid().ToString("N");
    public string SessionId { get; init; } = string.Empty;
    public int VersionNumber { get; init; } = 1;
    public string MediaId { get; init; } = string.Empty;
    public string FilePath { get; init; } = string.Empty;
    public long DurationMs { get; init; }
    public string RecordedBy { get; init; } = "STUDIO_OP";
    public DateTime RecordedAtUtc { get; init; } = DateTime.UtcNow;
    public bool IsActive { get; init; } = true;
    public string Notes { get; init; } = string.Empty;
    public string FormattedDuration => TimeSpan.FromMilliseconds(Math.Max(0, DurationMs)).ToString(@"mm\:ss\.f");
    public string LocalRecordedTime => DateTime.SpecifyKind(RecordedAtUtc, DateTimeKind.Utc).ToString("yyyy-MM-dd HH:mm:ss 'UTC'");
    public string FormatRecordedTime(TimeZoneInfo stationZone) =>
        TimeZoneInfo.ConvertTimeFromUtc(DateTime.SpecifyKind(RecordedAtUtc, DateTimeKind.Utc), stationZone).ToString("yyyy-MM-dd HH:mm:ss");
}

public sealed record VoiceTrackSessionDto
{
    public string Id { get; init; } = Guid.NewGuid().ToString("N");
    public string PlaylistEntryId { get; init; } = string.Empty;
    public string PlaylistName { get; init; } = "Today (On-Air)";
    public string StationName { get; init; } = "Krystal 99.5 FM";
    public string Title { get; init; } = "Voice Track";
    public string? PreviousMediaId { get; init; }
    public string? FollowingMediaId { get; init; }
    public string? ActiveMediaId { get; init; }
    public string? ActiveFilePath { get; init; }
    public long DurationMs { get; init; }
    public int ActiveVersionNumber { get; init; }
    public VoiceTrackSessionState State { get; init; } = VoiceTrackSessionState.Empty;
    public string DestinationStation { get; init; } = "Krystal 99.5 FM";
    public bool IsDistributionOverridden { get; init; }
    public string DistributionOverrideReason { get; init; } = string.Empty;
    public VoiceTrackDistributionStatus DistributionStatus { get; init; } = VoiceTrackDistributionStatus.Pending;
    public string DistributionMessage { get; init; } = "Not yet saved";
    public string RecordedBy { get; init; } = "STUDIO_OP";
    public DateTime CreatedAtUtc { get; init; } = DateTime.UtcNow;
    public DateTime UpdatedAtUtc { get; init; } = DateTime.UtcNow;
    public VoiceTrackTransitionDto Transition { get; init; } = new();
    public List<VoiceTrackVersionDto> Versions { get; init; } = new();
}

public sealed record SaveVoiceTrackRequestDto
{
    public string PlaylistEntryId { get; init; } = string.Empty;
    public string PlaylistName { get; init; } = "Today (On-Air)";
    public string StationName { get; init; } = "Krystal 99.5 FM";
    public string Title { get; init; } = "Voice Track";
    public string StagingFilePath { get; init; } = string.Empty;
    public long DurationMs { get; init; }
    public string? PreviousMediaId { get; init; }
    public string? FollowingMediaId { get; init; }
    public string DestinationStation { get; init; } = "Krystal 99.5 FM";
    public bool IsDistributionOverridden { get; init; }
    public string DistributionOverrideReason { get; init; } = string.Empty;
    public VoiceTrackTransitionDto? Transition { get; init; }
    public string OperatedBy { get; init; } = "STUDIO_OP";
    public UserRole Role { get; init; } = UserRole.Administrator;
    public string Notes { get; init; } = string.Empty;
}

public sealed record SaveVoiceTrackResponseDto
{
    public bool Ok { get; init; }
    public string Message { get; init; } = string.Empty;
    public VoiceTrackSessionDto? Session { get; init; }
    public MediaItemDto? SavedMedia { get; init; }
}

public sealed record DomainStateChangedDto(
    string Domain,
    string? EntityId,
    string Summary,
    DateTime TimestampUtc);

public sealed record FormatClockSlotDto
{
    public string Id { get; init; } = Guid.NewGuid().ToString("N");
    public string ClockId { get; init; } = string.Empty;
    public int SlotOrder { get; init; }
    public int CategoryId { get; init; } = (int)MediaCategoryType.Music;
    public string CategoryName { get; init; } = "Music";
    public string SlotType { get; init; } = "Category"; // Category, VoiceTrack
    public int CrossfadeMs { get; init; } = 1500;
}

public sealed record FormatClockDto
{
    public string Id { get; init; } = Guid.NewGuid().ToString("N");
    public string Name { get; init; } = "Standard Music Hour";
    public string Description { get; init; } = string.Empty;
    public int TargetDurationMinutes { get; init; } = 60;
    public int ArtistSeparationMinutes { get; init; } = 60;
    public int TitleSeparationMinutes { get; init; } = 120;
    public List<FormatClockSlotDto> Slots { get; init; } = new();
    public DateTime UpdatedAtUtc { get; init; } = DateTime.UtcNow;
}

public sealed record GenerateClockLogResultDto
{
    public bool Ok { get; init; }
    public string Message { get; init; } = string.Empty;
    public string ClockName { get; init; } = string.Empty;
    public int GeneratedCount { get; init; }
    public long TotalDurationMs { get; init; }
    public int SeparationRelaxations { get; init; }
    public List<QueueItemDto> Items { get; init; } = new();
    public QueueReplacementResultDto? ReplacementResult { get; init; }
}

public sealed record QueueReplacementResultDto
{
    public bool Ok { get; init; }
    public string Message { get; init; } = string.Empty;
    public QueueReplacementPolicy PolicyUsed { get; init; }
    public int InsertedCount { get; init; }
    public int PreservedCount { get; init; }
    public int DisplacedCount { get; init; }
    public int ArchivedCount { get; init; }
    public List<string> InsertedIds { get; init; } = new();
    public List<string> PreservedIds { get; init; } = new();
    public List<string> DisplacedIds { get; init; } = new();
}

public sealed record NowPlayingExportConfigDto
{
    public bool Enabled { get; init; } = true;
    public string TextFilePath { get; init; } = @"C:\ProgramData\KrystalTechnologies\KrystalPlayout\NowPlaying\now_playing.txt";
    public string JsonFilePath { get; init; } = @"C:\ProgramData\KrystalTechnologies\KrystalPlayout\NowPlaying\now_playing.json";
    public string TextTemplate { get; init; } = "{ARTIST} - {TITLE}";
    public bool WebhookEnabled { get; init; }
    public string WebhookUrl { get; init; } = string.Empty;
    public bool SkipCommercials { get; init; } = true;
    public string LastExportSummary { get; init; } = "Ready";
    public DateTime? LastExportedAtUtc { get; init; }
}

public sealed record MaintenanceStatusDto
{
    public string LastBackupPath { get; init; } = string.Empty;
    public DateTime? LastBackupUtc { get; init; }
    public int RetainedBackupCount { get; init; }
    public DateTime? LastIntegrityScanUtc { get; init; }
    public int TotalAssetsScanned { get; init; }
    public int MissingAssetsCount { get; init; }
    public int RecoveredAssetsCount { get; init; }
    public string Summary { get; init; } = "Maintenance service ready";
}

public sealed record GpioTriggerRequestDto(
    string Command,
    string? Target = null,
    string? Source = "CONSOLE_GPIO");

public sealed record GpioTriggerResponseDto(
    bool Ok,
    string Command,
    string Message,
    DateTime ExecutedAtUtc);

/// <summary>
/// Unified authoritative entry inside a station Rundown snapshot covering historical playback,
/// current On-Air deck playback, queued execution items, and future schedule events.
/// </summary>
public sealed record RundownEntryDto
{
    public string EntryId { get; init; } = string.Empty;
    public RundownEntryKind Kind { get; init; }
    public string MediaId { get; init; } = string.Empty;
    public string MediaNumber { get; init; } = string.Empty;
    public string Title { get; init; } = string.Empty;
    public string Artist { get; init; } = string.Empty;
    public string CategoryName { get; init; } = "Music";
    public string FilePath { get; init; } = string.Empty;
    public long DurationMs { get; init; }
    public long ExpectedDurationMs { get; init; }
    public long PlayedDurationMs { get; init; }
    public string StationDate { get; init; } = string.Empty;
    public string ScheduledTime { get; init; } = string.Empty;
    public string EstimatedAirTime { get; init; } = string.Empty;
    public DateTime? ActualStartedAtUtc { get; init; }
    public DateTime? ActualEndedAtUtc { get; init; }
    public string? ActualStartedStationTime { get; init; }
    public string ItemOrigin { get; init; } = "MANUAL";
    public int? QueuePosition { get; init; }
    public bool IsCurrentPlaying { get; init; }
    public bool IsNext { get; init; }
    public PlaybackRecordStatus PlaybackState { get; init; } = PlaybackRecordStatus.Queued;
    public PlaybackSourceType PlaybackSource { get; init; } = PlaybackSourceType.AutomatedPlaylist;
    public QueueLockKind LockKind { get; init; } = QueueLockKind.None;
    public bool IsProtected => LockKind != QueueLockKind.None;
    public bool IsRtmsLocked => LockKind == QueueLockKind.RtmsCommercialLocked;
    public bool IsLocalScheduledLocked => LockKind == QueueLockKind.LocalScheduled;
    public string? ScheduleId { get; init; }
    public string? ScheduleEventId { get; init; }
    public int? RtmsScheduleId { get; init; }
    public string ClientName { get; init; } = string.Empty;
    public string ContractNumber { get; init; } = string.Empty;
    public bool IsVoiceTrack { get; init; }
    public bool HasSavedVoiceTrack { get; init; }
    public string? VoiceTrackSessionId { get; init; }
    public string? VoiceTrackDistributionStatus { get; init; }
    public string? LinkedPrevMediaId { get; init; }
    public string? LinkedNextMediaId { get; init; }
    public bool IsCopy { get; init; }
    public bool IsMissing { get; init; }
    public string? UnplayableReason { get; init; }
    public bool? SyncedToRtms { get; init; }
    public string? ErrorMessage { get; init; }
    public string AddedBy { get; init; } = "SYSTEM";
}

/// <summary>
/// Server-authoritative versioned snapshot of the complete Programme Rundown for the active station date.
/// </summary>
public sealed record RundownSnapshotDto
{
    public long Version { get; init; }
    public DateTime GeneratedAtUtc { get; init; } = DateTime.UtcNow;
    public string StationDate { get; init; } = string.Empty;
    public string StationTimeZoneId { get; init; } = "UTC";
    public PlaybackStatus EngineStatus { get; init; } = PlaybackStatus.Stopped;
    public OperatingMode OperatingMode { get; init; } = OperatingMode.Automated;
    public string? ActivePlaybackEventId { get; init; }
    public RundownEntryDto? NowPlaying { get; init; }
    public RundownEntryDto? NextItem { get; init; }
    public QueueItemDto? LastStoppedItem { get; init; }
    public List<QueueItemDto> UpcomingQueue { get; init; } = new();
    public List<RundownEntryDto> Entries { get; init; } = new();
}

/// <summary>
/// Unified validated server rundown command payload.
/// Role/permission checks are always derived server-side from the authenticated session, never client-supplied role claims.
/// </summary>
public sealed record RundownCommandRequestDto
{
    public RundownCommandType Command { get; init; }
    public long? ExpectedRundownVersion { get; init; }
    public string? TargetItemId { get; init; }
    public List<string> ItemIds { get; init; } = new();
    public string? MediaId { get; init; }
    public List<string> MediaIds { get; init; } = new();
    public string? AnchorItemId { get; init; }
    public RundownInsertPositionMode PositionMode { get; init; } = RundownInsertPositionMode.Next;
    public int? TargetZeroBasedIndex { get; init; }
    public string? PlaylistId { get; init; }
    public string? ClockId { get; init; }
    public List<QueueItemDto>? ClockGeneratedItems { get; init; }
    public PlaybackSourceType Source { get; init; } = PlaybackSourceType.LiveAssistManual;
    public QueueReplacementPolicy ReplacementPolicy { get; init; } = QueueReplacementPolicy.Append;
    public bool IsVoiceTrack { get; init; }
    public string? LinkedPrevMediaId { get; init; }
    public string? LinkedNextMediaId { get; init; }
    public string? OperatedBy { get; init; }
    public bool Crossfade { get; init; } = true;
    public int? CrossfadeMs { get; init; }
}

/// <summary>
/// Unified server response from any rundown mutation command.
/// </summary>
public sealed record RundownCommandResultDto
{
    public bool Ok { get; init; }
    public int StatusCode { get; init; } = 200;
    public string Message { get; init; } = string.Empty;
    public long Version { get; init; }
    public RundownSnapshotDto? Snapshot { get; init; }
    public List<string> AffectedItemIds { get; init; } = new();
    public QueueReplacementResultDto? Replacement { get; init; }
}

public sealed record SeguePreviewRenderRequestDto
{
    public string VtFilePath { get; init; } = string.Empty;
    public string? PrevFilePath { get; init; }
    public string? NextFilePath { get; init; }
    public long VtStartOffsetMs { get; init; }
    public long VtEndOffsetMs { get; init; }
    public long VtDurationMs { get; init; }
    public long PrevToVtOverlapMs { get; init; } = 1500;
    public long VtToNextOverlapMs { get; init; } = 1200;
    public int PrevFadeOutMs { get; init; } = 1000;
    public int VtFadeInMs { get; init; } = 200;
    public int VtFadeOutMs { get; init; } = 300;
    public int NextFadeInMs { get; init; } = 200;
    public string? Title { get; init; }
}

public sealed record SeguePreviewRenderResultDto
{
    public bool Ok { get; init; }
    public string Message { get; init; } = string.Empty;
    public string PreviewFilePath { get; init; } = string.Empty;
    public long DurationMs { get; init; }
}

public sealed record MediaImportResultDto
{
    public bool Ok { get; init; }
    public int StatusCode { get; init; } = 200;
    public bool ReusedExisting { get; init; }
    public string FilePath { get; init; } = string.Empty;
    public string Message { get; init; } = string.Empty;
    public MediaItemDto? Asset { get; init; }
}

public sealed record BatchMediaImportResultDto
{
    public bool Ok { get; init; }
    public int TotalRequested { get; init; }
    public int ImportedCount { get; init; }
    public int ReusedCount { get; init; }
    public int FailedCount { get; init; }
    public string Summary { get; init; } = string.Empty;
    public List<MediaImportResultDto> Results { get; init; } = new();
}

