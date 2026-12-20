# Assemble final specification and run consistency audit

Type: task
Status: open
Blocked by: 04, 05, 06, 07, 08, 09, 10, 11, 12, 13

## Question

Synthesize all resolved decisions from [Define Tag Mapping CSV schema, addressing, scaling, and validation](04-tag-mapping-csv-and-addressing.md), [Design TimescaleDB schema, Session lifecycle, and history filtering](05-timescaledb-schema-session-and-history.md), [Select Modbus TCP stack and define protocol abstraction seam](06-modbus-stack-and-protocol-architecture.md), [Design Connection lifecycle, coalescing, and multi-server polling](07-connection-polling-and-coalescing.md), [Design database outage resilience, buffering, and replay](08-database-outage-resilience-and-buffering.md), [Define CLI taxonomy, output contracts, diagnostics, and bench mode](09-cli-taxonomy-output-diagnostics-and-bench.md), [Design Interactive REPL, live interactive writes, and safety guardrails](10-interactive-repl-writes-and-safety.md), [Design logging, diagnostics, and OpenTelemetry readiness](11-observability-logging-and-otel.md), [Design Batch / Script execution mode for device profile operations](12-batch-profile-execution.md), and [Design solution structure, test double architecture, and single-file build contract](13-solution-structure-testing-and-build.md) into the complete, implementation-ready specification at `.scratch/modbus-tcp-client/spec.md`.

Perform a thorough consistency audit before closing:
- Verify zero contradictions or leftover `TODO`s across all 13 resolved tickets, [GLOSSARY.md](../../../GLOSSARY.md), and [ADR 0001](../../../docs/adr/0001-timescaledb-hypertable-schema-and-deletion.md)–[ADR 0003](../../../docs/adr/0003-hybrid-memory-and-ndjson-disk-spool.md).
- Cross-check all CSV columns, defaults, manifest fields, flags, exit codes (`0`–`6`, `130`), DB schemas, OTel metrics/spans, and build/test commands against [userPrompt.md](../../../docs/refs/projectInitDef/userPrompt.md), [manifest.json](../../../docs/refs/projectInitDef/manifest.json), and [Modbus IO List-EMS3000-3x4x_Filt.csv](../../../docs/refs/projectInitDef/Modbus%20IO%20List-EMS3000-3x4x_Filt.csv).
- Confirm the specification is ready for `/to-tickets` handoff with zero open design questions.
