using System.Security.Claims;
using Microsoft.EntityFrameworkCore;
using Avenvail.Api.ApiDocs;
using Avenvail.Api.Common;
using Avenvail.Api.Data;
using Avenvail.Api.Security;

namespace Avenvail.Api.Workflows;

public static class QuarantineEndpoints
{
    public sealed record QuarantineItem(
        Guid FileId, Guid RunId, Guid WorkflowId, string WorkflowName, string Name, string MimeType, long Size,
        string? ErrorCode, string? ErrorMessage, DateTime? QuarantinedAt, DateTime? ExpiresAt, bool RunRetryable);

    public sealed record UploadState(Guid FileId, [property: ApiValues("pending", "quarantined", "discarded", "active", "deleted")] string State, Guid? RunId);

    public static void MapQuarantineEndpoints(this IEndpointRouteBuilder app)
    {
        var quarantine = app.MapGroup("/api/v1/quarantine").RequireAuthorization(AuthPolicies.Session);
        quarantine.MapGet("/", ListAsync).WithName("ListQuarantine").WithSummary("List quarantined files").Produces<IReadOnlyList<QuarantineItem>>();
        quarantine.MapGet("/{fileId:guid}/content", ContentAsync).WithName("GetQuarantinedContent").WithSummary("Download a quarantined file").ProducesFile();
        quarantine.MapPost("/{fileId:guid}/release", ReleaseAsync).DisableAntiforgery().WithName("ReleaseQuarantinedFile").WithSummary("Release a quarantined file").Produces(StatusCodes.Status204NoContent);
        quarantine.MapDelete("/{fileId:guid}", DeleteAsync).DisableAntiforgery().WithName("DeleteQuarantinedFile").WithSummary("Delete a quarantined file").Produces(StatusCodes.Status204NoContent);

        app.MapGet("/api/v1/uploads/{fileId:guid}/state", StateAsync).RequireAuthorization(AuthPolicies.Upload).WithName("GetUploadState").WithSummary("Get an upload's intake state").Produces<UploadState>();
    }

    private static Guid OwnerId(ClaimsPrincipal user) => Guid.Parse(user.FindFirstValue(ClaimTypes.NameIdentifier)!);

    private static async Task<IResult> ListAsync(ClaimsPrincipal user, AvenvailDbContext db, CancellationToken ct)
    {
        var ownerId = OwnerId(user);
        var rows = await (
            from r in db.IntakeReservations
            where r.OwnerId == ownerId && r.State == ReservationStates.Quarantined
            join run in db.WorkflowRuns on r.RunId equals run.Id
            join w in db.Workflows on run.WorkflowId equals w.Id
            join item in db.WorkingItems on r.ReceivedItemId equals item.Id
            orderby r.QuarantinedAt descending
            select new { r, run, w.Name, item }).ToListAsync(ct);
        return Results.Ok(rows.Select(x => new QuarantineItem(
            x.r.FileId, x.run.Id, x.run.WorkflowId, x.Name, x.item.Name, x.item.MimeType, x.item.Size,
            x.run.ErrorCode, x.run.ErrorMessage, x.r.QuarantinedAt, x.r.ExpiresAt,
            x.run.State == RunState.Failed && x.run.DataDeletedAt is null)));
    }

    /// <summary>Always an attachment: quarantined content failed processing and is never rendered inline.</summary>
    private static async Task<IResult> ContentAsync(Guid fileId, ClaimsPrincipal user, AvenvailDbContext db, WorkingStorage working, CancellationToken ct)
    {
        var ownerId = OwnerId(user);
        var item = await (
            from r in db.IntakeReservations
            where r.FileId == fileId && r.OwnerId == ownerId && r.State == ReservationStates.Quarantined
            join i in db.WorkingItems on r.ReceivedItemId equals i.Id
            select i).SingleOrDefaultAsync(ct);
        if (item is null)
        {
            return ApiProblems.NotFound();
        }
        Stream stream;
        try
        {
            stream = working.OpenRead(item.Path);
        }
        catch (FileNotFoundException)
        {
            return ApiProblems.NotFound();
        }
        return Results.File(stream, "application/octet-stream", item.Name);
    }

    private static async Task<IResult> ReleaseAsync(Guid fileId, ClaimsPrincipal user, QuarantineService quarantine, CancellationToken ct) =>
        Outcome(await quarantine.ReleaseAsync(fileId, OwnerId(user), ct));

    private static async Task<IResult> DeleteAsync(Guid fileId, ClaimsPrincipal user, QuarantineService quarantine, CancellationToken ct) =>
        Outcome(await quarantine.DeleteAsync(fileId, OwnerId(user), ct));

    private static IResult Outcome(string? error) => error switch
    {
        null => Results.NoContent(),
        "not_found" => ApiProblems.NotFound(),
        _ => ApiProblems.Result(StatusCodes.Status409Conflict, "reservation_changed", "This upload changed since you loaded it. Refresh and try again."),
    };

    /// <summary>Lets a client follow an upload an intake workflow is still processing.</summary>
    private static async Task<IResult> StateAsync(Guid fileId, ClaimsPrincipal user, AvenvailDbContext db, CancellationToken ct)
    {
        var ownerId = OwnerId(user);
        var file = await db.Files.AsNoTracking().Where(f => f.Id == fileId && f.OwnerId == ownerId).Select(f => new { f.State }).SingleOrDefaultAsync(ct);
        if (file is null)
        {
            return ApiProblems.NotFound();
        }
        var reservation = await db.IntakeReservations.AsNoTracking().SingleOrDefaultAsync(r => r.FileId == fileId, ct);
        var state = reservation?.State switch
        {
            ReservationStates.Pending => "pending",
            ReservationStates.Quarantined => "quarantined",
            ReservationStates.Discarded or ReservationStates.Expired => "discarded",
            _ => file.State == FileState.Active ? "active" : "deleted",
        };
        return Results.Ok(new UploadState(fileId, state, reservation?.RunId));
    }
}
