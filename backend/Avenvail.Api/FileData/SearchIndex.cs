using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Avenvail.Api.ApiDocs;
using Avenvail.Api.Data;
using Avenvail.Api.Storage;
using Avenvail.Plugins;

namespace Avenvail.Api.FileData;

/// <summary>A span of a search snippet; <paramref name="Hit"/> marks text that matched.</summary>
public sealed record SnippetPart(string Text, bool Hit);

public static class SearchSources
{
    public const string Name = "name";
    public const string Tag = "tag";
    public const string Field = "field";
    public const string Attachment = "attachment";
}

/// <summary>
/// Why a file matched: the source (<see cref="SearchSources"/>), its id and readable name (tag name, field label or
/// attachment name; null for the file name), and a short snippet with the matched words marked.
/// </summary>
/// <param name="From">For an attachment a workflow stored, the step type whose output it holds, such as <c>avenvail.ocr.extract-text</c>.</param>
public sealed record SearchMatch([property: ApiValues(typeof(SearchSources))] string Kind, Guid? SourceId, string? SourceName, IReadOnlyList<SnippetPart> Parts, string? From = null)
{
    /// <summary>For an attachment whose text marks its pages, such as a PDF's document text, the page the snippet is on.</summary>
    public int? Page { get; init; }

    /// <summary>The step's name, such as Extract text, when <see cref="From"/> is a known step.</summary>
    public string? FromName { get; init; }

    public string? FromIcon { get; init; }
}

/// <summary>
/// <paramref name="Score"/> sums the source weights; <paramref name="Relevance"/> (higher is better) sums, per word, one
/// over the length of the shortest matching entry, and only orders files with the same score. Both come from the owner's
/// own entries alone, unlike bm25, whose statistics change with everyone's uploads and would move a paging cursor.
/// </summary>
public sealed record FileScore(Guid FileId, int Score, double Relevance);

/// <summary>What a reconcile or rebuild changed.</summary>
public sealed record SearchRepair(int FilesRefreshed, int AttachmentsRemoved, int AttachmentsAdded, int AttachmentsSplit = 0)
{
    public int Total => FilesRefreshed + AttachmentsRemoved + AttachmentsAdded + AttachmentsSplit;
}

/// <summary>
/// The search index: one entry per searchable thing on a file (its name, each tag, each searchable field value, each
/// text attachment). Matching is per file: every word must match somewhere on the file, in any source. Entries are
/// written in the same transaction as the change they reflect.
/// </summary>
public interface ISearchIndex
{
    /// <summary>Narrows <paramref name="files"/> to those matching <paramref name="query"/>. The caller scopes files to their owner.</summary>
    IQueryable<StoredFile> Filter(AvenvailDbContext db, IQueryable<StoredFile> files, SearchQuery query, Guid ownerId);

    /// <summary>
    /// A Best match score for every file of the owner matching <paramref name="query"/> by word or name: per word its best
    /// single match (name, exact tag, tag, field, attachment), summed, plus how closely the whole query matches the name.
    /// </summary>
    IQueryable<FileScore> Scores(AvenvailDbContext db, SearchQuery query, Guid ownerId);

    /// <summary>Up to <paramref name="perFile"/> matched sources for each of the given files, best first.</summary>
    Task<Dictionary<Guid, IReadOnlyList<SearchMatch>>> MatchesAsync(AvenvailDbContext db, SearchQuery query, Guid ownerId, IReadOnlyCollection<Guid> fileIds, int perFile, CancellationToken ct);

    /// <summary>Rewrites the entries a save changed from the database, in the caller's transaction.</summary>
    Task RefreshAsync(AvenvailDbContext db, SearchRefresh refresh, CancellationToken ct);

    void Refresh(AvenvailDbContext db, SearchRefresh refresh);

    /// <summary>
    /// Indexes an attachment's text in page-sized entries; <paramref name="pages"/> says its form feeds mark pages, which
    /// only processors are trusted to say. When it <paramref name="replaces"/> an attachment with the same text, that
    /// attachment's entries are moved over instead of indexed again.
    /// </summary>
    Task AddAttachmentAsync(AvenvailDbContext db, Guid attachmentId, Guid fileId, string text, bool pages, CancellationToken ct, Guid? replaces = null);

    Task RemoveAttachmentAsync(AvenvailDbContext db, Guid attachmentId, CancellationToken ct);

    /// <summary>Finds and fixes missing, stale, duplicate and orphaned entries.</summary>
    Task<SearchRepair> ReconcileAsync(AvenvailDbContext db, IStorageProvider storage, ILogger logger, CancellationToken ct);

    /// <summary>Empties the index and fills it again from the database and storage.</summary>
    Task<SearchRepair> RebuildAsync(AvenvailDbContext db, IStorageProvider storage, ILogger logger, CancellationToken ct);
}

/// <summary>
/// What to rewrite: every name, tag and field entry of <see cref="Files"/>, plus the entries of <see cref="Tags"/> and
/// <see cref="Fields"/> on every file that has them.
/// </summary>
public sealed record SearchRefresh(IReadOnlyCollection<Guid> Files, IReadOnlyCollection<Guid> Tags, IReadOnlyCollection<Guid> Fields)
{
    public bool IsEmpty => Files.Count == 0 && Tags.Count == 0 && Fields.Count == 0;

    public static SearchRefresh ForFiles(params Guid[] files) => new(files, [], []);
}

public static class SearchIndex
{

    /// <summary>The <c>contentFrom</c> of a workflow attachment's provenance.</summary>
    public static string? ContentFrom(string? provenance)
    {
        if (provenance is null)
        {
            return null;
        }
        try
        {
            return System.Text.Json.Nodes.JsonNode.Parse(provenance)?["contentFrom"]?.GetValue<string>();
        }
        catch (Exception e) when (e is JsonException or InvalidOperationException)
        {
            return null;
        }
    }

    public static string EscapeLike(string value) =>
        value.Replace("\\", "\\\\", StringComparison.Ordinal).Replace("%", "\\%", StringComparison.Ordinal).Replace("_", "\\_", StringComparison.Ordinal);
}

/// <summary>
/// <see cref="ISearchIndex"/> on SQLite: the table <c>SearchEntries</c> holds the entries and the FTS5 table
/// <c>SearchEntriesFts</c> indexes their text as external content, kept in step by triggers.
/// </summary>
public sealed partial class SqliteSearchIndex : ISearchIndex
{
    public static readonly SqliteSearchIndex Instance = new();

    public const int MaxSnippetLength = 240;
    private const char HitStart = '\u0001';
    private const char HitEnd = '\u0002';

    private const int AttachmentBatch = 200;
    private const string MetadataSources = "('name', 'tag', 'field')";

    private const string NameTemplate = """
        SELECT f."Id" AS "FileId", f."OwnerId" AS "OwnerId", 'name' AS "Source", NULL AS "SourceId", f."DisplayName" AS "Body"
        FROM "Files" f
        WHERE f."State" <> 'Deleted' AND f."DisplayName" <> '' AND {0}
        """;

    private const string TagTemplate = """
        SELECT f."Id" AS "FileId", f."OwnerId" AS "OwnerId", 'tag' AS "Source", t."Id" AS "SourceId", t."Name" AS "Body"
        FROM "FileTags" ft JOIN "Tags" t ON t."Id" = ft."TagId" JOIN "Files" f ON f."Id" = ft."FileId"
        WHERE f."State" <> 'Deleted' AND t."OwnerId" = f."OwnerId" AND {0}
        """;

    private const string FieldTemplate = """
        SELECT "FileId", "OwnerId", "Source", "SourceId", "Body" FROM (
            SELECT f."Id" AS "FileId", f."OwnerId" AS "OwnerId", 'field' AS "Source", d."Id" AS "SourceId",
                CASE WHEN json_type(v."Value") = 'array'
                    THEN (SELECT group_concat(j."value", char(10)) FROM json_each(v."Value") j)
                    ELSE CAST(json_extract(v."Value", '$') AS TEXT) END AS "Body"
            FROM "FileFields" v JOIN "FieldDefinitions" d ON d."Id" = v."FieldId" JOIN "Files" f ON f."Id" = v."FileId"
            WHERE f."State" <> 'Deleted' AND d."OwnerId" = f."OwnerId" AND d."Searchable" = 1
              AND d."Type" IN ('text', 'long-text', 'choice', 'list', 'link') AND {0}
        ) WHERE "Body" IS NOT NULL AND "Body" <> ''
        """;

    private const string FileInIds = """f."Id" IN (SELECT "value" FROM json_each(@ids))""";
    private const string TagInIds = """t."Id" IN (SELECT "value" FROM json_each(@ids))""";
    private const string FieldInIds = """d."Id" IN (SELECT "value" FROM json_each(@ids))""";
    private const string Insert = """INSERT INTO "SearchEntries" ("FileId", "OwnerId", "Source", "SourceId", "Body") """;

    private static string Format(string template, string condition) => string.Format(System.Globalization.CultureInfo.InvariantCulture, template, condition);

    /// <summary>The name, tag and field entries files should have, for files meeting <paramref name="condition"/> on <c>f</c>.</summary>
    private static string Expected(string condition) =>
        $"""SELECT "FileId", "OwnerId", "Source", "SourceId", "Body" FROM ({Format(NameTemplate, condition)} UNION ALL {Format(TagTemplate, condition)} UNION ALL {Format(FieldTemplate, condition)})""";

    private static string Ids(IEnumerable<Guid> ids) => JsonSerializer.Serialize(ids.Select(Key));

    /// <summary>A GUID as SQLite stores it.</summary>
    private static string Key(Guid id) => id.ToString().ToUpperInvariant();

    public IQueryable<StoredFile> Filter(AvenvailDbContext db, IQueryable<StoredFile> files, SearchQuery query, Guid ownerId)
    {
        var pattern = "%" + SearchIndex.EscapeLike(query.NameText) + "%";
        if (query.Include.Count > 0)
        {
            var ids = Matching(db, query.Include, ownerId, all: true, "si");
            files = query.NameText.Length > 0
                ? files.Where(f => EF.Functions.Like(f.DisplayName, pattern, "\\") || ids.Contains(f.Id))
                : files.Where(f => ids.Contains(f.Id));
        }
        else if (query.NameText.Length > 0)
        {
            files = files.Where(f => EF.Functions.Like(f.DisplayName, pattern, "\\"));
        }
        if (query.Exclude.Count > 0)
        {
            var excluded = Matching(db, query.Exclude, ownerId, all: false, "se");
            files = files.Where(f => !excluded.Contains(f.Id));
        }
        return files;
    }

    /// <summary>Files with an entry matching each term (<paramref name="all"/>) or any term.</summary>
    private static IQueryable<Guid> Matching(AvenvailDbContext db, IReadOnlyList<SearchTerm> terms, Guid ownerId, bool all, string prefix)
    {
        var parameters = new List<object>();
        var selects = new List<string>();
        for (var i = 0; i < terms.Count; i++)
        {
            var term = $"@{prefix}{i}";
            var owner = $"@{prefix}o{i}";
            parameters.Add(new SqliteParameter(term, terms[i].Fts));
            parameters.Add(new SqliteParameter(owner, Key(ownerId)));
            selects.Add($"""
                SELECT e."FileId" FROM "SearchEntriesFts" JOIN "SearchEntries" e ON e."Id" = "SearchEntriesFts"."rowid"
                WHERE "SearchEntriesFts" MATCH {term} AND e."OwnerId" = {owner}
                """);
        }
        var sql = $"""SELECT "FileId" AS "Value" FROM ({string.Join(all ? " INTERSECT " : " UNION ", selects)})""";
        return db.Database.SqlQueryRaw<Guid>(sql, [.. parameters]);
    }

    public IQueryable<FileScore> Scores(AvenvailDbContext db, SearchQuery query, Guid ownerId)
    {
        var parameters = new List<object>
        {
            new SqliteParameter("@bo", Key(ownerId)),
            new SqliteParameter("@bq", query.NameText),
            new SqliteParameter("@bqe", SearchIndex.EscapeLike(query.NameText) + ".%"),
            new SqliteParameter("@bqp", SearchIndex.EscapeLike(query.NameText) + "%"),
            new SqliteParameter("@bqs", "%" + SearchIndex.EscapeLike(query.NameText) + "%"),
            new SqliteParameter("@bql", query.NameText.Length),
        };
        var joins = new StringBuilder();
        var sum = new StringBuilder();
        var relevance = new StringBuilder("0.0");
        for (var i = 0; i < query.Include.Count; i++)
        {
            parameters.Add(new SqliteParameter($"@bt{i}", query.Include[i].Fts));
            parameters.Add(new SqliteParameter($"@bw{i}", query.Include[i].Text));
            joins.Append(System.Globalization.CultureInfo.InvariantCulture, $"""
                 LEFT JOIN (
                    SELECT e."FileId", MAX(CASE e."Source" WHEN 'name' THEN {NameWeight}
                        WHEN 'tag' THEN CASE WHEN lower(e."Body") = lower(@bw{i}) THEN {ExactTagWeight} ELSE {TagWeight} END
                        WHEN 'field' THEN {FieldWeight} ELSE {AttachmentWeight} END) AS "W",
                        MAX(1.0 / max(length(e."Body"), 1)) AS "D"
                    FROM "SearchEntriesFts" JOIN "SearchEntries" e ON e."Id" = "SearchEntriesFts"."rowid"
                    WHERE "SearchEntriesFts" MATCH @bt{i} AND e."OwnerId" = @bo
                    GROUP BY e."FileId"
                ) t{i} ON t{i}."FileId" = f."Id"
                """);
            sum.Append(System.Globalization.CultureInfo.InvariantCulture, $" + COALESCE(t{i}.\"W\", 0)");
            relevance.Append(System.Globalization.CultureInfo.InvariantCulture, $" + COALESCE(t{i}.\"D\", 0)");
        }
        var name = query.NameText.Length == 0
            ? "0"
            : $"""
                CASE WHEN lower(f."DisplayName") = lower(@bq)
                        OR (f."DisplayName" LIKE @bqe ESCAPE '\' AND instr(substr(f."DisplayName", @bql + 2), '.') = 0) THEN {ExactNameWeight}
                    WHEN f."DisplayName" LIKE @bqp ESCAPE '\' THEN {NamePrefixWeight}
                    WHEN f."DisplayName" LIKE @bqs ESCAPE '\' THEN {NameSubstringWeight}
                    ELSE 0 END
                """;
        var sql = $"""
            SELECT f."Id" AS "FileId", ({name}){sum} AS "Score", {relevance} AS "Relevance"
            FROM "Files" f{joins}
            WHERE f."OwnerId" = @bo
            """;
        return db.Database.SqlQueryRaw<FileScore>(sql, [.. parameters]);
    }

    public const int ExactNameWeight = 300;
    public const int NamePrefixWeight = 200;
    public const int NameSubstringWeight = 100;
    public const int NameWeight = 40;
    public const int ExactTagWeight = 35;
    public const int TagWeight = 30;
    public const int FieldWeight = 20;
    public const int AttachmentWeight = 10;

    private sealed record MatchRow(Guid FileId, string Source, Guid? SourceId, int? Page, string Snippet);

    public async Task<Dictionary<Guid, IReadOnlyList<SearchMatch>>> MatchesAsync(AvenvailDbContext db, SearchQuery query, Guid ownerId, IReadOnlyCollection<Guid> fileIds, int perFile, CancellationToken ct)
    {
        if (fileIds.Count == 0 || query.AnyInclude is not { } any)
        {
            return [];
        }
        // One statement, so the entries chosen and the snippets read come from the same snapshot, both checked against
        // the owner. Per source the best entry that isn't a bridge wins; per file the best sources are kept.
        var chosen = await db.Database.SqlQueryRaw<MatchRow>(
            """
            WITH "Hits" AS (
                SELECT e."Id", e."FileId", e."Source", e."SourceId", e."Page", e."Bridge", "SearchEntriesFts"."rank" AS "Rank"
                FROM "SearchEntriesFts" JOIN "SearchEntries" e ON e."Id" = "SearchEntriesFts"."rowid"
                WHERE "SearchEntriesFts" MATCH @match AND e."OwnerId" = @owner
                  AND e."FileId" IN (SELECT "value" FROM json_each(@ids))
            ), "PerSource" AS (
                SELECT *, row_number() OVER (PARTITION BY "FileId", "Source", "SourceId" ORDER BY "Bridge", "Rank", "Id") AS "N" FROM "Hits"
            ), "Chosen" AS (
                SELECT *, row_number() OVER (PARTITION BY "FileId" ORDER BY "Bridge", "Rank", "Id") AS "M" FROM "PerSource" WHERE "N" = 1
            )
            SELECT c."FileId", c."Source", c."SourceId", c."Page",
                snippet("SearchEntriesFts", 0, char(1), char(2), '…', 10) AS "Snippet"
            FROM "SearchEntriesFts" JOIN "SearchEntries" e ON e."Id" = "SearchEntriesFts"."rowid"
                JOIN "Chosen" c ON c."Id" = e."Id"
            WHERE "SearchEntriesFts" MATCH @match AND e."OwnerId" = @owner AND c."M" <= @per
              AND "SearchEntriesFts"."rowid" IN (SELECT "Id" FROM "Chosen" WHERE "M" <= @per)
            ORDER BY c."FileId", c."M"
            """,
            new SqliteParameter("@match", any), new SqliteParameter("@owner", Key(ownerId)), new SqliteParameter("@ids", Ids(fileIds)),
            new SqliteParameter("@per", perFile))
            .ToListAsync(ct);
        if (chosen.Count == 0)
        {
            return [];
        }
        var sourceIds = chosen.Where(r => r.SourceId is not null).Select(r => r.SourceId!.Value).Distinct().ToList();
        var tags = await db.Tags.AsNoTracking().Where(t => t.OwnerId == ownerId && sourceIds.Contains(t.Id)).ToDictionaryAsync(t => t.Id, t => t.Name, ct);
        var fields = await db.Set<FieldDefinition>().AsNoTracking().Where(f => f.OwnerId == ownerId && sourceIds.Contains(f.Id)).ToDictionaryAsync(f => f.Id, f => f.Label, ct);
        var ids = fileIds.ToList();
        var attachments = await db.Set<Attachment>().AsNoTracking()
            .Where(a => a.OwnerId == ownerId && ids.Contains(a.FileId) && sourceIds.Contains(a.Id))
            .ToDictionaryAsync(a => a.Id, a => new { a.FileId, a.Name, a.Provenance }, ct);
        var result = new Dictionary<Guid, IReadOnlyList<SearchMatch>>();
        foreach (var group in chosen.GroupBy(r => r.FileId))
        {
            var matches = new List<SearchMatch>();
            foreach (var row in group)
            {
                var parts = Parts(row.Snippet);
                var match = row.Source switch
                {
                    SearchSources.Name => new SearchMatch(row.Source, null, null, parts),
                    SearchSources.Tag when tags.TryGetValue(row.SourceId!.Value, out var tag) => new SearchMatch(row.Source, row.SourceId, tag, parts),
                    SearchSources.Field when fields.TryGetValue(row.SourceId!.Value, out var label) => new SearchMatch(row.Source, row.SourceId, label, parts),
                    SearchSources.Attachment when attachments.TryGetValue(row.SourceId!.Value, out var a) && a.FileId == row.FileId =>
                        new SearchMatch(row.Source, row.SourceId, a.Name, parts, SearchIndex.ContentFrom(a.Provenance)) { Page = row.Page },
                    _ => null,
                };
                if (match is not null)
                {
                    matches.Add(match);
                }
            }
            if (matches.Count > 0)
            {
                result[group.Key] = matches;
            }
        }
        return result;
    }

    private static List<SnippetPart> Parts(string snippet)
    {
        var parts = new List<SnippetPart>();
        var current = new StringBuilder();
        var hit = false;
        var left = MaxSnippetLength;
        void Flush()
        {
            if (current.Length > 0 && left > 0)
            {
                var text = Clean(current.ToString());
                if (text.Length > left)
                {
                    text = text[..left] + "…";
                }
                left -= text.Length;
                parts.Add(new SnippetPart(text, hit));
            }
            current.Clear();
        }
        foreach (var c in snippet)
        {
            if (c is HitStart or HitEnd)
            {
                Flush();
                hit = c == HitStart;
                continue;
            }
            current.Append(c);
        }
        Flush();
        return parts;
    }

    private static string Clean(string s) => WhitespacePattern().Replace(s, " ");

    [GeneratedRegex(@"\s+")]
    private static partial Regex WhitespacePattern();

    private static IEnumerable<(string Sql, IReadOnlyCollection<Guid> Ids)> RefreshStatements(SearchRefresh refresh)
    {
        if (refresh.Files.Count > 0)
        {
            yield return ($"""DELETE FROM "SearchEntries" WHERE "Source" IN {MetadataSources} AND "FileId" IN (SELECT "value" FROM json_each(@ids))""", refresh.Files);
            yield return ("""DELETE FROM "SearchEntries" WHERE "FileId" IN (SELECT "value" FROM json_each(@ids)) AND "FileId" IN (SELECT "Id" FROM "Files" WHERE "State" = 'Deleted')""", refresh.Files);
            yield return (Insert + Expected(FileInIds), refresh.Files);
        }
        if (refresh.Tags.Count > 0)
        {
            yield return ("""DELETE FROM "SearchEntries" WHERE "Source" = 'tag' AND "SourceId" IN (SELECT "value" FROM json_each(@ids))""", refresh.Tags);
            yield return (Insert + Format(TagTemplate, TagInIds), refresh.Tags);
        }
        if (refresh.Fields.Count > 0)
        {
            yield return ("""DELETE FROM "SearchEntries" WHERE "Source" = 'field' AND "SourceId" IN (SELECT "value" FROM json_each(@ids))""", refresh.Fields);
            yield return (Insert + Format(FieldTemplate, FieldInIds), refresh.Fields);
        }
    }

    public async Task RefreshAsync(AvenvailDbContext db, SearchRefresh refresh, CancellationToken ct)
    {
        foreach (var (sql, ids) in RefreshStatements(refresh))
        {
            foreach (var chunk in ids.Chunk(5000))
            {
                await db.Database.ExecuteSqlRawAsync(sql, [new SqliteParameter("@ids", Ids(chunk))], ct);
            }
        }
    }

    public void Refresh(AvenvailDbContext db, SearchRefresh refresh)
    {
        foreach (var (sql, ids) in RefreshStatements(refresh))
        {
            foreach (var chunk in ids.Chunk(5000))
            {
                db.Database.ExecuteSqlRaw(sql, new SqliteParameter("@ids", Ids(chunk)));
            }
        }
    }

    public async Task AddAttachmentAsync(AvenvailDbContext db, Guid attachmentId, Guid fileId, string text, bool pages, CancellationToken ct, Guid? replaces = null)
    {
        var hash = SearchChunks.Hash(text, pages);
        if (replaces is { } previous)
        {
            var moved = await db.Database.ExecuteSqlAsync($"""
                UPDATE "SearchEntries" SET "SourceId" = {attachmentId}
                WHERE "Source" = 'attachment' AND "SourceId" = {previous} AND "FileId" = {fileId} AND "Hash" = {hash}
                """, ct);
            if (moved > 0)
            {
                return;
            }
            await RemoveAttachmentAsync(db, previous, ct);
        }
        await InsertChunksAsync(db, attachmentId, fileId, text, pages, hash, ct);
    }

    private const int InsertBatch = 100;

    private static async Task InsertChunksAsync(AvenvailDbContext db, Guid attachmentId, Guid fileId, string text, bool pages, string hash, CancellationToken ct)
    {
        foreach (var batch in SearchChunks.Split(text, pages).Chunk(InsertBatch))
        {
            var rows = JsonSerializer.Serialize(batch.Select(c => new object?[] { c.Part, c.Page, c.Bridge ? 1 : 0, c.Body }));
            await db.Database.ExecuteSqlAsync($"""
                INSERT INTO "SearchEntries" ("FileId", "OwnerId", "Source", "SourceId", "Part", "Page", "Bridge", "Hash", "Body")
                SELECT f."Id", f."OwnerId", 'attachment', {attachmentId}, json_extract(j."value", '$[0]'), json_extract(j."value", '$[1]'), json_extract(j."value", '$[2]'), {hash}, json_extract(j."value", '$[3]')
                FROM "Files" f, json_each({rows}) j
                WHERE f."Id" = {fileId}
                ORDER BY j."key"
                """, ct);
        }
    }

    public async Task RemoveAttachmentAsync(AvenvailDbContext db, Guid attachmentId, CancellationToken ct)
    {
        await db.Database.ExecuteSqlAsync($"""DELETE FROM "SearchEntries" WHERE "Source" = 'attachment' AND "SourceId" = {attachmentId}""", ct);
    }

    private sealed record EntryRow(Guid FileId, Guid OwnerId, string Source, Guid? SourceId, string Body);

    public async Task<SearchRepair> ReconcileAsync(AvenvailDbContext db, IStorageProvider storage, ILogger logger, CancellationToken ct)
    {
        await db.Database.ExecuteSqlRawAsync($"""DELETE FROM "SearchEntries" WHERE "Source" NOT IN {MetadataSources} AND "Source" <> 'attachment'""", ct);
        var expected = Expected("1 = 1");
        const string actual = """SELECT "FileId", "OwnerId", "Source", "SourceId", "Body" FROM "SearchEntries" WHERE "Source" IN ('name', 'tag', 'field')""";
        var missingSql = $"""SELECT DISTINCT "FileId" AS "Value" FROM ({expected} EXCEPT {actual})""";
        var staleSql = $"""SELECT DISTINCT "FileId" AS "Value" FROM ({actual} EXCEPT {expected})""";
        var missing = await db.Database.SqlQueryRaw<Guid>(missingSql).ToListAsync(ct);
        var stale = await db.Database.SqlQueryRaw<Guid>(staleSql).ToListAsync(ct);
        var duplicated = await db.Database.SqlQueryRaw<Guid>($"""
            SELECT DISTINCT "FileId" AS "Value" FROM "SearchEntries" WHERE "Source" IN {MetadataSources}
            GROUP BY "FileId", "Source", "SourceId" HAVING count(*) > 1
            """).ToListAsync(ct);
        var files = missing.Concat(stale).Concat(duplicated).Distinct().ToList();
        if (files.Count > 0)
        {
            await using var tx = await db.Database.BeginTransactionAsync(ct);
            await RefreshAsync(db, SearchRefresh.ForFiles([.. files]), ct);
            await tx.CommitAsync(ct);
        }
        var (removed, added) = await ReconcileAttachmentsAsync(db, storage, logger, ct);
        var split = await SplitUnchunkedAsync(db, ct);
        return new SearchRepair(files.Count, removed, added, split);
    }

    private sealed record UnchunkedRow(long Id, Guid FileId, Guid SourceId);

    private sealed record UnchunkedBody(string Body, string? AttachmentSource);

    /// <summary>Only processors are trusted to mark pages with form feeds.</summary>
    public static bool TrustsPages(string source) => source == ProvenanceSources.Processor;

    /// <summary>
    /// Splits attachment entries indexed whole, before entries were page-sized, from the text already in the index.
    /// Each entry is read again inside the batch's transaction and only split if it is still the same unsplit entry,
    /// one at a time, so a large backlog doesn't hold many documents in memory.
    /// </summary>
    private static async Task<int> SplitUnchunkedAsync(AvenvailDbContext db, CancellationToken ct)
    {
        var rows = await db.Database.SqlQueryRaw<UnchunkedRow>("""
            SELECT "Id", "FileId", "SourceId" FROM "SearchEntries" WHERE "Source" = 'attachment' AND "Hash" IS NULL ORDER BY "Id"
            """).ToListAsync(ct);
        var split = 0;
        foreach (var batch in rows.Chunk(AttachmentBatch))
        {
            await using var tx = await db.Database.BeginTransactionAsync(ct);
            foreach (var row in batch)
            {
                var entry = await db.Database.SqlQuery<UnchunkedBody>($"""
                    SELECT e."Body", a."Source" AS "AttachmentSource"
                    FROM "SearchEntries" e LEFT JOIN "Attachments" a ON a."Id" = e."SourceId" AND a."FileId" = e."FileId"
                    WHERE e."Id" = {row.Id} AND e."Source" = 'attachment' AND e."FileId" = {row.FileId} AND e."SourceId" = {row.SourceId}
                      AND e."Hash" IS NULL
                    """).SingleOrDefaultAsync(ct);
                if (entry is null)
                {
                    continue;
                }
                await db.Database.ExecuteSqlAsync($"""DELETE FROM "SearchEntries" WHERE "Id" = {row.Id}""", ct);
                if (entry.AttachmentSource is { } source)
                {
                    var pages = TrustsPages(source);
                    await InsertChunksAsync(db, row.SourceId, row.FileId, entry.Body, pages, SearchChunks.Hash(entry.Body, pages), ct);
                }
                split++;
            }
            await tx.CommitAsync(ct);
        }
        return split;
    }

    private static async Task<(int Removed, int Added)> ReconcileAttachmentsAsync(AvenvailDbContext db, IStorageProvider storage, ILogger logger, CancellationToken ct)
    {
        var removed = await db.Database.ExecuteSqlRawAsync("""
            DELETE FROM "SearchEntries" WHERE "Source" = 'attachment' AND (
                NOT EXISTS (
                    SELECT 1 FROM "Attachments" a
                    WHERE a."Id" = "SearchEntries"."SourceId" AND a."FileId" = "SearchEntries"."FileId"
                      AND a."OwnerId" = "SearchEntries"."OwnerId" AND a."Kind" IN ('text', 'markdown'))
                OR "Id" NOT IN (SELECT min("Id") FROM "SearchEntries" WHERE "Source" = 'attachment' GROUP BY "SourceId", "Part"))
            """, ct);
        var indexed = db.Database.SqlQueryRaw<Guid>("""SELECT "SourceId" AS "Value" FROM "SearchEntries" WHERE "Source" = 'attachment'""");
        var missing = await db.Set<Attachment>().AsNoTracking().Include(a => a.Blob)
            .Where(a => (a.Kind == "text" || a.Kind == "markdown") && !indexed.Contains(a.Id))
            .OrderBy(a => a.Id)
            .ToListAsync(ct);
        var added = 0;
        foreach (var batch in missing.Chunk(AttachmentBatch))
        {
            await using var tx = await db.Database.BeginTransactionAsync(ct);
            foreach (var attachment in batch)
            {
                try
                {
                    string text;
                    await using (var stream = await storage.OpenReadAsync(attachment.Blob.ObjectKey, null, ct))
                    using (var reader = new StreamReader(stream, Encoding.UTF8))
                    {
                        text = await reader.ReadToEndAsync(ct);
                    }
                    await Instance.AddAttachmentAsync(db, attachment.Id, attachment.FileId, text, TrustsPages(attachment.Source), ct);
                    added++;
                }
                catch (StorageObjectNotFoundException)
                {
                    logger.LogWarning("Attachment {AttachmentId} has no stored content; it can't be searched", attachment.Id);
                }
            }
            await tx.CommitAsync(ct);
        }
        return (removed, added);
    }

    /// <summary>
    /// Replaces every entry: names, tags and fields in one transaction, then attachments one at a time from storage.
    /// If it stops part way, the next reconcile adds the attachments still missing.
    /// </summary>
    public async Task<SearchRepair> RebuildAsync(AvenvailDbContext db, IStorageProvider storage, ILogger logger, CancellationToken ct)
    {
        int files;
        await using (var tx = await db.Database.BeginTransactionAsync(ct))
        {
            await db.Database.ExecuteSqlRawAsync("""DELETE FROM "SearchEntries" """, ct);
            var fill = Insert + Expected("1 = 1");
            await db.Database.ExecuteSqlRawAsync(fill, ct);
            await db.Database.ExecuteSqlRawAsync("""INSERT INTO "SearchEntriesFts" ("SearchEntriesFts") VALUES ('rebuild')""", ct);
            files = await db.Database.SqlQueryRaw<int>("""SELECT count(DISTINCT "FileId") AS "Value" FROM "SearchEntries" """).SingleAsync(ct);
            await tx.CommitAsync(ct);
        }
        var (_, added) = await ReconcileAttachmentsAsync(db, storage, logger, ct);
        return new SearchRepair(files, 0, added);
    }
}

public sealed class SearchReconcileJob(AvenvailDbContext db, IStorageProvider storage, ILogger<SearchReconcileJob> logger) : IJobHandler
{
    public const string Type = "search.reconcile";

    public async Task RunAsync(JobContext job, CancellationToken ct)
    {
        var repair = await db.Search.ReconcileAsync(db, storage, logger, ct);
        if (repair.Total > 0)
        {
            logger.LogInformation("Search index reconciled: {Files} files refreshed, {Removed} stale attachment entries removed, {Added} attachments indexed, {Split} split into pages",
                repair.FilesRefreshed, repair.AttachmentsRemoved, repair.AttachmentsAdded, repair.AttachmentsSplit);
        }
    }
}
