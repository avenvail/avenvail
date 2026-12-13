using System.Security.Claims;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Net.Http.Headers;
using Avenvail.Api.ApiDocs;
using Avenvail.Api.Common;
using Avenvail.Api.Data;
using Avenvail.Api.Files;
using Avenvail.Api.Security;
using Avenvail.Api.Storage;
using Avenvail.Plugins.Workflows;

namespace Avenvail.Api.FileData;

public static class AttachmentEndpoints
{
    public static void MapAttachmentEndpoints(this IEndpointRouteBuilder app)
    {
        var group = app.MapGroup("/api/v1/files/{fileId:guid}/attachments");
        group.MapGet("/", ListAsync).RequireAuthorization(AuthPolicies.FilesRead).WithName("ListAttachments").WithSummary("List a file's attachments").Produces<IReadOnlyList<AttachmentItem>>();
        group.MapPost("/", CreateAsync).RequireAuthorization(AuthPolicies.FilesWrite).DisableAntiforgery().WithName("CreateAttachment").WithSummary("Add a text attachment").Produces<AttachmentItem>().Produces<AttachmentItem>(StatusCodes.Status201Created);
        group.MapGet("/{id:guid}/content", ContentAsync).RequireAuthorization(AuthPolicies.FilesRead).WithName("GetAttachmentContent").WithSummary("Download an attachment").ProducesFile();
        group.MapDelete("/{id:guid}", DeleteAsync).RequireAuthorization(AuthPolicies.FilesWrite).DisableAntiforgery().WithName("DeleteAttachment").WithSummary("Delete an attachment").Produces(StatusCodes.Status204NoContent);
    }

    /// <summary>The attachment that holds the text read from a document, shown as its preview.</summary>
    public static readonly string DocumentTextName = Attachments.Normalize(Avenvail.Plugins.Documents.DocumentTextProcessor.AttachmentName);

    internal static string ContentPath(Guid fileId, Guid id) => $"/api/v1/files/{fileId}/attachments/{id}/content";

    public sealed record AttachmentItem(Guid Id, string Name, [property: ApiValues(typeof(AttachmentKind))] string Kind, long Size, string ContentUrl, DateTime CreatedAt, FieldEndpoints.ProvenanceItem Provenance);

    /// <param name="OnConflict"><c>replace</c> (default), <c>keep-existing</c>, <c>rename</c> or <c>fail</c>.</param>
    public sealed record CreateAttachmentRequest(string? Name, string? Kind, string? Text, string? OnConflict);

    private static async Task<IResult> ListAsync(Guid fileId, ClaimsPrincipal user, AvenvailDbContext db, CancellationToken ct)
    {
        var ownerId = FileEndpoints.OwnerId(user);
        if (!await ActiveFileAsync(db, fileId, ownerId, ct))
        {
            return ApiProblems.NotFound();
        }
        return Results.Ok(await ForFileAsync(db, fileId, ct));
    }

    private static async Task<IResult> CreateAsync(Guid fileId, CreateAttachmentRequest body, ClaimsPrincipal user, AvenvailDbContext db, Attachments attachments, CancellationToken ct)
    {
        var ownerId = FileEndpoints.OwnerId(user);
        if (Attachments.CleanName(body.Name) is not { } name)
        {
            return ApiProblems.Result(StatusCodes.Status400BadRequest, "attachment_name_invalid",
                $"Attachment names must be 1 to {Attachments.MaxNameLength} characters.", new { maxLength = Attachments.MaxNameLength });
        }
        if (Attachments.ParseKind(body.Kind ?? "text") is not { } kind)
        {
            return ApiProblems.Result(StatusCodes.Status400BadRequest, "attachment_kind_invalid", "Kind must be text, markdown or json.");
        }
        AttachmentConflict? onConflict = body.OnConflict switch
        {
            null or "replace" => AttachmentConflict.Replace,
            "keep-existing" => AttachmentConflict.KeepExisting,
            "rename" => AttachmentConflict.Rename,
            "fail" => AttachmentConflict.Fail,
            _ => null,
        };
        if (onConflict is null)
        {
            return ApiProblems.Result(StatusCodes.Status400BadRequest, "attachment_conflict_invalid", "onConflict must be replace, keep-existing, rename or fail.");
        }
        if (!await ActiveFileAsync(db, fileId, ownerId, ct))
        {
            return ApiProblems.NotFound();
        }
        var text = body.Text ?? "";
        byte[] bytes;
        try
        {
            bytes = Attachments.Encode(kind, text);
        }
        catch (AttachmentException e)
        {
            return ApiProblems.Result(StatusCodes.Status400BadRequest, e.Code, e.Message, e.Args);
        }
        var blob = await attachments.WriteBlobAsync(bytes, ct);
        var (source, provenance) = FieldEndpoints.SourceOf(user);
        AttachmentCommit commit;
        try
        {
            await using var tx = await db.Database.BeginTransactionAsync(ct);
            if (!await ActiveFileAsync(db, fileId, ownerId, ct))
            {
                await attachments.ReleaseAsync(blob);
                return ApiProblems.NotFound();
            }
            commit = await Attachments.CommitAsync(db, fileId, ownerId, name, Attachments.Kind(kind), text, blob, onConflict.Value, source, provenance, ct);
            if (commit.Created)
            {
                db.OutboxEvents.Add(new OutboxEvent
                {
                    Type = Avenvail.Plugins.AvenvailEvents.FileAttachmentAdded,
                    Payload = JsonSerializer.Serialize(new { fileId, ownerId, attachmentId = commit.Attachment.Id, name = commit.Attachment.Name }),
                });
                await db.SaveChangesAsync(ct);
            }
            await tx.CommitAsync(ct);
        }
        catch (AttachmentException e)
        {
            db.ChangeTracker.Clear();
            await attachments.ReleaseAsync(blob);
            return ApiProblems.Result(e.Code is "attachment_exists" or "attachment_protected" ? StatusCodes.Status409Conflict : StatusCodes.Status400BadRequest, e.Code, e.Message, e.Args);
        }
        catch
        {
            db.ChangeTracker.Clear();
            await attachments.ReleaseAsync(blob);
            throw;
        }
        if (!commit.Created)
        {
            await attachments.ReleaseAsync(blob);
        }
        await attachments.PurgeAsync(commit.Replaced);
        var item = (await ForFileAsync(db, fileId, ct)).First(a => a.Id == commit.Attachment.Id);
        return commit.Created ? Results.Created(item.ContentUrl, item) : Results.Ok(item);
    }

    /// <summary>Shown inline as text (never rendered), or downloaded with <c>?download=1</c>.</summary>
    private static async Task<IResult> ContentAsync(Guid fileId, Guid id, HttpContext ctx, AvenvailDbContext db, IStorageProvider storage, CancellationToken ct)
    {
        var ownerId = FileEndpoints.OwnerId(ctx.User);
        var attachment = await db.Set<Attachment>().AsNoTracking().Include(a => a.Blob)
            .SingleOrDefaultAsync(a => a.Id == id && a.FileId == fileId && a.OwnerId == ownerId && db.Files.Any(f => f.Id == fileId && f.State == FileState.Active), ct);
        if (attachment is null)
        {
            return ApiProblems.NotFound();
        }
        var range = BlobServing.RequestedRange(ctx.Request, attachment.Blob.Size);
        Stream stream;
        try
        {
            stream = await storage.OpenReadAsync(attachment.Blob.ObjectKey, range, ct);
        }
        catch (StorageObjectNotFoundException)
        {
            return ApiProblems.NotFound();
        }
        var headers = ctx.Response.Headers;
        headers.ContentSecurityPolicy = BlobServing.RawContentSecurityPolicy;
        headers.XContentTypeOptions = "nosniff";
        headers["Cross-Origin-Resource-Policy"] = "same-origin";
        headers["Referrer-Policy"] = "no-referrer";
        headers.CacheControl = "private, no-store";
        headers.AcceptRanges = "bytes";
        var download = ctx.Request.Query.ContainsKey("download");
        var disposition = new ContentDispositionHeaderValue(download ? "attachment" : "inline");
        disposition.SetHttpFileName(attachment.Name.EndsWith(Attachments.Extension(attachment.Kind), StringComparison.OrdinalIgnoreCase)
            ? attachment.Name
            : attachment.Name + Attachments.Extension(attachment.Kind));
        headers.ContentDisposition = disposition.ToString();
        var contentType = download ? Attachments.ContentType(attachment.Kind) : "text/plain; charset=utf-8";
        if (range is not { } r)
        {
            return Results.Stream(stream, contentType);
        }
        await using (stream)
        {
            ctx.Response.StatusCode = StatusCodes.Status206PartialContent;
            ctx.Response.ContentType = contentType;
            headers.ContentRange = $"bytes {r.Offset}-{r.Offset + r.Length - 1}/{attachment.Blob.Size}";
            ctx.Response.ContentLength = r.Length;
            await stream.CopyToAsync(ctx.Response.Body, ct);
        }
        return Results.Empty;
    }

    private static async Task<IResult> DeleteAsync(Guid fileId, Guid id, ClaimsPrincipal user, AvenvailDbContext db, Attachments attachments, CancellationToken ct)
    {
        var ownerId = FileEndpoints.OwnerId(user);
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        var attachment = await db.Set<Attachment>()
            .SingleOrDefaultAsync(a => a.Id == id && a.FileId == fileId && a.OwnerId == ownerId && db.Files.Any(f => f.Id == fileId && f.State == FileState.Active), ct);
        if (attachment is null)
        {
            return ApiProblems.NotFound();
        }
        if (attachment.Source == ProvenanceSources.Transcript)
        {
            return ApiProblems.Result(StatusCodes.Status409Conflict, "attachment_protected", $"'{attachment.Name}' is the file's transcript. Change or discard it on the Transcript tab.");
        }
        var blobId = await Attachments.RemoveAsync(db, attachment, ct);
        db.OutboxEvents.Add(new OutboxEvent
        {
            Type = Avenvail.Plugins.AvenvailEvents.FileAttachmentRemoved,
            Payload = JsonSerializer.Serialize(new { fileId, ownerId, attachmentId = id }),
        });
        await db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);
        await attachments.PurgeAsync([blobId]);
        return Results.NoContent();
    }

    public static async Task<IReadOnlyList<AttachmentItem>> ForFileAsync(AvenvailDbContext db, Guid fileId, CancellationToken ct)
    {
        var rows = await db.Set<Attachment>().AsNoTracking().Where(a => a.FileId == fileId).OrderBy(a => a.NormalizedName).ToListAsync(ct);
        var provenance = await FieldEndpoints.ProvenanceAsync(db, rows.Select(r => (r.Source, r.Provenance, r.CreatedAt)), ct);
        return [.. rows.Select((a, i) => new AttachmentItem(a.Id, a.Name, a.Kind, a.Size, ContentPath(fileId, a.Id), a.CreatedAt, provenance[i]))];
    }

    private static Task<bool> ActiveFileAsync(AvenvailDbContext db, Guid fileId, Guid ownerId, CancellationToken ct) =>
        db.Files.AnyAsync(f => f.Id == fileId && f.OwnerId == ownerId && f.State == FileState.Active, ct);
}
