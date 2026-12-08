using Avenvail.Api.Imports;

namespace Avenvail.Api.Watching;

/// <param name="Path">Relative to the watched folder, with forward slashes.</param>
public sealed record WatchedFile(string Path, string FullPath, long Size, DateTime ModifiedAt);

/// <summary>Lists the files in a watched folder that are ready to pick up.</summary>
public static class WatchedFolderScanner
{
    /// <summary>Where files go after import with <see cref="AfterImportActions.Move"/>. Hidden, so it is never scanned.</summary>
    public const string DoneFolder = ".avenvail-done";

    private static readonly HashSet<string> SystemNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "Thumbs.db", "desktop.ini", "$RECYCLE.BIN", "System Volume Information", "lost+found", "@eaDir", "#recycle",
    };

    private static readonly HashSet<string> PartialExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".part", ".partial", ".tmp", ".temp", ".crdownload", ".download", ".filepart", ".!sync", ".!qb", ".opdownload",
    };

    /// <summary>Hidden files and folders, system files and files that look like downloads in progress.</summary>
    public static bool Ignored(string name) =>
        name.StartsWith('.') || name.StartsWith("~$", StringComparison.Ordinal) || SystemNames.Contains(name) ||
        PartialExtensions.Contains(System.IO.Path.GetExtension(name));

    /// <summary>
    /// Regular files that haven't changed for <paramref name="settle"/>, oldest first. Links, special files and ignored
    /// names are left alone, and folders deeper than <paramref name="maxDepth"/> aren't entered.
    /// </summary>
    public static List<WatchedFile> Ready(string directory, DateTime now, TimeSpan settle, int maxDepth)
    {
        var found = new List<WatchedFile>();
        var pending = new Queue<(string Path, string? Relative, int Depth)>();
        pending.Enqueue((directory, null, 0));
        while (pending.TryDequeue(out var dir))
        {
            IEnumerable<string> entries;
            try
            {
                entries = [.. Directory.EnumerateFileSystemEntries(dir.Path)];
            }
            catch (Exception e) when (e is UnauthorizedAccessException or IOException && dir.Relative is not null)
            {
                continue;
            }
            foreach (var entry in entries)
            {
                var name = System.IO.Path.GetFileName(entry);
                if (Ignored(name))
                {
                    continue;
                }
                var relative = dir.Relative is null ? name : $"{dir.Relative}/{name}";
                switch (ImportPaths.Kind(entry))
                {
                    case EntryKind.Directory when dir.Depth < maxDepth:
                        pending.Enqueue((entry, relative, dir.Depth + 1));
                        break;
                    case EntryKind.File:
                        var info = new FileInfo(entry);
                        if (now - info.LastWriteTimeUtc >= settle)
                        {
                            found.Add(new WatchedFile(relative, entry, info.Length, info.LastWriteTimeUtc));
                        }
                        break;
                }
            }
        }
        found.Sort((a, b) => a.ModifiedAt != b.ModifiedAt ? a.ModifiedAt.CompareTo(b.ModifiedAt) : string.CompareOrdinal(a.Path, b.Path));
        return found;
    }

    /// <summary>A free path for <paramref name="relative"/> under <paramref name="directory"/>, adding " (2)" and so on before the extension when taken.</summary>
    public static string FreePath(string directory, string relative)
    {
        var target = System.IO.Path.Combine(directory, relative);
        if (!File.Exists(target) && !Directory.Exists(target))
        {
            return target;
        }
        var folder = System.IO.Path.GetDirectoryName(target)!;
        var stem = System.IO.Path.GetFileNameWithoutExtension(target);
        var extension = System.IO.Path.GetExtension(target);
        for (var n = 2; ; n++)
        {
            var candidate = System.IO.Path.Combine(folder, $"{stem} ({n}){extension}");
            if (!File.Exists(candidate) && !Directory.Exists(candidate))
            {
                return candidate;
            }
        }
    }
}
