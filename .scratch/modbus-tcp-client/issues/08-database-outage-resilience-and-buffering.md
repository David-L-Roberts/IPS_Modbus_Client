# Design database outage resilience, buffering, and replay

Type: grilling
Status: resolved
Blocked by: 03, 05

## Question

Building on [Research TimescaleDB 2.x, Npgsql 8, and Grafana time-series patterns](03-research-timescaledb-npgsql-grafana-patterns.md) and [Design TimescaleDB schema, Session lifecycle, and history filtering](05-timescaledb-schema-session-and-history.md), resolve the `Database Connection Handling` `TODO`:

- Behavior when TimescaleDB is unreachable at startup vs drops mid-Session (continue Modbus polling vs fail-fast option).
- Buffering architecture: bounded in-memory queue vs local disk spool (e.g., SQLite / NDJSON WAL) vs hybrid memory + disk overflow; sizing limits, batch flush intervals, and full-buffer eviction policy (drop-oldest vs drop-newest vs pause).
- Reconnect backoff, replay ordering/throttling upon DB recovery, duplicate prevention/idempotency, graceful shutdown flush timeout (`SIGINT`/`SIGTERM`), and operator visibility (logs/warnings/metrics) while degraded.

## Answer

Resolved through grilling rounds 1–2; **Outage Spool** added to [GLOSSARY.md](../../../GLOSSARY.md), `tag_writes.write_id` refined in [Design TimescaleDB schema, Session lifecycle, and history filtering](05-timescaledb-schema-session-and-history.md), and buffering trade-offs recorded in [ADR 0003](../../../docs/adr/0003-hybrid-memory-and-ndjson-disk-spool.md).

### 1. Startup Unreachability vs. Mid-Session Outage
- **Startup (default fail-fast)**: When tag history is active and DB configuration is present, startup connects, runs DbUp migrations (unless `--no-auto-migrate` is set), and registers `sessions` + `session_tags`. If TimescaleDB is unreachable at startup, fail fast by default so misconfigured hosts, firewall rules, or stopped services surface immediately before a commissioning run begins.
- **Intentional offline startup (`--db-allow-offline-start`)**: An opt-in CLI flag (and DB config / `IPS_DB_*` option) allows starting in `Degraded` state on transient startup unreachability, immediately starting Modbus polling and buffering locally. Missing DB configuration (when history is active) and permanent auth/schema/privilege errors always fail fast at startup.
- **Mid-Session outages**: Any transient DB drop mid-Session never stops or stalls Modbus polling, live console output, or `--out` file logging; the DB writer transitions to `Degraded` and buffers data until recovery.

### 2. Hybrid Buffering Architecture and Local Outage Spool
- **Single dedicated background DB writer**: All Target Servers feed a single async DB writer loop owning one `NpgsqlDataSource` pool.
- **Live dual-trigger batching**: While `Healthy`, `Tag Samples` remain strictly in memory (zero disk I/O) and flush via `INSERT INTO tag_samples (...) SELECT * FROM unnest(...) ON CONFLICT (session_id, tag_id, time) DO NOTHING` whenever either `batch_size` (default `500` rows) or `flush_interval_ms` (default `1,000 ms`) is reached. `Write Audit Records` flush promptly on the same ordered writer pipeline.
- **Bounded in-memory queues**:
  - `Tag Samples`: default `10,000` samples (~2–3 MB RAM).
  - `Write Audit Records`: dedicated protected buffer of `1,000` records so high-rate `Tag Samples` can never evict commissioning write audits.
- **Bounded local NDJSON Outage Spool (`ISampleSpool` seam)**:
  - Activates only when the DB is `Degraded` and the in-memory queue reaches capacity (or during shutdown flush timeout).
  - **Default spool root**: `Path.Combine(AppContext.BaseDirectory, "spool")` — a `spool/` directory adjacent to the `ipsModbusClient` executable (`win-x64` and `linux-x64`, safe under `PublishSingleFile=true` without using `Assembly.Location`), overridable via `--db-spool-dir`, `IPS_DB_SPOOL_DIR`, or DB config `spool_dir`.
  - **Per-Session layout**: `<spool_dir>/<session_id>/` containing `session.json` (self-contained `sessions` + `session_tags` metadata snapshot carrying the comment-stripped `manifest_json` and `manifest_sha256`, updated with final `ended_at`/`status` on graceful shutdown) plus append-only numbered NDJSON segments (`samples-000001.ndjson`, `writes-000001.ndjson`). All Outage Spool files remain strict RFC 8259 JSON.
  - **Sizing & eviction**: `4 MB` max per segment (`spool_segment_mb`), `256 MB` total cap per Session (`spool_max_mb`; setting `0` disables disk spilling for memory-only mode). When `spool_max_mb` is reached, delete the oldest closed segment file (**drop-oldest**) and record its exact dropped row count.
  - **Local disk I/O fallback**: If writing to the spool directory fails (e.g., read-only executable folder, permissions error, or host disk full), log a loud error and fall back gracefully to the in-memory drop-oldest ring buffer without interrupting Modbus polling.
  - **Clean runs & crash recovery (`ipsModbusClient db replay`)**: Once a Session's spool fully commits to TimescaleDB, delete `<spool_dir>/<session_id>/` automatically. If a Session exits on shutdown timeout or terminates abruptly (`SIGKILL` / power loss) with unflushed data on disk, leave `<spool_dir>/<session_id>/` intact and support explicit recovery via `ipsModbusClient db replay [--spool-dir <path>]`, which idempotently upserts `sessions` + `session_tags`, replays segments in chronological order, applies any recorded completion metadata, and deletes each Session folder only after commit succeeds.

### 3. Error Classification (`IsTransient` & `SqlState`)
Classify DB exceptions strictly via `NpgsqlException.IsTransient` and `PostgresException.SqlState` (never message text):
1. **Transient errors** (`IsTransient == true`, Class `08` connection exceptions, `57P01`–`57P03` shutdown, `53000`/`53300`/`53400` resource/connection limits, `40001`/`40P01` concurrency, `55P03` lock timeout, plus `53100` `disk_full` / `53200` `out_of_memory` with loud alerting) → transition to `Degraded`, buffer/spool, and retry with backoff.
2. **Permanent data/constraint errors** (`22xxx` data exceptions, `23xxx` constraint violations not handled by `ON CONFLICT`) → never retry infinitely (preventing poison-pill head-of-line blocking); log structured diagnostic error details, increment the permanent-drop counter, and discard the failing batch/record while continuing.
3. **Permanent auth/schema/privilege errors** (`28xxx` auth failure, `3D000` invalid catalog/database, `42501` insufficient privilege, `42P01` undefined table) → stop retrying immediately, transition to `Failed`, and fail the Session cleanly with a dedicated fatal DB exit code.

### 4. Reconnect Backoff, Bootstrap, Replay, and Idempotency
- **Reconnect backoff**: `TimeProvider`-backed exponential backoff with ±20% jitter starting at `1 s` (`reconnect_min_delay_ms = 1000`) and doubling up to `30 s` (`reconnect_max_delay_ms = 30000`), resetting immediately to `1 s` after any successful DB write.
- **Offline-start bootstrap**: When `--db-allow-offline-start` started the Session `Degraded`, the first successful connection must execute in order before replaying data: (1) run DbUp migrations (unless `--no-auto-migrate`), (2) idempotently upsert `sessions` (`ON CONFLICT (session_id) DO NOTHING`) and `session_tags` (`ON CONFLICT (session_id, tag_id) DO NOTHING`). Permanent auth/schema failures here fail the Session cleanly.
- **Chronological throttled replay**: Replay strictly **oldest-first** (oldest disk spool segments → buffered in-memory queue → live tail) in `2,000`-row `UNNEST` batches (`replay_batch_size = 2000`) with a `50 ms` inter-batch delay (`replay_batch_delay_ms = 50`).
- **Whole-segment commit-then-delete**: Delete each spool segment file only after its final batch commits cleanly in PostgreSQL. If a second outage interrupts replay mid-segment, re-replay the whole segment on next recovery (relying on `ON CONFLICT DO NOTHING` instead of fragile byte-offset checkpoint files).
- **Idempotency for `tag_writes`**: Refine `tag_writes.write_id` (from Ticket 05) from `BIGINT GENERATED ALWAYS AS IDENTITY` to client-generated **`UUIDv7` (`UUID PRIMARY KEY`)** so `Write Audit Records` replay cleanly via `INSERT INTO tag_writes (...) VALUES (...) ON CONFLICT (write_id) DO NOTHING`.

### 5. Graceful Shutdown (`SIGINT`/`SIGTERM`)
- On first `SIGINT`/`SIGTERM`: stop all Modbus polling loops and interactive input first so no new records enter the queue, then attempt to flush remaining buffered `Tag Samples`, `Write Audit Records`, and the final `sessions` completion update (`ended_at = now()`, `status = 'completed'`) within `shutdown_flush_timeout_ms` (default `5,000 ms`).
- If TimescaleDB is `Degraded` or the flush timeout expires while disk spooling is enabled, immediately flush all remaining in-memory `Tag Samples`, `Write Audit Records`, and final `session.json` completion metadata to `<spool_dir>/<session_id>/` before exiting so zero buffered data is lost.
- A **second `Ctrl+C`** aborts waiting on TimescaleDB immediately.
- Log a concise shutdown summary reporting total rows flushed to DB, rows preserved in the Outage Spool (including the spool path and `ipsModbusClient db replay` command when non-zero), and rows dropped due to capacity overflow or permanent errors.

### 6. Configuration Surface and Operator Visibility
- **4-tier DB config (excluded from `session_manifest.jsonc`)**: Follow Ticket 05's precedence (CLI flags > `IPS_DB_*` env vars > DB config JSONC > built-in defaults):
  - **CLI flags** (plus JSON & `IPS_DB_*`): `--db-allow-offline-start`, `--db-spool-dir`, `--db-spool-max-mb`, `--db-shutdown-timeout-ms`.
  - **JSON & `IPS_DB_*` tuning knobs**: `batch_size` (`500`), `flush_interval_ms` (`1000`), `memory_buffer_capacity` (`10000` samples; `1000` writes), `spool_segment_mb` (`4`), `reconnect_min_delay_ms` (`1000`), `reconnect_max_delay_ms` (`30000`), `replay_batch_size` (`2000`), `replay_batch_delay_ms` (`50`).
- **State machine & logs**: Explicitly model `Healthy`, `Degraded`, `Replaying`, and `Failed`. Emit an immediate structured warning/info log on every state transition (never per poll cycle), plus a throttled `30 s` status summary while `Degraded` or `Replaying` showing outage duration, buffered in-memory count, spooled disk MB / segment count, overflow-dropped and permanent-drop counts, and next reconnect attempt or replay progress.
- **OpenTelemetry metric hooks** (wired in [Design logging, diagnostics, and OpenTelemetry readiness](11-observability-logging-and-otel.md)): `db_samples_written`, `db_samples_buffered`, `db_samples_spooled_bytes`, `db_samples_dropped_overflow`, `db_samples_dropped_permanent`, `db_outage_active`, `db_reconnect_attempts`, and `db_replay_active`.
