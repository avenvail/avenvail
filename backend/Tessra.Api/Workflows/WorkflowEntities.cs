using Microsoft.EntityFrameworkCore;
using Tessra.Api.Data;

namespace Tessra.Api.Workflows;

public static class WorkflowKinds
{
    public const string Library = "library";
    public const string Intake = "intake";
}

public sealed class Workflow
{
    public Guid Id { get; init; } = Guid.CreateVersion7();
    public Guid OwnerId { get; init; }
    public required string Kind { get; init; }
    public required string Name { get; set; }
    public bool Enabled { get; set; }
    public int Priority { get; set; }
    public Guid? PublishedRevisionId { get; set; }
    public DateTime CreatedAt { get; init; } = DateTime.UtcNow;
    public DateTime UpdatedAt { get; set; } = DateTime.UtcNow;
    public DateTime? DeletedAt { get; set; }
}

public sealed class WorkflowDraft
{
    public Guid WorkflowId { get; init; }
    public required string Definition { get; set; }
    /// <summary>Editor-only state (step positions). Never part of a revision.</summary>
    public string? Layout { get; set; }
    public DateTime UpdatedAt { get; set; } = DateTime.UtcNow;
}

/// <summary>An immutable published definition.</summary>
public sealed class WorkflowRevision
{
    public Guid Id { get; init; } = Guid.CreateVersion7();
    public Guid WorkflowId { get; init; }
    public int Number { get; init; }
    public required string Definition { get; init; }
    public required string TriggerType { get; init; }
    public string? EventType { get; init; }
    public DateTime PublishedAt { get; init; } = DateTime.UtcNow;
    /// <summary>A snapshot of the draft taken for a test run; never published.</summary>
    public bool Test { get; init; }
}

public enum RunState
{
    Queued,
    Running,
    Retrying,
    Waiting,
    NeedsAttention,
    Canceling,
    Succeeded,
    CompletedWithErrors,
    Failed,
    Canceled,
}

public enum StepState
{
    Pending,
    Ready,
    Running,
    Retrying,
    Waiting,
    NeedsConfirmation,
    Succeeded,
    Failed,
    Skipped,
    Canceled,
}

public static class WorkflowStates
{
    public static bool IsFinal(this RunState s) => s is RunState.Succeeded or RunState.CompletedWithErrors or RunState.Failed or RunState.Canceled;

    public static bool IsFinal(this StepState s) => s is StepState.Succeeded or StepState.Failed or StepState.Skipped or StepState.Canceled;
}

public sealed class WorkflowRun
{
    public Guid Id { get; init; } = Guid.CreateVersion7();
    public Guid WorkflowId { get; init; }
    public Guid RevisionId { get; init; }
    public Guid OwnerId { get; init; }
    /// <summary>The outbox event that started the run; null for manual runs.</summary>
    public Guid? EventId { get; init; }
    public Guid? SubjectFileId { get; init; }
    public RunState State { get; set; } = RunState.Queued;
    public int RetryNumber { get; set; }
    public DateTime? CancelRequestedAt { get; set; }
    public required string TriggerData { get; set; }
    public int Depth { get; init; }
    /// <summary>Workflow ids that led to this run, JSON array.</summary>
    public string Ancestry { get; init; } = "[]";
    public int StepsExecuted { get; set; }
    /// <summary>A test of the draft: changes go to the run's test workspace instead of the library.</summary>
    public bool Test { get; init; }
    public DateTime CreatedAt { get; init; } = DateTime.UtcNow;
    public DateTime? StartedAt { get; set; }
    public DateTime? CompletedAt { get; set; }
    public DateTime ExecutionExpiresAt { get; set; }
    /// <summary>When execution data (trigger data, outputs, operations) may be removed. Set once the run is final.</summary>
    public DateTime? DataExpiresAt { get; set; }
    public DateTime? DataDeletedAt { get; set; }
    public DateTime? HistoryExpiresAt { get; set; }
    public DateTime? HistoryDeletedAt { get; set; }
    public string? ErrorCode { get; set; }
    public string? ErrorMessage { get; set; }
}

/// <summary>Execution data for one step of one run.</summary>
public sealed class WorkflowStepRun
{
    public Guid RunId { get; init; }
    public required string StepId { get; init; }
    public required string NodeType { get; init; }
    public int NodeVersion { get; init; }
    public string? PluginId { get; set; }
    public string? PluginRelease { get; set; }
    public StepState State { get; set; } = StepState.Pending;
    public string? Port { get; set; }
    public int Attempts { get; set; }
    public string? ContinuationReason { get; set; }
    public DateTime? ResumeAt { get; set; }
    public string? Outputs { get; set; }
    public string? ErrorCode { get; set; }
    public string? ErrorMessage { get; set; }
    public DateTime? StartedAt { get; set; }
    public DateTime? CompletedAt { get; set; }
}

/// <summary>A step's internal mutation, recorded with its result in the same transaction so a repeat returns it.</summary>
public sealed class WorkflowOperation
{
    public required string Key { get; init; }
    public Guid RunId { get; init; }
    public required string Result { get; init; }
    public DateTime CreatedAt { get; init; } = DateTime.UtcNow;
}

/// <summary>A test run's simulated view of one library file; the run's changes land here and are discarded with it.</summary>
public sealed class WorkflowTestFile
{
    public Guid RunId { get; init; }
    public Guid FileId { get; init; }
    public required string Value { get; set; }
    public bool Trashed { get; set; }
}

/// <summary>What people see of a step: written when it finishes, with the history mode and redaction applied.</summary>
public sealed class WorkflowStepHistory
{
    public Guid Id { get; init; } = Guid.CreateVersion7();
    public Guid RunId { get; init; }
    public required string StepId { get; init; }
    public int RetryNumber { get; init; }
    public required string NodeType { get; init; }
    public string? PluginRelease { get; init; }
    public StepState State { get; init; }
    public string? Port { get; init; }
    public int Attempts { get; init; }
    public string? Settings { get; init; }
    public string? Outputs { get; init; }
    public string? ErrorCode { get; init; }
    public string? ErrorMessage { get; init; }
    public string? Log { get; init; }
    public DateTime? StartedAt { get; init; }
    public DateTime CompletedAt { get; init; } = DateTime.UtcNow;
}

/// <summary>A short lease on a file held by the step job changing it.</summary>
public sealed class FileLock
{
    public Guid FileId { get; init; }
    public Guid HolderJobId { get; set; }
    public long LeaseToken { get; set; }
    public DateTime ExpiresAt { get; set; }
}

public static class WorkflowModel
{
    public static void Configure(ModelBuilder model)
    {
        model.Entity<Workflow>(w =>
        {
            w.HasOne<User>().WithMany().HasForeignKey(x => x.OwnerId).OnDelete(DeleteBehavior.Cascade);
            w.Property(x => x.Kind).HasMaxLength(20);
            w.Property(x => x.Name).HasMaxLength(100);
            w.HasIndex(x => new { x.OwnerId, x.DeletedAt });
        });
        model.Entity<WorkflowDraft>(d =>
        {
            d.HasKey(x => x.WorkflowId);
            d.HasOne<Workflow>().WithOne().HasForeignKey<WorkflowDraft>(x => x.WorkflowId).OnDelete(DeleteBehavior.Cascade);
        });
        model.Entity<WorkflowRevision>(r =>
        {
            r.HasOne<Workflow>().WithMany().HasForeignKey(x => x.WorkflowId).OnDelete(DeleteBehavior.Cascade);
            r.HasIndex(x => new { x.WorkflowId, x.Number }).IsUnique().HasFilter("\"Test\" = 0");
            r.HasIndex(x => x.EventType);
            r.Property(x => x.TriggerType).HasMaxLength(100);
            r.Property(x => x.EventType).HasMaxLength(100);
        });
        model.Entity<WorkflowRun>(r =>
        {
            r.HasOne<Workflow>().WithMany().HasForeignKey(x => x.WorkflowId).OnDelete(DeleteBehavior.Cascade);
            r.HasOne<WorkflowRevision>().WithMany().HasForeignKey(x => x.RevisionId).OnDelete(DeleteBehavior.Restrict);
            r.Property(x => x.State).HasConversion<string>().HasMaxLength(30);
            r.Property(x => x.ErrorCode).HasMaxLength(100);
            r.Property(x => x.ErrorMessage).HasMaxLength(2000);
            r.HasIndex(x => new { x.WorkflowId, x.EventId, x.SubjectFileId }).IsUnique().HasFilter("\"EventId\" IS NOT NULL");
            r.HasIndex(x => new { x.WorkflowId, x.State, x.CreatedAt });
            r.HasIndex(x => new { x.OwnerId, x.State });
            r.HasIndex(x => x.SubjectFileId);
            r.HasIndex(x => x.DataExpiresAt);
            r.HasIndex(x => x.HistoryExpiresAt);
        });
        model.Entity<WorkflowStepRun>(s =>
        {
            s.HasKey(x => new { x.RunId, x.StepId });
            s.HasOne<WorkflowRun>().WithMany().HasForeignKey(x => x.RunId).OnDelete(DeleteBehavior.Cascade);
            s.Property(x => x.StepId).HasMaxLength(40);
            s.Property(x => x.NodeType).HasMaxLength(100);
            s.Property(x => x.State).HasConversion<string>().HasMaxLength(30);
            s.Property(x => x.Port).HasMaxLength(100);
            s.Property(x => x.ContinuationReason).HasMaxLength(20);
            s.Property(x => x.ErrorCode).HasMaxLength(100);
            s.Property(x => x.ErrorMessage).HasMaxLength(2000);
        });
        model.Entity<WorkflowOperation>(o =>
        {
            o.HasKey(x => x.Key);
            o.Property(x => x.Key).HasMaxLength(300);
            o.HasOne<WorkflowRun>().WithMany().HasForeignKey(x => x.RunId).OnDelete(DeleteBehavior.Cascade);
            o.HasIndex(x => x.RunId);
        });
        model.Entity<WorkflowTestFile>(f =>
        {
            f.HasKey(x => new { x.RunId, x.FileId });
            f.HasOne<WorkflowRun>().WithMany().HasForeignKey(x => x.RunId).OnDelete(DeleteBehavior.Cascade);
        });
        model.Entity<WorkflowStepHistory>(h =>
        {
            h.HasOne<WorkflowRun>().WithMany().HasForeignKey(x => x.RunId).OnDelete(DeleteBehavior.Cascade);
            h.Property(x => x.StepId).HasMaxLength(40);
            h.Property(x => x.NodeType).HasMaxLength(100);
            h.Property(x => x.State).HasConversion<string>().HasMaxLength(30);
            h.HasIndex(x => new { x.RunId, x.CompletedAt });
        });
        model.Entity<FileLock>(l =>
        {
            l.HasKey(x => x.FileId);
            l.HasOne<StoredFile>().WithMany().HasForeignKey(x => x.FileId).OnDelete(DeleteBehavior.Cascade);
            l.HasIndex(x => x.HolderJobId);
        });
    }
}
