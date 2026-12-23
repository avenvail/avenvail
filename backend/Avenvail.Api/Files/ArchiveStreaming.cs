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

    /// <param name="Path">Ends with a slash for a folder, which has no content.</param>
    public sealed record Entry(Guid FileId, string Path, string ObjectKey, long Size, string MimeType, DateTime Modified)
    {
        public bool IsFolder => Path.EndsWith('/');
    }

    /// <summary>A file in an archive, before its path is made unique.</summary>
    public sealed record Source(Guid FileId, Guid? FolderId, string Name, string? ObjectKey, long Size, string MimeType, DateTime Modified);

    /// <summary>
    /// Hands out archive paths: file and folder names share one namespace per folder, compared without case, so no
    /// file and folder (or two of either) extract onto each other.
    /// </summary>
    public sealed class Layout
    {
        private readonly HashSet<string> _used = new(StringComparer.OrdinalIgnoreCase);
        private readonly List<string> _folders = [];

        public string AddFolder(string parent, string name)
        {
            var path = Unique(parent, SafeName(name, "folder"));
            _folders.Add(path);
            return path;
        }

        public string AddFile(string folder, string name) => Unique(folder, SafeName(name, "file"));

        /// <summary>Folder entries for the folders that no file is under, so empty folders survive extraction.</summary>
        public IEnumerable<Entry> EmptyFolders(IReadOnlyCollection<Entry> files)
        {
            var filled = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var file in files)
            {
                for (var slash = file.Path.LastIndexOf('/'); slash > 0; slash = file.Path.LastIndexOf('/', slash - 1))
                {
                    if (!filled.Add(file.Path[..slash]))
                    {
                        break;
                    }
                }
            }
            return _folders.Where(f => !filled.Contains(f)).Order(StringComparer.Ordinal)
                .Select(f => new Entry(Guid.Empty, f + "/", "", 0, "", DateTime.UtcNow));
        }

        private string Unique(string folder, string name)
        {
            var prefix = folder.Length == 0 ? "" : folder + "/";
            if (_used.Add(prefix + name))
            {
                return prefix + name;
            }
            var stem = System.IO.Path.GetFileNameWithoutExtension(name);
            var extension = System.IO.Path.GetExtension(name);
            if (stem.Length == 0)
            {
                (stem, extension) = (name, "");
            }
            for (var n = 2; ; n++)
            {
                var candidate = $"{prefix}{stem} ({n}){extension}";
                if (_used.Add(candidate))
                {
                    return candidate;
                }
            }
        }
    }

    /// <summary>Paths inside the archive: each file under its folder path, then any empty folders from <paramref name="layout"/>.</summary>
    /// <param name="folderPath">The path of a file's folder inside the archive ("" for the top), or null to leave the file out.</param>
    public static List<Entry> Plan(IEnumerable<Source> files, Func<Guid?, string?> folderPath, Layout? layout = null)
    {
        layout ??= new Layout();
        var entries = new List<Entry>();
        foreach (var file in files)
        {
            if (file.ObjectKey is null || folderPath(file.FolderId) is not { } folder)
            {
                continue;
            }
            entries.Add(new Entry(file.FileId, layout.AddFile(folder, file.Name), file.ObjectKey, file.Size, file.MimeType, file.Modified));
        }
        entries.AddRange(layout.EmptyFolders(entries));
        return entries;
    }

    /// <summary>Folder paths relative to <paramref name="root"/> (null for the library root), for every folder under it.</summary>
    /// <param name="layout">Reserves the folder paths, so files planned with it after do not take their names.</param>
    public static Dictionary<Guid, string> FolderPaths(IEnumerable<(Guid Id, Guid? ParentId, string Name)> folders, Guid? root, string rootPath = "", Layout? layout = null)
    {
        layout ??= new Layout();
        var children = folders.ToLookup(f => f.ParentId);
        var paths = new Dictionary<Guid, string>();
        var pending = new Stack<(Guid? Id, string Path)>([(root, rootPath)]);
        while (pending.TryPop(out var current))
        {
            foreach (var child in children[current.Id].OrderBy(f => f.Name, StringComparer.OrdinalIgnoreCase))
            {
                if (paths.ContainsKey(child.Id))
                {
                    continue;
                }
                var path = layout.AddFolder(current.Path, child.Name);
                paths[child.Id] = path;
                pending.Push((child.Id, path));
            }
        }
        return paths;
    }

    private static readonly System.Buffers.SearchValues<char> WindowsInvalid = System.Buffers.SearchValues.Create("<>:\"|?*");

    private static readonly HashSet<string> WindowsReserved = new(
        ["CON", "PRN", "AUX", "NUL", .. Enumerable.Range(1, 9).SelectMany(n => new[] { $"COM{n}", $"LPT{n}" })],
        StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// A name that extracts as itself on Windows, macOS and Linux: no slashes, control characters or characters Windows
    /// refuses, no trailing dots or spaces, no device names like CON, and never dot-only.
    /// </summary>
    public static string SafeName(string name, string fallback)
    {
        var chars = name.Select(c => c is '/' or '\\' || char.IsControl(c) || WindowsInvalid.Contains(c) ? '_' : c).ToArray();
        var safe = new string(chars).Trim().TrimEnd('.', ' ');
        if (safe.Length == 0)
        {
            return fallback;
        }
        var dot = safe.IndexOf('.');
        return WindowsReserved.Contains(dot < 0 ? safe : safe[..dot].TrimEnd()) ? "_" + safe : safe;
    }

    private static readonly DateTime ZipEarliest = new(1980, 1, 2, 0, 0, 0, DateTimeKind.Utc);
    private static readonly DateTime ZipLatest = new(2107, 12, 30, 0, 0, 0, DateTimeKind.Utc);

    /// <summary>ZIP entries hold dates from 1980 to 2107 only; anything outside is pinned to the nearest end.</summary>
    public static DateTimeOffset ZipTime(DateTime modified)
    {
        var utc = DateTime.SpecifyKind(modified, DateTimeKind.Utc);
        return new DateTimeOffset(utc < ZipEarliest ? ZipEarliest : utc > ZipLatest ? ZipLatest : utc);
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
            if (entry.IsFolder)
            {
                zip.CreateEntry(entry.Path, CompressionLevel.NoCompression).LastWriteTime = ZipTime(entry.Modified);
                continue;
            }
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
                item.LastWriteTime = ZipTime(entry.Modified);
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
        || mimeType is "application/json" or "application/xml" or "application/javascript" or "image/svg+xml" or "application/x-ndjson" or ContentTypes.Email;
}
