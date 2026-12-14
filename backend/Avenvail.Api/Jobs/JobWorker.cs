using Microsoft.Extensions.Options;
using Avenvail.Api.Configuration;

namespace Avenvail.Api.Jobs;

/// <summary>
/// Runs <see cref="JobOptions.Workers"/> job loops, <see cref="JobOptions.LongWorkers"/> loops for long jobs only, and one loop
/// that dispatches outbox events and schedules recurring jobs.
/// </summary>
public sealed class JobWorker(JobRunner runner, JobSignal signal, IOptions<AvenvailOptions> options, ILogger<JobWorker> logger) : BackgroundService
{
    /// <summary>
    /// Longest an idle loop sleeps. Work queued in this process wakes it sooner; this bounds how long a job whose lease
    /// expired, or one queued without a wake, waits.
    /// </summary>
    internal static readonly TimeSpan MaxIdle = TimeSpan.FromSeconds(60);

    /// <summary>Recurring jobs are scheduled again when one finishes; this is the fallback for one that was removed.</summary>
    private static readonly TimeSpan ScheduleInterval = TimeSpan.FromMinutes(5);

    /// <summary>How long a loop waits after its database work failed, so a failing database isn't retried in a tight loop.</summary>
    internal static readonly TimeSpan ErrorDelay = TimeSpan.FromSeconds(5);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var jobs = options.Value.Jobs;
        if (jobs.Workers == 0)
        {
            return;
        }
        // Lets startup finish before the first database work.
        await Task.Yield();
        try
        {
            await runner.RecoverAsync(stoppingToken);
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
            return;
        }

        using var abort = new CancellationTokenSource();
        var loops = Enumerable.Range(0, jobs.Workers)
            .Select(i => WorkAsync($"{Environment.MachineName}/{Environment.ProcessId}/{i}", JobLane.Standard, stoppingToken, abort.Token))
            .Concat(Enumerable.Range(0, jobs.LongWorkers)
                .Select(i => WorkAsync($"{Environment.MachineName}/{Environment.ProcessId}/long-{i}", JobLane.Long, stoppingToken, abort.Token)))
            .Append(DispatchAsync(stoppingToken))
            .ToList();
        try
        {
            await Task.Delay(Timeout.Infinite, stoppingToken);
        }
        catch (OperationCanceledException)
        {
        }
        abort.CancelAfter(jobs.ShutdownGrace);
        await Task.WhenAll(loops);
    }

    private async Task WorkAsync(string worker, JobLane lane, CancellationToken stopping, CancellationToken abort)
    {
        while (!stopping.IsCancellationRequested)
        {
            using var wake = signal.Wait(lane);
            ClaimedJob? job = null;
            DateTime? nextDue = null;
            try
            {
                job = await runner.ClaimAsync(worker, CancellationToken.None, lane);
                if (job is null)
                {
                    nextDue = await runner.NextDueAsync(lane, CancellationToken.None);
                }
            }
            catch (Exception e)
            {
                logger.LogError(e, "Claiming a job failed");
                nextDue = DateTime.UtcNow + ErrorDelay;
            }
            if (job is not null)
            {
                wake.Pass();
                try
                {
                    await runner.RunAsync(job, abort);
                }
                catch (Exception e)
                {
                    logger.LogError(e, "Recording the result of job {JobId} ({Type}) failed", job.Id, job.Type);
                }
                continue;
            }
            if (!await WaitAsync(wake.Task, Until(nextDue), stopping))
            {
                return;
            }
        }
    }

    private static TimeSpan Until(DateTime? due)
    {
        if (due is not { } at)
        {
            return MaxIdle;
        }
        var wait = at - DateTime.UtcNow;
        return wait <= TimeSpan.Zero ? TimeSpan.Zero : wait < MaxIdle ? wait : MaxIdle;
    }

    private async Task DispatchAsync(CancellationToken stopping)
    {
        var nextSchedule = DateTime.MinValue;
        while (!stopping.IsCancellationRequested)
        {
            using var wake = signal.WaitForDispatch();
            try
            {
                while (await runner.DispatchOutboxAsync(stopping) == JobRunner.DispatchBatchSize)
                {
                }
                if (DateTime.UtcNow >= nextSchedule)
                {
                    await runner.ScheduleRecurringAsync(stopping);
                    nextSchedule = DateTime.UtcNow + ScheduleInterval;
                }
            }
            catch (OperationCanceledException) when (stopping.IsCancellationRequested)
            {
                return;
            }
            catch (Exception e)
            {
                logger.LogError(e, "Dispatching events or scheduling jobs failed");
                try
                {
                    await Task.Delay(ErrorDelay, stopping);
                }
                catch (OperationCanceledException)
                {
                    return;
                }
                continue;
            }
            var untilSchedule = nextSchedule - DateTime.UtcNow;
            if (!await WaitAsync(wake.Task, untilSchedule < MaxIdle ? untilSchedule : MaxIdle, stopping))
            {
                return;
            }
        }
    }

    private static async Task<bool> WaitAsync(Task wake, TimeSpan timeout, CancellationToken stopping)
    {
        if (timeout <= TimeSpan.Zero)
        {
            return !stopping.IsCancellationRequested;
        }
        try
        {
            await wake.WaitAsync(timeout, stopping);
        }
        catch (TimeoutException)
        {
        }
        catch (OperationCanceledException)
        {
            return false;
        }
        return true;
    }
}
