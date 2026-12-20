# 05: Read-only bench latency & throughput benchmark

**What to build:** Deliver `ipsModbusClient bench` so field engineers and CI pipelines can measure Modbus TCP throughput (TPS), latency percentiles, error breakdowns, and reconnect counts against a single endpoint without risk of writing to devices.

**Blocked by:** 02: Observability, structured stderr/rolling file logging, and BCL OpenTelemetry hooks

**Status:** ready-for-agent

- [ ] Strictly restricted to read function codes (`0x01`, `0x02`, `0x03`, `0x04`; default `0x03`), defaulting to `--addr 0` and `--block-size 10` (validated `1..125` registers or `1..2000` coils/discrete inputs), rejecting any write FC with exit code `2` (spec §7.6).
- [ ] Supports mutually exclusive `--duration` (default `10s`, parsing `ms`, `s`, `m`) or `--count <N>`, optional `--warmup <count-or-duration>` (default `0`, excluded from reported stats), `--concurrency <N>` (default `1`, spawning `N` independent 1-in-flight `Connection`s and rejecting `--concurrency > 1` with pinned `--client-port`), and auto-reconnect paced by `--reconnect-delay-ms` (default `100 ms`) (spec §7.6).
- [ ] Computes `min`, `avg`, `p50`, `p95`, `p99`, and `max` latency strictly over succeeded Modbus responses, keeping exact samples up to `250,000` transactions and automatically switching to a fixed-memory log-linear histogram (zero external packages) beyond that threshold (spec §7.6).
- [ ] Emits the canonical `bench` summary across `table`, `json`, `ndjson`, and `csv` (including workload config, counts, `tps`, `latency_ms`, `timeouts`, `modbus_exceptions` with `by_code`, `transport_errors`, `protocol_errors`, and `tcp_reconnects`); supports `--out` writing only the final summary record so disk I/O never skews measured latency (spec §7.4, §7.6).
- [ ] Returns exit code `0` if at least one transaction succeeded, `3` if zero succeeded due to connection/timeout/transport/protocol-connection failure, `4` if all failures were Modbus exceptions, and `130` on `SIGINT`/`SIGTERM` (spec §7.5–§7.6).
- [ ] Offline unit and CLI tests using `FakeTimeProvider` and the in-memory duplex Modbus server verify warmup exclusion, multi-`Connection` concurrency, pinned-port rejection, reconnect pacing, exact vs histogram percentile accuracy, error categorization, `--out` summary-only output, and exit codes (spec §11.2).
