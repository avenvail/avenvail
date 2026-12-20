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
/// in the order they're stored, optionally keeping their times. Packets flagged to be discarded aren't shown, so they aren't
/// counted.
/// </summary>
/// <param name="start">The picture's first timestamp, which <paramref name="limit"/> counts from; when null, the first packet's time.</param>
/// <param name="limit">Refuses the file as too long once a frame is this far from its start.</param>
/// <param name="tick">Seconds in one tick of the timestamps, by which evenly spaced frames can still differ when rounded.</param>
/// <param name="keepTimes">Keep every frame's timestamp and judge evenness; false for probes that only need average and peak.</param>
/// <param name="maxFrames">Hard cap on counted frames so a crafted packet stream cannot exhaust worker memory.</param>
internal sealed class FrameCounter(double? start = null, TimeSpan? limit = null, double? tick = null, bool keepTimes = true, long maxFrames = FrameCounter.DefaultMaxFrames)
{
    /// <summary>More frames than any codec stores out of order, so timestamps leave this queue in order.</summary>
    private const int Reorder = 64;

    /// <summary>Covers over 5 hours at 240 fps while capping memory against crafted packet streams.</summary>
    internal const long DefaultMaxFrames = 5_000_000;

    /// <summary>
    /// How far frames may stray from an even cadence and still be even: a tick of rounding at each end of the line they're
    /// measured against and at the frame itself, and the microsecond ffprobe rounds each time to.
    /// </summary>
    private readonly double _rounding = 2 * (tick ?? 1e-6) + 2e-6;

    private readonly double _tick = tick ?? 1e-6;
    private readonly PriorityQueue<(double Time, double? Duration), double> _pending = new();
    private readonly Queue<double> _second = new();
    private readonly double _limit = limit?.TotalSeconds ?? double.PositiveInfinity;
    private double? _origin = start;
    private int _peak;
    private long _seen;
    private long _frames;
    private double? _first;
    private double? _last;
    private double? _lastDuration;
    private bool _disordered;
    private readonly List<double> _times = [];

    public void Add(string line)
    {
        var fields = line.Trim().Split(',');
        if (!double.TryParse(fields[0], NumberStyles.Float, CultureInfo.InvariantCulture, out var time) || !double.IsFinite(time)
            || fields.Length > 2 && fields[2].Contains('D', StringComparison.Ordinal))
        {
            return;
        }
        if (++_seen > maxFrames)
        {
            throw new WorkerException(422, "too_long", $"The file has more than {maxFrames.ToString("N0", CultureInfo.InvariantCulture)} frames.");
        }
        _origin ??= time;
        if (time - _origin.Value >= _limit)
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
        if (_frames < 2)
        {
            return new Counted(_peak, _frames, _first, _last, _last + _lastDuration, false, null, _times);
        }
        if (_disordered)
        {
            return new Counted(_peak, _frames, _first, _last, _last + _lastDuration, true, null, _times);
        }
        var span = _last!.Value - _first!.Value;
        var uneven = false;
        if (keepTimes)
        {
            var gap = span / (_times.Count - 1);
            double low = 0, high = 0;
            for (var i = 0; i < _times.Count; i++)
            {
                var off = _times[i] - _times[0] - i * gap;
                low = Math.Min(low, off);
                high = Math.Max(high, off);
            }
            uneven = high - low > _rounding || _lastDuration is { } held && Math.Abs(held - gap) > _rounding;
        }
        return new Counted(_peak, _frames, _first, _last, _last + _lastDuration, uneven, span > 0 ? Snap((_frames - 1) / span, span) : null, _times);
    }

    /// <summary>
    /// The average, or the closest whole or standard NTSC rate it may be once its first and last times' rounding is allowed
    /// for, so a short clip at 30 frames per second isn't read as 30.03 and a short 29.97 clip isn't snapped up to 30.
    /// </summary>
    private double? Snap(double average, double span)
    {
        if (average is not (> 0 and <= 1000))
        {
            return null;
        }
        var room = average * (2 * _tick + 2e-6) / span;
        var whole = Math.Round(average);
        var ntscBase = (int)Math.Round(average * 1.001);
        double? ntsc = ntscBase is 15 or 24 or 30 or 48 or 60 or 120 or 240 ? ntscBase / 1.001 : null;
        double? best = null;
        var bestDistance = double.PositiveInfinity;
        foreach (var candidate in (double?[])[whole, ntsc])
        {
            if (candidate is > 0 and <= 1000 and var rate)
            {
                var distance = Math.Abs(average - rate);
                if (distance <= room && distance < bestDistance)
                {
                    best = rate;
                    bestDistance = distance;
                }
            }
        }
        var snapped = Math.Round(best ?? average, 3);
        return snapped is > 0 and <= 1000 ? snapped : null;
    }

    /// <summary>The frames counted from packets listed one to a line.</summary>
    public static Counted Count(string packets, double? tick = null, bool keepTimes = true)
    {
        var counter = new FrameCounter(tick: tick, keepTimes: keepTimes);
        foreach (var line in packets.Split('\n', StringSplitOptions.RemoveEmptyEntries))
        {
            counter.Add(line);
        }
        return counter.Finish();
    }

    private void Release((double Time, double? Duration) packet)
    {
        if (_last is { } previous && packet.Time < previous)
        {
            _disordered = true;
        }
        _first ??= packet.Time;
        _last = packet.Time;
        _lastDuration = packet.Duration;
        if (keepTimes)
        {
            _times.Add(packet.Time);
        }
        _frames++;
        _second.Enqueue(packet.Time);
        while (packet.Time - _second.Peek() >= 1 - 1e-6)
        {
            _second.Dequeue();
        }
        _peak = Math.Max(_peak, _second.Count);
    }
}
