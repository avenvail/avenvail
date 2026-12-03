using System.Threading.RateLimiting;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Diagnostics.HealthChecks;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using Microsoft.Extensions.Options;
using Tessra.Api.Ai;
using Tessra.Api.Ocr;
using Tessra.Api.Auth;
using Tessra.Api.Common;
using Tessra.Api.Configuration;
using Tessra.Api.Data;
using Tessra.Api.FileData;
using Tessra.Api.Files;
using Tessra.Api.Instance;
using Tessra.Api.Imports;
using Tessra.Api.Jobs;
using Tessra.Api.Maintenance;
using Tessra.Api.Plugins;
using Tessra.Api.Processing;
using Tessra.Api.Security;
using Tessra.Api.Sharing;
using Tessra.Api.Storage;
using Tessra.Api.Workflows;
using Tessra.Api.Connections;

if (args is ["healthcheck"])
{
    return await HealthProbe.RunAsync();
}

var builder = WebApplication.CreateBuilder(args);

// Configuration: validated up front; errors name the setting, never its value.
var tessra = builder.Configuration.GetSection(TessraOptions.Section).Get<TessraOptions>() ?? new TessraOptions();
var configErrors = tessra.Validate();
if (configErrors.Count > 0)
{
    throw new InvalidOperationException("Invalid Tessra configuration:" + Environment.NewLine + " - " + string.Join(Environment.NewLine + " - ", configErrors));
}
var dataDir = Path.GetFullPath(Path.Combine(builder.Environment.ContentRootPath, tessra.DataDirectory));
string Dir(string name) => Directory.CreateDirectory(Path.Combine(dataDir, name)).FullName;
var dbDir = Dir("db");
var keysDir = Dir("keys");
builder.Services.Configure<TessraOptions>(builder.Configuration.GetSection(TessraOptions.Section));

builder.Services.AddSingleton<JobSignal>();
builder.Services.AddSingleton<JobSignalInterceptor>();
builder.Services.AddDbContext<TessraDbContext>((sp, o) =>
{
    o.AddInterceptors(sp.GetRequiredService<JobSignalInterceptor>());
    o.UseSqlite($"Data Source={Path.Combine(dbDir, "tessra.db")}");
    if (builder.Environment.IsEnvironment("Testing"))
    {
        o.ConfigureWarnings(w => w.Throw(CoreEventId.RowLimitingOperationWithoutOrderByWarning, RelationalEventId.MultipleCollectionIncludeWarning));
    }
});

builder.Services.AddSingleton<IStorageProvider>(_ => tessra.Storage.Provider switch
{
    "s3" => new S3StorageProvider(tessra.Storage.S3),
    _ => new LocalStorageProvider(Dir("blobs")),
});
builder.Services.AddScoped<UploadService>();
builder.Services.AddScoped<BlobWriter>();
builder.Services.AddSingleton(new WorkingStorage(dataDir));
builder.Services.AddSingleton<IUploadStaging>(_ => new DiskUploadStaging(Path.Combine(Dir("temp"), "uploads")));
builder.Services.AddSingleton<UploadSessionLocks>();
builder.Services.AddScoped<FileLifecycleService>();
builder.Services.AddScoped<Attachments>();
builder.Services.AddScoped<StorageReconciler>();
builder.Services.AddSingleton<ShareIssuer>();
builder.Services.AddSingleton(sp => ActivatorUtilities.CreateInstance<JobRegistry>(sp).Validate());
builder.Services.AddSingleton<JobRunner>();
builder.Services.AddScoped<JobQueue>();
builder.Services.AddHostedService<JobWorker>();
builder.Services.AddJob<StorageCleanupJob>(StorageCleanupJob.Type, maxAttempts: 3, timeout: TimeSpan.FromHours(1));
builder.Services.AddRecurringJob(StorageCleanupJob.Type, tessra.Cleanup.Interval);
builder.Services.AddJob<PruneJobsJob>(PruneJobsJob.Type, maxAttempts: 3);
builder.Services.AddRecurringJob(PruneJobsJob.Type, TimeSpan.FromHours(6));
builder.Services.AddJob<PruneUploadSessionsJob>(PruneUploadSessionsJob.Type, maxAttempts: 3);
builder.Services.AddRecurringJob(PruneUploadSessionsJob.Type, TimeSpan.FromHours(1));
builder.Services.AddJob<SearchReconcileJob>(SearchReconcileJob.Type, maxAttempts: 3, timeout: TimeSpan.FromHours(1));
builder.Services.AddRecurringJob(SearchReconcileJob.Type, TimeSpan.FromHours(6));
builder.Services.AddScoped<FileProcessing>();
builder.Services.AddScoped<FileProcessorJob>();
builder.Services.AddScoped<ImportEngine>();
builder.Services.AddScoped<FolderImportReader>();
builder.Services.AddScoped<IImportReader>(sp => sp.GetRequiredService<FolderImportReader>());
builder.Services.AddScoped<Tessra.Api.Imports.Zipline.ZiplineImportReader>();
builder.Services.AddScoped<IImportReader>(sp => sp.GetRequiredService<Tessra.Api.Imports.Zipline.ZiplineImportReader>());
builder.Services.AddSingleton<Tessra.Api.Imports.Zipline.ZiplineExports>();
builder.Services.AddSingleton<LegacyHosts>();
builder.Services.AddSingleton<ReservedPaths>();
builder.Services.AddScoped<LegacyLinkResolver>();
builder.Services.AddJob<ImportJob>(ImportJob.Type, maxAttempts: 5, timeout: TimeSpan.FromHours(2));
builder.Services.AddJob<ProcessBacklogJob>(ProcessBacklogJob.Type, maxAttempts: 3, timeout: TimeSpan.FromMinutes(30));
builder.Services.AddRecurringJob(ProcessBacklogJob.Type, TimeSpan.FromHours(1));
builder.Services.AddTessraPlugins(builder.Configuration);
builder.Services.AddWorkflows();
builder.Services.AddTessraConnections();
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
    .AddEntityFrameworkStores<TessraDbContext>()
    .AddUserConfirmation<AccountStatusConfirmation>()
    .AddClaimsPrincipalFactory<SessionClaimsFactory>()
    .AddTokenProvider<AuthenticatorTokenProvider<User>>(TokenOptions.DefaultAuthenticatorProvider)
    .AddSignInManager();
builder.Services.Configure<IdentityPasskeyOptions>(o =>
{
    o.ServerDomain = tessra.BaseUri.Host;
    o.ResidentKeyRequirement = "required";
    o.ValidateOrigin = ctx => ValueTask.FromResult(!ctx.CrossOrigin && string.Equals(ctx.Origin, tessra.BaseOrigin, StringComparison.OrdinalIgnoreCase));
});

// Key ring persists in /data/keys so sessions and protected share tokens survive restarts.
builder.Services.AddDataProtection().SetApplicationName("Tessra").PersistKeysToFileSystem(new DirectoryInfo(keysDir));

// Bearer requests authenticate only as API tokens, everything else only as browser sessions.
builder.Services
    .AddAuthentication("Tessra")
    .AddPolicyScheme("Tessra", "Bearer token or session cookie", o => o.ForwardDefaultSelector = ctx =>
        ctx.Request.Headers.Authorization.ToString().StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase)
            ? ApiTokenAuthenticationHandler.SchemeName
            : IdentityConstants.ApplicationScheme)
    .AddCookie(IdentityConstants.ApplicationScheme, o =>
    {
        o.Cookie.Name = "tessra_session";
        o.Cookie.HttpOnly = true;
        o.Cookie.SameSite = SameSiteMode.Lax;
        o.Cookie.SecurePolicy = tessra.BaseUri.Scheme == "https" ? CookieSecurePolicy.Always : CookieSecurePolicy.SameAsRequest;
        o.ExpireTimeSpan = TimeSpan.FromDays(14);
        o.SlidingExpiration = true;
        o.Events.OnValidatePrincipal = SessionValidation.ValidateAsync;
        // An API never redirects to a login page.
        o.Events.OnRedirectToLogin = ctx => ApiProblems.Write(ctx.HttpContext, StatusCodes.Status401Unauthorized, "unauthorized", "Sign in to continue.");
        o.Events.OnRedirectToAccessDenied = ctx => ApiProblems.Write(ctx.HttpContext, StatusCodes.Status403Forbidden, "forbidden", "You do not have access to this resource.");
    })
    .AddScheme<AuthenticationSchemeOptions, ApiTokenAuthenticationHandler>(ApiTokenAuthenticationHandler.SchemeName, null)
    .AddTessraSingleSignOn(tessra)
    .AddTessraTwoFactor(tessra);
builder.Services.AddAuthorization(o => o.AddTessraPolicies());

builder.Services.AddRateLimiter(o =>
{
    o.RejectionStatusCode = StatusCodes.Status429TooManyRequests;
    o.OnRejected = (ctx, _) => new ValueTask(ApiProblems.Write(ctx.HttpContext, StatusCodes.Status429TooManyRequests, "rate_limited",
        "Too many requests. Wait a minute and try again."));
    o.AddPolicy(AuthEndpoints.LoginRateLimit, ctx => RateLimitPartition.GetFixedWindowLimiter(
        ctx.Connection.RemoteIpAddress?.ToString() ?? "unknown",
        _ => new FixedWindowRateLimiterOptions { PermitLimit = 10, Window = TimeSpan.FromMinutes(1) }));
});

builder.Services.AddProblemDetails();
builder.Services.AddLocalization(o => o.ResourcesPath = "Resources");
builder.Services.AddExceptionHandler<BadRequestExceptionHandler>();
builder.Services.Configure<RouteHandlerOptions>(o => o.ThrowOnBadRequest = true);

// Also applies to MapFallbackToFile.
builder.Services.Configure<StaticFileOptions>(o => o.OnPrepareResponse = ctx =>
{
    var headers = ctx.Context.Response.Headers;
    if (ctx.Context.Request.Path.StartsWithSegments("/_nuxt"))
    {
        // Nuxt emits content-hashed assets under /_nuxt/.
        headers.CacheControl = "public, max-age=31536000, immutable";
    }
    else if (ctx.File.Name.EndsWith(".html", StringComparison.OrdinalIgnoreCase))
    {
        headers.CacheControl = "no-cache";
    }
});
builder.Services.AddHealthChecks().AddCheck<ReadinessCheck>("ready", tags: ["ready"]);

var app = builder.Build();

if (AdminCommands.IsAdminCommand(args))
{
    return await AdminCommands.RunAsync(app.Services, dataDir, args, Console.Out);
}

var dataLock = DataDirectoryLock.Acquire(dataDir, $"Another Tessra process is using the data directory {dataDir}. Only one server can use it at a time, and a restore must finish first.");
app.Lifetime.ApplicationStopped.Register(dataLock.Dispose);
try
{
    app.Services.GetRequiredService<ConnectionRegistry>().CheckNodes(app.Services.GetRequiredService<NodeRegistry>());
    app.Services.GetRequiredService<WorkflowTemplateRegistry>();
    using var scope = app.Services.CreateScope();
    var db = scope.ServiceProvider.GetRequiredService<TessraDbContext>();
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
app.UseAuthentication();
app.UseAuthorization();
app.UseRateLimiter();
app.UseWhen(ctx => ctx.Request.Path.StartsWithSegments("/s") || ctx.Request.Path.StartsWithSegments("/d"),
    share => share.UseRequestLocalization(SharePageStrings.Options()));

app.MapHealthChecks("/health/live", new HealthCheckOptions { Predicate = _ => false });
app.MapHealthChecks("/health/ready", new HealthCheckOptions { Predicate = c => c.Tags.Contains("ready") });

app.MapAuthEndpoints();
app.MapSingleSignOnEndpoints();
app.MapTwoFactorEndpoints();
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
app.MapBulkEndpoints();
app.MapShareEndpoints();
app.MapShareApiEndpoints();
app.MapInstanceEndpoints();
app.MapJobEndpoints();
app.MapWorkflowEndpoints();
app.MapWorkflowTemplateEndpoints();
app.MapConnectionEndpoints();
app.MapAiEndpoints();
app.MapOcrEndpoints();
app.MapQuarantineEndpoints();
app.MapImportEndpoints();

// The SPA fallback must never shadow API, share, deletion or health routes.
app.MapFallback("/api/{**rest}", () => ApiProblems.NotFound());
app.MapFallback("/s/{**rest}", () => ApiProblems.NotFound());
app.MapFallback("/d/{**rest}", () => ApiProblems.NotFound());
app.MapFallback("/health/{**rest}", () => ApiProblems.NotFound());
app.MapFallbackToFile("index.html").WithMetadata(new SpaFallback());

await app.RunAsync();
return 0;

/// <summary>Readiness: database reachable and local storage writable. No remote calls.</summary>
internal sealed class ReadinessCheck(TessraDbContext db, IStorageProvider storage) : IHealthCheck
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
