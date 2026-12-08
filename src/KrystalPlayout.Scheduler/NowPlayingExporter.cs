using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using KrystalPlayout.Data;
using KrystalPlayout.Shared;

namespace KrystalPlayout.Scheduler;

/// <summary>
/// Broadcast Now-Playing Metadata Exporter.
/// Atomically writes UTF-8 RDS/OBS text and JSON files and optionally pushes JSON webhooks
/// (Icecast/Shoutcast/website/TuneIn) on every on-air track transition without blocking audio.
/// </summary>
public sealed class NowPlayingExporter
{
    private readonly PlayoutRepository _repository;
    private readonly HttpClient _http;
    private NowPlayingExportConfigDto _config = new();

    public NowPlayingExportConfigDto Config => _config;

    public NowPlayingExporter(PlayoutRepository repository, HttpClient? httpClient = null)
    {
        _repository = repository;
        _http = httpClient ?? new HttpClient { Timeout = TimeSpan.FromSeconds(3) };
    }

    public async Task LoadConfigAsync(CancellationToken ct = default)
    {
        string? json = await _repository.GetSettingAsync("NowPlayingExportConfigJson", ct);
        if (!string.IsNullOrWhiteSpace(json))
        {
            try
            {
                var loaded = JsonSerializer.Deserialize<NowPlayingExportConfigDto>(json);
                if (loaded != null) _config = loaded;
            }
            catch { }
        }
    }

    public async Task SaveConfigAsync(NowPlayingExportConfigDto config, string operatedBy = "STUDIO_OP", CancellationToken ct = default)
    {
        _config = config;
        string json = JsonSerializer.Serialize(config);
        await _repository.SetSettingAsync("NowPlayingExportConfigJson", json, operatedBy, ct);
        await _repository.RecordActivityLogAsync(operatedBy, "Operator", "NOW_PLAYING_CONFIG",
            $"Updated Now-Playing Export: Enabled={config.Enabled}, Webhook={config.WebhookEnabled}, SkipAds={config.SkipCommercials}",
            "NowPlaying", "", ct);
    }

    public async Task<(bool Ok, string Summary)> ExportNowPlayingAsync(QueueItemDto item, string stationName, CancellationToken ct = default)
    {
        if (!_config.Enabled)
            return (true, "Now-Playing export disabled");

        bool isCommercial = item.Source == PlaybackSourceType.CommercialBreak ||
                            string.Equals(item.CategoryName, "Advertisements", StringComparison.OrdinalIgnoreCase);

        string displayArtist = isCommercial && _config.SkipCommercials ? stationName : (item.Artist ?? string.Empty);
        string displayTitle = isCommercial && _config.SkipCommercials ? "Commercial Break" : (item.Title ?? string.Empty);

        string template = string.IsNullOrWhiteSpace(_config.TextTemplate) ? "{ARTIST} - {TITLE}" : _config.TextTemplate;
        string renderedText = template
            .Replace("{ARTIST}", displayArtist, StringComparison.OrdinalIgnoreCase)
            .Replace("{TITLE}", displayTitle, StringComparison.OrdinalIgnoreCase)
            .Replace("{STATION}", stationName, StringComparison.OrdinalIgnoreCase)
            .Replace("{CATEGORY}", item.CategoryName ?? string.Empty, StringComparison.OrdinalIgnoreCase)
            .Trim(' ', '-');
        if (string.IsNullOrWhiteSpace(renderedText)) renderedText = stationName;

        var payload = new
        {
            station = stationName,
            title = displayTitle,
            artist = displayArtist,
            category = item.CategoryName,
            mediaNumber = item.MediaNumber,
            durationMs = item.DurationMs,
            text = renderedText,
            isCommercial,
            startedAtUtc = DateTime.UtcNow
        };

        var notes = new List<string>();
        bool anyError = false;

        // 1. Atomic UTF-8 RDS / OBS Text File
        if (!string.IsNullOrWhiteSpace(_config.TextFilePath))
        {
            try
            {
                WriteFileAtomically(_config.TextFilePath, renderedText);
                notes.Add("TXT OK");
            }
            catch (Exception ex)
            {
                anyError = true;
                notes.Add($"TXT Err: {ex.Message}");
            }
        }

        // 2. Atomic JSON Metadata File
        if (!string.IsNullOrWhiteSpace(_config.JsonFilePath))
        {
            try
            {
                string jsonStr = JsonSerializer.Serialize(payload, new JsonSerializerOptions { WriteIndented = true });
                WriteFileAtomically(_config.JsonFilePath, jsonStr);
                notes.Add("JSON OK");
            }
            catch (Exception ex)
            {
                anyError = true;
                notes.Add($"JSON Err: {ex.Message}");
            }
        }

        // 3. Optional HTTP Webhook / Icecast / Web Push
        if (_config.WebhookEnabled && !string.IsNullOrWhiteSpace(_config.WebhookUrl))
        {
            try
            {
                using var res = await _http.PostAsJsonAsync(_config.WebhookUrl.Trim(), payload, ct);
                notes.Add(res.IsSuccessStatusCode ? $"Webhook {(int)res.StatusCode}" : $"Webhook HTTP {(int)res.StatusCode}");
                if (!res.IsSuccessStatusCode) anyError = true;
            }
            catch (Exception ex)
            {
                anyError = true;
                notes.Add($"Webhook Err: {ex.Message}");
            }
        }

        string summary = $"{renderedText} ({string.Join(" • ", notes)})";
        _config = _config with { LastExportSummary = summary, LastExportedAtUtc = DateTime.UtcNow };
        return (!anyError, summary);
    }

    private static void WriteFileAtomically(string targetPath, string content)
    {
        string? dir = Path.GetDirectoryName(targetPath);
        if (!string.IsNullOrWhiteSpace(dir)) Directory.CreateDirectory(dir);
        string tmp = targetPath + ".tmp";
        File.WriteAllText(tmp, content, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
        File.Move(tmp, targetPath, overwrite: true);
    }
}
