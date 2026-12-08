using Avenvail.Api.Imports;

namespace Avenvail.Api.Watching;

/// <param name="Path">Relative to the watched folder, with forward slashes.</param>
public sealed record WatchedFile(string Path, string FullPath, long Size, DateTime ModifiedAt);

/// <param name="Unscanned">Subfolders, relative to the watched folder, whose contents couldn't be listed.</param>
public sealed record WatchedScan(List<WatchedFile> Files, List<string> Unscanned)
{
    private readonly HashSet<string> _present = Files.Select(f => f.Path).ToHashSet(StringComparer.Ordinal);

    /// <summary>Whether <paramref name="path"/> was confirmed absent, rather than in a part of the folder that couldn't be listed.</summary>
    public bool Absent(string path) =>
        !_present.Contains(path) && !Unscanned.Exists(u => path == u || path.StartsWith(u + "/", StringComparison.Ordinal));
}

/// <summary>Lists the files in a watched folder.</summary>
public static class WatchedFolderScanner
{
    /// <summary>Where files go after import with <see cref="AfterImportActions.Move"/>. Hidden, so it is never scanned.</summary>
    public const string DoneFolder = ".avenvail-done";

    /// <summary>Where files wait while they are imported, so a new file at the same path is a separate file.</summary>
    public const string ClaimFolder = ".avenvail-importing";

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
    /// Every regular file in the folder, oldest first, and the subfolders that couldn't be listed or were too deep, whose
    /// files are unknown. Links, special files and ignored names are left alone.
    /// </summary>
    public static WatchedScan Scan(string directory, int maxDepth)
    {
        var found = new List<WatchedFile>();
        var unscanned = new List<string>();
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
                unscanned.Add(dir.Relative);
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
                    case EntryKind.Directory:
                        unscanned.Add(relative);
                        break;
                    case EntryKind.File:
                        try
                        {
                            var info = new FileInfo(entry);
                            found.Add(new WatchedFile(relative, entry, info.Length, info.LastWriteTimeUtc));
                        }
                        catch (Exception e) when (e is UnauthorizedAccessException or IOException)
                        {
                            unscanned.Add(relative);
                        }
                        break;
                }
            }
        }
        found.Sort((a, b) => a.ModifiedAt != b.ModifiedAt ? a.ModifiedAt.CompareTo(b.ModifiedAt) : string.CompareOrdinal(a.Path, b.Path));
        return new WatchedScan(found, unscanned);
    }

    /// <summary>
    /// The directory at <paramref name="relative"/> under <paramref name="root"/>, created one level at a time when missing.
    /// Every step is checked without following links, so the result can't be outside the root.
    /// </summary>
    public static string SafeDirectory(string root, string relative)
    {
        var current = root;
        foreach (var part in relative.Split('/', StringSplitOptions.RemoveEmptyEntries))
        {
            if (part is "." or "..")
            {
                throw new IOException("The path can't contain . or .. segments.");
            }
            current = System.IO.Path.Combine(current, part);
            if (ImportPaths.Kind(current) == EntryKind.Missing)
            {
                try
                {
                    Directory.CreateDirectory(current);
                }
                catch (IOException) when (ImportPaths.Kind(current) != EntryKind.Missing)
                {
                }
            }
            if (ImportPaths.Kind(current) != EntryKind.Directory)
            {
                throw new IOException($"{part} isn't a plain folder, so Avenvail won't put files in it.");
            }
        }
        return current;
    }

    /// <summary>A free path for <paramref name="relative"/> under <paramref name="directory"/>, adding " (2)" and so on before the extension when taken.</summary>
    public static string FreePath(string directory, string relative)
    {
        var target = System.IO.Path.Combine(directory, relative);
        if (ImportPaths.Kind(target) == EntryKind.Missing)
        {
            return target;
        }
        var folder = System.IO.Path.GetDirectoryName(target)!;
        var stem = System.IO.Path.GetFileNameWithoutExtension(target);
        var extension = System.IO.Path.GetExtension(target);
        for (var n = 2; ; n++)
        {
            var candidate = System.IO.Path.Combine(folder, $"{stem} ({n}){extension}");
            if (ImportPaths.Kind(candidate) == EntryKind.Missing)
            {
                return candidate;
            }
        }
    }
}
