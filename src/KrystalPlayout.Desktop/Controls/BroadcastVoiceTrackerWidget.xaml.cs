using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using KrystalPlayout.Shared;

namespace KrystalPlayout.Desktop.Controls;

public sealed class VoiceTrackerPlaylistRow
{
    public string QueueItemId { get; init; } = string.Empty;
    public int Position { get; init; }
    public string RoleHighlight { get; init; } = string.Empty; // "PREV", "VT", "NEXT", ""
    public string RoleLabel { get; init; } = string.Empty;
    public string Title { get; init; } = string.Empty;
    public string Artist { get; init; } = string.Empty;
    public string FormattedDuration { get; init; } = "00:00";
    public string VtStateLabel { get; init; } = string.Empty;
    public bool IsVoiceTrack { get; init; }
}

public partial class BroadcastVoiceTrackerWidget : UserControl
{
    private StudioStateStore? _store;
    private StudioServiceClient? _client;
    private string _stationName = "Krystal 99.5 FM";
    private UserRole _currentRole = UserRole.Administrator;
    private List<QueueItemDto> _liveQueue = new();
    private List<MediaItemDto> _mediaCache = new();
    private bool _embeddedCartwallEventsWired;

    private QueueItemDto? _currentVtEntry;
    private QueueItemDto? _prevEntry;
    private QueueItemDto? _nextEntry;
    private MediaItemDto? _prevMedia;
    private MediaItemDto? _nextMedia;
    private VoiceTrackSessionDto? _loadedSession;
    private VoiceTrackTransitionDto _workingTransition = new();
    private VoiceTrackTransitionDto _savedTransitionSnapshot = new();

    private VoiceTrackSessionState _state = VoiceTrackSessionState.Empty;
    private int _micStage; // 0=idle/ready, 1=playing prev 10s, 2=recording, 3=playing next while recording
    private bool _autoEomTriggeredForCurrentStage;
    private long _prevEomTargetMs;
    private string _activeRecordingPath = string.Empty;
    private string _recoverableDraftPath = string.Empty;
    private long _recordedDurationMs;
    private bool _hasUnsavedTake;
    private bool _isDistributionOverridden;
    private string _destinationStation = "Krystal 99.5 FM";
    private string _distributionOverrideReason = string.Empty;
    private string? _activeSlideUpPanel;
    private double[] _prevPeaks = Array.Empty<double>();
    private double[] _vtPeaks = Array.Empty<double>();
    private double[] _nextPeaks = Array.Empty<double>();

    private readonly DispatcherTimer _meterPollTimer = new() { Interval = TimeSpan.FromMilliseconds(90) };
    private readonly DispatcherTimer _notificationTimer = new() { Interval = TimeSpan.FromSeconds(4.5) };

    public event Action<VoiceTrackSessionDto>? VoiceTrackSaved;
    public event Action<string>? StatusMessageChanged;
    public event Func<string, Task>? EmbeddedCartWorkflowRequested;
    public event Func<string, string?, long, Task>? CueFileRequested;

    public VoiceTrackSessionState CurrentState => _state;

    public BroadcastVoiceTrackerWidget()
    {
        InitializeComponent();
        _meterPollTimer.Tick += MeterPollTimer_Tick;
        _notificationTimer.Tick += (_, _) =>
        {
            _notificationTimer.Stop();
            SavedNotificationBanner.Visibility = Visibility.Collapsed;
        };
    }

    public void AttachStateStore(StudioStateStore store)
    {
        if (_store != null)
        {
            _store.TelemetryChanged -= OnStoreTelemetryChanged;
            _store.QueueChanged -= OnStoreQueueChanged;
            _store.MediaLibraryChanged -= OnStoreMediaLibraryChanged;
            _store.StationNameChanged -= OnStoreStationNameChanged;
            _store.OperatorSessionChanged -= OnStoreOperatorSessionChanged;
        }

        _store = store;
        _client = store.Client;
        _stationName = string.IsNullOrWhiteSpace(store.StationName) ? "Krystal 99.5 FM" : store.StationName.Trim();
        _destinationStation = _stationName;
        _currentRole = store.CurrentRole;
        _store.OperatorSessionChanged += OnStoreOperatorSessionChanged;
        HeaderStationText.Text = _stationName.ToUpperInvariant();
        DistStationBox.Text = _stationName;
        DistributionQuickText.Text = $"Dest: {_destinationStation}";

        EmbeddedCartwallWidget.AttachStateStore(store);
        WireEmbeddedCartwallEventsOnce();

        _store.TelemetryChanged += OnStoreTelemetryChanged;
        _store.QueueChanged += OnStoreQueueChanged;
        _store.MediaLibraryChanged += OnStoreMediaLibraryChanged;
        _store.StationNameChanged += OnStoreStationNameChanged;

        OnLiveQueueUpdated(_store.LiveQueue.ToList());
        UpdateMediaLibrary(_store.MediaLibrary);
        if (_store.Telemetry != null)
            OnLiveTelemetryUpdated(_store.Telemetry);

        _ = LoadInputDevicesAsync();
    }

    private void OnStoreOperatorSessionChanged(string _, string __, UserRole role) =>
        Dispatcher.BeginInvoke(() => _currentRole = role);

    private void WireEmbeddedCartwallEventsOnce()
    {
        if (_embeddedCartwallEventsWired) return;
        _embeddedCartwallEventsWired = true;
        EmbeddedCartwallWidget.WorkflowRequested += wf =>
            EmbeddedCartWorkflowRequested != null ? EmbeddedCartWorkflowRequested.Invoke(wf) : Task.CompletedTask;
        EmbeddedCartwallWidget.InsertAssetSelected += asset =>
            _store?.SetSelectedLibraryAsset(asset);
        EmbeddedCartwallWidget.CueFileRequested += (filePath, title, durMs) =>
            CueFileRequested != null ? CueFileRequested.Invoke(filePath, title, durMs) : Task.CompletedTask;
    }

    private void OnStoreTelemetryChanged(PlaybackTelemetryDto telemetry) =>
        Dispatcher.BeginInvoke(() => OnLiveTelemetryUpdated(telemetry));

    private void OnStoreQueueChanged(IReadOnlyList<QueueItemDto> queue) =>
        Dispatcher.BeginInvoke(() => OnLiveQueueUpdated(queue.ToList()));

    private void OnStoreMediaLibraryChanged(IReadOnlyList<MediaItemDto> media) =>
        Dispatcher.BeginInvoke(() => UpdateMediaLibrary(media));

    private void OnStoreStationNameChanged(string stationName) =>
        Dispatcher.BeginInvoke(() => UpdateStationIdentity(stationName));

    public void AttachServiceClient(StudioServiceClient client, string stationName, UserRole role = UserRole.Administrator)
    {
        _client = client;
        _stationName = string.IsNullOrWhiteSpace(stationName) ? "Krystal 99.5 FM" : stationName.Trim();
        _destinationStation = _stationName;
        _currentRole = role;
        HeaderStationText.Text = _stationName.ToUpperInvariant();
        DistStationBox.Text = _stationName;
        DistributionQuickText.Text = $"Dest: {_destinationStation}";
        EmbeddedCartwallWidget.AttachServiceClient(client, role);
        WireEmbeddedCartwallEventsOnce();
        _ = LoadInputDevicesAsync();
    }

    public void UpdateStationIdentity(string stationName)
    {
        if (string.IsNullOrWhiteSpace(stationName)) return;
        _stationName = stationName.Trim();
        HeaderStationText.Text = _stationName.ToUpperInvariant();
        if (!_isDistributionOverridden)
        {
            _destinationStation = _stationName;
            DistStationBox.Text = _destinationStation;
            DistributionQuickText.Text = $"Dest: {_destinationStation}";
        }
    }

    public void OnLiveQueueUpdated(List<QueueItemDto> queue)
    {
        _liveQueue = queue;
        if (_activeSlideUpPanel == "PLAYLIST")
            RefreshSlideUpPlaylistGrid();
        UpdatePrevNextButtonStates();
    }

    public void UpdateMediaLibrary(IReadOnlyList<MediaItemDto> media)
    {
        _mediaCache = media.ToList();
        if (_prevEntry != null)
            _prevMedia = _mediaCache.FirstOrDefault(m => m.Id == _prevEntry.MediaId) ?? _prevMedia;
        if (_nextEntry != null)
            _nextMedia = _mediaCache.FirstOrDefault(m => m.Id == _nextEntry.MediaId) ?? _nextMedia;
    }

    public Task RefreshEmbeddedCartwallAsync() => EmbeddedCartwallWidget.RefreshAsync();

    /// <summary>
    /// Driven by 50ms real SignalR telemetry from KrystalPlayoutService.
    /// Monitors isolated PFL/Cue playback position for automatic EOM recording trigger (Stage 1 -> Stage 2)
    /// without ever touching or interrupting On-Air broadcast playback.
    /// </summary>
    public void OnLiveTelemetryUpdated(PlaybackTelemetryDto telemetry)
    {
        if (_store == null)
            EmbeddedCartwallWidget.OnLiveTelemetryUpdated(telemetry);

        if (_currentVtEntry == null) return;
        var pfl = telemetry.Prelisten;

        if (_state == VoiceTrackSessionState.PlayingPreviousAsset && _micStage == 1)
        {
            long elapsed = pfl.ElapsedMs;
            PrevPlaybackClockText.Text = $"Cue: {FormatClock(elapsed)} / {FormatClock(pfl.TotalDurationMs)}";

            // Automatic EOM Trigger: when Pre-Cut reaches EOM (or stops naturally at end), auto-start recording once!
            bool reachedEom = _prevEomTargetMs > 0 && elapsed >= _prevEomTargetMs;
            bool endedNaturally = pfl.Status == PlaybackStatus.Stopped && elapsed > 0;
            if ((reachedEom || endedNaturally) && !_autoEomTriggeredForCurrentStage)
            {
                _autoEomTriggeredForCurrentStage = true;
                _ = TriggerAutomaticEomRecordingStartAsync(elapsed);
            }
        }
        else if (_state == VoiceTrackSessionState.Previewing && pfl.Status == PlaybackStatus.Stopped)
        {
            SetState(HasPlayableTake() ? VoiceTrackSessionState.Completed : VoiceTrackSessionState.Ready);
            BluePreviewBtnText.Text = "PREVIEW";
            WorkflowFeedbackText.Text = "Preview finished.";
        }
    }

    private async Task LoadInputDevicesAsync()
    {
        if (_client == null) return;
        try
        {
            var inputs = await _client.GetAudioInputDevicesAsync();
            MicInputCombo.ItemsSource = inputs;
            if (inputs.Count > 0 && MicInputCombo.SelectedIndex < 0)
                MicInputCombo.SelectedIndex = 0;
        }
        catch { }
    }

    /// <summary>
    /// Opens a specific Voice Track playlist entry along with its actual preceding and following playlist assets.
    /// </summary>
    public async Task LoadVoiceTrackEntryAsync(string playlistEntryId, List<QueueItemDto>? latestQueue = null)
    {
        if (_client == null) return;
        if (latestQueue != null) _liveQueue = latestQueue;
        else if (_store is { LiveQueue.Count: > 0 }) _liveQueue = _store.LiveQueue.ToList();
        else _liveQueue = await _client.GetQueueAsync();

        _mediaCache = _store is { MediaLibrary.Count: > 0 }
            ? _store.MediaLibrary.ToList()
            : await _client.GetMediaAsync();

        int idx = _liveQueue.FindIndex(q => q.Id == playlistEntryId);
        if (idx < 0)
        {
            SetState(VoiceTrackSessionState.Empty);
            EmptyStatePanel.Visibility = Visibility.Visible;
            ProductionWorkspaceGrid.Visibility = Visibility.Collapsed;
            HeaderSubtitleText.Text = "Selected Voice Track entry was not found in the active playlist.";
            return;
        }

        // Stop any prior PFL preview/recording cleanly before switching entries;
        // SignalR may refresh _liveQueue during this await, so re-resolve idx against a local snapshot afterward.
        await StopActiveCaptureOrPreviewInternalAsync(preserveDraft: false);

        var queueSnapshot = _liveQueue.ToList();
        idx = queueSnapshot.FindIndex(q => q.Id == playlistEntryId);
        if (idx < 0 || idx >= queueSnapshot.Count)
        {
            SetState(VoiceTrackSessionState.Empty);
            EmptyStatePanel.Visibility = Visibility.Visible;
            ProductionWorkspaceGrid.Visibility = Visibility.Collapsed;
            HeaderSubtitleText.Text = "Selected Voice Track entry is no longer in the active playlist.";
            return;
        }

        _currentVtEntry = queueSnapshot[idx];
        _prevEntry = idx > 0 ? queueSnapshot[idx - 1] : null;
        _nextEntry = idx + 1 < queueSnapshot.Count ? queueSnapshot[idx + 1] : null;

        _prevMedia = _prevEntry != null ? _mediaCache.FirstOrDefault(m => m.Id == _prevEntry.MediaId) : null;
        _nextMedia = _nextEntry != null ? _mediaCache.FirstOrDefault(m => m.Id == _nextEntry.MediaId) : null;

        _loadedSession = await _client.GetVoiceTrackSessionAsync(_currentVtEntry.Id);

        _workingTransition = _loadedSession?.Transition ?? new VoiceTrackTransitionDto
        {
            VtStartOffsetMs = 0,
            VtEndOffsetMs = _currentVtEntry.DurationMs,
            PrevToVtOverlapMs = 1200,
            VtToNextOverlapMs = 1200,
            VtFadeInMs = 100,
            VtFadeOutMs = 300,
            PrevFadeOutMs = 1000,
            NextFadeInMs = 200
        };
        _savedTransitionSnapshot = _workingTransition;

        _activeRecordingPath = _loadedSession?.ActiveFilePath ?? (_currentVtEntry.HasSavedVoiceTrack ? _currentVtEntry.FilePath : string.Empty);
        _recoverableDraftPath = string.Empty;
        _recordedDurationMs = _loadedSession?.DurationMs ?? (_currentVtEntry.HasSavedVoiceTrack ? _currentVtEntry.DurationMs : 0);
        _hasUnsavedTake = false;
        _micStage = 0;
        _autoEomTriggeredForCurrentStage = false;

        _isDistributionOverridden = _loadedSession?.IsDistributionOverridden ?? false;
        _destinationStation = string.IsNullOrWhiteSpace(_loadedSession?.DestinationStation) ? _stationName : _loadedSession!.DestinationStation;
        _distributionOverrideReason = _loadedSession?.DistributionOverrideReason ?? string.Empty;

        EmptyStatePanel.Visibility = Visibility.Collapsed;
        ProductionWorkspaceGrid.Visibility = Visibility.Visible;

        VtTitleBox.Text = string.IsNullOrWhiteSpace(_loadedSession?.Title) ? _currentVtEntry.Title : _loadedSession!.Title;
        HeaderPlaylistText.Text = $"Today (On-Air) • {(_store?.GetStationNow() ?? DateTime.Now):yyyy-MM-dd}";
        HeaderSubtitleText.Text = $"Editing Slot #{_currentVtEntry.Position} — {VtTitleBox.Text}";

        PopulateAdjacentAssetCards();
        PopulateDistributionUi();
        PopulateSegEditorFields();
        UpdateVersionSummaryUi();
        UpdatePrevNextButtonStates();

        bool hasExistingSaved = _loadedSession != null && !string.IsNullOrWhiteSpace(_loadedSession.ActiveFilePath) && File.Exists(_loadedSession.ActiveFilePath);
        SetState(hasExistingSaved ? VoiceTrackSessionState.Saved : VoiceTrackSessionState.Ready);
        RecordTimerText.Text = FormatClock(_recordedDurationMs);
        WorkflowFeedbackText.Text = hasExistingSaved
            ? $"Loaded saved Voice Track v{_loadedSession!.ActiveVersionNumber} ({FormatClock(_recordedDurationMs)}). Click PREVIEW or press Green Mic to record a new version."
            : "Ready. Press Green Mic (1/4) to cue final 10s of Pre-Cut before EOM.";

        if (_activeSlideUpPanel == "PLAYLIST")
            RefreshSlideUpPlaylistGrid();
    }

    private void PopulateAdjacentAssetCards()
    {
        if (_prevEntry != null)
        {
            PrevTitleText.Text = _prevEntry.Title;
            PrevArtistText.Text = string.IsNullOrWhiteSpace(_prevEntry.Artist) ? _prevEntry.CategoryName : _prevEntry.Artist;
            long dur = _prevMedia?.DurationMs > 0 ? _prevMedia.DurationMs : _prevEntry.DurationMs;
            long eom = ComputeSafeEomMs(_prevMedia, dur);
            _prevEomTargetMs = eom;
            PrevDurationText.Text = FormatMinSec(dur);
            PrevEomText.Text = FormatMinSec(eom);
            PrevWarningText.Visibility = Visibility.Collapsed;
            PlayPreCutCompletelyBtn.IsEnabled = !string.IsNullOrWhiteSpace(_prevEntry.FilePath) && File.Exists(_prevEntry.FilePath);
            PrevPlaybackClockText.Text = $"10s tail starts at {FormatMinSec(Math.Max(0, eom - 10_000))}";
        }
        else
        {
            _prevEomTargetMs = 0;
            PrevTitleText.Text = "(No preceding asset)";
            PrevArtistText.Text = "First item in playlist";
            PrevDurationText.Text = "00:00";
            PrevEomText.Text = "00:00";
            PrevWarningText.Visibility = Visibility.Visible;
            PlayPreCutCompletelyBtn.IsEnabled = false;
            PrevPlaybackClockText.Text = "Press Green Mic to record directly";
        }

        if (_nextEntry != null)
        {
            NextTitleText.Text = _nextEntry.Title;
            NextArtistText.Text = string.IsNullOrWhiteSpace(_nextEntry.Artist) ? _nextEntry.CategoryName : _nextEntry.Artist;
            long dur = _nextMedia?.DurationMs > 0 ? _nextMedia.DurationMs : _nextEntry.DurationMs;
            long intro = _nextMedia?.IntroMs ?? 0;
            NextDurationText.Text = FormatMinSec(dur);
            NextIntroText.Text = FormatMinSec(intro);
            NextWarningText.Visibility = Visibility.Collapsed;
        }
        else
        {
            NextTitleText.Text = "(No following asset)";
            NextArtistText.Text = "Last item in playlist";
            NextDurationText.Text = "00:00";
            NextIntroText.Text = "00:00";
            NextWarningText.Visibility = Visibility.Visible;
        }
    }

    private static long ComputeSafeEomMs(MediaItemDto? media, long durationMs)
    {
        if (durationMs <= 0) return 0;
        if (media != null && media.EomMs > 0 && media.EomMs <= durationMs) return media.EomMs;
        if (media != null && media.CueOutMs > 0 && media.CueOutMs <= durationMs) return media.CueOutMs;
        return Math.Max(0, durationMs - 800);
    }

    // ================= 4-STAGE GREEN MICROPHONE WORKFLOW =================

    private async void GreenMicButton_Click(object sender, RoutedEventArgs e)
    {
        if (_client == null || _currentVtEntry == null) return;

        // If re-recording an already saved VT, confirm versioned re-record
        if (_micStage == 0 && _state == VoiceTrackSessionState.Saved)
        {
            var confirm = MessageBox.Show(
                $"This Voice Track already has a saved recording (v{_loadedSession?.ActiveVersionNumber ?? 1}).\nRecord a new version? Previous versions will remain preserved in version history.",
                "Confirm Versioned Re-Recording",
                MessageBoxButton.YesNo,
                MessageBoxImage.Question);
            if (confirm != MessageBoxResult.Yes) return;
        }

        try
        {
            if (_micStage == 0)
            {
                // PRESS 1: Play final 10s of preceding asset before EOM (or start recording directly if no preceding asset)
                if (_prevEntry != null && !string.IsNullOrWhiteSpace(_prevEntry.FilePath) && File.Exists(_prevEntry.FilePath))
                {
                    SetState(VoiceTrackSessionState.Starting);
                    long dur = _prevMedia?.DurationMs > 0 ? _prevMedia.DurationMs : _prevEntry.DurationMs;
                    long eom = ComputeSafeEomMs(_prevMedia, dur);
                    _prevEomTargetMs = eom;
                    long startAtMs = Math.Max(0, eom - 10_000);

                    _autoEomTriggeredForCurrentStage = false;
                    await _client.StartPrelistenAsync(_prevEntry.MediaId, startAtMs);
                    _micStage = 1;
                    SetState(VoiceTrackSessionState.PlayingPreviousAsset);
                    WorkflowFeedbackText.Text = $"Playing Pre-Cut final 10s (from {FormatMinSec(startAtMs)} to EOM {FormatMinSec(eom)}). Press Mic again or wait for EOM to auto-record.";
                }
                else
                {
                    await StartRecordingStageAsync(triggeredByAutoEom: false);
                }
            }
            else if (_micStage == 1)
            {
                // PRESS 2: Start recording manually before EOM
                _autoEomTriggeredForCurrentStage = true;
                await StartRecordingStageAsync(triggeredByAutoEom: false);
            }
            else if (_micStage == 2)
            {
                // PRESS 3: Start following asset playback while continuing VT recording
                _micStage = 3;
                if (_nextEntry != null && !string.IsNullOrWhiteSpace(_nextEntry.FilePath) && File.Exists(_nextEntry.FilePath))
                {
                    await _client.StartPrelistenAsync(_nextEntry.MediaId, _nextMedia?.CueInMs ?? 0);
                    SetState(VoiceTrackSessionState.PlayingFollowingAsset);
                    WorkflowFeedbackText.Text = $"Playing Post-Cut '{_nextEntry.Title}' while recording continues. Press Mic (4/4) to stop & finalize.";
                }
                else
                {
                    SetState(VoiceTrackSessionState.PlayingFollowingAsset);
                    WorkflowFeedbackText.Text = "No Post-Cut asset available — recording continues. Press Mic (4/4) to stop & finalize.";
                }
            }
            else if (_micStage == 3)
            {
                // PRESS 4: Stop recording, finalize WAV, mark Completed (NOT saved yet)
                await FinalizeRecordingStageAsync();
            }
        }
        catch (Exception ex)
        {
            SetState(VoiceTrackSessionState.Failed);
            WorkflowFeedbackText.Text = $"⚠ Recording workflow error: {ex.Message}";
        }
    }

    private async Task TriggerAutomaticEomRecordingStartAsync(long elapsedMs)
    {
        if (_client == null || _micStage != 1) return;
        await _client.LogVoiceTrackEventAsync(
            "VOICE_TRACK_AUTO_EOM_START",
            $"Automatic EOM recording trigger fired at {elapsedMs} ms (target EOM {_prevEomTargetMs} ms) for entry '{_currentVtEntry?.Title}'",
            _currentVtEntry?.Id ?? "");
        await StartRecordingStageAsync(triggeredByAutoEom: true);
    }

    private async Task StartRecordingStageAsync(bool triggeredByAutoEom)
    {
        if (_client == null) return;
        int deviceIdx = MicInputCombo.SelectedItem is AudioInputDeviceDto dev ? dev.DeviceIndex : 0;
        var status = await _client.StartRecordingAsync(deviceIdx, armedOnly: false, armedThresholdDb: -30.0, chaseEnabled: false);
        if (status == null || !string.IsNullOrWhiteSpace(status.ErrorMessage))
        {
            SetState(VoiceTrackSessionState.Failed);
            WorkflowFeedbackText.Text = $"⚠ Cannot start microphone recording: {status?.ErrorMessage ?? "No capture device available."}";
            _micStage = 0;
            return;
        }

        _micStage = 2;
        _recordedDurationMs = 0;
        _meterPollTimer.Start();
        SetState(VoiceTrackSessionState.Recording);
        WorkflowFeedbackText.Text = triggeredByAutoEom
            ? "● RECORDING (Auto-triggered at Pre-Cut EOM) — Press Mic (3/4) to fire Post-Cut."
            : "● RECORDING LIVE — Press Mic (3/4) to start Following Asset.";
    }

    private async Task FinalizeRecordingStageAsync()
    {
        if (_client == null) return;
        _meterPollTimer.Stop();
        var stopStatus = await _client.StopRecordingAsync();
        try { await _client.StopPrelistenAsync(); } catch { }

        _micStage = 0;
        MicMeterLeft.Value = 0;
        MicMeterRight.Value = 0;
        ClipIndicatorText.Visibility = Visibility.Collapsed;

        string path = stopStatus?.StagingFilePath ?? string.Empty;
        long durMs = stopStatus?.RecordedDurationMs ?? 0;

        if (string.IsNullOrWhiteSpace(path) || !File.Exists(path) || durMs <= 0)
        {
            SetState(VoiceTrackSessionState.Failed);
            WorkflowFeedbackText.Text = "⚠ Finalized recording was empty (0 ms). Check microphone input and retry.";
            return;
        }

        _activeRecordingPath = path;
        _recoverableDraftPath = path;
        _recordedDurationMs = durMs;
        _hasUnsavedTake = true;
        _workingTransition = _workingTransition with { VtStartOffsetMs = 0, VtEndOffsetMs = durMs };
        PopulateSegEditorFields();

        RecordTimerText.Text = FormatClock(durMs);
        SetState(VoiceTrackSessionState.Completed);
        WorkflowFeedbackText.Text = $"✔ Take completed ({FormatClock(durMs)}) — UNSAVED. Preview, adjust SEG, or click SAVE VT.";
    }

    private async void MeterPollTimer_Tick(object? sender, EventArgs e)
    {
        if (_client == null) return;
        try
        {
            var rec = await _client.GetRecorderStatusAsync();
            if (rec == null) return;
            _recordedDurationMs = rec.RecordedDurationMs;
            RecordTimerText.Text = FormatClock(rec.RecordedDurationMs);
            MicMeterLeft.Value = DbToPercent(rec.LeftPeakDb);
            MicMeterRight.Value = DbToPercent(rec.RightPeakDb);
            InputPeakDbText.Text = $"MIC L/R: {rec.LeftPeakDb:F1} / {rec.RightPeakDb:F1} dBFS";
            ClipIndicatorText.Visibility = rec.IsClipping ? Visibility.Visible : Visibility.Collapsed;
        }
        catch { }
    }

    private async void StopRestartBtn_Click(object sender, RoutedEventArgs e)
    {
        await StopActiveCaptureOrPreviewInternalAsync(preserveDraft: true);
        _micStage = 0;
        _autoEomTriggeredForCurrentStage = false;
        SetState(HasPlayableTake() ? VoiceTrackSessionState.Completed : VoiceTrackSessionState.Ready);
        WorkflowFeedbackText.Text = !string.IsNullOrWhiteSpace(_recoverableDraftPath) && File.Exists(_recoverableDraftPath)
            ? $"Stopped & reset. Recoverable draft preserved ({FormatClock(_recordedDurationMs)})."
            : "Stopped & reset. Ready to record.";
    }

    private async Task StopActiveCaptureOrPreviewInternalAsync(bool preserveDraft)
    {
        _meterPollTimer.Stop();
        if (_client == null) return;

        if (_state is VoiceTrackSessionState.Recording or VoiceTrackSessionState.PlayingFollowingAsset)
        {
            try
            {
                var stopRes = await _client.StopRecordingAsync();
                if (preserveDraft && stopRes != null && !string.IsNullOrWhiteSpace(stopRes.StagingFilePath) && File.Exists(stopRes.StagingFilePath) && stopRes.RecordedDurationMs > 0)
                {
                    _recoverableDraftPath = stopRes.StagingFilePath;
                    _activeRecordingPath = stopRes.StagingFilePath;
                    _recordedDurationMs = stopRes.RecordedDurationMs;
                    _hasUnsavedTake = true;
                }
            }
            catch { }
        }

        try { await _client.StopPrelistenAsync(); } catch { }
        MicMeterLeft.Value = 0;
        MicMeterRight.Value = 0;
        ClipIndicatorText.Visibility = Visibility.Collapsed;
        BluePreviewBtnText.Text = "PREVIEW";
    }

    private async void BluePreviewBtn_Click(object sender, RoutedEventArgs e)
    {
        if (_client == null) return;
        if (_state == VoiceTrackSessionState.Previewing)
        {
            var stopped = await _client.StopPrelistenAsync();
            if (stopped != null) _store?.UpdatePrelistenStatus(stopped);
            BluePreviewBtnText.Text = "PREVIEW";
            SetState(_hasUnsavedTake ? VoiceTrackSessionState.Completed : VoiceTrackSessionState.Saved);
            WorkflowFeedbackText.Text = "Preview stopped.";
            return;
        }

        if (!HasPlayableTake())
        {
            WorkflowFeedbackText.Text = "⚠ No completed voice-track recording available to preview.";
            return;
        }

        var res = await _client.StartPrelistenFileAsync(_activeRecordingPath, VtTitleBox.Text.Trim(), _recordedDurationMs, _workingTransition.VtStartOffsetMs);
        if (res != null)
        {
            _store?.UpdatePrelistenStatus(res);
            SetState(VoiceTrackSessionState.Previewing);
            BluePreviewBtnText.Text = "STOP PFL";
            WorkflowFeedbackText.Text = $"🎧 Previewing '{VtTitleBox.Text.Trim()}' on isolated PFL/Cue output (On-Air untouched).";
        }
    }

    internal void StageRecordedTakeForTest(string filePath, long durationMs)
    {
        _activeRecordingPath = filePath;
        _recordedDurationMs = durationMs;
        _hasUnsavedTake = true;
        SetState(VoiceTrackSessionState.Completed);
    }

    internal Task<bool> TriggerSaveForTestAsync() => SaveCurrentVoiceTrackAsync();

    private async void PlayPreCutCompletelyBtn_Click(object sender, RoutedEventArgs e)
    {
        if (_client == null || _prevEntry == null) return;
        if (string.IsNullOrWhiteSpace(_prevEntry.FilePath) || !File.Exists(_prevEntry.FilePath))
        {
            WorkflowFeedbackText.Text = "⚠ Pre-Cut audio file is missing.";
            return;
        }

        _autoEomTriggeredForCurrentStage = false;
        long dur = _prevMedia?.DurationMs > 0 ? _prevMedia.DurationMs : _prevEntry.DurationMs;
        _prevEomTargetMs = ComputeSafeEomMs(_prevMedia, dur);
        await _client.StartPrelistenAsync(_prevEntry.MediaId, 0);
        _micStage = 1;
        SetState(VoiceTrackSessionState.PlayingPreviousAsset);
        WorkflowFeedbackText.Text = $"▶ Playing full Pre-Cut '{_prevEntry.Title}' from 00:00 (music bed mode). Press Green Mic anytime or wait for EOM to record.";
    }

    // ================= SAVE, PREVIOUS & NEXT =================

    private async Task<bool> SaveCurrentVoiceTrackAsync()
    {
        if (_client == null || _currentVtEntry == null) return false;
        if (!HasPlayableTake())
        {
            WorkflowFeedbackText.Text = "⚠ Cannot save: record a valid voice track first.";
            return false;
        }

        SetState(VoiceTrackSessionState.Saving);
        var req = new SaveVoiceTrackRequestDto
        {
            PlaylistEntryId = _currentVtEntry.Id,
            PlaylistName = "Today (On-Air)",
            StationName = _stationName,
            Title = string.IsNullOrWhiteSpace(VtTitleBox.Text) ? _currentVtEntry.Title : VtTitleBox.Text.Trim(),
            StagingFilePath = _activeRecordingPath,
            DurationMs = _recordedDurationMs,
            PreviousMediaId = _prevEntry?.MediaId,
            FollowingMediaId = _nextEntry?.MediaId,
            DestinationStation = _destinationStation,
            IsDistributionOverridden = _isDistributionOverridden,
            DistributionOverrideReason = _distributionOverrideReason,
            Transition = _workingTransition,
            OperatedBy = "STUDIO_OP",
            Role = _currentRole,
            Notes = _isDistributionOverridden ? $"Override: {_distributionOverrideReason}" : ""
        };

        var result = await _client.SaveVoiceTrackAsync(req);
        if (result == null || !result.Ok || result.Session == null)
        {
            SetState(VoiceTrackSessionState.Failed);
            WorkflowFeedbackText.Text = $"⚠ Save failed: {result?.Message ?? "Unknown error."}";
            return false;
        }

        _loadedSession = result.Session;
        _activeRecordingPath = result.Session.ActiveFilePath ?? _activeRecordingPath;
        _savedTransitionSnapshot = result.Session.Transition;
        _hasUnsavedTake = false;
        SetState(VoiceTrackSessionState.Saved);
        UpdateVersionSummaryUi();
        PopulateDistributionUi();

        ShowSavedNotification("Successfully saved VT entry.");
        WorkflowFeedbackText.Text = $"✔ Saved v{result.Session.ActiveVersionNumber} • {result.Session.DistributionMessage}";
        StatusMessageChanged?.Invoke($"Successfully saved VT entry '{result.Session.Title}' (v{result.Session.ActiveVersionNumber}).");
        if (_store != null)
            await Task.WhenAll(_store.RefreshQueueAsync(), _store.RefreshMediaAsync());
        VoiceTrackSaved?.Invoke(result.Session);
        return true;
    }

    private async void SaveVtBtn_Click(object sender, RoutedEventArgs e)
    {
        await SaveCurrentVoiceTrackAsync();
    }

    private async void NextVtBtn_Click(object sender, RoutedEventArgs e)
    {
        if (_hasUnsavedTake)
        {
            bool saved = await SaveCurrentVoiceTrackAsync();
            if (!saved) return; // Never advance if save failed!
        }

        var vts = _liveQueue.Where(q => q.IsVoiceTrack).ToList();
        if (vts.Count == 0)
        {
            WorkflowFeedbackText.Text = "No Voice Track entries exist in the active playlist.";
            return;
        }

        int curIdx = _currentVtEntry != null ? vts.FindIndex(v => v.Id == _currentVtEntry.Id) : -1;
        if (curIdx + 1 >= vts.Count)
        {
            WorkflowFeedbackText.Text = "Already at the last Voice Track entry in this playlist.";
            return;
        }

        await LoadVoiceTrackEntryAsync(vts[curIdx + 1].Id, _liveQueue);
    }

    private async Task<bool> ConfirmUnsavedTakeBeforeSwitchAsync()
    {
        if (!_hasUnsavedTake) return true;
        var choice = MessageBox.Show(
            "You have an unsaved Voice Track take or transition edit.\n\n• Click YES to save before switching.\n• Click NO to discard unsaved changes.\n• Click CANCEL to stay on this slot.",
            "Unsaved Voice Track Changes",
            MessageBoxButton.YesNoCancel,
            MessageBoxImage.Warning,
            MessageBoxResult.Yes);

        if (choice == MessageBoxResult.Cancel) return false;
        if (choice == MessageBoxResult.Yes) return await SaveCurrentVoiceTrackAsync();
        return true;
    }

    private async void PrevVtBtn_Click(object sender, RoutedEventArgs e)
    {
        if (!await ConfirmUnsavedTakeBeforeSwitchAsync()) return;

        var vts = _liveQueue.Where(q => q.IsVoiceTrack).ToList();
        if (vts.Count == 0)
        {
            WorkflowFeedbackText.Text = "No Voice Track entries exist in the active playlist.";
            return;
        }

        int curIdx = _currentVtEntry != null ? vts.FindIndex(v => v.Id == _currentVtEntry.Id) : vts.Count;
        if (curIdx - 1 < 0)
        {
            WorkflowFeedbackText.Text = "Already at the first Voice Track entry in this playlist.";
            return;
        }

        await LoadVoiceTrackEntryAsync(vts[curIdx - 1].Id, _liveQueue);
    }

    private async void EmptyLoadFirstVtBtn_Click(object sender, RoutedEventArgs e)
    {
        if (_client == null) return;
        _liveQueue = _store is { LiveQueue.Count: > 0 }
            ? _store.LiveQueue.ToList()
            : await _client.GetQueueAsync();
        var firstVt = _liveQueue.FirstOrDefault(q => q.IsVoiceTrack);
        if (firstVt == null)
        {
            WorkflowFeedbackText.Text = "No Voice Track slots found in the live playlist. Use '🎙 INSERT VT' in the Playlist widget first.";
            StatusMessageChanged?.Invoke("No Voice Track slots found in the live playlist — insert one in Playlist first.");
            ToggleSlideUpPanel("PLAYLIST");
            return;
        }
        await LoadVoiceTrackEntryAsync(firstVt.Id, _liveQueue);
    }

    private async void InsertNewVtSlotBtn_Click(object sender, RoutedEventArgs e)
    {
        if (_store == null) return;
        var res = await _store.ExecuteRundownCommandAsync(new RundownCommandRequestDto
        {
            Command = RundownCommandType.Insert,
            IsVoiceTrack = true,
            Source = PlaybackSourceType.LiveAssistManual,
            PositionMode = RundownInsertPositionMode.End,
            OperatedBy = "VOICE_TRACKER"
        });
        if (!res.Ok || res.AffectedItemIds.Count == 0)
        {
            WorkflowFeedbackText.Text = $"⚠ {res.Message}";
            StatusMessageChanged?.Invoke($"⚠ {res.Message}");
            return;
        }

        _liveQueue = res.Snapshot?.UpcomingQueue?.ToList() ?? _store.LiveQueue.ToList();
        CloseSlideUpOverlay();
        await LoadVoiceTrackEntryAsync(res.AffectedItemIds[0], _liveQueue);
        StatusMessageChanged?.Invoke("✔ Created and loaded a new Voice Track slot.");
    }

    private void BrowseVtAudioLibraryBtn_Click(object sender, RoutedEventArgs e)
    {
        if (_store == null) return;
        var win = new Window
        {
            Title = "Universal Media Browser — Voice Track Library Picker",
            Width = 860,
            Height = 580,
            MinWidth = 660,
            MinHeight = 440,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            Owner = Window.GetWindow(this),
            Background = new SolidColorBrush(Color.FromRgb(11, 17, 28)),
            Foreground = Brushes.White
        };

        var root = new Grid { Margin = new Thickness(12) };
        root.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });

        var browser = new BroadcastMediaBrowserControl();
        browser.AttachStateStore(_store);
        browser.ConfigurePickerMode(
            isPickerMode: true,
            defaultCategoryFilterId: (int)MediaCategoryType.VoiceTracks,
            defaultImportCategoryId: (int)MediaCategoryType.VoiceTracks,
            headerLabel: "VOICE TRACK AUDIO BROWSER");
        browser.CueAssetRequested += async asset =>
        {
            if (CueFileRequested != null && !string.IsNullOrWhiteSpace(asset.FilePath))
                await CueFileRequested.Invoke(asset.FilePath, asset.Title, asset.DurationMs);
        };
        Grid.SetRow(browser, 0);

        async Task InsertVtMediaAndLoadAsync(IReadOnlyList<MediaItemDto> chosen)
        {
            if (chosen.Count == 0) return;
            var res = await _store.ExecuteRundownCommandAsync(new RundownCommandRequestDto
            {
                Command = RundownCommandType.Insert,
                MediaId = chosen[0].Id,
                IsVoiceTrack = true,
                Source = PlaybackSourceType.LiveAssistManual,
                PositionMode = RundownInsertPositionMode.End,
                OperatedBy = "VOICE_TRACKER"
            });
            if (!res.Ok || res.AffectedItemIds.Count == 0)
            {
                WorkflowFeedbackText.Text = $"⚠ {res.Message}";
                return;
            }
            _liveQueue = res.Snapshot?.UpcomingQueue?.ToList() ?? _store.LiveQueue.ToList();
            win.Close();
            CloseSlideUpOverlay();
            await LoadVoiceTrackEntryAsync(res.AffectedItemIds[0], _liveQueue);
            StatusMessageChanged?.Invoke($"✔ Inserted '{chosen[0].Title}' into rundown as a Voice Track.");
        }

        browser.AssetsActivatedRequested += InsertVtMediaAndLoadAsync;

        var footer = new DockPanel { Margin = new Thickness(0, 8, 0, 0) };
        var btns = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right };
        DockPanel.SetDock(btns, Dock.Right);
        var insertBtn = new Button { Content = "🎙 Insert & Open in Voice Tracker", Padding = new Thickness(14, 6, 14, 6), Margin = new Thickness(0, 0, 8, 0), Background = new SolidColorBrush(Color.FromRgb(22, 163, 74)), Foreground = Brushes.White, IsDefault = true };
        var cancelBtn = new Button { Content = "Cancel", Padding = new Thickness(12, 6, 12, 6), IsCancel = true, Background = new SolidColorBrush(Color.FromRgb(30, 41, 59)), Foreground = Brushes.White };
        insertBtn.Click += async (_, _) => await InsertVtMediaAndLoadAsync(browser.SelectedAssetsOrdered);
        cancelBtn.Click += (_, _) => win.Close();
        btns.Children.Add(insertBtn);
        btns.Children.Add(cancelBtn);

        footer.Children.Add(btns);
        footer.Children.Add(new TextBlock { Text = "Audition with PFL or double-click any track to insert into today's rundown.", Foreground = new SolidColorBrush(Color.FromRgb(148, 163, 184)), FontSize = 11, VerticalAlignment = VerticalAlignment.Center });
        Grid.SetRow(footer, 1);

        root.Children.Add(browser);
        root.Children.Add(footer);
        win.Content = root;
        win.Show();
        browser.FocusSearchBox();
    }

    // ================= NON-DESTRUCTIVE SLIDE-UP PANELS =================

    private void ToggleSlideUpPanel(string panelKey)
    {
        if (_activeSlideUpPanel == panelKey && SlideUpOverlay.Visibility == Visibility.Visible)
        {
            CloseSlideUpOverlay();
            return;
        }

        _activeSlideUpPanel = panelKey;
        SlideUpCartwallHost.Visibility = panelKey == "CARTWALL" ? Visibility.Visible : Visibility.Collapsed;
        SlideUpPlaylistHost.Visibility = panelKey == "PLAYLIST" ? Visibility.Visible : Visibility.Collapsed;
        SlideUpSegHost.Visibility = panelKey == "SEG" ? Visibility.Visible : Visibility.Collapsed;
        SlideUpDistributionHost.Visibility = panelKey == "DIST" ? Visibility.Visible : Visibility.Collapsed;

        SlideUpTitleText.Text = panelKey switch
        {
            "CARTWALL" => "▦ CARTWALL (HOTKEYS) — Session Preserved",
            "PLAYLIST" => "☰ FULL STATION PLAYLIST — Session Preserved",
            "SEG" => "⤳ SEGUE TRANSITION EDITOR — Non-Destructive Trim & Overlap",
            "DIST" => "📡 VOICE TRACK DISTRIBUTION CONTROL",
            _ => "PANEL"
        };

        if (panelKey == "CARTWALL") _ = EmbeddedCartwallWidget.RefreshAsync();
        else if (panelKey == "PLAYLIST") RefreshSlideUpPlaylistGrid();
        else if (panelKey == "SEG") PopulateSegEditorFields();
        else if (panelKey == "DIST") PopulateDistributionUi();

        SlideUpOverlay.Visibility = Visibility.Visible;
    }

    private void CloseSlideUpOverlay()
    {
        SlideUpOverlay.Visibility = Visibility.Collapsed;
        _activeSlideUpPanel = null;
    }

    private void CloseSlideUpBtn_Click(object sender, RoutedEventArgs e) => CloseSlideUpOverlay();
    private void ToggleCartwallPanelBtn_Click(object sender, RoutedEventArgs e) => ToggleSlideUpPanel("CARTWALL");
    private void TogglePlaylistPanelBtn_Click(object sender, RoutedEventArgs e) => ToggleSlideUpPanel("PLAYLIST");
    private void ToggleSegPanelBtn_Click(object sender, RoutedEventArgs e) => ToggleSlideUpPanel("SEG");
    private void ToggleDistPanelBtn_Click(object sender, RoutedEventArgs e) => ToggleSlideUpPanel("DIST");

    private void RefreshSlideUpPlaylistGrid()
    {
        var rows = _liveQueue.Select(q =>
        {
            string hl = "";
            string rl = q.IsVoiceTrack ? "VT SLOT" : q.CategoryName;
            if (_currentVtEntry != null && q.Id == _currentVtEntry.Id) { hl = "VT"; rl = "▶ ACTIVE VT"; }
            else if (_prevEntry != null && q.Id == _prevEntry.Id) { hl = "PREV"; rl = "1. PRE-CUT"; }
            else if (_nextEntry != null && q.Id == _nextEntry.Id) { hl = "NEXT"; rl = "3. POST-CUT"; }

            return new VoiceTrackerPlaylistRow
            {
                QueueItemId = q.Id,
                Position = q.Position,
                RoleHighlight = hl,
                RoleLabel = rl,
                Title = q.Title,
                Artist = q.Artist,
                FormattedDuration = q.FormattedDuration,
                VtStateLabel = q.IsVoiceTrack ? (q.HasSavedVoiceTrack ? "✔ SAVED" : "● UNRECORDED") : q.Status.ToString(),
                IsVoiceTrack = q.IsVoiceTrack
            };
        }).ToList();
        SlideUpPlaylistGrid.ItemsSource = rows;
    }

    private async void SlideUpPlaylistGrid_MouseDoubleClick(object sender, MouseButtonEventArgs e)
    {
        if (SlideUpPlaylistGrid.SelectedItem is VoiceTrackerPlaylistRow row && row.IsVoiceTrack)
        {
            if (_currentVtEntry != null && row.QueueItemId == _currentVtEntry.Id)
            {
                CloseSlideUpOverlay();
                return;
            }
            if (!await ConfirmUnsavedTakeBeforeSwitchAsync()) return;
            CloseSlideUpOverlay();
            await LoadVoiceTrackEntryAsync(row.QueueItemId, _liveQueue);
        }
    }

    // ================= SEGUE TRANSITION EDITOR (VISUAL 3-TRACK WAVEFORM) =================

    private void PopulateSegEditorFields()
    {
        SegVtStartBox.Text = _workingTransition.VtStartOffsetMs.ToString();
        SegVtEndBox.Text = (_workingTransition.VtEndOffsetMs > 0 ? _workingTransition.VtEndOffsetMs : _recordedDurationMs).ToString();
        SegPrevToVtBox.Text = _workingTransition.PrevToVtOverlapMs.ToString();
        SegVtToNextBox.Text = _workingTransition.VtToNextOverlapMs.ToString();
        SegVtFadeInBox.Text = _workingTransition.VtFadeInMs.ToString();
        SegVtFadeOutBox.Text = _workingTransition.VtFadeOutMs.ToString();
        SegPrevFadeOutBox.Text = _workingTransition.PrevFadeOutMs.ToString();
        SegNextFadeInBox.Text = _workingTransition.NextFadeInMs.ToString();
        _ = LoadSegueWaveformsAndRenderAsync();
    }

    private async Task LoadSegueWaveformsAndRenderAsync()
    {
        if (_client == null) return;
        try
        {
            if (_prevEntry != null)
            {
                var wf = await _client.GetMediaWaveformAsync(_prevEntry.MediaId, 90);
                _prevPeaks = wf?.Peaks ?? Array.Empty<double>();
            }
            else _prevPeaks = Array.Empty<double>();

            if (_loadedSession?.ActiveMediaId != null)
            {
                var wf = await _client.GetMediaWaveformAsync(_loadedSession.ActiveMediaId, 110);
                _vtPeaks = wf?.Peaks ?? Array.Empty<double>();
            }
            else if (!string.IsNullOrWhiteSpace(_activeRecordingPath) && File.Exists(_activeRecordingPath))
            {
                _vtPeaks = ExtractLocalWavPeaks(_activeRecordingPath, 110);
            }
            else _vtPeaks = Array.Empty<double>();

            if (_nextEntry != null)
            {
                var wf = await _client.GetMediaWaveformAsync(_nextEntry.MediaId, 90);
                _nextPeaks = wf?.Peaks ?? Array.Empty<double>();
            }
            else _nextPeaks = Array.Empty<double>();
        }
        catch { }
        RenderThreeTrackSegueCanvas();
    }

    private void SegueWaveformCanvas_SizeChanged(object sender, SizeChangedEventArgs e) => RenderThreeTrackSegueCanvas();
    private void SegParamBox_TextChanged(object sender, TextChangedEventArgs e)
    {
        if (IsLoaded && SlideUpSegHost?.Visibility == Visibility.Visible)
            RenderThreeTrackSegueCanvas();
    }

    private void RenderThreeTrackSegueCanvas()
    {
        if (SegueWaveformCanvas == null) return;
        SegueWaveformCanvas.Children.Clear();
        double w = SegueWaveformCanvas.ActualWidth;
        double h = SegueWaveformCanvas.ActualHeight;
        if (w < 40 || h < 30) return;

        long.TryParse(SegPrevToVtBox?.Text, out long prevOverlapMs);
        long.TryParse(SegVtToNextBox?.Text, out long nextOverlapMs);
        long vtDurMs = Math.Max(3000, _recordedDurationMs > 0 ? _recordedDurationMs : 8000);
        const long tailMs = 6000;
        const long introMs = 6000;
        long totalWindowMs = Math.Max(6000, tailMs + vtDurMs + introMs - Math.Clamp(prevOverlapMs, 0, tailMs) - Math.Clamp(nextOverlapMs, 0, introMs));

        double rowH = h / 3.0;
        double pxPerMs = w / totalWindowMs;

        // Track 1: Pre-Cut Tail (Amber)
        double prevStartX = 0;
        double prevW = tailMs * pxPerMs;
        DrawWaveformLane(prevStartX, 2, prevW, rowH - 4, _prevPeaks, Color.FromRgb(245, 158, 11), "1. PRE-CUT TAIL");

        // Track 2: Voice Track (Green) overlapping Pre-Cut by prevOverlapMs
        double vtStartX = Math.Max(0, (tailMs - Math.Clamp(prevOverlapMs, 0, tailMs)) * pxPerMs);
        double vtW = vtDurMs * pxPerMs;
        DrawWaveformLane(vtStartX, rowH + 2, vtW, rowH - 4, _vtPeaks, Color.FromRgb(34, 197, 94), "2. VOICE TRACK");

        // Track 3: Post-Cut Intro (Cyan) overlapping VT by nextOverlapMs
        double nextStartX = Math.Max(0, vtStartX + vtW - Math.Clamp(nextOverlapMs, 0, vtDurMs) * pxPerMs);
        double nextW = Math.Max(20, w - nextStartX);
        DrawWaveformLane(nextStartX, rowH * 2 + 2, nextW, rowH - 4, _nextPeaks, Color.FromRgb(56, 189, 248), "3. POST-CUT INTRO");
    }

    private void DrawWaveformLane(double x, double y, double width, double height, double[] peaks, Color color, string label)
    {
        if (width < 4 || height < 6) return;
        var bg = new System.Windows.Shapes.Rectangle
        {
            Width = width,
            Height = height,
            Fill = new SolidColorBrush(Color.FromArgb(42, color.R, color.G, color.B)),
            Stroke = new SolidColorBrush(Color.FromArgb(170, color.R, color.G, color.B)),
            StrokeThickness = 1,
            RadiusX = 3,
            RadiusY = 3
        };
        Canvas.SetLeft(bg, x);
        Canvas.SetTop(bg, y);
        SegueWaveformCanvas.Children.Add(bg);

        int barCount = peaks.Length > 0 ? Math.Min(peaks.Length, Math.Max(12, (int)(width / 3.5))) : 24;
        double step = width / Math.Max(1, barCount);
        double midY = y + height / 2.0;
        var barBrush = new SolidColorBrush(Color.FromArgb(215, color.R, color.G, color.B));

        for (int i = 0; i < barCount; i++)
        {
            double amp = peaks.Length > 0
                ? peaks[Math.Clamp((int)((double)i / barCount * peaks.Length), 0, peaks.Length - 1)]
                : 0.25 + 0.15 * Math.Sin(i * 0.7);
            double barH = Math.Max(2.0, amp * (height - 6));
            var line = new System.Windows.Shapes.Line
            {
                X1 = x + i * step + step * 0.5,
                X2 = x + i * step + step * 0.5,
                Y1 = midY - barH / 2.0,
                Y2 = midY + barH / 2.0,
                Stroke = barBrush,
                StrokeThickness = Math.Max(1.5, step * 0.55)
            };
            SegueWaveformCanvas.Children.Add(line);
        }

        var tb = new TextBlock
        {
            Text = label,
            FontSize = 8.5,
            FontWeight = FontWeights.Bold,
            Foreground = new SolidColorBrush(Colors.White),
            Background = new SolidColorBrush(Color.FromArgb(140, 8, 12, 18)),
            Padding = new Thickness(4, 0, 4, 0)
        };
        Canvas.SetLeft(tb, x + 4);
        Canvas.SetTop(tb, y + 2);
        SegueWaveformCanvas.Children.Add(tb);
    }

    private void SegApplyBtn_Click(object sender, RoutedEventArgs e)
    {
        long.TryParse(SegVtStartBox.Text, out long vs);
        long.TryParse(SegVtEndBox.Text, out long ve);
        long.TryParse(SegPrevToVtBox.Text, out long p2v);
        long.TryParse(SegVtToNextBox.Text, out long v2n);
        int.TryParse(SegVtFadeInBox.Text, out int vfi);
        int.TryParse(SegVtFadeOutBox.Text, out int vfo);
        int.TryParse(SegPrevFadeOutBox.Text, out int pfo);
        int.TryParse(SegNextFadeInBox.Text, out int nfi);

        _workingTransition = _workingTransition with
        {
            VtStartOffsetMs = Math.Max(0, vs),
            VtEndOffsetMs = Math.Max(0, ve),
            PrevToVtOverlapMs = Math.Clamp(p2v, 0, 15000),
            VtToNextOverlapMs = Math.Clamp(v2n, 0, 15000),
            VtFadeInMs = Math.Clamp(vfi, 0, 10000),
            VtFadeOutMs = Math.Clamp(vfo, 0, 10000),
            PrevFadeOutMs = Math.Clamp(pfo, 0, 10000),
            NextFadeInMs = Math.Clamp(nfi, 0, 10000)
        };
        _hasUnsavedTake = true;
        UpdateControlsForState();
        WorkflowFeedbackText.Text = $"✔ Applied segue transition (Prev→VT {_workingTransition.PrevToVtOverlapMs} ms, VT→Next {_workingTransition.VtToNextOverlapMs} ms). Click SAVE VT to persist.";
        CloseSlideUpOverlay();
    }

    private void SegRevertBtn_Click(object sender, RoutedEventArgs e)
    {
        _workingTransition = _savedTransitionSnapshot;
        PopulateSegEditorFields();
        WorkflowFeedbackText.Text = "↺ Reverted segue transition settings to last saved state.";
    }

    internal static double[] ExtractLocalWavPeaks(string filePath, int bins)
    {
        if (bins <= 0 || string.IsNullOrWhiteSpace(filePath) || !File.Exists(filePath))
            return Array.Empty<double>();
        try
        {
            using var fs = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            if (fs.Length <= 44) return Array.Empty<double>();
            // Skip standard 44-byte RIFF/WAVE header (or locate "data" chunk if present)
            using var br = new BinaryReader(fs);
            long dataOffset = 44;
            long dataLength = fs.Length - 44;
            if (fs.Length >= 12)
            {
                fs.Position = 12;
                while (fs.Position + 8 <= fs.Length)
                {
                    string chunkId = new string(br.ReadChars(4));
                    int chunkSize = br.ReadInt32();
                    if (chunkSize < 0) break;
                    if (chunkId == "data")
                    {
                        dataOffset = fs.Position;
                        dataLength = Math.Min(chunkSize, fs.Length - fs.Position);
                        break;
                    }
                    fs.Position = Math.Min(fs.Length, fs.Position + chunkSize + (chunkSize & 1));
                }
            }

            long totalSamples = dataLength / 2;
            if (totalSamples <= 0) return Array.Empty<double>();

            double[] peaks = new double[bins];
            long samplesPerBin = Math.Max(1, totalSamples / bins);
            byte[] buf = new byte[Math.Min(65536, Math.Max(2048, (int)Math.Min(int.MaxValue, samplesPerBin * 2)))];
            fs.Position = dataOffset;

            long sampleIdx = 0;
            long remaining = dataLength;
            while (remaining > 1)
            {
                int toRead = (int)Math.Min(buf.Length, remaining);
                toRead -= toRead & 1;
                int read = fs.Read(buf, 0, toRead);
                if (read < 2) break;
                remaining -= read;

                for (int i = 0; i + 1 < read; i += 2)
                {
                    short sample = BitConverter.ToInt16(buf, i);
                    double amp = Math.Abs(sample == short.MinValue ? 1.0 : sample / 32768.0);
                    int bin = (int)Math.Min(bins - 1, sampleIdx / samplesPerBin);
                    if (amp > peaks[bin]) peaks[bin] = amp;
                    sampleIdx++;
                }
            }
            return peaks;
        }
        catch
        {
            return Array.Empty<double>();
        }
    }

    private async void SegPreviewBtn_Click(object sender, RoutedEventArgs e)
    {
        if (_client == null || !HasPlayableTake()) return;

        long.TryParse(SegVtStartBox.Text, out long vs);
        long.TryParse(SegVtEndBox.Text, out long ve);
        long.TryParse(SegPrevToVtBox.Text, out long p2v);
        long.TryParse(SegVtToNextBox.Text, out long v2n);
        int.TryParse(SegVtFadeInBox.Text, out int vfi);
        int.TryParse(SegVtFadeOutBox.Text, out int vfo);
        int.TryParse(SegPrevFadeOutBox.Text, out int pfo);
        int.TryParse(SegNextFadeInBox.Text, out int nfi);

        var segueReq = new SeguePreviewRenderRequestDto
        {
            PrevFilePath = _prevMedia?.FilePath ?? _prevEntry?.FilePath,
            VtFilePath = _activeRecordingPath,
            NextFilePath = _nextMedia?.FilePath ?? _nextEntry?.FilePath,
            VtStartOffsetMs = Math.Max(0, vs),
            VtEndOffsetMs = Math.Max(0, ve),
            VtDurationMs = _recordedDurationMs,
            PrevToVtOverlapMs = Math.Clamp(p2v, 0, 15000),
            VtToNextOverlapMs = Math.Clamp(v2n, 0, 15000),
            PrevFadeOutMs = Math.Clamp(pfo, 0, 10000),
            VtFadeInMs = Math.Clamp(vfi, 0, 10000),
            VtFadeOutMs = Math.Clamp(vfo, 0, 10000),
            NextFadeInMs = Math.Clamp(nfi, 0, 10000),
            Title = $"SEG Preview: {VtTitleBox.Text.Trim()}"
        };

        var res = await _client.StartPrelistenSegueWithResultAsync(segueReq);
        if (!res.Ok)
        {
            // Graceful fallback to solo VT preview if 3-track file read failed
            res = await _client.StartPrelistenFileWithResultAsync(_activeRecordingPath, VtTitleBox.Text.Trim(), _recordedDurationMs, Math.Max(0, vs));
            if (!res.Ok)
            {
                WorkflowFeedbackText.Text = $"⚠ Preview failed: {res.Message}";
                return;
            }
        }

        if (res.Data != null) _store?.UpdatePrelistenStatus(res.Data);
        SetState(VoiceTrackSessionState.Previewing);
        BluePreviewBtnText.Text = "STOP PFL";
        WorkflowFeedbackText.Text = $"🎧 Previewing 3-track SEG on isolated PFL ({segueReq.PrevToVtOverlapMs} ms / {segueReq.VtToNextOverlapMs} ms)...";
    }

    // ================= DISTRIBUTION OVERRIDE =================

    private void PopulateDistributionUi()
    {
        DistOverrideCheck.IsChecked = _isDistributionOverridden;
        DistStationBox.Text = _destinationStation;
        DistReasonBox.Text = _distributionOverrideReason;
        DistStationBox.IsEnabled = _isDistributionOverridden;
        DistReasonBox.IsEnabled = _isDistributionOverridden;
        DistributionQuickText.Text = _isDistributionOverridden ? $"Dest: {_destinationStation} (Override)" : $"Dest: {_destinationStation}";

        if (_loadedSession != null)
            DistStatusSummaryText.Text = $"Status: {_loadedSession.DistributionStatus} — {_loadedSession.DistributionMessage}";
        else
            DistStatusSummaryText.Text = $"Default Station Distribution: '{_stationName}' (will distribute locally on Save).";
    }

    private void DistOverrideCheck_Changed(object sender, RoutedEventArgs e)
    {
        bool ovr = DistOverrideCheck.IsChecked == true;
        DistStationBox.IsEnabled = ovr;
        DistReasonBox.IsEnabled = ovr;
    }

    private async void DistApplyBtn_Click(object sender, RoutedEventArgs e)
    {
        bool ovr = DistOverrideCheck.IsChecked == true;
        if (ovr && _currentRole is not (UserRole.Administrator or UserRole.StationManager or UserRole.TrafficOperator or UserRole.TechnicalOperator))
        {
            MessageBox.Show("Permission denied: only authorized station staff can override distribution.", "Distribution Override", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        string dest = string.IsNullOrWhiteSpace(DistStationBox.Text) ? _stationName : DistStationBox.Text.Trim();
        string reason = DistReasonBox.Text.Trim();

        if (ovr)
        {
            var confirm = MessageBox.Show(
                $"Confirm distribution override to '{dest}'?\nThis action will be recorded in the station audit log.",
                "Confirm Distribution Override",
                MessageBoxButton.YesNo,
                MessageBoxImage.Warning);
            if (confirm != MessageBoxResult.Yes) return;
        }

        _isDistributionOverridden = ovr;
        _destinationStation = ovr ? dest : _stationName;
        _distributionOverrideReason = ovr ? reason : string.Empty;

        if (_client != null && _loadedSession != null)
        {
            var (ok, msg) = await _client.UpdateVoiceTrackDistributionAsync(_loadedSession.Id, _destinationStation, _isDistributionOverridden, _distributionOverrideReason, "STUDIO_OP", _currentRole);
            WorkflowFeedbackText.Text = ok ? $"📡 {msg}" : $"⚠ {msg}";
        }
        else
        {
            WorkflowFeedbackText.Text = $"📡 Distribution updated to '{_destinationStation}' (applied on Save).";
        }

        PopulateDistributionUi();
        CloseSlideUpOverlay();
    }

    // ================= STATE MACHINE & UI HELPERS =================

    private void SetState(VoiceTrackSessionState newState)
    {
        _state = newState;
        StateBadgeText.Text = newState switch
        {
            VoiceTrackSessionState.Empty => "EMPTY",
            VoiceTrackSessionState.Loaded => "LOADED",
            VoiceTrackSessionState.Ready => "READY",
            VoiceTrackSessionState.Starting => "STARTING",
            VoiceTrackSessionState.PlayingPreviousAsset => "PLAYING PRE-CUT",
            VoiceTrackSessionState.Recording => "● RECORDING",
            VoiceTrackSessionState.PlayingFollowingAsset => "● REC + POST-CUT",
            VoiceTrackSessionState.Completed => "COMPLETED (UNSAVED)",
            VoiceTrackSessionState.Previewing => "🎧 PREVIEWING",
            VoiceTrackSessionState.Saving => "SAVING...",
            VoiceTrackSessionState.Saved => "✔ SAVED",
            VoiceTrackSessionState.Failed => "⚠ FAILED",
            _ => newState.ToString().ToUpperInvariant()
        };

        (Color bg, Color bd, Color fg) = newState switch
        {
            VoiceTrackSessionState.Recording or VoiceTrackSessionState.PlayingFollowingAsset => (Color.FromRgb(127, 29, 29), Color.FromRgb(239, 68, 68), Color.FromRgb(254, 202, 202)),
            VoiceTrackSessionState.PlayingPreviousAsset => (Color.FromRgb(120, 53, 15), Color.FromRgb(245, 158, 11), Color.FromRgb(254, 243, 199)),
            VoiceTrackSessionState.Completed => (Color.FromRgb(30, 58, 138), Color.FromRgb(96, 165, 250), Color.FromRgb(219, 234, 254)),
            VoiceTrackSessionState.Saved => (Color.FromRgb(14, 74, 44), Color.FromRgb(34, 197, 94), Color.FromRgb(187, 247, 208)),
            VoiceTrackSessionState.Previewing => (Color.FromRgb(12, 74, 110), Color.FromRgb(56, 189, 248), Color.FromRgb(224, 242, 254)),
            VoiceTrackSessionState.Failed => (Color.FromRgb(127, 29, 29), Color.FromRgb(248, 113, 113), Color.FromRgb(254, 226, 226)),
            _ => (Color.FromRgb(30, 41, 59), Color.FromRgb(71, 85, 105), Color.FromRgb(203, 213, 225))
        };

        StateBadge.Background = new SolidColorBrush(bg);
        StateBadge.BorderBrush = new SolidColorBrush(bd);
        StateBadgeText.Foreground = new SolidColorBrush(fg);

        UpdateControlsForState();
    }

    private void UpdateControlsForState()
    {
        bool hasTake = HasPlayableTake();
        bool isBusy = _state is VoiceTrackSessionState.Recording or VoiceTrackSessionState.PlayingFollowingAsset or VoiceTrackSessionState.PlayingPreviousAsset or VoiceTrackSessionState.Saving;

        BluePreviewBtn.IsEnabled = hasTake && _state is not (VoiceTrackSessionState.Recording or VoiceTrackSessionState.PlayingFollowingAsset or VoiceTrackSessionState.Saving);
        PanelSegBtn.IsEnabled = hasTake;
        SaveVtBtn.IsEnabled = hasTake && !isBusy && (_hasUnsavedTake || _state == VoiceTrackSessionState.Completed);

        switch (_micStage)
        {
            case 0:
                StageLabelText.Text = "STAGE 1/4 • READY";
                GreenMicPrimaryText.Text = _prevEntry != null ? "START PRE-CUT (10s)" : "START RECORDING";
                GreenMicSubText.Text = _prevEntry != null ? "Press 1 of 4 • Plays final 10s before EOM" : "Press to start live Voice Track capture";
                break;
            case 1:
                StageLabelText.Text = "STAGE 2/4 • PRE-CUT PLAYING";
                GreenMicPrimaryText.Text = "RECORD VOICE TRACK NOW";
                GreenMicSubText.Text = "Press 2 of 4 • Or wait for automatic EOM start";
                break;
            case 2:
                StageLabelText.Text = "STAGE 3/4 • RECORDING LIVE";
                GreenMicPrimaryText.Text = "FIRE FOLLOWING ASSET";
                GreenMicSubText.Text = "Press 3 of 4 • Starts Post-Cut while recording";
                break;
            case 3:
                StageLabelText.Text = "STAGE 4/4 • FINALIZE";
                GreenMicPrimaryText.Text = "STOP & FINALIZE TAKE";
                GreenMicSubText.Text = "Press 4 of 4 • Completes take for Preview/Save";
                break;
        }
    }

    private void UpdateVersionSummaryUi()
    {
        if (_loadedSession != null && _loadedSession.ActiveVersionNumber > 0)
        {
            VersionBadge.Visibility = Visibility.Visible;
            VersionBadgeText.Text = $"v{_loadedSession.ActiveVersionNumber}";
            VersionHistorySummaryText.Text = $"Saved versions: {_loadedSession.Versions.Count} • Last saved {BroadcastDisplayHelper.FormatStationDateTime(_loadedSession.UpdatedAtUtc, _store, "HH:mm:ss")}";
        }
        else
        {
            VersionBadge.Visibility = Visibility.Collapsed;
            VersionHistorySummaryText.Text = "No saved versions yet";
        }
    }

    private void UpdatePrevNextButtonStates()
    {
        var vts = _liveQueue.Where(q => q.IsVoiceTrack).ToList();
        int curIdx = _currentVtEntry != null ? vts.FindIndex(v => v.Id == _currentVtEntry.Id) : -1;
        PrevVtBtn.IsEnabled = vts.Count > 0 && curIdx > 0;
        NextVtBtn.IsEnabled = vts.Count > 0 && (curIdx < 0 || curIdx + 1 < vts.Count);
    }

    private bool HasPlayableTake() =>
        !string.IsNullOrWhiteSpace(_activeRecordingPath) && File.Exists(_activeRecordingPath) && _recordedDurationMs > 0;

    private void ShowSavedNotification(string message)
    {
        SavedNotificationText.Text = message;
        SavedNotificationBanner.Visibility = Visibility.Visible;
        _notificationTimer.Stop();
        _notificationTimer.Start();
    }

    private void DismissNotificationBtn_Click(object sender, RoutedEventArgs e)
    {
        _notificationTimer.Stop();
        SavedNotificationBanner.Visibility = Visibility.Collapsed;
    }

    private static double DbToPercent(double db) => Math.Clamp((db + 60.0) / 60.0 * 100.0, 0.0, 100.0);
    private static string FormatMinSec(long ms) => TimeSpan.FromMilliseconds(Math.Max(0, ms)).ToString(@"mm\:ss");
    private static string FormatClock(long ms) => TimeSpan.FromMilliseconds(Math.Max(0, ms)).ToString(@"mm\:ss\.f");
}
