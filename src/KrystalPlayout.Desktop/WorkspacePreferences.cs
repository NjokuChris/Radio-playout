using System.IO;
using System.Text.Json;

namespace KrystalPlayout.Desktop;

public enum WorkspaceDensity
{
    Standard = 0,
    Compact = 1
}

public sealed record WorkspacePreferencesDto
{
    public WorkspaceDensity Density { get; init; } = WorkspaceDensity.Standard;
    public double LeftPaneRatio { get; init; } = 0.45;
    public bool LibraryTileView { get; init; } = true;
}

/// <summary>
/// Persists workstation-local layout density and resizable panel ratios across Desktop restarts
/// without touching the live server-side Rundown or production SQLite database.
/// </summary>
public sealed class WorkspacePreferencesStore
{
    private readonly string _filePath;
    private readonly object _sync = new();
    private WorkspacePreferencesDto _current;

    public static string DefaultPreferencesPath =>
        Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "KrystalPlayout",
            "workspace_prefs.json");

    public WorkspacePreferencesStore(string? customFilePath = null)
    {
        _filePath = string.IsNullOrWhiteSpace(customFilePath) ? DefaultPreferencesPath : customFilePath;
        _current = LoadInternal();
    }

    public WorkspacePreferencesDto Current
    {
        get
        {
            lock (_sync)
                return _current;
        }
    }

    public event Action<WorkspacePreferencesDto>? PreferencesChanged;

    public void Update(Func<WorkspacePreferencesDto, WorkspacePreferencesDto> updater)
    {
        WorkspacePreferencesDto updated;
        lock (_sync)
        {
            var next = updater(_current);
            double clampedRatio = Math.Clamp(next.LeftPaneRatio, 0.30, 0.65);
            updated = next with { LeftPaneRatio = clampedRatio };
            _current = updated;
            SaveInternal(updated);
        }
        PreferencesChanged?.Invoke(updated);
    }

    public void SetDensity(WorkspaceDensity density) =>
        Update(p => p with { Density = density });

    public void SetLeftPaneRatio(double leftFraction) =>
        Update(p => p with { LeftPaneRatio = leftFraction });

    private WorkspacePreferencesDto LoadInternal()
    {
        try
        {
            if (File.Exists(_filePath))
            {
                string json = File.ReadAllText(_filePath);
                var parsed = JsonSerializer.Deserialize<WorkspacePreferencesDto>(json);
                if (parsed != null)
                    return parsed with { LeftPaneRatio = Math.Clamp(parsed.LeftPaneRatio, 0.30, 0.65) };
            }
        }
        catch
        {
            // Corrupted or unreadable local UI file degrades cleanly to defaults.
        }
        return new WorkspacePreferencesDto();
    }

    private void SaveInternal(WorkspacePreferencesDto dto)
    {
        try
        {
            string? dir = Path.GetDirectoryName(_filePath);
            if (!string.IsNullOrWhiteSpace(dir))
                Directory.CreateDirectory(dir);

            string json = JsonSerializer.Serialize(dto, new JsonSerializerOptions { WriteIndented = true });
            string tmp = _filePath + ".tmp";
            File.WriteAllText(tmp, json);
            File.Move(tmp, _filePath, overwrite: true);
        }
        catch
        {
            // UI preference write errors must never disrupt broadcast operations.
        }
    }
}
