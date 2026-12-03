using System.Globalization;
using System.Security.Claims;
using System.Text.Encodings.Web;
using Microsoft.AspNetCore.Authentication;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Avenvail.Api.Common;
using Avenvail.Api.Data;

namespace Avenvail.Api.Security;

/// <summary>
/// Authenticates issued API tokens. Every request is checked against the database, so a revoked
/// token stops working on its next use.
/// </summary>
public sealed class ApiTokenAuthenticationHandler(
    IOptionsMonitor<AuthenticationSchemeOptions> options,
    ILoggerFactory logger,
    UrlEncoder encoder,
    AvenvailDbContext db) : AuthenticationHandler<AuthenticationSchemeOptions>(options, logger, encoder)
{
    public const string SchemeName = "ApiToken";

    private static readonly TimeSpan LastUsedResolution = TimeSpan.FromMinutes(1);

    protected override async Task<AuthenticateResult> HandleAuthenticateAsync()
    {
        var header = Request.Headers.Authorization.ToString();
        if (!header.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase))
        {
            return AuthenticateResult.NoResult();
        }
        var presented = header["Bearer ".Length..].Trim();
        if (!ApiTokens.LooksValid(presented))
        {
            return AuthenticateResult.Fail("Invalid token.");
        }

        var hash = SecretTokens.Hash(presented);
        var now = DateTime.UtcNow;
        var match = await db.ApiTokens
            .Where(t => t.SecretHash == hash && t.RevokedAt == null && (t.ExpiresAt == null || t.ExpiresAt > now)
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
        claims.AddRange(ApiTokens.ParseScopes(match.Scopes).Select(s => new Claim(AvenvailClaims.Scope, s)));
        var identity = new ClaimsIdentity(claims, SchemeName);
        return AuthenticateResult.Success(new AuthenticationTicket(new ClaimsPrincipal(identity), SchemeName));
    }

    protected override async Task HandleChallengeAsync(AuthenticationProperties properties)
    {
        Response.Headers.WWWAuthenticate = "Bearer";
        await ApiProblems.Write(Context, StatusCodes.Status401Unauthorized, "token_invalid",
            "A valid API token is required. Check the Authorization header in your upload profile, and that the token has not been revoked or expired.");
    }

    protected override Task HandleForbiddenAsync(AuthenticationProperties properties) =>
        ApiProblems.Write(Context, StatusCodes.Status403Forbidden, "token_scope_missing", "This token does not grant the required scope.");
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
