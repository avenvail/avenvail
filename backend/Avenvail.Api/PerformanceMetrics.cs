using System.Diagnostics;
using System.Diagnostics.Metrics;

namespace Avenvail.Api;

/// <summary>Aggregate timings only. No request, file or user identifiers. With no listener, nothing is tracked.</summary>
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
    internal static readonly Histogram<double> UploadService = Meter.CreateHistogram<double>("avenvail.upload.service", "ms");
    internal static readonly Histogram<double> UploadBeginWait = Meter.CreateHistogram<double>("avenvail.upload.begin_wait", "ms");
    internal static readonly Histogram<double> UploadAutocommitWrite = Meter.CreateHistogram<double>("avenvail.upload.autocommit_write", "ms");
    internal static readonly Histogram<double> UploadWritePath = Meter.CreateHistogram<double>("avenvail.upload.write_path", "ms");
    internal static readonly Histogram<double> Claim = Meter.CreateHistogram<double>("avenvail.job.claim", "ms");
    internal static readonly Histogram<double> Pickup = Meter.CreateHistogram<double>("avenvail.job.pickup", "ms");
    internal static readonly Histogram<double> Job = Meter.CreateHistogram<double>("avenvail.job.execute", "ms");
    internal static readonly Histogram<double> TransactionBegin = Meter.CreateHistogram<double>("avenvail.db.transaction.begin", "ms");
    internal static readonly Histogram<double> TransactionCommit = Meter.CreateHistogram<double>("avenvail.db.transaction.commit", "ms");
    internal static readonly Histogram<double> TransactionHeld = Meter.CreateHistogram<double>("avenvail.db.transaction.held", "ms");
    internal static readonly Histogram<double> AutocommitWrite = Meter.CreateHistogram<double>("avenvail.db.write.autocommit", "ms");
    internal static readonly Counter<long> Transactions = Meter.CreateCounter<long>("avenvail.db.transactions");
    internal static readonly Counter<long> Commands = Meter.CreateCounter<long>("avenvail.db.commands");

    /// <summary>Whether anything listens to the database and upload instruments; when not, operations aren't tracked at all.</summary>
    internal static bool Active =>
        Commands.Enabled || Transactions.Enabled || TransactionBegin.Enabled || TransactionCommit.Enabled || TransactionHeld.Enabled
        || AutocommitWrite.Enabled || UploadService.Enabled || UploadBeginWait.Enabled || UploadAutocommitWrite.Enabled || UploadWritePath.Enabled;

    /// <summary>What the current async flow is doing, for tagging database work. Unset means "other".</summary>
    internal static string OperationName => Current.Value?.Name ?? "other";

    internal static KeyValuePair<string, object?> OperationTag => new("operation", OperationName);

    /// <summary>Tags database work in this async flow with <paramref name="name"/> until disposed. Does nothing without a listener.</summary>
    internal static Scope Start(string name) => Active ? new Scope(new Operation(name)) : default;

    /// <summary>The operation tracked in this async flow, or null.</summary>
    internal static Operation? Tracked => Current.Value;

    /// <summary>Groups a wait so slow uploads can be lined up with the database time they spent.</summary>
    internal static string WaitBucket(TimeSpan wait) => wait.TotalMilliseconds switch
    {
        < 1 => "lt1",
        < 10 => "lt10",
        < 150 => "lt150",
        < 500 => "lt500",
        _ => "ge500",
    };

    internal sealed class Operation(string name)
    {
        private long _beginWaitTicks;
        private long _autocommitTicks;

        public string Name { get; } = name;

        /// <summary>Time spent starting write transactions, including waiting for SQLite's write lock.</summary>
        public TimeSpan BeginWait => TimeSpan.FromTicks(Interlocked.Read(ref _beginWaitTicks));

        /// <summary>Whole duration of writes outside a transaction: waiting for the lock plus the write itself.</summary>
        public TimeSpan AutocommitWrite => TimeSpan.FromTicks(Interlocked.Read(ref _autocommitTicks));

        public void AddBeginWait(TimeSpan wait) => Interlocked.Add(ref _beginWaitTicks, wait.Ticks);

        public void AddAutocommitWrite(TimeSpan duration) => Interlocked.Add(ref _autocommitTicks, duration.Ticks);
    }

    internal readonly struct Scope : IDisposable
    {
        private readonly Operation? _previous;
        private readonly bool _set;

        public Scope(Operation operation)
        {
            _previous = Current.Value;
            Current.Value = operation;
            _set = true;
        }

        public void Dispose()
        {
            if (_set)
            {
                Current.Value = _previous;
            }
        }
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
