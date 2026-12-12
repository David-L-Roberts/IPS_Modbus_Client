# Define Tag Mapping CSV schema, addressing, scaling, and validation

Type: grilling
Status: resolved

## Question

Resolve every detail of the Tag Mapping CSV contract and wire-to-engineering conversions, cross-checking [userPrompt.md](../../../docs/refs/projectInitDef/userPrompt.md) against [Modbus IO List-EMS3000-3x4x_Filt.csv](../../../docs/refs/projectInitDef/Modbus%20IO%20List-EMS3000-3x4x_Filt.csv):

- Exact schema & validation for all 15 columns: handling literal `NA` placeholders, `/` or `\` or empty `Units`, optional `Endianness` default (`ABCD`), duplicate `TagName` rules (with and without `tag_prefix`), multi-protocol CSV filtering (and erroring when zero rows match the Target Server's protocol), and fail-fast vs collect-all validation errors.
- Bit-level addressing (`HR:10.1`, and whether `IR:10.1` is valid): bit index convention (0–15 LSB-first vs MSB-first), and how writes to register bits work (FC `0x16` Mask Write Register vs read-modify-write FC03+FC06/FC10 vs read-only). Also reconcile FC `0x16` referenced under `--read-only` against the Core Function Codes table.
- `DataType` edge cases: `BOOL` on registers vs coils/DIs, `HEX16`/`HEX32` scaling/formatting/write input rules, 64-bit (`INT64`/`UINT64`/`FLOAT64`) register counts and endianness byte mapping.
- Linear scaling $y = mx + c$ on reads and inverse scaling $x = (y - c)/m$ on writes: rounding, range/overflow errors, `m == 0` rejection, and clarifying whether `ScaleOffset` applies to write commands/setpoints (noting `ScaleOffset=1` on RW rows in the sample CSV).
- `HistoryMinSampleTimeMs` on `EveryPoll` rows (present as `50` in the sample CSV while `userPrompt.md` notes it applies to `OnChange`).

## Answer

Resolved through grilling rounds 1–2; vocabulary updated in [GLOSSARY.md](../../../GLOSSARY.md) (no ADR needed).

### 1. CSV Format, Headers, and Hygiene
- **Parser contract**: RFC 4180 CSV, UTF-8 with optional BOM, `CRLF` and `LF` line endings. Skip completely blank lines. Trim leading/trailing whitespace on headers and all non-`Description` cells. Parse all numeric fields using `CultureInfo.InvariantCulture` (`.` decimal separator across Windows and Linux).
- **Columns**: Match the 15 required columns by header name (order-independent): `Protocol`, `Address`, `TagName`, `Access`, `DataType`, `Endianness`, `ScaleMultiplier`, `ScaleOffset`, `Units`, `PollMultiplier`, `HistoryMode`, `HistoryDeadband`, `HistoryMinSampleTimeMs`, `HistoryMaxSampleTimeMs`, `Description`. Reject missing required headers or unknown extra headers.
- **Case sensitivity**: Parse enum and keyword tokens (`Protocol`, address area prefix, `Access`, `DataType`, `Endianness`, `HistoryMode`, `NA`) case-insensitively.
- **Validation mode**: Collect **all** row/column validation errors across the file (reporting file path, 1-based line number, column name, and offending value) before failing startup.

### 2. Column Defaults, Filtering, and Uniqueness
- **`Protocol`**: Validate every row's `Protocol` value against the known protocol enum (`ModbusTCP`, `ModbusRTU`, `ModbusUDP`) so typos fail validation rather than silently vanishing. Filter to rows matching the Target Server's `protocol` (erroring if zero matching rows remain). Protocol-specific column validation (`Address`, `DataType`, scaling, etc.) applies to protocol-matched rows.
- **`TagName` (Base Tag Name) & `tag_prefix` (Tag Name)**:
  - `Base Tag Name` is required, trimmed, forbids internal whitespace and control characters, and must be **case-insensitively unique across the entire CSV file regardless of `Protocol`**.
  - `tag_prefix` also forbids internal whitespace and control characters. Effective **Tag Name** (`tag_prefix + Base Tag Name`) must be case-insensitively unique across all enabled Target Servers in a Session Manifest.
- **`Address`**: 0-based `<Area>:<Offset>[.<Bit>]` (`HR`, `IR`, `COIL`, `DI`), `Offset` in `0..65535`, with `startAddress + registerCount <= 65536` (no wrap-around). Multiple Tags may map to the same or overlapping register addresses (e.g., multiple bit Tags on one register, or a whole status word plus bit Tags).
- **Defaults for blank or `NA`**: `Access` → `RO`; `Endianness` → `ABCD`; `ScaleMultiplier` → `1.0`; `ScaleOffset` → `0.0`; `PollMultiplier` → `1` (integer `>= 1`); `HistoryMode` → `OnChange`; `HistoryDeadband` / `HistoryMinSampleTimeMs` / `HistoryMaxSampleTimeMs` → `null` (unset).
- **`Access`**: `RO`, `RW`, or `WO`. Reject `RW` and `WO` on inherently read-only Modbus areas (`IR`, `DI`).
- **`Units`**: Optional; normalize `/`, `\`, `NA`, and blank to unitless (`null`/empty).
- **`Description`**: Optional free-form string.

### 3. Bit-Level Addressing and FC `0x16`
- Support `.bit` (`0`–`15`, **LSB-first**: bit `0` = `0x0001`, bit `15` = `0x8000`) on **both** `HR:<addr>.<bit>` and `IR:<addr>.<bit>`; disallow `.bit` on `COIL` and `DI`.
- Bit-addressed Tags require `DataType = BOOL` and reject byte-swapped endianness (`BADC`, `DCBA`), allowing only blank/`NA`/`ABCD`/`CDAB` so reads and writes always agree on wire bit positions `0..15`.
- Add **FC `0x16` (Mask Write Register)** to the Core Function Codes (reconciling `--read-only`, which already blocks `0x16`).
- Writes to writable Holding Register bit Tags (`HR:<addr>.<bit>` with `RW`/`WO`) use atomic **FC `0x16`** with `And_Mask = (ushort)~(1 << bit)` and `Or_Mask = value ? (ushort)(1 << bit) : (ushort)0x0000`. No silent read-modify-write fallback; `force_multiple_writes` (`FC0F`/`FC10`) does **not** override FC `0x16`.

### 4. `DataType` Rules and 64-Bit Endianness
- **`COIL` / `DI`**: Require `DataType = BOOL`; `Endianness` is ignored.
- **Whole-register `BOOL`**: Allowed on 16-bit registers (`HR:<addr>`, `IR:<addr>` without `.bit`): decodes `0` → `false` and non-zero → `true`; encodes `false` → `0` and `true` → `1` on writes.
- **`HEX16` (1 reg) / `HEX32` (2 regs)**: Respect `Endianness`, reject non-identity scaling (`ScaleMultiplier != 1` or `ScaleOffset != 0`), format as uppercase zero-padded hex (`0x00FF` / `0x0000ABCD`), and accept hex (`0x...`) or unsigned integer inputs on writes.
- **64-bit (`INT64`, `UINT64`, `FLOAT64`, 4 regs)**: Follow the 4-register wire-to-Big-Endian byte mapping in [userPrompt.md](../../../docs/refs/projectInitDef/userPrompt.md#L225-L230):
  - `ABCD`: `[B0, B1, B2, B3, B4, B5, B6, B7]`
  - `CDAB`: `[B6, B7, B4, B5, B2, B3, B0, B1]`
  - `BADC`: `[B1, B0, B3, B2, B5, B4, B7, B6]`
  - `DCBA`: `[B7, B6, B5, B4, B3, B2, B1, B0]`

### 5. Linear Scaling ($y = mx + c$) on Reads and Writes
- Applies uniformly to all numeric Tags on reads ($y = mx + c$) and inversely on writes ($x = (y - c)/m$), including `RW`/`WO` commands and setpoints (`ScaleOffset = 1` on `HR` rows in the sample EMS3000 CSV is vendor-sheet noise, not a special write rule).
- Reject `ScaleMultiplier == 0` or non-finite values (`NaN`/`Infinity`) at CSV load time. Reject non-identity scaling (`m != 1` or `c != 0`) on `BOOL`, `HEX16`, and `HEX32`.
- **Precision**:
  - When `m == 1` and `c == 0` (identity scaling), bypass scaling arithmetic completely so `INT64`/`UINT64` retain full 64-bit integer precision and `FLOAT32`/`FLOAT64` retain exact IEEE 754 values.
  - When non-identity scaling is configured, integer-backed Tags (`INT16`..`UINT64`) compute scaling and inverse scaling in `.NET` `decimal` (lossless across 64-bit integers and free of binary float drift on multipliers like `0.1`/`0.001`), while `FLOAT32`/`FLOAT64` compute in `double`.
- **Write rounding & bounds**: For integer types (`INT16`..`UINT64`), round $x = (y - c)/m$ using `MidpointRounding.AwayFromZero` and fail validation before transmitting if $x$ is non-finite or overflows the target type's range (same non-finite/overflow check for `FLOAT32`/`FLOAT64`).

### 6. History Threshold Rules (CSV Contract)
- `HistoryDeadband`, `HistoryMinSampleTimeMs`, and `HistoryMaxSampleTimeMs` apply at runtime **only when `HistoryMode = OnChange`**.
- When `HistoryMode` is `EveryPoll` or `None`, non-`NA` values in all three threshold columns are **allowed and ignored at runtime** (so engineers can switch Tags between `OnChange`, `EveryPoll`, and `None` without reconfiguring thresholds), while still being validated at CSV load time (`>= 0`, finite, and `HistoryMinSampleTimeMs <= HistoryMaxSampleTimeMs` when both are set).
- `HistoryDeadband` is evaluated in **scaled engineering units**: `0` or `NA` triggers on any change (`current != lastLogged`); `deadband > 0` triggers when `|current - lastLogged| >= deadband`.
