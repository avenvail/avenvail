using System.Globalization;
using System.Text;
using System.Text.Encodings.Web;
using System.Threading.RateLimiting;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Localization;
using Microsoft.Extensions.Options;
using Avenvail.Api.Configuration;
using Avenvail.Api.Data;
using Avenvail.Api.Files;
using Avenvail.Api.Security;
using Avenvail.Api.Storage;
using Avenvail.Api.Workflows;

using Avenvail.Plugins;

namespace Avenvail.Api.Sharing;

/// <summary>
/// Human share routes (outside /api, versioned independently): share page, raw bytes and the
/// per-upload deletion capability. Pages are server-rendered so link-preview crawlers see the
/// OpenGraph tags without running JavaScript.
/// </summary>
public static class ShareEndpoints
{
    private const string PageCsp = "default-src 'none'; img-src 'self'; media-src 'self'; style-src 'unsafe-inline'; base-uri 'none'; form-action 'self'; frame-ancestors 'none'";

    public const string UnlockRateLimit = "share-unlock";

    public static void AddShareUnlockRateLimit(this RateLimiterOptions o) =>
        o.AddPolicy(UnlockRateLimit, ctx => RateLimitPartition.GetFixedWindowLimiter(
            ctx.Connection.RemoteIpAddress?.ToString() ?? "unknown",
            _ => new FixedWindowRateLimiterOptions { PermitLimit = 10, Window = TimeSpan.FromMinutes(1) }));

    public static void MapShareEndpoints(this IEndpointRouteBuilder app)
    {
        app.MapGet("/s/{token}", SharePageAsync);
        app.MapPost("/s/{token}", UnlockAsync).RequireRateLimiting(UnlockRateLimit).DisableAntiforgery();
        app.MapMethods("/s/{token}/raw", ["GET", "HEAD"], RawAsync);
        app.MapMethods("/s/{token}/thumbnail", ["GET", "HEAD"], ThumbnailAsync);
        app.MapGet("/d/{token}", DeletePageAsync);
        app.MapPost("/d/{token}", DeleteAsync).DisableAntiforgery();
    }

    private static async Task<Share?> ResolveShareAsync(AvenvailDbContext db, string token, CancellationToken ct)
    {
        if (token.Length is < 20 or > 100)
        {
            return null;
        }
        var hash = SecretTokens.Hash(token);
        var now = DateTime.UtcNow;
        return await db.Shares
            .Include(s => s.File).ThenInclude(f => f.Blob)
            .Include(s => s.File).ThenInclude(f => f.Derivatives).ThenInclude(d => d.Blob)
            .AsSplitQuery()
            .Where(s => s.TokenHash == hash && s.RevokedAt == null && (s.ExpiresAt == null || s.ExpiresAt > now)
                && (s.File.State == FileState.Active || (s.File.State == FileState.Pending && db.IntakeReservations.Any(r => r.FileId == s.FileId && r.State == ReservationStates.Pending)))
                && db.Users.Any(u => u.Id == s.File.OwnerId && u.DisabledAt == null))
            .SingleOrDefaultAsync(ct);
    }

    private static Task<StoredFile?> ResolveDeletionAsync(AvenvailDbContext db, string token, CancellationToken ct)
    {
        if (token.Length is < 20 or > 100)
        {
            return Task.FromResult<StoredFile?>(null);
        }
        var hash = SecretTokens.Hash(token);
        return db.Files.Include(f => f.Blob).Include(f => f.Shares)
            .SingleOrDefaultAsync(f => f.DeletionTokenHash == hash && f.State == FileState.Active
                && db.Users.Any(u => u.Id == f.OwnerId && u.DisabledAt == null), ct);
    }

    /// <summary>The share of an active file; for one still being processed, waits briefly for it to be saved.</summary>
    private static async Task<(Share? Share, IResult? Result)> ResolveServableAsync(string token, HttpContext ctx, AvenvailDbContext db, IOptions<AvenvailOptions> options, IStringLocalizer l, CancellationToken ct)
    {
        var share = await ResolveShareAsync(db, token, ct);
        if (share is null)
        {
            return (null, NotFoundPage(l));
        }
        if (share.File.State != FileState.Pending)
        {
            return (share, null);
        }
        if (!await PendingUploads.WaitForActiveAsync(db, share.FileId, options, ct))
        {
            return (null, await PendingUploads.ProcessingAsync(db, share.FileId, ct) ? PendingUploads.Unavailable(ctx) : NotFoundPage(l));
        }
        db.ChangeTracker.Clear();
        share = await ResolveShareAsync(db, token, ct);
        return share is null ? (null, NotFoundPage(l)) : (share, null);
    }

    /// <summary>Password and limited links are never stored by shared caches, so every fetch is checked here.</summary>
    private static bool IsProtected(Share share) => share.PasswordHash is not null || share.MaxDownloads is not null;

    private static async Task<IResult> RawAsync(string token, HttpContext ctx, AvenvailDbContext db, IStorageProvider storage, ShareAccess access, IOptions<AvenvailOptions> options, IStringLocalizer<SharePageStrings> l, ILogger<Share> logger, CancellationToken ct)
    {
        var (share, refused) = await ResolveServableAsync(token, ctx, db, options, l, ct);
        if (share is null)
        {
            return refused!;
        }
        if (!access.IsUnlocked(ctx, share))
        {
            return ToSharePage(token);
        }
        var isGet = HttpMethods.IsGet(ctx.Request.Method);
        Func<ReadRange?, CancellationToken, Task<bool>>? admit = null;
        if (share.MaxDownloads is not null)
        {
            var hasGrant = access.HasDownloadGrant(ctx, share);
            if (ShareAccess.IsExhausted(share) && !hasGrant)
            {
                return LimitReachedPage(l);
            }
            if (isGet)
            {
                admit = async (served, c) =>
                {
                    if (hasGrant && ShareAccess.IsContinuation(served))
                    {
                        return true;
                    }
                    if (!await ShareAccess.TryCountDownloadAsync(db, share, c))
                    {
                        return false;
                    }
                    access.GrantDownload(ctx, share, token);
                    return true;
                };
            }
            else if (ShareAccess.IsExhausted(share))
            {
                return LimitReachedPage(l);
            }
        }
        else if (isGet && !ShareAccess.IsPagePreview(ctx.Request))
        {
            admit = async (served, c) =>
            {
                if (!ShareAccess.IsContinuation(served))
                {
                    await ShareAccess.TryCountDownloadAsync(db, share, c);
                }
                return true;
            };
        }
        if (!await BlobServing.ServeAsync(ctx, storage, share.File, isPublic: !IsProtected(share), share.ExpiresAt, logger, ct, admit))
        {
            return LimitReachedPage(l);
        }
        return Results.Empty;
    }

    private static async Task<IResult> ThumbnailAsync(string token, HttpContext ctx, AvenvailDbContext db, IStorageProvider storage, ShareAccess access, IOptions<AvenvailOptions> options, IStringLocalizer<SharePageStrings> l, ILogger<Share> logger, CancellationToken ct)
    {
        var (share, refused) = await ResolveServableAsync(token, ctx, db, options, l, ct);
        if (share is null)
        {
            return refused!;
        }
        if (!access.IsUnlocked(ctx, share))
        {
            return ToSharePage(token);
        }
        if (ShareAccess.IsExhausted(share))
        {
            return LimitReachedPage(l);
        }
        if (!await BlobServing.ServeThumbnailAsync(ctx, storage, share.File, isPublic: !IsProtected(share), share.ExpiresAt, logger, ct, allowOriginal: share.MaxDownloads is null))
        {
            return NotFoundPage(l);
        }
        return Results.Empty;
    }

    private static async Task<IResult> UnlockAsync(string token, HttpContext ctx, AvenvailDbContext db, ShareAccess access, IStringLocalizer<SharePageStrings> l, CancellationToken ct)
    {
        var share = await ResolveShareAsync(db, token, ct);
        if (share is null)
        {
            return NotFoundPage(l);
        }
        if (share.PasswordHash is null)
        {
            return ToSharePage(token);
        }
        if (!access.TryAttempt(share))
        {
            return PasswordPage(l, l["PasswordTooMany"], StatusCodes.Status429TooManyRequests);
        }
        string? password = null;
        if (ctx.Request.HasFormContentType && ctx.Request.ContentLength is null or <= 4096)
        {
            var form = await ctx.Request.ReadFormAsync(new FormOptions { ValueLengthLimit = 1024, KeyLengthLimit = 64, ValueCountLimit = 8 }, ct);
            password = form["password"].ToString();
        }
        if (!ShareAccess.VerifyPassword(share, password))
        {
            return PasswordPage(l, l["PasswordWrong"], StatusCodes.Status401Unauthorized);
        }
        access.Unlock(ctx, share, token);
        return ToSharePage(token);
    }

    private static async Task<IResult> SharePageAsync(string token, HttpContext ctx, AvenvailDbContext db, ShareAccess access, IOptions<AvenvailOptions> options, IStringLocalizer<SharePageStrings> l, CancellationToken ct)
    {
        var share = await ResolveShareAsync(db, token, ct);
        if (share is null)
        {
            return NotFoundPage(l);
        }
        if (!access.IsUnlocked(ctx, share))
        {
            return PasswordPage(l, null, StatusCodes.Status200OK);
        }
        if (ShareAccess.IsExhausted(share))
        {
            return LimitReachedPage(l);
        }
        if (share.File.State == FileState.Pending)
        {
            return Page(l["ProcessingTitle"], "<meta http-equiv=\"refresh\" content=\"3\">",
                $"<main class=\"card\"><h1>{Enc(l["ProcessingHeading"])}</h1><p>{Enc(l["ProcessingText"])}</p></main>");
        }
        var file = share.File;
        var o = options.Value;
        var raw = o.Url($"/s/{token}/raw");
        var rawPath = $"/s/{token}/raw"; // Relative in the page so CSP 'self' holds behind any host name.
        var name = Enc(file.DisplayName);
        var (_, inline) = ContentTypes.ServingPolicy(file.MimeType);
        var limited = share.MaxDownloads is not null;
        var thumbnail = file.Derivatives.FirstOrDefault(d => d.Kind == DerivativeKinds.Thumbnail);
        if (!ShareAccess.IsPreviewBot(ctx.Request))
        {
            await ShareAccess.CountViewAsync(db, share, ct);
        }

        var meta = new StringBuilder()
            .Append($"<meta property=\"og:title\" content=\"{name}\">")
            .Append($"<meta property=\"og:url\" content=\"{Enc(o.Url($"/s/{token}"))}\">")
            .Append("<meta property=\"og:site_name\" content=\"Avenvail\">");
        string preview;
        if (limited)
        {
            // Every fetch of the file counts toward the limit, so the page shows at most the thumbnail.
            meta.Append("<meta property=\"og:type\" content=\"website\">");
            if (thumbnail is not null)
            {
                meta.Append($"<meta property=\"og:image\" content=\"{Enc(o.Url($"/s/{token}/thumbnail"))}\"><meta name=\"twitter:card\" content=\"summary_large_image\">");
                preview = $"<img src=\"{Enc($"/s/{token}/thumbnail")}\" alt=\"{name}\">";
            }
            else
            {
                preview = $"<div class=\"placeholder\">{FileIcon}<span>{Enc(l["NoPreview"])}</span></div>";
            }
        }
        else if (ContentTypes.IsImage(file.MimeType))
        {
            var image = thumbnail is null ? raw : o.Url($"/s/{token}/thumbnail");
            var imageType = thumbnail?.ContentType ?? file.MimeType;
            meta.Append($"<meta property=\"og:type\" content=\"website\"><meta property=\"og:image\" content=\"{Enc(image)}\"><meta property=\"og:image:type\" content=\"{Enc(imageType)}\">");
            if (thumbnail is { Width: { } tw, Height: { } th })
            {
                meta.Append(CultureInfo.InvariantCulture, $"<meta property=\"og:image:width\" content=\"{tw}\"><meta property=\"og:image:height\" content=\"{th}\">");
            }
            meta.Append($"<meta name=\"twitter:card\" content=\"summary_large_image\"><meta name=\"twitter:image\" content=\"{Enc(image)}\">");
            preview = $"<img src=\"{Enc(rawPath)}\" alt=\"{name}\">";
        }
        else if (ContentTypes.IsVideo(file.MimeType))
        {
            meta.Append($"<meta property=\"og:type\" content=\"video.other\"><meta property=\"og:video\" content=\"{Enc(raw)}\"><meta property=\"og:video:type\" content=\"{Enc(file.MimeType)}\"><meta name=\"twitter:card\" content=\"summary\">");
            preview = $"<video src=\"{Enc(rawPath)}\" controls preload=\"metadata\"></video>";
        }
        else if (ContentTypes.IsAudio(file.MimeType))
        {
            meta.Append("<meta property=\"og:type\" content=\"website\">");
            preview = $"<div class=\"placeholder\">{FileIcon}<audio src=\"{Enc(rawPath)}\" controls preload=\"metadata\"></audio></div>";
        }
        else
        {
            meta.Append("<meta property=\"og:type\" content=\"website\">");
            preview = $"<div class=\"placeholder\">{FileIcon}<span>{Enc(l["NoPreview"])}</span></div>";
        }

        var details = Enc(FormatBytes(l, file.Size));
        if (share.ExpiresAt is { } expires)
        {
            var iso = expires.ToString("yyyy-MM-dd'T'HH:mm'Z'", CultureInfo.InvariantCulture);
            var label = expires.ToString(l["ExpiryFormat"], CultureInfo.CurrentCulture);
            details += " · " + Format(l["LinkExpires"], $"<time datetime=\"{iso}\">{Enc(label)}</time>");
        }
        if (share.MaxDownloads is { } max)
        {
            var left = Math.Max(0, max - share.DownloadCount);
            details += " · " + Enc(left == 1 ? l["DownloadsLeftOne"] : l["DownloadsLeft", left.ToString(CultureInfo.CurrentCulture)]);
        }
        var actions = $"<a class=\"btn primary\" href=\"{Enc(rawPath)}?download=1\">{DownloadIcon}{Enc(l["Download"])}</a>" +
            (inline && !limited ? $"<a class=\"btn\" href=\"{Enc(rawPath)}\">{Enc(l["OpenOriginal"])}</a>" : "");
        return Page(file.DisplayName, meta.ToString(),
            $"<main class=\"share\"><figure class=\"preview\">{preview}</figure>" +
            $"<div class=\"bar\"><div class=\"info\"><h1>{name}</h1><p>{details}</p></div><div class=\"actions\">{actions}</div></div></main>");
    }

    private static async Task<IResult> DeletePageAsync(string token, AvenvailDbContext db, FileLifecycleService lifecycle, IStringLocalizer<SharePageStrings> l, CancellationToken ct)
    {
        var file = await ResolveDeletionAsync(db, token, ct);
        if (file is null)
        {
            return NothingToDeletePage(l);
        }
        var trash = lifecycle.RetentionDays > 0;
        var text = trash ? l["DeleteTrashText", lifecycle.RetentionDays].Value : l["DeleteText"].Value;
        var button = trash ? l["DeleteTrashButton"] : l["DeleteButton"];
        return Page(l["DeleteTitle"], "",
            $"<main class=\"card\"><h1>{Format(l["DeleteHeading"], Enc(file.DisplayName))}</h1><p>{Enc(text)}</p>" +
            $"<form method=\"post\"><button type=\"submit\" class=\"btn danger\">{Enc(button)}</button></form></main>");
    }

    private static async Task<IResult> DeleteAsync(string token, AvenvailDbContext db, FileLifecycleService lifecycle, IStringLocalizer<SharePageStrings> l, CancellationToken ct)
    {
        var file = await ResolveDeletionAsync(db, token, ct);
        if (file is null)
        {
            return NothingToDeletePage(l);
        }
        return await lifecycle.TrashAsync(file, ct)
            ? MessagePage(l["TrashedTitle"], l["TrashedHeading"], l["TrashedText"])
            : MessagePage(l["DeletedTitle"], l["DeletedHeading"], l["DeletedText"]);
    }

    private static IResult ToSharePage(string token) => new NoStoreRedirect($"/s/{token}");

    /// <summary>Says nothing about the file, not even its name, until the password is given.</summary>
    private static IResult PasswordPage(IStringLocalizer l, string? error, int status) =>
        Page(l["PasswordTitle"], "",
            $"<main class=\"card\"><h1>{Enc(l["PasswordHeading"])}</h1><p>{Enc(l["PasswordText"])}</p>" +
            "<form method=\"post\" class=\"stack\">" +
            $"<label for=\"password\">{Enc(l["PasswordLabel"])}</label>" +
            $"<input id=\"password\" name=\"password\" type=\"password\" required autofocus autocomplete=\"current-password\" maxlength=\"{ShareAccess.MaxPasswordLength}\"" +
            (error is null ? ">" : " aria-invalid=\"true\" aria-describedby=\"password-error\">") +
            (error is null ? "" : $"<p id=\"password-error\" class=\"error\" role=\"alert\">{Enc(error)}</p>") +
            $"<button type=\"submit\" class=\"btn primary\">{Enc(l["PasswordButton"])}</button></form></main>", status);

    private static IResult LimitReachedPage(IStringLocalizer l) =>
        MessagePage(l["LimitTitle"], l["LimitHeading"], l["LimitText"], StatusCodes.Status410Gone);

    private static IResult NotFoundPage(IStringLocalizer l) =>
        MessagePage(l["NotFoundTitle"], l["LinkUnavailableHeading"], l["LinkUnavailableText"], StatusCodes.Status404NotFound);

    private static IResult NothingToDeletePage(IStringLocalizer l) =>
        MessagePage(l["NotFoundTitle"], l["NothingToDeleteHeading"], l["NothingToDeleteText"], StatusCodes.Status404NotFound);

    internal static IResult MessagePage(string title, string heading, string text, int status = StatusCodes.Status200OK) =>
        Page(title, "", $"<main class=\"card\"><h1>{Enc(heading)}</h1><p>{Enc(text)}</p></main>", status);

    internal static string FormatBytes(IStringLocalizer l, long bytes) => bytes switch
    {
        >= 1L << 30 => l["SizeGiB", (bytes / (double)(1L << 30)).ToString("0.#", CultureInfo.CurrentCulture)],
        >= 1L << 20 => l["SizeMiB", (bytes / (double)(1L << 20)).ToString("0.#", CultureInfo.CurrentCulture)],
        >= 1L << 10 => l["SizeKiB", (bytes / (double)(1L << 10)).ToString("0.#", CultureInfo.CurrentCulture)],
        _ => l["SizeBytes", bytes.ToString(CultureInfo.CurrentCulture)],
    };

    /// <summary>Encodes a translated template and fills it with already-encoded HTML.</summary>
    internal static string Format(string template, string html) => Enc(template).Replace("{0}", html, StringComparison.Ordinal);

    internal static string Enc(string value) => HtmlEncoder.Default.Encode(value);

    internal static IResult Page(string title, string head, string body, int status = StatusCodes.Status200OK) =>
        new HtmlPageResult(status,
            $"<!doctype html><html lang=\"{Enc(CultureInfo.CurrentUICulture.Name)}\"><head><meta charset=\"utf-8\"><meta name=\"viewport\" content=\"width=device-width, initial-scale=1\">" +
            "<meta name=\"robots\" content=\"noindex\">" +
            "<link rel=\"icon\" href=\"/favicon.ico\" sizes=\"48x48\"><link rel=\"icon\" href=\"/favicon.svg\" type=\"image/svg+xml\"><link rel=\"apple-touch-icon\" href=\"/apple-touch-icon.png\">" +
            $"<title>{Enc(title)}</title>{head}<style>{Styles}</style></head><body><header>{Logo}</header>{body}</body></html>");

    private const string Logo =
        "<span class=\"logo\"><svg viewBox=\"0 0 64 64\" aria-hidden=\"true\"><path d=\"M7 51L25 13L43 51H34L25 29L15 51Z\"/><path d=\"M34 13L45 35L56 13H64L45 54L27 13Z\" opacity=\".65\"/></svg>avenvail</span>";

    private const string FileIcon =
        "<svg class=\"icon\" viewBox=\"0 0 24 24\" aria-hidden=\"true\"><path d=\"M15 2H6a2 2 0 0 0-2 2v16a2 2 0 0 0 2 2h12a2 2 0 0 0 2-2V7Z\"/><path d=\"M14 2v4a2 2 0 0 0 2 2h4\"/></svg>";

    private const string DownloadIcon =
        "<svg viewBox=\"0 0 24 24\" aria-hidden=\"true\"><path d=\"M12 15V3\"/><path d=\"M21 15v4a2 2 0 0 1-2 2H5a2 2 0 0 1-2-2v-4\"/><path d=\"m7 10 5 5 5-5\"/></svg>";

    // Mirrors the dashboard tokens in frontend/app/assets/css/main.css.
    private const string Styles =
        ":root{color-scheme:light dark;--bg:#fff;--muted:#f7f7f9;--elevated:#f0f0f3;--border:#e4e4e7;--text:#27272a;--hi:#18181b;--dim:#62626e;" +
        "--logo:#7560c5;--primary:#6c56bb;--primary-hover:#59439f;--on-primary:#fff;--danger:#b91c1c;--danger-hover:#991b1b;--outline:#85858f}" +
        "@media (prefers-color-scheme:dark){:root{--bg:#101014;--muted:#15151a;--elevated:#1c1c23;--border:#2c2c34;--text:#e4e4e7;--hi:#fafafa;--dim:#a1a1aa;" +
        "--logo:#a394e9;--primary:#a394e9;--primary-hover:#beb1f5;--on-primary:#18181b;--danger:#fca5a5;--danger-hover:#fecaca;--outline:#777782}}" +
        "*{box-sizing:border-box}" +
        "body{margin:0;min-height:100vh;display:flex;flex-direction:column;align-items:center;gap:24px;padding:16px 16px 48px;background:var(--muted);color:var(--text);" +
        "font:14px/1.57 \"Inter Variable\",Inter,ui-sans-serif,system-ui,-apple-system,\"Segoe UI\",Roboto,sans-serif;-webkit-font-smoothing:antialiased}" +
        "header{width:100%;max-width:1040px}" +
        ".logo{display:inline-flex;align-items:center;gap:8px;font-weight:600;font-size:16px;letter-spacing:-.01em;color:var(--hi)}" +
        ".logo svg{width:24px;height:24px;fill:var(--logo)}" +
        "main{width:100%;max-width:1040px;background:var(--bg);border:1px solid var(--border);border-radius:12px;overflow:hidden}" +
        ".preview{margin:0;background:var(--elevated);display:grid;place-items:center;min-height:240px}" +
        ".preview img,.preview video{display:block;max-width:100%;max-height:72vh;object-fit:contain}" +
        ".placeholder{display:flex;flex-direction:column;align-items:center;gap:12px;padding:48px 16px;color:var(--dim)}" +
        ".placeholder audio{width:min(480px,100%)}" +
        ".icon{width:48px;height:48px;fill:none;stroke:currentColor;stroke-width:1.5;stroke-linecap:round;stroke-linejoin:round}" +
        ".bar{display:flex;flex-wrap:wrap;align-items:center;gap:12px 24px;padding:16px 20px;border-top:1px solid var(--border)}" +
        ".info{flex:1 1 240px;min-width:0}" +
        "h1{margin:0;font-size:15px;line-height:22px;font-weight:600;color:var(--hi);overflow-wrap:anywhere}" +
        "p{margin:4px 0 0;color:var(--dim);font-size:13px;line-height:18px;font-variant-numeric:tabular-nums}" +
        ".actions{display:flex;flex-wrap:wrap;gap:8px}" +
        ".btn{display:inline-flex;align-items:center;gap:6px;min-height:36px;padding:0 14px;border-radius:6px;font:inherit;font-weight:500;text-decoration:none;cursor:pointer;" +
        "border:1px solid var(--outline);background:var(--bg);color:var(--text)}" +
        ".btn:hover{background:var(--elevated)}" +
        ".btn svg{width:16px;height:16px;fill:none;stroke:currentColor;stroke-width:2;stroke-linecap:round;stroke-linejoin:round}" +
        ".btn.primary{border-color:transparent;background:var(--primary);color:var(--on-primary)}.btn.primary:hover{background:var(--primary-hover)}" +
        ".btn.danger{border-color:transparent;background:var(--danger);color:var(--on-primary)}.btn.danger:hover{background:var(--danger-hover)}" +
        ".btn:focus-visible{outline:3px solid var(--primary);outline-offset:2px}" +
        ".card{max-width:440px;padding:24px}.card h1{font-size:18px;line-height:26px}.card p{font-size:14px;line-height:22px;margin-top:8px}.card form{margin-top:20px}" +
        ".stack{display:flex;flex-direction:column;align-items:stretch;gap:8px}.stack label{font-weight:500;color:var(--hi)}.stack .btn{justify-content:center;margin-top:4px}" +
        "input{min-height:36px;padding:0 10px;border:1px solid var(--outline);border-radius:6px;background:var(--bg);color:var(--text);font:inherit}" +
        "input:focus-visible{outline:3px solid var(--primary);outline-offset:1px}input[aria-invalid=true]{border-color:var(--danger)}" +
        ".card p.error{margin:0;color:var(--danger);font-size:13px}" +
        "input[type=file]{padding:6px 10px}.card p.hint{margin:0;font-size:13px;line-height:18px}.card p.message{color:var(--text);white-space:pre-line}" +
        ".files{margin:12px 0 0;padding-left:20px;overflow-wrap:anywhere}.card p .btn{margin-top:8px}" +
        "@media (max-width:640px){.bar{padding:16px}.actions,.actions .btn{flex:1 1 auto;justify-content:center}}";

    private sealed class NoStoreRedirect(string location) : IResult
    {
        public Task ExecuteAsync(HttpContext ctx)
        {
            ctx.Response.StatusCode = StatusCodes.Status303SeeOther;
            ctx.Response.Headers.Location = location;
            ctx.Response.Headers.CacheControl = "no-store";
            ctx.Response.Headers["Referrer-Policy"] = "no-referrer";
            return Task.CompletedTask;
        }
    }

    private sealed class HtmlPageResult(int status, string html) : IResult
    {
        public Task ExecuteAsync(HttpContext ctx)
        {
            ctx.Response.StatusCode = status;
            ctx.Response.ContentType = "text/html; charset=utf-8";
            ctx.Response.Headers.ContentSecurityPolicy = PageCsp;
            ctx.Response.Headers.XContentTypeOptions = "nosniff";
            ctx.Response.Headers["Referrer-Policy"] = "no-referrer";
            ctx.Response.Headers.CacheControl = "no-store";
            return ctx.Response.WriteAsync(html, ctx.RequestAborted);
        }
    }
}
