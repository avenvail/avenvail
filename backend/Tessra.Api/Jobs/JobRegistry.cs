namespace Tessra.Api.Jobs;

public interface IJobHandler
{
    Task RunAsync(JobContext job, CancellationToken ct);
}

public sealed record JobContext(Guid Id, string Type, string Payload, int Attempt, int MaxAttempts);

/// <summary>Thrown by a handler when retrying cannot help, such as a missing file or invalid payload.</summary>
public sealed class PermanentJobException(string message, Exception? inner = null) : Exception(message, inner);

public sealed record JobType(string Name, Type Handler, int MaxAttempts, TimeSpan Timeout);

/// <summary>Turns each outbox event of <paramref name="EventType"/> into a <paramref name="JobType"/> job carrying the event payload.</summary>
public sealed record OutboxSubscription(string EventType, string JobType);

public sealed record RecurringJob(string JobType, TimeSpan Interval);

public sealed class JobRegistry(IEnumerable<JobType> types, IEnumerable<OutboxSubscription> subscriptions, IEnumerable<RecurringJob> recurring)
{
    private readonly Dictionary<string, JobType> _types = types.ToDictionary(t => t.Name);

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
        services.AddScoped<THandler>();
        services.AddSingleton(new JobType(name, typeof(THandler), maxAttempts, timeout ?? TimeSpan.FromMinutes(10)));
        return services;
    }

    public static IServiceCollection AddOutboxSubscription(this IServiceCollection services, string eventType, string jobType) =>
        services.AddSingleton(new OutboxSubscription(eventType, jobType));

    public static IServiceCollection AddRecurringJob(this IServiceCollection services, string jobType, TimeSpan interval) =>
        services.AddSingleton(new RecurringJob(jobType, interval));
}
