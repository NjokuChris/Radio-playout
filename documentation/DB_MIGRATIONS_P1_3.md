# Krystal Playout — P1.3 Versioned Database Migrations & Rollback Guide

## Overview

Phase `P1.3` replaces ad-hoc additive `ALTER TABLE` swallowing with a versioned, backward-compatible migration runner in `PlayoutRepository.InitializeDatabaseAsync`, backed by:

- **`schema_migrations` ledger table** (`version`, `name`, `applied_at_utc`, `notes`)
- **`PRAGMA user_version = 3`**
- **Automatic pre-migration SQLite WAL online hot backup** prior to applying any pending schema upgrade on an existing studio database.

---

## Pre-Migration Automated Backup

Before opening the migration transaction inside `PlayoutRepository.InitializeDatabaseAsync`:

1. Inspect whether `media_files` already exists in the SQLite file (`hadExistingSchema`).
2. Read the highest applied version from `schema_migrations` (`0` if `schema_migrations` does not exist yet).
3. If `hadExistingSchema && priorAppliedVersion < CurrentSchemaVersion`:
   - Invoke `BackupDatabaseCoreAsync(conn, backupPath)` using `Microsoft.Data.Sqlite`'s native `SqliteConnection.BackupDatabase(...)` API (safe under WAL mode, captures all committed WAL frames cleanly).
   - Output file path: `<DatabaseDirectory>\Backups\krystal_playout_pre_migration_v{priorAppliedVersion}_to_v{CurrentSchemaVersion}_{yyyyMMdd_HHmmss}.db`
   - Recorded on `PlayoutRepository.LastPreMigrationBackupPath`.

---

## Versioned Migration Sequence

### Migration v1 — `001_baseline_media_and_cartwall_columns`
Checks `PRAGMA table_info(media_files)` and `PRAGMA table_info(cart_wall_items)` before issuing additive `ALTER TABLE ... ADD COLUMN` statements (preserving all existing studio rows and legacy databases):

- `media_files`: `product_name`, `description`, `keywords`, `release_year`, `stop_date_utc`, `fade_in_ms`, `fade_out_ms`, `asset_type`, `start_date_utc`, `eom_ms`, `hourly_restrictions_json`, `station_associations_json`, `distribution_status`, `custom_fields_json`, `play_count`, `last_played_utc`
- `cart_wall_items`: `display_label_2`, `display_label_3`, `display_label_4`, `text_color_hex`, `font_size`, `action_type`, `action_target`, `output_route`, `fade_out_ms`

### Migration v2 — `002_playback_queue_vt_and_segue_fidelity`
Adds nullable/defaulted columns to `playback_queue` so Voice Track, SEG, fade, EOM, and copy flags survive Windows Service and desktop restarts cleanly while keeping pre-existing queue rows backward-compatible via `COALESCE(q.*, m.*)`:

```sql
ALTER TABLE playback_queue ADD COLUMN eom_ms INTEGER NULL;
ALTER TABLE playback_queue ADD COLUMN fade_in_ms INTEGER NULL;
ALTER TABLE playback_queue ADD COLUMN fade_out_ms INTEGER NULL;
ALTER TABLE playback_queue ADD COLUMN is_voice_track INTEGER NOT NULL DEFAULT 0;
ALTER TABLE playback_queue ADD COLUMN has_saved_voice_track INTEGER NOT NULL DEFAULT 0;
ALTER TABLE playback_queue ADD COLUMN voice_track_session_id TEXT NULL;
ALTER TABLE playback_queue ADD COLUMN voice_track_distribution_status TEXT NULL;
ALTER TABLE playback_queue ADD COLUMN linked_prev_media_id TEXT NULL;
ALTER TABLE playback_queue ADD COLUMN linked_next_media_id TEXT NULL;
ALTER TABLE playback_queue ADD COLUMN has_accepted_segue_edit INTEGER NOT NULL DEFAULT 0;
ALTER TABLE playback_queue ADD COLUMN has_accepted_media_edit INTEGER NOT NULL DEFAULT 0;
ALTER TABLE playback_queue ADD COLUMN is_copy INTEGER NOT NULL DEFAULT 0;
```

### Migration v3 — `003_operational_performance_indexes`
Creates non-destructive read/query indexes across high-volume operational tables:

```sql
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
```

---

## Rollback Procedures

### Option A — Full Snapshot Rollback (Recommended for Studio Upgrades)
1. Stop `KrystalPlayout.Service` cleanly (`Stop-Service KrystalPlayoutService` or API shutdown) and close desktop workstations.
2. Move `krystal_playout.db`, `krystal_playout.db-wal`, and `krystal_playout.db-shm` out of `C:\ProgramData\KrystalTechnologies\KrystalPlayout\` to a quarantine folder.
3. Restore the automatically generated pre-migration snapshot from `C:\ProgramData\KrystalTechnologies\KrystalPlayout\Backups\krystal_playout_pre_migration_v*.db` as `krystal_playout.db`.
4. Revert to the previous service/desktop binaries from `artifacts\_rollback\...` and restart `KrystalPlayout.Service`.

### Option B — Non-Destructive In-Place Downgrade (v3 → v2 / v1)
Because migrations v1–v3 only add columns (never drop/retype existing columns) and add `CREATE INDEX` indexes:
- **Reverting v3 indexes:**
  ```sql
  DROP INDEX IF EXISTS idx_media_files_file_path;
  DROP INDEX IF EXISTS idx_media_files_category;
  DROP INDEX IF EXISTS idx_playback_queue_position;
  DROP INDEX IF EXISTS idx_playback_queue_media_id;
  DROP INDEX IF EXISTS idx_playback_logs_started_at;
  DROP INDEX IF EXISTS idx_playback_logs_media_status;
  DROP INDEX IF EXISTS idx_playback_logs_schedule_event;
  DROP INDEX IF EXISTS idx_schedule_events_date_status;
  DROP INDEX IF EXISTS idx_schedule_events_sched_ts;
  DROP INDEX IF EXISTS idx_schedule_events_media;
  DROP INDEX IF EXISTS idx_sync_queue_status_retry;
  DROP INDEX IF EXISTS idx_activity_logs_created_at;
  DROP INDEX IF EXISTS idx_rotator_members_rotator;
  DROP INDEX IF EXISTS idx_rotator_members_member;
  DROP INDEX IF EXISTS idx_vt_versions_session;
  DELETE FROM schema_migrations WHERE version >= 3;
  PRAGMA user_version = 2;
  ```
- **Previous binary compatibility:** Older binaries only query explicit column lists and ignore extra additive columns in `playback_queue` / `media_files`.
