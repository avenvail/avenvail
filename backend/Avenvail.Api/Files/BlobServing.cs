using Microsoft.Net.Http.Headers;
using Avenvail.Api.Data;
using Avenvail.Api.Storage;
using Avenvail.Plugins;

namespace Avenvail.Api.Files;

/// <summary>
/// Streams file bytes with single-range support (works for providers without seekable streams)
/// and the safety headers required on the application origin.
/// </summary>
public static class BlobServing
{
    public const string RawContentSecurityPolicy = "sandbox";

    public static readonly TimeSpan PublicMaxAge = TimeSpan.FromMinutes(5);

    /// <param name="publicUntil">For a public share: serve with a cache policy that never outlives this time (null means no expiry). Ignored when <paramref name="isPublic"/> is false.</param>
    /// <param name="admit">Runs once the response is known to carry the content (not 304, 416 or a missing object), before anything is written. Returning false sends nothing, leaving the response for the caller.</param>
    /// <returns>False when <paramref name="admit"/> refused.</returns>
    public static Task<bool> ServeAsync(HttpContext ctx, IStorageProvider storage, StoredFile file, bool isPublic, DateTime? publicUntil, ILogger logger, CancellationToken ct, Func<ReadRange?, CancellationToken, Task<bool>>? admit = null) =>
        ServeAsync(ctx, storage, file.Blob!, file.MimeType, file.DisplayName, file.Id, isPublic, publicUntil, logger, ct, admit);

    /// <summary>Serves a file's thumbnail, or the original when it has none, is an image and <paramref name="allowOriginal"/> is set. Returns false when there is nothing to show.</summary>
    /// <param name="file">Loaded with its blob and derivatives (with their blobs).</param>
    public static async Task<bool> ServeThumbnailAsync(HttpContext ctx, IStorageProvider storage, StoredFile file, bool isPublic, DateTime? publicUntil, ILogger logger, CancellationToken ct, bool allowOriginal = true)
    {
        if (file.Derivatives.FirstOrDefault(d => d.Kind == DerivativeKinds.Thumbnail) is { } thumbnail)
        {
            var name = Path.GetFileNameWithoutExtension(file.DisplayName) + thumbnail.ContentType switch { "image/png" => ".png", "image/jpeg" => ".jpg", _ => ".webp" };
            await ServeAsync(ctx, storage, thumbnail.Blob, thumbnail.ContentType, name, file.Id, isPublic, publicUntil, logger, ct);
            return true;
        }
        if (allowOriginal && ContentTypes.IsImage(file.MimeType))
        {
            await ServeAsync(ctx, storage, file, isPublic, publicUntil, logger, ct);
            return true;
        }
        return false;
    }

    private static async Task<bool> ServeAsync(
        HttpContext ctx, IStorageProvider storage, Blob blob, string mimeType, string fileName, Guid fileId, bool isPublic, DateTime? publicUntil, ILogger logger, CancellationToken ct,
        Func<ReadRange?, CancellationToken, Task<bool>>? admit = null)
    {
        var response = ctx.Response;
        var (contentType, inline) = ContentTypes.ServingPolicy(mimeType);
        if (WantsDownload(ctx.Request))
        {
            inline = false;
        }
        var size = blob.Size;
        var etag = new EntityTagHeaderValue("\"" + Convert.ToHexStringLower(blob.Sha256.AsSpan(0, 16)) + "\"");

        var headers = response.Headers;
        headers.ContentSecurityPolicy = RawContentSecurityPolicy;
        headers.XContentTypeOptions = "nosniff";
        headers["Cross-Origin-Resource-Policy"] = isPublic ? "cross-origin" : "same-origin";
        headers["Referrer-Policy"] = "no-referrer";
        headers["X-Robots-Tag"] = "noindex, nofollow";
        headers.CacheControl = CacheControl(isPublic, publicUntil);
        headers.AcceptRanges = "bytes";
        headers.ETag = etag.ToString();
        headers.LastModified = new DateTimeOffset(DateTime.SpecifyKind(blob.CreatedAt, DateTimeKind.Utc)).ToString("R");
        headers.ContentType = contentType;
        var disposition = new ContentDispositionHeaderValue(inline ? "inline" : "attachment");
        disposition.SetHttpFileName(fileName);
        headers.ContentDisposition = disposition.ToString();

        var ifNoneMatch = ctx.Request.GetTypedHeaders().IfNoneMatch;
        if (ifNoneMatch.Any(t => t.Compare(etag, useStrongComparison: false) || t.Equals(EntityTagHeaderValue.Any)))
        {
            response.StatusCode = StatusCodes.Status304NotModified;
            return true;
        }

        ReadRange? range = null;
        var unsatisfiable = false;
        if (size > 0 && TryGetRange(ctx.Request, etag, size, out var parsed, out unsatisfiable))
        {
            range = parsed;
        }
        else if (unsatisfiable)
        {
            response.StatusCode = StatusCodes.Status416RangeNotSatisfiable;
            headers.ContentRange = $"bytes */{size}";
            return true;
        }

        Stream? stream = null;
        if (!HttpMethods.IsHead(ctx.Request.Method) && size > 0)
        {
            try
            {
                stream = await storage.OpenReadAsync(blob.ObjectKey, range, ct);
            }
            catch (StorageObjectNotFoundException)
            {
                logger.LogError("Stored object for file {FileId} (blob {BlobId}) is missing.", fileId, blob.Id);
                headers.Clear();
                response.StatusCode = StatusCodes.Status404NotFound;
                headers.CacheControl = "no-store";
                headers.XContentTypeOptions = "nosniff";
                return true;
            }
        }

        await using (stream)
        {
            if (admit is not null && !await admit(range, ct))
            {
                headers.Clear();
                return false;
            }
            if (range is { } r)
            {
                response.StatusCode = StatusCodes.Status206PartialContent;
                headers.ContentRange = $"bytes {r.Offset}-{r.Offset + r.Length - 1}/{size}";
                response.ContentLength = r.Length;
            }
            else
            {
                response.StatusCode = StatusCodes.Status200OK;
                response.ContentLength = size;
            }

            if (stream is not null)
            {
                await stream.CopyToAsync(response.Body, ct);
            }
        }
        return true;
    }

    /// <summary>A single satisfiable range from the request's Range header (If-Range ignored), or null to send everything.</summary>
    public static ReadRange? RequestedRange(HttpRequest request, long size)
    {
        var header = request.GetTypedHeaders().Range;
        if (size <= 0 || header is null || !"bytes".Equals(header.Unit.Value, StringComparison.OrdinalIgnoreCase) || header.Ranges.Count != 1)
        {
            return null;
        }
        var item = header.Ranges.Single();
        if (item.From is not { } start || start >= size)
        {
            return null;
        }
        var end = Math.Min(item.To ?? size - 1, size - 1);
        return end < start ? null : new ReadRange(start, end - start + 1);
    }

    public static bool WantsDownload(HttpRequest request) =>
        request.Query["download"].ToString() is "1" or "true";

    private static string CacheControl(bool isPublic, DateTime? publicUntil)
    {
        if (!isPublic)
        {
            return "private, no-store, no-transform";
        }
        var maxAge = PublicMaxAge;
        if (publicUntil is { } until && until - DateTime.UtcNow < maxAge)
        {
            maxAge = until - DateTime.UtcNow;
        }
        var seconds = (long)Math.Floor(maxAge.TotalSeconds);
        return seconds < 1 ? "no-store, no-transform" : $"public, max-age={seconds}, s-maxage=0, proxy-revalidate, no-transform";
    }

    /// <summary>Single byte range only; multi-range requests are answered with the full body, as RFC 9110 allows.</summary>
    private static bool TryGetRange(HttpRequest request, EntityTagHeaderValue etag, long size, out ReadRange range, out bool unsatisfiable)
    {
        range = default;
        unsatisfiable = false;
        var headers = request.GetTypedHeaders();
        var rangeHeader = headers.Range;
        if (rangeHeader is null || !"bytes".Equals(rangeHeader.Unit.Value, StringComparison.OrdinalIgnoreCase) || rangeHeader.Ranges.Count != 1)
        {
            return false;
        }
        if (headers.IfRange is { } ifRange && (ifRange.EntityTag is null || !ifRange.EntityTag.Compare(etag, useStrongComparison: true)))
        {
            return false;
        }

        var item = rangeHeader.Ranges.Single();
        long start, end;
        if (item.From is null)
        {
            if (item.To is not > 0)
            {
                unsatisfiable = true;
                return false;
            }
            start = Math.Max(0, size - item.To.Value);
            end = size - 1;
        }
        else
        {
            start = item.From.Value;
            end = Math.Min(item.To ?? size - 1, size - 1);
            if (start >= size || end < start)
            {
                unsatisfiable = true;
                return false;
            }
        }
        range = new ReadRange(start, end - start + 1);
        return true;
    }
}
