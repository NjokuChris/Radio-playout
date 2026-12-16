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

public sealed class LibraryTileVm
{
    public MediaItemDto Media { get; init; } = new();
    public TimeZoneInfo? StationTimeZone { get; init; }
    public string Title => Media.Title;
    public string MediaNumber => Media.MediaNumber;
    public string CategoryCode => string.IsNullOrWhiteSpace(Media.CategoryCode) ? "MUS" : Media.CategoryCode;
    public string Format => string.IsNullOrWhiteSpace(Media.Format) ? "AUDIO" : Media.Format;
    public string FormattedDuration => Media.FormattedDuration;
    public string AvailabilityLabel => Media.AvailabilityLabel;
    public string SubtitleLine
    {
        get
        {
            string who = !string.IsNullOrWhiteSpace(Media.Artist) ? Media.Artist : Media.ClientName;
            if (!string.IsNullOrWhiteSpace(Media.ProductName))
                who = string.IsNullOrWhiteSpace(who) ? Media.ProductName : $"{who} • {Media.ProductName}";
            string baseSub = string.IsNullOrWhiteSpace(who) ? Media.CategoryName : $"{who} • {Media.CategoryName}";
            string lastPlayed = Media.LastPlayedUtc.HasValue
                ? BroadcastDisplayHelper.FormatStationLocalTime(Media.LastPlayedUtc.Value, StationTimeZone ?? TimeZoneInfo.Local, "dd MMM HH:mm")
                : "Never";
            return $"{baseSub}  •  Plays: {Media.PlayCount}  •  Last: {lastPlayed}";
        }
    }

    public Brush CategoryBrush => ParseHexBrush(Media.CategoryColorHex, Color.FromRgb(30, 136, 229));
    public Brush CategoryBadgeBg => ParseHexBrush(Media.CategoryColorHex, Color.FromRgb(30, 95, 168));
    public Brush AvailabilityBrush => Media.IsMissing
        ? new SolidColorBrush(Color.FromRgb(248, 113, 113))
        : new SolidColorBrush(Color.FromRgb(74, 222, 128));

    private static Brush ParseHexBrush(string? hex, Color fallback)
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

public partial class BroadcastLibraryWidget : UserControl
{
    private StudioServiceClient? _client;
    private StudioStateStore? _store;
    private readonly DispatcherTimer _searchDebounceTimer;
    private List<MediaCategoryDto> _categories = new();
    private MediaItemDto? _selectedAsset;
    private string _sortBy = "title";
    private bool _sortDescending;
    private int _currentPage = 1;
    private int _totalPages = 1;
    private const int PageSize = 24;
    private UserRole _currentRole = UserRole.Administrator;
    private string _currentUsername = "STUDIO_OP";
    private Point _dragStartPoint;
    private MediaItemDto? _dragCandidateAsset;

    /// <summary>
    /// Fires whenever the operator selects or deselects a media asset so Playlist, Stack, Player, and Cartwall
    /// can display contextual insertion controls.
    /// </summary>
    public event Action<MediaItemDto?>? SelectedAssetChanged;

    /// <summary>
    /// Fires when the operator requests loading the selected asset into the PFL / Cue Player.
    /// </summary>
    public event Func<MediaItemDto, Task>? CueAssetRequested;

    /// <summary>
    /// Fires when the library modifies or deletes an asset so other views can refresh.
    /// </summary>
    public event Action? LibraryMutated;

    /// <summary>
    /// Fires when the operator clicks NEW or FULL EDIT to open the full Audio Editor Widget.
    /// </summary>
    public event Func<MediaAssetType, Task>? OpenNewInAudioEditorRequested;
    public event Func<MediaItemDto, Task>? OpenFullEditInAudioEditorRequested;

    public void OpenWaveformEditorForAsset(MediaItemDto asset)
    {
        SetSelectedAsset(asset);
        QuickEditBtn_Click(this, new RoutedEventArgs());
    }

    public void FocusSearchBox()
    {
        SearchInputBox.Focus();
        SearchInputBox.SelectAll();
    }

    private void AssetTilesListBox_PreviewMouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        _dragStartPoint = e.GetPosition(null);
        var dep = StudioUiHelpers.FindVisualParent<ListBoxItem>(e.OriginalSource as DependencyObject);
        _dragCandidateAsset = dep?.DataContext is LibraryTileVm vm ? vm.Media : null;
    }

    private void AssetTilesListBox_MouseMove(object sender, MouseEventArgs e)
    {
        if (e.LeftButton != MouseButtonState.Pressed || _dragCandidateAsset == null) return;
        var pos = e.GetPosition(null);
        if (Math.Abs(pos.X - _dragStartPoint.X) > 6 || Math.Abs(pos.Y - _dragStartPoint.Y) > 6)
        {
            var asset = _dragCandidateAsset;
            _dragCandidateAsset = null;
            DragDrop.DoDragDrop(AssetTilesListBox, new DataObject(typeof(MediaItemDto), asset), DragDropEffects.Copy);
        }
    }

    private void AssetTilesListBox_MouseDoubleClick(object sender, MouseButtonEventArgs e)
    {
        if (_selectedAsset == null) return;
        InsertPlaylistEndBtn_Click(sender, e);
    }

    private async void LibCtxPlayNow_Click(object sender, RoutedEventArgs e)
    {
        if (_client == null || _selectedAsset == null) return;
        if (_selectedAsset.IsMissing)
        {
            SearchFeedbackText.Text = $"⚠ Cannot play '{_selectedAsset.Title}': media file is missing.";
            SearchFeedbackText.Visibility = Visibility.Visible;
            return;
        }
        if (_store != null)
        {
            var insRes = await _store.ExecuteRundownCommandAsync(new RundownCommandRequestDto
            {
                Command = RundownCommandType.Insert,
                MediaId = _selectedAsset.Id,
                PositionMode = RundownInsertPositionMode.Next,
                Source = PlaybackSourceType.LiveAssistManual,
                OperatedBy = _currentUsername
            });
            if (!insRes.Ok || insRes.AffectedItemIds.Count == 0)
            {
                SearchFeedbackText.Text = $"⚠ {insRes.Message}";
                SearchFeedbackText.Visibility = Visibility.Visible;
                return;
            }
            var playRes = await _store.ExecuteRundownCommandAsync(new RundownCommandRequestDto
            {
                Command = RundownCommandType.PlayNow,
                TargetItemId = insRes.AffectedItemIds[0],
                Crossfade = true,
                OperatedBy = _currentUsername
            });
            if (!playRes.Ok)
            {
                SearchFeedbackText.Text = $"⚠ {playRes.Message}";
                SearchFeedbackText.Visibility = Visibility.Visible;
            }
            return;
        }

        var (ok, msg) = await _client.InsertMediaAtPositionAsync(_selectedAsset.Id, 0, PlaybackSourceType.LiveAssistManual, addedBy: "LIB_PLAY_NOW");
        if (!ok)
        {
            SearchFeedbackText.Text = $"⚠ {msg}";
            SearchFeedbackText.Visibility = Visibility.Visible;
        }
    }

    public MediaItemDto? SelectedAsset => _selectedAsset;

    public BroadcastLibraryWidget()
    {
        InitializeComponent();
        _searchDebounceTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(220) };
        _searchDebounceTimer.Tick += async (_, _) =>
        {
            _searchDebounceTimer.Stop();
            _currentPage = 1;
            await ExecuteSearchAsync();
        };
    }

    public void AttachServiceClient(StudioServiceClient client, string stationName = "KRYSTAL 99.5 FM", UserRole role = UserRole.Administrator, string username = "STUDIO_OP", StudioStateStore? stateStore = null)
    {
        if (_store != null)
            _store.StationTimeZoneChanged -= OnStoreStationTimeZoneChanged;

        _client = client;
        _store = stateStore;
        if (_store != null)
            _store.StationTimeZoneChanged += OnStoreStationTimeZoneChanged;

        _currentRole = role;
        _currentUsername = username;
        StationIdentityLabel.Text = stationName.ToUpperInvariant();
        ApplyRolePermissions();
    }

    private void OnStoreStationTimeZoneChanged(string tzId) =>
        Dispatcher.BeginInvoke(new Action(() => _ = ExecuteSearchAsync()));

    public void UpdateStationIdentity(string stationName)
    {
        if (!string.IsNullOrWhiteSpace(stationName))
            StationIdentityLabel.Text = stationName.ToUpperInvariant();
    }

    public async Task RefreshAsync()
    {
        if (_client == null) return;
        try
        {
            _categories = await _client.GetMediaCategoriesAsync();
            await ExecuteSearchAsync();
        }
        catch (Exception ex)
        {
            LibraryStatusFooter.Text = $"Library refresh error: {ex.Message}";
        }
    }

    private void ApplyRolePermissions()
    {
        bool canModify = _currentRole is UserRole.Administrator or UserRole.StationManager or UserRole.TrafficOperator or UserRole.TechnicalOperator;
        bool canDelete = _currentRole is UserRole.Administrator or UserRole.StationManager or UserRole.TrafficOperator;
        NewAssetBtn.IsEnabled = canModify;
        UpdateSelectionActionStates(canModify, canDelete);
    }

    private void UpdateSelectionActionStates(bool? canModifyOverride = null, bool? canDeleteOverride = null)
    {
        bool hasSel = _selectedAsset != null;
        bool canModify = canModifyOverride ?? (_currentRole is UserRole.Administrator or UserRole.StationManager or UserRole.TrafficOperator or UserRole.TechnicalOperator);
        bool canDelete = canDeleteOverride ?? (_currentRole is UserRole.Administrator or UserRole.StationManager or UserRole.TrafficOperator);

        InfoAssetBtn.IsEnabled = hasSel;
        FullEditBtn.IsEnabled = hasSel && canModify;
        QuickEditBtn.IsEnabled = hasSel && canModify && !_selectedAsset!.IsMissing;
        DeleteAssetBtn.IsEnabled = hasSel && canDelete;
    }

    private async Task ExecuteSearchAsync()
    {
        if (_client == null) return;
        try
        {
            string q = SearchInputBox.Text.Trim();
            var result = await _client.SearchMediaLibraryPagedAsync(q, _sortBy, _sortDescending, _currentPage, PageSize);

            _currentPage = result.Page;
            _totalPages = result.TotalPages;

            AssetTilesListBox.ItemsSource = result.Items.Select(m => new LibraryTileVm { Media = m, StationTimeZone = _store?.StationTimeZone }).ToList();
            EmptyStateText.Visibility = result.Items.Count == 0 ? Visibility.Visible : Visibility.Collapsed;

            AssetCountText.Text = string.IsNullOrWhiteSpace(q)
                ? $"{result.TotalLibraryCount} ASSET{(result.TotalLibraryCount == 1 ? "" : "S")}"
                : $"{result.FilteredCount} OF {result.TotalLibraryCount} ASSETS";

            PageIndicatorText.Text = $"Page {_currentPage} of {_totalPages}";
            PrevPageBtn.IsEnabled = _currentPage > 1;
            NextPageBtn.IsEnabled = _currentPage < _totalPages;

            if (!string.IsNullOrWhiteSpace(result.ValidationMessage))
            {
                SearchFeedbackText.Text = $"⚠ {result.ValidationMessage}";
                SearchFeedbackText.Foreground = new SolidColorBrush(Color.FromRgb(251, 191, 36));
                SearchFeedbackText.Visibility = Visibility.Visible;
            }
            else if (!string.IsNullOrWhiteSpace(result.AppliedCategoryCode) || result.MinDurationSeconds.HasValue)
            {
                var hints = new List<string>();
                if (!string.IsNullOrWhiteSpace(result.AppliedCategoryCode)) hints.Add($"Category: {result.AppliedCategoryCode}");
                if (result.MinDurationSeconds.HasValue && result.MaxDurationSeconds.HasValue)
                    hints.Add($"Duration: {TimeSpan.FromSeconds(result.MinDurationSeconds.Value):mm\\:ss}–{TimeSpan.FromSeconds(result.MaxDurationSeconds.Value):mm\\:ss}");
                SearchFeedbackText.Text = $"Active Filter • {string.Join(" • ", hints)}";
                SearchFeedbackText.Foreground = new SolidColorBrush(Color.FromRgb(147, 197, 253));
                SearchFeedbackText.Visibility = Visibility.Visible;
            }
            else
            {
                SearchFeedbackText.Visibility = Visibility.Collapsed;
            }

            // Clear stale selection if asset was deleted or no longer exists
            if (_selectedAsset != null && result.Items.All(i => i.Id != _selectedAsset.Id) && string.IsNullOrWhiteSpace(q))
            {
                // Keep selection across pages unless deleted; re-validate only on delete
            }

            LibraryStatusFooter.Text = $"Loaded {result.Items.Count} item(s) • Sorted by {_sortBy} ({(_sortDescending ? "DESC" : "ASC")})";
        }
        catch (Exception ex)
        {
            LibraryStatusFooter.Text = $"Search error: {ex.Message}";
        }
    }

    // ================= SEARCH, SORT & PAGINATION =================
    private void SearchInputBox_TextChanged(object sender, TextChangedEventArgs e)
    {
        SearchPlaceholderText.Visibility = string.IsNullOrEmpty(SearchInputBox.Text) ? Visibility.Visible : Visibility.Collapsed;
        _searchDebounceTimer.Stop();
        _searchDebounceTimer.Start();
    }

    private async void ClearSearchBtn_Click(object sender, RoutedEventArgs e)
    {
        _searchDebounceTimer.Stop();
        SearchInputBox.Text = string.Empty;
        _currentPage = 1;
        await ExecuteSearchAsync();
    }

    private async void SortFieldCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!IsLoaded) return;
        if (SortFieldCombo.SelectedItem is ComboBoxItem item && item.Tag is string tag)
        {
            _sortBy = tag;
            _currentPage = 1;
            await ExecuteSearchAsync();
        }
    }

    private async void SortOrderBtn_Click(object sender, RoutedEventArgs e)
    {
        _sortDescending = !_sortDescending;
        SortOrderBtn.Content = _sortDescending ? "▼ DESC" : "▲ ASC";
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

    private async void RefreshLibraryBtn_Click(object sender, RoutedEventArgs e) => await RefreshAsync();

    // ================= SELECTION & CROSS-WIDGET BRIDGE =================
    private void AssetTilesListBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (AssetTilesListBox.SelectedItem is LibraryTileVm vm)
        {
            SetSelectedAsset(vm.Media);
        }
    }

    public void SetSelectedAsset(MediaItemDto? asset)
    {
        _selectedAsset = asset;
        if (asset == null)
        {
            SelectedAssetBanner.Visibility = Visibility.Collapsed;
            InfoSlideUpPanel.Visibility = Visibility.Collapsed;
            AssetTilesListBox.SelectedItem = null;
        }
        else
        {
            SelectedAssetTitleBanner.Text = $"SELECTED ASSET: {asset.Title}";
            SelectedAssetMetaBanner.Text = $"ID: {asset.MediaNumber} • {asset.CategoryName} ({asset.FormattedDuration}) • Choose destination or use Playlist / Stack / Cartwall (Edit Mode)";
            SelectedAssetBanner.Visibility = Visibility.Visible;
            if (InfoSlideUpPanel.Visibility == Visibility.Visible)
                PopulateInfoPanel(asset);
        }
        UpdateSelectionActionStates();
        SelectedAssetChanged?.Invoke(_selectedAsset);
    }

    private void DeselectAssetBtn_Click(object sender, RoutedEventArgs e) => SetSelectedAsset(null);

    private async void InsertPlaylistNextBtn_Click(object sender, RoutedEventArgs e)
    {
        if (_client == null || _selectedAsset == null) return;
        if (_selectedAsset.IsMissing || !File.Exists(_selectedAsset.FilePath))
        {
            MessageBox.Show("Cannot insert asset: the audio file is missing or unavailable on disk.", "Media Unavailable", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }
        if (_store != null)
        {
            var r = await _store.ExecuteRundownCommandAsync(new RundownCommandRequestDto
            {
                Command = RundownCommandType.Insert,
                MediaId = _selectedAsset.Id,
                PositionMode = RundownInsertPositionMode.Next,
                Source = PlaybackSourceType.LiveAssistManual,
                OperatedBy = _currentUsername
            });
            LibraryStatusFooter.Text = r.Ok ? $"✔ {r.Message}" : $"⚠ {r.Message}";
            return;
        }
        var (ok, msg) = await _client.InsertMediaAtPositionAsync(_selectedAsset.Id, 0, PlaybackSourceType.LiveAssistManual, addedBy: _currentUsername);
        LibraryStatusFooter.Text = ok ? $"✔ {msg}" : $"⚠ {msg}";
    }

    private async void InsertPlaylistEndBtn_Click(object sender, RoutedEventArgs e)
    {
        if (_client == null || _selectedAsset == null) return;
        if (_selectedAsset.IsMissing || !File.Exists(_selectedAsset.FilePath))
        {
            MessageBox.Show("Cannot insert asset: the audio file is missing or unavailable on disk.", "Media Unavailable", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }
        if (_store != null)
        {
            var r = await _store.ExecuteRundownCommandAsync(new RundownCommandRequestDto
            {
                Command = RundownCommandType.Insert,
                MediaId = _selectedAsset.Id,
                PositionMode = RundownInsertPositionMode.End,
                Source = PlaybackSourceType.LiveAssistManual,
                OperatedBy = _currentUsername
            });
            LibraryStatusFooter.Text = r.Ok ? $"✔ {r.Message}" : $"⚠ {r.Message}";
            return;
        }
        var queue = await _client.GetQueueAsync();
        var (ok, msg) = await _client.InsertMediaAtPositionAsync(_selectedAsset.Id, queue.Count, PlaybackSourceType.LiveAssistManual, addedBy: _currentUsername);
        LibraryStatusFooter.Text = ok ? $"✔ {msg}" : $"⚠ {msg}";
    }

    private async void LoadToPlayerBtn_Click(object sender, RoutedEventArgs e)
    {
        if (_selectedAsset == null) return;
        if (CueAssetRequested != null)
            await CueAssetRequested.Invoke(_selectedAsset);
    }

    // ================= BOTTOM ACTION 1: NEW =================
    private async void NewAssetBtn_Click(object sender, RoutedEventArgs e)
    {
        if (OpenNewInAudioEditorRequested != null)
        {
            await OpenNewInAudioEditorRequested.Invoke(MediaAssetType.StandardAudio);
            return;
        }
        await OpenAudioAssetEditorAsync(null);
    }

    // ================= BOTTOM ACTION 2: INFO (SLIDE-UP PANEL) =================
    private void InfoAssetBtn_Click(object sender, RoutedEventArgs e)
    {
        if (_selectedAsset == null) return;
        if (InfoSlideUpPanel.Visibility == Visibility.Visible)
        {
            InfoSlideUpPanel.Visibility = Visibility.Collapsed;
            return;
        }
        PopulateInfoPanel(_selectedAsset);
        InfoSlideUpPanel.Visibility = Visibility.Visible;
    }

    private void CloseInfoPanelBtn_Click(object sender, RoutedEventArgs e) => InfoSlideUpPanel.Visibility = Visibility.Collapsed;

    private void PopulateInfoPanel(MediaItemDto m)
    {
        InfoHeaderTitle.Text = $"ASSET INFORMATION — {m.Title}";
        InfoTitleVal.Text = m.Title;
        InfoIdVal.Text = $"{m.MediaNumber} ({m.Id[..Math.Min(8, m.Id.Length)]})";
        InfoArtistVal.Text = string.IsNullOrWhiteSpace(m.Artist) ? (string.IsNullOrWhiteSpace(m.ClientName) ? "--" : m.ClientName) : m.Artist;
        InfoProductVal.Text = string.IsNullOrWhiteSpace(m.ProductName) ? "--" : m.ProductName;
        InfoCategoryVal.Text = $"{m.CategoryName} [{m.CategoryCode}]";
        InfoDurYearVal.Text = $"{m.FormattedDuration}  |  {(m.Year.HasValue ? m.Year.Value.ToString() : "N/A")}";
        InfoFormatSizeVal.Text = $"{m.Format}  •  {m.FormattedFileSize}";
        InfoAvailVal.Text = m.IsMissing ? "MISSING ON DISK" : "AVAILABLE / READY";
        InfoAvailVal.Foreground = m.IsMissing ? new SolidColorBrush(Color.FromRgb(248, 113, 113)) : new SolidColorBrush(Color.FromRgb(74, 222, 128));
        InfoDatesVal.Text = $"{BroadcastDisplayHelper.FormatStationDateTime(m.CreatedAtUtc, _store, "yyyy-MM-dd HH:mm")} / {BroadcastDisplayHelper.FormatStationDateTime(m.UpdatedAtUtc, _store, "yyyy-MM-dd HH:mm")}";
        InfoStopDateVal.Text = m.StopDateUtc.HasValue ? BroadcastDisplayHelper.FormatStationDateTime(m.StopDateUtc.Value, _store, "yyyy-MM-dd") : "No Stop Date";
        InfoOrigFileVal.Text = string.IsNullOrWhiteSpace(m.OriginalFilename) ? System.IO.Path.GetFileName(m.FilePath) : m.OriginalFilename;
        InfoPathVal.Text = m.FilePath;
        InfoDescVal.Text = string.IsNullOrWhiteSpace(m.Description) && string.IsNullOrWhiteSpace(m.Keywords)
            ? "--"
            : $"{m.Description}{(string.IsNullOrWhiteSpace(m.Keywords) ? "" : $"  [Tags: {m.Keywords}]")}";
    }

    // ================= BOTTOM ACTION 3: FULL EDIT (AUDIO ASSET EDITOR) =================
    private async void FullEditBtn_Click(object sender, RoutedEventArgs e)
    {
        if (_selectedAsset == null) return;
        if (OpenFullEditInAudioEditorRequested != null)
        {
            await OpenFullEditInAudioEditorRequested.Invoke(_selectedAsset);
            return;
        }
        await OpenAudioAssetEditorAsync(_selectedAsset);
    }

    private async Task OpenAudioAssetEditorAsync(MediaItemDto? existing)
    {
        if (_client == null) return;
        if (_categories.Count == 0) _categories = await _client.GetMediaCategoriesAsync();

        bool isNew = existing == null;
        var win = new Window
        {
            Title = isNew ? "Audio Editor — Create New Media Asset" : $"Audio Editor — Full Edit ({existing!.MediaNumber})",
            Width = 540,
            Height = 560,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            Owner = Window.GetWindow(this),
            ResizeMode = ResizeMode.NoResize,
            Background = new SolidColorBrush(Color.FromRgb(14, 21, 34)),
            Foreground = Brushes.White
        };

        var root = new StackPanel { Margin = new Thickness(16) };

        TextBox MakeBox(string val) => new()
        {
            Text = val,
            Background = new SolidColorBrush(Color.FromRgb(8, 12, 18)),
            Foreground = Brushes.White,
            BorderBrush = new SolidColorBrush(Color.FromRgb(42, 58, 82)),
            Padding = new Thickness(7, 5, 7, 5),
            Margin = new Thickness(0, 2, 0, 8)
        };

        // File Picker Row
        root.Children.Add(new TextBlock { Text = "Audio File Path *:", Foreground = Brushes.LightGray, FontSize = 11 });
        var fileRow = new Grid { Margin = new Thickness(0, 2, 0, 8) };
        fileRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        fileRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        var pathBox = MakeBox(existing?.FilePath ?? string.Empty);
        pathBox.Margin = new Thickness(0, 0, 6, 0);
        var browseBtn = new Button { Content = "Browse...", Padding = new Thickness(10, 5, 10, 5), Background = new SolidColorBrush(Color.FromRgb(30, 95, 168)), Foreground = Brushes.White };
        Grid.SetColumn(pathBox, 0);
        Grid.SetColumn(browseBtn, 1);
        fileRow.Children.Add(pathBox);
        fileRow.Children.Add(browseBtn);
        root.Children.Add(fileRow);

        root.Children.Add(new TextBlock { Text = "Asset Title *:", Foreground = Brushes.LightGray, FontSize = 11 });
        var titleBox = MakeBox(existing?.Title ?? string.Empty);
        root.Children.Add(titleBox);

        browseBtn.Click += (_, _) =>
        {
            var dlg = new OpenFileDialog
            {
                Title = "Select Audio File",
                Filter = "Broadcast Audio|*.mp3;*.wav;*.flac;*.ogg;*.m4a;*.aac;*.wma|All Files|*.*"
            };
            if (dlg.ShowDialog() == true)
            {
                pathBox.Text = dlg.FileName;
                if (string.IsNullOrWhiteSpace(titleBox.Text))
                    titleBox.Text = System.IO.Path.GetFileNameWithoutExtension(dlg.FileName);
            }
        };

        var row2 = new System.Windows.Controls.Primitives.UniformGrid { Columns = 2 };
        var artistSp = new StackPanel { Margin = new Thickness(0, 0, 6, 0) };
        artistSp.Children.Add(new TextBlock { Text = "Artist / Advertiser:", Foreground = Brushes.LightGray, FontSize = 11 });
        var artistBox = MakeBox(existing?.Artist ?? string.Empty);
        artistSp.Children.Add(artistBox);
        var prodSp = new StackPanel();
        prodSp.Children.Add(new TextBlock { Text = "Product Name:", Foreground = Brushes.LightGray, FontSize = 11 });
        var prodBox = MakeBox(existing?.ProductName ?? string.Empty);
        prodSp.Children.Add(prodBox);
        row2.Children.Add(artistSp);
        row2.Children.Add(prodSp);
        root.Children.Add(row2);

        var row3 = new System.Windows.Controls.Primitives.UniformGrid { Columns = 3 };
        var catSp = new StackPanel { Margin = new Thickness(0, 0, 6, 0) };
        catSp.Children.Add(new TextBlock { Text = "Category:", Foreground = Brushes.LightGray, FontSize = 11 });
        var catCombo = new ComboBox { ItemsSource = _categories, DisplayMemberPath = "Name", Margin = new Thickness(0, 2, 0, 8) };
        catCombo.SelectedItem = _categories.FirstOrDefault(c => c.Id == (existing?.CategoryId ?? 1)) ?? _categories.FirstOrDefault();
        catSp.Children.Add(catCombo);

        var idSp = new StackPanel { Margin = new Thickness(0, 0, 6, 0) };
        idSp.Children.Add(new TextBlock { Text = "Asset ID:", Foreground = Brushes.LightGray, FontSize = 11 });
        var idBox = MakeBox(existing?.MediaNumber ?? string.Empty);
        idSp.Children.Add(idBox);

        var yrSp = new StackPanel();
        yrSp.Children.Add(new TextBlock { Text = "Year:", Foreground = Brushes.LightGray, FontSize = 11 });
        var yrBox = MakeBox(existing?.Year?.ToString() ?? string.Empty);
        yrSp.Children.Add(yrBox);

        row3.Children.Add(catSp);
        row3.Children.Add(idSp);
        row3.Children.Add(yrSp);
        root.Children.Add(row3);

        root.Children.Add(new TextBlock { Text = "Description / Trivia:", Foreground = Brushes.LightGray, FontSize = 11 });
        var descBox = MakeBox(existing?.Description ?? string.Empty);
        root.Children.Add(descBox);

        root.Children.Add(new TextBlock { Text = "Keywords (comma-separated):", Foreground = Brushes.LightGray, FontSize = 11 });
        var kwBox = MakeBox(existing?.Keywords ?? string.Empty);
        root.Children.Add(kwBox);

        var row4 = new System.Windows.Controls.Primitives.UniformGrid { Columns = 2 };
        var stopSp = new StackPanel { Margin = new Thickness(0, 0, 6, 0) };
        stopSp.Children.Add(new TextBlock { Text = "Stop Date (optional):", Foreground = Brushes.LightGray, FontSize = 11 });
        var stopPicker = new DatePicker
        {
            SelectedDate = existing?.StopDateUtc.HasValue == true
                ? BroadcastDisplayHelper.ConvertToStationLocal(existing.StopDateUtc.Value, _store)
                : null,
            Margin = new Thickness(0, 2, 0, 8)
        };
        stopSp.Children.Add(stopPicker);
        var gainSp = new StackPanel();
        gainSp.Children.Add(new TextBlock { Text = "Track Gain (dB):", Foreground = Brushes.LightGray, FontSize = 11 });
        var gainBox = MakeBox((existing?.TrackGainDb ?? 0.0).ToString("F1"));
        gainSp.Children.Add(gainBox);
        row4.Children.Add(stopSp);
        row4.Children.Add(gainSp);
        root.Children.Add(row4);

        var btns = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0, 8, 0, 0) };
        var saveBtn = new Button { Content = isNew ? "Save New Asset" : "Save Changes", Padding = new Thickness(14, 6, 14, 6), Margin = new Thickness(0, 0, 8, 0), Background = new SolidColorBrush(Color.FromRgb(30, 136, 229)), Foreground = Brushes.White };
        var cancelBtn = new Button { Content = "Cancel", Padding = new Thickness(12, 6, 12, 6), IsCancel = true, Background = new SolidColorBrush(Color.FromRgb(30, 41, 59)), Foreground = Brushes.White };
        saveBtn.Click += (_, _) =>
        {
            if (string.IsNullOrWhiteSpace(pathBox.Text) || !File.Exists(pathBox.Text.Trim()))
            {
                MessageBox.Show("Please select an existing, accessible audio file.", "File Required", MessageBoxButton.OK, MessageBoxImage.Warning);
                return;
            }
            if (string.IsNullOrWhiteSpace(titleBox.Text))
            {
                MessageBox.Show("Please enter an asset title.", "Title Required", MessageBoxButton.OK, MessageBoxImage.Warning);
                return;
            }
            win.DialogResult = true;
            win.Close();
        };
        btns.Children.Add(saveBtn);
        btns.Children.Add(cancelBtn);
        root.Children.Add(btns);
        win.Content = root;

        if (win.ShowDialog() != true) return;

        var cat = catCombo.SelectedItem as MediaCategoryDto;
        int? yearVal = int.TryParse(yrBox.Text.Trim(), out int y) && y > 1900 && y < 2200 ? y : null;
        double.TryParse(gainBox.Text.Trim(), out double gainDb);
        string mediaNum = string.IsNullOrWhiteSpace(idBox.Text)
            ? $"{cat?.Code ?? "MED"}-{Random.Shared.Next(1000, 9999)}"
            : idBox.Text.Trim();

        var dto = (existing ?? new MediaItemDto { Id = Guid.NewGuid().ToString("N") }) with
        {
            Title = titleBox.Text.Trim(),
            Artist = artistBox.Text.Trim(),
            ClientName = artistBox.Text.Trim(),
            ProductName = prodBox.Text.Trim(),
            CategoryId = cat?.Id ?? 1,
            CategoryName = cat?.Name ?? "Music",
            CategoryCode = cat?.Code ?? "MUS",
            MediaNumber = mediaNum,
            FilePath = pathBox.Text.Trim(),
            OriginalFilename = System.IO.Path.GetFileName(pathBox.Text.Trim()),
            Description = descBox.Text.Trim(),
            Keywords = kwBox.Text.Trim(),
            Year = yearVal,
            StopDateUtc = stopPicker.SelectedDate.HasValue
                ? new StationClock(_store?.StationTimeZoneId).ConvertStationLocalToUtc(stopPicker.SelectedDate.Value.Date)
                : null,
            TrackGainDb = Math.Clamp(gainDb, -24.0, 12.0)
        };

        try
        {
            var saved = await _client.ImportMediaFileAsync(dto);
            LibraryStatusFooter.Text = isNew ? $"✔ Created '{dto.Title}' ({dto.MediaNumber})" : $"✔ Updated '{dto.Title}' ({dto.MediaNumber})";
            await RefreshAsync();
            if (saved != null) SetSelectedAsset(saved);
            LibraryMutated?.Invoke();
        }
        catch (Exception ex)
        {
            MessageBox.Show($"Failed to save media asset:\n{ex.Message}", "Save Error", MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }

    // ================= BOTTOM ACTION 4: QUICK EDIT (WAVEFORM EDITOR) =================
    private async void QuickEditBtn_Click(object sender, RoutedEventArgs e)
    {
        if (_client == null || _selectedAsset == null) return;
        var asset = _selectedAsset;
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
            Title = $"Waveform Editor (Quick Edit) — {asset.Title} [{asset.MediaNumber}]",
            Width = 720,
            Height = 420,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            Owner = Window.GetWindow(this),
            ResizeMode = ResizeMode.NoResize,
            Background = new SolidColorBrush(Color.FromRgb(14, 21, 34)),
            Foreground = Brushes.White
        };

        var root = new Grid { Margin = new Thickness(16) };
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        root.RowDefinitions.Add(new RowDefinition { Height = new GridLength(150) });
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });

        var hdr = new TextBlock
        {
            Text = $"Non-destructive Trim / Crop & Fade Editor (original audio file preserved) • Total: {TimeSpan.FromMilliseconds(durationMs):mm\\:ss\\.f}",
            Foreground = new SolidColorBrush(Color.FromRgb(147, 197, 253)),
            FontSize = 11.5,
            Margin = new Thickness(0, 0, 0, 8)
        };
        Grid.SetRow(hdr, 0);

        var waveBorder = new Border { Background = new SolidColorBrush(Color.FromRgb(8, 12, 18)), BorderBrush = new SolidColorBrush(Color.FromRgb(36, 49, 69)), BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(4), Margin = new Thickness(0, 0, 0, 12) };
        var waveCanvas = new Canvas { Width = 680, Height = 140, ClipToBounds = true };
        waveBorder.Child = waveCanvas;
        Grid.SetRow(waveBorder, 1);

        var startSlider = new Slider { Minimum = 0, Maximum = durationMs, Value = startMs, Margin = new Thickness(0, 2, 0, 6) };
        var endSlider = new Slider { Minimum = 0, Maximum = durationMs, Value = endMs, Margin = new Thickness(0, 2, 0, 10) };
        var rangeLabel = new TextBlock { FontFamily = new FontFamily("Consolas"), FontSize = 11.5, Foreground = Brushes.White, Margin = new Thickness(0, 0, 0, 4) };

        void RedrawWaveform()
        {
            waveCanvas.Children.Clear();
            double w = 680;
            double h = 140;
            double mid = h / 2.0;
            int n = Math.Max(1, wf.Peaks.Length);
            double barW = w / n;

            double startX = (startSlider.Value / durationMs) * w;
            double endX = (endSlider.Value / durationMs) * w;

            // Shaded trimmed regions
            if (startX > 0)
            {
                var leftShade = new Rectangle { Width = startX, Height = h, Fill = new SolidColorBrush(Color.FromArgb(110, 239, 68, 68)) };
                waveCanvas.Children.Add(leftShade);
            }
            if (endX < w)
            {
                var rightShade = new Rectangle { Width = Math.Max(0, w - endX), Height = h, Fill = new SolidColorBrush(Color.FromArgb(110, 239, 68, 68)) };
                Canvas.SetLeft(rightShade, endX);
                waveCanvas.Children.Add(rightShade);
            }

            // Center axis
            waveCanvas.Children.Add(new Line { X1 = 0, X2 = w, Y1 = mid, Y2 = mid, Stroke = new SolidColorBrush(Color.FromRgb(30, 41, 59)), StrokeThickness = 1 });

            // Waveform peak bars
            for (int i = 0; i < n; i++)
            {
                double x = i * barW;
                double barH = Math.Max(2, wf.Peaks[i] * (h - 14));
                bool inRegion = x >= startX && x <= endX;
                var rect = new Rectangle
                {
                    Width = Math.Max(1.5, barW - 1),
                    Height = barH,
                    Fill = new SolidColorBrush(inRegion ? Color.FromRgb(56, 189, 248) : Color.FromRgb(71, 85, 105))
                };
                Canvas.SetLeft(rect, x);
                Canvas.SetTop(rect, mid - barH / 2.0);
                waveCanvas.Children.Add(rect);
            }

            // Start / End markers
            waveCanvas.Children.Add(new Line { X1 = startX, X2 = startX, Y1 = 0, Y2 = h, Stroke = new SolidColorBrush(Color.FromRgb(34, 197, 94)), StrokeThickness = 2 });
            waveCanvas.Children.Add(new Line { X1 = endX, X2 = endX, Y1 = 0, Y2 = h, Stroke = new SolidColorBrush(Color.FromRgb(251, 191, 36)), StrokeThickness = 2 });

            long activeLen = Math.Max(0, (long)(endSlider.Value - startSlider.Value));
            rangeLabel.Text = $"Start (Cue In): {TimeSpan.FromMilliseconds(startSlider.Value):mm\\:ss\\.f}   |   End (Cue Out): {TimeSpan.FromMilliseconds(endSlider.Value):mm\\:ss\\.f}   |   Trimmed Length: {TimeSpan.FromMilliseconds(activeLen):mm\\:ss\\.f}";
        }

        startSlider.ValueChanged += (_, _) =>
        {
            if (startSlider.Value >= endSlider.Value - 100) startSlider.Value = Math.Max(0, endSlider.Value - 100);
            RedrawWaveform();
        };
        endSlider.ValueChanged += (_, _) =>
        {
            if (endSlider.Value <= startSlider.Value + 100) endSlider.Value = Math.Min(durationMs, startSlider.Value + 100);
            RedrawWaveform();
        };

        var slidersSp = new StackPanel();
        slidersSp.Children.Add(rangeLabel);
        slidersSp.Children.Add(startSlider);
        slidersSp.Children.Add(endSlider);
        Grid.SetRow(slidersSp, 2);

        var fadeRow = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 0, 0, 12) };
        fadeRow.Children.Add(new TextBlock { Text = "Fade In (ms):", VerticalAlignment = VerticalAlignment.Center, Foreground = Brushes.LightGray, Margin = new Thickness(0, 0, 6, 0) });
        var fadeInBox = new TextBox { Text = wf.FadeInMs.ToString(), Width = 75, Background = new SolidColorBrush(Color.FromRgb(8, 12, 18)), Foreground = Brushes.White, Padding = new Thickness(6, 4, 6, 4), Margin = new Thickness(0, 0, 16, 0) };
        fadeRow.Children.Add(fadeInBox);
        fadeRow.Children.Add(new TextBlock { Text = "Fade Out (ms):", VerticalAlignment = VerticalAlignment.Center, Foreground = Brushes.LightGray, Margin = new Thickness(0, 0, 6, 0) });
        var fadeOutBox = new TextBox { Text = wf.FadeOutMs.ToString(), Width = 75, Background = new SolidColorBrush(Color.FromRgb(8, 12, 18)), Foreground = Brushes.White, Padding = new Thickness(6, 4, 6, 4), Margin = new Thickness(0, 0, 20, 0) };
        fadeRow.Children.Add(fadeOutBox);

        var previewBtn = new Button { Content = "▶ Preview (PFL)", Padding = new Thickness(10, 5, 10, 5), Margin = new Thickness(0, 0, 6, 0), Background = new SolidColorBrush(Color.FromRgb(15, 118, 110)), Foreground = Brushes.White };
        var stopPreviewBtn = new Button { Content = "■ Stop", Padding = new Thickness(10, 5, 10, 5), Background = new SolidColorBrush(Color.FromRgb(51, 65, 85)), Foreground = Brushes.White };
        previewBtn.Click += async (_, _) => await _client.StartPrelistenAsync(asset.Id, (long)startSlider.Value);
        stopPreviewBtn.Click += async (_, _) => await _client.StopPrelistenAsync();
        fadeRow.Children.Add(previewBtn);
        fadeRow.Children.Add(stopPreviewBtn);
        Grid.SetRow(fadeRow, 3);

        var btns = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right };
        var saveBtn = new Button { Content = "Save Waveform Edit", Padding = new Thickness(14, 6, 14, 6), Margin = new Thickness(0, 0, 8, 0), Background = new SolidColorBrush(Color.FromRgb(30, 136, 229)), Foreground = Brushes.White };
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
        RedrawWaveform();

        if (win.ShowDialog() != true) return;
        int.TryParse(fadeInBox.Text.Trim(), out int fi);
        int.TryParse(fadeOutBox.Text.Trim(), out int fo);

        var (ok, msg) = await _client.SaveQuickEditAsync(asset.Id, (long)startSlider.Value, (long)endSlider.Value, fi, fo, _currentUsername);
        LibraryStatusFooter.Text = ok ? $"✔ {msg}" : $"⚠ {msg}";
        if (ok)
        {
            await RefreshAsync();
            LibraryMutated?.Invoke();
        }
    }

    // ================= BOTTOM ACTION 5: PERMISSION & SAFETY-CHECKED DELETE =================
    private async void DeleteAssetBtn_Click(object sender, RoutedEventArgs e)
    {
        if (_client == null || _selectedAsset == null) return;
        var asset = _selectedAsset;

        // Step 1: Safety dependency check
        var safety = await _client.CheckMediaDeletionSafetyAsync(asset.Id);
        if (!safety.CanDelete)
        {
            MessageBox.Show(safety.Reason, "Cannot Delete Active Media Asset", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        // Step 2: Mandatory permanent-delete confirmation dialog
        var dlg = new Window
        {
            Title = "Confirm Permanent Deletion",
            Width = 440,
            Height = 195,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            Owner = Window.GetWindow(this),
            ResizeMode = ResizeMode.NoResize,
            Background = new SolidColorBrush(Color.FromRgb(17, 24, 35)),
            Foreground = Brushes.White
        };

        var sp = new StackPanel { Margin = new Thickness(16) };
        sp.Children.Add(new TextBlock
        {
            Text = "Are you sure you want to permanently delete this media asset? This action cannot be undone.",
            TextWrapping = TextWrapping.Wrap,
            FontWeight = FontWeights.SemiBold,
            FontSize = 12,
            Foreground = Brushes.White,
            Margin = new Thickness(0, 0, 0, 8)
        });
        sp.Children.Add(new TextBlock
        {
            Text = $"Asset: {asset.Title} ({asset.MediaNumber})\nHistorical playback logs and audit records will be preserved.",
            TextWrapping = TextWrapping.Wrap,
            FontSize = 11,
            Foreground = new SolidColorBrush(Color.FromRgb(148, 163, 184)),
            Margin = new Thickness(0, 0, 0, 14)
        });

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

        SetSelectedAsset(null);
        LibraryStatusFooter.Text = $"✔ {msg}";
        await RefreshAsync();
        LibraryMutated?.Invoke();
    }
}
