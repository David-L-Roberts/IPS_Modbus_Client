# Define Tag Mapping CSV schema, addressing, scaling, and validation

Type: grilling
Status: open

## Question

Resolve every detail of the Tag Mapping CSV contract and wire-to-engineering conversions, cross-checking [userPrompt.md](../../../docs/refs/projectInitDef/userPrompt.md) against [Modbus IO List-EMS3000-3x4x_Filt.csv](../../../docs/refs/projectInitDef/Modbus%20IO%20List-EMS3000-3x4x_Filt.csv):

- Exact schema & validation for all 15 columns: handling literal `NA` placeholders, `/` or `\` or empty `Units`, optional `Endianness` default (`ABCD`), duplicate `TagName` rules (with and without `tag_prefix`), multi-protocol CSV filtering (and erroring when zero rows match the Target Server's protocol), and fail-fast vs collect-all validation errors.
- Bit-level addressing (`HR:10.1`, and whether `IR:10.1` is valid): bit index convention (0–15 LSB-first vs MSB-first), and how writes to register bits work (FC `0x16` Mask Write Register vs read-modify-write FC03+FC06/FC10 vs read-only). Also reconcile FC `0x16` referenced under `--read-only` against the Core Function Codes table.
- `DataType` edge cases: `BOOL` on registers vs coils/DIs, `HEX16`/`HEX32` scaling/formatting/write input rules, 64-bit (`INT64`/`UINT64`/`FLOAT64`) register counts and endianness byte mapping.
- Linear scaling $y = mx + c$ on reads and inverse scaling $x = (y - c)/m$ on writes: rounding, range/overflow errors, `m == 0` rejection, and clarifying whether `ScaleOffset` applies to write commands/setpoints (noting `ScaleOffset=1` on RW rows in the sample CSV).
- `HistoryMinSampleTimeMs` on `EveryPoll` rows (present as `50` in the sample CSV while `userPrompt.md` notes it applies to `OnChange`).
