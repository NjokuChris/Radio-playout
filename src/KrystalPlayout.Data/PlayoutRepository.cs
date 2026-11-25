using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using KrystalPlayout.Shared;

namespace KrystalPlayout.Data;

/// <summary>
/// Thread-safe Local SQLite Broadcast Database Repository (WAL Mode) managing all 16 normalized tables,
/// schema migrations, role-based user accounts, media library, playlists, schedules, queue, playback logs,
/// RTMS outbox sync queue, silence incidents, and automated backups.
/// </summary>
public sealed class PlayoutRepository : IDisposable
{
    private readonly string _dbFilePath;
    private readonly string _connectionString;
    private readonly SemaphoreSlim _writeLock = new(1, 1);

    public string DatabaseFilePath => _dbFilePath;

    public PlayoutRepository(string? dbFilePath = null)
    {
        if (string.IsNullOrWhiteSpace(dbFilePath))
        {
            string appData = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData),
                "KrystalTechnologies",
                "KrystalPlayout");
            Directory.CreateDirectory(appData);
            _dbFilePath = Path.Combine(appData, "krystal_playout.db");
        }
        else
        {
            Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(dbFilePath))!);
            _dbFilePath = Path.GetFullPath(dbFilePath);
        }

        _connectionString = new SqliteConnectionStringBuilder
        {
            DataSource = _dbFilePath,
            Mode = SqliteOpenMode.ReadWriteCreate,
            Cache = SqliteCacheMode.Shared,
            ForeignKeys = true
        }.ToString();
    }

    private SqliteConnection OpenConnection()
    {
        var conn = new SqliteConnection(_connectionString);
        conn.Open();
        using var pragmaCmd = conn.CreateCommand();
        pragmaCmd.CommandText = @"
            PRAGMA journal_mode = WAL;
            PRAGMA synchronous = NORMAL;
            PRAGMA foreign_keys = ON;
            PRAGMA busy_timeout = 5000;
        ";
        pragmaCmd.ExecuteNonQuery();
        return conn;
    }

    public async Task InitializeDatabaseAsync(CancellationToken cancellationToken = default)
    {
        await _writeLock.WaitAsync(cancellationToken);
        try
        {
            await using var conn = OpenConnection();
            await using var tx = conn.BeginTransaction();
            await using var cmd = conn.CreateCommand();
            cmd.Transaction = tx;
            cmd.CommandText = @"
                CREATE TABLE IF NOT EXISTS media_categories (
                    id INTEGER PRIMARY KEY,
                    name TEXT NOT NULL UNIQUE,
                    code TEXT NOT NULL UNIQUE,
                    color_hex TEXT NOT NULL DEFAULT '#1E88E5',
                    default_fade_in_ms INTEGER NOT NULL DEFAULT 0,
                    default_fade_out_ms INTEGER NOT NULL DEFAULT 1500,
                    is_system INTEGER NOT NULL DEFAULT 1,
                    created_at TEXT NOT NULL
                );

                CREATE TABLE IF NOT EXISTS media_files (
                    id TEXT PRIMARY KEY,
                    media_number TEXT NOT NULL,
                    title TEXT NOT NULL,
                    artist TEXT NOT NULL DEFAULT '',
                    album TEXT NOT NULL DEFAULT '',
                    category_id INTEGER NOT NULL REFERENCES media_categories(id),
                    file_path TEXT NOT NULL,
                    original_filename TEXT NOT NULL DEFAULT '',
                    file_size_bytes INTEGER NOT NULL DEFAULT 0,
                    format TEXT NOT NULL DEFAULT 'WAV',
                    duration_ms INTEGER NOT NULL DEFAULT 0,
                    cue_in_ms INTEGER NOT NULL DEFAULT 0,
                    cue_out_ms INTEGER NOT NULL DEFAULT 0,
                    intro_ms INTEGER NOT NULL DEFAULT 0,
                    outro_ms INTEGER NOT NULL DEFAULT 0,
                    track_gain_db REAL NOT NULL DEFAULT 0.0,
                    checksum_sha256 TEXT NOT NULL DEFAULT '',
                    is_missing INTEGER NOT NULL DEFAULT 0,
                    rtms_media_id INTEGER NULL,
                    client_name TEXT NOT NULL DEFAULT '',
                    created_at TEXT NOT NULL,
                    updated_at TEXT NOT NULL
                );

                CREATE TABLE IF NOT EXISTS playlists (
                    id TEXT PRIMARY KEY,
                    name TEXT NOT NULL,
                    description TEXT NOT NULL DEFAULT '',
                    repeat_mode TEXT NOT NULL DEFAULT 'Loop',
                    shuffle_enabled INTEGER NOT NULL DEFAULT 0,
                    is_fallback INTEGER NOT NULL DEFAULT 0,
                    created_at TEXT NOT NULL,
                    updated_at TEXT NOT NULL
                );

                CREATE TABLE IF NOT EXISTS playlist_items (
                    id TEXT PRIMARY KEY,
                    playlist_id TEXT NOT NULL REFERENCES playlists(id) ON DELETE CASCADE,
                    media_id TEXT NOT NULL REFERENCES media_files(id) ON DELETE CASCADE,
                    position INTEGER NOT NULL,
                    custom_cue_in_ms INTEGER NOT NULL DEFAULT 0,
                    custom_cue_out_ms INTEGER NOT NULL DEFAULT 0,
                    crossfade_ms INTEGER NOT NULL DEFAULT 1500,
                    created_at TEXT NOT NULL
                );

                CREATE TABLE IF NOT EXISTS schedules (
                    id TEXT PRIMARY KEY,
                    rtms_schedule_id INTEGER NULL,
                    name TEXT NOT NULL,
                    schedule_type TEXT NOT NULL DEFAULT 'Commercial',
                    client_name TEXT NOT NULL DEFAULT '',
                    product_name TEXT NOT NULL DEFAULT '',
                    contract_number TEXT NOT NULL DEFAULT '',
                    media_id TEXT NULL REFERENCES media_files(id) ON DELETE SET NULL,
                    playlist_id TEXT NULL REFERENCES playlists(id) ON DELETE SET NULL,
                    start_date TEXT NOT NULL,
                    end_date TEXT NOT NULL,
                    days_of_week_json TEXT NOT NULL DEFAULT '[]',
                    hour_points_json TEXT NOT NULL DEFAULT '[]',
                    priority INTEGER NOT NULL DEFAULT 5,
                    grace_period_sec INTEGER NOT NULL DEFAULT 900,
                    interrupt_policy INTEGER NOT NULL DEFAULT 0,
                    status TEXT NOT NULL DEFAULT 'active',
                    created_at TEXT NOT NULL,
                    updated_at TEXT NOT NULL
                );

                CREATE TABLE IF NOT EXISTS schedule_events (
                    id TEXT PRIMARY KEY,
                    schedule_id TEXT NOT NULL REFERENCES schedules(id) ON DELETE CASCADE,
                    event_name TEXT NOT NULL,
                    event_type TEXT NOT NULL DEFAULT 'Commercial',
                    scheduled_date TEXT NOT NULL,
                    scheduled_time TEXT NOT NULL,
                    scheduled_timestamp_utc TEXT NOT NULL,
                    media_id TEXT NULL REFERENCES media_files(id) ON DELETE SET NULL,
                    playlist_id TEXT NULL REFERENCES playlists(id) ON DELETE SET NULL,
                    priority INTEGER NOT NULL DEFAULT 5,
                    grace_period_sec INTEGER NOT NULL DEFAULT 900,
                    interrupt_policy INTEGER NOT NULL DEFAULT 0,
                    execution_status INTEGER NOT NULL DEFAULT 0,
                    executed_at_utc TEXT NULL,
                    playback_log_id TEXT NULL,
                    notes TEXT NOT NULL DEFAULT '',
                    created_at TEXT NOT NULL,
                    UNIQUE(schedule_id, scheduled_date, scheduled_time)
                );

                CREATE TABLE IF NOT EXISTS playback_queue (
                    id TEXT PRIMARY KEY,
                    position INTEGER NOT NULL,
                    media_id TEXT NOT NULL REFERENCES media_files(id) ON DELETE CASCADE,
                    schedule_event_id TEXT NULL,
                    schedule_id TEXT NULL,
                    rtms_schedule_id INTEGER NULL,
                    client_name TEXT NOT NULL DEFAULT '',
                    contract_number TEXT NOT NULL DEFAULT '',
                    scheduled_time TEXT NOT NULL DEFAULT '',
                    source INTEGER NOT NULL DEFAULT 0,
                    queue_status INTEGER NOT NULL DEFAULT 1,
                    custom_start_ms INTEGER NOT NULL DEFAULT 0,
                    custom_end_ms INTEGER NOT NULL DEFAULT 0,
                    crossfade_ms INTEGER NOT NULL DEFAULT 1500,
                    added_by TEXT NOT NULL DEFAULT 'SYSTEM',
                    created_at TEXT NOT NULL
                );

                CREATE TABLE IF NOT EXISTS playback_logs (
                    id TEXT PRIMARY KEY,
                    media_id TEXT NOT NULL,
                    media_number TEXT NOT NULL DEFAULT '',
                    media_title TEXT NOT NULL,
                    media_artist TEXT NOT NULL DEFAULT '',
                    media_category TEXT NOT NULL DEFAULT 'Music',
                    schedule_id TEXT NULL,
                    schedule_event_id TEXT NULL,
                    rtms_schedule_id INTEGER NULL,
                    client_name TEXT NOT NULL DEFAULT '',
                    contract_number TEXT NOT NULL DEFAULT '',
                    scheduled_time TEXT NOT NULL DEFAULT '',
                    started_at_utc TEXT NOT NULL,
                    ended_at_utc TEXT NULL,
                    played_duration_ms INTEGER NOT NULL DEFAULT 0,
                    expected_duration_ms INTEGER NOT NULL DEFAULT 0,
                    completion_status INTEGER NOT NULL DEFAULT 2,
                    playback_source INTEGER NOT NULL DEFAULT 0,
                    output_device TEXT NOT NULL DEFAULT '',
                    error_message TEXT NULL,
                    synced_to_rtms INTEGER NOT NULL DEFAULT 0,
                    created_at TEXT NOT NULL
                );

                CREATE TABLE IF NOT EXISTS audio_devices (
                    id TEXT PRIMARY KEY,
                    device_role INTEGER NOT NULL,
                    driver_type INTEGER NOT NULL,
                    device_identifier TEXT NOT NULL,
                    friendly_name TEXT NOT NULL,
                    channels INTEGER NOT NULL DEFAULT 2,
                    sample_rate INTEGER NOT NULL DEFAULT 44100,
                    buffer_ms INTEGER NOT NULL DEFAULT 100,
                    exclusive_mode INTEGER NOT NULL DEFAULT 0,
                    is_active INTEGER NOT NULL DEFAULT 0,
                    is_available INTEGER NOT NULL DEFAULT 1,
                    last_verified_at TEXT NOT NULL
                );

                CREATE TABLE IF NOT EXISTS cart_wall_items (
                    id TEXT PRIMARY KEY,
                    bank_number INTEGER NOT NULL DEFAULT 1,
                    slot_index INTEGER NOT NULL,
                    label TEXT NOT NULL,
                    color_hex TEXT NOT NULL DEFAULT '#1E88E5',
                    shortcut_key TEXT NOT NULL DEFAULT '',
                    media_id TEXT NULL REFERENCES media_files(id) ON DELETE SET NULL,
                    playback_behavior INTEGER NOT NULL DEFAULT 0,
                    volume_db REAL NOT NULL DEFAULT 0.0,
                    updated_at TEXT NOT NULL,
                    UNIQUE(bank_number, slot_index)
                );

                CREATE TABLE IF NOT EXISTS system_settings (
                    key TEXT PRIMARY KEY,
                    value TEXT NOT NULL,
                    category TEXT NOT NULL DEFAULT 'General',
                    description TEXT NOT NULL DEFAULT '',
                    updated_by TEXT NOT NULL DEFAULT 'SYSTEM',
                    updated_at TEXT NOT NULL
                );

                CREATE TABLE IF NOT EXISTS user_accounts (
                    id TEXT PRIMARY KEY,
                    username TEXT NOT NULL UNIQUE,
                    display_name TEXT NOT NULL,
                    password_hash TEXT NOT NULL,
                    role INTEGER NOT NULL DEFAULT 2,
                    is_active INTEGER NOT NULL DEFAULT 1,
                    last_login_at TEXT NULL,
                    created_at TEXT NOT NULL
                );

                CREATE TABLE IF NOT EXISTS activity_logs (
                    id TEXT PRIMARY KEY,
                    user_id TEXT NOT NULL,
                    username TEXT NOT NULL,
                    role TEXT NOT NULL,
                    action TEXT NOT NULL,
                    entity_type TEXT NOT NULL DEFAULT '',
                    entity_id TEXT NOT NULL DEFAULT '',
                    details TEXT NOT NULL DEFAULT '',
                    created_at TEXT NOT NULL
                );

                CREATE TABLE IF NOT EXISTS sync_queue (
                    id TEXT PRIMARY KEY,
                    idempotency_key TEXT NOT NULL UNIQUE,
                    operation_type TEXT NOT NULL,
                    payload_json TEXT NOT NULL,
                    playback_log_id TEXT NULL,
                    status TEXT NOT NULL DEFAULT 'PENDING',
                    attempt_count INTEGER NOT NULL DEFAULT 0,
                    next_retry_at_utc TEXT NOT NULL,
                    last_error TEXT NULL,
                    created_at TEXT NOT NULL,
                    updated_at TEXT NOT NULL
                );

                CREATE TABLE IF NOT EXISTS error_logs (
                    id TEXT PRIMARY KEY,
                    severity TEXT NOT NULL,
                    module TEXT NOT NULL,
                    message TEXT NOT NULL,
                    exception_detail TEXT NULL,
                    resolved INTEGER NOT NULL DEFAULT 0,
                    created_at TEXT NOT NULL
                );

                CREATE TABLE IF NOT EXISTS silence_incidents (
                    id TEXT PRIMARY KEY,
                    detected_at_utc TEXT NOT NULL,
                    resolved_at_utc TEXT NULL,
                    duration_ms INTEGER NOT NULL DEFAULT 0,
                    threshold_db REAL NOT NULL DEFAULT -55.0,
                    operating_mode INTEGER NOT NULL DEFAULT 0,
                    active_media_id TEXT NULL,
                    recovery_action_taken TEXT NOT NULL DEFAULT '',
                    notes TEXT NOT NULL DEFAULT ''
                );
            ";
            await cmd.ExecuteNonQueryAsync(cancellationToken);

            await SeedDefaultDataAsync(conn, tx, cancellationToken);
            await tx.CommitAsync(cancellationToken);
        }
        finally
        {
            _writeLock.Release();
        }
    }

    private static async Task SeedDefaultDataAsync(SqliteConnection conn, SqliteTransaction tx, CancellationToken ct)
    {
        var categories = new (int Id, string Name, string Code, string Color, int FadeOut)[]
        {
            ((int)MediaCategoryType.Music, "Music", "MUS", "#1E88E5", 1500),
            ((int)MediaCategoryType.Advertisements, "Advertisements", "ADV", "#E53935", 0),
            ((int)MediaCategoryType.Jingles, "Jingles", "JNG", "#FB8C00", 200),
            ((int)MediaCategoryType.StationIds, "Station IDs", "SID", "#8E24AA", 200),
            ((int)MediaCategoryType.Sweepers, "Sweepers", "SWP", "#00ACC1", 200),
            ((int)MediaCategoryType.Programmes, "Programmes", "PRG", "#43A047", 1000),
            ((int)MediaCategoryType.Interviews, "Interviews", "INT", "#3949AB", 500),
            ((int)MediaCategoryType.SoundEffects, "Sound Effects", "SFX", "#FDD835", 0),
            ((int)MediaCategoryType.Other, "Other", "OTH", "#757575", 500)
        };

        string nowIso = DateTime.UtcNow.ToString("O");

        foreach (var cat in categories)
        {
            await using var cmd = conn.CreateCommand();
            cmd.Transaction = tx;
            cmd.CommandText = @"
                INSERT OR IGNORE INTO media_categories (id, name, code, color_hex, default_fade_in_ms, default_fade_out_ms, is_system, created_at)
                VALUES ($id, $name, $code, $color, 0, $fadeOut, 1, $now);
            ";
            cmd.Parameters.AddWithValue("$id", cat.Id);
            cmd.Parameters.AddWithValue("$name", cat.Name);
            cmd.Parameters.AddWithValue("$code", cat.Code);
            cmd.Parameters.AddWithValue("$color", cat.Color);
            cmd.Parameters.AddWithValue("$fadeOut", cat.FadeOut);
            cmd.Parameters.AddWithValue("$now", nowIso);
            await cmd.ExecuteNonQueryAsync(ct);
        }

        // Seed default operational users across all 5 broadcast roles
        var defaultUsers = new (string Username, string DisplayName, string Password, UserRole Role)[]
        {
            ("admin", "Chief Broadcast Engineer", "KrystalAdmin!2026", UserRole.Administrator),
            ("manager", "Station Operations Manager", "KrystalMgr!2026", UserRole.StationManager),
            ("presenter", "On-Air Studio Presenter", "KrystalLive!2026", UserRole.PresenterDj),
            ("traffic", "Commercial Traffic Officer", "KrystalTraffic!2026", UserRole.TrafficOperator),
            ("tech", "Broadcast Technical Operator", "KrystalTech!2026", UserRole.TechnicalOperator)
        };

        foreach (var u in defaultUsers)
        {
            await using var cmd = conn.CreateCommand();
            cmd.Transaction = tx;
            cmd.CommandText = @"
                INSERT OR IGNORE INTO user_accounts (id, username, display_name, password_hash, role, is_active, created_at)
                VALUES ($id, $user, $display, $hash, $role, 1, $now);
            ";
            cmd.Parameters.AddWithValue("$id", $"USR-{u.Username.ToUpperInvariant()}");
            cmd.Parameters.AddWithValue("$user", u.Username);
            cmd.Parameters.AddWithValue("$display", u.DisplayName);
            cmd.Parameters.AddWithValue("$hash", HashPassword(u.Password));
            cmd.Parameters.AddWithValue("$role", (int)u.Role);
            cmd.Parameters.AddWithValue("$now", nowIso);
            await cmd.ExecuteNonQueryAsync(ct);
        }

        // Seed default system settings
        var defaultSettings = new (string Key, string Value, string Category, string Desc)[]
        {
            ("StationName", "Krystal 99.5 FM", "Station", "Broadcast Station On-Air Call Sign"),
            ("OperatingMode", "Automated", "Playout", "Current Playout Operating Mode"),
            ("DefaultCrossfadeMs", "1500", "Audio", "Default Crossfade Duration in Milliseconds"),
            ("SilenceThresholdDb", "-55.0", "Audio", "Silence Detection Threshold in dBFS"),
            ("SilenceTimeoutSeconds", "15.0", "Audio", "Silence Duration Before Emergency Fallback"),
            ("SilenceAutoRecoveryEnabled", "true", "Audio", "Trigger Emergency Fallback Playlist on Silence"),
            ("RtmsBaseUrl", "http://127.0.0.1:8000/api", "RTMS", "Krystal RTMS Server API URL"),
            ("RtmsSyncIntervalSeconds", "60", "RTMS", "Automatic RTMS Schedule & Log Sync Interval"),
            ("TimeZoneId", "W. Central Africa Standard Time", "Scheduler", "Broadcast Station Time Zone")
        };

        foreach (var s in defaultSettings)
        {
            await using var cmd = conn.CreateCommand();
            cmd.Transaction = tx;
            cmd.CommandText = @"
                INSERT OR IGNORE INTO system_settings (key, value, category, description, updated_by, updated_at)
                VALUES ($k, $v, $c, $d, 'SYSTEM', $now);
            ";
            cmd.Parameters.AddWithValue("$k", s.Key);
            cmd.Parameters.AddWithValue("$v", s.Value);
            cmd.Parameters.AddWithValue("$c", s.Category);
            cmd.Parameters.AddWithValue("$d", s.Desc);
            cmd.Parameters.AddWithValue("$now", nowIso);
            await cmd.ExecuteNonQueryAsync(ct);
        }
    }

    public static string HashPassword(string password)
    {
        byte[] bytes = SHA256.HashData(Encoding.UTF8.GetBytes("KrystalPlayoutSalt2026:" + password));
        return Convert.ToHexString(bytes);
    }

    public async Task<(bool Authenticated, string UserId, string DisplayName, UserRole Role)> AuthenticateUserAsync(string username, string password)
    {
        await using var conn = OpenConnection();
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = @"
            SELECT id, display_name, password_hash, role, is_active
            FROM user_accounts
            WHERE LOWER(username) = LOWER($user)
            LIMIT 1;
        ";
        cmd.Parameters.AddWithValue("$user", username);

        await using var reader = await cmd.ExecuteReaderAsync();
        if (!await reader.ReadAsync()) return (false, string.Empty, string.Empty, UserRole.PresenterDj);

        bool isActive = reader.GetInt32(4) == 1;
        string storedHash = reader.GetString(2);
        if (!isActive || !string.Equals(storedHash, HashPassword(password), StringComparison.OrdinalIgnoreCase))
            return (false, string.Empty, string.Empty, UserRole.PresenterDj);

        return (true, reader.GetString(0), reader.GetString(1), (UserRole)reader.GetInt32(3));
    }

    public async Task UpsertMediaItemAsync(MediaItemDto item, CancellationToken ct = default)
    {
        await _writeLock.WaitAsync(ct);
        try
        {
            await using var conn = OpenConnection();
            await using var cmd = conn.CreateCommand();
            string nowIso = DateTime.UtcNow.ToString("O");
            cmd.CommandText = @"
                INSERT INTO media_files (
                    id, media_number, title, artist, album, category_id, file_path, original_filename,
                    file_size_bytes, format, duration_ms, cue_in_ms, cue_out_ms, intro_ms, outro_ms,
                    track_gain_db, is_missing, rtms_media_id, client_name, created_at, updated_at
                ) VALUES (
                    $id, $num, $title, $artist, $album, $catId, $path, $orig,
                    $size, $fmt, $dur, $cueIn, $cueOut, $intro, $outro,
                    $gain, $missing, $rtmsId, $client, $now, $now
                )
                ON CONFLICT(id) DO UPDATE SET
                    media_number = excluded.media_number,
                    title = excluded.title,
                    artist = excluded.artist,
                    album = excluded.album,
                    category_id = excluded.category_id,
                    file_path = excluded.file_path,
                    file_size_bytes = excluded.file_size_bytes,
                    format = excluded.format,
                    duration_ms = excluded.duration_ms,
                    cue_in_ms = excluded.cue_in_ms,
                    cue_out_ms = excluded.cue_out_ms,
                    track_gain_db = excluded.track_gain_db,
                    is_missing = excluded.is_missing,
                    rtms_media_id = excluded.rtms_media_id,
                    client_name = excluded.client_name,
                    updated_at = excluded.updated_at;
            ";
            cmd.Parameters.AddWithValue("$id", item.Id);
            cmd.Parameters.AddWithValue("$num", string.IsNullOrWhiteSpace(item.MediaNumber) ? $"MED-{item.Id[..6].ToUpperInvariant()}" : item.MediaNumber);
            cmd.Parameters.AddWithValue("$title", item.Title);
            cmd.Parameters.AddWithValue("$artist", item.Artist);
            cmd.Parameters.AddWithValue("$album", item.Album);
            cmd.Parameters.AddWithValue("$catId", item.CategoryId > 0 ? item.CategoryId : 1);
            cmd.Parameters.AddWithValue("$path", item.FilePath);
            cmd.Parameters.AddWithValue("$orig", string.IsNullOrWhiteSpace(item.OriginalFilename) ? Path.GetFileName(item.FilePath) : item.OriginalFilename);
            cmd.Parameters.AddWithValue("$size", item.FileSizeBytes);
            cmd.Parameters.AddWithValue("$fmt", item.Format);
            cmd.Parameters.AddWithValue("$dur", item.DurationMs);
            cmd.Parameters.AddWithValue("$cueIn", item.CueInMs);
            cmd.Parameters.AddWithValue("$cueOut", item.CueOutMs);
            cmd.Parameters.AddWithValue("$intro", item.IntroMs);
            cmd.Parameters.AddWithValue("$outro", item.OutroMs);
            cmd.Parameters.AddWithValue("$gain", item.TrackGainDb);
            cmd.Parameters.AddWithValue("$missing", item.IsMissing ? 1 : 0);
            cmd.Parameters.AddWithValue("$rtmsId", item.RtmsMediaId.HasValue ? item.RtmsMediaId.Value : DBNull.Value);
            cmd.Parameters.AddWithValue("$client", item.ClientName);
            cmd.Parameters.AddWithValue("$now", nowIso);
            await cmd.ExecuteNonQueryAsync(ct);
        }
        finally
        {
            _writeLock.Release();
        }
    }

    public async Task<List<MediaItemDto>> GetMediaLibraryAsync(string? search = null, int? categoryId = null, CancellationToken ct = default)
    {
        await using var conn = OpenConnection();
        await using var cmd = conn.CreateCommand();

        var sql = new StringBuilder(@"
            SELECT m.id, m.media_number, m.title, m.artist, m.album, m.category_id, c.name,
                   m.file_path, m.original_filename, m.file_size_bytes, m.format, m.duration_ms,
                   m.cue_in_ms, m.cue_out_ms, m.intro_ms, m.outro_ms, m.track_gain_db, m.is_missing,
                   m.rtms_media_id, m.client_name, m.created_at
            FROM media_files m
            LEFT JOIN media_categories c ON c.id = m.category_id
            WHERE 1=1
        ");

        if (categoryId.HasValue && categoryId.Value > 0)
        {
            sql.Append(" AND m.category_id = $catId");
            cmd.Parameters.AddWithValue("$catId", categoryId.Value);
        }

        if (!string.IsNullOrWhiteSpace(search))
        {
            sql.Append(" AND (m.title LIKE $q OR m.artist LIKE $q OR m.media_number LIKE $q OR m.client_name LIKE $q)");
            cmd.Parameters.AddWithValue("$q", $"%{search.Trim()}%");
        }

        sql.Append(" ORDER BY m.title ASC;");
        cmd.CommandText = sql.ToString();

        var list = new List<MediaItemDto>();
        await using var r = await cmd.ExecuteReaderAsync(ct);
        while (await r.ReadAsync(ct))
        {
            string filePath = r.GetString(7);
            bool missingOnDisk = !File.Exists(filePath);
            list.Add(new MediaItemDto
            {
                Id = r.GetString(0),
                MediaNumber = r.GetString(1),
                Title = r.GetString(2),
                Artist = r.GetString(3),
                Album = r.GetString(4),
                CategoryId = r.GetInt32(5),
                CategoryName = r.IsDBNull(6) ? "Music" : r.GetString(6),
                FilePath = filePath,
                OriginalFilename = r.GetString(8),
                FileSizeBytes = r.GetInt64(9),
                Format = r.GetString(10),
                DurationMs = r.GetInt64(11),
                CueInMs = r.GetInt64(12),
                CueOutMs = r.GetInt64(13),
                IntroMs = r.GetInt64(14),
                OutroMs = r.GetInt64(15),
                TrackGainDb = r.GetDouble(16),
                IsMissing = r.GetInt32(17) == 1 || missingOnDisk,
                RtmsMediaId = r.IsDBNull(18) ? null : r.GetInt32(18),
                ClientName = r.GetString(19)
            });
        }
        return list;
    }

    public async Task<MediaItemDto?> GetMediaByIdAsync(string mediaId, CancellationToken ct = default)
    {
        var all = await GetMediaLibraryAsync(ct: ct);
        return all.FirstOrDefault(m => m.Id == mediaId);
    }

    /// <summary>
    /// Safely deletes a media record from the database without deleting the physical file unless deletePhysicalFile is explicitly true.
    /// </summary>
    public async Task<bool> DeleteMediaItemAsync(string mediaId, bool deletePhysicalFile = false, CancellationToken ct = default)
    {
        var existing = await GetMediaByIdAsync(mediaId, ct);
        if (existing == null) return false;

        await _writeLock.WaitAsync(ct);
        try
        {
            await using var conn = OpenConnection();
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = "DELETE FROM media_files WHERE id = $id;";
            cmd.Parameters.AddWithValue("$id", mediaId);
            await cmd.ExecuteNonQueryAsync(ct);
        }
        finally
        {
            _writeLock.Release();
        }

        if (deletePhysicalFile && File.Exists(existing.FilePath))
        {
            File.Delete(existing.FilePath);
        }

        return true;
    }

    public async Task RelinkMediaFileAsync(string mediaId, string newFilePath, CancellationToken ct = default)
    {
        await _writeLock.WaitAsync(ct);
        try
        {
            await using var conn = OpenConnection();
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = @"
                UPDATE media_files
                SET file_path = $path, is_missing = $missing, updated_at = $now
                WHERE id = $id;
            ";
            cmd.Parameters.AddWithValue("$id", mediaId);
            cmd.Parameters.AddWithValue("$path", newFilePath);
            cmd.Parameters.AddWithValue("$missing", File.Exists(newFilePath) ? 0 : 1);
            cmd.Parameters.AddWithValue("$now", DateTime.UtcNow.ToString("O"));
            await cmd.ExecuteNonQueryAsync(ct);
        }
        finally
        {
            _writeLock.Release();
        }
    }

    public async Task SaveQueueAsync(IEnumerable<QueueItemDto> queueItems, CancellationToken ct = default)
    {
        await _writeLock.WaitAsync(ct);
        try
        {
            await using var conn = OpenConnection();
            await using var tx = conn.BeginTransaction();

            await using (var clearCmd = conn.CreateCommand())
            {
                clearCmd.Transaction = tx;
                clearCmd.CommandText = "DELETE FROM playback_queue;";
                await clearCmd.ExecuteNonQueryAsync(ct);
            }

            int pos = 1;
            string nowIso = DateTime.UtcNow.ToString("O");
            foreach (var q in queueItems)
            {
                await using var cmd = conn.CreateCommand();
                cmd.Transaction = tx;
                cmd.CommandText = @"
                    INSERT INTO playback_queue (
                        id, position, media_id, schedule_event_id, schedule_id, rtms_schedule_id,
                        client_name, contract_number, scheduled_time, source, queue_status,
                        custom_start_ms, custom_end_ms, crossfade_ms, added_by, created_at
                    ) VALUES (
                        $id, $pos, $mediaId, $evId, $schId, $rtmsId,
                        $client, $contract, $schedTime, $source, $status,
                        $startMs, $endMs, $cfMs, $addedBy, $now
                    );
                ";
                cmd.Parameters.AddWithValue("$id", q.Id);
                cmd.Parameters.AddWithValue("$pos", pos++);
                cmd.Parameters.AddWithValue("$mediaId", q.MediaId);
                cmd.Parameters.AddWithValue("$evId", (object?)q.ScheduleEventId ?? DBNull.Value);
                cmd.Parameters.AddWithValue("$schId", (object?)q.ScheduleId ?? DBNull.Value);
                cmd.Parameters.AddWithValue("$rtmsId", q.RtmsScheduleId.HasValue ? q.RtmsScheduleId.Value : DBNull.Value);
                cmd.Parameters.AddWithValue("$client", q.ClientName);
                cmd.Parameters.AddWithValue("$contract", q.ContractNumber);
                cmd.Parameters.AddWithValue("$schedTime", q.ScheduledTime);
                cmd.Parameters.AddWithValue("$source", (int)q.Source);
                cmd.Parameters.AddWithValue("$status", (int)q.Status);
                cmd.Parameters.AddWithValue("$startMs", q.CustomStartMs);
                cmd.Parameters.AddWithValue("$endMs", q.CustomEndMs);
                cmd.Parameters.AddWithValue("$cfMs", q.CrossfadeMs);
                cmd.Parameters.AddWithValue("$addedBy", q.AddedBy);
                cmd.Parameters.AddWithValue("$now", nowIso);
                await cmd.ExecuteNonQueryAsync(ct);
            }

            await tx.CommitAsync(ct);
        }
        finally
        {
            _writeLock.Release();
        }
    }

    public async Task<List<QueueItemDto>> GetQueueAsync(CancellationToken ct = default)
    {
        await using var conn = OpenConnection();
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = @"
            SELECT q.id, q.position, q.media_id, m.media_number, m.title, m.artist, c.name, m.file_path,
                   m.duration_ms, q.custom_start_ms, q.custom_end_ms, q.crossfade_ms, m.track_gain_db,
                   q.source, q.schedule_event_id, q.schedule_id, q.rtms_schedule_id,
                   q.client_name, q.contract_number, q.scheduled_time, q.queue_status, q.added_by
            FROM playback_queue q
            INNER JOIN media_files m ON m.id = q.media_id
            LEFT JOIN media_categories c ON c.id = m.category_id
            ORDER BY q.position ASC;
        ";

        var list = new List<QueueItemDto>();
        await using var r = await cmd.ExecuteReaderAsync(ct);
        while (await r.ReadAsync(ct))
        {
            list.Add(new QueueItemDto
            {
                Id = r.GetString(0),
                Position = r.GetInt32(1),
                MediaId = r.GetString(2),
                MediaNumber = r.GetString(3),
                Title = r.GetString(4),
                Artist = r.GetString(5),
                CategoryName = r.IsDBNull(6) ? "Music" : r.GetString(6),
                FilePath = r.GetString(7),
                DurationMs = r.GetInt64(8),
                CustomStartMs = r.GetInt64(9),
                CustomEndMs = r.GetInt64(10),
                CrossfadeMs = r.GetInt32(11),
                TrackGainDb = r.GetDouble(12),
                Source = (PlaybackSourceType)r.GetInt32(13),
                ScheduleEventId = r.IsDBNull(14) ? null : r.GetString(14),
                ScheduleId = r.IsDBNull(15) ? null : r.GetString(15),
                RtmsScheduleId = r.IsDBNull(16) ? null : r.GetInt32(16),
                ClientName = r.GetString(17),
                ContractNumber = r.GetString(18),
                ScheduledTime = r.GetString(19),
                Status = (PlaybackRecordStatus)r.GetInt32(20),
                AddedBy = r.GetString(21)
            });
        }
        return list;
    }

    public async Task RecordPlaybackLogAsync(PlaybackLogDto log, bool enqueueRtmsSyncIfCommercial = true, CancellationToken ct = default)
    {
        await _writeLock.WaitAsync(ct);
        try
        {
            await using var conn = OpenConnection();
            await using var tx = conn.BeginTransaction();
            string nowIso = DateTime.UtcNow.ToString("O");

            await using (var cmd = conn.CreateCommand())
            {
                cmd.Transaction = tx;
                cmd.CommandText = @"
                    INSERT INTO playback_logs (
                        id, media_id, media_number, media_title, media_artist, media_category,
                        schedule_id, schedule_event_id, rtms_schedule_id, client_name, contract_number,
                        scheduled_time, started_at_utc, ended_at_utc, played_duration_ms, expected_duration_ms,
                        completion_status, playback_source, output_device, error_message, synced_to_rtms, created_at
                    ) VALUES (
                        $id, $mediaId, $mediaNum, $title, $artist, $cat,
                        $schId, $evId, $rtmsId, $client, $contract,
                        $schedTime, $startUtc, $endUtc, $playedMs, $expMs,
                        $status, $source, $dev, $err, $synced, $now
                    )
                    ON CONFLICT(id) DO UPDATE SET
                        ended_at_utc = excluded.ended_at_utc,
                        played_duration_ms = excluded.played_duration_ms,
                        completion_status = excluded.completion_status,
                        output_device = excluded.output_device,
                        error_message = excluded.error_message,
                        synced_to_rtms = excluded.synced_to_rtms;
                ";
                cmd.Parameters.AddWithValue("$id", log.Id);
                cmd.Parameters.AddWithValue("$mediaId", log.MediaId);
                cmd.Parameters.AddWithValue("$mediaNum", log.MediaNumber);
                cmd.Parameters.AddWithValue("$title", log.MediaTitle);
                cmd.Parameters.AddWithValue("$artist", log.MediaArtist);
                cmd.Parameters.AddWithValue("$cat", log.MediaCategory);
                cmd.Parameters.AddWithValue("$schId", (object?)log.ScheduleId ?? DBNull.Value);
                cmd.Parameters.AddWithValue("$evId", (object?)log.ScheduleEventId ?? DBNull.Value);
                cmd.Parameters.AddWithValue("$rtmsId", log.RtmsScheduleId.HasValue ? log.RtmsScheduleId.Value : DBNull.Value);
                cmd.Parameters.AddWithValue("$client", log.ClientName);
                cmd.Parameters.AddWithValue("$contract", log.ContractNumber);
                cmd.Parameters.AddWithValue("$schedTime", log.ScheduledTime);
                cmd.Parameters.AddWithValue("$startUtc", log.StartedAtUtc.ToString("O"));
                cmd.Parameters.AddWithValue("$endUtc", log.EndedAtUtc.HasValue ? log.EndedAtUtc.Value.ToString("O") : DBNull.Value);
                cmd.Parameters.AddWithValue("$playedMs", log.PlayedDurationMs);
                cmd.Parameters.AddWithValue("$expMs", log.ExpectedDurationMs);
                cmd.Parameters.AddWithValue("$status", (int)log.CompletionStatus);
                cmd.Parameters.AddWithValue("$source", (int)log.PlaybackSource);
                cmd.Parameters.AddWithValue("$dev", log.OutputDevice);
                cmd.Parameters.AddWithValue("$err", (object?)log.ErrorMessage ?? DBNull.Value);
                cmd.Parameters.AddWithValue("$synced", log.SyncedToRtms ? 1 : 0);
                cmd.Parameters.AddWithValue("$now", nowIso);
                await cmd.ExecuteNonQueryAsync(ct);
            }

            // If this is a finalized commercial or RTMS-linked event, atomically write to persistent sync_queue
            bool isFinalized = log.CompletionStatus is PlaybackRecordStatus.Completed or PlaybackRecordStatus.Failed or PlaybackRecordStatus.Missed;
            bool isCommercial = log.PlaybackSource == PlaybackSourceType.CommercialBreak ||
                                log.RtmsScheduleId.HasValue ||
                                string.Equals(log.MediaCategory, "Advertisements", StringComparison.OrdinalIgnoreCase);

            if (enqueueRtmsSyncIfCommercial && isFinalized && isCommercial)
            {
                string idempotencyKey = $"RTMS-LOG-{log.Id}-{log.CompletionStatus}";
                string payloadJson = JsonSerializer.Serialize(log);

                await using var syncCmd = conn.CreateCommand();
                syncCmd.Transaction = tx;
                syncCmd.CommandText = @"
                    INSERT OR IGNORE INTO sync_queue (
                        id, idempotency_key, operation_type, payload_json, playback_log_id,
                        status, attempt_count, next_retry_at_utc, created_at, updated_at
                    ) VALUES (
                        $id, $key, 'TRANSMISSION_REPORT', $payload, $logId,
                        'PENDING', 0, $now, $now, $now
                    );
                ";
                syncCmd.Parameters.AddWithValue("$id", Guid.NewGuid().ToString("N"));
                syncCmd.Parameters.AddWithValue("$key", idempotencyKey);
                syncCmd.Parameters.AddWithValue("$payload", payloadJson);
                syncCmd.Parameters.AddWithValue("$logId", log.Id);
                syncCmd.Parameters.AddWithValue("$now", nowIso);
                await syncCmd.ExecuteNonQueryAsync(ct);
            }

            await tx.CommitAsync(ct);
        }
        finally
        {
            _writeLock.Release();
        }
    }

    public async Task<List<PlaybackLogDto>> GetPlaybackLogsAsync(int limit = 200, CancellationToken ct = default)
    {
        await using var conn = OpenConnection();
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = @"
            SELECT id, media_id, media_number, media_title, media_artist, media_category,
                   schedule_id, schedule_event_id, rtms_schedule_id, client_name, contract_number,
                   scheduled_time, started_at_utc, ended_at_utc, played_duration_ms, expected_duration_ms,
                   completion_status, playback_source, output_device, error_message, synced_to_rtms
            FROM playback_logs
            ORDER BY started_at_utc DESC
            LIMIT $limit;
        ";
        cmd.Parameters.AddWithValue("$limit", limit);

        var logs = new List<PlaybackLogDto>();
        await using var r = await cmd.ExecuteReaderAsync(ct);
        while (await r.ReadAsync(ct))
        {
            logs.Add(new PlaybackLogDto
            {
                Id = r.GetString(0),
                MediaId = r.GetString(1),
                MediaNumber = r.GetString(2),
                MediaTitle = r.GetString(3),
                MediaArtist = r.GetString(4),
                MediaCategory = r.GetString(5),
                ScheduleId = r.IsDBNull(6) ? null : r.GetString(6),
                ScheduleEventId = r.IsDBNull(7) ? null : r.GetString(7),
                RtmsScheduleId = r.IsDBNull(8) ? null : r.GetInt32(8),
                ClientName = r.GetString(9),
                ContractNumber = r.GetString(10),
                ScheduledTime = r.GetString(11),
                StartedAtUtc = DateTime.Parse(r.GetString(12)).ToUniversalTime(),
                EndedAtUtc = r.IsDBNull(13) ? null : DateTime.Parse(r.GetString(13)).ToUniversalTime(),
                PlayedDurationMs = r.GetInt64(14),
                ExpectedDurationMs = r.GetInt64(15),
                CompletionStatus = (PlaybackRecordStatus)r.GetInt32(16),
                PlaybackSource = (PlaybackSourceType)r.GetInt32(17),
                OutputDevice = r.GetString(18),
                ErrorMessage = r.IsDBNull(19) ? null : r.GetString(19),
                SyncedToRtms = r.GetInt32(20) == 1
            });
        }
        return logs;
    }

    public async Task SavePlaylistAsync(PlaylistDto playlist, CancellationToken ct = default)
    {
        await _writeLock.WaitAsync(ct);
        try
        {
            await using var conn = OpenConnection();
            await using var tx = conn.BeginTransaction();
            string nowIso = DateTime.UtcNow.ToString("O");

            await using (var cmd = conn.CreateCommand())
            {
                cmd.Transaction = tx;
                cmd.CommandText = @"
                    INSERT INTO playlists (id, name, description, repeat_mode, shuffle_enabled, is_fallback, created_at, updated_at)
                    VALUES ($id, $name, $desc, $rep, $shuf, $fb, $now, $now)
                    ON CONFLICT(id) DO UPDATE SET
                        name = excluded.name,
                        description = excluded.description,
                        repeat_mode = excluded.repeat_mode,
                        shuffle_enabled = excluded.shuffle_enabled,
                        is_fallback = excluded.is_fallback,
                        updated_at = excluded.updated_at;
                ";
                cmd.Parameters.AddWithValue("$id", playlist.Id);
                cmd.Parameters.AddWithValue("$name", playlist.Name);
                cmd.Parameters.AddWithValue("$desc", playlist.Description);
                cmd.Parameters.AddWithValue("$rep", playlist.RepeatMode);
                cmd.Parameters.AddWithValue("$shuf", playlist.ShuffleEnabled ? 1 : 0);
                cmd.Parameters.AddWithValue("$fb", playlist.IsFallback ? 1 : 0);
                cmd.Parameters.AddWithValue("$now", nowIso);
                await cmd.ExecuteNonQueryAsync(ct);
            }

            await using (var delCmd = conn.CreateCommand())
            {
                delCmd.Transaction = tx;
                delCmd.CommandText = "DELETE FROM playlist_items WHERE playlist_id = $pid;";
                delCmd.Parameters.AddWithValue("$pid", playlist.Id);
                await delCmd.ExecuteNonQueryAsync(ct);
            }

            int pos = 1;
            foreach (var item in playlist.Items)
            {
                await using var itemCmd = conn.CreateCommand();
                itemCmd.Transaction = tx;
                itemCmd.CommandText = @"
                    INSERT INTO playlist_items (id, playlist_id, media_id, position, custom_cue_in_ms, custom_cue_out_ms, crossfade_ms, created_at)
                    VALUES ($id, $pid, $mid, $pos, $cueIn, $cueOut, $cf, $now);
                ";
                itemCmd.Parameters.AddWithValue("$id", string.IsNullOrWhiteSpace(item.Id) ? Guid.NewGuid().ToString("N") : item.Id);
                itemCmd.Parameters.AddWithValue("$pid", playlist.Id);
                itemCmd.Parameters.AddWithValue("$mid", item.MediaId);
                itemCmd.Parameters.AddWithValue("$pos", pos++);
                itemCmd.Parameters.AddWithValue("$cueIn", item.CustomCueInMs);
                itemCmd.Parameters.AddWithValue("$cueOut", item.CustomCueOutMs);
                itemCmd.Parameters.AddWithValue("$cf", item.CrossfadeMs);
                itemCmd.Parameters.AddWithValue("$now", nowIso);
                await itemCmd.ExecuteNonQueryAsync(ct);
            }

            await tx.CommitAsync(ct);
        }
        finally
        {
            _writeLock.Release();
        }
    }

    public async Task<List<PlaylistDto>> GetPlaylistsAsync(CancellationToken ct = default)
    {
        await using var conn = OpenConnection();
        var playlists = new List<PlaylistDto>();

        await using (var cmd = conn.CreateCommand())
        {
            cmd.CommandText = "SELECT id, name, description, repeat_mode, shuffle_enabled, is_fallback FROM playlists ORDER BY name ASC;";
            await using var r = await cmd.ExecuteReaderAsync(ct);
            while (await r.ReadAsync(ct))
            {
                playlists.Add(new PlaylistDto
                {
                    Id = r.GetString(0),
                    Name = r.GetString(1),
                    Description = r.GetString(2),
                    RepeatMode = r.GetString(3),
                    ShuffleEnabled = r.GetInt32(4) == 1,
                    IsFallback = r.GetInt32(5) == 1
                });
            }
        }

        foreach (var pl in playlists)
        {
            await using var itemCmd = conn.CreateCommand();
            itemCmd.CommandText = @"
                SELECT pi.id, pi.playlist_id, pi.media_id, pi.position, m.title, m.artist, c.name,
                       m.duration_ms, pi.custom_cue_in_ms, pi.custom_cue_out_ms, pi.crossfade_ms
                FROM playlist_items pi
                INNER JOIN media_files m ON m.id = pi.media_id
                LEFT JOIN media_categories c ON c.id = m.category_id
                WHERE pi.playlist_id = $pid
                ORDER BY pi.position ASC;
            ";
            itemCmd.Parameters.AddWithValue("$pid", pl.Id);
            await using var ir = await itemCmd.ExecuteReaderAsync(ct);
            while (await ir.ReadAsync(ct))
            {
                pl.Items.Add(new PlaylistItemDto
                {
                    Id = ir.GetString(0),
                    PlaylistId = ir.GetString(1),
                    MediaId = ir.GetString(2),
                    Position = ir.GetInt32(3),
                    Title = ir.GetString(4),
                    Artist = ir.GetString(5),
                    CategoryName = ir.IsDBNull(6) ? "Music" : ir.GetString(6),
                    DurationMs = ir.GetInt64(7),
                    CustomCueInMs = ir.GetInt64(8),
                    CustomCueOutMs = ir.GetInt64(9),
                    CrossfadeMs = ir.GetInt32(10)
                });
            }
        }

        return playlists;
    }

    public async Task DeletePlaylistAsync(string playlistId, CancellationToken ct = default)
    {
        await _writeLock.WaitAsync(ct);
        try
        {
            await using var conn = OpenConnection();
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = "DELETE FROM playlists WHERE id = $id;";
            cmd.Parameters.AddWithValue("$id", playlistId);
            await cmd.ExecuteNonQueryAsync(ct);
        }
        finally
        {
            _writeLock.Release();
        }
    }

    public async Task UpsertScheduleAsync(ScheduleDto schedule, CancellationToken ct = default)
    {
        await _writeLock.WaitAsync(ct);
        try
        {
            await using var conn = OpenConnection();
            await using var cmd = conn.CreateCommand();
            string nowIso = DateTime.UtcNow.ToString("O");
            cmd.CommandText = @"
                INSERT INTO schedules (
                    id, rtms_schedule_id, name, schedule_type, client_name, product_name, contract_number,
                    media_id, playlist_id, start_date, end_date, days_of_week_json, hour_points_json,
                    priority, grace_period_sec, interrupt_policy, status, created_at, updated_at
                ) VALUES (
                    $id, $rtmsId, $name, $type, $client, $prod, $contract,
                    $mid, $pid, $start, $end, $days, $hours,
                    $prio, $grace, $policy, $status, $now, $now
                )
                ON CONFLICT(id) DO UPDATE SET
                    rtms_schedule_id = excluded.rtms_schedule_id,
                    name = excluded.name,
                    schedule_type = excluded.schedule_type,
                    client_name = excluded.client_name,
                    product_name = excluded.product_name,
                    contract_number = excluded.contract_number,
                    media_id = excluded.media_id,
                    playlist_id = excluded.playlist_id,
                    start_date = excluded.start_date,
                    end_date = excluded.end_date,
                    days_of_week_json = excluded.days_of_week_json,
                    hour_points_json = excluded.hour_points_json,
                    priority = excluded.priority,
                    grace_period_sec = excluded.grace_period_sec,
                    interrupt_policy = excluded.interrupt_policy,
                    status = excluded.status,
                    updated_at = excluded.updated_at;
            ";
            cmd.Parameters.AddWithValue("$id", schedule.Id);
            cmd.Parameters.AddWithValue("$rtmsId", schedule.RtmsScheduleId.HasValue ? schedule.RtmsScheduleId.Value : DBNull.Value);
            cmd.Parameters.AddWithValue("$name", schedule.Name);
            cmd.Parameters.AddWithValue("$type", schedule.ScheduleType);
            cmd.Parameters.AddWithValue("$client", schedule.ClientName);
            cmd.Parameters.AddWithValue("$prod", schedule.ProductName);
            cmd.Parameters.AddWithValue("$contract", schedule.ContractNumber);
            cmd.Parameters.AddWithValue("$mid", (object?)schedule.MediaId ?? DBNull.Value);
            cmd.Parameters.AddWithValue("$pid", (object?)schedule.PlaylistId ?? DBNull.Value);
            cmd.Parameters.AddWithValue("$start", schedule.StartDate);
            cmd.Parameters.AddWithValue("$end", schedule.EndDate);
            cmd.Parameters.AddWithValue("$days", JsonSerializer.Serialize(schedule.DaysOfWeek));
            cmd.Parameters.AddWithValue("$hours", JsonSerializer.Serialize(schedule.HourPoints));
            cmd.Parameters.AddWithValue("$prio", schedule.Priority);
            cmd.Parameters.AddWithValue("$grace", schedule.GracePeriodSec);
            cmd.Parameters.AddWithValue("$policy", (int)schedule.InterruptPolicy);
            cmd.Parameters.AddWithValue("$status", schedule.Status);
            cmd.Parameters.AddWithValue("$now", nowIso);
            await cmd.ExecuteNonQueryAsync(ct);
        }
        finally
        {
            _writeLock.Release();
        }
    }

    public async Task<List<ScheduleDto>> GetSchedulesAsync(CancellationToken ct = default)
    {
        await using var conn = OpenConnection();
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = @"
            SELECT id, rtms_schedule_id, name, schedule_type, client_name, product_name, contract_number,
                   media_id, playlist_id, start_date, end_date, days_of_week_json, hour_points_json,
                   priority, grace_period_sec, interrupt_policy, status
            FROM schedules
            ORDER BY priority DESC, name ASC;
        ";

        var list = new List<ScheduleDto>();
        await using var r = await cmd.ExecuteReaderAsync(ct);
        while (await r.ReadAsync(ct))
        {
            var days = JsonSerializer.Deserialize<List<string>>(r.GetString(11)) ?? new List<string>();
            var hours = JsonSerializer.Deserialize<List<string>>(r.GetString(12)) ?? new List<string>();
            list.Add(new ScheduleDto
            {
                Id = r.GetString(0),
                RtmsScheduleId = r.IsDBNull(1) ? null : r.GetInt32(1),
                Name = r.GetString(2),
                ScheduleType = r.GetString(3),
                ClientName = r.GetString(4),
                ProductName = r.GetString(5),
                ContractNumber = r.GetString(6),
                MediaId = r.IsDBNull(7) ? null : r.GetString(7),
                PlaylistId = r.IsDBNull(8) ? null : r.GetString(8),
                StartDate = r.GetString(9),
                EndDate = r.GetString(10),
                DaysOfWeek = days,
                HourPoints = hours,
                Priority = r.GetInt32(13),
                GracePeriodSec = r.GetInt32(14),
                InterruptPolicy = (ScheduleInterruptPolicy)r.GetInt32(15),
                Status = r.GetString(16)
            });
        }
        return list;
    }

    public async Task<bool> TryInsertOrGetScheduleEventAsync(ScheduleEventDto ev, CancellationToken ct = default)
    {
        await _writeLock.WaitAsync(ct);
        try
        {
            await using var conn = OpenConnection();
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = @"
                INSERT OR IGNORE INTO schedule_events (
                    id, schedule_id, event_name, event_type, scheduled_date, scheduled_time,
                    scheduled_timestamp_utc, media_id, playlist_id, priority, grace_period_sec,
                    interrupt_policy, execution_status, notes, created_at
                ) VALUES (
                    $id, $schId, $name, $type, $date, $time,
                    $tsUtc, $mid, $pid, $prio, $grace,
                    $policy, $status, $notes, $now
                );
            ";
            cmd.Parameters.AddWithValue("$id", ev.Id);
            cmd.Parameters.AddWithValue("$schId", ev.ScheduleId);
            cmd.Parameters.AddWithValue("$name", ev.EventName);
            cmd.Parameters.AddWithValue("$type", ev.EventType);
            cmd.Parameters.AddWithValue("$date", ev.ScheduledDate);
            cmd.Parameters.AddWithValue("$time", ev.ScheduledTime);
            cmd.Parameters.AddWithValue("$tsUtc", ev.ScheduledTimestampUtc.ToString("O"));
            cmd.Parameters.AddWithValue("$mid", (object?)ev.MediaId ?? DBNull.Value);
            cmd.Parameters.AddWithValue("$pid", (object?)ev.PlaylistId ?? DBNull.Value);
            cmd.Parameters.AddWithValue("$prio", ev.Priority);
            cmd.Parameters.AddWithValue("$grace", ev.GracePeriodSec);
            cmd.Parameters.AddWithValue("$policy", (int)ev.InterruptPolicy);
            cmd.Parameters.AddWithValue("$status", (int)ev.ExecutionStatus);
            cmd.Parameters.AddWithValue("$notes", ev.Notes);
            cmd.Parameters.AddWithValue("$now", DateTime.UtcNow.ToString("O"));
            int rows = await cmd.ExecuteNonQueryAsync(ct);
            return rows > 0;
        }
        finally
        {
            _writeLock.Release();
        }
    }

    public async Task UpdateScheduleEventStatusAsync(string eventId, PlaybackRecordStatus status, string? playbackLogId = null, string? notes = null, CancellationToken ct = default)
    {
        await _writeLock.WaitAsync(ct);
        try
        {
            await using var conn = OpenConnection();
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = @"
                UPDATE schedule_events
                SET execution_status = $status,
                    executed_at_utc = $now,
                    playback_log_id = COALESCE($logId, playback_log_id),
                    notes = COALESCE($notes, notes)
                WHERE id = $id;
            ";
            cmd.Parameters.AddWithValue("$id", eventId);
            cmd.Parameters.AddWithValue("$status", (int)status);
            cmd.Parameters.AddWithValue("$now", DateTime.UtcNow.ToString("O"));
            cmd.Parameters.AddWithValue("$logId", (object?)playbackLogId ?? DBNull.Value);
            cmd.Parameters.AddWithValue("$notes", (object?)notes ?? DBNull.Value);
            await cmd.ExecuteNonQueryAsync(ct);
        }
        finally
        {
            _writeLock.Release();
        }
    }

    public async Task<List<ScheduleEventDto>> GetScheduleEventsForDateAsync(string dateYyyyMmDd, CancellationToken ct = default)
    {
        await using var conn = OpenConnection();
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = @"
            SELECT id, schedule_id, event_name, event_type, scheduled_date, scheduled_time,
                   scheduled_timestamp_utc, media_id, playlist_id, priority, grace_period_sec,
                   interrupt_policy, execution_status, executed_at_utc, playback_log_id, notes
            FROM schedule_events
            WHERE scheduled_date = $date
            ORDER BY scheduled_time ASC, priority DESC;
        ";
        cmd.Parameters.AddWithValue("$date", dateYyyyMmDd);

        var list = new List<ScheduleEventDto>();
        await using var r = await cmd.ExecuteReaderAsync(ct);
        while (await r.ReadAsync(ct))
        {
            list.Add(new ScheduleEventDto
            {
                Id = r.GetString(0),
                ScheduleId = r.GetString(1),
                EventName = r.GetString(2),
                EventType = r.GetString(3),
                ScheduledDate = r.GetString(4),
                ScheduledTime = r.GetString(5),
                ScheduledTimestampUtc = DateTime.Parse(r.GetString(6)).ToUniversalTime(),
                MediaId = r.IsDBNull(7) ? null : r.GetString(7),
                PlaylistId = r.IsDBNull(8) ? null : r.GetString(8),
                Priority = r.GetInt32(9),
                GracePeriodSec = r.GetInt32(10),
                InterruptPolicy = (ScheduleInterruptPolicy)r.GetInt32(11),
                ExecutionStatus = (PlaybackRecordStatus)r.GetInt32(12),
                ExecutedAtUtc = r.IsDBNull(13) ? null : DateTime.Parse(r.GetString(13)).ToUniversalTime(),
                PlaybackLogId = r.IsDBNull(14) ? null : r.GetString(14),
                Notes = r.GetString(15)
            });
        }
        return list;
    }

    public async Task SaveCartWallItemAsync(CartWallItemDto cart, CancellationToken ct = default)
    {
        await _writeLock.WaitAsync(ct);
        try
        {
            await using var conn = OpenConnection();
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = @"
                INSERT INTO cart_wall_items (id, bank_number, slot_index, label, color_hex, shortcut_key, media_id, playback_behavior, volume_db, updated_at)
                VALUES ($id, $bank, $slot, $label, $color, $key, $mid, $beh, $vol, $now)
                ON CONFLICT(bank_number, slot_index) DO UPDATE SET
                    label = excluded.label,
                    color_hex = excluded.color_hex,
                    shortcut_key = excluded.shortcut_key,
                    media_id = excluded.media_id,
                    playback_behavior = excluded.playback_behavior,
                    volume_db = excluded.volume_db,
                    updated_at = excluded.updated_at;
            ";
            cmd.Parameters.AddWithValue("$id", cart.Id);
            cmd.Parameters.AddWithValue("$bank", cart.BankNumber);
            cmd.Parameters.AddWithValue("$slot", cart.SlotIndex);
            cmd.Parameters.AddWithValue("$label", cart.Label);
            cmd.Parameters.AddWithValue("$color", cart.ColorHex);
            cmd.Parameters.AddWithValue("$key", cart.ShortcutKey);
            cmd.Parameters.AddWithValue("$mid", (object?)cart.MediaId ?? DBNull.Value);
            cmd.Parameters.AddWithValue("$beh", (int)cart.PlaybackBehavior);
            cmd.Parameters.AddWithValue("$vol", cart.VolumeDb);
            cmd.Parameters.AddWithValue("$now", DateTime.UtcNow.ToString("O"));
            await cmd.ExecuteNonQueryAsync(ct);
        }
        finally
        {
            _writeLock.Release();
        }
    }

    public async Task<List<CartWallItemDto>> GetCartWallItemsAsync(int bankNumber = 1, CancellationToken ct = default)
    {
        await using var conn = OpenConnection();
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = @"
            SELECT c.id, c.bank_number, c.slot_index, c.label, c.color_hex, c.shortcut_key,
                   c.media_id, m.title, m.file_path, m.duration_ms, c.playback_behavior, c.volume_db
            FROM cart_wall_items c
            LEFT JOIN media_files m ON m.id = c.media_id
            WHERE c.bank_number = $bank
            ORDER BY c.slot_index ASC;
        ";
        cmd.Parameters.AddWithValue("$bank", bankNumber);

        var list = new List<CartWallItemDto>();
        await using var r = await cmd.ExecuteReaderAsync(ct);
        while (await r.ReadAsync(ct))
        {
            list.Add(new CartWallItemDto
            {
                Id = r.GetString(0),
                BankNumber = r.GetInt32(1),
                SlotIndex = r.GetInt32(2),
                Label = r.GetString(3),
                ColorHex = r.GetString(4),
                ShortcutKey = r.GetString(5),
                MediaId = r.IsDBNull(6) ? null : r.GetString(6),
                MediaTitle = r.IsDBNull(7) ? "" : r.GetString(7),
                FilePath = r.IsDBNull(8) ? "" : r.GetString(8),
                DurationMs = r.IsDBNull(9) ? 0 : r.GetInt64(9),
                PlaybackBehavior = (CartPlaybackBehavior)r.GetInt32(10),
                VolumeDb = r.GetDouble(11)
            });
        }
        return list;
    }

    public async Task RecordSilenceIncidentAsync(SilenceIncidentDto incident, CancellationToken ct = default)
    {
        await _writeLock.WaitAsync(ct);
        try
        {
            await using var conn = OpenConnection();
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = @"
                INSERT INTO silence_incidents (id, detected_at_utc, resolved_at_utc, duration_ms, threshold_db, operating_mode, active_media_id, recovery_action_taken, notes)
                VALUES ($id, $det, $res, $dur, $thr, $mode, $mid, $act, $notes)
                ON CONFLICT(id) DO UPDATE SET
                    resolved_at_utc = excluded.resolved_at_utc,
                    duration_ms = excluded.duration_ms,
                    recovery_action_taken = excluded.recovery_action_taken,
                    notes = excluded.notes;
            ";
            cmd.Parameters.AddWithValue("$id", incident.Id);
            cmd.Parameters.AddWithValue("$det", incident.DetectedAtUtc.ToString("O"));
            cmd.Parameters.AddWithValue("$res", incident.ResolvedAtUtc.HasValue ? incident.ResolvedAtUtc.Value.ToString("O") : DBNull.Value);
            cmd.Parameters.AddWithValue("$dur", incident.DurationMs);
            cmd.Parameters.AddWithValue("$thr", incident.ThresholdDb);
            cmd.Parameters.AddWithValue("$mode", (int)incident.OperatingMode);
            cmd.Parameters.AddWithValue("$mid", (object?)incident.ActiveMediaId ?? DBNull.Value);
            cmd.Parameters.AddWithValue("$act", incident.RecoveryActionTaken);
            cmd.Parameters.AddWithValue("$notes", incident.Notes);
            await cmd.ExecuteNonQueryAsync(ct);
        }
        finally
        {
            _writeLock.Release();
        }
    }

    public async Task<List<(string Id, string IdempotencyKey, string OperationType, string PayloadJson, string? PlaybackLogId, int AttemptCount)>> GetPendingSyncQueueItemsAsync(CancellationToken ct = default)
    {
        await using var conn = OpenConnection();
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = @"
            SELECT id, idempotency_key, operation_type, payload_json, playback_log_id, attempt_count
            FROM sync_queue
            WHERE status = 'PENDING' AND next_retry_at_utc <= $now
            ORDER BY created_at ASC
            LIMIT 100;
        ";
        cmd.Parameters.AddWithValue("$now", DateTime.UtcNow.ToString("O"));

        var items = new List<(string, string, string, string, string?, int)>();
        await using var r = await cmd.ExecuteReaderAsync(ct);
        while (await r.ReadAsync(ct))
        {
            items.Add((
                r.GetString(0),
                r.GetString(1),
                r.GetString(2),
                r.GetString(3),
                r.IsDBNull(4) ? null : r.GetString(4),
                r.GetInt32(5)));
        }
        return items;
    }

    public async Task MarkSyncQueueItemCompletedAsync(string syncId, string? playbackLogId, CancellationToken ct = default)
    {
        await _writeLock.WaitAsync(ct);
        try
        {
            await using var conn = OpenConnection();
            await using var tx = conn.BeginTransaction();
            string nowIso = DateTime.UtcNow.ToString("O");

            await using (var cmd = conn.CreateCommand())
            {
                cmd.Transaction = tx;
                cmd.CommandText = "UPDATE sync_queue SET status = 'SYNCED', updated_at = $now WHERE id = $id;";
                cmd.Parameters.AddWithValue("$id", syncId);
                cmd.Parameters.AddWithValue("$now", nowIso);
                await cmd.ExecuteNonQueryAsync(ct);
            }

            if (!string.IsNullOrWhiteSpace(playbackLogId))
            {
                await using var logCmd = conn.CreateCommand();
                logCmd.Transaction = tx;
                logCmd.CommandText = "UPDATE playback_logs SET synced_to_rtms = 1 WHERE id = $logId;";
                logCmd.Parameters.AddWithValue("$logId", playbackLogId);
                await logCmd.ExecuteNonQueryAsync(ct);
            }

            await tx.CommitAsync(ct);
        }
        finally
        {
            _writeLock.Release();
        }
    }

    public async Task MarkSyncQueueItemFailedAttemptAsync(string syncId, int currentAttempts, string errorMessage, CancellationToken ct = default)
    {
        await _writeLock.WaitAsync(ct);
        try
        {
            await using var conn = OpenConnection();
            await using var cmd = conn.CreateCommand();
            int nextAttempts = currentAttempts + 1;
            int backoffSeconds = (int)Math.Min(3600, Math.Pow(2, Math.Min(nextAttempts, 10)) * 5);
            string nextRetryIso = DateTime.UtcNow.AddSeconds(backoffSeconds).ToString("O");

            cmd.CommandText = @"
                UPDATE sync_queue
                SET attempt_count = $att,
                    next_retry_at_utc = $nextRetry,
                    last_error = $err,
                    updated_at = $now
                WHERE id = $id;
            ";
            cmd.Parameters.AddWithValue("$id", syncId);
            cmd.Parameters.AddWithValue("$att", nextAttempts);
            cmd.Parameters.AddWithValue("$nextRetry", nextRetryIso);
            cmd.Parameters.AddWithValue("$err", errorMessage);
            cmd.Parameters.AddWithValue("$now", DateTime.UtcNow.ToString("O"));
            await cmd.ExecuteNonQueryAsync(ct);
        }
        finally
        {
            _writeLock.Release();
        }
    }

    public async Task RecordActivityLogAsync(string username, string role, string action, string details, string entityType = "", string entityId = "", CancellationToken ct = default)
    {
        await _writeLock.WaitAsync(ct);
        try
        {
            await using var conn = OpenConnection();
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = @"
                INSERT INTO activity_logs (id, user_id, username, role, action, entity_type, entity_id, details, created_at)
                VALUES ($id, $uid, $user, $role, $act, $etype, $eid, $det, $now);
            ";
            cmd.Parameters.AddWithValue("$id", Guid.NewGuid().ToString("N"));
            cmd.Parameters.AddWithValue("$uid", $"USR-{username.ToUpperInvariant()}");
            cmd.Parameters.AddWithValue("$user", username);
            cmd.Parameters.AddWithValue("$role", role);
            cmd.Parameters.AddWithValue("$act", action);
            cmd.Parameters.AddWithValue("$etype", entityType);
            cmd.Parameters.AddWithValue("$eid", entityId);
            cmd.Parameters.AddWithValue("$det", details);
            cmd.Parameters.AddWithValue("$now", DateTime.UtcNow.ToString("O"));
            await cmd.ExecuteNonQueryAsync(ct);
        }
        finally
        {
            _writeLock.Release();
        }
    }

    public async Task RecordErrorLogAsync(string severity, string module, string message, string? exceptionDetail = null, CancellationToken ct = default)
    {
        await _writeLock.WaitAsync(ct);
        try
        {
            await using var conn = OpenConnection();
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = @"
                INSERT INTO error_logs (id, severity, module, message, exception_detail, resolved, created_at)
                VALUES ($id, $sev, $mod, $msg, $ex, 0, $now);
            ";
            cmd.Parameters.AddWithValue("$id", Guid.NewGuid().ToString("N"));
            cmd.Parameters.AddWithValue("$sev", severity);
            cmd.Parameters.AddWithValue("$mod", module);
            cmd.Parameters.AddWithValue("$msg", message);
            cmd.Parameters.AddWithValue("$ex", (object?)exceptionDetail ?? DBNull.Value);
            cmd.Parameters.AddWithValue("$now", DateTime.UtcNow.ToString("O"));
            await cmd.ExecuteNonQueryAsync(ct);
        }
        finally
        {
            _writeLock.Release();
        }
    }

    public async Task<string?> GetSettingAsync(string key, CancellationToken ct = default)
    {
        await using var conn = OpenConnection();
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT value FROM system_settings WHERE key = $k LIMIT 1;";
        cmd.Parameters.AddWithValue("$k", key);
        var res = await cmd.ExecuteScalarAsync(ct);
        return res?.ToString();
    }

    public async Task SetSettingAsync(string key, string value, string updatedBy = "ADMIN", CancellationToken ct = default)
    {
        await _writeLock.WaitAsync(ct);
        try
        {
            await using var conn = OpenConnection();
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = @"
                INSERT INTO system_settings (key, value, category, description, updated_by, updated_at)
                VALUES ($k, $v, 'General', '', $by, $now)
                ON CONFLICT(key) DO UPDATE SET
                    value = excluded.value,
                    updated_by = excluded.updated_by,
                    updated_at = excluded.updated_at;
            ";
            cmd.Parameters.AddWithValue("$k", key);
            cmd.Parameters.AddWithValue("$v", value);
            cmd.Parameters.AddWithValue("$by", updatedBy);
            cmd.Parameters.AddWithValue("$now", DateTime.UtcNow.ToString("O"));
            await cmd.ExecuteNonQueryAsync(ct);
        }
        finally
        {
            _writeLock.Release();
        }
    }

    /// <summary>
    /// Purges all media, playlists, schedules, events, active queue, playback logs, sync queue, silence incidents,
    /// and resets the 3 Cartwall banks (24 slots) to unassigned empty studio slots while preserving system settings,
    /// categories, and user accounts.
    /// </summary>
    public async Task PurgeAllOperationalAndDemoRecordsAsync(CancellationToken ct = default)
    {
        await _writeLock.WaitAsync(ct);
        try
        {
            await using var conn = OpenConnection();
            await using var tx = conn.BeginTransaction();

            await using (var cmd = conn.CreateCommand())
            {
                cmd.Transaction = tx;
                cmd.CommandText = @"
                    DELETE FROM playback_queue;
                    DELETE FROM playlist_items;
                    DELETE FROM playlists;
                    DELETE FROM schedule_events;
                    DELETE FROM schedules;
                    DELETE FROM cart_wall_items;
                    DELETE FROM playback_logs;
                    DELETE FROM sync_queue;
                    DELETE FROM silence_incidents;
                    DELETE FROM media_files;
                ";
                await cmd.ExecuteNonQueryAsync(ct);
            }

            // Initialize 3 clean, unassigned Cartwall banks (8 slots each, F1-F8) ready for real studio assignment
            var colors = new[] { "#1E293B", "#1E293B", "#1E293B", "#1E293B", "#1E293B", "#1E293B", "#1E293B", "#1E293B" };
            string nowIso = DateTime.UtcNow.ToString("O");
            for (int bank = 1; bank <= 3; bank++)
            {
                for (int slot = 1; slot <= 8; slot++)
                {
                    await using var cartCmd = conn.CreateCommand();
                    cartCmd.Transaction = tx;
                    cartCmd.CommandText = @"
                        INSERT INTO cart_wall_items (id, bank_number, slot_index, label, color_hex, shortcut_key, media_id, playback_behavior, volume_db, updated_at)
                        VALUES ($id, $bank, $slot, $label, $color, $key, NULL, 1, 0.0, $now);
                    ";
                    cartCmd.Parameters.AddWithValue("$id", $"CART-B{bank}-SLOT-{slot}");
                    cartCmd.Parameters.AddWithValue("$bank", bank);
                    cartCmd.Parameters.AddWithValue("$slot", slot);
                    cartCmd.Parameters.AddWithValue("$label", $"Empty Slot {slot} (Right-Click to Assign)");
                    cartCmd.Parameters.AddWithValue("$color", colors[slot - 1]);
                    cartCmd.Parameters.AddWithValue("$key", $"F{slot}");
                    cartCmd.Parameters.AddWithValue("$now", nowIso);
                    await cartCmd.ExecuteNonQueryAsync(ct);
                }
            }

            await tx.CommitAsync(ct);
        }
        finally
        {
            _writeLock.Release();
        }

        // Delete any synthetic demo audio files in the StationAudio folder
        try
        {
            string stationAudioDir = Path.Combine(Path.GetDirectoryName(_dbFilePath)!, "StationAudio");
            if (Directory.Exists(stationAudioDir))
            {
                Directory.Delete(stationAudioDir, recursive: true);
            }
        }
        catch { }
    }

    /// <summary>
    /// Creates an online hot backup of the SQLite WAL database using the SQLite Backup API.
    /// </summary>
    public async Task<string> CreateDatabaseBackupAsync(string? destinationPath = null, CancellationToken ct = default)
    {
        await _writeLock.WaitAsync(ct);
        try
        {
            string backupFile = destinationPath ?? Path.Combine(
                Path.GetDirectoryName(_dbFilePath)!,
                "Backups",
                $"krystal_playout_backup_{DateTime.UtcNow:yyyyMMdd_HHmmss}.db");

            Directory.CreateDirectory(Path.GetDirectoryName(backupFile)!);

            await using var sourceConn = OpenConnection();
            var destBuilder = new SqliteConnectionStringBuilder
            {
                DataSource = backupFile,
                Mode = SqliteOpenMode.ReadWriteCreate,
                Pooling = false
            };
            await using var destConn = new SqliteConnection(destBuilder.ToString());
            await destConn.OpenAsync(ct);
            sourceConn.BackupDatabase(destConn);
            return backupFile;
        }
        finally
        {
            _writeLock.Release();
        }
    }

    public void Dispose()
    {
        _writeLock.Dispose();
    }
}

