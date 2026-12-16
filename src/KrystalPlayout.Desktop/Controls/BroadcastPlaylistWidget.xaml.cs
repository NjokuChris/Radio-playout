using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using KrystalPlayout.Shared;

namespace KrystalPlayout.Desktop.Controls;

internal static class AirLogPalette
{
    private static SolidColorBrush Freeze(byte r, byte g, byte b)
    {
        var brush = new SolidColorBrush(Color.FromRgb(r, g, b));
        brush.Freeze();
        return brush;
    }

    public static readonly SolidColorBrush SlateFg = Freeze(148, 163, 184);
    public static readonly SolidColorBrush SlateBg = Freeze(17, 26, 43);
    public static readonly SolidColorBrush SlateBorder = Freeze(36, 52, 77);

    public static readonly SolidColorBrush GreenFg = Freeze(74, 222, 128);
    public static readonly SolidColorBrush GreenBg = Freeze(13, 45, 30);
    public static readonly SolidColorBrush GreenBorder = Freeze(31, 111, 74);

    public static readonly SolidColorBrush BlueFg = Freeze(96, 165, 250);
    public static readonly SolidColorBrush BlueBg = Freeze(16, 40, 78);
    public static readonly SolidColorBrush BlueBorder = Freeze(59, 130, 246);

    public static readonly SolidColorBrush AmberFg = Freeze(251, 191, 36);
    public static readonly SolidColorBrush AmberBg = Freeze(43, 29, 10);
    public static readonly SolidColorBrush AmberBorder = Freeze(180, 83, 9);

    public static readonly SolidColorBrush PurpleFg = Freeze(192, 132, 252);
    public static readonly SolidColorBrush PurpleBg = Freeze(36, 19, 61);
    public static readonly SolidColorBrush PurpleBorder = Freeze(126, 34, 206);

    public static readonly SolidColorBrush TealFg = Freeze(94, 234, 212);
    public static readonly SolidColorBrush TealBg = Freeze(13, 44, 43);
    public static readonly SolidColorBrush TealBorder = Freeze(13, 148, 136);

    public static readonly SolidColorBrush MissedFg = Freeze(251, 113, 133);
    public static readonly SolidColorBrush MissedBg = Freeze(41, 22, 29);
    public static readonly SolidColorBrush MissedBorder = Freeze(159, 18, 57);

    public static readonly SolidColorBrush RedFg = Freeze(248, 113, 113);
    public static readonly SolidColorBrush RedBg = Freeze(59, 17, 24);
    public static readonly SolidColorBrush RedBorder = Freeze(220, 38, 38);
}

public sealed class PlaylistGridRow
{
    public string Id { get; init; } = string.Empty;
    public string MediaId { get; init; } = string.Empty;
    public int? QueueIndex { get; init; }
    public int HourBucket { get; init; } = DateTime.Now.Hour;
    public string TimeDisplay { get; init; } = "--:--:--";
    public string PlaceDisplay { get; init; } = "-";
    public string StatusSymbol { get; init; } = "•";
    public string StatusText { get; init; } = "QUEUED";
    public string StatusTooltip { get; init; } = string.Empty;
    public Brush StatusColor { get; init; } = AirLogPalette.SlateFg;
    public Brush StatusBadgeBg { get; init; } = AirLogPalette.SlateBg;
    public Brush StatusBadgeBorder { get; init; } = AirLogPalette.SlateBorder;
    public string Title { get; init; } = string.Empty;
    public string Artist { get; init; } = string.Empty;
    public long DurationMs { get; init; }
    public string LengthDisplay => TimeSpan.FromMilliseconds(Math.Max(0, DurationMs)).ToString(@"mm\:ss");
    public int PlayCount { get; init; }
    public string PlayCountDisplay => PlayCount > 0 ? PlayCount.ToString() : "0";
    public string LastPlayedDisplay { get; init; } = "Never";
    public string MediaAssetDisplay { get; init; } = string.Empty;
    public string IndicatorDisplay { get; init; } = string.Empty;
    public bool IsHistorical { get; init; }
    public bool IsScheduledFuture { get; init; }
    public bool IsCurrentPlaying { get; init; }
    public bool IsNextToPlay { get; init; }
    public bool IsProtected { get; init; }
    public bool IsRtmsLocked { get; init; }
    public bool IsMissingOrUnplayable { get; init; }
    public bool IsVoiceTrack { get; init; }
    public bool IsSavedVoiceTrack { get; init; }
    public bool IsUnsavedVoiceTrack { get; init; }
    public QueueItemDto? SourceQueueItem { get; init; }
    public PlaybackLogDto? SourceLogItem { get; init; }
    public bool CanTriggerPlay => !IsHistorical && !IsScheduledFuture && !IsCurrentPlaying && !IsMissingOrUnplayable && SourceQueueItem != null;
    public Visibility PlayButtonVisibility => CanTriggerPlay ? Visibility.Visible : Visibility.Collapsed;
    public string PlayButtonTooltip => CanTriggerPlay
        ? $"Activate & play '{Title}' On-Air (protected if live audio/commercial is playing)"
        : string.Empty;
}

public enum OnAirInterruptChoice
{
    PlayNow,
    QueueNext,
    Cancel
}

public sealed record OpenedPlaylistTab(string Id, string Title, string DateYyyyMmDd, string ModeLabel, bool IsReadOnly, PlaylistDto? SavedPlaylist = null);

public partial class BroadcastPlaylistWidget : UserControl
{
    private StudioStateStore? _store;
    private string? _lastTelemetryTrackEventId;
    private PlaybackStatus? _lastTelemetryStatus;
    private List<PlaylistGridRow> _allLiveRows = new();
    private List<PlaylistGridRow> _rows = new();
    private readonly List<OpenedPlaylistTab> _openedTabs = new();
    private string _activeTabId = "__LIVE__";
    private string _filterMode = "ALL";
    private string _searchText = string.Empty;
    private int _selectedHour = DateTime.Now.Hour;
    private Point _dragStartPoint;
    private PlaylistGridRow? _dragRow;
    private bool _autoResponsiveColumns = true;
    private bool _showColPlays = true;
    private bool _showColLastPlayed = true;
    private bool _showColMediaId = true;
    private bool _showColVtEdit = true;

    public event Action<QueueItemDto>? EditVoiceTrackRequested;
    public event Func<string[], Task>? ExternalFilesDropped;
    public event Func<string, Task>? CueMediaRequested;
    public event Action? ManagePlaylistsRequested;

    private StudioServiceClient? Client => _store?.Client;
    private IReadOnlyList<QueueItemDto> LiveQueue => _store?.LiveQueue ?? Array.Empty<QueueItemDto>();
    private PlaybackTelemetryDto? LatestTelemetry => _store?.Telemetry;
    private UserRole CurrentRole => _store?.CurrentRole ?? UserRole.Administrator;

    public BroadcastPlaylistWidget()
    {
        InitializeComponent();
        _openedTabs.Add(new OpenedPlaylistTab("__LIVE__", "Today's Air Log", DateTime.Now.ToString("yyyy-MM-dd"), "LIVE ACTIVE", false));
    }

    public void AttachStateStore(StudioStateStore store)
    {
        if (_store != null)
        {
            _store.TelemetryChanged -= OnStoreTelemetryChanged;
            _store.QueueChanged -= OnStoreQueueChanged;
            _store.RundownChanged -= OnStoreRundownChanged;
            _store.MediaLibraryChanged -= OnStoreMediaLibraryChanged;
            _store.LogsChanged -= OnStoreLogsChanged;
            _store.PlaylistsChanged -= OnStorePlaylistsChanged;
            _store.SelectedLibraryAssetChanged -= OnStoreSelectedLibraryAssetChanged;
            _store.StationTimeZoneChanged -= OnStoreStationTimeZoneChanged;
        }

        _store = store;
        _store.TelemetryChanged += OnStoreTelemetryChanged;
        _store.QueueChanged += OnStoreQueueChanged;
        _store.RundownChanged += OnStoreRundownChanged;
        _store.MediaLibraryChanged += OnStoreMediaLibraryChanged;
        _store.LogsChanged += OnStoreLogsChanged;
        _store.PlaylistsChanged += OnStorePlaylistsChanged;
        _store.SelectedLibraryAssetChanged += OnStoreSelectedLibraryAssetChanged;
        _store.StationTimeZoneChanged += OnStoreStationTimeZoneChanged;

        _selectedHour = _store.GetStationNow().Hour;
        UpdateLiveTabDate();
        RebuildOpenedTabs();
        ApplySelectedExternalAsset(_store.SelectedLibraryAsset);
        if (_store.Telemetry != null)
        {
            _lastTelemetryTrackEventId = _store.Telemetry.ActivePlaybackEventId;
            _lastTelemetryStatus = _store.Telemetry.Status;
        }
        _ = RebuildRowsForActiveTabAsync();
    }

    private void OnStoreTelemetryChanged(PlaybackTelemetryDto telemetry) =>
        Dispatcher.BeginInvoke(() =>
        {
            bool trackChanged = !string.Equals(_lastTelemetryTrackEventId, telemetry.ActivePlaybackEventId, StringComparison.Ordinal) ||
                                _lastTelemetryStatus != telemetry.Status;
            _lastTelemetryTrackEventId = telemetry.ActivePlaybackEventId;
            _lastTelemetryStatus = telemetry.Status;
            if (trackChanged && _activeTabId == "__LIVE__")
                _ = RebuildRowsForActiveTabAsync();
        });

    private void OnStoreQueueChanged(IReadOnlyList<QueueItemDto> queue) =>
        Dispatcher.BeginInvoke(() =>
        {
            if (_activeTabId == "__LIVE__" && _store?.CurrentRundown == null)
                _ = RebuildRowsForActiveTabAsync();
        });

    private void OnStoreRundownChanged(RundownSnapshotDto rundown) =>
        Dispatcher.BeginInvoke(() =>
        {
            if (_activeTabId == "__LIVE__")
                _ = RebuildRowsForActiveTabAsync();
        });

    private void OnStoreMediaLibraryChanged(IReadOnlyList<MediaItemDto> media) =>
        Dispatcher.BeginInvoke(() =>
        {
            if (_activeTabId == "__LIVE__")
                _ = RebuildRowsForActiveTabAsync();
        });

    private void OnStoreLogsChanged(IReadOnlyList<PlaybackLogDto> playback, IReadOnlyList<ActivityLogDto> activity) =>
        Dispatcher.BeginInvoke(() =>
        {
            if (_activeTabId == "__LIVE__")
                _ = RebuildRowsForActiveTabAsync();
        });

    private void OnStorePlaylistsChanged(IReadOnlyList<PlaylistDto> playlists) =>
        Dispatcher.BeginInvoke(() =>
        {
            bool updatedOpenSavedTab = false;
            for (int i = 0; i < _openedTabs.Count; i++)
            {
                var tab = _openedTabs[i];
                if (tab.SavedPlaylist != null)
                {
                    var latest = playlists.FirstOrDefault(p => p.Id == tab.SavedPlaylist.Id);
                    if (latest != null && !ReferenceEquals(latest, tab.SavedPlaylist))
                    {
                        _openedTabs[i] = tab with { Title = latest.Name, SavedPlaylist = latest };
                        updatedOpenSavedTab = true;
                    }
                }
            }

            if (updatedOpenSavedTab)
            {
                RebuildOpenedTabs();
                if (ActiveTab.SavedPlaylist != null)
                    _ = RebuildRowsForActiveTabAsync();
            }
        });

    private void OnStoreSelectedLibraryAssetChanged(MediaItemDto? asset) =>
        Dispatcher.BeginInvoke(() => ApplySelectedExternalAsset(asset));

    private void ApplySelectedExternalAsset(MediaItemDto? asset)
    {
        if (asset == null)
        {
            InsertExternalLibraryAssetBtn.Visibility = Visibility.Collapsed;
        }
        else
        {
            string shortTitle = asset.Title.Length > 26 ? asset.Title[..26] + "…" : asset.Title;
            InsertExternalLibraryAssetBtn.Content = $"⬇ Insert \"{shortTitle}\" Here";
            InsertExternalLibraryAssetBtn.Visibility = Visibility.Visible;
        }
    }

    private async void InsertExternalLibraryAssetBtn_Click(object sender, RoutedEventArgs e)
    {
        if (_store == null || _store.SelectedLibraryAsset == null) return;
        var selectedAsset = _store.SelectedLibraryAsset;
        if (ActiveTab.IsReadOnly)
        {
            WidgetStatusText.Text = "⚠ Switch to Today (On-Air) tab to insert into the live playlist.";
            return;
        }
        if (selectedAsset.IsMissing || !System.IO.File.Exists(selectedAsset.FilePath))
        {
            WidgetStatusText.Text = "⚠ Cannot insert: media file is missing or unavailable.";
            return;
        }

        var selectedRow = PlaylistGrid.SelectedItem as PlaylistGridRow;
        var res = await _store.ExecuteRundownCommandAsync(new RundownCommandRequestDto
        {
            Command = RundownCommandType.Insert,
            MediaId = selectedAsset.Id,
            AnchorItemId = selectedRow?.SourceQueueItem != null && !selectedRow.IsCurrentPlaying ? selectedRow.SourceQueueItem.Id : null,
            PositionMode = selectedRow?.SourceQueueItem != null && !selectedRow.IsCurrentPlaying
                ? RundownInsertPositionMode.BeforeItem
                : RundownInsertPositionMode.Next,
            Source = PlaybackSourceType.LiveAssistManual,
            OperatedBy = "LIBRARY_INSERT"
        });
        WidgetStatusText.Text = res.Ok ? $"✔ {res.Message}" : $"⚠ {res.Message}";
    }

    private void OnStoreStationTimeZoneChanged(string tzId) =>
        Dispatcher.BeginInvoke(() =>
        {
            if (_store != null)
            {
                _selectedHour = _store.GetStationNow().Hour;
                UpdateLiveTabDate();
            }
            RebuildOpenedTabs();
            _ = RebuildRowsForActiveTabAsync();
        });

    private void UpdateLiveTabDate()
    {
        if (_store == null) return;
        string stationToday = _store.GetStationNow().ToString("yyyy-MM-dd");
        int idx = _openedTabs.FindIndex(t => t.Id == "__LIVE__");
        if (idx >= 0)
            _openedTabs[idx] = _openedTabs[idx] with { DateYyyyMmDd = stationToday };
    }

    public async Task RefreshAsync()
    {
        if (_store == null) return;
        try
        {
            await Task.WhenAll(
                _store.RefreshQueueAsync(),
                _store.RefreshMediaAsync(),
                _store.RefreshLogsAsync(),
                _store.RefreshPlaylistsAsync());
        }
        catch (Exception ex)
        {
            WidgetStatusText.Text = $"Service connection error: {ex.Message}";
        }
    }

    private OpenedPlaylistTab ActiveTab =>
        _openedTabs.FirstOrDefault(t => t.Id == _activeTabId) ?? _openedTabs[0];

    public void ShowLivePlaylistTab()
    {
        _activeTabId = "__LIVE__";
        if (LivePlaylistBody != null) LivePlaylistBody.Visibility = Visibility.Visible;
        RebuildOpenedTabs();
        _ = RebuildRowsForActiveTabAsync();
    }

    public ContextMenu BuildQuickLoadPlaylistMenu()
    {
        var menu = new ContextMenu
        {
            Background = new SolidColorBrush(Color.FromRgb(15, 23, 42)),
            Foreground = Brushes.White,
            BorderBrush = new SolidColorBrush(Color.FromRgb(51, 65, 85))
        };

        var saved = _store?.StudioPlaylists ?? Array.Empty<PlaylistDto>();
        if (saved.Count == 0)
        {
            menu.Items.Add(new MenuItem { Header = "(No saved station playlists yet)", IsEnabled = false });
        }
        else
        {
            foreach (var pl in saved)
            {
                var playlist = pl;
                var plMenu = new MenuItem
                {
                    Header = $"♫  {playlist.Name} ({playlist.Items.Count} tracks)"
                };

                var appendItem = new MenuItem { Header = "➕ Append to Air Log (End of Queue)" };
                appendItem.Click += async (_, _) => await QuickLoadPlaylistAsync(playlist.Id, playlist.Name, QueueReplacementPolicy.Append);

                var replaceItem = new MenuItem { Header = "♻ Replace Unlocked (Keep On-Air, Ads & VT)" };
                replaceItem.Click += async (_, _) => await QuickLoadPlaylistAsync(playlist.Id, playlist.Name, QueueReplacementPolicy.ReplaceUnlockedPreserveProtectedAndVoiceTracks);

                plMenu.Items.Add(appendItem);
                plMenu.Items.Add(replaceItem);
                menu.Items.Add(plMenu);
            }
        }

        menu.Items.Add(new Separator());
        var manageItem = new MenuItem { Header = "✎  Manage Saved Playlists..." };
        manageItem.Click += (_, _) => ManagePlaylistsRequested?.Invoke();
        menu.Items.Add(manageItem);

        return menu;
    }

    public async Task<RundownCommandResultDto> QuickLoadPlaylistAsync(string playlistId, string playlistName, QueueReplacementPolicy policy)
    {
        if (_store == null)
            return new RundownCommandResultDto { Ok = false, StatusCode = 400, Message = "Studio store not attached." };

        var res = await _store.ExecuteRundownCommandAsync(new RundownCommandRequestDto
        {
            Command = RundownCommandType.LoadPlaylist,
            PlaylistId = playlistId,
            ReplacementPolicy = policy,
            OperatedBy = "STUDIO_OP"
        });
        WidgetStatusText.Text = res.Ok
            ? $"✔ Loaded playlist '{playlistName}' into Today's Air Log ({policy})."
            : $"⚠ {res.Message}";
        return res;
    }

    private async void QuickLoadPlaylistBtn_Click(object sender, RoutedEventArgs e)
    {
        if (_store != null && _store.StudioPlaylists.Count == 0)
            await _store.RefreshPlaylistsAsync();

        var menu = BuildQuickLoadPlaylistMenu();
        QuickLoadPlaylistBtn.ContextMenu = menu;
        menu.PlacementTarget = QuickLoadPlaylistBtn;
        menu.IsOpen = true;
    }

    private void RebuildOpenedTabs()
    {
        if (OpenedTabsPanel == null) return;
        OpenedTabsPanel.Children.Clear();

        foreach (var tab in _openedTabs)
        {
            var t = tab;
            bool isActive = t.Id == _activeTabId;
            var btn = new Button
            {
                Content = t.Id == "__LIVE__" ? $"{t.Title}" : $"{t.Title} ({t.DateYyyyMmDd})",
                Padding = new Thickness(10, 4, 10, 4),
                Margin = new Thickness(0, 0, 3, 0),
                FontSize = 11,
                FontWeight = isActive ? FontWeights.Bold : FontWeights.SemiBold,
                Foreground = isActive ? Brushes.White : new SolidColorBrush(Color.FromRgb(148, 163, 184)),
                Background = new SolidColorBrush(isActive ? Color.FromRgb(30, 136, 229) : Color.FromRgb(22, 32, 48)),
                BorderBrush = new SolidColorBrush(isActive ? Color.FromRgb(96, 165, 250) : Color.FromRgb(51, 65, 85)),
                BorderThickness = new Thickness(1),
                Cursor = Cursors.Hand
            };
            btn.Click += async (_, _) =>
            {
                _activeTabId = t.Id;
                if (LivePlaylistBody != null) LivePlaylistBody.Visibility = Visibility.Visible;
                RebuildOpenedTabs();
                await RebuildRowsForActiveTabAsync();
            };
            if (t.Id != "__LIVE__")
            {
                var ctx = new ContextMenu();
                var closeItem = new MenuItem { Header = "Close Tab" };
                closeItem.Click += async (_, _) =>
                {
                    _openedTabs.RemoveAll(x => x.Id == t.Id);
                    _activeTabId = "__LIVE__";
                    RebuildOpenedTabs();
                    await RebuildRowsForActiveTabAsync();
                };
                ctx.Items.Add(closeItem);
                btn.ContextMenu = ctx;
            }
            OpenedTabsPanel.Children.Add(btn);
        }
    }

    private long _rebuildGeneration;

    private async Task RebuildRowsForActiveTabAsync()
    {
        if (_store == null) return;
        long generation = Interlocked.Increment(ref _rebuildGeneration);
        var tab = ActiveTab;

        var built = new List<PlaylistGridRow>();
        var mediaStats = _store.MediaLibrary.ToDictionary(m => m.Id, m => m, StringComparer.OrdinalIgnoreCase);

        if (tab.Id == "__LIVE__")
        {
            var telemetry = LatestTelemetry;
            var rundown = _store.CurrentRundown;
            var stationNow = _store.GetStationNow();

            if (rundown != null)
            {
                var upcomingLookup = rundown.UpcomingQueue.ToDictionary(q => q.Id, StringComparer.Ordinal);
                foreach (var entry in rundown.Entries)
                {
                    mediaStats.TryGetValue(entry.MediaId, out var entryMedia);
                    if (entry.Kind == RundownEntryKind.Historical)
                    {
                        DateTime localStart = entry.ActualStartedAtUtc.HasValue
                            ? BroadcastDisplayHelper.ConvertToStationLocal(entry.ActualStartedAtUtc.Value, _store)
                            : stationNow;
                        var (sym, txt, col, bg, bdr) = FormatHistoricalStatus(entry.PlaybackState);
                        built.Add(new PlaylistGridRow
                        {
                            Id = entry.EntryId,
                            MediaId = entry.MediaId,
                            HourBucket = localStart.Hour,
                            TimeDisplay = localStart.ToString("HH:mm:ss"),
                            PlaceDisplay = "HIST",
                            StatusSymbol = sym,
                            StatusText = txt,
                            StatusTooltip = string.IsNullOrWhiteSpace(entry.ErrorMessage)
                                ? $"Actual start ({_store.StationTimeZoneId}): {localStart:HH:mm:ss} • Played: {TimeSpan.FromMilliseconds(entry.PlayedDurationMs):mm\\:ss} / Expected: {TimeSpan.FromMilliseconds(entry.ExpectedDurationMs):mm\\:ss}"
                                : $"Failed: {entry.ErrorMessage}",
                            StatusColor = col,
                            StatusBadgeBg = bg,
                            StatusBadgeBorder = bdr,
                            Title = !string.IsNullOrWhiteSpace(entry.ClientName) && string.Equals(entry.CategoryName, "Advertisements", StringComparison.OrdinalIgnoreCase)
                                ? $"{entry.Title} ({entry.ClientName})"
                                : entry.Title,
                            Artist = string.IsNullOrWhiteSpace(entry.Artist) ? entry.ClientName : entry.Artist,
                            DurationMs = entry.ExpectedDurationMs > 0 ? entry.ExpectedDurationMs : entry.PlayedDurationMs,
                            PlayCount = entryMedia?.PlayCount ?? 1,
                            LastPlayedDisplay = entryMedia?.LastPlayedUtc.HasValue == true
                                ? BroadcastDisplayHelper.FormatLastPlayed(entryMedia.LastPlayedUtc, _store)
                                : localStart.ToString("dd MMM HH:mm"),
                            MediaAssetDisplay = $"{ShortCat(entry.CategoryName)}-{entry.MediaNumber}",
                            IndicatorDisplay = entry.SyncedToRtms == true ? "✓ RTMS" : "",
                            IsHistorical = true,
                            IsProtected = entry.IsProtected,
                            IsRtmsLocked = entry.IsRtmsLocked
                        });
                    }
                    else if (entry.Kind == RundownEntryKind.OnAir)
                    {
                        var np = telemetry?.NowPlaying;
                        var onAirStatus = telemetry?.Status ?? rundown.EngineStatus;
                        bool isPaused = onAirStatus == PlaybackStatus.Paused;
                        built.Add(new PlaylistGridRow
                        {
                            Id = entry.EntryId,
                            MediaId = entry.MediaId,
                            HourBucket = stationNow.Hour,
                            TimeDisplay = stationNow.ToString("HH:mm:ss"),
                            PlaceDisplay = "AIR",
                            StatusSymbol = isPaused ? "⏸" : "▶",
                            StatusText = isPaused ? "PAUSED" : "PLAYING",
                            StatusTooltip = telemetry != null
                                ? $"On Air • Elapsed {TimeSpan.FromMilliseconds(telemetry.ElapsedMs):mm\\:ss} / Remaining -{TimeSpan.FromMilliseconds(telemetry.RemainingMs):mm\\:ss}"
                                : "Currently playing On-Air",
                            StatusColor = isPaused ? AirLogPalette.AmberFg : AirLogPalette.GreenFg,
                            StatusBadgeBg = isPaused ? AirLogPalette.AmberBg : AirLogPalette.GreenBg,
                            StatusBadgeBorder = isPaused ? AirLogPalette.AmberBorder : AirLogPalette.GreenBorder,
                            Title = entry.Title,
                            Artist = entry.Artist,
                            DurationMs = entry.DurationMs,
                            PlayCount = entryMedia?.PlayCount ?? (np?.PlayCount ?? 0),
                            LastPlayedDisplay = BroadcastDisplayHelper.FormatLastPlayed(entryMedia?.LastPlayedUtc ?? np?.LastPlayedUtc, _store),
                            MediaAssetDisplay = $"{ShortCat(entry.CategoryName)}-{entry.MediaNumber}",
                            IndicatorDisplay = np != null ? BuildIndicators(np) : (entry.IsRtmsLocked ? "RTMS" : ""),
                            IsCurrentPlaying = true,
                            IsProtected = entry.IsProtected,
                            IsRtmsLocked = entry.IsRtmsLocked,
                            IsVoiceTrack = entry.IsVoiceTrack,
                            SourceQueueItem = np
                        });
                    }
                    else if (entry.Kind == RundownEntryKind.Queued)
                    {
                        upcomingLookup.TryGetValue(entry.EntryId, out var q);
                        int idx = Math.Max(0, (entry.QueuePosition ?? 1) - 1);
                        bool isNext = entry.IsNext || idx == 0;
                        string displayTime = !string.IsNullOrWhiteSpace(entry.ScheduledTime)
                            ? entry.ScheduledTime
                            : entry.EstimatedAirTime;
                        if (string.IsNullOrWhiteSpace(displayTime))
                            displayTime = q?.DisplayTime ?? "--:--:--";
                        bool unplayable = entry.IsMissing || !string.IsNullOrWhiteSpace(entry.UnplayableReason);
                        built.Add(new PlaylistGridRow
                        {
                            Id = entry.EntryId,
                            MediaId = entry.MediaId,
                            QueueIndex = idx,
                            HourBucket = ParseHourBucket(displayTime, stationNow.Hour),
                            TimeDisplay = displayTime,
                            PlaceDisplay = isNext ? "NEXT" : $"#{entry.QueuePosition ?? (idx + 1)}",
                            StatusSymbol = unplayable ? "⊗" : (isNext ? "▸" : (entry.IsRtmsLocked ? "🔒" : (entry.IsLocalScheduledLocked ? "📌" : "•"))),
                            StatusText = unplayable ? "MISSING" : (isNext ? "NEXT" : (entry.IsRtmsLocked ? "RTMS LOCK" : "QUEUED")),
                            StatusTooltip = unplayable
                                ? (entry.UnplayableReason ?? $"Missing media file: {entry.FilePath}")
                                : (entry.IsRtmsLocked ? $"RTMS Locked Commercial ({entry.ClientName} / {entry.ContractNumber})" : $"Origin: {entry.ItemOrigin}"),
                            StatusColor = unplayable
                                ? AirLogPalette.RedFg
                                : (isNext ? AirLogPalette.BlueFg : (entry.IsRtmsLocked ? AirLogPalette.PurpleFg : (entry.IsVoiceTrack ? AirLogPalette.TealFg : AirLogPalette.SlateFg))),
                            StatusBadgeBg = unplayable
                                ? AirLogPalette.RedBg
                                : (isNext ? AirLogPalette.BlueBg : (entry.IsRtmsLocked ? AirLogPalette.PurpleBg : (entry.IsVoiceTrack ? AirLogPalette.TealBg : AirLogPalette.SlateBg))),
                            StatusBadgeBorder = unplayable
                                ? AirLogPalette.RedBorder
                                : (isNext ? AirLogPalette.BlueBorder : (entry.IsRtmsLocked ? AirLogPalette.PurpleBorder : (entry.IsVoiceTrack ? AirLogPalette.TealBorder : AirLogPalette.SlateBorder))),
                            Title = entry.IsCopy ? $"{entry.Title} [Copy]" : entry.Title,
                            Artist = string.IsNullOrWhiteSpace(entry.Artist) ? entry.ClientName : entry.Artist,
                            DurationMs = entry.DurationMs,
                            PlayCount = entryMedia?.PlayCount ?? (q?.PlayCount ?? 0),
                            LastPlayedDisplay = BroadcastDisplayHelper.FormatLastPlayed(entryMedia?.LastPlayedUtc ?? q?.LastPlayedUtc, _store),
                            MediaAssetDisplay = $"{ShortCat(entry.CategoryName)}-{entry.MediaNumber}",
                            IndicatorDisplay = q != null ? BuildIndicators(q) : (entry.IsVoiceTrack ? "VT" : (entry.IsRtmsLocked ? "RTMS" : "")),
                            IsNextToPlay = isNext,
                            IsProtected = entry.IsProtected,
                            IsRtmsLocked = entry.IsRtmsLocked,
                            IsMissingOrUnplayable = unplayable,
                            IsVoiceTrack = entry.IsVoiceTrack,
                            IsSavedVoiceTrack = entry.IsVoiceTrack && entry.HasSavedVoiceTrack,
                            IsUnsavedVoiceTrack = entry.IsVoiceTrack && !entry.HasSavedVoiceTrack,
                            SourceQueueItem = q
                        });
                    }
                    else if (entry.Kind == RundownEntryKind.ScheduledFuture)
                    {
                        string displayTime = entry.ScheduledTime.Length == 5 ? $"{entry.ScheduledTime}:00" : entry.ScheduledTime;
                        built.Add(new PlaylistGridRow
                        {
                            Id = entry.EntryId,
                            MediaId = entry.MediaId,
                            HourBucket = ParseHourBucket(displayTime, stationNow.Hour),
                            TimeDisplay = string.IsNullOrWhiteSpace(displayTime) ? "--:--:--" : displayTime,
                            PlaceDisplay = "SCH",
                            StatusSymbol = entry.IsRtmsLocked ? "🔒" : "📅",
                            StatusText = "SCHEDULED",
                            StatusTooltip = entry.IsRtmsLocked
                                ? $"Future RTMS Commercial ({entry.ClientName} / {entry.ContractNumber}) at {entry.ScheduledTime}"
                                : $"Future Scheduled Event at {entry.ScheduledTime}",
                            StatusColor = entry.IsRtmsLocked ? AirLogPalette.PurpleFg : AirLogPalette.BlueFg,
                            StatusBadgeBg = entry.IsRtmsLocked ? AirLogPalette.PurpleBg : AirLogPalette.BlueBg,
                            StatusBadgeBorder = entry.IsRtmsLocked ? AirLogPalette.PurpleBorder : AirLogPalette.BlueBorder,
                            Title = entry.Title,
                            Artist = string.IsNullOrWhiteSpace(entry.Artist) ? entry.ClientName : entry.Artist,
                            DurationMs = entry.DurationMs,
                            PlayCount = entryMedia?.PlayCount ?? 0,
                            LastPlayedDisplay = entryMedia?.LastPlayedUtc.HasValue == true
                                ? BroadcastDisplayHelper.FormatLastPlayed(entryMedia.LastPlayedUtc, _store)
                                : "Scheduled",
                            MediaAssetDisplay = !string.IsNullOrWhiteSpace(entry.MediaNumber) ? $"{ShortCat(entry.CategoryName)}-{entry.MediaNumber}" : "SCH",
                            IndicatorDisplay = entry.IsRtmsLocked ? "RTMS" : "SCHED",
                            IsScheduledFuture = true,
                            IsProtected = entry.IsProtected,
                            IsRtmsLocked = entry.IsRtmsLocked
                        });
                    }
                }
            }
            else
            {
                var queue = LiveQueue;

                // Fallback projection when CurrentRundown has not loaded yet
                foreach (var log in _store.TodayPlaybackLogs)
                {
                    if (log.CompletionStatus == PlaybackRecordStatus.Started &&
                        string.Equals(log.Id, telemetry?.ActivePlaybackEventId, StringComparison.Ordinal))
                        continue;

                    var localStart = BroadcastDisplayHelper.ConvertToStationLocal(log.StartedAtUtc, _store);
                    var (sym, txt, col, bg, bdr) = FormatHistoricalStatus(log.CompletionStatus);
                    mediaStats.TryGetValue(log.MediaId, out var histMedia);
                    built.Add(new PlaylistGridRow
                    {
                        Id = log.Id,
                        MediaId = log.MediaId,
                        HourBucket = localStart.Hour,
                        TimeDisplay = localStart.ToString("HH:mm:ss"),
                        PlaceDisplay = "HIST",
                        StatusSymbol = sym,
                        StatusText = txt,
                        StatusTooltip = string.IsNullOrWhiteSpace(log.ErrorMessage)
                            ? $"Actual start ({_store.StationTimeZoneId}): {localStart:HH:mm:ss} • Played: {TimeSpan.FromMilliseconds(log.PlayedDurationMs):mm\\:ss} / Expected: {TimeSpan.FromMilliseconds(log.ExpectedDurationMs):mm\\:ss}"
                            : $"Failed: {log.ErrorMessage}",
                        StatusColor = col,
                        StatusBadgeBg = bg,
                        StatusBadgeBorder = bdr,
                        Title = !string.IsNullOrWhiteSpace(log.ClientName) && string.Equals(log.MediaCategory, "Advertisements", StringComparison.OrdinalIgnoreCase)
                            ? $"{log.MediaTitle} ({log.ClientName})"
                            : log.MediaTitle,
                        Artist = string.IsNullOrWhiteSpace(log.MediaArtist) ? log.ClientName : log.MediaArtist,
                        DurationMs = log.ExpectedDurationMs > 0 ? log.ExpectedDurationMs : log.PlayedDurationMs,
                        PlayCount = histMedia?.PlayCount ?? 1,
                        LastPlayedDisplay = histMedia?.LastPlayedUtc.HasValue == true
                            ? BroadcastDisplayHelper.FormatLastPlayed(histMedia.LastPlayedUtc, _store)
                            : localStart.ToString("dd MMM HH:mm"),
                        MediaAssetDisplay = $"{ShortCat(log.MediaCategory)}-{log.MediaNumber}",
                        IndicatorDisplay = log.SyncedToRtms ? "✓ RTMS" : "",
                        IsHistorical = true,
                        SourceLogItem = log
                    });
                }

                if (telemetry?.NowPlaying != null && telemetry.Status != PlaybackStatus.Stopped)
                {
                    var np = telemetry.NowPlaying;
                    mediaStats.TryGetValue(np.MediaId, out var npMedia);
                    bool fallbackPaused = telemetry.Status == PlaybackStatus.Paused;
                    built.Add(new PlaylistGridRow
                    {
                        Id = np.Id,
                        MediaId = np.MediaId,
                        HourBucket = stationNow.Hour,
                        TimeDisplay = stationNow.ToString("HH:mm:ss"),
                        PlaceDisplay = "AIR",
                        StatusSymbol = fallbackPaused ? "⏸" : "▶",
                        StatusText = fallbackPaused ? "PAUSED" : "PLAYING",
                        StatusTooltip = $"On Air • Elapsed {TimeSpan.FromMilliseconds(telemetry.ElapsedMs):mm\\:ss} / Remaining -{TimeSpan.FromMilliseconds(telemetry.RemainingMs):mm\\:ss}",
                        StatusColor = fallbackPaused ? AirLogPalette.AmberFg : AirLogPalette.GreenFg,
                        StatusBadgeBg = fallbackPaused ? AirLogPalette.AmberBg : AirLogPalette.GreenBg,
                        StatusBadgeBorder = fallbackPaused ? AirLogPalette.AmberBorder : AirLogPalette.GreenBorder,
                        Title = np.Title,
                        Artist = np.Artist,
                        DurationMs = np.DurationMs,
                        PlayCount = npMedia?.PlayCount ?? np.PlayCount,
                        LastPlayedDisplay = BroadcastDisplayHelper.FormatLastPlayed(npMedia?.LastPlayedUtc ?? np.LastPlayedUtc, _store),
                        MediaAssetDisplay = $"{ShortCat(np.CategoryName)}-{np.MediaNumber}",
                        IndicatorDisplay = BuildIndicators(np),
                        IsCurrentPlaying = true,
                        IsProtected = np.IsProtected,
                        IsRtmsLocked = np.IsRtmsLocked,
                        IsVoiceTrack = np.IsVoiceTrack,
                        SourceQueueItem = np
                    });
                }

                for (int i = 0; i < queue.Count; i++)
                {
                    var q = queue[i];
                    if (q.IsCurrentPlaying) continue;
                    bool isNext = i == 0;
                    int hourBucket = ParseHourBucket(q.DisplayTime, stationNow.Hour);
                    bool unplayable = q.IsMissing || !string.IsNullOrWhiteSpace(q.UnplayableReason);
                    mediaStats.TryGetValue(q.MediaId, out var qMedia);
                    built.Add(new PlaylistGridRow
                    {
                        Id = q.Id,
                        MediaId = q.MediaId,
                        QueueIndex = i,
                        HourBucket = hourBucket,
                        TimeDisplay = q.DisplayTime,
                        PlaceDisplay = isNext ? "NEXT" : $"#{q.Position}",
                        StatusSymbol = unplayable ? "⊗" : (isNext ? "▸" : (q.IsRtmsLocked ? "🔒" : "•")),
                        StatusText = unplayable ? "MISSING" : (isNext ? "NEXT" : (q.IsRtmsLocked ? "RTMS LOCK" : q.StateBadgeText)),
                        StatusTooltip = unplayable
                            ? (q.UnplayableReason ?? $"Missing media file: {q.FilePath}")
                            : (q.IsRtmsLocked ? $"RTMS Locked Commercial ({q.ClientName} / {q.ContractNumber})" : $"Source: {q.AddedBy}"),
                        StatusColor = unplayable
                            ? AirLogPalette.RedFg
                            : (isNext ? AirLogPalette.BlueFg : (q.IsRtmsLocked ? AirLogPalette.PurpleFg : AirLogPalette.SlateFg)),
                        StatusBadgeBg = unplayable
                            ? AirLogPalette.RedBg
                            : (isNext ? AirLogPalette.BlueBg : (q.IsRtmsLocked ? AirLogPalette.PurpleBg : AirLogPalette.SlateBg)),
                        StatusBadgeBorder = unplayable
                            ? AirLogPalette.RedBorder
                            : (isNext ? AirLogPalette.BlueBorder : (q.IsRtmsLocked ? AirLogPalette.PurpleBorder : AirLogPalette.SlateBorder)),
                        Title = q.IsCopy ? $"{q.Title} [Copy]" : q.Title,
                        Artist = string.IsNullOrWhiteSpace(q.Artist) ? q.ClientName : q.Artist,
                        DurationMs = q.DurationMs,
                        PlayCount = qMedia?.PlayCount ?? q.PlayCount,
                        LastPlayedDisplay = BroadcastDisplayHelper.FormatLastPlayed(qMedia?.LastPlayedUtc ?? q.LastPlayedUtc, _store),
                        MediaAssetDisplay = $"{ShortCat(q.CategoryName)}-{q.MediaNumber}",
                        IndicatorDisplay = BuildIndicators(q),
                        IsNextToPlay = isNext,
                        IsProtected = q.IsProtected,
                        IsRtmsLocked = q.IsRtmsLocked,
                        IsMissingOrUnplayable = unplayable,
                        IsVoiceTrack = q.IsVoiceTrack,
                        IsSavedVoiceTrack = q.IsVoiceTrack && q.HasSavedVoiceTrack,
                        IsUnsavedVoiceTrack = q.IsVoiceTrack && !q.HasSavedVoiceTrack,
                        SourceQueueItem = q
                    });
                }
            }
        }
        else if (tab.SavedPlaylist != null)
        {
            // Opened saved station playlist tab
            int pos = 1;
            foreach (var pi in tab.SavedPlaylist.Items.OrderBy(x => x.Position))
            {
                mediaStats.TryGetValue(pi.MediaId, out var sMedia);
                built.Add(new PlaylistGridRow
                {
                    Id = pi.Id,
                    MediaId = pi.MediaId,
                    HourBucket = _selectedHour,
                    TimeDisplay = "--:--:--",
                    PlaceDisplay = $"#{pos++}",
                    StatusSymbol = "•",
                    StatusText = "SAVED",
                    StatusTooltip = $"Saved in playlist '{tab.SavedPlaylist.Name}' (Crossfade {pi.CrossfadeMs}ms)",
                    StatusColor = AirLogPalette.SlateFg,
                    StatusBadgeBg = AirLogPalette.SlateBg,
                    StatusBadgeBorder = AirLogPalette.SlateBorder,
                    Title = pi.Title,
                    Artist = pi.Artist,
                    DurationMs = pi.DurationMs,
                    PlayCount = sMedia?.PlayCount ?? 0,
                    LastPlayedDisplay = BroadcastDisplayHelper.FormatLastPlayed(sMedia?.LastPlayedUtc, _store),
                    MediaAssetDisplay = ShortCat(pi.CategoryName),
                    IndicatorDisplay = pi.CrossfadeMs != 1500 ? "✎ Fade" : ""
                });
            }
        }
        else if (DateTime.TryParseExact(tab.DateYyyyMmDd, "yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.None, out var tabDate) && tabDate.Date > _store.GetStationNow().Date)
        {
            // Future schedule date tab (materialized RTMS/local scheduled events for that date)
            var events = await _store.Client.GetScheduleEventsAsync(tab.DateYyyyMmDd);
            var scheduleMap = _store.Schedules.ToDictionary(s => s.Id, s => s, StringComparer.OrdinalIgnoreCase);
            int pos = 1;
            foreach (var ev in events.OrderBy(x => x.ScheduledTime).ThenBy(x => x.Priority))
            {
                MediaItemDto? evMedia = null;
                if (!string.IsNullOrWhiteSpace(ev.MediaId))
                    mediaStats.TryGetValue(ev.MediaId, out evMedia);

                scheduleMap.TryGetValue(ev.ScheduleId, out var parentSched);
                bool isRtms = parentSched?.RtmsScheduleId.HasValue == true || !string.IsNullOrWhiteSpace(parentSched?.ContractNumber);
                string stationEventTime = BroadcastDisplayHelper.FormatEventStationTime(ev, _store);
                if (stationEventTime.Length == 5) stationEventTime = $"{stationEventTime}:00";
                built.Add(new PlaylistGridRow
                {
                    Id = ev.Id,
                    MediaId = ev.MediaId ?? string.Empty,
                    HourBucket = ParseHourBucket(stationEventTime, _selectedHour),
                    TimeDisplay = stationEventTime,
                    PlaceDisplay = $"#{pos++}",
                    StatusSymbol = isRtms ? "🔒" : "📅",
                    StatusText = ev.ExecutionStatus.ToString().ToUpperInvariant(),
                    StatusTooltip = isRtms
                        ? $"RTMS Scheduled ({parentSched?.ClientName} / {parentSched?.ContractNumber}) • Priority {ev.Priority}"
                        : $"Scheduled Event • Priority {ev.Priority}",
                    StatusColor = isRtms ? AirLogPalette.PurpleFg : AirLogPalette.BlueFg,
                    StatusBadgeBg = isRtms ? AirLogPalette.PurpleBg : AirLogPalette.BlueBg,
                    StatusBadgeBorder = isRtms ? AirLogPalette.PurpleBorder : AirLogPalette.BlueBorder,
                    Title = !string.IsNullOrWhiteSpace(evMedia?.Title)
                        ? evMedia.Title
                        : (!string.IsNullOrWhiteSpace(ev.EventName) ? ev.EventName : (string.IsNullOrWhiteSpace(ev.Notes) ? ev.EventType : ev.Notes)),
                    Artist = !string.IsNullOrWhiteSpace(parentSched?.ClientName) ? parentSched.ClientName : (evMedia?.Artist ?? "Scheduler"),
                    DurationMs = evMedia?.DurationMs ?? 0,
                    PlayCount = evMedia?.PlayCount ?? 0,
                    LastPlayedDisplay = evMedia?.LastPlayedUtc.HasValue == true
                        ? BroadcastDisplayHelper.FormatLastPlayed(evMedia.LastPlayedUtc, _store)
                        : "Scheduled",
                    MediaAssetDisplay = evMedia != null ? $"{ShortCat(evMedia.CategoryName)}-{evMedia.MediaNumber}" : "SCH",
                    IndicatorDisplay = isRtms ? "RTMS" : "LOCAL",
                    IsRtmsLocked = isRtms
                });
            }
        }
        else
        {
            // Opened historical date log tab (read-only verified playback history)
            var histLogs = await _store.Client.GetPlaybackLogsByDateAsync(tab.DateYyyyMmDd, 500);
            foreach (var log in histLogs)
            {
                var localStart = BroadcastDisplayHelper.ConvertToStationLocal(log.StartedAtUtc, _store);
                var (sym, txt, col, bg, bdr) = FormatHistoricalStatus(log.CompletionStatus);
                mediaStats.TryGetValue(log.MediaId, out var histMedia);
                built.Add(new PlaylistGridRow
                {
                    Id = log.Id,
                    MediaId = log.MediaId,
                    HourBucket = localStart.Hour,
                    TimeDisplay = localStart.ToString("HH:mm:ss"),
                    PlaceDisplay = "HIST",
                    StatusSymbol = sym,
                    StatusText = txt,
                    StatusTooltip = $"Verified log ({_store.StationTimeZoneId}) • Played {TimeSpan.FromMilliseconds(log.PlayedDurationMs):mm\\:ss}",
                    StatusColor = col,
                    StatusBadgeBg = bg,
                    StatusBadgeBorder = bdr,
                    Title = log.MediaTitle,
                    Artist = log.MediaArtist,
                    DurationMs = log.ExpectedDurationMs > 0 ? log.ExpectedDurationMs : log.PlayedDurationMs,
                    PlayCount = histMedia?.PlayCount ?? 0,
                    LastPlayedDisplay = histMedia?.LastPlayedUtc.HasValue == true
                        ? BroadcastDisplayHelper.FormatLastPlayed(histMedia.LastPlayedUtc, _store)
                        : localStart.ToString("dd MMM HH:mm"),
                    MediaAssetDisplay = $"{ShortCat(log.MediaCategory)}-{log.MediaNumber}",
                    IndicatorDisplay = log.SyncedToRtms ? "✓ RTMS" : "",
                    IsHistorical = true,
                    SourceLogItem = log
                });
            }
        }

        if (generation != Volatile.Read(ref _rebuildGeneration))
            return;

        _allLiveRows = built;
        ApplyLiveFilterAndNavigation();
    }

    public void SetRundownFilterMode(string mode)
    {
        _filterMode = string.IsNullOrWhiteSpace(mode) ? "ALL" : mode.Trim().ToUpperInvariant();
        ApplyLiveFilterAndNavigation();
    }

    public void SetRundownSearchFilter(string text)
    {
        _searchText = text?.Trim() ?? string.Empty;
        if (RundownSearchBox != null && RundownSearchBox.Text != _searchText)
            RundownSearchBox.Text = _searchText;
        ApplyLiveFilterAndNavigation();
    }

    public void JumpToHour(int hour)
    {
        _selectedHour = Math.Clamp(hour, 0, 23);
        var match = _rows.FirstOrDefault(r => r.HourBucket == _selectedHour && !r.IsHistorical)
                    ?? _rows.FirstOrDefault(r => r.HourBucket == _selectedHour);
        if (match != null)
        {
            PlaylistGrid.SelectedItem = match;
            PlaylistGrid.ScrollIntoView(match);
            WidgetStatusText.Text = $"Jumped to Hour {_selectedHour:D2}:00 ('{match.Title}').";
        }
        else
        {
            WidgetStatusText.Text = $"No items currently scheduled in Hour {_selectedHour:D2}:00.";
        }
        UpdateHourCounter();
        RebuildHourJumpStrip();
    }

    private void ApplyLiveFilterAndNavigation()
    {
        IEnumerable<PlaylistGridRow> filtered = _allLiveRows;

        if (_activeTabId == "__LIVE__")
        {
            filtered = _filterMode switch
            {
                "UPCOMING" => filtered.Where(r => !r.IsHistorical),
                "ADS" => filtered.Where(r => r.IsRtmsLocked || r.MediaAssetDisplay.StartsWith("ADV", StringComparison.OrdinalIgnoreCase)),
                "HISTORY" => filtered.Where(r => r.IsHistorical),
                _ => filtered
            };
        }

        if (!string.IsNullOrWhiteSpace(_searchText))
        {
            string q = _searchText.Trim();
            filtered = filtered.Where(r =>
                r.Title.Contains(q, StringComparison.OrdinalIgnoreCase) ||
                r.Artist.Contains(q, StringComparison.OrdinalIgnoreCase) ||
                r.MediaAssetDisplay.Contains(q, StringComparison.OrdinalIgnoreCase) ||
                r.StatusText.Contains(q, StringComparison.OrdinalIgnoreCase));
        }

        _rows = filtered.ToList();
        PlaylistGrid.ItemsSource = _rows;

        if (RundownNavBar != null)
            RundownNavBar.Visibility = _activeTabId == "__LIVE__" ? Visibility.Visible : Visibility.Collapsed;

        UpdateFilterChipsAppearance();
        RebuildHourJumpStrip();
        UpdateHourCounter();
        UpdateToolbarButtonStates();
    }

    private void UpdateFilterChipsAppearance()
    {
        int histCount = _allLiveRows.Count(r => r.IsHistorical);
        if (FilterHistoryBtn != null) FilterHistoryBtn.Content = $"History ({histCount})";

        void StyleChip(Button? btn, string mode)
        {
            if (btn == null) return;
            bool active = _filterMode == mode;
            btn.Background = new SolidColorBrush(active ? Color.FromRgb(30, 95, 168) : Color.FromRgb(22, 32, 48));
            btn.BorderBrush = new SolidColorBrush(active ? Color.FromRgb(96, 165, 250) : Color.FromRgb(45, 61, 86));
            btn.Foreground = active ? Brushes.White : new SolidColorBrush(Color.FromRgb(203, 213, 225));
            btn.FontWeight = active ? FontWeights.Bold : FontWeights.Normal;
        }

        StyleChip(FilterAllBtn, "ALL");
        StyleChip(FilterUpcomingBtn, "UPCOMING");
        StyleChip(FilterAdsBtn, "ADS");
        StyleChip(FilterHistoryBtn, "HISTORY");
    }

    private void RebuildHourJumpStrip()
    {
        if (HourJumpStripPanel == null) return;
        HourJumpStripPanel.Children.Clear();
        if (_activeTabId != "__LIVE__") return;

        var nowPill = new Button
        {
            Content = "◎ NOW",
            Padding = new Thickness(7, 2, 7, 2),
            Margin = new Thickness(0, 0, 4, 0),
            FontSize = 10.5,
            FontWeight = FontWeights.Bold,
            Background = new SolidColorBrush(Color.FromRgb(20, 83, 45)),
            BorderBrush = new SolidColorBrush(Color.FromRgb(34, 197, 94)),
            BorderThickness = new Thickness(1),
            Foreground = Brushes.White,
            Cursor = Cursors.Hand,
            ToolTip = "Jump straight to On-Air / Next track"
        };
        nowPill.Click += async (_, _) => await FocusNowAsync();
        HourJumpStripPanel.Children.Add(nowPill);

        var distinctHours = _allLiveRows
            .Select(r => r.HourBucket)
            .Distinct()
            .OrderBy(h => h)
            .ToList();

        foreach (int hr in distinctHours)
        {
            int count = _allLiveRows.Count(r => r.HourBucket == hr && !r.IsHistorical);
            int histCount = _allLiveRows.Count(r => r.HourBucket == hr && r.IsHistorical);
            bool active = hr == _selectedHour;
            int targetHour = hr;
            var chip = new Button
            {
                Content = count > 0 ? $"{hr:D2}:00 ({count})" : $"{hr:D2}:00",
                Padding = new Thickness(7, 2, 7, 2),
                Margin = new Thickness(0, 0, 3, 0),
                FontSize = 10.5,
                FontFamily = new FontFamily("Consolas"),
                FontWeight = active ? FontWeights.Bold : FontWeights.Normal,
                Background = new SolidColorBrush(active ? Color.FromRgb(30, 58, 95) : Color.FromRgb(18, 28, 42)),
                BorderBrush = new SolidColorBrush(active ? Color.FromRgb(96, 165, 250) : Color.FromRgb(45, 61, 86)),
                BorderThickness = new Thickness(1),
                Foreground = new SolidColorBrush(active ? Colors.White : (count == 0 && histCount > 0 ? Color.FromRgb(100, 116, 139) : Color.FromRgb(203, 213, 225))),
                Cursor = Cursors.Hand,
                ToolTip = $"Jump to Hour {hr:D2}:00 ({count} active/upcoming, {histCount} played)"
            };
            chip.Click += (_, _) => JumpToHour(targetHour);
            HourJumpStripPanel.Children.Add(chip);
        }
    }

    private void FilterChip_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button btn && btn.Tag is string mode)
            SetRundownFilterMode(mode);
    }

    private void RundownSearchBox_TextChanged(object sender, TextChangedEventArgs e)
    {
        _searchText = RundownSearchBox.Text?.Trim() ?? string.Empty;
        if (RundownSearchClearBtn != null)
            RundownSearchClearBtn.Visibility = string.IsNullOrEmpty(_searchText) ? Visibility.Collapsed : Visibility.Visible;
        ApplyLiveFilterAndNavigation();
    }

    private void RundownSearchClearBtn_Click(object sender, RoutedEventArgs e)
    {
        if (RundownSearchBox != null) RundownSearchBox.Text = string.Empty;
        SetRundownSearchFilter(string.Empty);
    }

    private static (string Symbol, string Text, Brush Color, Brush BadgeBg, Brush BadgeBorder) FormatHistoricalStatus(PlaybackRecordStatus status) => status switch
    {
        PlaybackRecordStatus.Completed => ("●", "COMPLETED", AirLogPalette.GreenFg, AirLogPalette.GreenBg, AirLogPalette.GreenBorder),
        PlaybackRecordStatus.Started => ("▶", "STARTED", AirLogPalette.TealFg, AirLogPalette.TealBg, AirLogPalette.TealBorder),
        PlaybackRecordStatus.PartiallyPlayed or PlaybackRecordStatus.Interrupted => ("◐", "PARTIAL", AirLogPalette.AmberFg, AirLogPalette.AmberBg, AirLogPalette.AmberBorder),
        PlaybackRecordStatus.Missed => ("⚠", "MISSED", AirLogPalette.MissedFg, AirLogPalette.MissedBg, AirLogPalette.MissedBorder),
        PlaybackRecordStatus.Skipped or PlaybackRecordStatus.Cancelled => ("○", status.ToString().ToUpperInvariant(), AirLogPalette.SlateFg, AirLogPalette.SlateBg, AirLogPalette.SlateBorder),
        PlaybackRecordStatus.Failed => ("⊗", "FAILED", AirLogPalette.RedFg, AirLogPalette.RedBg, AirLogPalette.RedBorder),
        _ => ("•", status.ToString().ToUpperInvariant(), AirLogPalette.SlateFg, AirLogPalette.SlateBg, AirLogPalette.SlateBorder)
    };

    private static string ShortCat(string category) => string.IsNullOrWhiteSpace(category)
        ? "MED"
        : category.Length <= 3 ? category.ToUpperInvariant() : category[..3].ToUpperInvariant();

    private static string BuildIndicators(QueueItemDto q)
    {
        var tags = new List<string>();
        if (q.IsVoiceTrack)
        {
            string link = (!string.IsNullOrEmpty(q.LinkedPrevMediaId) ? "↑" : "") + "VT" + (!string.IsNullOrEmpty(q.LinkedNextMediaId) ? "↓" : "");
            tags.Add(link);
        }
        if (q.HasAcceptedSegueEdit) tags.Add("✎Seg");
        if (q.HasAcceptedMediaEdit) tags.Add("✎Med");
        return string.Join(" ", tags);
    }

    private static int ParseHourBucket(string timeStr, int fallback)
    {
        if (!string.IsNullOrWhiteSpace(timeStr) && timeStr.Length >= 2 && int.TryParse(timeStr[..2], out int h) && h is >= 0 and <= 23)
            return h;
        return fallback;
    }

    private void UpdateHourCounter()
    {
        // Exclude completed historical items from remaining future scheduled duration
        long scheduledMs = _rows.Where(r => !r.IsHistorical && r.HourBucket == _selectedHour).Sum(r => Math.Max(0, r.DurationMs));
        long selectedMs = PlaylistGrid.SelectedItems.OfType<PlaylistGridRow>().Sum(r => Math.Max(0, r.DurationMs));
        long hourCapacityMs = 3_600_000;
        long deltaMs = hourCapacityMs - scheduledMs;

        HourCounterLabelText.Text = $"Hour {_selectedHour:D2}:00";
        HourScheduledText.Text = $"Scheduled: {FormatMinutesSeconds(scheduledMs)}";
        if (deltaMs >= 0)
        {
            HourRemainingText.Text = $"Remaining: {FormatMinutesSeconds(deltaMs)}";
            HourRemainingText.Foreground = new SolidColorBrush(Color.FromRgb(74, 222, 128));
        }
        else
        {
            HourRemainingText.Text = $"Overrun: +{FormatMinutesSeconds(-deltaMs)}";
            HourRemainingText.Foreground = new SolidColorBrush(Color.FromRgb(248, 113, 113));
        }
        HourSelectedText.Text = $"Selected: {FormatMinutesSeconds(selectedMs)}";
    }

    private static string FormatMinutesSeconds(long ms)
    {
        var ts = TimeSpan.FromMilliseconds(Math.Max(0, ms));
        int totalMinutes = (int)ts.TotalMinutes;
        return $"{totalMinutes:D2}:{ts.Seconds:D2}";
    }

    private void UpdateToolbarButtonStates()
    {
        bool canEditLive = ActiveTab.Id == "__LIVE__" && !ActiveTab.IsReadOnly;
        var selected = PlaylistGrid.SelectedItems.OfType<PlaylistGridRow>().ToList();
        var eligibleFuture = selected.Where(r => r.QueueIndex.HasValue && !r.IsHistorical && !r.IsCurrentPlaying).ToList();

        JumpBtn.IsEnabled = canEditLive && eligibleFuture.Count == 1 && !eligibleFuture[0].IsProtected && !eligibleFuture[0].IsMissingOrUnplayable;
        MoveBtn.IsEnabled = canEditLive && eligibleFuture.Count >= 1 && eligibleFuture.All(r => !r.IsProtected);
        CopyBtn.IsEnabled = canEditLive && eligibleFuture.Count >= 1 && eligibleFuture.All(r => !r.IsProtected);
        ClearBtn.IsEnabled = selected.Count > 0;
        InsertBtn.IsEnabled = canEditLive;
        InsertVtBtn.IsEnabled = canEditLive && CurrentRole != UserRole.TechnicalOperator;

        // Phase 6 contextual editor enablement
        EditVtBtn.IsEnabled = selected.Count == 1 && selected[0].IsVoiceTrack;
        bool consecutiveTwoPlus = eligibleFuture.Count >= 2 &&
                                  eligibleFuture.All(r => !r.IsProtected && !r.IsMissingOrUnplayable) &&
                                  AreConsecutive(eligibleFuture.Select(r => r.QueueIndex!.Value).OrderBy(x => x).ToList());
        SegueEditorBtn.IsEnabled = canEditLive && consecutiveTwoPlus;
        EditMediaBtn.IsEnabled = selected.Count == 1 && !selected[0].IsVoiceTrack && !string.IsNullOrWhiteSpace(selected[0].MediaId);
    }

    private static bool AreConsecutive(List<int> indices)
    {
        for (int i = 1; i < indices.Count; i++)
            if (indices[i] != indices[i - 1] + 1) return false;
        return true;
    }

    private void PlaylistGrid_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        UpdateHourCounter();
        UpdateToolbarButtonStates();
    }

    internal async Task CueSelectedRowAsync()
    {
        if (_store != null &&
            PlaylistGrid.SelectedItem is PlaylistGridRow row &&
            !row.IsMissingOrUnplayable &&
            !string.IsNullOrWhiteSpace(row.MediaId) &&
            CueMediaRequested != null)
        {
            await CueMediaRequested.Invoke(row.MediaId);
            WidgetStatusText.Text = $"🎧 Auditioning '{row.Title}' in PFL / Cue deck.";
        }
    }

    private async void PlaylistGrid_MouseDoubleClick(object sender, MouseButtonEventArgs e) =>
        await CueSelectedRowAsync();

    private async void RefreshWidgetBtn_Click(object sender, RoutedEventArgs e) => await RefreshAsync();

    // ================= PHASE 1.3: NOW =================
    internal async Task FocusNowAsync()
    {
        if (_activeTabId != "__LIVE__")
        {
            _activeTabId = "__LIVE__";
            RebuildOpenedTabs();
            await RebuildRowsForActiveTabAsync();
        }
        else if (_filterMode == "HISTORY" || _filterMode == "ADS" || !string.IsNullOrEmpty(_searchText))
        {
            _filterMode = "ALL";
            _searchText = string.Empty;
            if (RundownSearchBox != null) RundownSearchBox.Text = string.Empty;
            ApplyLiveFilterAndNavigation();
        }

        var target = _rows.FirstOrDefault(r => r.IsCurrentPlaying) ?? _rows.FirstOrDefault(r => r.IsNextToPlay);
        if (target != null)
        {
            PlaylistGrid.SelectedItem = target;
            PlaylistGrid.ScrollIntoView(target);
            _selectedHour = target.HourBucket;
            UpdateHourCounter();
            RebuildHourJumpStrip();
            WidgetStatusText.Text = target.IsCurrentPlaying
                ? $"Centered on currently playing: '{target.Title}'."
                : $"Centered on next-to-play: '{target.Title}'.";
        }
        else
        {
            WidgetStatusText.Text = "No active or queued items in the live playlist.";
        }
    }

    private async void NowBtn_Click(object sender, RoutedEventArgs e) =>
        await FocusNowAsync();

    // ================= PHASE 1.4: JUMP =================
    private async void JumpBtn_Click(object sender, RoutedEventArgs e)
    {
        if (_store == null) return;
        var row = PlaylistGrid.SelectedItems.OfType<PlaylistGridRow>().FirstOrDefault();
        if (row?.SourceQueueItem == null || !row.QueueIndex.HasValue)
        {
            WidgetStatusText.Text = "Select an eligible future queued item to Jump.";
            return;
        }
        var res = await _store.ExecuteRundownCommandAsync(new RundownCommandRequestDto
        {
            Command = RundownCommandType.Jump,
            TargetItemId = row.Id,
            OperatedBy = "STUDIO_OP"
        });
        WidgetStatusText.Text = res.Ok ? $"✔ {res.Message}" : $"⚠ {res.Message}";
    }

    // ================= PHASE 1.5: MOVE =================
    private async void MoveBtn_Click(object sender, RoutedEventArgs e)
    {
        if (_store == null) return;
        var rows = PlaylistGrid.SelectedItems.OfType<PlaylistGridRow>().Where(r => r.QueueIndex.HasValue).ToList();
        if (rows.Count == 0) return;

        int? targetPos = PromptPositionDialog("Move Playlist Item(s)", $"Enter destination queue position (1–{Math.Max(1, LiveQueue.Count)}):", 1);
        if (!targetPos.HasValue) return;

        var res = await _store.ExecuteRundownCommandAsync(new RundownCommandRequestDto
        {
            Command = RundownCommandType.Move,
            ItemIds = rows.Select(r => r.Id).ToList(),
            PositionMode = RundownInsertPositionMode.AtIndex,
            TargetZeroBasedIndex = targetPos.Value - 1,
            OperatedBy = "STUDIO_OP"
        });
        WidgetStatusText.Text = res.Ok ? $"✔ {res.Message}" : $"⚠ {res.Message}";
    }

    // ================= PHASE 1.6: COPY =================
    private async void CopyBtn_Click(object sender, RoutedEventArgs e)
    {
        if (_store == null) return;
        var rows = PlaylistGrid.SelectedItems.OfType<PlaylistGridRow>().Where(r => r.QueueIndex.HasValue).ToList();
        if (rows.Count == 0) return;

        int? targetPos = PromptPositionDialog("Copy Playlist Item(s)", $"Insert {rows.Count} copied item(s) at position (1–{LiveQueue.Count + 1}):", LiveQueue.Count + 1);
        if (!targetPos.HasValue) return;

        var res = await _store.ExecuteRundownCommandAsync(new RundownCommandRequestDto
        {
            Command = RundownCommandType.Copy,
            ItemIds = rows.Select(r => r.Id).ToList(),
            PositionMode = RundownInsertPositionMode.AtIndex,
            TargetZeroBasedIndex = targetPos.Value - 1,
            OperatedBy = "STUDIO_OP"
        });
        WidgetStatusText.Text = res.Ok ? $"✔ {res.Message}" : $"⚠ {res.Message}";
    }

    // ================= PHASE 1.7: CLEAR =================
    private void ClearBtn_Click(object sender, RoutedEventArgs e)
    {
        PlaylistGrid.UnselectAll();
        WidgetStatusText.Text = "Selection cleared (playlist items and playback unaffected).";
    }

    // ================= PHASE 1.8: INSERT =================
    private async void InsertBtn_Click(object sender, RoutedEventArgs e)
    {
        if (_store == null) return;
        int defaultIdx = (PlaylistGrid.SelectedItem is PlaylistGridRow r && r.QueueIndex.HasValue) ? r.QueueIndex.Value : LiveQueue.Count;
        await ShowMediaInsertDialogAsync(isVoiceTrack: false, defaultIdx);
    }

    // ================= PHASE 1.9: INSERT VT =================
    private async void InsertVtBtn_Click(object sender, RoutedEventArgs e)
    {
        if (_store == null) return;
        int defaultIdx = (PlaylistGrid.SelectedItem is PlaylistGridRow r && r.QueueIndex.HasValue) ? r.QueueIndex.Value : LiveQueue.Count;
        await ShowMediaInsertDialogAsync(isVoiceTrack: true, defaultIdx);
    }

    private Task ShowMediaInsertDialogAsync(bool isVoiceTrack, int defaultTargetIndex)
    {
        if (_store == null) return Task.CompletedTask;
        var currentSnap = LiveQueue;
        string? initialAnchorId = defaultTargetIndex >= 0 && defaultTargetIndex < currentSnap.Count
            && !currentSnap[defaultTargetIndex].IsCurrentPlaying
            ? currentSnap[defaultTargetIndex].Id
            : null;

        var win = new Window
        {
            Title = isVoiceTrack ? "Voice Track & Unrecorded VT Slot Picker" : "Universal Media Browser — Insert into Broadcast Air Log",
            Width = 860,
            Height = 580,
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
            defaultCategoryFilterId: isVoiceTrack ? (int)MediaCategoryType.VoiceTracks : null,
            defaultImportCategoryId: isVoiceTrack ? (int)MediaCategoryType.VoiceTracks : (int)MediaCategoryType.Music,
            headerLabel: isVoiceTrack ? "VOICE TRACK BROWSER" : "UNIVERSAL MEDIA BROWSER — AIR LOG");
        if (CueMediaRequested != null)
            browser.CueAssetRequested += asset => CueMediaRequested.Invoke(asset.Id);
        Grid.SetRow(browser, 0);

        var posCombo = new ComboBox { Width = 220, SelectedIndex = 0, Margin = new Thickness(6, 0, 10, 0) };
        posCombo.Items.Add(initialAnchorId != null ? $"At Selected Row (#{defaultTargetIndex + 1})" : $"Selected Position (#{defaultTargetIndex + 1})");
        posCombo.Items.Add("Next-to-Play (#1)");
        posCombo.Items.Add("End of Air Log");

        var dlgStatus = new TextBlock
        {
            Text = "",
            FontSize = 10.5,
            Foreground = new SolidColorBrush(Color.FromRgb(74, 222, 128)),
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(0, 0, 10, 0),
            TextTrimming = TextTrimming.CharacterEllipsis
        };

        async Task InsertChosenBatchAsync(IReadOnlyList<MediaItemDto> chosen, bool closeAfter, bool blankVtSlot = false)
        {
            if (!blankVtSlot && chosen.Count == 0) return;
            var currentQueue = LiveQueue;
            int targetIdx = posCombo.SelectedIndex switch
            {
                1 => 0,
                2 => currentQueue.Count,
                _ => Math.Clamp(defaultTargetIndex, 0, currentQueue.Count)
            };

            string? prevMediaId = isVoiceTrack && targetIdx > 0 && targetIdx - 1 < currentQueue.Count ? currentQueue[targetIdx - 1].MediaId : null;
            string? nextMediaId = isVoiceTrack && targetIdx < currentQueue.Count ? currentQueue[targetIdx].MediaId : null;

            RundownInsertPositionMode mode = posCombo.SelectedIndex switch
            {
                1 => RundownInsertPositionMode.Next,
                2 => RundownInsertPositionMode.End,
                _ => initialAnchorId != null ? RundownInsertPositionMode.BeforeItem : RundownInsertPositionMode.AtIndex
            };

            var req = new RundownCommandRequestDto
            {
                Command = !blankVtSlot && chosen.Count > 1 ? RundownCommandType.InsertBatch : RundownCommandType.Insert,
                MediaId = blankVtSlot ? null : (chosen.Count == 1 ? chosen[0].Id : null),
                MediaIds = !blankVtSlot && chosen.Count > 1 ? chosen.Select(m => m.Id).ToList() : new List<string>(),
                AnchorItemId = mode == RundownInsertPositionMode.BeforeItem ? initialAnchorId : null,
                PositionMode = mode,
                TargetZeroBasedIndex = mode == RundownInsertPositionMode.AtIndex ? targetIdx : null,
                Source = PlaybackSourceType.LiveAssistManual,
                IsVoiceTrack = isVoiceTrack,
                LinkedPrevMediaId = prevMediaId,
                LinkedNextMediaId = nextMediaId,
                OperatedBy = "STUDIO_OP"
            };

            var res = await _store.ExecuteRundownCommandAsync(req);
            WidgetStatusText.Text = res.Ok ? $"✔ {res.Message}" : $"⚠ {res.Message}";
            dlgStatus.Text = WidgetStatusText.Text;
            dlgStatus.Foreground = new SolidColorBrush(res.Ok ? Color.FromRgb(74, 222, 128) : Color.FromRgb(251, 191, 36));
            if (res.Ok && closeAfter)
                win.Close();
        }

        browser.AssetsActivatedRequested += async chosen => await InsertChosenBatchAsync(chosen, closeAfter: false);

        var footerDock = new DockPanel { Margin = new Thickness(0, 8, 0, 0) };
        var btns = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right };
        DockPanel.SetDock(btns, Dock.Right);

        if (isVoiceTrack)
        {
            var blankVtBtn = new Button { Content = "🎙 Insert Unrecorded VT Slot", Padding = new Thickness(11, 6, 11, 6), Margin = new Thickness(0, 0, 8, 0), Background = new SolidColorBrush(Color.FromRgb(124, 58, 237)), Foreground = Brushes.White };
            blankVtBtn.Click += async (_, _) => await InsertChosenBatchAsync(Array.Empty<MediaItemDto>(), closeAfter: true, blankVtSlot: true);
            btns.Children.Add(blankVtBtn);
        }

        var okBtn = new Button { Content = isVoiceTrack ? "Insert Selected VT" : "Insert Selected", Padding = new Thickness(12, 6, 12, 6), Margin = new Thickness(0, 0, 8, 0), Background = new SolidColorBrush(Color.FromRgb(30, 136, 229)), Foreground = Brushes.White, IsDefault = true };
        var cancelBtn = new Button { Content = "Close", Padding = new Thickness(12, 6, 12, 6), IsCancel = true, Background = new SolidColorBrush(Color.FromRgb(30, 41, 59)), Foreground = Brushes.White };
        okBtn.Click += async (_, _) => await InsertChosenBatchAsync(browser.SelectedAssetsOrdered, closeAfter: isVoiceTrack);
        cancelBtn.Click += (_, _) => win.Close();
        btns.Children.Add(okBtn);
        btns.Children.Add(cancelBtn);

        var leftBar = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        leftBar.Children.Add(new TextBlock { Text = "Insert at:", VerticalAlignment = VerticalAlignment.Center, Foreground = Brushes.LightGray });
        leftBar.Children.Add(posCombo);
        leftBar.Children.Add(dlgStatus);

        footerDock.Children.Add(btns);
        footerDock.Children.Add(leftBar);
        Grid.SetRow(footerDock, 1);

        root.Children.Add(browser);
        root.Children.Add(footerDock);
        win.Content = root;

        win.Show();
        browser.FocusSearchBox();
        return Task.CompletedTask;
    }

    // ================= PHASE 2: MORE MENU =================
    private void MoreBtn_Click(object sender, RoutedEventArgs e)
    {
        var menu = new ContextMenu
        {
            PlacementTarget = MoreBtn,
            Placement = System.Windows.Controls.Primitives.PlacementMode.Bottom
        };

        var openPl = new MenuItem { Header = "📂  Open Playlist (Date / Saved)..." };
        openPl.Click += async (_, _) => await ShowOpenPlaylistDialogAsync();
        menu.Items.Add(openPl);

        var openVt = new MenuItem { Header = "🎙  Open Voice Track View..." };
        openVt.Click += (_, _) => ShowVoiceTrackViewDialog();
        menu.Items.Add(openVt);

        var undelete = new MenuItem { Header = "↺  Undelete (Restore Deleted Items)..." };
        undelete.Click += async (_, _) => await ShowUndeleteDialogAsync();
        menu.Items.Add(undelete);

        menu.Items.Add(new Separator());

        var hourNav = new MenuItem { Header = "🕒  Hour Navigation (00:00 – 23:00)..." };
        hourNav.Click += (_, _) => ShowHourNavigationDialog();
        menu.Items.Add(hourNav);

        menu.Items.Add(new Separator());

        var shuffleQueue = new MenuItem { Header = "🔀  Shuffle Unlocked Queue (Atomic)" };
        shuffleQueue.Click += async (_, _) =>
        {
            if (_store == null) return;
            var res = await _store.ExecuteRundownCommandAsync(new RundownCommandRequestDto
            {
                Command = RundownCommandType.Shuffle,
                OperatedBy = "STUDIO_OP"
            });
            WidgetStatusText.Text = res.Ok ? $"✔ {res.Message}" : $"⚠ {res.Message}";
        };
        menu.Items.Add(shuffleQueue);

        var clearEligible = new MenuItem { Header = "🧹  Clear Unlocked Upcoming (Preserve Protected & VT)" };
        clearEligible.Click += async (_, _) =>
        {
            if (_store == null) return;
            var res = await _store.ExecuteRundownCommandAsync(new RundownCommandRequestDto
            {
                Command = RundownCommandType.ClearEligibleUpcoming,
                ReplacementPolicy = QueueReplacementPolicy.ReplaceUnlockedPreserveProtectedAndVoiceTracks,
                OperatedBy = "STUDIO_OP"
            });
            WidgetStatusText.Text = res.Ok ? $"✔ {res.Message}" : $"⚠ {res.Message}";
        };
        menu.Items.Add(clearEligible);

        menu.Items.Add(new Separator());

        var colsMenu = new MenuItem { Header = "◫  Columns Visibility" };
        var autoCol = new MenuItem { Header = "Auto-Fit Columns to Window Width", IsCheckable = true, IsChecked = _autoResponsiveColumns };
        autoCol.Click += (_, _) =>
        {
            _autoResponsiveColumns = autoCol.IsChecked;
            ApplyResponsiveAirLogColumns(PlaylistGrid.ActualWidth);
        };
        colsMenu.Items.Add(autoCol);
        colsMenu.Items.Add(new Separator());

        MenuItem MakeColToggle(string title, bool current, Action<bool> setter)
        {
            var mi = new MenuItem { Header = title, IsCheckable = true, IsChecked = current };
            mi.Click += (_, _) =>
            {
                _autoResponsiveColumns = false;
                setter(mi.IsChecked);
                ApplyResponsiveAirLogColumns(PlaylistGrid.ActualWidth);
            };
            return mi;
        }
        colsMenu.Items.Add(MakeColToggle("Show Plays", _showColPlays, v => _showColPlays = v));
        colsMenu.Items.Add(MakeColToggle("Show Last Played", _showColLastPlayed, v => _showColLastPlayed = v));
        colsMenu.Items.Add(MakeColToggle("Show Media ID", _showColMediaId, v => _showColMediaId = v));
        colsMenu.Items.Add(MakeColToggle("Show VT / Edit", _showColVtEdit, v => _showColVtEdit = v));
        menu.Items.Add(colsMenu);

        MoreBtn.ContextMenu = menu;
        menu.IsOpen = true;
    }

    private void PlaylistGrid_SizeChanged(object sender, SizeChangedEventArgs e)
    {
        ApplyResponsiveAirLogColumns(e.NewSize.Width);
    }

    public void ApplyResponsiveAirLogColumns(double availableWidth)
    {
        if (ColPlays == null || ColLastPlayed == null || ColMediaId == null || ColVtEdit == null)
            return;

        if (!_autoResponsiveColumns)
        {
            ColPlays.Visibility = _showColPlays ? Visibility.Visible : Visibility.Collapsed;
            ColLastPlayed.Visibility = _showColLastPlayed ? Visibility.Visible : Visibility.Collapsed;
            ColMediaId.Visibility = _showColMediaId ? Visibility.Visible : Visibility.Collapsed;
            ColVtEdit.Visibility = _showColVtEdit ? Visibility.Visible : Visibility.Collapsed;
            return;
        }

        // Core unclipped baseline (▶ + TIME + PLACE + STATUS + TITLE + ARTIST + DUR ~ 520 px)
        if (availableWidth <= 0) return;

        bool showPlays = availableWidth >= 600;
        bool showLastPlayed = availableWidth >= 705;
        bool showMediaId = availableWidth >= 820;
        bool showVtEdit = availableWidth >= 880;

        _showColPlays = showPlays;
        _showColLastPlayed = showLastPlayed;
        _showColMediaId = showMediaId;
        _showColVtEdit = showVtEdit;

        ColPlays.Visibility = showPlays ? Visibility.Visible : Visibility.Collapsed;
        ColLastPlayed.Visibility = showLastPlayed ? Visibility.Visible : Visibility.Collapsed;
        ColMediaId.Visibility = showMediaId ? Visibility.Visible : Visibility.Collapsed;
        ColVtEdit.Visibility = showVtEdit ? Visibility.Visible : Visibility.Collapsed;
    }

    private async Task ShowOpenPlaylistDialogAsync()
    {
        if (_store == null) return;
        var saved = _store.StudioPlaylists.Count > 0
            ? _store.StudioPlaylists.ToList()
            : await _store.Client.GetPlaylistsAsync();

        var win = new Window
        {
            Title = "Open Playlist (Historical Date or Saved Station Playlist)",
            Width = 420,
            Height = 310,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            Owner = Window.GetWindow(this),
            Background = new SolidColorBrush(Color.FromRgb(17, 24, 35)),
            Foreground = Brushes.White
        };

        var sp = new StackPanel { Margin = new Thickness(14) };
        sp.Children.Add(new TextBlock { Text = "Open Historical / Future Date Log:", FontWeight = FontWeights.Bold, Foreground = new SolidColorBrush(Color.FromRgb(100, 181, 246)), Margin = new Thickness(0, 0, 0, 6) });
        var datePicker = new DatePicker { SelectedDate = DateTime.Today.AddDays(-1), Margin = new Thickness(0, 0, 0, 8) };
        var openDateBtn = new Button { Content = "Open Selected Date Tab", Padding = new Thickness(10, 5, 10, 5), Background = new SolidColorBrush(Color.FromRgb(30, 136, 229)), Foreground = Brushes.White, Margin = new Thickness(0, 0, 0, 14) };
        openDateBtn.Click += async (_, _) =>
        {
            await OpenDateTabAsync(datePicker.SelectedDate ?? DateTime.Today);
            win.Close();
        };
        sp.Children.Add(datePicker);
        sp.Children.Add(openDateBtn);

        sp.Children.Add(new TextBlock { Text = "Or Open Saved Station Playlist:", FontWeight = FontWeights.Bold, Foreground = new SolidColorBrush(Color.FromRgb(100, 181, 246)), Margin = new Thickness(0, 0, 0, 6) });
        var plCombo = new ComboBox { ItemsSource = saved, DisplayMemberPath = "Name", SelectedIndex = saved.Count > 0 ? 0 : -1, Margin = new Thickness(0, 0, 0, 8) };
        var openSavedBtn = new Button { Content = "Open Saved Playlist Tab", Padding = new Thickness(10, 5, 10, 5), Background = new SolidColorBrush(Color.FromRgb(30, 95, 168)), Foreground = Brushes.White };
        openSavedBtn.Click += async (_, _) =>
        {
            if (plCombo.SelectedItem is not PlaylistDto pl) return;
            string id = $"SAVED-{pl.Id}";
            if (!_openedTabs.Any(t => t.Id == id))
            {
                _openedTabs.Add(new OpenedPlaylistTab(id, pl.Name, DateTime.Today.ToString("yyyy-MM-dd"), "SAVED PLAYLIST", true, pl));
            }
            _activeTabId = id;
            RebuildOpenedTabs();
            await RebuildRowsForActiveTabAsync();
            win.Close();
        };
        sp.Children.Add(plCombo);
        sp.Children.Add(openSavedBtn);

        win.Content = sp;
        win.ShowDialog();
    }

    internal async Task OpenDateTabAsync(DateTime dt)
    {
        string dateStr = dt.ToString("yyyy-MM-dd");
        bool isPast = dt.Date < DateTime.Today;
        bool isFuture = dt.Date > DateTime.Today;
        string id = $"DATE-{dateStr}";
        if (!_openedTabs.Any(t => t.Id == id))
        {
            _openedTabs.Add(new OpenedPlaylistTab(
                id,
                isFuture ? "Future Schedule" : "Historical Log",
                dateStr,
                isFuture ? "FUTURE SCHEDULE (READ-ONLY)" : "HISTORICAL (READ-ONLY)",
                isPast || isFuture));
        }
        _activeTabId = id;
        RebuildOpenedTabs();
        await RebuildRowsForActiveTabAsync();
    }

    private void ShowVoiceTrackViewDialog()
    {
        var vts = _rows.Where(r => r.IsVoiceTrack).ToList();
        var win = new Window
        {
            Title = $"Voice Tracks — {ActiveTab.Title}",
            Width = 520,
            Height = 320,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            Owner = Window.GetWindow(this),
            Background = new SolidColorBrush(Color.FromRgb(17, 24, 35)),
            Foreground = Brushes.White
        };

        if (vts.Count == 0)
        {
            win.Content = new TextBlock
            {
                Text = "No voice tracks are currently scheduled in this playlist.\nUse '🎙 INSERT VT' on the toolbar to insert a linked voice track.",
                Foreground = new SolidColorBrush(Color.FromRgb(148, 163, 184)),
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center,
                TextAlignment = TextAlignment.Center,
                Margin = new Thickness(20)
            };
        }
        else
        {
            var lb = new ListBox
            {
                Margin = new Thickness(12),
                Background = new SolidColorBrush(Color.FromRgb(11, 17, 28)),
                Foreground = Brushes.White,
                ItemsSource = vts.Select(v => $"{v.TimeDisplay} | {v.Title} ({v.LengthDisplay}) | Links: {v.IndicatorDisplay}").ToList()
            };
            win.Content = lb;
        }
        win.ShowDialog();
    }

    private async Task ShowUndeleteDialogAsync()
    {
        if (_store == null) return;
        var deletedItems = await _store.Client.GetDeletedPlaylistItemsAsync(100);

        var win = new Window
        {
            Title = "Undelete — Restore Deleted Playlist Items",
            Width = 640,
            Height = 390,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            Owner = Window.GetWindow(this),
            Background = new SolidColorBrush(Color.FromRgb(17, 24, 35)),
            Foreground = Brushes.White
        };

        var root = new Grid { Margin = new Thickness(14) };
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        root.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });

        var hdr = new TextBlock
        {
            Text = deletedItems.Count == 0
                ? "No deleted playlist items available for recovery."
                : "Most recently deleted items appear first. Select an item and click RESTORE:",
            Foreground = new SolidColorBrush(Color.FromRgb(148, 163, 184)),
            Margin = new Thickness(0, 0, 0, 8)
        };
        Grid.SetRow(hdr, 0);

        var rows = deletedItems.Select(d => new
        {
            Item = d,
            d.Title,
            d.MediaNumber,
            d.OriginalPosition,
            StationDeletedTime = BroadcastDisplayHelper.FormatStationDateTime(d.DeletedAtUtc, _store),
            d.DeletedBy
        }).ToList();

        var dg = new DataGrid
        {
            ItemsSource = rows,
            AutoGenerateColumns = false,
            IsReadOnly = true,
            SelectionMode = DataGridSelectionMode.Single,
            Margin = new Thickness(0, 0, 0, 10)
        };
        dg.Columns.Add(new DataGridTextColumn { Header = "Title", Binding = new System.Windows.Data.Binding("Title"), Width = new DataGridLength(1, DataGridLengthUnitType.Star) });
        dg.Columns.Add(new DataGridTextColumn { Header = "Asset ID", Binding = new System.Windows.Data.Binding("MediaNumber"), Width = 85 });
        dg.Columns.Add(new DataGridTextColumn { Header = "Orig Pos", Binding = new System.Windows.Data.Binding("OriginalPosition"), Width = 65 });
        dg.Columns.Add(new DataGridTextColumn { Header = $"Deleted ({_store.StationTimeZoneId})", Binding = new System.Windows.Data.Binding("StationDeletedTime"), Width = 145 });
        dg.Columns.Add(new DataGridTextColumn { Header = "By", Binding = new System.Windows.Data.Binding("DeletedBy"), Width = 80 });
        Grid.SetRow(dg, 1);

        var btns = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right };
        var restoreBtn = new Button { Content = "↺ RESTORE", Padding = new Thickness(14, 6, 14, 6), Margin = new Thickness(0, 0, 8, 0), Background = new SolidColorBrush(Color.FromRgb(30, 136, 229)), Foreground = Brushes.White };
        var closeBtn = new Button { Content = "Close", Padding = new Thickness(12, 6, 12, 6), IsCancel = true, Background = new SolidColorBrush(Color.FromRgb(30, 41, 59)), Foreground = Brushes.White };
        restoreBtn.Click += async (_, _) =>
        {
            if (dg.SelectedItem == null) return;
            var prop = dg.SelectedItem.GetType().GetProperty("Item");
            if (prop?.GetValue(dg.SelectedItem) is not DeletedPlaylistItemDto del) return;
            int? pos = PromptPositionDialog("Restore Destination", $"Restore '{del.Title}' above queue position (1–{LiveQueue.Count + 1}):", Math.Clamp(del.OriginalPosition, 1, LiveQueue.Count + 1));
            if (!pos.HasValue) return;
            var (ok, msg) = await _store.Client.RestoreDeletedPlaylistItemAsync(del.Id, pos.Value - 1);
            WidgetStatusText.Text = ok ? $"✔ {msg}" : $"⚠ {msg}";
            if (ok)
            {
                await _store.RefreshQueueAsync();
                win.Close();
            }
        };
        btns.Children.Add(restoreBtn);
        btns.Children.Add(closeBtn);
        Grid.SetRow(btns, 2);

        root.Children.Add(hdr);
        root.Children.Add(dg);
        root.Children.Add(btns);
        win.Content = root;
        win.ShowDialog();
    }

    private void ShowHourNavigationDialog()
    {
        var win = new Window
        {
            Title = "Hour Navigation (00:00 – 23:00)",
            Width = 360,
            Height = 280,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            Owner = Window.GetWindow(this),
            ResizeMode = ResizeMode.NoResize,
            Background = new SolidColorBrush(Color.FromRgb(17, 24, 35)),
            Foreground = Brushes.White
        };

        var ug = new System.Windows.Controls.Primitives.UniformGrid { Columns = 4, Rows = 6, Margin = new Thickness(12) };
        for (int h = 0; h < 24; h++)
        {
            int hour = h;
            var b = new Button
            {
                Content = $"{hour:D2}:00",
                Margin = new Thickness(3),
                FontFamily = new FontFamily("Consolas"),
                FontWeight = hour == _selectedHour ? FontWeights.Bold : FontWeights.Normal,
                Background = new SolidColorBrush(hour == _selectedHour ? Color.FromRgb(30, 136, 229) : Color.FromRgb(22, 32, 48)),
                Foreground = Brushes.White,
                Cursor = Cursors.Hand
            };
            b.Click += (_, _) =>
            {
                _selectedHour = hour;
                UpdateHourCounter();
                var match = _rows.FirstOrDefault(r => r.HourBucket == hour);
                if (match != null)
                {
                    PlaylistGrid.SelectedItem = match;
                    PlaylistGrid.ScrollIntoView(match);
                }
                WidgetStatusText.Text = $"Navigated to Hour {hour:D2}:00.";
                win.Close();
            };
            ug.Children.Add(b);
        }
        win.Content = ug;
        win.ShowDialog();
    }

    // ================= DRAG-AND-DROP (REORDER, LIBRARY DROP & WINDOWS FILE DROP) + CONTEXT MENU =================
    private void PlaylistGrid_PreviewMouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        _dragStartPoint = e.GetPosition(null);
        var dep = StudioUiHelpers.FindVisualParent<DataGridRow>(e.OriginalSource as DependencyObject);
        var row = dep?.Item as PlaylistGridRow;
        _dragRow = (row != null && !row.IsHistorical && !row.IsCurrentPlaying && !row.IsRtmsLocked && row.SourceQueueItem != null) ? row : null;
    }

    private void PlaylistGrid_MouseMove(object sender, MouseEventArgs e)
    {
        if (e.LeftButton != MouseButtonState.Pressed || _dragRow?.SourceQueueItem == null) return;
        var pos = e.GetPosition(null);
        if (Math.Abs(pos.X - _dragStartPoint.X) > 6 || Math.Abs(pos.Y - _dragStartPoint.Y) > 6)
        {
            var item = _dragRow.SourceQueueItem;
            _dragRow = null;
            DragDrop.DoDragDrop(PlaylistGrid, new DataObject(typeof(QueueItemDto), item), DragDropEffects.Move);
        }
    }

    private async void PlaylistGrid_Drop(object sender, DragEventArgs e)
    {
        if (_store == null) return;
        if (ActiveTab.IsReadOnly)
        {
            WidgetStatusText.Text = "⚠ Switch to Today (On-Air) tab to drop tracks into the live playlist.";
            return;
        }

        // 1. Windows Explorer File / Folder Drop
        if (e.Data.GetDataPresent(DataFormats.FileDrop))
        {
            if (e.Data.GetData(DataFormats.FileDrop) is string[] paths && paths.Length > 0 && ExternalFilesDropped != null)
            {
                await ExternalFilesDropped.Invoke(paths);
                WidgetStatusText.Text = $"✔ Processed {paths.Length} dropped item(s) into Broadcast Air Log.";
            }
            return;
        }

        // Compute target row for anchor-safe drop insertion/move
        var dep = StudioUiHelpers.FindVisualParent<DataGridRow>(e.OriginalSource as DependencyObject);
        var targetRow = dep?.Item as PlaylistGridRow;
        string? anchorId = targetRow?.SourceQueueItem != null && !targetRow.IsCurrentPlaying ? targetRow.SourceQueueItem.Id : null;
        var posMode = anchorId != null ? RundownInsertPositionMode.BeforeItem : RundownInsertPositionMode.End;

        // 2a. Multi-item Dragged from Universal Media Browser (List<MediaItemDto>)
        if (e.Data.GetDataPresent(typeof(List<MediaItemDto>)) && e.Data.GetData(typeof(List<MediaItemDto>)) is List<MediaItemDto> mediaBatch && mediaBatch.Count > 0)
        {
            var res = await _store.ExecuteRundownCommandAsync(new RundownCommandRequestDto
            {
                Command = mediaBatch.Count == 1 ? RundownCommandType.Insert : RundownCommandType.InsertBatch,
                MediaId = mediaBatch.Count == 1 ? mediaBatch[0].Id : null,
                MediaIds = mediaBatch.Count > 1 ? mediaBatch.Select(m => m.Id).ToList() : new List<string>(),
                AnchorItemId = anchorId,
                PositionMode = posMode,
                Source = PlaybackSourceType.LiveAssistManual,
                OperatedBy = "PLAYLIST_DROP"
            });
            WidgetStatusText.Text = res.Ok ? $"✔ {res.Message}" : $"⚠ {res.Message}";
            return;
        }

        // 2b. Single MediaItemDto drop
        if (e.Data.GetDataPresent(typeof(MediaItemDto)) && e.Data.GetData(typeof(MediaItemDto)) is MediaItemDto media)
        {
            var res = await _store.ExecuteRundownCommandAsync(new RundownCommandRequestDto
            {
                Command = RundownCommandType.Insert,
                MediaId = media.Id,
                AnchorItemId = anchorId,
                PositionMode = posMode,
                Source = PlaybackSourceType.LiveAssistManual,
                OperatedBy = "PLAYLIST_DROP"
            });
            WidgetStatusText.Text = res.Ok ? $"✔ {res.Message}" : $"⚠ {res.Message}";
            return;
        }

        // 3. Direct Drag-to-Reorder inside BroadcastPlaylistWidget (QueueItemDto)
        if (e.Data.GetDataPresent(typeof(QueueItemDto)) && e.Data.GetData(typeof(QueueItemDto)) is QueueItemDto dragged && !dragged.IsProtected)
        {
            if (targetRow?.IsProtected == true)
            {
                WidgetStatusText.Text = "⚠ Cannot drop onto a protected scheduled commercial/event slot.";
                return;
            }
            if (anchorId != null && string.Equals(anchorId, dragged.Id, StringComparison.Ordinal))
                return;

            var reorderRes = await _store.ExecuteRundownCommandAsync(new RundownCommandRequestDto
            {
                Command = RundownCommandType.Move,
                TargetItemId = dragged.Id,
                AnchorItemId = anchorId,
                PositionMode = posMode,
                OperatedBy = "PLAYLIST_DROP"
            });
            WidgetStatusText.Text = reorderRes.Ok
                ? $"✔ {reorderRes.Message}"
                : $"⚠ {reorderRes.Message}";
        }
    }

    private async void PlayRowButton_Click(object sender, RoutedEventArgs e)
    {
        e.Handled = true;
        if (sender is FrameworkElement { DataContext: PlaylistGridRow row })
        {
            PlaylistGrid.SelectedItem = row;
            await ActivateQueueRowPlaySafeAsync(row);
        }
    }

    public async Task<(bool Ok, string Message)> ActivateQueueRowPlaySafeAsync(
        PlaylistGridRow row,
        OnAirInterruptChoice? overrideDecision = null)
    {
        if (_store == null || row.SourceQueueItem == null || row.IsHistorical || row.IsCurrentPlaying)
        {
            return (false, "Selected row is not an eligible queued item.");
        }

        if (row.IsMissingOrUnplayable)
        {
            WidgetStatusText.Text = $"⚠ Cannot play '{row.Title}': media file is missing or unavailable.";
            return (false, WidgetStatusText.Text);
        }

        var telemetry = _store.Telemetry;
        bool isDeckOnAir = telemetry?.Status is PlaybackStatus.Playing or PlaybackStatus.Crossfading;
        var activeQueueItem = _store.LiveQueue.FirstOrDefault(q => q.IsCurrentPlaying);
        bool activeIsCommercial = (telemetry?.NowPlaying?.IsRtmsLocked ?? false) || (activeQueueItem?.IsRtmsLocked ?? false);
        string activeTitle = telemetry?.NowPlaying?.Title ?? activeQueueItem?.Title ?? "Current track";

        if (isDeckOnAir)
        {
            if (activeIsCommercial)
            {
                // Protect active RTMS commercial: never hard-cut a live commercial from row Play
                var choice = overrideDecision ?? (MessageBox.Show(
                    $"Commercial spot '{activeTitle}' is currently ON AIR and protected.\n\n" +
                    $"Queue '{row.Title}' as NEXT-to-Play after this commercial completes?",
                    "RTMS On-Air Commercial Protection",
                    MessageBoxButton.YesNo,
                    MessageBoxImage.Information) == MessageBoxResult.Yes
                    ? OnAirInterruptChoice.QueueNext
                    : OnAirInterruptChoice.Cancel);

                if (choice == OnAirInterruptChoice.Cancel)
                {
                    WidgetStatusText.Text = "Cancelled — active commercial spot continues uninterrupted.";
                    return (false, WidgetStatusText.Text);
                }

                var jumpRes = await _store.ExecuteRundownCommandAsync(new RundownCommandRequestDto
                {
                    Command = RundownCommandType.Jump,
                    TargetItemId = row.SourceQueueItem.Id,
                    OperatedBy = "STUDIO_OP"
                });
                WidgetStatusText.Text = jumpRes.Ok ? $"↦ Queued '{row.Title}' NEXT (commercial protected)." : $"⚠ {jumpRes.Message}";
                return (jumpRes.Ok, WidgetStatusText.Text);
            }

            OnAirInterruptChoice decision;
            if (overrideDecision.HasValue)
            {
                decision = overrideDecision.Value;
            }
            else
            {
                var answer = MessageBox.Show(
                    $"'{activeTitle}' is currently ON AIR.\n\n" +
                    $"• Click YES to play '{row.Title}' ON AIR immediately.\n" +
                    $"• Click NO to queue '{row.Title}' as NEXT-to-Play instead.\n" +
                    $"• Click CANCEL to leave playback untouched.",
                    "Confirm On-Air Track Switch",
                    MessageBoxButton.YesNoCancel,
                    MessageBoxImage.Warning,
                    MessageBoxResult.No);

                decision = answer switch
                {
                    MessageBoxResult.Yes => OnAirInterruptChoice.PlayNow,
                    MessageBoxResult.No => OnAirInterruptChoice.QueueNext,
                    _ => OnAirInterruptChoice.Cancel
                };
            }

            if (decision == OnAirInterruptChoice.Cancel)
            {
                WidgetStatusText.Text = "Cancelled — current On-Air track unchanged.";
                return (false, WidgetStatusText.Text);
            }

            if (decision == OnAirInterruptChoice.QueueNext)
            {
                var jRes = await _store.ExecuteRundownCommandAsync(new RundownCommandRequestDto
                {
                    Command = RundownCommandType.Jump,
                    TargetItemId = row.SourceQueueItem.Id,
                    OperatedBy = "STUDIO_OP"
                });
                WidgetStatusText.Text = jRes.Ok ? $"↦ Queued '{row.Title}' as NEXT." : $"⚠ {jRes.Message}";
                return (jRes.Ok, WidgetStatusText.Text);
            }
        }

        var res = await _store.ExecuteRundownCommandAsync(new RundownCommandRequestDto
        {
            Command = RundownCommandType.PlayNow,
            TargetItemId = row.SourceQueueItem.Id,
            Crossfade = true,
            OperatedBy = "STUDIO_OP"
        });
        WidgetStatusText.Text = res.Ok ? $"▶ Activated '{row.Title}' On-Air." : $"⚠ {res.Message}";
        return (res.Ok, WidgetStatusText.Text);
    }

    private async void PlCtxPlayNow_Click(object sender, RoutedEventArgs e)
    {
        if (PlaylistGrid.SelectedItem is not PlaylistGridRow row) return;
        await ActivateQueueRowPlaySafeAsync(row);
    }

    private async void PlCtxCue_Click(object sender, RoutedEventArgs e)
    {
        if (PlaylistGrid.SelectedItem is not PlaylistGridRow row || string.IsNullOrWhiteSpace(row.MediaId) || CueMediaRequested == null) return;
        await CueMediaRequested.Invoke(row.MediaId);
    }

    private async void PlCtxRemove_Click(object sender, RoutedEventArgs e)
    {
        if (_store == null || PlaylistGrid.SelectedItem is not PlaylistGridRow row || row.SourceQueueItem == null || row.IsCurrentPlaying) return;
        if (row.IsProtected)
        {
            WidgetStatusText.Text = "⚠ Protected scheduled/RTMS events cannot be removed.";
            return;
        }
        var res = await _store.ExecuteRundownCommandAsync(new RundownCommandRequestDto
        {
            Command = RundownCommandType.Remove,
            TargetItemId = row.SourceQueueItem.Id,
            OperatedBy = "STUDIO_OP"
        });
        WidgetStatusText.Text = res.Ok ? $"✕ Removed '{row.Title}' from Broadcast Playlist." : $"⚠ {res.Message}";
    }

    // ================= PHASE 6: CONTEXTUAL EDITORS =================
    private void EditVtBtn_Click(object sender, RoutedEventArgs e)
    {
        if (PlaylistGrid.SelectedItem is not PlaylistGridRow row || !row.IsVoiceTrack || row.SourceQueueItem == null) return;
        EditVoiceTrackRequested?.Invoke(row.SourceQueueItem);
    }

    private async void SegueEditorBtn_Click(object sender, RoutedEventArgs e)
    {
        if (_store == null) return;
        var selected = PlaylistGrid.SelectedItems.OfType<PlaylistGridRow>().Where(r => r.SourceQueueItem != null).OrderBy(r => r.QueueIndex).ToList();
        if (selected.Count < 2) return;

        var first = selected[0].SourceQueueItem!;
        var second = selected[1].SourceQueueItem!;
        int? newFadeMs = PromptPositionDialog("Segue Transition Editor", $"Set crossfade duration (ms, 0–10000) between:\n1) {first.Title}\n2) {second.Title}", first.CrossfadeMs, 0, 10000);
        if (!newFadeMs.HasValue) return;

        var res = await _store.ExecuteRundownCommandAsync(new RundownCommandRequestDto
        {
            Command = RundownCommandType.UpdateSegue,
            TargetItemId = first.Id,
            CrossfadeMs = newFadeMs.Value,
            OperatedBy = "STUDIO_OP"
        });
        WidgetStatusText.Text = res.Ok
            ? $"✔ Saved segue crossfade ({newFadeMs.Value} ms) for '{first.Title}' → '{second.Title}'."
            : $"⚠ {res.Message}";
    }

    private async void EditMediaBtn_Click(object sender, RoutedEventArgs e)
    {
        if (_store == null || PlaylistGrid.SelectedItem is not PlaylistGridRow row) return;
        var media = _store.MediaLibrary.FirstOrDefault(m => m.Id == row.MediaId)
            ?? (await _store.Client.GetMediaAsync()).FirstOrDefault(m => m.Id == row.MediaId);
        if (media == null) return;

        var win = new Window
        {
            Title = $"Edit Media Asset — {media.MediaNumber}",
            Width = 440,
            Height = 320,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            Owner = Window.GetWindow(this),
            ResizeMode = ResizeMode.NoResize,
            Background = new SolidColorBrush(Color.FromRgb(17, 24, 35)),
            Foreground = Brushes.White
        };

        var sp = new StackPanel { Margin = new Thickness(16) };
        sp.Children.Add(new TextBlock { Text = "Title:", Foreground = Brushes.LightGray });
        var titleBox = new TextBox { Text = media.Title, Background = new SolidColorBrush(Color.FromRgb(8, 12, 18)), Foreground = Brushes.White, Padding = new Thickness(6, 4, 6, 4), Margin = new Thickness(0, 2, 0, 8) };
        sp.Children.Add(titleBox);

        sp.Children.Add(new TextBlock { Text = "Artist:", Foreground = Brushes.LightGray });
        var artistBox = new TextBox { Text = media.Artist, Background = new SolidColorBrush(Color.FromRgb(8, 12, 18)), Foreground = Brushes.White, Padding = new Thickness(6, 4, 6, 4), Margin = new Thickness(0, 2, 0, 8) };
        sp.Children.Add(artistBox);

        var cuePanel = new System.Windows.Controls.Primitives.UniformGrid { Columns = 2, Margin = new Thickness(0, 4, 0, 12) };
        var cueInBox = new TextBox { Text = media.CueInMs.ToString(), Background = new SolidColorBrush(Color.FromRgb(8, 12, 18)), Foreground = Brushes.White, Padding = new Thickness(6, 4, 6, 4), Margin = new Thickness(0, 0, 6, 0), ToolTip = "Cue In (ms)" };
        var cueOutBox = new TextBox { Text = media.CueOutMs.ToString(), Background = new SolidColorBrush(Color.FromRgb(8, 12, 18)), Foreground = Brushes.White, Padding = new Thickness(6, 4, 6, 4), ToolTip = "Cue Out (ms)" };
        cuePanel.Children.Add(cueInBox);
        cuePanel.Children.Add(cueOutBox);
        sp.Children.Add(new TextBlock { Text = "Cue In (ms) / Cue Out (ms):", Foreground = Brushes.LightGray });
        sp.Children.Add(cuePanel);

        var btns = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right };
        var saveBtn = new Button { Content = "Save Media", Padding = new Thickness(12, 5, 12, 5), Margin = new Thickness(0, 0, 8, 0), Background = new SolidColorBrush(Color.FromRgb(30, 136, 229)), Foreground = Brushes.White };
        var cancelBtn = new Button { Content = "Cancel", Padding = new Thickness(12, 5, 12, 5), IsCancel = true, Background = new SolidColorBrush(Color.FromRgb(30, 41, 59)), Foreground = Brushes.White };
        saveBtn.Click += (_, _) => { win.DialogResult = true; win.Close(); };
        btns.Children.Add(saveBtn);
        btns.Children.Add(cancelBtn);
        sp.Children.Add(btns);
        win.Content = sp;

        if (win.ShowDialog() != true) return;
        long.TryParse(cueInBox.Text, out long cueIn);
        long.TryParse(cueOutBox.Text, out long cueOut);

        var saveRes = await _store.Client.ImportMediaFileWithResultAsync(media with { Title = titleBox.Text.Trim(), Artist = artistBox.Text.Trim(), CueInMs = cueIn, CueOutMs = cueOut });
        WidgetStatusText.Text = saveRes.Ok
            ? $"✔ Updated media metadata & cue points for '{titleBox.Text.Trim()}'."
            : $"⚠ {saveRes.Message}";
        if (saveRes.Ok)
            await Task.WhenAll(_store.RefreshMediaAsync(), _store.RefreshQueueAsync());
    }

    private int? PromptPositionDialog(string title, string prompt, int defaultVal, int min = 1, int max = 500)
    {
        var win = new Window
        {
            Title = title,
            Width = 360,
            Height = 175,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            Owner = Window.GetWindow(this),
            ResizeMode = ResizeMode.NoResize,
            Background = new SolidColorBrush(Color.FromRgb(17, 24, 35)),
            Foreground = Brushes.White
        };
        var sp = new StackPanel { Margin = new Thickness(14) };
        sp.Children.Add(new TextBlock { Text = prompt, TextWrapping = TextWrapping.Wrap, Foreground = new SolidColorBrush(Color.FromRgb(203, 213, 225)), Margin = new Thickness(0, 0, 0, 8) });
        var tb = new TextBox { Text = defaultVal.ToString(), Background = new SolidColorBrush(Color.FromRgb(8, 12, 18)), Foreground = Brushes.White, Padding = new Thickness(8, 5, 8, 5) };
        tb.SelectAll();
        sp.Children.Add(tb);
        var btns = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0, 12, 0, 0) };
        var ok = new Button { Content = "OK", Width = 72, Padding = new Thickness(8, 4, 8, 4), Margin = new Thickness(0, 0, 8, 0), IsDefault = true, Background = new SolidColorBrush(Color.FromRgb(30, 136, 229)), Foreground = Brushes.White };
        var cancel = new Button { Content = "Cancel", Width = 72, Padding = new Thickness(8, 4, 8, 4), IsCancel = true, Background = new SolidColorBrush(Color.FromRgb(30, 41, 59)), Foreground = Brushes.White };
        ok.Click += (_, _) => { win.DialogResult = true; win.Close(); };
        btns.Children.Add(ok);
        btns.Children.Add(cancel);
        sp.Children.Add(btns);
        win.Content = sp;
        win.Loaded += (_, _) => tb.Focus();

        if (win.ShowDialog() == true && int.TryParse(tb.Text.Trim(), out int val))
            return Math.Clamp(val, min, max);
        return null;
    }
}
