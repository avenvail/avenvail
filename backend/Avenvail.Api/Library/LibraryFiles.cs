using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Avenvail.Api.Configuration;
using Avenvail.Api.Data;
using Avenvail.Api.FileData;
using Avenvail.Api.Files;
using Avenvail.Api.Sharing;
using Avenvail.Api.Workflows;
using Avenvail.Api.Transcription;
using Avenvail.Plugins;
using static Avenvail.Api.Files.FileEndpoints;
using static Avenvail.Api.Files.BulkEndpoints;

namespace Avenvail.Api.Library;

/// <param name="Folder">A folder id or <c>root</c>; null lists the whole library.</param>
/// <param name="Fields"><c>field.{id}</c> filters and their values.</param>
public sealed record FileListQuery(
    string? Q = null,
    string? Sort = null,
    IReadOnlyList<string>? Types = null,
    string? Folder = null,
    bool? Recursive = null,
    IReadOnlyList<Guid>? Tags = null,
    string? Match = null,
    IReadOnlyList<Guid>? Ids = null,
    string? Cursor = null,
    int? Limit = null,
    IReadOnlyList<KeyValuePair<string, string>>? Fields = null,
    string? Only = null);

/// <summary>A person's files: listing and search, details, rename, move and trash.</summary>
public sealed class LibraryFiles(IServiceScopeFactory scopes,
    AvenvailDbContext db,
    ShareIssuer shares,
    IOptions<AvenvailOptions> options,
    IEnumerable<IFileProcessor> processors,
    NodeRegistry nodes,
    FileLifecycleService lifecycle)
{
    private const int MatchesPerFile = 3;

    private static readonly string[] Sorts = ["newest", "oldest", "name-asc", "name-desc", "size-asc", "size-desc", "best"];

    public Task<LibraryResult<FileListPage>> ListAsync(LibraryActor actor, FileListQuery request, CancellationToken ct) => scopes.InOwnScopeAsync((LibraryFiles s) => s.ListCoreAsync(actor, request, ct));


    internal async Task<LibraryResult<FileListPage>> ListCoreAsync(LibraryActor actor, FileListQuery request, CancellationToken ct)
    {
        var sort = request.Sort switch
        {
            null => "newest",
            "name" => "name-asc",
            "size" => "size-desc",
            var s => s,
        };
        if (!Sorts.Contains(sort))
        {
            return new LibraryProblem(StatusCodes.Status400BadRequest, "invalid_sort", "Sort must be newest, oldest, name-asc, name-desc, size-asc, size-desc or best.");
        }
        var types = request.Types ?? [];
        if (types.Any(t => !FileCategories.All.Contains(t)))
        {
            return new LibraryProblem(StatusCodes.Status400BadRequest, "invalid_type", "Type must be image, video, audio, document, text, archive or other.");
        }
        if (request.Match is not null and not "all" and not "any")
        {
            return new LibraryProblem(StatusCodes.Status400BadRequest, "invalid_match", "Tag matching must be all or any.");
        }
        if (request.Only is not null and not "contents" and not "other")
        {
            return new LibraryProblem(StatusCodes.Status400BadRequest, "invalid_only", "Only must be contents or other.");
        }
        FileCursor? after = null;
        if (request.Cursor is not null && (after = FileCursor.Parse(request.Cursor, sort)) is null)
        {
            return new LibraryProblem(StatusCodes.Status400BadRequest, "invalid_cursor", "The page cursor is not valid. Reload the list.");
        }
        var take = Math.Clamp(request.Limit ?? 60, 1, 200);

        var ownerId = actor.OwnerId;
        var search = await SearchFilters.ParseAsync(db, request.Q, ownerId, ct);
        if (!search.IsValid)
        {
            return InvalidSearch(search);
        }
        var query = db.Files.Where(f => f.OwnerId == ownerId && f.State == FileState.Active);
        if (request.Folder == "root")
        {
            query = query.Where(f => f.FolderId == null);
        }
        else if (request.Folder is not null)
        {
            if (!Guid.TryParse(request.Folder, out var folderId) || await FolderEndpoints.ActiveAsync(db, folderId, ownerId, ct) is null)
            {
                return LibraryProblems.FolderNotFound;
            }
            if (request.Recursive == true)
            {
                var scope = await FolderEndpoints.SubtreeAsync(db, folderId, ownerId, ct);
                query = query.Where(f => f.FolderId != null && scope.Contains(f.FolderId.Value));
            }
            else
            {
                query = query.Where(f => f.FolderId == folderId);
            }
        }
        if (request.Ids is { Count: > 0 })
        {
            var ids = request.Ids.Distinct().Take(200).ToList();
            query = query.Where(f => ids.Contains(f.Id));
        }
        var tagIds = (request.Tags ?? []).Distinct().ToList();
        if (tagIds.Count > 0)
        {
            if (await db.Tags.CountAsync(t => t.OwnerId == ownerId && tagIds.Contains(t.Id), ct) != tagIds.Count)
            {
                return LibraryProblems.TagNotFound;
            }
            if (request.Match == "any")
            {
                query = query.Where(f => f.Tags.Any(ft => tagIds.Contains(ft.TagId)));
            }
            else
            {
                foreach (var tagId in tagIds)
                {
                    query = query.Where(f => f.Tags.Any(ft => ft.TagId == tagId));
                }
            }
        }
        var fieldFilter = await FieldFilters.ApplyAsync(db, query, request.Fields ?? [], ownerId, ct);
        if (fieldFilter.Problem is { } problem)
        {
            return problem;
        }
        query = SearchFilters.Apply(db, fieldFilter.Query, search, ownerId);
        if (!search.Text.IsEmpty)
        {
            query = db.Search.Filter(db, query, search.Text, ownerId);
        }
        if (request.Only is { } only)
        {
            query = db.Search.SplitByContents(db, query, search.Text, ownerId, contents: only == "contents");
        }
        if (types.Count > 0)
        {
            query = query.Where(FileCategories.Any(types));
        }
        int? total = after is null ? await query.CountAsync(ct) : null;
        List<(Guid Id, int Score)>? ranked = null;
        if (sort == "best" && !search.Text.IsEmpty)
        {
            var scored = query.Join(db.Search.Scores(db, search.Text, ownerId), f => f.Id, s => s.FileId, (f, s) => new { f.Id, s.Score });
            if (after is not null)
            {
                var score = (int)after.Size;
                scored = scored.Where(x => x.Score < score || (x.Score == score && x.Id.CompareTo(after.Id) < 0));
            }
            ranked = [.. (await scored.OrderByDescending(x => x.Score).ThenByDescending(x => x.Id).Take(take + 1).ToListAsync(ct)).Select(x => (x.Id, x.Score))];
            var rankedIds = ranked.Select(r => r.Id).ToList();
            query = db.Files.Where(f => f.OwnerId == ownerId && f.State == FileState.Active && rankedIds.Contains(f.Id));
        }
        else
        {
            query = FileCursor.Apply(query, sort, after).Take(take + 1);
        }

        var now = DateTime.UtcNow;
        var textName = AttachmentEndpoints.DocumentTextName;
        var rows = await query
            .Select(f => new
            {
                f.Id,
                f.DisplayName,
                f.MimeType,
                f.Size,
                f.CreatedAt,
                f.Revision,
                f.FolderId,
                f.Width,
                f.Height,
                f.TakenAt,
                f.DurationMs,
                Thumbnail = f.Derivatives.Where(d => d.Kind == DerivativeKinds.Thumbnail).Select(d => (Guid?)d.BlobId).FirstOrDefault(),
                Text = db.Set<Attachment>().Where(a => a.FileId == f.Id && a.NormalizedName == textName).Select(a => (Guid?)a.Id).FirstOrDefault(),
                HasTranscript = db.Set<Transcript>().Any(t => t.FileId == f.Id),
                Tags = f.Tags.OrderBy(ft => ft.Tag.NormalizedName).Select(ft => new TagEndpoints.TagRef(ft.TagId, ft.Tag.Name)).ToList(),
                Share = f.Shares
                    .Where(s => s.RevokedAt == null && (s.ExpiresAt == null || s.ExpiresAt > now))
                    .OrderBy(s => s.Id)
                    .Select(s => s.ProtectedToken)
                    .FirstOrDefault(),
            })
            .ToListAsync(ct);

        if (ranked is not null)
        {
            var order = ranked.Select((r, i) => (r.Id, i)).ToDictionary(x => x.Id, x => x.i);
            rows = [.. rows.OrderBy(r => order[r.Id])];
        }
        var o = options.Value;
        var page = rows.Take(take).ToList();
        IReadOnlyCollection<Guid>? filterFields = search.Text.Include.Count == 0
            ? [.. search.HighlightFilters.Select(p => p.FieldId!.Value)]
            : null;
        var matches = await db.Search.MatchesAsync(db, request.Only == "contents" ? search.Text : search.Highlight, search.Text, ownerId, [.. page.Select(r => r.Id)], MatchesPerFile, ct, filterFields);
        foreach (var (fileId, found) in matches)
        {
            matches[fileId] = found with
            {
                Top = [.. found.Top.Select(m => m.From is { } from && nodes.LatestVersion(from) is { } version && nodes.Find(from, version) is { } node
                    ? m with { FromName = node.Descriptor.Name, FromIcon = node.Descriptor.Icon }
                    : m)],
            };
        }
        var automation = await FileAutomation.StatusesAsync(db, ownerId, [.. page.Select(r => r.Id)], processors, ct);
        var next = rows.Count <= take ? null
            : ranked is not null ? FileCursor.Encode(sort, page[^1].Id, page[^1].DisplayName, ranked[take - 1].Score)
            : FileCursor.Encode(sort, page[^1].Id, page[^1].DisplayName, page[^1].Size);
        return new FileListPage(
            [.. page.Select(r => new FileListItem(
                r.Id, r.DisplayName, r.MimeType, r.Size, r.CreatedAt, r.Revision, r.FolderId, r.Tags,
                ContentPath(r.Id),
                r.Share is null ? null : o.Url($"/s/{shares.Unprotect(r.Share)}"),
                ThumbnailPath(r.Id, r.Thumbnail),
                r.Width,
                r.Height,
                r.TakenAt,
                matches.GetValueOrDefault(r.Id)?.Top,
                automation.GetValueOrDefault(r.Id),
                r.Text is { } text ? AttachmentEndpoints.ContentPath(r.Id, text) : null,
                r.DurationMs,
                MatchedIn(matches.GetValueOrDefault(r.Id)?.Kinds, r.DisplayName, search.Text),
                r.HasTranscript))],
            next,
            total);
    }

    /// <summary>The kinds of sources the search's words matched, with the name when it contains a word or the search text, compared as the name filter and the contents split compare it.</summary>
    private static IReadOnlyList<string>? MatchedIn(IReadOnlyList<string>? kinds, string name, SearchQuery words)
    {
        var inName = words.Include.Select(t => t.Text).Append(words.NameText)
            .Any(t => t.Length > 0 && SearchIndex.LikeContains(name, t));
        if (!inName || kinds?.Contains(SearchSources.Name) == true)
        {
            return kinds is { Count: > 0 } ? kinds : null;
        }
        return [.. (kinds ?? []).Append(SearchSources.Name).Order(StringComparer.Ordinal)];
    }

    public Task<LibraryResult<FileDetail>> GetAsync(LibraryActor actor, Guid id, CancellationToken ct) => scopes.InOwnScopeAsync((LibraryFiles s) => s.GetCoreAsync(actor, id, ct));


    internal async Task<LibraryResult<FileDetail>> GetCoreAsync(LibraryActor actor, Guid id, CancellationToken ct)
    {
        var file = await FindAsync(db, id, actor.OwnerId, ct);
        return file is null ? LibraryProblems.NotFound : await DetailAsync(file, ct);
    }

    /// <summary>Renames a file. Share URLs and the object key do not change.</summary>
    public Task<LibraryResult<FileDetail>> RenameAsync(LibraryActor actor, Guid id, string? name, int? revision, CancellationToken ct) => scopes.InOwnScopeAsync((LibraryFiles s) => s.RenameCoreAsync(actor, id, name, revision, ct));

    internal async Task<LibraryResult<FileDetail>> RenameCoreAsync(LibraryActor actor, Guid id, string? name, int? revision, CancellationToken ct)
    {
        if (revision is not { } expected)
        {
            return LibraryProblems.RevisionRequired("file");
        }
        if (string.IsNullOrWhiteSpace(name))
        {
            return new LibraryProblem(StatusCodes.Status400BadRequest, "name_required", "A file name is required.");
        }
        var file = await FindAsync(db, id, actor.OwnerId, ct);
        if (file is null)
        {
            return LibraryProblems.NotFound;
        }
        if (file.Revision != expected)
        {
            return LibraryProblems.FileConflict;
        }

        file.DisplayName = UploadService.SanitizeFileName(name);
        db.Entry(file).Property(f => f.Revision).OriginalValue = expected;
        file.Revision = expected + 1;
        db.OutboxEvents.Add(new OutboxEvent
        {
            Type = "file.updated",
            Payload = JsonSerializer.Serialize(new { fileId = file.Id, ownerId = file.OwnerId, revision = file.Revision }),
        });
        try
        {
            await db.SaveChangesAsync(ct);
        }
        catch (DbUpdateConcurrencyException)
        {
            return LibraryProblems.FileConflict;
        }
        return await DetailAsync(file, ct);
    }

    /// <summary>Moves the file into a folder, or to the root when <paramref name="folderId"/> is null. Share URLs and the object key do not change.</summary>
    public Task<LibraryResult<FileDetail>> MoveAsync(LibraryActor actor, Guid id, Guid? folderId, int? revision, CancellationToken ct) => scopes.InOwnScopeAsync((LibraryFiles s) => s.MoveCoreAsync(actor, id, folderId, revision, ct));

    internal async Task<LibraryResult<FileDetail>> MoveCoreAsync(LibraryActor actor, Guid id, Guid? folderId, int? revision, CancellationToken ct)
    {
        if (revision is not { } expected)
        {
            return LibraryProblems.RevisionRequired("file");
        }
        var ownerId = actor.OwnerId;
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        var file = await FindAsync(db, id, ownerId, ct);
        if (file is null)
        {
            return LibraryProblems.NotFound;
        }
        if (file.Revision != expected)
        {
            return LibraryProblems.FileConflict;
        }
        if (folderId is { } target && await FolderEndpoints.ActiveAsync(db, target, ownerId, ct) is null)
        {
            return LibraryProblems.FolderNotFound;
        }
        if (file.FolderId != folderId)
        {
            file.FolderId = folderId;
            file.Revision++;
            db.OutboxEvents.Add(new OutboxEvent
            {
                Type = "file.moved",
                Payload = JsonSerializer.Serialize(new { fileId = file.Id, ownerId = file.OwnerId, folderId = file.FolderId }),
            });
            try
            {
                await db.SaveChangesAsync(ct);
            }
            catch (DbUpdateConcurrencyException)
            {
                return LibraryProblems.FileConflict;
            }
            await tx.CommitAsync(ct);
        }
        return await DetailAsync(file, ct);
    }

    /// <summary>Moves the file to Trash, or deletes it for good when trash retention is zero.</summary>
    public Task<LibraryResult<bool>> TrashAsync(LibraryActor actor, Guid id, CancellationToken ct) => scopes.InOwnScopeAsync((LibraryFiles s) => s.TrashCoreAsync(actor, id, ct));

    internal async Task<LibraryResult<bool>> TrashCoreAsync(LibraryActor actor, Guid id, CancellationToken ct)
    {
        var file = await FindAsync(db, id, actor.OwnerId, ct);
        if (file is null)
        {
            return LibraryProblems.NotFound;
        }
        try
        {
            await lifecycle.TrashAsync(file, ct);
        }
        catch (DbUpdateConcurrencyException)
        {
            return LibraryProblems.FileConflict;
        }
        return true;
    }

    /// <summary>
    /// Moves, tags, untags or trashes up to <see cref="BulkEndpoints.MaxItems"/> files at once. Files that aren't the
    /// owner's or aren't active are reported as not_found while the rest are changed.
    /// </summary>
    public Task<LibraryResult<BulkResult>> BulkAsync(LibraryActor actor, FileBulkRequest body, CancellationToken ct) => scopes.InOwnScopeAsync((LibraryFiles s) => s.BulkCoreAsync(actor, body, ct));

    internal async Task<LibraryResult<BulkResult>> BulkCoreAsync(LibraryActor actor, FileBulkRequest body, CancellationToken ct)
    {
        if (body.Action is not ("move" or "tag" or "untag" or "trash"))
        {
            return new LibraryProblem(StatusCodes.Status400BadRequest, "bulk_action_invalid", "Action must be move, tag, untag or trash.");
        }
        if (BulkEndpoints.Ids(body.Ids) is not { } ids)
        {
            return BulkEndpoints.IdsInvalidProblem;
        }
        string? tagName = null;
        if (body.Action == "tag" && (tagName = TagNames.Clean(body.Tag)) is null)
        {
            return LibraryTags.NameInvalid;
        }

        var ownerId = actor.OwnerId;
        await using var tx = body.Action == "trash" ? null : await db.Database.BeginTransactionAsync(ct);
        Tag? tag = null;
        if (body.Action == "move" && body.FolderId is { } folderId && await FolderEndpoints.ActiveAsync(db, folderId, ownerId, ct) is null)
        {
            return LibraryProblems.FolderNotFound;
        }
        if (body.Action == "untag" && (tag = await db.Tags.SingleOrDefaultAsync(t => t.Id == body.TagId && t.OwnerId == ownerId, ct)) is null)
        {
            return LibraryProblems.TagNotFound;
        }

        var query = db.Files.Where(f => ids.Contains(f.Id) && f.OwnerId == ownerId && f.State == FileState.Active);
        if (body.Action == "trash")
        {
            query = query.Include(f => f.Blob).Include(f => f.Shares).AsSplitQuery();
        }
        var files = await query.ToListAsync(ct);
        bool? trashed = null;

        try
        {
            switch (body.Action)
            {
                case "move":
                    foreach (var file in files.Where(f => f.FolderId != body.FolderId))
                    {
                        file.FolderId = body.FolderId;
                        file.Revision++;
                        BulkEvent("file.moved", new { fileId = file.Id, ownerId, folderId = file.FolderId });
                    }
                    await db.SaveChangesAsync(ct);
                    break;
                case "tag":
                    var normalized = TagNames.Normalize(tagName!);
                    tag = await db.Tags.SingleOrDefaultAsync(t => t.OwnerId == ownerId && t.NormalizedName == normalized, ct);
                    if (tag is null)
                    {
                        tag = new Tag { OwnerId = ownerId, Name = tagName!, NormalizedName = normalized };
                        db.Tags.Add(tag);
                    }
                    var tagged = await db.FileTags.Where(ft => ft.TagId == tag.Id && ids.Contains(ft.FileId)).Select(ft => ft.FileId).ToListAsync(ct);
                    foreach (var file in files.Where(f => !tagged.Contains(f.Id)))
                    {
                        db.FileTags.Add(new FileTag { FileId = file.Id, TagId = tag.Id });
                        BulkEvent("file.tagged", new { fileId = file.Id, ownerId, tagId = tag.Id });
                    }
                    await db.SaveChangesAsync(ct);
                    break;
                case "untag":
                    var fileIds = files.Select(f => f.Id).ToList();
                    var links = await db.FileTags.Where(ft => ft.TagId == tag!.Id && fileIds.Contains(ft.FileId)).ToListAsync(ct);
                    db.FileTags.RemoveRange(links);
                    foreach (var link in links)
                    {
                        BulkEvent("file.untagged", new { fileId = link.FileId, ownerId, tagId = tag!.Id });
                    }
                    await db.SaveChangesAsync(ct);
                    break;
                case "trash":
                    trashed = await lifecycle.TrashAsync(files, ct);
                    break;
            }
            if (tx is not null)
            {
                await tx.CommitAsync(ct);
            }
        }
        catch (DbUpdateConcurrencyException)
        {
            return LibraryProblems.FileConflict;
        }

        var found = files.Select(f => f.Id).ToHashSet();
        var items = ids.Select(id => new BulkItem(id, found.Contains(id), found.Contains(id) ? null : "not_found")).ToList();
        return new BulkResult(items, found.Count, ids.Count - found.Count, trashed, tag is null ? null : new TagEndpoints.TagRef(tag.Id, tag.Name));
    }

    /// <summary>
    /// Adds tags to one active file of the owner, creating tags that don't exist, all or nothing: a missing file or an
    /// invalid name changes nothing. Returns the tags as stored.
    /// </summary>
    public Task<LibraryResult<IReadOnlyList<TagEndpoints.TagRef>>> AddTagsAsync(LibraryActor actor, Guid fileId, IReadOnlyList<string> names, CancellationToken ct) =>
        scopes.InOwnScopeAsync((LibraryFiles s) => s.AddTagsCoreAsync(actor, fileId, names, ct));

    internal async Task<LibraryResult<IReadOnlyList<TagEndpoints.TagRef>>> AddTagsCoreAsync(LibraryActor actor, Guid fileId, IReadOnlyList<string> names, CancellationToken ct)
    {
        var clean = new List<string>();
        foreach (var name in names)
        {
            if (TagNames.Clean(name) is not { } tagName)
            {
                return LibraryTags.NameInvalid;
            }
            if (!clean.Any(c => TagNames.Normalize(c) == TagNames.Normalize(tagName)))
            {
                clean.Add(tagName);
            }
        }
        if (clean.Count == 0)
        {
            return new LibraryProblem(StatusCodes.Status400BadRequest, "tags_required", "Give at least one tag name.");
        }
        var ownerId = actor.OwnerId;
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        if (!await db.Files.AnyAsync(f => f.Id == fileId && f.OwnerId == ownerId && f.State == FileState.Active, ct))
        {
            return LibraryProblems.NotFound;
        }
        var normalized = clean.Select(TagNames.Normalize).ToList();
        var existing = await db.Tags.Where(t => t.OwnerId == ownerId && normalized.Contains(t.NormalizedName)).ToListAsync(ct);
        var tags = clean.Select(name => existing.FirstOrDefault(t => t.NormalizedName == TagNames.Normalize(name))
            ?? db.Tags.Add(new Tag { OwnerId = ownerId, Name = name, NormalizedName = TagNames.Normalize(name) }).Entity).ToList();
        var tagIds = tags.Select(t => t.Id).ToList();
        var already = await db.FileTags.Where(ft => ft.FileId == fileId && tagIds.Contains(ft.TagId)).Select(ft => ft.TagId).ToListAsync(ct);
        foreach (var tag in tags.Where(t => !already.Contains(t.Id)))
        {
            db.FileTags.Add(new FileTag { FileId = fileId, TagId = tag.Id });
            BulkEvent("file.tagged", new { fileId, ownerId, tagId = tag.Id });
        }
        await db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);
        return tags.Select(t => new TagEndpoints.TagRef(t.Id, t.Name)).ToList();
    }

    private void BulkEvent(string type, object payload) =>
        db.OutboxEvents.Add(new OutboxEvent { Type = type, Payload = JsonSerializer.Serialize(payload) });

    private Task<FileDetail> DetailAsync(StoredFile file, CancellationToken ct) => FileEndpoints.DetailAsync(db, file, shares, options.Value, ct, processors);

    private static LibraryProblem InvalidSearch(ParsedSearch search)
    {
        var problems = search.AllProblems.ToList();
        return new LibraryProblem(StatusCodes.Status400BadRequest, "search_invalid", string.Join(" ", problems.Select(p => p.Message)),
            new { problems = problems.Select(p => new { p.Code, p.Message, p.Args }) });
    }
}
