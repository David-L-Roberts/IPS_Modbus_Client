# Evaluate .NET 8 Modbus TCP libraries vs custom stack

Type: research
Status: resolved

## Question

Evaluate mature .NET 8 / .NET Standard Modbus TCP libraries (e.g., `NModbus`, `FluentModbus`, `EasyModbusTCP`, `Modbus.Net`, etc.) versus a thin custom Modbus TCP codec/transport on `System.Net.Sockets`. Score each against primary-source evidence on:

- Public function codes (`0x01`–`0x06`, `0x0F`, `0x10`, plus `0x16` Mask Write Register) and full Modbus exception code decoding (`0x01`, `0x02`, `0x03`, `0x04`, `0x0B`, etc.)
- Raw TX/RX ADU byte capture with transaction IDs and per-transaction RTT latency (`--verbose` / `--hex-dump`)
- Binding local `client_ip` and `client_port` on outgoing TCP sockets
- `connect_timeout_ms`, `poll_timeout_ms`, `inter_frame_delay_ms`, and `force_multiple_writes` (`FC0F`/`FC10` even for single coil/register writes)
- Unit testability without external binaries/processes (injectable stream/transport seam)
- `.NET 8.0` compatibility, `TreatWarningsAsErrors=true`, cross-platform (`win-x64`/`linux-x64`), self-contained single-file publish compatibility, active maintenance, and permissive OSS license
- Extensibility seam for future `ModbusRTU` / `ModbusUDP`

Note user preference: prefer an existing library unless a custom stack provides significant advantages; clarify if a library + custom transport/stream decorator gives the best of both worlds.

## Answer

Primary-source evaluation of `NModbus` (`3.0.83`), `FluentModbus` (`5.3.2`), `AMWD.Protocols.Modbus` (`0.6.0`), `EasyModbusTCP` (`5.6.0`), and `Modbus.Net` (`1.4.3`) against a thin custom `.NET 8` Modbus TCP codec/transport (~300–400 LOC on `System.Net.Sockets` + `BinaryPrimitives` + `Stream.ReadExactlyAsync`) is captured in [dotnet-modbus-libraries.md](../research/dotnet-modbus-libraries.md).

Key findings:
- **Best library option**: `NModbus` (`3.0.83`, MIT) paired with a custom `IStreamResource` decorator supports `0x01`–`0x06`, `0x0F`, `0x10`, `0x16` (via custom `IModbusMessage`), raw exception codes (`SlaveException.SlaveExceptionCode`), local endpoint binding, `inter_frame_delay_ms`, and stream-based unit testing. However, `NModbus`'s `IStreamResource` is synchronous (its `*Async` methods take no `CancellationToken` and wrap blocking I/O), `ModbusTransport.Retries` must be zeroed so it doesn't fight `poll_retries`, and MBAP ADU reassembly across 2-step `Read` calls adds friction.
- **Disqualified / weak fits**: `FluentModbus` (`5.3.2`) hides `NetworkStream` and MBAP framing (blocking raw ADU/Transaction ID capture and socket-free `Stream` tests), lacks `0x16` and `ModbusUDP`, and applies `ModbusEndianness` per client rather than per tag. `AMWD.Protocols.Modbus` (`0.6.0`) is pre-1.0 with low adoption and no `ModbusUDP`. `EasyModbusTCP` and `Modbus.Net` fail on target framework/dependencies/maintenance.
- **Custom stack trade-off**: A thin custom codec + `IModbusTransport` (~300–400 LOC) eliminates `NModbus`'s synchronous/non-cancellable ceiling, captures `(TransactionId, TxAdu, RxAdu, Rtt)` directly for `--verbose`/`--hex-dump`/`bench`, supports socket-free `Stream` unit tests, compiles cleanly under `net8.0` + `TreatWarningsAsErrors=true` + single-file publish, and keeps clean `ModbusPduCodec` / `IModbusTransport` seams for future `ModbusUDP`/`ModbusRTU`. Final stack selection (thin custom vs `NModbus` + decorator) goes to [Select Modbus TCP stack and define protocol abstraction seam](06-modbus-stack-and-protocol-architecture.md).
