using System.Globalization;
using System.Security.Claims;
using System.Text;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Tessra.Api.Auth;
using Tessra.Api.Common;
using Tessra.Api.Configuration;
using Tessra.Api.Data;
using Tessra.Api.Files;
using Tessra.Api.Jobs;
using Tessra.Api.Security;
using Tessra.Api.Storage;

namespace Tessra.Api.Imports;

/// <summary>Imports from other file hosts and folders, for administrators (Settings > Imports).</summary>
public static class ImportEndpoints
{
    public sealed record SourceKindItem(string Kind, bool Available);

    public sealed record Capabilities(SourceKindItem[] Sources, string[] Roots, long MaxFileBytes);

    public sealed record FolderSourceRequest(string Root, string? Path);

    public sealed record CreateImportRequest(string Kind, FolderSourceRequest? Folder, Guid TargetUserId, string? TargetFolderName);

    public sealed record ImportNewRequest(Guid? TargetUserId, string? TargetFolderName);

    public sealed record GroupCount(string Kind, string Plan, string State, string? Reason, int Count, long Bytes);

    public sealed record Progress(string? Name, long Bytes, long Size);

    public sealed record RunItem(
        Guid Id, Guid SourceId, string SourceKind, string SourceName, string State, bool Interrupted,
        Guid TargetUserId, string? TargetUserName, string? TargetFolderName,
        DateTime CreatedAt, DateTime? StartedAt, DateTime? CompletedAt, string? Error,
        long BytesDone, Progress? Current, string[] Actions);

    public sealed record RunDetail(RunItem Run, GroupCount[] Groups, long BytesPlanned, long? AvailableBytes);

    public sealed record ItemRow(Guid Id, string Kind, string Key, string Name, long Size, string Plan, string State, string? Reason, string? Error, Guid? TargetId);

    public sealed record ItemPage(ItemRow[] Items, int? Next);

    public static void MapImportEndpoints(this IEndpointRouteBuilder app)
    {
        var imports = app.MapGroup("/api/v1/imports").RequireAuthorization(AuthPolicies.Admin);
        imports.MapGet("/capabilities", Capability);
        imports.MapGet("/", ListAsync);
        imports.MapPost("/", CreateAsync).DisableAntiforgery();
        imports.MapGet("/{id:guid}", GetAsync);
        imports.MapGet("/{id:guid}/items", ItemsAsync);
        imports.MapGet("/{id:guid}/report.csv", ReportAsync);
        imports.MapPost("/{id:guid}/start", StartAsync).DisableAntiforgery();
        imports.MapPost("/{id:guid}/pause", PauseAsync).DisableAntiforgery();
        imports.MapPost("/{id:guid}/resume", ResumeAsync).DisableAntiforgery();
        imports.MapPost("/{id:guid}/cancel", CancelAsync).DisableAntiforgery();
        imports.MapPost("/{id:guid}/retry-failed", RetryFailedAsync).DisableAntiforgery();
        imports.MapPost("/sources/{sourceId:guid}/runs", ImportNewAsync).DisableAntiforgery();
    }

    private static Capabilities Capability(IEnumerable<IImportReader> readers, IOptions<TessraOptions> options) =>
        new([.. readers.Select(r => new SourceKindItem(r.Kind, r.Available))], [.. options.Value.Imports.Roots], options.Value.MaxUploadBytes);

    private static async Task<RunItem[]> ListAsync(TessraDbContext db, CancellationToken ct)
    {
        var runs = await db.ImportRuns.AsNoTracking().Include(r => r.Source).OrderByDescending(r => r.CreatedAt).Take(200).ToListAsync(ct);
        return [.. await ItemsForAsync(db, runs, ct)];
    }

    private static async Task<IResult> CreateAsync(CreateImportRequest body, ClaimsPrincipal user, TessraDbContext db, IEnumerable<IImportReader> readers, IOptions<TessraOptions> options, JobQueue jobs, CancellationToken ct)
    {
        if (readers.FirstOrDefault(r => r.Kind == body.Kind && r.Available) is not FolderImportReader folders || body.Folder is null)
        {
            return ApiProblems.Result(StatusCodes.Status400BadRequest, "import_source_unavailable", "That import source isn't available on this server.");
        }
        if (await TargetProblemAsync(db, body.TargetUserId, body.TargetFolderName, ct) is { } problem)
        {
            return problem;
        }
        string directory;
        try
        {
            directory = folders.ResolveDirectory(body.Folder.Root, body.Folder.Path ?? "");
        }
        catch (ImportSourceException e)
        {
            return ApiProblems.Result(StatusCodes.Status400BadRequest, $"import_{e.Code}", e.Message);
        }
        if (await BusyAsync(db, null, ct))
        {
            return Busy();
        }

        var root = ImportPaths.FindRoot(options.Value.Imports.Roots, body.Folder.Root)!;
        var identity = directory;
        var source = await db.ImportSources.SingleOrDefaultAsync(s => s.Kind == FolderImportReader.KindName && s.IdentityKey == identity, ct);
        if (source is null)
        {
            var relative = ImportPaths.Relative(root, directory);
            source = new ImportSource
            {
                Kind = FolderImportReader.KindName,
                IdentityKey = identity,
                Name = relative == "." ? Path.GetFileName(directory) is { Length: > 0 } n ? n : directory : relative,
                Settings = JsonSerializer.Serialize(new FolderSourceSettings(body.Folder.Root, relative == "." ? "" : relative), JsonSerializerOptions.Web),
                CreatedById = Audit.ActorId(user),
            };
            db.ImportSources.Add(source);
        }
        var run = await NewRunAsync(db, jobs, source, Audit.ActorId(user), body.TargetUserId, Clean(body.TargetFolderName), ct);
        return Results.Created($"/api/v1/imports/{run.Id}", (await ItemsForAsync(db, [run], ct))[0]);
    }

    private static async Task<IResult> ImportNewAsync(Guid sourceId, ImportNewRequest body, ClaimsPrincipal user, TessraDbContext db, JobQueue jobs, CancellationToken ct)
    {
        var source = await db.ImportSources.SingleOrDefaultAsync(s => s.Id == sourceId, ct);
        if (source is null)
        {
            return ApiProblems.NotFound();
        }
        var last = await db.ImportRuns.AsNoTracking().Where(r => r.SourceId == sourceId).OrderByDescending(r => r.CreatedAt).FirstOrDefaultAsync(ct);
        var targetUser = body.TargetUserId ?? last?.TargetUserId ?? Audit.ActorId(user);
        var folder = body.TargetUserId is null && body.TargetFolderName is null ? last?.TargetFolderName : Clean(body.TargetFolderName);
        if (await TargetProblemAsync(db, targetUser, folder, ct) is { } problem)
        {
            return problem;
        }
        if (await BusyAsync(db, null, ct))
        {
            return Busy();
        }
        var run = await NewRunAsync(db, jobs, source, Audit.ActorId(user), targetUser, folder, ct);
        return Results.Created($"/api/v1/imports/{run.Id}", (await ItemsForAsync(db, [run], ct))[0]);
    }

    private static async Task<ImportRun> NewRunAsync(TessraDbContext db, JobQueue jobs, ImportSource source, Guid actor, Guid targetUser, string? folder, CancellationToken ct)
    {
        var run = new ImportRun
        {
            SourceId = source.Id,
            Source = source,
            TargetUserId = targetUser,
            TargetFolderName = folder,
            CreatedById = actor,
        };
        db.ImportRuns.Add(run);
        jobs.Add(ImportJob.Type, ImportJob.Payload(run.Id), ImportJob.DedupKey(run.Id));
        Audit.Add(db, actor, "import.scan", run.Id, new { source = source.Kind, sourceId = source.Id, targetUserId = targetUser });
        await db.SaveChangesAsync(ct);
        return run;
    }

    private static async Task<IResult> GetAsync(Guid id, TessraDbContext db, IStorageProvider storage, CancellationToken ct)
    {
        var run = await db.ImportRuns.AsNoTracking().Include(r => r.Source).SingleOrDefaultAsync(r => r.Id == id, ct);
        if (run is null)
        {
            return ApiProblems.NotFound();
        }
        var groups = await db.ImportItems.AsNoTracking().Where(i => i.RunId == id)
            .GroupBy(i => new { i.Kind, i.Plan, i.State, i.Reason })
            .Select(g => new { g.Key, Count = g.Count(), Bytes = g.Sum(i => i.Size) })
            .ToListAsync(ct);
        var planned = groups
            .Where(g => g.Key.Kind == ImportItemKind.File && g.Key.Plan is ImportPlan.Import or ImportPlan.ImportPrivately)
            .Sum(g => g.Bytes);
        return Results.Ok(new RunDetail(
            (await ItemsForAsync(db, [run], ct))[0],
            [.. groups.Select(g => new GroupCount(Name(g.Key.Kind), Name(g.Key.Plan), Name(g.Key.State), g.Key.Reason, g.Count, g.Bytes))],
            planned,
            storage is IStorageCapacity capacity ? capacity.GetAvailableBytes() : null));
    }

    private static async Task<IResult> ItemsAsync(Guid id, TessraDbContext db, string? state, string? plan, string? reason, string? kind, int? after, int? limit, CancellationToken ct)
    {
        if (!await db.ImportRuns.AnyAsync(r => r.Id == id, ct))
        {
            return ApiProblems.NotFound();
        }
        var take = Math.Clamp(limit ?? 100, 1, 500);
        var query = db.ImportItems.AsNoTracking().Where(i => i.RunId == id);
        if (state is not null)
        {
            if (!Enum.TryParse<ImportItemState>(state.Replace("_", ""), ignoreCase: true, out var s))
            {
                return ApiProblems.Result(StatusCodes.Status400BadRequest, "invalid_filter", "Unknown item state.");
            }
            query = query.Where(i => i.State == s);
        }
        if (kind is not null)
        {
            if (!Enum.TryParse<ImportItemKind>(kind, ignoreCase: true, out var k))
            {
                return ApiProblems.Result(StatusCodes.Status400BadRequest, "invalid_filter", "Unknown item kind.");
            }
            query = query.Where(i => i.Kind == k);
        }
        if (plan is not null)
        {
            if (!Enum.TryParse<ImportPlan>(plan.Replace("_", ""), ignoreCase: true, out var p))
            {
                return ApiProblems.Result(StatusCodes.Status400BadRequest, "invalid_filter", "Unknown item plan.");
            }
            query = query.Where(i => i.Plan == p);
        }
        if (reason is not null)
        {
            var reasons = reason.Split(',', StringSplitOptions.RemoveEmptyEntries);
            query = reasons is ["none"] ? query.Where(i => i.Reason == null) : query.Where(i => i.Reason != null && reasons.Contains(i.Reason));
        }
        if (after is { } seq)
        {
            query = query.Where(i => i.Sequence > seq);
        }
        var items = await query.OrderBy(i => i.Sequence).Take(take + 1).ToListAsync(ct);
        var next = items.Count > take ? items[take - 1].Sequence : (int?)null;
        return Results.Ok(new ItemPage([.. items.Take(take).Select(Row)], next));
    }

    private static async Task ReportAsync(Guid id, HttpContext http, TessraDbContext db, CancellationToken ct)
    {
        if (!await db.ImportRuns.AnyAsync(r => r.Id == id, ct))
        {
            await ApiProblems.Write(http, StatusCodes.Status404NotFound, "not_found", "The requested resource does not exist.");
            return;
        }
        http.Response.ContentType = "text/csv; charset=utf-8";
        http.Response.Headers.ContentDisposition = $"attachment; filename=\"import-{id:N}.csv\"";
        await using var writer = new StreamWriter(http.Response.Body, new UTF8Encoding(false));
        await writer.WriteLineAsync("kind,path,size,plan,state,reason,error,tessra_id");
        var after = -1;
        while (true)
        {
            var page = await db.ImportItems.AsNoTracking().Where(i => i.RunId == id && i.Sequence > after)
                .OrderBy(i => i.Sequence).Take(1000).ToListAsync(ct);
            if (page.Count == 0)
            {
                break;
            }
            foreach (var i in page)
            {
                await writer.WriteLineAsync(string.Join(',',
                    Name(i.Kind), Csv(i.Key), i.Size.ToString(CultureInfo.InvariantCulture), Name(i.Plan), Name(i.State),
                    Csv(i.Reason), Csv(i.Error), i.TargetId?.ToString() ?? ""));
            }
            after = page[^1].Sequence;
        }
    }

    private static async Task<IResult> StartAsync(Guid id, ClaimsPrincipal user, TessraDbContext db, JobQueue jobs, CancellationToken ct)
    {
        var run = await db.ImportRuns.SingleOrDefaultAsync(r => r.Id == id, ct);
        if (run is null)
        {
            return ApiProblems.NotFound();
        }
        if (run.State != ImportRunState.Ready)
        {
            return WrongState();
        }
        if (await BusyAsync(db, id, ct))
        {
            return Busy();
        }
        var now = DateTime.UtcNow;
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        await db.ImportItems.Where(i => i.RunId == id && i.Plan == ImportPlan.Skip && i.State == ImportItemState.Pending)
            .ExecuteUpdateAsync(s => s.SetProperty(i => i.State, ImportItemState.Skipped).SetProperty(i => i.CompletedAt, now), ct);
        run.State = ImportRunState.Running;
        run.StartedAt = now;
        jobs.Add(ImportJob.Type, ImportJob.Payload(id), ImportJob.DedupKey(id));
        Audit.Add(db, Audit.ActorId(user), "import.start", id);
        await db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);
        return Results.NoContent();
    }

    private static async Task<IResult> PauseAsync(Guid id, TessraDbContext db, CancellationToken ct)
    {
        var run = await db.ImportRuns.SingleOrDefaultAsync(r => r.Id == id, ct);
        if (run is null)
        {
            return ApiProblems.NotFound();
        }
        if (run.State != ImportRunState.Running)
        {
            return WrongState();
        }
        if (await ActiveJobAsync(db, id, ct))
        {
            run.PauseRequested = true;
        }
        else
        {
            run.State = ImportRunState.Paused;
        }
        await db.SaveChangesAsync(ct);
        return Results.NoContent();
    }

    private static async Task<IResult> ResumeAsync(Guid id, TessraDbContext db, JobQueue jobs, CancellationToken ct)
    {
        var run = await db.ImportRuns.SingleOrDefaultAsync(r => r.Id == id, ct);
        if (run is null)
        {
            return ApiProblems.NotFound();
        }
        var interrupted = run.State is ImportRunState.Running or ImportRunState.Scanning && !await ActiveJobAsync(db, id, ct);
        if (run.State != ImportRunState.Paused && !interrupted)
        {
            return WrongState();
        }
        if (await BusyAsync(db, id, ct))
        {
            return Busy();
        }
        if (run.State == ImportRunState.Paused)
        {
            run.State = ImportRunState.Running;
        }
        run.PauseRequested = false;
        run.Error = null;
        run.StartedAt ??= DateTime.UtcNow;
        await db.SaveChangesAsync(ct);
        await jobs.EnqueueAsync(ImportJob.Type, ImportJob.Payload(id), ImportJob.DedupKey(id), ct: ct);
        return Results.NoContent();
    }

    private static async Task<IResult> CancelAsync(Guid id, ClaimsPrincipal user, TessraDbContext db, CancellationToken ct)
    {
        var run = await db.ImportRuns.SingleOrDefaultAsync(r => r.Id == id, ct);
        if (run is null)
        {
            return ApiProblems.NotFound();
        }
        if (run.State is ImportRunState.Completed or ImportRunState.Canceled or ImportRunState.Failed)
        {
            return WrongState();
        }
        Audit.Add(db, Audit.ActorId(user), "import.cancel", id);
        if (run.State == ImportRunState.Running && await ActiveJobAsync(db, id, ct))
        {
            run.CancelRequested = true;
            await db.SaveChangesAsync(ct);
            return Results.NoContent();
        }
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        await db.ImportItems.Where(i => i.RunId == id && i.State == ImportItemState.Pending)
            .ExecuteUpdateAsync(s => s.SetProperty(i => i.State, ImportItemState.Canceled), ct);
        run.State = ImportRunState.Canceled;
        run.CompletedAt = DateTime.UtcNow;
        run.CurrentName = null;
        await db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);
        return Results.NoContent();
    }

    private static async Task<IResult> RetryFailedAsync(Guid id, TessraDbContext db, JobQueue jobs, CancellationToken ct)
    {
        var run = await db.ImportRuns.SingleOrDefaultAsync(r => r.Id == id, ct);
        if (run is null)
        {
            return ApiProblems.NotFound();
        }
        if (run.State is not (ImportRunState.Completed or ImportRunState.Paused or ImportRunState.Canceled))
        {
            return WrongState();
        }
        if (await BusyAsync(db, id, ct))
        {
            return Busy();
        }
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        var retried = await db.ImportItems.Where(i => i.RunId == id && i.State == ImportItemState.Failed)
            .ExecuteUpdateAsync(s => s
                .SetProperty(i => i.State, ImportItemState.Pending)
                .SetProperty(i => i.Error, (string?)null)
                .SetProperty(i => i.CompletedAt, (DateTime?)null), ct);
        if (retried == 0)
        {
            return ApiProblems.Result(StatusCodes.Status409Conflict, "import_nothing_failed", "No items in this import failed.");
        }
        run.State = ImportRunState.Running;
        run.CompletedAt = null;
        run.Error = null;
        jobs.Add(ImportJob.Type, ImportJob.Payload(id), ImportJob.DedupKey(id));
        await db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);
        return Results.NoContent();
    }

    private static async Task<List<RunItem>> ItemsForAsync(TessraDbContext db, List<ImportRun> runs, CancellationToken ct)
    {
        var ids = runs.Select(r => r.Id).ToList();
        var keys = ids.Select(ImportJob.DedupKey).ToList();
        var active = (await db.Jobs.AsNoTracking()
            .Where(j => j.DedupKey != null && keys.Contains(j.DedupKey) && (j.State == JobState.Queued || j.State == JobState.Running))
            .Select(j => j.DedupKey!)
            .ToListAsync(ct)).ToHashSet();
        var userIds = runs.Select(r => r.TargetUserId).Distinct().ToList();
        var users = await db.Users.AsNoTracking().Where(u => userIds.Contains(u.Id)).ToDictionaryAsync(u => u.Id, u => u.UserName, ct);
        var failed = (await db.ImportItems.AsNoTracking()
            .Where(i => ids.Contains(i.RunId) && i.State == ImportItemState.Failed)
            .Select(i => i.RunId).Distinct().ToListAsync(ct)).ToHashSet();
        return [.. runs.Select(r =>
        {
            var interrupted = r.State is ImportRunState.Running or ImportRunState.Scanning && !active.Contains(ImportJob.DedupKey(r.Id));
            return new RunItem(
                r.Id, r.SourceId, r.Source.Kind, r.Source.Name, Name(r.State), interrupted,
                r.TargetUserId, users.GetValueOrDefault(r.TargetUserId), r.TargetFolderName,
                r.CreatedAt, r.StartedAt, r.CompletedAt, r.Error, r.BytesDone,
                r.State == ImportRunState.Running && r.CurrentName is not null ? new Progress(r.CurrentName, r.CurrentBytes, r.CurrentSize) : null,
                Actions(r, interrupted, failed.Contains(r.Id)));
        })];
    }

    private static string[] Actions(ImportRun run, bool interrupted, bool hasFailed)
    {
        var actions = new List<string>();
        switch (run.State)
        {
            case ImportRunState.Ready:
                actions.AddRange(["start", "cancel"]);
                break;
            case ImportRunState.Running:
                actions.AddRange(interrupted ? ["resume", "cancel"] : run.CancelRequested ? [] : ["pause", "cancel"]);
                break;
            case ImportRunState.Scanning when interrupted:
                actions.AddRange(["resume", "cancel"]);
                break;
            case ImportRunState.Scanning:
                actions.Add("cancel");
                break;
            case ImportRunState.Paused:
                actions.AddRange(["resume", "cancel"]);
                break;
        }
        if (hasFailed && run.State is ImportRunState.Completed or ImportRunState.Paused or ImportRunState.Canceled)
        {
            actions.Add("retry_failed");
        }
        if (run.State is ImportRunState.Completed or ImportRunState.Canceled or ImportRunState.Failed)
        {
            actions.Add("import_new");
        }
        if (run.State is not ImportRunState.Scanning)
        {
            actions.Add("report");
        }
        return [.. actions];
    }

    private static async Task<IResult?> TargetProblemAsync(TessraDbContext db, Guid userId, string? folderName, CancellationToken ct)
    {
        if (!await db.Users.AnyAsync(u => u.Id == userId && u.DeletedAt == null && u.DisabledAt == null, ct))
        {
            return ApiProblems.Result(StatusCodes.Status400BadRequest, "import_target_user", "Choose an active user to import into.");
        }
        if (folderName is not null && FolderNames.Clean(folderName) is null)
        {
            return ApiProblems.Result(StatusCodes.Status400BadRequest, "invalid_folder_name", "That folder name isn't valid.");
        }
        return null;
    }

    private static Task<bool> BusyAsync(TessraDbContext db, Guid? except, CancellationToken ct) =>
        db.ImportRuns.AnyAsync(r => r.Id != except && (r.State == ImportRunState.Scanning || r.State == ImportRunState.Running), ct);

    private static Task<bool> ActiveJobAsync(TessraDbContext db, Guid runId, CancellationToken ct)
    {
        var key = ImportJob.DedupKey(runId);
        return db.Jobs.AnyAsync(j => j.DedupKey == key && (j.State == JobState.Queued || j.State == JobState.Running), ct);
    }

    private static IResult Busy() =>
        ApiProblems.Result(StatusCodes.Status409Conflict, "import_busy", "Another import is scanning or running. Wait for it to finish or pause it.");

    private static IResult WrongState() =>
        ApiProblems.Result(StatusCodes.Status409Conflict, "import_state", "The import can't do that in its current state.");

    private static string? Clean(string? folder) => string.IsNullOrWhiteSpace(folder) ? null : FolderNames.Clean(folder) ?? folder;

    private static ItemRow Row(ImportItem i) =>
        new(i.Id, Name(i.Kind), i.Key, i.Name, i.Size, Name(i.Plan), Name(i.State), i.Reason, i.Error, i.TargetId);

    public static string Name<T>(T value) where T : struct, Enum =>
        JsonNamingPolicy.SnakeCaseLower.ConvertName(value.ToString());

    private static string Csv(string? value)
    {
        if (string.IsNullOrEmpty(value))
        {
            return "";
        }
        var safe = value[0] is '=' or '+' or '-' or '@' ? "'" + value : value;
        return safe.Contains(',') || safe.Contains('"') || safe.Contains('\n') || safe.Contains('\r')
            ? $"\"{safe.Replace("\"", "\"\"")}\""
            : safe;
    }
}
