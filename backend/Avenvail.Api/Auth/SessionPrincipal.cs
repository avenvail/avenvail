using System.Security.Claims;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.Identity;
using Microsoft.Extensions.Options;
using Avenvail.Api.Data;
using Avenvail.Api.Live;
using Avenvail.Api.Security;

namespace Avenvail.Api.Auth;

/// <summary>A browser session carries every scope for its owner, and the owner's role.</summary>
public sealed class SessionClaimsFactory(UserManager<User> users, IOptions<IdentityOptions> options)
    : UserClaimsPrincipalFactory<User>(users, options)
{
    protected override async Task<ClaimsIdentity> GenerateClaimsAsync(User user)
    {
        var identity = await base.GenerateClaimsAsync(user);
        identity.AddClaims(AvenvailClaims.AllScopes.Select(s => new Claim(AvenvailClaims.Scope, s)));
        identity.AddClaim(new Claim(Options.ClaimsIdentity.RoleClaimType, user.Role.ToString()));
        identity.AddClaim(new Claim(LiveEndpoints.SessionClaim, Guid.NewGuid().ToString("N")));
        return identity;
    }
}

/// <summary>Disabled and deleted accounts can't sign in.</summary>
public sealed class AccountStatusConfirmation : IUserConfirmation<User>
{
    public Task<bool> IsConfirmedAsync(UserManager<User> manager, User user) =>
        Task.FromResult(user.DisabledAt is null && user.DeletedAt is null);
}

public static class SessionValidation
{
    /// <summary>
    /// Rejects a session cookie once its user's security stamp changes (password change or reset) or the
    /// account is disabled, checked on every request so other sessions end immediately. A role change is
    /// picked up on the next request.
    /// </summary>
    public static async Task ValidateAsync(CookieValidatePrincipalContext ctx)
    {
        var users = ctx.HttpContext.RequestServices.GetRequiredService<UserManager<User>>();
        var stampClaim = users.Options.ClaimsIdentity.SecurityStampClaimType;
        var user = ctx.Principal is null ? null : await users.GetUserAsync(ctx.Principal);
        if (user is null || user.SecurityStamp != ctx.Principal!.FindFirstValue(stampClaim) || user.DisabledAt is not null || user.DeletedAt is not null)
        {
            ctx.RejectPrincipal();
            await ctx.HttpContext.SignOutAsync(IdentityConstants.ApplicationScheme);
            return;
        }
        if (!ctx.Principal!.IsInRole(user.Role.ToString()))
        {
            var principal = await RefreshAsync(ctx.HttpContext.RequestServices.GetRequiredService<SignInManager<User>>(), user, ctx.Principal);
            ctx.ReplacePrincipal(principal);
            ctx.ShouldRenew = true;
        }
    }

    /// <summary>The user's current claims, keeping the session's live-updates id and how it signed in.</summary>
    public static async Task<ClaimsPrincipal> RefreshAsync(SignInManager<User> signIn, User user, ClaimsPrincipal current)
    {
        var principal = await signIn.CreateUserPrincipalAsync(user);
        if (principal.Identity is ClaimsIdentity identity)
        {
            if (current.FindFirstValue(LiveEndpoints.SessionClaim) is { } session)
            {
                identity.RemoveClaim(identity.FindFirst(LiveEndpoints.SessionClaim));
                identity.AddClaim(new Claim(LiveEndpoints.SessionClaim, session));
            }
            if (current.FindFirstValue(ClaimTypes.AuthenticationMethod) is { } method)
            {
                identity.AddClaim(new Claim(ClaimTypes.AuthenticationMethod, method));
            }
        }
        return principal;
    }
}
