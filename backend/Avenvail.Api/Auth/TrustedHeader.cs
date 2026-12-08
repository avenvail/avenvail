using System.Net;
using System.Security.Claims;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Primitives;
using Avenvail.Api.Common;
using Avenvail.Api.Configuration;
using Avenvail.Api.Data;
using Avenvail.Api.Security;

namespace Avenvail.Api.Auth;

/// <summary>
/// Sign-in by a trusted reverse proxy that puts the user name in a header. The header only counts when the TCP
/// connection comes from a configured proxy address, read before ASP.NET Core's forwarded-headers handling can
/// rewrite it. A matching request starts an ordinary session, so CSRF checks, identity confirmation and live
/// updates work as for any other sign-in. See docs/adr/0019-trusted-header-sign-in.md.
/// </summary>
public static class TrustedHeader
{
    public const string AuthenticationMethod = "proxy";

    private const string PeerItem = "avenvail:peer";
    private const string ProblemItem = "avenvail:proxy-problem";

    /// <summary>What an administrator needs to set up or check proxy sign-in, plus what this request looked like.</summary>
    /// <param name="FromTrustedProxy">Whether this request came from one of the trusted proxy addresses.</param>
    /// <param name="PeerAddress">The address this request's connection came from.</param>
    /// <param name="HeaderUser">The user name this request's proxy sent, when it came from a trusted proxy.</param>
    public sealed record ProxyConfiguration(
        bool Enabled, bool FromTrustedProxy, string? PeerAddress, string? HeaderUser,
        string UserHeader, string? GroupsHeader, IReadOnlyList<string> TrustedProxies,
        bool AutoCreateUsers, IReadOnlyList<string> AllowedGroups, IReadOnlyList<string> AdminGroups,
        string? LogoutUrl, bool DisablePasswordLogin);

    /// <summary>Remembers the connection's own address before any forwarded-headers middleware replaces it.</summary>
    public static void AddTrustedHeaderPeerAddress(this IServiceCollection services) =>
        services.Insert(0, ServiceDescriptor.Transient<IStartupFilter, PeerAddressStartupFilter>());

    public static void MapTrustedHeaderEndpoints(this IEndpointRouteBuilder app)
    {
        app.MapGet("/api/v1/auth/trusted-header/configuration", Configuration).RequireAuthorization(AuthPolicies.Admin)
            .WithName("GetTrustedHeaderConfiguration").WithSummary("Get the proxy sign-in configuration").Produces<ProxyConfiguration>();
        app.MapPost("/api/v1/account/confirm-identity/proxy", ConfirmAsync).RequireAuthorization(AuthPolicies.Session).DisableAntiforgery()
            .WithName("ConfirmIdentityWithProxy").WithSummary("Confirm your identity with your sign-in proxy").Produces(StatusCodes.Status204NoContent);
    }

    public static IPAddress? PeerAddress(HttpContext ctx) =>
        ctx.Items.TryGetValue(PeerItem, out var value) ? value as IPAddress : ctx.Connection.RemoteIpAddress;

    /// <summary>The user name in this request's header, or null unless it came from a trusted proxy with exactly one value.</summary>
    public static string? HeaderUser(HttpContext ctx, TrustedHeaderOptions options) =>
        options.Enabled && options.IsTrusted(PeerAddress(ctx)) && SingleValue(ctx.Request.Headers[options.UserHeader]) is { } user ? user : null;

    /// <summary>Why the proxy's header didn't sign this request in, for the sign-in page.</summary>
    public static string? Problem(HttpContext ctx) => ctx.Items.TryGetValue(ProblemItem, out var value) ? value as string : null;

    internal static void SetProblem(HttpContext ctx, string code) => ctx.Items[ProblemItem] = code;

    internal static string? SingleValue(StringValues values) =>
        values.Count == 1 && values[0]?.Trim() is { Length: > 0 } value && !value.Contains(',') ? value : null;

    internal static IReadOnlyList<string> Groups(StringValues values) =>
        [.. values.SelectMany(v => (v ?? "").Split([',', '|'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))];

    private static ProxyConfiguration Configuration(HttpContext ctx, IOptions<AvenvailOptions> options)
    {
        var o = options.Value.TrustedHeader;
        var peer = PeerAddress(ctx);
        var trusted = o.Enabled && o.IsTrusted(peer);
        var peerText = peer is { IsIPv4MappedToIPv6: true } ? peer.MapToIPv4().ToString() : peer?.ToString();
        var groupsUsed = o.AllowedGroupList.Count > 0 || o.AdminGroupList.Count > 0;
        return new ProxyConfiguration(
            o.Enabled, trusted, peerText, trusted ? HeaderUser(ctx, o) : null,
            o.UserHeader, groupsUsed ? o.GroupsHeader : null, o.TrustedProxyList,
            o.AutoCreateUsers, o.AllowedGroupList, o.AdminGroupList,
            o.LogoutUrl.Length > 0 ? o.LogoutUrl : null, o.DisablePasswordLogin);
    }

    private static async Task<IResult> ConfirmAsync(HttpContext ctx, ClaimsPrincipal principal, UserManager<User> users, AvenvailDbContext db, IOptions<AvenvailOptions> options)
    {
        if (await users.GetUserAsync(principal) is not { } user)
        {
            return ApiProblems.Result(StatusCodes.Status401Unauthorized, "unauthorized", "Sign in to continue.");
        }
        if (!SameUser(users, HeaderUser(ctx, options.Value.TrustedHeader), user.UserName))
        {
            return ApiProblems.Result(StatusCodes.Status409Conflict, "proxy_confirmation_unavailable", "This request didn't come through your sign-in proxy. Confirm another way.");
        }
        return await IdentityConfirmation.ConfirmedAsync(ctx, users, db, user, AuthenticationMethod);
    }

    internal static bool SameUser(UserManager<User> users, string? a, string? b) =>
        a is not null && b is not null && users.NormalizeName(a) == users.NormalizeName(b);

    private sealed class PeerAddressStartupFilter : IStartupFilter
    {
        public Action<IApplicationBuilder> Configure(Action<IApplicationBuilder> next) => app =>
        {
            app.Use((ctx, nextMiddleware) =>
            {
                ctx.Items[PeerItem] = ctx.Connection.RemoteIpAddress;
                return nextMiddleware(ctx);
            });
            next(app);
        };
    }
}

/// <summary>
/// Signs API requests in from the trusted proxy's header: starts a session for the named user, replaces a session
/// that belongs to someone else, and ends it when the proxy names someone who may not sign in. Requests with a
/// bearer token, webhooks and requests without the header are left alone.
/// </summary>
public sealed class TrustedHeaderSignIn(RequestDelegate next, IOptions<AvenvailOptions> options, ILogger<TrustedHeaderSignIn> log)
{
    private static long s_lastUntrustedLog;

    public async Task InvokeAsync(HttpContext ctx)
    {
        var o = options.Value.TrustedHeader;
        if (o.Enabled && Applies(ctx.Request) && !ctx.RequestServices.GetRequiredService<Bootstrap>().Required)
        {
            if (!await SignInAsync(ctx, o))
            {
                await AccountBinding.WriteChangedAsync(ctx);
                return;
            }
        }
        await next(ctx);
    }

    private static bool Applies(HttpRequest request) =>
        request.Path.StartsWithSegments("/api") &&
        !request.Path.StartsWithSegments(Workflows.WebhookEndpoints.Path) &&
        !request.Headers.Authorization.ToString().StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase);

    /// <summary>False when an unsafe request arrived while the proxy switched the browser to another user, so it must not run.</summary>
    private async Task<bool> SignInAsync(HttpContext ctx, TrustedHeaderOptions o)
    {
        var values = ctx.Request.Headers[o.UserHeader];
        var trusted = o.IsTrusted(TrustedHeader.PeerAddress(ctx));
        // Group membership can only be checked while a trusted proxy vouches for the person, so a proxy session needs that.
        var mustVouch = o.AllowedGroupList.Count > 0 && AuthPolicies.IsSession(ctx.User) && ctx.User.FindFirstValue(ClaimTypes.AuthenticationMethod) == TrustedHeader.AuthenticationMethod;
        if (values.Count == 0)
        {
            if (mustVouch)
            {
                await DenyAsync(ctx, "proxy_session_expired");
            }
            return true;
        }
        if (!trusted)
        {
            LogUntrusted(TrustedHeader.PeerAddress(ctx));
            if (mustVouch)
            {
                await DenyAsync(ctx, "proxy_untrusted");
            }
            else
            {
                TrustedHeader.SetProblem(ctx, "proxy_untrusted");
            }
            return true;
        }
        if (TrustedHeader.SingleValue(values) is not { } name)
        {
            await DenyAsync(ctx, "proxy_user_invalid");
            return true;
        }
        var groups = TrustedHeader.Groups(ctx.Request.Headers[o.GroupsHeader]);
        if (o.AllowedGroupList.Count > 0 && !groups.Any(g => o.AllowedGroupList.Contains(g, StringComparer.Ordinal)))
        {
            await DenyAsync(ctx, "proxy_group_denied");
            return true;
        }
        UserRole? role = o.AdminGroupList.Count == 0 ? null
            : groups.Any(g => o.AdminGroupList.Contains(g, StringComparer.Ordinal)) ? UserRole.Admin : UserRole.Member;

        var services = ctx.RequestServices;
        var users = services.GetRequiredService<UserManager<User>>();
        var session = AuthPolicies.IsSession(ctx.User);
        if (session && TrustedHeader.SameUser(users, ctx.User.Identity?.Name, name) && (role is null || ctx.User.IsInRole(role.Value.ToString())))
        {
            return true;
        }
        Guid? previous = session ? Audit.ActorId(ctx.User) : null;

        var db = services.GetRequiredService<AvenvailDbContext>();
        var user = await users.FindByNameAsync(name);
        if (user is null)
        {
            if (!o.AutoCreateUsers)
            {
                await DenyAsync(ctx, "proxy_not_linked");
                return true;
            }
            user = await CreateAsync(users, db, name, role ?? UserRole.Member, ctx.RequestAborted);
            if (user is null)
            {
                await DenyAsync(ctx, "proxy_user_invalid");
                return true;
            }
        }
        else if (role is { } wanted && wanted != user.Role && await ChangeRoleAsync(db, user, wanted, ctx.RequestAborted) && previous == user.Id)
        {
            // The cookie is renewed with the new role on the next request, keeping this session's id.
            ctx.User = await SessionValidation.RefreshAsync(services.GetRequiredService<SignInManager<User>>(), user, ctx.User);
            return true;
        }

        if (previous == user.Id)
        {
            return true;
        }
        var signIn = services.GetRequiredService<SignInManager<User>>();
        if (!await signIn.CanSignInAsync(user))
        {
            await DenyAsync(ctx, "account_disabled");
            return true;
        }
        if (await users.IsLockedOutAsync(user))
        {
            await DenyAsync(ctx, "locked_out");
            return true;
        }
        var switching = previous is { } old && old != user.Id;
        if (switching)
        {
            EndLiveSession(ctx);
        }
        await signIn.SignInAsync(user, isPersistent: false, TrustedHeader.AuthenticationMethod);
        var now = DateTime.UtcNow;
        await db.Users.Where(u => u.Id == user.Id).ExecuteUpdateAsync(u => u.SetProperty(x => x.LastSignInAt, now), ctx.RequestAborted);
        return !switching || HttpMethods.IsGet(ctx.Request.Method) || HttpMethods.IsHead(ctx.Request.Method) || HttpMethods.IsOptions(ctx.Request.Method);
    }

    private static void EndLiveSession(HttpContext ctx)
    {
        if (Guid.TryParse(ctx.User.FindFirstValue(ClaimTypes.NameIdentifier), out var userId))
        {
            ctx.RequestServices.GetRequiredService<Live.LiveEvents>().EndSessions(userId, onlySession: true, ctx.User.FindFirstValue(Live.LiveEndpoints.SessionClaim));
        }
    }

    /// <summary>The proxy speaks for whoever is at the browser, so a session for anyone else ends.</summary>
    private static async Task DenyAsync(HttpContext ctx, string code)
    {
        TrustedHeader.SetProblem(ctx, code);
        if (AuthPolicies.IsSession(ctx.User))
        {
            EndLiveSession(ctx);
            await ctx.SignOutAsync(IdentityConstants.ApplicationScheme);
            IdentityConfirmation.Clear(ctx);
            ctx.User = new ClaimsPrincipal(new ClaimsIdentity());
        }
    }

    private async Task<User?> CreateAsync(UserManager<User> users, AvenvailDbContext db, string name, UserRole role, CancellationToken ct)
    {
        if (name.Length > UserEndpoints.MaxUserNameLength)
        {
            log.LogWarning("The sign-in proxy sent a user name longer than {Max} characters, so no account was created.", UserEndpoints.MaxUserNameLength);
            return null;
        }
        var user = new User { UserName = name, Role = role };
        IdentityResult result;
        try
        {
            result = await users.CreateAsync(user);
        }
        catch (DbUpdateException)
        {
            db.Entry(user).State = EntityState.Detached;
            result = IdentityResult.Failed();
        }
        if (!result.Succeeded)
        {
            // Another request from the same page load may have created it first.
            if (await users.FindByNameAsync(name) is { } existing)
            {
                return existing;
            }
            log.LogWarning("Couldn't create an account for the user name the sign-in proxy sent: {Errors}", string.Join(" ", result.Errors.Select(e => e.Description)));
            return null;
        }
        Audit.Add(db, null, "user.created", user.Id, new { userName = user.UserName, role = UserEndpoints.RoleName(role), via = "proxy" });
        await db.SaveChangesAsync(ct);
        return user;
    }

    /// <summary>In one write transaction, like Settings › Users, so concurrent demotions can't remove every administrator.</summary>
    private async Task<bool> ChangeRoleAsync(AvenvailDbContext db, User user, UserRole role, CancellationToken ct)
    {
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        await db.Entry(user).ReloadAsync(ct);
        if (user.Role == role)
        {
            return true;
        }
        if (user.Role == UserRole.Admin && !await db.Users.AnyAsync(u => u.Id != user.Id && u.Role == UserRole.Admin && u.DisabledAt == null && u.DeletedAt == null, ct))
        {
            log.LogWarning("{User} is no longer in an admin group, but stays an administrator because they are the last one.", user.UserName);
            return false;
        }
        Audit.Add(db, null, "user.role_changed", user.Id, new { from = UserEndpoints.RoleName(user.Role), to = UserEndpoints.RoleName(role), via = "proxy" });
        user.Role = role;
        await db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);
        return true;
    }

    private void LogUntrusted(IPAddress? peer)
    {
        var now = Environment.TickCount64;
        var last = Interlocked.Read(ref s_lastUntrustedLog);
        if ((last != 0 && now - last < 60_000) || Interlocked.CompareExchange(ref s_lastUntrustedLog, now, last) != last)
        {
            return;
        }
        log.LogWarning("Ignored the sign-in header on a request from {Peer}, which is not in Avenvail:TrustedHeader:TrustedProxies.", peer?.ToString() ?? "an unknown address");
    }
}
