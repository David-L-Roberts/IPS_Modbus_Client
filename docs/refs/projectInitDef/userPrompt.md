# Introduction
I want to build a modbus TCP client CLI application, built in C# (targeting dotnet 8).
The CLI application will implement a modbus TCP client, accepting a tag mapping csv that maps registers to tags.
Tags can be configured for storage, where tag values will be streamed into a TimescaleDB for timeseries data storage.

Help me define the specification for this project.

Here are my currently identified requirements:
- Deployment
  - Target .NET 8.0 in C#
  - Cross platform deployment - running identically on Windows (`win-x64`) and Linux (`linux-x64`).
- Data Store
  - TimescaleDB storage
  - client sessions should be associated with a session name, and tag history generated in that session is linked to that session ID
    - When tag history is visualised, graphing tool should be able to easily query just the values for a session, or values that span across multiple / all sessions
- Trending
  - Tag History will be visualised via Grafana
  - Do not need to build any visualisation components into the modbus tool
  - Only concern is to store tag history data into database in a way that makes it easy to query and display data in grafana dashboards (timeseries charts, table views, etc)
- Connection and session management
  - Server addressing should support IPv4 addreses, hostnames, and configurable TCP ports (defaulting to `502`)
  - Support single-shot connections (connect, execute, disconnect) for quick CLI queries, as well as persistent connections for polling loops or interactive sessions.

The following specifies a more detailed requirement breakdown.


# Architectural & Coding Rules

1. **Priority Order:** Maintainability, Observability, Testability, and Extensibility take strict precedence over perfomance optimizations - unless otherwise agreed.
2. **Unit Testability Without External Binaries / Applications**
3. **Cross-Platform Target:**
   - Target **.NET 8.0 (`net8.0`)** in C#. Code must compile with zero warnings (`TreatWarningsAsErrors=true`) and run identically on Windows (`win-x64`) and Linux (`linux-x64`).
4. **Strong Domain Typing (Enums & Value Objects over Free-Form Primitives):**
   - Model finite sets of values using C# `enum` types or strongly typed value objects rather than free-form `string` or unconstrained primitive fields


# Core Modbus Function Codes

the utility should support the standard public function codes for reading and writing bits and 16-bit registers:

| Code | Function Name | Operation |
| --- | --- | --- |
| **0x01** | Read Coils | Read single or multiple discrete outputs (R/W bits) |
| **0x02** | Read Discrete Inputs | Read single or multiple discrete inputs (Read-only bits) |
| **0x03** | Read Holding Registers | Read single or multiple 16-bit configuration/data registers |
| **0x04** | Read Input Registers | Read single or multiple 16-bit measurement registers |
| **0x05** | Write Single Coil | Force a single coil ON (`0xFF00`) or OFF (`0x0000`) |
| **0x06** | Write Single Register | Write a value to one 16-bit holding register |
| **0x0F** | Write Multiple Coils | Write a sequence of bits across consecutive coils |
| **0x10** | Write Multiple Registers | Write a block of 16-bit registers in a single transaction |


# Execution Modes & Automation

The CLI utility is to serve two distinct workflows: ad-hoc troubleshooting and automated CI/system testing.

* **One-Shot Command Mode:** Execute a single read or write via CLI arguments and exit immediately (e.g., `mbclient read --host 192.168.1.10 --fc 3 --addr 100 --count 4 --type float32`).
  * No `manifest.json` required
* **Continuous Polling Mode:** Repeatedly read a register block at a fixed interval with live console updates or change-only filtering (`--on-change`) to catch transient state flips.
* **Interactive REPL Mode:** An interactive shell (`connect`, `read`, `write`, `watch`) that keeps the TCP socket open so engineers don't have to re-type connection flags during commissioning.
* **Batch / Script Execution:** Ability to load a JSON manifest configuration file to read or initialize an entire device profile in one command.

## Interactive Writes
TODO: Feature needs to be discussed and designed.


# Session Manifest JSON (`session_manifest.json`)

The manifest configures the session name, timeout thresholds, and one or more target servers.

Paths in the manifest (`tag_mapping_csv`) can be absolute or relative to the manifest file's directory.

```json
{
  "schema_version": "1.0",
  "session_name": "FAT_Substation_Feeder1",
  "defaults": {
    "client_ip": "10.0.1.5",
    "connect_timeout_ms": 3000,
    "reconnect_delay_ms": 5000,
    "inter_frame_delay_ms": 0,
    "coalesce_max_gap": 4,
    "max_registers_per_read": 125,
    "max_coils_per_read": 2000,
    "force_multiple_writes": false,
    "enable_tag_history": true
  },
  "target_servers": [
    {
      "enabled": true,
      "name": "RTAC_Client_to_Relay_Server",
      "protocol": "ModbusTCP",
      "read_only": false,
      "server_ip": "10.0.1.20",
      "server_port": 502,
      "server_protocol_address_id": 1,
      "poll_period_ms": 500,
      "poll_timeout_ms": 2000,
      "poll_retries": 1, 
      "tag_prefix": "Feeder1_",
      "tag_mapping_csv": "relay_modbus_tags.csv"
    },
    {
      "enabled": false,
      "name": "SCADA_Master_to_RTAC_Outstation",
      "protocol": "ModbusTCP",
      "read_only": true,
      "client_port": 21002,
      "server_ip": "10.0.1.10",
      "server_port": 802,
      "server_protocol_address_id": 100,
      "poll_period_ms": 2000,
      "poll_timeout_ms": 2500,
      "poll_retries": 3, 
      "tag_mapping_csv": "rtac_modbus_tags.csv"
    }
  ]
}

```


## Manifest Fields

- **`schema_version`**: Protects future CLI versions when new fields are added.
- **`session_name`**: Name identifying this communication session in database for queries and reports.
- **`file_logging`** [Optional, default=false]: Enables writing terminal logs to `.log` file
- **`defaults`**: Allow for the specification of default configurations that individual `target_servers` can inherit, and override only what differs. Supports the following:
  - `client_ip`, `client_port`, `poll_period_ms`, `poll_timeout_ms`, `poll_retries`, `connect_timeout_ms`, `reconnect_delay_ms`, `inter_frame_delay_ms`, `coalesce_max_gap`, `max_registers_per_read`, `max_coils_per_read`, `read_only`, `force_multiple_writes`, `enable_tag_history`
- **`target_servers`**: List of communication targets:
  - **`enabled`** [Optional, default=True]: Allows temporarily bypassing an offline or uncommissioned IED without deleting its configuration block from the manifest.
  - **`name`**: Descriptive channel name.
  - **`protocol`**: `"ModbusTCP"` (future support for `"ModbusUDP"` or `"ModbusRTU"`).
  - **`client_ip`** [Optional]: IP address of the local device used to poll the server.
  - **`client_port`** [Optional]: IP port of the local device used to poll the server.
  - **`server_ip`**: IP address of the modbus server being polled.
  - **`server_port`** [default=502]: IP port of the modbus server being polled.
  - **`server_protocol_address_id`**: Server address ID (e.g., Modbus Unit ID `1`).
  - **`poll_period_ms`** [default=1000]: Target time interval between consecutive polls (in milliseconds).
  - **`poll_timeout_ms`** [default=500]: Time allowed for attached server to respond to a message (in milliseconds).
  - **`poll_retries`** [default=3]: The number of message retries before the connected server is considered offline.
  - **`connect_timeout_ms`** [default=3000]: timeout for establishing TCP session (in milliseonds) 
  - **`reconnect_delay_ms`** [default=5000]: cooldown period before attempting to re-establish a dropped socket once the `poll_retries` is exhuasted (in milliseconds).
  - **`inter_frame_delay_ms`** [default=0]: mandatory quite period between consecutive polls on the same connection (in milliseconds). 
  - **`coalesce_max_gap`** [default=10]: lets the client merge nearby tags (such as HR:1 and HR:5) into a single PDU read and discard the unused gap registers in memory
  - **`max_registers_per_read`** [default=125]: maximum number of register to be requested in a single read.
  - **`max_coils_per_read`** [default=2000]: maximum number of coils to be requested in a single read.
  - **`force_multiple_writes`** : Forces `FC0F` / `FC10` even when writing a single coil or register
  - **`enable_tag_history`**: used to enable / disable storing tag history in database.
    - overwrites the history mode settings in the `tag_mapping_csv` file.
  - **`tag_prefix`** [Optional]: Prefix tag names inside `tag_mapping_csv` with this string.
    - If you instantiate two identical IED servers in the same session referencing the same ied_modbus_tags.csv, both will emit the same tag names into the database and collide. Adding "tag_prefix" at the server level allows the reuse of one CSV template across dozens of devices while keeping database tag names globally unique.
  - **`tag_mapping_csv`**: Path to the tag definition CSV for this pair.
  - **`read_only`** [Optional, default=false]: Restricts connection to be read only when true.
    - `tag_mapping_csv` specifies access level for each tag individually. When `read_only` is true, it overwrites the individual tag access level. When false, the session uses the individual tag access level.


# Tag Mapping CSV Files

Each device pair references a CSV file defining tag mappings, register endianness, and linear engineering scaling ($y = mx + c$).

Register addressing is to be 0 based. For example, a holding register designated as address 40001 in a third-party device is configured as holding register address 0 in the mapping file.

```csv
Protocol,Address,TagName,Access,DataType,Endianness,ScaleMultiplier,ScaleOffset,Units,PollMultiplier,HistoryMode,HistoryDeadband,HistoryMinSampleTimeMs,HistoryMaxSampleTimeMs,Description
ModbusTCP,IR:8025,Val_SOC,RO,UINT32,ABCD,0.1,0,%,1,OnChange,1,500,10000,Actual SOC
ModbusTCP,IR:8346,Flt_LC,RO,UINT16,ABCD,1,0,/,1,OnChange,0,500,10000,Device fault
ModbusTCP,HR:8210,PCmd_F_DroopCtrl,RW,UINT16,ABCD,1,1,/,1,EveryPoll,NA,50,NA,Frequency droop control
ModbusTCP,HR:10231,PSp_ImportLimit,RW,FLOAT32,CDAB,1,1,Gain,1,None,NA,NA,NA,Dynamic Import Setpoint Limit
```


## CSV Column Definitions

1. **`Protocol`**: `ModbusTCP` (account for possible extension to other protocols, e.g. `ModbusRTU`).
   - The `manifest.json` also specifies the `protocol`. This is to fail fast if the user provides the wrong tag mapping. 
   - If the tag mapping csv contains multiple protocol types, then the list should filter out all entries that do not match the protocol specified in the `manifest.json` (returning an error if there are no entries matching the specified manifest protocol).
2. **`Address`**: Protocol address in `<Prefix>:<Target>.<Bit>` format, using 0-based offset:
   - Modbus Holding Register: `HR:0` (0-based register)
   - Modbus Input Register: `IR:1`
   - Modbus Coil: `COIL:5`
   - Modbus Discrete Input: `DI:1`
   - Modbus Holding Register bit access: `HR:10.1`
3. **`TagName`**: Unique, human-readable tag identifier (e.g. `Bus_Volts_PhaseA`).
4. **`Access`**: access rules:
   - `RO`: Read Only (default)
   - `RW`: Read Write
   - `WO`: Write Only
5. **`DataType`**: Wire decoding format:
   - `BOOL`: Single bit boolean
   - `INT16`: 16-bit signed integer (1 register)
   - `UINT16`: 16-bit unsigned integer (1 register)
   - `INT32`: 32-bit signed integer (2 registers)
   - `UINT32`: 32-bit unsigned integer (2 registers)
   - `INT64`: 64-bit signed integer (4 registers)
   - `UINT64`: 64-bit unsigned integer (4 registers)
   - `FLOAT32`: IEEE 754 32-bit float (2 registers)
   - `FLOAT64`: IEEE 754 64-bit float (4 registers)
   - `HEX16`: 16-bit raw word information (1 register)
   - `HEX32`: 32-bit raw word information (2 registers)
6. **`Endianness`**: Word and byte ordering for Modbus registers (optional; defaults to `ABCD` when left blank):
   - `ABCD`: Big-Endian words, Big-Endian bytes
   - `DCBA`: Little-Endian words, Little-Endian bytes (full byte reversal)
   - `BADC`: Big-Endian words, Little-Endian bytes (intra-word byte swap)
   - `CDAB`: Little-Endian words, Big-Endian bytes (16-bit word swap)
7. **`ScaleMultiplier`**: Multiplier $m$ in $y = mx + c$ (use `1.0` for unscaled).
8. **`ScaleOffset`**: Offset $c$ in $y = mx + c$ (use `0.0` for no offset).
9.  **`Units`**: Engineering units string (e.g., `kV`, `MW`, `Hz`, `degC`). Optional.
10. **`PollMultiplier`**: integer multiplier of manifest's `poll_period_ms`, allowing slow moving points to be polled less frequently
11. **`HistoryMode`**: How each tag should be logged to the DB:
    - `OnChange`: Only log tag when value changes (default)
    - `EveryPoll`: Log tag after every read
    - `None`**: Don't log tag
12. **`HistoryDeadband`**: change in value required before tag is logged (only applies to `OnChange` HistoryMode)
13. **`HistoryMinSampleTimeMs`**: minimum time allowed between consecutive logs for a tag (applies to `OnChange` HistoryMode)
14. **`HistoryMaxSampleTimeMs`**: maximum time allowed between consecutive logs for a tag (applies to `OnChange` HistoryMode)
    - if tag doesn't change value after period of `HistoryMaxSampleTimeMs`, system forces a log to be taken on next read (even if tag has the same value)
15. **`Description`**: Engineering point description. Optional.


## Register Endianness Byte-Mapping Reference

For Modbus TCP numeric registers, the 4-letter endianness code represents the two orthogonal ordering axes in 16-bit register protocols: **16-bit word order** and **byte order within each 16-bit word**. Given raw wire bytes `[B0, B1, ...]`, the decoder reorders them into canonical Big-Endian evaluation order prior to unpacking as follows:

| Endianness | Word Order | Byte Order (Within Word) | 16-bit (1 Register: `INT16`, `UINT16`) | 32-bit (2 Registers: `INT32`, `UINT32`, `FLOAT32`) | 64-bit (4 Registers: `INT64`, `UINT64`, `FLOAT64`) |
| :--- | :--- | :--- | :--- | :--- | :--- |
| **`ABCD`** *(Default)* | Big-Endian | Big-Endian | `[B0, B1]` | `[B0, B1, B2, B3]` | `[B0, B1, B2, B3, B4, B5, B6, B7]` |
| **`CDAB`** *(Word Swap)* | Little-Endian | Big-Endian | `[B0, B1]` | `[B2, B3, B0, B1]` | `[B6, B7, B4, B5, B2, B3, B0, B1]` |
| **`BADC`** *(Byte Swap)* | Big-Endian | Little-Endian | `[B1, B0]` | `[B1, B0, B3, B2]` | `[B1, B0, B3, B2, B5, B4, B7, B6]` |
| **`DCBA`** *(Little-Endian)* | Little-Endian | Little-Endian | `[B1, B0]` | `[B3, B2, B1, B0]` | `[B7, B6, B5, B4, B3, B2, B1, B0]` |



# Output Formatting & Exit Codes

To work cleanly in modern terminals and shell pipelines (PowerShell, Bash), the system should standardize how it emits data and errors:

* **Human-Readable Table Output:** Aligned columns showing Address (0-based), Raw Hex, and Decoded Value.
* **Machine-Readable Output (`--format json` / `csv`):** Clean, unformatted stdout output so values can be piped into `jq`, Python scripts, or logged directly to disk.
* **Standardized Exit Codes:** Distinct exit codes for success, CLI argument/validation errors, TCP connection/timeout failures, and Modbus protocol exception responses.


# Diagnostics & Protocol Inspection

When a PLC rejects a request, engineers need to see the exact wire-level exchange:

* **Modbus Exception Decoding:** Translate raw exception codes (`0x01` Illegal Function, `0x02` Illegal Data Address, `0x03` Illegal Data Value, `0x04` Slave Device Failure, `0x0B` Gateway Target Failed) into clear error messages.
* **Raw Packet Trace (`--verbose` / `--hex-dump`):** Print the exact ADU bytes transmitted (TX) and received (RX), including transaction IDs and round-trip latency in milliseconds.


# Operational Safety & Verification

Writing to live industrial equipment carries physical risk. Built-in guardrails make the tool safe for production environments and automated scripts:

* **Read-Back Verification (`--verify`):** Immediately after executing any write command, perform a read of the target register(s) and confirm the device accepted and retained the new value, returning a dedicated exit code if a mismatch occurs.
* **Read-Only (`--read-only`):** `--read-only` globally blocks all write function codes (`0x05`, `0x06`, `0x0F`, `0x10`, `0x16`).
  * Overwrites the manifest `read_only` parameter
* **Interactive Write Confirmation:** Require explicit confirmation when writing to multiple registers at once unless a `--yes` / `--force` flag is supplied for automation.



# DevOps, Security & Performance Testing

To support modern infrastructure and commissioning diagnostics, consider these system-level additions:

* **Latency & Throughput Benchmarking (`bench` subcommand):** Stress-test a PLC or gateway over a fixed duration or request count, reporting Transactions Per Second (TPS), min/avg/p95/p99 round-trip latency, timeout rate, and TCP reconnects.
* **Direct CSV/NDJSON Stream Logging (`--out file.csv`):** Append timestamped polling results directly to disk with buffered flushing so long-running diagnostic captures survive terminal disconnects.

# Database Connection Handling
On database connection loss, what should happen to the polling?
What happens to the data that can't be immediately saved to the DB?
TODO: Feature needs to be discussed and designed.


