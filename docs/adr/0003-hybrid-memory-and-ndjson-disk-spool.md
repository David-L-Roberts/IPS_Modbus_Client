# Hybrid bounded in-memory buffer and local NDJSON Outage Spool

Status: accepted

During industrial commissioning runs, TimescaleDB may become transiently unreachable for minutes or hours while `ipsModbusClient` must continue polling Modbus Target Servers without stalling or losing Tag Samples and Write Audit Records. We adopt a hybrid buffering architecture: a bounded in-memory queue (`10,000` Tag Samples plus a dedicated protected buffer of `1,000` Write Audit Records) for zero-disk-I/O healthy operation, overflowing on outage into a bounded local NDJSON Outage Spool (`4 MB` append-only segments, `256 MB` cap per Session, drop-oldest segment eviction) stored in self-contained `<exe-dir>/spool/<session_id>/` directories (with `session.json` metadata and `ipsModbusClient db replay` recovery). This preserves zero native binary dependencies for cross-platform `PublishSingleFile=true` builds (`win-x64`/`linux-x64`), survives prolonged outages and process termination, stays easy to inspect or delete in the field, and pairs with `ON CONFLICT DO NOTHING` (via `PRIMARY KEY (session_id, tag_id, time)` on `tag_samples` and client-generated `UUIDv7` `write_id` on `tag_writes`) for simple whole-segment commit-then-delete replay without byte-offset checkpoints.

## Considered Options

- **Bounded in-memory queue only**: Simplest implementation with zero disk I/O, but caps outage survival to minutes under high tag rates and loses all buffered Tag Samples if the process crashes or hits shutdown flush timeout while TimescaleDB is down.
- **Local SQLite WAL queue**: Durable across crashes and queryable, but bundles native `e_sqlite3` binaries into `win-x64`/`linux-x64` single-file executables and adds heavyweight database lifecycle/corruption handling on top of PostgreSQL/TimescaleDB.
- **Always-write local disk WAL on every poll**: Eliminates memory-to-disk transition logic, but adds continuous disk I/O overhead during healthy operation and wears local flash storage on long-running field hosts.

## Consequences

- Normal healthy Sessions perform zero Outage Spool disk I/O and leave no spool files on disk.
- Because the default spool path resolves via `AppContext.BaseDirectory` (`<exe-dir>/spool`), installations in read-only directories must override the path via `--db-spool-dir` / `IPS_DB_SPOOL_DIR` / `spool_dir` or accept automatic fallback to the in-memory drop-oldest buffer with an error log.
- Unflushed spool directories left after a crash or shutdown timeout require running `ipsModbusClient db replay` to commit their records and clean up disk space.
