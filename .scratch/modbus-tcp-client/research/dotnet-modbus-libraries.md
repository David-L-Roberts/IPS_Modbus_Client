# .NET 8 Modbus TCP Libraries vs. Custom Stack Evaluation

**Ticket:** `01-research-dotnet-modbus-libraries.md`  
**Target Runtime:** `.NET 8.0` (`net8.0`), cross-platform (`win-x64`, `linux-x64`), `TreatWarningsAsErrors=true`  
**Core Priorities:** Maintainability, Observability, Testability (without external binaries/processes), and Extensibility over raw performance optimizations.

---

## 1. Executive Summary

We evaluated five existing .NET Modbus libraries (**NModbus**, **FluentModbus**, **AMWD.Protocols.Modbus**, **EasyModbusTCP**, **Modbus.Net**) against a **thin custom Modbus TCP codec/transport** built directly on `.NET 8` `System.Net.Sockets` and `System.IO.Stream.ReadExactlyAsync`.

1. **Best Existing-Library Hybrid (`NModbus 3.0.83` + custom `IStreamResource` decorator):** `NModbus` is MIT-licensed, battle-tested (3.1M+ NuGet downloads, actively maintained through v3.0.83 in April 2026), covers `0x01`–`0x06`, `0x0F`, `0x10` (plus `0x16` via `ExecuteCustomMessage`), exposes raw Modbus exception bytes via `SlaveException.SlaveExceptionCode`, accepts caller-bound `TcpClient` instances for local `client_ip`/`client_port`, and already supports `UdpClient` and `NModbus.Serial` for future protocol expansion. A custom `IStreamResource` decorator gives raw TX/RX ADU byte capture, Transaction ID extraction, `Stopwatch` RTT timing, `inter_frame_delay_ms`, and an in-memory `Stream` unit-test seam. **However**, `NModbus`'s `IStreamResource` is synchronous (its `*Async` master methods wrap blocking calls rather than taking `CancellationToken`), and its internal `Retries` must be disabled (`Retries = 0`) so it does not fight the CLI's `poll_retries`/`reconnect_delay_ms` state machine.
2. **Why `FluentModbus` (`5.3.2`) Falls Short of the Hybrid Ideal:** Despite native `CancellationToken` async support and MIT licensing, `FluentModbus` has **no** `IModbusClient` interface, **no** injectable `Stream` seam (`Initialize(TcpClient, ...)` calls `TcpClient.GetStream()` directly, requiring real sockets for framing tests), **no** raw TX/RX ADU or Transaction ID hook, **no** built-in `0x16` (`MaskWriteRegister`), **no** `ModbusUDP`, and applies `ModbusEndianness` globally per client rather than per tag.
3. **Why a Thin Custom Stack Offers Significant Advantages Here:** A complete Modbus TCP MBAP + PDU codec (`0x01`–`0x06`, `0x0F`, `0x10`, `0x16`, plus full exception decoding `0x01`–`0x0B`+) over `System.Net.Sockets` is compact (~300–400 LOC) and eliminates every friction point in `NModbus` and `FluentModbus`—providing true `CancellationToken`-driven `Socket.ConnectAsync` and `Stream.ReadExactlyAsync`, an injectable `Stream`/`IModbusTransport` test seam, structured `(TransactionId, TxAdu, RxAdu, Rtt)` observability for `--verbose`/`--hex-dump`/`bench`, zero third-party dependencies, and clean `<Nullable>enable</Nullable>` + `TreatWarningsAsErrors=true` compliance.
4. **Disqualified / Non-Recommended Libraries:** `EasyModbusTCP` (`5.6.0`, targets `net40`, synchronous-only, no `0x16`, last updated Jan 2021, historical GPLv3-to-MIT licensing baggage), `Modbus.Net` (`1.4.3`, targets `net6.0`, pulls `DotNetty.Handlers`, `Quartz`, `Nito.AsyncEx`, `System.IO.Ports`), and `AMWD.Protocols.Modbus` (`0.6.0`, technically clean `.NET 8.0` / MIT design including `0x16`, but pre-1.0 with low community adoption).

---

## 2. Candidate Evaluation Matrix

| Criterion | **NModbus** (`3.0.83`) + `IStreamResource` | **FluentModbus** (`5.3.2`) | **AMWD.Protocols.Modbus** (`0.6.0`) | **EasyModbusTCP** (`5.6.0`) | **Modbus.Net** (`1.4.3`) | **Custom Codec + `System.Net.Sockets`** |
| :--- | :--- | :--- | :--- | :--- | :--- | :--- |
| **License** | MIT | MIT *(older v2.x was LGPL-3.0)* | MIT | MIT *(2018–2020 headers; older releases GPLv3)* | MIT | First-party (no 3rd-party code) |
| **Latest NuGet / Date** | `3.0.83` (Apr 2026) | `5.3.2` (Mar 2025) | `0.6.0` (Aug 2026) | `5.6.0` (Jan 2021) | `1.4.3` (Jul 2023) | N/A (in-repo) |
| **NuGet Adoption** | ~3.1M+ downloads | ~1.3M+ downloads | Hundreds–few thousand (`0.6.0`) | ~508k+ downloads | Low / niche | N/A |
| **Target Frameworks** | `netstandard1.3`, `net46`, `net6.0` *(repo updated for `net8.0+`)* | `netstandard2.0`, `netstandard2.1` | `netstandard2.0`, `net8.0` | `net40` *(main pkg)* | `net6.0` | `net8.0` native |
| **FC `0x01`–`0x06`, `0x0F`, `0x10`** | Built-in on `IModbusMaster` | Built-in on `ModbusTcpClient` | Built-in on `ModbusClientBase` | Built-in (`int[]` API) | Built-in (platform-wrapped) | Built-in (~20–30 LOC per FC) |
| **FC `0x16` (Mask Write)** | Via `ExecuteCustomMessage` | Subclass `TransceiveFrameAsync` | Built-in (`0x16` supported) | Not built-in | Not standard | Built-in (6-byte PDU) |
| **Exception Codes (`0x01`–`0x0B`+)** | `SlaveException.SlaveExceptionCode` (`byte`) | `ModbusException.ExceptionCode` | `ModbusException` | Basic exception / error text | Framework exceptions | Typed `ModbusExceptionCode` enum + raw `byte` |
| **Raw TX/RX ADU + TxID + RTT** | Via custom `IStreamResource` decorator (must reassemble 2-step RX reads) or `IModbusLogger` string logs | Not exposed (`ILogger` logs lifecycle only; `NetworkStream` internal) | Connection/logging abstractions | `ReceiveDataChanged` / internal buffers | Hidden behind DotNetty | First-class `(TxId, TxAdu, RxAdu, Rtt)` struct |
| **Local `client_ip` / `client_port`** | Yes (`CreateMaster(TcpClient)` or custom `IStreamResource`) | Yes (`Initialize(TcpClient, ...)`) | Via `ModbusTcpConnection` / options | No clean local `IPEndPoint` bind API | Hidden behind DotNetty | Direct `Socket.Bind(localEndPoint)` |
| **Async + `CancellationToken`** | **No** `CancellationToken` on `IModbusMaster` `*Async`; synchronous `IStreamResource` underneath | **Yes** (`CancellationToken` on `*Async`) | **Yes** (`CancellationToken` on `*Async`) | **No** (synchronous-only) | Yes (DotNetty pipeline) | **Yes** (`Socket.ConnectAsync`, `ReadExactlyAsync`) |
| **`force_multiple_writes`** | Yes (`WriteMultipleCoils`/`Registers` len=1) | Yes (`WriteMultipleCoils`/`Registers` len=1) | Yes | Yes | Via config | Yes (explicit flag in client) |
| **Unit Test Seam (No Sockets)** | `IModbusMaster` mock or `IStreamResource` over in-memory `Stream` | **Poor** (concrete `ModbusClient`; `Initialize` requires `TcpClient` / `NetworkStream`) | `IModbusConnection` interface | **Poor** (`ModbusClient` owns `TcpClient`) | Heavy mocking (DotNetty/Quartz) | `IModbusTransport` / `Stream` (`DuplexPipe` / `MemoryStream`) |
| **Single-File / Trimming / Warnings** | Clean core; `netstandard`/`net8` compatible | Pulls `System.IO.Ports` + `MEL.Abstractions` | Pulls `AMWD.Protocols.Modbus.Common` | Legacy `.NET Framework` target | Heavy deps (`DotNetty`, `Quartz`, `Nito.AsyncEx`) | Zero deps, `<Nullable>enable</Nullable>`, AOT-ready |
| **Future `ModbusRTU` / `ModbusUDP`** | Built-in (`CreateMaster(UdpClient)`, `NModbus.Serial`) | RTU only (no core `ModbusUDP`) | TCP + Serial (RTU/ASCII), no UDP | TCP, UDP, RTU | Multi-protocol IoT framework | Clean `IModbusFraming` / `IModbusTransport` seam |

---

## 3. Detailed Findings by Option (Primary-Source Verified)

### 3.1 NModbus (`NModbus/NModbus`)
* **Sources:** [GitHub `NModbus/NModbus`](https://github.com/NModbus/NModbus), [NuGet `NModbus`](https://www.nuget.org/packages/NModbus), [NuGet `NModbus 3.0.83`](https://www.nuget.org/packages/NModbus/3.0.83), [API Docs](https://nmodbus.github.io/NModbus/)
* **License & Maintenance:** MIT License. `NModbus` v3.0.83 was published on April 7, 2026 (following v3.0.81 on October 31, 2023), with >3.1M downloads on `NModbus` and >958k on `NModbus.Serial`. Recent repository project updates target modern .NET TFMs (`net8.0`, `net9.0`, `net10.0`) alongside `netstandard2.0` compatibility.
* **Protocol Coverage & Exceptions:** `IModbusMaster` exposes `ReadCoils` (`0x01`), `ReadInputs` (`0x02`), `ReadHoldingRegisters` (`0x03`), `ReadInputRegisters` (`0x04`), `WriteSingleCoil` (`0x05`), `WriteSingleRegister` (`0x06`), `WriteMultipleCoils` (`0x0F`), and `WriteMultipleRegisters` (`0x10`). Single-element arrays work with `WriteMultipleCoils`/`WriteMultipleRegisters` to satisfy `force_multiple_writes`. Function code `0x16` (Mask Write Register) is not built into `IModbusMaster`, but `IModbusMaster.ExecuteCustomMessage<TResponse>(IModbusMessage request)` allows implementing `0x16` as a custom request/response message pair. Slave exceptions raise `NModbus.SlaveException` wrapping `SlaveExceptionResponse`, exposing raw `byte SlaveExceptionCode` and `byte FunctionCode` (preserving `0x01`–`0x04`, `0x0B`, etc.).
* **Transport, Framing & Raw Capture Mechanics:**
  * `ModbusIpTransport` constructs the 7-byte MBAP header (assigning Transaction ID via `GetNewTransactionId()`, validated on response via `OnValidateResponse`), writes the entire ADU in a single `StreamResource.Write(frame, 0, frame.Length)` call, and logs via `IModbusLogger.LogFrameTx(frame)`.
  * On receive, `ModbusIpTransport.ReadRequestResponse(IStreamResource, IModbusLogger)` executes two loop stages over `IStreamResource.Read(...)`: first 6 bytes of MBAP header (reading PDU+UnitID length from bytes 4–5 via `IPAddress.HostToNetworkOrder`), then `frameLength` bytes, logging via `Logger.LogFrameRx(frame)`.
  * **Logger vs. `IStreamResource` Decorator:** `IModbusLogger` only receives formatted strings (`Log(LoggingLevel, string)` at `LoggingLevel.Trace`) and carries no RTT timing. A custom `IStreamResource` decorator wrapping `Socket`/`NetworkStream` can bind `client_ip`/`client_port`, enforce `connect_timeout_ms` via `Socket.ConnectAsync`, enforce `inter_frame_delay_ms`, capture TX bytes directly on `Write`, reassemble RX bytes across the 6-byte + `frameLength`-byte `Read` calls, and time transactions with `Stopwatch.GetTimestamp()`. Note that `IModbusFactory` exposes `CreateMaster(TcpClient)` and `CreateMaster(UdpClient)` publicly, whereas passing a custom `IStreamResource` to IP transport uses `ModbusIpTransport` / `ModbusIpMaster` directly (check exact constructor visibility on v3.0.83 if choosing this path, or verify `TcpClientAdapter` wrapping).
* **Critical Limitations for `.NET 8` CLI:**
  1. **No `CancellationToken` & Synchronous Transport I/O:** `IStreamResource` exposes synchronous `Read`/`Write` with `ReadTimeout`/`WriteTimeout`. `IModbusMaster` `*Async` methods (`ReadHoldingRegistersAsync`, etc.) do not accept a `CancellationToken` and execute transport logic synchronously underneath (`UnicastMessage<T>` under a lock), meaning stalled reads block until `ReadTimeout` expires rather than cancelling cooperatively on Ctrl+C or `poll_timeout_ms` cancellation tokens.
  2. **Internal Retry State:** `ModbusTransport` has its own `Retries`, `WaitToRetryMilliseconds`, and `RetryOnOldResponseThreshold`. These must be explicitly configured (`Retries = 0`) so they do not conflict with the CLI manifest's `poll_retries`, `reconnect_delay_ms`, and `bench` statistics.

---

### 3.2 FluentModbus (`Apollo3zehn/FluentModbus`)
* **Sources:** [GitHub `Apollo3zehn/FluentModbus`](https://github.com/Apollo3zehn/FluentModbus), [NuGet `FluentModbus`](https://www.nuget.org/packages/FluentModbus), [API Docs](https://apollo3zehn.github.io/FluentModbus/)
* **License & Maintenance:** MIT License (note: older versions prior to v3 used LGPL-3.0, so pin >= 5.x). Version `5.3.2` was released March 28, 2025, with ~1.3M+ downloads. Targets `netstandard2.0` and `netstandard2.1` (compatible with `net8.0`), depending on `Microsoft.Extensions.Logging.Abstractions`, `System.IO.Ports`, and `System.Runtime.CompilerServices.Unsafe`.
* **Protocol Coverage & Exceptions:** `ModbusTcpClient` implements `0x01`, `0x02`, `0x03`, `0x04`, `0x05`, `0x06`, `0x0F`, `0x10`, and `0x17` (`ReadWriteMultipleRegisters`) with both synchronous and `CancellationToken`-accepting `*Async` methods. `0x16` (Mask Write Register) is not built in, though `ModbusTcpClient` declares `protected override Task<Memory<byte>> TransceiveFrameAsync(byte unitIdentifier, ModbusFunctionCode functionCode, Action<ExtendedBinaryWriter> extendFrame, CancellationToken cancellationToken = default)` so a subclass can issue `(ModbusFunctionCode)0x16`. Server exception responses throw `ModbusException` with `ModbusExceptionCode ExceptionCode` (`byte`-backed enum).
* **Local Binding & Timeouts:** `ModbusTcpClient.ConnectTimeout` defaults to `1000 ms` and `ReadTimeout` defaults to `Timeout.Infinite`. `ModbusTcpClient.Initialize(TcpClient tcpClient, ModbusEndianness endianness)` accepts a caller-constructed, already-connected `TcpClient`, enabling custom `Socket.Bind(localEndPoint)` and `Socket.ConnectAsync` timeouts.
* **Critical Limitations for This Project:**
  1. **No Raw TX/RX ADU Capture or RTT Hook:** MBAP header assembly, Transaction ID generation, and `NetworkStream` I/O happen inside `ModbusTcpClient.TransceiveFrameAsync`, which only returns the stripped PDU payload (`Memory<byte>`). `ILogger` logs lifecycle/connection messages rather than per-frame TX/RX hex dumps.
  2. **Poor Unit Testability Without Sockets:** `FluentModbus` provides no `IModbusClient` interface (only the abstract `ModbusClient` base class) and no injectable `Stream` seam—`Initialize(TcpClient, ...)` calls `tcpClient.GetStream()` (`NetworkStream`). Unit testing framing without opening real loopback TCP sockets is not possible without wrapping `ModbusTcpClient` and leaving FluentModbus's own framing untested.
  3. **Global Client Endianness & No UDP:** `ModbusEndianness` is configured at `Connect`/`Initialize` time on the client, whereas this project decodes 4-way endianness (`ABCD`, `CDAB`, `BADC`, `DCBA`) per tag in CSV mappings (requiring raw byte/big-endian `ushort` access). Core `FluentModbus` supports TCP and RTU only, with no `ModbusUDP`.

---

### 3.3 AMWD.Protocols.Modbus (`AM-WD/AMWD.Protocols.Modbus`)
* **Sources:** [GitHub `AM-WD/AMWD.Protocols.Modbus`](https://github.com/AM-WD/AMWD.Protocols.Modbus), [NuGet `AMWD.Protocols.Modbus.Tcp`](https://www.nuget.org/packages/AMWD.Protocols.Modbus.Tcp/), [NuGet `AMWD.Protocols.Modbus.Common`](https://www.nuget.org/packages/AMWD.Protocols.Modbus.Common/)
* **License & Maintenance:** MIT License. Version `0.6.0` (August 2026) targets `netstandard2.0` and `net8.0` directly. Modularized into `Common`, `Tcp`, and `Serial` packages with `IModbusConnection` / `ModbusClientBase` / `ModbusTcpClient`, async `CancellationToken` support, and FC `0x16` (`MaskWriteRegister`) support.
* **Limitations:** Still **pre-1.0 (`0.6.0`)** with very small NuGet adoption (hundreds to a few thousand downloads on the modular `AMWD.Protocols.Modbus.*` packages) compared to `NModbus` and `FluentModbus`, and lacks built-in `ModbusUDP`. Worth watching, but higher risk for a production industrial commissioning CLI than either `NModbus` or a small in-house codec.

---

### 3.4 EasyModbusTCP (`rossmann-engineering/EasyModbusTCP.NET`)
* **Sources:** [GitHub `rossmann-engineering/EasyModbusTCP.NET`](https://github.com/rossmann-engineering/EasyModbusTCP.NET), [NuGet `EasyModbusTCP`](https://www.nuget.org/packages/EasyModbusTCP)
* **License & Maintenance:** NuGet `EasyModbusTCP` (`5.6.0`, released January 4, 2021; ~508k downloads) and 2018–2020 `ModbusClient.cs` source headers specify MIT License, though older repository documentation/releases carried GPLv3.
* **Disqualifying Limitations:** The official `EasyModbusTCP` package targets `.NET Framework 4.0` (`net40`), provides **synchronous-only** methods on `ModbusClient` (no `async`/`await` or `CancellationToken`), lacks FC `0x16`, represents 16-bit registers as `int[]`, couples `ModbusClient` directly to `TcpClient`/`NetworkStream` (not unit-testable without sockets), and has been unmaintained since early 2021.

---

### 3.5 Modbus.Net (`parallelbgls/Modbus.Net`)
* **Sources:** [GitHub `parallelbgls/Modbus.Net`](https://github.com/parallelbgls/Modbus.Net), [NuGet `Modbus.Net`](https://www.nuget.org/packages/Modbus.Net)
* **License & Maintenance:** MIT License. Latest NuGet `1.4.3` (July 2023), targeting `net6.0`.
* **Disqualifying Limitations:** Designed as an entire IoT/PLC runtime platform rather than a focused Modbus client library. `Modbus.Net` `1.4.3` pulls heavy transitive dependencies including `DotNetty.Handlers`, `Quartz`, `Nito.AsyncEx`, `Microsoft.Extensions.Configuration`, and `System.IO.Ports`. This introduces substantial dependency surface, trimming/single-file complexity, and architectural coupling with no upside for a lean `.NET 8` CLI.

---

### 3.6 Thin Custom Modbus TCP Codec + `System.Net.Sockets` Transport
* **Sources:** [MODBUS Application Protocol Specification V1.1b3](https://www.modbus.org/docs/Modbus_Application_Protocol_V1_1b3.pdf), [`Socket.ConnectAsync` (.NET 8)](https://learn.microsoft.com/en-us/dotnet/api/system.net.sockets.socket.connectasync), [`Stream.ReadExactlyAsync` (.NET 8)](https://learn.microsoft.com/en-us/dotnet/api/system.io.stream.readexactlyasync)
* **Scope & Complexity:**
  * **Wire Framing:** Modbus TCP ADU is at most 260 bytes: a 7-byte MBAP header (`TransactionId` `uint16` BE, `ProtocolId` `0x0000`, `Length` `uint16` BE, `UnitId` `byte`) + PDU (`FunctionCode` `byte` + data).
  * **Codec Surface:** All 9 required function codes (`0x01`–`0x06`, `0x0F`, `0x10`, `0x16`) + exception PDU (`fc | 0x80`, `exceptionCode`) serialize/deserialize cleanly with `System.Buffers.Binary.BinaryPrimitives` in ~250–400 LOC.
  * **Transport Surface:** `Socket` (`Socket.Bind(localEndPoint)` + `Socket.ConnectAsync(remoteEndPoint, ct)`) -> `NetworkStream` -> `WriteAsync` + `Stream.ReadExactlyAsync(header[..7], ct)` + `Stream.ReadExactlyAsync(pdu[..len], ct)`.
* **Advantages:**
  1. **True End-to-End Async & Cancellation:** Cooperative `CancellationToken` support on connect, write, and read (`connect_timeout_ms`, `poll_timeout_ms`, Ctrl+C).
  2. **Zero-Socket Unit Testability:** Abstract `IModbusTransport` / `Stream` allows deterministic tests with an in-memory duplex `Stream` for fragmented TCP reads, MBAP Transaction ID mismatches, timeouts, every function code (`0x01`–`0x16`), and every exception code (`0x01`–`0x0B`).
  3. **Exact Wire Observability:** Every transaction returns or emits `(ushort TransactionId, ReadOnlyMemory<byte> TxAdu, ReadOnlyMemory<byte> RxAdu, TimeSpan Rtt)` measured with `Stopwatch.GetTimestamp()`, directly powering `--verbose`, `--hex-dump`, and `bench` p95/p99 latency stats.
  4. **Zero-Warning `.NET 8` & Single-File Hygiene:** Zero external protocol dependencies, `<Nullable>enable</Nullable>`, `TreatWarningsAsErrors=true`, NativeAOT/single-file friendly, identical on `win-x64` and `linux-x64`.
  5. **Clean Protocol Extensibility:** Separating `ModbusPduCodec` (pure byte encoding/decoding) from `IModbusFraming` / `IModbusTransport` makes future `ModbusUDP` (same MBAP+PDU over `UdpClient`/`Socket` datagrams) and `ModbusRTU` (slave ID + PDU + CRC-16 over `SerialPort`) straightforward.
* **Trade-Off:** The team owns ~300–400 LOC of protocol codec/transport code and its unit test suite rather than delegating Modbus framing to `NModbus`. However, because Modbus TCP framing is small, fixed by spec (`V1.1b3`), and already requires unit tests at the boundary anyway, maintenance cost is low.

---

## 4. Library + Custom Transport Decorator vs. Custom Stack

The ticket asks whether **an existing library + custom transport/stream decorator** gives the best of both worlds over a custom stack, given the baseline preference for an existing library unless a custom stack provides significant advantages:

1. **With `FluentModbus`:** **No.** `FluentModbus` does not expose an injectable `Stream`, raw ADU buffers, or Transaction IDs. Decorating `TcpClient` outside `ModbusTcpClient` cannot inspect or reframe MBAP transactions cleanly without bypassing or forking `FluentModbus`.
2. **With `NModbus` + custom `IStreamResource`:** **Partially, but with real leaks.** `NModbus` is the *only* mature library where an `IStreamResource` decorator can sit underneath the protocol codec to handle `client_ip`/`client_port` binding, `connect_timeout_ms`, `inter_frame_delay_ms`, raw TX/RX byte capture, and `Stopwatch` RTT, while also giving an in-memory `Stream` test seam. **However**, `NModbus` still forces synchronous `IStreamResource` I/O (no `CancellationToken` on `IModbusMaster` `*Async`), splits RX reads into two `Read` calls (requiring MBAP length reassembly in the decorator), requires disabling internal `Retries`, and still requires writing custom `IModbusMessage` classes for `0x16` (Mask Write Register).
3. **Verdict:** Because `userPrompt.md` places **Maintainability, Observability, Testability, and Extensibility** strictly above all else—and requires `0x16`, full exception decoding, `--verbose`/`--hex-dump` with Transaction ID + RTT, `bench` latency percentiles, `client_ip`/`client_port` binding, `connect_timeout_ms`/`poll_timeout_ms`/`inter_frame_delay_ms`, and socket-free unit tests—a **thin custom Modbus TCP codec/transport on `System.Net.Sockets` (~300–400 LOC)** provides significant, concrete advantages over any existing library hybrid. If the team still strongly prefers an existing library to avoid owning standard FC `0x01`–`0x10` framing, **`NModbus 3.0.83` + a custom `IStreamResource` decorator** (with `Retries = 0` and a custom `IModbusMessage` for `0x16`) is the only viable library-based alternative.
