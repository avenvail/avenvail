using System.Security.Claims;
using System.Security.Cryptography;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Avenvail.Api.Common;
using Avenvail.Api.Configuration;
using Avenvail.Api.Data;
using Avenvail.Api.Security;

namespace Avenvail.Api.Auth;

/// <summary>
/// Adding or removing a way to sign in, turning off two-factor, creating an API token, changing its intake workflow or managing users needs a recent sign-in or a fresh proof of identity,
/// so a stolen session cookie alone can't add a passkey, turn on two-factor, set a first password, link single sign-on,
/// mint a lasting token or create an administrator. Signing in, or confirming with a
/// password (plus a code when two-factor is on), a passkey or single sign-on, sets a short-lived cookie tied to the
/// user's security stamp.
/// </summary>
public static class IdentityConfirmation
{
    public const string CookieName = "avenvail_confirmed";
    public const string RequiredCode = "identity_confirmation_required";
    public static readonly TimeSpan Lifetime = TimeSpan.FromMinutes(10);

    private const string ProtectorPurpose = "Avenvail.IdentityConfirmation";
    private const string CookiePath = "/api/v1";

    public sealed record ConfirmRequest(string? Password, string? Code);

    public sealed record PasskeyRequest(System.Text.Json.JsonElement Credential);

    /// <summary>The ways this user can confirm who they are.</summary>
    /// <param name="Proxy">This request came through the sign-in proxy as the same user, so it can confirm.</param>
    public sealed record Methods(bool Password, bool Code, bool Passkey, string? Sso, bool Proxy = false);

    public static void MapIdentityConfirmationEndpoints(this IEndpointRouteBuilder app)
    {
        var group = app.MapGroup("/api/v1/account/confirm-identity").RequireAuthorization(AuthPolicies.Session).DisableAntiforgery();
        group.MapGet("", CheckAsync).WithName("GetIdentityConfirmation").WithSummary("Check whether you confirmed your identity recently")
            .Produces(StatusCodes.Status204NoContent).ProducesProblem(StatusCodes.Status403Forbidden);
        group.MapPost("", ConfirmAsync).WithName("ConfirmIdentity")
            .WithSummary("Confirm your identity with your password").Produces(StatusCodes.Status204NoContent);
        group.MapPost("/passkey/options", PasskeyOptionsAsync).WithName("GetIdentityConfirmationPasskeyOptions")
            .WithSummary("Get passkey options to confirm your identity").Produces<JsonObject>();
        group.MapPost("/passkey", ConfirmWithPasskeyAsync).WithName("ConfirmIdentityWithPasskey")
            .WithSummary("Confirm your identity with a passkey").Produces(StatusCodes.Status204NoContent);
    }

    /// <summary>Every new session counts as a recent confirmation.</summary>
    public static Task OnSigningIn(CookieSigningInContext ctx)
    {
        var stampType = ctx.HttpContext.RequestServices.GetRequiredService<IOptions<IdentityOptions>>().Value.ClaimsIdentity.SecurityStampClaimType;
        if (Guid.TryParse(ctx.Principal?.FindFirstValue(ClaimTypes.NameIdentifier), out var id) && ctx.Principal.FindFirstValue(stampType) is { } stamp)
        {
            Mark(ctx.HttpContext, id, stamp);
        }
        return Task.CompletedTask;
    }

    public static void Mark(HttpContext ctx, Guid userId, string stamp)
    {
        var options = ctx.RequestServices.GetRequiredService<IOptions<AvenvailOptions>>().Value;
        var value = Protector(ctx).Protect($"{userId:N}:{stamp}", Lifetime);
        ctx.Response.Cookies.Append(CookieName, value, new CookieOptions
        {
            HttpOnly = true,
            SameSite = SameSiteMode.Strict,
            Secure = options.BaseUri.Scheme == "https",
            Path = CookiePath,
            MaxAge = Lifetime,
        });
    }

    public static void Clear(HttpContext ctx) => ctx.Response.Cookies.Delete(CookieName, new CookieOptions { Path = CookiePath });

    public static bool IsRecent(HttpContext ctx, User user)
    {
        if (!ctx.Request.Cookies.TryGetValue(CookieName, out var cookie) || user.SecurityStamp is null)
        {
            return false;
        }
        try
        {
            return Protector(ctx).Unprotect(cookie) == $"{user.Id:N}:{user.SecurityStamp}";
        }
        catch (CryptographicException)
        {
            return false;
        }
    }

    /// <summary>Runs the endpoint only when the signed-in user confirmed recently.</summary>
    public static TBuilder RequireIdentityConfirmation<TBuilder>(this TBuilder builder) where TBuilder : IEndpointConventionBuilder =>
        builder.AddEndpointFilter(async (context, next) =>
        {
            var ctx = context.HttpContext;
            var users = ctx.RequestServices.GetRequiredService<UserManager<User>>();
            if (await users.GetUserAsync(ctx.User) is not { } user)
            {
                return Unauthorized();
            }
            return await RequireAsync(ctx, user) ?? await next(context);
        });

    /// <summary>Null when the user confirmed recently; otherwise the problem that asks the app to confirm.</summary>
    public static async Task<IResult?> RequireAsync(HttpContext ctx, User user) =>
        IsRecent(ctx, user) ? null : Required(await MethodsAsync(ctx, user));

    public static async Task<Methods> MethodsAsync(HttpContext ctx, User user)
    {
        var services = ctx.RequestServices;
        var avenvail = services.GetRequiredService<IOptions<AvenvailOptions>>().Value;
        var oidc = avenvail.Oidc;
        var users = services.GetRequiredService<UserManager<User>>();
        var db = services.GetRequiredService<AvenvailDbContext>();
        var password = user.PasswordHash is not null && !avenvail.PasswordLoginDisabled;
        var passkey = (await users.GetPasskeysAsync(user)).Count > 0;
        var sso = oidc.Enabled && await db.UserLogins.AnyAsync(l => l.UserId == user.Id) ? oidc.DisplayName : null;
        var proxy = TrustedHeader.SameUser(users, TrustedHeader.HeaderUser(ctx, avenvail.TrustedHeader), user.UserName);
        return new Methods(password, password && user.TwoFactorEnabled, passkey, sso, proxy);
    }

    private static IResult Required(Methods methods) =>
        ApiProblems.Result(StatusCodes.Status403Forbidden, RequiredCode, "Confirm it's you to continue.", methods);

    private static ITimeLimitedDataProtector Protector(HttpContext ctx) =>
        ctx.RequestServices.GetRequiredService<IDataProtectionProvider>().CreateProtector(ProtectorPurpose).ToTimeLimitedDataProtector();

    private static async Task<IResult> CheckAsync(HttpContext ctx, ClaimsPrincipal principal, UserManager<User> users) =>
        await users.GetUserAsync(principal) is { } user
            ? await RequireAsync(ctx, user) ?? Results.NoContent()
            : Unauthorized();

    private static async Task<IResult> ConfirmAsync(ConfirmRequest body, HttpContext ctx, ClaimsPrincipal principal, UserManager<User> users, SignInManager<User> signIn, AvenvailDbContext db)
    {
        if (await users.GetUserAsync(principal) is not { } user)
        {
            return Unauthorized();
        }
        if (!(await MethodsAsync(ctx, user)).Password)
        {
            return ApiProblems.Result(StatusCodes.Status409Conflict, "password_confirmation_unavailable", "Confirm with a passkey or single sign-on instead.");
        }
        var check = await signIn.CheckPasswordSignInAsync(user, body.Password ?? "", lockoutOnFailure: true);
        if (check.IsLockedOut)
        {
            return LockedOut();
        }
        if (!check.Succeeded)
        {
            return ApiProblems.Result(StatusCodes.Status400BadRequest, "current_password_incorrect", "The current password is incorrect.");
        }
        if (user.TwoFactorEnabled && !await TwoFactor.CheckCodeAsync(users, user, body.Code))
        {
            await users.AccessFailedAsync(user);
            return await users.IsLockedOutAsync(user)
                ? LockedOut()
                : ApiProblems.Result(StatusCodes.Status400BadRequest, "two_factor_code_invalid", "That code isn't valid. Check your authenticator app and try again.");
        }
        return await ConfirmedAsync(ctx, users, db, user, "password");
    }

    private static async Task<IResult> PasskeyOptionsAsync(ClaimsPrincipal principal, UserManager<User> users, SignInManager<User> signIn) =>
        await users.GetUserAsync(principal) is { } user
            ? Results.Content(await signIn.MakePasskeyRequestOptionsAsync(user), "application/json")
            : Unauthorized();

    private static async Task<IResult> ConfirmWithPasskeyAsync(PasskeyRequest body, HttpContext ctx, ClaimsPrincipal principal, UserManager<User> users, SignInManager<User> signIn, AvenvailDbContext db, ILoggerFactory logs)
    {
        if (await users.GetUserAsync(principal) is not { } user)
        {
            return Unauthorized();
        }
        PasskeyAssertionResult<User> assertion;
        try
        {
            assertion = await signIn.PerformPasskeyAssertionAsync(body.Credential.GetRawText());
        }
        catch (InvalidOperationException)
        {
            return ApiProblems.Result(StatusCodes.Status400BadRequest, "passkey_expired", "The passkey request expired. Try again.");
        }
        if (!assertion.Succeeded || assertion.User.Id != user.Id)
        {
            logs.CreateLogger(typeof(IdentityConfirmation)).LogInformation("Passkey confirmation failed: {Reason}", assertion.Failure?.Message ?? "another user's passkey");
            return ApiProblems.Result(StatusCodes.Status400BadRequest, "passkey_invalid", "That passkey couldn't confirm it's you. Try again.");
        }
        await users.AddOrUpdatePasskeyAsync(user, assertion.Passkey);
        return await ConfirmedAsync(ctx, users, db, user, "passkey");
    }

    internal static async Task<IResult> ConfirmedAsync(HttpContext ctx, UserManager<User> users, AvenvailDbContext db, User user, string method)
    {
        Mark(ctx, user.Id, await users.GetSecurityStampAsync(user));
        Audit.Add(db, user.Id, "user.identity_confirmed", user.Id, new { method });
        await db.SaveChangesAsync();
        return Results.NoContent();
    }

    internal static IResult LockedOut() =>
        ApiProblems.Result(StatusCodes.Status400BadRequest, "locked_out", "Too many failed sign-in attempts. Try again in a few minutes.");

    private static IResult Unauthorized() => ApiProblems.Result(StatusCodes.Status401Unauthorized, "unauthorized", "Sign in to continue.");
}
