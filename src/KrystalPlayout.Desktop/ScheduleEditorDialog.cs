using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using KrystalPlayout.Shared;

namespace KrystalPlayout.Desktop;

/// <summary>
/// Shared dark-mode operator modal dialog for creating and editing Schedules and Ad Campaigns.
/// Exposes DaysOfWeek, WeeksOfMonth, HourPoints, and Priority 1 conflict rules (CompetitorGroup, ExclusivePriorityOne),
/// and preserves form inputs when the backend returns HTTP 409 conflict / HTTP 400 validation errors.
/// </summary>
public sealed class ScheduleEditorDialog : Window
{
    private readonly StudioStateStore _store;
    private readonly ScheduleDto? _existing;
    private readonly string _defaultScheduleType;

    internal readonly TextBox _nameBox;
    internal readonly ComboBox _typeCombo;
    internal readonly TextBox _clientBox;
    internal readonly TextBox _productBox;
    internal readonly TextBox _contractBox;
    internal readonly ComboBox _mediaCombo;
    internal readonly TextBox _startDateBox;
    internal readonly TextBox _endDateBox;
    internal readonly TextBox _hourPointsBox;
    private static readonly string[] CanonicalDays = { "Mon", "Tue", "Wed", "Thu", "Fri", "Sat", "Sun" };
    internal readonly Dictionary<string, CheckBox> _dayChecks = new(StringComparer.OrdinalIgnoreCase);
    internal readonly Dictionary<string, CheckBox> _weekChecks = new(StringComparer.OrdinalIgnoreCase);
    internal readonly ComboBox _priorityCombo;
    internal readonly TextBox _competitorGroupBox;
    internal readonly CheckBox _strictExclusiveCheck;
    internal readonly ComboBox _interruptPolicyCombo;
    internal readonly TextBox _graceSecBox;
    internal readonly ComboBox _statusCombo;
    internal readonly TextBlock _validationBanner;
    private readonly Button _saveButton;

    public ScheduleDto? SavedSchedule { get; private set; }

    public ScheduleEditorDialog(
        StudioStateStore store,
        ScheduleDto? existing = null,
        string defaultScheduleType = "Programme",
        string? titleOverride = null)
    {
        _store = store ?? throw new ArgumentNullException(nameof(store));
        _existing = existing;
        _defaultScheduleType = defaultScheduleType;

        string stationDate = store.GetStationNow().ToString("yyyy-MM-dd");
        string nextMinute = store.GetStationNow().AddMinutes(2).ToString("HH:mm");

        Title = titleOverride ?? (existing == null ? "Create Broadcast Schedule" : $"Edit Schedule — {existing.Name}");
        Width = 610;
        SizeToContent = SizeToContent.Height;
        MaxHeight = 760;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        ResizeMode = ResizeMode.NoResize;
        Background = new SolidColorBrush(Color.FromRgb(14, 21, 32));
        Foreground = new SolidColorBrush(Color.FromRgb(226, 232, 240));

        var scroll = new ScrollViewer
        {
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            Padding = new Thickness(18)
        };
        var root = new StackPanel();
        scroll.Content = root;
        Content = scroll;

        root.Children.Add(new TextBlock
        {
            Text = existing == null
                ? $"NEW SCHEDULE / CAMPAIGN (Station TZ: {store.StationTimeZoneId})"
                : $"EDIT SCHEDULE / CAMPAIGN (ID: {existing.Id} • TZ: {store.StationTimeZoneId})",
            FontWeight = FontWeights.Bold,
            FontSize = 13,
            Foreground = new SolidColorBrush(Color.FromRgb(100, 181, 246)),
            Margin = new Thickness(0, 0, 0, 10)
        });

        _nameBox = AddLabeledTextBox(root, "Schedule / Campaign Name *", existing?.Name ?? string.Empty);

        var row1 = new Grid { Margin = new Thickness(0, 0, 0, 8) };
        row1.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        row1.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(10) });
        row1.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

        _typeCombo = CreateCombo(new[] { "Commercial", "Programme", "Jingle", "Playlist" },
            existing?.ScheduleType ?? _defaultScheduleType);
        AddGridCell(row1, 0, "Schedule Type", _typeCombo);

        _statusCombo = CreateCombo(new[] { "active", "paused", "archived" }, existing?.Status ?? "active");
        AddGridCell(row1, 2, "Status", _statusCombo);
        root.Children.Add(row1);

        var row2 = new Grid { Margin = new Thickness(0, 0, 0, 8) };
        row2.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        row2.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(10) });
        row2.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        row2.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(10) });
        row2.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

        _clientBox = CreateTextBox(existing?.ClientName ?? "Station Editorial");
        AddGridCell(row2, 0, "Client / Programme Lead", _clientBox);
        _productBox = CreateTextBox(existing?.ProductName ?? string.Empty);
        AddGridCell(row2, 2, "Product / Sponsor", _productBox);
        _contractBox = CreateTextBox(existing?.ContractNumber ?? string.Empty);
        AddGridCell(row2, 4, "Contract #", _contractBox);
        root.Children.Add(row2);

        _mediaCombo = new ComboBox
        {
            Margin = new Thickness(0, 2, 0, 8),
            Padding = new Thickness(8, 5, 8, 5),
            DisplayMemberPath = "DisplayLabel",
            Background = new SolidColorBrush(Color.FromRgb(8, 12, 18)),
            Foreground = Brushes.White
        };
        var mediaChoices = new List<MediaChoice> { new(null, "(None / Use Hour Clock or Linked Spot)") };
        mediaChoices.AddRange(_store.MediaLibrary.Select(m =>
            new MediaChoice(m.Id, $"[{m.MediaNumber}] {m.Title} ({m.CategoryName})")));
        _mediaCombo.ItemsSource = mediaChoices;
        _mediaCombo.SelectedIndex = Math.Max(0, mediaChoices.FindIndex(c => c.Id == existing?.MediaId));
        root.Children.Add(CreateFieldLabel("Linked Audio Asset (Optional)"));
        root.Children.Add(_mediaCombo);

        var dateRow = new Grid { Margin = new Thickness(0, 0, 0, 8) };
        dateRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        dateRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(10) });
        dateRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        dateRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(10) });
        dateRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1.4, GridUnitType.Star) });

        _startDateBox = CreateTextBox(existing?.StartDate ?? stationDate);
        AddGridCell(dateRow, 0, "Start Date (YYYY-MM-DD)", _startDateBox);
        _endDateBox = CreateTextBox(existing?.EndDate ?? DateTime.ParseExact(stationDate, "yyyy-MM-dd", null).AddDays(30).ToString("yyyy-MM-dd"));
        AddGridCell(dateRow, 2, "End Date (YYYY-MM-DD)", _endDateBox);
        _hourPointsBox = CreateTextBox(existing?.HourPoints is { Count: > 0 } hp ? string.Join(", ", hp) : nextMinute);
        AddGridCell(dateRow, 4, "Station Local Times (comma HH:mm)", _hourPointsBox);
        root.Children.Add(dateRow);

        root.Children.Add(CreateFieldLabel("Days of Week (Station Local)"));
        var daysPanel = new WrapPanel { Margin = new Thickness(0, 2, 0, 8) };
        var selectedDays = existing?.DaysOfWeek is { Count: > 0 }
            ? existing.DaysOfWeek.Select(d => d.Length >= 3 ? d[..3] : d).ToHashSet(StringComparer.OrdinalIgnoreCase)
            : CanonicalDays.ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreach (string day in CanonicalDays)
        {
            var cb = new CheckBox
            {
                Content = day,
                IsChecked = selectedDays.Contains(day),
                Foreground = new SolidColorBrush(Color.FromRgb(226, 232, 240)),
                Margin = new Thickness(0, 0, 12, 4)
            };
            _dayChecks[day] = cb;
            daysPanel.Children.Add(cb);
        }
        root.Children.Add(daysPanel);

        root.Children.Add(CreateFieldLabel("Weeks of Month (Uncheck all = Every Week)"));
        var weeksPanel = new WrapPanel { Margin = new Thickness(0, 2, 0, 8) };
        var selectedWeeks = existing?.WeeksOfMonth?.ToHashSet(StringComparer.OrdinalIgnoreCase)
            ?? new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var wk in new[] { "1st", "2nd", "3rd", "4th", "5th", "Last" })
        {
            var cb = new CheckBox
            {
                Content = wk,
                IsChecked = selectedWeeks.Contains(wk),
                Foreground = new SolidColorBrush(Color.FromRgb(226, 232, 240)),
                Margin = new Thickness(0, 0, 12, 4)
            };
            _weekChecks[wk] = cb;
            weeksPanel.Children.Add(cb);
        }
        root.Children.Add(weeksPanel);

        var conflictBox = new Border
        {
            Background = new SolidColorBrush(Color.FromRgb(18, 28, 42)),
            BorderBrush = new SolidColorBrush(Color.FromRgb(36, 49, 69)),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(5),
            Padding = new Thickness(10),
            Margin = new Thickness(0, 2, 0, 8)
        };
        var conflictStack = new StackPanel();
        conflictBox.Child = conflictStack;
        conflictStack.Children.Add(new TextBlock
        {
            Text = "PRIORITY & COMPETITOR CONFLICT RULES",
            FontWeight = FontWeights.Bold,
            FontSize = 11,
            Foreground = new SolidColorBrush(Color.FromRgb(251, 191, 36)),
            Margin = new Thickness(0, 0, 0, 6)
        });

        var prioGrid = new Grid();
        prioGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(0.7, GridUnitType.Star) });
        prioGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(10) });
        prioGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1.3, GridUnitType.Star) });
        prioGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(10) });
        prioGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1.1, GridUnitType.Star) });
        prioGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(10) });
        prioGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(0.7, GridUnitType.Star) });

        _priorityCombo = CreateCombo(new[] { "1", "2", "3", "4", "5" }, (existing?.Priority ?? (defaultScheduleType == "Commercial" ? 1 : 5)).ToString());
        AddGridCell(prioGrid, 0, "Priority (1=Pod Leader)", _priorityCombo);
        _competitorGroupBox = CreateTextBox(existing?.CompetitorGroup ?? string.Empty);
        AddGridCell(prioGrid, 2, "Competitor Group", _competitorGroupBox);
        _interruptPolicyCombo = CreateCombo(Enum.GetNames<ScheduleInterruptPolicy>(), (existing?.InterruptPolicy ?? ScheduleInterruptPolicy.WaitForCurrentTrack).ToString());
        AddGridCell(prioGrid, 4, "Interrupt Policy", _interruptPolicyCombo);
        _graceSecBox = CreateTextBox((existing?.GracePeriodSec ?? 900).ToString());
        AddGridCell(prioGrid, 6, "Grace (s)", _graceSecBox);
        conflictStack.Children.Add(prioGrid);

        _strictExclusiveCheck = new CheckBox
        {
            Content = "Strict Exclusive Priority 1 (block ALL overlapping Priority 1 spots, even non-competing categories)",
            IsChecked = existing?.ExclusivePriorityOne ?? false,
            Foreground = new SolidColorBrush(Color.FromRgb(226, 232, 240)),
            Margin = new Thickness(0, 6, 0, 0)
        };
        conflictStack.Children.Add(_strictExclusiveCheck);
        root.Children.Add(conflictBox);

        _validationBanner = new TextBlock
        {
            Text = string.Empty,
            TextWrapping = TextWrapping.Wrap,
            Foreground = new SolidColorBrush(Color.FromRgb(248, 113, 113)),
            FontWeight = FontWeights.SemiBold,
            Margin = new Thickness(0, 0, 0, 8),
            Visibility = Visibility.Collapsed
        };
        root.Children.Add(_validationBanner);

        var actions = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            HorizontalAlignment = HorizontalAlignment.Right
        };
        var cancelBtn = new Button
        {
            Content = "Cancel",
            Width = 90,
            Height = 32,
            Margin = new Thickness(0, 0, 8, 0),
            Background = new SolidColorBrush(Color.FromRgb(36, 49, 69)),
            Foreground = Brushes.White
        };
        cancelBtn.Click += (_, _) => { DialogResult = false; Close(); };

        _saveButton = new Button
        {
            Content = existing == null ? "Save Schedule" : "Update Schedule",
            Width = 135,
            Height = 32,
            Background = new SolidColorBrush(Color.FromRgb(22, 163, 74)),
            Foreground = Brushes.White,
            FontWeight = FontWeights.Bold
        };
        _saveButton.Click += SaveButton_Click;
        actions.Children.Add(cancelBtn);
        actions.Children.Add(_saveButton);
        root.Children.Add(actions);
    }

    private async void SaveButton_Click(object sender, RoutedEventArgs e) =>
        await TrySaveAsync();

    internal async Task<bool> TrySaveAsync()
    {
        _validationBanner.Visibility = Visibility.Collapsed;

        string name = _nameBox.Text.Trim();
        if (string.IsNullOrWhiteSpace(name))
        {
            ShowError("Schedule / Campaign Name is required.");
            return false;
        }

        var hourPoints = _hourPointsBox.Text
            .Split(new[] { ',', ';', '\n', '\r' }, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Where(h => !string.IsNullOrWhiteSpace(h))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();

        if (hourPoints.Count == 0)
        {
            ShowError("Specify at least one valid HH:mm Hour Point in Station Local time.");
            return false;
        }

        var days = _dayChecks.Where(kv => kv.Value.IsChecked == true).Select(kv => kv.Key).ToList();
        if (days.Count == 0)
        {
            ShowError("Select at least one Day of Week.");
            return false;
        }

        var weeks = _weekChecks.Where(kv => kv.Value.IsChecked == true).Select(kv => kv.Key).ToList();
        int priority = int.TryParse(_priorityCombo.SelectedItem?.ToString(), out int p) ? Math.Clamp(p, 1, 5) : 2;
        int grace = int.TryParse(_graceSecBox.Text.Trim(), out int g) ? Math.Clamp(g, 5, 3600) : 900;
        var selectedMedia = _mediaCombo.SelectedItem as MediaChoice;
        var interruptPolicy = Enum.TryParse<ScheduleInterruptPolicy>(_interruptPolicyCombo.SelectedItem?.ToString(), out var pol)
            ? pol
            : ScheduleInterruptPolicy.WaitForCurrentTrack;

        var dto = new ScheduleDto
        {
            Id = _existing?.Id ?? Guid.NewGuid().ToString("N"),
            RtmsScheduleId = _existing?.RtmsScheduleId,
            Name = name,
            ScheduleType = _typeCombo.SelectedItem?.ToString() ?? "Commercial",
            ClientName = _clientBox.Text.Trim(),
            ProductName = _productBox.Text.Trim(),
            ContractNumber = _contractBox.Text.Trim(),
            MediaId = selectedMedia?.Id ?? _existing?.MediaId,
            PlaylistId = _existing?.PlaylistId,
            StartDate = _startDateBox.Text.Trim(),
            EndDate = _endDateBox.Text.Trim(),
            DaysOfWeek = days,
            WeeksOfMonth = weeks,
            HourPoints = hourPoints,
            CompetitorGroup = string.IsNullOrWhiteSpace(_competitorGroupBox.Text) ? null : _competitorGroupBox.Text.Trim(),
            ClientCategoryId = _existing?.ClientCategoryId,
            ClientCategoryName = _existing?.ClientCategoryName,
            ExclusivePriorityOne = _strictExclusiveCheck.IsChecked == true,
            Priority = priority,
            GracePeriodSec = grace,
            InterruptPolicy = interruptPolicy,
            Status = _statusCombo.SelectedItem?.ToString() ?? "active"
        };

        _saveButton.IsEnabled = false;
        try
        {
            var (ok, message) = await _store.Client.SaveValidatedScheduleAsync(dto);
            if (!ok)
            {
                ShowError(message);
                return false;
            }

            SavedSchedule = dto;
            await _store.RefreshSchedulesAsync();
            if (System.Windows.Interop.ComponentDispatcher.IsThreadModal)
            {
                try { DialogResult = true; } catch (InvalidOperationException) { }
            }
            Close();
            return true;
        }
        finally
        {
            _saveButton.IsEnabled = true;
        }
    }

    private void ShowError(string message)
    {
        _validationBanner.Text = $"⚠ {message}";
        _validationBanner.Visibility = Visibility.Visible;
    }

    private static TextBlock CreateFieldLabel(string text) => new()
    {
        Text = text,
        FontSize = 11,
        FontWeight = FontWeights.SemiBold,
        Foreground = new SolidColorBrush(Color.FromRgb(148, 163, 184)),
        Margin = new Thickness(0, 0, 0, 2)
    };

    private static TextBox CreateTextBox(string initial) => new()
    {
        Text = initial,
        Background = new SolidColorBrush(Color.FromRgb(8, 12, 18)),
        Foreground = Brushes.White,
        BorderBrush = new SolidColorBrush(Color.FromRgb(36, 49, 69)),
        Padding = new Thickness(8, 5, 8, 5)
    };

    private static TextBox AddLabeledTextBox(StackPanel parent, string label, string initial)
    {
        parent.Children.Add(CreateFieldLabel(label));
        var box = CreateTextBox(initial);
        box.Margin = new Thickness(0, 0, 0, 8);
        parent.Children.Add(box);
        return box;
    }

    private static ComboBox CreateCombo(IEnumerable<string> items, string selected)
    {
        var combo = new ComboBox
        {
            ItemsSource = items.ToList(),
            SelectedItem = selected,
            Background = new SolidColorBrush(Color.FromRgb(8, 12, 18)),
            Foreground = Brushes.White,
            Padding = new Thickness(8, 4, 8, 4)
        };
        if (combo.SelectedIndex < 0 && combo.Items.Count > 0) combo.SelectedIndex = 0;
        return combo;
    }

    private static void AddGridCell(Grid grid, int col, string label, FrameworkElement control)
    {
        var stack = new StackPanel();
        stack.Children.Add(CreateFieldLabel(label));
        stack.Children.Add(control);
        Grid.SetColumn(stack, col);
        grid.Children.Add(stack);
    }

    private sealed record MediaChoice(string? Id, string DisplayLabel);
}
