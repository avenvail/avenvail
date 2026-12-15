namespace Avenvail.Ocr.Worker;

/// <summary>Bounds the disk space prepared images take at once.</summary>
public sealed class TempBudget(WorkerSettings settings)
{
    private long _used;

    public IDisposable Reserve(long bytes)
    {
        if (Interlocked.Add(ref _used, bytes) > settings.MaxTempBytes)
        {
            Interlocked.Add(ref _used, -bytes);
            throw new WorkerException(503, "busy", "The worker is out of room for temporary files. Try again shortly.", retryable: true);
        }
        return new Reservation(this, bytes);
    }

    private sealed class Reservation(TempBudget budget, long bytes) : IDisposable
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
