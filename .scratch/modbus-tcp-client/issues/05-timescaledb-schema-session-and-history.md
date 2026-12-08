# Design TimescaleDB schema, Session lifecycle, and history filtering

Type: grilling
Status: open
Blocked by: 03, 04

## Question

Building on [Research TimescaleDB 2.x, Npgsql 8, and Grafana time-series patterns](03-research-timescaledb-npgsql-grafana-patterns.md) and [Define Tag Mapping CSV schema, addressing, scaling, and validation](04-tag-mapping-csv-and-addressing.md), decide:

- **Session lifecycle**: `SessionId` type/generation, behavior when the same `session_name` is executed multiple times (new `SessionId` sharing `session_name` vs resume vs reject), and Session metadata persisted (timestamps, manifest snapshot/hash, Target Servers, CLI version).
- **Database connection configuration**: Exact schema/precedence across CLI flags, DB config file, and environment variables (keeping secrets out of `session_manifest.json`).
- **TimescaleDB schema & bootstrap**: Exact tables, hypertables, columns, types (preserving precision for `INT64`/`UINT64`, representing `BOOL`, `HEX16`/`HEX32`, bad-quality/comms-loss markers, and optional write-audit records), indexes, and automatic vs explicit schema migration/bootstrap.
- **Tag history filtering semantics**: Exact behavior of `OnChange`, `EveryPoll`, `None`, `HistoryDeadband` (raw vs scaled, `>=` vs `>`, deadband `0`), `HistoryMinSampleTimeMs`, `HistoryMaxSampleTimeMs`, first-read logging, and state reset on disconnect/reconnect.
- **Grafana verification queries**: Concrete reference SQL queries for single-session, multi-session, and all-session timeseries and table panels.
