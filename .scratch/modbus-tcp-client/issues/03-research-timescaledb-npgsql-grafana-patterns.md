# Research TimescaleDB 2.x, Npgsql 8, and Grafana time-series patterns

Type: research
Status: resolved

## Question

Investigate primary-source documentation (TimescaleDB 2.x on PostgreSQL 16+, Npgsql 8+, Grafana PostgreSQL data source) for:

- Hypertable schema patterns for industrial Tag history queried in Grafana (narrow/tall table design, storing heterogeneous types `BOOL`, `INT16`–`UINT64`, `FLOAT32`/`FLOAT64`, `HEX16`/`HEX32`, and quality/status flags without losing `INT64`/`UINT64` precision), chunk intervals, indexing for single-session and cross-session queries, and TimescaleDB compression/segmentby considerations.
- High-throughput, maintainable write patterns in `Npgsql` (`BeginBinaryImport` COPY vs `NpgsqlBatch` vs multi-row `INSERT`), connection pooling, transient vs permanent error classification, and idempotent replay (`ON CONFLICT` / dedup) after outage recovery.
- Schema initialization/migration patterns suited to a single-file `.NET 8` CLI (`DbUp`, embedded idempotent SQL, `create_hypertable(..., if_not_exists => TRUE)`).
- Grafana PostgreSQL time-series query best practices (`$__timeFilter`, `$__timeGroup`, template variables for single-session vs multi-session/all-session views).

## Answer

Primary-source research across TimescaleDB 2.x, PostgreSQL 16+, `Npgsql` 8+, `DbUp`, and Grafana PostgreSQL data source is captured in [timescaledb-npgsql-grafana-patterns.md](../research/timescaledb-npgsql-grafana-patterns.md).

Key findings:
- **Schema & precision**: A tall/narrow `tag_samples` hypertable paired with normalized `sessions` and `tags` dimension tables and sparse nullable columns (`value_double DOUBLE PRECISION`, `value_int BIGINT`, `value_uint NUMERIC(20,0)`, `value_bool BOOLEAN`, `quality SMALLINT`) preserves exact `INT64`/`UINT64` precision while compressing NULLs cleanly. Use `PRIMARY KEY (session_id, tag_id, time)` aligned with `compress_segmentby = 'session_id, tag_id'` and `compress_orderby = 'time DESC'` (chunk interval tuned, e.g., `1 day`, within TimescaleDB's 25% RAM budget).
- **Npgsql ingestion & replay**: `NpgsqlDataSource` + `UNNEST` array-parameterized `INSERT ... ON CONFLICT DO NOTHING` delivers single-round-trip bulk throughput with native idempotent replay across outage recovery (including compressed chunks on TimescaleDB 2.11+ / 2.16+), avoiding binary `COPY`'s lack of `ON CONFLICT` and multi-row `INSERT`'s 65,535-parameter cap. Classify transient vs permanent errors via `NpgsqlException.IsTransient` and `PostgresException.SqlState`.
- **Migrations in single-file `.NET 8`**: Both embedded idempotent SQL (`IF NOT EXISTS`, `create_hypertable(..., if_not_exists => TRUE)`) and `dbup-postgresql` via `GetManifestResourceStream` work under `PublishSingleFile=true` (without trimming); avoid `CREATE INDEX CONCURRENTLY` inside DbUp transactions.
- **Grafana queries**: Native `TIMESTAMPTZ` enables `$__timeFilter` and `$__timeGroupAlias(..., $__interval)` chunk pruning, `::double precision` casts ensure `float64` Time Series mapping, and `= ANY(ARRAY[$session_id]::bigint[])` cleanly supports single-, multi-, and all-session filtering.
