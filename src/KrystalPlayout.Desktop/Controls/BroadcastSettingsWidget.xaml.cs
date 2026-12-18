using System.Diagnostics;
using System.Security.Cryptography;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using KrystalPlayout.Shared;

namespace KrystalPlayout.Desktop.Controls;

public partial class BroadcastSettingsWidget : UserControl
{
    private StudioStateStore? _store;

    public string CloseAction => (SettingCloseActionCombo?.SelectedItem as ComboBoxItem)?.Tag?.ToString() ?? "Ask";
    public bool AskOnClose => SettingAskOnCloseCheck?.IsChecked != false;
    public string RtmsBaseUrl => SettingRtmsUrlBox?.Text?.Trim() ?? "http://127.0.0.1:8000/api";

    public event Action<string>? StatusMessageChanged;
    public event Action<string, bool>? CartHotkeySettingsLoaded;
    public event Action<WorkspaceDensity>? WorkspaceDensityChanged;
    public event Func<Task>? RtmsSyncRequested;
    public event Func<Task>? FullRefreshRequested;

    private bool _suppressDensityComboEvent;
    private string _pendingStationLogoBase64 = string.Empty;
    private long _logoEditEpoch;

    public BroadcastSettingsWidget()
    {
        InitializeComponent();
    }

    public void AttachStateStore(StudioStateStore store) => _store = store;

    public void SetWorkspaceDensitySelection(WorkspaceDensity density)
    {
        if (SettingWorkspaceDensityCombo == null) return;
        _suppressDensityComboEvent = true;
        SelectComboByContentOrTag(SettingWorkspaceDensityCombo, density.ToString());
        _suppressDensityComboEvent = false;
    }

    private void SettingWorkspaceDensityCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_suppressDensityComboEvent || SettingWorkspaceDensityCombo?.SelectedItem is not ComboBoxItem item) return;
        if (Enum.TryParse<WorkspaceDensity>(item.Tag?.ToString(), ignoreCase: true, out var density))
            WorkspaceDensityChanged?.Invoke(density);
    }

    private void SettingsCategory_Checked(object sender, RoutedEventArgs e)
    {
        if (SettingsPageGeneral == null) return;
        if (sender is not RadioButton rb || rb.Tag is not string tagStr || !int.TryParse(tagStr, out int catIdx))
            return;

        SettingsPageGeneral.Visibility = catIdx == 0 ? Visibility.Visible : Visibility.Collapsed;
        SettingsPagePlayback.Visibility = catIdx == 1 ? Visibility.Visible : Visibility.Collapsed;
        SettingsPageSilence.Visibility = catIdx == 2 ? Visibility.Visible : Visibility.Collapsed;
        SettingsPageScheduler.Visibility = catIdx == 3 ? Visibility.Visible : Visibility.Collapsed;
        SettingsPageApi.Visibility = catIdx == 4 ? Visibility.Visible : Visibility.Collapsed;
        SettingsPageMaintenance.Visibility = catIdx == 5 ? Visibility.Visible : Visibility.Collapsed;
    }

    private void PopulateTimeZonesIfNeeded()
    {
        if (SettingTimeZoneCombo.Items.Count > 0) return;
        foreach (var tz in TimeZoneInfo.GetSystemTimeZones())
        {
            SettingTimeZoneCombo.Items.Add(new ComboBoxItem { Content = $"{tz.DisplayName}", Tag = tz.Id });
        }
    }

    private static bool ParseBoolSetting(Dictionary<string, string?> settings, string key, bool fallback) =>
        settings.TryGetValue(key, out var raw) && bool.TryParse(raw, out bool val) ? val : fallback;

    private static void SelectComboByContentOrTag(ComboBox combo, string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return;
        foreach (ComboBoxItem item in combo.Items)
        {
            if (string.Equals(item.Tag?.ToString(), value, StringComparison.OrdinalIgnoreCase) ||
                string.Equals(item.Content?.ToString(), value, StringComparison.OrdinalIgnoreCase))
            {
                combo.SelectedItem = item;
                return;
            }
        }
    }

    public async Task LoadSettingsAsync()
    {
        if (_store == null) return;
        PopulateTimeZonesIfNeeded();
        long startLogoEpoch = _logoEditEpoch;
        var settings = await _store.Client.GetSystemSettingsAsync();

        if (settings.TryGetValue("StationName", out var stName) && !string.IsNullOrWhiteSpace(stName))
        {
            SettingStationNameBox.Text = stName;
            _store.SetStationName(stName);
        }
        if (_logoEditEpoch == startLogoEpoch)
        {
            _pendingStationLogoBase64 = settings.TryGetValue("StationLogoBase64", out var stLogo) && stLogo != null
                ? stLogo.Trim()
                : string.Empty;
            UpdateLogoPreview(_pendingStationLogoBase64);
            _store.SetStationLogoBase64(_pendingStationLogoBase64);
        }
        SettingStartWithWindowsCheck.IsChecked = ParseBoolSetting(settings, "StartWithWindows", false);
        SettingAskOnCloseCheck.IsChecked = ParseBoolSetting(settings, "AskOnClose", true);
        SettingKeepScheduledCheck.IsChecked = ParseBoolSetting(settings, "KeepScheduledTracksOnExit", true);
        if (settings.TryGetValue("VoiceTrackFolder", out var vtFolder) && !string.IsNullOrWhiteSpace(vtFolder))
            SettingVoiceTrackFolderBox.Text = vtFolder;
        if (settings.TryGetValue("ProcessPriority", out var prio))
            SelectComboByContentOrTag(SettingProcessPriorityCombo, prio);
        if (settings.TryGetValue("CloseAction", out var closeAct))
            SelectComboByContentOrTag(SettingCloseActionCombo, closeAct);
        if (settings.TryGetValue("VolumeScale", out var volScale))
            SelectComboByContentOrTag(SettingVolumeScaleCombo, volScale);

        if (settings.TryGetValue("DefaultCrossfadeMs", out var cf) && !string.IsNullOrWhiteSpace(cf))
            SettingCrossfadeMsBox.Text = cf;
        if (settings.TryGetValue("OperatingMode", out var opMode))
            SelectComboByContentOrTag(SettingDefaultModeCombo, opMode);
        SettingAutoPlayBootCheck.IsChecked = ParseBoolSetting(settings, "AutoPlayOnServiceBoot", false);

        if (settings.TryGetValue("SilenceThresholdDb", out var sthr) && !string.IsNullOrWhiteSpace(sthr))
            SettingSilenceThresholdBox.Text = sthr;
        if (settings.TryGetValue("SilenceTimeoutSeconds", out var sto) && !string.IsNullOrWhiteSpace(sto))
            SettingSilenceTimeoutBox.Text = sto;
        SettingSilenceAutoRecoveryCheck.IsChecked = ParseBoolSetting(settings, "SilenceAutoRecoveryEnabled", true);

        if (settings.TryGetValue("TimeZoneId", out var tzId) && !string.IsNullOrWhiteSpace(tzId))
            SelectComboByContentOrTag(SettingTimeZoneCombo, tzId);
        else
            SelectComboByContentOrTag(SettingTimeZoneCombo, TimeZoneInfo.Local.Id);

        SettingApiEnabledCheck.IsChecked = ParseBoolSetting(settings, "ApiEnabled", true);
        if (settings.TryGetValue("ApiHost", out var apiHost) && !string.IsNullOrWhiteSpace(apiHost))
            SettingApiHostBox.Text = apiHost;
        if (settings.TryGetValue("ApiPort", out var apiPort) && !string.IsNullOrWhiteSpace(apiPort))
            SettingApiPortBox.Text = apiPort;
        if (settings.TryGetValue("ApiKey", out var apiKey) && apiKey != null)
            SettingApiKeyBox.Text = apiKey;
        SettingApiCorsCheck.IsChecked = ParseBoolSetting(settings, "ApiCorsEnabled", true);

        if (settings.TryGetValue("RtmsBaseUrl", out var rurl) && !string.IsNullOrWhiteSpace(rurl))
            SettingRtmsUrlBox.Text = rurl;
        if (settings.TryGetValue("RtmsApiKey", out var rkey) && rkey != null)
            SettingRtmsApiKeyBox.Text = rkey;
        if (settings.TryGetValue("RtmsSyncIntervalSeconds", out var rint) && !string.IsNullOrWhiteSpace(rint))
            SettingRtmsSyncIntervalBox.Text = rint;
        SettingRtmsAutoSyncCheck.IsChecked = ParseBoolSetting(settings, "RtmsAutoSyncEnabled", true);

        if (settings.TryGetValue("_DatabasePath", out var dbPath) && !string.IsNullOrWhiteSpace(dbPath))
            SettingDatabasePathBox.Text = dbPath;

        string activeHost = string.IsNullOrWhiteSpace(SettingApiHostBox.Text) ? "127.0.0.1" : SettingApiHostBox.Text.Trim();
        string activePort = string.IsNullOrWhiteSpace(SettingApiPortBox.Text) ? "5188" : SettingApiPortBox.Text.Trim();
        LocalApiTestStatusText.Text = $"Active endpoint: http://{activeHost}:{activePort}/api/v1  •  Hub: /hubs/playout";

        string hotkeyMod = settings.TryGetValue("CartHotkeyModifier", out var modVal) && !string.IsNullOrWhiteSpace(modVal) ? modVal : "None";
        bool singleCart = ParseBoolSetting(settings, "CartPlayOnlyOneAtATime", false);
        CartHotkeySettingsLoaded?.Invoke(hotkeyMod, singleCart);

        await LoadNowPlayingConfigAsync();
    }

    public async Task LoadNowPlayingConfigAsync()
    {
        if (_store == null) return;
        try
        {
            var np = await _store.Client.GetNowPlayingConfigAsync();
            if (np == null) return;
            SettingNpEnabledCheck.IsChecked = np.Enabled;
            SettingNpSkipAdsCheck.IsChecked = np.SkipCommercials;
            SettingNpTextFileBox.Text = np.TextFilePath;
            SettingNpJsonFileBox.Text = np.JsonFilePath;
            SettingNpTemplateBox.Text = np.TextTemplate;
            SettingNpWebhookCheck.IsChecked = np.WebhookEnabled;
            SettingNpWebhookUrlBox.Text = np.WebhookUrl;
            NowPlayingStatusText.Text = np.LastExportSummary;
        }
        catch { }
    }

    private async void ReloadSettings_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            await LoadSettingsAsync();
            SettingsSavedFeedbackText.Text = $"↻ Reloaded settings from service at {DateTime.Now:HH:mm:ss}";
        }
        catch (Exception ex)
        {
            SettingsSavedFeedbackText.Text = $"⚠ Reload failed: {ex.Message}";
        }
    }

    private void UploadStationLogo_Click(object sender, RoutedEventArgs e)
    {
        var dlg = new Microsoft.Win32.OpenFileDialog
        {
            Title = "Upload Station Logo",
            Filter = StudioUiHelpers.ImageFileDialogFilter,
            Multiselect = false
        };
        if (dlg.ShowDialog() != true) return;

        if (!ApplyUploadedLogoFile(dlg.FileName, out string error))
        {
            SettingsSavedFeedbackText.Text = $"⚠ {error}";
            SettingsSavedFeedbackText.Foreground = new SolidColorBrush(Color.FromRgb(248, 113, 113));
            StatusMessageChanged?.Invoke(SettingsSavedFeedbackText.Text);
            return;
        }

        SettingsSavedFeedbackText.Text = "Station logo loaded — click Apply & Save Settings to publish.";
        SettingsSavedFeedbackText.Foreground = new SolidColorBrush(Color.FromRgb(96, 165, 250));
        StatusMessageChanged?.Invoke("Station logo preview updated — click Apply & Save to persist.");
    }

    internal bool ApplyUploadedLogoFile(string filePath, out string error)
    {
        if (!StudioUiHelpers.TryEncodeStationLogoToBase64(filePath, out string base64, out error))
            return false;

        _logoEditEpoch++;
        _pendingStationLogoBase64 = base64;
        UpdateLogoPreview(base64);
        return true;
    }

    internal void ResetStationLogo_Click(object sender, RoutedEventArgs e)
    {
        _logoEditEpoch++;
        _pendingStationLogoBase64 = string.Empty;
        UpdateLogoPreview(string.Empty);
        SettingsSavedFeedbackText.Text = "Restored default station emblem — click Apply & Save Settings to publish.";
        SettingsSavedFeedbackText.Foreground = new SolidColorBrush(Color.FromRgb(96, 165, 250));
    }

    private void UpdateLogoPreview(string? base64)
    {
        var custom = StudioUiHelpers.TryDecodeBase64Bitmap(base64);
        SettingStationLogoPreview.Source = custom ?? StudioUiHelpers.GetDefaultStationLogoImage();
        SettingStationLogoStatusText.Text = custom != null ? "Custom station logo active" : "Default Krystal emblem";
        if (SettingResetLogoBtn != null)
            SettingResetLogoBtn.IsEnabled = custom != null;
    }

    private void BrowseVoiceTrackFolder_Click(object sender, RoutedEventArgs e)
    {
        using var dlg = new System.Windows.Forms.FolderBrowserDialog
        {
            Description = "Select Voice Track & Sweeper Folder",
            UseDescriptionForTitle = true
        };
        if (dlg.ShowDialog() == System.Windows.Forms.DialogResult.OK)
            SettingVoiceTrackFolderBox.Text = dlg.SelectedPath;
    }

    private void GenerateApiKey_Click(object sender, RoutedEventArgs e)
    {
        SettingApiKeyBox.Text = "kp_" + Convert.ToHexString(RandomNumberGenerator.GetBytes(20)).ToLowerInvariant();
        SettingsSavedFeedbackText.Text = "Generated new API Access Key — click Apply & Save to persist.";
    }

    private void CopyApiKey_Click(object sender, RoutedEventArgs e)
    {
        if (!string.IsNullOrWhiteSpace(SettingApiKeyBox.Text))
        {
            Clipboard.SetText(SettingApiKeyBox.Text);
            SettingsSavedFeedbackText.Text = "✔ API Access Key copied to clipboard.";
        }
    }

    private async void TestLocalApi_Click(object sender, RoutedEventArgs e)
    {
        if (_store == null) return;
        LocalApiTestStatusText.Text = "Testing local Krystal Playout API...";
        var (online, msg) = await _store.Client.TestLocalApiAsync();
        LocalApiTestStatusText.Text = online ? $"✔ {msg}" : $"✕ {msg}";
        LocalApiTestStatusText.Foreground = new SolidColorBrush(online ? Color.FromRgb(0, 230, 118) : Color.FromRgb(248, 113, 113));
    }

    private async void TestRtmsConnection_Click(object sender, RoutedEventArgs e)
    {
        if (_store == null) return;
        RtmsTestStatusText.Text = "Saving RTMS URL & testing connection...";
        try
        {
            await _store.Client.SaveSystemSettingsAsync(new Dictionary<string, string>
            {
                ["RtmsBaseUrl"] = SettingRtmsUrlBox.Text.Trim(),
                ["RtmsApiKey"] = SettingRtmsApiKeyBox.Text.Trim()
            });
            var res = await _store.Client.TestRtmsConnectionAsync();
            if (res == null)
            {
                RtmsTestStatusText.Text = "✕ Could not reach local service to test RTMS.";
                RtmsTestStatusText.Foreground = new SolidColorBrush(Color.FromRgb(248, 113, 113));
                return;
            }
            RtmsTestStatusText.Text = res.Online ? $"✔ {res.StatusMessage}" : $"⚠ {res.StatusMessage}";
            RtmsTestStatusText.Foreground = new SolidColorBrush(res.Online ? Color.FromRgb(0, 230, 118) : Color.FromRgb(255, 179, 0));
        }
        catch (Exception ex)
        {
            RtmsTestStatusText.Text = $"✕ Test failed: {ex.Message}";
            RtmsTestStatusText.Foreground = new SolidColorBrush(Color.FromRgb(248, 113, 113));
        }
    }

    private async void SyncRtmsNow_Click(object sender, RoutedEventArgs e)
    {
        if (RtmsSyncRequested != null)
            await RtmsSyncRequested();
    }

    private async void SaveStationSettings_Click(object sender, RoutedEventArgs e) => await SaveSettingsAsync();

    internal async Task SaveSettingsAsync()
    {
        if (_store == null) return;
        string closeAction = (SettingCloseActionCombo.SelectedItem as ComboBoxItem)?.Tag?.ToString() ?? "Ask";
        string procPriority = (SettingProcessPriorityCombo.SelectedItem as ComboBoxItem)?.Content?.ToString() ?? "High";
        string volumeScale = (SettingVolumeScaleCombo.SelectedItem as ComboBoxItem)?.Content?.ToString() ?? "Logarithmic (dB)";
        string defaultMode = (SettingDefaultModeCombo.SelectedItem as ComboBoxItem)?.Content?.ToString() ?? "Automated";
        string tzId = (SettingTimeZoneCombo.SelectedItem as ComboBoxItem)?.Tag?.ToString() ?? TimeZoneInfo.Local.Id;

        var dict = new Dictionary<string, string>
        {
            ["StationName"] = SettingStationNameBox.Text.Trim(),
            ["StationLogoBase64"] = _pendingStationLogoBase64,
            ["StartWithWindows"] = (SettingStartWithWindowsCheck.IsChecked == true).ToString().ToLowerInvariant(),
            ["AskOnClose"] = (SettingAskOnCloseCheck.IsChecked == true).ToString().ToLowerInvariant(),
            ["KeepScheduledTracksOnExit"] = (SettingKeepScheduledCheck.IsChecked == true).ToString().ToLowerInvariant(),
            ["VoiceTrackFolder"] = SettingVoiceTrackFolderBox.Text.Trim(),
            ["ProcessPriority"] = procPriority,
            ["CloseAction"] = closeAction,
            ["VolumeScale"] = volumeScale,
            ["DefaultCrossfadeMs"] = SettingCrossfadeMsBox.Text.Trim(),
            ["OperatingMode"] = defaultMode,
            ["AutoPlayOnServiceBoot"] = (SettingAutoPlayBootCheck.IsChecked == true).ToString().ToLowerInvariant(),
            ["SilenceThresholdDb"] = SettingSilenceThresholdBox.Text.Trim(),
            ["SilenceTimeoutSeconds"] = SettingSilenceTimeoutBox.Text.Trim(),
            ["SilenceAutoRecoveryEnabled"] = (SettingSilenceAutoRecoveryCheck.IsChecked == true).ToString().ToLowerInvariant(),
            ["TimeZoneId"] = tzId,
            ["ApiEnabled"] = (SettingApiEnabledCheck.IsChecked == true).ToString().ToLowerInvariant(),
            ["ApiHost"] = SettingApiHostBox.Text.Trim(),
            ["ApiPort"] = SettingApiPortBox.Text.Trim(),
            ["ApiKey"] = SettingApiKeyBox.Text.Trim(),
            ["ApiCorsEnabled"] = (SettingApiCorsCheck.IsChecked == true).ToString().ToLowerInvariant(),
            ["RtmsBaseUrl"] = SettingRtmsUrlBox.Text.Trim(),
            ["RtmsApiKey"] = SettingRtmsApiKeyBox.Text.Trim(),
            ["RtmsSyncIntervalSeconds"] = SettingRtmsSyncIntervalBox.Text.Trim(),
            ["RtmsAutoSyncEnabled"] = (SettingRtmsAutoSyncCheck.IsChecked == true).ToString().ToLowerInvariant()
        };

        var saveRes = await _store.Client.SaveSystemSettingsWithResultAsync(dict);
        if (!saveRes.Ok)
        {
            SettingsSavedFeedbackText.Text = $"⚠ Save failed: {saveRes.Message}";
            SettingsSavedFeedbackText.Foreground = new SolidColorBrush(Color.FromRgb(248, 113, 113));
            StatusMessageChanged?.Invoke(SettingsSavedFeedbackText.Text);
            return;
        }

        _store.SetStationName(dict["StationName"]);
        _store.SetStationLogoBase64(_pendingStationLogoBase64);
        _store.SetStationTimeZone(dict["TimeZoneId"]);

        try
        {
            using var proc = Process.GetCurrentProcess();
            proc.PriorityClass = procPriority switch
            {
                "High" => ProcessPriorityClass.High,
                "AboveNormal" => ProcessPriorityClass.AboveNormal,
                _ => ProcessPriorityClass.Normal
            };
        }
        catch { }

        SettingsSavedFeedbackText.Text = $"✔ Settings saved & applied at {DateTime.Now:HH:mm:ss}";
        SettingsSavedFeedbackText.Foreground = new SolidColorBrush(Color.FromRgb(74, 222, 128));
    }

    private async Task<bool> SaveNowPlayingConfigInternalAsync()
    {
        if (_store == null) return false;
        var cfg = new NowPlayingExportConfigDto
        {
            Enabled = SettingNpEnabledCheck.IsChecked == true,
            SkipCommercials = SettingNpSkipAdsCheck.IsChecked == true,
            TextFilePath = SettingNpTextFileBox.Text.Trim(),
            JsonFilePath = SettingNpJsonFileBox.Text.Trim(),
            TextTemplate = SettingNpTemplateBox.Text.Trim(),
            WebhookEnabled = SettingNpWebhookCheck.IsChecked == true,
            WebhookUrl = SettingNpWebhookUrlBox.Text.Trim()
        };
        var res = await _store.Client.SaveNowPlayingConfigWithResultAsync(cfg);
        NowPlayingStatusText.Text = res.Ok ? "✔ Saved Now-Playing Export settings." : $"⚠ Save failed: {res.Message}";
        StatusMessageChanged?.Invoke(NowPlayingStatusText.Text);
        return res.Ok;
    }

    private async void SaveNowPlayingConfig_Click(object sender, RoutedEventArgs e) =>
        await SaveNowPlayingConfigInternalAsync();

    private async void TestNowPlayingExport_Click(object sender, RoutedEventArgs e)
    {
        if (_store == null || !await SaveNowPlayingConfigInternalAsync()) return;
        var (ok, msg) = await _store.Client.TestNowPlayingExportAsync();
        NowPlayingStatusText.Text = ok ? $"✔ {msg}" : $"⚠ {msg}";
        StatusMessageChanged?.Invoke(NowPlayingStatusText.Text);
    }

    private async void RunDatabaseBackupNow_Click(object sender, RoutedEventArgs e)
    {
        if (_store == null) return;
        MaintenanceStatusSummaryText.Text = "Running SQLite WAL online backup...";
        var res = await _store.Client.RunDatabaseBackupNowWithResultAsync();
        MaintenanceStatusSummaryText.Text = res.Ok && res.Data != null ? $"✔ {res.Data.Summary}" : $"⚠ Backup failed: {res.Message}";
        StatusMessageChanged?.Invoke(MaintenanceStatusSummaryText.Text);
    }

    private async void RunMediaIntegrityScan_Click(object sender, RoutedEventArgs e)
    {
        if (_store == null) return;
        MaintenanceStatusSummaryText.Text = "Scanning media library files on disk...";
        var res = await _store.Client.RunMediaIntegrityScanWithResultAsync();
        MaintenanceStatusSummaryText.Text = res.Ok && res.Data != null ? $"✔ {res.Data.Summary}" : $"⚠ Integrity scan failed: {res.Message}";
        StatusMessageChanged?.Invoke(MaintenanceStatusSummaryText.Text);
        await _store.RefreshMediaAsync();
    }

    private async void TestGpioButton_Click(object sender, RoutedEventArgs e)
    {
        if (_store == null || sender is not Button btn || btn.Tag is not string rawTag) return;
        string[] parts = rawTag.Split(':', 2);
        string cmd = parts[0];
        string? target = parts.Length > 1 ? parts[1] : null;
        var res = await _store.Client.TriggerGpioCommandWithResultAsync(cmd, target);
        GpioTestStatusText.Text = res.Data != null ? (res.Ok && res.Data.Ok ? $"✔ {res.Data.Message}" : $"⚠ {res.Data.Message}") : $"⚠ GPIO failed: {res.Message}";
        StatusMessageChanged?.Invoke(GpioTestStatusText.Text);
    }

    private async void ClearAllDemoRecords_Click(object sender, RoutedEventArgs e)
    {
        if (_store == null) return;
        var confirm = MessageBox.Show(
            "Purge all demo/media records, playlists, queue items, schedules, and playback logs, and reset all Cartwall slots to empty?",
            "Confirm Full Demo & Media Purge",
            MessageBoxButton.YesNo,
            MessageBoxImage.Warning);

        if (confirm != MessageBoxResult.Yes) return;

        var clearRes = await _store.Client.ClearAllDemoRecordsWithResultAsync();
        if (!clearRes.Ok)
        {
            SettingsSavedFeedbackText.Text = $"⚠ Clear failed: {clearRes.Message}";
            StatusMessageChanged?.Invoke(SettingsSavedFeedbackText.Text);
            return;
        }
        if (FullRefreshRequested != null) await FullRefreshRequested();
        else await _store.RefreshAllAsync();
        SettingsSavedFeedbackText.Text = $"✔ All demo records cleared at {DateTime.Now:HH:mm:ss}";
    }
}
