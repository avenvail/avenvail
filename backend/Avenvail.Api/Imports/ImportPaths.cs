using System.Runtime.InteropServices;

namespace Avenvail.Api.Imports;

public enum EntryKind
{
    Missing,
    File,
    Directory,
    Symlink,
    Special,
}

/// <summary>Resolves paths inside the configured import roots, refusing anything that could escape them.</summary>
public static class ImportPaths
{
    public sealed class UnsafePathException(string message) : Exception(message);

    /// <summary>The configured root that matches <paramref name="root"/> exactly, with links in it resolved.</summary>
    public static string? FindRoot(IEnumerable<string> roots, string root)
    {
        foreach (var configured in roots)
        {
            if (string.Equals(Trim(configured), Trim(root), StringComparison.Ordinal))
            {
                return Canonical(configured);
            }
        }
        return null;
    }

    public static string Canonical(string path)
    {
        var full = Path.GetFullPath(path);
        var info = new DirectoryInfo(full);
        return Trim(info.ResolveLinkTarget(returnFinalTarget: true)?.FullName ?? info.FullName);
    }

    /// <summary>
    /// Joins a relative path to a root and checks that every step stays inside it and none is a link.
    /// The root itself may be a link; it was configured by the administrator.
    /// </summary>
    public static string Resolve(string root, string relative)
    {
        relative = (relative ?? "").Replace('\\', '/').Trim();
        if (Path.IsPathRooted(relative) || relative.Contains('\0'))
        {
            throw new UnsafePathException("Paths are relative to the import root.");
        }
        var current = root;
        foreach (var part in relative.Split('/', StringSplitOptions.RemoveEmptyEntries))
        {
            if (part is "." or "..")
            {
                throw new UnsafePathException("Paths can't contain . or .. segments.");
            }
            current = Path.Combine(current, part);
            var kind = Kind(current);
            if (kind == EntryKind.Symlink)
            {
                throw new UnsafePathException("Paths can't pass through a symbolic link.");
            }
        }
        var full = Path.GetFullPath(current);
        if (full != root && !full.StartsWith(root + Path.DirectorySeparatorChar, StringComparison.Ordinal))
        {
            throw new UnsafePathException("The path is outside the import root.");
        }
        return full;
    }

    /// <summary>The path relative to <paramref name="root"/>, with forward slashes.</summary>
    public static string Relative(string root, string path) => Path.GetRelativePath(root, path).Replace('\\', '/');

    /// <summary>What an entry is, without following links.</summary>
    public static EntryKind Kind(string path)
    {
        FileSystemInfo info = new FileInfo(path);
        if (!info.Exists)
        {
            info = new DirectoryInfo(path);
            if (!info.Exists)
            {
                return info.LinkTarget is null && new FileInfo(path).LinkTarget is null ? EntryKind.Missing : EntryKind.Symlink;
            }
        }
        if (info.LinkTarget is not null || info.Attributes.HasFlag(FileAttributes.ReparsePoint))
        {
            return EntryKind.Symlink;
        }
        if (info is DirectoryInfo)
        {
            return EntryKind.Directory;
        }
        return IsRegularFile(path) ? EntryKind.File : EntryKind.Special;
    }

    private static string Trim(string path) => path.Length > 1 ? path.TrimEnd('/', '\\') : path;

    private const uint TypeMask = 0xF000;
    private const uint RegularType = 0x8000;

    /// <summary>
    /// Devices, sockets and named pipes look like plain files to .NET on Unix, and opening a pipe blocks,
    /// so the file type comes from lstat where it is available.
    /// </summary>
    private static bool IsRegularFile(string path)
    {
        if (!OperatingSystem.IsLinux())
        {
            return true;
        }
        var offset = RuntimeInformation.ProcessArchitecture switch
        {
            Architecture.X64 => 24,
            Architecture.Arm64 => 16,
            _ => -1,
        };
        if (offset < 0)
        {
            return true;
        }
        var buffer = Marshal.AllocHGlobal(256);
        try
        {
            if (Lstat(path, buffer) != 0)
            {
                return false;
            }
            var mode = (uint)Marshal.ReadInt32(buffer, offset);
            return (mode & TypeMask) == RegularType;
        }
        finally
        {
            Marshal.FreeHGlobal(buffer);
        }
    }

#pragma warning disable SYSLIB1054 // LibraryImport needs unsafe code, which the project doesn't allow.
    [DllImport("libc", EntryPoint = "lstat", CharSet = CharSet.Ansi, BestFitMapping = false, ThrowOnUnmappableChar = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.SafeDirectories)]
    private static extern int Lstat(string path, IntPtr buffer);
#pragma warning restore SYSLIB1054
}
