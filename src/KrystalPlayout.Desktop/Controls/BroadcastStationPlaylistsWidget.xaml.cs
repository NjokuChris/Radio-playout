using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using Microsoft.Win32;
using KrystalPlayout.Shared;

namespace KrystalPlayout.Desktop.Controls;

public partial class BroadcastStationPlaylistsWidget : UserControl
{
    private StudioStateStore? _store;
    private List<PlaylistDto> _playlists = new();
    private List<MediaItemDto> _libraryMedia = new();
    private string? _selectedPlaylistId;
    private bool _libraryPickerExpanded;

    public Func<(int CategoryId, string CategoryName)>? ImportCategoryProvider { get; set; }
    public event Func<string, long?, Task>? CueMediaRequested;
    public event Action? PlaylistLoadedToOnAir;
    public event Action<string>? StatusMessageChanged;

    public BroadcastStationPlaylistsWidget()
    {
        InitializeComponent();
        PlaylistMediaBrowser.ConfigurePickerMode(isPickerMode: true, compactEmbedded: true);
        PlaylistMediaBrowser.CueAssetRequested += async asset =>
        {
            if (CueMediaRequested != null)
                await CueMediaRequested.Invoke(asset.Id, asset.CueInMs > 0 ? asset.CueInMs : null);
        };
        PlaylistMediaBrowser.AssetsActivatedRequested += AddMediaBatchToSelectedPlaylistAsync;
        PlaylistMediaBrowser.StatusMessageChanged += msg => StatusMessageChanged?.Invoke(msg);
    }

    private PlaylistDto? SelectedPlaylist =>
        _playlists.FirstOrDefault(p => string.Equals(p.Id, _selectedPlaylistId, StringComparison.OrdinalIgnoreCase))
        ?? _playlists.FirstOrDefault();

    public void AttachStateStore(StudioStateStore store)
    {
        if (_store != null)
        {
            _store.PlaylistsChanged -= OnStorePlaylistsChanged;
            _store.MediaLibraryChanged -= OnStoreMediaChanged;
        }

        _store = store;
        _store.PlaylistsChanged += OnStorePlaylistsChanged;
        _store.MediaLibraryChanged += OnStoreMediaChanged;

        PlaylistMediaBrowser.AttachStateStore(store);
        ApplyPlaylists(_store.StudioPlaylists);
        ApplyLibraryPicker(_store.MediaLibrary);
    }

    private void OnStorePlaylistsChanged(IReadOnlyList<PlaylistDto> playlists) =>
        Dispatcher.BeginInvoke(() => ApplyPlaylists(playlists));

    private void OnStoreMediaChanged(IReadOnlyList<MediaItemDto> media) =>
        Dispatcher.BeginInvoke(() => ApplyLibraryPicker(media));

    private void ApplyLibraryPicker(IReadOnlyList<MediaItemDto> media)
    {
        _libraryMedia = media.ToList();
        UpdatePickerToggleUi();
    }

    public void SetLibraryPickerSearch(string searchText, bool expandResults = true)
    {
        _libraryPickerExpanded = expandResults;
        UpdatePickerToggleUi();
        if (PlaylistMediaBrowser != null)
        {
            var tb = PlaylistMediaBrowser.FindName("SearchInputBox") as TextBox;
            if (tb != null && tb.Text != searchText) tb.Text = searchText;
            if (expandResults) _ = PlaylistMediaBrowser.RefreshAsync();
        }
    }

    private void UpdatePickerToggleUi()
    {
        if (PlaylistMediaBrowserHost == null) return;

        PlaylistMediaBrowserHost.Visibility = _libraryPickerExpanded ? Visibility.Visible : Visibility.Collapsed;
        SplitBrowserSplitter.Visibility = _libraryPickerExpanded ? Visibility.Visible : Visibility.Collapsed;
        SplitBrowserCol.MinWidth = _libraryPickerExpanded ? 310 : 0;
        SplitBrowserCol.Width = _libraryPickerExpanded ? new GridLength(0.92, GridUnitType.Star) : new GridLength(0);
        SplitDividerCol.Width = _libraryPickerExpanded ? new GridLength(5) : new GridLength(0);

        if (LibraryPickerToggleBtn != null)
        {
            LibraryPickerToggleBtn.Content = _libraryPickerExpanded ? "✕ Close Split" : $"◫ Split Library ({_libraryMedia.Count})";
            LibraryPickerToggleBtn.Background = new SolidColorBrush(_libraryPickerExpanded ? Color.FromRgb(30, 136, 229) : Color.FromRgb(22, 32, 48));
        }
    }

    private void LibraryPickerToggleBtn_Click(object sender, RoutedEventArgs e)
    {
        _libraryPickerExpanded = !_libraryPickerExpanded;
        UpdatePickerToggleUi();
        if (_libraryPickerExpanded)
        {
            _ = PlaylistMediaBrowser.RefreshAsync();
            PlaylistMediaBrowser.FocusSearchBox();
        }
    }

    private void ApplyPlaylists(IReadOnlyList<PlaylistDto> playlists)
    {
        _playlists = playlists.ToList();
        if (_selectedPlaylistId == null || !_playlists.Any(p => p.Id == _selectedPlaylistId))
            _selectedPlaylistId = _playlists.FirstOrDefault()?.Id;

        var active = SelectedPlaylist;
        PlaylistItemsDataGrid.ItemsSource = null;
        PlaylistItemsDataGrid.ItemsSource = active?.Items;
        UpdatePlaylistFooterSummary(active);
        RebuildManagerPlaylistTabs();
    }

    private void UpdatePlaylistFooterSummary(PlaylistDto? playlist)
    {
        if (SavedPlaylistSummaryText == null) return;
        int count = playlist?.Items?.Count ?? 0;
        long totalMs = playlist?.Items?.Sum(i => Math.Max(0, i.DurationMs)) ?? 0;
        var totalTs = TimeSpan.FromMilliseconds(totalMs);
        SavedPlaylistSummaryText.Text = $"Total: {count} item{(count == 1 ? "" : "s")}  |  Duration: {totalTs:hh\\:mm\\:ss}";
    }

    private void RebuildManagerPlaylistTabs()
    {
        if (ManagerPlaylistTabsPanel == null) return;
        ManagerPlaylistTabsPanel.Children.Clear();
        var selectedPl = SelectedPlaylist;

        foreach (var pl in _playlists)
        {
            var playlist = pl;
            bool isActive = selectedPl != null && string.Equals(selectedPl.Id, playlist.Id, StringComparison.OrdinalIgnoreCase);
            var tabBtn = new Button
            {
                Content = new TextBlock
                {
                    Text = $"{playlist.Name} ({playlist.Items.Count})",
                    TextTrimming = TextTrimming.CharacterEllipsis,
                    MaxWidth = 148
                },
                Padding = new Thickness(12, 5, 12, 5),
                Margin = new Thickness(0, 0, 4, 0),
                FontSize = 11,
                FontWeight = isActive ? FontWeights.Bold : FontWeights.SemiBold,
                Foreground = isActive ? Brushes.White : new SolidColorBrush(Color.FromRgb(186, 200, 219)),
                Background = new SolidColorBrush(isActive ? Color.FromRgb(37, 99, 235) : Color.FromRgb(18, 28, 45)),
                BorderBrush = new SolidColorBrush(isActive ? Color.FromRgb(96, 165, 250) : Color.FromRgb(36, 52, 77)),
                BorderThickness = new Thickness(1),
                Style = TryFindResource("BroadcastTransportButton") as Style,
                Cursor = Cursors.Hand,
                ToolTip = $"{playlist.Name} ({playlist.Items.Count} tracks) — Left-click to view • Right-click for Rename, Delete or Load to On-Air"
            };
            tabBtn.Click += (_, _) =>
            {
                _selectedPlaylistId = playlist.Id;
                PlaylistItemsDataGrid.ItemsSource = null;
                PlaylistItemsDataGrid.ItemsSource = playlist.Items;
                UpdatePlaylistFooterSummary(playlist);
                RebuildManagerPlaylistTabs();
            };
            tabBtn.MouseRightButtonUp += (_, ev) =>
            {
                ev.Handled = true;
                var menu = new ContextMenu();
                var rename = new MenuItem { Header = "Rename..." };
                rename.Click += async (_, _) =>
                {
                    if (_store == null) return;
                    string? entered = StudioUiHelpers.PromptTextDialog(Window.GetWindow(this), "Rename Playlist", "Enter new playlist name:", playlist.Name);
                    if (string.IsNullOrWhiteSpace(entered)) return;
                    var saveRes = await _store.Client.SavePlaylistWithResultAsync(playlist with { Name = entered.Trim() });
                    if (!saveRes.Ok)
                    {
                        StatusMessageChanged?.Invoke($"⚠ Failed to rename playlist: {saveRes.Message}");
                        return;
                    }
                    _selectedPlaylistId = playlist.Id;
                    await _store.RefreshPlaylistsAsync();
                };
                var load = new MenuItem { Header = "Load to On-Air (Replace Unlocked)" };
                load.Click += async (_, _) =>
                {
                    if (_store == null) return;
                    var res = await _store.ExecuteRundownCommandAsync(new RundownCommandRequestDto
                    {
                        Command = RundownCommandType.LoadPlaylist,
                        PlaylistId = playlist.Id,
                        ReplacementPolicy = QueueReplacementPolicy.ReplaceUnlockedPreserveProtectedAndVoiceTracks,
                        OperatedBy = "STUDIO_OP"
                    });
                    if (!res.Ok)
                    {
                        StatusMessageChanged?.Invoke($"⚠ Failed to load '{playlist.Name}': {res.Message}");
                        return;
                    }
                    PlaylistLoadedToOnAir?.Invoke();
                    StatusMessageChanged?.Invoke(res.Message);
                };
                var del = new MenuItem { Header = "Delete" };
                del.Click += async (_, _) =>
                {
                    if (_store == null) return;
                    if (MessageBox.Show($"Delete playlist '{playlist.Name}'?", "Delete Playlist", MessageBoxButton.YesNo, MessageBoxImage.Warning) != MessageBoxResult.Yes) return;
                    var delRes = await _store.Client.DeletePlaylistWithResultAsync(playlist.Id);
                    if (!delRes.Ok)
                    {
                        StatusMessageChanged?.Invoke($"⚠ Failed to delete playlist: {delRes.Message}");
                        return;
                    }
                    await _store.RefreshPlaylistsAsync();
                };
                menu.Items.Add(rename);
                menu.Items.Add(load);
                menu.Items.Add(new Separator());
                menu.Items.Add(del);
                tabBtn.ContextMenu = menu;
                menu.IsOpen = true;
            };
            ManagerPlaylistTabsPanel.Children.Add(tabBtn);
        }
    }

    private void ScrollManagerPlaylistTabsLeft_Click(object sender, RoutedEventArgs e) =>
        ManagerPlaylistTabsScrollViewer?.ScrollToHorizontalOffset(Math.Max(0, ManagerPlaylistTabsScrollViewer.HorizontalOffset - 120));

    private void ScrollManagerPlaylistTabsRight_Click(object sender, RoutedEventArgs e) =>
        ManagerPlaylistTabsScrollViewer?.ScrollToHorizontalOffset(ManagerPlaylistTabsScrollViewer.HorizontalOffset + 120);

    private async void ManagerAddPlaylist_Click(object sender, RoutedEventArgs e)
    {
        if (_store == null) return;
        int nextNum = _playlists.Count + 1;
        string? name = StudioUiHelpers.PromptTextDialog(Window.GetWindow(this), "Create New Playlist", "Enter name for the new Station Playlist:", $"Playlist {nextNum}");
        if (string.IsNullOrWhiteSpace(name)) return;

        var newPl = new PlaylistDto
        {
            Id = $"PL-{Guid.NewGuid().ToString("N")[..8].ToUpperInvariant()}",
            Name = name.Trim(),
            Description = "Created in Playlist Manager",
            Items = new List<PlaylistItemDto>()
        };
        var saveRes = await _store.Client.SavePlaylistWithResultAsync(newPl);
        if (!saveRes.Ok)
        {
            StatusMessageChanged?.Invoke($"⚠ Failed to create playlist: {saveRes.Message}");
            return;
        }
        _selectedPlaylistId = newPl.Id;
        await _store.RefreshPlaylistsAsync();
        StatusMessageChanged?.Invoke($"Created new playlist '{newPl.Name}'.");
    }

    private void LoadSelectedPlaylist_Click(object sender, RoutedEventArgs e)
    {
        if (_store == null || SelectedPlaylist == null) return;
        var pl = SelectedPlaylist;
        var menu = new ContextMenu
        {
            PlacementTarget = LoadToOnAirBtn,
            Placement = System.Windows.Controls.Primitives.PlacementMode.Bottom,
            Background = new SolidColorBrush(Color.FromRgb(15, 23, 42)),
            Foreground = Brushes.White,
            BorderBrush = new SolidColorBrush(Color.FromRgb(51, 65, 85))
        };

        var appendItem = new MenuItem { Header = $"➕  Append '{pl.Name}' to Live Queue (Keep Existing)" };
        appendItem.Click += async (_, _) => await LoadPlaylistToOnAirAsync(pl, QueueReplacementPolicy.Append);

        var replaceItem = new MenuItem { Header = $"↻  Replace Unlocked Upcoming Items (Preserve On-Air, RTMS Ads & VTs)" };
        replaceItem.Click += async (_, _) => await LoadPlaylistToOnAirAsync(pl, QueueReplacementPolicy.ReplaceUnlockedPreserveProtectedAndVoiceTracks);

        menu.Items.Add(appendItem);
        menu.Items.Add(replaceItem);
        LoadToOnAirBtn.ContextMenu = menu;
        menu.IsOpen = true;
    }

    private async Task LoadPlaylistToOnAirAsync(PlaylistDto playlist, QueueReplacementPolicy policy)
    {
        if (_store == null) return;
        var res = await _store.ExecuteRundownCommandAsync(new RundownCommandRequestDto
        {
            Command = RundownCommandType.LoadPlaylist,
            PlaylistId = playlist.Id,
            ReplacementPolicy = policy,
            OperatedBy = "STUDIO_OP"
        });
        if (!res.Ok)
        {
            StatusMessageChanged?.Invoke($"⚠ Failed to load '{playlist.Name}': {res.Message}");
            return;
        }
        StatusMessageChanged?.Invoke($"✔ {res.Message}");
        PlaylistLoadedToOnAir?.Invoke();
    }

    private void AddTracksBtn_Click(object sender, RoutedEventArgs e)
    {
        if (_store == null) return;
        var targetName = SelectedPlaylist?.Name ?? "Main Station Playlist";

        var win = new Window
        {
            Title = $"Add Tracks to Saved Playlist — {targetName}",
            Width = 900,
            Height = 600,
            MinWidth = 680,
            MinHeight = 460,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            Owner = Window.GetWindow(this),
            Background = new SolidColorBrush(Color.FromRgb(11, 17, 28)),
            Foreground = Brushes.White
        };

        var root = new Grid { Margin = new Thickness(12) };
        root.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });

        var browser = new BroadcastMediaBrowserControl();
        browser.AttachStateStore(_store);
        browser.ConfigurePickerMode(isPickerMode: true, headerLabel: $"UNIVERSAL MEDIA BROWSER — ADD TO '{targetName.ToUpperInvariant()}'");
        if (CueMediaRequested != null)
            browser.CueAssetRequested += asset => CueMediaRequested.Invoke(asset.Id, asset.CueInMs > 0 ? asset.CueInMs : null);
        Grid.SetRow(browser, 0);

        var status = new TextBlock
        {
            Text = "Tip: Select multiple tracks in order (Ctrl/Shift-click) or double-click any track.",
            Foreground = new SolidColorBrush(Color.FromRgb(148, 163, 184)),
            FontSize = 11,
            VerticalAlignment = VerticalAlignment.Center,
            TextTrimming = TextTrimming.CharacterEllipsis
        };

        async Task AddBatchAsync(IReadOnlyList<MediaItemDto> chosen)
        {
            if (chosen.Count == 0) return;
            await AddMediaBatchToSelectedPlaylistAsync(chosen);
            status.Text = $"✔ Added {chosen.Count} track(s) to '{SelectedPlaylist?.Name ?? targetName}'.";
            status.Foreground = new SolidColorBrush(Color.FromRgb(74, 222, 128));
        }

        browser.AssetsActivatedRequested += AddBatchAsync;

        var footer = new DockPanel { Margin = new Thickness(0, 10, 0, 0) };
        var btns = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right };
        DockPanel.SetDock(btns, Dock.Right);

        var addBtn = new Button { Content = "+ Add Selected to Playlist", Padding = new Thickness(14, 6, 14, 6), Margin = new Thickness(0, 0, 8, 0), Background = new SolidColorBrush(Color.FromRgb(22, 163, 74)), Foreground = Brushes.White, IsDefault = true };
        var closeBtn = new Button { Content = "Done", Padding = new Thickness(14, 6, 14, 6), IsCancel = true, Background = new SolidColorBrush(Color.FromRgb(30, 41, 59)), Foreground = Brushes.White };
        addBtn.Click += async (_, _) => await AddBatchAsync(browser.SelectedAssetsOrdered);
        closeBtn.Click += (_, _) => win.Close();
        btns.Children.Add(addBtn);
        btns.Children.Add(closeBtn);

        footer.Children.Add(btns);
        footer.Children.Add(status);
        Grid.SetRow(footer, 1);

        root.Children.Add(browser);
        root.Children.Add(footer);
        win.Content = root;
        win.Show();
        browser.FocusSearchBox();
    }

    private void ImportMediaBtn_Click(object sender, RoutedEventArgs e)
    {
        var menu = new ContextMenu
        {
            PlacementTarget = ImportMediaBtn,
            Placement = System.Windows.Controls.Primitives.PlacementMode.Bottom,
            Background = new SolidColorBrush(Color.FromRgb(15, 23, 42)),
            Foreground = Brushes.White,
            BorderBrush = new SolidColorBrush(Color.FromRgb(51, 65, 85))
        };

        var filesItem = new MenuItem { Header = "🎵  Import Audio Files..." };
        filesItem.Click += AddFilesToSelectedPlaylist_Click;

        var folderItem = new MenuItem { Header = "📁  Import Folder (with Subfolders)..." };
        folderItem.Click += AddFolderToSelectedPlaylist_Click;

        menu.Items.Add(filesItem);
        menu.Items.Add(folderItem);
        ImportMediaBtn.ContextMenu = menu;
        menu.IsOpen = true;
    }

    private void PlaylistMoreBtn_Click(object sender, RoutedEventArgs e)
    {
        var menu = new ContextMenu
        {
            PlacementTarget = PlaylistMoreBtn,
            Placement = System.Windows.Controls.Primitives.PlacementMode.Bottom,
            Background = new SolidColorBrush(Color.FromRgb(15, 23, 42)),
            Foreground = Brushes.White,
            BorderBrush = new SolidColorBrush(Color.FromRgb(51, 65, 85))
        };

        var addAllItem = new MenuItem { Header = "++  Add All Library Tracks to This Playlist..." };
        addAllItem.Click += AddAllLibraryTracksToPlaylist_Click;

        var splitItem = new MenuItem { Header = _libraryPickerExpanded ? "✕  Close Split Library View" : "◫  Dock Split Library View" };
        splitItem.Click += LibraryPickerToggleBtn_Click;

        menu.Items.Add(addAllItem);
        menu.Items.Add(splitItem);

        if (SelectedPlaylist is PlaylistDto pl)
        {
            menu.Items.Add(new Separator());
            var renameItem = new MenuItem { Header = $"✎  Rename '{pl.Name}'..." };
            renameItem.Click += async (_, _) =>
            {
                if (_store == null) return;
                string? entered = StudioUiHelpers.PromptTextDialog(Window.GetWindow(this), "Rename Playlist", "Enter new playlist name:", pl.Name);
                if (string.IsNullOrWhiteSpace(entered)) return;
                var saveRes = await _store.Client.SavePlaylistWithResultAsync(pl with { Name = entered.Trim() });
                if (!saveRes.Ok)
                {
                    StatusMessageChanged?.Invoke($"⚠ Failed to rename playlist: {saveRes.Message}");
                    return;
                }
                _selectedPlaylistId = pl.Id;
                await _store.RefreshPlaylistsAsync();
            };

            var delItem = new MenuItem { Header = $"🗑  Delete '{pl.Name}'..." };
            delItem.Click += async (_, _) =>
            {
                if (_store == null) return;
                if (MessageBox.Show($"Delete saved playlist '{pl.Name}'?", "Delete Playlist", MessageBoxButton.YesNo, MessageBoxImage.Warning) != MessageBoxResult.Yes) return;
                var delRes = await _store.Client.DeletePlaylistWithResultAsync(pl.Id);
                if (!delRes.Ok)
                {
                    StatusMessageChanged?.Invoke($"⚠ Failed to delete playlist: {delRes.Message}");
                    return;
                }
                await _store.RefreshPlaylistsAsync();
            };

            menu.Items.Add(renameItem);
            menu.Items.Add(delItem);
        }

        PlaylistMoreBtn.ContextMenu = menu;
        menu.IsOpen = true;
    }

    public Task AddMediaToSelectedPlaylistAsync(MediaItemDto media) =>
        AddMediaBatchToSelectedPlaylistAsync(new[] { media });

    public async Task AddMediaBatchToSelectedPlaylistAsync(IReadOnlyList<MediaItemDto> mediaItems)
    {
        if (_store == null || mediaItems.Count == 0) return;
        var targetPl = SelectedPlaylist ?? new PlaylistDto
        {
            Id = $"PL-{Guid.NewGuid().ToString("N")[..8].ToUpperInvariant()}",
            Name = "Main Station Playlist",
            IsFallback = true,
            Items = new List<PlaylistItemDto>()
        };

        foreach (var media in mediaItems)
        {
            targetPl.Items.Add(new PlaylistItemDto
            {
                Id = Guid.NewGuid().ToString("N"),
                PlaylistId = targetPl.Id,
                MediaId = media.Id,
                Position = targetPl.Items.Count + 1,
                Title = media.Title,
                Artist = media.Artist,
                CategoryName = media.CategoryName,
                DurationMs = media.DurationMs,
                CustomCueInMs = media.CueInMs,
                CustomCueOutMs = media.CueOutMs,
                CrossfadeMs = media.CategoryId == (int)MediaCategoryType.Advertisements ? 0 : 1500
            });
        }

        var saveRes = await _store.Client.SavePlaylistWithResultAsync(targetPl);
        if (!saveRes.Ok)
        {
            StatusMessageChanged?.Invoke($"⚠ Failed to save playlist '{targetPl.Name}': {saveRes.Message}");
            return;
        }
        _selectedPlaylistId = targetPl.Id;
        await _store.RefreshPlaylistsAsync();
        StatusMessageChanged?.Invoke(mediaItems.Count == 1
            ? $"✔ Added '{mediaItems[0].Title}' to playlist '{targetPl.Name}'."
            : $"✔ Added {mediaItems.Count} track(s) in selected order to playlist '{targetPl.Name}'.");
    }

    private async void AddComboTrackToPlaylist_Click(object sender, RoutedEventArgs e)
    {
        var chosen = PlaylistMediaBrowser.SelectedAssetsOrdered;
        if (chosen.Count == 0)
        {
            _libraryPickerExpanded = true;
            UpdatePickerToggleUi();
            _ = PlaylistMediaBrowser.RefreshAsync();
            PlaylistMediaBrowser.FocusSearchBox();
            StatusMessageChanged?.Invoke("Select one or more tracks in the Universal Library Browser below, then click '+ Add Selected'.");
            return;
        }
        await AddMediaBatchToSelectedPlaylistAsync(chosen);
    }

    private async void SendSelectedToOnAir_Click(object sender, RoutedEventArgs e)
    {
        if (_store == null) return;
        var items = PlaylistItemsDataGrid.SelectedItems.OfType<PlaylistItemDto>().ToList();
        if (items.Count == 0)
        {
            StatusMessageChanged?.Invoke("Select one or more playlist tracks first, then click '↦ Send to On-Air'.");
            return;
        }

        var res = await _store.ExecuteRundownCommandAsync(new RundownCommandRequestDto
        {
            Command = items.Count == 1 ? RundownCommandType.Insert : RundownCommandType.InsertBatch,
            MediaId = items.Count == 1 ? items[0].MediaId : null,
            MediaIds = items.Count > 1 ? items.Select(i => i.MediaId).ToList() : new List<string>(),
            PositionMode = RundownInsertPositionMode.End,
            Source = PlaybackSourceType.LiveAssistManual,
            OperatedBy = "STATION_PLAYLIST"
        });

        StatusMessageChanged?.Invoke(res.Ok
            ? $"↦ Sent {res.AffectedItemIds.Count} track(s) from '{SelectedPlaylist?.Name}' to On-Air queue."
            : $"⚠ {res.Message}");
    }

    private async void AddAllLibraryTracksToPlaylist_Click(object sender, RoutedEventArgs e)
    {
        if (_store == null) return;
        var allMedia = await _store.Client.GetMediaAsync();
        if (allMedia.Count == 0)
        {
            MessageBox.Show("Your Audio Library is currently empty. Click '+ Add Files' or '📁 Add Folder' above to import songs directly into this playlist.", "Audio Library Empty", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        var targetPl = SelectedPlaylist ?? new PlaylistDto
        {
            Id = $"PL-{Guid.NewGuid().ToString("N")[..8].ToUpperInvariant()}",
            Name = "Main Station Playlist",
            IsFallback = true,
            Items = new List<PlaylistItemDto>()
        };

        foreach (var media in allMedia)
        {
            targetPl.Items.Add(new PlaylistItemDto
            {
                Id = Guid.NewGuid().ToString("N"),
                PlaylistId = targetPl.Id,
                MediaId = media.Id,
                Position = targetPl.Items.Count + 1,
                Title = media.Title,
                Artist = media.Artist,
                CategoryName = media.CategoryName,
                DurationMs = media.DurationMs,
                CustomCueInMs = media.CueInMs,
                CustomCueOutMs = media.CueOutMs,
                CrossfadeMs = media.CategoryId == (int)MediaCategoryType.Advertisements ? 0 : 1500
            });
        }

        await _store.Client.SavePlaylistAsync(targetPl);
        _selectedPlaylistId = targetPl.Id;
        await _store.RefreshPlaylistsAsync();
        StatusMessageChanged?.Invoke($"Added all {allMedia.Count} Audio Library tracks to playlist '{targetPl.Name}'.");
    }

    private async Task AddExternalPathsToSelectedPlaylistAsync(IEnumerable<string> rawPaths)
    {
        if (_store == null) return;
        var targetPl = SelectedPlaylist ?? new PlaylistDto
        {
            Id = $"PL-{Guid.NewGuid().ToString("N")[..8].ToUpperInvariant()}",
            Name = "Main Station Playlist",
            IsFallback = true,
            Items = new List<PlaylistItemDto>()
        };

        var (catId, catName) = ImportCategoryProvider?.Invoke() ?? ((int)MediaCategoryType.Music, "Music");
        var audioFiles = StudioUiHelpers.ScanAudioPaths(rawPaths, out var scanErrors);
        if (audioFiles.Count == 0)
        {
            StatusMessageChanged?.Invoke(scanErrors.Count > 0
                ? $"⚠ No supported audio files added: {scanErrors[0]}"
                : "⚠ No supported audio files found.");
            return;
        }

        var dtos = audioFiles.Select(f => StudioUiHelpers.BuildMediaDtoFromFilePath(f, catId, catName)).ToList();
        var batchRes = await _store.Client.ImportMediaBatchAsync(dtos);
        if (!batchRes.Ok || batchRes.Data == null)
        {
            StatusMessageChanged?.Invoke($"⚠ Import failed: {batchRes.Message}");
            return;
        }

        var validAssets = batchRes.Data.Results.Where(r => r.Ok && r.Asset != null).Select(r => r.Asset!).ToList();
        foreach (var imported in validAssets)
        {
            targetPl.Items.Add(new PlaylistItemDto
            {
                Id = Guid.NewGuid().ToString("N"),
                PlaylistId = targetPl.Id,
                MediaId = imported.Id,
                Position = targetPl.Items.Count + 1,
                Title = imported.Title,
                Artist = imported.Artist,
                CategoryName = imported.CategoryName,
                DurationMs = imported.DurationMs,
                CustomCueInMs = imported.CueInMs,
                CustomCueOutMs = imported.CueOutMs,
                CrossfadeMs = imported.CategoryId == (int)MediaCategoryType.Advertisements ? 0 : 1500
            });
        }

        if (validAssets.Count > 0)
        {
            var saveRes = await _store.Client.SavePlaylistWithResultAsync(targetPl);
            if (!saveRes.Ok)
            {
                StatusMessageChanged?.Invoke($"⚠ Failed to save playlist '{targetPl.Name}': {saveRes.Message}");
                return;
            }
            _selectedPlaylistId = targetPl.Id;
        }

        await _store.RefreshMediaAsync();
        await _store.RefreshPlaylistsAsync();
        string importSummary = StudioUiHelpers.FormatBatchImportSummary(batchRes.Data, scanErrors);
        StatusMessageChanged?.Invoke(validAssets.Count > 0
            ? $"Added {validAssets.Count} track(s) to '{targetPl.Name}'. {importSummary}"
            : importSummary);
    }

    private async void AddFilesToSelectedPlaylist_Click(object sender, RoutedEventArgs e)
    {
        var dlg = new OpenFileDialog
        {
            Title = "Add Audio Files to Selected Playlist",
            Filter = StudioUiHelpers.AudioFileDialogFilter,
            Multiselect = true
        };
        if (dlg.ShowDialog() == true)
            await AddExternalPathsToSelectedPlaylistAsync(dlg.FileNames);
    }

    private async void AddFolderToSelectedPlaylist_Click(object sender, RoutedEventArgs e)
    {
        var dlg = new OpenFolderDialog { Title = "Scan Folder and Add All Audio Tracks to Selected Playlist", Multiselect = true };
        if (dlg.ShowDialog() == true)
            await AddExternalPathsToSelectedPlaylistAsync(dlg.FolderNames);
    }

    private async void PlaylistItemsDataGrid_Drop(object sender, DragEventArgs e)
    {
        if (e.Data.GetDataPresent(typeof(List<MediaItemDto>)) &&
            e.Data.GetData(typeof(List<MediaItemDto>)) is List<MediaItemDto> draggedList &&
            draggedList.Count > 0)
        {
            await AddMediaBatchToSelectedPlaylistAsync(draggedList);
            return;
        }

        if (e.Data.GetDataPresent(typeof(MediaItemDto)) &&
            e.Data.GetData(typeof(MediaItemDto)) is MediaItemDto draggedMedia)
        {
            await AddMediaToSelectedPlaylistAsync(draggedMedia);
            return;
        }

        if (e.Data.GetDataPresent(DataFormats.FileDrop) &&
            e.Data.GetData(DataFormats.FileDrop) is string[] paths &&
            paths.Length > 0)
        {
            await AddExternalPathsToSelectedPlaylistAsync(paths);
        }
    }

    private async void PlaylistItemsDataGrid_MouseDoubleClick(object sender, MouseButtonEventArgs e)
    {
        if (PlaylistItemsDataGrid.SelectedItem is PlaylistItemDto pItem && CueMediaRequested != null)
            await CueMediaRequested(pItem.MediaId, pItem.CustomCueInMs > 0 ? pItem.CustomCueInMs : null);
    }

    private async void PrelistenSelectedPlaylistItem_Click(object sender, RoutedEventArgs e)
    {
        if (PlaylistItemsDataGrid.SelectedItem is PlaylistItemDto pItem && CueMediaRequested != null)
            await CueMediaRequested(pItem.MediaId, pItem.CustomCueInMs > 0 ? pItem.CustomCueInMs : null);
    }

    private async void RemoveSelectedPlaylistItem_Click(object sender, RoutedEventArgs e)
    {
        if (_store == null || SelectedPlaylist == null || PlaylistItemsDataGrid.SelectedItem is not PlaylistItemDto item) return;
        SelectedPlaylist.Items.RemoveAll(i => i.Id == item.Id);
        for (int i = 0; i < SelectedPlaylist.Items.Count; i++)
            SelectedPlaylist.Items[i] = SelectedPlaylist.Items[i] with { Position = i + 1 };

        await _store.Client.SavePlaylistAsync(SelectedPlaylist);
        await _store.RefreshPlaylistsAsync();
    }

    private async void MovePlaylistItemUp_Click(object sender, RoutedEventArgs e)
    {
        if (_store == null || SelectedPlaylist == null || PlaylistItemsDataGrid.SelectedItem is not PlaylistItemDto item) return;
        int idx = SelectedPlaylist.Items.FindIndex(i => i.Id == item.Id);
        if (idx <= 0) return;
        SelectedPlaylist.Items.RemoveAt(idx);
        SelectedPlaylist.Items.Insert(idx - 1, item);
        for (int i = 0; i < SelectedPlaylist.Items.Count; i++)
            SelectedPlaylist.Items[i] = SelectedPlaylist.Items[i] with { Position = i + 1 };

        await _store.Client.SavePlaylistAsync(SelectedPlaylist);
        await _store.RefreshPlaylistsAsync();
    }

    private async void MovePlaylistItemDown_Click(object sender, RoutedEventArgs e)
    {
        if (_store == null || SelectedPlaylist == null || PlaylistItemsDataGrid.SelectedItem is not PlaylistItemDto item) return;
        int idx = SelectedPlaylist.Items.FindIndex(i => i.Id == item.Id);
        if (idx < 0 || idx >= SelectedPlaylist.Items.Count - 1) return;
        SelectedPlaylist.Items.RemoveAt(idx);
        SelectedPlaylist.Items.Insert(idx + 1, item);
        for (int i = 0; i < SelectedPlaylist.Items.Count; i++)
            SelectedPlaylist.Items[i] = SelectedPlaylist.Items[i] with { Position = i + 1 };

        await _store.Client.SavePlaylistAsync(SelectedPlaylist);
        await _store.RefreshPlaylistsAsync();
    }
}
