using System.Diagnostics;
using System.Globalization;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Avenvail.Api.Configuration;
using Avenvail.Api.Connections;
using Avenvail.Api.Data;
using Avenvail.Api.Jobs;
using Avenvail.Plugins;
using Avenvail.Plugins.Capabilities;
using Avenvail.Plugins.Connections;
using Avenvail.Plugins.Workflows;

namespace Avenvail.Api.Workflows;

/// <summary>When a connection's mailbox is checked for new mail, and how the last check went.</summary>
public sealed class Mailbox
{
    public Guid ConnectionId { get; init; }
    public DateTime NextCheckAt { get; set; }
    /// <summary>The last check that signed in and read the folders.</summary>
    public DateTime? LastCheckedAt { get; set; }
    /// <summary>Why the last check failed, or null when it didn't.</summary>
    public string? ErrorCode { get; set; }
    /// <summary>Refused sign-ins in a row.</summary>
    public int SignInFailures { get; set; }
    /// <summary>Set when too many sign-ins were refused. Checks go on once the connection is changed or passes a test.</summary>
    public DateTime? PausedAt { get; set; }
    /// <summary>The connection's revision at the last check.</summary>
    public int ConnectionRevision { get; set; }
}

/// <summary>How far an enabled workflow has read its folder. The row exists only while the workflow is enabled.</summary>
public sealed class EmailCursor
{
    public Guid WorkflowId { get; init; }
    /// <summary>New whenever the workflow starts over from now, so a check that began before can't move it.</summary>
    public Guid Id { get; set; } = Guid.CreateVersion7();
    public Guid RevisionId { get; set; }
    public Guid ConnectionId { get; set; }
    public required string Folder { get; set; }
    /// <summary>The <see cref="IEmailInboxClient.Account"/> the position belongs to.</summary>
    public string? Account { get; set; }
    /// <summary>The folder's UIDVALIDITY, or null until the first check finds the end of the folder.</summary>
    public uint? Validity { get; set; }
    public uint Uid { get; set; }
    /// <summary>Why the folder can't be read. <see cref="Reset"/> stops the workflow until its owner continues from now; anything else is tried again.</summary>
    public string? ErrorCode { get; set; }

    public const string Reset = "mailbox_reset";
}

public enum PendingEmailState
{
    Waiting,
    Failed,
}

/// <summary>A matching email whose run hasn't started. It starts with the revision that was published when it was found.</summary>
public sealed class PendingEmail
{
    public Guid Id { get; init; } = Guid.CreateVersion7();
    public Guid WorkflowId { get; init; }
    public Guid RevisionId { get; init; }
    public Guid ConnectionId { get; init; }
    public required string Account { get; init; }
    public required string Folder { get; init; }
    public uint Validity { get; init; }
    public uint Uid { get; init; }
    public long Size { get; init; }
    public DateTime? ReceivedAt { get; init; }
    public PendingEmailState State { get; set; } = PendingEmailState.Waiting;
    public int Attempts { get; set; }
    public DateTime NextAttemptAt { get; set; } = DateTime.UtcNow;
    public string? ErrorCode { get; set; }
    public string? ErrorMessage { get; set; }
    public DateTime CreatedAt { get; init; } = DateTime.UtcNow;
}

public static class MailboxModel
{
    public static void Configure(ModelBuilder model)
    {
        model.Entity<Mailbox>(m =>
        {
            m.ToTable("Mailboxes");
            m.HasKey(x => x.ConnectionId);
            m.HasOne<Connection>().WithOne().HasForeignKey<Mailbox>(x => x.ConnectionId).OnDelete(DeleteBehavior.Cascade);
            m.Property(x => x.ErrorCode).HasMaxLength(100);
        });
        model.Entity<EmailCursor>(c =>
        {
            c.ToTable("EmailCursors");
            c.HasKey(x => x.WorkflowId);
            c.HasOne<Workflow>().WithOne().HasForeignKey<EmailCursor>(x => x.WorkflowId).OnDelete(DeleteBehavior.Cascade);
            c.HasOne<Connection>().WithMany().HasForeignKey(x => x.ConnectionId).OnDelete(DeleteBehavior.Cascade);
            c.Property(x => x.Folder).HasMaxLength(500);
            c.Property(x => x.Account).HasMaxLength(600);
            c.Property(x => x.ErrorCode).HasMaxLength(100);
        });
        model.Entity<PendingEmail>(p =>
        {
            p.ToTable("PendingEmails");
            p.HasOne<Workflow>().WithMany().HasForeignKey(x => x.WorkflowId).OnDelete(DeleteBehavior.Cascade);
            p.HasOne<WorkflowRevision>().WithMany().HasForeignKey(x => x.RevisionId).OnDelete(DeleteBehavior.Cascade);
            p.HasOne<Connection>().WithMany().HasForeignKey(x => x.ConnectionId).OnDelete(DeleteBehavior.Cascade);
            p.Property(x => x.Folder).HasMaxLength(500);
            p.Property(x => x.Account).HasMaxLength(600);
            p.Property(x => x.State).HasConversion<string>().HasMaxLength(20);
            p.Property(x => x.ErrorCode).HasMaxLength(100);
            p.Property(x => x.ErrorMessage).HasMaxLength(2000);
            p.HasIndex(x => new { x.WorkflowId, x.ConnectionId, x.Account, x.Folder, x.Validity, x.Uid }).IsUnique();
            p.HasIndex(x => new { x.ConnectionId, x.State, x.NextAttemptAt });
        });
    }
}

/// <summary>Wakes <see cref="MailboxService"/> early, such as when a workflow is turned on.</summary>
public sealed class MailboxSignal
{
    private readonly SemaphoreSlim _wake = new(0, 1);

    public void Wake()
    {
        try
        {
            _wake.Release();
        }
        catch (SemaphoreFullException)
        {
        }
    }

    public Task WaitAsync(TimeSpan timeout, CancellationToken ct) => _wake.WaitAsync(timeout, ct);
}

/// <summary>Keeps each enabled workflow's <see cref="EmailCursor"/> in step with what's published, and queues checks that are due.</summary>
public sealed class MailboxScheduler(AvenvailDbContext db, JobQueue queue, MailboxSignal signal)
{
    /// <summary>Workflows that take mail: enabled, with an owner who can sign in.</summary>
    public static IQueryable<Workflow> Active(AvenvailDbContext db) =>
        db.Workflows.Where(w => w.Enabled && w.DeletedAt == null && w.PublishedRevisionId != null &&
            db.Users.Any(u => u.Id == w.OwnerId && u.DisabledAt == null && u.DeletedAt == null));

    public async Task<int> TickAsync(DateTime now, CancellationToken ct)
    {
        await SyncAsync(now, ct);
        var reading = db.Set<EmailCursor>().Where(c => c.ErrorCode != EmailCursor.Reset).Select(c => c.ConnectionId);
        var delivering = db.Set<PendingEmail>()
            .Where(p => p.State == PendingEmailState.Waiting && p.NextAttemptAt <= now && Active(db).Any(w => w.Id == p.WorkflowId))
            .Select(p => p.ConnectionId);
        var due = await (
            from connection in db.Set<Connection>().AsNoTracking().Where(c => reading.Contains(c.Id) || delivering.Contains(c.Id))
            join m in db.Set<Mailbox>().AsNoTracking() on connection.Id equals m.ConnectionId into mailboxes
            from mailbox in mailboxes.DefaultIfEmpty()
            select new { connection.Id, connection.Revision, connection.LastTestedAt, connection.LastTestStatus, Mailbox = mailbox }).ToListAsync(ct);
        var queued = 0;
        foreach (var item in due)
        {
            if (item.Mailbox is { PausedAt: { } paused })
            {
                if (item.Revision == item.Mailbox.ConnectionRevision && !(item.LastTestedAt > paused && item.LastTestStatus is "passed" or "warning"))
                {
                    continue;
                }
                await db.Set<Mailbox>().Where(m => m.ConnectionId == item.Id).ExecuteUpdateAsync(s => s
                    .SetProperty(m => m.PausedAt, (DateTime?)null)
                    .SetProperty(m => m.SignInFailures, MailboxCheckJob.MaxSignInFailures - 1), ct);
            }
            else if (item.Mailbox?.NextCheckAt > now)
            {
                continue;
            }
            await queue.EnqueueAsync(MailboxCheckJob.Type, new MailboxCheckJob.Payload(item.Id), $"mailbox:{item.Id}", ct: ct);
            queued++;
        }
        return queued;
    }

    /// <summary>
    /// Adds a cursor for each workflow that was turned on, starts over the ones whose connection or folder changed, and
    /// removes the ones that no longer apply. Publishing any other change keeps the place in the folder.
    /// </summary>
    public async Task SyncAsync(DateTime now, CancellationToken ct)
    {
        var (stale, changed) = await DifferencesAsync(ct);
        if (stale.Count + changed.Count == 0)
        {
            return;
        }
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        (stale, changed) = await DifferencesAsync(ct);
        await db.Set<EmailCursor>().Where(c => stale.Contains(c.WorkflowId)).ExecuteDeleteAsync(ct);
        foreach (var (workflowId, ownerId, revisionId) in changed)
        {
            var settings = EmailReceivedTrigger.Read((await WorkflowEngine.LoadRevisionAsync(db, revisionId, ct)).Definition.Trigger.Settings);
            var (connectionId, folder) = (settings.Connection.Id, settings.Folder.Trim());
            var cursor = await db.Set<EmailCursor>().SingleOrDefaultAsync(c => c.WorkflowId == workflowId, ct);
            if (!await db.Set<Connection>().AnyAsync(c => c.Id == connectionId && c.OwnerId == ownerId, ct))
            {
                if (cursor is not null)
                {
                    db.Remove(cursor);
                }
                continue;
            }
            if (cursor is null || cursor.ConnectionId != connectionId || cursor.Folder != folder)
            {
                if (cursor is null)
                {
                    cursor = new EmailCursor { WorkflowId = workflowId, Folder = folder };
                    db.Add(cursor);
                }
                cursor.ConnectionId = connectionId;
                cursor.Folder = folder;
                StartOver(cursor);
                await CheckSoonAsync(connectionId, now, ct);
            }
            cursor.RevisionId = revisionId;
        }
        await db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);
        db.ChangeTracker.Clear();
    }

    private async Task<(List<Guid> Stale, List<(Guid WorkflowId, Guid OwnerId, Guid RevisionId)> Changed)> DifferencesAsync(CancellationToken ct)
    {
        var active = await Active(db)
            .Where(w => db.WorkflowRevisions.Any(r => r.Id == w.PublishedRevisionId && r.TriggerType.StartsWith(EmailReceivedTrigger.TypeId + "@")))
            .Select(w => new { w.Id, w.OwnerId, RevisionId = w.PublishedRevisionId!.Value })
            .ToListAsync(ct);
        var cursors = await db.Set<EmailCursor>().AsNoTracking().ToDictionaryAsync(c => c.WorkflowId, c => c.RevisionId, ct);
        return ([.. cursors.Keys.Except(active.Select(a => a.Id))],
            [.. active.Where(a => cursors.GetValueOrDefault(a.Id) != a.RevisionId).Select(a => (a.Id, a.OwnerId, a.RevisionId))]);
    }

    private static void StartOver(EmailCursor cursor)
    {
        cursor.Id = Guid.CreateVersion7();
        cursor.Account = null;
        cursor.Validity = null;
        cursor.Uid = 0;
        cursor.ErrorCode = null;
    }

    private Task CheckSoonAsync(Guid connectionId, DateTime now, CancellationToken ct) =>
        db.Set<Mailbox>().Where(m => m.ConnectionId == connectionId && m.NextCheckAt > now).ExecuteUpdateAsync(s => s.SetProperty(m => m.NextCheckAt, now), ct);

    /// <summary>Forgets the workflow's place, so that turning it on again starts from then. Mail already waiting is kept.</summary>
    public Task StopAsync(Guid workflowId, CancellationToken ct) => db.Set<EmailCursor>().Where(c => c.WorkflowId == workflowId).ExecuteDeleteAsync(ct);

    /// <summary>Removes the workflow's waiting and failed mail, or only one of them. Runs that already started go on.</summary>
    public Task DiscardAsync(Guid workflowId, PendingEmailState? state, CancellationToken ct) =>
        db.Set<PendingEmail>().Where(p => p.WorkflowId == workflowId && (state == null || p.State == state)).ExecuteDeleteAsync(ct);

    /// <summary>Takes up a workflow stopped by <see cref="EmailCursor.Reset"/> with mail that arrives from now on. Returns whether it was stopped.</summary>
    public async Task<bool> ContinueFromNowAsync(Guid workflowId, CancellationToken ct)
    {
        var cursor = await db.Set<EmailCursor>().SingleOrDefaultAsync(c => c.WorkflowId == workflowId && c.ErrorCode == EmailCursor.Reset, ct);
        if (cursor is null)
        {
            return false;
        }
        StartOver(cursor);
        await db.SaveChangesAsync(ct);
        await CheckSoonAsync(cursor.ConnectionId, DateTime.UtcNow, ct);
        signal.Wake();
        return true;
    }
}

/// <summary>
/// Checks one mailbox with one sign-in: puts new matching mail on the waiting list of every workflow that reads it, then
/// starts runs for the mail that waits. Every step is recorded as it's done, so a check that stops anywhere goes on from there.
/// </summary>
public sealed class MailboxCheckJob(
    AvenvailDbContext db,
    MailboxScheduler scheduler,
    ConnectionService connections,
    WorkflowStarter starter,
    StagingAccounting staging,
    IOptions<AvenvailOptions> options,
    ILogger<MailboxCheckJob> logger) : IJobHandler
{
    public const string Type = "mailbox.check";
    public const int MaxSignInFailures = 3;
    public const int MaxAttempts = 8;

    /// <summary>A check starts nothing new after this long, so one mailbox can't keep a worker. The rest follows in the next check, right away.</summary>
    private static readonly TimeSpan Budget = TimeSpan.FromMinutes(5);

    private const int PageSize = 100;
    private const int MaxConnectionFailures = 3;

    private static readonly TimeSpan MaxRetryDelay = TimeSpan.FromHours(6);

    public sealed record Payload(Guid ConnectionId);

    private WorkflowEngineOptions Options => options.Value.Workflows;

    private readonly Stopwatch _elapsed = Stopwatch.StartNew();
    private bool _unfinished;
    private int _connectionFailures;
    private string? _connectionError;

    public async Task RunAsync(JobContext job, CancellationToken ct)
    {
        var connectionId = System.Text.Json.JsonSerializer.Deserialize<Payload>(job.Payload)!.ConnectionId;
        var now = DateTime.UtcNow;
        await scheduler.SyncAsync(now, ct);
        var entity = await db.Set<Connection>().AsNoTracking().SingleOrDefaultAsync(c => c.Id == connectionId, ct);
        if (entity is null || await db.Set<Mailbox>().AnyAsync(m => m.ConnectionId == connectionId && m.PausedAt != null, ct))
        {
            return;
        }
        var next = now + Options.EmailCheckInterval;
        await db.Database.ExecuteSqlAsync($"""
            INSERT INTO "Mailboxes" ("ConnectionId", "NextCheckAt", "SignInFailures", "ConnectionRevision") VALUES ({connectionId}, {next}, 0, {entity.Revision})
            ON CONFLICT ("ConnectionId") DO UPDATE SET "NextCheckAt" = excluded."NextCheckAt", "ConnectionRevision" = excluded."ConnectionRevision"
            """, ct);

        string? error = null;
        try
        {
            if (await connections.ResolveAsync(entity, ct) is not { } resolved || !ConnectionService.Offers(resolved.Type, entity, EmailInbox.CapabilityKey))
            {
                error = "connection_unavailable";
            }
            else
            {
                await using var lease = ConnectionClientLease.Create(connections, resolved, connections.Registry.Capability(EmailInbox.CapabilityKey)!);
                await CheckAsync(connectionId, (IEmailInboxClient)lease.Client, resolved.ServerMark, ct);
                error = _connectionError;
            }
        }
        catch (RetryLaterException e)
        {
            error = e.Code;
            next = e.RetryAt > next ? e.RetryAt : next;
        }
        catch (NodeException e)
        {
            error = e.Code;
        }
        if (error is not null)
        {
            logger.LogWarning("Checking the mailbox of connection {ConnectionId} failed: {Code}", connectionId, error);
        }
        await RecordAsync(connectionId, error, _unfinished && error is null ? DateTime.UtcNow : next, ct);
    }

    private async Task RecordAsync(Guid connectionId, string? error, DateTime next, CancellationToken ct)
    {
        var mailbox = await db.Set<Mailbox>().SingleOrDefaultAsync(m => m.ConnectionId == connectionId, ct);
        if (mailbox is null)
        {
            return;
        }
        // A workflow turned on during the check may have asked for another one sooner.
        if (mailbox.NextCheckAt > DateTime.UtcNow)
        {
            mailbox.NextCheckAt = next;
        }
        mailbox.ErrorCode = error;
        if (error is null)
        {
            mailbox.LastCheckedAt = DateTime.UtcNow;
            mailbox.SignInFailures = 0;
        }
        else if (error == "connection_auth_failed" && ++mailbox.SignInFailures >= MaxSignInFailures)
        {
            mailbox.PausedAt = DateTime.UtcNow;
            logger.LogWarning("Connection {ConnectionId} was refused {Count} times in a row. Its mailbox isn't checked until the connection is changed or passes a test", connectionId, mailbox.SignInFailures);
        }
        await db.SaveChangesAsync(ct);
    }

    private async Task CheckAsync(Guid connectionId, IEmailInboxClient client, string serverMark, CancellationToken ct)
    {
        await FollowAccountAsync(connectionId, client.Account, ct);
        var cursors = await db.Set<EmailCursor>().AsNoTracking().Where(c => c.ConnectionId == connectionId && c.ErrorCode != EmailCursor.Reset).ToListAsync(ct);
        foreach (var folder in cursors.GroupBy(c => (c.Folder, c.Validity)))
        {
            var group = folder.ToList();
            try
            {
                if (folder.Key.Validity is null)
                {
                    await StartFromEndAsync(client, folder.Key.Folder, group, ct);
                }
                else
                {
                    await ReadAsync(client, folder.Key.Folder, group, serverMark, ct);
                }
                await SetErrorAsync(group, null, ct);
                _connectionFailures = 0;
            }
            catch (NodeException e)
            {
                await SetErrorAsync(group, e.Code, ct);
                if (Lost(e))
                {
                    return;
                }
            }
        }
        await DeliverAsync(connectionId, client, ct);
    }

    /// <summary>
    /// Whether the check should end: at once when the server can't be reached or refuses the sign-in, and after a few
    /// failures in a row when the connection drops, since one folder or message can be what makes it drop.
    /// </summary>
    private bool Lost(NodeException e)
    {
        if (e.Code is "connection_lost" or "connection_timeout")
        {
            if (++_connectionFailures < MaxConnectionFailures)
            {
                return false;
            }
        }
        else if (!e.Code.StartsWith("connection_", StringComparison.Ordinal))
        {
            _connectionFailures = 0;
            return false;
        }
        _connectionError = e.Code;
        return true;
    }

    /// <summary>When the connection opens another mailbox than before, its workflows start from now, and mail waiting in the old one can't be fetched.</summary>
    private async Task FollowAccountAsync(Guid connectionId, string account, CancellationToken ct)
    {
        foreach (var cursor in await db.Set<EmailCursor>().AsNoTracking().Where(c => c.ConnectionId == connectionId && c.Account != null && c.Account != account).ToListAsync(ct))
        {
            var id = Guid.CreateVersion7();
            await db.Set<EmailCursor>().Where(c => c.Id == cursor.Id).ExecuteUpdateAsync(s => s
                .SetProperty(c => c.Id, id)
                .SetProperty(c => c.Account, (string?)null)
                .SetProperty(c => c.Validity, (uint?)null)
                .SetProperty(c => c.Uid, 0u)
                .SetProperty(c => c.ErrorCode, (string?)null), ct);
        }
        await db.Set<PendingEmail>().Where(p => p.ConnectionId == connectionId && p.Account != account && p.State == PendingEmailState.Waiting).ExecuteUpdateAsync(s => s
            .SetProperty(p => p.State, PendingEmailState.Failed)
            .SetProperty(p => p.ErrorCode, "mailbox_changed")
            .SetProperty(p => p.ErrorMessage, "The connection now opens another mailbox."), ct);
    }

    private Task SetErrorAsync(List<EmailCursor> cursors, string? code, CancellationToken ct)
    {
        var ids = cursors.Where(c => c.ErrorCode != code).Select(c => c.Id).ToList();
        return ids.Count == 0 ? Task.CompletedTask : db.Set<EmailCursor>().Where(c => ids.Contains(c.Id)).ExecuteUpdateAsync(s => s.SetProperty(c => c.ErrorCode, code), ct);
    }

    private async Task StartFromEndAsync(IEmailInboxClient client, string folder, List<EmailCursor> cursors, CancellationToken ct)
    {
        var end = await client.GetEndAsync(folder, ct);
        var ids = cursors.Select(c => c.Id).ToList();
        await db.Set<EmailCursor>().Where(c => ids.Contains(c.Id)).ExecuteUpdateAsync(s => s
            .SetProperty(c => c.Account, client.Account)
            .SetProperty(c => c.Validity, end.Validity)
            .SetProperty(c => c.Uid, end.Uid), ct);
    }

    /// <summary>Reads what's new for the cursor that is furthest behind. The others skip what they've seen.</summary>
    private async Task ReadAsync(IEmailInboxClient client, string folder, List<EmailCursor> cursors, string serverMark, CancellationToken ct)
    {
        var after = new InboxPosition(cursors[0].Validity!.Value, cursors.Min(c => c.Uid));
        while (true)
        {
            var page = await client.ReadHeadersAsync(folder, after, PageSize, ct);
            foreach (var cursor in cursors.Where(c => c.Uid < page.Next.Uid))
            {
                await QueueAsync(cursor, client.Account, page, serverMark, ct);
                cursor.Uid = page.Next.Uid;
            }
            if (!page.More || page.Next.Uid <= after.Uid)
            {
                return;
            }
            if (_elapsed.Elapsed > Budget)
            {
                _unfinished = true;
                return;
            }
            after = page.Next;
        }
    }

    /// <summary>
    /// Moves the cursor past the page and puts its matches on the waiting list, in one transaction. Does nothing when the
    /// workflow was turned off, published again or started over meanwhile: the next check reads the page again if it still applies.
    /// </summary>
    private async Task QueueAsync(EmailCursor cursor, string account, InboxPage page, string serverMark, CancellationToken ct)
    {
        var settings = EmailReceivedTrigger.Read((await WorkflowEngine.LoadRevisionAsync(db, cursor.RevisionId, ct)).Definition.Trigger.Settings);
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        var moved = await db.Set<EmailCursor>()
            .Where(c => c.Id == cursor.Id && c.Uid == cursor.Uid && MailboxScheduler.Active(db).Any(w => w.Id == c.WorkflowId && w.PublishedRevisionId == cursor.RevisionId))
            .ExecuteUpdateAsync(s => s.SetProperty(c => c.Uid, page.Next.Uid), ct);
        if (moved == 0)
        {
            return;
        }
        PendingEmail Pending(InboxPosition position, InboxHeaders? headers) => new()
        {
            WorkflowId = cursor.WorkflowId,
            RevisionId = cursor.RevisionId,
            ConnectionId = cursor.ConnectionId,
            Account = account,
            Folder = cursor.Folder,
            Validity = position.Validity,
            Uid = position.Uid,
            Size = headers?.Size ?? 0,
            ReceivedAt = headers?.ReceivedAt?.UtcDateTime,
        };
        foreach (var message in page.Messages.Where(m => m.Position.Uid > cursor.Uid && m.ServerMark != serverMark))
        {
            if (EmailReceivedTrigger.MatchesHeaders(settings, message.From, message.To.Concat(message.Cc), message.Subject))
            {
                db.Add(Pending(message.Position, message));
            }
        }
        foreach (var position in page.Unreadable.Where(p => p.Uid > cursor.Uid))
        {
            var pending = Pending(position, null);
            pending.State = PendingEmailState.Failed;
            pending.ErrorCode = "message_unreadable";
            pending.ErrorMessage = "The mail server can't give this message in a readable form.";
            db.Add(pending);
        }
        await db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);
        db.ChangeTracker.Clear();
    }

    private async Task DeliverAsync(Guid connectionId, IEmailInboxClient client, CancellationToken ct)
    {
        var now = DateTime.UtcNow;
        var due = await db.Set<PendingEmail>()
            .Where(p => p.ConnectionId == connectionId && p.State == PendingEmailState.Waiting && p.NextAttemptAt <= now && MailboxScheduler.Active(db).Any(w => w.Id == p.WorkflowId))
            .OrderBy(p => p.CreatedAt).ThenBy(p => p.Uid).Select(p => p.Id).ToListAsync(ct);
        var tooFull = 0;
        foreach (var id in due)
        {
            if (_elapsed.Elapsed > Budget)
            {
                _unfinished = true;
                return;
            }
            var pending = await db.Set<PendingEmail>().AsNoTracking().SingleOrDefaultAsync(p => p.Id == id, ct);
            if (pending is null || await MailboxScheduler.Active(db).AsNoTracking().SingleOrDefaultAsync(w => w.Id == pending.WorkflowId, ct) is not { } workflow)
            {
                continue;
            }
            if (pending.Size > Math.Min(Options.MaxStagingBytes, Options.MaxStagingBytesPerUser))
            {
                await FailAsync(pending, "email_too_large", "This email is larger than Avenvail's temporary storage.", ct);
                continue;
            }
            if (!await staging.FitsAsync(workflow.OwnerId, pending.Size, ct))
            {
                // Smaller mail behind it may still fit.
                if (++tooFull == 20)
                {
                    return;
                }
                continue;
            }
            StartOutcome outcome;
            try
            {
                outcome = await StartAsync(workflow, pending, client, ct);
                _connectionFailures = 0;
            }
            catch (IOException e)
            {
                logger.LogWarning("An email for workflow {WorkflowId} couldn't be kept in temporary storage ({Error}). It waits", workflow.Id, e.GetType().Name);
                return;
            }
            catch (NodeException e)
            {
                db.ChangeTracker.Clear();
                if (e.Code.StartsWith("connection_", StringComparison.Ordinal) && e.Code is not ("connection_lost" or "connection_timeout"))
                {
                    _connectionError = e.Code;
                    return;
                }
                await TriedAsync(pending, e.Code, e.Message, e.Retryable || e.Code == "mailbox_folder_missing", ct);
                if (Lost(e))
                {
                    return;
                }
                continue;
            }
            catch (Exception e) when (e is not (OperationCanceledException or RetryLaterException))
            {
                db.ChangeTracker.Clear();
                logger.LogError("Starting workflow {WorkflowId} on an email threw {Error}, whose message is left out because it may quote the email:\n{StackTrace}", workflow.Id, e.GetType().Name, e.StackTrace);
                await TriedAsync(pending, "engine_error", "Starting the run failed. The server log has the details.", true, ct);
                continue;
            }
            db.ChangeTracker.Clear();
            if (outcome == StartOutcome.LimitReached)
            {
                return;
            }
            if (outcome is StartOutcome.Duplicate or StartOutcome.Filtered)
            {
                await db.Set<PendingEmail>().Where(p => p.Id == pending.Id).ExecuteDeleteAsync(ct);
            }
        }
    }

    private async Task<StartOutcome> StartAsync(Workflow workflow, PendingEmail pending, IEmailInboxClient client, CancellationToken ct)
    {
        var revision = await WorkflowEngine.LoadRevisionAsync(db, pending.RevisionId, ct);
        var started = await starter.StartEmailAsync(workflow, revision,
            (target, token) => client.CopyMessageAsync(pending.Folder, new InboxPosition(pending.Validity, pending.Uid), target, Options.EmailMaxMessageBytes, token),
            pending.ReceivedAt, EventId(pending), null, ct,
            async token => await db.Set<PendingEmail>().Where(p => p.Id == pending.Id && MailboxScheduler.Active(db).Any(w => w.Id == p.WorkflowId)).ExecuteDeleteAsync(token) == 1);
        return started.Outcome;
    }

    /// <summary>The same for the same message of the same mailbox, so it starts the workflow once.</summary>
    private static Guid EventId(PendingEmail pending) =>
        TriggerFiles.EventId(pending.WorkflowId, string.Create(CultureInfo.InvariantCulture, $"mail:{pending.ConnectionId:N}:{pending.Account}:{pending.Folder}:{pending.Validity}:{pending.Uid}"));

    private Task TriedAsync(PendingEmail pending, string code, string message, bool again, CancellationToken ct)
    {
        var attempts = pending.Attempts + 1;
        if (!again || attempts >= MaxAttempts)
        {
            return FailAsync(pending, code, message, ct);
        }
        var delay = Options.EmailCheckInterval * Math.Pow(3, attempts - 1);
        var next = DateTime.UtcNow + (delay < MaxRetryDelay ? delay : MaxRetryDelay);
        return db.Set<PendingEmail>().Where(p => p.Id == pending.Id).ExecuteUpdateAsync(s => s
            .SetProperty(p => p.Attempts, attempts)
            .SetProperty(p => p.NextAttemptAt, next)
            .SetProperty(p => p.ErrorCode, code)
            .SetProperty(p => p.ErrorMessage, message), ct);
    }

    private Task FailAsync(PendingEmail pending, string code, string message, CancellationToken ct) =>
        db.Set<PendingEmail>().Where(p => p.Id == pending.Id).ExecuteUpdateAsync(s => s
            .SetProperty(p => p.State, PendingEmailState.Failed)
            .SetProperty(p => p.Attempts, pending.Attempts + 1)
            .SetProperty(p => p.ErrorCode, code)
            .SetProperty(p => p.ErrorMessage, message), ct);
}

public sealed class MailboxService(IServiceScopeFactory scopes, MailboxSignal signal, IOptions<AvenvailOptions> options, ILogger<MailboxService> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (options.Value.Jobs.Workers == 0)
        {
            return;
        }
        await Task.Yield();
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await using var scope = scopes.CreateAsyncScope();
                await scope.ServiceProvider.GetRequiredService<MailboxScheduler>().TickAsync(DateTime.UtcNow, stoppingToken);
            }
            catch (Exception e) when (e is not OperationCanceledException)
            {
                logger.LogWarning(e, "Looking for mailboxes to check failed");
            }
            await signal.WaitAsync(options.Value.Workflows.ScheduleCheckInterval, stoppingToken);
        }
    }
}
