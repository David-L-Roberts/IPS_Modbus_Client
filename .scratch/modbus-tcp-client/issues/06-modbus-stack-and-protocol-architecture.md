# Select Modbus TCP stack and define protocol abstraction seam

Type: grilling
Status: resolved
Blocked by: 01

## Question

Using [Evaluate .NET 8 Modbus TCP libraries vs custom stack](01-research-dotnet-modbus-libraries.md), decide the Modbus TCP stack (existing library vs library + custom transport adapter vs custom stack — likely worth an ADR) and define:

- The internal protocol/transport abstraction seam so unit tests require zero external binaries and future `ModbusRTU` / `ModbusUDP` transports can be added cleanly.
- Wire-level diagnostic capture hooks (TX/RX ADU hex dump, transaction IDs, round-trip latency in ms, and complete Modbus exception decoding).
- Enforcement of `force_multiple_writes`, local `client_ip`/`client_port` binding, and `inter_frame_delay_ms`.

## Answer

Resolved through grilling rounds 1–2 and recorded in [ADR 0002](../../../docs/adr/0002-custom-dotnet-modbus-tcp-stack.md) (no `GLOSSARY.md` changes required).

### 1. Stack Selection
- Adopt a **thin custom `.NET 8` Modbus TCP codec + `System.Net.Sockets` transport** (~300–400 LOC) built on `BinaryPrimitives`, `Socket.ConnectAsync`, `Stream.ReadExactlyAsync`, and `.NET 8` `TimeProvider`, rather than `NModbus 3.0.83` + `IStreamResource`.
- Rationale and considered options are captured in [ADR 0002](../../../docs/adr/0002-custom-dotnet-modbus-tcp-stack.md).

### 2. Three-Layer Protocol & Test Abstraction Seam
- **`ModbusPduCodec` (pure, stateless)**:
  - Encodes and decodes protocol-independent Modbus PDUs for all 9 supported function codes (`0x01`–`0x06`, `0x0F`, `0x10`, `0x16`) and exception PDUs (`fc | 0x80`).
  - Enforces Modbus V1.1b3 protocol bounds (read coils `1..2000`, read registers `1..125`, write multiple coils `1..1968`, write multiple registers `1..123`, FC `0x05` `0xFF00`/`0x0000`) and strict response byte-count and write-echo validation.
  - Shared unchanged across `ModbusTCP` and future `ModbusUDP` / `ModbusRTU` transports.
- **`IModbusTransport` (framing + wire I/O seam)**:
  - Accepts `(byte unitId, ReadOnlyMemory<byte> requestPdu, TimeSpan timeout, CancellationToken ct)` and returns a typed transport outcome with response PDU and `ModbusTransactionDiagnostics`.
  - Owns wire framing (`MBAP` header for TCP/UDP; future `UnitId + PDU + CRC-16` for RTU), Transaction ID generation/validation, per-`Connection` request serialization (`SemaphoreSlim(1, 1)` — at most 1 transaction in flight at a time per `Connection`), `inter_frame_delay_ms` quiet-period enforcement, `TimeProvider` RTT timing, and `IModbusDiagnosticsSink` emission.
  - `ModbusTcpTransport` accepts an injectable `ITcpStreamConnector` (returning a real `NetworkStream` in production and an in-memory duplex `Stream` in unit tests) plus `.NET 8` `TimeProvider`, enabling deterministic unit tests for fragmented reads, MBAP mismatches, timeouts, and `inter_frame_delay_ms` with zero external binaries, zero real sockets, and zero wall-clock sleeps.
- **`IModbusClient` (typed application seam)**:
  - Exposes typed async operations (`ReadCoilsAsync`, `ReadDiscreteInputsAsync`, `ReadHoldingRegistersAsync`, `ReadInputRegistersAsync`, `WriteSingleCoilAsync`, `WriteSingleRegisterAsync`, `WriteMultipleCoilsAsync`, `WriteMultipleRegistersAsync`, `MaskWriteRegisterAsync`, plus policy-aware single-coil/single-register write methods).
  - Provides a clean mock/fake boundary for CLI, poller, REPL, batch, and bench unit tests.

### 3. MBAP Framing Validation & Stream Desynchronization Policy
- **Transaction IDs**: Monotonically incremented per `Connection` across `1..65535`, wrapping `0xFFFF → 1` (never emitting `0`).
- **Strict response validation**: Require `ProtocolId == 0x0000`, `Length` in `2..254` (bounding total ADU to `<= 260` bytes), matching `TransactionId`, matching `UnitId`, matching `FunctionCode` (or `FC | 0x80`), and valid response PDU byte counts / echo fields.
- **Socket faulting on timeout or desync**: Because TCP is an unframed byte stream, whenever any transaction terminates with `Timeout` or `ProtocolError` (e.g., mismatched `TransactionId`, corrupt MBAP header, invalid length/echo), immediately fault and close the TCP socket rather than attempting to drain stale frames, ensuring subsequent retries/reconnects start on a clean frame boundary.

### 4. Wire-Level Diagnostics & Modbus Exception Decoding
- **Typed discriminated outcome**: Every Modbus transaction returns a typed outcome (`Success`, `ModbusException`, `Timeout`, `TransportError`, `ProtocolError`) rather than using C# exceptions for normal protocol failures, carrying a structured `ModbusTransactionDiagnostics` value object (`TransactionId`, `UnitId`, `FunctionCode`, `TxAdu`, `RxAdu`, `Rtt`).
- **RTT measurement & partial RX capture**: Measure `Rtt` with `TimeProvider.GetTimestamp()` / `TimeProvider.GetElapsedTime(...)` starting immediately before writing `TxAdu` (excluding lock contention and `inter_frame_delay_ms`) and ending immediately after `RxAdu` completes or fails. Retain any partial `RxAdu` bytes read prior to EOF, timeout, or framing failure (empty if no bytes arrived).
- **Diagnostics observer hook**: Invoke an optional `IModbusDiagnosticsSink.OnTransactionCompleted(ModbusTransactionDiagnostics)` on every completed transaction (success or failure), defaulting to a no-op when `--verbose`/`--hex-dump` and telemetry listeners are inactive.
- **Exception decoding**: Define a `byte`-backed `ModbusExceptionCode` enum covering all standard Modbus V1.1b3 codes (`0x01` Illegal Function, `0x02` Illegal Data Address, `0x03` Illegal Data Value, `0x04` Server Device Failure, `0x05` Acknowledge, `0x06` Server Device Busy, `0x08` Memory Parity Error, `0x0A` Gateway Path Unavailable, `0x0B` Gateway Target Device Failed to Respond) while preserving unknown/vendor raw exception bytes cleanly without failing enum conversion.

### 5. Write Policy, Safety Guardrails, Timing & Local Binding
- **`force_multiple_writes`**: Enforced in `IModbusClient`'s write policy for all logical/Tag/auto-FC writes (`force_multiple_writes = true` forces FC `0x0F` for single-coil writes and FC `0x10` for single-register writes; FC `0x16` register-bit writes remain untouched). Explicit low-level CLI diagnostic overrides (`--fc 5` or `--fc 6`) are honored when specifically requested by the engineer.
- **Defense-in-depth read-only enforcement**: Enforce read-only mode both early at the CLI/Tag validation layer (for friendly pre-flight errors before connecting) and as an unbypassable pre-wire guard inside `ModbusClient` blocking all write function codes (`0x05`, `0x06`, `0x0F`, `0x10`, `0x16`) with a dedicated local policy error before any bytes reach `IModbusTransport`.
- **`inter_frame_delay_ms`**: Enforced inside `IModbusTransport` as a minimum quiet interval measured via monotonic `TimeProvider` timestamps from completion of the previous transaction (RX completed or attempt timed out) to start of the next TX across **every** transaction on the same open `Connection` (coalesced chunks, retries, interactive writes, `--verify` read-backs), resetting on a fresh TCP reconnect.
- **Local `client_ip`/`client_port` binding & TCP socket hygiene**:
  - Support all four combinations of optional `client_ip` and `client_port` (`client_ip:0`, `IPAddress.Any`/`IPv6Any`:`client_port`, `client_ip:client_port`, or OS default).
  - Set `Socket.NoDelay = true` (disabling Nagle's algorithm) and enforce `connect_timeout_ms` via a `TimeProvider`-backed linked `CancellationTokenSource` around `Socket.ConnectAsync`.
  - Resolve `server_ip` IPv4/IPv6 literals and DNS hostnames: when `client_ip` is set, filter resolved addresses to matching `AddressFamily` (failing fast with a clear configuration error if none match); when `client_ip` is unset, prefer IPv4 addresses first and try resolved addresses sequentially within the shared `connect_timeout_ms` budget.
  - Fixed `client_port` socket reuse (`SO_REUSEADDR` / `TIME_WAIT`) across reconnects is deferred to [Design Connection lifecycle, coalescing, and multi-server polling](07-connection-polling-and-coalescing.md).
