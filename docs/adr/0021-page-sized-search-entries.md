# ADR 0021: Page-sized search entries for long text

- **Status:** Accepted
- **Date:** 2026-12-09

## Context

ADR 0013 indexed each text attachment as one `SearchEntries` row. Document text and OCR can be up to 1 MiB, and FTS5's `snippet()` tokenizes the whole row again to build the line under a result, so searching long documents was slow (0.4 to 1.2 s for six hits in a low-memory test). Ranking was weak for the same reason: bm25 normalizes by row length, but Best match only used fixed weights per source, so one mention in a 300-page PDF scored the same as a short note about the topic. Search syntax (ADR 0014) and per-file matching had to keep working.

## Decision

- **Attachments are indexed in parts.** `SearchChunks.Split` cuts the text into entries of about 4,000 characters, at a paragraph, line or space where it can. Short text stays one entry, as before.
- **Pages only from processors.** Form feeds mark pages only in attachments a processor stored. Native PDF text ends every page with one, blank pages and the last page included, so a one-page PDF is `text\f` and still gets page 1; trimming keeps a leading one. Anything else, such as text from the API or a workflow, is split by size, so ordinary text can't turn every form feed into an entry. More than 2,000 pages (the PDF reader's limit) also falls back to size, so an attachment has at most about 4,000 entries, inserted 100 rows per statement.
- **Bridges instead of overlap.** Parts don't repeat each other. Between two parts a separate bridge entry holds the last ~200 characters of the first and the first ~200 of the second, cut where FTS5's unicode61 tokenizer would separate words (any character that isn't a letter, number, mark or private-use character, so commas count, not just spaces). Parts are cut the same way when a stretch has no space or line break, so a short phrase across the boundary still matches within one entry. A bridge carries the earlier part's page, and match details prefer a part over a bridge, so a word is attributed to the page that contains it; only a phrase that matches nothing but a bridge shows the bridge, at the page where it starts.
- **New columns** on `SearchEntries`: `Part`, `Page`, `Bridge` and `Hash` (SHA-256 of the indexed text and whether pages were trusted). Names, tags and fields are unchanged. The update trigger now fires only when `Body` changes, so moving entries doesn't touch the FTS index.
- **Cap.** The first 1 MiB of characters of an attachment is indexed.
- **Unchanged text isn't reindexed.** When an attachment is replaced (Process again, a workflow writing the same name) and the new text has the same hash, its entries are moved to the new attachment instead of being deleted and inserted again.
- **Snippets for chosen entries only, in one statement.** Match details pick, per file and source, the best entry (parts before bridges, then bm25 rank) with window functions, and call `snippet()` only for those rowids, in the same statement and with the owner checked on both sides, so the snippet always comes from the entry that was chosen.
- **Best match tie-breaker.** Files sort by the integer source-weight score, then by relevance, then by id. Relevance sums, per word, one over the length of the shortest entry that matches it, kept as a double. Source weights still decide first, so a name or tag match always outranks body text; among files matching in the same kind of place, a match in a short entry (a note about the topic) comes before one in a long part. Relevance uses only the owner's own entries: bm25 was tried first, but its statistics cover the whole shared index, so another user's uploads changed scores between pages and a cursor could skip results. Counting occurrences in SQL (`replace()` over each matching body) was also tried and cost about 50% more on broad searches, so term frequency isn't used. The cursor for `best` carries both the score and the relevance (round-trip format); an older cursor without relevance still works.
- **Upgrade.** The migration adds the columns, marks short attachment entries (no form feed, at most 4,000 characters) as already split, and queues `search.reconcile` when longer ones exist. Reconcile splits any attachment entry without a hash from the text already in the index, one entry at a time in batches of 200, so it never reads storage or holds many documents in memory. Inside each batch's transaction it reads the entry again by id, file, attachment and `Hash IS NULL`, so an entry replaced since the candidates were listed is left alone; pages are trusted by the attachment's source. Until then those entries are searched whole, as before. Down migrations drop bridges and join the parts in order, which gives back the text without repeated words.

## Measurements

30 files with 200-page text each (about 500 KB, random 5,000-word vocabulary, split by size), in a cloud container, median of 5 (ranges over separate runs), full list request including the count and match details:

| Search | Before | After |
| --- | --- | --- |
| A word on a quarter of the pages (`invoice`) | 81 ms | 22-26 ms |
| Same, Best match | 109 ms | 43-59 ms |
| A word on nearly every page | 104 ms | 68-85 ms |
| Same, Best match | 140 ms | 103-111 ms |
| Two common words | 169 ms | 122-127 ms |
| Two common words, Best match | 222 ms | 188-194 ms |

Searches that match nearly every page gain least, because ranking still visits each matching entry; the `snippet()` cost no longer grows with document length.

## Consequences

- The line under a result comes from the best page, and can name the page for PDFs read after the update; older PDFs get page numbers after Process again.
- The index grows by the bridges (about 10% of long text) plus a few columns per entry.
- A phrase longer than a bridge that crosses a part boundary isn't found as a phrase; its words still match.
- Hosted OCR text is stored by a workflow, not a processor, so it's split by size and has no page numbers.
- Semantic search (ADR 0013 phase 4) can attach vectors to these entries rather than to whole documents.
