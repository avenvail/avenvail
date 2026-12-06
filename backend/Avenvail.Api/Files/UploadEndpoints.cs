using System.Globalization;
using System.Security.Claims;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Primitives;
using Microsoft.Net.Http.Headers;
using Microsoft.OpenApi;
using Avenvail.Api.ApiDocs;
using Avenvail.Api.Common;
using Avenvail.Api.Configuration;
using Avenvail.Api.Data;
using Avenvail.Api.Security;
using Avenvail.Api.Storage;
using Avenvail.Api.Workflows;

namespace Avenvail.Api.Files;

public static class UploadEndpoints
{
    /// <summary>Allowance for multipart boundaries and part headers on top of the file limit.</summary>
    private const long MultipartOverhead = 64 * 1024;

    public static void MapUploadEndpoints(this IEndpointRouteBuilder app)
    {
        app.MapPost("/api/v1/uploads", UploadAsync)
            .RequireAuthorization(AuthPolicies.Upload)
            .DisableAntiforgery()
            .WithName("UploadFile").WithSummary("Upload a file")
            .WithRequestBody<UploadForm>("multipart/form-data")
            .WithParameter(ParameterLocation.Query, "folderId", "Folder to file the upload into.", format: "uuid")
            .WithParameter(ParameterLocation.Query, "origin", "How the file was made: `paste` for text pasted into Avenvail, which starts Paste saved workflows.")
            .Produces<UploadResponse>(StatusCodes.Status201Created);
    }

    internal static IResult InvalidOrigin() =>
        ApiProblems.Result(StatusCodes.Status400BadRequest, "validation_failed", "Origin must be 'paste' or left out.");

    /// <summary>
    /// Streams the first multipart section named <c>file</c> straight to storage without
    /// buffering the form. Uploads with a token holding shares:create get an unlisted share; others stay private.
    /// The optional <c>folderId</c> query parameter files the upload into that folder.
    /// </summary>
    private static async Task<IResult> UploadAsync(HttpContext ctx, IntakeService intake, AvenvailDbContext db, IOptions<AvenvailOptions> options, CancellationToken ct)
    {
        var limits = options.Value;
        var maxBody = limits.MaxUploadBytes + MultipartOverhead;
        if (ctx.Request.ContentLength > maxBody)
        {
            return TooLarge(limits);
        }
        if (ctx.Features.Get<IHttpMaxRequestBodySizeFeature>() is { IsReadOnly: false } bodyLimit)
        {
            bodyLimit.MaxRequestBodySize = maxBody;
        }

        if (!MediaTypeHeaderValue.TryParse(ctx.Request.ContentType, out var contentType) ||
            !contentType.MediaType.Equals("multipart/form-data", StringComparison.OrdinalIgnoreCase) ||
            HeaderUtilities.RemoveQuotes(contentType.Boundary).Value is not { Length: > 0 and <= 200 } boundary)
        {
            return ApiProblems.Result(StatusCodes.Status400BadRequest, "upload_invalid", "Expected a multipart/form-data body with a 'file' field.");
        }

        var ownerId = Guid.Parse(ctx.User.FindFirstValue(ClaimTypes.NameIdentifier)!);
        Guid? folderId = null;
        if (ctx.Request.Query.TryGetValue("folderId", out var folderParam))
        {
            if (!Guid.TryParse(folderParam, out var id) || await FolderEndpoints.ActiveAsync(db, id, ownerId, ct) is null)
            {
                return FolderEndpoints.FolderNotFound();
            }
            folderId = id;
        }
        if (!FileOrigins.TryParse(ctx.Request.Query["origin"], out var origin))
        {
            return InvalidOrigin();
        }
        var visibility = VisibilityFor(ctx.User);
        TimeSpan? linkLifetime = LinkExpiryDays(ctx.User) is { } days ? TimeSpan.FromDays(days) : null;

        var reader = new MultipartReader(boundary, ctx.Request.Body) { BodyLengthLimit = null };
        try
        {
            while (await reader.ReadNextSectionAsync(ct) is { } section)
            {
                if (!ContentDispositionHeaderValue.TryParse(section.ContentDisposition, out var disposition) ||
                    !disposition.DispositionType.Equals("form-data") ||
                    !string.Equals(HeaderUtilities.RemoveQuotes(disposition.Name).Value, "file", StringComparison.Ordinal) ||
                    (StringSegment.IsNullOrEmpty(disposition.FileName) && StringSegment.IsNullOrEmpty(disposition.FileNameStar)))
                {
                    continue; // Other fields are ignored; the request body limit bounds them.
                }

                var name = UploadService.SanitizeFileName(HeaderUtilities.RemoveQuotes(
                    disposition!.FileNameStar.HasValue ? disposition.FileNameStar : disposition.FileName).Value);
                var result = await intake.UploadAsync(new UploadRequest(ownerId, name, section.Body, visibility, linkLifetime, folderId, Origin: origin), TokenId(ctx.User), ct);
                return Results.Created($"/api/v1/files/{result.Upload.File.Id}", await UploadResponse.From(result.Upload, limits, result.State).WithCopiesAsync(db, result.Upload, ct));
            }
        }
        catch (UploadTooLargeException)
        {
            return TooLarge(limits);
        }
        catch (BadHttpRequestException e) when (e.StatusCode == StatusCodes.Status413PayloadTooLarge)
        {
            return TooLarge(limits);
        }
        catch (InsufficientStorageException e)
        {
            return ApiProblems.Result(StatusCodes.Status507InsufficientStorage, "storage_full", e.Message);
        }
        catch (UploadAbandonedException e)
        {
            return ApiProblems.Result(StatusCodes.Status503ServiceUnavailable, "upload_abandoned", e.Message);
        }
        catch (IntakeException e)
        {
            return ApiProblems.Result(e.Status, e.Code, e.Message);
        }
        catch (InvalidDataException)
        {
            return ApiProblems.Result(StatusCodes.Status400BadRequest, "upload_invalid", "The multipart body is malformed.");
        }

        return ApiProblems.Result(StatusCodes.Status400BadRequest, "upload_invalid", "No 'file' field was found in the upload.");
    }

    /// <summary>Uploads with a token holding shares:create get an unlisted share; others stay private.</summary>
    internal static UploadVisibility VisibilityFor(ClaimsPrincipal user) =>
        user.Identity?.AuthenticationType == ApiTokenAuthenticationHandler.SchemeName && user.HasClaim(AvenvailClaims.Scope, AvenvailClaims.SharesCreate)
            ? UploadVisibility.Unlisted
            : UploadVisibility.Private;

    internal static Guid? TokenId(ClaimsPrincipal user) =>
        Guid.TryParse(user.FindFirstValue(AvenvailClaims.TokenId), out var id) ? id : null;

    internal static int? LinkExpiryDays(ClaimsPrincipal user) =>
        int.TryParse(user.FindFirstValue(AvenvailClaims.LinkExpiryDays), NumberStyles.None, CultureInfo.InvariantCulture, out var days) ? days : null;

    internal static IResult TooLarge(AvenvailOptions limits) =>
        ApiProblems.Result(StatusCodes.Status413PayloadTooLarge, "upload_too_large",
            $"The file exceeds this server's {FormatBytes(limits.MaxUploadBytes)} upload limit.", new { maxBytes = limits.MaxUploadBytes });

    public static string FormatBytes(long bytes) => bytes switch
    {
        >= 1L << 30 => $"{bytes / (double)(1L << 30):0.#} GiB",
        >= 1L << 20 => $"{bytes / (double)(1L << 20):0.#} MiB",
        >= 1L << 10 => $"{bytes / (double)(1L << 10):0.#} KiB",
        _ => $"{bytes} bytes",
    };
}

/// <param name="File">The file, in a form field named <c>file</c>.</param>
public sealed record UploadForm(IFormFile File);

public sealed record UploadResponse(
    Guid Id,
    string Name,
    string MimeType,
    long Size,
    string Url,
    string? ShareUrl,
    string? ThumbnailUrl,
    string DeletionUrl,
    string ProcessingStatus,
    [property: ApiValues(ReservationStates.Active, ReservationStates.Pending)] string State = "active",
    Copies? Copies = null)
{
    /// <summary>Adds the other files in the library with the same bytes, so a client can say it was already there.</summary>
    public async Task<UploadResponse> WithCopiesAsync(AvenvailDbContext db, UploadResult result, CancellationToken ct) =>
        this with { Copies = await Duplicates.NoteAsync(db, result.File.OwnerId, result.Sha256, result.File.Id, ct) };

    /// <param name="state"><c>active</c>, or <c>pending</c> while an intake workflow is still processing the upload; the links are the same either way.</param>
    public static UploadResponse From(UploadResult result, AvenvailOptions options, string state = "active")
    {
        var file = result.File;
        string url;
        string? shareUrl = null;
        if (result.ShareToken is { } token)
        {
            url = options.Url($"/s/{token}/raw");
            shareUrl = options.Url($"/s/{token}");
        }
        else
        {
            url = options.Url($"/api/v1/files/{file.Id}/content");
        }
        return new UploadResponse(
            file.Id,
            file.DisplayName,
            file.MimeType,
            file.Size,
            url,
            shareUrl,
            ContentTypes.IsImage(file.MimeType)
                ? (result.ShareToken is { } t ? options.Url($"/s/{t}/thumbnail") : options.Url($"/api/v1/files/{file.Id}/thumbnail"))
                : null,
            options.Url($"/d/{result.DeletionToken}"),
            "none",
            state);
    }
}
