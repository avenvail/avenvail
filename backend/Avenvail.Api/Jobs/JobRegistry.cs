using Microsoft.Extensions.DependencyInjection.Extensions;
using Avenvail.Api.Processing;
using Avenvail.Plugins;

namespace Avenvail.Api.Jobs;

public sealed record JobType(string Name, Type Handler, int MaxAttempts, TimeSpan Timeout);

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

public sealed record RecurringJob(string JobType, TimeSpan Interval);

/// <summary>Every job type, event subscription and schedule, including one job type per file processor.</summary>
public sealed class JobRegistry(
    IEnumerable<JobType> types,
    IEnumerable<OutboxSubscription> subscriptions,
    IEnumerable<RecurringJob> recurring,
    IEnumerable<IFileProcessor> processors)
{
    private readonly Dictionary<string, JobType> _types = types
        .Concat(processors.Select(p => new JobType(FileProcessorJob.TypeFor(p.Id), typeof(FileProcessorJob), FileProcessorJob.MaxAttempts, p.Info.Timeout ?? FileProcessorJob.Timeout)))
        .ToDictionary(t => t.Name);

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
    public static IServiceCollection AddJob<THandler>(this IServiceCollection services, string name, int maxAttempts = 5, TimeSpan? timeout = null)
        where THandler : class, IJobHandler
    {
        services.TryAddScoped<THandler>();
        services.AddSingleton(new JobType(name, typeof(THandler), maxAttempts, timeout ?? TimeSpan.FromMinutes(10)));
        return services;
    }

    public static IServiceCollection AddOutboxSubscription(this IServiceCollection services, string eventType, string jobType, bool envelope = false, Type? filter = null) =>
        services.AddSingleton(new OutboxSubscription(eventType, jobType, envelope, filter));

    public static IServiceCollection AddRecurringJob(this IServiceCollection services, string jobType, TimeSpan interval) =>
        services.AddSingleton(new RecurringJob(jobType, interval));
}
