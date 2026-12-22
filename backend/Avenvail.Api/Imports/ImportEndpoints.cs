using System.Globalization;
using System.Security.Claims;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Avenvail.Api.ApiDocs;
using Avenvail.Api.Auth;
using Avenvail.Api.Common;
using Avenvail.Api.Configuration;
using Avenvail.Api.Data;
using Avenvail.Api.Files;
using Avenvail.Api.Imports.XBackBone;
using Avenvail.Api.Imports.Zipline;
using Avenvail.Api.Jobs;
using Avenvail.Api.Security;
using Avenvail.Api.Storage;

namespace Avenvail.Api.Imports;

/// <summary>Imports from other file hosts and folders, for administrators (Settings > Imports).</summary>
public static class ImportEndpoints
{
    public sealed record SourceKindItem(string Kind, bool Available);

    public sealed record Capabilities(SourceKindItem[] Sources, string[] Roots, long MaxFileBytes);

    public sealed record FolderSourceRequest(string Root, string? Path);

    public sealed record StorageRequest(
        string Type, string? Root, string? Path, string? Endpoint, string? Region, string? Bucket, string? Prefix,
        bool ForcePathStyle, string? AccessKey, string? SecretKey);

    public sealed record ZiplineRequest(
        Guid ExportId, string UserId, StorageRequest Storage, [property: ApiValues(typeof(ImportVisibility))] string Visibility, string[]? Hostnames,
        string? FilesRoute, string? UrlsRoute, bool Extensionless, bool ImportViews, bool ShortUrls);

    public sealed record XBackBoneDatabaseRequest(
        string Type, string? Root, string? Path, string? Host, int? Port, string? Database, string? User, string? Password);

    public sealed record XBackBoneRequest(
        XBackBoneDatabaseRequest Database, StorageRequest Storage, long UserId, [property: ApiValues(typeof(ImportVisibility))] string Visibility,
        string[]? Hostnames, string? BasePath);

    public sealed record XBackBoneUserItem(long Id, string Username, int Uploads);

    public sealed record XBackBoneDatabaseSummary(XBackBoneUserItem[] Users);

    public sealed record CreateImportRequest(
        string Kind, FolderSourceRequest? Folder, Guid TargetUserId, string? TargetFolderName, ZiplineRequest? Zipline = null,
        [property: System.Text.Json.Serialization.JsonPropertyName("xbackbone")] XBackBoneRequest? XBackBone = null);

    public sealed record ImportNewRequest(Guid? TargetUserId, string? TargetFolderName);

    public sealed record GroupCount([property: ApiValues(typeof(ImportItemKind))] string Kind, [property: ApiValues(typeof(ImportPlan))] string Plan, [property: ApiValues(typeof(ImportItemState))] string State, string? Reason, int Count, long Bytes);

    public sealed record Progress(string? Name, long Bytes, long Size);

    public sealed record RunItem(
        Guid Id, Guid SourceId, string SourceKind, string SourceName, [property: ApiValues(typeof(ImportRunState))] string State, bool Interrupted,
        Guid TargetUserId, string? TargetUserName, string? TargetFolderName,
        DateTime CreatedAt, DateTime? StartedAt, DateTime? CompletedAt, string? Error,
        long BytesDone, Progress? Current, [property: ApiValues("start", "pause", "resume", "cancel", "retry_failed", "import_new", "report", "remove_links", "revoke_shares")] string[] Actions);

    /// <summary>Shares and legacy links: planned by the scan, and how many the import's files have now.</summary>
    public sealed record LinkSummary(
        int SharesPlanned, int LinksPlanned, int LinkConflicts, int SharesActive, int LinksActive,
        [property: ApiValues(typeof(ImportVisibility))] string? Visibility, string[] Hostnames);

    public sealed record RunDetail(RunItem Run, GroupCount[] Groups, long BytesPlanned, long? AvailableBytes, LinkSummary Links);

    public sealed record ItemRow(
        Guid Id, [property: ApiValues(typeof(ImportItemKind))] string Kind, string Key, string Name, long Size, [property: ApiValues(typeof(ImportPlan))] string Plan, [property: ApiValues(typeof(ImportItemState))] string State, string? Reason, string? Error, Guid? TargetId,
        bool CreatesShare, int LinkCount, int LinkConflicts);

    public sealed record ItemPage(ItemRow[] Items, int? Next);

    public static void MapImportEndpoints(this IEndpointRouteBuilder app)
    {
        var imports = app.MapGroup("/api/v1/imports").RequireAuthorization(AuthPolicies.Admin);
        imports.MapGet("/capabilities", Capability).WithName("GetImportCapabilities").WithSummary("List import sources and roots");
        imports.MapGet("/", ListAsync).WithName("ListImports").WithSummary("List imports");
        imports.MapPost("/", CreateAsync).DisableAntiforgery().WithName("CreateImport").WithSummary("Plan an import").Produces<RunItem>(StatusCodes.Status201Created);
        imports.MapPost("/zipline/exports", ReadZiplineExportAsync).DisableAntiforgery().WithName("ReadZiplineExport").WithSummary("Read a Zipline export").WithRequestBody<JsonObject>("application/json").Produces<ZiplineExportSummary>();
        imports.MapPost("/xbackbone/inspect", InspectXBackBoneAsync).DisableAntiforgery().WithName("InspectXBackBoneDatabase").WithSummary("Read an XBackBone database's users").Produces<XBackBoneDatabaseSummary>();
        imports.MapGet("/{id:guid}", GetAsync).WithName("GetImport").WithSummary("Get an import").Produces<RunDetail>();
        imports.MapGet("/{id:guid}/items", ItemsAsync).WithName("ListImportItems").WithSummary("List an import's items").Produces<ItemPage>();
        imports.MapGet("/{id:guid}/report.csv", ReportAsync).WithName("GetImportReport").WithSummary("Download an import report").ProducesFile("text/csv");
        imports.MapPost("/{id:guid}/start", StartAsync).DisableAntiforgery().WithName("StartImport").WithSummary("Start an import").Produces(StatusCodes.Status204NoContent);
        imports.MapPost("/{id:guid}/pause", PauseAsync).DisableAntiforgery().WithName("PauseImport").WithSummary("Pause an import").Produces(StatusCodes.Status204NoContent);
        imports.MapPost("/{id:guid}/resume", ResumeAsync).DisableAntiforgery().WithName("ResumeImport").WithSummary("Resume an import").Produces(StatusCodes.Status204NoContent);
        imports.MapPost("/{id:guid}/cancel", CancelAsync).DisableAntiforgery().WithName("CancelImport").WithSummary("Cancel an import").Produces(StatusCodes.Status204NoContent);
        imports.MapPost("/{id:guid}/retry-failed", RetryFailedAsync).DisableAntiforgery().WithName("RetryImportFailed").WithSummary("Retry an import's failed items").Produces(StatusCodes.Status204NoContent);
        imports.MapPost("/{id:guid}/remove-links", RemoveLinksAsync).DisableAntiforgery().WithName("RemoveImportLinks").WithSummary("Remove an import's old links").Produces(StatusCodes.Status204NoContent);
        imports.MapPost("/{id:guid}/revoke-shares", RevokeSharesAsync).DisableAntiforgery().WithName("RevokeImportShares").WithSummary("Revoke an import's shares").Produces(StatusCodes.Status204NoContent);
        imports.MapPost("/sources/{sourceId:guid}/runs", ImportNewAsync).DisableAntiforgery().WithName("RunImportSource").WithSummary("Import new files from a source again").Produces<RunItem>(StatusCodes.Status201Created);
    }

    private static Capabilities Capability(IEnumerable<IImportReader> readers, IOptions<AvenvailOptions> options) =>
        new([.. readers.Select(r => new SourceKindItem(r.Kind, r.Available))], [.. options.Value.Imports.Roots], options.Value.MaxUploadBytes);

    private static async Task<RunItem[]> ListAsync(AvenvailDbContext db, CancellationToken ct)
    {
        var runs = await db.ImportRuns.AsNoTracking().Include(r => r.Source).OrderByDescending(r => r.CreatedAt).Take(200).ToListAsync(ct);
        return [.. await ItemsForAsync(db, runs, ct)];
    }

    private static async Task<IResult> ReadZiplineExportAsync(HttpContext ctx, ZiplineExports exports, IOptions<AvenvailOptions> options,
        AvenvailDbContext db, TimeZoneResolver zones, CancellationToken ct)
    {
        if (ctx.Features.Get<Microsoft.AspNetCore.Http.Features.IHttpMaxRequestBodySizeFeature>() is { IsReadOnly: false } bodyLimit)
        {
            bodyLimit.MaxRequestBodySize = options.Value.Imports.MaxExportBytes;
        }
        try
        {
            var actor = Audit.ActorId(ctx.User);
            var preference = await db.Users.Where(u => u.Id == actor).Select(u => u.TimeZone).SingleOrDefaultAsync(ct);
            return Results.Ok(await exports.ReadAsync(ctx.Request.Body, zones.ForAccount(preference).Zone, ct));
        }
        catch (ImportSourceException e)
        {
            return ApiProblems.Result(StatusCodes.Status400BadRequest, $"import_{e.Code}", e.Message);
        }
        catch (BadHttpRequestException e) when (e.StatusCode == StatusCodes.Status413PayloadTooLarge)
        {
            return ApiProblems.Result(StatusCodes.Status413PayloadTooLarge, "import_export_too_large", "The export is larger than Avenvail:Imports:MaxExportBytes allows.");
        }
    }

    private static async Task<IResult> CreateAsync(CreateImportRequest body, ClaimsPrincipal user, AvenvailDbContext db, IEnumerable<IImportReader> readers, IOptions<AvenvailOptions> options, JobQueue jobs, ZiplineExports exports, ImportSecrets secrets, XBackBoneDatabase xbackbone, CancellationToken ct)
    {
        if (body.Kind == ZiplineImportReader.KindName && readers.OfType<ZiplineImportReader>().FirstOrDefault() is not null && body.Zipline is not null)
        {
            return await CreateZiplineAsync(body, body.Zipline, user, db, secrets, readers.OfType<FolderImportReader>().First(), options.Value, jobs, exports, ct);
        }
        if (body.Kind == XBackBoneImportReader.KindName && readers.OfType<XBackBoneImportReader>().FirstOrDefault() is not null && body.XBackBone is not null)
        {
            return await CreateXBackBoneAsync(body, body.XBackBone, user, db, secrets, readers.OfType<FolderImportReader>().First(), xbackbone, options.Value, jobs, ct);
        }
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

    private static async Task<IResult> CreateZiplineAsync(CreateImportRequest body, ZiplineRequest request, ClaimsPrincipal user, AvenvailDbContext db,
        ImportSecrets secrets, FolderImportReader folders, AvenvailOptions options, JobQueue jobs, ZiplineExports exports, CancellationToken ct)
    {
        if (await TargetProblemAsync(db, body.TargetUserId, body.TargetFolderName, ct) is { } problem)
        {
            return problem;
        }
        var snapshot = await exports.LoadUploadAsync(request.ExportId, ct);
        if (snapshot is null)
        {
            return Invalid("zipline_export_missing", "The uploaded export is gone. Upload it again.");
        }
        if (snapshot.Users.All(u => u.Id != request.UserId))
        {
            return Invalid("zipline_user", "That Zipline user isn't in the export.");
        }
        if (!ImportVisibility.All.Contains(request.Visibility))
        {
            return Invalid("visibility_invalid", "Choose how to handle shared files.");
        }
        if (Hostnames(request.Hostnames, out var hostnames) is { } hostProblem)
        {
            return hostProblem;
        }
        if (request.Visibility == ImportVisibility.Links && hostnames.Count == 0)
        {
            return Invalid("hostnames_required", "Enter the hostnames your Zipline links used, so Avenvail knows which old links to answer.");
        }
        var filesRoute = request.FilesRoute ?? snapshot.FilesRoute;
        var urlsRoute = request.UrlsRoute ?? snapshot.UrlsRoute;
        if (!ValidRoute(filesRoute) || !ValidRoute(urlsRoute))
        {
            return Invalid("route_invalid", "Routes start with / and contain only letters, digits and - . _ ~, such as /u.");
        }

        var storage = Storage(request.Storage, folders, options);
        if (storage.Problem is { } storageProblem)
        {
            return storageProblem;
        }
        if (await BusyAsync(db, null, ct))
        {
            return Busy();
        }

        var source = await db.ImportSources.SingleOrDefaultAsync(s => s.Kind == ZiplineImportReader.KindName && s.IdentityKey == storage.Identity, ct);
        if (source is null)
        {
            source = new ImportSource
            {
                Kind = ZiplineImportReader.KindName,
                IdentityKey = storage.Identity,
                Name = hostnames.FirstOrDefault() ?? snapshot.Domains.FirstOrDefault() ?? storage.Name,
                CreatedById = Audit.ActorId(user),
            };
            db.ImportSources.Add(source);
        }
        source.Settings = JsonSerializer.Serialize(storage.Settings, JsonSerializerOptions.Web);
        source.Secrets = storage.Keys is null ? null : secrets.Protect(storage.Keys);
        var runOptions = new ZiplineRunOptions(request.UserId, request.Visibility, hostnames, filesRoute, urlsRoute,
            request.Extensionless, request.ImportViews, request.ShortUrls);
        var run = await NewRunAsync(db, jobs, source, Audit.ActorId(user), body.TargetUserId, Clean(body.TargetFolderName), ct,
            JsonSerializer.Serialize(runOptions, JsonSerializerOptions.Web), runId => exports.AssignToRun(request.ExportId, runId));
        return Results.Created($"/api/v1/imports/{run.Id}", (await ItemsForAsync(db, [run], ct))[0]);
    }

    private static async Task<IResult> InspectXBackBoneAsync(XBackBoneDatabaseRequest body, FolderImportReader folders, XBackBoneImportReader reader, CancellationToken ct)
    {
        var database = Database(body, folders);
        if (database.Problem is { } problem)
        {
            return problem;
        }
        try
        {
            var users = await reader.InspectAsync(database.Settings!, body.Password, ct);
            return Results.Ok(new XBackBoneDatabaseSummary([.. users.Select(u => new XBackBoneUserItem(u.Id, u.Username, u.Uploads))]));
        }
        catch (ImportSourceException e)
        {
            return Invalid(e.Code, e.Message);
        }
    }

    private static async Task<IResult> CreateXBackBoneAsync(CreateImportRequest body, XBackBoneRequest request, ClaimsPrincipal user, AvenvailDbContext db,
        ImportSecrets secrets, FolderImportReader folders, XBackBoneDatabase xbackbone, AvenvailOptions options, JobQueue jobs, CancellationToken ct)
    {
        if (await TargetProblemAsync(db, body.TargetUserId, body.TargetFolderName, ct) is { } problem)
        {
            return problem;
        }
        var database = Database(request.Database, folders);
        if (database.Problem is { } databaseProblem)
        {
            return databaseProblem;
        }
        if (!ImportVisibility.All.Contains(request.Visibility))
        {
            return Invalid("visibility_invalid", "Choose how to handle shared files.");
        }
        if (Hostnames(request.Hostnames, out var hostnames) is { } hostProblem)
        {
            return hostProblem;
        }
        if (request.Visibility == ImportVisibility.Links && hostnames.Count == 0)
        {
            return Invalid("hostnames_required", "Enter the hostnames your XBackBone links used, so Avenvail knows which old links to answer.");
        }
        var basePath = string.IsNullOrWhiteSpace(request.BasePath) ? "/" : "/" + request.BasePath.Trim().Trim('/');
        if (!ValidRoute(basePath))
        {
            return Invalid("route_invalid", "The base path starts with / and contains only letters, digits and - . _ ~, such as /xbackbone.");
        }
        var storage = Storage(request.Storage, folders, options);
        if (storage.Problem is { } storageProblem)
        {
            return storageProblem;
        }
        List<XBackBoneUser> users;
        try
        {
            var (connection, transaction) = await xbackbone.OpenAsync(database.Settings!, request.Database.Password, ct);
            await using (connection)
            {
                users = await XBackBoneDatabase.UsersAsync(connection, transaction, ct);
            }
        }
        catch (ImportSourceException e)
        {
            return Invalid(e.Code, e.Message);
        }
        catch (System.Data.Common.DbException e)
        {
            return Invalid("xbackbone_database_unreachable", $"Avenvail can't read the database: {e.Message}");
        }
        if (users.FirstOrDefault(u => u.Id == request.UserId) is not { } xbUser)
        {
            return Invalid("xbackbone_user", "That XBackBone user isn't in the database.");
        }
        if (await BusyAsync(db, null, ct))
        {
            return Busy();
        }

        var identity = $"{database.Identity}|{storage.Identity}";
        var source = await db.ImportSources.SingleOrDefaultAsync(s => s.Kind == XBackBoneImportReader.KindName && s.IdentityKey == identity, ct);
        if (source is null)
        {
            source = new ImportSource
            {
                Kind = XBackBoneImportReader.KindName,
                IdentityKey = identity,
                Name = hostnames.FirstOrDefault() ?? database.Name,
                CreatedById = Audit.ActorId(user),
            };
            db.ImportSources.Add(source);
        }
        source.Settings = JsonSerializer.Serialize(new XBackBoneSourceSettings(database.Settings!, storage.Settings!), JsonSerializerOptions.Web);
        var password = request.Database.Type == "mysql" && !string.IsNullOrEmpty(request.Database.Password) ? request.Database.Password : null;
        source.Secrets = password is null && storage.Keys is null ? null : secrets.Protect(new XBackBoneSecrets(password, storage.Keys));
        var runOptions = new XBackBoneRunOptions(xbUser.Id, request.Visibility, hostnames, basePath);
        var run = await NewRunAsync(db, jobs, source, Audit.ActorId(user), body.TargetUserId, Clean(body.TargetFolderName), ct,
            JsonSerializer.Serialize(runOptions, JsonSerializerOptions.Web));
        return Results.Created($"/api/v1/imports/{run.Id}", (await ItemsForAsync(db, [run], ct))[0]);
    }

    private sealed record LinkOptions(string? Visibility, string[]? Hostnames);

    private sealed record ParsedDatabase(IResult? Problem, XBackBoneDatabaseSettings? Settings = null, string Identity = "", string Name = "");

    private static ParsedDatabase Database(XBackBoneDatabaseRequest request, FolderImportReader folders)
    {
        if (request.Type == "sqlite")
        {
            var settings = new XBackBoneDatabaseSettings("sqlite", request.Root, request.Path?.Trim());
            string file;
            try
            {
                file = new XBackBoneDatabase(folders).ResolveFile(settings);
            }
            catch (ImportSourceException e)
            {
                return new(Invalid(e.Code, e.Message));
            }
            return new(null, settings, $"sqlite:{file}", Path.GetFileName(file));
        }
        if (request.Type == "mysql")
        {
            var host = request.Host?.Trim() ?? "";
            var name = request.Database?.Trim() ?? "";
            var dbUser = request.User?.Trim() ?? "";
            var port = request.Port ?? 3306;
            if (host.Length is 0 or > 253 || host.Any(c => char.IsWhiteSpace(c) || char.IsControl(c) || c is '/' or ';' or '='))
            {
                return new(Invalid("database_invalid", "Enter the MySQL server's hostname, such as mysql or db.example.com."));
            }
            if (port is < 1 or > 65535)
            {
                return new(Invalid("database_invalid", "The port must be between 1 and 65535."));
            }
            if (name.Length is 0 or > 64 || dbUser.Length is 0 or > 128)
            {
                return new(Invalid("database_invalid", "Enter the database name and user XBackBone used."));
            }
            return new(null, new XBackBoneDatabaseSettings("mysql", Host: host, Port: port, Database: name, User: dbUser),
                $"mysql:{host.ToLowerInvariant()}:{port}/{name}", $"{name} on {host}");
        }
        return new(Invalid("database_invalid", "Choose where XBackBone's database is."));
    }

    private sealed record ParsedStorage(IResult? Problem, SourceStorageSettings? Settings = null, StorageKeys? Keys = null, string Identity = "", string Name = "");

    private static ParsedStorage Storage(StorageRequest storage, FolderImportReader folders, AvenvailOptions options)
    {
        if (storage.Type == "local")
        {
            string directory;
            try
            {
                directory = folders.ResolveDirectory(storage.Root ?? "", storage.Path ?? "");
            }
            catch (ImportSourceException e)
            {
                return new(Invalid(e.Code, e.Message));
            }
            var root = ImportPaths.FindRoot(options.Imports.Roots, storage.Root ?? "")!;
            var relative = ImportPaths.Relative(root, directory);
            return new(null, new SourceStorageSettings("local", storage.Root, relative == "." ? "" : relative), null, $"local:{directory}", directory);
        }
        if (storage.Type == "s3")
        {
            if (!Uri.TryCreate(storage.Endpoint, UriKind.Absolute, out var endpoint) || endpoint.Scheme is not ("https" or "http") || !string.IsNullOrEmpty(endpoint.UserInfo))
            {
                return new(Invalid("storage_invalid", "The endpoint must be an http or https address, such as https://<account>.r2.cloudflarestorage.com."));
            }
            var bucket = storage.Bucket?.Trim() ?? "";
            if (bucket.Length is 0 or > 63 || bucket.Contains('/'))
            {
                return new(Invalid("storage_invalid", "Enter the bucket name the files are in."));
            }
            var prefix = storage.Prefix?.Trim().Trim('/') ?? "";
            if (prefix.Split('/').Any(p => p is "." or ".." || (prefix.Length > 0 && p.Length == 0)) || prefix.Any(char.IsControl))
            {
                return new(Invalid("storage_invalid", "The prefix isn't valid."));
            }
            if (string.IsNullOrWhiteSpace(storage.AccessKey) || string.IsNullOrWhiteSpace(storage.SecretKey))
            {
                return new(Invalid("credentials_required", "Enter an access key and secret key that can read the bucket."));
            }
            return new(null,
                new SourceStorageSettings("s3", Endpoint: endpoint.GetLeftPart(UriPartial.Authority), Region: storage.Region?.Trim(), Bucket: bucket, Prefix: prefix, ForcePathStyle: storage.ForcePathStyle),
                new StorageKeys(storage.AccessKey.Trim(), storage.SecretKey.Trim()),
                $"s3:{endpoint.GetLeftPart(UriPartial.Authority).ToLowerInvariant()}/{bucket}/{prefix}",
                $"{bucket}/{prefix}".TrimEnd('/'));
        }
        return new(Invalid("storage_invalid", "Choose where the files are stored."));
    }

    private static IResult? Hostnames(string[]? values, out List<string> hostnames)
    {
        hostnames = [];
        foreach (var raw in values ?? [])
        {
            if (string.IsNullOrWhiteSpace(raw))
            {
                continue;
            }
            if (LegacyHostnames.Normalize(raw) is not { } host)
            {
                return Invalid("hostname_invalid", $"'{raw}' isn't a hostname. Enter names like files.example.com, without https:// or a path.");
            }
            if (!hostnames.Contains(host))
            {
                hostnames.Add(host);
            }
        }
        return hostnames.Count > 10 ? Invalid("hostname_invalid", "Enter at most 10 hostnames.") : null;
    }

    private static bool ValidRoute(string route) =>
        route == "/" || (route.Length <= 100 && route.StartsWith('/') && route.Split('/').Skip(1).All(s => s.Length > 0 && s.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '.' or '_' or '~') && s is not ("." or "..")));

    private static IResult Invalid(string code, string message) =>
        ApiProblems.Result(StatusCodes.Status400BadRequest, $"import_{code}", message);

    private static async Task<IResult> ImportNewAsync(Guid sourceId, ImportNewRequest body, ClaimsPrincipal user, AvenvailDbContext db, JobQueue jobs, CancellationToken ct)
    {
        var source = await db.ImportSources.SingleOrDefaultAsync(s => s.Id == sourceId, ct);
        if (source is null)
        {
            return ApiProblems.NotFound();
        }
        if (source.Kind == ZiplineImportReader.KindName)
        {
            return ApiProblems.Result(StatusCodes.Status409Conflict, "import_needs_export", "Importing new files from Zipline needs a new export. Start a new Zipline import with it.");
        }
        if (source.Kind == XBackBoneImportReader.KindName && XBackBoneImportReader.NeedsSecrets(source))
        {
            return ApiProblems.Result(StatusCodes.Status409Conflict, "import_needs_credentials", "Avenvail deleted this import's credentials when it finished. Start a new XBackBone import with them.");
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
        var run = await NewRunAsync(db, jobs, source, Audit.ActorId(user), targetUser, folder, ct, last?.Options ?? "{}");
        return Results.Created($"/api/v1/imports/{run.Id}", (await ItemsForAsync(db, [run], ct))[0]);
    }

    private static async Task<ImportRun> NewRunAsync(AvenvailDbContext db, JobQueue jobs, ImportSource source, Guid actor, Guid targetUser, string? folder, CancellationToken ct,
        string options = "{}", Action<Guid>? prepare = null)
    {
        var run = new ImportRun
        {
            SourceId = source.Id,
            Source = source,
            TargetUserId = targetUser,
            TargetFolderName = folder,
            CreatedById = actor,
            Options = options,
        };
        db.ImportRuns.Add(run);
        jobs.Add(ImportJob.Type, ImportJob.Payload(run.Id), ImportJob.DedupKey(run.Id));
        Audit.Add(db, actor, "import.scan", run.Id, new { source = source.Kind, sourceId = source.Id, targetUserId = targetUser });
        prepare?.Invoke(run.Id);
        await db.SaveChangesAsync(ct);
        return run;
    }

    private static async Task<IResult> GetAsync(Guid id, AvenvailDbContext db, IStorageProvider storage, CancellationToken ct)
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
        var linkPlan = await db.ImportItems.AsNoTracking().Where(i => i.RunId == id)
            .GroupBy(_ => 1)
            .Select(g => new { Shares = g.Count(i => i.CreatesShare), Links = g.Sum(i => i.LinkCount), Conflicts = g.Sum(i => i.LinkConflicts) })
            .SingleOrDefaultAsync(ct);
        var (sharesActive, linksActive) = await LinkCountsAsync(db, id, ct);
        string? visibility = null;
        string[] hostnames = [];
        if (run.Source.Kind is ZiplineImportReader.KindName or XBackBoneImportReader.KindName
            && JsonSerializer.Deserialize<LinkOptions>(run.Options, JsonSerializerOptions.Web) is { } linkOptions)
        {
            visibility = linkOptions.Visibility;
            hostnames = linkOptions.Hostnames ?? [];
        }
        return Results.Ok(new RunDetail(
            (await ItemsForAsync(db, [run], ct))[0],
            [.. groups.Select(g => new GroupCount(Name(g.Key.Kind), Name(g.Key.Plan), Name(g.Key.State), g.Key.Reason, g.Count, g.Bytes))],
            planned,
            storage is IStorageCapacity capacity ? capacity.GetAvailableBytes() : null,
            new LinkSummary(linkPlan?.Shares ?? 0, linkPlan?.Links ?? 0, linkPlan?.Conflicts ?? 0, sharesActive, linksActive, visibility, hostnames)));
    }

    private static async Task<IResult> ItemsAsync(Guid id, AvenvailDbContext db, string? state, string? plan, string? reason, string? kind, int? after, int? limit, CancellationToken ct)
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

    private static async Task ReportAsync(Guid id, HttpContext http, AvenvailDbContext db, CancellationToken ct)
    {
        if (!await db.ImportRuns.AnyAsync(r => r.Id == id, ct))
        {
            await ApiProblems.Write(http, StatusCodes.Status404NotFound, "not_found", "The requested resource does not exist.");
            return;
        }
        http.Response.ContentType = "text/csv; charset=utf-8";
        http.Response.Headers.ContentDisposition = $"attachment; filename=\"import-{id:N}.csv\"";
        await using var writer = new StreamWriter(http.Response.Body, new UTF8Encoding(false));
        await writer.WriteLineAsync("kind,key,name,size,plan,state,reason,error,avenvail_id,share,links,link_conflicts");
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
                    Name(i.Kind), Csv(i.Key), Csv(i.Name), i.Size.ToString(CultureInfo.InvariantCulture), Name(i.Plan), Name(i.State),
                    Csv(i.Reason), Csv(i.Error), i.TargetId?.ToString() ?? "", i.CreatesShare ? "yes" : "no",
                    i.LinkCount.ToString(CultureInfo.InvariantCulture), i.LinkConflicts.ToString(CultureInfo.InvariantCulture)));
            }
            after = page[^1].Sequence;
        }
    }

    private static async Task<(int Shares, int Links)> LinkCountsAsync(AvenvailDbContext db, Guid runId, CancellationToken ct)
    {
        var shares = await db.ImportedRecords.AsNoTracking()
            .CountAsync(r => r.RunId == runId && r.ShareId != null && db.Shares.Any(s => s.Id == r.ShareId && s.RevokedAt == null), ct);
        var links = await db.LegacyLinks.AsNoTracking().CountAsync(l => l.RunId == runId, ct);
        return (shares, links);
    }

    /// <summary>Deletes the legacy links an import created. Files and their shares stay.</summary>
    private static async Task<IResult> RemoveLinksAsync(Guid id, ClaimsPrincipal user, AvenvailDbContext db, LegacyHosts hosts, CancellationToken ct)
    {
        var run = await db.ImportRuns.AsNoTracking().SingleOrDefaultAsync(r => r.Id == id, ct);
        if (run is null)
        {
            return ApiProblems.NotFound();
        }
        if (run.State is ImportRunState.Running or ImportRunState.Scanning)
        {
            return WrongState();
        }
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        var removed = await db.LegacyLinks.Where(l => l.RunId == id).ExecuteDeleteAsync(ct);
        Audit.Add(db, Audit.ActorId(user), "import.remove_links", id, new { removed });
        await db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);
        hosts.Invalidate();
        return Results.NoContent();
    }

    /// <summary>Revokes the shares an import created. The files stay; their legacy links stop working with the shares.</summary>
    private static async Task<IResult> RevokeSharesAsync(Guid id, ClaimsPrincipal user, AvenvailDbContext db, CancellationToken ct)
    {
        var run = await db.ImportRuns.AsNoTracking().SingleOrDefaultAsync(r => r.Id == id, ct);
        if (run is null)
        {
            return ApiProblems.NotFound();
        }
        if (run.State is ImportRunState.Running or ImportRunState.Scanning)
        {
            return WrongState();
        }
        var now = DateTime.UtcNow;
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        var revoked = await db.Shares
            .Where(s => s.RevokedAt == null && db.ImportedRecords.Any(r => r.RunId == id && r.ShareId == s.Id))
            .ExecuteUpdateAsync(s => s.SetProperty(x => x.RevokedAt, now), ct);
        Audit.Add(db, Audit.ActorId(user), "import.revoke_shares", id, new { revoked });
        await db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);
        return Results.NoContent();
    }

    private static async Task<IResult> StartAsync(Guid id, ClaimsPrincipal user, AvenvailDbContext db, JobQueue jobs, CancellationToken ct)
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

    private static async Task<IResult> PauseAsync(Guid id, AvenvailDbContext db, CancellationToken ct)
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

    private static async Task<IResult> ResumeAsync(Guid id, AvenvailDbContext db, JobQueue jobs, CancellationToken ct)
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

    private static async Task<IResult> CancelAsync(Guid id, ClaimsPrincipal user, AvenvailDbContext db, CancellationToken ct)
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
        await ImportEngine.ForgetSecretsAsync(db, run.SourceId, run.Id);
        await tx.CommitAsync(ct);
        return Results.NoContent();
    }

    private static async Task<IResult> RetryFailedAsync(Guid id, AvenvailDbContext db, JobQueue jobs, CancellationToken ct)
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

    private static async Task<List<RunItem>> ItemsForAsync(AvenvailDbContext db, List<ImportRun> runs, CancellationToken ct)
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
        var withLinks = (await db.LegacyLinks.AsNoTracking().Where(l => ids.Contains(l.RunId)).Select(l => l.RunId).Distinct().ToListAsync(ct)).ToHashSet();
        var withShares = (await db.ImportedRecords.AsNoTracking()
            .Where(r => ids.Contains(r.RunId) && r.ShareId != null && db.Shares.Any(s => s.Id == r.ShareId && s.RevokedAt == null))
            .Select(r => r.RunId).Distinct().ToListAsync(ct)).ToHashSet();
        return [.. runs.Select(r =>
        {
            var interrupted = r.State is ImportRunState.Running or ImportRunState.Scanning && !active.Contains(ImportJob.DedupKey(r.Id));
            return new RunItem(
                r.Id, r.SourceId, r.Source.Kind, r.Source.Name, Name(r.State), interrupted,
                r.TargetUserId, users.GetValueOrDefault(r.TargetUserId), r.TargetFolderName,
                r.CreatedAt, r.StartedAt, r.CompletedAt, r.Error, r.BytesDone,
                r.State == ImportRunState.Running && r.CurrentName is not null ? new Progress(r.CurrentName, r.CurrentBytes, r.CurrentSize) : null,
                Actions(r, interrupted, failed.Contains(r.Id), withLinks.Contains(r.Id), withShares.Contains(r.Id)));
        })];
    }

    private static string[] Actions(ImportRun run, bool interrupted, bool hasFailed, bool hasLinks, bool hasShares)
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
        if (run.State is not (ImportRunState.Scanning or ImportRunState.Running))
        {
            if (hasLinks)
            {
                actions.Add("remove_links");
            }
            if (hasShares)
            {
                actions.Add("revoke_shares");
            }
        }
        return [.. actions];
    }

    private static async Task<IResult?> TargetProblemAsync(AvenvailDbContext db, Guid userId, string? folderName, CancellationToken ct)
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

    private static Task<bool> BusyAsync(AvenvailDbContext db, Guid? except, CancellationToken ct) =>
        db.ImportRuns.AnyAsync(r => r.Id != except && (r.State == ImportRunState.Scanning || r.State == ImportRunState.Running), ct);

    private static Task<bool> ActiveJobAsync(AvenvailDbContext db, Guid runId, CancellationToken ct)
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
        new(i.Id, Name(i.Kind), i.Key, i.Name, i.Size, Name(i.Plan), Name(i.State), i.Reason, i.Error, i.TargetId, i.CreatesShare, i.LinkCount, i.LinkConflicts);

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
