using System.IO;
using System.Windows;
using System.Windows.Controls;
using Microsoft.Win32;
using KrystalPlayout.Shared;

namespace KrystalPlayout.Desktop.Controls;

public partial class BroadcastLogsWidget : UserControl
{
    private StudioStateStore? _store;
    private IReadOnlyList<ActivityLogDto> _activityLogsCache = Array.Empty<ActivityLogDto>();
    private IReadOnlyList<PlaybackLogDto> _playbackLogsCache = Array.Empty<PlaybackLogDto>();

    public event Action<string>? StatusMessageChanged;

    public BroadcastLogsWidget()
    {
        InitializeComponent();
    }

    public void AttachStateStore(StudioStateStore store)
    {
        if (_store != null)
            _store.LogsChanged -= OnStoreLogsChanged;

        _store = store;
        _store.LogsChanged += OnStoreLogsChanged;
        ApplyLogs(_store.PlaybackLogs, _store.ActivityLogs);
    }

    private void OnStoreLogsChanged(IReadOnlyList<PlaybackLogDto> playback, IReadOnlyList<ActivityLogDto> activity) =>
        Dispatcher.BeginInvoke(() => ApplyLogs(playback, activity));

    private void ApplyLogs(IReadOnlyList<PlaybackLogDto> playback, IReadOnlyList<ActivityLogDto> activity)
    {
        _playbackLogsCache = playback;
        _activityLogsCache = activity;
        ApplyActivityLogFilter();
        PlaybackLogsDataGrid.ItemsSource = playback;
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

    private async void RefreshLogs_Click(object sender, RoutedEventArgs e)
    {
        if (_store != null)
            await _store.RefreshLogsAsync();
    }

    private void LogsTabActivityBtn_Click(object sender, RoutedEventArgs e)
    {
        ActivityLogsDataGrid.Visibility = Visibility.Visible;
        PlaybackLogsDataGrid.Visibility = Visibility.Collapsed;
        StudioUiHelpers.SetTabButtonSelected(LogsTabActivityBtn, LogsTabPlaybackBtn);
        if (_store != null) _ = _store.RefreshLogsAsync();
    }

    private void LogsTabPlaybackBtn_Click(object sender, RoutedEventArgs e)
    {
        ActivityLogsDataGrid.Visibility = Visibility.Collapsed;
        PlaybackLogsDataGrid.Visibility = Visibility.Visible;
        StudioUiHelpers.SetTabButtonSelected(LogsTabPlaybackBtn, LogsTabActivityBtn);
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
        StatusMessageChanged?.Invoke($"Exported {_activityLogsCache.Count} activity log entries to {Path.GetFileName(dlg.FileName)}.");
    }
}
