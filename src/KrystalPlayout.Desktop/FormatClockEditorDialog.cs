using System.Collections.ObjectModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using KrystalPlayout.Shared;

namespace KrystalPlayout.Desktop;

/// <summary>
/// Clean dark-mode modal dialog for inspecting, creating, and editing Format Clocks and their ordered slots.
/// Preserves existing FormatClockGenerator engine behavior while exposing hour/segment/separation structure.
/// </summary>
public sealed class FormatClockEditorDialog : Window
{
    private readonly StudioStateStore _store;
    private readonly FormatClockDto? _existing;
    internal readonly TextBox _nameBox;
    internal readonly TextBox _descBox;
    internal readonly TextBox _durationBox;
    internal readonly TextBox _artistSepBox;
    internal readonly TextBox _titleSepBox;
    internal readonly ListBox _slotsListBox;
    internal readonly ComboBox _slotCategoryCombo;
    internal readonly ComboBox _slotTypeCombo;
    internal readonly TextBox _slotCrossfadeBox;
    internal readonly TextBlock _validationText;
    internal readonly ObservableCollection<FormatClockSlotDto> _slots = new();

    public FormatClockDto? SavedClock { get; private set; }

    public FormatClockEditorDialog(StudioStateStore store, FormatClockDto? existing = null)
    {
        _store = store ?? throw new ArgumentNullException(nameof(store));
        _existing = existing;

        Title = existing == null ? "Create Format Clock" : $"Edit Format Clock — {existing.Name}";
        Width = 600;
        SizeToContent = SizeToContent.Height;
        MaxHeight = 760;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        ResizeMode = ResizeMode.NoResize;
        Background = new SolidColorBrush(Color.FromRgb(14, 21, 32));
        Foreground = new SolidColorBrush(Color.FromRgb(226, 232, 240));

        var root = new StackPanel { Margin = new Thickness(18) };
        Content = root;

        root.Children.Add(new TextBlock
        {
            Text = existing == null ? "NEW FORMAT CLOCK TEMPLATE" : $"EDIT FORMAT CLOCK (ID: {existing.Id})",
            FontWeight = FontWeights.Bold,
            FontSize = 13,
            Foreground = new SolidColorBrush(Color.FromRgb(251, 191, 36)),
            Margin = new Thickness(0, 0, 0, 10)
        });

        _nameBox = AddTextField(root, "Format Clock Name *", existing?.Name ?? "New Broadcast Hour Clock");
        _descBox = AddTextField(root, "Description / Daypart Notes", existing?.Description ?? string.Empty);

        var numGrid = new Grid { Margin = new Thickness(0, 0, 0, 10) };
        numGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        numGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(10) });
        numGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        numGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(10) });
        numGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

        _durationBox = CreateBox((existing?.TargetDurationMinutes ?? 60).ToString());
        _artistSepBox = CreateBox((existing?.ArtistSeparationMinutes ?? 60).ToString());
        _titleSepBox = CreateBox((existing?.TitleSeparationMinutes ?? 120).ToString());
        AddGridField(numGrid, 0, "Target Hour (min)", _durationBox);
        AddGridField(numGrid, 2, "Artist Sep (min)", _artistSepBox);
        AddGridField(numGrid, 4, "Title Sep (min)", _titleSepBox);
        root.Children.Add(numGrid);

        root.Children.Add(new TextBlock
        {
            Text = "CLOCK WHEEL SLOTS (ORDERED SEGMENT SEQUENCE)",
            FontSize = 11,
            FontWeight = FontWeights.Bold,
            Foreground = new SolidColorBrush(Color.FromRgb(100, 181, 246)),
            Margin = new Thickness(0, 2, 0, 4)
        });

        if (existing?.Slots is { Count: > 0 })
        {
            foreach (var s in existing.Slots.OrderBy(s => s.SlotOrder))
                _slots.Add(s);
        }
        else
        {
            _slots.Add(new FormatClockSlotDto { SlotOrder = 1, CategoryId = (int)MediaCategoryType.Music, CategoryName = "Music", SlotType = "Category", CrossfadeMs = 1500 });
            _slots.Add(new FormatClockSlotDto { SlotOrder = 2, CategoryId = (int)MediaCategoryType.Jingles, CategoryName = "Jingles", SlotType = "Category", CrossfadeMs = 500 });
        }

        _slotsListBox = new ListBox
        {
            Height = 175,
            Background = new SolidColorBrush(Color.FromRgb(8, 12, 18)),
            Foreground = Brushes.White,
            BorderBrush = new SolidColorBrush(Color.FromRgb(36, 49, 69)),
            ItemsSource = _slots,
            Margin = new Thickness(0, 0, 0, 8)
        };
        _slotsListBox.ItemTemplate = CreateSlotTemplate();
        root.Children.Add(_slotsListBox);

        var slotAddBar = new Grid { Margin = new Thickness(0, 0, 0, 10) };
        slotAddBar.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1.2, GridUnitType.Star) });
        slotAddBar.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(8) });
        slotAddBar.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        slotAddBar.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(8) });
        slotAddBar.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(70) });
        slotAddBar.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(8) });
        slotAddBar.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        slotAddBar.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(6) });
        slotAddBar.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        slotAddBar.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(6) });
        slotAddBar.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        slotAddBar.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(6) });
        slotAddBar.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        _slotCategoryCombo = new ComboBox
        {
            Background = new SolidColorBrush(Color.FromRgb(8, 12, 18)),
            Foreground = Brushes.White,
            DisplayMemberPath = "Name",
            ItemsSource = Enum.GetValues<MediaCategoryType>().Select(c => new CategoryChoice((int)c, c.ToString())).ToList()
        };
        _slotCategoryCombo.SelectedIndex = 0;

        _slotTypeCombo = new ComboBox
        {
            Background = new SolidColorBrush(Color.FromRgb(8, 12, 18)),
            Foreground = Brushes.White,
            ItemsSource = new[] { "Category", "VoiceTrack" },
            SelectedIndex = 0
        };

        _slotCrossfadeBox = CreateBox("1500");

        var addSlotBtn = new Button
        {
            Content = "+ Add",
            Padding = new Thickness(9, 4, 9, 4),
            Background = new SolidColorBrush(Color.FromRgb(30, 95, 168)),
            Foreground = Brushes.White
        };
        addSlotBtn.Click += (_, _) => AddSlot();

        var moveUpBtn = new Button
        {
            Content = "▲",
            Padding = new Thickness(7, 4, 7, 4),
            Background = new SolidColorBrush(Color.FromRgb(36, 49, 69)),
            Foreground = Brushes.White,
            ToolTip = "Move selected slot up"
        };
        moveUpBtn.Click += (_, _) => MoveSelectedSlot(-1);

        var moveDownBtn = new Button
        {
            Content = "▼",
            Padding = new Thickness(7, 4, 7, 4),
            Background = new SolidColorBrush(Color.FromRgb(36, 49, 69)),
            Foreground = Brushes.White,
            ToolTip = "Move selected slot down"
        };
        moveDownBtn.Click += (_, _) => MoveSelectedSlot(1);

        var removeSlotBtn = new Button
        {
            Content = "Remove",
            Padding = new Thickness(9, 4, 9, 4),
            Background = new SolidColorBrush(Color.FromRgb(127, 29, 29)),
            Foreground = new SolidColorBrush(Color.FromRgb(254, 202, 202))
        };
        removeSlotBtn.Click += (_, _) => RemoveSelectedSlot();

        Grid.SetColumn(_slotCategoryCombo, 0);
        Grid.SetColumn(_slotTypeCombo, 2);
        Grid.SetColumn(_slotCrossfadeBox, 4);
        Grid.SetColumn(addSlotBtn, 6);
        Grid.SetColumn(moveUpBtn, 8);
        Grid.SetColumn(moveDownBtn, 10);
        Grid.SetColumn(removeSlotBtn, 12);
        slotAddBar.Children.Add(_slotCategoryCombo);
        slotAddBar.Children.Add(_slotTypeCombo);
        slotAddBar.Children.Add(_slotCrossfadeBox);
        slotAddBar.Children.Add(addSlotBtn);
        slotAddBar.Children.Add(moveUpBtn);
        slotAddBar.Children.Add(moveDownBtn);
        slotAddBar.Children.Add(removeSlotBtn);
        root.Children.Add(slotAddBar);

        _validationText = new TextBlock
        {
            Foreground = new SolidColorBrush(Color.FromRgb(248, 113, 113)),
            TextWrapping = TextWrapping.Wrap,
            Margin = new Thickness(0, 0, 0, 8),
            Visibility = Visibility.Collapsed
        };
        root.Children.Add(_validationText);

        var footer = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right };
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

        var saveBtn = new Button
        {
            Content = existing == null ? "Create Clock" : "Save Clock",
            Width = 125,
            Height = 32,
            Background = new SolidColorBrush(Color.FromRgb(22, 163, 74)),
            Foreground = Brushes.White,
            FontWeight = FontWeights.Bold
        };
        saveBtn.Click += SaveClock_Click;
        footer.Children.Add(cancelBtn);
        footer.Children.Add(saveBtn);
        root.Children.Add(footer);
    }

    internal void AddSlot()
    {
        var cat = _slotCategoryCombo.SelectedItem as CategoryChoice ?? new CategoryChoice((int)MediaCategoryType.Music, "Music");
        string type = _slotTypeCombo.SelectedItem?.ToString() ?? "Category";
        int xfade = int.TryParse(_slotCrossfadeBox.Text.Trim(), out int x) ? Math.Clamp(x, 0, 10000) : 1500;
        _slots.Add(new FormatClockSlotDto
        {
            ClockId = _existing?.Id ?? string.Empty,
            SlotOrder = _slots.Count + 1,
            CategoryId = cat.Id,
            CategoryName = type == "VoiceTrack" ? "Voice Tracks" : cat.Name,
            SlotType = type,
            CrossfadeMs = xfade
        });
    }

    internal void MoveSelectedSlot(int delta)
    {
        int idx = _slotsListBox.SelectedIndex;
        if (idx < 0 || _slots.Count < 2) return;
        int targetIdx = idx + delta;
        if (targetIdx < 0 || targetIdx >= _slots.Count) return;

        var item = _slots[idx];
        _slots.RemoveAt(idx);
        _slots.Insert(targetIdx, item);
        RenumberSlots();
        _slotsListBox.SelectedIndex = targetIdx;
    }

    internal void RemoveSelectedSlot()
    {
        if (_slotsListBox.SelectedItem is not FormatClockSlotDto slot) return;
        _slots.Remove(slot);
        RenumberSlots();
    }

    private void RenumberSlots()
    {
        for (int i = 0; i < _slots.Count; i++)
            _slots[i] = _slots[i] with { SlotOrder = i + 1 };
    }

    private async void SaveClock_Click(object sender, RoutedEventArgs e) =>
        await TrySaveAsync();

    internal async Task<bool> TrySaveAsync()
    {
        string name = _nameBox.Text.Trim();
        if (string.IsNullOrWhiteSpace(name))
        {
            _validationText.Text = "⚠ Clock name is required.";
            _validationText.Visibility = Visibility.Visible;
            return false;
        }
        if (_slots.Count == 0)
        {
            _validationText.Text = "⚠ Add at least one slot segment.";
            _validationText.Visibility = Visibility.Visible;
            return false;
        }

        int targetMin = int.TryParse(_durationBox.Text.Trim(), out int d) ? Math.Clamp(d, 5, 240) : 60;
        int artSep = int.TryParse(_artistSepBox.Text.Trim(), out int a) ? Math.Clamp(a, 0, 720) : 60;
        int titSep = int.TryParse(_titleSepBox.Text.Trim(), out int t) ? Math.Clamp(t, 0, 1440) : 120;

        string id = _existing?.Id ?? Guid.NewGuid().ToString("N");
        var dto = new FormatClockDto
        {
            Id = id,
            Name = name,
            Description = _descBox.Text.Trim(),
            TargetDurationMinutes = targetMin,
            ArtistSeparationMinutes = artSep,
            TitleSeparationMinutes = titSep,
            Slots = _slots.Select((s, idx) => s with { ClockId = id, SlotOrder = idx + 1 }).ToList(),
            UpdatedAtUtc = DateTime.UtcNow
        };

        var saved = await _store.Client.SaveFormatClockAsync(dto);
        if (saved == null)
        {
            _validationText.Text = "⚠ Failed to save Format Clock to service.";
            _validationText.Visibility = Visibility.Visible;
            return false;
        }

        SavedClock = saved;
        await _store.RefreshFormatClocksAsync();
        if (System.Windows.Interop.ComponentDispatcher.IsThreadModal)
        {
            try { DialogResult = true; } catch (InvalidOperationException) { }
        }
        Close();
        return true;
    }

    private static DataTemplate CreateSlotTemplate()
    {
        var template = new DataTemplate(typeof(FormatClockSlotDto));
        var factory = new FrameworkElementFactory(typeof(StackPanel));
        factory.SetValue(StackPanel.OrientationProperty, Orientation.Horizontal);

        var orderText = new FrameworkElementFactory(typeof(TextBlock));
        orderText.SetBinding(TextBlock.TextProperty, new System.Windows.Data.Binding("SlotOrder") { StringFormat = "#{0} " });
        orderText.SetValue(TextBlock.ForegroundProperty, new SolidColorBrush(Color.FromRgb(251, 191, 36)));
        orderText.SetValue(TextBlock.FontWeightProperty, FontWeights.Bold);
        orderText.SetValue(FrameworkElement.WidthProperty, 34.0);

        var catText = new FrameworkElementFactory(typeof(TextBlock));
        catText.SetBinding(TextBlock.TextProperty, new System.Windows.Data.Binding("CategoryName"));
        catText.SetValue(FrameworkElement.WidthProperty, 140.0);

        var typeText = new FrameworkElementFactory(typeof(TextBlock));
        typeText.SetBinding(TextBlock.TextProperty, new System.Windows.Data.Binding("SlotType") { StringFormat = "[{0}]" });
        typeText.SetValue(TextBlock.ForegroundProperty, new SolidColorBrush(Color.FromRgb(100, 181, 246)));
        typeText.SetValue(FrameworkElement.WidthProperty, 110.0);

        var xfadeText = new FrameworkElementFactory(typeof(TextBlock));
        xfadeText.SetBinding(TextBlock.TextProperty, new System.Windows.Data.Binding("CrossfadeMs") { StringFormat = "XFade: {0}ms" });
        xfadeText.SetValue(TextBlock.ForegroundProperty, new SolidColorBrush(Color.FromRgb(148, 163, 184)));

        factory.AppendChild(orderText);
        factory.AppendChild(catText);
        factory.AppendChild(typeText);
        factory.AppendChild(xfadeText);
        template.VisualTree = factory;
        return template;
    }

    private static TextBox CreateBox(string text) => new()
    {
        Text = text,
        Background = new SolidColorBrush(Color.FromRgb(8, 12, 18)),
        Foreground = Brushes.White,
        BorderBrush = new SolidColorBrush(Color.FromRgb(36, 49, 69)),
        Padding = new Thickness(8, 4, 8, 4)
    };

    private static TextBox AddTextField(StackPanel parent, string label, string value)
    {
        parent.Children.Add(new TextBlock
        {
            Text = label,
            FontSize = 11,
            Foreground = new SolidColorBrush(Color.FromRgb(148, 163, 184)),
            Margin = new Thickness(0, 0, 0, 2)
        });
        var box = CreateBox(value);
        box.Margin = new Thickness(0, 0, 0, 8);
        parent.Children.Add(box);
        return box;
    }

    private static void AddGridField(Grid grid, int col, string label, FrameworkElement control)
    {
        var stack = new StackPanel();
        stack.Children.Add(new TextBlock
        {
            Text = label,
            FontSize = 11,
            Foreground = new SolidColorBrush(Color.FromRgb(148, 163, 184)),
            Margin = new Thickness(0, 0, 0, 2)
        });
        stack.Children.Add(control);
        Grid.SetColumn(stack, col);
        grid.Children.Add(stack);
    }

    private sealed record CategoryChoice(int Id, string Name);
}
