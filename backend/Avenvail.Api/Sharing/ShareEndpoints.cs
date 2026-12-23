using System.Globalization;
using System.Security.Cryptography;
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
using Avenvail.Api.Transcription;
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
    private const string CopyScript =
        "(()=>{const b=document.getElementById('copy'),c=document.querySelector('.code code');if(!b||!c)return;const s=b.querySelector('span'),t=s.textContent;let h;b.hidden=false;" +
        "b.addEventListener('click',async()=>{try{await navigator.clipboard.writeText(c.textContent);s.textContent=b.dataset.done}" +
        "catch{const r=document.createRange(),g=getSelection();r.selectNodeContents(c);g.removeAllRanges();g.addRange(r)}clearTimeout(h);h=setTimeout(()=>s.textContent=t,2000)})})()";

    private static readonly string PageCsp =
        $"default-src 'none'; img-src 'self'; media-src 'self'; style-src 'unsafe-inline'; script-src 'sha256-{Convert.ToBase64String(SHA256.HashData(Encoding.UTF8.GetBytes(CopyScript)))}'; base-uri 'none'; form-action 'self'; frame-ancestors 'none'";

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
        app.MapMethods("/s/{token}/raw/{name}", ["GET", "HEAD"], RawAsync);
        app.MapMethods("/s/{token}/thumbnail", ["GET", "HEAD"], ThumbnailAsync);
        app.MapGet("/s/{token}/captions.vtt", CaptionsAsync);
        app.MapMethods("/s/{token}/files/{fileId:guid}", ["GET", "HEAD"], CollectionFileAsync);
        app.MapMethods("/s/{token}/files/{fileId:guid}/thumbnail", ["GET", "HEAD"], CollectionThumbnailAsync);
        app.MapGet("/s/{token}/zip", ZipAsync);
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
            .Include(s => s.File).ThenInclude(f => f!.Blob)
            .Include(s => s.File).ThenInclude(f => f!.Derivatives).ThenInclude(d => d.Blob)
            .Include(s => s.Folder)
            .AsSplitQuery()
            .Where(s => s.TokenHash == hash && s.RevokedAt == null && (s.ExpiresAt == null || s.ExpiresAt > now)
                && (s.FileId == null || s.File!.State == FileState.Active || (s.File.State == FileState.Pending && db.IntakeReservations.Any(r => r.FileId == s.FileId && r.State == ReservationStates.Pending)))
                && (s.FolderId == null || s.Folder!.State == FolderState.Active)
                && (s.FileId != null || s.FolderId != null || s.Files.Any(f => f.File.State == FileState.Active))
                && db.Users.Any(u => u.Id == s.OwnerId && u.DisabledAt == null))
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
        if (share.File is not { State: FileState.Pending } || share.FileId is not { } fileId)
        {
            return (share, null);
        }
        if (!await PendingUploads.WaitForActiveAsync(db, fileId, options, ct))
        {
            return (null, await PendingUploads.ProcessingAsync(db, fileId, ct) ? PendingUploads.Unavailable(ctx) : NotFoundPage(l));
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
        if (share.File is not { } file)
        {
            return NotFoundPage(l);
        }
        return await ServeFileAsync(token, share, file, null, ctx, db, storage, access, l, logger, ct);
    }

    /// <summary>
    /// The file's transcript as WebVTT, for a link that includes captions. Same password, expiry and limit checks as the file;
    /// not counted as a download, and only a current transcript with timings is served.
    /// </summary>
    private static async Task<IResult> CaptionsAsync(string token, HttpContext ctx, AvenvailDbContext db, TranscriptStore store, ShareAccess access, IStringLocalizer<SharePageStrings> l, CancellationToken ct)
    {
        var share = await ResolveShareAsync(db, token, ct);
        if (share is not { File: { State: FileState.Active } file })
        {
            return NotFoundPage(l);
        }
        if (!access.IsUnlocked(ctx, share))
        {
            return ToSharePage(token);
        }
        if (ShareAccess.IsExhausted(share))
        {
            return LimitReachedPage(l);
        }
        if (await CaptionsOfAsync(db, share, ct) is not { } transcript)
        {
            return NotFoundPage(l);
        }
        var document = await store.ReadAsync(db, transcript, ct);
        var headers = ctx.Response.Headers;
        headers.ContentSecurityPolicy = BlobServing.RawContentSecurityPolicy;
        headers.XContentTypeOptions = "nosniff";
        headers.CacheControl = "private, no-store";
        return Results.Text(Subtitles.WebVtt(document), "text/vtt; charset=utf-8", Encoding.UTF8);
    }

    /// <summary>The transcript a link may show as captions: the link includes them, and the file's transcript is current and timed.</summary>
    private static Task<Transcript?> CaptionsOfAsync(AvenvailDbContext db, Share share, CancellationToken ct) =>
        share is { IncludeCaptions: true, FileId: { } fileId }
            ? db.Set<Transcript>().AsNoTracking().SingleOrDefaultAsync(t => t.FileId == fileId && t.State == TranscriptState.Current && t.HasTimings, ct)
            : Task.FromResult<Transcript?>(null);

    private static string CaptionTrack(string token, Transcript? transcript, IStringLocalizer l)
    {
        if (transcript is null)
        {
            return "";
        }
        var language = transcript.OutputLanguage ?? transcript.Language;
        var srclang = language is { Length: > 0 } ? $" srclang=\"{Enc(language)}\"" : "";
        return $"<track kind=\"captions\" src=\"{Enc($"/s/{token}/captions.vtt")}\"{srclang} label=\"{Enc(l["Captions"])}\" default>";
    }

    private static async Task<IResult> ThumbnailAsync(string token, HttpContext ctx, AvenvailDbContext db, IStorageProvider storage, ShareAccess access, IOptions<AvenvailOptions> options, IStringLocalizer<SharePageStrings> l, ILogger<Share> logger, CancellationToken ct)
    {
        var (share, refused) = await ResolveServableAsync(token, ctx, db, options, l, ct);
        if (share is null)
        {
            return refused!;
        }
        if (share.File is not { } file)
        {
            return NotFoundPage(l);
        }
        return await ServeThumbnailAsync(token, share, file, ctx, storage, access, l, logger, ct);
    }

    /// <summary>A share of a folder or several files, unlocked; null result means go ahead.</summary>
    private static async Task<(Share? Share, ShareContents? Contents, IResult? Result)> ResolveCollectionAsync(string token, HttpContext ctx, AvenvailDbContext db, ShareAccess access, IStringLocalizer l, CancellationToken ct)
    {
        var share = await ResolveShareAsync(db, token, ct);
        if (share is null || share.FileId is not null)
        {
            return (null, null, NotFoundPage(l));
        }
        if (!access.IsUnlocked(ctx, share))
        {
            return (null, null, ToSharePage(token));
        }
        return (share, await ShareContents.LoadAsync(db, share, ct), null);
    }

    private static async Task<IResult> CollectionFileAsync(string token, Guid fileId, HttpContext ctx, AvenvailDbContext db, IStorageProvider storage, ShareAccess access, IStringLocalizer<SharePageStrings> l, ILogger<Share> logger, CancellationToken ct)
    {
        var (share, contents, refused) = await ResolveCollectionAsync(token, ctx, db, access, l, ct);
        if (share is null)
        {
            return refused!;
        }
        var file = await contents!.FindAsync(fileId, ct);
        return file is null ? NotFoundPage(l) : await ServeFileAsync(token, share, file, fileId, ctx, db, storage, access, l, logger, ct);
    }

    private static async Task<IResult> CollectionThumbnailAsync(string token, Guid fileId, HttpContext ctx, AvenvailDbContext db, IStorageProvider storage, ShareAccess access, IStringLocalizer<SharePageStrings> l, ILogger<Share> logger, CancellationToken ct)
    {
        var (share, contents, refused) = await ResolveCollectionAsync(token, ctx, db, access, l, ct);
        if (share is null)
        {
            return refused!;
        }
        var file = await contents!.FindAsync(fileId, ct);
        return file is null ? NotFoundPage(l) : await ServeThumbnailAsync(token, share, file, ctx, storage, access, l, logger, ct);
    }

    /// <summary>Everything in the share, or in one of its subfolders, as one ZIP. Counts as one download.</summary>
    private static async Task<IResult> ZipAsync(string token, Guid? folder, HttpContext ctx, AvenvailDbContext db, IStorageProvider storage, ShareAccess access, IStringLocalizer<SharePageStrings> l, ILogger<Share> logger, CancellationToken ct)
    {
        var (share, contents, refused) = await ResolveCollectionAsync(token, ctx, db, access, l, ct);
        if (share is null)
        {
            return refused!;
        }
        if (ShareAccess.IsExhausted(share))
        {
            return LimitReachedPage(l);
        }
        if (folder is { } folderId && (!contents!.IsFolder || !contents.Contains(folderId)))
        {
            return NotFoundPage(l);
        }
        var entries = await contents!.ArchiveAsync(folder, ct);
        if (entries is null)
        {
            return MessagePage(l["TooManyTitle"], l["TooManyHeading"], l["TooManyText", ArchiveStreaming.MaxFiles.ToString("N0", CultureInfo.CurrentCulture)], StatusCodes.Status413PayloadTooLarge);
        }
        if (entries.All(e => e.IsFolder))
        {
            return NotFoundPage(l);
        }
        if (!await ShareAccess.TryCountDownloadAsync(db, share, ct))
        {
            return LimitReachedPage(l);
        }
        await ArchiveStreaming.WriteAsync(ctx, storage, contents.ArchiveName(folder), entries, logger, ct);
        return Results.Empty;
    }

    /// <param name="fileId">Set for a file of a folder or multi-file share, whose download grant is per file.</param>
    private static async Task<IResult> ServeFileAsync(string token, Share share, StoredFile file, Guid? fileId, HttpContext ctx, AvenvailDbContext db, IStorageProvider storage, ShareAccess access, IStringLocalizer l, ILogger logger, CancellationToken ct)
    {
        if (!access.IsUnlocked(ctx, share))
        {
            return ToSharePage(token);
        }
        var isGet = HttpMethods.IsGet(ctx.Request.Method);
        Func<ReadRange?, CancellationToken, Task<bool>>? admit = null;
        if (share.MaxDownloads is not null)
        {
            var grant = access.DownloadGrant(ctx, share, fileId);
            if (ShareAccess.IsExhausted(share) && grant is null)
            {
                return LimitReachedPage(l);
            }
            if (isGet)
            {
                admit = async (served, c) =>
                {
                    if (grant is not null && ShareAccess.IsContinuation(served) && access.TryResume(grant, file.Size, served!.Value.Length))
                    {
                        return true;
                    }
                    if (!await ShareAccess.TryCountDownloadAsync(db, share, c))
                    {
                        return false;
                    }
                    access.GrantDownload(ctx, share, token, file.Size, fileId);
                    return true;
                };
            }
            else if (ShareAccess.IsExhausted(share))
            {
                return LimitReachedPage(l);
            }
        }
        else if (isGet && !ShareAccess.IsPagePreview(ctx.Request) && !ShareAccess.IsPreviewBot(ctx.Request))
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
        if (!await BlobServing.ServeAsync(ctx, storage, file, isPublic: !IsProtected(share), share.ExpiresAt, logger, ct, admit))
        {
            return LimitReachedPage(l);
        }
        return Results.Empty;
    }

    private static async Task<IResult> ServeThumbnailAsync(string token, Share share, StoredFile file, HttpContext ctx, IStorageProvider storage, ShareAccess access, IStringLocalizer l, ILogger logger, CancellationToken ct)
    {
        if (!access.IsUnlocked(ctx, share))
        {
            return ToSharePage(token);
        }
        if (ShareAccess.IsExhausted(share))
        {
            return LimitReachedPage(l);
        }
        if (!await BlobServing.ServeThumbnailAsync(ctx, storage, file, isPublic: !IsProtected(share), share.ExpiresAt, logger, ct, allowOriginal: share.MaxDownloads is null))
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

    private static async Task<IResult> SharePageAsync(string token, HttpContext ctx, AvenvailDbContext db, IStorageProvider storage, ShareAccess access, IOptions<AvenvailOptions> options, TimeZoneResolver zones, IStringLocalizer<SharePageStrings> l, CancellationToken ct)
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
        if (share.File is null)
        {
            return await CollectionPageAsync(token, share, ctx, db, options.Value, zones, l, ct);
        }
        if (share.File.State == FileState.Pending)
        {
            return Page(l["ProcessingTitle"], "<meta http-equiv=\"refresh\" content=\"3\">",
                $"<main class=\"card\"><h1>{Enc(l["ProcessingHeading"])}</h1><p>{Enc(l["ProcessingText"])}</p></main>");
        }
        var file = share.File;
        var o = options.Value;
        var media = o.Url(MediaPath(token, file));
        var rawPath = $"/s/{token}/raw"; // Relative in the page so CSP 'self' holds behind any host name.
        var name = Enc(file.DisplayName);
        var (_, inline) = ContentTypes.ServingPolicy(file.MimeType);
        var limited = share.MaxDownloads is not null;
        var thumbnail = file.Derivatives.FirstOrDefault(d => d.Kind == DerivativeKinds.Thumbnail);
        if (!ShareAccess.IsPreviewBot(ctx.Request))
        {
            await ShareAccess.CountViewAsync(db, share, ct);
        }

        var embed = await ShareEmbeds.LoadAsync(db, share.OwnerId, ct);
        var meta = new StringBuilder();
        string? summaryText = null;
        string preview;
        var details = Enc(FormatBytes(l, file.Size));
        var openLabel = l["OpenOriginal"];
        TextPreview? text = null;
        if (limited)
        {
            // Every fetch of the file counts toward the limit, so the page shows at most the thumbnail.
            meta.Append("<meta property=\"og:type\" content=\"website\">");
            if (thumbnail is not null)
            {
                ImageTags(meta, o.Url($"/s/{token}/thumbnail"), thumbnail.ContentType, thumbnail.Width, thumbnail.Height, file.DisplayName);
                preview = $"<img src=\"{Enc($"/s/{token}/thumbnail")}\" alt=\"{name}\">";
            }
            else
            {
                preview = $"<div class=\"placeholder\">{FileIcon}<span>{Enc(l["NoPreview"])}</span></div>";
            }
        }
        else if (TextPreview.Supports(file.MimeType) && file.Blob is { } blob && (text = await TextPreview.ReadAsync(storage, blob, file.MimeType, ct)) is not null)
        {
            meta.Append("<meta property=\"og:type\" content=\"website\"><meta name=\"twitter:card\" content=\"summary\">");
            summaryText = text.Summary();
            var language = CodeLanguages.ForFileName(file.DisplayName);
            var html = CodeHighlighter.Render(text.Text, language, out var lines);
            var wrap = language is null or { Syntax: CodeSyntax.Markdown };
            var digits = Math.Max(2, lines.ToString(CultureInfo.InvariantCulture).Length);
            preview = $"<pre class=\"code{(wrap ? " wrap" : "")}\" style=\"--digits:{digits.ToString(CultureInfo.InvariantCulture)}\"><code>{html}</code></pre>";
            if (text.Truncated)
            {
                preview += $"<p class=\"truncated\">{Enc(l["TextTruncated", FormatBytes(l, TextPreview.MaxBytes)])}</p>";
            }
            details = Enc(language?.Label ?? l["PlainText"]) + " · " + details;
            if (!text.Truncated)
            {
                details += " · " + Enc(lines == 1 ? l["LineCountOne"] : l["LineCount", lines.ToString("N0", CultureInfo.CurrentCulture)]);
            }
            openLabel = l["Raw"];
        }
        else if (ContentTypes.IsImage(file.MimeType))
        {
            var original = thumbnail is null || ShowsOriginal(file);
            meta.Append("<meta property=\"og:type\" content=\"website\">");
            ImageTags(meta, original ? media : o.Url($"/s/{token}/thumbnail"), original ? file.MimeType : thumbnail!.ContentType,
                original ? file.Width : thumbnail!.Width, original ? file.Height : thumbnail!.Height, file.DisplayName);
            preview = $"<img src=\"{Enc(rawPath)}\" alt=\"{name}\">";
        }
        else if (ContentTypes.IsVideo(file.MimeType))
        {
            meta.Append($"<meta property=\"og:type\" content=\"video.other\"><meta property=\"og:video\" content=\"{Enc(media)}\"><meta property=\"og:video:type\" content=\"{Enc(file.MimeType)}\">");
            if (media.StartsWith("https:", StringComparison.Ordinal))
            {
                meta.Append($"<meta property=\"og:video:secure_url\" content=\"{Enc(media)}\">");
            }
            if (file is { Width: { } vw, Height: { } vh })
            {
                meta.Append(CultureInfo.InvariantCulture, $"<meta property=\"og:video:width\" content=\"{vw}\"><meta property=\"og:video:height\" content=\"{vh}\">");
            }
            if (thumbnail is not null)
            {
                ImageTags(meta, o.Url($"/s/{token}/thumbnail"), thumbnail.ContentType, thumbnail.Width, thumbnail.Height, file.DisplayName);
            }
            else
            {
                meta.Append("<meta name=\"twitter:card\" content=\"summary\">");
            }
            var poster = thumbnail is null ? "" : $" poster=\"{Enc($"/s/{token}/thumbnail")}\"";
            var track = CaptionTrack(token, await CaptionsOfAsync(db, share, ct), l);
            preview = $"<video src=\"{Enc(rawPath)}\" controls preload=\"metadata\"{poster}>{track}</video>";
        }
        else if (ContentTypes.IsAudio(file.MimeType))
        {
            var track = CaptionTrack(token, await CaptionsOfAsync(db, share, ct), l);
            meta.Append($"<meta property=\"og:type\" content=\"website\"><meta property=\"og:audio\" content=\"{Enc(media)}\"><meta property=\"og:audio:type\" content=\"{Enc(file.MimeType)}\">");
            if (thumbnail is not null)
            {
                ImageTags(meta, o.Url($"/s/{token}/thumbnail"), thumbnail.ContentType, thumbnail.Width, thumbnail.Height, file.DisplayName);
                preview = $"<div class=\"placeholder\"><img class=\"cover\" src=\"{Enc($"/s/{token}/thumbnail")}\" alt=\"\"><audio src=\"{Enc(rawPath)}\" controls preload=\"metadata\">{track}</audio></div>";
            }
            else
            {
                meta.Append("<meta name=\"twitter:card\" content=\"summary\">");
                preview = $"<div class=\"placeholder\">{FileIcon}<audio src=\"{Enc(rawPath)}\" controls preload=\"metadata\">{track}</audio></div>";
            }
        }
        else if (thumbnail is not null)
        {
            meta.Append("<meta property=\"og:type\" content=\"website\">");
            ImageTags(meta, o.Url($"/s/{token}/thumbnail"), thumbnail.ContentType, thumbnail.Width, thumbnail.Height, file.DisplayName);
            preview = $"<img class=\"page\" src=\"{Enc($"/s/{token}/thumbnail")}\" alt=\"{Enc(l["PreviewOf", file.DisplayName])}\">";
        }
        else
        {
            meta.Append("<meta property=\"og:type\" content=\"website\">");
            preview = $"<div class=\"placeholder\">{FileIcon}<span>{Enc(l["NoPreview"])}</span></div>";
        }

        details += LinkDetails(l, share);
        var copyable = text is { Truncated: false };
        var actions = $"<a class=\"btn primary\" href=\"{Enc(rawPath)}?download=1\">{DownloadIcon}{Enc(l["Download"])}</a>" +
            (copyable ? $"<button type=\"button\" class=\"btn\" id=\"copy\" data-done=\"{Enc(l["Copied"])}\" hidden>{CopyIcon}<span aria-live=\"polite\">{Enc(l["CopyText"])}</span></button>" : "") +
            (inline && !limited ? $"<a class=\"btn\" href=\"{Enc(rawPath)}\">{Enc(openLabel)}</a>" : "");
        var head = "";
        if (embed.Enabled)
        {
            var owner = await OwnerAsync(db, zones, share.OwnerId, ct);
            head = ShareEmbeds.TextTags(embed, ShareEmbeds.FileValues(file, owner.Name, FormatBytes(l, file.Size), owner.Zone), file.DisplayName, summaryText, o.Url($"/s/{token}")) + meta;
        }
        return Page(file.DisplayName, head,
            $"<main class=\"share\"><div class=\"bar head\"><div class=\"info\"><h1>{name}</h1><p>{details}</p></div><div class=\"actions\">{actions}</div></div>" +
            $"<figure class=\"preview{(text is null ? "" : " text")}\">{preview}</figure></main>" +
            (copyable ? $"<script>{CopyScript}</script>" : ""));
    }

    /// <summary>Largest image a preview links to as is; bigger ones use the thumbnail so apps don't give up fetching it.</summary>
    public const long MaxOriginalPreviewBytes = 10L * 1024 * 1024;

    private static readonly HashSet<string> OriginalPreviewTypes = ["image/jpeg", "image/png", "image/gif", "image/webp"];

    /// <summary>Previews show the full image, so screenshots stay sharp and GIFs animate, unless it's too big or a type apps can't show.</summary>
    internal static bool ShowsOriginal(StoredFile file) => OriginalPreviewTypes.Contains(file.MimeType) && file.Size <= MaxOriginalPreviewBytes;

    private static readonly Dictionary<string, string> MediaExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ["image/gif"] = ".gif",
        ["image/png"] = ".png",
        ["image/jpeg"] = ".jpg",
        ["image/webp"] = ".webp",
        ["image/avif"] = ".avif",
        ["video/mp4"] = ".mp4",
        ["video/webm"] = ".webm",
        ["video/quicktime"] = ".mov",
        ["video/x-matroska"] = ".mkv",
        ["audio/mpeg"] = ".mp3",
        ["audio/ogg"] = ".ogg",
        ["audio/wav"] = ".wav",
        ["audio/flac"] = ".flac",
        ["audio/mp4"] = ".m4a",
    };

    /// <summary>
    /// The file's bytes under a path ending in its real extension. Discord only plays a GIF or animated WebP
    /// preview when the URL ends in one, so /raw alone shows a still frame.
    /// </summary>
    internal static string MediaPath(string token, StoredFile file)
    {
        if (!MediaExtensions.TryGetValue(file.MimeType, out var extension))
        {
            return $"/s/{token}/raw";
        }
        var stem = Path.GetFileNameWithoutExtension(file.DisplayName);
        return $"/s/{token}/raw/{Uri.EscapeDataString((string.IsNullOrWhiteSpace(stem) ? "file" : stem) + extension)}";
    }

    private static void ImageTags(StringBuilder meta, string url, string type, int? width, int? height, string alt)
    {
        meta.Append($"<meta property=\"og:image\" content=\"{Enc(url)}\"><meta property=\"og:image:type\" content=\"{Enc(type)}\"><meta property=\"og:image:alt\" content=\"{Enc(alt)}\">");
        if (width is { } w && height is { } h)
        {
            meta.Append(CultureInfo.InvariantCulture, $"<meta property=\"og:image:width\" content=\"{w}\"><meta property=\"og:image:height\" content=\"{h}\">");
        }
        meta.Append($"<meta name=\"twitter:card\" content=\"summary_large_image\"><meta name=\"twitter:image\" content=\"{Enc(url)}\">");
    }

    private static async Task<(string Name, TimeZoneInfo Zone)> OwnerAsync(AvenvailDbContext db, TimeZoneResolver zones, Guid ownerId, CancellationToken ct)
    {
        var owner = await db.Users.AsNoTracking().Where(u => u.Id == ownerId).Select(u => new { u.UserName, u.TimeZone }).SingleOrDefaultAsync(ct);
        return (owner?.UserName ?? "", zones.ForAccount(owner?.TimeZone).Zone);
    }

    /// <summary>Expiry and downloads left, each after a separator.</summary>
    private static string LinkDetails(IStringLocalizer l, Share share)
    {
        var details = "";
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
        return details;
    }

    public const int CollectionPageSize = 100;

    /// <summary>The list page of a folder or multi-file share: subfolders, files with thumbnails and a download each, and Download all.</summary>
    private static async Task<IResult> CollectionPageAsync(string token, Share share, HttpContext ctx, AvenvailDbContext db, AvenvailOptions o, TimeZoneResolver zones, IStringLocalizer l, CancellationToken ct)
    {
        var contents = await ShareContents.LoadAsync(db, share, ct);
        Guid? folderId = null;
        if (Guid.TryParse(ctx.Request.Query["folder"], out var requested) && requested != share.FolderId)
        {
            if (!contents.IsFolder || !contents.Contains(requested))
            {
                return NotFoundPage(l);
            }
            folderId = requested;
        }
        var page = int.TryParse(ctx.Request.Query["page"], NumberStyles.None, CultureInfo.InvariantCulture, out var p) && p > 1 ? p : 1;
        var (count, size) = await contents.TotalsAsync(folderId, ct);
        if (count == 0 && !contents.IsFolder)
        {
            return NotFoundPage(l);
        }
        var listing = await contents.ListAsync(folderId, (page - 1) * CollectionPageSize, CollectionPageSize, ct);
        var pages = Math.Max(1, (listing.TotalEntries + CollectionPageSize - 1) / CollectionPageSize);
        if (page > pages)
        {
            return NotFoundPage(l);
        }
        if (folderId is null && page == 1 && !ShareAccess.IsPreviewBot(ctx.Request))
        {
            await ShareAccess.CountViewAsync(db, share, ct);
        }

        var basePath = $"/s/{token}";
        var title = share.Folder?.Name ?? (count == 1 ? l["FileCountOne"] : l["FileCount", count.ToString("N0", CultureInfo.CurrentCulture)]);
        var limited = share.MaxDownloads is not null;
        var summary = share.Folder is null
            ? FormatBytes(l, size)
            : (count == 1 ? l["FileCountOne"].Value : l["FileCount", count.ToString("N0", CultureInfo.CurrentCulture)].Value) + " · " + FormatBytes(l, size);
        var meta = new StringBuilder();
        var embed = await ShareEmbeds.LoadAsync(db, share.OwnerId, ct);
        if (embed.Enabled)
        {
            var owner = await OwnerAsync(db, zones, share.OwnerId, ct);
            var values = ShareEmbeds.CollectionValues(title, FormatBytes(l, size), share.CreatedAt, owner.Name, owner.Zone);
            meta.Append(ShareEmbeds.TextTags(embed, values, title, null, o.Url(basePath)))
                .Append("<meta property=\"og:type\" content=\"website\">");
            if (await contents.PreviewFileAsync(ct) is { } previewId)
            {
                var image = o.Url($"{basePath}/files/{previewId}/thumbnail");
                meta.Append($"<meta property=\"og:image\" content=\"{Enc(image)}\"><meta name=\"twitter:card\" content=\"summary_large_image\"><meta name=\"twitter:image\" content=\"{Enc(image)}\">");
            }
        }
        var details = Enc(summary) + LinkDetails(l, share);
        var zipPath = folderId is { } f ? $"{basePath}/zip?folder={f}" : $"{basePath}/zip";
        var actions = count == 0 ? "" :
            $"<a class=\"btn primary\" href=\"{Enc(zipPath)}\" download>{DownloadIcon}{Enc(folderId is null ? l["DownloadAll"] : l["DownloadFolder"])}</a>";

        var body = new StringBuilder();
        body.Append("<main class=\"share list\">")
            .Append($"<div class=\"bar head\"><div class=\"info\"><h1>{Enc(title)}</h1><p>{details}</p>");
        if (limited && count > 1)
        {
            body.Append($"<p class=\"hint\">{Enc(l["LimitCountsEach"])}</p>");
        }
        body.Append($"</div><div class=\"actions\">{actions}</div></div>");

        if (folderId is { } current)
        {
            body.Append($"<nav class=\"crumbs\" aria-label=\"{Enc(l["FolderPath"])}\"><ol><li><a href=\"{Enc(basePath)}\">{Enc(share.Folder!.Name)}</a></li>");
            var path = contents.PathTo(current);
            foreach (var crumb in path.Skip(1))
            {
                body.Append(crumb.Id == current
                    ? $"<li aria-current=\"page\">{Enc(crumb.Name)}</li>"
                    : $"<li><a href=\"{Enc($"{basePath}?folder={crumb.Id}")}\">{Enc(crumb.Name)}</a></li>");
            }
            body.Append("</ol></nav>");
        }

        if (listing.TotalEntries == 0)
        {
            body.Append($"<p class=\"empty\">{Enc(l["FolderEmpty"])}</p>");
        }
        else
        {
            body.Append("<ul class=\"items\">");
            foreach (var sub in listing.Folders)
            {
                var href = Enc($"{basePath}?folder={sub.Id}");
                body.Append($"<li class=\"item\"><a class=\"thumb\" href=\"{href}\" tabindex=\"-1\" aria-hidden=\"true\">{FolderIcon}</a>")
                    .Append($"<div class=\"meta\"><a class=\"name\" href=\"{href}\">{Enc(sub.Name)}</a><span>{Enc(l["Folder"])}</span></div></li>");
            }
            foreach (var item in listing.Files)
            {
                var filePath = $"{basePath}/files/{item.Id}";
                var name = Enc(item.Name);
                var thumb = item.HasThumbnail || (!limited && ContentTypes.IsImage(item.MimeType))
                    ? $"<img src=\"{Enc(filePath)}/thumbnail\" alt=\"\" loading=\"lazy\">"
                    : FileIcon;
                var (_, inline) = ContentTypes.ServingPolicy(item.MimeType);
                var open = inline && !limited ? Enc(filePath) : Enc(filePath + "?download=1");
                body.Append($"<li class=\"item\"><a class=\"thumb\" href=\"{open}\" tabindex=\"-1\" aria-hidden=\"true\">{thumb}</a>")
                    .Append($"<div class=\"meta\"><a class=\"name\" href=\"{open}\">{name}</a><span>{Enc(FormatBytes(l, item.Size))}</span></div>")
                    .Append($"<a class=\"btn icon\" href=\"{Enc(filePath)}?download=1\" aria-label=\"{Enc(l["DownloadFile", item.Name])}\" title=\"{Enc(l["Download"])}\">{DownloadIcon}</a></li>");
            }
            body.Append("</ul>");
        }

        if (pages > 1)
        {
            var pageBase = folderId is { } pf ? $"{basePath}?folder={pf}&page=" : $"{basePath}?page=";
            body.Append($"<nav class=\"pages\" aria-label=\"{Enc(l["Pages"])}\">");
            body.Append(page > 1 ? $"<a class=\"btn\" href=\"{Enc(pageBase + (page - 1).ToString(CultureInfo.InvariantCulture))}\" rel=\"prev\">{Enc(l["PreviousPage"])}</a>" : "<span></span>");
            body.Append($"<span>{Enc(l["PageOf", page.ToString(CultureInfo.CurrentCulture), pages.ToString(CultureInfo.CurrentCulture)])}</span>");
            body.Append(page < pages ? $"<a class=\"btn\" href=\"{Enc(pageBase + (page + 1).ToString(CultureInfo.InvariantCulture))}\" rel=\"next\">{Enc(l["NextPage"])}</a>" : "<span></span>");
            body.Append("</nav>");
        }
        body.Append("</main>");
        return Page(title, meta.ToString(), body.ToString());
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
            $"<title>{Enc(title)}</title>{head}<style>{Styles}</style></head><body><header>{Logo}</header>{body}");

    private const string Logo =
        "<span class=\"logo\"><svg viewBox=\"0 0 64 64\" aria-hidden=\"true\"><path d=\"M7 51L25 13L43 51H34L25 29L15 51Z\"/><path d=\"M34 13L45 35L56 13H64L45 54L27 13Z\" opacity=\".65\"/></svg>avenvail</span>";

    private const string FileIcon =
        "<svg class=\"icon\" viewBox=\"0 0 24 24\" aria-hidden=\"true\"><path d=\"M15 2H6a2 2 0 0 0-2 2v16a2 2 0 0 0 2 2h12a2 2 0 0 0 2-2V7Z\"/><path d=\"M14 2v4a2 2 0 0 0 2 2h4\"/></svg>";

    private const string FolderIcon =
        "<svg class=\"icon\" viewBox=\"0 0 24 24\" aria-hidden=\"true\"><path d=\"M20 20a2 2 0 0 0 2-2V8a2 2 0 0 0-2-2h-7.9a2 2 0 0 1-1.69-.9L9.6 3.9A2 2 0 0 0 7.93 3H4a2 2 0 0 0-2 2v13a2 2 0 0 0 2 2Z\"/></svg>";

    private const string CopyIcon =
        "<svg viewBox=\"0 0 24 24\" aria-hidden=\"true\"><rect width=\"14\" height=\"14\" x=\"8\" y=\"8\" rx=\"2\" ry=\"2\"/><path d=\"M4 16c-1.1 0-2-.9-2-2V4c0-1.1.9-2 2-2h10c1.1 0 2 .9 2 2\"/></svg>";

    private const string DownloadIcon =
        "<svg viewBox=\"0 0 24 24\" aria-hidden=\"true\"><path d=\"M12 15V3\"/><path d=\"M21 15v4a2 2 0 0 1-2 2H5a2 2 0 0 1-2-2v-4\"/><path d=\"m7 10 5 5 5-5\"/></svg>";

    // Mirrors the dashboard tokens in frontend/app/assets/css/main.css.
    private const string Styles =
        ":root{color-scheme:light dark;--bg:#fff;--muted:#f7f7f9;--elevated:#f0f0f3;--border:#e4e4e7;--text:#27272a;--hi:#18181b;--dim:#62626e;" +
        "--logo:#7560c5;--primary:#6c56bb;--primary-hover:#59439f;--on-primary:#fff;--danger:#b91c1c;--danger-hover:#991b1b;--outline:#85858f;" +
        "--c-cm:#6e7781;--c-kw:#cf222e;--c-st:#0a3069;--c-nu:#0550ae;--c-fn:#8250df;--c-ke:#0550ae;--c-va:#953800;--c-tg:#116329;--c-in:#116329;--c-in-bg:#dafbe1;--c-de:#82071e;--c-de-bg:#ffebe9}" +
        "@media (prefers-color-scheme:dark){:root{--bg:#101014;--muted:#15151a;--elevated:#1c1c23;--border:#2c2c34;--text:#e4e4e7;--hi:#fafafa;--dim:#a1a1aa;" +
        "--logo:#a394e9;--primary:#a394e9;--primary-hover:#beb1f5;--on-primary:#18181b;--danger:#fca5a5;--danger-hover:#fecaca;--outline:#777782;" +
        "--c-cm:#8b949e;--c-kw:#ff7b72;--c-st:#a5d6ff;--c-nu:#79c0ff;--c-fn:#d2a8ff;--c-ke:#79c0ff;--c-va:#ffa657;--c-tg:#7ee787;--c-in:#aff5b4;--c-in-bg:#12261e;--c-de:#ffdcd7;--c-de-bg:#3c1618}}" +
        "*{box-sizing:border-box}" +
        "body{margin:0;min-height:100vh;display:flex;flex-direction:column;align-items:center;gap:24px;padding:16px 16px 48px;background:var(--muted);color:var(--text);" +
        "font:14px/1.57 \"Inter Variable\",Inter,ui-sans-serif,system-ui,-apple-system,\"Segoe UI\",Roboto,sans-serif;-webkit-font-smoothing:antialiased}" +
        "header{width:100%;max-width:1040px}" +
        "footer{margin-top:auto;font-size:12px;color:var(--dim)}footer a{color:inherit}" +
        ".logo{display:inline-flex;align-items:center;gap:8px;font-weight:600;font-size:16px;letter-spacing:-.01em;color:var(--hi)}" +
        ".logo svg{width:24px;height:24px;fill:var(--logo)}" +
        "main{width:100%;max-width:1040px;background:var(--bg);border:1px solid var(--border);border-radius:12px;overflow:hidden}" +
        ".preview{margin:0;background:var(--elevated);display:grid;place-items:center;min-height:240px}" +
        ".preview img,.preview video{display:block;max-width:100%;max-height:72vh;object-fit:contain}" +
        ".preview img.page{margin:24px auto;max-width:calc(100% - 48px);border:1px solid var(--border);border-radius:4px}" +
        ".placeholder{display:flex;flex-direction:column;align-items:center;gap:12px;padding:48px 16px;color:var(--dim)}" +
        ".placeholder audio{width:min(480px,100%)}" +
        ".placeholder img.cover{width:min(320px,100%);height:auto;border-radius:8px}" +
        ".icon{width:48px;height:48px;fill:none;stroke:currentColor;stroke-width:1.5;stroke-linecap:round;stroke-linejoin:round}" +
        ".bar{display:flex;flex-wrap:wrap;align-items:center;gap:12px 24px;padding:16px 20px;border-top:1px solid var(--border)}" +
        ".info{flex:1 1 240px;min-width:0}" +
        "h1{margin:0;font-size:15px;line-height:22px;font-weight:600;color:var(--hi);overflow-wrap:anywhere}" +
        "p{margin:4px 0 0;color:var(--dim);font-size:13px;line-height:18px;font-variant-numeric:tabular-nums}" +
        ".actions{display:flex;flex-wrap:wrap;gap:8px}" +
        ".btn{display:inline-flex;align-items:center;gap:6px;min-height:36px;padding:0 14px;border-radius:6px;font:inherit;font-weight:500;text-decoration:none;cursor:pointer;" +
        "border:1px solid var(--outline);background:var(--bg);color:var(--text)}" +
        ".btn:hover{background:var(--elevated)}.btn[hidden]{display:none}" +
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
        ".bar.head{border-top:0;border-bottom:1px solid var(--border)}.list .head p.hint{margin-top:2px}" +
        ".crumbs{padding:10px 20px;border-bottom:1px solid var(--border);font-size:13px}.crumbs ol{display:flex;flex-wrap:wrap;gap:4px;margin:0;padding:0;list-style:none}" +
        ".crumbs li{display:flex;gap:4px;color:var(--hi);font-weight:500;overflow-wrap:anywhere}.crumbs li+li::before{content:\"/\";color:var(--dim);font-weight:400}.crumbs a{color:var(--dim);font-weight:400;text-decoration:none}.crumbs a:hover{color:var(--hi);text-decoration:underline}" +
        ".items{margin:0;padding:0;list-style:none}.item{display:flex;align-items:center;gap:12px;padding:8px 20px;border-bottom:1px solid var(--border)}.item:last-child{border-bottom:0}.item:hover{background:var(--muted)}" +
        ".thumb{flex:none;display:grid;place-items:center;width:40px;height:40px;border-radius:6px;border:1px solid var(--border);background:var(--elevated);color:var(--dim);overflow:hidden}" +
        ".thumb img{width:100%;height:100%;object-fit:cover}.thumb .icon{width:20px;height:20px}" +
        ".meta{flex:1;min-width:0;display:flex;flex-direction:column}.meta .name{color:var(--hi);font-weight:500;text-decoration:none;overflow:hidden;text-overflow:ellipsis;white-space:nowrap}.meta .name:hover{text-decoration:underline}" +
        ".meta span{color:var(--dim);font-size:13px;line-height:18px;font-variant-numeric:tabular-nums}" +
        ".btn.icon{min-height:32px;width:32px;padding:0;justify-content:center;border-color:transparent;background:transparent;color:var(--dim)}.btn.icon:hover{background:var(--elevated);color:var(--hi)}" +
        ".empty{padding:32px 20px;text-align:center}" +
        ".pages{display:flex;align-items:center;justify-content:space-between;gap:12px;padding:12px 20px;border-top:1px solid var(--border);color:var(--dim);font-size:13px;font-variant-numeric:tabular-nums}" +
        ".preview.text{display:block;place-items:normal;min-height:0;background:var(--bg)}" +
        ".code{margin:0;padding:12px 0;overflow-x:auto;color:var(--text);font:13px/20px \"JetBrains Mono Variable\",\"JetBrains Mono\",ui-monospace,SFMono-Regular,Menlo,Consolas,monospace;font-variant-ligatures:none;tab-size:4;counter-reset:line}" +
        ".code code{display:block;min-width:max-content;font:inherit}.code.wrap code{min-width:0}" +
        ".code .line{display:block;white-space:pre;padding-right:20px}" +
        ".code .line::before{counter-increment:line;content:counter(line);position:sticky;left:0;display:inline-block;box-sizing:content-box;width:calc(var(--digits)*1ch);padding:0 16px;margin-right:4px;text-align:right;color:var(--dim);background:var(--bg);user-select:none;-webkit-user-select:none}" +
        ".code.wrap .line{position:relative;white-space:pre-wrap;overflow-wrap:anywhere;padding-left:calc(var(--digits)*1ch + 36px)}.code.wrap .line::before{position:absolute;top:0;left:0}" +
        ".code .cm{color:var(--c-cm)}.code .kw{color:var(--c-kw)}.code .st{color:var(--c-st)}.code .nu,.code .co,.code .at{color:var(--c-nu)}.code .fn{color:var(--c-fn)}" +
        ".code .ke{color:var(--c-ke)}.code .va{color:var(--c-va)}.code .tg{color:var(--c-tg)}.code .hd{color:var(--hi);font-weight:600}" +
        ".code .in{color:var(--c-in);background:var(--c-in-bg)}.code .de{color:var(--c-de);background:var(--c-de-bg)}" +
        ".truncated{margin:0;padding:10px 20px;border-top:1px solid var(--border)}" +
        "@media (max-width:640px){.code .line::before{padding:0 10px}.code.wrap .line{padding-left:calc(var(--digits)*1ch + 24px)}.bar{padding:16px}.actions,.actions .btn{flex:1 1 auto;justify-content:center}.item,.crumbs,.pages{padding-inline:16px}}";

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
            var source = Instance.InstanceEndpoints.SourceInfo(ctx.RequestServices.GetRequiredService<IOptions<AvenvailOptions>>().Value);
            var l = ctx.RequestServices.GetRequiredService<IStringLocalizer<SharePageStrings>>();
            return ctx.Response.WriteAsync($"{html}<footer><a href=\"{Enc(source.Url)}\">{Enc(l["SourceCode"])}</a></footer></body></html>", ctx.RequestAborted);
        }
    }
}
