# ADR 0021: Page-sized search entries for long text

- **Status:** Accepted
- **Date:** 2026-12-09

## Context

ADR 0013 indexed each text attachment as one `SearchEntries` row. Document text and OCR can be up to 1 MiB, and FTS5's `snippet()` tokenizes the whole row again to build the line under a result, so searching long documents was slow (0.4 to 1.2 s for six hits in a low-memory test). Ranking was weak for the same reason: bm25 normalizes by row length, but Best match only used fixed weights per source, so one mention in a 300-page PDF scored the same as a short note about the topic. Search syntax (ADR 0014) and per-file matching had to keep working.

## Decision

- **Attachments are indexed in parts.** `SearchChunks.Split` cuts the text into entries of about 4,000 characters, at a paragraph, line or space where it can. Text with form feeds is split at them first and each entry records its page; native PDF text now puts a form feed between pages. Each entry after the first starts with the last ~200 characters of the one before, so short phrases across a boundary still match within one entry. Short text stays one entry, as before.
- **New columns** on `SearchEntries`: `Part`, `Page` and `Hash` (SHA-256 of the indexed text). Names, tags and fields are unchanged. The update trigger now fires only when `Body` changes, so moving entries doesn't touch the FTS index.
- **Cap.** The first 1 MiB of characters of an attachment is indexed.
- **Unchanged text isn't reindexed.** When an attachment is replaced (Process again, a workflow writing the same name) and the new text has the same hash, its entries are moved to the new attachment instead of being deleted and inserted again.
- **Snippets for chosen entries only.** Match details first pick, per file and source, the entry with the best bm25 rank (one `GROUP BY` with `MIN(rank)`), then call `snippet()` only for those entries' rowids.
- **Best match tie-breaker.** The score is the source weights times 100 plus a bucket (0 to 99) from the bm25 rank of each word's best entry. Source weights still decide first, so a name or tag match always outranks body text; among files matching in the same kind of place, denser matches come first. The cursor keeps encoding the integer score.
- **Upgrade.** The migration adds the columns, marks short attachment entries (no form feed, at most 4,000 characters) as already split, and queues `search.reconcile` when longer ones exist. Reconcile splits any attachment entry without a hash from the text already in the index, one entry at a time in batches of 200, so it never reads storage or holds many documents in memory. Until then those entries are searched whole, as before. Down migrations join the parts back into one entry per attachment.

## Measurements

30 files with 200-page document text each (about 500 KB, random 5,000-word vocabulary), in a cloud container, median of 5, full list request including the count and match details:

| Search | Before | After |
| --- | --- | --- |
| A word on a quarter of the pages (`invoice`) | 81 ms | 27 ms |
| Same, Best match | 109 ms | 37 ms |
| A word on nearly every page | 104 ms | 82 ms |
| Same, Best match | 140 ms | 126 ms |
| Two common words | 169 ms | 114 ms |
| Two common words, Best match | 222 ms | 182 ms |

Searches that match nearly every page gain least, because ranking still visits each matching entry; the `snippet()` cost no longer grows with document length.

## Consequences

- The line under a result comes from the best page, and can name the page for PDFs read after the update; older PDFs get page numbers after Process again.
- The index grows by the overlap (about 5% of long text) plus a few columns per entry.
- A phrase longer than the overlap that crosses a part boundary isn't found as a phrase; its words still match.
- Hosted OCR text doesn't mark pages yet, so it's split by size only.
- Semantic search (ADR 0013 phase 4) can attach vectors to these entries rather than to whole documents.
