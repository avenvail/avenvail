# ADR 0009: Durable job queue

- **Status:** Accepted for 0.2
- **Date:** 2026-11-30

## Context

Thumbnails, metadata extraction and workflows (PROJECT.md §10) need work that runs after a request returns, survives restarts and retries on failure. Avenvail is one container with SQLite, so a broker such as Redis would be the only extra service in a default install.

## Decision

- **Jobs live in SQLite.** A `Jobs` table holds type, JSON payload, state (`Queued`, `Running`, `Succeeded`, `Failed`), attempts, due time, lease owner, lease expiry, a lease token and the last error.
- **Claiming is a conditional update.** A worker picks the oldest due job, then claims it with an `UPDATE ... WHERE Id = @id AND State = @seen AND LeaseToken = @seen`, which increments the lease token and the attempt count. Only one worker can win.
- **Leases and fencing.** A running job renews its lease every third of `Avenvail:Jobs:LeaseDuration`. When a lease expires, another worker may take the job over. Every result is recorded with the lease token the worker claimed with, so a worker that lost its lease cannot overwrite the new owner's result.
- **Startup recovery.** Only one process may use a data directory, so on startup every `Running` job is requeued (or failed when out of attempts).
- **Retries.** Failures are retried with exponential backoff and jitter (`RetryDelay`, doubled each attempt, capped at an hour) until the type's maximum attempts, then marked `Failed`. Handlers throw `PermanentJobException` for failures retrying can't fix. Graceful shutdown requeues interrupted jobs without using an attempt.
- **Deduplication.** A filtered unique index allows one queued or running job per dedup key.
- **Outbox dispatch.** A single dispatcher turns `OutboxEvents` into jobs for registered subscriptions, marking each event dispatched in the same transaction, so an event produces each job at most once.
- **Recurring jobs.** Recurring types keep one queued run, due one interval after the last finished run. Storage cleanup (trash retention and reconciliation) and job history pruning run this way.
- **Wake-up.** A save that adds a job or outbox event wakes idle workers after commit; otherwise workers poll every 5 seconds.
- Administrators see counts, scheduled jobs and failed jobs under Settings > Operations, and can retry, remove or run a scheduled job now.

## Consequences

- Delivery is at least once. Handlers must be idempotent or check before acting.
- Throughput is bounded by SQLite's single writer. That is ample for one instance; PostgreSQL support would revisit this.
- Per-owner and per-type concurrency limits are not implemented yet; `Avenvail:Jobs:Workers` bounds total concurrency.

## Amendment (ADR 0012)

Workflows add job priorities (intake steps preferred over library steps, with a minimum share of claims for library jobs so they can't starve), concurrency limits per resource class (`light`, `cpu`, `io`, `external`, `ai`), and rescheduling a job to a later due time without using an attempt (busy limits, file locks, Wait). Handlers can fence their own transactions with the job's lease token, which workflow steps do for every mutation.
