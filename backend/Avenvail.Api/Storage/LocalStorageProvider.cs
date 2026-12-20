namespace Avenvail.Api.Storage;

/// <summary>
/// Filesystem provider. Objects are written to a staging file, flushed to disk and atomically
/// moved into place, so a key either holds a complete object or nothing.
/// </summary>
public sealed class LocalStorageProvider : IStorageProvider, IStorageCapacity, IStorageMaintenance, IStorageAdoption
{
    private const int BufferSize = 81920;
    private readonly string _root;
    private readonly string _staging;
    private readonly Func<string, string?> _mountOf;

    public LocalStorageProvider(string root) : this(root, MountOf)
    {
    }

    internal LocalStorageProvider(string root, Func<string, string?> mountOf)
    {
        _mountOf = mountOf;
        _root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(root)) + Path.DirectorySeparatorChar;
        _staging = Path.Combine(_root, ".staging");
        Directory.CreateDirectory(_staging);
    }

    public string Id => "local";

    public async Task<StoredObject> PutAsync(string key, Stream content, CancellationToken ct)
    {
        var final = Resolve(key);
        if (File.Exists(final))
        {
            throw new StorageObjectExistsException(key);
        }

        var staging = Path.Combine(_staging, Guid.NewGuid().ToString("N"));
        try
        {
            long size;
            await using (var fs = new FileStream(staging, FileMode.CreateNew, FileAccess.Write, FileShare.None, BufferSize, FileOptions.Asynchronous))
            {
                await content.CopyToAsync(fs, BufferSize, ct);
                using (new PerformanceMetrics.Timing(PerformanceMetrics.Flush))
                {
                    fs.Flush(flushToDisk: true);
                }
                size = fs.Length;
            }
            Directory.CreateDirectory(Path.GetDirectoryName(final)!);
            try
            {
                File.Move(staging, final, overwrite: false);
            }
            catch (IOException) when (File.Exists(final))
            {
                throw new StorageObjectExistsException(key);
            }
            return new StoredObject(key, size);
        }
        catch
        {
            TryDelete(staging);
            throw;
        }
    }

    /// <summary>
    /// Renames the file into place when it's on the same mount as the root, so it's always under one of the two names. From
    /// another mount it's copied to the staging folder, flushed, renamed into place and only then deleted, so a crash at any
    /// point leaves the original where it was.
    /// </summary>
    public async Task<StoredObject> AdoptAsync(string key, string path, CancellationToken ct)
    {
        var final = Resolve(key);
        if (File.Exists(final))
        {
            throw new StorageObjectExistsException(key);
        }
        path = Path.GetFullPath(path);
        Directory.CreateDirectory(Path.GetDirectoryName(final)!);
        if (_mountOf(path) is { } mount && mount == _mountOf(final))
        {
            long size;
            using (var fs = new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None, 1, FileOptions.None))
            {
                using (new PerformanceMetrics.Timing(PerformanceMetrics.Flush))
                {
                    fs.Flush(flushToDisk: true);
                }
                size = fs.Length;
            }
            try
            {
                File.Move(path, final, overwrite: false);
            }
            catch (IOException) when (File.Exists(final))
            {
                throw new StorageObjectExistsException(key);
            }
            return new StoredObject(key, size);
        }

        StoredObject stored;
        await using (var source = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, BufferSize, FileOptions.Asynchronous | FileOptions.SequentialScan))
        {
            stored = await PutAsync(key, source, ct);
        }
        TryDelete(path);
        return stored;
    }

    /// <summary>The mount point a path is on: the longest mounted root it starts with, or null when none matches.</summary>
    internal static string? MountOf(string path)
    {
        var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        string? best = null;
        foreach (var drive in DriveInfo.GetDrives())
        {
            var root = Path.TrimEndingDirectorySeparator(drive.RootDirectory.FullName);
            var within = path.Equals(root, comparison) || path.StartsWith(root.EndsWith(Path.DirectorySeparatorChar) ? root : root + Path.DirectorySeparatorChar, comparison);
            if (within && (best is null || root.Length > best.Length))
            {
                best = root;
            }
        }
        return best;
    }

    public Task<Stream> OpenReadAsync(string key, ReadRange? range, CancellationToken ct)
    {
        range?.Validate();
        var path = Resolve(key);
        FileStream fs;
        try
        {
            fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete, BufferSize, FileOptions.Asynchronous | FileOptions.SequentialScan);
        }
        catch (Exception e) when (e is FileNotFoundException or DirectoryNotFoundException ||
                                  (e is UnauthorizedAccessException && Directory.Exists(path)))
        {
            throw new StorageObjectNotFoundException(key);
        }

        if (range is not { } r)
        {
            return Task.FromResult<Stream>(fs);
        }
        if (r.Offset + r.Length > fs.Length)
        {
            fs.Dispose();
            throw new ArgumentOutOfRangeException(nameof(range), "Range extends past the end of the object.");
        }
        fs.Seek(r.Offset, SeekOrigin.Begin);
        return Task.FromResult<Stream>(new BoundedReadStream(fs, r.Length));
    }

    public Task<ObjectMetadata> StatAsync(string key, CancellationToken ct)
    {
        var info = new FileInfo(Resolve(key));
        return info.Exists
            ? Task.FromResult(new ObjectMetadata(info.Length))
            : throw new StorageObjectNotFoundException(key);
    }

    public Task DeleteAsync(string key, CancellationToken ct)
    {
        var path = Resolve(key);
        try
        {
            File.Delete(path);
        }
        catch (DirectoryNotFoundException)
        {
        }
        return Task.CompletedTask;
    }

    public long? GetAvailableBytes() => new DriveInfo(_root).AvailableFreeSpace;

    public Task<int> PurgeAbandonedWritesAsync(DateTime olderThan, CancellationToken ct)
    {
        var purged = 0;
        foreach (var file in new DirectoryInfo(_staging).EnumerateFiles())
        {
            ct.ThrowIfCancellationRequested();
            if (file.LastWriteTimeUtc < olderThan && TryDelete(file.FullName))
            {
                purged++;
            }
        }
        return Task.FromResult(purged);
    }

    /// <summary>
    /// Maps a key to a path under the root. Links anywhere below the root are refused, so a
    /// misplaced symlink or junction cannot redirect reads, writes or deletes outside it.
    /// </summary>
    private string Resolve(string key)
    {
        StorageKeys.Validate(key);
        var full = Path.GetFullPath(Path.Combine(_root, key));
        if (!full.StartsWith(_root, StringComparison.Ordinal))
        {
            throw new ArgumentException("Storage key escapes the storage root.", nameof(key));
        }

        var current = _root;
        foreach (var segment in key.Split('/'))
        {
            current = Path.Combine(current, segment);
            FileAttributes attributes;
            try
            {
                attributes = File.GetAttributes(current);
            }
            catch (Exception e) when (e is FileNotFoundException or DirectoryNotFoundException)
            {
                break;
            }
            if (attributes.HasFlag(FileAttributes.ReparsePoint))
            {
                throw new IOException($"Storage path for '{key}' passes through a link; links inside the storage root are not allowed.");
            }
        }
        return full;
    }

    private static bool TryDelete(string path)
    {
        try
        {
            File.Delete(path);
            return true;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }
}
