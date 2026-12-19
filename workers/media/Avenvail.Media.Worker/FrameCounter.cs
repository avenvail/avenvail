using System.Globalization;

namespace Avenvail.Media.Worker;

/// <param name="Peak">The most frames within any one second, the second's end left out.</param>
/// <param name="First">The earliest frame's time, in the file's timestamps.</param>
/// <param name="Last">The latest frame's time, in the file's timestamps.</param>
/// <param name="End">When the latest frame stops being shown, if its packet says how long it is.</param>
/// <param name="Uneven">
/// The gaps between frames, and how long the last one is shown, differ by more than their timestamps' rounding, such as at
/// a change of frame rate, a pause, a burst or a long-held last frame.
/// </param>
internal readonly record struct Counted(int Peak, long Frames, double? First, double? Last, double? End, bool Uneven);

/// <summary>
/// Counts a moving picture's frames from its packets as ffprobe lists them (timestamp, duration, flags), one line at a time
/// in the order they're stored, keeping only the last second of them and the shortest and longest gap. Packets flagged to
/// be discarded aren't shown, so they aren't counted.
/// </summary>
/// <param name="start">The file's first timestamp, which <paramref name="limit"/> counts from.</param>
/// <param name="limit">Refuses the file as too long once a frame is this far from its start.</param>
/// <param name="tick">Seconds in one tick of the timestamps, by which evenly spaced frames can still differ when rounded.</param>
internal sealed class FrameCounter(double start = 0, TimeSpan? limit = null, double? tick = null)
{
    /// <summary>More frames than any codec stores out of order, so timestamps leave this queue in order.</summary>
    private const int Reorder = 64;

    /// <summary>
    /// How far apart gaps may be and still be even: one tick of rounding with room to spare, and the microsecond ffprobe
    /// rounds each time to.
    /// </summary>
    private readonly double _rounding = 1.5 * (tick ?? 1e-6) + 2e-6;

    private readonly PriorityQueue<(double Time, double? Duration), double> _pending = new();
    private readonly Queue<double> _second = new();
    private readonly double _end = limit is { } most ? start + most.TotalSeconds : double.PositiveInfinity;
    private int _peak;
    private long _frames;
    private double? _first;
    private double? _last;
    private double? _lastDuration;
    private double _shortest = double.PositiveInfinity;
    private double _longest = double.NegativeInfinity;
    private int _gaps;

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
        if (_lastDuration is { } held)
        {
            Gap(held);
        }
        return new Counted(_peak, _frames, _first, _last, _last + _lastDuration, _gaps > 1 && _longest - _shortest > _rounding);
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
        if (_last is { } previous)
        {
            Gap(packet.Time - previous);
        }
        _first ??= packet.Time;
        _last = packet.Time;
        _lastDuration = packet.Duration;
        _frames++;
        _second.Enqueue(packet.Time);
        while (packet.Time - _second.Peek() >= 1 - 1e-6)
        {
            _second.Dequeue();
        }
        _peak = Math.Max(_peak, _second.Count);
    }

    private void Gap(double gap)
    {
        _shortest = Math.Min(_shortest, gap);
        _longest = Math.Max(_longest, gap);
        _gaps++;
    }
}
