using System.Security.Claims;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Avenvail.Api.Assistant.OAuth;
using Avenvail.Api.Auth;
using Avenvail.Api.Common;
using Avenvail.Api.Configuration;
using Avenvail.Api.Data;
using Avenvail.Api.Security;

namespace Avenvail.Api.Assistant;

/// <summary>The MCP switch and assistant tokens. Session only, so neither kind of token can mint tokens or turn the server on.</summary>
public static class AssistantEndpoints
{
    /// <param name="Enabled">Whether an administrator turned the MCP server on. Off until one does.</param>
    /// <param name="EndpointUrl">The URL assistants connect to.</param>
    /// <param name="CanChange">Whether the signed-in person is an administrator who can turn it on or off.</param>
    /// <param name="Scopes">The permissions an assistant token can be given.</param>
    public sealed record AssistantStatus(bool Enabled, string EndpointUrl, bool CanChange, IReadOnlyList<string> Scopes);

    public sealed record SetAssistantsRequest(bool Enabled);

    /// <param name="ClientId">Set for a connected app: the OAuth client ID of the app someone approved. Null for a token created here.</param>
    public sealed record AssistantTokenItem(Guid Id, string Name, string Identifier, string[] Scopes, DateTime CreatedAt, DateTime? ExpiresAt, DateTime? LastUsedAt, DateTime? RevokedAt,
        string? ClientId);

    public sealed record CreateAssistantTokenRequest(string Name, string[] Scopes, int? ExpiresInDays);

    public sealed record CreatedAssistantToken(Guid Id, string Name, string Identifier, string[] Scopes, DateTime CreatedAt, DateTime? ExpiresAt, string Token);

    public static void MapAssistantEndpoints(this IEndpointRouteBuilder app)
    {
        var assistants = app.MapGroup("/api/v1/assistants").RequireAuthorization(AuthPolicies.Session);
        assistants.MapGet("", StatusAsync).WithName("GetAssistantStatus").WithSummary("Get the MCP server's status");
        assistants.MapPut("", SetAsync).RequireAuthorization(AuthPolicies.Admin).DisableAntiforgery().WithName("SetAssistantStatus").WithSummary("Turn the MCP server on or off");

        var tokens = app.MapGroup("/api/v1/assistant-tokens").RequireAuthorization(AuthPolicies.Session);
        tokens.MapGet("/", ListTokensAsync).WithName("ListAssistantTokens").WithSummary("List assistant tokens").Produces<IReadOnlyList<AssistantTokenItem>>();
        tokens.MapPost("/", CreateTokenAsync).RequireIdentityConfirmation().DisableAntiforgery().WithName("CreateAssistantToken").WithSummary("Create an assistant token")
            .Produces<CreatedAssistantToken>(StatusCodes.Status201Created);
        tokens.MapDelete("/{id:guid}", RevokeTokenAsync).DisableAntiforgery().WithName("RevokeAssistantToken").WithSummary("Revoke an assistant token").Produces(StatusCodes.Status204NoContent);
    }

    private static Guid OwnerId(ClaimsPrincipal user) => Guid.Parse(user.FindFirstValue(ClaimTypes.NameIdentifier)!);

    private static async Task<AssistantStatus> StatusAsync(ClaimsPrincipal user, AssistantSettings settings, AssistantToolRegistry registry, IOptions<AvenvailOptions> options, CancellationToken ct) =>
        new(await settings.IsEnabledAsync(ct), options.Value.Url(McpServer.Path), AuthPolicies.IsAdmin(user), registry.Scopes);

    private static async Task<AssistantStatus> SetAsync(SetAssistantsRequest body, ClaimsPrincipal user, AssistantSettings settings, AssistantToolRegistry registry,
        AvenvailDbContext db, IOptions<AvenvailOptions> options, ILoggerFactory loggers, CancellationToken ct)
    {
        await settings.SetAsync(body.Enabled, ct);
        Audit.Add(db, Audit.ActorId(user), body.Enabled ? "assistants.enabled" : "assistants.disabled", null);
        await db.SaveChangesAsync(ct);
        loggers.CreateLogger(typeof(AssistantEndpoints)).LogInformation("MCP server turned {State}", body.Enabled ? "on" : "off");
        return await StatusAsync(user, settings, registry, options, ct);
    }

    private static async Task<IResult> ListTokensAsync(ClaimsPrincipal user, AvenvailDbContext db, CancellationToken ct)
    {
        var ownerId = OwnerId(user);
        var rows = await db.ApiTokens.Where(t => t.OwnerId == ownerId && t.Kind == ApiTokenKinds.Assistant).OrderByDescending(t => t.Id).ToListAsync(ct);
        return Results.Ok(rows.Select(t => new AssistantTokenItem(
            t.Id, t.Name, t.Identifier, [.. ApiTokens.ParseScopes(t.Scopes)], t.CreatedAt, t.ExpiresAt, t.LastUsedAt, t.RevokedAt, t.OAuthClientId)));
    }

    private static async Task<IResult> CreateTokenAsync(CreateAssistantTokenRequest request, ClaimsPrincipal user, AvenvailDbContext db, AssistantSettings settings,
        AssistantToolRegistry registry, CancellationToken ct)
    {
        if (!await settings.IsEnabledAsync(ct))
        {
            return ApiProblems.Result(StatusCodes.Status409Conflict, "assistants_disabled", "An administrator hasn't turned on the MCP server.");
        }
        var name = request.Name?.Trim() ?? "";
        if (name.Length is 0 or > 100)
        {
            return ApiProblems.Result(StatusCodes.Status400BadRequest, "token_name_invalid", "Name must be 1 to 100 characters.", new { maxLength = 100 });
        }
        var scopes = (request.Scopes ?? []).Distinct(StringComparer.Ordinal).ToArray();
        if (scopes.Length == 0 || scopes.Any(s => !registry.Scopes.Contains(s)))
        {
            return ApiProblems.Result(StatusCodes.Status400BadRequest, "token_scopes_invalid",
                $"Scopes must be one or more of: {string.Join(", ", registry.Scopes)}.");
        }
        if (request.ExpiresInDays is < 1 or > 3650)
        {
            return ApiProblems.Result(StatusCodes.Status400BadRequest, "token_expiry_invalid", "ExpiresInDays must be between 1 and 3650.", new { min = 1, max = 3650 });
        }

        var (secret, identifier) = AssistantTokens.Generate();
        var now = DateTime.UtcNow;
        var token = new ApiToken
        {
            OwnerId = OwnerId(user),
            Name = name,
            Identifier = identifier,
            SecretHash = SecretTokens.Hash(secret),
            Scopes = string.Join(' ', scopes),
            CreatedAt = now,
            ExpiresAt = request.ExpiresInDays is { } days ? now.AddDays(days) : null,
            Kind = ApiTokenKinds.Assistant,
        };
        db.ApiTokens.Add(token);
        await db.SaveChangesAsync(ct);
        return Results.Created($"/api/v1/assistant-tokens/{token.Id}",
            new CreatedAssistantToken(token.Id, token.Name, token.Identifier, scopes, token.CreatedAt, token.ExpiresAt, secret));
    }

    /// <summary>Also revokes a connected app's OAuth access and refresh tokens.</summary>
    private static async Task<IResult> RevokeTokenAsync(Guid id, ClaimsPrincipal user, AvenvailDbContext db, HttpContext ctx, CancellationToken ct)
    {
        var ownerId = OwnerId(user);
        if (!await db.ApiTokens.AnyAsync(t => t.Id == id && t.OwnerId == ownerId && t.Kind == ApiTokenKinds.Assistant, ct))
        {
            return ApiProblems.NotFound();
        }
        await OAuthServer.RevokeAsync(db, ctx.RequestServices, t => t.Id == id && t.OwnerId == ownerId, ct);
        return Results.NoContent();
    }
}
