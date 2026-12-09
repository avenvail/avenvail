using System.Globalization;
using System.Text.RegularExpressions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Avenvail.Api.Configuration;
using Avenvail.Api.Data;
using Avenvail.Api.Sharing;

namespace Avenvail.Api.Imports;

/// <summary>An address from a previous file host that redirects to what an import made of it.</summary>
public sealed class LegacyLink
{
    public Guid Id { get; init; } = Guid.CreateVersion7();

    /// <summary>Lowercase ASCII hostname without port.</summary>
    public required string Host { get; init; }

    /// <summary>The decoded request path, matched exactly.</summary>
    public required string Path { get; init; }
    public LegacyLinkTarget Target { get; init; }
    public Guid? ShareId { get; init; }
    public string? Destination { get; init; }
    public Guid SourceId { get; init; }

    /// <summary>The key of the source item the link belongs to.</summary>
    public required string SourceKey { get; init; }
    public Guid RunId { get; init; }
    public DateTime CreatedAt { get; init; } = DateTime.UtcNow;
}

public static class LegacyLinkModel
{
    public const int MaxPathLength = 2048;

    public static void Configure(ModelBuilder model)
    {
        model.Entity<LegacyLink>(l =>
        {
            l.Property(x => x.Host).HasMaxLength(253);
            l.Property(x => x.Path).HasMaxLength(MaxPathLength);
            l.Property(x => x.Target).HasConversion<string>().HasMaxLength(20);
            l.Property(x => x.Destination).HasMaxLength(MaxPathLength);
            l.HasIndex(x => new { x.Host, x.Path }).IsUnique();
            l.HasIndex(x => x.RunId);
            l.HasIndex(x => x.ShareId);
            l.HasOne<Share>().WithMany().HasForeignKey(x => x.ShareId).OnDelete(DeleteBehavior.Cascade);
            l.HasOne<ImportSource>().WithMany().HasForeignKey(x => x.SourceId).OnDelete(DeleteBehavior.Restrict);
            l.HasOne<ImportRun>().WithMany().HasForeignKey(x => x.RunId).OnDelete(DeleteBehavior.Restrict);
        });
    }
}

public static partial class LegacyHostnames
{
    [GeneratedRegex("^(?=.{1,253}$)([a-z0-9]([a-z0-9-]{0,61}[a-z0-9])?)(\\.[a-z0-9]([a-z0-9-]{0,61}[a-z0-9])?)*$")]
    private static partial Regex HostPattern();

    private static readonly IdnMapping Idn = new();

    /// <summary>A hostname as links store it: lowercase ASCII, no port or trailing dot. Null when it isn't a valid hostname.</summary>
    public static string? Normalize(string? value)
    {
        var host = value?.Trim().TrimEnd('.');
        if (string.IsNullOrEmpty(host) || host.Contains(':') || host.Contains('/'))
        {
            return null;
        }
        try
        {
            host = Idn.GetAscii(host).ToLowerInvariant();
        }
        catch (ArgumentException)
        {
            return null;
        }
        return HostPattern().IsMatch(host) ? host : null;
    }

    /// <summary>The hostname of a request, as the reverse proxy passed it in the Host header.</summary>
    public static string? OfRequest(HttpRequest request) => Normalize(request.Host.Host);
}

/// <summary>Paths on Avenvail's own hostname that imported links may never take, so application routes keep priority.</summary>
public sealed class ReservedPaths(IWebHostEnvironment environment)
{
    private static readonly string[] Application =
    [
        "api", "s", "d", "u", "l", "health", "_nuxt", "_fonts", "automations", "design-system", "duplicates", "join", "login", "settings", "setup",
        "connect", "mcp", "oauth", ".well-known", "shares", "share-target", "short-links", "trash", "upload-requests", "index.html", "200.html", "404.html",
    ];

    private readonly Lazy<HashSet<string>> _segments = new(() =>
    {
        var set = new HashSet<string>(Application, StringComparer.OrdinalIgnoreCase);
        if (environment.WebRootFileProvider is { } files)
        {
            foreach (var entry in files.GetDirectoryContents(""))
            {
                set.Add(entry.Name);
            }
        }
        return set;
    });

    public bool IsReserved(string path)
    {
        if (path is "" or "/")
        {
            return true;
        }
        var first = path.TrimStart('/').Split('/')[0];
        return _segments.Value.Contains(first);
    }
}

/// <summary>The hostnames that have legacy links, cached so requests on other hostnames skip the lookup.</summary>
public sealed class LegacyHosts(IServiceScopeFactory scopes)
{
    private volatile HashSet<string>? _hosts;
    private readonly SemaphoreSlim _load = new(1, 1);

    public async ValueTask<bool> ContainsAsync(string host, CancellationToken ct)
    {
        var hosts = _hosts;
        if (hosts is null)
        {
            await _load.WaitAsync(ct);
            try
            {
                hosts = _hosts;
                if (hosts is null)
                {
                    await using var scope = scopes.CreateAsyncScope();
                    var db = scope.ServiceProvider.GetRequiredService<AvenvailDbContext>();
                    hosts = (await db.LegacyLinks.AsNoTracking().Select(l => l.Host).Distinct().ToListAsync(ct)).ToHashSet(StringComparer.Ordinal);
                    _hosts = hosts;
                }
            }
            finally
            {
                _load.Release();
            }
        }
        return hosts.Contains(host);
    }

    public void Invalidate() => _hosts = null;
}

/// <summary>
/// Answers imported legacy links with a 302 to where they lead now. On a hostname used only by legacy links (not
/// Avenvail's own), every request is answered here and anything else is 404. On Avenvail's own hostname the lookup runs
/// only for GET and HEAD requests no application route or static file answered.
/// </summary>
public sealed class LegacyLinkMiddleware(RequestDelegate next, bool ownHostname)
{
    public async Task InvokeAsync(HttpContext ctx, LegacyHosts hosts, ReservedPaths reserved, IOptions<AvenvailOptions> options)
    {
        var host = LegacyHostnames.OfRequest(ctx.Request);
        if (host is null || !await hosts.ContainsAsync(host, ctx.RequestAborted))
        {
            await next(ctx);
            return;
        }
        var own = host == LegacyHostnames.Normalize(options.Value.BaseUri.Host);
        if (own != ownHostname)
        {
            await next(ctx);
            return;
        }
        // Paths reserved after a link was imported still belong to the application, except short link addresses,
        // which imported links keep: /l/{code} checks them first, and longer /l/ paths reach this point.
        var path = ctx.Request.Path.Value ?? "/";
        if (own && ((reserved.IsReserved(path) && !path.StartsWith(Sharing.ShortLinkEndpoints.PathPrefix, StringComparison.OrdinalIgnoreCase)) || (ctx.GetEndpoint() is { } endpoint && endpoint.Metadata.GetMetadata<SpaFallback>() is null)))
        {
            await next(ctx);
            return;
        }

        string? location = null;
        if (HttpMethods.IsGet(ctx.Request.Method) || HttpMethods.IsHead(ctx.Request.Method))
        {
            var resolver = ctx.RequestServices.GetRequiredService<LegacyLinkResolver>();
            location = await resolver.ResolveAsync(host, path, ctx.Request.Query.ContainsKey("download"), ctx.RequestAborted);
        }
        if (location is null)
        {
            if (own)
            {
                await next(ctx);
                return;
            }
            ctx.Response.StatusCode = StatusCodes.Status404NotFound;
            ctx.Response.Headers.CacheControl = "no-store";
            return;
        }
        ctx.Response.StatusCode = StatusCodes.Status302Found;
        ctx.Response.Headers.Location = location;
        ctx.Response.Headers.CacheControl = "no-store";
    }
}

/// <summary>Marks the dashboard's catch-all route, which legacy links on Avenvail's own hostname take priority over.</summary>
public sealed class SpaFallback;

public sealed class LegacyLinkResolver(AvenvailDbContext db, ShareIssuer issuer, IOptions<AvenvailOptions> options)
{
    /// <summary>Where a legacy link leads now, or null when it doesn't exist or its share no longer works.</summary>
    public async Task<string?> ResolveAsync(string host, string path, bool download, CancellationToken ct)
    {
        if (path.Length > LegacyLinkModel.MaxPathLength)
        {
            return null;
        }
        var link = await db.LegacyLinks.AsNoTracking().SingleOrDefaultAsync(l => l.Host == host && l.Path == path, ct);
        if (link is null)
        {
            return null;
        }
        if (link.Target == LegacyLinkTarget.External)
        {
            return link.Destination;
        }
        var now = DateTime.UtcNow;
        var share = await db.Shares.AsNoTracking()
            .Where(s => s.Id == link.ShareId && s.RevokedAt == null && (s.ExpiresAt == null || s.ExpiresAt > now)
                && s.File!.State == FileState.Active
                && db.Users.Any(u => u.Id == s.OwnerId && u.DisabledAt == null && u.DeletedAt == null))
            .SingleOrDefaultAsync(ct);
        if (share is null)
        {
            return null;
        }
        var token = Uri.EscapeDataString(issuer.Unprotect(share));
        return link.Target switch
        {
            LegacyLinkTarget.Page => options.Value.Url($"s/{token}"),
            LegacyLinkTarget.Raw when !download => options.Value.Url($"s/{token}/raw"),
            _ => options.Value.Url($"s/{token}/raw?download=1"),
        };
    }
}
