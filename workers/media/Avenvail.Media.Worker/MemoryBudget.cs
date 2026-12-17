namespace Avenvail.Media.Worker;

/// <summary>
/// The memory encodes share: each one reserves what it's estimated to need before ffmpeg starts and gives it back when it
/// stops, however it ends. One that doesn't fit while others run waits for them, in the order they asked.
/// </summary>
public sealed class MemoryBudget(long capacity)
{
    private readonly Lock _gate = new();
    private readonly LinkedList<Waiter> _waiting = [];
    private long _used;

    public long Capacity { get; } = capacity;

    /// <summary>Memory reserved by encodes running now.</summary>
    public long Used
    {
        get
        {
            lock (_gate)
            {
                return _used;
            }
        }
    }

    /// <summary>Reserves <paramref name="bytes"/> if they fit now and nobody is waiting, or returns null.</summary>
    public IDisposable? TryReserve(long bytes)
    {
        lock (_gate)
        {
            if (_waiting.Count > 0 || _used + bytes > Capacity)
            {
                return null;
            }
            _used += bytes;
            return new Reservation(this, bytes);
        }
    }

    /// <summary>
    /// Reserves <paramref name="bytes"/>, waiting until they fit. The caller checks first that they fit the whole budget,
    /// since otherwise they never will.
    /// </summary>
    public async Task<IDisposable> ReserveAsync(long bytes, CancellationToken ct)
    {
        if (bytes > Capacity)
        {
            throw new ArgumentOutOfRangeException(nameof(bytes), "More than the whole budget.");
        }
        Waiter waiter;
        lock (_gate)
        {
            if (_waiting.Count == 0 && _used + bytes <= Capacity)
            {
                _used += bytes;
                return new Reservation(this, bytes);
            }
            waiter = new Waiter(bytes);
            waiter.Node = _waiting.AddLast(waiter);
        }
        await using (ct.Register(() => Abandon(waiter)))
        {
            await waiter.Granted.Task;
        }
        return new Reservation(this, bytes);
    }

    private void Abandon(Waiter waiter)
    {
        lock (_gate)
        {
            if (waiter.Node?.List is null)
            {
                return;
            }
            _waiting.Remove(waiter.Node);
            waiter.Granted.TrySetCanceled();
            GrantWaiting();
        }
    }

    private void Release(long bytes)
    {
        lock (_gate)
        {
            _used -= bytes;
            GrantWaiting();
        }
    }

    /// <summary>Called holding the lock. Starts waiting encodes in order, as long as the first one fits.</summary>
    private void GrantWaiting()
    {
        while (_waiting.First is { } first && _used + first.Value.Bytes <= Capacity)
        {
            _waiting.RemoveFirst();
            _used += first.Value.Bytes;
            first.Value.Granted.TrySetResult();
        }
    }

    private sealed class Waiter(long bytes)
    {
        public long Bytes { get; } = bytes;
        public LinkedListNode<Waiter>? Node { get; set; }
        public TaskCompletionSource Granted { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    }

    private sealed class Reservation(MemoryBudget budget, long bytes) : IDisposable
    {
        private int _released;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _released, 1) == 0)
            {
                budget.Release(bytes);
            }
        }
    }
}

/// <summary>The memory the worker's container may use, read from its control group.</summary>
public static class ContainerMemory
{
    private const string Root = "/sys/fs/cgroup";

    /// <summary>
    /// The lowest memory limit on the worker's control group and those above it (cgroup v2 <c>memory.max</c>, or v1
    /// <c>memory.limit_in_bytes</c>), or the machine's memory when there's none, or when it's lower. .NET's own figure is
    /// the part of that its garbage collector may use, about three quarters, so it's no measure of what ffmpeg can use.
    /// </summary>
    public static long Limit(Func<string, string?> read, long machine)
    {
        var limits = new List<long>();
        var groups = read("/proc/self/cgroup") ?? "";
        foreach (var line in groups.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            var parts = line.Split(':', 3);
            if (parts.Length != 3)
            {
                continue;
            }
            if (parts[0] == "0" && parts[1] == "")
            {
                limits.AddRange(Along(read, Root, parts[2], "memory.max"));
            }
            else if (parts[1].Split(',').Contains("memory"))
            {
                limits.AddRange(Along(read, Root + "/memory", parts[2], "memory.limit_in_bytes"));
            }
        }
        if (limits.Count == 0)
        {
            limits.AddRange(Value(read(Root + "/memory.max")) is { } v2 ? [v2] : []);
            limits.AddRange(Value(read(Root + "/memory/memory.limit_in_bytes")) is { } v1 ? [v1] : []);
        }
        return limits.Count == 0 ? machine : Math.Min(machine, limits.Min());
    }

    /// <summary>The limits set on a control group and each one above it, up to the mount's root.</summary>
    private static IEnumerable<long> Along(Func<string, string?> read, string mount, string group, string file)
    {
        var path = group.TrimEnd('/');
        while (true)
        {
            if (Value(read($"{mount}{path}/{file}")) is { } limit)
            {
                yield return limit;
            }
            if (path.Length == 0)
            {
                yield break;
            }
            path = path[..path.LastIndexOf('/')];
        }
    }

    /// <summary>A limit in bytes, or null for none: <c>max</c> in v2, and v1's "no limit", which is near <see cref="long.MaxValue"/>.</summary>
    private static long? Value(string? text) =>
        long.TryParse(text?.Trim(), out var bytes) && bytes is > 0 and < long.MaxValue / 2 ? bytes : null;

    /// <summary>The machine's memory from <c>/proc/meminfo</c>, or null where there's none.</summary>
    public static long? Machine(Func<string, string?> read)
    {
        foreach (var line in (read("/proc/meminfo") ?? "").Split('\n'))
        {
            if (line.StartsWith("MemTotal:", StringComparison.Ordinal)
                && long.TryParse(line["MemTotal:".Length..].Replace("kB", "").Trim(), out var kilobytes))
            {
                return kilobytes * 1024;
            }
        }
        return null;
    }

    /// <summary>The worker's memory: the container's limit on Linux, or what .NET reports elsewhere.</summary>
    public static long Read()
    {
        static string? File(string path)
        {
            try
            {
                return System.IO.File.Exists(path) ? System.IO.File.ReadAllText(path) : null;
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                return null;
            }
        }
        return Machine(File) is { } machine ? Limit(File, machine) : GC.GetGCMemoryInfo().TotalAvailableMemoryBytes;
    }
}
