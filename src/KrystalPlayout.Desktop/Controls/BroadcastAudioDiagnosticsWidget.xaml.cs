using System.Windows;
using System.Windows.Controls;
using KrystalPlayout.Shared;

namespace KrystalPlayout.Desktop.Controls;

public partial class BroadcastAudioDiagnosticsWidget : UserControl
{
    private StudioStateStore? _store;

    public event Action<string>? StatusMessageChanged;
    public event Func<Task>? FullRefreshRequested;

    public BroadcastAudioDiagnosticsWidget()
    {
        InitializeComponent();
    }

    public void AttachStateStore(StudioStateStore store)
    {
        if (_store != null)
            _store.AudioDevicesChanged -= OnStoreDevicesChanged;

        _store = store;
        _store.AudioDevicesChanged += OnStoreDevicesChanged;
        AudioDevicesDataGrid.ItemsSource = _store.AudioDevices;
    }

    private void OnStoreDevicesChanged(IReadOnlyList<AudioDeviceDto> devices) =>
        Dispatcher.BeginInvoke(() => AudioDevicesDataGrid.ItemsSource = devices);

    private async void SwitchSelectedAudioDevice_Click(object sender, RoutedEventArgs e)
    {
        if (_store == null || AudioDevicesDataGrid.SelectedItem is not AudioDeviceDto dev) return;
        var res = await _store.Client.SwitchAudioDeviceWithResultAsync(dev);
        await _store.RefreshAudioDevicesAsync();
        StatusMessageChanged?.Invoke(res.Ok ? $"✔ {res.Message}" : $"⚠ Audio switch failed: {res.Message}");
    }

    private async void SwitchSelectedMonitorDevice_Click(object sender, RoutedEventArgs e)
    {
        if (_store == null || AudioDevicesDataGrid.SelectedItem is not AudioDeviceDto dev) return;
        var res = await _store.Client.SwitchMonitorDeviceWithResultAsync(dev);
        await _store.RefreshAudioDevicesAsync();
        StatusMessageChanged?.Invoke(res.Ok ? $"✔ {res.Message}" : $"⚠ Monitor switch failed: {res.Message}");
    }

    private async void RefreshAllData_Click(object sender, RoutedEventArgs e)
    {
        if (FullRefreshRequested != null)
            await FullRefreshRequested();
        else if (_store != null)
            await _store.RefreshAllAsync();
    }
}
