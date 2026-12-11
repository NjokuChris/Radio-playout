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
            _store.SelectedLibraryAssetChanged -= OnStoreSelectedAssetChanged;
            _store.GlobalModesChanged -= OnStoreGlobalModesChanged;
            _store.TimeAnnouncerConfigChanged -= OnStoreTimeConfigChanged;
            _store.StationNameChanged -= OnStoreStationNameChanged;
        }

        _store = store;
        _store.TelemetryChanged += OnStoreTelemetryChanged;
        _store.QueueChanged += OnStoreQueueChanged;
        _store.SelectedLibraryAssetChanged += OnStoreSelectedAssetChanged;
        _store.GlobalModesChanged += OnStoreGlobalModesChanged;
        _store.TimeAnnouncerConfigChanged += OnStoreTimeConfigChanged;
        _store.StationNameChanged += OnStoreStationNameChanged;

        if (_store.Telemetry != null) ApplyTelemetry(_store.Telemetry);
        ApplyQueue(_store.LiveQueue);
        ApplySelectedAsset(_store.SelectedLibraryAsset);
        ApplyGlobalModes(_store.GlobalPreviewMode, _store.GlobalDeleteMode);
        ApplyTimeAnnouncerConfig(_store.TimeAnnouncerConfig);
    }

    private void OnStoreTelemetryChanged(PlaybackTelemetryDto telemetry) =>
        Dispatcher.BeginInvoke(() => ApplyTelemetry(telemetry));

    private void OnStoreQueueChanged(IReadOnlyList<QueueItemDto> queue) =>
        Dispatcher.BeginInvoke(() => ApplyQueue(queue));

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

    private void ApplyTelemetry(PlaybackTelemetryDto t)
    {
        if (t.NowPlaying != null)
        {
            _lastActiveOrStoppedItem = t.NowPlaying;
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
            NowPlayingArtistText.Text = _store?.StationName ?? "KRYSTAL 99.5 FM";
            NowPlayingCategoryText.Text = "Category: --";
            NowPlayingSourceText.Text = "Source: --";

            NowPlayingProgressBar.Value = 0;
            ElapsedTimeText.Text = "00:00.0";
            TotalDurationText.Text = "00:00";
            RemainingTimeText.Text = "-00:00.0";
        }

        NextUpTitleText.Text = t.NextItem?.Title ?? "End of Queue / Fallback Standby";
        NextUpArtistText.Text = t.NextItem != null ? $"{t.NextItem.Artist} ({t.NextItem.FormattedDuration})" : "--";
        NextUpTimeText.Text = t.NextItem?.DisplayTime ?? "--:--:--";

        TimeAnnouncerStatusText.Text = t.NextTimeAnnouncementSummary;
        TimeAnnouncerStatusText.Foreground = new SolidColorBrush(t.IsTimeAnnouncerEnabled ? Color.FromRgb(0, 230, 118) : Color.FromRgb(138, 155, 178));

        _suppressVolumeEvent = true;
        MasterVolumeSlider.Value = t.MasterVolumeDb;
        _suppressVolumeEvent = false;

        _suppressStopAfterEvent = true;
        StopAfterTrackToggleBtn.IsChecked = t.OperatingMode == OperatingMode.LiveAssist;
        _suppressStopAfterEvent = false;
    }

    private void ApplyQueue(IReadOnlyList<QueueItemDto> queue)
    {
        QueueDataGrid.ItemsSource = queue;
        QueueCountBadgeText.Text = $"{queue.Count} ITEM{(queue.Count == 1 ? "" : "S")}";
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
    private async void PlayButton_Click(object sender, RoutedEventArgs e)
    {
        if (_store == null) return;
        var res = await _store.Client.PlayWithResultAsync();
        if (!res.Ok) StatusMessageChanged?.Invoke($"⚠ {res.Message}");
    }

    private async void PauseButton_Click(object sender, RoutedEventArgs e)
    {
        if (_store == null) return;
        var res = await _store.Client.PauseWithResultAsync();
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
        if (_store == null) return;
        var res = await _store.Client.NextWithResultAsync(crossfade: false);
        if (!res.Ok) StatusMessageChanged?.Invoke($"⚠ {res.Message}");
    }

    private async void ReloadStoppedItem_Click(object sender, RoutedEventArgs e)
    {
        if (_store == null) return;
        if (_lastActiveOrStoppedItem == null || string.IsNullOrWhiteSpace(_lastActiveOrStoppedItem.MediaId))
        {
            StatusMessageChanged?.Invoke("No stopped event available to reload.");
            return;
        }

        var (ok, msg) = await _store.Client.InsertMediaAtPositionAsync(_lastActiveOrStoppedItem.MediaId, 0, PlaybackSourceType.LiveAssistManual, addedBy: "STACK_RELOAD");
        if (ok)
        {
            var q = await _store.Client.GetQueueAsync();
            if (q.Count > 0) await _store.Client.PlayQueueItemNowAsync(q[0].Id);
            await _store.RefreshQueueAsync();
            StatusMessageChanged?.Invoke($"↺ Reloaded and restarted '{_lastActiveOrStoppedItem.Title}' from the beginning.");
        }
        else
        {
            StatusMessageChanged?.Invoke($"⚠ Reload failed: {msg}");
        }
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
            var unlocked = _store.LiveQueue.Where(q => !q.IsCurrentPlaying && !q.IsRtmsLocked).ToList();
            if (unlocked.Count > 1)
            {
                var rng = Random.Shared;
                for (int i = unlocked.Count - 1; i > 0; i--)
                {
                    int targetIdx = rng.Next(0, i + 1);
                    await _store.Client.ReorderQueueItemWithResultAsync(unlocked[i].Id, targetIdx);
                }
                await _store.RefreshQueueAsync();
            }
        }
        StatusMessageChanged?.Invoke(enabled ? "Shuffle: Enabled" : "Shuffle: Disabled");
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
            if (item.IsRtmsLocked)
            {
                MessageBox.Show("This scheduled commercial spot is locked by Krystal RTMS and cannot be deleted from the Stack.", "RTMS Protected Event", MessageBoxButton.OK, MessageBoxImage.Warning);
                return;
            }
            await _store.Client.RemoveQueueItemAsync(item.Id);
            await _store.RefreshQueueAsync();
            StatusMessageChanged?.Invoke($"🗑 Removed '{item.Title}' from Stack (Library asset preserved; recoverable via Playlist Undelete).");
            return;
        }

        if (_stackMoveSourceItem != null)
        {
            if (_stackMoveSourceItem.Id == item.Id)
            {
                CancelStackMoveMode();
                return;
            }
            var queueList = _store.LiveQueue.ToList();
            int targetIdx = queueList.FindIndex(q => q.Id == item.Id);
            if (targetIdx >= 0)
            {
                var (ok, msg) = await _store.Client.MoveQueueItemsAsync(new List<string> { _stackMoveSourceItem.Id }, targetIdx);
                StatusMessageChanged?.Invoke(ok ? $"✔ {msg}" : $"⚠ {msg}");
                if (ok) await _store.RefreshQueueAsync();
            }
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
        var playRes = await _store.Client.PlayQueueItemNowWithResultAsync(item.Id);
        StatusMessageChanged?.Invoke(playRes.Ok ? $"▶ Fired '{item.Title}' on air." : $"⚠ {playRes.Message}");
        if (playRes.Ok) await _store.RefreshQueueAsync();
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

        if (item.IsRtmsLocked)
        {
            MessageBox.Show("This commercial spot is locked by Krystal RTMS and cannot be removed.", "RTMS Protected Spot", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        var rmRes = await _store.Client.RemoveQueueItemWithResultAsync(item.Id);
        if (rmRes.Ok) await _store.RefreshQueueAsync();
        StatusMessageChanged?.Invoke(rmRes.Ok ? $"Removed '{item.Title}' from Broadcast Playlist." : $"⚠ {rmRes.Message}");
    }

    private async void QuickAddFilesToPlaylist_Click(object sender, RoutedEventArgs e)
    {
        var dlg = new OpenFileDialog
        {
            Title = "Import Audio Files Directly to Broadcast Playlist",
            Filter = "Supported Audio (*.wav;*.mp3;*.flac;*.ogg;*.aac;*.m4a)|*.wav;*.mp3;*.flac;*.ogg;*.aac;*.m4a|All Files (*.*)|*.*",
            Multiselect = true
        };
        if (dlg.ShowDialog() == true && ExternalFilesDropRequested != null)
            await ExternalFilesDropRequested(dlg.FileNames, true);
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
        var res = await _store.Client.PlayQueueItemNowWithResultAsync(item.Id);
        StatusMessageChanged?.Invoke(res.Ok ? $"▶ Fired '{item.Title}' on air." : $"⚠ {res.Message}");
        if (res.Ok) await _store.RefreshQueueAsync();
    }

    private async void StackCtxMoveTop_Click(object sender, RoutedEventArgs e)
    {
        if (_store != null && QueueDataGrid.SelectedItem is QueueItemDto item && !item.IsCurrentPlaying && !item.IsRtmsLocked)
        {
            var (ok, msg) = await _store.Client.JumpQueueItemAsync(item.Id);
            StatusMessageChanged?.Invoke(ok ? $"↦ {msg}" : $"⚠ {msg}");
            if (ok) await _store.RefreshQueueAsync();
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
        if (item.IsRtmsLocked)
        {
            MessageBox.Show("This commercial break is locked by an active Krystal RTMS schedule and cannot be deleted from the live queue.", "RTMS Schedule Lock", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }
        var res = await _store.Client.RemoveQueueItemWithResultAsync(item.Id);
        if (res.Ok) await _store.RefreshQueueAsync();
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
        if (item.IsRtmsLocked)
        {
            MessageBox.Show("RTMS scheduled spots are locked to their designated break position.", "RTMS Schedule Lock", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }
        int targetIdx = Math.Max(0, item.Position - 2);
        var res = await _store.Client.ReorderQueueItemWithResultAsync(item.Id, targetIdx);
        await _store.RefreshQueueAsync();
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
        if (item.IsRtmsLocked)
        {
            MessageBox.Show("RTMS scheduled spots are locked to their designated break position.", "RTMS Schedule Lock", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }
        var res = await _store.Client.ReorderQueueItemWithResultAsync(item.Id, item.Position);
        await _store.RefreshQueueAsync();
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
        int targetIdx = QueueDataGrid.SelectedIndex >= 0 ? QueueDataGrid.SelectedIndex : 0;
        var (ok, msg) = await _store.Client.InsertMediaAtPositionAsync(asset.Id, targetIdx, PlaybackSourceType.LiveAssistManual, addedBy: "LIBRARY_STACK");
        StatusMessageChanged?.Invoke(ok ? $"✔ {msg}" : $"⚠ {msg}");
        if (ok) await _store.RefreshQueueAsync();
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

    private async void QueueDataGrid_Drop(object sender, DragEventArgs e)
    {
        if (_store == null) return;

        if (e.Data.GetDataPresent(DataFormats.FileDrop) &&
            e.Data.GetData(DataFormats.FileDrop) is string[] paths &&
            paths.Length > 0)
        {
            if (ExternalFilesDropRequested != null)
                await ExternalFilesDropRequested(paths, true);
            return;
        }

        if (e.Data.GetDataPresent(typeof(MediaItemDto)) &&
            e.Data.GetData(typeof(MediaItemDto)) is MediaItemDto media)
        {
            var dropRow = StudioUiHelpers.FindVisualParent<DataGridRow>(e.OriginalSource as DependencyObject);
            int targetIdx = dropRow?.Item is QueueItemDto targetQueueRow
                ? (targetQueueRow.IsCurrentPlaying ? 0 : Math.Max(0, targetQueueRow.Position - 1))
                : _store.LiveQueue.Count;
            var (ok, msg) = await _store.Client.InsertMediaAtPositionAsync(media.Id, targetIdx, PlaybackSourceType.LiveAssistManual, addedBy: "STACK_DROP");
            if (ok) await _store.RefreshQueueAsync();
            StatusMessageChanged?.Invoke(ok ? $"✔ {msg}" : $"⚠ {msg}");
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
            int targetIdx = dropRow?.Item is QueueItemDto targetQueueRow
                ? (targetQueueRow.IsCurrentPlaying ? 0 : Math.Max(0, targetQueueRow.Position - 1))
                : _store.LiveQueue.Count;
            var (ok, msg) = await _store.Client.InsertMediaAtPositionAsync(cart.MediaId, targetIdx, PlaybackSourceType.CartWall, addedBy: "CART_DROP");
            if (ok) await _store.RefreshQueueAsync();
            StatusMessageChanged?.Invoke(ok ? $"✔ Dragged Cart [{cart.ShortcutKey}] '{cart.Label}' into Broadcast Playlist." : $"⚠ {msg}");
            return;
        }

        if (!e.Data.GetDataPresent(typeof(QueueItemDto))) return;
        var droppedItem = e.Data.GetData(typeof(QueueItemDto)) as QueueItemDto;
        if (droppedItem == null || droppedItem.IsCurrentPlaying || droppedItem.IsRtmsLocked) return;

        var targetRow = StudioUiHelpers.FindVisualParent<DataGridRow>(e.OriginalSource as DependencyObject);
        int targetIndex = Math.Max(0, _store.LiveQueue.Count - 1);
        if (targetRow?.Item is QueueItemDto targetItem)
        {
            if (targetItem.IsRtmsLocked)
            {
                StatusMessageChanged?.Invoke("⚠ Cannot drop onto a locked RTMS commercial break slot.");
                return;
            }
            targetIndex = targetItem.IsCurrentPlaying ? 0 : Math.Max(0, targetItem.Position - 1);
        }

        var reorderRes = await _store.Client.ReorderQueueItemWithResultAsync(droppedItem.Id, targetIndex);
        await _store.RefreshQueueAsync();
        if (!reorderRes.Ok) StatusMessageChanged?.Invoke($"⚠ {reorderRes.Message}");
    }
}
