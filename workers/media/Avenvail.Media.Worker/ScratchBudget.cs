namespace Avenvail.Media.Worker;

/// <summary>Bounds the disk space received files and their outputs take at once, across all requests.</summary>
public sealed class ScratchBudget(WorkerSettings settings)
{
    private long _used;

    public long Used => Interlocked.Read(ref _used);

    /// <summary>Reserves room before anything is written, so a request that can't fit is refused before it's received.</summary>
    public IDisposable Reserve(long bytes)
    {
        if (bytes > settings.ScratchBytes)
        {
            throw new MediaException(413, "input_too_large", "The file is larger than this worker's scratch space.");
        }
        if (Interlocked.Add(ref _used, bytes) > settings.ScratchBytes)
        {
            Interlocked.Add(ref _used, -bytes);
            throw new MediaException(507, "scratch_full", "The worker's scratch space is full. Try again shortly.", retryable: true);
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
