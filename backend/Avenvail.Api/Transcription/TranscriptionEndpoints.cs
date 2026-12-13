using System.Security.Claims;
using System.Text.RegularExpressions;
using Microsoft.EntityFrameworkCore;
using Avenvail.Api.Common;
using Avenvail.Api.Connections;
using Avenvail.Api.Data;
using Avenvail.Api.Files;
using Avenvail.Api.Security;
using Avenvail.Plugins.Capabilities;

namespace Avenvail.Api.Transcription;

/// <summary>
/// Transcribing a file by hand. People use their own transcription connections, and the instance's processing connection when an
/// administrator allows it: through this path only, which grants transcription and nothing else of the connection.
/// </summary>
public static partial class TranscriptionEndpoints
{
    /// <param name="InstanceDefault">The instance's processing connection, which may belong to someone else.</param>
    /// <param name="Model">The model it transcribes with, when its settings name one.</param>
    public sealed record TranscriptionConnectionItem(
        Guid Id,
        string Name,
        string? Model,
        string Provider,
        ConnectionEndpoints.DestinationItem? Destination,
        bool InstanceDefault,
        bool CanTranslate);

    public sealed record FileTranscriptSummary(int Revision, bool Edited, bool Outdated, string? Model, string? Language);

    /// <param name="State"><c>queued</c> or <c>submitted</c>.</param>
    /// <param name="Progress">From 0 to 1, or null when the engine can't tell.</param>
    /// <param name="ConsumerId">The signed-in user's own request on the job, which they can withdraw.</param>
    /// <param name="CanCancel">Whether the user may cancel the whole job: administrators can.</param>
    public sealed record TranscriptionActivity(Guid JobId, string State, double? Progress, Guid? ConsumerId, bool CanCancel, DateTime CreatedAt);

    /// <param name="Failed">The latest transcription of the file that failed, while nothing newer replaced it.</param>
    public sealed record FileTranscriptionStatus(TranscriptionActivity? Active, TranscriptionFailure? Failed);

    public sealed record TranscriptionFailure(Guid JobId, string? Code, string? Error, DateTime FinishedAt);

    /// <param name="Duration">How long the recording plays in seconds, when known.</param>
    /// <param name="DefaultConnectionId">The connection the dialog starts with.</param>
    public sealed record TranscribeOptions(
        IReadOnlyList<TranscriptionConnectionItem> Connections,
        Guid? DefaultConnectionId,
        string? DefaultLanguage,
        bool DefaultTranslate,
        double? Duration,
        FileTranscriptSummary? Transcript,
        TranscriptionActivity? Active);

    /// <param name="OverwriteEdited">The person confirmed replacing an edited or outdated transcript.</param>
    /// <param name="Destination">For a hosted connection, the origin the person was shown. Refused when the connection points elsewhere now.</param>
    public sealed record TranscribeRequest(Guid? ConnectionId, string? Language, bool? Translate, bool? OverwriteEdited, string? Destination);

    public sealed record TranscribeResponse(Guid ConsumerId, Guid JobId, bool Joined);

    public static void MapTranscriptionEndpoints(this IEndpointRouteBuilder app)
    {
        var file = app.MapGroup("/api/v1/files/{fileId:guid}/transcription");
        file.MapGet("", StatusAsync).RequireAuthorization(AuthPolicies.FilesRead).WithName("GetFileTranscription")
            .WithSummary("Get a file's transcription in progress").Produces<FileTranscriptionStatus>();
        file.MapGet("/options", OptionsAsync).RequireAuthorization(AuthPolicies.FilesWrite).WithName("GetTranscribeOptions")
            .WithSummary("List what a file can be transcribed with").Produces<TranscribeOptions>();
        file.MapPost("", TranscribeAsync).RequireAuthorization(AuthPolicies.FilesWrite).DisableAntiforgery().WithName("TranscribeFile")
            .WithSummary("Transcribe a file").Produces<TranscribeResponse>(StatusCodes.Status202Accepted);
        file.MapDelete("/{consumerId:guid}", WithdrawAsync).RequireAuthorization(AuthPolicies.FilesWrite).DisableAntiforgery().WithName("WithdrawFileTranscription")
            .WithSummary("Stop waiting for a transcription you asked for").Produces(StatusCodes.Status204NoContent);
        app.MapDelete("/api/v1/transcription/jobs/{jobId:guid}", CancelJobAsync).RequireAuthorization(AuthPolicies.Admin).DisableAntiforgery()
            .WithName("CancelTranscriptionJob").WithSummary("Cancel a transcription for everyone waiting for it").Produces(StatusCodes.Status204NoContent);
    }

    private static async Task<IResult> StatusAsync(Guid fileId, ClaimsPrincipal user, AvenvailDbContext db, CancellationToken ct)
    {
        var ownerId = FileEndpoints.OwnerId(user);
        if (!await db.Files.AnyAsync(f => f.Id == fileId && f.OwnerId == ownerId && f.State == FileState.Active, ct))
        {
            return ApiProblems.NotFound();
        }
        return Results.Ok(await StatusOfAsync(db, fileId, user, ct));
    }

    internal static async Task<FileTranscriptionStatus> StatusOfAsync(AvenvailDbContext db, Guid fileId, ClaimsPrincipal user, CancellationToken ct)
    {
        var active = await ActiveAsync(db, fileId, user, ct);
        if (active is not null)
        {
            return new(active, null);
        }
        var latest = await db.Set<TranscriptionJob>().AsNoTracking()
            .Where(j => j.FileId == fileId && j.FinishedAt != null)
            .OrderByDescending(j => j.FinishedAt)
            .Select(j => new { j.Id, j.State, j.ErrorCode, j.Error, j.FinishedAt })
            .FirstOrDefaultAsync(ct);
        return new(null, latest is { State: TranscriptionJobState.Failed } ? new TranscriptionFailure(latest.Id, latest.ErrorCode, latest.Error, latest.FinishedAt!.Value) : null);
    }

    private static async Task<TranscriptionActivity?> ActiveAsync(AvenvailDbContext db, Guid fileId, ClaimsPrincipal user, CancellationToken ct)
    {
        var job = await db.Set<TranscriptionJob>().AsNoTracking()
            .Where(j => j.FileId == fileId && (j.State == TranscriptionJobState.Queued || j.State == TranscriptionJobState.Submitted) && j.CancelRequestedAt == null)
            .OrderByDescending(j => j.CreatedAt)
            .FirstOrDefaultAsync(ct);
        if (job is null)
        {
            return null;
        }
        var userId = FileEndpoints.OwnerId(user);
        var mine = await db.Set<TranscriptionJobConsumer>().AsNoTracking()
            .Where(c => c.JobId == job.Id && c.RequestedBy == userId && c.DetachedAt == null && c.Origin == TranscriptionOrigin.Manual)
            .Select(c => (Guid?)c.Id).FirstOrDefaultAsync(ct);
        return new TranscriptionActivity(job.Id, job.State == TranscriptionJobState.Queued ? "queued" : "submitted", job.Progress, mine, AuthPolicies.IsAdmin(user), job.CreatedAt);
    }

    private static async Task<IResult> OptionsAsync(Guid fileId, ClaimsPrincipal user, AvenvailDbContext db, ConnectionService connections, TranscriptionProcessing processing,
        HostedAuthorizations hosted, CancellationToken ct)
    {
        var ownerId = FileEndpoints.OwnerId(user);
        var file = await db.Files.AsNoTracking().SingleOrDefaultAsync(f => f.Id == fileId && f.OwnerId == ownerId && f.State == FileState.Active, ct);
        if (file is null)
        {
            return ApiProblems.NotFound();
        }
        var available = await UsableAsync(user, db, connections, processing, hosted, ct);
        var transcript = await db.Set<Transcript>().AsNoTracking().SingleOrDefaultAsync(t => t.FileId == fileId, ct);
        var (_, options) = await processing.SettingsAsync(ct);
        var instance = available.FirstOrDefault(c => c.InstanceDefault);
        var defaultId = instance?.Id ?? available.FirstOrDefault()?.Id;
        return Results.Ok(new TranscribeOptions(available, defaultId, instance is null ? null : options.Language, instance is not null && options.Translate && instance.CanTranslate,
            file.DurationMs is { } ms ? ms / 1000.0 : transcript?.Duration,
            transcript is null ? null : new FileTranscriptSummary(transcript.Revision, transcript.Edited, transcript.State == TranscriptState.Outdated, transcript.Model, transcript.Language),
            await ActiveAsync(db, fileId, user, ct)));
    }

    /// <summary>The user's own transcription connections, then the instance's processing connection when they may use it.</summary>
    internal static async Task<List<TranscriptionConnectionItem>> UsableAsync(ClaimsPrincipal user, AvenvailDbContext db, ConnectionService connections,
        TranscriptionProcessing processing, HostedAuthorizations hosted, CancellationToken ct)
    {
        var userId = FileEndpoints.OwnerId(user);
        var types = connections.Registry.Types.Where(t => ConnectionRegistry.Provides(t.Descriptor, SpeechTranscription.CapabilityKey)).Select(t => t.Descriptor.Id).ToList();
        var own = (await db.Set<Connection>().AsNoTracking().Where(c => c.OwnerId == userId && types.Contains(c.TypeId)).ToListAsync(ct))
            .Where(c => ConnectionService.FeaturesOf(c).ContainsKey(SpeechTranscription.CapabilityKey))
            .OrderBy(c => c.Name, StringComparer.OrdinalIgnoreCase)
            .ToList();
        var items = new List<TranscriptionConnectionItem>();
        var instance = await processing.InstanceAsync(ct);
        Guid? listed = null;
        if (instance is not null && ConnectionService.FeaturesOf(instance.Connection).ContainsKey(SpeechTranscription.CapabilityKey)
            && TranscriptionProcessing.MayUse(instance, TranscriptionOrigin.Manual, AuthPolicies.IsAdmin(user)))
        {
            items.Add(Item(instance.Connection, connections, hosted, true));
            listed = instance.Connection.Id;
        }
        items.AddRange(own.Where(c => c.Id != listed).Select(c => Item(c, connections, hosted, false)));
        return items;
    }

    private static TranscriptionConnectionItem Item(Connection connection, ConnectionService connections, HostedAuthorizations hosted, bool instanceDefault)
    {
        var destination = hosted.DestinationOf(connection);
        var type = connections.Registry.Type(connection.TypeId);
        var provider = type?.Descriptor.Presets.FirstOrDefault(p => p.Id == connection.PresetId)?.Name ?? type?.Descriptor.Name ?? connection.TypeId;
        var translate = ConnectionService.FeaturesOf(connection).TryGetValue(SpeechTranscription.CapabilityKey, out var offered) && offered.Contains(SpeechTranscription.Translate);
        return new TranscriptionConnectionItem(connection.Id, connection.Name, TranscriptionProcessing.ModelOf(connection), provider,
            destination is null ? null : new ConnectionEndpoints.DestinationItem(destination.Origin, destination.Host, destination.Hosted), instanceDefault, translate);
    }

    private static async Task<IResult> TranscribeAsync(Guid fileId, TranscribeRequest body, ClaimsPrincipal user, AvenvailDbContext db, ConnectionService connections,
        TranscriptionProcessing processing, HostedAuthorizations hosted, TranscriptionService service, ILoggerFactory loggers, CancellationToken ct)
    {
        var userId = FileEndpoints.OwnerId(user);
        if (!await db.Files.AnyAsync(f => f.Id == fileId && f.OwnerId == userId && f.State == FileState.Active, ct))
        {
            return ApiProblems.NotFound();
        }
        if (LanguageProblem(body.Language) is { } invalid)
        {
            return invalid;
        }
        var usable = await UsableAsync(user, db, connections, processing, hosted, ct);
        var chosen = usable.FirstOrDefault(c => c.Id == body.ConnectionId);
        if (chosen is null)
        {
            return ApiProblems.Result(StatusCodes.Status404NotFound, "connection_not_found", "Choose a transcription connection you can use.");
        }
        if (chosen.Destination is not { } destination)
        {
            return ApiProblems.Result(StatusCodes.Status409Conflict, "connection_needs_setup", "This connection's address can't be used. Check its settings.");
        }
        if (destination.Hosted && body.Destination != destination.Origin)
        {
            return ApiProblems.Result(StatusCodes.Status409Conflict, "connection_destination_changed", "This connection's address changed. Review where it sends the recording and try again.");
        }
        try
        {
            var ticket = await service.RequestAsync(new TranscriptionAsk(userId, chosen.Id, TranscriptionOrigin.Manual, RequestedBy: userId, FileId: fileId,
                Language: body.Language, Translate: body.Translate == true, OverwriteEditedConfirmed: body.OverwriteEdited == true, ConfirmedDestination: body.Destination), ct);
            loggers.CreateLogger(typeof(TranscriptionEndpoints)).LogInformation("Transcription of file {FileId} requested with connection {ConnectionId}", fileId, chosen.Id);
            return Results.Accepted(value: new TranscribeResponse(ticket.ConsumerId, ticket.JobId, ticket.Joined));
        }
        catch (TranscriptionRequestException e)
        {
            var status = e.Code switch
            {
                "transcript_edited" or "connection_destination_changed" or "connection_needs_setup" or "hosted_not_authorized" => StatusCodes.Status409Conflict,
                "file_unavailable" or "connection_missing" => StatusCodes.Status404NotFound,
                _ => StatusCodes.Status400BadRequest,
            };
            return ApiProblems.Result(status, e.Code, e.Message);
        }
    }

    private static async Task<IResult> WithdrawAsync(Guid fileId, Guid consumerId, ClaimsPrincipal user, AvenvailDbContext db, TranscriptionService service, CancellationToken ct)
    {
        var userId = FileEndpoints.OwnerId(user);
        var owned = await (from c in db.Set<TranscriptionJobConsumer>().AsNoTracking()
                           join j in db.Set<TranscriptionJob>().AsNoTracking() on c.JobId equals j.Id
                           where c.Id == consumerId && j.FileId == fileId && c.RequestedBy == userId && j.OwnerId == userId
                           select c.Id).AnyAsync(ct);
        if (!owned)
        {
            return ApiProblems.NotFound();
        }
        await service.DetachAsync(consumerId, ct);
        return Results.NoContent();
    }

    private static async Task<IResult> CancelJobAsync(Guid jobId, AvenvailDbContext db, TranscriptionService service, CancellationToken ct)
    {
        if (!await db.Set<TranscriptionJob>().AnyAsync(j => j.Id == jobId, ct))
        {
            return ApiProblems.NotFound();
        }
        await service.CancelJobAsync(jobId, ct);
        return Results.NoContent();
    }

    internal static IResult? LanguageProblem(string? language) =>
        string.IsNullOrWhiteSpace(language) || (language.Length <= 35 && LanguagePattern().IsMatch(language.Trim()))
            ? null
            : ApiProblems.Result(StatusCodes.Status400BadRequest, "transcription_language_invalid", "Use a language code such as en, de or pt-BR, or leave it empty to detect the language.");

    [GeneratedRegex("^[A-Za-z]{2,3}(-[A-Za-z0-9]{2,8})*$")]
    private static partial Regex LanguagePattern();
}
