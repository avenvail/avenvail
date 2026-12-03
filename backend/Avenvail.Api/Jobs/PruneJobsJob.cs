using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Avenvail.Api.Configuration;
using Avenvail.Api.Data;
using Avenvail.Plugins;

namespace Avenvail.Api.Jobs;

public sealed class PruneJobsJob(AvenvailDbContext db, IOptions<AvenvailOptions> options) : IJobHandler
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
