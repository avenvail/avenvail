using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Avenvail.Api.FileData;
using Avenvail.Plugins.Workflows;

namespace Avenvail.Api.Workflows;

public static class TemplateResourceTypes
{
    public const string Connection = "connection";
    public const string Folder = "folder";
    public const string Tag = "tag";
    public const string Field = "field";

    public static readonly string[] All = [Connection, Folder, Tag, Field];

    public static string? Of(WorkflowType type) => type switch
    {
        WorkflowType.Connection => Connection,
        WorkflowType.Folder => Folder,
        WorkflowType.Tag => Tag,
        WorkflowType.Field => Field,
        _ => null,
    };
}

/// <summary>Something a template needs from the instance it's added to, chosen or created when it's added.</summary>
public sealed record TemplateResource(string Key, string Type, string Name, string? FieldKey = null, string? FieldType = null, IReadOnlyList<string>? FieldOptions = null);

/// <summary>What a connection resource has to offer, from the steps that use it.</summary>
public sealed record TemplateConnectionNeed(string Capability, int Version, IReadOnlyList<string> Features);

/// <summary>
/// A portable workflow: a definition whose connections, folders, tags and fields are named by
/// <c>{"resource": "key"}</c> placeholders instead of ids, so it can be added to any instance.
/// </summary>
public sealed partial class WorkflowTemplate
{
    public const string Format = "avenvail.workflow-template";
    public const int FormatVersion = 1;
    public const int MaxBytes = WorkflowDefinition.MaxBytes + (128 * 1024);
    public const int MaxResources = 50;
    public const int MaxLayoutBytes = 64 * 1024;

    public string? Id { get; init; }

    public required string Name { get; init; }

    public string? Description { get; init; }

    public required string Kind { get; init; }

    public required JsonObject Definition { get; init; }

    public JsonObject? Layout { get; init; }

    public required IReadOnlyList<TemplateResource> Resources { get; init; }

    public static WorkflowTemplate? Parse(string json, List<ValidationIssue> issues)
    {
        if (System.Text.Encoding.UTF8.GetByteCount(json) > MaxBytes)
        {
            issues.Add(ValidationIssue.Error("template_too_large", $"A template can be at most {MaxBytes / 1024} KiB."));
            return null;
        }
        try
        {
            return Parse(JsonNode.Parse(json), issues);
        }
        catch (System.Text.Json.JsonException)
        {
            issues.Add(ValidationIssue.Error("template_invalid_json", "The template isn't valid JSON."));
            return null;
        }
    }

    public static WorkflowTemplate? Parse(JsonNode? root, List<ValidationIssue> issues)
    {
        if (root is not JsonObject o || Str(o["format"]) != Format)
        {
            issues.Add(ValidationIssue.Error("template_format_invalid", "That isn't an Avenvail workflow template.", path: "/format"));
            return null;
        }
        if (System.Text.Encoding.UTF8.GetByteCount(o.ToJsonString()) > MaxBytes)
        {
            issues.Add(ValidationIssue.Error("template_too_large", $"A template can be at most {MaxBytes / 1024} KiB."));
            return null;
        }
        foreach (var (key, _) in o)
        {
            if (key is not ("format" or "version" or "id" or "name" or "description" or "resources" or "definition" or "layout"))
            {
                issues.Add(ValidationIssue.Error("unknown_field", $"Unknown field '{key}'.", path: "/" + key));
            }
        }
        if (o["version"] is not JsonValue v || !v.TryGetValue<int>(out var version) || version < 1)
        {
            issues.Add(ValidationIssue.Error("template_version_invalid", "version must be a whole number.", path: "/version"));
        }
        else if (version > FormatVersion)
        {
            issues.Add(ValidationIssue.Error("template_version_unsupported", "This template was made by a newer version of Avenvail. Update Avenvail to add it.", path: "/version"));
        }
        var id = Str(o["id"]);
        if (o["id"] is not null && (id is null || id.Length > 90 || !IdPattern().IsMatch(id)))
        {
            issues.Add(ValidationIssue.Error("template_id_invalid", "id must be lowercase words separated by dots, such as avenvail.ai.receipts.", path: "/id"));
        }
        var name = Str(o["name"])?.Trim();
        if (string.IsNullOrEmpty(name) || name.Length > 100)
        {
            issues.Add(ValidationIssue.Error("template_name_invalid", "name must be 1 to 100 characters.", path: "/name"));
        }
        var description = Str(o["description"])?.Trim();
        if ((o["description"] is not null && description is null) || description?.Length > 500)
        {
            issues.Add(ValidationIssue.Error("template_description_invalid", "description must be text of at most 500 characters.", path: "/description"));
        }
        var layout = o["layout"] as JsonObject;
        if ((o["layout"] is not null && layout is null) || (layout is not null && System.Text.Encoding.UTF8.GetByteCount(layout.ToJsonString()) > MaxLayoutBytes))
        {
            issues.Add(ValidationIssue.Error("template_layout_invalid", $"layout must be an object of at most {MaxLayoutBytes / 1024} KiB.", path: "/layout"));
        }
        var resources = ParseResources(o["resources"], issues);
        if (o["definition"] is not JsonObject definition)
        {
            issues.Add(ValidationIssue.Error("template_definition_missing", "A template needs a workflow definition.", path: "/definition"));
            return null;
        }
        var definitionIssues = new List<ValidationIssue>();
        var parsed = WorkflowDefinition.Parse(definition, definitionIssues);
        issues.AddRange(definitionIssues.Select(i => i with { Path = "/definition" + i.Path }));
        if (issues.Any(i => i.Severity == "error") || parsed is null)
        {
            return null;
        }
        return new WorkflowTemplate
        {
            Id = id,
            Name = name!,
            Description = string.IsNullOrEmpty(description) ? null : description,
            Kind = parsed.Kind,
            Definition = (JsonObject)definition.DeepClone(),
            Layout = (JsonObject?)layout?.DeepClone(),
            Resources = resources,
        };
    }

    private static List<TemplateResource> ParseResources(JsonNode? node, List<ValidationIssue> issues)
    {
        var resources = new List<TemplateResource>();
        if (node is null)
        {
            return resources;
        }
        if (node is not JsonArray array || array.Count > MaxResources)
        {
            issues.Add(ValidationIssue.Error("template_resources_invalid", $"resources must be a list of at most {MaxResources}.", path: "/resources"));
            return resources;
        }
        for (var i = 0; i < array.Count; i++)
        {
            var path = $"/resources/{i}";
            if (array[i] is not JsonObject r)
            {
                issues.Add(ValidationIssue.Error("template_resource_invalid", "Each resource must be an object.", path: path));
                continue;
            }
            foreach (var (key, _) in r)
            {
                if (key is not ("key" or "type" or "name" or "fieldKey" or "fieldType" or "fieldOptions"))
                {
                    issues.Add(ValidationIssue.Error("unknown_field", $"Unknown field '{key}'.", path: $"{path}/{key}"));
                }
            }
            var resourceKey = Str(r["key"]);
            if (resourceKey is null || !KeyPattern().IsMatch(resourceKey))
            {
                issues.Add(ValidationIssue.Error("template_resource_key_invalid", "key must start with a lowercase letter and use lowercase letters, digits and dashes, up to 40.", path: $"{path}/key"));
                continue;
            }
            if (resources.Any(x => x.Key == resourceKey))
            {
                issues.Add(ValidationIssue.Error("template_resource_key_duplicate", $"Two resources use the key '{resourceKey}'.", path: $"{path}/key"));
                continue;
            }
            var type = Str(r["type"]);
            if (type is null || !TemplateResourceTypes.All.Contains(type))
            {
                issues.Add(ValidationIssue.Error("template_resource_type_invalid", "type must be connection, folder, tag or field.", path: $"{path}/type"));
                continue;
            }
            var name = Str(r["name"])?.Trim();
            if (string.IsNullOrEmpty(name) || name.Length > 100)
            {
                issues.Add(ValidationIssue.Error("template_resource_name_invalid", "name must be 1 to 100 characters.", path: $"{path}/name"));
                continue;
            }
            string? fieldKey = null, fieldType = null;
            List<string>? options = null;
            if (type == TemplateResourceTypes.Field)
            {
                fieldKey = Str(r["fieldKey"]);
                if (r["fieldKey"] is not null && (fieldKey is null || !FieldTypes.KeyPattern().IsMatch(fieldKey)))
                {
                    issues.Add(ValidationIssue.Error("template_field_key_invalid", "fieldKey isn't a valid field key.", path: $"{path}/fieldKey"));
                }
                fieldType = Str(r["fieldType"]);
                if (r["fieldType"] is not null && (fieldType is null || !FieldTypes.All.Contains(fieldType)))
                {
                    issues.Add(ValidationIssue.Error("template_field_type_invalid", $"fieldType must be one of {string.Join(", ", FieldTypes.All)}.", path: $"{path}/fieldType"));
                }
                if (r["fieldOptions"] is JsonArray choices && choices.All(c => Str(c) is { Length: > 0 and <= 100 }) && choices.Count <= 100)
                {
                    options = [.. choices.Select(c => Str(c)!)];
                }
                else if (r["fieldOptions"] is not null)
                {
                    issues.Add(ValidationIssue.Error("template_field_options_invalid", "fieldOptions must be a list of names.", path: $"{path}/fieldOptions"));
                }
            }
            else if (r["fieldKey"] is not null || r["fieldType"] is not null || r["fieldOptions"] is not null)
            {
                issues.Add(ValidationIssue.Error("template_resource_invalid", "Only field resources take fieldKey, fieldType and fieldOptions.", path: path));
            }
            resources.Add(new TemplateResource(resourceKey, type, name, fieldKey, fieldType, options));
        }
        return resources;
    }

    /// <summary>
    /// Checks the placeholders against the installed steps: each names a declared resource of the setting's type,
    /// and no setting holds an id from another instance. Steps that aren't installed are listed in <paramref name="missing"/>.
    /// </summary>
    public void Check(NodeRegistry registry, List<ValidationIssue> issues, List<string> missing)
    {
        var declared = Resources.ToDictionary(r => r.Key);
        Rewrite(registry, (JsonObject)Definition.DeepClone(), missing, (type, value, stepId, path) =>
        {
            if (Placeholder(value) is { } key)
            {
                if (!declared.TryGetValue(key, out var resource))
                {
                    issues.Add(ValidationIssue.Error("template_resource_unknown", $"'{key}' isn't one of the template's resources.", stepId, path));
                }
                else if (resource.Type != TemplateResourceTypes.Of(type))
                {
                    issues.Add(ValidationIssue.Error("template_resource_type_mismatch", $"'{key}' is a {resource.Type}, but this setting takes a {TemplateResourceTypes.Of(type) ?? "file"}.", stepId, path));
                }
            }
            else
            {
                issues.Add(ValidationIssue.Error("template_resource_literal", "Templates name connections, folders, tags and fields by resource key, never by id.", stepId, path));
            }
            return value;
        });
    }

    /// <summary>The capability each connection resource is used for. A resource used for several keeps the first.</summary>
    public Dictionary<string, TemplateConnectionNeed> ConnectionNeeds(NodeRegistry registry)
    {
        var needs = new Dictionary<string, TemplateConnectionNeed>();
        foreach (var (step, node) in Steps(registry, Definition, []))
        {
            var specs = registry.Settings(node);
            var settings = step["settings"] as JsonObject ?? [];
            foreach (var spec in specs.Where(s => s.Type == WorkflowType.Connection && s.Connection is not null))
            {
                if (Placeholder(settings[spec.Name]) is not { } key)
                {
                    continue;
                }
                var requirement = spec.ConnectionFor(specs, settings);
                var features = requirement.Features.Union(node.Descriptor.ConnectionFeaturesFor(spec.Name, settings)).ToList();
                if (needs.TryGetValue(key, out var need))
                {
                    if (need.Capability == requirement.Capability && need.Version == requirement.Version)
                    {
                        needs[key] = need with { Features = [.. need.Features.Union(features)] };
                    }
                    continue;
                }
                needs[key] = new TemplateConnectionNeed(requirement.Capability, requirement.Version, features);
            }
        }
        return needs;
    }

    /// <summary>The definition with each placeholder replaced by its chosen id. Settings whose resource wasn't chosen are left out.</summary>
    public JsonObject Instantiate(NodeRegistry registry, IReadOnlyDictionary<string, Guid> chosen)
    {
        var definition = (JsonObject)Definition.DeepClone();
        Rewrite(registry, definition, [], (_, value, _, _) =>
            Placeholder(value) is { } key && chosen.TryGetValue(key, out var id) ? new JsonObject { ["id"] = id.ToString() } : null);
        return definition;
    }

    public JsonObject ToJson()
    {
        var o = new JsonObject { ["format"] = Format, ["version"] = FormatVersion };
        if (Id is not null)
        {
            o["id"] = Id;
        }
        o["name"] = Name;
        if (Description is not null)
        {
            o["description"] = Description;
        }
        o["resources"] = new JsonArray([.. Resources.Select(r =>
        {
            var item = new JsonObject { ["key"] = r.Key, ["type"] = r.Type, ["name"] = r.Name };
            if (r.FieldKey is not null)
            {
                item["fieldKey"] = r.FieldKey;
            }
            if (r.FieldType is not null)
            {
                item["fieldType"] = r.FieldType;
            }
            if (r.FieldOptions is { Count: > 0 })
            {
                item["fieldOptions"] = new JsonArray([.. r.FieldOptions.Select(x => (JsonNode)x)]);
            }
            return (JsonNode)item;
        })]);
        o["definition"] = Definition.DeepClone();
        if (Layout is not null)
        {
            o["layout"] = Layout.DeepClone();
        }
        return o;
    }

    public static string? Placeholder(JsonNode? value) =>
        value is JsonObject { Count: 1 } o && Str(o["resource"]) is { } key ? key : null;

    public static JsonObject PlaceholderFor(string key) => new() { ["resource"] = key };

    /// <summary>
    /// Visits every connection, file, folder, tag and field value in the definition's settings. The visitor returns
    /// the value to keep it, another node to replace it, or null to leave the setting out.
    /// </summary>
    public static void Rewrite(NodeRegistry registry, JsonObject definition, List<string> missing, Func<WorkflowType, JsonNode, string, string, JsonNode?> visit)
    {
        foreach (var (step, node) in Steps(registry, definition, missing))
        {
            if (step["settings"] is JsonObject settings)
            {
                var stepId = Str(step["id"]) ?? WorkflowDefinition.TriggerId;
                Rewrite(registry.Settings(node), settings, "", (type, value, path) => visit(type, value, stepId, path));
            }
        }
    }

    private static IEnumerable<(JsonObject Step, NodeRegistration Node)> Steps(NodeRegistry registry, JsonObject definition, List<string> missing)
    {
        IEnumerable<JsonNode?> steps = [definition["trigger"], .. definition["steps"] as JsonArray ?? []];
        foreach (var step in steps.OfType<JsonObject>())
        {
            if (Str(step["type"]) is not { } type)
            {
                continue;
            }
            if (registry.Find(type) is { } node)
            {
                yield return (step, node);
            }
            else if (!missing.Contains(type))
            {
                missing.Add(type);
            }
        }
    }

    private static void Rewrite(IReadOnlyList<SettingSpec> specs, JsonObject settings, string path, Func<WorkflowType, JsonNode, string, JsonNode?> visit)
    {
        foreach (var spec in specs)
        {
            if (!settings.TryGetPropertyValue(spec.Name, out var value) || value is null || SettingsCheck.IsBinding(value, out _, out _))
            {
                continue;
            }
            var p = $"{path}/{spec.Name}";
            switch (spec.Type)
            {
                case WorkflowType.Connection or WorkflowType.File or WorkflowType.Folder or WorkflowType.Tag or WorkflowType.Field:
                    var next = visit(spec.Type, value, p);
                    if (next is null)
                    {
                        settings.Remove(spec.Name);
                    }
                    else if (!ReferenceEquals(next, value))
                    {
                        settings[spec.Name] = next;
                    }
                    break;
                case WorkflowType.Object when value is JsonObject o:
                    Rewrite(spec.Fields ?? [], o, p, visit);
                    break;
                case WorkflowType.List when value is JsonArray a:
                    for (var i = a.Count - 1; i >= 0; i--)
                    {
                        if (spec.Fields is [{ Name: "item" } item])
                        {
                            var wrapper = new JsonObject { ["item"] = a[i]?.DeepClone() };
                            Rewrite([item], wrapper, $"{p}/{i}", (t, v, _) => visit(t, v, $"{p}/{i}"));
                            if (wrapper.ContainsKey("item"))
                            {
                                a[i] = wrapper["item"]?.DeepClone();
                            }
                            else
                            {
                                a.RemoveAt(i);
                            }
                        }
                        else if (a[i] is JsonObject itemObject)
                        {
                            Rewrite(spec.Fields ?? [], itemObject, $"{p}/{i}", visit);
                        }
                    }
                    break;
            }
        }
    }

    /// <summary>A resource key made from a name: lowercase words joined by dashes.</summary>
    public static string KeyFrom(string name, string fallback)
    {
        var key = NonKey().Replace(name.ToLowerInvariant(), "-").Trim('-');
        if (key.Length > 30)
        {
            key = key[..30].TrimEnd('-');
        }
        return key.Length == 0 || !char.IsAsciiLetterLower(key[0]) ? fallback : key;
    }

    private static string? Str(JsonNode? node) => node is JsonValue v && v.TryGetValue<string>(out var s) ? s : null;

    [GeneratedRegex("^[a-z][a-z0-9-]*(\\.[a-z][a-z0-9-]*)+$")]
    private static partial Regex IdPattern();

    [GeneratedRegex("^[a-z][a-z0-9-]{0,39}$")]
    private static partial Regex KeyPattern();

    [GeneratedRegex("[^a-z0-9]+")]
    private static partial Regex NonKey();
}

public sealed record WorkflowTemplateRegistration(string PluginId, WorkflowTemplate Template);

/// <summary>The templates plugins register, checked against the installed steps at startup.</summary>
public sealed class WorkflowTemplateRegistry
{
    private readonly List<(WorkflowTemplateRegistration Registration, IReadOnlyList<string> Missing)> _templates = [];

    public WorkflowTemplateRegistry(IEnumerable<WorkflowTemplateRegistration> registrations, NodeRegistry nodes)
    {
        foreach (var r in registrations)
        {
            if (_templates.Any(t => t.Registration.Template.Id == r.Template.Id))
            {
                throw new InvalidOperationException($"Two workflow templates use the id '{r.Template.Id}'.");
            }
            var issues = new List<ValidationIssue>();
            var missing = new List<string>();
            r.Template.Check(nodes, issues, missing);
            if (issues.Count > 0)
            {
                throw new InvalidOperationException($"Workflow template '{r.Template.Id}' is invalid: {string.Join(" ", issues.Select(i => $"{i.Path}: {i.Message}"))}");
            }
            _templates.Add((r, missing));
        }
    }

    public IEnumerable<(WorkflowTemplateRegistration Registration, IReadOnlyList<string> Missing)> All => _templates;

    public WorkflowTemplate? Find(string id) => _templates.FirstOrDefault(t => t.Registration.Template.Id == id).Registration?.Template;
}
