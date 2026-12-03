using System.Text.Json;
using Microsoft.Extensions.Options;
using Avenvail.Api.Configuration;

namespace Avenvail.Api.Imports;

/// <summary>
/// An item as the source describes it. <see cref="SkipReason"/> marks items the source can't provide and
/// <see cref="PrivateReason"/> items that must not be shared.
/// </summary>
public sealed record ScannedItem(
    ImportItemKind Kind,
    string Key,
    string? ParentKey,
    string Name,
    long Size = 0,
    DateTime? CreatedAt = null,
    DateTime? ModifiedAt = null,
    string? SkipReason = null,
    string? PrivateReason = null,
    ImportDetails? Details = null);

/// <summary>Where an old address leads: the share page, its raw bytes, a download, or an outside address.</summary>
public enum LegacyLinkTarget
{
    Page,
    Raw,
    Download,
    External,
}

public sealed record LegacyPath(string Host, string Path, LegacyLinkTarget Target);

/// <summary>Metadata beyond the ledger columns: what to attach to the file, and the old addresses that should lead to it.</summary>
/// <param name="StorageName">The object's name in the source storage, when it differs from the key.</param>
/// <param name="Share">Whether the file was public in the source and gets a share.</param>
/// <param name="Destination">For a link item, the address it redirects to.</param>
public sealed record ImportDetails(
    string? StorageName = null,
    string? MimeType = null,
    IReadOnlyList<string>? Tags = null,
    long? Views = null,
    bool Share = false,
    DateTime? ShareExpiresAt = null,
    IReadOnlyList<LegacyPath>? Links = null,
    string? Destination = null)
{
    public static ImportDetails? Parse(string? json) =>
        json is null ? null : JsonSerializer.Deserialize<ImportDetails>(json, ImportJson.Options);

    public string ToJson() => JsonSerializer.Serialize(this, ImportJson.Options);
}

/// <summary>How an import from a file host treats what was public there.</summary>
public static class ImportVisibility
{
    /// <summary>Public files get a share and their old addresses redirect to it.</summary>
    public const string Links = "links";

    /// <summary>Public files get a share; old addresses don't redirect.</summary>
    public const string Shares = "shares";

    /// <summary>Everything is imported privately.</summary>
    public const string Private = "private";

    public static readonly string[] All = [Links, Shares, Private];
}

public static class ImportJson
{
    public static readonly JsonSerializerOptions Options = new(JsonSerializerOptions.Web)
    {
        DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull,
        Converters = { new System.Text.Json.Serialization.JsonStringEnumConverter(JsonNamingPolicy.SnakeCaseLower) },
    };
}

/// <summary>A source file opened for copying, checked against what the scan saw.</summary>
public sealed record SourceFile(Stream Content, long Size, DateTime? ModifiedAt);

public sealed class SourceItemException(string reason, string message) : Exception(message)
{
    public string Reason { get; } = reason;
}

/// <summary>The source as a whole can't be read. <see cref="Code"/> is a stable code the dashboard translates.</summary>
public sealed class ImportSourceException(string code, string message) : Exception(message)
{
    public string Code { get; } = code;
}

/// <summary>Reads one kind of import source. Readers never change the source.</summary>
public interface IImportReader
{
    string Kind { get; }

    /// <summary>Whether the reader can be used on this instance (its configuration is in place).</summary>
    bool Available { get; }

    IAsyncEnumerable<ScannedItem> ScanAsync(ImportRun run, CancellationToken ct);

    /// <summary>Called once a run's scan ends, whether it succeeded or not.</summary>
    Task ScanEndedAsync(ImportRun run) => Task.CompletedTask;

    /// <summary>Opens a file item for reading. Throws <see cref="SourceItemException"/> when it is gone or changed.</summary>
    Task<SourceFile> OpenAsync(ImportSource source, ImportItem item, CancellationToken ct);
}

public sealed class ImportOptions
{
    /// <summary>Folders inside the container that folder imports may read. Empty turns folder imports off.</summary>
    public List<string> Roots { get; set; } = [];

    /// <summary>Most items one scan may list.</summary>
    public int MaxItems { get; set; } = 500_000;

    public int MaxDepth { get; set; } = 64;

    /// <summary>Items copied before the import job yields its worker to other jobs.</summary>
    public int BatchItems { get; set; } = 100;

    public TimeSpan BatchTime { get; set; } = TimeSpan.FromSeconds(20);

    /// <summary>Largest Zipline export Avenvail reads.</summary>
    public long MaxExportBytes { get; set; } = 1024L * 1024 * 1024;
}

public sealed record FolderSourceSettings(string Root, string Path);

/// <summary>Imports a folder tree from inside an import root. Subfolders become folders; links and special files are skipped.</summary>
public sealed class FolderImportReader(IOptions<AvenvailOptions> options) : IImportReader
{
    public const string KindName = "folder";

    private static readonly HashSet<string> SystemFiles = new(StringComparer.OrdinalIgnoreCase) { "Thumbs.db", "desktop.ini", "$RECYCLE.BIN", "System Volume Information", "lost+found" };

    public string Kind => KindName;

    public bool Available => options.Value.Imports.Roots.Count > 0;

    public static FolderSourceSettings Settings(ImportSource source) =>
        JsonSerializer.Deserialize<FolderSourceSettings>(source.Settings, JsonSerializerOptions.Web) ?? throw new ImportSourceException("source_invalid", "The source settings are missing.");

    /// <summary>The canonical directory for a root and relative path, or an error a person can act on.</summary>
    public string ResolveDirectory(string root, string path)
    {
        var canonicalRoot = ImportPaths.FindRoot(options.Value.Imports.Roots, root)
            ?? throw new ImportSourceException("root_unknown", "That import root isn't configured.");
        if (!Directory.Exists(canonicalRoot))
        {
            throw new ImportSourceException("root_missing", "The import root doesn't exist inside the container.");
        }
        string directory;
        try
        {
            directory = ImportPaths.Resolve(canonicalRoot, path);
        }
        catch (ImportPaths.UnsafePathException e)
        {
            throw new ImportSourceException("path_unsafe", e.Message);
        }
        if (ImportPaths.Kind(directory) != EntryKind.Directory)
        {
            throw new ImportSourceException("path_missing", "There is no folder at that path.");
        }
        return directory;
    }

    public async IAsyncEnumerable<ScannedItem> ScanAsync(ImportRun run, [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken ct)
    {
        var settings = Settings(run.Source);
        var top = ResolveDirectory(settings.Root, settings.Path);
        var limits = options.Value;
        var pending = new Queue<(string Path, string? Key, int Depth)>();
        pending.Enqueue((top, null, 0));
        while (pending.TryDequeue(out var dir))
        {
            ct.ThrowIfCancellationRequested();
            List<string> entries;
            try
            {
                entries = [.. Directory.EnumerateFileSystemEntries(dir.Path).Order(StringComparer.Ordinal)];
            }
            catch (Exception e) when (e is UnauthorizedAccessException or IOException)
            {
                throw new ImportSourceException("unreadable", $"Avenvail can't read {(dir.Key is null ? "the source folder" : dir.Key)}: {e.Message}");
            }
            foreach (var entry in entries)
            {
                var name = Path.GetFileName(entry);
                var key = dir.Key is null ? name : $"{dir.Key}/{name}";
                var kind = ImportPaths.Kind(entry);
                var hidden = name.StartsWith('.') || SystemFiles.Contains(name);
                switch (kind)
                {
                    case EntryKind.Directory when hidden:
                        yield return new ScannedItem(ImportItemKind.Folder, key, dir.Key, name, SkipReason: "system_file");
                        break;
                    case EntryKind.Directory when dir.Depth + 1 > limits.Imports.MaxDepth:
                        yield return new ScannedItem(ImportItemKind.Folder, key, dir.Key, name, SkipReason: "too_deep");
                        break;
                    case EntryKind.Directory when !Readable(entry):
                        yield return new ScannedItem(ImportItemKind.Folder, key, dir.Key, name, SkipReason: "unreadable");
                        break;
                    case EntryKind.Directory:
                        var info = new DirectoryInfo(entry);
                        yield return new ScannedItem(ImportItemKind.Folder, key, dir.Key, name, CreatedAt: info.LastWriteTimeUtc, ModifiedAt: info.LastWriteTimeUtc);
                        pending.Enqueue((entry, key, dir.Depth + 1));
                        break;
                    case EntryKind.File:
                        var file = new FileInfo(entry);
                        var reason = hidden ? "system_file" : file.Length > limits.MaxUploadBytes ? "too_large" : null;
                        yield return new ScannedItem(ImportItemKind.File, key, dir.Key, name, file.Length, file.LastWriteTimeUtc, file.LastWriteTimeUtc, reason);
                        break;
                    case EntryKind.Symlink:
                        yield return new ScannedItem(ImportItemKind.File, key, dir.Key, name, SkipReason: "symlink");
                        break;
                    case EntryKind.Special:
                        yield return new ScannedItem(ImportItemKind.File, key, dir.Key, name, SkipReason: "special_file");
                        break;
                    case EntryKind.Missing:
                        break;
                }
            }
            await Task.Yield();
        }
    }

    private static bool Readable(string directory)
    {
        try
        {
            using var entries = Directory.EnumerateFileSystemEntries(directory).GetEnumerator();
            entries.MoveNext();
            return true;
        }
        catch (Exception e) when (e is UnauthorizedAccessException or IOException)
        {
            return false;
        }
    }

    public Task<SourceFile> OpenAsync(ImportSource source, ImportItem item, CancellationToken ct)
    {
        var settings = Settings(source);
        var top = ResolveDirectory(settings.Root, settings.Path);
        string path;
        try
        {
            path = ImportPaths.Resolve(top, item.Key);
        }
        catch (ImportPaths.UnsafePathException e)
        {
            throw new SourceItemException("unsafe_path", e.Message);
        }
        switch (ImportPaths.Kind(path))
        {
            case EntryKind.Missing:
                throw new SourceItemException("source_missing", "The file is no longer in the source folder.");
            case EntryKind.File:
                break;
            default:
                throw new SourceItemException("changed_since_scan", "The entry is no longer a regular file.");
        }
        var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, bufferSize: 81920, FileOptions.Asynchronous | FileOptions.SequentialScan);
        var info = new FileInfo(path);
        if (info.Length != item.Size || info.LastWriteTimeUtc != item.SourceModifiedAt)
        {
            stream.Dispose();
            throw new SourceItemException("changed_since_scan", "The file changed after the scan. Scan the source again to import it.");
        }
        return Task.FromResult(new SourceFile(stream, info.Length, info.LastWriteTimeUtc));
    }
}
