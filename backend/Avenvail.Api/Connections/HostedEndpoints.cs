using System.Security.Claims;
using Avenvail.Api.Common;
using Avenvail.Api.Files;
using Avenvail.Api.Security;
using Avenvail.Plugins.Workflows;

namespace Avenvail.Api.Connections;

public static class HostedEndpoints
{
    /// <param name="Uses">The uses the signed-in user confirmed for the current destination.</param>
    public sealed record ConnectionHostingItem(ConnectionEndpoints.DestinationItem? Destination, string Provider, IReadOnlyList<string> Uses);

    /// <param name="Destination">The origin the user was shown. A connection that points elsewhere now is refused.</param>
    public sealed record ConfirmHostingRequest(string? Use, string? Destination);

    public static void MapHostedEndpoints(this IEndpointRouteBuilder app)
    {
        var group = app.MapGroup("/api/v1/connections/{id:guid}/hosted").RequireAuthorization(AuthPolicies.Session);
        group.MapGet("", GetAsync).WithName("GetConnectionHosting").WithSummary("Get where a connection sends data").Produces<ConnectionHostingItem>();
        group.MapPost("", ConfirmAsync).DisableAntiforgery().WithName("ConfirmConnectionHosting").WithSummary("Confirm sending data to a hosted destination").Produces<ConnectionHostingItem>();
    }

    private static async Task<IResult> GetAsync(Guid id, ClaimsPrincipal user, ConnectionService connections, HostedAuthorizations hosted, CancellationToken ct)
    {
        var userId = FileEndpoints.OwnerId(user);
        if (await connections.EntityAsync(userId, id, ct) is not { } connection)
        {
            return NotFound();
        }
        return Results.Json(await ItemAsync(userId, connection, connections, hosted, ct), WorkflowJson.Options);
    }

    private static async Task<IResult> ConfirmAsync(Guid id, ConfirmHostingRequest body, ClaimsPrincipal user, ConnectionService connections, HostedAuthorizations hosted,
        Data.AvenvailDbContext db, Jobs.JobQueue queue, CancellationToken ct)
    {
        var userId = FileEndpoints.OwnerId(user);
        if (await connections.EntityAsync(userId, id, ct) is not { } connection)
        {
            return NotFound();
        }
        if (body.Use is null || !HostedUses.All.Contains(body.Use))
        {
            return ApiProblems.Result(StatusCodes.Status400BadRequest, "hosted_use_invalid", $"Name a use: {string.Join(", ", HostedUses.All.Order())}.");
        }
        if (string.IsNullOrEmpty(body.Destination) || !await hosted.AuthorizeAsync(userId, connection, body.Use, body.Destination, ct)
            || !await hosted.StillSendsToAsync(connection.Id, body.Destination, ct))
        {
            return ApiProblems.Result(StatusCodes.Status409Conflict, "connection_destination_changed", "This connection's address changed. Review where it sends data and confirm again.");
        }
        if (AuthPolicies.IsAdmin(user))
        {
            await Processing.ProcessBacklogJob.QueueForChosenConnectionAsync(db, queue, connection.Id, ct);
            await db.SaveChangesAsync(ct);
        }
        return Results.Json(await ItemAsync(userId, connection, connections, hosted, ct), WorkflowJson.Options);
    }

    private static async Task<ConnectionHostingItem> ItemAsync(Guid userId, Connection connection, ConnectionService connections, HostedAuthorizations hosted, CancellationToken ct)
    {
        var destination = hosted.DestinationOf(connection);
        var type = connections.Registry.Type(connection.TypeId);
        var provider = type?.Descriptor.Presets.FirstOrDefault(p => p.Id == connection.PresetId)?.Name ?? type?.Descriptor.Name ?? connection.TypeId;
        return new ConnectionHostingItem(destination is null ? null : new ConnectionEndpoints.DestinationItem(destination.Origin, destination.Host, destination.Hosted), provider,
            await hosted.UsesAsync(userId, connection, ct));
    }

    private static IResult NotFound() => ApiProblems.Result(StatusCodes.Status404NotFound, "connection_not_found", "That connection no longer exists.");
}
