# Design Interactive REPL, live interactive writes, and safety guardrails

Type: grilling
Status: resolved
Blocked by: 02, 04, 07, 09

## Question

Building on [Evaluate .NET 8 CLI, REPL, CSV, and OpenTelemetry packages](02-research-dotnet-cli-repl-otel-packages.md), [Define Tag Mapping CSV schema, addressing, scaling, and validation](04-tag-mapping-csv-and-addressing.md), [Design Connection lifecycle, coalescing, and multi-server polling](07-connection-polling-and-coalescing.md), and [Define CLI taxonomy, output contracts, diagnostics, and bench mode](09-cli-taxonomy-output-diagnostics-and-bench.md), resolve the `Interactive Writes` `TODO` and safety design:

- Standalone REPL command set (`connect`, `disconnect`, `read`, `write`, `watch`, `tags`, `status`, `help`, `exit`) supporting both raw register addressing and loaded Tag Mapping CSVs / Session Manifests.
- Concurrent interactive writes during an active manifest polling + TimescaleDB Session: how engineers invoke writes on a running Session without disrupting live polling or garbling console output.
- Safety guardrails: `--read-only` override precedence over manifest `read_only` and CSV `Access` (`RO`/`RW`/`WO`), interactive confirmation thresholds (multi-register vs single-register, `--yes`/`--force`), scaled vs raw write input, `--verify` read-back rules (float/scaling tolerance, delay/retries, `WO` tag handling), and write audit trail (logs + optional TimescaleDB recording).

## Answer

Resolved through grilling rounds 1–2 (no `GLOSSARY.md` changes or ADRs required).

### 1. Live Interactive Writes (`run --interactive`) vs. Standalone `repl` Architecture
- **`run --manifest <path>` (default)**: Non-interactive streaming Session collector (polling + TimescaleDB + Outage Spool + optional `--out` file logging), safe for pipes, CI, and headless services.
- **`run --manifest <path> --interactive` (`-i`)**: Starts the full Session (background polling loops, TimescaleDB ingestion, Outage Spool, and optional `--out` file logging) in **modal prompt mode**:
  - Background polling never writes directly to `stdout` while the prompt is active, eliminating cursor/output garbling by construction.
  - Asynchronous connection, retry, and DB/Outage Spool notices queue in a bounded `System.Threading.Channels` channel and flush cleanly between prompts.
  - Engineers invoke `write`, `read`, `status`, `tags`, `target`, `hex`, `verbose`, or `watch` at the prompt; `watch` subscribes to the already-running background poller stream (zero extra wire polls) and streams scrolling rows until `Enter` or `Ctrl+C` returns cleanly to the prompt while background polling and DB ingestion never pause.
  - Fails fast at startup with exit code `2` if `Console.IsInputRedirected` is true (use non-interactive `run` for headless collection or `batch` for scripted execution).
- **`repl` (standalone commissioning shell)**: Lightweight interactive shell with no DB Session and no automatic background polling, sharing the exact same REPL command engine as `run -i`. Supports three startup modes:
  - Bare: `ipsModbusClient repl` (starts disconnected; use `connect` / `load-tags`).
  - Pre-connected: `ipsModbusClient repl --host <ip> [--port 502] [--unit-id 1] [--tags <csv>] [...]`.
  - Manifest-loaded: `ipsModbusClient repl --manifest <path>` (loads enabled Target Servers and Tag Mapping CSVs for on-demand interactive `read`/`write`/`watch` on persistent Connections without starting a DB-backed Session).
  - Accepts piped `stdin` via the `TextReader` fallback (ignoring blank lines and `#` comments; writes still require explicit `--yes`/`-y`/`--force`; exits `0` if all commands succeeded or the last non-zero exit code if any failed).

### 2. Interactive Line-Editing Seam (`IReplLineReader`)
- Define an `IReplLineReader` abstraction so all REPL and `run -i` logic is 100% unit-testable without a TTY.
- **Interactive TTYs**: Back `IReplLineReader` with **`PrettyPrompt` (`4.1.1`, pinned for `net8.0`)** to deliver identical cross-platform command history, line editing, `Ctrl+C` handling, and command + **Tag Name** tab completion on both `win-x64` and `linux-x64`.
- **Redirected `stdin` & tests**: Automatically fall back to a plain `TextReader`-backed `IReplLineReader`.
- Strictly modal during `watch`: `ReadLineAsync` is never active concurrently with streaming table output.

### 3. REPL & `run -i` Command Set, Prompt, and Signal Semantics
- **Shared commands (`repl` and `run -i`)**:
  - `read <TagName>` or `read <Address> [--target <name>] [--type ...] [--endian ...] [--count ...] [--scale-mult ...] [--scale-offset ...]` — executes an on-demand read (via the `High`-priority Connection gate in `run -i`, failing fast if `Offline`; ad-hoc raw `read` is allowed in `run -i` for read-only troubleshooting).
  - `write <TagName> <value> [--raw] [--verify] [--verify-delay-ms <ms>] [--verify-retries <N>] [--yes|-y|--force]` — in `run -i`, restricted **strictly to mapped Tags**; in standalone `repl`, also accepts raw `write <Address> <value1> [value2 ...] [--fc ...] [--type ...] [--endian ...] [--and-mask ...] [--or-mask ...] [--force-multiple-writes]`.
  - `watch [filter...] [--on-change] [--interval-ms <ms>]` — in `run -i`, taps the already-running background poller stream (glob/substring filter on Tag Name or Target Server, default `*`; rejects `--interval-ms` as inapplicable); in `repl`, polls the specified Tag(s)/address on the open Connection (default `1000 ms`). `Enter` or `Ctrl+C` stops `watch` and returns to the prompt.
  - `tags [filter]` — lists loaded Tags (`TagName`, `Target Server`, `Address`, `Access`, `DataType`, `Units`, plus latest cached value and `Sample Quality` in `run -i`).
  - `status` — displays Target Servers / Connections (endpoint, Unit ID, `Connected`/`Offline`, `read_only`, last RTT/error), plus `session_id`, DB state (`Healthy`/`Degraded`/`Replaying`/`Failed`), in-memory buffer count, and Outage Spool usage in `run -i`.
  - `target [name]` — displays or selects the active Target Server context when multiple Target Servers are loaded (Tag Name lookups always auto-route to the owning Target Server regardless of active `target`).
  - `hex [on|off]` and `verbose [on|off]` — runtime toggles for `--hex-dump` and `--verbose` diagnostics (toggling current state when invoked with no argument).
  - `help [command]` and `exit` / `quit`.
- **Standalone `repl`-only commands** (rejected in `run -i` with an explicit message because a Session's manifest and Connections are immutable once started):
  - `connect <host> [port] [--unit-id <id>] [--timeout-ms <ms>] [--client-ip <ip>] [--client-port <port>] [--inter-frame-delay-ms <ms>] [--read-only] [--tags <csv>]`
  - `disconnect`
  - `load-tags <csv-path>`
- **Prompt format & error/signal handling**:
  - Live context prompt: `ips> ` (disconnected), `ips[10.0.1.20:502 uid=1]> ` or `ips[TargetName]> ` (`repl`), `ips[FAT_Substation_Feeder1]> ` (`run -i`), appending `[RO]` when global `--read-only` or active Target Server `read_only` applies, and `[DB:Degraded]` in `run -i` when DB is degraded.
  - Command syntax, validation, `Offline`, Modbus exception, or `--verify` mismatch errors print clearly to `stderr` and return to the prompt without exiting `repl` or `run -i`.
  - At the prompt, `Ctrl+C` clears the current input line; `exit`, `quit`, or `EOF` (`Ctrl+D` on Linux / `Ctrl+Z` on Windows) performs graceful shutdown (including the `5 s` DB/Outage Spool flush in `run -i` from [Design database outage resilience, buffering, and replay](08-database-outage-resilience-and-buffering.md)).

### 4. Operational Safety Guardrails, Confirmation, and `--verify`
- **Universal write confirmation (requirements updated)**:
  - Require explicit interactive confirmation on **`stderr`** for **every** write (including single register, single coil, and single `HR:<addr>.<bit>` writes) across CLI `write`, `repl`, and `run -i`, unless `--yes` / `-y` / `--force` is supplied on that command.
  - **No sticky bypass**: Do not provide a session-wide `confirm off` toggle in `repl` or `run -i` so confirmation can never be accidentally left disabled during commissioning.
  - Preview displays target, Unit ID, Tag Name / address, function code, engineering value (when scaled), and raw wire hex, defaulting to **`[y/N]`**.
  - If confirmation is required while `stdin` is redirected (non-TTY) without `--yes`/`-y`/`--force`, **fail fast with exit code `2`** (never block waiting for stdin).
- **Strict pre-flight evaluation order** (failures abort before showing `[y/N]`):
  1. Global CLI `--read-only` (overrides manifest `read_only` and CSV `Access`; exit code `2`).
  2. Target Server `read_only: true` (or `connect --read-only` in `repl`; overrides CSV `Access`; exit code `2`).
  3. Tag Mapping CSV `Access = RO` (or inherently read-only areas `IR`/`DI`; exit code `2`).
  4. Argument, inverse-scaling/overflow, `WO` + `--verify`, and `Offline` checks (exit code `2`, or `3` for `Offline`).
  5. Interactive `[y/N]` confirmation prompt on `stderr` (skipped only by `--yes`/`-y`/`--force`).
  6. Defense-in-depth `ModbusClient` pre-wire read-only guard ([Select Modbus TCP stack and define protocol abstraction seam](06-modbus-stack-and-protocol-architecture.md)) → wire TX on the Connection's `High`-priority gate.
- **Read-back verification (`--verify`)**:
  - **Raw encoded wire comparison only** (no `--verify-tolerance` option): compare the exact encoded wire values sent against the values read back (exact raw 16-bit register words for integers, `FLOAT32`/`FLOAT64`, and `HEX16`/`HEX32`; exact coil boolean state for coils).
  - **Bit & Mask (`FC 0x16`)**: For `HR:<addr>.<bit>`, read `HR:<addr>` via FC `0x03` and verify **only** that target bit matches the requested boolean; for raw `--fc 22 --and-mask A --or-mask O`, verify `(readBack & ~A) == (O & ~A)`.
  - **Timing & retries**: Default to immediate single read-back (`--verify-delay-ms 0`, `--verify-retries 0`) held atomically inside the `Connection`'s `High`-priority gate so no poll block interleaves. Support optional `--verify-delay-ms <ms>` and `--verify-retries <N>` for scan-cycle PLCs, releasing the Connection gate during any non-zero sleep delay so polling is not stalled.
  - **`WO` Tags**: Reject `write --verify` on any `Access = WO` Tag at pre-flight validation with exit code `2`.

### 5. Write Audit Trail (`tag_writes` and Logs)
- **`session_tags` registration**: Register all enabled Target Servers' Tags — including `Access = WO` Tags (even though excluded from polling) — in `session_tags` at Session start so `tag_writes` can reference their `(session_id, tag_id)`.
- **Persistence rules**:
  - In a DB-backed Session (`run`), every executed Tag write attempt (succeeded, Modbus exception, timeout/`Offline`, or `--verify` mismatch) records a **Write Audit Record** in `tag_writes` (through Ticket 08's protected 1,000-record write buffer + Outage Spool) and emits a structured audit log to `stderr` (and file log if enabled).
  - Record Tag writes across all enabled Target Servers whenever the Session's DB is active (even for a Target Server with `enable_tag_history: false`).
  - Policy-blocked or user-declined writes (`--read-only`, `read_only: true`, `Access = RO`, declined `[y/N]`) log locally to `stderr` only and do **not** insert into `tag_writes`.
  - Because `run -i` restricts writes strictly to mapped Tags, Ticket 05's `tag_writes` schema (`tag_id INTEGER NOT NULL REFERENCES session_tags(session_id, tag_id)`) remains unchanged.
  - Standalone `write` and `repl` (no DB Session) emit structured write audit logs to `stderr` (plus `--format json` output on `stdout` for one-shot `write`) without requiring TimescaleDB.
