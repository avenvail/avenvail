using System.Globalization;

namespace Avenvail.Media.Worker;

/// <param name="Peak">The most frames within any one second, the second's end left out.</param>
/// <param name="First">The earliest frame's time, in the file's timestamps.</param>
/// <param name="Last">The latest frame's time, in the file's timestamps.</param>
/// <param name="Uneven">
/// Some frames come more than half as far apart again as most do, or closer than two thirds as far, such as at a pause, a
/// burst or a slow section.
/// </param>
internal readonly record struct Counted(int Peak, long Frames, double? First, double? Last, bool Uneven);

/// <summary>
/// Counts a moving picture's frames from its packets' timestamps, one ffprobe line at a time in the order they're stored,
/// keeping only the last second of them and how far apart they come.
/// </summary>
/// <param name="start">The file's first timestamp, which <paramref name="limit"/> counts from.</param>
/// <param name="limit">Refuses the file as too long once a frame is this far from its start.</param>
internal sealed class FrameCounter(double start = 0, TimeSpan? limit = null)
{
    /// <summary>More frames than any codec stores out of order, so timestamps leave this queue in order.</summary>
    private const int Reorder = 64;

    /// <summary>Gaps between frames are tallied to the nearest 10 microseconds to find the usual one.</summary>
    private const double GapStep = 1e-5;

    private readonly PriorityQueue<double, double> _pending = new();
    private readonly Queue<double> _second = new();
    private readonly Dictionary<long, long> _gaps = [];
    private readonly double _end = limit is { } most ? start + most.TotalSeconds : double.PositiveInfinity;
    private int _peak;
    private long _frames;
    private double? _first;
    private double? _last;
    private double _shortest = double.PositiveInfinity;
    private double _longest;

    public void Add(string line)
    {
        if (!double.TryParse(line.Trim().TrimEnd(','), NumberStyles.Float, CultureInfo.InvariantCulture, out var time) || !double.IsFinite(time))
        {
            return;
        }
        if (time >= _end)
        {
            throw new WorkerException(422, "too_long", $"The file is longer than this worker's limit of {limit!.Value.TotalHours:0.#} hours.");
        }
        _pending.Enqueue(time, time);
        if (_pending.Count > Reorder)
        {
            Release(_pending.Dequeue());
        }
    }

    public Counted Finish()
    {
        while (_pending.Count > 0)
        {
            Release(_pending.Dequeue());
        }
        return new Counted(_peak, _frames, _first, _last, _frames > 2 && Usual() is { } usual && (_longest > usual * 1.5 || _shortest < usual / 1.5));
    }

    /// <summary>The most packet timestamps within any one second, the second's end left out.</summary>
    public static Counted Count(string packets)
    {
        var counter = new FrameCounter();
        foreach (var line in packets.Split('\n', StringSplitOptions.RemoveEmptyEntries))
        {
            counter.Add(line);
        }
        return counter.Finish();
    }

    private void Release(double time)
    {
        if (_last is { } previous)
        {
            var gap = time - previous;
            _shortest = Math.Min(_shortest, gap);
            _longest = Math.Max(_longest, gap);
            var step = (long)Math.Round(gap / GapStep);
            _gaps[step] = _gaps.GetValueOrDefault(step) + 1;
        }
        _first ??= time;
        _last = time;
        _frames++;
        _second.Enqueue(time);
        while (time - _second.Peek() >= 1 - 1e-6)
        {
            _second.Dequeue();
        }
        _peak = Math.Max(_peak, _second.Count);
    }

    /// <summary>The median gap between frames.</summary>
    private double? Usual()
    {
        var half = (_frames - 1) / 2;
        foreach (var (step, count) in _gaps.OrderBy(g => g.Key))
        {
            half -= count;
            if (half < 0)
            {
                return Math.Max(step * GapStep, GapStep);
            }
        }
        return null;
    }
}
