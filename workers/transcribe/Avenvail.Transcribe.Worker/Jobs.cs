using System.Diagnostics;
using System.Threading.Channels;
using Avenvail.Workers.Shared;

namespace Avenvail.Transcribe.Worker;

/// <param name="Language">Whisper's code for the requested language, or null to detect it.</param>
/// <param name="LanguageTag">The language as it was requested.</param>
/// <param name="MaxDuration">A limit lower than the worker's own for this job, such as Avenvail's automatic limit.</param>
public sealed record JobRequest(string Model, string? Language, string? LanguageTag, bool Translate, TimeSpan? MaxDuration, string IdempotencyKey)
{
    public bool SameAs(JobRequest other) =>
        Model == other.Model && Language == other.Language && Translate == other.Translate && MaxDuration == other.MaxDuration;
}

public sealed class Job
{
    private readonly Lock _gate = new();
    private long _lastSeen;
    private string _state = JobStates.Queued;
    private double? _progress = 0;
    private double? _duration;
    private TranscriptionResult? _result;
    private DateTime? _finishedAt;
    private ErrorDetail? _error;

    internal Job(JobRequest request, string input, string pcm, Probe probe, IDisposable reservation)
    {
        Request = request;
        Input = input;
        Pcm = pcm;
        Probe = probe;
        Reservation = reservation;
        Touch();
    }

    public string Id { get; } = Guid.NewGuid().ToString("N");
    public JobRequest Request { get; }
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

    public double? Progress
    {
        get
        {
            lock (_gate)
            {
                return _progress;
            }
        }
        set
        {
            lock (_gate)
            {
                if (!JobStates.IsFinished(_state))
                {
                    _progress = value;
                }
            }
        }
    }

    public double? Duration
    {
        get
        {
            lock (_gate)
            {
                return _duration;
            }
        }
        set
        {
            lock (_gate)
            {
                _duration = value;
            }
        }
    }

    public DateTime? FinishedAt
    {
        get
        {
            lock (_gate)
            {
                return _finishedAt;
            }
        }
    }

    public ErrorDetail? Error
    {
        get
        {
            lock (_gate)
            {
                return _error;
            }
        }
    }
    internal string Input { get; }
    internal string Pcm { get; }
    internal Probe Probe { get; }
    internal IDisposable Reservation { get; }
    internal CancellationTokenSource Cancel { get; } = new();

    public bool IsFinished => JobStates.IsFinished(State);

    /// <summary>The job's state and result, read together.</summary>
    public (string State, TranscriptionResult? Result) Outcome()
    {
        lock (_gate)
        {
            return (_state, _result);
        }
    }

    internal DateTime LastSeen => new(Interlocked.Read(ref _lastSeen), DateTimeKind.Utc);

    internal void Touch() => Interlocked.Exchange(ref _lastSeen, DateTime.UtcNow.Ticks);

    /// <summary>Moves the job on, unless it has already finished; a finished job never changes again.</summary>
    internal bool MoveTo(string state, TranscriptionResult? result = null, ErrorDetail? error = null, string? from = null)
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
                _result = result;
                _error = error;
                _progress = state == JobStates.Completed ? 1 : _progress;
            }
            return true;
        }
    }

    public JobStatus Status()
    {
        lock (_gate)
        {
            return new JobStatus(Id, _state, _progress is { } p ? Math.Round(p, 3) : null, Request.Model, Request.LanguageTag, Request.Translate,
                Request.MaxDuration?.TotalSeconds, _duration, CreatedAt, _finishedAt, _error);
        }
    }

    private void DeleteFiles()
    {
        ScratchSpace.Delete(Input);
        ScratchSpace.Delete(Pcm);
    }

    private int _released;

    /// <summary>
    /// Frees the job's files and scratch room, before it's reported finished so that a client can submit the next one at once.
    /// Only the first call does anything.
    /// </summary>
    internal void Release()
    {
        if (Interlocked.Exchange(ref _released, 1) == 0)
        {
            DeleteFiles();
            Reservation.Dispose();
        }
    }

    /// <summary>Releases the job, then reports it finished.</summary>
    internal void Finish(string state, TranscriptionResult? result = null, ErrorDetail? error = null)
    {
        Release();
        MoveTo(state, result, error);
    }
}

public enum JobDeletion
{
    Missing,
    Forgotten,
    Cancelling,
}

/// <summary>
/// The worker's jobs, in memory only: after a restart they're gone and their ids answer 404, which Avenvail treats as a
/// lost job. Jobs run in the order they arrived, as many at once as TRANSCRIBE_CONCURRENCY. Finished results, and jobs
/// nobody has asked about, expire after TRANSCRIBE_RESULT_TTL.
/// </summary>
public sealed class Jobs : IHostedService, IDisposable
{
    private readonly WorkerSettings _settings;
    private readonly ModelStore _store;
    private readonly ModelHost _host;
    private readonly AudioDecoder _decoder;
    private readonly ILogger<Jobs> _logger;
    private readonly Lock _gate = new();
    private readonly Dictionary<string, Job> _jobs = [];
    private readonly Dictionary<string, Job> _byKey = [];
    private readonly HashSet<string> _removing = [];
    private readonly Channel<Job> _queue = Channel.CreateUnbounded<Job>();
    private readonly CancellationTokenSource _stopping = new();
    private readonly List<Task> _runners = [];
    private Timer? _sweeper;
    private bool _sweeping;
    private bool _started;

    public Jobs(WorkerSettings settings, ModelStore store, ModelHost host, AudioDecoder decoder, ILogger<Jobs> logger)
    {
        _settings = settings;
        _store = store;
        _host = host;
        _decoder = decoder;
        _logger = logger;
    }

    public int Count
    {
        get
        {
            lock (_gate)
            {
                return _jobs.Count;
            }
        }
    }

    public void Start()
    {
        lock (_gate)
        {
            if (_started)
            {
                return;
            }
            _started = true;
            for (var i = 0; i < _settings.Concurrency; i++)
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

    public Job? Find(string id)
    {
        lock (_gate)
        {
            var job = _jobs.GetValueOrDefault(id);
            job?.Touch();
            return job;
        }
    }

    public Job? FindByKey(string key)
    {
        lock (_gate)
        {
            var job = _byKey.GetValueOrDefault(key);
            job?.Touch();
            return job;
        }
    }

    /// <summary>Checks a request can be taken before its recording is received.</summary>
    public void CheckAdmission(JobRequest request)
    {
        lock (_gate)
        {
            CheckRoom();
            CheckModel(request);
        }
    }

    /// <summary>Called holding the lock.</summary>
    private void CheckRoom()
    {
        if (_stopping.IsCancellationRequested)
        {
            throw new WorkerException(503, "stopping", "The worker is shutting down. Try again once it's back.", retryable: true);
        }
        if (_jobs.Count >= _settings.MaxJobs)
        {
            throw new WorkerException(429, "busy", "The worker holds as many jobs as it takes. Try again shortly.", retryable: true);
        }
    }

    /// <summary>Adds a received recording as a job, or returns the job its idempotency key already started.</summary>
    /// <returns>The job, whether it is new, and its status as it was added, before a runner could take it.</returns>
    public (Job Job, bool Created, JobStatus Status) Add(JobRequest request, string input, string pcm, Probe probe, IDisposable reservation)
    {
        Job job;
        lock (_gate)
        {
            if (_byKey.TryGetValue(request.IdempotencyKey, out var existing))
            {
                return existing.Request.SameAs(request) ? (existing, false, existing.Status()) : throw IdempotencyConflict();
            }
            CheckRoom();
            CheckModel(request);
            // Armed before the job is registered, so a timer failure can't leave a job that never runs or expires.
            SetSweeping(true);
            job = new Job(request, input, pcm, probe, reservation);
            _jobs[job.Id] = job;
            _byKey[request.IdempotencyKey] = job;
        }
        var status = job.Status();
        _queue.Writer.TryWrite(job);
        _logger.LogInformation("Queued job {Job}: {Model}, {Duration} seconds", job.Id, _store.Catalog.Find(request.Model)?.Id, probe.Duration is { } d ? Math.Round(d) : "unknown");
        return (job, true, status);
    }

    internal static WorkerException IdempotencyConflict() =>
        new(409, "idempotency_conflict", "This Idempotency-Key started a job with other settings.");

    /// <summary>Cancels a job that hasn't finished, or forgets one that has.</summary>
    public (JobDeletion Outcome, Job? Job) Delete(string id)
    {
        lock (_gate)
        {
            if (!_jobs.TryGetValue(id, out var job))
            {
                return (JobDeletion.Missing, null);
            }
            if (job.IsFinished)
            {
                Forget(job);
                return (JobDeletion.Forgotten, job);
            }
            CancelJob(job);
            return (JobDeletion.Cancelling, job);
        }
    }

    public bool UsesModel(string id)
    {
        lock (_gate)
        {
            return _jobs.Values.Any(j => !j.IsFinished && j.Request.Model == id);
        }
    }

    /// <summary>Removes a model's file, unless a job is using it or waiting for it.</summary>
    public async Task RemoveModelAsync(string id)
    {
        lock (_gate)
        {
            if (_jobs.Values.Any(j => !j.IsFinished && j.Request.Model == id))
            {
                throw new WorkerException(409, "model_in_use", $"A transcription is using {id}. Remove it once the worker is idle.", retryable: true);
            }
            if (!_removing.Add(id))
            {
                throw new WorkerException(409, "model_removing", $"{id} is already being removed.", retryable: true);
            }
        }
        try
        {
            if (!await _host.UnloadIfIdleAsync(id))
            {
                throw new WorkerException(409, "model_in_use", $"A transcription is using {id}. Remove it once the worker is idle.", retryable: true);
            }
            _store.Remove(id);
        }
        finally
        {
            lock (_gate)
            {
                _removing.Remove(id);
            }
        }
    }

    private void CheckModel(JobRequest request)
    {
        var model = _store.Catalog.Find(request.Model)
            ?? throw new WorkerException(422, "model_unknown", $"There's no model called '{request.Model}' in this worker's catalog.");
        if (request.Translate && !model.Translate)
        {
            throw new WorkerException(422, "translate_unsupported", $"{model.Label} ({model.Id}) can't translate. Choose a model that can, or turn translation off.");
        }
        if (_removing.Contains(model.Id) || !_store.IsInstalled(model.Id))
        {
            throw new WorkerException(409, "model_not_installed", $"{model.Id} isn't installed on the transcription worker. An admin can download it from the connection's Models section.");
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

    internal async Task RunAsync(Job job)
    {
        var ct = job.Cancel.Token;
        var stopwatch = Stopwatch.StartNew();
        try
        {
            if (!job.MoveTo(JobStates.Decoding))
            {
                return;
            }
            ct.ThrowIfCancellationRequested();
            var limit = job.Request.MaxDuration is { } max && max < _settings.MaxDuration ? max : _settings.MaxDuration;
            var samples = await _decoder.DecodeAsync(job.Probe, job.Input, job.Pcm, limit, p => job.Progress = p * 0.1, ct);
            ScratchSpace.Delete(job.Input);
            job.Duration = Math.Round((double)samples / AudioDecoder.SampleRate, 3);
            job.Progress = 0.1;
            var model = job.Request.Model;
            EngineOutput output;
            if (samples == 0)
            {
                job.MoveTo(JobStates.Transcribing);
                output = new EngineOutput([], job.Request.Language);
            }
            else
            {
                var path = _store.PathOf(model)
                    ?? throw new WorkerException(409, "model_not_installed", $"{model} isn't installed on the transcription worker any more.");
                using var lease = await _host.AcquireAsync(model, path, ct);
                job.MoveTo(JobStates.Transcribing);
                using var mapped = new MappedSamples(job.Pcm);
                var options = new EngineOptions(job.Request.Language, job.Request.Translate, _settings.Threads);
                output = await lease.Model.TranscribeAsync(mapped.Memory, options, p => job.Progress = 0.1 + (0.9 * Math.Clamp(p, 0, 1)), ct);
            }
            ct.ThrowIfCancellationRequested();
            var result = BuildResult(output, job.Duration.Value, job.Request);
            job.Finish(JobStates.Completed, result);
            _logger.LogInformation("Transcribed job {Job}: {Seconds:0} seconds of audio with {Model} in {Elapsed:0.#} s, {Segments} segments",
                job.Id, job.Duration, model, stopwatch.Elapsed.TotalSeconds, result.Segments.Count);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            job.Finish(JobStates.Cancelled);
            _logger.LogInformation("Cancelled job {Job}", job.Id);
        }
        catch (WorkerException e)
        {
            job.Finish(JobStates.Failed, error: e.Detail);
            _logger.LogInformation("Job {Job} failed: {Code}", job.Id, e.Code);
        }
        catch (Exception e)
        {
            job.Finish(JobStates.Failed, error: new ErrorDetail("engine_failed", "The transcription engine failed.", true));
            _logger.LogError("Job {Job} failed: {Type}", job.Id, e.GetType().Name);
        }
        finally
        {
            job.Release();
            job.Cancel.Dispose();
        }
    }

    internal static TranscriptionResult BuildResult(EngineOutput output, double duration, JobRequest request)
    {
        var segments = output.Segments
            .Select(s => s with
            {
                Start = Math.Round(Math.Min(s.Start, duration), 3),
                End = Math.Round(Math.Min(Math.Max(s.End, s.Start), duration), 3),
                Words = s.Words?.Select(w => w with { Start = Math.Round(Math.Min(w.Start, duration), 3), End = Math.Round(Math.Min(Math.Max(w.End, w.Start), duration), 3) }).ToList(),
            })
            .ToList();
        var language = output.Language is { Length: > 0 } code && code != "auto" ? Languages.ToBcp47(code) : null;
        var confidences = segments.Where(s => s.Confidence is not null).Select(s => s.Confidence!.Value).ToList();
        return new TranscriptionResult(
            string.Join(' ', segments.Select(s => s.Text)),
            language,
            null,
            request.Translate ? "en" : language,
            duration,
            segments,
            confidences.Count > 0 ? Math.Round(confidences.Average(), 3) : null,
            Protocol.Engine,
            request.Model);
    }

    private void CancelJob(Job job)
    {
        if (job.MoveTo(JobStates.Cancelled, from: JobStates.Queued))
        {
            job.Release();
        }
        try
        {
            job.Cancel.Cancel();
        }
        catch (ObjectDisposedException)
        {
        }
    }

    /// <summary>Called holding the lock. Stops the sweep once the last job is gone, whether it expired or was deleted.</summary>
    private void Forget(Job job)
    {
        _jobs.Remove(job.Id);
        if (_byKey.GetValueOrDefault(job.Request.IdempotencyKey) == job)
        {
            _byKey.Remove(job.Request.IdempotencyKey);
        }
        SetSweeping(_jobs.Count > 0);
    }

    internal void Sweep()
    {
        var now = DateTime.UtcNow;
        List<Job> abandoned = [];
        lock (_gate)
        {
            foreach (var job in _jobs.Values.ToList())
            {
                if (job.IsFinished ? now - job.FinishedAt > _settings.ResultTtl : now - job.LastSeen > _settings.ResultTtl)
                {
                    if (!job.IsFinished)
                    {
                        abandoned.Add(job);
                    }
                    Forget(job);
                }
            }
        }
        foreach (var job in abandoned)
        {
            _logger.LogInformation("Cancelled job {Job}: nobody asked about it for {Minutes:0} minutes", job.Id, _settings.ResultTtl.TotalMinutes);
            CancelJob(job);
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
    }
}
