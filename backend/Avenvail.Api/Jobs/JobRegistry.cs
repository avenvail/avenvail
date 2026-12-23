using Microsoft.Extensions.DependencyInjection.Extensions;
using Avenvail.Api.Processing;
using Avenvail.Plugins;

namespace Avenvail.Api.Jobs;

/// <param name="Long">Runs only in the long-job workers, so it can't hold the slots other jobs need for hours.</param>
public sealed record JobType(string Name, Type Handler, int MaxAttempts, TimeSpan Timeout, bool Long = false);

/// <summary>Which jobs a worker loop claims.</summary>
public enum JobLane
{
    /// <summary>Every job; tests run jobs this way.</summary>
    Any,
    /// <summary>Every job but long ones.</summary>
    Standard,
    /// <summary>Only long jobs.</summary>
    Long,
}

/// <summary>
/// Turns each outbox event of <paramref name="EventType"/> into a <paramref name="JobType"/> job carrying the event payload,
/// or with <paramref name="Envelope"/>, <c>{ eventId, eventType, payload }</c>. A <paramref name="Filter"/>
/// (an <see cref="IOutboxFilter"/> resolved per dispatch) can skip events nobody listens for.
/// </summary>
public sealed record OutboxSubscription(string EventType, string JobType, bool Envelope = false, Type? Filter = null);

public interface IOutboxFilter
{
    Task<bool> WantsAsync(string eventType, string payload, CancellationToken ct);
}

/// <summary>A job run on a schedule. A <paramref name="Condition"/> (an <see cref="IRecurringCondition"/>) can keep it from being scheduled or listed.</summary>
public sealed record RecurringJob(string JobType, TimeSpan Interval, Type? Condition = null)
{
    public async Task<bool> IsActiveAsync(IServiceProvider services, CancellationToken ct) =>
        Condition is null || await ((IRecurringCondition)services.GetRequiredService(Condition)).IsActiveAsync(ct);
}

public interface IRecurringCondition
{
    Task<bool> IsActiveAsync(CancellationToken ct);
}

/// <summary>Every job type, event subscription and schedule, including one job type per file processor.</summary>
public sealed class JobRegistry(
    IEnumerable<JobType> types,
    IEnumerable<OutboxSubscription> subscriptions,
    IEnumerable<RecurringJob> recurring,
    IEnumerable<IFileProcessor> processors)
{
    private readonly Dictionary<string, JobType> _types = types
        .Concat(processors.Select(p => p.Info.Timeout is { } timeout && timeout > FileProcessorJob.Timeout
            ? new JobType(FileProcessorJob.TypeFor(p.Id), typeof(FileProcessorJob), FileProcessorJob.MaxAttempts, timeout, Long: true)
            : new JobType(FileProcessorJob.TypeFor(p.Id), typeof(FileProcessorJob), FileProcessorJob.MaxAttempts, FileProcessorJob.Timeout)))
        .ToDictionary(t => t.Name);

    private string[]? _long;

    /// <summary>The names of the job types that run only in the long-job workers.</summary>
    public string[] LongTypes => _long ??= [.. _types.Values.Where(t => t.Long).Select(t => t.Name)];

    public IReadOnlyList<OutboxSubscription> Subscriptions { get; } = [.. subscriptions];

    public IReadOnlyList<RecurringJob> Recurring { get; } = [.. recurring.Where(r => r.Interval > TimeSpan.Zero)];

    public JobRegistry Validate()
    {
        foreach (var name in Subscriptions.Select(s => s.JobType).Concat(Recurring.Select(r => r.JobType)))
        {
            Get(name);
        }
        return this;
    }

    public JobType? Find(string name) => _types.GetValueOrDefault(name);

    public JobType Get(string name) => Find(name) ?? throw new InvalidOperationException($"Unknown job type '{name}'.");
}

public static class JobServiceCollectionExtensions
{
    public static IServiceCollection AddJob<THandler>(this IServiceCollection services, string name, int maxAttempts = 5, TimeSpan? timeout = null, bool longRunning = false)
        where THandler : class, IJobHandler
    {
        services.TryAddScoped<THandler>();
        services.AddSingleton(new JobType(name, typeof(THandler), maxAttempts, timeout ?? TimeSpan.FromMinutes(10), longRunning));
        return services;
    }

    public static IServiceCollection AddOutboxSubscription(this IServiceCollection services, string eventType, string jobType, bool envelope = false, Type? filter = null) =>
        services.AddSingleton(new OutboxSubscription(eventType, jobType, envelope, filter));

    public static IServiceCollection AddRecurringJob(this IServiceCollection services, string jobType, TimeSpan interval, Type? condition = null) =>
        services.AddSingleton(new RecurringJob(jobType, interval, condition));
}
