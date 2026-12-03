using System.Security.Claims;
using System.Text.Json.Nodes;
using Microsoft.EntityFrameworkCore;
using Avenvail.Api.Common;
using Avenvail.Api.Connections;
using Avenvail.Api.Data;
using Avenvail.Api.Files;
using Avenvail.Api.Security;
using Avenvail.Api.Workflows;
using Avenvail.Plugins.Capabilities;
using Avenvail.Plugins.Workflows;

namespace Avenvail.Api.Ai;

public static class AiEndpoints
{
    public const int MaxModelLength = 200;

    public sealed record FeaturesRequest(string? Model, Dictionary<string, bool?>? Features);

    public sealed record CheckRequest(string? Model);

    public sealed record CheckResponse(IReadOnlyList<AiCheckItem> Checks, AiCatalogItem Catalog);

    public sealed record InheritingItem(Guid WorkflowId, string Name, bool Published, IReadOnlyList<string> Steps);

    public static void MapAiEndpoints(this IEndpointRouteBuilder app)
    {
        var models = app.MapGroup("/api/v1/connections/{id:guid}").RequireAuthorization(AuthPolicies.Session);
        models.MapGet("/models", GetAsync).WithName("ListConnectionModels").WithSummary("List a connection's models").Produces<AiCatalogItem>();
        models.MapPost("/models/refresh", RefreshAsync).DisableAntiforgery().WithName("RefreshConnectionModels").WithSummary("Refresh a connection's models").Produces<AiCatalogItem>();
        models.MapPut("/models/features", SetFeaturesAsync).DisableAntiforgery().WithName("SetModelFeatures").WithSummary("Set a model's features").Produces<AiCatalogItem>();
        models.MapPost("/models/check", CheckAsync).DisableAntiforgery().WithName("CheckModelFeatures").WithSummary("Check a model's features").Produces<CheckResponse>();
        models.MapGet("/inheriting", InheritingAsync).WithName("ListInheritingWorkflows").WithSummary("List workflows using the default model").Produces<ItemList<InheritingItem>>();
        app.MapPost("/api/v1/connections/draft/models", DraftModelsAsync).RequireAuthorization(AuthPolicies.Session).DisableAntiforgery().WithName("ListDraftConnectionModels").WithSummary("List models for an unsaved connection").Produces<AiCatalogItem>();
    }

    /// <summary>Lists the models of settings that aren't saved, so a model can be picked before saving. Stores nothing.</summary>
    private static async Task<IResult> DraftModelsAsync(ConnectionEndpoints.DraftRequest body, ClaimsPrincipal user, ConnectionService connections, AiCatalogService catalog, CancellationToken ct)
    {
        var draft = await ConnectionEndpoints.DraftAsync(body, user, connections, ct);
        if (draft.Problem is { } problem)
        {
            return problem;
        }
        return AiCatalogService.IsAi(draft.Connection!.Type)
            ? Results.Json(await catalog.PreviewAsync(draft.Connection, ct), WorkflowJson.Options)
            : ApiProblems.Result(StatusCodes.Status400BadRequest, "connection_not_ai", "This connection doesn't provide AI models.");
    }

    private static async Task<IResult> GetAsync(Guid id, ClaimsPrincipal user, ConnectionService connections, AiCatalogService catalog, CancellationToken ct) =>
        await ResolveAsync(id, user, connections, ct) is { } c
            ? c.Problem ?? Results.Json(await catalog.ItemAsync(c.Connection!, ct), WorkflowJson.Options)
            : NotFound();

    private static async Task<IResult> RefreshAsync(Guid id, ClaimsPrincipal user, ConnectionService connections, AiCatalogService catalog, CancellationToken ct)
    {
        if (await ResolveAsync(id, user, connections, ct) is not { } c)
        {
            return NotFound();
        }
        if (c.Problem is { } problem)
        {
            return problem;
        }
        await catalog.RefreshAsync(c.Connection!, ct);
        return Results.Json(await catalog.ItemAsync(c.Connection!, ct), WorkflowJson.Options);
    }

    private static async Task<IResult> SetFeaturesAsync(Guid id, FeaturesRequest body, ClaimsPrincipal user, ConnectionService connections, AiCatalogService catalog, CancellationToken ct)
    {
        if (await ResolveAsync(id, user, connections, ct) is not { } c)
        {
            return NotFound();
        }
        if (c.Problem is { } problem)
        {
            return problem;
        }
        if (CheckModel(body.Model) is { } modelProblem)
        {
            return modelProblem;
        }
        if (body.Features is null || body.Features.Keys.Any(f => !AiChat.ModelFeatures.Contains(f)))
        {
            return ApiProblems.Result(StatusCodes.Status400BadRequest, "ai_feature_unknown", $"Features are {string.Join(", ", AiChat.ModelFeatures)}.");
        }
        await catalog.SetFeaturesAsync(id, body.Model!.Trim(), body.Features, ct);
        return Results.Json(await catalog.ItemAsync(c.Connection!, ct), WorkflowJson.Options);
    }

    private static async Task<IResult> CheckAsync(Guid id, CheckRequest body, ClaimsPrincipal user, AvenvailDbContext db, ConnectionService connections, AiCatalogService catalog, CancellationToken ct)
    {
        if (await ResolveAsync(id, user, connections, ct) is not { } c)
        {
            return NotFound();
        }
        if (c.Problem is { } problem)
        {
            return problem;
        }
        if (CheckModel(body.Model) is { } modelProblem)
        {
            return modelProblem;
        }
        var checks = await catalog.CheckAsync(c.Connection!, body.Model!.Trim(), ct);
        return Results.Json(new CheckResponse(checks, await catalog.ItemAsync(c.Connection!, ct)), WorkflowJson.Options);
    }

    /// <summary>Workflows whose steps use the connection's default model of one kind: language (<c>ai.chat</c>), decision (<c>ai.decide</c>) or extraction (<c>ai.extract</c>).</summary>
    private static async Task<IResult> InheritingAsync(Guid id, string? capability, ClaimsPrincipal user, AvenvailDbContext db, NodeRegistry nodes, CancellationToken ct)
    {
        var key = capability switch
        {
            AiDecide.CapabilityId => AiDecide.CapabilityKey,
            AiExtract.CapabilityId => AiExtract.CapabilityKey,
            _ => AiChat.CapabilityKey,
        };
        var ownerId = FileEndpoints.OwnerId(user);
        if (!await db.Set<Connection>().AnyAsync(c => c.Id == id && c.OwnerId == ownerId, ct))
        {
            return NotFound();
        }
        var workflows = await db.Workflows.AsNoTracking().Where(w => w.OwnerId == ownerId && w.DeletedAt == null).ToListAsync(ct);
        var ids = workflows.Select(w => w.Id).ToList();
        var drafts = await db.WorkflowDrafts.AsNoTracking().Where(d => ids.Contains(d.WorkflowId)).ToDictionaryAsync(d => d.WorkflowId, d => d.Definition, ct);
        var revisionIds = workflows.Where(w => w.PublishedRevisionId is not null).Select(w => w.PublishedRevisionId!.Value).ToList();
        var published = await db.WorkflowRevisions.AsNoTracking().Where(r => revisionIds.Contains(r.Id)).ToDictionaryAsync(r => r.WorkflowId, r => r.Definition, ct);
        var items = new List<InheritingItem>();
        foreach (var workflow in workflows.OrderBy(w => w.Name, StringComparer.OrdinalIgnoreCase))
        {
            var live = published.TryGetValue(workflow.Id, out var p) ? Inheriting(p, id, key, nodes) : [];
            var draft = drafts.TryGetValue(workflow.Id, out var d) ? Inheriting(d, id, key, nodes) : [];
            if (live.Count > 0 || draft.Count > 0)
            {
                items.Add(new InheritingItem(workflow.Id, workflow.Name, live.Count > 0, [.. live.Union(draft)]));
            }
        }
        return Results.Json(new { items }, WorkflowJson.Options);
    }

    private static List<string> Inheriting(string json, Guid connectionId, string capabilityKey, NodeRegistry nodes)
    {
        var definition = WorkflowDefinition.Parse(json, []);
        var steps = new List<string>();
        foreach (var step in definition?.Steps ?? [])
        {
            if (step.ParsedType is not { } type || nodes.Find(type.Id, type.Version) is not { } node)
            {
                continue;
            }
            var specs = nodes.Settings(node);
            var usesConnection = specs.Any(s => s.Connection is not null && s.ConnectionFor(specs, step.Settings).Key == capabilityKey
                && step.Settings[s.Name] is JsonObject r && r["id"] is JsonValue v && v.TryGetValue<Guid>(out var ref_) && ref_ == connectionId);
            var inherits = specs.Any(s => s.Presentation?.Editor == EditorAttribute.AiModel
                && (step.Settings[s.Name] is null || (step.Settings[s.Name] is JsonValue m && m.TryGetValue<string>(out var model) && string.IsNullOrWhiteSpace(model))));
            if (usesConnection && inherits)
            {
                steps.Add(step.Name ?? node.Descriptor.Name);
            }
        }
        return steps;
    }

    private sealed record Resolved(ResolvedConnection? Connection, IResult? Problem);

    private static async Task<Resolved?> ResolveAsync(Guid id, ClaimsPrincipal user, ConnectionService connections, CancellationToken ct)
    {
        var ownerId = FileEndpoints.OwnerId(user);
        var entity = await connections.EntityAsync(ownerId, id, ct);
        if (entity is null)
        {
            return null;
        }
        if (await connections.ResolveAsync(entity, ct) is not { } resolved)
        {
            return new Resolved(null, ApiProblems.Result(StatusCodes.Status409Conflict, "connection_needs_setup", "This connection's settings can't be used any more. Enter them again."));
        }
        return AiCatalogService.IsAi(resolved.Type)
            ? new Resolved(resolved, null)
            : new Resolved(null, ApiProblems.Result(StatusCodes.Status400BadRequest, "connection_not_ai", "This connection doesn't provide AI models."));
    }

    private static IResult? CheckModel(string? model) =>
        string.IsNullOrWhiteSpace(model) || model.Trim().Length > MaxModelLength
            ? ApiProblems.Result(StatusCodes.Status400BadRequest, "ai_model_invalid", $"Name a model of at most {MaxModelLength} characters.")
            : null;

    private static IResult NotFound() => ApiProblems.Result(StatusCodes.Status404NotFound, "connection_not_found", "That connection no longer exists.");
}
