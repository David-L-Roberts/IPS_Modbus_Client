# Design solution structure, test double architecture, and single-file build contract

Type: grilling
Status: resolved
Blocked by: 06, 08, 09, 10, 11

## Question

With the protocol stack, persistence/buffering layer, CLI/REPL, and observability architecture locked in [Select Modbus TCP stack and define protocol abstraction seam](06-modbus-stack-and-protocol-architecture.md), [Design database outage resilience, buffering, and replay](08-database-outage-resilience-and-buffering.md), [Define CLI taxonomy, output contracts, diagnostics, and bench mode](09-cli-taxonomy-output-diagnostics-and-bench.md), [Design Interactive REPL, live interactive writes, and safety guardrails](10-interactive-repl-writes-and-safety.md), and [Design logging, diagnostics, and OpenTelemetry readiness](11-observability-logging-and-otel.md), define:

- `.NET 8` solution and project layout (`src/` / `tests/` project boundaries, namespaces aligned with the Industrial Protocol Suite, dependency direction, and reusable library boundaries for future IPS apps).
- Test double & verification architecture guaranteeing 100% unit testability with zero external binaries: in-memory duplex `Stream` + `FakeTimeProvider` Modbus TCP harness, `ISampleSpool` / repository test seams (plus optional Docker/Testcontainers integration test boundary for TimescaleDB), `InvocationConfiguration` + `IReplLineReader` CLI/REPL/modal `run -i` testing, and `ActivityListener` / `MeterListener` telemetry assertions.
- Cross-platform `win-x64` / `linux-x64` self-contained single-file publish contract (`PublishSingleFile`, `PublishTrimmed` posture, `TreatWarningsAsErrors=true`, `NuGetAudit`, deterministic versioning, and build/test verification commands).

## Answer

Resolved through grilling rounds 1–3; **Out of scope** in [map.md](../map.md) refined to permit a minimal local dev/test Compose file (no `GLOSSARY.md` changes or ADRs required).

### 1. `.NET 8` Solution Layout, Project Boundaries, and Namespaces
- **Solution file**: Classic `IpsModbusClient.sln` at the repository root (universally compatible across `.NET 8` SDK, Rider, VS 2022, and CI).
- **Namespace convention**: Standard .NET PascalCase **`Ips.Modbus.*`** across C# types and projects, while keeping the OpenTelemetry `ActivitySource`/`Meter` instrumentation scope string `"IPS.Modbus.Client"` established in [Design logging, diagnostics, and OpenTelemetry readiness](11-observability-logging-and-otel.md).
- **Four `src/` projects with a strict acyclic dependency DAG**:
  1. **`src/Ips.Modbus.Protocol`** (`Ips.Modbus.Protocol`): Zero-dependency protocol and wire transport library containing `ModbusPduCodec`, `IModbusTransport`, `ModbusTcpTransport`, `ITcpStreamConnector`, `IModbusClient`, `ModbusClient`, `ModbusExceptionCode`, `ModbusTransactionDiagnostics`, `IModbusDiagnosticsSink`, and register/bit wire codecs & endianness helpers. Directly reusable by future Industrial Protocol Suite apps (`ipsModbusServer`, `ModbusUDP`, `ModbusRTU`).
  2. **`src/Ips.Modbus.Client.Core`** (`Ips.Modbus.Client.Core`): Domain models and orchestration engine — lightweight custom zero-dependency RFC 4180 **Tag Mapping CSV** parser & collect-all validator (~150 LOC, chosen over `CsvHelper` for exact per-column `NA`/error control), **Session Manifest** and **Batch Script** models/validators, linear scaling engine, coalescing planner & `0x02` single-span fallback, **Connection** lifecycle & two-priority write gate, multi-server poller, `OnChange` history filter, `bench` runner, BCL observability (`ActivitySource`/`Meter`/`[LoggerMessage]`, rolling file `ILoggerProvider`, `IObservabilityBuilder`), and persistence/spool abstractions (`ITagHistoryWriter`, `ITagHistoryRepository`, `ISampleSpool`, `ISchemaMigrator`). Depends strictly on `Ips.Modbus.Protocol` + `Microsoft.Extensions.Logging.Abstractions`.
  3. **`src/Ips.Modbus.Client.Persistence`** (`Ips.Modbus.Client.Persistence`): TimescaleDB / PostgreSQL and **Outage Spool** adapter — `Npgsql` 8+ `UNNEST` batch writer, `dbup-postgresql` embedded SQL migrations (sole schema source of truth), `db init` / `db delete-session` / `db replay` services, `IsTransient`/`SqlState` error classifier, and local NDJSON `ISampleSpool` implementation. Depends on `Ips.Modbus.Client.Core`.
  4. **`src/Ips.Modbus.Client.Cli`** (`Ips.Modbus.Client.Cli`, `AssemblyName = ipsModbusClient`, `OutputType = Exe`): Composition root, `System.CommandLine` (`2.0.x`) command tree, `Spectre.Console` human table renderer, `json`/`ndjson`/`csv` writers, `--out`/`--poll-out` stream loggers, `IReplLineReader` (`PrettyPrompt` `4.1.1` / `TextReader` fallback), and modal `run -i` / standalone `repl` command engine. Depends on `Core`, `Persistence`, and `Protocol`.

### 2. Test Double Architecture and Unit vs. Integration Test Layout
- **Test framework & mocking posture**: **`xUnit`** (`xunit`, `xunit.runner.visualstudio`, `Microsoft.NET.Test.Sdk`) with **hand-written deterministic fakes and harnesses** (no reflection-based mocking libraries such as Moq/NSubstitute) and `Microsoft.Extensions.TimeProvider.Testing` (`FakeTimeProvider`).
- **Shared test harness library (`tests/Ips.Modbus.TestSupport`)**:
  - Programmable in-memory duplex `Stream` (`System.IO.Pipelines`) Modbus TCP server harness supporting fragmented reads, MBAP mismatches, timeouts, `0x02`/`0x06`/`0x0B` exceptions, and deterministic `inter_frame_delay_ms` verification with zero real sockets.
  - `InMemorySampleSpool`, `FakeTagHistoryRepository`, `ScriptedReplLineReader`, and `ActivityListener` / `MeterListener` telemetry test collectors.
- **Four offline unit test projects mirroring `src/` 1:1** (100% unit-testable with zero external binaries, zero sockets, and zero Docker):
  1. `tests/Ips.Modbus.Protocol.Tests` — PDU encoding/decoding for all 9 function codes (`0x01`–`0x06`, `0x0F`, `0x10`, `0x16`), exception decoding, MBAP validation, stream desync faulting, `inter_frame_delay_ms`, and `FakeTimeProvider` timeouts.
  2. `tests/Ips.Modbus.Client.Core.Tests` — RFC 4180 CSV parser & collect-all validation, linear scaling & rounding, manifest/batch validation, coalescing & `0x02` fallback, poller state machine & `share_connection`, `OnChange` history filter, outage buffering/replay state machine against fakes, rolling file logger, and `ActivityListener`/`MeterListener` assertions.
  3. `tests/Ips.Modbus.Client.Persistence.Tests` — `IsTransient`/`SqlState` error classifier, NDJSON `ISampleSpool` segment rotation/eviction/crash recovery on temporary directories, 4-tier DB config precedence, and credential redaction.
  4. `tests/Ips.Modbus.Client.Cli.Tests` — `System.CommandLine` `InvocationConfiguration` (`Output`/`Error` `StringWriter`s), full exit-code matrix (`0`–`6`, `130`), `table`/`json`/`ndjson`/`csv` schema snapshots, `--out`/`--poll-out`, `--dry-run`, and `ScriptedReplLineReader` tests for standalone `repl` and modal `run -i`.
- **Opt-in live integration test project (`tests/Ips.Modbus.Client.IntegrationTests`)**:
  - Uses custom xUnit attributes **`[IntegrationFact]`** and **`[IntegrationTheory]`** (paired with `[Trait("Category", "Integration")]`) that check `RUN_INTEGRATION_TESTS == "true"` and **auto-skip with an informative notice** on plain `dotnet test`.
  - Tracked **`integration.runsettings`** at repository root sets `RUN_INTEGRATION_TESTS=true`.
  - Hierarchical configuration resolution: (1) process environment variables / `integration.runsettings`, (2) untracked repo-root `.env` (already gitignored), (3) tracked repo-root `.env.example`. Reuses `ipsModbusClient`'s own `IPS_DB_*` variables (`IPS_DB_HOST`, `IPS_DB_PORT`, `IPS_DB_NAME`, `IPS_DB_USER`, `IPS_DB_PASSWORD`, `IPS_DB_SSL_MODE`, or `IPS_DB_CONNECTION_STRING`) plus `KEEP_TEST_DATA` (default `false`).
  - **Teardown & inspection**: When `KEEP_TEST_DATA=false`, tests clean up every created **Session** via `delete_session(UUID)`; when `KEEP_TEST_DATA=true`, test rows remain in TimescaleDB for inspection in pgAdmin/Grafana.
  - **Three live suites**:
    1. TimescaleDB connectivity & DbUp migration smoke tests (`db init` / auto-migrations, idempotency, `tag_samples` hypertable, `v_tag_samples`).
    2. Persistence, **Outage Spool** replay, & Grafana SQL verification (`UNNEST` ingestion across all 11 `DataType`s, `ON CONFLICT DO NOTHING` disk-spool replay, **Write Audit Record** persistence, `delete_session(UUID)`, and execution of all 5 Grafana reference queries from [Design TimescaleDB schema, Session lifecycle, and history filtering](05-timescaledb-schema-session-and-history.md)).
    3. Live loopback TCP end-to-end tests using an in-process `TcpListener` on `127.0.0.1:0` (zero external Modbus simulator binaries) exercising real sockets, pinned `client_port` reconnects, `run`, `batch`, and `bench` end-to-end into TimescaleDB.
- **Minimal local dev/test Docker Compose**:
  - Tracked `docker-compose.yml` at repo root defining only two services: **`timescaledb`** (`timescale/timescaledb:latest-pg16`, port `5432`, `pg_isready` healthcheck, dev credentials aligned with `.env.example`, e.g., `IPS_DB_NAME=ips_modbus`, `IPS_DB_USER=ips_dev`, `IPS_DB_PASSWORD=ips_dev_password`) and **`pgadmin`** (`dpage/pgadmin4`, port `5050`, mounting `docker/pgConfigs/servers.json` preconfigured for `timescaledb:5432`).
  - **Single schema source of truth**: Do **not** mount duplicate `docker/sql/*.sql` init scripts into `timescaledb`; schema creation and evolution live strictly in `Ips.Modbus.Client.Persistence`'s embedded DbUp migrations.

### 3. Cross-Platform Single-File Publish, MSBuild Hygiene, and Verification Contract
- **Self-contained single-file publish (`win-x64` & `linux-x64`)**:
  - `SelfContained=true`, `PublishSingleFile=true`, `EnableCompressionInSingleFile=true`, `IncludeNativeLibrariesForSelfExtract=true`, **`PublishTrimmed=false`** (eliminating trim warnings and runtime reflection breakage in `dbup-postgresql`, `Npgsql`, `Spectre.Console`, and `PrettyPrompt` under `TreatWarningsAsErrors=true`), and **`PublishReadyToRun=false`** (enabling portable builds of both `win-x64` and `linux-x64` from either Linux or Windows without cross-OS `crossgen2`).
- **Repo-wide MSBuild & dependency hygiene**:
  - `Directory.Build.props`: `TargetFramework=net8.0`, `LangVersion=12`, `Nullable=enable`, `ImplicitUsings=enable`, `TreatWarningsAsErrors=true`, `AnalysisLevel=latest-recommended`, `EnforceCodeStyleInBuild=true`, `Deterministic=true`, `ContinuousIntegrationBuild=true` (when `CI=true`), `NuGetAudit=true`, `NuGetAuditMode=all`, `NuGetAuditLevel=moderate`.
  - `Directory.Packages.props`: Central Package Management (`ManagePackageVersionsCentrally=true`) pinning exact NuGet package versions across `src/` and `tests/`.
  - `.editorconfig`: Enforced code-style rules aligned with `EnforceCodeStyleInBuild=true`.
  - `global.json`: `"version": "8.0.100"` with `"rollForward": "latestMajor"` so builds work cleanly on `.NET 8` SDK machines as well as newer installed SDKs (e.g., `.NET 10` SDK).
  - **Deterministic versioning**: SemVer `<VersionPrefix>0.1.0</VersionPrefix>` in `Directory.Build.props` (overridable via `-p:Version=...`), embedding the git commit SHA in `InformationalVersion` (surfaced by `ipsModbusClient --version` and OTel `service.version`).
- **Standard verification command contract**:
  1. **Zero-warning build**: `dotnet build IpsModbusClient.sln -c Release`
  2. **Offline unit tests** (auto-skips integration tests; zero external binaries/Docker): `dotnet test IpsModbusClient.sln -c Release --no-build`
  3. **Dual-RID single-file publish + host-OS smoke check**:
     - `dotnet publish src/Ips.Modbus.Client.Cli -c Release -r linux-x64 -o publish/linux-x64`
     - `dotnet publish src/Ips.Modbus.Client.Cli -c Release -r win-x64 -o publish/win-x64`
     - Smoke-test the host-OS single-file executable (`--version`, `--help`, and `validate --manifest <sample>`).
  4. **Opt-in live integration tests** (after `docker compose up -d` or configuring `.env`):
     - `dotnet test IpsModbusClient.sln -c Release --settings integration.runsettings` (unit + integration)
     - `dotnet test IpsModbusClient.sln -c Release --settings integration.runsettings --filter "Category=Integration"` (integration only)
  5. **Coverage posture**: Informational collection via `--collect:"XPlat Code Coverage"`, enforcing mandatory behavior/scenario unit test suites per subsystem rather than a rigid global percentage gate.
