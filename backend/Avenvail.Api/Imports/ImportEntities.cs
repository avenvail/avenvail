using Microsoft.EntityFrameworkCore;
using Avenvail.Api.Data;

namespace Avenvail.Api.Imports;

/// <summary>A place an import reads from. It outlives runs, so later runs can import only what is new.</summary>
public sealed class ImportSource
{
    public Guid Id { get; init; } = Guid.CreateVersion7();
    public required string Kind { get; init; }

    /// <summary>Identifies the location, such as the folder's root and path; unique per kind.</summary>
    public required string IdentityKey { get; init; }
    public required string Name { get; set; }

    /// <summary>Non-secret settings the reader needs, as JSON.</summary>
    public string Settings { get; set; } = "{}";

    /// <summary>Credentials the reader needs, encrypted with Data Protection. Deleted once the import no longer needs them.</summary>
    public string? Secrets { get; set; }
    public Guid CreatedById { get; init; }
    public DateTime CreatedAt { get; init; } = DateTime.UtcNow;
}

public enum ImportRunState
{
    Scanning,
    Ready,
    Running,
    Paused,
    Completed,
    Canceled,
    Failed,
}

public sealed class ImportRun
{
    public Guid Id { get; init; } = Guid.CreateVersion7();
    public Guid SourceId { get; init; }
    public ImportSource Source { get; init; } = null!;
    public Guid TargetUserId { get; init; }

    /// <summary>The top-level folder imported items go in, created when missing; null for the library root.</summary>
    public string? TargetFolderName { get; init; }
    public Guid? TargetFolderId { get; set; }

    /// <summary>Import options chosen for this run, as JSON.</summary>
    public string Options { get; init; } = "{}";
    public ImportRunState State { get; set; } = ImportRunState.Scanning;
    public Guid CreatedById { get; init; }
    public DateTime CreatedAt { get; init; } = DateTime.UtcNow;
    public DateTime? StartedAt { get; set; }
    public DateTime? CompletedAt { get; set; }
    public bool PauseRequested { get; set; }
    public bool CancelRequested { get; set; }
    public string? Error { get; set; }

    public long BytesDone { get; set; }

    /// <summary>The file being copied now, and how much of it has arrived.</summary>
    public string? CurrentName { get; set; }
    public long CurrentBytes { get; set; }
    public long CurrentSize { get; set; }
}

public enum ImportItemKind
{
    Folder,
    File,

    /// <summary>A short link from the source, imported as a legacy redirect to its destination.</summary>
    Link,
}

/// <summary>What the scan decided for an item; the preview groups items by it.</summary>
public enum ImportPlan
{
    Import,
    ImportPrivately,
    Reuse,
    Skip,
}

public enum ImportItemState
{
    Pending,
    Imported,
    ImportedPrivately,
    Reused,
    Skipped,
    Failed,
    Canceled,
}

public sealed class ImportItem
{
    public Guid Id { get; init; } = Guid.CreateVersion7();
    public Guid RunId { get; init; }

    /// <summary>Processing order: folders before the files in them.</summary>
    public int Sequence { get; init; }
    public ImportItemKind Kind { get; init; }

    /// <summary>The item's identity inside its source, such as a relative path.</summary>
    public required string Key { get; init; }

    /// <summary>The key of the folder item it goes in, or null for the destination itself.</summary>
    public string? ParentKey { get; init; }
    public required string Name { get; init; }
    public long Size { get; init; }
    public DateTime? SourceCreatedAt { get; init; }
    public DateTime? SourceModifiedAt { get; init; }
    public ImportPlan Plan { get; init; }
    public ImportItemState State { get; set; } = ImportItemState.Pending;

    /// <summary>A stable code saying why an item is skipped, private or failed, such as <c>already_imported</c>.</summary>
    public string? Reason { get; set; }
    public string? Error { get; set; }
    public Guid? TargetId { get; set; }
    public DateTime? CompletedAt { get; set; }

    /// <summary>Whether importing the item creates a public share.</summary>
    public bool CreatesShare { get; set; }

    /// <summary>Legacy links the item will get, and how many of its old addresses can't get one.</summary>
    public int LinkCount { get; set; }
    public int LinkConflicts { get; set; }

    /// <summary>What else the source says about the item (<see cref="ImportDetails"/>), as JSON.</summary>
    public string? Details { get; set; }
}

/// <summary>
/// What an import created, kept across runs: one row per source item and target user. Later runs skip
/// these, and bulk actions on an import find what it made through them.
/// </summary>
public sealed class ImportedRecord
{
    public Guid Id { get; init; } = Guid.CreateVersion7();
    public Guid SourceId { get; init; }
    public ImportItemKind Kind { get; init; }
    public required string Key { get; init; }
    public Guid TargetUserId { get; init; }
    public Guid TargetId { get; set; }
    public Guid RunId { get; set; }
    public long SourceSize { get; set; }
    public DateTime? SourceModifiedAt { get; set; }
    public DateTime ImportedAt { get; set; } = DateTime.UtcNow;

    /// <summary>The public share the import created for the file, if any.</summary>
    public Guid? ShareId { get; set; }
}

public static class ImportModel
{
    public static void Configure(ModelBuilder model)
    {
        model.Entity<ImportSource>(s =>
        {
            s.Property(x => x.Kind).HasMaxLength(40);
            s.HasIndex(x => new { x.Kind, x.IdentityKey }).IsUnique();
            s.HasOne<User>().WithMany().HasForeignKey(x => x.CreatedById).OnDelete(DeleteBehavior.Restrict);
        });
        model.Entity<ImportRun>(r =>
        {
            r.Property(x => x.State).HasConversion<string>().HasMaxLength(20);
            r.HasOne(x => x.Source).WithMany().HasForeignKey(x => x.SourceId).OnDelete(DeleteBehavior.Restrict);
            r.HasOne<User>().WithMany().HasForeignKey(x => x.TargetUserId).OnDelete(DeleteBehavior.Restrict);
            r.HasIndex(x => x.CreatedAt);
            r.HasIndex(x => x.SourceId);
        });
        model.Entity<ImportItem>(i =>
        {
            i.Property(x => x.Kind).HasConversion<string>().HasMaxLength(20);
            i.Property(x => x.Plan).HasConversion<string>().HasMaxLength(20);
            i.Property(x => x.State).HasConversion<string>().HasMaxLength(20);
            i.HasOne<ImportRun>().WithMany().HasForeignKey(x => x.RunId).OnDelete(DeleteBehavior.Cascade);
            i.HasIndex(x => new { x.RunId, x.Kind, x.Key }).IsUnique();
            i.HasIndex(x => new { x.RunId, x.State, x.Sequence });
        });
        model.Entity<ImportedRecord>(r =>
        {
            r.Property(x => x.Kind).HasConversion<string>().HasMaxLength(20);
            r.HasOne<ImportSource>().WithMany().HasForeignKey(x => x.SourceId).OnDelete(DeleteBehavior.Restrict);
            r.HasIndex(x => new { x.SourceId, x.Kind, x.Key, x.TargetUserId }).IsUnique();
            r.HasIndex(x => x.RunId);
            r.HasIndex(x => x.TargetId);
        });
        LegacyLinkModel.Configure(model);
    }
}
