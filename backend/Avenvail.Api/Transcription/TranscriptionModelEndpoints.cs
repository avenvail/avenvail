using System.Security.Claims;
using System.Text.Json.Nodes;
using Microsoft.EntityFrameworkCore;
using Avenvail.Api.Common;
using Avenvail.Api.Connections;
using Avenvail.Api.Data;
using Avenvail.Api.Files;
using Avenvail.Api.Jobs;
using Avenvail.Api.Processing;
using Avenvail.Api.Security;
using Avenvail.Api.Workflows;
using Avenvail.Plugins.Capabilities;
using Avenvail.Plugins.Connections;
using Avenvail.Plugins.Workflows;

namespace Avenvail.Api.Transcription;

/// <summary>
/// The Models section of a transcription connection whose engine installs its own models. Anyone can see what's installed on a
/// connection they own; downloading, removing and checking files change the worker for everyone, so they're for admins.
/// </summary>
public static class TranscriptionModelEndpoints
{
    public static readonly TimeSpan MaxDuration = TimeSpan.FromSeconds(30);

    /// <param name="CanManage">Whether this user may download, remove and check models.</param>
    public sealed record TranscriptionModelsResponse(IReadOnlyList<TranscriptionModelItem> Models, IReadOnlyList<TranscriptionUnknownFile> UnknownFiles, long? FreeBytes, bool CanManage);

    /// <param name="Connections">The connections that transcribe with this model on the same worker. Removing it leaves them needing a model.</param>
    public sealed record TranscriptionModelItem(
        string Id,
        string Label,
        string Description,
        long Size,
        string? Quantization,
        bool Translate,
        bool Recommended,
        long? PeakMemoryAmd64,
        long? PeakMemoryArm64,
        string Status,
        double? Progress,
        long? DownloadedBytes,
        bool Loaded,
        bool InUse,
        string? ErrorCode,
        string? Error,
        IReadOnlyList<TranscriptionModelConnection> Connections);

    /// <param name="Owner">The owner's user name when it isn't the signed-in user.</param>
    public sealed record TranscriptionModelConnection(Guid Id, string Name, string? Owner);

    public static void MapTranscriptionModelEndpoints(this IEndpointRouteBuilder app)
    {
        var group = app.MapGroup("/api/v1/connections/{id:guid}/transcription/models");
        group.MapGet("", ListAsync).RequireAuthorization(AuthPolicies.Session).WithName("ListTranscriptionModels").WithSummary("List a transcription worker's models").Produces<TranscriptionModelsResponse>();
        group.MapPost("/refresh", RefreshAsync).RequireAuthorization(AuthPolicies.Admin).DisableAntiforgery().WithName("RefreshTranscriptionModels").WithSummary("Check a transcription worker's model files again").Produces<TranscriptionModelsResponse>();
        group.MapPost("/{model}/download", DownloadAsync).RequireAuthorization(AuthPolicies.Admin).DisableAntiforgery().WithName("DownloadTranscriptionModel").WithSummary("Download a transcription model").Produces<TranscriptionModelsResponse>();
        group.MapDelete("/{model}/download", CancelDownloadAsync).RequireAuthorization(AuthPolicies.Admin).DisableAntiforgery().WithName("CancelTranscriptionModelDownload").WithSummary("Cancel a transcription model download").Produces<TranscriptionModelsResponse>();
        group.MapDelete("/{model}", RemoveAsync).RequireAuthorization(AuthPolicies.Admin).DisableAntiforgery().WithName("RemoveTranscriptionModel").WithSummary("Remove a transcription model").Produces<TranscriptionModelsResponse>();
        app.MapPost("/api/v1/connections/draft/transcription/models", DraftAsync).RequireAuthorization(AuthPolicies.Session).DisableAntiforgery()
            .WithName("ListDraftTranscriptionModels").WithSummary("List the models of an unsaved transcription connection").Produces<TranscriptionModelsResponse>();
    }

    private static Task<IResult> ListAsync(Guid id, ClaimsPrincipal user, AvenvailDbContext db, ConnectionService connections, ConnectionRegistry registry, JobQueue queue, CancellationToken ct) =>
        WithClientAsync(id, user, db, connections, registry, queue, (_, client, token) => client.ListAsync(token), ct);

    private static Task<IResult> RefreshAsync(Guid id, ClaimsPrincipal user, AvenvailDbContext db, ConnectionService connections, ConnectionRegistry registry, JobQueue queue, CancellationToken ct) =>
        WithClientAsync(id, user, db, connections, registry, queue, (_, client, token) => client.RefreshAsync(token), ct);

    private static Task<IResult> DownloadAsync(Guid id, string model, ClaimsPrincipal user, AvenvailDbContext db, ConnectionService connections, ConnectionRegistry registry, JobQueue queue, CancellationToken ct) =>
        WithClientAsync(id, user, db, connections, registry, queue, async (_, client, token) =>
        {
            await client.DownloadAsync(model, token);
            return await client.ListAsync(token);
        }, ct);

    private static Task<IResult> CancelDownloadAsync(Guid id, string model, ClaimsPrincipal user, AvenvailDbContext db, ConnectionService connections, ConnectionRegistry registry, JobQueue queue, CancellationToken ct) =>
        WithClientAsync(id, user, db, connections, registry, queue, async (_, client, token) =>
        {
            await client.CancelDownloadAsync(model, token);
            return await client.ListAsync(token);
        }, ct);

    /// <summary>
    /// Refused while a job uses the model. When connections still transcribe with it, the first request is refused with them
    /// listed, so the page can warn; <paramref name="force"/> removes it anyway.
    /// </summary>
    private static async Task<IResult> RemoveAsync(Guid id, string model, bool? force, ClaimsPrincipal user, AvenvailDbContext db, ConnectionService connections, ConnectionRegistry registry, JobQueue queue, CancellationToken ct)
    {
        if (force != true)
        {
            var entity = await connections.EntityAsync(FileEndpoints.OwnerId(user), id, ct);
            if (entity is not null && entity.TypeId == WorkerTypeId)
            {
                var dependents = await DependentsAsync(db, entity, FileEndpoints.OwnerId(user), ct);
                if (dependents.TryGetValue(model, out var needed) && needed.Count > 0)
                {
                    return ApiProblems.Result(StatusCodes.Status409Conflict, "transcription_model_needed",
                        $"{needed.Count} connection{(needed.Count == 1 ? "" : "s")} transcribe{(needed.Count == 1 ? "s" : "")} with {model}: {string.Join(", ", needed.Select(d => d.Name))}. They'll need a model until you install it again.",
                        new { names = string.Join(", ", needed.Select(d => d.Name)), count = needed.Count });
                }
            }
        }
        return await WithClientAsync(id, user, db, connections, registry, queue, async (_, client, token) =>
        {
            await client.RemoveAsync(model, token);
            return await client.ListAsync(token);
        }, ct);
    }

    private static async Task<IResult> DraftAsync(ConnectionEndpoints.DraftRequest body, ClaimsPrincipal user, ConnectionService connections, ConnectionRegistry registry, CancellationToken ct)
    {
        var draft = await ConnectionEndpoints.DraftAsync(body, user, connections, ct);
        if (draft.Problem is { } problem)
        {
            return problem;
        }
        return await CallAsync(draft.Connection!, connections, registry, (client, token) => client.ListAsync(token),
            list => Response(list, new Dictionary<string, List<TranscriptionModelConnection>>(), AuthPolicies.IsAdmin(user)), ct);
    }

    private const string WorkerTypeId = "avenvail.transcription.worker";

    private static async Task<IResult> WithClientAsync(
        Guid id,
        ClaimsPrincipal user,
        AvenvailDbContext db,
        ConnectionService connections,
        ConnectionRegistry registry,
        JobQueue queue,
        Func<ResolvedConnection, ITranscriptionModels, CancellationToken, Task<TranscriptionModelList>> call,
        CancellationToken ct)
    {
        var ownerId = FileEndpoints.OwnerId(user);
        var entity = await connections.EntityAsync(ownerId, id, ct);
        if (entity is null)
        {
            return ApiProblems.Result(StatusCodes.Status404NotFound, "connection_not_found", "That connection no longer exists.");
        }
        if (await connections.ResolveAsync(entity, ct) is not { } connection)
        {
            return ApiProblems.Result(StatusCodes.Status409Conflict, "connection_needs_setup", "This connection's settings can't be used any more. Enter them again.");
        }
        var dependents = entity.TypeId == WorkerTypeId ? await DependentsAsync(db, entity, ownerId, ct) : [];
        TranscriptionModelList? listed = null;
        var result = await CallAsync(connection, connections, registry, (client, token) => call(connection, client, token),
            list => Response(listed = list, dependents, AuthPolicies.IsAdmin(user)), ct);
        if (listed is not null && AuthPolicies.IsAdmin(user))
        {
            await ReconsiderWaitingFilesAsync(db, queue, entity, listed, ct);
        }
        return result;
    }

    /// <summary>
    /// Once the model the processing connection transcribes with is installed, files in use that processing skipped while it was
    /// missing are looked at again. Nothing else tells Avenvail a download finished, and the Models section lists models until it
    /// has. The list may come from any connection to the same worker.
    /// </summary>
    private static async Task ReconsiderWaitingFilesAsync(AvenvailDbContext db, JobQueue queue, Connection listedFor, TranscriptionModelList list, CancellationToken ct)
    {
        var chosenId = await db.ProcessorSettings.Where(p => p.Processor == TranscriptionProcessor.ProcessorId).Select(p => p.ConnectionId).SingleOrDefaultAsync(ct);
        var chosen = chosenId == listedFor.Id ? listedFor
            : chosenId is { } id ? await db.Set<Connection>().AsNoTracking().SingleOrDefaultAsync(c => c.Id == id, ct)
            : null;
        if (chosen is null
            || (chosen.Id != listedFor.Id && (chosen.TypeId != WorkerTypeId || listedFor.TypeId != WorkerTypeId
                || WorkerOf(chosen.Settings) is not { } worker || worker != WorkerOf(listedFor.Settings)))
            || ModelOf(chosen.Settings) is not { } model || !list.Models.Any(m => m.Id == model && m.Status == "installed")
            || !await db.ProcessorRuns.AnyAsync(r => r.Processor == TranscriptionProcessor.ProcessorId && r.State == ProcessorRunState.Skipped
                && r.SkipReason == ProcessorSkipReasons.NeedsModel && db.Files.Any(f => f.Id == r.FileId && f.State == FileState.Active), ct))
        {
            return;
        }
        await ProcessBacklogJob.QueueForChosenConnectionAsync(db, queue, chosen.Id, ct);
        await db.SaveChangesAsync(ct);
    }

    private static async Task<IResult> CallAsync(
        ResolvedConnection connection,
        ConnectionService connections,
        ConnectionRegistry registry,
        Func<ITranscriptionModels, CancellationToken, Task<TranscriptionModelList>> call,
        Func<TranscriptionModelList, TranscriptionModelsResponse> respond,
        CancellationToken ct)
    {
        if (!ConnectionRegistry.Provides(connection.Type.Descriptor, SpeechTranscription.CapabilityKey))
        {
            return ApiProblems.Result(StatusCodes.Status400BadRequest, "connection_not_transcription", "This connection doesn't transcribe speech.");
        }
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
        limit.CancelAfter(MaxDuration);
        await using var lease = ConnectionClientLease.Create(connections, connection, registry.Capability(SpeechTranscription.CapabilityKey)!);
        var client = lease.Client;
        try
        {
            if (client is not ITranscriptionModels models)
            {
                return ApiProblems.Result(StatusCodes.Status400BadRequest, "connection_no_models", "This connection's server manages its own models.");
            }
            return Results.Json(respond(await call(models, limit.Token)), WorkflowJson.Options);
        }
        catch (Exception e) when ((e as NodeException ?? Outbound.Failure(e, limit.Token)) is { } failure)
        {
            var described = Redactor.Describe(failure, connection.Secrets);
            return ApiProblems.Result(StatusOf(described.Code), described.Code, described.Message);
        }
    }

    internal static int StatusOf(string code) => code switch
    {
        TranscriptionErrors.ModelInUse or "transcription_download_busy" or "transcription_already_installed" or "transcription_not_downloading" or "transcription_not_enough_space"
            => StatusCodes.Status409Conflict,
        TranscriptionErrors.ModelMissing => StatusCodes.Status404NotFound,
        _ => StatusCodes.Status502BadGateway,
    };

    private static TranscriptionModelsResponse Response(TranscriptionModelList list, IReadOnlyDictionary<string, List<TranscriptionModelConnection>> dependents, bool canManage) =>
        new([.. list.Models.Select(m => new TranscriptionModelItem(m.Id, m.Label, m.Description, m.Size, m.Quantization, m.Translate, m.Recommended, m.PeakMemoryAmd64, m.PeakMemoryArm64,
            m.Status, m.Progress, m.DownloadedBytes, m.Loaded, m.InUse, m.ErrorCode, m.Error, dependents.TryGetValue(m.Id, out var d) ? d : []))],
            list.UnknownFiles, list.FreeBytes, canManage);

    /// <summary>
    /// The worker connections, of any user, that reach the same worker as <paramref name="connection"/>, by the model they
    /// transcribe with. Only an admin sees other users' connections.
    /// </summary>
    internal static async Task<Dictionary<string, List<TranscriptionModelConnection>>> DependentsAsync(AvenvailDbContext db, Connection connection, Guid viewerId, CancellationToken ct)
    {
        var result = new Dictionary<string, List<TranscriptionModelConnection>>(StringComparer.Ordinal);
        if (WorkerOf(connection.Settings) is not { } worker)
        {
            return result;
        }
        var viewerIsAdmin = await db.Users.AnyAsync(u => u.Id == viewerId && u.Role == UserRole.Admin, ct);
        var candidates = await db.Set<Connection>().AsNoTracking()
            .Where(c => c.TypeId == WorkerTypeId && (viewerIsAdmin || c.OwnerId == viewerId))
            .Select(c => new { c.Id, c.Name, c.OwnerId, c.Settings })
            .ToListAsync(ct);
        var owners = await db.Users.AsNoTracking().Where(u => candidates.Select(c => c.OwnerId).Contains(u.Id)).ToDictionaryAsync(u => u.Id, u => u.UserName, ct);
        foreach (var c in candidates.OrderBy(c => c.Name, StringComparer.OrdinalIgnoreCase))
        {
            if (WorkerOf(c.Settings) != worker || ModelOf(c.Settings) is not { } model)
            {
                continue;
            }
            if (!result.TryGetValue(model, out var list))
            {
                result[model] = list = [];
            }
            list.Add(new TranscriptionModelConnection(c.Id, c.Name, c.OwnerId == viewerId ? null : owners.GetValueOrDefault(c.OwnerId)));
        }
        return result;
    }

    internal static string? WorkerOf(string settings)
    {
        try
        {
            return JsonNode.Parse(settings)?["url"]?.GetValue<string>() is { } url && Uri.TryCreate(url.Trim(), UriKind.Absolute, out var uri)
                ? (uri.GetLeftPart(UriPartial.Authority) + uri.AbsolutePath.TrimEnd('/')).ToLowerInvariant()
                : null;
        }
        catch (Exception e) when (e is System.Text.Json.JsonException or InvalidOperationException)
        {
            return null;
        }
    }

    private static string? ModelOf(string settings)
    {
        try
        {
            return JsonNode.Parse(settings)?["model"]?.GetValue<string>() is { Length: > 0 } model ? model : null;
        }
        catch (Exception e) when (e is System.Text.Json.JsonException or InvalidOperationException)
        {
            return null;
        }
    }
}
