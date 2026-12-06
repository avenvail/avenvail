using System.Security.Claims;
using System.Security.Cryptography;
using System.Text.RegularExpressions;
using System.Threading.RateLimiting;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Localization;
using Microsoft.Extensions.Options;
using Avenvail.Api.Common;
using Avenvail.Api.Configuration;
using Avenvail.Api.Data;
using Avenvail.Api.Files;
using Avenvail.Api.Imports;
using Avenvail.Api.Security;

namespace Avenvail.Api.Sharing;

/// <summary>
/// The URL shortener: <c>/l/{code}</c> redirects to a web address. Creating one needs shares:create, so a ShareX
/// token can shorten links as well as upload.
/// </summary>
public static partial class ShortLinkEndpoints
{
    public const string RateLimit = "short-link";
    public const int MaxCodeLength = 64;
    public const int MinCodeLength = 3;
    public const int MaxUrlLength = 4096;
    public const int GeneratedCodeLength = 7;
    public const int RedirectsPerMinute = 120;
    public const string PathPrefix = "/l/";

    private const string Alphabet = "abcdefghijkmnpqrstuvwxyz23456789";

    [GeneratedRegex("^[A-Za-z0-9][A-Za-z0-9_-]*$")]
    private static partial Regex CodePattern();

    /// <param name="Url">The short link.</param>
    /// <param name="Target">Where it redirects.</param>
    /// <param name="Clicks">Redirects served, not counting link-preview crawlers.</param>
    public sealed record ShortLinkItem(Guid Id, string Code, string Url, string Target, DateTime CreatedAt, DateTime? ExpiresAt, DateTime? RevokedAt, int Clicks, DateTime? LastClickedAt, bool Active);

    public sealed record ShortLinkPage(IReadOnlyList<ShortLinkItem> Items, string? NextCursor);

    /// <param name="Url">The http or https address to redirect to.</param>
    /// <param name="Code">A custom ending for the link: letters, digits, - and _, 3 to 64 characters. A random one when left out.</param>
    public sealed record CreateShortLinkRequest(string Url, string? Code = null, DateTime? ExpiresAt = null);

    public static void AddShortLinkRateLimit(this RateLimiterOptions o) =>
        o.AddPolicy(RateLimit, ctx => RateLimitPartition.GetFixedWindowLimiter(
            ctx.Connection.RemoteIpAddress?.ToString() ?? "unknown",
            _ => new FixedWindowRateLimiterOptions { PermitLimit = RedirectsPerMinute, Window = TimeSpan.FromMinutes(1) }));

    public static void MapShortLinkEndpoints(this IEndpointRouteBuilder app)
    {
        app.MapGet("/api/v1/short-links", ListAsync).RequireAuthorization(AuthPolicies.FilesRead).WithName("ListShortLinks").WithSummary("List short links").Produces<ShortLinkPage>();
        app.MapPost("/api/v1/short-links", CreateAsync).RequireAuthorization(AuthPolicies.SharesCreate).DisableAntiforgery().WithName("CreateShortLink").WithSummary("Shorten a link").Produces<ShortLinkItem>(StatusCodes.Status201Created);
        app.MapDelete("/api/v1/short-links/{id:guid}", RevokeAsync).RequireAuthorization(AuthPolicies.FilesWrite).DisableAntiforgery().WithName("RevokeShortLink").WithSummary("Revoke a short link").Produces(StatusCodes.Status204NoContent);

        app.MapMethods("/l/{code}", ["GET", "HEAD"], RedirectAsync).RequireRateLimiting(RateLimit);
    }

    private static bool IsActive(ShortLink link, DateTime now) => link.RevokedAt is null && (link.ExpiresAt is null || link.ExpiresAt > now);

    private static ShortLinkItem Item(ShortLink link, AvenvailOptions options) =>
        new(link.Id, link.Code, options.Url($"/l/{Uri.EscapeDataString(link.Code)}"), link.Url, link.CreatedAt, link.ExpiresAt, link.RevokedAt, link.Clicks, link.LastClickedAt, IsActive(link, DateTime.UtcNow));

    private static async Task<IResult> ListAsync(string? cursor, int? limit, string? q, ClaimsPrincipal user, AvenvailDbContext db, IOptions<AvenvailOptions> options, CancellationToken ct)
    {
        Guid? after = null;
        if (cursor is not null)
        {
            if (!Guid.TryParse(cursor, out var parsed))
            {
                return ApiProblems.Result(StatusCodes.Status400BadRequest, "invalid_cursor", "The page cursor is not valid. Reload the list.");
            }
            after = parsed;
        }
        var take = Math.Clamp(limit ?? 50, 1, 200);
        var ownerId = FileEndpoints.OwnerId(user);
        var query = db.ShortLinks.AsNoTracking().Where(l => l.OwnerId == ownerId);
        if (!string.IsNullOrWhiteSpace(q))
        {
            var term = q.Trim();
            var code = CodeOf(term, options.Value) ?? term;
            var pattern = $"%{term.Replace("\\", "\\\\").Replace("%", "\\%").Replace("_", "\\_")}%";
            query = query.Where(l => l.Code == code || EF.Functions.Like(l.Url, pattern, "\\"));
        }
        if (after is { } a)
        {
            query = query.Where(l => l.Id.CompareTo(a) < 0);
        }
        var rows = await query.OrderByDescending(l => l.Id).Take(take + 1).ToListAsync(ct);
        var page = rows.Take(take).ToList();
        return Results.Ok(new ShortLinkPage([.. page.Select(l => Item(l, options.Value))], rows.Count > take ? page[^1].Id.ToString() : null));
    }

    /// <summary>The code of a pasted short link on this server, so searching by link finds it.</summary>
    private static string? CodeOf(string value, AvenvailOptions options)
    {
        var prefix = options.Url("/l/");
        return value.StartsWith(prefix, StringComparison.OrdinalIgnoreCase) ? Uri.UnescapeDataString(value[prefix.Length..].TrimEnd('/')) : null;
    }

    /// <summary>An absolute http(s) address without credentials; null when it isn't one.</summary>
    public static Uri? SafeTarget(string? value) =>
        value is { Length: > 0 and <= MaxUrlLength } && Uri.TryCreate(value.Trim(), UriKind.Absolute, out var uri)
        && uri.Scheme is "http" or "https" && string.IsNullOrEmpty(uri.UserInfo) && !string.IsNullOrEmpty(uri.Host)
            ? uri
            : null;

    private static async Task<IResult> CreateAsync(CreateShortLinkRequest body, ClaimsPrincipal user, AvenvailDbContext db, IOptions<AvenvailOptions> options, CancellationToken ct)
    {
        var o = options.Value;
        var target = SafeTarget(body.Url);
        var code = string.IsNullOrWhiteSpace(body.Code) ? null : body.Code.Trim();
        DateTime? expiresAt = body.ExpiresAt is { } requested
            ? (requested.Kind == DateTimeKind.Unspecified ? DateTime.SpecifyKind(requested, DateTimeKind.Utc) : requested.ToUniversalTime())
            : null;
        string? invalid = null;
        if (target is null)
        {
            invalid = $"Enter a full http or https address of up to {MaxUrlLength:N0} characters, without a user name or password.";
        }
        else if (string.Equals(target.Host, o.BaseUri.Host, StringComparison.OrdinalIgnoreCase) && target.AbsolutePath.StartsWith("/l/", StringComparison.OrdinalIgnoreCase))
        {
            invalid = "That address is already a short link on this server.";
        }
        else if (code is not null && (code.Length is < MinCodeLength or > MaxCodeLength || !CodePattern().IsMatch(code)))
        {
            invalid = $"A custom ending is {MinCodeLength} to {MaxCodeLength} letters, digits, - or _, starting with a letter or digit.";
        }
        else if (expiresAt <= DateTime.UtcNow)
        {
            invalid = "The expiry time must be in the future.";
        }
        if (invalid is not null)
        {
            return ApiProblems.Result(StatusCodes.Status400BadRequest, "short_link_invalid", invalid);
        }

        var ownerId = FileEndpoints.OwnerId(user);
        for (var attempt = 0; attempt < 5; attempt++)
        {
            var link = new ShortLink { OwnerId = ownerId, Code = code ?? Generate(), Url = target!.AbsoluteUri, ExpiresAt = expiresAt };
            if (!await db.ShortLinks.AnyAsync(l => l.Code == link.Code, ct) && !await ImportedAsync(db, o, link.Code, ct))
            {
                db.ShortLinks.Add(link);
                try
                {
                    await db.SaveChangesAsync(ct);
                    return Results.Json(Item(link, o), statusCode: StatusCodes.Status201Created);
                }
                catch (DbUpdateException)
                {
                    db.Entry(link).State = EntityState.Detached;
                }
            }
            if (code is not null)
            {
                break;
            }
        }
        return code is not null
            ? ApiProblems.Result(StatusCodes.Status409Conflict, "short_link_code_taken", $"The ending '{code}' is already in use. Choose another.")
            : ApiProblems.Result(StatusCodes.Status503ServiceUnavailable, "short_link_unavailable", "Could not find a free short link. Try again.");
    }

    /// <summary>Whether an imported link already answers this short link's address on Avenvail's own hostname.</summary>
    private static Task<bool> ImportedAsync(AvenvailDbContext db, AvenvailOptions o, string code, CancellationToken ct)
    {
        var host = LegacyHostnames.Normalize(o.BaseUri.Host);
        var path = (PathPrefix + code).ToLowerInvariant();
        return db.LegacyLinks.AnyAsync(l => l.Host == host && l.Path.ToLower() == path, ct);
    }

    private static string Generate() =>
        string.Create(GeneratedCodeLength, 0, (span, _) =>
        {
            for (var i = 0; i < span.Length; i++)
            {
                span[i] = Alphabet[RandomNumberGenerator.GetInt32(Alphabet.Length)];
            }
        });

    private static async Task<IResult> RevokeAsync(Guid id, ClaimsPrincipal user, AvenvailDbContext db, CancellationToken ct)
    {
        var ownerId = FileEndpoints.OwnerId(user);
        var link = await db.ShortLinks.SingleOrDefaultAsync(l => l.Id == id && l.OwnerId == ownerId, ct);
        if (link is null)
        {
            return ApiProblems.NotFound();
        }
        link.RevokedAt ??= DateTime.UtcNow;
        await db.SaveChangesAsync(ct);
        return Results.NoContent();
    }

    private static async Task<IResult> RedirectAsync(string code, HttpContext ctx, AvenvailDbContext db, LegacyHosts legacyHosts, LegacyLinkResolver legacy, IStringLocalizer<SharePageStrings> l, CancellationToken ct)
    {
        var headers = ctx.Response.Headers;
        headers.CacheControl = "no-store";
        if (LegacyHostnames.OfRequest(ctx.Request) is { } host && await legacyHosts.ContainsAsync(host, ct)
            && await legacy.ResolveAsync(host, ctx.Request.Path.Value ?? "", ctx.Request.Query.ContainsKey("download"), ct) is { } imported)
        {
            return Results.Redirect(imported);
        }
        var now = DateTime.UtcNow;
        var link = code.Length is < MinCodeLength or > MaxCodeLength ? null : await db.ShortLinks.AsNoTracking()
            .Where(x => x.Code == code && x.RevokedAt == null && (x.ExpiresAt == null || x.ExpiresAt > now)
                && db.Users.Any(u => u.Id == x.OwnerId && u.DisabledAt == null && u.DeletedAt == null))
            .SingleOrDefaultAsync(ct);
        if (link is null)
        {
            return ShareEndpoints.MessagePage(l["NotFoundTitle"], l["LinkUnavailableHeading"], l["LinkUnavailableText"], StatusCodes.Status404NotFound);
        }
        if (HttpMethods.IsGet(ctx.Request.Method) && !ShareAccess.IsPreviewBot(ctx.Request))
        {
            await db.ShortLinks.Where(x => x.Id == link.Id)
                .ExecuteUpdateAsync(s => s.SetProperty(x => x.Clicks, x => x.Clicks + 1).SetProperty(x => x.LastClickedAt, now), ct);
        }
        headers["Referrer-Policy"] = "no-referrer";
        headers["X-Robots-Tag"] = "noindex, nofollow";
        return Results.Redirect(link.Url);
    }
}
