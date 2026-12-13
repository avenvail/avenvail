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
using Avenvail.Plugins.Workflows;

namespace Avenvail.Api.Transcription;

public static class TranscriptEndpoints
{
    public static void MapTranscriptEndpoints(this IEndpointRouteBuilder app)
    {
        var group = app.MapGroup("/api/v1/files/{fileId:guid}");
        group.MapGet("/transcript", GetAsync).RequireAuthorization(AuthPolicies.FilesRead).WithName("GetTranscript").WithSummary("Get a file's transcript").Produces<TranscriptItem>();
        group.MapPatch("/transcript/segments/{segmentId:int}", EditSegmentAsync).RequireAuthorization(AuthPolicies.FilesWrite).DisableAntiforgery()
            .WithName("EditTranscriptSegment").WithSummary("Correct one segment of a file's transcript").Produces<TranscriptItem>();
        group.MapPatch("/transcript/text", EditTextAsync).RequireAuthorization(AuthPolicies.FilesWrite).DisableAntiforgery()
            .WithName("EditTranscriptText").WithSummary("Correct a transcript that has no timings").Produces<TranscriptItem>();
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

    /// <param name="Revision">The transcript revision the correction was made on; a newer one answers 409.</param>
    /// <param name="Text">The corrected text. The segment's start and end stay; its word timings and confidence are dropped.</param>
    public sealed record EditSegmentRequest(int Revision, string Text);

    /// <param name="Revision">The transcript revision the correction was made on; a newer one answers 409.</param>
    /// <param name="Text">The whole corrected text.</param>
    public sealed record EditTextRequest(int Revision, string Text);

    /// <summary>The longest text one segment can hold after a correction.</summary>
    public const int MaxSegmentLength = 2000;

    private static async Task<IResult> GetAsync(Guid fileId, ClaimsPrincipal user, AvenvailDbContext db, TranscriptStore store, CancellationToken ct)
    {
        if (await FindAsync(db, fileId, FileEndpoints.OwnerId(user), ct) is not { } transcript)
        {
            return ApiProblems.NotFound();
        }
        return Results.Ok(Item(transcript, await store.ReadAsync(db, transcript, ct)));
    }

    private static Task<IResult> EditSegmentAsync(Guid fileId, int segmentId, EditSegmentRequest body, ClaimsPrincipal user, AvenvailDbContext db, TranscriptStore store, CancellationToken ct)
    {
        if (body.Text is null)
        {
            return Task.FromResult(TextRequired());
        }
        var text = body.Text.Trim();
        if (text.Length > MaxSegmentLength)
        {
            return Task.FromResult(ApiProblems.Result(StatusCodes.Status400BadRequest, "transcript_segment_too_long", $"A segment can hold at most {MaxSegmentLength:N0} characters."));
        }
        return EditAsync(fileId, body.Revision, user, db, store, document =>
        {
            var index = document.Segments.ToList().FindIndex(s => s.Id == segmentId);
            if (index < 0)
            {
                return ApiProblems.Result(StatusCodes.Status404NotFound, "transcript_segment_missing", "The transcript has no such segment.");
            }
            var segment = document.Segments[index];
            if (segment.Text == text)
            {
                return null;
            }
            var segments = document.Segments.ToList();
            segments[index] = segment with { Text = text, Words = null, Confidence = null, Edited = true };
            return document with { Segments = segments, Text = TranscriptDocument.TextOf(segments) };
        }, ct);
    }

    private static Task<IResult> EditTextAsync(Guid fileId, EditTextRequest body, ClaimsPrincipal user, AvenvailDbContext db, TranscriptStore store, CancellationToken ct)
    {
        if (body.Text is null)
        {
            return Task.FromResult(TextRequired());
        }
        var text = body.Text.Replace("\r\n", "\n", StringComparison.Ordinal).Trim();
        return EditAsync(fileId, body.Revision, user, db, store, document =>
        {
            if (document.HasTimings)
            {
                return ApiProblems.Result(StatusCodes.Status409Conflict, "transcript_has_segments", "This transcript has timings: correct it one segment at a time.");
            }
            return document.Text == text ? null : document with { Text = text };
        }, ct);
    }

    /// <summary>
    /// Applies a person's correction: <paramref name="change"/> returns the corrected document, null when nothing changed, or a
    /// problem. The write is checked against the revision the person saw, so a concurrent edit or a finished job answers 409.
    /// </summary>
    private static async Task<IResult> EditAsync(Guid fileId, int revision, ClaimsPrincipal user, AvenvailDbContext db, TranscriptStore store, Func<TranscriptDocument, object?> change, CancellationToken ct)
    {
        var ownerId = FileEndpoints.OwnerId(user);
        if (await FindAsync(db, fileId, ownerId, ct) is not { } current)
        {
            return ApiProblems.NotFound();
        }
        if (current.Revision != revision)
        {
            return Changed();
        }
        if (current.State != TranscriptState.Current)
        {
            return ApiProblems.Result(StatusCodes.Status409Conflict, "transcript_outdated", "The file changed after this transcript was made. Retranscribe it or discard it.");
        }
        var document = await store.ReadAsync(db, current, ct);
        switch (change(document))
        {
            case IResult problem:
                return problem;
            case null:
                return Results.Ok(Item(current, document));
            case TranscriptDocument corrected:
                document = corrected;
                break;
        }
        PreparedTranscript prepared;
        try
        {
            prepared = await store.PrepareAsync(document, ct);
        }
        catch (NodeException e) when (e.Code == "transcription_result_too_large")
        {
            return ApiProblems.Result(StatusCodes.Status413PayloadTooLarge, "transcript_too_large", e.Message);
        }
        var committed = false;
        try
        {
            await using var tx = await db.Database.BeginTransactionAsync(ct);
            var file = await db.Files.SingleOrDefaultAsync(f => f.Id == fileId && f.OwnerId == ownerId && f.State == FileState.Active, ct);
            var fresh = await db.Set<Transcript>().AsNoTracking().SingleOrDefaultAsync(t => t.FileId == fileId, ct);
            if (file is null || fresh is null)
            {
                return ApiProblems.NotFound();
            }
            if (fresh.Revision != revision || fresh.State != TranscriptState.Current)
            {
                return Changed();
            }
            var (transcript, purge) = await TranscriptStore.CommitAsync(db, file, prepared, new TranscriptProvenance(null, 0, null, false), edited: true, ownerId, ct);
            await tx.CommitAsync(ct);
            committed = true;
            await store.PurgeAsync(purge);
            return Results.Ok(Item(transcript, document));
        }
        finally
        {
            if (!committed)
            {
                await store.ReleaseAsync(prepared);
            }
        }
    }

    private static IResult TextRequired() =>
        ApiProblems.Result(StatusCodes.Status400BadRequest, "transcript_text_required", "Send the corrected text.");

    private static IResult Changed() =>
        ApiProblems.Result(StatusCodes.Status409Conflict, "transcript_changed", "The transcript changed since you opened it. Reload it to see the latest version.");

    private static TranscriptItem Item(Transcript transcript, TranscriptDocument document) =>
        new(transcript.Revision, transcript.State == TranscriptState.Outdated ? "outdated" : "current", transcript.Edited,
            transcript.Engine, transcript.Model, transcript.Language, transcript.OutputLanguage, transcript.Duration, transcript.HasTimings, transcript.Translate,
            transcript.CreatedAt, transcript.UpdatedAt, document);

    private static async Task<IResult> DeleteAsync(Guid fileId, int? revision, ClaimsPrincipal user, AvenvailDbContext db, TranscriptStore store, CancellationToken ct)
    {
        var ownerId = FileEndpoints.OwnerId(user);
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        var transcript = await db.Set<Transcript>()
            .SingleOrDefaultAsync(t => t.FileId == fileId && db.Files.Any(f => f.Id == fileId && f.OwnerId == ownerId && f.State == FileState.Active), ct);
        if (transcript is null)
        {
            return ApiProblems.NotFound();
        }
        if (revision is { } expected && transcript.Revision != expected)
        {
            return Changed();
        }
        var purge = await TranscriptStore.DeleteAsync(db, transcript, ct);
        await db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);
        await store.PurgeAsync(purge);
        return Results.NoContent();
    }

    /// <summary>Subtitles need timings. Playback captions only come from a current transcript; downloads work for an outdated one too.</summary>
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
        var download = ctx.Request.Query.ContainsKey("download");
        if (format == "vtt" && !download && transcript.State != TranscriptState.Current)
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
        if (download)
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
