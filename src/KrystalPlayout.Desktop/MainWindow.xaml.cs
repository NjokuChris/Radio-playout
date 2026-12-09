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
    private int _cartBankCount = 3;
    private readonly Dictionary<int, string> _cartBankNames = new();
    private readonly Dictionary<int, string> _cartBankColors = new();
    private readonly Dictionary<int, int> _cartBankColumns = new();
    private readonly HashSet<int> _deletedCartBanks = new();
    private string _cartHotkeyModifier = "None"; // None | Ctrl | Alt | Shift
    private bool _cartPlayOnlyOneAtATime;
    private bool _cartEditModeActive;
    private MediaItemDto? _selectedLibraryAsset;
    private QueueItemDto? _lastActiveOrStoppedItem;
    private QueueItemDto? _stackMoveSourceItem;
    private bool _globalPreviewMode;
    private bool _globalDeleteMode;
    private bool _stackShowBackTimer = true;
    private bool _stackShowDate = true;
    private bool _stackShowOutput = true;
    private bool _stackShowIntroCountdown = true;
    private string _stackEventFieldOrder = "Title,Artist,Category,Length,AssetId";
    private long _currentIntroMs;
    private System.Windows.Controls.Primitives.UniformGrid? _cartUniformGrid;
    private List<PlaylistDto> _studioPlaylists = new();
    private List<QueueItemDto> _liveQueueCache = new();
    private string _activePlaylistTabId = "__ON_AIR__";
    private string _onAirTabName = "ON-AIR";
    private readonly Dictionary<string, string> _playlistTabColors = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, bool> _playlistQueueModes = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, bool> _playlistNonPlayable = new(StringComparer.OrdinalIgnoreCase);
    private readonly List<(string Id, string Title, string Url)> _webBrowserTabs = new();
    private List<ActivityLogDto> _activityLogsCache = new();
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
        _client.DomainStateChanged += OnDomainStateChanged;
        _client.ConnectionStateChanged += OnConnectionStateChanged;
        _client.ApiErrorOccurred += msg => Dispatcher.BeginInvoke(() =>
        {
            if (FooterStatusText != null)
            {
                FooterStatusText.Text = $"⚠ {msg}";
                FooterStatusText.Foreground = new SolidColorBrush(Color.FromRgb(248, 113, 113));
            }
        });

        _clockTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(250) };
        _clockTimer.Tick += (_, _) =>
        {
            var now = DateTime.Now;
            bool use24h = TimeAnnouncer24HrCheck?.IsChecked != false;
            string clockFmt = use24h ? "HH:mm:ss" : "hh:mm:ss tt";
            WallClockText.Text = now.ToString("HH:mm:ss");
            WallDateText.Text = now.ToString("ddd, dd MMM yyyy").ToUpperInvariant();
            if (StackHeaderClockText != null) StackHeaderClockText.Text = now.ToString(clockFmt);
            if (StackDateDayText != null)
            {
                StackDateDayText.Text = now.ToString("dddd, yyyy-MM-dd");
                StackDateDayText.Visibility = _stackShowDate ? Visibility.Visible : Visibility.Collapsed;
            }
            if (StackStationNameText != null) StackStationNameText.Text = StationIdentityText.Text;
        };
        _clockTimer.Start();

        Loaded += MainWindow_Loaded;
        PreviewKeyDown += MainWindow_PreviewKeyDown;
    }

    private void MainWindow_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.F && (Keyboard.Modifiers & ModifierKeys.Control) == ModifierKeys.Control)
        {
            NavLibraryRadio.IsChecked = true;
            AdvancedLibraryWidget?.FocusSearchBox();
            e.Handled = true;
        }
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
        AdvancedPlaylistWidget.AttachServiceClient(_client, StationIdentityText.Text);
        await AdvancedPlaylistWidget.RefreshAsync();
        AdvancedLibraryWidget.AttachServiceClient(_client, StationIdentityText.Text);
        AdvancedLibraryWidget.SelectedAssetChanged += OnLibrarySelectedAssetChanged;
        AdvancedLibraryWidget.CueAssetRequested += async asset => await TogglePrelistenMediaAsync(asset.Id);
        AdvancedLibraryWidget.LibraryMutated += () => _ = RefreshStudioQuickSearchAsync();
        await AdvancedLibraryWidget.RefreshAsync();
        StudioCartwallWidget.AttachServiceClient(_client);
        StudioCartwallWidget.InsertAssetSelected += OnLibrarySelectedAssetChanged;
        StudioCartwallWidget.WorkflowRequested += ExecuteCartwallWorkflowAsync;
        await StudioCartwallWidget.RefreshAsync();

        StudioAudioEditorWidget.AttachServiceClient(_client, StationIdentityText.Text);
        await StudioAudioEditorWidget.RefreshEnvironmentAsync();
        StudioAudioEditorWidget.AssetSaved += saved =>
        {
            _ = AdvancedLibraryWidget.RefreshAsync();
            _ = RefreshStudioQuickSearchAsync();
            FooterStatusText.Text = $"✔ Saved '{saved.Title}' ({saved.MediaNumber}) to Media Library.";
        };
        StudioAudioEditorWidget.WaveformEditorRequested += asset => AdvancedLibraryWidget.OpenWaveformEditorForAsset(asset);
        AdvancedLibraryWidget.OpenNewInAudioEditorRequested += async assetType =>
        {
            NavAudioEditorRadio.IsChecked = true;
            await StudioAudioEditorWidget.StartNewAssetAsync(assetType);
        };
        AdvancedLibraryWidget.OpenFullEditInAudioEditorRequested += async asset =>
        {
            NavAudioEditorRadio.IsChecked = true;
            await StudioAudioEditorWidget.LoadExistingAssetAsync(asset.Id);
        };

        StudioVoiceTrackerWidget.AttachServiceClient(_client, StationIdentityText.Text);
        StudioVoiceTrackerWidget.OnLiveQueueUpdated(_liveQueueCache);
        _ = LoadTier2DataAsync();
        StudioVoiceTrackerWidget.VoiceTrackSaved += session =>
        {
            _ = AdvancedPlaylistWidget.RefreshAsync();
            _ = AdvancedLibraryWidget.RefreshAsync();
            _ = RefreshStudioQuickSearchAsync();
            FooterStatusText.Text = $"✔ Successfully saved VT entry '{session.Title}' (v{session.ActiveVersionNumber}).";
        };
        StudioVoiceTrackerWidget.StatusMessageChanged += msg => FooterStatusText.Text = msg;
        AdvancedPlaylistWidget.EditVoiceTrackRequested += async vtItem =>
        {
            NavVoiceTrackerRadio.IsChecked = true;
            await StudioVoiceTrackerWidget.LoadVoiceTrackEntryAsync(vtItem.Id, _liveQueueCache);
        };
        AdvancedPlaylistWidget.ExternalFilesDropped += async paths =>
        {
            await ImportPathsAsync(paths, enqueueAfterImport: true);
        };
        AdvancedPlaylistWidget.CueMediaRequested += async mediaId =>
        {
            await TogglePrelistenMediaAsync(mediaId);
        };

        // Support automated multi-resolution screenshot capture
        string[] args = Environment.GetCommandLineArgs();
        int idx = Array.FindIndex(args, a => string.Equals(a, "--capture-screenshots", StringComparison.OrdinalIgnoreCase));
        int layoutIdx = Array.FindIndex(args, a => string.Equals(a, "--capture-layout", StringComparison.OrdinalIgnoreCase));
        int plWidgetIdx = Array.FindIndex(args, a => string.Equals(a, "--capture-playlist-widget", StringComparison.OrdinalIgnoreCase));
        int libWidgetIdx = Array.FindIndex(args, a => string.Equals(a, "--capture-library-widget", StringComparison.OrdinalIgnoreCase));
        int cwWidgetIdx = Array.FindIndex(args, a => string.Equals(a, "--capture-cartwall-widget", StringComparison.OrdinalIgnoreCase));
        int aeWidgetIdx = Array.FindIndex(args, a => string.Equals(a, "--capture-audio-editor", StringComparison.OrdinalIgnoreCase));
        int vtWidgetIdx = Array.FindIndex(args, a => string.Equals(a, "--capture-voice-tracker", StringComparison.OrdinalIgnoreCase));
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
        else if (plWidgetIdx >= 0 && plWidgetIdx + 1 < args.Length)
        {
            ViewRightStudioDock.Visibility = Visibility.Collapsed;
            ViewPlaylistManager.Visibility = Visibility.Visible;
            AdvancedPlaylistWidget.Visibility = Visibility.Visible;
            StationPlaylistEditorPanel.Visibility = Visibility.Collapsed;
            await AdvancedPlaylistWidget.RefreshAsync();
            await CaptureTargetResolutionScreenshotsAsync(args[plWidgetIdx + 1], drivePlayback: false);
            Application.Current.Shutdown();
        }
        else if (libWidgetIdx >= 0 && libWidgetIdx + 1 < args.Length)
        {
            ViewRightStudioDock.Visibility = Visibility.Collapsed;
            ViewAudioLibrary.Visibility = Visibility.Visible;
            AdvancedLibraryWidget.Visibility = Visibility.Visible;
            LegacyMediaVaultPanel.Visibility = Visibility.Collapsed;
            await AdvancedLibraryWidget.RefreshAsync();
            await CaptureTargetResolutionScreenshotsAsync(args[libWidgetIdx + 1], drivePlayback: false);
            Application.Current.Shutdown();
        }
        else if (cwWidgetIdx >= 0 && cwWidgetIdx + 1 < args.Length)
        {
            ViewRightStudioDock.Visibility = Visibility.Visible;
            RightPanelSearchLibrary.Visibility = Visibility.Collapsed;
            RightPanelInstantCarts.Visibility = Visibility.Visible;
            RightTabCartsBtn.Background = new SolidColorBrush(Color.FromRgb(30, 136, 229));
            RightTabCartsBtn.Foreground = Brushes.White;
            RightTabSearchBtn.Background = new SolidColorBrush(Color.FromRgb(22, 32, 48));
            RightTabSearchBtn.Foreground = new SolidColorBrush(Color.FromRgb(148, 163, 184));
            await StudioCartwallWidget.RefreshAsync();
            await CaptureTargetResolutionScreenshotsAsync(args[cwWidgetIdx + 1], drivePlayback: false);
            Application.Current.Shutdown();
        }
        else if (aeWidgetIdx >= 0 && aeWidgetIdx + 1 < args.Length)
        {
            ViewRightStudioDock.Visibility = Visibility.Collapsed;
            StudioAudioEditorWidget.Visibility = Visibility.Visible;
            var media = await _client.GetMediaAsync();
            if (media.Count > 0) await StudioAudioEditorWidget.LoadExistingAssetAsync(media[0].Id);
            else await StudioAudioEditorWidget.StartNewAssetAsync(MediaAssetType.StandardAudio);
            await CaptureTargetResolutionScreenshotsAsync(args[aeWidgetIdx + 1], drivePlayback: false);
            Application.Current.Shutdown();
        }
        else if (vtWidgetIdx >= 0 && vtWidgetIdx + 1 < args.Length)
        {
            NavVoiceTrackerRadio.IsChecked = true;
            ViewRightStudioDock.Visibility = Visibility.Collapsed;
            StudioVoiceTrackerWidget.Visibility = Visibility.Visible;
            var q = await _client.GetQueueAsync();
            var vt = q.FirstOrDefault(x => x.IsVoiceTrack);
            if (vt == null && q.Count >= 2)
            {
                // Insert a temporary VT slot between track 1 and track 2 so the production view is populated
                var media = await _client.GetMediaAsync();
                if (media.Count > 0)
                {
                    await _client.InsertMediaAtPositionAsync(media[0].Id, 1, PlaybackSourceType.LiveAssistManual, isVoiceTrack: true, linkedPrevMediaId: q[0].MediaId, linkedNextMediaId: q[1].MediaId, addedBy: "VT_CAPTURE");
                    q = await _client.GetQueueAsync();
                    vt = q.FirstOrDefault(x => x.IsVoiceTrack);
                }
            }
            if (vt != null) await StudioVoiceTrackerWidget.LoadVoiceTrackEntryAsync(vt.Id, q);
            await CaptureTargetResolutionScreenshotsAsync(args[vtWidgetIdx + 1], drivePlayback: false);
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
                string[] candidates =
                {
                    Path.GetFullPath(Path.Combine(baseDir, "..", "ServiceClean3", "KrystalPlayout.Service.exe")),
                    Path.GetFullPath(Path.Combine(baseDir, "..", "ServiceClean2", "KrystalPlayout.Service.exe")),
                    Path.GetFullPath(Path.Combine(baseDir, "..", "..", "..", "..", "KrystalPlayout.Service", "bin", "Release", "net8.0-windows", "KrystalPlayout.Service.exe")),
                    Path.GetFullPath(Path.Combine(baseDir, "..", "..", "..", "..", "KrystalPlayout.Service", "bin", "Debug", "net8.0-windows", "KrystalPlayout.Service.exe"))
                };
                serviceExe = candidates.FirstOrDefault(File.Exists) ?? serviceExe;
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
            _studioPlaylists = playlists;
            PlaylistsListBox.ItemsSource = playlists;
            if (playlists.Count > 0 && PlaylistsListBox.SelectedItem == null)
                PlaylistsListBox.SelectedIndex = 0;
            RebuildPlaylistTabs();

            SchedulesDataGrid.ItemsSource = await _client.GetSchedulesAsync();
            ScheduleEventsDataGrid.ItemsSource = await _client.GetScheduleEventsAsync();
            PlaybackLogsDataGrid.ItemsSource = await _client.GetPlaybackLogsAsync(200);
            _activityLogsCache = await _client.GetActivityLogsAsync(400);
            ApplyActivityLogFilter();
            await RefreshActivityLogsAsync();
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
                await LoadSettingsIntoUiAsync();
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
        _liveQueueCache = queue;
        if (_activePlaylistTabId == "__ON_AIR__")
        {
            QueueDataGrid.ItemsSource = queue;
            QueueCountBadgeText.Text = $"{queue.Count} ITEM{(queue.Count == 1 ? "" : "S")}";
        }
        AdvancedPlaylistWidget?.OnLiveQueueUpdated(queue);
    }

    // ================= MULTI-PLAYLIST TABS & WIDEORBIT CARD HANDLERS =================
    private void RebuildPlaylistTabs()
    {
        if (PlaylistTabsPanel == null) return;
        PlaylistTabsPanel.Children.Clear();

        AddPlaylistTabButton("__ON_AIR__", _onAirTabName, null);
        foreach (var pl in _studioPlaylists)
        {
            AddPlaylistTabButton(pl.Id, pl.Name, pl);
        }
        foreach (var web in _webBrowserTabs)
        {
            AddPlaylistTabButton(web.Id, web.Title, null, isWebTab: true);
        }

        RebuildManagerPlaylistTabs();
    }

    private void RebuildManagerPlaylistTabs()
    {
        if (ManagerPlaylistTabsPanel == null) return;
        ManagerPlaylistTabsPanel.Children.Clear();
        string? selectedId = (PlaylistsListBox?.SelectedItem as PlaylistDto)?.Id;

        foreach (var pl in _studioPlaylists)
        {
            var playlist = pl;
            bool isActive = string.Equals(playlist.Id, selectedId, StringComparison.OrdinalIgnoreCase);
            var tabBtn = new Button
            {
                Content = new TextBlock
                {
                    Text = $"{playlist.Name} ({playlist.Items.Count})",
                    TextTrimming = TextTrimming.CharacterEllipsis,
                    MaxWidth = 135
                },
                Padding = new Thickness(10, 4, 10, 4),
                Margin = new Thickness(0, 0, 2, 0),
                FontSize = 11,
                FontWeight = isActive ? FontWeights.Bold : FontWeights.SemiBold,
                Foreground = isActive ? Brushes.White : new SolidColorBrush(Color.FromRgb(203, 213, 225)),
                Background = new SolidColorBrush(isActive ? Color.FromRgb(30, 136, 229) : Color.FromRgb(22, 32, 48)),
                BorderBrush = new SolidColorBrush(isActive ? Color.FromRgb(96, 165, 250) : Color.FromRgb(51, 65, 85)),
                BorderThickness = new Thickness(1, 1, 1, 0),
                Cursor = Cursors.Hand,
                ToolTip = $"{playlist.Name} ({playlist.Items.Count} tracks) — Left-click to view • Right-click for Rename, Delete or Load to On-Air"
            };
            tabBtn.Click += (_, _) =>
            {
                PlaylistsListBox.SelectedItem = playlist;
                RebuildManagerPlaylistTabs();
            };
            tabBtn.MouseRightButtonUp += (_, ev) =>
            {
                ev.Handled = true;
                var menu = new ContextMenu();
                var rename = new MenuItem { Header = "Rename..." };
                rename.Click += async (_, _) =>
                {
                    string? entered = PromptTextDialog("Rename Playlist", "Enter new playlist name:", playlist.Name);
                    if (string.IsNullOrWhiteSpace(entered)) return;
                    await _client.SavePlaylistAsync(playlist with { Name = entered.Trim() });
                    _studioPlaylists = await _client.GetPlaylistsAsync();
                    PlaylistsListBox.ItemsSource = _studioPlaylists;
                    PlaylistsListBox.SelectedItem = _studioPlaylists.FirstOrDefault(p => p.Id == playlist.Id);
                    RebuildPlaylistTabs();
                };
                var load = new MenuItem { Header = "Load to On-Air" };
                load.Click += async (_, _) =>
                {
                    await _client.LoadPlaylistToQueueAsync(playlist.Id, replace: true);
                    await SelectPlaylistTabAsync("__ON_AIR__");
                    FooterStatusText.Text = $"Loaded '{playlist.Name}' to On-Air Broadcast Playlist.";
                };
                var del = new MenuItem { Header = "Delete" };
                del.Click += async (_, _) =>
                {
                    if (MessageBox.Show($"Delete playlist '{playlist.Name}'?", "Delete Playlist", MessageBoxButton.YesNo, MessageBoxImage.Warning) != MessageBoxResult.Yes) return;
                    await _client.DeletePlaylistAsync(playlist.Id);
                    _studioPlaylists = await _client.GetPlaylistsAsync();
                    PlaylistsListBox.ItemsSource = _studioPlaylists;
                    if (_studioPlaylists.Count > 0) PlaylistsListBox.SelectedIndex = 0;
                    RebuildPlaylistTabs();
                };
                menu.Items.Add(rename);
                menu.Items.Add(load);
                menu.Items.Add(new Separator());
                menu.Items.Add(del);
                tabBtn.ContextMenu = menu;
                menu.IsOpen = true;
            };
            ManagerPlaylistTabsPanel.Children.Add(tabBtn);
        }
    }

    private void ScrollManagerPlaylistTabsLeft_Click(object sender, RoutedEventArgs e) =>
        ManagerPlaylistTabsScrollViewer?.ScrollToHorizontalOffset(Math.Max(0, ManagerPlaylistTabsScrollViewer.HorizontalOffset - 120));

    private void ScrollManagerPlaylistTabsRight_Click(object sender, RoutedEventArgs e) =>
        ManagerPlaylistTabsScrollViewer?.ScrollToHorizontalOffset(ManagerPlaylistTabsScrollViewer.HorizontalOffset + 120);

    private async void ManagerAddPlaylist_Click(object sender, RoutedEventArgs e)
    {
        int nextNum = _studioPlaylists.Count + 1;
        string? name = PromptTextDialog("Create New Playlist", "Enter name for the new Station Playlist:", $"Playlist {nextNum}");
        if (string.IsNullOrWhiteSpace(name)) return;

        var newPl = new PlaylistDto
        {
            Id = $"PL-{Guid.NewGuid().ToString("N")[..8].ToUpperInvariant()}",
            Name = name.Trim(),
            Description = "Created in Playlist Manager",
            Items = new List<PlaylistItemDto>()
        };
        await _client.SavePlaylistAsync(newPl);
        _studioPlaylists = await _client.GetPlaylistsAsync();
        PlaylistsListBox.ItemsSource = _studioPlaylists;
        PlaylistsListBox.SelectedItem = _studioPlaylists.FirstOrDefault(p => p.Id == newPl.Id);
        RebuildPlaylistTabs();
        FooterStatusText.Text = $"Created new playlist '{newPl.Name}'.";
    }

    private void AddPlaylistTabButton(string tabId, string label, PlaylistDto? savedPlaylist, bool isWebTab = false)
    {
        bool isActive = string.Equals(_activePlaylistTabId, tabId, StringComparison.OrdinalIgnoreCase);
        bool isNonPlayable = _playlistNonPlayable.TryGetValue(tabId, out bool np) && np;
        string display = isNonPlayable ? $"{label} (Prep)" : label;

        Brush bgBrush;
        if (_playlistTabColors.TryGetValue(tabId, out var hex) && !string.IsNullOrWhiteSpace(hex))
        {
            try
            {
                var col = (Color)ColorConverter.ConvertFromString(hex);
                bgBrush = isActive ? new SolidColorBrush(col) : new SolidColorBrush(Color.FromArgb(145, col.R, col.G, col.B));
            }
            catch
            {
                bgBrush = new SolidColorBrush(isActive ? Color.FromRgb(30, 136, 229) : Color.FromRgb(22, 32, 48));
            }
        }
        else
        {
            bgBrush = new SolidColorBrush(isActive ? Color.FromRgb(30, 136, 229) : Color.FromRgb(22, 32, 48));
        }

        var tabBtn = new Button
        {
            Content = new TextBlock
            {
                Text = display,
                TextTrimming = TextTrimming.CharacterEllipsis,
                MaxWidth = 108
            },
            Padding = new Thickness(10, 4, 10, 4),
            Margin = new Thickness(0, 0, 2, 0),
            FontSize = 11,
            FontWeight = isActive ? FontWeights.Bold : FontWeights.SemiBold,
            Foreground = isActive ? Brushes.White : new SolidColorBrush(Color.FromRgb(203, 213, 225)),
            Background = bgBrush,
            BorderBrush = new SolidColorBrush(isActive ? Color.FromRgb(96, 165, 250) : Color.FromRgb(51, 65, 85)),
            BorderThickness = new Thickness(1, 1, 1, 0),
            Cursor = Cursors.Hand,
            ToolTip = $"{label} — Left-click to view • Right-click for Rename, Delete, Color, Queue mode, Non-playable & Set Active"
        };
        tabBtn.Click += async (_, _) => await SelectPlaylistTabAsync(tabId);
        tabBtn.MouseRightButtonUp += (_, ev) => ShowPlaylistTabContextMenu(tabBtn, tabId, label, savedPlaylist, ev, isWebTab);
        PlaylistTabsPanel.Children.Add(tabBtn);
    }

    private async Task SelectPlaylistTabAsync(string tabId)
    {
        _activePlaylistTabId = tabId;
        RebuildPlaylistTabs();

        // Check if this is an embedded Web Browser tab
        int webIdx = _webBrowserTabs.FindIndex(w => string.Equals(w.Id, tabId, StringComparison.OrdinalIgnoreCase));
        if (webIdx >= 0)
        {
            QueueDataGrid.Visibility = Visibility.Collapsed;
            if (PlaylistActionToolbar != null) PlaylistActionToolbar.Visibility = Visibility.Collapsed;
            PlaylistWebBrowserPanel.Visibility = Visibility.Visible;
            var webTab = _webBrowserTabs[webIdx];
            WebBrowserUrlBox.Text = webTab.Url;
            NavigateStudioWebBrowser(webTab.Url);
            return;
        }

        // Standard playlist / on-air queue view
        PlaylistWebBrowserPanel.Visibility = Visibility.Collapsed;
        QueueDataGrid.Visibility = Visibility.Visible;
        if (PlaylistActionToolbar != null) PlaylistActionToolbar.Visibility = Visibility.Visible;

        if (tabId == "__ON_AIR__")
        {
            _liveQueueCache = await _client.GetQueueAsync();
            QueueDataGrid.ItemsSource = _liveQueueCache;
            QueueCountBadgeText.Text = $"{_liveQueueCache.Count} ITEM{(_liveQueueCache.Count == 1 ? "" : "S")}";
            return;
        }

        var pl = _studioPlaylists.FirstOrDefault(p => p.Id == tabId);
        if (pl == null)
        {
            await SelectPlaylistTabAsync("__ON_AIR__");
            return;
        }

        bool isNonPlayable = _playlistNonPlayable.TryGetValue(tabId, out bool np) && np;
        var previewRows = pl.Items.OrderBy(i => i.Position).Select((item, idx) => new QueueItemDto
        {
            Id = item.Id,
            Position = idx + 1,
            MediaId = item.MediaId,
            Title = item.Title,
            Artist = item.Artist,
            CategoryName = item.CategoryName,
            DurationMs = item.DurationMs,
            CrossfadeMs = item.CrossfadeMs,
            AddedBy = isNonPlayable ? "NON-PLAYABLE" : pl.Name
        }).ToList();

        QueueDataGrid.ItemsSource = previewRows;
        QueueCountBadgeText.Text = $"{previewRows.Count} ITEM{(previewRows.Count == 1 ? "" : "S")}";
    }

    private void ScrollPlaylistTabsLeft_Click(object sender, RoutedEventArgs e) =>
        PlaylistTabsScrollViewer?.ScrollToHorizontalOffset(Math.Max(0, PlaylistTabsScrollViewer.HorizontalOffset - 120));

    private void ScrollPlaylistTabsRight_Click(object sender, RoutedEventArgs e) =>
        PlaylistTabsScrollViewer?.ScrollToHorizontalOffset(PlaylistTabsScrollViewer.HorizontalOffset + 120);

    private void ScrollCartTabsLeft_Click(object sender, RoutedEventArgs e) =>
        CartBankTabsScrollViewer?.ScrollToHorizontalOffset(Math.Max(0, CartBankTabsScrollViewer.HorizontalOffset - 100));

    private void ScrollCartTabsRight_Click(object sender, RoutedEventArgs e) =>
        CartBankTabsScrollViewer?.ScrollToHorizontalOffset(CartBankTabsScrollViewer.HorizontalOffset + 100);

    private void AddPlaylistTab_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button btn) return;

        var menu = new ContextMenu
        {
            PlacementTarget = btn,
            Placement = System.Windows.Controls.Primitives.PlacementMode.Bottom
        };

        // 1. Playlist
        var addPlaylistItem = new MenuItem { Header = "Playlist" };
        addPlaylistItem.Click += async (_, _) =>
        {
            int nextNum = _studioPlaylists.Count + 1;
            string? name = PromptTextDialog("New Playlist", "Enter name for the new playlist tab:", $"PL{nextNum}");
            if (string.IsNullOrWhiteSpace(name)) return;

            var newPl = new PlaylistDto
            {
                Id = $"PL-{Guid.NewGuid().ToString("N")[..8].ToUpperInvariant()}",
                Name = name.Trim(),
                Description = "Created from On-Air Studio Playlist tab bar",
                Items = new List<PlaylistItemDto>()
            };
            await _client.SavePlaylistAsync(newPl);
            _studioPlaylists = await _client.GetPlaylistsAsync();
            PlaylistsListBox.ItemsSource = _studioPlaylists;
            await SelectPlaylistTabAsync(newPl.Id);
            FooterStatusText.Text = $"Created new playlist tab '{newPl.Name}'.";
        };
        menu.Items.Add(addPlaylistItem);

        // 2. Cart wall
        var addCartWallItem = new MenuItem { Header = "Cart wall" };
        addCartWallItem.Click += (_, _) =>
        {
            RightTabCartsBtn_Click(RightTabCartsBtn, new RoutedEventArgs());
            AddCartBank_Click(AddCartBankBtn, new RoutedEventArgs());
        };
        menu.Items.Add(addCartWallItem);

        menu.Items.Add(new Separator());

        // 3. Web browser
        var addWebItem = new MenuItem { Header = "Web browser" };
        addWebItem.Click += async (_, _) =>
        {
            int webNum = _webBrowserTabs.Count + 1;
            string? url = PromptTextDialog("Open Web Browser Tab", "Enter URL to open inside Krystal Playout:", "https://www.google.com");
            if (string.IsNullOrWhiteSpace(url)) return;
            string normalizedUrl = url.Trim();
            if (!normalizedUrl.StartsWith("http://", StringComparison.OrdinalIgnoreCase) &&
                !normalizedUrl.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
            {
                normalizedUrl = "https://" + normalizedUrl;
            }
            string id = $"WEB-{Guid.NewGuid().ToString("N")[..6].ToUpperInvariant()}";
            _webBrowserTabs.Add((id, $"WEB{webNum}", normalizedUrl));
            await SelectPlaylistTabAsync(id);
            FooterStatusText.Text = $"Opened embedded Web Browser tab 'WEB{webNum}' ({normalizedUrl}).";
        };
        menu.Items.Add(addWebItem);

        btn.ContextMenu = menu;
        menu.IsOpen = true;
    }

    private void NavigateStudioWebBrowser(string url)
    {
        try
        {
            string normalized = url.Trim();
            if (!normalized.StartsWith("http://", StringComparison.OrdinalIgnoreCase) &&
                !normalized.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
            {
                normalized = "https://" + normalized;
            }
            WebBrowserUrlBox.Text = normalized;

            // Suppress legacy IE script-error popups inside WPF WebBrowser
            try
            {
                var axIWebBrowser2 = typeof(WebBrowser).GetField("_axIWebBrowser2", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)?.GetValue(StudioWebBrowser);
                axIWebBrowser2?.GetType().InvokeMember("Silent", System.Reflection.BindingFlags.SetProperty, null, axIWebBrowser2, new object[] { true });
            }
            catch { }

            StudioWebBrowser.Navigate(normalized);

            int idx = _webBrowserTabs.FindIndex(w => string.Equals(w.Id, _activePlaylistTabId, StringComparison.OrdinalIgnoreCase));
            if (idx >= 0) _webBrowserTabs[idx] = (_webBrowserTabs[idx].Id, _webBrowserTabs[idx].Title, normalized);
        }
        catch (Exception ex)
        {
            FooterStatusText.Text = $"Browser navigation error: {ex.Message}";
        }
    }

    private void StudioWebBrowser_Navigated(object sender, System.Windows.Navigation.NavigationEventArgs e)
    {
        try
        {
            var axIWebBrowser2 = typeof(WebBrowser).GetField("_axIWebBrowser2", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)?.GetValue(StudioWebBrowser);
            axIWebBrowser2?.GetType().InvokeMember("Silent", System.Reflection.BindingFlags.SetProperty, null, axIWebBrowser2, new object[] { true });
        }
        catch { }
        if (e.Uri != null)
        {
            WebBrowserUrlBox.Text = e.Uri.AbsoluteUri;
        }
    }

    private void WebBrowserGo_Click(object sender, RoutedEventArgs e) => NavigateStudioWebBrowser(WebBrowserUrlBox.Text);
    private void WebBrowserUrlBox_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter) { NavigateStudioWebBrowser(WebBrowserUrlBox.Text); e.Handled = true; }
    }
    private void WebBrowserBack_Click(object sender, RoutedEventArgs e) { if (StudioWebBrowser.CanGoBack) StudioWebBrowser.GoBack(); }
    private void WebBrowserForward_Click(object sender, RoutedEventArgs e) { if (StudioWebBrowser.CanGoForward) StudioWebBrowser.GoForward(); }
    private void WebBrowserRefresh_Click(object sender, RoutedEventArgs e) { try { StudioWebBrowser.Refresh(); } catch { } }
    private void WebBrowserOpenExternal_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            string url = WebBrowserUrlBox.Text.Trim();
            if (!string.IsNullOrWhiteSpace(url))
                Process.Start(new ProcessStartInfo(url) { UseShellExecute = true });
        }
        catch { }
    }

    private void ShowPlaylistTabContextMenu(Button tabBtn, string tabId, string currentName, PlaylistDto? savedPlaylist, MouseButtonEventArgs e, bool isWebTab = false)
    {
        e.Handled = true;
        bool isOnAirTab = tabId == "__ON_AIR__";
        bool isNonPlayable = _playlistNonPlayable.TryGetValue(tabId, out bool np) && np;
        bool isQueueMode = _playlistQueueModes.TryGetValue(tabId, out bool qm) ? qm : isOnAirTab;

        var menu = new ContextMenu();

        // 1. Rename...
        var renameItem = new MenuItem { Header = "Rename..." };
        renameItem.Click += async (_, _) =>
        {
            string? entered = PromptTextDialog("Rename Tab", "Enter new tab name:", currentName);
            if (string.IsNullOrWhiteSpace(entered)) return;
            if (isWebTab)
            {
                int wIdx = _webBrowserTabs.FindIndex(w => string.Equals(w.Id, tabId, StringComparison.OrdinalIgnoreCase));
                if (wIdx >= 0) _webBrowserTabs[wIdx] = (_webBrowserTabs[wIdx].Id, entered.Trim(), _webBrowserTabs[wIdx].Url);
            }
            else if (isOnAirTab)
            {
                _onAirTabName = entered.Trim();
                await _client.SaveSystemSettingsAsync(new Dictionary<string, string> { ["PlaylistOnAirTabName"] = _onAirTabName });
            }
            else if (savedPlaylist != null)
            {
                await _client.SavePlaylistAsync(savedPlaylist with { Name = entered.Trim() });
                _studioPlaylists = await _client.GetPlaylistsAsync();
                PlaylistsListBox.ItemsSource = _studioPlaylists;
            }
            RebuildPlaylistTabs();
            FooterStatusText.Text = $"Renamed tab to '{entered.Trim()}'.";
        };
        menu.Items.Add(renameItem);

        // 2. Delete
        var deleteItem = new MenuItem { Header = "Delete" };
        deleteItem.Click += async (_, _) =>
        {
            if (isWebTab)
            {
                _webBrowserTabs.RemoveAll(w => string.Equals(w.Id, tabId, StringComparison.OrdinalIgnoreCase));
                await SelectPlaylistTabAsync("__ON_AIR__");
                FooterStatusText.Text = $"Closed web tab '{currentName}'.";
            }
            else if (isOnAirTab)
            {
                var confirmClear = MessageBox.Show("Clear all queued items from the active On-Air playlist?", "Clear Active Queue", MessageBoxButton.YesNo, MessageBoxImage.Warning);
                if (confirmClear != MessageBoxResult.Yes) return;
                foreach (var q in _liveQueueCache.Where(x => !x.IsCurrentPlaying && !x.IsRtmsLocked).ToList())
                    await _client.RemoveQueueItemAsync(q.Id);
                UpdateQueueGrid(await _client.GetQueueAsync());
                FooterStatusText.Text = "Cleared unlocked items from the On-Air playlist.";
            }
            else if (savedPlaylist != null)
            {
                var confirm = MessageBox.Show($"Delete playlist '{savedPlaylist.Name}'?", "Delete Playlist", MessageBoxButton.YesNo, MessageBoxImage.Warning);
                if (confirm != MessageBoxResult.Yes) return;
                await _client.DeletePlaylistAsync(savedPlaylist.Id);
                _studioPlaylists = await _client.GetPlaylistsAsync();
                PlaylistsListBox.ItemsSource = _studioPlaylists;
                await SelectPlaylistTabAsync("__ON_AIR__");
                FooterStatusText.Text = $"Deleted playlist '{savedPlaylist.Name}'.";
            }
        };
        menu.Items.Add(deleteItem);

        // 3. Color submenu
        var colorMenu = new MenuItem { Header = "Color" };
        var pickColorItem = new MenuItem { Header = "Choose Tab Color..." };
        pickColorItem.Click += async (_, _) =>
        {
            string curHex = _playlistTabColors.TryGetValue(tabId, out var h) ? h : "#1E88E5";
            string? picked = ShowColorPicker(curHex);
            if (!string.IsNullOrEmpty(picked))
            {
                _playlistTabColors[tabId] = picked;
                await _client.SaveSystemSettingsAsync(new Dictionary<string, string> { [$"PlaylistTabColor_{tabId}"] = picked });
                RebuildPlaylistTabs();
                FooterStatusText.Text = $"Updated playlist '{currentName}' tab color to {picked}.";
            }
        };
        colorMenu.Items.Add(pickColorItem);

        var resetColorItem = new MenuItem { Header = "Reset Color to Default" };
        resetColorItem.Click += async (_, _) =>
        {
            _playlistTabColors.Remove(tabId);
            await _client.SaveSystemSettingsAsync(new Dictionary<string, string> { [$"PlaylistTabColor_{tabId}"] = "" });
            RebuildPlaylistTabs();
        };
        colorMenu.Items.Add(resetColorItem);
        menu.Items.Add(colorMenu);

        menu.Items.Add(new Separator());

        // 4. Queue mode (Delete played tracks from the playlist)
        var queueModeItem = new MenuItem
        {
            Header = "Queue mode (Delete played tracks from the playlist)",
            IsCheckable = true,
            IsChecked = isQueueMode
        };
        queueModeItem.Click += async (_, _) =>
        {
            bool nextVal = !isQueueMode;
            _playlistQueueModes[tabId] = nextVal;
            await _client.SaveSystemSettingsAsync(new Dictionary<string, string> { [$"PlaylistQueueMode_{tabId}"] = nextVal.ToString().ToLowerInvariant() });
            FooterStatusText.Text = nextVal
                ? $"Queue mode enabled on '{currentName}' (played tracks are removed after air)."
                : $"Queue mode disabled on '{currentName}'.";
        };
        menu.Items.Add(queueModeItem);

        menu.Items.Add(new Separator());

        // 5. Non-playable playlist
        var nonPlayableItem = new MenuItem
        {
            Header = "Non-playable playlist",
            IsCheckable = true,
            IsChecked = isNonPlayable,
            IsEnabled = !isOnAirTab
        };
        nonPlayableItem.Click += async (_, _) =>
        {
            bool nextVal = !isNonPlayable;
            _playlistNonPlayable[tabId] = nextVal;
            await _client.SaveSystemSettingsAsync(new Dictionary<string, string> { [$"PlaylistNonPlayable_{tabId}"] = nextVal.ToString().ToLowerInvariant() });
            RebuildPlaylistTabs();
            if (_activePlaylistTabId == tabId) await SelectPlaylistTabAsync(tabId);
            FooterStatusText.Text = nextVal
                ? $"Marked '{currentName}' as a Non-playable prep playlist."
                : $"'{currentName}' is now playable.";
        };
        menu.Items.Add(nonPlayableItem);

        // 6. Set Active playlist
        var setActiveItem = new MenuItem
        {
            Header = "Set Active playlist",
            IsEnabled = !isOnAirTab && !isNonPlayable && savedPlaylist != null
        };
        setActiveItem.Click += async (_, _) =>
        {
            if (savedPlaylist == null) return;
            await _client.LoadPlaylistToQueueAsync(savedPlaylist.Id, replace: true);
            await SelectPlaylistTabAsync("__ON_AIR__");
            FooterStatusText.Text = $"Set '{savedPlaylist.Name}' as the Active On-Air Broadcast Playlist.";
        };
        menu.Items.Add(setActiveItem);

        tabBtn.ContextMenu = menu;
        menu.IsOpen = true;
    }

    private async void PlayQueueRowCard_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button btn || btn.Tag is not QueueItemDto item) return;

        // 1. Global Preview Mode: audition on isolated PFL/Cue bus without interrupting On-Air
        if (_globalPreviewMode)
        {
            if (string.IsNullOrWhiteSpace(item.MediaId)) return;
            PflCueDeckPanel.Visibility = Visibility.Visible;
            UpdatePflToggleLabel();
            await TogglePrelistenMediaAsync(item.MediaId, item.CustomStartMs > 0 ? item.CustomStartMs : null);
            FooterStatusText.Text = $"🎧 Previewing '{item.Title}' on isolated PFL/Cue output.";
            return;
        }

        // 2. Global Delete Mode: remove scheduled instance from Stack (preserves Library asset & playback logs; recoverable via Undelete)
        if (_globalDeleteMode)
        {
            if (item.IsRtmsLocked)
            {
                MessageBox.Show("This scheduled commercial spot is locked by Krystal RTMS and cannot be deleted from the Stack.", "RTMS Protected Event", MessageBoxButton.OK, MessageBoxImage.Warning);
                return;
            }
            await _client.RemoveQueueItemAsync(item.Id);
            UpdateQueueGrid(await _client.GetQueueAsync());
            FooterStatusText.Text = $"🗑 Removed '{item.Title}' from Stack (Library asset preserved; recoverable via Playlist Undelete).";
            return;
        }

        // 3. Click-to-Move Mode: move selected source event to this destination position
        if (_stackMoveSourceItem != null)
        {
            if (_stackMoveSourceItem.Id == item.Id)
            {
                CancelStackMoveMode();
                return;
            }
            int targetIdx = _liveQueueCache.FindIndex(q => q.Id == item.Id);
            if (targetIdx >= 0)
            {
                var (ok, msg) = await _client.MoveQueueItemsAsync(new List<string> { _stackMoveSourceItem.Id }, targetIdx);
                FooterStatusText.Text = ok ? $"✔ {msg}" : $"⚠ {msg}";
                if (ok) UpdateQueueGrid(await _client.GetQueueAsync());
            }
            CancelStackMoveMode();
            return;
        }

        // 4. Standard Play Trigger
        if (item.IsMissing)
        {
            MessageBox.Show($"Cannot play '{item.Title}': media file is missing or unavailable on disk.", "Missing Media", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        if (!item.IsCurrentPlaying)
        {
            await _client.PlayQueueItemNowAsync(item.Id);
        }
    }

    private async void CueQueueRowCard_Click(object sender, RoutedEventArgs e)
    {
        e.Handled = true;
        if (sender is not Button btn || btn.Tag is not QueueItemDto item || string.IsNullOrWhiteSpace(item.MediaId))
            return;

        await TogglePrelistenMediaAsync(item.MediaId, item.CustomStartMs > 0 ? item.CustomStartMs : null);
    }

    private async void RemoveQueueRowCard_Click(object sender, RoutedEventArgs e)
    {
        e.Handled = true;
        if (sender is not Button btn || btn.Tag is not QueueItemDto item)
            return;

        if (_activePlaylistTabId != "__ON_AIR__")
        {
            var pl = _studioPlaylists.FirstOrDefault(p => string.Equals(p.Id, _activePlaylistTabId, StringComparison.OrdinalIgnoreCase));
            if (pl == null) return;
            pl.Items.RemoveAll(i => i.Id == item.Id);
            for (int i = 0; i < pl.Items.Count; i++)
                pl.Items[i] = pl.Items[i] with { Position = i + 1 };
            await _client.SavePlaylistAsync(pl);
            _studioPlaylists = await _client.GetPlaylistsAsync();
            PlaylistsListBox.ItemsSource = _studioPlaylists;
            await SelectPlaylistTabAsync(pl.Id);
            FooterStatusText.Text = $"Removed '{item.Title}' from playlist '{pl.Name}'.";
            return;
        }

        if (item.IsRtmsLocked)
        {
            MessageBox.Show("This commercial spot is locked by Krystal RTMS and cannot be removed.", "RTMS Protected Spot", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        await _client.RemoveQueueItemAsync(item.Id);
        UpdateQueueGrid(await _client.GetQueueAsync());
        FooterStatusText.Text = $"Removed '{item.Title}' from Broadcast Playlist.";
    }

    private void OnTelemetryReceived(PlaybackTelemetryDto telemetry)
    {
        Dispatcher.InvokeAsync(() => UpdateTelemetryUi(telemetry));
    }

    private void OnQueueReceived(List<QueueItemDto> queue)
    {
        Dispatcher.InvokeAsync(() =>
        {
            UpdateQueueGrid(queue);
            StudioVoiceTrackerWidget?.OnLiveQueueUpdated(queue);
        });
    }

    private void OnPlaybackLogged(PlaybackLogDto log)
    {
        Dispatcher.InvokeAsync(async () =>
        {
            try
            {
                PlaybackLogsDataGrid.ItemsSource = await _client.GetPlaybackLogsAsync(200);
            _activityLogsCache = await _client.GetActivityLogsAsync(400);
            ApplyActivityLogFilter();
            }
            catch { }
        });
    }

    private void OnDomainStateChanged(DomainStateChangedDto change)
    {
        Dispatcher.InvokeAsync(async () =>
        {
            try
            {
                switch (change.Domain.ToLowerInvariant())
                {
                    case "media":
                        await AdvancedLibraryWidget.RefreshAsync();
                        await RefreshStudioQuickSearchAsync();
                        break;
                    case "cartwall":
                        await StudioCartwallWidget.RefreshAsync();
                        break;
                    case "playlists":
                    case "voicetracks":
                        await AdvancedPlaylistWidget.RefreshAsync();
                        break;
                    case "schedules":
                        await RefreshRtmsAdsViewAsync();
                        break;
                    case "reconnect":
                        await RefreshAllTabsAsync();
                        await AdvancedPlaylistWidget.RefreshAsync();
                        await AdvancedLibraryWidget.RefreshAsync();
                        await StudioCartwallWidget.RefreshAsync();
                        FooterStatusText.Text = "✔ Reconnected to KrystalPlayoutService — full studio state synchronized.";
                        break;
                }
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
        AdvancedPlaylistWidget?.OnLiveTelemetryUpdated(t);
        StudioCartwallWidget?.OnLiveTelemetryUpdated(t);
        StudioAudioEditorWidget?.OnLiveTelemetryUpdated(t);

        // 1. REAL ON-AIR STATE INDICATOR (Strictly reflects actual audio transmission, never merely app-open state!)
        bool hasActiveCarts = t.ActiveCarts is { Count: > 0 };
        bool isMainDeckPlaying = t.Status is PlaybackStatus.Playing or PlaybackStatus.Crossfading;
        bool isActivelyOnAir = isMainDeckPlaying || t.IsLiveInputActive || hasActiveCarts;
        if (isActivelyOnAir)
        {
            OnAirBadgeBorder.Background = new SolidColorBrush(Color.FromRgb(211, 47, 47));
            OnAirBadgeBorder.BorderBrush = new SolidColorBrush(Color.FromRgb(255, 82, 82));
            OnAirStatusDot.Fill = new SolidColorBrush(Colors.White);
            OnAirBadgeText.Text = t.IsLiveInputActive
                ? "ON AIR • LIVE MIC"
                : (!isMainDeckPlaying && hasActiveCarts ? "ON AIR • CARTWALL" : "ON AIR");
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
            ModeBadgeText.Text = "AUTOMATIC";
            ToggleModeButton.Content = "⇄ MANUAL";
        }
        else
        {
            ModeBadgeBorder.Background = new SolidColorBrush(Color.FromRgb(255, 179, 0));
            ModeBadgeText.Text = "MANUAL";
            ToggleModeButton.Content = "⇄ AUTOMATIC";
        }

        // 3. Microphone / Live Input State
        LiveInputButton.Content = t.IsLiveInputActive ? "🎙 MIC INPUT: ON AIR" : "🎙 MIC INPUT: OFF";
        LiveInputButton.Background = new SolidColorBrush(t.IsLiveInputActive ? Color.FromRgb(211, 47, 47) : Color.FromRgb(30, 41, 59));

        // 4. Now Playing Deck (also reflects active Cartwall audio when main deck is in Standby)
        if (t.NowPlaying != null)
        {
            PlaybackStateText.Text = t.Status.ToString().ToUpperInvariant();
            NowPlayingTitleText.Text = t.NowPlaying.Title;
            NowPlayingArtistText.Text = t.NowPlaying.Artist;
            NowPlayingCategoryText.Text = $"Category: {t.NowPlaying.CategoryName}";
            NowPlayingSourceText.Text = $"Source: {t.NowPlaying.AddedBy}";

            NowPlayingProgressBar.Value = Math.Clamp(t.ProgressPercent, 0, 100);
            ElapsedTimeText.Text = TimeSpan.FromMilliseconds(Math.Max(0, t.ElapsedMs)).ToString(@"mm\:ss\.f");
            TotalDurationText.Text = TimeSpan.FromMilliseconds(Math.Max(0, t.TotalDurationMs)).ToString(@"mm\:ss");
            RemainingTimeText.Text = "-" + TimeSpan.FromMilliseconds(Math.Max(0, t.RemainingMs)).ToString(@"mm\:ss\.f");
        }
        else if (hasActiveCarts)
        {
            var primaryCart = t.ActiveCarts[0];
            string keyPrefix = string.IsNullOrWhiteSpace(primaryCart.ShortcutKey) ? "" : $"[{primaryCart.ShortcutKey}] ";
            double cartProgress = primaryCart.TotalDurationMs > 0
                ? Math.Clamp(100.0 * primaryCart.ElapsedMs / primaryCart.TotalDurationMs, 0.0, 100.0)
                : 0.0;

            PlaybackStateText.Text = t.ActiveCarts.Count > 1 ? $"CARTWALL ({t.ActiveCarts.Count} PLAYING)" : "CARTWALL PLAYING";
            NowPlayingTitleText.Text = $"{keyPrefix}{(string.IsNullOrWhiteSpace(primaryCart.Label) ? "Cartwall Audio" : primaryCart.Label)}";
            NowPlayingArtistText.Text = $"Cartwall • {primaryCart.OutputRoute}";
            NowPlayingCategoryText.Text = "Category: Cartwall";
            NowPlayingSourceText.Text = "Source: Instant Cartwall";

            NowPlayingProgressBar.Value = cartProgress;
            ElapsedTimeText.Text = TimeSpan.FromMilliseconds(Math.Max(0, primaryCart.ElapsedMs)).ToString(@"mm\:ss\.f");
            TotalDurationText.Text = TimeSpan.FromMilliseconds(Math.Max(0, primaryCart.TotalDurationMs)).ToString(@"mm\:ss");
            RemainingTimeText.Text = "-" + TimeSpan.FromMilliseconds(Math.Max(0, primaryCart.RemainingMs)).ToString(@"mm\:ss\.f");
        }
        else
        {
            PlaybackStateText.Text = t.Status.ToString().ToUpperInvariant();
            NowPlayingTitleText.Text = "Standby — Ready for Playout";
            NowPlayingArtistText.Text = StationIdentityText.Text;
            NowPlayingCategoryText.Text = "Category: --";
            NowPlayingSourceText.Text = "Source: --";

            NowPlayingProgressBar.Value = 0;
            ElapsedTimeText.Text = "00:00.0";
            TotalDurationText.Text = "00:00";
            RemainingTimeText.Text = "-00:00.0";
        }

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
        UpdateMetallicStackHeaderUi(t, isActivelyOnAir);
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
        StudioVoiceTrackerWidget?.OnLiveTelemetryUpdated(t);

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

    private bool _rightDockExpanded;

    // ================= NAVIGATION & COLLAPSIBLE PANEL HANDLERS =================
    private void NavRadio_Checked(object sender, RoutedEventArgs e)
    {
        if (ViewRightStudioDock == null) return;
        if (sender is not RadioButton rb || rb.Tag is not string tagStr || !int.TryParse(tagStr, out int viewIdx))
            return;

        // WideOrbit-style: Left On-Air Broadcast Stack stays permanently visible;
        // bottom navigation switches the Right Dynamic Widget Dock.
        // Clicking "On-Air" (0) loads the Stack (Left) and Broadcast Playlist (Right) side by side.
        ViewRightStudioDock.Visibility = viewIdx == 8 ? Visibility.Visible : Visibility.Collapsed;
        ViewAudioLibrary.Visibility = viewIdx == 1 ? Visibility.Visible : Visibility.Collapsed;
        ViewPlaylistManager.Visibility = (viewIdx == 0 || viewIdx == 2) ? Visibility.Visible : Visibility.Collapsed;
        ViewScheduler.Visibility = viewIdx == 3 ? Visibility.Visible : Visibility.Collapsed;
        ViewRtmsAdvertising.Visibility = viewIdx == 4 ? Visibility.Visible : Visibility.Collapsed;
        ViewPlaybackLogs.Visibility = viewIdx == 5 ? Visibility.Visible : Visibility.Collapsed;
        ViewAudioDiagnostics.Visibility = viewIdx == 6 ? Visibility.Visible : Visibility.Collapsed;
        ViewSettings.Visibility = viewIdx == 7 ? Visibility.Visible : Visibility.Collapsed;
        if (StudioAudioEditorWidget != null)
            StudioAudioEditorWidget.Visibility = viewIdx == 9 ? Visibility.Visible : Visibility.Collapsed;
        if (StudioVoiceTrackerWidget != null)
            StudioVoiceTrackerWidget.Visibility = viewIdx == 10 ? Visibility.Visible : Visibility.Collapsed;

        if (viewIdx == 9 && _client != null)
        {
            _ = StudioAudioEditorWidget?.RefreshEnvironmentAsync();
        }

        if (viewIdx == 0)
        {
            // Ensure Stack (left) and Playlist (right) are side by side
            if (_rightDockExpanded)
            {
                _rightDockExpanded = false;
                LeftOnAirColumn.Width = new GridLength(46, GridUnitType.Star);
                LeftOnAirColumn.MinWidth = 440;
                SplitterColumn.Width = new GridLength(6);
                ToggleExpandRightDockLabel.Text = "Expand";
            }
            if (AdvancedPlaylistWidget != null) AdvancedPlaylistWidget.Visibility = Visibility.Visible;
            if (StationPlaylistEditorPanel != null) StationPlaylistEditorPanel.Visibility = Visibility.Collapsed;
            if (_client != null) _ = AdvancedPlaylistWidget?.RefreshAsync();
        }
        else if (viewIdx == 8)
        {
            RightPanelSearchLibrary.Visibility = Visibility.Collapsed;
            RightPanelInstantCarts.Visibility = Visibility.Visible;
            RightTabCartsBtn.Background = new SolidColorBrush(Color.FromRgb(30, 136, 229));
            RightTabCartsBtn.Foreground = Brushes.White;
            RightTabSearchBtn.Background = new SolidColorBrush(Color.FromRgb(22, 32, 48));
            RightTabSearchBtn.Foreground = new SolidColorBrush(Color.FromRgb(148, 163, 184));
            if (_client != null) _ = StudioCartwallWidget?.RefreshAsync();
        }
        else if (viewIdx == 1 && _client != null)
        {
            _ = AdvancedLibraryWidget?.RefreshAsync();
        }
        else if (viewIdx == 2 && _client != null)
        {
            _ = AdvancedPlaylistWidget?.RefreshAsync();
        }
        else if (viewIdx == 5 && _client != null)
        {
            _ = RefreshLogsInternalAsync();
        }
        else if ((viewIdx == 3 || viewIdx == 4) && _client != null)
        {
            _ = RefreshRtmsAdsViewAsync();
        }
    }

    private void OnLibrarySelectedAssetChanged(MediaItemDto? asset)
    {
        _selectedLibraryAsset = asset;
        AdvancedPlaylistWidget?.SetExternalSelectedAsset(asset);
        StudioCartwallWidget?.SetSelectedLibraryAsset(asset);
        if (StackInsertSelectedBtn != null)
        {
            StackInsertSelectedBtn.Visibility = asset != null ? Visibility.Visible : Visibility.Collapsed;
            if (asset != null)
                StackInsertSelectedBtn.ToolTip = $"Insert '{asset.Title}' into On-Air Stack at selected position";
        }
    }

    private async Task ExecuteCartwallWorkflowAsync(string workflowCode)
    {
        switch (workflowCode.ToUpperInvariant())
        {
            case "STOP_ALL_CARTS":
                await _client.StopAllCartsAsync();
                break;
            case "PLAY_TIME_ANNOUNCEMENT":
                await _client.TriggerTimeAnnouncementNowAsync();
                break;
            case "NEXT_PLAYLIST_TRACK":
                await _client.NextAsync(crossfade: false);
                break;
            case "FADE_NEXT_TRACK":
                await _client.NextAsync(crossfade: true);
                break;
        }
    }

    // ================= METALLIC STACK HEADER, BACK TIMER, RELOAD, MOVE, PREVIEW & DELETE MODES =================
    private void UpdateMetallicStackHeaderUi(PlaybackTelemetryDto t, bool isActivelyOnAir)
    {
        if (StackHeaderCountdownText == null) return;

        if (t.NowPlaying != null)
        {
            _lastActiveOrStoppedItem = t.NowPlaying;
            _currentIntroMs = t.NowPlaying.CustomStartMs > 0 ? 0 : _currentIntroMs;
        }

        // 1. Live Countdown + Paused Light-Blue State
        string remFormatted = "-" + TimeSpan.FromMilliseconds(Math.Max(0, t.RemainingMs)).ToString(@"mm\:ss\.f");
        StackHeaderCountdownText.Text = t.Status == PlaybackStatus.Paused ? $"{remFormatted} PAUSED" : remFormatted;
        StackHeaderCountdownText.Foreground = t.Status == PlaybackStatus.Paused
            ? new SolidColorBrush(Color.FromRgb(125, 211, 252)) // Light Blue when PAUSED
            : (isActivelyOnAir ? new SolidColorBrush(Color.FromRgb(74, 222, 128)) : new SolidColorBrush(Color.FromRgb(148, 163, 184)));

        // 2. Intro Countdown (only when actual IntroMs metadata exists and ElapsedMs < IntroMs)
        if (_stackShowIntroCountdown && isActivelyOnAir && t.NowPlaying != null && _currentIntroMs > 0 && t.ElapsedMs < _currentIntroMs)
        {
            long introRemMs = _currentIntroMs - t.ElapsedMs;
            StackIntroCountdownText.Text = $"(INTRO {TimeSpan.FromMilliseconds(introRemMs):mm\\:ss})";
            StackIntroCountdownText.Visibility = Visibility.Visible;
        }
        else
        {
            StackIntroCountdownText.Visibility = Visibility.Collapsed;
        }

        // 3. AUTOMATIC / MANUAL Mode Button + Final 10-Second / EOM Red Transition Warning
        bool isEndingSoon = isActivelyOnAir && t.TotalDurationMs > 0 && t.RemainingMs <= 10000;
        StackAutoManualBtn.Content = t.OperatingMode == OperatingMode.Automated ? "AUTOMATIC" : "MANUAL";
        if (isEndingSoon)
        {
            StackAutoManualBtn.Background = new SolidColorBrush(Color.FromRgb(220, 38, 38)); // Red EOM / Final 10s
            StackAutoManualBtn.BorderBrush = new SolidColorBrush(Color.FromRgb(248, 113, 113));
        }
        else if (t.OperatingMode == OperatingMode.Automated)
        {
            StackAutoManualBtn.Background = new SolidColorBrush(Color.FromRgb(20, 83, 45));
            StackAutoManualBtn.BorderBrush = new SolidColorBrush(Color.FromRgb(34, 197, 94));
        }
        else
        {
            StackAutoManualBtn.Background = new SolidColorBrush(Color.FromRgb(146, 64, 14));
            StackAutoManualBtn.BorderBrush = new SolidColorBrush(Color.FromRgb(245, 158, 11));
        }

        // 4. Stack Operational Status & Output Indicator
        string cat = t.NowPlaying?.CategoryName ?? "--";
        string mid = t.NowPlaying?.MediaNumber ?? "--";
        StackStatusLineText.Text = $"{t.Status.ToString().ToUpperInvariant()} • {cat} • {mid}";
        StackOutputRouteText.Text = $"OUT: {t.ActiveOutputDevice}";
        StackOutputRouteText.Visibility = _stackShowOutput ? Visibility.Visible : Visibility.Collapsed;

        // 5. Pause & Reload Button Visual States
        StackHeaderPauseBtn.Content = t.Status == PlaybackStatus.Paused ? "▶ Resume" : "⏸ Pause";
        StackHeaderPauseBtn.Background = new SolidColorBrush(t.Status == PlaybackStatus.Paused ? Color.FromRgb(2, 132, 199) : Color.FromRgb(22, 32, 48));

        bool canReload = t.Status == PlaybackStatus.Stopped && _lastActiveOrStoppedItem != null;
        StackHeaderReloadBtn.Background = new SolidColorBrush(canReload ? Color.FromRgb(30, 136, 229) : Color.FromRgb(22, 32, 48));
        StackHeaderReloadBtn.Foreground = Brushes.White;

        // 6. Back Timer Calculation (against next top-of-hour timing target using real remaining + queued durations)
        if (!_stackShowBackTimer)
        {
            StackBackTimerText.Visibility = Visibility.Collapsed;
        }
        else
        {
            StackBackTimerText.Visibility = Visibility.Visible;
            var now = DateTime.Now;
            var nextHour = new DateTime(now.Year, now.Month, now.Day, now.Hour, 0, 0).AddHours(1);
            long msUntilHour = (long)(nextHour - now).TotalMilliseconds;
            long plannedMs = Math.Max(0, t.RemainingMs) + _liveQueueCache.Where(q => !q.IsCurrentPlaying).Sum(q => Math.Max(0, q.DurationMs));
            if (plannedMs == 0)
            {
                StackBackTimerText.Text = "BT: --:--";
                StackBackTimerText.Foreground = new SolidColorBrush(Color.FromRgb(100, 116, 139));
            }
            else
            {
                long deltaMs = plannedMs - msUntilHour; // negative = underscheduled, positive = overscheduled
                string sign = deltaMs > 0 ? "+" : (deltaMs < 0 ? "-" : "");
                var ts = TimeSpan.FromMilliseconds(Math.Abs(deltaMs));
                StackBackTimerText.Text = $"BT {sign}{ts:hh\\:mm\\:ss}";
                StackBackTimerText.Foreground = deltaMs < 0
                    ? new SolidColorBrush(Color.FromRgb(251, 191, 36))
                    : (deltaMs > 0 ? new SolidColorBrush(Color.FromRgb(96, 165, 250)) : new SolidColorBrush(Color.FromRgb(74, 222, 128)));
            }
        }
    }

    private async void StackAutoManualBtn_Click(object sender, RoutedEventArgs e)
    {
        var nextMode = _currentMode == OperatingMode.Automated ? OperatingMode.LiveAssist : OperatingMode.Automated;
        await _client.SetModeAsync(nextMode, "STUDIO_OP");
        FooterStatusText.Text = $"Switched Stack mode to {(nextMode == OperatingMode.Automated ? "AUTOMATIC" : "MANUAL")} (active playback preserved).";
    }

    private async void StackHeaderReloadBtn_Click(object sender, RoutedEventArgs e)
    {
        if (_lastActiveOrStoppedItem == null || string.IsNullOrWhiteSpace(_lastActiveOrStoppedItem.MediaId))
        {
            FooterStatusText.Text = "No stopped event available to reload.";
            return;
        }
        var (ok, msg) = await _client.InsertMediaAtPositionAsync(_lastActiveOrStoppedItem.MediaId, 0, PlaybackSourceType.LiveAssistManual, addedBy: "STACK_RELOAD");
        if (ok)
        {
            var q = await _client.GetQueueAsync();
            if (q.Count > 0) await _client.PlayQueueItemNowAsync(q[0].Id);
            UpdateQueueGrid(await _client.GetQueueAsync());
            FooterStatusText.Text = $"↺ Reloaded and restarted '{_lastActiveOrStoppedItem.Title}' from the beginning.";
        }
        else
        {
            FooterStatusText.Text = $"⚠ Reload failed: {msg}";
        }
    }

    private void StackMoveModeBtn_Click(object sender, RoutedEventArgs e)
    {
        if (QueueDataGrid.SelectedItem is not QueueItemDto selected)
        {
            FooterStatusText.Text = "Select an upcoming Stack event first, then click '↕ Move' and click the destination event.";
            return;
        }
        if (selected.IsRtmsLocked)
        {
            MessageBox.Show("This scheduled commercial event is protected by Krystal RTMS and cannot be moved.", "Protected Event", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }
        _globalPreviewMode = false;
        _globalDeleteMode = false;
        UpdateGlobalModeVisuals();

        _stackMoveSourceItem = selected;
        StackModeBanner.Background = new SolidColorBrush(Color.FromRgb(30, 58, 95));
        StackModeBanner.BorderBrush = new SolidColorBrush(Color.FromRgb(96, 165, 250));
        StackModeBannerText.Text = $"↕ MOVE MODE: Moving '{selected.Title}' — click the ▶ button on the destination row to place it there";
        StackModeBanner.Visibility = Visibility.Visible;
    }

    private void CancelStackMoveMode()
    {
        _stackMoveSourceItem = null;
        if (!_globalPreviewMode && !_globalDeleteMode)
            StackModeBanner.Visibility = Visibility.Collapsed;
    }

    private void CancelStackModeBtn_Click(object sender, RoutedEventArgs e)
    {
        _stackMoveSourceItem = null;
        if (_globalPreviewMode) GlobalPreviewModeBtn_Click(sender, e);
        if (_globalDeleteMode) GlobalDeleteModeBtn_Click(sender, e);
        StackModeBanner.Visibility = Visibility.Collapsed;
    }

    private async void GlobalPreviewModeBtn_Click(object sender, RoutedEventArgs e)
    {
        _globalPreviewMode = !_globalPreviewMode;
        if (_globalPreviewMode)
        {
            _globalDeleteMode = false;
            _stackMoveSourceItem = null;
            PflCueDeckPanel.Visibility = Visibility.Visible;
            UpdatePflToggleLabel();
        }
        else
        {
            try { await _client.StopPrelistenAsync(); } catch { }
            if (PreviewPanelLockCheck?.IsChecked != true)
            {
                PflCueDeckPanel.Visibility = Visibility.Collapsed;
                UpdatePflToggleLabel();
            }
        }
        UpdateGlobalModeVisuals();
    }

    private void GlobalDeleteModeBtn_Click(object sender, RoutedEventArgs e)
    {
        _globalDeleteMode = !_globalDeleteMode;
        if (_globalDeleteMode)
        {
            _globalPreviewMode = false;
            _stackMoveSourceItem = null;
        }
        UpdateGlobalModeVisuals();
    }

    private void UpdateGlobalModeVisuals()
    {
        if (GlobalPreviewModeBadge != null)
            GlobalPreviewModeBadge.BorderBrush = new SolidColorBrush(_globalPreviewMode ? Color.FromRgb(74, 222, 128) : Color.FromArgb(85, 255, 255, 255));
        if (GlobalPreviewModeLabel != null)
            GlobalPreviewModeLabel.Text = _globalPreviewMode ? "Preview ON" : "Preview";

        if (GlobalDeleteModeBadge != null)
            GlobalDeleteModeBadge.BorderBrush = new SolidColorBrush(_globalDeleteMode ? Color.FromRgb(248, 113, 113) : Color.FromArgb(85, 255, 255, 255));
        if (GlobalDeleteModeLabel != null)
            GlobalDeleteModeLabel.Text = _globalDeleteMode ? "Delete ON" : "Delete";

        if (_globalPreviewMode)
        {
            StackModeBanner.Background = new SolidColorBrush(Color.FromRgb(15, 61, 46));
            StackModeBanner.BorderBrush = new SolidColorBrush(Color.FromRgb(34, 197, 94));
            StackModeBannerText.Text = "🎧 PREVIEW MODE ACTIVE — Click any Stack event to audition on isolated PFL/Cue output (On-Air untouched)";
            StackModeBanner.Visibility = Visibility.Visible;
        }
        else if (_globalDeleteMode)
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

    private async void PrelistenLast10Sec_Click(object sender, RoutedEventArgs e)
    {
        if (_lastPrelistenStatus.TotalDurationMs <= 0) return;
        long targetMs = Math.Max(0, _lastPrelistenStatus.TotalDurationMs - 10000);
        await _client.SeekPrelistenAsync(targetMs);
        FooterStatusText.Text = "🎧 Previewing final 10 seconds on PFL/Cue bus.";
    }

    private async void StackConfigBtn_Click(object sender, RoutedEventArgs e)
    {
        var win = new Window
        {
            Title = "Broadcast Stack Configuration",
            Width = 400,
            Height = 300,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            Owner = this,
            ResizeMode = ResizeMode.NoResize,
            Background = new SolidColorBrush(Color.FromRgb(14, 21, 34)),
            Foreground = Brushes.White
        };
        var sp = new StackPanel { Margin = new Thickness(16) };
        sp.Children.Add(new TextBlock { Text = "Stack Header & Event Display Preferences", FontWeight = FontWeights.Bold, Foreground = new SolidColorBrush(Color.FromRgb(96, 165, 250)), Margin = new Thickness(0, 0, 0, 10) });

        var chkBackTimer = new CheckBox { Content = "Show Back Timer in Stack Header", IsChecked = _stackShowBackTimer, Foreground = Brushes.White, Margin = new Thickness(0, 4, 0, 4) };
        var chkDate = new CheckBox { Content = "Show Loaded Playlist Date & Day of Week", IsChecked = _stackShowDate, Foreground = Brushes.White, Margin = new Thickness(0, 4, 0, 4) };
        var chkOut = new CheckBox { Content = "Show Active Output Device Indicator", IsChecked = _stackShowOutput, Foreground = Brushes.White, Margin = new Thickness(0, 4, 0, 4) };
        var chkIntro = new CheckBox { Content = "Show Intro / Vocal Post Countdown", IsChecked = _stackShowIntroCountdown, Foreground = Brushes.White, Margin = new Thickness(0, 4, 0, 10) };

        sp.Children.Add(chkBackTimer);
        sp.Children.Add(chkDate);
        sp.Children.Add(chkOut);
        sp.Children.Add(chkIntro);

        sp.Children.Add(new TextBlock { Text = "Event Info Field Order (comma-separated):", Foreground = Brushes.LightGray, FontSize = 11 });
        var orderBox = new TextBox { Text = _stackEventFieldOrder, Background = new SolidColorBrush(Color.FromRgb(8, 12, 18)), Foreground = Brushes.White, Padding = new Thickness(6, 4, 6, 4), Margin = new Thickness(0, 3, 0, 12) };
        sp.Children.Add(orderBox);

        var btns = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right };
        var save = new Button { Content = "Save", Padding = new Thickness(14, 5, 14, 5), Margin = new Thickness(0, 0, 8, 0), Background = new SolidColorBrush(Color.FromRgb(30, 136, 229)), Foreground = Brushes.White };
        var cancel = new Button { Content = "Cancel", Padding = new Thickness(12, 5, 12, 5), IsCancel = true, Background = new SolidColorBrush(Color.FromRgb(30, 41, 59)), Foreground = Brushes.White };
        save.Click += (_, _) => { win.DialogResult = true; win.Close(); };
        btns.Children.Add(save);
        btns.Children.Add(cancel);
        sp.Children.Add(btns);
        win.Content = sp;

        if (win.ShowDialog() != true) return;
        _stackShowBackTimer = chkBackTimer.IsChecked == true;
        _stackShowDate = chkDate.IsChecked == true;
        _stackShowOutput = chkOut.IsChecked == true;
        _stackShowIntroCountdown = chkIntro.IsChecked == true;
        _stackEventFieldOrder = orderBox.Text.Trim();

        await _client.SaveSystemSettingsAsync(new Dictionary<string, string>
        {
            ["StackShowBackTimer"] = _stackShowBackTimer.ToString().ToLowerInvariant(),
            ["StackShowDate"] = _stackShowDate.ToString().ToLowerInvariant(),
            ["StackShowOutput"] = _stackShowOutput.ToString().ToLowerInvariant(),
            ["StackShowIntroCountdown"] = _stackShowIntroCountdown.ToString().ToLowerInvariant(),
            ["StackEventFieldOrder"] = _stackEventFieldOrder
        });
        FooterStatusText.Text = "✔ Saved Broadcast Stack configuration.";
    }

    private async void StackInsertSelectedBtn_Click(object sender, RoutedEventArgs e)
    {
        if (_selectedLibraryAsset == null) return;
        if (_selectedLibraryAsset.IsMissing || !File.Exists(_selectedLibraryAsset.FilePath))
        {
            MessageBox.Show("Cannot insert selected asset: file is missing or unavailable.", "Media Unavailable", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }
        int targetIdx = QueueDataGrid.SelectedIndex >= 0 ? QueueDataGrid.SelectedIndex : 0;
        var (ok, msg) = await _client.InsertMediaAtPositionAsync(_selectedLibraryAsset.Id, targetIdx, PlaybackSourceType.LiveAssistManual, addedBy: "LIBRARY_STACK");
        FooterStatusText.Text = ok ? $"✔ {msg}" : $"⚠ {msg}";
        if (ok) UpdateQueueGrid(await _client.GetQueueAsync());
    }

    private void CartEditModeToggleBtn_Click(object sender, RoutedEventArgs e)
    {
        _cartEditModeActive = !_cartEditModeActive;
        CartEditModeToggleBtn.Content = _cartEditModeActive ? "✎ Edit: ON" : "✎ Edit: OFF";
        CartEditModeToggleBtn.Background = new SolidColorBrush(_cartEditModeActive ? Color.FromRgb(217, 119, 6) : Color.FromRgb(22, 32, 48));
        CartEditModeToggleBtn.Foreground = _cartEditModeActive ? Brushes.White : new SolidColorBrush(Color.FromRgb(148, 163, 184));
        FooterStatusText.Text = _cartEditModeActive
            ? "Cartwall Edit Mode ON — click any tile to assign the selected Library asset."
            : "Cartwall Edit Mode OFF — clicking tiles triggers playback safely.";
    }

    private void LibraryViewWidgetBtn_Click(object sender, RoutedEventArgs e)
    {
        AdvancedLibraryWidget.Visibility = Visibility.Visible;
        LegacyMediaVaultPanel.Visibility = Visibility.Collapsed;
        LibraryViewWidgetBtn.Background = new SolidColorBrush(Color.FromRgb(30, 136, 229));
        LibraryViewWidgetBtn.Foreground = Brushes.White;
        LibraryViewTableBtn.Background = new SolidColorBrush(Color.FromRgb(22, 32, 48));
        LibraryViewTableBtn.Foreground = new SolidColorBrush(Color.FromRgb(148, 163, 184));
        _ = AdvancedLibraryWidget.RefreshAsync();
    }

    private void LibraryViewTableBtn_Click(object sender, RoutedEventArgs e)
    {
        AdvancedLibraryWidget.Visibility = Visibility.Collapsed;
        LegacyMediaVaultPanel.Visibility = Visibility.Visible;
        LibraryViewTableBtn.Background = new SolidColorBrush(Color.FromRgb(30, 136, 229));
        LibraryViewTableBtn.Foreground = Brushes.White;
        LibraryViewWidgetBtn.Background = new SolidColorBrush(Color.FromRgb(22, 32, 48));
        LibraryViewWidgetBtn.Foreground = new SolidColorBrush(Color.FromRgb(148, 163, 184));
    }

    private void PlaylistViewAdvancedBtn_Click(object sender, RoutedEventArgs e)
    {
        AdvancedPlaylistWidget.Visibility = Visibility.Visible;
        StationPlaylistEditorPanel.Visibility = Visibility.Collapsed;
        PlaylistViewAdvancedBtn.Background = new SolidColorBrush(Color.FromRgb(30, 136, 229));
        PlaylistViewAdvancedBtn.Foreground = Brushes.White;
        PlaylistViewStationBtn.Background = new SolidColorBrush(Color.FromRgb(22, 32, 48));
        PlaylistViewStationBtn.Foreground = new SolidColorBrush(Color.FromRgb(148, 163, 184));
        _ = AdvancedPlaylistWidget.RefreshAsync();
    }

    private void PlaylistViewStationBtn_Click(object sender, RoutedEventArgs e)
    {
        AdvancedPlaylistWidget.Visibility = Visibility.Collapsed;
        StationPlaylistEditorPanel.Visibility = Visibility.Visible;
        PlaylistViewStationBtn.Background = new SolidColorBrush(Color.FromRgb(30, 136, 229));
        PlaylistViewStationBtn.Foreground = Brushes.White;
        PlaylistViewAdvancedBtn.Background = new SolidColorBrush(Color.FromRgb(22, 32, 48));
        PlaylistViewAdvancedBtn.Foreground = new SolidColorBrush(Color.FromRgb(148, 163, 184));
    }

    private void ToggleExpandRightDock_Click(object sender, RoutedEventArgs e)
    {
        _rightDockExpanded = !_rightDockExpanded;
        if (_rightDockExpanded)
        {
            LeftOnAirColumn.MinWidth = 0;
            LeftOnAirColumn.Width = new GridLength(0);
            SplitterColumn.Width = new GridLength(0);
            ToggleExpandRightDockLabel.Text = "Split";
        }
        else
        {
            LeftOnAirColumn.MinWidth = 440;
            LeftOnAirColumn.Width = new GridLength(46, GridUnitType.Star);
            SplitterColumn.Width = new GridLength(6);
            ToggleExpandRightDockLabel.Text = "Expand";
        }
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

    // ================= RADIOBOSS-STYLE PLAYBACK MODE TOGGLES =================
    private async void RepeatTrackToggle_Click(object sender, RoutedEventArgs e)
    {
        bool enabled = RepeatTrackToggleBtn.IsChecked == true;
        await _client.SaveSystemSettingsAsync(new Dictionary<string, string> { ["RepeatTrackEnabled"] = enabled.ToString().ToLowerInvariant() });
        FooterStatusText.Text = enabled ? "Repeat track: Enabled" : "Repeat track: Disabled";
    }

    private async void StopAfterTrackToggle_Click(object sender, RoutedEventArgs e)
    {
        bool enabled = StopAfterTrackToggleBtn.IsChecked == true;
        await _client.SetModeAsync(enabled ? OperatingMode.LiveAssist : OperatingMode.Automated);
        FooterStatusText.Text = enabled
            ? "Stop after current track: Enabled (Manual)"
            : "Stop after current track: Disabled (Automatic)";
    }

    private async void ShufflePlaylistToggle_Click(object sender, RoutedEventArgs e)
    {
        bool enabled = ShufflePlaylistToggleBtn.IsChecked == true;
        await _client.SaveSystemSettingsAsync(new Dictionary<string, string> { ["ShuffleEnabled"] = enabled.ToString().ToLowerInvariant() });
        if (enabled && _activePlaylistTabId == "__ON_AIR__")
        {
            var unlocked = _liveQueueCache.Where(q => !q.IsCurrentPlaying && !q.IsRtmsLocked).ToList();
            if (unlocked.Count > 1)
            {
                var rng = Random.Shared;
                for (int i = unlocked.Count - 1; i > 0; i--)
                {
                    int targetIdx = rng.Next(0, i + 1);
                    await _client.ReorderQueueItemAsync(unlocked[i].Id, targetIdx);
                }
                UpdateQueueGrid(await _client.GetQueueAsync());
            }
        }
        FooterStatusText.Text = enabled ? "Shuffle: Enabled" : "Shuffle: Disabled";
    }

    private async void RepeatPlaylistToggle_Click(object sender, RoutedEventArgs e)
    {
        bool enabled = RepeatPlaylistToggleBtn.IsChecked == true;
        await _client.SaveSystemSettingsAsync(new Dictionary<string, string> { ["RepeatPlaylistEnabled"] = enabled.ToString().ToLowerInvariant() });
        FooterStatusText.Text = enabled ? "Repeat playlist: Enabled" : "Repeat playlist: Disabled";
    }

    private async void StopButton_Click(object sender, RoutedEventArgs e)
    {
        var confirm = MessageBox.Show(
            "Stop current on-air audio playback immediately?",
            "Confirm On-Air Stop",
            MessageBoxButton.YesNo,
            MessageBoxImage.Warning);
        if (confirm == MessageBoxResult.Yes)
        {
            await _client.StopAsync(fadeOutMs: 150);
            await _client.StopAllCartsAsync();
            var pfl = await _client.StopPrelistenAsync();
            if (pfl != null) UpdatePrelistenUi(pfl);
            var t = await _client.GetTelemetryAsync();
            if (t != null) UpdateTelemetryUi(t);
            UpdateQueueGrid(await _client.GetQueueAsync());
            await LoadCartBankAsync(_activeCartBank);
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

    private async void StackCtxMoveTop_Click(object sender, RoutedEventArgs e)
    {
        if (QueueDataGrid.SelectedItem is QueueItemDto item && !item.IsCurrentPlaying && !item.IsRtmsLocked)
        {
            var (ok, msg) = await _client.JumpQueueItemAsync(item.Id);
            FooterStatusText.Text = ok ? $"↦ {msg}" : $"⚠ {msg}";
            if (ok) UpdateQueueGrid(await _client.GetQueueAsync());
        }
    }

    private async void StackCtxCue_Click(object sender, RoutedEventArgs e)
    {
        if (QueueDataGrid.SelectedItem is QueueItemDto item && !string.IsNullOrWhiteSpace(item.MediaId))
        {
            await TogglePrelistenMediaAsync(item.MediaId, item.CustomStartMs > 0 ? item.CustomStartMs : null);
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

    private void CartWallUniformGrid_Loaded(object sender, RoutedEventArgs e)
    {
        if (sender is System.Windows.Controls.Primitives.UniformGrid ug)
        {
            _cartUniformGrid = ug;
            ApplyCartGridColumns();
        }
    }

    private void ApplyCartGridColumns()
    {
        if (_cartUniformGrid == null) return;
        int cols = _cartBankColumns.TryGetValue(_activeCartBank, out int c) ? Math.Clamp(c, 2, 6) : 4;
        _cartUniformGrid.Columns = cols;
    }

    private void RebuildCartBankTabs()
    {
        if (CartBankTabsPanel == null) return;
        CartBankTabsPanel.Children.Clear();
        for (int b = 1; b <= _cartBankCount; b++)
        {
            if (_deletedCartBanks.Contains(b)) continue;
            int bankNum = b;
            bool isActive = bankNum == _activeCartBank;
            string tabLabel = _cartBankNames.TryGetValue(bankNum, out var customName) && !string.IsNullOrWhiteSpace(customName)
                ? customName
                : $"CART {bankNum}";

            Brush bgBrush;
            if (_cartBankColors.TryGetValue(bankNum, out var customHex) && !string.IsNullOrWhiteSpace(customHex))
            {
                try
                {
                    var col = (Color)ColorConverter.ConvertFromString(customHex);
                    bgBrush = isActive ? new SolidColorBrush(col) : new SolidColorBrush(Color.FromArgb(145, col.R, col.G, col.B));
                }
                catch
                {
                    bgBrush = new SolidColorBrush(isActive ? Color.FromRgb(30, 136, 229) : Color.FromRgb(22, 32, 48));
                }
            }
            else
            {
                bgBrush = new SolidColorBrush(isActive ? Color.FromRgb(30, 136, 229) : Color.FromRgb(22, 32, 48));
            }

            var tabBtn = new Button
            {
                Content = tabLabel,
                Padding = new Thickness(12, 4, 12, 4),
                Margin = new Thickness(0, 0, 2, 0),
                FontSize = 11,
                FontWeight = isActive ? FontWeights.Bold : FontWeights.SemiBold,
                Foreground = isActive ? Brushes.White : new SolidColorBrush(Color.FromRgb(203, 213, 225)),
                Background = bgBrush,
                BorderBrush = new SolidColorBrush(isActive ? Color.FromRgb(96, 165, 250) : Color.FromRgb(51, 65, 85)),
                BorderThickness = new Thickness(1, 1, 1, 0),
                Cursor = Cursors.Hand,
                ToolTip = "Left-click to switch Cart Bank • Right-click for Rename, Delete, Color, Load/Save, Grid Size, Hotkey Modifier & Playback Mode"
            };
            tabBtn.Click += async (_, _) => await LoadCartBankAsync(bankNum);
            tabBtn.MouseRightButtonUp += (s, ev) => ShowCartBankContextMenu(tabBtn, bankNum, ev);
            CartBankTabsPanel.Children.Add(tabBtn);
        }
    }

    private void ShowCartBankContextMenu(Button tabBtn, int bankNum, MouseButtonEventArgs e)
    {
        e.Handled = true;
        var menu = new ContextMenu();

        // 1. Rename...
        var renameItem = new MenuItem { Header = "Rename..." };
        renameItem.Click += async (_, _) =>
        {
            string current = _cartBankNames.TryGetValue(bankNum, out var n) && !string.IsNullOrWhiteSpace(n) ? n : $"CART {bankNum}";
            string? entered = PromptTextDialog("Rename Cart Bank", "Enter new name for this Cart Bank:", current);
            if (!string.IsNullOrWhiteSpace(entered))
            {
                _cartBankNames[bankNum] = entered.Trim();
                await _client.SaveSystemSettingsAsync(new Dictionary<string, string> { [$"CartBankName_{bankNum}"] = entered.Trim() });
                RebuildCartBankTabs();
                FooterStatusText.Text = $"Renamed Cart Bank {bankNum} to '{entered.Trim()}'.";
            }
        };
        menu.Items.Add(renameItem);

        // 2. Delete
        var deleteItem = new MenuItem { Header = "Delete" };
        deleteItem.Click += async (_, _) =>
        {
            string label = _cartBankNames.TryGetValue(bankNum, out var n) && !string.IsNullOrWhiteSpace(n) ? n : $"CART {bankNum}";
            var confirm = MessageBox.Show(
                bankNum == 1
                    ? $"Clear all media assignments in '{label}'? (Bank 1 cannot be removed, so its slots will be cleared.)"
                    : $"Delete Cart Bank '{label}' and clear its slots?",
                "Delete Cart Bank",
                MessageBoxButton.YesNo,
                MessageBoxImage.Warning);
            if (confirm != MessageBoxResult.Yes) return;

            var bankCarts = await _client.GetCartsAsync(bankNum);
            foreach (var c in bankCarts)
            {
                await _client.SaveCartAsync(c with
                {
                    MediaId = null,
                    Label = $"Empty Slot {c.SlotIndex}",
                    MediaTitle = string.Empty,
                    FilePath = string.Empty,
                    DurationMs = 0,
                    ColorHex = "#334155"
                });
            }

            if (bankNum > 1)
            {
                _deletedCartBanks.Add(bankNum);
                await _client.SaveSystemSettingsAsync(new Dictionary<string, string> { [$"CartBankDeleted_{bankNum}"] = "true" });
                int fallbackBank = Enumerable.Range(1, _cartBankCount).FirstOrDefault(b => !_deletedCartBanks.Contains(b));
                await LoadCartBankAsync(fallbackBank > 0 ? fallbackBank : 1);
                FooterStatusText.Text = $"Deleted Cart Bank '{label}'.";
            }
            else
            {
                await LoadCartBankAsync(1);
                FooterStatusText.Text = $"Cleared all slots in '{label}'.";
            }
        };
        menu.Items.Add(deleteItem);

        // 3. Color submenu (Tab Color / Apply to All Tiles / Reset)
        var colorMenu = new MenuItem { Header = "Color" };
        var pickTabColorItem = new MenuItem { Header = "Choose Tab Color..." };
        pickTabColorItem.Click += async (_, _) =>
        {
            string currentHex = _cartBankColors.TryGetValue(bankNum, out var h) ? h : "#1E88E5";
            string? picked = ShowColorPicker(currentHex);
            if (!string.IsNullOrEmpty(picked))
            {
                _cartBankColors[bankNum] = picked;
                await _client.SaveSystemSettingsAsync(new Dictionary<string, string> { [$"CartBankColor_{bankNum}"] = picked });
                RebuildCartBankTabs();
                FooterStatusText.Text = $"Updated Cart Bank {bankNum} color to {picked}.";
            }
        };
        colorMenu.Items.Add(pickTabColorItem);

        var applyAllTilesItem = new MenuItem { Header = "Apply Color to All Tiles in Bank..." };
        applyAllTilesItem.Click += async (_, _) =>
        {
            string currentHex = _cartBankColors.TryGetValue(bankNum, out var h) ? h : "#334155";
            string? picked = ShowColorPicker(currentHex);
            if (!string.IsNullOrEmpty(picked))
            {
                var bankCarts = await _client.GetCartsAsync(bankNum);
                foreach (var c in bankCarts)
                    await _client.SaveCartAsync(c with { ColorHex = picked });
                if (_activeCartBank == bankNum) await LoadCartBankAsync(bankNum);
                FooterStatusText.Text = $"Applied color {picked} to all tiles in Cart Bank {bankNum}.";
            }
        };
        colorMenu.Items.Add(applyAllTilesItem);

        var resetColorItem = new MenuItem { Header = "Reset Tab Color to Default" };
        resetColorItem.Click += async (_, _) =>
        {
            _cartBankColors.Remove(bankNum);
            await _client.SaveSystemSettingsAsync(new Dictionary<string, string> { [$"CartBankColor_{bankNum}"] = "" });
            RebuildCartBankTabs();
        };
        colorMenu.Items.Add(resetColorItem);
        menu.Items.Add(colorMenu);

        menu.Items.Add(new Separator());

        // 4. Load...
        var loadItem = new MenuItem { Header = "Load..." };
        loadItem.Click += async (_, _) => await LoadCartBankFromFileAsync(bankNum);
        menu.Items.Add(loadItem);

        // 5. Save...
        var saveItem = new MenuItem { Header = "Save..." };
        saveItem.Click += async (_, _) => await SaveCartBankToFileAsync(bankNum);
        menu.Items.Add(saveItem);

        // 6. Change grid size...
        var gridSizeItem = new MenuItem { Header = "Change grid size..." };
        gridSizeItem.Click += async (_, _) => await ChangeCartGridSizeDialogAsync(bankNum);
        menu.Items.Add(gridSizeItem);

        // 7. Hot key modifier (submenu)
        var hotkeyMenu = new MenuItem { Header = "Hot key modifier" };
        foreach (var (label, mod) in new[] { ("None (F1–F8)", "None"), ("Ctrl + F1–F8", "Ctrl"), ("Alt + F1–F8", "Alt"), ("Shift + F1–F8", "Shift") })
        {
            var mItem = new MenuItem
            {
                Header = label,
                IsCheckable = true,
                IsChecked = string.Equals(_cartHotkeyModifier, mod, StringComparison.OrdinalIgnoreCase)
            };
            mItem.Click += async (_, _) =>
            {
                _cartHotkeyModifier = mod;
                await _client.SaveSystemSettingsAsync(new Dictionary<string, string> { ["CartHotkeyModifier"] = mod });
                FooterStatusText.Text = $"Cart hot key modifier set to: {label}.";
            };
            hotkeyMenu.Items.Add(mItem);
        }
        menu.Items.Add(hotkeyMenu);

        // 8. Play only one cart at a time
        var singleCartItem = new MenuItem
        {
            Header = "Play only one cart at a time",
            IsCheckable = true,
            IsChecked = _cartPlayOnlyOneAtATime
        };
        singleCartItem.Click += async (_, _) =>
        {
            _cartPlayOnlyOneAtATime = !_cartPlayOnlyOneAtATime;
            await _client.SaveSystemSettingsAsync(new Dictionary<string, string> { ["CartPlayOnlyOneAtATime"] = _cartPlayOnlyOneAtATime.ToString().ToLowerInvariant() });
            FooterStatusText.Text = _cartPlayOnlyOneAtATime
                ? "Cartwall set to play only one cart at a time."
                : "Cartwall allows multiple simultaneous carts.";
        };
        menu.Items.Add(singleCartItem);

        tabBtn.ContextMenu = menu;
        menu.IsOpen = true;
    }

    private string? PromptTextDialog(string title, string prompt, string defaultValue)
    {
        var win = new Window
        {
            Title = title,
            Width = 380,
            Height = 165,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            Owner = this,
            ResizeMode = ResizeMode.NoResize,
            Background = new SolidColorBrush(Color.FromRgb(17, 24, 35)),
            Foreground = Brushes.White
        };
        var sp = new StackPanel { Margin = new Thickness(16) };
        sp.Children.Add(new TextBlock { Text = prompt, Foreground = new SolidColorBrush(Color.FromRgb(203, 213, 225)), Margin = new Thickness(0, 0, 0, 8) });
        var tb = new TextBox
        {
            Text = defaultValue,
            Background = new SolidColorBrush(Color.FromRgb(8, 12, 18)),
            Foreground = Brushes.White,
            BorderBrush = new SolidColorBrush(Color.FromRgb(36, 49, 69)),
            Padding = new Thickness(8, 5, 8, 5)
        };
        tb.SelectAll();
        sp.Children.Add(tb);

        var btns = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0, 14, 0, 0) };
        var okBtn = new Button { Content = "OK", Width = 76, Padding = new Thickness(8, 5, 8, 5), Margin = new Thickness(0, 0, 8, 0), IsDefault = true, Background = new SolidColorBrush(Color.FromRgb(30, 136, 229)), Foreground = Brushes.White };
        var cancelBtn = new Button { Content = "Cancel", Width = 76, Padding = new Thickness(8, 5, 8, 5), IsCancel = true, Background = new SolidColorBrush(Color.FromRgb(30, 41, 59)), Foreground = Brushes.White };
        okBtn.Click += (_, _) => { win.DialogResult = true; win.Close(); };
        btns.Children.Add(okBtn);
        btns.Children.Add(cancelBtn);
        sp.Children.Add(btns);
        win.Content = sp;
        win.Loaded += (_, _) => tb.Focus();

        return win.ShowDialog() == true ? tb.Text : null;
    }

    private async Task ChangeCartGridSizeDialogAsync(int bankNum)
    {
        int currentCols = _cartBankColumns.TryGetValue(bankNum, out int c) ? c : 4;
        var bankCarts = await _client.GetCartsAsync(bankNum);
        int currentRows = Math.Max(1, (int)Math.Ceiling(bankCarts.Count / (double)currentCols));

        var win = new Window
        {
            Title = "Change Cart Grid Size",
            Width = 340,
            Height = 205,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            Owner = this,
            ResizeMode = ResizeMode.NoResize,
            Background = new SolidColorBrush(Color.FromRgb(17, 24, 35)),
            Foreground = Brushes.White
        };
        var sp = new StackPanel { Margin = new Thickness(16) };
        sp.Children.Add(new TextBlock { Text = $"Configure grid layout for Cart Bank {bankNum}:", Foreground = new SolidColorBrush(Color.FromRgb(203, 213, 225)), Margin = new Thickness(0, 0, 0, 10) });

        var g = new Grid();
        g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(120) });
        g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        g.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        g.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });

        var colLabel = new TextBlock { Text = "Columns (2–6):", VerticalAlignment = VerticalAlignment.Center, Foreground = Brushes.White, Margin = new Thickness(0, 0, 0, 8) };
        var colBox = new ComboBox { Margin = new Thickness(0, 0, 0, 8) };
        for (int i = 2; i <= 6; i++) colBox.Items.Add(i);
        colBox.SelectedItem = Math.Clamp(currentCols, 2, 6);
        Grid.SetRow(colLabel, 0); Grid.SetColumn(colLabel, 0);
        Grid.SetRow(colBox, 0); Grid.SetColumn(colBox, 1);

        var rowLabel = new TextBlock { Text = "Rows (2–8):", VerticalAlignment = VerticalAlignment.Center, Foreground = Brushes.White };
        var rowBox = new ComboBox();
        for (int i = 2; i <= 8; i++) rowBox.Items.Add(i);
        rowBox.SelectedItem = Math.Clamp(currentRows, 2, 8);
        Grid.SetRow(rowLabel, 1); Grid.SetColumn(rowLabel, 0);
        Grid.SetRow(rowBox, 1); Grid.SetColumn(rowBox, 1);

        g.Children.Add(colLabel); g.Children.Add(colBox);
        g.Children.Add(rowLabel); g.Children.Add(rowBox);
        sp.Children.Add(g);

        var btns = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0, 16, 0, 0) };
        var okBtn = new Button { Content = "Apply", Width = 76, Padding = new Thickness(8, 5, 8, 5), Margin = new Thickness(0, 0, 8, 0), IsDefault = true, Background = new SolidColorBrush(Color.FromRgb(30, 136, 229)), Foreground = Brushes.White };
        var cancelBtn = new Button { Content = "Cancel", Width = 76, Padding = new Thickness(8, 5, 8, 5), IsCancel = true, Background = new SolidColorBrush(Color.FromRgb(30, 41, 59)), Foreground = Brushes.White };
        okBtn.Click += (_, _) => { win.DialogResult = true; win.Close(); };
        btns.Children.Add(okBtn);
        btns.Children.Add(cancelBtn);
        sp.Children.Add(btns);
        win.Content = sp;

        if (win.ShowDialog() != true) return;

        int newCols = colBox.SelectedItem is int cc ? cc : 4;
        int newRows = rowBox.SelectedItem is int rr ? rr : 2;
        int targetSlots = newCols * newRows;

        _cartBankColumns[bankNum] = newCols;
        await _client.SaveSystemSettingsAsync(new Dictionary<string, string> { [$"CartBankCols_{bankNum}"] = newCols.ToString() });

        int existingMax = bankCarts.Count == 0 ? 0 : bankCarts.Max(x => x.SlotIndex);
        for (int s = existingMax + 1; s <= targetSlots; s++)
        {
            string keyLabel = s <= 12 ? $"F{s}" : $"C{s:D2}";
            await _client.SaveCartAsync(new CartWallItemDto
            {
                Id = $"CART-B{bankNum}-S{s}",
                BankNumber = bankNum,
                SlotIndex = s,
                Label = $"Empty Slot {s}",
                ColorHex = "#334155",
                ShortcutKey = keyLabel,
                PlaybackBehavior = CartPlaybackBehavior.StopOnSecondTrigger
            });
        }

        await LoadCartBankAsync(bankNum);
        FooterStatusText.Text = $"Updated Cart Bank {bankNum} grid to {newCols} × {newRows} ({Math.Max(targetSlots, bankCarts.Count)} tiles).";
    }

    private async Task SaveCartBankToFileAsync(int bankNum)
    {
        string bankName = _cartBankNames.TryGetValue(bankNum, out var n) && !string.IsNullOrWhiteSpace(n) ? n : $"CART_{bankNum}";
        var dlg = new SaveFileDialog
        {
            Title = "Save Cart Bank Preset",
            Filter = "Krystal Cart Bank (*.kcart.json)|*.kcart.json|JSON Files (*.json)|*.json",
            FileName = $"{bankName.Replace(' ', '_')}.kcart.json"
        };
        if (dlg.ShowDialog() != true) return;

        var bankCarts = await _client.GetCartsAsync(bankNum);
        var payload = new
        {
            BankName = bankName,
            TabColor = _cartBankColors.TryGetValue(bankNum, out var col) ? col : "",
            Columns = _cartBankColumns.TryGetValue(bankNum, out var cols) ? cols : 4,
            SavedAtUtc = DateTime.UtcNow,
            Carts = bankCarts
        };
        string json = System.Text.Json.JsonSerializer.Serialize(payload, new System.Text.Json.JsonSerializerOptions { WriteIndented = true });
        await File.WriteAllTextAsync(dlg.FileName, json);
        FooterStatusText.Text = $"Saved Cart Bank '{bankName}' ({bankCarts.Count} tiles) to {Path.GetFileName(dlg.FileName)}.";
    }

    private async Task LoadCartBankFromFileAsync(int bankNum)
    {
        var dlg = new OpenFileDialog
        {
            Title = "Load Cart Bank Preset",
            Filter = "Krystal Cart Bank (*.kcart.json;*.json)|*.kcart.json;*.json|All Files (*.*)|*.*"
        };
        if (dlg.ShowDialog() != true) return;

        try
        {
            string json = await File.ReadAllTextAsync(dlg.FileName);
            using var doc = System.Text.Json.JsonDocument.Parse(json);
            var root = doc.RootElement;

            if (root.TryGetProperty("BankName", out var bn) && !string.IsNullOrWhiteSpace(bn.GetString()))
            {
                _cartBankNames[bankNum] = bn.GetString()!;
                await _client.SaveSystemSettingsAsync(new Dictionary<string, string> { [$"CartBankName_{bankNum}"] = bn.GetString()! });
            }
            if (root.TryGetProperty("TabColor", out var tc) && !string.IsNullOrWhiteSpace(tc.GetString()))
            {
                _cartBankColors[bankNum] = tc.GetString()!;
                await _client.SaveSystemSettingsAsync(new Dictionary<string, string> { [$"CartBankColor_{bankNum}"] = tc.GetString()! });
            }
            if (root.TryGetProperty("Columns", out var colsEl) && colsEl.TryGetInt32(out int cols) && cols is >= 2 and <= 6)
            {
                _cartBankColumns[bankNum] = cols;
                await _client.SaveSystemSettingsAsync(new Dictionary<string, string> { [$"CartBankCols_{bankNum}"] = cols.ToString() });
            }
            if (root.TryGetProperty("Carts", out var cartsEl))
            {
                var loaded = System.Text.Json.JsonSerializer.Deserialize<List<CartWallItemDto>>(cartsEl.GetRawText());
                if (loaded != null)
                {
                    foreach (var c in loaded)
                    {
                        await _client.SaveCartAsync(c with
                        {
                            Id = $"CART-B{bankNum}-S{c.SlotIndex}",
                            BankNumber = bankNum
                        });
                    }
                }
            }

            await LoadCartBankAsync(bankNum);
            FooterStatusText.Text = $"Loaded Cart Bank preset from {Path.GetFileName(dlg.FileName)}.";
        }
        catch (Exception ex)
        {
            MessageBox.Show($"Could not load cart bank file:\n{ex.Message}", "Load Cart Bank Error", MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }

    private async Task LoadCartBankAsync(int bank)
    {
        _activeCartBank = bank;
        if (bank > _cartBankCount) _cartBankCount = bank;

        // Discover any higher-numbered banks saved in SQLite (up to 12)
        while (_cartBankCount < 12)
        {
            var probe = await _client.GetCartsAsync(_cartBankCount + 1);
            if (probe.Count > 0) _cartBankCount++;
            else break;
        }

        RebuildCartBankTabs();
        ApplyCartGridColumns();
        _carts = await _client.GetCartsAsync(bank);
        CartWallItemsControl.ItemsSource = _carts;
    }

    private async void AddCartBank_Click(object sender, RoutedEventArgs e)
    {
        int newBank = _cartBankCount + 1;
        for (int slot = 1; slot <= 8; slot++)
        {
            var newCart = new CartWallItemDto
            {
                Id = $"CART-B{newBank}-S{slot}",
                BankNumber = newBank,
                SlotIndex = slot,
                Label = $"Empty Slot {slot}",
                ColorHex = "#334155",
                ShortcutKey = $"F{slot}",
                PlaybackBehavior = CartPlaybackBehavior.StopOnSecondTrigger
            };
            await _client.SaveCartAsync(newCart);
        }

        _cartBankCount = newBank;
        await LoadCartBankAsync(newBank);
        FooterStatusText.Text = $"Created new Cart Bank 'CART {newBank}' with 8 ready tiles.";
    }

    private async void AddCartSlot_Click(object sender, RoutedEventArgs e)
    {
        int nextSlot = _carts.Count == 0 ? 1 : _carts.Max(c => c.SlotIndex) + 1;
        string keyLabel = nextSlot <= 12 ? $"F{nextSlot}" : $"C{nextSlot:D2}";
        var newCart = new CartWallItemDto
        {
            Id = $"CART-B{_activeCartBank}-S{nextSlot}-{Guid.NewGuid().ToString("N")[..4]}",
            BankNumber = _activeCartBank,
            SlotIndex = nextSlot,
            Label = $"Empty Slot {nextSlot}",
            ColorHex = "#334155",
            ShortcutKey = keyLabel,
            PlaybackBehavior = CartPlaybackBehavior.RestartOnTrigger
        };
        await _client.SaveCartAsync(newCart);
        await LoadCartBankAsync(_activeCartBank);
        FooterStatusText.Text = $"Added new tile [{keyLabel}] to CART {_activeCartBank}.";
    }

    private async void CartWallButton_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button btn && btn.Tag is string cartId)
        {
            var cart = _carts.FirstOrDefault(c => c.Id == cartId);
            if (cart == null) return;

            // Cartwall Edit Mode: assign selected Library asset ONLY when Edit Mode is explicitly enabled
            if (_cartEditModeActive)
            {
                if (_selectedLibraryAsset == null)
                {
                    FooterStatusText.Text = "Cartwall Edit Mode is ON — select an asset in the Media Library first, then click a tile to assign it.";
                    return;
                }
                if (_selectedLibraryAsset.IsMissing || !File.Exists(_selectedLibraryAsset.FilePath))
                {
                    MessageBox.Show("Cannot assign missing or unavailable media file to a Cartwall slot.", "Media Unavailable", MessageBoxButton.OK, MessageBoxImage.Warning);
                    return;
                }
                var updated = cart with
                {
                    MediaId = _selectedLibraryAsset.Id,
                    MediaTitle = _selectedLibraryAsset.Title,
                    Label = _selectedLibraryAsset.Title,
                    FilePath = _selectedLibraryAsset.FilePath,
                    DurationMs = _selectedLibraryAsset.DurationMs,
                    ColorHex = string.IsNullOrWhiteSpace(_selectedLibraryAsset.CategoryColorHex) ? cart.ColorHex : _selectedLibraryAsset.CategoryColorHex
                };
                await _client.SaveCartAsync(updated);
                await LoadCartBankAsync(_activeCartBank);
                FooterStatusText.Text = $"✔ Assigned '{_selectedLibraryAsset.Title}' ({_selectedLibraryAsset.CategoryCode}) to Cart Slot {cart.ShortcutKey}.";
                return;
            }

            if (CartQueueModeCheck.IsChecked == true && !string.IsNullOrWhiteSpace(cart.MediaId))
            {
                await _client.EnqueueMediaAsync(cart.MediaId, PlaybackSourceType.CartWall, insertNext: true);
            }
            else
            {
                if (_cartPlayOnlyOneAtATime && !cart.IsPlaying)
                {
                    await _client.StopAllCartsAsync();
                }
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
        Key effectiveKey = e.Key == Key.System ? e.SystemKey : e.Key;
        if (effectiveKey == Key.F9 && Keyboard.Modifiers == ModifierKeys.None)
        {
            AnnounceTimeNow_Click(sender, e);
            e.Handled = true;
            return;
        }

        ModifierKeys requiredMod = _cartHotkeyModifier switch
        {
            "Ctrl" => ModifierKeys.Control,
            "Alt" => ModifierKeys.Alt,
            "Shift" => ModifierKeys.Shift,
            _ => ModifierKeys.None
        };

        if (Keyboard.Modifiers != requiredMod) return;

        int slotIndex = effectiveKey switch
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
            if (StudioCartwallWidget != null && await StudioCartwallWidget.TriggerByHotkeySlotAsync(slotIndex, _cartPlayOnlyOneAtATime))
            {
                e.Handled = true;
                return;
            }

            var cart = _carts.FirstOrDefault(c => c.SlotIndex == slotIndex);
            if (cart != null)
            {
                if (_cartPlayOnlyOneAtATime && !cart.IsPlaying)
                {
                    await _client.StopAllCartsAsync();
                }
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
            await TogglePrelistenMediaAsync(media.Id);
        }
        else if (_lastPrelistenStatus.Status == PlaybackStatus.Playing)
        {
            var res = await _client.StopPrelistenAsync();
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
        var syncRes = await _client.TriggerRtmsSyncWithResultAsync();
        if (!syncRes.Ok || syncRes.Data == null)
        {
            FooterStatusText.Text = $"⚠ RTMS sync failed: {syncRes.Message}";
            FooterStatusText.Foreground = new SolidColorBrush(Color.FromRgb(248, 113, 113));
            return;
        }
        SchedulesDataGrid.ItemsSource = await _client.GetSchedulesAsync();
        var events = await _client.GetScheduleEventsAsync();
        ScheduleEventsDataGrid.ItemsSource = events;
        RtmsTodayAdEventsGrid.ItemsSource = events;
        PlaybackLogsDataGrid.ItemsSource = await _client.GetPlaybackLogsAsync(200);
        FooterStatusText.Text = syncRes.Data.Success
            ? $"✔ {syncRes.Data.StatusMessage}"
            : $"⚠ {syncRes.Data.StatusMessage}";
        FooterStatusText.Foreground = syncRes.Data.Success
            ? new SolidColorBrush(Color.FromRgb(74, 222, 128))
            : new SolidColorBrush(Color.FromRgb(251, 191, 36));
    }

    private async void CreateQuickSchedule_Click(object sender, RoutedEventArgs e)
    {
        var mediaList = await _client.GetMediaAsync();
        var commercial = mediaList.FirstOrDefault(m => m.CategoryName == "Advertisements") ?? mediaList.FirstOrDefault();
        if (commercial == null)
        {
            FooterStatusText.Text = "⚠ No media assets available to schedule.";
            return;
        }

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

        var saveRes = await _client.SaveScheduleWithResultAsync(schedule);
        if (!saveRes.Ok)
        {
            FooterStatusText.Text = $"⚠ {saveRes.Message}";
            return;
        }
        SchedulesDataGrid.ItemsSource = await _client.GetSchedulesAsync();
        ScheduleEventsDataGrid.ItemsSource = await _client.GetScheduleEventsAsync();
        FooterStatusText.Text = $"✔ {saveRes.Message}";
    }

    private async Task RefreshActivityLogsAsync()
    {
        if (_client == null || ActivityLogsDataGrid == null) return;
        try
        {
            _activityLogsCache = await _client.GetActivityLogsAsync(500);
            ApplyActivityLogFilter();
        }
        catch { }
    }

    private void ApplyActivityLogFilter()
    {
        if (ActivityLogsDataGrid == null) return;
        string q = ActivityLogSearchBox?.Text?.Trim() ?? string.Empty;
        if (string.IsNullOrWhiteSpace(q))
        {
            ActivityLogsDataGrid.ItemsSource = _activityLogsCache;
        }
        else
        {
            ActivityLogsDataGrid.ItemsSource = _activityLogsCache.Where(l =>
                l.Title.Contains(q, StringComparison.OrdinalIgnoreCase) ||
                l.Action.Contains(q, StringComparison.OrdinalIgnoreCase) ||
                l.EntityType.Contains(q, StringComparison.OrdinalIgnoreCase) ||
                l.Username.Contains(q, StringComparison.OrdinalIgnoreCase)).ToList();
        }
    }

    private async Task RefreshLogsInternalAsync()
    {
        try
        {
            await RefreshActivityLogsAsync();
            PlaybackLogsDataGrid.ItemsSource = await _client.GetPlaybackLogsAsync(200);
            _activityLogsCache = await _client.GetActivityLogsAsync(400);
            ApplyActivityLogFilter();
        }
        catch { }
    }

    private async void RefreshLogs_Click(object sender, RoutedEventArgs e)
    {
        await RefreshLogsInternalAsync();
    }

    private void LogsTabActivityBtn_Click(object sender, RoutedEventArgs e)
    {
        ActivityLogsDataGrid.Visibility = Visibility.Visible;
        PlaybackLogsDataGrid.Visibility = Visibility.Collapsed;
        SetRightTabSelected(LogsTabActivityBtn, LogsTabPlaybackBtn);
        _ = RefreshActivityLogsAsync();
    }

    private void LogsTabPlaybackBtn_Click(object sender, RoutedEventArgs e)
    {
        ActivityLogsDataGrid.Visibility = Visibility.Collapsed;
        PlaybackLogsDataGrid.Visibility = Visibility.Visible;
        SetRightTabSelected(LogsTabPlaybackBtn, LogsTabActivityBtn);
    }

    private void ActivityLogSearchBox_TextChanged(object sender, TextChangedEventArgs e) => ApplyActivityLogFilter();

    private async void ExportActivityLogsCsv_Click(object sender, RoutedEventArgs e)
    {
        var dlg = new SaveFileDialog
        {
            Title = "Export Studio Activity Log (CSV)",
            Filter = "CSV Files (*.csv)|*.csv",
            FileName = $"KrystalPlayout_ActivityLog_{DateTime.Now:yyyyMMdd_HHmm}.csv"
        };
        if (dlg.ShowDialog() != true) return;

        var lines = new List<string> { "Date,Time,Title,Category,Action,User" };
        foreach (var l in _activityLogsCache)
        {
            string safeTitle = "\"" + l.Title.Replace("\"", "\"\"") + "\"";
            lines.Add($"{l.LocalDate},{l.LocalTime},{safeTitle},{l.EntityType},{l.Action},{l.Username}");
        }
        await File.WriteAllLinesAsync(dlg.FileName, lines);
        FooterStatusText.Text = $"Exported {_activityLogsCache.Count} activity log entries to {Path.GetFileName(dlg.FileName)}.";
    }

    private async void SwitchSelectedAudioDevice_Click(object sender, RoutedEventArgs e)
    {
        if (AudioDevicesDataGrid.SelectedItem is AudioDeviceDto dev)
        {
            var res = await _client.SwitchAudioDeviceWithResultAsync(dev);
            AudioDevicesDataGrid.ItemsSource = await _client.GetAudioDevicesAsync();
            FooterStatusText.Text = res.Ok ? $"✔ {res.Message}" : $"⚠ Audio switch failed: {res.Message}";
        }
    }

    private async void SwitchSelectedMonitorDevice_Click(object sender, RoutedEventArgs e)
    {
        if (AudioDevicesDataGrid.SelectedItem is AudioDeviceDto dev)
        {
            var res = await _client.SwitchMonitorDeviceWithResultAsync(dev);
            AudioDevicesDataGrid.ItemsSource = await _client.GetAudioDevicesAsync();
            FooterStatusText.Text = res.Ok ? $"✔ {res.Message}" : $"⚠ Monitor switch failed: {res.Message}";
        }
    }

    // ================= SYSTEM SETTINGS & API CONFIGURATION =================
    private void SettingsCategory_Checked(object sender, RoutedEventArgs e)
    {
        if (SettingsPageGeneral == null) return;
        if (sender is not RadioButton rb || rb.Tag is not string tagStr || !int.TryParse(tagStr, out int catIdx))
            return;

        SettingsPageGeneral.Visibility = catIdx == 0 ? Visibility.Visible : Visibility.Collapsed;
        SettingsPagePlayback.Visibility = catIdx == 1 ? Visibility.Visible : Visibility.Collapsed;
        SettingsPageSilence.Visibility = catIdx == 2 ? Visibility.Visible : Visibility.Collapsed;
        SettingsPageScheduler.Visibility = catIdx == 3 ? Visibility.Visible : Visibility.Collapsed;
        SettingsPageApi.Visibility = catIdx == 4 ? Visibility.Visible : Visibility.Collapsed;
        SettingsPageMaintenance.Visibility = catIdx == 5 ? Visibility.Visible : Visibility.Collapsed;
    }

    private void PopulateTimeZonesIfNeeded()
    {
        if (SettingTimeZoneCombo.Items.Count > 0) return;
        foreach (var tz in TimeZoneInfo.GetSystemTimeZones())
        {
            SettingTimeZoneCombo.Items.Add(new ComboBoxItem { Content = $"{tz.DisplayName}", Tag = tz.Id });
        }
    }

    private static bool ParseBoolSetting(Dictionary<string, string?> settings, string key, bool fallback)
    {
        if (settings.TryGetValue(key, out var raw) && bool.TryParse(raw, out bool val))
            return val;
        return fallback;
    }

    private static void SelectComboByContentOrTag(ComboBox combo, string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return;
        foreach (ComboBoxItem item in combo.Items)
        {
            if (string.Equals(item.Tag?.ToString(), value, StringComparison.OrdinalIgnoreCase) ||
                string.Equals(item.Content?.ToString(), value, StringComparison.OrdinalIgnoreCase))
            {
                combo.SelectedItem = item;
                return;
            }
        }
    }

    private async Task LoadSettingsIntoUiAsync()
    {
        PopulateTimeZonesIfNeeded();
        var settings = await _client.GetSystemSettingsAsync();

        if (settings.TryGetValue("StationName", out var stName) && !string.IsNullOrWhiteSpace(stName))
        {
            StationIdentityText.Text = stName.ToUpperInvariant();
            SettingStationNameBox.Text = stName;
        }
        SettingStartWithWindowsCheck.IsChecked = ParseBoolSetting(settings, "StartWithWindows", false);
        SettingAskOnCloseCheck.IsChecked = ParseBoolSetting(settings, "AskOnClose", true);
        SettingKeepScheduledCheck.IsChecked = ParseBoolSetting(settings, "KeepScheduledTracksOnExit", true);
        if (settings.TryGetValue("VoiceTrackFolder", out var vtFolder) && !string.IsNullOrWhiteSpace(vtFolder))
            SettingVoiceTrackFolderBox.Text = vtFolder;
        if (settings.TryGetValue("ProcessPriority", out var prio))
            SelectComboByContentOrTag(SettingProcessPriorityCombo, prio);
        if (settings.TryGetValue("CloseAction", out var closeAct))
            SelectComboByContentOrTag(SettingCloseActionCombo, closeAct);
        if (settings.TryGetValue("VolumeScale", out var volScale))
            SelectComboByContentOrTag(SettingVolumeScaleCombo, volScale);

        if (settings.TryGetValue("DefaultCrossfadeMs", out var cf) && !string.IsNullOrWhiteSpace(cf))
            SettingCrossfadeMsBox.Text = cf;
        if (settings.TryGetValue("OperatingMode", out var opMode))
            SelectComboByContentOrTag(SettingDefaultModeCombo, opMode);
        SettingAutoPlayBootCheck.IsChecked = ParseBoolSetting(settings, "AutoPlayOnServiceBoot", false);

        if (settings.TryGetValue("SilenceThresholdDb", out var sthr) && !string.IsNullOrWhiteSpace(sthr))
            SettingSilenceThresholdBox.Text = sthr;
        if (settings.TryGetValue("SilenceTimeoutSeconds", out var sto) && !string.IsNullOrWhiteSpace(sto))
            SettingSilenceTimeoutBox.Text = sto;
        SettingSilenceAutoRecoveryCheck.IsChecked = ParseBoolSetting(settings, "SilenceAutoRecoveryEnabled", true);

        if (settings.TryGetValue("TimeZoneId", out var tzId) && !string.IsNullOrWhiteSpace(tzId))
            SelectComboByContentOrTag(SettingTimeZoneCombo, tzId);
        else
            SelectComboByContentOrTag(SettingTimeZoneCombo, TimeZoneInfo.Local.Id);

        SettingApiEnabledCheck.IsChecked = ParseBoolSetting(settings, "ApiEnabled", true);
        if (settings.TryGetValue("ApiHost", out var apiHost) && !string.IsNullOrWhiteSpace(apiHost))
            SettingApiHostBox.Text = apiHost;
        if (settings.TryGetValue("ApiPort", out var apiPort) && !string.IsNullOrWhiteSpace(apiPort))
            SettingApiPortBox.Text = apiPort;
        if (settings.TryGetValue("ApiKey", out var apiKey) && apiKey != null)
            SettingApiKeyBox.Text = apiKey;
        SettingApiCorsCheck.IsChecked = ParseBoolSetting(settings, "ApiCorsEnabled", true);

        if (settings.TryGetValue("RtmsBaseUrl", out var rurl) && !string.IsNullOrWhiteSpace(rurl))
            SettingRtmsUrlBox.Text = rurl;
        if (settings.TryGetValue("RtmsApiKey", out var rkey) && rkey != null)
            SettingRtmsApiKeyBox.Text = rkey;
        if (settings.TryGetValue("RtmsSyncIntervalSeconds", out var rint) && !string.IsNullOrWhiteSpace(rint))
            SettingRtmsSyncIntervalBox.Text = rint;
        SettingRtmsAutoSyncCheck.IsChecked = ParseBoolSetting(settings, "RtmsAutoSyncEnabled", true);

        if (settings.TryGetValue("_DatabasePath", out var dbPath) && !string.IsNullOrWhiteSpace(dbPath))
            SettingDatabasePathBox.Text = dbPath;

        string activeHost = string.IsNullOrWhiteSpace(SettingApiHostBox.Text) ? "127.0.0.1" : SettingApiHostBox.Text.Trim();
        string activePort = string.IsNullOrWhiteSpace(SettingApiPortBox.Text) ? "5188" : SettingApiPortBox.Text.Trim();
        LocalApiTestStatusText.Text = $"Active endpoint: http://{activeHost}:{activePort}/api/v1  •  Hub: /hubs/playout";

        // Restore persisted Cart Bank preferences (names, tab colors, grid columns, hotkey modifier, single-cart mode)
        _cartBankNames.Clear();
        _cartBankColors.Clear();
        _cartBankColumns.Clear();
        _deletedCartBanks.Clear();
        foreach (var kvp in settings)
        {
            if (kvp.Key.StartsWith("CartBankName_", StringComparison.OrdinalIgnoreCase) &&
                int.TryParse(kvp.Key["CartBankName_".Length..], out int bn) && !string.IsNullOrWhiteSpace(kvp.Value))
                _cartBankNames[bn] = kvp.Value!;
            else if (kvp.Key.StartsWith("CartBankColor_", StringComparison.OrdinalIgnoreCase) &&
                int.TryParse(kvp.Key["CartBankColor_".Length..], out int bc) && !string.IsNullOrWhiteSpace(kvp.Value))
                _cartBankColors[bc] = kvp.Value!;
            else if (kvp.Key.StartsWith("CartBankCols_", StringComparison.OrdinalIgnoreCase) &&
                int.TryParse(kvp.Key["CartBankCols_".Length..], out int bg) && int.TryParse(kvp.Value, out int cols))
                _cartBankColumns[bg] = Math.Clamp(cols, 2, 6);
            else if (kvp.Key.StartsWith("CartBankDeleted_", StringComparison.OrdinalIgnoreCase) &&
                int.TryParse(kvp.Key["CartBankDeleted_".Length..], out int bd) && string.Equals(kvp.Value, "true", StringComparison.OrdinalIgnoreCase))
                _deletedCartBanks.Add(bd);
        }
        if (settings.TryGetValue("CartHotkeyModifier", out var modVal) && !string.IsNullOrWhiteSpace(modVal))
            _cartHotkeyModifier = modVal;
        _cartPlayOnlyOneAtATime = ParseBoolSetting(settings, "CartPlayOnlyOneAtATime", false);

        RebuildCartBankTabs();
        ApplyCartGridColumns();

        // Restore persisted Playlist tab preferences (colors, queue mode, non-playable flags, On-Air tab name)
        _playlistTabColors.Clear();
        _playlistQueueModes.Clear();
        _playlistNonPlayable.Clear();
        if (settings.TryGetValue("PlaylistOnAirTabName", out var oaName) && !string.IsNullOrWhiteSpace(oaName))
            _onAirTabName = oaName;
        foreach (var kvp in settings)
        {
            if (kvp.Key.StartsWith("PlaylistTabColor_", StringComparison.OrdinalIgnoreCase) && !string.IsNullOrWhiteSpace(kvp.Value))
                _playlistTabColors[kvp.Key["PlaylistTabColor_".Length..]] = kvp.Value!;
            else if (kvp.Key.StartsWith("PlaylistQueueMode_", StringComparison.OrdinalIgnoreCase) && bool.TryParse(kvp.Value, out bool qm))
                _playlistQueueModes[kvp.Key["PlaylistQueueMode_".Length..]] = qm;
            else if (kvp.Key.StartsWith("PlaylistNonPlayable_", StringComparison.OrdinalIgnoreCase) && bool.TryParse(kvp.Value, out bool np))
                _playlistNonPlayable[kvp.Key["PlaylistNonPlayable_".Length..]] = np;
        }
        RebuildPlaylistTabs();
    }

    private async void ReloadSettings_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            await LoadSettingsIntoUiAsync();
            SettingsSavedFeedbackText.Text = $"↻ Reloaded settings from service at {DateTime.Now:HH:mm:ss}";
        }
        catch (Exception ex)
        {
            SettingsSavedFeedbackText.Text = $"⚠ Reload failed: {ex.Message}";
        }
    }

    private void BrowseVoiceTrackFolder_Click(object sender, RoutedEventArgs e)
    {
        using var dlg = new System.Windows.Forms.FolderBrowserDialog
        {
            Description = "Select Voice Track & Sweeper Folder",
            UseDescriptionForTitle = true
        };
        if (dlg.ShowDialog() == System.Windows.Forms.DialogResult.OK)
        {
            SettingVoiceTrackFolderBox.Text = dlg.SelectedPath;
        }
    }

    private void GenerateApiKey_Click(object sender, RoutedEventArgs e)
    {
        string key = "kp_" + Convert.ToHexString(System.Security.Cryptography.RandomNumberGenerator.GetBytes(20)).ToLowerInvariant();
        SettingApiKeyBox.Text = key;
        SettingsSavedFeedbackText.Text = "Generated new API Access Key — click Apply & Save to persist.";
    }

    private void CopyApiKey_Click(object sender, RoutedEventArgs e)
    {
        if (!string.IsNullOrWhiteSpace(SettingApiKeyBox.Text))
        {
            Clipboard.SetText(SettingApiKeyBox.Text);
            SettingsSavedFeedbackText.Text = "✔ API Access Key copied to clipboard.";
        }
    }

    private async void TestLocalApi_Click(object sender, RoutedEventArgs e)
    {
        LocalApiTestStatusText.Text = "Testing local Krystal Playout API...";
        var (online, msg) = await _client.TestLocalApiAsync();
        LocalApiTestStatusText.Text = online ? $"✔ {msg}" : $"✕ {msg}";
        LocalApiTestStatusText.Foreground = new SolidColorBrush(online ? Color.FromRgb(0, 230, 118) : Color.FromRgb(248, 113, 113));
    }

    private async void TestRtmsConnection_Click(object sender, RoutedEventArgs e)
    {
        RtmsTestStatusText.Text = "Saving RTMS URL & testing connection...";
        try
        {
            await _client.SaveSystemSettingsAsync(new Dictionary<string, string>
            {
                ["RtmsBaseUrl"] = SettingRtmsUrlBox.Text.Trim(),
                ["RtmsApiKey"] = SettingRtmsApiKeyBox.Text.Trim()
            });
            var res = await _client.TestRtmsConnectionAsync();
            if (res == null)
            {
                RtmsTestStatusText.Text = "✕ Could not reach local service to test RTMS.";
                RtmsTestStatusText.Foreground = new SolidColorBrush(Color.FromRgb(248, 113, 113));
                return;
            }
            RtmsTestStatusText.Text = res.Online ? $"✔ {res.StatusMessage}" : $"⚠ {res.StatusMessage}";
            RtmsTestStatusText.Foreground = new SolidColorBrush(res.Online ? Color.FromRgb(0, 230, 118) : Color.FromRgb(255, 179, 0));
        }
        catch (Exception ex)
        {
            RtmsTestStatusText.Text = $"✕ Test failed: {ex.Message}";
            RtmsTestStatusText.Foreground = new SolidColorBrush(Color.FromRgb(248, 113, 113));
        }
    }

    private async void SaveStationSettings_Click(object sender, RoutedEventArgs e)
    {
        string closeAction = (SettingCloseActionCombo.SelectedItem as ComboBoxItem)?.Tag?.ToString() ?? "Ask";
        string procPriority = (SettingProcessPriorityCombo.SelectedItem as ComboBoxItem)?.Content?.ToString() ?? "High";
        string volumeScale = (SettingVolumeScaleCombo.SelectedItem as ComboBoxItem)?.Content?.ToString() ?? "Logarithmic (dB)";
        string defaultMode = (SettingDefaultModeCombo.SelectedItem as ComboBoxItem)?.Content?.ToString() ?? "Automated";
        string tzId = (SettingTimeZoneCombo.SelectedItem as ComboBoxItem)?.Tag?.ToString() ?? TimeZoneInfo.Local.Id;

        var dict = new Dictionary<string, string>
        {
            ["StationName"] = SettingStationNameBox.Text.Trim(),
            ["StartWithWindows"] = (SettingStartWithWindowsCheck.IsChecked == true).ToString().ToLowerInvariant(),
            ["AskOnClose"] = (SettingAskOnCloseCheck.IsChecked == true).ToString().ToLowerInvariant(),
            ["KeepScheduledTracksOnExit"] = (SettingKeepScheduledCheck.IsChecked == true).ToString().ToLowerInvariant(),
            ["VoiceTrackFolder"] = SettingVoiceTrackFolderBox.Text.Trim(),
            ["ProcessPriority"] = procPriority,
            ["CloseAction"] = closeAction,
            ["VolumeScale"] = volumeScale,
            ["DefaultCrossfadeMs"] = SettingCrossfadeMsBox.Text.Trim(),
            ["OperatingMode"] = defaultMode,
            ["AutoPlayOnServiceBoot"] = (SettingAutoPlayBootCheck.IsChecked == true).ToString().ToLowerInvariant(),
            ["SilenceThresholdDb"] = SettingSilenceThresholdBox.Text.Trim(),
            ["SilenceTimeoutSeconds"] = SettingSilenceTimeoutBox.Text.Trim(),
            ["SilenceAutoRecoveryEnabled"] = (SettingSilenceAutoRecoveryCheck.IsChecked == true).ToString().ToLowerInvariant(),
            ["TimeZoneId"] = tzId,
            ["ApiEnabled"] = (SettingApiEnabledCheck.IsChecked == true).ToString().ToLowerInvariant(),
            ["ApiHost"] = SettingApiHostBox.Text.Trim(),
            ["ApiPort"] = SettingApiPortBox.Text.Trim(),
            ["ApiKey"] = SettingApiKeyBox.Text.Trim(),
            ["ApiCorsEnabled"] = (SettingApiCorsCheck.IsChecked == true).ToString().ToLowerInvariant(),
            ["RtmsBaseUrl"] = SettingRtmsUrlBox.Text.Trim(),
            ["RtmsApiKey"] = SettingRtmsApiKeyBox.Text.Trim(),
            ["RtmsSyncIntervalSeconds"] = SettingRtmsSyncIntervalBox.Text.Trim(),
            ["RtmsAutoSyncEnabled"] = (SettingRtmsAutoSyncCheck.IsChecked == true).ToString().ToLowerInvariant()
        };

        var saveRes = await _client.SaveSystemSettingsWithResultAsync(dict);
        if (!saveRes.Ok)
        {
            SettingsSavedFeedbackText.Text = $"⚠ Save failed: {saveRes.Message}";
            SettingsSavedFeedbackText.Foreground = new SolidColorBrush(Color.FromRgb(248, 113, 113));
            FooterStatusText.Text = SettingsSavedFeedbackText.Text;
            return;
        }
        StationIdentityText.Text = dict["StationName"].ToUpperInvariant();

        // Apply desktop process priority immediately
        try
        {
            using var proc = Process.GetCurrentProcess();
            proc.PriorityClass = procPriority switch
            {
                "High" => ProcessPriorityClass.High,
                "AboveNormal" => ProcessPriorityClass.AboveNormal,
                _ => ProcessPriorityClass.Normal
            };
        }
        catch { }

        SettingsSavedFeedbackText.Text = $"✔ Settings saved & applied at {DateTime.Now:HH:mm:ss}";
        SettingsSavedFeedbackText.Foreground = new SolidColorBrush(Color.FromRgb(74, 222, 128));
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
            var clearRes = await _client.ClearAllDemoRecordsWithResultAsync();
            if (!clearRes.Ok)
            {
                SettingsSavedFeedbackText.Text = $"⚠ Clear failed: {clearRes.Message}";
                FooterStatusText.Text = SettingsSavedFeedbackText.Text;
                return;
            }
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

    private async Task TogglePrelistenMediaAsync(string mediaId, long? startAtMs = null)
    {
        if (_lastPrelistenStatus.Status == PlaybackStatus.Playing &&
            string.Equals(_lastPrelistenStatus.CurrentMedia?.Id, mediaId, StringComparison.OrdinalIgnoreCase))
        {
            var stopped = await _client.StopPrelistenAsync();
            if (stopped != null) UpdatePrelistenUi(stopped);
            return;
        }

        PflCueDeckPanel.Visibility = Visibility.Visible;
        var res = await _client.StartPrelistenAsync(mediaId, startAtMs);
        if (res != null) UpdatePrelistenUi(res);
    }

    private async void PrelistenSelectedQueueItem_Click(object sender, RoutedEventArgs e)
    {
        if (QueueDataGrid.SelectedItem is QueueItemDto qItem)
        {
            await TogglePrelistenMediaAsync(qItem.MediaId, qItem.CustomStartMs > 0 ? qItem.CustomStartMs : null);
        }
        else if (_lastPrelistenStatus.Status == PlaybackStatus.Playing)
        {
            var stopped = await _client.StopPrelistenAsync();
            if (stopped != null) UpdatePrelistenUi(stopped);
        }
    }

    private async void PrelistenSelectedMedia_Click(object sender, RoutedEventArgs e)
    {
        if (MediaLibraryDataGrid.SelectedItem is MediaItemDto media)
        {
            await TogglePrelistenMediaAsync(media.Id);
        }
        else if (_lastPrelistenStatus.Status == PlaybackStatus.Playing)
        {
            var stopped = await _client.StopPrelistenAsync();
            if (stopped != null) UpdatePrelistenUi(stopped);
        }
    }

    private async void PrelistenSelectedPlaylistItem_Click(object sender, RoutedEventArgs e)
    {
        if (PlaylistItemsDataGrid.SelectedItem is PlaylistItemDto pItem)
        {
            await TogglePrelistenMediaAsync(pItem.MediaId, pItem.CustomCueInMs > 0 ? pItem.CustomCueInMs : null);
        }
        else if (_lastPrelistenStatus.Status == PlaybackStatus.Playing)
        {
            var stopped = await _client.StopPrelistenAsync();
            if (stopped != null) UpdatePrelistenUi(stopped);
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

    // ================= TIER 2: FORMAT CLOCKS & NOW-PLAYING EXPORT HANDLERS =================
    private async Task LoadTier2DataAsync()
    {
        try
        {
            var clocks = await _client.GetFormatClocksAsync();
            FormatClockCombo.ItemsSource = clocks;
            if (clocks.Count > 0 && FormatClockCombo.SelectedIndex < 0)
            {
                FormatClockCombo.SelectedIndex = 0;
                FormatClockSummaryText.Text = $"{clocks[0].Slots.Count} slots • Artist Sep: {clocks[0].ArtistSeparationMinutes}m • Title Sep: {clocks[0].TitleSeparationMinutes}m";
            }

            var np = await _client.GetNowPlayingConfigAsync();
            if (np != null)
            {
                SettingNpEnabledCheck.IsChecked = np.Enabled;
                SettingNpSkipAdsCheck.IsChecked = np.SkipCommercials;
                SettingNpTextFileBox.Text = np.TextFilePath;
                SettingNpJsonFileBox.Text = np.JsonFilePath;
                SettingNpTemplateBox.Text = np.TextTemplate;
                SettingNpWebhookCheck.IsChecked = np.WebhookEnabled;
                SettingNpWebhookUrlBox.Text = np.WebhookUrl;
                NowPlayingStatusText.Text = np.LastExportSummary;
            }
        }
        catch { }
    }

    private async void GenerateFormatClockAppend_Click(object sender, RoutedEventArgs e) =>
        await RunFormatClockGenerationAsync(replaceQueue: false);

    private async void GenerateFormatClockReplace_Click(object sender, RoutedEventArgs e) =>
        await RunFormatClockGenerationAsync(replaceQueue: true);

    private async Task RunFormatClockGenerationAsync(bool replaceQueue)
    {
        var clock = FormatClockCombo.SelectedItem as FormatClockDto;
        if (clock == null)
        {
            await LoadTier2DataAsync();
            clock = FormatClockCombo.SelectedItem as FormatClockDto;
            if (clock == null) return;
        }

        var result = await _client.GenerateFormatClockLogAsync(clock.Id, loadToQueue: true, replaceQueue: replaceQueue);
        if (result == null || !result.Ok)
        {
            SchedulerStatusSummaryText.Text = $"⚠ {result?.Message ?? "Failed to generate hour log."}";
            return;
        }

        SchedulerStatusSummaryText.Text = $"✔ {result.Message}";
        FooterStatusText.Text = $"✔ {result.Message}";
        UpdateQueueGrid(await _client.GetQueueAsync());
        await AdvancedPlaylistWidget.RefreshAsync();
    }

    private async Task<bool> SaveNowPlayingConfigInternalAsync()
    {
        var cfg = new NowPlayingExportConfigDto
        {
            Enabled = SettingNpEnabledCheck.IsChecked == true,
            SkipCommercials = SettingNpSkipAdsCheck.IsChecked == true,
            TextFilePath = SettingNpTextFileBox.Text.Trim(),
            JsonFilePath = SettingNpJsonFileBox.Text.Trim(),
            TextTemplate = SettingNpTemplateBox.Text.Trim(),
            WebhookEnabled = SettingNpWebhookCheck.IsChecked == true,
            WebhookUrl = SettingNpWebhookUrlBox.Text.Trim()
        };
        var res = await _client.SaveNowPlayingConfigWithResultAsync(cfg);
        NowPlayingStatusText.Text = res.Ok ? "✔ Saved Now-Playing Export settings." : $"⚠ Save failed: {res.Message}";
        FooterStatusText.Text = NowPlayingStatusText.Text;
        return res.Ok;
    }

    private async void SaveNowPlayingConfig_Click(object sender, RoutedEventArgs e)
    {
        await SaveNowPlayingConfigInternalAsync();
    }

    private async void TestNowPlayingExport_Click(object sender, RoutedEventArgs e)
    {
        if (!await SaveNowPlayingConfigInternalAsync()) return;
        var (ok, msg) = await _client.TestNowPlayingExportAsync();
        NowPlayingStatusText.Text = ok ? $"✔ {msg}" : $"⚠ {msg}";
        FooterStatusText.Text = NowPlayingStatusText.Text;
    }

    // ================= TIER 3: MAINTENANCE BACKUPS, INTEGRITY SCAN & GPIO BRIDGE =================
    private async void RunDatabaseBackupNow_Click(object sender, RoutedEventArgs e)
    {
        MaintenanceStatusSummaryText.Text = "Running SQLite WAL online backup...";
        var res = await _client.RunDatabaseBackupNowWithResultAsync();
        MaintenanceStatusSummaryText.Text = res.Ok && res.Data != null ? $"✔ {res.Data.Summary}" : $"⚠ Backup failed: {res.Message}";
        FooterStatusText.Text = MaintenanceStatusSummaryText.Text;
    }

    private async void RunMediaIntegrityScan_Click(object sender, RoutedEventArgs e)
    {
        MaintenanceStatusSummaryText.Text = "Scanning media library files on disk...";
        var res = await _client.RunMediaIntegrityScanWithResultAsync();
        MaintenanceStatusSummaryText.Text = res.Ok && res.Data != null ? $"✔ {res.Data.Summary}" : $"⚠ Integrity scan failed: {res.Message}";
        FooterStatusText.Text = MaintenanceStatusSummaryText.Text;
        await AdvancedLibraryWidget.RefreshAsync();
    }

    private async void TestGpioButton_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button btn || btn.Tag is not string rawTag) return;
        string[] parts = rawTag.Split(':', 2);
        string cmd = parts[0];
        string? target = parts.Length > 1 ? parts[1] : null;
        var res = await _client.TriggerGpioCommandWithResultAsync(cmd, target);
        GpioTestStatusText.Text = res.Data != null ? (res.Ok && res.Data.Ok ? $"✔ {res.Data.Message}" : $"⚠ {res.Data.Message}") : $"⚠ GPIO failed: {res.Message}";
        FooterStatusText.Text = GpioTestStatusText.Text;
    }

    // ================= AD SCHEDULING & KRYSTAL RTMS INTEGRATION CONSOLE =================
    private async Task RefreshRtmsAdsViewAsync()
    {
        try
        {
            SchedulesDataGrid.ItemsSource = await _client.GetSchedulesAsync();
            var todayEvents = await _client.GetScheduleEventsAsync();
            ScheduleEventsDataGrid.ItemsSource = todayEvents;
            RtmsTodayAdEventsGrid.ItemsSource = todayEvents;
        }
        catch { }
    }

    private void OpenRtmsLoginDialog_Click(object sender, RoutedEventArgs e)
    {
        var win = new Window
        {
            Title = "Connect & Sign In to Krystal RTMS",
            Width = 440,
            Height = 310,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            Owner = this,
            ResizeMode = ResizeMode.NoResize,
            Background = new SolidColorBrush(Color.FromRgb(15, 23, 42)),
            Foreground = Brushes.White
        };

        var sp = new StackPanel { Margin = new Thickness(16) };
        sp.Children.Add(new TextBlock { Text = "RTMS API Base URL:", Foreground = Brushes.LightGray, Margin = new Thickness(0, 0, 0, 3) });
        var urlBox = new TextBox { Text = string.IsNullOrWhiteSpace(SettingRtmsUrlBox?.Text) ? "http://127.0.0.1:8000/api" : SettingRtmsUrlBox.Text.Trim(), Background = new SolidColorBrush(Color.FromRgb(8, 12, 18)), Foreground = Brushes.White, Padding = new Thickness(8, 5, 8, 5), Margin = new Thickness(0, 0, 0, 10) };
        sp.Children.Add(urlBox);

        sp.Children.Add(new TextBlock { Text = "RTMS Staff Email:", Foreground = Brushes.LightGray, Margin = new Thickness(0, 0, 0, 3) });
        var emailBox = new TextBox { Text = "admin@krystal.fm", Background = new SolidColorBrush(Color.FromRgb(8, 12, 18)), Foreground = Brushes.White, Padding = new Thickness(8, 5, 8, 5), Margin = new Thickness(0, 0, 0, 10) };
        sp.Children.Add(emailBox);

        sp.Children.Add(new TextBlock { Text = "RTMS Password:", Foreground = Brushes.LightGray, Margin = new Thickness(0, 0, 0, 3) });
        var passBox = new PasswordBox { Background = new SolidColorBrush(Color.FromRgb(8, 12, 18)), Foreground = Brushes.White, Padding = new Thickness(8, 5, 8, 5), Margin = new Thickness(0, 0, 0, 14) };
        sp.Children.Add(passBox);

        var statusTxt = new TextBlock { Text = "", Foreground = new SolidColorBrush(Color.FromRgb(251, 191, 36)), FontSize = 11, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 0, 0, 8) };
        sp.Children.Add(statusTxt);

        var btns = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right };
        var connectBtn = new Button { Content = "🔐 Connect & Sync", Background = new SolidColorBrush(Color.FromRgb(22, 163, 74)), Foreground = Brushes.White, Padding = new Thickness(14, 6, 14, 6), Margin = new Thickness(0, 0, 8, 0), IsDefault = true };
        var cancelBtn = new Button { Content = "Cancel", Background = new SolidColorBrush(Color.FromRgb(30, 41, 59)), Foreground = Brushes.White, Padding = new Thickness(12, 6, 12, 6), IsCancel = true };
        connectBtn.Click += async (_, _) =>
        {
            connectBtn.IsEnabled = false;
            statusTxt.Text = "Authenticating with Krystal RTMS...";
            var (ok, msg) = await _client.LoginToRtmsAsync(urlBox.Text.Trim(), emailBox.Text.Trim(), passBox.Password);
            statusTxt.Text = msg;
            connectBtn.IsEnabled = true;
            if (ok)
            {
                RtmsDedicatedStatusText.Text = $"✔ {msg}";
                FooterStatusText.Text = $"✔ RTMS Connected: {msg}";
                await RefreshRtmsAdsViewAsync();
                win.Close();
            }
        };
        btns.Children.Add(connectBtn);
        btns.Children.Add(cancelBtn);
        sp.Children.Add(btns);
        win.Content = sp;
        win.ShowDialog();
    }

    private async void CreateAdCampaignDialog_Click(object sender, RoutedEventArgs e)
    {
        var allMedia = await _client.GetMediaAsync();
        var win = new Window
        {
            Title = "Schedule Commercial Ad Campaign (RTMS Priority-1 Protected)",
            Width = 480,
            Height = 460,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            Owner = this,
            ResizeMode = ResizeMode.NoResize,
            Background = new SolidColorBrush(Color.FromRgb(15, 23, 42)),
            Foreground = Brushes.White
        };

        var sp = new StackPanel { Margin = new Thickness(16) };
        TextBox AddField(string label, string def)
        {
            sp.Children.Add(new TextBlock { Text = label, Foreground = Brushes.LightGray, FontSize = 11, Margin = new Thickness(0, 0, 0, 2) });
            var tb = new TextBox { Text = def, Background = new SolidColorBrush(Color.FromRgb(8, 12, 18)), Foreground = Brushes.White, Padding = new Thickness(7, 4, 7, 4), Margin = new Thickness(0, 0, 0, 8) };
            sp.Children.Add(tb);
            return tb;
        }

        var clientBox = AddField("Client / Advertiser Name:", "Prime Commercial Client");
        var productBox = AddField("Campaign / Product Name:", "30s Prime Promo Spot");
        var contractBox = AddField("Contract #:", $"CNT-{DateTime.Now:MMddHHmm}");

        sp.Children.Add(new TextBlock { Text = "Commercial Audio Spot:", Foreground = Brushes.LightGray, FontSize = 11, Margin = new Thickness(0, 0, 0, 2) });
        var mediaCombo = new ComboBox { ItemsSource = allMedia, DisplayMemberPath = "Title", SelectedIndex = allMedia.Count > 0 ? 0 : -1, Margin = new Thickness(0, 0, 0, 8) };
        sp.Children.Add(mediaCombo);

        var hoursBox = AddField("Broadcast Time Belts (comma-separated HH:mm):", $"{DateTime.Now.AddMinutes(2):HH:mm}, {DateTime.Now.AddHours(1):HH}:00");

        var row = new System.Windows.Controls.Primitives.UniformGrid { Columns = 2, Margin = new Thickness(0, 0, 0, 8) };
        var startBox = new TextBox { Text = DateTime.Today.ToString("yyyy-MM-dd"), Background = new SolidColorBrush(Color.FromRgb(8, 12, 18)), Foreground = Brushes.White, Padding = new Thickness(7, 4, 7, 4), Margin = new Thickness(0, 0, 6, 0), ToolTip = "Start Date (yyyy-MM-dd)" };
        var endBox = new TextBox { Text = DateTime.Today.AddDays(30).ToString("yyyy-MM-dd"), Background = new SolidColorBrush(Color.FromRgb(8, 12, 18)), Foreground = Brushes.White, Padding = new Thickness(7, 4, 7, 4), ToolTip = "End Date (yyyy-MM-dd)" };
        row.Children.Add(startBox);
        row.Children.Add(endBox);
        sp.Children.Add(new TextBlock { Text = "Start Date / End Date (yyyy-MM-dd):", Foreground = Brushes.LightGray, FontSize = 11, Margin = new Thickness(0, 0, 0, 2) });
        sp.Children.Add(row);

        var prioBox = AddField("Priority (1 = Pod Leader / Break Opener, 2–10 = Follow-up):", "1");
        var errText = new TextBlock { Text = "", Foreground = new SolidColorBrush(Color.FromRgb(248, 113, 113)), FontSize = 11, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 0, 0, 8) };
        sp.Children.Add(errText);

        var btns = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right };
        var saveBtn = new Button { Content = "💾 Save & Materialize Campaign", Background = new SolidColorBrush(Color.FromRgb(217, 119, 6)), Foreground = Brushes.White, Padding = new Thickness(14, 6, 14, 6), Margin = new Thickness(0, 0, 8, 0), IsDefault = true };
        var cancelBtn = new Button { Content = "Cancel", Background = new SolidColorBrush(Color.FromRgb(30, 41, 59)), Foreground = Brushes.White, Padding = new Thickness(12, 6, 12, 6), IsCancel = true };
        saveBtn.Click += async (_, _) =>
        {
            if (mediaCombo.SelectedItem is not MediaItemDto spot)
            {
                errText.Text = "Please select a commercial audio spot.";
                return;
            }
            var hours = hoursBox.Text.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).ToList();
            if (hours.Count == 0)
            {
                errText.Text = "Enter at least one HH:mm broadcast time belt.";
                return;
            }
            int prio = int.TryParse(prioBox.Text.Trim(), out int p) ? Math.Clamp(p, 1, 10) : 2;
            var sch = new ScheduleDto
            {
                Id = $"SCH-AD-{Guid.NewGuid().ToString("N")[..8].ToUpperInvariant()}",
                Name = $"{clientBox.Text.Trim()} - {productBox.Text.Trim()}",
                ScheduleType = "Commercial",
                ClientName = clientBox.Text.Trim(),
                ProductName = productBox.Text.Trim(),
                ContractNumber = contractBox.Text.Trim(),
                MediaId = spot.Id,
                StartDate = startBox.Text.Trim(),
                EndDate = endBox.Text.Trim(),
                DaysOfWeek = new List<string> { "Mon", "Tue", "Wed", "Thu", "Fri", "Sat", "Sun" },
                HourPoints = hours,
                Priority = prio,
                GracePeriodSec = 900,
                InterruptPolicy = ScheduleInterruptPolicy.WaitForCurrentTrack,
                Status = "active"
            };
            var (ok, msg) = await _client.SaveValidatedScheduleAsync(sch);
            if (!ok)
            {
                errText.Text = msg;
                return;
            }
            RtmsDedicatedStatusText.Text = $"✔ {msg}";
            FooterStatusText.Text = $"✔ {msg}";
            await RefreshRtmsAdsViewAsync();
            win.Close();
        };
        btns.Children.Add(saveBtn);
        btns.Children.Add(cancelBtn);
        sp.Children.Add(btns);
        win.Content = sp;
        win.ShowDialog();
    }

    private async void DeleteSelectedSchedule_Click(object sender, RoutedEventArgs e)
    {
        if (SchedulesDataGrid.SelectedItem is not ScheduleDto sch) return;
        if (MessageBox.Show($"Delete ad campaign '{sch.Name}'?", "Confirm Delete", MessageBoxButton.YesNo, MessageBoxImage.Warning) != MessageBoxResult.Yes) return;
        var res = await _client.DeleteScheduleWithResultAsync(sch.Id);
        if (!res.Ok)
        {
            RtmsDedicatedStatusText.Text = $"⚠ Delete failed: {res.Message}";
            FooterStatusText.Text = RtmsDedicatedStatusText.Text;
            return;
        }
        await RefreshRtmsAdsViewAsync();
        RtmsDedicatedStatusText.Text = $"✔ Deleted ad campaign '{sch.Name}'.";
        FooterStatusText.Text = RtmsDedicatedStatusText.Text;
    }

    private async void MaterializeTodayAds_Click(object sender, RoutedEventArgs e)
    {
        var res = await _client.MaterializeTodayScheduleEventsWithResultAsync();
        if (!res.Ok || res.Data == null)
        {
            RtmsDedicatedStatusText.Text = $"⚠ Failed to materialize ad slots: {res.Message}";
            FooterStatusText.Text = RtmsDedicatedStatusText.Text;
            return;
        }
        RtmsTodayAdEventsGrid.ItemsSource = res.Data;
        ScheduleEventsDataGrid.ItemsSource = res.Data;
        RtmsDedicatedStatusText.Text = $"✔ Materialized {res.Data.Count} scheduled ad slot(s) for today.";
        FooterStatusText.Text = RtmsDedicatedStatusText.Text;
    }

    private async void FireSelectedAdEventNext_Click(object sender, RoutedEventArgs e)
    {
        if (RtmsTodayAdEventsGrid.SelectedItem is not ScheduleEventDto ev) return;
        var (ok, msg) = await _client.QueueScheduledAdEventNextAsync(ev.Id);
        RtmsDedicatedStatusText.Text = ok ? $"✔ {msg}" : $"⚠ {msg}";
        FooterStatusText.Text = RtmsDedicatedStatusText.Text;
        if (ok)
        {
            UpdateQueueGrid(await _client.GetQueueAsync());
            await RefreshRtmsAdsViewAsync();
        }
    }

    private bool _isClosingConfirmed;

    private async void Window_Closing(object sender, System.ComponentModel.CancelEventArgs e)
    {
        if (_isClosingConfirmed)
        {
            _clockTimer.Stop();
            return;
        }

        // Avoid interactive dialog during automated screenshot capture runs
        string[] args = Environment.GetCommandLineArgs();
        if (args.Any(a => a.StartsWith("--capture-", StringComparison.OrdinalIgnoreCase)))
        {
            _isClosingConfirmed = true;
            _clockTimer.Stop();
            return;
        }

        // Respect saved CloseAction / AskOnClose setting
        string closeAction = (SettingCloseActionCombo?.SelectedItem as ComboBoxItem)?.Tag?.ToString() ?? "Ask";
        bool askOnClose = SettingAskOnCloseCheck?.IsChecked != false && string.Equals(closeAction, "Ask", StringComparison.OrdinalIgnoreCase);

        bool stopServiceAndAudio;
        if (!askOnClose)
        {
            stopServiceAndAudio = string.Equals(closeAction, "StopAllAndExit", StringComparison.OrdinalIgnoreCase);
        }
        else
        {
            var choice = MessageBox.Show(
                "Close Krystal Playout Studio UI?\n\n" +
                "• Click NO (Recommended) to close ONLY this window while 24/7 On-Air Broadcast Playback continues uninterrupted in the background service.\n" +
                "• Click YES to STOP all on-air audio and shut down the Background Service.\n" +
                "• Click CANCEL to stay in Krystal Playout Studio.",
                "Exit Krystal Playout Studio",
                MessageBoxButton.YesNoCancel,
                MessageBoxImage.Warning,
                MessageBoxResult.No);

            if (choice == MessageBoxResult.Cancel)
            {
                e.Cancel = true;
                return;
            }

            stopServiceAndAudio = choice == MessageBoxResult.Yes;
        }

        // Cancel synchronous close so we can run async shutdown off the UI thread without deadlocking WPF's SynchronizationContext
        e.Cancel = true;
        _isClosingConfirmed = true;
        _clockTimer.Stop();
        Hide();

        // Detach SignalR callbacks so no UI invokes fire during teardown
        _client.TelemetryReceived -= OnTelemetryReceived;
        _client.QueueReceived -= OnQueueReceived;
        _client.PlaybackLogged -= OnPlaybackLogged;
        _client.DomainStateChanged -= OnDomainStateChanged;
        _client.ConnectionStateChanged -= OnConnectionStateChanged;

        await Task.Run(async () =>
        {
            if (stopServiceAndAudio)
            {
                try
                {
                    await Task.WhenAny(
                        Task.Run(async () =>
                        {
                            try { await _client.StopAsync(0).ConfigureAwait(false); } catch { }
                            try { await _client.StopAllCartsAsync().ConfigureAwait(false); } catch { }
                            try { await _client.StopPrelistenAsync().ConfigureAwait(false); } catch { }
                            try { await _client.ShutdownServiceAsync().ConfigureAwait(false); } catch { }
                        }),
                        Task.Delay(2500)).ConfigureAwait(false);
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

            try
            {
                await Task.WhenAny(_client.DisposeAsync().AsTask(), Task.Delay(800)).ConfigureAwait(false);
            }
            catch { }
        });

        Application.Current.Shutdown();
    }
}
