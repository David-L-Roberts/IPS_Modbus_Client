# Thin custom .NET 8 Modbus TCP codec and transport

Status: accepted

`ipsModbusClient` prioritizes maintainability, wire-level observability (`--verbose`/`--hex-dump` TX/RX ADU capture, Transaction IDs, per-transaction RTT, and `bench` latency percentiles), socket-free unit testability, and clean extensibility to future `ModbusUDP` and `ModbusRTU` transports, while requiring FC `0x16` (Mask Write Register), full Modbus exception decoding, local `client_ip`/`client_port` binding, and cooperative `CancellationToken` cancellation. Rather than wrapping a third-party Modbus library, we build a thin custom `.NET 8` Modbus TCP stack (~300–400 LOC on `System.Net.Sockets`, `BinaryPrimitives`, `Stream.ReadExactlyAsync`, and `.NET 8` `TimeProvider`) structured into three layers: stateless `ModbusPduCodec`, framing/wire `IModbusTransport` (with injectable `ITcpStreamConnector`), and typed `IModbusClient`. This eliminates synchronous/non-cancellable I/O ceilings, avoids fighting library-internal retry state or two-step MBAP RX reassembly, carries zero third-party protocol dependencies under `TreatWarningsAsErrors=true` and single-file publishing, and keeps the PDU layer 100% reusable across future transports.

## Considered Options

- **`NModbus 3.0.83` (MIT) + custom `IStreamResource` decorator**: Mature library covering FC `0x01`–`0x10`, but `IStreamResource` is synchronous (its `*Async` methods accept no `CancellationToken` and block until `ReadTimeout`), requires disabling internal `Retries = 0`, splits RX framing across two `Read` calls (requiring MBAP reassembly inside the decorator), and still requires custom `IModbusMessage` classes for FC `0x16`.
- **`FluentModbus 5.3.2` (MIT)**: Offers native `CancellationToken` async, but hides `NetworkStream` and MBAP framing (preventing raw TX/RX ADU and Transaction ID capture as well as socket-free `Stream` unit tests), lacks built-in FC `0x16` and `ModbusUDP`, and binds `ModbusEndianness` per client rather than per Tag.
- **`AMWD.Protocols.Modbus 0.6.0` / `EasyModbusTCP` / `Modbus.Net`**: Disqualified by pre-1.0 low adoption and missing UDP (`AMWD`), legacy `net40`/synchronous-only unmaintained status (`EasyModbusTCP`), or heavy transitive framework dependencies like DotNetty/Quartz (`Modbus.Net`).

## Consequences

- The project owns and unit-tests ~300–400 LOC of spec-fixed Modbus V1.1b3 PDU encoding/decoding and MBAP TCP framing directly against in-memory duplex `Stream` and `FakeTimeProvider` doubles with zero real sockets or external binaries.
- Every wire transaction natively returns `(TransactionId, UnitId, FunctionCode, TxAdu, RxAdu, Rtt)` even on timeouts, partial reads, or Modbus exceptions, feeding `--verbose`, `--hex-dump`, `bench`, and future OpenTelemetry hooks from a single source of truth.
- Adding `ModbusUDP` or `ModbusRTU` later requires only implementing a new `IModbusTransport` (MBAP datagrams or `UnitId + PDU + CRC-16` serial framing) without duplicating `ModbusPduCodec` or `IModbusClient`.
