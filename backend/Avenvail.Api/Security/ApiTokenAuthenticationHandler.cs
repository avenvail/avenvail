using System.Globalization;
using System.Linq.Expressions;
using System.Security.Claims;
using System.Text.Encodings.Web;
using Microsoft.AspNetCore.Authentication;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using OpenIddict.Abstractions;
using OpenIddict.Validation.AspNetCore;
using Avenvail.Api.Assistant.OAuth;
using Avenvail.Api.Common;
using Avenvail.Api.Configuration;
using Avenvail.Api.Data;

namespace Avenvail.Api.Security;

/// <summary>
/// Authenticates issued tokens of one kind. Every request is checked against the database, so a revoked
/// token stops working on its next use.
/// </summary>
public abstract class TokenAuthenticationHandler(
    IOptionsMonitor<AuthenticationSchemeOptions> options,
    ILoggerFactory logger,
    UrlEncoder encoder,
    AvenvailDbContext db) : AuthenticationHandler<AuthenticationSchemeOptions>(options, logger, encoder)
{
    private static readonly TimeSpan LastUsedResolution = TimeSpan.FromMinutes(1);

    /// <summary>The <see cref="ApiTokenKinds"/> value this scheme accepts. Tokens of any other kind are refused.</summary>
    protected abstract string Kind { get; }

    protected abstract bool LooksValid(string token);

    /// <summary>
    /// The connected app an OAuth access token belongs to and the scopes the token itself carries, for schemes that
    /// accept them. The token gets only scopes both it and the app's grant have.
    /// </summary>
    protected virtual Task<(Guid Id, IReadOnlyCollection<string> Scopes)?> ConnectedAppAsync() => Task.FromResult<(Guid, IReadOnlyCollection<string>)?>(null);

    protected override async Task<AuthenticateResult> HandleAuthenticateAsync()
    {
        var header = Request.Headers.Authorization.ToString();
        if (!header.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase))
        {
            return AuthenticateResult.NoResult();
        }
        var presented = header["Bearer ".Length..].Trim();
        Expression<Func<ApiToken, bool>> which;
        IReadOnlyCollection<string>? tokenScopes = null;
        if (LooksValid(presented))
        {
            var hash = SecretTokens.Hash(presented);
            which = t => t.SecretHash == hash;
        }
        else if (await ConnectedAppAsync() is { } connected)
        {
            which = t => t.Id == connected.Id && t.OAuthClientId != null;
            tokenScopes = connected.Scopes;
        }
        else
        {
            return AuthenticateResult.Fail("Invalid token.");
        }

        var now = DateTime.UtcNow;
        var match = await db.ApiTokens
            .Where(which)
            .Where(t => t.Kind == Kind && t.RevokedAt == null && (t.ExpiresAt == null || t.ExpiresAt > now)
                && t.Owner.DisabledAt == null && t.Owner.DeletedAt == null)
            .Select(t => new { t.Id, t.OwnerId, t.Owner.UserName, t.Scopes, t.LinkExpiryDays, t.LastUsedAt })
            .SingleOrDefaultAsync(Context.RequestAborted);
        if (match is null)
        {
            return AuthenticateResult.Fail("Invalid token.");
        }

        if (match.LastUsedAt is not { } lastUsed || now - lastUsed > LastUsedResolution)
        {
            await db.ApiTokens.Where(t => t.Id == match.Id)
                .ExecuteUpdateAsync(u => u.SetProperty(t => t.LastUsedAt, now), Context.RequestAborted);
        }

        List<Claim> claims =
        [
            new(ClaimTypes.NameIdentifier, match.OwnerId.ToString()),
            new(ClaimTypes.Name, match.UserName ?? ""),
            new(AvenvailClaims.TokenId, match.Id.ToString()),
        ];
        if (match.LinkExpiryDays is { } days)
        {
            claims.Add(new Claim(AvenvailClaims.LinkExpiryDays, days.ToString(CultureInfo.InvariantCulture)));
        }
        claims.AddRange(ApiTokens.ParseScopes(match.Scopes)
            .Where(s => tokenScopes is null || tokenScopes.Contains(s))
            .Select(s => new Claim(AvenvailClaims.Scope, s)));
        var identity = new ClaimsIdentity(claims, Scheme.Name);
        return AuthenticateResult.Success(new AuthenticationTicket(new ClaimsPrincipal(identity), Scheme.Name));
    }
}

/// <summary>Authenticates API tokens for the REST API. Assistant tokens are refused.</summary>
public sealed class ApiTokenAuthenticationHandler(
    IOptionsMonitor<AuthenticationSchemeOptions> options,
    ILoggerFactory logger,
    UrlEncoder encoder,
    AvenvailDbContext db) : TokenAuthenticationHandler(options, logger, encoder, db)
{
    public const string SchemeName = "ApiToken";

    protected override string Kind => ApiTokenKinds.Api;

    protected override bool LooksValid(string token) => ApiTokens.LooksValid(token);

    protected override async Task HandleChallengeAsync(AuthenticationProperties properties)
    {
        Response.Headers.WWWAuthenticate = "Bearer";
        await ApiProblems.Write(Context, StatusCodes.Status401Unauthorized, "token_invalid",
            "A valid API token is required. Check the Authorization header in your upload profile, and that the token has not been revoked or expired.");
    }

    protected override Task HandleForbiddenAsync(AuthenticationProperties properties) =>
        ApiProblems.Write(Context, StatusCodes.Status403Forbidden, "token_scope_missing", "This token does not grant the required scope.");
}

/// <summary>
/// Authenticates assistant tokens at <c>/mcp</c>, and OAuth access tokens issued for <c>/mcp</c> to a connected app that
/// is still active. API tokens are refused.
/// </summary>
public sealed class AssistantTokenAuthenticationHandler(
    IOptionsMonitor<AuthenticationSchemeOptions> options,
    ILoggerFactory logger,
    UrlEncoder encoder,
    AvenvailDbContext db,
    IOptions<AvenvailOptions> avenvail) : TokenAuthenticationHandler(options, logger, encoder, db)
{
    public const string SchemeName = "AssistantToken";

    protected override string Kind => ApiTokenKinds.Assistant;

    protected override bool LooksValid(string token) => AssistantTokens.LooksValid(token);

    protected override async Task<(Guid Id, IReadOnlyCollection<string> Scopes)?> ConnectedAppAsync()
    {
        var result = await Context.AuthenticateAsync(OpenIddictValidationAspNetCoreDefaults.AuthenticationScheme);
        return result.Succeeded && Guid.TryParse(result.Principal.GetClaim(OAuthServer.TokenIdClaim), out var id)
            ? (id, result.Principal.GetScopes())
            : null;
    }

    /// <summary>Points OAuth clients at the protected resource metadata, where they find how to sign in.</summary>
    protected override async Task HandleChallengeAsync(AuthenticationProperties properties)
    {
        Response.Headers.WWWAuthenticate = $"Bearer resource_metadata=\"{OAuthServer.ResourceMetadataUrl(avenvail.Value)}\"";
        await ApiProblems.Write(Context, StatusCodes.Status401Unauthorized, "token_invalid",
            "A valid assistant token is required. Create one under Settings > AI assistants (MCP server) and send it as a Bearer token, or connect the app with OAuth.");
    }

    protected override Task HandleForbiddenAsync(AuthenticationProperties properties) =>
        ApiProblems.Write(Context, StatusCodes.Status403Forbidden, "token_scope_missing", "This token does not grant the required scope.");
}

/// <summary>Assistant tokens have their own prefix, so neither kind of token can pass for the other.</summary>
public static class AssistantTokens
{
    public const string Prefix = "avn_mcp_";
    private const int IdentifierLength = 8;

    public static (string Token, string Identifier) Generate()
    {
        var token = Prefix + SecretTokens.Generate();
        return (token, token[..(Prefix.Length + IdentifierLength)]);
    }

    public static bool LooksValid(string token) =>
        token.Length == Prefix.Length + 43 && token.StartsWith(Prefix, StringComparison.Ordinal);
}

public static class ApiTokens
{
    public const string Prefix = "avn_";
    private const int IdentifierLength = 8;

    public static (string Token, string Identifier) Generate()
    {
        var token = Prefix + SecretTokens.Generate();
        return (token, token[..(Prefix.Length + IdentifierLength)]);
    }

    public static bool LooksValid(string token) =>
        token.Length == Prefix.Length + 43 && token.StartsWith(Prefix, StringComparison.Ordinal);

    public static IEnumerable<string> ParseScopes(string scopes) =>
        scopes.Split(' ', StringSplitOptions.RemoveEmptyEntries);
}
