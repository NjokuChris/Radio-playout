using System.Windows;
using System.Windows.Controls;
using Microsoft.Win32;
using KrystalPlayout.Shared;

namespace KrystalPlayout.Desktop.Controls;

public partial class BroadcastMediaVaultWidget : UserControl
{
    private StudioStateStore? _store;

    public event Func<string, Task>? CueMediaRequested;
    public event Func<MediaItemDto, Task>? AddToSelectedPlaylistRequested;
    public event Action<string>? StatusMessageChanged;

    public BroadcastMediaVaultWidget()
    {
        InitializeComponent();
    }

    public (int CategoryId, string CategoryName) GetSelectedImportCategory()
    {
        if (ImportCategoryCombo?.SelectedItem is ComboBoxItem cbi &&
            cbi.Tag is string tagStr &&
            int.TryParse(tagStr, out int catId))
        {
            return (catId, cbi.Content?.ToString() ?? "Music");
        }
        return ((int)MediaCategoryType.Music, "Music");
    }

    public void AttachStateStore(StudioStateStore store)
    {
        if (_store != null)
        {
            _store.MediaLibraryChanged -= OnStoreMediaChanged;
            _store.StationTimeZoneChanged -= OnStoreStationTimeZoneChanged;
        }

        _store = store;
        _store.MediaLibraryChanged += OnStoreMediaChanged;
        _store.StationTimeZoneChanged += OnStoreStationTimeZoneChanged;
        ApplyFilteredMedia(_store.MediaLibrary);
    }

    private void OnStoreStationTimeZoneChanged(string _) =>
        Dispatcher.BeginInvoke(() => { if (_store != null) ApplyFilteredMedia(_store.MediaLibrary); });

    private void OnStoreMediaChanged(IReadOnlyList<MediaItemDto> media) =>
        Dispatcher.BeginInvoke(() => ApplyFilteredMedia(media));

    private void ApplyFilteredMedia(IReadOnlyList<MediaItemDto> media)
    {
        string q = MediaSearchBox?.Text?.Trim() ?? string.Empty;
        IEnumerable<MediaItemDto> filtered = string.IsNullOrWhiteSpace(q)
            ? media
            : media.Where(m =>
                m.Title.Contains(q, StringComparison.OrdinalIgnoreCase) ||
                m.Artist.Contains(q, StringComparison.OrdinalIgnoreCase) ||
                m.MediaNumber.Contains(q, StringComparison.OrdinalIgnoreCase));

        MediaLibraryDataGrid.ItemsSource = filtered.Select(m => new MediaVaultRow(
            m,
            m.MediaNumber,
            m.Title,
            m.Artist,
            m.CategoryName,
            m.FormattedDuration,
            m.PlayCount,
            BroadcastDisplayHelper.FormatLastPlayed(m.LastPlayedUtc, _store))).ToList();
    }

    private MediaItemDto? GetSelectedMedia() =>
        (MediaLibraryDataGrid.SelectedItem as MediaVaultRow)?.Media
        ?? MediaLibraryDataGrid.SelectedItem as MediaItemDto;

    private sealed record MediaVaultRow(
        MediaItemDto Media,
        string MediaNumber,
        string Title,
        string Artist,
        string CategoryName,
        string FormattedDuration,
        int PlayCount,
        string LastPlayedDisplay);

    public async Task<int> ImportPathsAsync(IEnumerable<string> rawPaths, bool enqueueAfterImport)
    {
        if (_store == null) return 0;
        var (catId, catName) = GetSelectedImportCategory();
        var audioFiles = StudioUiHelpers.ScanAudioPaths(rawPaths, out var scanErrors);
        if (audioFiles.Count == 0)
        {
            StatusMessageChanged?.Invoke(scanErrors.Count > 0
                ? $"⚠ Import failed: {scanErrors[0]}"
                : "⚠ No supported audio files found.");
            return 0;
        }

        var dtos = audioFiles.Select(f => StudioUiHelpers.BuildMediaDtoFromFilePath(f, catId, catName)).ToList();
        var batchRes = await _store.Client.ImportMediaBatchAsync(dtos);
        if (!batchRes.Ok || batchRes.Data == null)
        {
            StatusMessageChanged?.Invoke($"⚠ Import failed: {batchRes.Message}");
            return 0;
        }

        var assets = batchRes.Data.Results.Where(r => r.Ok && r.Asset != null).Select(r => r.Asset!).ToList();
        string msg = StudioUiHelpers.FormatBatchImportSummary(batchRes.Data, scanErrors);

        if (enqueueAfterImport && assets.Count > 0)
        {
            var insRes = await _store.ExecuteRundownCommandAsync(new RundownCommandRequestDto
            {
                Command = assets.Count == 1 ? RundownCommandType.Insert : RundownCommandType.InsertBatch,
                MediaId = assets.Count == 1 ? assets[0].Id : null,
                MediaIds = assets.Count > 1 ? assets.Select(a => a.Id).ToList() : new List<string>(),
                PositionMode = RundownInsertPositionMode.End,
                Source = PlaybackSourceType.LiveAssistManual,
                OperatedBy = _store.CurrentUsername
            });
            msg = insRes.Ok ? $"{msg} Queued {insRes.AffectedItemIds.Count} item(s)." : $"{msg} Queue issue: {insRes.Message}";
        }

        await _store.RefreshMediaAsync();
        StatusMessageChanged?.Invoke(msg);
        return assets.Count;
    }

    private async void MediaSearchBox_TextChanged(object sender, TextChangedEventArgs e)
    {
        if (_store == null) return;
        try { ApplyFilteredMedia(await _store.Client.GetMediaAsync(MediaSearchBox.Text)); } catch { }
    }

    private async void ImportAudioFiles_Click(object sender, RoutedEventArgs e)
    {
        var dlg = new OpenFileDialog
        {
            Title = "Import Broadcast Audio Files",
            Filter = "Supported Audio (*.wav;*.mp3;*.flac;*.ogg;*.aac;*.m4a)|*.wav;*.mp3;*.flac;*.ogg;*.aac;*.m4a|All Files (*.*)|*.*",
            Multiselect = true
        };
        if (dlg.ShowDialog() == true)
            await ImportPathsAsync(dlg.FileNames, enqueueAfterImport: false);
    }

    private async void ImportAudioFolder_Click(object sender, RoutedEventArgs e)
    {
        var dlg = new OpenFolderDialog { Title = "Select Audio Folder to Scan (Includes Subfolders)", Multiselect = true };
        if (dlg.ShowDialog() == true)
            await ImportPathsAsync(dlg.FolderNames, enqueueAfterImport: false);
    }

    private async void MediaLibraryDataGrid_Drop(object sender, DragEventArgs e)
    {
        if (e.Data.GetDataPresent(DataFormats.FileDrop) &&
            e.Data.GetData(DataFormats.FileDrop) is string[] paths &&
            paths.Length > 0)
        {
            await ImportPathsAsync(paths, enqueueAfterImport: false);
        }
    }

    private async void PrelistenSelectedMedia_Click(object sender, RoutedEventArgs e)
    {
        if (GetSelectedMedia() is MediaItemDto media && CueMediaRequested != null)
            await CueMediaRequested(media.Id);
    }

    private async void EnqueueSelectedMediaNext_Click(object sender, RoutedEventArgs e)
    {
        if (_store != null && GetSelectedMedia() is MediaItemDto media)
        {
            var res = await _store.ExecuteRundownCommandAsync(new RundownCommandRequestDto
            {
                Command = RundownCommandType.Insert,
                MediaId = media.Id,
                PositionMode = RundownInsertPositionMode.Next,
                Source = PlaybackSourceType.LiveAssistManual,
                OperatedBy = _store.CurrentUsername
            });
            StatusMessageChanged?.Invoke(res.Ok ? $"✔ {res.Message}" : $"⚠ {res.Message}");
        }
    }

    private async void EnqueueSelectedMediaEnd_Click(object sender, RoutedEventArgs e)
    {
        if (_store != null && GetSelectedMedia() is MediaItemDto media)
        {
            var res = await _store.ExecuteRundownCommandAsync(new RundownCommandRequestDto
            {
                Command = RundownCommandType.Insert,
                MediaId = media.Id,
                PositionMode = RundownInsertPositionMode.End,
                Source = PlaybackSourceType.LiveAssistManual,
                OperatedBy = _store.CurrentUsername
            });
            StatusMessageChanged?.Invoke(res.Ok ? $"✔ {res.Message}" : $"⚠ {res.Message}");
        }
    }

    private async void AddSelectedLibraryMediaToPlaylist_Click(object sender, RoutedEventArgs e)
    {
        if (GetSelectedMedia() is MediaItemDto media && AddToSelectedPlaylistRequested != null)
            await AddToSelectedPlaylistRequested(media);
    }

    private async void DeleteSelectedMedia_Click(object sender, RoutedEventArgs e)
    {
        if (_store == null || GetSelectedMedia() is not MediaItemDto media) return;

        var safety = await _store.Client.CheckMediaDeletionSafetyAsync(media.Id);
        if (safety != null && !safety.CanDelete)
        {
            MessageBox.Show(safety.Reason, "Cannot Delete Referenced Asset", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        var confirm = MessageBox.Show(
            $"Remove '{media.Title}' from the Krystal Playout database?\n\n(Physical audio file on disk will NOT be deleted.)",
            "Confirm Safe Media Record Removal",
            MessageBoxButton.YesNo,
            MessageBoxImage.Question);

        if (confirm != MessageBoxResult.Yes) return;

        var (ok, msg) = await _store.Client.SafeDeleteMediaAssetAsync(media.Id, deletePhysicalFile: false, role: _store.CurrentRole);
        StatusMessageChanged?.Invoke(ok ? $"✔ {msg}" : $"⚠ {msg}");
        if (ok) await _store.RefreshMediaAsync();
    }
}
