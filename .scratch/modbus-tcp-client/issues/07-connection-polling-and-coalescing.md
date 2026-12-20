# Design Connection lifecycle, coalescing, and multi-server polling

Type: grilling
Status: resolved
Blocked by: 04, 06

## Question

Building on [Define Tag Mapping CSV schema, addressing, scaling, and validation](04-tag-mapping-csv-and-addressing.md) and [Select Modbus TCP stack and define protocol abstraction seam](06-modbus-stack-and-protocol-architecture.md), specify:

- **Coalescing algorithm**: Grouping by function code, `coalesce_max_gap`, `max_registers_per_read`, `max_coils_per_read`, interaction with per-Tag `PollMultiplier`, and fallback behavior if a coalesced read receives a Modbus Exception (e.g., `0x02 Illegal Data Address` on an unmapped gap register).
- **Connection & retry state machine**: Exact transitions for `connect_timeout_ms`, `poll_period_ms` (fixed-rate vs fixed-delay), `poll_timeout_ms`, `poll_retries`, offline status, `reconnect_delay_ms`, and `client_port` socket reuse (`SO_REUSEADDR` / `TIME_WAIT` handling on Windows & Linux).
- **Multi-server concurrency & write multiplexing**: Per-Target-Server polling loops, sharing a single TCP Connection when multiple Target Servers target the same `server_ip:server_port` with different `server_protocol_address_id` (TCP-to-RTU gateway), and thread-safe prioritization of interactive writes on an active Connection.
- **Session Manifest validation**: Exact rules for `schema_version`, `defaults` inheritance, relative `tag_mapping_csv` resolution, `enabled: false`, `read_only`, and `enable_tag_history`.

## Answer

Resolved through grilling rounds 1–2; `Connection` refined in [GLOSSARY.md](../../../GLOSSARY.md) (no ADR needed).

### 1. Coalescing Algorithm and `PollMultiplier`
- Exclude `WO` Tags from polling. Partition readable (`RO`/`RW`) Tags by Modbus area (`COIL` → FC `0x01`, `DI` → FC `0x02`, `HR` → FC `0x03`, `IR` → FC `0x04`), **ignoring `PollMultiplier`** during coalescing.
- Within each area, sort Tags by start address (tie-breaking by larger end address) and greedily merge the next Tag into the current block whenever `gap <= coalesce_max_gap` (`gap = max(0, nextStart - currentEndExclusive)`) and the merged span fits within `max_registers_per_read` (`HR`/`IR`) or `max_coils_per_read` (`COIL`/`DI`). Overlapping/bit Tags have `gap = 0` and coalesce into the same block.
- Each coalesced block's effective poll multiplier is **`min(PollMultiplier)`** across all Tags in that block. Tick `0` polls all blocks; subsequent tick `k` polls blocks where `k % blockPollMultiplier == 0`.
- On every read of a coalesced block, decode **all** Tags in that block, emit them to live output, and evaluate each Tag's history filtering (`OnChange`/`EveryPoll`) using its own history settings.

### 2. Adaptive Single-Span Fallback on `0x02 Illegal Data Address`
- If a multi-Tag coalesced block receives Modbus Exception `0x02 Illegal Data Address`, immediately fall back to **single-span reads** for that block: group Tags occupying the **exact same register/coil address span** (e.g., multiple `HR:10.<bit>` bit Tags on register `10`) into one read of that span rather than issuing duplicate wire reads.
- Permanently pin the split single-span read units in the Target Server's read plan for the remainder of the Session, revert each split unit's effective poll multiplier to `min(PollMultiplier)` of the Tags in that span (i.e., each Tag's own `PollMultiplier` for distinct spans), execute those single-span reads in the current cycle, and log clear user-facing feedback naming the affected block, address range, and Tags.
- Non-`0x02` exceptions (`0x01`, `0x03`, `0x04`, `0x06`, `0x0A`, `0x0B`, etc.) do **not** split blocks.

### 3. Poll Scheduling, Retry, `Offline`, and Reconnect State Machine
- **Fixed-rate scheduling (`poll_period_ms`)**: Per-Target-Server polling uses a `TimeProvider`-backed fixed-rate schedule (`PeriodicTimer` semantics targeting `t0 + k * poll_period_ms`). If a poll cycle overruns `poll_period_ms`, log an overrun warning and resume at the next tick boundary with **no catch-up bursts**. When recovering from `Offline`, execute a poll cycle immediately and restart fixed-rate cadence from recovery without flagging offline time as overruns.
- **Non-fatal startup reachability**: If an enabled Target Server fails to connect at Session start, log a warning, mark it `Offline`, immediately emit transition-only `BadDisconnected` (or `BadTimeout`) markers for its history-enabled Tags so Grafana reflects comms loss from Session start, and retry on `reconnect_delay_ms` while other enabled Target Servers keep polling.
- **Comms-error retries (`Timeout`, `TransportError`, `ProtocolError`)**: Because [Select Modbus TCP stack and define protocol abstraction seam](06-modbus-stack-and-protocol-architecture.md) faults and closes the TCP socket on `Timeout` or `ProtocolError`, each retry (up to `poll_retries` retries, i.e., `1 + poll_retries` total attempts) opens a fresh TCP socket (bounded by `connect_timeout_ms`) and retries the failed request.
- **Modbus Exception handling**: All valid Modbus exceptions (`0x01`–`0x0B`) leave the TCP socket open. Retry **only** transient exceptions **`0x06 Server Device Busy`** and **`0x0B Gateway Target Device Failed to Respond`** in-place on the open socket up to `poll_retries` (obeying `inter_frame_delay_ms`) before emitting `BadModbusException` with `quality_detail`. All other exceptions (and `0x02` on an already single-span read) fail immediately without consuming `poll_retries` and emit transition-only `BadModbusException`.
- **Retry exhaustion → `Offline`**: When `poll_retries` exhaust on a comms error during a poll cycle, abort the remaining blocks for that cycle, transition to `Offline`, emit transition-only `BadTimeout` (if exhausted by timeouts) or `BadDisconnected` (if exhausted by connect/transport/protocol failure) markers for monitored Tags, and wait `reconnect_delay_ms` before attempting to reconnect. (Per [Design TimescaleDB schema, Session lifecycle, and history filtering](05-timescaledb-schema-session-and-history.md), transitioning to Bad quality clears `OnChange` baselines so the first Good read after recovery always logs immediately.)
- **Fixed `client_port` socket reuse (`SO_REUSEADDR` / `TIME_WAIT`)**:
  - Enable `SocketOptionName.ReuseAddress` (`SO_REUSEADDR = true`) **only** when `client_port` is explicitly configured (never for ephemeral OS port `0`).
  - When closing a **faulted** pinned-port socket (`Timeout`, `TransportError`, `ProtocolError`), apply `LingerOption(enable: true, seconds: 0)` to send a TCP `RST` and avoid 60–240s OS `TIME_WAIT` lockouts on Windows and Linux; graceful shutdown still closes with a clean TCP `FIN`.
  - If a reconnect still encounters `AddressAlreadyInUse` (`EADDRINUSE`/`WSAEADDRINUSE`/`EADDRNOTAVAIL`), treat it as a transient connect failure, log an explicit `TIME_WAIT` diagnostic hint, and retry on `reconnect_delay_ms`.

### 4. Multi-Server Concurrency, `share_connection`, and Write Prioritization
- **Per-Target-Server polling loops**: Each enabled Target Server runs its own independent async polling loop.
- **Dedicated vs Shared `Connection` (`share_connection`)**:
  - Add optional boolean `share_connection` (default `false`, inheritable from `defaults`) to Target Servers.
  - `share_connection: false` (default): Dedicated TCP `Connection` per Target Server. Startup validation rejects two unshared enabled Target Servers pinning the same `(client_ip, client_port, server_ip, server_port)` when `client_port` is explicitly set.
  - `share_connection: true`: Enabled Target Servers matching `(client_ip, client_port, server_ip, server_port)` share one TCP `Connection` (sharing 1-in-flight serialization and `inter_frame_delay_ms` for RS-485 TCP-to-RTU gateways). Startup validation requires distinct `server_protocol_address_id` (Unit ID) and matching connection-level settings (`connect_timeout_ms`, `reconnect_delay_ms`, `inter_frame_delay_ms`) across entries sharing that Connection. A lone `share_connection: true` entry is valid (e.g., when sibling Unit IDs are `enabled: false`).
  - **Fault isolation on shared Connections**: TCP-level faults exhausting retries mark the shared `Connection` `Offline` (pausing all Target Servers on it and emitting `BadTimeout`/`BadDisconnected` until `reconnect_delay_ms` reconnects). Valid Modbus exceptions (such as `0x0B` on one Unit ID) affect **only** that Unit ID's Target Server while sibling Unit IDs continue polling normally.
- **Two-priority write gate**:
  - Each `Connection` places a two-priority gate ahead of its 1-in-flight `IModbusTransport`: **`High`** priority for explicit writes (interactive/REPL/batch) and their immediate `--verify` read-back (kept together atomically so no poll block interleaves between write and read-back), and **`Normal`** priority for scheduled polling read blocks.
  - Any currently in-flight transaction completes cleanly before a queued `High`-priority write runs next, still respecting `inter_frame_delay_ms`.
  - **Fail-fast when `Offline`**: Writes targeting a Target Server whose `Connection` is currently `Offline` fail immediately with an `Offline` error rather than blocking behind `reconnect_delay_ms`.

### 5. Session Manifest (`session_manifest.jsonc`) Validation Contract
- **Collect-all validation**: Validate the entire manifest and all enabled Target Servers' Tag Mapping CSVs, reporting all errors before failing startup.
- **Strict schema & JSONC parsing**: Require exact `schema_version == "1.0"`, non-empty trimmed `session_name`, at least one enabled Target Server, and case-insensitively unique `target_servers[].name` across all entries. Parse using native `.NET 8` `System.Text.Json` JSONC options (`ReadCommentHandling = JsonCommentHandling.Skip`, `AllowTrailingCommas = true`, `UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow`). Input loading is extension-agnostic at runtime (`.jsonc` canonical, `.json` accepted identically).
- **3-tier inheritance**: `target_server` field → `defaults` field → built-in defaults (`enabled=true`, `read_only=false`, `share_connection=false`, `server_port=502`, `poll_period_ms=1000`, `poll_timeout_ms=500`, `poll_retries=3`, `connect_timeout_ms=3000`, `reconnect_delay_ms=5000`, `inter_frame_delay_ms=0`, `coalesce_max_gap=10`, `max_registers_per_read=125`, `max_coils_per_read=2000`, `force_multiple_writes=false`, `enable_tag_history=true`). *(Top-level Session-scoped `file_logging`, `file_logging_max_file_size_mb`, and `file_logging_max_files` are specified in [Design logging, diagnostics, and OpenTelemetry readiness](11-observability-logging-and-otel.md) and are not valid inside `defaults` or `target_servers`.)*
- **Path resolution**: Resolve relative `tag_mapping_csv` paths against the manifest file's parent directory (normalized cross-platform).
- **`enabled: false` entries**: Validate JSON field types and bounds (so disabled configs don't silently rot), but skip loading/checking their `tag_mapping_csv` file and skip Tag uniqueness, DB registration, and network setup.
- **Exact field bounds**:
  - `protocol`: case-insensitive parse against known protocol enum (`ModbusTCP`, `ModbusRTU`, `ModbusUDP`), rejecting non-`ModbusTCP` in v1 with an explicit "not yet supported" error.
  - `server_ip`: required non-empty IPv4/IPv6 literal or hostname; `server_port`: `1..65535`.
  - `client_ip`: optional valid IPv4/IPv6 literal (not hostname); `client_port`: optional `1..65535` (omit or `null` for ephemeral).
  - `server_protocol_address_id`: required integer `0..255`.
  - `poll_period_ms >= 1`, `poll_timeout_ms >= 1`, `connect_timeout_ms >= 1`, `reconnect_delay_ms >= 0`, `inter_frame_delay_ms >= 0`, `poll_retries >= 0`, `coalesce_max_gap >= 0`, `max_registers_per_read` in `1..125`, `max_coils_per_read` in `1..2000`.
  - Explicitly allow `poll_timeout_ms > poll_period_ms`.
