using Microsoft.EntityFrameworkCore;
using Avenvail.Api.Workflows;

namespace Avenvail.Api.Media;

/// <summary>
/// One encode a workflow step asked a media service for. A step keeps its job across attempts; a new generation, with a new
/// idempotency key, starts only when the service lost the job, it failed, or the step asked for something else. The job's files on the service are deleted once
/// the step's result is saved, or the run ended.
/// </summary>
public sealed class MediaEncodeJob
{
    public Guid Id { get; init; } = Guid.CreateVersion7();
    public Guid RunId { get; init; }
    /// <summary>The step that encodes, or <c>edits:{item}</c> for applying a working item's edits.</summary>
    public required string StepId { get; init; }

    /// <summary>The working item whose edits the job applies, for jobs no step owns.</summary>
    public Guid? WorkingItemId { get; init; }
    public Guid OwnerId { get; init; }
    public Guid ConnectionId { get; init; }
    public int Generation { get; init; }

    /// <summary><c>{runId}:{stepId}:g{generation}</c>: the same for every attempt of one generation.</summary>
    public required string IdempotencyKey { get; init; }

    /// <summary>The recipe, input and connection the job was for. A step that asks for anything else starts a new job.</summary>
    public required string RecipeHash { get; init; }

    /// <summary>Fixed at the first submit, so a resubmit with the same key sends the same recipe.</summary>
    public long MaxOutputBytes { get; init; }

    public string? RemoteId { get; set; }

    /// <summary>The service's instance when it took the job. A job missing from another instance was lost in a restart.</summary>
    public string? WorkerInstanceId { get; set; }

    public MediaEncodeJobState State { get; set; } = MediaEncodeJobState.Submitting;
    public DateTime CreatedAt { get; init; } = DateTime.UtcNow;
    public DateTime? FinishedAt { get; set; }

    /// <summary>When the job's files on the service were deleted, or found gone. Released jobs no longer count toward the service's jobs.</summary>
    public DateTime? ReleasedAt { get; set; }
}

public enum MediaEncodeJobState
{
    /// <summary>Being sent. The service may or may not have it; asking by idempotency key tells.</summary>
    Submitting,
    Running,

    /// <summary>Completed on the service, with a result or skipped.</summary>
    Finished,
    Failed,

    /// <summary>The service no longer has it, such as after a restart.</summary>
    Lost,

    /// <summary>
    /// Replaced by a new generation because the step asked for something else, such as after its connection changed. Its
    /// files on the service are deleted at once, without waiting for the step.
    /// </summary>
    Superseded,
}

public static class MediaEncodeModel
{
    public static void Configure(ModelBuilder model) =>
        model.Entity<MediaEncodeJob>(j =>
        {
            j.ToTable("MediaEncodeJobs");
            j.HasOne<WorkflowRun>().WithMany().HasForeignKey(x => x.RunId).OnDelete(DeleteBehavior.Cascade);
            j.Property(x => x.StepId).HasMaxLength(40);
            j.Property(x => x.IdempotencyKey).HasMaxLength(100);
            j.Property(x => x.RecipeHash).HasMaxLength(64);
            j.Property(x => x.RemoteId).HasMaxLength(100);
            j.Property(x => x.WorkerInstanceId).HasMaxLength(100);
            j.Property(x => x.State).HasConversion<string>().HasMaxLength(20);
            j.HasIndex(x => new { x.RunId, x.StepId, x.Generation }).IsUnique();
            j.HasIndex(x => new { x.ConnectionId, x.ReleasedAt });
            j.HasIndex(x => x.ReleasedAt);
        });
}
