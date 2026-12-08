# Design Batch / Script execution mode for device profile operations

Type: grilling
Status: open
Blocked by: 04, 09, 10

## Question

Building on [Define Tag Mapping CSV schema, addressing, scaling, and validation](04-tag-mapping-csv-and-addressing.md), [Define CLI taxonomy, output contracts, diagnostics, and bench mode](09-cli-taxonomy-output-diagnostics-and-bench.md), and [Design Interactive REPL, live interactive writes, and safety guardrails](10-interactive-repl-writes-and-safety.md), specify batch/script execution for CI and device commissioning:

- Input file format (dedicated batch/profile JSON schema referencing Tag names or raw addresses, and how it composes with `session_manifest.json` / Tag Mapping CSVs).
- Supported operations: bulk reads/assertions, writes (respecting `--read-only`, `--verify`, and `--yes`/`--force`), inter-step delays, error policy (`stop-on-error` vs `continue-on-error`), dry-run validation, and structured summary output/exit codes.
