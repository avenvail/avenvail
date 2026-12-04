using System.Security.Claims;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Avenvail.Api.Common;
using Avenvail.Api.Configuration;
using Avenvail.Api.Data;
using Avenvail.Api.Security;

namespace Avenvail.Api.Auth;

/// <summary>
/// Authenticator-app codes with recovery codes as a second step after a password, and passkeys as a sign-in of their
/// own. Both use ASP.NET Core Identity. See docs/adr/0016-two-factor-and-passkeys.md.
/// </summary>
public static class TwoFactor
{
    public const int RecoveryCodeCount = 10;
    public const int MaxPasskeyNameLength = 100;
    public const int MaxPasskeys = 20;

    private const string Issuer = "Avenvail";

    public sealed record CodeRequest(string? Code);

    public sealed record SecondStepRequest(string? Code, string? RecoveryCode);

    public sealed record TwoFactorStatus(bool Enabled, int RecoveryCodesLeft, bool Available);

    public sealed record AuthenticatorSetup(string SharedKey, string Uri);

    public sealed record RecoveryCodes(IReadOnlyList<string> Codes);

    public sealed record PasskeyItem(string Id, string Name, DateTimeOffset CreatedAt, bool BackedUp);

    public sealed record AddPasskeyRequest(JsonElement Credential, string? Name);

    public sealed record RenamePasskeyRequest(string? Name);

    public sealed record PasskeySignInRequest(JsonElement Credential);

    public static AuthenticationBuilder AddAvenvailTwoFactor(this AuthenticationBuilder auth, AvenvailOptions avenvail) =>
        auth.AddCookie(IdentityConstants.TwoFactorUserIdScheme, o =>
        {
            o.Cookie.Name = "avenvail_2fa";
            o.Cookie.HttpOnly = true;
            o.Cookie.SameSite = SameSiteMode.Strict;
            o.Cookie.SecurePolicy = avenvail.BaseUri.Scheme == "https" ? CookieSecurePolicy.Always : CookieSecurePolicy.SameAsRequest;
            o.ExpireTimeSpan = TimeSpan.FromMinutes(5);
        });

    public static void MapTwoFactorEndpoints(this IEndpointRouteBuilder app)
    {
        var auth = app.MapGroup("/api/v1/auth").RequireRateLimiting(AuthEndpoints.LoginRateLimit).DisableAntiforgery();
        auth.MapPost("/login/two-factor", SecondStepAsync).WithName("LoginTwoFactor").WithSummary("Finish signing in with a second factor").Produces(StatusCodes.Status204NoContent);
        auth.MapPost("/passkey/options", PasskeyRequestOptionsAsync).WithName("GetPasskeySignInOptions").WithSummary("Get passkey sign-in options").Produces<JsonObject>();
        auth.MapPost("/passkey", PasskeySignInAsync).WithName("LoginPasskey").WithSummary("Sign in with a passkey").Produces(StatusCodes.Status204NoContent);

        var account = app.MapGroup("/api/v1/account").RequireAuthorization(AuthPolicies.Session).DisableAntiforgery();
        account.MapGet("/two-factor", StatusAsync).WithName("GetTwoFactorStatus").WithSummary("Get two-factor status").Produces<TwoFactorStatus>();
        account.MapPost("/two-factor/setup", SetupAsync).WithName("SetupTwoFactor").WithSummary("Start authenticator app setup").Produces<AuthenticatorSetup>();
        account.MapPost("/two-factor/enable", EnableAsync).RequireRateLimiting(AuthEndpoints.LoginRateLimit).WithName("EnableTwoFactor").WithSummary("Turn on two-factor authentication").Produces<RecoveryCodes>();
        account.MapPost("/two-factor/disable", DisableAsync).RequireRateLimiting(AuthEndpoints.LoginRateLimit).WithName("DisableTwoFactor").WithSummary("Turn off two-factor authentication").Produces(StatusCodes.Status204NoContent);
        account.MapPost("/two-factor/recovery-codes", RegenerateAsync).RequireRateLimiting(AuthEndpoints.LoginRateLimit).WithName("ReplaceRecoveryCodes").WithSummary("Replace recovery codes").Produces<RecoveryCodes>();
        account.MapGet("/passkeys", ListPasskeysAsync).WithName("ListPasskeys").WithSummary("List passkeys").Produces<ItemList<PasskeyItem>>();
        account.MapPost("/passkeys/options", PasskeyCreationOptionsAsync).WithName("GetPasskeyRegistrationOptions").WithSummary("Get passkey registration options").Produces<JsonObject>();
        account.MapPost("/passkeys", AddPasskeyAsync).WithName("AddPasskey").WithSummary("Add a passkey").Produces<PasskeyItem>();
        account.MapPatch("/passkeys/{id}", RenamePasskeyAsync).WithName("RenamePasskey").WithSummary("Rename a passkey").Produces<PasskeyItem>();
        account.MapDelete("/passkeys/{id}", RemovePasskeyAsync).WithName("RemovePasskey").WithSummary("Remove a passkey").Produces(StatusCodes.Status204NoContent);
    }

    /// <summary>Second step of a password sign-in: an authenticator code or one recovery code.</summary>
    private static async Task<IResult> SecondStepAsync(SecondStepRequest body, SignInManager<User> signIn, AvenvailDbContext db)
    {
        var user = await signIn.GetTwoFactorAuthenticationUserAsync();
        if (user is null)
        {
            return ApiProblems.Result(StatusCodes.Status401Unauthorized, "two_factor_expired", "The sign-in took too long. Enter your password again.");
        }
        var result = body.RecoveryCode is { Length: > 0 } recovery
            ? await signIn.TwoFactorRecoveryCodeSignInAsync(NormalizeRecovery(recovery))
            : await signIn.TwoFactorAuthenticatorSignInAsync(Normalize(body.Code), isPersistent: false, rememberClient: false);
        if (result.IsLockedOut)
        {
            return ApiProblems.Result(StatusCodes.Status401Unauthorized, "locked_out", "Too many failed sign-in attempts. Try again in a few minutes.");
        }
        if (!result.Succeeded)
        {
            return body.RecoveryCode is { Length: > 0 }
                ? ApiProblems.Result(StatusCodes.Status401Unauthorized, "recovery_code_invalid", "That recovery code isn't valid or was already used.")
                : ApiProblems.Result(StatusCodes.Status401Unauthorized, "two_factor_code_invalid", "That code isn't valid. Check your authenticator app and try again.");
        }
        if (body.RecoveryCode is { Length: > 0 })
        {
            Audit.Add(db, user.Id, "user.recovery_code_used", user.Id);
        }
        await TouchAsync(db, user.Id);
        return Results.NoContent();
    }

    private static async Task<IResult> StatusAsync(ClaimsPrincipal principal, UserManager<User> users, IOptions<AvenvailOptions> options)
    {
        var user = await users.GetUserAsync(principal);
        if (user is null)
        {
            return Unauthorized();
        }
        return Results.Ok(new TwoFactorStatus(user.TwoFactorEnabled, user.TwoFactorEnabled ? await users.CountRecoveryCodesAsync(user) : 0,
            Available(user, options.Value)));
    }

    /// <summary>Starts setup with a new secret. Nothing changes for sign-in until a code from it is confirmed.</summary>
    private static async Task<IResult> SetupAsync(HttpContext ctx, ClaimsPrincipal principal, UserManager<User> users, IUserStore<User> store, IOptions<AvenvailOptions> options)
    {
        var user = await users.GetUserAsync(principal);
        if (user is null)
        {
            return Unauthorized();
        }
        if (await IdentityConfirmation.RequireAsync(ctx, user) is { } confirm)
        {
            return confirm;
        }
        if (user.TwoFactorEnabled)
        {
            return ApiProblems.Result(StatusCodes.Status409Conflict, "two_factor_enabled", "Two-factor authentication is already on. Turn it off first to use a new authenticator.");
        }
        if (!Available(user, options.Value))
        {
            return NotAvailable();
        }
        // Not ResetAuthenticatorKeyAsync: that changes the security stamp, which would sign this session out.
        var key = users.GenerateNewAuthenticatorKey();
        await ((IUserAuthenticatorKeyStore<User>)store).SetAuthenticatorKeyAsync(user, key, CancellationToken.None);
        await store.UpdateAsync(user, CancellationToken.None);
        var account = Uri.EscapeDataString($"{Issuer}:{user.UserName}");
        var uri = $"otpauth://totp/{account}?secret={key}&issuer={Uri.EscapeDataString(Issuer)}&digits=6&period=30";
        return Results.Ok(new AuthenticatorSetup(FormatKey(key), uri));
    }

    private static async Task<IResult> EnableAsync(CodeRequest body, HttpContext ctx, ClaimsPrincipal principal, UserManager<User> users, SignInManager<User> signIn, IOptions<AvenvailOptions> options, AvenvailDbContext db)
    {
        var user = await users.GetUserAsync(principal);
        if (user is null)
        {
            return Unauthorized();
        }
        if (await IdentityConfirmation.RequireAsync(ctx, user) is { } confirm)
        {
            return confirm;
        }
        if (user.TwoFactorEnabled)
        {
            return ApiProblems.Result(StatusCodes.Status409Conflict, "two_factor_enabled", "Two-factor authentication is already on.");
        }
        if (!Available(user, options.Value))
        {
            return NotAvailable();
        }
        if (await users.GetAuthenticatorKeyAsync(user) is null ||
            !await users.VerifyTwoFactorTokenAsync(user, users.Options.Tokens.AuthenticatorTokenProvider, Normalize(body.Code)))
        {
            return CodeInvalid();
        }
        await users.SetTwoFactorEnabledAsync(user, true);
        var codes = (await users.GenerateNewTwoFactorRecoveryCodesAsync(user, RecoveryCodeCount))!.ToList();
        Audit.Add(db, user.Id, "user.two_factor_enabled", user.Id);
        await db.SaveChangesAsync();
        await signIn.RefreshSignInAsync(user);
        return Results.Ok(new RecoveryCodes(codes));
    }

    private static async Task<IResult> DisableAsync(CodeRequest body, ClaimsPrincipal principal, UserManager<User> users, SignInManager<User> signIn, AvenvailDbContext db)
    {
        var user = await users.GetUserAsync(principal);
        if (user is null)
        {
            return Unauthorized();
        }
        if (!user.TwoFactorEnabled)
        {
            return Results.NoContent();
        }
        if (!await CheckCodeAsync(users, user, body.Code))
        {
            return CodeInvalid();
        }
        await ClearAsync(users, user);
        Audit.Add(db, user.Id, "user.two_factor_disabled", user.Id);
        await db.SaveChangesAsync();
        await signIn.RefreshSignInAsync(user);
        return Results.NoContent();
    }

    private static async Task<IResult> RegenerateAsync(CodeRequest body, ClaimsPrincipal principal, UserManager<User> users, AvenvailDbContext db)
    {
        var user = await users.GetUserAsync(principal);
        if (user is null)
        {
            return Unauthorized();
        }
        if (!user.TwoFactorEnabled)
        {
            return ApiProblems.Result(StatusCodes.Status409Conflict, "two_factor_disabled", "Turn on two-factor authentication first.");
        }
        if (!await CheckCodeAsync(users, user, body.Code))
        {
            return CodeInvalid();
        }
        var codes = (await users.GenerateNewTwoFactorRecoveryCodesAsync(user, RecoveryCodeCount))!.ToList();
        Audit.Add(db, user.Id, "user.recovery_codes_regenerated", user.Id);
        await db.SaveChangesAsync();
        return Results.Ok(new RecoveryCodes(codes));
    }

    private static async Task<IResult> PasskeyRequestOptionsAsync(SignInManager<User> signIn) =>
        Results.Content(await signIn.MakePasskeyRequestOptionsAsync(null), "application/json");

    private static async Task<IResult> PasskeySignInAsync(PasskeySignInRequest body, SignInManager<User> signIn, AvenvailDbContext db, ILoggerFactory logs)
    {
        PasskeyAssertionResult<User> assertion;
        try
        {
            assertion = await signIn.PerformPasskeyAssertionAsync(body.Credential.GetRawText());
        }
        catch (InvalidOperationException)
        {
            return PasskeyExpired();
        }
        if (!assertion.Succeeded)
        {
            logs.CreateLogger(typeof(TwoFactor)).LogInformation("Passkey sign-in failed: {Reason}", assertion.Failure?.Message);
            return PasskeyInvalid();
        }
        var user = assertion.User;
        if (!await signIn.CanSignInAsync(user))
        {
            return ApiProblems.Result(StatusCodes.Status401Unauthorized, "account_disabled", "This account is disabled. Ask your administrator.");
        }
        if (await signIn.UserManager.IsLockedOutAsync(user))
        {
            return ApiProblems.Result(StatusCodes.Status401Unauthorized, "locked_out", "Too many failed sign-in attempts. Try again in a few minutes.");
        }
        await signIn.UserManager.AddOrUpdatePasskeyAsync(user, assertion.Passkey);
        await signIn.SignInAsync(user, isPersistent: false, "passkey");
        await TouchAsync(db, user.Id);
        return Results.NoContent();
    }

    private static async Task<IResult> ListPasskeysAsync(ClaimsPrincipal principal, UserManager<User> users)
    {
        var user = await users.GetUserAsync(principal);
        if (user is null)
        {
            return Unauthorized();
        }
        var items = (await users.GetPasskeysAsync(user))
            .OrderBy(p => p.CreatedAt)
            .Select(Item)
            .ToList();
        return Results.Ok(new { items });
    }

    private static async Task<IResult> PasskeyCreationOptionsAsync(HttpContext ctx, ClaimsPrincipal principal, UserManager<User> users, SignInManager<User> signIn)
    {
        var user = await users.GetUserAsync(principal);
        if (user is null)
        {
            return Unauthorized();
        }
        if (await IdentityConfirmation.RequireAsync(ctx, user) is { } confirm)
        {
            return confirm;
        }
        if ((await users.GetPasskeysAsync(user)).Count >= MaxPasskeys)
        {
            return TooMany();
        }
        var entity = new PasskeyUserEntity { Id = user.Id.ToString(), Name = user.UserName!, DisplayName = user.UserName! };
        return Results.Content(await signIn.MakePasskeyCreationOptionsAsync(entity), "application/json");
    }

    private static async Task<IResult> AddPasskeyAsync(AddPasskeyRequest body, HttpContext ctx, ClaimsPrincipal principal, UserManager<User> users, SignInManager<User> signIn, AvenvailDbContext db, ILoggerFactory logs)
    {
        var user = await users.GetUserAsync(principal);
        if (user is null)
        {
            return Unauthorized();
        }
        if (await IdentityConfirmation.RequireAsync(ctx, user) is { } confirm)
        {
            return confirm;
        }
        if (ValidName(body.Name) is not { } name)
        {
            return NameInvalid();
        }
        if ((await users.GetPasskeysAsync(user)).Count >= MaxPasskeys)
        {
            return TooMany();
        }
        PasskeyAttestationResult attestation;
        try
        {
            attestation = await signIn.PerformPasskeyAttestationAsync(body.Credential.GetRawText());
        }
        catch (InvalidOperationException)
        {
            return PasskeyExpired();
        }
        if (!attestation.Succeeded || attestation.UserEntity.Id != user.Id.ToString())
        {
            logs.CreateLogger(typeof(TwoFactor)).LogInformation("Passkey registration failed: {Reason}", attestation.Failure?.Message);
            return ApiProblems.Result(StatusCodes.Status400BadRequest, "passkey_invalid", "The passkey couldn't be added. Try again.");
        }
        if (await users.FindByPasskeyIdAsync(attestation.Passkey.CredentialId) is not null)
        {
            return ApiProblems.Result(StatusCodes.Status409Conflict, "passkey_exists", "That passkey is already added.");
        }
        attestation.Passkey.Name = name;
        var result = await users.AddOrUpdatePasskeyAsync(user, attestation.Passkey);
        if (!result.Succeeded)
        {
            return ApiProblems.Result(StatusCodes.Status400BadRequest, "passkey_invalid", "The passkey couldn't be added. Try again.");
        }
        Audit.Add(db, user.Id, "user.passkey_added", user.Id, new { name });
        await db.SaveChangesAsync();
        return Results.Ok(Item(attestation.Passkey));
    }

    private static async Task<IResult> RenamePasskeyAsync(string id, RenamePasskeyRequest body, ClaimsPrincipal principal, UserManager<User> users)
    {
        var user = await users.GetUserAsync(principal);
        if (user is null)
        {
            return Unauthorized();
        }
        if (ValidName(body.Name) is not { } name)
        {
            return NameInvalid();
        }
        if (DecodeId(id) is not { } credentialId || await users.GetPasskeyAsync(user, credentialId) is not { } passkey)
        {
            return ApiProblems.NotFound();
        }
        passkey.Name = name;
        await users.AddOrUpdatePasskeyAsync(user, passkey);
        return Results.Ok(Item(passkey));
    }

    private static async Task<IResult> RemovePasskeyAsync(string id, ClaimsPrincipal principal, UserManager<User> users, AvenvailDbContext db)
    {
        var user = await users.GetUserAsync(principal);
        if (user is null)
        {
            return Unauthorized();
        }
        if (DecodeId(id) is not { } credentialId || await users.GetPasskeyAsync(user, credentialId) is not { } passkey)
        {
            return ApiProblems.NotFound();
        }
        await users.RemovePasskeyAsync(user, credentialId);
        Audit.Add(db, user.Id, "user.passkey_removed", user.Id, new { name = passkey.Name });
        await db.SaveChangesAsync();
        return Results.NoContent();
    }

    /// <summary>Turns off two-factor authentication and forgets the authenticator secret and recovery codes.</summary>
    public static async Task ClearAsync(UserManager<User> users, User user)
    {
        await users.SetTwoFactorEnabledAsync(user, false);
        await users.RemoveAuthenticationTokenAsync(user, "[AspNetUserStore]", "AuthenticatorKey");
        await users.RemoveAuthenticationTokenAsync(user, "[AspNetUserStore]", "RecoveryCodes");
    }

    /// <summary>Codes only protect password sign-in, so accounts without a usable password don't set them up.</summary>
    private static bool Available(User user, AvenvailOptions options) =>
        user.PasswordHash is not null && !options.Oidc.DisablePasswordLogin;

    internal static async Task<bool> CheckCodeAsync(UserManager<User> users, User user, string? code)
    {
        var normalized = Normalize(code);
        if (normalized.Length == 0)
        {
            return false;
        }
        if (await users.VerifyTwoFactorTokenAsync(user, users.Options.Tokens.AuthenticatorTokenProvider, normalized))
        {
            return true;
        }
        return (await users.RedeemTwoFactorRecoveryCodeAsync(user, NormalizeRecovery(code))).Succeeded;
    }

    private static string Normalize(string? code) => (code ?? "").Replace(" ", "").Replace("-", "").Trim();

    /// <summary>Recovery codes are stored as XXXXX-XXXXX; accept them without the dash or in lowercase too.</summary>
    private static string NormalizeRecovery(string? code)
    {
        var compact = (code ?? "").Replace(" ", "").Replace("-", "").Trim().ToUpperInvariant();
        return compact.Length == 10 ? $"{compact[..5]}-{compact[5..]}" : compact;
    }

    private static string FormatKey(string key) =>
        string.Join(' ', Enumerable.Range(0, (key.Length + 3) / 4).Select(i => key.Substring(i * 4, Math.Min(4, key.Length - (i * 4))))).ToLowerInvariant();

    private static string? ValidName(string? name)
    {
        var trimmed = name?.Trim() ?? "";
        return trimmed.Length is 0 or > MaxPasskeyNameLength ? null : trimmed;
    }

    private static byte[]? DecodeId(string id)
    {
        try
        {
            return WebEncoders.Base64UrlDecode(id);
        }
        catch (FormatException)
        {
            return null;
        }
    }

    private static PasskeyItem Item(UserPasskeyInfo p) =>
        new(WebEncoders.Base64UrlEncode(p.CredentialId), p.Name ?? "", p.CreatedAt, p.IsBackedUp);

    private static Task TouchAsync(AvenvailDbContext db, Guid id)
    {
        var now = DateTime.UtcNow;
        return db.Users.Where(u => u.Id == id).ExecuteUpdateAsync(u => u.SetProperty(x => x.LastSignInAt, now));
    }

    private static IResult Unauthorized() => ApiProblems.Result(StatusCodes.Status401Unauthorized, "unauthorized", "Sign in to continue.");

    private static IResult CodeInvalid() =>
        ApiProblems.Result(StatusCodes.Status400BadRequest, "two_factor_code_invalid", "That code isn't valid. Check your authenticator app and try again.");

    private static IResult NotAvailable() =>
        ApiProblems.Result(StatusCodes.Status409Conflict, "two_factor_unavailable", "Two-factor codes protect password sign-in. Set a password first.");

    private static IResult PasskeyInvalid() =>
        ApiProblems.Result(StatusCodes.Status401Unauthorized, "passkey_invalid", "That passkey couldn't sign you in. Try again or use your password.");

    private static IResult PasskeyExpired() =>
        ApiProblems.Result(StatusCodes.Status400BadRequest, "passkey_expired", "The passkey request expired. Try again.");

    private static IResult NameInvalid() =>
        ApiProblems.Result(StatusCodes.Status400BadRequest, "passkey_name_invalid", $"Passkey names must be 1 to {MaxPasskeyNameLength} characters.", new { maxLength = MaxPasskeyNameLength });

    private static IResult TooMany() =>
        ApiProblems.Result(StatusCodes.Status409Conflict, "passkey_limit", $"You can have up to {MaxPasskeys} passkeys. Remove one first.", new { max = MaxPasskeys });
}
