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

    public bool IsEmpty => Item.ActionType == CartwallActionType.PlayMediaAsset && string.IsNullOrWhiteSpace(Item.FilePath);
    public bool IsLooping => Item.PlaybackBehavior == CartPlaybackBehavior.LoopUntilStopped;

    public string Label1
    {
        get
        {
            if (IsEmpty) return $"Slot {Item.SlotIndex + 1}";
            return string.IsNullOrWhiteSpace(Item.Label)
                ? (string.IsNullOrWhiteSpace(Item.MediaTitle) ? $"Slot {Item.SlotIndex + 1}" : Item.MediaTitle)
                : Item.Label;
        }
    }
    public string Label2 => IsEmpty ? "Click or drop audio here" : Item.DisplayLabel2;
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

    public string StateText => IsEmpty ? "EMPTY" : (IsLooping && !Item.IsPlaying ? "🔁 LOOP" : Item.StateLabel);
    public string TopRightBadge => IsDeleteMode ? "🗑 DEL" : (IsSwapSource ? "⇄ SWAP" : (Item.IsPlaying ? "MAIN" : (IsLooping ? $"🔁 {Item.ShortcutKey}" : Item.ShortcutKey)));
    public string ShortcutOrRoute => Item.IsPlaying ? Item.OutputRoute : Item.ShortcutKey;

    public string ButtonTooltip => IsEmpty
        ? $"Slot {Item.SlotIndex + 1} ({Item.ShortcutKey}) — Empty\n• Click to assign from Media Library or PC\n• Drag & drop an audio file or Library track here\n• Right-click for quick options"
        : $"{Label1}\nOriginal Library Asset: {(string.IsNullOrWhiteSpace(Item.MediaTitle) ? "None" : Item.MediaTitle)}\nAction: {Item.ActionType} • Output: {Item.OutputRoute} • Mode: {(IsLooping ? "Loop" : "One-Shot")}\n• Click: Play / Fade-Stop\n• Right-Click: Cue (PFL), Loop, Color, Assign, Configure, Clear\n• Drag & Drop: Drop audio here to replace, or drag pad to Stack/Playlist";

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
    private StudioStateStore? _store;
    private StudioServiceClient? _client;
    private List<CartwallPageDto> _pages = new();
    private List<CartWallItemDto> _buttons = new();
    private List<CartwallButtonVm> _buttonVms = new();
    private readonly HashSet<string> _inFlightCartIds = new(StringComparer.Ordinal);
    private IReadOnlyList<ActiveCartPlaybackDto> _liveActiveCarts = Array.Empty<ActiveCartPlaybackDto>();
    private Point _dragStartPoint;
    private CartWallItemDto? _dragSourceCart;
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

    /// <summary>
    /// Fires when the operator triggers right-click PFL/Cue on a Cartwall pad so the PFL deck opens and syncs.
    /// </summary>
    public event Func<string, string?, long, Task>? CueFileRequested;

    public BroadcastCartwallWidget()
    {
        InitializeComponent();
    }

    public void AttachStateStore(StudioStateStore store, string username = "STUDIO_OP")
    {
        if (_store != null)
        {
            _store.TelemetryChanged -= OnStoreTelemetryChanged;
            _store.SelectedLibraryAssetChanged -= OnStoreSelectedLibraryAssetChanged;
            _store.DomainStateChanged -= OnStoreDomainStateChanged;
            _store.OperatorSessionChanged -= OnStoreOperatorSessionChanged;
        }

        _store = store;
        AttachServiceClient(store.Client, store.CurrentRole, store.CurrentUsername);

        _store.TelemetryChanged += OnStoreTelemetryChanged;
        _store.SelectedLibraryAssetChanged += OnStoreSelectedLibraryAssetChanged;
        _store.DomainStateChanged += OnStoreDomainStateChanged;
        _store.OperatorSessionChanged += OnStoreOperatorSessionChanged;

        SetSelectedLibraryAsset(_store.SelectedLibraryAsset);
        if (_store.Telemetry != null)
            OnLiveTelemetryUpdated(_store.Telemetry);
    }

    private void OnStoreOperatorSessionChanged(string username, string _, UserRole role) =>
        Dispatcher.BeginInvoke(() =>
        {
            _currentUsername = username;
            _currentRole = role;
        });

    private void OnStoreTelemetryChanged(PlaybackTelemetryDto telemetry) =>
        Dispatcher.BeginInvoke(() => OnLiveTelemetryUpdated(telemetry));

    private void OnStoreSelectedLibraryAssetChanged(MediaItemDto? asset) =>
        Dispatcher.BeginInvoke(() => SetSelectedLibraryAsset(asset));

    private void OnStoreDomainStateChanged(DomainStateChangedDto change)
    {
        if (string.Equals(change.Domain, "cartwall", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(change.Domain, "reconnect", StringComparison.OrdinalIgnoreCase))
        {
            _ = Dispatcher.InvokeAsync(RefreshAsync);
        }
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
        RebuildCartwallTabs();
        RenderButtons();
    }

    private void RebuildCartwallTabs()
    {
        if (CartwallTabsPanel == null) return;
        CartwallTabsPanel.Children.Clear();

        for (int i = 0; i < _pages.Count; i++)
        {
            int idx = i;
            var page = _pages[i];
            bool isActive = i == _activePageIndex;

            var tabBtn = new Button
            {
                Content = page.Name,
                Padding = new Thickness(11, 3, 11, 3),
                Margin = new Thickness(0, 0, 5, 0),
                FontSize = 11,
                FontWeight = isActive ? FontWeights.Bold : FontWeights.SemiBold,
                Background = new SolidColorBrush(isActive ? Color.FromRgb(30, 136, 229) : Color.FromRgb(22, 32, 48)),
                BorderBrush = new SolidColorBrush(isActive ? Color.FromRgb(96, 165, 250) : Color.FromRgb(42, 58, 82)),
                BorderThickness = new Thickness(1),
                Foreground = isActive ? Brushes.White : new SolidColorBrush(Color.FromRgb(203, 213, 225)),
                Cursor = Cursors.Hand,
                ToolTip = $"Switch to Cartwall tab '{page.Name}' (Right-click to rename or delete)"
            };
            tabBtn.Click += async (_, _) =>
            {
                if (_activePageIndex == idx) return;
                _activePageIndex = idx;
                await LoadActivePageButtonsAsync();
            };
            tabBtn.MouseRightButtonUp += (_, e) =>
            {
                e.Handled = true;
                ShowCartwallTabContextMenu(tabBtn, page, idx);
            };
            CartwallTabsPanel.Children.Add(tabBtn);
        }
    }

    private void ShowCartwallTabContextMenu(Button target, CartwallPageDto page, int pageIndex)
    {
        if (_client == null) return;
        var menu = new ContextMenu
        {
            Background = new SolidColorBrush(Color.FromRgb(15, 23, 42)),
            Foreground = Brushes.White,
            BorderBrush = new SolidColorBrush(Color.FromRgb(51, 65, 85))
        };

        var rename = new MenuItem { Header = $"✎ Rename '{page.Name}'..." };
        rename.Click += async (_, _) =>
        {
            string? entered = PromptText("Rename Cartwall Tab", "Enter new tab name:", page.Name);
            if (string.IsNullOrWhiteSpace(entered)) return;
            var (ok, msg) = await _client.RenameCartwallPageAsync(page.Id, entered, _currentUsername, _currentRole);
            CartwallStatusText.Text = ok ? $"✔ {msg}" : $"⚠ {msg}";
            if (ok) await RefreshAsync();
        };
        menu.Items.Add(rename);

        if (_pages.Count > 1)
        {
            var delete = new MenuItem { Header = $"🗑 Delete '{page.Name}'" };
            delete.Click += async (_, _) =>
            {
                if (MessageBox.Show($"Delete Cartwall tab '{page.Name}' and its pad assignments?\n\nOriginal Media Library files will NOT be deleted.",
                        "Delete Cartwall Tab", MessageBoxButton.YesNo, MessageBoxImage.Warning) != MessageBoxResult.Yes)
                    return;
                var (ok, msg) = await _client.DeleteCartwallPageAsync(page.Id, _currentUsername, _currentRole);
                if (!ok)
                {
                    MessageBox.Show(msg, "Cannot Delete Tab", MessageBoxButton.OK, MessageBoxImage.Information);
                    return;
                }
                CartwallStatusText.Text = $"✔ {msg}";
                _activePageIndex = Math.Max(0, pageIndex - 1);
                await RefreshAsync();
            };
            menu.Items.Add(delete);
        }

        menu.PlacementTarget = target;
        menu.IsOpen = true;
    }

    private async void AddCartwallTabBtn_Click(object sender, RoutedEventArgs e)
    {
        if (_client == null) return;
        string? title = PromptText("New Cartwall Tab", "Enter a name for the new Cartwall tab:", $"Cartwall {_pages.Count + 1}");
        if (string.IsNullOrWhiteSpace(title)) return;

        var (ok, msg, created) = await _client.CreateCartwallPageAsync(title, "", _currentUsername, _currentRole);
        if (!ok || created == null)
        {
            CartwallStatusText.Text = $"⚠ {msg}";
            return;
        }

        _pages = await _client.GetCartwallPagesAsync();
        _activePageIndex = Math.Max(0, _pages.FindIndex(p => p.Id == created.Id));
        CartwallStatusText.Text = $"✔ Added Cartwall tab '{created.Name}' with 8 ready-to-use pads.";
        await LoadActivePageButtonsAsync();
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
        var res = await _client.StopAllCartsWithResultAsync();
        CartwallStatusText.Text = res.Ok
            ? "Stopped all Cartwall audio channels (On-Air deck unaffected)."
            : $"⚠ Stop All failed: {res.Message}";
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
            await InvokeWorkflowAsync(item.ActionTarget);
            return;
        }

        // Action A: Play Media Asset (or Quick-Assign if empty, or Fade/Stop if already playing)
        if (string.IsNullOrWhiteSpace(item.FilePath))
        {
            await OpenQuickAssignDialogAsync(item);
            return;
        }
        if (item.IsMissing || !File.Exists(item.FilePath))
        {
            CartwallStatusText.Text = $"⚠ Audio file missing for '{vm.Label1}' — right-click to reassign.";
            return;
        }

        if (!_inFlightCartIds.Add(item.Id)) return;
        try
        {
            if (item.IsPlaying)
            {
                var res = await _client.StopCartWithResultAsync(item.Id, item.FadeOutMs);
                CartwallStatusText.Text = res.Ok
                    ? $"Fading out '{vm.Label1}' ({item.FadeOutMs} ms)..."
                    : $"⚠ Stop failed: {res.Message}";
            }
            else
            {
                var res = await _client.TriggerCartWithResultAsync(item.Id, item.BankNumber);
                CartwallStatusText.Text = res.Ok
                    ? $"Triggered '{vm.Label1}' on {item.OutputRoute}."
                    : $"⚠ Trigger failed: {res.Message}";
            }
        }
        finally
        {
            _inFlightCartIds.Remove(item.Id);
        }
    }

    /// <summary>
    /// Fires or stops a Cartwall pad on the currently visible page via F1–F8 keyboard shortcuts.
    /// </summary>
    public async Task<bool> TriggerByHotkeySlotAsync(int oneBasedSlot, bool playOnlyOneAtATime = false)
    {
        if (_client == null || _buttons.Count == 0) return false;
        string key = $"F{oneBasedSlot}";
        var ordered = _buttons.OrderBy(b => b.SlotIndex).ToList();
        var item = ordered.FirstOrDefault(b => string.Equals(b.ShortcutKey, key, StringComparison.OrdinalIgnoreCase))
                   ?? (oneBasedSlot - 1 < ordered.Count ? ordered[oneBasedSlot - 1] : null);

        if (item == null || string.IsNullOrWhiteSpace(item.FilePath) || !File.Exists(item.FilePath))
            return false;

        if (!_inFlightCartIds.Add(item.Id)) return true;
        try
        {
            bool isPlaying = _liveActiveCarts.Any(a => a.CartId == item.Id);
            if (isPlaying)
            {
                var res = await _client.StopCartWithResultAsync(item.Id, item.FadeOutMs);
                CartwallStatusText.Text = res.Ok ? $"[{key}] Fading out '{item.Label}'..." : $"⚠ [{key}] Stop failed: {res.Message}";
            }
            else
            {
                if (playOnlyOneAtATime)
                    await _client.StopAllCartsWithResultAsync();
                var res = await _client.TriggerCartWithResultAsync(item.Id, item.BankNumber);
                CartwallStatusText.Text = res.Ok ? $"[{key}] Triggered '{item.Label}' on {item.OutputRoute}." : $"⚠ [{key}] Trigger failed: {res.Message}";
            }
            return true;
        }
        finally
        {
            _inFlightCartIds.Remove(item.Id);
        }
    }

    internal async Task InvokeWorkflowAsync(string? actionTarget)
    {
        if (WorkflowRequested != null && !string.IsNullOrWhiteSpace(actionTarget))
        {
            await WorkflowRequested.Invoke(actionTarget);
            CartwallStatusText.Text = $"Executed workflow: {actionTarget}";
        }
    }

    internal async Task CueCartItemAsync(CartWallItemDto item, string displayLabel)
    {
        if (_client == null) return;
        if (CueFileRequested != null)
        {
            await CueFileRequested.Invoke(item.FilePath, item.Label, item.DurationMs);
            CartwallStatusText.Text = $"🎧 Prelistening '{displayLabel}' on PFL / Cue headphones.";
        }
        else
        {
            var res = await _client.StartPrelistenFileWithResultAsync(item.FilePath, item.Label, item.DurationMs);
            CartwallStatusText.Text = res.Ok
                ? $"🎧 Prelistening '{displayLabel}' on PFL / Cue headphones."
                : $"⚠ Prelisten failed: {res.Message}";
        }
    }

    // ================= RIGHT-CLICK CONTEXT MENU (EFFORTLESS 1-CLICK MANAGEMENT) =================
    private void CartButton_RightClick(object sender, MouseButtonEventArgs e)
    {
        if (_client == null || sender is not Button btn || btn.Tag is not CartwallButtonVm vm) return;
        e.Handled = true;
        var item = vm.Item;
        bool hasAudio = !string.IsNullOrWhiteSpace(item.FilePath) && File.Exists(item.FilePath);

        var menu = new ContextMenu
        {
            Background = new SolidColorBrush(Color.FromRgb(15, 23, 42)),
            Foreground = Brushes.White,
            BorderBrush = new SolidColorBrush(Color.FromRgb(51, 65, 85))
        };

        if (hasAudio)
        {
            var playStop = new MenuItem { Header = item.IsPlaying ? "■ Stop / Fade Out" : "▶ Play Now (On-Air)" };
            playStop.Click += async (_, _) =>
            {
                if (item.IsPlaying)
                {
                    var res = await _client.StopCartWithResultAsync(item.Id, item.FadeOutMs);
                    CartwallStatusText.Text = res.Ok ? $"Fading out '{vm.Label1}'..." : $"⚠ Stop failed: {res.Message}";
                }
                else
                {
                    var res = await _client.TriggerCartWithResultAsync(item.Id, item.BankNumber);
                    CartwallStatusText.Text = res.Ok ? $"Triggered '{vm.Label1}' on {item.OutputRoute}." : $"⚠ Trigger failed: {res.Message}";
                }
            };
            menu.Items.Add(playStop);

            var pfl = new MenuItem { Header = "🎧 Cue / Prelisten (PFL Headphones)" };
            pfl.Click += async (_, _) => await CueCartItemAsync(item, vm.Label1);
            menu.Items.Add(pfl);

            var loop = new MenuItem
            {
                Header = "🔁 Loop Until Stopped",
                IsCheckable = true,
                IsChecked = item.PlaybackBehavior == CartPlaybackBehavior.LoopUntilStopped
            };
            loop.Click += async (_, _) =>
            {
                var nextMode = item.PlaybackBehavior == CartPlaybackBehavior.LoopUntilStopped
                    ? CartPlaybackBehavior.RestartOnTrigger
                    : CartPlaybackBehavior.LoopUntilStopped;
                await _client.SaveCartAsync(item with { PlaybackBehavior = nextMode });
                CartwallStatusText.Text = nextMode == CartPlaybackBehavior.LoopUntilStopped
                    ? $"🔁 Enabled Loop mode on '{vm.Label1}'."
                    : $"Disabled Loop mode on '{vm.Label1}'.";
                await LoadActivePageButtonsAsync();
            };
            menu.Items.Add(loop);
            menu.Items.Add(new Separator());
        }

        var assignLib = new MenuItem { Header = "📂 Assign from Media Library..." };
        assignLib.Click += async (_, _) => await OpenQuickAssignDialogAsync(item);
        menu.Items.Add(assignLib);

        var browseFile = new MenuItem { Header = "🎵 Browse Audio File from Computer..." };
        browseFile.Click += async (_, _) => await BrowseAndAssignAudioFileAsync(item);
        menu.Items.Add(browseFile);

        var colorMenu = new MenuItem { Header = "🎨 Quick Pad Color" };
        (string Name, string Hex)[] swatches =
        {
            ("Broadcast Blue", "#1E40AF"),
            ("Studio Emerald", "#15803D"),
            ("Royal Purple", "#7E22CE"),
            ("Studio Cyan", "#0E7490"),
            ("Broadcast Amber", "#B45309"),
            ("Alert Crimson", "#B91C1C"),
            ("Dark Slate", "#1E293B")
        };
        foreach (var (name, hex) in swatches)
        {
            var cItem = new MenuItem { Header = name };
            cItem.Click += async (_, _) =>
            {
                await _client.SaveCartAsync(item with { ColorHex = hex });
                await LoadActivePageButtonsAsync();
            };
            colorMenu.Items.Add(cItem);
        }
        menu.Items.Add(colorMenu);

        var config = new MenuItem { Header = "⚙ Configure Labels / Action / Fade..." };
        config.Click += async (_, _) => await OpenButtonConfigurationDialogAsync(item);
        menu.Items.Add(config);

        if (hasAudio)
        {
            menu.Items.Add(new Separator());
            var clear = new MenuItem { Header = "✕ Clear Pad Assignment" };
            clear.Click += async (_, _) =>
            {
                if (item.IsPlaying) await _client.StopCartAsync(item.Id, 0);
                var cleared = item with
                {
                    Label = $"Slot {item.SlotIndex + 1}",
                    DisplayLabel2 = string.Empty,
                    DisplayLabel3 = string.Empty,
                    DisplayLabel4 = string.Empty,
                    MediaId = null,
                    MediaTitle = string.Empty,
                    FilePath = string.Empty,
                    DurationMs = 0,
                    ColorHex = "#1E293B"
                };
                await _client.SaveCartAsync(cleared);
                CartwallStatusText.Text = $"Cleared Slot {item.SlotIndex + 1} (Library audio preserved).";
                await LoadActivePageButtonsAsync();
            };
            menu.Items.Add(clear);
        }

        menu.PlacementTarget = btn;
        menu.IsOpen = true;
    }

    // ================= DRAG & DROP (FILES, LIBRARY ASSETS, PAD SWAP, DRAG TO STACK/PLAYLIST) =================
    private void CartButton_PreviewMouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        _dragStartPoint = e.GetPosition(null);
        _dragSourceCart = (sender as Button)?.Tag is CartwallButtonVm vm ? vm.Item : null;
    }

    private void CartButton_MouseMove(object sender, MouseEventArgs e)
    {
        if (e.LeftButton != MouseButtonState.Pressed || _dragSourceCart == null || sender is not DependencyObject source)
            return;

        Point pos = e.GetPosition(null);
        if (Math.Abs(pos.X - _dragStartPoint.X) < SystemParameters.MinimumHorizontalDragDistance * 2 &&
            Math.Abs(pos.Y - _dragStartPoint.Y) < SystemParameters.MinimumVerticalDragDistance * 2)
            return;

        var cart = _dragSourceCart;
        _dragSourceCart = null;

        var data = new DataObject();
        data.SetData("KrystalCartwallSlot", cart);
        if (!string.IsNullOrWhiteSpace(cart.MediaId) && !string.IsNullOrWhiteSpace(cart.FilePath))
        {
            data.SetData(typeof(MediaItemDto), new MediaItemDto
            {
                Id = cart.MediaId,
                Title = string.IsNullOrWhiteSpace(cart.MediaTitle) ? cart.Label : cart.MediaTitle,
                Artist = cart.DisplayLabel2,
                FilePath = cart.FilePath,
                DurationMs = cart.DurationMs
            });
        }

        DragDrop.DoDragDrop(source, data, DragDropEffects.Copy | DragDropEffects.Move);
    }

    private void CartButton_DragOver(object sender, DragEventArgs e)
    {
        if (e.Data.GetDataPresent(typeof(MediaItemDto)) ||
            e.Data.GetDataPresent(DataFormats.FileDrop) ||
            e.Data.GetDataPresent("KrystalCartwallSlot"))
        {
            e.Effects = e.Data.GetDataPresent("KrystalCartwallSlot") ? DragDropEffects.Move : DragDropEffects.Copy;
            e.Handled = true;
        }
        else
        {
            e.Effects = DragDropEffects.None;
        }
    }

    private async void CartButton_Drop(object sender, DragEventArgs e)
    {
        if (_client == null || sender is not Button btn || btn.Tag is not CartwallButtonVm targetVm) return;
        var targetSlot = targetVm.Item;

        // 1. Swap two Cartwall pads by dragging one onto another
        if (e.Data.GetDataPresent("KrystalCartwallSlot") && e.Data.GetData("KrystalCartwallSlot") is CartWallItemDto sourceCart)
        {
            if (sourceCart.Id == targetSlot.Id) return;
            var (ok, msg) = await _client.SwapCartwallButtonsAsync(targetSlot.BankNumber, sourceCart.SlotIndex, targetSlot.SlotIndex, _currentUsername);
            CartwallStatusText.Text = ok ? $"⇄ Swapped Slot {sourceCart.SlotIndex + 1} and Slot {targetSlot.SlotIndex + 1}." : $"⚠ {msg}";
            if (ok) await LoadActivePageButtonsAsync();
            e.Handled = true;
            return;
        }

        // 2a. Multi-item drop from Universal Media Browser onto consecutive Cartwall pads
        if (e.Data.GetDataPresent(typeof(List<MediaItemDto>)) && e.Data.GetData(typeof(List<MediaItemDto>)) is List<MediaItemDto> mediaBatch && mediaBatch.Count > 0)
        {
            var orderedSlots = _buttons.OrderBy(b => b.SlotIndex).ToList();
            int startIdx = orderedSlots.FindIndex(b => b.Id == targetSlot.Id);
            if (startIdx >= 0)
            {
                int assigned = 0;
                for (int i = 0; i < mediaBatch.Count && (startIdx + i) < orderedSlots.Count; i++)
                {
                    await AssignLibraryAssetToSlotAsync(orderedSlots[startIdx + i], mediaBatch[i], reloadAfter: false);
                    assigned++;
                }
                if (assigned > 0)
                {
                    CartwallStatusText.Text = $"✔ Assigned {assigned} track(s) to consecutive Cartwall slots starting at [{targetSlot.ShortcutKey}].";
                    await LoadActivePageButtonsAsync();
                }
            }
            e.Handled = true;
            return;
        }

        // 2b. Drop a single Media Library track directly onto a Cartwall pad
        if (e.Data.GetDataPresent(typeof(MediaItemDto)) && e.Data.GetData(typeof(MediaItemDto)) is MediaItemDto media)
        {
            await AssignLibraryAssetToSlotAsync(targetSlot, media);
            e.Handled = true;
            return;
        }

        // 3. Drop one or more audio files from Windows Explorer directly onto Cartwall pad(s)
        if (e.Data.GetDataPresent(DataFormats.FileDrop) && e.Data.GetData(DataFormats.FileDrop) is string[] droppedFiles)
        {
            string[] audioExts = { ".mp3", ".wav", ".flac", ".ogg", ".aac", ".m4a", ".wma" };
            var validFiles = droppedFiles.Where(f => File.Exists(f) && audioExts.Contains(Path.GetExtension(f).ToLowerInvariant())).ToList();
            if (validFiles.Count == 0) return;

            var orderedSlots = _buttons.OrderBy(b => b.SlotIndex).ToList();
            int startIdx = orderedSlots.FindIndex(b => b.Id == targetSlot.Id);
            if (startIdx < 0) return;

            int assigned = 0;
            for (int i = 0; i < validFiles.Count && (startIdx + i) < orderedSlots.Count; i++)
            {
                var imported = await ImportAudioFileToLibraryAsync(validFiles[i]);
                if (imported != null)
                {
                    await AssignLibraryAssetToSlotAsync(orderedSlots[startIdx + i], imported, reloadAfter: false);
                    assigned++;
                }
            }

            if (assigned > 0)
            {
                CartwallStatusText.Text = $"✔ Assigned {assigned} audio file(s) via drag-and-drop.";
                await LoadActivePageButtonsAsync();
            }
            e.Handled = true;
        }
    }

    internal async Task<MediaItemDto?> ImportAudioFileToLibraryAsync(string filePath)
    {
        if (_client == null || !File.Exists(filePath)) return null;
        string name = Path.GetFileNameWithoutExtension(filePath);
        string artist = "Jingle / SFX";
        string title = name;
        int dash = name.IndexOf(" - ", StringComparison.Ordinal);
        if (dash > 0)
        {
            artist = name[..dash].Trim();
            title = name[(dash + 3)..].Trim();
        }

        // Resolve the Jingles category dynamically (fallback CategoryId = 3; never 2 which is Advertisements)
        int jinglesCategoryId = 3;
        string jinglesCategoryName = "Jingles";
        try
        {
            var cats = await _client.GetMediaCategoriesAsync();
            var match = cats.FirstOrDefault(c => string.Equals(c.Name, "Jingles", StringComparison.OrdinalIgnoreCase) ||
                                                 string.Equals(c.Code, "JNG", StringComparison.OrdinalIgnoreCase));
            if (match != null && match.Id > 0)
            {
                jinglesCategoryId = match.Id;
                jinglesCategoryName = match.Name;
            }
        }
        catch { }

        var res = await _client.ImportMediaWithOutcomeAsync(StudioUiHelpers.BuildMediaDtoFromFilePath(filePath, jinglesCategoryId, jinglesCategoryName) with
        {
            Title = title,
            Artist = artist,
            CategoryColorHex = "#1E40AF"
        });
        if (!res.Ok || res.Data == null || !res.Data.Ok || res.Data.Asset == null)
        {
            CartwallStatusText.Text = $"⚠ Import failed: {res.Data?.Message ?? res.Message}";
            return null;
        }
        if (_store != null)
            await _store.RefreshMediaAsync();
        return res.Data.Asset;
    }

    private async Task BrowseAndAssignAudioFileAsync(CartWallItemDto slot)
    {
        var dlg = new Microsoft.Win32.OpenFileDialog
        {
            Title = $"Select Audio File for Cartwall Slot {slot.SlotIndex + 1} ({slot.ShortcutKey})",
            Filter = StudioUiHelpers.AudioFileDialogFilter
        };
        if (dlg.ShowDialog() != true) return;

        var imported = await ImportAudioFileToLibraryAsync(dlg.FileName);
        if (imported != null)
            await AssignLibraryAssetToSlotAsync(slot, imported);
    }

    private async Task OpenQuickAssignDialogAsync(CartWallItemDto slot)
    {
        if (_client == null) return;

        var win = new Window
        {
            Title = $"Universal Media Browser — Assign to Cartwall Slot {slot.SlotIndex + 1} ({slot.ShortcutKey})",
            Width = 840,
            Height = 560,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            Owner = Window.GetWindow(this),
            Background = new SolidColorBrush(Color.FromRgb(11, 17, 28)),
            Foreground = Brushes.White
        };

        var root = new Grid { Margin = new Thickness(12) };
        root.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });

        var browser = new BroadcastMediaBrowserControl();
        if (_store != null)
            browser.AttachStateStore(_store);
        browser.ConfigurePickerMode(
            isPickerMode: true,
            defaultCategoryFilterId: null,
            defaultImportCategoryId: 3,
            headerLabel: $"CARTWALL ASSIGN — SLOT {slot.SlotIndex + 1} ({slot.ShortcutKey})");
        browser.CueAssetRequested += async asset =>
        {
            if (CueFileRequested != null && !string.IsNullOrWhiteSpace(asset.FilePath))
                await CueFileRequested.Invoke(asset.FilePath, asset.Title, asset.DurationMs);
        };
        Grid.SetRow(browser, 0);

        IReadOnlyList<MediaItemDto>? chosenBatch = null;
        browser.AssetsActivatedRequested += assets =>
        {
            if (assets.Count > 0)
            {
                chosenBatch = assets;
                win.DialogResult = true;
                win.Close();
            }
            return Task.CompletedTask;
        };

        var footer = new DockPanel { Margin = new Thickness(0, 8, 0, 0) };
        var btns = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right };
        DockPanel.SetDock(btns, Dock.Right);

        var assignBtn = new Button { Content = "✔ Assign Selected to Pad(s)", Padding = new Thickness(14, 6, 14, 6), Margin = new Thickness(0, 0, 8, 0), Background = new SolidColorBrush(Color.FromRgb(30, 136, 229)), Foreground = Brushes.White, IsDefault = true };
        var cancelBtn = new Button { Content = "Cancel", Padding = new Thickness(12, 6, 12, 6), IsCancel = true, Background = new SolidColorBrush(Color.FromRgb(30, 41, 59)), Foreground = Brushes.White };
        assignBtn.Click += (_, _) =>
        {
            var sel = browser.SelectedAssetsOrdered;
            if (sel.Count > 0)
            {
                chosenBatch = sel;
                win.DialogResult = true;
                win.Close();
            }
        };
        btns.Children.Add(assignBtn);
        btns.Children.Add(cancelBtn);

        footer.Children.Add(btns);
        footer.Children.Add(new TextBlock
        {
            Text = "Tip: Select 1 track for this slot, or multiple tracks to fill consecutive Cartwall slots cleanly.",
            Foreground = new SolidColorBrush(Color.FromRgb(148, 163, 184)),
            FontSize = 11,
            VerticalAlignment = VerticalAlignment.Center
        });
        Grid.SetRow(footer, 1);

        root.Children.Add(browser);
        root.Children.Add(footer);
        win.Content = root;
        win.Loaded += (_, _) => browser.FocusSearchBox();

        if (win.ShowDialog() == true && chosenBatch != null && chosenBatch.Count > 0)
        {
            var orderedSlots = _buttons.OrderBy(b => b.SlotIndex).ToList();
            int startIdx = orderedSlots.FindIndex(b => b.Id == slot.Id);
            if (startIdx >= 0)
            {
                int assigned = 0;
                for (int i = 0; i < chosenBatch.Count && (startIdx + i) < orderedSlots.Count; i++)
                {
                    await AssignLibraryAssetToSlotAsync(orderedSlots[startIdx + i], chosenBatch[i], reloadAfter: false);
                    assigned++;
                }
                CartwallStatusText.Text = assigned == 1
                    ? $"✔ Assigned '{chosenBatch[0].Title}' to [{slot.ShortcutKey}]."
                    : $"✔ Assigned {assigned} track(s) starting at [{slot.ShortcutKey}].";
                await LoadActivePageButtonsAsync();
            }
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

    internal IReadOnlyList<CartWallItemDto> GetButtonsForTesting() => _buttons.ToList();

    internal async Task AssignLibraryAssetToSlotAsync(CartWallItemDto slot, MediaItemDto asset, bool reloadAfter = true)
    {
        if (_client == null) return;
        if (asset.IsMissing || !File.Exists(asset.FilePath))
        {
            MessageBox.Show("Cannot assign missing or unavailable audio file.", "Media Unavailable", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }
        var updated = slot with
        {
            Label = asset.Title,
            DisplayLabel2 = asset.Artist,
            DisplayLabel3 = asset.CategoryName,
            MediaId = asset.Id,
            MediaTitle = asset.Title,
            FilePath = asset.FilePath,
            DurationMs = asset.DurationMs,
            ColorHex = string.IsNullOrWhiteSpace(asset.CategoryColorHex) || asset.CategoryColorHex == "#1E293B" ? "#1E40AF" : asset.CategoryColorHex
        };
        await _client.SaveCartAsync(updated);
        CartwallStatusText.Text = $"✔ Assigned '{asset.Title}' to Slot {slot.SlotIndex + 1} ({slot.ShortcutKey}).";
        if (reloadAfter) await LoadActivePageButtonsAsync();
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

        var swatchRow = new WrapPanel { Margin = new Thickness(0, 2, 0, 8) };
        string[] quickSwatches = { "#1E40AF", "#15803D", "#7E22CE", "#0E7490", "#B45309", "#B91C1C", "#1E293B" };
        foreach (var hex in quickSwatches)
        {
            var swBtn = new Button
            {
                Width = 28,
                Height = 22,
                Margin = new Thickness(0, 0, 6, 4),
                Background = new SolidColorBrush((Color)ColorConverter.ConvertFromString(hex)),
                BorderBrush = new SolidColorBrush(Color.FromRgb(148, 163, 184)),
                BorderThickness = new Thickness(1),
                Cursor = Cursors.Hand,
                ToolTip = hex
            };
            swBtn.Click += (_, _) => { bgHex = hex; UpdatePreview(); };
            swatchRow.Children.Add(swBtn);
        }

        styleSp.Children.Add(previewBorder);
        styleSp.Children.Add(new TextBlock { Text = "Quick Studio Pad Colours:", Foreground = Brushes.LightGray, FontSize = 11, Margin = new Thickness(0, 0, 0, 3) });
        styleSp.Children.Add(swatchRow);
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
