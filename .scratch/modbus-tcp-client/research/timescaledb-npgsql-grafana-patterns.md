# Research: TimescaleDB 2.x, Npgsql 8+, and Grafana Time-Series Patterns

**Ticket:** [03-research-timescaledb-npgsql-grafana-patterns.md](../issues/03-research-timescaledb-npgsql-grafana-patterns.md)  
**Target Stack:** PostgreSQL 16+ with TimescaleDB 2.x, .NET 8.0 (`net8.0`) single-file CLI with `Npgsql` 8+, Grafana PostgreSQL data source.

---

## 1. TimescaleDB 2.x Hypertable Schema Patterns

### 1.1 Narrow (Tall) vs. Wide vs. Typed-Table Layouts
For a CLI driven by per-device `tag_mapping_csv` files (with `tag_prefix`, dynamic tag additions, and per-tag `HistoryMode`), a **narrow/tall hypertable** paired with normalized metadata tables (`sessions`, `tags` or `session_tags`) is strongly preferred over wide tables or per-type hypertables:

- **Wide table (one column per tag):** Breaks whenever a CSV adds/renames tags (`ALTER TABLE` churn) and forces wide NULL-heavy rows when tags have different `PollMultiplier` or `OnChange` cadences.
- **Separate hypertables per data type (`float`, `int`, `bool`):** Avoids sparse value columns, but forces `UNION ALL` across hypertables for unified session/dashboard views and fragments memory: TimescaleDB's 25% RAM rule applies to the **sum** of all active hypertable chunks, not per table.
- **Narrow/tall hypertable + dimension tables (Recommended):** Stores one row per `(time, session_id, tag_id)` sample in a single hypertable, while static tag metadata (`tag_name`, `address`, `data_type`, `units`, `description`, `server_name`) lives in a normalized `tags` / `session_tags` dimension table and session metadata (`session_name`, `started_at`, `manifest_schema_version`) lives in `sessions`.

### 1.2 Heterogeneous Data Types Without Losing `INT64` / `UINT64` Precision
The Modbus tag specification includes `BOOL`, `INT16`, `UINT16`, `INT32`, `UINT32`, `INT64`, `UINT64`, `FLOAT32`, `FLOAT64`, `HEX16`, and `HEX32`, plus quality/status metadata.

In PostgreSQL 16+ ([PostgreSQL Numeric Types](https://www.postgresql.org/docs/current/datatype-numeric.html)):
- `DOUBLE PRECISION` (`float8`, 8 bytes) is IEEE 754 binary64 with **at least 15 decimal digits** of precision (53-bit significand). Storing `INT64` or `UINT64` values $> 2^{53}$ in `DOUBLE PRECISION` silently loses low-order bit precision.
- `BIGINT` (`int8`, 8 bytes) is signed 64-bit (`-9,223,372,036,854,775,808` to `+9,223,372,036,854,775,807`). It holds `INT64` and `HEX16`/`HEX32` losslessly, **but cannot hold `UINT64` values $\ge 2^{63}$** (up to `18,446,744,073,709,551,615`), which raise SQLSTATE `22003` (`numeric_value_out_of_range`).
- `NUMERIC` / `DECIMAL` stores exact arbitrary-precision numbers (e.g., `NUMERIC(20, 0)` holds full unsigned 64-bit integers with zero precision loss).

**Recommended column strategy on the tall hypertable:**
Use typed nullable value columns plus a `quality` / `status_code` (`SMALLINT`) column:
- `value_double DOUBLE PRECISION` — for `FLOAT32`, `FLOAT64`, scaled engineering values (`y = mx + c`), and optionally as a Grafana-convenient numeric projection when exactness isn't required.
- `value_int BIGINT` — exact storage for `INT16`, `UINT16`, `INT32`, `UINT32`, `INT64`, `HEX16`, `HEX32`.
- `value_uint NUMERIC(20, 0)` (or `NUMERIC`) — exact storage for `UINT64` (and optionally `INT64` if unified exact integers are preferred).
- `value_bool BOOLEAN` — exact storage for `BOOL` (`COIL`, `DI`, register bit access).
- `quality SMALLINT NOT NULL` — explicit quality/validity flag (e.g., Good, Bad/ModbusException, Stale/Timeout) so Grafana and downstream reports can filter or annotate non-good samples.

*Trade-off:* Nullable typed columns allow exact round-trip preservation for every Modbus wire type and simplify SQL aggregation (`AVG(value_double)`, `BIT_AND(value_int)`, `BOOL_OR(value_bool)`), at the cost of a small per-row null bitmap in rowstore (which compresses efficiently in TimescaleDB's columnar compression) and slightly more verbose Grafana queries (`COALESCE(value_double, value_int::double precision, value_uint::double precision, value_bool::int::double precision)` or a generated/view projection).

### 1.3 Hypertable Creation & `chunk_time_interval`
- **Creation:** Use `create_hypertable(..., if_not_exists => TRUE)` ([Timescale `create_hypertable()`](https://docs.timescale.com/api/latest/hypertable/create_hypertable/)). TimescaleDB 2.13+ introduced `by_range('time', INTERVAL '...')` alongside the classic `'time', chunk_time_interval => INTERVAL '...'` interface.
- **Chunk sizing (25% Memory Rule):** TimescaleDB defaults `chunk_time_interval` to `7 days`. TimescaleDB best practices specify that the active chunks (and their B-tree indexes) across **all** active hypertables should fit within **25% of main system RAM** so index updates stay memory-resident; a common sizing target is roughly 10M–25M rows per chunk (`chunk_time_interval = target_rows / ingest_rate`), adjustable via `set_chunk_time_interval()`.
- For a diagnostic CLI whose sessions may burst at 10–500 Hz for hours or run continuously at 1 Hz, `INTERVAL '1 day'` (or `'12 hours'`–`'1 day'`) avoids both overly massive multi-day chunks under high tag counts and excessive tiny-chunk metadata proliferation.

### 1.4 Indexing, Constraints, and Compression (`segmentby` / `orderby`)
- **Partitioning column rule for `UNIQUE` / `PRIMARY KEY`:** Every `UNIQUE` index or `PRIMARY KEY` on a hypertable **must** include the time partitioning column (`time`), e.g., `PRIMARY KEY (session_id, tag_id, time)` ([Timescale Compression Docs](https://docs.timescale.com/use-timescale/latest/compression/about-compression/)).
- **Query indexing for single-session and cross-session queries:**
  - Single-session tag chart: `(session_id, tag_id, time DESC)` (already satisfied if that is the PK).
  - Cross-session tag overlay (filtering by `tag_name` across sessions): index `tags(tag_name, tag_id)` plus `(tag_id, time DESC)` on the hypertable, or join `tags` on `tag_name` with `(session_id, tag_id, time DESC)`.
- **Compression settings & constraints interaction:**
  - Configure `timescaledb.compress`, `timescaledb.compress_segmentby`, and `timescaledb.compress_orderby` ([Timescale Compression Docs](https://docs.timescale.com/use-timescale/latest/compression/about-compression/), [`add_compression_policy()`](https://docs.timescale.com/api/latest/compression/add_compression_policy/)).
  - **Constraint alignment requirement:** All columns in any `UNIQUE` / `PRIMARY KEY` constraint must be covered by `compress_segmentby` or `compress_orderby`; otherwise enabling compression fails with `constraint "..." cannot be enforced with the given compression configuration`. With `PRIMARY KEY (session_id, tag_id, time)`, setting `timescaledb.compress_segmentby = 'session_id, tag_id'` and `timescaledb.compress_orderby = 'time DESC'` satisfies both constraint enforcement and query pruning.
  - **Segment cardinality caveat:** `compress_segmentby = 'session_id, tag_id'` yields high pruning for single-session, single-tag queries, provided a single `(session_id, tag_id)` accumulates enough rows per chunk (hundreds/thousands) to compress well. For very short sessions with sparse rows, `compress_after` (e.g., `INTERVAL '7 days'`) should stay comfortably longer than typical active session/replay windows.
  - **Index duplication warning:** TimescaleDB automatically maintains `minmax` sparse indexes on `orderby` columns in compressed chunks; avoid adding extra B-tree indexes solely on `segmentby`/`orderby` columns beyond what active-chunk rowstore queries and PK enforcement actually need.
- **`ON CONFLICT` on compressed chunks:** Starting in **TimescaleDB 2.11+**, `INSERT ... ON CONFLICT` (`DO NOTHING` / `DO UPDATE`), `UPDATE`, and `DELETE` are supported directly on compressed chunks (with further upsert optimizations in **2.16+**). TimescaleDB uses sparse indexes/bloom filters and transiently decompresses only affected segments, so `ON CONFLICT` / replay queries should always include `segmentby` columns (`session_id`, `tag_id`). *(Note: `ALTER TABLE` to add new unique constraints still cannot run directly on compressed chunks without decompressing first.)*

---

## 2. Npgsql 8+ High-Throughput & Resilient Ingestion Patterns

### 2.1 `NpgsqlDataSource` and Connection Pooling
- **`NpgsqlDataSource`:** In Npgsql 7/8+, `NpgsqlDataSource` (constructed once via `NpgsqlDataSource.Create(...)` or `NpgsqlDataSourceBuilder` and disposed on shutdown) is the thread-safe owner of a single connection pool ([Npgsql Basic Usage](https://www.npgsql.org/doc/basic-usage.html)).
- **Pool defaults & stale-socket protection:** `Max Pool Size` defaults to `100`, and `Connection Idle Lifetime` defaults to `300` seconds (pruning idle physical connections before firewalls/load balancers silently drop them).
- **Error detail safety:** `Include Error Detail` defaults to `false` so server row/schema details are not leaked in `PostgresException.Detail` logs unless explicitly enabled.

### 2.2 Ingestion Mechanism Comparison

| Pattern | Throughput | `ON CONFLICT` Support | Transaction / Error Behavior | Fit for `ipsModbusClient` |
| :--- | :--- | :--- | :--- | :--- |
| **`BeginBinaryImportAsync` (`COPY FROM STDIN (FORMAT BINARY)`)** | Highest (bypasses SQL parser) | **No** (`COPY` aborts with `23505` on duplicate; requires temp staging table + `INSERT ... SELECT ... ON CONFLICT`) | All-or-nothing; failure/uncompleted disposal aborts & resets connection ([Npgsql COPY](https://www.npgsql.org/doc/copy.html), [PG COPY](https://www.postgresql.org/docs/current/sql-copy.html)) | Best only for massive non-dedup loads or if paired with a temp staging table |
| **`INSERT ... SELECT * FROM unnest(@p1, ...)` + `ON CONFLICT DO NOTHING`** | Very high (single round-trip, minimal SQL parse overhead) | **Yes (native)** | Single statement, clean parameter binding via .NET arrays, no 65,535-param limit per row | **Recommended default** for both live batched writes and idempotent outage replay |
| **`NpgsqlBatch`** | High (1 round-trip for N commands) | Yes (per command) | Exposes `ex.BatchCommand` to pinpoint the failing statement ([Npgsql Performance](https://www.npgsql.org/doc/performance.html)) | Ideal for mixed metadata + data round-trips (e.g., session/tag registration + initial write) |
| **Multi-row `INSERT VALUES (...), (...)`** | Moderate | Yes | Parameter count grows as `rows × cols` (hits 65,535 parameter limit on large replay batches) | Avoid for large replay batches; `UNNEST` dominates |

### 2.3 Transient vs. Permanent Error Classification
Npgsql exposes `NpgsqlException.IsTransient` (network/socket/timeout faults) and `PostgresException.IsTransient` (server-side SQLSTATE classification) ([Npgsql Basic Usage](https://www.npgsql.org/doc/basic-usage.html), [PostgreSQL Error Codes](https://www.postgresql.org/docs/16/errcodes-appendix.html)). Always inspect `IsTransient` and `PostgresException.SqlState`—never parse message text:

- **Transient (buffer/retry with backoff):**
  - Network / socket / timeout `NpgsqlException` where `ex.IsTransient == true`.
  - Connection & operator/shutdown states: `08000` / `08001` / `08003` / `08004` / `08006` (Class `08` Connection Exception), `57P01` (`admin_shutdown`), `57P02` (`crash_shutdown`), `57P03` (`cannot_connect_now`).
  - Resource/concurrency states: `53000` (`insufficient_resources`), `53300` (`too_many_connections`), `53400` (`configuration_limit_exceeded`), `40001` (`serialization_failure`), `40P01` (`deadlock_detected`), `55P03` (`lock_not_available`).
  - *(Note: `53100` `disk_full` and `53200` `out_of_memory` are marked `IsTransient = true` in Npgsql's `PostgresException`, though in a CLI ingestion loop they warrant bounded buffering/alerting rather than tight retry loops.)*
- **Permanent (fail fast / dead-letter / surface diagnostic error—do NOT retry blindly):**
  - Constraint & data errors: `23505` (`unique_violation`, if not handled by `ON CONFLICT`), `23503` (`foreign_key_violation`), `23502` (`not_null_violation`), `23514` (`check_violation`), `22003` (`numeric_value_out_of_range`), `22018` (`invalid_character_value_for_cast`).
  - Schema/syntax/privilege errors: `42P01` (`undefined_table`), `42601` (`syntax_error`), `42501` (`insufficient_privilege`).

### 2.4 Idempotent Outage Replay
To make buffering/replay after a DB outage idempotent:
1. Enforce a natural uniqueness constraint including `time` on the hypertable: `PRIMARY KEY (session_id, tag_id, time)` (or `UNIQUE (session_id, tag_id, time)`).
2. Capture the acquisition timestamp (`DateTimeOffset` UTC mapped to `TIMESTAMPTZ`, microsecond resolution in PostgreSQL) at poll time—not at DB insert time.
3. Flush both live batches and disk-spooled outage replay batches using `INSERT INTO tag_samples (...) SELECT * FROM unnest(...) ON CONFLICT (session_id, tag_id, time) DO NOTHING`.
4. If binary `COPY` is ever needed for ultra-high throughput, `COPY` into an unindexed `CREATE TEMP TABLE ... ON COMMIT DROP` staging table and execute `INSERT INTO tag_samples SELECT * FROM staging ON CONFLICT (session_id, tag_id, time) DO NOTHING`.

---

## 3. Schema Initialization & Migration Patterns in a Single-File `.NET 8` CLI

Two viable options exist for a cross-platform `PublishSingleFile=true` CLI:

1. **Embedded Idempotent Bootstrap SQL (Zero extra migration dependency):**
   - Embed `001_init.sql` via `<EmbeddedResource Include="..." />` and read with `Assembly.GetExecutingAssembly().GetManifestResourceStream(...)`.
   - Use `CREATE TABLE IF NOT EXISTS`, `CREATE INDEX IF NOT EXISTS`, `SELECT create_hypertable(..., if_not_exists => TRUE)`, and `SELECT add_compression_policy(..., if_not_exists => TRUE)`.
   - *Pros:* Minimal footprint, trimmer/NativeAOT compatible, simple to reason about for v1 single-schema initialization. *Cons:* Does not track ordered versioned `ALTER TABLE` migrations automatically across future CLI upgrades.
2. **DbUp (`dbup-postgresql`) with Embedded Scripts:**
   - Uses `.WithScriptsEmbeddedInAssembly(Assembly.GetExecutingAssembly())` ([DbUp Script Providers](https://dbup.readthedocs.io/en/latest/more-info/script-providers/)).
   - **Single-file `.NET 8` behavior:** Works under `<PublishSingleFile>true</PublishSingleFile>` (and `<EnableCompressionInSingleFile>true</EnableCompressionInSingleFile>`) because `.NET 8` single-file hosts preserve assembly manifest resources (`GetManifestResourceNames()` / `GetManifestResourceStream()`). However, **avoid `<PublishTrimmed>true</PublishTrimmed>`** or NativeAOT without explicit trim roots, as DbUp relies on assembly scanning/reflection. Also never rely on `Assembly.Location` (empty in single-file bundles).
   - **Transaction strategy trap:** DbUp defaults to `.WithoutTransaction()`, whereas `.WithTransactionPerScript()` / `.WithTransaction()` wraps scripts in `BEGIN ... COMMIT` ([DbUp Transactions](https://dbup.readthedocs.io/en/latest/more-info/transactions/)). While PostgreSQL supports transactional DDL (`CREATE TABLE`, `ALTER TABLE`, `create_hypertable`), operations like `CREATE INDEX CONCURRENTLY`, `VACUUM`, and TimescaleDB continuous aggregates created *without* `WITH NO DATA` fail inside transaction blocks (`cannot run inside a transaction block`). If using DbUp with continuous aggregates, either specify `WITH NO DATA` + `add_continuous_aggregate_policy`, use `.WithoutTransaction()`, or isolate non-transactional scripts into a separate DbUp runner.

*Recommendation:* If schema evolution beyond v1 is expected, **DbUp (`dbup-postgresql`) with `.WithTransactionPerScript()`** (and `WITH NO DATA` if continuous aggregates are ever added) provides durable version tracking (`schemaversions` table) with clean single-file embedding (no trimming); for a strictly fixed v1 schema, a single idempotent embedded SQL script executed via `NpgsqlBatch` / `NpgsqlCommand` avoids external migration dependencies entirely.

---

## 4. Grafana PostgreSQL Data Source Query Patterns

Grafana's PostgreSQL data source ([Grafana PostgreSQL Data Source](https://grafana.com/docs/grafana/latest/datasources/postgres/), [Query Editor](https://grafana.com/docs/grafana/latest/datasources/postgres/query-editor/)) maps **Time Series** panels cleanly to narrow/tall tables when queries return:
1. A native timestamp column (`TIMESTAMPTZ` / `TIMESTAMP`) named or aliased `time`.
2. String column(s) treated by Grafana as series labels (e.g., `tag_name`, or `session_name || ' / ' || tag_name` for cross-session disambiguation).
3. Numeric value column(s) (`float4`, `float8`, `int4`, `int8`, `numeric`). Cast non-float or heterogeneous expressions explicitly (e.g., `::double precision`) so Grafana maps them uniformly to `float64` series fields.

### 4.1 Core Macros
- **`$__timeFilter(ts)`:** Expands to dashboard range predicates (`ts >= '...' AND ts <= '...'`), enabling TimescaleDB chunk pruning.
- **`$__timeGroupAlias(ts, $__interval)`** (or **`$__timeGroup(ts, $__interval)`**): Buckets timestamps dynamically to panel resolution and aliases the output as `time`. *(Note: TimescaleDB's `time_bucket($__interval::interval, ts)` is an idiomatic alternative that leverages TimescaleDB optimizations.)*
- **Precondition:** Store sample timestamps in `TIMESTAMPTZ` (not `BIGINT` epoch) so `$__timeFilter` and `$__timeGroupAlias` work natively without `to_timestamp(...)` conversions that inhibit index/chunk pruning.

### 4.2 Template Variables for Single-Session vs. Multi-Session / All-Session Views
Create a dashboard Query variable (e.g., `session_id`) with **Multi-value** and **Include All option** enabled (`SELECT session_id AS __value, session_name AS __text FROM sessions ORDER BY started_at DESC`):
- **Array pattern (cleanest with PostgreSQL):**
  ```sql
  SELECT
    $__timeGroupAlias(s.time, $__interval),
    sess.session_name || ' / ' || t.tag_name AS metric,
    AVG(COALESCE(s.value_double, s.value_int::double precision, s.value_uint::double precision)) AS value
  FROM tag_samples s
  JOIN sessions sess ON sess.session_id = s.session_id
  JOIN tags t ON t.tag_id = s.tag_id
  WHERE $__timeFilter(s.time)
    AND s.session_id = ANY(ARRAY[$session_id]::bigint[])
  GROUP BY 1, 2
  ORDER BY 1, 2;
  ```
- **Custom "All" value pattern (recommended when session counts grow large):** Configure **Custom All value** as `-1` (for `BIGINT` `session_id`) or `'__all__'` (for `TEXT` `session_name`), avoiding huge expanded `IN (...)` lists when "All" is selected:
  ```sql
  WHERE $__timeFilter(s.time)
    AND (-1 = ANY(ARRAY[$session_id]::bigint[]) OR s.session_id = ANY(ARRAY[$session_id]::bigint[]))
  ```
  (Or for a `TEXT` `session_name` variable using Custom All `'__all__'`: `('__all__' = ANY(ARRAY[$session_name]::text[]) OR sess.session_name = ANY(ARRAY[$session_name]::text[]))`.)

---

## References
- Timescale Documentation — `create_hypertable()`: https://docs.timescale.com/api/latest/hypertable/create_hypertable/
- Timescale Documentation — About Compression: https://docs.timescale.com/use-timescale/latest/compression/about-compression/
- Timescale Documentation — `add_compression_policy()`: https://docs.timescale.com/api/latest/compression/add_compression_policy/
- PostgreSQL 16 Documentation — Numeric Types: https://www.postgresql.org/docs/current/datatype-numeric.html
- PostgreSQL 16 Documentation — `COPY`: https://www.postgresql.org/docs/current/sql-copy.html
- PostgreSQL 16 Documentation — Appendix A (Error Codes / SQLSTATE): https://www.postgresql.org/docs/16/errcodes-appendix.html
- Npgsql Documentation — Basic Usage (`NpgsqlDataSource`, `IsTransient`, `SqlState`): https://www.npgsql.org/doc/basic-usage.html
- Npgsql Documentation — Performance & Batching (`NpgsqlBatch`): https://www.npgsql.org/doc/performance.html
- Npgsql Documentation — Bulk Copy (`BeginBinaryImport`): https://www.npgsql.org/doc/copy.html
- DbUp Documentation — Getting Started: https://dbup.readthedocs.io/en/latest/
- DbUp Documentation — Script Providers: https://dbup.readthedocs.io/en/latest/more-info/script-providers/
- DbUp Documentation — Transactions: https://dbup.readthedocs.io/en/latest/more-info/transactions/
- Grafana Documentation — PostgreSQL Data Source: https://grafana.com/docs/grafana/latest/datasources/postgres/
- Grafana Documentation — PostgreSQL Query Editor (Macros & Time Series): https://grafana.com/docs/grafana/latest/datasources/postgres/query-editor/
