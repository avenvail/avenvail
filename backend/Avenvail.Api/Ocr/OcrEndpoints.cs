using System.Security.Claims;
using Avenvail.Api.Common;
using Avenvail.Api.Connections;
using Avenvail.Api.Files;
using Avenvail.Api.Security;
using Avenvail.Api.Workflows;
using Avenvail.Plugins.Capabilities;
using Avenvail.Plugins.Connections;
using Avenvail.Plugins.Workflows;

namespace Avenvail.Api.Ocr;

public static class OcrEndpoints
{
    public static readonly TimeSpan MaxDuration = TimeSpan.FromSeconds(15);

    public sealed record LanguagesResponse(IReadOnlyList<OcrLanguage> Languages, IReadOnlyList<string> DefaultLanguages);

    public static void MapOcrEndpoints(this IEndpointRouteBuilder app) =>
        app.MapGet("/api/v1/connections/{id:guid}/ocr/languages", LanguagesAsync).RequireAuthorization(AuthPolicies.Session).WithName("ListOcrLanguages").WithSummary("List OCR languages").Produces<LanguagesResponse>();

    /// <summary>The languages an OCR connection's engine has, asked now, for the Extract text step's language picker.</summary>
    private static async Task<IResult> LanguagesAsync(Guid id, ClaimsPrincipal user, ConnectionService connections, ConnectionRegistry registry, CancellationToken ct)
    {
        var entity = await connections.EntityAsync(FileEndpoints.OwnerId(user), id, ct);
        if (entity is null)
        {
            return ApiProblems.Result(StatusCodes.Status404NotFound, "connection_not_found", "That connection no longer exists.");
        }
        if (await connections.ResolveAsync(entity, ct) is not { } connection)
        {
            return ApiProblems.Result(StatusCodes.Status409Conflict, "connection_needs_setup", "This connection's settings can't be used any more. Enter them again.");
        }
        if (!ConnectionRegistry.Provides(connection.Type.Descriptor, TextRecognition.CapabilityKey))
        {
            return ApiProblems.Result(StatusCodes.Status400BadRequest, "connection_not_ocr", "This connection doesn't read text from images.");
        }
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
        limit.CancelAfter(MaxDuration);
        using var http = connections.Http(connection);
        var client = (IOcrClient)connections.CreateClient(connection, registry.Capability(TextRecognition.CapabilityKey)!, http);
        try
        {
            return Results.Json(new LanguagesResponse(await client.ListLanguagesAsync(limit.Token), client.DefaultLanguages), WorkflowJson.Options);
        }
        catch (Exception e) when ((e as NodeException ?? Outbound.Failure(e, limit.Token)) is { } failure)
        {
            var described = Redactor.Describe(failure, connection.Secrets);
            return ApiProblems.Result(StatusCodes.Status502BadGateway, described.Code, described.Message);
        }
        finally
        {
            await StepConnections.DisposeClientAsync(client);
        }
    }
}
