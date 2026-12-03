using Microsoft.AspNetCore.Identity;
using Microsoft.Extensions.Options;
using Avenvail.Api.Common;
using Avenvail.Api.Configuration;
using Avenvail.Api.Data;

namespace Avenvail.Api.Auth;

/// <summary>One-time setup links: a new or reset user chooses a password or links single sign-on. The token travels in the body, never the URL.</summary>
public static class AccountSetupEndpoints
{
    public sealed record CheckRequest(string? Token);

    public sealed record CheckResult(string UserName);

    public sealed record CompleteRequest(string? Token, string? Password);

    public static void MapAccountSetupEndpoints(this IEndpointRouteBuilder app)
    {
        var join = app.MapGroup("/api/v1/account-setup").RequireRateLimiting(AuthEndpoints.LoginRateLimit).DisableAntiforgery();
        join.MapPost("/check", CheckAsync).WithName("CheckAccountSetup").WithSummary("Check an account setup link").Produces<CheckResult>();
        join.MapPost("/", CompleteAsync).WithName("CompleteAccountSetup").WithSummary("Finish setting up an account").Produces(StatusCodes.Status204NoContent);
    }

    private static async Task<IResult> CheckAsync(CheckRequest body, UserAccounts accounts, CancellationToken ct) =>
        await accounts.FindBySetupTokenAsync(body.Token ?? "", ct) is { } user
            ? Results.Ok(new CheckResult(user.UserName!))
            : LinkInvalid();

    private static async Task<IResult> CompleteAsync(CompleteRequest body, UserAccounts accounts, UserManager<User> users, SignInManager<User> signIn, AvenvailDbContext db, IOptions<AvenvailOptions> options, CancellationToken ct)
    {
        if (options.Value.Oidc.DisablePasswordLogin)
        {
            return AuthEndpoints.PasswordLoginDisabled();
        }
        var user = await accounts.FindBySetupTokenAsync(body.Token ?? "", ct);
        if (user is null)
        {
            return LinkInvalid();
        }
        var password = body.Password ?? "";
        foreach (var validator in users.PasswordValidators)
        {
            var valid = await validator.ValidateAsync(users, user, password);
            if (!valid.Succeeded)
            {
                return AuthEndpoints.IdentityRejected(valid, users.Options);
            }
        }
        user.PasswordHash = users.PasswordHasher.HashPassword(user, password);
        user.SetupTokenHash = null;
        user.SetupTokenExpiresAt = null;
        user.LastSignInAt = DateTime.UtcNow;
        await users.UpdateSecurityStampAsync(user);
        await users.SetLockoutEndDateAsync(user, null);
        await users.ResetAccessFailedCountAsync(user);
        Audit.Add(db, user.Id, "user.setup_completed", user.Id);
        await db.SaveChangesAsync(ct);
        await signIn.SignInAsync(user, isPersistent: false);
        return Results.NoContent();
    }

    private static IResult LinkInvalid() =>
        ApiProblems.Result(StatusCodes.Status404NotFound, "setup_link_invalid", "This link has expired or was already used. Ask your administrator for a new one.");
}
