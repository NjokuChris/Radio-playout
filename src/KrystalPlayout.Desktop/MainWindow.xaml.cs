using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using KrystalPlayout.Shared;

namespace KrystalPlayout.Desktop;

/// <summary>
/// Thin Broadcast Studio Workstation Shell.
/// Owns top on-air studio status chrome, bottom navigation dock, PFL panel toggle, global hotkeys,
/// lifecycle close dialog, and coordinates modular operator controls via the shared StudioStateStore.
/// </summary>
public partial class MainWindow : Window
{
    private readonly StudioServiceClient _client;
    private readonly StudioStateStore _stateStore;
    private readonly WorkspacePreferencesStore _workspacePrefs;
    private readonly DispatcherTimer _clockTimer;

    private OperatingMode _currentMode = OperatingMode.Automated;
    private bool _liveInputActive;
    private bool _rightDockExpanded;
    private bool _isClosingConfirmed;
    private bool _hasExplicitApiUrl;
    private string _cartHotkeyModifier = "None";
    private bool _cartPlayOnlyOneAtATime;
    private PlaybackTelemetryDto? _pendingShellTelemetry;
    private int _shellTelemetryDispatchPending;

    private static SolidColorBrush CreateFrozenShellBrush(byte r, byte g, byte b)
    {
        var bsh = new SolidColorBrush(Color.FromRgb(r, g, b));
        bsh.Freeze();
        return bsh;
    }

    private static readonly SolidColorBrush BrushShellOnline = CreateFrozenShellBrush(0, 230, 118);
    private static readonly SolidColorBrush BrushShellReconnect = CreateFrozenShellBrush(255, 179, 0);
    private static readonly SolidColorBrush BrushShellOnAirBg = CreateFrozenShellBrush(211, 47, 47);
    private static readonly SolidColorBrush BrushShellOnAirBorder = CreateFrozenShellBrush(255, 82, 82);
    private static readonly SolidColorBrush BrushShellPausedBg = CreateFrozenShellBrush(245, 124, 0);
    private static readonly SolidColorBrush BrushShellPausedBorder = CreateFrozenShellBrush(255, 183, 77);
    private static readonly SolidColorBrush BrushShellStandbyBg = CreateFrozenShellBrush(30, 41, 59);
    private static readonly SolidColorBrush BrushShellStandbyBorder = CreateFrozenShellBrush(71, 85, 105);
    private static readonly SolidColorBrush BrushShellStandbyDot = CreateFrozenShellBrush(148, 163, 184);
    private static readonly SolidColorBrush BrushShellStandbyText = CreateFrozenShellBrush(203, 213, 225);
    private static readonly SolidColorBrush BrushShellAutoBg = CreateFrozenShellBrush(0, 200, 83);
    private static readonly SolidColorBrush BrushShellOutWarnFg = CreateFrozenShellBrush(253, 224, 71);
    private static readonly SolidColorBrush BrushShellOutWarnBg = CreateFrozenShellBrush(69, 26, 3);
    private static readonly SolidColorBrush BrushShellOutWarnBorder = CreateFrozenShellBrush(245, 158, 11);
    private static readonly SolidColorBrush BrushShellOutOkBg = CreateFrozenShellBrush(19, 29, 43);
    private static readonly SolidColorBrush BrushShellOutOkBorder = CreateFrozenShellBrush(36, 49, 69);
    private static readonly SolidColorBrush BrushShellErrFg = CreateFrozenShellBrush(248, 113, 113);

    public MainWindow() : this(null, null) { }

    internal MainWindow(string? customApiUrl, string? customPrefsPath)
    {
        InitializeComponent();

        _workspacePrefs = new WorkspacePreferencesStore(customPrefsPath);
        string apiUrl = "http://127.0.0.1:5188";
        if (!string.IsNullOrWhiteSpace(customApiUrl))
        {
            apiUrl = customApiUrl.Trim();
            _hasExplicitApiUrl = true;
        }
        else
        {
            var args = Environment.GetCommandLineArgs();
            int apiUrlIdx = Array.FindIndex(args, a => string.Equals(a, "--api-url", StringComparison.OrdinalIgnoreCase));
            if (apiUrlIdx >= 0 && apiUrlIdx + 1 < args.Length && !string.IsNullOrWhiteSpace(args[apiUrlIdx + 1]))
            {
                apiUrl = args[apiUrlIdx + 1].Trim();
                _hasExplicitApiUrl = true;
            }
        }

        _client = new StudioServiceClient(apiUrl);
        _stateStore = new StudioStateStore(_client);

        PflCueDeckPanel.IsVisibleChanged += (_, _) => UpdatePflToggleLabel();
        ApplyWorkspacePreferencesUi();
        WireStateStoreAndModuleEvents();

        _clockTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(250) };
        _clockTimer.Tick += (_, _) =>
        {
            var now = _stateStore.GetStationNow();
            WallClockText.Text = now.ToString("HH:mm:ss");
            WallDateText.Text = now.ToString("ddd, dd MMM yyyy").ToUpperInvariant();
        };
        _clockTimer.Start();

        Loaded += MainWindow_Loaded;
        PreviewKeyDown += MainWindow_PreviewKeyDown;
    }

    protected override void OnSourceInitialized(EventArgs e)
    {
        base.OnSourceInitialized(e);
        ApplyStartupViewportFit();
    }

    private void ApplyStartupViewportFit()
    {
        if (Left <= -10000 || Top <= -10000)
            return;
        if (Environment.GetCommandLineArgs().Any(a => a.StartsWith("--capture-", StringComparison.OrdinalIgnoreCase)))
            return;

        var workArea = SystemParameters.WorkArea;
        if (workArea.Width <= 0 || workArea.Height <= 0)
            return;

        var fitted = ComputeStartupWindowBounds(workArea, Width, Height, MinWidth, MinHeight);
        Width = fitted.Width;
        Height = fitted.Height;
        Left = fitted.Left;
        Top = fitted.Top;
        if (fitted.ShouldMaximize)
            WindowState = WindowState.Maximized;
    }

    internal static (double Width, double Height, double Left, double Top, bool ShouldMaximize) ComputeStartupWindowBounds(
        Rect workArea, double desiredWidth, double desiredHeight, double minWidth = 960, double minHeight = 580)
    {
        double maxW = Math.Max(400, workArea.Width - 24);
        double maxH = Math.Max(360, workArea.Height - 24);
        double effMinW = Math.Min(minWidth, maxW);
        double effMinH = Math.Min(minHeight, maxH);

        double w = Math.Clamp(double.IsNaN(desiredWidth) ? 1280 : desiredWidth, effMinW, maxW);
        double h = Math.Clamp(double.IsNaN(desiredHeight) ? 720 : desiredHeight, effMinH, maxH);
        double left = workArea.Left + Math.Max(0, (workArea.Width - w) / 2.0);
        double top = workArea.Top + Math.Max(0, (workArea.Height - h) / 2.0);
        return (w, h, left, top, true);
    }

    private void WireStateStoreAndModuleEvents()
    {
        _stateStore.TelemetryChanged += telemetry =>
        {
            Volatile.Write(ref _pendingShellTelemetry, telemetry);
            if (Interlocked.Exchange(ref _shellTelemetryDispatchPending, 1) == 0)
            {
                Dispatcher.BeginInvoke(DispatcherPriority.Render, () =>
                {
                    Interlocked.Exchange(ref _shellTelemetryDispatchPending, 0);
                    var latest = Interlocked.Exchange(ref _pendingShellTelemetry, null);
                    if (latest != null)
                        UpdateShellTelemetryUi(latest);
                });
            }
        };
        _stateStore.MediaLibraryChanged += media => Dispatcher.InvokeAsync(() =>
        {
            if (_stateStore.SelectedLibraryAsset != null)
            {
                var updated = media.FirstOrDefault(m => m.Id == _stateStore.SelectedLibraryAsset.Id);
                if (!ReferenceEquals(updated, _stateStore.SelectedLibraryAsset))
                    _stateStore.SetSelectedLibraryAsset(updated);
            }
        });
        _stateStore.TimeAnnouncerConfigChanged += cfg => Dispatcher.InvokeAsync(() =>
        {
            if (!string.IsNullOrWhiteSpace(cfg.LastAnnouncedSlot))
                LastTimeAnnouncementText.Text = $"Last: {cfg.LastAnnouncedSlot}";
        });
        _stateStore.StationNameChanged += stationName => Dispatcher.InvokeAsync(() =>
        {
            StationIdentityText.Text = stationName.ToUpperInvariant();
        });
        _stateStore.StationLogoChanged += logoBase64 => Dispatcher.InvokeAsync(() =>
        {
            ApplyStationLogoVisual(logoBase64);
        });
        _stateStore.ConnectionStateChanged += connected => Dispatcher.InvokeAsync(() => OnConnectionStateChanged(connected));
        _stateStore.DomainStateChanged += change => Dispatcher.InvokeAsync(async () => await HandleDomainRefreshAsync(change));
        _stateStore.StatusErrorOccurred += msg => Dispatcher.BeginInvoke(() => SetFooterStatus($"⚠ {msg}", isError: true));
        _stateStore.GlobalModesChanged += (_, _) => Dispatcher.InvokeAsync(UpdateGlobalModeVisuals);
        _stateStore.OperatorSessionChanged += (username, displayName, role) => Dispatcher.InvokeAsync(() =>
        {
            if (OperatorSessionBtn != null)
            {
                OperatorSessionBtn.Content = username;
                OperatorSessionBtn.ToolTip = $"Signed in as {displayName} ({role}) — click to switch operator";
            }
        });

        // Attach shared store to extracted modular widgets
        StudioStackWidget.AttachStateStore(_stateStore);
        AdvancedPlaylistWidget.AttachStateStore(_stateStore);
        StudioCartwallWidget.AttachStateStore(_stateStore);
        StudioAudioEditorWidget.AttachStateStore(_stateStore);
        StudioVoiceTrackerWidget.AttachStateStore(_stateStore);
        PflCueDeckPanel.AttachStateStore(_stateStore);
        StudioSchedulerWidget.AttachStateStore(_stateStore);
        StudioRtmsAdsWidget.AttachStateStore(_stateStore);
        StudioLogsWidget.AttachStateStore(_stateStore);
        StudioAudioDiagnosticsWidget.AttachStateStore(_stateStore);
        StudioSettingsWidget.AttachStateStore(_stateStore);
        StudioStationPlaylistsWidget.AttachStateStore(_stateStore);
        UniversalMediaLibrary.AttachStateStore(_stateStore);

        // Cross-module coordinator callbacks
        StudioStackWidget.CueMediaRequested += (mediaId, startMs) => PflCueDeckPanel.TogglePrelistenMediaAsync(mediaId, startMs);
        StudioStackWidget.ExternalFilesDropRequested += async (paths, enqueue) => await UniversalMediaLibrary.ImportPathsAsync(paths, enqueueAfterImport: enqueue);
        StudioStackWidget.StatusMessageChanged += msg => SetFooterStatus(msg);
        StudioStackWidget.CancelModesRequested += () => _stateStore.SetGlobalModes(false, false);

        StudioCartwallWidget.InsertAssetSelected += asset => _stateStore.SetSelectedLibraryAsset(asset);
        StudioCartwallWidget.WorkflowRequested += ExecuteCartwallWorkflowAsync;
        StudioCartwallWidget.CueFileRequested += (fp, title, dur) => PflCueDeckPanel.StartPrelistenFileAsync(fp, title, dur);

        StudioAudioEditorWidget.AssetSaved += saved =>
        {
            _ = UniversalMediaLibrary.RefreshAsync();
            SetFooterStatus($"✔ Saved '{saved.Title}' ({saved.MediaNumber}) to Media Library.");
        };
        StudioAudioEditorWidget.WaveformEditorRequested += asset => UniversalMediaLibrary.OpenWaveformEditorForAsset(asset);

        StudioVoiceTrackerWidget.VoiceTrackSaved += session =>
        {
            _ = UniversalMediaLibrary.RefreshAsync();
            SetFooterStatus($"✔ Successfully saved VT entry '{session.Title}' (v{session.ActiveVersionNumber}).");
        };
        StudioVoiceTrackerWidget.StatusMessageChanged += msg => SetFooterStatus(msg);
        StudioVoiceTrackerWidget.EmbeddedCartWorkflowRequested += ExecuteCartwallWorkflowAsync;
        StudioVoiceTrackerWidget.CueFileRequested += (fp, title, dur) => PflCueDeckPanel.StartPrelistenFileAsync(fp, title, dur);

        AdvancedPlaylistWidget.EditVoiceTrackRequested += async vtItem =>
        {
            NavVoiceTrackerRadio.IsChecked = true;
            await StudioVoiceTrackerWidget.LoadVoiceTrackEntryAsync(vtItem.Id, _stateStore.LiveQueue.ToList());
        };
        AdvancedPlaylistWidget.ExternalFilesDropped += async paths => await UniversalMediaLibrary.ImportPathsAsync(paths, enqueueAfterImport: true);
        AdvancedPlaylistWidget.CueMediaRequested += mediaId => PflCueDeckPanel.TogglePrelistenMediaAsync(mediaId);
        AdvancedPlaylistWidget.ManagePlaylistsRequested += () => NavPlaylistsRadio.IsChecked = true;

        PflCueDeckPanel.StatusMessageChanged += msg => SetFooterStatus(msg);
        StudioSchedulerWidget.StatusMessageChanged += msg => SetFooterStatus(msg);
        StudioSchedulerWidget.FormatClockAppliedToQueue += () => _ = _stateStore.RefreshQueueAsync();

        StudioRtmsAdsWidget.RtmsBaseUrlProvider = () => StudioSettingsWidget.RtmsBaseUrl;
        StudioRtmsAdsWidget.StatusMessageChanged += msg => SetFooterStatus(msg);

        StudioLogsWidget.StatusMessageChanged += msg => SetFooterStatus(msg);
        StudioAudioDiagnosticsWidget.StatusMessageChanged += msg => SetFooterStatus(msg);
        StudioAudioDiagnosticsWidget.FullRefreshRequested += RefreshAllShellDataAsync;

        StudioSettingsWidget.StatusMessageChanged += msg => SetFooterStatus(msg);
        StudioSettingsWidget.CartHotkeySettingsLoaded += (mod, singleCart) =>
        {
            _cartHotkeyModifier = mod;
            _cartPlayOnlyOneAtATime = singleCart;
        };
        StudioSettingsWidget.RtmsSyncRequested += () => StudioRtmsAdsWidget.SyncRtmsAsync();
        StudioSettingsWidget.FullRefreshRequested += RefreshAllShellDataAsync;
        StudioSettingsWidget.WorkspaceDensityChanged += d => SetWorkspaceDensity(d, persist: true);

        UniversalMediaLibrary.PrimarySelectedAssetChanged += asset => _stateStore.SetSelectedLibraryAsset(asset);
        UniversalMediaLibrary.CueAssetRequested += asset => PflCueDeckPanel.TogglePrelistenMediaAsync(asset.Id);
        UniversalMediaLibrary.AddToSelectedPlaylistRequested += StudioStationPlaylistsWidget.AddMediaBatchToSelectedPlaylistAsync;
        UniversalMediaLibrary.StatusMessageChanged += msg => SetFooterStatus(msg);
        UniversalMediaLibrary.LibraryMutated += () => _ = _stateStore.RefreshMediaAsync();
        UniversalMediaLibrary.OpenNewInAudioEditorRequested += async assetType =>
        {
            NavAudioEditorRadio.IsChecked = true;
            await StudioAudioEditorWidget.StartNewAssetAsync(assetType);
        };
        UniversalMediaLibrary.OpenFullEditInAudioEditorRequested += async asset =>
        {
            NavAudioEditorRadio.IsChecked = true;
            await StudioAudioEditorWidget.LoadExistingAssetAsync(asset.Id);
        };

        StudioStationPlaylistsWidget.ImportCategoryProvider = () => UniversalMediaLibrary.GetSelectedImportCategory();
        StudioStationPlaylistsWidget.CueMediaRequested += (mediaId, startMs) => PflCueDeckPanel.TogglePrelistenMediaAsync(mediaId, startMs);
        StudioStationPlaylistsWidget.PlaylistLoadedToOnAir += () =>
        {
            _ = _stateStore.RefreshQueueAsync();
            Dispatcher.BeginInvoke(() => NavStudioRadio.IsChecked = true);
        };
        StudioStationPlaylistsWidget.StatusMessageChanged += msg => SetFooterStatus(msg);
    }

    private void ApplyStationLogoVisual(string? logoBase64)
    {
        var img = StudioUiHelpers.TryDecodeBase64Bitmap(logoBase64) ?? StudioUiHelpers.GetDefaultStationLogoImage();
        if (img != null && StationLogoImage != null)
        {
            StationLogoImage.Source = img;
            Icon = img;
        }
    }

    private void MainWindow_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.F && (Keyboard.Modifiers & ModifierKeys.Control) == ModifierKeys.Control)
        {
            NavLibraryRadio.IsChecked = true;
            UniversalMediaLibrary?.FocusSearchBox();
            e.Handled = true;
        }
    }

    private async void MainWindow_Loaded(object sender, RoutedEventArgs e)
    {
        bool connected = await _client.ConnectAsync();
        if (!connected && !_hasExplicitApiUrl)
        {
            await TryEnsureBackgroundServiceProcessRunningAsync(_client);
            connected = await _client.ConnectAsync();
        }

        await RefreshAllShellDataAsync();

        await UniversalMediaLibrary.RefreshAsync();
        await StudioCartwallWidget.RefreshAsync();
        await StudioAudioEditorWidget.RefreshEnvironmentAsync();

        await StudioScreenshotHarness.TryRunIfRequestedAsync(
            this,
            _stateStore,
            Environment.GetCommandLineArgs(),
            ActivateCaptureModuleAsync);
    }

    private async Task ActivateCaptureModuleAsync(string flag)
    {
        switch (flag.ToLowerInvariant())
        {
            case "--capture-playlist-widget":
                ViewRightStudioDock.Visibility = Visibility.Collapsed;
                ViewPlaylistManager.Visibility = Visibility.Visible;
                AdvancedPlaylistWidget.Visibility = Visibility.Visible;
                AdvancedPlaylistWidget.ShowLivePlaylistTab();
                break;
            case "--capture-library-widget":
                ViewRightStudioDock.Visibility = Visibility.Collapsed;
                ViewAudioLibrary.Visibility = Visibility.Visible;
                UniversalMediaLibrary.SetViewMode(true);
                await UniversalMediaLibrary.RefreshAsync();
                break;
            case "--capture-cartwall-widget":
                NavCartwallRadio.IsChecked = true;
                await StudioCartwallWidget.RefreshAsync();
                break;
            case "--capture-audio-editor":
                NavAudioEditorRadio.IsChecked = true;
                var media = await _client.GetMediaAsync();
                if (media.Count > 0) await StudioAudioEditorWidget.LoadExistingAssetAsync(media[0].Id);
                else await StudioAudioEditorWidget.StartNewAssetAsync(MediaAssetType.StandardAudio);
                break;
            case "--capture-voice-tracker":
                NavVoiceTrackerRadio.IsChecked = true;
                var q = await _client.GetQueueAsync();
                var vt = q.FirstOrDefault(x => x.IsVoiceTrack);
                if (vt == null && q.Count >= 2)
                {
                    var allMedia = await _client.GetMediaAsync();
                    if (allMedia.Count > 0)
                    {
                        await _client.InsertMediaAtPositionAsync(allMedia[0].Id, 1, PlaybackSourceType.LiveAssistManual, isVoiceTrack: true, linkedPrevMediaId: q[0].MediaId, linkedNextMediaId: q[1].MediaId, addedBy: "VT_CAPTURE");
                        q = await _client.GetQueueAsync();
                        vt = q.FirstOrDefault(x => x.IsVoiceTrack);
                    }
                }
                if (vt != null) await StudioVoiceTrackerWidget.LoadVoiceTrackEntryAsync(vt.Id, q);
                break;
            default:
                if (flag.StartsWith("--smoke-suite:", StringComparison.OrdinalIgnoreCase))
                {
                    string smokeOutDir = flag["--smoke-suite:".Length..];
                    await RunInteractiveSmokeSuiteAsync(smokeOutDir);
                }
                break;
        }
    }

    private async Task RunInteractiveSmokeSuiteAsync(string outputDir)
    {
        Directory.CreateDirectory(outputDir);
        var checks = new List<string>();
        bool allPassed = true;

        async Task VerifyStepAsync(string stepName, Action activate, FrameworkElement target, string pngName)
        {
            activate();
            await StudioScreenshotHarness.CaptureSingleViewPngAsync(this, Path.Combine(outputDir, pngName));
            bool ok = target.Visibility == Visibility.Visible && target.ActualWidth > 50 && target.ActualHeight > 50;
            if (!ok) allPassed = false;
            checks.Add($"{(ok ? "PASS" : "FAIL")} | {stepName,-32} | Visible={target.Visibility} | Size={target.ActualWidth:F0}x{target.ActualHeight:F0} | Img={pngName}");
        }

        // Wait briefly for initial SignalR hydration if still settling
        for (int i = 0; i < 15 && !_stateStore.IsConnected; i++)
            await Task.Delay(100);

        checks.Add($"INFO | Connected={_stateStore.IsConnected} | Media={_stateStore.MediaLibrary.Count} | Queue={_stateStore.LiveQueue.Count} | Playlists={_stateStore.StudioPlaylists.Count} | Schedules={_stateStore.Schedules.Count} | Devices={_stateStore.AudioDevices.Count}");

        // 1. On-Air Studio + PFL toggle ON
        await VerifyStepAsync("OnAir + Stack + PFL", () =>
        {
            NavStudioRadio.IsChecked = true;
            if (PflCueDeckPanel.Visibility != Visibility.Visible)
                TogglePflDeckButton_Click(this, new RoutedEventArgs());
        }, PflCueDeckPanel, "01_onair_with_pfl.png");

        bool stackOk = StudioStackWidget.Visibility == Visibility.Visible && StudioStackWidget.ActualWidth > 200;
        if (!stackOk) allPassed = false;
        checks.Add($"{(stackOk ? "PASS" : "FAIL")} | {"BroadcastStackWidget",-32} | Visible={StudioStackWidget.Visibility} | Size={StudioStackWidget.ActualWidth:F0}x{StudioStackWidget.ActualHeight:F0}");

        // Toggle PFL back OFF & check Expand/Split toggle & Compact Density
        TogglePflDeckButton_Click(this, new RoutedEventArgs());
        bool pflClosedOk = PflCueDeckPanel.Visibility == Visibility.Collapsed;
        if (!pflClosedOk) allPassed = false;
        checks.Add($"{(pflClosedOk ? "PASS" : "FAIL")} | {"PflDeckToggleClose",-32} | Visible={PflCueDeckPanel.Visibility}");

        await VerifyStepAsync("Hero + Compact Density", () =>
        {
            SetWorkspaceDensity(WorkspaceDensity.Compact, persist: false);
            NavStudioRadio.IsChecked = true;
        }, StudioStackWidget, "01b_compact_density.png");
        SetWorkspaceDensity(WorkspaceDensity.Standard, persist: false);

        // 2. Universal Media Browser (Tiles & Table views)
        await VerifyStepAsync("Library (Tiles)", () => { NavLibraryRadio.IsChecked = true; UniversalMediaLibrary.SetViewMode(true); }, UniversalMediaLibrary, "02_library_widget.png");
        await VerifyStepAsync("Library (Table)", () => UniversalMediaLibrary.SetViewMode(false), UniversalMediaLibrary, "03_media_vault.png");
        UniversalMediaLibrary.SetViewMode(true);

        // 3. On-Air Live Air Log & Separated Saved Station Playlists workspace
        await VerifyStepAsync("On-Air (Live Air Log)", () => { NavStudioRadio.IsChecked = true; AdvancedPlaylistWidget.ShowLivePlaylistTab(); }, AdvancedPlaylistWidget, "04_playlists_live.png");
        await VerifyStepAsync("Playlists (Saved Templates)", () => NavPlaylistsRadio.IsChecked = true, StudioStationPlaylistsWidget, "05_station_playlists.png");

        // 4-10. Remaining extracted and hosted modules
        await VerifyStepAsync("Cartwall", () => NavCartwallRadio.IsChecked = true, StudioCartwallWidget, "06_cartwall.png");
        await VerifyStepAsync("Audio Editor", () => NavAudioEditorRadio.IsChecked = true, StudioAudioEditorWidget, "07_audio_editor.png");
        await VerifyStepAsync("Voice Tracker", () => NavVoiceTrackerRadio.IsChecked = true, StudioVoiceTrackerWidget, "08_voice_tracker.png");
        await VerifyStepAsync("Scheduler & Format Clocks", () => NavSchedulerRadio.IsChecked = true, StudioSchedulerWidget, "09_scheduler.png");
        await VerifyStepAsync("RTMS Advertising", () => NavRtmsRadio.IsChecked = true, StudioRtmsAdsWidget, "10_rtms_ads.png");
        await VerifyStepAsync("Activity & Playback Logs", () => NavLogsRadio.IsChecked = true, StudioLogsWidget, "11_logs.png");
        await VerifyStepAsync("Playback Logs (RTMS & Station TZ)", () => StudioLogsWidget.ActivatePlaybackLogsTab(), StudioLogsWidget, "11b_playback_logs.png");
        await VerifyStepAsync("Audio Devices & Diagnostics", () => NavDiagnosticsRadio.IsChecked = true, StudioAudioDiagnosticsWidget, "12_devices.png");
        await VerifyStepAsync("Settings (Categorized)", () => NavSettingsRadio.IsChecked = true, StudioSettingsWidget, "13_settings.png");

        // Expand/Split restore check
        ToggleExpandRightDock_Click(this, new RoutedEventArgs());
        bool expandOk = LeftOnAirColumn.Width.Value == 0;
        ToggleExpandRightDock_Click(this, new RoutedEventArgs());
        bool splitOk = LeftOnAirColumn.Width.Value > 0 && ToggleExpandRightDockLabel.Text == "Expand";
        if (!expandOk || !splitOk) allPassed = false;
        checks.Add($"{(expandOk && splitOk ? "PASS" : "FAIL")} | {"ExpandSplitDockToggle",-32} | ExpandOk={expandOk} | SplitRestoreOk={splitOk}");

        checks.Add($"RESULT={(allPassed ? "PASS" : "FAIL")}");
        await File.WriteAllLinesAsync(Path.Combine(outputDir, "smoke_report.txt"), checks);
        _isClosingConfirmed = true;
        if (!allPassed) Environment.ExitCode = 2;
    }

    private async Task RefreshAllShellDataAsync()
    {
        try
        {
            await _stateStore.RefreshAllAsync();
            await StudioSettingsWidget.LoadSettingsAsync();
            SetFooterStatus("Connected to KrystalPlayoutService (http://127.0.0.1:5188) • Independent Background Audio Engine Active");
        }
        catch (Exception ex)
        {
            SetFooterStatus($"Waiting for KrystalPlayoutService ({ex.Message})", isError: true);
        }
    }

    private async Task HandleDomainRefreshAsync(DomainStateChangedDto change)
    {
        try
        {
            switch (change.Domain.ToLowerInvariant())
            {
                case "cartwall":
                case "playlists":
                case "voicetracks":
                    // Synchronized via StudioStateStore
                    break;
                case "reconnect":
                    await RefreshAllShellDataAsync();
                    await UniversalMediaLibrary.RefreshAsync();
                    await StudioCartwallWidget.RefreshAsync();
                    await StudioAudioEditorWidget.RefreshEnvironmentAsync();
                    SetFooterStatus("✔ Reconnected to KrystalPlayoutService — full studio state synchronized.");
                    break;
            }
        }
        catch { }
    }

    private void OnConnectionStateChanged(bool connected)
    {
        ServiceConnStatusText.Text = connected ? "SVC: ONLINE" : "SVC: RECONNECTING";
        var brush = connected ? BrushShellOnline : BrushShellReconnect;
        ServiceConnStatusText.Foreground = brush;
        ServiceHealthDot.Fill = brush;
        SetFooterStatus(connected
            ? "Connected to KrystalPlayoutService (http://127.0.0.1:5188) • Independent Background Audio Engine Active"
            : "Reconnecting to KrystalPlayoutService...");
    }

    private void UpdateShellTelemetryUi(PlaybackTelemetryDto t)
    {
        _currentMode = t.OperatingMode;
        _liveInputActive = t.IsLiveInputActive;

        bool hasActiveCarts = t.ActiveCarts is { Count: > 0 };
        bool isMainDeckPlaying = t.Status is PlaybackStatus.Playing or PlaybackStatus.Crossfading;
        bool isActivelyOnAir = isMainDeckPlaying || t.IsLiveInputActive || hasActiveCarts;

        if (isActivelyOnAir)
        {
            OnAirBadgeBorder.Background = BrushShellOnAirBg;
            OnAirBadgeBorder.BorderBrush = BrushShellOnAirBorder;
            OnAirStatusDot.Fill = Brushes.White;
            OnAirBadgeText.Text = t.IsLiveInputActive
                ? "ON AIR • LIVE MIC"
                : (!isMainDeckPlaying && hasActiveCarts ? "ON AIR • CARTWALL" : "ON AIR");
            OnAirBadgeText.Foreground = Brushes.White;
        }
        else if (t.Status == PlaybackStatus.Paused)
        {
            OnAirBadgeBorder.Background = BrushShellPausedBg;
            OnAirBadgeBorder.BorderBrush = BrushShellPausedBorder;
            OnAirStatusDot.Fill = Brushes.White;
            OnAirBadgeText.Text = "PAUSED";
            OnAirBadgeText.Foreground = Brushes.White;
        }
        else
        {
            OnAirBadgeBorder.Background = BrushShellStandbyBg;
            OnAirBadgeBorder.BorderBrush = BrushShellStandbyBorder;
            OnAirStatusDot.Fill = BrushShellStandbyDot;
            OnAirBadgeText.Text = "STANDBY (OFF AIR)";
            OnAirBadgeText.Foreground = BrushShellStandbyText;
        }

        if (t.OperatingMode == OperatingMode.Automated)
        {
            ModeBadgeBorder.Background = BrushShellAutoBg;
            ModeBadgeText.Text = "AUTOMATIC";
            ToggleModeButton.Content = "⇄ MANUAL";
        }
        else
        {
            ModeBadgeBorder.Background = BrushShellReconnect;
            ModeBadgeText.Text = "MANUAL";
            ToggleModeButton.Content = "⇄ AUTOMATIC";
        }

        LiveInputButton.Content = t.IsLiveInputActive ? "MIC: ON AIR" : "MIC: OFF";
        LiveInputButton.Background = t.IsLiveInputActive ? BrushShellOnAirBg : BrushShellStandbyBg;

        LeftVuBar.Value = Math.Clamp((t.LeftLevelDb + 60.0) / 60.0 * 100.0, 0, 100);
        RightVuBar.Value = Math.Clamp((t.RightLevelDb + 60.0) / 60.0 * 100.0, 0, 100);
        LeftVuText.Text = $"{t.LeftLevelDb:F0} dB";
        RightVuText.Text = $"{t.RightLevelDb:F0} dB";

        bool isVirtualFallback = t.IsUsingBackupOutput || t.ActiveOutputDevice.Contains("Virtual", StringComparison.OrdinalIgnoreCase);
        OutputDeviceStatusText.Text = isVirtualFallback
            ? "VIRTUAL AUDIO (No HW)"
            : $"OUT: {t.ActiveOutputDevice}";
        OutputDeviceStatusText.Foreground = isVirtualFallback ? BrushShellOutWarnFg : BrushShellStandbyText;
        if (OutputDeviceBadgeBorder != null)
        {
            OutputDeviceBadgeBorder.Background = isVirtualFallback ? BrushShellOutWarnBg : BrushShellOutOkBg;
            OutputDeviceBadgeBorder.BorderBrush = isVirtualFallback ? BrushShellOutWarnBorder : BrushShellOutOkBorder;
        }
        RtmsStatusText.Text = $"RTMS: {t.RtmsSyncStatus} ({t.PendingRtmsSyncCount})";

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

    private void SetFooterStatus(string message, bool isError = false)
    {
        if (FooterStatusText == null) return;
        FooterStatusText.Text = message;
        FooterStatusText.Foreground = isError ? BrushShellErrFg : BrushShellOnline;
    }

    private void OperatorSessionBtn_Click(object sender, RoutedEventArgs e)
    {
        var dlg = new Window
        {
            Title = "Switch Studio Operator Session",
            Width = 360,
            Height = 250,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            Owner = this,
            ResizeMode = ResizeMode.NoResize,
            Background = new SolidColorBrush(Color.FromRgb(15, 23, 42)),
            Foreground = Brushes.White
        };

        var root = new StackPanel { Margin = new Thickness(16) };
        root.Children.Add(new TextBlock
        {
            Text = $"Active: {_stateStore.CurrentDisplayName} ({_stateStore.CurrentRole})",
            FontSize = 11.5,
            FontWeight = FontWeights.SemiBold,
            Foreground = new SolidColorBrush(Color.FromRgb(100, 181, 246)),
            Margin = new Thickness(0, 0, 0, 10)
        });
        root.Children.Add(new TextBlock { Text = "Username (admin, manager, presenter, traffic, tech):", FontSize = 11, Margin = new Thickness(0, 0, 0, 3) });
        var userBox = new TextBox { Text = _stateStore.CurrentUsername, Padding = new Thickness(6, 4, 6, 4), Margin = new Thickness(0, 0, 0, 8), Background = new SolidColorBrush(Color.FromRgb(8, 12, 18)), Foreground = Brushes.White, BorderBrush = new SolidColorBrush(Color.FromRgb(51, 65, 85)) };
        root.Children.Add(userBox);

        root.Children.Add(new TextBlock { Text = "Password:", FontSize = 11, Margin = new Thickness(0, 0, 0, 3) });
        var passBox = new PasswordBox { Padding = new Thickness(6, 4, 6, 4), Margin = new Thickness(0, 0, 0, 8), Background = new SolidColorBrush(Color.FromRgb(8, 12, 18)), Foreground = Brushes.White, BorderBrush = new SolidColorBrush(Color.FromRgb(51, 65, 85)) };
        root.Children.Add(passBox);

        var errText = new TextBlock { FontSize = 10.5, Foreground = new SolidColorBrush(Color.FromRgb(248, 113, 113)), Margin = new Thickness(0, 0, 0, 8), Visibility = Visibility.Collapsed };
        root.Children.Add(errText);

        var btns = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right };
        var signInBtn = new Button { Content = "Sign In", Padding = new Thickness(14, 5, 14, 5), Margin = new Thickness(0, 0, 6, 0), Background = new SolidColorBrush(Color.FromRgb(30, 136, 229)), Foreground = Brushes.White, IsDefault = true };
        var cancelBtn = new Button { Content = "Cancel", Padding = new Thickness(12, 5, 12, 5), Background = new SolidColorBrush(Color.FromRgb(30, 41, 59)), Foreground = Brushes.White, IsCancel = true };
        signInBtn.Click += async (_, _) =>
        {
            signInBtn.IsEnabled = false;
            var res = await _client.LoginWithResultAsync(userBox.Text.Trim(), passBox.Password);
            signInBtn.IsEnabled = true;
            if (!res.Ok || res.Data == null)
            {
                errText.Text = string.IsNullOrWhiteSpace(res.Message) ? "Invalid operator credentials." : res.Message;
                errText.Visibility = Visibility.Visible;
                return;
            }
            var parsedRole = Enum.TryParse<UserRole>(res.Data.Role, true, out var r) ? r : UserRole.PresenterDj;
            _stateStore.SetOperatorSession(res.Data.Username, res.Data.DisplayName, parsedRole);
            await RefreshAllShellDataAsync();
            SetFooterStatus($"✔ Operator switched to {res.Data.DisplayName} ({parsedRole}).");
            dlg.Close();
        };
        btns.Children.Add(signInBtn);
        btns.Children.Add(cancelBtn);
        root.Children.Add(btns);
        dlg.Content = root;
        dlg.ShowDialog();
    }

    // ================= NAVIGATION & WORKSPACE SWITCHING =================
    private void NavRadio_Checked(object sender, RoutedEventArgs e)
    {
        if (ViewRightStudioDock == null) return;
        if (sender is not RadioButton rb || rb.Tag is not string tagStr || !int.TryParse(tagStr, out int viewIdx))
            return;

        ViewRightStudioDock.Visibility = viewIdx == 8 ? Visibility.Visible : Visibility.Collapsed;
        ViewAudioLibrary.Visibility = viewIdx == 1 ? Visibility.Visible : Visibility.Collapsed;
        ViewPlaylistManager.Visibility = viewIdx == 0 ? Visibility.Visible : Visibility.Collapsed;
        StudioStationPlaylistsWidget.Visibility = viewIdx == 2 ? Visibility.Visible : Visibility.Collapsed;
        StudioSchedulerWidget.Visibility = viewIdx == 3 ? Visibility.Visible : Visibility.Collapsed;
        StudioRtmsAdsWidget.Visibility = viewIdx == 4 ? Visibility.Visible : Visibility.Collapsed;
        StudioLogsWidget.Visibility = viewIdx == 5 ? Visibility.Visible : Visibility.Collapsed;
        StudioAudioDiagnosticsWidget.Visibility = viewIdx == 6 ? Visibility.Visible : Visibility.Collapsed;
        StudioSettingsWidget.Visibility = viewIdx == 7 ? Visibility.Visible : Visibility.Collapsed;
        if (StudioAudioEditorWidget != null)
            StudioAudioEditorWidget.Visibility = viewIdx == 9 ? Visibility.Visible : Visibility.Collapsed;
        if (StudioVoiceTrackerWidget != null)
            StudioVoiceTrackerWidget.Visibility = viewIdx == 10 ? Visibility.Visible : Visibility.Collapsed;

        rb.BringIntoView();

        if (_rightDockExpanded)
        {
            _rightDockExpanded = false;
            ApplyLeftPaneRatioToGrid(_workspacePrefs.Current.LeftPaneRatio);
            SplitterColumn.Width = new GridLength(6);
            ToggleExpandRightDockLabel.Text = "Expand";
        }

        if (viewIdx == 0)
        {
            if (AdvancedPlaylistWidget != null)
            {
                AdvancedPlaylistWidget.Visibility = Visibility.Visible;
                AdvancedPlaylistWidget.ShowLivePlaylistTab();
            }
        }
        else if (viewIdx == 1) _ = UniversalMediaLibrary?.RefreshAsync();
        else if (viewIdx == 2) _ = _stateStore.RefreshPlaylistsAsync();
        else if (viewIdx == 3 || viewIdx == 4) _ = _stateStore.RefreshSchedulesAsync();
        else if (viewIdx == 5) _ = _stateStore.RefreshLogsAsync();
        else if (viewIdx == 8) _ = StudioCartwallWidget?.RefreshAsync();
        else if (viewIdx == 9) _ = StudioAudioEditorWidget?.RefreshEnvironmentAsync();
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
            ApplyLeftPaneRatioToGrid(_workspacePrefs.Current.LeftPaneRatio);
            SplitterColumn.Width = new GridLength(6);
            ToggleExpandRightDockLabel.Text = "Expand";
        }
    }

    private void ApplyWorkspacePreferencesUi()
    {
        SetWorkspaceDensity(_workspacePrefs.Current.Density, persist: false);
        ApplyLeftPaneRatioToGrid(_workspacePrefs.Current.LeftPaneRatio);
    }

    private void ApplyLeftPaneRatioToGrid(double ratio)
    {
        double clamped = Math.Clamp(ratio, 0.30, 0.65);
        LeftOnAirColumn.MinWidth = 410;
        LeftOnAirColumn.Width = new GridLength(clamped * 100.0, GridUnitType.Star);
        RightWorkAreaColumn.MinWidth = 390;
        RightWorkAreaColumn.Width = new GridLength((1.0 - clamped) * 100.0, GridUnitType.Star);
    }

    internal void SetWorkspaceDensity(WorkspaceDensity density, bool persist = true)
    {
        if (persist)
            _workspacePrefs.SetDensity(density);

        StudioUiHelpers.ApplyWorkspaceDensityResources(density);
        if (DensityToggleBtn != null)
        {
            bool compact = density == WorkspaceDensity.Compact;
            DensityToggleBtn.Content = compact ? "COMPACT" : "STD";
            DensityToggleBtn.ToolTip = compact
                ? "Compact workspace density active — click for Standard view"
                : "Standard workspace density active — click for Compact view";
        }
        StudioSettingsWidget?.SetWorkspaceDensitySelection(density);
    }

    private void DensityToggleBtn_Click(object sender, RoutedEventArgs e)
    {
        var next = _workspacePrefs.Current.Density == WorkspaceDensity.Compact
            ? WorkspaceDensity.Standard
            : WorkspaceDensity.Compact;
        SetWorkspaceDensity(next, persist: true);
        SetFooterStatus($"Workspace density switched to {next}.");
    }

    private void WorkspaceSplitter_DragCompleted(object sender, System.Windows.Controls.Primitives.DragCompletedEventArgs e)
    {
        if (_rightDockExpanded || ViewOnAirStudio == null || ViewOnAirStudio.ActualWidth <= 100)
            return;
        double available = ViewOnAirStudio.ActualWidth - SplitterColumn.ActualWidth;
        if (available <= 100) return;
        double ratio = Math.Clamp(LeftOnAirColumn.ActualWidth / available, 0.30, 0.65);
        _workspacePrefs.SetLeftPaneRatio(ratio);
        ApplyLeftPaneRatioToGrid(ratio);
    }

    private void TogglePflDeckButton_Click(object sender, RoutedEventArgs e)
    {
        PflCueDeckPanel.Visibility = PflCueDeckPanel.Visibility == Visibility.Visible
            ? Visibility.Collapsed
            : Visibility.Visible;
        UpdatePflToggleLabel();
    }

    private void UpdatePflToggleLabel()
    {
        if (TogglePflDeckLabel == null || PflCueDeckPanel == null) return;
        TogglePflDeckLabel.Text = PflCueDeckPanel.Visibility == Visibility.Visible ? "Hide PFL" : "Show PFL";
    }

    private async void GlobalPreviewModeBtn_Click(object sender, RoutedEventArgs e)
    {
        bool nextPreview = !_stateStore.GlobalPreviewMode;
        if (nextPreview)
        {
            PflCueDeckPanel.Visibility = Visibility.Visible;
            UpdatePflToggleLabel();
        }
        else
        {
            try { await PflCueDeckPanel.StopPrelistenAsync(); } catch { }
            if (!PflCueDeckPanel.IsLocked)
            {
                PflCueDeckPanel.Visibility = Visibility.Collapsed;
                UpdatePflToggleLabel();
            }
        }
        _stateStore.SetGlobalModes(nextPreview, false);
    }

    private void GlobalDeleteModeBtn_Click(object sender, RoutedEventArgs e) =>
        _stateStore.SetGlobalModes(false, !_stateStore.GlobalDeleteMode);

    private void UpdateGlobalModeVisuals()
    {
        bool previewOn = _stateStore.GlobalPreviewMode;
        bool deleteOn = _stateStore.GlobalDeleteMode;

        if (GlobalPreviewModeBadge != null)
        {
            GlobalPreviewModeBadge.BorderBrush = new SolidColorBrush(previewOn ? Color.FromRgb(134, 239, 172) : Color.FromArgb(56, 255, 255, 255));
            GlobalPreviewModeBadge.BorderThickness = new Thickness(previewOn ? 2 : 1);
        }
        if (GlobalPreviewModeLabel != null)
        {
            GlobalPreviewModeLabel.Text = previewOn ? "Preview ON" : "Preview";
            GlobalPreviewModeLabel.Foreground = new SolidColorBrush(previewOn ? Color.FromRgb(74, 222, 128) : Color.FromRgb(203, 213, 225));
        }

        if (GlobalDeleteModeBadge != null)
        {
            GlobalDeleteModeBadge.BorderBrush = new SolidColorBrush(deleteOn ? Color.FromRgb(252, 165, 165) : Color.FromArgb(56, 255, 255, 255));
            GlobalDeleteModeBadge.BorderThickness = new Thickness(deleteOn ? 2 : 1);
        }
        if (GlobalDeleteModeLabel != null)
        {
            GlobalDeleteModeLabel.Text = deleteOn ? "Delete ON" : "Delete";
            GlobalDeleteModeLabel.Foreground = new SolidColorBrush(deleteOn ? Color.FromRgb(248, 113, 113) : Color.FromRgb(203, 213, 225));
        }
    }

    // ================= HEADER ACTIONS & GLOBAL HOTKEYS =================
    private async void ToggleModeButton_Click(object sender, RoutedEventArgs e)
    {
        var target = _currentMode == OperatingMode.Automated ? OperatingMode.LiveAssist : OperatingMode.Automated;
        await _client.SetModeAsync(target);
    }

    private async void LiveInputButton_Click(object sender, RoutedEventArgs e) =>
        await _client.SetLiveInputAsync(!_liveInputActive);

    private async void AnnounceTimeNow_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            var res = await _client.TriggerTimeAnnouncementNowAsync();
            if (res != null)
                LastTimeAnnouncementText.Text = $"Spoken ({_stateStore.FormatStationLocal(res.TriggeredAtUtc, "HH:mm:ss")}): \"{res.SpokenPhrase}\"";
        }
        catch (Exception ex)
        {
            LastTimeAnnouncementText.Text = $"Time Announcer Error: {ex.Message}";
        }
    }

    private async Task ExecuteCartwallWorkflowAsync(string workflowCode)
    {
        switch (workflowCode.ToUpperInvariant())
        {
            case "STOP_ALL_CARTS": await _client.StopAllCartsAsync(); break;
            case "PLAY_TIME_ANNOUNCEMENT": await _client.TriggerTimeAnnouncementNowAsync(); break;
            case "NEXT_PLAYLIST_TRACK": await _client.NextAsync(crossfade: false); break;
            case "FADE_NEXT_TRACK": await _client.NextAsync(crossfade: true); break;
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

        if (slotIndex > 0 && StudioCartwallWidget != null &&
            await StudioCartwallWidget.TriggerByHotkeySlotAsync(slotIndex, _cartPlayOnlyOneAtATime))
        {
            e.Handled = true;
        }
    }

    private static async Task TryEnsureBackgroundServiceProcessRunningAsync(StudioServiceClient client)
    {
        try
        {
            string baseDir = AppDomain.CurrentDomain.BaseDirectory;
            string serviceExe = Path.Combine(baseDir, "KrystalPlayout.Service.exe");
            if (!File.Exists(serviceExe))
            {
                string[] candidates =
                {
                    Path.GetFullPath(Path.Combine(baseDir, "..", "Service", "KrystalPlayout.Service.exe")),
                    Path.GetFullPath(Path.Combine(baseDir, "..", "ServiceClean3", "KrystalPlayout.Service.exe")),
                    Path.GetFullPath(Path.Combine(baseDir, "..", "ServiceClean2", "KrystalPlayout.Service.exe")),
                    Path.GetFullPath(Path.Combine(baseDir, "..", "ServiceClean", "KrystalPlayout.Service.exe")),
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
                    WorkingDirectory = Path.GetDirectoryName(serviceExe) ?? baseDir,
                    CreateNoWindow = true,
                    UseShellExecute = false
                });

                // Poll health endpoint up to 8s so slow first-run SQLite/AV startup connects cleanly before UI actions run
                for (int i = 0; i < 32; i++)
                {
                    await Task.Delay(250);
                    try
                    {
                        using var probeCts = new CancellationTokenSource(TimeSpan.FromMilliseconds(900));
                        var (online, _) = await client.TestLocalApiAsync(probeCts.Token);
                        if (online)
                            return;
                    }
                    catch { }
                }
            }
        }
        catch { }
    }

    internal void CloseWithoutPrompt()
    {
        _isClosingConfirmed = true;
        _clockTimer.Stop();
        try { _stateStore.Dispose(); } catch { }
        try { _ = _client.DisposeAsync(); } catch { }
        Close();
    }

    private async void Window_Closing(object sender, System.ComponentModel.CancelEventArgs e)
    {
        if (_isClosingConfirmed)
        {
            _clockTimer.Stop();
            return;
        }

        string[] args = Environment.GetCommandLineArgs();
        if (args.Any(a => a.StartsWith("--capture-", StringComparison.OrdinalIgnoreCase)))
        {
            _isClosingConfirmed = true;
            _clockTimer.Stop();
            return;
        }

        string closeAction = StudioSettingsWidget.CloseAction;
        bool askOnClose = StudioSettingsWidget.AskOnClose && string.Equals(closeAction, "Ask", StringComparison.OrdinalIgnoreCase);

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

        e.Cancel = true;
        _isClosingConfirmed = true;
        _clockTimer.Stop();
        Hide();
        _stateStore.Dispose();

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
