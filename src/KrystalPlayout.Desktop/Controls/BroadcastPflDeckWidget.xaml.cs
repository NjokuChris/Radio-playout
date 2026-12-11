using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using KrystalPlayout.Shared;

namespace KrystalPlayout.Desktop.Controls;

public partial class BroadcastPflDeckWidget : UserControl
{
    private StudioStateStore? _store;
    private PrelistenStatusDto _lastStatus = new();
    private bool _suppressVolumeEvent;
    private bool _suppressScrubEvent;

    public bool IsLocked => PreviewPanelLockCheck?.IsChecked == true;
    public event Action<string>? StatusMessageChanged;

    public BroadcastPflDeckWidget()
    {
        InitializeComponent();
    }

    public void AttachStateStore(StudioStateStore store)
    {
        if (_store != null)
            _store.PrelistenChanged -= OnStorePrelistenChanged;

        _store = store;
        _store.PrelistenChanged += OnStorePrelistenChanged;
        if (_store.PrelistenStatus != null)
            UpdatePrelistenUi(_store.PrelistenStatus);
    }

    private void OnStorePrelistenChanged(PrelistenStatusDto pfl) =>
        Dispatcher.BeginInvoke(() => UpdatePrelistenUi(pfl));

    public void UpdatePrelistenUi(PrelistenStatusDto pfl)
    {
        _lastStatus = pfl;
        PrelistenStateBadgeText.Text = pfl.Status.ToString().ToUpperInvariant();
        PrelistenStateBadgeText.Foreground = new SolidColorBrush(
            pfl.Status == PlaybackStatus.Playing ? Color.FromRgb(0, 230, 118) :
            pfl.Status == PlaybackStatus.Paused ? Color.FromRgb(255, 179, 0) :
            Color.FromRgb(138, 155, 178));

        if (pfl.CurrentMedia != null)
        {
            PrelistenTitleText.Text = $"{pfl.CurrentMedia.Title} — {pfl.CurrentMedia.Artist} ({pfl.CurrentMedia.MediaNumber})";
            string cueOutStr = pfl.CueOutMs > 0 ? $"{pfl.CueOutMs} ms" : "End";
            PrelistenSubtitleText.Text = $"Monitor: {pfl.MonitorDeviceName} • Cue In: {pfl.CueInMs} ms | Cue Out: {cueOutStr}";
        }
        else
        {
            PrelistenTitleText.Text = "Select any track and click '🎧 Cue / PFL' to audition off-air";
            PrelistenSubtitleText.Text = $"Monitor: {pfl.MonitorDeviceName} • Isolated from On-Air";
        }

        PrelistenElapsedText.Text = TimeSpan.FromMilliseconds(Math.Max(0, pfl.ElapsedMs)).ToString(@"mm\:ss\.f");
        PrelistenRemainingText.Text = "-" + TimeSpan.FromMilliseconds(Math.Max(0, pfl.RemainingMs)).ToString(@"mm\:ss\.f");

        _suppressScrubEvent = true;
        PrelistenScrubSlider.Maximum = Math.Max(1, pfl.TotalDurationMs);
        PrelistenScrubSlider.Value = Math.Clamp(pfl.ElapsedMs, 0, Math.Max(1, pfl.TotalDurationMs));
        _suppressScrubEvent = false;

        double lPct = Math.Clamp((pfl.LeftLevelDb + 60.0) / 60.0 * 100.0, 0, 100);
        double rPct = Math.Clamp((pfl.RightLevelDb + 60.0) / 60.0 * 100.0, 0, 100);
        PrelistenLeftVuBar.Value = lPct;
        PrelistenRightVuBar.Value = rPct;
        PrelistenVuText.Text = $"{Math.Max(pfl.LeftLevelDb, pfl.RightLevelDb):F0} dB";

        _suppressVolumeEvent = true;
        PrelistenVolumeSlider.Value = pfl.VolumeDb;
        _suppressVolumeEvent = false;
    }

    public async Task TogglePrelistenMediaAsync(string mediaId, long? startAtMs = null)
    {
        if (_store == null) return;
        if (_lastStatus.Status == PlaybackStatus.Playing &&
            string.Equals(_lastStatus.CurrentMedia?.Id, mediaId, StringComparison.OrdinalIgnoreCase))
        {
            await StopPrelistenAsync();
            return;
        }

        Visibility = Visibility.Visible;
        var res = await _store.Client.StartPrelistenAsync(mediaId, startAtMs);
        if (res != null) _store.UpdatePrelistenStatus(res);
    }

    public async Task StartPrelistenFileAsync(string filePath, string? title = null, long durationMs = 0, long? startAtMs = null)
    {
        if (_store == null || string.IsNullOrWhiteSpace(filePath)) return;
        Visibility = Visibility.Visible;
        var res = await _store.Client.StartPrelistenFileWithResultAsync(filePath, title, durationMs, startAtMs);
        if (res.Ok && res.Data != null)
        {
            _store.UpdatePrelistenStatus(res.Data);
        }
        else
        {
            StatusMessageChanged?.Invoke($"⚠ PFL preview failed: {res.Message}");
        }
    }

    public async Task StopPrelistenAsync()
    {
        if (_store == null) return;
        var stopped = await _store.Client.StopPrelistenAsync();
        if (stopped != null) _store.UpdatePrelistenStatus(stopped);
    }

    private async void PrelistenPlayPause_Click(object sender, RoutedEventArgs e)
    {
        if (_store == null) return;
        if (_lastStatus.Status == PlaybackStatus.Stopped && _lastStatus.CurrentMedia != null)
        {
            var res = await _store.Client.StartPrelistenAsync(_lastStatus.CurrentMedia.Id);
            if (res != null) _store.UpdatePrelistenStatus(res);
        }
        else
        {
            var res = await _store.Client.TogglePausePrelistenAsync();
            if (res != null) _store.UpdatePrelistenStatus(res);
        }
    }

    private async void PrelistenStop_Click(object sender, RoutedEventArgs e) =>
        await StopPrelistenAsync();

    private async void PrelistenStepBack_Click(object sender, RoutedEventArgs e)
    {
        if (_store == null) return;
        long target = Math.Max(0, _lastStatus.ElapsedMs - 5000);
        var res = await _store.Client.SeekPrelistenAsync(target);
        if (res != null) _store.UpdatePrelistenStatus(res);
    }

    private async void PrelistenStepForward_Click(object sender, RoutedEventArgs e)
    {
        if (_store == null) return;
        long target = Math.Min(_lastStatus.TotalDurationMs, _lastStatus.ElapsedMs + 5000);
        var res = await _store.Client.SeekPrelistenAsync(target);
        if (res != null) _store.UpdatePrelistenStatus(res);
    }

    private async void PrelistenLast10Sec_Click(object sender, RoutedEventArgs e)
    {
        if (_store == null || _lastStatus.TotalDurationMs <= 0) return;
        long targetMs = Math.Max(0, _lastStatus.TotalDurationMs - 10000);
        var res = await _store.Client.SeekPrelistenAsync(targetMs);
        if (res != null) _store.UpdatePrelistenStatus(res);
        StatusMessageChanged?.Invoke("🎧 Previewing final 10 seconds on PFL/Cue bus.");
    }

    private async void PrelistenScrubSlider_MouseUp(object sender, MouseButtonEventArgs e)
    {
        if (_store == null) return;
        var res = await _store.Client.SeekPrelistenAsync((long)PrelistenScrubSlider.Value);
        if (res != null) _store.UpdatePrelistenStatus(res);
    }

    private void PrelistenScrubSlider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (_suppressScrubEvent) return;
        PrelistenElapsedText.Text = TimeSpan.FromMilliseconds(Math.Max(0, e.NewValue)).ToString(@"mm\:ss\.f");
    }

    private async void PrelistenVolumeSlider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (_suppressVolumeEvent || _store == null) return;
        try { await _store.Client.SetPrelistenVolumeAsync(e.NewValue); } catch { }
    }

    private async void PrelistenSetCueIn_Click(object sender, RoutedEventArgs e)
    {
        if (_store == null || _lastStatus.CurrentMedia == null) return;
        long cueIn = _lastStatus.ElapsedMs;
        var updated = await _store.Client.SaveCuePointsAsync(_lastStatus.CurrentMedia.Id, cueInMs: cueIn);
        if (updated != null)
        {
            _store.UpdatePrelistenStatus(_lastStatus with { CurrentMedia = updated, CueInMs = updated.CueInMs });
            await _store.RefreshMediaAsync();
        }
    }

    private async void PrelistenSetCueOut_Click(object sender, RoutedEventArgs e)
    {
        if (_store == null || _lastStatus.CurrentMedia == null) return;
        long cueOut = _lastStatus.ElapsedMs;
        var updated = await _store.Client.SaveCuePointsAsync(_lastStatus.CurrentMedia.Id, cueOutMs: cueOut);
        if (updated != null)
        {
            _store.UpdatePrelistenStatus(_lastStatus with { CurrentMedia = updated, CueOutMs = updated.CueOutMs });
            await _store.RefreshMediaAsync();
        }
    }

    private async void PrelistenResetCue_Click(object sender, RoutedEventArgs e)
    {
        if (_store == null || _lastStatus.CurrentMedia == null) return;
        var updated = await _store.Client.SaveCuePointsAsync(_lastStatus.CurrentMedia.Id, cueInMs: 0, cueOutMs: 0);
        if (updated != null)
        {
            _store.UpdatePrelistenStatus(_lastStatus with { CurrentMedia = updated, CueInMs = 0, CueOutMs = 0 });
            await _store.RefreshMediaAsync();
        }
    }
}
