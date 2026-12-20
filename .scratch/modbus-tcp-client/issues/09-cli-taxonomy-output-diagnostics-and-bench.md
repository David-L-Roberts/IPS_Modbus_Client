# Define CLI taxonomy, output contracts, diagnostics, and bench mode

Type: grilling
Status: resolved
Blocked by: 02

## Question

Building on [Evaluate .NET 8 CLI, REPL, CSV, and OpenTelemetry packages](02-research-dotnet-cli-repl-otel-packages.md), specify the CLI surface of `ipsModbusClient`:

- Complete subcommand and flag taxonomy (`read`, `write`, `poll`, `run`, `repl`, `batch`, `bench`), global flags (`--read-only`, `--format`, `--verbose`, `--hex-dump`, `--out`, DB flags/config), and manifest-less vs manifest-driven flag behavior.
- Output contracts: strict stdout vs stderr separation, human-readable table layout (0-based address, raw hex, decoded/scaled value, units, tag name), `--format json` / `csv` schemas, and `--out` buffered CSV/NDJSON stream logging (flushing, append vs overwrite, crash resilience).
- Standardized exit code table covering success, CLI/validation errors, TCP/timeout failures, Modbus exceptions, write read-back verification mismatches, fatal DB errors, and signal cancellation.
- `bench` subcommand design: workload flags (duration vs count, function code/address/block size, concurrency), reported metrics (TPS, min/avg/p95/p99 latency, timeout rate, exception rate, TCP reconnects), and JSON/table output.

## Answer

Resolved through grilling rounds 1–2 (no `GLOSSARY.md` changes or ADRs required).

### 1. CLI Parser, Rendering Stack, and Subcommand Taxonomy
- **CLI framework**: `System.CommandLine` (`2.0.x`, zero dependencies on `net8.0`, trim-friendly, native `InvocationConfiguration.Output`/`Error` testability).
- **Console rendering**: `Spectre.Console` strictly for human-readable `--format table` output; plain `TextWriter` (`Console.Out`) for `--format json`, `ndjson`, and `csv` so zero ANSI escape sequences ever leak into piped output.
- **Subcommand tree (9 commands)**:
  - `read` — one-shot read (manifest-less raw addressing, or named Tag lookup via `--manifest` / `--tags`).
  - `write` — one-shot write (manifest-less raw addressing, or named Tag lookup; supports `--verify`, `--yes`/`-y`/`--force`, `--force-multiple-writes`, `--raw`).
  - `poll` — ad-hoc continuous polling of a single target (raw address block or `--tags` CSV, no Session Manifest or DB required; supports `--interval-ms`, `--on-change`, `--count`/`--duration`, `--live`).
  - `run` — full Session Manifest multi-server polling collector with TimescaleDB history + Outage Spool (interactive write integration finalized in Ticket 10).
  - `repl` — interactive commissioning shell (finalized in Ticket 10).
  - `batch` — scripted device profile execution (finalized in Ticket 12).
  - `bench` — read-only latency and throughput benchmark against a single target.
  - `validate` — offline collect-all validation of a Session Manifest and its enabled Tag Mapping CSVs (zero network/DB connections).
  - `db` — database administration group from Tickets 05 & 08 (`db init`, `db delete-session <session-id>`, `db replay [--spool-dir <path>]`).
- **Flag scoping**:
  - **Global flags**: `--read-only` (blocks all write FCs `0x05`, `0x06`, `0x0F`, `0x10`, `0x16` and overrides manifest `read_only`), `--format <table|json|ndjson|csv>` (default `table`), `--verbose` (`-v`), `--hex-dump`, and `--no-color` (also honoring the `NO_COLOR` environment variable).
  - **Data-stream file flags** (scoped to data-producing commands `read`, `poll`, `run`, `batch`, `bench`): `--out <path>`, `--out-format <csv|ndjson>`, `--out-overwrite`.
  - **Database flags** (from Tickets 05 & 08: `--db-config`, `--db-connection-string`, `--db-host`, `--db-port`, `--db-name`, `--db-user`, `--db-password`, `--db-ssl-mode`, `--no-auto-migrate`, `--db-allow-offline-start`, `--db-spool-dir`, `--db-spool-max-mb`, `--db-shutdown-timeout-ms`): scoped strictly to DB-capable commands (`run`, `repl`, `batch`, `db`) to keep ad-hoc `--help` clean.

### 2. Addressing, `write` Input Syntax, and Ad-Hoc `poll` Behavior
- **Manifest-less raw mode (`read`, `write`, `poll`)**:
  - Connection flags: `--host <ip-or-hostname>` (required), `--port` (`502`), `--unit-id` (`1`), `--timeout-ms` (`2000`), `--connect-timeout-ms` (`3000`), `--client-ip`, `--client-port`, `--inter-frame-delay-ms` (`0`).
  - Addressing: accept either `--fc <1|2|3|4|5|6|15|16|22> --addr <0-based>` **or** `--address <HR:100|IR:10.1|COIL:5|DI:1>` (using Ticket 04's 0-based syntax), plus `--type` (default `uint16` for registers, `bool` for coils/DIs/bits), `--endian` (default `ABCD`), `--scale-mult` (`1.0`), `--scale-offset` (`0.0`).
  - **`--count` semantics (raw Modbus quantity)**: `--count` specifies the raw number of registers (or coils/DIs) to request, matching wire PDU semantics and `userPrompt.md` (e.g., `--fc 3 --addr 100 --count 4 --type float32` reads 4 registers = 2 `FLOAT32` values). When omitted, `--count` defaults to 1 element's register width (`2` for `FLOAT32`/`INT32`/`UINT32`/`HEX32`, `4` for `FLOAT64`/`INT64`/`UINT64`, `1` for 16-bit/coil/DI/bit). Fail validation if supplied `--count` is not an exact multiple of the chosen `--type`'s register width.
- **Tag-aware mode (`read`, `write`, `poll`)**:
  - `--manifest <path> --tag <TagName>` resolves Target Server network settings, address, `DataType`, `Endianness`, scaling, `Access`, and `read_only` from the Session Manifest and its CSV.
  - `--tags <csv-path> --host <ip> [--port ...] [--unit-id ...] [--tag <BaseTagName>]` resolves Tags from a standalone Tag Mapping CSV.
- **`write` input syntax**:
  - Values: repeatable `--value <v>` (e.g., `--value 12.5`, or `--value 100 --value 200` for multi-register/multi-coil writes via FC `0x10`/`0x0F`). Auto-FC writes obey `--force-multiple-writes`, while explicit `--fc 5` / `--fc 6` diagnostic overrides are honored (per Ticket 06).
  - Bit & Mask writes: `--address HR:10.1 --value true` automatically computes `And_Mask`/`Or_Mask` and transmits FC `0x16` (per Ticket 04); explicit raw `--fc 22 --addr 10 --and-mask 0xFFFE --or-mask 0x0001` is also supported.
  - Scaling: in Tag-aware mode or when `--scale-mult`/`--scale-offset` is given, `--value` is interpreted in **engineering (scaled) units** (applying inverse scaling $x = (y - c)/m$ per Ticket 04); opt-in `--raw` bypasses scaling to write raw wire values directly.
  - Safety flags: `--verify` (read-back verification; float/scaling tolerance & `WO` rules finalized in Ticket 10) and `--yes` / `-y` (alias `--force`) to skip interactive confirmation prompts in automation.
- **Ad-hoc `poll` behavior**:
  - Supports `--interval-ms` (default `1000`, `>= 1`), mutually exclusive `--count <N>` (poll cycles) or `--duration <timespan>`, and `--on-change`.
  - `poll --tags <csv> --host <ip>` with no `--tag` polls **all** readable (`RO`/`RW`) `ModbusTCP` Tags in that CSV using Ticket 07's coalescing engine; passing repeatable `--tag <Name>` filters to those Tags only.
  - `--on-change` emits the first Good read, suppresses unchanged polls, and emits on value changes or Good↔Bad quality transitions (clearing the baseline on Bad quality so recovery always emits immediately, matching Ticket 05).
  - Streaming `--format table` defaults to **scrolling aligned timestamped rows** on both `poll` and `run` (cross-platform safe, preserves scrollback for `--on-change`, avoids prompt collisions in `run`). An opt-in `--live` flag on `poll` renders an in-place refreshing `Spectre.Console` live table on interactive TTYs (automatically ignored when `stdout` is redirected or `--on-change` is set).

### 3. Output Contracts, Schemas, Diagnostics, and `--out` Stream Logging
- **Strict `stdout` vs `stderr` separation**:
  - `stdout`: strictly primary command data (`table`, `json`, `ndjson`, `csv`). Never logs, warnings, banners, prompts, or hex dumps. Automatically strip ANSI colors and box-drawing decoration when `Console.IsOutputRedirected` is true or `--no-color` / `NO_COLOR` is set.
  - `stderr`: all diagnostics, `--verbose` logs, `--hex-dump` wire traces, validation/protocol errors, warnings, and interactive prompts.
- **`--verbose` (`-v`) vs `--hex-dump` separation**:
  - `--verbose` (`-v`): structured diagnostic logs on `stderr` (connection lifecycle, coalescing plan, per-transaction summary with `TxId`, `UnitId`, `FC`, outcome/exception, `RTT ms`, retry/backoff events).
  - `--hex-dump`: independent wire-trace switch on `stderr` (usable standalone or combined with `--verbose`) emitting single-line TX/RX pairs per transaction with UTC timestamp, `target`, `tid` (`0x0001`), `uid`, `fc`, `len`, `rtt` (on RX), outcome/exception name on non-success, and uppercase space-separated ADU bytes (retaining partial RX bytes on timeout/framing error, or `<none>` if 0 bytes arrived):
    ```text
    [2026-12-14T21:42:10.123Z] TX target=10.0.1.20:502 tid=0x0001 uid=1 fc=0x03 len=12: 00 01 00 00 00 06 01 03 00 64 00 02
    [2026-12-14T21:42:10.125Z] RX target=10.0.1.20:502 tid=0x0001 uid=1 fc=0x03 len=13 rtt=2.14ms: 00 01 00 00 00 07 01 03 04 42 F6 E6 66
    ```
  - **User documentation requirement**: CLI help text and user documentation must explicitly state that `--hex-dump` (and `--verbose` diagnostics) write to `stderr` **and explain the rationale** — enabling operators to split clean data output and wire-level packet traces into separate files (e.g., `ipsModbusClient poll ... --format csv --hex-dump > data.csv 2> wire.log`).
- **`--format <table|json|ndjson|csv>`**:
  - One-shot commands (`read`, `write`, `bench`, `validate`, `db *`): `--format json` emits a single JSON document; `--format ndjson` emits one JSON object per record line.
  - Streaming commands (`poll`, `run`): `--format ndjson` emits one flushed JSON object per line; passing `--format json` on `poll`/`run` also emits NDJSON so streaming pipelines into `jq` work immediately without buffering.
  - All JSON field names use `snake_case`, UTC ISO-8601 timestamps (`yyyy-MM-ddTHH:mm:ss.fffZ`), and `InvariantCulture` formatting. JSON serialization uses `JsonNumberHandling.AllowNamedFloatingPointLiterals` so PLC `NaN`/`Infinity` values serialize as `"NaN"`/`"Infinity"`/`"-Infinity"` instead of throwing; `BOOL` serializes as JSON boolean, `HEX16`/`HEX32` as uppercase `"0x00FF"`/`"0x0000ABCD"` strings.
- **Canonical schemas**:
  - **Sample / Read record** (NDJSON fields & fixed RFC 4180 CSV column order): `timestamp`, `session_id` (empty/`null` outside `run`), `target`, `unit_id`, `tag` (empty/`null` in raw mode), `address`, `data_type`, `raw_hex` (space-separated big-endian wire words e.g. `0x42F6 0xE666`, or `0x01`/`0x00` for coils/DIs; empty/`null` on Bad quality), `value`, `units`, `quality` (`Good`, `BadTimeout`, `BadDisconnected`, `BadModbusException`, `BadDecodeError`), `quality_detail`.
  - **One-shot `--format json` envelopes**:
    - `read`: `{ "timestamp", "target", "unit_id", "function_code", "rtt_ms", "items": [ ... ] }`
    - `write`: `{ "timestamp", "target", "unit_id", "tag", "address", "function_code", "requested_value", "raw_hex", "rtt_ms", "verified", "read_back_value", "succeeded", "error" }`
    - `validate`: `{ "valid", "manifest", "target_servers_enabled", "tags_loaded", "errors": [ { "file", "line", "column", "value", "message" } ] }`
    - `bench`: single JSON summary object containing workload config, counts, `tps`, `latency_ms` (`min`/`avg`/`p50`/`p95`/`p99`/`max`), `timeouts`, `modbus_exceptions` (including `by_code`), `transport_errors`, `protocol_errors`, and `tcp_reconnects`.
  - **Human `table` columns**: `Address`, `Raw Hex`, `Type`, `Value` (+ `Units`) in raw `read`; `Tag`, `Address`, `Raw Hex`, `Value`, `Units`, `Quality` in Tag mode; prepend `Timestamp` (`HH:mm:ss.fffZ`) in `poll`, and `Timestamp`, `Target` in `run`.
- **`--out <path>` stream logging**:
  - Operates independently of `--format` on `stdout` (allowing human tables on screen while recording CSV/NDJSON to disk).
  - Infers format from `.csv` vs `.ndjson`/`.jsonl` (overridable via `--out-format <csv|ndjson>`); fails fast with exit code `2` at startup if extension is unrecognized without `--out-format` or the file cannot be opened/created.
  - **Appends** by default (writing CSV header row only when creating a new/empty file; `--out-overwrite` truncates); flushes buffered writes after every poll cycle (or at most every `1 s`) and on graceful shutdown.
  - Mid-stream disk I/O errors: during `run` (where TimescaleDB is primary), log an error to `stderr` and disable further `--out` writes without interrupting Modbus polling or DB logging; during standalone `poll`, flush/close and exit cleanly with code `1`.
  - On `bench`, `--out` writes the final benchmark summary record (not per-transaction lines) so disk I/O never skews measured PLC latency.

### 4. Standardized Exit Code Table
| Exit Code | Meaning |
| :--- | :--- |
| `0` | Success (including clean `SIGINT`/`SIGTERM` stop of continuous `run` or indefinite `poll` after graceful flush without fatal DB error) |
| `1` | Unexpected / internal error (or standalone `poll` mid-run `--out` disk failure) |
| `2` | CLI argument, Session Manifest, Tag Mapping CSV, or pre-flight validation error (including `--read-only` local policy block or `RO`/`WO` access violation) |
| `3` | TCP connection, DNS/local-bind, transport, timeout, or target `Offline` failure |
| `4` | Modbus protocol exception (`0x01`–`0x0B`) or MBAP framing/protocol error |
| `5` | Write `--verify` read-back mismatch *(broadened in [Design Batch / Script execution mode for device profile operations](12-batch-profile-execution.md) to also cover `batch` `assert`/`wait_until` mismatches)* |
| `6` | Fatal database error (missing DB config when history active, unreachable DB at startup without `--db-allow-offline-start`, permanent auth/schema/privilege error, or `db` subcommand failure) |
| `130` | Interrupted by `SIGINT` (`Ctrl+C`) / `SIGTERM` during finite commands (`read`, `write`, `batch`, `bench`, `db`, finite `poll --count`/`--duration`) |

### 5. `bench` Subcommand Design
- **Safety**: Restricted strictly to read function codes (`0x01`, `0x02`, `0x03`, `0x04`; default `0x03`), default `--addr 0`, `--block-size 10` (validated against `1..125` registers or `1..2000` coils/DIs).
- **Workload & concurrency**:
  - Mutually exclusive `--duration` (default `10s`, accepts e.g. `500ms`, `10s`, `2m`) or `--count <N>` total requests.
  - Optional `--warmup <count-or-duration>` (default `0`, excluded from reported stats).
  - `--concurrency <N>` (default `1`): opens `N` independent TCP `Connection`s (each 1-in-flight serialized per Ticket 06); rejects `--concurrency > 1` when `--client-port` is pinned.
  - Automatic reconnect on TCP drop/timeout paced by `--reconnect-delay-ms` (default `100` ms) so reconnects are measured accurately without CPU spin or ephemeral port exhaustion.
- **Metrics & memory bounds**:
  - Reports elapsed duration, attempted/succeeded/failed counts, achieved **TPS**, `latency_ms` (`min`, `avg`, `p50`, `p95`, `p99`, `max`), timeout count & rate, Modbus exception count & rate (with per-code breakdown), transport/protocol error count, and TCP reconnect count.
  - `latency_ms` percentiles are computed strictly over **succeeded** Modbus responses (excluding timeouts, transport errors, and exceptions).
  - Store exact latency samples up to `250,000` transactions, automatically transitioning to a fixed-memory log-linear histogram (bounded O(1) RAM, zero external packages) beyond `250,000` samples for multi-hour soak tests.
- **Exit codes**: `0` if at least one transaction succeeded (with failure rates visible in metrics), `3` if zero transactions succeeded due to connection/timeout failure, `4` if all failures were Modbus exceptions.
