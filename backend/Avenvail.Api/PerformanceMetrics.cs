using System.Diagnostics;
using System.Diagnostics.Metrics;

namespace Avenvail.Api;

/// <summary>Aggregate timings only. No request, file or user identifiers.</summary>
internal static class PerformanceMetrics
{
    internal const string MeterName = "Avenvail.Performance";

    private static readonly Meter Meter = new(MeterName);
    private static readonly AsyncLocal<Operation?> Current = new();

    internal static readonly Histogram<double> Storage = Meter.CreateHistogram<double>("avenvail.storage.put", "ms");
    internal static readonly Histogram<double> Flush = Meter.CreateHistogram<double>("avenvail.storage.flush", "ms");
    internal static readonly Histogram<double> Reserve = Meter.CreateHistogram<double>("avenvail.upload.reserve", "ms");
    internal static readonly Histogram<double> Begin = Meter.CreateHistogram<double>("avenvail.upload.transaction.begin", "ms");
    internal static readonly Histogram<double> Transaction = Meter.CreateHistogram<double>("avenvail.upload.transaction.duration", "ms");
    internal static readonly Histogram<double> Upload = Meter.CreateHistogram<double>("avenvail.upload.duration", "ms");
    internal static readonly Histogram<double> UploadLockWait = Meter.CreateHistogram<double>("avenvail.upload.lock_wait", "ms");
    internal static readonly Histogram<double> Claim = Meter.CreateHistogram<double>("avenvail.job.claim", "ms");
    internal static readonly Histogram<double> Job = Meter.CreateHistogram<double>("avenvail.job.execute", "ms");
    internal static readonly Histogram<double> TransactionBegin = Meter.CreateHistogram<double>("avenvail.db.transaction.begin", "ms");
    internal static readonly Histogram<double> TransactionCommit = Meter.CreateHistogram<double>("avenvail.db.transaction.commit", "ms");
    internal static readonly Histogram<double> TransactionHeld = Meter.CreateHistogram<double>("avenvail.db.transaction.held", "ms");
    internal static readonly Histogram<double> AutocommitWrite = Meter.CreateHistogram<double>("avenvail.db.write.autocommit", "ms");
    internal static readonly Counter<long> Transactions = Meter.CreateCounter<long>("avenvail.db.transactions");
    internal static readonly Counter<long> Commands = Meter.CreateCounter<long>("avenvail.db.commands");

    /// <summary>What the current async flow is doing, for tagging database work. Unset means "other".</summary>
    internal static string OperationName => Current.Value?.Name ?? "other";

    /// <summary>Tags database work in this async flow with <paramref name="name"/> until disposed.</summary>
    internal static Scope Start(string name) => new(name);

    /// <summary>Adds time spent waiting for, or holding, the write lock outside the operation's own transactions.</summary>
    internal static void AddLockWait(TimeSpan wait)
    {
        if (Current.Value is { } operation)
        {
            Interlocked.Add(ref operation.LockWaitTicks, wait.Ticks);
        }
    }

    /// <summary>Time spent so far in the current operation waiting to start transactions or on writes outside one.</summary>
    internal static TimeSpan LockWait => Current.Value is { } operation ? TimeSpan.FromTicks(Interlocked.Read(ref operation.LockWaitTicks)) : TimeSpan.Zero;

    /// <summary>Groups an upload's lock wait so slow uploads can be lined up with the waits they hit.</summary>
    internal static string WaitBucket(TimeSpan wait) => wait.TotalMilliseconds switch
    {
        < 1 => "lt1",
        < 10 => "lt10",
        < 150 => "lt150",
        < 500 => "lt500",
        _ => "ge500",
    };

    internal static KeyValuePair<string, object?> OperationTag => new("operation", OperationName);

    internal sealed class Operation(string name)
    {
        public string Name { get; } = name;
        public long LockWaitTicks;
    }

    internal readonly struct Scope : IDisposable
    {
        private readonly Operation? _previous;

        public Scope(string name)
        {
            _previous = Current.Value;
            Current.Value = new Operation(name);
        }

        public void Dispose() => Current.Value = _previous;
    }

    internal readonly struct Timing(Histogram<double> metric) : IDisposable
    {
        private readonly long _start = metric.Enabled ? Stopwatch.GetTimestamp() : 0;

        public void Dispose()
        {
            if (_start != 0)
            {
                metric.Record(Stopwatch.GetElapsedTime(_start).TotalMilliseconds);
            }
        }
    }
}
