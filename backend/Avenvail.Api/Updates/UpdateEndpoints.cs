using System.Security.Claims;
using Avenvail.Api.Auth;
using Avenvail.Api.Common;
using Avenvail.Api.Jobs;
using Avenvail.Api.Security;

namespace Avenvail.Api.Updates;

/// <summary>Whether a newer release is out, for administrators. Avenvail only says so; it never updates itself.</summary>
public static class UpdateEndpoints
{
    public sealed record SetUpdateCheckRequest(bool Enabled);

    public sealed record DismissUpdateRequest(string Version);

    public static void MapUpdateEndpoints(this IEndpointRouteBuilder app)
    {
        var updates = app.MapGroup("/api/v1/instance/updates").RequireAuthorization(AuthPolicies.Admin);
        updates.MapGet("", (UpdateChecker checker, CancellationToken ct) => checker.StatusAsync(ct)).WithName("GetUpdateStatus").WithSummary("Get whether a newer release is available");
        updates.MapPut("", SetAsync).DisableAntiforgery().WithName("SetUpdateCheck").WithSummary("Turn the update check on or off")
            .Produces<UpdateChecker.UpdateStatus>().ProducesProblem(StatusCodes.Status409Conflict);
        updates.MapPost("/dismiss", DismissAsync).DisableAntiforgery().WithName("DismissUpdate").WithSummary("Hide the update notice for a release")
            .Produces(StatusCodes.Status204NoContent).ProducesProblem(StatusCodes.Status400BadRequest);
    }

    private static async Task<IResult> SetAsync(SetUpdateCheckRequest body, ClaimsPrincipal user, UpdateChecker checker, JobRunner runner, CancellationToken ct)
    {
        if (!(await checker.StatusAsync(ct)).CanChange)
        {
            return ApiProblems.Result(StatusCodes.Status409Conflict, "update_check_unavailable", "The update check is turned off in this server's configuration, or this build isn't a release.");
        }
        if (await checker.SetEnabledAsync(body.Enabled, Audit.ActorId(user), ct))
        {
            await runner.RunRecurringNowAsync(CheckForUpdatesJob.Type, ct);
        }
        else
        {
            await runner.ScheduleRecurringAsync(ct);
        }
        return Results.Ok(await checker.StatusAsync(ct));
    }

    private static async Task<IResult> DismissAsync(DismissUpdateRequest body, UpdateChecker checker, CancellationToken ct)
    {
        if (ReleaseVersion.Parse(body.Version) is not { IsStable: true } version)
        {
            return ApiProblems.Result(StatusCodes.Status400BadRequest, "invalid_version", "version must be a release number, such as 1.2.3.");
        }
        await checker.DismissAsync(version, ct);
        return Results.NoContent();
    }
}
