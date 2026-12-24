using System.Security.Claims;
using Avenvail.Api.ApiDocs;
using Avenvail.Api.Common;
using Avenvail.Api.Connections;
using Avenvail.Api.Data;
using Avenvail.Api.Files;
using Avenvail.Api.Jobs;
using Avenvail.Api.Library;
using Avenvail.Api.Security;
using Avenvail.Plugins.Capabilities;
using Avenvail.Plugins.Connections;
using Avenvail.Plugins.Documents;
using Avenvail.Plugins.Workflows;
using Microsoft.EntityFrameworkCore;

namespace Avenvail.Api.Workflows;

/// <summary>How the mailboxes behind Email received workflows are doing, for the owner of the workflow and connection only.</summary>
public static class MailEndpoints
{
    public const int MaxListed = 100;

    /// <summary>What an Email received workflow's mail is waiting for.</summary>
    /// <param name="Waiting">Matching emails whose run hasn't started. They're held while the workflow is off.</param>
    /// <param name="Failed">Emails that couldn't start a run.</param>
    /// <param name="Problem">Why no new mail comes in: <c>mailbox_reset</c> until the owner continues from now, <c>sign_in_paused</c> until the connection is fixed, or the last check's error code.</param>
    /// <param name="ConnectionId">The mailbox the workflow reads, or null while it's off.</param>
    /// <param name="LastCheckedAt">The last check that read the mailbox, or null before the first one for this workflow.</param>
    /// <param name="NextCheckAt">Null while no check is planned.</param>
    /// <param name="LastMatchAt">When a check last found a matching email, or null when none has since the workflow was turned on.</param>
    /// <param name="Checking">Whether a check is queued or running.</param>
    public sealed record MailStatus(int Waiting, int Failed, string? Problem, Guid? ConnectionId, DateTime? LastCheckedAt, DateTime? NextCheckAt, DateTime? LastMatchAt, bool Checking);

    /// <param name="NextAttemptAt">When it's tried again after an error. Null when it isn't, or when it hasn't been tried.</param>
    public sealed record PendingEmailItem(
        Guid Id, [property: ApiValues("waiting", "failed")] string State, DateTime? ReceivedAt, long Size, int Attempts, DateTime? NextAttemptAt, string? ErrorCode, string? ErrorMessage);

    /// <param name="Folder">The folder it reads, or null while it's off.</param>
    public sealed record MailWorkflowItem(Guid WorkflowId, string Name, bool Enabled, string? Folder, int Waiting, int Failed, string? Problem, DateTime? LastMatchAt);

    /// <param name="Problem"><c>sign_in_paused</c>, or the last check's error code. A problem with one folder is on its workflow.</param>
    /// <param name="Workflows">The workflows that read the mailbox or have mail waiting from it.</param>
    public sealed record MailboxStatus(string? Problem, DateTime? LastCheckedAt, DateTime? NextCheckAt, bool Checking, IReadOnlyList<MailWorkflowItem> Workflows);

    /// <param name="Id">What to test the workflow with.</param>
    /// <param name="Attachments">How many attachments, or null when the mail server can't tell.</param>
    /// <param name="Matches">Whether it would start a run if it arrived now. Null when only downloading it could tell.</param>
    /// <param name="Passed">The filters it passes.</param>
    /// <param name="Missed">The filters it doesn't pass.</param>
    /// <param name="Problem">Why it can't start a run whatever the filters say.</param>
    public sealed record PreviewedEmailItem(
        string Id, DateTime? ReceivedAt, string? From, string? FromName, string Subject, int? Attachments, long Size, bool? Matches,
        [property: ApiValues("from", "to", "subject", "attachments")] IReadOnlyList<string> Passed,
        [property: ApiValues("from", "to", "subject", "attachments")] IReadOnlyList<string> Missed,
        [property: ApiValues("sent_by_avenvail", "too_large", "unreadable")] string? Problem);

    public static void MapMailEndpoints(this IEndpointRouteBuilder app)
    {
        var mail = app.MapGroup("/api/v1/workflows/{id:guid}/mail").RequireAuthorization(AuthPolicies.Session);
        mail.MapGet("/", GetAsync).WithName("GetWorkflowMail").WithSummary("Get a workflow's mail status").Produces<MailStatus>();
        mail.MapDelete("/", DiscardAsync).DisableAntiforgery().WithName("DiscardWorkflowMail").WithSummary("Discard a workflow's waiting mail").Produces<MailStatus>();
        mail.MapPost("/continue", ContinueAsync).DisableAntiforgery().WithName("ContinueWorkflowMail").WithSummary("Continue with mail that arrives from now on")
            .WithDescription("For a workflow that stopped because the mail server renumbered its folder.").Produces<MailStatus>().ProducesProblem(StatusCodes.Status409Conflict);
        mail.MapPost("/check", CheckAsync).DisableAntiforgery().WithName("CheckWorkflowMail").WithSummary("Check a workflow's mailbox now")
            .WithDescription("Does nothing when a check is already queued or running.").Produces<MailStatus>().ProducesProblem(StatusCodes.Status409Conflict);
        mail.MapPost("/retry", RetryAsync).DisableAntiforgery().WithName("RetryWorkflowMail").WithSummary("Try a workflow's failed mail again").Produces<MailStatus>();
        mail.MapGet("/emails", EmailsAsync).WithName("ListWorkflowMail").WithSummary("List a workflow's waiting and failed mail").Produces<ItemList<PendingEmailItem>>();
        mail.MapGet("/preview", PreviewAsync).WithName("PreviewWorkflowMail").WithSummary("Preview which recent emails a workflow draft matches")
            .WithDescription("Reads the folder's most recent emails. Starts no runs and saves nothing.").Produces<ItemList<PreviewedEmailItem>>().ProducesProblem(StatusCodes.Status422UnprocessableEntity);

        var mailbox = app.MapGroup("/api/v1/connections/{id:guid}/mailbox").RequireAuthorization(AuthPolicies.Session);
        mailbox.MapGet("/", MailboxAsync).WithName("GetConnectionMailbox").WithSummary("Get a mailbox connection's status").Produces<MailboxStatus>();
        mailbox.MapPost("/check", CheckMailboxAsync).DisableAntiforgery().WithName("CheckConnectionMailbox").WithSummary("Check a mailbox now")
            .WithDescription("Does nothing when a check is already queued or running.").Produces<MailboxStatus>().ProducesProblem(StatusCodes.Status409Conflict);
    }

    private static async Task<IResult> GetAsync(Guid id, ClaimsPrincipal user, AvenvailDbContext db, CancellationToken ct) =>
        await WorkflowEndpoints.FindAsync(db, id, user, ct) is null ? WorkflowNotFound() : Results.Ok(await StatusAsync(db, id, ct));

    /// <param name="failed">Only the emails that couldn't start a run, or only the waiting ones. Both when left out.</param>
    /// <param name="email">Only this email.</param>
    private static async Task<IResult> DiscardAsync(Guid id, bool? failed, Guid? email, ClaimsPrincipal user, AvenvailDbContext db, MailboxScheduler mailboxes, CancellationToken ct)
    {
        if (await WorkflowEndpoints.FindAsync(db, id, user, ct) is null)
        {
            return WorkflowNotFound();
        }
        await mailboxes.DiscardAsync(id, failed switch { true => PendingEmailState.Failed, false => PendingEmailState.Waiting, null => null }, email, ct);
        return Results.Ok(await StatusAsync(db, id, ct));
    }

    private static async Task<IResult> ContinueAsync(Guid id, ClaimsPrincipal user, AvenvailDbContext db, MailboxScheduler mailboxes, CancellationToken ct)
    {
        if (await WorkflowEndpoints.FindAsync(db, id, user, ct) is null)
        {
            return WorkflowNotFound();
        }
        return await mailboxes.ContinueFromNowAsync(id, ct)
            ? Results.Ok(await StatusAsync(db, id, ct))
            : ApiProblems.Result(StatusCodes.Status409Conflict, "mail_not_stopped", "This workflow is already reading new mail.");
    }

    private static async Task<IResult> CheckAsync(Guid id, ClaimsPrincipal user, AvenvailDbContext db, MailboxScheduler mailboxes, CancellationToken ct)
    {
        if (await WorkflowEndpoints.FindAsync(db, id, user, ct) is null)
        {
            return WorkflowNotFound();
        }
        await mailboxes.SyncAsync(DateTime.UtcNow, ct);
        var cursor = await db.Set<EmailCursor>().AsNoTracking().SingleOrDefaultAsync(c => c.WorkflowId == id, ct);
        if (cursor is null || cursor.ErrorCode == EmailCursor.Reset)
        {
            return NotChecked("mail_not_read");
        }
        return await mailboxes.CheckNowAsync(cursor.ConnectionId, ct) is { } reason ? NotChecked(reason) : Results.Ok(await StatusAsync(db, id, ct));
    }

    /// <param name="email">Only this email, which may also be a waiting one. All failed mail when left out.</param>
    private static async Task<IResult> RetryAsync(Guid id, Guid? email, ClaimsPrincipal user, AvenvailDbContext db, MailboxScheduler mailboxes, CancellationToken ct)
    {
        if (await WorkflowEndpoints.FindAsync(db, id, user, ct) is null)
        {
            return WorkflowNotFound();
        }
        await mailboxes.RetryAsync(id, email, ct);
        return Results.Ok(await StatusAsync(db, id, ct));
    }

    private static async Task<IResult> EmailsAsync(Guid id, ClaimsPrincipal user, AvenvailDbContext db, CancellationToken ct)
    {
        if (await WorkflowEndpoints.FindAsync(db, id, user, ct) is null)
        {
            return WorkflowNotFound();
        }
        var emails = await db.Set<PendingEmail>().AsNoTracking().Where(p => p.WorkflowId == id)
            .OrderBy(p => p.State == PendingEmailState.Failed ? 0 : 1).ThenByDescending(p => p.CreatedAt).ThenByDescending(p => p.Uid)
            .Take(MaxListed).ToListAsync(ct);
        return Results.Ok(new ItemList<PendingEmailItem>([.. emails.Select(p => new PendingEmailItem(
            p.Id, p.State == PendingEmailState.Failed ? "failed" : "waiting", p.ReceivedAt, p.Size, p.Attempts,
            p.State == PendingEmailState.Waiting && p.Attempts > 0 ? p.NextAttemptAt : null, p.ErrorCode, p.ErrorMessage))]));
    }

    /// <summary>Only the draft's trigger has to be filled in: the steps may still be missing.</summary>
    private static async Task<IResult> PreviewAsync(Guid id, ClaimsPrincipal user, AvenvailDbContext db, WorkflowValidator validator, MailboxReader reader, CancellationToken ct)
    {
        if (await WorkflowEndpoints.FindAsync(db, id, user, ct) is not { } workflow)
        {
            return WorkflowNotFound();
        }
        var draft = await db.WorkflowDrafts.AsNoTracking().SingleAsync(d => d.WorkflowId == id, ct);
        var result = await validator.ValidateAsync(draft.Definition, workflow.Kind, workflow.OwnerId, AuthPolicies.IsAdmin(user), ct);
        var issues = result.Issues.Where(i => i.StepId == WorkflowDefinition.TriggerId && i.Severity == "error").ToList();
        var trigger = result.Definition?.Trigger;
        if (issues.Count == 0 && trigger?.Type.StartsWith(EmailReceivedTrigger.TypeId + "@", StringComparison.Ordinal) != true)
        {
            return ApiProblems.Result(StatusCodes.Status409Conflict, "mail_preview_unsupported", "Only a workflow that starts from email can preview emails.");
        }
        if (issues.Count > 0 || EmailReceivedTrigger.Read(trigger!.Settings) is not { Folder: var folder } settings || string.IsNullOrWhiteSpace(folder))
        {
            return ApiProblems.Result(StatusCodes.Status422UnprocessableEntity, "mail_preview_trigger_invalid", "Fill in the trigger's settings before previewing emails.", new { issues });
        }
        try
        {
            var emails = await reader.PreviewAsync(workflow, settings, ct);
            return Results.Ok(new ItemList<PreviewedEmailItem>([.. emails.Select(Item)]));
        }
        catch (NodeException e)
        {
            // Not 502: some proxies in front of Avenvail replace those with a page of their own.
            return ApiProblems.Result(StatusCodes.Status422UnprocessableEntity, e.Code, e.Message);
        }
        catch (RetryLaterException e)
        {
            return ApiProblems.Result(StatusCodes.Status429TooManyRequests, e.Code, e.Message);
        }
    }

    private static PreviewedEmailItem Item(MailboxReader.Previewed email)
    {
        var problem = email.Message is null ? "unreadable" : email.OwnEmail ? "sent_by_avenvail" : email.TooLarge ? "too_large" : null;
        var missed = Names(email, false);
        var sender = email.Message?.From.FirstOrDefault();
        return new PreviewedEmailItem(
            email.Id.ToString(), email.Id.ReceivedAt, sender?.Address, sender?.Name is { } name ? EmailReader.Visible(name) : null,
            EmailReader.Visible(email.Message?.Subject ?? ""), email.Attachments?.Count, email.Message?.Size ?? 0,
            problem is not null || missed.Count > 0 ? false : email.Filters.Any(f => f.Passes is null) ? null : true,
            Names(email, true), missed, problem);
    }

    private static List<string> Names(MailboxReader.Previewed email, bool passes) =>
        [.. email.Filters.Where(f => f.Passes == passes).Select(f => f.Filter.ToString().ToLowerInvariant())];

    private static async Task<IResult> MailboxAsync(Guid id, ClaimsPrincipal user, AvenvailDbContext db, ConnectionService connections, CancellationToken ct) =>
        await FindMailboxAsync(id, user, connections, ct) ? Results.Ok(await MailboxStatusAsync(db, id, ct)) : MailboxNotFound();

    private static async Task<IResult> CheckMailboxAsync(Guid id, ClaimsPrincipal user, AvenvailDbContext db, ConnectionService connections, MailboxScheduler mailboxes, CancellationToken ct)
    {
        if (!await FindMailboxAsync(id, user, connections, ct))
        {
            return MailboxNotFound();
        }
        await mailboxes.SyncAsync(DateTime.UtcNow, ct);
        return await mailboxes.CheckNowAsync(id, ct) is { } reason ? NotChecked(reason) : Results.Ok(await MailboxStatusAsync(db, id, ct));
    }

    private static async Task<bool> FindMailboxAsync(Guid id, ClaimsPrincipal user, ConnectionService connections, CancellationToken ct) =>
        await connections.EntityAsync(FileEndpoints.OwnerId(user), id, ct) is { } connection
        && connections.Registry.Type(connection.TypeId) is { } type && ConnectionService.Offers(type, connection, EmailInbox.CapabilityKey);

    private static async Task<MailStatus> StatusAsync(AvenvailDbContext db, Guid id, CancellationToken ct)
    {
        var counts = await db.Set<PendingEmail>().Where(p => p.WorkflowId == id).GroupBy(p => p.State).Select(g => new { g.Key, Count = g.Count() }).ToDictionaryAsync(g => g.Key, g => g.Count, ct);
        var cursor = await db.Set<EmailCursor>().AsNoTracking().SingleOrDefaultAsync(c => c.WorkflowId == id, ct);
        var mailbox = cursor is null ? null : await db.Set<Mailbox>().AsNoTracking().SingleOrDefaultAsync(m => m.ConnectionId == cursor.ConnectionId, ct);
        var paused = await PausedAsync(db, mailbox, ct);
        var reset = cursor?.ErrorCode == EmailCursor.Reset;
        return new MailStatus(
            counts.GetValueOrDefault(PendingEmailState.Waiting), counts.GetValueOrDefault(PendingEmailState.Failed),
            reset ? EmailCursor.Reset : ProblemOf(mailbox, paused) ?? cursor?.ErrorCode, cursor?.ConnectionId,
            cursor?.Validity is null ? null : mailbox?.LastCheckedAt, reset || paused ? null : mailbox?.NextCheckAt, cursor?.MatchedAt,
            cursor is not null && await CheckingAsync(db, cursor.ConnectionId, ct));
    }

    private static async Task<MailboxStatus> MailboxStatusAsync(AvenvailDbContext db, Guid id, CancellationToken ct)
    {
        var mailbox = await db.Set<Mailbox>().AsNoTracking().SingleOrDefaultAsync(m => m.ConnectionId == id, ct);
        var paused = await PausedAsync(db, mailbox, ct);
        var cursors = await db.Set<EmailCursor>().AsNoTracking().Where(c => c.ConnectionId == id).ToDictionaryAsync(c => c.WorkflowId, ct);
        var counts = await db.Set<PendingEmail>().Where(p => p.ConnectionId == id).GroupBy(p => new { p.WorkflowId, p.State })
            .Select(g => new { g.Key.WorkflowId, g.Key.State, Count = g.Count() }).ToListAsync(ct);
        var ids = cursors.Keys.Concat(counts.Select(c => c.WorkflowId)).ToHashSet();
        var workflows = await db.Workflows.AsNoTracking().Where(w => ids.Contains(w.Id) && w.DeletedAt == null).OrderBy(w => w.Name).ThenBy(w => w.Id).ToListAsync(ct);
        int Count(Guid workflow, PendingEmailState state) => counts.SingleOrDefault(c => c.WorkflowId == workflow && c.State == state)?.Count ?? 0;
        return new MailboxStatus(ProblemOf(mailbox, paused), mailbox?.LastCheckedAt,
            !paused && cursors.Values.Any(c => c.ErrorCode != EmailCursor.Reset) ? mailbox?.NextCheckAt : null, await CheckingAsync(db, id, ct),
            [.. workflows.Select(w =>
            {
                var cursor = cursors.GetValueOrDefault(w.Id);
                return new MailWorkflowItem(w.Id, w.Name, w.Enabled, cursor?.Folder, Count(w.Id, PendingEmailState.Waiting), Count(w.Id, PendingEmailState.Failed), cursor?.ErrorCode, cursor?.MatchedAt);
            })]);
    }

    /// <summary>A pause ends when the connection is fixed, which the scheduler may not have noticed yet.</summary>
    private static async Task<bool> PausedAsync(AvenvailDbContext db, Mailbox? mailbox, CancellationToken ct) =>
        mailbox?.PausedAt is not null && MailboxScheduler.IsPaused(mailbox, await db.Set<Connection>().AsNoTracking().SingleAsync(c => c.Id == mailbox.ConnectionId, ct));

    private static string? ProblemOf(Mailbox? mailbox, bool paused) => paused ? "sign_in_paused" : mailbox?.ErrorCode;

    private static Task<bool> CheckingAsync(AvenvailDbContext db, Guid connectionId, CancellationToken ct)
    {
        var key = MailboxCheckJob.Key(connectionId);
        return db.Jobs.AnyAsync(j => j.DedupKey == key && (j.State == JobState.Queued || j.State == JobState.Running), ct);
    }

    private static IResult NotChecked(string code) => ApiProblems.Result(StatusCodes.Status409Conflict, code, code == "mail_sign_in_paused"
        ? "The mailbox refused the sign-in. Update the connection or test it first."
        : "No active workflow reads this mailbox right now.");

    private static IResult WorkflowNotFound() => LibraryProblems.WorkflowNotFound.ToResult();

    private static IResult MailboxNotFound() => ApiProblems.Result(StatusCodes.Status404NotFound, "connection_not_found", "That connection no longer exists.");
}
