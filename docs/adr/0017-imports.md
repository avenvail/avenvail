# ADR 0017: Imports and legacy links

- **Status:** Accepted (legacy links: design only until the Zipline importer)
- **Date:** 2026-12-03

## Context

Self-hosters move to Tessra from Zipline, XBackBone or a folder of files, often with years of share links pasted into chats. An import has to be safe to run on a large library, safe to repeat, and must never make a file more public than it was in the source. It reuses Tessra's upload path, job queue, storage reconciliation, processors and search instead of a separate ingestion pipeline.

## Decision

### Sources, runs and the ledger

- **`ImportSources`** is a place to read from, unique per kind and identity (a folder source's identity is its canonical directory). Sources outlive runs, so "Import new files" scans the same source again.
- **`ImportRuns`** belong to a source and one target user, with an optional top-level folder by name (created when missing, reused when present). States: `Scanning`, `Ready`, `Running`, `Paused`, `Completed`, `Canceled`, `Failed`. Only one run scans or runs at a time.
- **`ImportItems`** is a run's ledger: one row per source folder or file with its plan (`Import`, `ImportPrivately`, `Reuse`, `Skip`), outcome state and a stable reason code. Imported privately is an outcome of its own, distinct from skipped.
- **`ImportedRecords`** remembers what imports created, unique on (source, kind, key, target user). Later runs skip recorded items: unchanged (`already_imported`), changed in the source (`changed_since_import`, never overwritten) or deleted in Tessra (`deleted_in_tessra`, never restored). Another target user gets its own copy. Folders that merge into an existing folder of the same name aren't recorded, so cleanup by provenance never touches folders the import didn't make. Content hashes are not identity.

### Execution

- One job per run (`import`, dedup key `import:{runId}`). It scans into the ledger, then copies items in order (folders before their files), up to `Tessra:Imports:BatchItems` items or `BatchTime` per turn, then requeues itself without using an attempt so other jobs get workers between batches.
- Files go through `UploadService` with the original date, no `file.uploaded` event (so upload workflows don't run) and a hook inside the commit transaction. The hook checks the job's lease, adds the `ImportedRecord` and completes the item, so the file, its record and the item's outcome commit together or not at all. Bytes are streamed (no database transaction is open while copying); a failure after storage was written releases the reservation, and the reconciler removes anything left Pending.
- A repeated item (lost acknowledgment, retried job, concurrent worker) hits the unique record and ends `already_imported` without a second file.
- Each file is checked again when it is copied: a missing file fails with `source_missing`, a changed size or modified time with `changed_since_scan`. Retry failed requeues failed items; changed ones need a new scan.
- Pause and Cancel take effect between items. Cancel keeps everything already imported and marks the rest canceled; there is no rollback. A run whose job died is shown as interrupted with Resume.

### Folder sources

- Only directories under `Tessra:Imports:Roots` can be read, through a relative path. Every segment is checked: no `..`, no absolute paths, no symbolic links. The scan skips links, devices, sockets and pipes (file type from `lstat`, so a pipe is never opened), hidden and system files, and files over `MaxUploadBytes`, each with a reason. Depth and item counts are capped. Sources are opened read-only and never changed. There is no general file browser.

### Legacy links (built with the Zipline importer)

- `LegacyLinks` will map a normalized original **hostname and path** to an imported share, or to an external address for imported short links, unique on (hostname, path), with the run that created it. Hostnames are configured explicitly per import; a link only answers on its own hostname, resolved through the trusted reverse proxy configuration. Existing mappings are never overwritten; collisions and paths reserved by Tessra are reported in the preview.
- A lookup after every application route and before the dashboard's catch-all answers GET and HEAD with `302` and `Cache-Control: no-store`. It resolves the share's current state on every request, so revoked, expired or deleted shares stop working through old links too. The destination is built from `Tessra:BaseUrl`, never the Host header, and the request's query string is not forwarded. Page, raw and download links keep their meaning (`/s/{token}`, `/s/{token}/raw`, `?download=1`).
- An import never makes content more public than it was: private, password-protected, view-limited, expired or uncertain items are imported privately with no share and no redirect.

## Consequences

- One migration (`AddImports`), additive.
- Imports run alongside normal work on one worker at a time; large libraries take longer but uploads stay responsive.
- Imports are migrations, not synchronization: source deletions and edits are not followed.
