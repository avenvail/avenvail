# Tessra | Project specification

**Version:** 0.2 (proposed baseline; revised after first review)  
**Date:** November 27, 2026  
**Domain:** tessra.dev  
**Status:** Architecture spike (0.0) implemented; see `docs/spike-0.0.md`  
**Audience:** Maintainers, contributors, designers, self-hosters and coding agents

> Your files. Your infrastructure. Your workflows.

This document is the source of truth for the intended product. Requirements marked MUST are release requirements for the milestone in which they appear; SHOULD indicates a recommended default; MAY indicates optional behavior. The architecture is proposed, not a description of existing code. Changes to major decisions require an architecture decision record (ADR). Roadmap milestones are capability gates, not calendar commitments.

## Contents

1. Product vision and principles
2. Users, journeys and scope
3. Feature specification and MVP
4. System architecture and technology stack
5. Repository and engineering conventions
6. Data model and invariants
7. Storage and file lifecycle
8. API and client integrations
9. Authentication, authorization and security
10. Workflow engine and durable jobs
11. Extension platform
12. AI and search
13. UX and design system
14. Deployment, operations and recovery
15. Quality, performance and testing
16. Roadmap and initial backlog
17. Open-source governance and documentation
18. Risks, decisions and release checklist

## 1. Product vision and principles

Tessra is an open-source, self-hosted file hosting, sharing and automation platform. Its initial entry point is an excellent ShareX upload experience: capture a screenshot, upload it to infrastructure you control, receive a stable link immediately, and find or manage the file later. Over time, Tessra turns uploads into inputs for configurable file-centric workflows. Users can extract text, classify content, generate derivatives, tag, organize, route to storage and notify external systems without stitching together unrelated applications.

Tessra is not a ShareX replacement, general-purpose cloud drive, collaborative document editor, universal automation engine or AI SaaS. It is the infrastructure that receives, manages and processes files from many clients. ShareX is a first-class client, not a dependency of the backend.

### Product principles

- **Simple by default.** One image, one persistent data mount, no external database or message broker required. A first-time administrator can configure ShareX without editing JSON manually.
- **Local-first control.** Files and metadata belong to the operator. No required Tessra account, hosted control plane, telemetry, AI API or internet access after required artifacts are installed.
- **Stable links.** Organization, renaming and storage migration must not accidentally break existing shares.
- **Composable automation.** Typed inputs and outputs allow independently developed nodes to work together.
- **Explicit trust.** Installing an extension, making a file public or transmitting content to an AI provider is an intentional action, not a hidden default.
- **Boring infrastructure.** Prefer a modular monolith and durable local state to distributed services until measured demand justifies change.
- **Open contracts.** Document APIs, manifests, export formats and compatibility policies; avoid vendor lock-in.
- **Progressive complexity.** A user who only wants a screenshot uploader should never need to understand workflows, object stores or extension runtimes.

### Differentiation

The relevant product categories are self-hosted uploaders (e.g., Zipline and Chibisafe), document organization tools (e.g., Paperless-ngx) and automation systems (e.g., n8n). Tessra's intended differentiation is the combination of immediate sharing, independent storage, searchable organization and built-in file workflows. This is positioning, not a verified current feature-by-feature competitive survey.

## 2. Users, journeys and scope

| Persona | Needs | Success |
| --- | --- | --- |
| Home server operator | Easy install, backups, private control | One container and clear recovery procedure |
| ShareX power user | Instant links, history, expiry | Capture to clipboard with no manual dashboard step |
| Developer | Search screenshots, logs, snippets | Find old errors by text or tags |
| Small team | Scoped access and shared resources | Members cannot access another owner's files accidentally |
| Extension author | Stable contracts and examples | Build a node without modifying the core or frontend |

### Primary journeys

1. Install Tessra, open setup wizard, establish administrator and public base URL, choose local or S3 storage, generate a scoped ShareX configuration and test an upload.
2. Capture an image in ShareX. The API stores it, commits metadata and returns a share URL or authenticated file URL according to the selected profile. Background processing does not block the response.
3. Open the dashboard, search or filter files, preview, rename, tag, move and copy or revoke a share link.
4. Create an automation: file uploaded -> image filter -> OCR -> AI classification -> add tags -> move to folder. Inspect run history and retry a failed step.
5. Install a compatible extension, inspect requested permissions, configure credentials, add its node to a workflow and disable it if needed.
6. Back up an installation, restore it to a new machine, and verify existing file links and metadata remain valid.

### Non-goals for 1.0

Desktop capture application, Dropbox-style filesystem sync, office editing, anonymous public upload portals, multi-region high availability, end-to-end encrypted server-blind processing, arbitrary executable workflow scripts, billing, hosted SaaS and mobile-native applications. Revisit only through product proposals.

## 3. Feature specification and MVP

The MVP is v0.1, a genuinely usable uploader. The differentiated product preview is v0.3, which adds an end-to-end automated organization workflow. Do not market the MVP as already providing a complete extension platform.

v0.1 is single-administrator. There is exactly one human account; per-user quotas, roles and account management arrive with multi-user support in v0.2. The data model still records an owner on every file from v0.1 so multi-user support does not require a data migration of ownership. If v0.1 scope must shrink, S3 support is the first candidate to defer: the per-blob provider ID keeps it cheap to add afterwards.

| ID | Requirement | Milestone |
| --- | --- | --- |
| F01 | First-run setup of a single administrator account, login/logout, password change | 0.1 |
| F02 | Scoped, hashed, revocable upload tokens; downloadable ShareX .sxcu profiles with deletion URL, thumbnail URL and error message mapping | 0.1 |
| F03 | Streaming multipart upload, arbitrary permitted file types, global size limit and free-disk threshold | 0.1 |
| F04 | Local filesystem and S3-compatible storage; configuration test | 0.1 |
| F05 | File list/grid, image previews, download, rename, delete, copy link | 0.1 |
| F06 | Private files, unlisted bearer links, expiry, revocation, per-upload deletion links, safe public serving, link-preview (OpenGraph) share pages | 0.1 |
| F07 | Docker, setup documentation, backup/restore procedure, health endpoints | 0.1 |
| F08 | Folders, tags, bulk operations, metadata search, trash and restore | 0.2 |
| F09 | Multiple local users, account management, roles, per-user quotas with concurrent reservation, upload profiles, password-protected shares | 0.2 |
| F10 | Image derivatives, video/audio/PDF previews where supported, metadata extraction | 0.2 |
| F11 | Durable jobs, sequential workflows, conditions, manual reruns, history and logs | 0.3 |
| F12 | Local OCR, Ollama-compatible classification, tagging and moving; extracted-text search | 0.3 |
| F13 | Multiple storage destinations and explicit migration with verification | 0.3 |
| F14 | External extension protocol, SDK, manifests, permissions, lifecycle, curated index | 0.4 |
| F15 | Graph editor, branching, workflow templates, import/export and scheduling | 0.5 |
| F16 | OIDC, accessibility and security review, stable API/SDK, migration guides | 1.0 |

### MVP acceptance criteria

- A documented Docker install works from an empty volume on supported AMD64 and ARM64 hosts. Restarting preserves settings, accounts and files.
- First-run setup cannot be repeated by an unauthenticated caller. No default password or publicly open registration.
- A real ShareX upload imports successfully, authenticates with a limited token and returns a usable link. Revocation prevents the next upload. ShareX shows the server's error detail on failure, and the deletion URL it records deletes the file only after an explicit confirmation step.
- Image share links render inline and produce a link preview in common chat clients (OpenGraph tags on the share page) without exposing owner identity.
- Browser upload reports progress, handles errors and allows cancellation. A rejected upload leaves no visible file record or indefinitely retained temporary object.
- Large uploads stream with bounded memory; limits are enforced even without a trustworthy Content-Length.
- Local and at least one tested S3-compatible service pass the same storage contract tests. Other S3 vendors are labeled supported only after testing.
- Files can be private, explicitly shared and revoked. Expired or revoked shares cannot fetch protected bytes through the application. Public caches or copied downloads cannot be retroactively recalled.
- Downloading untrusted HTML/SVG cannot execute script on the authenticated app origin: every raw response carries `Content-Security-Policy: sandbox` and `X-Content-Type-Options: nosniff`, and only allowlisted passive types render inline. Cross-user access tests pass before multi-user availability (v0.2).
- Rename does not change an existing share URL. Deleting a file revokes its links and schedules or performs storage cleanup safely.
- A documented backup is restored on a fresh installation and sampled file hashes and share URLs are verified.

## 4. System architecture and technology stack

### Chosen architecture

Nuxt is the dashboard frontend and, separately, the documentation site. ASP.NET Core owns the API, identity, storage, persistence and processing. The backend is a modular monolith, not microservices. Background services initially run in the same .NET host with bounded concurrency; the same application modules can later be hosted in a separate worker process. Third-party extension code runs outside the trusted application process.

```mermaid
flowchart TD
  ShareX --> API[ASP.NET Core API]
  Browser --> UI[Nuxt SPA dashboard, served by the API host]
  UI --> API
  API --> Core[Domain and application modules]
  Core --> DB[(SQLite metadata and durable jobs)]
  Core --> Storage[Local or S3 storage]
  DB --> Worker[Background worker]
  Worker --> Core
  Worker --> Ext[Isolated extension workers]
  Worker --> AI[Optional OCR and AI providers]
```

Production default: build the dashboard as a client-rendered Nuxt SPA (`ssr: false`, `nuxt generate`). ASP.NET Core serves those static assets and the API on the same origin; there is no Node process in the runtime image. Documentation is a separate Nuxt Content static site (published at docs.tessra.dev and buildable for offline use) and is not bundled into the application image. This removes Nuxt Content runtime behavior from the application's critical path, keeps the image smaller and lets docs ship independently of app releases. The in-app UI links to the documentation version matching the running release. Reintroduce SSR only if a concrete requirement arises (public share pages are rendered by ASP.NET Core, not Nuxt).

| Layer | Proposed technology | Rationale |
| --- | --- | --- |
| Frontend | Nuxt (SPA mode), Vue, TypeScript | Chosen direction; static output served by .NET |
| UI | Nuxt UI, Tailwind CSS | Consistent accessible primitives |
| Docs | Nuxt Content, separate static site | Independent of the application image and release |
| API | ASP.NET Core on .NET 10 LTS, Minimal APIs | Streaming, middleware, DI, hosting |
| Database | EF Core + SQLite | Zero external dependencies |
| Future database | PostgreSQL with Npgsql | Multi-instance deployments when justified |
| Auth | ASP.NET Core Identity, cookie sessions, custom scoped tokens | Separate browser and client authentication |
| API contracts | OpenAPI, generated TypeScript client (Hey API or openapi-typescript) | Cross-language consistency |
| Storage | System.IO, AWS SDK for .NET | Local and S3-compatible streaming |
| Jobs | BackgroundService + durable SQLite queue | Restart recovery without Redis |
| Workflows | Custom constrained DAG executor; Vue Flow later | File-specific semantics |
| Media | SkiaSharp or vetted alternative, FFmpeg/ffprobe optional | Derivatives and metadata |
| OCR | Tesseract external process or isolated service | Local processing |
| AI | Provider interface, Microsoft.Extensions.AI where appropriate | Optional local or remote inference |
| Search | SQLite FTS5 | Local full-text search |
| Logs/metrics | Microsoft.Extensions.Logging, OpenTelemetry optional | Structured and portable |
| Tests | xUnit, ASP.NET integration tests, Playwright, Vitest, Testcontainers | Layered verification |
| Tooling | pnpm, dotnet CLI, GitHub Actions, Docker Buildx | Reproducible builds |

Pin compatible dependency versions during implementation. Since .NET 11 (STS) shipped, the latest Microsoft packages target only `net11.0`, so pin `10.0.x` packages explicitly while on .NET 10 LTS. Library names are proposed selections, not proof of compatibility with the current repository. Verify licenses, supported platforms, native dependencies and latest supported releases before adoption.

### Module ownership and dependency rules

| Module | Owns |
| --- | --- |
| Identity | Users, sessions, token authentication, roles |
| Files | Logical file metadata, ownership, lifecycle |
| Organization | Folders, tags, saved filters |
| Sharing | Share policy, access grants, serving authorization |
| Storage | Provider contracts, objects, migration |
| Jobs | Leasing, scheduling, retries, dead letters |
| Workflows | Definitions, validation, execution state, node bindings |
| Extensions | Registry, manifests, execution broker, permissions |
| Search | Indexing and permission-filtered queries |
| Administration | Setup, limits, settings, audit, system status |

HTTP endpoints delegate to application services; workers call the same services with explicit execution principals. Domain logic does not depend on ASP.NET request contexts, EF implementation details or frontend code. Infrastructure implements application interfaces. Avoid generic repository wrappers around every EF entity, unnecessary event buses, MediatR and elaborate CQRS unless a measured problem requires them.

## 5. Repository and engineering conventions

```text
tessra/
  frontend/                 # Nuxt SPA dashboard (app/, public/)
  docs-site/                # Nuxt Content documentation site (added when docs work starts)
  backend/
    Tessra.Api/             # Endpoints, auth, hosting, static assets
    Tessra.Core/            # Feature modules, domain/application services
    Tessra.Infrastructure/  # EF Core, storage adapters, job persistence
    Tessra.Extensions.Abstractions/
    Tessra.Extensions.Builtin/
    Tessra.Tests/           # Unit + integration tests; split when needed
  sdk/                      # Language-neutral schemas; SDKs later
  extensions/examples/
  deployments/unraid/
  docs/adr/                 # Architectural decisions; public docs in Nuxt Content
  Tessra.slnx
  Dockerfile
  compose.yaml
  PROJECT.md
  CONTRIBUTING.md
  SECURITY.md
  LICENSE
  README.md
```

As of November 27, 2026 the repository contained only this specification; there is no pre-existing Nuxt application to preserve. The frontend is scaffolded fresh in the 0.0 spike. Projects listed above that have no code yet are created when the first feature needs them. Use nullable reference types, async I/O and cancellation tokens in C#; strict TypeScript and generated API models in Vue. Use feature-oriented folders, narrow public interfaces and dependency injection. Do not introduce separate projects just to satisfy a layering diagram.

CI must check formatting, analyzers, TypeScript type checking, unit/integration tests, frontend build, OpenAPI/client drift and container smoke tests. Use lockfiles and pinned SDK configuration. Secrets never belong in source, fixtures or screenshots. Every feature PR includes tests, migration implications and relevant docs. Breaking contracts require explicit review.

## 6. Data model and invariants

Use opaque, time-ordered internal IDs: UUIDv7 via `Guid.CreateVersion7()` (.NET 9+), with no extra ULID dependency. Record the SQLite storage representation (TEXT vs BLOB) and its sort behavior in an ADR. Use UTC timestamps and separate cryptographically random public share tokens. Do not use a filename, directory path or predictable database ID as a public authorization secret.

| Entity | Key fields / relationships |
| --- | --- |
| User | ID, normalized identity, role/status, quota, created time |
| ApiToken | Owner, token hash, scope set, profile, expiry, last use, revoked time |
| UploadProfile | Owner, default visibility/share TTL, target folder/provider, selected workflow |
| File | Owner, blob ID, original/display name, MIME, size, folder, state, timestamps, revision |
| Blob | Provider ID, immutable object key, size, checksum, state |
| Derivative | Source file/version, blob ID, type, generation parameters |
| Folder | Owner, parent ID, name; unique normalized sibling name |
| Tag / FileTag | Owner, name, association; unique per owner |
| Share | File ID, secret hash or secure token reference, expiry, revoked time, optional password hash |
| StorageProvider | ID, adapter type, non-secret config, credential reference, enabled state |
| Workflow / Version | Owner, name, enabled flag; immutable validated graph revision |
| WorkflowRun / StepRun | Version, file revision, status, inputs/outputs references, attempts, timing |
| Job | Type, payload reference, state, lease owner/expiry, attempts, due time, dedup key |
| OutboxEvent | Event ID, type, payload reference, created and dispatched times |
| Extension | ID, version, manifest, digest, trust and enabled state |
| Credential | Owner/scope, encrypted value, key version |
| AuditEvent | Actor, action, target, outcome, time, redacted details |

### Invariants

- Every user-visible file and folder has an owner. Authorization is applied in service queries, not merely UI filters.
- Physical blob keys are immutable and independent of folder, filename and share URL. Replacing bytes creates a new blob/version; moving files updates metadata only.
- A share resolves a logical file. In-place content replacement via workflows is disabled by default; derivatives are distinct assets. Stable share URLs must not silently expose altered content unless an explicit replacement policy allows it.
- No folder cycles; prevent moves into descendants and cross-owner folder moves. Use optimistic concurrency or transactions for conflicting mutations.
- Blob deletion occurs only after all valid references and processing leases are gone. Initially use one blob per upload, except explicit derivatives; defer cross-user deduplication.
- Commit file metadata and upload event in one database transaction after object persistence. Do not publish a share before commit. Object storage is not transactional with SQLite; orphan reconciliation is required.
- Store searchable text and workflow artifacts with the same access controls as the original file. Delete/index cleanup follows file lifecycle.
- Schema migrations must be versioned, tested on existing data and applied by one instance before serving writes.

## 7. Storage and file lifecycle

Define a narrow asynchronous provider interface with streamed reads/writes, metadata, delete and cancellation. Add optional capability interfaces for range reads, presigned access, multipart upload and server-side copy. Do not force every adapter to support every optimization.

```csharp
public interface IStorageProvider
{
    string Id { get; }
    Task<StoredObject> PutAsync(string key, Stream content,
        PutOptions options, CancellationToken ct);
    Task<Stream> OpenReadAsync(string key, ReadOptions options,
        CancellationToken ct);
    Task<ObjectMetadata> StatAsync(string key, CancellationToken ct);
    Task DeleteAsync(string key, CancellationToken ct);
}
```

Conceptual contract only. Specify ownership/disposal of streams, missing-object errors, overwrite behavior, cancellation cleanup and checksum semantics in implementation tests. Object-store ETags are not universally content hashes.

### Adapters and policy

MVP: local filesystem and generic S3-compatible endpoint. Validate path containment and symlink behavior for local storage. S3 configuration includes endpoint, region, bucket, prefix, addressing mode and credential reference. Require TLS by default; permit private dev endpoints only with explicit configuration. Use least-privilege bucket policies; do not require public buckets. Test a local S3-compatible service in CI (the 0.0 spike uses SeaweedFS because MinIO no longer publishes usable container images); publish a vendor compatibility matrix for AWS S3, R2 and B2 after real testing. Mounted NAS can be used for blob files, but keep SQLite on a supported local filesystem.

Initially one active destination, but persist provider ID per blob and retain old provider configurations while objects reference them. v0.3 adds multiple providers, routing rules, a migration wizard and explicit verification. SFTP, WebDAV, Azure Blob and GCS are later candidates.

### Upload state machine

1. Authenticate token/session, resolve profile and validate access, rate and quota limits.
2. Enforce capacity: in v0.1, the global size limit and a minimum free-disk threshold for local storage; from v0.2, reserve per-user quota atomically so concurrent uploads cannot exceed it. Stream to a generated staging/final key, count bytes, compute checksum and inspect a bounded prefix for media detection.
3. Abort on invalid MIME policy, excess size, disconnect or storage error. Clean temporary objects and release quota; reconciliation handles process crashes.
4. Persist blob, file, optional share, quota accounting (v0.2+) and outbox event transactionally. Return 201 only after successful commit. The outbox table is written from v0.1 so event history exists from the first release, but nothing consumes it until derivatives (v0.2) and the durable queue (A13).
5. Dispatch durable workflow/thumbnail jobs asynchronously (from v0.2). File remains usable if a processor fails.
6. On expiry or deletion, revoke applicable shares, mark file state, remove index references and schedule safe object cleanup. Distinguish share expiry from file expiry.

### Storage migration

Copy to new provider, verify size and preferably SHA-256, atomically switch blob pointer with concurrency check, then remove old object only after a grace period and reference checks. Failed verification retains the source. Persist progress and make retries safe. Shared URLs remain unchanged. Do not delete a provider that has live references.

### Serving files

Authorize every request, including HEAD, ranges and derivative routes. Support standard byte-range semantics for media playback, correct content type and disposition, and safe filenames.

Shares are served from the same origin as the authenticated dashboard in the default deployment, so raw-byte responses must be safe on that origin without relying on a separate media origin:

- Every raw response sets `Content-Security-Policy: sandbox`, `X-Content-Type-Options: nosniff` and `Cross-Origin-Resource-Policy` appropriate to the route.
- Only an allowlist of passive types renders inline: PNG, JPEG, GIF, WebP, AVIF, plain text (served as `text/plain`) and common audio/video. PDF stays attachment-only until inline rendering under `CSP: sandbox` is verified in major browsers (see ADR 0004). Inline display of images matters because it is what makes links useful in chat clients. Everything else, including HTML, SVG, XML and unknown types, is `Content-Disposition: attachment`.
- The served content type comes from server-side detection constrained by the allowlist, never from the client-supplied type alone.
- An optional separate media origin is defense in depth, not the primary control. Presigned URLs are optional and short-lived because revocation cannot invalidate already-issued object-store URLs immediately. Public shares should use conservative cache policies; private content must not enter shared caches.

## 8. API and client integrations

Version REST endpoints under `/api/v1`; preserve human share routes independently. OpenAPI is the source for the generated frontend client. Use Problem Details for errors, stable machine-readable error codes, request IDs and explicit pagination. Use cursor pagination for large lists, stable ordering by timestamp plus ID, limits and validated sort/filter parameters.

| Method and path | Purpose |
| --- | --- |
| POST /api/v1/uploads | Multipart file upload; profile/token selection |
| GET /api/v1/files | List/search accessible files |
| GET /api/v1/files/{id} | Metadata and processing state |
| GET /api/v1/files/{id}/content | Authenticated stream or download |
| PATCH /api/v1/files/{id} | Rename, move, change metadata with revision check |
| DELETE /api/v1/files/{id} | Delete or trash according to lifecycle policy |
| POST /api/v1/files/{id}/shares | Create share with policy |
| DELETE /api/v1/shares/{id} | Revoke share |
| GET /s/{token} | Public/unlisted share page (server-rendered, OpenGraph tags) |
| GET /s/{token}/raw | Shared bytes, authorization checked |
| GET /d/{token} | Deletion confirmation page for a per-upload deletion capability; never deletes on GET |
| POST /d/{token} | Confirmed deletion via deletion capability |
| GET/POST /api/v1/folders | Folder management |
| GET/POST /api/v1/tags | Tag management |
| GET/POST /api/v1/tokens | Manage token metadata or issue new secret |
| GET /api/v1/profiles/{id}/sharex | Generate configuration via explicit token issuance or supplied token; never recover a stored hash |
| GET/POST /api/v1/workflows | List/create workflows |
| POST /api/v1/workflows/{id}/runs | Manual run |
| GET /api/v1/runs/{id} | Run and step status |
| POST /api/v1/runs/{id}/retry | Authorized retry |
| GET/POST /api/v1/extensions | List/register extensions (admin) |
| GET /health/live, /health/ready | Process and readiness probes |

Endpoint shapes are proposed; use separate write endpoints where the authorization model differs. Authentication endpoints follow the chosen Identity integration. No user IDs supplied by clients may substitute for authenticated ownership.

Example upload response:

```json
{
  "id": "01EXAMPLEFILE",
  "name": "capture.png",
  "mimeType": "image/png",
  "size": 184205,
  "url": "https://files.example.com/s/example-token/raw",
  "shareUrl": "https://files.example.com/s/example-token",
  "thumbnailUrl": "https://files.example.com/s/example-token/raw",
  "deletionUrl": "https://files.example.com/d/example-deletion-token",
  "processingStatus": "queued"
}
```

The deletion URL is a separate high-entropy bearer capability (hashed at rest, like share tokens) that can only delete that one file. ShareX opens it in a browser with a plain GET, so GET renders a confirmation page and only a POST from that page deletes. The capability stops working once the file is deleted. Until thumbnails are derived (v0.2), `thumbnailUrl` points at the raw image for images and is omitted otherwise.

Private profiles return an authenticated URL, not a public token. Do not put bearer API tokens in query strings. An optional idempotency key scoped to owner/profile can prevent duplicate uploads on retry; reject reuse with mismatched content and document key lifetime.

### ShareX integration

Generate `.sxcu` with configured public base URL, POST method, multipart field `file`, Authorization bearer header and response JSON extraction. Example shape to validate against supported ShareX versions:

```json
{
  "Name": "Tessra - Standard",
  "DestinationType": "ImageUploader, TextUploader, FileUploader",
  "RequestMethod": "POST",
  "RequestURL": "https://files.example.com/api/v1/uploads",
  "Headers": {"Authorization": "Bearer REPLACE_WITH_TOKEN"},
  "Body": "MultipartFormData",
  "FileFormName": "file",
  "URL": "{json:url}",
  "ThumbnailURL": "{json:thumbnailUrl}",
  "DeletionURL": "{json:deletionUrl}",
  "ErrorMessage": "{json:detail}"
}
```

`ErrorMessage` maps the Problem Details `detail` field so ShareX shows the server's actionable error (for example, "file exceeds the 100 MiB limit") instead of a generic failure. `TextUploader` makes ShareX text captures go to Tessra as ordinary file uploads; no separate paste endpoint exists.

Configuration syntax must be tested with the real client. Treat exported configuration files as secrets; generate once from a newly issued token and never log the contents. Profiles may select public/unlisted or private sharing, TTL, folder, storage and workflow. Provide a copyable curl example and a test-upload screen. Future integrations: CLI, shell scripts, Flameshot, mobile shortcuts and webhooks. All should use the same API, not custom backend paths.

## 9. Authentication, authorization and security

Treat a Tessra instance as internet-exposed even if most users run it on a home LAN. Security is a launch requirement, not a post-MVP feature.

### Identity and permissions

Use ASP.NET Core Identity for password hashing, account management and sessions. Browser authentication uses secure HttpOnly cookies with SameSite policy, appropriate session lifetime and anti-CSRF protection for mutations. Because the dashboard is a same-origin SPA calling Minimal APIs, the proposed CSRF control is: `SameSite=Lax` (or `Strict`) session cookies, plus rejection of every cookie-authenticated unsafe request whose `Origin` (falling back to `Referer`) does not match the configured base URL, plus a required custom request header that a cross-site form cannot set. Bearer-token requests carry no ambient credentials and are exempt. Record this choice, or the switch to antiforgery tokens, in an ADR. No long-lived browser bearer token in localStorage. API clients use high-entropy tokens with a visible identifier and stored hash; reveal the secret only at creation. Token scopes include upload:create, files:read, files:write and shares:create as independently granted permissions. Default ShareX tokens need only upload:create plus permission to create a share according to the profile. Revoking a token must immediately prevent new requests. Do not expose existing token values in settings or API responses.

Roles: administrator manages instance configuration, accounts and extensions; member owns and manages their files; anonymous visitor can only access explicitly granted shares. Administrator access to user file contents must be an explicit, documented policy rather than an implicit browsing capability. Workflows execute on behalf of the owner with effective permissions limited to the intersection of owner authority, node grant and run scope. A deleted or disabled owner cannot start new jobs. Recheck authority at execution time.

First-run setup uses an operator-provided bootstrap secret or locally generated one-time secret, never an unauthenticated public setup race. Disable registration by default. Provide documented account recovery via a local administrative command. OIDC and optional MFA are planned for the stable release; do not advertise them before implementation.

### Threat model and controls

| Threat | Required control |
| --- | --- |
| Unauthorized file access / IDOR | Owner-scoped queries; object-level checks on files, derivatives, search, jobs and shares |
| Token theft | High entropy, hash at rest, scope, expiry, rotation, redaction |
| XSS via HTML, SVG or filenames | Safe encoding, CSP, attachment-only active content or isolated origin; no untrusted inline HTML |
| CSRF / session abuse | Antiforgery tokens or equivalent validated origin policy; secure cookies; rate limiting |
| Resource exhaustion | Stream limits, quota reservations, per-user concurrency, timeout, bounded queues and disk checks |
| Archive bombs / malicious codecs | No automatic archive extraction in MVP; process limits, pixel limits, sandbox media tools |
| Directory traversal | Generated keys, canonical path containment and no attacker-controlled paths |
| SSRF via S3, AI or webhook endpoints | Admin-only provider config; network policy, redirect and DNS revalidation; explicit private-network exceptions for local providers |
| Extension supply chain | Pinned versions/digests, explicit install approval, isolated runtime and least privilege |
| AI prompt injection | Untrusted file text, validated structured outputs, restricted action parameters, no implicit tool authority |
| Secret disclosure | Encrypted credential store, redacted logs, narrowly scoped runtime access |
| Host header poisoning | Configured base URL; trusted proxy addresses and explicit forwarded-header configuration |
| Deletion race / retry duplication | Transactions, leases, idempotent operations, reconciliation |

Persist ASP.NET Data Protection keys across restarts; protect the key ring and credential encryption key with filesystem permissions and optionally an operator secret. A backup must include the necessary keys; document that encryption at rest does not protect against an attacker who controls the running host. Treat OCR output, filenames, EXIF and run logs as potentially sensitive. Never log file bytes, share secrets, credentials or complete prompts by default. Public error responses must not reveal stack traces or local paths.

Public links are bearer capabilities, not public search listings. Use at least 128 bits of cryptographic randomness. Password-protected links require a separate rate-limited grant and password hash. No predictable slugs without authorization. Do not claim malware-free uploads: optional malware scanning is planned and must fail according to configurable policy. A redaction workflow cannot guarantee all sensitive data is removed; generate a derivative and review before sharing.

## 10. Workflow engine and durable jobs

### Scope and design

This section is provisional design for v0.3+. Before A14 starts, move its detailed content into a dedicated workflow design document under `docs/` and keep only a summary here.

A workflow is a trigger followed by an ordered list of steps (conditions, processors and actions). v0.3 stores and executes workflows as this linear sequence with simple guards. Branching (a DAG) and scheduling arrive in v0.5 as a new `schemaVersion` with an automatic migration from linear definitions; no unused edge semantics are stored or validated before then. No cycles, arbitrary code expressions or unbounded recursion in the initial engine. Workflow definitions are immutable once a run starts.

| Node category | Purpose | Examples |
| --- | --- | --- |
| Trigger | Selects event and starts a run | File uploaded, manual, schedule later |
| Condition | Controls continuation/branch | MIME, size, profile, extracted text |
| Processor | Computes output or derivative | OCR, classify, compress, thumbnail |
| Action | Performs authorized state change | Move, tag, share expiry, webhook |

A node declares input, output and configuration schemas. References to earlier outputs are typed bindings, not evaluated arbitrary JavaScript or C#. Reject invalid graphs, unknown nodes, incompatible types, cycles, missing inputs, unavailable versions and excessive graph size before activation. Validate dynamic outputs at runtime. Large outputs and file contents are stored as artifact references, not serialized into queue records.

```yaml
schemaVersion: 1
name: Intelligent screenshots
trigger:
  type: core.file-uploaded
  filters:
    mimeType: image/*
nodes:
  - id: ocr
    uses: tessra.ocr/extract-text@1.0.0
    config:
      language: eng
    inputs:
      file: { ref: trigger.file }
  - id: classify
    uses: tessra.ai/classify@1.0.0
    config:
      provider: local-ollama
      categories: [Development, Receipts, Personal, Other]
    inputs:
      text: { ref: nodes.ocr.outputs.text }
  - id: organize
    uses: core/move-to-category@1.0.0
    config:
      rootFolderId: example-folder-id
      allowedCategories: [Development, Receipts, Personal, Other]
    inputs:
      category: { ref: nodes.classify.outputs.category }
  - id: tag
    uses: core/add-tags@1.0.0
    inputs:
      tags: [{ ref: nodes.classify.outputs.category }]
```

Steps run in list order. A binding may only reference the trigger or an earlier step.

The syntax is illustrative and must be formalized in a versioned JSON Schema. YAML is an import/export convenience; store canonical validated JSON. Folder routing uses validated category-to-folder mappings, not raw model-generated filesystem paths. Define behavior for missing target folders, unknown categories and insufficient confidence. Default to Other or a review queue, not arbitrary folder creation. Workflow imports must require review of credentials, extensions, destinations and permissions before enabling.

### Event model

Canonical events include file.uploaded, file.updated, file.deleted and workflow.manual. Add scheduled events only when scheduler semantics are defined. File upload commits an outbox record with the file transaction; dispatcher turns it into runs/jobs using unique event/workflow version keys. Internal mutations carry origin and correlation ID. By default, workflow-generated mutations do not retrigger the same workflow. Apply a maximum chain depth and deduplication to prevent loops.

### Execution and state

Run states: queued, running, succeeded, failed, canceled, partial (later). Step states: pending, ready, running, succeeded, failed, skipped, canceled. Job states: queued, leased, succeeded, retry scheduled, dead, canceled. State transitions must be transactional and observable. Ready steps run when dependencies are met and their branch is selected. Parallel branches are deferred until execution semantics and limits are defined; sequential runs are sufficient for initial release.

Use a SQLite jobs table with atomic claim, worker identity, expiry and lease generation/fencing token. Renew leases while active; stale workers may not commit completion after ownership changes. Recover expired leases on startup and periodically. Use bounded concurrency per worker, per owner and per expensive node type. Set step timeout, maximum attempts, maximum output size and configurable backoff with jitter. Retry transient network/storage failures, not invalid config or permission failures. Store sanitized errors and duration. Cancellation is cooperative; external processes must have a hard timeout and termination policy.

Delivery is at least once. Exactly-once execution is not promised. Core actions use idempotency keys and transactional checks. External webhooks carry delivery IDs and may be duplicated; document receiver deduplication. A crash between an external effect and recording success may require manual reconciliation. Retrying a step must not silently reapply already completed actions. Manual rerun creates a new run by default; retry failed work against the same immutable version unless the user explicitly selects a new version.

### User-facing workflow operations

Create, validate, enable, disable, duplicate, test on a selected file, inspect runs, cancel, retry and export. Test mode must clearly distinguish dry-run validation from actual side effects. Show step timings, redacted errors, output previews and affected files. Disabling prevents new runs; explicitly choose whether to cancel existing runs. Retain logs and large artifacts according to configurable retention. Workflow failures never invalidate an already committed upload.

### Initial built-in node catalog

| Node | Inputs -> outputs | Milestone |
| --- | --- | --- |
| File uploaded | Event -> file reference/profile | 0.3 |
| MIME / size / profile filter | File metadata -> bool | 0.3 |
| OCR (external sidecar worker, see §11) | Image -> text, optional confidence | 0.3 |
| AI classify | Text or allowed image -> category | 0.3 |
| Add tags | File, tags -> updated metadata | 0.3 |
| Move to folder/category | File, destination -> folder ID | 0.3 |
| Rename | File, validated name -> display name | 0.3 |
| Set expiry | File/share, TTL -> expiry | 0.3 |
| Image transform | File -> derivative reference | 0.4 |
| Send webhook | Approved payload -> delivery result | 0.4 |
| Route storage | File, provider -> migration result | 0.4 |
| PDF extraction / summarization | File -> extracted text/summary | 0.5+ |
| Transcription / redaction | Media -> transcript or derivative | Future |

## 11. Extension platform

### Goals and trust tiers

Contributors should be able to implement a new processor without editing Nuxt or core backend code. Extensions are discovered through a versioned manifest; configuration UI is generated from schemas. Built-in nodes use the same conceptual interfaces as community nodes, allowing contracts to be exercised before public release.

Tier 1: trusted compiled C# built-ins registered via DI. Tier 2: external language-agnostic HTTP or process workers that implement a constrained protocol and run with separately managed isolation. Tier 3 (future): WASM sandbox for lightweight portable nodes. Do not load untrusted DLLs with AssemblyLoadContext, npm packages into the app, or arbitrary frontend JavaScript. A separate process alone is not a sandbox: restrict OS privileges, mounts, networking, CPU/memory and credentials. Never grant the Tessra service access to the Docker socket for convenience. In v0.4, administrators deploy extension workers themselves using documented Compose examples; Tessra registers compatible endpoints rather than executing arbitrary downloaded binaries.

**OCR is the first external worker.** In v0.3, Tesseract OCR ships as an optional first-party sidecar container (`tessra/ocr-worker`) that speaks a pre-release draft of the Tier 2 protocol, not as a binary inside the main image. This keeps native and ARM dependencies out of the core image and makes the protocol prove itself in real use before v0.4 freezes it publicly. The draft protocol may change incompatibly before v0.4. Because the first-party worker is versioned with the server, it can change alongside it.

### Extension contract

```json
{
  "id": "tessra.ocr",
  "name": "Tesseract OCR",
  "version": "1.0.0",
  "apiVersion": 1,
  "runtime": {"type": "external-http"},
  "permissions": ["files:read"],
  "nodes": [{
    "id": "extract-text",
    "kind": "processor",
    "name": "Extract text",
    "accepts": ["image/*"],
    "inputSchema": {
      "type": "object",
      "properties": {"file": {"type": "string", "format": "tessra-file-ref"}},
      "required": ["file"]
    },
    "configSchema": {
      "type": "object",
      "properties": {"language": {"type": "string", "default": "eng"}}
    },
    "outputSchema": {
      "type": "object",
      "properties": {"text": {"type": "string"}},
      "required": ["text"]
    }
  }]
}
```

Manifest examples are proposed, not final SDK. Use JSON Schema with a documented supported subset and explicit handling of unknown fields. Add UI hints for secrets, file selectors, provider selectors, multiline input and enums. A schema may not inject executable UI or HTML. Extension IDs are globally namespaced; node IDs are unique within an extension. Pin node versions in workflow revisions. Publish protocol and SDK compatibility separately from package version.

### Runtime protocol and permissions

Discovery/health endpoint reports API version and manifest. Invocation request includes run ID, step ID, node version, idempotency key, deadline, validated inputs and config, plus limited capability grants. Worker returns structured outputs, artifact references or a typed error (retryable vs permanent). Start with bounded synchronous HTTP calls; long-running async operation handles may be added later. Support cancellation where possible and reject oversized responses. Authenticate workers and Tessra mutually as appropriate; use TLS outside trusted local networks. Never expose the extension control endpoint publicly without authentication.

Files are delivered through short-lived, run-scoped capability URLs or bounded streams; do not mount the entire storage root. Extension outputs are treated as untrusted, validated and committed by core services. A move or tag permission is checked server-side and scoped to the run owner/file. Extension credentials are opt-in and narrowly scoped. External workers can retain data they receive, so permissions do not guarantee confidentiality outside an operator-controlled environment.

### Lifecycle

Register -> validate manifest and protocol -> show permissions and endpoint trust -> administrator approves -> configure -> enable -> use in workflows. Upgrades review changed permissions and compatibility. Running workflows use pinned versions; incompatible upgrades require explicit migration. Disable/remove must show dependent workflows and block new executions without corrupting history. Keep a previous version if required by active runs or fail with a clear missing-version error. Store extension source, version and digest; registry entries point to source, licenses, release artifacts, supported host versions and permissions.

### Registry and SDK

Start with a Git-hosted community index and example repositories. Registry is optional and never a runtime dependency. No automatic installation or automatic permission expansion. Provide C# abstractions for built-ins and language-neutral schemas plus TypeScript/Python examples for external nodes. Include a conformance harness that validates a manifest and invocation responses. Later add a scaffold CLI, curated signatures and WASM if demand warrants.

Storage extensions require a different high-trust contract because they can handle entire object lifecycles and credentials. Do not expose third-party storage plugins in the first public SDK; ship built-in adapters, then design a separately reviewed streaming adapter protocol.

## 12. AI and search

AI is optional and disabled by default. OCR can work independently. Provide a common AI provider abstraction supporting local Ollama-compatible inference first, then configured remote or OpenAI-compatible endpoints. Explicitly label what leaves the host, whether text or full image is sent, model, endpoint and estimated usage. Operators control allowed endpoints, timeouts, concurrency and optional budgets. No silent fallback to a hosted model when a local model fails.

Use constrained structured results for classification; validate category and confidence fields, bound text length, and fall back to review/Other. Uploaded text must be passed as untrusted data rather than instruction authority. Never let model output directly choose an unrestricted URL, path, shell command, credential or share policy. Preserve original files. Provide reprocessing, opt-out and deletion of AI-derived data.

Search progression: MVP filename and basic filters; v0.2 metadata/tags; v0.3 FTS5 for extracted text, titles and summaries; later semantic search with optional local embeddings. Use permission-filtered queries, escaped or structured search syntax, stable pagination, index rebuild and cleanup. Embeddings, OCR text and metadata inherit original file permissions. Do not add a vector database to default deployment.

## 13. UX and design system

Tessra should look like a polished modern developer tool, not an administrative template. Nuxt UI components are the baseline. Use neutral surfaces, restrained accent (proposed violet; final branding TBD), clear hierarchy, compact desktop layouts, responsive mobile layouts and accessible light/dark modes. Avoid excessive cards, decorative gradients and oversized dashboard metrics. Use semantic color tokens and consistent iconography. Files are the primary surface.

| Screen | Essential behavior |
| --- | --- |
| First-run setup | Bootstrap authentication, base URL, storage selection/test, first token |
| Login | Clear errors, accessible inputs, password recovery guidance |
| Files | List/grid, upload, sort/filter, search, pagination, selection and bulk operations |
| File detail | Preview, metadata, copy/download, shares, tags, processing history |
| Folders | Tree/breadcrumbs, drag/move with accessible alternative, folder creation |
| Shared links | Expiry, access type, revocation, password options later |
| Workflows | List, enable state, editor, validation, test and run history |
| Extensions | Installed and available, version, trust, permissions, settings |
| Settings | Profile, tokens, ShareX configuration, storage, limits, users, backup guidance |
| System | Health, storage usage, failed jobs, version, diagnostics |
| Docs | Setup, API, storage, automation, extension authoring, troubleshooting |

Use UDashboardGroup/Sidebar/Panel/Navbar, UTable, UFileUpload, USlideover, UForm, UModal, UCommandPalette and related primitives where supported by the installed Nuxt UI version. Generate workflow node forms from schemas using these primitives. Start with a step list; Vue Flow becomes the optional graph editor. Provide keyboard navigation, focus management, meaningful labels, non-color-only status indicators and accessible alternatives to drag-and-drop. Aim for WCAG 2.2 AA for core journeys and test manually.

Handle empty, loading, error, partial failure, offline and permission-denied states. Upload progress is distinct from processing progress. Use clear copyable error IDs and safe retry actions. Destructive operations show effects on shares, workflows and storage. Do not expose internal blob keys to normal users. Default logged-in route is Files; overview metrics are secondary. Public share pages are minimal, mobile-friendly and do not expose owner identity or metadata unless intentionally enabled. They include OpenGraph/Twitter card tags (title = display name, image/video URL for previewable media) so links unfurl in chat clients. Share pages are rendered by ASP.NET Core, not the SPA, so crawlers get the tags without executing JavaScript.

## 14. Deployment, operations and recovery

### Default distribution

Multi-stage Docker build: Node/pnpm builds static Nuxt assets; .NET SDK builds and tests backend; final non-root ASP.NET runtime contains backend and assets, with optional media tools only when needed. Publish AMD64 and ARM64 images, versioned immutable tags and a convenience latest tag. Use one exposed port (8080), one persistent `/data` mount, graceful shutdown and a health check. Static fallback must never shadow API, share or asset routes. API and web UI share an origin in production. Development uses Nuxt dev-server proxy to ASP.NET Core, preserving cookie and upload semantics.

```yaml
services:
  tessra:
    image: ghcr.io/tessra/tessra:0.1.0
    restart: unless-stopped
    ports:
      - "8080:8080"
    volumes:
      - ./data:/data
    environment:
      Tessra__BaseUrl: https://files.example.com
      Tessra__DataDirectory: /data
```

This image, tag and environment schema are planned, not currently verified. Provide a secure bootstrap secret via documented Docker secrets or a generated local setup procedure. Never include a default password. Support Nginx Proxy Manager, Caddy and Traefik; document upload body/time limits and trusted proxies. Document tunnel limits prominently: Cloudflare Tunnel and Cloudflare's proxy cap request bodies (100 MB on the free plan at the time of writing), which silently caps uploads below the configured Tessra limit for many home users. Resumable chunked uploads (0.2, docs/uploads.md) keep browser uploads under those caps; ShareX still uses the single-request endpoint. OCR and other heavy native tools do not ship in the main image (see §11). Provide Unraid Community Applications template when packaging is stable.

| Persistent location | Purpose |
| --- | --- |
| /data/db/ | SQLite database and sidecar files |
| /data/blobs/ | Local object storage |
| /data/keys/ | Data Protection and credential key material |
| /data/temp/ | Bounded temporary files |
| /data/config/ | Optional operator configuration |

Advanced deployment later: independently scalable .NET worker, PostgreSQL, shared S3, shared key ring and coordinated migrations. Do not advertise multi-instance SQLite on network filesystems. PostgreSQL requires provider-specific EF migrations and integration tests. Default deployments remain single-instance with no Redis, external database or required AI service.

### Operational configuration

Define and document base URL, trusted proxies, allowed origins, data directory, size/quotas, processing concurrency, retention, public share defaults, provider credentials and log level. Environment overrides should have documented precedence; secrets can be loaded from mounted secret files. Validate configuration on startup without leaking values. Refuse unsupported database or storage configuration with actionable errors. Readiness checks DB and required storage configuration; avoid expensive remote checks on every health probe. Liveness only detects process failure.

### Backup and recovery

Provide a CLI or documented maintenance procedure to quiesce writes/workers, create a consistent SQLite backup using supported backup mechanisms (not copying a live database alone), capture referenced blobs and key material, and record manifest/version/checksums. For S3, use a documented independent backup or versioning policy; versioning alone is not a complete backup. Export configuration with secrets handled separately. Restore into a clean compatible installation, validate checksums, run migrations, verify representative shares and reconcile orphan/missing objects. Test recovery before each major release. Define retention and encryption for backups; never expose backups via public routes.

Upgrades: back up first, pin version, apply migrations under exclusive coordination, start services, run health and smoke tests. Rollback may require restoring the prior database and blobs if schema changes are irreversible; document it. No mandatory auto-updates. Provide release notes, migration notes, supported upgrade paths and health diagnostics.

## 15. Quality, performance and testing

### Proposed engineering targets (not benchmarks)

- Idle installation should be suitable for a typical home server; measure memory/CPU on a documented 2 vCPU, 2 GiB reference environment with AI disabled before setting a hard budget.
- Default upload limit proposed at 100 MiB, configurable; test at least 1 GiB uploads on a configured test instance with no intermediary body limit (direct or through a self-managed reverse proxy, not a request-capped tunnel). Memory growth must not be proportional to complete upload size. Document proxy/storage limits.
- Local metadata API p95 target below 200 ms for common operations with 10,000 files on reference hardware, excluding file transfer and expensive indexing. Benchmark and revise from real evidence.
- Upload response is sent after durable storage/metadata commit, not after OCR or AI. Worker concurrency must not starve interactive API requests.
- Recovery tests must show queued work survives restart and expired leases recover without duplicate committed core effects.
- Test Unicode filenames, very long names, zero-byte files, unknown MIME, interrupted uploads, concurrent quota enforcement, range reads and storage failure.

### Verification matrix

| Test level | Coverage |
| --- | --- |
| Unit | Domain rules, policy decisions, graph validation, bindings, retry classification |
| Integration | Real SQLite migrations, transactions, Identity, storage contract, range requests, API errors |
| Contract | OpenAPI/client consistency, ShareX import/upload, extension manifests, runtime protocol |
| End-to-end | Setup, login, upload, file actions, share/revoke, workflow and extension UI |
| Security | IDOR, CSRF, XSS, path traversal, SSRF, token redaction, malicious uploads |
| Resilience | Kill during upload/job/migration, lease expiry, disk full, S3 failure, backup restore |
| Performance | Concurrent uploads, large streams, search, queue pressure, CPU isolation |
| Packaging | AMD64/ARM64 images, non-root runtime, reverse proxy, upgrade from previous release |

Use actual temporary SQLite files rather than relying solely on an in-memory substitute. Test object-store behavior against real service-compatible fixtures. Use deterministic fake AI/OCR providers for core tests; optional live integrations test actual model/tool compatibility. No live API keys in CI by default. Fuzz graph and manifest parsers and enforce limits. Generate an SBOM, scan dependencies/container images and publish reproducible build instructions where feasible.

Observability: structured logs with request/run/step correlation IDs; metrics for upload bytes, request latency, queue depth, retries, lease age, processing duration, storage failures and disk space. Provide a redacted diagnostics export; telemetry is opt-in only. No automatic cloud log shipping.

## 16. Roadmap and initial backlog

| Milestone | Outcome | Exit gate |
| --- | --- | --- |
| 0.0 Architecture spike | Confirm Nuxt SPA served by ASP.NET Core, same-origin cookie auth, streamed .NET upload and local/S3 adapter | One real ShareX upload through a minimal container; ADRs recorded |
| 0.1 MVP | Dependable self-hosted uploader | All MVP acceptance criteria pass; tested backup/restore and install guide |
| 0.2 File manager | Daily-use library | Folders/tags, search, multi-user security, bulk actions, derivatives and trash tested |
| 0.3 Automation preview | Distinctive intelligent organization | OCR -> classify -> move/tag works locally; crash/retry tests; multiple storage destinations |
| 0.4 Extension preview | Third-party authoring | One independent external node works using only published protocol; permission and upgrade tests |
| 0.5 Advanced workflows | Flexible visual automation | Validated DAG branching, scheduler, templates, imports/exports, concurrency tests |
| 1.0 Stable | Trustworthy long-term deployment | Stable APIs, docs, migration/security/accessibility review and recovery drill |

### Implementation backlog in dependency order

| ID | Work item | Depends on | Done when |
| --- | --- | --- | --- |
| A01 | Scaffold Nuxt SPA and .NET solution; dev proxy | None | Both dev servers run and API client works |
| A02 | SPA static build and ASP.NET asset serving | A01 | Deep links work; fallback never shadows API, share or deletion routes |
| A03 | CI, formatting, analyzers, SDK pinning, ADRs | A01 | Clean checkout passes checks |
| A04 | EF schema, migrations and persistent data configuration | A01 | Empty and previous DB migrate; restart test |
| A05 | Bootstrap, local Identity, session and token auth | A04 | Security integration tests pass |
| A06 | Storage interface, local and S3 adapters | A01 | Common streaming contract tests pass |
| A07 | Files, shares, quotas and upload outbox | A04,A05,A06 | Upload is crash-safe, stable link returned |
| A08 | Safe download/raw share routes and revocation | A07 | Range/security tests pass |
| A09 | Dashboard, file detail and browser upload | A02,A07,A08 | Core end-to-end flows pass |
| A10 | Upload token management and ShareX config generation | A05,A07 | Real ShareX capture verified |
| A11 | Docker, health, backup, restore and self-host docs | A02,A04,A09,A10 | Fresh install and recovery verified |
| A12 | Folders, tags, search, multi-user and trash | 0.1 | Owner isolation and lifecycle tested |
| A13 | Durable queue and outbox dispatcher | A07 | Crash, lease and duplicate-effect tests pass |
| A14 | Workflow schema, registry and executor | A13 | Versioned run and validation tests pass |
| A15 | OCR, local AI, move/tag and searchable text | A12,A14 | End-to-end classification succeeds and invalid results rejected |
| A16 | Sequential editor, run history and retry UI | A14,A15 | Non-developer can configure and diagnose workflow |
| A17 | External protocol, schemas, SDK and registry | 0.3 | Independent sample worker passes conformance |

The 0.0/0.1 priority is shipping a reliable vertical slice, not creating empty abstractions for every future feature. Build seams for storage and processing now, but defer the full extension loader and graphical editor until their behavior can be proven with real use cases.

### Long-term candidates, not commitments

- Additional storage adapters, storage policy automation, cold storage and migration between installations.
- OCR for PDFs, richer document extraction, audio/video transcription, optional local semantic search, smart collections and duplicate detection.
- Image/video conversion, watermarking, configurable derivative policies, safe redaction review, optional malware scanning.
- Shortened links, vanity slugs, custom share templates, multiple custom domains, public upload requests with strong abuse controls.
- OIDC providers, MFA, team workspaces, delegated administration and richer share permissions.
- CLI and additional upload clients, webhook events, event-stream API and migration tools for existing uploaders.
- WASM extensions, reusable sub-workflows, parallel branches, manual approval nodes, version diffing and workflow template gallery.
- PostgreSQL, independent worker scaling and optional direct-to-S3 uploads. (Resumable chunked uploads shipped in 0.2; see docs/uploads.md.)

Prioritize by user demand, security cost, implementation complexity and maintenance burden. Avoid building a general-purpose n8n replacement or enterprise distributed system without evidence.

## 17. Open-source governance and documentation

### Licensing and contribution model

Proposed: AGPL-3.0-only for the server/frontend application and MIT for public SDKs and protocol examples, with SPDX identifiers and clear per-directory licensing. Final selection belongs to the maintainer after reviewing ecosystem compatibility and goals. Apache-2.0 is an alternative if broad commercial embedding is preferred. Review dependency and media-tool distribution licenses (particularly FFmpeg build configuration and native libraries). No legal conclusion about extension linking is assumed; keep the external protocol boundary clear.

Maintain README, CONTRIBUTING, CODE_OF_CONDUCT, SECURITY, LICENSE, changelog and ADRs. Use issue templates for bugs, feature requests, provider compatibility and extension submissions. Require reproducible reports and sanitized logs, never secrets or private file contents. Define a private vulnerability-report channel and supported versions. Start with maintainer-led governance and transparent decisions; add maintainers through demonstrated contributions. Use a DCO or lightweight contribution policy if desired; decide before accepting external PRs.

### Documentation structure (Nuxt Content)

Getting started: introduction, quickstart, ShareX, browser uploads. Self-hosting: Docker, Unraid, reverse proxies, environment variables, upgrades, backup/restore, troubleshooting. User guide: files, folders, tags, sharing, profiles, search. Storage: local, S3, provider matrix, migration. Workflows: concepts, nodes, examples, error handling and AI privacy. Extensions: installing, permissions, authoring, manifests, protocol and conformance. API: auth, uploads, files, shares and error conventions. Development: setup, architecture, testing, release process. Keep versioned docs for stable contracts and publish examples that CI can validate.

### Branding and distribution

- tessra.dev: public landing page and project information.
- docs.tessra.dev: optional dedicated public docs deployment; docs may also be under /docs.
- demo.tessra.dev: optional sandbox with sample data and strict abuse limits; no anonymous unrestricted file hosting.
- extensions.tessra.dev: optional future community index UI.
- GitHub and GHCR: proposed source, releases and images; organization/repository availability not verified.

None of these domains may be required by an installed instance. Keep the product brand independent of ShareX and individual AI services. Document which features need external network access.

## 18. Risks, decisions and release checklist

### Decision register

| Decision | Status | Rationale / follow-up |
| --- | --- | --- |
| Nuxt, Nuxt UI, Nuxt Content | Confirmed direction | Dashboard is a Nuxt SPA; docs are a separate Nuxt Content site |
| C# / ASP.NET Core backend | Confirmed direction | User comfortable with C#; stronger backend separation |
| Modular monolith | Proposed baseline | Minimize deployment and contribution overhead |
| Static SPA served by .NET | Proposed, spike required | One process/container; docs deliberately excluded from the image |
| UUIDv7 internal IDs | Proposed baseline | `Guid.CreateVersion7()`; SQLite representation via ADR |
| Origin check + custom header CSRF | Proposed baseline | Same-origin SPA; ADR records final choice |
| Linear workflows until v0.5 | Proposed baseline | DAG arrives as a new schema version with migration |
| OCR as first-party sidecar worker | Proposed baseline | Exercises the extension protocol before v0.4 |
| SQLite first, PostgreSQL later | Proposed baseline | Simple home-server installs; separate provider tests later |
| EF Core and ASP.NET Identity | Proposed baseline | Verify packages and auth flows |
| Local + S3 MVP | Confirmed product intent | Test compatibility rather than assume all vendors |
| Durable job queue and DAG | Proposed baseline | Recovery and typed composition |
| External worker SDK before WASM | Proposed baseline | Language freedom, controllable trust boundary |
| Private-by-default browser; explicit ShareX profile choice | Proposed baseline | Avoid surprising public exposure |
| AGPL core / MIT SDK | Open maintainer decision | Review licenses before publishing |
| Accent, name treatment, URL format | Open design decision | Validate usability and branding |

### Principal risks

| Risk | Mitigation |
| --- | --- |
| Scope overwhelms a solo maintainer | Milestone gates, usable uploader before advanced graph/SDK |
| Docs and app versions drift | Docs site versioned per release; app links to matching docs version |
| Tunnels/proxies cap upload size below Tessra's limit | Prominent proxy docs, clear ShareX error message, resumable uploads in the web app (0.2) |
| Large files exhaust memory/disk | Stream, quota reservation, limits, reconciliation |
| SQLite write contention | WAL, short transactions, bounded worker concurrency; measure before PostgreSQL |
| Extension compromise or data exfiltration | Out-of-process isolation, explicit permissions, no automatic executable installs |
| AI classification errors or prompt injection | Constrained outputs, review fallback, no model-controlled arbitrary operations |
| Broken share links during migrations | Immutable logical identity, copy/verify/switch/cleanup |
| Native media dependencies complicate ARM builds | Optional tools, platform CI, dependency/license review |
| Two-language API drift | Generated client, OpenAPI compatibility checks |
| Data loss on upgrades | Tested consistent backup and migration/restore path |

### Definition of done for a release

- [ ] All milestone acceptance tests pass on supported platforms.
- [ ] Fresh installation, restart, upgrade and backup/restore verified.
- [ ] Security-sensitive changes reviewed and threat model updated.
- [ ] Public API/SDK breaking changes documented; generated client synchronized.
- [ ] User docs, migration notes, config reference and troubleshooting updated.
- [ ] Container image runs non-root, health probes work, architecture tags tested.
- [ ] No secrets or user content in logs, fixtures or release artifacts.
- [ ] Known limitations and unsupported configurations clearly disclosed.
- [ ] Release notes, license notices, dependency checks and SBOM prepared.

### Decisions still requiring implementation evidence

The repository was inspected on November 27, 2026 and contained only this specification; exact Nuxt and .NET versions are pinned by the 0.0 spike. SPA static serving must be prototyped; actual upload limits and throughput must be benchmarked. Provider compatibility, ShareX configuration syntax, package choices, container image names, SDK protocol details and license decisions require verification before release. No example in this document constitutes working deployed code. No calendar deadlines, staffing assumptions or development cost estimates are imposed.

### Maintaining this document

Keep this file at the repository root as `PROJECT.md`. Record a dated summary of substantive changes in its version line. Treat it as a living specification rather than a backlog of every possible idea. Update the milestone gates when requirements change; record major architecture changes in dated ADRs; link detailed API schemas and extension specifications once implemented. Implementation issues should reference the relevant requirement ID or section. Do not claim a capability is complete until its acceptance test and documentation are complete.

**North star:** uploading a file is the beginning of what happens to it, not the end.
