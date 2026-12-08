# Define CLI taxonomy, output contracts, diagnostics, and bench mode

Type: grilling
Status: open
Blocked by: 02

## Question

Building on [Evaluate .NET 8 CLI, REPL, CSV, and OpenTelemetry packages](02-research-dotnet-cli-repl-otel-packages.md), specify the CLI surface of `ipsModbusClient`:

- Complete subcommand and flag taxonomy (`read`, `write`, `poll`, `run`, `repl`, `batch`, `bench`), global flags (`--read-only`, `--format`, `--verbose`, `--hex-dump`, `--out`, DB flags/config), and manifest-less vs manifest-driven flag behavior.
- Output contracts: strict stdout vs stderr separation, human-readable table layout (0-based address, raw hex, decoded/scaled value, units, tag name), `--format json` / `csv` schemas, and `--out` buffered CSV/NDJSON stream logging (flushing, append vs overwrite, crash resilience).
- Standardized exit code table covering success, CLI/validation errors, TCP/timeout failures, Modbus exceptions, write read-back verification mismatches, fatal DB errors, and signal cancellation.
- `bench` subcommand design: workload flags (duration vs count, function code/address/block size, concurrency), reported metrics (TPS, min/avg/p95/p99 latency, timeout rate, exception rate, TCP reconnects), and JSON/table output.
