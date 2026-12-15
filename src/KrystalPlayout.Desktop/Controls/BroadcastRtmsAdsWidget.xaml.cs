using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using KrystalPlayout.Shared;

namespace KrystalPlayout.Desktop.Controls;

public partial class BroadcastRtmsAdsWidget : UserControl
{
    private StudioStateStore? _store;
    public Func<string>? RtmsBaseUrlProvider { get; set; }

    public event Action<string>? StatusMessageChanged;

    public BroadcastRtmsAdsWidget()
    {
        InitializeComponent();
    }

    public void AttachStateStore(StudioStateStore store)
    {
        if (_store != null)
        {
            _store.SchedulesChanged -= OnStoreSchedulesChanged;
            _store.TelemetryChanged -= OnStoreTelemetryChanged;
            _store.StationTimeZoneChanged -= OnStationTimeZoneChanged;
        }

        _store = store;
        _store.SchedulesChanged += OnStoreSchedulesChanged;
        _store.TelemetryChanged += OnStoreTelemetryChanged;
        _store.StationTimeZoneChanged += OnStationTimeZoneChanged;
        ApplySchedules(_store.Schedules, _store.ScheduleEvents);
    }

    private void OnStationTimeZoneChanged(string _) =>
        Dispatcher.InvokeAsync(() =>
        {
            if (_store != null)
                ApplySchedules(_store.Schedules, _store.ScheduleEvents);
        });

    private void OnStoreSchedulesChanged(IReadOnlyList<ScheduleDto> schedules, IReadOnlyList<ScheduleEventDto> events) =>
        Dispatcher.InvokeAsync(() => ApplySchedules(schedules, events));

    private void OnStoreTelemetryChanged(PlaybackTelemetryDto t) =>
        Dispatcher.InvokeAsync(() =>
            RtmsDedicatedStatusText.Text = $"{t.RtmsSyncStatus} • Pending Outbox: {t.PendingRtmsSyncCount}");

    private void ApplySchedules(IReadOnlyList<ScheduleDto> schedules, IReadOnlyList<ScheduleEventDto> events)
    {
        if (_store != null)
            RtmsStationTzText.Text = $"TZ: {_store.StationTimeZoneId}";

        SchedulesDataGrid.ItemsSource = schedules.Select(s => new RtmsScheduleRow(
            s,
            s.Id,
            s.Name,
            s.ClientName,
            s.ContractNumber,
            s.HourPoints.Count > 0 ? string.Join(", ", s.HourPoints) : "--",
            BroadcastDisplayHelper.FormatDaysSummary(s.DaysOfWeek),
            BroadcastDisplayHelper.FormatWeeksSummary(s.WeeksOfMonth),
            s.Priority,
            BroadcastDisplayHelper.FormatScheduleConflictSummary(s),
            $"{s.StartDate} → {s.EndDate}",
            s.Status)).ToList();

        RtmsTodayAdEventsGrid.ItemsSource = events
            .OrderBy(e => e.ScheduledTimestampUtc == default ? DateTime.MaxValue : e.ScheduledTimestampUtc)
            .ThenBy(e => e.ScheduledTime, StringComparer.Ordinal)
            .Select(e => new RtmsAdEventRow(
                e,
                BroadcastDisplayHelper.FormatEventStationTime(e, _store),
                BroadcastDisplayHelper.FormatEventUtcTime(e),
                e.EventName,
                e.EventType,
                e.Priority,
                BroadcastDisplayHelper.FormatPlaybackRecordStatus(e.ExecutionStatus),
                BroadcastDisplayHelper.GetStatusBrush(e.ExecutionStatus),
                e.Notes))
            .ToList();
    }

    public async Task SyncRtmsAsync()
    {
        if (_store == null) return;
        var syncRes = await _store.Client.TriggerRtmsSyncWithResultAsync();
        if (!syncRes.Ok || syncRes.Data == null)
        {
            StatusMessageChanged?.Invoke($"⚠ RTMS sync failed: {syncRes.Message}");
            return;
        }
        await _store.RefreshSchedulesAsync();
        await _store.RefreshLogsAsync();
        StatusMessageChanged?.Invoke(syncRes.Data.Success
            ? $"✔ {syncRes.Data.StatusMessage}"
            : $"⚠ {syncRes.Data.StatusMessage}");
    }

    public async void SyncRtmsNow_Click(object sender, RoutedEventArgs e)
        => await SyncRtmsAsync();

    private void OpenRtmsLoginDialog_Click(object sender, RoutedEventArgs e)
    {
        if (_store == null) return;
        var win = new Window
        {
            Title = "Connect & Sign In to Krystal RTMS",
            Width = 440,
            Height = 310,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            Owner = Window.GetWindow(this),
            ResizeMode = ResizeMode.NoResize,
            Background = new SolidColorBrush(Color.FromRgb(15, 23, 42)),
            Foreground = Brushes.White
        };

        string defaultUrl = RtmsBaseUrlProvider?.Invoke() ?? "http://127.0.0.1:8000/api";
        if (string.IsNullOrWhiteSpace(defaultUrl)) defaultUrl = "http://127.0.0.1:8000/api";

        var sp = new StackPanel { Margin = new Thickness(16) };
        sp.Children.Add(new TextBlock { Text = "RTMS API Base URL:", Foreground = Brushes.LightGray, Margin = new Thickness(0, 0, 0, 3) });
        var urlBox = new TextBox { Text = defaultUrl, Background = new SolidColorBrush(Color.FromRgb(8, 12, 18)), Foreground = Brushes.White, Padding = new Thickness(8, 5, 8, 5), Margin = new Thickness(0, 0, 0, 10) };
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
            var (ok, msg) = await _store.Client.LoginToRtmsAsync(urlBox.Text.Trim(), emailBox.Text.Trim(), passBox.Password);
            statusTxt.Text = msg;
            connectBtn.IsEnabled = true;
            if (ok)
            {
                RtmsDedicatedStatusText.Text = $"✔ {msg}";
                StatusMessageChanged?.Invoke($"✔ RTMS Connected: {msg}");
                await _store.RefreshSchedulesAsync();
                win.Close();
            }
        };
        btns.Children.Add(connectBtn);
        btns.Children.Add(cancelBtn);
        sp.Children.Add(btns);
        win.Content = sp;
        win.ShowDialog();
    }

    private void CreateAdCampaignDialog_Click(object sender, RoutedEventArgs e)
    {
        if (_store == null) return;
        var dlg = new ScheduleEditorDialog(
            _store,
            existing: null,
            defaultScheduleType: "Commercial",
            titleOverride: "Schedule Commercial Ad Campaign (RTMS Priority-1 Protected)")
        {
            Owner = Window.GetWindow(this)
        };
        if (dlg.ShowDialog() == true && dlg.SavedSchedule != null)
        {
            RtmsDedicatedStatusText.Text = $"✔ Saved ad campaign '{dlg.SavedSchedule.Name}'";
            StatusMessageChanged?.Invoke(RtmsDedicatedStatusText.Text);
        }
    }

    private void SchedulesDataGrid_MouseDoubleClick(object sender, MouseButtonEventArgs e) =>
        EditAdCampaignDialog_Click(sender, e);

    private void EditAdCampaignDialog_Click(object sender, RoutedEventArgs e)
    {
        if (_store == null) return;
        if (SchedulesDataGrid.SelectedItem is not RtmsScheduleRow row)
        {
            RtmsDedicatedStatusText.Text = "⚠ Select an ad campaign row to edit.";
            StatusMessageChanged?.Invoke(RtmsDedicatedStatusText.Text);
            return;
        }

        var dlg = new ScheduleEditorDialog(
            _store,
            existing: row.Schedule,
            defaultScheduleType: row.Schedule.ScheduleType,
            titleOverride: $"Edit Ad Campaign — {row.Name}")
        {
            Owner = Window.GetWindow(this)
        };
        if (dlg.ShowDialog() == true && dlg.SavedSchedule != null)
        {
            RtmsDedicatedStatusText.Text = $"✔ Updated ad campaign '{dlg.SavedSchedule.Name}'";
            StatusMessageChanged?.Invoke(RtmsDedicatedStatusText.Text);
        }
    }

    private async void DeleteSelectedSchedule_Click(object sender, RoutedEventArgs e)
    {
        if (_store == null || SchedulesDataGrid.SelectedItem is not RtmsScheduleRow row) return;
        var sch = row.Schedule;
        if (MessageBox.Show($"Delete ad campaign '{sch.Name}'?", "Confirm Delete", MessageBoxButton.YesNo, MessageBoxImage.Warning) != MessageBoxResult.Yes) return;
        var res = await _store.Client.DeleteScheduleWithResultAsync(sch.Id);
        if (!res.Ok)
        {
            RtmsDedicatedStatusText.Text = $"⚠ Delete failed: {res.Message}";
            StatusMessageChanged?.Invoke(RtmsDedicatedStatusText.Text);
            return;
        }
        await _store.RefreshSchedulesAsync();
        RtmsDedicatedStatusText.Text = $"✔ Deleted ad campaign '{sch.Name}'.";
        StatusMessageChanged?.Invoke(RtmsDedicatedStatusText.Text);
    }

    private async void MaterializeTodayAds_Click(object sender, RoutedEventArgs e)
    {
        if (_store == null) return;
        var res = await _store.Client.MaterializeTodayScheduleEventsWithResultAsync();
        if (!res.Ok || res.Data == null)
        {
            RtmsDedicatedStatusText.Text = $"⚠ Failed to materialize ad slots: {res.Message}";
            StatusMessageChanged?.Invoke(RtmsDedicatedStatusText.Text);
            return;
        }
        await _store.RefreshSchedulesAsync();
        RtmsDedicatedStatusText.Text = $"✔ Materialized {res.Data.Count} scheduled ad slot(s) for today.";
        StatusMessageChanged?.Invoke(RtmsDedicatedStatusText.Text);
    }

    private async void FireSelectedAdEventNext_Click(object sender, RoutedEventArgs e)
    {
        if (_store == null || RtmsTodayAdEventsGrid.SelectedItem is not RtmsAdEventRow row) return;
        var (ok, msg) = await _store.Client.QueueScheduledAdEventNextAsync(row.Event.Id);
        RtmsDedicatedStatusText.Text = ok ? $"✔ {msg}" : $"⚠ {msg}";
        StatusMessageChanged?.Invoke(RtmsDedicatedStatusText.Text);
        if (ok)
        {
            await _store.RefreshQueueAsync();
            await _store.RefreshSchedulesAsync();
        }
    }

    public sealed record RtmsScheduleRow(
        ScheduleDto Schedule,
        string Id,
        string Name,
        string ClientName,
        string ContractNumber,
        string TimesSummary,
        string DaysSummary,
        string WeeksSummary,
        int Priority,
        string ConflictSummary,
        string DateWindow,
        string Status);

    public sealed record RtmsAdEventRow(
        ScheduleEventDto Event,
        string StationLocalTime,
        string UtcTime,
        string EventName,
        string EventType,
        int Priority,
        string StatusLabel,
        Brush StatusBrush,
        string Notes);
}
