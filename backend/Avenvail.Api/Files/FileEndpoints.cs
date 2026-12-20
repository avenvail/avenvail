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
using Avenvail.Api.Library;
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
    /// <param name="HasTranscript">Whether the file has a transcript, current or not.</param>
    /// <param name="MatchedIn">For a search, the kinds of every source one of its words matched in (name, tag, field, attachment), including those beyond the snippets in <paramref name="Matches"/>. Filter values don't count: null outside a search, and for a search of filters only.</param>
    public sealed record FileListItem(
        Guid Id, string Name, string MimeType, long Size, DateTime CreatedAt, int Revision, Guid? FolderId, IReadOnlyList<TagEndpoints.TagRef> Tags,
        string ContentUrl, string? ShareUrl, string? ThumbnailUrl, int? Width, int? Height, DateTime? TakenAt, IReadOnlyList<SearchMatch>? Matches = null, FileAutomationStatus? Automation = null,
        string? TextUrl = null, long? DurationMs = null, [property: ApiValues(typeof(SearchSources))] IReadOnlyList<string>? MatchedIn = null, bool HasTranscript = false);

    /// <param name="Name">The processor's name, as on the Processing settings page.</param>
    /// <param name="SkipReason">Why a skipped processor didn't run: it was off, the file was over the administrator's limit, its output was deleted, or it waits for a connection, a model, a confirmation or the recording's length; these can still be run on this file by hand. <c>over_processor_limit</c> means the file is larger than the processor can ever take.</param>
    /// <param name="ErrorKind">For a failure: <c>permanent</c> when the file can't be processed as it is, <c>transient</c> when something else failed and retries ran out.</param>
    public sealed record ProcessingItem(
        string Processor,
        string Name,
        [property: ApiValues("queued", "succeeded", "failed", "skipped")] string State,
        string? Error,
        DateTime UpdatedAt,
        [property: ApiValues(ProcessorSkipReasons.Disabled, ProcessorSkipReasons.TooLarge, ProcessorSkipReasons.Removed, ProcessorSkipReasons.NeedsConnection, ProcessorSkipReasons.OverProcessorLimit,
            ProcessorSkipReasons.NeedsModel, ProcessorSkipReasons.NeedsConfirmation, ProcessorSkipReasons.TooLong, ProcessorSkipReasons.UnknownDuration)] string? SkipReason = null,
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

    /// <param name="Total">How many files match the filters; only on the first page. With <c>only</c>, how many are on that side of the split.</param>
    public sealed record FileListPage(IReadOnlyList<FileListItem> Items, string? NextCursor, int? Total = null);

    /// <summary>
    /// Owner-scoped listing with filename search, type and tag filters and keyset pagination. <c>folder</c> is a
    /// folder ID or <c>root</c>; without it the whole library is listed. <c>recursive</c> widens a folder ID to its
    /// descendants. <c>tag</c> keeps files with every given tag, or any of them when <c>match</c> is <c>any</c>.
    /// <c>id</c> limits the result to the given files, so a client can check whether they still match.
    /// <c>q</c> matches names containing it, and files where each of its words starts a word somewhere on the file:
    /// its name, a tag, a searchable field or a text attachment. A quoted phrase must appear within one of those, and
    /// a word or phrase after <c>-</c> leaves out files that have it anywhere. <c>field.{id}</c>
    /// keeps files whose field has that value; an empty value keeps files where the field has any value.
    /// <c>only=contents</c> keeps files found only by their text: every word of <c>q</c> matched attachment text and none
    /// matched the name, a tag or a field. <c>only=other</c> keeps the rest, so the two split one search without overlap.
    /// </summary>
    private static async Task<IResult> ListAsync(
        string? q, string? sort, [FromQuery] string[]? type, string? folder, bool? recursive, [FromQuery] Guid[]? tag, string? match, [FromQuery] Guid[]? id, string? cursor, int? limit, string? only,
        HttpRequest request, ClaimsPrincipal user, LibraryFiles files, CancellationToken ct)
    {
        var fields = request.Query
            .Where(p => p.Key.StartsWith(FieldFilters.Prefix, StringComparison.Ordinal))
            .Select(p => KeyValuePair.Create(p.Key, p.Value.ToString()))
            .ToList();
        var result = await files.ListAsync(LibraryActor.From(user), new FileListQuery(q, sort, type, folder, recursive, tag, match, id, cursor, limit, fields, only), ct);
        return result.ToHttp(Results.Ok);
    }


    public sealed record SearchQueryResult(IReadOnlyList<SearchPart> Parts, IReadOnlyList<SearchProblem> Problems);

    /// <summary>How <c>q</c> is read: its words, phrases and filters with their labels, and what's wrong with any of them.</summary>
    private static async Task<IResult> ParseSearchAsync(string? q, ClaimsPrincipal user, AvenvailDbContext db, CancellationToken ct)
    {
        var search = await SearchFilters.ParseAsync(db, q, OwnerId(user), ct);
        return Results.Ok(new SearchQueryResult(search.Parts, search.Problems));
    }

    private static async Task<IResult> GetAsync(Guid id, ClaimsPrincipal user, LibraryFiles files, CancellationToken ct) =>
        (await files.GetAsync(LibraryActor.From(user), id, ct)).ToHttp(Results.Ok);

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
            if (only.Info.ConnectionChoice && !AuthPolicies.IsAdmin(user))
            {
                return ApiProblems.Result(StatusCodes.Status403Forbidden, "processor_admin_only", "Only an administrator can run this processor on a file. Use Transcribe instead.");
            }
            await processing.QueueAsync(file, [only], ProcessingMode.Manual, ct);
        }
        await db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);
        return Results.Ok(await DetailAsync(db, file, shares, options.Value, ct, processors));
    }

    /// <summary>Renames a file. Share URLs and the object key do not change.</summary>
    private static async Task<IResult> UpdateAsync(Guid id, UpdateFileRequest body, ClaimsPrincipal user, LibraryFiles files, CancellationToken ct) =>
        (await files.RenameAsync(LibraryActor.From(user), id, body.Name, body.Revision, ct)).ToHttp(Results.Ok);

    /// <summary>Moves the file into a folder, or to the root when folderId is null. Share URLs and the object key do not change.</summary>
    private static async Task<IResult> MoveAsync(Guid id, FolderEndpoints.MoveRequest body, ClaimsPrincipal user, LibraryFiles files, CancellationToken ct) =>
        (await files.MoveAsync(LibraryActor.From(user), id, body.FolderId, body.Revision, ct)).ToHttp(Results.Ok);

    /// <summary>Moves the file to Trash, or deletes it for good when trash retention is zero.</summary>
    private static async Task<IResult> DeleteAsync(Guid id, ClaimsPrincipal user, LibraryFiles files, CancellationToken ct) =>
        (await files.TrashAsync(LibraryActor.From(user), id, ct)).ToHttp(_ => Results.NoContent());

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

    private static readonly string[] VisibleSkips =
    [
        ProcessorSkipReasons.Disabled, ProcessorSkipReasons.TooLarge, ProcessorSkipReasons.Removed, ProcessorSkipReasons.NeedsConnection, ProcessorSkipReasons.OverProcessorLimit,
        ProcessorSkipReasons.NeedsModel, ProcessorSkipReasons.NeedsConfirmation, ProcessorSkipReasons.TooLong, ProcessorSkipReasons.UnknownDuration,
    ];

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

    /// <summary>What workflows and file processing are doing with the given files. Files with nothing to show are left out.</summary>
    private static async Task<IResult> AutomationAsync([FromQuery] Guid[]? id, ClaimsPrincipal user, AvenvailDbContext db, [FromServices] IEnumerable<IFileProcessor> processors, CancellationToken ct)
    {
        var ids = (id ?? []).Distinct().Take(200).ToList();
        var statuses = await FileAutomation.StatusesAsync(db, OwnerId(user), ids, processors, ct);
        return Results.Ok(new { items = statuses.Select(s => new AutomationItem(s.Key, s.Value)).ToList() });
    }

    /// <summary>Null when the file has no thumbnail. The blob id changes when the thumbnail does, so the URL can be cached.</summary>
    internal static string? ThumbnailPath(Guid id, Guid? blobId) => blobId is { } b ? $"/api/v1/files/{id}/thumbnail?v={b.ToString("N")[^12..]}" : null;

    internal static string ContentPath(Guid id) => $"/api/v1/files/{id}/content";

    internal static IResult Conflict() => LibraryProblems.FileConflict.ToResult();

    internal static Guid OwnerId(ClaimsPrincipal user) => Guid.Parse(user.FindFirstValue(ClaimTypes.NameIdentifier)!);
}
