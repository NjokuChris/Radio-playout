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
    private string? _selectedPlaylistId;

    public Func<(int CategoryId, string CategoryName)>? ImportCategoryProvider { get; set; }
    public event Func<string, long?, Task>? CueMediaRequested;
    public event Action? PlaylistLoadedToOnAir;
    public event Action<string>? StatusMessageChanged;

    public BroadcastStationPlaylistsWidget()
    {
        InitializeComponent();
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

        ApplyPlaylists(_store.StudioPlaylists);
        ApplyLibraryPicker(_store.MediaLibrary);
    }

    private void OnStorePlaylistsChanged(IReadOnlyList<PlaylistDto> playlists) =>
        Dispatcher.BeginInvoke(() => ApplyPlaylists(playlists));

    private void OnStoreMediaChanged(IReadOnlyList<MediaItemDto> media) =>
        Dispatcher.BeginInvoke(() => ApplyLibraryPicker(media));

    private void ApplyLibraryPicker(IReadOnlyList<MediaItemDto> media)
    {
        PlaylistLibraryPickerCombo.ItemsSource = media;
        if (media.Count > 0 && PlaylistLibraryPickerCombo.SelectedItem == null)
            PlaylistLibraryPickerCombo.SelectedIndex = 0;
    }

    private void ApplyPlaylists(IReadOnlyList<PlaylistDto> playlists)
    {
        _playlists = playlists.ToList();
        if (_selectedPlaylistId == null || !_playlists.Any(p => p.Id == _selectedPlaylistId))
            _selectedPlaylistId = _playlists.FirstOrDefault()?.Id;

        var active = SelectedPlaylist;
        PlaylistItemsDataGrid.ItemsSource = null;
        PlaylistItemsDataGrid.ItemsSource = active?.Items;
        RebuildManagerPlaylistTabs();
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
                    MaxWidth = 140
                },
                Padding = new Thickness(12, 4, 12, 4),
                Margin = new Thickness(0, 0, 2, 0),
                FontSize = 11,
                FontWeight = isActive ? FontWeights.Bold : FontWeights.SemiBold,
                Foreground = isActive ? Brushes.White : new SolidColorBrush(Color.FromRgb(203, 213, 225)),
                Background = new SolidColorBrush(isActive ? Color.FromRgb(30, 136, 229) : Color.FromRgb(22, 32, 48)),
                BorderBrush = new SolidColorBrush(isActive ? Color.FromRgb(96, 165, 250) : Color.FromRgb(51, 65, 85)),
                BorderThickness = new Thickness(1, 1, 1, 0),
                Cursor = Cursors.Hand,
                ToolTip = $"{playlist.Name} ({playlist.Items.Count} tracks) — Left-click to view • Right-click for Rename, Delete or Load to On-Air"
            };
            tabBtn.Click += (_, _) =>
            {
                _selectedPlaylistId = playlist.Id;
                PlaylistItemsDataGrid.ItemsSource = null;
                PlaylistItemsDataGrid.ItemsSource = playlist.Items;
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
                    await _store.Client.SavePlaylistAsync(playlist with { Name = entered.Trim() });
                    _selectedPlaylistId = playlist.Id;
                    await _store.RefreshPlaylistsAsync();
                };
                var load = new MenuItem { Header = "Load to On-Air" };
                load.Click += async (_, _) =>
                {
                    if (_store == null) return;
                    await _store.Client.LoadPlaylistToQueueAsync(playlist.Id, replace: true);
                    await _store.RefreshQueueAsync();
                    PlaylistLoadedToOnAir?.Invoke();
                    StatusMessageChanged?.Invoke($"Loaded '{playlist.Name}' to On-Air Broadcast Playlist.");
                };
                var del = new MenuItem { Header = "Delete" };
                del.Click += async (_, _) =>
                {
                    if (_store == null) return;
                    if (MessageBox.Show($"Delete playlist '{playlist.Name}'?", "Delete Playlist", MessageBoxButton.YesNo, MessageBoxImage.Warning) != MessageBoxResult.Yes) return;
                    await _store.Client.DeletePlaylistAsync(playlist.Id);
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
        await _store.Client.SavePlaylistAsync(newPl);
        _selectedPlaylistId = newPl.Id;
        await _store.RefreshPlaylistsAsync();
        StatusMessageChanged?.Invoke($"Created new playlist '{newPl.Name}'.");
    }

    private async void LoadSelectedPlaylist_Click(object sender, RoutedEventArgs e)
    {
        if (_store == null || SelectedPlaylist == null) return;
        await _store.Client.LoadPlaylistToQueueAsync(SelectedPlaylist.Id, replace: false);
        await _store.RefreshQueueAsync();
        StatusMessageChanged?.Invoke($"Loaded playlist '{SelectedPlaylist.Name}' ({SelectedPlaylist.Items.Count} tracks) into Broadcast Playlist.");
    }

    public async Task AddMediaToSelectedPlaylistAsync(MediaItemDto media)
    {
        if (_store == null) return;
        var targetPl = SelectedPlaylist ?? new PlaylistDto
        {
            Id = $"PL-{Guid.NewGuid().ToString("N")[..8].ToUpperInvariant()}",
            Name = "Main Station Playlist",
            IsFallback = true,
            Items = new List<PlaylistItemDto>()
        };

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

        await _store.Client.SavePlaylistAsync(targetPl);
        _selectedPlaylistId = targetPl.Id;
        await _store.RefreshPlaylistsAsync();
        StatusMessageChanged?.Invoke($"Added '{media.Title}' to playlist '{targetPl.Name}'.");
    }

    private async void AddComboTrackToPlaylist_Click(object sender, RoutedEventArgs e)
    {
        if (PlaylistLibraryPickerCombo.SelectedItem is not MediaItemDto media)
        {
            MessageBox.Show("Select a track from the 'Library' dropdown (or click '+ Add Files' above to pick audio files directly from your computer).", "Select Track", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }
        await AddMediaToSelectedPlaylistAsync(media);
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
        var audioFiles = StudioUiHelpers.ExpandAudioFiles(rawPaths);

        foreach (var file in audioFiles)
        {
            var dto = StudioUiHelpers.BuildMediaDtoFromFilePath(file, catId, catName);
            var imported = await _store.Client.ImportMediaFileAsync(dto);
            if (imported != null)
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
                    CrossfadeMs = 1500
                });
            }
        }

        await _store.Client.SavePlaylistAsync(targetPl);
        _selectedPlaylistId = targetPl.Id;
        await _store.RefreshMediaAsync();
        await _store.RefreshPlaylistsAsync();
        StatusMessageChanged?.Invoke($"Added {audioFiles.Count} track(s) to playlist '{targetPl.Name}'.");
    }

    private async void AddFilesToSelectedPlaylist_Click(object sender, RoutedEventArgs e)
    {
        var dlg = new OpenFileDialog
        {
            Title = "Add Audio Files to Selected Playlist",
            Filter = "Supported Audio (*.wav;*.mp3;*.flac;*.ogg;*.aac;*.m4a)|*.wav;*.mp3;*.flac;*.ogg;*.aac;*.m4a|All Files (*.*)|*.*",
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
        if (e.Data.GetDataPresent(DataFormats.FileDrop) &&
            e.Data.GetData(DataFormats.FileDrop) is string[] paths &&
            paths.Length > 0)
        {
            await AddExternalPathsToSelectedPlaylistAsync(paths);
        }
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
