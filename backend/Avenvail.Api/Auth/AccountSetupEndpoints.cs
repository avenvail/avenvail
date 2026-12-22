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

    public sealed record CheckResult(string UserName, bool IsNew);

    public sealed record CompleteRequest(string? Token, string? Password, string? TimeZone = null);

    public static void MapAccountSetupEndpoints(this IEndpointRouteBuilder app)
    {
        var join = app.MapGroup("/api/v1/account-setup").RequireRateLimiting(AuthEndpoints.LoginRateLimit).DisableAntiforgery();
        join.MapPost("/check", CheckAsync).WithName("CheckAccountSetup").WithSummary("Check an account setup link").Produces<CheckResult>();
        join.MapPost("/", CompleteAsync).WithName("CompleteAccountSetup").WithSummary("Finish setting up an account").Produces(StatusCodes.Status204NoContent);
    }

    private static async Task<IResult> CheckAsync(CheckRequest body, UserAccounts accounts, CancellationToken ct) =>
        await accounts.FindBySetupTokenAsync(body.Token ?? "", ct) is { } user
            ? Results.Ok(new CheckResult(user.UserName!, user.LastSignInAt is null))
            : LinkInvalid();

    private static async Task<IResult> CompleteAsync(CompleteRequest body, UserAccounts accounts, UserManager<User> users, SignInManager<User> signIn, AvenvailDbContext db, IOptions<AvenvailOptions> options, CancellationToken ct)
    {
        if (options.Value.PasswordLoginDisabled)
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
        if (user.LastSignInAt is null && AuthEndpoints.ValidateTimeZone(body.TimeZone) is { } invalid)
        {
            return invalid;
        }
        await ApplyInitialTimeZoneAsync(user, body.TimeZone, db, ct);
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

    // Password resets and SSO relinking use the same link as an invitation.
    internal static async Task ApplyInitialTimeZoneAsync(User user, string? zone, AvenvailDbContext db, CancellationToken ct)
    {
        if (user.LastSignInAt is not null)
        {
            return;
        }
        user.TimeZone = string.IsNullOrEmpty(zone) ? null : zone;
        if (user.TimeZone is null)
        {
            await AuthEndpoints.RememberDefaultAsync(db, user.Id, ct);
        }
    }

    private static IResult LinkInvalid() =>
        ApiProblems.Result(StatusCodes.Status404NotFound, "setup_link_invalid", "This link has expired or was already used. Ask your administrator for a new one.");
}
