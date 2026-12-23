using System.Security.Claims;
using Microsoft.EntityFrameworkCore;
using Avenvail.Api.ApiDocs;
using Avenvail.Api.Common;
using Avenvail.Api.Data;
using Avenvail.Api.Security;
using Avenvail.Api.Workflows;

namespace Avenvail.Api.Auth;

/// <summary>API token management. Session only, so a token can never mint or revoke tokens.</summary>
public static class TokenEndpoints
{
    public sealed record CreateTokenRequest(string Name, string[] Scopes, int? ExpiresInDays, int? LinkExpiresInDays);

    public sealed record TokenItem(Guid Id, string Name, string Identifier, string[] Scopes, DateTime CreatedAt, DateTime? ExpiresAt, int? LinkExpiresInDays, DateTime? LastUsedAt, DateTime? RevokedAt, TokenIntake Intake);

    public sealed record TokenIntake([property: ApiValues(typeof(IntakeModes))] string Mode, Guid? WorkflowId, int WaitSeconds);

    public sealed record CreatedToken(Guid Id, string Name, string Identifier, string[] Scopes, DateTime CreatedAt, DateTime? ExpiresAt, int? LinkExpiresInDays, string Token);

    public static void MapTokenEndpoints(this IEndpointRouteBuilder app)
    {
        var tokens = app.MapGroup("/api/v1/tokens").RequireAuthorization(AuthPolicies.Session);
        tokens.MapGet("/", ListAsync).WithName("ListTokens").WithSummary("List API tokens").Produces<IReadOnlyList<TokenItem>>();
        tokens.MapPost("/", CreateAsync).RequireIdentityConfirmation().DisableAntiforgery().WithName("CreateToken").WithSummary("Create an API token").Produces<CreatedToken>(StatusCodes.Status201Created);
        tokens.MapDelete("/{id:guid}", RevokeAsync).DisableAntiforgery().WithName("RevokeToken").WithSummary("Revoke an API token").Produces(StatusCodes.Status204NoContent);
        tokens.MapPut("/{id:guid}/intake", SetIntakeAsync).RequireIdentityConfirmation().DisableAntiforgery().WithName("SetTokenIntake").WithSummary("Set a token's intake workflow").Produces<TokenIntake>();
    }

    private static Guid OwnerId(ClaimsPrincipal user) => Guid.Parse(user.FindFirstValue(ClaimTypes.NameIdentifier)!);

    private static async Task<IResult> ListAsync(ClaimsPrincipal user, AvenvailDbContext db, CancellationToken ct)
    {
        var ownerId = OwnerId(user);
        var rows = await db.ApiTokens.Where(t => t.OwnerId == ownerId && t.Kind == ApiTokenKinds.Api).OrderByDescending(t => t.Id).ToListAsync(ct);
        return Results.Ok(rows.Select(t => new TokenItem(
            t.Id, t.Name, t.Identifier, [.. ApiTokens.ParseScopes(t.Scopes)], t.CreatedAt, t.ExpiresAt, t.LinkExpiryDays, t.LastUsedAt, t.RevokedAt, Intake(t))));
    }

    private static async Task<IResult> CreateAsync(CreateTokenRequest request, ClaimsPrincipal user, AvenvailDbContext db, CancellationToken ct)
    {
        var name = request.Name?.Trim() ?? "";
        if (name.Length is 0 or > 100)
        {
            return ApiProblems.Result(StatusCodes.Status400BadRequest, "token_name_invalid", "Name must be 1 to 100 characters.", new { maxLength = 100 });
        }
        var scopes = (request.Scopes ?? []).Distinct(StringComparer.Ordinal).ToArray();
        if (scopes.Length == 0 || scopes.Any(s => !AvenvailClaims.AllScopes.Contains(s)))
        {
            return ApiProblems.Result(StatusCodes.Status400BadRequest, "token_scopes_invalid",
                $"Scopes must be one or more of: {string.Join(", ", AvenvailClaims.AllScopes)}.");
        }
        if (request.ExpiresInDays is < 1 or > 3650)
        {
            return ApiProblems.Result(StatusCodes.Status400BadRequest, "token_expiry_invalid", "ExpiresInDays must be between 1 and 3650.", new { min = 1, max = 3650 });
        }
        if (request.LinkExpiresInDays is < 1 or > 3650)
        {
            return ApiProblems.Result(StatusCodes.Status400BadRequest, "token_link_expiry_invalid", "LinkExpiresInDays must be between 1 and 3650.", new { min = 1, max = 3650 });
        }
        if (request.LinkExpiresInDays is not null && !scopes.Contains(AvenvailClaims.SharesCreate))
        {
            return ApiProblems.Result(StatusCodes.Status400BadRequest, "token_link_expiry_requires_shares",
                $"LinkExpiresInDays requires the {AvenvailClaims.SharesCreate} scope.");
        }

        var (secret, identifier) = ApiTokens.Generate();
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
            LinkExpiryDays = request.LinkExpiresInDays,
        };
        db.ApiTokens.Add(token);
        await db.SaveChangesAsync(ct);
        return Results.Created($"/api/v1/tokens/{token.Id}",
            new CreatedToken(token.Id, token.Name, token.Identifier, scopes, token.CreatedAt, token.ExpiresAt, token.LinkExpiryDays, secret));
    }

    private static TokenIntake Intake(ApiToken t) => new(t.IntakeMode, t.IntakeWorkflowId, t.IntakeWaitSeconds);

    /// <summary>Which intake workflow handles uploads made with this token. Stands in for upload profiles.</summary>
    private static async Task<IResult> SetIntakeAsync(Guid id, TokenIntake request, ClaimsPrincipal user, AvenvailDbContext db, CancellationToken ct)
    {
        var ownerId = OwnerId(user);
        var token = await db.ApiTokens.SingleOrDefaultAsync(t => t.Id == id && t.OwnerId == ownerId && t.Kind == ApiTokenKinds.Api, ct);
        if (token is null)
        {
            return ApiProblems.NotFound();
        }
        if (request.Mode is not (IntakeModes.Automatic or IntakeModes.Workflow or IntakeModes.Bypass))
        {
            return ApiProblems.Result(StatusCodes.Status400BadRequest, "token_intake_mode_invalid", "Mode must be automatic, workflow or bypass.");
        }
        if (request.WaitSeconds is < 0 or > 60)
        {
            return ApiProblems.Result(StatusCodes.Status400BadRequest, "token_intake_wait_invalid", "WaitSeconds must be between 0 and 60.", new { min = 0, max = 60 });
        }
        Guid? workflowId = null;
        if (request.Mode == IntakeModes.Workflow)
        {
            var exists = request.WorkflowId is { } wid && await db.Workflows.AnyAsync(w => w.Id == wid && w.OwnerId == ownerId && w.Kind == Avenvail.Plugins.Workflows.WorkflowKinds.Intake && w.DeletedAt == null, ct);
            if (!exists)
            {
                return ApiProblems.Result(StatusCodes.Status400BadRequest, "token_intake_workflow_invalid", "Choose one of your intake workflows.");
            }
            workflowId = request.WorkflowId;
        }
        token.IntakeMode = request.Mode;
        token.IntakeWorkflowId = workflowId;
        token.IntakeWaitSeconds = request.WaitSeconds;
        await db.SaveChangesAsync(ct);
        return Results.Ok(Intake(token));
    }

    private static async Task<IResult> RevokeAsync(Guid id, ClaimsPrincipal user, AvenvailDbContext db, CancellationToken ct)
    {
        var ownerId = OwnerId(user);
        var now = DateTime.UtcNow;
        var updated = await db.ApiTokens
            .Where(t => t.Id == id && t.OwnerId == ownerId && t.Kind == ApiTokenKinds.Api)
            .ExecuteUpdateAsync(u => u.SetProperty(t => t.RevokedAt, t => t.RevokedAt ?? now), ct);
        return updated == 0 ? ApiProblems.NotFound() : Results.NoContent();
    }
}
