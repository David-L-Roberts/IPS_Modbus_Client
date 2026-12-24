# IPS Modbus Client (`ipsModbusClient`) Specification

**Status:** Complete — ready for implementation ticketing (`/to-tickets`)  
**Source Map:** [map.md](map.md) | **Domain Glossary:** [GLOSSARY.md](../../GLOSSARY.md)  
**ADRs:** [0001 — TimescaleDB Hypertable Schema](../../docs/adr/0001-timescaledb-hypertable-schema-and-deletion.md) · [0002 — Custom .NET 8 Modbus TCP Stack](../../docs/adr/0002-custom-dotnet-modbus-tcp-stack.md) · [0003 — Hybrid Memory & NDJSON Outage Spool](../../docs/adr/0003-hybrid-memory-and-ndjson-disk-spool.md)

---

## 1. Overview, Priorities, and Scope

`ipsModbusClient` is a cross-platform `.NET 8.0` (`net8.0`) C# Modbus TCP client CLI and Tag history collector in the Industrial Protocol Suite (IPS). It serves both ad-hoc field troubleshooting / commissioning and automated CI / system testing against industrial Modbus TCP servers.

### 1.1 Architectural Priorities & Standing Rules
1. **Priority order**: Maintainability, Observability, Testability, and Extensibility strictly take precedence over micro-optimizations.
2. **Unit testability without external binaries**: Every `src/` layer is unit-testable with zero external simulators, zero real network sockets, and zero Docker services.
3. **Cross-platform target**: `.NET 8.0` (`net8.0`), compiling with zero warnings (`TreatWarningsAsErrors=true`) and running identically on Windows (`win-x64`) and Linux (`linux-x64`) as self-contained single-file executables.
4. **Strong domain typing**: Model finite sets and constrained values with C# `enum` types and strongly typed value objects instead of unconstrained strings or primitives.
5. **No secrets in Session Manifests**: Database credentials and connection strings are strictly excluded from `session_manifest.jsonc` so manifests remain shareable.
6. **Zero-database standalone operation**: Running without TimescaleDB is supported whenever Tag history is disabled across all enabled Target Servers, or in standalone CLI modes (`read`, `write`, `poll`, `repl`, `bench`, `validate`, `batch --no-db`).

### 1.2 Reference Inputs
- [userPrompt.md](../../docs/refs/projectInitDef/userPrompt.md)
- [manifest.json](../../docs/refs/projectInitDef/manifest.json)
- [Modbus IO List-EMS3000-3x4x_Filt.csv](../../docs/refs/projectInitDef/Modbus%20IO%20List-EMS3000-3x4x_Filt.csv)

### 1.3 Out of Scope
- **Modbus UDP and Modbus RTU implementations**: Only clean internal protocol/transport seams (`ModbusPduCodec`, `IModbusTransport`, `Protocol` enum validation) are in scope.
- **Modbus/TCP Security (TLS / mTLS)**: Plain Modbus TCP on configurable ports (including non-default ports such as `802`) only.
- **Grafana dashboards and built-in visualization UI**: No charting components or dashboard JSON provisioning; only the TimescaleDB schema, `v_tag_samples` view, and Grafana verification SQL queries are in scope.
- **Production TimescaleDB hosting and infrastructure provisioning**: External production DB operations are out of scope; only schema, migration behavior, ingestion/resilience semantics, and a minimal local dev/test `docker-compose.yml` (TimescaleDB + pgAdmin) are in scope.
- **Production implementation code**: This specification defines the complete engineering contract prior to implementation ticketing.

---

## 2. Domain Vocabulary & Core Types

All specification and code terminology follows [GLOSSARY.md](../../GLOSSARY.md):
- **Session** · **Session Manifest** · **Batch Script** · **Target Server** · **Connection**
- **Tag** · **Base Tag Name** · **Tag Name** · **Tag Mapping CSV**
- **Tag Sample** · **Sample Quality** · **Write Audit Record** · **Outage Spool**

### 2.1 Core Enums and Value Objects
| Type | Backing / Members | Notes |
| :--- | :--- | :--- |
| `ProtocolKind` | `ModbusTcp`, `ModbusRtu`, `ModbusUdp` | Parsed case-insensitively (`ModbusTCP`, `ModbusRTU`, `ModbusUDP`). Non-`ModbusTcp` rejected at runtime in v1 with an explicit "not yet supported" error. |
| `ModbusArea` | `Coil`, `DiscreteInput`, `HoldingRegister`, `InputRegister` | Wire prefix tokens: `COIL`, `DI`, `HR`, `IR`. |
| `ModbusFunctionCode` | `byte`: `ReadCoils = 0x01`, `ReadDiscreteInputs = 0x02`, `ReadHoldingRegisters = 0x03`, `ReadInputRegisters = 0x04`, `WriteSingleCoil = 0x05`, `WriteSingleRegister = 0x06`, `WriteMultipleCoils = 0x0F`, `WriteMultipleRegisters = 0x10`, `MaskWriteRegister = 0x16` | Write FCs are `0x05`, `0x06`, `0x0F`, `0x10`, `0x16`. |
| `ModbusExceptionCode` | `byte`: `IllegalFunction = 0x01`, `IllegalDataAddress = 0x02`, `IllegalDataValue = 0x03`, `ServerDeviceFailure = 0x04`, `Acknowledge = 0x05`, `ServerDeviceBusy = 0x06`, `MemoryParityError = 0x08`, `GatewayPathUnavailable = 0x0A`, `GatewayTargetDeviceFailedToRespond = 0x0B` | Unknown/vendor raw bytes are preserved cleanly without failing conversion. |
| `TagAccess` | `Ro`, `Rw`, `Wo` | CSV tokens: `RO`, `RW`, `WO`. |
| `TagDataType` | `Bool`, `Int16`, `UInt16`, `Int32`, `UInt32`, `Int64`, `UInt64`, `Float32`, `Float64`, `Hex16`, `Hex32` | 11 supported types. |
| `RegisterEndianness` | `Abcd`, `Cdab`, `Badc`, `Dcba` | CSV tokens: `ABCD`, `CDAB`, `BADC`, `DCBA`. Default `ABCD`. |
| `HistoryMode` | `OnChange`, `EveryPoll`, `None` | Default `OnChange`. |
| `SampleQuality` | `short`: `Good = 0`, `BadTimeout = 1`, `BadDisconnected = 2`, `BadModbusException = 3`, `BadDecodeError = 4` | Stored in `tag_samples.quality`. |
| `DbWriterState` | `Healthy`, `Degraded`, `Replaying`, `Failed` | Explicit state machine for DB writer lifecycle. |
| `BatchStepOp` | `Read`, `Write`, `Assert`, `WaitUntil`, `Delay`, `StartPolling`, `StopPolling` | 7 declarative Batch Script operations. |
| `BatchErrorPolicy` | `Stop`, `Continue` | Default `Stop`. |
| `ModbusAddress` | `readonly record struct` (`ModbusArea Area`, `ushort Offset`, `byte? BitIndex`) | 0-based offset `0..65535`; `BitIndex` `0..15` allowed on `HR`/`IR` only. |
| `ModbusTransactionOutcome` | Discriminated result (`Success`, `ModbusException`, `Timeout`, `TransportError`, `ProtocolError`) | Carries `ModbusTransactionDiagnostics`. |

### 2.2 `.NET 8` RFC 9562 `UUIDv7` Helper
Because `Guid.CreateVersion7()` is a `.NET 9` API unavailable on `net8.0`, `Ips.Modbus.Client.Core` provides a minimal pure-C# `UuidV7.NewGuid(TimeProvider)` helper:
- Encodes the 48-bit big-endian Unix millisecond timestamp from `timeProvider.GetUtcNow().ToUnixTimeMilliseconds()` in the high 6 bytes.
- Populates remaining bits with `RandomNumberGenerator.Fill(...)`, setting version nibble `0x7` and RFC 9562 variant bits `0b10`.
- Used for both `sessions.session_id` and `tag_writes.write_id`, keeping ID generation deterministically testable with `FakeTimeProvider`.

---

## 3. Modbus TCP Protocol & Transport Architecture

Recorded in [ADR 0002](../../docs/adr/0002-custom-dotnet-modbus-tcp-stack.md). `ipsModbusClient` uses a thin custom `.NET 8` Modbus TCP codec and `System.Net.Sockets` transport (~300–400 LOC) built on `BinaryPrimitives`, `Socket.ConnectAsync`, `Stream.ReadExactlyAsync`, and `.NET 8` `TimeProvider`.

### 3.1 Three-Layer Abstraction Seam (`Ips.Modbus.Protocol`)
1. **`ModbusPduCodec` (pure, stateless)**:
   - Encodes and decodes protocol-independent Modbus PDUs for all 9 supported function codes (`0x01`–`0x06`, `0x0F`, `0x10`, `0x16`) and exception PDUs (`fc | 0x80`).
   - Enforces Modbus V1.1b3 bounds:
     - Read Coils (`0x01`) / Read Discrete Inputs (`0x02`): quantity `1..2000`.
     - Read Holding Registers (`0x03`) / Read Input Registers (`0x04`): quantity `1..125`.
     - Write Single Coil (`0x05`): coil wire value strictly `0xFF00` (ON) or `0x0000` (OFF).
     - Write Single Register (`0x06`): single 16-bit value.
     - Write Multiple Coils (`0x0F`): quantity `1..1968`.
     - Write Multiple Registers (`0x10`): quantity `1..123`.
     - Mask Write Register (`0x16`): reference address, `And_Mask`, `Or_Mask` (16-bit each).
   - Performs strict response byte-count and write-echo validation (address/quantity/value/mask echoes must match the request).
   - Shared unchanged across `ModbusTCP` and future `ModbusUDP` / `ModbusRTU` transports.
2. **`IModbusTransport` (framing + wire I/O seam)**:
   - Accepts `(byte unitId, ReadOnlyMemory<byte> requestPdu, TimeSpan timeout, CancellationToken ct)` and returns a typed transport outcome containing the response PDU (if any) and `ModbusTransactionDiagnostics`.
   - Owns wire framing (`MBAP` header for TCP/UDP; future `UnitId + PDU + CRC-16` for RTU), Transaction ID generation and validation, per-`Connection` 1-in-flight serialization (`SemaphoreSlim(1, 1)`), `inter_frame_delay_ms` quiet-period enforcement, `TimeProvider` RTT measurement, and `IModbusDiagnosticsSink` emission.
   - `ModbusTcpTransport` accepts an injectable `ITcpStreamConnector` (returning `NetworkStream` in production and an in-memory duplex `Stream` in unit tests) plus `TimeProvider`.
3. **`IModbusClient` (typed application seam)**:
   - Exposes typed async operations: `ReadCoilsAsync`, `ReadDiscreteInputsAsync`, `ReadHoldingRegistersAsync`, `ReadInputRegistersAsync`, `WriteSingleCoilAsync`, `WriteSingleRegisterAsync`, `WriteMultipleCoilsAsync`, `WriteMultipleRegistersAsync`, `MaskWriteRegisterAsync`, plus policy-aware single-coil/single-register write methods honoring `force_multiple_writes`.

### 3.2 MBAP Framing Validation & Stream Desynchronization Policy
- **Transaction IDs**: Monotonically incremented per `Connection` across `1..65535`, wrapping `0xFFFF → 1` (never emitting `0`).
- **Strict response validation**: Require `ProtocolId == 0x0000`, `Length` in `2..254` (bounding total ADU to `<= 260` bytes), matching `TransactionId`, matching `UnitId`, matching `FunctionCode` (or `FC | 0x80`), and valid response PDU byte counts / echo fields.
- **Socket faulting on timeout or desync**: Because TCP is an unframed byte stream, whenever any transaction ends in `Timeout` or `ProtocolError` (e.g., mismatched `TransactionId`, corrupt MBAP header, invalid length, or bad echo), immediately fault and close the TCP socket rather than attempting to drain stale frames so the next retry/reconnect starts on a clean frame boundary.

### 3.3 Wire Diagnostics & Exception Decoding
- Every transaction returns a typed `ModbusTransactionOutcome` (`Success`, `ModbusException`, `Timeout`, `TransportError`, `ProtocolError`) rather than throwing exceptions for expected protocol failures.
- Carries `ModbusTransactionDiagnostics`: `TransactionId`, `UnitId`, `FunctionCode`, `TxAdu`, `RxAdu`, `Rtt`.
- **RTT timing**: Measure `Rtt` using `TimeProvider.GetTimestamp()` / `TimeProvider.GetElapsedTime(...)` starting immediately before writing `TxAdu` (excluding lock contention and `inter_frame_delay_ms`) and stopping immediately after `RxAdu` finishes or fails.
- **Partial RX retention**: Retain any partial `RxAdu` bytes received prior to EOF, timeout, or framing failure (empty array if zero bytes arrived).
- **Observer hook**: Invoke optional `IModbusDiagnosticsSink.OnTransactionCompleted(ModbusTransactionDiagnostics)` on every completed transaction (success or failure), defaulting to a no-op when diagnostics/telemetry listeners are inactive.
- **Exception decoding**: Map standard codes using `ModbusExceptionCode` (`0x01`–`0x0B`), displaying both code and human name while preserving unknown vendor bytes cleanly (e.g., `0x42 (Unknown)`).

### 3.4 Write Policy, Read-Only Guard, Timing & Local Socket Binding
- **`force_multiple_writes`**: Enforced in `IModbusClient` for logical/Tag/auto-FC writes (`true` forces FC `0x0F` for single-coil writes and FC `0x10` for single-register writes). FC `0x16` register-bit writes are **not** overridden by `force_multiple_writes`. Explicit low-level CLI diagnostic overrides (`--fc 5` or `--fc 6`) are honored when specifically requested.
- **Defense-in-depth read-only guard**: Enforced both early at CLI/pre-flight validation (before connecting) and as an unbypassable pre-wire guard inside `ModbusClient` blocking all write FCs (`0x05`, `0x06`, `0x0F`, `0x10`, `0x16`) with a local policy error before any bytes reach `IModbusTransport`.
- **`inter_frame_delay_ms`**: Enforced inside `IModbusTransport` as a minimum quiet interval measured via monotonic `TimeProvider` timestamps from completion of the previous transaction (RX completed or attempt timed out) to start of the next TX across **every** transaction on the same open `Connection` (coalesced blocks, retries, interactive writes, `--verify` read-backs). Resets on a fresh TCP reconnect.
- **Local `client_ip` / `client_port` binding & TCP socket hygiene**:
  - Support all four combinations: `client_ip:0`, `IPAddress.Any`/`IPv6Any`:`client_port`, `client_ip:client_port`, or OS default.
  - Set `Socket.NoDelay = true` (disable Nagle's algorithm) and enforce `connect_timeout_ms` via a `TimeProvider`-backed linked `CancellationTokenSource` around `Socket.ConnectAsync`.
  - Resolve `server_ip` IPv4/IPv6 literals and DNS hostnames: when `client_ip` is set, filter resolved addresses to the matching `AddressFamily` (fail fast with a configuration error if none match); when `client_ip` is unset, prefer IPv4 addresses first and try resolved addresses sequentially within the shared `connect_timeout_ms` budget.

---

## 4. Tag Mapping CSV Contract, Addressing, and Scaling

### 4.1 RFC 4180 Parser & Hygiene
- Custom zero-dependency RFC 4180 parser in `Ips.Modbus.Client.Core` (~150 LOC).
- UTF-8 with optional BOM; accepts both `CRLF` and `LF` line endings.
- Skip completely blank lines.
- Trim leading/trailing whitespace on headers and all non-`Description` cells.
- Parse all numeric fields using `CultureInfo.InvariantCulture` (`.` decimal separator across Windows and Linux).
- Match the **15 required columns by header name (order-independent)**. Reject missing required headers or unknown extra headers.
- Parse enum and keyword tokens (`Protocol`, address area prefix, `Access`, `DataType`, `Endianness`, `HistoryMode`, `NA`) case-insensitively.
- **Collect-all validation**: Collect **all** row/column validation errors across the file — reporting file path, 1-based line number, column name, and offending value — before failing startup.

### 4.2 Complete 15-Column Schema
| # | Column | Blank / `NA` Default | Validation & Semantics |
| :--- | :--- | :--- | :--- |
| 1 | `Protocol` | *(required)* | Validated on **every** row against `ProtocolKind` (`ModbusTCP`, `ModbusRTU`, `ModbusUDP`) so typos fail validation rather than silently vanishing. Filter to rows matching Target Server `protocol`; error if zero matching rows remain. Protocol-specific rules apply to protocol-matched rows. |
| 2 | `Address` | *(required)* | 0-based `<Area>:<Offset>[.<Bit>]` (`HR`, `IR`, `COIL`, `DI`), `Offset` in `0..65535`, with `startAddress + registerCount <= 65536` (no wrap-around). Multiple Tags may map to the same or overlapping addresses (e.g., status word + bit Tags). |
| 3 | `TagName` | *(required)* | **Base Tag Name**. Trimmed; forbids internal whitespace and control characters. Must be **case-insensitively unique across the entire CSV file regardless of `Protocol`**. |
| 4 | `Access` | `RO` | `RO`, `RW`, or `WO`. Reject `RW` and `WO` on inherently read-only areas (`IR`, `DI`). |
| 5 | `DataType` | *(required)* | One of the 11 `TagDataType` values (`BOOL`, `INT16`, `UINT16`, `INT32`, `UINT32`, `INT64`, `UINT64`, `FLOAT32`, `FLOAT64`, `HEX16`, `HEX32`). |
| 6 | `Endianness` | `ABCD` | `ABCD`, `CDAB`, `BADC`, `DCBA`. Ignored on `COIL`/`DI`; normalized to `ABCD` when persisted in `session_tags.endianness`. |
| 7 | `ScaleMultiplier` | `1.0` | Finite number $m$ in $y = mx + c$. Reject `m == 0` or `NaN`/`Infinity`. Reject `m != 1` on `BOOL`, `HEX16`, `HEX32`. |
| 8 | `ScaleOffset` | `0.0` | Finite number $c$ in $y = mx + c$. Reject `NaN`/`Infinity`. Reject `c != 0` on `BOOL`, `HEX16`, `HEX32`. |
| 9 | `Units` | `null` (unitless) | Optional. Normalize `/`, `\`, `NA`, and blank to `null`/empty. |
| 10 | `PollMultiplier` | `1` | Integer `>= 1`. Multiplier of Target Server `poll_period_ms`. |
| 11 | `HistoryMode` | `OnChange` | `OnChange`, `EveryPoll`, or `None`. |
| 12 | `HistoryDeadband` | `null` (unset) | Finite `>= 0`. Evaluated in scaled engineering units when `HistoryMode = OnChange`. Validated even on `EveryPoll`/`None` (ignored at runtime). |
| 13 | `HistoryMinSampleTimeMs` | `null` (unset) | Finite `>= 0` (ms). When both min and max are set, require `HistoryMinSampleTimeMs <= HistoryMaxSampleTimeMs`. Validated even on `EveryPoll`/`None` (ignored at runtime). |
| 14 | `HistoryMaxSampleTimeMs` | `null` (unset) | Finite `>= 0` (ms). Validated even on `EveryPoll`/`None` (ignored at runtime). |
| 15 | `Description` | `null` | Optional free-form string (whitespace preserved). |

**Effective `Tag Name` uniqueness**: `tag_prefix` (forbidding internal whitespace and control characters) + `Base Tag Name` must be **case-insensitively unique** across all enabled Target Servers in a Session Manifest.

### 4.3 Bit-Level Addressing and FC `0x16`
- Support `.bit` (`0`–`15`, **LSB-first**: bit `0` = `0x0001`, bit `15` = `0x8000`) on **both** `HR:<addr>.<bit>` and `IR:<addr>.<bit>`. Disallow `.bit` on `COIL` and `DI`.
- Bit-addressed Tags require `DataType = BOOL` and reject byte-swapped endianness (`BADC`, `DCBA`), permitting only blank/`NA`/`ABCD`/`CDAB` so reads and writes always agree on wire bit positions `0..15`.
- Writes to writable Holding Register bit Tags (`HR:<addr>.<bit>` with `RW`/`WO`) use atomic **FC `0x16` (Mask Write Register)**:
  - `And_Mask = (ushort)~(1 << bit)`
  - `Or_Mask = value ? (ushort)(1 << bit) : (ushort)0x0000`
- No silent read-modify-write fallback; `force_multiple_writes` does **not** override FC `0x16`.

### 4.4 `DataType` Rules & Endianness Byte-Mapping
- **`COIL` / `DI`**: Require `DataType = BOOL`; `Endianness` is ignored.
- **Whole-register `BOOL`** (`HR:<addr>`, `IR:<addr>` without `.bit`): Decodes `0` → `false`, non-zero → `true`; encodes `false` → `0`, `true` → `1` on writes.
- **`HEX16` (1 reg) / `HEX32` (2 regs)**: Respect `Endianness`; reject non-identity scaling (`m != 1` or `c != 0`); format as uppercase zero-padded hex (`0x00FF` / `0x0000ABCD`); accept hex (`0x...`) or unsigned integer inputs on writes.
- **Endianness byte-mapping** (raw wire bytes `[B0, B1, ...]` reordered to canonical Big-Endian before unpacking):

| Endianness | Word Order | Byte Order (Within Word) | 16-bit (1 reg: `INT16`, `UINT16`, `HEX16`) | 32-bit (2 regs: `INT32`, `UINT32`, `FLOAT32`, `HEX32`) | 64-bit (4 regs: `INT64`, `UINT64`, `FLOAT64`) |
| :--- | :--- | :--- | :--- | :--- | :--- |
| **`ABCD`** *(Default)* | Big-Endian | Big-Endian | `[B0, B1]` | `[B0, B1, B2, B3]` | `[B0, B1, B2, B3, B4, B5, B6, B7]` |
| **`CDAB`** *(Word Swap)* | Little-Endian | Big-Endian | `[B0, B1]` | `[B2, B3, B0, B1]` | `[B6, B7, B4, B5, B2, B3, B0, B1]` |
| **`BADC`** *(Byte Swap)* | Big-Endian | Little-Endian | `[B1, B0]` | `[B1, B0, B3, B2]` | `[B1, B0, B3, B2, B5, B4, B7, B6]` |
| **`DCBA`** *(Little-Endian)* | Little-Endian | Little-Endian | `[B1, B0]` | `[B3, B2, B1, B0]` | `[B7, B6, B5, B4, B3, B2, B1, B0]` |

### 4.5 Linear Scaling ($y = mx + c$) and Inverse Scaling ($x = (y - c)/m$)
- Applies uniformly to all numeric Tags on reads ($y = mx + c$) and inversely on writes ($x = (y - c)/m$), including `RW`/`WO` commands and setpoints (e.g., `ScaleOffset = 1` on `HR` rows in vendor sheets is treated literally per the formula).
- **Identity bypass**: When `m == 1` and `c == 0`, bypass scaling arithmetic completely so `INT64`/`UINT64` preserve full 64-bit integer precision and `FLOAT32`/`FLOAT64` preserve exact IEEE 754 bit patterns.
- **Non-identity arithmetic**:
  - Integer-backed Tags (`INT16`, `UINT16`, `INT32`, `UINT32`, `INT64`, `UINT64`): compute read scaling and write inverse scaling in `.NET` `decimal` (lossless across 64-bit integers and free of binary float drift on `0.1`, `0.001`, etc.).
  - Floating-point Tags (`FLOAT32`, `FLOAT64`): compute in `double`.
- **Write rounding & bounds**: For integer types, round $x = (y - c)/m$ using `MidpointRounding.AwayFromZero`. Fail validation before transmitting if $x$ is non-finite or overflows the target type's min/max range (same non-finite/overflow check for `FLOAT32`/`FLOAT64`).

### 4.6 CSV History Threshold Rules
- `HistoryDeadband`, `HistoryMinSampleTimeMs`, and `HistoryMaxSampleTimeMs` apply at runtime **only when `HistoryMode = OnChange`**.
- On `EveryPoll` and `None` rows, non-`NA` values in those three columns are allowed and ignored at runtime (allowing mode switches without clearing thresholds), while still validated at CSV load time (`>= 0`, finite, `min <= max`).
- `HistoryDeadband` is evaluated in scaled engineering units: `0` or `null` logs on any change (`current != lastLogged`); `> 0` logs when `|current - lastLogged| >= deadband`.

---

## 5. Session Manifest, Connection Lifecycle, Coalescing, and Polling

### 5.1 Strict `session_manifest.jsonc` Schema (`schema_version == "1.0"`)
- **Shared JSONC parsing contract** (applies to all human-authored JSON inputs: **Session Manifest**, **Batch Script**, and `--db-config`): Parsed with native `.NET 8` `System.Text.Json` using `ReadCommentHandling = JsonCommentHandling.Skip` (`//` line comments and `/* ... */` block comments), `AllowTrailingCommas = true`, and `UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow` (unknown properties fail validation; zero extra dependencies; accurate syntax error line/column reporting preserved).
- **File extensions & strict outputs**: Input loading is extension-agnostic at runtime (accepts `.jsonc`, `.json`, or any explicit path passed to `--manifest`, `<batch-file>`, or `--db-config`). `.jsonc` is the canonical documented convention so editors do not flag comments. All machine-generated outputs (`--format json`/`ndjson`, `--out`, `--poll-out`, `--log-format json`) and Outage Spool files (`session.json`, `*.ndjson`) remain strict RFC 8259 JSON.
- **Collect-all validation**: Validate the entire manifest and all enabled Target Servers' Tag Mapping CSVs, reporting every error before failing startup.
- **Path resolution**: Relative `tag_mapping_csv` paths resolve against the manifest file's parent directory (normalized cross-platform).
- **`enabled: false` entries**: Validate JSON field types and bounds (so disabled configs do not silently rot), but skip loading their `tag_mapping_csv` and skip Tag uniqueness, DB registration, and network setup.

#### Root Properties
| Property | Type | Required / Default | Rules |
| :--- | :--- | :--- | :--- |
| `schema_version` | `string` | Required | Exact `"1.0"`. |
| `session_name` | `string` | Required | Non-empty after trim. |
| `file_logging` | `bool` | Optional (`false`) | Session-scoped only (invalid in `defaults` / `target_servers`). |
| `file_logging_max_file_size_mb` | `int` | Optional (`10`) | `>= 1`. Session-scoped only. |
| `file_logging_max_files` | `int` | Optional (`10`) | `>= 1`. Session-scoped only. |
| `defaults` | `object` | Optional | Inheritable Target Server defaults (table below). |
| `target_servers` | `array` | Required | Must contain at least one `enabled: true` entry; `name` case-insensitively unique across all entries. |

#### `defaults` & `target_servers[]` Properties (3-Tier Inheritance: Target Server → `defaults` → Built-in)
| Property | Scope | Built-in Default | Validation Rules |
| :--- | :--- | :--- | :--- |
| `enabled` | `target_servers[]` | `true` | Boolean. |
| `name` | `target_servers[]` | *(required)* | Non-empty trimmed; case-insensitively unique across all entries. |
| `protocol` | `target_servers[]` | *(required)* | `ProtocolKind` (`ModbusTCP` supported in v1). |
| `server_ip` | `target_servers[]` | *(required)* | Non-empty IPv4/IPv6 literal or DNS hostname. |
| `server_protocol_address_id` | `target_servers[]` | *(required)* | Integer `0..255` (Modbus Unit ID). |
| `tag_prefix` | `target_servers[]` | `null` (empty) | Forbids internal whitespace and control characters. |
| `tag_mapping_csv` | `target_servers[]` | *(required)* | Absolute or manifest-relative path (checked only when `enabled: true`). |
| `client_ip` | Both | `null` (OS default) | Valid IPv4/IPv6 literal (not hostname). |
| `client_port` | Both | `null` (ephemeral) | `1..65535` (omit or `null` for ephemeral port `0`). |
| `server_port` | Both | `502` | `1..65535`. |
| `poll_period_ms` | Both | `1000` | `>= 1`. (`poll_timeout_ms > poll_period_ms` is explicitly allowed.) |
| `poll_timeout_ms` | Both | `500` | `>= 1`. |
| `poll_retries` | Both | `3` | `>= 0`. |
| `connect_timeout_ms` | Both | `3000` | `>= 1`. |
| `reconnect_delay_ms` | Both | `5000` | `>= 0`. |
| `inter_frame_delay_ms` | Both | `0` | `>= 0`. |
| `coalesce_max_gap` | Both | `10` | `>= 0`. |
| `max_registers_per_read` | Both | `125` | `1..125`. |
| `max_coils_per_read` | Both | `2000` | `1..2000`. |
| `read_only` | Both | `false` | Overrides CSV `Access` (`RW`/`WO` blocked). |
| `force_multiple_writes` | Both | `false` | Forces FC `0x0F` / `0x10` on single-element writes (not FC `0x16`). |
| `enable_tag_history` | Both | `true` | `false` disables `tag_samples` logging for this Target Server. |
| `share_connection` | Both | `false` | Opt-in TCP `Connection` sharing for TCP-to-RTU gateways. |

### 5.2 Coalescing Algorithm & `PollMultiplier`
1. Exclude `WO` Tags from polling.
2. Partition readable (`RO`/`RW`) Tags by Modbus area (`COIL` → FC `0x01`, `DI` → FC `0x02`, `HR` → FC `0x03`, `IR` → FC `0x04`), **ignoring `PollMultiplier`** during coalescing.
3. Within each area, sort Tags by start address (tie-break by larger end address).
4. Greedily merge the next Tag into the current block whenever `gap <= coalesce_max_gap` (`gap = max(0, nextStart - currentEndExclusive)`) and the merged span fits within `max_registers_per_read` (`HR`/`IR`) or `max_coils_per_read` (`COIL`/`DI`). Overlapping/bit Tags have `gap = 0` and coalesce into the same block.
5. Each block's effective poll multiplier is **`min(PollMultiplier)`** across all Tags in that block. Tick `0` polls all blocks; subsequent tick `k` polls blocks where `k % blockPollMultiplier == 0`.
6. Every successful read of a block decodes all Tags in that block, emits them to live output, and evaluates each Tag's history filter using that Tag's own `HistoryMode`/thresholds.

### 5.3 Adaptive Single-Span Fallback on `0x02 Illegal Data Address`
- If a multi-Tag coalesced block returns Modbus Exception `0x02 Illegal Data Address`, split that block into **single-span reads**: group Tags sharing the **exact same register/coil address span** (e.g., multiple `HR:10.<bit>` Tags) into one wire read of that span.
- Permanently pin those split single-span read units in the Target Server's read plan for the remainder of the Session, revert each split unit's effective poll multiplier to `min(PollMultiplier)` of the Tags in that span, execute those reads immediately in the current cycle, and log a warning naming the affected block, address range, and Tags.
- Non-`0x02` exceptions never split blocks.

### 5.4 Poll Scheduling, Retry, `Offline`, and Reconnect State Machine
- **Fixed-rate scheduling**: `TimeProvider`-backed fixed-rate cadence targeting `t0 + k * poll_period_ms`. On overrun, log an overrun warning, increment `ips.modbus.client.poll.overruns`, and resume at the next tick boundary with **no catch-up bursts**. On recovery from `Offline`, poll immediately and restart cadence from recovery without flagging offline duration as overruns.
- **Non-fatal startup reachability**: If an enabled Target Server fails to connect at Session start, log a warning, mark it `Offline`, immediately emit transition-only `BadDisconnected` (or `BadTimeout`) markers for its history-enabled Tags, and retry on `reconnect_delay_ms` while sibling Target Servers keep polling.
- **Comms-error retries (`Timeout`, `TransportError`, `ProtocolError`)**: Because `Timeout`/`ProtocolError` fault and close the TCP socket, each retry (up to `poll_retries`, i.e., `1 + poll_retries` total attempts) opens a fresh TCP socket (bounded by `connect_timeout_ms`) and retries the failed request.
- **Modbus Exception handling**: Valid exceptions (`0x01`–`0x0B`) keep the TCP socket open. Retry **only** transient exceptions **`0x06 Server Device Busy`** and **`0x0B Gateway Target Device Failed to Respond`** in-place on the open socket up to `poll_retries` (obeying `inter_frame_delay_ms`) before emitting `BadModbusException` with `quality_detail`. All other exceptions (and `0x02` on an already single-span read) fail immediately without consuming `poll_retries` and emit transition-only `BadModbusException`.
- **Retry exhaustion → `Offline`**: Abort remaining blocks in the current poll cycle, transition to `Offline`, emit transition-only `BadTimeout` (if exhausted by timeouts) or `BadDisconnected` (connect/transport/protocol failure) markers for monitored Tags (clearing `OnChange` baselines), and wait `reconnect_delay_ms` before attempting to reconnect.
- **Pinned `client_port` socket reuse (`SO_REUSEADDR` / `TIME_WAIT`)**:
  - Enable `SocketOptionName.ReuseAddress` **only** when `client_port` is explicitly set (never for ephemeral port `0`).
  - On **faulted** close of a pinned-port socket (`Timeout`, `TransportError`, `ProtocolError`), apply `LingerOption(enable: true, seconds: 0)` to send a TCP `RST` and avoid 60–240 s `TIME_WAIT` lockouts on Windows and Linux. Graceful shutdown sends a clean TCP `FIN`.
  - If reconnect encounters `AddressAlreadyInUse` (`EADDRINUSE` / `WSAEADDRINUSE` / `EADDRNOTAVAIL`), treat as a transient connect failure, log a `TIME_WAIT` diagnostic hint, and retry on `reconnect_delay_ms`.

### 5.5 Multi-Server Concurrency, `share_connection`, and Two-Priority Write Gate
- Each enabled Target Server runs its own independent async polling loop.
- **`share_connection: false` (default)**: Dedicated TCP `Connection` per Target Server. Startup validation rejects two unshared enabled Target Servers pinning the same `(client_ip, client_port, server_ip, server_port)` when `client_port` is explicitly set.
- **`share_connection: true`**: Enabled Target Servers matching `(client_ip, client_port, server_ip, server_port)` share one TCP `Connection` (sharing 1-in-flight serialization and `inter_frame_delay_ms` for RS-485 TCP-to-RTU gateways). Startup validation requires distinct `server_protocol_address_id` (Unit ID) and identical connection-level settings (`connect_timeout_ms`, `reconnect_delay_ms`, `inter_frame_delay_ms`) across sharing entries. A lone `share_connection: true` entry is valid.
- **Fault isolation on shared `Connection`s**: Exhausted TCP-level faults mark the shared `Connection` `Offline` (pausing all Target Servers on it and emitting `BadTimeout`/`BadDisconnected` until `reconnect_delay_ms` reconnects). Valid Modbus exceptions (such as `0x0B` on one Unit ID) affect **only** that Target Server while sibling Unit IDs continue polling.
- **Two-priority write gate**: Ahead of each `Connection`'s 1-in-flight `IModbusTransport`:
  - **`High`** priority: explicit writes (`run -i`, `batch`) plus immediate `--verify` read-back (atomic pair so no poll block interleaves), and on-demand `read`/`assert`/`wait_until` steps.
  - **`Normal`** priority: scheduled polling read blocks.
  - In-flight transactions finish cleanly before a queued `High` request executes next, still obeying `inter_frame_delay_ms`.
  - **Fail-fast when `Offline`**: Writes targeting an `Offline` `Connection` fail immediately with an `Offline` error rather than blocking behind `reconnect_delay_ms`.

---

## 6. TimescaleDB Persistence, History Filtering, and Outage Resilience

Recorded in [ADR 0001](../../docs/adr/0001-timescaledb-hypertable-schema-and-deletion.md) and [ADR 0003](../../docs/adr/0003-hybrid-memory-and-ndjson-disk-spool.md).

### 6.1 Session Lifecycle & Metadata
- **`session_id`**: Client-generated `UUIDv7` (`UuidV7.NewGuid(TimeProvider)`) created before any DB round-trip so offline outage buffering can stamp IDs immediately.
- **Repeated `session_name`**: Always creates a **new** Session with a fresh `session_id` (never silently merged or rejected).
- **Shutdown vs crash**: Graceful completion or `SIGINT`/`SIGTERM` updates `ended_at = now()` and `status = 'completed'` (or `'failed'` on fatal error / interrupted `batch`). Abrupt termination (`SIGKILL` / power loss) leaves `status = 'running'` and `ended_at IS NULL` (no background heartbeat updater or orphan reaper).
- **Persisted manifest (`manifest_json` & `manifest_sha256`)**: Because PostgreSQL `JSONB` rejects comments and trailing commas, the validated manifest is parsed via `JsonDocument` (`CommentHandling = JsonCommentHandling.Skip`, `AllowTrailingCommas = true`) and serialized to compact UTF-8 strict RFC 8259 JSON (`WriteIndented = false`). That strict JSON is stored in `sessions.manifest_json` (schema unchanged; comments remain in the source file only, with no extra raw column) and duplicated in Outage Spool `session.json`. `sessions.manifest_sha256` is the SHA-256 hex digest of those exact compact UTF-8 bytes so comment, whitespace, and `CRLF`/`LF` edits preserve the same semantic config hash across `win-x64` and `linux-x64`.

### 6.2 Database Connection & Tuning Configuration (5-Tier Precedence)
Database credentials are strictly excluded from `session_manifest.jsonc`. Precedence (highest → lowest):
1. **CLI flags**: `--db-connection-string` OR discrete `--db-host`, `--db-port`, `--db-name`, `--db-user`, `--db-password`, `--db-ssl-mode`; plus `--db-config <path>`, `--no-auto-migrate`, `--db-allow-offline-start`, `--db-spool-dir`, `--db-spool-max-mb`, `--db-shutdown-timeout-ms`.
2. **`IPS_DB_*` environment variables**: `IPS_DB_CONNECTION_STRING` OR `IPS_DB_HOST`, `IPS_DB_PORT`, `IPS_DB_NAME`, `IPS_DB_USER`, `IPS_DB_PASSWORD`, `IPS_DB_SSL_MODE`; plus `IPS_DB_ALLOW_OFFLINE_START`, `IPS_DB_SPOOL_DIR`, `IPS_DB_SPOOL_MAX_MB`, `IPS_DB_SHUTDOWN_TIMEOUT_MS`, `IPS_DB_BATCH_SIZE`, `IPS_DB_FLUSH_INTERVAL_MS`, `IPS_DB_MEMORY_BUFFER_CAPACITY`, `IPS_DB_WRITE_BUFFER_CAPACITY`, `IPS_DB_SPOOL_SEGMENT_MB`, `IPS_DB_RECONNECT_MIN_DELAY_MS`, `IPS_DB_RECONNECT_MAX_DELAY_MS`, `IPS_DB_REPLAY_BATCH_SIZE`, `IPS_DB_REPLAY_BATCH_DELAY_MS`.
3. **Standard libpq `PG*` environment variables** (connection fields only): `PGHOST`, `PGPORT`, `PGDATABASE`, `PGUSER`, `PGPASSWORD`, `PGSSLMODE`.
4. **JSONC DB configuration file (`--db-config <path>`)**: Parsed with the shared JSONC `System.Text.Json` options (`//`, `/* */`, trailing commas, `JsonUnmappedMemberHandling.Disallow`; extension-agnostic at runtime). Accepts `connection_string` OR discrete `host`, `port` (default `5432`), `database`, `username`, `password`, `ssl_mode` (default `Prefer`), plus optional tuning fields below.
5. **Built-in defaults**:

| JSON Key (`--db-config`) | Default | Notes |
| :--- | :--- | :--- |
| `port` | `5432` | PostgreSQL TCP port. |
| `ssl_mode` | `Prefer` | Npgsql `SslMode`. |
| `connect_timeout_s` | `15` | Connection timeout (seconds). |
| `command_timeout_s` | `30` | Command timeout (seconds). |
| `max_pool_size` | `10` | `NpgsqlDataSource` pool size. |
| `allow_offline_start` | `false` | `--db-allow-offline-start`. |
| `spool_dir` | `<exe-dir>/spool` | `Path.Combine(AppContext.BaseDirectory, "spool")`; `--db-spool-dir`. |
| `spool_segment_mb` | `4` | Max MB per NDJSON spool segment. |
| `spool_max_mb` | `256` | Max MB per Session (`0` disables disk spill). `--db-spool-max-mb`. |
| `batch_size` | `500` | Live `UNNEST` flush row threshold. |
| `flush_interval_ms` | `1000` | Live flush timer threshold. |
| `memory_buffer_capacity` | `10000` | Bounded in-memory `Tag Samples` queue (~2–3 MB RAM). |
| `write_buffer_capacity` | `1000` | Dedicated protected `Write Audit Records` buffer. |
| `reconnect_min_delay_ms` | `1000` | Initial DB reconnect backoff. |
| `reconnect_max_delay_ms` | `30000` | Maximum DB reconnect backoff. |
| `replay_batch_size` | `2000` | Outage Spool replay `UNNEST` batch size. |
| `replay_batch_delay_ms` | `50` | Inter-batch throttle delay during replay. |
| `shutdown_flush_timeout_ms` | `5000` | `--db-shutdown-timeout-ms`. |

- **Same-layer conflict**: Supplying both a connection string and discrete connection fields in the **same** layer fails validation (exit code `2` / `6`). Across layers, a higher-precedence discrete field overrides the corresponding parameter in a lower-precedence connection string.
- **No-DB activation rule**: When **no** enabled Target Server has `enable_tag_history: true` with at least one Tag whose `HistoryMode != None` (and in standalone commands `read`, `write`, `poll`, `repl`, `bench`, `validate`, or `batch --no-db`), DB config is optional and no DB connection is opened. When history logging is active and no DB config is provided, fail fast at startup with exit code `6`.

### 6.3 PostgreSQL / TimescaleDB Schema & DbUp Migrations
Embedded SQL scripts via **DbUp (`dbup-postgresql`)** with `.WithTransactionPerScript()` are the **sole schema source of truth** (compatible with `PublishSingleFile=true` and `PublishTrimmed=false`). Migrations run automatically at startup when DB logging is active; pass `--no-auto-migrate` for DBA-managed environments or invoke `ipsModbusClient db init`.

```sql
-- sessions (regular table)
CREATE TABLE IF NOT EXISTS sessions (
    session_id      UUID PRIMARY KEY,
    session_name    TEXT NOT NULL,
    started_at      TIMESTAMPTZ NOT NULL,
    ended_at        TIMESTAMPTZ NULL,
    status          TEXT NOT NULL CHECK (status IN ('running', 'completed', 'failed')),
    cli_version     TEXT NOT NULL,
    host_name       TEXT NOT NULL,
    manifest_sha256 TEXT NOT NULL, -- SHA-256 of compact comment-stripped UTF-8 manifest JSON
    manifest_json   JSONB NOT NULL -- comment-stripped strict JSON; sanitized, never contains DB credentials
);
CREATE INDEX IF NOT EXISTS idx_sessions_name_started ON sessions (session_name, started_at DESC);
CREATE INDEX IF NOT EXISTS idx_sessions_started ON sessions (started_at DESC);

-- session_tags (regular table; includes Access = WO Tags for tag_writes FK)
CREATE TABLE IF NOT EXISTS session_tags (
    session_id         UUID NOT NULL REFERENCES sessions(session_id) ON DELETE CASCADE,
    tag_id             INTEGER NOT NULL, -- client-assigned 1-based ordinal per Session
    tag_name           TEXT NOT NULL,
    base_tag_name      TEXT NOT NULL,
    target_server_name TEXT NOT NULL,
    address            TEXT NOT NULL,
    data_type          TEXT NOT NULL,
    endianness         TEXT NOT NULL, -- normalized: ABCD, CDAB, BADC, DCBA
    scale_multiplier   NUMERIC NOT NULL,
    scale_offset       NUMERIC NOT NULL,
    units              TEXT NULL,
    history_mode       TEXT NOT NULL,
    description        TEXT NULL,
    PRIMARY KEY (session_id, tag_id),
    UNIQUE (session_id, tag_name)
);
CREATE INDEX IF NOT EXISTS idx_session_tags_tag_name ON session_tags (tag_name, session_id);

-- tag_samples (TimescaleDB hypertable, intentionally FK-free per ADR 0001)
CREATE TABLE IF NOT EXISTS tag_samples (
    time           TIMESTAMPTZ NOT NULL, -- acquisition UTC timestamp
    session_id     UUID NOT NULL,
    tag_id         INTEGER NOT NULL,
    quality        SMALLINT NOT NULL,    -- 0=Good, 1=BadTimeout, 2=BadDisconnected, 3=BadModbusException, 4=BadDecodeError
    quality_detail TEXT NULL,
    value_double   DOUBLE PRECISION NULL, -- FLOAT32, FLOAT64
    value_int      BIGINT NULL,           -- unscaled INT16, UINT16, INT32, UINT32, INT64, HEX16, HEX32
    value_numeric  NUMERIC NULL,          -- unscaled UINT64, or decimal-scaled integer Tags
    value_bool     BOOLEAN NULL,          -- BOOL
    PRIMARY KEY (session_id, tag_id, time)
);
SELECT create_hypertable('tag_samples', by_range('time', INTERVAL '1 day'), if_not_exists => TRUE);

-- Best-effort columnar compression (Apache-only TimescaleDB builds succeed with a warning)
DO $$
BEGIN
    ALTER TABLE tag_samples SET (
        timescaledb.compress,
        timescaledb.compress_segmentby = 'session_id, tag_id',
        timescaledb.compress_orderby = 'time DESC'
    );
    PERFORM add_compression_policy('tag_samples', INTERVAL '7 days', if_not_exists => TRUE);
EXCEPTION WHEN OTHERS THEN
    RAISE NOTICE 'TimescaleDB compression unavailable: %', SQLERRM;
END $$;

-- tag_writes (regular table for Write Audit Records)
CREATE TABLE IF NOT EXISTS tag_writes (
    write_id        UUID PRIMARY KEY, -- client-generated UUIDv7 for idempotent replay
    time            TIMESTAMPTZ NOT NULL,
    session_id      UUID NOT NULL,
    tag_id          INTEGER NOT NULL,
    requested_value TEXT NOT NULL,
    function_code   SMALLINT NOT NULL,
    verified        BOOLEAN NULL,
    succeeded       BOOLEAN NOT NULL,
    error_detail    TEXT NULL,
    FOREIGN KEY (session_id, tag_id) REFERENCES session_tags(session_id, tag_id) ON DELETE CASCADE
);
CREATE INDEX IF NOT EXISTS idx_tag_writes_session_time ON tag_writes (session_id, time DESC);
CREATE INDEX IF NOT EXISTS idx_tag_writes_session_tag_time ON tag_writes (session_id, tag_id, time DESC);

-- v_tag_samples (read-only Grafana convenience view)
CREATE OR REPLACE VIEW v_tag_samples AS
SELECT
    ts.time,
    ts.session_id,
    s.session_name,
    ts.tag_id,
    st.tag_name,
    st.target_server_name,
    st.data_type,
    st.units,
    ts.quality,
    ts.quality_detail,
    ts.value_double,
    ts.value_int,
    ts.value_numeric,
    ts.value_bool,
    COALESCE(
        ts.value_double,
        ts.value_int::double precision,
        ts.value_numeric::double precision,
        ts.value_bool::integer::double precision
    ) AS numeric_value
FROM tag_samples ts
JOIN sessions s ON s.session_id = ts.session_id
JOIN session_tags st ON st.session_id = ts.session_id AND st.tag_id = ts.tag_id;

-- Atomic Session deletion (targets compress_segmentby cleanly without RI decompression pitfalls)
CREATE OR REPLACE FUNCTION delete_session(p_session_id UUID)
RETURNS TABLE(deleted_samples BIGINT, deleted_sessions BIGINT)
LANGUAGE plpgsql AS $$
DECLARE
    v_samples BIGINT;
    v_sessions BIGINT;
BEGIN
    DELETE FROM tag_samples WHERE session_id = p_session_id;
    GET DIAGNOSTICS v_samples = ROW_COUNT;

    DELETE FROM sessions WHERE session_id = p_session_id;
    GET DIAGNOSTICS v_sessions = ROW_COUNT;

    RETURN QUERY SELECT v_samples, v_sessions;
END $$;
```

- Only the final engineering value is stored in `tag_samples` (pre-scale raw wire values are not duplicated).
- Bad-quality rows (`quality <> 0`) store `NULL` in all four `value_*` columns and are emitted **transition-only** (once per affected Tag on Good→Bad or Bad-reason change).

### 6.4 Runtime History Filtering Semantics
1. **`enable_tag_history` override**: `false` disables `tag_samples` logging for all Tags on that Target Server; `true` obeys each Tag's CSV `HistoryMode` (does **not** force `None` Tags to log).
2. **First Good read**: Always logs immediately to establish `(lastLoggedValue, lastLoggedTime)`.
3. **`OnChange` min/max interaction**: Suppress while `elapsed < HistoryMinSampleTimeMs`. Once `elapsed >= HistoryMinSampleTimeMs`, compare `current` against `lastLoggedValue` (never suppressed intermediate polls) using the scaled `HistoryDeadband` rule. If still within deadband when `elapsed >= HistoryMaxSampleTimeMs`, force a heartbeat log and reset `lastLoggedTime`.
4. **Bad-quality / disconnect baseline reset**: Any transition to Bad quality clears the Tag's `OnChange` baseline so the first Good read after recovery logs immediately (bypassing min sample time and deadband).
5. **`NaN` & non-numeric `OnChange`**: For `FLOAT32`/`FLOAT64`, `NaN` → `NaN` is unchanged and finite ↔ `NaN` is a change; for `BOOL`, `HEX16`, and `HEX32`, log on any `!=` change (ignoring `HistoryDeadband`).

### 6.5 Outage Resilience, Hybrid Buffering & NDJSON Outage Spool
- **Startup**: Fail fast by default (exit code `6`) when TimescaleDB is unreachable at startup. Pass `--db-allow-offline-start` (or `IPS_DB_ALLOW_OFFLINE_START=true` / `allow_offline_start: true`) to start in `Degraded` state and buffer locally on transient unreachability. Missing DB config (when history is active) and permanent auth/schema/privilege errors always fail fast.
- **Mid-Session outages**: Transient DB drops never stop or stall Modbus polling, live output, or `--out` file logging.
- **Single dedicated background DB writer**: All Target Servers feed one async writer owning one `NpgsqlDataSource` pool.
  - While `Healthy`, `Tag Samples` remain strictly in memory (zero disk I/O) and flush via `INSERT INTO tag_samples (...) SELECT * FROM unnest(...) ON CONFLICT (session_id, tag_id, time) DO NOTHING` on `batch_size` (`500`) or `flush_interval_ms` (`1000 ms`).
  - `Write Audit Records` flush promptly on the same ordered writer pipeline via `INSERT INTO tag_writes (...) VALUES (...) ON CONFLICT (write_id) DO NOTHING`, protected by their own `1,000`-record buffer so high-rate `Tag Samples` cannot evict write audits.
- **Bounded local NDJSON Outage Spool (`ISampleSpool` seam)**:
  - Activates only when `Degraded` and the in-memory queue reaches capacity (or during shutdown flush timeout).
  - Default root: `Path.Combine(AppContext.BaseDirectory, "spool")` (`PublishSingleFile`-safe; never uses `Assembly.Location`), overridable via `--db-spool-dir`, `IPS_DB_SPOOL_DIR`, or `spool_dir`.
  - Layout: `<spool_dir>/<session_id>/` with `session.json` (`sessions` + `session_tags` snapshot, updated with final `ended_at`/`status` on graceful shutdown) plus append-only numbered segments (`samples-000001.ndjson`, `writes-000001.ndjson`).
  - Limits & eviction: `4 MB` max per segment (`spool_segment_mb`), `256 MB` cap per Session (`spool_max_mb`; `0` disables disk spill). On cap exhaustion, delete oldest closed segment (**drop-oldest**) and record exact dropped row count.
  - Local disk I/O error fallback: log a loud error and fall back to in-memory drop-oldest ring buffer without interrupting Modbus polling.
  - Auto-cleanup & crash recovery: Delete `<spool_dir>/<session_id>/` automatically once fully committed. If unflushed data remains after shutdown timeout or crash, recover via `ipsModbusClient db replay [--spool-dir <path>]` (idempotently upserting `sessions` + `session_tags`, replaying segments chronologically, applying completion metadata, and deleting each Session folder only after commit).
- **3-way error classifier (`NpgsqlException.IsTransient` & `PostgresException.SqlState` only)**:
  1. **Transient** (`IsTransient == true`, Class `08`, `57P01`–`57P03`, `53000`/`53300`/`53400`, `40001`/`40P01`, `55P03`, plus `53100` `disk_full` / `53200` `out_of_memory` with loud alerting) → `Degraded`, buffer/spool, backoff.
  2. **Permanent data/constraint** (`22xxx`, unhandled `23xxx`) → log diagnostic error, increment `ips.db.samples.dropped` (`reason="permanent"`), discard failing batch/record (prevents poison-pill head-of-line blocking), keep running.
  3. **Permanent auth/schema/privilege** (`28xxx`, `3D000`, `42501`, `42P01`) → stop retrying immediately, transition to `Failed`, exit `6`.
- **Reconnect backoff & replay**:
  - `TimeProvider`-backed exponential backoff with ±20% jitter: `1 s` → `30 s`, resetting immediately to `1 s` on any successful write.
  - Offline-start bootstrap order on first connect: (1) DbUp migrations (unless `--no-auto-migrate`), (2) idempotent upsert of `sessions` and `session_tags` (`ON CONFLICT DO NOTHING`).
  - Chronological throttled replay: oldest spool segments → buffered memory queue → live tail, in `2,000`-row `UNNEST` batches with `50 ms` inter-batch delay. Whole-segment commit-then-delete (re-replay full segment on mid-replay outage via `ON CONFLICT DO NOTHING`).
- **Graceful shutdown (`SIGINT`/`SIGTERM`)**:
  - First signal stops Modbus polling loops and interactive input, then attempts to flush remaining buffered `Tag Samples`, `Write Audit Records`, and final `sessions` update (`ended_at`, `status = 'completed'`) within `shutdown_flush_timeout_ms` (`5,000 ms`).
  - If `Degraded` or flush timeout expires (and disk spooling enabled), immediately dump remaining memory buffers + final `session.json` metadata to `<spool_dir>/<session_id>/`.
  - Second `Ctrl+C` aborts waiting on TimescaleDB immediately.
  - Log shutdown summary: rows flushed, rows preserved in Outage Spool (with spool path and `ipsModbusClient db replay` command), and rows dropped (overflow / permanent).
- **State visibility**: Log immediately on `Healthy`/`Degraded`/`Replaying`/`Failed` transitions plus a throttled `30 s` status summary while `Degraded`/`Replaying`.

### 6.6 Grafana Reference Verification Queries
All queries use native `TIMESTAMPTZ` and Grafana's PostgreSQL macros. Configure template variables as Multi-value + Include All with Custom All value `'__all__'`:

```sql
-- Variable: $session_id
SELECT
  session_id::text AS __value,
  session_name || ' (' || to_char(started_at AT TIME ZONE 'UTC', 'YYYY-MM-DD HH24:MI:SS') || 'Z)' AS __text
FROM sessions
ORDER BY started_at DESC;

-- Variable: $tag_name
SELECT DISTINCT tag_name
FROM session_tags
WHERE ('__all__' = ANY(ARRAY[$session_id]::text[])
   OR session_id::text = ANY(ARRAY[$session_id]::text[]))
ORDER BY tag_name;

-- 1. Single-session Time Series panel
SELECT
  $__timeGroupAlias(time, $__interval),
  tag_name AS metric,
  AVG(numeric_value) AS value
FROM v_tag_samples
WHERE $__timeFilter(time)
  AND session_id = '$session_id'::uuid
  AND ('__all__' = ANY(ARRAY[$tag_name]::text[]) OR tag_name = ANY(ARRAY[$tag_name]::text[]))
  AND quality = 0
GROUP BY 1, 2
ORDER BY 1, 2;

-- 2. Multi-session / All-session Time Series panel
SELECT
  $__timeGroupAlias(time, $__interval),
  session_name || ' / ' || tag_name AS metric,
  AVG(numeric_value) AS value
FROM v_tag_samples
WHERE $__timeFilter(time)
  AND ('__all__' = ANY(ARRAY[$session_id]::text[]) OR session_id::text = ANY(ARRAY[$session_id]::text[]))
  AND ('__all__' = ANY(ARRAY[$tag_name]::text[]) OR tag_name = ANY(ARRAY[$tag_name]::text[]))
  AND quality = 0
GROUP BY 1, 2
ORDER BY 1, 2;

-- 3. Table / Latest exact values panel (preserves exact INT64/UINT64/NUMERIC text and 0x hex)
SELECT DISTINCT ON (session_id, tag_id)
  time,
  session_name,
  tag_name,
  CASE
    WHEN data_type = 'HEX16' AND value_int IS NOT NULL THEN '0x' || UPPER(LPAD(TO_HEX(value_int), 4, '0'))
    WHEN data_type = 'HEX32' AND value_int IS NOT NULL THEN '0x' || UPPER(LPAD(TO_HEX(value_int), 8, '0'))
    ELSE COALESCE(value_int::text, value_numeric::text, value_double::text, value_bool::text)
  END AS exact_value,
  units,
  quality,
  quality_detail
FROM v_tag_samples
WHERE $__timeFilter(time)
  AND ('__all__' = ANY(ARRAY[$session_id]::text[]) OR session_id::text = ANY(ARRAY[$session_id]::text[]))
  AND ('__all__' = ANY(ARRAY[$tag_name]::text[]) OR tag_name = ANY(ARRAY[$tag_name]::text[]))
ORDER BY session_id, tag_id, time DESC;

-- 4. Bad-quality / comms-loss annotations
SELECT
  time,
  tag_name || ': quality=' || quality || COALESCE(' (' || quality_detail || ')', '') AS text,
  session_name AS tags
FROM v_tag_samples
WHERE $__timeFilter(time)
  AND ('__all__' = ANY(ARRAY[$session_id]::text[]) OR session_id::text = ANY(ARRAY[$session_id]::text[]))
  AND quality <> 0
ORDER BY time;

-- 5. Commissioning write annotations
SELECT
  w.time,
  t.tag_name || ' = ' || w.requested_value || ' (FC 0x' || UPPER(LPAD(TO_HEX(w.function_code::int), 2, '0')) || ', ok=' || w.succeeded || ')' AS text,
  s.session_name AS tags
FROM tag_writes w
JOIN sessions s ON s.session_id = w.session_id
JOIN session_tags t ON t.session_id = w.session_id AND t.tag_id = w.tag_id
WHERE $__timeFilter(w.time)
  AND ('__all__' = ANY(ARRAY[$session_id]::text[]) OR w.session_id::text = ANY(ARRAY[$session_id]::text[]))
ORDER BY w.time;
```

---

## 7. CLI Command Taxonomy, Output Contracts, Diagnostics, and `bench`

Built with **`System.CommandLine` (`2.0.x`)** and **`Spectre.Console`** (strictly for human `--format table` output; plain `TextWriter` for `json`, `ndjson`, and `csv` so zero ANSI escape sequences ever leak into piped output).

### 7.1 Subcommand Tree (9 Commands) & Flag Scoping
| Command | Purpose |
| :--- | :--- |
| `read` | One-shot read (manifest-less raw addressing, or Tag lookup via `--manifest` / `--tags`). |
| `write` | One-shot write (raw or Tag-aware; `--verify`, `--yes`/`-y`/`--force`, `--force-multiple-writes`, `--raw`). |
| `poll` | Ad-hoc continuous polling of one target (raw or `--tags` CSV, no manifest/DB; `--interval-ms`, `--on-change`, `--count`/`--duration`, `--live`). |
| `run` | Full Session Manifest multi-server collector with TimescaleDB history + Outage Spool (optional `--interactive` / `-i`). |
| `repl` | Standalone interactive commissioning shell (no DB Session, no automatic background polling). |
| `batch` | Declarative **Batch Script** execution paired with a Session Manifest. |
| `bench` | Read-only latency and throughput benchmark against a single target. |
| `validate` | Offline collect-all validation of a Session Manifest (`--manifest`), Tag Mapping CSVs, and optional Batch Script (`--batch`). |
| `db` | DB admin group: `db init`, `db delete-session <session-id>`, `db replay [--spool-dir <path>]`. |

**Flag scoping**:
- **Global flags** (all commands): `--read-only`, `--format <table|json|ndjson|csv>` (default `table`), `--verbose` (`-v`), `--log-level <trace|debug|info|warn|error|none>`, `--hex-dump`, `--no-color` (also honors `NO_COLOR`), `--file-logging` (nullable bool; `--file-logging false` / `--no-file-logging`), `--log-dir <path>`, `--log-file <path>`, `--log-format <text|json>`, `--log-max-size-mb <N>`, `--log-max-files <N>`.
- **Data-stream file flags** (`read`, `poll`, `run`, `batch`, `bench`): `--out <path>`, `--out-format <csv|ndjson>`, `--out-overwrite`. (`batch` adds `--poll-out`, `--poll-out-format`, `--poll-out-overwrite`.)
- **Database flags** (strictly scoped to DB-capable commands, **excluding** standalone `repl`):
  - Connection flags (`run`, `batch`, `db`): `--db-config`, `--db-connection-string`, `--db-host`, `--db-port`, `--db-name`, `--db-user`, `--db-password`, `--db-ssl-mode`.
  - Migration/runtime/spool flags (`run`, `batch`): `--no-auto-migrate`, `--db-allow-offline-start`, `--db-spool-dir`, `--db-spool-max-mb`, `--db-shutdown-timeout-ms`.
  - Replay flag (`db replay`): `--spool-dir` / `--db-spool-dir`.

### 7.2 Addressing, `write` Input Syntax, and Ad-Hoc `poll`
- **Manifest-less raw mode (`read`, `write`, `poll`)**:
  - Connection flags: `--host <ip-or-hostname>` (required), `--port` (`502`), `--unit-id` (`1`), `--timeout-ms` (`2000`), `--connect-timeout-ms` (`3000`), `--client-ip`, `--client-port`, `--inter-frame-delay-ms` (`0`).
  - Addressing: `--fc <1|2|3|4|5|6|15|16|22> --addr <0-based>` **or** `--address <HR:100|IR:10.1|COIL:5|DI:1>`, plus `--type` (default `uint16` for registers, `bool` for coils/DIs/bits), `--endian` (default `ABCD`), `--scale-mult` (`1.0`), `--scale-offset` (`0.0`).
  - **`--count` (raw Modbus quantity)**: Raw number of registers (or coils/DIs) to request (e.g., `--fc 3 --addr 100 --count 4 --type float32` reads 4 registers = 2 `FLOAT32` values). Defaults to 1 element's register width (`2` for 32-bit, `4` for 64-bit, `1` for 16-bit/coil/DI/bit). Fail validation if supplied `--count` is not an exact multiple of `--type`'s width.
- **Tag-aware mode (`read`, `write`, `poll`)**:
  - `--manifest <path> --tag <TagName>` resolves from Session Manifest + CSV.
  - `--tags <csv-path> --host <ip> [--port ...] [--unit-id ...] [--tag <BaseTagName>]` resolves from a standalone CSV.
- **`write` syntax**:
  - Repeatable `--value <v>` (multi-register/multi-coil uses FC `0x10`/`0x0F`). Auto-FC obeys `--force-multiple-writes`; explicit `--fc 5`/`--fc 6` overrides are honored.
  - Bit/Mask: `--address HR:10.1 --value true` computes `And_Mask`/`Or_Mask` for FC `0x16`; explicit raw `--fc 22 --addr 10 --and-mask 0xFFFE --or-mask 0x0001` is also supported.
  - Engineering units by default (inverse scaling); `--raw` bypasses scaling.
  - Safety: `--verify`, `--verify-delay-ms` (`0`), `--verify-retries` (`0`), `--yes` / `-y` (alias `--force`).
- **Ad-hoc `poll`**:
  - `--interval-ms` (`1000`, `>= 1`), mutually exclusive `--count <N>` or `--duration <timespan>`, `--on-change`.
  - `poll --tags <csv> --host <ip>` with no `--tag` polls all readable (`RO`/`RW`) `ModbusTCP` Tags using the coalescing engine; repeatable `--tag <Name>` filters to those Tags.
  - Streaming `--format table` defaults to scrolling aligned timestamped rows on both `poll` and `run`. Opt-in `--live` on `poll` renders an in-place `Spectre.Console` live table on interactive TTYs (ignored when `stdout` is redirected or `--on-change` is set).

### 7.3 Strict `stdout` / `stderr` Separation, `--verbose`, and `--hex-dump`
- **`stdout`**: Strictly primary command data (`table`, `json`, `ndjson`, `csv`). Auto-strip ANSI colors/box drawing when `Console.IsOutputRedirected`, `--no-color`, or `NO_COLOR` is set.
- **`stderr`**: All diagnostics, `--verbose` logs, `--hex-dump` wire traces, warnings, errors, and interactive prompts.
- **`--verbose` (`-v`)**: Structured diagnostic logs on `stderr` (connection lifecycle, coalescing plan, transaction summary, retries/backoff).
- **`--hex-dump`**: Independent wire-trace switch on `stderr` (single-line TX/RX pair per transaction; retains partial RX bytes or `<none>` if 0 arrived):
  ```text
  [2026-12-14T21:42:10.123Z] TX target=10.0.1.20:502 tid=0x0001 uid=1 fc=0x03 len=12: 00 01 00 00 00 06 01 03 00 64 00 02
  [2026-12-14T21:42:10.125Z] RX target=10.0.1.20:502 tid=0x0001 uid=1 fc=0x03 len=13 rtt=2.14ms: 00 01 00 00 00 07 01 03 04 42 F6 E6 66
  ```
- **Documentation requirement**: `--help` and user docs must explicitly state that `--hex-dump` and `--verbose` write to `stderr` **and explain why**: enabling clean separation of data and packet traces (e.g., `ipsModbusClient poll ... --format csv --hex-dump > data.csv 2> wire.log`).

### 7.4 Canonical Output Schemas & `--out` Stream Logging
- All JSON keys use `snake_case`, UTC ISO-8601 (`yyyy-MM-ddTHH:mm:ss.fffZ`), `InvariantCulture`, and `JsonNumberHandling.AllowNamedFloatingPointLiterals` (`"NaN"`, `"Infinity"`, `"-Infinity"`). `BOOL` serializes as JSON boolean; `HEX16`/`HEX32` as uppercase `"0x00FF"`/`"0x0000ABCD"`.
- One-shot commands emit a single JSON document on `--format json` (one record per line on `--format ndjson`). Streaming commands (`poll`, `run`) emit flushed NDJSON on both `--format ndjson` and `--format json`.
- **Canonical sample record** (NDJSON keys & fixed RFC 4180 CSV column order): `timestamp`, `session_id` (null/empty outside `run`), `target`, `unit_id`, `tag` (null/empty in raw mode), `address`, `data_type`, `raw_hex` (space-separated big-endian wire words e.g. `0x42F6 0xE666`, full 16-bit word for `.bit` tags e.g. `0x0002`, `0x01`/`0x00` for coils/DIs, null/empty on Bad quality), `value`, `units`, `quality` (`Good`, `BadTimeout`, `BadDisconnected`, `BadModbusException`, `BadDecodeError`), `quality_detail`.
- **One-shot JSON envelopes**:
  - `read`: `{ "timestamp", "target", "unit_id", "function_code", "rtt_ms", "items": [ ... ] }`
  - `write`: `{ "timestamp", "target", "unit_id", "tag", "address", "function_code", "requested_value", "raw_hex", "rtt_ms", "verified", "read_back_value", "succeeded", "error" }`
  - `validate`: `{ "valid", "manifest", "batch", "steps_validated", "target_servers_enabled", "tags_loaded", "errors": [ { "file", "line", "column", "value", "message" } ] }` (`batch` and `steps_validated` present/populated when `--batch` is supplied).
  - `bench`: single JSON summary object (workload config, counts, `tps`, `latency_ms`: `min`/`avg`/`p50`/`p95`/`p99`/`max`, `timeouts`, `modbus_exceptions` incl. `by_code`, `transport_errors`, `protocol_errors`, `tcp_reconnects`).
- **Human `table` columns**: raw `read` (`Address`, `Raw Hex`, `Type`, `Value` + `Units`); Tag mode (`Tag`, `Address`, `Raw Hex`, `Value`, `Units`, `Quality`); `poll` prepends `Timestamp` (`HH:mm:ss.fffZ`); `run` prepends `Timestamp`, `Target`.
- **`--out <path>`**: Independent of `--format`. Infers format from `.csv` vs `.ndjson`/`.jsonl` (override via `--out-format <csv|ndjson>`); unrecognized extension without `--out-format` or open error fails fast (exit `2`). Appends by default (CSV header only on new/empty file; `--out-overwrite` truncates). Flushes after every poll cycle (or at most every `1 s`) and on shutdown. Mid-stream disk error disables `--out` with a `stderr` warning during `run` (keeping polling/DB alive) or flushes and exits `1` during standalone `poll`. On `bench`, `--out` writes only the final summary record so disk I/O never skews latency.

### 7.5 Standardized Exit Codes
| Code | Meaning |
| :--- | :--- |
| `0` | Success (including clean `SIGINT`/`SIGTERM` stop of continuous `run` or indefinite `poll` after graceful flush without fatal DB error) |
| `1` | Unexpected / internal error (or standalone `poll` mid-run `--out` disk failure) |
| `2` | CLI argument, Session Manifest, Tag Mapping CSV, Batch Script, or pre-flight validation error (including `--read-only`, `read_only`, `RO`/`WO` policy blocks, or missing non-TTY `--yes`) |
| `3` | TCP connection, DNS/local-bind, transport, timeout, or target `Offline` failure |
| `4` | Modbus protocol exception (`0x01`–`0x0B`) or MBAP framing/protocol error |
| `5` | Write `--verify` read-back mismatch **or** `batch` `assert`/`wait_until` mismatch |
| `6` | Fatal database error (missing DB config when history active, unreachable DB at startup without `--db-allow-offline-start`, permanent auth/schema/privilege error, or `db` subcommand failure) |
| `130` | Interrupted by `SIGINT` (`Ctrl+C`) / `SIGTERM` during finite commands (`read`, `write`, `batch`, `bench`, `db`, finite `poll --count`/`--duration`) |

### 7.6 `bench` Subcommand
- Restricted strictly to read FCs (`0x01`, `0x02`, `0x03`, `0x04`; default `0x03`), default `--addr 0`, `--block-size 10` (validated `1..125` registers or `1..2000` coils/DIs).
- Mutually exclusive `--duration` (default `10s`, e.g. `500ms`, `10s`, `2m`) or `--count <N>`; optional `--warmup <count-or-duration>` (default `0`, excluded from stats).
- `--concurrency <N>` (default `1`): `N` independent TCP `Connection`s (each 1-in-flight); rejects `--concurrency > 1` with pinned `--client-port`.
- Auto-reconnect paced by `--reconnect-delay-ms` (default `100 ms`).
- Percentiles (`min`/`avg`/`p50`/`p95`/`p99`/`max`) computed strictly over **succeeded** Modbus responses. Store exact samples up to `250,000` transactions, then automatically switch to a fixed-memory log-linear histogram (zero external packages).
- Exit codes: `0` if `>= 1` transaction succeeded; `3` if zero succeeded due to connection/timeout failure; `4` if all failures were Modbus exceptions.

---

## 8. Interactive REPL (`repl`), Live Interactive Writes (`run -i`), and Operational Safety

### 8.1 Modal `run --interactive` (`-i`) vs Standalone `repl`
- **`run --manifest <path>` (default)**: Non-interactive streaming collector (safe for pipes, CI, headless services).
- **`run --manifest <path> --interactive` (`-i`)**: Starts full Session (background polling, TimescaleDB, Outage Spool, `--out`) in **modal prompt mode**:
  - Background polling never writes to `stdout` while the prompt is active.
  - Async connection, retry, log, and DB/Outage Spool notices queue in a bounded `System.Threading.Channels` channel and flush cleanly between prompts.
  - `watch` subscribes to the already-running poller stream (zero extra wire polls) until `Enter` or `Ctrl+C` returns to the prompt while polling and DB ingestion never pause.
  - Fails fast (exit `2`) if `Console.IsInputRedirected` is true.
- **`repl` (standalone)**: No DB Session, no automatic background polling, sharing the same command engine as `run -i`. Three startup modes: bare (`ipsModbusClient repl`), pre-connected (`--host <ip> [--port 502] [--unit-id 1] [--tags <csv>]`), or manifest-loaded (`--manifest <path>`). Accepts piped `stdin` via `TextReader` fallback (ignoring blank lines and `#` comments; writes still require `--yes`/`-y`/`--force`; exits `0` or last non-zero exit code).

### 8.2 `IReplLineReader` Seam
- Interactive TTYs: backed by **`PrettyPrompt` (`4.1.1`)** providing cross-platform history, line editing, `Ctrl+C` handling, and command + **Tag Name** tab completion on both `win-x64` and `linux-x64`.
- Redirected `stdin` and unit tests: plain `TextReader`-backed `IReplLineReader`.
- Strictly modal during `watch`: `ReadLineAsync` is never active concurrently with streaming table output.

### 8.3 Command Set, Prompt Format, and Signals
- **Shared commands (`repl` and `run -i`)**:
  - `read <TagName>` or `read <Address> [--target <name>] [--type ...] [--endian ...] [--count ...] [--scale-mult ...] [--scale-offset ...]` (via `High`-priority gate in `run -i`, fail-fast if `Offline`).
  - `write <TagName> <value> [--raw] [--verify] [--verify-delay-ms <ms>] [--verify-retries <N>] [--yes|-y|--force]` (in `run -i`, **strictly mapped Tags only**; in `repl`, also raw `write <Address> <v1> [v2 ...] [--fc ...] [--type ...] [--endian ...] [--and-mask ...] [--or-mask ...] [--force-multiple-writes]`).
  - `watch [filter...] [--on-change] [--interval-ms <ms>]` (in `run -i`, taps background poller and rejects `--interval-ms`; in `repl`, polls on the open Connection, default `1000 ms`; `Enter`/`Ctrl+C` stops).
  - `tags [filter]` (includes latest cached value and `Sample Quality` in `run -i`).
  - `status` (Connections, endpoint, Unit ID, `Connected`/`Offline`, `read_only`, last RTT/error; adds `session_id`, DB state, memory buffer count, and Outage Spool usage in `run -i`).
  - `target [name]` (displays/selects active Target Server; Tag Name lookups always auto-route regardless).
  - `hex [on|off]`, `verbose [on|off]` (toggle when called with no argument).
  - `help [command]`, `exit` / `quit`.
- **`repl`-only commands** (rejected in `run -i` because Session manifest and Connections are immutable): `connect <host> [port] [--unit-id <id>] [--timeout-ms <ms>] [--client-ip <ip>] [--client-port <port>] [--inter-frame-delay-ms <ms>] [--read-only] [--tags <csv>]`, `disconnect`, `load-tags <csv-path>`.
- **Prompt format**: `ips> `, `ips[10.0.1.20:502 uid=1]> ` or `ips[TargetName]> ` (`repl`), `ips[FAT_Substation_Feeder1]> ` (`run -i`), appending `[RO]` when global or active Target Server read-only applies and `[DB:Degraded]` when DB is degraded.
- **Signals & errors**: Syntax/validation/`Offline`/exception/`--verify` errors print to `stderr` and return to the prompt. `Ctrl+C` clears the current input line at the prompt; `exit`, `quit`, or `EOF` (`Ctrl+D`/`Ctrl+Z`) performs graceful shutdown (`5 s` DB/Outage Spool flush in `run -i`).

### 8.4 Operational Safety Guardrails, Confirmation, and `--verify`
- **Universal per-write confirmation**: Require explicit **`[y/N]`** confirmation on `stderr` for **every** write (including single register, single coil, single `HR:<addr>.<bit>`) across CLI `write`, `repl`, and `run -i` unless `--yes` / `-y` / `--force` is passed on that command. **No sticky `confirm off` toggle**. Preview displays target, Unit ID, Tag Name/address, FC, engineering value (when scaled), and raw wire hex. Redirected `stdin` without `--yes`/`-y`/`--force` fails fast with exit code `2`.
- **Pre-flight evaluation order** (all failures abort before `[y/N]`):
  1. Global `--read-only` (exit `2`)
  2. Target Server `read_only: true` / `connect --read-only` (exit `2`)
  3. CSV `Access = RO` or `IR`/`DI` area (exit `2`)
  4. Argument, inverse-scaling/overflow, `WO + --verify`, and `Offline` checks (exit `2`, or `3` for `Offline`)
  5. Interactive `[y/N]` prompt on `stderr` (skipped only by `--yes`/`-y`/`--force`)
  6. Defense-in-depth `ModbusClient` pre-wire read-only guard → `High`-priority gate TX.
- **`--verify` read-back verification**:
  - **Raw encoded wire comparison only** (no tolerance flag): exact 16-bit register words for integers, `FLOAT32`/`FLOAT64`, `HEX16`/`HEX32`; exact boolean state for coils.
  - `HR:<addr>.<bit>`: read `HR:<addr>` via FC `0x03` and verify only the target bit. Raw `--fc 22`: verify `(readBack & ~And_Mask) == (Or_Mask & ~And_Mask)`.
  - Default `--verify-delay-ms 0`, `--verify-retries 0` (atomic inside `High`-priority gate). Non-zero delay releases the gate during sleep so polling is not stalled.
  - Reject `write --verify` on any `Access = WO` Tag at pre-flight (exit `2`).
- **Write Audit Record boundary (`tag_writes`)**:
  - All enabled Target Servers' Tags (including `Access = WO`) are registered in `session_tags`.
  - Aborted pre-flight writes (policy-blocked, validation error, pre-confirmation `Offline`, declined `[y/N]`) log to `stderr`/`.log` only and do **not** insert into `tag_writes`.
  - Once dispatched to the `Connection` gate, every outcome (success, Modbus exception, timeout, transport/protocol error, Connection-went-Offline at gate, or `--verify` mismatch) records a `Write Audit Record` in `tag_writes` whenever the Session DB is active (even on a Target Server with `enable_tag_history: false`), routed through the protected `1,000`-record buffer + Outage Spool.

---

## 9. Batch Script Execution (`batch`)

### 9.1 Input Artifact & Mandatory Session Manifest
- Strict `snake_case` JSONC file (`schema_version == "1.0"`, `ReadCommentHandling = JsonCommentHandling.Skip`, `AllowTrailingCommas = true`, `JsonUnmappedMemberHandling.Disallow`; extension-agnostic at runtime, canonically `.jsonc`) kept separate from `session_manifest.jsonc`.
- **Session Manifest always required**: supplied via `"manifest"` in the Batch Script JSONC (resolved relative to the Batch Script's parent directory) and/or CLI `--manifest <path>` (CLI overrides JSONC; omitting both exits `2`).
- **Invocations**:
  - `ipsModbusClient batch <batch-file> [--manifest <path>] [--yes|-y|--force] [--verify] [--continue-on-error] [--dry-run] [--no-db] [--out <path>] [--out-format <csv|ndjson>] [--out-overwrite] [--poll-out <path>] [--poll-out-format <csv|ndjson>] [--poll-out-overwrite]` (+ global and DB flags).
  - `ipsModbusClient validate --batch <batch-file> [--manifest <path>]`: offline zero-network collect-all validation of the Batch Script, Session Manifest, and enabled CSVs.

### 9.2 Schema & 7 Declarative Step Operations
Strictly declarative (no variables, templating, expressions, conditionals, or loops in v1).
- **Top-level fields**: `schema_version` (`"1.0"`, required), `name` (defaults to filename stem), `description`, `manifest`, `on_error` (`"stop"` default | `"continue"`), `verify_writes` (`false`), `poll_on_start` (`false`), `steps` (non-empty array).
- **Common step fields**: optional `name` (defaults to `step_<1-based-index>`), required `op`, optional `on_error` (`stop` | `continue`, overrides batch default).
- **Target routing**: Mapped Tags auto-route to the owning enabled Target Server. Raw-address steps (`address` or `fc`+`addr`, optional `count`, `data_type` default `uint16`, `endianness` default `ABCD`, `scale_multiplier` default `1.0`, `scale_offset` default `0.0`) require `"target"` (defaulting to the sole enabled Target Server only when exactly one is enabled). Unknown or `enabled: false` Target Server fails pre-flight (exit `2`).
- **Operations**:
  1. **`read`**: Single `"tag"`, `"tags": [...]` (coalesced per Target Server), `"all_tags": true` (optional `"target"`, coalesced, skipping `WO`), or raw address/count.
  2. **`write`**: Mapped `"tag"` + `"value"` (engineering units; `"raw": true` bypasses scaling), or raw address + `"value"` / `"values"` / `"and_mask"`+`"or_mask"`. Optional `"verify"`, `"verify_delay_ms"` (`0`), `"verify_retries"` (`0`), `"force_multiple_writes"`.
  3. **`assert`**: Single target + `"condition"` (`eq`, `ne`, `gt`, `gte`, `lt`, `lte`, `range`), `"expected"` (or inclusive `"min"` & `"max"` for `range`), optional `"tolerance"` (`>= 0`, numeric `eq`/`ne` only: `|actual - expected| <= tolerance`). `NaN` evaluates `false` for `eq`/`gt`/`gte`/`lt`/`lte`/`range` and `true` for `ne` (reporting `actual: "NaN"`).
  4. **`wait_until`**: Same target/condition fields as `assert` + required `"timeout_ms"` (`>= 1`) + optional `"interval_ms"` (`>= 1`; defaults to `250 ms` on-demand, or subscribes to background poller when omitted and Target Server is polling).
  5. **`delay`**: Required `"duration_ms"` (`>= 0`), driven by `TimeProvider`.
  6. **`start_polling`**: Starts manifest coalesced background polling for optional `"target"` / `"targets"` (defaults to all enabled Target Servers, skipping any with zero readable `RO`/`RW` Tags). Safe no-op with `Warning` if already polling.
  7. **`stop_polling`**: Cleanly stops polling for `"target"` / `"targets"` (or all active pollers), awaiting in-flight cycles. Safe no-op if not polling. Any pollers still running at batch completion stop automatically before final summary and DB flush.

### 9.3 Safety Gate, Confirmation, `--dry-run`, Execution & Signals
- **Collect-all upfront policy gate**: Validate the entire Batch Script, manifest, enabled CSVs, and every step against `--read-only`, `read_only`, `RO`/`WO`, `WO + verify`, and inverse-scaling/range bounds before connecting. Any error aborts with exit `2` regardless of `--continue-on-error`.
- **Single upfront confirmation**: If `>= 1` `write` steps exist and `--yes`/`-y`/`--force` is absent, print a summary of all planned writes to `stderr` and prompt once (`Execute N write(s)? [y/N]`). Non-TTY `stdin` without `--yes`/`-y`/`--force` fails fast (exit `2`). Zero-write batches never prompt.
- **`--verify` precedence**: Step `"verify"` overrides batch `"verify_writes"`; CLI `--verify` forces `true` on all writes (rejecting `WO` writes at pre-flight with exit `2`).
- **Offline `--dry-run`**: Full validation + outputs resolved execution plan (`table`/`json`) with zero TCP/DB connections; exits `0` or `2`.
- **Execution & multiplexing**: Steps run sequentially (`1..N`) over persistent reused `Connection`s. Active background polling uses `Normal` gate priority; explicit steps use `High` gate priority. Background poller `Offline` drops do **not** trigger batch `on_error`.
- **`wait_until` errors**: False condition retries until `timeout_ms` (exit `5`). On-demand comms errors / `0x06` / `0x0B` use normal `poll_retries`; retry exhaustion or non-retryable exceptions fail immediately (exit `3` or `4`).
- **`stop` vs `continue`**: Default `stop` marks remaining steps `skipped`. Under `continue`, if step `k` drops a Connection and step `k+1` targets it (not background-polling), reconnect immediately without sleeping `reconnect_delay_ms`.
- **`SIGINT`/`SIGTERM`**: Cancel active step/delay, stop pollers, mark remaining steps `skipped`, emit partial summary, flush DB/Outage Spool (`5 s`), mark `sessions.status = 'failed'`, exit `130`.

### 9.4 Persistence, `--no-db`, Output Isolation & Exit Codes
- **Auto-DB activation**: Connects automatically when the manifest activates DB logging (unless `--no-db` is set), creating a Session (`completed` on exit `0`, `failed` otherwise), registering all enabled Tags (incl. `WO`), and auditing dispatched mapped-Tag writes in `tag_writes`.
- **`tag_samples`**: Background polling follows CSV `HistoryMode`. Explicit mapped-Tag `read` steps, final `assert` reads, and final on-demand `wait_until` reads (when `enable_tag_history: true` and `HistoryMode != None`) write checkpoint samples directly (bypassing `OnChange` deadband/min time). Subscriber-mode `wait_until` relies on the poller's sample (no duplicate rows). Raw-address steps are log-only.
- **Output isolation**: `stdout` and `--out` hold strictly the batch step report & summary; background poll samples go to TimescaleDB and optional **`--poll-out <path>`** (`--poll-out-format`, `--poll-out-overwrite`).
- **Formats**:
  - `table`: progress rows (`Step`, `Name`, `Op`, `Target/Tag`, `Status`, `Duration`, `Detail`) + summary block.
  - `json`: `snake_case` envelope (`schema_version`, `batch_name`, `manifest`, `session_id`, `dry_run`, `started_at`, `ended_at`, `duration_ms`, `on_error`, `succeeded`, `exit_code`, `counts: { total, passed, failed, skipped }`, `steps: [...]`).
  - `ndjson`: flushed step objects (bulk `read` items in `items`) + final `"record_type": "summary"`.
  - `csv` / `--out`: `step_index,step_name,op,target,tag,address,status,duration_ms,value,raw_hex,units,expected,verified,error_category,error` (expanding bulk `read` to one row per Tag).
- **Exit codes**: `5` covers `assert`/`wait_until` mismatch. Under `--continue-on-error`, return the **first non-zero failure's exit code**.

---

## 10. Observability, Logging, and OpenTelemetry Readiness

### 10.1 BCL-Only v1 Hooks & IPS Resource Convention
- Zero `OpenTelemetry.*` NuGet packages in v1: ships `Microsoft.Extensions.Logging` with compile-time `[LoggerMessage]` source generation, `System.Diagnostics.ActivitySource`, `System.Diagnostics.Metrics.Meter`, and `ActivityTraceId`/`ActivitySpanId` log correlation.
- Additive startup seam (`IObservabilityBuilder` / `ConfigureObservability`) keeps future `OpenTelemetry.Exporter.OpenTelemetryProtocol` (`HttpProtobuf`, gated on `OTEL_EXPORTER_OTLP_ENDPOINT` / `--otel-endpoint`) zero-impact on core libraries.
- **IPS resource attributes**: `service.namespace = "ips"`, `service.name = "ipsModbusClient"`, `service.version = <InformationalVersion>`, `service.instance.id = <session_id>` (or process-scoped `UUIDv7` outside `run`/`batch`).
- **Instrumentation scope**: `ActivitySource("IPS.Modbus.Client", version)` and `Meter("IPS.Modbus.Client", version)`.

### 10.2 Correlation Attributes, Spans (7), and Metrics Catalog
- **Structured correlation attributes**: `session_id`, `session_name`, `target_server`, `server_address`, `server_port`, `unit_id`, `function_code`, `transaction_id`, `tag_name`, `modbus_exception_code`, `db_state`.
- **Cardinality guardrail**: `session_id`, `transaction_id`, and `tag_name` attach to **logs and `Activity` spans ONLY**, never `Meter` dimensions. `Meter` tags stay bounded (`target_server`, `unit_id`, `function_code`, `outcome`, `exception_code`, `db_state`, `reason`).
- **Spans (`Activity`)**:
  - `modbus.poll_cycle` (`Internal`) · `modbus.transaction` (`Client`) · `modbus.write` (`Internal`)
  - `db.flush_batch` (`Client`) · `db.replay_segment` (`Client`)
  - `batch.run` (`Internal`) · `batch.step` (`Internal`)
- **Metrics (`Meter`)**:
  - **Modbus client**: `ips.modbus.client.transactions` (`Counter<long>`, `{transaction}`), `ips.modbus.client.transaction.duration` (`Histogram<double>`, `ms`), `ips.modbus.client.retries` (`Counter<long>`), `ips.modbus.client.reconnects` (`Counter<long>`), `ips.modbus.client.poll.overruns` (`Counter<long>`), `ips.modbus.client.connections.online` (`ObservableGauge<int>`).
  - **Shared IPS DB & Outage Spool**: `ips.db.samples.written` (`Counter<long>`), `ips.db.samples.buffered` (`ObservableGauge<long>`), `ips.db.spool.bytes` (`ObservableGauge<long>`), `ips.db.samples.dropped` (`Counter<long>`, `reason = overflow | permanent`), `ips.db.outage.active` (`ObservableGauge<int>`), `ips.db.reconnect.attempts` (`Counter<long>`), `ips.db.replay.active` (`ObservableGauge<int>`), `ips.db.writes.audited` (`Counter<long>`).

### 10.3 Console `stderr` Logging, Levels, Precedence & `EventId` Ranges
- `Microsoft.Extensions.Logging` writes exclusively to `stderr` (`LogToStandardErrorThreshold = LogLevel.Trace`).
- **Default levels**: `Warning` on `read`, `write`, `poll`, `bench`, `validate`, `repl`; `Information` on `run`, `batch`, `db`.
- **Precedence**: `--log-level` / `--verbose` (`Debug`) > `IPS_LOG_LEVEL` > command default. Passing both `--log-level` and `--verbose` fails with exit `2`.
- **Runtime toggle**: `verbose [on|off]` switches between `Debug` and startup level in `repl` and `run -i`; `hex [on|off]` toggles `--hex-dump` independently.
- **Formatting**: `[yyyy-MM-ddTHH:mm:ss.fffZ] [LVL] ...` honoring `--no-color`, `NO_COLOR`, and `Console.IsErrorRedirected`. Routed through the bounded alert `Channel` in `run -i`.
- **`[LoggerMessage]` `EventId` ranges**: `1000–1999` (CLI/Config/Session), `2000–2999` (Modbus Transport/Connection/Polling), `3000–3999` (Writes/Verify/Safety), `4000–4999` (DB/Outage Spool/Replay), `5000–5999` (Logging/Diagnostics).

### 10.4 Rolling File Logging, Formats, Mirroring & Redaction
- **Manifest** (top-level only): `file_logging` (`false`), `file_logging_max_file_size_mb` (`10`, `>= 1`), `file_logging_max_files` (`10`, `>= 1`).
- **CLI / env overrides** (CLI overrides manifest): `--file-logging` / `--no-file-logging`, `--log-dir <path>` / `IPS_LOG_DIR` (default `Path.Combine(AppContext.BaseDirectory, "logs")`), `--log-file <path>` (mutually exclusive with `--log-dir`, exit `2`), `--log-format <text|json>` (default `text`), `--log-max-size-mb <N>`, `--log-max-files <N>`.
- **Default filenames**: `<sanitized_session_name>_<yyyyMMddTHHmmssZ>_<short_session_id>.log` in `run` (or `batch` with DB Session), `ipsModbusClient_<command>_<yyyyMMddTHHmmssZ>.log` otherwise.
- **Formats**: `text` (`<utc_iso8601> [<LVL>] [<Category>] <message> | key=val ...`) or `json` (OTel NDJSON with `timestamp`, `level`, `category`, `event_id`, `message`, `trace_id`, `span_id`, `service`, `attributes`, `exception`).
- **Mirroring & rotation**: Records `Information+` (or `Debug+` with `--verbose`, or explicit `--log-level`) in real time even during `run -i`. Mirrors `--hex-dump` lines when both are active. Zero-dependency rolling `ILoggerProvider` rotates `<base>.log` → `<base>.1.log` … `<base>.<max-1>.log` (default `10 MB × 10 = 100 MB` cap) via a bounded single-consumer `Channel` (`4,096` entries, `DropOldest` with single notice), flushing immediately on `Warning+`, every `1 s` otherwise, and on shutdown. Disk errors warn on `stderr` and disable file logging without stalling polling or DB ingestion.
- **Mandatory redaction**: Never emit DB passwords (`--db-password`, `IPS_DB_PASSWORD`, `PGPASSWORD`, or `Password`/`Passfile`/`SslPassword` in connection strings) or future `OTEL_EXPORTER_OTLP_HEADERS` in `stderr`, `.log` files, `Activity` tags, or logged exceptions. Always sanitize connection strings via `NpgsqlConnectionStringBuilder`.
- **Composite `IModbusDiagnosticsSink`**: Fans out `OnTransactionCompleted` to `Meter`, `Activity`, `Debug` log summary, and `--hex-dump` writer (`stderr` + `.log`), short-circuiting hex formatting when `--hex-dump` is inactive.

---

## 11. Solution Structure, Test Architecture, and Build / Publish Contract

### 11.1 Solution Layout (`IpsModbusClient.sln`) & Acyclic DAG
Root uses classic `IpsModbusClient.sln`. C# namespaces use PascalCase `Ips.Modbus.*`; OTel scope remains `"IPS.Modbus.Client"`.

| Project | Responsibility & Dependencies |
| :--- | :--- |
| `src/Ips.Modbus.Protocol` | Zero-dependency Modbus protocol & transport library (`ModbusPduCodec`, `IModbusTransport`, `ModbusTcpTransport`, `ITcpStreamConnector`, `IModbusClient`, `ModbusClient`, `ModbusExceptionCode`, `ModbusTransactionDiagnostics`, `IModbusDiagnosticsSink`, register/bit wire codecs & endianness). |
| `src/Ips.Modbus.Client.Core` | Domain models, `UuidV7`, custom RFC 4180 Tag Mapping CSV parser/validator, Session Manifest & Batch Script models/validators, linear scaling, coalescing & `0x02` fallback, Connection lifecycle & two-priority gate, poller, `OnChange` filter, `bench` runner, BCL observability + rolling file logger, persistence/spool interfaces (`ITagHistoryWriter`, `ITagHistoryRepository`, `ISampleSpool`, `ISchemaMigrator`). Depends on `Ips.Modbus.Protocol` + `Microsoft.Extensions.Logging.Abstractions`. |
| `src/Ips.Modbus.Client.Persistence` | `Npgsql` 8+ `UNNEST` writer, `dbup-postgresql` embedded SQL migrations (sole schema source), `db init`/`delete-session`/`replay`, `IsTransient`/`SqlState` classifier, NDJSON `ISampleSpool`. Depends on `Ips.Modbus.Client.Core`. |
| `src/Ips.Modbus.Client.Cli` | `AssemblyName = ipsModbusClient`, `OutputType = Exe`. Composition root, `System.CommandLine` (`2.0.x`), `Spectre.Console` tables, `json`/`ndjson`/`csv` writers, `--out`/`--poll-out`, `IReplLineReader` (`PrettyPrompt 4.1.1` / `TextReader`), modal `run -i` & standalone `repl` engine. Depends on `Core`, `Persistence`, `Protocol`. |

### 11.2 Test Double Architecture & Test Projects
- **Framework**: `xUnit` (`xunit`, `xunit.runner.visualstudio`, `Microsoft.NET.Test.Sdk`) + hand-written deterministic fakes (no Moq/NSubstitute) + `Microsoft.Extensions.TimeProvider.Testing` (`FakeTimeProvider`).
- **`tests/Ips.Modbus.TestSupport`**: Shared programmable in-memory duplex `Stream` (`System.IO.Pipelines`) Modbus TCP server harness (fragmented reads, MBAP mismatches, timeouts, `0x02`/`0x06`/`0x0B` exceptions, deterministic `inter_frame_delay_ms`), `InMemorySampleSpool`, `FakeTagHistoryRepository`, `ScriptedReplLineReader`, and `ActivityListener`/`MeterListener` collectors.
- **Four offline unit test projects** (zero external binaries, sockets, or Docker):
  1. `tests/Ips.Modbus.Protocol.Tests`
  2. `tests/Ips.Modbus.Client.Core.Tests`
  3. `tests/Ips.Modbus.Client.Persistence.Tests`
  4. `tests/Ips.Modbus.Client.Cli.Tests` (uses `System.CommandLine` `InvocationConfiguration` + `ScriptedReplLineReader`)
- **Opt-in live integration test project (`tests/Ips.Modbus.Client.IntegrationTests`)**:
  - Custom `[IntegrationFact]` and `[IntegrationTheory]` (paired with `[Trait("Category", "Integration")]`) check `RUN_INTEGRATION_TESTS == "true"` and auto-skip on plain `dotnet test`.
  - Tracked root `integration.runsettings` sets `RUN_INTEGRATION_TESTS=true`.
  - Hierarchical config: (1) process env / `integration.runsettings`, (2) untracked gitignored `.env`, (3) tracked `.env.example`. Reuses `IPS_DB_*` + `KEEP_TEST_DATA` (default `false`; `false` deletes test Sessions via `delete_session(UUID)`).
  - Three suites: (1) TimescaleDB connectivity & DbUp smoke tests; (2) Persistence (`UNNEST` across all 11 `DataType`s), Outage Spool replay, `tag_writes`, `delete_session(UUID)`, and all 5 Grafana queries; (3) Live loopback TCP end-to-end tests via in-process `TcpListener` on `127.0.0.1:0` (pinned `client_port`, `run`, `batch`, `bench`).
- **Minimal local dev/test `docker-compose.yml`**:
  - Two services only: `timescaledb` (`timescale/timescaledb:latest-pg16`, port `5432`, `pg_isready` healthcheck, dev credentials matching `.env.example`) and `pgadmin` (`dpage/pgadmin4`, port `5050`, mounting `docker/pgConfigs/servers.json`).
  - **No duplicate `docker/sql/*.sql` init scripts**; embedded DbUp migrations are the sole schema source.

### 11.3 MSBuild Hygiene, Single-File Publish & Verification Commands
- **`Directory.Build.props`**: `TargetFramework=net8.0`, `LangVersion=12`, `Nullable=enable`, `ImplicitUsings=enable`, `TreatWarningsAsErrors=true`, `AnalysisLevel=latest-recommended`, `EnforceCodeStyleInBuild=true`, `Deterministic=true`, `ContinuousIntegrationBuild=true` (when `CI=true`), `NuGetAudit=true`, `NuGetAuditMode=all`, `NuGetAuditLevel=moderate`, `<VersionPrefix>0.1.0</VersionPrefix>` (overridable via `-p:Version=...`, embedding git SHA in `InformationalVersion`).
- **`Directory.Packages.props`**: Central Package Management (`ManagePackageVersionsCentrally=true`) pinning exact NuGet versions.
- **`.editorconfig`** & **`global.json`** (`"version": "8.0.100"`, `"rollForward": "latestMajor"`).
- **Single-file publish (`win-x64` & `linux-x64`)**: `SelfContained=true`, `PublishSingleFile=true`, `EnableCompressionInSingleFile=true`, `IncludeNativeLibrariesForSelfExtract=true`, **`PublishTrimmed=false`**, **`PublishReadyToRun=false`**.
- **Standard verification commands**:
  1. `dotnet build IpsModbusClient.sln -c Release`
  2. `dotnet test IpsModbusClient.sln -c Release --no-build`
  3. `dotnet publish src/Ips.Modbus.Client.Cli -c Release -r linux-x64 -o publish/linux-x64`
     `dotnet publish src/Ips.Modbus.Client.Cli -c Release -r win-x64 -o publish/win-x64`
     + host-OS smoke check (`--version`, `--help`, `validate --manifest <sample>`).
  4. Opt-in integration tests (after `docker compose up -d` or configuring `.env`):
     `dotnet test IpsModbusClient.sln -c Release --settings integration.runsettings`
     `dotnet test IpsModbusClient.sln -c Release --settings integration.runsettings --filter "Category=Integration"`
  5. Coverage: informational `--collect:"XPlat Code Coverage"` (no rigid global percentage gate).
