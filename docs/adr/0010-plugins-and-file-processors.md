# ADR 0010: Plugins and file processors

- **Status:** Accepted for 0.2
- **Date:** 2026-11-30

## Context

Thumbnails are the first of many jobs that derive something from a file: metadata, OCR, transcripts, classification. Avenvail will be open source, and contributors should be able to add such work without editing core code. The original project specification ruled out loading untrusted assemblies at runtime.

## Decision

- **Contracts in their own assembly.** `Avenvail.Plugins` holds everything a plugin needs: `IAvenvailPlugin`, `IJobHandler`, `IFileProcessor`, event names and result types. It depends only on the ASP.NET Core shared framework. Plugins never reference `Avenvail.Api`.
- **Compiled in, discovered automatically.** Plugins are class libraries referenced by the server at build time. At startup Avenvail loads every library that depends on `Avenvail.Plugins` and calls each `IAvenvailPlugin.Configure`. A plugin can be disabled with `Avenvail:Plugins:{id}:Enabled=false`. Ids are namespaced, and job and processor ids must start with their plugin's id.
- **File processors are pure.** A processor gets the file's detected type, name and size plus a seekable stream of the original, and returns derivatives and facts. Core queues it in the upload transaction, retries it, validates the output (kind, content type allowlist, 10 MiB cap), stores derivatives as blobs with the reservation pattern from ADR 0007, replaces older output and records the outcome per file and processor (`ProcessorRuns`).
- **Derivatives follow the file.** A `Derivatives` row links a file, a kind and a blob. Derivative routes (`/api/v1/files/{id}/thumbnail`, `/s/{token}/thumbnail`) use the same authorization and serving rules as the original. Deleting a file deletes its derivatives. Backups include them because they are ordinary active blobs.
- **Versioned backfill.** The recurring `process-backlog` job queues each processor for active files it hasn't seen at its current `Version`, so new processors and changed ones reach existing files.
- **Images are the first plugin.** `Avenvail.Plugins.Images` uses SkiaSharp (MIT) to make an upright WebP thumbnail of at most 800 px with no metadata, and MetadataExtractor (Apache 2.0) to read the date taken. It refuses images over 100 megapixels before decoding.

## Consequences

- Adding a plugin means a rebuild. That keeps untrusted code out of a running server, at the cost of convenience; out-of-process workers could later cover plugins in other languages.
- Plugins share the server's process and trust. Review is the control.
- Only the `thumbnail` kind is shown in the UI today. Other kinds are stored and cleaned up but not yet served.

## Amendment (ADR 0012)

Plugins report a release version (their assembly's informational version), which workflow history records. Workflow nodes and connection types are registered as a serializable descriptor plus an executor, so the editor and validation never need to create an executor.
