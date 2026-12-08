# Design database outage resilience, buffering, and replay

Type: grilling
Status: open
Blocked by: 03, 05

## Question

Building on [Research TimescaleDB 2.x, Npgsql 8, and Grafana time-series patterns](03-research-timescaledb-npgsql-grafana-patterns.md) and [Design TimescaleDB schema, Session lifecycle, and history filtering](05-timescaledb-schema-session-and-history.md), resolve the `Database Connection Handling` `TODO`:

- Behavior when TimescaleDB is unreachable at startup vs drops mid-Session (continue Modbus polling vs fail-fast option).
- Buffering architecture: bounded in-memory queue vs local disk spool (e.g., SQLite / NDJSON WAL) vs hybrid memory + disk overflow; sizing limits, batch flush intervals, and full-buffer eviction policy (drop-oldest vs drop-newest vs pause).
- Reconnect backoff, replay ordering/throttling upon DB recovery, duplicate prevention/idempotency, graceful shutdown flush timeout (`SIGINT`/`SIGTERM`), and operator visibility (logs/warnings/metrics) while degraded.
