# Select Modbus TCP stack and define protocol abstraction seam

Type: grilling
Status: open
Blocked by: 01

## Question

Using [Evaluate .NET 8 Modbus TCP libraries vs custom stack](01-research-dotnet-modbus-libraries.md), decide the Modbus TCP stack (existing library vs library + custom transport adapter vs custom stack — likely worth an ADR) and define:

- The internal protocol/transport abstraction seam so unit tests require zero external binaries and future `ModbusRTU` / `ModbusUDP` transports can be added cleanly.
- Wire-level diagnostic capture hooks (TX/RX ADU hex dump, transaction IDs, round-trip latency in ms, and complete Modbus exception decoding).
- Enforcement of `force_multiple_writes`, local `client_ip`/`client_port` binding, and `inter_frame_delay_ms`.
