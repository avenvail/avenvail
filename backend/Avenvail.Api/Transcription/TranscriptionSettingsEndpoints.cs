using System.Security.Claims;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Avenvail.Api.Common;
using Avenvail.Api.Connections;
using Avenvail.Api.Data;
using Avenvail.Api.Files;
using Avenvail.Api.Jobs;
using Avenvail.Api.Processing;
using Avenvail.Api.Security;
using Avenvail.Plugins;

namespace Avenvail.Api.Transcription;

/// <summary>The Transcription entry on the Processing settings page, beyond what every processor has. Administrators only.</summary>
public static class TranscriptionSettingsEndpoints
{
    /// <param name="Destination">Where the connection sends recordings.</param>
    /// <param name="AutomaticConfirmed">Automatic transcription may send recordings to its hosted destination. Always true when local.</param>
    /// <param name="MembersConfirmed">Members may use its hosted destination. Always true when local.</param>
    /// <param name="BulkConfirmed">Retranscribing many files may use its hosted destination. Always true when local.</param>
    /// <param name="Revision">The connection's revision, sent back when retranscribing so a changed connection isn't used.</param>
    public sealed record TranscriptionConnectionSummary(
        Guid Id,
        string Name,
        string? Model,
        string Provider,
        ConnectionEndpoints.DestinationItem? Destination,
        bool Worker,
        bool CanTranslate,
        bool AutomaticConfirmed,
        bool MembersConfirmed,
        bool BulkConfirmed,
        int Revision);

    /// <param name="AllowMembers">The administrator's choice, or null to follow the connection: on when local, off when hosted.</param>
    /// <param name="MembersAllowed">Whether members can transcribe with the connection now, after any hosted opt-in.</param>
    public sealed record TranscriptionSettings(
        TranscriptionConnectionSummary? Connection,
        string? Language,
        bool Translate,
        bool Audio,
        bool Video,
        double MaxDurationSeconds,
        bool? AllowMembers,
        bool MembersAllowed);

    public sealed record UpdateTranscriptionSettings(string? Language, bool Translate, bool Audio, bool Video, double MaxDurationSeconds, bool? AllowMembers);

    /// <param name="Files">Files whose transcript was made with another connection, model or language setting.</param>
    /// <param name="Seconds">How long those recordings play, in total, where known.</param>
    /// <param name="EditedSkipped">Edited transcripts among them, which are left alone.</param>
    /// <param name="Pending">Whether retranscription is already queued or running.</param>
    /// <param name="Review">
    /// Stands for what this summary was counted with: the connection, its revision, the language and translation settings and the
    /// counts. Retranscribing needs it back, and is refused when anything in it changed since. Null without an instance connection.
    /// </param>
    public sealed record RetranscribeSummary(int Files, double Seconds, int EditedSkipped, bool Pending, string? Review = null);

    /// <param name="Destination">For a hosted connection, the origin the administrator was shown.</param>
    /// <param name="ConnectionId">The connection the person reviewed; refused when the instance uses another one now.</param>
    /// <param name="Revision">That connection's revision when it was reviewed.</param>
    /// <param name="Review">The <see cref="RetranscribeSummary.Review"/> of the summary the person confirmed.</param>
    public sealed record RetranscribeRequest(string? Destination, Guid? ConnectionId = null, int? Revision = null, string? Review = null);

    public static void MapTranscriptionSettingsEndpoints(this IEndpointRouteBuilder app)
    {
        var group = app.MapGroup("/api/v1/processing/transcription").RequireAuthorization(AuthPolicies.Admin);
        group.MapGet("", GetAsync).WithName("GetTranscriptionSettings").WithSummary("Get the transcription processing settings").Produces<TranscriptionSettings>();
        group.MapPut("", UpdateAsync).DisableAntiforgery().WithName("UpdateTranscriptionSettings").WithSummary("Change the transcription processing settings")
            .Produces<TranscriptionSettings>();
        group.MapGet("/retranscribe", SummaryAsync).WithName("GetRetranscribeSummary").WithSummary("Count transcripts made with other settings").Produces<RetranscribeSummary>();
        group.MapPost("/retranscribe", RetranscribeAsync).DisableAntiforgery().WithName("Retranscribe")
            .WithSummary("Transcribe files again whose transcript was made with other settings").Produces<RetranscribeSummary>(StatusCodes.Status202Accepted);
    }

    private static async Task<IResult> GetAsync(AvenvailDbContext db, TranscriptionProcessing processing, ConnectionService connections, CancellationToken ct) =>
        Results.Ok(await ItemAsync(db, processing, connections, ct));

    internal static async Task<TranscriptionSettings> ItemAsync(AvenvailDbContext db, TranscriptionProcessing processing, ConnectionService connections, CancellationToken ct)
    {
        var (connectionId, options) = await processing.SettingsAsync(ct);
        var connection = connectionId is { } id ? await db.Set<Connection>().AsNoTracking()
                .SingleOrDefaultAsync(c => c.Id == id && db.Users.Any(u => u.Id == c.OwnerId && u.Role == UserRole.Admin && u.DisabledAt == null), ct)
            : null;
        if (connection is null)
        {
            return new TranscriptionSettings(null, options.Language, options.Translate, options.Audio, options.Video, options.MaxDurationSeconds, options.AllowMembers, false);
        }
        var instance = await processing.DescribeAsync(connection, options, ct);
        var type = connections.Registry.Type(connection.TypeId);
        var provider = type?.Descriptor.Presets.FirstOrDefault(p => p.Id == connection.PresetId)?.Name ?? type?.Descriptor.Name ?? connection.TypeId;
        var destination = instance.Destination is { } d ? new ConnectionEndpoints.DestinationItem(d.Origin, d.Host, d.Hosted) : null;
        var members = instance.Local || await processing.DescribeAsync(connection, options with { AllowMembers = true }, ct) is { MembersAllowed: true };
        var summary = new TranscriptionConnectionSummary(connection.Id, connection.Name, instance.Model, provider, destination, instance.Worker, instance.CanTranslate,
            instance.AutomaticConfirmed, members, instance.BulkConfirmed, instance.Connection.Revision);
        return new TranscriptionSettings(summary, options.Language, options.Translate, options.Audio, options.Video, options.MaxDurationSeconds, options.AllowMembers,
            instance.MembersAllowed);
    }

    private static async Task<IResult> UpdateAsync(UpdateTranscriptionSettings body, AvenvailDbContext db, TranscriptionProcessing processing, ConnectionService connections,
        FileProcessing files, JobQueue queue, ILoggerFactory loggers, CancellationToken ct)
    {
        if (TranscriptionEndpoints.LanguageProblem(body.Language) is { } invalid)
        {
            return invalid;
        }
        if (body.MaxDurationSeconds is < 60 or > TranscriptionOptions.MaxAllowedDurationSeconds || double.IsNaN(body.MaxDurationSeconds))
        {
            return ApiProblems.Result(StatusCodes.Status400BadRequest, "transcription_duration_invalid", "The automatic duration limit must be between 1 minute and 24 hours.");
        }
        var current = await ItemAsync(db, processing, connections, ct);
        if (body.Translate && current.Connection is { CanTranslate: false } connection)
        {
            return ApiProblems.Result(StatusCodes.Status400BadRequest, "transcription_translate_unsupported", $"{connection.Name} can't translate to English with its model.");
        }
        var options = new TranscriptionOptions(string.IsNullOrWhiteSpace(body.Language) ? null : body.Language.Trim(), body.Translate, body.Audio, body.Video,
            body.MaxDurationSeconds, body.AllowMembers).Serialize();
        var processor = files.Processors.Single(p => p.Id == TranscriptionProcessor.ProcessorId);
        var id = processor.Id;
        var enabled = processor.Info.EnabledByDefault;
        var now = DateTime.UtcNow;
        await db.Database.ExecuteSqlInterpolatedAsync($"""
            INSERT INTO "ProcessorSettings" ("Processor", "Enabled", "Options", "UpdatedAt") VALUES ({id}, {enabled}, {options}, {now})
            ON CONFLICT ("Processor") DO UPDATE SET "Options" = excluded."Options", "UpdatedAt" = excluded."UpdatedAt"
            """, ct);
        await ProcessBacklogJob.QueueOnceAsync(db, queue, ct);
        await db.SaveChangesAsync(ct);
        loggers.CreateLogger(typeof(TranscriptionSettingsEndpoints)).LogInformation("Transcription settings changed");
        return Results.Ok(await ItemAsync(db, processing, connections, ct));
    }

    private static async Task<IResult> SummaryAsync(AvenvailDbContext db, TranscriptionProcessing processing, CancellationToken ct) =>
        Results.Ok(await SummaryOfAsync(db, processing, ct));

    internal static async Task<RetranscribeSummary> SummaryOfAsync(AvenvailDbContext db, TranscriptionProcessing processing, CancellationToken ct)
    {
        var pending = await db.Jobs.AnyAsync(j => j.Type == TranscriptionRetranscribeJob.Type && (j.State == JobState.Queued || j.State == JobState.Running), ct);
        if (await processing.InstanceAsync(ct) is not { } instance)
        {
            return new RetranscribeSummary(0, 0, 0, pending);
        }
        var stale = await Stale(db, instance)
            .Select(t => new { t.Edited, Seconds = t.Duration ?? db.Files.Where(f => f.Id == t.FileId).Select(f => f.DurationMs / 1000.0).FirstOrDefault() })
            .ToListAsync(ct);
        var eligible = stale.Where(s => !s.Edited).ToList();
        var seconds = eligible.Sum(s => s.Seconds ?? 0);
        var skipped = stale.Count - eligible.Count;
        return new RetranscribeSummary(eligible.Count, seconds, skipped, pending, ReviewOf(instance, eligible.Count, seconds, skipped));
    }

    private static string ReviewOf(InstanceTranscription instance, int files, double seconds, int skipped)
    {
        var reviewed = string.Join('\n', instance.Connection.Id.ToString("N"), instance.Connection.Revision, instance.Options.Language ?? "", instance.Options.Translate,
            files, seconds.ToString("R", System.Globalization.CultureInfo.InvariantCulture), skipped);
        return Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(reviewed)))[..32];
    }

    /// <summary>Current transcripts of files in use made with another connection, connection version, language or translation than the instance's.</summary>
    internal static IQueryable<Transcript> Stale(AvenvailDbContext db, InstanceTranscription instance)
    {
        var id = instance.Connection.Id;
        var revision = instance.Connection.Revision;
        var language = instance.Options.Language;
        var translate = instance.Options.Translate;
        return db.Set<Transcript>().Where(t => t.State == TranscriptState.Current
            && db.Files.Any(f => f.Id == t.FileId && f.State == FileState.Active)
            && (t.ConnectionId != id || t.ConnectionRevision != revision || t.LanguageSetting != language || t.Translate != translate));
    }

    private static async Task<IResult> RetranscribeAsync(RetranscribeRequest body, ClaimsPrincipal user, AvenvailDbContext db, TranscriptionProcessing processing,
        HostedAuthorizations hosted, JobQueue queue, ILoggerFactory loggers, CancellationToken ct)
    {
        if (await processing.InstanceAsync(ct) is not { } instance)
        {
            return ApiProblems.Result(StatusCodes.Status409Conflict, "transcription_connection_missing", "Choose a transcription connection first.");
        }
        if ((body.ConnectionId is { } reviewed && reviewed != instance.Connection.Id) || (body.Revision is { } seen && seen != instance.Connection.Revision))
        {
            return ApiProblems.Result(StatusCodes.Status409Conflict, "transcription_connection_changed",
                "The transcription connection changed since you reviewed it. Review the files to transcribe again.");
        }
        if (body.Review is null || body.Review != (await SummaryOfAsync(db, processing, ct)).Review)
        {
            return ApiProblems.Result(StatusCodes.Status409Conflict, "transcription_review_changed",
                "The files to transcribe or the settings to use changed since you reviewed them. Review them again.");
        }
        if (instance.Destination is { Hosted: true } destination && !instance.BulkConfirmed)
        {
            if (body.Destination is null || !await hosted.AuthorizeAsync(FileEndpoints.OwnerId(user), instance.Connection, HostedUses.Bulk, body.Destination, ct))
            {
                return ApiProblems.Result(StatusCodes.Status409Conflict, "connection_destination_changed",
                    $"Confirm sending the recordings to {destination.Host} first. If you did, the connection's address changed since.");
            }
        }
        var binding = new RetranscribeBinding(instance.Connection.Id, instance.Connection.Revision, instance.Options.Language, instance.Options.Translate, FileEndpoints.OwnerId(user));
        await queue.EnqueueAsync(TranscriptionRetranscribeJob.Type, binding, TranscriptionRetranscribeJob.Type, ct: ct);
        loggers.CreateLogger(typeof(TranscriptionSettingsEndpoints)).LogInformation("Retranscription of outdated transcripts started");
        return Results.Accepted(value: await SummaryOfAsync(db, processing, ct));
    }
}

/// <summary>The instance connection and settings an admin confirmed retranscribing with.</summary>
public sealed record RetranscribeBinding(Guid ConnectionId, int Revision, string? Language, bool Translate, Guid RequestedBy)
{
    public bool Matches(InstanceTranscription instance) =>
        instance.Connection.Id == ConnectionId && instance.Connection.Revision == Revision
        && instance.Options.Language == Language && instance.Options.Translate == Translate;
}

/// <summary>
/// Transcribes again the files whose unedited transcript was made with other settings than the instance's, in batches, with
/// the connection and settings the admin confirmed. It stops when they changed: a recording is never sent somewhere else.
/// </summary>
public sealed class TranscriptionRetranscribeJob(AvenvailDbContext db, TranscriptionProcessing processing, TranscriptionService service,
    ILogger<TranscriptionRetranscribeJob> logger) : IJobHandler
{
    public const string Type = "transcription.retranscribe";
    private const int BatchSize = 200;

    public async Task RunAsync(JobContext job, CancellationToken ct)
    {
        RetranscribeBinding binding;
        try
        {
            binding = JsonSerializer.Deserialize<RetranscribeBinding>(job.Payload)
                ?? throw new PermanentJobException("The retranscription has no connection.");
        }
        catch (JsonException e)
        {
            throw new PermanentJobException("The retranscription has no connection.", e);
        }
        if (await BoundAsync(binding, ct) is not { } instance)
        {
            return;
        }
        var ids = await TranscriptionSettingsEndpoints.Stale(db, instance).Where(t => !t.Edited).Select(t => t.FileId).ToListAsync(ct);
        var queued = 0;
        foreach (var chunk in ids.Chunk(BatchSize))
        {
            if (queued > 0 && await BoundAsync(binding, ct) is null)
            {
                return;
            }
            var files = await db.Files.AsNoTracking().Where(f => chunk.Contains(f.Id) && f.State == FileState.Active).Select(f => new { f.Id, f.OwnerId }).ToListAsync(ct);
            foreach (var file in files)
            {
                try
                {
                    await service.RequestAsync(new TranscriptionAsk(file.OwnerId, binding.ConnectionId, TranscriptionOrigin.Bulk, binding.RequestedBy, FileId: file.Id,
                        Language: binding.Language, Translate: binding.Translate, ExpectedRevision: binding.Revision), ct);
                    queued++;
                }
                catch (TranscriptionRequestException e) when (e.Code is "transcript_edited" or "file_unavailable")
                {
                }
                catch (TranscriptionRequestException e)
                {
                    logger.LogWarning("Retranscription stopped after {Count} files: {Code}", queued, e.Code);
                    return;
                }
            }
            db.ChangeTracker.Clear();
        }
        logger.LogInformation("Queued {Count} files to transcribe again", queued);
    }

    private async Task<InstanceTranscription?> BoundAsync(RetranscribeBinding binding, CancellationToken ct)
    {
        if (await processing.InstanceAsync(ct) is { } instance && binding.Matches(instance))
        {
            return instance;
        }
        logger.LogWarning("Retranscription stopped: the transcription connection or its settings changed after it was confirmed");
        return null;
    }
}
