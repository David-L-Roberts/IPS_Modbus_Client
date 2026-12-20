# Assemble final specification and run consistency audit

Type: task
Status: resolved
Blocked by: 04, 05, 06, 07, 08, 09, 10, 11, 12, 13

## Question

Synthesize all resolved decisions from [Define Tag Mapping CSV schema, addressing, scaling, and validation](04-tag-mapping-csv-and-addressing.md), [Design TimescaleDB schema, Session lifecycle, and history filtering](05-timescaledb-schema-session-and-history.md), [Select Modbus TCP stack and define protocol abstraction seam](06-modbus-stack-and-protocol-architecture.md), [Design Connection lifecycle, coalescing, and multi-server polling](07-connection-polling-and-coalescing.md), [Design database outage resilience, buffering, and replay](08-database-outage-resilience-and-buffering.md), [Define CLI taxonomy, output contracts, diagnostics, and bench mode](09-cli-taxonomy-output-diagnostics-and-bench.md), [Design Interactive REPL, live interactive writes, and safety guardrails](10-interactive-repl-writes-and-safety.md), [Design logging, diagnostics, and OpenTelemetry readiness](11-observability-logging-and-otel.md), [Design Batch / Script execution mode for device profile operations](12-batch-profile-execution.md), and [Design solution structure, test double architecture, and single-file build contract](13-solution-structure-testing-and-build.md) into the complete, implementation-ready specification at `.scratch/ips-modbus-client/spec.md`.

Perform a thorough consistency audit before closing:
- Verify zero contradictions or leftover `TODO`s across all 13 resolved tickets, [GLOSSARY.md](../../../GLOSSARY.md), and [ADR 0001](../../../docs/adr/0001-timescaledb-hypertable-schema-and-deletion.md)–[ADR 0003](../../../docs/adr/0003-hybrid-memory-and-ndjson-disk-spool.md).
- Cross-check all CSV columns, defaults, manifest fields, flags, exit codes (`0`–`6`, `130`), DB schemas, OTel metrics/spans, and build/test commands against [userPrompt.md](../../../docs/refs/projectInitDef/userPrompt.md), [manifest.json](../../../docs/refs/projectInitDef/manifest.json), and [Modbus IO List-EMS3000-3x4x_Filt.csv](../../../docs/refs/projectInitDef/Modbus%20IO%20List-EMS3000-3x4x_Filt.csv).
- Confirm the specification is ready for `/to-tickets` handoff with zero open design questions.

## Answer

Synthesized all 13 resolved wayfinder tickets, [GLOSSARY.md](../../../GLOSSARY.md), and [ADR 0001](../../../docs/adr/0001-timescaledb-hypertable-schema-and-deletion.md)–[ADR 0003](../../../docs/adr/0003-hybrid-memory-and-ndjson-disk-spool.md) into the complete, implementation-ready specification at [spec.md](../spec.md) (11 sections covering overview/scope, domain types & `.NET 8` `UuidV7`, Modbus TCP protocol/transport seam, Tag Mapping CSV & scaling, Session Manifest/coalescing/polling, TimescaleDB schema/outage resilience/Grafana SQL, CLI/output/diagnostics/`bench`, interactive `repl`/`run -i`/safety, Batch Script execution, observability/OTel/file logging, and solution/test/single-file build contract).

### Consistency Audit Reconciliations Applied
1. **DB flags scoped to `run`, `batch`, and `db` (excluding standalone `repl`)**: Aligned with Ticket 10's decision that standalone `repl` has no DB Session (interactive DB-backed commissioning is `run -i`).
2. **`.NET 8` `UUIDv7` generation**: Specified a pure-C# RFC 9562 `UuidV7.NewGuid(TimeProvider)` helper in `Ips.Modbus.Client.Core` (since `Guid.CreateVersion7()` is `.NET 9+`).
3. **Canonical OTel metric names**: Standardized on Ticket 11's dot-separated `ips.modbus.client.*` and `ips.db.*` catalog (including `ips.db.samples.dropped` with `reason = overflow | permanent` and `ips.db.writes.audited`).
4. **Unified 5-tier DB configuration precedence**: CLI flags > `IPS_DB_*` env vars > libpq `PG*` env vars (connection fields only) > `--db-config` JSON file > built-in defaults, naming both `memory_buffer_capacity` (`10000`) and `write_buffer_capacity` (`1000`).
5. **Minor data-representation clarifications**: Normalized `session_tags.endianness` enum names (`ABCD`/`CDAB`/`BADC`/`DCBA`), full 16-bit word `raw_hex` for `.bit` Tags, exact pre-flight vs dispatched `tag_writes` audit boundary, optional `"batch"`/`"steps_validated"` fields on `validate --batch --format json`, and exact `session_manifest.jsonc` property sets under `JsonUnmappedMemberHandling.Disallow`.
6. **JSONC (JSON with comments) input support**: Shared native `.NET 8` `System.Text.Json` options (`ReadCommentHandling = JsonCommentHandling.Skip`, `AllowTrailingCommas = true`, `UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow`) across **Session Manifest**, **Batch Script**, and `--db-config`; extension-agnostic loading at runtime with canonical `.jsonc` naming; comment-stripped compact UTF-8 strict RFC 8259 JSON persisted in `sessions.manifest_json` (schema unchanged) and hashed for `sessions.manifest_sha256`; all machine outputs and Outage Spool files remain strict RFC 8259 JSON.

### Verification Results
- Zero `TODO`, `TBD`, `FIXME`, or `XXX` placeholders in [spec.md](../spec.md).
- Zero accidental `GLOSSARY.md` `_Avoid_` synonym violations (only technical terms `Floating-point` and BCL `System.Threading.Channels` matched).
- All 12 relative markdown links resolve to existing files on disk.
- Complete coverage verified: 15/15 CSV columns, 9/9 CLI subcommands, 7/7 batch ops, 9/9 Modbus function codes, 7/7 OTel spans, 11/11 `DataType`s, 14/14 OTel metrics, and exit codes `0`–`6` and `130`.
- Zero open design questions remain; ready for `/to-tickets`.
