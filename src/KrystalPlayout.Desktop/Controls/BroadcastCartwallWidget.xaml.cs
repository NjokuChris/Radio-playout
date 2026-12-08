using System.ComponentModel;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using KrystalPlayout.Shared;

namespace KrystalPlayout.Desktop.Controls;

public sealed class CartwallButtonVm : INotifyPropertyChanged
{
    public event PropertyChangedEventHandler? PropertyChanged;

    private CartWallItemDto _item = new();
    public CartWallItemDto Item
    {
        get => _item;
        init => _item = value;
    }

    public bool IsSwapSource { get; init; }
    public bool IsDeleteMode { get; init; }

    public void UpdateLiveItem(CartWallItemDto updated)
    {
        _item = updated;
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(string.Empty));
    }

    public string Label1 => string.IsNullOrWhiteSpace(Item.Label) ? (string.IsNullOrWhiteSpace(Item.MediaTitle) ? $"Slot {Item.SlotIndex + 1}" : Item.MediaTitle) : Item.Label;
    public string Label2 => Item.DisplayLabel2;
    public string Label3 => Item.DisplayLabel3;
    public string Label4 => Item.DisplayLabel4;
    public Visibility Label2Visibility => string.IsNullOrWhiteSpace(Label2) ? Visibility.Collapsed : Visibility.Visible;
    public Visibility Label3Visibility => string.IsNullOrWhiteSpace(Label3) ? Visibility.Collapsed : Visibility.Visible;
    public Visibility Label4Visibility => string.IsNullOrWhiteSpace(Label4) ? Visibility.Collapsed : Visibility.Visible;
    public double FontSize => Math.Clamp(Item.FontSize, 9.0, 20.0);

    public double ProgressPercent => Item.IsPlaying && Item.DurationMs > 0
        ? Math.Clamp(100.0 * (Item.DurationMs - Item.RemainingMs) / Item.DurationMs, 0.0, 100.0)
        : 0.0;
    public Visibility PlayingVisibility => Item.IsPlaying ? Visibility.Visible : Visibility.Collapsed;

    public string TimeReadout => Item.IsPlaying
        ? $"-{TimeSpan.FromMilliseconds(Math.Max(0, Item.RemainingMs)):mm\\:ss\\.f}"
        : (Item.DurationMs > 0 ? Item.FormattedDuration : "--:--");

    public string StateText => Item.StateLabel;
    public string TopRightBadge => IsDeleteMode ? "🗑 DEL" : (IsSwapSource ? "⇄ SWAP" : (Item.IsPlaying ? "MAIN" : Item.ShortcutKey));
    public string ShortcutOrRoute => Item.IsPlaying ? Item.OutputRoute : Item.ShortcutKey;

    public string ButtonTooltip =>
        $"{Label1}\nOriginal Library Asset: {(string.IsNullOrWhiteSpace(Item.MediaTitle) ? "None" : Item.MediaTitle)}\nAction: {Item.ActionType} • Output: {Item.OutputRoute}\nNormal Mode: Click to Play / Fade-Stop | Edit Mode: Double-click to Configure, Click two to Swap";

    public Brush BackgroundBrush
    {
        get
        {
            if (Item.IsMissing) return new SolidColorBrush(Color.FromRgb(75, 22, 28));
            if (Item.IsFading) return new SolidColorBrush(Color.FromRgb(120, 62, 12));
            if (Item.IsPlaying) return new SolidColorBrush(Color.FromRgb(14, 92, 54));
            return ParseBrush(Item.ColorHex, Color.FromRgb(30, 58, 95));
        }
    }

    public Brush TextBrush => ParseBrush(Item.TextColorHex, Colors.White);

    public Brush BorderBrush
    {
        get
        {
            if (IsDeleteMode) return new SolidColorBrush(Color.FromRgb(239, 68, 68));
            if (IsSwapSource) return new SolidColorBrush(Color.FromRgb(250, 204, 21));
            if (Item.IsMissing) return new SolidColorBrush(Color.FromRgb(248, 113, 113));
            if (Item.IsFading) return new SolidColorBrush(Color.FromRgb(251, 191, 36));
            if (Item.IsPlaying) return new SolidColorBrush(Color.FromRgb(34, 197, 94));
            return new SolidColorBrush(Color.FromRgb(59, 82, 114));
        }
    }

    public Thickness BorderThickness => (Item.IsPlaying || IsSwapSource || IsDeleteMode || Item.IsMissing)
        ? new Thickness(2)
        : new Thickness(1);

    public Brush TopRightBadgeBrush => IsDeleteMode
        ? new SolidColorBrush(Color.FromRgb(252, 165, 165))
        : (IsSwapSource ? new SolidColorBrush(Color.FromRgb(253, 224, 71)) : new SolidColorBrush(Color.FromRgb(147, 197, 253)));

    public Brush TimeBrush => Item.IsPlaying
        ? new SolidColorBrush(Color.FromRgb(74, 222, 128))
        : new SolidColorBrush(Color.FromRgb(226, 232, 240));

    public Brush StateBrush => Item.IsMissing
        ? new SolidColorBrush(Color.FromRgb(252, 165, 165))
        : (Item.IsFading ? new SolidColorBrush(Color.FromRgb(253, 224, 71)) : (Item.IsPlaying ? new SolidColorBrush(Color.FromRgb(74, 222, 128)) : new SolidColorBrush(Color.FromRgb(148, 163, 184))));

    private static Brush ParseBrush(string? hex, Color fallback)
    {
        try
        {
            if (!string.IsNullOrWhiteSpace(hex))
                return new SolidColorBrush((Color)ColorConverter.ConvertFromString(hex));
        }
        catch { }
        return new SolidColorBrush(fallback);
    }
}

public partial class BroadcastCartwallWidget : UserControl
{
    private StudioServiceClient? _client;
    private List<CartwallPageDto> _pages = new();
    private List<CartWallItemDto> _buttons = new();
    private List<CartwallButtonVm> _buttonVms = new();
    private readonly HashSet<string> _inFlightCartIds = new(StringComparer.Ordinal);
    private IReadOnlyList<ActiveCartPlaybackDto> _liveActiveCarts = Array.Empty<ActiveCartPlaybackDto>();
    private int _activePageIndex;
    private bool _isEditMode;
    private bool _isInsertMode;
    private bool _isDeleteBtnMode;
    private int? _swapSourceSlot;
    private MediaItemDto? _selectedLibraryAsset;
    private UniformGrid? _buttonsGrid;
    private int _gridColumns = 4;
    private UserRole _currentRole = UserRole.Administrator;
    private string _currentUsername = "STUDIO_OP";

    /// <summary>
    /// Fires when the operator selects a Cartwall button in Insert Mode so Playlist, Stack, and Player
    /// display insertion controls using the original Library metadata (never the custom Cartwall label).
    /// </summary>
    public event Action<MediaItemDto?>? InsertAssetSelected;

    /// <summary>
    /// Fires when a Cartwall button executes an existing studio workflow command.
    /// </summary>
    public event Func<string, Task>? WorkflowRequested;

    public BroadcastCartwallWidget()
    {
        InitializeComponent();
    }

    public void AttachServiceClient(StudioServiceClient client, UserRole role = UserRole.Administrator, string username = "STUDIO_OP")
    {
        _client = client;
        _currentRole = role;
        _currentUsername = username;
        bool canEdit = role is UserRole.Administrator or UserRole.StationManager or UserRole.TrafficOperator or UserRole.TechnicalOperator or UserRole.PresenterDj;
        EditModeBtn.IsEnabled = canEdit;
    }

    public void SetSelectedLibraryAsset(MediaItemDto? asset)
    {
        _selectedLibraryAsset = asset;
        AssignSelectedLibBtn.IsEnabled = asset != null;
        AssignSelectedLibBtn.Content = asset != null
            ? $"+ Assign \"{(asset.Title.Length > 18 ? asset.Title[..18] + "…" : asset.Title)}\""
            : "+ Assign Selected Library Asset";
    }

    /// <summary>
    /// Called every 50ms from real SignalR telemetry. Updates active button highlight, fading state, and countdown
    /// strictly from actual KrystalPlayout.Service audio state (zero fake UI timers).
    /// </summary>
    public void OnLiveTelemetryUpdated(PlaybackTelemetryDto telemetry)
    {
        var incoming = telemetry.ActiveCarts ?? Array.Empty<ActiveCartPlaybackDto>();
        bool hadAny = _liveActiveCarts.Count > 0;
        bool hasAny = incoming.Count > 0;
        _liveActiveCarts = incoming;

        ActiveCartsCountText.Text = hasAny ? $"{incoming.Count} PLAYING" : "0 ACTIVE";
        ActiveCartsCountText.Foreground = new SolidColorBrush(hasAny ? Color.FromRgb(74, 222, 128) : Color.FromRgb(100, 116, 139));

        if (hadAny || hasAny)
        {
            UpdateLiveButtonStates();
        }
    }

    private void UpdateLiveButtonStates()
    {
        if (_buttonVms.Count != _buttons.Count)
        {
            RenderButtons();
            return;
        }

        var activeMap = _liveActiveCarts.ToDictionary(a => a.CartId, a => a);
        foreach (var vm in _buttonVms)
        {
            var b = vm.Item;
            var merged = activeMap.TryGetValue(b.Id, out var act)
                ? b with { IsPlaying = true, IsFading = act.IsFading, RemainingMs = act.RemainingMs, DurationMs = act.TotalDurationMs > 0 ? act.TotalDurationMs : b.DurationMs }
                : b with { IsPlaying = false, IsFading = false, RemainingMs = 0 };
            vm.UpdateLiveItem(merged);
        }
    }

    public async Task RefreshAsync()
    {
        if (_client == null) return;
        try
        {
            _pages = await _client.GetCartwallPagesAsync();
            if (_pages.Count == 0)
            {
                await _client.CreateCartwallPageAsync("Station IDs & Jingles", "", _currentUsername, _currentRole);
                _pages = await _client.GetCartwallPagesAsync();
            }

            _activePageIndex = Math.Clamp(_activePageIndex, 0, Math.Max(0, _pages.Count - 1));
            await LoadActivePageButtonsAsync();
        }
        catch (Exception ex)
        {
            CartwallStatusText.Text = $"Cartwall load error: {ex.Message}";
        }
    }

    private CartwallPageDto? ActivePage => _activePageIndex >= 0 && _activePageIndex < _pages.Count ? _pages[_activePageIndex] : null;

    private async Task LoadActivePageButtonsAsync()
    {
        if (_client == null || ActivePage == null) return;
        CurrentPageNameText.Text = $"{ActivePage.Name} ({_activePageIndex + 1}/{_pages.Count})";
        PrevPageBtn.IsEnabled = _pages.Count > 1;
        NextPageBtn.IsEnabled = _pages.Count > 1;

        _buttons = await _client.GetCartsAsync(ActivePage.BankNumber);
        _swapSourceSlot = null;
        RenderButtons();
    }

    private void RenderButtons()
    {
        var activeMap = _liveActiveCarts.ToDictionary(a => a.CartId, a => a);
        var vms = _buttons.OrderBy(b => b.SlotIndex).Select(b =>
        {
            var merged = activeMap.TryGetValue(b.Id, out var act)
                ? b with { IsPlaying = true, IsFading = act.IsFading, RemainingMs = act.RemainingMs, DurationMs = act.TotalDurationMs > 0 ? act.TotalDurationMs : b.DurationMs }
                : b with { IsPlaying = false, IsFading = false, RemainingMs = 0 };
            return new CartwallButtonVm
            {
                Item = merged,
                IsSwapSource = _isEditMode && _swapSourceSlot == b.SlotIndex,
                IsDeleteMode = _isEditMode && _isDeleteBtnMode
            };
        }).ToList();

        _buttonVms = vms;
        CartButtonsItemsControl.ItemsSource = _buttonVms;
        EmptyPageOverlay.Visibility = vms.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        if (_buttonsGrid != null)
            _buttonsGrid.Columns = vms.Count == 1 ? 1 : Math.Clamp(_gridColumns, 2, 5);
    }

    private void CartButtonsGrid_Loaded(object sender, RoutedEventArgs e)
    {
        _buttonsGrid = sender as UniformGrid;
        if (_buttonsGrid != null) _buttonsGrid.Columns = _gridColumns;
    }

    private void ColumnsCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (ColumnsCombo.SelectedItem is ComboBoxItem item && int.TryParse(item.Tag?.ToString(), out int cols))
        {
            _gridColumns = Math.Clamp(cols, 2, 5);
            if (_buttonsGrid != null) _buttonsGrid.Columns = _gridColumns;
        }
    }

    // ================= 3 OPERATING MODES (NORMAL / EDIT / INSERT) =================
    private void EditModeBtn_Click(object sender, RoutedEventArgs e)
    {
        _isEditMode = !_isEditMode;
        if (_isEditMode) _isInsertMode = false;
        _isDeleteBtnMode = false;
        _swapSourceSlot = null;
        UpdateModeVisuals();
        RenderButtons();
    }

    private void InsertModeBtn_Click(object sender, RoutedEventArgs e)
    {
        _isInsertMode = !_isInsertMode;
        if (_isInsertMode)
        {
            _isEditMode = false;
            _isDeleteBtnMode = false;
            _swapSourceSlot = null;
        }
        else
        {
            InsertAssetSelected?.Invoke(null);
        }
        UpdateModeVisuals();
        RenderButtons();
    }

    private void DeleteBtnModeToggle_Click(object sender, RoutedEventArgs e)
    {
        if (!_isEditMode) return;
        _isDeleteBtnMode = !_isDeleteBtnMode;
        _swapSourceSlot = null;
        DeleteBtnModeToggle.Background = new SolidColorBrush(_isDeleteBtnMode ? Color.FromRgb(185, 28, 28) : Color.FromRgb(22, 32, 48));
        DeleteBtnModeToggle.Foreground = _isDeleteBtnMode ? Brushes.White : new SolidColorBrush(Color.FromRgb(226, 232, 240));
        ModeBannerText.Text = _isDeleteBtnMode
            ? "DELETE BUTTON MODE — Click any button to remove its Cartwall assignment (original Library media is preserved)"
            : "EDIT MODE ACTIVE — Double-click a button to configure Labels/Action/Style • Click two buttons to swap positions";
        RenderButtons();
    }

    private void UpdateModeVisuals()
    {
        if (_isEditMode)
        {
            EditModeBtn.Content = "✎ EDIT: ON";
            EditModeBtn.Background = new SolidColorBrush(Color.FromRgb(220, 38, 38));
            EditModeBtn.BorderBrush = new SolidColorBrush(Color.FromRgb(248, 113, 113));
            EditModeBtn.Foreground = Brushes.White;

            InsertModeBtn.Content = "⬇ Insert";
            InsertModeBtn.Background = new SolidColorBrush(Color.FromRgb(22, 32, 48));
            InsertModeBtn.BorderBrush = new SolidColorBrush(Color.FromRgb(42, 58, 82));

            ModeBannerBorder.Background = new SolidColorBrush(Color.FromRgb(43, 20, 24));
            ModeBannerBorder.BorderBrush = new SolidColorBrush(Color.FromRgb(220, 38, 38));
            ModeBannerText.Text = "EDIT MODE ACTIVE — Double-click a button to configure Labels/Action/Style • Click two buttons to swap positions";
            ModeBannerText.Foreground = new SolidColorBrush(Color.FromRgb(254, 202, 202));
            EditControlsPanel.Visibility = Visibility.Visible;
            ModeBannerBorder.Visibility = Visibility.Visible;
            CartwallStatusText.Text = "Cartwall • EDIT MODE (active playback continues uninterrupted)";
        }
        else if (_isInsertMode)
        {
            InsertModeBtn.Content = "⬇ INSERT: ON";
            InsertModeBtn.Background = new SolidColorBrush(Color.FromRgb(2, 132, 199));
            InsertModeBtn.BorderBrush = new SolidColorBrush(Color.FromRgb(56, 189, 248));
            InsertModeBtn.Foreground = Brushes.White;

            EditModeBtn.Content = "✎ Edit";
            EditModeBtn.Background = new SolidColorBrush(Color.FromRgb(22, 32, 48));
            EditModeBtn.BorderBrush = new SolidColorBrush(Color.FromRgb(42, 58, 82));

            ModeBannerBorder.Background = new SolidColorBrush(Color.FromRgb(12, 41, 66));
            ModeBannerBorder.BorderBrush = new SolidColorBrush(Color.FromRgb(2, 132, 199));
            ModeBannerText.Text = "INSERT MODE ACTIVE — Click any Cartwall button to select its original Library asset for Playlist / Stack / Player insertion (does not play)";
            ModeBannerText.Foreground = new SolidColorBrush(Color.FromRgb(186, 230, 253));
            EditControlsPanel.Visibility = Visibility.Collapsed;
            ModeBannerBorder.Visibility = Visibility.Visible;
            CartwallStatusText.Text = "Cartwall • INSERT MODE (select a button to insert into Playlist, Stack, or Player)";
        }
        else
        {
            EditModeBtn.Content = "✎ Edit";
            EditModeBtn.Background = new SolidColorBrush(Color.FromRgb(22, 32, 48));
            EditModeBtn.BorderBrush = new SolidColorBrush(Color.FromRgb(42, 58, 82));
            InsertModeBtn.Content = "⬇ Insert";
            InsertModeBtn.Background = new SolidColorBrush(Color.FromRgb(22, 32, 48));
            InsertModeBtn.BorderBrush = new SolidColorBrush(Color.FromRgb(42, 58, 82));
            ModeBannerBorder.Visibility = Visibility.Collapsed;
            CartwallStatusText.Text = "Cartwall – Instant Playback Hotkeys • Normal Mode";
        }
    }

    // ================= PAGE NAVIGATION & INDEX =================
    private async void PrevPageBtn_Click(object sender, RoutedEventArgs e)
    {
        if (_pages.Count <= 1) return;
        _activePageIndex = (_activePageIndex - 1 + _pages.Count) % _pages.Count;
        await LoadActivePageButtonsAsync();
    }

    private async void NextPageBtn_Click(object sender, RoutedEventArgs e)
    {
        if (_pages.Count <= 1) return;
        _activePageIndex = (_activePageIndex + 1) % _pages.Count;
        await LoadActivePageButtonsAsync();
    }

    private async void StopAllBtn_Click(object sender, RoutedEventArgs e)
    {
        if (_client == null) return;
        await _client.StopAllCartsAsync();
        CartwallStatusText.Text = "Stopped all Cartwall audio channels.";
    }

    private void IndexBtn_Click(object sender, RoutedEventArgs e)
    {
        if (_client == null) return;
        var win = new Window
        {
            Title = "Cartwall Page Index",
            Width = 420,
            Height = 360,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            Owner = Window.GetWindow(this),
            Background = new SolidColorBrush(Color.FromRgb(14, 21, 34)),
            Foreground = Brushes.White
        };

        var root = new Grid { Margin = new Thickness(14) };
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        root.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });

        var hdr = new TextBlock
        {
            Text = _isEditMode
                ? "Select a page to open, or create, rename, or delete pages:"
                : "Select a Cartwall page to switch (active playback continues uninterrupted):",
            Foreground = new SolidColorBrush(Color.FromRgb(148, 163, 184)),
            Margin = new Thickness(0, 0, 0, 8),
            TextWrapping = TextWrapping.Wrap
        };
        Grid.SetRow(hdr, 0);

        var lb = new ListBox
        {
            Background = new SolidColorBrush(Color.FromRgb(8, 12, 18)),
            Foreground = Brushes.White,
            BorderBrush = new SolidColorBrush(Color.FromRgb(36, 49, 69)),
            ItemsSource = _pages,
            DisplayMemberPath = "Name",
            SelectedIndex = _activePageIndex,
            Margin = new Thickness(0, 0, 0, 10)
        };
        lb.MouseDoubleClick += async (_, _) =>
        {
            if (lb.SelectedIndex >= 0)
            {
                _activePageIndex = lb.SelectedIndex;
                await LoadActivePageButtonsAsync();
                win.Close();
            }
        };
        Grid.SetRow(lb, 1);

        var btns = new WrapPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right };
        var openBtn = new Button { Content = "Open Page", Padding = new Thickness(10, 5, 10, 5), Margin = new Thickness(0, 0, 6, 0), Background = new SolidColorBrush(Color.FromRgb(30, 136, 229)), Foreground = Brushes.White };
        openBtn.Click += async (_, _) =>
        {
            if (lb.SelectedIndex >= 0)
            {
                _activePageIndex = lb.SelectedIndex;
                await LoadActivePageButtonsAsync();
                win.Close();
            }
        };
        btns.Children.Add(openBtn);

        if (_isEditMode)
        {
            var newBtn = new Button { Content = "+ New Page", Padding = new Thickness(10, 5, 10, 5), Margin = new Thickness(0, 0, 6, 0), Background = new SolidColorBrush(Color.FromRgb(22, 163, 74)), Foreground = Brushes.White };
            newBtn.Click += async (_, _) =>
            {
                string? title = PromptText("New Cartwall Page", "Enter page title:", $"Page {_pages.Count + 1}");
                if (string.IsNullOrWhiteSpace(title)) return;
                var (ok, msg, created) = await _client.CreateCartwallPageAsync(title, "", _currentUsername, _currentRole);
                CartwallStatusText.Text = ok ? $"✔ {msg}" : $"⚠ {msg}";
                if (ok)
                {
                    _pages = await _client.GetCartwallPagesAsync();
                    _activePageIndex = created != null ? Math.Max(0, _pages.FindIndex(p => p.Id == created.Id)) : _pages.Count - 1;
                    await LoadActivePageButtonsAsync();
                    win.Close();
                }
            };
            btns.Children.Add(newBtn);

            var renBtn = new Button { Content = "✎ Rename", Padding = new Thickness(10, 5, 10, 5), Margin = new Thickness(0, 0, 6, 0), Background = new SolidColorBrush(Color.FromRgb(51, 65, 85)), Foreground = Brushes.White };
            renBtn.Click += async (_, _) =>
            {
                if (lb.SelectedItem is not CartwallPageDto p) return;
                string? entered = PromptText("Rename Cartwall Page", "Enter new page name:", p.Name);
                if (string.IsNullOrWhiteSpace(entered)) return;
                var (ok, msg) = await _client.RenameCartwallPageAsync(p.Id, entered, _currentUsername, _currentRole);
                CartwallStatusText.Text = ok ? $"✔ {msg}" : $"⚠ {msg}";
                if (ok)
                {
                    await RefreshAsync();
                    lb.ItemsSource = _pages;
                }
            };
            btns.Children.Add(renBtn);

            var delBtn = new Button { Content = "🗑 Delete Page", Padding = new Thickness(10, 5, 10, 5), Margin = new Thickness(0, 0, 6, 0), Background = new SolidColorBrush(Color.FromRgb(185, 28, 28)), Foreground = Brushes.White };
            delBtn.Click += async (_, _) =>
            {
                if (lb.SelectedItem is not CartwallPageDto p) return;
                if (MessageBox.Show($"Delete Cartwall page '{p.Name}' and its button assignments?\n\nOriginal Media Library assets and playback history will NOT be deleted.", "Delete Cartwall Page", MessageBoxButton.YesNo, MessageBoxImage.Warning) != MessageBoxResult.Yes)
                    return;
                var (ok, msg) = await _client.DeleteCartwallPageAsync(p.Id, _currentUsername, _currentRole);
                if (!ok)
                {
                    MessageBox.Show(msg, "Cannot Delete Page", MessageBoxButton.OK, MessageBoxImage.Information);
                    return;
                }
                CartwallStatusText.Text = $"✔ {msg}";
                _activePageIndex = 0;
                await RefreshAsync();
                win.Close();
            };
            btns.Children.Add(delBtn);
        }

        var closeBtn = new Button { Content = "Close", Padding = new Thickness(10, 5, 10, 5), IsCancel = true, Background = new SolidColorBrush(Color.FromRgb(30, 41, 59)), Foreground = Brushes.White };
        btns.Children.Add(closeBtn);
        Grid.SetRow(btns, 2);

        root.Children.Add(hdr);
        root.Children.Add(lb);
        root.Children.Add(btns);
        win.Content = root;
        win.ShowDialog();
    }

    // ================= BUTTON CLICKS: PLAY / FADE / SWAP / DELETE / INSERT =================
    private async void CartButton_Click(object sender, RoutedEventArgs e)
    {
        if (_client == null || sender is not Button btn || btn.Tag is not CartwallButtonVm vm) return;
        var item = vm.Item;

        // 1. INSERT MODE: select original Library asset without playing audio!
        if (_isInsertMode)
        {
            if (string.IsNullOrWhiteSpace(item.MediaId))
            {
                CartwallStatusText.Text = $"⚠ Button '{vm.Label1}' has no assigned Media Library asset.";
                return;
            }
            var allMedia = await _client.GetMediaAsync();
            var original = allMedia.FirstOrDefault(m => m.Id == item.MediaId);
            if (original == null || original.IsMissing || !File.Exists(original.FilePath))
            {
                MessageBox.Show("Cannot insert: the underlying Library media asset is missing or unavailable.", "Media Unavailable", MessageBoxButton.OK, MessageBoxImage.Warning);
                return;
            }
            InsertAssetSelected?.Invoke(original);
            CartwallStatusText.Text = $"✔ Selected original Library asset '{original.Title}' ({original.MediaNumber}) for insertion into Playlist / Stack / Player.";
            return;
        }

        // 2. EDIT MODE -> DELETE BUTTON MODE
        if (_isEditMode && _isDeleteBtnMode)
        {
            if (MessageBox.Show($"Remove Cartwall button '{vm.Label1}'?\n\nThe underlying Media Library file will NOT be deleted.", "Remove Cartwall Button", MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes)
                return;
            var (ok, msg) = await _client.DeleteCartwallButtonAsync(item.Id, _currentUsername, _currentRole);
            CartwallStatusText.Text = ok ? $"✔ {msg}" : $"⚠ {msg}";
            if (ok) await LoadActivePageButtonsAsync();
            return;
        }

        // 3. EDIT MODE -> CLICK-TO-SWAP REARRANGEMENT (or assign selected Library asset if empty)
        if (_isEditMode)
        {
            if (_selectedLibraryAsset != null && string.IsNullOrWhiteSpace(item.MediaId))
            {
                await AssignLibraryAssetToSlotAsync(item, _selectedLibraryAsset);
                return;
            }
            if (!_swapSourceSlot.HasValue)
            {
                _swapSourceSlot = item.SlotIndex;
                CartwallStatusText.Text = $"Selected '{vm.Label1}' (Slot {item.SlotIndex + 1}) — click another button to swap, or double-click to edit.";
                RenderButtons();
            }
            else if (_swapSourceSlot.Value == item.SlotIndex)
            {
                _swapSourceSlot = null;
                RenderButtons();
            }
            else
            {
                int src = _swapSourceSlot.Value;
                _swapSourceSlot = null;
                var (ok, msg) = await _client.SwapCartwallButtonsAsync(item.BankNumber, src, item.SlotIndex, _currentUsername);
                CartwallStatusText.Text = ok ? $"✔ {msg}" : $"⚠ {msg}";
                if (ok) await LoadActivePageButtonsAsync();
            }
            return;
        }

        // 4. NORMAL MODE -> EXECUTE ACTION
        if (item.ActionType == CartwallActionType.JumpToPage)
        {
            int idx = _pages.FindIndex(p => p.Id == item.ActionTarget);
            if (idx >= 0)
            {
                _activePageIndex = idx;
                await LoadActivePageButtonsAsync();
                CartwallStatusText.Text = $"Jumped to Cartwall page '{_pages[idx].Name}'.";
            }
            else
            {
                CartwallStatusText.Text = "⚠ Target Cartwall page no longer exists.";
            }
            return;
        }

        if (item.ActionType == CartwallActionType.ExecuteWorkflow)
        {
            if (WorkflowRequested != null && !string.IsNullOrWhiteSpace(item.ActionTarget))
            {
                await WorkflowRequested.Invoke(item.ActionTarget);
                CartwallStatusText.Text = $"Executed workflow: {item.ActionTarget}";
            }
            return;
        }

        // Action A: Play Media Asset (or Fade/Stop if already playing)
        if (item.IsMissing || string.IsNullOrWhiteSpace(item.FilePath) || !File.Exists(item.FilePath))
        {
            CartwallStatusText.Text = $"⚠ Cannot play '{vm.Label1}': media asset is missing or unassigned.";
            return;
        }

        if (!_inFlightCartIds.Add(item.Id)) return;
        try
        {
            if (item.IsPlaying)
            {
                await _client.StopCartAsync(item.Id, item.FadeOutMs);
                CartwallStatusText.Text = $"Fading out '{vm.Label1}' ({item.FadeOutMs} ms)...";
            }
            else
            {
                await _client.TriggerCartAsync(item.Id, item.BankNumber);
                CartwallStatusText.Text = $"Triggered '{vm.Label1}' on {item.OutputRoute}.";
            }
        }
        finally
        {
            _inFlightCartIds.Remove(item.Id);
        }
    }

    private async void CartButton_MouseDoubleClick(object sender, MouseButtonEventArgs e)
    {
        if (!_isEditMode || _client == null || sender is not Button btn || btn.Tag is not CartwallButtonVm vm) return;
        e.Handled = true;
        _swapSourceSlot = null;
        await OpenButtonConfigurationDialogAsync(vm.Item);
    }

    // ================= ASSIGN LIBRARY ASSET / ADD BLANK BUTTON =================
    private async void AssignSelectedLibBtn_Click(object sender, RoutedEventArgs e)
    {
        if (_client == null || ActivePage == null || _selectedLibraryAsset == null) return;
        if (_selectedLibraryAsset.IsMissing || !File.Exists(_selectedLibraryAsset.FilePath))
        {
            MessageBox.Show("Cannot assign missing or unavailable audio file.", "Media Unavailable", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }
        int nextSlot = _buttons.Count == 0 ? 0 : _buttons.Max(b => b.SlotIndex) + 1;
        var newItem = new CartWallItemDto
        {
            Id = Guid.NewGuid().ToString("N"),
            BankNumber = ActivePage.BankNumber,
            SlotIndex = nextSlot,
            Label = _selectedLibraryAsset.Title,
            DisplayLabel2 = _selectedLibraryAsset.Artist,
            DisplayLabel3 = _selectedLibraryAsset.CategoryName,
            ColorHex = string.IsNullOrWhiteSpace(_selectedLibraryAsset.CategoryColorHex) ? "#1E3A5F" : _selectedLibraryAsset.CategoryColorHex,
            TextColorHex = "#FFFFFF",
            FontSize = 12.0,
            ShortcutKey = nextSlot < 12 ? $"F{nextSlot + 1}" : $"#{nextSlot + 1}",
            MediaId = _selectedLibraryAsset.Id,
            MediaTitle = _selectedLibraryAsset.Title,
            FilePath = _selectedLibraryAsset.FilePath,
            DurationMs = _selectedLibraryAsset.DurationMs,
            ActionType = CartwallActionType.PlayMediaAsset,
            OutputRoute = "Main Program",
            FadeOutMs = 250
        };
        await _client.SaveCartAsync(newItem);
        CartwallStatusText.Text = $"✔ Assigned '{_selectedLibraryAsset.Title}' to Slot {nextSlot + 1} (Library metadata preserved).";
        await LoadActivePageButtonsAsync();
    }

    private async Task AssignLibraryAssetToSlotAsync(CartWallItemDto slot, MediaItemDto asset)
    {
        if (_client == null) return;
        if (asset.IsMissing || !File.Exists(asset.FilePath))
        {
            MessageBox.Show("Cannot assign missing or unavailable audio file.", "Media Unavailable", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }
        var updated = slot with
        {
            Label = string.IsNullOrWhiteSpace(slot.Label) || slot.Label.StartsWith("Slot ") ? asset.Title : slot.Label,
            DisplayLabel2 = string.IsNullOrWhiteSpace(slot.DisplayLabel2) ? asset.Artist : slot.DisplayLabel2,
            MediaId = asset.Id,
            MediaTitle = asset.Title,
            FilePath = asset.FilePath,
            DurationMs = asset.DurationMs,
            ColorHex = string.IsNullOrWhiteSpace(asset.CategoryColorHex) ? slot.ColorHex : asset.CategoryColorHex
        };
        await _client.SaveCartAsync(updated);
        CartwallStatusText.Text = $"✔ Assigned '{asset.Title}' to Slot {slot.SlotIndex + 1}.";
        await LoadActivePageButtonsAsync();
    }

    private async void AddBlankButtonBtn_Click(object sender, RoutedEventArgs e)
    {
        if (_client == null || ActivePage == null) return;
        int nextSlot = _buttons.Count == 0 ? 0 : _buttons.Max(b => b.SlotIndex) + 1;
        var blank = new CartWallItemDto
        {
            Id = Guid.NewGuid().ToString("N"),
            BankNumber = ActivePage.BankNumber,
            SlotIndex = nextSlot,
            Label = $"Slot {nextSlot + 1}",
            ColorHex = "#1E3A5F",
            TextColorHex = "#FFFFFF",
            FontSize = 12.0,
            ShortcutKey = nextSlot < 12 ? $"F{nextSlot + 1}" : $"#{nextSlot + 1}",
            ActionType = CartwallActionType.PlayMediaAsset
        };
        await _client.SaveCartAsync(blank);
        await LoadActivePageButtonsAsync();
    }

    private void EmptyPageAddBtn_Click(object sender, RoutedEventArgs e)
    {
        if (!_isEditMode) EditModeBtn_Click(sender, e);
        if (_selectedLibraryAsset != null) AssignSelectedLibBtn_Click(sender, e);
        else AddBlankButtonBtn_Click(sender, e);
    }

    // ================= 3-TAB BUTTON CONFIGURATION DIALOG (LABELS / ACTION / STYLE) =================
    private async Task OpenButtonConfigurationDialogAsync(CartWallItemDto item)
    {
        if (_client == null) return;
        var win = new Window
        {
            Title = $"Configure Cartwall Button — Slot {item.SlotIndex + 1}",
            Width = 480,
            Height = 420,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            Owner = Window.GetWindow(this),
            ResizeMode = ResizeMode.NoResize,
            Background = new SolidColorBrush(Color.FromRgb(14, 21, 34)),
            Foreground = Brushes.White
        };

        var root = new Grid { Margin = new Thickness(12) };
        root.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });

        var tabs = new TabControl { Background = new SolidColorBrush(Color.FromRgb(17, 24, 35)), BorderBrush = new SolidColorBrush(Color.FromRgb(36, 49, 69)) };

        TextBox MakeBox(string v) => new() { Text = v, Background = new SolidColorBrush(Color.FromRgb(8, 12, 18)), Foreground = Brushes.White, BorderBrush = new SolidColorBrush(Color.FromRgb(42, 58, 82)), Padding = new Thickness(6, 4, 6, 4), Margin = new Thickness(0, 2, 0, 8) };

        // TAB 1: LABELS (4 optional display text fields)
        var labelsSp = new StackPanel { Margin = new Thickness(12) };
        labelsSp.Children.Add(new TextBlock { Text = "Display labels affect only this Cartwall button (Library metadata is never modified):", Foreground = new SolidColorBrush(Color.FromRgb(148, 163, 184)), FontSize = 10.5, Margin = new Thickness(0, 0, 0, 8), TextWrapping = TextWrapping.Wrap });
        labelsSp.Children.Add(new TextBlock { Text = "Label Field 1 (Primary):", Foreground = Brushes.LightGray, FontSize = 11 });
        var l1Box = MakeBox(item.Label);
        labelsSp.Children.Add(l1Box);
        labelsSp.Children.Add(new TextBlock { Text = "Label Field 2 (Secondary):", Foreground = Brushes.LightGray, FontSize = 11 });
        var l2Box = MakeBox(item.DisplayLabel2);
        labelsSp.Children.Add(l2Box);
        labelsSp.Children.Add(new TextBlock { Text = "Label Field 3:", Foreground = Brushes.LightGray, FontSize = 11 });
        var l3Box = MakeBox(item.DisplayLabel3);
        labelsSp.Children.Add(l3Box);
        labelsSp.Children.Add(new TextBlock { Text = "Label Field 4:", Foreground = Brushes.LightGray, FontSize = 11 });
        var l4Box = MakeBox(item.DisplayLabel4);
        labelsSp.Children.Add(l4Box);
        tabs.Items.Add(new TabItem { Header = "Labels", Content = labelsSp });

        // TAB 2: ACTION (Play Media Asset | Jump to Page | Execute Workflow)
        var actionSp = new StackPanel { Margin = new Thickness(12) };
        actionSp.Children.Add(new TextBlock { Text = "Button Action:", Foreground = Brushes.LightGray, FontSize = 11 });
        var actionCombo = new ComboBox { SelectedIndex = (int)item.ActionType, Margin = new Thickness(0, 2, 0, 10) };
        actionCombo.Items.Add("Play Media Asset");
        actionCombo.Items.Add("Jump to Another Cartwall Page");
        actionCombo.Items.Add("Execute Existing Studio Workflow");
        actionSp.Children.Add(actionCombo);

        actionSp.Children.Add(new TextBlock { Text = "Target Page (for Jump to Page):", Foreground = Brushes.LightGray, FontSize = 11 });
        var pageCombo = new ComboBox { ItemsSource = _pages, DisplayMemberPath = "Name", Margin = new Thickness(0, 2, 0, 10) };
        pageCombo.SelectedItem = _pages.FirstOrDefault(p => p.Id == item.ActionTarget) ?? _pages.FirstOrDefault();
        actionSp.Children.Add(pageCombo);

        actionSp.Children.Add(new TextBlock { Text = "Existing Workflow (for Execute Workflow):", Foreground = Brushes.LightGray, FontSize = 11 });
        var wfCombo = new ComboBox { Margin = new Thickness(0, 2, 0, 10) };
        string[] workflows = { "STOP_ALL_CARTS", "PLAY_TIME_ANNOUNCEMENT", "NEXT_PLAYLIST_TRACK", "FADE_NEXT_TRACK" };
        foreach (var w in workflows) wfCombo.Items.Add(w);
        wfCombo.SelectedItem = workflows.Contains(item.ActionTarget) ? item.ActionTarget : workflows[0];
        actionSp.Children.Add(wfCombo);

        actionSp.Children.Add(new TextBlock { Text = "Fade-Out Duration on Second Press (ms):", Foreground = Brushes.LightGray, FontSize = 11 });
        var fadeBox = MakeBox(item.FadeOutMs.ToString());
        actionSp.Children.Add(fadeBox);
        tabs.Items.Add(new TabItem { Header = "Action", Content = actionSp });

        // TAB 3: STYLE (Font Size, Font Colour, Background Colour + Live Preview)
        string bgHex = string.IsNullOrWhiteSpace(item.ColorHex) ? "#1E3A5F" : item.ColorHex;
        string fgHex = string.IsNullOrWhiteSpace(item.TextColorHex) ? "#FFFFFF" : item.TextColorHex;
        var styleSp = new StackPanel { Margin = new Thickness(12) };

        var previewBorder = new Border { Height = 64, CornerRadius = new CornerRadius(6), Margin = new Thickness(0, 0, 0, 12), Padding = new Thickness(10, 6, 10, 6) };
        var previewText = new TextBlock { Text = string.IsNullOrWhiteSpace(item.Label) ? "PREVIEW BUTTON" : item.Label, FontWeight = FontWeights.Bold, VerticalAlignment = VerticalAlignment.Center, HorizontalAlignment = HorizontalAlignment.Center };
        previewBorder.Child = previewText;

        var fontSizeSlider = new Slider { Minimum = 9, Maximum = 20, Value = Math.Clamp(item.FontSize, 9, 20), TickFrequency = 1, IsSnapToTickEnabled = true, Margin = new Thickness(0, 4, 0, 10) };
        void UpdatePreview()
        {
            try { previewBorder.Background = new SolidColorBrush((Color)ColorConverter.ConvertFromString(bgHex)); } catch { }
            try { previewText.Foreground = new SolidColorBrush((Color)ColorConverter.ConvertFromString(fgHex)); } catch { }
            previewText.FontSize = fontSizeSlider.Value;
            previewText.Text = string.IsNullOrWhiteSpace(l1Box.Text) ? "PREVIEW BUTTON" : l1Box.Text;
        }
        fontSizeSlider.ValueChanged += (_, _) => UpdatePreview();
        l1Box.TextChanged += (_, _) => UpdatePreview();

        var pickBgBtn = new Button { Content = "Choose Background Colour...", Padding = new Thickness(10, 5, 10, 5), Margin = new Thickness(0, 0, 8, 8), Background = new SolidColorBrush(Color.FromRgb(30, 95, 168)), Foreground = Brushes.White };
        pickBgBtn.Click += (_, _) => { var c = PickColor(bgHex); if (c != null) { bgHex = c; UpdatePreview(); } };
        var pickFgBtn = new Button { Content = "Choose Font Colour...", Padding = new Thickness(10, 5, 10, 5), Margin = new Thickness(0, 0, 0, 8), Background = new SolidColorBrush(Color.FromRgb(51, 65, 85)), Foreground = Brushes.White };
        pickFgBtn.Click += (_, _) => { var c = PickColor(fgHex); if (c != null) { fgHex = c; UpdatePreview(); } };

        var colRow = new StackPanel { Orientation = Orientation.Horizontal };
        colRow.Children.Add(pickBgBtn);
        colRow.Children.Add(pickFgBtn);

        styleSp.Children.Add(previewBorder);
        styleSp.Children.Add(new TextBlock { Text = "Font Size (9–20 pt):", Foreground = Brushes.LightGray, FontSize = 11 });
        styleSp.Children.Add(fontSizeSlider);
        styleSp.Children.Add(colRow);
        UpdatePreview();
        tabs.Items.Add(new TabItem { Header = "Style", Content = styleSp });

        Grid.SetRow(tabs, 0);

        var btns = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0, 10, 0, 0) };
        var saveBtn = new Button { Content = "Save Configuration", Padding = new Thickness(14, 6, 14, 6), Margin = new Thickness(0, 0, 8, 0), Background = new SolidColorBrush(Color.FromRgb(30, 136, 229)), Foreground = Brushes.White };
        var cancelBtn = new Button { Content = "Cancel", Padding = new Thickness(12, 6, 12, 6), IsCancel = true, Background = new SolidColorBrush(Color.FromRgb(30, 41, 59)), Foreground = Brushes.White };
        saveBtn.Click += (_, _) => { win.DialogResult = true; win.Close(); };
        btns.Children.Add(saveBtn);
        btns.Children.Add(cancelBtn);
        Grid.SetRow(btns, 1);

        root.Children.Add(tabs);
        root.Children.Add(btns);
        win.Content = root;

        if (win.ShowDialog() != true) return;

        var actionType = (CartwallActionType)Math.Clamp(actionCombo.SelectedIndex, 0, 2);
        string target = actionType switch
        {
            CartwallActionType.JumpToPage => (pageCombo.SelectedItem as CartwallPageDto)?.Id ?? "",
            CartwallActionType.ExecuteWorkflow => wfCombo.SelectedItem?.ToString() ?? "",
            _ => ""
        };
        int.TryParse(fadeBox.Text.Trim(), out int fadeMs);

        var updated = item with
        {
            Label = l1Box.Text.Trim(),
            DisplayLabel2 = l2Box.Text.Trim(),
            DisplayLabel3 = l3Box.Text.Trim(),
            DisplayLabel4 = l4Box.Text.Trim(),
            ActionType = actionType,
            ActionTarget = target,
            FadeOutMs = Math.Clamp(fadeMs, 0, 5000),
            ColorHex = bgHex,
            TextColorHex = fgHex,
            FontSize = fontSizeSlider.Value
        };

        await _client.SaveCartAsync(updated);
        CartwallStatusText.Text = $"✔ Saved configuration for '{updated.Label}' (Library metadata untouched).";
        await LoadActivePageButtonsAsync();
    }

    private static string? PickColor(string currentHex)
    {
        using var dlg = new System.Windows.Forms.ColorDialog { FullOpen = true, AnyColor = true };
        try { dlg.Color = System.Drawing.ColorTranslator.FromHtml(currentHex); } catch { }
        return dlg.ShowDialog() == System.Windows.Forms.DialogResult.OK
            ? $"#{dlg.Color.R:X2}{dlg.Color.G:X2}{dlg.Color.B:X2}"
            : null;
    }

    private string? PromptText(string title, string prompt, string defaultVal)
    {
        var win = new Window
        {
            Title = title,
            Width = 360,
            Height = 165,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            Owner = Window.GetWindow(this),
            ResizeMode = ResizeMode.NoResize,
            Background = new SolidColorBrush(Color.FromRgb(17, 24, 35)),
            Foreground = Brushes.White
        };
        var sp = new StackPanel { Margin = new Thickness(14) };
        sp.Children.Add(new TextBlock { Text = prompt, Foreground = Brushes.LightGray, Margin = new Thickness(0, 0, 0, 6) });
        var tb = new TextBox { Text = defaultVal, Background = new SolidColorBrush(Color.FromRgb(8, 12, 18)), Foreground = Brushes.White, Padding = new Thickness(7, 5, 7, 5) };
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
        return win.ShowDialog() == true ? tb.Text.Trim() : null;
    }
}
