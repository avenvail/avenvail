using System.IO.Compression;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.Net.Http.Headers;
using Avenvail.Api.Data;
using Avenvail.Api.Storage;

namespace Avenvail.Api.Files;

/// <summary>
/// Streams ZIP archives straight from storage to the response, one file at a time, so memory use stays flat
/// whatever the archive size. Archives are never cached and have no length or ranges.
/// </summary>
public static class ArchiveStreaming
{
    /// <summary>The most files one archive holds.</summary>
    public const int MaxFiles = 10_000;

    public sealed record Entry(Guid FileId, string Path, string ObjectKey, long Size, string MimeType, DateTime Modified);

    /// <summary>A file in an archive, before its path is made unique.</summary>
    public sealed record Source(Guid FileId, Guid? FolderId, string Name, string? ObjectKey, long Size, string MimeType, DateTime Modified);

    /// <summary>Paths inside the archive: each file under its folder path, with names made safe and unique.</summary>
    /// <param name="folderPath">The path of a file's folder inside the archive ("" for the top), or null to leave the file out.</param>
    public static List<Entry> Plan(IEnumerable<Source> files, Func<Guid?, string?> folderPath)
    {
        var used = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var entries = new List<Entry>();
        foreach (var file in files)
        {
            if (file.ObjectKey is null || folderPath(file.FolderId) is not { } folder)
            {
                continue;
            }
            var path = Unique(used, folder, SafeName(file.Name, "file"));
            entries.Add(new Entry(file.FileId, path, file.ObjectKey, file.Size, file.MimeType, file.Modified));
        }
        return entries;
    }

    /// <summary>Folder paths relative to <paramref name="root"/> (null for the library root), for every folder under it.</summary>
    public static Dictionary<Guid, string> FolderPaths(IEnumerable<(Guid Id, Guid? ParentId, string Name)> folders, Guid? root, string rootPath = "")
    {
        var children = folders.ToLookup(f => f.ParentId);
        var paths = new Dictionary<Guid, string>();
        var pending = new Stack<(Guid? Id, string Path)>([(root, rootPath)]);
        while (pending.TryPop(out var current))
        {
            var siblings = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var child in children[current.Id].OrderBy(f => f.Name, StringComparer.OrdinalIgnoreCase))
            {
                if (paths.ContainsKey(child.Id))
                {
                    continue;
                }
                var name = SafeName(child.Name, "folder");
                var path = Unique(siblings, current.Path, name);
                paths[child.Id] = path;
                pending.Push((child.Id, path));
            }
        }
        return paths;
    }

    /// <summary>A name that cannot climb out of its folder or hide characters: no slashes, control characters or dot-only names.</summary>
    public static string SafeName(string name, string fallback)
    {
        var chars = name.Select(c => c is '/' or '\\' || char.IsControl(c) ? '_' : c).ToArray();
        var safe = new string(chars).Trim();
        return safe.Length == 0 || safe.All(c => c == '.') ? fallback : safe;
    }

    private static string Unique(HashSet<string> used, string folder, string name)
    {
        var prefix = folder.Length == 0 ? "" : folder + "/";
        if (used.Add(prefix + name))
        {
            return prefix + name;
        }
        var stem = Path.GetFileNameWithoutExtension(name);
        var extension = Path.GetExtension(name);
        if (stem.Length == 0)
        {
            (stem, extension) = (name, "");
        }
        for (var n = 2; ; n++)
        {
            var candidate = $"{prefix}{stem} ({n}){extension}";
            if (used.Add(candidate))
            {
                return candidate;
            }
        }
    }

    /// <summary>Sets the headers and streams the archive. Files missing from storage are left out and logged.</summary>
    public static async Task WriteAsync(HttpContext ctx, IStorageProvider storage, string fileName, IReadOnlyList<Entry> entries, ILogger logger, CancellationToken ct)
    {
        var response = ctx.Response;
        var headers = response.Headers;
        response.StatusCode = StatusCodes.Status200OK;
        headers.ContentType = "application/zip";
        var disposition = new ContentDispositionHeaderValue("attachment");
        disposition.SetHttpFileName(SafeName(fileName, "files") + ".zip");
        headers.ContentDisposition = disposition.ToString();
        headers.CacheControl = "private, no-store, no-transform";
        headers.ContentSecurityPolicy = BlobServing.RawContentSecurityPolicy;
        headers.XContentTypeOptions = "nosniff";
        headers["Referrer-Policy"] = "no-referrer";
        headers["X-Robots-Tag"] = "noindex, nofollow";
        if (HttpMethods.IsHead(ctx.Request.Method))
        {
            return;
        }

        ctx.Features.Get<IHttpResponseBodyFeature>()?.DisableBuffering();
        // The archive writes its small record trailers synchronously; file data goes through the async path.
        if (ctx.Features.Get<IHttpBodyControlFeature>() is { } body)
        {
            body.AllowSynchronousIO = true;
        }
        await using var zip = await ZipArchive.CreateAsync(response.Body, ZipArchiveMode.Create, leaveOpen: true, entryNameEncoding: null, ct);
        foreach (var entry in entries)
        {
            Stream? source = null;
            if (entry.Size > 0)
            {
                try
                {
                    source = await storage.OpenReadAsync(entry.ObjectKey, null, ct);
                }
                catch (StorageObjectNotFoundException)
                {
                    logger.LogError("Stored object for file {FileId} is missing; left out of the archive.", entry.FileId);
                    continue;
                }
            }
            await using (source)
            {
                var item = zip.CreateEntry(entry.Path, Compressible(entry.MimeType) ? CompressionLevel.Fastest : CompressionLevel.NoCompression);
                item.LastWriteTime = new DateTimeOffset(DateTime.SpecifyKind(entry.Modified, DateTimeKind.Utc));
                await using var target = await item.OpenAsync(ct);
                if (source is not null)
                {
                    await source.CopyToAsync(target, ct);
                }
            }
        }
    }

    /// <summary>Images, video, audio and archives are already compressed; only text-like files are worth the CPU.</summary>
    private static bool Compressible(string mimeType) =>
        mimeType.StartsWith("text/", StringComparison.Ordinal)
        || mimeType is "application/json" or "application/xml" or "application/javascript" or "image/svg+xml" or "application/x-ndjson";
}
