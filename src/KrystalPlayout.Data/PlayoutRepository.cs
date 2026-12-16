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
public sealed record SchemaMigrationDto(int Version, string Name, string AppliedAtUtc, string Notes);
public sealed record ScheduleCancellationResult(List<string> CancelledEventIds, List<string> RemovedQueueItemIds);
public sealed record RtmsReconciliationResult(List<string> CancelledScheduleIds, List<string> CancelledEventIds, List<string> RemovedQueueItemIds);

public sealed class PlayoutRepository : IDisposable
{
    public const int CurrentSchemaVersion = 5;

    private readonly string _dbFilePath;
    private readonly string _connectionString;
    private readonly SemaphoreSlim _writeLock = new(1, 1);

    private const string MediaSelectColumnsSql = @"
        m.id, m.media_number, m.title, m.artist, m.album, m.category_id, c.name,
        m.file_path, m.original_filename, m.file_size_bytes, m.format, m.duration_ms,
        m.cue_in_ms, m.cue_out_ms, m.intro_ms, m.outro_ms, m.track_gain_db, m.is_missing,
        m.rtms_media_id, m.client_name, m.created_at,
        c.code, c.color_hex, m.product_name, m.description, m.keywords,
        m.release_year, m.stop_date_utc, m.fade_in_ms, m.fade_out_ms, m.updated_at,
        m.play_count, m.last_played_utc,
        m.checksum_sha256, m.asset_type, m.start_date_utc, m.eom_ms,
        m.hourly_restrictions_json, m.station_associations_json, m.distribution_status, m.custom_fields_json";

    public string DatabaseFilePath => _dbFilePath;
    public string? LastPreMigrationBackupPath { get; private set; }
    public long LastCommittedRundownVersion { get; private set; } = 1;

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

            // Check prior schema state before altering anything so existing studio DBs get an automatic hot backup
            bool hadExistingSchema = await TableExistsAsync(conn, "media_files", null, cancellationToken);
            int priorAppliedVersion = 0;
            if (hadExistingSchema && await TableExistsAsync(conn, "schema_migrations", null, cancellationToken))
            {
                await using var verCmd = conn.CreateCommand();
                verCmd.CommandText = "SELECT COALESCE(MAX(version), 0) FROM schema_migrations;";
                priorAppliedVersion = Convert.ToInt32(await verCmd.ExecuteScalarAsync(cancellationToken));
            }

            if (hadExistingSchema && priorAppliedVersion < CurrentSchemaVersion)
            {
                string preBackupPath = Path.Combine(
                    Path.GetDirectoryName(_dbFilePath)!,
                    "Backups",
                    $"krystal_playout_pre_migration_v{priorAppliedVersion}_to_v{CurrentSchemaVersion}_{DateTime.UtcNow:yyyyMMdd_HHmmss}.db");
                LastPreMigrationBackupPath = await BackupDatabaseCoreAsync(conn, preBackupPath, cancellationToken);
            }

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
                    weeks_of_month_json TEXT NOT NULL DEFAULT '[]',
                    hour_points_json TEXT NOT NULL DEFAULT '[]',
                    competitor_group TEXT NULL,
                    client_category_id INTEGER NULL,
                    client_category_name TEXT NULL,
                    exclusive_priority_one INTEGER NOT NULL DEFAULT 0,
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

                CREATE TABLE IF NOT EXISTS rotator_members (
                    id TEXT PRIMARY KEY,
                    rotator_media_id TEXT NOT NULL REFERENCES media_files(id) ON DELETE CASCADE,
                    member_media_id TEXT NOT NULL REFERENCES media_files(id) ON DELETE CASCADE,
                    sort_order INTEGER NOT NULL DEFAULT 0,
                    is_enabled INTEGER NOT NULL DEFAULT 1,
                    last_played_utc TEXT NULL
                );

                CREATE TABLE IF NOT EXISTS cartwall_pages (
                    id TEXT PRIMARY KEY,
                    bank_number INTEGER NOT NULL UNIQUE,
                    name TEXT NOT NULL,
                    description TEXT NOT NULL DEFAULT '',
                    sort_order INTEGER NOT NULL DEFAULT 1,
                    is_default INTEGER NOT NULL DEFAULT 0,
                    created_by TEXT NOT NULL DEFAULT 'SYSTEM',
                    created_at TEXT NOT NULL,
                    updated_at TEXT NOT NULL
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

                CREATE TABLE IF NOT EXISTS deleted_playlist_items (
                    id TEXT PRIMARY KEY,
                    original_item_id TEXT NOT NULL,
                    playlist_id TEXT NOT NULL DEFAULT '__ON_AIR__',
                    playlist_date TEXT NOT NULL,
                    original_position INTEGER NOT NULL,
                    media_id TEXT NOT NULL,
                    media_number TEXT NOT NULL DEFAULT '',
                    title TEXT NOT NULL,
                    artist TEXT NOT NULL DEFAULT '',
                    category_name TEXT NOT NULL DEFAULT 'Music',
                    duration_ms INTEGER NOT NULL DEFAULT 0,
                    crossfade_ms INTEGER NOT NULL DEFAULT 1500,
                    scheduled_time TEXT NOT NULL DEFAULT '',
                    deleted_by TEXT NOT NULL DEFAULT 'STUDIO_OP',
                    deleted_at_utc TEXT NOT NULL,
                    is_restored INTEGER NOT NULL DEFAULT 0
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

                CREATE TABLE IF NOT EXISTS voice_track_sessions (
                    id TEXT PRIMARY KEY,
                    playlist_entry_id TEXT NOT NULL UNIQUE,
                    playlist_name TEXT NOT NULL DEFAULT 'Today (On-Air)',
                    station_name TEXT NOT NULL DEFAULT 'Krystal 99.5 FM',
                    title TEXT NOT NULL DEFAULT 'Voice Track',
                    previous_media_id TEXT NULL,
                    following_media_id TEXT NULL,
                    active_media_id TEXT NULL,
                    active_file_path TEXT NULL,
                    duration_ms INTEGER NOT NULL DEFAULT 0,
                    active_version_number INTEGER NOT NULL DEFAULT 0,
                    state INTEGER NOT NULL DEFAULT 1,
                    destination_station TEXT NOT NULL DEFAULT 'Krystal 99.5 FM',
                    is_distribution_overridden INTEGER NOT NULL DEFAULT 0,
                    distribution_override_reason TEXT NOT NULL DEFAULT '',
                    distribution_status INTEGER NOT NULL DEFAULT 0,
                    distribution_message TEXT NOT NULL DEFAULT 'Pending',
                    recorded_by TEXT NOT NULL DEFAULT 'STUDIO_OP',
                    created_at TEXT NOT NULL,
                    updated_at TEXT NOT NULL
                );

                CREATE TABLE IF NOT EXISTS voice_track_versions (
                    id TEXT PRIMARY KEY,
                    session_id TEXT NOT NULL REFERENCES voice_track_sessions(id) ON DELETE CASCADE,
                    version_number INTEGER NOT NULL,
                    media_id TEXT NOT NULL,
                    file_path TEXT NOT NULL,
                    duration_ms INTEGER NOT NULL DEFAULT 0,
                    recorded_by TEXT NOT NULL DEFAULT 'STUDIO_OP',
                    recorded_at_utc TEXT NOT NULL,
                    is_active INTEGER NOT NULL DEFAULT 1,
                    notes TEXT NOT NULL DEFAULT ''
                );

                CREATE TABLE IF NOT EXISTS voice_track_transitions (
                    id TEXT PRIMARY KEY,
                    session_id TEXT NOT NULL UNIQUE REFERENCES voice_track_sessions(id) ON DELETE CASCADE,
                    vt_start_offset_ms INTEGER NOT NULL DEFAULT 0,
                    vt_end_offset_ms INTEGER NOT NULL DEFAULT 0,
                    prev_to_vt_overlap_ms INTEGER NOT NULL DEFAULT 1200,
                    vt_to_next_overlap_ms INTEGER NOT NULL DEFAULT 1200,
                    vt_fade_in_ms INTEGER NOT NULL DEFAULT 100,
                    vt_fade_out_ms INTEGER NOT NULL DEFAULT 300,
                    prev_fade_out_ms INTEGER NOT NULL DEFAULT 1000,
                    next_fade_in_ms INTEGER NOT NULL DEFAULT 200,
                    updated_at TEXT NOT NULL
                );

                CREATE TABLE IF NOT EXISTS format_clocks (
                    id TEXT PRIMARY KEY,
                    name TEXT NOT NULL,
                    description TEXT NOT NULL DEFAULT '',
                    target_duration_minutes INTEGER NOT NULL DEFAULT 60,
                    artist_separation_minutes INTEGER NOT NULL DEFAULT 60,
                    title_separation_minutes INTEGER NOT NULL DEFAULT 120,
                    updated_at TEXT NOT NULL
                );

                CREATE TABLE IF NOT EXISTS format_clock_slots (
                    id TEXT PRIMARY KEY,
                    clock_id TEXT NOT NULL REFERENCES format_clocks(id) ON DELETE CASCADE,
                    slot_order INTEGER NOT NULL,
                    category_id INTEGER NOT NULL DEFAULT 1,
                    category_name TEXT NOT NULL DEFAULT 'Music',
                    slot_type TEXT NOT NULL DEFAULT 'Category',
                    crossfade_ms INTEGER NOT NULL DEFAULT 1500
                );

                CREATE TABLE IF NOT EXISTS schedule_exceptions (
                    id TEXT PRIMARY KEY,
                    schedule_id TEXT NOT NULL,
                    exception_date TEXT NOT NULL,
                    exception_type TEXT NOT NULL,
                    original_time TEXT,
                    new_time TEXT,
                    hour_points_override_json TEXT,
                    reason TEXT,
                    updated_at_utc TEXT NOT NULL
                );
                CREATE INDEX IF NOT EXISTS idx_schedule_exceptions_sched_date
                    ON schedule_exceptions(schedule_id, exception_date);

                CREATE TABLE IF NOT EXISTS schema_migrations (
                    version INTEGER PRIMARY KEY,
                    name TEXT NOT NULL,
                    applied_at_utc TEXT NOT NULL,
                    notes TEXT NOT NULL DEFAULT ''
                );
            ";
            await cmd.ExecuteNonQueryAsync(cancellationToken);

            await ApplyVersionedMigrationsAsync(conn, tx, cancellationToken);

            await SeedDefaultDataAsync(conn, tx, cancellationToken);

            // Backfill play_count & last_played_utc from verified playback_logs where not yet populated
            await using (var bfCmd = conn.CreateCommand())
            {
                bfCmd.Transaction = tx;
                bfCmd.CommandText = @"
                    UPDATE media_files
                    SET play_count = COALESCE((
                            SELECT COUNT(*) FROM playback_logs pl
                            WHERE pl.media_id = media_files.id AND pl.completion_status IN (3, 7)
                        ), 0),
                        last_played_utc = (
                            SELECT MAX(pl.started_at_utc) FROM playback_logs pl
                            WHERE pl.media_id = media_files.id AND pl.completion_status IN (2, 3, 7)
                        )
                    WHERE play_count = 0 AND last_played_utc IS NULL;
                ";
                await bfCmd.ExecuteNonQueryAsync(cancellationToken);
            }

            await tx.CommitAsync(cancellationToken);
        }
        finally
        {
            _writeLock.Release();
        }

        // Automatically clean up any legacy duplicate media_files rows (re-pointing references safely)
        try { await DeduplicateMediaLibraryAsync(cancellationToken); } catch { }
    }

    private static async Task<bool> TableExistsAsync(SqliteConnection conn, string tableName, SqliteTransaction? tx, CancellationToken ct)
    {
        await using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = "SELECT COUNT(*) FROM sqlite_master WHERE type = 'table' AND name = $name;";
        cmd.Parameters.AddWithValue("$name", tableName);
        return Convert.ToInt32(await cmd.ExecuteScalarAsync(ct)) > 0;
    }

    private static async Task<HashSet<string>> GetTableColumnsAsync(SqliteConnection conn, SqliteTransaction tx, string tableName, CancellationToken ct)
    {
        var cols = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        await using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = $"PRAGMA table_info({tableName});";
        await using var r = await cmd.ExecuteReaderAsync(ct);
        while (await r.ReadAsync(ct))
        {
            cols.Add(r.GetString(1));
        }
        return cols;
    }

    private static async Task EnsureColumnExistsAsync(
        SqliteConnection conn,
        SqliteTransaction tx,
        HashSet<string> existingColumns,
        string tableName,
        string columnName,
        string columnDefinitionSql,
        CancellationToken ct)
    {
        if (existingColumns.Contains(columnName)) return;
        await using var alterCmd = conn.CreateCommand();
        alterCmd.Transaction = tx;
        alterCmd.CommandText = $"ALTER TABLE {tableName} ADD COLUMN {columnName} {columnDefinitionSql};";
        await alterCmd.ExecuteNonQueryAsync(ct);
        existingColumns.Add(columnName);
    }

    private static async Task ApplyVersionedMigrationsAsync(SqliteConnection conn, SqliteTransaction tx, CancellationToken ct)
    {
        var applied = new HashSet<int>();
        await using (var selCmd = conn.CreateCommand())
        {
            selCmd.Transaction = tx;
            selCmd.CommandText = "SELECT version FROM schema_migrations;";
            await using var r = await selCmd.ExecuteReaderAsync(ct);
            while (await r.ReadAsync(ct))
            {
                applied.Add(r.GetInt32(0));
            }
        }

        // Migration v1: Baseline extended media_files and cart_wall_items columns (idempotent column checks)
        if (!applied.Contains(1))
        {
            var mediaCols = await GetTableColumnsAsync(conn, tx, "media_files", ct);
            await EnsureColumnExistsAsync(conn, tx, mediaCols, "media_files", "product_name", "TEXT NOT NULL DEFAULT ''", ct);
            await EnsureColumnExistsAsync(conn, tx, mediaCols, "media_files", "description", "TEXT NOT NULL DEFAULT ''", ct);
            await EnsureColumnExistsAsync(conn, tx, mediaCols, "media_files", "keywords", "TEXT NOT NULL DEFAULT ''", ct);
            await EnsureColumnExistsAsync(conn, tx, mediaCols, "media_files", "release_year", "INTEGER NULL", ct);
            await EnsureColumnExistsAsync(conn, tx, mediaCols, "media_files", "stop_date_utc", "TEXT NULL", ct);
            await EnsureColumnExistsAsync(conn, tx, mediaCols, "media_files", "fade_in_ms", "INTEGER NOT NULL DEFAULT 0", ct);
            await EnsureColumnExistsAsync(conn, tx, mediaCols, "media_files", "fade_out_ms", "INTEGER NOT NULL DEFAULT 1500", ct);
            await EnsureColumnExistsAsync(conn, tx, mediaCols, "media_files", "asset_type", "INTEGER NOT NULL DEFAULT 0", ct);
            await EnsureColumnExistsAsync(conn, tx, mediaCols, "media_files", "start_date_utc", "TEXT NULL", ct);
            await EnsureColumnExistsAsync(conn, tx, mediaCols, "media_files", "eom_ms", "INTEGER NOT NULL DEFAULT 0", ct);
            await EnsureColumnExistsAsync(conn, tx, mediaCols, "media_files", "hourly_restrictions_json", "TEXT NOT NULL DEFAULT ''", ct);
            await EnsureColumnExistsAsync(conn, tx, mediaCols, "media_files", "station_associations_json", "TEXT NOT NULL DEFAULT ''", ct);
            await EnsureColumnExistsAsync(conn, tx, mediaCols, "media_files", "distribution_status", "TEXT NOT NULL DEFAULT 'Local Station Ready'", ct);
            await EnsureColumnExistsAsync(conn, tx, mediaCols, "media_files", "custom_fields_json", "TEXT NOT NULL DEFAULT ''", ct);
            await EnsureColumnExistsAsync(conn, tx, mediaCols, "media_files", "play_count", "INTEGER NOT NULL DEFAULT 0", ct);
            await EnsureColumnExistsAsync(conn, tx, mediaCols, "media_files", "last_played_utc", "TEXT NULL", ct);

            var cartCols = await GetTableColumnsAsync(conn, tx, "cart_wall_items", ct);
            await EnsureColumnExistsAsync(conn, tx, cartCols, "cart_wall_items", "display_label_2", "TEXT NOT NULL DEFAULT ''", ct);
            await EnsureColumnExistsAsync(conn, tx, cartCols, "cart_wall_items", "display_label_3", "TEXT NOT NULL DEFAULT ''", ct);
            await EnsureColumnExistsAsync(conn, tx, cartCols, "cart_wall_items", "display_label_4", "TEXT NOT NULL DEFAULT ''", ct);
            await EnsureColumnExistsAsync(conn, tx, cartCols, "cart_wall_items", "text_color_hex", "TEXT NOT NULL DEFAULT '#FFFFFF'", ct);
            await EnsureColumnExistsAsync(conn, tx, cartCols, "cart_wall_items", "font_size", "REAL NOT NULL DEFAULT 12.0", ct);
            await EnsureColumnExistsAsync(conn, tx, cartCols, "cart_wall_items", "action_type", "INTEGER NOT NULL DEFAULT 0", ct);
            await EnsureColumnExistsAsync(conn, tx, cartCols, "cart_wall_items", "action_target", "TEXT NOT NULL DEFAULT ''", ct);
            await EnsureColumnExistsAsync(conn, tx, cartCols, "cart_wall_items", "output_route", "TEXT NOT NULL DEFAULT 'Main Program'", ct);
            await EnsureColumnExistsAsync(conn, tx, cartCols, "cart_wall_items", "fade_out_ms", "INTEGER NOT NULL DEFAULT 250", ct);

            await RecordSchemaMigrationAsync(conn, tx, 1, "001_baseline_media_and_cartwall_columns", "Ensured extended media_files and cart_wall_items columns.", ct);
        }

        // Migration v2: Persist Voice Track, Segue, Fade, and Copy metadata on playback_queue
        if (!applied.Contains(2))
        {
            var qCols = await GetTableColumnsAsync(conn, tx, "playback_queue", ct);
            await EnsureColumnExistsAsync(conn, tx, qCols, "playback_queue", "eom_ms", "INTEGER NULL", ct);
            await EnsureColumnExistsAsync(conn, tx, qCols, "playback_queue", "fade_in_ms", "INTEGER NULL", ct);
            await EnsureColumnExistsAsync(conn, tx, qCols, "playback_queue", "fade_out_ms", "INTEGER NULL", ct);
            await EnsureColumnExistsAsync(conn, tx, qCols, "playback_queue", "is_voice_track", "INTEGER NOT NULL DEFAULT 0", ct);
            await EnsureColumnExistsAsync(conn, tx, qCols, "playback_queue", "has_saved_voice_track", "INTEGER NOT NULL DEFAULT 0", ct);
            await EnsureColumnExistsAsync(conn, tx, qCols, "playback_queue", "voice_track_session_id", "TEXT NULL", ct);
            await EnsureColumnExistsAsync(conn, tx, qCols, "playback_queue", "voice_track_distribution_status", "TEXT NULL", ct);
            await EnsureColumnExistsAsync(conn, tx, qCols, "playback_queue", "linked_prev_media_id", "TEXT NULL", ct);
            await EnsureColumnExistsAsync(conn, tx, qCols, "playback_queue", "linked_next_media_id", "TEXT NULL", ct);
            await EnsureColumnExistsAsync(conn, tx, qCols, "playback_queue", "has_accepted_segue_edit", "INTEGER NOT NULL DEFAULT 0", ct);
            await EnsureColumnExistsAsync(conn, tx, qCols, "playback_queue", "has_accepted_media_edit", "INTEGER NOT NULL DEFAULT 0", ct);
            await EnsureColumnExistsAsync(conn, tx, qCols, "playback_queue", "is_copy", "INTEGER NOT NULL DEFAULT 0", ct);

            await RecordSchemaMigrationAsync(conn, tx, 2, "002_playback_queue_vt_and_segue_fidelity", "Added Voice Track, SEG, fade, EOM, and copy persistence columns to playback_queue.", ct);
        }

        // Migration v3: SQLite performance indexes across logs, schedules, queue, outbox sync, media, rotators & VT
        if (!applied.Contains(3))
        {
            await using var idxCmd = conn.CreateCommand();
            idxCmd.Transaction = tx;
            idxCmd.CommandText = @"
                CREATE INDEX IF NOT EXISTS idx_media_files_file_path ON media_files(file_path);
                CREATE INDEX IF NOT EXISTS idx_media_files_category ON media_files(category_id);
                CREATE INDEX IF NOT EXISTS idx_playback_queue_position ON playback_queue(position);
                CREATE INDEX IF NOT EXISTS idx_playback_queue_media_id ON playback_queue(media_id);
                CREATE INDEX IF NOT EXISTS idx_playback_logs_started_at ON playback_logs(started_at_utc DESC);
                CREATE INDEX IF NOT EXISTS idx_playback_logs_media_status ON playback_logs(media_id, completion_status);
                CREATE INDEX IF NOT EXISTS idx_playback_logs_schedule_event ON playback_logs(schedule_event_id);
                CREATE INDEX IF NOT EXISTS idx_schedule_events_date_status ON schedule_events(scheduled_date, execution_status);
                CREATE INDEX IF NOT EXISTS idx_schedule_events_sched_ts ON schedule_events(scheduled_timestamp_utc);
                CREATE INDEX IF NOT EXISTS idx_schedule_events_media ON schedule_events(media_id);
                CREATE INDEX IF NOT EXISTS idx_sync_queue_status_retry ON sync_queue(status, next_retry_at_utc);
                CREATE INDEX IF NOT EXISTS idx_activity_logs_created_at ON activity_logs(created_at DESC);
                CREATE INDEX IF NOT EXISTS idx_rotator_members_rotator ON rotator_members(rotator_media_id, sort_order);
                CREATE INDEX IF NOT EXISTS idx_rotator_members_member ON rotator_members(member_media_id);
                CREATE INDEX IF NOT EXISTS idx_vt_versions_session ON voice_track_versions(session_id, version_number);
            ";
            await idxCmd.ExecuteNonQueryAsync(ct);

            await RecordSchemaMigrationAsync(conn, tx, 3, "003_operational_performance_indexes", "Added SQLite indexes on playback_logs, schedule_events, playback_queue, sync_queue, activity_logs, media_files, rotators, and VT versions.", ct);
        }

        // Migration v4: P2.1 WeeksOfMonth & Priority 1 competitor group metadata on schedules
        if (!applied.Contains(4))
        {
            var schCols = await GetTableColumnsAsync(conn, tx, "schedules", ct);
            await EnsureColumnExistsAsync(conn, tx, schCols, "schedules", "weeks_of_month_json", "TEXT NOT NULL DEFAULT '[]'", ct);
            await EnsureColumnExistsAsync(conn, tx, schCols, "schedules", "competitor_group", "TEXT NULL", ct);
            await EnsureColumnExistsAsync(conn, tx, schCols, "schedules", "client_category_id", "INTEGER NULL", ct);
            await EnsureColumnExistsAsync(conn, tx, schCols, "schedules", "client_category_name", "TEXT NULL", ct);
            await EnsureColumnExistsAsync(conn, tx, schCols, "schedules", "exclusive_priority_one", "INTEGER NOT NULL DEFAULT 0", ct);

            await RecordSchemaMigrationAsync(conn, tx, 4, "004_schedule_weeks_and_competitor_group", "Added weeks_of_month_json, competitor_group, client category metadata, and exclusive_priority_one to schedules.", ct);
        }

        // Migration v5: Additive queue lock_kind + item_origin columns, deterministic backfill, and operational indexes
        if (!applied.Contains(5))
        {
            var qCols = await GetTableColumnsAsync(conn, tx, "playback_queue", ct);
            await EnsureColumnExistsAsync(conn, tx, qCols, "playback_queue", "lock_kind", "INTEGER NOT NULL DEFAULT 0", ct);
            await EnsureColumnExistsAsync(conn, tx, qCols, "playback_queue", "item_origin", "TEXT NOT NULL DEFAULT ''", ct);

            await using (var lockBackfillCmd = conn.CreateCommand())
            {
                lockBackfillCmd.Transaction = tx;
                lockBackfillCmd.CommandText = @"
                    UPDATE playback_queue
                    SET lock_kind = CASE
                        WHEN source = 2
                          OR rtms_schedule_id IS NOT NULL
                          OR EXISTS (
                              SELECT 1 FROM schedules s
                              WHERE s.id = playback_queue.schedule_id AND s.rtms_schedule_id IS NOT NULL
                          ) THEN 2
                        WHEN source = 1
                          OR schedule_event_id IS NOT NULL
                          OR schedule_id IS NOT NULL THEN 1
                        ELSE 0
                    END
                    WHERE lock_kind = 0;
                ";
                await lockBackfillCmd.ExecuteNonQueryAsync(ct);
            }

            await using (var originBackfillCmd = conn.CreateCommand())
            {
                originBackfillCmd.Transaction = tx;
                originBackfillCmd.CommandText = @"
                    UPDATE playback_queue
                    SET item_origin = CASE
                        WHEN is_voice_track = 1 THEN 'VT'
                        WHEN lock_kind = 2 THEN 'RTMS'
                        WHEN lock_kind = 1 THEN COALESCE('LOCAL_SCHEDULE:' || schedule_id, 'LOCAL_SCHEDULE')
                        WHEN UPPER(added_by) LIKE 'CLOCK:%' THEN added_by
                        WHEN UPPER(added_by) LIKE 'PLAYLIST:%' THEN added_by
                        WHEN UPPER(added_by) LIKE 'AUTO-ROTATION:%' THEN 'PLAYLIST:' || SUBSTR(added_by, 15)
                        ELSE 'MANUAL'
                    END
                    WHERE item_origin = '';
                ";
                await originBackfillCmd.ExecuteNonQueryAsync(ct);
            }

            await using (var idx5Cmd = conn.CreateCommand())
            {
                idx5Cmd.Transaction = tx;
                idx5Cmd.CommandText = @"
                    CREATE INDEX IF NOT EXISTS idx_playback_queue_schedule_event ON playback_queue(schedule_event_id);
                    CREATE INDEX IF NOT EXISTS idx_playback_queue_lock_origin ON playback_queue(lock_kind, item_origin);
                    CREATE INDEX IF NOT EXISTS idx_schedules_rtms_id ON schedules(rtms_schedule_id);
                ";
                await idx5Cmd.ExecuteNonQueryAsync(ct);
            }

            await RecordSchemaMigrationAsync(
                conn,
                tx,
                5,
                "005_queue_lock_kind_and_item_origin",
                "Added lock_kind and item_origin to playback_queue with deterministic RTMS/local/VT/clock/manual backfill and indexes.",
                ct);
        }

        await using var userVerCmd = conn.CreateCommand();
        userVerCmd.Transaction = tx;
        userVerCmd.CommandText = $"PRAGMA user_version = {CurrentSchemaVersion};";
        await userVerCmd.ExecuteNonQueryAsync(ct);
    }

    private static async Task RecordSchemaMigrationAsync(
        SqliteConnection conn,
        SqliteTransaction tx,
        int version,
        string name,
        string notes,
        CancellationToken ct)
    {
        await using var ins = conn.CreateCommand();
        ins.Transaction = tx;
        ins.CommandText = @"
            INSERT OR IGNORE INTO schema_migrations (version, name, applied_at_utc, notes)
            VALUES ($v, $name, $now, $notes);
        ";
        ins.Parameters.AddWithValue("$v", version);
        ins.Parameters.AddWithValue("$name", name);
        ins.Parameters.AddWithValue("$now", DateTime.UtcNow.ToString("O"));
        ins.Parameters.AddWithValue("$notes", notes);
        await ins.ExecuteNonQueryAsync(ct);
    }

    public async Task<List<SchemaMigrationDto>> GetAppliedSchemaMigrationsAsync(CancellationToken ct = default)
    {
        await using var conn = OpenConnection();
        if (!await TableExistsAsync(conn, "schema_migrations", null, ct))
            return new();

        await using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT version, name, applied_at_utc, notes FROM schema_migrations ORDER BY version ASC;";
        var list = new List<SchemaMigrationDto>();
        await using var r = await cmd.ExecuteReaderAsync(ct);
        while (await r.ReadAsync(ct))
        {
            list.Add(new SchemaMigrationDto(r.GetInt32(0), r.GetString(1), r.GetString(2), r.GetString(3)));
        }
        return list;
    }


    public async Task<int> GetSchemaUserVersionAsync(CancellationToken ct = default)
    {
        await using var conn = OpenConnection();
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = "PRAGMA user_version;";
        return Convert.ToInt32(await cmd.ExecuteScalarAsync(ct));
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
            ((int)MediaCategoryType.Other, "Other", "OTH", "#757575", 500),
            (10, "Voice Tracks", "VT", "#EC4899", 200),
            (11, "Promos", "PRO", "#10B981", 300),
            (12, "News", "NWS", "#F59E0B", 200)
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

        // Seed default Cartwall pages (non-destructive, preserves user pages & existing cart_wall_items)
        var defaultPages = new (string Id, int Bank, string Name, int Order, int IsDefault)[]
        {
            ("CW-PAGE-1", 1, "Station IDs & Jingles", 1, 1),
            ("CW-PAGE-2", 2, "Sweepers & Promos", 2, 0),
            ("CW-PAGE-3", 3, "Sound Effects", 3, 0)
        };
        foreach (var p in defaultPages)
        {
            await using var pCmd = conn.CreateCommand();
            pCmd.Transaction = tx;
            pCmd.CommandText = @"
                INSERT OR IGNORE INTO cartwall_pages (id, bank_number, name, description, sort_order, is_default, created_by, created_at, updated_at)
                VALUES ($id, $bank, $name, '', $ord, $def, 'SYSTEM', $now, $now);
            ";
            pCmd.Parameters.AddWithValue("$id", p.Id);
            pCmd.Parameters.AddWithValue("$bank", p.Bank);
            pCmd.Parameters.AddWithValue("$name", p.Name);
            pCmd.Parameters.AddWithValue("$ord", p.Order);
            pCmd.Parameters.AddWithValue("$def", p.IsDefault);
            pCmd.Parameters.AddWithValue("$now", nowIso);
            await pCmd.ExecuteNonQueryAsync(ct);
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
            ("StationName", "Krystal 99.5 FM", "General", "Broadcast Station On-Air Call Sign"),
            ("ProcessPriority", "High", "General", "Desktop Studio Process Priority"),
            ("CloseAction", "Ask", "General", "Window Close Action (Ask, KeepServiceRunning, StopAllAndExit)"),
            ("AskOnClose", "true", "General", "Prompt before closing Krystal Playout Studio"),
            ("StartWithWindows", "false", "General", "Launch Krystal Playout on Windows startup"),
            ("VoiceTrackFolder", "VoiceTracks\\", "General", "Default Voice Track & Sweeper Folder"),
            ("OperatingMode", "Automated", "Playback", "Default Playout Operating Mode"),
            ("DefaultCrossfadeMs", "1500", "Playback", "Default Crossfade Duration in Milliseconds"),
            ("VolumeScale", "Logarithmic (dB)", "Playback", "Master Volume Fader Scale"),
            ("AutoPlayOnServiceBoot", "false", "Playback", "Automatically Start Playout on Service Boot"),
            ("KeepScheduledTracksOnExit", "true", "Playback", "Preserve Scheduled Tracks in Queue on Exit"),
            ("SilenceThresholdDb", "-55.0", "Silence", "Silence Detection Threshold in dBFS"),
            ("SilenceTimeoutSeconds", "15.0", "Silence", "Silence Duration Before Emergency Fallback"),
            ("SilenceAutoRecoveryEnabled", "true", "Silence", "Trigger Emergency Fallback Playlist on Silence"),
            ("TimeZoneId", "W. Central Africa Standard Time", "Scheduler", "Broadcast Station Time Zone"),
            ("PriorityOneConflictMode", "NonCompetingCategory", "Scheduler", "Priority 1 conflict policy: NonCompetingCategory or StrictExclusive"),
            ("ApiEnabled", "true", "API", "Enable Local Krystal Playout REST & SignalR API"),
            ("ApiHost", "127.0.0.1", "API", "Local API Bind Address (127.0.0.1 or 0.0.0.0)"),
            ("ApiPort", "5188", "API", "Local HTTP REST & SignalR Port"),
            ("ApiKey", "", "API", "Optional Bearer / X-API-Key for External API Clients"),
            ("ApiCorsEnabled", "true", "API", "Allow Cross-Origin Requests (CORS) for Web Dashboards"),
            ("RtmsBaseUrl", "http://127.0.0.1:8000/api", "API", "Krystal RTMS Server API Base URL"),
            ("RtmsApiKey", "", "API", "Krystal RTMS Server API Bearer Token / Key"),
            ("RtmsSyncIntervalSeconds", "60", "API", "Automatic RTMS Schedule & Log Sync Interval"),
            ("RtmsAutoSyncEnabled", "true", "API", "Enable Periodic Automatic RTMS Synchronization"),
            ("RundownVersion", "1", "Rundown", "Monotonic authoritative rundown version")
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
        byte[] salt = RandomNumberGenerator.GetBytes(16);
        byte[] hash = Rfc2898DeriveBytes.Pbkdf2(
            Encoding.UTF8.GetBytes(password),
            salt,
            100_000,
            HashAlgorithmName.SHA256,
            32);
        return $"PBKDF2$100000${Convert.ToBase64String(salt)}${Convert.ToBase64String(hash)}";
    }

    public static bool VerifyPassword(string password, string storedHash)
    {
        if (string.IsNullOrWhiteSpace(storedHash)) return false;

        if (storedHash.StartsWith("PBKDF2$", StringComparison.Ordinal))
        {
            var parts = storedHash.Split('$');
            if (parts.Length != 4 || !int.TryParse(parts[1], out int iterations)) return false;
            try
            {
                byte[] salt = Convert.FromBase64String(parts[2]);
                byte[] expected = Convert.FromBase64String(parts[3]);
                byte[] actual = Rfc2898DeriveBytes.Pbkdf2(
                    Encoding.UTF8.GetBytes(password),
                    salt,
                    iterations,
                    HashAlgorithmName.SHA256,
                    expected.Length);
                return CryptographicOperations.FixedTimeEquals(actual, expected);
            }
            catch
            {
                return false;
            }
        }

        // Backward-compatible verification for legacy SHA-256 hashes (auto-upgraded to PBKDF2 on login)
        byte[] legacyActual = SHA256.HashData(Encoding.UTF8.GetBytes("KrystalPlayoutSalt2026:" + password));
        try
        {
            byte[] legacyExpected = Convert.FromHexString(storedHash);
            return CryptographicOperations.FixedTimeEquals(legacyActual, legacyExpected);
        }
        catch
        {
            return false;
        }
    }

    public async Task<(bool Authenticated, string UserId, string DisplayName, UserRole Role)> AuthenticateUserAsync(string username, string password)
    {
        string userId;
        string displayName;
        string storedHash;
        UserRole role;
        bool isActive;

        await using (var conn = OpenConnection())
        await using (var cmd = conn.CreateCommand())
        {
            cmd.CommandText = @"
                SELECT id, display_name, password_hash, role, is_active
                FROM user_accounts
                WHERE LOWER(username) = LOWER($user)
                LIMIT 1;
            ";
            cmd.Parameters.AddWithValue("$user", username);

            await using var reader = await cmd.ExecuteReaderAsync();
            if (!await reader.ReadAsync()) return (false, string.Empty, string.Empty, UserRole.PresenterDj);

            userId = reader.GetString(0);
            displayName = reader.GetString(1);
            storedHash = reader.GetString(2);
            role = (UserRole)reader.GetInt32(3);
            isActive = reader.GetInt32(4) == 1;
        }

        if (!isActive || !VerifyPassword(password, storedHash))
            return (false, string.Empty, string.Empty, UserRole.PresenterDj);

        // Upgrade legacy SHA-256 hash to PBKDF2 and update last_login_at (on a clean connection after reader closes)
        try
        {
            await _writeLock.WaitAsync();
            try
            {
                await using var updConn = OpenConnection();
                await using var updCmd = updConn.CreateCommand();
                bool upgradeHash = !storedHash.StartsWith("PBKDF2$", StringComparison.Ordinal);
                updCmd.CommandText = upgradeHash
                    ? "UPDATE user_accounts SET password_hash = $h, last_login_at = $now WHERE id = $id;"
                    : "UPDATE user_accounts SET last_login_at = $now WHERE id = $id;";
                if (upgradeHash) updCmd.Parameters.AddWithValue("$h", HashPassword(password));
                updCmd.Parameters.AddWithValue("$now", DateTime.UtcNow.ToString("O"));
                updCmd.Parameters.AddWithValue("$id", userId);
                await updCmd.ExecuteNonQueryAsync();
            }
            finally
            {
                _writeLock.Release();
            }
        }
        catch { }

        return (true, userId, displayName, role);
    }

    public async Task<string> UpsertMediaItemAsync(MediaItemDto item, CancellationToken ct = default)
    {
        await _writeLock.WaitAsync(ct);
        try
        {
            await using var conn = OpenConnection();
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = "CREATE INDEX IF NOT EXISTS idx_media_files_checksum ON media_files(checksum_sha256);";
            await cmd.ExecuteNonQueryAsync(ct);

            var res = await UpsertOrReuseMediaAssetLockedAsync(conn, item, preserveExistingMetadataOnReuse: false, deduplicateByContentAndPath: false, ct);
            return res.Asset?.Id ?? item.Id;
        }
        finally
        {
            _writeLock.Release();
        }
    }

    public static string ComputeFileSha256(string filePath)
    {
        if (string.IsNullOrWhiteSpace(filePath) || filePath.StartsWith("rotator://", StringComparison.OrdinalIgnoreCase) || !File.Exists(filePath))
            return string.Empty;
        try
        {
            using var fs = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            byte[] hash = SHA256.HashData(fs);
            return Convert.ToHexString(hash).ToLowerInvariant();
        }
        catch
        {
            return string.Empty;
        }
    }

    public async Task<MediaImportResultDto> UpsertOrReuseMediaAssetAsync(
        MediaItemDto item,
        bool preserveExistingMetadataOnReuse = true,
        CancellationToken ct = default)
    {
        await _writeLock.WaitAsync(ct);
        try
        {
            await using var conn = OpenConnection();
            await using var idxCmd = conn.CreateCommand();
            idxCmd.CommandText = "CREATE INDEX IF NOT EXISTS idx_media_files_checksum ON media_files(checksum_sha256);";
            await idxCmd.ExecuteNonQueryAsync(ct);

            return await UpsertOrReuseMediaAssetLockedAsync(conn, item, preserveExistingMetadataOnReuse, deduplicateByContentAndPath: true, ct);
        }
        finally
        {
            _writeLock.Release();
        }
    }

    private async Task<MediaImportResultDto> UpsertOrReuseMediaAssetLockedAsync(
        SqliteConnection conn,
        MediaItemDto item,
        bool preserveExistingMetadataOnReuse,
        bool deduplicateByContentAndPath,
        CancellationToken ct)
    {
        bool isRotator = item.AssetType == MediaAssetType.Rotator ||
                         (!string.IsNullOrWhiteSpace(item.FilePath) && item.FilePath.StartsWith("rotator://", StringComparison.OrdinalIgnoreCase));
        string effectiveChecksum = !isRotator && string.IsNullOrWhiteSpace(item.ChecksumSha256)
            ? ComputeFileSha256(item.FilePath)
            : (item.ChecksumSha256 ?? string.Empty);

        MediaItemDto? matchedExisting = null;
        if (!isRotator && deduplicateByContentAndPath)
        {
            if (!string.IsNullOrWhiteSpace(item.FilePath))
            {
                await using var pathCmd = conn.CreateCommand();
                pathCmd.CommandText = $@"
                    SELECT {MediaSelectColumnsSql}
                    FROM media_files m
                    LEFT JOIN media_categories c ON c.id = m.category_id
                    WHERE LOWER(m.file_path) = LOWER($path)
                    LIMIT 1;";
                pathCmd.Parameters.AddWithValue("$path", item.FilePath);
                await using var r = await pathCmd.ExecuteReaderAsync(ct);
                if (await r.ReadAsync(ct))
                    matchedExisting = ReadMediaItemFromReader(r);
            }

            if (matchedExisting == null && !string.IsNullOrWhiteSpace(effectiveChecksum))
            {
                await using var shaCmd = conn.CreateCommand();
                shaCmd.CommandText = $@"
                    SELECT {MediaSelectColumnsSql}
                    FROM media_files m
                    LEFT JOIN media_categories c ON c.id = m.category_id
                    WHERE m.checksum_sha256 = $sha AND m.checksum_sha256 <> ''
                    ORDER BY m.is_missing ASC, m.created_at ASC
                    LIMIT 1;";
                shaCmd.Parameters.AddWithValue("$sha", effectiveChecksum);
                await using var r = await shaCmd.ExecuteReaderAsync(ct);
                if (await r.ReadAsync(ct))
                    matchedExisting = ReadMediaItemFromReader(r);
            }
        }

        if (matchedExisting == null && item.RtmsMediaId.HasValue)
        {
            await using var rtmsCmd = conn.CreateCommand();
            rtmsCmd.CommandText = $@"
                SELECT {MediaSelectColumnsSql}
                FROM media_files m
                LEFT JOIN media_categories c ON c.id = m.category_id
                WHERE m.rtms_media_id = $rmid
                LIMIT 1;";
            rtmsCmd.Parameters.AddWithValue("$rmid", item.RtmsMediaId.Value);
            await using var r = await rtmsCmd.ExecuteReaderAsync(ct);
            if (await r.ReadAsync(ct))
                matchedExisting = ReadMediaItemFromReader(r);
        }

        if (matchedExisting == null && !string.IsNullOrWhiteSpace(item.Id))
        {
            await using var idCmd = conn.CreateCommand();
            idCmd.CommandText = $@"
                SELECT {MediaSelectColumnsSql}
                FROM media_files m
                LEFT JOIN media_categories c ON c.id = m.category_id
                WHERE m.id = $id
                LIMIT 1;";
            idCmd.Parameters.AddWithValue("$id", item.Id);
            await using var r = await idCmd.ExecuteReaderAsync(ct);
            if (await r.ReadAsync(ct))
                matchedExisting = ReadMediaItemFromReader(r);
        }

        if (matchedExisting != null && preserveExistingMetadataOnReuse)
        {
            bool physicalExists = !string.IsNullOrWhiteSpace(matchedExisting.FilePath) && File.Exists(matchedExisting.FilePath);
            string updatedPath = !physicalExists && !string.IsNullOrWhiteSpace(item.FilePath) && File.Exists(item.FilePath)
                ? item.FilePath
                : matchedExisting.FilePath;
            string updatedChecksum = !string.IsNullOrWhiteSpace(matchedExisting.ChecksumSha256)
                ? matchedExisting.ChecksumSha256
                : effectiveChecksum;
            long updatedSize = matchedExisting.FileSizeBytes > 0 ? matchedExisting.FileSizeBytes : item.FileSizeBytes;
            long updatedDur = matchedExisting.DurationMs > 0 ? matchedExisting.DurationMs : item.DurationMs;
            bool nowMissing = !isRotator && (string.IsNullOrWhiteSpace(updatedPath) || !File.Exists(updatedPath));

            if (!string.Equals(updatedPath, matchedExisting.FilePath, StringComparison.OrdinalIgnoreCase) ||
                !string.Equals(updatedChecksum, matchedExisting.ChecksumSha256, StringComparison.OrdinalIgnoreCase) ||
                updatedSize != matchedExisting.FileSizeBytes ||
                updatedDur != matchedExisting.DurationMs ||
                nowMissing != matchedExisting.IsMissing)
            {
                await using var healCmd = conn.CreateCommand();
                healCmd.CommandText = @"
                    UPDATE media_files
                    SET file_path = $path,
                        checksum_sha256 = $sha,
                        file_size_bytes = $sz,
                        duration_ms = $dur,
                        is_missing = $miss,
                        updated_at = $now
                    WHERE id = $id;";
                healCmd.Parameters.AddWithValue("$path", updatedPath);
                healCmd.Parameters.AddWithValue("$sha", updatedChecksum);
                healCmd.Parameters.AddWithValue("$sz", updatedSize);
                healCmd.Parameters.AddWithValue("$dur", updatedDur);
                healCmd.Parameters.AddWithValue("$miss", nowMissing ? 1 : 0);
                healCmd.Parameters.AddWithValue("$now", DateTime.UtcNow.ToString("O"));
                healCmd.Parameters.AddWithValue("$id", matchedExisting.Id);
                await healCmd.ExecuteNonQueryAsync(ct);

                matchedExisting = matchedExisting with
                {
                    FilePath = updatedPath,
                    ChecksumSha256 = updatedChecksum,
                    FileSizeBytes = updatedSize,
                    DurationMs = updatedDur,
                    IsMissing = nowMissing
                };
            }

            return new MediaImportResultDto
            {
                Ok = true,
                StatusCode = 200,
                ReusedExisting = true,
                FilePath = item.FilePath,
                Message = $"Reused existing library asset '{matchedExisting.Title}' ({matchedExisting.MediaNumber}).",
                Asset = matchedExisting
            };
        }

        string effectiveId = matchedExisting?.Id ?? (string.IsNullOrWhiteSpace(item.Id) ? Guid.NewGuid().ToString("N") : item.Id);
        string effectiveMediaNum = item.MediaNumber?.Trim() ?? string.Empty;
        bool needsAutoNum = string.IsNullOrWhiteSpace(effectiveMediaNum) ||
                            effectiveMediaNum.StartsWith("AUTO", StringComparison.OrdinalIgnoreCase);

        if (!needsAutoNum)
        {
            await using var numChk = conn.CreateCommand();
            numChk.CommandText = "SELECT COUNT(*) FROM media_files WHERE LOWER(media_number) = LOWER($num) AND id <> $id;";
            numChk.Parameters.AddWithValue("$num", effectiveMediaNum);
            numChk.Parameters.AddWithValue("$id", effectiveId);
            if (Convert.ToInt32(await numChk.ExecuteScalarAsync(ct)) > 0)
            {
                if (matchedExisting == null)
                    needsAutoNum = true;
                else
                    return new MediaImportResultDto
                    {
                        Ok = false,
                        StatusCode = 409,
                        FilePath = item.FilePath,
                        Message = $"Media Asset ID '{effectiveMediaNum}' is already assigned to another asset."
                    };
            }
        }

        if (needsAutoNum)
        {
            effectiveMediaNum = await GenerateNextSequentialMediaNumberLockedAsync(conn, ct);
        }

        await using var cmd = conn.CreateCommand();
        string nowIso = DateTime.UtcNow.ToString("O");
        cmd.CommandText = @"
            INSERT INTO media_files (
                id, media_number, title, artist, album, category_id, file_path, original_filename,
                file_size_bytes, format, duration_ms, cue_in_ms, cue_out_ms, intro_ms, outro_ms,
                track_gain_db, checksum_sha256, is_missing, rtms_media_id, client_name,
                product_name, description, keywords, release_year, stop_date_utc, fade_in_ms, fade_out_ms,
                asset_type, start_date_utc, eom_ms, hourly_restrictions_json, station_associations_json,
                distribution_status, custom_fields_json,
                created_at, updated_at
            ) VALUES (
                $id, $num, $title, $artist, $album, $catId, $path, $orig,
                $size, $fmt, $dur, $cueIn, $cueOut, $intro, $outro,
                $gain, $checksum, $missing, $rtmsId, $client,
                $product, $desc, $keywords, $year, $stopDate, $fadeIn, $fadeOut,
                $assetType, $startDate, $eomMs, $hourly, $stations,
                $distStatus, $customFields,
                $now, $now
            )
            ON CONFLICT(id) DO UPDATE SET
                media_number = excluded.media_number,
                title = excluded.title,
                artist = excluded.artist,
                album = excluded.album,
                category_id = excluded.category_id,
                file_path = excluded.file_path,
                original_filename = excluded.original_filename,
                file_size_bytes = excluded.file_size_bytes,
                format = excluded.format,
                duration_ms = excluded.duration_ms,
                cue_in_ms = excluded.cue_in_ms,
                cue_out_ms = excluded.cue_out_ms,
                intro_ms = excluded.intro_ms,
                outro_ms = excluded.outro_ms,
                track_gain_db = excluded.track_gain_db,
                checksum_sha256 = excluded.checksum_sha256,
                is_missing = excluded.is_missing,
                rtms_media_id = excluded.rtms_media_id,
                client_name = excluded.client_name,
                product_name = excluded.product_name,
                description = excluded.description,
                keywords = excluded.keywords,
                release_year = excluded.release_year,
                stop_date_utc = excluded.stop_date_utc,
                fade_in_ms = excluded.fade_in_ms,
                fade_out_ms = excluded.fade_out_ms,
                asset_type = excluded.asset_type,
                start_date_utc = excluded.start_date_utc,
                eom_ms = excluded.eom_ms,
                hourly_restrictions_json = excluded.hourly_restrictions_json,
                station_associations_json = excluded.station_associations_json,
                distribution_status = excluded.distribution_status,
                custom_fields_json = excluded.custom_fields_json,
                updated_at = excluded.updated_at;
        ";
        cmd.Parameters.AddWithValue("$id", effectiveId);
        cmd.Parameters.AddWithValue("$num", effectiveMediaNum);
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
        cmd.Parameters.AddWithValue("$checksum", effectiveChecksum);
        cmd.Parameters.AddWithValue("$missing", item.IsMissing ? 1 : 0);
        cmd.Parameters.AddWithValue("$rtmsId", item.RtmsMediaId.HasValue ? item.RtmsMediaId.Value : DBNull.Value);
        cmd.Parameters.AddWithValue("$client", item.ClientName);
        cmd.Parameters.AddWithValue("$product", item.ProductName ?? string.Empty);
        cmd.Parameters.AddWithValue("$desc", item.Description ?? string.Empty);
        cmd.Parameters.AddWithValue("$keywords", item.Keywords ?? string.Empty);
        cmd.Parameters.AddWithValue("$year", item.Year.HasValue ? item.Year.Value : DBNull.Value);
        cmd.Parameters.AddWithValue("$stopDate", item.StopDateUtc.HasValue ? item.StopDateUtc.Value.ToUniversalTime().ToString("O") : DBNull.Value);
        cmd.Parameters.AddWithValue("$fadeIn", item.FadeInMs);
        cmd.Parameters.AddWithValue("$fadeOut", item.FadeOutMs);
        cmd.Parameters.AddWithValue("$assetType", (int)item.AssetType);
        cmd.Parameters.AddWithValue("$startDate", item.StartDateUtc.HasValue ? item.StartDateUtc.Value.ToUniversalTime().ToString("O") : DBNull.Value);
        cmd.Parameters.AddWithValue("$eomMs", Math.Max(0, item.EomMs));
        cmd.Parameters.AddWithValue("$hourly", item.HourlyRestrictionsJson ?? string.Empty);
        cmd.Parameters.AddWithValue("$stations", item.StationAssociationsJson ?? string.Empty);
        cmd.Parameters.AddWithValue("$distStatus", string.IsNullOrWhiteSpace(item.DistributionStatus) ? "Local Station Ready" : item.DistributionStatus);
        cmd.Parameters.AddWithValue("$customFields", item.CustomFieldsJson ?? string.Empty);
        cmd.Parameters.AddWithValue("$now", nowIso);
        await cmd.ExecuteNonQueryAsync(ct);

        await using var reloadCmd = conn.CreateCommand();
        reloadCmd.CommandText = $@"
            SELECT {MediaSelectColumnsSql}
            FROM media_files m
            LEFT JOIN media_categories c ON c.id = m.category_id
            WHERE m.id = $id
            LIMIT 1;";
        reloadCmd.Parameters.AddWithValue("$id", effectiveId);
        await using var reloadReader = await reloadCmd.ExecuteReaderAsync(ct);
        MediaItemDto saved = await reloadReader.ReadAsync(ct)
            ? ReadMediaItemFromReader(reloadReader)
            : item with { Id = effectiveId, MediaNumber = effectiveMediaNum, ChecksumSha256 = effectiveChecksum };

        return new MediaImportResultDto
        {
            Ok = true,
            StatusCode = 200,
            ReusedExisting = false,
            FilePath = item.FilePath,
            Message = $"Imported '{saved.Title}' ({saved.MediaNumber}).",
            Asset = saved
        };
    }

    private static async Task<string> GenerateNextSequentialMediaNumberLockedAsync(SqliteConnection conn, CancellationToken ct)
    {
        int nextNumber = 1;
        await using (var cmd = conn.CreateCommand())
        {
            cmd.CommandText = @"
                SELECT media_number
                FROM media_files
                WHERE UPPER(media_number) LIKE 'MED-%';";
            await using var r = await cmd.ExecuteReaderAsync(ct);
            while (await r.ReadAsync(ct))
            {
                string raw = r.GetString(0);
                if (raw.Length > 4 && int.TryParse(raw[4..], out int parsed) && parsed >= nextNumber && parsed < 900000)
                {
                    nextNumber = parsed + 1;
                }
            }
        }

        while (true)
        {
            string candidate = $"MED-{nextNumber:D5}";
            await using var checkCmd = conn.CreateCommand();
            checkCmd.CommandText = "SELECT COUNT(*) FROM media_files WHERE LOWER(media_number) = LOWER($num);";
            checkCmd.Parameters.AddWithValue("$num", candidate);
            if (Convert.ToInt32(await checkCmd.ExecuteScalarAsync(ct)) == 0)
                return candidate;
            nextNumber++;
        }
    }

    public const string VoiceTrackPlaceholderMediaId = "__VT_PLACEHOLDER__";

    public async Task<string> EnsureVoiceTrackPlaceholderMediaAsync(CancellationToken ct = default)
    {
        await _writeLock.WaitAsync(ct);
        try
        {
            await using var conn = OpenConnection();
            await using var cmd = conn.CreateCommand();
            string nowIso = DateTime.UtcNow.ToString("O");
            cmd.CommandText = @"
                INSERT OR IGNORE INTO media_files (
                    id, media_number, title, artist, album, category_id, file_path, original_filename,
                    file_size_bytes, format, duration_ms, cue_in_ms, cue_out_ms, intro_ms, outro_ms,
                    track_gain_db, checksum_sha256, is_missing, created_at, updated_at
                ) VALUES (
                    $id, 'VT-SLOT', 'Voice Track (Unrecorded)', 'Presenter Mic / VT', '', 10, '', '',
                    0, 'VT', 15000, 0, 0, 0, 0,
                    0, '', 0, $now, $now
                );";
            cmd.Parameters.AddWithValue("$id", VoiceTrackPlaceholderMediaId);
            cmd.Parameters.AddWithValue("$now", nowIso);
            await cmd.ExecuteNonQueryAsync(ct);
            return VoiceTrackPlaceholderMediaId;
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

        var sql = new StringBuilder($@"
            SELECT {MediaSelectColumnsSql}
            FROM media_files m
            LEFT JOIN media_categories c ON c.id = m.category_id
            WHERE m.id <> '{VoiceTrackPlaceholderMediaId}'
        ");

        if (categoryId.HasValue && categoryId.Value > 0)
        {
            sql.Append(" AND m.category_id = $catId");
            cmd.Parameters.AddWithValue("$catId", categoryId.Value);
        }

        if (!string.IsNullOrWhiteSpace(search))
        {
            sql.Append(" AND (m.title LIKE $q OR m.artist LIKE $q OR m.media_number LIKE $q OR m.client_name LIKE $q OR m.product_name LIKE $q OR m.album LIKE $q OR m.description LIKE $q OR m.keywords LIKE $q OR m.original_filename LIKE $q)");
            cmd.Parameters.AddWithValue("$q", $"%{search.Trim()}%");
        }

        sql.Append(" ORDER BY m.title COLLATE NOCASE ASC;");
        cmd.CommandText = sql.ToString();

        var list = new List<MediaItemDto>();
        await using var r = await cmd.ExecuteReaderAsync(ct);
        while (await r.ReadAsync(ct))
        {
            list.Add(ReadMediaItemFromReader(r));
        }
        return list;
    }


    private static MediaItemDto ReadMediaItemFromReader(SqliteDataReader r)
    {
        string filePath = r.GetString(7);
        bool isRotator = filePath.StartsWith("rotator://", StringComparison.OrdinalIgnoreCase);
        bool missingOnDisk = !isRotator && !File.Exists(filePath);
        DateTime.TryParse(r.IsDBNull(20) ? null : r.GetString(20), out var createdUtc);
        DateTime? stopDateUtc = !r.IsDBNull(27) && DateTime.TryParse(r.GetString(27), out var sd) ? sd.ToUniversalTime() : null;
        DateTime.TryParse(r.IsDBNull(30) ? null : r.GetString(30), out var updatedUtc);
        DateTime? startDateUtc = r.FieldCount > 35 && !r.IsDBNull(35) && DateTime.TryParse(r.GetString(35), out var stDt) ? stDt.ToUniversalTime() : null;

        return new MediaItemDto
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
            ClientName = r.GetString(19),
            PlayCount = r.FieldCount > 31 && !r.IsDBNull(31) ? r.GetInt32(31) : 0,
            LastPlayedUtc = r.FieldCount > 32 && !r.IsDBNull(32) && DateTime.TryParse(r.GetString(32), out var lpDt) ? lpDt.ToUniversalTime() : null,
            ChecksumSha256 = r.FieldCount > 33 && !r.IsDBNull(33) ? r.GetString(33) : string.Empty,
            AssetType = (MediaAssetType)(r.FieldCount > 34 && !r.IsDBNull(34) ? r.GetInt32(34) : 0),
            StartDateUtc = startDateUtc,
            EomMs = r.FieldCount > 36 && !r.IsDBNull(36) ? r.GetInt64(36) : 0,
            HourlyRestrictionsJson = r.FieldCount > 37 && !r.IsDBNull(37) ? r.GetString(37) : string.Empty,
            StationAssociationsJson = r.FieldCount > 38 && !r.IsDBNull(38) ? r.GetString(38) : string.Empty,
            DistributionStatus = r.FieldCount > 39 && !r.IsDBNull(39) ? r.GetString(39) : "Local Station Ready",
            CustomFieldsJson = r.FieldCount > 40 && !r.IsDBNull(40) ? r.GetString(40) : string.Empty,
            CreatedAtUtc = createdUtc == default ? DateTime.UtcNow : createdUtc,
            CategoryCode = r.IsDBNull(21) ? "MUS" : r.GetString(21),
            CategoryColorHex = r.IsDBNull(22) ? "#1E88E5" : r.GetString(22),
            ProductName = r.IsDBNull(23) ? string.Empty : r.GetString(23),
            Description = r.IsDBNull(24) ? string.Empty : r.GetString(24),
            Keywords = r.IsDBNull(25) ? string.Empty : r.GetString(25),
            Year = r.IsDBNull(26) ? null : r.GetInt32(26),
            StopDateUtc = stopDateUtc,
            FadeInMs = r.IsDBNull(28) ? 0 : r.GetInt32(28),
            FadeOutMs = r.IsDBNull(29) ? 1500 : r.GetInt32(29),
            UpdatedAtUtc = updatedUtc == default ? createdUtc : updatedUtc
        };
    }

    public async Task<MediaItemDto?> GetMediaByIdAsync(string mediaId, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(mediaId)) return null;
        await using var conn = OpenConnection();
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = $@"
            SELECT {MediaSelectColumnsSql}
            FROM media_files m
            LEFT JOIN media_categories c ON c.id = m.category_id
            WHERE m.id = $id
            LIMIT 1;
        ";
        cmd.Parameters.AddWithValue("$id", mediaId);
        await using var r = await cmd.ExecuteReaderAsync(ct);
        return await r.ReadAsync(ct) ? ReadMediaItemFromReader(r) : null;
    }

    /// <summary>
    /// Safely deletes a media record from the database without deleting the physical file unless deletePhysicalFile is explicitly true.
    /// </summary>
    public async Task<bool> DeleteMediaItemAsync(string mediaId, bool deletePhysicalFile = false, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(mediaId)) return false;

        string? filePath = null;
        await _writeLock.WaitAsync(ct);
        try
        {
            await using var conn = OpenConnection();
            await using var tx = conn.BeginTransaction();

            await using (var selCmd = conn.CreateCommand())
            {
                selCmd.Transaction = tx;
                selCmd.CommandText = "SELECT file_path FROM media_files WHERE id = $id LIMIT 1;";
                selCmd.Parameters.AddWithValue("$id", mediaId);
                var obj = await selCmd.ExecuteScalarAsync(ct);
                if (obj is not string p) return false;
                filePath = p;
            }

            await using var cmd = conn.CreateCommand();
            cmd.Transaction = tx;
            cmd.CommandText = "DELETE FROM media_files WHERE id = $id;";
            cmd.Parameters.AddWithValue("$id", mediaId);
            int affected = await cmd.ExecuteNonQueryAsync(ct);
            if (affected == 0) return false;

            await tx.CommitAsync(ct);
        }
        finally
        {
            _writeLock.Release();
        }

        if (deletePhysicalFile && !string.IsNullOrWhiteSpace(filePath) && File.Exists(filePath))
        {
            File.Delete(filePath);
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

    public async Task<List<ActivityLogDto>> GetActivityLogsAsync(int limit = 300, CancellationToken ct = default)
    {
        var list = new List<ActivityLogDto>();
        await using var conn = OpenConnection();
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = @"
            SELECT id, username, action, entity_type, details, created_at
            FROM activity_logs
            ORDER BY created_at DESC
            LIMIT $limit;
        ";
        cmd.Parameters.AddWithValue("$limit", Math.Clamp(limit, 1, 2000));
        await using var r = await cmd.ExecuteReaderAsync(ct);
        while (await r.ReadAsync(ct))
        {
            DateTime.TryParse(r.GetString(5), null, System.Globalization.DateTimeStyles.RoundtripKind, out var dt);
            list.Add(new ActivityLogDto
            {
                Id = r.GetString(0),
                Username = r.IsDBNull(1) ? "SYSTEM" : r.GetString(1),
                Action = r.IsDBNull(2) ? string.Empty : r.GetString(2),
                EntityType = r.IsDBNull(3) ? string.Empty : r.GetString(3),
                Title = r.IsDBNull(4) ? string.Empty : r.GetString(4),
                CreatedAtUtc = dt == default ? DateTime.UtcNow : dt
            });
        }
        return list;
    }




    private async Task<long> ReadRundownVersionCoreAsync(SqliteConnection conn, SqliteTransaction? tx, CancellationToken ct)
    {
        await using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = "SELECT value FROM system_settings WHERE key = 'RundownVersion' LIMIT 1;";
        var obj = await cmd.ExecuteScalarAsync(ct);
        if (obj != null && obj != DBNull.Value && long.TryParse(obj.ToString(), out long parsed) && parsed >= 1)
            return parsed;
        return 1L;
    }

    private async Task<long> AdvanceRundownVersionCoreAsync(
        SqliteConnection conn,
        SqliteTransaction tx,
        string updatedBy = "SYSTEM",
        CancellationToken ct = default)
    {
        long current = await ReadRundownVersionCoreAsync(conn, tx, ct);
        long next = Math.Max(current, LastCommittedRundownVersion) + 1;
        await using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = @"
            INSERT INTO system_settings (key, value, category, description, updated_by, updated_at)
            VALUES ('RundownVersion', $v, 'Rundown', 'Monotonic authoritative rundown version', $by, $now)
            ON CONFLICT(key) DO UPDATE SET
                value = excluded.value,
                updated_by = excluded.updated_by,
                updated_at = excluded.updated_at;
        ";
        cmd.Parameters.AddWithValue("$v", next.ToString(System.Globalization.CultureInfo.InvariantCulture));
        cmd.Parameters.AddWithValue("$by", string.IsNullOrWhiteSpace(updatedBy) ? "SYSTEM" : updatedBy);
        cmd.Parameters.AddWithValue("$now", DateTime.UtcNow.ToString("O"));
        await cmd.ExecuteNonQueryAsync(ct);
        return next;
    }

    public async Task<long> GetRundownVersionAsync(CancellationToken ct = default)
    {
        await using var conn = OpenConnection();
        long persisted = await ReadRundownVersionCoreAsync(conn, null, ct);
        long effective = Math.Max(persisted, LastCommittedRundownVersion);
        LastCommittedRundownVersion = effective;
        return effective;
    }

    public async Task SaveLastStoppedNowPlayingAsync(QueueItemDto? item, string updatedBy = "SYSTEM", CancellationToken ct = default)
    {
        string json = item == null ? string.Empty : JsonSerializer.Serialize(item);
        await _writeLock.WaitAsync(ct);
        try
        {
            await using var conn = OpenConnection();
            await using var tx = conn.BeginTransaction();
            await using var cmd = conn.CreateCommand();
            cmd.Transaction = tx;
            cmd.CommandText = @"
                INSERT INTO system_settings (key, value, category, description, updated_by, updated_at)
                VALUES ('LastStoppedNowPlayingJson', $v, 'Rundown', 'Last stopped on-air item for restart-safe reload', $by, $now)
                ON CONFLICT(key) DO UPDATE SET
                    value = excluded.value,
                    updated_by = excluded.updated_by,
                    updated_at = excluded.updated_at;
            ";
            cmd.Parameters.AddWithValue("$v", json);
            cmd.Parameters.AddWithValue("$by", string.IsNullOrWhiteSpace(updatedBy) ? "SYSTEM" : updatedBy);
            cmd.Parameters.AddWithValue("$now", DateTime.UtcNow.ToString("O"));
            await cmd.ExecuteNonQueryAsync(ct);
            await tx.CommitAsync(ct);
        }
        finally
        {
            _writeLock.Release();
        }
    }

    public async Task<QueueItemDto?> GetLastStoppedNowPlayingAsync(CancellationToken ct = default)
    {
        string? json = await GetSettingAsync("LastStoppedNowPlayingJson", ct);
        if (string.IsNullOrWhiteSpace(json))
            return null;
        try
        {
            return JsonSerializer.Deserialize<QueueItemDto>(json);
        }
        catch
        {
            return null;
        }
    }

    public async Task SaveQueueAsync(IEnumerable<QueueItemDto> queueItems, CancellationToken ct = default)
    {
        await SaveQueueWithVersionAsync(queueItems, ct: ct);
    }

    public async Task<long> SaveQueueWithVersionAsync(
        IEnumerable<QueueItemDto> queueItems,
        IReadOnlyList<DeletedPlaylistItemDto>? archiveDeletedItems = null,
        IReadOnlyList<string>? markRestoredDeletedIds = null,
        (string Action, string Details, string EntityType, string EntityId, string OperatedBy)? auditLog = null,
        string updatedBy = "SYSTEM",
        CancellationToken ct = default)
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
                        custom_start_ms, custom_end_ms, crossfade_ms, added_by, created_at,
                        eom_ms, fade_in_ms, fade_out_ms, is_voice_track, has_saved_voice_track,
                        voice_track_session_id, voice_track_distribution_status, linked_prev_media_id,
                        linked_next_media_id, has_accepted_segue_edit, has_accepted_media_edit, is_copy,
                        lock_kind, item_origin
                    ) VALUES (
                        $id, $pos, $mediaId, $evId, $schId, $rtmsId,
                        $client, $contract, $schedTime, $source, $status,
                        $startMs, $endMs, $cfMs, $addedBy, $now,
                        $eomMs, $fadeInMs, $fadeOutMs, $isVt, $hasSavedVt,
                        $vtSessionId, $vtDist, $prevMedId,
                        $nextMedId, $accSeg, $accMed, $isCopy,
                        $lockKind, $itemOrigin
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
                cmd.Parameters.AddWithValue("$eomMs", q.EomMs);
                cmd.Parameters.AddWithValue("$fadeInMs", q.FadeInMs);
                cmd.Parameters.AddWithValue("$fadeOutMs", q.FadeOutMs);
                cmd.Parameters.AddWithValue("$isVt", q.IsVoiceTrack ? 1 : 0);
                cmd.Parameters.AddWithValue("$hasSavedVt", q.HasSavedVoiceTrack ? 1 : 0);
                cmd.Parameters.AddWithValue("$vtSessionId", (object?)q.VoiceTrackSessionId ?? DBNull.Value);
                cmd.Parameters.AddWithValue("$vtDist", (object?)q.VoiceTrackDistributionStatus ?? DBNull.Value);
                cmd.Parameters.AddWithValue("$prevMedId", (object?)q.LinkedPrevMediaId ?? DBNull.Value);
                cmd.Parameters.AddWithValue("$nextMedId", (object?)q.LinkedNextMediaId ?? DBNull.Value);
                cmd.Parameters.AddWithValue("$accSeg", q.HasAcceptedSegueEdit ? 1 : 0);
                cmd.Parameters.AddWithValue("$accMed", q.HasAcceptedMediaEdit ? 1 : 0);
                cmd.Parameters.AddWithValue("$isCopy", q.IsCopy ? 1 : 0);
                cmd.Parameters.AddWithValue("$lockKind", (int)q.EffectiveLockKind);
                cmd.Parameters.AddWithValue("$itemOrigin", q.EffectiveOrigin);
                await cmd.ExecuteNonQueryAsync(ct);
            }

            if (archiveDeletedItems != null)
            {
                foreach (var archived in archiveDeletedItems)
                {
                    await InsertDeletedPlaylistItemCoreAsync(conn, tx, archived, ct);
                }
            }

            if (markRestoredDeletedIds != null)
            {
                foreach (var restoredId in markRestoredDeletedIds)
                {
                    await using var restCmd = conn.CreateCommand();
                    restCmd.Transaction = tx;
                    restCmd.CommandText = "UPDATE deleted_playlist_items SET is_restored = 1 WHERE id = $id;";
                    restCmd.Parameters.AddWithValue("$id", restoredId);
                    await restCmd.ExecuteNonQueryAsync(ct);
                }
            }

            if (auditLog.HasValue)
            {
                await InsertActivityLogCoreAsync(
                    conn, tx,
                    auditLog.Value.OperatedBy, "Operator",
                    auditLog.Value.Action, auditLog.Value.Details,
                    auditLog.Value.EntityType, auditLog.Value.EntityId, ct);
            }

            long committedVersion = await AdvanceRundownVersionCoreAsync(conn, tx, auditLog?.OperatedBy ?? updatedBy, ct);
            await tx.CommitAsync(ct);
            LastCommittedRundownVersion = committedVersion;
            return committedVersion;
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
                   q.client_name, q.contract_number, q.scheduled_time, q.queue_status, q.added_by,
                   m.play_count, m.last_played_utc,
                   COALESCE(q.eom_ms, m.eom_ms, 0), COALESCE(q.fade_in_ms, m.fade_in_ms, 0), COALESCE(q.fade_out_ms, m.fade_out_ms, 1500),
                   m.is_missing, q.is_voice_track, q.has_saved_voice_track, q.voice_track_session_id,
                   q.voice_track_distribution_status, q.linked_prev_media_id, q.linked_next_media_id,
                   q.has_accepted_segue_edit, q.has_accepted_media_edit, q.is_copy,
                   q.lock_kind, q.item_origin
            FROM playback_queue q
            INNER JOIN media_files m ON m.id = q.media_id
            LEFT JOIN media_categories c ON c.id = m.category_id
            ORDER BY q.position ASC;
        ";

        var list = new List<QueueItemDto>();
        await using var r = await cmd.ExecuteReaderAsync(ct);
        while (await r.ReadAsync(ct))
        {
            string filePath = r.GetString(7);
            string mediaId = r.GetString(2);
            bool isRotator = filePath.StartsWith("rotator://", StringComparison.OrdinalIgnoreCase);
            bool isVtPlaceholder = string.Equals(mediaId, VoiceTrackPlaceholderMediaId, StringComparison.OrdinalIgnoreCase);
            bool isMissing = r.GetInt32(27) == 1 || (!isRotator && !isVtPlaceholder && !File.Exists(filePath));

            list.Add(new QueueItemDto
            {
                Id = r.GetString(0),
                Position = r.GetInt32(1),
                MediaId = r.GetString(2),
                MediaNumber = r.GetString(3),
                Title = r.GetString(4),
                Artist = r.GetString(5),
                CategoryName = r.IsDBNull(6) ? "Music" : r.GetString(6),
                FilePath = filePath,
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
                AddedBy = r.GetString(21),
                PlayCount = !r.IsDBNull(22) ? r.GetInt32(22) : 0,
                LastPlayedUtc = !r.IsDBNull(23) && DateTime.TryParse(r.GetString(23), out var qLp) ? qLp.ToUniversalTime() : null,
                EomMs = !r.IsDBNull(24) ? r.GetInt64(24) : 0,
                FadeInMs = !r.IsDBNull(25) ? r.GetInt32(25) : 0,
                FadeOutMs = !r.IsDBNull(26) ? r.GetInt32(26) : 1500,
                IsMissing = isMissing,
                IsVoiceTrack = !r.IsDBNull(28) && r.GetInt32(28) == 1,
                HasSavedVoiceTrack = !r.IsDBNull(29) && r.GetInt32(29) == 1,
                VoiceTrackSessionId = r.IsDBNull(30) ? null : r.GetString(30),
                VoiceTrackDistributionStatus = r.IsDBNull(31) ? null : r.GetString(31),
                LinkedPrevMediaId = r.IsDBNull(32) ? null : r.GetString(32),
                LinkedNextMediaId = r.IsDBNull(33) ? null : r.GetString(33),
                HasAcceptedSegueEdit = !r.IsDBNull(34) && r.GetInt32(34) == 1,
                HasAcceptedMediaEdit = !r.IsDBNull(35) && r.GetInt32(35) == 1,
                IsCopy = !r.IsDBNull(36) && r.GetInt32(36) == 1,
                LockKind = !r.IsDBNull(37) ? (QueueLockKind)r.GetInt32(37) : QueueLockKind.None,
                ItemOrigin = !r.IsDBNull(38) ? r.GetString(38) : string.Empty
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
            string startedUtcIso = (log.StartedAtUtc.Kind == DateTimeKind.Utc
                ? log.StartedAtUtc
                : log.StartedAtUtc.ToUniversalTime()).ToString("O");
            string? endedUtcIso = log.EndedAtUtc.HasValue
                ? (log.EndedAtUtc.Value.Kind == DateTimeKind.Utc
                    ? log.EndedAtUtc.Value
                    : log.EndedAtUtc.Value.ToUniversalTime()).ToString("O")
                : null;

            // Check prior status for this playback log ID so play_count increments at most ONCE per playback event
            bool wasAlreadyCounted = false;
            await using (var prevCmd = conn.CreateCommand())
            {
                prevCmd.Transaction = tx;
                prevCmd.CommandText = "SELECT completion_status FROM playback_logs WHERE id = $id LIMIT 1;";
                prevCmd.Parameters.AddWithValue("$id", log.Id);
                var prevObj = await prevCmd.ExecuteScalarAsync(ct);
                if (prevObj != null && prevObj != DBNull.Value)
                {
                    var prevStatus = (PlaybackRecordStatus)Convert.ToInt32(prevObj);
                    wasAlreadyCounted = prevStatus is PlaybackRecordStatus.Completed or PlaybackRecordStatus.PartiallyPlayed;
                }
            }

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
                        synced_to_rtms = MAX(playback_logs.synced_to_rtms, excluded.synced_to_rtms);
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
                cmd.Parameters.AddWithValue("$startUtc", startedUtcIso);
                cmd.Parameters.AddWithValue("$endUtc", (object?)endedUtcIso ?? DBNull.Value);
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

            // Increment play_count at most ONCE per playback log ID transitioning into Completed or PartiallyPlayed
            bool isNowCounted = log.CompletionStatus is PlaybackRecordStatus.Completed or PlaybackRecordStatus.PartiallyPlayed;
            if (!wasAlreadyCounted && isNowCounted && !string.IsNullOrWhiteSpace(log.MediaId))
            {
                await using var pcCmd = conn.CreateCommand();
                pcCmd.Transaction = tx;
                pcCmd.CommandText = @"
                    UPDATE media_files
                    SET play_count = play_count + 1,
                        last_played_utc = CASE
                            WHEN last_played_utc IS NULL OR last_played_utc < $lp THEN $lp
                            ELSE last_played_utc
                        END
                    WHERE id = $mid;
                ";
                pcCmd.Parameters.AddWithValue("$lp", startedUtcIso);
                pcCmd.Parameters.AddWithValue("$mid", log.MediaId);
                await pcCmd.ExecuteNonQueryAsync(ct);
            }

            // If this is a finalized commercial or RTMS-linked event, atomically write to persistent sync_queue
            bool isFinalized = log.CompletionStatus is PlaybackRecordStatus.Completed
                or PlaybackRecordStatus.PartiallyPlayed
                or PlaybackRecordStatus.Interrupted
                or PlaybackRecordStatus.Failed
                or PlaybackRecordStatus.Missed;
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

            long committedVersion = await AdvanceRundownVersionCoreAsync(conn, tx, "PLAYBACK_LOG", ct);
            await tx.CommitAsync(ct);
            LastCommittedRundownVersion = committedVersion;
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
            logs.Add(ReadPlaybackLogFromReader(r));
        }
        return logs;
    }

    private static PlaybackLogDto ReadPlaybackLogFromReader(SqliteDataReader r) => new()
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
    };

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

    public async Task ReplaceScheduleExceptionsAsync(string scheduleId, IReadOnlyList<ScheduleExceptionDto> exceptions, CancellationToken ct = default)
    {
        await _writeLock.WaitAsync(ct);
        try
        {
            await using var conn = OpenConnection();
            await using var tx = (SqliteTransaction)await conn.BeginTransactionAsync(ct);

            await using (var delCmd = conn.CreateCommand())
            {
                delCmd.Transaction = tx;
                delCmd.CommandText = "DELETE FROM schedule_exceptions WHERE schedule_id = $sid;";
                delCmd.Parameters.AddWithValue("$sid", scheduleId);
                await delCmd.ExecuteNonQueryAsync(ct);
            }

            string nowIso = DateTime.UtcNow.ToString("O");
            foreach (var ex in exceptions)
            {
                await using var insCmd = conn.CreateCommand();
                insCmd.Transaction = tx;
                insCmd.CommandText = @"
                    INSERT INTO schedule_exceptions (
                        id, schedule_id, exception_date, exception_type, original_time, new_time,
                        hour_points_override_json, reason, updated_at_utc
                    ) VALUES (
                        $id, $sid, $date, $type, $orig, $new, $override, $reason, $now
                    );
                ";
                insCmd.Parameters.AddWithValue("$id", string.IsNullOrWhiteSpace(ex.Id) ? Guid.NewGuid().ToString("N") : ex.Id);
                insCmd.Parameters.AddWithValue("$sid", scheduleId);
                insCmd.Parameters.AddWithValue("$date", ex.ExceptionDate);
                insCmd.Parameters.AddWithValue("$type", ex.ExceptionType);
                insCmd.Parameters.AddWithValue("$orig", (object?)ex.OriginalTime ?? DBNull.Value);
                insCmd.Parameters.AddWithValue("$new", (object?)ex.NewTime ?? DBNull.Value);
                insCmd.Parameters.AddWithValue("$override", ex.HourPointsOverride != null ? JsonSerializer.Serialize(ex.HourPointsOverride) : DBNull.Value);
                insCmd.Parameters.AddWithValue("$reason", (object?)ex.Reason ?? DBNull.Value);
                insCmd.Parameters.AddWithValue("$now", nowIso);
                await insCmd.ExecuteNonQueryAsync(ct);
            }

            await tx.CommitAsync(ct);
        }
        finally
        {
            _writeLock.Release();
        }
    }

    public async Task<List<ScheduleExceptionDto>> GetScheduleExceptionsForDateAsync(string dateYyyyMmDd, CancellationToken ct = default)
    {
        var list = new List<ScheduleExceptionDto>();
        await using var conn = OpenConnection();
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = @"
            SELECT id, schedule_id, exception_date, exception_type, original_time, new_time, hour_points_override_json, reason
            FROM schedule_exceptions
            WHERE exception_date = $date
            ORDER BY updated_at_utc ASC;
        ";
        cmd.Parameters.AddWithValue("$date", dateYyyyMmDd);
        await using var r = await cmd.ExecuteReaderAsync(ct);
        while (await r.ReadAsync(ct))
        {
            List<string>? overrideHours = null;
            if (!r.IsDBNull(6))
            {
                try { overrideHours = JsonSerializer.Deserialize<List<string>>(r.GetString(6)); } catch { }
            }
            list.Add(new ScheduleExceptionDto
            {
                Id = r.GetString(0),
                ScheduleId = r.GetString(1),
                ExceptionDate = r.GetString(2),
                ExceptionType = r.GetString(3),
                OriginalTime = r.IsDBNull(4) ? null : r.GetString(4),
                NewTime = r.IsDBNull(5) ? null : r.GetString(5),
                HourPointsOverride = overrideHours,
                Reason = r.IsDBNull(7) ? null : r.GetString(7)
            });
        }
        return list;
    }


    public async Task<ScheduleCancellationResult> CancelObsoleteScheduledEventsForDateAsync(
        string scheduleId,
        string dateYyyyMmDd,
        IReadOnlySet<string> validTimesHhMm,
        string reason = "Cancelled/shifted by schedule update or exception",
        CancellationToken ct = default)
    {
        var cancelledEventIds = new List<string>();
        var removedQueueIds = new List<string>();

        await _writeLock.WaitAsync(ct);
        try
        {
            await using var conn = OpenConnection();
            await using var tx = conn.BeginTransaction();

            await using var selCmd = conn.CreateCommand();
            selCmd.Transaction = tx;
            selCmd.CommandText = @"
                SELECT id, scheduled_time, event_name, execution_status FROM schedule_events
                WHERE schedule_id = $sid
                  AND scheduled_date = $date
                  AND execution_status IN ($scheduledStatus, $queuedStatus);
            ";
            selCmd.Parameters.AddWithValue("$sid", scheduleId);
            selCmd.Parameters.AddWithValue("$date", dateYyyyMmDd);
            selCmd.Parameters.AddWithValue("$scheduledStatus", (int)PlaybackRecordStatus.Scheduled);
            selCmd.Parameters.AddWithValue("$queuedStatus", (int)PlaybackRecordStatus.Queued);

            var candidates = new List<(string Id, string Time, string Name)>();
            await using (var r = await selCmd.ExecuteReaderAsync(ct))
            {
                while (await r.ReadAsync(ct))
                {
                    string id = r.GetString(0);
                    string time = r.GetString(1);
                    string name = r.GetString(2);
                    if (!validTimesHhMm.Contains(StationClock.NormalizeTimeHhMm(time)))
                        candidates.Add((id, time, name));
                }
            }

            string nowIso = DateTime.UtcNow.ToString("O");
            foreach (var c in candidates)
            {
                await using var updCmd = conn.CreateCommand();
                updCmd.Transaction = tx;
                updCmd.CommandText = @"
                    UPDATE schedule_events
                    SET execution_status = $skippedStatus,
                        executed_at_utc = $now,
                        notes = $reason
                    WHERE id = $id
                      AND execution_status IN ($scheduledStatus, $queuedStatus);
                ";
                updCmd.Parameters.AddWithValue("$id", c.Id);
                updCmd.Parameters.AddWithValue("$skippedStatus", (int)PlaybackRecordStatus.Skipped);
                updCmd.Parameters.AddWithValue("$now", nowIso);
                updCmd.Parameters.AddWithValue("$reason", reason);
                updCmd.Parameters.AddWithValue("$scheduledStatus", (int)PlaybackRecordStatus.Scheduled);
                updCmd.Parameters.AddWithValue("$queuedStatus", (int)PlaybackRecordStatus.Queued);
                int updatedRows = await updCmd.ExecuteNonQueryAsync(ct);
                if (updatedRows <= 0)
                    continue;

                cancelledEventIds.Add(c.Id);

                var qRemoved = await DeleteQueueEntriesForScheduleEventCoreAsync(conn, tx, c.Id, ct);
                removedQueueIds.AddRange(qRemoved);

                await InsertActivityLogCoreAsync(
                    conn, tx, "SYSTEM", "Scheduler", "SCHEDULE_EVENT_CANCELLED",
                    $"Cancelled unaired event '{c.Name}' ({c.Time} on {dateYyyyMmDd}): {reason}" +
                    (qRemoved.Count > 0 ? $" [Removed {qRemoved.Count} queued entry]" : string.Empty),
                    "ScheduleEvent", c.Id, ct);
            }

            if (removedQueueIds.Count > 0)
            {
                await RenumberQueuePositionsCoreAsync(conn, tx, ct);
            }

            if (cancelledEventIds.Count > 0 || removedQueueIds.Count > 0)
            {
                long committedVersion = await AdvanceRundownVersionCoreAsync(conn, tx, "SCHEDULER", ct);
                await tx.CommitAsync(ct);
                LastCommittedRundownVersion = committedVersion;
            }
            else
            {
                await tx.CommitAsync(ct);
            }
            return new ScheduleCancellationResult(cancelledEventIds, removedQueueIds);
        }
        finally
        {
            _writeLock.Release();
        }
    }

    public async Task<RtmsReconciliationResult> ReconcileDeletedRtmsSchedulesAsync(
        IReadOnlySet<int> activeRtmsScheduleIds,
        string stationTodayDate,
        CancellationToken ct = default)
    {
        var cancelledScheduleIds = new List<string>();
        var cancelledEventIds = new List<string>();
        var removedQueueIds = new List<string>();

        await _writeLock.WaitAsync(ct);
        try
        {
            await using var conn = OpenConnection();
            await using var tx = conn.BeginTransaction();

            await using var selSchCmd = conn.CreateCommand();
            selSchCmd.Transaction = tx;
            selSchCmd.CommandText = @"
                SELECT id, rtms_schedule_id, name FROM schedules
                WHERE rtms_schedule_id IS NOT NULL
                  AND LOWER(status) != 'cancelled';
            ";

            var obsoleteSchedules = new List<(string Id, int RtmsId, string Name)>();
            await using (var r = await selSchCmd.ExecuteReaderAsync(ct))
            {
                while (await r.ReadAsync(ct))
                {
                    int rtmsId = r.GetInt32(1);
                    if (!activeRtmsScheduleIds.Contains(rtmsId))
                        obsoleteSchedules.Add((r.GetString(0), rtmsId, r.GetString(2)));
                }
            }

            string nowIso = DateTime.UtcNow.ToString("O");
            foreach (var sch in obsoleteSchedules)
            {
                await using (var cancelSchCmd = conn.CreateCommand())
                {
                    cancelSchCmd.Transaction = tx;
                    cancelSchCmd.CommandText = "UPDATE schedules SET status = 'cancelled', updated_at = $now WHERE id = $id;";
                    cancelSchCmd.Parameters.AddWithValue("$id", sch.Id);
                    cancelSchCmd.Parameters.AddWithValue("$now", nowIso);
                    await cancelSchCmd.ExecuteNonQueryAsync(ct);
                }
                cancelledScheduleIds.Add(sch.Id);

                await using (var selEvCmd = conn.CreateCommand())
                {
                    selEvCmd.Transaction = tx;
                    selEvCmd.CommandText = @"
                        SELECT id FROM schedule_events
                        WHERE schedule_id = $sid
                          AND scheduled_date >= $today
                          AND execution_status IN ($scheduledStatus, $queuedStatus);
                    ";
                    selEvCmd.Parameters.AddWithValue("$sid", sch.Id);
                    selEvCmd.Parameters.AddWithValue("$today", stationTodayDate);
                    selEvCmd.Parameters.AddWithValue("$scheduledStatus", (int)PlaybackRecordStatus.Scheduled);
                    selEvCmd.Parameters.AddWithValue("$queuedStatus", (int)PlaybackRecordStatus.Queued);

                    await using var er = await selEvCmd.ExecuteReaderAsync(ct);
                    while (await er.ReadAsync(ct))
                    {
                        cancelledEventIds.Add(er.GetString(0));
                    }
                }

                await using (var cancelEvCmd = conn.CreateCommand())
                {
                    cancelEvCmd.Transaction = tx;
                    cancelEvCmd.CommandText = @"
                        UPDATE schedule_events
                        SET execution_status = $skippedStatus,
                            executed_at_utc = $now,
                            notes = 'Cancelled: RTMS schedule deleted upstream'
                        WHERE schedule_id = $sid
                          AND scheduled_date >= $today
                          AND execution_status IN ($scheduledStatus, $queuedStatus);
                    ";
                    cancelEvCmd.Parameters.AddWithValue("$sid", sch.Id);
                    cancelEvCmd.Parameters.AddWithValue("$today", stationTodayDate);
                    cancelEvCmd.Parameters.AddWithValue("$skippedStatus", (int)PlaybackRecordStatus.Skipped);
                    cancelEvCmd.Parameters.AddWithValue("$now", nowIso);
                    cancelEvCmd.Parameters.AddWithValue("$scheduledStatus", (int)PlaybackRecordStatus.Scheduled);
                    cancelEvCmd.Parameters.AddWithValue("$queuedStatus", (int)PlaybackRecordStatus.Queued);
                    await cancelEvCmd.ExecuteNonQueryAsync(ct);
                }

                var qRemoved = await DeleteQueueEntriesForScheduleCoreAsync(conn, tx, sch.Id, sch.RtmsId, ct);
                removedQueueIds.AddRange(qRemoved);

                await InsertActivityLogCoreAsync(
                    conn, tx, "RTMS_SYNC", "RTMS", "RTMS_SCHEDULE_CANCELLED",
                    $"Marked deleted RTMS schedule '{sch.Name}' (RTMS #{sch.RtmsId}) cancelled; preserved logs and cleared {qRemoved.Count} queued entry(s).",
                    "Schedule", sch.Id, ct);
            }

            if (removedQueueIds.Count > 0)
            {
                await RenumberQueuePositionsCoreAsync(conn, tx, ct);
            }

            if (cancelledScheduleIds.Count > 0 || cancelledEventIds.Count > 0 || removedQueueIds.Count > 0)
            {
                long committedVersion = await AdvanceRundownVersionCoreAsync(conn, tx, "RTMS_SYNC", ct);
                await tx.CommitAsync(ct);
                LastCommittedRundownVersion = committedVersion;
            }
            else
            {
                await tx.CommitAsync(ct);
            }
            return new RtmsReconciliationResult(cancelledScheduleIds, cancelledEventIds, removedQueueIds);
        }
        finally
        {
            _writeLock.Release();
        }
    }

    private static async Task<List<string>> DeleteQueueEntriesForScheduleEventCoreAsync(SqliteConnection conn, SqliteTransaction tx, string eventId, CancellationToken ct)
    {
        var removed = new List<string>();
        await using (var sel = conn.CreateCommand())
        {
            sel.Transaction = tx;
            sel.CommandText = "SELECT id FROM playback_queue WHERE schedule_event_id = $evId;";
            sel.Parameters.AddWithValue("$evId", eventId);
            await using var r = await sel.ExecuteReaderAsync(ct);
            while (await r.ReadAsync(ct))
                removed.Add(r.GetString(0));
        }

        if (removed.Count > 0)
        {
            await using var del = conn.CreateCommand();
            del.Transaction = tx;
            del.CommandText = "DELETE FROM playback_queue WHERE schedule_event_id = $evId;";
            del.Parameters.AddWithValue("$evId", eventId);
            await del.ExecuteNonQueryAsync(ct);
        }

        return removed;
    }

    private static async Task<List<string>> DeleteQueueEntriesForScheduleCoreAsync(SqliteConnection conn, SqliteTransaction tx, string scheduleId, int? rtmsScheduleId, CancellationToken ct)
    {
        var removed = new List<string>();
        await using (var sel = conn.CreateCommand())
        {
            sel.Transaction = tx;
            sel.CommandText = @"
                SELECT id FROM playback_queue
                WHERE schedule_id = $sid
                   OR ($rtmsId IS NOT NULL AND rtms_schedule_id = $rtmsId);
            ";
            sel.Parameters.AddWithValue("$sid", scheduleId);
            sel.Parameters.AddWithValue("$rtmsId", rtmsScheduleId.HasValue ? rtmsScheduleId.Value : DBNull.Value);
            await using var r = await sel.ExecuteReaderAsync(ct);
            while (await r.ReadAsync(ct))
                removed.Add(r.GetString(0));
        }

        if (removed.Count > 0)
        {
            await using var del = conn.CreateCommand();
            del.Transaction = tx;
            del.CommandText = @"
                DELETE FROM playback_queue
                WHERE schedule_id = $sid
                   OR ($rtmsId IS NOT NULL AND rtms_schedule_id = $rtmsId);
            ";
            del.Parameters.AddWithValue("$sid", scheduleId);
            del.Parameters.AddWithValue("$rtmsId", rtmsScheduleId.HasValue ? rtmsScheduleId.Value : DBNull.Value);
            await del.ExecuteNonQueryAsync(ct);
        }

        return removed;
    }

    private static async Task RenumberQueuePositionsCoreAsync(SqliteConnection conn, SqliteTransaction tx, CancellationToken ct)
    {
        var orderedIds = new List<string>();
        await using (var sel = conn.CreateCommand())
        {
            sel.Transaction = tx;
            sel.CommandText = "SELECT id FROM playback_queue ORDER BY position ASC;";
            await using var r = await sel.ExecuteReaderAsync(ct);
            while (await r.ReadAsync(ct))
                orderedIds.Add(r.GetString(0));
        }

        int pos = 1;
        foreach (var qid in orderedIds)
        {
            await using var upd = conn.CreateCommand();
            upd.Transaction = tx;
            upd.CommandText = "UPDATE playback_queue SET position = $pos WHERE id = $id;";
            upd.Parameters.AddWithValue("$pos", pos++);
            upd.Parameters.AddWithValue("$id", qid);
            await upd.ExecuteNonQueryAsync(ct);
        }
    }

    private static async Task InsertActivityLogCoreAsync(
        SqliteConnection conn,
        SqliteTransaction tx,
        string username,
        string role,
        string action,
        string details,
        string entityType,
        string entityId,
        CancellationToken ct)
    {
        await using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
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

    public async Task UpsertScheduleAsync(ScheduleDto schedule, CancellationToken ct = default)
    {
        await _writeLock.WaitAsync(ct);
        try
        {
            await using var conn = OpenConnection();
            await using var tx = conn.BeginTransaction();
            await using var cmd = conn.CreateCommand();
            cmd.Transaction = tx;
            string nowIso = DateTime.UtcNow.ToString("O");
            cmd.CommandText = @"
                INSERT INTO schedules (
                    id, rtms_schedule_id, name, schedule_type, client_name, product_name, contract_number,
                    media_id, playlist_id, start_date, end_date, days_of_week_json, weeks_of_month_json, hour_points_json,
                    competitor_group, client_category_id, client_category_name, exclusive_priority_one,
                    priority, grace_period_sec, interrupt_policy, status, created_at, updated_at
                ) VALUES (
                    $id, $rtmsId, $name, $type, $client, $prod, $contract,
                    $mid, $pid, $start, $end, $days, $weeks, $hours,
                    $compGroup, $catId, $catName, $exclP1,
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
                    weeks_of_month_json = excluded.weeks_of_month_json,
                    hour_points_json = excluded.hour_points_json,
                    competitor_group = excluded.competitor_group,
                    client_category_id = excluded.client_category_id,
                    client_category_name = excluded.client_category_name,
                    exclusive_priority_one = excluded.exclusive_priority_one,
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
            cmd.Parameters.AddWithValue("$weeks", JsonSerializer.Serialize(schedule.WeeksOfMonth));
            cmd.Parameters.AddWithValue("$hours", JsonSerializer.Serialize(schedule.HourPoints));
            cmd.Parameters.AddWithValue("$compGroup", string.IsNullOrWhiteSpace(schedule.CompetitorGroup) ? DBNull.Value : schedule.CompetitorGroup.Trim());
            cmd.Parameters.AddWithValue("$catId", schedule.ClientCategoryId.HasValue ? schedule.ClientCategoryId.Value : DBNull.Value);
            cmd.Parameters.AddWithValue("$catName", string.IsNullOrWhiteSpace(schedule.ClientCategoryName) ? DBNull.Value : schedule.ClientCategoryName.Trim());
            cmd.Parameters.AddWithValue("$exclP1", schedule.ExclusivePriorityOne ? 1 : 0);
            cmd.Parameters.AddWithValue("$prio", schedule.Priority);
            cmd.Parameters.AddWithValue("$grace", schedule.GracePeriodSec);
            cmd.Parameters.AddWithValue("$policy", (int)schedule.InterruptPolicy);
            cmd.Parameters.AddWithValue("$status", schedule.Status);
            cmd.Parameters.AddWithValue("$now", nowIso);
            await cmd.ExecuteNonQueryAsync(ct);

            long committedVersion = await AdvanceRundownVersionCoreAsync(conn, tx, "SCHEDULER", ct);
            await tx.CommitAsync(ct);
            LastCommittedRundownVersion = committedVersion;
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
                   priority, grace_period_sec, interrupt_policy, status,
                   weeks_of_month_json, competitor_group, client_category_id, client_category_name, exclusive_priority_one
            FROM schedules
            ORDER BY priority DESC, name ASC;
        ";

        var list = new List<ScheduleDto>();
        await using var r = await cmd.ExecuteReaderAsync(ct);
        while (await r.ReadAsync(ct))
        {
            var days = JsonSerializer.Deserialize<List<string>>(r.GetString(11)) ?? new List<string>();
            var hours = JsonSerializer.Deserialize<List<string>>(r.GetString(12)) ?? new List<string>();
            var weeks = r.IsDBNull(17) ? new List<string>() : ParseWeeksOfMonthJson(r.GetString(17));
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
                WeeksOfMonth = weeks,
                HourPoints = hours,
                Priority = r.GetInt32(13),
                GracePeriodSec = r.GetInt32(14),
                InterruptPolicy = (ScheduleInterruptPolicy)r.GetInt32(15),
                Status = r.GetString(16),
                CompetitorGroup = r.IsDBNull(18) ? null : r.GetString(18),
                ClientCategoryId = r.IsDBNull(19) ? null : r.GetInt32(19),
                ClientCategoryName = r.IsDBNull(20) ? null : r.GetString(20),
                ExclusivePriorityOne = !r.IsDBNull(21) && r.GetInt32(21) == 1
            });
        }
        return list;
    }

    private static List<string> ParseWeeksOfMonthJson(string json)
    {
        var result = new List<string>();
        if (string.IsNullOrWhiteSpace(json)) return result;
        try
        {
            using var doc = JsonDocument.Parse(json);
            if (doc.RootElement.ValueKind != JsonValueKind.Array) return result;
            foreach (var el in doc.RootElement.EnumerateArray())
            {
                if (el.ValueKind == JsonValueKind.String)
                {
                    string? s = el.GetString();
                    if (!string.IsNullOrWhiteSpace(s))
                        result.Add(StationClock.TryNormalizeWeekToken(s, out var canonical) ? canonical : s.Trim());
                }
                else if (el.ValueKind == JsonValueKind.Number && el.TryGetInt32(out int num))
                {
                    string numStr = num.ToString(System.Globalization.CultureInfo.InvariantCulture);
                    result.Add(StationClock.TryNormalizeWeekToken(numStr, out var canonical) ? canonical : numStr);
                }
            }
        }
        catch { }
        return result;
    }

    public async Task<bool> TryInsertOrGetScheduleEventAsync(ScheduleEventDto ev, CancellationToken ct = default)
    {
        await _writeLock.WaitAsync(ct);
        try
        {
            await using var conn = OpenConnection();
            await using var tx = conn.BeginTransaction();
            await using var cmd = conn.CreateCommand();
            cmd.Transaction = tx;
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
            if (rows > 0)
            {
                long committedVersion = await AdvanceRundownVersionCoreAsync(conn, tx, "SCHEDULER", ct);
                await tx.CommitAsync(ct);
                LastCommittedRundownVersion = committedVersion;
                return true;
            }

            // If this slot was previously Skipped by a schedule edit/pause with no playback log yet, re-activate cleanly
            await using var reopenCmd = conn.CreateCommand();
            reopenCmd.Transaction = tx;
            reopenCmd.CommandText = @"
                UPDATE schedule_events
                SET execution_status = $scheduledStatus,
                    event_name = $name,
                    event_type = $type,
                    scheduled_timestamp_utc = $tsUtc,
                    media_id = $mid,
                    playlist_id = $pid,
                    priority = $prio,
                    grace_period_sec = $grace,
                    interrupt_policy = $policy,
                    executed_at_utc = NULL,
                    notes = 'Re-enabled by schedule synchronization'
                WHERE schedule_id = $schId
                  AND scheduled_date = $date
                  AND scheduled_time = $time
                  AND execution_status = $skippedStatus
                  AND playback_log_id IS NULL;
            ";
            reopenCmd.Parameters.AddWithValue("$schId", ev.ScheduleId);
            reopenCmd.Parameters.AddWithValue("$date", ev.ScheduledDate);
            reopenCmd.Parameters.AddWithValue("$time", ev.ScheduledTime);
            reopenCmd.Parameters.AddWithValue("$scheduledStatus", (int)PlaybackRecordStatus.Scheduled);
            reopenCmd.Parameters.AddWithValue("$skippedStatus", (int)PlaybackRecordStatus.Skipped);
            reopenCmd.Parameters.AddWithValue("$name", ev.EventName);
            reopenCmd.Parameters.AddWithValue("$type", ev.EventType);
            reopenCmd.Parameters.AddWithValue("$tsUtc", ev.ScheduledTimestampUtc.ToString("O"));
            reopenCmd.Parameters.AddWithValue("$mid", (object?)ev.MediaId ?? DBNull.Value);
            reopenCmd.Parameters.AddWithValue("$pid", (object?)ev.PlaylistId ?? DBNull.Value);
            reopenCmd.Parameters.AddWithValue("$prio", ev.Priority);
            reopenCmd.Parameters.AddWithValue("$grace", ev.GracePeriodSec);
            reopenCmd.Parameters.AddWithValue("$policy", (int)ev.InterruptPolicy);
            int reopenedRows = await reopenCmd.ExecuteNonQueryAsync(ct);
            if (reopenedRows > 0)
            {
                long committedVersion = await AdvanceRundownVersionCoreAsync(conn, tx, "SCHEDULER", ct);
                await tx.CommitAsync(ct);
                LastCommittedRundownVersion = committedVersion;
            }
            else
            {
                await tx.CommitAsync(ct);
            }
            return false;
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
            await using var tx = conn.BeginTransaction();
            await using var cmd = conn.CreateCommand();
            cmd.Transaction = tx;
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
            int affected = await cmd.ExecuteNonQueryAsync(ct);
            if (affected > 0)
            {
                long committedVersion = await AdvanceRundownVersionCoreAsync(conn, tx, "SCHEDULER", ct);
                await tx.CommitAsync(ct);
                LastCommittedRundownVersion = committedVersion;
            }
            else
            {
                await tx.CommitAsync(ct);
            }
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
            ORDER BY scheduled_time ASC, priority ASC, id ASC;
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
                INSERT INTO cart_wall_items (
                    id, bank_number, slot_index, label, display_label_2, display_label_3, display_label_4,
                    color_hex, text_color_hex, font_size, shortcut_key, media_id,
                    playback_behavior, action_type, action_target, output_route, fade_out_ms, volume_db, updated_at
                )
                VALUES (
                    $id, $bank, $slot, $label, $l2, $l3, $l4,
                    $color, $tcolor, $fsize, $key, $mid,
                    $beh, $atype, $atarget, $route, $fade, $vol, $now
                )
                ON CONFLICT(bank_number, slot_index) DO UPDATE SET
                    id = excluded.id,
                    label = excluded.label,
                    display_label_2 = excluded.display_label_2,
                    display_label_3 = excluded.display_label_3,
                    display_label_4 = excluded.display_label_4,
                    color_hex = excluded.color_hex,
                    text_color_hex = excluded.text_color_hex,
                    font_size = excluded.font_size,
                    shortcut_key = excluded.shortcut_key,
                    media_id = excluded.media_id,
                    playback_behavior = excluded.playback_behavior,
                    action_type = excluded.action_type,
                    action_target = excluded.action_target,
                    output_route = excluded.output_route,
                    fade_out_ms = excluded.fade_out_ms,
                    volume_db = excluded.volume_db,
                    updated_at = excluded.updated_at;
            ";
            cmd.Parameters.AddWithValue("$id", cart.Id);
            cmd.Parameters.AddWithValue("$bank", cart.BankNumber);
            cmd.Parameters.AddWithValue("$slot", cart.SlotIndex);
            cmd.Parameters.AddWithValue("$label", cart.Label);
            cmd.Parameters.AddWithValue("$l2", cart.DisplayLabel2 ?? string.Empty);
            cmd.Parameters.AddWithValue("$l3", cart.DisplayLabel3 ?? string.Empty);
            cmd.Parameters.AddWithValue("$l4", cart.DisplayLabel4 ?? string.Empty);
            cmd.Parameters.AddWithValue("$color", cart.ColorHex);
            cmd.Parameters.AddWithValue("$tcolor", string.IsNullOrWhiteSpace(cart.TextColorHex) ? "#FFFFFF" : cart.TextColorHex);
            cmd.Parameters.AddWithValue("$fsize", cart.FontSize > 6 ? cart.FontSize : 12.0);
            cmd.Parameters.AddWithValue("$key", cart.ShortcutKey);
            cmd.Parameters.AddWithValue("$mid", (object?)cart.MediaId ?? DBNull.Value);
            cmd.Parameters.AddWithValue("$beh", (int)cart.PlaybackBehavior);
            cmd.Parameters.AddWithValue("$atype", (int)cart.ActionType);
            cmd.Parameters.AddWithValue("$atarget", cart.ActionTarget ?? string.Empty);
            cmd.Parameters.AddWithValue("$route", string.IsNullOrWhiteSpace(cart.OutputRoute) ? "Main Program" : cart.OutputRoute);
            cmd.Parameters.AddWithValue("$fade", Math.Max(0, cart.FadeOutMs));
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
                   c.media_id, m.title, m.file_path, m.duration_ms, c.playback_behavior, c.volume_db,
                   c.display_label_2, c.display_label_3, c.display_label_4, c.text_color_hex, c.font_size,
                   c.action_type, c.action_target, c.output_route, c.fade_out_ms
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
            string? mediaId = r.IsDBNull(6) ? null : r.GetString(6);
            string filePath = r.IsDBNull(8) ? "" : r.GetString(8);
            var actionType = (CartwallActionType)(r.IsDBNull(17) ? 0 : r.GetInt32(17));
            bool missing = actionType == CartwallActionType.PlayMediaAsset && !string.IsNullOrWhiteSpace(mediaId) && (string.IsNullOrWhiteSpace(filePath) || !File.Exists(filePath));
            list.Add(new CartWallItemDto
            {
                Id = r.GetString(0),
                BankNumber = r.GetInt32(1),
                SlotIndex = r.GetInt32(2),
                Label = r.GetString(3),
                ColorHex = r.GetString(4),
                ShortcutKey = r.GetString(5),
                MediaId = mediaId,
                MediaTitle = r.IsDBNull(7) ? "" : r.GetString(7),
                FilePath = filePath,
                DurationMs = r.IsDBNull(9) ? 0 : r.GetInt64(9),
                PlaybackBehavior = (CartPlaybackBehavior)r.GetInt32(10),
                VolumeDb = r.GetDouble(11),
                DisplayLabel2 = r.IsDBNull(12) ? "" : r.GetString(12),
                DisplayLabel3 = r.IsDBNull(13) ? "" : r.GetString(13),
                DisplayLabel4 = r.IsDBNull(14) ? "" : r.GetString(14),
                TextColorHex = r.IsDBNull(15) ? "#FFFFFF" : r.GetString(15),
                FontSize = r.IsDBNull(16) ? 12.0 : r.GetDouble(16),
                ActionType = actionType,
                ActionTarget = r.IsDBNull(18) ? "" : r.GetString(18),
                OutputRoute = r.IsDBNull(19) ? "Main Program" : r.GetString(19),
                FadeOutMs = r.IsDBNull(20) ? 250 : r.GetInt32(20),
                IsMissing = missing
            });
        }
        return list;
    }


    public async Task<List<CartwallPageDto>> GetCartwallPagesAsync(CancellationToken ct = default)
    {
        await using var conn = OpenConnection();
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT id, bank_number, name, description, sort_order, is_default, created_by, created_at, updated_at FROM cartwall_pages ORDER BY sort_order ASC, bank_number ASC;";
        var list = new List<CartwallPageDto>();
        await using var r = await cmd.ExecuteReaderAsync(ct);
        while (await r.ReadAsync(ct))
        {
            DateTime.TryParse(r.GetString(7), out var cAt);
            DateTime.TryParse(r.GetString(8), out var uAt);
            list.Add(new CartwallPageDto
            {
                Id = r.GetString(0),
                BankNumber = r.GetInt32(1),
                Name = r.GetString(2),
                Description = r.GetString(3),
                SortOrder = r.GetInt32(4),
                IsDefault = r.GetInt32(5) == 1,
                CreatedBy = r.GetString(6),
                CreatedAtUtc = cAt == default ? DateTime.UtcNow : cAt,
                UpdatedAtUtc = uAt == default ? DateTime.UtcNow : uAt
            });
        }
        return list;
    }


    public async Task<(bool Ok, string Message, CartwallPageDto? Page)> CreateCartwallPageAsync(string name, string description = "", string createdBy = "STUDIO_OP", UserRole role = UserRole.Administrator, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(name))
            return (false, "Page title cannot be empty.", null);

        await _writeLock.WaitAsync(ct);
        CartwallPageDto page;
        try
        {
            await using var conn = OpenConnection();
            int nextBank = 1;
            int nextOrder = 1;
            await using (var maxCmd = conn.CreateCommand())
            {
                maxCmd.CommandText = "SELECT COALESCE(MAX(bank_number), 0), COALESCE(MAX(sort_order), 0) FROM cartwall_pages;";
                await using var r = await maxCmd.ExecuteReaderAsync(ct);
                if (await r.ReadAsync(ct))
                {
                    nextBank = r.GetInt32(0) + 1;
                    nextOrder = r.GetInt32(1) + 1;
                }
            }

            string nowIso = DateTime.UtcNow.ToString("O");
            page = new CartwallPageDto
            {
                Id = $"CW-PAGE-{Guid.NewGuid().ToString("N")[..8].ToUpperInvariant()}",
                BankNumber = nextBank,
                Name = name.Trim(),
                Description = description.Trim(),
                SortOrder = nextOrder,
                IsDefault = false,
                CreatedBy = createdBy,
                CreatedAtUtc = DateTime.UtcNow,
                UpdatedAtUtc = DateTime.UtcNow
            };

            await using var tx = await conn.BeginTransactionAsync(ct);

            await using (var ins = conn.CreateCommand())
            {
                ins.Transaction = (Microsoft.Data.Sqlite.SqliteTransaction)tx;
                ins.CommandText = @"
                    INSERT INTO cartwall_pages (id, bank_number, name, description, sort_order, is_default, created_by, created_at, updated_at)
                    VALUES ($id, $bank, $name, $desc, $ord, 0, $by, $now, $now);
                ";
                ins.Parameters.AddWithValue("$id", page.Id);
                ins.Parameters.AddWithValue("$bank", page.BankNumber);
                ins.Parameters.AddWithValue("$name", page.Name);
                ins.Parameters.AddWithValue("$desc", page.Description);
                ins.Parameters.AddWithValue("$ord", page.SortOrder);
                ins.Parameters.AddWithValue("$by", createdBy);
                ins.Parameters.AddWithValue("$now", nowIso);
                await ins.ExecuteNonQueryAsync(ct);
            }

            // Seed 8 ready empty pad slots (F1-F8) atomically so new pages are immediately ready in Studio
            for (int slot = 0; slot < 8; slot++)
            {
                await using var slotCmd = conn.CreateCommand();
                slotCmd.Transaction = (Microsoft.Data.Sqlite.SqliteTransaction)tx;
                slotCmd.CommandText = @"
                    INSERT OR IGNORE INTO cart_wall_items (
                        id, bank_number, slot_index, label, color_hex, shortcut_key,
                        media_id, playback_behavior, volume_db, updated_at,
                        text_color_hex, font_size, action_type, fade_out_ms, output_route
                    )
                    VALUES (
                        $id, $bank, $slot, $label, '#1E293B', $key,
                        NULL, 0, 0.0, $now,
                        '#FFFFFF', 12.0, 0, 250, 'Main Program'
                    );
                ";
                slotCmd.Parameters.AddWithValue("$id", $"CART-B{page.BankNumber}-SLOT-{slot + 1}");
                slotCmd.Parameters.AddWithValue("$bank", page.BankNumber);
                slotCmd.Parameters.AddWithValue("$slot", slot);
                slotCmd.Parameters.AddWithValue("$label", $"Slot {slot + 1}");
                slotCmd.Parameters.AddWithValue("$key", $"F{slot + 1}");
                slotCmd.Parameters.AddWithValue("$now", nowIso);
                await slotCmd.ExecuteNonQueryAsync(ct);
            }

            await tx.CommitAsync(ct);
        }
        finally
        {
            _writeLock.Release();
        }

        await RecordActivityLogAsync(createdBy, role.ToString(), "CARTWALL_PAGE_CREATE", $"Created Cartwall page '{page.Name}' (Bank {page.BankNumber})", "Cartwall", page.Id, ct);
        return (true, $"Created Cartwall page '{page.Name}'.", page);
    }

    public async Task<(bool Ok, string Message)> RenameCartwallPageAsync(string pageId, string newName, string operatedBy = "STUDIO_OP", UserRole role = UserRole.Administrator, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(newName))
            return (false, "Page title cannot be empty.");

        await _writeLock.WaitAsync(ct);
        try
        {
            await using var conn = OpenConnection();
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = "UPDATE cartwall_pages SET name = $name, updated_at = $now WHERE id = $id;";
            cmd.Parameters.AddWithValue("$name", newName.Trim());
            cmd.Parameters.AddWithValue("$now", DateTime.UtcNow.ToString("O"));
            cmd.Parameters.AddWithValue("$id", pageId);
            int affected = await cmd.ExecuteNonQueryAsync(ct);
            if (affected == 0) return (false, "Cartwall page not found.");
        }
        finally
        {
            _writeLock.Release();
        }

        await RecordActivityLogAsync(operatedBy, role.ToString(), "CARTWALL_PAGE_RENAME", $"Renamed Cartwall page {pageId} to '{newName.Trim()}'", "Cartwall", pageId, ct);
        return (true, $"Renamed page to '{newName.Trim()}'.");
    }

    public async Task<(bool Ok, string Message)> DeleteCartwallPageAsync(string pageId, string operatedBy = "STUDIO_OP", UserRole role = UserRole.Administrator, CancellationToken ct = default)
    {
        if (role is not (UserRole.Administrator or UserRole.StationManager or UserRole.TrafficOperator or UserRole.TechnicalOperator))
            return (false, $"Permission denied: role '{role}' cannot delete Cartwall pages.");

        var pages = await GetCartwallPagesAsync(ct);
        if (pages.Count <= 1)
            return (false, "Cannot delete the final remaining Cartwall page.");

        var target = pages.FirstOrDefault(p => p.Id == pageId);
        if (target == null) return (false, "Cartwall page not found.");
        if (target.IsDefault)
            return (false, $"Cannot delete the default Cartwall page '{target.Name}'.");

        await _writeLock.WaitAsync(ct);
        try
        {
            await using var conn = OpenConnection();
            await using var tx = conn.BeginTransaction();
            // Delete only Cartwall button assignments on this page — NEVER delete media_files or playback_logs!
            await using (var delBtns = conn.CreateCommand())
            {
                delBtns.Transaction = tx;
                delBtns.CommandText = "DELETE FROM cart_wall_items WHERE bank_number = $bank;";
                delBtns.Parameters.AddWithValue("$bank", target.BankNumber);
                await delBtns.ExecuteNonQueryAsync(ct);
            }
            await using (var delPage = conn.CreateCommand())
            {
                delPage.Transaction = tx;
                delPage.CommandText = "DELETE FROM cartwall_pages WHERE id = $id;";
                delPage.Parameters.AddWithValue("$id", pageId);
                await delPage.ExecuteNonQueryAsync(ct);
            }
            await tx.CommitAsync(ct);
        }
        finally
        {
            _writeLock.Release();
        }

        await RecordActivityLogAsync(operatedBy, role.ToString(), "CARTWALL_PAGE_DELETE", $"Deleted Cartwall page '{target.Name}' (Bank {target.BankNumber}); Library media preserved.", "Cartwall", pageId, ct);
        return (true, $"Deleted Cartwall page '{target.Name}'. All Media Library assets preserved.");
    }

    public async Task<(bool Ok, string Message)> SwapCartwallButtonsAsync(int bankNumber, int slotA, int slotB, string operatedBy = "STUDIO_OP", CancellationToken ct = default)
    {
        if (slotA == slotB) return (true, "No change.");

        await _writeLock.WaitAsync(ct);
        try
        {
            await using var conn = OpenConnection();
            await using var tx = conn.BeginTransaction();

            // Use temporary negative slot index to satisfy UNIQUE(bank_number, slot_index)
            await using (var c1 = conn.CreateCommand())
            {
                c1.Transaction = tx;
                c1.CommandText = "UPDATE cart_wall_items SET slot_index = -9999 WHERE bank_number = $bank AND slot_index = $a;";
                c1.Parameters.AddWithValue("$bank", bankNumber);
                c1.Parameters.AddWithValue("$a", slotA);
                await c1.ExecuteNonQueryAsync(ct);
            }
            await using (var c2 = conn.CreateCommand())
            {
                c2.Transaction = tx;
                c2.CommandText = "UPDATE cart_wall_items SET slot_index = $a WHERE bank_number = $bank AND slot_index = $b;";
                c2.Parameters.AddWithValue("$bank", bankNumber);
                c2.Parameters.AddWithValue("$a", slotA);
                c2.Parameters.AddWithValue("$b", slotB);
                await c2.ExecuteNonQueryAsync(ct);
            }
            await using (var c3 = conn.CreateCommand())
            {
                c3.Transaction = tx;
                c3.CommandText = "UPDATE cart_wall_items SET slot_index = $b WHERE bank_number = $bank AND slot_index = -9999;";
                c3.Parameters.AddWithValue("$bank", bankNumber);
                c3.Parameters.AddWithValue("$b", slotB);
                await c3.ExecuteNonQueryAsync(ct);
            }

            await tx.CommitAsync(ct);
        }
        finally
        {
            _writeLock.Release();
        }

        await RecordActivityLogAsync(operatedBy, "Operator", "CARTWALL_SWAP", $"Swapped Cartwall buttons at slots {slotA + 1} and {slotB + 1} on Bank {bankNumber}", "Cartwall", $"BANK-{bankNumber}", ct);
        return (true, $"Swapped slots {slotA + 1} and {slotB + 1}.");
    }

    public async Task<(bool Ok, string Message)> DeleteCartwallButtonAsync(string cartId, string operatedBy = "STUDIO_OP", UserRole role = UserRole.Administrator, CancellationToken ct = default)
    {
        if (role is not (UserRole.Administrator or UserRole.StationManager or UserRole.TrafficOperator or UserRole.TechnicalOperator or UserRole.PresenterDj))
            return (false, "Permission denied.");

        await _writeLock.WaitAsync(ct);
        int affected;
        try
        {
            await using var conn = OpenConnection();
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = "DELETE FROM cart_wall_items WHERE id = $id;";
            cmd.Parameters.AddWithValue("$id", cartId);
            affected = await cmd.ExecuteNonQueryAsync(ct);
        }
        finally
        {
            _writeLock.Release();
        }

        if (affected == 0) return (false, "Cartwall button not found.");
        await RecordActivityLogAsync(operatedBy, role.ToString(), "CARTWALL_BTN_DELETE", $"Removed Cartwall button assignment {cartId} (Library media asset preserved)", "Cartwall", cartId, ct);
        return (true, "Removed Cartwall button assignment (original Library media asset preserved).");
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
        string? raw = res?.ToString();

        // Unify ApiAccessKey / ApiKey so either key name resolves the configured local API access key
        if (string.IsNullOrWhiteSpace(raw) &&
            (key.Equals("ApiAccessKey", StringComparison.OrdinalIgnoreCase) || key.Equals("ApiKey", StringComparison.OrdinalIgnoreCase)))
        {
            string altKey = key.Equals("ApiAccessKey", StringComparison.OrdinalIgnoreCase) ? "ApiKey" : "ApiAccessKey";
            await using var altCmd = conn.CreateCommand();
            altCmd.CommandText = "SELECT value FROM system_settings WHERE key = $k LIMIT 1;";
            altCmd.Parameters.AddWithValue("$k", altKey);
            raw = (await altCmd.ExecuteScalarAsync(ct))?.ToString();
        }

        if (raw != null && SecretProtection.IsSensitiveKey(key))
            return SecretProtection.Unprotect(raw);

        return raw;
    }

    public async Task<Dictionary<string, string?>> GetAllSettingsAsync(CancellationToken ct = default)
    {
        var dict = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase);
        await using var conn = OpenConnection();
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT key, value FROM system_settings ORDER BY key;";
        await using var reader = await cmd.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct))
        {
            string k = reader.GetString(0);
            string? v = reader.IsDBNull(1) ? null : reader.GetString(1);
            dict[k] = v != null && SecretProtection.IsSensitiveKey(k) ? SecretProtection.Unprotect(v) : v;
        }
        return dict;
    }

    public async Task SetSettingAsync(string key, string value, string updatedBy = "ADMIN", CancellationToken ct = default)
    {
        string valueToStore = SecretProtection.IsSensitiveKey(key) && !string.IsNullOrEmpty(value)
            ? SecretProtection.Protect(value)
            : value;

        await _writeLock.WaitAsync(ct);
        try
        {
            await using var conn = OpenConnection();
            await UpsertSettingRowAsync(conn, key, valueToStore, updatedBy, ct);

            // Keep ApiKey and ApiAccessKey synchronized so middleware and UI always agree
            if (key.Equals("ApiKey", StringComparison.OrdinalIgnoreCase))
                await UpsertSettingRowAsync(conn, "ApiAccessKey", valueToStore, updatedBy, ct);
            else if (key.Equals("ApiAccessKey", StringComparison.OrdinalIgnoreCase))
                await UpsertSettingRowAsync(conn, "ApiKey", valueToStore, updatedBy, ct);
        }
        finally
        {
            _writeLock.Release();
        }
    }

    private static async Task UpsertSettingRowAsync(SqliteConnection conn, string key, string value, string updatedBy, CancellationToken ct)
    {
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
                    DELETE FROM deleted_playlist_items;
                    DELETE FROM playlist_items;
                    DELETE FROM playlists;
                    DELETE FROM schedule_exceptions;
                    DELETE FROM schedule_events;
                    DELETE FROM schedules;
                    DELETE FROM rotator_members;
                    DELETE FROM voice_track_transitions;
                    DELETE FROM voice_track_versions;
                    DELETE FROM voice_track_sessions;
                    DELETE FROM format_clock_slots;
                    DELETE FROM format_clocks;
                    DELETE FROM cart_wall_items;
                    DELETE FROM cartwall_pages WHERE bank_number > 3;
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

            await using var sourceConn = OpenConnection();
            return await BackupDatabaseCoreAsync(sourceConn, backupFile, ct);
        }
        finally
        {
            _writeLock.Release();
        }
    }

    private static async Task<string> BackupDatabaseCoreAsync(SqliteConnection sourceConn, string backupFile, CancellationToken ct)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(backupFile)!);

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

    public void Dispose()
    {
        _writeLock.Dispose();
    }

    private static async Task InsertDeletedPlaylistItemCoreAsync(
        SqliteConnection conn,
        SqliteTransaction tx,
        DeletedPlaylistItemDto item,
        CancellationToken ct)
    {
        await using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = @"
            INSERT INTO deleted_playlist_items (
                id, original_item_id, playlist_id, playlist_date, original_position,
                media_id, media_number, title, artist, category_name, duration_ms,
                crossfade_ms, scheduled_time, deleted_by, deleted_at_utc, is_restored
            ) VALUES (
                $id, $origId, $plId, $plDate, $pos,
                $mid, $mnum, $title, $artist, $cat, $dur,
                $cf, $sched, $by, $at, 0
            );
        ";
        cmd.Parameters.AddWithValue("$id", item.Id);
        cmd.Parameters.AddWithValue("$origId", item.OriginalItemId);
        cmd.Parameters.AddWithValue("$plId", item.PlaylistId);
        cmd.Parameters.AddWithValue("$plDate", item.PlaylistDate);
        cmd.Parameters.AddWithValue("$pos", item.OriginalPosition);
        cmd.Parameters.AddWithValue("$mid", item.MediaId);
        cmd.Parameters.AddWithValue("$mnum", item.MediaNumber);
        cmd.Parameters.AddWithValue("$title", item.Title);
        cmd.Parameters.AddWithValue("$artist", item.Artist);
        cmd.Parameters.AddWithValue("$cat", item.CategoryName);
        cmd.Parameters.AddWithValue("$dur", item.DurationMs);
        cmd.Parameters.AddWithValue("$cf", item.CrossfadeMs);
        cmd.Parameters.AddWithValue("$sched", item.ScheduledTime);
        cmd.Parameters.AddWithValue("$by", item.DeletedBy);
        cmd.Parameters.AddWithValue("$at", item.DeletedAtUtc.ToString("O"));
        await cmd.ExecuteNonQueryAsync(ct);
    }

    public async Task RecordDeletedPlaylistItemAsync(DeletedPlaylistItemDto item, CancellationToken ct = default)
    {
        await _writeLock.WaitAsync(ct);
        try
        {
            await using var conn = OpenConnection();
            await using var tx = conn.BeginTransaction();
            await InsertDeletedPlaylistItemCoreAsync(conn, tx, item, ct);
            await tx.CommitAsync(ct);
        }
        finally
        {
            _writeLock.Release();
        }
    }

    public async Task<List<DeletedPlaylistItemDto>> GetDeletedPlaylistItemsAsync(int limit = 100, CancellationToken ct = default)
    {
        var list = new List<DeletedPlaylistItemDto>();
        await using var conn = OpenConnection();
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = @"
            SELECT id, original_item_id, playlist_id, playlist_date, original_position,
                   media_id, media_number, title, artist, category_name, duration_ms,
                   crossfade_ms, scheduled_time, deleted_by, deleted_at_utc, is_restored
            FROM deleted_playlist_items
            WHERE is_restored = 0
            ORDER BY deleted_at_utc DESC
            LIMIT $limit;
        ";
        cmd.Parameters.AddWithValue("$limit", Math.Clamp(limit, 1, 500));
        await using var r = await cmd.ExecuteReaderAsync(ct);
        while (await r.ReadAsync(ct))
        {
            DateTime.TryParse(r.GetString(14), null, System.Globalization.DateTimeStyles.RoundtripKind, out var dt);
            list.Add(new DeletedPlaylistItemDto
            {
                Id = r.GetString(0),
                OriginalItemId = r.GetString(1),
                PlaylistId = r.GetString(2),
                PlaylistDate = r.GetString(3),
                OriginalPosition = r.GetInt32(4),
                MediaId = r.GetString(5),
                MediaNumber = r.GetString(6),
                Title = r.GetString(7),
                Artist = r.GetString(8),
                CategoryName = r.GetString(9),
                DurationMs = r.GetInt64(10),
                CrossfadeMs = r.GetInt32(11),
                ScheduledTime = r.GetString(12),
                DeletedBy = r.GetString(13),
                DeletedAtUtc = dt == default ? DateTime.UtcNow : dt,
                IsRestored = r.GetInt32(15) == 1
            });
        }
        return list;
    }


    public async Task MarkDeletedItemRestoredAsync(string deletedId, CancellationToken ct = default)
    {
        await _writeLock.WaitAsync(ct);
        try
        {
            await using var conn = OpenConnection();
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = "UPDATE deleted_playlist_items SET is_restored = 1 WHERE id = $id;";
            cmd.Parameters.AddWithValue("$id", deletedId);
            await cmd.ExecuteNonQueryAsync(ct);
        }
        finally
        {
            _writeLock.Release();
        }
    }

    public async Task<List<PlaybackLogDto>> GetPlaybackLogsByDateAsync(string localDateYyyyMmDd, int limit = 500, CancellationToken ct = default)
    {
        string? configuredTz = await GetSettingAsync("TimeZoneId", ct);
        var stationClock = new StationClock(configuredTz);
        return await GetPlaybackLogsByStationDateAsync(localDateYyyyMmDd, stationClock, limit, ct);
    }

    public async Task<List<PlaybackLogDto>> GetPlaybackLogsByStationDateAsync(
        string localDateYyyyMmDd,
        StationClock stationClock,
        int limit = 500,
        CancellationToken ct = default)
    {
        if (!DateTime.TryParseExact(
                localDateYyyyMmDd?.Trim(),
                "yyyy-MM-dd",
                System.Globalization.CultureInfo.InvariantCulture,
                System.Globalization.DateTimeStyles.None,
                out var parsedLocalDate))
        {
            return new List<PlaybackLogDto>();
        }

        var stationZone = stationClock.CurrentTimeZone;
        string startUtc = stationClock.ConvertStationLocalToUtc(parsedLocalDate.Date, stationZone).ToString("O");
        string endUtc = stationClock.ConvertStationLocalToUtc(parsedLocalDate.Date.AddDays(1), stationZone).ToString("O");

        await using var conn = OpenConnection();
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = @"
            SELECT id, media_id, media_number, media_title, media_artist, media_category,
                   schedule_id, schedule_event_id, rtms_schedule_id, client_name, contract_number,
                   scheduled_time, started_at_utc, ended_at_utc, played_duration_ms, expected_duration_ms,
                   completion_status, playback_source, output_device, error_message, synced_to_rtms
            FROM playback_logs
            WHERE started_at_utc >= $startUtc AND started_at_utc < $endUtc
            ORDER BY started_at_utc ASC
            LIMIT $limit;
        ";
        cmd.Parameters.AddWithValue("$startUtc", startUtc);
        cmd.Parameters.AddWithValue("$endUtc", endUtc);
        cmd.Parameters.AddWithValue("$limit", Math.Max(1, limit));

        var logs = new List<PlaybackLogDto>();
        await using var r = await cmd.ExecuteReaderAsync(ct);
        while (await r.ReadAsync(ct))
        {
            logs.Add(ReadPlaybackLogFromReader(r));
        }
        return logs;
    }

    // ================= BROADCAST LIBRARY WIDGET: CATEGORIES, PAGED SEARCH, SAFETY DELETE & QUICK EDIT =================

    public async Task<List<MediaCategoryDto>> GetMediaCategoriesAsync(CancellationToken ct = default)
    {
        await using var conn = OpenConnection();
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT id, name, code, color_hex FROM media_categories ORDER BY id ASC;";
        var list = new List<MediaCategoryDto>();
        await using var r = await cmd.ExecuteReaderAsync(ct);
        while (await r.ReadAsync(ct))
        {
            list.Add(new MediaCategoryDto
            {
                Id = r.GetInt32(0),
                Name = r.GetString(1),
                Code = r.GetString(2),
                ColorHex = r.GetString(3)
            });
        }
        return list;
    }


    public async Task<LibrarySearchResultDto> SearchMediaLibraryPagedAsync(
        string? query = null,
        string sortBy = "title",
        bool descending = false,
        int page = 1,
        int pageSize = 24,
        CancellationToken ct = default)
    {
        page = Math.Max(1, page);
        pageSize = Math.Clamp(pageSize, 6, 120);

        var categories = await GetMediaCategoriesAsync(ct);
        var validCodes = categories.Select(c => c.Code).ToList();
        var parsed = KrystalPlayout.Core.LibrarySearchParser.Parse(query, validCodes);

        await using var conn = OpenConnection();

        int totalLibraryCount;
        await using (var totalCmd = conn.CreateCommand())
        {
            totalCmd.CommandText = $"SELECT COUNT(*) FROM media_files WHERE id <> '{VoiceTrackPlaceholderMediaId}';";
            totalLibraryCount = Convert.ToInt32(await totalCmd.ExecuteScalarAsync(ct));
        }

        if (!parsed.IsValid)
        {
            return new LibrarySearchResultDto
            {
                Items = new(),
                TotalLibraryCount = totalLibraryCount,
                FilteredCount = 0,
                Page = 1,
                PageSize = pageSize,
                ValidationMessage = parsed.ValidationMessage
            };
        }

        var where = new StringBuilder($" WHERE m.id <> '{VoiceTrackPlaceholderMediaId}'");
        var parameters = new List<(string Name, object Value)>();

        if (!string.IsNullOrWhiteSpace(parsed.CategoryCode))
        {
            where.Append(" AND UPPER(c.code) = UPPER($catCode)");
            parameters.Add(("$catCode", parsed.CategoryCode));
        }

        if (!string.IsNullOrWhiteSpace(parsed.AssetIdFilter))
        {
            where.Append(" AND (m.media_number LIKE $assetId OR m.id LIKE $assetId)");
            parameters.Add(("$assetId", $"%{parsed.AssetIdFilter}%"));
        }

        if (!string.IsNullOrWhiteSpace(parsed.TextFilter))
        {
            where.Append(@" AND (
                m.title LIKE $q OR m.artist LIKE $q OR m.client_name LIKE $q OR
                m.product_name LIKE $q OR c.name LIKE $q OR c.code LIKE $q OR
                m.album LIKE $q OR m.description LIKE $q OR m.keywords LIKE $q OR
                m.media_number LIKE $q OR m.original_filename LIKE $q
            )");
            parameters.Add(("$q", $"%{parsed.TextFilter}%"));
        }

        if (parsed.MinDurationSeconds.HasValue)
        {
            where.Append(" AND m.duration_ms >= $minDurMs");
            parameters.Add(("$minDurMs", (long)Math.Floor(parsed.MinDurationSeconds.Value * 1000.0)));
        }

        if (parsed.MaxDurationSeconds.HasValue)
        {
            where.Append(" AND m.duration_ms <= $maxDurMs");
            parameters.Add(("$maxDurMs", (long)Math.Ceiling(parsed.MaxDurationSeconds.Value * 1000.0)));
        }

        int filteredCount;
        await using (var countCmd = conn.CreateCommand())
        {
            countCmd.CommandText = $"SELECT COUNT(*) FROM media_files m LEFT JOIN media_categories c ON c.id = m.category_id {where};";
            foreach (var (n, v) in parameters) countCmd.Parameters.AddWithValue(n, v);
            filteredCount = Convert.ToInt32(await countCmd.ExecuteScalarAsync(ct));
        }

        string dir = descending ? "DESC" : "ASC";
        string orderBy = (sortBy ?? "title").Trim().ToLowerInvariant() switch
        {
            "artist" => $"m.artist COLLATE NOCASE {dir}, m.title COLLATE NOCASE ASC",
            "description" or "trivia" => $"m.description COLLATE NOCASE {dir}, m.title COLLATE NOCASE ASC",
            "length" or "duration" => $"m.duration_ms {dir}, m.title COLLATE NOCASE ASC",
            "year" => $"COALESCE(m.release_year, 0) {dir}, m.title COLLATE NOCASE ASC",
            "assetid" or "id" or "media_number" => $"m.media_number COLLATE NOCASE {dir}, m.title COLLATE NOCASE ASC",
            "created" or "createddate" => $"m.created_at {dir}, m.title COLLATE NOCASE ASC",
            "stopdate" or "stop" => $"COALESCE(m.stop_date_utc, '9999-12-31') {dir}, m.title COLLATE NOCASE ASC",
            _ => $"m.title COLLATE NOCASE {dir}"
        };

        int totalPages = Math.Max(1, (int)Math.Ceiling((double)filteredCount / pageSize));
        int clampedPage = Math.Clamp(page, 1, totalPages);
        int offset = (clampedPage - 1) * pageSize;

        var items = new List<MediaItemDto>();
        await using (var dataCmd = conn.CreateCommand())
        {
            dataCmd.CommandText = $@"
                SELECT {MediaSelectColumnsSql}
                FROM media_files m
                LEFT JOIN media_categories c ON c.id = m.category_id
                {where}
                ORDER BY {orderBy}
                LIMIT $limit OFFSET $offset;
            ";
            foreach (var (n, v) in parameters) dataCmd.Parameters.AddWithValue(n, v);
            dataCmd.Parameters.AddWithValue("$limit", pageSize);
            dataCmd.Parameters.AddWithValue("$offset", offset);

            await using var r = await dataCmd.ExecuteReaderAsync(ct);
            while (await r.ReadAsync(ct))
            {
                items.Add(ReadMediaItemFromReader(r));
            }
        }

        return new LibrarySearchResultDto
        {
            Items = items,
            TotalLibraryCount = totalLibraryCount,
            FilteredCount = filteredCount,
            Page = clampedPage,
            PageSize = pageSize,
            AppliedCategoryCode = parsed.CategoryCode,
            MinDurationSeconds = parsed.MinDurationSeconds,
            MaxDurationSeconds = parsed.MaxDurationSeconds
        };
    }

    public async Task<MediaDeleteSafetyDto> CheckMediaDeletionSafetyAsync(string mediaId, CancellationToken ct = default)
    {
        await _writeLock.WaitAsync(ct);
        try
        {
            await using var conn = OpenConnection();
            return await CheckMediaDeletionSafetyCoreAsync(conn, null, mediaId, ct);
        }
        finally
        {
            _writeLock.Release();
        }
    }

    private static async Task<MediaDeleteSafetyDto> CheckMediaDeletionSafetyCoreAsync(
        SqliteConnection conn,
        SqliteTransaction? tx,
        string mediaId,
        CancellationToken ct)
    {
        var refs = new List<string>();

        static async Task<int> CountAsync(SqliteConnection c, SqliteTransaction? t, string sql, string id, CancellationToken token)
        {
            await using var cmd = c.CreateCommand();
            cmd.Transaction = t;
            cmd.CommandText = sql;
            cmd.Parameters.AddWithValue("$id", id);
            return Convert.ToInt32(await cmd.ExecuteScalarAsync(token));
        }

        int qCount = await CountAsync(conn, tx, "SELECT COUNT(*) FROM playback_queue WHERE media_id = $id;", mediaId, ct);
        if (qCount > 0) refs.Add($"Active On-Air Queue ({qCount})");

        int schCount = await CountAsync(conn, tx, "SELECT COUNT(*) FROM schedules WHERE media_id = $id AND LOWER(status) = 'active';", mediaId, ct);
        if (schCount > 0) refs.Add($"Active Broadcast Schedules / RTMS Campaigns ({schCount})");

        int evCount = await CountAsync(conn, tx, "SELECT COUNT(*) FROM schedule_events WHERE media_id = $id AND execution_status IN (0, 1, 2);", mediaId, ct);
        if (evCount > 0) refs.Add($"Upcoming Scheduled Events ({evCount})");

        int plCount = await CountAsync(conn, tx, "SELECT COUNT(*) FROM playlist_items WHERE media_id = $id;", mediaId, ct);
        if (plCount > 0) refs.Add($"Station Playlists ({plCount})");

        int cartCount = await CountAsync(conn, tx, "SELECT COUNT(*) FROM cart_wall_items WHERE media_id = $id;", mediaId, ct);
        if (cartCount > 0) refs.Add($"Cartwall / Instant Player Slots ({cartCount})");

        int rotCount = await CountAsync(conn, tx, "SELECT COUNT(*) FROM rotator_members WHERE member_media_id = $id OR rotator_media_id = $id;", mediaId, ct);
        if (rotCount > 0) refs.Add($"Rotator Pool Memberships ({rotCount})");

        int vtSessionCount = await CountAsync(conn, tx, "SELECT COUNT(*) FROM voice_track_sessions WHERE active_media_id = $id OR previous_media_id = $id OR following_media_id = $id;", mediaId, ct);
        if (vtSessionCount > 0) refs.Add($"Voice Track Sessions ({vtSessionCount})");

        int vtVersionCount = await CountAsync(conn, tx, "SELECT COUNT(*) FROM voice_track_versions WHERE media_id = $id;", mediaId, ct);
        if (vtVersionCount > 0) refs.Add($"Voice Track Version History ({vtVersionCount})");

        if (refs.Count > 0)
        {
            return new MediaDeleteSafetyDto
            {
                CanDelete = false,
                ActiveReferences = refs,
                Reason = $"Cannot delete media asset because it is currently referenced by: {string.Join("; ", refs)}. Remove those references first."
            };
        }

        return new MediaDeleteSafetyDto
        {
            CanDelete = true,
            Reason = "Asset has no active queue, schedule, playlist, cartwall, rotator, or voice-track references and can be safely deleted (historical playback logs are preserved)."
        };
    }

    public async Task<(bool Ok, string Message)> SafeDeleteMediaAssetAsync(
        string mediaId,
        bool deletePhysicalFile,
        string operatedBy = "STUDIO_OP",
        UserRole role = UserRole.Administrator,
        CancellationToken ct = default)
    {
        if (role is not (UserRole.Administrator or UserRole.StationManager or UserRole.TrafficOperator))
        {
            return (false, $"Permission denied: role '{role}' is not authorized to permanently delete media assets.");
        }

        MediaItemDto? existing = null;
        await _writeLock.WaitAsync(ct);
        try
        {
            await using var conn = OpenConnection();
            await using var tx = conn.BeginTransaction();

            await using (var selCmd = conn.CreateCommand())
            {
                selCmd.Transaction = tx;
                selCmd.CommandText = $@"
                    SELECT {MediaSelectColumnsSql}
                    FROM media_files m
                    LEFT JOIN media_categories c ON c.id = m.category_id
                    WHERE m.id = $id
                    LIMIT 1;
                ";
                selCmd.Parameters.AddWithValue("$id", mediaId);
                await using var r = await selCmd.ExecuteReaderAsync(ct);
                if (await r.ReadAsync(ct)) existing = ReadMediaItemFromReader(r);
            }

            if (existing == null) return (false, "Media asset not found.");

            var safety = await CheckMediaDeletionSafetyCoreAsync(conn, tx, mediaId, ct);
            if (!safety.CanDelete) return (false, safety.Reason);

            await using (var delCmd = conn.CreateCommand())
            {
                delCmd.Transaction = tx;
                delCmd.CommandText = "DELETE FROM media_files WHERE id = $id;";
                delCmd.Parameters.AddWithValue("$id", mediaId);
                int affected = await delCmd.ExecuteNonQueryAsync(ct);
                if (affected == 0) return (false, "Failed to delete media asset from database.");
            }

            await tx.CommitAsync(ct);
        }
        finally
        {
            _writeLock.Release();
        }

        if (deletePhysicalFile && !string.IsNullOrWhiteSpace(existing.FilePath) && File.Exists(existing.FilePath))
        {
            File.Delete(existing.FilePath);
        }

        await RecordActivityLogAsync(
            operatedBy,
            role.ToString(),
            "MEDIA_DELETE",
            $"Permanently deleted media asset '{existing.Title}' ({existing.MediaNumber}, ID={existing.Id}). PhysicalFileDeleted={deletePhysicalFile}",
            "MediaLibrary",
            existing.Id,
            ct);

        return (true, $"Permanently deleted '{existing.Title}' ({existing.MediaNumber}). Historical playback logs preserved.");
    }

    public async Task<(bool Ok, string Message)> UpdateMediaQuickEditAsync(
        string mediaId,
        long cueInMs,
        long cueOutMs,
        int fadeInMs,
        int fadeOutMs,
        string operatedBy = "STUDIO_OP",
        CancellationToken ct = default)
    {
        var existing = await GetMediaByIdAsync(mediaId, ct);
        if (existing == null) return (false, "Media asset not found.");
        if (cueInMs < 0 || cueOutMs < 0 || (cueOutMs > 0 && cueOutMs <= cueInMs))
            return (false, "Invalid trim range: End point must be greater than Start point.");

        await _writeLock.WaitAsync(ct);
        try
        {
            await using var conn = OpenConnection();
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = @"
                UPDATE media_files
                SET cue_in_ms = $cueIn, cue_out_ms = $cueOut, fade_in_ms = $fadeIn, fade_out_ms = $fadeOut, updated_at = $now
                WHERE id = $id;
            ";
            cmd.Parameters.AddWithValue("$cueIn", cueInMs);
            cmd.Parameters.AddWithValue("$cueOut", cueOutMs);
            cmd.Parameters.AddWithValue("$fadeIn", Math.Max(0, fadeInMs));
            cmd.Parameters.AddWithValue("$fadeOut", Math.Max(0, fadeOutMs));
            cmd.Parameters.AddWithValue("$now", DateTime.UtcNow.ToString("O"));
            cmd.Parameters.AddWithValue("$id", mediaId);
            await cmd.ExecuteNonQueryAsync(ct);
        }
        finally
        {
            _writeLock.Release();
        }

        await RecordActivityLogAsync(
            operatedBy,
            "Operator",
            "MEDIA_QUICK_EDIT",
            $"Updated waveform trim/fades for '{existing.Title}' (Start={cueInMs}ms, End={cueOutMs}ms, FadeIn={fadeInMs}ms, FadeOut={fadeOutMs}ms; original file preserved)",
            "MediaLibrary",
            mediaId,
            ct);

        return (true, $"Saved non-destructive trim & fade settings for '{existing.Title}' (original audio file preserved).");
    }

    // ================= AUDIO EDITOR: ASSET ID VALIDATION, EXTENDED METADATA & ROTATORS =================

    public async Task<bool> IsMediaNumberAvailableAsync(string mediaNumber, string? excludeMediaId = null, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(mediaNumber)) return false;
        await using var conn = OpenConnection();
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = string.IsNullOrWhiteSpace(excludeMediaId)
            ? "SELECT COUNT(*) FROM media_files WHERE UPPER(media_number) = UPPER($num);"
            : "SELECT COUNT(*) FROM media_files WHERE UPPER(media_number) = UPPER($num) AND id <> $excl;";
        cmd.Parameters.AddWithValue("$num", mediaNumber.Trim());
        if (!string.IsNullOrWhiteSpace(excludeMediaId)) cmd.Parameters.AddWithValue("$excl", excludeMediaId);
        return Convert.ToInt32(await cmd.ExecuteScalarAsync(ct)) == 0;
    }

    public async Task UpdateAudioEditorExtendedMetadataAsync(MediaItemDto item, CancellationToken ct = default)
    {
        await _writeLock.WaitAsync(ct);
        try
        {
            await using var conn = OpenConnection();
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = @"
                UPDATE media_files
                SET asset_type = $atype,
                    start_date_utc = $startUtc,
                    eom_ms = $eom,
                    hourly_restrictions_json = $hourly,
                    station_associations_json = $stations,
                    distribution_status = $dist,
                    custom_fields_json = $custom,
                    intro_ms = $intro,
                    outro_ms = $outro,
                    updated_at = $now
                WHERE id = $id;
            ";
            cmd.Parameters.AddWithValue("$atype", (int)item.AssetType);
            cmd.Parameters.AddWithValue("$startUtc", item.StartDateUtc.HasValue ? item.StartDateUtc.Value.ToString("O") : DBNull.Value);
            cmd.Parameters.AddWithValue("$eom", Math.Max(0, item.EomMs));
            cmd.Parameters.AddWithValue("$hourly", item.HourlyRestrictionsJson ?? string.Empty);
            cmd.Parameters.AddWithValue("$stations", item.StationAssociationsJson ?? string.Empty);
            cmd.Parameters.AddWithValue("$dist", string.IsNullOrWhiteSpace(item.DistributionStatus) ? "Local Station Ready" : item.DistributionStatus);
            cmd.Parameters.AddWithValue("$custom", item.CustomFieldsJson ?? string.Empty);
            cmd.Parameters.AddWithValue("$intro", Math.Max(0, item.IntroMs));
            cmd.Parameters.AddWithValue("$outro", Math.Max(0, item.OutroMs));
            cmd.Parameters.AddWithValue("$now", DateTime.UtcNow.ToString("O"));
            cmd.Parameters.AddWithValue("$id", item.Id);
            await cmd.ExecuteNonQueryAsync(ct);
        }
        finally
        {
            _writeLock.Release();
        }
    }

    public Task<MediaItemDto?> GetMediaExtendedByIdAsync(string mediaId, CancellationToken ct = default) =>
        GetMediaByIdAsync(mediaId, ct);

    public async Task<List<RotatorMemberDto>> GetRotatorMembersAsync(string rotatorMediaId, CancellationToken ct = default)
    {
        await using var conn = OpenConnection();
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = @"
            SELECT rm.id, rm.rotator_media_id, rm.member_media_id, rm.sort_order, rm.is_enabled, rm.last_played_utc,
                   m.title, m.artist, m.media_number, m.duration_ms, m.file_path, m.is_missing
            FROM rotator_members rm
            JOIN media_files m ON m.id = rm.member_media_id
            WHERE rm.rotator_media_id = $rid
            ORDER BY rm.sort_order ASC;
        ";
        cmd.Parameters.AddWithValue("$rid", rotatorMediaId);
        var list = new List<RotatorMemberDto>();
        await using var r = await cmd.ExecuteReaderAsync(ct);
        while (await r.ReadAsync(ct))
        {
            string path = r.GetString(10);
            bool missing = r.GetInt32(11) == 1 || string.IsNullOrWhiteSpace(path) || !File.Exists(path);
            DateTime? lp = !r.IsDBNull(5) && DateTime.TryParse(r.GetString(5), out var dt) ? dt : null;
            list.Add(new RotatorMemberDto
            {
                Id = r.GetString(0),
                RotatorMediaId = r.GetString(1),
                MemberMediaId = r.GetString(2),
                SortOrder = r.GetInt32(3),
                IsEnabled = r.GetInt32(4) == 1,
                LastPlayedUtc = lp,
                MemberTitle = r.GetString(6),
                MemberArtist = r.GetString(7),
                MemberMediaNumber = r.GetString(8),
                MemberDurationMs = r.GetInt64(9),
                MemberIsMissing = missing
            });
        }
        return list;
    }


    public async Task SaveRotatorMembersAsync(string rotatorMediaId, IReadOnlyList<RotatorMemberDto> members, string operatedBy = "STUDIO_OP", CancellationToken ct = default)
    {
        await _writeLock.WaitAsync(ct);
        try
        {
            await using var conn = OpenConnection();
            await using var tx = conn.BeginTransaction();
            await using (var del = conn.CreateCommand())
            {
                del.Transaction = tx;
                del.CommandText = "DELETE FROM rotator_members WHERE rotator_media_id = $rid;";
                del.Parameters.AddWithValue("$rid", rotatorMediaId);
                await del.ExecuteNonQueryAsync(ct);
            }
            for (int i = 0; i < members.Count; i++)
            {
                var m = members[i];
                if (m.MemberMediaId == rotatorMediaId) continue; // Prevent self-reference
                await using var ins = conn.CreateCommand();
                ins.Transaction = tx;
                ins.CommandText = @"
                    INSERT INTO rotator_members (id, rotator_media_id, member_media_id, sort_order, is_enabled, last_played_utc)
                    VALUES ($id, $rid, $mid, $ord, $en, $lp);
                ";
                ins.Parameters.AddWithValue("$id", string.IsNullOrWhiteSpace(m.Id) ? Guid.NewGuid().ToString("N") : m.Id);
                ins.Parameters.AddWithValue("$rid", rotatorMediaId);
                ins.Parameters.AddWithValue("$mid", m.MemberMediaId);
                ins.Parameters.AddWithValue("$ord", i);
                ins.Parameters.AddWithValue("$en", m.IsEnabled ? 1 : 0);
                ins.Parameters.AddWithValue("$lp", m.LastPlayedUtc.HasValue ? m.LastPlayedUtc.Value.ToString("O") : DBNull.Value);
                await ins.ExecuteNonQueryAsync(ct);
            }
            await tx.CommitAsync(ct);
        }
        finally
        {
            _writeLock.Release();
        }
        await RecordActivityLogAsync(operatedBy, "Operator", "ROTATOR_UPDATE", $"Saved {members.Count} rotation member(s) for Rotator {rotatorMediaId}", "AudioEditor", rotatorMediaId, ct);
    }

    /// <summary>
    /// Resolves a logical Rotator ID to its next eligible playable Library asset (skipping disabled/missing members),
    /// persisting rotation state so consecutive plays rotate fairly and playback logs record the actual asset played.
    /// </summary>
    public async Task<MediaItemDto?> ResolveNextRotatorMemberAsync(string rotatorMediaId, CancellationToken ct = default)
    {
        var members = await GetRotatorMembersAsync(rotatorMediaId, ct);
        var eligible = members
            .Where(m => m.IsEnabled && !m.MemberIsMissing)
            .OrderBy(m => m.LastPlayedUtc ?? DateTime.MinValue)
            .ThenBy(m => m.SortOrder)
            .ToList();

        if (eligible.Count == 0) return null;
        var chosen = eligible[0];

        await _writeLock.WaitAsync(ct);
        try
        {
            await using var conn = OpenConnection();
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = "UPDATE rotator_members SET last_played_utc = $now WHERE id = $id;";
            cmd.Parameters.AddWithValue("$now", DateTime.UtcNow.ToString("O"));
            cmd.Parameters.AddWithValue("$id", chosen.Id);
            await cmd.ExecuteNonQueryAsync(ct);
        }
        finally
        {
            _writeLock.Release();
        }

        return await GetMediaExtendedByIdAsync(chosen.MemberMediaId, ct);
    }

    // ================= VOICE TRACKER PERSISTENCE =================

    public async Task<VoiceTrackSessionDto?> GetVoiceTrackSessionByPlaylistEntryAsync(string playlistEntryId, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(playlistEntryId)) return null;
        await using var conn = OpenConnection();
        VoiceTrackSessionDto? session = null;

        await using (var cmd = conn.CreateCommand())
        {
            cmd.CommandText = @"
                SELECT id, playlist_entry_id, playlist_name, station_name, title,
                       previous_media_id, following_media_id, active_media_id, active_file_path,
                       duration_ms, active_version_number, state, destination_station,
                       is_distribution_overridden, distribution_override_reason,
                       distribution_status, distribution_message, recorded_by, created_at, updated_at
                FROM voice_track_sessions
                WHERE playlist_entry_id = $peid
                LIMIT 1;
            ";
            cmd.Parameters.AddWithValue("$peid", playlistEntryId);
            await using var r = await cmd.ExecuteReaderAsync(ct);
            if (await r.ReadAsync(ct))
            {
                session = new VoiceTrackSessionDto
                {
                    Id = r.GetString(0),
                    PlaylistEntryId = r.GetString(1),
                    PlaylistName = r.GetString(2),
                    StationName = r.GetString(3),
                    Title = r.GetString(4),
                    PreviousMediaId = r.IsDBNull(5) ? null : r.GetString(5),
                    FollowingMediaId = r.IsDBNull(6) ? null : r.GetString(6),
                    ActiveMediaId = r.IsDBNull(7) ? null : r.GetString(7),
                    ActiveFilePath = r.IsDBNull(8) ? null : r.GetString(8),
                    DurationMs = r.GetInt64(9),
                    ActiveVersionNumber = r.GetInt32(10),
                    State = (VoiceTrackSessionState)r.GetInt32(11),
                    DestinationStation = r.GetString(12),
                    IsDistributionOverridden = r.GetInt32(13) == 1,
                    DistributionOverrideReason = r.GetString(14),
                    DistributionStatus = (VoiceTrackDistributionStatus)r.GetInt32(15),
                    DistributionMessage = r.GetString(16),
                    RecordedBy = r.GetString(17),
                    CreatedAtUtc = DateTime.TryParse(r.GetString(18), out var cdt) ? cdt : DateTime.UtcNow,
                    UpdatedAtUtc = DateTime.TryParse(r.GetString(19), out var udt) ? udt : DateTime.UtcNow
                };
            }
        }

        if (session == null) return null;

        var transition = new VoiceTrackTransitionDto { SessionId = session.Id };
        await using (var tcmd = conn.CreateCommand())
        {
            tcmd.CommandText = @"
                SELECT id, vt_start_offset_ms, vt_end_offset_ms, prev_to_vt_overlap_ms, vt_to_next_overlap_ms,
                       vt_fade_in_ms, vt_fade_out_ms, prev_fade_out_ms, next_fade_in_ms, updated_at
                FROM voice_track_transitions
                WHERE session_id = $sid
                LIMIT 1;
            ";
            tcmd.Parameters.AddWithValue("$sid", session.Id);
            await using var tr = await tcmd.ExecuteReaderAsync(ct);
            if (await tr.ReadAsync(ct))
            {
                transition = new VoiceTrackTransitionDto
                {
                    Id = tr.GetString(0),
                    SessionId = session.Id,
                    VtStartOffsetMs = tr.GetInt64(1),
                    VtEndOffsetMs = tr.GetInt64(2),
                    PrevToVtOverlapMs = tr.GetInt64(3),
                    VtToNextOverlapMs = tr.GetInt64(4),
                    VtFadeInMs = tr.GetInt32(5),
                    VtFadeOutMs = tr.GetInt32(6),
                    PrevFadeOutMs = tr.GetInt32(7),
                    NextFadeInMs = tr.GetInt32(8),
                    UpdatedAtUtc = DateTime.TryParse(tr.GetString(9), out var td) ? td : DateTime.UtcNow
                };
            }
        }

        var versions = await GetVoiceTrackVersionsAsync(session.Id, ct);
        return session with { Transition = transition, Versions = versions };
    }

    public async Task<List<VoiceTrackVersionDto>> GetVoiceTrackVersionsAsync(string sessionId, CancellationToken ct = default)
    {
        await using var conn = OpenConnection();
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = @"
            SELECT id, session_id, version_number, media_id, file_path, duration_ms, recorded_by, recorded_at_utc, is_active, notes
            FROM voice_track_versions
            WHERE session_id = $sid
            ORDER BY version_number DESC;
        ";
        cmd.Parameters.AddWithValue("$sid", sessionId);
        var list = new List<VoiceTrackVersionDto>();
        await using var r = await cmd.ExecuteReaderAsync(ct);
        while (await r.ReadAsync(ct))
        {
            list.Add(new VoiceTrackVersionDto
            {
                Id = r.GetString(0),
                SessionId = r.GetString(1),
                VersionNumber = r.GetInt32(2),
                MediaId = r.GetString(3),
                FilePath = r.GetString(4),
                DurationMs = r.GetInt64(5),
                RecordedBy = r.GetString(6),
                RecordedAtUtc = DateTime.TryParse(r.GetString(7), out var rd) ? rd : DateTime.UtcNow,
                IsActive = r.GetInt32(8) == 1,
                Notes = r.GetString(9)
            });
        }
        return list;
    }


    public async Task<SaveVoiceTrackResponseDto> SaveVoiceTrackSessionAsync(SaveVoiceTrackRequestDto req, CancellationToken ct = default)
    {
        if (req.Role is not (UserRole.Administrator or UserRole.StationManager or UserRole.PresenterDj or UserRole.TrafficOperator or UserRole.TechnicalOperator))
        {
            return new SaveVoiceTrackResponseDto { Ok = false, Message = "Permission denied: your role cannot save voice tracks." };
        }

        if (string.IsNullOrWhiteSpace(req.PlaylistEntryId))
            return new SaveVoiceTrackResponseDto { Ok = false, Message = "No playlist voice-track entry selected." };

        if (string.IsNullOrWhiteSpace(req.StagingFilePath) || !File.Exists(req.StagingFilePath))
            return new SaveVoiceTrackResponseDto { Ok = false, Message = "Recorded voice-track audio file does not exist or has not been finalized." };

        var fileInfo = new FileInfo(req.StagingFilePath);
        if (fileInfo.Length <= 44 || req.DurationMs <= 0)
            return new SaveVoiceTrackResponseDto { Ok = false, Message = "Recorded voice-track audio is empty (0 ms). Record valid audio before saving." };

        var existing = await GetVoiceTrackSessionByPlaylistEntryAsync(req.PlaylistEntryId, ct);
        string sessionId = existing?.Id ?? Guid.NewGuid().ToString("N");
        int nextVersion = (existing?.ActiveVersionNumber ?? 0) + 1;

        string vtRoot = Path.Combine(
            Path.GetDirectoryName(DatabaseFilePath) ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "KrystalTechnologies", "KrystalPlayout"),
            "VoiceTracks");
        Directory.CreateDirectory(vtRoot);

        string safeEntry = new string(req.PlaylistEntryId.Where(char.IsLetterOrDigit).Take(12).ToArray());
        if (string.IsNullOrWhiteSpace(safeEntry)) safeEntry = "VT";
        string ext = Path.GetExtension(req.StagingFilePath);
        if (string.IsNullOrWhiteSpace(ext)) ext = ".wav";
        string destPath = Path.Combine(vtRoot, $"VT_{safeEntry}_v{nextVersion}_{DateTime.UtcNow:yyyyMMdd_HHmmss}{ext}");

        if (!string.Equals(Path.GetFullPath(req.StagingFilePath), Path.GetFullPath(destPath), StringComparison.OrdinalIgnoreCase))
        {
            File.Copy(req.StagingFilePath, destPath, overwrite: true);
        }

        var destInfo = new FileInfo(destPath);
        string mediaId = Guid.NewGuid().ToString("N");
        string mediaNumber = $"VT-{DateTime.UtcNow:HHmmss}{nextVersion}";
        string title = string.IsNullOrWhiteSpace(req.Title) ? $"Voice Track v{nextVersion}" : req.Title.Trim();
        string stationName = string.IsNullOrWhiteSpace(req.StationName) ? "Krystal 99.5 FM" : req.StationName.Trim();
        string destStation = string.IsNullOrWhiteSpace(req.DestinationStation) ? stationName : req.DestinationStation.Trim();

        bool isLocalOnly = !req.IsDistributionOverridden || string.Equals(destStation, stationName, StringComparison.OrdinalIgnoreCase);
        var distStatus = isLocalOnly ? VoiceTrackDistributionStatus.Distributed : VoiceTrackDistributionStatus.RequiresAttention;
        string distMsg = isLocalOnly
            ? $"Distributed to local station '{stationName}' (ready for playout)"
            : $"Local copy saved; remote replication to '{destStation}' requires network distribution server";

        var savedMedia = new MediaItemDto
        {
            Id = mediaId,
            MediaNumber = mediaNumber,
            Title = title,
            Artist = string.IsNullOrWhiteSpace(req.OperatedBy) ? "Presenter" : req.OperatedBy,
            CategoryId = (int)MediaCategoryType.VoiceTracks,
            CategoryName = "Voice Tracks",
            CategoryCode = "VT",
            CategoryColorHex = "#EC4899",
            Description = $"Voice Track v{nextVersion} for playlist entry {req.PlaylistEntryId}",
            FilePath = destPath,
            OriginalFilename = Path.GetFileName(destPath),
            FileSizeBytes = destInfo.Length,
            Format = ext.TrimStart('.').ToUpperInvariant(),
            DurationMs = req.DurationMs,
            CueInMs = Math.Clamp(req.Transition?.VtStartOffsetMs ?? 0, 0, req.DurationMs),
            CueOutMs = (req.Transition?.VtEndOffsetMs ?? 0) > 0 ? Math.Min(req.DurationMs, req.Transition!.VtEndOffsetMs) : req.DurationMs,
            EomMs = Math.Max(0, req.DurationMs - (req.Transition?.VtFadeOutMs ?? 300)),
            FadeInMs = req.Transition?.VtFadeInMs ?? 100,
            FadeOutMs = req.Transition?.VtFadeOutMs ?? 300,
            DistributionStatus = distMsg
        };

        await UpsertMediaItemAsync(savedMedia, ct);

        string nowIso = DateTime.UtcNow.ToString("O");
        await _writeLock.WaitAsync(ct);
        try
        {
            await using var conn = OpenConnection();
            await using var tx = conn.BeginTransaction();

            await using (var cmd = conn.CreateCommand())
            {
                cmd.Transaction = tx;
                cmd.CommandText = @"
                    INSERT INTO voice_track_sessions (
                        id, playlist_entry_id, playlist_name, station_name, title,
                        previous_media_id, following_media_id, active_media_id, active_file_path,
                        duration_ms, active_version_number, state, destination_station,
                        is_distribution_overridden, distribution_override_reason,
                        distribution_status, distribution_message, recorded_by, created_at, updated_at
                    ) VALUES (
                        $id, $peid, $pname, $sname, $title,
                        $prev, $next, $amid, $apath,
                        $dur, $ver, $state, $dest,
                        $ovr, $reason, $dstat, $dmsg, $by, $now, $now
                    )
                    ON CONFLICT(playlist_entry_id) DO UPDATE SET
                        playlist_name = excluded.playlist_name,
                        station_name = excluded.station_name,
                        title = excluded.title,
                        previous_media_id = excluded.previous_media_id,
                        following_media_id = excluded.following_media_id,
                        active_media_id = excluded.active_media_id,
                        active_file_path = excluded.active_file_path,
                        duration_ms = excluded.duration_ms,
                        active_version_number = excluded.active_version_number,
                        state = excluded.state,
                        destination_station = excluded.destination_station,
                        is_distribution_overridden = excluded.is_distribution_overridden,
                        distribution_override_reason = excluded.distribution_override_reason,
                        distribution_status = excluded.distribution_status,
                        distribution_message = excluded.distribution_message,
                        recorded_by = excluded.recorded_by,
                        updated_at = excluded.updated_at;
                ";
                cmd.Parameters.AddWithValue("$id", sessionId);
                cmd.Parameters.AddWithValue("$peid", req.PlaylistEntryId);
                cmd.Parameters.AddWithValue("$pname", req.PlaylistName);
                cmd.Parameters.AddWithValue("$sname", stationName);
                cmd.Parameters.AddWithValue("$title", title);
                cmd.Parameters.AddWithValue("$prev", (object?)req.PreviousMediaId ?? DBNull.Value);
                cmd.Parameters.AddWithValue("$next", (object?)req.FollowingMediaId ?? DBNull.Value);
                cmd.Parameters.AddWithValue("$amid", mediaId);
                cmd.Parameters.AddWithValue("$apath", destPath);
                cmd.Parameters.AddWithValue("$dur", req.DurationMs);
                cmd.Parameters.AddWithValue("$ver", nextVersion);
                cmd.Parameters.AddWithValue("$state", (int)VoiceTrackSessionState.Saved);
                cmd.Parameters.AddWithValue("$dest", destStation);
                cmd.Parameters.AddWithValue("$ovr", req.IsDistributionOverridden ? 1 : 0);
                cmd.Parameters.AddWithValue("$reason", req.DistributionOverrideReason ?? string.Empty);
                cmd.Parameters.AddWithValue("$dstat", (int)distStatus);
                cmd.Parameters.AddWithValue("$dmsg", distMsg);
                cmd.Parameters.AddWithValue("$by", req.OperatedBy);
                cmd.Parameters.AddWithValue("$now", nowIso);
                await cmd.ExecuteNonQueryAsync(ct);
            }

            await using (var deact = conn.CreateCommand())
            {
                deact.Transaction = tx;
                deact.CommandText = "UPDATE voice_track_versions SET is_active = 0 WHERE session_id = $sid;";
                deact.Parameters.AddWithValue("$sid", sessionId);
                await deact.ExecuteNonQueryAsync(ct);
            }

            await using (var vcmd = conn.CreateCommand())
            {
                vcmd.Transaction = tx;
                vcmd.CommandText = @"
                    INSERT INTO voice_track_versions (id, session_id, version_number, media_id, file_path, duration_ms, recorded_by, recorded_at_utc, is_active, notes)
                    VALUES ($id, $sid, $ver, $mid, $path, $dur, $by, $now, 1, $notes);
                ";
                vcmd.Parameters.AddWithValue("$id", Guid.NewGuid().ToString("N"));
                vcmd.Parameters.AddWithValue("$sid", sessionId);
                vcmd.Parameters.AddWithValue("$ver", nextVersion);
                vcmd.Parameters.AddWithValue("$mid", mediaId);
                vcmd.Parameters.AddWithValue("$path", destPath);
                vcmd.Parameters.AddWithValue("$dur", req.DurationMs);
                vcmd.Parameters.AddWithValue("$by", req.OperatedBy);
                vcmd.Parameters.AddWithValue("$now", nowIso);
                vcmd.Parameters.AddWithValue("$notes", req.Notes ?? string.Empty);
                await vcmd.ExecuteNonQueryAsync(ct);
            }

            var tr = req.Transition ?? new VoiceTrackTransitionDto { SessionId = sessionId, VtEndOffsetMs = req.DurationMs };
            await using (var tcmd = conn.CreateCommand())
            {
                tcmd.Transaction = tx;
                tcmd.CommandText = @"
                    INSERT INTO voice_track_transitions (
                        id, session_id, vt_start_offset_ms, vt_end_offset_ms,
                        prev_to_vt_overlap_ms, vt_to_next_overlap_ms,
                        vt_fade_in_ms, vt_fade_out_ms, prev_fade_out_ms, next_fade_in_ms, updated_at
                    ) VALUES (
                        $id, $sid, $vs, $ve, $p2v, $v2n, $vfi, $vfo, $pfo, $nfi, $now
                    )
                    ON CONFLICT(session_id) DO UPDATE SET
                        vt_start_offset_ms = excluded.vt_start_offset_ms,
                        vt_end_offset_ms = excluded.vt_end_offset_ms,
                        prev_to_vt_overlap_ms = excluded.prev_to_vt_overlap_ms,
                        vt_to_next_overlap_ms = excluded.vt_to_next_overlap_ms,
                        vt_fade_in_ms = excluded.vt_fade_in_ms,
                        vt_fade_out_ms = excluded.vt_fade_out_ms,
                        prev_fade_out_ms = excluded.prev_fade_out_ms,
                        next_fade_in_ms = excluded.next_fade_in_ms,
                        updated_at = excluded.updated_at;
                ";
                tcmd.Parameters.AddWithValue("$id", string.IsNullOrWhiteSpace(tr.Id) ? Guid.NewGuid().ToString("N") : tr.Id);
                tcmd.Parameters.AddWithValue("$sid", sessionId);
                tcmd.Parameters.AddWithValue("$vs", tr.VtStartOffsetMs);
                tcmd.Parameters.AddWithValue("$ve", tr.VtEndOffsetMs > 0 ? tr.VtEndOffsetMs : req.DurationMs);
                tcmd.Parameters.AddWithValue("$p2v", tr.PrevToVtOverlapMs);
                tcmd.Parameters.AddWithValue("$v2n", tr.VtToNextOverlapMs);
                tcmd.Parameters.AddWithValue("$vfi", tr.VtFadeInMs);
                tcmd.Parameters.AddWithValue("$vfo", tr.VtFadeOutMs);
                tcmd.Parameters.AddWithValue("$pfo", tr.PrevFadeOutMs);
                tcmd.Parameters.AddWithValue("$nfi", tr.NextFadeInMs);
                tcmd.Parameters.AddWithValue("$now", nowIso);
                await tcmd.ExecuteNonQueryAsync(ct);
            }

            await tx.CommitAsync(ct);
        }
        finally
        {
            _writeLock.Release();
        }

        await RecordActivityLogAsync(req.OperatedBy, req.Role.ToString(), "VOICE_TRACK_SAVE", $"Saved Voice Track '{title}' v{nextVersion} ({req.DurationMs} ms) for entry {req.PlaylistEntryId} — {distMsg}", "VoiceTracker", sessionId, ct);
        if (req.IsDistributionOverridden)
        {
            await RecordActivityLogAsync(req.OperatedBy, req.Role.ToString(), "VOICE_TRACK_DISTRIBUTION_OVERRIDE", $"Distribution overridden to '{destStation}' (Reason: {req.DistributionOverrideReason})", "VoiceTracker", sessionId, ct);
        }

        var reloaded = await GetVoiceTrackSessionByPlaylistEntryAsync(req.PlaylistEntryId, ct);
        return new SaveVoiceTrackResponseDto
        {
            Ok = true,
            Message = "Successfully saved VT entry.",
            Session = reloaded,
            SavedMedia = savedMedia
        };
    }

    public async Task<(bool Ok, string Message)> UpdateVoiceTrackDistributionAsync(
        string sessionId,
        string destinationStation,
        bool isOverride,
        string reason,
        string operatedBy = "STUDIO_OP",
        UserRole role = UserRole.Administrator,
        CancellationToken ct = default)
    {
        if (role is not (UserRole.Administrator or UserRole.StationManager or UserRole.TrafficOperator or UserRole.TechnicalOperator))
            return (false, "Permission denied: only authorized staff can override voice-track distribution.");

        string dest = string.IsNullOrWhiteSpace(destinationStation) ? "Krystal 99.5 FM" : destinationStation.Trim();
        var distStatus = isOverride ? VoiceTrackDistributionStatus.RequiresAttention : VoiceTrackDistributionStatus.Distributed;
        string distMsg = isOverride
            ? $"Distribution override set to '{dest}' (remote multi-station replication server not configured; local copy ready)"
            : $"Distributed to default local station '{dest}'";

        await _writeLock.WaitAsync(ct);
        int rows;
        try
        {
            await using var conn = OpenConnection();
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = @"
                UPDATE voice_track_sessions
                SET destination_station = $dest,
                    is_distribution_overridden = $ovr,
                    distribution_override_reason = $reason,
                    distribution_status = $stat,
                    distribution_message = $msg,
                    updated_at = $now
                WHERE id = $sid;
            ";
            cmd.Parameters.AddWithValue("$dest", dest);
            cmd.Parameters.AddWithValue("$ovr", isOverride ? 1 : 0);
            cmd.Parameters.AddWithValue("$reason", reason ?? string.Empty);
            cmd.Parameters.AddWithValue("$stat", (int)distStatus);
            cmd.Parameters.AddWithValue("$msg", distMsg);
            cmd.Parameters.AddWithValue("$now", DateTime.UtcNow.ToString("O"));
            cmd.Parameters.AddWithValue("$sid", sessionId);
            rows = await cmd.ExecuteNonQueryAsync(ct);
        }
        finally
        {
            _writeLock.Release();
        }

        if (rows == 0) return (false, "Voice-track session not found.");
        await RecordActivityLogAsync(operatedBy, role.ToString(), "VOICE_TRACK_DISTRIBUTION_UPDATE", $"Updated distribution for session {sessionId} to '{dest}' (Override={isOverride}; Reason='{reason}')", "VoiceTracker", sessionId, ct);
        return (true, distMsg);
    }

    // ================= FORMAT CLOCKS & MUSIC SCHEDULER =================

    public async Task<List<FormatClockDto>> GetFormatClocksAsync(CancellationToken ct = default)
    {
        await using var conn = OpenConnection();
        var clocks = new List<FormatClockDto>();

        await using (var cmd = conn.CreateCommand())
        {
            cmd.CommandText = "SELECT id, name, description, target_duration_minutes, artist_separation_minutes, title_separation_minutes, updated_at FROM format_clocks ORDER BY name ASC;";
            await using var r = await cmd.ExecuteReaderAsync(ct);
            while (await r.ReadAsync(ct))
            {
                clocks.Add(new FormatClockDto
                {
                    Id = r.GetString(0),
                    Name = r.GetString(1),
                    Description = r.GetString(2),
                    TargetDurationMinutes = r.GetInt32(3),
                    ArtistSeparationMinutes = r.GetInt32(4),
                    TitleSeparationMinutes = r.GetInt32(5),
                    UpdatedAtUtc = DateTime.TryParse(r.GetString(6), out var dt) ? dt : DateTime.UtcNow
                });
            }
        }

        if (clocks.Count == 0)
        {
            var defaultClock = new FormatClockDto
            {
                Id = "CLK-STANDARD-HOUR",
                Name = "Standard Music Hour",
                Description = "Station ID → Music → Sweeper → Music → Music → Jingle → Music → Voice Track → Music",
                TargetDurationMinutes = 60,
                ArtistSeparationMinutes = 60,
                TitleSeparationMinutes = 120,
                Slots = new List<FormatClockSlotDto>
                {
                    new() { SlotOrder = 1, CategoryId = (int)MediaCategoryType.StationIds, CategoryName = "Station IDs", SlotType = "Category", CrossfadeMs = 200 },
                    new() { SlotOrder = 2, CategoryId = (int)MediaCategoryType.Music, CategoryName = "Music", SlotType = "Category", CrossfadeMs = 1500 },
                    new() { SlotOrder = 3, CategoryId = (int)MediaCategoryType.Sweepers, CategoryName = "Sweepers", SlotType = "Category", CrossfadeMs = 300 },
                    new() { SlotOrder = 4, CategoryId = (int)MediaCategoryType.Music, CategoryName = "Music", SlotType = "Category", CrossfadeMs = 1500 },
                    new() { SlotOrder = 5, CategoryId = (int)MediaCategoryType.Music, CategoryName = "Music", SlotType = "Category", CrossfadeMs = 1500 },
                    new() { SlotOrder = 6, CategoryId = (int)MediaCategoryType.Jingles, CategoryName = "Jingles", SlotType = "Category", CrossfadeMs = 200 },
                    new() { SlotOrder = 7, CategoryId = (int)MediaCategoryType.Music, CategoryName = "Music", SlotType = "Category", CrossfadeMs = 1500 },
                    new() { SlotOrder = 8, CategoryId = (int)MediaCategoryType.VoiceTracks, CategoryName = "Voice Tracks", SlotType = "VoiceTrack", CrossfadeMs = 1200 },
                    new() { SlotOrder = 9, CategoryId = (int)MediaCategoryType.Music, CategoryName = "Music", SlotType = "Category", CrossfadeMs = 1500 }
                }
            };
            await SaveFormatClockAsync(defaultClock, "SYSTEM", ct);
            clocks.Add(defaultClock);
            return clocks;
        }

        foreach (var clk in clocks)
        {
            await using var scmd = conn.CreateCommand();
            scmd.CommandText = "SELECT id, clock_id, slot_order, category_id, category_name, slot_type, crossfade_ms FROM format_clock_slots WHERE clock_id = $cid ORDER BY slot_order ASC;";
            scmd.Parameters.AddWithValue("$cid", clk.Id);
            await using var sr = await scmd.ExecuteReaderAsync(ct);
            while (await sr.ReadAsync(ct))
            {
                clk.Slots.Add(new FormatClockSlotDto
                {
                    Id = sr.GetString(0),
                    ClockId = sr.GetString(1),
                    SlotOrder = sr.GetInt32(2),
                    CategoryId = sr.GetInt32(3),
                    CategoryName = sr.GetString(4),
                    SlotType = sr.GetString(5),
                    CrossfadeMs = sr.GetInt32(6)
                });
            }
        }

        return clocks;
    }

    public async Task SaveFormatClockAsync(FormatClockDto clock, string operatedBy = "STUDIO_OP", CancellationToken ct = default)
    {
        string nowIso = DateTime.UtcNow.ToString("O");
        await _writeLock.WaitAsync(ct);
        try
        {
            await using var conn = OpenConnection();
            await using var tx = conn.BeginTransaction();

            await using (var cmd = conn.CreateCommand())
            {
                cmd.Transaction = tx;
                cmd.CommandText = @"
                    INSERT INTO format_clocks (id, name, description, target_duration_minutes, artist_separation_minutes, title_separation_minutes, updated_at)
                    VALUES ($id, $name, $desc, $dur, $asep, $tsep, $now)
                    ON CONFLICT(id) DO UPDATE SET
                        name = excluded.name,
                        description = excluded.description,
                        target_duration_minutes = excluded.target_duration_minutes,
                        artist_separation_minutes = excluded.artist_separation_minutes,
                        title_separation_minutes = excluded.title_separation_minutes,
                        updated_at = excluded.updated_at;
                ";
                cmd.Parameters.AddWithValue("$id", clock.Id);
                cmd.Parameters.AddWithValue("$name", clock.Name);
                cmd.Parameters.AddWithValue("$desc", clock.Description ?? string.Empty);
                cmd.Parameters.AddWithValue("$dur", Math.Clamp(clock.TargetDurationMinutes, 10, 240));
                cmd.Parameters.AddWithValue("$asep", Math.Clamp(clock.ArtistSeparationMinutes, 0, 1440));
                cmd.Parameters.AddWithValue("$tsep", Math.Clamp(clock.TitleSeparationMinutes, 0, 1440));
                cmd.Parameters.AddWithValue("$now", nowIso);
                await cmd.ExecuteNonQueryAsync(ct);
            }

            await using (var del = conn.CreateCommand())
            {
                del.Transaction = tx;
                del.CommandText = "DELETE FROM format_clock_slots WHERE clock_id = $cid;";
                del.Parameters.AddWithValue("$cid", clock.Id);
                await del.ExecuteNonQueryAsync(ct);
            }

            for (int i = 0; i < clock.Slots.Count; i++)
            {
                var s = clock.Slots[i];
                await using var ins = conn.CreateCommand();
                ins.Transaction = tx;
                ins.CommandText = @"
                    INSERT INTO format_clock_slots (id, clock_id, slot_order, category_id, category_name, slot_type, crossfade_ms)
                    VALUES ($id, $cid, $ord, $catId, $catName, $stype, $cf);
                ";
                ins.Parameters.AddWithValue("$id", string.IsNullOrWhiteSpace(s.Id) ? Guid.NewGuid().ToString("N") : s.Id);
                ins.Parameters.AddWithValue("$cid", clock.Id);
                ins.Parameters.AddWithValue("$ord", i + 1);
                ins.Parameters.AddWithValue("$catId", s.CategoryId);
                ins.Parameters.AddWithValue("$catName", s.CategoryName);
                ins.Parameters.AddWithValue("$stype", s.SlotType);
                ins.Parameters.AddWithValue("$cf", Math.Clamp(s.CrossfadeMs, 0, 10000));
                await ins.ExecuteNonQueryAsync(ct);
            }

            await tx.CommitAsync(ct);
        }
        finally
        {
            _writeLock.Release();
        }

        await RecordActivityLogAsync(operatedBy, "Operator", "FORMAT_CLOCK_SAVE", $"Saved Format Clock '{clock.Name}' ({clock.Slots.Count} slots, ArtistSep={clock.ArtistSeparationMinutes}m, TitleSep={clock.TitleSeparationMinutes}m)", "Scheduler", clock.Id, ct);
    }

    public async Task DeleteFormatClockAsync(string clockId, string operatedBy = "STUDIO_OP", CancellationToken ct = default)
    {
        await _writeLock.WaitAsync(ct);
        try
        {
            await using var conn = OpenConnection();
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = "DELETE FROM format_clocks WHERE id = $id;";
            cmd.Parameters.AddWithValue("$id", clockId);
            await cmd.ExecuteNonQueryAsync(ct);
        }
        finally
        {
            _writeLock.Release();
        }
        await RecordActivityLogAsync(operatedBy, "Operator", "FORMAT_CLOCK_DELETE", $"Deleted Format Clock {clockId}", "Scheduler", clockId, ct);
    }

    public async Task<List<string>> DeleteScheduleAsync(string scheduleId, string operatedBy = "STUDIO_OP", CancellationToken ct = default)
    {
        var removedQueueIds = new List<string>();
        await _writeLock.WaitAsync(ct);
        try
        {
            await using var conn = OpenConnection();
            await using var tx = conn.BeginTransaction();

            var qRemoved = await DeleteQueueEntriesForScheduleCoreAsync(conn, tx, scheduleId, null, ct);
            removedQueueIds.AddRange(qRemoved);
            if (qRemoved.Count > 0)
            {
                await RenumberQueuePositionsCoreAsync(conn, tx, ct);
            }

            await using var cmd = conn.CreateCommand();
            cmd.Transaction = tx;
            cmd.CommandText = "DELETE FROM schedules WHERE id = $id;";
            cmd.Parameters.AddWithValue("$id", scheduleId);
            await cmd.ExecuteNonQueryAsync(ct);

            await InsertActivityLogCoreAsync(
                conn, tx, operatedBy, "Operator", "SCHEDULE_DELETE",
                $"Deleted schedule {scheduleId}" + (qRemoved.Count > 0 ? $" (removed {qRemoved.Count} queued entry)" : string.Empty),
                "Schedule", scheduleId, ct);

            long committedVersion = await AdvanceRundownVersionCoreAsync(conn, tx, operatedBy, ct);
            await tx.CommitAsync(ct);
            LastCommittedRundownVersion = committedVersion;
        }
        finally
        {
            _writeLock.Release();
        }
        return removedQueueIds;
    }

    public async Task SetMediaMissingFlagAsync(string mediaId, bool isMissing, CancellationToken ct = default)
    {
        await _writeLock.WaitAsync(ct);
        try
        {
            await using var conn = OpenConnection();
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = "UPDATE media_files SET is_missing = $missing, updated_at = $now WHERE id = $id;";
            cmd.Parameters.AddWithValue("$missing", isMissing ? 1 : 0);
            cmd.Parameters.AddWithValue("$now", DateTime.UtcNow.ToString("O"));
            cmd.Parameters.AddWithValue("$id", mediaId);
            await cmd.ExecuteNonQueryAsync(ct);
        }
        finally
        {
            _writeLock.Release();
        }
    }

    /// <summary>
    /// Removes duplicate media_files rows sharing the same file_path (case-insensitive),
    /// safely re-pointing all playlist_items, playback_queue, cart_wall_items, schedules,
    /// schedule_events, and rotator_members references to the canonical surviving media_id.
    /// </summary>
    public async Task<int> DeduplicateMediaLibraryAsync(CancellationToken ct = default)
    {
        int removed = 0;
        await _writeLock.WaitAsync(ct);
        try
        {
            await using var conn = OpenConnection();
            var rows = new List<(string Id, string FilePath, string Title)>();
            await using (var cmd = conn.CreateCommand())
            {
                cmd.CommandText = "SELECT id, file_path, title FROM media_files WHERE file_path IS NOT NULL AND TRIM(file_path) <> '' AND LOWER(file_path) NOT LIKE 'rotator://%' ORDER BY created_at ASC, id ASC;";
                await using var r = await cmd.ExecuteReaderAsync(ct);
                while (await r.ReadAsync(ct))
                {
                    rows.Add((r.GetString(0), r.GetString(1), r.IsDBNull(2) ? "" : r.GetString(2)));
                }
            }

            var canonicalByPath = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            var duplicates = new List<(string DupId, string KeepId)>();
            foreach (var (id, path, title) in rows)
            {
                string key = $"{path.Trim()}|{title.Trim()}";
                if (!canonicalByPath.TryGetValue(key, out string? keepId))
                    canonicalByPath[key] = id;
                else
                    duplicates.Add((id, keepId));
            }

            if (duplicates.Count == 0) return 0;

            await using var tx = conn.BeginTransaction();
            foreach (var (dupId, keepId) in duplicates)
            {
                string[] refUpdates =
                {
                    "UPDATE playlist_items SET media_id = $keep WHERE media_id = $dup;",
                    "UPDATE playback_queue SET media_id = $keep WHERE media_id = $dup;",
                    "UPDATE cart_wall_items SET media_id = $keep WHERE media_id = $dup;",
                    "UPDATE schedules SET media_id = $keep WHERE media_id = $dup;",
                    "UPDATE schedule_events SET media_id = $keep WHERE media_id = $dup;",
                    "UPDATE rotator_members SET member_media_id = $keep WHERE member_media_id = $dup;"
                };
                foreach (string sql in refUpdates)
                {
                    await using var ucmd = conn.CreateCommand();
                    ucmd.Transaction = tx;
                    ucmd.CommandText = sql;
                    ucmd.Parameters.AddWithValue("$keep", keepId);
                    ucmd.Parameters.AddWithValue("$dup", dupId);
                    await ucmd.ExecuteNonQueryAsync(ct);
                }

                await using var dcmd = conn.CreateCommand();
                dcmd.Transaction = tx;
                dcmd.CommandText = "DELETE FROM media_files WHERE id = $dup;";
                dcmd.Parameters.AddWithValue("$dup", dupId);
                removed += await dcmd.ExecuteNonQueryAsync(ct);
            }

            // Also remove duplicate rows in playback_queue that now point to the exact same media_id back-to-back or repeatedly
            await tx.CommitAsync(ct);
        }
        finally
        {
            _writeLock.Release();
        }

        if (removed > 0)
        {
            await RecordActivityLogAsync("SYSTEM", "Maintenance", "MEDIA_DEDUPLICATE", $"Removed {removed} duplicate media library record(s) and consolidated references.", "Media", "", ct);
        }
        return removed;
    }
}

