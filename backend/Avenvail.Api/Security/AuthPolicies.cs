using System.Security.Claims;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Identity;
using Avenvail.Api.Data;

namespace Avenvail.Api.Security;

public static class AuthPolicies
{
    public const string Upload = "upload";
    public const string FilesRead = "files:read";
    public const string FilesWrite = "files:write";
    public const string SharesCreate = "shares:create";
    /// <summary>Signed-in browser session only; API tokens are refused.</summary>
    public const string Session = "session";
    /// <summary>Signed-in administrator session; API tokens never grant it.</summary>
    public const string Admin = "admin";
    /// <summary>An assistant token at <c>/mcp</c>; API tokens and browser sessions are refused.</summary>
    public const string Assistant = "assistant";

    public static void AddAvenvailPolicies(this AuthorizationOptions o)
    {
        o.AddPolicy(Upload, p => p.RequireAuthenticatedUser().RequireClaim(AvenvailClaims.Scope, AvenvailClaims.UploadCreate));
        o.AddPolicy(FilesRead, p => p.RequireAuthenticatedUser().RequireClaim(AvenvailClaims.Scope, AvenvailClaims.FilesRead));
        o.AddPolicy(FilesWrite, p => p.RequireAuthenticatedUser().RequireClaim(AvenvailClaims.Scope, AvenvailClaims.FilesWrite));
        o.AddPolicy(SharesCreate, p => p.RequireAuthenticatedUser().RequireClaim(AvenvailClaims.Scope, AvenvailClaims.SharesCreate));
        o.AddPolicy(Session, p => p.RequireAuthenticatedUser()
            .RequireAssertion(ctx => IsSession(ctx.User)));
        o.AddPolicy(Assistant, p => p.RequireAuthenticatedUser()
            .RequireAssertion(ctx => ctx.User.Identity?.AuthenticationType == AssistantTokenAuthenticationHandler.SchemeName));
        o.AddPolicy(Admin, p => p.RequireAuthenticatedUser()
            .RequireAssertion(ctx => IsAdmin(ctx.User)));
    }

    public static bool IsSession(ClaimsPrincipal user) => user.Identity?.AuthenticationType == IdentityConstants.ApplicationScheme;

    public static bool IsAdmin(ClaimsPrincipal user) => IsSession(user) && user.IsInRole(nameof(UserRole.Admin));
}
