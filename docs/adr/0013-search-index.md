# ADR 0013: One search index for everything stored about a file

- **Status:** Accepted for 0.7
- **Date:** 2026-12-02

## Context

Search covered file names (`LIKE`) and text attachments (the FTS5 table `AttachmentSearch`). Workflows now write useful text into fields, such as AI alt text, and tags carry meaning too, but neither was searchable. The goal is that every meaningful piece of information stored about a file can be found, while Avenvail stays a single process with a single SQLite file. The plan was reviewed and approved on 2026-12-02 in four phases: fields and tags (this ADR), search syntax and a filter builder, OCR text, and semantic search.

## Decision

- **Stay on SQLite and FTS5.** No new database or service. Search sits behind `ISearchIndex`, so another engine (Postgres for multi-instance installs) could be added later by implementing it. All engine-specific SQL lives in `SqliteSearchIndex`.
- **One entry per source.** `SearchEntries` holds one row per searchable thing on a file: its name, each tag, each searchable field value (list items joined by newlines), and each text or Markdown attachment. Each row has `FileId`, `OwnerId`, `Source` (`name`, `tag`, `field`, `attachment`), `SourceId` and `Body`. The FTS5 table `SearchEntriesFts` indexes `Body` as external content, kept in step by three triggers. These triggers only mirror the content table into the FTS index; deciding what is indexed stays in application code. A regular table gives indexed lookups by file and by source, which the earlier FTS-only table could not.
- **Matching is per file.** Every word must match (as a prefix) in some entry of the file, not necessarily the same one, so `docker connection refused` finds a file tagged *docker* whose attachment says "connection refused". Quoted phrases must match within one entry. A word or phrase after `-` excludes the file if any entry matches. Substring matching on names is kept as an alternative. Each file is returned once. The parser only emits quoted words, so input is never read as FTS syntax.
- **Searchable fields.** Text, long text, choice, list and link fields can be searched by word; number, date and yes/no fields stay filter-only. `FieldDefinition.Searchable` (Include in search) is on by default except for links. It controls word search only: structured `field.{id}` filters work either way, and values and workflows are unaffected.
- **Maintenance in the same transaction.** `AvenvailDbContext.SaveChanges` inspects tracked changes before saving: new, renamed, trashed, restored or deleted files; tag links; renamed or deleted tags; field values; fields whose type or Include in search changed, or that were deleted. After the save it rewrites the affected entries in the same transaction, opening one if the caller hasn't. Tag and field changes rewrite only that tag's or field's entries. Attachments are indexed explicitly where they are written, because their text lives in storage. The one bulk update that bypasses tracking (discarding an intake upload) refreshes explicitly. Test runs only simulate writes, so they never reach the index.
- **Reconciliation.** `search.reconcile` (every 6 hours) compares the name, tag and field entries with what the tables say, and refreshes files with missing, stale, duplicate or orphaned entries. Attachment entries are checked against their attachments, and missing ones are read back from storage in batches. Rebuild replaces name, tag and field entries in one transaction and then adds attachments in batches; if it stops part way, reconcile finishes it.
- **Ownership is checked twice.** Queries always run inside the caller's owner-scoped file query. Entries also carry `OwnerId` and every FTS lookup is filtered by it, as defense in depth. Match details are built only for files on the caller's page, and tag, field and attachment names are looked up with the caller's owner id.
- **Results explain themselves.** The file list returns up to 3 matched sources per file (`kind`, `sourceId`, `sourceName`, snippet parts with hit flags, and the workflow step that made an attachment). Snippets come from FTS5 `snippet()` and are capped at 240 characters; the UI renders them as text, never HTML.
- **Migration.** `AddSearchEntries` creates the new tables, copies attachment entries from `AttachmentSearch` without reading storage, fills names, tags and fields in SQL, and drops the old table, all in the migration's transaction. If it fails nothing changes. Down migrations restore `AttachmentSearch` from the attachment entries.

## Measurements

Seeded libraries, measured in a cloud container on 2026-12-02 with `SearchBenchmarks` (`AVENVAIL_SEARCH_BENCH=<files>`). Each file has 3 tags, 4 field values (25-word alt text, a 5-item list, an 8-word note, a number) and, for half the files, 320 words of OCR text.

| Operation | 10,000 files | 100,000 files |
| --- | --- | --- |
| Migration (copy attachment entries, index names, tags and fields) | 1.6 s | 14.1 s |
| Search: Common word (`onkahi`) | 62 ms | 543 ms |
| Search: Mid-frequency word (`onlo`) | 32 ms | 334 ms |
| Search: Rare word (`fogutafo`) | 16 ms | 86 ms |
| Search: Two-letter prefix (`ub`) | 134 ms | 1.5 s |
| Search: Three words across sources (`nesa irvihi vizemi`) | 31 ms | 265 ms |
| Search: Phrase (`"foonlo nenekane"`) | 21 ms | 99 ms |
| Search: Word minus a common word (`onlo -onkahi`) | 61 ms | 555 ms |
| Search: File name substring (`le-1234`) | 15 ms | 67 ms |
| Search: No match (`zzzzqqq`) | 9 ms | 56 ms |
| Save: add a tag to one file (median of 5) | 7 ms | 5 ms |
| Save: rename one file (median of 5) | 6 ms | 4 ms |
| Save: rename a tag | 56 ms | 195 ms |
| Save: turn off Include in search for a field | 236 ms | 2.1 s |
| Save: turn it back on | 253 ms | 2.3 s |
| Reconcile with nothing to fix | 676 ms | 5.8 s |
| Rebuild from scratch (attachments read back from storage) | 5.1 s | 47.1 s |

At 10,000 files a tag is on about 140 files and the database grows from 69 MB to 115 MB; at 100,000 a tag is on about 1,450 files, 50,233 files have OCR text (119 MB), and the file grows from 674 MB to 1,135 MB (before any `VACUUM`). The migration runs once, at startup.

Search times are medians of 5 and include the total count, the first page of 60 and the match details. The common word matches 64% of files, the mid-frequency word 37%, the two-letter prefix 95% and the rare word 0.4%.

## Consequences

- Fields and tags are searchable with no new service, and OCR text (stored as attachments) needs no further work to be found.
- The index costs roughly the size of the indexed text again in the database file.
- Searches that match most of the library are the slowest case (0.5 to 1.5 s at 100,000 files), because the total count visits every match. Selective searches stay under about 300 ms. If that matters in practice, phase 2 can cap the count or skip it for broad prefixes.
- Turning Include in search on or off for a field used on every file takes about 2 s at 100,000 files, inside the request.
- Phase 2 adds `key:value` syntax, a filter builder and Best match ranking on top of `SearchQuery` and `ISearchIndex`. Semantic search (phase 4) adds vectors beside these entries, filtered by the same ownership rules.
