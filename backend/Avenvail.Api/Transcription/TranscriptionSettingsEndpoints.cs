using System.Security.Claims;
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
        bool BulkConfirmed);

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
    public sealed record RetranscribeSummary(int Files, double Seconds, int EditedSkipped, bool Pending);

    /// <param name="Destination">For a hosted connection, the origin the administrator was shown.</param>
    public sealed record RetranscribeRequest(string? Destination);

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
        var connection = connectionId is { } id ? await db.Set<Connection>().AsNoTracking().SingleOrDefaultAsync(c => c.Id == id, ct) : null;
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
            instance.AutomaticConfirmed, members, instance.BulkConfirmed);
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
        return new RetranscribeSummary(eligible.Count, eligible.Sum(s => s.Seconds ?? 0), stale.Count - eligible.Count, pending);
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
        if (instance.Destination is { Hosted: true } destination && !instance.BulkConfirmed)
        {
            if (body.Destination is null || !await hosted.AuthorizeAsync(FileEndpoints.OwnerId(user), instance.Connection, HostedUses.Bulk, body.Destination, ct))
            {
                return ApiProblems.Result(StatusCodes.Status409Conflict, "connection_destination_changed",
                    $"Confirm sending the recordings to {destination.Host} first. If you did, the connection's address changed since.");
            }
        }
        await queue.EnqueueAsync(TranscriptionRetranscribeJob.Type, new { }, TranscriptionRetranscribeJob.Type, ct: ct);
        loggers.CreateLogger(typeof(TranscriptionSettingsEndpoints)).LogInformation("Retranscription of outdated transcripts started");
        return Results.Accepted(value: await SummaryOfAsync(db, processing, ct));
    }
}

/// <summary>Transcribes again the files whose unedited transcript was made with other settings than the instance's, in batches.</summary>
public sealed class TranscriptionRetranscribeJob(AvenvailDbContext db, TranscriptionProcessing processing, FileProcessing files, ILogger<TranscriptionRetranscribeJob> logger) : IJobHandler
{
    public const string Type = "transcription.retranscribe";
    private const int BatchSize = 200;

    public async Task RunAsync(JobContext job, CancellationToken ct)
    {
        var processor = files.Processors.Single(p => p.Id == TranscriptionProcessor.ProcessorId);
        if (await processing.InstanceAsync(ct) is not { } instance)
        {
            return;
        }
        var ids = await TranscriptionSettingsEndpoints.Stale(db, instance).Where(t => !t.Edited).Select(t => t.FileId).ToListAsync(ct);
        var queued = 0;
        foreach (var chunk in ids.Chunk(BatchSize))
        {
            files.RefreshSettings();
            var batch = await db.Files.Where(f => chunk.Contains(f.Id) && f.State == FileState.Active).ToListAsync(ct);
            foreach (var file in batch)
            {
                await files.QueueAsync(file, [processor], ProcessingMode.Manual, ct);
            }
            await db.SaveChangesAsync(ct);
            db.ChangeTracker.Clear();
            queued += batch.Count;
        }
        logger.LogInformation("Queued {Count} files to transcribe again", queued);
    }
}
