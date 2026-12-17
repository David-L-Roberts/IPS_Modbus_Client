# Design solution structure, test double architecture, and single-file build contract

Type: grilling
Status: open
Blocked by: 06, 08, 09, 10, 11

## Question

With the protocol stack, persistence/buffering layer, CLI/REPL, and observability architecture locked in [Select Modbus TCP stack and define protocol abstraction seam](06-modbus-stack-and-protocol-architecture.md), [Design database outage resilience, buffering, and replay](08-database-outage-resilience-and-buffering.md), [Define CLI taxonomy, output contracts, diagnostics, and bench mode](09-cli-taxonomy-output-diagnostics-and-bench.md), [Design Interactive REPL, live interactive writes, and safety guardrails](10-interactive-repl-writes-and-safety.md), and [Design logging, diagnostics, and OpenTelemetry readiness](11-observability-logging-and-otel.md), define:

- `.NET 8` solution and project layout (`src/` / `tests/` project boundaries, namespaces aligned with the Industrial Protocol Suite, dependency direction, and reusable library boundaries for future IPS apps).
- Test double & verification architecture guaranteeing 100% unit testability with zero external binaries: in-memory duplex `Stream` + `FakeTimeProvider` Modbus TCP harness, `ISampleSpool` / repository test seams (plus optional Docker/Testcontainers integration test boundary for TimescaleDB), `InvocationConfiguration` + `IReplLineReader` CLI/REPL/modal `run -i` testing, and `ActivityListener` / `MeterListener` telemetry assertions.
- Cross-platform `win-x64` / `linux-x64` self-contained single-file publish contract (`PublishSingleFile`, `PublishTrimmed` posture, `TreatWarningsAsErrors=true`, `NuGetAudit`, deterministic versioning, and build/test verification commands).
