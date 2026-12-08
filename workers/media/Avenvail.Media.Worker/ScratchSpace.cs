using System.Text.RegularExpressions;

namespace Avenvail.Media.Worker;

/// <summary>
/// The worker's own subdirectory of <c>MEDIA_SCRATCH_DIRECTORY</c>, held with a lock file so two workers never share one.
/// Only files named like the ones <see cref="Work"/> writes are ever deleted, so a mount that holds other files is left alone.
/// </summary>
internal sealed partial class ScratchSpace : IDisposable
{
    public const string Folder = "avenvail-media";
    private const string LockName = ".lock";
    private readonly FileStream _lock;

    private ScratchSpace(string path, FileStream held)
    {
        Path = path;
        _lock = held;
    }

    public string Path { get; }

    public static ScratchSpace Open(string scratchDirectory)
    {
        var path = System.IO.Path.Combine(scratchDirectory, Folder);
        Directory.CreateDirectory(path);
        FileStream held;
        try
        {
            held = new FileStream(System.IO.Path.Combine(path, LockName), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None, 1, FileOptions.None);
        }
        catch (IOException e)
        {
            throw new InvalidOperationException($"Another media worker is using {path}. Give each worker its own MEDIA_SCRATCH_DIRECTORY.", e);
        }
        foreach (var file in Directory.EnumerateFiles(path))
        {
            if (WorkFile().IsMatch(System.IO.Path.GetFileName(file)))
            {
                File.Delete(file);
            }
        }
        return new ScratchSpace(path, held);
    }

    public string FileFor(string id, string extension) => System.IO.Path.Combine(Path, id + extension);

    public void Dispose() => _lock.Dispose();

    [GeneratedRegex("^[0-9a-f]{32}\\.(in|out)$")]
    internal static partial Regex WorkFile();
}
