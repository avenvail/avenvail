using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Identity.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage.ValueConversion;
using Avenvail.Api.FileData;
using Avenvail.Api.Files;
using Avenvail.Api.Workflows;

namespace Avenvail.Api.Data;

public sealed class AvenvailDbContext(DbContextOptions<AvenvailDbContext> options) : IdentityUserContext<User, Guid>(options)
{
    public Live.LiveCapture Live { get; } = new();

    public DbSet<ApiToken> ApiTokens => Set<ApiToken>();
    public DbSet<Blob> Blobs => Set<Blob>();
    public DbSet<StoredFile> Files => Set<StoredFile>();
    public DbSet<FileEmail> FileEmails => Set<FileEmail>();
    public DbSet<Share> Shares => Set<Share>();
    public DbSet<ShareFile> ShareFiles => Set<ShareFile>();
    public DbSet<UploadLink> UploadLinks => Set<UploadLink>();
    public DbSet<UploadLinkReceipt> UploadLinkReceipts => Set<UploadLinkReceipt>();
    public DbSet<ShortLink> ShortLinks => Set<ShortLink>();
    public DbSet<Folder> Folders => Set<Folder>();
    public DbSet<Tag> Tags => Set<Tag>();
    public DbSet<FileTag> FileTags => Set<FileTag>();
    public DbSet<OutboxEvent> OutboxEvents => Set<OutboxEvent>();
    public DbSet<AuditEvent> AuditEvents => Set<AuditEvent>();
    public DbSet<UserPreference> UserPreferences => Set<UserPreference>();
    public DbSet<Job> Jobs => Set<Job>();
    public DbSet<Derivative> Derivatives => Set<Derivative>();
    public DbSet<ProcessorRun> ProcessorRuns => Set<ProcessorRun>();
    public DbSet<ProcessorSetting> ProcessorSettings => Set<ProcessorSetting>();
    public DbSet<InstanceSetting> InstanceSettings => Set<InstanceSetting>();
    public DbSet<UploadSession> UploadSessions => Set<UploadSession>();
    public DbSet<Workflow> Workflows => Set<Workflow>();
    public DbSet<WorkflowDraft> WorkflowDrafts => Set<WorkflowDraft>();
    public DbSet<WorkflowRevision> WorkflowRevisions => Set<WorkflowRevision>();
    public DbSet<WorkflowRun> WorkflowRuns => Set<WorkflowRun>();
    public DbSet<WorkflowStepRun> WorkflowStepRuns => Set<WorkflowStepRun>();
    public DbSet<WorkflowOperation> WorkflowOperations => Set<WorkflowOperation>();
    public DbSet<WorkflowStepHistory> WorkflowStepHistory => Set<WorkflowStepHistory>();
    public DbSet<FileLock> FileLocks => Set<FileLock>();
    public DbSet<WorkflowTestFile> WorkflowTestFiles => Set<WorkflowTestFile>();
    public DbSet<IntakeReservation> IntakeReservations => Set<IntakeReservation>();
    public DbSet<WorkingItem> WorkingItems => Set<WorkingItem>();
    public DbSet<Imports.ImportSource> ImportSources => Set<Imports.ImportSource>();
    public DbSet<Imports.ImportRun> ImportRuns => Set<Imports.ImportRun>();
    public DbSet<Imports.ImportItem> ImportItems => Set<Imports.ImportItem>();
    public DbSet<Imports.ImportedRecord> ImportedRecords => Set<Imports.ImportedRecord>();
    public DbSet<Imports.LegacyLink> LegacyLinks => Set<Imports.LegacyLink>();
    public DbSet<Watching.WatchedFolder> WatchedFolders => Set<Watching.WatchedFolder>();
    public DbSet<Watching.WatchedFolderEntry> WatchedFolderEntries => Set<Watching.WatchedFolderEntry>();

    internal bool SignalJobsOnSave { get; set; }

    internal Jobs.PendingWake PendingWake { get; } = new();

    public ISearchIndex Search { get; } = SqliteSearchIndex.Instance;

    public override int SaveChanges(bool acceptAllChangesOnSuccess)
    {
        Assistant.AssistantOrigin.Stamp(this);
        OutboxSubjects.Fill(this);
        var refresh = SearchChanges.Collect(this);
        if (refresh.IsEmpty)
        {
            return base.SaveChanges(acceptAllChangesOnSuccess);
        }
        using var own = Database.CurrentTransaction is null ? Database.BeginTransaction() : null;
        var count = base.SaveChanges(acceptAllChangesOnSuccess);
        Search.Refresh(this, refresh);
        own?.Commit();
        return count;
    }

    public override async Task<int> SaveChangesAsync(bool acceptAllChangesOnSuccess, CancellationToken cancellationToken = default)
    {
        Assistant.AssistantOrigin.Stamp(this);
        OutboxSubjects.Fill(this);
        var refresh = SearchChanges.Collect(this);
        if (refresh.IsEmpty)
        {
            return await base.SaveChangesAsync(acceptAllChangesOnSuccess, cancellationToken);
        }
        await using var own = Database.CurrentTransaction is null ? await Database.BeginTransactionAsync(cancellationToken) : null;
        var count = await base.SaveChangesAsync(acceptAllChangesOnSuccess, cancellationToken);
        await Search.RefreshAsync(this, refresh, cancellationToken);
        if (own is not null)
        {
            await own.CommitAsync(cancellationToken);
        }
        return count;
    }

    protected override void OnModelCreating(ModelBuilder model)
    {
        base.OnModelCreating(model);
        model.Entity<User>(u =>
        {
            u.ToTable("Users");
            u.Property(x => x.UserName).IsRequired();
            u.Property(x => x.Role).HasConversion<string>().HasMaxLength(20);
            u.HasIndex(x => x.SetupTokenHash).IsUnique();
        });
        model.Entity<IdentityUserClaim<Guid>>().ToTable("UserClaims");
        model.Entity<IdentityUserLogin<Guid>>().ToTable("UserLogins");
        model.Entity<IdentityUserToken<Guid>>().ToTable("UserTokens");
        // Configured here rather than through Identity's schema version 3, so contexts built without the app's services get the same model.
        model.Entity<IdentityUserPasskey<Guid>>(p =>
        {
            p.ToTable("UserPasskeys");
            p.HasKey(x => x.CredentialId);
            p.Property(x => x.CredentialId).HasMaxLength(1024);
            p.HasOne<User>().WithMany().HasForeignKey(x => x.UserId).IsRequired().OnDelete(DeleteBehavior.Cascade);
            p.OwnsOne(x => x.Data).ToJson();
        });

        model.Entity<ApiToken>(t =>
        {
            t.HasOne(x => x.Owner).WithMany().HasForeignKey(x => x.OwnerId).OnDelete(DeleteBehavior.Cascade);
            t.HasIndex(x => x.SecretHash).IsUnique();
            t.HasIndex(x => new { x.OwnerId, x.CreatedAt });
            t.Property(x => x.Name).HasMaxLength(100);
            t.Property(x => x.IntakeMode).HasMaxLength(20);
            t.Property(x => x.Kind).HasMaxLength(20).HasDefaultValue(ApiTokenKinds.Api);
            t.Property(x => x.OAuthClientId).HasMaxLength(500);
            t.Property(x => x.OAuthAuthorizationId).HasMaxLength(100);
            t.HasIndex(x => new { x.OwnerId, x.OAuthClientId }).IsUnique().HasFilter("\"RevokedAt\" IS NULL AND \"OAuthClientId\" IS NOT NULL");
        });
        model.UseOpenIddict<Guid>();

        model.Entity<InstanceSetting>(s =>
        {
            s.HasKey(x => x.Key);
            s.Property(x => x.Key).HasMaxLength(100);
            s.Property(x => x.Value).HasMaxLength(1000);
        });

        model.Entity<UploadSession>(u =>
        {
            u.HasOne<User>().WithMany().HasForeignKey(x => x.OwnerId).OnDelete(DeleteBehavior.Cascade);
            u.HasIndex(x => new { x.OwnerId, x.State });
            u.HasIndex(x => x.ExpiresAt);
            u.Property(x => x.FileName).HasMaxLength(255);
            u.Property(x => x.Origin).HasMaxLength(FileOrigins.MaxLength);
            u.Property(x => x.State).HasConversion<string>().HasMaxLength(20);
        });

        model.Entity<Blob>(b =>
        {
            b.HasIndex(x => new { x.ProviderId, x.ObjectKey }).IsUnique();
            b.HasIndex(x => x.Sha256);
            b.Property(x => x.State).HasConversion<string>();
        });

        model.Entity<StoredFile>(f =>
        {
            f.ToTable("Files");
            f.HasOne<User>().WithMany().HasForeignKey(x => x.OwnerId).OnDelete(DeleteBehavior.Restrict);
            f.HasOne(x => x.Blob).WithMany().HasForeignKey(x => x.BlobId).IsRequired(false).OnDelete(DeleteBehavior.Restrict);
            f.HasIndex(x => new { x.OwnerId, x.State, x.CreatedAt });
            f.HasIndex(x => x.DeletionTokenHash).IsUnique();
            f.Property(x => x.Origin).HasMaxLength(FileOrigins.MaxLength);
            f.Property(x => x.CreatedByStep).HasMaxLength(200);
            f.HasIndex(x => new { x.State, x.TrashedAt });
            f.HasIndex(x => new { x.OwnerId, x.FolderId, x.State, x.Id });
            f.HasIndex(x => x.TrashedWithId);
            f.Property(x => x.State).HasConversion<string>();
            f.Property(x => x.Revision).IsConcurrencyToken();
        });

        model.Entity<Share>(s =>
        {
            s.HasOne(x => x.File).WithMany(x => x.Shares).HasForeignKey(x => x.FileId).IsRequired(false).OnDelete(DeleteBehavior.Restrict);
            s.HasOne(x => x.Folder).WithMany().HasForeignKey(x => x.FolderId).IsRequired(false).OnDelete(DeleteBehavior.Restrict);
            s.HasOne<User>().WithMany().HasForeignKey(x => x.OwnerId).OnDelete(DeleteBehavior.Restrict);
            s.HasIndex(x => x.TokenHash).IsUnique();
            s.HasIndex(x => x.OwnerId);
            s.HasMany(x => x.Files).WithOne().HasForeignKey(x => x.ShareId).OnDelete(DeleteBehavior.Cascade);
        });

        model.Entity<ShareFile>(f =>
        {
            f.HasKey(x => new { x.ShareId, x.FileId });
            f.HasIndex(x => x.FileId);
            f.HasOne(x => x.File).WithMany().HasForeignKey(x => x.FileId).OnDelete(DeleteBehavior.Cascade);
        });

        model.Entity<UploadLink>(u =>
        {
            u.HasIndex(x => x.TokenHash).IsUnique();
            u.HasIndex(x => x.OwnerId);
            u.HasOne<User>().WithMany().HasForeignKey(x => x.OwnerId).OnDelete(DeleteBehavior.Cascade);
            u.HasOne<Folder>().WithMany().HasForeignKey(x => x.FolderId).OnDelete(DeleteBehavior.SetNull);
        });

        model.Entity<ShortLink>(l =>
        {
            l.Property(x => x.Code).HasMaxLength(Sharing.ShortLinkEndpoints.MaxCodeLength).UseCollation("NOCASE");
            l.Property(x => x.Url).HasMaxLength(Sharing.ShortLinkEndpoints.MaxUrlLength);
            l.HasIndex(x => x.Code).IsUnique();
            l.HasIndex(x => new { x.OwnerId, x.Id });
            l.HasOne<User>().WithMany().HasForeignKey(x => x.OwnerId).OnDelete(DeleteBehavior.Cascade);
        });

        model.Entity<UploadLinkReceipt>(r =>
        {
            r.HasIndex(x => new { x.UploadLinkId, x.CompletedAt });
            r.HasIndex(x => new { x.CompletedAt, x.CreatedAt });
            r.HasOne<UploadLink>().WithMany().HasForeignKey(x => x.UploadLinkId).OnDelete(DeleteBehavior.Cascade);
        });

        model.Entity<Folder>(f =>
        {
            f.HasOne<User>().WithMany().HasForeignKey(x => x.OwnerId).OnDelete(DeleteBehavior.Restrict);
            f.HasOne<Folder>().WithMany().HasForeignKey(x => x.ParentId).OnDelete(DeleteBehavior.Restrict);
            f.Property(x => x.Name).HasMaxLength(255);
            f.Property(x => x.State).HasConversion<string>();
            f.Property(x => x.Revision).IsConcurrencyToken();
            f.Property(x => x.ParentKey).HasComputedColumnSql("coalesce(\"ParentId\", '')", stored: true);
            f.HasIndex(x => new { x.OwnerId, x.ParentKey, x.NormalizedName }).IsUnique().HasFilter("\"State\" = 'Active'");
            f.HasIndex(x => new { x.OwnerId, x.State });
            f.HasIndex(x => x.TrashedWithId);
        });

        model.Entity<Tag>(t =>
        {
            t.HasOne<User>().WithMany().HasForeignKey(x => x.OwnerId).OnDelete(DeleteBehavior.Restrict);
            t.Property(x => x.Name).HasMaxLength(TagNames.MaxLength);
            t.HasIndex(x => new { x.OwnerId, x.NormalizedName }).IsUnique();
        });

        model.Entity<FileTag>(t =>
        {
            t.HasKey(x => new { x.FileId, x.TagId });
            t.HasOne<StoredFile>().WithMany(x => x.Tags).HasForeignKey(x => x.FileId).OnDelete(DeleteBehavior.Cascade);
            t.HasOne(x => x.Tag).WithMany().HasForeignKey(x => x.TagId).OnDelete(DeleteBehavior.Cascade);
            t.HasIndex(x => x.TagId);
        });

        model.Entity<OutboxEvent>(o =>
        {
            o.HasIndex(x => new { x.CreatedAt, x.Id }).HasDatabaseName("IX_OutboxEvents_Undispatched").HasFilter("\"DispatchedAt\" IS NULL");
            o.HasIndex(x => new { x.FileId, x.OwnerId, x.Type }).HasFilter("\"FileId\" IS NOT NULL AND \"DispatchedAt\" IS NULL");
        });

        model.Entity<Job>(j =>
        {
            j.Property(x => x.Type).HasMaxLength(100);
            j.Property(x => x.DedupKey).HasMaxLength(200);
            j.Property(x => x.State).HasConversion<string>().HasMaxLength(20);
            j.Property(x => x.LastError).HasMaxLength(2000);
            j.HasIndex(x => new { x.State, x.DueAt });
            j.HasIndex(x => new { x.Type, x.State });
            j.HasIndex(x => new { x.FileId, x.OwnerId, x.Type }).HasFilter("\"FileId\" IS NOT NULL AND \"State\" IN ('Queued', 'Running')");
            j.HasIndex(x => x.DedupKey).IsUnique().HasFilter("\"DedupKey\" IS NOT NULL AND \"State\" IN ('Queued', 'Running')");
        });

        model.Entity<Derivative>(d =>
        {
            d.HasOne<StoredFile>().WithMany(x => x.Derivatives).HasForeignKey(x => x.FileId).OnDelete(DeleteBehavior.Restrict);
            d.HasOne(x => x.Blob).WithMany().HasForeignKey(x => x.BlobId).OnDelete(DeleteBehavior.Restrict);
            d.Property(x => x.Kind).HasMaxLength(50);
            d.Property(x => x.Processor).HasMaxLength(100);
            d.Property(x => x.ContentType).HasMaxLength(100);
            d.HasIndex(x => new { x.FileId, x.Kind }).IsUnique();
            d.HasIndex(x => x.BlobId);
            d.HasIndex(x => x.Processor);
        });

        model.Entity<ProcessorRun>(r =>
        {
            r.HasKey(x => new { x.FileId, x.Processor });
            r.HasOne<StoredFile>().WithMany().HasForeignKey(x => x.FileId).OnDelete(DeleteBehavior.Cascade);
            r.Property(x => x.Processor).HasMaxLength(100);
            r.Property(x => x.State).HasConversion<string>().HasMaxLength(20);
            r.Property(x => x.Error).HasMaxLength(2000);
            r.Property(x => x.SkipReason).HasMaxLength(20);
            r.Property(x => x.ErrorKind).HasMaxLength(20);
            r.HasIndex(x => new { x.Processor, x.Version });
        });

        model.Entity<ProcessorSetting>(s =>
        {
            s.HasKey(x => x.Processor);
            s.Property(x => x.Processor).HasMaxLength(100);
            s.Property(x => x.Options).HasMaxLength(4000);
            s.HasOne<Avenvail.Api.Connections.Connection>().WithMany().HasForeignKey(x => x.ConnectionId).OnDelete(DeleteBehavior.SetNull);
        });

        model.Entity<UserPreference>(p =>
        {
            p.HasKey(x => new { x.UserId, x.Key });
            p.HasOne<User>().WithMany().HasForeignKey(x => x.UserId).OnDelete(DeleteBehavior.Cascade);
            p.Property(x => x.Key).HasMaxLength(100);
            p.Property(x => x.Value).HasMaxLength(4000);
        });

        model.Entity<AuditEvent>(a =>
        {
            a.HasIndex(x => x.CreatedAt);
            a.Property(x => x.Action).HasMaxLength(50);
        });

        FileEmail.Configure(model);
        WorkflowModel.Configure(model);
        MailboxModel.Configure(model);
        Connections.ConnectionModel.Configure(model);
        Connections.HostedAuthorization.Configure(model);
        Ai.AiModelCatalog.Configure(model);
        FileData.FileDataModel.Configure(model);
        Transcription.TranscriptionModel.Configure(model);
        Media.MediaEncodeModel.Configure(model);
        Imports.ImportModel.Configure(model);
        Watching.WatchedFolderModel.Configure(model);
    }

    /// <summary>All timestamps are UTC; SQLite loses DateTimeKind, so restore it on read.</summary>
    protected override void ConfigureConventions(ModelConfigurationBuilder configuration)
    {
        configuration.Properties<DateTime>().HaveConversion<UtcDateTimeConverter>();
        configuration.Properties<DateTime?>().HaveConversion<UtcDateTimeConverter>();
    }

    private sealed class UtcDateTimeConverter() : ValueConverter<DateTime, DateTime>(
        v => v.ToUniversalTime(),
        v => DateTime.SpecifyKind(v, DateTimeKind.Utc));
}
