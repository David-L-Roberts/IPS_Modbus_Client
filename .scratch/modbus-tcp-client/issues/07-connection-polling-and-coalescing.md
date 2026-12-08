# Design Connection lifecycle, coalescing, and multi-server polling

Type: grilling
Status: open
Blocked by: 04, 06

## Question

Building on [Define Tag Mapping CSV schema, addressing, scaling, and validation](04-tag-mapping-csv-and-addressing.md) and [Select Modbus TCP stack and define protocol abstraction seam](06-modbus-stack-and-protocol-architecture.md), specify:

- **Coalescing algorithm**: Grouping by function code, `coalesce_max_gap`, `max_registers_per_read`, `max_coils_per_read`, interaction with per-Tag `PollMultiplier`, and fallback behavior if a coalesced read receives a Modbus Exception (e.g., `0x02 Illegal Data Address` on an unmapped gap register).
- **Connection & retry state machine**: Exact transitions for `connect_timeout_ms`, `poll_period_ms` (fixed-rate vs fixed-delay), `poll_timeout_ms`, `poll_retries`, offline status, `reconnect_delay_ms`, and `client_port` socket reuse (`SO_REUSEADDR` / `TIME_WAIT` handling on Windows & Linux).
- **Multi-server concurrency & write multiplexing**: Per-Target-Server polling loops, sharing a single TCP Connection when multiple Target Servers target the same `server_ip:server_port` with different `server_protocol_address_id` (TCP-to-RTU gateway), and thread-safe prioritization of interactive writes on an active Connection.
- **Session Manifest validation**: Exact rules for `schema_version`, `defaults` inheritance, relative `tag_mapping_csv` resolution, `enabled: false`, `read_only`, and `enable_tag_history`.
