# IPS Modbus Client (`ipsModbusClient`)

`ipsModbusClient` is a cross-platform `.NET 8.0` Modbus TCP client CLI and Tag history collector in the Industrial Protocol Suite (IPS). It is built for both ad-hoc field commissioning/troubleshooting and automated CI/system testing against industrial Modbus TCP servers.

## Key Capabilities

- **Zero-database standalone operation**: Run `read`, `write`, `poll`, `repl`, `bench`, `validate`, `batch --no-db`, or `run` (when Tag history is disabled) without PostgreSQL or TimescaleDB.
- **Multi-server coalesced polling**: Independently poll multiple Target Servers from a single Session Manifest, with adaptive fallback to single-span reads on `0x02 Illegal Data Address` and optional TCP `Connection` sharing (`share_connection: true`) for TCP-to-RTU gateways.
- **Declarative Batch Scripts**: Execute repeatable sequences of `read`, `write`, `assert`, `wait_until`, `delay`, `start_polling`, and `stop_polling` steps with offline `--dry-run` planning and validation.
- **Interactive commissioning**: Use standalone `repl` (no database Session or automatic polling) or modal `run --interactive` (`-i`) with tab completion, command history, and a two-priority gate so writes stay responsive while background polling continues.
- **Defense-in-depth write safety**: Read-only enforcement at CLI, Target Server, Tag Mapping CSV, and pre-wire client layers; universal `[y/N]` confirmation on `stderr`; wire-exact `--verify` read-back verification; and atomic FC `0x16` bit writes.
- **TimescaleDB persistence & outage resilience**: Automatic embedded DbUp schema migrations, batched `UNNEST` ingestion, `Write Audit Records`, and a bounded hybrid memory + local NDJSON **Outage Spool** with chronological replay.
- **Observability & OpenTelemetry readiness**: Strict `stdout`/`stderr` separation, rolling text/JSON file logging, TX/RX `--hex-dump` wire traces, secret redaction, and BCL `ActivitySource`/`Meter` instrumentation ready for OTLP export.

## Table of Contents

- [1. Requirements (End Users)](#1-requirements-end-users)
- [2. Quick Start](#2-quick-start)
- [3. Input Files & Configuration](#3-input-files--configuration)
  - [Tag Mapping CSV](#tag-mapping-csv)
  - [Session Manifest](#session-manifest)
  - [Batch Script](#batch-script)
  - [Database Configuration (5-Tier Precedence)](#database-configuration-5-tier-precedence)
- [4. CLI Usage Guide](#4-cli-usage-guide)
  - [Subcommands](#subcommands)
  - [Global Flags](#global-flags)
  - [Command Examples & Key Options](#command-examples--key-options)
  - [Operational Safety Guardrails](#operational-safety-guardrails)
- [5. Outputs, Diagnostics, Persistence & Telemetry](#5-outputs-diagnostics-persistence--telemetry)
  - [Strict `stdout` / `stderr` Separation](#strict-stdout--stderr-separation)
  - [Output Formats & File Capture (`--out` / `--poll-out`)](#output-formats--file-capture---out----poll-out)
  - [Standardized Exit Codes](#standardized-exit-codes)
  - [TimescaleDB Schema, History Filtering & Outage Spool](#timescaledb-schema-history-filtering--outage-spool)
  - [Logging, Wire Hex Dump & OpenTelemetry Readiness](#logging-wire-hex-dump--opentelemetry-readiness)
- [6. Developer Guide](#6-developer-guide)
  - [Prerequisites](#prerequisites)
  - [Repository & Solution Layout](#repository--solution-layout)
  - [Building](#building)
  - [Running Tests](#running-tests)
  - [Publishing Self-Contained Single-File Executables](#publishing-self-contained-single-file-executables)
  - [Architecture & Reference Docs](#architecture--reference-docs)
- [7. Acronyms](#7-acronyms)

---

## 1. Requirements (End Users)

- **Self-contained executables (recommended for field use)**:
  - Linux (`linux-x64`): `ipsModbusClient`
  - Windows (`win-x64`): `ipsModbusClient.exe`
  - **No .NET runtime installation is required.**
- **Running from source**: `.NET 8.0 SDK` (`8.0.100+`).
- **Network**: Plain **Modbus TCP** on a configurable TCP port (default `502`), with optional local `client_ip` / `client_port` binding.
  - *v1 scope note*: Only Modbus TCP is supported in v1. Modbus RTU, Modbus UDP, and Modbus/TCP Security (TLS/mTLS) are out of scope in v1.
- **Database (optional)**: PostgreSQL 16+ with the TimescaleDB extension.
  - Not required for standalone commands (`read`, `write`, `poll`, `repl`, `bench`, `validate`, `batch --no-db`) or when Tag history is disabled across all enabled Target Servers (`enable_tag_history: false` or all Tags set to `HistoryMode = None`).
  - Schema migrations run automatically via embedded DbUp scripts when DB logging is active, or manually via `ipsModbusClient db init` combined with `--no-auto-migrate`.
- **Terminal**: An interactive TTY is required for `run --interactive` (`-i`), `poll --live`, and interactive `[y/N]` write confirmation prompts. Automated / non-TTY execution requires `--yes` (`-y` / `--force`) for writes.

---

## 2. Quick Start

Validate the included sample Session Manifest and Tag Mapping CSV offline (no network or database required):

```bash
ipsModbusClient validate --manifest samples/session_manifest.jsonc
```

Perform a one-shot raw Modbus TCP read (4 holding registers starting at offset `100`, decoded as two `FLOAT32` values):

```bash
ipsModbusClient read --host 10.0.1.20 --port 502 --unit-id 1 --fc 3 --addr 100 --count 4 --type float32
```

Continuously poll all readable Tags in a Tag Mapping CSV with CSV output:

```bash
ipsModbusClient poll --host 10.0.1.20 --tags samples/tag_mapping.csv --interval-ms 1000 --format csv
```

Start a multi-server collector Session from a Session Manifest:

```bash
ipsModbusClient run --manifest samples/session_manifest.jsonc
```

---

## 3. Input Files & Configuration

All human-authored JSON configuration files (**Session Manifest**, **Batch Script**, and `--db-config`) use JSONC parsed with strict rules:
- Supports `//` line comments, `/* ... */` block comments, and trailing commas.
- Rejects unknown/unmapped properties during validation.
- `.jsonc` is the canonical file extension convention, though input loading is extension-agnostic at runtime.
- Machine-generated outputs (`json`/`ndjson`, `--out`, `--poll-out`, `--log-format json`, and Outage Spool files) are always strict RFC 8259 JSON.

### Tag Mapping CSV

See the runnable example at [samples/tag_mapping.csv](samples/tag_mapping.csv).

- **Format**: RFC 4180 CSV, UTF-8 (optional BOM), `CRLF` or `LF` line endings, blank lines skipped, `InvariantCulture` numeric parsing (`.` decimal separator).
- **Header matching**: All **15 required columns** are matched by header name (order-independent). Missing required headers or unknown extra headers fail validation.
- **Collect-all validation**: Every row/column error across the file is collected (with file path, 1-based line number, column name, and offending value) before failing.
- **Effective Tag Name**: Prepends the Target Server's `tag_prefix` to the CSV's `TagName` (**Base Tag Name**). Base Tag Names must be case-insensitively unique within the CSV regardless of `Protocol`; effective Tag Names must be case-insensitively unique across all enabled Target Servers in a Session Manifest.

| # | Column | Blank / `NA` Default | Validation & Semantics |
| :--- | :--- | :--- | :--- |
| 1 | `Protocol` | *(required)* | Validated on every row (`ModbusTCP`, `ModbusRTU`, `ModbusUDP`). Only rows matching the Target Server's protocol are loaded (v1 runs `ModbusTCP`). |
| 2 | `Address` | *(required)* | 0-based `<Area>:<Offset>[.<Bit>]` (`HR`, `IR`, `COIL`, `DI`), offset `0..65535`, no address wrap-around. |
| 3 | `TagName` | *(required)* | Base Tag Name (no internal whitespace or control characters). |
| 4 | `Access` | `RO` | `RO`, `RW`, or `WO`. `RW`/`WO` are rejected on `IR` and `DI`. |
| 5 | `DataType` | *(required)* | `BOOL`, `INT16`, `UINT16`, `INT32`, `UINT32`, `INT64`, `UINT64`, `FLOAT32`, `FLOAT64`, `HEX16`, `HEX32`. |
| 6 | `Endianness` | `ABCD` | `ABCD` (big-endian), `CDAB` (word swap), `BADC` (byte swap), `DCBA` (little-endian). Ignored on `COIL`/`DI`. |
| 7 | `ScaleMultiplier` | `1.0` | Finite non-zero $m$ in $y = mx + c$. Must be `1` for `BOOL`, `HEX16`, `HEX32`. |
| 8 | `ScaleOffset` | `0.0` | Finite $c$ in $y = mx + c$. Must be `0` for `BOOL`, `HEX16`, `HEX32`. |
| 9 | `Units` | `null` | Optional engineering units (`/`, `\`, `NA`, blank normalized to empty/`null`). |
| 10 | `PollMultiplier` | `1` | Integer `>= 1` multiplying the Target Server's `poll_period_ms`. |
| 11 | `HistoryMode` | `OnChange` | `OnChange`, `EveryPoll`, or `None`. |
| 12 | `HistoryDeadband` | `null` | Finite `>= 0` in scaled engineering units. Applied at runtime only for `OnChange`. |
| 13 | `HistoryMinSampleTimeMs` | `null` | Finite `>= 0` ms; must be `<= HistoryMaxSampleTimeMs` when both are set. |
| 14 | `HistoryMaxSampleTimeMs` | `null` | Finite `>= 0` ms heartbeat ceiling for `OnChange`. |
| 15 | `Description` | `null` | Optional free-form text (whitespace preserved). |

#### Bit-Level Addressing and FC `0x16`

- Support `.bit` (`0`–`15`, **LSB-first**: bit `0` = `0x0001`, bit `15` = `0x8000`) on **both** `HR:<addr>.<bit>` and `IR:<addr>.<bit>`. Disallow `.bit` on `COIL` and `DI`.
- Multiple Tags may map to the same or overlapping addresses (e.g., a status word plus individual bit Tags, which coalesce into a single wire read).
- Bit-addressed Tags require `DataType = BOOL` and reject byte-swapped endianness (`BADC`, `DCBA`), permitting only blank/`NA`/`ABCD`/`CDAB` so reads and writes always agree on wire bit positions `0..15`.
- Writes to writable Holding Register bit Tags (`HR:<addr>.<bit>` with `RW`/`WO`) use atomic **FC `0x16` (Mask Write Register)**:
  - `And_Mask = (ushort)~(1 << bit)`
  - `Or_Mask = value ? (ushort)(1 << bit) : (ushort)0x0000`
- No silent read-modify-write fallback; `force_multiple_writes` does **not** override FC `0x16`.

#### `DataType` Rules & Endianness Byte-Mapping

- **`COIL` / `DI`**: Require `DataType = BOOL`; `Endianness` is ignored (normalized to `ABCD` when persisted in `session_tags.endianness`).
- **Whole-register `BOOL`** (`HR:<addr>`, `IR:<addr>` without `.bit`): Decodes `0` → `false`, non-zero → `true`; encodes `false` → `0`, `true` → `1` on writes.
- **`HEX16` (1 reg) / `HEX32` (2 regs)**: Respect `Endianness`; reject non-identity scaling (`m != 1` or `c != 0`); format as uppercase zero-padded hex (`0x00FF` / `0x0000ABCD`); accept hex (`0x...`) or unsigned integer inputs on writes.
- **Endianness byte-mapping** (raw wire bytes `[B0, B1, ...]` reordered to canonical Big-Endian before unpacking):

| Endianness | Word Order | Byte Order (Within Word) | 16-bit (1 reg: `INT16`, `UINT16`, `HEX16`) | 32-bit (2 regs: `INT32`, `UINT32`, `FLOAT32`, `HEX32`) | 64-bit (4 regs: `INT64`, `UINT64`, `FLOAT64`) |
| :--- | :--- | :--- | :--- | :--- | :--- |
| **`ABCD`** *(Default)* | Big-Endian | Big-Endian | `[B0, B1]` | `[B0, B1, B2, B3]` | `[B0, B1, B2, B3, B4, B5, B6, B7]` |
| **`CDAB`** *(Word Swap)* | Little-Endian | Big-Endian | `[B0, B1]` | `[B2, B3, B0, B1]` | `[B6, B7, B4, B5, B2, B3, B0, B1]` |
| **`BADC`** *(Byte Swap)* | Big-Endian | Little-Endian | `[B1, B0]` | `[B1, B0, B3, B2]` | `[B1, B0, B3, B2, B5, B4, B7, B6]` |
| **`DCBA`** *(Little-Endian)* | Little-Endian | Little-Endian | `[B1, B0]` | `[B3, B2, B1, B0]` | `[B7, B6, B5, B4, B3, B2, B1, B0]` |

#### Linear Scaling ($y = mx + c$) and Inverse Scaling ($x = (y - c)/m$)

- Applies uniformly to all numeric Tags on reads ($y = mx + c$) and inversely on writes ($x = (y - c)/m$), including `RW`/`WO` commands and setpoints (bypassed on write only when `--raw` / `"raw": true` is specified).
- **Identity bypass**: When `m == 1` and `c == 0`, scaling arithmetic is bypassed completely so `INT64`/`UINT64` preserve full 64-bit integer precision and `FLOAT32`/`FLOAT64` preserve exact IEEE 754 bit patterns.
- **Non-identity arithmetic**:
  - Integer-backed Tags (`INT16`, `UINT16`, `INT32`, `UINT32`, `INT64`, `UINT64`): read scaling and write inverse scaling are computed in `.NET` `decimal` (lossless across 64-bit integers and free of binary floating-point drift on factors such as `0.1` or `0.001`).
  - Floating-point Tags (`FLOAT32`, `FLOAT64`): computed in `double`.
- **Write rounding & bounds**: For integer types, round $x = (y - c)/m$ using `MidpointRounding.AwayFromZero`. Validation fails before transmitting if $x$ is non-finite or overflows the target type's min/max range (same non-finite/overflow check for `FLOAT32`/`FLOAT64`).

#### CSV History Threshold Rules

- `HistoryDeadband`, `HistoryMinSampleTimeMs`, and `HistoryMaxSampleTimeMs` apply at runtime **only when `HistoryMode = OnChange`**.
- On `EveryPoll` and `None` rows, non-`NA` threshold values are allowed and ignored at runtime (allowing mode switches without clearing thresholds), while still validated at CSV load time (`>= 0`, finite, `min <= max`).
- `HistoryDeadband` is evaluated in scaled engineering units: `0` or `null` logs on any change (`current != lastLogged`); `> 0` logs when `|current - lastLogged| >= deadband`.

### Session Manifest

See the runnable example at [samples/session_manifest.jsonc](samples/session_manifest.jsonc). Database credentials and connection strings are **strictly excluded** from Session Manifests so manifests remain safe to share and commit.

```jsonc
{
  "schema_version": "1.0",
  "session_name": "FAT_Substation_Feeder1",
  "file_logging": false,                 // optional, session-scoped (default: false)
  "file_logging_max_file_size_mb": 10,   // optional, >= 1 (default: 10)
  "file_logging_max_files": 10,          // optional, >= 1 (default: 10)
  "defaults": {
    "server_port": 502,
    "poll_period_ms": 1000,
    "poll_timeout_ms": 500,
    "poll_retries": 3,
    "connect_timeout_ms": 3000,
    "reconnect_delay_ms": 5000,
    "inter_frame_delay_ms": 0,
    "coalesce_max_gap": 10,
    "max_registers_per_read": 125,
    "max_coils_per_read": 2000,
    "read_only": false,
    "force_multiple_writes": false,
    "enable_tag_history": true,
    "share_connection": false
  },
  "target_servers": [
    {
      "enabled": true,
      "name": "Feeder1_PLC",
      "protocol": "ModbusTCP",
      "server_ip": "10.0.1.20",
      "server_protocol_address_id": 1, // Modbus Unit ID (0..255)
      "tag_prefix": "F1_",               // optional; prepended to Base Tag Name
      "tag_mapping_csv": "tag_mapping.csv" // absolute or manifest-relative path
    }
  ]
}
```

- **3-tier inheritance**: Target Server (`target_servers[]`) overrides `defaults`, which overrides built-in defaults.
- **Relative CSV paths**: `tag_mapping_csv` resolves relative to the Session Manifest's parent directory.
- **Disabled entries**: `enabled: false` entries are still syntax/bounds checked, but their CSVs, uniqueness checks, DB registration, and network Connections are skipped.
- **Gateway sharing**: Set `share_connection: true` on Target Servers matching `(client_ip, client_port, server_ip, server_port)` to share one TCP `Connection` (with distinct Unit IDs and identical connection-level timeouts/delays) for RS-485 TCP-to-RTU gateways.
- **Local binding**: Optional `client_ip` (IPv4/IPv6 literal) and `client_port` (`1..65535`) support explicit source interface/port binding.

### Batch Script

A Batch Script is a separate declarative JSONC file paired with a mandatory Session Manifest (supplied via `"manifest"` in the JSONC—resolved relative to the Batch Script's directory—and/or CLI `--manifest <path>`, which overrides `"manifest"`).

```jsonc
{
  "schema_version": "1.0",
  "name": "Pump_Commissioning",
  "manifest": "session_manifest.jsonc",
  "on_error": "stop",        // "stop" (default) | "continue"
  "verify_writes": true,     // default: false
  "poll_on_start": false,    // default: false
  "steps": [
    { "name": "start_bg", "op": "start_polling" },
    { "name": "read_status", "op": "read", "tag": "Sample_StatusWord" },
    { "name": "enable_pump", "op": "write", "tag": "Sample_PumpEnable", "value": true },
    { "name": "settle", "op": "delay", "duration_ms": 500 },
    { "name": "check_power", "op": "assert", "tag": "Sample_ActivePower", "condition": "gte", "expected": 0.0 },
    { "name": "wait_ready", "op": "wait_until", "tag": "Sample_PumpFault", "condition": "eq", "expected": false, "timeout_ms": 5000, "interval_ms": 250 },
    { "name": "stop_bg", "op": "stop_polling" }
  ]
}
```

**7 declarative step operations**:
1. `read` — Single `"tag"`, `"tags": [...]` (coalesced), `"all_tags": true` (optional `"target"`, skipping `WO`), or raw address/count.
2. `write` — Mapped `"tag"` + `"value"` (engineering units; `"raw": true` bypasses scaling), or raw address + `"value"` / `"values"` / `"and_mask"`+`"or_mask"`. Supports optional `"verify"`, `"verify_delay_ms"`, `"verify_retries"`, `"force_multiple_writes"`.
3. `assert` — Single target + `"condition"` (`eq`, `ne`, `gt`, `gte`, `lt`, `lte`, `range`), `"expected"` (or inclusive `"min"`/`"max"`), optional numeric `"tolerance"` for `eq`/`ne`.
4. `wait_until` — Same fields as `assert` plus required `"timeout_ms"` and optional `"interval_ms"` (defaults to `250 ms` on-demand, or subscribes to active background polling when omitted).
5. `delay` — Required `"duration_ms"` (`>= 0`).
6. `start_polling` — Starts coalesced background polling for optional `"target"` / `"targets"` (defaults to all enabled Target Servers with readable Tags).
7. `stop_polling` — Cleanly stops polling for `"target"` / `"targets"` (or all active pollers). Any remaining pollers stop automatically at batch end before summary and DB flush.

### Database Configuration (5-Tier Precedence)

Database settings are strictly separated from Session Manifests and resolved in this order (highest → lowest):

1. **CLI flags** (`run`, `batch`, `db`):
   - Connection: `--db-connection-string` **OR** discrete `--db-host`, `--db-port`, `--db-name`, `--db-user`, `--db-password`, `--db-ssl-mode`.
   - File & runtime (`run`, `batch`): `--db-config <path>`, `--no-auto-migrate`, `--db-allow-offline-start`, `--db-spool-dir <path>`, `--db-spool-max-mb <N>`, `--db-shutdown-timeout-ms <ms>`.
   - Replay (`db replay`): `--spool-dir <path>` (alias `--db-spool-dir`).
2. **`IPS_DB_*` environment variables**:
   - Connection: `IPS_DB_CONNECTION_STRING` **OR** `IPS_DB_HOST`, `IPS_DB_PORT`, `IPS_DB_NAME`, `IPS_DB_USER`, `IPS_DB_PASSWORD`, `IPS_DB_SSL_MODE`.
   - Tuning: `IPS_DB_ALLOW_OFFLINE_START`, `IPS_DB_SPOOL_DIR`, `IPS_DB_SPOOL_MAX_MB`, `IPS_DB_SHUTDOWN_TIMEOUT_MS`, `IPS_DB_BATCH_SIZE`, `IPS_DB_FLUSH_INTERVAL_MS`, `IPS_DB_MEMORY_BUFFER_CAPACITY`, `IPS_DB_WRITE_BUFFER_CAPACITY`, `IPS_DB_SPOOL_SEGMENT_MB`, `IPS_DB_RECONNECT_MIN_DELAY_MS`, `IPS_DB_RECONNECT_MAX_DELAY_MS`, `IPS_DB_REPLAY_BATCH_SIZE`, `IPS_DB_REPLAY_BATCH_DELAY_MS`.
3. **Standard libpq `PG*` environment variables** (connection fields only): `PGHOST`, `PGPORT`, `PGDATABASE`, `PGUSER`, `PGPASSWORD`, `PGSSLMODE`.
4. **JSONC config file (`--db-config <path>`)**:
   ```jsonc
   {
     "host": "localhost",
     "port": 5432,
     "database": "ips_modbus",
     "username": "ips_dev",
     "password": "change_me",
     "ssl_mode": "Prefer",
     "allow_offline_start": false,
     "spool_max_mb": 256
   }
   ```
   (Accepts `connection_string` **OR** discrete `host`/`port`/`database`/`username`/`password`/`ssl_mode`, plus tuning keys below.)
5. **Built-in defaults**:

| JSON Key (`--db-config`) | Default | Notes |
| :--- | :--- | :--- |
| `port` | `5432` | PostgreSQL TCP port. |
| `ssl_mode` | `Prefer` | `Disable`, `Allow`, `Prefer`, `Require`, `VerifyCA`, `VerifyFull`. |
| `connect_timeout_s` | `15` | Connection timeout (seconds). |
| `command_timeout_s` | `30` | Command timeout (seconds). |
| `max_pool_size` | `10` | `NpgsqlDataSource` pool size. |
| `allow_offline_start` | `false` | Start in `Degraded` mode if DB is transiently unreachable. |
| `spool_dir` | `<exe-dir>/spool` | Local Outage Spool directory. |
| `spool_segment_mb` | `4` | Max MB per NDJSON spool segment. |
| `spool_max_mb` | `256` | Max MB per Session (`0` disables disk spill). |
| `batch_size` | `500` | Live `UNNEST` flush row threshold. |
| `flush_interval_ms` | `1000` | Live flush timer threshold (ms). |
| `memory_buffer_capacity` | `10000` | Bounded in-memory Tag Samples queue. |
| `write_buffer_capacity` | `1000` | Protected Write Audit Records buffer. |
| `reconnect_min_delay_ms` / `reconnect_max_delay_ms` | `1000` / `30000` | Exponential backoff bounds with ±20% jitter. |
| `replay_batch_size` / `replay_batch_delay_ms` | `2000` / `50` | Outage Spool replay throttling. |
| `shutdown_flush_timeout_ms` | `5000` | Graceful shutdown flush timeout (ms). |

- **Same-layer conflict rule**: Supplying both a connection string and discrete connection fields in the **same** layer fails validation (exit code `2`). Across layers, higher-precedence discrete fields override parameters from lower-precedence connection strings.
- **No-DB activation rule**: When no enabled Target Server has `enable_tag_history: true` with at least one non-`None` Tag (or in standalone commands / `batch --no-db`), DB config is optional and no DB connection is opened. When Tag history is active and DB config is missing, startup fails fast with exit code `6`.

---

## 4. CLI Usage Guide

### Subcommands

| Command | Purpose |
| :--- | :--- |
| `read` | One-shot read (manifest-less raw addressing, or Tag lookup via `--manifest` / `--tags`). |
| `write` | One-shot write (raw or Tag-aware) with confirmation, safety guardrails, and optional `--verify`. |
| `poll` | Continuous ad-hoc polling of one target (raw or `--tags` CSV; no manifest or DB required). |
| `run` | Multi-server Session Manifest collector with TimescaleDB history + Outage Spool (optional `-i` / `--interactive`). |
| `repl` | Standalone interactive Modbus commissioning shell (no DB Session, no automatic background polling). |
| `batch <batch-file>` | Declarative Batch Script execution paired with a Session Manifest. |
| `validate` | Offline, zero-network collect-all validation of a Session Manifest (`--manifest`) and optional Batch Script (`--batch`). |
| `bench` | Read-only latency and throughput benchmark against a single target. |
| `db` | Database administration group: `db init`, `db delete-session <session-id>`, `db replay [--spool-dir <path>]`. |

### Global Flags

Available across all subcommands:

| Flag | Description |
| :--- | :--- |
| `--read-only` | Block all Modbus write function codes locally before any bytes hit the wire. |
| `--format <table\|json\|ndjson\|csv>` | Output format for primary command data on `stdout` (default: `table`). |
| `-v`, `--verbose` | Shorthand for `--log-level debug`; emits diagnostic logs to `stderr` (mutually exclusive with `--log-level`). |
| `--log-level <trace\|debug\|info\|warn\|error\|none>` | Minimum `stderr`/file log level (overrides `IPS_LOG_LEVEL`). |
| `--hex-dump` | Emit single-line TX/RX wire hex traces to `stderr` (and mirror to the rolling `.log` file when enabled). |
| `--no-color` | Disable ANSI colors and Unicode box drawing on `stdout` and `stderr` (also honors `NO_COLOR`). |
| `--file-logging [true\|false]` | Enable or disable rolling file logging. |
| `--no-file-logging` | Disable rolling file logging even if enabled by a Session Manifest or env var. |
| `--log-dir <path>` | Directory for default rolling log files (overrides `IPS_LOG_DIR`; default `<exe-dir>/logs`; mutually exclusive with `--log-file`). |
| `--log-file <path>` | Explicit rolling log file path (mutually exclusive with `--log-dir`). |
| `--log-format <text\|json>` | Rolling log file format: `text` or `json` (OTel NDJSON; default: `text`). |
| `--log-max-size-mb <N>` | Max MB per rolling log file before rotation (`>= 1`; default: `10`). |
| `--log-max-files <N>` | Max rolling log files retained including the active file (`>= 1`; default: `10`). |

### Command Examples & Key Options

#### `read`
`--count` is the **raw Modbus quantity** of registers (or coils/DIs) to request and must be an exact multiple of `--type`'s register width.

```bash
# Raw addressing (--address or --fc/--addr)
ipsModbusClient read --host 10.0.1.20 --address HR:100 --count 4 --type float32 --endian CDAB
ipsModbusClient read --host 10.0.1.20 --fc 3 --addr 0 --count 2 --type uint16 --scale-mult 0.1 --scale-offset 0

# Tag-aware (Session Manifest or standalone CSV)
ipsModbusClient read --manifest samples/session_manifest.jsonc --tag Sample_ActivePower
ipsModbusClient read --host 10.0.1.20 --tags samples/tag_mapping.csv --tag SpeedSetpoint --format json --out reading.ndjson
```

#### `write`
Accepts engineering units by default (inverse scaling); pass `--raw` to write wire values directly. Repeat `--value` for multi-register/multi-coil writes.

```bash
# Tag-aware write with wire-exact read-back verification
ipsModbusClient write --manifest samples/session_manifest.jsonc --tag Sample_SpeedSetpoint --value 75.5 --verify

# Raw holding register bit write (atomic FC 0x16) and explicit raw mask write (--fc 22)
ipsModbusClient write --host 10.0.1.20 --address HR:10.1 --value true --verify
ipsModbusClient write --host 10.0.1.20 --fc 22 --addr 10 --and-mask 0xFFFE --or-mask 0x0001 --yes

# Multi-register write or forcing FC 0x0F/0x10 on single-element writes
ipsModbusClient write --host 10.0.1.20 --address HR:20 --type uint16 --value 10 --value 20 --yes
ipsModbusClient write --host 10.0.1.20 --address COIL:0 --value true --force-multiple-writes --verify-delay-ms 100 --verify-retries 2 --yes
```

#### `poll`
Polls one target continuously (raw or `--tags` CSV; repeatable `--tag` filters to specific Tags). Supports `--interval-ms`, mutually exclusive `--count` or `--duration`, `--on-change`, `--live` (in-place TTY table, ignored when redirected or with `--on-change`), and `--out`.

```bash
ipsModbusClient poll --host 10.0.1.20 --tags samples/tag_mapping.csv --interval-ms 500 --on-change --out samples.csv
ipsModbusClient poll --host 10.0.1.20 --address IR:0 --type float32 --duration 30s --live
```

#### `run`
Runs all enabled Target Servers concurrently from a Session Manifest. Uses TimescaleDB automatically when Tag history is active, or runs in zero-DB standalone mode otherwise.

```bash
# Headless collector with offline DB startup tolerance and parallel CSV capture
ipsModbusClient run --manifest site.jsonc --db-config db.jsonc --db-allow-offline-start --out capture.csv

# Modal interactive commissioning mode (fails fast if stdin is redirected)
ipsModbusClient run --manifest site.jsonc --db-config db.jsonc --interactive
```

#### `repl` and `run --interactive` (`-i`)
Both share the same interactive command engine with `PrettyPrompt` line editing, history, and command/Tag Name tab completion:
- **Standalone `repl` startup modes** (no DB Session, no automatic background polling, no DB flags):
  - Bare: `ipsModbusClient repl`
  - Pre-connected: `ipsModbusClient repl --host 10.0.1.20 --port 502 --unit-id 1 --tags samples/tag_mapping.csv`
  - Manifest-loaded: `ipsModbusClient repl --manifest samples/session_manifest.jsonc`
  - Piped `stdin` is supported (blank lines and `#` comments ignored; writes still require `--yes`).
- **Modal `run -i`**: Background polling and DB ingestion never pause; async alerts queue cleanly between prompts; `watch` subscribes to the already-running poller stream (zero extra wire polls) until `Enter` or `Ctrl+C`.
- **Shared commands**: `read`, `write` (mapped Tags only in `run -i`), `watch [filter...] [--on-change] [--interval-ms <ms>]`, `tags [filter]`, `status`, `target [name]`, `hex [on|off]`, `verbose [on|off]`, `help [command]`, `exit` / `quit`.
- **`repl`-only commands**: `connect <host> [port] [options]`, `disconnect`, `load-tags <csv-path>`.

#### `batch`
Executes a JSONC Batch Script paired with a Session Manifest. `--out` captures only the step report & summary; `--poll-out` captures background poll Tag Samples separately.

```bash
# Offline validation & resolved plan (zero TCP or DB connections)
ipsModbusClient batch commissioning.jsonc --dry-run --format json

# Non-interactive CI execution without TimescaleDB
ipsModbusClient batch commissioning.jsonc --manifest site.jsonc --no-db --yes --verify --continue-on-error --out report.ndjson --poll-out poll.csv
```

#### `validate`
Offline, zero-network collect-all validation of a Session Manifest, enabled Tag Mapping CSVs, and optional Batch Script:

```bash
ipsModbusClient validate --manifest samples/session_manifest.jsonc
ipsModbusClient validate --batch commissioning.jsonc --manifest site.jsonc --format json
```

#### `bench`
Strictly read-only latency and throughput benchmark (`--fc 1|2|3|4`, default `3`; `--addr` default `0`; `--block-size` default `10`; mutually exclusive `--duration` default `10s` or `--count`; optional `--warmup`; `--concurrency` default `1`; `--reconnect-delay-ms` default `100`). `--out` writes only the final summary so disk I/O never skews latency.

```bash
ipsModbusClient bench --host 10.0.1.20 --fc 3 --addr 0 --block-size 20 --warmup 2s --duration 30s --concurrency 2 --format json --out bench.ndjson
```

#### `db`
Schema administration and recovery commands:

```bash
ipsModbusClient db init --db-config db.jsonc
ipsModbusClient db replay --db-config db.jsonc --spool-dir ./spool
ipsModbusClient db delete-session <session-uuid> --db-config db.jsonc
```

### Operational Safety Guardrails

- **Defense-in-depth read-only enforcement** (evaluated in order before prompting or transmitting):
  1. Global `--read-only` flag (exit `2`)
  2. Target Server `read_only: true` or REPL `connect --read-only` (exit `2`)
  3. CSV `Access = RO` or inherently read-only areas `IR` / `DI` (exit `2`)
  4. Unbypassable pre-wire guard inside `ModbusClient` blocking all write FCs (`0x05`, `0x06`, `0x0F`, `0x10`, `0x16`)
- **Universal write confirmation**: Every write in CLI `write`, `repl`, and `run -i` prompts `[y/N]` on `stderr` with a preview (target, Unit ID, Tag Name/address, FC, engineering value, raw wire hex) unless `--yes` (`-y` / `--force`) is passed. `batch` prints all planned writes and prompts once upfront. There is no sticky confirmation-disable toggle; redirected `stdin` without `--yes` fails fast with exit code `2`.
- **Wire-exact `--verify`**: Compares exact raw wire register words (or target bit for `HR:<addr>.<bit>`, or `(readBack & ~And_Mask) == (Or_Mask & ~And_Mask)` for raw `--fc 22`) with zero tolerance. `write --verify` on `Access = WO` Tags is rejected at pre-flight (exit `2`).

---

## 5. Outputs, Diagnostics, Persistence & Telemetry

### Strict `stdout` / `stderr` Separation

- **`stdout`** carries **only** primary command data (`table`, `json`, `ndjson`, `csv`). ANSI colors and box drawing are automatically stripped when `stdout` is redirected, `--no-color` is passed, or `NO_COLOR` is set.
- **`stderr`** carries **all** diagnostics, `--verbose` logs, `--hex-dump` wire traces, warnings, errors, and interactive prompts.

`--hex-dump` and `--verbose` intentionally write to `stderr` **so that structured command data and wire packet traces can be cleanly separated and redirected to different files without corrupting piped output**:

```bash
ipsModbusClient poll --host 10.0.1.20 --tags samples/tag_mapping.csv --format csv --hex-dump > data.csv 2> wire.log
```

### Output Formats & File Capture (`--out` / `--poll-out`)

- JSON keys use `snake_case`, UTC ISO-8601 timestamps (`yyyy-MM-ddTHH:mm:ss.fffZ`), `InvariantCulture`, and named floating-point literals (`"NaN"`, `"Infinity"`, `"-Infinity"`).
- **Canonical sample record columns** (`csv` / `ndjson` / `--out` / `--poll-out`):
  `timestamp,session_id,target,unit_id,tag,address,data_type,raw_hex,value,units,quality,quality_detail`
- **Streaming commands (`poll`, `run`)**: Both `--format ndjson` and `--format json` emit flushed newline-delimited JSON records.
- **`--out <path>`** (and `--poll-out <path>` on `batch`): Independent of `--format`. Infers format from `.csv` vs `.ndjson`/`.jsonl` (override with `--out-format <csv|ndjson>`). Appends by default (CSV header written only for new/empty files); `--out-overwrite` truncates.

### Standardized Exit Codes

| Code | Meaning |
| :--- | :--- |
| `0` | Success (including clean `SIGINT`/`SIGTERM` stop of continuous `run` or indefinite `poll` after flush without fatal DB error) |
| `1` | Unexpected / internal error (or standalone `poll` mid-run `--out` disk failure) |
| `2` | CLI argument, Session Manifest, Tag Mapping CSV, Batch Script, or pre-flight safety/policy validation error (incl. missing non-TTY `--yes`) |
| `3` | TCP connection, DNS/local-bind, transport, timeout, or target `Offline` failure |
| `4` | Modbus protocol exception (`0x01`–`0x0B`) or MBAP framing/protocol error |
| `5` | Write `--verify` read-back mismatch **or** `batch` `assert` / `wait_until` mismatch |
| `6` | Fatal database error (missing DB config when history is active, unreachable DB at startup without `--db-allow-offline-start`, permanent auth/schema/privilege error, or `db` subcommand failure) |
| `130` | Interrupted by `SIGINT` (`Ctrl+C`) / `SIGTERM` during finite commands (`read`, `write`, `batch`, `bench`, `db`, finite `poll --count`/`--duration`) |

### TimescaleDB Schema, History Filtering & Outage Spool

- **Embedded migrations** (`src/Ips.Modbus.Client.Persistence/Migrations/001_initial_schema.sql` via DbUp):
  - `sessions` — Session metadata (`session_id` UUIDv7, `session_name`, `started_at`, `ended_at`, `status`, `cli_version`, `host_name`, `manifest_sha256`, sanitized comment-stripped `manifest_json`).
  - `session_tags` — Session-scoped Tag definitions (includes `Access = WO` Tags for write-audit integrity).
  - `tag_samples` — TimescaleDB hypertable (1-day chunks, best-effort 7-day columnar compression) storing engineering values and `Sample Quality` (`0=Good`, `1=BadTimeout`, `2=BadDisconnected`, `3=BadModbusException`, `4=BadDecodeError`).
  - `tag_writes` — Write Audit Records keyed by client-generated UUIDv7 `write_id` for idempotent replay.
  - `v_tag_samples` — Read-only Grafana convenience view joining `tag_samples`, `sessions`, and `session_tags` with a coalesced `numeric_value` column.
  - `delete_session(UUID)` — Atomic Session deletion helper function.
- **Grafana queries**: Ready-to-use PostgreSQL/Grafana panel and variable queries (`$session_id`, `$tag_name`, single/multi-session time series, latest exact values, bad-quality annotations, and commissioning write annotations) are maintained in [GrafanaReferenceQueries.cs](tests/Ips.Modbus.Client.IntegrationTests/Infrastructure/GrafanaReferenceQueries.cs).
- **History filtering**: `enable_tag_history: false` disables `tag_samples` for that Target Server; `true` obeys each Tag's CSV `HistoryMode`. Bad-quality markers are emitted transition-only with `NULL` values and reset `OnChange` baselines so recovery logs immediately.
- **Outage resilience**:
  - While `Healthy`, samples stay strictly in memory (zero disk I/O) and flush in `UNNEST` batches.
  - During transient DB outages (`Degraded`), samples spill to bounded local NDJSON segments under `<spool_dir>/<session_id>/` (`session.json`, `samples-*.ndjson`, `writes-*.ndjson`) and replay chronologically in throttled batches once reconnected (`ON CONFLICT DO NOTHING`). Each Session folder is deleted automatically after commit.
  - On graceful shutdown (`Ctrl+C`), polling stops and remaining buffers flush within `shutdown_flush_timeout_ms` (default `5 s`) or dump to the Outage Spool. A second `Ctrl+C` aborts waiting on TimescaleDB immediately. Recover leftover folders anytime with `ipsModbusClient db replay`.

### Logging, Wire Hex Dump & OpenTelemetry Readiness

- **Console `stderr` defaults**: `Warning` on `read`, `write`, `poll`, `bench`, `validate`, `repl`; `Information` on `run`, `batch`, `db`. Precedence: `--log-level` / `--verbose` (`Debug`) > `IPS_LOG_LEVEL` > command default.
- **Rolling file logging**: Enabled via Session Manifest (`file_logging: true`) or CLI (`--file-logging`, `--log-dir` / `IPS_LOG_DIR`, `--log-file`). Supports `text` or OTel NDJSON `json` format (`--log-format`), size/count rotation (default `10 MB × 10`), and real-time mirroring of `--hex-dump` traces.
- **Mandatory redaction**: DB passwords (`--db-password`, `IPS_DB_PASSWORD`, `PGPASSWORD`, connection string `Password`/`Passfile`/`SslPassword`) and `OTEL_EXPORTER_OTLP_HEADERS` are always redacted from `stderr`, log files, `Activity` tags, and error messages.
- **Wire `--hex-dump` format**:
  ```text
  [2026-12-14T21:42:10.123Z] TX target=10.0.1.20:502 tid=0x0001 uid=1 fc=0x03 len=12: 00 01 00 00 00 06 01 03 00 64 00 02
  [2026-12-14T21:42:10.125Z] RX target=10.0.1.20:502 tid=0x0001 uid=1 fc=0x03 len=13 rtt=2.14ms: 00 01 00 00 00 07 01 03 04 42 F6 E6 66
  ```
- **BCL OpenTelemetry instrumentation** (zero `OpenTelemetry.*` package dependencies in v1; ready for additive OTLP export):
  - **Resource attributes**: `service.namespace = "ips"`, `service.name = "ipsModbusClient"`, `service.version`, `service.instance.id`.
  - **Scope**: `ActivitySource("IPS.Modbus.Client")` and `Meter("IPS.Modbus.Client")`.
  - **Spans (7)**: `modbus.poll_cycle`, `modbus.transaction`, `modbus.write`, `db.flush_batch`, `db.replay_segment`, `batch.run`, `batch.step`.
  - **Modbus metrics (6)**: `ips.modbus.client.transactions`, `ips.modbus.client.transaction.duration`, `ips.modbus.client.retries`, `ips.modbus.client.reconnects`, `ips.modbus.client.poll.overruns`, `ips.modbus.client.connections.online`.
  - **DB & Outage Spool metrics (8)**: `ips.db.samples.written`, `ips.db.samples.buffered`, `ips.db.spool.bytes`, `ips.db.samples.dropped`, `ips.db.outage.active`, `ips.db.reconnect.attempts`, `ips.db.replay.active`, `ips.db.writes.audited`.

---

## 6. Developer Guide

### Prerequisites

- **`.NET 8.0 SDK`** (`8.0.100+`, configured in [global.json](global.json) with `rollForward: latestMajor`).
- **Docker / Docker Compose** *(optional)*: Only needed to run the local TimescaleDB + pgAdmin stack for manual testing or opt-in live integration tests.

### Repository & Solution Layout

Root solution: [IpsModbusClient.sln](IpsModbusClient.sln)

| Project | Purpose |
| :--- | :--- |
| `src/Ips.Modbus.Protocol` | Zero-dependency Modbus protocol codec, MBAP TCP framing, `IModbusTransport`, `IModbusClient`, wire codecs, and diagnostics seams. |
| `src/Ips.Modbus.Client.Core` | Domain models, `UuidV7`, RFC 4180 Tag Mapping CSV parser, Session Manifest & Batch Script loaders/validators, scaling, coalescing, poller, `bench`, observability, rolling file logger, and persistence interfaces. |
| `src/Ips.Modbus.Client.Persistence` | `Npgsql` `UNNEST` writer, embedded DbUp migrations (`001_initial_schema.sql`), `DatabaseConfigResolver`, error classifier, NDJSON Outage Spool, and replay service. |
| `src/Ips.Modbus.Client.Cli` | Composition root (`AssemblyName = ipsModbusClient`), `System.CommandLine` subcommands, output writers, interactive `repl` & modal `run -i` (`PrettyPrompt` / `TextReader`). |
| `tests/Ips.Modbus.TestSupport` | Shared deterministic in-memory duplex-pipe Modbus TCP server, fake repositories/spools, scripted REPL reader, and `Activity`/`Meter` collectors. |
| `tests/Ips.Modbus.Protocol.Tests` | Offline unit tests for PDU codec, framing, client writes, and socket connector. |
| `tests/Ips.Modbus.Client.Core.Tests` | Offline unit tests for CSV/manifest/batch loading, scaling, coalescing, polling, `bench`, logging, and redaction. |
| `tests/Ips.Modbus.Client.Persistence.Tests` | Offline unit tests for config resolution, error classification, DbUp script loading, spool, replay, writer resilience, and architecture DAG checks. |
| `tests/Ips.Modbus.Client.Cli.Tests` | Offline CLI tests for all subcommands, output formats, safety guardrails, and interactive sessions. |
| `tests/Ips.Modbus.Client.IntegrationTests` | Opt-in live TimescaleDB persistence, Grafana SQL, and loopback TCP end-to-end tests. |

Key root files: [Directory.Build.props](Directory.Build.props), [Directory.Packages.props](Directory.Packages.props), [.editorconfig](.editorconfig), [docker-compose.yml](docker-compose.yml), [.env.example](.env.example), [integration.runsettings](integration.runsettings), [samples/](samples/).

### Building

```bash
dotnet build IpsModbusClient.sln -c Release
```

MSBuild defaults in [Directory.Build.props](Directory.Build.props) enforce:
- `net8.0`, `LangVersion=12`, `Nullable=enable`, `TreatWarningsAsErrors=true`, `AnalysisLevel=latest-recommended`, `EnforceCodeStyleInBuild=true`, `Deterministic=true`, and `NuGetAuditMode=all`.
- Central Package Management in [Directory.Packages.props](Directory.Packages.props).
- Automatic embedding of the short git commit SHA into `InformationalVersion` (e.g., `0.1.0+54f7e39`), with version override via `-p:Version=x.y.z`.

### Running Tests

#### Offline Unit Tests (Default)

Runs all four unit test suites with zero external simulators, zero real network sockets, and zero Docker services:

```bash
dotnet test IpsModbusClient.sln -c Release --no-build
```

Collect code coverage (informational):

```bash
dotnet test IpsModbusClient.sln -c Release --collect:"XPlat Code Coverage"
```

#### Local TimescaleDB + pgAdmin (Optional)

Start the minimal dev stack defined in [docker-compose.yml](docker-compose.yml) (TimescaleDB on port `5432`, pgAdmin on `http://localhost:5050`):

```bash
cp .env.example .env   # optional local overrides (gitignored)
docker compose up -d
```

No manual SQL init script is needed; embedded DbUp migrations are the sole schema source of truth.

#### Opt-In Live Integration Tests

Plain `dotnet test` automatically skips live tests. Enable them using [integration.runsettings](integration.runsettings) (which sets `RUN_INTEGRATION_TESTS=true`):

```bash
# Run full suite including live integration tests
dotnet test IpsModbusClient.sln -c Release --settings integration.runsettings

# Run integration tests only
dotnet test IpsModbusClient.sln -c Release --settings integration.runsettings --filter "Category=Integration"
```

Integration test configuration resolves in order: (1) process environment / `integration.runsettings`, (2) gitignored `.env`, (3) tracked [.env.example](.env.example). By default `KEEP_TEST_DATA=false` cleans up test Sessions automatically via `delete_session(UUID)`.

### Publishing Self-Contained Single-File Executables

The CLI project configures `SelfContained=true`, `PublishSingleFile=true`, `EnableCompressionInSingleFile=true`, `IncludeNativeLibrariesForSelfExtract=true`, `PublishTrimmed=false`, and `PublishReadyToRun=false` when a Runtime Identifier (`-r`) is supplied:

```bash
# Linux (linux-x64)
dotnet publish src/Ips.Modbus.Client.Cli -c Release -r linux-x64 -o publish/linux-x64

# Windows (win-x64)
dotnet publish src/Ips.Modbus.Client.Cli -c Release -r win-x64 -o publish/win-x64
```

Post-publish smoke checks (adjust path/extension on Windows):

```bash
./publish/linux-x64/ipsModbusClient --version
./publish/linux-x64/ipsModbusClient --help
./publish/linux-x64/ipsModbusClient validate --manifest samples/session_manifest.jsonc
```

### Architecture & Reference Docs

- Domain vocabulary: [GLOSSARY.md](GLOSSARY.md)
- Specification: [.scratch/ips-modbus-client/spec.md](.scratch/ips-modbus-client/spec.md)
- ADRs:
  - [ADR 0001 — TimescaleDB Hypertable Schema and Deletion](docs/adr/0001-timescaledb-hypertable-schema-and-deletion.md)
  - [ADR 0002 — Custom .NET 8 Modbus TCP Stack](docs/adr/0002-custom-dotnet-modbus-tcp-stack.md)
  - [ADR 0003 — Hybrid Memory and NDJSON Disk Spool](docs/adr/0003-hybrid-memory-and-ndjson-disk-spool.md)
- Sample inputs: [samples/session_manifest.jsonc](samples/session_manifest.jsonc), [samples/tag_mapping.csv](samples/tag_mapping.csv)

---

## 7. Acronyms

| Acronym | Definition |
| :--- | :--- |
| `ADR` | Architecture Decision Record |
| `ANSI` | American National Standards Institute (terminal escape sequences for color and formatting) |
| `BCL` | Base Class Library (.NET standard library) |
| `BOM` | Byte Order Mark (optional UTF-8 file prefix) |
| `CI` | Continuous Integration |
| `CLI` | Command-Line Interface |
| `CRLF` / `LF` | Carriage Return + Line Feed / Line Feed (line ending formats) |
| `CSV` | Comma-Separated Values |
| `DAG` | Directed Acyclic Graph (acyclic project dependency graph) |
| `DB` | Database |
| `DI` | Discrete Input (Modbus read-only 1-bit area) |
| `DNS` | Domain Name System |
| `FAT` | Factory Acceptance Test |
| `FC` | Function Code (Modbus operation code, e.g., `0x03`, `0x16`) |
| `HR` | Holding Register (Modbus read/write 16-bit register area) |
| `I/O` | Input/Output |
| `IEEE` | Institute of Electrical and Electronics Engineers (e.g., IEEE 754 floating-point standard) |
| `IP` / `IPv4` / `IPv6` | Internet Protocol (versions 4 and 6) |
| `IPS` | Industrial Protocol Suite |
| `IR` | Input Register (Modbus read-only 16-bit register area) |
| `ISO` | International Organization for Standardization (e.g., ISO-8601 timestamps) |
| `JSON` / `JSONC` | JavaScript Object Notation / JSON with Comments |
| `LSB` | Least Significant Bit (bit `0` = `0x0001`) |
| `MBAP` | Modbus Application Protocol (7-byte Modbus TCP header) |
| `mTLS` | Mutual Transport Layer Security |
| `NaN` | Not a Number (IEEE 754 floating-point value) |
| `NDJSON` | Newline-Delimited JSON (one JSON object per line) |
| `OTel` | OpenTelemetry |
| `OTLP` | OpenTelemetry Protocol |
| `PDU` | Protocol Data Unit (transport-independent Modbus function code + data payload) |
| `PLC` | Programmable Logic Controller |
| `REPL` | Read-Eval-Print Loop (interactive command shell) |
| `RFC` | Request for Comments (standard specification, e.g., RFC 4180 CSV, RFC 8259 JSON) |
| `RO` / `RW` / `WO` | Read-Only / Read-Write / Write-Only (Tag access modes) |
| `RS-485` | Recommended Standard 485 (differential serial bus used with Modbus RTU) |
| `RTT` | Round-Trip Time (wire transaction latency) |
| `RTU` | Remote Terminal Unit (Modbus serial binary framing) |
| `RX` / `TX` | Receive / Transmit (wire packet directions) |
| `SDK` | Software Development Kit |
| `SHA-256` | Secure Hash Algorithm 256-bit |
| `SIGINT` / `SIGTERM` | Interrupt Signal (`Ctrl+C`) / Termination Signal |
| `SQL` | Structured Query Language |
| `SSL` | Secure Sockets Layer (PostgreSQL `ssl_mode` parameter name for TLS connections) |
| `stderr` / `stdin` / `stdout` | Standard Error / Standard Input / Standard Output |
| `TCP` | Transmission Control Protocol |
| `TLS` | Transport Layer Security |
| `TTY` | Teletypewriter (interactive terminal) |
| `UDP` | User Datagram Protocol |
| `UTC` | Coordinated Universal Time |
| `UTF-8` | 8-bit Unicode Transformation Format |
| `UUID` / `UUIDv7` | Universally Unique Identifier (version 7, time-ordered) |
