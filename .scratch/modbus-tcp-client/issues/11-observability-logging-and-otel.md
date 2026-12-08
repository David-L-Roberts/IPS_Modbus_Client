# Design logging, diagnostics, and OpenTelemetry readiness

Type: grilling
Status: open
Blocked by: 02

## Question

Building on [Evaluate .NET 8 CLI, REPL, CSV, and OpenTelemetry packages](02-research-dotnet-cli-repl-otel-packages.md), define the observability and logging design:

- What OpenTelemetry capabilities ship seamlessly in v1 (e.g., OTel-compatible structured logging via `ILogger`, `ActivitySource` / `Meter` instrumentation points, optional OTLP export flags/env vars) versus future expansion seams.
- Standard structured correlation attributes (`session_id`, `session_name`, `target_server`, `unit_id`, `transaction_id`, `tag_name`).
- `file_logging` (`.log` naming, location, format, rotation/size bounds) and clean separation between stdout data output, `--verbose`/`--hex-dump` wire traces, `.log` files, and OTel telemetry.
