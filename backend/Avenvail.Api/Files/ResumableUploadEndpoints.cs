using System.Collections.Concurrent;
using System.Globalization;
using System.Security.Claims;
using System.Text.Json;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Microsoft.OpenApi;
using Avenvail.Api.ApiDocs;
using Avenvail.Api.Common;
using Avenvail.Api.Configuration;
using Avenvail.Api.Data;
using Avenvail.Api.Security;
using Avenvail.Api.Storage;
using Avenvail.Api.Workflows;

namespace Avenvail.Api.Files;

/// <summary>Keeps two requests from writing to or completing the same session at once. One server per data directory, so in-process is enough.</summary>
public sealed class UploadSessionLocks
{
    private readonly ConcurrentDictionary<Guid, byte> _held = new();

    public IDisposable? TryAcquire(Guid id) => _held.TryAdd(id, 0) ? new Lease(this, id) : null;

    private sealed class Lease(UploadSessionLocks owner, Guid id) : IDisposable
    {
        private int _released;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _released, 1) == 0)
            {
                owner._held.TryRemove(id, out _);
            }
        }
    }
}

/// <summary>
/// Resumable uploads (ADR 0011, docs/uploads.md): create a session, PATCH chunks at the session's
/// offset, then complete it. A dropped chunk is discarded whole, so the client resends from the
/// offset that GET reports. Completion runs the same commit as <see cref="UploadEndpoints"/>.
/// </summary>
public static class ResumableUploadEndpoints
{
    public const string OffsetHeader = "Upload-Offset";
    private const string ResultPurpose = "Avenvail.UploadSessions.Result";

    public sealed record CreateSessionRequest(string? Name, long Size, Guid? FolderId, string? Origin = null);

    public sealed record UploadSessionResponse(
        Guid Id,
        string Name,
        long Size,
        long Offset,
        long ChunkSize,
        [property: ApiValues(typeof(UploadSessionState))] string State,
        Guid? FolderId,
        DateTime CreatedAt,
        DateTime ExpiresAt,
        UploadResponse? File);

    public sealed record UploadSessionList(IReadOnlyList<UploadSessionResponse> Items);

    public static void MapResumableUploadEndpoints(this IEndpointRouteBuilder app)
    {
        var sessions = app.MapGroup("/api/v1/upload-sessions").RequireAuthorization(AuthPolicies.Upload).DisableAntiforgery();
        sessions.MapPost("", CreateAsync).WithName("CreateUploadSession").WithSummary("Start a resumable upload").Produces<UploadSessionResponse>(StatusCodes.Status201Created);
        sessions.MapGet("", ListAsync).WithName("ListUploadSessions").WithSummary("List open upload sessions").Produces<UploadSessionList>();
        sessions.MapGet("/{id:guid}", GetAsync).WithName("GetUploadSession").WithSummary("Get an upload session").Produces<UploadSessionResponse>();
        sessions.MapPatch("/{id:guid}", WriteAsync).WithName("UploadChunk").WithSummary("Upload a chunk").WithRequestBody<Stream>("application/offset+octet-stream").WithParameter(ParameterLocation.Header, OffsetHeader, "Byte offset of this chunk; must match the session's current offset.", required: true).Produces<UploadSessionResponse>();
        sessions.MapPost("/{id:guid}/complete", CompleteAsync).WithName("CompleteUploadSession").WithSummary("Finish a resumable upload").Produces<UploadResponse>(StatusCodes.Status201Created).Produces<UploadResponse>();
        sessions.MapDelete("/{id:guid}", CancelAsync).WithName("CancelUploadSession").WithSummary("Cancel a resumable upload").Produces(StatusCodes.Status204NoContent);
    }

    private static async Task<IResult> CreateAsync(
        CreateSessionRequest body, ClaimsPrincipal user, AvenvailDbContext db, IUploadStaging staging, IOptions<AvenvailOptions> options, CancellationToken ct)
    {
        var o = options.Value;
        if (body.Size < 0)
        {
            return ApiProblems.Result(StatusCodes.Status400BadRequest, "validation_failed", "Size must be zero or more.");
        }
        if (body.Size > o.MaxUploadBytes)
        {
            return UploadEndpoints.TooLarge(o);
        }
        if (staging.GetAvailableBytes() is { } available && available - body.Size < o.MinFreeDiskBytes)
        {
            return ApiProblems.Result(StatusCodes.Status507InsufficientStorage, "storage_full", new InsufficientStorageException().Message);
        }
        if (!FileOrigins.TryParse(body.Origin, out var origin))
        {
            return UploadEndpoints.InvalidOrigin();
        }
        var ownerId = OwnerId(user);
        if (body.FolderId is { } folderId && await FolderEndpoints.ActiveAsync(db, folderId, ownerId, ct) is null)
        {
            return FolderEndpoints.FolderNotFound();
        }

        var now = DateTime.UtcNow;
        var session = new UploadSession
        {
            OwnerId = ownerId,
            FileName = UploadService.SanitizeFileName(body.Name),
            Size = body.Size,
            FolderId = body.FolderId,
            Origin = origin,
            Unlisted = UploadEndpoints.VisibilityFor(user) == UploadVisibility.Unlisted,
            LinkExpiryDays = UploadEndpoints.LinkExpiryDays(user),
            TokenId = UploadEndpoints.TokenId(user),
            CreatedAt = now,
            UpdatedAt = now,
            ExpiresAt = now + o.ResumableUploads.SessionLifetime,
        };
        await staging.CreateAsync(session.Id, ct);
        db.UploadSessions.Add(session);
        try
        {
            await db.SaveChangesAsync(ct);
        }
        catch
        {
            staging.Delete(session.Id);
            throw;
        }
        return Results.Created($"/api/v1/upload-sessions/{session.Id}", ToResponse(session, o, null));
    }

    private static async Task<IResult> ListAsync(ClaimsPrincipal user, AvenvailDbContext db, IOptions<AvenvailOptions> options, CancellationToken ct)
    {
        var ownerId = OwnerId(user);
        var now = DateTime.UtcNow;
        var open = await db.UploadSessions
            .Where(s => s.OwnerId == ownerId && s.State == UploadSessionState.Open && s.ExpiresAt > now)
            .OrderByDescending(s => s.CreatedAt)
            .ToListAsync(ct);
        return Results.Ok(new UploadSessionList([.. open.Select(s => ToResponse(s, options.Value, null))]));
    }

    private static async Task<IResult> GetAsync(
        Guid id, ClaimsPrincipal user, AvenvailDbContext db, IDataProtectionProvider protection, IOptions<AvenvailOptions> options, CancellationToken ct)
    {
        var session = await FindAsync(db, id, OwnerId(user), ct);
        return session is null ? ApiProblems.NotFound() : Results.Ok(ToResponse(session, options.Value, ReadResult(session, protection)));
    }

    private static async Task<IResult> WriteAsync(
        Guid id, HttpContext ctx, AvenvailDbContext db, IUploadStaging staging, UploadSessionLocks locks, IOptions<AvenvailOptions> options, CancellationToken ct)
    {
        var o = options.Value;
        var chunkLimit = o.ResumableUploads.ChunkBytes;
        if (!long.TryParse(ctx.Request.Headers[OffsetHeader], NumberStyles.None, CultureInfo.InvariantCulture, out var offset))
        {
            return ApiProblems.Result(StatusCodes.Status400BadRequest, "upload_offset_required", $"An {OffsetHeader} header with the chunk's starting byte is required.");
        }
        if (ctx.Request.ContentLength > chunkLimit)
        {
            return ChunkTooLarge(chunkLimit);
        }
        if (ctx.Features.Get<IHttpMaxRequestBodySizeFeature>() is { IsReadOnly: false } bodyLimit)
        {
            bodyLimit.MaxRequestBodySize = chunkLimit;
        }

        using var lease = locks.TryAcquire(id);
        if (lease is null)
        {
            return Busy();
        }
        var session = await FindAsync(db, id, OwnerId(ctx.User), ct);
        if (session is null)
        {
            return ApiProblems.NotFound();
        }
        if (session.State != UploadSessionState.Open)
        {
            return ApiProblems.Result(StatusCodes.Status409Conflict, "upload_session_completed", "This upload is already complete.");
        }
        if (offset != session.Offset)
        {
            ctx.Response.Headers[OffsetHeader] = session.Offset.ToString(CultureInfo.InvariantCulture);
            return ApiProblems.Result(StatusCodes.Status409Conflict, "upload_offset_mismatch",
                $"The next chunk must start at byte {session.Offset}.", new { offset = session.Offset });
        }
        var remaining = session.Size - offset;
        if (ctx.Request.ContentLength > remaining)
        {
            return ChunkPastEnd(remaining);
        }

        long written;
        try
        {
            written = await staging.WriteAsync(id, offset, ctx.Request.Body, Math.Min(chunkLimit, remaining), ct);
        }
        catch (UploadTooLargeException)
        {
            return remaining < chunkLimit ? ChunkPastEnd(remaining) : ChunkTooLarge(chunkLimit);
        }
        catch (BadHttpRequestException e) when (e.StatusCode == StatusCodes.Status413PayloadTooLarge)
        {
            return ChunkTooLarge(chunkLimit);
        }
        catch (StagedUploadMissingException)
        {
            await DiscardAsync(db, staging, id);
            return Lost();
        }
        catch (Exception e) when (e is IOException or OperationCanceledException or BadHttpRequestException && ctx.RequestAborted.IsCancellationRequested)
        {
            return Results.Empty;
        }

        var now = DateTime.UtcNow;
        session.Offset += written;
        session.UpdatedAt = now;
        session.ExpiresAt = now + o.ResumableUploads.SessionLifetime;
        await db.SaveChangesAsync(CancellationToken.None);
        ctx.Response.Headers[OffsetHeader] = session.Offset.ToString(CultureInfo.InvariantCulture);
        return Results.Ok(ToResponse(session, o, null));
    }

    /// <summary>
    /// Commits the staged bytes as a file. Runs to the end even if the client goes away (a proxy may time out
    /// on a large file), and the result stays readable from GET and from repeating this call.
    /// </summary>
    private static async Task<IResult> CompleteAsync(
        Guid id,
        ClaimsPrincipal user,
        AvenvailDbContext db,
        IUploadStaging staging,
        UploadSessionLocks locks,
        IntakeService intake,
        IDataProtectionProvider protection,
        IOptions<AvenvailOptions> options,
        IHostApplicationLifetime lifetime)
    {
        var o = options.Value;
        var ct = lifetime.ApplicationStopping;
        using var lease = locks.TryAcquire(id);
        if (lease is null)
        {
            return Busy();
        }
        var session = await FindAsync(db, id, OwnerId(user), ct);
        if (session is null)
        {
            return ApiProblems.NotFound();
        }
        if (session.State == UploadSessionState.Completed)
        {
            return Results.Ok(ReadResult(session, protection));
        }
        if (session.Offset != session.Size)
        {
            return ApiProblems.Result(StatusCodes.Status409Conflict, "upload_incomplete",
                $"Only {session.Offset} of {session.Size} bytes have been received.", new { offset = session.Offset, size = session.Size });
        }

        UploadResponse? response = null;
        try
        {
            await using var content = staging.OpenRead(id, session.Size);
            var result = await intake.UploadAsync(new UploadRequest(
                session.OwnerId,
                session.FileName,
                content,
                session.Unlisted ? UploadVisibility.Unlisted : UploadVisibility.Private,
                session.LinkExpiryDays is { } days ? TimeSpan.FromDays(days) : null,
                session.FolderId,
                Origin: session.Origin,
                OnCommit: committed =>
                {
                    var now = DateTime.UtcNow;
                    response = UploadResponse.From(committed, o, committed.File.State == FileState.Pending ? ReservationStates.Pending : ReservationStates.Active);
                    session.State = UploadSessionState.Completed;
                    session.FileId = committed.File.Id;
                    session.ProtectedResult = protection.CreateProtector(ResultPurpose).Protect(JsonSerializer.Serialize(response, JsonSerializerOptions.Web));
                    session.UpdatedAt = now;
                    session.ExpiresAt = now + o.ResumableUploads.SessionLifetime;
                }), session.TokenId, ct);
            response = await UploadResponse.From(result.Upload, o, result.State).WithCopiesAsync(db, result.Upload, ct);
        }
        catch (StagedUploadMissingException)
        {
            db.ChangeTracker.Clear();
            await DiscardAsync(db, staging, id);
            return Lost();
        }
        catch (UploadTooLargeException)
        {
            return UploadEndpoints.TooLarge(o);
        }
        catch (InsufficientStorageException e)
        {
            return ApiProblems.Result(StatusCodes.Status507InsufficientStorage, "storage_full", e.Message);
        }
        catch (UploadAbandonedException e)
        {
            return ApiProblems.Result(StatusCodes.Status503ServiceUnavailable, "upload_abandoned", e.Message);
        }
        catch (IntakeException e)
        {
            return ApiProblems.Result(e.Status, e.Code, e.Message);
        }
        staging.Delete(id);
        return Results.Created($"/api/v1/files/{response!.Id}", response);
    }

    private static async Task<IResult> CancelAsync(Guid id, ClaimsPrincipal user, AvenvailDbContext db, IUploadStaging staging, UploadSessionLocks locks, CancellationToken ct)
    {
        using var lease = locks.TryAcquire(id);
        if (lease is null)
        {
            return Busy();
        }
        if (await FindAsync(db, id, OwnerId(user), ct) is null)
        {
            return ApiProblems.NotFound();
        }
        await DiscardAsync(db, staging, id);
        return Results.NoContent();
    }

    private static Guid OwnerId(ClaimsPrincipal user) => Guid.Parse(user.FindFirstValue(ClaimTypes.NameIdentifier)!);

    private static Task<UploadSession?> FindAsync(AvenvailDbContext db, Guid id, Guid ownerId, CancellationToken ct)
    {
        var now = DateTime.UtcNow;
        return db.UploadSessions.FirstOrDefaultAsync(s => s.Id == id && s.OwnerId == ownerId && s.ExpiresAt > now, ct);
    }

    internal static async Task DiscardAsync(AvenvailDbContext db, IUploadStaging staging, Guid id)
    {
        await db.UploadSessions.Where(s => s.Id == id).ExecuteDeleteAsync(CancellationToken.None);
        staging.Delete(id);
    }

    private static UploadResponse? ReadResult(UploadSession session, IDataProtectionProvider protection) =>
        session.ProtectedResult is { } stored
            ? JsonSerializer.Deserialize<UploadResponse>(protection.CreateProtector(ResultPurpose).Unprotect(stored), JsonSerializerOptions.Web)
            : null;

    private static UploadSessionResponse ToResponse(UploadSession s, AvenvailOptions o, UploadResponse? file) => new(
        s.Id,
        s.FileName,
        s.Size,
        s.Offset,
        o.ResumableUploads.ChunkBytes,
        s.State == UploadSessionState.Completed ? "completed" : "open",
        s.FolderId,
        s.CreatedAt,
        s.ExpiresAt,
        file);

    private static IResult Busy() =>
        ApiProblems.Result(StatusCodes.Status409Conflict, "upload_busy", "Another request is writing to or completing this upload. Wait for it, then check the upload's offset.");

    private static IResult Lost() =>
        ApiProblems.Result(StatusCodes.Status410Gone, "upload_session_lost", "The bytes received for this upload were lost. Start the upload again.");

    private static IResult ChunkTooLarge(long limit) =>
        ApiProblems.Result(StatusCodes.Status413PayloadTooLarge, "chunk_too_large",
            $"Chunks may be at most {UploadEndpoints.FormatBytes(limit)}.", new { maxBytes = limit });

    private static IResult ChunkPastEnd(long remaining) =>
        ApiProblems.Result(StatusCodes.Status400BadRequest, "chunk_past_end",
            $"The chunk runs past the size given when the upload started; {remaining} bytes remain.", new { remaining });
}
