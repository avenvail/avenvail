using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using Avenvail.Api.Data;
using Avenvail.Api.Jobs;
using Avenvail.Plugins.Workflows;

namespace Avenvail.Api.Workflows;

public sealed class LeaseLostException() : StepInterruptedException("The step's job lease was lost; another worker may own it now.");

public sealed class RunCanceledException() : StepInterruptedException("The run was canceled.");

public sealed class FileLockedException(Guid fileId) : StepInterruptedException($"File {fileId} is being changed by another step.")
{
    public Guid FileId { get; } = fileId;
}

public static class WorkflowFence
{
    /// <summary>
    /// Starts a transaction that only proceeds while the job still holds its lease. A mutation transaction also
    /// requires that the run has no cancellation request; a bookkeeping transaction doesn't.
    /// </summary>
    public static async Task<IDbContextTransaction> BeginAsync(AvenvailDbContext db, JobLease lease, Guid runId, bool mutation, CancellationToken ct)
    {
        var tx = await db.Database.BeginTransactionAsync(ct);
        try
        {
            var now = DateTime.UtcNow;
            var held = await db.Jobs
                .Where(j => j.Id == lease.JobId && j.LeaseToken == lease.LeaseToken && j.State == JobState.Running && j.LeaseExpiresAt > now)
                .ExecuteUpdateAsync(s => s.SetProperty(j => j.LeaseExpiresAt, j => j.LeaseExpiresAt), ct);
            if (held == 0)
            {
                throw new LeaseLostException();
            }
            if (mutation && await db.WorkflowRuns.AnyAsync(r => r.Id == runId && r.CancelRequestedAt != null, ct))
            {
                throw new RunCanceledException();
            }
            return tx;
        }
        catch
        {
            await tx.RollbackAsync(CancellationToken.None);
            await tx.DisposeAsync();
            throw;
        }
    }
}
