# ADR 0007: Upload reservations and storage reconciliation

- **Status:** Accepted for 0.1
- **Date:** 2026-11-28

## Context

Object storage is not transactional with SQLite (PROJECT.md §6). The spike wrote the object, then committed the blob, file, share and outbox rows. A crash between the two left an object nothing pointed at, and nothing could find it again without listing the whole bucket. Deletes were also inline and best effort, so a failed object delete left bytes behind forever.

## Decision

- **Reserve, then write.** An upload first commits a `Blob` row in state `Pending` that names the key it will write. Only then are bytes streamed to that key. The upload commit flips the blob to `Active` with a conditional update (`WHERE State = 'Pending'`) in the same transaction as the file, share and `file.uploaded` outbox event. A response is sent only after that commit.
- **Fail clean.** If the write or the commit fails, the upload deletes the object and the reservation. If that cleanup also fails, the reservation stays `Pending` for the reconciler.
- **Reconcile.** `StorageReconciler` runs every `Avenvail:Cleanup:Interval` (default 15 minutes). It:
  1. Claims `Pending` reservations older than `Avenvail:Cleanup:PendingUploadGrace` (default 24 hours) by moving them to `PendingDelete`, again conditionally. An upload that commits at the same moment either wins (the blob is `Active`) or loses and fails with `503 upload_abandoned`. It never commits a file whose bytes are being deleted.
  2. Deletes the object of each `PendingDelete` blob, but only if no active file references it, then marks it `Deleted`.
  3. Asks the provider to purge partial writes older than the grace period: local `.staging` files, and S3 multipart uploads under the prefix that were never completed or aborted.
- **Deletes go through the same path.** Deleting a file marks it deleted, revokes its shares and marks the blob `PendingDelete` in one transaction, then tries the object delete immediately. A failure is retried by the next reconciliation run.
- Blobs are only touched by the provider that wrote them (`ProviderId`), so switching providers never deletes objects in the old one.

## Consequences

- The grace period must be longer than the slowest upload that should succeed. 24 hours covers a large upload on a very slow link.
- No bucket listing is needed, so reconciliation cost is proportional to the debris, not to the number of stored objects.
- Deleted blob rows are kept. They are small and make the history of a key auditable. A later trash/retention feature (A12) can prune them.
- Since 0.2 the reconciler runs as the recurring `storage-cleanup` job on the durable queue (ADR 0009) instead of its own timer. Its operations are idempotent, so a retried or repeated run is safe.
