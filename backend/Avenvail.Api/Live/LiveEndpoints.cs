using System.Net.ServerSentEvents;
using System.Runtime.CompilerServices;
using System.Security.Claims;
using System.Threading.RateLimiting;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Avenvail.Api.ApiDocs;
using Avenvail.Api.Common;
using Avenvail.Api.Configuration;
using Avenvail.Api.Data;
using Avenvail.Api.Security;

namespace Avenvail.Api.Live;

/// <summary>
/// <c>GET /api/v1/events</c>: an experimental stream of invalidation hints for the signed-in browser session. It carries
/// ids, never content, has no event ids and no replay; clients re-fetch through the API after every (re)connect.
/// </summary>
public static class LiveEndpoints
{
    public const string ConnectRateLimit = "live-connect";

    /// <summary>A claim naming the sign-in, so signing out ends only that session's streams.</summary>
    public const string SessionClaim = "avenvail:sid";

    public static IServiceCollection AddLiveUpdates(this IServiceCollection services)
    {
        services.AddSingleton<LiveEvents>();
        services.AddSingleton<LiveInterceptor>();
        return services;
    }

    public static void AddLiveRateLimit(this RateLimiterOptions o, LiveOptions live) =>
        o.AddPolicy(ConnectRateLimit, ctx => RateLimitPartition.GetFixedWindowLimiter(
            ctx.User.FindFirstValue(ClaimTypes.NameIdentifier) ?? ctx.Connection.RemoteIpAddress?.ToString() ?? "unknown",
            _ => new FixedWindowRateLimiterOptions { PermitLimit = live.ConnectsPerMinute, Window = TimeSpan.FromMinutes(1) }));

    public static void MapLiveEndpoints(this IEndpointRouteBuilder app) =>
        app.MapGet("/api/v1/events", OpenAsync)
            .RequireAuthorization(AuthPolicies.Session)
            .RequireRateLimiting(ConnectRateLimit)
            .WithName("StreamEvents").WithSummary("Stream live update hints")
            .Experimental()
            .ProducesFile("text/event-stream")
            .ProducesProblem(StatusCodes.Status429TooManyRequests);

    private static async Task<IResult> OpenAsync(
        HttpContext ctx, LiveEvents live, IOptions<AvenvailOptions> options, IOptions<IdentityOptions> identity, IServiceScopeFactory scopes,
        IHostApplicationLifetime lifetime, ILogger<LiveEvents> logger)
    {
        var o = options.Value;
        if (!SameOrigin(ctx.Request, o.BaseOrigin))
        {
            return ApiProblems.Result(StatusCodes.Status403Forbidden, "csrf_rejected", "Cross-site request rejected.");
        }
        var user = ctx.User;
        var userId = Guid.Parse(user.FindFirstValue(ClaimTypes.NameIdentifier)!);
        var stamp = user.FindFirstValue(identity.Value.ClaimsIdentity.SecurityStampClaimType);
        var session = user.FindFirstValue(SessionClaim);
        var ticket = await ctx.AuthenticateAsync(IdentityConstants.ApplicationScheme);
        var maxLifetime = o.Live.MaxLifetime;
        if (ticket.Properties?.ExpiresUtc is { } expires)
        {
            var left = expires - DateTimeOffset.UtcNow;
            if (left <= TimeSpan.Zero)
            {
                return ApiProblems.Result(StatusCodes.Status401Unauthorized, "unauthorized", "Sign in to continue.");
            }
            if (left < maxLifetime)
            {
                maxLifetime = left;
            }
        }
        var stream = live.TryOpen(userId, session, out var refusal);
        if (stream is null)
        {
            ctx.Response.Headers.RetryAfter = "60";
            return ApiProblems.Result(StatusCodes.Status429TooManyRequests, refusal!, "Too many live update connections. The page refreshes on its own instead.");
        }
        ctx.Response.OnStarting(() =>
        {
            var headers = ctx.Response.Headers;
            headers.CacheControl = "no-cache, no-store, no-transform";
            headers.Pragma = "no-cache";
            headers["X-Accel-Buffering"] = "no";
            return Task.CompletedTask;
        });
        var check = new SessionCheck(scopes, userId, stamp);
        return TypedResults.ServerSentEvents(
            Events(stream, check, o.Live, maxLifetime, logger, ctx.RequestAborted, lifetime.ApplicationStopping));
    }

    private static bool SameOrigin(HttpRequest request, string origin)
    {
        var site = request.Headers["Sec-Fetch-Site"].ToString();
        if (site.Length > 0 && site != "same-origin")
        {
            return false;
        }
        var sent = request.Headers.Origin.ToString();
        return sent.Length == 0 || string.Equals(sent, origin, StringComparison.OrdinalIgnoreCase);
    }

    private enum Wake { Changes, Heartbeat, Stop }

    private static async IAsyncEnumerable<SseItem<string>> Events(
        LiveStream stream, SessionCheck check, LiveOptions o, TimeSpan maxLifetime, ILogger logger,
        CancellationToken aborted, CancellationToken stopping, [EnumeratorCancellation] CancellationToken ct = default)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(aborted, stopping, stream.Ended, ct);
        cts.CancelAfter(maxLifetime);
        var token = cts.Token;
        var nextCheck = DateTime.UtcNow + o.RevalidateInterval;
        try
        {
            yield return new SseItem<string>("{}", LiveEventNames.Ready) { ReconnectionInterval = TimeSpan.FromSeconds(3) };
            while (true)
            {
                var wake = await NextAsync(stream, o, token);
                if (wake == Wake.Stop)
                {
                    yield break;
                }
                if (DateTime.UtcNow >= nextCheck)
                {
                    nextCheck = DateTime.UtcNow + o.RevalidateInterval;
                    if (!await check.ValidAsync(logger, token))
                    {
                        yield break;
                    }
                }
                if (wake == Wake.Heartbeat)
                {
                    yield return new SseItem<string>("{}", LiveEventNames.Heartbeat);
                    continue;
                }
                foreach (var (name, data) in stream.Drain())
                {
                    yield return new SseItem<string>(data, name);
                }
            }
        }
        finally
        {
            stream.Close();
        }
    }

    /// <summary>Waits for changes, then lets more arrive until the window that began with the first one closes.</summary>
    private static async Task<Wake> NextAsync(LiveStream stream, LiveOptions o, CancellationToken ct)
    {
        try
        {
            if (!await stream.WaitAsync(o.Heartbeat, ct))
            {
                return Wake.Heartbeat;
            }
            var waited = stream.PendingFor ?? TimeSpan.Zero;
            if (waited < o.CoalesceWindow)
            {
                await Task.Delay(o.CoalesceWindow - waited, ct);
            }
            return Wake.Changes;
        }
        catch (OperationCanceledException)
        {
            return Wake.Stop;
        }
        catch (ObjectDisposedException)
        {
            return Wake.Stop;
        }
    }

    /// <summary>Checks, without holding a context, that the stream's account is still enabled and its sign-in still valid.</summary>
    private sealed class SessionCheck(IServiceScopeFactory scopes, Guid userId, string? stamp)
    {
        public async Task<bool> ValidAsync(ILogger logger, CancellationToken ct)
        {
            try
            {
                await using var scope = scopes.CreateAsyncScope();
                var db = scope.ServiceProvider.GetRequiredService<AvenvailDbContext>();
                var user = await db.Users.AsNoTracking().Where(u => u.Id == userId)
                    .Select(u => new { u.SecurityStamp, u.DisabledAt, u.DeletedAt })
                    .SingleOrDefaultAsync(ct);
                return user is not null && user.DisabledAt is null && user.DeletedAt is null && user.SecurityStamp == stamp;
            }
            catch (OperationCanceledException)
            {
                return false;
            }
            catch (Exception e)
            {
                logger.LogWarning(e, "Checking a live update stream's session failed; keeping it open");
                return true;
            }
        }
    }
}
