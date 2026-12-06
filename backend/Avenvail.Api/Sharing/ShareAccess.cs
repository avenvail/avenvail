using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;
using System.Threading.RateLimiting;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Avenvail.Api.Configuration;
using Avenvail.Api.Data;
using Avenvail.Api.Storage;

namespace Avenvail.Api.Sharing;

/// <summary>
/// Password and download-limit checks for share links. An unlocked link and a counted download are remembered in
/// Data Protection cookies scoped to the link's path, so they stop working when the password changes or time runs out.
/// </summary>
public sealed class ShareAccess(IDataProtectionProvider dataProtection, IOptions<AvenvailOptions> options) : IDisposable
{
    public const string UnlockCookie = "avenvail_share";
    public const string DownloadCookie = "avenvail_download";
    public const int MaxPasswordLength = 200;
    public const int MaxDownloadLimit = 1_000_000;

    public static readonly TimeSpan UnlockLifetime = TimeSpan.FromHours(12);

    /// <summary>How long a counted download may resume (range requests) without counting again.</summary>
    public static readonly TimeSpan DownloadGrantLifetime = TimeSpan.FromHours(1);

    /// <summary>
    /// Resumes of one counted download may serve this many times the file's size in total; past that, a resume counts
    /// as a new download. Kept in memory, so a restart gives grants a fresh allowance.
    /// </summary>
    public const int ResumeAllowance = 2;

    /// <summary>Attempts per link across all addresses, on top of the per-address limit on the endpoint.</summary>
    public const int AttemptsPerLink = 30;

    private static readonly PasswordHasher<Share> Hasher = new();

    private static readonly string[] PreviewBots =
        ["discordbot", "twitterbot", "slackbot", "facebookexternalhit", "telegrambot", "whatsapp", "linkedinbot", "mastodon", "bluesky", "skypeuripreview", "iframely"];

    private readonly ITimeLimitedDataProtector _protector = dataProtection.CreateProtector("Avenvail.Shares.Access.v1").ToTimeLimitedDataProtector();

    private readonly PartitionedRateLimiter<Guid> _attempts = PartitionedRateLimiter.Create<Guid, Guid>(id =>
        RateLimitPartition.GetFixedWindowLimiter(id, _ => new FixedWindowRateLimiterOptions { PermitLimit = AttemptsPerLink, Window = TimeSpan.FromMinutes(10) }));

    private readonly ConcurrentDictionary<string, ResumeBudget> _resumes = new(StringComparer.Ordinal);

    private sealed class ResumeBudget(long remaining, DateTime expiresAt)
    {
        public long Remaining = remaining;
        public DateTime ExpiresAt { get; } = expiresAt;
    }

    public static string HashPassword(string password) => Hasher.HashPassword(null!, password);

    /// <summary>Validates a password or download limit chosen by the owner; returns an error message or null.</summary>
    public static string? Validate(string? password, int? maxDownloads)
    {
        if (password is not null && (password.Length == 0 || password.Length > MaxPasswordLength))
        {
            return $"A link password must be 1 to {MaxPasswordLength} characters.";
        }
        if (maxDownloads is < 1 or > MaxDownloadLimit)
        {
            return $"The download limit must be between 1 and {MaxDownloadLimit:N0}.";
        }
        return null;
    }

    public const int MaxNameLength = 100;

    /// <summary>A trimmed name, or null for blank; error is set when it is too long.</summary>
    public static string? NormalizeName(string? name, out string? error)
    {
        error = null;
        var trimmed = name?.Trim();
        if (string.IsNullOrEmpty(trimmed))
        {
            return null;
        }
        if (trimmed.Length > MaxNameLength)
        {
            error = $"A link name can be at most {MaxNameLength} characters.";
        }
        return trimmed;
    }

    public static bool IsExhausted(Share share) => share.MaxDownloads is { } max && share.DownloadCount >= max;

    /// <summary>False when this link has had too many password attempts lately, whatever the address.</summary>
    public bool TryAttempt(Share share)
    {
        using var lease = _attempts.AttemptAcquire(share.Id);
        return lease.IsAcquired;
    }

    /// <summary>Constant-time check through <see cref="PasswordHasher{TUser}"/>.</summary>
    public static bool VerifyPassword(Share share, string? password) =>
        share.PasswordHash is { } hash && password is { Length: > 0 and <= MaxPasswordLength } &&
        Hasher.VerifyHashedPassword(share, hash, password) != PasswordVerificationResult.Failed;

    public bool IsUnlocked(HttpContext ctx, Share share) =>
        share.PasswordHash is null || Read(ctx, UnlockCookie) == $"unlock:{share.Id}:{Stamp(share.PasswordHash)}";

    public void Unlock(HttpContext ctx, Share share, string token) =>
        Write(ctx, UnlockCookie, $"unlock:{share.Id}:{Stamp(share.PasswordHash!)}", $"/s/{token}", UnlockLifetime);

    /// <summary>The id of this browser's download grant for the link (or the file of a collection link), or null.</summary>
    /// <param name="fileId">The file of a folder or multi-file share; null for a single-file share.</param>
    public string? DownloadGrant(HttpContext ctx, Share share, Guid? fileId = null)
    {
        var prefix = GrantValue(share, fileId) + "|";
        return Read(ctx, DownloadCookie) is { } value && value.StartsWith(prefix, StringComparison.Ordinal) && value.Length > prefix.Length ? value[prefix.Length..] : null;
    }

    public void GrantDownload(HttpContext ctx, Share share, string token, long fileSize, Guid? fileId = null)
    {
        var now = DateTime.UtcNow;
        foreach (var (key, budget) in _resumes)
        {
            if (budget.ExpiresAt <= now)
            {
                _resumes.TryRemove(key, out _);
            }
        }
        var grant = Guid.NewGuid().ToString("N");
        _resumes[grant] = new ResumeBudget(Allowance(fileSize), now + DownloadGrantLifetime);
        Write(ctx, DownloadCookie, $"{GrantValue(share, fileId)}|{grant}", fileId is null ? $"/s/{token}/raw" : $"/s/{token}/files/{fileId}", DownloadGrantLifetime);
    }

    /// <summary>Takes <paramref name="bytes"/> from the grant's resume allowance; false once it is used up.</summary>
    public bool TryResume(string grant, long fileSize, long bytes)
    {
        var budget = _resumes.GetOrAdd(grant, _ => new ResumeBudget(Allowance(fileSize), DateTime.UtcNow + DownloadGrantLifetime));
        return Interlocked.Add(ref budget.Remaining, -bytes) >= 0;
    }

    private static long Allowance(long fileSize) => Math.Max(fileSize, 1) * ResumeAllowance;

    private static string GrantValue(Share share, Guid? fileId) => fileId is null ? $"download:{share.Id}" : $"download:{share.Id}:{fileId}";

    /// <summary>Counts a download unless the limit is reached; returns false when it was.</summary>
    public static async Task<bool> TryCountDownloadAsync(AvenvailDbContext db, Share share, CancellationToken ct)
    {
        var now = DateTime.UtcNow;
        var counted = await db.Shares
            .Where(s => s.Id == share.Id && (s.MaxDownloads == null || s.DownloadCount < s.MaxDownloads))
            .ExecuteUpdateAsync(s => s.SetProperty(x => x.DownloadCount, x => x.DownloadCount + 1).SetProperty(x => x.LastAccessedAt, now), ct);
        if (counted == 1)
        {
            share.DownloadCount++;
        }
        return counted == 1;
    }

    public static Task CountViewAsync(AvenvailDbContext db, Share share, CancellationToken ct)
    {
        var now = DateTime.UtcNow;
        share.ViewCount++;
        return db.Shares.Where(s => s.Id == share.Id)
            .ExecuteUpdateAsync(s => s.SetProperty(x => x.ViewCount, x => x.ViewCount + 1).SetProperty(x => x.LastAccessedAt, now), ct);
    }

    /// <summary>Link-preview crawlers (chat apps, social sites) fetch a page when a link is posted; they don't count as views.</summary>
    public static bool IsPreviewBot(HttpRequest request)
    {
        var agent = request.Headers.UserAgent.ToString();
        return agent.Length > 0 && PreviewBots.Any(b => agent.Contains(b, StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>The share page's own image, video or audio element loading the file; not a download.</summary>
    public static bool IsPagePreview(HttpRequest request) =>
        request.Headers["Sec-Fetch-Site"] == "same-origin" && request.Headers["Sec-Fetch-Dest"].ToString() is "image" or "video" or "audio";

    /// <summary>The rest of a download: a partial response, as served, that starts past the first byte.</summary>
    public static bool IsContinuation(ReadRange? served) => served is { Offset: > 0 };

    private static string Stamp(string passwordHash) => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(passwordHash)).AsSpan(0, 8));

    private string? Read(HttpContext ctx, string cookie)
    {
        if (!ctx.Request.Cookies.TryGetValue(cookie, out var value) || value.Length is 0 or > 1000)
        {
            return null;
        }
        try
        {
            return _protector.Unprotect(value);
        }
        catch (CryptographicException)
        {
            return null;
        }
    }

    private void Write(HttpContext ctx, string cookie, string value, string path, TimeSpan lifetime) =>
        ctx.Response.Cookies.Append(cookie, _protector.Protect(value, lifetime), new CookieOptions
        {
            Path = path,
            HttpOnly = true,
            Secure = ctx.Request.IsHttps || options.Value.BaseUri.Scheme == "https",
            SameSite = SameSiteMode.Lax,
            MaxAge = lifetime,
            IsEssential = true,
        });

    public void Dispose() => _attempts.Dispose();
}
