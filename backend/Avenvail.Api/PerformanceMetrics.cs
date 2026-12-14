using System.Diagnostics;
using System.Diagnostics.Metrics;

namespace Avenvail.Api;

/// <summary>Aggregate timings only. No request, file or user identifiers.</summary>
internal static class PerformanceMetrics
{
    private static readonly Meter Meter = new("Avenvail.Performance");
    internal static readonly Histogram<double> Storage = Meter.CreateHistogram<double>("avenvail.storage.put", "ms");
    internal static readonly Histogram<double> Flush = Meter.CreateHistogram<double>("avenvail.storage.flush", "ms");
    internal static readonly Histogram<double> Begin = Meter.CreateHistogram<double>("avenvail.upload.transaction.begin", "ms");
    internal static readonly Histogram<double> Transaction = Meter.CreateHistogram<double>("avenvail.upload.transaction.duration", "ms");
    internal static readonly Histogram<double> Job = Meter.CreateHistogram<double>("avenvail.job.execute", "ms");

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
