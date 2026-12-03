using System.Diagnostics;
using System.Diagnostics.Metrics;
using System.Text.Json;
using Microsoft.Extensions.Options;
using Avenvail.Api.Configuration;

namespace Avenvail.Api.Live;

/// <summary>
/// Routes committed invalidations to the open streams of their owner. In memory and best-effort: nothing is kept for
/// users without a stream, and publishing never waits on a subscriber.
/// </summary>
public sealed class LiveEvents
{
    private static readonly Meter Meter = new("Avenvail.Live");
    private static readonly Counter<long> Rejected = Meter.CreateCounter<long>("avenvail.live.streams.rejected");
    private static readonly Counter<long> Published = Meter.CreateCounter<long>("avenvail.live.notices.published");
    private static readonly Counter<long> Coalesced = Meter.CreateCounter<long>("avenvail.live.notices.coalesced");
    private static readonly Counter<long> Overflows = Meter.CreateCounter<long>("avenvail.live.resyncs.overflow");
    private static readonly Histogram<double> Duration = Meter.CreateHistogram<double>("avenvail.live.streams.duration", "s");

    private readonly Lock _gate = new();
    private readonly Dictionary<Guid, List<LiveStream>> _streams = [];
    private readonly IOptionsMonitor<AvenvailOptions> _options;
    private readonly ILogger<LiveEvents> _logger;
    private int _count;

    public LiveEvents(IOptionsMonitor<AvenvailOptions> options, ILogger<LiveEvents> logger)
    {
        _options = options;
        _logger = logger;
        Meter.CreateObservableGauge("avenvail.live.streams.active", () => Volatile.Read(ref _count));
    }

    public int Count => Volatile.Read(ref _count);

    public int CountFor(Guid userId)
    {
        lock (_gate)
        {
            return _streams.TryGetValue(userId, out var list) ? list.Count : 0;
        }
    }

    /// <summary>Admits a stream within the per-user and global limits, or returns null with the reason.</summary>
    public LiveStream? TryOpen(Guid userId, string? sessionId, out string? refusal)
    {
        var o = _options.CurrentValue.Live;
        lock (_gate)
        {
            if (_count >= o.MaxStreams)
            {
                refusal = "live_server_full";
            }
            else if (_streams.TryGetValue(userId, out var mine) && mine.Count >= o.MaxStreamsPerUser)
            {
                refusal = "live_too_many_streams";
            }
            else
            {
                var stream = new LiveStream(this, userId, sessionId, o.MaxPendingIds);
                if (!_streams.TryGetValue(userId, out var list))
                {
                    _streams[userId] = list = [];
                }
                list.Add(stream);
                _count++;
                refusal = null;
                return stream;
            }
        }
        Rejected.Add(1);
        _logger.LogInformation("Refused a live update stream for user {UserId}: {Reason}", userId, refusal);
        return null;
    }

    internal void Close(LiveStream stream)
    {
        lock (_gate)
        {
            if (_streams.TryGetValue(stream.UserId, out var list) && list.Remove(stream))
            {
                _count--;
                if (list.Count == 0)
                {
                    _streams.Remove(stream.UserId);
                }
            }
        }
        Duration.Record(stream.Age.TotalSeconds);
        stream.Dispose();
    }

    public void Publish(IReadOnlyCollection<LiveNotice> notices)
    {
        foreach (var group in notices.GroupBy(n => n.OwnerId))
        {
            var streams = Snapshot(group.Key);
            foreach (var notice in group)
            {
                if (notice.Event == LiveEventNames.EndSessions)
                {
                    foreach (var s in streams)
                    {
                        s.End();
                    }
                    continue;
                }
                if (streams.Length == 0)
                {
                    continue;
                }
                Published.Add(1);
                foreach (var s in streams)
                {
                    switch (s.Add(notice))
                    {
                        case LiveStream.AddResult.Coalesced:
                            Coalesced.Add(1);
                            break;
                        case LiveStream.AddResult.Overflowed:
                            Overflows.Add(1);
                            _logger.LogDebug("A live update stream for user {UserId} overflowed and will resync", s.UserId);
                            break;
                    }
                }
            }
        }
    }

    /// <summary>Ends every stream of the user, or only the given session's.</summary>
    public void EndSessions(Guid userId, bool onlySession = false, string? sessionId = null)
    {
        foreach (var s in Snapshot(userId))
        {
            if (!onlySession || s.SessionId == sessionId)
            {
                s.End();
            }
        }
    }

    private LiveStream[] Snapshot(Guid userId)
    {
        lock (_gate)
        {
            return _streams.TryGetValue(userId, out var list) ? [.. list] : [];
        }
    }
}

/// <summary>One open stream: the changes waiting to be sent, merged by event, and a signal for its writer.</summary>
public sealed class LiveStream : IDisposable
{
    public enum AddResult { Added, Coalesced, Overflowed, Ignored }

    private readonly LiveEvents _owner;
    private readonly int _maxIds;
    private readonly Lock _gate = new();
    private readonly Dictionary<string, Pending> _pending = new(StringComparer.Ordinal);
    private readonly SemaphoreSlim _signal = new(0, 1);
    private readonly CancellationTokenSource _ended = new();
    private readonly long _opened = Stopwatch.GetTimestamp();
    private int _ids;
    private bool _resync;
    private bool _signaled;
    private bool _disposed;
    private long? _firstPending;

    internal LiveStream(LiveEvents owner, Guid userId, string? sessionId, int maxIds)
    {
        _owner = owner;
        _maxIds = maxIds;
        UserId = userId;
        SessionId = sessionId;
    }

    public Guid UserId { get; }

    public string? SessionId { get; }

    public CancellationToken Ended => _ended.Token;

    public TimeSpan Age => Stopwatch.GetElapsedTime(_opened);

    /// <summary>How long ago the oldest unsent change arrived, or null when nothing is waiting.</summary>
    public TimeSpan? PendingFor
    {
        get
        {
            lock (_gate)
            {
                return _firstPending is { } t ? Stopwatch.GetElapsedTime(t) : null;
            }
        }
    }

    internal AddResult Add(LiveNotice notice)
    {
        lock (_gate)
        {
            if (_disposed)
            {
                return AddResult.Ignored;
            }
            _firstPending ??= Stopwatch.GetTimestamp();
            Signal();
            if (_resync)
            {
                return AddResult.Coalesced;
            }
            var merged = _pending.TryGetValue(notice.Event, out var pending);
            if (!merged)
            {
                _pending[notice.Event] = pending = new Pending();
            }
            _ids += pending!.Add(notice);
            if (_ids > _maxIds)
            {
                ResyncLocked();
                return AddResult.Overflowed;
            }
            return merged ? AddResult.Coalesced : AddResult.Added;
        }
    }

    /// <summary>Drops the pending changes for one resync, which supersedes them.</summary>
    public void Resync()
    {
        lock (_gate)
        {
            if (_disposed)
            {
                return;
            }
            _firstPending ??= Stopwatch.GetTimestamp();
            ResyncLocked();
            Signal();
        }
    }

    /// <summary>Waits until a change is pending or the timeout passes. Returns false on timeout.</summary>
    public Task<bool> WaitAsync(TimeSpan timeout, CancellationToken ct) => _signal.WaitAsync(timeout, ct);

    /// <summary>Takes the pending changes as (event, JSON data) pairs.</summary>
    public List<(string Event, string Data)> Drain()
    {
        lock (_gate)
        {
            _signaled = false;
            _firstPending = null;
            if (_resync)
            {
                _resync = false;
                return [(LiveEventNames.Resync, "{}")];
            }
            var events = _pending.Select(p => (p.Key, p.Value.Json())).ToList();
            _pending.Clear();
            _ids = 0;
            return events;
        }
    }

    internal void End()
    {
        try
        {
            _ended.Cancel();
        }
        catch (ObjectDisposedException)
        {
        }
    }

    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed)
            {
                return;
            }
            _disposed = true;
            _pending.Clear();
        }
        _ended.Dispose();
        _signal.Dispose();
    }

    public void Close() => _owner.Close(this);

    private void ResyncLocked()
    {
        _resync = true;
        _pending.Clear();
        _ids = 0;
    }

    private void Signal()
    {
        if (!_signaled)
        {
            _signaled = true;
            if (_signal.CurrentCount == 0)
            {
                _signal.Release();
            }
        }
    }

    private sealed class Pending
    {
        private readonly HashSet<Guid> _files = [];
        private readonly HashSet<Guid> _folders = [];
        private readonly HashSet<Guid> _runs = [];
        private readonly HashSet<Guid> _workflows = [];
        private readonly HashSet<Guid> _imports = [];
        private readonly SortedSet<string> _reasons = new(StringComparer.Ordinal);

        public int Add(LiveNotice n)
        {
            var added = 0;
            added += AddId(_files, n.FileId);
            added += AddId(_folders, n.FolderId);
            added += AddId(_runs, n.RunId);
            added += AddId(_workflows, n.WorkflowId);
            added += AddId(_imports, n.ImportRunId);
            if (n.Reason is { } reason)
            {
                _reasons.Add(reason);
            }
            return added;
        }

        private static int AddId(HashSet<Guid> set, Guid? id) => id is { } g && set.Add(g) ? 1 : 0;

        public string Json()
        {
            var data = new Dictionary<string, object>(StringComparer.Ordinal);
            Put(data, "fileIds", _files);
            Put(data, "folderIds", _folders);
            Put(data, "runIds", _runs);
            Put(data, "workflowIds", _workflows);
            Put(data, "importRunIds", _imports);
            if (_reasons.Count > 0)
            {
                data["reasons"] = _reasons.ToArray();
            }
            return JsonSerializer.Serialize(data);
        }

        private static void Put(Dictionary<string, object> data, string key, HashSet<Guid> ids)
        {
            if (ids.Count > 0)
            {
                data[key] = ids.ToArray();
            }
        }
    }
}
