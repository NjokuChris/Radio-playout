using System.Collections;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Shapes;
using System.Windows.Threading;
using Microsoft.Win32;
using KrystalPlayout.Shared;

namespace KrystalPlayout.Desktop.Controls;

public partial class BroadcastMediaBrowserControl : UserControl
{
    private StudioServiceClient? _client;
    private StudioStateStore? _store;
    private readonly DispatcherTimer _searchDebounceTimer;
    private List<MediaCategoryDto> _categories = new();
    private List<LibraryTileVm> _currentRows = new();
    private readonly List<string> _orderedSelectionIds = new();
    private string _sortBy = "title";
    private bool _sortDescending;
    private int _currentPage = 1;
    private int _totalPages = 1;
    private const int DefaultPageSize = 48;
    private bool _showTiles = true;
    private bool _isPickerMode;
    private bool _isCompactEmbedded;
    private bool _syncingSelection;
    private int? _pendingDefaultCategoryFilterId;
    private int? _pendingDefaultImportCategoryId;
    private UserRole _currentRole = UserRole.Administrator;
    private string _currentUsername = "STUDIO_OP";
    private Point _dragStartPoint;
    private List<MediaItemDto>? _dragCandidateAssets;

    public IReadOnlyList<MediaItemDto> SelectedAssetsOrdered
    {
        get
        {
            var lookup = _currentRows.ToDictionary(r => r.Media.Id, r => r.Media, StringComparer.Ordinal);
            return _orderedSelectionIds.Where(lookup.ContainsKey).Select(id => lookup[id]).ToList();
        }
    }

    public MediaItemDto? PrimarySelectedAsset => SelectedAssetsOrdered.FirstOrDefault();

    public bool IsTileView => _showTiles;

    public event Action<IReadOnlyList<MediaItemDto>>? SelectedAssetsChanged;
    public event Action<MediaItemDto?>? PrimarySelectedAssetChanged;
    public event Func<MediaItemDto, Task>? CueAssetRequested;
    public event Func<IReadOnlyList<MediaItemDto>, Task>? AssetsActivatedRequested;
    public event Func<IReadOnlyList<MediaItemDto>, Task>? AddToSelectedPlaylistRequested;
    public event Action<string>? StatusMessageChanged;
    public event Action? LibraryMutated;
    public event Func<MediaAssetType, Task>? OpenNewInAudioEditorRequested;
    public event Func<MediaItemDto, Task>? OpenFullEditInAudioEditorRequested;

    public BroadcastMediaBrowserControl()
    {
        InitializeComponent();

        _searchDebounceTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(180) };
        _searchDebounceTimer.Tick += async (_, _) =>
        {
            _searchDebounceTimer.Stop();
            _currentPage = 1;
            await ExecuteSearchAsync();
        };
    }

    public void AttachStateStore(StudioStateStore store)
    {
        _store = store;
        _client = store.Client;
        _currentRole = store.CurrentRole;
        _currentUsername = store.CurrentUsername;
        StationIdentityLabel.Text = string.IsNullOrWhiteSpace(store.StationName) ? "KRYSTAL 99.5 FM" : store.StationName.ToUpperInvariant();

        store.OperatorSessionChanged -= OnOperatorSessionChanged;
        store.OperatorSessionChanged += OnOperatorSessionChanged;
        store.MediaLibraryChanged -= OnStoreMediaLibraryChanged;
        store.MediaLibraryChanged += OnStoreMediaLibraryChanged;

        _ = RefreshAsync();
    }

    private void OnOperatorSessionChanged(string username, string displayName, UserRole role)
    {
        _currentUsername = username;
        _currentRole = role;
        Dispatcher.BeginInvoke(() => ApplyRolePermissions());
    }

    private void OnStoreMediaLibraryChanged(IReadOnlyList<MediaItemDto> items)
    {
        if (!Dispatcher.CheckAccess())
        {
            Dispatcher.BeginInvoke(() => OnStoreMediaLibraryChanged(items));
            return;
        }
        _ = ExecuteSearchAsync();
    }

    public void ConfigurePickerMode(
        bool isPickerMode,
        int? defaultCategoryFilterId = null,
        int? defaultImportCategoryId = null,
        string? headerLabel = null,
        bool compactEmbedded = false)
    {
        _isPickerMode = isPickerMode;
        _isCompactEmbedded = compactEmbedded;
        _pendingDefaultCategoryFilterId = defaultCategoryFilterId;
        _pendingDefaultImportCategoryId = defaultImportCategoryId;
        if (!string.IsNullOrWhiteSpace(headerLabel))
            BrowserHeaderTitle.Text = headerLabel;

        BrowserHeaderBar.Visibility = compactEmbedded ? Visibility.Collapsed : Visibility.Visible;
        ImportSortBar.Visibility = compactEmbedded ? Visibility.Collapsed : Visibility.Visible;
        FooterMgmtBar.Visibility = compactEmbedded ? Visibility.Collapsed : Visibility.Visible;
        CompactToolsPanel.Visibility = compactEmbedded ? Visibility.Visible : Visibility.Collapsed;
        CategoryFilterCombo.Width = compactEmbedded ? 108 : 148;
        ClearSearchBtn.Content = compactEmbedded ? "✕" : "✕ Clear";

        StandardDestinationPanel.Visibility = (isPickerMode || compactEmbedded) ? Visibility.Collapsed : Visibility.Visible;
        if (compactEmbedded)
            SelectedAssetBanner.Visibility = Visibility.Collapsed;

        ManagementActionsPanel.Visibility = isPickerMode ? Visibility.Collapsed : Visibility.Visible;
        CtxPlayNowItem.Visibility = isPickerMode ? Visibility.Collapsed : Visibility.Visible;
        CtxFullEditItem.Visibility = isPickerMode ? Visibility.Collapsed : Visibility.Visible;
        CtxQuickEditItem.Visibility = isPickerMode ? Visibility.Collapsed : Visibility.Visible;
        CtxAddNextItem.Visibility = isPickerMode ? Visibility.Collapsed : Visibility.Visible;
        CtxAddEndItem.Visibility = isPickerMode ? Visibility.Collapsed : Visibility.Visible;
        CtxAddPlaylistItem.Visibility = isPickerMode ? Visibility.Collapsed : Visibility.Visible;

        if (_categories.Count > 0)
            ApplyCategoryComboSelections();
    }

    private void ImportDropdownBtn_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button anchor) return;
        var (catId, catName) = GetSelectedImportCategory();
        var menu = new ContextMenu
        {
            PlacementTarget = anchor,
            Placement = System.Windows.Controls.Primitives.PlacementMode.Bottom,
            Background = new SolidColorBrush(Color.FromRgb(15, 23, 42)),
            Foreground = Brushes.White,
            BorderBrush = new SolidColorBrush(Color.FromRgb(51, 65, 85))
        };

        var filesItem = new MenuItem { Header = $"🎵  Import Audio Files (as {catName})..." };
        filesItem.Click += (_, _) => ImportFilesBtn_Click(sender, e);

        var folderItem = new MenuItem { Header = $"📁  Import Folder & Subfolders (as {catName})..." };
        folderItem.Click += (_, _) => ImportFolderBtn_Click(sender, e);

        menu.Items.Add(filesItem);
        menu.Items.Add(folderItem);
        anchor.ContextMenu = menu;
        menu.IsOpen = true;
    }

    private void CompactViewSwitchBtn_Click(object sender, RoutedEventArgs e)
    {
        SetViewMode(!_showTiles);
        CompactViewSwitchBtn.Content = _showTiles ? "▤ Table" : "⊞ Tiles";
    }

    public void SetViewMode(bool showTiles)
    {
        _showTiles = showTiles;
        AssetTilesListBox.Visibility = showTiles ? Visibility.Visible : Visibility.Collapsed;
        AssetTableDataGrid.Visibility = showTiles ? Visibility.Collapsed : Visibility.Visible;

        ViewTilesBtn.Background = new SolidColorBrush(showTiles ? Color.FromRgb(30, 136, 229) : Color.FromRgb(22, 32, 48));
        ViewTilesBtn.Foreground = showTiles ? Brushes.White : new SolidColorBrush(Color.FromRgb(203, 213, 225));
        ViewTableBtn.Background = new SolidColorBrush(showTiles ? Color.FromRgb(22, 32, 48) : Color.FromRgb(30, 136, 229));
        ViewTableBtn.Foreground = showTiles ? new SolidColorBrush(Color.FromRgb(203, 213, 225)) : Brushes.White;

        SyncSelectionToActiveView();
    }

    public void FocusSearchBox()
    {
        SearchInputBox.Focus();
        SearchInputBox.SelectAll();
    }

    public (int CategoryId, string CategoryName) GetSelectedImportCategory()
    {
        if (ImportCategoryCombo.SelectedItem is MediaCategoryDto cat && cat.Id > 0)
            return (cat.Id, cat.Name);
        return ((int)MediaCategoryType.Music, "Music");
    }

    public void OpenWaveformEditorForAsset(MediaItemDto asset)
    {
        SelectSingleAsset(asset);
        QuickEditBtn_Click(this, new RoutedEventArgs());
    }

    private void ApplyRolePermissions()
    {
        DeleteAssetBtn.IsEnabled = PrimarySelectedAsset != null && _currentRole is UserRole.Administrator or UserRole.StationManager;
    }

    public async Task RefreshAsync()
    {
        if (_client == null) return;
        StationIdentityLabel.Text = _store != null && !string.IsNullOrWhiteSpace(_store.StationName)
            ? _store.StationName.ToUpperInvariant()
            : StationIdentityLabel.Text;

        if (_categories.Count == 0)
        {
            _categories = await _client.GetMediaCategoriesAsync();
            PopulateCategoryCombos();
        }
        await ExecuteSearchAsync();
    }

    private void PopulateCategoryCombos()
    {
        var filterItems = new List<MediaCategoryDto>
        {
            new() { Id = 0, Code = "ALL", Name = "All Categories" }
        };
        filterItems.AddRange(_categories);
        CategoryFilterCombo.ItemsSource = filterItems;
        CategoryFilterCombo.DisplayMemberPath = "Name";

        ImportCategoryCombo.ItemsSource = _categories;
        ImportCategoryCombo.DisplayMemberPath = "Name";

        ApplyCategoryComboSelections();
    }

    private void ApplyCategoryComboSelections()
    {
        if (CategoryFilterCombo.ItemsSource is IEnumerable<MediaCategoryDto> filterItems)
        {
            var filterTarget = _pendingDefaultCategoryFilterId.HasValue
                ? filterItems.FirstOrDefault(c => c.Id == _pendingDefaultCategoryFilterId.Value)
                : filterItems.FirstOrDefault(c => c.Id == 0);
            CategoryFilterCombo.SelectedItem = filterTarget ?? filterItems.FirstOrDefault();
            _pendingDefaultCategoryFilterId = null;
        }

        if (_categories.Count > 0)
        {
            var importTarget = _pendingDefaultImportCategoryId.HasValue
                ? _categories.FirstOrDefault(c => c.Id == _pendingDefaultImportCategoryId.Value)
                : _categories.FirstOrDefault(c => c.Id == (int)MediaCategoryType.Music);
            ImportCategoryCombo.SelectedItem = importTarget ?? _categories[0];
            _pendingDefaultImportCategoryId = null;
        }
    }

    private string? BuildEffectiveSearchQuery()
    {
        string rawSearch = SearchInputBox.Text.Trim();
        var selectedFilterCat = CategoryFilterCombo.SelectedItem as MediaCategoryDto;
        if (selectedFilterCat != null && selectedFilterCat.Id > 0 && !string.IsNullOrWhiteSpace(selectedFilterCat.Code))
        {
            // Only prepend category prefix if user has not already entered an explicit CAT/... prefix
            if (!rawSearch.Contains('/'))
                return string.IsNullOrEmpty(rawSearch)
                    ? $"{selectedFilterCat.Code}/"
                    : $"{selectedFilterCat.Code}/{rawSearch}";
        }
        return string.IsNullOrWhiteSpace(rawSearch) ? null : rawSearch;
    }

    private async Task ExecuteSearchAsync()
    {
        if (_client == null) return;
        int pageSize = ShowAllToggleBtn.IsChecked == true ? 120 : DefaultPageSize;
        string? query = BuildEffectiveSearchQuery();
        LibrarySearchResultDto data;
        try
        {
            data = await _client.SearchMediaLibraryPagedAsync(query, _sortBy, _sortDescending, _currentPage, pageSize);
        }
        catch (Exception ex)
        {
            SetStatus($"⚠ Search failed: {ex.Message}");
            return;
        }
        if (!string.IsNullOrWhiteSpace(data.ValidationMessage))
        {
            SearchFeedbackText.Text = data.ValidationMessage;
            SearchFeedbackText.Visibility = Visibility.Visible;
        }
        else
        {
            SearchFeedbackText.Visibility = Visibility.Collapsed;
        }

        _totalPages = Math.Max(1, data.TotalPages);
        if (_currentPage > _totalPages) _currentPage = _totalPages;
        PageIndicatorText.Text = ShowAllToggleBtn.IsChecked == true
            ? $"All ({data.FilteredCount})"
            : $"{_currentPage}/{_totalPages}";
        PrevPageBtn.IsEnabled = ShowAllToggleBtn.IsChecked != true && _currentPage > 1;
        NextPageBtn.IsEnabled = ShowAllToggleBtn.IsChecked != true && _currentPage < _totalPages;

        AssetCountText.Text = string.IsNullOrWhiteSpace(query)
            ? $"{data.TotalLibraryCount} ASSETS"
            : $"{data.FilteredCount} / {data.TotalLibraryCount}";
        if (CompactCountText != null)
            CompactCountText.Text = AssetCountText.Text;

        var tz = _store?.StationTimeZone ?? TimeZoneInfo.Local;
        _currentRows = data.Items.Select(m => new LibraryTileVm { Media = m, StationTimeZone = tz }).ToList();

        _syncingSelection = true;
        try
        {
            AssetTilesListBox.ItemsSource = _currentRows;
            AssetTableDataGrid.ItemsSource = _currentRows;

            // Prune any disappeared IDs while retaining surviving order
            var liveSet = _currentRows.Select(r => r.Media.Id).ToHashSet(StringComparer.Ordinal);
            _orderedSelectionIds.RemoveAll(id => !liveSet.Contains(id));
        }
        finally
        {
            _syncingSelection = false;
        }

        SyncSelectionToActiveView();
        EmptyStatePanel.Visibility = _currentRows.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    private void SyncSelectionToActiveView()
    {
        var selectedSet = _orderedSelectionIds.ToHashSet(StringComparer.Ordinal);
        _syncingSelection = true;
        try
        {
            AssetTilesListBox.SelectedItems.Clear();
            AssetTableDataGrid.SelectedItems.Clear();
            foreach (var row in _currentRows)
            {
                if (selectedSet.Contains(row.Media.Id))
                {
                    AssetTilesListBox.SelectedItems.Add(row);
                    AssetTableDataGrid.SelectedItems.Add(row);
                }
            }
        }
        finally
        {
            _syncingSelection = false;
        }
        UpdateSelectionUiState();
    }

    private void HandleViewSelectionChanged(SelectionChangedEventArgs e)
    {
        if (_syncingSelection) return;

        foreach (var rem in e.RemovedItems.OfType<LibraryTileVm>())
        {
            _orderedSelectionIds.RemoveAll(id => string.Equals(id, rem.Media.Id, StringComparison.Ordinal));
        }

        foreach (var add in e.AddedItems.OfType<LibraryTileVm>())
        {
            if (!_orderedSelectionIds.Contains(add.Media.Id, StringComparer.Ordinal))
                _orderedSelectionIds.Add(add.Media.Id);
        }

        // Mirror selection into the inactive view so switching Tiles <-> Table preserves selection
        var selectedSet = _orderedSelectionIds.ToHashSet(StringComparer.Ordinal);
        _syncingSelection = true;
        try
        {
            var otherSelector = _showTiles ? (object)AssetTableDataGrid : AssetTilesListBox;
            if (otherSelector is DataGrid dg)
            {
                dg.SelectedItems.Clear();
                foreach (var row in _currentRows.Where(r => selectedSet.Contains(r.Media.Id)))
                    dg.SelectedItems.Add(row);
            }
            else if (otherSelector is ListBox lb)
            {
                lb.SelectedItems.Clear();
                foreach (var row in _currentRows.Where(r => selectedSet.Contains(r.Media.Id)))
                    lb.SelectedItems.Add(row);
            }
        }
        finally
        {
            _syncingSelection = false;
        }

        UpdateSelectionUiState();
    }

    private void UpdateSelectionUiState()
    {
        var ordered = SelectedAssetsOrdered;
        if (ordered.Count == 0)
        {
            SelectedAssetBanner.Visibility = Visibility.Collapsed;
            InfoAssetBtn.IsEnabled = false;
            FullEditBtn.IsEnabled = false;
            QuickEditBtn.IsEnabled = false;
            DeleteAssetBtn.IsEnabled = false;
            InfoSlideUpPanel.Visibility = Visibility.Collapsed;
            _store?.SetSelectedLibraryAsset(null);
            PrimarySelectedAssetChanged?.Invoke(null);
            SelectedAssetsChanged?.Invoke(Array.Empty<MediaItemDto>());
            return;
        }

        var primary = ordered[0];
        SelectedAssetBanner.Visibility = _isCompactEmbedded ? Visibility.Collapsed : Visibility.Visible;
        SelectedAssetTitleBanner.Text = ordered.Count == 1
            ? $"SELECTED: {primary.Title}  [{primary.MediaNumber}]"
            : $"{ordered.Count} TRACKS SELECTED (Order: {string.Join(" → ", ordered.Take(3).Select(x => x.Title))}{(ordered.Count > 3 ? " …" : "")})";
        SelectedAssetMetaBanner.Text = ordered.Count == 1
            ? $"{primary.Artist} • {primary.CategoryName} • {primary.FormattedDuration} • Drag or choose destination"
            : $"Selection order preserved (#1–#{ordered.Count}) • Drag to Stack/Air Log/Playlists or use batch actions";

        bool singleEditable = ordered.Count == 1;
        InfoAssetBtn.IsEnabled = singleEditable;
        FullEditBtn.IsEnabled = singleEditable;
        QuickEditBtn.IsEnabled = singleEditable;
        DeleteAssetBtn.IsEnabled = singleEditable && (_currentRole is UserRole.Administrator or UserRole.StationManager);
        if (!singleEditable)
            InfoSlideUpPanel.Visibility = Visibility.Collapsed;
        else if (InfoSlideUpPanel.Visibility == Visibility.Visible)
            PopulateInfoPanel(primary);

        _store?.SetSelectedLibraryAsset(primary);
        PrimarySelectedAssetChanged?.Invoke(primary);
        SelectedAssetsChanged?.Invoke(ordered);
    }

    private void SelectSingleAsset(MediaItemDto? asset)
    {
        _orderedSelectionIds.Clear();
        if (asset != null)
            _orderedSelectionIds.Add(asset.Id);
        SyncSelectionToActiveView();
    }

    private void SetStatus(string msg)
    {
        BrowserStatusFooter.Text = msg;
        StatusMessageChanged?.Invoke(msg);
    }

    // ================= IMPORT & WINDOWS EXPLORER DRAG-DROP =================
    public async Task<BatchMediaImportResultDto?> ImportPathsAsync(
        IEnumerable<string> rawPaths,
        int? overrideCategoryId = null,
        string? overrideCategoryName = null,
        bool enqueueAfterImport = false)
    {
        if (_client == null) return null;

        var audioFiles = StudioUiHelpers.ScanAudioPaths(rawPaths, out var scanErrors);
        if (audioFiles.Count == 0)
        {
            string err = scanErrors.Count > 0
                ? $"⚠ No supported audio files imported: {string.Join("; ", scanErrors.Take(2))}"
                : "⚠ No supported audio files found (.wav, .mp3, .flac, .ogg, .aac, .m4a, .wma).";
            SetStatus(err);
            return null;
        }

        var (selCatId, selCatName) = GetSelectedImportCategory();
        int catId = overrideCategoryId ?? selCatId;
        string catName = !string.IsNullOrWhiteSpace(overrideCategoryName) ? overrideCategoryName : selCatName;

        SetStatus($"⏳ Importing {audioFiles.Count} audio file(s) into {catName}...");
        var dtos = audioFiles.Select(f => StudioUiHelpers.BuildMediaDtoFromFilePath(f, catId, catName)).ToList();
        var batchRes = await _client.ImportMediaBatchAsync(dtos);

        if (!batchRes.Ok || batchRes.Data == null)
        {
            SetStatus($"⚠ Import failed: {batchRes.Message}");
            return null;
        }

        var summaryMsg = StudioUiHelpers.FormatBatchImportSummary(batchRes.Data, scanErrors);

        var importedAssets = batchRes.Data.Results
            .Where(r => r.Ok && r.Asset != null)
            .Select(r => r.Asset!)
            .ToList();

        if (enqueueAfterImport && importedAssets.Count > 0 && _store != null)
        {
            var insRes = await _store.ExecuteRundownCommandAsync(new RundownCommandRequestDto
            {
                Command = RundownCommandType.InsertBatch,
                MediaIds = importedAssets.Select(a => a.Id).ToList(),
                PositionMode = RundownInsertPositionMode.End,
                Source = PlaybackSourceType.LiveAssistManual,
                OperatedBy = _currentUsername
            });
            summaryMsg = insRes.Ok
                ? $"{summaryMsg} Queued {insRes.AffectedItemIds.Count} item(s)."
                : $"{summaryMsg} Queue warning: {insRes.Message}";
        }

        await RefreshAsync();
        if (_store != null)
            await _store.RefreshMediaAsync();
        LibraryMutated?.Invoke();

        // Highlight newly imported/reused items without starting any playback!
        _orderedSelectionIds.Clear();
        foreach (var a in importedAssets)
            _orderedSelectionIds.Add(a.Id);
        SyncSelectionToActiveView();

        SetStatus(summaryMsg);
        return batchRes.Data;
    }

    private async void ImportFilesBtn_Click(object sender, RoutedEventArgs e)
    {
        var (catId, catName) = GetSelectedImportCategory();
        var dlg = new OpenFileDialog
        {
            Title = $"Import Audio Files into {catName}",
            Filter = StudioUiHelpers.AudioFileDialogFilter,
            Multiselect = true
        };
        if (dlg.ShowDialog() == true)
            await ImportPathsAsync(dlg.FileNames, catId, catName, enqueueAfterImport: false);
    }

    private async void ImportFolderBtn_Click(object sender, RoutedEventArgs e)
    {
        var (catId, catName) = GetSelectedImportCategory();
        var dlg = new OpenFolderDialog
        {
            Title = $"Scan Folder and Import Audio Files into {catName}",
            Multiselect = true
        };
        if (dlg.ShowDialog() == true)
            await ImportPathsAsync(dlg.FolderNames, catId, catName, enqueueAfterImport: false);
    }

    private void Control_DragOver(object sender, DragEventArgs e)
    {
        if (e.Data.GetDataPresent(DataFormats.FileDrop))
        {
            e.Effects = DragDropEffects.Copy;
            e.Handled = true;
        }
    }

    private async void Control_Drop(object sender, DragEventArgs e)
    {
        if (e.Data.GetDataPresent(DataFormats.FileDrop) && e.Data.GetData(DataFormats.FileDrop) is string[] paths && paths.Length > 0)
        {
            await ImportPathsAsync(paths, enqueueAfterImport: false);
            e.Handled = true;
        }
    }

    // ================= SEARCH, FILTER, SORT & PAGINATION =================
    private void ViewTilesBtn_Click(object sender, RoutedEventArgs e) => SetViewMode(true);
    private void ViewTableBtn_Click(object sender, RoutedEventArgs e) => SetViewMode(false);

    private async void RefreshLibraryBtn_Click(object sender, RoutedEventArgs e) => await RefreshAsync();

    private void SearchInputBox_TextChanged(object sender, TextChangedEventArgs e)
    {
        SearchPlaceholderText.Visibility = string.IsNullOrEmpty(SearchInputBox.Text)
            ? Visibility.Visible
            : Visibility.Collapsed;
        _searchDebounceTimer.Stop();
        _searchDebounceTimer.Start();
    }

    private async void CategoryFilterCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!IsLoaded) return;
        _currentPage = 1;
        await ExecuteSearchAsync();
    }

    private async void ClearSearchBtn_Click(object sender, RoutedEventArgs e)
    {
        _searchDebounceTimer.Stop();
        SearchInputBox.Text = string.Empty;
        if (CategoryFilterCombo.ItemsSource is IEnumerable<MediaCategoryDto> cats)
            CategoryFilterCombo.SelectedItem = cats.FirstOrDefault(c => c.Id == 0);
        _currentPage = 1;
        await ExecuteSearchAsync();
    }

    private async void SortFieldCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!IsLoaded || SortFieldCombo.SelectedItem is not ComboBoxItem item || item.Tag is not string tag) return;
        _sortBy = tag;
        _currentPage = 1;
        await ExecuteSearchAsync();
    }

    private async void SortOrderBtn_Click(object sender, RoutedEventArgs e)
    {
        _sortDescending = !_sortDescending;
        SortOrderBtn.Content = _sortDescending ? "▼" : "▲";
        _currentPage = 1;
        await ExecuteSearchAsync();
    }

    private async void PrevPageBtn_Click(object sender, RoutedEventArgs e)
    {
        if (_currentPage <= 1) return;
        _currentPage--;
        await ExecuteSearchAsync();
    }

    private async void NextPageBtn_Click(object sender, RoutedEventArgs e)
    {
        if (_currentPage >= _totalPages) return;
        _currentPage++;
        await ExecuteSearchAsync();
    }

    private async void ShowAllToggleBtn_Changed(object sender, RoutedEventArgs e)
    {
        if (!IsLoaded) return;
        _currentPage = 1;
        await ExecuteSearchAsync();
    }

    private void SelectAllVisibleBtn_Click(object sender, RoutedEventArgs e)
    {
        _orderedSelectionIds.Clear();
        foreach (var row in _currentRows)
            _orderedSelectionIds.Add(row.Media.Id);
        SyncSelectionToActiveView();
    }

    private void DeselectAssetBtn_Click(object sender, RoutedEventArgs e) => SelectSingleAsset(null);

    // ================= SELECTION & MULTI-ITEM DRAG OUT =================
    private void AssetTilesListBox_SelectionChanged(object sender, SelectionChangedEventArgs e) => HandleViewSelectionChanged(e);
    private void AssetTableDataGrid_SelectionChanged(object sender, SelectionChangedEventArgs e) => HandleViewSelectionChanged(e);

    private void AssetTilesListBox_PreviewMouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        _dragStartPoint = e.GetPosition(null);
        var container = StudioUiHelpers.FindVisualParent<ListBoxItem>(e.OriginalSource as DependencyObject);
        if (container?.DataContext is LibraryTileVm vm)
        {
            var sel = SelectedAssetsOrdered.ToList();
            _dragCandidateAssets = sel.Any(s => string.Equals(s.Id, vm.Media.Id, StringComparison.Ordinal)) && sel.Count > 0
                ? sel
                : new List<MediaItemDto> { vm.Media };
        }
        else
        {
            _dragCandidateAssets = null;
        }
    }

    private void AssetTableDataGrid_PreviewMouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        _dragStartPoint = e.GetPosition(null);
        var row = StudioUiHelpers.FindVisualParent<DataGridRow>(e.OriginalSource as DependencyObject);
        if (row?.Item is LibraryTileVm vm)
        {
            var sel = SelectedAssetsOrdered.ToList();
            _dragCandidateAssets = sel.Any(s => string.Equals(s.Id, vm.Media.Id, StringComparison.Ordinal)) && sel.Count > 0
                ? sel
                : new List<MediaItemDto> { vm.Media };
        }
        else
        {
            _dragCandidateAssets = null;
        }
    }

    private void AssetTilesListBox_MouseMove(object sender, MouseEventArgs e) => StartMultiDragIfMoved(AssetTilesListBox, e);
    private void AssetTableDataGrid_MouseMove(object sender, MouseEventArgs e) => StartMultiDragIfMoved(AssetTableDataGrid, e);

    private void StartMultiDragIfMoved(DependencyObject dragSource, MouseEventArgs e)
    {
        if (e.LeftButton != MouseButtonState.Pressed || _dragCandidateAssets == null || _dragCandidateAssets.Count == 0)
            return;

        var pos = e.GetPosition(null);
        if (Math.Abs(pos.X - _dragStartPoint.X) > 6 || Math.Abs(pos.Y - _dragStartPoint.Y) > 6)
        {
            var assets = _dragCandidateAssets;
            _dragCandidateAssets = null;
            var dataObj = new DataObject();
            dataObj.SetData(typeof(List<MediaItemDto>), assets);
            dataObj.SetData(typeof(MediaItemDto), assets[0]);
            DragDrop.DoDragDrop(dragSource, dataObj, DragDropEffects.Copy);
        }
    }

    private async void AssetTilesListBox_MouseDoubleClick(object sender, MouseButtonEventArgs e)
    {
        if ((e.OriginalSource as DependencyObject) != null && StudioUiHelpers.FindVisualParent<ListBoxItem>(e.OriginalSource as DependencyObject) == null)
            return;
        await ActivateSelectionAsync();
    }

    private async void AssetTableDataGrid_MouseDoubleClick(object sender, MouseButtonEventArgs e)
    {
        if ((e.OriginalSource as DependencyObject) != null && StudioUiHelpers.FindVisualParent<DataGridRow>(e.OriginalSource as DependencyObject) == null)
            return;
        await ActivateSelectionAsync();
    }

    private async Task ActivateSelectionAsync()
    {
        var ordered = SelectedAssetsOrdered;
        if (ordered.Count == 0) return;

        if (AssetsActivatedRequested != null)
        {
            await AssetsActivatedRequested.Invoke(ordered);
            return;
        }

        // Default double-click in Library auditions cleanly on isolated PFL (never touches Main On-Air!)
        if (CueAssetRequested != null)
            await CueAssetRequested.Invoke(ordered[0]);
    }

    // ================= DESTINATION & PREVIEW ACTIONS =================
    private async void PflPreviewBtn_Click(object sender, RoutedEventArgs e)
    {
        var primary = PrimarySelectedAsset;
        if (primary == null)
        {
            SetStatus("Select a track first to prelisten in PFL.");
            return;
        }
        if (CueAssetRequested != null)
            await CueAssetRequested.Invoke(primary);
    }

    private async void InsertPlaylistNextBtn_Click(object sender, RoutedEventArgs e) => await InsertSelectedToRundownAsync(RundownInsertPositionMode.Next);
    private async void InsertPlaylistEndBtn_Click(object sender, RoutedEventArgs e) => await InsertSelectedToRundownAsync(RundownInsertPositionMode.End);

    private async Task InsertSelectedToRundownAsync(RundownInsertPositionMode mode)
    {
        if (_store == null) return;
        var ordered = SelectedAssetsOrdered;
        if (ordered.Count == 0) return;

        var res = await _store.ExecuteRundownCommandAsync(new RundownCommandRequestDto
        {
            Command = ordered.Count == 1 ? RundownCommandType.Insert : RundownCommandType.InsertBatch,
            MediaId = ordered.Count == 1 ? ordered[0].Id : null,
            MediaIds = ordered.Count > 1 ? ordered.Select(a => a.Id).ToList() : new List<string>(),
            PositionMode = mode,
            Source = PlaybackSourceType.LiveAssistManual,
            OperatedBy = _currentUsername
        });
        SetStatus(res.Ok ? $"✔ {res.Message}" : $"⚠ {res.Message}");
    }

    private async void AddSelectedToPlaylistBtn_Click(object sender, RoutedEventArgs e)
    {
        var ordered = SelectedAssetsOrdered;
        if (ordered.Count == 0) return;
        if (AddToSelectedPlaylistRequested != null)
            await AddToSelectedPlaylistRequested.Invoke(ordered);
    }

    private async void LibCtxPlayNow_Click(object sender, RoutedEventArgs e)
    {
        var primary = PrimarySelectedAsset;
        if (primary == null || _store == null) return;
        if (primary.IsMissing || !File.Exists(primary.FilePath))
        {
            MessageBox.Show($"Cannot play '{primary.Title}': file missing on disk.", "Media Missing", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        var existing = _store.LiveQueue.FirstOrDefault(q => string.Equals(q.MediaId, primary.Id, StringComparison.OrdinalIgnoreCase));
        if (existing != null)
        {
            var playRes = await _store.ExecuteRundownCommandAsync(new RundownCommandRequestDto
            {
                Command = RundownCommandType.PlayNow,
                TargetItemId = existing.Id,
                Crossfade = true,
                OperatedBy = _currentUsername
            });
            SetStatus(playRes.Ok ? $"▶ Fired '{primary.Title}' on air." : $"⚠ {playRes.Message}");
            return;
        }

        var insRes = await _store.ExecuteRundownCommandAsync(new RundownCommandRequestDto
        {
            Command = RundownCommandType.Insert,
            MediaId = primary.Id,
            PositionMode = RundownInsertPositionMode.Next,
            Source = PlaybackSourceType.LiveAssistManual,
            OperatedBy = _currentUsername
        });
        if (!insRes.Ok || insRes.AffectedItemIds.Count == 0)
        {
            SetStatus($"⚠ {insRes.Message}");
            return;
        }

        var fireRes = await _store.ExecuteRundownCommandAsync(new RundownCommandRequestDto
        {
            Command = RundownCommandType.PlayNow,
            TargetItemId = insRes.AffectedItemIds[0],
            Crossfade = true,
            OperatedBy = _currentUsername
        });
        SetStatus(fireRes.Ok ? $"▶ Fired '{primary.Title}' on air." : $"⚠ {fireRes.Message}");
    }

    // ================= MANAGEMENT ACTIONS (NEW / INFO / FULL EDIT / WAVEFORM / DELETE) =================
    private async void NewAssetBtn_Click(object sender, RoutedEventArgs e)
    {
        if (OpenNewInAudioEditorRequested != null)
            await OpenNewInAudioEditorRequested.Invoke(MediaAssetType.StandardAudio);
    }

    private void InfoAssetBtn_Click(object sender, RoutedEventArgs e)
    {
        var asset = PrimarySelectedAsset;
        if (asset == null) return;
        if (InfoSlideUpPanel.Visibility == Visibility.Visible)
        {
            InfoSlideUpPanel.Visibility = Visibility.Collapsed;
            return;
        }
        PopulateInfoPanel(asset);
        InfoSlideUpPanel.Visibility = Visibility.Visible;
    }

    private void CloseInfoPanelBtn_Click(object sender, RoutedEventArgs e) => InfoSlideUpPanel.Visibility = Visibility.Collapsed;

    private void PopulateInfoPanel(MediaItemDto m)
    {
        InfoHeaderTitle.Text = $"ASSET INFORMATION — {m.Title}";
        InfoTitleVal.Text = m.Title;
        InfoIdVal.Text = $"{m.MediaNumber} ({m.Id[..Math.Min(8, m.Id.Length)]})";
        InfoArtistVal.Text = string.IsNullOrWhiteSpace(m.Artist) ? m.ClientName : m.Artist;
        InfoCategoryVal.Text = $"{m.CategoryName} [{m.CategoryCode}]";
        InfoDurYearVal.Text = $"{m.FormattedDuration}  |  {(m.Year.HasValue ? m.Year.Value.ToString() : "N/A")}";
        InfoFormatSizeVal.Text = $"{m.Format}  •  {m.FormattedFileSize}";
        InfoAvailVal.Text = m.IsMissing ? "MISSING ON DISK" : "AVAILABLE / READY";
        InfoAvailVal.Foreground = m.IsMissing ? new SolidColorBrush(Color.FromRgb(248, 113, 113)) : new SolidColorBrush(Color.FromRgb(74, 222, 128));
        InfoDatesVal.Text = BroadcastDisplayHelper.FormatStationDateTime(m.CreatedAtUtc, _store, "yyyy-MM-dd HH:mm");
        InfoPathVal.Text = m.FilePath;
        InfoShaVal.Text = string.IsNullOrWhiteSpace(m.ChecksumSha256) ? "(computed on next scan/import)" : m.ChecksumSha256;
    }

    private async void FullEditBtn_Click(object sender, RoutedEventArgs e)
    {
        var asset = PrimarySelectedAsset;
        if (asset != null && OpenFullEditInAudioEditorRequested != null)
            await OpenFullEditInAudioEditorRequested.Invoke(asset);
    }

    private async void QuickEditBtn_Click(object sender, RoutedEventArgs e)
    {
        var asset = PrimarySelectedAsset;
        if (_client == null || asset == null) return;
        var wf = await _client.GetMediaWaveformAsync(asset.Id, 200);
        if (!string.IsNullOrWhiteSpace(wf.ErrorMessage))
        {
            MessageBox.Show(wf.ErrorMessage, "Waveform Editor", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        long durationMs = Math.Max(1000, wf.DurationMs);
        long startMs = Math.Clamp(wf.CueInMs, 0, durationMs - 200);
        long endMs = wf.CueOutMs > startMs && wf.CueOutMs <= durationMs ? wf.CueOutMs : durationMs;

        var win = new Window
        {
            Title = $"Waveform Editor — {asset.Title} [{asset.MediaNumber}]",
            Width = 700,
            Height = 400,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            Owner = Window.GetWindow(this),
            ResizeMode = ResizeMode.NoResize,
            Background = new SolidColorBrush(Color.FromRgb(14, 21, 34)),
            Foreground = Brushes.White
        };

        var root = new Grid { Margin = new Thickness(16) };
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        root.RowDefinitions.Add(new RowDefinition { Height = new GridLength(145) });
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });

        var hdr = new TextBlock
        {
            Text = $"Non-destructive Trim / Crop & Fade Editor • Total: {TimeSpan.FromMilliseconds(durationMs):mm\\:ss\\.f}",
            Foreground = new SolidColorBrush(Color.FromRgb(147, 197, 253)),
            FontSize = 11.5,
            Margin = new Thickness(0, 0, 0, 8)
        };
        Grid.SetRow(hdr, 0);

        var waveBorder = new Border { Background = new SolidColorBrush(Color.FromRgb(8, 12, 18)), BorderBrush = new SolidColorBrush(Color.FromRgb(36, 49, 69)), BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(4), Margin = new Thickness(0, 0, 0, 10) };
        var waveCanvas = new Canvas { Width = 660, Height = 135, ClipToBounds = true };
        waveBorder.Child = waveCanvas;
        Grid.SetRow(waveBorder, 1);

        var startSlider = new Slider { Minimum = 0, Maximum = durationMs, Value = startMs, Margin = new Thickness(0, 2, 0, 6) };
        var endSlider = new Slider { Minimum = 0, Maximum = durationMs, Value = endMs, Margin = new Thickness(0, 2, 0, 10) };
        var rangeLabel = new TextBlock { FontFamily = new FontFamily("Consolas"), FontSize = 11.5, Foreground = Brushes.White, Margin = new Thickness(0, 0, 0, 4) };

        void Redraw()
        {
            waveCanvas.Children.Clear();
            double w = 660, h = 135, mid = h / 2.0;
            int n = Math.Max(1, wf.Peaks.Length);
            double barW = w / n;
            double sx = (startSlider.Value / durationMs) * w;
            double ex = (endSlider.Value / durationMs) * w;
            if (sx > 0) waveCanvas.Children.Add(new Rectangle { Width = sx, Height = h, Fill = new SolidColorBrush(Color.FromArgb(110, 239, 68, 68)) });
            if (ex < w) waveCanvas.Children.Add(new Rectangle { Width = w - ex, Height = h, Margin = new Thickness(ex, 0, 0, 0), Fill = new SolidColorBrush(Color.FromArgb(110, 239, 68, 68)) });
            var activeFill = new SolidColorBrush(Color.FromRgb(56, 189, 248));
            for (int i = 0; i < n; i++)
            {
                double x = i * barW;
                double amp = Math.Max(0.05, Math.Min(1.0, wf.Peaks[i])) * (mid - 4);
                var rect = new Rectangle { Width = Math.Max(1.5, barW - 1), Height = amp * 2, Fill = activeFill };
                Canvas.SetLeft(rect, x);
                Canvas.SetTop(rect, mid - amp);
                waveCanvas.Children.Add(rect);
            }
            rangeLabel.Text = $"Start: {TimeSpan.FromMilliseconds(startSlider.Value):mm\\:ss\\.f}  |  End: {TimeSpan.FromMilliseconds(endSlider.Value):mm\\:ss\\.f}  |  Active: {TimeSpan.FromMilliseconds(Math.Max(0, endSlider.Value - startSlider.Value)):mm\\:ss\\.f}";
        }

        startSlider.ValueChanged += (_, _) => { if (startSlider.Value > endSlider.Value - 200) startSlider.Value = Math.Max(0, endSlider.Value - 200); Redraw(); };
        endSlider.ValueChanged += (_, _) => { if (endSlider.Value < startSlider.Value + 200) endSlider.Value = Math.Min(durationMs, startSlider.Value + 200); Redraw(); };

        var slidersSp = new StackPanel();
        slidersSp.Children.Add(rangeLabel);
        slidersSp.Children.Add(startSlider);
        slidersSp.Children.Add(endSlider);
        Grid.SetRow(slidersSp, 2);

        var fadeRow = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 0, 0, 12) };
        var fadeInBox = new TextBox { Text = wf.FadeInMs.ToString(), Width = 70, Padding = new Thickness(6, 3, 6, 3), Margin = new Thickness(6, 0, 14, 0), Background = new SolidColorBrush(Color.FromRgb(8, 12, 18)), Foreground = Brushes.White };
        var fadeOutBox = new TextBox { Text = wf.FadeOutMs.ToString(), Width = 70, Padding = new Thickness(6, 3, 6, 3), Margin = new Thickness(6, 0, 14, 0), Background = new SolidColorBrush(Color.FromRgb(8, 12, 18)), Foreground = Brushes.White };
        var previewBtn = new Button { Content = "🎧 PFL Preview Crop", Padding = new Thickness(10, 4, 10, 4), Background = new SolidColorBrush(Color.FromRgb(15, 118, 110)), Foreground = Brushes.White };
        previewBtn.Click += async (_, _) => await _client.StartPrelistenAsync(asset.Id, (long)startSlider.Value);
        fadeRow.Children.Add(new TextBlock { Text = "Fade In (ms):", VerticalAlignment = VerticalAlignment.Center });
        fadeRow.Children.Add(fadeInBox);
        fadeRow.Children.Add(new TextBlock { Text = "Fade Out (ms):", VerticalAlignment = VerticalAlignment.Center });
        fadeRow.Children.Add(fadeOutBox);
        fadeRow.Children.Add(previewBtn);
        Grid.SetRow(fadeRow, 3);

        var btns = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right };
        var saveBtn = new Button { Content = "Save Crop & Fades", Padding = new Thickness(14, 6, 14, 6), Margin = new Thickness(0, 0, 8, 0), Background = new SolidColorBrush(Color.FromRgb(22, 163, 74)), Foreground = Brushes.White };
        var cancelBtn = new Button { Content = "Cancel", Padding = new Thickness(12, 6, 12, 6), IsCancel = true, Background = new SolidColorBrush(Color.FromRgb(30, 41, 59)), Foreground = Brushes.White };
        saveBtn.Click += (_, _) => { win.DialogResult = true; win.Close(); };
        btns.Children.Add(saveBtn);
        btns.Children.Add(cancelBtn);
        Grid.SetRow(btns, 4);

        root.Children.Add(hdr);
        root.Children.Add(waveBorder);
        root.Children.Add(slidersSp);
        root.Children.Add(fadeRow);
        root.Children.Add(btns);
        win.Content = root;
        win.Closed += async (_, _) => { try { await _client.StopPrelistenAsync(); } catch { } };
        Redraw();

        if (win.ShowDialog() != true) return;
        int.TryParse(fadeInBox.Text.Trim(), out int fi);
        int.TryParse(fadeOutBox.Text.Trim(), out int fo);

        var (ok, msg) = await _client.SaveQuickEditAsync(asset.Id, (long)startSlider.Value, (long)endSlider.Value, fi, fo, _currentUsername);
        SetStatus(ok ? $"✔ {msg}" : $"⚠ {msg}");
        if (ok)
        {
            await RefreshAsync();
            if (_store != null) await _store.RefreshMediaAsync();
            LibraryMutated?.Invoke();
        }
    }

    private async void DeleteAssetBtn_Click(object sender, RoutedEventArgs e)
    {
        var asset = PrimarySelectedAsset;
        if (_client == null || asset == null) return;

        var safety = await _client.CheckMediaDeletionSafetyAsync(asset.Id);
        if (!safety.CanDelete)
        {
            MessageBox.Show(safety.Reason, "Cannot Delete Active Media Asset", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        var dlg = new Window
        {
            Title = "Confirm Permanent Deletion",
            Width = 440,
            Height = 185,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            Owner = Window.GetWindow(this),
            ResizeMode = ResizeMode.NoResize,
            Background = new SolidColorBrush(Color.FromRgb(17, 24, 35)),
            Foreground = Brushes.White
        };

        var sp = new StackPanel { Margin = new Thickness(16) };
        sp.Children.Add(new TextBlock { Text = $"Permanently delete '{asset.Title}' ({asset.MediaNumber})?", TextWrapping = TextWrapping.Wrap, FontWeight = FontWeights.SemiBold, FontSize = 12, Margin = new Thickness(0, 0, 0, 8) });
        sp.Children.Add(new TextBlock { Text = "Historical playback logs and audit records will be preserved.", FontSize = 11, Foreground = new SolidColorBrush(Color.FromRgb(148, 163, 184)), Margin = new Thickness(0, 0, 0, 14) });
        var btns = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right };
        var cancelBtn = new Button { Content = "Cancel", Padding = new Thickness(14, 6, 14, 6), Margin = new Thickness(0, 0, 8, 0), IsCancel = true, Background = new SolidColorBrush(Color.FromRgb(30, 41, 59)), Foreground = Brushes.White };
        var confirmBtn = new Button { Content = "Delete Permanently", Padding = new Thickness(14, 6, 14, 6), Background = new SolidColorBrush(Color.FromRgb(185, 28, 28)), Foreground = Brushes.White };
        confirmBtn.Click += (_, _) => { dlg.DialogResult = true; dlg.Close(); };
        btns.Children.Add(cancelBtn);
        btns.Children.Add(confirmBtn);
        sp.Children.Add(btns);
        dlg.Content = sp;

        if (dlg.ShowDialog() != true) return;

        var (ok, msg) = await _client.SafeDeleteMediaAssetAsync(asset.Id, deletePhysicalFile: false, operatedBy: _currentUsername, role: _currentRole);
        if (!ok)
        {
            MessageBox.Show(msg, "Deletion Blocked", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        SelectSingleAsset(null);
        SetStatus($"✔ {msg}");
        await RefreshAsync();
        if (_store != null) await _store.RefreshMediaAsync();
        LibraryMutated?.Invoke();
    }
}
