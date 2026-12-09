# ADR 0021: Search text in passages

- **Status:** Accepted
- **Date:** 2026-12-09

## Context

[ADR 0013](0013-search-index.md) put one row per searchable thing in `SearchEntries`, text included, and measured it with attachments of 320 words. Extracted document text is much longer: an attachment can hold 1 MiB. With such text in the index, three things were slow:

- **Best match** compared a tag entry's text inside a `GROUP BY` aggregate, so SQLite carried the text of every matching entry, whole documents included, through a temporary sort. The dashboard sorts by Best match whenever a search has words, and searches as you type.
- **Match reasons** called FTS5 `snippet()` on every matching entry of the files on the page. It reads and tokenizes the entry's whole text.
- **Short prefixes.** Every word is a prefix query, run for the count, the page, the scores and the reasons. Without a prefix index, FTS5 merges every term that starts with the prefix, and that work grows with the text indexed.

Semantic search is still planned (phase 4 of ADR 0013). It needs text in pieces small enough to embed.

## Decision

- **Scores never read text.** An exact tag match is found by comparing the entry's tag id with the tags of that name. Best match fetches the page's rows by the ranked ids instead of running the search filter again.
- **Text lives in passages.** `SearchEntries` keeps one row per source but no text. The FTS5 table `SearchPassages` holds the text and its own content (it is not an external content table, so no triggers keep it in step). A passage's rowid is its entry's id shifted left 16 bits, plus the passage's position in the entry. A match therefore finds its entry by arithmetic, `rowid >> 16`, and the many passages of one document all look up the same narrow row.
- **Only attachment text is split.** Names, tags and field values (at most 20,000 characters) stay one passage. Attachment text is cut into passages of at most 1,600 characters, at a line break if there is one in the second half of the passage, otherwise between words, otherwise anywhere. Each passage starts up to 160 characters before the previous one ended, at a word boundary if there is one, so text written without spaces overlaps too.
- **Matching is unchanged.** Every word must match somewhere on the file, and a phrase within one source. A phrase now has to fit in one passage, which the overlap ensures for phrases up to about 160 characters across a cut.
- **Reasons in two steps.** One query finds, for the files on the page, the best-ranked passage of each matching entry. A second computes snippets for the passages chosen (up to 3 per file), so a snippet tokenizes one passage, not a document. The second query hides the rowid list from the planner with a unary `+`: otherwise SQLite runs the match once for each passage, which for a broad prefix repeats the term merge every time.
- **Prefix indexes** for two and three letters (`prefix='2 3'`), the lengths typed on the way to a word.
- **Entries with their text.** The view `SearchEntryTexts` shows each entry with its first passage. An `INSTEAD OF INSERT` trigger on it adds an entry and its passage, so names, tags and fields are still written and reconciled with set-based SQL. A trigger on `SearchEntries` deletes an entry's passages with it.
- **Migration.** `AddSearchPassages` copies every entry's text into `SearchPassages` as one passage, which indexes it again, and drops the text column. Nothing is read from storage and search works throughout. It makes the `search.reconcile` job due, and reconcile splits attachment text that is still in one passage. A reconcile that stops part way continues next time. The down migration restores the previous tables; attachments already split are left for the older version's reconcile, which it makes due, to read back from storage, because overlapping passages can't be joined again in SQL.

### Not chosen

- **One row per passage in `SearchEntries`**, text included. Every matching passage then looks up a wide row. In a scratch database with 550 MB of text, a two-letter prefix took 1,032 ms to resolve to files, against 243 ms with whole documents.
- **Prefix indexes alone.** They fix short prefixes but not snippets or the size of what a match drags along.
- **A minimum prefix length** (words under three letters match whole words only). It costs nothing but changes results, and hurts languages written without spaces, where a short prefix is a meaningful search.
- **PostgreSQL.** The slow queries were query shapes, not engine limits: `ts_headline` also parses the whole document, ranking reads every matching row's vector, and a `tsvector` is limited to 1 MB and 16,383 positions. It stays what ADR 0013 said: an engine that can be added behind `ISearchIndex` for installs that need several instances.

### Semantic search

A passage is the unit to embed, and its rowid identifies it for as long as its attachment's text is unchanged. Vectors can be stored beside passages, keyed by passage rowid and model, and deleted by the same trigger. Offsets into the source text and content hashes (to skip embedding unchanged passages) are left until a feature reads them; a rebuild can produce both.

## Measurements

Measured on a developer machine on 2026-12-09 with `SearchBenchmarks`. Search times are medians of 5 and include the total count, the first page of 60 and the match reasons.

With `AVENVAIL_SEARCH_BENCH=20000 AVENVAIL_SEARCH_BENCH_LARGE=400`: 20,000 files as in ADR 0013, 400 of them with about 1 MB of text each (404 MB of text in 10,158 attachments).

| Operation | Before | Scores without text | Passages |
| --- | --- | --- | --- |
| Search: Common word | 233 ms | 223 ms | 187 ms |
| Search: Rare word | 243 ms | 277 ms | 32 ms |
| Search: Two-letter prefix | 1.4 s | 1.3 s | 190 ms |
| Search: Three words across sources | 379 ms | 363 ms | 207 ms |
| Search: Phrase | 199 ms | 201 ms | 42 ms |
| Search: Word minus a common word | 219 ms | 202 ms | 249 ms |
| Search: Best match, common word | 1.8 s | 222 ms | 258 ms |
| Search: Best match, mid-frequency word | 1.6 s | 169 ms | 198 ms |
| Search: Best match, three words across sources | 3.8 s | 386 ms | 276 ms |
| Search: A page of large documents, newest first | 225 ms | 225 ms | 32 ms |
| Search: Best match, a page of large documents | 1.4 s | 243 ms | 43 ms |
| Search: Best match, two words in large documents | 2.8 s | 356 ms | 178 ms |
| Save: rename a tag used on 287 files | 64 ms | 66 ms | 69 ms |
| Save: turn off Include in search for a field on 20,000 files | 392 ms | 430 ms | 627 ms |
| Save: turn it back on | 504 ms | 349 ms | 464 ms |
| Reconcile with nothing to fix | 1.2 s | 1.1 s | 1.2 s |
| Rebuild from scratch (attachments read back from storage) | 27.9 s | 26.5 s | 55.6 s |
| Migration to passages | | | 17.6 s |
| First reconcile after it (splits 10,158 texts) | | | 73.1 s |

The index has 149,810 entries in 437,168 passages. The database file was 1,258 MB before the migration and 1,290 MB after it. After the split and a rebuild it was 1,349 MB, 177 MB of that free pages.

With `AVENVAIL_SEARCH_BENCH=20000` alone (no large text; half the files have 320 words of OCR text, which is two passages):

| Operation | Before | Passages |
| --- | --- | --- |
| Search: Common word | 142 ms | 107 ms |
| Search: Rare word | 48 ms | 37 ms |
| Search: Two-letter prefix | 326 ms | 134 ms |
| Search: Three words across sources | 82 ms | 64 ms |
| Search: Best match, common word | 230 ms | 161 ms |
| Search: Best match, three words across sources | 102 ms | 82 ms |
| Save: turn off Include in search for a field on 20,000 files | 406 ms | 580 ms |
| Reconcile with nothing to fix | 1.1 s | 1.2 s |
| Rebuild from scratch | 5.7 s | 7.4 s |
| Migration to passages | | 4.1 s |
| First reconcile after it (splits 10,141 texts) | | 12.4 s |

The database file went from 231 MB to 256 MB.

## Consequences

- Search time no longer depends on how long a document is. A word that is in most passages of many long documents still costs more than a rare one, because every matching passage is visited: the common-word rows above are where passages are no faster, or slightly slower, than whole documents.
- The database stays about the same size: overlaps and prefix indexes add to it, and the text is no longer stored outside the index.
- Upgrading indexes all text again in the migration, at startup (about 4 s for each 100 MB of text here), and the first reconcile afterwards splits long text in the background, a transaction for at most 512 KiB of text or one attachment. The server does not answer requests until the migration ends, which on slow disks or with gigabytes of text can be minutes: long enough to matter to a start-up health check. Search works once it is up. Freed pages are reused, but the file does not shrink without a `VACUUM`.
- A quoted phrase longer than the overlap that happens to cross a cut is not found.
- Rebuilding takes about twice as long, since passages are indexed three times over (words, and prefixes of two and three letters). Rebuild makes the passages table again from its own definition instead of emptying it, which would index the text once more to remove it.
- Changing Include in search for a field on every file is about half again slower, because each removed entry deletes its passage through a trigger.
- Reconcile also checks that each attachment larger than one passage has a second one.
