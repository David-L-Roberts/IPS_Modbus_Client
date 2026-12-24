# Design TimescaleDB schema, Session lifecycle, and history filtering

Type: grilling
Status: resolved
Blocked by: 03, 04

## Question

Building on [Research TimescaleDB 2.x, Npgsql 8, and Grafana time-series patterns](03-research-timescaledb-npgsql-grafana-patterns.md) and [Define Tag Mapping CSV schema, addressing, scaling, and validation](04-tag-mapping-csv-and-addressing.md), decide:

- **Session lifecycle**: `SessionId` type/generation, behavior when the same `session_name` is executed multiple times (new `SessionId` sharing `session_name` vs resume vs reject), and Session metadata persisted (timestamps, manifest snapshot/hash, Target Servers, CLI version).
- **Database connection configuration**: Exact schema/precedence across CLI flags, DB config file, and environment variables (keeping secrets out of `session_manifest.jsonc`).
- **TimescaleDB schema & bootstrap**: Exact tables, hypertables, columns, types (preserving precision for `INT64`/`UINT64`, representing `BOOL`, `HEX16`/`HEX32`, bad-quality/comms-loss markers, and optional write-audit records), indexes, and automatic vs explicit schema migration/bootstrap.
- **Tag history filtering semantics**: Exact behavior of `OnChange`, `EveryPoll`, `None`, `HistoryDeadband` (raw vs scaled, `>=` vs `>`, deadband `0`), `HistoryMinSampleTimeMs`, `HistoryMaxSampleTimeMs`, first-read logging, and state reset on disconnect/reconnect.
- **Grafana verification queries**: Concrete reference SQL queries for single-session, multi-session, and all-session timeseries and table panels.

## Answer

Resolved through grilling rounds 1–2; vocabulary updated in [GLOSSARY.md](../../../GLOSSARY.md) and architectural trade-offs recorded in [ADR 0001](../../../docs/adr/0001-timescaledb-hypertable-schema-and-deletion.md).

### 1. Session Lifecycle and Metadata
- **`SessionId` generation**: Client-generated time-ordered `UUID` (`UUIDv7`) created at Session start before any database round-trip (enabling offline outage buffering to stamp `session_id` immediately).
- **Repeated `session_name` executions**: Always create a **new** Session with a fresh `session_id` sharing the same `session_name`. Runs are never silently merged or rejected; Grafana filters a single run by `session_id` or compares multiple runs by `session_name`.
- **Persisted Session metadata (`sessions`)**: `session_id UUID PRIMARY KEY`, `session_name TEXT NOT NULL`, `started_at TIMESTAMPTZ NOT NULL`, `ended_at TIMESTAMPTZ NULL`, `status TEXT NOT NULL` (`'running'`, `'completed'`, `'failed'`), `cli_version TEXT NOT NULL`, `host_name TEXT NOT NULL`, `manifest_sha256 TEXT NOT NULL` (SHA-256 hex digest of the compact comment-stripped UTF-8 manifest JSON), `manifest_json JSONB NOT NULL` (comment-stripped compact strict RFC 8259 JSON, schema unchanged, comments remain in source file only; sanitized, never contains DB credentials).
- **Shutdown vs crash state**: Graceful completion or `Ctrl+C`/`SIGTERM` updates `ended_at = now()` and `status = 'completed'` (or `'failed'` on fatal error). Abrupt process termination (`SIGKILL` / power loss) leaves `status = 'running'` and `ended_at IS NULL` (no background heartbeat updater or orphan-session reaper).

### 2. Database Connection Configuration and Precedence
Database credentials are strictly excluded from `session_manifest.jsonc`. Configuration resolves across four layers in strict precedence (highest → lowest):
1. **CLI flags**: `--db-connection-string` OR discrete `--db-host`, `--db-port`, `--db-name`, `--db-user`, `--db-password`, `--db-ssl-mode` (plus `--db-config <path>`).
2. **`IPS_DB_*` environment variables**: `IPS_DB_CONNECTION_STRING` OR `IPS_DB_HOST`, `IPS_DB_PORT`, `IPS_DB_NAME`, `IPS_DB_USER`, `IPS_DB_PASSWORD`, `IPS_DB_SSL_MODE`.
3. **Standard libpq `PG*` environment variables**: `PGHOST`, `PGPORT`, `PGDATABASE`, `PGUSER`, `PGPASSWORD`, `PGSSLMODE`.
4. **JSONC DB config file (`--db-config <path>`)**: Parsed with the shared JSONC `System.Text.Json` options (`//`, `/* */`, trailing commas, `JsonUnmappedMemberHandling.Disallow`; extension-agnostic at runtime). Accepts either `connection_string` OR discrete `host`, `port` (default `5432`), `database`, `username`, `password`, `ssl_mode` (default `Prefer`), plus optional `connect_timeout_s`, `command_timeout_s`, and `max_pool_size`.

**Conflict, security, and no-DB rules**:
- Within the **same** layer, providing both a connection string and discrete fields fails validation. Across layers, a higher-precedence discrete field overrides the corresponding parameter from a lower-precedence connection string.
- Passwords and connection strings are always redacted in logs, diagnostics, and `sessions.manifest_json`.
- When **no** enabled Target Server has `enable_tag_history: true` with at least one Tag whose `HistoryMode != None` (and in standalone CLI modes such as `read`/`write`/`bench`), DB configuration is optional and no DB connection is opened. When history logging is active and no DB configuration is provided, fail fast at startup with a clear error.

### 3. TimescaleDB Schema, Precision, Quality, Audit, and Clean Deletion
- **`sessions`** (regular table): Stores Session metadata above, indexed on `(session_name, started_at DESC)` and `(started_at DESC)`.
- **`session_tags`** (regular table, per-Session immutable metadata snapshot):
  - Columns: `session_id UUID NOT NULL REFERENCES sessions(session_id) ON DELETE CASCADE`, `tag_id INTEGER NOT NULL` (client-assigned 1-based ordinal per Session), `tag_name TEXT NOT NULL`, `base_tag_name TEXT NOT NULL`, `target_server_name TEXT NOT NULL`, `address TEXT NOT NULL`, `data_type TEXT NOT NULL`, `endianness TEXT NOT NULL`, `scale_multiplier NUMERIC NOT NULL`, `scale_offset NUMERIC NOT NULL`, `units TEXT NULL`, `history_mode TEXT NOT NULL`, `description TEXT NULL`.
  - Keys & indexes: `PRIMARY KEY (session_id, tag_id)`, `UNIQUE (session_id, tag_name)`, and `CREATE INDEX idx_session_tags_tag_name ON session_tags (tag_name, session_id)` for fast cross-session Grafana overlays.
- **`tag_samples`** (TimescaleDB hypertable, **FK-free**):
  - Columns:
    - `time TIMESTAMPTZ NOT NULL` (acquisition timestamp in UTC)
    - `session_id UUID NOT NULL`
    - `tag_id INTEGER NOT NULL`
    - `quality SMALLINT NOT NULL` (`0 = Good`, `1 = BadTimeout`, `2 = BadDisconnected`, `3 = BadModbusException`, `4 = BadDecodeError`)
    - `quality_detail TEXT NULL` (e.g., Modbus exception name/code)
    - `value_double DOUBLE PRECISION NULL` (`FLOAT32`, `FLOAT64`)
    - `value_int BIGINT NULL` (`INT16`, `UINT16`, `INT32`, `UINT32`, `INT64`, `HEX16`, `HEX32` when unscaled)
    - `value_numeric NUMERIC NULL` (`UINT64` unscaled, and any integer-backed Tag with non-identity `decimal` scaling)
    - `value_bool BOOLEAN NULL` (`BOOL`)
  - Only the final engineering value is stored (pre-scale raw wire values are not duplicated). Bad-quality rows (`quality <> 0`) store `NULL` across all `value_*` columns and are emitted **transition-only** (once per affected Tag on Good→Bad or Bad-reason change, not repeated on every failed poll).
  - Hypertable & compression: `PRIMARY KEY (session_id, tag_id, time)`, `chunk_time_interval => INTERVAL '1 day'`, and best-effort columnar compression (`compress_segmentby = 'session_id, tag_id'`, `compress_orderby = 'time DESC'`, `compress_after => INTERVAL '7 days'`).
- **`tag_writes`** (regular PostgreSQL table for Write Audit Records):
  - Columns: `write_id UUID PRIMARY KEY` *(client-generated `UUIDv7`, refined in [Design database outage resilience, buffering, and replay](08-database-outage-resilience-and-buffering.md) for idempotent `ON CONFLICT (write_id) DO NOTHING` outage replay)*, `time TIMESTAMPTZ NOT NULL`, `session_id UUID NOT NULL`, `tag_id INTEGER NOT NULL`, `requested_value TEXT NOT NULL`, `function_code SMALLINT NOT NULL`, `verified BOOLEAN NULL`, `succeeded BOOLEAN NOT NULL`, `error_detail TEXT NULL`.
  - Constraints & indexes: `FOREIGN KEY (session_id, tag_id) REFERENCES session_tags(session_id, tag_id) ON DELETE CASCADE`, indexed on `(session_id, time DESC)` and `(session_id, tag_id, time DESC)`.
- **`v_tag_samples`** (read-only Grafana convenience view):
  - Joins `tag_samples`, `sessions`, and `session_tags`, exposing `time`, `session_id`, `session_name`, `tag_id`, `tag_name`, `target_server_name`, `data_type`, `units`, `quality`, `quality_detail`, `value_double`, `value_int`, `value_numeric`, `value_bool`, and `COALESCE(value_double, value_int::double precision, value_numeric::double precision, value_bool::integer::double precision) AS numeric_value`.
- **Clean Session deletion (`delete_session(p_session_id UUID)`)**:
  - Migration-provisioned SQL function (exposed via `ipsModbusClient db delete-session <session-id>`) that atomically executes `DELETE FROM tag_samples WHERE session_id = p_session_id` (targeting `compress_segmentby = 'session_id, tag_id'` cleanly without PostgreSQL RI generic-plan decompression pitfalls) followed by `DELETE FROM sessions WHERE session_id = p_session_id` (cascading via `ON DELETE CASCADE` to `session_tags` and `tag_writes`), returning deleted row counts.

### 4. Schema Bootstrap and Migrations
- Use **DbUp (`dbup-postgresql`)** with versioned embedded SQL scripts (`.WithTransactionPerScript()`), compatible with `PublishSingleFile=true` (no trimming).
- Run migrations **automatically at startup** whenever DB logging is active; provide `--no-auto-migrate` for DBA-managed environments and an explicit `ipsModbusClient db init` subcommand.
- Wrap TimescaleDB compression setup (`ALTER TABLE tag_samples SET (timescaledb.compress, ...)` and `add_compression_policy`) in a best-effort `DO $$ ... EXCEPTION ... END $$;` block so Apache-only TimescaleDB builds without compression succeed with a logged warning.

### 5. Tag History Filtering Runtime Semantics
Building on the CSV rules from [Define Tag Mapping CSV schema, addressing, scaling, and validation](04-tag-mapping-csv-and-addressing.md):
1. **`enable_tag_history` override**: `false` disables DB logging for all Tags on that Target Server; `true` obeys each Tag's CSV `HistoryMode` (does **not** force `None` Tags to log).
2. **First read**: The first Good read of a Tag in a Session always logs immediately to establish the `OnChange` baseline (`lastLoggedValue`, `lastLoggedTime`).
3. **`HistoryMinSampleTimeMs` & `HistoryMaxSampleTimeMs` interaction (`OnChange`)**: Suppress logging while `elapsed < HistoryMinSampleTimeMs`; once `elapsed >= HistoryMinSampleTimeMs`, compare `current` against `lastLoggedValue` (not suppressed intermediate polls) using the scaled `HistoryDeadband` rule. If still within deadband when `elapsed >= HistoryMaxSampleTimeMs`, force a heartbeat log and reset `lastLoggedTime`.
4. **Disconnect / Bad-quality baseline reset**: Any transition to a Bad quality state clears the Tag's `OnChange` baseline so the first Good read after recovery always logs immediately (bypassing `HistoryMinSampleTimeMs` and `HistoryDeadband`).
5. **`NaN` & non-numeric `OnChange`**: For `FLOAT32`/`FLOAT64`, treat `NaN` → `NaN` as unchanged and finite ↔ `NaN` as a change; for `BOOL`, `HEX16`, and `HEX32`, log on any `!=` change (ignoring `HistoryDeadband` if populated).

### 6. Grafana Reference Verification Queries
All queries target `v_tag_samples` / `tag_writes` using native `TIMESTAMPTZ` and Grafana's PostgreSQL macros:

1. **Template variables** (Multi-value + Include All with Custom All value `'__all__'`):
   - `$session_id`:
     ```sql
     SELECT
       session_id::text AS __value,
       session_name || ' (' || to_char(started_at AT TIME ZONE 'UTC', 'YYYY-MM-DD HH24:MI:SS') || 'Z)' AS __text
     FROM sessions
     ORDER BY started_at DESC;
     ```
   - `$tag_name`:
     ```sql
     SELECT DISTINCT tag_name
     FROM session_tags
     WHERE ('__all__' = ANY(ARRAY[$session_id]::text[])
        OR session_id::text = ANY(ARRAY[$session_id]::text[]))
     ORDER BY tag_name;
     ```

2. **Single-session Time Series panel**:
   ```sql
   SELECT
     $__timeGroupAlias(time, $__interval),
     tag_name AS metric,
     AVG(numeric_value) AS value
   FROM v_tag_samples
   WHERE $__timeFilter(time)
     AND session_id = '$session_id'::uuid
     AND ('__all__' = ANY(ARRAY[$tag_name]::text[]) OR tag_name = ANY(ARRAY[$tag_name]::text[]))
     AND quality = 0
   GROUP BY 1, 2
   ORDER BY 1, 2;
   ```

3. **Multi-session / All-session Time Series panel**:
   ```sql
   SELECT
     $__timeGroupAlias(time, $__interval),
     session_name || ' / ' || tag_name AS metric,
     AVG(numeric_value) AS value
   FROM v_tag_samples
   WHERE $__timeFilter(time)
     AND ('__all__' = ANY(ARRAY[$session_id]::text[]) OR session_id::text = ANY(ARRAY[$session_id]::text[]))
     AND ('__all__' = ANY(ARRAY[$tag_name]::text[]) OR tag_name = ANY(ARRAY[$tag_name]::text[]))
     AND quality = 0
   GROUP BY 1, 2
   ORDER BY 1, 2;
   ```

4. **Table / Latest exact values panel** (preserves exact `INT64`/`UINT64`/`NUMERIC` text and uppercase `0x` hex):
   ```sql
   SELECT DISTINCT ON (session_id, tag_id)
     time,
     session_name,
     tag_name,
     CASE
       WHEN data_type = 'HEX16' AND value_int IS NOT NULL THEN '0x' || UPPER(LPAD(TO_HEX(value_int), 4, '0'))
       WHEN data_type = 'HEX32' AND value_int IS NOT NULL THEN '0x' || UPPER(LPAD(TO_HEX(value_int), 8, '0'))
       ELSE COALESCE(value_int::text, value_numeric::text, value_double::text, value_bool::text)
     END AS exact_value,
     units,
     quality,
     quality_detail
   FROM v_tag_samples
   WHERE $__timeFilter(time)
     AND ('__all__' = ANY(ARRAY[$session_id]::text[]) OR session_id::text = ANY(ARRAY[$session_id]::text[]))
     AND ('__all__' = ANY(ARRAY[$tag_name]::text[]) OR tag_name = ANY(ARRAY[$tag_name]::text[]))
   ORDER BY session_id, tag_id, time DESC;
   ```

5. **Annotation queries** (comms-loss / Bad-quality transitions and commissioning writes):
   ```sql
   -- Bad-quality / comms-loss annotations
   SELECT
     time,
     tag_name || ': quality=' || quality || COALESCE(' (' || quality_detail || ')', '') AS text,
     session_name AS tags
   FROM v_tag_samples
   WHERE $__timeFilter(time)
     AND ('__all__' = ANY(ARRAY[$session_id]::text[]) OR session_id::text = ANY(ARRAY[$session_id]::text[]))
     AND quality <> 0
   ORDER BY time;

   -- Commissioning write annotations
   SELECT
     w.time,
     t.tag_name || ' = ' || w.requested_value || ' (FC 0x' || UPPER(LPAD(TO_HEX(w.function_code::int), 2, '0')) || ', ok=' || w.succeeded || ')' AS text,
     s.session_name AS tags
   FROM tag_writes w
   JOIN sessions s ON s.session_id = w.session_id
   JOIN session_tags t ON t.session_id = w.session_id AND t.tag_id = w.tag_id
   WHERE $__timeFilter(w.time)
     AND ('__all__' = ANY(ARRAY[$session_id]::text[]) OR w.session_id::text = ANY(ARRAY[$session_id]::text[]))
   ORDER BY w.time;
   ```
