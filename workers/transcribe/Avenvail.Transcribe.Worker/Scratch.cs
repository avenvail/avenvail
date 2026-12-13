using System.Text.RegularExpressions;

namespace Avenvail.Transcribe.Worker;

/// <summary>Bounds the disk space recordings and their decoded audio take at once, across all jobs.</summary>
public sealed class ScratchBudget(WorkerSettings settings)
{
    private long _used;

    public long Used => Interlocked.Read(ref _used);

    /// <summary>Reserves room before anything is written, so a recording that can't fit is refused before it's received.</summary>
    /// <param name="tooLarge">Why a reservation larger than the whole budget can never fit.</param>
    public IDisposable Reserve(long bytes, string tooLarge)
    {
        if (bytes > settings.ScratchBytes)
        {
            throw new TranscribeException(413, "input_too_large", tooLarge);
        }
        if (Interlocked.Add(ref _used, bytes) > settings.ScratchBytes)
        {
            Interlocked.Add(ref _used, -bytes);
            throw new TranscribeException(507, "scratch_full", "The worker's scratch space is full. Try again shortly.", retryable: true);
        }
        return new Reservation(this, bytes);
    }

    private sealed class Reservation(ScratchBudget budget, long bytes) : IDisposable
    {
        private int _released;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _released, 1) == 0)
            {
                Interlocked.Add(ref budget._used, -bytes);
            }
        }
    }
}

/// <summary>
/// The worker's own subdirectory of the scratch volume, held with a lock file so two workers never share one. Only
/// files named like the ones jobs write are ever deleted, so a mount that holds other files is left alone.
/// </summary>
public sealed partial class ScratchSpace : IDisposable
{
    public const string Folder = "avenvail-transcribe";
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
            held = new FileStream(System.IO.Path.Combine(path, ".lock"), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None, 1, FileOptions.None);
        }
        catch (IOException e)
        {
            throw new InvalidOperationException($"Another transcription worker is using {path}. Give each worker its own TRANSCRIBE_SCRATCH_DIRECTORY.", e);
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

    public IEnumerable<string> WorkFiles() => Directory.EnumerateFiles(Path).Where(f => WorkFile().IsMatch(System.IO.Path.GetFileName(f)));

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

    [GeneratedRegex("^[0-9a-f]{32}\\.(in|pcm)$")]
    internal static partial Regex WorkFile();
}
