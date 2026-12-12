# IPS Modbus Client Specification

## Destination

Produce a complete, implementation-ready specification (`.scratch/modbus-tcp-client/spec.md`), paired with root `GLOSSARY.md` and ADRs in `docs/adr/` for hard-to-reverse architectural choices, leaving zero open design questions before breaking the work into implementation tickets via `/to-tickets`.

## Notes

- **Domain**: Cross-platform `.NET 8.0` (`net8.0`) C# Modbus TCP client CLI (`ipsModbusClient`) targeting `win-x64` and `linux-x64`, with self-contained single-file publish builds and `TreatWarningsAsErrors=true`.
- **Source inputs**: [userPrompt.md](../../docs/refs/projectInitDef/userPrompt.md), [manifest.json](../../docs/refs/projectInitDef/manifest.json), and [Modbus IO List-EMS3000-3x4x_Filt.csv](../../docs/refs/projectInitDef/Modbus%20IO%20List-EMS3000-3x4x_Filt.csv).
- **Standing priorities**: Maintainability, Observability, Testability (unit testable without external binaries/applications), and Extensibility strictly over micro-optimizations; strong domain typing (enums and value objects over unconstrained primitives).
- **Library stance**: Prefer an existing mature Modbus TCP library unless a custom stack yields significant advantages (evaluated in research).
- **Database stance**: Target PostgreSQL 16+ / TimescaleDB 2.x. Keep database credentials/connection details out of `session_manifest.json` so manifests remain shareable; support DB config file, CLI flags, and environment variables. Allow running without a database whenever tag history is disabled or in standalone CLI modes.
- **Observability stance**: Account for future OpenTelemetry-compliant metrics, traces/spans, and logs; include parts that are seamless in v1 (such as OpenTelemetry-compatible structured logging / instrumentation hooks).
- **Skills for every session**: Consult `grilling` and `domain-modeling` on HITL tickets (`GLOSSARY.md` updated inline as terms crystallize; ADRs created sparingly in `docs/adr/` only when hard-to-reverse, surprising, and a real trade-off); consult `research` on AFK research tickets.

## Decisions so far

<!-- One line per closed ticket: title link + one-line gist -->

- [Evaluate .NET 8 Modbus TCP libraries vs custom stack](issues/01-research-dotnet-modbus-libraries.md): Thin custom `.NET 8` Modbus TCP codec/transport (~300–400 LOC) beats libraries on async `CancellationToken`, raw ADU/RTT capture, `0x16`, and socket-free tests; fallback is `NModbus 3.0.83` + `IStreamResource` decorator ([research report](research/dotnet-modbus-libraries.md))
- [Evaluate .NET 8 CLI, REPL, CSV, and OpenTelemetry packages](issues/02-research-dotnet-cli-repl-otel-packages.md): `System.CommandLine` `2.0.0` (or `CliFx` `3.0.1`), `Spectre.Console` for human tables only, modal `Channel`-coordinated REPL, custom RFC 4180 CSV parser (or `CsvHelper` `34.1.0` `[CsvRecord]`), and BCL `ActivitySource`/`Meter` + `[LoggerMessage]` on `stderr` with opt-in `HttpProtobuf` OTLP ([research report](research/dotnet-cli-repl-otel-packages.md))
- [Research TimescaleDB 2.x, Npgsql 8, and Grafana time-series patterns](issues/03-research-timescaledb-npgsql-grafana-patterns.md): Tall hypertable (`session_id`, `tag_id`, `time`) with sparse typed columns (`NUMERIC(20,0)` for `UINT64`), `UNNEST` + `ON CONFLICT DO NOTHING` replay, single-file embedded SQL/DbUp, and Grafana `TIMESTAMPTZ` array-filtered queries ([research report](research/timescaledb-npgsql-grafana-patterns.md))
- [Define Tag Mapping CSV schema, addressing, scaling, and validation](issues/04-tag-mapping-csv-and-addressing.md): 15-column header-matched RFC 4180 CSV with collect-all validation, whole-file Base Tag Name uniqueness, LSB-first HR/IR .bit addressing via FC 0x16, lossless decimal/bypass scaling, and validated-but-ignored history thresholds on EveryPoll/None
- [Design TimescaleDB schema, Session lifecycle, and history filtering](issues/05-timescaledb-schema-session-and-history.md): Client-generated UUIDv7 sessions (new Session per run), 4-tier DB config precedence (CLI > IPS_DB_* > PG* > JSON), per-session session_tags (INTEGER tag_id) + sparse exact FK-free tag_samples hypertable + v_tag_samples view + regular tag_writes table, DbUp auto-migrations (db init, db delete-session, delete_session(UUID)), transition-only quality markers, OnChange state machine, and Grafana SQL queries ([ADR 0001](../../docs/adr/0001-timescaledb-hypertable-schema-and-deletion.md))
- [Select Modbus TCP stack and define protocol abstraction seam](issues/06-modbus-stack-and-protocol-architecture.md): Thin custom `.NET 8` Modbus TCP stack (~300–400 LOC) with 3-layer seam (`ModbusPduCodec`, `IModbusTransport` over injectable `Stream` + `TimeProvider`, `IModbusClient`), serialized 1-in-flight per Connection, strict MBAP validation faulting socket on timeout/desync, typed diagnostics outcomes + full `ModbusExceptionCode` enum, defense-in-depth read-only guard, `force_multiple_writes` policy, transport-level `inter_frame_delay_ms`, and flexible `client_ip`/`client_port` binding ([ADR 0002](../../docs/adr/0002-custom-dotnet-modbus-tcp-stack.md))
- [Design Connection lifecycle, coalescing, and multi-server polling](issues/07-connection-polling-and-coalescing.md): Area-based coalescing at `min(PollMultiplier)` with pinned single-span fallback on `0x02`, fixed-rate `TimeProvider` polling with non-fatal startup and reconnect-on-retry (`0x06`/`0x0B` in-place), pinned-port `SO_REUSEADDR` + RST-on-fault, opt-in `share_connection: true` for TCP-to-RTU gateways, two-priority fail-fast-when-offline write gate, and strict collect-all manifest validation
- [Design database outage resilience, buffering, and replay](issues/08-database-outage-resilience-and-buffering.md): Fail-fast DB startup by default (`--db-allow-offline-start` opt-in), mid-Session hybrid bounded memory (`10k` samples / `1k` writes) + NDJSON Outage Spool (`<exe-dir>/spool/<session_id>/`, `4 MB` segments / `256 MB` cap, drop-oldest) with `ipsModbusClient db replay`, single dual-trigger `UNNEST` writer (`500` rows / `1s`), 3-way `IsTransient`/`SqlState` error handling, `1s→30s` jittered backoff + chronological throttled replay, client `UUIDv7` `tag_writes.write_id`, and `5s` graceful shutdown dump-to-spool ([ADR 0003](../../docs/adr/0003-hybrid-memory-and-ndjson-disk-spool.md))

## Not yet specified

- **Interactive REPL & live-polling console UX prototype**: After interactive writes and REPL semantics are settled, determine whether a quick terminal prototype is needed to verify concurrent background polling output alongside an interactive write prompt on both Windows and Linux.
- **Solution structure, test double architecture, and single-file build contract**: Once the Modbus stack, TimescaleDB/buffering layer, CLI, and OpenTelemetry choices are locked, specify the `.NET 8` project layout, in-memory/loopback Modbus test harness (zero external binaries), and `win-x64`/`linux-x64` single-file build & verification contract.
- **Final specification assembly and consistency audit**: Synthesize all resolved ticket answers into `.scratch/modbus-tcp-client/spec.md`, cross-checking every section against `GLOSSARY.md`, ADRs, and the sample manifest/CSV before handoff to `/to-tickets`.

## Out of scope

- **Modbus UDP and Modbus RTU implementations**: Only clean internal protocol/transport extension seams are in scope; actual UDP/serial implementations are deferred.
- **Modbus/TCP Security (TLS / mTLS)**: Plain Modbus TCP on configurable ports (including non-default ports such as `802`) only; TLS and certificate authentication are out of scope.
- **Grafana dashboards and built-in visualization UI**: No charting components in `ipsModbusClient` and no Grafana dashboard JSON provisioning; only TimescaleDB schema and verification SQL queries are in scope.
- **TimescaleDB hosting and infrastructure provisioning**: External database provisioning/operations are out of scope; only schema, initialization/migration behavior, and client ingestion/resilience semantics are in scope.
- **Production implementation code**: This map covers design decisions and specification only; coding happens after handoff.
