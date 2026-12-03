using Microsoft.EntityFrameworkCore;
using Avenvail.Api.Data;
using Avenvail.Api.Storage;
using Avenvail.Plugins;

namespace Avenvail.Api.Files;

/// <summary>Removes expired upload sessions with their staged bytes, and staged bytes that no session owns.</summary>
public sealed class PruneUploadSessionsJob(AvenvailDbContext db, IUploadStaging staging, UploadSessionLocks locks) : IJobHandler
{
    public const string Type = "prune-upload-sessions";

    /// <summary>A session's staging file is created just before its row is saved.</summary>
    private static readonly TimeSpan OrphanGrace = TimeSpan.FromHours(1);

    private const int BatchSize = 500;

    public async Task RunAsync(JobContext job, CancellationToken ct)
    {
        var now = DateTime.UtcNow;
        var expired = await db.UploadSessions
            .Where(s => s.ExpiresAt <= now)
            .OrderBy(s => s.Id)
            .Select(s => s.Id)
            .Take(BatchSize)
            .ToListAsync(ct);
        foreach (var id in expired)
        {
            using var lease = locks.TryAcquire(id);
            if (lease is not null)
            {
                await ResumableUploadEndpoints.DiscardAsync(db, staging, id);
            }
        }

        var known = (await db.UploadSessions.Select(s => s.Id).ToListAsync(ct)).ToHashSet();
        foreach (var staged in staging.List().ToList())
        {
            ct.ThrowIfCancellationRequested();
            if (known.Contains(staged.Id) || staged.LastWriteUtc > now - OrphanGrace)
            {
                continue;
            }
            using var lease = locks.TryAcquire(staged.Id);
            if (lease is not null)
            {
                staging.Delete(staged.Id);
            }
        }
    }
}
