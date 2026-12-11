using System.Windows;
using System.Windows.Controls;
using KrystalPlayout.Shared;

namespace KrystalPlayout.Desktop.Controls;

public partial class BroadcastSchedulerWidget : UserControl
{
    private StudioStateStore? _store;

    public event Action<string>? StatusMessageChanged;
    public event Action? FormatClockAppliedToQueue;

    public BroadcastSchedulerWidget()
    {
        InitializeComponent();
    }

    public void AttachStateStore(StudioStateStore store)
    {
        if (_store != null)
            _store.SchedulesChanged -= OnStoreSchedulesChanged;

        _store = store;
        _store.SchedulesChanged += OnStoreSchedulesChanged;
        ApplySchedules(_store.ScheduleEvents);
    }

    private void OnStoreSchedulesChanged(IReadOnlyList<ScheduleDto> _, IReadOnlyList<ScheduleEventDto> events) =>
        Dispatcher.BeginInvoke(() => ApplySchedules(events));

    private void ApplySchedules(IReadOnlyList<ScheduleEventDto> events)
    {
        ScheduleEventsDataGrid.ItemsSource = events;
    }

    public async Task LoadFormatClocksAsync()
    {
        if (_store == null) return;
        try
        {
            var clocks = await _store.Client.GetFormatClocksAsync();
            FormatClockCombo.ItemsSource = clocks;
            if (clocks.Count > 0 && FormatClockCombo.SelectedIndex < 0)
            {
                FormatClockCombo.SelectedIndex = 0;
                FormatClockSummaryText.Text = $"{clocks[0].Slots.Count} slots • Artist Sep: {clocks[0].ArtistSeparationMinutes}m • Title Sep: {clocks[0].TitleSeparationMinutes}m";
            }
        }
        catch { }
    }

    private async void CreateQuickSchedule_Click(object sender, RoutedEventArgs e)
    {
        if (_store == null) return;
        var mediaList = await _store.Client.GetMediaAsync();
        var commercial = mediaList.FirstOrDefault(m => m.CategoryName == "Advertisements") ?? mediaList.FirstOrDefault();
        if (commercial == null)
        {
            StatusMessageChanged?.Invoke("⚠ No media assets available to schedule.");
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
            Priority = 1,
            GracePeriodSec = 900,
            InterruptPolicy = ScheduleInterruptPolicy.WaitForCurrentTrack,
            Status = "active"
        };

        var (ok, msg) = await _store.Client.SaveValidatedScheduleAsync(schedule);
        if (!ok)
        {
            SchedulerStatusSummaryText.Text = $"⚠ Schedule rejected: {msg}";
            StatusMessageChanged?.Invoke(SchedulerStatusSummaryText.Text);
            return;
        }
        await _store.RefreshSchedulesAsync();
        SchedulerStatusSummaryText.Text = $"✔ Created scheduled event at {nextMinute} for '{commercial.Title}'";
        StatusMessageChanged?.Invoke(SchedulerStatusSummaryText.Text);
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
            if (clock == null) return;
        }

        var result = await _store.Client.GenerateFormatClockLogAsync(clock.Id, loadToQueue: true, replaceQueue: replaceQueue);
        if (result == null || !result.Ok)
        {
            SchedulerStatusSummaryText.Text = $"⚠ {result?.Message ?? "Failed to generate hour log."}";
            return;
        }

        SchedulerStatusSummaryText.Text = $"✔ {result.Message}";
        StatusMessageChanged?.Invoke($"✔ {result.Message}");
        await _store.RefreshQueueAsync();
        FormatClockAppliedToQueue?.Invoke();
    }
}
