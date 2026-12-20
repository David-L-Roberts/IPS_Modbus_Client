# Design logging, diagnostics, and OpenTelemetry readiness

Type: grilling
Status: resolved
Blocked by: 02

## Question

Building on [Evaluate .NET 8 CLI, REPL, CSV, and OpenTelemetry packages](02-research-dotnet-cli-repl-otel-packages.md), define the observability and logging design:

- What OpenTelemetry capabilities ship seamlessly in v1 (e.g., OTel-compatible structured logging via `ILogger`, `ActivitySource` / `Meter` instrumentation points, optional OTLP export flags/env vars) versus future expansion seams.
- Standard structured correlation attributes (`session_id`, `session_name`, `target_server`, `unit_id`, `transaction_id`, `tag_name`).
- `file_logging` (`.log` naming, location, format, rotation/size bounds) and clean separation between stdout data output, `--verbose`/`--hex-dump` wire traces, `.log` files, and OTel telemetry.

## Answer

Resolved through grilling rounds 1–2; IPS (Industrial Protocol Suite) context noted in [GLOSSARY.md](../../../GLOSSARY.md) and top-level `file_logging` scope clarified in [Design Connection lifecycle, coalescing, and multi-server polling](07-connection-polling-and-coalescing.md) (no ADR required).

### 1. OpenTelemetry v1 Scope & IPS Suite Conventions
- **Seamless BCL-only hooks in v1**: Ship zero-overhead `.NET 8` BCL observability primitives — `Microsoft.Extensions.Logging` with compile-time `[LoggerMessage]` source generation, `System.Diagnostics.ActivitySource`, `System.Diagnostics.Metrics.Meter`, and `ActivityTraceId`/`ActivitySpanId` log correlation — with **zero** `OpenTelemetry.*` NuGet packages in v1. This keeps trimmed single-file binaries minimal, avoids the `OpenTelemetry` `1.21+` `net8.0` TFM drop, and works immediately with `dotnet-counters`, `dotnet-trace`, and in-process unit tests (`ActivityListener` / `MeterListener`).
- **Additive OTLP seam**: Isolate observability wiring behind a single startup composition seam (`IObservabilityBuilder` / `ConfigureObservability`) so adding `OpenTelemetry` SDK + `OpenTelemetry.Exporter.OpenTelemetryProtocol` (`OtlpExportProtocol.HttpProtobuf`, gated on `OTEL_EXPORTER_OTLP_ENDPOINT` / `--otel-endpoint`) in a future release requires zero changes to core protocol, polling, CLI, or DB code.
- **Industrial Protocol Suite (IPS) resource attributes** (for future OTLP export and structured JSON logs):
  - `service.namespace = "ips"`
  - `service.name = "ipsModbusClient"` (so future suite apps such as `ipsModbusServer`, `ipsDnpClient`, and `ipsDnpServer` sit cleanly alongside it)
  - `service.version = <assembly informational version>`
  - `service.instance.id = <session_id>` (in `run`, or a process-scoped `UUIDv7` outside `run`)
- **Instrumentation scope**: Single `ActivitySource("IPS.Modbus.Client", version)` and single `Meter("IPS.Modbus.Client", version)`.

### 2. Correlation Attributes, Cardinality Guardrails, Spans, and Metrics
- **Standard structured correlation attributes**: `session_id`, `session_name`, `target_server`, `server_address`, `server_port`, `unit_id`, `function_code`, `transaction_id`, `tag_name`, `modbus_exception_code`, `db_state`.
- **Strict cardinality guardrail**: High-cardinality keys (`session_id`, `transaction_id`, `tag_name`) are attached to **structured logs and `Activity` spans ONLY**, **never** as `Meter` dimensions. `Meter` tags remain strictly bounded (`target_server`, `unit_id`, `function_code`, `outcome`, `exception_code`, `db_state`, `reason`).
- **Span (`Activity`) boundaries (5)**:
  - `modbus.poll_cycle` (`Internal`): per Target Server poll cycle in `run`/`poll`, parenting its coalesced `modbus.transaction` spans.
  - `modbus.transaction` (`Client`): per wire ADU exchange in `IModbusTransport` (`target_server`, `server_address`, `server_port`, `unit_id`, `function_code`, `transaction_id`, `outcome`, `modbus_exception_code`, RTT).
  - `modbus.write` (`Internal`): wraps a logical write and any `--verify` read-back (`target_server`, `tag_name`, `verified`, `outcome`).
  - `db.flush_batch` (`Client`): per TimescaleDB `UNNEST` batch flush (`table`, `batch_size`, `db_state`).
  - `db.replay_segment` (`Client`): per Outage Spool segment replay (`session_id`, `batch_size`, `db_state`).
  - *(Extended in [Design Batch / Script execution mode for device profile operations](12-batch-profile-execution.md) with `batch.run` and `batch.step` `Internal` spans.)*
- **Suite-ready `Meter` catalog** (OTel dot-separated naming):
  - **Modbus client (`ips.modbus.client.*`)**: `ips.modbus.client.transactions` (`Counter<long>`, `{transaction}`), `ips.modbus.client.transaction.duration` (`Histogram<double>`, `ms`), `ips.modbus.client.retries` (`Counter<long>`), `ips.modbus.client.reconnects` (`Counter<long>`), `ips.modbus.client.poll.overruns` (`Counter<long>`), `ips.modbus.client.connections.online` (`ObservableGauge<int>`).
  - **Shared IPS DB & Outage Spool (`ips.db.*`, unifying the 8 hooks from [Design database outage resilience, buffering, and replay](08-database-outage-resilience-and-buffering.md) plus write audits, disambiguated across suite apps by `service.name`)**: `ips.db.samples.written` (`Counter<long>`), `ips.db.samples.buffered` (`ObservableGauge<long>`), `ips.db.spool.bytes` (`ObservableGauge<long>`), `ips.db.samples.dropped` (`Counter<long>`, `reason = overflow | permanent`), `ips.db.outage.active` (`ObservableGauge<int>`), `ips.db.reconnect.attempts` (`Counter<long>`), `ips.db.replay.active` (`ObservableGauge<int>`), `ips.db.writes.audited` (`Counter<long>`).

### 3. Console `stderr` Logging, Levels, Precedence, and Runtime Toggling
- **Strict stream isolation**: `Microsoft.Extensions.Logging` writes exclusively to `stderr` (`LogToStandardErrorThreshold = LogLevel.Trace`); `stdout` remains strictly primary command data.
- **Command-aware default levels**: `Warning` for ad-hoc commands (`read`, `write`, `poll`, `bench`, `validate`, `repl`); `Information` for lifecycle milestones in `run`, `batch`, and `db` (Session start/stop, Target Server online/offline transitions, coalescing fallback, DB state transitions, write audits — never per-poll noise).
- **CLI flags, environment variable, and precedence**:
  - Global `--log-level <trace|debug|info|warn|error|none>`, environment variable `IPS_LOG_LEVEL`, and `--verbose` (`-v`) as shorthand for `Debug`.
  - Precedence: explicit `--log-level` / `--verbose` > `IPS_LOG_LEVEL` > command default. Passing both `--log-level` and `--verbose` together fails validation with exit code `2`.
- **Dynamic runtime toggle**: `verbose [on|off]` in `repl` and `run -i` toggles a thread-safe runtime level switch between `Debug` and the startup level without restarting the host; `hex [on|off]` independently toggles wire-level hex-dump capture.
- **Console formatting & `run -i` decoupling**: Single-line UTC timestamped `[yyyy-MM-ddTHH:mm:ss.fffZ] [LVL] ...` honoring `--no-color`, `NO_COLOR`, and `Console.IsErrorRedirected`. In `run -i`, console log entries route through the bounded interactive alert `Channel` from [Design Interactive REPL, live interactive writes, and safety guardrails](10-interactive-repl-writes-and-safety.md) so they never collide with `PrettyPrompt`.
- **Stable `[LoggerMessage]` `EventId` ranges**: `1000–1999` (CLI/Config/Session), `2000–2999` (Modbus Transport/Connection/Polling), `3000–3999` (Writes/Verify/Safety), `4000–4999` (Database/Outage Spool/Replay), `5000–5999` (Logging/Diagnostics).

### 4. `file_logging`, Rolling `.log` Files, Format, and `--hex-dump` Mirroring
- **Top-level Session Manifest properties** (strictly top-level in `session_manifest.jsonc`, not valid inside `defaults` or `target_servers`):
  - `file_logging` (optional bool, default `false`)
  - `file_logging_max_file_size_mb` (optional integer, default `10`, valid `>= 1`)
  - `file_logging_max_files` (optional integer, default `10`, valid `>= 1`)
- **Global CLI overrides & environment variable** (usable on any command; CLI overrides manifest):
  - `--file-logging` (nullable bool, supporting `--file-logging false` / `--no-file-logging` to disable logging even when a manifest sets `"file_logging": true`).
  - `--log-dir <path>` / `IPS_LOG_DIR` (defaults to `Path.Combine(AppContext.BaseDirectory, "logs")`, matching the Outage Spool and `PublishSingleFile`-safe; implicitly enables file logging unless disabled).
  - `--log-file <path>` (implicitly enables file logging to that exact path; mutually exclusive with `--log-dir`, failing with exit code `2` if both are supplied).
  - `--log-format <text|json>` (default `text`).
  - `--log-max-size-mb <N>` and `--log-max-files <N>` (optional CLI overrides for `file_logging_max_file_size_mb` / `file_logging_max_files`; valid `>= 1`, exit code `2` otherwise).
- **Collision-free default filenames**: `<sanitized_session_name>_<yyyyMMddTHHmmssZ>_<short_session_id>.log` in `run`, or `ipsModbusClient_<command>_<yyyyMMddTHHmmssZ>.log` outside `run`.
- **Log formats**:
  - `text` (default): single-line UTC structured text (`<utc_iso8601> [<LVL>] [<Category>] <message> | key=val ...`) directly readable on commissioning laptops.
  - `json` (`--log-format json`): OTel-friendly NDJSON containing `timestamp`, `level`, `category`, `event_id`, `message`, `trace_id`, `span_id`, `service` (`namespace`, `name`, `version`, `instance_id`), `attributes`, and `exception`.
- **Content scope & real-time capture**: Records `Information+` by default (or `Debug+` when `--verbose` is active, or matching explicit `--log-level`), writing immediately in real time even while `run -i` holds the interactive prompt. Whenever both `--hex-dump` and file logging are active, TX/RX wire hex-dump lines mirror into the `.log` file as well as `stderr`.
- **Zero-dependency rolling `ILoggerProvider`**:
  - Writes active logs to `<base>.log`; before exceeding max file size (default `10 MB`), rotates `<base>.log` → `<base>.1.log` … `<base>.<max-1>.log`, deleting older files so total retained files never exceed max file count (default `10`, i.e., `100 MB` default cap). Applies identically to auto-generated names and `--log-file <path>`.
  - Buffers writes through a bounded single-consumer `Channel` (`4,096` entries, `DropOldest` on extreme `--hex-dump` burst with a single dropped-count notice) so disk latency never stalls Modbus polling; flushes immediately on `Warning+`, at least every `1 s` otherwise, and drains cleanly on graceful shutdown.
  - Disk I/O failures degrade gracefully to a `stderr` warning and disable file logging without interrupting Modbus polling or DB ingestion.

### 5. Credential Redaction & Composite `IModbusDiagnosticsSink`
- **Mandatory credential redaction**: Never emit DB credentials (`--db-password`, `IPS_DB_PASSWORD`, `PGPASSWORD`, or `Password`/`Passfile`/`SslPassword` in connection strings) or future OTLP auth headers (`OTEL_EXPORTER_OTLP_HEADERS`) in `stderr`, `.log` files, `Activity` tags, or logged exceptions. Always sanitize connection strings via `NpgsqlConnectionStringBuilder` before logging target DB host/port/database/user.
- **Composite `IModbusDiagnosticsSink`**: Wire a single composite sink into `IModbusTransport` that fans out `OnTransactionCompleted(ModbusTransactionDiagnostics)` to (a) `Meter` counters/histograms, (b) `Activity` span enrichment, (c) `[LoggerMessage]` `Debug` transaction summary, and (d) the `--hex-dump` writer (`stderr` + `.log`), strictly short-circuiting hex string formatting whenever `--hex-dump` is disabled so normal polling incurs zero hex-formatting allocations.
