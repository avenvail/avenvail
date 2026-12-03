# ADR 0017: Imports and legacy links

- **Status:** Accepted
- **Date:** 2026-12-03

## Context

Self-hosters move to Avenvail from Zipline, XBackBone or a folder of files, often with years of share links pasted into chats. An import has to be safe to run on a large library, safe to repeat, and must never make a file more public than it was in the source. It reuses Avenvail's upload path, job queue, storage reconciliation, processors and search instead of a separate ingestion pipeline.

## Decision

### Sources, runs and the ledger

- **`ImportSources`** is a place to read from, unique per kind and identity (a folder source's identity is its canonical directory). Sources outlive runs, so "Import new files" scans the same source again.
- **`ImportRuns`** belong to a source and one target user, with an optional top-level folder by name (created when missing, reused when present). States: `Scanning`, `Ready`, `Running`, `Paused`, `Completed`, `Canceled`, `Failed`. Only one run scans or runs at a time.
- **`ImportItems`** is a run's ledger: one row per source folder or file with its plan (`Import`, `ImportPrivately`, `Reuse`, `Skip`), outcome state and a stable reason code. Imported privately is an outcome of its own, distinct from skipped.
- **`ImportedRecords`** remembers what imports created, unique on (source, kind, key, target user). Later runs skip recorded items: unchanged (`already_imported`), changed in the source (`changed_since_import`, never overwritten) or deleted in Avenvail (`deleted_in_library`, never restored). Another target user gets its own copy. Folders that merge into an existing folder of the same name aren't recorded, so cleanup by provenance never touches folders the import didn't make. Content hashes are not identity.

### Execution

- One job per run (`import`, dedup key `import:{runId}`). It scans into the ledger, then copies items in order (folders before their files), up to `Avenvail:Imports:BatchItems` items or `BatchTime` per turn, then requeues itself without using an attempt so other jobs get workers between batches.
- Files go through `UploadService` with the original date, no `file.uploaded` event (so upload workflows don't run) and a hook inside the commit transaction. The hook checks the job's lease, adds the `ImportedRecord` and completes the item, so the file, its record and the item's outcome commit together or not at all. Bytes are streamed (no database transaction is open while copying); a failure after storage was written releases the reservation, and the reconciler removes anything left Pending.
- A repeated item (lost acknowledgment, retried job, concurrent worker) hits the unique record and ends `already_imported` without a second file.
- Each file is checked again when it is copied: a missing file fails with `source_missing`, a changed size or modified time with `changed_since_scan`. Retry failed requeues failed items; changed ones need a new scan.
- Pause and Cancel take effect between items. Cancel keeps everything already imported and marks the rest canceled; there is no rollback. A run whose job died is shown as interrupted with Resume.

### Folder sources

- Only directories under `Avenvail:Imports:Roots` can be read, through a relative path. Every segment is checked: no `..`, no absolute paths, no symbolic links. The scan skips links, devices, sockets and pipes (file type from `lstat`, so a pipe is never opened), hidden and system files, and files over `MaxUploadBytes`, each with a reason. Depth and item counts are capped. Sources are opened read-only and never changed. There is no general file browser.

### Zipline sources

- Exports (format 4, Zipline 4.4 and later) are uploaded once and reduced to a snapshot of the fields an import uses: users (id, name, view page setting), folders, files, tags, short links and routes. Password hashes, tokens, environment and other settings are never written. The snapshot lives under `/data/temp/imports` until a run is created from it (unused ones are removed a day later, on the next upload), then until that run's scan ends.
- A Zipline source's identity is its storage: a directory under an import root, or an S3 endpoint, bucket and prefix. Item keys are Zipline ids, so a later export of the same storage skips what was imported. "Import new files" needs a new export.
- Bucket keys are protected with Data Protection in `ImportSources.Secrets`, never in settings, run options, job payloads or reports, and are deleted when no unfinished run of the source needs them (a run completes without failures, is canceled, or its scan fails).
- Files are read by Zipline's stored name, which must be a single path segment; the size must match the export. Reading storage directly avoids Zipline's view counting and max-view deletes.
- Visibility: password, view limit or a passed expiry make a file `ImportPrivately` with that reason. Otherwise it gets a share expiring when Zipline's file would have, unless the run imports everything privately.
- Item ledger columns `CreatesShare`, `LinkCount` and `LinkConflicts` drive the preview; the rest (tags, view count, stored name, legacy paths, short link destination) is in `ImportItems.Details`. Tags, the `imported_views` number field, the share, legacy links and the `ImportedRecord` (with `ShareId`) are added in the upload's commit transaction.

### XBackBone sources

- XBackBone 3.x only (3.8.1 and 3.8.2 share the schema and routes). The Laravel rewrite is out of scope.
- The database is an SQLite file under an import root, opened read-only and immutable (`file:…?immutable=1`, no locks or journal files written), or a MySQL server read through one `START TRANSACTION WITH CONSISTENT SNAPSHOT, READ ONLY` with the session time zone at UTC. A SQLite file with a non-empty `-wal` or `-journal` beside it is refused; administrators import a `.backup` snapshot instead. The schema check needs `uploads` and `users` columns of 3.x; tags are optional.
- Queries select only the columns an import uses (user id, username, user code; upload id, code, filename, storage path, published, timestamp; tag names). Password hashes, tokens and e-mail addresses are never selected.
- Files are read from XBackBone's storage (a folder under an import root, or S3 with XBackBone's `path` as the prefix) by `storage_path`, whose segments must be safe. XBackBone has no size column, so the scan lists each user code folder for sizes; a missing file is `source_missing`, and a scan that finds none of the user's files fails as `storage_mismatch`. Local and S3 reading is shared with Zipline in `SourceStorage`.
- The source identity is the database plus the storage. Item keys are upload ids. The MySQL password and S3 keys are one encrypted `XBackBoneSecrets` value with the same lifecycle as Zipline's keys; "Import new files" works while no credentials are needed and otherwise returns `import_needs_credentials`.
- Unpublished uploads (including every upload of a user with `hide_uploads`, which sets `published` to 0) are imported privately with reason `unpublished`.
- Addresses mirror XBackBone's routes, where the code segment loses its last extension before lookup: `/{user}/{m}`, `/{user}/{m}/raw`, `/{user}/{m}/raw.{ext}` and `/{user}/{m}/download`, for `m` = the code (only when it has no dot) and `{code}.{ext}`, where `ext` is the filename's PHP `pathinfo` extension (possibly empty). Pages with other extensions resolved in XBackBone too; they are not mapped. An optional base path prefixes them.

### Legacy links

- `LegacyLinks` maps a normalized **hostname and path** to an imported share (`Page`, `Raw` or `Download` target) or, for imported short links, to an external `http(s)` address, unique on (hostname, path), with the source, source key and run. Hostnames are configured explicitly per run. The scan claims addresses: one already mapped (unless by the same source item), claimed earlier in the run, or reserved on Avenvail's own hostname (`/api`, `/s`, `/d`, `/health`, dashboard routes and static files) becomes a conflict, reported and never overwritten.
- The request hostname is the `Host` header the reverse proxy passes on, lowercased, without port; `X-Forwarded-Host` is not trusted. Hostnames with links are cached in memory and reloaded when links change.
- On a hostname that only has legacy links, a middleware before static files answers every request: `302` for a live link on GET or HEAD, otherwise `404`. On Avenvail's own hostname a second middleware after static files only runs when no endpoint matched or the dashboard's catch-all did, so application routes and assets keep priority.
- Every hit resolves the share's current state (not revoked or expired, file active, owner enabled), so revoked, expired or deleted shares stop working through old links too. The redirect is `302` with `Cache-Control: no-store` to `Avenvail:BaseUrl` (`/s/{token}`, `/s/{token}/raw`, `/s/{token}/raw?download=1`). The query string is not forwarded; only a `download` parameter on raw links is recognized.
- Zipline addresses: the files route (raw, or the page for text files and users with view pages), `/raw`, the historical `/r` alias, `/view`, extensionless variants of the files route, `/raw` and `/r` for the newest file with that stem when no file has the exact name, and short links by code and vanity. Short links with a password, view limit, disabled state, non-http(s) destination, credentials in the URL, or a destination on one of the run's hostnames are skipped.
- Runs offer "Remove old links" (deletes the run's links, keeps shares) and "Revoke imported shares" (revokes shares recorded by the run; links stop with them).
- An import never makes content more public than it was: private, password-protected, view-limited, expired or uncertain items are imported privately with no share and no redirect.

## Consequences

- Migrations `AddImports` and `AddLegacyLinks`, additive.
- Imports run alongside normal work on one worker at a time; large libraries take longer but uploads stay responsive.
- Imports are migrations, not synchronization: source deletions and edits are not followed.
