using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using Microsoft.Win32;
using KrystalPlayout.Shared;

namespace KrystalPlayout.Desktop.Controls;

public partial class BroadcastStackWidget : UserControl
{
    private StudioStateStore? _store;
    private bool _suppressVolumeEvent;
    private bool _suppressTimeAnnouncerEvent;
    private bool _suppressStopAfterEvent;
    private QueueItemDto? _lastActiveOrStoppedItem;
    private QueueItemDto? _stackMoveSourceItem;
    private QueueItemDto? _draggedQueueItem;
    private Point _dragStartPoint;
    private TimeAnnouncerConfigDto _timeConfig = new();
    private string? _cachedArtworkPath;
    private ImageSource? _cachedArtworkImage;
    private string? _cachedNextUpArtworkPath;
    private ImageSource? _cachedNextUpArtworkImage;
    private int _visualizerPhase;
    private PlaybackTelemetryDto? _pendingTelemetry;
    private int _telemetryDispatchPending;
    private PlaybackStatus? _lastHeroStatus;
    private int _lastEomLevel = -1;
    private bool _vizWasAtRest = true;
    private DataGridRow? _dragHighlightRow;
    private IReadOnlyList<QueueItemDto> _lastFullQueue = Array.Empty<QueueItemDto>();
    private int _stackViewLimit;
    private bool _isDeckPlaying;

    private static readonly SolidColorBrush BrushArtAccentDefault = CreateFrozenBrush(56, 189, 248);
    private static readonly SolidColorBrush BrushArtAccentVt = CreateFrozenBrush(45, 212, 191);
    private static readonly SolidColorBrush BrushArtAccentRtms = CreateFrozenBrush(168, 85, 247);
    private static readonly SolidColorBrush BrushArtAccentCart = CreateFrozenBrush(251, 191, 36);
    private static readonly SolidColorBrush BrushArtAccentMusic = CreateFrozenBrush(74, 222, 128);

    private static SolidColorBrush CreateFrozenBrush(byte r, byte g, byte b)
    {
        var brush = new SolidColorBrush(Color.FromRgb(r, g, b));
        brush.Freeze();
        return brush;
    }

    private static readonly SolidColorBrush BrushLiveBadgeBg = CreateFrozenBrush(18, 48, 36);
    private static readonly SolidColorBrush BrushLiveBadgeBorder = CreateFrozenBrush(34, 197, 94);
    private static readonly SolidColorBrush BrushLiveDot = CreateFrozenBrush(74, 222, 128);
    private static readonly SolidColorBrush BrushPausedBadgeBg = CreateFrozenBrush(45, 29, 11);
    private static readonly SolidColorBrush BrushPausedBadgeBorder = CreateFrozenBrush(217, 119, 6);
    private static readonly SolidColorBrush BrushPausedDot = CreateFrozenBrush(251, 191, 36);
    private static readonly SolidColorBrush BrushStopBadgeBg = CreateFrozenBrush(19, 29, 46);
    private static readonly SolidColorBrush BrushStopBadgeBorder = CreateFrozenBrush(51, 65, 85);
    private static readonly SolidColorBrush BrushStopDot = CreateFrozenBrush(100, 116, 139);
    private static readonly SolidColorBrush BrushEomCritical = CreateFrozenBrush(239, 68, 68);
    private static readonly SolidColorBrush BrushEomCriticalText = CreateFrozenBrush(248, 113, 113);
    private static readonly SolidColorBrush BrushEomWarn = CreateFrozenBrush(245, 158, 11);
    private static readonly SolidColorBrush BrushDefaultProgress = CreateFrozenBrush(34, 197, 94);
    private static readonly SolidColorBrush BrushDefaultRemaining = CreateFrozenBrush(251, 191, 36);
    private static readonly SolidColorBrush BrushTimeAnnouncerOn = CreateFrozenBrush(0, 230, 118);
    private static readonly SolidColorBrush BrushTimeAnnouncerOff = CreateFrozenBrush(138, 155, 178);
    private static readonly SolidColorBrush BrushVizIdle = CreateFrozenBrush(15, 29, 54);
    private static readonly SolidColorBrush BrushVizLow = CreateFrozenBrush(37, 99, 235);
    private static readonly SolidColorBrush BrushVizMid = CreateFrozenBrush(56, 189, 248);
    private static readonly SolidColorBrush BrushVizPeak = CreateFrozenBrush(103, 232, 249);

    public event Func<string, long?, Task>? CueMediaRequested;
    public event Func<string[], bool, Task>? ExternalFilesDropRequested;
    public event Action<string>? StatusMessageChanged;
    public event Action? StopRequestedConfirmed;
    public event Action? CancelModesRequested;

    public BroadcastStackWidget()
    {
        InitializeComponent();
    }

    public void AttachStateStore(StudioStateStore store)
    {
        if (_store != null)
        {
            _store.TelemetryChanged -= OnStoreTelemetryChanged;
            _store.QueueChanged -= OnStoreQueueChanged;
            _store.RundownChanged -= OnStoreRundownChanged;
            _store.SelectedLibraryAssetChanged -= OnStoreSelectedAssetChanged;
            _store.GlobalModesChanged -= OnStoreGlobalModesChanged;
            _store.TimeAnnouncerConfigChanged -= OnStoreTimeConfigChanged;
            _store.StationNameChanged -= OnStoreStationNameChanged;
        }

        _store = store;
        _store.TelemetryChanged += OnStoreTelemetryChanged;
        _store.QueueChanged += OnStoreQueueChanged;
        _store.RundownChanged += OnStoreRundownChanged;
        _store.SelectedLibraryAssetChanged += OnStoreSelectedAssetChanged;
        _store.GlobalModesChanged += OnStoreGlobalModesChanged;
        _store.TimeAnnouncerConfigChanged += OnStoreTimeConfigChanged;
        _store.StationNameChanged += OnStoreStationNameChanged;

        if (_store.Telemetry != null) ApplyTelemetry(_store.Telemetry);
        if (_store.CurrentRundown != null) ApplyRundown(_store.CurrentRundown);
        else ApplyQueue(_store.LiveQueue);
        ApplySelectedAsset(_store.SelectedLibraryAsset);
        ApplyGlobalModes(_store.GlobalPreviewMode, _store.GlobalDeleteMode);
        ApplyTimeAnnouncerConfig(_store.TimeAnnouncerConfig);
    }

    private void OnStoreTelemetryChanged(PlaybackTelemetryDto telemetry)
    {
        Volatile.Write(ref _pendingTelemetry, telemetry);
        if (Interlocked.Exchange(ref _telemetryDispatchPending, 1) == 0)
        {
            Dispatcher.BeginInvoke(System.Windows.Threading.DispatcherPriority.Render, () =>
            {
                Interlocked.Exchange(ref _telemetryDispatchPending, 0);
                var latest = Interlocked.Exchange(ref _pendingTelemetry, null);
                if (latest != null)
                    ApplyTelemetry(latest);
            });
        }
    }

    private void OnStoreQueueChanged(IReadOnlyList<QueueItemDto> queue) =>
        Dispatcher.BeginInvoke(() =>
        {
            if (_store?.CurrentRundown == null)
                ApplyQueue(queue);
        });

    private void OnStoreRundownChanged(RundownSnapshotDto rundown) =>
        Dispatcher.BeginInvoke(() => ApplyRundown(rundown));

    private void OnStoreSelectedAssetChanged(MediaItemDto? asset) =>
        Dispatcher.BeginInvoke(() => ApplySelectedAsset(asset));

    private void OnStoreGlobalModesChanged(bool previewMode, bool deleteMode) =>
        Dispatcher.BeginInvoke(() => ApplyGlobalModes(previewMode, deleteMode));

    private void OnStoreTimeConfigChanged(TimeAnnouncerConfigDto cfg) =>
        Dispatcher.BeginInvoke(() => ApplyTimeAnnouncerConfig(cfg));

    private void OnStoreStationNameChanged(string stationName) =>
        Dispatcher.BeginInvoke(() =>
        {
            if (_store?.Telemetry?.NowPlaying == null && (_store?.Telemetry?.ActiveCarts?.Count ?? 0) == 0)
                NowPlayingArtistText.Text = stationName.ToUpperInvariant();
        });

    internal void ApplyTelemetry(PlaybackTelemetryDto t)
    {
        if (t.NowPlaying != null)
        {
            _lastActiveOrStoppedItem = t.NowPlaying;
            PlaybackStateText.Text = t.Status.ToString().ToUpperInvariant();
            NowPlayingTitleText.Text = t.NowPlaying.Title;
            NowPlayingArtistText.Text = t.NowPlaying.Artist;
            NowPlayingCategoryText.Text = string.IsNullOrWhiteSpace(t.NowPlaying.CategoryName) ? "Music" : t.NowPlaying.CategoryName;
            NowPlayingSourceText.Text = string.IsNullOrWhiteSpace(t.NowPlaying.AddedBy) ? "Studio Deck" : t.NowPlaying.AddedBy;
            NowPlayingMediaBadgeText.Text = string.IsNullOrWhiteSpace(t.NowPlaying.MediaNumber)
                ? $"#{t.NowPlaying.MediaId}"
                : t.NowPlaying.MediaNumber;

            NowPlayingProgressBar.Value = Math.Clamp(t.ProgressPercent, 0, 100);
            ElapsedTimeText.Text = TimeSpan.FromMilliseconds(Math.Max(0, t.ElapsedMs)).ToString(@"mm\:ss\.f");
            TotalDurationText.Text = TimeSpan.FromMilliseconds(Math.Max(0, t.TotalDurationMs)).ToString(@"mm\:ss");
            RemainingTimeText.Text = "-" + TimeSpan.FromMilliseconds(Math.Max(0, t.RemainingMs)).ToString(@"mm\:ss\.f");

            UpdateHeroStateVisuals(t.Status, t.RemainingMs, t.NowPlaying.FilePath, t.NowPlaying.CategoryName, t.NowPlaying.IsRtmsLocked, t.NowPlaying.IsVoiceTrack, t.LeftLevelDb, t.RightLevelDb);
        }
        else if (t.ActiveCarts is { Count: > 0 })
        {
            var primaryCart = t.ActiveCarts[0];
            string keyPrefix = string.IsNullOrWhiteSpace(primaryCart.ShortcutKey) ? "" : $"[{primaryCart.ShortcutKey}] ";
            double cartProgress = primaryCart.TotalDurationMs > 0
                ? Math.Clamp(100.0 * primaryCart.ElapsedMs / primaryCart.TotalDurationMs, 0.0, 100.0)
                : 0.0;

            PlaybackStateText.Text = t.ActiveCarts.Count > 1 ? $"CARTWALL ({t.ActiveCarts.Count} PLAYING)" : "CARTWALL PLAYING";
            NowPlayingTitleText.Text = $"{keyPrefix}{(string.IsNullOrWhiteSpace(primaryCart.Label) ? "Cartwall Audio" : primaryCart.Label)}";
            NowPlayingArtistText.Text = $"Cartwall • {primaryCart.OutputRoute}";
            NowPlayingCategoryText.Text = "Cartwall";
            NowPlayingSourceText.Text = "Instant Cartwall";
            NowPlayingMediaBadgeText.Text = string.IsNullOrWhiteSpace(primaryCart.ShortcutKey) ? "CART" : primaryCart.ShortcutKey;

            NowPlayingProgressBar.Value = cartProgress;
            ElapsedTimeText.Text = TimeSpan.FromMilliseconds(Math.Max(0, primaryCart.ElapsedMs)).ToString(@"mm\:ss\.f");
            TotalDurationText.Text = TimeSpan.FromMilliseconds(Math.Max(0, primaryCart.TotalDurationMs)).ToString(@"mm\:ss");
            RemainingTimeText.Text = "-" + TimeSpan.FromMilliseconds(Math.Max(0, primaryCart.RemainingMs)).ToString(@"mm\:ss\.f");

            UpdateHeroStateVisuals(PlaybackStatus.Playing, primaryCart.RemainingMs, null, "Cartwall", false, false, t.LeftLevelDb, t.RightLevelDb);
        }
        else
        {
            PlaybackStateText.Text = t.Status.ToString().ToUpperInvariant();
            NowPlayingTitleText.Text = "Standby — Ready for Playout";
            NowPlayingArtistText.Text = _store?.StationName ?? "KRYSTAL 99.5 FM";
            NowPlayingCategoryText.Text = "Standby";
            NowPlayingSourceText.Text = "Studio Deck";
            NowPlayingMediaBadgeText.Text = "--";

            NowPlayingProgressBar.Value = 0;
            ElapsedTimeText.Text = "00:00.0";
            TotalDurationText.Text = "00:00";
            RemainingTimeText.Text = "-00:00.0";

            UpdateHeroStateVisuals(t.Status, 0, null, null, false, false, -96, -96);
        }

        NextUpTitleText.Text = t.NextItem?.Title ?? "End of Queue / Fallback Standby";
        NextUpArtistText.Text = t.NextItem != null ? $"{t.NextItem.Artist} ({t.NextItem.FormattedDuration})" : "--";
        NextUpTimeText.Text = t.NextItem?.DisplayTime ?? "--:--:--";
        UpdateNextUpArtwork(t.NextItem?.FilePath);

        TimeAnnouncerStatusText.Text = t.NextTimeAnnouncementSummary;
        TimeAnnouncerStatusText.Foreground = t.IsTimeAnnouncerEnabled ? BrushTimeAnnouncerOn : BrushTimeAnnouncerOff;

        _suppressVolumeEvent = true;
        MasterVolumeSlider.Value = t.MasterVolumeDb;
        _suppressVolumeEvent = false;

        _suppressStopAfterEvent = true;
        StopAfterTrackToggleBtn.IsChecked = t.OperatingMode == OperatingMode.LiveAssist;
        _suppressStopAfterEvent = false;

        UpdatePlayPauseButtonVisual(t.Status is PlaybackStatus.Playing or PlaybackStatus.Crossfading);
    }

    private void UpdatePlayPauseButtonVisual(bool isPlayingMainDeck)
    {
        if (_isDeckPlaying == isPlayingMainDeck &&
            PlayPausePlayGlyph.Visibility == (isPlayingMainDeck ? Visibility.Collapsed : Visibility.Visible))
        {
            return;
        }
        _isDeckPlaying = isPlayingMainDeck;
        PlayPausePlayGlyph.Visibility = isPlayingMainDeck ? Visibility.Collapsed : Visibility.Visible;
        PlayPausePauseGlyph.Visibility = isPlayingMainDeck ? Visibility.Visible : Visibility.Collapsed;
        PlayPauseBtn.ToolTip = isPlayingMainDeck ? "Pause On-Air Playback" : "Play / Resume On-Air Playback";
    }

    private void UpdateHeroStateVisuals(
        PlaybackStatus status,
        long remainingMs,
        string? filePath,
        string? categoryName,
        bool isRtms,
        bool isVoiceTrack,
        double leftPeakDb,
        double rightPeakDb)
    {
        bool isPlaying = status == PlaybackStatus.Playing;
        bool isPaused = status == PlaybackStatus.Paused;

        if (_lastHeroStatus != status)
        {
            _lastHeroStatus = status;
            if (isPlaying)
            {
                OnAirLiveBadge.Background = BrushLiveBadgeBg;
                OnAirLiveBadge.BorderBrush = BrushLiveBadgeBorder;
                OnAirLiveDot.Fill = BrushLiveDot;
            }
            else if (isPaused)
            {
                OnAirLiveBadge.Background = BrushPausedBadgeBg;
                OnAirLiveBadge.BorderBrush = BrushPausedBadgeBorder;
                OnAirLiveDot.Fill = BrushPausedDot;
            }
            else
            {
                OnAirLiveBadge.Background = BrushStopBadgeBg;
                OnAirLiveBadge.BorderBrush = BrushStopBadgeBorder;
                OnAirLiveDot.Fill = BrushStopDot;
            }
        }

        // End-Of-Message warning highlights on final 15s / 5s while active
        int eomLevel = (isPlaying && remainingMs > 0 && remainingMs <= 5000) ? 2 :
                       (isPlaying && remainingMs > 0 && remainingMs <= 15000) ? 1 : 0;
        if (_lastEomLevel != eomLevel)
        {
            _lastEomLevel = eomLevel;
            if (eomLevel == 2)
            {
                NowPlayingProgressBar.Foreground = BrushEomCritical;
                RemainingTimeText.Foreground = BrushEomCriticalText;
            }
            else if (eomLevel == 1)
            {
                NowPlayingProgressBar.Foreground = BrushEomWarn;
                RemainingTimeText.Foreground = BrushDefaultRemaining;
            }
            else
            {
                NowPlayingProgressBar.Foreground = BrushDefaultProgress;
                RemainingTimeText.Foreground = BrushDefaultRemaining;
            }
        }

        // Cached cover art lookup (runs only when track file changes)
        if (!string.Equals(_cachedArtworkPath, filePath, StringComparison.OrdinalIgnoreCase))
        {
            _cachedArtworkPath = filePath;
            _cachedArtworkImage = StudioUiHelpers.TryLoadEmbeddedArtwork(filePath);
        }

        if (_cachedArtworkImage != null)
        {
            if (!ReferenceEquals(NowPlayingArtworkImage.Source, _cachedArtworkImage))
                NowPlayingArtworkImage.Source = _cachedArtworkImage;
            if (NowPlayingArtworkImage.Visibility != Visibility.Visible)
                NowPlayingArtworkImage.Visibility = Visibility.Visible;
            if (NowPlayingArtworkFallbackLayer.Visibility != Visibility.Collapsed)
                NowPlayingArtworkFallbackLayer.Visibility = Visibility.Collapsed;
            if (NowPlayingArtworkGlyph.Visibility != Visibility.Collapsed)
                NowPlayingArtworkGlyph.Visibility = Visibility.Collapsed;
        }
        else
        {
            if (NowPlayingArtworkImage.Source != null)
                NowPlayingArtworkImage.Source = null;
            if (NowPlayingArtworkImage.Visibility != Visibility.Collapsed)
                NowPlayingArtworkImage.Visibility = Visibility.Collapsed;
            if (NowPlayingArtworkFallbackLayer.Visibility != Visibility.Visible)
                NowPlayingArtworkFallbackLayer.Visibility = Visibility.Visible;
            if (NowPlayingArtworkGlyph.Visibility != Visibility.Visible)
                NowPlayingArtworkGlyph.Visibility = Visibility.Visible;

            bool isCart = string.Equals(categoryName, "Cartwall", StringComparison.OrdinalIgnoreCase);
            bool hasTrack = !string.IsNullOrWhiteSpace(filePath);
            NowPlayingArtworkGlyph.Text = isVoiceTrack ? "\uE720" : isRtms ? "\uE789" :
                isCart ? "\uE80A" : (hasTrack ? "\uE8D6" : "\uE93C");

            var accent = isVoiceTrack ? BrushArtAccentVt
                : isRtms ? BrushArtAccentRtms
                : isCart ? BrushArtAccentCart
                : hasTrack ? BrushArtAccentMusic
                : BrushArtAccentDefault;
            NowPlayingArtworkGlyph.Foreground = accent;
            NowPlayingFallbackAccentRing.Stroke = accent;
            NowPlayingArtTagText.Foreground = accent;
            NowPlayingArtTagText.Text = isVoiceTrack ? "VT"
                : isRtms ? "AD"
                : isCart ? "CART"
                : hasTrack ? "AUDIO"
                : "STANDBY";
        }

        UpdateAudioVisualizer(leftPeakDb, rightPeakDb, isPlaying);
    }

    private void UpdateNextUpArtwork(string? nextFilePath)
    {
        if (NextUpArtworkImage == null || NextUpArtworkGlyph == null) return;
        if (!string.Equals(_cachedNextUpArtworkPath, nextFilePath, StringComparison.OrdinalIgnoreCase))
        {
            _cachedNextUpArtworkPath = nextFilePath;
            _cachedNextUpArtworkImage = StudioUiHelpers.TryLoadEmbeddedArtwork(nextFilePath);
        }

        if (_cachedNextUpArtworkImage != null)
        {
            if (!ReferenceEquals(NextUpArtworkImage.Source, _cachedNextUpArtworkImage))
                NextUpArtworkImage.Source = _cachedNextUpArtworkImage;
            NextUpArtworkImage.Visibility = Visibility.Visible;
            NextUpArtworkGlyph.Visibility = Visibility.Collapsed;
        }
        else
        {
            NextUpArtworkImage.Source = null;
            NextUpArtworkImage.Visibility = Visibility.Collapsed;
            NextUpArtworkGlyph.Visibility = Visibility.Visible;
        }
    }

    private void UpdateAudioVisualizer(double leftPeakDb, double rightPeakDb, bool isPlaying)
    {
        if (AudioVisualizerPanel == null) return;
        double levelNorm = Math.Clamp((Math.Max(leftPeakDb, rightPeakDb) + 60.0) / 60.0, 0.0, 1.0);
        if (!isPlaying && levelNorm < 0.05) levelNorm = 0.0;

        if (levelNorm <= 0.02)
        {
            if (_vizWasAtRest) return;
            _vizWasAtRest = true;
            for (int i = 0; i < AudioVisualizerPanel.Children.Count; i++)
            {
                if (AudioVisualizerPanel.Children[i] is not Border bar) continue;
                if (bar.RenderTransform is ScaleTransform st)
                    st.ScaleY = 0.2;
                bar.Background = BrushVizIdle;
            }
            return;
        }

        _vizWasAtRest = false;
        _visualizerPhase = (_visualizerPhase + 1) % 360;
        for (int i = 0; i < AudioVisualizerPanel.Children.Count; i++)
        {
            if (AudioVisualizerPanel.Children[i] is not Border bar) continue;
            double wave = 0.55 + 0.45 * Math.Sin((_visualizerPhase * 0.45) + (i * 0.65));
            double scale = Math.Clamp(0.2 + (0.8 * levelNorm * wave), 0.2, 1.0);
            if (bar.RenderTransform is ScaleTransform st)
                st.ScaleY = scale;
            bar.Background = scale > 0.82
                ? BrushVizPeak
                : scale > 0.52
                    ? BrushVizMid
                    : BrushVizLow;
        }
    }

    private void ApplyRundown(RundownSnapshotDto rundown)
    {
        if (rundown.LastStoppedItem != null)
            _lastActiveOrStoppedItem = rundown.LastStoppedItem;

        ApplyQueue(rundown.UpcomingQueue);

        if (_store?.Telemetry?.NextItem == null)
        {
            NextUpTitleText.Text = rundown.NextItem?.Title ?? "End of Queue / Fallback Standby";
            NextUpArtistText.Text = rundown.NextItem != null
                ? $"{rundown.NextItem.Artist} ({TimeSpan.FromMilliseconds(Math.Max(0, rundown.NextItem.DurationMs)):mm\\:ss})"
                : "--";
            NextUpTimeText.Text = rundown.NextItem != null
                ? (!string.IsNullOrWhiteSpace(rundown.NextItem.ScheduledTime) ? rundown.NextItem.ScheduledTime : rundown.NextItem.EstimatedAirTime)
                : "--:--:--";
            UpdateNextUpArtwork(rundown.NextItem?.FilePath);
        }
    }

    private void ApplyQueue(IReadOnlyList<QueueItemDto> queue)
    {
        _lastFullQueue = queue;
        var displayed = (_stackViewLimit > 0 && queue.Count > _stackViewLimit)
            ? queue.Take(_stackViewLimit).ToList()
            : queue;
        QueueDataGrid.ItemsSource = displayed;
        QueueCountBadgeText.Text = $"{queue.Count} item{(queue.Count == 1 ? "" : "s")}";
        if (StackShortQueueHint != null)
        {
            if (queue.Count == 0)
            {
                StackShortQueueHint.VerticalAlignment = VerticalAlignment.Center;
                StackShortQueueHintText.Text = "Stack is empty — Drop audio files here, click + Import / Browse, or Quick Load a Playlist.";
                StackShortQueueHint.Visibility = Visibility.Visible;
            }
            else if (queue.Count <= 2)
            {
                StackShortQueueHint.VerticalAlignment = VerticalAlignment.Bottom;
                StackShortQueueHintText.Text = $"{queue.Count} track(s) queued — Drop files, Browse, or Quick Load Playlist to build out the hour.";
                StackShortQueueHint.Visibility = Visibility.Visible;
            }
            else
            {
                StackShortQueueHint.Visibility = Visibility.Collapsed;
            }
        }
    }

    private void StackViewFilterCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (StackViewFilterCombo?.SelectedItem is ComboBoxItem cbi &&
            int.TryParse(cbi.Tag?.ToString(), out int limit))
        {
            _stackViewLimit = limit;
            if (IsLoaded && _lastFullQueue.Count > 0)
                ApplyQueue(_lastFullQueue);
        }
    }

    private async void OnAirPflQuickBtn_Click(object sender, RoutedEventArgs e)
    {
        if (_store == null) return;
        var candidate = QueueDataGrid.SelectedItem as QueueItemDto
            ?? _lastFullQueue.FirstOrDefault(q => !string.IsNullOrWhiteSpace(q.MediaId))
            ?? _store.Telemetry?.NowPlaying;
        if (candidate != null && !string.IsNullOrWhiteSpace(candidate.MediaId) && CueMediaRequested != null)
        {
            await CueMediaRequested.Invoke(candidate.MediaId, candidate.CustomStartMs > 0 ? candidate.CustomStartMs : null);
            return;
        }
        StatusMessageChanged?.Invoke("Select a track in the Stack or Playlist to audition on isolated PFL.");
    }

    private void ApplySelectedAsset(MediaItemDto? asset)
    {
        if (asset == null)
        {
            StackInsertSelectedBtn.Visibility = Visibility.Collapsed;
            return;
        }
        StackInsertSelectedBtn.Visibility = Visibility.Visible;
        StackInsertSelectedBtn.ToolTip = $"Insert '{asset.Title}' into On-Air Stack at selected position";
    }

    private void ApplyGlobalModes(bool previewMode, bool deleteMode)
    {
        if (previewMode || deleteMode)
            _stackMoveSourceItem = null;

        if (previewMode)
        {
            StackModeBanner.Background = new SolidColorBrush(Color.FromRgb(15, 61, 46));
            StackModeBanner.BorderBrush = new SolidColorBrush(Color.FromRgb(34, 197, 94));
            StackModeBannerText.Text = "🎧 PREVIEW MODE ACTIVE — Click any Stack event to audition on isolated PFL/Cue output (On-Air untouched)";
            StackModeBanner.Visibility = Visibility.Visible;
        }
        else if (deleteMode)
        {
            StackModeBanner.Background = new SolidColorBrush(Color.FromRgb(75, 20, 24));
            StackModeBanner.BorderBrush = new SolidColorBrush(Color.FromRgb(239, 68, 68));
            StackModeBannerText.Text = "🗑 DELETE MODE ACTIVE — Click any eligible Stack event to remove it from the queue (Library media preserved)";
            StackModeBanner.Visibility = Visibility.Visible;
        }
        else if (_stackMoveSourceItem == null)
        {
            StackModeBanner.Visibility = Visibility.Collapsed;
        }
    }

    private void ApplyTimeAnnouncerConfig(TimeAnnouncerConfigDto cfg)
    {
        _suppressTimeAnnouncerEvent = true;
        _timeConfig = cfg;
        TimeAnnouncerEnabledCheck.IsChecked = cfg.Enabled;
        TimeAnnouncer24HrCheck.IsChecked = cfg.Use24HourFormat;
        TimeAnnouncerPipsCheck.IsChecked = cfg.IncludePipsBeforeTopOfHour;
        TimeAnnouncerIntervalCombo.SelectedIndex = cfg.Interval switch
        {
            TimeAnnouncementInterval.Disabled => 0,
            TimeAnnouncementInterval.Every15Minutes => 1,
            TimeAnnouncementInterval.Every30Minutes => 2,
            _ => 3
        };
        _suppressTimeAnnouncerEvent = false;
    }

    // --- Transport & Modes ---
    private async void PlayPauseButton_Click(object sender, RoutedEventArgs e)
    {
        if (_store == null) return;
        bool shouldPause = _store.Telemetry?.Status is PlaybackStatus.Playing or PlaybackStatus.Crossfading;
        var res = shouldPause
            ? await _store.Client.PauseWithResultAsync()
            : await _store.Client.PlayWithResultAsync();
        if (!res.Ok) StatusMessageChanged?.Invoke($"⚠ {res.Message}");
    }

    private async void NextButton_Click(object sender, RoutedEventArgs e)
    {
        if (_store == null) return;
        var res = await _store.Client.NextWithResultAsync(crossfade: true);
        if (!res.Ok) StatusMessageChanged?.Invoke($"⚠ {res.Message}");
    }

    private async void NextHardCutButton_Click(object sender, RoutedEventArgs e)
    {
        MoreTransportModesBtn.IsChecked = false;
        if (_store == null) return;
        var res = await _store.Client.NextWithResultAsync(crossfade: false);
        if (!res.Ok) StatusMessageChanged?.Invoke($"⚠ {res.Message}");
    }

    private async void ReloadStoppedItem_Click(object sender, RoutedEventArgs e)
    {
        if (_store == null) return;

        var reloadRes = await _store.ExecuteRundownCommandAsync(new RundownCommandRequestDto
        {
            Command = RundownCommandType.ReloadLastStopped,
            OperatedBy = "STACK_RELOAD"
        });

        if (reloadRes.Ok && reloadRes.AffectedItemIds.Count > 0)
        {
            var playRes = await _store.ExecuteRundownCommandAsync(new RundownCommandRequestDto
            {
                Command = RundownCommandType.PlayNow,
                TargetItemId = reloadRes.AffectedItemIds[0],
                ExpectedRundownVersion = reloadRes.Version,
                Crossfade = false,
                OperatedBy = "STACK_RELOAD"
            });
            StatusMessageChanged?.Invoke(playRes.Ok
                ? $"↺ Reloaded and restarted '{_lastActiveOrStoppedItem?.Title ?? "last track"}' from the beginning."
                : $"⚠ {playRes.Message}");
            return;
        }

        if (_lastActiveOrStoppedItem != null && !string.IsNullOrWhiteSpace(_lastActiveOrStoppedItem.MediaId))
        {
            var insRes = await _store.ExecuteRundownCommandAsync(new RundownCommandRequestDto
            {
                Command = RundownCommandType.Insert,
                MediaId = _lastActiveOrStoppedItem.MediaId,
                PositionMode = RundownInsertPositionMode.Next,
                Source = PlaybackSourceType.LiveAssistManual,
                OperatedBy = "STACK_RELOAD"
            });
            if (insRes.Ok && insRes.AffectedItemIds.Count > 0)
            {
                await _store.ExecuteRundownCommandAsync(new RundownCommandRequestDto
                {
                    Command = RundownCommandType.PlayNow,
                    TargetItemId = insRes.AffectedItemIds[0],
                    ExpectedRundownVersion = insRes.Version,
                    Crossfade = false,
                    OperatedBy = "STACK_RELOAD"
                });
                StatusMessageChanged?.Invoke($"↺ Reloaded and restarted '{_lastActiveOrStoppedItem.Title}' from the beginning.");
                return;
            }
        }

        StatusMessageChanged?.Invoke(string.IsNullOrWhiteSpace(reloadRes.Message)
            ? "No stopped event available to reload."
            : $"⚠ {reloadRes.Message}");
    }

    private async void StopButton_Click(object sender, RoutedEventArgs e)
    {
        if (_store == null) return;
        var confirm = MessageBox.Show("Stop current on-air audio playback immediately?\n(Cartwall channels and PFL monitor remain isolated.)", "Confirm On-Air Stop", MessageBoxButton.YesNo, MessageBoxImage.Warning);
        if (confirm != MessageBoxResult.Yes) return;

        var res = await _store.Client.StopWithResultAsync(fadeOutMs: 150);
        await _store.RefreshQueueAsync();
        StatusMessageChanged?.Invoke(res.Ok ? "⏹ Stopped main on-air deck (Cartwall & PFL untouched)." : $"⚠ {res.Message}");
        StopRequestedConfirmed?.Invoke();
    }

    private async void RepeatTrackToggle_Click(object sender, RoutedEventArgs e)
    {
        if (_store == null) return;
        bool enabled = RepeatTrackToggleBtn.IsChecked == true;
        var res = await _store.Client.SaveSystemSettingsWithResultAsync(new Dictionary<string, string> { ["RepeatTrackEnabled"] = enabled.ToString().ToLowerInvariant() });
        StatusMessageChanged?.Invoke(res.Ok ? (enabled ? "Repeat track: Enabled" : "Repeat track: Disabled") : $"⚠ {res.Message}");
    }

    private async void StopAfterTrackToggle_Click(object sender, RoutedEventArgs e)
    {
        if (_suppressStopAfterEvent || _store == null) return;
        bool enabled = StopAfterTrackToggleBtn.IsChecked == true;
        var res = await _store.Client.SetModeWithResultAsync(enabled ? OperatingMode.LiveAssist : OperatingMode.Automated);
        StatusMessageChanged?.Invoke(res.Ok ? (enabled ? "Stop after current track: Enabled (Manual)" : "Stop after current track: Disabled (Automatic)") : $"⚠ {res.Message}");
    }

    private async void ShufflePlaylistToggle_Click(object sender, RoutedEventArgs e)
    {
        if (_store == null) return;
        bool enabled = ShufflePlaylistToggleBtn.IsChecked == true;
        var res = await _store.Client.SaveSystemSettingsWithResultAsync(new Dictionary<string, string> { ["ShuffleEnabled"] = enabled.ToString().ToLowerInvariant() });
        if (!res.Ok)
        {
            StatusMessageChanged?.Invoke($"⚠ {res.Message}");
            return;
        }
        if (enabled)
        {
            var shufRes = await _store.ExecuteRundownCommandAsync(new RundownCommandRequestDto
            {
                Command = RundownCommandType.Shuffle,
                OperatedBy = "STUDIO_OP"
            });
            StatusMessageChanged?.Invoke(shufRes.Ok ? $"✔ {shufRes.Message}" : $"⚠ {shufRes.Message}");
            return;
        }
        StatusMessageChanged?.Invoke("Shuffle: Disabled");
    }

    private async void RepeatPlaylistToggle_Click(object sender, RoutedEventArgs e)
    {
        if (_store == null) return;
        bool enabled = RepeatPlaylistToggleBtn.IsChecked == true;
        var res = await _store.Client.SaveSystemSettingsWithResultAsync(new Dictionary<string, string> { ["RepeatPlaylistEnabled"] = enabled.ToString().ToLowerInvariant() });
        StatusMessageChanged?.Invoke(res.Ok ? (enabled ? "Repeat playlist: Enabled" : "Repeat playlist: Disabled") : $"⚠ {res.Message}");
    }

    private async void MasterVolumeSlider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (_suppressVolumeEvent || _store == null) return;
        try { await _store.Client.SetVolumeAsync(e.NewValue); } catch { }
    }

    private async void TimeAnnouncerSetting_Changed(object sender, RoutedEventArgs e) => await PushTimeAnnouncerSettingsAsync();
    private async void TimeAnnouncerIntervalCombo_SelectionChanged(object sender, SelectionChangedEventArgs e) => await PushTimeAnnouncerSettingsAsync();

    private async Task PushTimeAnnouncerSettingsAsync()
    {
        if (_suppressTimeAnnouncerEvent || _store == null) return;
        try
        {
            var interval = TimeAnnouncerIntervalCombo.SelectedIndex switch
            {
                0 => TimeAnnouncementInterval.Disabled,
                1 => TimeAnnouncementInterval.Every15Minutes,
                2 => TimeAnnouncementInterval.Every30Minutes,
                _ => TimeAnnouncementInterval.TopOfHourOnly
            };
            _timeConfig = _timeConfig with
            {
                Enabled = TimeAnnouncerEnabledCheck.IsChecked == true,
                Interval = interval,
                Use24HourFormat = TimeAnnouncer24HrCheck.IsChecked == true,
                IncludePipsBeforeTopOfHour = TimeAnnouncerPipsCheck.IsChecked == true
            };
            var saved = await _store.Client.SaveTimeAnnouncerConfigAsync(_timeConfig);
            if (saved != null) _timeConfig = saved;
        }
        catch { }
    }

    // --- Queue Toolbar & Card Actions ---
    private void StackMoveModeBtn_Click(object sender, RoutedEventArgs e)
    {
        if (QueueDataGrid.SelectedItem is not QueueItemDto selected)
        {
            StatusMessageChanged?.Invoke("Select an upcoming Stack event first, then click '↕ Move' and click the destination event.");
            return;
        }
        if (selected.IsCurrentPlaying)
        {
            StatusMessageChanged?.Invoke("Cannot move the currently playing on-air track.");
            return;
        }
        if (selected.IsRtmsLocked)
        {
            MessageBox.Show("This scheduled commercial event is protected by Krystal RTMS and cannot be moved.", "Protected Event", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        _store?.SetGlobalModes(false, false);
        _stackMoveSourceItem = selected;
        StackModeBanner.Background = new SolidColorBrush(Color.FromRgb(30, 58, 95));
        StackModeBanner.BorderBrush = new SolidColorBrush(Color.FromRgb(96, 165, 250));
        StackModeBannerText.Text = $"↕ MOVE MODE: Moving '{selected.Title}' — click the ▶ button on the destination row to place it there";
        StackModeBanner.Visibility = Visibility.Visible;
    }

    private void CancelStackMoveMode()
    {
        _stackMoveSourceItem = null;
        if (_store != null && !_store.GlobalPreviewMode && !_store.GlobalDeleteMode)
            StackModeBanner.Visibility = Visibility.Collapsed;
    }

    private void CancelStackModeBtn_Click(object sender, RoutedEventArgs e)
    {
        _stackMoveSourceItem = null;
        CancelModesRequested?.Invoke();
        StackModeBanner.Visibility = Visibility.Collapsed;
    }

    private async void PlayQueueRowCard_Click(object sender, RoutedEventArgs e)
    {
        if (_store == null || sender is not Button btn || btn.Tag is not QueueItemDto item) return;

        if (_store.GlobalPreviewMode)
        {
            if (string.IsNullOrWhiteSpace(item.MediaId)) return;
            if (CueMediaRequested != null) await CueMediaRequested(item.MediaId, item.CustomStartMs > 0 ? item.CustomStartMs : null);
            StatusMessageChanged?.Invoke($"🎧 Previewing '{item.Title}' on isolated PFL/Cue output.");
            return;
        }

        if (_store.GlobalDeleteMode)
        {
            if (item.IsProtected)
            {
                MessageBox.Show("This scheduled event is protected and cannot be deleted from the Stack.", "Protected Event", MessageBoxButton.OK, MessageBoxImage.Warning);
                return;
            }
            var rmRes = await _store.ExecuteRundownCommandAsync(new RundownCommandRequestDto
            {
                Command = RundownCommandType.Remove,
                TargetItemId = item.Id,
                OperatedBy = "STUDIO_OP"
            });
            StatusMessageChanged?.Invoke(rmRes.Ok
                ? $"🗑 Removed '{item.Title}' from Stack (Library asset preserved; recoverable via Playlist Undelete)."
                : $"⚠ {rmRes.Message}");
            return;
        }

        if (_stackMoveSourceItem != null)
        {
            if (_stackMoveSourceItem.Id == item.Id)
            {
                CancelStackMoveMode();
                return;
            }
            var mvRes = await _store.ExecuteRundownCommandAsync(new RundownCommandRequestDto
            {
                Command = RundownCommandType.Move,
                TargetItemId = _stackMoveSourceItem.Id,
                AnchorItemId = item.Id,
                PositionMode = RundownInsertPositionMode.BeforeItem,
                OperatedBy = "STUDIO_OP"
            });
            StatusMessageChanged?.Invoke(mvRes.Ok ? $"✔ {mvRes.Message}" : $"⚠ {mvRes.Message}");
            CancelStackMoveMode();
            return;
        }

        if (item.IsMissing)
        {
            MessageBox.Show($"Cannot play '{item.Title}': media file is missing or unavailable on disk.", "Missing Media", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        if (_store == null) return;
        if (item.IsCurrentPlaying)
        {
            StatusMessageChanged?.Invoke($"'{item.Title}' is already playing on air.");
            return;
        }
        var playRes = await _store.ExecuteRundownCommandAsync(new RundownCommandRequestDto
        {
            Command = RundownCommandType.PlayNow,
            TargetItemId = item.Id,
            Crossfade = true,
            OperatedBy = "STUDIO_OP"
        });
        StatusMessageChanged?.Invoke(playRes.Ok ? $"▶ Fired '{item.Title}' on air." : $"⚠ {playRes.Message}");
    }

    private async void CueQueueRowCard_Click(object sender, RoutedEventArgs e)
    {
        e.Handled = true;
        if (sender is Button btn && btn.Tag is QueueItemDto item && !string.IsNullOrWhiteSpace(item.MediaId) && CueMediaRequested != null)
            await CueMediaRequested(item.MediaId, item.CustomStartMs > 0 ? item.CustomStartMs : null);
    }

    private async void RemoveQueueRowCard_Click(object sender, RoutedEventArgs e)
    {
        e.Handled = true;
        if (_store == null || sender is not Button btn || btn.Tag is not QueueItemDto item) return;

        if (item.IsProtected)
        {
            MessageBox.Show("This scheduled spot is protected and cannot be removed.", "Protected Spot", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        var rmRes = await _store.ExecuteRundownCommandAsync(new RundownCommandRequestDto
        {
            Command = RundownCommandType.Remove,
            TargetItemId = item.Id,
            OperatedBy = "STUDIO_OP"
        });
        StatusMessageChanged?.Invoke(rmRes.Ok ? $"Removed '{item.Title}' from Broadcast Playlist." : $"⚠ {rmRes.Message}");
    }

    private void StackImportMenuBtn_Click(object sender, RoutedEventArgs e)
    {
        var menu = new ContextMenu
        {
            PlacementTarget = StackImportMenuBtn,
            Placement = System.Windows.Controls.Primitives.PlacementMode.Bottom,
            Background = new SolidColorBrush(Color.FromRgb(15, 23, 42)),
            Foreground = Brushes.White,
            BorderBrush = new SolidColorBrush(Color.FromRgb(51, 65, 85))
        };

        var filesItem = new MenuItem { Header = "🎵  Import Audio Files..." };
        filesItem.Click += QuickAddFilesToPlaylist_Click;

        var folderItem = new MenuItem { Header = "📁  Import Folder (with Subfolders)..." };
        folderItem.Click += QuickAddFolderToPlaylist_Click;

        menu.Items.Add(filesItem);
        menu.Items.Add(folderItem);
        StackImportMenuBtn.ContextMenu = menu;
        menu.IsOpen = true;
    }

    private async void QuickAddFilesToPlaylist_Click(object sender, RoutedEventArgs e)
    {
        var dlg = new OpenFileDialog
        {
            Title = "Import Audio Files Directly to Broadcast Playlist",
            Filter = StudioUiHelpers.AudioFileDialogFilter,
            Multiselect = true
        };
        if (dlg.ShowDialog() == true && ExternalFilesDropRequested != null)
            await ExternalFilesDropRequested(dlg.FileNames, true);
    }

    private void BrowseStackBtn_Click(object sender, RoutedEventArgs e)
    {
        if (_store == null) return;
        var selectedQueueRow = QueueDataGrid.SelectedItem as QueueItemDto;
        string? anchorId = selectedQueueRow != null && !selectedQueueRow.IsCurrentPlaying ? selectedQueueRow.Id : null;

        var win = new Window
        {
            Title = "Universal Media Browser — Add to Broadcast Stack",
            Width = 840,
            Height = 560,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            Owner = Window.GetWindow(this),
            Background = new SolidColorBrush(Color.FromRgb(11, 17, 28)),
            Foreground = Brushes.White
        };

        var root = new Grid { Margin = new Thickness(10) };
        root.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });

        var browser = new BroadcastMediaBrowserControl();
        browser.AttachStateStore(_store);
        browser.ConfigurePickerMode(isPickerMode: true, headerLabel: "STACK MEDIA PICKER (MULTI-SELECT & PFL)");
        if (CueMediaRequested != null)
            browser.CueAssetRequested += asset => CueMediaRequested.Invoke(asset.Id, asset.CueInMs > 0 ? asset.CueInMs : null);
        Grid.SetRow(browser, 0);

        var footer = new DockPanel { Margin = new Thickness(0, 8, 0, 0) };
        var posCombo = new ComboBox { Width = 210, SelectedIndex = anchorId != null ? 0 : 2, Margin = new Thickness(6, 0, 10, 0) };
        posCombo.Items.Add(anchorId != null ? $"Above Selected ('{selectedQueueRow!.Title}')" : "Next-to-Play (#1)");
        posCombo.Items.Add("Next-to-Play (#1)");
        posCombo.Items.Add("End of Stack");

        var insertBtn = new Button { Content = "➕ Insert Selected to Stack", Padding = new Thickness(14, 6, 14, 6), Margin = new Thickness(0, 0, 8, 0), Background = new SolidColorBrush(Color.FromRgb(30, 136, 229)), Foreground = Brushes.White, IsDefault = true };
        var closeBtn = new Button { Content = "Close", Padding = new Thickness(12, 6, 12, 6), Background = new SolidColorBrush(Color.FromRgb(30, 41, 59)), Foreground = Brushes.White, IsCancel = true };
        var btns = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right };
        btns.Children.Add(insertBtn);
        btns.Children.Add(closeBtn);
        DockPanel.SetDock(btns, Dock.Right);

        var leftPanel = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        leftPanel.Children.Add(new TextBlock { Text = "Insert at:", VerticalAlignment = VerticalAlignment.Center, Foreground = Brushes.LightGray });
        leftPanel.Children.Add(posCombo);

        var dlgStatus = new TextBlock { VerticalAlignment = VerticalAlignment.Center, Foreground = new SolidColorBrush(Color.FromRgb(74, 222, 128)), TextTrimming = TextTrimming.CharacterEllipsis };
        leftPanel.Children.Add(dlgStatus);

        footer.Children.Add(btns);
        footer.Children.Add(leftPanel);
        Grid.SetRow(footer, 1);

        async Task InsertOrderedAsync(IReadOnlyList<MediaItemDto> chosen)
        {
            if (chosen.Count == 0) return;
            var mode = posCombo.SelectedIndex switch
            {
                0 => anchorId != null ? RundownInsertPositionMode.BeforeItem : RundownInsertPositionMode.Next,
                1 => RundownInsertPositionMode.Next,
                _ => RundownInsertPositionMode.End
            };

            var res = await _store.ExecuteRundownCommandAsync(new RundownCommandRequestDto
            {
                Command = chosen.Count == 1 ? RundownCommandType.Insert : RundownCommandType.InsertBatch,
                MediaId = chosen.Count == 1 ? chosen[0].Id : null,
                MediaIds = chosen.Count > 1 ? chosen.Select(m => m.Id).ToList() : new List<string>(),
                AnchorItemId = mode == RundownInsertPositionMode.BeforeItem ? anchorId : null,
                PositionMode = mode,
                Source = PlaybackSourceType.LiveAssistManual,
                OperatedBy = "STACK_BROWSER"
            });

            string msg = res.Ok ? $"✔ {res.Message}" : $"⚠ {res.Message}";
            dlgStatus.Text = msg;
            dlgStatus.Foreground = new SolidColorBrush(res.Ok ? Color.FromRgb(74, 222, 128) : Color.FromRgb(251, 191, 36));
            StatusMessageChanged?.Invoke(msg);
        }

        insertBtn.Click += async (_, _) => await InsertOrderedAsync(browser.SelectedAssetsOrdered);
        browser.AssetsActivatedRequested += async assets => await InsertOrderedAsync(assets);
        closeBtn.Click += (_, _) => win.Close();

        root.Children.Add(browser);
        root.Children.Add(footer);
        win.Content = root;
        win.Show();
        browser.FocusSearchBox();
    }

    private async void QuickAddFolderToPlaylist_Click(object sender, RoutedEventArgs e)
    {
        var dlg = new OpenFolderDialog
        {
            Title = "Scan Folder and Add All Audio Tracks to Broadcast Playlist",
            Multiselect = true
        };
        if (dlg.ShowDialog() == true && ExternalFilesDropRequested != null)
            await ExternalFilesDropRequested(dlg.FolderNames, true);
    }

    private async void PlaySelectedQueueItem_Click(object sender, RoutedEventArgs e)
    {
        if (_store == null || QueueDataGrid.SelectedItem is not QueueItemDto item) return;
        if (item.IsCurrentPlaying)
        {
            StatusMessageChanged?.Invoke($"'{item.Title}' is already playing on air.");
            return;
        }
        if (item.IsMissing)
        {
            MessageBox.Show($"Cannot play '{item.Title}': media file is missing or unavailable on disk.", "Missing Media", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }
        var res = await _store.ExecuteRundownCommandAsync(new RundownCommandRequestDto
        {
            Command = RundownCommandType.PlayNow,
            TargetItemId = item.Id,
            Crossfade = true,
            OperatedBy = "STUDIO_OP"
        });
        StatusMessageChanged?.Invoke(res.Ok ? $"▶ Fired '{item.Title}' on air." : $"⚠ {res.Message}");
    }

    private async void StackCtxMoveTop_Click(object sender, RoutedEventArgs e)
    {
        if (_store != null && QueueDataGrid.SelectedItem is QueueItemDto item && !item.IsCurrentPlaying && !item.IsProtected)
        {
            var res = await _store.ExecuteRundownCommandAsync(new RundownCommandRequestDto
            {
                Command = RundownCommandType.Jump,
                TargetItemId = item.Id,
                OperatedBy = "STUDIO_OP"
            });
            StatusMessageChanged?.Invoke(res.Ok ? $"↦ {res.Message}" : $"⚠ {res.Message}");
        }
    }

    private async void StackCtxCue_Click(object sender, RoutedEventArgs e)
    {
        if (QueueDataGrid.SelectedItem is QueueItemDto item && !string.IsNullOrWhiteSpace(item.MediaId) && CueMediaRequested != null)
            await CueMediaRequested(item.MediaId, item.CustomStartMs > 0 ? item.CustomStartMs : null);
    }

    private async void RemoveSelectedQueueItem_Click(object sender, RoutedEventArgs e)
    {
        if (_store == null || QueueDataGrid.SelectedItem is not QueueItemDto item) return;
        if (item.IsCurrentPlaying)
        {
            StatusMessageChanged?.Invoke("Cannot remove the currently playing on-air track. Use Next or Stop first.");
            return;
        }
        if (item.IsProtected)
        {
            MessageBox.Show("This scheduled event is protected and cannot be deleted from the live queue.", "Protected Event", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }
        var res = await _store.ExecuteRundownCommandAsync(new RundownCommandRequestDto
        {
            Command = RundownCommandType.Remove,
            TargetItemId = item.Id,
            OperatedBy = "STUDIO_OP"
        });
        StatusMessageChanged?.Invoke(res.Ok ? $"✕ Removed '{item.Title}' from Stack." : $"⚠ {res.Message}");
    }

    private async void MoveQueueItemUp_Click(object sender, RoutedEventArgs e)
    {
        if (_store == null || QueueDataGrid.SelectedItem is not QueueItemDto item) return;
        if (item.IsCurrentPlaying)
        {
            StatusMessageChanged?.Invoke("Cannot move the currently playing on-air track.");
            return;
        }
        if (item.IsProtected)
        {
            MessageBox.Show("Scheduled spots are protected at their designated break position.", "Protected Event", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }
        int targetIdx = Math.Max(0, item.Position - 2);
        var res = await _store.ExecuteRundownCommandAsync(new RundownCommandRequestDto
        {
            Command = RundownCommandType.Reorder,
            TargetItemId = item.Id,
            PositionMode = RundownInsertPositionMode.AtIndex,
            TargetZeroBasedIndex = targetIdx,
            OperatedBy = "STUDIO_OP"
        });
        StatusMessageChanged?.Invoke(res.Ok ? $"▲ Moved '{item.Title}' up." : $"⚠ {res.Message}");
    }

    private async void MoveQueueItemDown_Click(object sender, RoutedEventArgs e)
    {
        if (_store == null || QueueDataGrid.SelectedItem is not QueueItemDto item) return;
        if (item.IsCurrentPlaying)
        {
            StatusMessageChanged?.Invoke("Cannot move the currently playing on-air track.");
            return;
        }
        if (item.IsProtected)
        {
            MessageBox.Show("Scheduled spots are protected at their designated break position.", "Protected Event", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }
        var res = await _store.ExecuteRundownCommandAsync(new RundownCommandRequestDto
        {
            Command = RundownCommandType.Reorder,
            TargetItemId = item.Id,
            PositionMode = RundownInsertPositionMode.AtIndex,
            TargetZeroBasedIndex = item.Position,
            OperatedBy = "STUDIO_OP"
        });
        StatusMessageChanged?.Invoke(res.Ok ? $"▼ Moved '{item.Title}' down." : $"⚠ {res.Message}");
    }

    private async void SaveQueueAsPlaylist_Click(object sender, RoutedEventArgs e)
    {
        if (_store == null) return;
        var currentQueue = _store.LiveQueue;
        if (currentQueue.Count == 0)
        {
            MessageBox.Show("The Broadcast Playlist queue is currently empty. Add tracks first (+ File or folder), then click Save as Playlist.", "Empty Queue", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        string plName = $"Broadcast Rotation ({DateTime.Now:MMM dd HH:mm})";
        string plId = $"PL-{Guid.NewGuid().ToString("N")[..8].ToUpperInvariant()}";

        var pl = new PlaylistDto
        {
            Id = plId,
            Name = plName,
            Description = "Saved from On-Air Broadcast Playlist",
            RepeatMode = "Loop",
            ShuffleEnabled = false,
            IsFallback = true,
            Items = currentQueue.Select((q, i) => new PlaylistItemDto
            {
                Id = Guid.NewGuid().ToString("N"),
                PlaylistId = plId,
                MediaId = q.MediaId,
                Position = i + 1,
                Title = q.Title,
                Artist = q.Artist,
                CategoryName = q.CategoryName,
                DurationMs = q.DurationMs,
                CustomCueInMs = q.CustomStartMs,
                CustomCueOutMs = q.CustomEndMs,
                CrossfadeMs = q.CrossfadeMs
            }).ToList()
        };

        var saveRes = await _store.Client.SavePlaylistWithResultAsync(pl);
        if (!saveRes.Ok)
        {
            StatusMessageChanged?.Invoke($"⚠ {saveRes.Message}");
            return;
        }
        await _store.RefreshPlaylistsAsync();
        StatusMessageChanged?.Invoke($"Saved {pl.Items.Count} queue tracks as playlist '{plName}' (also enabled as 24/7 Fallback Rotation).");
    }

    private async void StackInsertSelectedBtn_Click(object sender, RoutedEventArgs e)
    {
        if (_store?.SelectedLibraryAsset == null) return;
        var asset = _store.SelectedLibraryAsset;
        if (asset.IsMissing || !File.Exists(asset.FilePath))
        {
            MessageBox.Show("Cannot insert selected asset: file is missing or unavailable.", "Media Unavailable", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }
        var targetRow = QueueDataGrid.SelectedItem as QueueItemDto;
        var res = await _store.ExecuteRundownCommandAsync(new RundownCommandRequestDto
        {
            Command = RundownCommandType.Insert,
            MediaId = asset.Id,
            AnchorItemId = targetRow?.IsCurrentPlaying == false ? targetRow.Id : null,
            PositionMode = targetRow?.IsCurrentPlaying == false ? RundownInsertPositionMode.BeforeItem : RundownInsertPositionMode.Next,
            Source = PlaybackSourceType.LiveAssistManual,
            OperatedBy = "LIBRARY_STACK"
        });
        StatusMessageChanged?.Invoke(res.Ok ? $"✔ {res.Message}" : $"⚠ {res.Message}");
    }

    private void QueueDataGrid_PreviewMouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        _dragStartPoint = e.GetPosition(null);
        var row = StudioUiHelpers.FindVisualParent<DataGridRow>(e.OriginalSource as DependencyObject);
        _draggedQueueItem = row?.Item as QueueItemDto;
    }

    private void QueueDataGrid_MouseMove(object sender, MouseEventArgs e)
    {
        if (e.LeftButton == MouseButtonState.Pressed && _draggedQueueItem != null)
        {
            Point mousePos = e.GetPosition(null);
            Vector diff = _dragStartPoint - mousePos;
            if (Math.Abs(diff.X) > SystemParameters.MinimumHorizontalDragDistance ||
                Math.Abs(diff.Y) > SystemParameters.MinimumVerticalDragDistance)
            {
                if (_draggedQueueItem.IsRtmsLocked) return;
                DragDrop.DoDragDrop(QueueDataGrid, _draggedQueueItem, DragDropEffects.Move);
                _draggedQueueItem = null;
            }
        }
    }

    private void ClearDragHighlightRow()
    {
        if (_dragHighlightRow != null)
        {
            _dragHighlightRow.Tag = null;
            _dragHighlightRow = null;
        }
    }

    private void QueueDataGrid_DragOver(object sender, DragEventArgs e)
    {
        bool acceptsDrop = e.Data.GetDataPresent(DataFormats.FileDrop) ||
                           e.Data.GetDataPresent(typeof(List<MediaItemDto>)) ||
                           e.Data.GetDataPresent(typeof(MediaItemDto)) ||
                           e.Data.GetDataPresent(typeof(CartWallItemDto)) ||
                           e.Data.GetDataPresent(typeof(QueueItemDto));
        if (!acceptsDrop)
        {
            e.Effects = DragDropEffects.None;
            ClearDragHighlightRow();
            e.Handled = true;
            return;
        }

        e.Effects = e.Data.GetDataPresent(typeof(QueueItemDto)) ? DragDropEffects.Move : DragDropEffects.Copy;
        var row = StudioUiHelpers.FindVisualParent<DataGridRow>(e.OriginalSource as DependencyObject);
        if (row?.Item is QueueItemDto targetItem && (targetItem.IsCurrentPlaying || targetItem.IsProtected))
            row = null;

        if (!ReferenceEquals(_dragHighlightRow, row))
        {
            ClearDragHighlightRow();
            if (row != null)
            {
                row.Tag = "DropHere";
                _dragHighlightRow = row;
            }
        }
        e.Handled = true;
    }

    private void QueueDataGrid_DragLeave(object sender, DragEventArgs e)
    {
        ClearDragHighlightRow();
    }

    private async void QueueDataGrid_Drop(object sender, DragEventArgs e)
    {
        ClearDragHighlightRow();
        if (_store == null) return;

        if (e.Data.GetDataPresent(DataFormats.FileDrop) &&
            e.Data.GetData(DataFormats.FileDrop) is string[] paths &&
            paths.Length > 0)
        {
            if (ExternalFilesDropRequested != null)
                await ExternalFilesDropRequested(paths, true);
            return;
        }

        if (e.Data.GetDataPresent(typeof(List<MediaItemDto>)) &&
            e.Data.GetData(typeof(List<MediaItemDto>)) is List<MediaItemDto> mediaList &&
            mediaList.Count > 0)
        {
            var dropRow = StudioUiHelpers.FindVisualParent<DataGridRow>(e.OriginalSource as DependencyObject);
            var targetQueueRow = dropRow?.Item as QueueItemDto;
            var res = await _store.ExecuteRundownCommandAsync(new RundownCommandRequestDto
            {
                Command = mediaList.Count == 1 ? RundownCommandType.Insert : RundownCommandType.InsertBatch,
                MediaId = mediaList.Count == 1 ? mediaList[0].Id : null,
                MediaIds = mediaList.Count > 1 ? mediaList.Select(m => m.Id).ToList() : new List<string>(),
                AnchorItemId = targetQueueRow != null && !targetQueueRow.IsCurrentPlaying ? targetQueueRow.Id : null,
                PositionMode = targetQueueRow != null && !targetQueueRow.IsCurrentPlaying ? RundownInsertPositionMode.BeforeItem : RundownInsertPositionMode.End,
                Source = PlaybackSourceType.LiveAssistManual,
                OperatedBy = "STACK_DROP"
            });
            StatusMessageChanged?.Invoke(res.Ok ? $"✔ {res.Message}" : $"⚠ {res.Message}");
            return;
        }

        if (e.Data.GetDataPresent(typeof(MediaItemDto)) &&
            e.Data.GetData(typeof(MediaItemDto)) is MediaItemDto media)
        {
            var dropRow = StudioUiHelpers.FindVisualParent<DataGridRow>(e.OriginalSource as DependencyObject);
            var targetQueueRow = dropRow?.Item as QueueItemDto;
            var res = await _store.ExecuteRundownCommandAsync(new RundownCommandRequestDto
            {
                Command = RundownCommandType.Insert,
                MediaId = media.Id,
                AnchorItemId = targetQueueRow != null && !targetQueueRow.IsCurrentPlaying ? targetQueueRow.Id : null,
                PositionMode = targetQueueRow != null && !targetQueueRow.IsCurrentPlaying ? RundownInsertPositionMode.BeforeItem : RundownInsertPositionMode.End,
                Source = PlaybackSourceType.LiveAssistManual,
                OperatedBy = "STACK_DROP"
            });
            StatusMessageChanged?.Invoke(res.Ok ? $"✔ {res.Message}" : $"⚠ {res.Message}");
            return;
        }

        if (e.Data.GetDataPresent(typeof(CartWallItemDto)) &&
            e.Data.GetData(typeof(CartWallItemDto)) is CartWallItemDto cart)
        {
            if (string.IsNullOrWhiteSpace(cart.MediaId))
            {
                StatusMessageChanged?.Invoke($"Cart slot '{cart.ShortcutKey}' is empty. Assign an audio track onto it first.");
                return;
            }

            var dropRow = StudioUiHelpers.FindVisualParent<DataGridRow>(e.OriginalSource as DependencyObject);
            var targetQueueRow = dropRow?.Item as QueueItemDto;
            var res = await _store.ExecuteRundownCommandAsync(new RundownCommandRequestDto
            {
                Command = RundownCommandType.Insert,
                MediaId = cart.MediaId,
                AnchorItemId = targetQueueRow != null && !targetQueueRow.IsCurrentPlaying ? targetQueueRow.Id : null,
                PositionMode = targetQueueRow != null && !targetQueueRow.IsCurrentPlaying ? RundownInsertPositionMode.BeforeItem : RundownInsertPositionMode.End,
                Source = PlaybackSourceType.CartWall,
                OperatedBy = "CART_DROP"
            });
            StatusMessageChanged?.Invoke(res.Ok ? $"✔ Dragged Cart [{cart.ShortcutKey}] '{cart.Label}' into Broadcast Playlist." : $"⚠ {res.Message}");
            return;
        }

        if (!e.Data.GetDataPresent(typeof(QueueItemDto))) return;
        var droppedItem = e.Data.GetData(typeof(QueueItemDto)) as QueueItemDto;
        if (droppedItem == null || droppedItem.IsCurrentPlaying || droppedItem.IsProtected) return;

        var targetRow = StudioUiHelpers.FindVisualParent<DataGridRow>(e.OriginalSource as DependencyObject);
        var targetItem = targetRow?.Item as QueueItemDto;
        if (targetItem != null && targetItem.IsProtected)
        {
            StatusMessageChanged?.Invoke("⚠ Cannot drop onto a protected scheduled break slot.");
            return;
        }

        if (targetItem != null && string.Equals(targetItem.Id, droppedItem.Id, StringComparison.Ordinal))
            return;

        var reorderRes = await _store.ExecuteRundownCommandAsync(new RundownCommandRequestDto
        {
            Command = RundownCommandType.Move,
            TargetItemId = droppedItem.Id,
            AnchorItemId = targetItem != null && !targetItem.IsCurrentPlaying ? targetItem.Id : null,
            PositionMode = targetItem != null && !targetItem.IsCurrentPlaying ? RundownInsertPositionMode.BeforeItem : RundownInsertPositionMode.End,
            OperatedBy = "STACK_DROP"
        });
        if (!reorderRes.Ok) StatusMessageChanged?.Invoke($"⚠ {reorderRes.Message}");
    }
}
