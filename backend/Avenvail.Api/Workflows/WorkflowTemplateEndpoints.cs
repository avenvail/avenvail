using System.Security.Claims;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.EntityFrameworkCore;
using Avenvail.Api.ApiDocs;
using Avenvail.Api.Common;
using Avenvail.Api.Configuration;
using Avenvail.Api.Data;
using Avenvail.Api.FileData;
using Avenvail.Api.Files;
using Avenvail.Api.Security;
using Avenvail.Plugins.Workflows;

namespace Avenvail.Api.Workflows;

public static class WorkflowTemplateEndpoints
{
    /// <param name="LimitsTrigger">
    /// The trigger uses it, such as the folder it watches. A required one can't be left out when the template is
    /// added, because the workflow would then start on every file.
    /// </param>
    public sealed record ResourceItem(
        string Key, [property: ApiValues("connection", "folder", "tag", "field")] string Type, string Name, string? Description, bool Required,
        string? FieldKey, string? FieldType, IReadOnlyList<string>? FieldOptions,
        string? Capability, int? CapabilityVersion, IReadOnlyList<string>? Features, bool LimitsTrigger);

    public sealed record InputOptionItem(string Value, string Label);

    /// <param name="Resource">The key of the connection resource that offers the values.</param>
    /// <param name="List">The list to ask the chosen connection for.</param>
    /// <param name="Filter">What narrows the list, if anything.</param>
    /// <param name="IgnoreCase">Whether a typed value matches a listed one ignoring case.</param>
    public sealed record InputSuggestionsItem(string Resource, string List, string? Filter, bool IgnoreCase);

    /// <param name="Suggestions">Where to list values from once a connection is chosen. Any other text is still accepted.</param>
    public sealed record InputItem(
        string Key, [property: ApiValues("text", "number", "boolean", "choice")] string Type, string Name, string? Description, bool Required,
        JsonNode? Default, IReadOnlyList<InputOptionItem>? Options, double? Min, double? Max, bool Integer, int? MaxLength,
        InputSuggestionsItem? Suggestions);

    /// <summary>
    /// A template as the gallery shows it. <c>Unavailable</c> says why it can't be added: <c>plugin-off</c> when the plugin it
    /// belongs to is turned off or not installed, <c>steps-missing</c> when it needs steps no plugin provides. The definition
    /// and layout are only in a single template's response.
    /// </summary>
    public sealed record TemplateItem(
        string? Id, string? Slug, string? PluginId, string Name, string? Description, string? Icon,
        [property: ApiValues("file-organization", "document-processing", "image-processing", "video-and-audio", "notifications", "search", "maintenance")] string? Category,
        IReadOnlyList<string> Keywords, IReadOnlyList<string> Capabilities, IReadOnlyList<string> Overview,
        string Kind, string? TriggerType, IReadOnlyList<string> StepTypes,
        bool Available, [property: ApiValues("plugin-off", "steps-missing")] string? Unavailable, IReadOnlyList<string> Missing,
        IReadOnlyList<ResourceItem> Resources, IReadOnlyList<InputItem> Inputs, JsonObject? Definition, JsonObject? Layout);

    public sealed record InspectRequest(JsonNode? Template);

    public sealed record ImportRequest(string? Name, string? TemplateId, JsonNode? Template, Dictionary<string, JsonNode?>? Resources, Dictionary<string, JsonNode?>? Inputs);

    public static void MapWorkflowTemplateEndpoints(this IEndpointRouteBuilder app)
    {
        var templates = app.MapGroup("/api/v1/workflow-templates").RequireAuthorization(AuthPolicies.Session);
        templates.MapGet("/", List).WithName("ListWorkflowTemplates").WithSummary("List workflow templates").Produces<ItemList<TemplateItem>>();
        templates.MapGet("/{slug}", Get).WithName("GetWorkflowTemplate").WithSummary("Get a workflow template").Produces<TemplateItem>();
        templates.MapPost("/inspect", Inspect).DisableAntiforgery().WithName("InspectWorkflowTemplate").WithSummary("Inspect a workflow template").Produces<TemplateItem>();

        var workflows = app.MapGroup("/api/v1/workflows").RequireAuthorization(AuthPolicies.Session);
        workflows.MapPost("/import", ImportAsync).DisableAntiforgery().WithName("ImportWorkflow").WithSummary("Create a workflow from a template").Produces<WorkflowEndpoints.WorkflowItem>(StatusCodes.Status201Created);
        workflows.MapGet("/{id:guid}/template", ExportAsync).WithName("ExportWorkflow").WithSummary("Export a workflow as a template").Produces<JsonObject>();
    }

    private static IResult List(WorkflowTemplateRegistry registry, NodeRegistry nodes, string? locale = null) =>
        Results.Ok(new { items = registry.All.Select(t => Item(t.Registration, t.Missing, nodes, locale, detail: false)).ToList() });

    private static IResult Get(string slug, WorkflowTemplateRegistry registry, NodeRegistry nodes, string? locale = null) =>
        registry.FindAddress(slug) is { } found
            ? Results.Ok(Item(found.Registration, found.Missing, nodes, locale, detail: true))
            : ApiProblems.Result(StatusCodes.Status404NotFound, "template_not_found", "That template isn't installed.");

    private static IResult Inspect(InspectRequest body, NodeRegistry nodes, string? locale = null)
    {
        var issues = new List<ValidationIssue>();
        var missing = new List<string>();
        if (Parse(body.Template, nodes, issues, missing) is not { } template)
        {
            return Invalid(issues);
        }
        return Results.Ok(Item(template, null, null, true, missing, nodes, locale, detail: true));
    }

    /// <summary>
    /// Creates an unpublished workflow from a template. Each resource is an existing one (<c>{"id": …}</c>), one to
    /// create or reuse by name (<c>{"create": true}</c>; not connections), or left out, which leaves its settings empty.
    /// </summary>
    private static async Task<IResult> ImportAsync(ImportRequest body, ClaimsPrincipal user, AvenvailDbContext db, WorkflowTemplateRegistry registry, NodeRegistry nodes, TimeZoneResolver zones, CancellationToken ct, string? locale = null)
    {
        var issues = new List<ValidationIssue>();
        var missing = new List<string>();
        WorkflowTemplate? template;
        if (body.TemplateId is { } templateId)
        {
            if (registry.FindEntry(templateId) is not { } entry)
            {
                return ApiProblems.Result(StatusCodes.Status404NotFound, "template_not_found", "That template isn't installed.");
            }
            if (WorkflowTemplateRegistry.Unavailable(entry.Registration.PluginEnabled, entry.Missing) == "plugin-off")
            {
                return ApiProblems.Result(StatusCodes.Status409Conflict, "template_unavailable", $"This template needs the plugin {entry.Registration.PluginId}, which is turned off or not installed.", new { plugin = entry.Registration.PluginId });
            }
            template = entry.Registration.Template.Localized(locale);
            template.Check(nodes, issues, missing);
        }
        else
        {
            template = Parse(body.Template, nodes, issues, missing)?.Localized(locale);
            if (template is null)
            {
                return Invalid(issues);
            }
        }
        if (missing.Count > 0)
        {
            return ApiProblems.Result(StatusCodes.Status409Conflict, "template_unavailable", $"This template needs steps that aren't installed: {string.Join(", ", missing)}.", new { missing });
        }
        var name = (body.Name ?? template.Name).Trim();
        if (name.Length is 0 or > 100)
        {
            return ApiProblems.Result(StatusCodes.Status400BadRequest, "workflow_name_invalid", "Workflow names are 1 to 100 characters.");
        }

        var problems = new List<string>();
        var inputs = template.InputValues(body.Inputs, problems);
        if (problems.Count > 0)
        {
            return ApiProblems.Result(StatusCodes.Status400BadRequest, "template_input_invalid", problems[0], new { problems });
        }

        var ownerId = FileEndpoints.OwnerId(user);
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        var chosen = new Dictionary<string, Guid>();
        foreach (var (key, value) in body.Resources ?? [])
        {
            if (template.Resources.FirstOrDefault(r => r.Key == key) is not { } resource)
            {
                return ApiProblems.Result(StatusCodes.Status400BadRequest, "template_resource_unknown", $"'{key}' isn't one of the template's resources.", new { key });
            }
            if (value is null)
            {
                continue;
            }
            var id = value is JsonObject { Count: 1 } o && o["create"] is JsonValue c && c.TryGetValue<bool>(out var create) && create
                ? await CreateAsync(db, ownerId, resource, ct)
                : await ExistingAsync(db, ownerId, resource, JsonIds.Read(value["id"]), ct);
            if (id is null)
            {
                return ApiProblems.Result(StatusCodes.Status400BadRequest, "template_resource_invalid", $"Choose an existing {resource.Type} for “{resource.Name}”{(resource.Type == TemplateResourceTypes.Connection ? "" : ", or create one")}.", new { key });
            }
            chosen[key] = id.Value;
        }
        var limits = template.TriggerResources(nodes);
        if (template.Resources.FirstOrDefault(r => r.Required && limits.Contains(r.Key) && !chosen.ContainsKey(r.Key)) is { } needed)
        {
            return ApiProblems.Result(StatusCodes.Status400BadRequest, "template_resource_required",
                $"Choose {(needed.Type == TemplateResourceTypes.Connection ? "" : "or create ")}a {needed.Type} for “{needed.Name}”. The workflow's trigger needs it, so it can't be left empty.", new { key = needed.Key });
        }

        var definition = WorkflowEndpoints.Canonical(template.Instantiate(nodes, chosen, inputs));
        if (definition is null)
        {
            return ApiProblems.Result(StatusCodes.Status400BadRequest, "definition_invalid", $"The definition must be a JSON object of at most {WorkflowDefinition.MaxBytes / 1024} KiB.");
        }
        var layout = template.Layout?.ToJsonString();
        var workflow = new Workflow { OwnerId = ownerId, Kind = template.Kind, Name = name };
        db.Workflows.Add(workflow);
        db.WorkflowDrafts.Add(new WorkflowDraft { WorkflowId = workflow.Id, Definition = definition, Layout = layout?.Length > WorkflowEndpoints.MaxLayoutLength ? null : layout });
        await db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);
        return Results.Created($"/api/v1/workflows/{workflow.Id}", await WorkflowEndpoints.ItemAsync(db, workflow, zones, ct));
    }

    /// <summary>The workflow's draft as a template: ids become resources named after what they point to, and chosen files are left out.</summary>
    private static async Task<IResult> ExportAsync(Guid id, ClaimsPrincipal user, AvenvailDbContext db, NodeRegistry nodes, CancellationToken ct)
    {
        if (await WorkflowEndpoints.FindAsync(db, id, user, ct) is not { } workflow)
        {
            return ApiProblems.Result(StatusCodes.Status404NotFound, "workflow_not_found", "That workflow no longer exists.");
        }
        var draft = await db.WorkflowDrafts.SingleAsync(d => d.WorkflowId == id, ct);
        if (JsonNode.Parse(draft.Definition) is not JsonObject definition)
        {
            return ApiProblems.Result(StatusCodes.Status409Conflict, "definition_invalid", "The draft can't be read.");
        }

        var used = new List<(WorkflowType Type, Guid Id)>();
        WorkflowTemplate.Rewrite(nodes, (JsonObject)definition.DeepClone(), [], (type, value, _, _) =>
        {
            if (type != WorkflowType.File && JsonIds.Read(value["id"]) is { } resourceId)
            {
                used.Add((type, resourceId));
            }
            return value;
        });
        var ownerId = workflow.OwnerId;
        var ids = used.Select(u => u.Id).Distinct().ToList();
        var connections = await db.Set<Connections.Connection>().Where(c => ids.Contains(c.Id) && c.OwnerId == ownerId).ToDictionaryAsync(c => c.Id, c => c.Name, ct);
        var folders = await db.Folders.Where(f => ids.Contains(f.Id) && f.OwnerId == ownerId && f.State == FolderState.Active).ToDictionaryAsync(f => f.Id, f => f.Name, ct);
        var tags = await db.Tags.Where(t => ids.Contains(t.Id) && t.OwnerId == ownerId).ToDictionaryAsync(t => t.Id, t => t.Name, ct);
        var fields = await db.Set<FieldDefinition>().Where(f => ids.Contains(f.Id) && f.OwnerId == ownerId).ToDictionaryAsync(f => f.Id, ct);

        var resources = new List<TemplateResource>();
        var keys = new Dictionary<(WorkflowType, Guid), string>();
        foreach (var (type, resourceId) in used)
        {
            if (keys.ContainsKey((type, resourceId)))
            {
                continue;
            }
            TemplateResource? resource = type switch
            {
                WorkflowType.Connection when connections.TryGetValue(resourceId, out var n) => new("", TemplateResourceTypes.Connection, n),
                WorkflowType.Folder when folders.TryGetValue(resourceId, out var n) => new("", TemplateResourceTypes.Folder, n),
                WorkflowType.Tag when tags.TryGetValue(resourceId, out var n) => new("", TemplateResourceTypes.Tag, n),
                WorkflowType.Field when fields.TryGetValue(resourceId, out var f) => new("", TemplateResourceTypes.Field, f.Label, f.Key, f.Type,
                    f.Options is null ? null : JsonSerializer.Deserialize<List<string>>(f.Options)),
                _ => null,
            };
            if (resource is null)
            {
                continue;
            }
            var key = WorkflowTemplate.KeyFrom(resource.Name, resource.Type);
            for (var n = 2; resources.Any(r => r.Key == key); n++)
            {
                key = $"{WorkflowTemplate.KeyFrom(resource.Name, resource.Type)}-{n}";
            }
            keys[(type, resourceId)] = key;
            resources.Add(resource with { Key = key });
        }
        WorkflowTemplate.Rewrite(nodes, definition, [], (type, value, _, _) =>
            JsonIds.Read(value["id"]) is { } resourceId && keys.TryGetValue((type, resourceId), out var key) ? WorkflowTemplate.PlaceholderFor(key) : null);

        var template = new WorkflowTemplate
        {
            Name = workflow.Name,
            Kind = workflow.Kind,
            Definition = definition,
            Layout = draft.Layout is null ? null : JsonNode.Parse(draft.Layout) as JsonObject,
            Resources = resources,
        };
        return Results.Ok(template.ToJson());
    }

    private static WorkflowTemplate? Parse(JsonNode? json, NodeRegistry nodes, List<ValidationIssue> issues, List<string> missing)
    {
        var template = WorkflowTemplate.Parse(json, issues);
        template?.Check(nodes, issues, missing);
        return issues.Count > 0 ? null : template;
    }

    private static TemplateItem Item(WorkflowTemplateRegistration registration, IReadOnlyList<string> missing, NodeRegistry nodes, string? locale, bool detail) =>
        Item(registration.Template, registration.Address, registration.PluginId, registration.PluginEnabled, missing, nodes, locale, detail);

    private static TemplateItem Item(WorkflowTemplate source, string? slug, string? pluginId, bool pluginEnabled, IReadOnlyList<string> missing, NodeRegistry nodes, string? locale, bool detail)
    {
        var template = source.Localized(locale);
        var needs = template.ConnectionNeeds(nodes);
        var limits = template.TriggerResources(nodes);
        var suggestions = template.InputSuggestions(nodes);
        var steps = template.Definition["steps"] as JsonArray ?? [];
        var unavailable = WorkflowTemplateRegistry.Unavailable(pluginEnabled, missing);
        return new TemplateItem(
            template.Id, slug, pluginId, template.Name, template.Description, template.Icon, template.Category,
            template.Keywords, template.CapabilitiesFor(needs), template.Overview,
            template.Kind,
            template.Definition["trigger"]?["type"]?.GetValue<string>(),
            [.. steps.Select(s => s?["type"]?.GetValue<string>()).OfType<string>()],
            unavailable is null, unavailable, missing,
            [.. template.Resources.Select(r =>
            {
                var need = needs.GetValueOrDefault(r.Key);
                return new ResourceItem(r.Key, r.Type, r.Name, r.Description, r.Required, r.FieldKey, r.FieldType, r.FieldOptions, need?.Capability, need?.Version, need?.Features, limits.Contains(r.Key));
            })],
            [.. template.Inputs.Select(i => new InputItem(i.Key, i.Type, i.Name, i.Description, i.Required, i.Default?.DeepClone(),
                i.Options?.Select(o => new InputOptionItem(o.Value, o.Label)).ToList(), i.Min, i.Max, i.Integer, i.MaxLength,
                suggestions.GetValueOrDefault(i.Key) is { } s ? new InputSuggestionsItem(s.Resource, s.List, s.Filter, s.IgnoreCase) : null))],
            detail ? (JsonObject)template.Definition.DeepClone() : null,
            detail ? (JsonObject?)template.Layout?.DeepClone() : null);
    }

    private static IResult Invalid(List<ValidationIssue> issues) =>
        ApiProblems.Result(StatusCodes.Status422UnprocessableEntity, "template_invalid", issues.FirstOrDefault()?.Message ?? "That template can't be read.", new { issues });

    private static async Task<Guid?> ExistingAsync(AvenvailDbContext db, Guid ownerId, TemplateResource resource, Guid? id, CancellationToken ct)
    {
        if (id is not { } value)
        {
            return null;
        }
        var exists = resource.Type switch
        {
            TemplateResourceTypes.Connection => await db.Set<Connections.Connection>().AnyAsync(c => c.Id == value && c.OwnerId == ownerId, ct),
            TemplateResourceTypes.Folder => await db.Folders.AnyAsync(f => f.Id == value && f.OwnerId == ownerId && f.State == FolderState.Active, ct),
            TemplateResourceTypes.Tag => await db.Tags.AnyAsync(t => t.Id == value && t.OwnerId == ownerId, ct),
            _ => await db.Set<FieldDefinition>().Where(f => f.Id == value && f.OwnerId == ownerId).Select(f => new { f.Type, f.Options }).FirstOrDefaultAsync(ct) is { } field
                && resource.Fits(field.Type, Options(field.Options)),
        };
        return exists ? value : null;
    }

    private static List<string>? Options(string? json) => json is null ? null : JsonSerializer.Deserialize<List<string>>(json);

    /// <summary>
    /// The folder at the top level, tag, or field (by key) with the resource's name, created when there's none. A field
    /// whose key is taken by one that can't hold its values is created under the key with a number added.
    /// </summary>
    private static async Task<Guid?> CreateAsync(AvenvailDbContext db, Guid ownerId, TemplateResource resource, CancellationToken ct)
    {
        switch (resource.Type)
        {
            case TemplateResourceTypes.Folder:
                if (FolderNames.Clean(resource.Name) is not { } folderName)
                {
                    return null;
                }
                var normalizedFolder = FolderNames.Normalize(folderName);
                if (await db.Folders.FirstOrDefaultAsync(f => f.OwnerId == ownerId && f.ParentId == null && f.State == FolderState.Active && f.NormalizedName == normalizedFolder, ct) is { } existingFolder)
                {
                    return existingFolder.Id;
                }
                var folder = new Folder { OwnerId = ownerId, Name = folderName, NormalizedName = normalizedFolder };
                db.Folders.Add(folder);
                FolderEndpoints.Event(db, folder, "folder.created");
                await db.SaveChangesAsync(ct);
                return folder.Id;
            case TemplateResourceTypes.Tag:
                if (TagNames.Clean(resource.Name) is not { } tagName)
                {
                    return null;
                }
                var normalizedTag = TagNames.Normalize(tagName);
                if (await db.Tags.FirstOrDefaultAsync(t => t.OwnerId == ownerId && t.NormalizedName == normalizedTag, ct) is { } existingTag)
                {
                    return existingTag.Id;
                }
                var tag = new Tag { OwnerId = ownerId, Name = tagName, NormalizedName = normalizedTag };
                db.Tags.Add(tag);
                await db.SaveChangesAsync(ct);
                return tag.Id;
            case TemplateResourceTypes.Field:
                var wantedKey = resource.FieldKey ?? FieldTypes.KeyFrom(resource.Name);
                var key = wantedKey;
                for (var n = 2; await db.Set<FieldDefinition>().FirstOrDefaultAsync(f => f.OwnerId == ownerId && f.Key == key, ct) is { } existingField; n++)
                {
                    if (resource.Fits(existingField.Type, Options(existingField.Options)))
                    {
                        return existingField.Id;
                    }
                    var suffix = $"-{n}";
                    key = wantedKey[..Math.Min(wantedKey.Length, FieldTypes.MaxKeyLength - suffix.Length)] + suffix;
                }
                if (!FieldTypes.KeyPattern().IsMatch(key) || FieldTypes.IsReserved(key) || (resource.FieldType == FieldTypes.Choice && resource.FieldOptions is not { Count: > 0 }) || await db.Set<FieldDefinition>().CountAsync(f => f.OwnerId == ownerId, ct) >= FieldEndpoints.MaxFieldsPerUser)
                {
                    return null;
                }
                var field = new FieldDefinition
                {
                    OwnerId = ownerId,
                    Key = key,
                    Label = resource.Name,
                    Type = resource.FieldType ?? FieldTypes.Text,
                    Options = resource.FieldOptions is { Count: > 0 } options ? JsonSerializer.Serialize(options) : null,
                    Searchable = FieldTypes.SearchableByDefault(resource.FieldType ?? FieldTypes.Text),
                };
                db.Add(field);
                await db.SaveChangesAsync(ct);
                return field.Id;
            default:
                return null;
        }
    }
}
