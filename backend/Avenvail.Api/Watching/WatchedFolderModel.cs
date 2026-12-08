using Microsoft.EntityFrameworkCore;
using Avenvail.Api.Data;

namespace Avenvail.Api.Watching;

public sealed class WatchedFolderOptions
{
    /// <summary>Folders inside the container that watched folders may be in. Empty turns watched folders off.</summary>
    public List<string> Roots { get; set; } = [];

    /// <summary>How often each watched folder is checked for new files.</summary>
    public TimeSpan CheckInterval { get; set; } = TimeSpan.FromSeconds(30);

    /// <summary>How long a file must go unchanged before it is picked up, so files still being copied are left alone.</summary>
    public TimeSpan SettleTime { get; set; } = TimeSpan.FromSeconds(10);

    /// <summary>How long one pickup job works before leaving the rest for the next check.</summary>
    public TimeSpan BatchTime { get; set; } = TimeSpan.FromMinutes(2);

    public int MaxDepth { get; set; } = 32;
}

public static class AfterImportActions
{
    /// <summary>Delete the file from the watched folder.</summary>
    public const string Delete = "delete";

    /// <summary>Move the file into the watched folder's .avenvail-done folder.</summary>
    public const string Move = "move";

    /// <summary>Leave the file where it is and remember it, so it isn't picked up again unless it changes.</summary>
    public const string Keep = "keep";

    public static readonly string[] All = [Delete, Move, Keep];
}

public static class WatchedEntryStates
{
    public const string Imported = "imported";
    public const string Failed = "failed";
    /// <summary>Moved into the claim folder and being imported.</summary>
    public const string Claimed = "claimed";
    /// <summary>Uploaded, waiting for intake workflows to save or discard it. The source stays until the file is active.</summary>
    public const string Pending = "pending";
    /// <summary>In the library; the claimed copy still has to be deleted or moved.</summary>
    public const string Finishing = "finishing";
    /// <summary>The claimed copy goes back to the folder. Once it's back, the entry is dropped, or failed with its reason if it has one.</summary>
    public const string Restoring = "restoring";
    /// <summary>Put back by a settings change while intake was still working on it. Followed until intake finishes, so it isn't sent again.</summary>
    public const string Released = "released";

    public static readonly string[] Open = [Claimed, Pending, Finishing, Restoring, Released];
}

/// <summary>A folder on the server whose new files are added to one user's library.</summary>
public sealed class WatchedFolder
{
    public Guid Id { get; init; } = Guid.CreateVersion7();
    public Guid OwnerId { get; set; }
    public required string Name { get; set; }

    /// <summary>One of <see cref="WatchedFolderOptions.Roots"/>, as configured.</summary>
    public required string Root { get; set; }

    /// <summary>Relative to <see cref="Root"/>, with forward slashes; empty for the root itself.</summary>
    public string Path { get; set; } = "";

    /// <summary>The library folder files go in, created when missing; null for the library root.</summary>
    public string? TargetFolderName { get; set; }
    public Guid? TargetFolderId { get; set; }

    public bool KeepSubfolders { get; set; } = true;
    public string AfterImport { get; set; } = AfterImportActions.Delete;
    public bool SkipDuplicates { get; set; } = true;

    /// <summary><see cref="IntakeModes.Automatic"/> or <see cref="IntakeModes.Bypass"/>.</summary>
    public string IntakeMode { get; set; } = IntakeModes.Automatic;
    public bool Enabled { get; set; } = true;

    public Guid CreatedById { get; init; }
    public DateTime CreatedAt { get; init; } = DateTime.UtcNow;
    public DateTime? LastCheckedAt { get; set; }
    public DateTime? LastImportedAt { get; set; }
    public int ImportedCount { get; set; }
    public int SkippedCount { get; set; }

    /// <summary>Why the folder itself can't be read or changed, such as a missing directory.</summary>
    public string? Error { get; set; }
}

/// <summary>
/// A file the watched folder has dealt with but that is still there: kept after import, or failed. It isn't picked up
/// again while its size and modified time stay the same.
/// </summary>
public sealed class WatchedFolderEntry
{
    public Guid Id { get; init; } = Guid.CreateVersion7();
    public Guid WatchedFolderId { get; init; }
    public required string Path { get; set; }
    public long Size { get; set; }
    public DateTime ModifiedAt { get; set; }
    public required string State { get; set; }
    public string? Reason { get; set; }
    public string? Error { get; set; }
    public Guid? FileId { get; set; }
    /// <summary>Why the claimed copy couldn't be moved, deleted or put back yet. Kept apart from the entry's outcome.</summary>
    public string? Problem { get; set; }
    /// <summary>Where the claimed copy is being put back, saved before the move so an interrupted move can be finished.</summary>
    public string? RestorePath { get; set; }
    public DateTime At { get; set; } = DateTime.UtcNow;
}

public static class WatchedFolderModel
{
    public static void Configure(ModelBuilder model)
    {
        model.Entity<WatchedFolder>(w =>
        {
            w.Property(x => x.Name).HasMaxLength(100);
            w.Property(x => x.AfterImport).HasMaxLength(20);
            w.Property(x => x.IntakeMode).HasMaxLength(20);
            w.HasOne<User>().WithMany().HasForeignKey(x => x.OwnerId).OnDelete(DeleteBehavior.Restrict);
            w.HasOne<User>().WithMany().HasForeignKey(x => x.CreatedById).OnDelete(DeleteBehavior.Restrict);
            w.HasIndex(x => new { x.Root, x.Path }).IsUnique();
        });
        model.Entity<WatchedFolderEntry>(e =>
        {
            e.Property(x => x.State).HasMaxLength(20);
            e.Property(x => x.Reason).HasMaxLength(40);
            e.Property(x => x.Problem).HasMaxLength(500);
            e.HasOne<WatchedFolder>().WithMany().HasForeignKey(x => x.WatchedFolderId).OnDelete(DeleteBehavior.Cascade);
            e.HasIndex(x => new { x.WatchedFolderId, x.Path }).IsUnique();
            e.HasIndex(x => new { x.WatchedFolderId, x.State });
        });
    }
}
