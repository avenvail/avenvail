namespace Avenvail.Ocr.Worker;

/// <param name="Reading">Images Tesseract reads at once.</param>
/// <param name="Images">Images held in memory at once, so requests can't allocate buffers beyond the limit before they're admitted.</param>
public sealed record Slots(SemaphoreSlim Reading, SemaphoreSlim Images);

internal sealed class Release(SemaphoreSlim semaphore) : IDisposable
{
    public void Dispose() => semaphore.Release();
}
