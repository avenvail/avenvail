using System.ComponentModel.DataAnnotations;
using System.Security.Claims;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading.RateLimiting;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Avenvail.Api.ApiDocs;
using Avenvail.Api.Common;
using Avenvail.Api.Configuration;
using Avenvail.Api.Data;
using Avenvail.Api.Jobs;
using Avenvail.Api.Security;
using Avenvail.Plugins.Workflows;

namespace Avenvail.Api.Workflows;

public enum WebhookFiles
{
    None,
    Request,
    Search,
}

public sealed class WebhookTrigger : PayloadTrigger<WebhookTrigger.Settings>
{
    public const string TypeId = "avenvail.core.webhook";

    public sealed record Settings(
        [property: Setting("Run on"), Choice(WebhookFiles.None, "Nothing", Help = "One run per request, without a file."),
            Choice(WebhookFiles.Request, "The file the request names", Help = "The request sends a file id as fileId, in the query or a JSON body."),
            Choice(WebhookFiles.Search, "Each file a search finds", Help = "One run per matching file, each with that file.")] WebhookFiles Files = WebhookFiles.None,
        [property: Setting("Search", Placeholder = "Every file", Help = "The same syntax as the Files search, such as tag:inbox type:image."), VisibleWhen("files", WebhookFiles.Search), MaxLength(500)] string? Search = null,
        [property: Setting("Uploaded more than", Placeholder = "Any time", Help = "Only files uploaded at least this long ago.", Span = SettingSpan.Half), VisibleWhen("files", WebhookFiles.Search)] TimeSpan? OlderThan = null,
        [property: Setting("At most", Help = "Files per request, up to 500. The oldest go first.", Span = SettingSpan.Half), VisibleWhen("files", WebhookFiles.Search), Range(1, TriggerFiles.MaxFiles)] int Limit = 100);

    public override string Id => TypeId;

    public override string Name => "Webhook";

    public override string Description => "Runs when another app calls the workflow's secret URL.";

    public override string Icon => "i-lucide-webhook";

    public override IReadOnlyList<string> Keywords => ["http", "url", "request", "incoming", "api", "callback"];

    public override IReadOnlyList<NodeOutput> Outputs =>
    [
        new("body", WorkflowType.Any, Sensitive: true, Description: "The request body: parsed JSON, form fields, or text.", MayBeEmpty: true),
        new("query", WorkflowType.Object, Description: "The URL's query parameters."),
        new("headers", WorkflowType.Object, Description: "The request headers, names in lower case. Credentials and cookies are left out."),
        new("method", WorkflowType.String, Example: "POST"),
        new("receivedAt", WorkflowType.DateTime),
    ];

    protected override FileSearch? SearchFor(Settings settings) =>
        settings.Files == WebhookFiles.Search ? new FileSearch(settings.Search, settings.OlderThan, settings.Limit) : null;

    protected override bool UsesFile(Settings settings) => settings.Files != WebhookFiles.None;

    public static bool NamesFile(JsonObject settings) => TriggerSettings.Read<Settings>(settings).Files == WebhookFiles.Request;

    protected override JsonObject TestPayload(Guid ownerId, Guid? fileId, JsonNode? sample, Settings settings, DateTime now) => new()
    {
        ["ownerId"] = ownerId,
        ["fileId"] = fileId,
        ["body"] = sample?.DeepClone(),
        ["query"] = new JsonObject(),
        ["headers"] = new JsonObject(),
        ["method"] = "POST",
        ["receivedAt"] = now,
    };

    protected override JsonObject Data(JsonObject payload) => new()
    {
        ["body"] = payload["body"]?.DeepClone(),
        ["query"] = payload["query"]?.DeepClone() ?? new JsonObject(),
        ["headers"] = payload["headers"]?.DeepClone() ?? new JsonObject(),
        ["method"] = payload["method"]?.DeepClone(),
        ["receivedAt"] = payload["receivedAt"]?.DeepClone(),
    };
}

/// <summary>A workflow's webhook. The secret is in the URL and stored only as a hash.</summary>
public sealed class WorkflowHook
{
    public Guid WorkflowId { get; init; }
    public required byte[] TokenHash { get; set; }
    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;
    public DateTime? LastUsedAt { get; set; }
}

public static class WebhookEndpoints
{
    public const string RateLimit = "webhook";
    public const string Path = "/api/v1/hooks";
    public const int MaxHeaders = 50;
    public const int MaxHeaderLength = 1000;

    private static readonly HashSet<string> HiddenHeaders = new(StringComparer.OrdinalIgnoreCase)
    {
        "Authorization", "Proxy-Authorization", "Cookie", "Set-Cookie", "X-Api-Key", "Connection", "Keep-Alive", "Transfer-Encoding", "Upgrade",
        "Te", "Trailer", "Content-Length", "Host",
    };

    public sealed record HookStatus(bool Exists, DateTime? CreatedAt, DateTime? LastUsedAt);

    public sealed record CreatedHook(string Url, DateTime CreatedAt);

    public sealed record HookAccepted(
        [property: ApiValues("started", "held", "queued", "duplicate", "skipped")] string Status, Guid EventId, Guid? RunId);

    public static void AddWebhookRateLimit(this RateLimiterOptions o, WorkflowEngineOptions workflows) =>
        o.AddPolicy(RateLimit, ctx => RateLimitPartition.GetFixedWindowLimiter(
            ctx.Request.RouteValues["token"] is string token ? Convert.ToHexString(SecretTokens.Hash(token)) : ctx.Connection.RemoteIpAddress?.ToString() ?? "unknown",
            _ => new FixedWindowRateLimiterOptions { PermitLimit = workflows.WebhookRequestsPerMinute, Window = TimeSpan.FromMinutes(1) }));

    public static void MapWebhookEndpoints(this IEndpointRouteBuilder app)
    {
        app.MapPost($"{Path}/{{token}}", ReceiveAsync)
            .AllowAnonymous()
            .DisableAntiforgery()
            .RequireRateLimiting(RateLimit)
            .WithName("CallWorkflowWebhook").WithSummary("Call a workflow's webhook")
            .WithDescription("Starts the workflow whose webhook URL this is. The secret in the URL is the only credential. Send an Idempotency-Key header to make a repeated request start nothing.")
            .Produces<HookAccepted>(StatusCodes.Status202Accepted)
            .Produces<HookAccepted>(StatusCodes.Status200OK)
            .ProducesProblem(StatusCodes.Status404NotFound)
            .ProducesProblem(StatusCodes.Status409Conflict)
            .ProducesProblem(StatusCodes.Status413PayloadTooLarge)
            .ProducesProblem(StatusCodes.Status429TooManyRequests);

        var hooks = app.MapGroup("/api/v1/workflows/{id:guid}/webhook").RequireAuthorization(AuthPolicies.Session);
        hooks.MapGet("", GetAsync).WithName("GetWorkflowWebhook").WithSummary("Get a workflow's webhook").Produces<HookStatus>();
        hooks.MapPost("", CreateAsync).DisableAntiforgery().WithName("CreateWorkflowWebhook").WithSummary("Create or replace a workflow's webhook URL").Produces<CreatedHook>();
        hooks.MapDelete("", DeleteAsync).DisableAntiforgery().WithName("DeleteWorkflowWebhook").WithSummary("Delete a workflow's webhook URL").Produces(StatusCodes.Status204NoContent);
    }

    private static async Task<IResult> GetAsync(Guid id, ClaimsPrincipal user, AvenvailDbContext db, CancellationToken ct)
    {
        if (await WorkflowEndpoints.FindAsync(db, id, user, ct) is null)
        {
            return WorkflowNotFound();
        }
        var hook = await db.Set<WorkflowHook>().AsNoTracking().SingleOrDefaultAsync(h => h.WorkflowId == id, ct);
        return Results.Ok(new HookStatus(hook is not null, hook?.CreatedAt, hook?.LastUsedAt));
    }

    private static async Task<IResult> CreateAsync(Guid id, ClaimsPrincipal user, AvenvailDbContext db, IOptions<AvenvailOptions> options, CancellationToken ct)
    {
        if (await WorkflowEndpoints.FindAsync(db, id, user, ct) is not { } workflow)
        {
            return WorkflowNotFound();
        }
        if (workflow.Kind != WorkflowKinds.Library)
        {
            return ApiProblems.Result(StatusCodes.Status409Conflict, "webhook_not_supported", "Only library workflows have webhooks.");
        }
        var token = SecretTokens.Generate();
        var hook = await db.Set<WorkflowHook>().SingleOrDefaultAsync(h => h.WorkflowId == id, ct);
        if (hook is null)
        {
            hook = new WorkflowHook { WorkflowId = id, TokenHash = SecretTokens.Hash(token) };
            db.Add(hook);
        }
        else
        {
            hook.TokenHash = SecretTokens.Hash(token);
            hook.CreatedAt = DateTime.UtcNow;
            hook.LastUsedAt = null;
        }
        await db.SaveChangesAsync(ct);
        return Results.Ok(new CreatedHook(options.Value.Url($"{Path}/{token}"), hook.CreatedAt));
    }

    private static async Task<IResult> DeleteAsync(Guid id, ClaimsPrincipal user, AvenvailDbContext db, CancellationToken ct)
    {
        if (await WorkflowEndpoints.FindAsync(db, id, user, ct) is null)
        {
            return WorkflowNotFound();
        }
        await db.Set<WorkflowHook>().Where(h => h.WorkflowId == id).ExecuteDeleteAsync(ct);
        return Results.NoContent();
    }

    private static async Task<IResult> ReceiveAsync(
        string token, HttpRequest request, AvenvailDbContext db, NodeRegistry registry, WorkflowStarter starter, JobQueue queue,
        IOptions<AvenvailOptions> options, CancellationToken ct)
    {
        var hash = SecretTokens.Hash(token);
        var hook = await db.Set<WorkflowHook>().SingleOrDefaultAsync(h => h.TokenHash == hash, ct);
        var workflow = hook is null ? null : await db.Workflows.AsNoTracking().SingleOrDefaultAsync(w => w.Id == hook.WorkflowId && w.DeletedAt == null, ct);
        if (hook is null || workflow is null)
        {
            return ApiProblems.Result(StatusCodes.Status404NotFound, "webhook_not_found", "No workflow has this webhook URL.");
        }
        var revision = workflow.Enabled && workflow.PublishedRevisionId is { } revisionId ? await WorkflowEngine.LoadRevisionAsync(db, revisionId, ct) : null;
        if (revision is null || registry.Find(revision.Definition.Trigger.Type)?.Descriptor is not WebhookTrigger trigger ||
            !await db.Users.AnyAsync(u => u.Id == workflow.OwnerId && u.DisabledAt == null && u.DeletedAt == null, ct))
        {
            return ApiProblems.Result(StatusCodes.Status409Conflict, "workflow_unavailable", "The workflow is turned off, unpublished, or no longer starts from a webhook.");
        }

        var limit = options.Value.Workflows.WebhookMaxBodyBytes;
        var read = await ReadBodyAsync(request, limit, ct);
        if (read.TooLarge)
        {
            return ApiProblems.Result(StatusCodes.Status413PayloadTooLarge, "webhook_body_too_large", $"Send at most {limit / 1024} KB.", new { maxBytes = limit });
        }
        if (read.Invalid)
        {
            return ApiProblems.Result(StatusCodes.Status400BadRequest, "webhook_body_invalid", "The body says it's JSON but doesn't parse.");
        }
        var query = new JsonObject();
        foreach (var (key, value) in request.Query)
        {
            query[key] = value.Count == 1 ? value[0] : new JsonArray([.. value.Select(v => (JsonNode?)v)]);
        }
        var headers = new JsonObject();
        foreach (var (key, value) in request.Headers.Where(h => !HiddenHeaders.Contains(h.Key)).Take(MaxHeaders))
        {
            var text = value.ToString();
            headers[key.ToLowerInvariant()] = text.Length > MaxHeaderLength ? text[..MaxHeaderLength] : text;
        }
        var now = DateTime.UtcNow;
        var payload = new JsonObject
        {
            ["ownerId"] = workflow.OwnerId,
            ["body"] = read.Body,
            ["query"] = query,
            ["headers"] = headers,
            ["method"] = request.Method,
            ["receivedAt"] = now,
        };
        var settings = revision.Definition.Trigger.Settings;
        if (WebhookTrigger.NamesFile(settings))
        {
            var named = JsonIds.Read(query["fileId"]) ?? (read.Body is JsonObject body ? JsonIds.Read(body["fileId"]) : null);
            if (named is not { } fileId)
            {
                return ApiProblems.Result(StatusCodes.Status400BadRequest, "webhook_file_required", "Name a file with fileId, in the query or a JSON body.");
            }
            payload["fileId"] = fileId;
        }
        var idempotencyKey = request.Headers["Idempotency-Key"].ToString();
        var eventId = idempotencyKey.Length is > 0 and <= 200 ? TriggerFiles.EventId(workflow.Id, $"hook:{idempotencyKey}") : Guid.CreateVersion7();

        hook.LastUsedAt = now;
        await db.SaveChangesAsync(ct);

        if (trigger.SearchFor(settings) is not null)
        {
            var dedup = $"wf-trigger:{eventId}";
            if (await db.Jobs.AnyAsync(j => j.DedupKey == dedup, ct))
            {
                return Results.Accepted(value: new HookAccepted("duplicate", eventId, null));
            }
            await queue.EnqueueAsync(WorkflowTriggerJob.Type, TriggerFiles.JobPayload(workflow.Id, eventId, payload), dedupKey: dedup, ct: ct);
            return Results.Accepted(value: new HookAccepted("queued", eventId, null));
        }
        var started = await starter.StartAsync(workflow, payload, eventId, 0, [], ct);
        return started.Outcome switch
        {
            StartOutcome.Started => Results.Accepted(value: new HookAccepted("started", eventId, started.RunId)),
            StartOutcome.Held => Results.Accepted(value: new HookAccepted("held", eventId, started.RunId)),
            StartOutcome.Duplicate => Results.Accepted(value: new HookAccepted("duplicate", eventId, null)),
            StartOutcome.OwnFile => Results.Ok(new HookAccepted("skipped", eventId, null)),
            StartOutcome.LimitReached => ApiProblems.Result(StatusCodes.Status429TooManyRequests, "workflow_run_limit", "Too many runs are unfinished. Try again when some have finished."),
            _ => ApiProblems.Result(StatusCodes.Status404NotFound, "webhook_file_not_found", "The file the request names isn't in the library."),
        };
    }

    private sealed record BodyRead(JsonNode? Body, bool TooLarge, bool Invalid);

    private static async Task<BodyRead> ReadBodyAsync(HttpRequest request, int limit, CancellationToken ct)
    {
        if (request.ContentLength > limit)
        {
            return new BodyRead(null, true, false);
        }
        using var buffer = new MemoryStream();
        var chunk = new byte[8192];
        int n;
        while ((n = await request.Body.ReadAsync(chunk, ct)) > 0)
        {
            if (buffer.Length + n > limit)
            {
                return new BodyRead(null, true, false);
            }
            buffer.Write(chunk, 0, n);
        }
        if (buffer.Length == 0)
        {
            return new BodyRead(null, false, false);
        }
        var bytes = buffer.ToArray();
        var type = request.ContentType ?? "";
        if (type.Contains("json", StringComparison.OrdinalIgnoreCase))
        {
            try
            {
                return new BodyRead(JsonNode.Parse(bytes), false, false);
            }
            catch (JsonException)
            {
                return new BodyRead(null, false, true);
            }
        }
        var text = Encoding.UTF8.GetString(bytes);
        if (type.StartsWith("application/x-www-form-urlencoded", StringComparison.OrdinalIgnoreCase))
        {
            var form = new JsonObject();
            foreach (var (key, value) in Microsoft.AspNetCore.WebUtilities.QueryHelpers.ParseQuery(text))
            {
                form[key] = value.Count == 1 ? value[0] : new JsonArray([.. value.Select(v => (JsonNode?)v)]);
            }
            return new BodyRead(form, false, false);
        }
        return new BodyRead(JsonValue.Create(text), false, false);
    }

    private static IResult WorkflowNotFound() => ApiProblems.Result(StatusCodes.Status404NotFound, "workflow_not_found", "That workflow no longer exists.");
}
