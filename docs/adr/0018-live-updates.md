# ADR 0018: Live updates

- **Status:** Accepted (the stream is experimental)
- **Date:** 2026-12-03

## Context

Pages polled for changes they couldn't see: workflow spinners, preview processing, run pages, imports. Polling is slow to show results and wasteful while nothing changes, and every page built its own loop. Avenvail runs as one process with one SQLite database, so there is no other server to fan changes out to.

## Decision

### Transport

- `GET /api/v1/events` is a Server-Sent Events stream (`TypedResults.ServerSentEvents`). One `EventSource` per browser tab.
- Browser sessions only: the `Session` policy refuses API tokens, nothing is read from the query string, and the request must be same-origin (`Sec-Fetch-Site` and `Origin`). Unauthenticated requests get the usual JSON 401, never a redirect.
- Events are **invalidation hints**: ids and reason codes, never names, contents or extracted data. Clients refetch through the normal permission-checked API. There are no event ids and no replay; every (re)connect starts with `ready`, after which the client refetches what it shows.
- Event names: `files.changed`, `files.removed`, `folders.changed`, `runs.changed`, `runs.progress`, `tags.changed`, `fields.changed`, `workflows.changed`, `quarantine.changed`, `imports.changed`, `resync`, plus `ready` and `heartbeat`. Clients ignore unknown events and fields. The contract is experimental.
- Responses carry `Cache-Control: no-cache, no-store, no-transform`, `X-Accel-Buffering: no` and `Content-Encoding: identity`, a 3 second reconnect hint and a heartbeat every 25 seconds.

### Publishing only after commit

- Mutations call `db.Invalidate(notice)` (never a direct publish). `LiveInterceptor` (a save-changes and transaction interceptor next to `JobSignalInterceptor`) also derives notices from the change tracker before each save: outbox events (the existing file, folder, tag and field events), workflow runs, tags, field definitions, workflows, and users whose stamp, disabled or deleted state changed.
- Notices belong to the context's `LiveCapture`: a save outside a transaction sends them once it succeeds; inside a transaction they wait for `TransactionCommitted`. A failed or canceled save, a rollback, a rollback to a savepoint and a transaction disposed without commit drop what they covered. EF doesn't give interceptors savepoint names, so savepoints are treated as nested, which matches EF's automatic savepoints and every use in the app.
- Bulk updates (`ExecuteUpdate`) and raw SQL are invisible to the tracker, so code that changes visible state that way calls `db.Invalidate` in the same transaction: processors (`processed`), imports (`imported`). Workflow dispatch adds its notice to the job lease, and the job runner sends it after it records the job finished, because the files page counts pending dispatch jobs as running.
- Owners come from persisted rows or server-written outbox payloads. A payload without a valid owner sends nothing.
- Publishing never throws into a save and never waits on a subscriber.

### Broadcaster

- `LiveEvents` is an in-memory singleton. Each stream keeps pending changes merged by event, with ids and reasons deduplicated, and a one-slot signal. The writer waits for the signal or the heartbeat, then lets more arrive for `CoalesceWindow` (250 ms) measured from the first pending change, so a steady flow can't delay a flush.
- Past `MaxPendingIds` (500) a stream drops its pending changes for one `resync`. Nothing is kept for users without a stream.
- Admission is atomic: `MaxStreamsPerUser` (8) and `MaxStreams` (500). Past either limit the request gets 429 with `Retry-After`, and existing streams are never evicted. Connects are rate limited per user (`ConnectsPerMinute`, 30).
- No DbContext, connection or transaction is held by a stream. `SessionCheck` revalidates every `RevalidateInterval` (60 s) in a short scope.

### Ending streams

- Sign-out ends the streams of that sign-in (`avenvail:sid` claim). Changing the security stamp (password change, reset, revoke-all), disabling or deleting a user ends all of the user's streams after commit. Changes from another process (the admin CLI) are noticed at the next revalidation, so within about a minute while the stream is idle.
- Streams also end at `MaxLifetime` (30 min) or when the cookie expires, whichever is first, when the client disconnects and at shutdown.

### Frontend

- `LiveConnection` (utils/live.ts) owns the tab's `EventSource`. The browser handles ordinary reconnects; only when it gives up (refused) does the client retry, with exponential backoff and jitter, after checking the session is still valid.
- `useLiveEvents()` subscribes per component and unsubscribes on unmount. `Refresher` runs one refresh at a time per resource, with a follow-up when asked mid-run and an abort signal so stale responses are dropped when the view changes.
- The files page looks up changed ids with its current filters (the API decides membership). New files appear at the top of a newest-first list when the user is at the top; otherwise a "new files" button waits. More than 200 changed ids, an overflow or a reconnect refreshes the loaded files in batches.
- Polling stays as the fallback when the stream is down: files 30 s, folders 60 s, running workflows and preview processing 2 to 5 s. Fallback polls pause while the tab is hidden and run once when it becomes visible.

## Consequences

- Changes show up within about a quarter second, and idle pages stop polling.
- Delivery is best-effort. A dropped event costs freshness, not correctness: reconnects and visibility changes refetch.
- One process only. Running several servers would need a shared bus; there are no plans for that.
- Reverse proxies must not buffer or compress `text/event-stream`. Caddy and nginx are covered in the reverse proxy docs.
- Run pages, test runs, the upload queue, quarantine, imports and the workflow list follow the stream too (second PR). Workflow step progress is announced with its run, quarantine moves with `quarantine.changed`, and imports with `imports.changed`, which the import engine publishes directly after its progress updates because those run outside a transaction. Each keeps a fallback poll for when the stream is down.
