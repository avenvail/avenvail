using Avenvail.Api.Configuration;
using Avenvail.Api.Instance;
using Avenvail.Api.Jobs;
using Avenvail.Plugins;

namespace Avenvail.Api.Updates;

public sealed class CheckForUpdatesJob(UpdateChecker updates) : IJobHandler
{
    public const string Type = "check-for-updates";

    public Task RunAsync(JobContext job, CancellationToken ct) => updates.CheckAsync(ct);
}

public static class UpdateServices
{
    public static void AddUpdateCheck(this IServiceCollection services, UpdateOptions options)
    {
        services.AddSingleton(new RunningVersion(InstanceEndpoints.Version));
        services.AddHttpClient<ReleaseFeed>(ReleaseFeed.Configure).ConfigurePrimaryHttpMessageHandler(ReleaseFeed.CreateHandler).RemoveAllLoggers();
        services.AddScoped<UpdateChecker>();
        services.AddJob<CheckForUpdatesJob>(CheckForUpdatesJob.Type, maxAttempts: 1, timeout: TimeSpan.FromMinutes(1));
        services.AddRecurringJob(CheckForUpdatesJob.Type, options.Check ? TimeSpan.FromDays(1) : TimeSpan.Zero, typeof(UpdateChecker));
    }
}
