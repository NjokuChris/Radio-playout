using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using KrystalPlayout.Shared;

namespace KrystalPlayout.Desktop.Controls;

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
    public Brush StatusColor { get; init; } = new SolidColorBrush(Color.FromRgb(148, 163, 184));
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
    public bool IsCurrentPlaying { get; init; }
    public bool IsNextToPlay { get; init; }
    public bool IsRtmsLocked { get; init; }
    public bool IsMissingOrUnplayable { get; init; }
    public bool IsVoiceTrack { get; init; }
    public bool IsSavedVoiceTrack { get; init; }
    public bool IsUnsavedVoiceTrack { get; init; }
    public QueueItemDto? SourceQueueItem { get; init; }
    public PlaybackLogDto? SourceLogItem { get; init; }
}

public sealed record OpenedPlaylistTab(string Id, string Title, string DateYyyyMmDd, string ModeLabel, bool IsReadOnly, PlaylistDto? SavedPlaylist = null);

public partial class BroadcastPlaylistWidget : UserControl
{
    private StudioStateStore? _store;
    private string? _lastTelemetryTrackEventId;
    private PlaybackStatus? _lastTelemetryStatus;
    private List<PlaylistGridRow> _rows = new();
    private readonly List<OpenedPlaylistTab> _openedTabs = new();
    private string _activeTabId = "__LIVE__";
    private int _selectedHour = DateTime.Now.Hour;
    private Point _dragStartPoint;
    private PlaylistGridRow? _dragRow;

    public event Action<QueueItemDto>? EditVoiceTrackRequested;
    public event Func<string[], Task>? ExternalFilesDropped;
    public event Func<string, Task>? CueMediaRequested;

    private StudioServiceClient? Client => _store?.Client;
    private IReadOnlyList<QueueItemDto> LiveQueue => _store?.LiveQueue ?? Array.Empty<QueueItemDto>();
    private PlaybackTelemetryDto? LatestTelemetry => _store?.Telemetry;
    private UserRole CurrentRole => _store?.CurrentRole ?? UserRole.Administrator;

    public BroadcastPlaylistWidget()
    {
        InitializeComponent();
        _openedTabs.Add(new OpenedPlaylistTab("__LIVE__", "Today (On-Air)", DateTime.Now.ToString("yyyy-MM-dd"), "LIVE ACTIVE", false));
    }

    public void AttachStateStore(StudioStateStore store)
    {
        if (_store != null)
        {
            _store.TelemetryChanged -= OnStoreTelemetryChanged;
            _store.QueueChanged -= OnStoreQueueChanged;
            _store.MediaLibraryChanged -= OnStoreMediaLibraryChanged;
            _store.LogsChanged -= OnStoreLogsChanged;
            _store.PlaylistsChanged -= OnStorePlaylistsChanged;
            _store.SelectedLibraryAssetChanged -= OnStoreSelectedLibraryAssetChanged;
        }

        _store = store;
        _store.TelemetryChanged += OnStoreTelemetryChanged;
        _store.QueueChanged += OnStoreQueueChanged;
        _store.MediaLibraryChanged += OnStoreMediaLibraryChanged;
        _store.LogsChanged += OnStoreLogsChanged;
        _store.PlaylistsChanged += OnStorePlaylistsChanged;
        _store.SelectedLibraryAssetChanged += OnStoreSelectedLibraryAssetChanged;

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
        int targetIdx = selectedRow?.SourceQueueItem != null && selectedRow.QueueIndex.HasValue && selectedRow.QueueIndex.Value >= 0
            ? selectedRow.QueueIndex.Value
            : 0;

        var (ok, msg) = await _store.Client.InsertMediaAtPositionAsync(
            selectedAsset.Id,
            targetIdx,
            PlaybackSourceType.LiveAssistManual,
            addedBy: "LIBRARY_INSERT");
        WidgetStatusText.Text = ok ? $"✔ {msg}" : $"⚠ {msg}";
        if (ok) await _store.RefreshQueueAsync();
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

    private void RebuildOpenedTabs()
    {
        OpenedTabsPanel.Children.Clear();
        foreach (var tab in _openedTabs)
        {
            var t = tab;
            bool isActive = t.Id == _activeTabId;
            var btn = new Button
            {
                Content = t.Id == "__LIVE__" ? $"{t.Title}" : $"{t.Title} ({t.DateYyyyMmDd})",
                Padding = new Thickness(10, 3, 10, 3),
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

    private async Task RebuildRowsForActiveTabAsync()
    {
        if (_store == null) return;
        var tab = ActiveTab;

        var built = new List<PlaylistGridRow>();
        var mediaStats = _store.MediaLibrary.ToDictionary(m => m.Id, m => m, StringComparer.OrdinalIgnoreCase);

        if (tab.Id == "__LIVE__")
        {
            var telemetry = LatestTelemetry;
            var queue = LiveQueue;

            // 1. Historical verified playback logs for today (from shared StudioStateStore cache — zero redundant REST calls)
            foreach (var log in _store.TodayPlaybackLogs)
            {
                if (log.CompletionStatus == PlaybackRecordStatus.Started &&
                    string.Equals(log.Id, telemetry?.ActivePlaybackEventId, StringComparison.Ordinal))
                    continue; // currently playing row is shown below

                var localStart = log.StartedAtUtc.ToLocalTime();
                var (sym, txt, col) = FormatHistoricalStatus(log.CompletionStatus);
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
                        ? $"Actual start: {localStart:HH:mm:ss} • Played: {TimeSpan.FromMilliseconds(log.PlayedDurationMs):mm\\:ss} / Expected: {TimeSpan.FromMilliseconds(log.ExpectedDurationMs):mm\\:ss}"
                        : $"Failed: {log.ErrorMessage}",
                    StatusColor = col,
                    Title = !string.IsNullOrWhiteSpace(log.ClientName) && string.Equals(log.MediaCategory, "Advertisements", StringComparison.OrdinalIgnoreCase)
                        ? $"{log.MediaTitle} ({log.ClientName})"
                        : log.MediaTitle,
                    Artist = string.IsNullOrWhiteSpace(log.MediaArtist) ? log.ClientName : log.MediaArtist,
                    DurationMs = log.ExpectedDurationMs > 0 ? log.ExpectedDurationMs : log.PlayedDurationMs,
                    PlayCount = histMedia?.PlayCount ?? 1,
                    LastPlayedDisplay = histMedia?.LastPlayedDisplay ?? localStart.ToString("dd MMM HH:mm"),
                    MediaAssetDisplay = $"{ShortCat(log.MediaCategory)}-{log.MediaNumber}",
                    IndicatorDisplay = log.SyncedToRtms ? "✓ RTMS" : "",
                    IsHistorical = true,
                    SourceLogItem = log
                });
            }

            // 2. Currently Playing item (authoritative from service telemetry)
            if (telemetry?.NowPlaying != null && telemetry.Status != PlaybackStatus.Stopped)
            {
                var np = telemetry.NowPlaying;
                mediaStats.TryGetValue(np.MediaId, out var npMedia);
                built.Add(new PlaylistGridRow
                {
                    Id = np.Id,
                    MediaId = np.MediaId,
                    HourBucket = DateTime.Now.Hour,
                    TimeDisplay = DateTime.Now.ToString("HH:mm:ss"),
                    PlaceDisplay = "AIR",
                    StatusSymbol = "▶",
                    StatusText = telemetry.Status == PlaybackStatus.Paused ? "PAUSED" : "PLAYING",
                    StatusTooltip = $"On Air • Elapsed {TimeSpan.FromMilliseconds(telemetry.ElapsedMs):mm\\:ss} / Remaining -{TimeSpan.FromMilliseconds(telemetry.RemainingMs):mm\\:ss}",
                    StatusColor = new SolidColorBrush(Color.FromRgb(74, 222, 128)),
                    Title = np.Title,
                    Artist = np.Artist,
                    DurationMs = np.DurationMs,
                    PlayCount = npMedia?.PlayCount ?? np.PlayCount,
                    LastPlayedDisplay = npMedia?.LastPlayedDisplay ?? np.LastPlayedDisplay,
                    MediaAssetDisplay = $"{ShortCat(np.CategoryName)}-{np.MediaNumber}",
                    IndicatorDisplay = BuildIndicators(np),
                    IsCurrentPlaying = true,
                    IsRtmsLocked = np.IsRtmsLocked,
                    IsVoiceTrack = np.IsVoiceTrack,
                    SourceQueueItem = np
                });
            }

            // 3. Future queued/scheduled items
            for (int i = 0; i < queue.Count; i++)
            {
                var q = queue[i];
                bool isNext = i == 0;
                int hourBucket = ParseHourBucket(q.DisplayTime, DateTime.Now.Hour);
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
                    StatusText = unplayable ? "MISSING" : (isNext ? "NEXT" : q.StateBadgeText),
                    StatusTooltip = unplayable
                        ? (q.UnplayableReason ?? $"Missing media file: {q.FilePath}")
                        : (q.IsRtmsLocked ? $"RTMS Locked Commercial ({q.ClientName} / {q.ContractNumber})" : $"Source: {q.AddedBy}"),
                    StatusColor = unplayable
                        ? new SolidColorBrush(Color.FromRgb(248, 113, 113))
                        : (isNext ? new SolidColorBrush(Color.FromRgb(96, 165, 250)) : new SolidColorBrush(Color.FromRgb(148, 163, 184))),
                    Title = q.IsCopy ? $"{q.Title} [Copy]" : q.Title,
                    Artist = string.IsNullOrWhiteSpace(q.Artist) ? q.ClientName : q.Artist,
                    DurationMs = q.DurationMs,
                    PlayCount = qMedia?.PlayCount ?? q.PlayCount,
                    LastPlayedDisplay = qMedia?.LastPlayedDisplay ?? q.LastPlayedDisplay,
                    MediaAssetDisplay = $"{ShortCat(q.CategoryName)}-{q.MediaNumber}",
                    IndicatorDisplay = BuildIndicators(q),
                    IsNextToPlay = isNext,
                    IsRtmsLocked = q.IsRtmsLocked,
                    IsMissingOrUnplayable = unplayable,
                    IsVoiceTrack = q.IsVoiceTrack,
                    IsSavedVoiceTrack = q.IsVoiceTrack && q.HasSavedVoiceTrack,
                    IsUnsavedVoiceTrack = q.IsVoiceTrack && !q.HasSavedVoiceTrack,
                    SourceQueueItem = q
                });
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
                    StatusColor = new SolidColorBrush(Color.FromRgb(148, 163, 184)),
                    Title = pi.Title,
                    Artist = pi.Artist,
                    DurationMs = pi.DurationMs,
                    PlayCount = sMedia?.PlayCount ?? 0,
                    LastPlayedDisplay = sMedia?.LastPlayedDisplay ?? "Never",
                    MediaAssetDisplay = ShortCat(pi.CategoryName),
                    IndicatorDisplay = pi.CrossfadeMs != 1500 ? "✎ Fade" : ""
                });
            }
        }
        else if (DateTime.TryParseExact(tab.DateYyyyMmDd, "yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.None, out var tabDate) && tabDate.Date > DateTime.Today)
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
                built.Add(new PlaylistGridRow
                {
                    Id = ev.Id,
                    MediaId = ev.MediaId ?? string.Empty,
                    HourBucket = ParseHourBucket(ev.ScheduledTime, _selectedHour),
                    TimeDisplay = ev.ScheduledTime.Length == 5 ? $"{ev.ScheduledTime}:00" : ev.ScheduledTime,
                    PlaceDisplay = $"#{pos++}",
                    StatusSymbol = isRtms ? "🔒" : "📅",
                    StatusText = ev.ExecutionStatus.ToString().ToUpperInvariant(),
                    StatusTooltip = isRtms
                        ? $"RTMS Scheduled ({parentSched?.ClientName} / {parentSched?.ContractNumber}) • Priority {ev.Priority}"
                        : $"Scheduled Event • Priority {ev.Priority}",
                    StatusColor = isRtms
                        ? new SolidColorBrush(Color.FromRgb(192, 132, 252))
                        : new SolidColorBrush(Color.FromRgb(96, 165, 250)),
                    Title = !string.IsNullOrWhiteSpace(evMedia?.Title)
                        ? evMedia.Title
                        : (!string.IsNullOrWhiteSpace(ev.EventName) ? ev.EventName : (string.IsNullOrWhiteSpace(ev.Notes) ? ev.EventType : ev.Notes)),
                    Artist = !string.IsNullOrWhiteSpace(parentSched?.ClientName) ? parentSched.ClientName : (evMedia?.Artist ?? "Scheduler"),
                    DurationMs = evMedia?.DurationMs ?? 0,
                    PlayCount = evMedia?.PlayCount ?? 0,
                    LastPlayedDisplay = evMedia?.LastPlayedDisplay ?? "Scheduled",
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
                var localStart = log.StartedAtUtc.ToLocalTime();
                var (sym, txt, col) = FormatHistoricalStatus(log.CompletionStatus);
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
                    StatusTooltip = $"Verified log • Played {TimeSpan.FromMilliseconds(log.PlayedDurationMs):mm\\:ss}",
                    StatusColor = col,
                    Title = log.MediaTitle,
                    Artist = log.MediaArtist,
                    DurationMs = log.ExpectedDurationMs > 0 ? log.ExpectedDurationMs : log.PlayedDurationMs,
                    PlayCount = histMedia?.PlayCount ?? 0,
                    LastPlayedDisplay = histMedia?.LastPlayedDisplay ?? localStart.ToString("dd MMM HH:mm"),
                    MediaAssetDisplay = $"{ShortCat(log.MediaCategory)}-{log.MediaNumber}",
                    IndicatorDisplay = log.SyncedToRtms ? "✓ RTMS" : "",
                    IsHistorical = true,
                    SourceLogItem = log
                });
            }
        }

        _rows = built;
        PlaylistGrid.ItemsSource = _rows;
        UpdateHourCounter();
        UpdateToolbarButtonStates();
    }

    private static (string Symbol, string Text, Brush Color) FormatHistoricalStatus(PlaybackRecordStatus status) => status switch
    {
        PlaybackRecordStatus.Completed => ("●", "COMPLETED", new SolidColorBrush(Color.FromRgb(74, 222, 128))),
        PlaybackRecordStatus.PartiallyPlayed or PlaybackRecordStatus.Interrupted => ("◐", "PARTIAL", new SolidColorBrush(Color.FromRgb(251, 191, 36))),
        PlaybackRecordStatus.Skipped or PlaybackRecordStatus.Missed or PlaybackRecordStatus.Cancelled => ("○", status.ToString().ToUpperInvariant(), new SolidColorBrush(Color.FromRgb(148, 163, 184))),
        PlaybackRecordStatus.Failed => ("⊗", "FAILED", new SolidColorBrush(Color.FromRgb(248, 113, 113))),
        _ => ("•", status.ToString().ToUpperInvariant(), new SolidColorBrush(Color.FromRgb(148, 163, 184)))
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

        JumpBtn.IsEnabled = canEditLive && eligibleFuture.Count == 1 && !eligibleFuture[0].IsRtmsLocked && !eligibleFuture[0].IsMissingOrUnplayable;
        MoveBtn.IsEnabled = canEditLive && eligibleFuture.Count >= 1 && eligibleFuture.All(r => !r.IsRtmsLocked);
        CopyBtn.IsEnabled = canEditLive && eligibleFuture.Count >= 1 && eligibleFuture.All(r => !r.IsRtmsLocked);
        ClearBtn.IsEnabled = selected.Count > 0;
        InsertBtn.IsEnabled = canEditLive;
        InsertVtBtn.IsEnabled = canEditLive && CurrentRole != UserRole.TechnicalOperator;

        // Phase 6 contextual editor enablement
        EditVtBtn.IsEnabled = selected.Count == 1 && selected[0].IsVoiceTrack;
        bool consecutiveTwoPlus = eligibleFuture.Count >= 2 &&
                                  eligibleFuture.All(r => !r.IsRtmsLocked && !r.IsMissingOrUnplayable) &&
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

        var target = _rows.FirstOrDefault(r => r.IsCurrentPlaying) ?? _rows.FirstOrDefault(r => r.IsNextToPlay);
        if (target != null)
        {
            PlaylistGrid.SelectedItem = target;
            PlaylistGrid.ScrollIntoView(target);
            _selectedHour = target.HourBucket;
            UpdateHourCounter();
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
        var (ok, msg) = await _store.Client.JumpQueueItemAsync(row.Id);
        WidgetStatusText.Text = ok ? $"✔ {msg}" : $"⚠ {msg}";
        if (ok) await _store.RefreshQueueAsync();
    }

    // ================= PHASE 1.5: MOVE =================
    private async void MoveBtn_Click(object sender, RoutedEventArgs e)
    {
        if (_store == null) return;
        var rows = PlaylistGrid.SelectedItems.OfType<PlaylistGridRow>().Where(r => r.QueueIndex.HasValue).ToList();
        if (rows.Count == 0) return;

        int? targetPos = PromptPositionDialog("Move Playlist Item(s)", $"Enter destination queue position (1–{Math.Max(1, LiveQueue.Count)}):", 1);
        if (!targetPos.HasValue) return;

        var (ok, msg) = await _store.Client.MoveQueueItemsAsync(rows.Select(r => r.Id).ToList(), targetPos.Value - 1);
        WidgetStatusText.Text = ok ? $"✔ {msg}" : $"⚠ {msg}";
        if (ok) await _store.RefreshQueueAsync();
    }

    // ================= PHASE 1.6: COPY =================
    private async void CopyBtn_Click(object sender, RoutedEventArgs e)
    {
        if (_store == null) return;
        var rows = PlaylistGrid.SelectedItems.OfType<PlaylistGridRow>().Where(r => r.QueueIndex.HasValue).ToList();
        if (rows.Count == 0) return;

        int? targetPos = PromptPositionDialog("Copy Playlist Item(s)", $"Insert {rows.Count} copied item(s) at position (1–{LiveQueue.Count + 1}):", LiveQueue.Count + 1);
        if (!targetPos.HasValue) return;

        var (ok, msg) = await _store.Client.CopyQueueItemsAsync(rows.Select(r => r.Id).ToList(), targetPos.Value - 1);
        WidgetStatusText.Text = ok ? $"✔ {msg}" : $"⚠ {msg}";
        if (ok) await _store.RefreshQueueAsync();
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

    private async Task ShowMediaInsertDialogAsync(bool isVoiceTrack, int defaultTargetIndex)
    {
        if (_store == null) return;
        var mediaList = _store.MediaLibrary.Count > 0
            ? _store.MediaLibrary.ToList()
            : await _store.Client.GetMediaAsync();

        var win = new Window
        {
            Title = isVoiceTrack ? "Insert Voice Track (Linked to Adjacent Assets)" : "Insert Media Asset into Broadcast Playlist",
            Width = 540,
            Height = 430,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            Owner = Window.GetWindow(this),
            Background = new SolidColorBrush(Color.FromRgb(17, 24, 35)),
            Foreground = Brushes.White
        };

        var root = new Grid { Margin = new Thickness(14) };
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        root.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });

        var searchBox = new TextBox
        {
            Background = new SolidColorBrush(Color.FromRgb(8, 12, 18)),
            Foreground = Brushes.White,
            BorderBrush = new SolidColorBrush(Color.FromRgb(36, 49, 69)),
            Padding = new Thickness(8, 5, 8, 5),
            Margin = new Thickness(0, 0, 0, 8)
        };
        var hintText = new TextBlock
        {
            Text = "Tip: Double-click any track to insert immediately, or drag it straight onto the Stack or Playlist.",
            FontSize = 10.5,
            Foreground = new SolidColorBrush(Color.FromRgb(148, 163, 184)),
            Margin = new Thickness(0, 0, 0, 6)
        };
        var topPanel = new StackPanel();
        topPanel.Children.Add(searchBox);
        topPanel.Children.Add(hintText);
        Grid.SetRow(topPanel, 0);

        var listBox = new ListBox
        {
            Background = new SolidColorBrush(Color.FromRgb(11, 17, 28)),
            Foreground = Brushes.White,
            BorderBrush = new SolidColorBrush(Color.FromRgb(36, 49, 69)),
            ItemsSource = mediaList,
            DisplayMemberPath = "Title",
            Margin = new Thickness(0, 0, 0, 8)
        };
        Grid.SetRow(listBox, 1);

        var posPanel = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 0, 0, 10) };
        posPanel.Children.Add(new TextBlock { Text = "Insert at:", VerticalAlignment = VerticalAlignment.Center, Foreground = Brushes.LightGray, Margin = new Thickness(0, 0, 8, 0) });
        var posCombo = new ComboBox { Width = 220, SelectedIndex = 0 };
        posCombo.Items.Add($"Selected Position (#{defaultTargetIndex + 1})");
        posCombo.Items.Add("Next-to-Play (#1)");
        posCombo.Items.Add("End of Playlist");
        posPanel.Children.Add(posCombo);
        Grid.SetRow(posPanel, 2);

        var dlgStatus = new TextBlock
        {
            Text = "",
            FontSize = 10.5,
            Foreground = new SolidColorBrush(Color.FromRgb(74, 222, 128)),
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(0, 0, 10, 0),
            TextTrimming = TextTrimming.CharacterEllipsis
        };

        async Task InsertChosenAsync(MediaItemDto chosen, bool closeAfter)
        {
            var currentQueue = LiveQueue;
            int targetIdx = posCombo.SelectedIndex switch
            {
                1 => 0,
                2 => currentQueue.Count,
                _ => Math.Clamp(defaultTargetIndex, 0, currentQueue.Count)
            };

            string? prevMediaId = isVoiceTrack && targetIdx > 0 && targetIdx - 1 < currentQueue.Count ? currentQueue[targetIdx - 1].MediaId : null;
            string? nextMediaId = isVoiceTrack && targetIdx < currentQueue.Count ? currentQueue[targetIdx].MediaId : null;

            var (ok, msg) = await _store!.Client.InsertMediaAtPositionAsync(
                chosen.Id,
                targetIdx,
                PlaybackSourceType.LiveAssistManual,
                isVoiceTrack: isVoiceTrack,
                linkedPrevMediaId: prevMediaId,
                linkedNextMediaId: nextMediaId);

            WidgetStatusText.Text = ok ? $"✔ {msg}" : $"⚠ {msg}";
            dlgStatus.Text = WidgetStatusText.Text;
            dlgStatus.Foreground = new SolidColorBrush(ok ? Color.FromRgb(74, 222, 128) : Color.FromRgb(251, 191, 36));
            if (ok)
            {
                await _store.RefreshQueueAsync();
                if (closeAfter) win.Close();
            }
        }

        Point dlgDragStart = default;
        MediaItemDto? dlgDragMedia = null;
        listBox.PreviewMouseLeftButtonDown += (_, args) =>
        {
            dlgDragStart = args.GetPosition(null);
            var dep = args.OriginalSource as DependencyObject;
            while (dep != null && dep is not ListBoxItem)
                dep = VisualTreeHelper.GetParent(dep);
            dlgDragMedia = (dep as ListBoxItem)?.DataContext as MediaItemDto;
        };
        listBox.MouseMove += (_, args) =>
        {
            if (args.LeftButton != MouseButtonState.Pressed || dlgDragMedia == null) return;
            var pos = args.GetPosition(null);
            if (Math.Abs(pos.X - dlgDragStart.X) > 6 || Math.Abs(pos.Y - dlgDragStart.Y) > 6)
            {
                var m = dlgDragMedia;
                dlgDragMedia = null;
                DragDrop.DoDragDrop(listBox, new DataObject(typeof(MediaItemDto), m), DragDropEffects.Copy);
            }
        };
        listBox.MouseDoubleClick += async (_, _) =>
        {
            if (listBox.SelectedItem is MediaItemDto chosen)
                await InsertChosenAsync(chosen, closeAfter: false);
        };

        searchBox.TextChanged += (_, _) =>
        {
            string q = searchBox.Text.Trim();
            listBox.ItemsSource = string.IsNullOrWhiteSpace(q)
                ? mediaList
                : mediaList.Where(m => m.Title.Contains(q, StringComparison.OrdinalIgnoreCase) || m.Artist.Contains(q, StringComparison.OrdinalIgnoreCase)).ToList();
        };

        var footerDock = new DockPanel();
        var btns = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right };
        DockPanel.SetDock(btns, Dock.Right);
        var okBtn = new Button { Content = isVoiceTrack ? "Insert Voice Track" : "Insert Media", Padding = new Thickness(12, 6, 12, 6), Margin = new Thickness(0, 0, 8, 0), Background = new SolidColorBrush(Color.FromRgb(30, 136, 229)), Foreground = Brushes.White, IsDefault = true };
        var cancelBtn = new Button { Content = "Close", Padding = new Thickness(12, 6, 12, 6), IsCancel = true, Background = new SolidColorBrush(Color.FromRgb(30, 41, 59)), Foreground = Brushes.White };
        okBtn.Click += async (_, _) => { if (listBox.SelectedItem is MediaItemDto chosen) await InsertChosenAsync(chosen, closeAfter: isVoiceTrack); };
        cancelBtn.Click += (_, _) => win.Close();
        btns.Children.Add(okBtn);
        btns.Children.Add(cancelBtn);
        footerDock.Children.Add(btns);
        footerDock.Children.Add(dlgStatus);
        Grid.SetRow(footerDock, 3);

        root.Children.Add(topPanel);
        root.Children.Add(listBox);
        root.Children.Add(posPanel);
        root.Children.Add(footerDock);
        win.Content = root;

        // Modeless Show() allows dragging tracks directly onto the Stack or Playlist behind the picker!
        win.Show();
        searchBox.Focus();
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

        MoreBtn.ContextMenu = menu;
        menu.IsOpen = true;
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

        var dg = new DataGrid
        {
            ItemsSource = deletedItems,
            AutoGenerateColumns = false,
            IsReadOnly = true,
            SelectionMode = DataGridSelectionMode.Single,
            Margin = new Thickness(0, 0, 0, 10)
        };
        dg.Columns.Add(new DataGridTextColumn { Header = "Title", Binding = new System.Windows.Data.Binding("Title"), Width = new DataGridLength(1, DataGridLengthUnitType.Star) });
        dg.Columns.Add(new DataGridTextColumn { Header = "Asset ID", Binding = new System.Windows.Data.Binding("MediaNumber"), Width = 85 });
        dg.Columns.Add(new DataGridTextColumn { Header = "Orig Pos", Binding = new System.Windows.Data.Binding("OriginalPosition"), Width = 65 });
        dg.Columns.Add(new DataGridTextColumn { Header = "Deleted At", Binding = new System.Windows.Data.Binding("LocalDeletedTime"), Width = 135 });
        dg.Columns.Add(new DataGridTextColumn { Header = "By", Binding = new System.Windows.Data.Binding("DeletedBy"), Width = 80 });
        Grid.SetRow(dg, 1);

        var btns = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right };
        var restoreBtn = new Button { Content = "↺ RESTORE", Padding = new Thickness(14, 6, 14, 6), Margin = new Thickness(0, 0, 8, 0), Background = new SolidColorBrush(Color.FromRgb(30, 136, 229)), Foreground = Brushes.White };
        var closeBtn = new Button { Content = "Close", Padding = new Thickness(12, 6, 12, 6), IsCancel = true, Background = new SolidColorBrush(Color.FromRgb(30, 41, 59)), Foreground = Brushes.White };
        restoreBtn.Click += async (_, _) =>
        {
            if (dg.SelectedItem is not DeletedPlaylistItemDto del) return;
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
        var dep = e.OriginalSource as DependencyObject;
        while (dep != null && dep is not DataGridRow)
            dep = VisualTreeHelper.GetParent(dep);
        var row = (dep as DataGridRow)?.Item as PlaylistGridRow;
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
                await _store.RefreshQueueAsync();
                WidgetStatusText.Text = $"✔ Dropped {paths.Length} item(s) from Windows Explorer into Broadcast Playlist.";
            }
            return;
        }

        // Compute target queue index from dropped DataGridRow
        var dep = e.OriginalSource as DependencyObject;
        while (dep != null && dep is not DataGridRow)
            dep = VisualTreeHelper.GetParent(dep);
        int targetIdx = (dep as DataGridRow)?.Item is PlaylistGridRow targetRow && targetRow.QueueIndex.HasValue
            ? targetRow.QueueIndex.Value
            : LiveQueue.Count;

        // 2. Dragged from BroadcastLibraryWidget (MediaItemDto)
        if (e.Data.GetDataPresent(typeof(MediaItemDto)) && e.Data.GetData(typeof(MediaItemDto)) is MediaItemDto media)
        {
            var (ok, msg) = await _store.Client.InsertMediaAtPositionAsync(media.Id, targetIdx, PlaybackSourceType.LiveAssistManual, addedBy: "PLAYLIST_DROP");
            WidgetStatusText.Text = ok ? $"✔ {msg}" : $"⚠ {msg}";
            if (ok) await _store.RefreshQueueAsync();
            return;
        }

        // 3. Direct Drag-to-Reorder inside BroadcastPlaylistWidget (QueueItemDto)
        if (e.Data.GetDataPresent(typeof(QueueItemDto)) && e.Data.GetData(typeof(QueueItemDto)) is QueueItemDto dragged && !dragged.IsRtmsLocked)
        {
            int clampedTarget = Math.Clamp(targetIdx, 0, Math.Max(0, LiveQueue.Count - 1));
            var reorderRes = await _store.Client.ReorderQueueItemWithResultAsync(dragged.Id, clampedTarget);
            WidgetStatusText.Text = reorderRes.Ok
                ? $"✔ Moved '{dragged.Title}' to position #{clampedTarget + 1}."
                : $"⚠ {reorderRes.Message}";
            await _store.RefreshQueueAsync();
        }
    }

    private async void PlCtxPlayNow_Click(object sender, RoutedEventArgs e)
    {
        if (_store == null || PlaylistGrid.SelectedItem is not PlaylistGridRow row || row.SourceQueueItem == null || row.IsCurrentPlaying) return;
        if (row.IsMissingOrUnplayable)
        {
            WidgetStatusText.Text = $"⚠ Cannot play '{row.Title}': media file is missing or unavailable.";
            return;
        }
        var res = await _store.Client.PlayQueueItemNowWithResultAsync(row.SourceQueueItem.Id);
        WidgetStatusText.Text = res.Ok ? $"▶ Fired '{row.Title}' On-Air." : $"⚠ {res.Message}";
        if (res.Ok) await _store.RefreshQueueAsync();
    }

    private async void PlCtxCue_Click(object sender, RoutedEventArgs e)
    {
        if (PlaylistGrid.SelectedItem is not PlaylistGridRow row || string.IsNullOrWhiteSpace(row.MediaId) || CueMediaRequested == null) return;
        await CueMediaRequested.Invoke(row.MediaId);
    }

    private async void PlCtxRemove_Click(object sender, RoutedEventArgs e)
    {
        if (_store == null || PlaylistGrid.SelectedItem is not PlaylistGridRow row || row.SourceQueueItem == null || row.IsCurrentPlaying) return;
        if (row.IsRtmsLocked)
        {
            WidgetStatusText.Text = "⚠ Locked RTMS commercial events cannot be removed.";
            return;
        }
        var res = await _store.Client.RemoveQueueItemWithResultAsync(row.SourceQueueItem.Id);
        WidgetStatusText.Text = res.Ok ? $"✕ Removed '{row.Title}' from Broadcast Playlist." : $"⚠ {res.Message}";
        if (res.Ok) await _store.RefreshQueueAsync();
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

        var saved = await _store.Client.SaveCuePointsAsync(first.MediaId, outroMs: newFadeMs.Value);
        if (saved == null)
        {
            WidgetStatusText.Text = $"⚠ Failed to save segue crossfade: {_store.Client.LastErrorMessage ?? "service error"}";
            return;
        }
        WidgetStatusText.Text = $"✔ Saved segue crossfade ({newFadeMs.Value} ms) for '{first.Title}' → '{second.Title}'.";
        await Task.WhenAll(_store.RefreshMediaAsync(), _store.RefreshQueueAsync());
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
