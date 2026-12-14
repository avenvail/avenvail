namespace Avenvail.Transcribe.Worker;

/// <summary>
/// Keeps one model loaded. Jobs lease it. Jobs that can't have their model yet wait in line, oldest first: once nobody
/// holds the loaded model, the oldest waiter's model is loaded, and every waiter for that model shares it. While a job
/// waits for another model, new jobs for the loaded one wait behind it, so a steady stream of one model can't starve
/// another. A model that is leased is never unloaded. Once nobody holds it, it is unloaded after the idle timeout.
/// </summary>
public sealed class ModelHost(ISpeechEngine engine, WorkerSettings settings, TimeProvider time, ILogger<ModelHost> logger) : IDisposable
{
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly LinkedList<string> _waiting = new();
    private TaskCompletionSource _released = NewSignal();
    private string? _loadedId;
    private ILoadedModel? _loaded;
    private int _users;
    private long _generation;
    private ITimer? _idle;
    private bool _disposed;

    public string? LoadedModel => Volatile.Read(ref _loadedId);

    public bool IsLeased(string id) => Volatile.Read(ref _loadedId) == id && Volatile.Read(ref _users) > 0;

    public async Task<Lease> AcquireAsync(string id, string path, CancellationToken ct)
    {
        LinkedListNode<string>? place = null;
        try
        {
            while (true)
            {
                Task released;
                await _gate.WaitAsync(ct);
                try
                {
                    ObjectDisposedException.ThrowIf(_disposed, this);
                    if (TryTake(id, ref place) is { } lease)
                    {
                        return lease;
                    }
                    if (_users == 0 && (_waiting.First?.Value ?? id) == id)
                    {
                        Unload();
                        var started = DateTime.UtcNow;
                        _loaded = await Task.Run(() => engine.Load(path), ct);
                        _loadedId = id;
                        _generation++;
                        _users = 1;
                        logger.LogInformation("Loaded {Model} in {Ms} ms ({Runtime})", id, (int)(DateTime.UtcNow - started).TotalMilliseconds, engine.Runtime ?? "unknown runtime");
                        Leave(ref place);
                        Signal();
                        return new Lease(this, _loaded);
                    }
                    place ??= _waiting.AddLast(id);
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
            if (place is not null)
            {
                await _gate.WaitAsync(CancellationToken.None);
                try
                {
                    Leave(ref place);
                    Signal();
                }
                finally
                {
                    _gate.Release();
                }
            }
        }
    }

    /// <summary>
    /// Shares the loaded model when it is the one asked for and no job waits for another model, or when nobody holds it
    /// and this job is first in line. Called holding the gate.
    /// </summary>
    private Lease? TryTake(string id, ref LinkedListNode<string>? place)
    {
        if (_loadedId != id || _loaded is null)
        {
            return null;
        }
        var swapWaiting = false;
        for (var ahead = _waiting.First; ahead is not null && ahead != place; ahead = ahead.Next)
        {
            swapWaiting |= ahead.Value != id;
        }
        var first = _waiting.First is null || _waiting.First == place || _waiting.First.Value == id;
        if (swapWaiting && !(_users == 0 && first))
        {
            return null;
        }
        _users++;
        _generation++;
        _idle?.Dispose();
        _idle = null;
        Leave(ref place);
        return new Lease(this, _loaded);
    }

    private void Leave(ref LinkedListNode<string>? place)
    {
        if (place is { List: not null })
        {
            _waiting.Remove(place);
        }
        place = null;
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
            if (--_users == 0 && _disposed)
            {
                Unload();
            }
            else if (_users == 0)
            {
                var generation = ++_generation;
                _idle?.Dispose();
                _idle = settings.ModelIdleTimeout > TimeSpan.Zero
                    ? time.CreateTimer(_ => UnloadIdle(generation), null, settings.ModelIdleTimeout, Timeout.InfiniteTimeSpan)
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
            if (!_disposed && _users == 0 && _generation == generation && _loaded is not null)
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

    /// <summary>Unloads the model now if nobody holds it, otherwise once the last lease is released.</summary>
    public void Dispose()
    {
        _gate.Wait();
        try
        {
            _disposed = true;
            if (_users == 0)
            {
                Unload();
            }
            Signal();
        }
        finally
        {
            _gate.Release();
        }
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
