using System.Windows;
using System.Windows.Controls;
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
        }

        _store = store;
        _store.SchedulesChanged += OnStoreSchedulesChanged;
        _store.TelemetryChanged += OnStoreTelemetryChanged;
        ApplySchedules(_store.Schedules, _store.ScheduleEvents);
    }

    private void OnStoreSchedulesChanged(IReadOnlyList<ScheduleDto> schedules, IReadOnlyList<ScheduleEventDto> events) =>
        Dispatcher.BeginInvoke(() => ApplySchedules(schedules, events));

    private void OnStoreTelemetryChanged(PlaybackTelemetryDto t) =>
        Dispatcher.BeginInvoke(() =>
            RtmsDedicatedStatusText.Text = $"{t.RtmsSyncStatus} • Pending Outbox: {t.PendingRtmsSyncCount}");

    private void ApplySchedules(IReadOnlyList<ScheduleDto> schedules, IReadOnlyList<ScheduleEventDto> events)
    {
        SchedulesDataGrid.ItemsSource = schedules;
        RtmsTodayAdEventsGrid.ItemsSource = events;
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

    private async void CreateAdCampaignDialog_Click(object sender, RoutedEventArgs e)
    {
        if (_store == null) return;
        var allMedia = await _store.Client.GetMediaAsync();
        var win = new Window
        {
            Title = "Schedule Commercial Ad Campaign (RTMS Priority-1 Protected)",
            Width = 480,
            Height = 460,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            Owner = Window.GetWindow(this),
            ResizeMode = ResizeMode.NoResize,
            Background = new SolidColorBrush(Color.FromRgb(15, 23, 42)),
            Foreground = Brushes.White
        };

        var sp = new StackPanel { Margin = new Thickness(16) };
        sp.Children.Add(new TextBlock { Text = "Campaign / Product Title:", Foreground = Brushes.LightGray, Margin = new Thickness(0, 0, 0, 2) });
        var nameBox = new TextBox { Text = "Morning Drive Sponsor Spot", Background = new SolidColorBrush(Color.FromRgb(8, 12, 18)), Foreground = Brushes.White, Padding = new Thickness(8, 5, 8, 5), Margin = new Thickness(0, 0, 0, 8) };
        sp.Children.Add(nameBox);

        sp.Children.Add(new TextBlock { Text = "Client Name:", Foreground = Brushes.LightGray, Margin = new Thickness(0, 0, 0, 2) });
        var clientBox = new TextBox { Text = "MTN / Local Advertiser", Background = new SolidColorBrush(Color.FromRgb(8, 12, 18)), Foreground = Brushes.White, Padding = new Thickness(8, 5, 8, 5), Margin = new Thickness(0, 0, 0, 8) };
        sp.Children.Add(clientBox);

        sp.Children.Add(new TextBlock { Text = "Contract Number:", Foreground = Brushes.LightGray, Margin = new Thickness(0, 0, 0, 2) });
        var contractBox = new TextBox { Text = $"CNT-{DateTime.Now:yyyyMMdd}", Background = new SolidColorBrush(Color.FromRgb(8, 12, 18)), Foreground = Brushes.White, Padding = new Thickness(8, 5, 8, 5), Margin = new Thickness(0, 0, 0, 8) };
        sp.Children.Add(contractBox);

        sp.Children.Add(new TextBlock { Text = "Commercial Audio Spot:", Foreground = Brushes.LightGray, Margin = new Thickness(0, 0, 0, 2) });
        var mediaCombo = new ComboBox { ItemsSource = allMedia, DisplayMemberPath = "Title", SelectedIndex = Math.Max(0, allMedia.FindIndex(m => m.CategoryId == 2)), Margin = new Thickness(0, 0, 0, 8) };
        if (mediaCombo.SelectedIndex < 0 && allMedia.Count > 0) mediaCombo.SelectedIndex = 0;
        sp.Children.Add(mediaCombo);

        var row = new Grid { Margin = new Thickness(0, 0, 0, 8) };
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(10) });
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(10) });
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(70) });
        var startBox = new TextBox { Text = DateTime.Now.ToString("yyyy-MM-dd"), Background = new SolidColorBrush(Color.FromRgb(8, 12, 18)), Foreground = Brushes.White, Padding = new Thickness(6, 5, 6, 5) };
        var endBox = new TextBox { Text = DateTime.Now.AddDays(30).ToString("yyyy-MM-dd"), Background = new SolidColorBrush(Color.FromRgb(8, 12, 18)), Foreground = Brushes.White, Padding = new Thickness(6, 5, 6, 5) };
        var prioBox = new TextBox { Text = "1", Background = new SolidColorBrush(Color.FromRgb(8, 12, 18)), Foreground = Brushes.White, Padding = new Thickness(6, 5, 6, 5) };
        Grid.SetColumn(startBox, 0); Grid.SetColumn(endBox, 2); Grid.SetColumn(prioBox, 4);
        row.Children.Add(startBox); row.Children.Add(endBox); row.Children.Add(prioBox);
        sp.Children.Add(new TextBlock { Text = "Start Date  |  End Date  |  Priority (1 = Pod Leader):", Foreground = Brushes.LightGray, Margin = new Thickness(0, 0, 0, 2) });
        sp.Children.Add(row);

        sp.Children.Add(new TextBlock { Text = "Hour Slots (comma-separated HH:mm):", Foreground = Brushes.LightGray, Margin = new Thickness(0, 0, 0, 2) });
        var hoursBox = new TextBox { Text = $"{DateTime.Now.AddMinutes(5):HH:mm},{DateTime.Now.AddHours(1):HH}:00", Background = new SolidColorBrush(Color.FromRgb(8, 12, 18)), Foreground = Brushes.White, Padding = new Thickness(8, 5, 8, 5), Margin = new Thickness(0, 0, 0, 10) };
        sp.Children.Add(hoursBox);

        var errText = new TextBlock { Text = "", Foreground = new SolidColorBrush(Color.FromRgb(248, 113, 113)), FontSize = 11, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 0, 0, 6) };
        sp.Children.Add(errText);

        var btns = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right };
        var saveBtn = new Button { Content = "✔ Save Ad Campaign", Background = new SolidColorBrush(Color.FromRgb(217, 119, 6)), Foreground = Brushes.White, Padding = new Thickness(14, 6, 14, 6), Margin = new Thickness(0, 0, 8, 0) };
        var cancelBtn = new Button { Content = "Cancel", Background = new SolidColorBrush(Color.FromRgb(30, 41, 59)), Foreground = Brushes.White, Padding = new Thickness(12, 6, 12, 6), IsCancel = true };
        saveBtn.Click += async (_, _) =>
        {
            if (mediaCombo.SelectedItem is not MediaItemDto spot)
            {
                errText.Text = "Select an audio file for the commercial spot.";
                return;
            }
            var hours = hoursBox.Text.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).ToList();
            int.TryParse(prioBox.Text, out int prio);
            if (prio <= 0) prio = 5;

            var sch = new ScheduleDto
            {
                Id = $"SCH-AD-{Guid.NewGuid().ToString("N")[..6].ToUpperInvariant()}",
                Name = nameBox.Text.Trim(),
                ScheduleType = "Commercial",
                ClientName = clientBox.Text.Trim(),
                ProductName = nameBox.Text.Trim(),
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
            var (ok, msg) = await _store.Client.SaveValidatedScheduleAsync(sch);
            if (!ok)
            {
                errText.Text = msg;
                return;
            }
            RtmsDedicatedStatusText.Text = $"✔ {msg}";
            StatusMessageChanged?.Invoke($"✔ {msg}");
            await _store.RefreshSchedulesAsync();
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
        if (_store == null || SchedulesDataGrid.SelectedItem is not ScheduleDto sch) return;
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
        if (_store == null || RtmsTodayAdEventsGrid.SelectedItem is not ScheduleEventDto ev) return;
        var (ok, msg) = await _store.Client.QueueScheduledAdEventNextAsync(ev.Id);
        RtmsDedicatedStatusText.Text = ok ? $"✔ {msg}" : $"⚠ {msg}";
        StatusMessageChanged?.Invoke(RtmsDedicatedStatusText.Text);
        if (ok)
        {
            await _store.RefreshQueueAsync();
            await _store.RefreshSchedulesAsync();
        }
    }
}
