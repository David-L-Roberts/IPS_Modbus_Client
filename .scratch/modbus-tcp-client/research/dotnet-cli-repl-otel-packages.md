# .NET 8 Ecosystem Research: CLI, REPL, CSV, and OpenTelemetry Packages for `ipsModbusClient`

> **Target Context:** `.NET 8.0` (`net8.0`), C#, `TreatWarningsAsErrors=true`, identical execution on `win-x64` and `linux-x64`, `PublishSingleFile=true` / `PublishTrimmed=true` compatibility, strict priority on **Maintainability, Observability, Testability, and Extensibility**, and unit-testability without external binaries.

---

## Executive Summary & Recommended v1 Stack

| Area | Recommended v1 Choice | Alternative / Runner-Up | Why |
| :--- | :--- | :--- | :--- |
| **CLI Parsing** | **`System.CommandLine` (`2.0.0`)** | `CliFx` (`3.0.1`) | Official Microsoft parser, targets `net8.0` with zero dependencies, trim/AOT-friendly (without `NamingConventionBinder`), native `InvocationConfiguration.Output`/`Error` stream isolation for testing and `stdout`/`stderr` separation, and `SetAction` returning `int` exit codes. |
| **Console Rendering (One-Shot / Poll)** | **`Spectre.Console` (`0.55.0`)** for human tables + **`TextWriter` (`Console.Out`)** for `--format json`/`csv` | Plain `TextWriter` only | Clean aligned tables for humans; bypassing `AnsiConsole` for `--format json`/`csv` guarantees zero ANSI escape sequence leakage into pipes. Separate `AnsiConsole.Create` instance on `Console.Error` keeps diagnostics on `stderr`. |
| **Interactive REPL** | **Custom REPL loop + `System.Threading.Channels` output coordinator** (or **`PrettyPrompt` `4.1.1`** with paused background writes) | `Spectre.Console` `Live` (non-REPL `poll` only) | Neither `Spectre.Console.Live` nor `PrettyPrompt.ReadLineAsync` supports concurrent `Console.WriteLine` from background polling threads without corrupting cursor/render state. An explicit prompt-vs-watch state machine or `Channel`-serialized output prevents terminal corruption across Windows and Linux. |
| **CSV Parsing** | **`CsvHelper` (`34.1.0`)** with `[CsvRecord]` source gen — **or** lightweight custom RFC 4180 parser | `CsvHelper` (`33.x` reflection) | `CsvHelper` `34.1.0` targets `net8.0`, is `IsTrimmable`/`IsAotCompatible` via `[CsvRecord]` source generation, and supports `CsvReaderOptions.NullValues = ["NA"]`. However, for a single fixed 15-column schema with domain value-object validation (`Address`, `Access`, `HistoryMode`, `NA` per-column rules), a ~150-line custom RFC 4180 parser avoids external dependencies and gives total control over row/column error reporting. |
| **Observability & Telemetry** | **`Microsoft.Extensions.Logging` + `[LoggerMessage]`** + **`System.Diagnostics.ActivitySource` & `Meter`** (no-op by default) | Full `OpenTelemetry` OTLP SDK enabled by default | BCL `ActivitySource` and `Meter` have **zero NuGet overhead**, are 100% trim-safe, and short-circuit in nanoseconds when no listener is attached. `LogToStandardErrorThreshold` routes logs to `stderr`. Keep `OpenTelemetry` + OTLP (`HttpProtobuf`) opt-in so one-shot CLI invocations do not pay startup/binary-size or shutdown-flush penalties. |

---

## 1. CLI Parsing (`System.CommandLine` vs `Spectre.Console.Cli` vs `CliFx`)

### Package Status, Versions & `.NET 8.0` Compatibility

| Package | Version Verified | Target Frameworks (`net8.0` Status) | Dependencies | Single-File & Trimming (`PublishTrimmed=true`) |
| :--- | :--- | :--- | :--- | :--- |
| **`System.CommandLine`** | `2.0.0` (stable); `3.0.0` (newer major) | `2.0.0` targets `net8.0` (0 deps) and `netstandard2.0` (`System.Memory >= 4.5.5`). `3.0.0` targets `net10.0` and `netstandard2.0` (`System.Memory >= 4.6.3`). | None on `net8.0` (`2.0.0`) | **Trim-friendly & AOT-compatible** (core API avoids runtime reflection; historical `IL2104`/`IL2077` warnings came from the separate `NamingConventionBinder` in early betas). |
| **`Spectre.Console.Cli`** | `0.57.2` | Targets `net8.0` and `netstandard2.0` (plus newer TFMs). | Pulls `Spectre.Console` | **Not trim-safe out of the box.** Relies on runtime reflection for command discovery, settings binding, and type conversion; triggers `IL2104`/`IL3053` warnings and can fail at runtime (`Could not find a constructor...` / `Could not get settings type...`) under aggressive trimming. |
| **`CliFx`** | `3.0.1` | Targets `netstandard2.0` and modern .NET (compatible with `net8.0`). | Zero external dependencies | **Trim-safe & Native AOT-compatible in v3+.** Replaced v2 runtime reflection with Roslyn source generators (commands must be `partial` using `CliFx.Binding`). |

> [!IMPORTANT]
> **Version & Servicing Note for `System.CommandLine`:**
> `System.CommandLine` follows the .NET runtime servicing model where only the latest patch/version of a track is actively supported, and NuGet Audit flags older versions if CVEs are published. Specifically, `2.0.0` and `2.0.1` had vulnerability/advisory tracking in the repo lifecycle, while `3.0.0` targets `net10.0` and `netstandard2.0`. When adopting `System.CommandLine` on `net8.0`, verify the latest unflagged `2.0.x` or `3.0.x` (`netstandard2.0`-compatible) patch on NuGet during project initialization so `NuGetAudit` passes with `TreatWarningsAsErrors=true`.

### Architecture & Ergonomics for `ipsModbusClient`

1. **Multi-subcommand routing (`read`, `write`, `poll`, `run`, `repl`, `batch`, `bench`):**
   - **`System.CommandLine`:** Explicit imperative tree (`RootCommand`, `Command`, `Option<T>`, `Argument<T>`). Handles POSIX and Windows conventions (`--flag`, `-f`, `/f` if enabled, response files, shell tab completion). Subcommand handlers bind via `command.SetAction(Func<ParseResult, CancellationToken, Task<int>>)` and extract strongly typed values with `parseResult.GetValue(option)`.
   - **`CliFx` (`3.0.1`):** Class-first `[Command("read")]` on `public partial class ReadCommand : ICommand`, `[CommandOption]`, `[CommandParameter]` from `CliFx.Binding`. Clean separation of Binding → Activation → Execution, built-in `Ctrl-C` cancellation (`console.RegisterCancellationHandler()`), and compile-time Roslyn analyzers.
   - **`Spectre.Console.Cli` (`0.57.2`):** Class-first `Command<TSettings>` / `AsyncCommand<TSettings>`, optional DI via `Spectre.Console.Cli.Extensions.DependencyInjection`, built-in help rendering via `Spectre.Console`.
2. **Exit codes & validation:**
   - All three support returning explicit `int` exit codes (mapping cleanly to success `0`, CLI/validation errors, TCP timeout/connection failures, Modbus protocol exceptions, and `--verify` mismatch).
   - `System.CommandLine` supports custom `Option<T>.Validators` / `Command.Validators` (returning parse errors before handler execution) and `InvocationConfiguration.EnableDefaultExceptionHandler`.
3. **Clean `stdout` / `stderr` separation & Unit Testability:**
   - **`System.CommandLine`:** `InvocationConfiguration` exposes `TextWriter Output` and `TextWriter Error`. Tests pass `StringWriter` instances to `parseResult.InvokeAsync(new InvocationConfiguration { Output = outWriter, Error = errWriter })` without touching global `Console.Out`/`Console.Error` or spawning subprocesses.
   - **`CliFx`:** Every command receives `IConsole console` (`console.Output`, `console.Error`), testable via `CliFx.Infrastructure` in-memory fake consoles.
   - **`Spectre.Console.Cli`:** Tested via `Spectre.Console.Cli.Testing` (`CommandAppTester`), though static `AnsiConsole` calls inside commands defeat isolation unless `IAnsiConsole` is injected.

### Verdict on CLI Parsing
- Choose **`System.CommandLine`** if you want an official Microsoft package with zero runtime reflection, first-class `TextWriter` injection (`InvocationConfiguration`), and zero third-party dependency risk—while pairing cleanly with `Spectre.Console` only for human table formatting.
- Choose **`CliFx` (`3.0.1`)** if the team strongly prefers class-per-subcommand (`partial class`) declarative attributes and wants zero-dependency source-generated trimming safety.
- **Avoid `Spectre.Console.Cli`** if `<PublishTrimmed>true</PublishTrimmed>` with zero trim warnings (`TreatWarningsAsErrors=true`) is a hard release requirement, due to its reflection-based command/settings activation.

---

## 2. Interactive REPL & Console Rendering

The hardest terminal requirement in `ipsModbusClient` is **concurrent background output**: e.g., `poll` or `repl` (`watch`) emitting live register updates and structured diagnostics/logs across both Windows (`win-x64`) and Linux (`linux-x64`) terminals without corrupting an active input line.

### Option Analysis

| Library / Approach | Version & `net8.0` Status | Strengths | Concurrency & Background Output Behavior | Single-File / Trimming |
| :--- | :--- | :--- | :--- | :--- |
| **`Spectre.Console`** | `0.55.0` (`net8.0`, `netstandard2.0`) | Rich `Table`, colors/markup, `Live`, `Status`, `Progress`. Supports isolated `stdout`/`stderr` via `AnsiConsole.Create(new AnsiConsoleSettings { Out = new AnsiConsoleOutput(Console.Error) })`. | **Not thread-safe.** Official docs explicitly warn: *"Live display is not thread safe. Using it together with other interactive components such as prompts, progress displays, or status displays is not supported."* Calling `AnsiConsole.WriteLine` from background threads while `Live` runs breaks cursor positioning. Within a single `Live` loop (non-REPL `poll`), shared state must be guarded with `lock` before calling `ctx.Refresh()`. | `PublishSingleFile=true` works (embedded resources need manifest streams). `Spectre.Console` core rendering works with trimming; `Spectre.Console.Cli` has reflection issues. |
| **`PrettyPrompt`** | `4.1.1` (widely used on `net8.0`); `5.x`–`6.0.5` target newer TFMs (`6.0.5` targets `.NET 10.0`) | Cross-platform Win/Linux replacement for `Console.ReadLine()` with syntax highlighting, autocomplete menus, persistent history, multi-line editing, flicker-free diff rendering, and `CancellationToken` on `Ctrl-C`. | **Breaks on concurrent writes.** `PrettyPrompt` tracks cursor position and diffs inline lines; arbitrary background `Console.WriteLine()` calls while `ReadLineAsync()` is awaiting input corrupt terminal UI state. `IPromptCallbacks` does **not** intercept background writes out of the box. Requires canceling/yielding the prompt or buffering background messages into a thread-safe queue flushed between prompt submissions. | Recent versions added AOT/trimming annotations (`PublishTrimmed=true` / `PublishAot=true`). |
| **`ReadLine`** (`tonerdo/ReadLine`) | `2.0.1` (last released **June 2018**, `netstandard1.3`/`2.0`) | Simple drop-in `ReadLine.Read()` with history and tab completion. | **Unmaintained** since 2018; synchronous blocking API (`Read()`) with no native `CancellationToken` or background-output coordination. | Legacy `netstandard`; no AOT/trimming validation. |
| **Custom REPL + `Channel` / State-Machine** | Built-in BCL (`System.Console`, `System.Threading.Channels`) | Zero dependencies, 100% deterministic unit testing via injected `TextReader`/`TextWriter`, identical behavior when stdin is piped vs interactive TTY. | Can cleanly separate **Prompt State** (waiting for command) from **Watch/Stream State** (live updates until `Enter`/`Ctrl-C` cancels), OR buffer async events in a `Channel<T>` drained before each prompt render. | 100% trim- and single-file-safe. |

### Recommended Design for `ipsModbusClient`

1. **Strict Output Mode Separation:**
   - **Machine mode (`--format json` / `csv`)**: Write directly to `TextWriter` (`stdout`), never through `Spectre.Console`. Route all human diagnostics, `--verbose`/`--hex-dump`, and errors to `stderr` (either plain `Console.Error` or a dedicated `AnsiConsole.Create` bound to `Console.Error` when `Console.IsErrorRedirected == false`).
   - **One-shot / Continuous `poll` mode (non-interactive):** Use `Spectre.Console` `Table` (and `AnsiConsole.Live` for fixed-interval dashboard updates in TTY terminals, guarded by a single synchronization lock/`Channel` consumer), falling back to plain line-oriented output when `Console.IsOutputRedirected` is true.
2. **Interactive REPL (`repl`) Concurrency Model:**
   - **Do not** allow background polling threads to write directly to `stdout` while a prompt (`PrettyPrompt` or `Console.ReadLine`) is active.
   - Adopt an explicit **modal command/watch model** (recommended for v1 simplicity & zero garbled terminals):
     - At the `mb>` prompt, the user types `connect`, `read`, `write`, or `watch <tag/addr>`.
     - While `watch` is active, `Spectre.Console.Live` or line-by-line streaming owns the terminal until the user presses `Ctrl-C` or `Enter` (canceling the watch `CancellationToken`), after which control returns cleanly to the prompt.
     - Background connection/session alerts generated while idle at the prompt are pushed to a bounded `Channel<string>` and flushed synchronously right before re-displaying `mb>` (or on command completion).
   - If rich history and tab completion for tag names/commands are desired in the REPL, use **`PrettyPrompt` `4.1.1`** (pinned for `net8.0`) over `ReadLine` `2.0.1` (abandoned since 2018), keeping the same modal `watch` pattern so `ReadLineAsync()` never races with background writes.

---

## 3. CSV Parsing (`CsvHelper` vs Lightweight Custom Parser)

`ipsModbusClient`'s `tag_mapping_csv` has a fixed, well-defined 15-column schema (`Protocol`, `Address`, `TagName`, `Access`, `DataType`, `Endianness`, `ScaleMultiplier`, `ScaleOffset`, `Units`, `PollMultiplier`, `HistoryMode`, `HistoryDeadband`, `HistoryMinSampleTimeMs`, `HistoryMaxSampleTimeMs`, `Description`) with:
- Case-sensitive/enum-backed domain fields (`Protocol`, `Access`, `DataType`, `Endianness`, `HistoryMode`),
- Optional blank defaults (`Endianness` → `ABCD`, `Access` → `RO`, `HistoryMode` → `OnChange`),
- **`NA` sentinel values** in numeric/optional columns (e.g., `HistoryDeadband=NA`, `HistoryMinSampleTimeMs=NA`, `HistoryMaxSampleTimeMs=NA`),
- Protocol filtering & fail-fast validation with actionable row/column error messages.

### Option Comparison

| Option | Version & `net8.0` Status | `NA` Sentinel & Typed Parsing | Row/Column Error Reporting | Trimming & Single-File (`net8.0`) |
| :--- | :--- | :--- | :--- | :--- |
| **`CsvHelper`** | `34.1.0` (`net8.0` natively supported; major rewrite from `33.x`) | **`CsvReaderOptions { NullValues = ["NULL", "NA"] }`** handles `NA` automatically on nullable properties (`double?`, `int?`). Supports `ISpanParsable<T>`, `[CsvColumn]`, `[CsvIgnore]`, and `[CsvConverter]`. Note: `GetString(idx)` returns `""` for null; use `reader.IsNull(idx)` / `GetStringOrNull(idx)` for manual reads. | Throws `ReadingException` / `TypeConverterException` with row/column context, which must be caught and mapped into domain validation errors so users see field names, line numbers, and expected values cleanly. | **`IsTrimmable` & `IsAotCompatible` in v34+.** Uses `[CsvRecord]` Roslyn source generator on `partial` types—zero reflection. (Avoid `dynamic`, which requires `Microsoft.CSharp`.) |
| **`Microsoft.VisualBasic.FileIO.TextFieldParser`** | Built into .NET 8 BCL (`Microsoft.VisualBasic.Core.dll`) | Manual per-column parsing after `ReadFields()`. | Manual tracking of `LineNumber` + column index. | **Not recommended for trimmed apps.** Cross-platform on Linux/Windows in .NET 8, but `Microsoft.VisualBasic.Core` is not optimized for `PublishTrimmed=true` and can emit trim warnings / bloat single-file output. |
| **Lightweight Custom RFC 4180 Parser** | Zero packages (pure C# `.NET 8`, `ReadOnlySpan<char>` / `TextReader`) | Direct, explicit per-column helper (e.g., `ParseOptionalDouble(cell, row, col)` accepting `"NA"` or blank, and `Enum.TryParse` / explicit switch into strongly typed domain value objects). | **Best-in-class control:** Can accumulate **all** validation errors across rows (with 1-based line number, column name, raw cell value, and tag name) in one pass instead of failing on the first `TypeConverterException`. | **100% trim-safe, zero warnings, zero binary overhead.** |

### Trade-offs & Verdict on CSV Parsing
- **`CsvHelper` (`34.1.0`)** is a strong off-the-shelf option **only if** you use the v34 `[CsvRecord]` source generator on `partial` DTOs (not legacy v33 reflection `ClassMap<T>`, which breaks trimming). Watch out for one subtle v34 semantics trap: `NullValues = ["NA"]` makes `"NA"` parse to `null` across all nullable fields globally in `CsvReaderOptions`, whereas in `tag_mapping_csv` `"NA"` is valid for `HistoryDeadband` / `HistoryMinSampleTimeMs` / `HistoryMaxSampleTimeMs` / `ScaleMultiplier`? (No—`"NA"` in `Protocol`, `Address`, `TagName`, or `ScaleMultiplier` should be rejected as invalid, not silently treated as `null`!).
- **Recommendation for v1:** A **lightweight custom RFC 4180 CSV parser** (~120–180 lines, unit-tested for quoted commas, escaped quotes `""`, CRLF/LF, BOM, missing columns, extra columns, `NA` sentinels per column, and multi-error aggregation) is simpler, smaller, completely trim-safe, and gives exact domain validation diagnostics without fighting `CsvHelper` v34's global `NullValues` or exception wrapping. If future requirements expand to arbitrary user-defined CSV export/import formats, `CsvHelper 34.1.0` (`[CsvRecord]`) is the right drop-in upgrade.

---

## 4. OpenTelemetry in `.NET 8` CLI Apps

### Built-in `.NET 8` Primitives vs Full OpenTelemetry SDK

| Layer | Packages Required | Runtime / Startup / Binary Overhead | Trimming & Single-File (`net8.0`) | Behavior When Unconfigured |
| :--- | :--- | :--- | :--- | :--- |
| **1. Structured Logging (`Microsoft.Extensions.Logging` + `[LoggerMessage]`)** | `Microsoft.Extensions.Logging` + `Microsoft.Extensions.Logging.Console` (`8.0.x`) | Minimal (~few hundred KB); `[LoggerMessage]` source generator eliminates boxing, `object[]` allocations, and runtime template parsing. | Fully trim-safe (`[LoggerMessage]` is compile-time generated). | Writes structured console/JSON logs; `LogToStandardErrorThreshold = LogLevel.Error` (or `Trace` when `--format json`/`csv` is active) keeps `stdout` pure. |
| **2. Instrumentation Hooks (`ActivitySource` & `Meter`)** | **None** — built into .NET 8 BCL (`System.Diagnostics.DiagnosticSource`) | **Near-zero overhead:** `ActivitySource.StartActivity()` returns `null` (<100 ns) when no `ActivityListener` is subscribed; `Counter<T>.Add()` / `Histogram<T>.Record()` short-circuit in nanoseconds when no `MeterListener` is active. | 100% trim-safe & AOT-safe. | **True no-op** unless an SDK listener or `dotnet-counters` / `dotnet-trace` attaches. |
| **3. OpenTelemetry SDK + OTLP Exporter** | `OpenTelemetry` / `OpenTelemetry.Extensions.Hosting` + `OpenTelemetry.Exporter.OpenTelemetryProtocol` | **Non-trivial for a CLI:** Adds protobuf serialization, batch export background threads, and (if using default `Grpc` protocol on modern .NET) `Grpc.Net.Client` + HTTP/2 channel stack. Requires explicit `TracerProvider`/`MeterProvider`/`LoggerProvider` disposal on exit to flush batches, which can stall short-lived one-shot commands if the collector endpoint is unreachable. | Modern `opentelemetry-dotnet` packages support trimming/AOT and source-generated option binding. **`HttpProtobuf`** (`OtlpExportProtocol.HttpProtobuf`) uses `HttpClient` + lightweight protobuf and yields a **noticeably smaller trimmed binary** than `Grpc`. | No-op only if not registered, or drops/retries batches in background if endpoint is down. |

> [!WARNING]
> **Critical `.NET 8.0` Version Compatibility Trap in `OpenTelemetry` NuGet Packages:**
> Starting with **`OpenTelemetry` `1.21.0`** (and matching exporters such as `OpenTelemetry.Exporter.OpenTelemetryProtocol` `1.21.0`), the `opentelemetry-dotnet` project **dropped `net8.0` (and `net9.0`) explicit target frameworks** in favor of `.NET 10.0` / `.NET 11.0` (retaining `netstandard2.0` / `net462` fallbacks, which pull `Microsoft.Extensions.*` `10.0`/`11.0` transitive dependencies).
> If you add the OpenTelemetry SDK to a `net8.0` project, evaluate pinning to the **`1.14.0`–`1.15.x` / pre-`1.21.0` line** (where `1.14.0` explicitly aligns `net8.0` with `8.0.x` `Microsoft.Extensions.*` abstractions) or audit the transitive dependency graph before upgrading to `1.21.0+`.

### What to Include in v1 vs Defer / Make Opt-In

1. **Seamless & Mandatory in v1 (Zero/Minimal Overhead):**
   - **`Microsoft.Extensions.Logging`** with compile-time **`[LoggerMessage]`** partial methods for all protocol TX/RX hex dumps, retry/reconnect events, CSV validation diagnostics, and DB write failures.
   - Configure console logging with **`LogToStandardErrorThreshold`** (set to `LogLevel.Trace` during `--format json`/`csv` one-shot/poll commands, or `LogLevel.Error` in human/service modes) so logs never corrupt piped data on `stdout`.
   - Embed **BCL `System.Diagnostics.ActivitySource`** (e.g., spans around Modbus request/response transactions, poll cycles, and DB batch flushes) and **`System.Diagnostics.Metrics.Meter`** (counters/histograms for Modbus TPS, round-trip latency ms, timeouts, exceptions, and reconnects—which directly powers `bench` and future observability). Because these are zero-dependency BCL APIs, they cost nanoseconds when no listener is attached and require no OTLP exporter to unit-test (`ActivityListener` / `MeterListener` in xUnit).
   - Enable `ActivityTraceId` / `ActivitySpanId` log correlation natively when a listener is present.
2. **Defer or Gate Behind Explicit Opt-In Flag/Env Var (`--otel` / `OTEL_EXPORTER_OTLP_ENDPOINT`):**
   - **OTLP Export (`OpenTelemetry.Exporter.OpenTelemetryProtocol`):** Do **not** activate an OTLP exporter by default for short-lived one-shot commands (`mbclient read ...`). In `run`/`poll`/`batch` daemon-style sessions, if OTLP export is requested in v1 or v1.1, prefer **`OtlpExportProtocol.HttpProtobuf`** over `Grpc` to minimize trimmed single-file binary size and avoid firewall/HTTP2 proxy issues, and ensure providers are only constructed when `OTEL_EXPORTER_OTLP_ENDPOINT` (or an explicit CLI flag) is configured.

---

## Primary Sources & References

### CLI Parsing
- NuGet Gallery — `System.CommandLine` (`2.0.0`, `3.0.0`): <https://www.nuget.org/packages/System.CommandLine>
- GitHub — `dotnet/command-line-api` (servicing, trimming/AOT, `2.0`/`3.0` status): <https://github.com/dotnet/command-line-api>
- Microsoft Learn — `System.CommandLine` (`SetAction`, `ParseResult`, `InvocationConfiguration.Output`/`Error`, trim-friendly design): <https://learn.microsoft.com/en-us/dotnet/standard/commandline/>
- NuGet Gallery — `Spectre.Console.Cli` (`0.57.2`): <https://www.nuget.org/packages/Spectre.Console.Cli>
- GitHub — `spectreconsole/spectre.console` (trimming/AOT issues `IL2104`/`IL3053` and reflection binding): <https://github.com/spectreconsole/spectre.console>
- NuGet Gallery — `CliFx` (`3.0.1`): <https://www.nuget.org/packages/CliFx>
- GitHub — `Tyrrrz/CliFx` (v3 source generators, `CliFx.Binding`, `partial` commands, AOT/trimming): <https://github.com/Tyrrrz/CliFx>

### Interactive REPL & Console Rendering
- NuGet Gallery — `Spectre.Console` (`0.55.0`): <https://www.nuget.org/packages/Spectre.Console>
- Spectre.Console Official Docs — `Live` display, thread-safety warnings, `AnsiConsole.Create` for `stderr`: <https://spectreconsole.net>
- NuGet Gallery — `PrettyPrompt` (`4.1.1` for `net8.0`, `5.x`/`6.0.5`): <https://www.nuget.org/packages/PrettyPrompt>
- GitHub — `waf/PrettyPrompt` (`ReadLineAsync`, `IPromptCallbacks`, AOT compatibility): <https://github.com/waf/PrettyPrompt>
- NuGet Gallery — `ReadLine` (`2.0.1`, June 2018): <https://www.nuget.org/packages/ReadLine>

### CSV Parsing
- NuGet Gallery — `CsvHelper` (`34.1.0`): <https://www.nuget.org/packages/CsvHelper>
- CsvHelper Docs — v34 migration, `[CsvRecord]` source generator, `CsvReaderOptions.NullValues`, `IsTrimmable`: <https://joshclose.github.io/CsvHelper/>
- GitHub — `JoshClose/CsvHelper`: <https://github.com/JoshClose/CsvHelper>
- Microsoft Learn — `Microsoft.VisualBasic.FileIO.TextFieldParser` & .NET 8 trimming: <https://learn.microsoft.com/en-us/dotnet/api/microsoft.visualbasic.fileio.textfieldparser>

### OpenTelemetry & Logging in `.NET 8`
- Microsoft Learn — High-performance logging (`[LoggerMessage]` source generator): <https://learn.microsoft.com/en-us/dotnet/core/extensions/high-performance-logging>
- Microsoft Learn — `ConsoleLoggerOptions.LogToStandardErrorThreshold`: <https://learn.microsoft.com/en-us/dotnet/core/extensions/console-log-formatter>
- Microsoft Learn — `System.Diagnostics.ActivitySource` and `System.Diagnostics.Metrics` instrumentation: <https://learn.microsoft.com/en-us/dotnet/core/diagnostics/distributed-tracing-instrumentation-walkthroughs>
- NuGet Gallery — `OpenTelemetry`, `OpenTelemetry.Extensions.Hosting`, `OpenTelemetry.Exporter.OpenTelemetryProtocol`: <https://www.nuget.org/packages/OpenTelemetry.Exporter.OpenTelemetryProtocol>
- GitHub — `open-telemetry/opentelemetry-dotnet` releases & PR #6899 (`1.21.0` dropping `net8.0`/`net9.0` TFM support; `1.14.0` `net8.0` alignment; `HttpProtobuf` vs `Grpc` & trimming): <https://github.com/open-telemetry/opentelemetry-dotnet/releases>
- OpenTelemetry Docs — .NET OTLP Exporter (`Grpc` vs `HttpProtobuf`): <https://opentelemetry.io/docs/languages/dotnet/exporters/>
