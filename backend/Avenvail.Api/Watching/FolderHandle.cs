using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;
using Avenvail.Api.Imports;

namespace Avenvail.Api.Watching;

/// <summary>
/// A folder inside a watched root, opened step by step without following links. On Linux every operation goes through
/// directory handles, so swapping a folder for a link after it was opened can't send a file outside the root. Elsewhere
/// each step is checked by path just before use.
/// </summary>
public sealed class FolderHandle : IDisposable
{
    private readonly int _fd;

    /// <summary>The folder's path, for messages and for platforms without directory handles.</summary>
    public string Path { get; }

    private FolderHandle(int fd, string path)
    {
        _fd = fd;
        Path = path;
    }

    private static readonly Flags? Native = Flags.ForPlatform();

    /// <summary>Opens the configured root. The root itself may be a link; the administrator chose it.</summary>
    public static FolderHandle OpenRoot(string root)
    {
        if (Native is not { } flags)
        {
            return new FolderHandle(-1, root);
        }
        var fd = Sys.open(root, flags.Directory | Flags.CloseOnExec, 0);
        return fd < 0 ? throw Error(root) : new FolderHandle(fd, root);
    }

    /// <summary>The folder at <paramref name="relative"/> (forward slashes), created one level at a time when <paramref name="create"/> is set.</summary>
    public FolderHandle Open(string relative, bool create)
    {
        var current = this;
        try
        {
            foreach (var part in relative.Split('/', StringSplitOptions.RemoveEmptyEntries))
            {
                var next = current.Child(part, create);
                if (!ReferenceEquals(current, this))
                {
                    current.Dispose();
                }
                current = next;
            }
            return ReferenceEquals(current, this) ? current.Child(".", false) : current;
        }
        catch
        {
            if (!ReferenceEquals(current, this))
            {
                current.Dispose();
            }
            throw;
        }
    }

    private FolderHandle Child(string name, bool create)
    {
        CheckName(name, allowDot: true);
        var path = System.IO.Path.Combine(Path, name);
        if (Native is not { } flags)
        {
            if (create && ImportPaths.Kind(path) == EntryKind.Missing)
            {
                Directory.CreateDirectory(path);
            }
            return ImportPaths.Kind(path) == EntryKind.Directory || name == "." ? new FolderHandle(-1, System.IO.Path.GetFullPath(path)) : throw NotPlain(name, path);
        }
        var fd = Sys.openat(_fd, name, flags.Directory | flags.NoFollow | Flags.CloseOnExec, 0);
        if (fd < 0 && Marshal.GetLastPInvokeError() == Errno.NoEntry && create)
        {
            if (Sys.mkdirat(_fd, name, 0b111_111_111) < 0 && Marshal.GetLastPInvokeError() != Errno.Exists)
            {
                throw Error(path);
            }
            fd = Sys.openat(_fd, name, flags.Directory | flags.NoFollow | Flags.CloseOnExec, 0);
        }
        if (fd < 0)
        {
            var errno = Marshal.GetLastPInvokeError();
            throw errno is Errno.Loop or Errno.NotDirectory ? NotPlain(name, path) : Error(path, errno);
        }
        return new FolderHandle(fd, name == "." ? Path : path);
    }

    /// <summary>Whether anything, including a link, has this name in the folder.</summary>
    public bool Exists(string name)
    {
        return Kind(name) != EntryKind.Missing;
    }

    /// <summary>What has this name in the folder, without following links. Errors other than "no such entry" throw.</summary>
    public EntryKind Kind(string name)
    {
        CheckName(name);
        if (Native is not { } flags)
        {
            return ImportPaths.Kind(System.IO.Path.Combine(Path, name));
        }
        var buffer = Marshal.AllocHGlobal(256);
        try
        {
            if (Sys.fstatat(_fd, name, buffer, Flags.SymlinkNoFollow) != 0)
            {
                var errno = Marshal.GetLastPInvokeError();
                return errno == Errno.NoEntry ? EntryKind.Missing : throw Error(System.IO.Path.Combine(Path, name), errno);
            }
            return ((uint)Marshal.ReadInt32(buffer, flags.ModeOffset) & 0xF000) switch
            {
                0x8000 => EntryKind.File,
                0x4000 => EntryKind.Directory,
                0xA000 => EntryKind.Symlink,
                _ => EntryKind.Special,
            };
        }
        finally
        {
            Marshal.FreeHGlobal(buffer);
        }
    }

    /// <summary>Opens a regular file for reading. Links, folders and special files are refused.</summary>
    public FileStream OpenRead(string name)
    {
        CheckName(name);
        var path = System.IO.Path.Combine(Path, name);
        if (Native is not { } flags)
        {
            if (ImportPaths.Kind(path) != EntryKind.File)
            {
                throw new IOException($"{name} isn't a regular file.");
            }
            return new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 81920, FileOptions.Asynchronous | FileOptions.SequentialScan);
        }
        var fd = Sys.openat(_fd, name, flags.NoFollow | Flags.NonBlocking | Flags.CloseOnExec, 0);
        if (fd < 0)
        {
            throw Error(path);
        }
        var handle = new SafeFileHandle(fd, ownsHandle: true);
        if (!IsRegular(fd))
        {
            handle.Dispose();
            throw new IOException($"{name} isn't a regular file.");
        }
        return new FileStream(handle, FileAccess.Read, 81920);
    }

    /// <summary>Who else can touch the names involved in a move, which decides what is safe where rename-without-replace is missing.</summary>
    public enum MoveKind
    {
        /// <summary>Both names may be in use by other programs. Needs rename-without-replace.</summary>
        Shared,
        /// <summary>The target is a new, unguessable name in a folder only Avenvail writes to, so a plain rename can't replace anything.</summary>
        ToFreshName,
        /// <summary>The source is in a folder only Avenvail writes to, so a hard link then unlink can't remove anyone else's file.</summary>
        FromPrivate,
    }

    /// <summary>Set by tests to take the path used on file systems without rename-without-replace.</summary>
    internal static bool PretendNoReplaceUnsupported { get; set; }

    /// <summary>
    /// Moves an entry to another folder without replacing anything already there. Where the file system can't rename
    /// without replacing, as with Docker Desktop and NFS mounts, <paramref name="kind"/> says what is safe instead.
    /// </summary>
    public void Move(string name, FolderHandle target, string targetName, MoveKind kind = MoveKind.Shared)
    {
        CheckName(name);
        CheckName(targetName);
        var from = System.IO.Path.Combine(Path, name);
        var to = System.IO.Path.Combine(target.Path, targetName);
        if (Native is null)
        {
            switch (ImportPaths.Kind(from))
            {
                case EntryKind.File:
                    File.Move(from, to);
                    return;
                case EntryKind.Directory:
                    Directory.Move(from, to);
                    return;
                default:
                    throw new IOException($"{name} isn't a file or folder.");
            }
        }
        if (!PretendNoReplaceUnsupported && Sys.renameat2(_fd, name, target._fd, targetName, Flags.NoReplace) == 0)
        {
            return;
        }
        var errno = PretendNoReplaceUnsupported ? Errno.Invalid : Marshal.GetLastPInvokeError();
        if (errno is not (Errno.Invalid or Errno.NoSys))
        {
            throw Error(from, errno);
        }
        switch (kind)
        {
            case MoveKind.ToFreshName:
                if (target.Exists(targetName))
                {
                    throw new IOException($"{to} already exists.");
                }
                if (Sys.renameat(_fd, name, target._fd, targetName) < 0)
                {
                    throw Error(from);
                }
                return;
            case MoveKind.FromPrivate when Kind(name) == EntryKind.File:
                if (Sys.linkat(_fd, name, target._fd, targetName, 0) < 0)
                {
                    var linkErrno = Marshal.GetLastPInvokeError();
                    throw linkErrno == Errno.Exists ? new IOException($"{to} already exists.") : Unsupported(name, linkErrno);
                }
                if (Sys.unlinkat(_fd, name, 0) < 0)
                {
                    var unlinkErrno = Marshal.GetLastPInvokeError();
                    Sys.unlinkat(target._fd, targetName, 0);
                    throw Error(from, unlinkErrno);
                }
                return;
            default:
                throw Unsupported(name, errno);
        }
    }

    private IOException Unsupported(string name, int errno) =>
        new($"The file system holding {Path} can't move files without risking replacing others ({Marshal.GetPInvokeErrorMessage(errno)}), so Avenvail won't move {name}.");

    public void Delete(string name)
    {
        CheckName(name);
        var path = System.IO.Path.Combine(Path, name);
        if (Native is null)
        {
            if (ImportPaths.Kind(path) == EntryKind.File)
            {
                File.Delete(path);
            }
            return;
        }
        if (Sys.unlinkat(_fd, name, 0) < 0 && Marshal.GetLastPInvokeError() != Errno.NoEntry)
        {
            throw Error(path);
        }
    }

    /// <summary><paramref name="name"/>, or with " (2)" and so on before the extension when that name is taken here or by <paramref name="taken"/>.</summary>
    public string FreeName(string name, Func<string, bool>? taken = null)
    {
        var stem = System.IO.Path.GetFileNameWithoutExtension(name);
        var extension = System.IO.Path.GetExtension(name);
        var candidate = name;
        for (var n = 2; Exists(candidate) || taken?.Invoke(candidate) == true; n++)
        {
            candidate = $"{stem} ({n}){extension}";
        }
        return candidate;
    }

    public void Dispose()
    {
        if (_fd >= 0)
        {
            Sys.close(_fd);
        }
    }

    private static void CheckName(string name, bool allowDot = false)
    {
        if (name.Length == 0 || name.Contains('/') || name.Contains('\0') || name == ".." || (name == "." && !allowDot))
        {
            throw new IOException($"\"{name}\" isn't a valid name.");
        }
    }

    private static IOException NotPlain(string name, string path) =>
        new($"{name} isn't a plain folder, so Avenvail won't use it ({path}).");

    private static IOException Error(string path, int? errno = null)
    {
        var code = errno ?? Marshal.GetLastPInvokeError();
        return code == Errno.Access
            ? new IOException($"Permission denied: {path}", new UnauthorizedAccessException())
            : new IOException($"{Marshal.GetPInvokeErrorMessage(code)}: {path}");
    }

    private static bool IsRegular(int fd)
    {
        var buffer = Marshal.AllocHGlobal(256);
        try
        {
            return Sys.fstat(fd, buffer) == 0 && ((uint)Marshal.ReadInt32(buffer, Native!.ModeOffset) & 0xF000) == 0x8000;
        }
        finally
        {
            Marshal.FreeHGlobal(buffer);
        }
    }

    private static class Errno
    {
        public const int NoEntry = 2;
        public const int Access = 13;
        public const int Exists = 17;
        public const int NotDirectory = 20;
        public const int Invalid = 22;
        public const int NoSys = 38;
        public const int Loop = 40;
    }

    private sealed record Flags(int Directory, int NoFollow, int ModeOffset)
    {
        public const int CloseOnExec = 0x80000;
        public const int NonBlocking = 0x800;
        public const int SymlinkNoFollow = 0x100;
        public const uint NoReplace = 1;

        public static Flags? ForPlatform() => !OperatingSystem.IsLinux() ? null : RuntimeInformation.ProcessArchitecture switch
        {
            Architecture.X64 => new Flags(0x10000, 0x20000, 24),
            Architecture.Arm64 => new Flags(0x4000, 0x8000, 16),
            _ => null,
        };
    }

#pragma warning disable SYSLIB1054 // LibraryImport needs unsafe code, which the project doesn't allow.
#pragma warning disable IDE1006
    private static class Sys
    {
        [DllImport("libc", SetLastError = true, CharSet = CharSet.Ansi, BestFitMapping = false, ThrowOnUnmappableChar = true)]
        [DefaultDllImportSearchPaths(DllImportSearchPath.SafeDirectories)]
        public static extern int open(string path, int flags, int mode);

        [DllImport("libc", SetLastError = true, CharSet = CharSet.Ansi, BestFitMapping = false, ThrowOnUnmappableChar = true)]
        [DefaultDllImportSearchPaths(DllImportSearchPath.SafeDirectories)]
        public static extern int openat(int dirfd, string path, int flags, int mode);

        [DllImport("libc", SetLastError = true, CharSet = CharSet.Ansi, BestFitMapping = false, ThrowOnUnmappableChar = true)]
        [DefaultDllImportSearchPaths(DllImportSearchPath.SafeDirectories)]
        public static extern int mkdirat(int dirfd, string path, int mode);

        [DllImport("libc", SetLastError = true, CharSet = CharSet.Ansi, BestFitMapping = false, ThrowOnUnmappableChar = true)]
        [DefaultDllImportSearchPaths(DllImportSearchPath.SafeDirectories)]
        public static extern int renameat2(int olddirfd, string oldpath, int newdirfd, string newpath, uint flags);

        [DllImport("libc", SetLastError = true, CharSet = CharSet.Ansi, BestFitMapping = false, ThrowOnUnmappableChar = true)]
        [DefaultDllImportSearchPaths(DllImportSearchPath.SafeDirectories)]
        public static extern int renameat(int olddirfd, string oldpath, int newdirfd, string newpath);

        [DllImport("libc", SetLastError = true, CharSet = CharSet.Ansi, BestFitMapping = false, ThrowOnUnmappableChar = true)]
        [DefaultDllImportSearchPaths(DllImportSearchPath.SafeDirectories)]
        public static extern int linkat(int olddirfd, string oldpath, int newdirfd, string newpath, int flags);

        [DllImport("libc", SetLastError = true, CharSet = CharSet.Ansi, BestFitMapping = false, ThrowOnUnmappableChar = true)]
        [DefaultDllImportSearchPaths(DllImportSearchPath.SafeDirectories)]
        public static extern int unlinkat(int dirfd, string path, int flags);

        [DllImport("libc", SetLastError = true, CharSet = CharSet.Ansi, BestFitMapping = false, ThrowOnUnmappableChar = true)]
        [DefaultDllImportSearchPaths(DllImportSearchPath.SafeDirectories)]
        public static extern int fstatat(int dirfd, string path, IntPtr buffer, int flags);

        [DllImport("libc", SetLastError = true)]
        [DefaultDllImportSearchPaths(DllImportSearchPath.SafeDirectories)]
        public static extern int fstat(int fd, IntPtr buffer);

        [DllImport("libc")]
        [DefaultDllImportSearchPaths(DllImportSearchPath.SafeDirectories)]
        public static extern int close(int fd);
    }
#pragma warning restore IDE1006
#pragma warning restore SYSLIB1054
}
