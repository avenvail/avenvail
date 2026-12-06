using System.Globalization;
using System.Security.Claims;
using System.Text;
using System.Threading.RateLimiting;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Localization;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Primitives;
using Microsoft.Net.Http.Headers;
using Avenvail.Api.Common;
using Avenvail.Api.Configuration;
using Avenvail.Api.Data;
using Avenvail.Api.Files;
using Avenvail.Api.Security;
using Avenvail.Api.Storage;
using Avenvail.Api.Workflows;
using static Avenvail.Api.Sharing.ShareEndpoints;

namespace Avenvail.Api.Sharing;

/// <summary>
/// Upload requests: links that let people without an account send files into the owner's library. Uploads go
/// through intake like any other, so intake workflows, staging limits and duplicate notes all apply.
/// </summary>
public static class UploadLinkEndpoints
{
    public const string RateLimit = "upload-link";
    public const string TokenPurpose = "Avenvail.UploadLinks.Token.v1";
    public const int MaxFilesPerRequest = 20;
    public const int MaxTitleLength = 200;
    public const int MaxMessageLength = 2000;
    public const int MaxFilesLimit = 10_000;
    public const int RequestsPerMinute = 10;

    private const long MultipartOverhead = 64 * 1024;

    /// <param name="Files">Files received.</param>
    /// <param name="Arriving">Files still being uploaded. They count against <paramref name="MaxFiles"/>.</param>
    public sealed record UploadLinkItem(
        Guid Id, string Url, string Title, string? Message, Guid? FolderId, DateTime CreatedAt, DateTime? ExpiresAt, DateTime? RevokedAt,
        int? MaxFiles, long? MaxFileBytes, long? MaxTotalBytes, IReadOnlyList<string> FileTypes, int Files, int Arriving, long Bytes, DateTime? LastUsedAt, bool Active);

    private sealed record Received(int Files, long Bytes, DateTime? LastUsedAt);

    public sealed record UploadLinkPage(IReadOnlyList<UploadLinkItem> Items, string? NextCursor);

    /// <param name="Title">Shown to uploaders as the page heading.</param>
    /// <param name="Message">Shown under the heading.</param>
    /// <param name="FolderId">Folder the uploads are filed into; the top of the library when left out.</param>
    /// <param name="MaxFiles">The link stops accepting files after this many.</param>
    /// <param name="MaxFileBytes">Largest file the link accepts, at most the server's upload limit.</param>
    /// <param name="MaxTotalBytes">The link stops accepting files once they add up to this many bytes.</param>
    /// <param name="FileTypes">Kinds of files (image, video, audio, document, text, archive) or MIME types such as image/png or image/*. Empty accepts every type.</param>
    public sealed record CreateUploadLinkRequest(string Title, string? Message = null, Guid? FolderId = null, DateTime? ExpiresAt = null, int? MaxFiles = null, long? MaxFileBytes = null, IReadOnlyList<string>? FileTypes = null, long? MaxTotalBytes = null);

    public static void AddUploadLinkRateLimit(this RateLimiterOptions o) =>
        o.AddPolicy(RateLimit, ctx => RateLimitPartition.GetFixedWindowLimiter(
            ctx.Connection.RemoteIpAddress?.ToString() ?? "unknown",
            _ => new FixedWindowRateLimiterOptions { PermitLimit = RequestsPerMinute, Window = TimeSpan.FromMinutes(1) }));

    public static void MapUploadLinkEndpoints(this IEndpointRouteBuilder app)
    {
        app.MapGet("/api/v1/upload-links", ListAsync).RequireAuthorization(AuthPolicies.FilesRead).WithName("ListUploadLinks").WithSummary("List upload requests").Produces<UploadLinkPage>();
        app.MapPost("/api/v1/upload-links", CreateAsync).RequireAuthorization(AuthPolicies.FilesWrite).DisableAntiforgery().WithName("CreateUploadLink").WithSummary("Create an upload request").Produces<UploadLinkItem>(StatusCodes.Status201Created);
        app.MapDelete("/api/v1/upload-links/{id:guid}", RevokeAsync).RequireAuthorization(AuthPolicies.FilesWrite).DisableAntiforgery().WithName("RevokeUploadLink").WithSummary("Revoke an upload request").Produces(StatusCodes.Status204NoContent);

        app.MapGet("/u/{token}", PageAsync);
        app.MapPost("/u/{token}", ReceiveAsync).RequireRateLimiting(RateLimit).DisableAntiforgery();
    }

    private static IDataProtector Protector(IDataProtectionProvider provider) => provider.CreateProtector(TokenPurpose);

    private static UploadLinkItem Item(UploadLink link, Received? received, IDataProtector protector, AvenvailOptions options)
    {
        received ??= new Received(0, 0, null);
        return new(
            link.Id, options.Url($"/u/{protector.Unprotect(link.ProtectedToken)}"), link.Title, link.Message, link.FolderId, link.CreatedAt, link.ExpiresAt, link.RevokedAt,
            link.MaxFiles, link.MaxFileBytes, link.MaxTotalBytes, link.AllowedTypes ?? [], received.Files, Math.Max(0, link.FileCount - received.Files), received.Bytes, received.LastUsedAt, IsOpen(link, received.Bytes, DateTime.UtcNow));
    }

    private static bool IsOpen(UploadLink link, long receivedBytes, DateTime now) =>
        link.RevokedAt is null && (link.ExpiresAt is null || link.ExpiresAt > now) && (link.MaxFiles is null || link.FileCount < link.MaxFiles)
        && (link.MaxTotalBytes is null || receivedBytes < link.MaxTotalBytes);

    private static async Task<IResult> ListAsync(string? cursor, int? limit, ClaimsPrincipal user, AvenvailDbContext db, IDataProtectionProvider dataProtection, IOptions<AvenvailOptions> options, CancellationToken ct)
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
        var query = db.UploadLinks.AsNoTracking().Where(u => u.OwnerId == ownerId);
        if (after is { } a)
        {
            query = query.Where(u => u.Id.CompareTo(a) < 0);
        }
        var rows = await query.OrderByDescending(u => u.Id).Take(take + 1).ToListAsync(ct);
        var page = rows.Take(take).ToList();
        var ids = page.Select(u => u.Id).ToList();
        var received = await db.UploadLinkReceipts.AsNoTracking()
            .Where(r => ids.Contains(r.UploadLinkId) && r.CompletedAt != null)
            .GroupBy(r => r.UploadLinkId)
            .Select(g => new { Id = g.Key, Files = g.Count(), Bytes = g.Sum(r => r.Bytes), Last = g.Max(r => r.CompletedAt) })
            .ToDictionaryAsync(g => g.Id, g => new Received(g.Files, g.Bytes, g.Last), ct);
        var protector = Protector(dataProtection);
        return Results.Ok(new UploadLinkPage(
            [.. page.Select(u => Item(u, received.GetValueOrDefault(u.Id), protector, options.Value))],
            rows.Count > take ? page[^1].Id.ToString() : null));
    }

    private static async Task<IResult> CreateAsync(CreateUploadLinkRequest body, ClaimsPrincipal user, AvenvailDbContext db, IDataProtectionProvider dataProtection, IOptions<AvenvailOptions> options, CancellationToken ct)
    {
        var o = options.Value;
        var title = body.Title?.Trim() ?? "";
        var message = string.IsNullOrWhiteSpace(body.Message) ? null : body.Message.Trim();
        DateTime? expiresAt = body.ExpiresAt is { } requested
            ? (requested.Kind == DateTimeKind.Unspecified ? DateTime.SpecifyKind(requested, DateTimeKind.Utc) : requested.ToUniversalTime())
            : null;
        var fileTypes = FileTypes.Normalize(body.FileTypes);
        string? invalid = null;
        if (title.Length is 0 or > MaxTitleLength)
        {
            invalid = $"Give the request a title of 1 to {MaxTitleLength} characters.";
        }
        else if (message?.Length > MaxMessageLength)
        {
            invalid = $"The message can be at most {MaxMessageLength:N0} characters.";
        }
        else if (expiresAt <= DateTime.UtcNow)
        {
            invalid = "The expiry time must be in the future.";
        }
        else if (body.MaxFiles is < 1 or > MaxFilesLimit)
        {
            invalid = $"The file limit must be between 1 and {MaxFilesLimit:N0}.";
        }
        else if (body.MaxFileBytes is { } bytes && (bytes < 1 || bytes > o.MaxUploadBytes))
        {
            invalid = $"The size limit must be between 1 byte and this server's {UploadEndpoints.FormatBytes(o.MaxUploadBytes)} upload limit.";
        }
        else if (body.MaxTotalBytes is < 1)
        {
            invalid = "The total size limit must be at least 1 byte.";
        }
        invalid ??= FileTypes.Problem(fileTypes);
        if (invalid is not null)
        {
            return ApiProblems.Result(StatusCodes.Status400BadRequest, "upload_link_invalid", invalid);
        }
        var ownerId = FileEndpoints.OwnerId(user);
        if (body.FolderId is { } folderId && await FolderEndpoints.ActiveAsync(db, folderId, ownerId, ct) is null)
        {
            return FolderEndpoints.FolderNotFound();
        }

        var protector = Protector(dataProtection);
        var token = SecretTokens.Generate();
        var link = new UploadLink
        {
            OwnerId = ownerId,
            TokenHash = SecretTokens.Hash(token),
            ProtectedToken = protector.Protect(token),
            Title = title,
            Message = message,
            FolderId = body.FolderId,
            ExpiresAt = expiresAt,
            MaxFiles = body.MaxFiles,
            MaxFileBytes = body.MaxFileBytes,
            MaxTotalBytes = body.MaxTotalBytes,
            AllowedTypes = fileTypes is null ? null : [.. fileTypes],
        };
        db.UploadLinks.Add(link);
        await db.SaveChangesAsync(ct);
        return Results.Json(Item(link, null, protector, o), statusCode: StatusCodes.Status201Created);
    }

    private static async Task<IResult> RevokeAsync(Guid id, ClaimsPrincipal user, AvenvailDbContext db, CancellationToken ct)
    {
        var ownerId = FileEndpoints.OwnerId(user);
        var link = await db.UploadLinks.SingleOrDefaultAsync(u => u.Id == id && u.OwnerId == ownerId, ct);
        if (link is null)
        {
            return ApiProblems.NotFound();
        }
        link.RevokedAt ??= DateTime.UtcNow;
        await db.SaveChangesAsync(ct);
        return Results.NoContent();
    }

    /// <summary>A link that exists, isn't revoked or expired, and whose owner can still sign in. It may be full.</summary>
    private static async Task<UploadLink?> ResolveAsync(AvenvailDbContext db, string token, CancellationToken ct)
    {
        if (token.Length is < 20 or > 100)
        {
            return null;
        }
        var hash = SecretTokens.Hash(token);
        var now = DateTime.UtcNow;
        return await db.UploadLinks.AsNoTracking()
            .Where(u => u.TokenHash == hash && u.RevokedAt == null && (u.ExpiresAt == null || u.ExpiresAt > now)
                && db.Users.Any(x => x.Id == u.OwnerId && x.DisabledAt == null && x.DeletedAt == null))
            .SingleOrDefaultAsync(ct);
    }

    private static long FileLimit(UploadLink link, AvenvailOptions options) => Math.Min(link.MaxFileBytes ?? long.MaxValue, options.MaxUploadBytes);

    private static async Task<IResult> PageAsync(string token, AvenvailDbContext db, IOptions<AvenvailOptions> options, IStringLocalizer<SharePageStrings> l, CancellationToken ct)
    {
        var link = await ResolveAsync(db, token, ct);
        if (link is null)
        {
            return Unavailable(l);
        }
        var receivedBytes = await UploadLinkReceipts.ReceivedBytesAsync(db, link.Id, ct);
        if (!IsOpen(link, receivedBytes, DateTime.UtcNow))
        {
            return Full(l);
        }
        return FormPage(l, link, receivedBytes, options.Value, null, StatusCodes.Status200OK);
    }

    private static async Task<IResult> ReceiveAsync(
        string token, HttpContext ctx, AvenvailDbContext db, IntakeService intake, IOptions<AvenvailOptions> options, IStringLocalizer<SharePageStrings> l, ILogger<UploadLink> logger, CancellationToken ct)
    {
        var o = options.Value;
        var link = await ResolveAsync(db, token, ct);
        if (link is null)
        {
            return Unavailable(l);
        }
        var receivedBytes = await UploadLinkReceipts.ReceivedBytesAsync(db, link.Id, ct);
        if (!IsOpen(link, receivedBytes, DateTime.UtcNow))
        {
            return Full(l);
        }
        var fileLimit = FileLimit(link, o);
        var maxBody = (fileLimit + MultipartOverhead) * MaxFilesPerRequest;
        if (ctx.Features.Get<IHttpMaxRequestBodySizeFeature>() is { IsReadOnly: false } bodyLimit)
        {
            bodyLimit.MaxRequestBodySize = maxBody;
        }
        if (ctx.Request.ContentLength > maxBody)
        {
            return FormPage(l, link, receivedBytes, o, l["UploadBatchTooLarge", ShareEndpoints.FormatBytes(l, maxBody)], StatusCodes.Status413PayloadTooLarge);
        }
        if (!MediaTypeHeaderValue.TryParse(ctx.Request.ContentType, out var contentType) ||
            !contentType.MediaType.Equals("multipart/form-data", StringComparison.OrdinalIgnoreCase) ||
            HeaderUtilities.RemoveQuotes(contentType.Boundary).Value is not { Length: > 0 and <= 200 } boundary)
        {
            return FormPage(l, link, receivedBytes, o, l["UploadNoFiles"], StatusCodes.Status400BadRequest);
        }

        var received = new List<string>();
        var wrongType = new List<string>();
        var skipped = 0;
        var full = false;
        var busy = false;
        string? error = null;
        var reader = new MultipartReader(boundary, ctx.Request.Body) { BodyLengthLimit = null };
        try
        {
            while (await reader.ReadNextSectionAsync(ct) is { } section)
            {
                if (!ContentDispositionHeaderValue.TryParse(section.ContentDisposition, out var disposition) ||
                    !string.Equals(HeaderUtilities.RemoveQuotes(disposition.Name).Value, "file", StringComparison.Ordinal) ||
                    (StringSegment.IsNullOrEmpty(disposition.FileName) && StringSegment.IsNullOrEmpty(disposition.FileNameStar)))
                {
                    continue;
                }
                if (full || error is not null || received.Count >= MaxFilesPerRequest)
                {
                    skipped++;
                    continue;
                }
                var name = UploadService.SanitizeFileName(HeaderUtilities.RemoveQuotes(
                    disposition.FileNameStar.HasValue ? disposition.FileNameStar : disposition.FileName).Value);
                var reservation = await UploadLinkReceipts.ReserveAsync(db, link, fileLimit, ct);
                if (reservation.Receipt is not { } receipt)
                {
                    full = true;
                    busy = reservation.Busy;
                    skipped++;
                    continue;
                }
                try
                {
                    await using var limited = new MeteredReadStream(section.Body, reservation.Budget, 0);
                    await intake.UploadAsync(new UploadRequest(link.OwnerId, name, limited, UploadVisibility.Private, FolderId: link.FolderId,
                        OnCommit: UploadLinkReceipts.Complete(db, receipt), AllowedTypes: link.AllowedTypes), null, ct);
                    received.Add(name);
                }
                catch (FileTypeNotAllowedException)
                {
                    db.ChangeTracker.Clear();
                    await UploadLinkReceipts.ReleaseAsync(db, receipt.Id, CancellationToken.None);
                    wrongType.Add(name);
                }
                catch (Exception e)
                {
                    db.ChangeTracker.Clear();
                    await UploadLinkReceipts.ReleaseAsync(db, receipt.Id, CancellationToken.None);
                    error = e switch
                    {
                        UploadTooLargeException when reservation.Budget < fileLimit && reservation.Busy => l["UploadOverTotalBusy"],
                        UploadTooLargeException when reservation.Budget < fileLimit => l["UploadOverTotal", ShareEndpoints.FormatBytes(l, reservation.Budget)],
                        UploadTooLargeException => l["UploadTooLarge", ShareEndpoints.FormatBytes(l, fileLimit)],
                        BadHttpRequestException { StatusCode: StatusCodes.Status413PayloadTooLarge } => l["UploadBatchTooLarge", ShareEndpoints.FormatBytes(l, maxBody)],
                        InsufficientStorageException or IntakeException or UploadAbandonedException => Refused(logger, link, e, l),
                        _ => null,
                    };
                    if (error is null)
                    {
                        throw;
                    }
                    break;
                }
            }
        }
        catch (BadHttpRequestException e) when (e.StatusCode == StatusCodes.Status413PayloadTooLarge)
        {
            error ??= l["UploadBatchTooLarge", ShareEndpoints.FormatBytes(l, maxBody)];
        }
        catch (InvalidDataException)
        {
            error ??= l["UploadFailed"];
        }

        if (full)
        {
            error ??= busy ? l["UploadBusy"] : l["UploadFullText"];
        }
        else if (skipped > 0 && error is null)
        {
            error = skipped == 1
                ? l["UploadSkippedOne", MaxFilesPerRequest]
                : l["UploadSkipped", skipped, MaxFilesPerRequest];
        }
        if (wrongType.Count > 0)
        {
            var note = l["UploadWrongType", string.Join(", ", wrongType), TypeList(l, link.AllowedTypes!)].Value;
            error = error is null ? note : $"{error} {note}";
        }

        if (received.Count == 0)
        {
            var fresh = await ResolveAsync(db, token, ct) ?? link;
            return FormPage(l, fresh, await UploadLinkReceipts.ReceivedBytesAsync(db, link.Id, ct), o, error ?? l["UploadNoFiles"], error is null ? StatusCodes.Status400BadRequest : StatusCodes.Status422UnprocessableEntity);
        }
        var list = new StringBuilder("<ul class=\"files\">");
        foreach (var name in received)
        {
            list.Append(CultureInfo.InvariantCulture, $"<li>{Enc(name)}</li>");
        }
        list.Append("</ul>");
        var heading = received.Count == 1 ? l["UploadDoneOne"].Value : l["UploadDone", received.Count].Value;
        return Page(l["UploadDoneTitle"], "",
            $"<main class=\"card\"><h1>{Enc(heading)}</h1><p>{Enc(l["UploadDoneText", link.Title])}</p>{list}" +
            (error is null ? "" : $"<p class=\"error\" role=\"alert\">{Enc(error)}</p>") +
            $"<p><a class=\"btn\" href=\"/u/{Enc(token)}\">{Enc(l["UploadMore"])}</a></p></main>");
    }

    private static string TypeList(IStringLocalizer l, IReadOnlyList<string> types) =>
        string.Join(", ", types.Select(t => FileTypes.Presets.Contains(t) ? l["Type_" + t].Value : t));

    private static string Refused(ILogger logger, UploadLink link, Exception e, IStringLocalizer l)
    {
        logger.LogWarning("Upload request {LinkId} refused a file: {Reason}", link.Id, e.Message);
        return l["UploadFailed"];
    }

    private static IResult FormPage(IStringLocalizer l, UploadLink link, long receivedBytes, AvenvailOptions options, string? error, int status)
    {
        var fileLimit = FileLimit(link, options);
        if (link.MaxTotalBytes is { } cap)
        {
            fileLimit = Math.Min(fileLimit, Math.Max(0, cap - receivedBytes));
        }
        var limits = new List<string> { l["UploadSizeLimit", FormatBytes(l, fileLimit)], l["UploadPerRequest", MaxFilesPerRequest] };
        if (link.AllowedTypes is { Count: > 0 } types)
        {
            limits.Insert(0, l["UploadTypes", TypeList(l, types)]);
        }
        if (link.MaxFiles is { } max)
        {
            var left = Math.Max(0, max - link.FileCount);
            limits.Add(left == 1 ? l["UploadFilesLeftOne"] : l["UploadFilesLeft", left.ToString(CultureInfo.CurrentCulture)]);
        }
        if (link.MaxTotalBytes is { } total)
        {
            limits.Add(l["UploadSpaceLeft", FormatBytes(l, Math.Max(0, total - receivedBytes))]);
        }
        if (link.ExpiresAt is { } expires)
        {
            var iso = expires.ToString("yyyy-MM-dd'T'HH:mm'Z'", CultureInfo.InvariantCulture);
            limits.Add(Format(l["UploadOpenUntil"], $"<time datetime=\"{iso}\">{Enc(expires.ToString(l["ExpiryFormat"], CultureInfo.CurrentCulture))}</time>"));
        }
        var hint = string.Join(" · ", limits.Select((text, i) => i == limits.Count - 1 && link.ExpiresAt is not null ? text : Enc(text)));
        return Page(link.Title, "",
            $"<main class=\"card\"><h1>{Enc(link.Title)}</h1>" +
            (link.Message is null ? "" : $"<p class=\"message\">{Enc(link.Message)}</p>") +
            $"<p>{Enc(l["UploadIntro"])}</p>" +
            "<form method=\"post\" enctype=\"multipart/form-data\" class=\"stack\">" +
            $"<label for=\"file\">{Enc(l["UploadFilesLabel"])}</label>" +
            "<input id=\"file\" name=\"file\" type=\"file\" multiple required aria-describedby=\"upload-hint\"" +
            (FileTypes.Accept(link.AllowedTypes) is { } accept ? $" accept=\"{Enc(accept)}\"" : "") + (error is null ? ">" : " aria-invalid=\"true\">") +
            $"<p id=\"upload-hint\" class=\"hint\">{hint}</p>" +
            (error is null ? "" : $"<p class=\"error\" role=\"alert\">{Enc(error)}</p>") +
            $"<button type=\"submit\" class=\"btn primary\">{Enc(l["UploadButton"])}</button></form></main>", status);
    }

    private static IResult Unavailable(IStringLocalizer l) =>
        MessagePage(l["NotFoundTitle"], l["UploadUnavailableHeading"], l["UploadUnavailableText"], StatusCodes.Status404NotFound);

    private static IResult Full(IStringLocalizer l) =>
        MessagePage(l["UploadFullTitle"], l["UploadFullTitle"], l["UploadFullText"], StatusCodes.Status410Gone);
}
