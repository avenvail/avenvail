using System.Threading.RateLimiting;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Diagnostics.HealthChecks;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using Microsoft.Extensions.Options;
using Avenvail.Api.Ai;
using Avenvail.Api.ApiDocs;
using Avenvail.Api.Ocr;
using Avenvail.Api.Auth;
using Avenvail.Api.Common;
using Avenvail.Api.Configuration;
using Avenvail.Api.Data;
using Avenvail.Api.FileData;
using Avenvail.Api.Files;
using Avenvail.Api.Instance;
using Avenvail.Api.Imports;
using Avenvail.Api.Jobs;
using Avenvail.Api.Library;
using Avenvail.Api.Live;
using Avenvail.Api.Maintenance;
using Avenvail.Api.Plugins;
using Avenvail.Api.Processing;
using Avenvail.Api.Security;
using Avenvail.Api.Sharing;
using Avenvail.Api.Storage;
using Avenvail.Api.Transcription;
using Avenvail.Api.Updates;
using Avenvail.Api.Watching;
using Avenvail.Api.Workflows;
using Avenvail.Api.Connections;
using Avenvail.Api.Assistant;
using Avenvail.Api.Assistant.OAuth;

if (args is ["healthcheck"])
{
    return await HealthProbe.RunAsync();
}
if (args is ["mcp-tools", var catalogue])
{
    await File.WriteAllTextAsync(catalogue, AssistantCatalogue.Write(Avenvail.Api.Assistant.Tools.CoreAssistantTools.Registry()));
    return 0;
}

var builder = WebApplication.CreateBuilder(args);
builder.Services.AddTrustedHeaderPeerAddress();
if (ApiReference.IsBuildTimeGeneration)
{
    builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?>
    {
        ["Avenvail:BaseUrl"] = "http://localhost",
        ["Avenvail:DataDirectory"] = Path.Combine(Path.GetTempPath(), "avenvail-openapi-" + Guid.NewGuid().ToString("N")),
    });
    builder.Logging.ClearProviders();
}

// Configuration: validated up front; errors name the setting, never its value.
var avenvail = builder.Configuration.GetSection(AvenvailOptions.Section).Get<AvenvailOptions>() ?? new AvenvailOptions();
var configErrors = avenvail.Validate();
if (configErrors.Count > 0)
{
    throw new InvalidOperationException("Invalid Avenvail configuration:" + Environment.NewLine + " - " + string.Join(Environment.NewLine + " - ", configErrors));
}
var dataDir = Path.GetFullPath(Path.Combine(builder.Environment.ContentRootPath, avenvail.DataDirectory));
string Dir(string name) => Directory.CreateDirectory(Path.Combine(dataDir, name)).FullName;
var dbDir = Dir("db");
var keysDir = Dir("keys");
builder.Services.Configure<AvenvailOptions>(builder.Configuration.GetSection(AvenvailOptions.Section));

builder.Services.AddSingleton<TimeZoneResolver>();
builder.Services.AddSingleton<JobSignal>();
builder.Services.AddSingleton<JobSignalInterceptor>();
builder.Services.AddSingleton<PerformanceInterceptor>();
builder.Services.AddLiveUpdates();
builder.Services.AddDbContext<AvenvailDbContext>((sp, o) =>
{
    o.AddInterceptors(sp.GetRequiredService<JobSignalInterceptor>(), sp.GetRequiredService<LiveInterceptor>(), sp.GetRequiredService<PerformanceInterceptor>(), new SqliteBusyTimeout());
    o.UseSqlite($"Data Source={Path.Combine(dbDir, "avenvail.db")}");
    if (builder.Environment.IsEnvironment("Testing"))
    {
        o.ConfigureWarnings(w => w.Throw(CoreEventId.RowLimitingOperationWithoutOrderByWarning, RelationalEventId.MultipleCollectionIncludeWarning));
    }
});

builder.Services.AddSingleton<IStorageProvider>(_ => avenvail.Storage.Provider switch
{
    "s3" => new S3StorageProvider(avenvail.Storage.S3),
    _ => new LocalStorageProvider(Dir("blobs")),
});
builder.Services.AddScoped<UploadService>();
builder.Services.AddScoped<BlobWriter>();
builder.Services.AddSingleton(new WorkingStorage(dataDir));
builder.Services.AddSingleton<IUploadStaging>(_ => new DiskUploadStaging(Path.Combine(Dir("temp"), "uploads")));
builder.Services.AddSingleton<UploadSessionLocks>();
builder.Services.AddScoped<FileLifecycleService>();
builder.Services.AddLibrary();
builder.Services.AddAvenvailMcp();
builder.Services.AddAvenvailOAuth(avenvail);
builder.Services.AddScoped<Attachments>();
builder.Services.AddScoped<StorageReconciler>();
builder.Services.AddSingleton<ShareIssuer>();
builder.Services.AddSingleton<ShareAccess>();
builder.Services.AddSingleton<ArchiveRequests>();
builder.Services.AddSingleton(sp => ActivatorUtilities.CreateInstance<JobRegistry>(sp).Validate());
builder.Services.AddSingleton<JobRunner>();
builder.Services.AddScoped<JobQueue>();
builder.Services.AddHostedService<JobWorker>();
builder.Services.AddJob<StorageCleanupJob>(StorageCleanupJob.Type, maxAttempts: 3, timeout: TimeSpan.FromHours(1));
builder.Services.AddRecurringJob(StorageCleanupJob.Type, avenvail.Cleanup.Interval);
builder.Services.AddJob<PruneJobsJob>(PruneJobsJob.Type, maxAttempts: 3);
builder.Services.AddRecurringJob(PruneJobsJob.Type, TimeSpan.FromHours(6));
builder.Services.AddJob<PruneUploadSessionsJob>(PruneUploadSessionsJob.Type, maxAttempts: 3);
builder.Services.AddRecurringJob(PruneUploadSessionsJob.Type, TimeSpan.FromHours(1));
builder.Services.AddJob<SearchReconcileJob>(SearchReconcileJob.Type, maxAttempts: 3, timeout: TimeSpan.FromHours(1));
builder.Services.AddRecurringJob(SearchReconcileJob.Type, TimeSpan.FromHours(6));
builder.Services.AddJob<AnalyzeDatabaseJob>(AnalyzeDatabaseJob.Type, maxAttempts: 3);
builder.Services.AddRecurringJob(AnalyzeDatabaseJob.Type, TimeSpan.FromHours(6));
builder.Services.AddUpdateCheck(avenvail.Updates);
builder.Services.AddScoped<FileProcessing>();
builder.Services.AddScoped<Avenvail.Api.Transcription.TranscriptStore>();
builder.Services.AddScoped<Avenvail.Api.Transcription.TranscriptionService>();
builder.Services.AddScoped<Avenvail.Api.Transcription.TranscriptionAudio>();
builder.Services.AddScoped<Avenvail.Api.Transcription.TranscriptionProcessing>();
builder.Services.AddScoped<Avenvail.Plugins.Capabilities.IWorkflowTranscription, Avenvail.Api.Transcription.WorkflowTranscription>();
builder.Services.AddScoped<Avenvail.Api.Media.WorkflowMediaEncoding>();
builder.Services.AddScoped<Avenvail.Plugins.Capabilities.IWorkflowMediaEncoding>(sp => sp.GetRequiredService<Avenvail.Api.Media.WorkflowMediaEncoding>());
builder.Services.AddScoped<Avenvail.Api.Media.WorkflowMediaEdits>();
builder.Services.AddScoped<Avenvail.Plugins.Capabilities.IWorkflowMediaEdits>(sp => sp.GetRequiredService<Avenvail.Api.Media.WorkflowMediaEdits>());
builder.Services.AddJob<Avenvail.Api.Media.MediaEncodeReleaseJob>(Avenvail.Api.Media.MediaEncodeReleaseJob.Type, Avenvail.Api.Media.MediaEncodeReleaseJob.MaxAttempts);
builder.Services.AddSingleton<Avenvail.Plugins.IFileProcessor, Avenvail.Api.Transcription.TranscriptionProcessor>();
builder.Services.AddScoped<Avenvail.Api.Transcription.TranscriptionSubmitJob>();
builder.Services.AddSingleton(new JobType(Avenvail.Api.Transcription.TranscriptionService.SubmitJobType, typeof(Avenvail.Api.Transcription.TranscriptionSubmitJob), 5, Avenvail.Api.Transcription.TranscriptionSubmitJob.Timeout, Long: true));
builder.Services.AddJob<Avenvail.Api.Transcription.TranscriptionPollJob>(Avenvail.Api.Transcription.TranscriptionService.PollJobType, maxAttempts: 5, timeout: TimeSpan.FromMinutes(10));
builder.Services.AddJob<Avenvail.Api.Transcription.TranscriptionCleanupJob>(Avenvail.Api.Transcription.TranscriptionService.CleanupJobType, maxAttempts: 3);
builder.Services.AddRecurringJob(Avenvail.Api.Transcription.TranscriptionService.CleanupJobType, TimeSpan.FromMinutes(5));
builder.Services.AddJob<Avenvail.Api.Transcription.TranscriptionRetranscribeJob>(Avenvail.Api.Transcription.TranscriptionRetranscribeJob.Type, maxAttempts: 3, timeout: TimeSpan.FromMinutes(30));
builder.Services.AddSingleton<ProcessorConnections>();
builder.Services.AddSingleton<Avenvail.Plugins.IProcessorConnections>(sp => sp.GetRequiredService<ProcessorConnections>());
builder.Services.AddScoped<FileProcessorJob>();
builder.Services.AddScoped<ImportEngine>();
builder.Services.AddScoped<FolderImportReader>();
builder.Services.AddScoped<IImportReader>(sp => sp.GetRequiredService<FolderImportReader>());
builder.Services.AddScoped<Avenvail.Api.Imports.Zipline.ZiplineImportReader>();
builder.Services.AddScoped<IImportReader>(sp => sp.GetRequiredService<Avenvail.Api.Imports.Zipline.ZiplineImportReader>());
builder.Services.AddSingleton<Avenvail.Api.Imports.Zipline.ZiplineExports>();
builder.Services.AddScoped<Avenvail.Api.Imports.XBackBone.XBackBoneImportReader>();
builder.Services.AddScoped<IImportReader>(sp => sp.GetRequiredService<Avenvail.Api.Imports.XBackBone.XBackBoneImportReader>());
builder.Services.AddScoped<Avenvail.Api.Imports.XBackBone.XBackBoneDatabase>();
builder.Services.AddScoped<SourceStorage>();
builder.Services.AddSingleton<ImportSecrets>();
builder.Services.AddSingleton<LegacyHosts>();
builder.Services.AddSingleton<ReservedPaths>();
builder.Services.AddScoped<LegacyLinkResolver>();
builder.Services.AddJob<ImportJob>(ImportJob.Type, maxAttempts: 5, timeout: TimeSpan.FromHours(2));
builder.Services.AddScoped<WatchedFolders>();
builder.Services.AddSingleton<WatchedFolderObservations>();
builder.Services.AddSingleton<WatchedFolderLocks>();
builder.Services.AddJob<WatchedFolderJob>(WatchedFolderJob.Type, maxAttempts: 3, timeout: TimeSpan.FromMinutes(30));
builder.Services.AddHostedService<WatchedFolderWatcher>();
builder.Services.AddJob<ProcessBacklogJob>(ProcessBacklogJob.Type, maxAttempts: 3, timeout: TimeSpan.FromMinutes(30));
builder.Services.AddJob<ProcessBulkJob>(ProcessBulkJob.Type, maxAttempts: 3, timeout: TimeSpan.FromMinutes(30));
builder.Services.AddJob<RedetectFileTypesJob>(RedetectFileTypesJob.Type, maxAttempts: 3, timeout: TimeSpan.FromHours(1));
builder.Services.AddRecurringJob(ProcessBacklogJob.Type, TimeSpan.FromHours(1));
builder.Services.AddWorkflowLibrary(builder.Services.AddAvenvailPlugins(builder.Configuration));
builder.Services.AddWorkflows();
builder.Services.AddAvenvailConnections();
builder.Services.AddSingleton<Bootstrap>();
builder.Services.AddScoped<UserAccounts>();

builder.Services
    .AddIdentityCore<User>(o =>
    {
        o.Password.RequiredLength = 12;
        o.Password.RequireDigit = false;
        o.Password.RequireLowercase = false;
        o.Password.RequireUppercase = false;
        o.Password.RequireNonAlphanumeric = false;
        o.Password.RequiredUniqueChars = 1;
        o.Lockout.AllowedForNewUsers = true;
        o.Lockout.MaxFailedAccessAttempts = 5;
        o.Lockout.DefaultLockoutTimeSpan = TimeSpan.FromMinutes(5);
        o.SignIn.RequireConfirmedAccount = true;
    })
    .AddEntityFrameworkStores<AvenvailDbContext>()
    .AddUserConfirmation<AccountStatusConfirmation>()
    .AddClaimsPrincipalFactory<SessionClaimsFactory>()
    .AddTokenProvider<AuthenticatorTokenProvider<User>>(TokenOptions.DefaultAuthenticatorProvider)
    .AddSignInManager();
builder.Services.Configure<IdentityPasskeyOptions>(o =>
{
    o.ServerDomain = avenvail.BaseUri.Host;
    o.ResidentKeyRequirement = "required";
    o.ValidateOrigin = ctx => ValueTask.FromResult(!ctx.CrossOrigin && string.Equals(ctx.Origin, avenvail.BaseOrigin, StringComparison.OrdinalIgnoreCase));
});

// Key ring persists in /data/keys so sessions and protected share tokens survive restarts.
builder.Services.AddDataProtection().SetApplicationName("Avenvail").PersistKeysToFileSystem(new DirectoryInfo(keysDir));

// /mcp authenticates only assistant tokens. Elsewhere, bearer requests authenticate only as API tokens, everything else only as browser sessions.
builder.Services
    .AddAuthentication("Avenvail")
    .AddPolicyScheme("Avenvail", "Bearer token or session cookie", o => o.ForwardDefaultSelector = ctx =>
        McpServer.Handles(ctx.Request.Path) ? AssistantTokenAuthenticationHandler.SchemeName
        : ctx.Request.Headers.Authorization.ToString().StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase)
            ? ApiTokenAuthenticationHandler.SchemeName
            : IdentityConstants.ApplicationScheme)
    .AddCookie(IdentityConstants.ApplicationScheme, o =>
    {
        o.Cookie.Name = "avenvail_session";
        o.Cookie.HttpOnly = true;
        o.Cookie.SameSite = SameSiteMode.Lax;
        o.Cookie.SecurePolicy = avenvail.BaseUri.Scheme == "https" ? CookieSecurePolicy.Always : CookieSecurePolicy.SameAsRequest;
        o.ExpireTimeSpan = TimeSpan.FromDays(14);
        o.SlidingExpiration = true;
        o.Events.OnValidatePrincipal = SessionValidation.ValidateAsync;
        o.Events.OnSigningIn = IdentityConfirmation.OnSigningIn;
        // An API never redirects to a login page.
        o.Events.OnRedirectToLogin = ctx => ApiProblems.Write(ctx.HttpContext, StatusCodes.Status401Unauthorized, "unauthorized", "Sign in to continue.");
        o.Events.OnRedirectToAccessDenied = ctx => ApiProblems.Write(ctx.HttpContext, StatusCodes.Status403Forbidden, "forbidden", "You do not have access to this resource.");
    })
    .AddScheme<AuthenticationSchemeOptions, ApiTokenAuthenticationHandler>(ApiTokenAuthenticationHandler.SchemeName, null)
    .AddScheme<AuthenticationSchemeOptions, AssistantTokenAuthenticationHandler>(AssistantTokenAuthenticationHandler.SchemeName, null)
    .AddAvenvailSingleSignOn(avenvail)
    .AddAvenvailTwoFactor(avenvail);
builder.Services.AddAuthorization(o => o.AddAvenvailPolicies());

builder.Services.AddRateLimiter(o =>
{
    o.RejectionStatusCode = StatusCodes.Status429TooManyRequests;
    o.OnRejected = (ctx, _) => new ValueTask(ApiProblems.Write(ctx.HttpContext, StatusCodes.Status429TooManyRequests, "rate_limited",
        "Too many requests. Wait a minute and try again."));
    o.AddPolicy(AuthEndpoints.LoginRateLimit, ctx => RateLimitPartition.GetFixedWindowLimiter(
        ctx.Connection.RemoteIpAddress?.ToString() ?? "unknown",
        _ => new FixedWindowRateLimiterOptions { PermitLimit = avenvail.SignInsPerMinute, Window = TimeSpan.FromMinutes(1) }));
    o.AddLiveRateLimit(avenvail.Live);
    o.AddWebhookRateLimit(avenvail.Workflows);
    o.AddShareUnlockRateLimit();
    o.AddUploadLinkRateLimit();
    o.AddShortLinkRateLimit();
    o.AddMcpRateLimit(avenvail.Assistants);
});

builder.Services.AddProblemDetails();
builder.Services.AddLocalization(o => o.ResourcesPath = "Resources");
builder.Services.AddExceptionHandler<BadRequestExceptionHandler>();
builder.Services.Configure<RouteHandlerOptions>(o => o.ThrowOnBadRequest = true);

// Also applies to MapFallbackToFile.
builder.Services.Configure<StaticFileOptions>(o =>
{
    o.ContentTypeProvider = StaticAssets.ContentTypes;
    o.OnPrepareResponse = StaticAssets.PrepareResponse;
});

builder.Services.AddAvenvailApiReference();
builder.Services.AddHealthChecks().AddCheck<ReadinessCheck>("ready", tags: ["ready"]);

var app = builder.Build();

if (AdminCommands.IsAdminCommand(args))
{
    return await AdminCommands.RunAsync(app.Services, dataDir, args, Console.Out);
}

var dataLock = DataDirectoryLock.Acquire(dataDir, $"Another Avenvail process is using the data directory {dataDir}. Only one server can use it at a time, and a restore must finish first.");
app.Lifetime.ApplicationStopped.Register(dataLock.Dispose);
try
{
    app.Services.GetRequiredService<ConnectionRegistry>().CheckNodes(app.Services.GetRequiredService<NodeRegistry>());
    app.Services.GetRequiredService<WorkflowTemplateRegistry>();
    app.Services.GetRequiredService<Avenvail.Api.Assistant.AssistantToolRegistry>();
    using var scope = app.Services.CreateScope();
    var db = scope.ServiceProvider.GetRequiredService<AvenvailDbContext>();
    DatabaseMigrator.Migrate(db);
    app.Services.GetRequiredService<Bootstrap>().Initialize(db, dataDir);
}
catch
{
    dataLock.Dispose();
    throw;
}

app.UseExceptionHandler();
app.UseMiddleware<SecurityHeaders>();
app.UseStatusCodePages();
app.UseMiddleware<LegacyLinkMiddleware>(false);
app.UseMiddleware<CsrfOriginCheck>();
app.UseDefaultFiles();
app.UseStaticFiles();
app.UseMiddleware<LegacyLinkMiddleware>(true);
app.UseMcpSwitch();
app.UseOAuthRateLimit();
app.UseAuthentication();
app.UseMiddleware<TrustedHeaderSignIn>();
app.UseMiddleware<AccountBinding>();
app.UseAuthorization();
app.UseRateLimiter();
app.UseMcpRevisions();
app.UseWhen(ctx => ctx.Request.Path.StartsWithSegments("/s") || ctx.Request.Path.StartsWithSegments("/d") || ctx.Request.Path.StartsWithSegments("/u"),
    share => share.UseRequestLocalization(SharePageStrings.Options()));

app.MapAvenvailApiReference();
app.MapHealthChecks("/health/live", new HealthCheckOptions { Predicate = _ => false });
app.MapHealthChecks("/health/ready", new HealthCheckOptions { Predicate = c => c.Tags.Contains("ready") });

app.MapAuthEndpoints();
app.MapSingleSignOnEndpoints();
app.MapTrustedHeaderEndpoints();
app.MapTwoFactorEndpoints();
app.MapIdentityConfirmationEndpoints();
app.MapTokenEndpoints();
app.MapUserEndpoints();
app.MapAccountSetupEndpoints();
app.MapUploadEndpoints();
app.MapResumableUploadEndpoints();
app.MapFileEndpoints();
app.MapTrashEndpoints();
app.MapFolderEndpoints();
app.MapTagEndpoints();
app.MapFieldEndpoints();
app.MapAttachmentEndpoints();
app.MapTranscriptEndpoints();
app.MapTranscriptionEndpoints();
app.MapTranscriptionSettingsEndpoints();
app.MapBulkEndpoints();
app.MapArchiveEndpoints();
app.MapShareEndpoints();
app.MapShareEmbedEndpoints();
app.MapUploadLinkEndpoints();
app.MapShortLinkEndpoints();
app.MapShareApiEndpoints();
app.MapInstanceEndpoints();
app.MapUpdateEndpoints();
app.MapProcessingEndpoints();
app.MapJobEndpoints();
app.MapWorkflowEndpoints();
app.MapMailEndpoints();
app.MapWebhookEndpoints();
app.MapWorkflowTemplateEndpoints();
app.MapConnectionEndpoints();
app.MapAiEndpoints();
app.MapOcrEndpoints();
app.MapTranscriptionModelEndpoints();
app.MapHostedEndpoints();
app.MapQuarantineEndpoints();
app.MapImportEndpoints();
app.MapWatchedFolderEndpoints();
app.MapLiveEndpoints();
app.MapAssistantEndpoints();
app.MapAvenvailMcp();
app.MapAvenvailOAuth();

// Shares normally stop at the service worker; this only runs when it isn't installed yet.
app.MapPost("/share-target", () => Results.Redirect("/share-target?error=1")).ExcludeFromDescription();

// The SPA fallback must never shadow API, share, deletion or health routes.
app.MapFallback("/api/{**rest}", ctx => ApiProblems.NotFound().ExecuteAsync(ctx));
app.MapFallback("/s/{**rest}", ctx => ApiProblems.NotFound().ExecuteAsync(ctx));
app.MapFallback("/d/{**rest}", ctx => ApiProblems.NotFound().ExecuteAsync(ctx));
app.MapFallback("/u/{**rest}", ctx => ApiProblems.NotFound().ExecuteAsync(ctx));
app.MapFallback("/health/{**rest}", ctx => ApiProblems.NotFound().ExecuteAsync(ctx));
app.MapFallbackToFile("index.html").WithMetadata(new SpaFallback());

await app.RunAsync();
return 0;

/// <summary>Readiness: database reachable and local storage writable. No remote calls.</summary>
internal sealed class ReadinessCheck(AvenvailDbContext db, IStorageProvider storage) : IHealthCheck
{
    public async Task<HealthCheckResult> CheckHealthAsync(HealthCheckContext context, CancellationToken ct = default)
    {
        if (!await db.Database.CanConnectAsync(ct))
        {
            return HealthCheckResult.Unhealthy("Database unavailable.");
        }
        if (storage is IStorageCapacity capacity && capacity.GetAvailableBytes() is 0)
        {
            return HealthCheckResult.Unhealthy("Storage is full.");
        }
        return HealthCheckResult.Healthy();
    }
}

public partial class Program;
