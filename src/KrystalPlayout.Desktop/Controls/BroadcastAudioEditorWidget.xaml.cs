using System.Globalization;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Shapes;
using System.Windows.Threading;
using Microsoft.Win32;
using KrystalPlayout.Shared;

namespace KrystalPlayout.Desktop.Controls;

public partial class BroadcastAudioEditorWidget : UserControl
{
    private StudioStateStore? _store;
    private StudioServiceClient? _client;
    private readonly DispatcherTimer _recorderPollTimer;
    private List<MediaCategoryDto> _categories = new();
    private MediaItemDto? _originalSnapshot;
    private MediaItemDto? _workingAsset;
    private List<RotatorMemberDto> _rotatorMembers = new();
    private List<RotatorMemberDto> _originalRotatorSnapshot = new();
    private bool _isNewUnsaved;
    private bool _isChaseOn;
    private bool _isPreviewing;
    private long _cursorMs;
    private string _hourlyRestrictionsJson = string.Empty;
    private string _stationName = "KRYSTAL 99.5 FM";

    public event Action<MediaItemDto>? AssetSaved;
    public event Action<MediaItemDto>? WaveformEditorRequested;

    public BroadcastAudioEditorWidget()
    {
        InitializeComponent();
        _recorderPollTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(100) };
        _recorderPollTimer.Tick += async (_, _) => await PollRecorderStatusAsync();
    }

    public void AttachServiceClient(StudioServiceClient client, string stationName = "KRYSTAL 99.5 FM")
    {
        _client = client;
        _stationName = stationName;
    }

    public void AttachStateStore(StudioStateStore store)
    {
        if (_store != null)
        {
            _store.TelemetryChanged -= OnStoreTelemetryChanged;
            _store.StationNameChanged -= OnStoreStationNameChanged;
        }

        _store = store;
        AttachServiceClient(store.Client, store.StationName);
        _store.TelemetryChanged += OnStoreTelemetryChanged;
        _store.StationNameChanged += OnStoreStationNameChanged;
    }

    private void OnStoreTelemetryChanged(PlaybackTelemetryDto t) =>
        Dispatcher.BeginInvoke(() => OnLiveTelemetryUpdated(t));

    private void OnStoreStationNameChanged(string stationName) =>
        Dispatcher.BeginInvoke(() => _stationName = stationName);

    public async Task RefreshEnvironmentAsync()
    {
        if (_client == null) return;
        try
        {
            _categories = await _client.GetMediaCategoriesAsync();
            DistCategoryCombo.ItemsSource = _categories;
            var inputs = await _client.GetAudioInputDevicesAsync();
            InputDeviceCombo.ItemsSource = inputs;
            if (inputs.Count > 0 && InputDeviceCombo.SelectedIndex < 0)
                InputDeviceCombo.SelectedIndex = 0;
        }
        catch { }
    }

    /// <summary>
    /// Updates real preview playback timer & stereo meters from SignalR telemetry when previewing.
    /// </summary>
    public void OnLiveTelemetryUpdated(PlaybackTelemetryDto t)
    {
        if (!_isPreviewing || t.Prelisten == null) return;
        if (t.Prelisten.Status == PlaybackStatus.Playing)
        {
            _cursorMs = t.Prelisten.ElapsedMs;
            TimerModeLabel.Text = "PREVIEWING (ISOLATED PFL)";
            TimerModeLabel.Foreground = new SolidColorBrush(Color.FromRgb(45, 212, 191));
            MainTimerText.Text = FormatPrecise(_cursorMs);
            TotalTimerText.Text = $" / {FormatPrecise(t.Prelisten.TotalDurationMs)}";
            UpdateMeters(t.Prelisten.LeftLevelDb, t.Prelisten.RightLevelDb, false);
            RedrawTimeline();
        }
        else if (_isPreviewing && t.Prelisten.Status == PlaybackStatus.Stopped)
        {
            _isPreviewing = false;
            TimerModeLabel.Text = "READY";
            TimerModeLabel.Foreground = new SolidColorBrush(Color.FromRgb(100, 116, 139));
            UpdateMeters(-96, -96, false);
        }
    }

    // ================= ENTRY POINTS: NEW (3 TYPES) & LOAD EXISTING =================
    public async Task StartNewAssetAsync(MediaAssetType assetType)
    {
        await RefreshEnvironmentAsync();
        _isNewUnsaved = true;
        _rotatorMembers = new List<RotatorMemberDto>();
        _originalRotatorSnapshot = new List<RotatorMemberDto>();
        _hourlyRestrictionsJson = string.Empty;
        _cursorMs = 0;

        _workingAsset = new MediaItemDto
        {
            Id = string.Empty,
            MediaNumber = string.Empty,
            Title = string.Empty,
            AssetType = assetType,
            CategoryId = 1,
            CategoryName = "Music",
            StationAssociationsJson = assetType == MediaAssetType.MultiStation ? $"{_stationName}" : string.Empty,
            DistributionStatus = assetType == MediaAssetType.MultiStation
                ? "Multi-Station Local (Leader/Follower Distribution Service Pending)"
                : "Local Station Ready",
            CreatedAtUtc = DateTime.UtcNow,
            UpdatedAtUtc = DateTime.UtcNow
        };
        _originalSnapshot = _workingAsset;
        PopulateUiFromWorkingAsset();
    }

    public async Task LoadExistingAssetAsync(string mediaId)
    {
        if (_client == null || string.IsNullOrWhiteSpace(mediaId)) return;
        await RefreshEnvironmentAsync();
        var loaded = await _client.GetMediaExtendedByIdAsync(mediaId);
        if (loaded == null)
        {
            EditorStatusFooter.Text = "⚠ Could not load selected media asset.";
            return;
        }
        _isNewUnsaved = false;
        _workingAsset = loaded;
        _originalSnapshot = loaded;
        _hourlyRestrictionsJson = loaded.HourlyRestrictionsJson;
        _cursorMs = loaded.CueInMs;
        _rotatorMembers = loaded.AssetType == MediaAssetType.Rotator
            ? await _client.GetRotatorMembersAsync(loaded.Id)
            : new List<RotatorMemberDto>();
        _originalRotatorSnapshot = _rotatorMembers.Select(m => m with { }).ToList();

        PopulateUiFromWorkingAsset();
    }

    private void PopulateUiFromWorkingAsset()
    {
        if (_workingAsset == null)
        {
            EditorEmptyOverlay.Visibility = Visibility.Visible;
            SaveBtn.IsEnabled = false;
            RevertBtn.IsEnabled = false;
            return;
        }

        EditorEmptyOverlay.Visibility = Visibility.Collapsed;
        SaveBtn.IsEnabled = true;
        RevertBtn.IsEnabled = true;

        var m = _workingAsset;
        AssetTypeBadgeText.Text = m.AssetType switch
        {
            MediaAssetType.MultiStation => "MULTI-STATION",
            MediaAssetType.Rotator => "ROTATOR",
            _ => "AUDIO"
        };

        EditorTitleText.Text = _isNewUnsaved
            ? "Editing Media Asset — Default"
            : $"{m.MediaNumber}  —  {m.Title}";

        PropTitleBox.Text = m.Title;
        PropArtistBox.Text = m.Artist;
        PropNoteBox.Text = m.Description;
        PropYearBox.Text = m.Year?.ToString() ?? string.Empty;
        PropGainBox.Text = m.TrackGainDb.ToString("F1", CultureInfo.InvariantCulture);
        PropCustomFieldsBox.Text = m.CustomFieldsJson;
        PropCreatedText.Text = _isNewUnsaved ? "Created: (Not yet saved)" : $"Created: {BroadcastDisplayHelper.FormatStationDateTime(m.CreatedAtUtc, _store)}";
        PropModifiedText.Text = _isNewUnsaved ? "Last Modified: --" : $"Last Modified: {BroadcastDisplayHelper.FormatStationDateTime(m.UpdatedAtUtc, _store)}";

        CueInSecBox.Text = (m.CueInMs / 1000.0).ToString("F2", CultureInfo.InvariantCulture);
        IntroSecBox.Text = (m.IntroMs / 1000.0).ToString("F2", CultureInfo.InvariantCulture);
        long effectiveEom = m.EomMs > 0 ? m.EomMs : (m.CueOutMs > 0 ? m.CueOutMs : m.DurationMs);
        EomSecBox.Text = (effectiveEom / 1000.0).ToString("F2", CultureInfo.InvariantCulture);

        RestStartDatePicker.SelectedDate = m.StartDateUtc.HasValue ? BroadcastDisplayHelper.ConvertToStationLocal(m.StartDateUtc.Value, _store) : null;
        RestStartTimeBox.Text = m.StartDateUtc.HasValue ? BroadcastDisplayHelper.FormatStationDateTime(m.StartDateUtc.Value, _store, "HH:mm") : "00:00";
        RestEndDatePicker.SelectedDate = m.StopDateUtc.HasValue ? BroadcastDisplayHelper.ConvertToStationLocal(m.StopDateUtc.Value, _store) : null;
        RestEndTimeBox.Text = m.StopDateUtc.HasValue ? BroadcastDisplayHelper.FormatStationDateTime(m.StopDateUtc.Value, _store, "HH:mm") : "23:59";
        HourlyRestSummaryText.Text = string.IsNullOrWhiteSpace(_hourlyRestrictionsJson)
            ? "All days / hours permitted (no hourly restrictions configured)"
            : $"Configured hourly dayparts ({_hourlyRestrictionsJson.Split(',').Length} rule(s))";

        DistCategoryCombo.SelectedItem = _categories.FirstOrDefault(c => c.Id == m.CategoryId) ?? _categories.FirstOrDefault();
        DistAssetIdBox.Text = _isNewUnsaved ? "(Assigned on Save)" : m.MediaNumber;
        DistStationsBox.Text = m.StationAssociationsJson;
        DistStatusText.Text = $"Distribution Status: {m.DistributionStatus}";

        bool isRotator = m.AssetType == MediaAssetType.Rotator;
        RotatorMembersSection.Visibility = isRotator ? Visibility.Visible : Visibility.Collapsed;
        RotatorMembersListBox.ItemsSource = null;
        RotatorMembersListBox.ItemsSource = _rotatorMembers;

        MainTimerText.Text = FormatPrecise(_cursorMs);
        TotalTimerText.Text = $" / {FormatPrecise(m.DurationMs)}";
        TimelineFileLabel.Text = isRotator
            ? $"Logical Rotator ({_rotatorMembers.Count} member(s) — resolves to playable Library assets)"
            : (string.IsNullOrWhiteSpace(m.FilePath) ? "No audio recorded or imported yet" : m.FilePath);

        RedrawTimeline();
    }

    // ================= NEW MENU (AUDIO / MULTI-STATION / ROTATOR) =================
    private void NewAssetMenuBtn_Click(object sender, RoutedEventArgs e)
    {
        var menu = new ContextMenu { PlacementTarget = NewAssetMenuBtn, Placement = System.Windows.Controls.Primitives.PlacementMode.Bottom };
        var miAudio = new MenuItem { Header = "🎵  Audio (Standard Media Asset)" };
        miAudio.Click += async (_, _) => await StartNewAssetAsync(MediaAssetType.StandardAudio);
        var miMulti = new MenuItem { Header = "📡  Multi-Station Media Asset" };
        miMulti.Click += async (_, _) => await StartNewAssetAsync(MediaAssetType.MultiStation);
        var miRot = new MenuItem { Header = "🔄  Rotator (Logical Rotation Asset)" };
        miRot.Click += async (_, _) => await StartNewAssetAsync(MediaAssetType.Rotator);
        menu.Items.Add(miAudio);
        menu.Items.Add(miMulti);
        menu.Items.Add(miRot);
        NewAssetMenuBtn.ContextMenu = menu;
        menu.IsOpen = true;
    }

    private async void EmptyNewAudioBtn_Click(object sender, RoutedEventArgs e) => await StartNewAssetAsync(MediaAssetType.StandardAudio);
    private async void EmptyNewMultiStationBtn_Click(object sender, RoutedEventArgs e) => await StartNewAssetAsync(MediaAssetType.MultiStation);
    private async void EmptyNewRotatorBtn_Click(object sender, RoutedEventArgs e) => await StartNewAssetAsync(MediaAssetType.Rotator);

    private void LayoutModeBtn_Click(object sender, RoutedEventArgs e)
    {
        bool isTabbed = EditorTabControl.TabStripPlacement == Dock.Top;
        LayoutModeBtn.Content = isTabbed ? "☰ Layout: Compact" : "☰ Layout: Tabbed";
        EditorTabControl.TabStripPlacement = isTabbed ? Dock.Left : Dock.Top;
    }

    // ================= RECORDING, ARMED RECORD, CHASE, PREVIEW & STOP =================
    private async void ChaseToggleBtn_Click(object sender, RoutedEventArgs e)
    {
        _isChaseOn = !_isChaseOn;
        ChaseToggleBtn.Content = _isChaseOn ? "Chase: ON" : "Chase: OFF";
        ChaseToggleBtn.Background = new SolidColorBrush(_isChaseOn ? Color.FromRgb(2, 132, 199) : Color.FromRgb(22, 32, 48));
        if (_client != null) await _client.SetRecorderChaseAsync(_isChaseOn);
    }

    private async void ArmedRecordBtn_Click(object sender, RoutedEventArgs e) => await StartCaptureInternalAsync(armedOnly: true);
    private async void RecordNowBtn_Click(object sender, RoutedEventArgs e) => await StartCaptureInternalAsync(armedOnly: false);

    private async Task StartCaptureInternalAsync(bool armedOnly)
    {
        if (_client == null) return;
        if (_workingAsset == null) await StartNewAssetAsync(MediaAssetType.StandardAudio);
        if (!_isNewUnsaved && !string.IsNullOrWhiteSpace(_workingAsset?.FilePath) && File.Exists(_workingAsset.FilePath))
        {
            if (MessageBox.Show("Recording will stage a new audio take that replaces this asset's audio reference when you click Save. Continue?", "Confirm New Recording Take", MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes)
                return;
        }

        int devIdx = InputDeviceCombo.SelectedItem is AudioInputDeviceDto d ? d.DeviceIndex : 0;
        if (!double.TryParse(ArmedThresholdBox.Text.Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out double thrDb))
            thrDb = -30.0;

        var st = await _client.StartRecordingAsync(devIdx, armedOnly, thrDb, _isChaseOn);
        if (!string.IsNullOrWhiteSpace(st.ErrorMessage))
        {
            MessageBox.Show(st.ErrorMessage, "Recording Error", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        _recorderPollTimer.Start();
        EditorStatusFooter.Text = armedOnly
            ? $"◎ Armed Record active on '{st.InputDeviceName}' — waiting for signal >= {thrDb:F0} dBFS..."
            : $"● Recording live audio from '{st.InputDeviceName}'...";
    }

    private async Task PollRecorderStatusAsync()
    {
        if (_client == null) return;
        try
        {
            var st = await _client.GetRecorderStatusAsync();
            UpdateMeters(st.LeftPeakDb, st.RightPeakDb, st.IsClipping);

            if (st.IsRecording)
            {
                TimerModeLabel.Text = _isChaseOn ? "● RECORDING (CHASE ON)" : "● RECORDING";
                TimerModeLabel.Foreground = new SolidColorBrush(Color.FromRgb(248, 113, 113));
                MainTimerText.Text = FormatPrecise(st.RecordedDurationMs);
                TotalTimerText.Text = $" / {FormatPrecise(st.RecordedDurationMs)}";
                if (_workingAsset != null)
                {
                    _workingAsset = _workingAsset with { DurationMs = st.RecordedDurationMs, FilePath = st.StagingFilePath, Format = "WAV" };
                    if (_isChaseOn) RedrawTimeline();
                }
            }
            else if (st.IsArmed)
            {
                TimerModeLabel.Text = $"◎ ARMED (WAIT >= {st.ArmedThresholdDb:F0} dB)";
                TimerModeLabel.Foreground = new SolidColorBrush(Color.FromRgb(251, 191, 36));
            }
            else
            {
                _recorderPollTimer.Stop();
            }
        }
        catch { }
    }

    internal async Task PreviewWorkingAssetAsync()
    {
        if (_client == null || _workingAsset == null) return;
        try
        {
            if (_workingAsset.AssetType == MediaAssetType.Rotator)
            {
                if (_isNewUnsaved || string.IsNullOrWhiteSpace(_workingAsset.Id))
                {
                    EditorStatusFooter.Text = "Save the Rotator first to resolve and preview a member on the isolated PFL bus.";
                    return;
                }
                var resolved = await _client.ResolveNextRotatorMemberAsync(_workingAsset.Id);
                if (resolved == null) { EditorStatusFooter.Text = "⚠ Rotator has no playable members."; return; }
                _isPreviewing = true;
                var pfl = await _client.StartPrelistenAsync(resolved.Id, resolved.CueInMs);
                if (pfl != null) _store?.UpdatePrelistenStatus(pfl);
                EditorStatusFooter.Text = $"▶ Previewing resolved Rotator member '{resolved.Title}' on PFL bus.";
                return;
            }

            if (_isNewUnsaved || string.IsNullOrWhiteSpace(_workingAsset.Id))
            {
                if (string.IsNullOrWhiteSpace(_workingAsset.FilePath) || !File.Exists(_workingAsset.FilePath))
                {
                    EditorStatusFooter.Text = "Record or import an audio file first to audition via the isolated PFL/Cue preview bus.";
                    return;
                }

                string previewTitle = string.IsNullOrWhiteSpace(PropTitleBox.Text)
                    ? System.IO.Path.GetFileNameWithoutExtension(_workingAsset.FilePath)
                    : PropTitleBox.Text.Trim();
                var res = await _client.StartPrelistenFileWithResultAsync(_workingAsset.FilePath, previewTitle, _workingAsset.DurationMs, _cursorMs);
                if (!res.Ok)
                {
                    _isPreviewing = false;
                    EditorStatusFooter.Text = $"⚠ Preview failed: {res.Message}";
                    return;
                }
                _isPreviewing = true;
                if (res.Data != null) _store?.UpdatePrelistenStatus(res.Data);
                EditorStatusFooter.Text = $"▶ Previewing unsaved take '{previewTitle}' from {FormatPrecise(_cursorMs)} on isolated PFL output.";
                return;
            }

            _isPreviewing = true;
            var savedPfl = await _client.StartPrelistenAsync(_workingAsset.Id, _cursorMs);
            if (savedPfl != null) _store?.UpdatePrelistenStatus(savedPfl);
            EditorStatusFooter.Text = $"▶ Previewing '{_workingAsset.Title}' from {FormatPrecise(_cursorMs)} on isolated PFL output.";
        }
        catch (Exception ex)
        {
            _isPreviewing = false;
            EditorStatusFooter.Text = $"⚠ Preview error: {ex.Message}";
        }
    }

    private async void PreviewAudioBtn_Click(object sender, RoutedEventArgs e) =>
        await PreviewWorkingAssetAsync();

    private async void StopAudioBtn_Click(object sender, RoutedEventArgs e)
    {
        if (_client == null) return;
        try
        {
            if (_recorderPollTimer.IsEnabled)
            {
                _recorderPollTimer.Stop();
                var st = await _client.StopRecordingAsync();
                TimerModeLabel.Text = "RECORDING FINALIZED";
                TimerModeLabel.Foreground = new SolidColorBrush(Color.FromRgb(74, 222, 128));
                UpdateMeters(-96, -96, false);

                if (_workingAsset != null && !string.IsNullOrWhiteSpace(st.StagingFilePath) && File.Exists(st.StagingFilePath))
                {
                    _workingAsset = _workingAsset with
                    {
                        FilePath = st.StagingFilePath,
                        OriginalFilename = System.IO.Path.GetFileName(st.StagingFilePath),
                        DurationMs = st.RecordedDurationMs,
                        EomMs = st.RecordedDurationMs,
                        Format = "WAV",
                        IsMissing = false
                    };
                    EomSecBox.Text = (st.RecordedDurationMs / 1000.0).ToString("F2", CultureInfo.InvariantCulture);
                    TimelineFileLabel.Text = st.StagingFilePath;
                    TotalTimerText.Text = $" / {FormatPrecise(st.RecordedDurationMs)}";
                    RedrawTimeline();
                    EditorStatusFooter.Text = $"✔ Finalized recording ({FormatPrecise(st.RecordedDurationMs)}). Preview or click Save Asset.";
                }
                return;
            }

            _isPreviewing = false;
            var stopped = await _client.StopPrelistenAsync();
            if (stopped != null) _store?.UpdatePrelistenStatus(stopped);
            TimerModeLabel.Text = "STOPPED";
            TimerModeLabel.Foreground = new SolidColorBrush(Color.FromRgb(100, 116, 139));
            UpdateMeters(-96, -96, false);
        }
        catch (Exception ex)
        {
            EditorStatusFooter.Text = $"⚠ Stop error: {ex.Message}";
        }
    }

    private void UpdateMeters(double leftDb, double rightDb, bool clip)
    {
        MeterLeftBar.Value = Math.Clamp((leftDb + 60.0) / 60.0 * 100.0, 0, 100);
        MeterRightBar.Value = Math.Clamp((rightDb + 60.0) / 60.0 * 100.0, 0, 100);
        MeterLeftDbText.Text = $"{leftDb:F0} dB";
        MeterRightDbText.Text = $"{rightDb:F0} dB";
        ClipIndicatorBadge.Background = new SolidColorBrush(clip ? Color.FromRgb(185, 28, 28) : Color.FromRgb(30, 41, 59));
        ClipIndicatorText.Text = clip ? "CLIP!" : "NO CLIP";
        ClipIndicatorText.Foreground = new SolidColorBrush(clip ? Colors.White : Color.FromRgb(100, 116, 139));
    }

    // ================= VISUAL TIMELINE & CUE MARKERS =================
    private void TimelineCanvas_SizeChanged(object sender, SizeChangedEventArgs e) => RedrawTimeline();

    private void TimelineCanvas_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (_workingAsset == null || _workingAsset.DurationMs <= 0 || TimelineCanvas.ActualWidth <= 0) return;
        double ratio = Math.Clamp(e.GetPosition(TimelineCanvas).X / TimelineCanvas.ActualWidth, 0.0, 1.0);
        _cursorMs = (long)(ratio * _workingAsset.DurationMs);
        MainTimerText.Text = FormatPrecise(_cursorMs);
        RedrawTimeline();
    }

    private void RedrawTimeline()
    {
        TimelineCanvas.Children.Clear();
        if (_workingAsset == null) return;
        double w = TimelineCanvas.ActualWidth;
        double h = TimelineCanvas.ActualHeight;
        if (w <= 10 || h <= 4) return;

        long dur = Math.Max(1, _workingAsset.DurationMs);
        long cueIn = ParseSecMs(CueInSecBox.Text, 0, dur);
        long intro = ParseSecMs(IntroSecBox.Text, 0, dur);
        long eom = ParseSecMs(EomSecBox.Text, dur, dur);

        // Blue Intro section at beginning
        if (intro > 0)
        {
            double introW = Math.Clamp((double)intro / dur * w, 2, w);
            var rect = new Rectangle { Width = introW, Height = h, Fill = new SolidColorBrush(Color.FromArgb(140, 37, 99, 235)) };
            TimelineCanvas.Children.Add(rect);
        }

        // White EOM section at end
        if (eom > 0 && eom < dur)
        {
            double eomX = Math.Clamp((double)eom / dur * w, 0, w);
            var rect = new Rectangle { Width = Math.Max(2, w - eomX), Height = h, Fill = new SolidColorBrush(Color.FromArgb(170, 248, 250, 252)) };
            Canvas.SetLeft(rect, eomX);
            TimelineCanvas.Children.Add(rect);
        }

        // Green Cue In marker
        if (cueIn > 0)
        {
            double cx = Math.Clamp((double)cueIn / dur * w, 0, w);
            TimelineCanvas.Children.Add(new Line { X1 = cx, X2 = cx, Y1 = 0, Y2 = h, Stroke = new SolidColorBrush(Color.FromRgb(34, 197, 94)), StrokeThickness = 2 });
        }

        // Red Cursor Arrow
        double curX = Math.Clamp((double)_cursorMs / dur * w, 0, w);
        TimelineCanvas.Children.Add(new Line { X1 = curX, X2 = curX, Y1 = 0, Y2 = h, Stroke = new SolidColorBrush(Color.FromRgb(239, 68, 68)), StrokeThickness = 2 });

        TimelineRightSummary.Text = $"Cue In: {cueIn / 1000.0:F2}s • Intro: {intro / 1000.0:F2}s • EOM: {eom / 1000.0:F2}s";
    }

    private void CueBox_LostFocus(object sender, RoutedEventArgs e) => RedrawTimeline();

    private void NudgeCue_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button b || b.Tag is not string tag) return;
        double delta = tag.EndsWith("PLUS") ? 0.01 : -0.01;
        TextBox target = tag.StartsWith("CUEIN") ? CueInSecBox : (tag.StartsWith("INTRO") ? IntroSecBox : EomSecBox);
        double cur = double.TryParse(target.Text, NumberStyles.Float, CultureInfo.InvariantCulture, out double v) ? v : 0.0;
        double maxSec = (_workingAsset?.DurationMs ?? 3600000) / 1000.0;
        target.Text = Math.Clamp(cur + delta, 0.0, Math.Max(0.0, maxSec)).ToString("F2", CultureInfo.InvariantCulture);
        RedrawTimeline();
    }

    private void JumpToEomMinus5_Click(object sender, RoutedEventArgs e)
    {
        if (_workingAsset == null) return;
        long dur = Math.Max(1, _workingAsset.DurationMs);
        long eom = ParseSecMs(EomSecBox.Text, dur, dur);
        _cursorMs = Math.Max(0, eom - 5000);
        MainTimerText.Text = FormatPrecise(_cursorMs);
        RedrawTimeline();
        EditorStatusFooter.Text = $"Cursor jumped to EOM - 5s ({FormatPrecise(_cursorMs)}).";
    }

    private async void AutoCueDetectBtn_Click(object sender, RoutedEventArgs e)
    {
        if (_client == null || _workingAsset == null || string.IsNullOrWhiteSpace(_workingAsset.FilePath)) return;
        try
        {
            var res = await _client.DetectAutoCueAsync(_workingAsset.FilePath, -45.0);
            if (!res.Ok) { EditorStatusFooter.Text = $"⚠ {res.Message}"; return; }
            CueInSecBox.Text = (res.CueInMs / 1000.0).ToString("F2", CultureInfo.InvariantCulture);
            EomSecBox.Text = (res.EomMs / 1000.0).ToString("F2", CultureInfo.InvariantCulture);
            RedrawTimeline();
            EditorStatusFooter.Text = $"✔ {res.Message}";
        }
        catch (Exception ex)
        {
            EditorStatusFooter.Text = $"⚠ Auto-Cue error: {ex.Message}";
        }
    }

    // ================= HOURLY RESTRICTIONS DIALOG =================
    private void EditHourlyRestrictionsBtn_Click(object sender, RoutedEventArgs e)
    {
        var win = new Window
        {
            Title = "Edit Hourly Restrictions (Dayparts)",
            Width = 420,
            Height = 260,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            Owner = Window.GetWindow(this),
            ResizeMode = ResizeMode.NoResize,
            Background = new SolidColorBrush(Color.FromRgb(14, 21, 34)),
            Foreground = Brushes.White
        };
        var sp = new StackPanel { Margin = new Thickness(16) };
        sp.Children.Add(new TextBlock { Text = "Enter permitted dayparts (e.g. Mon-Fri 06:00-18:00, Sat-Sun 08:00-20:00) or leave blank for 24/7:", TextWrapping = TextWrapping.Wrap, Foreground = Brushes.LightGray, Margin = new Thickness(0, 0, 0, 8) });
        var tb = new TextBox { Text = _hourlyRestrictionsJson, Background = new SolidColorBrush(Color.FromRgb(8, 12, 18)), Foreground = Brushes.White, Padding = new Thickness(8, 6, 8, 6), Height = 70, TextWrapping = TextWrapping.Wrap };
        sp.Children.Add(tb);
        var btns = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0, 12, 0, 0) };
        var ok = new Button { Content = "Apply Restrictions", Padding = new Thickness(12, 5, 12, 5), Margin = new Thickness(0, 0, 8, 0), Background = new SolidColorBrush(Color.FromRgb(30, 136, 229)), Foreground = Brushes.White };
        var cancel = new Button { Content = "Cancel", Padding = new Thickness(12, 5, 12, 5), IsCancel = true, Background = new SolidColorBrush(Color.FromRgb(30, 41, 59)), Foreground = Brushes.White };
        ok.Click += (_, _) => { win.DialogResult = true; win.Close(); };
        btns.Children.Add(ok);
        btns.Children.Add(cancel);
        sp.Children.Add(btns);
        win.Content = sp;

        if (win.ShowDialog() == true)
        {
            _hourlyRestrictionsJson = tb.Text.Trim();
            HourlyRestSummaryText.Text = string.IsNullOrWhiteSpace(_hourlyRestrictionsJson)
                ? "All days / hours permitted (no hourly restrictions configured)"
                : $"Configured: {_hourlyRestrictionsJson}";
        }
    }

    // ================= TOOLS: WAVEFORM, IMPORT, NORMALIZE =================
    private void ToolWaveformBtn_Click(object sender, RoutedEventArgs e)
    {
        if (_workingAsset == null || _isNewUnsaved || string.IsNullOrWhiteSpace(_workingAsset.Id))
        {
            EditorStatusFooter.Text = "Save the asset first to open it in the Waveform Editor.";
            return;
        }
        WaveformEditorRequested?.Invoke(_workingAsset);
    }

    private void ToolImportBtn_Click(object sender, RoutedEventArgs e)
    {
        if (_workingAsset == null) return;
        var dlg = new OpenFileDialog
        {
            Title = "Import Broadcast Audio File (Local or Network Share)",
            Filter = "Supported Broadcast Audio|*.mp3;*.wav;*.flac;*.ogg;*.m4a;*.aac;*.wma|All Files|*.*"
        };
        if (dlg.ShowDialog() != true) return;
        if (!File.Exists(dlg.FileName))
        {
            MessageBox.Show("Selected file is inaccessible.", "Import Error", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        if (!_isNewUnsaved && !string.IsNullOrWhiteSpace(_workingAsset.FilePath) && !string.Equals(_workingAsset.FilePath, dlg.FileName, StringComparison.OrdinalIgnoreCase))
        {
            if (MessageBox.Show("Replace this asset's audio file reference with the newly imported file when saved?", "Confirm Audio Replacement", MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes)
                return;
        }

        _workingAsset = _workingAsset with
        {
            FilePath = dlg.FileName,
            OriginalFilename = System.IO.Path.GetFileName(dlg.FileName),
            IsMissing = false
        };
        if (string.IsNullOrWhiteSpace(PropTitleBox.Text))
            PropTitleBox.Text = System.IO.Path.GetFileNameWithoutExtension(dlg.FileName);

        TimelineFileLabel.Text = dlg.FileName;
        EditorStatusFooter.Text = $"✔ Staged imported file '{System.IO.Path.GetFileName(dlg.FileName)}'. Click Save Asset to commit.";
    }

    internal void StageWorkingAudioFile(string filePath, long durationMs = 0)
    {
        if (_workingAsset == null || string.IsNullOrWhiteSpace(filePath)) return;
        _workingAsset = _workingAsset with
        {
            FilePath = filePath,
            OriginalFilename = System.IO.Path.GetFileName(filePath),
            DurationMs = durationMs > 0 ? durationMs : _workingAsset.DurationMs,
            IsMissing = false
        };
    }

    internal IReadOnlyList<RotatorMemberDto> RotatorMembers => _rotatorMembers;

    internal void AddRotatorMember(MediaItemDto chosen)
    {
        _rotatorMembers.Add(new RotatorMemberDto
        {
            MemberMediaId = chosen.Id,
            MemberTitle = chosen.Title,
            MemberArtist = chosen.Artist,
            MemberMediaNumber = chosen.MediaNumber,
            MemberDurationMs = chosen.DurationMs,
            SortOrder = _rotatorMembers.Count,
            IsEnabled = true
        });
        RotatorMembersListBox.ItemsSource = null;
        RotatorMembersListBox.ItemsSource = _rotatorMembers;
    }

    private async void ToolNormalizeBtn_Click(object sender, RoutedEventArgs e)
    {
        if (_client == null || _workingAsset == null || string.IsNullOrWhiteSpace(_workingAsset.FilePath)) return;
        try
        {
            if (!double.TryParse(NormTargetDbBox.Text.Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out double targetDb))
                targetDb = -1.0;

            NormResultText.Text = "Normalizing audio (two-pass peak DSP)...";
            var res = await _client.NormalizeAudioAsync(_workingAsset.FilePath, targetDb);
            if (!res.Ok)
            {
                NormResultText.Text = $"⚠ {res.Message}";
                return;
            }

            _workingAsset = _workingAsset with { FilePath = res.ProcessedFilePath, DurationMs = res.DurationMs, Format = "WAV" };
            TimelineFileLabel.Text = res.ProcessedFilePath;
            NormResultText.Text = $"✔ Peak {res.OriginalPeakDb:F1} dBFS → {res.NormalizedPeakDb:F1} dBFS (Gain {res.AppliedGainDb:+0.0;-0.0} dB). Click Save Asset to commit.";
            EditorStatusFooter.Text = res.Message;
        }
        catch (Exception ex)
        {
            NormResultText.Text = $"⚠ Normalization error: {ex.Message}";
        }
    }

    // ================= ROTATOR MEMBER MANAGEMENT =================
    private async void RotatorAddMemberBtn_Click(object sender, RoutedEventArgs e)
    {
        if (_client == null) return;
        var sourceMedia = _store is { MediaLibrary.Count: > 0 }
            ? _store.MediaLibrary
            : await _client.GetMediaAsync();
        var all = sourceMedia.Where(m => m.AssetType != MediaAssetType.Rotator && !m.IsMissing).ToList();
        var win = new Window { Title = "Add Library Asset to Rotator", Width = 440, Height = 340, WindowStartupLocation = WindowStartupLocation.CenterOwner, Owner = Window.GetWindow(this), Background = new SolidColorBrush(Color.FromRgb(14, 21, 34)), Foreground = Brushes.White };
        var root = new Grid { Margin = new Thickness(12) };
        root.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        var lb = new ListBox { ItemsSource = all, DisplayMemberPath = "Title", Background = new SolidColorBrush(Color.FromRgb(8, 12, 18)), Foreground = Brushes.White, Margin = new Thickness(0, 0, 0, 10) };
        Grid.SetRow(lb, 0);
        var ok = new Button { Content = "Add Selected Member", Padding = new Thickness(12, 5, 12, 5), HorizontalAlignment = HorizontalAlignment.Right, Background = new SolidColorBrush(Color.FromRgb(30, 136, 229)), Foreground = Brushes.White };
        ok.Click += (_, _) => { if (lb.SelectedItem != null) { win.DialogResult = true; win.Close(); } };
        Grid.SetRow(ok, 1);
        root.Children.Add(lb);
        root.Children.Add(ok);
        win.Content = root;

        if (win.ShowDialog() == true && lb.SelectedItem is MediaItemDto chosen)
        {
            AddRotatorMember(chosen);
        }
    }

    internal void ReindexRotatorMembers()
    {
        for (int i = 0; i < _rotatorMembers.Count; i++)
            _rotatorMembers[i] = _rotatorMembers[i] with { SortOrder = i };
    }

    internal void MoveRotatorMemberUp(int idx)
    {
        if (idx <= 0 || idx >= _rotatorMembers.Count) return;
        (_rotatorMembers[idx - 1], _rotatorMembers[idx]) = (_rotatorMembers[idx], _rotatorMembers[idx - 1]);
        ReindexRotatorMembers();
        RotatorMembersListBox.ItemsSource = null;
        RotatorMembersListBox.ItemsSource = _rotatorMembers;
        RotatorMembersListBox.SelectedIndex = idx - 1;
    }

    internal void MoveRotatorMemberDown(int idx)
    {
        if (idx < 0 || idx >= _rotatorMembers.Count - 1) return;
        (_rotatorMembers[idx + 1], _rotatorMembers[idx]) = (_rotatorMembers[idx], _rotatorMembers[idx + 1]);
        ReindexRotatorMembers();
        RotatorMembersListBox.ItemsSource = null;
        RotatorMembersListBox.ItemsSource = _rotatorMembers;
        RotatorMembersListBox.SelectedIndex = idx + 1;
    }

    internal void RemoveRotatorMemberAt(int idx)
    {
        if (idx < 0 || idx >= _rotatorMembers.Count) return;
        _rotatorMembers.RemoveAt(idx);
        ReindexRotatorMembers();
        RotatorMembersListBox.ItemsSource = null;
        RotatorMembersListBox.ItemsSource = _rotatorMembers;
    }

    private void RotatorMoveUpBtn_Click(object sender, RoutedEventArgs e) =>
        MoveRotatorMemberUp(RotatorMembersListBox.SelectedIndex);

    private void RotatorMoveDownBtn_Click(object sender, RoutedEventArgs e) =>
        MoveRotatorMemberDown(RotatorMembersListBox.SelectedIndex);

    private void RotatorRemoveMemberBtn_Click(object sender, RoutedEventArgs e) =>
        RemoveRotatorMemberAt(RotatorMembersListBox.SelectedIndex);

    private async void RotatorResolveTestBtn_Click(object sender, RoutedEventArgs e)
    {
        if (_client == null || _workingAsset == null || string.IsNullOrWhiteSpace(_workingAsset.Id))
        {
            EditorStatusFooter.Text = "Save the Rotator first to test rotation resolution.";
            return;
        }
        try
        {
            var resolved = await _client.ResolveNextRotatorMemberAsync(_workingAsset.Id);
            EditorStatusFooter.Text = resolved != null
                ? $"✔ Next resolved playable member: '{resolved.Title}' ({resolved.MediaNumber})"
                : "⚠ No eligible playable members available in this Rotator.";
        }
        catch (Exception ex)
        {
            EditorStatusFooter.Text = $"⚠ Rotator resolution error: {ex.Message}";
        }
    }

    // ================= REVERT & SAVE =================
    internal void RevertUnsavedChanges()
    {
        if (_originalSnapshot == null) return;
        _workingAsset = _originalSnapshot;
        _hourlyRestrictionsJson = _originalSnapshot.HourlyRestrictionsJson;
        _rotatorMembers = _originalRotatorSnapshot.Select(m => m with { }).ToList();
        PopulateUiFromWorkingAsset();
        EditorStatusFooter.Text = "↺ Reverted unsaved changes to original state.";
    }

    private void RevertBtn_Click(object sender, RoutedEventArgs e) => RevertUnsavedChanges();

    private async void SaveBtn_Click(object sender, RoutedEventArgs e)
    {
        if (_client == null || _workingAsset == null) return;
        string title = PropTitleBox.Text.Trim();
        if (string.IsNullOrWhiteSpace(title))
        {
            MessageBox.Show("Asset Title is required.", "Validation", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }
        if (_workingAsset.AssetType != MediaAssetType.Rotator && (string.IsNullOrWhiteSpace(_workingAsset.FilePath) || !File.Exists(_workingAsset.FilePath)))
        {
            MessageBox.Show("Please record or import a valid audio file before saving.", "Audio Required", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        var cat = DistCategoryCombo.SelectedItem as MediaCategoryDto;
        int? year = int.TryParse(PropYearBox.Text.Trim(), out int y) && y > 1900 && y < 2200 ? y : null;
        double.TryParse(PropGainBox.Text.Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out double gainDb);

        long dur = Math.Max(0, _workingAsset.DurationMs);
        long cueInMs = ParseSecMs(CueInSecBox.Text, 0, dur > 0 ? dur : long.MaxValue);
        long introMs = ParseSecMs(IntroSecBox.Text, 0, dur > 0 ? dur : long.MaxValue);
        long eomMs = ParseSecMs(EomSecBox.Text, dur, dur > 0 ? dur : long.MaxValue);

        string mediaNum = DistAssetIdBox.Text.Trim();
        if (_isNewUnsaved || mediaNum.StartsWith("(") || string.IsNullOrWhiteSpace(mediaNum))
        {
            string prefix = _workingAsset.AssetType == MediaAssetType.Rotator ? "ROT" : (cat?.Code ?? "MED");
            mediaNum = $"{prefix}-{Random.Shared.Next(1000, 9999)}";
        }

        string? stationTzId = _store?.StationTimeZoneId;
        DateTime? startUtc = CombineLocalDateAndTimeToUtc(RestStartDatePicker.SelectedDate, RestStartTimeBox.Text, defaultEndOfDay: false, stationTzId);
        DateTime? stopUtc = CombineLocalDateAndTimeToUtc(RestEndDatePicker.SelectedDate, RestEndTimeBox.Text, defaultEndOfDay: true, stationTzId);

        var toSave = _workingAsset with
        {
            Id = _isNewUnsaved ? Guid.NewGuid().ToString("N") : _workingAsset.Id,
            MediaNumber = mediaNum,
            Title = title,
            Artist = PropArtistBox.Text.Trim(),
            Description = PropNoteBox.Text.Trim(),
            Year = year,
            TrackGainDb = Math.Clamp(gainDb, -24.0, 12.0),
            CustomFieldsJson = PropCustomFieldsBox.Text.Trim(),
            CueInMs = cueInMs,
            IntroMs = introMs,
            EomMs = eomMs,
            CueOutMs = eomMs > cueInMs ? eomMs : _workingAsset.CueOutMs,
            StartDateUtc = startUtc,
            StopDateUtc = stopUtc,
            HourlyRestrictionsJson = _hourlyRestrictionsJson,
            CategoryId = cat?.Id ?? 1,
            CategoryName = cat?.Name ?? "Music",
            CategoryCode = cat?.Code ?? "MUS",
            StationAssociationsJson = DistStationsBox.Text.Trim()
        };

        try
        {
            var saved = await _client.ImportMediaFileAsync(toSave);
            if (saved == null) throw new InvalidOperationException("Service returned empty response.");

            if (saved.AssetType == MediaAssetType.Rotator)
            {
                ReindexRotatorMembers();
                _rotatorMembers = await _client.SaveRotatorMembersAsync(saved.Id, _rotatorMembers);
                _originalRotatorSnapshot = _rotatorMembers.Select(m => m with { }).ToList();
            }

            _isNewUnsaved = false;
            _workingAsset = saved;
            _originalSnapshot = saved;
            if (_store != null) await _store.RefreshMediaAsync();
            PopulateUiFromWorkingAsset();
            EditorStatusFooter.Text = $"✔ Saved '{saved.Title}' ({saved.MediaNumber}) to Media Library.";
            AssetSaved?.Invoke(saved);
        }
        catch (Exception ex)
        {
            MessageBox.Show($"Save failed:\n{ex.Message}", "Save Error", MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }

    internal static DateTime? CombineLocalDateAndTimeToUtc(DateTime? selectedDate, string? hhmmText, bool defaultEndOfDay, string? stationTimeZoneId = null)
    {
        if (!selectedDate.HasValue) return null;
        TimeSpan time = defaultEndOfDay ? new TimeSpan(23, 59, 0) : TimeSpan.Zero;
        if (!string.IsNullOrWhiteSpace(hhmmText) &&
            TimeSpan.TryParseExact(hhmmText.Trim(), new[] { @"hh\:mm", @"h\:mm", @"hh\:mm\:ss" }, CultureInfo.InvariantCulture, out var parsed) &&
            parsed >= TimeSpan.Zero && parsed < TimeSpan.FromDays(1))
        {
            time = parsed;
        }
        var stationLocal = DateTime.SpecifyKind(selectedDate.Value.Date.Add(time), DateTimeKind.Unspecified);
        var stationClock = new StationClock(stationTimeZoneId);
        return stationClock.ConvertStationLocalToUtc(stationLocal);
    }

    private static long ParseSecMs(string text, long fallbackMs, long maxMs)
    {
        if (double.TryParse(text.Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out double sec) && sec >= 0)
            return Math.Min(maxMs, (long)Math.Round(sec * 1000.0));
        return Math.Min(maxMs, fallbackMs);
    }

    private static string FormatPrecise(long ms) =>
        TimeSpan.FromMilliseconds(Math.Max(0, ms)).ToString(@"mm\:ss\.ff");
}
