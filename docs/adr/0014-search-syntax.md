# ADR 0014: Search syntax, filter builder and Best match

- **Status:** Accepted for 0.7
- **Date:** 2026-12-02

## Context

Phase 1 ([ADR 0013](0013-search-index.md)) made names, tags, fields and attachments searchable by word. Structured filters existed only as separate controls (type, tags) or API parameters (`field.{id}=value`, exact match). Phase 2 of the approved plan adds a query syntax, a visual filter builder that edits the same query, and a Best match sort. The plan requires the grammar and its edge cases to be written down before building, invalid filters to be reported rather than reinterpreted, and the same semantics everywhere search is offered.

## Decision

### One parser, on the server

`q` is parsed on the server by `SearchSyntax.Parse` into words, phrases and filters. The Files page, Ctrl+K, the workflow test picker and API clients all send `q` and get the same result. The filter builder never builds a different request: it edits the parsed parts and writes them back into `q`, so the URL holds the whole query and searches stay linkable.

`GET /api/v1/files/search-query?q=` returns the parsed parts with readable labels and any problems, so the UI can show chips and fill the builder without parsing itself.

### Grammar

```
query      = { space } [ part { space { space } part } ] { space }
part       = [ "-" ] ( filter | phrase | word )
filter     = key ":" [ values ]          has a value / equals one of the values
           | key op value               number or date comparison
           | key ":" op value           the same comparison, GitHub style
key        = keychar { keychar | "-" | "_" }      keychar = a-z | 0-9 (any case)
op         = ">=" | "<=" | ">" | "<"
values     = value { "," value }
value      = quoted | bare
quoted     = '"' { any character except '"' and '\' | '\"' | '\\' } '"'
bare       = one or more characters other than space, '"' and ','
phrase     = quoted
word       = one or more characters other than space and '"'
```

- A part is a filter only when it starts with a key followed by `:` or a comparison operator. Anything else is a word, so `cat`, `alt-text` and `C#` are words.
- `-` makes any part negative: a negative word or phrase leaves out files with it anywhere, and a negative filter leaves out files the filter matches. A lone `-` is ignored.
- Keys ignore case. Reserved keys come first: `tag`, `type` and `in`. Any other key is looked up among the caller's own field keys.
- An unclosed quote runs to the end of the query, so a query being typed still parses.
- Words and phrases work as in phase 1: up to 8 of them, prefix matching across sources, phrases within one source.
- Up to 10 filters. More is an error.

### Filters

| Syntax | Meaning |
| --- | --- |
| `tag:receipts` | Has the tag (by name, ignoring case) |
| `tag:` / `-tag:` | Has any tag / has no tags |
| `type:image` | Is an image. Types: image, video, audio, document, text, archive, other |
| `in:Screenshots` | Is in the folder or one of its subfolders |
| `in:"Work/Screenshots"` | The same, by path from the top level |
| `alt-text:cat` | The field contains words starting *cat* (text, long text, link) |
| `alt-text:"black cat"` | The field contains the phrase |
| `status:done` | The field is that choice, or the list contains that item (choice, list) |
| `rating:4`, `rating>3`, `rating<=2` | Number equals or compares |
| `due:2026-06-01`, `due<2026-06-01` | Date equals or compares (`yyyy-MM-dd`) |
| `reviewed:yes` | Yes/no field is yes (`yes`, `no`, `true`, `false`) |
| `alt-text:` / `-alt-text:` | The field has any value / has no value |
| `tag:a,b` | Any of the values; works for every filter except comparisons |
| `tag:a tag:b` | Both: separate filters always combine with AND |

Text field filters use the search index when the field is included in search, and match words as prefixes like the search box. For a field left out of search they match the value as a substring, ignoring case, so structured filters work either way, as phase 1 promised.

A filter key that is also a reserved key cannot be used for a field. New fields never get a reserved key: an automatic key becomes `type-field`, and a typed one is rejected. An existing field with such a key keeps working everywhere except the syntax and builder, which show that its key needs changing.

### Edge cases

| Case | Behavior |
| --- | --- |
| Quoted values with spaces | `alt-text:"black cat"`, `in:"Tax returns"` |
| Escaped characters | `\"` and `\\` inside quotes; a backslash before any other character is kept as is |
| Exact phrases | `"connection refused"` matches within one source, as in phase 1 |
| Negative-only search | `-draft` lists every file in scope without the word; `-tag:draft` every file without the tag |
| Multiple filters | Different filters combine with AND, including the same key twice; commas give OR within one filter |
| Unknown field key | Problem "No field named alt-txt", no results |
| Invalid comparison | Problem such as "Notes is a text field; compare numbers and dates only", no results |
| Invalid value | Problem: not a number, not a `yyyy-MM-dd` date, not yes or no, not one of a choice field's options, unknown type |
| Unknown tag or folder | Problem "No tag named x" / "No folder named x", no results |
| Duplicate folder names | `in:Screenshots` with two such folders is a problem listing their paths; the builder always writes the full path, which is unique because sibling folders can't share a name |
| Literal colons | Quote the word: `"10:30"`, `"https://example.com"`. Unquoted `a:b` where `a` is not a key is a problem with that hint |
| Removed field or tag | A saved link that names it gets the same problem, so it is visible and never silently widened |
| Empty value where one is needed | `type:`, `in:` and comparisons without a value are problems |

**Invalid filters never run.** The list endpoint answers a query with problems with `400 search_invalid` and the problems in `args.problems`, each with a code, the part's position and arguments. The UI shows each problem on its chip with a remove button and shows no results until it is fixed. The plan proposed letting the rest of the query run for a removed field; one rule for every problem is simpler to explain and never widens a search the user can't see.

### Filter builder

A Filters button beside the search box opens the builder: one row per filter with a property (each field by its label, Tag, Type, Folder), an operator suited to its type, and a value control (text input, number, date picker, yes/no, choice and list items, tag and folder pickers), reusing the workflow Condition builder's type-aware layout. Applying the builder replaces the filter parts of `q` and keeps the words. Typing in the search box updates the builder from the parsed parts. Filters show as removable chips under the search box, labelled with field labels rather than keys.

The separate Type and Tags menus move into the builder. Old links with `type=`, `tag=` and `match=` keep working: the Files page rewrites them into `q` on load, and the API still accepts them.

### Best match

A `best` sort orders by a score, highest first, then newest. With no words in the query it orders like newest.

For each word or phrase, the file scores its best single match: file name 40, a tag equal to the word 35, another tag match 30, a field 20, an attachment 10. The file's score is the sum over the words, so a file with many matching sources doesn't outrank one with better ones. The whole query also scores against the file name: equal to it, with or without the extension, 300; a prefix of it 200; inside it 100. Scores are integers and the page cursor carries the score.

The Files page offers Best match only while there are words in the search, selects it when a search starts, and restores the previous sort when the search is cleared. The chosen sort is still remembered, but Best match never is.

### Search experiences

1. **Files**, scoped to the current folder (and its subfolders when Include subfolders is on), with the builder, chips, snippets and Best match.
2. **Ctrl+K** sends the same `q` for a quick list and adds a **View all results** item, which opens Files on the whole library with the query.
3. **Full results** are the Files page itself; there's no separate search page.

## Measurements

The ADR 0013 benchmark (`SearchBenchmarks`, same seeded libraries and cloud container, 2026-12-02), extended with Best match and filters. Times are medians of 5 and include the total count, the first page of 60 and the match details.

| Search | 10,000 files | 100,000 files |
| --- | --- | --- |
| Common word, newest first (64% of files) | 47 ms | 538 ms |
| Common word, Best match | 100 ms | 830 ms |
| Mid-frequency word, Best match (37%) | 65 ms | 508 ms |
| Three words across sources, Best match | 43 ms | 409 ms |
| `alt-text:<word>` (word in one field) | 16 ms | 77 ms |
| `labels:<item>` (list item, 5% of files) | 18 ms | 141 ms |
| `amount>500` (half the files) | 15 ms | 126 ms |
| `<word> amount<100` | 48 ms | 386 ms |
| `-note:` (field has no value) | 19 ms | 143 ms |

Best match adds roughly half again to a broad search, because every matching file is scored before the first page. Filters on their own stay under 150 ms at 100,000 files.

## Consequences

- The type and tag menus become builder rows; the toolbar has the search box, Filters and sort.
- The URL `q` is now the source of truth for filters, so a filtered view can be bookmarked or shared between devices as text.
- Field keys are part of the syntax, so renaming a key breaks saved links that use it, which the problem chip makes visible.
- Saved searches (later) can store `q` as is.
- OCR as its own source (`ocr:`) is phase 3 and not part of this grammar yet; OCR text is searched as attachment text.
