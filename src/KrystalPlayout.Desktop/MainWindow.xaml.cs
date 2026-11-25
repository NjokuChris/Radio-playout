using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using Microsoft.Win32;
using KrystalPlayout.Shared;

namespace KrystalPlayout.Desktop;

public partial class MainWindow : Window
{
    /// <summary>
    /// Opens the standard Windows colour picker for a Cart slot and returns the chosen colour
    /// as "#RRGGBB", or null if the operator cancelled. WinForms types are fully qualified to
    /// avoid clashing with WPF's Button/Color/MessageBox types.
    /// </summary>
    private static string? ShowColorPicker(string? currentHex)
    {
        using var dlg = new System.Windows.Forms.ColorDialog { FullOpen = true, AnyColor = true };
        try
        {
            if (!string.IsNullOrWhiteSpace(currentHex))
                dlg.Color = System.Drawing.ColorTranslator.FromHtml(currentHex);
        }
        catch { /* invalid stored colour – fall back to dialog default */ }

        if (dlg.ShowDialog() == System.Windows.Forms.DialogResult.OK)
        {
            var c = dlg.Color;
            return $"#{c.R:X2}{c.G:X2}{c.B:X2}";
        }
        return null;
    }

    private readonly StudioServiceClient _client;
    private readonly DispatcherTimer _clockTimer;
    private OperatingMode _currentMode = OperatingMode.Automated;
    private bool _liveInputActive;
    private bool _suppressVolumeEvent;
    private bool _suppressPrelistenVolumeEvent;
    private bool _suppressPrelistenScrubEvent;
    private bool _suppressTimeAnnouncerEvent;
    private int _activeCartBank = 1;
    private Point _dragStartPoint;
    private QueueItemDto? _draggedQueueItem;
    private MediaItemDto? _draggedLibraryMedia;
    private CartWallItemDto? _draggedCartItem;
    private TimeAnnouncerConfigDto _timeConfig = new();
    private PrelistenStatusDto _lastPrelistenStatus = new();
    private List<CartWallItemDto> _carts = new();

    public MainWindow()
    {
        InitializeComponent();
        PflCueDeckPanel.IsVisibleChanged += (_, _) => UpdatePflToggleLabel();
        _client = new StudioServiceClient("http://127.0.0.1:5188");

        _client.TelemetryReceived += OnTelemetryReceived;
        _client.QueueReceived += OnQueueReceived;
        _client.PlaybackLogged += OnPlaybackLogged;
        _client.ConnectionStateChanged += OnConnectionStateChanged;

        _clockTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(250) };
        _clockTimer.Tick += (_, _) =>
        {
            var now = DateTime.Now;
            WallClockText.Text = now.ToString("HH:mm:ss");
            WallDateText.Text = now.ToString("ddd, yyyy-MM-dd");
        };
        _clockTimer.Start();

        Loaded += MainWindow_Loaded;
    }

    private async void MainWindow_Loaded(object sender, RoutedEventArgs e)
    {
        bool connected = await _client.ConnectAsync();
        if (!connected)
        {
            await TryEnsureBackgroundServiceProcessRunningAsync();
            await _client.ConnectAsync();
        }

        await RefreshAllTabsAsync();

        // Support automated multi-resolution screenshot capture when launched with --capture-screenshots <outputDir>
        // (drives demo playback), or --capture-layout <outputDir> (read-only: never touches playback, queue or PFL).
        string[] args = Environment.GetCommandLineArgs();
        int idx = Array.FindIndex(args, a => string.Equals(a, "--capture-screenshots", StringComparison.OrdinalIgnoreCase));
        int layoutIdx = Array.FindIndex(args, a => string.Equals(a, "--capture-layout", StringComparison.OrdinalIgnoreCase));
        if (idx >= 0 && idx + 1 < args.Length)
        {
            string outDir = args[idx + 1];
            await CaptureTargetResolutionScreenshotsAsync(outDir);
            Application.Current.Shutdown();
        }
        else if (layoutIdx >= 0 && layoutIdx + 1 < args.Length)
        {
            await CaptureTargetResolutionScreenshotsAsync(args[layoutIdx + 1], drivePlayback: false);
            Application.Current.Shutdown();
        }
    }

    private async Task CaptureTargetResolutionScreenshotsAsync(string outputDir, bool drivePlayback = true)
    {
        Directory.CreateDirectory(outputDir);
        WindowState = WindowState.Normal;

        // Start playback and reload rotation so the screenshot reflects a rich on-air studio state with real service telemetry
        if (drivePlayback)
        try
        {
            await _client.SetLiveInputAsync(false);
            await _client.SetModeAsync(OperatingMode.Automated);
            await _client.LoadPlaylistToQueueAsync("PL-MAIN-ROTATION", replace: false);
            await _client.PlayAsync();
            var mediaList = await _client.GetMediaAsync();
            if (mediaList.Count > 1)
            {
                await _client.StartPrelistenAsync(mediaList[1].Id);
                await _client.TogglePausePrelistenAsync();
            }
            await Task.Delay(900);
            var t = await _client.GetTelemetryAsync();
            if (t != null) UpdateTelemetryUi(t);
            UpdateQueueGrid(await _client.GetQueueAsync());
        }
        catch { }

        var resolutions = new (int W, int H, string Name)[]
        {
            (1366, 768, "KrystalPlayout_Studio_1366x768.png"),
            (1600, 900, "KrystalPlayout_Studio_1600x900.png"),
            (1920, 1080, "KrystalPlayout_Studio_1920x1080.png")
        };

        foreach (var (w, h, fileName) in resolutions)
        {
            Width = w;
            Height = h;
            Measure(new Size(w, h));
            Arrange(new Rect(0, 0, w, h));
            UpdateLayout();
            await Task.Delay(350);

            var rtb = new RenderTargetBitmap(w, h, 96, 96, PixelFormats.Pbgra32);
            rtb.Render(this);

            var encoder = new PngBitmapEncoder();
            encoder.Frames.Add(BitmapFrame.Create(rtb));
            string fullPath = Path.Combine(outputDir, fileName);
            await using var fs = new FileStream(fullPath, FileMode.Create, FileAccess.Write);
            encoder.Save(fs);
        }

        if (drivePlayback)
        {
            try { await _client.StopAsync(0); } catch { }
        }
    }

    private static async Task TryEnsureBackgroundServiceProcessRunningAsync()
    {
        try
        {
            string baseDir = AppDomain.CurrentDomain.BaseDirectory;
            string serviceExe = Path.Combine(baseDir, "KrystalPlayout.Service.exe");
            if (!File.Exists(serviceExe))
            {
                string releaseServiceExe = Path.GetFullPath(Path.Combine(baseDir, "..", "..", "..", "..", "KrystalPlayout.Service", "bin", "Release", "net8.0-windows", "KrystalPlayout.Service.exe"));
                string debugServiceExe = Path.GetFullPath(Path.Combine(baseDir, "..", "..", "..", "..", "KrystalPlayout.Service", "bin", "Debug", "net8.0-windows", "KrystalPlayout.Service.exe"));
                if (File.Exists(releaseServiceExe)) serviceExe = releaseServiceExe;
                else if (File.Exists(debugServiceExe)) serviceExe = debugServiceExe;
            }

            if (File.Exists(serviceExe))
            {
                Process.Start(new ProcessStartInfo
                {
                    FileName = serviceExe,
                    CreateNoWindow = true,
                    UseShellExecute = false
                });
                await Task.Delay(1500);
            }
        }
        catch { }
    }

    private async Task RefreshAllTabsAsync()
    {
        try
        {
            var telemetry = await _client.GetTelemetryAsync();
            if (telemetry != null) UpdateTelemetryUi(telemetry);

            UpdateQueueGrid(await _client.GetQueueAsync());
            var allMedia = await _client.GetMediaAsync(MediaSearchBox.Text);
            MediaLibraryDataGrid.ItemsSource = allMedia;
            PlaylistLibraryPickerCombo.ItemsSource = allMedia;
            if (allMedia.Count > 0 && PlaylistLibraryPickerCombo.SelectedItem == null)
                PlaylistLibraryPickerCombo.SelectedIndex = 0;

            await RefreshStudioQuickSearchAsync();
            await LoadCartBankAsync(_activeCartBank);

            var playlists = await _client.GetPlaylistsAsync();
            PlaylistsListBox.ItemsSource = playlists;
            if (playlists.Count > 0 && PlaylistsListBox.SelectedItem == null)
                PlaylistsListBox.SelectedIndex = 0;

            SchedulesDataGrid.ItemsSource = await _client.GetSchedulesAsync();
            ScheduleEventsDataGrid.ItemsSource = await _client.GetScheduleEventsAsync();
            PlaybackLogsDataGrid.ItemsSource = await _client.GetPlaybackLogsAsync(200);
            AudioDevicesDataGrid.ItemsSource = await _client.GetAudioDevicesAsync();

            try
            {
                var timeState = await _client.GetTimeAnnouncerConfigAsync();
                if (timeState?.Config != null)
                {
                    ApplyTimeAnnouncerConfigToUi(timeState.Config);
                }
            }
            catch { }

            try
            {
                var settings = await _client.GetSystemSettingsAsync();
                if (settings.TryGetValue("StationName", out var stName) && !string.IsNullOrWhiteSpace(stName))
                {
                    StationIdentityText.Text = stName.ToUpperInvariant();
                    SettingStationNameBox.Text = stName;
                }
                if (settings.TryGetValue("DefaultCrossfadeMs", out var cf) && !string.IsNullOrWhiteSpace(cf))
                    SettingCrossfadeMsBox.Text = cf;
                if (settings.TryGetValue("SilenceThresholdDb", out var sthr) && !string.IsNullOrWhiteSpace(sthr))
                    SettingSilenceThresholdBox.Text = sthr;
                if (settings.TryGetValue("SilenceTimeoutSeconds", out var sto) && !string.IsNullOrWhiteSpace(sto))
                    SettingSilenceTimeoutBox.Text = sto;
                if (settings.TryGetValue("RtmsBaseUrl", out var rurl) && !string.IsNullOrWhiteSpace(rurl))
                    SettingRtmsUrlBox.Text = rurl;
            }
            catch { }

            FooterStatusText.Text = "Connected to KrystalPlayoutService (http://127.0.0.1:5188) • Independent Background Audio Engine Active";
        }
        catch (Exception ex)
        {
            FooterStatusText.Text = $"Waiting for KrystalPlayoutService ({ex.Message})";
        }
    }

    private void UpdateQueueGrid(List<QueueItemDto> queue)
    {
        QueueDataGrid.ItemsSource = queue;
        QueueCountBadgeText.Text = $"{queue.Count} ITEM{(queue.Count == 1 ? "" : "S")}";
    }

    private void OnTelemetryReceived(PlaybackTelemetryDto telemetry)
    {
        Dispatcher.InvokeAsync(() => UpdateTelemetryUi(telemetry));
    }

    private void OnQueueReceived(List<QueueItemDto> queue)
    {
        Dispatcher.InvokeAsync(() => UpdateQueueGrid(queue));
    }

    private void OnPlaybackLogged(PlaybackLogDto log)
    {
        Dispatcher.InvokeAsync(async () =>
        {
            try
            {
                PlaybackLogsDataGrid.ItemsSource = await _client.GetPlaybackLogsAsync(200);
            }
            catch { }
        });
    }

    private void OnConnectionStateChanged(bool connected)
    {
        Dispatcher.InvokeAsync(() =>
        {
            ServiceConnStatusText.Text = connected ? "SVC: ONLINE" : "SVC: RECONNECTING";
            var brush = new SolidColorBrush(connected ? Color.FromRgb(0, 230, 118) : Color.FromRgb(255, 179, 0));
            ServiceConnStatusText.Foreground = brush;
            ServiceHealthDot.Fill = brush;
            FooterStatusText.Text = connected
                ? "Connected to KrystalPlayoutService (http://127.0.0.1:5188) • Independent Background Audio Engine Active"
                : "Reconnecting to KrystalPlayoutService...";
        });
    }

    private void UpdateTelemetryUi(PlaybackTelemetryDto t)
    {
        _currentMode = t.OperatingMode;
        _liveInputActive = t.IsLiveInputActive;

        // 1. REAL ON-AIR STATE INDICATOR (Strictly reflects actual audio transmission, never merely app-open state!)
        bool isActivelyOnAir = t.Status is PlaybackStatus.Playing or PlaybackStatus.Crossfading || t.IsLiveInputActive;
        if (isActivelyOnAir)
        {
            OnAirBadgeBorder.Background = new SolidColorBrush(Color.FromRgb(211, 47, 47));
            OnAirBadgeBorder.BorderBrush = new SolidColorBrush(Color.FromRgb(255, 82, 82));
            OnAirStatusDot.Fill = new SolidColorBrush(Colors.White);
            OnAirBadgeText.Text = t.IsLiveInputActive ? "ON AIR • LIVE MIC" : "ON AIR";
            OnAirBadgeText.Foreground = new SolidColorBrush(Colors.White);
        }
        else if (t.Status == PlaybackStatus.Paused)
        {
            OnAirBadgeBorder.Background = new SolidColorBrush(Color.FromRgb(245, 124, 0));
            OnAirBadgeBorder.BorderBrush = new SolidColorBrush(Color.FromRgb(255, 183, 77));
            OnAirStatusDot.Fill = new SolidColorBrush(Colors.White);
            OnAirBadgeText.Text = "PAUSED";
            OnAirBadgeText.Foreground = new SolidColorBrush(Colors.White);
        }
        else
        {
            OnAirBadgeBorder.Background = new SolidColorBrush(Color.FromRgb(30, 41, 59));
            OnAirBadgeBorder.BorderBrush = new SolidColorBrush(Color.FromRgb(71, 85, 105));
            OnAirStatusDot.Fill = new SolidColorBrush(Color.FromRgb(148, 163, 184));
            OnAirBadgeText.Text = "STANDBY (OFF AIR)";
            OnAirBadgeText.Foreground = new SolidColorBrush(Color.FromRgb(203, 213, 225));
        }

        // 2. AUTO / LIVE ASSIST Operating Mode
        if (t.OperatingMode == OperatingMode.Automated)
        {
            ModeBadgeBorder.Background = new SolidColorBrush(Color.FromRgb(0, 200, 83));
            ModeBadgeText.Text = "AUTO PLAYOUT";
            ToggleModeButton.Content = "⇄ LIVE ASSIST";
        }
        else
        {
            ModeBadgeBorder.Background = new SolidColorBrush(Color.FromRgb(255, 179, 0));
            ModeBadgeText.Text = "LIVE ASSIST";
            ToggleModeButton.Content = "⇄ AUTO MODE";
        }

        // 3. Microphone / Live Input State
        LiveInputButton.Content = t.IsLiveInputActive ? "🎙 MIC INPUT: ON AIR" : "🎙 MIC INPUT: OFF";
        LiveInputButton.Background = new SolidColorBrush(t.IsLiveInputActive ? Color.FromRgb(211, 47, 47) : Color.FromRgb(30, 41, 59));

        // 4. Now Playing Deck
        PlaybackStateText.Text = t.Status.ToString().ToUpperInvariant();
        NowPlayingTitleText.Text = t.NowPlaying?.Title ?? "Standby — Ready for Playout";
        NowPlayingArtistText.Text = t.NowPlaying?.Artist ?? StationIdentityText.Text;
        NowPlayingCategoryText.Text = $"Category: {t.NowPlaying?.CategoryName ?? "--"}";
        NowPlayingSourceText.Text = $"Source: {t.NowPlaying?.AddedBy ?? "--"}";

        NowPlayingProgressBar.Value = Math.Clamp(t.ProgressPercent, 0, 100);
        ElapsedTimeText.Text = TimeSpan.FromMilliseconds(Math.Max(0, t.ElapsedMs)).ToString(@"mm\:ss\.f");
        TotalDurationText.Text = TimeSpan.FromMilliseconds(Math.Max(0, t.TotalDurationMs)).ToString(@"mm\:ss");
        RemainingTimeText.Text = "-" + TimeSpan.FromMilliseconds(Math.Max(0, t.RemainingMs)).ToString(@"mm\:ss\.f");

        // 5. Playlist On-Air Top Highlight Banner
        if (t.NowPlaying != null && isActivelyOnAir)
        {
            PlaylistNowPlayingRowBanner.Background = new SolidColorBrush(Color.FromRgb(13, 51, 34));
            PlaylistNowPlayingRowBanner.BorderBrush = new SolidColorBrush(Color.FromRgb(0, 200, 83));
            PlaylistBannerTitleText.Text = $"{t.NowPlaying.Title} — {t.NowPlaying.Artist} [{t.NowPlaying.CategoryName}]";
            PlaylistBannerRemainingText.Text = "-" + TimeSpan.FromMilliseconds(Math.Max(0, t.RemainingMs)).ToString(@"mm\:ss");
        }
        else
        {
            PlaylistNowPlayingRowBanner.Background = new SolidColorBrush(Color.FromRgb(23, 32, 47));
            PlaylistNowPlayingRowBanner.BorderBrush = new SolidColorBrush(Color.FromRgb(51, 65, 85));
            PlaylistBannerTitleText.Text = "Deck Standby — Select an item or click ▶ PLAY to begin broadcast";
            PlaylistBannerRemainingText.Text = "00:00";
        }

        // 6. Up Next Strip
        NextUpTitleText.Text = t.NextItem?.Title ?? "End of Queue / Fallback Standby";
        NextUpArtistText.Text = t.NextItem != null ? $"{t.NextItem.Artist} ({t.NextItem.FormattedDuration})" : "--";
        NextUpTimeText.Text = t.NextItem?.DisplayTime ?? "--:--:--";

        // 7. Stereo VU Meters
        double leftPct = Math.Clamp((t.LeftLevelDb + 60.0) / 60.0 * 100.0, 0, 100);
        double rightPct = Math.Clamp((t.RightLevelDb + 60.0) / 60.0 * 100.0, 0, 100);
        LeftVuBar.Value = leftPct;
        RightVuBar.Value = rightPct;
        LeftVuText.Text = $"{t.LeftLevelDb:F0} dB";
        RightVuText.Text = $"{t.RightLevelDb:F0} dB";

        OutputDeviceStatusText.Text = $"OUT: {t.ActiveOutputDevice}";
        RtmsStatusText.Text = $"RTMS: {t.RtmsSyncStatus} ({t.PendingRtmsSyncCount})";
        RtmsDedicatedStatusText.Text = $"{t.RtmsSyncStatus} • Pending Outbox: {t.PendingRtmsSyncCount}";
        TimeAnnouncerStatusText.Text = t.NextTimeAnnouncementSummary;
        TimeAnnouncerStatusText.Foreground = new SolidColorBrush(t.IsTimeAnnouncerEnabled ? Color.FromRgb(0, 230, 118) : Color.FromRgb(138, 155, 178));

        _suppressVolumeEvent = true;
        MasterVolumeSlider.Value = t.MasterVolumeDb;
        _suppressVolumeEvent = false;

        if (t.Prelisten != null)
        {
            UpdatePrelistenUi(t.Prelisten);
        }

        if (t.ActiveAlerts.Count > 0)
        {
            AlertBanner.Visibility = Visibility.Visible;
            AlertBannerText.Text = "⚠ " + string.Join(" | ", t.ActiveAlerts);
        }
        else
        {
            AlertBanner.Visibility = Visibility.Collapsed;
        }
    }

    // ================= NAVIGATION & COLLAPSIBLE PANEL HANDLERS =================
    private void NavRadio_Checked(object sender, RoutedEventArgs e)
    {
        if (ViewOnAirStudio == null) return;
        if (sender is not RadioButton rb || rb.Tag is not string tagStr || !int.TryParse(tagStr, out int viewIdx))
            return;

        ViewOnAirStudio.Visibility = viewIdx == 0 ? Visibility.Visible : Visibility.Collapsed;
        ViewAudioLibrary.Visibility = viewIdx == 1 ? Visibility.Visible : Visibility.Collapsed;
        ViewPlaylistManager.Visibility = viewIdx == 2 ? Visibility.Visible : Visibility.Collapsed;
        ViewScheduler.Visibility = viewIdx == 3 ? Visibility.Visible : Visibility.Collapsed;
        ViewRtmsAdvertising.Visibility = viewIdx == 4 ? Visibility.Visible : Visibility.Collapsed;
        ViewPlaybackLogs.Visibility = viewIdx == 5 ? Visibility.Visible : Visibility.Collapsed;
        ViewAudioDiagnostics.Visibility = viewIdx == 6 ? Visibility.Visible : Visibility.Collapsed;
        ViewSettings.Visibility = viewIdx == 7 ? Visibility.Visible : Visibility.Collapsed;
    }

    private void TogglePflDeckButton_Click(object sender, RoutedEventArgs e)
    {
        PflCueDeckPanel.Visibility = PflCueDeckPanel.Visibility == Visibility.Visible
            ? Visibility.Collapsed
            : Visibility.Visible;
        UpdatePflToggleLabel();
    }

    /// <summary>Keeps the bottom-toolbar PFL button label in sync, including when Cue actions auto-open the deck.</summary>
    private void UpdatePflToggleLabel()
    {
        if (TogglePflDeckLabel == null || PflCueDeckPanel == null) return;
        TogglePflDeckLabel.Text = PflCueDeckPanel.Visibility == Visibility.Visible ? "Hide PFL" : "Show PFL";
    }

    // ================= TRANSPORT & MODE HANDLERS =================
    private async void ToggleModeButton_Click(object sender, RoutedEventArgs e)
    {
        var target = _currentMode == OperatingMode.Automated ? OperatingMode.LiveAssist : OperatingMode.Automated;
        await _client.SetModeAsync(target);
    }

    private async void LiveInputButton_Click(object sender, RoutedEventArgs e)
    {
        await _client.SetLiveInputAsync(!_liveInputActive);
    }

    private async void PlayButton_Click(object sender, RoutedEventArgs e) => await _client.PlayAsync();
    private async void PauseButton_Click(object sender, RoutedEventArgs e) => await _client.PauseAsync();
    private async void NextButton_Click(object sender, RoutedEventArgs e) => await _client.NextAsync(crossfade: true);
    private async void NextHardCutButton_Click(object sender, RoutedEventArgs e) => await _client.NextAsync(crossfade: false);

    private async void StopButton_Click(object sender, RoutedEventArgs e)
    {
        var confirm = MessageBox.Show(
            "Stop current on-air audio playback immediately?",
            "Confirm On-Air Stop",
            MessageBoxButton.YesNo,
            MessageBoxImage.Warning);
        if (confirm == MessageBoxResult.Yes)
        {
            await _client.StopAsync(fadeOutMs: 250);
        }
    }

    private async void MasterVolumeSlider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (_suppressVolumeEvent || _client == null) return;
        try { await _client.SetVolumeAsync(e.NewValue); } catch { }
    }

    // ================= BROADCAST PLAYLIST & DRAG-AND-DROP REORDERING =================
    private async void PlaySelectedQueueItem_Click(object sender, RoutedEventArgs e)
    {
        if (QueueDataGrid.SelectedItem is QueueItemDto item)
        {
            await _client.PlayQueueItemNowAsync(item.Id);
        }
    }

    private async void RemoveSelectedQueueItem_Click(object sender, RoutedEventArgs e)
    {
        if (QueueDataGrid.SelectedItem is QueueItemDto item)
        {
            if (item.IsRtmsLocked)
            {
                MessageBox.Show("This commercial break is locked by an active Krystal RTMS schedule and cannot be deleted from the live queue.", "RTMS Schedule Lock", MessageBoxButton.OK, MessageBoxImage.Information);
                return;
            }
            await _client.RemoveQueueItemAsync(item.Id);
        }
    }

    private async void MoveQueueItemUp_Click(object sender, RoutedEventArgs e)
    {
        if (QueueDataGrid.SelectedItem is QueueItemDto item)
        {
            if (item.IsRtmsLocked)
            {
                MessageBox.Show("RTMS scheduled spots are locked to their designated break position.", "RTMS Schedule Lock", MessageBoxButton.OK, MessageBoxImage.Information);
                return;
            }
            int targetIdx = Math.Max(0, item.Position - 2);
            var updated = await _client.ReorderQueueItemAsync(item.Id, targetIdx);
            UpdateQueueGrid(updated);
        }
    }

    private async void MoveQueueItemDown_Click(object sender, RoutedEventArgs e)
    {
        if (QueueDataGrid.SelectedItem is QueueItemDto item)
        {
            if (item.IsRtmsLocked)
            {
                MessageBox.Show("RTMS scheduled spots are locked to their designated break position.", "RTMS Schedule Lock", MessageBoxButton.OK, MessageBoxImage.Information);
                return;
            }
            int targetIdx = item.Position;
            var updated = await _client.ReorderQueueItemAsync(item.Id, targetIdx);
            UpdateQueueGrid(updated);
        }
    }

    private void QueueDataGrid_PreviewMouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        _dragStartPoint = e.GetPosition(null);
        var row = FindVisualParent<DataGridRow>(e.OriginalSource as DependencyObject);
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

    private async void QueueDataGrid_Drop(object sender, DragEventArgs e)
    {
        // 1. Support dragging audio files or folders directly from Windows File Explorer into the Broadcast Playlist
        if (e.Data.GetDataPresent(DataFormats.FileDrop))
        {
            if (e.Data.GetData(DataFormats.FileDrop) is string[] paths && paths.Length > 0)
            {
                await ImportPathsAsync(paths, enqueueAfterImport: true);
            }
            return;
        }

        // 2. Support dragging a MediaItemDto from the Right-Hand RadioDJ-Style SEARCH LIBRARY Tab into the Broadcast Playlist
        if (e.Data.GetDataPresent(typeof(MediaItemDto)))
        {
            if (e.Data.GetData(typeof(MediaItemDto)) is MediaItemDto media)
            {
                var dropRow = FindVisualParent<DataGridRow>(e.OriginalSource as DependencyObject);
                bool insertNext = QuickInsertTopCheck.IsChecked == true || (dropRow?.Item is QueueItemDto tq && tq.Position == 1);
                await _client.EnqueueMediaAsync(media.Id, PlaybackSourceType.LiveAssistManual, insertNext: insertNext);
                var updatedQueue = await _client.GetQueueAsync();
                if (dropRow?.Item is QueueItemDto targetQueueRow && !targetQueueRow.IsRtmsLocked && !insertNext)
                {
                    var newlyAdded = updatedQueue.LastOrDefault(q => q.MediaId == media.Id);
                    if (newlyAdded != null)
                        updatedQueue = await _client.ReorderQueueItemAsync(newlyAdded.Id, Math.Max(0, targetQueueRow.Position - 1));
                }
                UpdateQueueGrid(updatedQueue);
                FooterStatusText.Text = $"Added '{media.Title}' from Search Library to Broadcast Playlist.";
            }
            return;
        }

        // 3. Support dragging a CartWallItemDto from the INSTANT PLAYERS (CARTWALL) Tab into the Broadcast Playlist
        if (e.Data.GetDataPresent(typeof(CartWallItemDto)))
        {
            if (e.Data.GetData(typeof(CartWallItemDto)) is CartWallItemDto cart)
            {
                if (string.IsNullOrWhiteSpace(cart.MediaId))
                {
                    FooterStatusText.Text = $"Cart slot '{cart.ShortcutKey}' is empty. Right-click or drop an audio track onto it first.";
                    return;
                }

                var dropRow = FindVisualParent<DataGridRow>(e.OriginalSource as DependencyObject);
                bool insertNext = dropRow?.Item is QueueItemDto tq && tq.Position == 1;
                await _client.EnqueueMediaAsync(cart.MediaId, PlaybackSourceType.CartWall, insertNext: insertNext);
                var updatedQueue = await _client.GetQueueAsync();
                if (dropRow?.Item is QueueItemDto targetQueueRow && !targetQueueRow.IsRtmsLocked && !insertNext)
                {
                    var newlyAdded = updatedQueue.LastOrDefault(q => q.MediaId == cart.MediaId);
                    if (newlyAdded != null)
                        updatedQueue = await _client.ReorderQueueItemAsync(newlyAdded.Id, Math.Max(0, targetQueueRow.Position - 1));
                }
                UpdateQueueGrid(updatedQueue);
                FooterStatusText.Text = $"Dragged Cart [{cart.ShortcutKey}] '{cart.Label}' into Broadcast Playlist.";
            }
            return;
        }

        if (!e.Data.GetDataPresent(typeof(QueueItemDto))) return;
        var droppedItem = e.Data.GetData(typeof(QueueItemDto)) as QueueItemDto;
        if (droppedItem == null || droppedItem.IsRtmsLocked) return;

        var targetRow = FindVisualParent<DataGridRow>(e.OriginalSource as DependencyObject);
        int targetIndex = 0;
        if (targetRow?.Item is QueueItemDto targetItem)
        {
            if (targetItem.IsRtmsLocked) return;
            targetIndex = Math.Max(0, targetItem.Position - 1);
        }

        var updated = await _client.ReorderQueueItemAsync(droppedItem.Id, targetIndex);
        UpdateQueueGrid(updated);
    }

    private static T? FindVisualParent<T>(DependencyObject? child) where T : DependencyObject
    {
        while (child != null)
        {
            if (child is T parent) return parent;
            child = VisualTreeHelper.GetParent(child);
        }
        return null;
    }

    private async void ReloadMainRotation_Click(object sender, RoutedEventArgs e)
    {
        await _client.LoadPlaylistToQueueAsync("PL-MAIN-ROTATION", replace: false);
    }

    // ================= CONFIGURABLE CARTWALL & HORIZONTAL RIGHT DOCK TAB HANDLERS =================
    private void RightTabSearchBtn_Click(object sender, RoutedEventArgs e)
    {
        RightPanelSearchLibrary.Visibility = Visibility.Visible;
        RightPanelInstantCarts.Visibility = Visibility.Collapsed;
        SetRightTabSelected(RightTabSearchBtn, RightTabCartsBtn);
    }

    private void RightTabCartsBtn_Click(object sender, RoutedEventArgs e)
    {
        RightPanelSearchLibrary.Visibility = Visibility.Collapsed;
        RightPanelInstantCarts.Visibility = Visibility.Visible;
        SetRightTabSelected(RightTabCartsBtn, RightTabSearchBtn);
    }

    // Blue = selection (studio design convention); unselected tabs stay muted.
    private static void SetRightTabSelected(Button selected, Button other)
    {
        selected.Background = new SolidColorBrush(Color.FromRgb(30, 136, 229));
        selected.Foreground = Brushes.White;
        other.Background = new SolidColorBrush(Color.FromRgb(22, 32, 48));
        other.Foreground = new SolidColorBrush(Color.FromRgb(148, 163, 184));
    }

    private async Task LoadCartBankAsync(int bank)
    {
        _activeCartBank = bank;
        CartBank1Btn.Background = new SolidColorBrush(bank == 1 ? Color.FromRgb(30, 136, 229) : Color.FromRgb(30, 41, 59));
        CartBank2Btn.Background = new SolidColorBrush(bank == 2 ? Color.FromRgb(30, 136, 229) : Color.FromRgb(30, 41, 59));
        CartBank3Btn.Background = new SolidColorBrush(bank == 3 ? Color.FromRgb(30, 136, 229) : Color.FromRgb(30, 41, 59));

        _carts = await _client.GetCartsAsync(bank);
        CartWallItemsControl.ItemsSource = _carts;
    }

    private async void CartBank1_Click(object sender, RoutedEventArgs e) => await LoadCartBankAsync(1);
    private async void CartBank2_Click(object sender, RoutedEventArgs e) => await LoadCartBankAsync(2);
    private async void CartBank3_Click(object sender, RoutedEventArgs e) => await LoadCartBankAsync(3);

    private async void CartWallButton_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button btn && btn.Tag is string cartId)
        {
            var cart = _carts.FirstOrDefault(c => c.Id == cartId);
            if (cart == null) return;

            if (CartQueueModeCheck.IsChecked == true && !string.IsNullOrWhiteSpace(cart.MediaId))
            {
                await _client.EnqueueMediaAsync(cart.MediaId, PlaybackSourceType.CartWall, insertNext: true);
            }
            else
            {
                await _client.TriggerCartAsync(cartId, bank: _activeCartBank);
                await LoadCartBankAsync(_activeCartBank);
            }
        }
    }

    private void CartWallButton_PreviewMouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        _dragStartPoint = e.GetPosition(null);
        if (sender is Button btn && btn.Tag is string cartId)
        {
            _draggedCartItem = _carts.FirstOrDefault(c => c.Id == cartId);
        }
    }

    private void CartWallButton_MouseMove(object sender, MouseEventArgs e)
    {
        if (e.LeftButton == MouseButtonState.Pressed && _draggedCartItem != null && sender is DependencyObject dragSource)
        {
            Point mousePos = e.GetPosition(null);
            Vector diff = _dragStartPoint - mousePos;
            if (Math.Abs(diff.X) > SystemParameters.MinimumHorizontalDragDistance ||
                Math.Abs(diff.Y) > SystemParameters.MinimumVerticalDragDistance)
            {
                var cartToDrag = _draggedCartItem;
                _draggedCartItem = null;
                DragDrop.DoDragDrop(dragSource, cartToDrag, DragDropEffects.Copy);
            }
        }
    }

    private async void CartWallButton_Drop(object sender, DragEventArgs e)
    {
        if (sender is not Button btn || btn.Tag is not string cartId) return;
        var cart = _carts.FirstOrDefault(c => c.Id == cartId);
        if (cart == null) return;

        MediaItemDto? assignedMedia = null;

        if (e.Data.GetDataPresent(typeof(MediaItemDto)))
        {
            assignedMedia = e.Data.GetData(typeof(MediaItemDto)) as MediaItemDto;
        }
        else if (e.Data.GetDataPresent(DataFormats.FileDrop) &&
                 e.Data.GetData(DataFormats.FileDrop) is string[] files &&
                 files.Length > 0 &&
                 File.Exists(files[0]) &&
                 SupportedAudioExtensions.Contains(Path.GetExtension(files[0])))
        {
            string file = files[0];
            var dto = new MediaItemDto
            {
                Id = Guid.NewGuid().ToString("N"),
                MediaNumber = $"JNG-{Random.Shared.Next(100, 999)}",
                Title = Path.GetFileNameWithoutExtension(file),
                Artist = "Station Cart",
                CategoryId = (int)MediaCategoryType.Jingles,
                CategoryName = "Jingles",
                FilePath = file,
                OriginalFilename = Path.GetFileName(file)
            };
            assignedMedia = await _client.ImportMediaFileAsync(dto);
            await RefreshStudioQuickSearchAsync();
        }

        if (assignedMedia != null)
        {
            var updatedCart = cart with
            {
                MediaId = assignedMedia.Id,
                Label = $"{assignedMedia.MediaNumber}: {assignedMedia.Title}",
                MediaTitle = assignedMedia.Title,
                FilePath = assignedMedia.FilePath,
                DurationMs = assignedMedia.DurationMs
            };
            await _client.SaveCartAsync(updatedCart);
            await LoadCartBankAsync(_activeCartBank);
            FooterStatusText.Text = $"Assigned '{assignedMedia.Title}' to Cart [{cart.ShortcutKey}]. You can now click to fire it or drag it into the Broadcast Playlist.";
        }
    }

    private void CartWallButton_RightClick(object sender, MouseButtonEventArgs e)
    {
        if (sender is not Button btn || btn.Tag is not string cartId) return;
        var cart = _carts.FirstOrDefault(c => c.Id == cartId);
        if (cart == null) return;

        e.Handled = true;

        var menu = new ContextMenu();

        // 1. ➕ Load Sweeper / Track (From PC File Picker)
        var loadFileItem = new MenuItem { Header = "➕  Load Sweeper / Track (From PC...)", FontWeight = FontWeights.SemiBold };
        loadFileItem.Click += async (_, _) => await AssignCartFromFileDialogAsync(cart);
        menu.Items.Add(loadFileItem);

        // 2. 🎵 Assign Selected Library Track (if a track is highlighted in Search Library or Audio Library)
        var selectedLibMedia = (StudioQuickSearchGrid?.SelectedItem as MediaItemDto) ?? (MediaLibraryDataGrid?.SelectedItem as MediaItemDto);
        var assignLibItem = new MenuItem
        {
            Header = selectedLibMedia != null
                ? $"🎵  Assign Selected Library Track: \"{selectedLibMedia.Title}\""
                : "🎵  Assign Selected Library Track (Select in Search Tab First)",
            IsEnabled = selectedLibMedia != null
        };
        assignLibItem.Click += async (_, _) =>
        {
            if (selectedLibMedia != null) await AssignMediaToCartSlotAsync(cart, selectedLibMedia);
        };
        menu.Items.Add(assignLibItem);

        // 3. ❌ Delete Sweeper (Clear Cart Slot)
        var deleteSweeperItem = new MenuItem
        {
            Header = "❌  Delete Sweeper (Clear Slot)",
            IsEnabled = !string.IsNullOrWhiteSpace(cart.MediaId)
        };
        deleteSweeperItem.Click += async (_, _) =>
        {
            var cleared = cart with
            {
                MediaId = null,
                Label = $"Empty Slot {cart.SlotIndex} (Right-Click to Assign)",
                MediaTitle = string.Empty,
                FilePath = string.Empty,
                DurationMs = 0,
                ColorHex = "#1E293B"
            };
            await _client.SaveCartAsync(cleared);
            await LoadCartBankAsync(_activeCartBank);
            FooterStatusText.Text = $"Cleared Cart [{cart.ShortcutKey}].";
        };
        menu.Items.Add(deleteSweeperItem);

        menu.Items.Add(new Separator());

        // 4. 🟡 Choose Colour (opens colour picker)
        var chooseColorItem = new MenuItem { Header = "🟡  Choose Colour…" };
        chooseColorItem.Click += async (_, __) =>
        {
            var selectedHex = ShowColorPicker(cart.ColorHex);
            if (!string.IsNullOrEmpty(selectedHex))
            {
                var updated = cart with { ColorHex = selectedHex };
                await _client.SaveCartAsync(updated);
                await LoadCartBankAsync(_activeCartBank);
                FooterStatusText.Text = $"Changed Cart [{cart.ShortcutKey}] colour to {selectedHex}.";
            }
        };
        menu.Items.Add(chooseColorItem);

        // 5. ⚙ Trigger Behavior Submenu
        var behaviorMenu = new MenuItem { Header = "⚙  Playback Mode" };
        var behaviors = new (string Label, CartPlaybackBehavior Mode)[]
        {
            ("Restart on Click (Stinger Mode)", CartPlaybackBehavior.RestartOnTrigger),
            ("Stop on Second Click (Toggle)", CartPlaybackBehavior.StopOnSecondTrigger),
            ("Play to End (Ignore Re-clicks)", CartPlaybackBehavior.PlayToEnd),
            ("Loop Continuously Until Stopped", CartPlaybackBehavior.LoopUntilStopped)
        };
        foreach (var (bLabel, bMode) in behaviors)
        {
            var bItem = new MenuItem
            {
                Header = bLabel,
                IsCheckable = true,
                IsChecked = cart.PlaybackBehavior == bMode
            };
            bItem.Click += async (_, _) =>
            {
                var updated = cart with { PlaybackBehavior = bMode };
                await _client.SaveCartAsync(updated);
                await LoadCartBankAsync(_activeCartBank);
                FooterStatusText.Text = $"Set Cart [{cart.ShortcutKey}] mode to '{bLabel}'.";
            };
            behaviorMenu.Items.Add(bItem);
        }
        menu.Items.Add(behaviorMenu);

        if (!string.IsNullOrWhiteSpace(cart.MediaId))
        {
            menu.Items.Add(new Separator());

            var sendToPlaylistItem = new MenuItem { Header = "📋  Send to Broadcast Playlist (Next)" };
            sendToPlaylistItem.Click += async (_, _) =>
            {
                await _client.EnqueueMediaAsync(cart.MediaId!, PlaybackSourceType.CartWall, insertNext: true);
                UpdateQueueGrid(await _client.GetQueueAsync());
                FooterStatusText.Text = $"Queued Cart [{cart.ShortcutKey}] '{cart.Label}' next in Broadcast Playlist.";
            };
            menu.Items.Add(sendToPlaylistItem);

            var prelistenCartItem = new MenuItem { Header = "🎧  Prelisten in PFL / Cue Deck" };
            prelistenCartItem.Click += async (_, _) =>
            {
                PflCueDeckPanel.Visibility = Visibility.Visible;
                var res = await _client.StartPrelistenAsync(cart.MediaId!);
                if (res != null) UpdatePrelistenUi(res);
            };
            menu.Items.Add(prelistenCartItem);
        }

        btn.ContextMenu = menu;
        menu.PlacementTarget = btn;
        menu.IsOpen = true;
    }

    private async Task AssignCartFromFileDialogAsync(CartWallItemDto cart)
    {
        var dlg = new OpenFileDialog
        {
            Title = $"Load Sweeper / Track into Cart [{cart.ShortcutKey}]",
            Filter = "Supported Audio (*.wav;*.mp3;*.flac;*.ogg;*.aac;*.m4a)|*.wav;*.mp3;*.flac;*.ogg;*.aac;*.m4a|All Files (*.*)|*.*",
            Multiselect = false
        };

        if (dlg.ShowDialog() == true)
        {
            string file = dlg.FileName;
            var dto = new MediaItemDto
            {
                Id = Guid.NewGuid().ToString("N"),
                MediaNumber = $"SWP-{Random.Shared.Next(100, 999)}",
                Title = Path.GetFileNameWithoutExtension(file),
                Artist = "Station Cart",
                CategoryId = (int)MediaCategoryType.Sweepers,
                CategoryName = "Sweepers",
                FilePath = file,
                OriginalFilename = Path.GetFileName(file)
            };

            var imported = await _client.ImportMediaFileAsync(dto);
            if (imported != null)
            {
                await RefreshStudioQuickSearchAsync();
                MediaLibraryDataGrid.ItemsSource = await _client.GetMediaAsync(MediaSearchBox.Text);
                await AssignMediaToCartSlotAsync(cart, imported);
            }
        }
    }

    private async Task AssignMediaToCartSlotAsync(CartWallItemDto cart, MediaItemDto media)
    {
        string newColor = cart.ColorHex == "#1E293B" ? "#2E7D32" : cart.ColorHex;
        var updatedCart = cart with
        {
            MediaId = media.Id,
            Label = media.Title,
            MediaTitle = media.Title,
            FilePath = media.FilePath,
            DurationMs = media.DurationMs,
            ColorHex = newColor
        };
        await _client.SaveCartAsync(updatedCart);
        await LoadCartBankAsync(_activeCartBank);
        FooterStatusText.Text = $"Loaded '{media.Title}' into Cart [{cart.ShortcutKey}].";
    }

    private async void StopAllCarts_Click(object sender, RoutedEventArgs e)
    {
        await _client.StopAllCartsAsync();
        await LoadCartBankAsync(_activeCartBank);
    }

    // ================= TIME ANNOUNCER HANDLERS =================
    private void ApplyTimeAnnouncerConfigToUi(TimeAnnouncerConfigDto cfg)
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
        if (!string.IsNullOrWhiteSpace(cfg.LastAnnouncedSlot))
        {
            LastTimeAnnouncementText.Text = $"Last: {cfg.LastAnnouncedSlot}";
        }
        _suppressTimeAnnouncerEvent = false;
    }

    private async Task PushTimeAnnouncerSettingsAsync()
    {
        if (_suppressTimeAnnouncerEvent || _client == null) return;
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

            var saved = await _client.SaveTimeAnnouncerConfigAsync(_timeConfig);
            if (saved != null) _timeConfig = saved;
        }
        catch { }
    }

    private async void TimeAnnouncerSetting_Changed(object sender, RoutedEventArgs e) =>
        await PushTimeAnnouncerSettingsAsync();

    private async void TimeAnnouncerIntervalCombo_SelectionChanged(object sender, SelectionChangedEventArgs e) =>
        await PushTimeAnnouncerSettingsAsync();

    private async void AnnounceTimeNow_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            var res = await _client.TriggerTimeAnnouncementNowAsync();
            if (res != null)
            {
                LastTimeAnnouncementText.Text = $"Spoken ({res.TriggeredAtUtc.ToLocalTime():HH:mm:ss}): \"{res.SpokenPhrase}\"";
            }
        }
        catch (Exception ex)
        {
            LastTimeAnnouncementText.Text = $"Time Announcer Error: {ex.Message}";
        }
    }

    private async void Window_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.F9)
        {
            AnnounceTimeNow_Click(sender, e);
            e.Handled = true;
            return;
        }

        int slotIndex = e.Key switch
        {
            Key.F1 => 1,
            Key.F2 => 2,
            Key.F3 => 3,
            Key.F4 => 4,
            Key.F5 => 5,
            Key.F6 => 6,
            Key.F7 => 7,
            Key.F8 => 8,
            _ => 0
        };

        if (slotIndex > 0)
        {
            var cart = _carts.FirstOrDefault(c => c.SlotIndex == slotIndex);
            if (cart != null)
            {
                await _client.TriggerCartAsync(cart.Id, bank: _activeCartBank);
                await LoadCartBankAsync(_activeCartBank);
                e.Handled = true;
            }
        }
    }

    // ================= AUDIO LIBRARY, QUICK SEARCH DOCK, PLAYLISTS, SCHEDULER, RTMS & SETTINGS =================
    private async Task RefreshStudioQuickSearchAsync()
    {
        if (_client == null || StudioQuickSearchGrid == null) return;
        try
        {
            int? catId = null;
            if (StudioQuickCategoryCombo?.SelectedItem is ComboBoxItem cbi &&
                cbi.Tag is string tagStr &&
                int.TryParse(tagStr, out int parsedCat) &&
                parsedCat > 0)
            {
                catId = parsedCat;
            }

            string? query = StudioQuickSearchBox?.Text;
            StudioQuickSearchGrid.ItemsSource = await _client.GetMediaAsync(query, catId);
        }
        catch { }
    }

    private async void StudioQuickSearchBox_TextChanged(object sender, TextChangedEventArgs e) =>
        await RefreshStudioQuickSearchAsync();

    private async void StudioQuickCategoryCombo_SelectionChanged(object sender, SelectionChangedEventArgs e) =>
        await RefreshStudioQuickSearchAsync();

    private async void ClearQuickSearch_Click(object sender, RoutedEventArgs e)
    {
        StudioQuickSearchBox.Text = string.Empty;
        StudioQuickCategoryCombo.SelectedIndex = 0;
        await RefreshStudioQuickSearchAsync();
    }

    private async void StudioQuickSearchGrid_MouseDoubleClick(object sender, MouseButtonEventArgs e)
    {
        if (StudioQuickSearchGrid.SelectedItem is MediaItemDto media)
        {
            bool insertNext = QuickInsertTopCheck.IsChecked == true;
            await _client.EnqueueMediaAsync(media.Id, PlaybackSourceType.LiveAssistManual, insertNext: insertNext);
            UpdateQueueGrid(await _client.GetQueueAsync());
            FooterStatusText.Text = $"Added '{media.Title}' ({(insertNext ? "Next at Top" : "To Bottom")}) to Broadcast Playlist.";
        }
    }

    private void StudioQuickSearchGrid_PreviewMouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        _dragStartPoint = e.GetPosition(null);
        var row = FindVisualParent<DataGridRow>(e.OriginalSource as DependencyObject);
        _draggedLibraryMedia = row?.Item as MediaItemDto;
    }

    private void StudioQuickSearchGrid_MouseMove(object sender, MouseEventArgs e)
    {
        if (e.LeftButton == MouseButtonState.Pressed && _draggedLibraryMedia != null)
        {
            Point mousePos = e.GetPosition(null);
            Vector diff = _dragStartPoint - mousePos;
            if (Math.Abs(diff.X) > SystemParameters.MinimumHorizontalDragDistance ||
                Math.Abs(diff.Y) > SystemParameters.MinimumVerticalDragDistance)
            {
                DragDrop.DoDragDrop(StudioQuickSearchGrid, _draggedLibraryMedia, DragDropEffects.Copy);
                _draggedLibraryMedia = null;
            }
        }
    }

    private async void QuickSearchAddNext_Click(object sender, RoutedEventArgs e)
    {
        if (StudioQuickSearchGrid.SelectedItem is MediaItemDto media)
        {
            await _client.EnqueueMediaAsync(media.Id, PlaybackSourceType.LiveAssistManual, insertNext: true);
            UpdateQueueGrid(await _client.GetQueueAsync());
            FooterStatusText.Text = $"Inserted '{media.Title}' NEXT in Broadcast Playlist.";
        }
    }

    private async void QuickSearchAddEnd_Click(object sender, RoutedEventArgs e)
    {
        if (StudioQuickSearchGrid.SelectedItem is MediaItemDto media)
        {
            await _client.EnqueueMediaAsync(media.Id, PlaybackSourceType.LiveAssistManual, insertNext: false);
            UpdateQueueGrid(await _client.GetQueueAsync());
            FooterStatusText.Text = $"Appended '{media.Title}' to end of Broadcast Playlist.";
        }
    }

    private async void QuickSearchPrelisten_Click(object sender, RoutedEventArgs e)
    {
        if (StudioQuickSearchGrid.SelectedItem is MediaItemDto media)
        {
            PflCueDeckPanel.Visibility = Visibility.Visible;
            var res = await _client.StartPrelistenAsync(media.Id);
            if (res != null) UpdatePrelistenUi(res);
        }
    }

    private async void MediaSearchBox_TextChanged(object sender, TextChangedEventArgs e)
    {
        if (_client == null) return;
        try
        {
            MediaLibraryDataGrid.ItemsSource = await _client.GetMediaAsync(MediaSearchBox.Text);
        }
        catch { }
    }

    private static readonly HashSet<string> SupportedAudioExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".wav", ".mp3", ".flac", ".ogg", ".aac", ".m4a"
    };

    private (int CategoryId, string CategoryName) GetSelectedImportCategory()
    {
        if (ImportCategoryCombo?.SelectedItem is ComboBoxItem cbi &&
            cbi.Tag is string tagStr &&
            int.TryParse(tagStr, out int catId))
        {
            return (catId, cbi.Content?.ToString() ?? "Music");
        }
        return ((int)MediaCategoryType.Music, "Music");
    }

    private async Task<int> ImportPathsAsync(IEnumerable<string> rawPaths, bool enqueueAfterImport)
    {
        var (catId, catName) = GetSelectedImportCategory();
        var audioFiles = new List<string>();

        foreach (var path in rawPaths)
        {
            if (Directory.Exists(path))
            {
                try
                {
                    foreach (var file in Directory.EnumerateFiles(path, "*.*", SearchOption.AllDirectories))
                    {
                        if (SupportedAudioExtensions.Contains(Path.GetExtension(file)))
                            audioFiles.Add(file);
                    }
                }
                catch { }
            }
            else if (File.Exists(path) && SupportedAudioExtensions.Contains(Path.GetExtension(path)))
            {
                audioFiles.Add(path);
            }
        }

        int importedCount = 0;
        foreach (var file in audioFiles)
        {
            try
            {
                string rawName = Path.GetFileNameWithoutExtension(file);
                string artist = "Station Library";
                string title = rawName;

                // Automatically split "Artist - Title" filenames if present
                int dashIdx = rawName.IndexOf(" - ", StringComparison.Ordinal);
                if (dashIdx > 0 && dashIdx + 3 < rawName.Length)
                {
                    artist = rawName[..dashIdx].Trim();
                    title = rawName[(dashIdx + 3)..].Trim();
                }

                var dto = new MediaItemDto
                {
                    Id = Guid.NewGuid().ToString("N"),
                    MediaNumber = $"MED-{Random.Shared.Next(1000, 9999)}",
                    Title = title,
                    Artist = artist,
                    CategoryId = catId,
                    CategoryName = catName,
                    FilePath = file,
                    OriginalFilename = Path.GetFileName(file)
                };

                var imported = await _client.ImportMediaFileAsync(dto);
                importedCount++;

                if (enqueueAfterImport && imported != null)
                {
                    await _client.EnqueueMediaAsync(imported.Id, PlaybackSourceType.LiveAssistManual, insertNext: false);
                }
            }
            catch { }
        }

        var allMedia = await _client.GetMediaAsync(MediaSearchBox.Text);
        MediaLibraryDataGrid.ItemsSource = allMedia;
        PlaylistLibraryPickerCombo.ItemsSource = allMedia;
        if (allMedia.Count > 0 && PlaylistLibraryPickerCombo.SelectedItem == null)
            PlaylistLibraryPickerCombo.SelectedIndex = 0;

        await RefreshStudioQuickSearchAsync();

        if (enqueueAfterImport)
        {
            UpdateQueueGrid(await _client.GetQueueAsync());
        }

        FooterStatusText.Text = $"Imported {importedCount} audio file(s) into {catName}" + (enqueueAfterImport ? " and added to Broadcast Playlist." : ".");
        return importedCount;
    }

    private async void ImportAudioFiles_Click(object sender, RoutedEventArgs e)
    {
        var dlg = new OpenFileDialog
        {
            Title = "Import Broadcast Audio Files",
            Filter = "Supported Audio (*.wav;*.mp3;*.flac;*.ogg;*.aac;*.m4a)|*.wav;*.mp3;*.flac;*.ogg;*.aac;*.m4a|All Files (*.*)|*.*",
            Multiselect = true
        };

        if (dlg.ShowDialog() == true)
        {
            await ImportPathsAsync(dlg.FileNames, enqueueAfterImport: false);
        }
    }

    private async void ImportAudioFolder_Click(object sender, RoutedEventArgs e)
    {
        var dlg = new OpenFolderDialog
        {
            Title = "Select Audio Folder to Scan (Includes Subfolders)",
            Multiselect = true
        };

        if (dlg.ShowDialog() == true)
        {
            await ImportPathsAsync(dlg.FolderNames, enqueueAfterImport: false);
        }
    }

    private async void QuickAddFilesToPlaylist_Click(object sender, RoutedEventArgs e)
    {
        var dlg = new OpenFileDialog
        {
            Title = "Import Audio Files Directly to Broadcast Playlist",
            Filter = "Supported Audio (*.wav;*.mp3;*.flac;*.ogg;*.aac;*.m4a)|*.wav;*.mp3;*.flac;*.ogg;*.aac;*.m4a|All Files (*.*)|*.*",
            Multiselect = true
        };

        if (dlg.ShowDialog() == true)
        {
            await ImportPathsAsync(dlg.FileNames, enqueueAfterImport: true);
        }
    }

    private async void QuickAddFolderToPlaylist_Click(object sender, RoutedEventArgs e)
    {
        var dlg = new OpenFolderDialog
        {
            Title = "Scan Folder and Add All Audio Tracks to Broadcast Playlist",
            Multiselect = true
        };

        if (dlg.ShowDialog() == true)
        {
            await ImportPathsAsync(dlg.FolderNames, enqueueAfterImport: true);
        }
    }

    private async void MediaLibraryDataGrid_Drop(object sender, DragEventArgs e)
    {
        if (e.Data.GetDataPresent(DataFormats.FileDrop) &&
            e.Data.GetData(DataFormats.FileDrop) is string[] paths &&
            paths.Length > 0)
        {
            await ImportPathsAsync(paths, enqueueAfterImport: false);
        }
    }

    private async void EnqueueSelectedMediaNext_Click(object sender, RoutedEventArgs e)
    {
        if (MediaLibraryDataGrid.SelectedItem is MediaItemDto media)
        {
            await _client.EnqueueMediaAsync(media.Id, PlaybackSourceType.LiveAssistManual, insertNext: true);
        }
    }

    private async void EnqueueSelectedMediaEnd_Click(object sender, RoutedEventArgs e)
    {
        if (MediaLibraryDataGrid.SelectedItem is MediaItemDto media)
        {
            await _client.EnqueueMediaAsync(media.Id, PlaybackSourceType.LiveAssistManual, insertNext: false);
        }
    }

    private async void DeleteSelectedMedia_Click(object sender, RoutedEventArgs e)
    {
        if (MediaLibraryDataGrid.SelectedItem is MediaItemDto media)
        {
            var confirm = MessageBox.Show(
                $"Remove '{media.Title}' from the Krystal Playout database?\n\n(Physical audio file on disk will NOT be deleted.)",
                "Confirm Safe Media Record Removal",
                MessageBoxButton.YesNo,
                MessageBoxImage.Question);

            if (confirm == MessageBoxResult.Yes)
            {
                await _client.DeleteMediaAsync(media.Id, deletePhysicalFile: false);
                MediaLibraryDataGrid.ItemsSource = await _client.GetMediaAsync(MediaSearchBox.Text);
            }
        }
    }

    private void PlaylistsListBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (PlaylistsListBox.SelectedItem is PlaylistDto pl)
        {
            PlaylistNameInputBox.Text = pl.Name;
            PlaylistShuffleCheck.IsChecked = pl.ShuffleEnabled;
            PlaylistFallbackCheck.IsChecked = pl.IsFallback;
            SelectedPlaylistHeaderText.Text = $"PLAYLIST TRACKS — {pl.Name.ToUpperInvariant()} ({pl.Items.Count} ITEMS)";
            PlaylistItemsDataGrid.ItemsSource = null;
            PlaylistItemsDataGrid.ItemsSource = pl.Items;
        }
        else
        {
            SelectedPlaylistHeaderText.Text = "PLAYLIST TRACKS (CREATE OR SELECT A PLAYLIST)";
            PlaylistItemsDataGrid.ItemsSource = null;
        }
    }

    private async Task ReloadPlaylistsAndSelectAsync(string? selectPlaylistId = null)
    {
        var playlists = await _client.GetPlaylistsAsync();
        PlaylistsListBox.ItemsSource = playlists;
        if (!string.IsNullOrWhiteSpace(selectPlaylistId))
        {
            var match = playlists.FirstOrDefault(p => p.Id == selectPlaylistId);
            if (match != null) PlaylistsListBox.SelectedItem = match;
        }
        else if (playlists.Count > 0 && PlaylistsListBox.SelectedItem == null)
        {
            PlaylistsListBox.SelectedIndex = 0;
        }
    }

    private async void CreateNewPlaylist_Click(object sender, RoutedEventArgs e)
    {
        string name = string.IsNullOrWhiteSpace(PlaylistNameInputBox.Text)
            ? $"Playlist {DateTime.Now:HH:mm}"
            : PlaylistNameInputBox.Text.Trim();

        var newPl = new PlaylistDto
        {
            Id = $"PL-{Guid.NewGuid().ToString("N")[..8].ToUpperInvariant()}",
            Name = name,
            Description = "Created in Krystal Playout Studio",
            RepeatMode = "Loop",
            ShuffleEnabled = PlaylistShuffleCheck.IsChecked == true,
            IsFallback = PlaylistFallbackCheck.IsChecked == true,
            Items = new List<PlaylistItemDto>()
        };

        await _client.SavePlaylistAsync(newPl);
        await ReloadPlaylistsAndSelectAsync(newPl.Id);
        FooterStatusText.Text = $"Created new playlist '{name}'. You can now add files, folders, or library tracks to it.";
    }

    private async void SaveSelectedPlaylistChanges_Click(object sender, RoutedEventArgs e)
    {
        if (PlaylistsListBox.SelectedItem is not PlaylistDto pl)
        {
            CreateNewPlaylist_Click(sender, e);
            return;
        }

        var updated = pl with
        {
            Name = string.IsNullOrWhiteSpace(PlaylistNameInputBox.Text) ? pl.Name : PlaylistNameInputBox.Text.Trim(),
            ShuffleEnabled = PlaylistShuffleCheck.IsChecked == true,
            IsFallback = PlaylistFallbackCheck.IsChecked == true
        };

        await _client.SavePlaylistAsync(updated);
        await ReloadPlaylistsAndSelectAsync(updated.Id);
        FooterStatusText.Text = $"Saved changes to playlist '{updated.Name}'.";
    }

    private async void DeleteSelectedPlaylist_Click(object sender, RoutedEventArgs e)
    {
        if (PlaylistsListBox.SelectedItem is not PlaylistDto pl) return;
        var confirm = MessageBox.Show($"Delete playlist '{pl.Name}'?", "Confirm Playlist Deletion", MessageBoxButton.YesNo, MessageBoxImage.Question);
        if (confirm == MessageBoxResult.Yes)
        {
            await _client.DeletePlaylistAsync(pl.Id);
            await ReloadPlaylistsAndSelectAsync();
        }
    }

    private async void LoadSelectedPlaylist_Click(object sender, RoutedEventArgs e)
    {
        if (PlaylistsListBox.SelectedItem is PlaylistDto pl)
        {
            await _client.LoadPlaylistToQueueAsync(pl.Id, replace: false);
            UpdateQueueGrid(await _client.GetQueueAsync());
            FooterStatusText.Text = $"Loaded playlist '{pl.Name}' ({pl.Items.Count} tracks) into Broadcast Playlist.";
        }
    }

    private async void SaveQueueAsPlaylist_Click(object sender, RoutedEventArgs e)
    {
        var currentQueue = await _client.GetQueueAsync();
        if (currentQueue.Count == 0)
        {
            MessageBox.Show("The Broadcast Playlist queue is currently empty. Add tracks first (+ FILES or + FOLDER), then click Save as Playlist.", "Empty Queue", MessageBoxButton.OK, MessageBoxImage.Information);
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

        await _client.SavePlaylistAsync(pl);
        await ReloadPlaylistsAndSelectAsync(plId);
        FooterStatusText.Text = $"Saved {pl.Items.Count} queue tracks as playlist '{plName}' (also enabled as 24/7 Fallback Rotation).";
    }

    private async void AddSelectedLibraryMediaToPlaylist_Click(object sender, RoutedEventArgs e)
    {
        if (MediaLibraryDataGrid.SelectedItem is not MediaItemDto media) return;

        PlaylistDto? targetPl = PlaylistsListBox.SelectedItem as PlaylistDto;
        if (targetPl == null)
        {
            string plId = $"PL-{Guid.NewGuid().ToString("N")[..8].ToUpperInvariant()}";
            targetPl = new PlaylistDto
            {
                Id = plId,
                Name = "Main Station Playlist",
                IsFallback = true,
                Items = new List<PlaylistItemDto>()
            };
        }

        targetPl.Items.Add(new PlaylistItemDto
        {
            Id = Guid.NewGuid().ToString("N"),
            PlaylistId = targetPl.Id,
            MediaId = media.Id,
            Position = targetPl.Items.Count + 1,
            Title = media.Title,
            Artist = media.Artist,
            CategoryName = media.CategoryName,
            DurationMs = media.DurationMs,
            CustomCueInMs = media.CueInMs,
            CustomCueOutMs = media.CueOutMs,
            CrossfadeMs = media.CategoryId == (int)MediaCategoryType.Advertisements ? 0 : 1500
        });

        await _client.SavePlaylistAsync(targetPl);
        await ReloadPlaylistsAndSelectAsync(targetPl.Id);
        FooterStatusText.Text = $"Added '{media.Title}' to playlist '{targetPl.Name}'.";
    }

    private async void AddComboTrackToPlaylist_Click(object sender, RoutedEventArgs e)
    {
        if (PlaylistLibraryPickerCombo.SelectedItem is not MediaItemDto media)
        {
            MessageBox.Show("Select a track from the 'From Audio Library' dropdown (or click '+ ADD FILES FROM PC' above to pick audio files directly from your computer).", "Select Track", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        PlaylistDto? targetPl = PlaylistsListBox.SelectedItem as PlaylistDto;
        if (targetPl == null)
        {
            string plId = $"PL-{Guid.NewGuid().ToString("N")[..8].ToUpperInvariant()}";
            targetPl = new PlaylistDto
            {
                Id = plId,
                Name = string.IsNullOrWhiteSpace(PlaylistNameInputBox.Text) ? "Morning Drive" : PlaylistNameInputBox.Text.Trim(),
                IsFallback = PlaylistFallbackCheck.IsChecked == true,
                ShuffleEnabled = PlaylistShuffleCheck.IsChecked == true,
                Items = new List<PlaylistItemDto>()
            };
        }

        targetPl.Items.Add(new PlaylistItemDto
        {
            Id = Guid.NewGuid().ToString("N"),
            PlaylistId = targetPl.Id,
            MediaId = media.Id,
            Position = targetPl.Items.Count + 1,
            Title = media.Title,
            Artist = media.Artist,
            CategoryName = media.CategoryName,
            DurationMs = media.DurationMs,
            CustomCueInMs = media.CueInMs,
            CustomCueOutMs = media.CueOutMs,
            CrossfadeMs = media.CategoryId == (int)MediaCategoryType.Advertisements ? 0 : 1500
        });

        await _client.SavePlaylistAsync(targetPl);
        await ReloadPlaylistsAndSelectAsync(targetPl.Id);
        FooterStatusText.Text = $"Added '{media.Title}' to playlist '{targetPl.Name}'.";
    }

    private async void AddAllLibraryTracksToPlaylist_Click(object sender, RoutedEventArgs e)
    {
        var allMedia = await _client.GetMediaAsync();
        if (allMedia.Count == 0)
        {
            MessageBox.Show("Your Audio Library is currently empty. Click '+ ADD FILES FROM PC' or '📁 ADD FOLDER FROM PC' right above to import songs directly into this playlist.", "Audio Library Empty", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        PlaylistDto? targetPl = PlaylistsListBox.SelectedItem as PlaylistDto;
        if (targetPl == null)
        {
            string plId = $"PL-{Guid.NewGuid().ToString("N")[..8].ToUpperInvariant()}";
            targetPl = new PlaylistDto
            {
                Id = plId,
                Name = string.IsNullOrWhiteSpace(PlaylistNameInputBox.Text) ? "Morning Drive" : PlaylistNameInputBox.Text.Trim(),
                IsFallback = PlaylistFallbackCheck.IsChecked == true,
                ShuffleEnabled = PlaylistShuffleCheck.IsChecked == true,
                Items = new List<PlaylistItemDto>()
            };
        }

        foreach (var media in allMedia)
        {
            targetPl.Items.Add(new PlaylistItemDto
            {
                Id = Guid.NewGuid().ToString("N"),
                PlaylistId = targetPl.Id,
                MediaId = media.Id,
                Position = targetPl.Items.Count + 1,
                Title = media.Title,
                Artist = media.Artist,
                CategoryName = media.CategoryName,
                DurationMs = media.DurationMs,
                CustomCueInMs = media.CueInMs,
                CustomCueOutMs = media.CueOutMs,
                CrossfadeMs = media.CategoryId == (int)MediaCategoryType.Advertisements ? 0 : 1500
            });
        }

        await _client.SavePlaylistAsync(targetPl);
        await ReloadPlaylistsAndSelectAsync(targetPl.Id);
        FooterStatusText.Text = $"Added all {allMedia.Count} Audio Library tracks to playlist '{targetPl.Name}'.";
    }

    private async Task AddExternalPathsToSelectedPlaylistAsync(IEnumerable<string> rawPaths)
    {
        PlaylistDto? targetPl = PlaylistsListBox.SelectedItem as PlaylistDto;
        if (targetPl == null)
        {
            string name = string.IsNullOrWhiteSpace(PlaylistNameInputBox.Text) ? "Main Station Playlist" : PlaylistNameInputBox.Text.Trim();
            targetPl = new PlaylistDto
            {
                Id = $"PL-{Guid.NewGuid().ToString("N")[..8].ToUpperInvariant()}",
                Name = name,
                IsFallback = PlaylistFallbackCheck.IsChecked == true,
                ShuffleEnabled = PlaylistShuffleCheck.IsChecked == true,
                Items = new List<PlaylistItemDto>()
            };
        }

        var (catId, catName) = GetSelectedImportCategory();
        var audioFiles = new List<string>();
        foreach (var path in rawPaths)
        {
            if (Directory.Exists(path))
            {
                try
                {
                    foreach (var f in Directory.EnumerateFiles(path, "*.*", SearchOption.AllDirectories))
                        if (SupportedAudioExtensions.Contains(Path.GetExtension(f))) audioFiles.Add(f);
                }
                catch { }
            }
            else if (File.Exists(path) && SupportedAudioExtensions.Contains(Path.GetExtension(path)))
            {
                audioFiles.Add(path);
            }
        }

        foreach (var file in audioFiles)
        {
            string rawName = Path.GetFileNameWithoutExtension(file);
            string artist = "Station Library";
            string title = rawName;
            int dashIdx = rawName.IndexOf(" - ", StringComparison.Ordinal);
            if (dashIdx > 0 && dashIdx + 3 < rawName.Length)
            {
                artist = rawName[..dashIdx].Trim();
                title = rawName[(dashIdx + 3)..].Trim();
            }

            var dto = new MediaItemDto
            {
                Id = Guid.NewGuid().ToString("N"),
                MediaNumber = $"MED-{Random.Shared.Next(1000, 9999)}",
                Title = title,
                Artist = artist,
                CategoryId = catId,
                CategoryName = catName,
                FilePath = file,
                OriginalFilename = Path.GetFileName(file)
            };

            var imported = await _client.ImportMediaFileAsync(dto);
            if (imported != null)
            {
                targetPl.Items.Add(new PlaylistItemDto
                {
                    Id = Guid.NewGuid().ToString("N"),
                    PlaylistId = targetPl.Id,
                    MediaId = imported.Id,
                    Position = targetPl.Items.Count + 1,
                    Title = imported.Title,
                    Artist = imported.Artist,
                    CategoryName = imported.CategoryName,
                    DurationMs = imported.DurationMs,
                    CrossfadeMs = 1500
                });
            }
        }

        await _client.SavePlaylistAsync(targetPl);
        var allMedia = await _client.GetMediaAsync(MediaSearchBox.Text);
        MediaLibraryDataGrid.ItemsSource = allMedia;
        PlaylistLibraryPickerCombo.ItemsSource = allMedia;
        if (allMedia.Count > 0 && PlaylistLibraryPickerCombo.SelectedItem == null)
            PlaylistLibraryPickerCombo.SelectedIndex = 0;

        await ReloadPlaylistsAndSelectAsync(targetPl.Id);
        FooterStatusText.Text = $"Added {audioFiles.Count} track(s) to playlist '{targetPl.Name}'.";
    }

    private async void AddFilesToSelectedPlaylist_Click(object sender, RoutedEventArgs e)
    {
        var dlg = new OpenFileDialog
        {
            Title = "Add Audio Files to Selected Playlist",
            Filter = "Supported Audio (*.wav;*.mp3;*.flac;*.ogg;*.aac;*.m4a)|*.wav;*.mp3;*.flac;*.ogg;*.aac;*.m4a|All Files (*.*)|*.*",
            Multiselect = true
        };
        if (dlg.ShowDialog() == true)
        {
            await AddExternalPathsToSelectedPlaylistAsync(dlg.FileNames);
        }
    }

    private async void AddFolderToSelectedPlaylist_Click(object sender, RoutedEventArgs e)
    {
        var dlg = new OpenFolderDialog
        {
            Title = "Scan Folder and Add All Audio Tracks to Selected Playlist",
            Multiselect = true
        };
        if (dlg.ShowDialog() == true)
        {
            await AddExternalPathsToSelectedPlaylistAsync(dlg.FolderNames);
        }
    }

    private async void PlaylistItemsDataGrid_Drop(object sender, DragEventArgs e)
    {
        if (e.Data.GetDataPresent(DataFormats.FileDrop) &&
            e.Data.GetData(DataFormats.FileDrop) is string[] paths &&
            paths.Length > 0)
        {
            await AddExternalPathsToSelectedPlaylistAsync(paths);
        }
    }

    private async void RemoveSelectedPlaylistItem_Click(object sender, RoutedEventArgs e)
    {
        if (PlaylistsListBox.SelectedItem is not PlaylistDto pl ||
            PlaylistItemsDataGrid.SelectedItem is not PlaylistItemDto item) return;

        pl.Items.RemoveAll(i => i.Id == item.Id);
        for (int i = 0; i < pl.Items.Count; i++)
            pl.Items[i] = pl.Items[i] with { Position = i + 1 };

        await _client.SavePlaylistAsync(pl);
        await ReloadPlaylistsAndSelectAsync(pl.Id);
    }

    private async void MovePlaylistItemUp_Click(object sender, RoutedEventArgs e)
    {
        if (PlaylistsListBox.SelectedItem is not PlaylistDto pl ||
            PlaylistItemsDataGrid.SelectedItem is not PlaylistItemDto item) return;

        int idx = pl.Items.FindIndex(i => i.Id == item.Id);
        if (idx <= 0) return;
        pl.Items.RemoveAt(idx);
        pl.Items.Insert(idx - 1, item);
        for (int i = 0; i < pl.Items.Count; i++)
            pl.Items[i] = pl.Items[i] with { Position = i + 1 };

        await _client.SavePlaylistAsync(pl);
        await ReloadPlaylistsAndSelectAsync(pl.Id);
    }

    private async void MovePlaylistItemDown_Click(object sender, RoutedEventArgs e)
    {
        if (PlaylistsListBox.SelectedItem is not PlaylistDto pl ||
            PlaylistItemsDataGrid.SelectedItem is not PlaylistItemDto item) return;

        int idx = pl.Items.FindIndex(i => i.Id == item.Id);
        if (idx < 0 || idx >= pl.Items.Count - 1) return;
        pl.Items.RemoveAt(idx);
        pl.Items.Insert(idx + 1, item);
        for (int i = 0; i < pl.Items.Count; i++)
            pl.Items[i] = pl.Items[i] with { Position = i + 1 };

        await _client.SavePlaylistAsync(pl);
        await ReloadPlaylistsAndSelectAsync(pl.Id);
    }

    private async void SyncRtmsNow_Click(object sender, RoutedEventArgs e)
    {
        await _client.TriggerRtmsSyncAsync();
        SchedulesDataGrid.ItemsSource = await _client.GetSchedulesAsync();
        ScheduleEventsDataGrid.ItemsSource = await _client.GetScheduleEventsAsync();
        PlaybackLogsDataGrid.ItemsSource = await _client.GetPlaybackLogsAsync(200);
    }

    private async void CreateQuickSchedule_Click(object sender, RoutedEventArgs e)
    {
        var mediaList = await _client.GetMediaAsync();
        var commercial = mediaList.FirstOrDefault(m => m.CategoryName == "Advertisements") ?? mediaList.FirstOrDefault();
        if (commercial == null) return;

        string nextMinute = DateTime.Now.AddMinutes(1).ToString("HH:mm");
        var schedule = new ScheduleDto
        {
            Id = $"SCH-LOCAL-{DateTime.Now:HHmmss}",
            Name = $"Scheduled Break ({commercial.Title})",
            ScheduleType = "Commercial",
            ClientName = "Krystal Technologies",
            ProductName = commercial.Title,
            ContractNumber = "CNT-LOCAL-01",
            MediaId = commercial.Id,
            StartDate = DateTime.Now.ToString("yyyy-MM-dd"),
            EndDate = DateTime.Now.AddDays(7).ToString("yyyy-MM-dd"),
            HourPoints = new List<string> { nextMinute },
            Priority = 10,
            InterruptPolicy = ScheduleInterruptPolicy.SoftCrossfadeAtScheduledTime
        };

        await _client.SaveScheduleAsync(schedule);
        SchedulesDataGrid.ItemsSource = await _client.GetSchedulesAsync();
        ScheduleEventsDataGrid.ItemsSource = await _client.GetScheduleEventsAsync();
    }

    private async void RefreshLogs_Click(object sender, RoutedEventArgs e)
    {
        PlaybackLogsDataGrid.ItemsSource = await _client.GetPlaybackLogsAsync(200);
    }

    private async void SwitchSelectedAudioDevice_Click(object sender, RoutedEventArgs e)
    {
        if (AudioDevicesDataGrid.SelectedItem is AudioDeviceDto dev)
        {
            await _client.SwitchAudioDeviceAsync(dev);
            AudioDevicesDataGrid.ItemsSource = await _client.GetAudioDevicesAsync();
        }
    }

    private async void SwitchSelectedMonitorDevice_Click(object sender, RoutedEventArgs e)
    {
        if (AudioDevicesDataGrid.SelectedItem is AudioDeviceDto dev)
        {
            await _client.SwitchMonitorDeviceAsync(dev);
        }
    }

    private async void SaveStationSettings_Click(object sender, RoutedEventArgs e)
    {
        var dict = new Dictionary<string, string>
        {
            ["StationName"] = SettingStationNameBox.Text.Trim(),
            ["DefaultCrossfadeMs"] = SettingCrossfadeMsBox.Text.Trim(),
            ["SilenceThresholdDb"] = SettingSilenceThresholdBox.Text.Trim(),
            ["SilenceTimeoutSeconds"] = SettingSilenceTimeoutBox.Text.Trim(),
            ["RtmsBaseUrl"] = SettingRtmsUrlBox.Text.Trim()
        };

        await _client.SaveSystemSettingsAsync(dict);
        StationIdentityText.Text = dict["StationName"].ToUpperInvariant();
        SettingsSavedFeedbackText.Text = $"✔ Saved at {DateTime.Now:HH:mm:ss}";
    }

    private async void ClearAllDemoRecords_Click(object sender, RoutedEventArgs e)
    {
        var confirm = MessageBox.Show(
            "Purge all demo/media records, playlists, queue items, schedules, and playback logs, and reset all Cartwall slots to empty?",
            "Confirm Full Demo & Media Purge",
            MessageBoxButton.YesNo,
            MessageBoxImage.Warning);

        if (confirm == MessageBoxResult.Yes)
        {
            await _client.ClearAllDemoRecordsAsync();
            await RefreshAllTabsAsync();
            SettingsSavedFeedbackText.Text = $"✔ All demo records cleared at {DateTime.Now:HH:mm:ss}";
        }
    }

    // ================= COLLAPSIBLE PFL / CUE DECK HANDLERS =================
    private void UpdatePrelistenUi(PrelistenStatusDto pfl)
    {
        _lastPrelistenStatus = pfl;
        PrelistenStateBadgeText.Text = pfl.Status.ToString().ToUpperInvariant();
        PrelistenStateBadgeText.Foreground = new SolidColorBrush(
            pfl.Status == PlaybackStatus.Playing ? Color.FromRgb(0, 230, 118) :
            pfl.Status == PlaybackStatus.Paused ? Color.FromRgb(255, 179, 0) :
            Color.FromRgb(138, 155, 178));

        if (pfl.CurrentMedia != null)
        {
            PrelistenTitleText.Text = $"{pfl.CurrentMedia.Title} — {pfl.CurrentMedia.Artist} ({pfl.CurrentMedia.MediaNumber})";
            string cueOutStr = pfl.CueOutMs > 0 ? $"{pfl.CueOutMs} ms" : "End";
            PrelistenSubtitleText.Text = $"Monitor: {pfl.MonitorDeviceName} • Cue In: {pfl.CueInMs} ms | Cue Out: {cueOutStr}";
        }
        else
        {
            PrelistenTitleText.Text = "Select any track and click '🎧 Cue / PFL' to audition off-air";
            PrelistenSubtitleText.Text = $"Monitor: {pfl.MonitorDeviceName} • Isolated from On-Air";
        }

        PrelistenElapsedText.Text = TimeSpan.FromMilliseconds(Math.Max(0, pfl.ElapsedMs)).ToString(@"mm\:ss\.f");
        PrelistenRemainingText.Text = "-" + TimeSpan.FromMilliseconds(Math.Max(0, pfl.RemainingMs)).ToString(@"mm\:ss\.f");

        _suppressPrelistenScrubEvent = true;
        PrelistenScrubSlider.Maximum = Math.Max(1, pfl.TotalDurationMs);
        PrelistenScrubSlider.Value = Math.Clamp(pfl.ElapsedMs, 0, Math.Max(1, pfl.TotalDurationMs));
        _suppressPrelistenScrubEvent = false;

        double lPct = Math.Clamp((pfl.LeftLevelDb + 60.0) / 60.0 * 100.0, 0, 100);
        double rPct = Math.Clamp((pfl.RightLevelDb + 60.0) / 60.0 * 100.0, 0, 100);
        PrelistenLeftVuBar.Value = lPct;
        PrelistenRightVuBar.Value = rPct;
        PrelistenVuText.Text = $"{Math.Max(pfl.LeftLevelDb, pfl.RightLevelDb):F0} dB";

        _suppressPrelistenVolumeEvent = true;
        PrelistenVolumeSlider.Value = pfl.VolumeDb;
        _suppressPrelistenVolumeEvent = false;
    }

    private async void PrelistenSelectedQueueItem_Click(object sender, RoutedEventArgs e)
    {
        if (QueueDataGrid.SelectedItem is QueueItemDto qItem)
        {
            PflCueDeckPanel.Visibility = Visibility.Visible;
            var res = await _client.StartPrelistenAsync(qItem.MediaId, qItem.CustomStartMs > 0 ? qItem.CustomStartMs : null);
            if (res != null) UpdatePrelistenUi(res);
        }
    }

    private async void PrelistenSelectedMedia_Click(object sender, RoutedEventArgs e)
    {
        if (MediaLibraryDataGrid.SelectedItem is MediaItemDto media)
        {
            PflCueDeckPanel.Visibility = Visibility.Visible;
            var res = await _client.StartPrelistenAsync(media.Id);
            if (res != null) UpdatePrelistenUi(res);
        }
    }

    private async void PrelistenSelectedPlaylistItem_Click(object sender, RoutedEventArgs e)
    {
        if (PlaylistItemsDataGrid.SelectedItem is PlaylistItemDto pItem)
        {
            PflCueDeckPanel.Visibility = Visibility.Visible;
            var res = await _client.StartPrelistenAsync(pItem.MediaId, pItem.CustomCueInMs > 0 ? pItem.CustomCueInMs : null);
            if (res != null) UpdatePrelistenUi(res);
        }
    }

    private async void PrelistenPlayPause_Click(object sender, RoutedEventArgs e)
    {
        if (_lastPrelistenStatus.Status == PlaybackStatus.Stopped && _lastPrelistenStatus.CurrentMedia != null)
        {
            var res = await _client.StartPrelistenAsync(_lastPrelistenStatus.CurrentMedia.Id);
            if (res != null) UpdatePrelistenUi(res);
        }
        else
        {
            var res = await _client.TogglePausePrelistenAsync();
            if (res != null) UpdatePrelistenUi(res);
        }
    }

    private async void PrelistenStop_Click(object sender, RoutedEventArgs e)
    {
        var res = await _client.StopPrelistenAsync();
        if (res != null) UpdatePrelistenUi(res);
    }

    private async void PrelistenStepBack_Click(object sender, RoutedEventArgs e)
    {
        long target = Math.Max(0, _lastPrelistenStatus.ElapsedMs - 5000);
        var res = await _client.SeekPrelistenAsync(target);
        if (res != null) UpdatePrelistenUi(res);
    }

    private async void PrelistenStepForward_Click(object sender, RoutedEventArgs e)
    {
        long target = Math.Min(_lastPrelistenStatus.TotalDurationMs, _lastPrelistenStatus.ElapsedMs + 5000);
        var res = await _client.SeekPrelistenAsync(target);
        if (res != null) UpdatePrelistenUi(res);
    }

    private async void PrelistenScrubSlider_MouseUp(object sender, MouseButtonEventArgs e)
    {
        if (_client == null) return;
        var res = await _client.SeekPrelistenAsync((long)PrelistenScrubSlider.Value);
        if (res != null) UpdatePrelistenUi(res);
    }

    private void PrelistenScrubSlider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (_suppressPrelistenScrubEvent) return;
        PrelistenElapsedText.Text = TimeSpan.FromMilliseconds(Math.Max(0, e.NewValue)).ToString(@"mm\:ss\.f");
    }

    private async void PrelistenVolumeSlider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (_suppressPrelistenVolumeEvent || _client == null) return;
        try { await _client.SetPrelistenVolumeAsync(e.NewValue); } catch { }
    }

    private async void PrelistenSetCueIn_Click(object sender, RoutedEventArgs e)
    {
        if (_lastPrelistenStatus.CurrentMedia == null) return;
        long cueIn = _lastPrelistenStatus.ElapsedMs;
        var updated = await _client.SaveCuePointsAsync(_lastPrelistenStatus.CurrentMedia.Id, cueInMs: cueIn);
        if (updated != null)
        {
            UpdatePrelistenUi(_lastPrelistenStatus with { CurrentMedia = updated, CueInMs = updated.CueInMs });
            MediaLibraryDataGrid.ItemsSource = await _client.GetMediaAsync(MediaSearchBox.Text);
        }
    }

    private async void PrelistenSetCueOut_Click(object sender, RoutedEventArgs e)
    {
        if (_lastPrelistenStatus.CurrentMedia == null) return;
        long cueOut = _lastPrelistenStatus.ElapsedMs;
        var updated = await _client.SaveCuePointsAsync(_lastPrelistenStatus.CurrentMedia.Id, cueOutMs: cueOut);
        if (updated != null)
        {
            UpdatePrelistenUi(_lastPrelistenStatus with { CurrentMedia = updated, CueOutMs = updated.CueOutMs });
            MediaLibraryDataGrid.ItemsSource = await _client.GetMediaAsync(MediaSearchBox.Text);
        }
    }

    private async void PrelistenResetCue_Click(object sender, RoutedEventArgs e)
    {
        if (_lastPrelistenStatus.CurrentMedia == null) return;
        var updated = await _client.SaveCuePointsAsync(_lastPrelistenStatus.CurrentMedia.Id, cueInMs: 0, cueOutMs: 0);
        if (updated != null)
        {
            UpdatePrelistenUi(_lastPrelistenStatus with { CurrentMedia = updated, CueInMs = 0, CueOutMs = 0 });
            MediaLibraryDataGrid.ItemsSource = await _client.GetMediaAsync(MediaSearchBox.Text);
        }
    }

    private async void RefreshAllData_Click(object sender, RoutedEventArgs e) =>
        await RefreshAllTabsAsync();

    private void Window_Closing(object sender, System.ComponentModel.CancelEventArgs e)
    {
        // Avoid interactive dialog during automated screenshot capture runs
        string[] args = Environment.GetCommandLineArgs();
        if (args.Any(a => string.Equals(a, "--capture-screenshots", StringComparison.OrdinalIgnoreCase)))
            return;

        var choice = MessageBox.Show(
            "Do you want to STOP audio playback and shut down the Krystal Playout Background Service as well?\n\n" +
            "• Click YES to stop all audio playback and exit completely.\n" +
            "• Click NO to keep 24/7 On-Air Broadcast Playback running in the background while the Studio window is closed.\n" +
            "• Click CANCEL to stay in Krystal Playout Studio.",
            "Exit Krystal Playout Studio",
            MessageBoxButton.YesNoCancel,
            MessageBoxImage.Question,
            MessageBoxResult.Yes);

        if (choice == MessageBoxResult.Cancel)
        {
            e.Cancel = true;
            return;
        }

        if (choice == MessageBoxResult.Yes)
        {
            try
            {
                _client.StopAsync(0).GetAwaiter().GetResult();
                _client.StopAllCartsAsync().GetAwaiter().GetResult();
                _client.StopPrelistenAsync().GetAwaiter().GetResult();
                _client.ShutdownServiceAsync().GetAwaiter().GetResult();
            }
            catch { }

            try
            {
                foreach (var p in Process.GetProcessesByName("KrystalPlayout.Service"))
                {
                    try { p.Kill(); } catch { }
                }
            }
            catch { }
        }
    }
}
