using System.Diagnostics;
using System.Globalization;
using System.Threading.Channels;

namespace Avenvail.Media.Worker;

public sealed class EncodeJob
{
    private readonly Lock _gate = new();
    private long _lastSeen;
    private string _state = JobStates.Queued;
    private string? _goal;
    private IReadOnlyList<string>? _requiredEdits;
    private double? _progress;
    private long? _outputBytes;
    private long? _projectedBytes;
    private long? _peakMemory;
    private int? _threads;
    private int _attempts;
    private bool _skipped;
    private string? _skipReason;
    private EncodeOutput? _output;
    private DateTime? _finishedAt;
    private ErrorDetail? _error;
    private int _inputReleased;
    private int _forgotten;

    internal EncodeJob(string key, Recipe recipe, string input, string output, long inputBytes, long maxOutputBytes, ScratchReservation reservation, long? outputRoom = null)
    {
        OutputRoom = outputRoom ?? maxOutputBytes;
        Key = key;
        Recipe = recipe;
        CanonicalRecipe = recipe.Canonical();
        Input = input;
        Output = output;
        InputBytes = inputBytes;
        MaxOutputBytes = maxOutputBytes;
        Reservation = reservation;
        Touch();
    }

    public string Id { get; } = Guid.NewGuid().ToString("N");
    public string Key { get; }
    public Recipe Recipe { get; }
    internal string CanonicalRecipe { get; }
    internal string Input { get; }
    internal string Output { get; }
    public long InputBytes { get; }
    public long MaxOutputBytes { get; }

    /// <summary>The scratch space reserved for the result, which is more than <see cref="MaxOutputBytes"/> for an animated WebP.</summary>
    public long OutputRoom { get; }
    internal ScratchReservation Reservation { get; }
    internal CancellationTokenSource Cancel { get; } = new();
    public DateTime CreatedAt { get; } = DateTime.UtcNow;

    public string State
    {
        get
        {
            lock (_gate)
            {
                return _state;
            }
        }
    }

    public bool IsFinished => JobStates.IsFinished(State);

    /// <summary>The result's facts, once the job completed with one.</summary>
    public EncodeOutput? Result
    {
        get
        {
            lock (_gate)
            {
                return _state == JobStates.Completed ? _output : null;
            }
        }
    }

    internal DateTime LastSeen => new(Interlocked.Read(ref _lastSeen), DateTimeKind.Utc);

    internal void Touch() => Interlocked.Exchange(ref _lastSeen, DateTime.UtcNow.Ticks);

    private int _downloads;

    /// <summary>Whether a result download is still being sent, which counts as being asked about.</summary>
    internal bool Downloading => Volatile.Read(ref _downloads) > 0;

    /// <summary>Marks a result download, until the returned handle is disposed.</summary>
    internal IDisposable Download()
    {
        Interlocked.Increment(ref _downloads);
        return new Finished(this);
    }

    private sealed class Finished(EncodeJob job) : IDisposable
    {
        private int _done;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _done, 1) == 0)
            {
                Interlocked.Decrement(ref job._downloads);
                job.Touch();
            }
        }
    }

    internal bool MoveTo(string state, string? from = null)
    {
        lock (_gate)
        {
            if (JobStates.IsFinished(_state) || (from is not null && _state != from))
            {
                return false;
            }
            _state = state;
            if (JobStates.IsFinished(state))
            {
                _finishedAt = DateTime.UtcNow;
            }
            return true;
        }
    }

    internal void Planned(EncodePlan plan)
    {
        lock (_gate)
        {
            _goal = plan.Transform ? "transform" : "smaller";
            _requiredEdits = plan.RequiredEdits;
            _progress = plan.Duration is null ? null : 0;
            _threads = plan.Threads;
        }
    }

    /// <summary>ffmpeg starts with this plan: the first attempt, or one after another ran out of memory, which starts the progress again.</summary>
    internal void Attempt(EncodePlan plan)
    {
        lock (_gate)
        {
            _attempts++;
            _threads = plan.Threads;
            _progress = plan.Duration is null ? null : 0;
            _outputBytes = null;
            _projectedBytes = null;
        }
    }

    internal void Report(EncodeProgress progress)
    {
        lock (_gate)
        {
            if (JobStates.IsFinished(_state))
            {
                return;
            }
            _progress = progress.Progress ?? _progress;
            _outputBytes = progress.OutputBytes;
            _projectedBytes = progress.Progress is >= 0.05 and var p ? (long)(progress.OutputBytes / p) : null;
            _peakMemory = progress.PeakMemory is { } peak && peak > (_peakMemory ?? 0) ? peak : _peakMemory;
        }
    }

    internal void Complete(EncodeOutput? output, string? skipReason)
    {
        lock (_gate)
        {
            if (JobStates.IsFinished(_state))
            {
                return;
            }
            _state = JobStates.Completed;
            _finishedAt = DateTime.UtcNow;
            _progress = 1;
            _projectedBytes = null;
            _output = output;
            _outputBytes = output?.Bytes;
            _skipped = skipReason is not null;
            _skipReason = skipReason;
        }
    }

    internal void Fail(ErrorDetail error)
    {
        lock (_gate)
        {
            if (JobStates.IsFinished(_state))
            {
                return;
            }
            _state = JobStates.Failed;
            _finishedAt = DateTime.UtcNow;
            _projectedBytes = null;
            _error = error;
        }
    }

    public EncodeStatus Status()
    {
        lock (_gate)
        {
            return new EncodeStatus(Id, _state, _goal, _requiredEdits, _progress is { } p ? Math.Round(p, 3) : null, InputBytes, _outputBytes, _projectedBytes,
                MaxOutputBytes, _peakMemory, _skipped, _skipReason, _output, CreatedAt, _finishedAt, _error, _threads, _attempts);
        }
    }

    /// <summary>Deletes the input and gives its room back once the encode is over. Only the first call does anything.</summary>
    internal void ReleaseInput(long keep)
    {
        if (Interlocked.Exchange(ref _inputReleased, 1) == 0)
        {
            ScratchSpace.Delete(Input);
            Reservation.ShrinkTo(keep);
        }
    }

    /// <summary>Deletes everything the job holds, its result included.</summary>
    internal void Forget()
    {
        if (Interlocked.Exchange(ref _forgotten, 1) == 0)
        {
            ReleaseInput(0);
            ScratchSpace.Delete(Output);
            Reservation.Dispose();
        }
    }
}

public enum EncodeDeletion
{
    Missing,
    Forgotten,
    Cancelling,
}

/// <summary>
/// The worker's encode jobs, in memory only: after a restart they're gone, their ids answer 404 and the manifest's
/// instance id has changed, which tells Avenvail the job was lost. Jobs run in the order they arrived, as many at once as
/// MEDIA_ENCODE_CONCURRENCY. A job nobody has asked about for MEDIA_RESULT_TTL is cancelled or, once finished, forgotten.
/// </summary>
public sealed class EncodeJobs : IHostedService, IDisposable
{
    private readonly WorkerSettings _settings;
    private readonly Ffmpeg _ffmpeg;
    private readonly ILogger<EncodeJobs> _logger;
    private readonly MemoryBudget _memory;
    private readonly Lock _gate = new();
    private readonly Dictionary<string, EncodeJob> _jobs = [];
    private readonly Dictionary<string, EncodeJob> _byKey = [];
    private readonly Channel<EncodeJob> _queue = Channel.CreateUnbounded<EncodeJob>();
    private readonly CancellationTokenSource _stopping = new();
    private readonly List<Task> _runners = [];
    private Timer? _sweeper;
    private bool _sweeping;
    private bool _started;
    private int _receiving;

    public EncodeJobs(WorkerSettings settings, Ffmpeg ffmpeg, ILogger<EncodeJobs> logger)
    {
        _settings = settings;
        _ffmpeg = ffmpeg;
        _logger = logger;
        _memory = new MemoryBudget(Math.Max(0, settings.MemoryBytes - WorkerSettings.MemoryHeadroom));
    }

    /// <summary>The memory encodes share, and what running ones hold of it.</summary>
    internal MemoryBudget Memory => _memory;

    public void Start()
    {
        lock (_gate)
        {
            if (_started)
            {
                return;
            }
            _started = true;
            for (var i = 0; i < _settings.EncodeConcurrency; i++)
            {
                _runners.Add(Task.Run(RunnersAsync));
            }
            _sweeper = new Timer(_ => Sweep(), null, Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
            SetSweeping(_jobs.Count > 0);
        }
    }

    /// <summary>Whether the expiry sweep is scheduled. It runs only while the worker holds jobs, so an idle worker wakes for nothing.</summary>
    internal bool Sweeping
    {
        get
        {
            lock (_gate)
            {
                return _sweeping;
            }
        }
    }

    /// <summary>Called holding the lock.</summary>
    private void SetSweeping(bool on)
    {
        if (_sweeper is null || on == _sweeping)
        {
            return;
        }
        var interval = on ? _settings.SweepInterval : Timeout.InfiniteTimeSpan;
        _sweeper.Change(interval, interval);
        _sweeping = on;
    }

    public EncodeJob? Find(string id)
    {
        lock (_gate)
        {
            var job = _jobs.GetValueOrDefault(id);
            job?.Touch();
            return job;
        }
    }

    public EncodeJob? FindByKey(string key)
    {
        lock (_gate)
        {
            var job = _byKey.GetValueOrDefault(key);
            job?.Touch();
            return job;
        }
    }

    /// <summary>Holds a place among MEDIA_MAX_JOBS while a file is received, before it becomes a job.</summary>
    public ReceivingPlace BeginReceiving()
    {
        lock (_gate)
        {
            if (_stopping.IsCancellationRequested)
            {
                throw new WorkerException(503, "stopping", "The worker is shutting down. Try again once it's back.", retryable: true);
            }
            if (_jobs.Values.Count(j => !j.IsFinished) + _receiving >= _settings.MaxJobs)
            {
                throw new WorkerException(429, "busy", "The worker holds as many encode jobs as it takes. Try again shortly.", retryable: true);
            }
            _receiving++;
        }
        return new ReceivingPlace(this);
    }

    /// <summary>A place among MEDIA_MAX_JOBS held by a file being received; it passes to the job the file becomes.</summary>
    public sealed class ReceivingPlace(EncodeJobs jobs) : IDisposable
    {
        private int _done;

        /// <summary>Called holding the jobs' lock.</summary>
        internal void HandOver()
        {
            if (Interlocked.Exchange(ref _done, 1) == 0)
            {
                jobs._receiving--;
            }
        }

        public void Dispose()
        {
            lock (jobs._gate)
            {
                HandOver();
            }
        }
    }

    /// <summary>Adds a received file as a job, or returns the job its idempotency key already started.</summary>
    public (EncodeJob Job, bool Created, EncodeStatus Status) Add(string key, Recipe recipe, string input, string output, long inputBytes, long maxOutputBytes, ScratchReservation reservation,
        long? outputRoom = null, ReceivingPlace? receiving = null)
    {
        EncodeJob job;
        lock (_gate)
        {
            if (_byKey.TryGetValue(key, out var existing))
            {
                return existing.CanonicalRecipe == recipe.Canonical() ? (existing, false, existing.Status()) : throw IdempotencyConflict();
            }
            if (_stopping.IsCancellationRequested)
            {
                throw new WorkerException(503, "stopping", "The worker is shutting down. Try again once it's back.", retryable: true);
            }
            SetSweeping(true);
            job = new EncodeJob(key, recipe, input, output, inputBytes, maxOutputBytes, reservation, outputRoom);
            _jobs[job.Id] = job;
            _byKey[key] = job;
            receiving?.HandOver();
        }
        var status = job.Status();
        _queue.Writer.TryWrite(job);
        _logger.LogInformation("Queued encode job {Job}: {Bytes} bytes to {Container}", job.Id, inputBytes, recipe.Container);
        return (job, true, status);
    }

    internal static WorkerException IdempotencyConflict() =>
        new(409, "idempotency_conflict", "This Idempotency-Key started a job with another recipe.");

    /// <summary>Cancels a job that hasn't finished, or forgets one that has.</summary>
    public (EncodeDeletion Outcome, EncodeJob? Job) Delete(string id)
    {
        lock (_gate)
        {
            if (!_jobs.TryGetValue(id, out var job))
            {
                return (EncodeDeletion.Missing, null);
            }
            if (job.IsFinished)
            {
                Forget(job);
                return (EncodeDeletion.Forgotten, job);
            }
            CancelJob(job);
            return (EncodeDeletion.Cancelling, job);
        }
    }

    private async Task RunnersAsync()
    {
        try
        {
            await foreach (var job in _queue.Reader.ReadAllAsync(_stopping.Token))
            {
                await RunAsync(job);
            }
        }
        catch (OperationCanceledException) when (_stopping.IsCancellationRequested)
        {
        }
    }

    internal async Task RunAsync(EncodeJob job)
    {
        using var timeout = new CancellationTokenSource(_settings.MaxEncodeTime);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(job.Cancel.Token, timeout.Token);
        var ct = linked.Token;
        var stopwatch = Stopwatch.StartNew();
        try
        {
            if (!job.MoveTo(JobStates.Probing, from: JobStates.Queued))
            {
                return;
            }
            var probe = await _ffmpeg.ProbeAsync(job.Input, ct);
            if (probe.Duration is { } seconds && seconds > _settings.MaxDuration.TotalSeconds)
            {
                throw new WorkerException(422, "too_long", $"The file is longer than this worker's limit of {_settings.MaxDuration.TotalHours:0.#} hours.");
            }
            if (job.Recipe is { IsAnimation: false, Video.MaxFrameRate: not null })
            {
                probe = await _ffmpeg.WithPeakAsync(probe, job.Input, ct, maxDuration: _settings.MaxDuration, keepTimes: true);
            }
            CheckCodecs(job.Recipe);
            var lastFrame = FramePlanner.Tail(job.Recipe, probe) is { } tail ? await _ffmpeg.LastFrameAsync(probe, job.Input, tail.From, tail.To, ct) : null;
            var plan = EncodePlanner.Plan(job.Recipe, probe, job.Input, job.Output, job.InputBytes, job.MaxOutputBytes, _settings.EncodeThreads, lastFrame, _ffmpeg.Encode,
                _memory.Capacity);
            if (plan.Threads < _settings.EncodeThreads)
            {
                _logger.LogInformation("Encode job {Job} uses {Threads} of {EncodeThreads} threads to fit the worker's memory", job.Id, plan.Threads, _settings.EncodeThreads);
            }
            CheckRoom(job, plan);
            var needed = CheckMemory(plan);
            job.Planned(plan);
            var from = JobStates.Probing;
            var memory = _memory.TryReserve(needed);
            if (memory is null)
            {
                timeout.CancelAfter(Timeout.InfiniteTimeSpan);
                job.MoveTo(JobStates.Waiting, from: JobStates.Probing);
                from = JobStates.Waiting;
                memory = await _memory.ReserveAsync(needed, ct);
                timeout.CancelAfter(_settings.MaxEncodeTime);
            }
            using var reserved = memory;
            job.MoveTo(JobStates.Encoding, from: from);
            while (true)
            {
                ct.ThrowIfCancellationRequested();
                job.Attempt(plan);
                try
                {
                    await _ffmpeg.EncodeAsync(plan, job.Input, job.Report, ct);
                    break;
                }
                catch (WorkerException e) when (!ct.IsCancellationRequested && EncodePlanner.RetryThreads(e, plan) is { } fewer)
                {
                    _logger.LogInformation("Encode job {Job} ran out of memory with {Threads} threads; trying again with {Fewer}", job.Id, plan.Threads, fewer);
                    ScratchSpace.Delete(job.Output);
                    plan = EncodePlanner.Plan(job.Recipe, probe, job.Input, job.Output, job.InputBytes, job.MaxOutputBytes, fewer, lastFrame, _ffmpeg.Encode, _memory.Capacity);
                }
            }
            ct.ThrowIfCancellationRequested();
            var file = new FileInfo(job.Output);
            if (!file.Exists || file.Length == 0)
            {
                throw plan.IsImage
                    ? new WorkerException(422, "frame_out_of_range", "The video has no frame at that point: its picture ends before it.")
                    : new WorkerException(422, "media_unreadable", "ffmpeg made nothing from the file.");
            }
            if (file.Length > plan.Limit)
            {
                ScratchSpace.Delete(job.Output);
                job.ReleaseInput(0);
                if (!plan.SkipsWhenOver)
                {
                    throw new WorkerException(422, "output_too_large", $"The result is larger than the {plan.Limit} bytes it may take, so it wasn't kept.");
                }
                var reason = plan.Limit >= job.InputBytes - 1 ? SkipReasons.NotSmaller : SkipReasons.OverLimit;
                job.Complete(null, reason);
                _logger.LogInformation("Encode job {Job} skipped ({Reason}) after {Elapsed:0.#} s", job.Id, reason, stopwatch.Elapsed.TotalSeconds);
                return;
            }
            var output = await OutputAsync(job, plan, file.Length, ct);
            job.ReleaseInput(file.Length);
            job.Complete(output, null);
            _logger.LogInformation("Encoded job {Job}: {Input} -> {Output} bytes in {Elapsed:0.#} s", job.Id, job.InputBytes, file.Length, stopwatch.Elapsed.TotalSeconds);
        }
        catch (OperationCanceledException) when (timeout.IsCancellationRequested && !job.Cancel.IsCancellationRequested)
        {
            Discard(job);
            job.Fail(new ErrorDetail("encode_timeout", $"The encode took longer than this worker's limit of {_settings.MaxEncodeTime.TotalMinutes:0} minutes.", false));
            _logger.LogInformation("Encode job {Job} timed out", job.Id);
        }
        catch (OperationCanceledException) when (job.Cancel.IsCancellationRequested)
        {
            Discard(job);
            job.MoveTo(JobStates.Cancelled);
            _logger.LogInformation("Cancelled encode job {Job}", job.Id);
        }
        catch (WorkerException e)
        {
            Discard(job);
            job.Fail(e.Detail);
            _logger.LogInformation("Encode job {Job} failed: {Code}", job.Id, e.Code);
        }
        catch (Exception e)
        {
            Discard(job);
            job.Fail(new ErrorDetail("engine_failed", "The encode failed.", true));
            _logger.LogError("Encode job {Job} failed: {Type}", job.Id, e.GetType().Name);
        }
    }

    /// <summary>What was made: a picture's size from its header, or a video's or sound's facts from ffprobe.</summary>
    private async Task<EncodeOutput> OutputAsync(EncodeJob job, EncodePlan plan, long length, CancellationToken ct)
    {
        if (plan.IsImage)
        {
            var header = new byte[(int)Math.Min(length, 64 * 1024)];
            await using (var stream = File.OpenRead(job.Output))
            {
                await stream.ReadExactlyAsync(header, ct);
            }
            var size = ImageSize.Read(header) ?? throw new WorkerException(500, "engine_failed", "ffmpeg didn't make the picture asked for.");
            var animation = job.Recipe.IsAnimation ? AnimationLength.Read(job.Output) : null;
            return new EncodeOutput(plan.ContentType, length, size.Width, size.Height, animation);
        }
        var made = await _ffmpeg.ProbeAsync(job.Output, ct);
        var video = job.Recipe.Video is null ? null : made.Facts.Video;
        return new EncodeOutput(plan.ContentType, length, video?.Width, video?.Height, made.Facts.DurationMs);
    }

    /// <summary>
    /// The memory an encode reserves while it runs. One that would need more than the worker has even alone is refused,
    /// instead of letting the system stop ffmpeg part way through; one that fits waits for others to finish.
    /// </summary>
    private long CheckMemory(EncodePlan plan)
    {
        var needed = plan.Memory ?? 0;
        if (needed > _memory.Capacity)
        {
            throw new WorkerException(422, "encode_needs_memory",
                $"This encode needs about {Gigabytes(needed)} of memory, but the media worker has {Gigabytes(_settings.MemoryBytes)}. " +
                (plan.LargestOutput is null
                    ? "Give the worker more memory, make the video smaller first, or choose H.264."
                    : "Give the worker more memory, or make the animation shorter, smaller or with fewer frames a second."));
        }
        return needed;
    }

    /// <summary>
    /// Refuses an animated WebP that could be larger than the scratch space kept for it: its encoder writes the whole
    /// animation at the end, so it can't be stopped at a limit.
    /// </summary>
    private static void CheckRoom(EncodeJob job, EncodePlan plan)
    {
        if (plan.LargestOutput is { } largest && largest > job.OutputRoom)
        {
            throw new WorkerException(422, "animation_too_large",
                $"An animated WebP this long and large could take up to {Megabytes(largest)}, more than the {Megabytes(job.OutputRoom)} the worker makes. " +
                "Make it shorter, smaller or with fewer frames a second, or make a GIF.");
        }
    }

    private static string Megabytes(long bytes) => string.Create(CultureInfo.InvariantCulture, $"{bytes / (double)(1L << 20):0} MB");

    private static string Gigabytes(long bytes) => string.Create(CultureInfo.InvariantCulture, $"{bytes / (double)(1L << 30):0.#} GB");

    private void CheckCodecs(Recipe recipe)
    {
        if (recipe.Video is { } video && !_ffmpeg.Encode.VideoCodecs.Contains(video.Codec))
        {
            throw new WorkerException(422, "codec_unavailable", $"This worker's ffmpeg can't encode {video.Codec}.");
        }
        if (recipe.AudioOrDefault is { Mode: "encode" } audio && !_ffmpeg.Encode.AudioCodecs.Contains(audio.Codec))
        {
            throw new WorkerException(422, "codec_unavailable", $"This worker's ffmpeg can't encode {audio.Codec}.");
        }
    }

    private static void Discard(EncodeJob job)
    {
        ScratchSpace.Delete(job.Output);
        job.ReleaseInput(0);
    }

    private void CancelJob(EncodeJob job)
    {
        if (job.MoveTo(JobStates.Cancelled, from: JobStates.Queued))
        {
            Discard(job);
        }
        try
        {
            job.Cancel.Cancel();
        }
        catch (ObjectDisposedException)
        {
        }
    }

    /// <summary>Called holding the lock. Stops the sweep once the last job is gone.</summary>
    private void Forget(EncodeJob job)
    {
        _jobs.Remove(job.Id);
        if (_byKey.GetValueOrDefault(job.Key) == job)
        {
            _byKey.Remove(job.Key);
        }
        job.Forget();
        SetSweeping(_jobs.Count > 0);
    }

    /// <summary>
    /// Forgets finished jobs nobody asked about for MEDIA_RESULT_TTL, unless a result download is still being sent. One still
    /// running is cancelled and keeps its files and place until ffmpeg has stopped; a later sweep forgets it.
    /// </summary>
    internal void Sweep()
    {
        var now = DateTime.UtcNow;
        List<EncodeJob> abandoned = [];
        lock (_gate)
        {
            foreach (var job in _jobs.Values.ToList())
            {
                if (now - job.LastSeen <= _settings.ResultTtl || job.Downloading)
                {
                    continue;
                }
                if (!job.IsFinished)
                {
                    abandoned.Add(job);
                    CancelJob(job);
                }
                if (job.IsFinished)
                {
                    Forget(job);
                }
            }
        }
        foreach (var job in abandoned)
        {
            _logger.LogInformation("Cancelled encode job {Job}: nobody asked about it for {Minutes:0} minutes", job.Id, _settings.ResultTtl.TotalMinutes);
        }
    }

    public Task StartAsync(CancellationToken cancellationToken)
    {
        Start();
        return Task.CompletedTask;
    }

    /// <summary>Cancels every job and waits for the runners to finish with them.</summary>
    public async Task StopAsync(CancellationToken cancellationToken)
    {
        CancelAll();
        await Task.WhenAll(Runners()).WaitAsync(cancellationToken);
    }

    private Task[] Runners()
    {
        lock (_gate)
        {
            return [.. _runners];
        }
    }

    private void CancelAll()
    {
        lock (_gate)
        {
            _sweeper?.Dispose();
            _sweeper = null;
            _sweeping = false;
            if (!_stopping.IsCancellationRequested)
            {
                _stopping.Cancel();
            }
            foreach (var job in _jobs.Values)
            {
                CancelJob(job);
            }
        }
    }

    public void Dispose()
    {
        CancelAll();
        Task.WhenAll(Runners()).Wait(TimeSpan.FromSeconds(30));
        lock (_gate)
        {
            foreach (var job in _jobs.Values)
            {
                job.Forget();
            }
        }
    }
}
