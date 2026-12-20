using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Avenvail.Api.Connections;
using Avenvail.Api.Data;
using Avenvail.Api.Files;
using Avenvail.Api.Jobs;
using Avenvail.Api.Processing;
using Avenvail.Api.Workflows;
using Avenvail.Plugins;
using Avenvail.Plugins.Capabilities;
using Avenvail.Plugins.Connections;
using Avenvail.Plugins.Workflows;

namespace Avenvail.Api.Media;

/// <summary>
/// Runs a step's encode on a media service, one call per step attempt: the first sends the file, later ones check on the job
/// until it finishes, and the last takes the result into the run's working files. Checking writes nothing; the step's own
/// wait records the progress. The job's files on the service are deleted by <see cref="MediaEncodeReleaseJob"/> once the
/// step's result is saved.
/// </summary>
public sealed class WorkflowMediaEncoding(
    AvenvailDbContext db,
    ConnectionService connections,
    ConnectionRegistry registry,
    ProcessorConnections processors,
    ILogger<WorkflowMediaEncoding> logger) : IWorkflowMediaEncoding
{
    /// <summary>How long a step waits before trying a full service again, when the service doesn't say.</summary>
    public static readonly TimeSpan BusyDelay = TimeSpan.FromSeconds(30);

    /// <summary>
    /// The most time saving a sent job's id, and deleting it when the run was cancelled meanwhile, may take; queueing a
    /// release when that delete fails gets as long again.
    /// </summary>
    public static TimeSpan CleanupTimeout { get; set; } = TimeSpan.FromSeconds(30);

    public static readonly TimeSpan MinCheckInterval = TimeSpan.FromSeconds(10);
    public static readonly TimeSpan MaxCheckInterval = TimeSpan.FromSeconds(60);

    private static readonly JsonSerializerOptions HashJson = new(JsonSerializerDefaults.Web);

    public Task<StepEncode> EncodeAsync(StepEncodeRequest request, IWorkflowContent content, CancellationToken ct) =>
        EncodeAsync(request, content as WorkflowContentStore ?? throw new InvalidOperationException("Encoding needs the run's own content store."), null, ct);

    /// <summary>
    /// The encode, with its result written into <paramref name="fill"/>, an item whose pending edits the job applies, instead
    /// of new content.
    /// </summary>
    internal async Task<StepEncode> EncodeAsync(StepEncodeRequest request, WorkflowContentStore working, Guid? fill, CancellationToken ct)
    {
        var input = await InputAsync(request, working, ct);
        var connection = await ConnectionAsync(request, ct);
        var hash = Hash(request.Recipe with { MaxOutputBytes = 0 }, input.Sha256, connection);
        await using var lease = await ClientAsync(connection, ct);
        var client = lease.Client;

        for (var lost = 0; ; lost++)
        {
            var job = await db.Set<MediaEncodeJob>()
                .Where(j => j.RunId == request.RunId && j.StepId == request.StepId)
                .OrderByDescending(j => j.Generation)
                .FirstOrDefaultAsync(ct);
            if (job is { ReleasedAt: null } && job.RecipeHash != hash)
            {
                job.State = MediaEncodeJobState.Superseded;
                job.FinishedAt ??= DateTime.UtcNow;
                await QueueReleaseAsync(db, job, DateTime.UtcNow, ct);
                await db.SaveChangesAsync(ct);
            }
            if (job is null || job.RecipeHash != hash || job.ReleasedAt is not null || job.State is MediaEncodeJobState.Failed or MediaEncodeJobState.Lost or MediaEncodeJobState.Superseded)
            {
                job = await StartAsync(request, working, input, connection, hash, client, (job?.Generation ?? 0) + 1, fill, ct);
            }

            MediaEncodeStatus? status;
            if (job.RemoteId is null)
            {
                status = await SubmitAsync(request, job, input, client, ct);
            }
            else
            {
                MediaMetrics.Checks.Add(1);
                status = await client.EncodeStatusAsync(job.RemoteId, ct);
            }
            if (status is null)
            {
                if (lost > 0)
                {
                    throw new NodeException("media_job_lost", "The media worker lost the encode again right after it was sent.", retryable: true);
                }
                await LostAsync(job, client, ct);
                continue;
            }
            if (await HandleAsync(request, working, input, job, status, client, fill, ct) is { } done)
            {
                return done;
            }
            if (lost > 0)
            {
                throw new NodeException("media_job_lost", "The media worker lost the encode again right after it was sent.", retryable: true);
            }
            await LostAsync(job, client, ct);
        }
    }

    private sealed record Input(OutboundFile File, long Size, string Sha256, LibraryInput? Library);

    private async Task<Input> InputAsync(StepEncodeRequest request, WorkflowContentStore working, CancellationToken ct)
    {
        if (request.Content is { } c)
        {
            var item = await working.GetAsync(c, ct);
            return new Input(new OutboundFile(item.Name, item.MimeType, item.Size, token => working.OpenReadAsync(c, token)), item.Size, item.Sha256, null);
        }
        var target = request.File ?? throw new NodeException("target_missing", "This step has no video to encode. Choose a file.");
        var file = await db.Files.AsNoTracking()
            .Where(f => f.Id == target.Id && f.OwnerId == request.OwnerId && f.State == FileState.Active)
            .Select(f => new { Name = f.DisplayName, f.MimeType, f.Size, Sha256 = f.Blob!.Sha256 })
            .SingleOrDefaultAsync(ct) ?? throw new NodeException("file_unavailable", "The file isn't available.");
        return new Input(new OutboundFile(file.Name, file.MimeType, file.Size, token => working.OpenFileAsync(target, token)), file.Size,
            file.Sha256 is { Length: > 0 } sha ? Convert.ToHexStringLower(sha) : target.Id.ToString("N"), new LibraryInput(target.Id, file.Size));
    }

    private async Task<Connection> ConnectionAsync(StepEncodeRequest request, CancellationToken ct)
    {
        if (request.Connection is { } chosen)
        {
            var connection = await db.Set<Connection>().AsNoTracking().SingleOrDefaultAsync(c => c.Id == chosen.Id && c.OwnerId == request.OwnerId, ct);
            return connection is not null && registry.Type(connection.TypeId) is { } type && ConnectionRegistry.Provides(type.Descriptor, MediaProcessing.CapabilityKey)
                ? connection
                : throw new NodeException("connection_unavailable", "The media connection is gone, or isn't a media connection.");
        }
        return await processors.FirstAsync(db, MediaProcessing.CapabilityKey, MediaProcessing.Encode, ct)
            ?? throw new NodeException("media_connection_missing", "There's no media connection that encodes. Add the Avenvail Media worker under Connections, or update it.");
    }

    internal static async Task<ConnectionClient<IMediaClient>> ClientAsync(ConnectionService connections, ConnectionRegistry registry, Connection connection, CancellationToken ct)
    {
        var resolved = await connections.ResolveAsync(connection, ct)
            ?? throw new NodeException("connection_unavailable", $"{connection.Name} can't be used: its type isn't installed or its settings are from a newer version.");
        var capability = registry.Capability(MediaProcessing.CapabilityKey) ?? throw new InvalidOperationException("media@1 isn't registered.");
        var owned = ConnectionClientLease.Create(connections, resolved, capability);
        return new ConnectionClient<IMediaClient>((IMediaClient)owned.Client, owned);
    }

    private Task<ConnectionClient<IMediaClient>> ClientAsync(Connection connection, CancellationToken ct) => ClientAsync(connections, registry, connection, ct);

    private static string Hash(MediaEncodeRecipe recipe, string inputSha256, Connection connection)
    {
        var text = $"{JsonSerializer.Serialize(recipe, HashJson)}\n{inputSha256}\n{connection.Id:N}\n{connection.Revision}";
        return Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(text)));
    }

    /// <summary>
    /// Starts a new generation once the service has room for it. The largest result is fixed now: what the run can still hold,
    /// counting a library input as loaded, within the most a connection may download. Counting the connection's jobs and
    /// adding this one share a write transaction, so two steps can't both take the last place; the service is asked first.
    /// </summary>
    private async Task<MediaEncodeJob> StartAsync(StepEncodeRequest request, WorkflowContentStore working, Input input, Connection connection, string hash,
        IMediaClient client, int generation, Guid? fill, CancellationToken ct)
    {
        var encoder = await client.EncoderAsync(ct);
        var allowance = await working.AllowanceAsync(input.Library, newItem: fill is null, ct);
        var max = Math.Min(Math.Min(request.Recipe.MaxOutputBytes, allowance), AvenvailMediaLimits.MaxEncodeBytes);
        if (encoder.MaxOutputBytes > 0)
        {
            max = Math.Min(max, encoder.MaxOutputBytes);
        }
        var job = new MediaEncodeJob
        {
            RunId = request.RunId,
            StepId = request.StepId,
            WorkingItemId = fill,
            OwnerId = request.OwnerId,
            ConnectionId = connection.Id,
            Generation = generation,
            IdempotencyKey = $"{request.RunId:N}:{request.StepId}:g{generation}",
            RecipeHash = hash,
            MaxOutputBytes = max,
            WorkerInstanceId = encoder.InstanceId,
        };
        await using (var tx = await db.Database.BeginTransactionAsync(ct))
        {
            var held = await db.Set<MediaEncodeJob>().CountAsync(j => j.ConnectionId == connection.Id && j.ReleasedAt == null && j.State != MediaEncodeJobState.Lost, ct);
            if (held >= encoder.MaxJobs)
            {
                throw Busy("The media worker has as many encodes as it takes. This one starts when one finishes.", null);
            }
            db.Add(job);
            await db.SaveChangesAsync(ct);
            await tx.CommitAsync(ct);
        }
        return job;
    }

    /// <summary>Sends the file, or finds the job a crashed attempt already sent with the same key.</summary>
    private async Task<MediaEncodeStatus> SubmitAsync(StepEncodeRequest request, MediaEncodeJob job, Input input, IMediaClient client, CancellationToken ct)
    {
        var status = await client.FindEncodeAsync(job.IdempotencyKey, ct);
        if (status is null)
        {
            var started = Stopwatch.GetTimestamp();
            try
            {
                status = await client.SubmitEncodeAsync(input.File, request.Recipe with { MaxOutputBytes = job.MaxOutputBytes }, job.IdempotencyKey, ct);
            }
            catch (NodeException e) when (e.Code is "media_busy" or "media_stopping" or "media_scratch_full")
            {
                job.State = MediaEncodeJobState.Failed;
                job.FinishedAt = job.ReleasedAt = DateTime.UtcNow;
                await db.SaveChangesAsync(ct);
                throw Busy(e.Message, e.RetryAfter);
            }
            catch (NodeException e) when (!e.Retryable)
            {
                job.State = MediaEncodeJobState.Failed;
                job.FinishedAt = job.ReleasedAt = DateTime.UtcNow;
                await db.SaveChangesAsync(ct);
                throw;
            }
            MediaMetrics.Submit.Record(Stopwatch.GetElapsedTime(started).TotalMilliseconds);
        }
        using var cleanup = new CancellationTokenSource(CleanupTimeout);
        job.RemoteId = status.Id;
        job.State = MediaEncodeJobState.Running;
        await db.SaveChangesAsync(cleanup.Token);
        await db.Entry(job).ReloadAsync(cleanup.Token);
        var canceled = await db.WorkflowRuns.AnyAsync(r => r.Id == job.RunId && r.CancelRequestedAt != null, cleanup.Token);
        if (canceled || job.ReleasedAt is not null)
        {
            await DeleteCanceledAsync(job, client, cleanup.Token);
            throw canceled ? new RunCanceledException() : new NodeException("media_job_lost", "The encode was released while it was being sent.", retryable: true);
        }
        return status;
    }

    /// <summary>
    /// The run was cancelled, or its release already looked for the job, while it was being sent: deletes it now. When that
    /// fails, a release is queued to try again.
    /// </summary>
    private async Task DeleteCanceledAsync(MediaEncodeJob job, IMediaClient client, CancellationToken ct)
    {
        var deleted = false;
        try
        {
            await client.DeleteEncodeAsync(job.RemoteId!, ct);
            deleted = true;
        }
        catch (Exception e) when (e is NodeException or OperationCanceledException)
        {
            logger.LogWarning("Couldn't delete the encode of cancelled run {RunId} at once; a release tries again", job.RunId);
        }
        using var save = new CancellationTokenSource(CleanupTimeout);
        if (deleted)
        {
            job.ReleasedAt = DateTime.UtcNow;
            MediaMetrics.Released.Add(1);
        }
        else
        {
            job.ReleasedAt = null;
            await QueueReleaseAsync(db, job, DateTime.UtcNow, save.Token);
        }
        await db.SaveChangesAsync(save.Token);
    }

    /// <summary>The service no longer has the job: it restarted, or kept the job past its retention. Nothing is left to delete there.</summary>
    private async Task LostAsync(MediaEncodeJob job, IMediaClient client, CancellationToken ct)
    {
        var instance = (await client.EncoderAsync(ct)).InstanceId;
        logger.LogWarning("The media worker {Reason} the encode for step {StepId} of run {RunId}; encoding it again",
            instance == job.WorkerInstanceId ? "no longer has" : "restarted and lost", job.StepId, job.RunId);
        MediaMetrics.Lost.Add(1);
        job.State = MediaEncodeJobState.Lost;
        job.FinishedAt = job.ReleasedAt = DateTime.UtcNow;
        await db.SaveChangesAsync(ct);
    }

    /// <summary>What the finished or failed job means for the step, or null when the service lost the result before it was taken.</summary>
    private async Task<StepEncode?> HandleAsync(StepEncodeRequest request, WorkflowContentStore working, Input input, MediaEncodeJob job, MediaEncodeStatus status,
        IMediaClient client, Guid? fill, CancellationToken ct)
    {
        if (!status.IsFinished)
        {
            var message = status.State switch
            {
                MediaEncodeStates.Queued => "Waiting for its turn on the media worker.",
                MediaEncodeStates.Probing => "Reading the video.",
                MediaEncodeStates.Waiting => "Waiting for another encode on the media worker to finish, to have the memory this one needs.",
                _ => "Encoding.",
            };
            throw new RetryLaterException("media_encoding", message, DateTime.UtcNow + CheckInterval(status.Progress, DateTime.UtcNow - job.CreatedAt))
            {
                Progress = status.Progress,
            };
        }
        if (status.PeakMemoryBytes is { } peak && job.State == MediaEncodeJobState.Running)
        {
            MediaMetrics.PeakMemory.Record(peak);
        }
        if (status.State != MediaEncodeStates.Completed)
        {
            job.State = MediaEncodeJobState.Failed;
            job.FinishedAt ??= DateTime.UtcNow;
            await QueueReleaseAsync(db, job, DateTime.UtcNow, ct);
            await db.SaveChangesAsync(ct);
            throw status.State == MediaEncodeStates.Cancelled
                ? new NodeException("media_cancelled", "The encode was cancelled on the media worker.", retryable: true)
                : new NodeException(status.ErrorCode is { } code ? code.StartsWith("media_", StringComparison.Ordinal) ? code : "media_" + code : "media_failed",
                    status.ErrorMessage ?? "The media worker couldn't encode the file.", status.ErrorRetryable);
        }
        if (!status.Skipped && status.Output is null)
        {
            job.State = MediaEncodeJobState.Failed;
            job.FinishedAt ??= DateTime.UtcNow;
            await QueueReleaseAsync(db, job, DateTime.UtcNow, ct);
            await db.SaveChangesAsync(ct);
            throw new NodeException("media_result_missing", "The media worker said the encode finished, but sent no result and didn't skip it.");
        }
        if (job.State != MediaEncodeJobState.Finished)
        {
            job.State = MediaEncodeJobState.Finished;
            job.FinishedAt = DateTime.UtcNow;
        }
        await QueueReleaseAsync(db, job, DateTime.UtcNow + MediaEncodeReleaseJob.AfterStep, ct);
        await db.SaveChangesAsync(ct);
        if (status.Skipped)
        {
            return new StepEncode(true, status.SkipReason, null, status.Goal, status.RequiredEdits, status.InputBytes, null, null, null, null);
        }
        var started = Stopwatch.GetTimestamp();
        MediaEncodeOutput? output = null;
        var described = status.Output!;
        var name = request.Name ?? OutputName(input.File.Name, request.Recipe.Container);
        async Task Write(Stream stream, CancellationToken token)
        {
            output = await client.EncodeResultAsync(job.RemoteId!, stream, job.MaxOutputBytes, token);
            if (stream.Position != described.Bytes)
            {
                throw new NodeException("media_result_incomplete",
                    $"The media worker sent {stream.Position:N0} bytes of a {described.Bytes:N0}-byte result. Its result is kept, so the step takes it again.", retryable: true);
            }
        }
        WorkflowContent result;
        try
        {
            result = fill is { } item
                ? await working.FillAsync(item, name, Write, input.Library, ct)
                : await working.CreateAsync(name, Write, input.Library, ct);
        }
        catch (NodeException e) when (e.Code == "media_job_not_found")
        {
            return null;
        }
        MediaMetrics.Result.Record(Stopwatch.GetElapsedTime(started).TotalMilliseconds);
        return new StepEncode(false, null, new ContentRef(result.Id), status.Goal, status.RequiredEdits, status.InputBytes, result.Size,
            output?.Width ?? described.Width, output?.Height ?? described.Height, output?.Duration ?? described.Duration);
    }

    /// <summary>The input's name with the container's extension, such as <c>IMG_0042.mp4</c> for <c>IMG_0042.MOV</c>.</summary>
    public static string OutputName(string input, string container)
    {
        var stem = Path.GetFileNameWithoutExtension(input);
        return $"{(stem.Length > 0 ? stem : "video")}.{container}";
    }

    /// <summary>A quarter of the time the encode still needs, judged from its progress so far, from 10 to 60 seconds.</summary>
    public static TimeSpan CheckInterval(double? progress, TimeSpan elapsed)
    {
        if (progress is not (> 0.01 and < 1) || elapsed <= TimeSpan.Zero)
        {
            return MinCheckInterval;
        }
        var left = elapsed * ((1 - progress.Value) / progress.Value);
        var interval = left / 4;
        return interval < MinCheckInterval ? MinCheckInterval : interval > MaxCheckInterval ? MaxCheckInterval : interval;
    }

    private static RetryLaterException Busy(string message, TimeSpan? after) =>
        new("media_busy", message, DateTime.UtcNow + (after is { } a && a > TimeSpan.Zero && a < TimeSpan.FromMinutes(10) ? a : BusyDelay));

    /// <summary>
    /// Queues the deletion of the job's files on the service, in the caller's save. For a finished job it waits for the step's
    /// result to be saved; failed, lost and superseded jobs go at once. A job sent without its id being saved is still
    /// queued: the release finds it by its idempotency key.
    /// </summary>
    internal static async Task QueueReleaseAsync(AvenvailDbContext db, MediaEncodeJob job, DateTime due, CancellationToken ct)
    {
        if (job.ReleasedAt is not null)
        {
            return;
        }
        if (job.RemoteId is null && job.State is MediaEncodeJobState.Failed or MediaEncodeJobState.Lost)
        {
            job.ReleasedAt = DateTime.UtcNow;
            return;
        }
        var key = MediaEncodeReleaseJob.Key(job.Id);
        Queue(db, job, due, await db.Jobs.Where(j => j.DedupKey == key && (j.State == JobState.Queued || j.State == JobState.Running)).FirstOrDefaultAsync(ct));
    }

    /// <summary>Queues the deletion of every job an ended run still holds, in the caller's save.</summary>
    internal static void QueueRunRelease(AvenvailDbContext db, Guid runId)
    {
        var now = DateTime.UtcNow;
        foreach (var job in db.Set<MediaEncodeJob>().Where(j => j.RunId == runId && j.ReleasedAt == null).ToList())
        {
            if (job.RemoteId is null && job.State is MediaEncodeJobState.Failed or MediaEncodeJobState.Lost)
            {
                job.ReleasedAt = now;
                continue;
            }
            var key = MediaEncodeReleaseJob.Key(job.Id);
            Queue(db, job, now, db.Jobs.Where(j => j.DedupKey == key && (j.State == JobState.Queued || j.State == JobState.Running)).FirstOrDefault());
        }
    }

    /// <summary>Adds the release, or brings one already queued forward. One added earlier in the same save counts as queued.</summary>
    private static void Queue(AvenvailDbContext db, MediaEncodeJob job, DateTime due, Job? existing)
    {
        var key = MediaEncodeReleaseJob.Key(job.Id);
        existing ??= db.Jobs.Local.FirstOrDefault(j => j.DedupKey == key && j.State is JobState.Queued or JobState.Running);
        if (existing is null)
        {
            db.Jobs.Add(new Job
            {
                Type = MediaEncodeReleaseJob.Type,
                Payload = JsonSerializer.Serialize(new MediaEncodeReleaseJob.Payload(job.Id)),
                DedupKey = key,
                MaxAttempts = MediaEncodeReleaseJob.MaxAttempts,
                DueAt = due,
            });
        }
        else if (existing.State == JobState.Queued && existing.DueAt > due)
        {
            existing.DueAt = due;
        }
    }

    /// <summary>
    /// Queues the deletion of what a step that failed for good still holds on the service, in the caller's transaction: its
    /// own encode, and an encode applying edits for it whose item didn't get its bytes, which is given up unless a step of
    /// the run that hasn't finished reads the edit step that made the item (<paramref name="stillRead"/>): that step reuses
    /// the encode, and the run's end releases it otherwise. Without this, a step whose status checks kept failing would
    /// hold its place on the worker while the run goes on along its error route.
    /// </summary>
    internal static async Task ReleaseFailedStepAsync(AvenvailDbContext db, Guid runId, string stepId, IReadOnlyCollection<string> stillRead, CancellationToken ct)
    {
        var held = await db.Set<MediaEncodeJob>()
            .Where(j => j.RunId == runId && j.ReleasedAt == null
                && (j.StepId == stepId || (j.StepId.StartsWith(WorkflowMediaEdits.StepKeyPrefix)
                    && (j.State != MediaEncodeJobState.Finished || db.WorkingItems.Any(i => i.Id == j.WorkingItemId && i.AppliedAt == null))
                    && !db.WorkingItems.Any(i => i.Id == j.WorkingItemId && i.StepId != null && stillRead.Contains(i.StepId)))))
            .ToListAsync(ct);
        foreach (var job in held)
        {
            if (job.StepId != stepId)
            {
                job.State = MediaEncodeJobState.Superseded;
                job.FinishedAt ??= DateTime.UtcNow;
            }
            await QueueReleaseAsync(db, job, DateTime.UtcNow, ct);
        }
    }

    /// <summary>Queues the deletion of every job a cancelled run still holds, in the caller's transaction.</summary>
    internal static async Task ReleaseRunAsync(AvenvailDbContext db, Guid runId, CancellationToken ct)
    {
        var held = await db.Set<MediaEncodeJob>().Where(j => j.RunId == runId && j.ReleasedAt == null).ToListAsync(ct);
        foreach (var job in held)
        {
            await QueueReleaseAsync(db, job, DateTime.UtcNow, ct);
        }
        if (held.Count > 0)
        {
            await db.SaveChangesAsync(ct);
        }
    }
}

/// <summary>A connection's client and what it owns, disposed together.</summary>
public sealed record ConnectionClient<TClient>(TClient Client, ConnectionClientLease Owned) : IAsyncDisposable
{
    public ValueTask DisposeAsync() => Owned.DisposeAsync();
}

internal static class AvenvailMediaLimits
{
    /// <summary>The most a connection may download (<see cref="ConnectionRegistry"/>), so the most an encode may make.</summary>
    public const long MaxEncodeBytes = 4L * 1024 * 1024 * 1024;
}
