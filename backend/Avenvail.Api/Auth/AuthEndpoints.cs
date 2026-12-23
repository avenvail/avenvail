using System.Security.Claims;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Avenvail.Api.ApiDocs;
using Avenvail.Api.Common;
using Avenvail.Api.Configuration;
using Avenvail.Api.Data;
using Avenvail.Api.Live;
using Avenvail.Api.Security;

namespace Avenvail.Api.Auth;

public static class AuthEndpoints
{
    public const string LoginRateLimit = "login";

    public sealed record LoginRequest(string UserName, string Password);

    /// <param name="RevokeTokens">Also revoke all of your API tokens.</param>
    public sealed record ChangePasswordRequest(string? CurrentPassword, string NewPassword, bool RevokeTokens = false);

    public sealed record SetupRequest(string BootstrapSecret, string UserName, string Password, string? TimeZone = null);

    public sealed record SetupStatus(bool Required);

    public sealed record Me(Guid Id, string Name, [property: ApiValues(typeof(UserRole))] string Role, string? TimeZone, string DefaultTimeZone, bool TimeZoneNoticePending);

    public sealed record TimeZoneList(IReadOnlyList<TimeZoneItem> Items, string DefaultTimeZone, [property: ApiValues("server", "fallback")] string DefaultTimeZoneSource);

    public sealed record TimeZoneItem(string Id, int OffsetMinutes);

    /// <param name="OnlyIfUnset">Only apply a first choice while the time zone notice is pending.</param>
    public sealed record SetTimeZoneRequest(string? TimeZone, bool OnlyIfUnset = false);

    public sealed record LoginResult(bool TwoFactorRequired);

    /// <param name="RedirectUrl">Where to go next, such as the sign-in proxy's logout page.</param>
    public sealed record LogoutResult(string? RedirectUrl);

    public static void MapAuthEndpoints(this IEndpointRouteBuilder app)
    {
        var auth = app.MapGroup("/api/v1/auth");
        auth.MapPost("/login", LoginAsync).RequireRateLimiting(LoginRateLimit).DisableAntiforgery().WithName("Login").WithSummary("Sign in with a password").Produces<LoginResult>().Produces(StatusCodes.Status204NoContent);
        auth.MapPost("/logout", async (SignInManager<User> signIn, ClaimsPrincipal user, LiveEvents live, HttpContext ctx, IOptions<AvenvailOptions> options) =>
        {
            await signIn.SignOutAsync();
            IdentityConfirmation.Clear(ctx);
            if (Guid.TryParse(user.FindFirstValue(ClaimTypes.NameIdentifier), out var userId)
                && user.FindFirstValue(signIn.Options.ClaimsIdentity.SecurityStampClaimType) is not null)
            {
                live.EndSessions(userId, onlySession: true, user.FindFirstValue(LiveEndpoints.SessionClaim));
            }
            var proxy = options.Value.TrustedHeader;
            return proxy.Enabled && proxy.LogoutUrl.Length > 0 ? Results.Ok(new LogoutResult(proxy.LogoutUrl)) : Results.NoContent();
        }).DisableAntiforgery().WithName("Logout").WithSummary("Sign out").Produces<LogoutResult>().Produces(StatusCodes.Status204NoContent);
        auth.MapGet("/me", MeAsync).RequireAuthorization().WithName("GetMe").WithSummary("Get the current user");
        app.MapGet("/api/v1/time-zones", TimeZones).WithName("ListTimeZones").WithSummary("List supported IANA time zones and their current UTC offsets in minutes");
        app.MapPut("/api/v1/account/time-zone", SetTimeZoneAsync).RequireAuthorization(AuthPolicies.Session).DisableAntiforgery()
            .WithName("SetTimeZone").WithSummary("Set your time zone or clear it to use the server default").Produces(StatusCodes.Status204NoContent);
        auth.MapPost("/password", ChangePasswordAsync)
            .RequireAuthorization(AuthPolicies.Session)
            .RequireRateLimiting(LoginRateLimit)
            .DisableAntiforgery()
            .WithName("ChangePassword").WithSummary("Change your password")
            .Produces(StatusCodes.Status204NoContent);

        var setup = app.MapGroup("/api/v1/setup");
        setup.MapGet("", (Bootstrap bootstrap) => new SetupStatus(bootstrap.Required)).WithName("GetSetupStatus").WithSummary("Check whether first-run setup is needed");
        setup.MapPost("", SetupAsync).RequireRateLimiting(LoginRateLimit).DisableAntiforgery().WithName("CompleteSetup").WithSummary("Complete first-run setup").Produces(StatusCodes.Status204NoContent);
    }

    private const string TimeZoneNoticeKey = "timeZoneNoticeDismissed";

    private static async Task<Me> MeAsync(ClaimsPrincipal user, AvenvailDbContext db, TimeZoneResolver zones, CancellationToken ct)
    {
        var id = Audit.ActorId(user);
        var account = await db.Users.Where(u => u.Id == id).Select(u => new
        {
            u.TimeZone,
            NoticePending = u.TimeZone == null && !db.UserPreferences.Any(p => p.UserId == u.Id && p.Key == TimeZoneNoticeKey)
        }).SingleAsync(ct);
        return new Me(id, user.Identity!.Name ?? "", UserEndpoints.RoleName(AuthPolicies.IsAdmin(user) ? UserRole.Admin : UserRole.Member), account.TimeZone, zones.Server.Id, account.NoticePending);
    }

    private static TimeZoneList TimeZones(TimeZoneResolver zones)
    {
        var now = DateTimeOffset.UtcNow;
        return new(TimeZoneResolver.PickerZones
            .Select(z => new TimeZoneItem(z.Id, (int)z.GetUtcOffset(now).TotalMinutes)).ToList(), zones.Server.Id, zones.Server.Source);
    }

    internal static IResult? ValidateTimeZone(string? zone) =>
        !string.IsNullOrEmpty(zone) && !TimeZoneResolver.IsSupported(zone)
            ? ApiProblems.Result(StatusCodes.Status400BadRequest, "time_zone_invalid", "Choose a supported IANA time zone, such as America/Chicago.")
            : null;

    // An explicit choice of the server default looks like an upgraded account until we record it.
    internal static async Task RememberDefaultAsync(AvenvailDbContext db, Guid id, CancellationToken ct)
    {
        if (!await db.UserPreferences.AnyAsync(p => p.UserId == id && p.Key == TimeZoneNoticeKey, ct))
        {
            db.UserPreferences.Add(new UserPreference { UserId = id, Key = TimeZoneNoticeKey, Value = "true" });
        }
    }

    private static async Task<IResult> SetTimeZoneAsync(SetTimeZoneRequest request, ClaimsPrincipal user, AvenvailDbContext db, CancellationToken ct)
    {
        if (ValidateTimeZone(request.TimeZone) is { } invalid)
        {
            return invalid;
        }
        var id = Audit.ActorId(user);
        var zone = string.IsNullOrEmpty(request.TimeZone) ? null : request.TimeZone;
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        var account = db.Users.Where(u => u.Id == id);
        if (request.OnlyIfUnset)
        {
            account = account.Where(u => u.TimeZone == null && !db.UserPreferences.Any(p => p.UserId == u.Id && p.Key == TimeZoneNoticeKey));
        }
        if (await account.ExecuteUpdateAsync(u => u.SetProperty(x => x.TimeZone, zone), ct) == 0)
        {
            return ApiProblems.Result(StatusCodes.Status409Conflict, "time_zone_already_set", "Your time zone preference has already been saved.");
        }
        if (zone is null)
        {
            await RememberDefaultAsync(db, id, ct);
            await db.SaveChangesAsync(ct);
        }
        await tx.CommitAsync(ct);
        return Results.NoContent();
    }

    private static readonly Lazy<string> UnusedPasswordHash = new(() => new PasswordHasher<User>().HashPassword(new User(), SecretTokens.Generate()));

    /// <summary>
    /// Unknown, passwordless, locked and disabled accounts all get the answer and roughly the timing of a wrong password,
    /// so sign-in doesn't tell whether a user name exists. An account without a password is never locked from here.
    /// </summary>
    private static async Task<IResult> LoginAsync(LoginRequest request, SignInManager<User> signIn, AvenvailDbContext db, IOptions<AvenvailOptions> options)
    {
        if (options.Value.PasswordLoginDisabled)
        {
            return PasswordLoginDisabled();
        }
        var users = signIn.UserManager;
        var password = request.Password ?? "";
        var user = await users.FindByNameAsync(request.UserName ?? "");
        if (user?.PasswordHash is null || !await signIn.CanSignInAsync(user) || await users.IsLockedOutAsync(user))
        {
            users.PasswordHasher.VerifyHashedPassword(user ?? new User(), UnusedPasswordHash.Value, password);
            return InvalidCredentials();
        }
        var result = await signIn.PasswordSignInAsync(user, password, isPersistent: false, lockoutOnFailure: true);
        if (result.RequiresTwoFactor)
        {
            return Results.Ok(new LoginResult(TwoFactorRequired: true));
        }
        if (!result.Succeeded)
        {
            return InvalidCredentials();
        }
        var now = DateTime.UtcNow;
        await db.Users.Where(u => u.Id == user.Id)
            .ExecuteUpdateAsync(u => u.SetProperty(x => x.LastSignInAt, now));
        return Results.NoContent();
    }

    private static IResult InvalidCredentials() =>
        ApiProblems.Result(StatusCodes.Status401Unauthorized, "invalid_credentials",
            "Incorrect user name or password. After several failed attempts, wait a few minutes before trying again.");

    /// <summary>
    /// Changes the password, or sets a first one for an account that signs in with single sign-on only. Setting a first
    /// one, or changing it with two-factor on, needs a recent confirmation.
    /// </summary>
    private static async Task<IResult> ChangePasswordAsync(ChangePasswordRequest request, HttpContext ctx, ClaimsPrincipal principal, UserManager<User> users, SignInManager<User> signIn, AvenvailDbContext db, IOptions<AvenvailOptions> options, CancellationToken ct)
    {
        var user = await users.GetUserAsync(principal);
        if (user is null)
        {
            return ApiProblems.Result(StatusCodes.Status401Unauthorized, "unauthorized", "Sign in to continue.");
        }
        if (options.Value.PasswordLoginDisabled)
        {
            return PasswordLoginDisabled();
        }
        if ((user.PasswordHash is null || user.TwoFactorEnabled) && await IdentityConfirmation.RequireAsync(ctx, user) is { } confirm)
        {
            return confirm;
        }
        if (user.PasswordHash is not null)
        {
            var check = await signIn.CheckPasswordSignInAsync(user, request.CurrentPassword ?? "", lockoutOnFailure: true);
            if (check.IsLockedOut)
            {
                return IdentityConfirmation.LockedOut();
            }
            if (!check.Succeeded)
            {
                return ApiProblems.Result(StatusCodes.Status400BadRequest, "current_password_incorrect", "The current password is incorrect.");
            }
        }
        await using var tx = request.RevokeTokens ? await db.Database.BeginTransactionAsync(ct) : null;
        var result = user.PasswordHash is null
            ? await users.AddPasswordAsync(user, request.NewPassword ?? "")
            : await users.ChangePasswordAsync(user, request.CurrentPassword ?? "", request.NewPassword ?? "");
        if (!result.Succeeded)
        {
            return IdentityRejected(result, users.Options);
        }
        if (tx is not null)
        {
            var revoked = await UserAccounts.RevokeTokensAsync(db, user.Id, ct);
            Audit.Add(db, user.Id, "user.tokens_revoked", user.Id, new { count = revoked, via = "password_change" });
            await db.SaveChangesAsync(ct);
            await tx.CommitAsync(ct);
        }
        await signIn.RefreshSignInAsync(user);
        return Results.NoContent();
    }

    private static async Task<IResult> SetupAsync(SetupRequest request, Bootstrap bootstrap, AvenvailDbContext db, UserManager<User> users, SignInManager<User> signIn, CancellationToken ct)
    {
        await bootstrap.Gate.WaitAsync(ct);
        try
        {
            if (!bootstrap.Required || await db.Users.AnyAsync(ct))
            {
                return ApiProblems.Result(StatusCodes.Status409Conflict, "setup_complete", "Setup has already been completed. Sign in instead.");
            }
            if (!bootstrap.Matches(request.BootstrapSecret ?? ""))
            {
                return ApiProblems.Result(StatusCodes.Status401Unauthorized, "invalid_bootstrap_secret", "The bootstrap secret is incorrect.");
            }

            var name = request.UserName?.Trim() ?? "";
            if (name.Length > UserEndpoints.MaxUserNameLength)
            {
                return ApiProblems.Result(StatusCodes.Status400BadRequest, "user_name_invalid",
                    $"User names must be 1 to {UserEndpoints.MaxUserNameLength} characters.", new { maxLength = UserEndpoints.MaxUserNameLength });
            }
            if (ValidateTimeZone(request.TimeZone) is { } invalid)
            {
                return invalid;
            }
            var user = new User
            {
                UserName = name,
                Role = UserRole.Admin,
                LastSignInAt = DateTime.UtcNow,
                TimeZone = string.IsNullOrEmpty(request.TimeZone) ? null : request.TimeZone
            };
            var result = await users.CreateAsync(user, request.Password ?? "");
            if (!result.Succeeded)
            {
                return IdentityRejected(result, users.Options);
            }
            bootstrap.Complete();
            if (user.TimeZone is null)
            {
                await RememberDefaultAsync(db, user.Id, ct);
            }
            Audit.Add(db, user.Id, "user.created", user.Id, new { userName = user.UserName, role = UserEndpoints.RoleName(user.Role), via = "setup" });
            await db.SaveChangesAsync(ct);
            await signIn.SignInAsync(user, isPersistent: false);
            return Results.NoContent();
        }
        finally
        {
            bootstrap.Gate.Release();
        }
    }

    internal static IResult PasswordLoginDisabled() =>
        ApiProblems.Result(StatusCodes.Status403Forbidden, "password_login_disabled", "Password sign-in is turned off on this server. Sign in another way.");

    internal static IResult IdentityRejected(IdentityResult result, IdentityOptions options)
    {
        var detail = string.Join(" ", result.Errors.Select(e => e.Description));
        var codes = result.Errors.Select(e => e.Code).ToHashSet();
        if (codes.Contains(nameof(IdentityErrorDescriber.PasswordTooShort)))
        {
            return ApiProblems.Result(StatusCodes.Status400BadRequest, "password_too_short", detail, new { minLength = options.Password.RequiredLength });
        }
        if (codes.Contains(nameof(IdentityErrorDescriber.DuplicateUserName)))
        {
            return ApiProblems.Result(StatusCodes.Status400BadRequest, "user_name_taken", detail);
        }
        if (codes.Contains(nameof(IdentityErrorDescriber.InvalidUserName)))
        {
            return ApiProblems.Result(StatusCodes.Status400BadRequest, "user_name_invalid", detail);
        }
        return ApiProblems.Result(StatusCodes.Status400BadRequest, "validation_failed", detail);
    }
}
