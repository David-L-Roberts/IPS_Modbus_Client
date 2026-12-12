# TimescaleDB hypertable schema, client-scoped IDs, and FK-free session deletion

Status: accepted

`ipsModbusClient` persists heterogeneous Modbus Tag Samples (`BOOL`, `INT16`–`UINT64`, `FLOAT32`/`FLOAT64`, `HEX16`/`HEX32`, plus lossless `decimal`-scaled integers) into TimescaleDB 2.x across recurring commissioning Sessions that may experience transient database outages. We adopt a tall `tag_samples` hypertable with four sparse exact value columns (`value_double`, `value_int`, `value_numeric`, `value_bool`), client-generated `UUIDv7` Session IDs paired with per-Session immutable `session_tags` (`INTEGER` `tag_id` ordinals), and deliberately omit foreign key constraints on `tag_samples` in favor of a migration-provisioned `delete_session(UUID)` SQL function (keeping `ON DELETE CASCADE` on regular tables `session_tags` and `tag_writes`). This preserves full 64-bit integer and `decimal` precision, enables zero-round-trip offline ID stamping during DB outages, avoids TimescaleDB compressed-chunk `ON DELETE CASCADE` failures and generic-plan full-chunk decompression regressions, and keeps `UNNEST` bulk ingestion fast.

## Considered Options

- **Single `DOUBLE PRECISION` value column**: Simplifies Grafana SQL but silently loses low-order bits on `INT64`/`UINT64` values above $2^{53}$ and introduces binary floating-point drift on `decimal`-scaled integer Tags.
- **Global mutable `tags` catalog with DB-generated `BIGINT` IDs**: Requires a DB round-trip before stamping samples (complicating offline outage buffering) and overwrites historical addressing, units, or scaling when a Tag Mapping CSV evolves between test runs.
- **`ON DELETE CASCADE` foreign keys on `tag_samples`**: Conflicts with TimescaleDB columnar compression (blocked on pre-2.11 compressed chunks, vulnerable to PostgreSQL generic-plan RI triggers decompressing entire chunks on 2.11+, and adds per-row FK verification overhead during high-rate `UNNEST` writes).

## Consequences

- Grafana queries use the read-only `v_tag_samples` convenience view (which projects `numeric_value DOUBLE PRECISION` via `COALESCE` for Time Series panels while exposing the exact typed columns for Table panels).
- Clean Session removal must invoke `SELECT delete_session(<session_id>)` (or `ipsModbusClient db delete-session <session-id>`) rather than bare `DELETE FROM sessions`, which would cascade `session_tags` and `tag_writes` while leaving orphaned rows in `tag_samples`.
- Cross-session Grafana overlays join `session_tags` on `tag_name` (backed by an index on `(tag_name, session_id)`) rather than a global `tag_id`.
