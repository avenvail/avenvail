using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Tessra.Api.Configuration;
using Tessra.Api.Data;
using Tessra.Plugins;

namespace Tessra.Api.Jobs;

public sealed class PruneJobsJob(TessraDbContext db, IOptions<TessraOptions> options) : IJobHandler
{
    public const string Type = "prune-jobs";

    public async Task RunAsync(JobContext job, CancellationToken ct)
    {
        var now = DateTime.UtcNow;
        var succeeded = now - options.Value.Jobs.SucceededRetention;
        var failed = now - options.Value.Jobs.FailedRetention;
        await db.Jobs.Where(j => j.State == JobState.Succeeded && j.CompletedAt < succeeded).ExecuteDeleteAsync(ct);
        await db.Jobs.Where(j => j.State == JobState.Failed && j.CompletedAt < failed).ExecuteDeleteAsync(ct);
    }
}
