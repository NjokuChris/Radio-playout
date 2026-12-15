using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using Microsoft.Win32;
using KrystalPlayout.Shared;

namespace KrystalPlayout.Desktop.Controls;

public partial class BroadcastLogsWidget : UserControl
{
    private StudioStateStore? _store;
    private IReadOnlyList<ActivityLogDto> _activityLogsCache = Array.Empty<ActivityLogDto>();
    private IReadOnlyList<PlaybackLogDto> _playbackLogsCache = Array.Empty<PlaybackLogDto>();
    private List<ActivityLogDisplayRow> _filteredActivityRows = new();
    private List<PlaybackLogDisplayRow> _filteredPlaybackRows = new();
    private CancellationTokenSource? _dateQueryCts;

    public event Action<string>? StatusMessageChanged;

    public BroadcastLogsWidget()
    {
        InitializeComponent();
        PlaybackDatePicker.SelectedDate = DateTime.Today;
    }

    public void AttachStateStore(StudioStateStore store)
    {
        if (_store != null)
        {
            _store.LogsChanged -= OnStoreLogsChanged;
            _store.StationTimeZoneChanged -= OnStationTimeZoneChanged;
        }

        _store = store;
        _store.LogsChanged += OnStoreLogsChanged;
        _store.StationTimeZoneChanged += OnStationTimeZoneChanged;
        _activityLogsCache = store.ActivityLogs;
        _playbackLogsCache = store.PlaybackLogs;
        PlaybackDatePicker.SelectedDate = store.GetStationNow().Date;

        RenderAllViews();
    }

    private void OnStationTimeZoneChanged(string _) =>
        Dispatcher.InvokeAsync(RenderAllViews);

    private void OnStoreLogsChanged(IReadOnlyList<PlaybackLogDto> playback, IReadOnlyList<ActivityLogDto> activity) =>
        Dispatcher.InvokeAsync(() =>
        {
            _activityLogsCache = activity;
            if (FilterByDateCheck.IsChecked != true)
                _playbackLogsCache = playback;

            RenderAllViews();
        });

    public void ActivateActivityTab() => LogsTabActivityBtn_Click(this, new RoutedEventArgs());
    public void ActivatePlaybackLogsTab() => LogsTabPlaybackBtn_Click(this, new RoutedEventArgs());

    public IReadOnlyList<ActivityLogDisplayRow> GetDisplayedActivityRows() => _filteredActivityRows;
    public IReadOnlyList<PlaybackLogDisplayRow> GetDisplayedPlaybackRows() => _filteredPlaybackRows;

    private void RenderAllViews()
    {
        if (_store != null)
            LogsStationTzText.Text = $"TZ: {_store.StationTimeZoneId}";

        ApplyActivityLogFilter();
        ApplyPlaybackLogFilter();
    }

    private void LogsTabActivityBtn_Click(object sender, RoutedEventArgs e)
    {
        ActivityLogsDataGrid.Visibility = Visibility.Visible;
        PlaybackLogsDataGrid.Visibility = Visibility.Collapsed;
        PlaybackFilterBar.Visibility = Visibility.Collapsed;
        LogsTabActivityBtn.Background = new SolidColorBrush(Color.FromRgb(30, 136, 229));
        LogsTabActivityBtn.Foreground = Brushes.White;
        LogsTabPlaybackBtn.Background = new SolidColorBrush(Color.FromRgb(22, 32, 48));
        LogsTabPlaybackBtn.Foreground = new SolidColorBrush(Color.FromRgb(148, 163, 184));
        ApplyActivityLogFilter();
    }

    private void LogsTabPlaybackBtn_Click(object sender, RoutedEventArgs e)
    {
        ActivityLogsDataGrid.Visibility = Visibility.Collapsed;
        PlaybackLogsDataGrid.Visibility = Visibility.Visible;
        PlaybackFilterBar.Visibility = Visibility.Visible;
        LogsTabPlaybackBtn.Background = new SolidColorBrush(Color.FromRgb(30, 136, 229));
        LogsTabPlaybackBtn.Foreground = Brushes.White;
        LogsTabActivityBtn.Background = new SolidColorBrush(Color.FromRgb(22, 32, 48));
        LogsTabActivityBtn.Foreground = new SolidColorBrush(Color.FromRgb(148, 163, 184));
        ApplyPlaybackLogFilter();
    }

    private void ActivityLogSearchBox_TextChanged(object sender, TextChangedEventArgs e)
    {
        ApplyActivityLogFilter();
        ApplyPlaybackLogFilter();
    }

    private void PlaybackStatusFilterCombo_SelectionChanged(object sender, SelectionChangedEventArgs e) =>
        ApplyPlaybackLogFilter();

    private async void FilterByDateCheck_Changed(object sender, RoutedEventArgs e) =>
        await LoadFilteredPlaybackDateAsync();

    private async void PlaybackDatePicker_SelectedDateChanged(object? sender, SelectionChangedEventArgs e)
    {
        if (FilterByDateCheck.IsChecked == true)
            await LoadFilteredPlaybackDateAsync();
    }

    public async Task LoadFilteredPlaybackDateAsync()
    {
        if (_store == null) return;
        _dateQueryCts?.Cancel();
        _dateQueryCts?.Dispose();
        var cts = new CancellationTokenSource();
        _dateQueryCts = cts;

        try
        {
            if (FilterByDateCheck.IsChecked == true && PlaybackDatePicker.SelectedDate is DateTime selectedDate)
            {
                string ymd = selectedDate.ToString("yyyy-MM-dd");
                var records = await _store.Client.GetPlaybackLogsByDateAsync(ymd, 500, cts.Token);
                if (cts.IsCancellationRequested) return;
                _playbackLogsCache = records;
                StatusMessageChanged?.Invoke($"✔ Loaded {_playbackLogsCache.Count} playback record(s) for {ymd} ({_store.StationTimeZoneId}).");
            }
            else
            {
                var records = await _store.Client.GetPlaybackLogsAsync(200, cts.Token);
                if (cts.IsCancellationRequested) return;
                _playbackLogsCache = records;
            }
            ApplyPlaybackLogFilter();
        }
        catch (OperationCanceledException)
        {
        }
    }

    private void ApplyActivityLogFilter()
    {
        if (ActivityLogsDataGrid == null) return;
        string q = ActivityLogSearchBox?.Text?.Trim() ?? string.Empty;
        var tz = _store?.StationTimeZone ?? TimeZoneInfo.Local;

        IEnumerable<ActivityLogDto> src = _activityLogsCache;
        if (!string.IsNullOrWhiteSpace(q))
        {
            src = src.Where(a =>
                a.Title.Contains(q, StringComparison.OrdinalIgnoreCase) ||
                a.EntityType.Contains(q, StringComparison.OrdinalIgnoreCase) ||
                a.Action.Contains(q, StringComparison.OrdinalIgnoreCase) ||
                a.Username.Contains(q, StringComparison.OrdinalIgnoreCase));
        }

        _filteredActivityRows = src.Select(a =>
        {
            var utc = DateTime.SpecifyKind(a.CreatedAtUtc, DateTimeKind.Utc);
            var local = TimeZoneInfo.ConvertTimeFromUtc(utc, tz);
            return new ActivityLogDisplayRow(
                a,
                local.ToString("yyyy-MM-dd"),
                local.ToString("HH:mm:ss"),
                utc.ToString("yyyy-MM-dd HH:mm:ss"),
                a.Title,
                a.EntityType,
                a.Action,
                a.Username);
        }).ToList();

        ActivityLogsDataGrid.ItemsSource = _filteredActivityRows;
    }

    private void ApplyPlaybackLogFilter()
    {
        if (PlaybackLogsDataGrid == null) return;
        string q = ActivityLogSearchBox?.Text?.Trim() ?? string.Empty;
        string statusTag = (PlaybackStatusFilterCombo?.SelectedItem as ComboBoxItem)?.Tag?.ToString() ?? "ALL";
        var tz = _store?.StationTimeZone ?? TimeZoneInfo.Local;

        int playedCount = 0;
        int partialCount = 0;
        int missedCount = 0;
        int failedCount = 0;
        int cancelledCount = 0;

        foreach (var l in _playbackLogsCache)
        {
            switch (BroadcastDisplayHelper.FormatLogFilterBucket(l.CompletionStatus))
            {
                case "Played": playedCount++; break;
                case "Partially Played": partialCount++; break;
                case "Missed": missedCount++; break;
                case "Failed": failedCount++; break;
                case "Cancelled": cancelledCount++; break;
            }
        }

        if (PlaybackSummaryCountsText != null)
        {
            PlaybackSummaryCountsText.Text =
                $"Played: {playedCount} • Partial: {partialCount} • Missed: {missedCount} • Failed: {failedCount} • Cancelled: {cancelledCount}";
        }

        IEnumerable<PlaybackLogDto> src = _playbackLogsCache;
        if (statusTag != "ALL")
        {
            src = src.Where(l => string.Equals(
                BroadcastDisplayHelper.FormatLogFilterBucket(l.CompletionStatus),
                statusTag,
                StringComparison.OrdinalIgnoreCase));
        }

        if (!string.IsNullOrWhiteSpace(q))
        {
            src = src.Where(l =>
                l.MediaTitle.Contains(q, StringComparison.OrdinalIgnoreCase) ||
                l.MediaNumber.Contains(q, StringComparison.OrdinalIgnoreCase) ||
                l.ClientName.Contains(q, StringComparison.OrdinalIgnoreCase) ||
                l.MediaArtist.Contains(q, StringComparison.OrdinalIgnoreCase) ||
                l.ContractNumber.Contains(q, StringComparison.OrdinalIgnoreCase) ||
                l.OutputDevice.Contains(q, StringComparison.OrdinalIgnoreCase) ||
                BroadcastDisplayHelper.FormatPlaybackRecordStatus(l.CompletionStatus).Contains(q, StringComparison.OrdinalIgnoreCase));
        }

        _filteredPlaybackRows = src
            .OrderByDescending(l => l.StartedAtUtc)
            .Select(l =>
            {
                var utcStart = DateTime.SpecifyKind(l.StartedAtUtc, DateTimeKind.Utc);
                string stationLocal = BroadcastDisplayHelper.FormatStationLocalTime(utcStart, tz);
                string utcDisplay = utcStart.ToString("yyyy-MM-dd HH:mm:ss");
                string clientOrArtist = !string.IsNullOrWhiteSpace(l.ClientName) ? l.ClientName : l.MediaArtist;
                string durRatio = l.ExpectedDurationMs > 0
                    ? $"{BroadcastDisplayHelper.FormatDurationMs(l.PlayedDurationMs)} / {BroadcastDisplayHelper.FormatDurationMs(l.ExpectedDurationMs)}"
                    : BroadcastDisplayHelper.FormatDurationMs(l.PlayedDurationMs);

                return new PlaybackLogDisplayRow(
                    l,
                    stationLocal,
                    utcDisplay,
                    l.MediaNumber,
                    l.MediaTitle,
                    clientOrArtist,
                    durRatio,
                    BroadcastDisplayHelper.FormatPlaybackRecordStatus(l.CompletionStatus),
                    BroadcastDisplayHelper.GetStatusBrush(l.CompletionStatus),
                    l.PlaybackSource.ToString(),
                    l.SyncedToRtms);
            }).ToList();

        PlaybackLogsDataGrid.ItemsSource = _filteredPlaybackRows;
    }

    public List<string> BuildActiveTabCsvLines()
    {
        bool isPlaybackTab = PlaybackLogsDataGrid.Visibility == Visibility.Visible;
        string tzId = _store?.StationTimeZoneId ?? TimeZoneInfo.Local.Id;
        var lines = new List<string>();

        if (isPlaybackTab)
        {
            lines.Add(BroadcastDisplayHelper.BuildCsvRow(
                "LogId", "StationTimeZone", "StationLocalTime", "StartedAtUtc", "EndedAtUtc",
                "MediaNumber", "MediaTitle", "ClientOrArtist", "ContractNumber", "RtmsScheduleId",
                "Outcome", "RawCompletionStatus", "PlayedMs", "ExpectedMs", "Source", "OutputDevice",
                "SyncedToRtms", "ErrorMessage"));

            foreach (var row in _filteredPlaybackRows)
            {
                var l = row.Log;
                string utcStart = DateTime.SpecifyKind(l.StartedAtUtc, DateTimeKind.Utc).ToString("O");
                string utcEnd = l.EndedAtUtc.HasValue
                    ? DateTime.SpecifyKind(l.EndedAtUtc.Value, DateTimeKind.Utc).ToString("O")
                    : string.Empty;
                lines.Add(BroadcastDisplayHelper.BuildCsvRow(
                    l.Id,
                    tzId,
                    row.StationLocalDisplay,
                    utcStart,
                    utcEnd,
                    l.MediaNumber,
                    l.MediaTitle,
                    row.ClientOrArtist,
                    l.ContractNumber,
                    l.RtmsScheduleId?.ToString() ?? string.Empty,
                    row.StatusLabel,
                    l.CompletionStatus.ToString(),
                    l.PlayedDurationMs.ToString(),
                    l.ExpectedDurationMs.ToString(),
                    l.PlaybackSource.ToString(),
                    l.OutputDevice,
                    l.SyncedToRtms ? "true" : "false",
                    l.ErrorMessage ?? string.Empty));
            }
        }
        else
        {
            lines.Add(BroadcastDisplayHelper.BuildCsvRow(
                "StationTimeZone", "StationDate", "StationTime", "CreatedAtUtc",
                "Action", "Title", "EntityType", "Operator"));

            foreach (var row in _filteredActivityRows)
            {
                var a = row.Activity;
                lines.Add(BroadcastDisplayHelper.BuildCsvRow(
                    tzId,
                    row.StationDate,
                    row.StationTime,
                    DateTime.SpecifyKind(a.CreatedAtUtc, DateTimeKind.Utc).ToString("O"),
                    a.Action,
                    a.Title,
                    a.EntityType,
                    a.Username));
            }
        }

        return lines;
    }

    private async void RefreshLogs_Click(object sender, RoutedEventArgs e)
    {
        if (_store == null) return;
        await _store.RefreshLogsAsync();
        if (FilterByDateCheck.IsChecked == true)
            await LoadFilteredPlaybackDateAsync();
        StatusMessageChanged?.Invoke($"✔ Refreshed studio & broadcast playback logs ({_store.StationTimeZoneId}).");
    }

    private void ExportActivityLogsCsv_Click(object sender, RoutedEventArgs e)
    {
        bool isPlaybackTab = PlaybackLogsDataGrid.Visibility == Visibility.Visible;
        var dlg = new SaveFileDialog
        {
            Title = isPlaybackTab ? "Export Broadcast Playback Logs CSV" : "Export Activity Log CSV",
            Filter = "CSV File (*.csv)|*.csv",
            FileName = isPlaybackTab
                ? $"KrystalPlayout_PlaybackLogs_{DateTime.Now:yyyyMMdd_HHmm}.csv"
                : $"KrystalPlayout_ActivityLog_{DateTime.Now:yyyyMMdd_HHmm}.csv"
        };
        if (dlg.ShowDialog() != true) return;

        var lines = BuildActiveTabCsvLines();
        File.WriteAllLines(dlg.FileName, lines);
        int exportedCount = Math.Max(0, lines.Count - 1);
        StatusMessageChanged?.Invoke($"✔ Exported {exportedCount} {(isPlaybackTab ? "playback" : "activity")} log row(s) to {Path.GetFileName(dlg.FileName)}.");
    }

    public sealed record ActivityLogDisplayRow(
        ActivityLogDto Activity,
        string StationDate,
        string StationTime,
        string UtcTimestamp,
        string Title,
        string EntityType,
        string Action,
        string Username);

    public sealed record PlaybackLogDisplayRow(
        PlaybackLogDto Log,
        string StationLocalDisplay,
        string UtcTimestampDisplay,
        string MediaNumber,
        string MediaTitle,
        string ClientOrArtist,
        string DurationRatio,
        string StatusLabel,
        Brush StatusBrush,
        string SourceName,
        bool SyncedToRtms);
}
