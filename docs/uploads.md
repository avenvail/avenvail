# Uploads

Avenvail has two ways to upload a file.

- **`POST /api/v1/uploads`** takes the whole file in one `multipart/form-data` request with a `file` field. ShareX and simple scripts use it. A dropped connection means starting again.
- **Upload sessions** (`/api/v1/upload-sessions`) take the file in pieces, so a dropped connection costs at most one piece, and no single request is larger than `Avenvail:ResumableUploads:ChunkBytes` (8 MiB by default). The web app uses them for every file larger than one piece.

Both need a signed-in session or a token with `upload:create`, end in the same commit (content detection, SHA-256, `file.uploaded` event, processors) and return the same response. A token with `shares:create` gets an unlisted share link either way.

## Upload sessions

### Start

```http
POST /api/v1/upload-sessions
Content-Type: application/json

{ "name": "holiday.mov", "size": 734003200, "folderId": null }
```

`201 Created` with the session:

```json
{
  "id": "0193…",
  "name": "holiday.mov",
  "size": 734003200,
  "offset": 0,
  "chunkSize": 8388608,
  "state": "open",
  "folderId": null,
  "createdAt": "2026-11-30T03:00:00Z",
  "expiresAt": "2026-12-01T03:00:00Z",
  "file": null
}
```

`size` is the exact file size and may not exceed `Avenvail:MaxUploadBytes` (`413 upload_too_large`). There must be room for it on the server's disk (`507 storage_full`).

### Send pieces

```http
PATCH /api/v1/upload-sessions/{id}
Upload-Offset: 0
Content-Type: application/offset+octet-stream

<up to chunkSize bytes>
```

`200 OK` with the session, whose `offset` is where the next piece starts (also in the `Upload-Offset` response header). Pieces must arrive in order. Each piece is all or nothing: if the connection drops partway, none of it is kept.

- `409 upload_offset_mismatch`: `Upload-Offset` is not the session's offset. `args.offset` and the `Upload-Offset` header say where to continue.
- `409 upload_busy`: another request is writing to or finishing this session.
- `413 chunk_too_large`: the piece is larger than `chunkSize`.
- `400 chunk_past_end`: the piece runs past `size`.

### Finish

```http
POST /api/v1/upload-sessions/{id}/complete
```

`201 Created` with the same body as `POST /api/v1/uploads`. Finishing copies the file into storage, which can take a while for a large file on S3. It keeps going if the client disconnects, and repeating the call afterwards returns `200 OK` with the same result, so a client whose request timed out can call it again or read the session. While it is still running, a repeat gets `409 upload_busy`. Before every byte has arrived it returns `409 upload_incomplete` with `args.offset`.

### Resume

`GET /api/v1/upload-sessions/{id}` returns the session. After a dropped connection, read it and continue from `offset`. Once finished, `state` is `completed` and `file` holds the upload response. `GET /api/v1/upload-sessions` lists your unfinished sessions.

An unfinished session expires `Avenvail:ResumableUploads:SessionLifetime` (a day) after its last piece, and a finished one a day after it finished. After that the session returns `404`. The **Unfinished upload cleanup** job removes expired sessions and their bytes every hour.

### Cancel

`DELETE /api/v1/upload-sessions/{id}` discards the session and its bytes.

## Where the bytes wait

Pieces are written to `/data/temp/uploads` on the server's own disk, whatever the storage provider, and copied into storage when the upload finishes. That disk needs room for the unfinished uploads in flight. With local storage, a finishing upload briefly needs its size twice.
