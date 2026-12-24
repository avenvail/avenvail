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
    /// <summary>When a check last found an email that passes every filter.</summary>
    public DateTime? MatchedAt { get; set; }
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

    public Task<bool> WaitAsync(TimeSpan timeout, CancellationToken ct) => _wake.WaitAsync(timeout, ct);
}

/// <summary>Keeps each enabled workflow's <see cref="EmailCursor"/> in step with what's published, and queues checks that are due.</summary>
public sealed class MailboxScheduler(AvenvailDbContext db, JobQueue queue, MailboxSignal signal)
{
    /// <summary>Workflows that take mail: enabled, with an owner who can sign in.</summary>
    public static IQueryable<Workflow> Active(AvenvailDbContext db) =>
        db.Workflows.Where(w => w.Enabled && w.DeletedAt == null && w.PublishedRevisionId != null &&
            db.Users.Any(u => u.Id == w.OwnerId && u.DisabledAt == null && u.DeletedAt == null));

    /// <summary>Whether a mailbox was due while its last check was still finishing, so the next tick should come soon.</summary>
    public bool Busy { get; private set; }

    public async Task<int> TickAsync(DateTime now, CancellationToken ct)
    {
        Busy = false;
        await SyncAsync(now, ct);
        var reading = db.Set<EmailCursor>().Where(c => c.ErrorCode != EmailCursor.Reset).Select(c => c.ConnectionId);
        var delivering = db.Set<PendingEmail>()
            .Where(p => p.State == PendingEmailState.Waiting && p.NextAttemptAt <= now && Active(db).Any(w => w.Id == p.WorkflowId))
            .Select(p => p.ConnectionId);
        var due = await (
            from connection in db.Set<Connection>().AsNoTracking().Where(c => reading.Contains(c.Id) || delivering.Contains(c.Id))
            join m in db.Set<Mailbox>().AsNoTracking() on connection.Id equals m.ConnectionId into mailboxes
            from mailbox in mailboxes.DefaultIfEmpty()
            select new { Connection = connection, Mailbox = mailbox }).ToListAsync(ct);
        var queued = 0;
        foreach (var item in due)
        {
            if (item.Mailbox?.PausedAt is not null)
            {
                if (IsPaused(item.Mailbox, item.Connection))
                {
                    continue;
                }
                await ResumeAsync(item.Connection.Id, ct);
            }
            else if (item.Mailbox?.NextCheckAt > now)
            {
                continue;
            }
            var job = await queue.EnqueueAsync(MailboxCheckJob.Type, new MailboxCheckJob.Payload(item.Connection.Id), MailboxCheckJob.Key(item.Connection.Id), ct: ct);
            Busy |= job.State == JobState.Running;
            queued++;
        }
        return queued;
    }

    /// <summary>Whether sign-ins are paused, and the connection hasn't been changed or passed a test since.</summary>
    public static bool IsPaused(Mailbox? mailbox, Connection connection) =>
        mailbox?.PausedAt is { } paused && connection.Revision == mailbox.ConnectionRevision
        && !(connection.LastTestedAt > paused && connection.LastTestStatus is "passed" or "warning");

    /// <summary>Ends the pause. One more refused sign-in starts it again.</summary>
    private Task ResumeAsync(Guid connectionId, CancellationToken ct) =>
        db.Set<Mailbox>().Where(m => m.ConnectionId == connectionId).ExecuteUpdateAsync(s => s
            .SetProperty(m => m.PausedAt, (DateTime?)null)
            .SetProperty(m => m.SignInFailures, MailboxCheckJob.MaxSignInFailures - 1), ct);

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
        cursor.MatchedAt = null;
        cursor.ErrorCode = null;
    }

    private Task CheckSoonAsync(Guid connectionId, DateTime now, CancellationToken ct) =>
        db.Set<Mailbox>().Where(m => m.ConnectionId == connectionId).ExecuteUpdateAsync(s => s.SetProperty(m => m.NextCheckAt, now), ct);

    /// <summary>Forgets the workflow's place, so that turning it on again starts from then. Mail already waiting is kept.</summary>
    public Task StopAsync(Guid workflowId, CancellationToken ct) => db.Set<EmailCursor>().Where(c => c.WorkflowId == workflowId).ExecuteDeleteAsync(ct);

    /// <summary>Removes the workflow's waiting and failed mail, only one of them, or one email. Runs that already started go on.</summary>
    public Task DiscardAsync(Guid workflowId, PendingEmailState? state, Guid? emailId, CancellationToken ct) =>
        db.Set<PendingEmail>().Where(p => p.WorkflowId == workflowId && (state == null || p.State == state) && (emailId == null || p.Id == emailId)).ExecuteDeleteAsync(ct);

    /// <summary>
    /// Puts failed mail back on the waiting list, or tries one email again whatever its state. It keeps the version it was
    /// found with, and waits when the workflow is off. Returns how many emails that was.
    /// </summary>
    public async Task<int> RetryAsync(Guid workflowId, Guid? emailId, CancellationToken ct)
    {
        var now = DateTime.UtcNow;
        var emails = db.Set<PendingEmail>().Where(p => p.WorkflowId == workflowId && (emailId == null ? p.State == PendingEmailState.Failed : p.Id == emailId));
        var connections = await emails.Select(p => p.ConnectionId).Distinct().ToListAsync(ct);
        var count = await emails.ExecuteUpdateAsync(s => s
            .SetProperty(p => p.State, PendingEmailState.Waiting)
            .SetProperty(p => p.Attempts, 0)
            .SetProperty(p => p.NextAttemptAt, now)
            .SetProperty(p => p.ErrorCode, (string?)null)
            .SetProperty(p => p.ErrorMessage, (string?)null), ct);
        foreach (var connection in connections)
        {
            await CheckSoonAsync(connection, now, ct);
        }
        signal.Wake();
        return count;
    }

    /// <summary>Queues a check now, unless one is queued or running already. Call <see cref="SyncAsync"/> first.</summary>
    /// <returns>Why there is nothing to check, or null.</returns>
    public async Task<string?> CheckNowAsync(Guid connectionId, CancellationToken ct)
    {
        var mailbox = await db.Set<Mailbox>().AsNoTracking().SingleOrDefaultAsync(m => m.ConnectionId == connectionId && m.PausedAt != null, ct);
        if (mailbox is not null && IsPaused(mailbox, await db.Set<Connection>().AsNoTracking().SingleAsync(c => c.Id == connectionId, ct)))
        {
            return "mail_sign_in_paused";
        }
        if (!await db.Set<EmailCursor>().AnyAsync(c => c.ConnectionId == connectionId && c.ErrorCode != EmailCursor.Reset, ct))
        {
            return "mail_not_read";
        }
        if (mailbox is not null)
        {
            await ResumeAsync(connectionId, ct);
        }
        await queue.EnqueueAsync(MailboxCheckJob.Type, new MailboxCheckJob.Payload(connectionId), MailboxCheckJob.Key(connectionId), ct: ct);
        return null;
    }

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
    MailboxSignal signal,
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

    /// <summary>One check of a connection is queued or running at a time.</summary>
    public static string Key(Guid connectionId) => $"mailbox:{connectionId}";

    private WorkflowEngineOptions Options => options.Value.Workflows;

    private readonly Stopwatch _elapsed = Stopwatch.StartNew();
    private bool _unfinished;
    private int _connectionFailures;
    private string? _connectionError;
    private bool _answered;
    private IReadOnlyCollection<string> _secrets = [];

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
        var scheduled = now + Options.EmailCheckInterval;
        await db.Database.ExecuteSqlAsync($"""
            INSERT INTO "Mailboxes" ("ConnectionId", "NextCheckAt", "SignInFailures", "ConnectionRevision") VALUES ({connectionId}, {scheduled}, 0, {entity.Revision})
            ON CONFLICT ("ConnectionId") DO UPDATE SET "NextCheckAt" = excluded."NextCheckAt", "ConnectionRevision" = excluded."ConnectionRevision"
            """, ct);

        string? error = null;
        DateTime? retryAt = null;
        try
        {
            if (await connections.ResolveAsync(entity, ct) is not { } resolved || !ConnectionService.Offers(resolved.Type, entity, EmailInbox.CapabilityKey))
            {
                error = "connection_unavailable";
            }
            else
            {
                await using var lease = ConnectionClientLease.Create(connections, resolved, connections.Registry.Capability(EmailInbox.CapabilityKey)!);
                _secrets = resolved.Secrets;
                await CheckAsync(connectionId, (IEmailInboxClient)lease.Client, resolved.ServerMark, ct);
                error = _connectionError;
            }
        }
        catch (RetryLaterException e)
        {
            error = e.Code;
            retryAt = e.RetryAt;
        }
        catch (NodeException e)
        {
            error = e.Code;
        }
        if (error is not null)
        {
            logger.LogWarning("Checking the mailbox of connection {ConnectionId} failed: {Code}", connectionId, error);
        }
        await RecordAsync(connectionId, error, scheduled, retryAt, ct);
    }

    private async Task RecordAsync(Guid connectionId, string? error, DateTime scheduled, DateTime? retryAt, CancellationToken ct)
    {
        if (error is not null || _answered)
        {
            await RecordResultAsync(connectionId, error, ct);
        }
        var now = DateTime.UtcNow;
        var next = _unfinished && error is null ? now : now + Options.EmailCheckInterval;
        var row = db.Set<Mailbox>().Where(m => m.ConnectionId == connectionId);
        if (retryAt > next)
        {
            next = retryAt.Value;
        }
        else
        {
            // Anything else in the column means a workflow asked for another check meanwhile.
            row = row.Where(m => m.NextCheckAt == scheduled);
        }
        if (await row.ExecuteUpdateAsync(s => s.SetProperty(m => m.NextCheckAt, next), ct) == 0 || next <= now)
        {
            signal.Wake();
        }
    }

    private async Task RecordResultAsync(Guid connectionId, string? error, CancellationToken ct)
    {
        var mailbox = await db.Set<Mailbox>().SingleOrDefaultAsync(m => m.ConnectionId == connectionId, ct);
        if (mailbox is null)
        {
            return;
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
        if (!await FollowAccountAsync(connectionId, client, ct))
        {
            return;
        }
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
                _answered = true;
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
        if (cursors.Count > 0 && !_answered && !await AnswersAsync(client, cursors[0].Folder, ct))
        {
            return;
        }
        await DeliverAsync(connectionId, client, ct);
    }

    /// <summary>
    /// Whether the check should end: at once when the server can't be reached or refuses the sign-in, and after a few
    /// failures in a row when the connection drops, since one folder or message can be what makes it drop.
    /// </summary>
    private bool Lost(NodeException e)
    {
        if (Dropped(e.Code))
        {
            if (++_connectionFailures < MaxConnectionFailures)
            {
                return false;
            }
        }
        else if (!Unreachable(e.Code))
        {
            _answered |= e.Code != "response_too_large";
            _connectionFailures = 0;
            return false;
        }
        _connectionError = e.Code;
        return true;
    }

    private static bool Dropped(string code) => code is "connection_lost" or "connection_timeout";

    private static bool Unreachable(string code) => !Dropped(code) && (code == "outbound_blocked" || code.StartsWith("connection_", StringComparison.Ordinal));

    /// <summary>Whether the server signs in and answers about the folder. When it doesn't, the check ends without holding it against any mail.</summary>
    private async Task<bool> AnswersAsync(IEmailInboxClient client, string folder, CancellationToken ct)
    {
        try
        {
            await client.GetEndAsync(folder, ct);
        }
        catch (NodeException e) when (e.Code is not ("mailbox_folder_missing" or "provider_error"))
        {
            _connectionError = e.Code;
            return false;
        }
        catch (NodeException)
        {
        }
        _answered = true;
        return true;
    }

    /// <summary>
    /// When the connection opens another mailbox than before, its workflows start from now, and mail waiting in the old one
    /// can't be fetched. Waits until the new one lets Avenvail in, so a mistyped address loses nothing. False when it doesn't.
    /// </summary>
    private async Task<bool> FollowAccountAsync(Guid connectionId, IEmailInboxClient client, CancellationToken ct)
    {
        var account = client.Account;
        var cursors = await db.Set<EmailCursor>().AsNoTracking().Where(c => c.ConnectionId == connectionId && c.Account != null && c.Account != account).ToListAsync(ct);
        var left = db.Set<PendingEmail>().Where(p => p.ConnectionId == connectionId && p.Account != account && p.State == PendingEmailState.Waiting);
        var folder = cursors.FirstOrDefault()?.Folder ?? await left.Select(p => p.Folder).FirstOrDefaultAsync(ct);
        if (folder is null)
        {
            return true;
        }
        if (!await AnswersAsync(client, folder, ct))
        {
            return false;
        }
        foreach (var cursor in cursors)
        {
            var id = Guid.CreateVersion7();
            await db.Set<EmailCursor>().Where(c => c.Id == cursor.Id).ExecuteUpdateAsync(s => s
                .SetProperty(c => c.Id, id)
                .SetProperty(c => c.Account, (string?)null)
                .SetProperty(c => c.Validity, (uint?)null)
                .SetProperty(c => c.Uid, 0u)
                .SetProperty(c => c.MatchedAt, (DateTime?)null)
                .SetProperty(c => c.ErrorCode, (string?)null), ct);
        }
        await left.ExecuteUpdateAsync(s => s
            .SetProperty(p => p.State, PendingEmailState.Failed)
            .SetProperty(p => p.ErrorCode, "mailbox_changed")
            .SetProperty(p => p.ErrorMessage, "The connection now opens another mailbox."), ct);
        return true;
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
        // A server that uses a number twice must not stop the check at the list's unique index.
        var known = await db.Set<PendingEmail>()
            .Where(p => p.WorkflowId == cursor.WorkflowId && p.ConnectionId == cursor.ConnectionId && p.Account == account && p.Folder == cursor.Folder
                && p.Validity == page.Next.Validity && p.Uid > cursor.Uid)
            .Select(p => p.Uid).ToHashSetAsync(ct);
        var matched = false;
        foreach (var message in page.Messages.Where(m => m.Position.Uid > cursor.Uid && m.ServerMark != serverMark && known.Add(m.Position.Uid)))
        {
            if (EmailReceivedTrigger.MatchesHeaders(settings, message.From, message.To.Concat(message.Cc), message.Subject))
            {
                db.Add(Pending(message.Position, message));
                matched |= settings.Attachments == EmailAttachments.Any;
            }
        }
        foreach (var position in page.Unreadable.Where(p => p.Uid > cursor.Uid && known.Add(p.Uid)))
        {
            var pending = Pending(position, null);
            pending.State = PendingEmailState.Failed;
            pending.ErrorCode = "message_unreadable";
            pending.ErrorMessage = "The mail server can't give this message in a readable form.";
            db.Add(pending);
        }
        if (matched)
        {
            var now = DateTime.UtcNow;
            await db.Set<EmailCursor>().Where(c => c.Id == cursor.Id).ExecuteUpdateAsync(s => s.SetProperty(c => c.MatchedAt, now), ct);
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
        if (due.Count > 0 && !_answered && !await AnswersAsync(client, await db.Set<PendingEmail>().Where(p => p.Id == due[0]).Select(p => p.Folder).FirstOrDefaultAsync(ct) ?? "INBOX", ct))
        {
            return;
        }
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
            if (!staging.CanEverFit(pending.Size))
            {
                var tooLarge = StagingAccounting.EmailTooLarge();
                await FailAsync(pending, tooLarge.Code, tooLarge.Message, ct);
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
            long size;
            try
            {
                (outcome, size) = await StartAsync(workflow, pending, client, ct);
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
                if (Unreachable(e.Code))
                {
                    _connectionError = e.Code;
                    return;
                }
                if (Dropped(e.Code) && !await AnswersAsync(client, pending.Folder, ct))
                {
                    return;
                }
                await TriedAsync(pending, e.Code, Redactor.Redact(e.Message, _secrets), e.Retryable || e.Code == "mailbox_folder_missing", ct);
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
                if (size > pending.Size)
                {
                    // With the real size on record, it isn't downloaded again until it fits.
                    await db.Set<PendingEmail>().Where(p => p.Id == pending.Id).ExecuteUpdateAsync(s => s.SetProperty(p => p.Size, size), ct);
                    continue;
                }
                return;
            }
            if (outcome is StartOutcome.Started or StartOutcome.Held)
            {
                await MatchedAsync(pending, ct);
            }
            if (outcome is StartOutcome.Duplicate or StartOutcome.Filtered)
            {
                await db.Set<PendingEmail>().Where(p => p.Id == pending.Id).ExecuteDeleteAsync(ct);
            }
        }
    }

    /// <summary>Records a match for workflows that filter on attachments, which only the downloaded email can tell.</summary>
    private Task MatchedAsync(PendingEmail pending, CancellationToken ct) =>
        db.Set<EmailCursor>()
            .Where(c => c.WorkflowId == pending.WorkflowId && c.ConnectionId == pending.ConnectionId && c.Account == pending.Account && c.Folder == pending.Folder
                && c.Validity == pending.Validity && (c.MatchedAt == null || c.MatchedAt < pending.CreatedAt))
            .ExecuteUpdateAsync(s => s.SetProperty(c => c.MatchedAt, pending.CreatedAt), ct);

    private async Task<(StartOutcome Outcome, long Size)> StartAsync(Workflow workflow, PendingEmail pending, IEmailInboxClient client, CancellationToken ct)
    {
        var revision = await WorkflowEngine.LoadRevisionAsync(db, pending.RevisionId, ct);
        long size = 0;
        var started = await starter.StartEmailAsync(workflow, revision,
            async (target, token) => size = await client.CopyMessageAsync(pending.Folder, new InboxPosition(pending.Validity, pending.Uid), target, Options.EmailMaxMessageBytes, token),
            pending.ReceivedAt, EventId(pending), null, ct,
            async token => await db.Set<PendingEmail>().Where(p => p.Id == pending.Id && MailboxScheduler.Active(db).Any(w => w.Id == p.WorkflowId)).ExecuteDeleteAsync(token) == 1);
        return (started.Outcome, size);
    }

    /// <summary>The same for the same message of the same mailbox, so it starts the workflow once.</summary>
    private static Guid EventId(PendingEmail pending) =>
        EventId(pending.WorkflowId, pending.ConnectionId, pending.Account, pending.Folder, new InboxPosition(pending.Validity, pending.Uid));

    internal static Guid EventId(Guid workflowId, Guid connectionId, string account, string folder, InboxPosition message) =>
        TriggerFiles.EventId(workflowId, string.Create(CultureInfo.InvariantCulture, $"mail:{connectionId:N}:{account}:{folder}:{message.Validity}:{message.Uid}"));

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
    private static readonly TimeSpan BusyInterval = TimeSpan.FromSeconds(1);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (options.Value.Jobs.Workers == 0)
        {
            return;
        }
        await Task.Yield();
        while (!stoppingToken.IsCancellationRequested)
        {
            var busy = false;
            try
            {
                await using var scope = scopes.CreateAsyncScope();
                var scheduler = scope.ServiceProvider.GetRequiredService<MailboxScheduler>();
                await scheduler.TickAsync(DateTime.UtcNow, stoppingToken);
                busy = scheduler.Busy;
            }
            catch (Exception e) when (e is not OperationCanceledException)
            {
                logger.LogWarning(e, "Looking for mailboxes to check failed");
            }
            await signal.WaitAsync(busy ? BusyInterval : options.Value.Workflows.ScheduleCheckInterval, stoppingToken);
        }
    }
}
