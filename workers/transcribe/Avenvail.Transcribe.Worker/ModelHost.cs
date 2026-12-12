namespace Avenvail.Transcribe.Worker;

/// <summary>
/// Keeps one model loaded. Jobs lease it; a job for another model waits until no job holds the loaded one, and while it
/// waits, new jobs for the loaded model wait behind it, so a steady stream of one model can't starve another. A model
/// that is leased is never unloaded. Once nobody holds it, it is unloaded after the idle timeout.
/// </summary>
public sealed class ModelHost(ISpeechEngine engine, WorkerSettings settings, ILogger<ModelHost> logger) : IDisposable
{
    private readonly SemaphoreSlim _gate = new(1, 1);
    private TaskCompletionSource _released = NewSignal();
    private string? _loadedId;
    private ILoadedModel? _loaded;
    private int _users;
    private int _waitingForSwap;
    private long _generation;
    private Timer? _idle;

    public string? LoadedModel => Volatile.Read(ref _loadedId);

    public bool IsLeased(string id) => Volatile.Read(ref _loadedId) == id && Volatile.Read(ref _users) > 0;

    public async Task<Lease> AcquireAsync(string id, string path, CancellationToken ct)
    {
        var waiting = false;
        try
        {
            while (true)
            {
                Task released;
                await _gate.WaitAsync(ct);
                try
                {
                    var swapWaiting = Volatile.Read(ref _waitingForSwap) > 0;
                    if (_loadedId == id && _loaded is not null && !swapWaiting)
                    {
                        _users++;
                        return new Lease(this, _loaded);
                    }
                    if (_users == 0 && _loadedId != id)
                    {
                        Unload();
                        var started = DateTime.UtcNow;
                        _loaded = await Task.Run(() => engine.Load(path), ct);
                        _loadedId = id;
                        _generation++;
                        _users = 1;
                        logger.LogInformation("Loaded {Model} in {Ms} ms ({Runtime})", id, (int)(DateTime.UtcNow - started).TotalMilliseconds, engine.Runtime ?? "unknown runtime");
                        return new Lease(this, _loaded);
                    }
                    if (!waiting && _loadedId != id)
                    {
                        waiting = true;
                        Interlocked.Increment(ref _waitingForSwap);
                    }
                    released = _released.Task;
                }
                finally
                {
                    _gate.Release();
                }
                await released.WaitAsync(ct);
            }
        }
        finally
        {
            if (waiting)
            {
                Interlocked.Decrement(ref _waitingForSwap);
                await _gate.WaitAsync(CancellationToken.None);
                try
                {
                    Signal();
                }
                finally
                {
                    _gate.Release();
                }
            }
        }
    }

    /// <summary>Unloads the model if it is loaded and nobody holds it. False when a job holds it.</summary>
    public async Task<bool> UnloadIfIdleAsync(string id)
    {
        await _gate.WaitAsync();
        try
        {
            if (_loadedId != id)
            {
                return true;
            }
            if (_users > 0)
            {
                return false;
            }
            Unload();
            return true;
        }
        finally
        {
            _gate.Release();
        }
    }

    private void Release()
    {
        _gate.Wait();
        try
        {
            if (--_users == 0)
            {
                var generation = _generation;
                _idle?.Dispose();
                _idle = settings.ModelIdleTimeout > TimeSpan.Zero
                    ? new Timer(_ => UnloadIdle(generation), null, settings.ModelIdleTimeout, Timeout.InfiniteTimeSpan)
                    : null;
            }
            Signal();
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>Wakes every waiter to look again. Called holding the gate.</summary>
    private void Signal()
    {
        var released = _released;
        _released = NewSignal();
        released.TrySetResult();
    }

    private void UnloadIdle(long generation)
    {
        _gate.Wait();
        try
        {
            if (_users == 0 && _generation == generation && _loaded is not null)
            {
                logger.LogInformation("Unloaded {Model} after {Minutes:0.#} idle minutes", _loadedId, settings.ModelIdleTimeout.TotalMinutes);
                Unload();
            }
        }
        finally
        {
            _gate.Release();
        }
    }

    private void Unload()
    {
        _idle?.Dispose();
        _idle = null;
        _loaded?.Dispose();
        _loaded = null;
        _loadedId = null;
    }

    private static TaskCompletionSource NewSignal() => new(TaskCreationOptions.RunContinuationsAsynchronously);

    public void Dispose()
    {
        Unload();
        _gate.Dispose();
    }

    public sealed class Lease(ModelHost host, ILoadedModel model) : IDisposable
    {
        private int _disposed;

        public ILoadedModel Model { get; } = model;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) == 0)
            {
                host.Release();
            }
        }
    }
}
