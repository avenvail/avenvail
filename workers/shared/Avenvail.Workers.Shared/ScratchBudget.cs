namespace Avenvail.Workers.Shared;

public sealed class ScratchBudget(long capacity)
{
    private long _used;

    public long Used => Interlocked.Read(ref _used);

    /// <summary>Reserves room before anything is written, so a job that can't fit is refused before it's received.</summary>
    /// <param name="tooLarge">Why a reservation larger than the whole budget can never fit.</param>
    public IDisposable Reserve(long bytes, string tooLarge)
    {
        if (bytes > capacity)
        {
            throw new WorkerException(413, "input_too_large", tooLarge);
        }
        if (Interlocked.Add(ref _used, bytes) > capacity)
        {
            Interlocked.Add(ref _used, -bytes);
            throw new WorkerException(507, "scratch_full", "The worker's scratch space is full. Try again shortly.", retryable: true);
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
