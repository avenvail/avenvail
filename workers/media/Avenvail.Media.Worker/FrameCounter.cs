using System.Globalization;

namespace Avenvail.Media.Worker;

/// <param name="Peak">The most frames within any one second, the second's end left out.</param>
/// <param name="First">The earliest frame's time, in the file's timestamps.</param>
/// <param name="Last">The latest frame's time, in the file's timestamps.</param>
/// <param name="End">When the latest frame stops being shown, if its packet says how long it is.</param>
/// <param name="Uneven">
/// The frames stray from an even cadence by more than their timestamps' rounding, or the last one is shown for longer or
/// shorter than the others, such as at a change of frame rate, a pause, a burst or a long-held last frame.
/// </param>
/// <param name="Average">Frames per second from the first frame to the last, snapped to a whole or NTSC rate within rounding.</param>
/// <param name="Times">Every frame's time, in order.</param>
internal sealed record Counted(int Peak, long Frames, double? First, double? Last, double? End, bool Uneven, double? Average, IReadOnlyList<double> Times);

/// <summary>
/// Counts a moving picture's frames from its packets as ffprobe lists them (timestamp, duration, flags), one line at a time
/// in the order they're stored, keeping their times. Packets flagged to be discarded aren't shown, so they aren't counted.
/// </summary>
/// <param name="start">The file's first timestamp, which <paramref name="limit"/> counts from.</param>
/// <param name="limit">Refuses the file as too long once a frame is this far from its start.</param>
/// <param name="tick">Seconds in one tick of the timestamps, by which evenly spaced frames can still differ when rounded.</param>
internal sealed class FrameCounter(double start = 0, TimeSpan? limit = null, double? tick = null)
{
    /// <summary>More frames than any codec stores out of order, so timestamps leave this queue in order.</summary>
    private const int Reorder = 64;

    /// <summary>
    /// How far frames may stray from an even cadence and still be even: a tick of rounding at each end of the line they're
    /// measured against and at the frame itself, and the microsecond ffprobe rounds each time to.
    /// </summary>
    private readonly double _rounding = 2 * (tick ?? 1e-6) + 2e-6;

    private readonly double _tick = tick ?? 1e-6;
    private readonly PriorityQueue<(double Time, double? Duration), double> _pending = new();
    private readonly Queue<double> _second = new();
    private readonly double _end = limit is { } most ? start + most.TotalSeconds : double.PositiveInfinity;
    private int _peak;
    private long _frames;
    private double? _first;
    private double? _last;
    private double? _lastDuration;
    private readonly List<double> _times = [];

    public void Add(string line)
    {
        var fields = line.Trim().Split(',');
        if (!double.TryParse(fields[0], NumberStyles.Float, CultureInfo.InvariantCulture, out var time) || !double.IsFinite(time)
            || fields.Length > 2 && fields[2].Contains('D', StringComparison.Ordinal))
        {
            return;
        }
        if (time >= _end)
        {
            throw new WorkerException(422, "too_long", $"The file is longer than this worker's limit of {limit!.Value.TotalHours:0.#} hours.");
        }
        double? duration = fields.Length > 1 && double.TryParse(fields[1], NumberStyles.Float, CultureInfo.InvariantCulture, out var d) && double.IsFinite(d) && d > 0 ? d : null;
        _pending.Enqueue((time, duration), time);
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
        if (_times.Count < 2)
        {
            return new Counted(_peak, _frames, _first, _last, _last + _lastDuration, false, null, _times);
        }
        var span = _times[^1] - _times[0];
        var gap = span / (_times.Count - 1);
        double low = 0, high = 0;
        for (var i = 0; i < _times.Count; i++)
        {
            var off = _times[i] - _times[0] - i * gap;
            low = Math.Min(low, off);
            high = Math.Max(high, off);
        }
        var uneven = high - low > _rounding || _lastDuration is { } held && Math.Abs(held - gap) > _rounding;
        return new Counted(_peak, _frames, _first, _last, _last + _lastDuration, uneven, span > 0 ? Snap((_times.Count - 1) / span, span) : null, _times);
    }

    /// <summary>
    /// The average, or the whole or NTSC rate it may be once its first and last times' rounding is allowed for, so a short
    /// clip at 30 frames per second isn't read as 30.03.
    /// </summary>
    private double Snap(double average, double span)
    {
        var room = average * (2 * _tick + 2e-6) / span;
        foreach (var rate in (double[])[Math.Round(average), Math.Round(average * 1.001) / 1.001])
        {
            if (rate > 0 && Math.Abs(average - rate) <= room)
            {
                return Math.Round(rate, 3);
            }
        }
        return Math.Round(average, 3);
    }

    /// <summary>The frames counted from packets listed one to a line.</summary>
    public static Counted Count(string packets, double? tick = null)
    {
        var counter = new FrameCounter(tick: tick);
        foreach (var line in packets.Split('\n', StringSplitOptions.RemoveEmptyEntries))
        {
            counter.Add(line);
        }
        return counter.Finish();
    }

    private void Release((double Time, double? Duration) packet)
    {
        _first ??= packet.Time;
        _last = packet.Time;
        _lastDuration = packet.Duration;
        _times.Add(packet.Time);
        _frames++;
        _second.Enqueue(packet.Time);
        while (packet.Time - _second.Peek() >= 1 - 1e-6)
        {
            _second.Dequeue();
        }
        _peak = Math.Max(_peak, _second.Count);
    }
}
