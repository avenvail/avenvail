namespace Avenvail.Api.Storage;

public sealed record StagedUpload(Guid Id, DateTime LastWriteUtc);

public sealed class StagedUploadMissingException(Guid id) : Exception($"Staged bytes for upload session {id} are missing.");

/// <summary>
/// Holds the bytes of unfinished resumable uploads until they are complete and committed to object storage.
/// The database records how many bytes a session has; staging may hold more after a crash and is cut back on the next write.
/// </summary>
public interface IUploadStaging
{
    Task CreateAsync(Guid id, CancellationToken ct);

    /// <summary>
    /// Writes <paramref name="content"/> at <paramref name="offset"/> and returns how many bytes it wrote.
    /// All or nothing: on any failure, including cancellation, nothing past <paramref name="offset"/> is kept.
    /// </summary>
    /// <exception cref="UploadTooLargeException">The content is longer than <paramref name="maxBytes"/>.</exception>
    /// <exception cref="StagedUploadMissingException">The staged bytes are gone or shorter than <paramref name="offset"/>.</exception>
    Task<long> WriteAsync(Guid id, long offset, Stream content, long maxBytes, CancellationToken ct);

    /// <summary>Opens the first <paramref name="length"/> staged bytes for reading.</summary>
    /// <exception cref="StagedUploadMissingException">The staged bytes are gone or shorter than <paramref name="length"/>.</exception>
    Stream OpenRead(Guid id, long length);

    void Delete(Guid id);

    IEnumerable<StagedUpload> List();

    long? GetAvailableBytes();
}

/// <summary>One file per session under the data directory's temp folder, on local disk whatever the storage provider.</summary>
public sealed class DiskUploadStaging : IUploadStaging
{
    private const int BufferSize = 81920;
    private readonly string _root;

    public DiskUploadStaging(string root)
    {
        _root = Directory.CreateDirectory(root).FullName;
    }

    public async Task CreateAsync(Guid id, CancellationToken ct)
    {
        await using var _ = new FileStream(PathFor(id), FileMode.CreateNew, FileAccess.Write, FileShare.None, 1, FileOptions.Asynchronous);
    }

    public async Task<long> WriteAsync(Guid id, long offset, Stream content, long maxBytes, CancellationToken ct)
    {
        FileStream fs;
        try
        {
            fs = new FileStream(PathFor(id), FileMode.Open, FileAccess.ReadWrite, FileShare.None, BufferSize, FileOptions.Asynchronous);
        }
        catch (Exception e) when (e is FileNotFoundException or DirectoryNotFoundException)
        {
            throw new StagedUploadMissingException(id);
        }
        await using (fs)
        {
            if (fs.Length < offset)
            {
                throw new StagedUploadMissingException(id);
            }
            fs.SetLength(offset);
            fs.Seek(offset, SeekOrigin.Begin);
            long written = 0;
            try
            {
                var buffer = new byte[BufferSize];
                int n;
                while ((n = await content.ReadAsync(buffer, ct)) > 0)
                {
                    written += n;
                    if (written > maxBytes)
                    {
                        throw new UploadTooLargeException(maxBytes);
                    }
                    await fs.WriteAsync(buffer.AsMemory(0, n), ct);
                }
                await fs.FlushAsync(CancellationToken.None);
                fs.Flush(flushToDisk: true);
                return written;
            }
            catch
            {
                fs.SetLength(offset);
                throw;
            }
        }
    }

    public Stream OpenRead(Guid id, long length)
    {
        FileStream fs;
        try
        {
            fs = new FileStream(PathFor(id), FileMode.Open, FileAccess.Read, FileShare.Read, BufferSize, FileOptions.Asynchronous | FileOptions.SequentialScan);
        }
        catch (Exception e) when (e is FileNotFoundException or DirectoryNotFoundException)
        {
            throw new StagedUploadMissingException(id);
        }
        if (fs.Length < length)
        {
            fs.Dispose();
            throw new StagedUploadMissingException(id);
        }
        return new BoundedReadStream(fs, length);
    }

    public void Delete(Guid id)
    {
        try
        {
            File.Delete(PathFor(id));
        }
        catch (DirectoryNotFoundException)
        {
        }
    }

    public IEnumerable<StagedUpload> List()
    {
        foreach (var file in new DirectoryInfo(_root).EnumerateFiles())
        {
            if (Guid.TryParseExact(file.Name, "N", out var id))
            {
                yield return new StagedUpload(id, file.LastWriteTimeUtc);
            }
        }
    }

    public long? GetAvailableBytes() => new DriveInfo(_root).AvailableFreeSpace;

    private string PathFor(Guid id) => Path.Combine(_root, id.ToString("N"));
}
