namespace Avenvail.Workers.Shared;

public sealed class ScratchBudget(long capacity)
{
    private long _used;

    public long Used => Interlocked.Read(ref _used);

    /// <summary>Reserves room before anything is written, so a job that can't fit is refused before it's received.</summary>
    /// <param name="tooLarge">Why a reservation larger than the whole budget can never fit.</param>
    public ScratchReservation Reserve(long bytes, string tooLarge)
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
        return new ScratchReservation(this, bytes);
    }

    internal void Return(long bytes) => Interlocked.Add(ref _used, -bytes);
}

/// <summary>Room held in a <see cref="ScratchBudget"/> until disposed.</summary>
public sealed class ScratchReservation : IDisposable
{
    private readonly ScratchBudget _budget;
    private readonly Lock _gate = new();
    private long _bytes;

    internal ScratchReservation(ScratchBudget budget, long bytes)
    {
        _budget = budget;
        _bytes = bytes;
    }

    public long Bytes
    {
        get
        {
            lock (_gate)
            {
                return _bytes;
            }
        }
    }

    /// <summary>Gives back what a job no longer needs, such as the room kept for an output that came out smaller. It never grows.</summary>
    public void ShrinkTo(long bytes)
    {
        lock (_gate)
        {
            if (bytes >= 0 && bytes < _bytes)
            {
                _budget.Return(_bytes - bytes);
                _bytes = bytes;
            }
        }
    }

    public void Dispose() => ShrinkTo(0);
}
