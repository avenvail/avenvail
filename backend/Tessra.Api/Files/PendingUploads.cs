using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Tessra.Api.Configuration;
using Tessra.Api.Data;
using Tessra.Api.Workflows;

namespace Tessra.Api.Files;

/// <summary>How links to an upload that an intake workflow is still processing behave.</summary>
public static class PendingUploads
{
    public static readonly TimeSpan RetryAfter = TimeSpan.FromSeconds(5);

    public static Task<bool> ProcessingAsync(TessraDbContext db, Guid fileId, CancellationToken ct) =>
        db.IntakeReservations.AnyAsync(r => r.FileId == fileId && r.State == ReservationStates.Pending, ct);

    /// <summary>Waits up to <c>PendingServeWait</c> for the reservation to leave pending. True when it became active.</summary>
    public static async Task<bool> WaitForActiveAsync(TessraDbContext db, Guid fileId, IOptions<TessraOptions> options, CancellationToken ct)
    {
        var deadline = DateTime.UtcNow + options.Value.Workflows.PendingServeWait;
        while (true)
        {
            var state = await db.IntakeReservations.AsNoTracking().Where(r => r.FileId == fileId).Select(r => r.State).SingleOrDefaultAsync(ct);
            if (state != ReservationStates.Pending)
            {
                return state == ReservationStates.Active;
            }
            if (DateTime.UtcNow >= deadline)
            {
                return false;
            }
            await Task.Delay(TimeSpan.FromMilliseconds(250), ct);
        }
    }

    public static IResult Unavailable(HttpContext ctx)
    {
        ctx.Response.Headers.RetryAfter = ((int)RetryAfter.TotalSeconds).ToString(System.Globalization.CultureInfo.InvariantCulture);
        return Common.ApiProblems.Result(StatusCodes.Status503ServiceUnavailable, "file_processing", "The file is still being processed. Try again shortly.");
    }
}
