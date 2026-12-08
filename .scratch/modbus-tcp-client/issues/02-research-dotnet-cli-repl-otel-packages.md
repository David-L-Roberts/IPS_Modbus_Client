# Evaluate .NET 8 CLI, REPL, CSV, and OpenTelemetry packages

Type: research
Status: resolved

## Question

Evaluate primary-source .NET 8 ecosystem options for `ipsModbusClient` (including single-file publish & trimming behavior on `win-x64`/`linux-x64`):

- **CLI parsing**: `System.CommandLine` (current stable/GA status for .NET 8) vs `Spectre.Console.Cli` vs `CliFx` for multi-subcommand apps (`read`, `write`, `poll`, `run`, `repl`, `batch`, `bench`), validation, exit codes, and clean stdout/stderr separation.
- **Interactive REPL & console rendering**: `Spectre.Console`, `PrettyPrompt` / `ReadLine`, or custom console loop — specifically handling concurrent background polling/log output without corrupting an active interactive prompt across Windows and Linux terminals.
- **CSV parsing**: `CsvHelper` vs lightweight custom parser for strongly typed parsing, `NA` sentinel values, and row/column validation error reporting.
- **OpenTelemetry in .NET 8 CLI apps**: `Microsoft.Extensions.Logging` + `OpenTelemetry` SDK (`AddOpenTelemetry`), `System.Diagnostics.ActivitySource`, `System.Diagnostics.Metrics.Meter`, and OTLP exporter — identifying what is seamless to include in v1 (e.g., OTel-compliant structured logs and no-op-by-default metrics/trace hooks) versus what adds non-trivial runtime/size overhead.

## Answer

Primary-source evaluation of `.NET 8.0` CLI, REPL, CSV, and OpenTelemetry packages (with `win-x64` / `linux-x64` single-file and trimming compatibility) is captured in [dotnet-cli-repl-otel-packages.md](../research/dotnet-cli-repl-otel-packages.md).

Key findings:
- **CLI parsing**: `System.CommandLine` (`2.0.0`, `net8.0`, 0 dependencies) and `CliFx` (`3.0.1`, Roslyn source-generated binding) are trim/single-file-safe and cleanly support multi-subcommand apps, exit codes, and `TextWriter`/`IConsole` test injection. `Spectre.Console.Cli` (`0.57.2`) uses runtime reflection that causes trim warnings/failures under `PublishTrimmed=true`.
- **REPL & console concurrency**: Neither `Spectre.Console` (`0.55.0` — `Live`/`Progress` not thread-safe) nor `PrettyPrompt` (`4.1.1` — diff renderer breaks on concurrent `Console.WriteLine`) safely handles arbitrary background writes over an active prompt; `ReadLine` (`2.0.1`) is unmaintained (2018). A modal REPL loop coordinated via `System.Threading.Channels` avoids terminal corruption across Windows and Linux, while isolating `AnsiConsole` to `Console.Error` keeps `--format json`/`csv` on `Console.Out` uncorrupted.
- **CSV parsing**: A ~150-line custom RFC 4180 parser avoids `CsvHelper` (`34.1.0` `[CsvRecord]`) global `NullValues` ambiguity on `NA` and gives single-pass multi-error row/column validation with zero trimming dependencies.
- **OpenTelemetry**: `[LoggerMessage]` source-generated `Microsoft.Extensions.Logging` (`LogToStandardErrorThreshold`) + zero-dependency BCL `ActivitySource` and `Meter` hooks are seamless in v1 (near-zero no-op overhead when unconfigured), while full `OpenTelemetry` SDK + `HttpProtobuf` OTLP exporter should remain opt-in (and pinned pre-`1.21.0` for explicit `net8.0` TFM alignment).
