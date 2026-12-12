using System.Security.Claims;
using System.Text;
using Microsoft.EntityFrameworkCore;
using Microsoft.Net.Http.Headers;
using Avenvail.Api.ApiDocs;
using Avenvail.Api.Common;
using Avenvail.Api.Data;
using Avenvail.Api.Files;
using Avenvail.Api.Security;
using Avenvail.Api.Storage;

namespace Avenvail.Api.Transcription;

public static class TranscriptEndpoints
{
    public static void MapTranscriptEndpoints(this IEndpointRouteBuilder app)
    {
        var group = app.MapGroup("/api/v1/files/{fileId:guid}");
        group.MapGet("/transcript", GetAsync).RequireAuthorization(AuthPolicies.FilesRead).WithName("GetTranscript").WithSummary("Get a file's transcript").Produces<TranscriptItem>();
        group.MapDelete("/transcript", DeleteAsync).RequireAuthorization(AuthPolicies.FilesWrite).DisableAntiforgery().WithName("DeleteTranscript").WithSummary("Discard a file's transcript").Produces(StatusCodes.Status204NoContent);
        group.MapGet("/transcript.txt", (Guid fileId, HttpContext ctx, AvenvailDbContext db, TranscriptStore store, CancellationToken ct) => DownloadAsync(fileId, "txt", ctx, db, store, ct))
            .RequireAuthorization(AuthPolicies.FilesRead).WithName("GetTranscriptText").WithSummary("Download a file's transcript as text").ProducesFile("text/plain");
        group.MapGet("/transcript.srt", (Guid fileId, HttpContext ctx, AvenvailDbContext db, TranscriptStore store, CancellationToken ct) => DownloadAsync(fileId, "srt", ctx, db, store, ct))
            .RequireAuthorization(AuthPolicies.FilesRead).WithName("GetTranscriptSrt").WithSummary("Download a file's transcript as SRT subtitles").ProducesFile("application/x-subrip");
        group.MapGet("/transcript.vtt", (Guid fileId, HttpContext ctx, AvenvailDbContext db, TranscriptStore store, CancellationToken ct) => DownloadAsync(fileId, "vtt", ctx, db, store, ct))
            .RequireAuthorization(AuthPolicies.FilesRead).WithName("GetTranscriptVtt").WithSummary("Get a file's transcript as WebVTT captions").ProducesFile("text/vtt");
    }

    /// <param name="State"><c>current</c>, or <c>outdated</c> when the file's content changed after the transcript was edited.</param>
    public sealed record TranscriptItem(
        int Revision,
        string State,
        bool Edited,
        string? Engine,
        string? Model,
        string? Language,
        string? OutputLanguage,
        double? Duration,
        bool HasTimings,
        bool Translate,
        DateTime CreatedAt,
        DateTime UpdatedAt,
        TranscriptDocument Document);

    private static async Task<IResult> GetAsync(Guid fileId, ClaimsPrincipal user, AvenvailDbContext db, TranscriptStore store, CancellationToken ct)
    {
        if (await FindAsync(db, fileId, FileEndpoints.OwnerId(user), ct) is not { } transcript)
        {
            return ApiProblems.NotFound();
        }
        var document = await store.ReadAsync(db, transcript, ct);
        return Results.Ok(new TranscriptItem(transcript.Revision, transcript.State == TranscriptState.Outdated ? "outdated" : "current", transcript.Edited,
            transcript.Engine, transcript.Model, transcript.Language, transcript.OutputLanguage, transcript.Duration, transcript.HasTimings, transcript.Translate,
            transcript.CreatedAt, transcript.UpdatedAt, document));
    }

    private static async Task<IResult> DeleteAsync(Guid fileId, ClaimsPrincipal user, AvenvailDbContext db, TranscriptStore store, CancellationToken ct)
    {
        var ownerId = FileEndpoints.OwnerId(user);
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        var transcript = await db.Set<Transcript>()
            .SingleOrDefaultAsync(t => t.FileId == fileId && db.Files.Any(f => f.Id == fileId && f.OwnerId == ownerId && f.State == FileState.Active), ct);
        if (transcript is null)
        {
            return ApiProblems.NotFound();
        }
        var purge = await TranscriptStore.DeleteAsync(db, transcript, ct);
        await db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);
        await store.PurgeAsync(purge);
        return Results.NoContent();
    }

    /// <summary>Subtitles need timings, and captions only come from a current transcript.</summary>
    private static async Task<IResult> DownloadAsync(Guid fileId, string format, HttpContext ctx, AvenvailDbContext db, TranscriptStore store, CancellationToken ct)
    {
        if (await FindAsync(db, fileId, FileEndpoints.OwnerId(ctx.User), ct) is not { } transcript)
        {
            return ApiProblems.NotFound();
        }
        if (format != "txt" && !transcript.HasTimings)
        {
            return ApiProblems.Result(StatusCodes.Status404NotFound, "transcript_no_timings", "This transcript has no timings, so it can't be made into subtitles.");
        }
        if (format == "vtt" && transcript.State != TranscriptState.Current)
        {
            return ApiProblems.Result(StatusCodes.Status404NotFound, "transcript_outdated", "The file changed after this transcript was edited, so it isn't used for captions.");
        }
        var document = await store.ReadAsync(db, transcript, ct);
        var (text, contentType) = format switch
        {
            "srt" => (Subtitles.Srt(document), "application/x-subrip; charset=utf-8"),
            "vtt" => (Subtitles.WebVtt(document), "text/vtt; charset=utf-8"),
            _ => (document.Text, "text/plain; charset=utf-8"),
        };
        var name = await db.Files.AsNoTracking().Where(f => f.Id == fileId).Select(f => f.DisplayName).SingleAsync(ct);
        var headers = ctx.Response.Headers;
        headers.ContentSecurityPolicy = BlobServing.RawContentSecurityPolicy;
        headers.XContentTypeOptions = "nosniff";
        headers.CacheControl = "private, no-store";
        if (ctx.Request.Query.ContainsKey("download"))
        {
            var disposition = new ContentDispositionHeaderValue("attachment");
            disposition.SetHttpFileName($"{Path.GetFileNameWithoutExtension(name)}.{format}");
            headers.ContentDisposition = disposition.ToString();
        }
        return Results.Text(text, contentType, Encoding.UTF8);
    }

    private static Task<Transcript?> FindAsync(AvenvailDbContext db, Guid fileId, Guid ownerId, CancellationToken ct) =>
        db.Set<Transcript>().AsNoTracking()
            .SingleOrDefaultAsync(t => t.FileId == fileId && db.Files.Any(f => f.Id == fileId && f.OwnerId == ownerId && f.State == FileState.Active), ct);
}
