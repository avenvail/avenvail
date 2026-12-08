using System.Security.Claims;
using System.Text.Json;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Avenvail.Api.ApiDocs;
using Avenvail.Api.Common;
using Avenvail.Api.Configuration;
using Avenvail.Api.Data;
using Avenvail.Api.FileData;
using Avenvail.Api.Processing;
using Avenvail.Api.Security;
using Avenvail.Api.Sharing;
using Avenvail.Api.Storage;
using Avenvail.Plugins;

namespace Avenvail.Api.Files;

public static class FileEndpoints
{
    public static void MapFileEndpoints(this IEndpointRouteBuilder app)
    {
        var files = app.MapGroup("/api/v1/files");
        files.MapGet("/", ListAsync).RequireAuthorization(AuthPolicies.FilesRead).WithName("ListFiles").WithSummary("List files").Produces<FileListPage>();
        files.MapGet("/search-query", ParseSearchAsync).RequireAuthorization(AuthPolicies.FilesRead).WithName("ParseSearchQuery").WithSummary("Parse a search query").Produces<SearchQueryResult>();
        files.MapGet("/automation", AutomationAsync).RequireAuthorization(AuthPolicies.FilesRead).WithName("GetFilesAutomation").WithSummary("Get files' automation status").Produces<ItemList<AutomationItem>>();
        files.MapGet("/duplicates", Duplicates.ListAsync).RequireAuthorization(AuthPolicies.FilesRead).WithName("ListDuplicates").WithSummary("List groups of identical files").Produces<DuplicatePage>();
        files.MapGet("/duplicates/{sha256}", Duplicates.GetAsync).RequireAuthorization(AuthPolicies.FilesRead).WithName("GetDuplicateGroup").WithSummary("Get a group of identical files").Produces<DuplicateGroup>().ProducesProblem(StatusCodes.Status404NotFound);
        files.MapPost("/duplicates/{sha256}/cleanup", Duplicates.CleanupAsync).RequireAuthorization(AuthPolicies.FilesWrite).DisableAntiforgery().WithName("CleanUpDuplicates").WithSummary("Trash copies of a group of identical files").Produces<Duplicates.CleanupResult>().ProducesProblem(StatusCodes.Status409Conflict);
        files.MapGet("/{id:guid}", GetAsync).RequireAuthorization(AuthPolicies.FilesRead).WithName("GetFile").WithSummary("Get a file").Produces<FileDetail>();
        files.MapPatch("/{id:guid}", UpdateAsync).RequireAuthorization(AuthPolicies.FilesWrite).DisableAntiforgery().WithName("RenameFile").WithSummary("Rename a file").Produces<FileDetail>();
        files.MapPost("/{id:guid}/move", MoveAsync).RequireAuthorization(AuthPolicies.FilesWrite).DisableAntiforgery().WithName("MoveFile").WithSummary("Move a file to a folder").Produces<FileDetail>();
        files.MapDelete("/{id:guid}", DeleteAsync).RequireAuthorization(AuthPolicies.FilesWrite).DisableAntiforgery().WithName("TrashFile").WithSummary("Move a file to the trash").Produces(StatusCodes.Status204NoContent);
        files.MapGet("/{id:guid}/content", ContentAsync).RequireAuthorization(AuthPolicies.FilesRead).WithName("GetFileContent").WithSummary("Download a file").ProducesFile();
        files.MapMethods("/{id:guid}/content", ["HEAD"], ContentAsync).RequireAuthorization(AuthPolicies.FilesRead).WithName("CheckFileContent").WithSummary("Check a file's content headers").ProducesFile();
        files.MapGet("/{id:guid}/thumbnail", ThumbnailAsync).RequireAuthorization(AuthPolicies.FilesRead).WithName("GetFileThumbnail").WithSummary("Get a file's thumbnail").ProducesFile("image/webp");
        files.MapMethods("/{id:guid}/thumbnail", ["HEAD"], ThumbnailAsync).RequireAuthorization(AuthPolicies.FilesRead).WithName("CheckFileThumbnail").WithSummary("Check a file's thumbnail headers").ProducesFile("image/webp");
        files.MapPost("/{id:guid}/reprocess", ReprocessAsync).RequireAuthorization(AuthPolicies.FilesWrite).DisableAntiforgery().WithName("ReprocessFile").WithSummary("Process a file again").Produces<FileDetail>();
    }

    /// <param name="TextUrl">The text read from the document (its "Document text" attachment), when it has one.</param>
    public sealed record FileListItem(
        Guid Id, string Name, string MimeType, long Size, DateTime CreatedAt, int Revision, Guid? FolderId, IReadOnlyList<TagEndpoints.TagRef> Tags,
        string ContentUrl, string? ShareUrl, string? ThumbnailUrl, int? Width, int? Height, DateTime? TakenAt, IReadOnlyList<SearchMatch>? Matches = null, FileAutomationStatus? Automation = null,
        string? TextUrl = null, long? DurationMs = null);

    /// <param name="Name">The processor's name, as on the Processing settings page.</param>
    /// <param name="SkipReason">Why a skipped processor didn't run: it was off, the file was over the administrator's limit, its output was deleted, or it waits for a connection; these can still be run on this file by hand. <c>over_processor_limit</c> means the file is larger than the processor can ever take.</param>
    /// <param name="ErrorKind">For a failure: <c>permanent</c> when the file can't be processed as it is, <c>transient</c> when something else failed and retries ran out.</param>
    public sealed record ProcessingItem(
        string Processor,
        string Name,
        [property: ApiValues("queued", "succeeded", "failed", "skipped")] string State,
        string? Error,
        DateTime UpdatedAt,
        [property: ApiValues(ProcessorSkipReasons.Disabled, ProcessorSkipReasons.TooLarge, ProcessorSkipReasons.Removed, ProcessorSkipReasons.NeedsConnection, ProcessorSkipReasons.OverProcessorLimit)] string? SkipReason = null,
        [property: ApiValues(ProcessorErrorKinds.Permanent, ProcessorErrorKinds.Transient)] string? ErrorKind = null);

    public sealed record FileDetail(
        Guid Id,
        string Name,
        string OriginalName,
        string MimeType,
        long Size,
        DateTime CreatedAt,
        int Revision,
        Guid? FolderId,
        IReadOnlyList<TagEndpoints.TagRef> Tags,
        string ContentUrl,
        string? ThumbnailUrl,
        int? Width,
        int? Height,
        DateTime? TakenAt,
        IReadOnlyList<ProcessingItem> Processing,
        IReadOnlyList<ShareApiEndpoints.ShareItem> Shares,
        IReadOnlyList<FieldEndpoints.FileFieldItem> Fields,
        IReadOnlyList<AttachmentEndpoints.AttachmentItem> Attachments,
        IReadOnlyList<FileRunItem> Runs,
        Copies? Copies,
        CreatedBy? CreatedBy,
        MediaInfo? Media);

    /// <summary>What a media processor read from a video or audio file.</summary>
    /// <param name="DurationMs">How long it plays.</param>
    /// <param name="Bitrate">Bits per second over the whole file.</param>
    /// <param name="Rotation">Clockwise degrees a player turns the picture.</param>
    public sealed record MediaInfo(long? DurationMs, string? Format, string? VideoCodec, string? AudioCodec, double? FrameRate, long? Bitrate, int? Rotation, bool? HasAudio, int? AudioChannels, int? SampleRate);

    /// <summary>The workflow run that created the file.</summary>
    /// <param name="WorkflowName">Null when the workflow was deleted.</param>
    /// <param name="RunId">Null when the run's history is gone.</param>
    /// <param name="SourceFileId">The file the run was about, while it's still in the library.</param>
    public sealed record CreatedBy(Guid WorkflowId, string? WorkflowName, Guid? RunId, Guid? SourceFileId, string? SourceFileName);

    public sealed record AutomationItem(Guid FileId, FileAutomationStatus Status);

    public sealed record UpdateFileRequest(string? Name, int? Revision);

    /// <param name="Total">How many files match the filters; only on the first page.</param>
    public sealed record FileListPage(IReadOnlyList<FileListItem> Items, string? NextCursor, int? Total = null);

    private const int MatchesPerFile = 3;

    private static readonly string[] Sorts = ["newest", "oldest", "name-asc", "name-desc", "size-asc", "size-desc", "best"];

    /// <summary>
    /// Owner-scoped listing with filename search, type and tag filters and keyset pagination. <c>folder</c> is a
    /// folder ID or <c>root</c>; without it the whole library is listed. <c>recursive</c> widens a folder ID to its
    /// descendants. <c>tag</c> keeps files with every given tag, or any of them when <c>match</c> is <c>any</c>.
    /// <c>id</c> limits the result to the given files, so a client can check whether they still match.
    /// <c>q</c> matches names containing it, and files where each of its words starts a word somewhere on the file:
    /// its name, a tag, a searchable field or a text attachment. A quoted phrase must appear within one of those, and
    /// a word or phrase after <c>-</c> leaves out files that have it anywhere. <c>field.{id}</c>
    /// keeps files whose field has that value; an empty value keeps files where the field has any value.
    /// </summary>
    private static async Task<IResult> ListAsync(
        string? q, string? sort, [FromQuery] string[]? type, string? folder, bool? recursive, [FromQuery] Guid[]? tag, string? match, [FromQuery] Guid[]? id, string? cursor, int? limit,
        HttpRequest request, ClaimsPrincipal user, AvenvailDbContext db, ShareIssuer shares, IOptions<AvenvailOptions> options, Workflows.NodeRegistry nodes, CancellationToken ct)
    {
        sort = sort switch
        {
            null => "newest",
            "name" => "name-asc",
            "size" => "size-desc",
            _ => sort,
        };
        if (!Sorts.Contains(sort))
        {
            return ApiProblems.Result(StatusCodes.Status400BadRequest, "invalid_sort", "Sort must be newest, oldest, name-asc, name-desc, size-asc, size-desc or best.");
        }
        var types = type ?? [];
        if (types.Any(t => !FileCategories.All.Contains(t)))
        {
            return ApiProblems.Result(StatusCodes.Status400BadRequest, "invalid_type", "Type must be image, video, audio, document, text, archive or other.");
        }
        if (match is not null and not "all" and not "any")
        {
            return ApiProblems.Result(StatusCodes.Status400BadRequest, "invalid_match", "Tag matching must be all or any.");
        }
        FileCursor? after = null;
        if (cursor is not null && (after = FileCursor.Parse(cursor, sort)) is null)
        {
            return ApiProblems.Result(StatusCodes.Status400BadRequest, "invalid_cursor", "The page cursor is not valid. Reload the list.");
        }
        var take = Math.Clamp(limit ?? 60, 1, 200);

        var ownerId = OwnerId(user);
        var search = await SearchFilters.ParseAsync(db, q, ownerId, ct);
        if (!search.IsValid)
        {
            return InvalidSearch(search);
        }
        var query = db.Files.Where(f => f.OwnerId == ownerId && f.State == FileState.Active);
        if (folder == "root")
        {
            query = query.Where(f => f.FolderId == null);
        }
        else if (folder is not null)
        {
            if (!Guid.TryParse(folder, out var folderId) || await FolderEndpoints.ActiveAsync(db, folderId, ownerId, ct) is null)
            {
                return FolderEndpoints.FolderNotFound();
            }
            if (recursive == true)
            {
                var scope = await FolderEndpoints.SubtreeAsync(db, folderId, ownerId, ct);
                query = query.Where(f => f.FolderId != null && scope.Contains(f.FolderId.Value));
            }
            else
            {
                query = query.Where(f => f.FolderId == folderId);
            }
        }
        if (id is { Length: > 0 })
        {
            var ids = id.Distinct().Take(200).ToList();
            query = query.Where(f => ids.Contains(f.Id));
        }
        var tagIds = (tag ?? []).Distinct().ToList();
        if (tagIds.Count > 0)
        {
            if (await db.Tags.CountAsync(t => t.OwnerId == ownerId && tagIds.Contains(t.Id), ct) != tagIds.Count)
            {
                return TagEndpoints.TagNotFound();
            }
            if (match == "any")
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
        var fieldFilter = await FieldFilters.ApplyAsync(db, query, request.Query, ownerId, ct);
        if (fieldFilter.Problem is { } problem)
        {
            return problem;
        }
        query = SearchFilters.Apply(db, fieldFilter.Query, search, ownerId);
        if (!search.Text.IsEmpty)
        {
            query = db.Search.Filter(db, query, search.Text, ownerId);
        }
        if (types.Length > 0)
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
            query = query.Where(f => rankedIds.Contains(f.Id));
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
        var matches = await db.Search.MatchesAsync(db, search.Highlight, ownerId, [.. page.Select(r => r.Id)], MatchesPerFile, ct);
        foreach (var (fileId, list) in matches)
        {
            matches[fileId] = [.. list.Select(m => m.From is { } from && nodes.LatestVersion(from) is { } version && nodes.Find(from, version) is { } node
                ? m with { FromName = node.Descriptor.Name, FromIcon = node.Descriptor.Icon }
                : m)];
        }
        var runs = await FileAutomation.RunsAsync(db, ownerId, [.. page.Select(r => r.Id)], ct);
        var next = rows.Count <= take ? null
            : ranked is not null ? FileCursor.Encode(sort, page[^1].Id, page[^1].DisplayName, ranked[take - 1].Score)
            : FileCursor.Encode(sort, page[^1].Id, page[^1].DisplayName, page[^1].Size);
        return Results.Ok(new FileListPage(
            [.. page.Select(r => new FileListItem(
                r.Id, r.DisplayName, r.MimeType, r.Size, r.CreatedAt, r.Revision, r.FolderId, r.Tags,
                ContentPath(r.Id),
                r.Share is null ? null : o.Url($"/s/{shares.Unprotect(r.Share)}"),
                ThumbnailPath(r.Id, r.Thumbnail),
                r.Width,
                r.Height,
                r.TakenAt,
                matches.GetValueOrDefault(r.Id),
                FileAutomation.Status(runs.GetValueOrDefault(r.Id)),
                r.Text is { } text ? AttachmentEndpoints.ContentPath(r.Id, text) : null,
                r.DurationMs))],
            next,
            total));
    }


    public sealed record SearchQueryResult(IReadOnlyList<SearchPart> Parts, IReadOnlyList<SearchProblem> Problems);

    /// <summary>How <c>q</c> is read: its words, phrases and filters with their labels, and what's wrong with any of them.</summary>
    private static async Task<IResult> ParseSearchAsync(string? q, ClaimsPrincipal user, AvenvailDbContext db, CancellationToken ct)
    {
        var search = await SearchFilters.ParseAsync(db, q, OwnerId(user), ct);
        return Results.Ok(new SearchQueryResult(search.Parts, search.Problems));
    }

    private static async Task<IResult> GetAsync(Guid id, ClaimsPrincipal user, AvenvailDbContext db, ShareIssuer shares, IOptions<AvenvailOptions> options, [FromServices] IEnumerable<IFileProcessor> processors, CancellationToken ct)
    {
        var file = await FindAsync(db, id, OwnerId(user), ct);
        return file is null ? ApiProblems.NotFound() : Results.Ok(await DetailAsync(db, file, shares, options.Value, ct, processors));
    }

    private static async Task<IResult> ThumbnailAsync(Guid id, HttpContext ctx, AvenvailDbContext db, IStorageProvider storage, ILogger<StoredFile> logger, CancellationToken ct)
    {
        var ownerId = OwnerId(ctx.User);
        var file = await db.Files.Include(f => f.Blob).Include(f => f.Derivatives).ThenInclude(d => d.Blob)
            .AsSplitQuery()
            .SingleOrDefaultAsync(f => f.Id == id && f.OwnerId == ownerId && f.State == FileState.Active, ct);
        if (file is null || !await BlobServing.ServeThumbnailAsync(ctx, storage, file, isPublic: false, publicUntil: null, logger, ct))
        {
            return ApiProblems.NotFound();
        }
        return Results.Empty;
    }

    /// <summary>
    /// Runs the file processors on the file again, such as after a thumbnail failed, following the Processing settings.
    /// With <paramref name="processor"/>, runs only that processor, even if automatic processing is off for it or the file is over its automatic limit.
    /// </summary>
    private static async Task<IResult> ReprocessAsync(Guid id, string? processor, ClaimsPrincipal user, AvenvailDbContext db, FileProcessing processing, ShareIssuer shares, IOptions<AvenvailOptions> options, [FromServices] IEnumerable<IFileProcessor> processors, CancellationToken ct)
    {
        var file = await FindAsync(db, id, OwnerId(user), ct);
        if (file is null)
        {
            return ApiProblems.NotFound();
        }
        // Queuing decides whether the file is already done, so it holds the write lock like the jobs that finish processing.
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        if (processor is null)
        {
            await processing.QueueAsync(file, ct: ct);
        }
        else
        {
            var only = processing.Processors.SingleOrDefault(p => p.Id == processor);
            if (only is null)
            {
                return ApiProblems.NotFound();
            }
            if (!FileProcessing.Handles(only, FileProcessing.Describe(file)))
            {
                return ApiProblems.Result(StatusCodes.Status400BadRequest, "processor_unsupported", "The processor doesn't handle this file.");
            }
            await processing.QueueAsync(file, [only], ProcessingMode.Manual, ct);
        }
        await db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);
        return Results.Ok(await DetailAsync(db, file, shares, options.Value, ct, processors));
    }

    /// <summary>Renames a file. Share URLs and the object key do not change.</summary>
    private static async Task<IResult> UpdateAsync(Guid id, UpdateFileRequest body, ClaimsPrincipal user, AvenvailDbContext db, ShareIssuer shares, IOptions<AvenvailOptions> options, [FromServices] IEnumerable<IFileProcessor> processors, CancellationToken ct)
    {
        if (body.Revision is not { } revision)
        {
            return ApiProblems.Result(StatusCodes.Status400BadRequest, "revision_required", "Send the file's current revision with the change.");
        }
        if (string.IsNullOrWhiteSpace(body.Name))
        {
            return ApiProblems.Result(StatusCodes.Status400BadRequest, "name_required", "A file name is required.");
        }
        var file = await FindAsync(db, id, OwnerId(user), ct);
        if (file is null)
        {
            return ApiProblems.NotFound();
        }
        if (file.Revision != revision)
        {
            return Conflict();
        }

        file.DisplayName = UploadService.SanitizeFileName(body.Name);
        db.Entry(file).Property(f => f.Revision).OriginalValue = revision;
        file.Revision = revision + 1;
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
            return Conflict();
        }
        return Results.Ok(await DetailAsync(db, file, shares, options.Value, ct, processors));
    }

    /// <summary>Moves the file into a folder, or to the root when folderId is null. Share URLs and the object key do not change.</summary>
    private static async Task<IResult> MoveAsync(Guid id, FolderEndpoints.MoveRequest body, ClaimsPrincipal user, AvenvailDbContext db, ShareIssuer shares, IOptions<AvenvailOptions> options, [FromServices] IEnumerable<IFileProcessor> processors, CancellationToken ct)
    {
        if (body.Revision is not { } revision)
        {
            return ApiProblems.Result(StatusCodes.Status400BadRequest, "revision_required", "Send the file's current revision with the change.");
        }
        var ownerId = OwnerId(user);
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        var file = await FindAsync(db, id, ownerId, ct);
        if (file is null)
        {
            return ApiProblems.NotFound();
        }
        if (file.Revision != revision)
        {
            return Conflict();
        }
        if (body.FolderId is { } folderId && await FolderEndpoints.ActiveAsync(db, folderId, ownerId, ct) is null)
        {
            return FolderEndpoints.FolderNotFound();
        }
        if (file.FolderId != body.FolderId)
        {
            file.FolderId = body.FolderId;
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
                return Conflict();
            }
            await tx.CommitAsync(ct);
        }
        return Results.Ok(await DetailAsync(db, file, shares, options.Value, ct, processors));
    }

    /// <summary>Moves the file to Trash, or deletes it for good when trash retention is zero.</summary>
    private static async Task<IResult> DeleteAsync(Guid id, ClaimsPrincipal user, AvenvailDbContext db, FileLifecycleService lifecycle, CancellationToken ct)
    {
        var file = await FindAsync(db, id, OwnerId(user), ct);
        if (file is null)
        {
            return ApiProblems.NotFound();
        }
        try
        {
            await lifecycle.TrashAsync(file, ct);
        }
        catch (DbUpdateConcurrencyException)
        {
            return Conflict();
        }
        return Results.NoContent();
    }

    private static async Task<IResult> ContentAsync(Guid id, HttpContext ctx, AvenvailDbContext db, IStorageProvider storage, IOptions<AvenvailOptions> options, ILogger<StoredFile> logger, CancellationToken ct)
    {
        var ownerId = OwnerId(ctx.User);
        var file = await db.Files.Include(f => f.Blob)
            .SingleOrDefaultAsync(f => f.Id == id && f.OwnerId == ownerId && (f.State == FileState.Active || f.State == FileState.Pending), ct);
        if (file is { State: FileState.Pending })
        {
            if (!await PendingUploads.WaitForActiveAsync(db, id, options, ct))
            {
                return await PendingUploads.ProcessingAsync(db, id, ct) ? PendingUploads.Unavailable(ctx) : ApiProblems.NotFound();
            }
            db.ChangeTracker.Clear();
            file = await db.Files.Include(f => f.Blob).SingleOrDefaultAsync(f => f.Id == id && f.OwnerId == ownerId && f.State == FileState.Active, ct);
        }
        if (file is null)
        {
            return ApiProblems.NotFound();
        }
        await BlobServing.ServeAsync(ctx, storage, file, isPublic: false, publicUntil: null, logger, ct);
        return Results.Empty;
    }

    internal static Task<StoredFile?> FindAsync(AvenvailDbContext db, Guid id, Guid ownerId, CancellationToken ct) =>
        db.Files.Include(f => f.Blob).Include(f => f.Shares).Include(f => f.Tags).ThenInclude(ft => ft.Tag)
            .AsSplitQuery()
            .SingleOrDefaultAsync(f => f.Id == id && f.OwnerId == ownerId && f.State == FileState.Active, ct);

    private static readonly string[] VisibleSkips = [ProcessorSkipReasons.Disabled, ProcessorSkipReasons.TooLarge, ProcessorSkipReasons.Removed, ProcessorSkipReasons.NeedsConnection, ProcessorSkipReasons.OverProcessorLimit];

    internal static async Task<FileDetail> DetailAsync(AvenvailDbContext db, StoredFile file, ShareIssuer shares, AvenvailOptions options, CancellationToken ct, IEnumerable<IFileProcessor> processors)
    {
        var thumbnail = await db.Derivatives
            .Where(d => d.FileId == file.Id && d.Kind == DerivativeKinds.Thumbnail)
            .Select(d => (Guid?)d.BlobId)
            .FirstOrDefaultAsync(ct);
        var runs = await db.ProcessorRuns
            .Where(r => r.FileId == file.Id && (r.State != ProcessorRunState.Skipped || VisibleSkips.Contains(r.SkipReason)))
            .OrderBy(r => r.Processor)
            .ToListAsync(ct);
        var processing = runs
            .Where(r => processors.Any(p => p.Id == r.Processor))
            .Select(r => new ProcessingItem(r.Processor, processors.First(p => p.Id == r.Processor).Info.Name, r.State.ToString().ToLowerInvariant(), r.Error, r.UpdatedAt,
                r.State == ProcessorRunState.Skipped ? r.SkipReason : null, r.State == ProcessorRunState.Failed ? r.ErrorKind : null))
            .ToList();
        return new FileDetail(
            file.Id,
            file.DisplayName,
            file.OriginalName,
            file.MimeType,
            file.Size,
            file.CreatedAt,
            file.Revision,
            file.FolderId,
            [.. file.Tags.OrderBy(ft => ft.Tag.NormalizedName).Select(ft => new TagEndpoints.TagRef(ft.TagId, ft.Tag.Name))],
            ContentPath(file.Id),
            ThumbnailPath(file.Id, thumbnail),
            file.Width,
            file.Height,
            file.TakenAt,
            processing,
            [.. file.Shares.OrderBy(s => s.Id).Select(s => ShareApiEndpoints.Item(s, shares, options))],
            await FieldEndpoints.ForFileAsync(db, file.Id, ct),
            await AttachmentEndpoints.ForFileAsync(db, file.Id, ct),
            (await FileAutomation.RunsAsync(db, file.OwnerId, [file.Id], ct)).GetValueOrDefault(file.Id) ?? [],
            await Duplicates.NoteAsync(db, file.OwnerId, file.Blob?.Sha256 ?? await db.Blobs.Where(b => b.Id == file.BlobId).Select(b => b.Sha256).FirstOrDefaultAsync(ct), file.Id, ct),
            await CreatedByAsync(db, file, ct),
            MediaOf(file));
    }

    internal static MediaInfo? MediaOf(StoredFile file)
    {
        if (file.DurationMs is null && file.Media is null)
        {
            return null;
        }
        var details = MediaDetailsOf(file.Media);
        return new MediaInfo(file.DurationMs, details?.Format, details?.VideoCodec, details?.AudioCodec, details?.FrameRate, details?.Bitrate,
            details?.Rotation, details?.HasAudio, details?.AudioChannels, details?.SampleRate);
    }

    internal static MediaDetails? MediaDetailsOf(string? json)
    {
        if (json is null)
        {
            return null;
        }
        try
        {
            return System.Text.Json.JsonSerializer.Deserialize<MediaDetails>(json, MediaJson);
        }
        catch (System.Text.Json.JsonException)
        {
            return null;
        }
    }

    internal static readonly System.Text.Json.JsonSerializerOptions MediaJson = new(System.Text.Json.JsonSerializerDefaults.Web)
    {
        DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull,
    };

    private static async Task<CreatedBy?> CreatedByAsync(AvenvailDbContext db, StoredFile file, CancellationToken ct)
    {
        if (file.CreatedByWorkflowId is not { } workflowId)
        {
            return null;
        }
        var name = await db.Workflows.Where(w => w.Id == workflowId && w.OwnerId == file.OwnerId && w.DeletedAt == null).Select(w => w.Name).FirstOrDefaultAsync(ct);
        var run = file.CreatedByRunId is { } runId && await db.WorkflowRuns.AnyAsync(r => r.Id == runId && r.OwnerId == file.OwnerId, ct) ? runId : (Guid?)null;
        var source = file.SourceFileId is { } sourceId
            ? await db.Files.Where(f => f.Id == sourceId && f.OwnerId == file.OwnerId && f.State == FileState.Active).Select(f => new { f.Id, f.DisplayName }).FirstOrDefaultAsync(ct)
            : null;
        return new CreatedBy(workflowId, name, run, source?.Id, source?.DisplayName);
    }

    /// <summary>What workflows are doing with the given files. Files with nothing to show are left out.</summary>
    private static async Task<IResult> AutomationAsync([FromQuery] Guid[]? id, ClaimsPrincipal user, AvenvailDbContext db, CancellationToken ct)
    {
        var ids = (id ?? []).Distinct().Take(200).ToList();
        var runs = await FileAutomation.RunsAsync(db, OwnerId(user), ids, ct);
        return Results.Ok(new { items = runs.Select(r => FileAutomation.Status(r.Value) is { } status ? new AutomationItem(r.Key, status) : null).OfType<AutomationItem>().ToList() });
    }

    /// <summary>Null when the file has no thumbnail. The blob id changes when the thumbnail does, so the URL can be cached.</summary>
    internal static string? ThumbnailPath(Guid id, Guid? blobId) => blobId is { } b ? $"/api/v1/files/{id}/thumbnail?v={b.ToString("N")[^12..]}" : null;

    internal static string ContentPath(Guid id) => $"/api/v1/files/{id}/content";

    /// <summary>A search with filters that can't run, such as an unknown field key; never run in part.</summary>
    internal static IResult InvalidSearch(ParsedSearch search)
    {
        var problems = search.AllProblems.ToList();
        return ApiProblems.Result(StatusCodes.Status400BadRequest, "search_invalid", string.Join(" ", problems.Select(p => p.Message)),
            new { problems = problems.Select(p => new { p.Code, p.Message, p.Args }) });
    }

    internal static IResult Conflict() =>
        ApiProblems.Result(StatusCodes.Status409Conflict, "revision_conflict", "The file changed since you loaded it. Reload it and try again.");

    internal static Guid OwnerId(ClaimsPrincipal user) => Guid.Parse(user.FindFirstValue(ClaimTypes.NameIdentifier)!);
}
