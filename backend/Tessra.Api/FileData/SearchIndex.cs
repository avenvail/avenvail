using System.Text;
using System.Text.RegularExpressions;
using Microsoft.EntityFrameworkCore;
using Tessra.Api.Data;
using Tessra.Api.Storage;
using Tessra.Plugins;

namespace Tessra.Api.FileData;

/// <summary>A span of a search snippet; <paramref name="Hit"/> marks text that matched.</summary>
public sealed record SnippetPart(string Text, bool Hit);

/// <param name="From">The step type whose output the attachment holds, such as <c>tessra.ocr.extract-text</c>, when a workflow stored it.</param>
public sealed record SearchSnippet(Guid AttachmentId, string AttachmentName, IReadOnlyList<SnippetPart> Parts, string? From = null)
{
    /// <summary>The step's name, such as Extract text, when <see cref="From"/> is a known step.</summary>
    public string? FromName { get; init; }

    public string? FromIcon { get; init; }
}

/// <summary>
/// Full-text search over text and Markdown attachments, in the SQLite FTS5 table <c>AttachmentSearch</c>. Entries
/// are written in the same transaction as their attachment. <see cref="ReconcileAsync"/> repairs drift (a restore
/// from an older database, an interrupted write) and <see cref="RebuildAsync"/> starts over from storage.
/// </summary>
public static partial class SearchIndex
{
    public const int MaxTerms = 8;
    private const char HitStart = '\u0001';
    private const char HitEnd = '\u0002';

    public static async Task AddAsync(TessraDbContext db, Guid attachmentId, Guid fileId, string text, CancellationToken ct)
    {
        await db.Database.ExecuteSqlAsync($"""INSERT INTO "AttachmentSearch" ("AttachmentId", "FileId", "Body") VALUES ({attachmentId}, {fileId}, {text})""", ct);
    }

    public static async Task RemoveAsync(TessraDbContext db, Guid attachmentId, CancellationToken ct)
    {
        await db.Database.ExecuteSqlAsync($"""DELETE FROM "AttachmentSearch" WHERE "AttachmentId" = {attachmentId}""", ct);
    }

    /// <summary>
    /// An FTS5 query matching every word of <paramref name="q"/> as a prefix, or null when it has no words. Words are
    /// quoted, so operators and punctuation in the input are never interpreted.
    /// </summary>
    public static string? Match(string? q)
    {
        if (string.IsNullOrWhiteSpace(q))
        {
            return null;
        }
        var terms = WordPattern().Matches(q).Select(m => m.Value).Distinct(StringComparer.OrdinalIgnoreCase).Take(MaxTerms).ToList();
        return terms.Count == 0 ? null : string.Join(' ', terms.Select(t => $"\"{t}\"*"));
    }

    [GeneratedRegex(@"[\p{L}\p{N}]+")]
    private static partial Regex WordPattern();

    /// <summary>Ids of files with an attachment matching <paramref name="match"/>, composable into a file query.</summary>
    public static IQueryable<Guid> FileIds(TessraDbContext db, string match) =>
        db.Database.SqlQuery<Guid>($"""SELECT "FileId" AS "Value" FROM "AttachmentSearch" WHERE "AttachmentSearch" MATCH {match}""");

    private sealed record SnippetRow(Guid FileId, Guid AttachmentId, string Snippet);

    /// <summary>The best matching snippet per file, for the given files.</summary>
    public static async Task<Dictionary<Guid, SearchSnippet>> SnippetsAsync(TessraDbContext db, string match, IReadOnlyCollection<Guid> fileIds, CancellationToken ct)
    {
        if (fileIds.Count == 0)
        {
            return [];
        }
        var ids = fileIds.ToList();
        var rows = await db.Database.SqlQuery<SnippetRow>($"""
            SELECT "FileId", "AttachmentId", snippet("AttachmentSearch", 2, char(1), char(2), '…', 8) AS "Snippet"
            FROM "AttachmentSearch" WHERE "AttachmentSearch" MATCH {match} ORDER BY rank
            """)
            .Where(r => ids.Contains(r.FileId))
            .ToListAsync(ct);
        var best = rows.GroupBy(r => r.FileId).Select(g => g.First()).ToList();
        var attachmentIds = best.Select(r => r.AttachmentId).ToList();
        var attachments = await db.Set<Attachment>().AsNoTracking().Where(a => attachmentIds.Contains(a.Id))
            .ToDictionaryAsync(a => a.Id, a => new { a.Name, a.Provenance }, ct);
        return best.Where(r => attachments.ContainsKey(r.AttachmentId))
            .ToDictionary(r => r.FileId, r => new SearchSnippet(r.AttachmentId, attachments[r.AttachmentId].Name, Parts(r.Snippet), ContentFrom(attachments[r.AttachmentId].Provenance)));
    }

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
        catch (Exception e) when (e is System.Text.Json.JsonException or InvalidOperationException)
        {
            return null;
        }
    }

    private static List<SnippetPart> Parts(string snippet)
    {
        var parts = new List<SnippetPart>();
        var current = new StringBuilder();
        var hit = false;
        foreach (var c in snippet)
        {
            if (c is HitStart or HitEnd)
            {
                if (current.Length > 0)
                {
                    parts.Add(new SnippetPart(Clean(current.ToString()), hit));
                    current.Clear();
                }
                hit = c == HitStart;
                continue;
            }
            current.Append(c);
        }
        if (current.Length > 0)
        {
            parts.Add(new SnippetPart(Clean(current.ToString()), hit));
        }
        return parts;
    }

    private static string Clean(string s) => WhitespacePattern().Replace(s, " ");

    [GeneratedRegex(@"\s+")]
    private static partial Regex WhitespacePattern();

    /// <summary>Removes entries whose attachment is gone and indexes searchable attachments that have no entry.</summary>
    /// <returns>How many entries were removed and added.</returns>
    public static async Task<(int Removed, int Added)> ReconcileAsync(TessraDbContext db, IStorageProvider storage, ILogger logger, CancellationToken ct)
    {
        var removed = await db.Database.ExecuteSqlAsync($"""
            DELETE FROM "AttachmentSearch" WHERE "AttachmentId" NOT IN (SELECT "Id" FROM "Attachments" WHERE "Kind" IN ('text', 'markdown'))
            """, ct);
        var indexed = db.Database.SqlQuery<Guid>($"""SELECT "AttachmentId" AS "Value" FROM "AttachmentSearch" """);
        var missing = await db.Set<Attachment>().AsNoTracking().Include(a => a.Blob)
            .Where(a => (a.Kind == "text" || a.Kind == "markdown") && !indexed.Contains(a.Id))
            .OrderBy(a => a.Id)
            .ToListAsync(ct);
        var added = 0;
        foreach (var attachment in missing)
        {
            try
            {
                string text;
                await using (var stream = await storage.OpenReadAsync(attachment.Blob.ObjectKey, null, ct))
                using (var reader = new StreamReader(stream, Encoding.UTF8))
                {
                    text = await reader.ReadToEndAsync(ct);
                }
                await AddAsync(db, attachment.Id, attachment.FileId, text, ct);
                added++;
            }
            catch (StorageObjectNotFoundException)
            {
                logger.LogWarning("Attachment {AttachmentId} has no stored content; it can't be searched", attachment.Id);
            }
        }
        return (removed, added);
    }

    /// <summary>Empties the index and fills it again from storage.</summary>
    public static async Task<int> RebuildAsync(TessraDbContext db, IStorageProvider storage, ILogger logger, CancellationToken ct)
    {
        await db.Database.ExecuteSqlAsync($"""DELETE FROM "AttachmentSearch" """, ct);
        var (_, added) = await ReconcileAsync(db, storage, logger, ct);
        return added;
    }
}

public sealed class SearchReconcileJob(TessraDbContext db, IStorageProvider storage, ILogger<SearchReconcileJob> logger) : IJobHandler
{
    public const string Type = "search.reconcile";

    public async Task RunAsync(JobContext job, CancellationToken ct)
    {
        var (removed, added) = await SearchIndex.ReconcileAsync(db, storage, logger, ct);
        if (removed + added > 0)
        {
            logger.LogInformation("Search index reconciled: {Removed} stale entries removed, {Added} attachments indexed", removed, added);
        }
    }
}
