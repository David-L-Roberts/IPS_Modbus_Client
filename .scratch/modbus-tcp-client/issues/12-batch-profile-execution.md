# Design Batch / Script execution mode for device profile operations

Type: grilling
Status: resolved
Blocked by: 04, 09, 10

## Question

Building on [Define Tag Mapping CSV schema, addressing, scaling, and validation](04-tag-mapping-csv-and-addressing.md), [Define CLI taxonomy, output contracts, diagnostics, and bench mode](09-cli-taxonomy-output-diagnostics-and-bench.md), and [Design Interactive REPL, live interactive writes, and safety guardrails](10-interactive-repl-writes-and-safety.md), specify batch/script execution for CI and device commissioning:

- Input file format (dedicated batch/profile JSONC schema referencing Tag names or raw addresses, and how it composes with `session_manifest.jsonc` / Tag Mapping CSVs).
- Supported operations: bulk reads/assertions, writes (respecting `--read-only`, `--verify`, and `--yes`/`--force`), inter-step delays, error policy (`stop-on-error` vs `continue-on-error`), dry-run validation, and structured summary output/exit codes.

## Answer

Resolved through grilling rounds 1–3; **Batch Script** added to [GLOSSARY.md](../../../GLOSSARY.md), and minor cross-reference notes added to [Define CLI taxonomy, output contracts, diagnostics, and bench mode](09-cli-taxonomy-output-diagnostics-and-bench.md) and [Design logging, diagnostics, and OpenTelemetry readiness](11-observability-logging-and-otel.md) (no ADR required).

### 1. Input Artifact, Mandatory Session Manifest, and CLI Surface
- **Dedicated Batch Script artifact**: `ipsModbusClient batch` consumes a dedicated strict `snake_case` JSONC file (`schema_version == "1.0"`, `ReadCommentHandling = JsonCommentHandling.Skip`, `AllowTrailingCommas = true`, `JsonUnmappedMemberHandling.Disallow`; extension-agnostic at runtime, canonically `.jsonc`) canonically termed a **Batch Script** in [GLOSSARY.md](../../../GLOSSARY.md), kept separate from `session_manifest.jsonc`.
- **Session Manifest always required**: `batch` has no standalone/manifest-less mode. A `session_manifest.jsonc` path must be supplied via `"manifest"` in the Batch Script JSONC (resolved relative to the Batch Script's parent directory) and/or CLI `--manifest <path>` (CLI overrides JSONC; omitting both fails validation with exit code `2`).
- **CLI invocations**:
  - `ipsModbusClient batch <batch-file> [--manifest <path>] [--yes|-y|--force] [--verify] [--continue-on-error] [--dry-run] [--no-db] [--out <path>] [--out-format <csv|ndjson>] [--out-overwrite] [--poll-out <path>] [--poll-out-format <csv|ndjson>] [--poll-out-overwrite]` (plus global flags `--read-only`, `--format`, `--verbose`/`--log-level`, `--hex-dump`, `--no-color`, `--file-logging`/`--log-*`, and DB flags from [Design TimescaleDB schema, Session lifecycle, and history filtering](05-timescaledb-schema-session-and-history.md) and [Design database outage resilience, buffering, and replay](08-database-outage-resilience-and-buffering.md)).
  - `ipsModbusClient validate --batch <batch-file> [--manifest <path>]`: offline zero-network collect-all validation of the Batch Script together with its referenced Session Manifest and enabled Tag Mapping CSVs (parity with `validate --manifest <path>`).

### 2. Batch Script JSON Schema and 7 Declarative Step Operations
- **Strictly declarative boundary**: No variables, templating, expressions, conditionals, or loops in v1 (complex control flow belongs in external scripts consuming `--format json`/`ndjson`).
- **Top-level schema**:
  - `schema_version` (required `"1.0"`)
  - `name` (optional trimmed string; defaults to batch filename stem)
  - `description` (optional string)
  - `manifest` (optional relative/absolute path string if CLI `--manifest` is supplied)
  - `on_error` (optional `"stop"` default | `"continue"`)
  - `verify_writes` (optional bool, default `false`)
  - `poll_on_start` (optional bool, default `false`; when `true`, starts coalesced background polling on all enabled Target Servers before Step 1)
  - `steps` (required non-empty array, `>= 1` step)
- **Common step fields**: optional `name` (defaults to `step_<1-based-index>`), required `op` (`read` | `write` | `assert` | `wait_until` | `delay` | `start_polling` | `stop_polling`), optional `on_error` (`stop` | `continue`, overriding the batch default for that step).
- **Target routing**:
  - Mapped-Tag steps auto-route to the owning enabled Target Server via `"tag"` (or `"tags"` / `"all_tags"` on `read`).
  - Raw-address steps (`"address"` in Ticket 04's `HR:`/`IR:`/`COIL:`/`DI:` syntax or `"fc"` + `"addr"`, plus optional `"count"`, `"data_type"` default `uint16`, `"endianness"` default `ABCD`, `"scale_multiplier"` default `1.0`, `"scale_offset"` default `0.0`) require `"target": "<TargetServerName>"` — defaulting to the sole enabled Target Server only when the manifest has exactly one enabled Target Server.
  - Referencing an unknown or `enabled: false` Target Server fails pre-flight validation with exit code `2`.
- **Supported operations (7)**:
  1. **`read`**: Single mapped `"tag"`, explicit `"tags": ["<TagName>", ...]` (coalesced per Target Server), `"all_tags": true` (optional `"target"` filter; defaults to all enabled Target Servers, coalesced per Target Server, skipping `WO` Tags), or a raw Modbus address/count.
  2. **`write`**: Mapped `"tag"` + `"value"` (engineering units by default; `"raw": true` bypasses scaling), or raw address + `"value"` / `"values": [...]` / `"and_mask"` + `"or_mask"` (FC `0x16`). Optional `"verify"` (defaults to batch `verify_writes` / CLI `--verify`), `"verify_delay_ms"` (`>= 0`, default `0`), `"verify_retries"` (`>= 0`, default `0`), and `"force_multiple_writes"`.
  3. **`assert`**: Single mapped Tag or raw address + `"condition"` (`eq`, `ne`, `gt`, `gte`, `lt`, `lte`, `range`), `"expected"` (for `eq`/`ne`/`gt`/`gte`/`lt`/`lte`) or inclusive `"min"` & `"max"` (for `range`), and optional `"tolerance"` (`>= 0`, allowed only on numeric `eq`/`ne`, meaning `|actual - expected| <= tolerance`; rejected on `BOOL`/`HEX16`/`HEX32` or non-`eq`/`ne` conditions). A decoded `NaN` evaluates `false` for `eq`/`gt`/`gte`/`lt`/`lte`/`range` and `true` for `ne`, failing cleanly with `actual: "NaN"`.
  4. **`wait_until`**: Same single-target + condition fields as `assert`, plus required `"timeout_ms"` (`>= 1`) and optional `"interval_ms"` (`>= 1`; defaults to `250 ms` in on-demand mode, or subscribes to the background poller when omitted and the Tag's Target Server is actively polling).
  5. **`delay`**: Required `"duration_ms"` (`>= 0`), driven by `TimeProvider` so unit tests execute instantaneously.
  6. **`start_polling`**: Starts the manifest's standard coalesced background polling loops (honoring each enabled Target Server's `poll_period_ms`, `PollMultiplier`, and `HistoryMode` from [Design Connection lifecycle, coalescing, and multi-server polling](07-connection-polling-and-coalescing.md)). Accepts optional `"target"` (string) or `"targets"` (array); omitting both starts all enabled Target Servers (skipping any Target Server with zero readable `RO`/`RW` Tags, matching `run`). Calling `start_polling` on an already-polling Target Server is a safe no-op with a `Warning` log.
  7. **`stop_polling`**: Cleanly stops background polling on `"target"` / `"targets"` (or all active pollers when omitted), awaiting any in-flight poll cycle before advancing. Calling `stop_polling` when not polling is a safe no-op. Any pollers still running at batch completion (success, `stop-on-error`, or `SIGINT`/`SIGTERM`) are stopped automatically before emitting the final summary and flushing DB/Outage Spool.

### 3. Operational Safety, Pre-Flight Validation, Confirmation, and `--dry-run`
- **Collect-all upfront pre-flight policy gate**: Before opening any TCP or DB connection or executing Step 1, validate the entire Batch Script, Session Manifest, enabled Tag Mapping CSVs, and every step against global `--read-only`, Target Server `read_only: true`, CSV `Access` (`RO`/`WO`), `WO + verify`, and inverse-scaling/range bounds. Any violation aborts the entire batch with exit code `2` regardless of `--continue-on-error`, preventing half-applied device profiles.
- **Single upfront confirmation for write batches**: If the Batch Script contains one or more `write` steps and `--yes`/`-y`/`--force` is not supplied, print a concise summary of all planned writes (count, Target Servers, Tags/addresses, function codes, engineering values, raw wire hex) to `stderr` and prompt **once** (`Execute N write(s)? [y/N]`). If `stdin` is redirected (non-TTY) without `--yes`/`-y`/`--force`, fail fast with exit code `2` before Step 1. Batches with zero `write` steps never prompt.
- **`--verify` precedence**: Defaults to `false`; per-step `"verify"` overrides batch `"verify_writes"`, and CLI `--verify` forces read-back verification (`true`) on every write step (rejecting any `WO` Tag write at pre-flight with exit code `2`).
- **Offline `--dry-run`**: Performs full collect-all validation and policy checks with zero TCP or DB connections, outputs the resolved execution plan (steps, targets, resolved addresses, function codes, encoded write hex, delays, polling controls) in the chosen `--format` (`table`/`json`), and exits `0` (valid) or `2` (invalid).

### 4. Execution Order, Background Polling Multiplexing, Error Policy, and Signals
- **Sequential execution & persistent Connections**: Steps execute strictly sequentially (`1..N`) over persistent reused `Connection`s (honoring `connect_timeout_ms`, `poll_timeout_ms`, `poll_retries`, `inter_frame_delay_ms`, `share_connection`, and `client_ip`/`client_port`).
- **Two-priority gate multiplexing**: While background polling is active (`poll_on_start: true` or `start_polling`), explicit `write` (atomically paired with immediate `--verify`) and explicit `read`/`assert`/on-demand `wait_until` steps run through each `Connection`'s **`High`-priority gate** (matching `run -i`), interleaving cleanly with `Normal`-priority coalesced poll blocks while respecting `inter_frame_delay_ms`.
- **`wait_until` subscriber vs. on-demand mode & error rules**:
  - When targeting a mapped Tag whose Target Server is actively background-polled and `"interval_ms"` is omitted: evaluate incoming background poll updates directly (zero extra wire traffic).
  - Otherwise (explicit `"interval_ms"`, Target Server not polling, or raw address): issue on-demand `High`-priority reads every `interval_ms` (default `250 ms` via `TimeProvider`).
  - When a read succeeds and the condition is `false`, keep waiting until `timeout_ms` expires (failing with assertion mismatch, exit code `5`). If an on-demand read encounters a comms error or transient exception (`0x06`/`0x0B`), apply normal `poll_retries`; if retries exhaust or a non-retryable Modbus exception (`0x01`–`0x04`, etc.) occurs, **fail the step immediately** with exit code `3` or `4` rather than masking a broken link or bad address behind `timeout_ms`.
- **Background poller fault isolation**: Background poller comms drops / `Offline` transitions behave identically to `run` (log to `stderr`/`.log`, emit transition-only Bad-quality markers to TimescaleDB, auto-reconnect on `reconnect_delay_ms`) and do **not** trigger `batch` `on_error` — only explicit batch step failures trigger `on_error` and non-zero exit codes.
- **Error policy (`stop` vs `continue`) & reconnects**:
  - Defaults to `stop-on-error` (halt immediately on the first failed step, marking remaining steps `skipped`). CLI `--continue-on-error` overrides JSON `"on_error"`; per-step `"on_error"` overrides batch policy for that step.
  - Under `continue`, if step `k` drops a Connection after exhausting `poll_retries` and step `k+1` targets that same Target Server (when not background-polling), attempt a fresh TCP connect immediately (bounded by `connect_timeout_ms`, without sleeping `reconnect_delay_ms`).
- **`SIGINT` / `SIGTERM` mid-batch**: Cancel the active step/delay immediately, stop any active background pollers, mark remaining steps `skipped`, emit the partial summary to `stdout`/`--out`, flush DB/Outage Spool (`5 s` timeout), mark `sessions.status = 'failed'`, and exit **`130`**.

### 5. TimescaleDB Persistence and `--no-db` Override
- **Automatic activation**: Automatically connects to TimescaleDB whenever the referenced `session_manifest.jsonc` activates DB logging under [Design TimescaleDB schema, Session lifecycle, and history filtering](05-timescaledb-schema-session-and-history.md)'s rule (at least one enabled Target Server has `enable_tag_history: true` with at least one Tag whose `HistoryMode != None`), unless `--no-db` is supplied on the CLI. Reuses the full Ticket 05 & 08 DB pipeline (4-tier config precedence, DbUp auto-migrations, `--db-allow-offline-start`, bounded buffers + Outage Spool, `5 s` graceful shutdown flush).
- **Session & Write Audit**: Creates a new `Session` in `sessions` (`status = 'completed'` on exit `0`, `'failed'` on non-zero exit/interrupt) and registers all enabled Target Servers' Tags (including `WO`) in `session_tags`. Records every executed mapped-Tag `write` step in `tag_writes` (across all enabled Target Servers).
- **Tag Samples (`tag_samples`)**:
  - Active background polling records `tag_samples` using each Tag's standard CSV `HistoryMode` (`OnChange` deadband/min/max, `EveryPoll`, `None`), identical to `run`.
  - Explicit mapped-Tag `read` steps (including `tags`/`all_tags`), final `assert` reads, and final on-demand `wait_until` reads on Target Servers with `enable_tag_history: true` and `HistoryMode != None` write their checkpoint sample (or Bad-quality marker on failure) directly to `tag_samples` (bypassing `OnChange` deadband/min-sample-time). Subscriber-mode `wait_until` relies on the sample already written by the background poller (avoiding duplicate `(session_id, tag_id, time)` rows).
- **Raw-address steps when DB is active**: Permitted; logged to `stderr`/`.log`/batch output only without inserting into `tag_samples` or `tag_writes` (preserving `tag_writes`'s FK to `session_tags` unchanged).
- **`--no-db` override**: Disables DB connection cleanly for CI/offline runs against production manifests while still allowing `start_polling`/`stop_polling`, cached `wait_until` subscriptions, and optional `--poll-out`.

### 6. Output Contracts, Exit Codes, and Observability
- **Output isolation**: `stdout` and `--out` are dedicated strictly to the batch step report & summary (never interleaved with background poll rows). Background poll samples stream to TimescaleDB (when active) and optionally to a separate **`--poll-out <path>`** stream file (same `.csv`/`.ndjson`, `--poll-out-format`, append-by-default / `--poll-out-overwrite` semantics as `--out`).
- **Formats**:
  - `--format table` (default): Compact per-step progress rows as steps complete (`Step`, `Name`, `Op`, `Target/Tag`, `Status`, `Duration`, `Detail`), followed by a final summary block (passed/failed/skipped counts, total duration, `session_id` if DB active).
  - `--format json`: Single `snake_case` JSON summary envelope at completion (`schema_version`, `batch_name`, `manifest`, `session_id`, `dry_run`, `started_at`, `ended_at`, `duration_ms`, `on_error`, `succeeded`, `exit_code`, `counts: { total, passed, failed, skipped }`, `steps: [...]`).
  - `--format ndjson`: Streams one flushed JSON object per completed step (expanding bulk `read` items inside its `items` array), followed by a final `"record_type": "summary"` line.
  - `--format csv` & `--out`: Flat RFC 4180 CSV rows (`step_index,step_name,op,target,tag,address,status,duration_ms,value,raw_hex,units,expected,verified,error_category,error`, expanding multi-Tag bulk `read` steps to one row per Tag).
- **Exit codes**:
  - Broaden exit code **`5`** in [Define CLI taxonomy, output contracts, diagnostics, and bench mode](09-cli-taxonomy-output-diagnostics-and-bench.md) to *"Write `--verify` read-back or `batch` assertion/`wait_until` mismatch"* (preserving the compact `0`–`6`/`130` table).
  - Under `--continue-on-error` with multiple failures of different categories, return the **first non-zero failure's exit code** (while reporting every step's exact `error_category` and `error` in the summary).
- **Observability**:
  - Default console `stderr` log level on `batch` to **`Information`** (matching `run` and `db` for lifecycle/polling/DB milestones).
  - Add `Internal` `Activity` spans **`batch.run`** → **`batch.step`** parenting `modbus.transaction` / `modbus.write` spans (background polling emits `modbus.poll_cycle` spans under `batch.run`).
