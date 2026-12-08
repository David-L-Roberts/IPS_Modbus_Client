# Design Interactive REPL, live interactive writes, and safety guardrails

Type: grilling
Status: open
Blocked by: 02, 04, 07, 09

## Question

Building on [Evaluate .NET 8 CLI, REPL, CSV, and OpenTelemetry packages](02-research-dotnet-cli-repl-otel-packages.md), [Define Tag Mapping CSV schema, addressing, scaling, and validation](04-tag-mapping-csv-and-addressing.md), [Design Connection lifecycle, coalescing, and multi-server polling](07-connection-polling-and-coalescing.md), and [Define CLI taxonomy, output contracts, diagnostics, and bench mode](09-cli-taxonomy-output-diagnostics-and-bench.md), resolve the `Interactive Writes` `TODO` and safety design:

- Standalone REPL command set (`connect`, `disconnect`, `read`, `write`, `watch`, `tags`, `status`, `help`, `exit`) supporting both raw register addressing and loaded Tag Mapping CSVs / Session Manifests.
- Concurrent interactive writes during an active manifest polling + TimescaleDB Session: how engineers invoke writes on a running Session without disrupting live polling or garbling console output.
- Safety guardrails: `--read-only` override precedence over manifest `read_only` and CSV `Access` (`RO`/`RW`/`WO`), interactive confirmation thresholds (multi-register vs single-register, `--yes`/`--force`), scaled vs raw write input, `--verify` read-back rules (float/scaling tolerance, delay/retries, `WO` tag handling), and write audit trail (logs + optional TimescaleDB recording).
