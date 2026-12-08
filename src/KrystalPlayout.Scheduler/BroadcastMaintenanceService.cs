using KrystalPlayout.Data;
using KrystalPlayout.Shared;

namespace KrystalPlayout.Scheduler;

/// <summary>
/// Enterprise Broadcast Maintenance Engine:
/// - Automated rolling SQLite WAL online hot backups (default 14 daily snapshots)
/// - Background Media Integrity Scanner detecting newly missing or recovered files on disk
/// </summary>
public sealed class BroadcastMaintenanceService
{
    private readonly PlayoutRepository _repository;
    private readonly PlayoutOrchestrator _orchestrator;
    private readonly HashSet<string> _knownMissingIds = new(StringComparer.OrdinalIgnoreCase);
    private MaintenanceStatusDto _status = new();
    private DateTime _lastAutoBackupUtc = DateTime.MinValue;
    private DateTime _lastAutoScanUtc = DateTime.MinValue;

    public MaintenanceStatusDto Status => _status;

    public BroadcastMaintenanceService(PlayoutRepository repository, PlayoutOrchestrator orchestrator)
    {
        _repository = repository;
        _orchestrator = orchestrator;
    }

    public async Task<MaintenanceStatusDto> RunOnlineBackupAsync(int retainCount = 14, string operatedBy = "SYSTEM", CancellationToken ct = default)
    {
        string backupPath = await _repository.CreateDatabaseBackupAsync(ct: ct);
        string backupDir = Path.GetDirectoryName(backupPath)!;

        int retained = 0;
        if (Directory.Exists(backupDir))
        {
            var files = new DirectoryInfo(backupDir)
                .GetFiles("krystal_playout_backup_*.db")
                .OrderByDescending(f => f.CreationTimeUtc)
                .ToList();

            retained = files.Count;
            if (files.Count > Math.Max(1, retainCount))
            {
                foreach (var old in files.Skip(retainCount))
                {
                    try { old.Delete(); retained--; } catch { }
                }
            }
        }

        _lastAutoBackupUtc = DateTime.UtcNow;
        await _repository.RecordActivityLogAsync(operatedBy, "System", "DATABASE_BACKUP",
            $"Created SQLite WAL online backup '{Path.GetFileName(backupPath)}' (retained: {retained})",
            "Maintenance", "", ct);

        _status = _status with
        {
            LastBackupPath = backupPath,
            LastBackupUtc = _lastAutoBackupUtc,
            RetainedBackupCount = retained,
            Summary = $"Backup saved: {Path.GetFileName(backupPath)} ({retained} retained)"
        };
        return _status;
    }

    public async Task<MaintenanceStatusDto> RunMediaIntegrityScanAsync(string operatedBy = "SYSTEM", CancellationToken ct = default)
    {
        var library = await _repository.GetMediaLibraryAsync(ct: ct);
        int scanned = 0;
        int missingCount = 0;
        int recoveredCount = 0;
        bool anyStateChanged = false;

        foreach (var item in library)
        {
            if (item.AssetType == MediaAssetType.Rotator || item.FilePath.StartsWith("rotator://", StringComparison.OrdinalIgnoreCase))
                continue;

            scanned++;
            bool existsOnDisk = !string.IsNullOrWhiteSpace(item.FilePath) && File.Exists(item.FilePath);
            bool nowMissing = !existsOnDisk;
            bool wasMissing = _knownMissingIds.Contains(item.Id);

            if (nowMissing)
            {
                missingCount++;
                if (_knownMissingIds.Add(item.Id))
                {
                    await _repository.SetMediaMissingFlagAsync(item.Id, true, ct);
                    anyStateChanged = true;
                }
            }
            else if (wasMissing || item.IsMissing)
            {
                _knownMissingIds.Remove(item.Id);
                await _repository.SetMediaMissingFlagAsync(item.Id, false, ct);
                recoveredCount++;
                anyStateChanged = true;
            }
        }

        _lastAutoScanUtc = DateTime.UtcNow;
        string summary = $"Scanned {scanned} asset(s): {missingCount} missing, {recoveredCount} recovered.";

        if (anyStateChanged)
        {
            await _repository.RecordActivityLogAsync(operatedBy, "System", "MEDIA_INTEGRITY_SCAN", summary, "Maintenance", "", ct);
            _orchestrator.NotifyDomainChanged("media", null, summary);
        }

        _status = _status with
        {
            LastIntegrityScanUtc = _lastAutoScanUtc,
            TotalAssetsScanned = scanned,
            MissingAssetsCount = missingCount,
            RecoveredAssetsCount = recoveredCount,
            Summary = summary
        };
        return _status;
    }

    public async Task ExecutePeriodicMaintenanceIfDueAsync(CancellationToken ct = default)
    {
        var now = DateTime.UtcNow;
        if (now - _lastAutoBackupUtc >= TimeSpan.FromHours(24))
        {
            await RunOnlineBackupAsync(14, "AUTO_MAINTENANCE", ct);
        }

        if (now - _lastAutoScanUtc >= TimeSpan.FromMinutes(15))
        {
            await RunMediaIntegrityScanAsync("AUTO_MAINTENANCE", ct);
        }
    }
}
