using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using KrystalPlayout.Shared;

namespace KrystalPlayout.Desktop.Controls;

public partial class BroadcastSchedulerWidget : UserControl
{
    private StudioStateStore? _store;
    private IReadOnlyList<ScheduleDto> _schedules = Array.Empty<ScheduleDto>();
    private IReadOnlyList<ScheduleEventDto> _events = Array.Empty<ScheduleEventDto>();
    private IReadOnlyList<QueueItemDto> _liveQueue = Array.Empty<QueueItemDto>();
    private IReadOnlyList<FormatClockDto> _clocks = Array.Empty<FormatClockDto>();

    public event Action<string>? StatusMessageChanged;
    public event Action? FormatClockAppliedToQueue;

    public BroadcastSchedulerWidget()
    {
        InitializeComponent();
    }

    public void AttachStateStore(StudioStateStore store)
    {
        if (_store != null)
        {
            _store.SchedulesChanged -= OnSchedulesChanged;
            _store.FormatClocksChanged -= OnFormatClocksChanged;
            _store.QueueChanged -= OnQueueChanged;
            _store.StationTimeZoneChanged -= OnStationTimeZoneChanged;
        }

        _store = store;
        _store.SchedulesChanged += OnSchedulesChanged;
        _store.FormatClocksChanged += OnFormatClocksChanged;
        _store.QueueChanged += OnQueueChanged;
        _store.StationTimeZoneChanged += OnStationTimeZoneChanged;

        _schedules = store.Schedules;
        _events = store.ScheduleEvents;
        _liveQueue = store.LiveQueue;
        _clocks = store.FormatClocks;

        RenderTimeZoneHeader();
        RenderScheduleViews();
        BindFormatClocks();
    }

    public async Task LoadFormatClocksAsync()
    {
        if (_store == null) return;
        try
        {
            await _store.RefreshFormatClocksAsync();
        }
        catch { }
    }

    private void OnStationTimeZoneChanged(string _) =>
        Dispatcher.InvokeAsync(() =>
        {
            RenderTimeZoneHeader();
            RenderScheduleViews();
        });

    private void OnSchedulesChanged(IReadOnlyList<ScheduleDto> schedules, IReadOnlyList<ScheduleEventDto> events) =>
        Dispatcher.InvokeAsync(() =>
        {
            _schedules = schedules;
            _events = events;
            RenderScheduleViews();
        });

    private void OnFormatClocksChanged(IReadOnlyList<FormatClockDto> clocks) =>
        Dispatcher.InvokeAsync(() =>
        {
            _clocks = clocks;
            BindFormatClocks();
        });

    private void OnQueueChanged(IReadOnlyList<QueueItemDto> queue) =>
        Dispatcher.InvokeAsync(() =>
        {
            _liveQueue = queue;
            UpdateSelectedClockSummary();
        });

    private void RenderTimeZoneHeader()
    {
        if (_store == null) return;
        string nowLocal = _store.GetStationNow().ToString("HH:mm");
        StationTimeZoneText.Text = $"TZ: {_store.StationTimeZoneId} ({nowLocal})";
    }

    private void RenderScheduleViews()
    {
        if (SchedulesOverviewDataGrid == null || ScheduleEventsDataGrid == null) return;
        RenderTimeZoneHeader();

        var scheduleRows = _schedules.Select(s => new ScheduleOverviewRow(
            s,
            s.Name,
            s.ScheduleType,
            s.HourPoints.Count > 0 ? string.Join(", ", s.HourPoints) : "--",
            BroadcastDisplayHelper.FormatDaysSummary(s.DaysOfWeek),
            BroadcastDisplayHelper.FormatWeeksSummary(s.WeeksOfMonth),
            s.Priority,
            BroadcastDisplayHelper.FormatScheduleConflictSummary(s),
            $"{s.StartDate} → {s.EndDate}",
            s.Status)).ToList();
        SchedulesOverviewDataGrid.ItemsSource = scheduleRows;

        int scheduledCount = _events.Count(e => e.ExecutionStatus == PlaybackRecordStatus.Scheduled);
        int queuedCount = _events.Count(e => e.ExecutionStatus is PlaybackRecordStatus.Queued or PlaybackRecordStatus.Started);
        int missedCount = _events.Count(e => e.ExecutionStatus == PlaybackRecordStatus.Missed);
        int playedCount = _events.Count(e => e.ExecutionStatus is PlaybackRecordStatus.Completed or PlaybackRecordStatus.PartiallyPlayed or PlaybackRecordStatus.Interrupted);
        EventCountsSummaryText.Text = $"Scheduled: {scheduledCount} • Queued: {queuedCount} • Missed: {missedCount} • Played: {playedCount}";

        ApplyEventFilter();
    }

    private void ApplyEventFilter()
    {
        if (ScheduleEventsDataGrid == null || EventStatusFilterCombo == null) return;
        string tag = (EventStatusFilterCombo.SelectedItem as ComboBoxItem)?.Tag?.ToString() ?? "ALL";
        IEnumerable<ScheduleEventDto> filtered = tag switch
        {
            "SCHEDULED" => _events.Where(e => e.ExecutionStatus == PlaybackRecordStatus.Scheduled),
            "QUEUED" => _events.Where(e => e.ExecutionStatus is PlaybackRecordStatus.Queued or PlaybackRecordStatus.Started),
            "MISSED" => _events.Where(e => e.ExecutionStatus == PlaybackRecordStatus.Missed),
            "PLAYED" => _events.Where(e => e.ExecutionStatus is PlaybackRecordStatus.Completed or PlaybackRecordStatus.PartiallyPlayed or PlaybackRecordStatus.Interrupted),
            _ => _events
        };

        var rows = filtered
            .OrderBy(e => e.ScheduledTimestampUtc == default ? DateTime.MaxValue : e.ScheduledTimestampUtc)
            .ThenBy(e => e.ScheduledTime, StringComparer.Ordinal)
            .ThenBy(e => e.Priority)
            .Select(e => new ScheduleEventRow(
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

        ScheduleEventsDataGrid.ItemsSource = rows;
    }

    private void BindFormatClocks()
    {
        string? prevId = (FormatClockCombo.SelectedItem as FormatClockDto)?.Id;
        FormatClockCombo.ItemsSource = _clocks;

        if (_clocks.Count == 0)
        {
            FormatClockCombo.SelectedIndex = -1;
            UpdateSelectedClockSummary();
            return;
        }

        int matchIdx = prevId != null
            ? _clocks.ToList().FindIndex(c => string.Equals(c.Id, prevId, StringComparison.OrdinalIgnoreCase))
            : -1;
        FormatClockCombo.SelectedIndex = matchIdx >= 0 ? matchIdx : 0;
        UpdateSelectedClockSummary();
    }

    private void UpdateSelectedClockSummary()
    {
        if (FormatClockCombo.SelectedItem is not FormatClockDto clock)
        {
            FormatClockSummaryText.Text = "No Format Clocks configured";
            ClockSlotBreakdownText.Text = "Slots: --";
            ClockQueueCorrespondenceText.Text = "In Live Queue: 0 items";
            return;
        }

        FormatClockSummaryText.Text =
            $"{clock.Slots.Count} slots • {clock.TargetDurationMinutes}m • Sep: {clock.ArtistSeparationMinutes}m artist / {clock.TitleSeparationMinutes}m title";

        var slotSummary = clock.Slots.Count == 0
            ? "No slots defined"
            : string.Join(" → ", clock.Slots.OrderBy(s => s.SlotOrder).Select(s =>
                $"#{s.SlotOrder} {s.CategoryName}{(s.SlotType == "VoiceTrack" ? " [VT]" : "")}"));
        ClockSlotBreakdownText.Text = $"Clock Wheel: {slotSummary}";

        string marker = $"CLOCK:{clock.Name}";
        var matched = _liveQueue.Where(q => string.Equals(q.AddedBy, marker, StringComparison.OrdinalIgnoreCase)).ToList();
        long matchedMs = matched.Sum(q => q.DurationMs);
        ClockQueueCorrespondenceText.Text = matched.Count > 0
            ? $"Live Queue Match: {matched.Count} item(s) ({BroadcastDisplayHelper.FormatDurationMs(matchedMs)})"
            : "Live Queue Match: 0 items (generate to materialize)";
    }

    private void FormatClockCombo_SelectionChanged(object sender, SelectionChangedEventArgs e) =>
        UpdateSelectedClockSummary();

    private void EventStatusFilterCombo_SelectionChanged(object sender, SelectionChangedEventArgs e) =>
        ApplyEventFilter();

    private void SchedulesOverviewDataGrid_MouseDoubleClick(object sender, MouseButtonEventArgs e) =>
        EditSelectedSchedule_Click(sender, e);

    private void CreateSchedule_Click(object sender, RoutedEventArgs e)
    {
        if (_store == null) return;
        var dlg = new ScheduleEditorDialog(_store, existing: null, defaultScheduleType: "Programme")
        {
            Owner = Window.GetWindow(this)
        };
        if (dlg.ShowDialog() == true && dlg.SavedSchedule != null)
        {
            SchedulerStatusSummaryText.Text = $"✔ Saved schedule '{dlg.SavedSchedule.Name}'";
            StatusMessageChanged?.Invoke(SchedulerStatusSummaryText.Text);
        }
    }

    private void EditSelectedSchedule_Click(object sender, RoutedEventArgs e)
    {
        if (_store == null) return;
        if (SchedulesOverviewDataGrid.SelectedItem is not ScheduleOverviewRow row)
        {
            SchedulerStatusSummaryText.Text = "⚠ Select a schedule row first to edit.";
            StatusMessageChanged?.Invoke(SchedulerStatusSummaryText.Text);
            return;
        }

        var dlg = new ScheduleEditorDialog(_store, existing: row.Schedule, defaultScheduleType: row.Schedule.ScheduleType)
        {
            Owner = Window.GetWindow(this)
        };
        if (dlg.ShowDialog() == true && dlg.SavedSchedule != null)
        {
            SchedulerStatusSummaryText.Text = $"✔ Updated schedule '{dlg.SavedSchedule.Name}'";
            StatusMessageChanged?.Invoke(SchedulerStatusSummaryText.Text);
        }
    }

    private async void DeleteSelectedSchedule_Click(object sender, RoutedEventArgs e)
    {
        if (_store == null) return;
        if (SchedulesOverviewDataGrid.SelectedItem is not ScheduleOverviewRow row)
        {
            SchedulerStatusSummaryText.Text = "⚠ Select a schedule row to delete.";
            StatusMessageChanged?.Invoke(SchedulerStatusSummaryText.Text);
            return;
        }

        var confirm = MessageBox.Show(
            $"Delete schedule '{row.Name}'?\nPending future queued spots from this schedule should be verified afterwards.",
            "Confirm Schedule Removal",
            MessageBoxButton.YesNo,
            MessageBoxImage.Warning);
        if (confirm != MessageBoxResult.Yes) return;

        var res = await _store.Client.DeleteScheduleWithResultAsync(row.Schedule.Id);
        if (!res.Ok)
        {
            SchedulerStatusSummaryText.Text = $"⚠ Delete failed: {res.Message}";
            StatusMessageChanged?.Invoke(SchedulerStatusSummaryText.Text);
            return;
        }

        await _store.RefreshSchedulesAsync();
        SchedulerStatusSummaryText.Text = $"🗑 Deleted schedule '{row.Name}'.";
        StatusMessageChanged?.Invoke(SchedulerStatusSummaryText.Text);
    }

    private async void MaterializeToday_Click(object sender, RoutedEventArgs e)
    {
        if (_store == null) return;
        var res = await _store.Client.MaterializeTodayScheduleEventsWithResultAsync();
        if (!res.Ok || res.Data == null)
        {
            SchedulerStatusSummaryText.Text = $"⚠ Materialize failed: {res.Message}";
            StatusMessageChanged?.Invoke(SchedulerStatusSummaryText.Text);
            return;
        }

        await _store.RefreshSchedulesAsync();
        SchedulerStatusSummaryText.Text = $"✔ Materialized {res.Data.Count} broadcast event(s) for today ({_store.StationTimeZoneId}).";
        StatusMessageChanged?.Invoke(SchedulerStatusSummaryText.Text);
    }

    private async void QueueSelectedEventNext_Click(object sender, RoutedEventArgs e)
    {
        if (_store == null) return;
        if (ScheduleEventsDataGrid.SelectedItem is not ScheduleEventRow row)
        {
            SchedulerStatusSummaryText.Text = "⚠ Select a materialized broadcast event row first.";
            StatusMessageChanged?.Invoke(SchedulerStatusSummaryText.Text);
            return;
        }

        var (ok, msg) = await _store.Client.QueueScheduledAdEventNextAsync(row.Event.Id);
        SchedulerStatusSummaryText.Text = ok ? $"✔ {msg}" : $"⚠ {msg}";
        StatusMessageChanged?.Invoke(SchedulerStatusSummaryText.Text);
        if (ok)
        {
            await _store.RefreshQueueAsync();
            await _store.RefreshSchedulesAsync();
        }
    }

    private void NewFormatClock_Click(object sender, RoutedEventArgs e)
    {
        if (_store == null) return;
        var dlg = new FormatClockEditorDialog(_store, existing: null) { Owner = Window.GetWindow(this) };
        if (dlg.ShowDialog() == true && dlg.SavedClock != null)
        {
            SchedulerStatusSummaryText.Text = $"✔ Created Format Clock '{dlg.SavedClock.Name}' ({dlg.SavedClock.Slots.Count} slots).";
            StatusMessageChanged?.Invoke(SchedulerStatusSummaryText.Text);
        }
    }

    private void EditFormatClock_Click(object sender, RoutedEventArgs e)
    {
        if (_store == null) return;
        var current = FormatClockCombo.SelectedItem as FormatClockDto;
        var dlg = new FormatClockEditorDialog(_store, existing: current) { Owner = Window.GetWindow(this) };
        if (dlg.ShowDialog() == true && dlg.SavedClock != null)
        {
            SchedulerStatusSummaryText.Text = $"✔ Saved Format Clock '{dlg.SavedClock.Name}' ({dlg.SavedClock.Slots.Count} slots).";
            StatusMessageChanged?.Invoke(SchedulerStatusSummaryText.Text);
        }
    }

    private async void GenerateFormatClockAppend_Click(object sender, RoutedEventArgs e) =>
        await RunFormatClockGenerationAsync(replaceQueue: false);

    private async void GenerateFormatClockReplace_Click(object sender, RoutedEventArgs e) =>
        await RunFormatClockGenerationAsync(replaceQueue: true);

    private async Task RunFormatClockGenerationAsync(bool replaceQueue)
    {
        if (_store == null) return;
        var clock = FormatClockCombo.SelectedItem as FormatClockDto;
        if (clock == null)
        {
            await LoadFormatClocksAsync();
            clock = FormatClockCombo.SelectedItem as FormatClockDto;
            if (clock == null)
            {
                SchedulerStatusSummaryText.Text = "⚠ No Format Clock selected or available.";
                StatusMessageChanged?.Invoke(SchedulerStatusSummaryText.Text);
                return;
            }
        }

        if (replaceQueue)
        {
            var confirm = MessageBox.Show(
                $"Replace upcoming queued tracks with a fresh hour generated from Format Clock '{clock.Name}'?\n" +
                "Currently playing audio and RTMS-locked ads will remain protected.",
                "Confirm Replace Queue With Format Clock",
                MessageBoxButton.YesNo,
                MessageBoxImage.Question);
            if (confirm != MessageBoxResult.Yes) return;
        }

        var result = await _store.Client.GenerateFormatClockLogWithResultAsync(clock.Id, loadToQueue: true, replaceQueue: replaceQueue);
        if (!result.Ok || result.Data == null || !result.Data.Ok)
        {
            string msg = result.Data?.Message ?? result.Message;
            SchedulerStatusSummaryText.Text = $"⚠ Clock failed: {msg}";
            StatusMessageChanged?.Invoke(SchedulerStatusSummaryText.Text);
            return;
        }

        await _store.RefreshQueueAsync();
        UpdateSelectedClockSummary();
        SchedulerStatusSummaryText.Text = $"⚡ {result.Data.Message}";
        StatusMessageChanged?.Invoke(result.Data.Message);
        FormatClockAppliedToQueue?.Invoke();
    }

    public sealed record ScheduleOverviewRow(
        ScheduleDto Schedule,
        string Name,
        string ScheduleType,
        string TimesSummary,
        string DaysSummary,
        string WeeksSummary,
        int Priority,
        string ConflictSummary,
        string DateWindow,
        string Status);

    public sealed record ScheduleEventRow(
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
