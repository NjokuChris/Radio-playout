namespace KrystalPlayout.Shared;

public enum OperatingMode
{
    Automated = 0,
    LiveAssist = 1
}

public enum ModeTransitionPolicy
{
    FinishCurrentTrackThenApply = 0,
    ApplyAtNextBoundary = 1,
    ImmediateCrossfade = 2
}

public enum MediaCategoryType
{
    Music = 1,
    Advertisements = 2,
    Jingles = 3,
    StationIds = 4,
    Sweepers = 5,
    Programmes = 6,
    Interviews = 7,
    SoundEffects = 8,
    Other = 9,
    VoiceTracks = 10
}

public enum PlaybackStatus
{
    Stopped = 0,
    Loading = 1,
    Playing = 2,
    Paused = 3,
    Crossfading = 4,
    Faulted = 5
}

public enum PlaybackRecordStatus
{
    Scheduled = 0,
    Queued = 1,
    Started = 2,
    Completed = 3,
    Interrupted = 4,
    Failed = 5,
    Missed = 6,
    PartiallyPlayed = 7,
    Skipped = 8,
    Cancelled = 9
}

public enum PlaybackSourceType
{
    AutomatedPlaylist = 0,
    ScheduledEvent = 1,
    CommercialBreak = 2,
    LiveAssistManual = 3,
    CartWall = 4,
    SilenceFallback = 5,
    LiveInput = 6,
    TimeAnnouncement = 7
}

public enum TimeAnnouncementInterval
{
    Disabled = 0,
    Every15Minutes = 15,
    Every30Minutes = 30,
    TopOfHourOnly = 60
}

public enum TimeAnnouncementDeliveryMode
{
    VoiceOverDucking = 0,
    InsertAsQueueTrack = 1
}

public enum AudioDriverType
{
    WasapiShared = 0,
    WasapiExclusive = 1,
    Asio = 2,
    WaveOut = 3,
    VirtualBroadcastClock = 4
}

public enum AudioDeviceRole
{
    PrimaryOutput = 0,
    BackupOutput = 1,
    MonitorOutput = 2,
    LiveInput = 3
}

public enum CartPlaybackBehavior
{
    PlayToEnd = 0,
    RestartOnTrigger = 1,
    StopOnSecondTrigger = 2,
    LoopUntilStopped = 3
}

public enum CartwallActionType
{
    PlayMediaAsset = 0,
    JumpToPage = 1,
    ExecuteWorkflow = 2
}

public enum MediaAssetType
{
    StandardAudio = 0,
    MultiStation = 1,
    Rotator = 2
}

public enum ScheduleFrequencyType
{
    OneTime = 0,
    Daily = 1,
    Weekly = 2,
    DateRangeRecurring = 3
}

public enum ScheduleInterruptPolicy
{
    WaitForCurrentTrack = 0,
    SoftCrossfadeAtScheduledTime = 1,
    HardTimeInterrupt = 2,
    SkipIfLivePresenterActive = 3
}

public enum UserRole
{
    Administrator = 0,
    StationManager = 1,
    PresenterDj = 2,
    TrafficOperator = 3,
    TechnicalOperator = 4
}

public enum VoiceTrackSessionState
{
    Empty = 0,
    Loaded = 1,
    Ready = 2,
    Starting = 3,
    PlayingPreviousAsset = 4,
    Recording = 5,
    PlayingFollowingAsset = 6,
    Completed = 7,
    Previewing = 8,
    Saving = 9,
    Saved = 10,
    Failed = 11
}

public enum VoiceTrackDistributionStatus
{
    Pending = 0,
    Processing = 1,
    Distributed = 2,
    Failed = 3,
    RequiresAttention = 4
}

public enum PriorityOneConflictMode
{
    NonCompetingCategory = 0,
    StrictExclusive = 1
}

public enum QueueLockKind
{
    None = 0,
    LocalScheduled = 1,
    RtmsCommercialLocked = 2
}

public enum QueueReplacementPolicy
{
    Append = 0,
    ReplaceUnlockedPreserveProtectedAndVoiceTracks = 1,
    ReplaceClockOnly = 2,
    ReplaceAutomationOnly = 3,
    ReplaceUnlockedIncludingVoiceTracks = 4
}

public enum RundownEntryKind
{
    Historical = 0,
    OnAir = 1,
    Queued = 2,
    ScheduledFuture = 3
}

public enum RundownCommandType
{
    Insert = 0,
    Move = 1,
    Reorder = 2,
    Copy = 3,
    Remove = 4,
    Jump = 5,
    Shuffle = 6,
    PlayNow = 7,
    Skip = 8,
    ClearEligibleUpcoming = 9,
    LoadPlaylist = 10,
    ApplyFormatClock = 11,
    ReloadLastStopped = 12,
    InsertBatch = 13,
    UpdateSegue = 14
}

public enum RundownInsertPositionMode
{
    Next = 0,
    End = 1,
    BeforeItem = 2,
    AfterItem = 3,
    AtIndex = 4
}

