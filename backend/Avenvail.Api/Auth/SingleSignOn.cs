using System.Security.Claims;
using System.Text.Json;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.OpenIdConnect;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Microsoft.IdentityModel.Protocols.OpenIdConnect;
using Avenvail.Api.Common;
using Avenvail.Api.Configuration;
using Avenvail.Api.Data;
using Avenvail.Api.Security;

namespace Avenvail.Api.Auth;

/// <summary>
/// Single sign-on with one OpenID Connect provider (authorization code with PKCE). An Avenvail account is linked to the
/// provider's issuer and subject, never matched by email or user name. See docs/adr/0015-single-sign-on.md.
/// </summary>
public static class SingleSignOn
{
    public const string Scheme = "oidc";
    public const string CallbackPath = "/api/v1/auth/sso/callback";
    public const string AuthenticationMethod = "sso";

    private const string IssuerClaim = "avenvail:issuer";
    private const string IntentItem = "avenvail:intent";
    private const string UserItem = "avenvail:user";
    private const string SetupCookie = "avenvail_sso_setup";
    private const string SetupCookiePath = "/api/v1/auth/sso";
    private const string SetupProtectorPurpose = "Avenvail.SingleSignOn.Setup";
    private static readonly TimeSpan SetupCookieLifetime = TimeSpan.FromMinutes(10);

    private enum Intent
    {
        SignIn,
        Link,
        Setup,
        Confirm,
    }

    /// <param name="ProxyError">Why the sign-in proxy's header didn't sign this request in, such as proxy_not_linked.</param>
    public sealed record SignInOptions(bool PasswordLogin, SsoOption? Sso, string? ProxyError = null);

    public sealed record SsoOption(string Name);

    public sealed record SignInMethods(bool HasPassword, bool PasswordLogin, SsoMethod? Sso);

    public sealed record SsoMethod(string Name, bool Linked);

    public sealed record SetupRequest(string? Token, string? TimeZone = null);

    /// <summary>What an administrator needs to set up or check single sign-on. Never includes the client secret.</summary>
    public sealed record SsoConfiguration(bool Enabled, string CallbackUrl, string? DisplayName, string? Issuer);

    public static AuthenticationBuilder AddAvenvailSingleSignOn(this AuthenticationBuilder auth, AvenvailOptions avenvail)
    {
        var secure = avenvail.BaseUri.Scheme == "https" ? CookieSecurePolicy.Always : CookieSecurePolicy.SameAsRequest;
        auth.AddCookie(IdentityConstants.ExternalScheme, o =>
        {
            o.Cookie.Name = "avenvail_external";
            o.Cookie.HttpOnly = true;
            o.Cookie.SameSite = SameSiteMode.Lax;
            o.Cookie.SecurePolicy = secure;
            o.ExpireTimeSpan = TimeSpan.FromMinutes(10);
        });
        var oidc = avenvail.Oidc;
        if (!oidc.Enabled)
        {
            return auth;
        }
        return auth.AddOpenIdConnect(Scheme, oidc.DisplayName, o =>
        {
            o.SignInScheme = IdentityConstants.ExternalScheme;
            o.Authority = oidc.Authority;
            o.RequireHttpsMetadata = new Uri(oidc.Authority).Scheme == "https";
            o.ClientId = oidc.ClientId;
            if (oidc.ResolveClientSecret() is { Length: > 0 } secret)
            {
                o.ClientSecret = secret;
            }
            o.ResponseType = OpenIdConnectResponseType.Code;
            // Query mode keeps the callback a top-level GET, so Lax cookies and the CSRF check both hold.
            o.ResponseMode = OpenIdConnectResponseMode.Query;
            o.UsePkce = true;
            o.SaveTokens = false;
            o.MapInboundClaims = false;
            o.GetClaimsFromUserInfoEndpoint = true;
            o.CallbackPath = CallbackPath;
            o.Scope.Clear();
            foreach (var scope in oidc.ScopeList)
            {
                o.Scope.Add(scope);
            }
            o.ClaimActions.MapUniqueJsonKey("preferred_username", "preferred_username");
            o.ClaimActions.MapJsonKey(oidc.GroupsClaim, oidc.GroupsClaim);
            o.CorrelationCookie.SameSite = SameSiteMode.Lax;
            o.CorrelationCookie.SecurePolicy = secure;
            o.NonceCookie.SameSite = SameSiteMode.Lax;
            o.NonceCookie.SecurePolicy = secure;
            o.Events.OnRedirectToIdentityProvider = ctx =>
            {
                // Generated links come from the configured base URL, never the Host header.
                ctx.ProtocolMessage.RedirectUri = avenvail.Url(CallbackPath);
                return Task.CompletedTask;
            };
            o.Events.OnTokenValidated = ctx =>
            {
                if (ctx.Principal?.Identity is ClaimsIdentity identity && ctx.SecurityToken?.Issuer is { Length: > 0 } issuer)
                {
                    identity.AddClaim(new Claim(IssuerClaim, issuer));
                }
                return Task.CompletedTask;
            };
            o.Events.OnAccessDenied = ctx =>
            {
                ctx.Response.Redirect(ErrorPage(ctx.Properties, "sso_canceled"));
                ctx.HandleResponse();
                return Task.CompletedTask;
            };
            o.Events.OnRemoteFailure = ctx =>
            {
                ctx.HttpContext.RequestServices.GetRequiredService<ILoggerFactory>().CreateLogger(typeof(SingleSignOn))
                    .LogWarning(ctx.Failure, "Single sign-on failed at the callback.");
                ctx.Response.Redirect(ErrorPage(ctx.Properties, "sso_failed"));
                ctx.HandleResponse();
                return Task.CompletedTask;
            };
        });
    }

    public static void MapSingleSignOnEndpoints(this IEndpointRouteBuilder app)
    {
        var auth = app.MapGroup("/api/v1/auth");
        auth.MapGet("/options", (HttpContext ctx, IOptions<AvenvailOptions> options) =>
        {
            var oidc = options.Value.Oidc;
            return new SignInOptions(!options.Value.PasswordLoginDisabled, oidc.Enabled ? new SsoOption(oidc.DisplayName) : null, TrustedHeader.Problem(ctx));
        }).WithName("GetSignInOptions").WithSummary("List the sign-in options");
        auth.MapGet("/methods", MethodsAsync).RequireAuthorization(AuthPolicies.Session).WithName("GetSignInMethods").WithSummary("List your sign-in methods").Produces<SignInMethods>();
        auth.MapGet("/sso/configuration", Configuration).RequireAuthorization(AuthPolicies.Admin).WithName("GetSsoConfiguration").WithSummary("Get the single sign-on configuration").Produces<SsoConfiguration>();
        auth.MapGet("/sso/start", StartAsync).RequireRateLimiting(AuthEndpoints.LoginRateLimit).WithName("StartSso").WithSummary("Start single sign-on").Produces(StatusCodes.Status302Found);
        auth.MapGet("/sso/complete", CompleteAsync).WithName("CompleteSso").WithSummary("Finish single sign-on").Produces(StatusCodes.Status302Found);
        auth.MapDelete("/sso", UnlinkAsync).RequireAuthorization(AuthPolicies.Session).DisableAntiforgery().WithName("UnlinkSso").WithSummary("Unlink single sign-on").Produces(StatusCodes.Status204NoContent);
        app.MapPost("/api/v1/account-setup/sso", PrepareSetupAsync).RequireRateLimiting(AuthEndpoints.LoginRateLimit).DisableAntiforgery().WithName("PrepareAccountSetupSso").WithSummary("Prepare account setup with single sign-on").Produces(StatusCodes.Status204NoContent);
    }

    private static SsoConfiguration Configuration(IOptions<AvenvailOptions> options)
    {
        var oidc = options.Value.Oidc;
        var callback = options.Value.Url(CallbackPath);
        return oidc.Enabled ? new SsoConfiguration(true, callback, oidc.DisplayName, oidc.Authority) : new SsoConfiguration(false, callback, null, null);
    }

    private static async Task<IResult> MethodsAsync(ClaimsPrincipal principal, UserManager<User> users, IOptions<AvenvailOptions> options, AvenvailDbContext db, CancellationToken ct)
    {
        var id = Audit.ActorId(principal);
        var user = await db.Users.SingleAsync(u => u.Id == id, ct);
        var oidc = options.Value.Oidc;
        var linked = oidc.Enabled && await db.UserLogins.AnyAsync(l => l.UserId == id, ct);
        return Results.Ok(new SignInMethods(user.PasswordHash is not null, !options.Value.PasswordLoginDisabled, oidc.Enabled ? new SsoMethod(oidc.DisplayName, linked) : null));
    }

    private static async Task<IResult> StartAsync(string? intent, HttpContext ctx, IOptions<AvenvailOptions> options, UserAccounts accounts, UserManager<User> users, IDataProtectionProvider protection, CancellationToken ct)
    {
        if (!options.Value.Oidc.Enabled)
        {
            return NotConfigured();
        }
        var parsed = intent switch
        {
            "link" => Intent.Link,
            "setup" => Intent.Setup,
            "confirm" => Intent.Confirm,
            _ => Intent.SignIn,
        };
        var properties = new AuthenticationProperties { RedirectUri = "/api/v1/auth/sso/complete" };
        properties.Items[IntentItem] = parsed.ToString();
        switch (parsed)
        {
            case Intent.Link or Intent.Confirm:
                var session = await ctx.AuthenticateAsync(IdentityConstants.ApplicationScheme);
                if (!session.Succeeded || await users.GetUserAsync(session.Principal) is not { } current)
                {
                    return Results.Redirect(ErrorPage(Intent.SignIn, "unauthorized"));
                }
                if (parsed == Intent.Link && !IdentityConfirmation.IsRecent(ctx, current))
                {
                    return Results.Redirect(ErrorPage(Intent.Link, IdentityConfirmation.RequiredCode));
                }
                properties.Items[UserItem] = current.Id.ToString();
                break;
            case Intent.Setup:
                if (await SetupUserAsync(ctx, accounts, protection, ct) is null)
                {
                    return Results.Redirect(ErrorPage(Intent.Setup, "setup_link_invalid"));
                }
                break;
        }
        return Results.Challenge(properties, [Scheme]);
    }

    /// <summary>Remembers a setup link for the SSO round trip in a short-lived cookie, so the token never appears in a URL.</summary>
    private static async Task<IResult> PrepareSetupAsync(SetupRequest body, HttpContext ctx, UserAccounts accounts, IOptions<AvenvailOptions> options, IDataProtectionProvider protection, CancellationToken ct)
    {
        if (!options.Value.Oidc.Enabled)
        {
            return NotConfigured();
        }
        var token = body.Token ?? "";
        if (await accounts.FindBySetupTokenAsync(token, ct) is not { } user)
        {
            return ApiProblems.Result(StatusCodes.Status404NotFound, "setup_link_invalid", "This link has expired or was already used. Ask your administrator for a new one.");
        }
        var zone = user.LastSignInAt is null ? body.TimeZone : null;
        if (AuthEndpoints.ValidateTimeZone(zone) is { } invalid)
        {
            return invalid;
        }
        var payload = JsonSerializer.Serialize(new SetupRequest(token, zone));
        ctx.Response.Cookies.Append(SetupCookie, protection.CreateProtector(SetupProtectorPurpose).ToTimeLimitedDataProtector().Protect(payload, SetupCookieLifetime), new CookieOptions
        {
            HttpOnly = true,
            SameSite = SameSiteMode.Lax,
            Secure = options.Value.BaseUri.Scheme == "https",
            Path = SetupCookiePath,
            MaxAge = SetupCookieLifetime,
        });
        return Results.NoContent();
    }

    private static async Task<IResult> CompleteAsync(
        HttpContext ctx, UserManager<User> users, SignInManager<User> signIn, UserAccounts accounts, IDataProtectionProvider protection,
        IOptions<AvenvailOptions> options, AvenvailDbContext db, ILoggerFactory logs, CancellationToken ct)
    {
        var external = await ctx.AuthenticateAsync(IdentityConstants.ExternalScheme);
        await ctx.SignOutAsync(IdentityConstants.ExternalScheme);
        var oidc = options.Value.Oidc;
        if (!oidc.Enabled)
        {
            return NotConfigured();
        }
        if (!external.Succeeded || external.Properties?.Items.TryGetValue(IntentItem, out var intentValue) != true || !Enum.TryParse<Intent>(intentValue, out var intent))
        {
            return Results.Redirect(ErrorPage(Intent.SignIn, "sso_failed"));
        }
        var identity = external.Principal;
        var issuer = identity.FindFirstValue(IssuerClaim);
        var subject = identity.FindFirstValue("sub");
        if (string.IsNullOrEmpty(issuer) || string.IsNullOrEmpty(subject))
        {
            logs.CreateLogger(typeof(SingleSignOn)).LogWarning("Single sign-on response had no issuer or subject.");
            return Results.Redirect(ErrorPage(intent, "sso_failed"));
        }
        if (oidc.AllowedGroupList.Count > 0 && !identity.FindAll(oidc.GroupsClaim).Any(c => oidc.AllowedGroupList.Contains(c.Value, StringComparer.Ordinal)))
        {
            return Results.Redirect(ErrorPage(intent, "sso_group_denied"));
        }
        var login = new UserLoginInfo(issuer, subject, oidc.DisplayName);
        var linked = await users.FindByLoginAsync(issuer, subject);

        switch (intent)
        {
            case Intent.Link:
                {
                    var session = await ctx.AuthenticateAsync(IdentityConstants.ApplicationScheme);
                    if (!session.Succeeded || external.Properties!.GetString(UserItem) != Audit.ActorId(session.Principal).ToString())
                    {
                        return Results.Redirect(ErrorPage(Intent.SignIn, "unauthorized"));
                    }
                    var user = await users.GetUserAsync(session.Principal);
                    if (user is null)
                    {
                        return Results.Redirect(ErrorPage(Intent.SignIn, "unauthorized"));
                    }
                    if (linked is not null && linked.Id != user.Id)
                    {
                        return Results.Redirect(ErrorPage(intent, "sso_in_use"));
                    }
                    if (linked is null)
                    {
                        await ReplaceLoginAsync(db, user, login, ct);
                        Audit.Add(db, user.Id, "user.sso_linked", user.Id, new { provider = oidc.DisplayName });
                        await db.SaveChangesAsync(ct);
                    }
                    return Results.Redirect("/settings/security?sso=linked");
                }
            case Intent.Confirm:
                {
                    var session = await ctx.AuthenticateAsync(IdentityConstants.ApplicationScheme);
                    if (!session.Succeeded || external.Properties!.GetString(UserItem) != Audit.ActorId(session.Principal).ToString()
                        || await users.GetUserAsync(session.Principal) is not { } user)
                    {
                        return Results.Redirect(ErrorPage(Intent.SignIn, "unauthorized"));
                    }
                    if (linked?.Id != user.Id)
                    {
                        return Results.Redirect(ErrorPage(intent, "sso_wrong_account"));
                    }
                    await IdentityConfirmation.ConfirmedAsync(ctx, users, db, user, "sso");
                    return Results.Redirect("/settings/security?confirmed=sso");
                }
            case Intent.Setup:
                {
                    var setup = await SetupUserAsync(ctx, accounts, protection, ct);
                    ctx.Response.Cookies.Delete(SetupCookie, new CookieOptions { Path = SetupCookiePath });
                    if (setup is not { } invitation)
                    {
                        return Results.Redirect(ErrorPage(intent, "setup_link_invalid"));
                    }
                    var user = invitation.User;
                    if (linked is not null && linked.Id != user.Id)
                    {
                        return Results.Redirect(ErrorPage(intent, "sso_in_use"));
                    }
                    if (linked is null)
                    {
                        await ReplaceLoginAsync(db, user, login, ct);
                    }
                    await AccountSetupEndpoints.ApplyInitialTimeZoneAsync(user, invitation.TimeZone, db, ct);
                    user.SetupTokenHash = null;
                    user.SetupTokenExpiresAt = null;
                    await users.UpdateSecurityStampAsync(user);
                    await users.SetLockoutEndDateAsync(user, null);
                    Audit.Add(db, user.Id, "user.setup_completed", user.Id, new { via = "sso" });
                    await db.SaveChangesAsync(ct);
                    return await SignInAsync(user, signIn, db, ct);
                }
            default:
                {
                    var user = linked;
                    if (user is null)
                    {
                        if (!oidc.AutoCreateUsers)
                        {
                            return Results.Redirect(ErrorPage(intent, "sso_not_linked"));
                        }
                        user = await CreateUserAsync(identity, login, users, db, ct);
                        if (user is null)
                        {
                            return Results.Redirect(ErrorPage(intent, "sso_failed"));
                        }
                    }
                    return await SignInAsync(user, signIn, db, ct);
                }
        }
    }

    private static async Task<IResult> UnlinkAsync(ClaimsPrincipal principal, UserManager<User> users, IOptions<AvenvailOptions> options, AvenvailDbContext db, CancellationToken ct)
    {
        var user = await users.GetUserAsync(principal);
        if (user is null)
        {
            return ApiProblems.Result(StatusCodes.Status401Unauthorized, "unauthorized", "Sign in to continue.");
        }
        if (options.Value.PasswordLoginDisabled)
        {
            return ApiProblems.Result(StatusCodes.Status409Conflict, "password_login_disabled", "Password sign-in is turned off on this server, so single sign-on can't be removed.");
        }
        if (user.PasswordHash is null)
        {
            return ApiProblems.Result(StatusCodes.Status409Conflict, "sso_only_account", "Set a password first, so you can still sign in.");
        }
        var removed = await db.UserLogins.Where(l => l.UserId == user.Id).ExecuteDeleteAsync(ct);
        if (removed > 0)
        {
            Audit.Add(db, user.Id, "user.sso_unlinked", user.Id);
            await db.SaveChangesAsync(ct);
        }
        return Results.NoContent();
    }

    private static async Task<IResult> SignInAsync(User user, SignInManager<User> signIn, AvenvailDbContext db, CancellationToken ct)
    {
        if (!await signIn.CanSignInAsync(user))
        {
            return Results.Redirect(ErrorPage(Intent.SignIn, "account_disabled"));
        }
        if (await signIn.UserManager.IsLockedOutAsync(user))
        {
            return Results.Redirect(ErrorPage(Intent.SignIn, "locked_out"));
        }
        await signIn.SignInAsync(user, isPersistent: false, AuthenticationMethod);
        var now = DateTime.UtcNow;
        await db.Users.Where(u => u.Id == user.Id).ExecuteUpdateAsync(u => u.SetProperty(x => x.LastSignInAt, now), ct);
        return Results.Redirect("/");
    }

    /// <summary>One provider at a time: linking replaces a link to an earlier provider or subject.</summary>
    private static async Task ReplaceLoginAsync(AvenvailDbContext db, User user, UserLoginInfo login, CancellationToken ct)
    {
        await db.UserLogins.Where(l => l.UserId == user.Id).ExecuteDeleteAsync(ct);
        db.UserLogins.Add(new IdentityUserLogin<Guid>
        {
            UserId = user.Id,
            LoginProvider = login.LoginProvider,
            ProviderKey = login.ProviderKey,
            ProviderDisplayName = login.ProviderDisplayName,
        });
    }

    private static async Task<User?> CreateUserAsync(ClaimsPrincipal identity, UserLoginInfo login, UserManager<User> users, AvenvailDbContext db, CancellationToken ct)
    {
        var baseName = UserNameFrom(identity, users.Options.User.AllowedUserNameCharacters);
        for (var attempt = 1; attempt <= 20; attempt++)
        {
            var suffix = attempt == 1 ? "" : $"-{attempt}";
            var name = baseName[..Math.Min(baseName.Length, UserEndpoints.MaxUserNameLength - suffix.Length)] + suffix;
            if (await users.FindByNameAsync(name) is not null)
            {
                continue;
            }
            var user = new User { UserName = name, Role = UserRole.Member };
            var result = await users.CreateAsync(user);
            if (!result.Succeeded)
            {
                continue;
            }
            await users.AddLoginAsync(user, login);
            Audit.Add(db, null, "user.created", user.Id, new { userName = user.UserName, role = UserEndpoints.RoleName(user.Role), via = "sso" });
            await db.SaveChangesAsync(ct);
            return user;
        }
        return null;
    }

    internal static string UserNameFrom(ClaimsPrincipal identity, string? allowed)
    {
        var raw = identity.FindFirstValue("preferred_username")
            ?? identity.FindFirstValue("name")
            ?? identity.FindFirstValue("email")?.Split('@')[0]
            ?? "";
        var chars = raw.Trim().Select(c => allowed is null || allowed.Contains(c) ? c : '-').ToArray();
        var name = new string(chars).Trim('-', '.');
        return name.Length == 0 ? "user" : name[..Math.Min(name.Length, UserEndpoints.MaxUserNameLength)];
    }

    private static async Task<(User User, string? TimeZone)?> SetupUserAsync(HttpContext ctx, UserAccounts accounts, IDataProtectionProvider protection, CancellationToken ct)
    {
        if (!ctx.Request.Cookies.TryGetValue(SetupCookie, out var cookie))
        {
            return null;
        }
        try
        {
            var payload = protection.CreateProtector(SetupProtectorPurpose).ToTimeLimitedDataProtector().Unprotect(cookie);
            // Cookies issued before the upgrade contain just the token.
            var setup = payload.StartsWith('{') ? JsonSerializer.Deserialize<SetupRequest>(payload) : new SetupRequest(payload);
            return setup?.Token is { } token && await accounts.FindBySetupTokenAsync(token, ct) is { } user
                ? (user, setup.TimeZone)
                : null;
        }
        catch (System.Security.Cryptography.CryptographicException)
        {
            return null;
        }
    }

    private static string ErrorPage(AuthenticationProperties? properties, string code) =>
        ErrorPage(properties?.Items.TryGetValue(IntentItem, out var value) == true && Enum.TryParse<Intent>(value, out var intent) ? intent : Intent.SignIn, code);

    private static string ErrorPage(Intent intent, string code) =>
        (intent is Intent.Link or Intent.Confirm ? "/settings/security" : "/login") + "?sso_error=" + Uri.EscapeDataString(code);

    private static IResult NotConfigured() =>
        ApiProblems.Result(StatusCodes.Status404NotFound, "sso_not_configured", "Single sign-on is not set up on this server.");
}
