using Microsoft.Extensions.Options;
using Avenvail.Api.Configuration;

namespace Avenvail.Api.Jobs;

/// <summary>
/// Runs <see cref="JobOptions.Workers"/> job loops, <see cref="JobOptions.LongWorkers"/> loops for long jobs only, and one loop
/// that dispatches outbox events and schedules recurring jobs.
/// </summary>
public sealed class JobWorker(JobRunner runner, JobSignal signal, IOptions<AvenvailOptions> options, ILogger<JobWorker> logger) : BackgroundService
{
    private static readonly TimeSpan PollInterval = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan ScheduleInterval = TimeSpan.FromSeconds(30);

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
            var wake = signal.Next;
            ClaimedJob? job = null;
            try
            {
                job = await runner.ClaimAsync(worker, CancellationToken.None, lane);
            }
            catch (Exception e)
            {
                logger.LogError(e, "Claiming a job failed");
            }
            if (job is not null)
            {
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
            if (!await WaitAsync(wake, stopping))
            {
                return;
            }
        }
    }

    private async Task DispatchAsync(CancellationToken stopping)
    {
        var nextSchedule = DateTime.MinValue;
        while (!stopping.IsCancellationRequested)
        {
            var wake = signal.Next;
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
            }
            if (!await WaitAsync(wake, stopping))
            {
                return;
            }
        }
    }

    private static async Task<bool> WaitAsync(Task wake, CancellationToken stopping)
    {
        try
        {
            await wake.WaitAsync(PollInterval, stopping);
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
