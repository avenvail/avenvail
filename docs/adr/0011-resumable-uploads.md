# ADR 0011: Resumable uploads

- **Status:** Accepted for 0.2
- **Date:** 2026-11-30

## Context

Large browser uploads restart from zero when the connection drops, and proxies such as Cloudflare cap request bodies (100 MB on the free plan), which caps uploads whatever `Avenvail:MaxUploadBytes` says. ShareX custom uploaders can only send one request, so the single-request endpoint has to stay.

## Decision

- **Upload sessions, tus-like.** A client creates a session with the file's size, sends pieces with `PATCH` and an `Upload-Offset` header, then finishes with an explicit `complete` call (docs/uploads.md). The tus protocol itself was not adopted: it finishes implicitly on the last `PATCH`, which would put the slow copy into storage inside a request that a proxy may time out, and it has no place to return Avenvail's upload response.
- **The database owns the offset.** Pieces are written at the stored offset, flushed and only then counted. A piece interrupted partway is cut off, and bytes left past the offset by a crash are overwritten by the next piece, so staged bytes never disagree with the offset that counts.
- **Bytes are staged on local disk, behind `IUploadStaging`.** Staging writes one file per session under `/data/temp/uploads`. Finishing streams that file through the normal upload commit (`UploadService`), so hashing, content detection, reservations, reconciliation, shares, events and processors behave exactly as for a single-request upload, and any storage provider works without new provider code. The session is marked finished inside the same transaction as the file, through `UploadRequest.OnCommit`, so a crash cannot create the file twice.
- **Finishing is not tied to the request.** It runs to the end if the client leaves, guarded by an in-process lock per session (one server per data directory). The response is stored with the session, protected with Data Protection because it holds the deletion link, and is returned again on a repeat call or a `GET`.
- **Cleanup is a recurring job.** `prune-upload-sessions` runs hourly and removes expired sessions with their staged bytes, and staged files that no session owns.
- **The web app** uses sessions for files larger than one piece, retries dropped pieces with backoff, waits for the browser to come back online, and remembers session ids by file name, size and modification time so the same file added again after a reload resumes.

## Consequences

- The server's disk holds unfinished uploads, even when files are stored in S3. A file in flight briefly takes its size in staging and, with local storage, again in storage.
- Finishing a large upload to S3 means re-uploading it from the server, so the last step takes about as long as the copy. Writing pieces straight to S3 multipart parts would remove that, but needs the hash to be computed another way. `IUploadStaging` is the seam for it.
- ShareX keeps using `POST /api/v1/uploads` and stays subject to proxy body limits.
