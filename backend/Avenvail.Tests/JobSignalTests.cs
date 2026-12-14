using Microsoft.Extensions.DependencyInjection;
using Avenvail.Api.Data;
using Avenvail.Api.Jobs;
using Avenvail.Plugins;

namespace Avenvail.Tests;

public sealed class JobSignalTests : IDisposable
{
    private readonly AvenvailFactory _factory = new()
    {
        ExtraServices = s => s.AddSingleton(new Probe())
            .AddJob<ProbeJob>(ProbeJob.Type)
            .AddScoped<LongProbeJob>()
            .AddSingleton(new JobType(LongProbeJob.Type, typeof(LongProbeJob), 3, TimeSpan.FromMinutes(1), Long: true)),
    };

    public void Dispose() => _factory.Dispose();

    [Fact]
    public void A_notify_for_one_job_wakes_one_waiter()
    {
        var signal = new JobSignal();
        using var first = signal.Wait(JobLane.Standard);
        using var second = signal.Wait(JobLane.Standard);

        signal.Notify(1, 0, false);

        Assert.True(first.Task.IsCompleted);
        Assert.False(second.Task.IsCompleted);
    }

    [Fact]
    public void Lanes_and_the_dispatcher_wake_separately()
    {
        var signal = new JobSignal();
        using var standard = signal.Wait(JobLane.Standard);
        using var @long = signal.Wait(JobLane.Long);
        using var dispatch = signal.WaitForDispatch();

        signal.Notify(0, 1, false);

        Assert.False(standard.Task.IsCompleted);
        Assert.True(@long.Task.IsCompleted);
        Assert.False(dispatch.Task.IsCompleted);
    }

    [Fact]
    public void A_waiter_that_found_work_itself_passes_its_wake_on()
    {
        var signal = new JobSignal();
        var busy = signal.Wait(JobLane.Standard);
        using var idle = signal.Wait(JobLane.Standard);

        signal.Notify(1, 0, false);
        busy.Pass();

        Assert.True(idle.Task.IsCompleted);
    }

    [Fact]
    public void A_waiter_that_found_work_before_any_wake_takes_none()
    {
        var signal = new JobSignal();
        var busy = signal.Wait(JobLane.Standard);
        using var idle = signal.Wait(JobLane.Standard);

        busy.Pass();
        signal.Notify(1, 0, false);

        Assert.False(busy.Task.IsCompleted);
        Assert.True(idle.Task.IsCompleted);
    }

    [Fact]
    public async Task A_wake_racing_a_waiter_that_found_work_always_reaches_another_waiter()
    {
        var signal = new JobSignal();
        for (var i = 0; i < 2000; i++)
        {
            var busy = signal.Wait(JobLane.Standard);
            using var idle = signal.Wait(JobLane.Standard);
            using var start = new Barrier(2);

            await Task.WhenAll(
                Task.Run(() => { start.SignalAndWait(); signal.Notify(1, 0, false); }),
                Task.Run(() => { start.SignalAndWait(); busy.Pass(); }));

            Assert.True(idle.Task.IsCompleted, $"iteration {i}");
        }
    }

    [Fact]
    public async Task Saving_jobs_wakes_one_worker_per_job_in_its_lane()
    {
        var signal = _factory.Services.GetRequiredService<JobSignal>();
        var standard = Enumerable.Range(0, 3).Select(_ => signal.Wait(JobLane.Standard)).ToList();
        using var @long = signal.Wait(JobLane.Long);
        using var dispatch = signal.WaitForDispatch();

        using (var scope = _factory.Services.CreateScope())
        {
            var queue = scope.ServiceProvider.GetRequiredService<JobQueue>();
            queue.Add(ProbeJob.Type);
            queue.Add(ProbeJob.Type);
            await scope.ServiceProvider.GetRequiredService<AvenvailDbContext>().SaveChangesAsync();
        }

        Assert.Equal([true, true, false], standard.Select(w => w.Task.IsCompleted));
        Assert.False(@long.Task.IsCompleted);
        Assert.False(dispatch.Task.IsCompleted);
        standard.ForEach(w => w.Dispose());
    }

    [Fact]
    public async Task Jobs_saved_in_a_transaction_wake_workers_only_once_it_commits()
    {
        var signal = _factory.Services.GetRequiredService<JobSignal>();
        using var @long = signal.Wait(JobLane.Long);
        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AvenvailDbContext>();

        await using (var tx = await db.Database.BeginTransactionAsync())
        {
            scope.ServiceProvider.GetRequiredService<JobQueue>().Add(LongProbeJob.Type);
            await db.SaveChangesAsync();
            Assert.False(@long.Task.IsCompleted);
            await tx.CommitAsync();
        }

        Assert.True(@long.Task.IsCompleted);
    }

    [Fact]
    public async Task Moving_a_queued_job_due_date_wakes_a_worker()
    {
        Guid id;
        using (var scope = _factory.Services.CreateScope())
        {
            id = (await scope.ServiceProvider.GetRequiredService<JobQueue>().EnqueueAsync(ProbeJob.Type, dueAt: DateTime.UtcNow.AddHours(1))).Id;
        }
        var signal = _factory.Services.GetRequiredService<JobSignal>();
        using var standard = signal.Wait(JobLane.Standard);

        using (var scope = _factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AvenvailDbContext>();
            (await db.Jobs.FindAsync(id))!.DueAt = DateTime.UtcNow;
            await db.SaveChangesAsync();
        }

        Assert.True(standard.Task.IsCompleted);
    }

    [Fact]
    public async Task Outbox_events_wake_the_dispatcher()
    {
        var signal = _factory.Services.GetRequiredService<JobSignal>();
        using var dispatch = signal.WaitForDispatch();
        using var standard = signal.Wait(JobLane.Standard);

        using (var scope = _factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AvenvailDbContext>();
            db.OutboxEvents.Add(new OutboxEvent { Type = "test.event", Payload = "{}" });
            await db.SaveChangesAsync();
        }

        Assert.True(dispatch.Task.IsCompleted);
        Assert.False(standard.Task.IsCompleted);
    }
}

public sealed class LongProbeJob : IJobHandler
{
    public const string Type = "test-long-probe";

    public Task RunAsync(JobContext job, CancellationToken ct) => Task.CompletedTask;
}
