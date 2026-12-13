namespace Avenvail.Transcribe.Worker;

/// <summary>
/// An exclusive lock on the models volume. The worker holds it while it runs, and the models command takes it when it
/// works on the volume directly, so two containers never change the same models at once.
/// </summary>
public sealed class ModelsLock : IDisposable
{
    public const string FileName = ".lock";
    private readonly FileStream _held;

    private ModelsLock(FileStream held) => _held = held;

    /// <summary>Takes the lock, or returns null when another process holds it.</summary>
    public static ModelsLock? TryAcquire(string modelsDirectory)
    {
        Directory.CreateDirectory(modelsDirectory);
        try
        {
            return new ModelsLock(new FileStream(Path.Combine(modelsDirectory, FileName), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None, 1, FileOptions.None));
        }
        catch (IOException)
        {
            return null;
        }
    }

    /// <summary>Waits for the lock, saying every half minute what it's waiting for.</summary>
    public static async Task<ModelsLock> AcquireAsync(string modelsDirectory, ILogger logger, CancellationToken ct)
    {
        for (var attempt = 0; ; attempt++)
        {
            if (TryAcquire(modelsDirectory) is { } held)
            {
                return held;
            }
            if (attempt % 15 == 0)
            {
                logger.LogWarning("Waiting for {Directory}: the models command or another worker is using it. Give each worker its own models volume.", modelsDirectory);
            }
            await Task.Delay(TimeSpan.FromSeconds(2), ct);
        }
    }

    public void Dispose() => _held.Dispose();
}
