using System.Net;
using System.Text.Json;
using Amazon.S3;
using Amazon.S3.Model;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.Extensions.Options;
using Avenvail.Api.Configuration;
using Avenvail.Api.Storage;

namespace Avenvail.Api.Imports.Zipline;

public static class ZiplineVisibility
{
    /// <summary>Public files get a share and their old addresses redirect to it.</summary>
    public const string Links = "links";

    /// <summary>Public files get a share; old addresses don't redirect.</summary>
    public const string Shares = "shares";

    /// <summary>Everything is imported privately.</summary>
    public const string Private = "private";

    public static readonly string[] All = [Links, Shares, Private];
}

/// <summary>Where Zipline kept its files: a folder under an import root, or an S3-compatible bucket and prefix.</summary>
public sealed record ZiplineStorageSettings(
    string Type, string? Root = null, string? Path = null, string? Endpoint = null, string? Region = null,
    string? Bucket = null, string? Prefix = null, bool ForcePathStyle = false);

public sealed record ZiplineSecrets(string AccessKey, string SecretKey);

public sealed record ZiplineRunOptions(
    string UserId, string Visibility, IReadOnlyList<string> Hostnames, string FilesRoute, string UrlsRoute,
    bool Extensionless, bool ImportViews, bool ShortUrls);

/// <summary>Imports one Zipline user's files, folders, tags and short links from an export and Zipline's file storage.</summary>
public sealed class ZiplineImportReader(
    ZiplineExports exports,
    FolderImportReader folders,
    IDataProtectionProvider protection,
    ReservedPaths reserved,
    IOptions<AvenvailOptions> options) : IImportReader
{
    public const string KindName = "zipline";
    public const string ProtectorPurpose = "Avenvail.Imports.Secrets.v1";
    public const string FavoriteTag = "Favorite";

    public string Kind => KindName;

    public bool Available => true;

    public IDataProtector Protector => protection.CreateProtector(ProtectorPurpose);

    public static ZiplineStorageSettings Storage(ImportSource source) =>
        JsonSerializer.Deserialize<ZiplineStorageSettings>(source.Settings, JsonSerializerOptions.Web) ?? throw new ImportSourceException("source_invalid", "The source settings are missing.");

    public static ZiplineRunOptions RunOptions(ImportRun run) =>
        JsonSerializer.Deserialize<ZiplineRunOptions>(run.Options, JsonSerializerOptions.Web) ?? throw new ImportSourceException("source_invalid", "The import options are missing.");

    /// <summary>A name Zipline could have stored a file under: one path segment, nothing that climbs out of the directory or prefix.</summary>
    public static bool SafeStorageName(string name) =>
        name.Length is > 0 and <= 255 && name is not ("." or "..") && !name.Contains('/') && !name.Contains('\\') && !name.Any(char.IsControl);

    public static string Join(string route, string name) => route.TrimEnd('/') + "/" + name;

    public async IAsyncEnumerable<ScannedItem> ScanAsync(ImportRun run, [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken ct)
    {
        var snapshot = await exports.LoadRunAsync(run.Id, ct)
            ?? throw new ImportSourceException("export_missing", "The uploaded export is gone. Start a new import and upload it again.");
        var settings = RunOptions(run);
        var user = snapshot.Users.FirstOrDefault(u => u.Id == settings.UserId)
            ?? throw new ImportSourceException("zipline_user", "That Zipline user isn't in the export.");
        var now = DateTime.UtcNow;
        var files = snapshot.Files.Where(f => f.UserId == user.Id).OrderBy(f => f.CreatedAt).ThenBy(f => f.Id, StringComparer.Ordinal).ToList();
        if (files.FirstOrDefault(f => SafeStorageName(f.Name)) is { } probe)
        {
            await ProbeAsync(run.Source, probe, ct);
        }

        var userFolders = snapshot.Folders.Where(f => f.UserId == user.Id).ToDictionary(f => f.Id);
        foreach (var folder in FolderOrder(userFolders))
        {
            var parent = folder.ParentId is { } p && userFolders.ContainsKey(p) ? p : null;
            yield return new ScannedItem(ImportItemKind.Folder, folder.Id, parent, folder.Name, CreatedAt: folder.CreatedAt, ModifiedAt: folder.CreatedAt);
        }

        var tags = snapshot.Tags.Where(t => t.UserId == user.Id)
            .SelectMany(t => t.Files.Select(f => (File: f, t.Name)))
            .GroupBy(x => x.File)
            .ToDictionary(g => g.Key, g => g.Select(x => x.Name).Distinct().ToList());
        var extensionless = settings.Extensionless ? ExtensionlessWinners(snapshot.Files) : [];
        var withLinks = settings.Visibility == ZiplineVisibility.Links;
        var maxBytes = options.Value.MaxUploadBytes;
        foreach (var file in files)
        {
            ct.ThrowIfCancellationRequested();
            var name = string.IsNullOrWhiteSpace(file.OriginalName) ? file.Name : file.OriginalName;
            var parent = file.FolderId is { } f && userFolders.ContainsKey(f) ? f : null;
            string? skip = !SafeStorageName(file.Name) ? "unsafe_path" : file.Size > maxBytes ? "too_large" : null;
            string? privately = settings.Visibility == ZiplineVisibility.Private ? "private_option"
                : file.HasPassword ? "password_protected"
                : file.MaxViews is not null ? "view_limited"
                : file.DeletesAt is { } expires && expires <= now ? "expired"
                : null;
            var fileTags = tags.GetValueOrDefault(file.Id) ?? [];
            if (file.Favorite)
            {
                fileTags = [.. fileTags, FavoriteTag];
            }
            var details = new ImportDetails(
                StorageName: file.Name,
                MimeType: file.Type,
                Tags: fileTags.Count > 0 ? fileTags : null,
                Views: settings.ImportViews ? file.Views : null,
                Share: privately is null,
                ShareExpiresAt: privately is null ? file.DeletesAt : null,
                Links: privately is null && withLinks ? FileLinks(settings, user, file, extensionless) : null);
            yield return new ScannedItem(ImportItemKind.File, file.Id, parent, name, file.Size, file.CreatedAt, file.CreatedAt, skip, privately, details);
        }

        if (!withLinks || !settings.ShortUrls)
        {
            yield break;
        }
        foreach (var url in snapshot.Urls.Where(u => u.UserId == user.Id).OrderBy(u => u.CreatedAt).ThenBy(u => u.Id, StringComparer.Ordinal))
        {
            var skip = !url.Enabled ? "link_disabled"
                : url.HasPassword || url.MaxViews is not null ? "restricted_link"
                : SafeDestination(url.Destination) is not { } destination ? "unsafe_destination"
                : Loops(destination, settings) ? "redirect_loop"
                : null;
            var paths = new List<string> { Join(settings.UrlsRoute, url.Code) };
            if (!string.IsNullOrEmpty(url.Vanity) && url.Vanity != url.Code)
            {
                paths.Add(Join(settings.UrlsRoute, url.Vanity));
            }
            var links = skip is null
                ? settings.Hostnames.SelectMany(h => paths.Select(p => new LegacyPath(h, p, LegacyLinkTarget.External))).ToList()
                : null;
            yield return new ScannedItem(ImportItemKind.Link, url.Id, null, url.Vanity ?? url.Code, CreatedAt: url.CreatedAt, ModifiedAt: url.CreatedAt,
                SkipReason: skip, Details: new ImportDetails(Links: links, Destination: skip is null ? url.Destination : null));
        }
    }

    public Task ScanEndedAsync(ImportRun run)
    {
        exports.DeleteRun(run.Id);
        return Task.CompletedTask;
    }

    /// <summary>Whether a destination leads back to an address this import or an earlier one answers.</summary>
    private bool Loops(Uri destination, ZiplineRunOptions settings)
    {
        var host = LegacyHostnames.Normalize(destination.Host);
        return host is not null && (settings.Hostnames.Contains(host) ||
            (host == LegacyHostnames.Normalize(options.Value.BaseUri.Host) && !reserved.IsReserved(destination.AbsolutePath)));
    }

    /// <summary>An absolute http or https address without credentials, or null.</summary>
    public static Uri? SafeDestination(string value) =>
        value.Length <= LegacyLinkModel.MaxPathLength && Uri.TryCreate(value, UriKind.Absolute, out var uri)
        && uri.Scheme is "http" or "https" && string.IsNullOrEmpty(uri.UserInfo) && !string.IsNullOrEmpty(uri.Host)
            ? uri
            : null;

    private static List<LegacyPath> FileLinks(ZiplineRunOptions settings, ZiplineUser user, ZiplineFile file, Dictionary<string, string> extensionless)
    {
        var filesTarget = user.ViewEnabled || file.Type.StartsWith("text/", StringComparison.OrdinalIgnoreCase) ? LegacyLinkTarget.Page : LegacyLinkTarget.Raw;
        var paths = new List<(string, LegacyLinkTarget)>
        {
            (Join(settings.FilesRoute, file.Name), filesTarget),
            ("/raw/" + file.Name, LegacyLinkTarget.Raw),
            ("/r/" + file.Name, LegacyLinkTarget.Raw),
            ("/view/" + file.Name, LegacyLinkTarget.Page),
        };
        if (Stem(file.Name) is { } stem && extensionless.GetValueOrDefault(stem) == file.Id)
        {
            paths.Add((Join(settings.FilesRoute, stem), filesTarget));
            paths.Add(("/raw/" + stem, LegacyLinkTarget.Raw));
            paths.Add(("/r/" + stem, LegacyLinkTarget.Raw));
        }
        return [.. settings.Hostnames.SelectMany(h => paths.Distinct().Select(p => new LegacyPath(h, p.Item1, p.Item2)))];
    }

    private static string? Stem(string name) => name.IndexOf('.') is > 0 and var dot ? name[..dot] : null;

    /// <summary>
    /// The file each extensionless address opened in Zipline: the newest file whose name starts with it and a dot,
    /// unless a file is named exactly that. Zipline looked across every user, so this does too.
    /// </summary>
    public static Dictionary<string, string> ExtensionlessWinners(IEnumerable<ZiplineFile> files)
    {
        var all = files.ToList();
        var exact = all.Select(f => f.Name).ToHashSet(StringComparer.Ordinal);
        return all.Where(f => Stem(f.Name) is { } s && !exact.Contains(s))
            .GroupBy(f => Stem(f.Name)!, StringComparer.Ordinal)
            .ToDictionary(g => g.Key, g => g.OrderByDescending(f => f.CreatedAt).ThenBy(f => f.Id, StringComparer.Ordinal).First().Id, StringComparer.Ordinal);
    }

    /// <summary>Folders with parents before children. Folders in a parent cycle come last, at the top level.</summary>
    private static List<ZiplineFolder> FolderOrder(Dictionary<string, ZiplineFolder> folders)
    {
        var children = folders.Values
            .Where(f => f.ParentId is { } p && folders.ContainsKey(p))
            .GroupBy(f => f.ParentId!)
            .ToDictionary(g => g.Key, g => g.OrderBy(f => f.Name, StringComparer.Ordinal).ThenBy(f => f.Id, StringComparer.Ordinal).ToList());
        var order = new List<ZiplineFolder>();
        var queue = new Queue<ZiplineFolder>(folders.Values
            .Where(f => f.ParentId is null || !folders.ContainsKey(f.ParentId))
            .OrderBy(f => f.Name, StringComparer.Ordinal).ThenBy(f => f.Id, StringComparer.Ordinal));
        var seen = new HashSet<string>();
        while (queue.TryDequeue(out var folder))
        {
            if (!seen.Add(folder.Id))
            {
                continue;
            }
            order.Add(folder);
            foreach (var child in children.GetValueOrDefault(folder.Id) ?? [])
            {
                queue.Enqueue(child);
            }
        }
        order.AddRange(folders.Values.Where(f => !seen.Contains(f.Id)).OrderBy(f => f.Id, StringComparer.Ordinal).Select(f => f with { ParentId = null }));
        return order;
    }

    private async Task ProbeAsync(ImportSource source, ZiplineFile file, CancellationToken ct)
    {
        try
        {
            var opened = await OpenStorageAsync(source, file.Name, ct);
            await opened.Content.DisposeAsync();
        }
        catch (SourceItemException)
        {
            throw new ImportSourceException("storage_mismatch", $"Avenvail can't find {file.Name} in that storage. Check the folder or bucket and prefix Zipline stored its uploads in.");
        }
    }

    public async Task<SourceFile> OpenAsync(ImportSource source, ImportItem item, CancellationToken ct)
    {
        var details = ImportDetails.Parse(item.Details);
        if (details?.StorageName is not { } name || !SafeStorageName(name))
        {
            throw new SourceItemException("unsafe_path", "The file's stored name isn't safe to read.");
        }
        var opened = await OpenStorageAsync(source, name, ct);
        if (opened.Size != item.Size)
        {
            await opened.Content.DisposeAsync();
            throw new SourceItemException("changed_since_scan", "The stored file's size doesn't match the export. Export again and import new files.");
        }
        return opened;
    }

    private async Task<SourceFile> OpenStorageAsync(ImportSource source, string name, CancellationToken ct)
    {
        var storage = Storage(source);
        if (storage.Type == "local")
        {
            var directory = folders.ResolveDirectory(storage.Root ?? "", storage.Path ?? "");
            string path;
            try
            {
                path = ImportPaths.Resolve(directory, name);
            }
            catch (ImportPaths.UnsafePathException e)
            {
                throw new SourceItemException("unsafe_path", e.Message);
            }
            switch (ImportPaths.Kind(path))
            {
                case EntryKind.Missing:
                    throw new SourceItemException("source_missing", "The file isn't in Zipline's storage.");
                case EntryKind.File:
                    break;
                default:
                    throw new SourceItemException("special_file", "The stored entry isn't a regular file.");
            }
            var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, bufferSize: 81920, FileOptions.Asynchronous | FileOptions.SequentialScan);
            return new SourceFile(stream, stream.Length, null);
        }

        var secrets = source.Secrets is { } protectedSecrets
            ? JsonSerializer.Deserialize<ZiplineSecrets>(Protector.Unprotect(protectedSecrets), JsonSerializerOptions.Web)
            : null;
        if (secrets is null)
        {
            throw new ImportSourceException("credentials_missing", "The storage keys for this import were removed. Start a new import with the keys.");
        }
        var client = S3StorageProvider.CreateClient(new S3Options
        {
            ServiceUrl = storage.Endpoint ?? "",
            Region = string.IsNullOrWhiteSpace(storage.Region) ? "us-east-1" : storage.Region,
            Bucket = storage.Bucket ?? "",
            ForcePathStyle = storage.ForcePathStyle,
            AccessKey = secrets.AccessKey,
            SecretKey = secrets.SecretKey,
        });
        var key = string.IsNullOrEmpty(storage.Prefix) ? name : storage.Prefix.TrimEnd('/') + "/" + name;
        try
        {
            var response = await client.GetObjectAsync(new GetObjectRequest { BucketName = storage.Bucket, Key = key }, ct);
            return new SourceFile(new BoundedReadStream(response.ResponseStream, response.ContentLength, new Owner(response, client)), response.ContentLength, null);
        }
        catch (AmazonS3Exception e) when (e.StatusCode == HttpStatusCode.NotFound)
        {
            client.Dispose();
            throw new SourceItemException("source_missing", "The file isn't in Zipline's storage.");
        }
        catch (AmazonS3Exception e) when (e.StatusCode is HttpStatusCode.Forbidden or HttpStatusCode.Unauthorized)
        {
            client.Dispose();
            throw new ImportSourceException("storage_unreachable", $"The bucket refused the request: {e.ErrorCode ?? e.StatusCode.ToString()}.");
        }
        catch (Exception e) when (e is Amazon.Runtime.AmazonServiceException or Amazon.Runtime.AmazonClientException or HttpRequestException or IOException)
        {
            client.Dispose();
            throw new ImportSourceException("storage_unreachable", $"Avenvail can't read the bucket: {e.Message}");
        }
    }

    private sealed class Owner(GetObjectResponse response, AmazonS3Client client) : IDisposable
    {
        public void Dispose()
        {
            response.Dispose();
            client.Dispose();
        }
    }
}
