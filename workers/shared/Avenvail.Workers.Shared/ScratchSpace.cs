namespace Avenvail.Workers.Shared;

/// <summary>
/// The worker's own subdirectory of the scratch volume, held with a lock file so two workers never share one. Only
/// files named like the ones jobs write are ever deleted, so a mount that holds other files is left alone.
/// </summary>
public sealed class ScratchSpace : IDisposable
{
    private readonly FileStream _lock;

    private ScratchSpace(string path, FileStream held)
    {
        Path = path;
        _lock = held;
    }

    public string Path { get; }

    public static ScratchSpace Open(string path, Func<string, bool> isWorkFile, string lockError)
    {
        Directory.CreateDirectory(path);
        FileStream held;
        try
        {
            held = new FileStream(System.IO.Path.Combine(path, ".lock"), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None, 1, FileOptions.None);
        }
        catch (IOException e)
        {
            throw new InvalidOperationException(lockError, e);
        }
        try
        {
            foreach (var file in Directory.EnumerateFiles(path))
            {
                if (isWorkFile(System.IO.Path.GetFileName(file)))
                {
                    File.Delete(file);
                }
            }
            return new ScratchSpace(path, held);
        }
        catch
        {
            held.Dispose();
            throw;
        }
    }

    public string FileFor(string id, string extension) => System.IO.Path.Combine(Path, id + extension);

    public static void Delete(string path)
    {
        try
        {
            File.Delete(path);
        }
        catch (IOException)
        {
        }
    }

    public void Dispose() => _lock.Dispose();
}
