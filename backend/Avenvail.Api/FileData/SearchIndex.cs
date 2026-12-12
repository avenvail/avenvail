using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Avenvail.Api.ApiDocs;
using Avenvail.Api.Data;
using Avenvail.Api.Files;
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
    /// <summary>The step's name, such as Extract text, when <see cref="From"/> is a known step.</summary>
    public string? FromName { get; init; }

    public string? FromIcon { get; init; }
}

public sealed record FileScore(Guid FileId, int Score);

/// <summary>A file's best matched sources with snippets, and the kinds of every source that matched, before the limit.</summary>
public sealed record FileMatches(IReadOnlyList<SearchMatch> Top, IReadOnlyList<string> Kinds);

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
    /// Splits search results in two. With <paramref name="contents"/>, keeps the files where every word of
    /// <paramref name="query"/> matched attachment text and none matched the name, a tag or a field: they were found only
    /// by their text. Without it, keeps the rest. Without words, every file is in the rest.
    /// </summary>
    IQueryable<StoredFile> SplitByContents(AvenvailDbContext db, IQueryable<StoredFile> files, SearchQuery query, Guid ownerId, bool contents);

    /// <summary>
    /// Ids of the owner's files whose entry for a field matches any of <paramref name="terms"/>.
    /// <paramref name="slot"/> tells apart several of these in one query.
    /// </summary>
    IQueryable<Guid> FieldMatches(AvenvailDbContext db, Guid fieldId, IReadOnlyList<SearchTerm> terms, Guid ownerId, int slot);

    /// <summary>
    /// A Best match score for every file of the owner matching <paramref name="query"/> by word or name: per word its best
    /// single match (name, exact tag, tag, field, attachment), summed, plus how closely the whole query matches the name.
    /// </summary>
    IQueryable<FileScore> Scores(AvenvailDbContext db, SearchQuery query, Guid ownerId);

    /// <summary>
    /// Up to <paramref name="perFile"/> sources matching <paramref name="query"/> for each of the given files, best first,
    /// and the kinds of every source matching <paramref name="words"/>: the search's own words, without filter values.
    /// Sources in <paramref name="first"/>, such as the fields a filter matched, come before the others.
    /// </summary>
    Task<Dictionary<Guid, FileMatches>> MatchesAsync(AvenvailDbContext db, SearchQuery query, SearchQuery words, Guid ownerId, IReadOnlyCollection<Guid> fileIds, int perFile, CancellationToken ct, IReadOnlyCollection<Guid>? first = null);

    /// <summary>Rewrites the entries a save changed from the database, in the caller's transaction.</summary>
    Task RefreshAsync(AvenvailDbContext db, SearchRefresh refresh, CancellationToken ct);

    void Refresh(AvenvailDbContext db, SearchRefresh refresh);

    Task AddAttachmentAsync(AvenvailDbContext db, Guid attachmentId, Guid fileId, string text, CancellationToken ct);

    Task RemoveAttachmentAsync(AvenvailDbContext db, Guid attachmentId, CancellationToken ct);

    /// <summary>Finds and fixes missing, stale, duplicate and orphaned entries, and splits attachment text indexed in one piece.</summary>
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

    /// <summary>Whether <paramref name="name"/> contains <paramref name="text"/> as SQLite's LIKE sees it: case-insensitive for ASCII letters only.</summary>
    public static bool LikeContains(string name, string text) =>
        AsciiLower(name).Contains(AsciiLower(text), StringComparison.Ordinal);

    private static string AsciiLower(string value) =>
        string.Create(value.Length, value, (span, source) =>
        {
            for (var i = 0; i < source.Length; i++)
            {
                span[i] = source[i] is >= 'A' and <= 'Z' ? (char)(source[i] + 32) : source[i];
            }
        });

    public static string EscapeLike(string value) =>
        value.Replace("\\", "\\\\", StringComparison.Ordinal).Replace("%", "\\%", StringComparison.Ordinal).Replace("_", "\\_", StringComparison.Ordinal);
}

/// <summary>
/// <see cref="ISearchIndex"/> on SQLite (ADR 0013 and 0021): the table <c>SearchEntries</c> holds the entries and the
/// FTS5 table <c>SearchPassages</c> holds their text, long text as several passages. A passage's rowid is its entry's
/// id shifted left by <see cref="PassageBits"/> plus its position in the entry, so matching passages give their
/// entries without a lookup. A trigger deletes an entry's passages with it. The view <c>SearchEntryTexts</c> shows
/// each entry with its first passage, and inserting into it adds an entry with that text.
/// </summary>
public sealed partial class SqliteSearchIndex : ISearchIndex
{
    public static readonly SqliteSearchIndex Instance = new();

    public const int MaxSnippetLength = 240;
    private const char HitStart = '\u0001';
    private const char HitEnd = '\u0002';

    private const int AttachmentBatch = 200;
    private const int PassageBits = 16;
    private const int PassageBatch = 100;
    private const int SplitBatch = 20;
    private const int BatchBytes = 512 * 1024;

    /// <summary>
    /// A condition on <c>"SearchEntries" e</c>: one of its passages matches the FTS5 query in <paramref name="parameter"/>.
    /// The matching passages are reduced to their entries before any entry is read, so a document matching in
    /// hundreds of passages costs one lookup.
    /// </summary>
    private static string EntryMatches(string parameter) =>
        $"""e."Id" IN (SELECT "rowid" >> {PassageBits} FROM "SearchPassages" WHERE "SearchPassages" MATCH {parameter})""";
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
    private const string Insert = """INSERT INTO "SearchEntryTexts" ("FileId", "OwnerId", "Source", "SourceId", "Body") """;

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

    public IQueryable<StoredFile> SplitByContents(AvenvailDbContext db, IQueryable<StoredFile> files, SearchQuery query, Guid ownerId, bool contents)
    {
        if (query.Include.Count == 0)
        {
            return contents ? files.Where(f => false) : files;
        }
        var inText = Matching(db, query.Include, ownerId, all: true, "sa", "e.\"Source\" = 'attachment'");
        var metadata = Matching(db, query.Include, ownerId, all: false, "sm", $"e.\"Source\" IN {MetadataSources}");
        var onlyInText = db.Files.Where(f => f.OwnerId == ownerId && inText.Contains(f.Id) && !metadata.Contains(f.Id));
        foreach (var text in query.Include.Select(t => t.Text).Append(query.NameText).Where(t => t.Length > 0).Distinct())
        {
            var pattern = "%" + SearchIndex.EscapeLike(text) + "%";
            onlyInText = onlyInText.Where(f => !EF.Functions.Like(f.DisplayName, pattern, "\\"));
        }
        var ids = onlyInText.Select(f => f.Id);
        return contents ? files.Where(f => ids.Contains(f.Id)) : files.Where(f => !ids.Contains(f.Id));
    }

    /// <summary>Files with an entry matching each term (<paramref name="all"/>) or any term, and <paramref name="where"/> when given.</summary>
    private static IQueryable<Guid> Matching(AvenvailDbContext db, IReadOnlyList<SearchTerm> terms, Guid ownerId, bool all, string prefix, string? where = null)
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
                SELECT e."FileId" FROM "SearchEntries" e
                WHERE {EntryMatches(term)} AND e."OwnerId" = {owner}{(where is null ? "" : " AND " + where)}
                """);
        }
        var sql = $"""SELECT "FileId" AS "Value" FROM ({string.Join(all ? " INTERSECT " : " UNION ", selects)})""";
        return db.Database.SqlQueryRaw<Guid>(sql, [.. parameters]);
    }

    public IQueryable<Guid> FieldMatches(AvenvailDbContext db, Guid fieldId, IReadOnlyList<SearchTerm> terms, Guid ownerId, int slot)
    {
        ArgumentOutOfRangeException.ThrowIfZero(terms.Count);
        var match = string.Join(" OR ", terms.Select(t => "(" + t.Fts + ")"));
        var sql = $"""
            SELECT e."FileId" AS "Value" FROM "SearchEntries" e
            WHERE {EntryMatches($"@fm{slot}")} AND e."OwnerId" = @fo{slot} AND e."Source" = 'field' AND e."SourceId" = @ff{slot}
            """;
        return db.Database.SqlQueryRaw<Guid>(sql,
            new SqliteParameter($"@fm{slot}", match), new SqliteParameter($"@fo{slot}", Key(ownerId)), new SqliteParameter($"@ff{slot}", Key(fieldId)));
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
        for (var i = 0; i < query.Include.Count; i++)
        {
            parameters.Add(new SqliteParameter($"@bt{i}", query.Include[i].Fts));
            parameters.Add(new SqliteParameter($"@bn{i}", TagNames.Normalize(query.Include[i].Text)));
            joins.Append(System.Globalization.CultureInfo.InvariantCulture, $"""
                 LEFT JOIN (
                    SELECT e."FileId", MAX(CASE e."Source" WHEN 'name' THEN {NameWeight}
                        WHEN 'tag' THEN CASE WHEN e."SourceId" IN (SELECT "Id" FROM "Tags" WHERE "OwnerId" = @bo AND "NormalizedName" = @bn{i}) THEN {ExactTagWeight} ELSE {TagWeight} END
                        WHEN 'field' THEN {FieldWeight} ELSE {AttachmentWeight} END) AS "W"
                    FROM "SearchEntries" e
                    WHERE {EntryMatches($"@bt{i}")} AND e."OwnerId" = @bo
                    GROUP BY e."FileId"
                ) t{i} ON t{i}."FileId" = f."Id"
                """);
            sum.Append(System.Globalization.CultureInfo.InvariantCulture, $" + COALESCE(t{i}.\"W\", 0)");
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
            SELECT f."Id" AS "FileId", ({name}){sum} AS "Score"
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

    private sealed record MatchRow(Guid FileId, string Source, Guid? SourceId, double Rank, long Passage);

    private sealed record SnippetRow(long Passage, string Snippet);

    public async Task<Dictionary<Guid, FileMatches>> MatchesAsync(AvenvailDbContext db, SearchQuery query, SearchQuery words, Guid ownerId, IReadOnlyCollection<Guid> fileIds, int perFile, CancellationToken ct, IReadOnlyCollection<Guid>? first = null)
    {
        if (fileIds.Count == 0 || query.AnyInclude is not { } any)
        {
            return [];
        }
        // With a single min(), SQLite takes the other columns from the row that has it: "Passage" is the best-ranked one.
        var rows = await db.Database.SqlQueryRaw<MatchRow>(
            $"""
            SELECT e."FileId", e."Source", e."SourceId", m."Rank", m."Passage"
            FROM (
                SELECT "rowid" >> {PassageBits} AS "Entry", min("rank") AS "Rank", "rowid" AS "Passage"
                FROM "SearchPassages"
                WHERE "SearchPassages" MATCH @match AND ("rowid" >> {PassageBits}) IN (
                    SELECT "Id" FROM "SearchEntries" WHERE "OwnerId" = @owner AND "FileId" IN (SELECT "value" FROM json_each(@ids)))
                GROUP BY 1
            ) m JOIN "SearchEntries" e ON e."Id" = m."Entry"
            """,
            new SqliteParameter("@match", any), new SqliteParameter("@owner", Key(ownerId)), new SqliteParameter("@ids", Ids(fileIds)))
            .ToListAsync(ct);
        var kinds = words.AnyInclude == any
            ? rows.Select(r => (r.FileId, r.Source)).ToList()
            : await KindsAsync(db, words, ownerId, fileIds, ct);
        var kindsByFile = kinds
            .GroupBy(r => r.FileId)
            .ToDictionary(g => g.Key, g => (IReadOnlyList<string>)[.. g.Select(r => r.Source).Distinct().Order(StringComparer.Ordinal)]);
        var chosen = rows
            .GroupBy(r => r.FileId)
            .SelectMany(g => g.OrderBy(r => r.SourceId is { } id && first?.Contains(id) == true ? 0 : 1).ThenBy(r => r.Rank).DistinctBy(r => (r.Source, r.SourceId)).Take(perFile))
            .ToList();
        if (chosen.Count == 0)
        {
            return [];
        }
        // The + keeps SQLite from running the match once for each passage.
        var snippets = await db.Database.SqlQueryRaw<SnippetRow>(
            """
            SELECT "SearchPassages"."rowid" AS "Passage", snippet("SearchPassages", 0, char(1), char(2), '…', 10) AS "Snippet"
            FROM "SearchPassages"
            WHERE "SearchPassages" MATCH @match AND +"SearchPassages"."rowid" IN (SELECT "value" FROM json_each(@passages))
            """,
            new SqliteParameter("@match", any), new SqliteParameter("@passages", JsonSerializer.Serialize(chosen.Select(r => r.Passage))))
            .ToDictionaryAsync(s => s.Passage, s => s.Snippet, ct);
        var sourceIds = chosen.Where(r => r.SourceId is not null).Select(r => r.SourceId!.Value).Distinct().ToList();
        var tags = await db.Tags.AsNoTracking().Where(t => t.OwnerId == ownerId && sourceIds.Contains(t.Id)).ToDictionaryAsync(t => t.Id, t => t.Name, ct);
        var fields = await db.Set<FieldDefinition>().AsNoTracking().Where(f => f.OwnerId == ownerId && sourceIds.Contains(f.Id)).ToDictionaryAsync(f => f.Id, f => f.Label, ct);
        var ids = fileIds.ToList();
        var attachments = await db.Set<Attachment>().AsNoTracking()
            .Where(a => a.OwnerId == ownerId && ids.Contains(a.FileId) && sourceIds.Contains(a.Id))
            .ToDictionaryAsync(a => a.Id, a => new { a.FileId, a.Name, a.Provenance }, ct);
        var result = new Dictionary<Guid, FileMatches>();
        foreach (var group in chosen.GroupBy(r => r.FileId))
        {
            var matches = new List<SearchMatch>();
            foreach (var row in group)
            {
                if (!snippets.TryGetValue(row.Passage, out var snippet))
                {
                    continue;
                }
                var parts = Parts(snippet);
                var match = row.Source switch
                {
                    SearchSources.Name => new SearchMatch(row.Source, null, null, parts),
                    SearchSources.Tag when tags.TryGetValue(row.SourceId!.Value, out var tag) => new SearchMatch(row.Source, row.SourceId, tag, parts),
                    SearchSources.Field when fields.TryGetValue(row.SourceId!.Value, out var label) => new SearchMatch(row.Source, row.SourceId, label, parts),
                    SearchSources.Attachment when attachments.TryGetValue(row.SourceId!.Value, out var a) && a.FileId == row.FileId =>
                        new SearchMatch(row.Source, row.SourceId, a.Name, parts, SearchIndex.ContentFrom(a.Provenance)),
                    _ => null,
                };
                if (match is not null)
                {
                    matches.Add(match);
                }
            }
            if (matches.Count > 0)
            {
                result[group.Key] = new FileMatches(matches, kindsByFile.GetValueOrDefault(group.Key) ?? []);
            }
        }
        return result;
    }

    private static async Task<List<(Guid FileId, string Source)>> KindsAsync(AvenvailDbContext db, SearchQuery words, Guid ownerId, IReadOnlyCollection<Guid> fileIds, CancellationToken ct)
    {
        if (words.AnyInclude is not { } any)
        {
            return [];
        }
        var sql = $"""
            SELECT DISTINCT e."FileId", e."Source" FROM "SearchEntries" e
            WHERE {EntryMatches("@kmatch")} AND e."OwnerId" = @kowner AND e."FileId" IN (SELECT "value" FROM json_each(@kids))
            """;
        var rows = await db.Database.SqlQueryRaw<KindRow>(sql,
            new SqliteParameter("@kmatch", any), new SqliteParameter("@kowner", Key(ownerId)), new SqliteParameter("@kids", Ids(fileIds)))
            .ToListAsync(ct);
        return [.. rows.Select(r => (r.FileId, r.Source))];
    }

    private sealed record KindRow(Guid FileId, string Source);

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

    public async Task AddAttachmentAsync(AvenvailDbContext db, Guid attachmentId, Guid fileId, string text, CancellationToken ct)
    {
        await using var own = db.Database.CurrentTransaction is null ? await db.Database.BeginTransactionAsync(ct) : null;
        var entries = await db.Database.SqlQuery<long>($"""
            INSERT INTO "SearchEntries" ("FileId", "OwnerId", "Source", "SourceId")
            SELECT "Id", "OwnerId", 'attachment', {attachmentId} FROM "Files" WHERE "Id" = {fileId}
            RETURNING "Id" AS "Value"
            """).ToListAsync(ct);
        if (entries.Count > 0)
        {
            await AddPassagesAsync(db, entries[0], Passages.Split(text), ct);
        }
        if (own is not null)
        {
            await own.CommitAsync(ct);
        }
    }

    private static async Task AddPassagesAsync(AvenvailDbContext db, long entry, List<string> passages, CancellationToken ct)
    {
        ArgumentOutOfRangeException.ThrowIfGreaterThan(passages.Count, 1 << PassageBits);
        for (var first = 0; first < passages.Count; first += PassageBatch)
        {
            var count = Math.Min(PassageBatch, passages.Count - first);
            var values = string.Join(", ", Enumerable.Range(0, count).Select(i => $"(@r{i}, @b{i})"));
            var parameters = Enumerable.Range(0, count).SelectMany(i => new object[]
            {
                new SqliteParameter($"@r{i}", (entry << PassageBits) + first + i),
                new SqliteParameter($"@b{i}", passages[first + i]),
            });
            var sql = $"""INSERT INTO "SearchPassages" ("rowid", "Body") VALUES {values}""";
            await db.Database.ExecuteSqlRawAsync(sql, parameters, ct);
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
        const string actual = """SELECT "FileId", "OwnerId", "Source", "SourceId", "Body" FROM "SearchEntryTexts" WHERE "Source" IN ('name', 'tag', 'field')""";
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
        return new SearchRepair(files.Count, removed, added, await SplitWholeAttachmentsAsync(db, ct));
    }

    /// <summary>
    /// Batches of at most <paramref name="count"/> items holding at most <see cref="BatchBytes"/> of text, or one item
    /// that is larger, so a transaction of long texts doesn't keep other writers waiting.
    /// </summary>
    internal static IEnumerable<List<T>> Batches<T>(IEnumerable<T> items, int count, Func<T, long> size)
    {
        var batch = new List<T>();
        var bytes = 0L;
        foreach (var item in items)
        {
            if (batch.Count == count || (batch.Count > 0 && bytes + size(item) > BatchBytes))
            {
                yield return batch;
                batch = [];
                bytes = 0;
            }
            batch.Add(item);
            bytes += size(item);
        }
        if (batch.Count > 0)
        {
            yield return batch;
        }
    }

    private sealed record WholeEntry(long Id, long Size);

    /// <summary>Splits attachment text that is indexed as one passage, as all of it was before passages.</summary>
    private static async Task<int> SplitWholeAttachmentsAsync(AvenvailDbContext db, CancellationToken ct)
    {
        var whole = await db.Database.SqlQueryRaw<WholeEntry>($"""
            SELECT e."Id", a."Size" FROM "SearchEntries" e JOIN "Attachments" a ON a."Id" = e."SourceId"
            WHERE e."Source" = 'attachment' AND a."Size" > {Passages.MaxLength}
              AND NOT EXISTS (SELECT 1 FROM "SearchPassages" WHERE "rowid" = (e."Id" << {PassageBits}) + 1)
              AND (SELECT length("Body") FROM "SearchPassages" WHERE "rowid" = e."Id" << {PassageBits}) > {Passages.MaxLength}
            """).ToListAsync(ct);
        var split = 0;
        foreach (var batch in Batches(whole, SplitBatch, w => w.Size))
        {
            await using var tx = await db.Database.BeginTransactionAsync(ct);
            foreach (var entry in batch.Select(w => w.Id))
            {
                var first = entry << PassageBits;
                var text = await db.Database.SqlQuery<string>($"""SELECT "Body" AS "Value" FROM "SearchPassages" WHERE "rowid" = {first}""").SingleOrDefaultAsync(ct);
                if (text is null || Passages.Split(text) is not { Count: > 1 } passages)
                {
                    continue;
                }
                await db.Database.ExecuteSqlAsync($"""DELETE FROM "SearchPassages" WHERE "rowid" = {first}""", ct);
                await AddPassagesAsync(db, entry, passages, ct);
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
                OR "Id" NOT IN (SELECT min("Id") FROM "SearchEntries" WHERE "Source" = 'attachment' GROUP BY "SourceId")
                OR EXISTS (
                    SELECT 1 FROM "Attachments" a JOIN "Transcripts" t ON t."FileId" = a."FileId"
                    WHERE a."Id" = "SearchEntries"."SourceId" AND a."Source" = 'transcript' AND t."State" = 'Outdated'))
            """, ct);
        var indexed = db.Database.SqlQueryRaw<Guid>("""SELECT "SourceId" AS "Value" FROM "SearchEntries" WHERE "Source" = 'attachment'""");
        var missing = await db.Set<Attachment>().AsNoTracking().Include(a => a.Blob)
            .Where(a => (a.Kind == "text" || a.Kind == "markdown") && !indexed.Contains(a.Id))
            .Where(a => a.Source != ProvenanceSources.Transcript
                || !db.Set<Transcription.Transcript>().Any(t => t.FileId == a.FileId && t.State == Transcription.TranscriptState.Outdated))
            .OrderBy(a => a.Id)
            .ToListAsync(ct);
        var added = 0;
        foreach (var batch in Batches(missing, AttachmentBatch, a => a.Size))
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
                    await Instance.AddAttachmentAsync(db, attachment.Id, attachment.FileId, text, ct);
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
            // Deleting an FTS5 table's rows indexes all of their text once more, so the table is made again instead.
            var passages = await db.Database.SqlQueryRaw<string>("""SELECT "sql" AS "Value" FROM "sqlite_master" WHERE "type" = 'table' AND "name" = 'SearchPassages'""").SingleAsync(ct);
            await db.Database.ExecuteSqlRawAsync("""DROP TABLE "SearchPassages" """, ct);
            await db.Database.ExecuteSqlRawAsync(passages, ct);
            await db.Database.ExecuteSqlRawAsync("""DELETE FROM "SearchEntries" """, ct);
            var fill = Insert + Expected("1 = 1");
            await db.Database.ExecuteSqlRawAsync(fill, ct);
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
            logger.LogInformation("Search index reconciled: {Files} files refreshed, {Removed} stale attachment entries removed, {Added} attachments indexed, {Split} split into passages",
                repair.FilesRefreshed, repair.AttachmentsRemoved, repair.AttachmentsAdded, repair.AttachmentsSplit);
        }
    }
}
