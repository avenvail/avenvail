using System.Collections.Concurrent;
using System.Diagnostics;
using System.Diagnostics.Metrics;
using System.Text.Json;

// Loaded only into disposable benchmark containers through DOTNET_STARTUP_HOOKS.
internal static class StartupHook
{
    private static readonly MeterListener Listener = new();
    private static readonly ConcurrentDictionary<string, Totals> Durations = new();
    private static long _commands;
    private static Timer? _timer;

    public static void Initialize()
    {
        if (Environment.ProcessId != 1)
        {
            return;
        }
        DiagnosticListener.AllListeners.Subscribe(new SqlCounter());
        Listener.InstrumentPublished = (instrument, listener) =>
        {
            if (instrument.Meter.Name == "Avenvail.Performance")
            {
                listener.EnableMeasurementEvents(instrument);
            }
        };
        Listener.SetMeasurementEventCallback<double>((instrument, value, _, _) =>
            Durations.GetOrAdd(instrument.Name, static _ => new Totals()).Record(value));
        Listener.Start();
        _timer = new Timer(Sample, null, 1000, 1000);
    }

    private static void Sample(object? state)
    {
        var line = JsonSerializer.Serialize(new
        {
            utc = DateTime.UtcNow,
            managedBytes = GC.GetTotalMemory(false),
            allocatedBytes = GC.GetTotalAllocatedBytes(),
            collections = new[] { GC.CollectionCount(0), GC.CollectionCount(1), GC.CollectionCount(2) },
            commands = Interlocked.Read(ref _commands),
            timings = Durations.ToDictionary(x => x.Key, x => x.Value.Snapshot()),
        });
        File.AppendAllText("/tmp/bench.ndjson", line + "\n");
    }

    private sealed class Totals
    {
        private long _count;
        private double _milliseconds;

        internal void Record(double ms)
        {
            lock (this)
            {
                _count++;
                _milliseconds += ms;
            }
        }

        internal object Snapshot()
        {
            lock (this)
            {
                return new { count = _count, ms = _milliseconds };
            }
        }
    }

    private sealed class SqlCounter : IObserver<DiagnosticListener>, IObserver<KeyValuePair<string, object?>>
    {
        public void OnNext(DiagnosticListener listener)
        {
            if (listener.Name == "Microsoft.EntityFrameworkCore")
            {
                listener.Subscribe(this, static name => name == "Microsoft.EntityFrameworkCore.Database.Command.CommandExecuting");
            }
        }

        public void OnNext(KeyValuePair<string, object?> value) => Interlocked.Increment(ref _commands);
        public void OnCompleted() { }
        public void OnError(Exception error) { }
    }
}
