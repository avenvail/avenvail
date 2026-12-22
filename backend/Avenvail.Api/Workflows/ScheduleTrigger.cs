using System.ComponentModel.DataAnnotations;
using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using Cronos;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Avenvail.Api.Configuration;
using Avenvail.Api.Data;
using Avenvail.Api.Jobs;
using Avenvail.Plugins.Workflows;

namespace Avenvail.Api.Workflows;

public enum ScheduleRepeat
{
    Daily,
    Interval,
    Cron,
}

public enum ScheduleFiles
{
    None,
    Search,
}

public sealed class ScheduleTrigger : PayloadTrigger<ScheduleTrigger.Settings>
{
    public const string TypeId = "avenvail.core.schedule";

    public static readonly TimeSpan MinInterval = TimeSpan.FromMinutes(5);

    public sealed record Settings(
        [property: Setting("Repeat"), Choice(ScheduleRepeat.Daily, "Every day"), Choice(ScheduleRepeat.Interval, "At a fixed interval"),
            Choice(ScheduleRepeat.Cron, "Cron expression", Help = "Five fields: minute, hour, day of month, month and day of week.")] ScheduleRepeat Repeat = ScheduleRepeat.Daily,
        [property: Setting("Time", Help = "24-hour time, such as 03:00."), VisibleWhen("repeat", ScheduleRepeat.Daily),
            RegularExpression(@"^([01][0-9]|2[0-3]):[0-5][0-9]$")] string? At = "03:00",
        [property: Setting("Every", Help = "At least 5 minutes. Counted from when the workflow is published."), VisibleWhen("repeat", ScheduleRepeat.Interval)] TimeSpan? Every = null,
        [property: Setting("Cron expression", Placeholder = "0 9 * * 1", Help = "0 9 * * 1 runs on Mondays at 09:00."), VisibleWhen("repeat", ScheduleRepeat.Cron), MaxLength(100)] string? Cron = null,
        [property: Setting("Time zone", Placeholder = "America/Chicago", Help = "An IANA name such as Europe/Berlin. Leave empty to follow the workflow zone in version 2."), MaxLength(64)] string? TimeZone = null,
        [property: Setting("Run on"), Choice(ScheduleFiles.None, "Nothing", Help = "One run each time, without a file."),
            Choice(ScheduleFiles.Search, "Each file a search finds", Help = "One run per matching file, each with that file.")] ScheduleFiles Files = ScheduleFiles.None,
        [property: Setting("Search", Placeholder = "Every file", Help = "The same syntax as the Files search, such as tag:inbox type:image."), VisibleWhen("files", ScheduleFiles.Search), MaxLength(500)] string? Search = null,
        [property: Setting("Uploaded more than", Placeholder = "Any time", Help = "Only files uploaded at least this long ago.", Span = SettingSpan.Half), VisibleWhen("files", ScheduleFiles.Search)] TimeSpan? OlderThan = null,
        [property: Setting("At most", Help = "Files per scheduled time, up to 500. The oldest go first.", Span = SettingSpan.Half), VisibleWhen("files", ScheduleFiles.Search), Range(1, TriggerFiles.MaxFiles)] int Limit = 100);

    public override string Id => TypeId;

    public override string Name => "Schedule";

    public override string Description => "Runs at set times, on its own or on each file a search finds.";

    public override string Icon => "i-lucide-calendar-clock";

    public override IReadOnlyList<string> Keywords => ["cron", "timer", "every", "daily", "interval", "time"];

    public override IReadOnlyList<NodeOutput> Outputs => [new("scheduledAt", WorkflowType.DateTime, Description: "The time this run was scheduled for.")];

    protected override FileSearch? SearchFor(Settings settings) =>
        settings.Files == ScheduleFiles.Search ? new FileSearch(settings.Search, settings.OlderThan, settings.Limit) : null;

    protected override bool UsesFile(Settings settings) => settings.Files == ScheduleFiles.Search;

    protected override JsonObject TestPayload(Guid ownerId, Guid? fileId, JsonNode? sample, Settings settings, DateTime now) => new()
    {
        ["ownerId"] = ownerId,
        ["fileId"] = fileId,
        ["scheduledAt"] = now,
    };

    protected override JsonObject Data(JsonObject payload) => new() { ["scheduledAt"] = payload["scheduledAt"]?.DeepClone() };

    protected override IEnumerable<ValidationIssue> Check(Settings settings)
    {
        if (settings.TimeZone is { Length: > 0 } zone && !TimeZoneResolver.IsSupported(zone))
        {
            yield return ValidationIssue.Error("schedule_time_zone_invalid", $"{zone} isn't a time zone. Use a name such as Europe/Berlin.", WorkflowDefinition.TriggerId, "/timeZone");
        }
        switch (settings.Repeat)
        {
            case ScheduleRepeat.Daily when settings.At is null:
                yield return ValidationIssue.Error("setting_required", "Choose a time.", WorkflowDefinition.TriggerId, "/at");
                break;
            case ScheduleRepeat.Interval when settings.Every is not { } every:
                yield return ValidationIssue.Error("setting_required", "Choose how often it runs.", WorkflowDefinition.TriggerId, "/every");
                break;
            case ScheduleRepeat.Interval when settings.Every < MinInterval:
                yield return ValidationIssue.Error("schedule_interval_too_short", "Run at most every 5 minutes.", WorkflowDefinition.TriggerId, "/every");
                break;
            case ScheduleRepeat.Cron when !TryCron(settings.Cron, out _):
                yield return ValidationIssue.Error("schedule_cron_invalid", "Enter five fields: minute, hour, day of month, month and day of week, such as 0 9 * * 1.", WorkflowDefinition.TriggerId, "/cron");
                break;
        }
    }

    /// <summary>The first scheduled time after <paramref name="after"/>, or null when the settings don't describe one.</summary>
    /// <param name="anchor">Where intervals are counted from.</param>
    public static DateTime? Next(JsonObject settings, DateTime after, DateTime anchor, TimeZoneInfo? zone = null)
    {
        var s = TriggerSettings.Read<Settings>(settings);
        if (s.Repeat == ScheduleRepeat.Interval)
        {
            if (s.Every is not { } every || every < MinInterval)
            {
                return null;
            }
            var steps = after < anchor ? 0 : (after - anchor).Ticks / every.Ticks + 1;
            return anchor + TimeSpan.FromTicks(every.Ticks * steps);
        }
        var expression = s.Repeat == ScheduleRepeat.Daily ? DailyCron(s.At) : s.Cron;
        if (!TryCron(expression, out var cron))
        {
            return null;
        }
        zone ??= TimeZoneResolver.ScheduleZone(s.TimeZone).Zone;
        return cron!.GetNextOccurrence(DateTime.SpecifyKind(after, DateTimeKind.Utc), zone);
    }

    private static string? DailyCron(string? at) =>
        at is not null && TimeOnly.TryParseExact(at, "HH:mm", CultureInfo.InvariantCulture, DateTimeStyles.None, out var time)
            ? $"{time.Minute} {time.Hour} * * *"
            : null;

    private static bool TryCron(string? expression, out CronExpression? cron)
    {
        cron = null;
        return !string.IsNullOrWhiteSpace(expression) && CronExpression.TryParse(expression.Trim(), CronFormat.Standard, out cron);
    }
}

/// <summary>When an enabled workflow with a schedule trigger runs next. Rows exist only while the schedule is active.</summary>
public sealed class WorkflowSchedule
{
    public Guid WorkflowId { get; init; }
    public Guid RevisionId { get; set; }
    /// <summary>Where interval schedules are counted from: when this revision's schedule started.</summary>
    public DateTime AnchorAt { get; set; }
    public string ResolvedTimeZone { get; set; } = "UTC";
    public DateTime? NextRunAt { get; set; }
    public DateTime? LastRunAt { get; set; }

    // A missed occurrence is owed even if the zone changed while the scheduler was offline.
    public bool NeedsRecalculation(JsonObject settings, ResolvedTimeZone zone, DateTime now) =>
        NextRunAt > now && ResolvedTimeZone != zone.Id && TriggerSettings.Read<ScheduleTrigger.Settings>(settings).Repeat != ScheduleRepeat.Interval;
}

/// <summary>
/// Keeps <see cref="WorkflowSchedule"/> in step with enabled schedule workflows, and queues a
/// <see cref="WorkflowTriggerJob"/> for every scheduled time that has come. A time missed while the server was down
/// runs once when it's back; the next time is counted from then.
/// </summary>
public sealed class WorkflowScheduler(AvenvailDbContext db, JobQueue queue, TimeZoneResolver zones, ILogger<WorkflowScheduler> logger)
{
    public async Task<int> TickAsync(DateTime now, CancellationToken ct)
    {
        var active = await db.Workflows.AsNoTracking()
            .Where(w => w.Enabled && w.DeletedAt == null && w.PublishedRevisionId != null &&
                db.WorkflowRevisions.Any(r => r.Id == w.PublishedRevisionId && r.TriggerType.StartsWith(ScheduleTrigger.TypeId + "@")))
            .Join(db.Users.Where(u => u.DisabledAt == null && u.DeletedAt == null), w => w.OwnerId, u => u.Id,
                (w, u) => new { w.Id, w.OwnerId, RevisionId = w.PublishedRevisionId!.Value, u.TimeZone })
            .ToListAsync(ct);
        var ids = active.Select(a => a.Id).ToList();
        await db.Set<WorkflowSchedule>().Where(s => !ids.Contains(s.WorkflowId)).ExecuteDeleteAsync(ct);
        var schedules = await db.Set<WorkflowSchedule>().ToDictionaryAsync(s => s.WorkflowId, ct);
        var queued = 0;
        foreach (var workflow in active)
        {
            var revision = await WorkflowEngine.LoadRevisionAsync(db, workflow.RevisionId, ct);
            var settings = revision.Definition.Trigger.Settings;
            var zone = zones.ForSchedule(revision.Definition, workflow.TimeZone);
            if (!schedules.TryGetValue(workflow.Id, out var schedule) || schedule.RevisionId != workflow.RevisionId)
            {
                if (schedule is null)
                {
                    schedule = new WorkflowSchedule { WorkflowId = workflow.Id };
                    db.Add(schedule);
                }
                schedule.RevisionId = workflow.RevisionId;
                schedule.AnchorAt = now;
                schedule.ResolvedTimeZone = zone.Id;
                schedule.NextRunAt = ScheduleTrigger.Next(settings, now, now, zone.Zone);
                await db.SaveChangesAsync(ct);
                continue;
            }
            if (schedule.NeedsRecalculation(settings, zone, now))
            {
                schedule.ResolvedTimeZone = zone.Id;
                schedule.NextRunAt = ScheduleTrigger.Next(settings, now, schedule.AnchorAt, zone.Zone);
                await db.SaveChangesAsync(ct);
                continue;
            }
            if (schedule.NextRunAt is not { } due || due > now)
            {
                continue;
            }
            var eventId = TriggerFiles.EventId(workflow.Id, due.ToString("O", CultureInfo.InvariantCulture));
            var payload = new JsonObject
            {
                ["ownerId"] = workflow.OwnerId,
                ["scheduledAt"] = due,
            };
            await using var tx = await db.Database.BeginTransactionAsync(ct);
            await queue.EnqueueAsync(WorkflowTriggerJob.Type, TriggerFiles.JobPayload(workflow.Id, eventId, payload), dedupKey: $"wf-trigger:{eventId}", ct: ct);
            schedule.LastRunAt = due;
            schedule.ResolvedTimeZone = zone.Id;
            schedule.NextRunAt = ScheduleTrigger.Next(settings, now, schedule.AnchorAt, zone.Zone);
            await db.SaveChangesAsync(ct);
            await tx.CommitAsync(ct);
            queued++;
        }
        if (queued > 0)
        {
            logger.LogInformation("Queued {Count} scheduled workflow runs", queued);
        }
        return queued;
    }
}

public sealed class WorkflowSchedulerService(IServiceScopeFactory scopes, IOptions<AvenvailOptions> options, ILogger<WorkflowSchedulerService> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (options.Value.Jobs.Workers == 0)
        {
            return;
        }
        await Task.Yield();
        using var timer = new PeriodicTimer(options.Value.Workflows.ScheduleCheckInterval);
        do
        {
            try
            {
                await using var scope = scopes.CreateAsyncScope();
                await scope.ServiceProvider.GetRequiredService<WorkflowScheduler>().TickAsync(DateTime.UtcNow, stoppingToken);
            }
            catch (Exception e) when (e is not OperationCanceledException)
            {
                logger.LogWarning(e, "Checking workflow schedules failed");
            }
        }
        while (await timer.WaitForNextTickAsync(stoppingToken));
    }
}
