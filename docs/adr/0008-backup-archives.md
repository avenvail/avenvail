# ADR 0008: Backup archives and restore

- **Status:** Accepted for 0.1
- **Date:** 2026-11-28

## Context

The original project specification asked for a consistent SQLite backup taken with a supported mechanism, the referenced blobs and the key material, a manifest with checksums, and a restore into a clean installation that validates checksums, runs migrations, checks shares and reconciles storage. Copying a live WAL-mode database file can produce a torn copy. Share links are looked up by the hash of their token, so they survive without the key ring, but the dashboard re-displays links by decrypting them with the Data Protection keys in `/data/keys`, and sessions depend on the same keys.

## Decision

- **One tar file per backup**, written by `dotnet Avenvail.Api.dll admin backup <file or folder>`:
  - `db/avenvail.db`: a snapshot made with SQLite's online backup API, so it is consistent while Avenvail keeps running, switched to rollback-journal mode so it is a single file.
  - `keys/*`: the Data Protection key ring.
  - `objects/<key>`: the bytes of every `Active` blob, read through the storage provider, so local and S3 work the same. `--no-blobs` leaves them out for operators who back up the bucket separately.
  - `manifest.json`, written last: format version, app version, last applied migration, storage provider, counts and the size and SHA-256 of every other entry.
- **Objects are checked while they are written.** Each object is hashed as it streams into the archive and compared with the SHA-256 recorded at upload. A missing or changed object fails the backup and names the affected files, rather than producing a backup that cannot be restored.
- **A delete that races the backup is folded in.** If an object disappears after the snapshot and the live database shows its blob was deleted in the meantime, the snapshot records that file as deleted and its shares as revoked, as a slightly later snapshot would have.
- **Restore** (`admin restore <file> [--force]`):
  1. Takes the data directory lock. The server holds the same lock (`/data/avenvail.lock`) for its lifetime, so a restore cannot run under a live server and two servers cannot share a database.
  2. Reads every entry, rejects names outside the layout above, and checks every size and checksum against the manifest, plus the object checksums against the database. `admin verify-backup` runs this step alone.
  3. Refuses a backup whose migrations this build does not know (it came from a newer Avenvail).
  4. Refuses to replace an installation that has users or files unless `--force` is given. With `--force`, the old database and keys are moved to `/data/pre-restore-<time>/`, never deleted.
  5. Writes the archived objects into the configured storage provider and points their blobs at it. Restoring a local backup into an S3 installation, or the reverse, therefore moves the files. Without archived objects, every active blob must already exist in the configured storage with the right size.
  6. Marks uploads that were in flight at backup time (`Pending`) for deletion, swaps in the database and keys, runs migrations, hashes the newest files from storage, prints a few share links with their expected SHA-256, and runs storage reconciliation once.
- Backups and the `pre-restore` folder are created readable only by the Avenvail user. They contain password hashes, keys and every file, so they are as sensitive as the installation.

## Consequences

- A backup that includes objects needs about as much free space as the stored files. Large S3 installations will usually prefer `--no-blobs` plus bucket versioning or replication with its own retention (versioning alone does not protect against deleting the bucket or losing the account).
- Encryption and off-site copies are left to the operator's tooling (restic, rclone, age). The docs show how.
- Objects left in storage by an installation that was replaced with `--force` are not removed; they have no database rows.
- The archive format is versioned. A later format can add entries; restore refuses formats newer than it understands.
