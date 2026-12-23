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

/// <summary>
/// Something a template needs from the instance it's added to, chosen or created when it's added. One left unchosen
/// leaves its settings empty for the editor; <c>Required</c> says the workflow can't run until it's chosen.
/// </summary>
public sealed record TemplateResource(
    string Key, string Type, string Name, string? FieldKey = null, string? FieldType = null, IReadOnlyList<string>? FieldOptions = null,
    string? Description = null, bool Required = true)
{
    /// <summary>
    /// Whether an existing field can take this field's values: the same type (a long-text field also holds text, not the
    /// other way round), and for a choice, every option the template sets.
    /// </summary>
    public bool Fits(string type, IReadOnlyList<string>? options)
    {
        var wanted = FieldType ?? FieldTypes.Text;
        if (wanted != type && !(wanted == FieldTypes.Text && type == FieldTypes.LongText))
        {
            return false;
        }
        return wanted != FieldTypes.Choice || (FieldOptions ?? []).All(o => (options ?? []).Contains(o, StringComparer.Ordinal));
    }
}

public static class TemplateInputTypes
{
    public const string Text = "text";
    public const string Number = "number";
    public const string Boolean = "boolean";
    public const string Choice = "choice";

    public static readonly string[] All = [Text, Number, Boolean, Choice];
}

public sealed record TemplateInputOption(string Value, string Label);

/// <summary>A value the person adding a template types or picks, put into the settings that hold <c>{"input": "key"}</c>.</summary>
public sealed record TemplateInput(
    string Key, string Type, string Name, string? Description = null, bool Required = true, JsonNode? Default = null,
    IReadOnlyList<TemplateInputOption>? Options = null, double? Min = null, double? Max = null, bool Integer = false, int? MaxLength = null)
{
    public const int TextLimit = 2000;

    /// <summary>Why the value doesn't fit the input, or null when it does. Null values are checked by <see cref="Required"/>.</summary>
    public string? Problem(JsonNode value) => Type switch
    {
        TemplateInputTypes.Text => value is JsonValue v && v.TryGetValue<string>(out var text)
            ? text.Length > (MaxLength ?? TextLimit) ? $"“{Name}” can be at most {MaxLength ?? TextLimit} characters." : null
            : $"“{Name}” must be text.",
        TemplateInputTypes.Number => value is JsonValue n && n.TryGetValue<double>(out var number) && double.IsFinite(number)
            ? Integer && number != Math.Floor(number) ? $"“{Name}” must be a whole number."
            : number < Min ? $"“{Name}” must be at least {Min}."
            : number > Max ? $"“{Name}” must be at most {Max}."
            : null
            : $"“{Name}” must be a number.",
        TemplateInputTypes.Boolean => value is JsonValue b && b.TryGetValue<bool>(out _) ? null : $"“{Name}” must be on or off.",
        _ => value is JsonValue c && c.TryGetValue<string>(out var choice) && (Options ?? []).Any(o => o.Value == choice) ? null : $"Choose one of the options for “{Name}”.",
    };

    public bool IsEmpty(JsonNode? value) => value is null || (Type == TemplateInputTypes.Text && value is JsonValue v && v.TryGetValue<string>(out var s) && s.Trim().Length == 0);
}

/// <summary>Translated text for a template, by language. Keys of resources, inputs and options stay the same in every language.</summary>
public sealed record TemplateLocale(
    string? Name, string? Description, IReadOnlyList<string>? Keywords, IReadOnlyList<string>? Overview,
    IReadOnlyDictionary<string, TemplateTextOverride> Resources, IReadOnlyDictionary<string, TemplateTextOverride> Inputs);

public sealed record TemplateTextOverride(string? Name, string? Description, IReadOnlyDictionary<string, string>? Options);

public static class TemplateCategories
{
    public static readonly string[] All = ["file-organization", "document-processing", "image-processing", "video-and-audio", "notifications", "search", "maintenance"];
}

/// <summary>What a connection resource has to offer, from the steps that use it.</summary>
public sealed record TemplateConnectionNeed(string Capability, int Version, IReadOnlyList<string> Features);

/// <summary>The list a connection resource offers for an input, from the settings that take the input.</summary>
public sealed record TemplateInputSuggestions(string Resource, string List, string? Filter, bool IgnoreCase);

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
    public const int MaxInputs = 30;
    public const int MaxKeywords = 20;
    public const int MaxOverview = 12;
    public const int MaxLocales = 50;

    public string? Id { get; init; }

    public required string Name { get; init; }

    public string? Description { get; init; }

    public required string Kind { get; init; }

    public required JsonObject Definition { get; init; }

    public JsonObject? Layout { get; init; }

    public required IReadOnlyList<TemplateResource> Resources { get; init; }

    public IReadOnlyList<TemplateInput> Inputs { get; init; } = [];

    /// <summary>A Lucide icon name, such as <c>receipt</c>.</summary>
    public string? Icon { get; init; }

    public string? Category { get; init; }

    public IReadOnlyList<string> Keywords { get; init; } = [];

    /// <summary>Capabilities beyond the ones its steps show, such as <c>ai</c>, <c>ocr</c> or <c>notification</c>.</summary>
    public IReadOnlyList<string> Capabilities { get; init; } = [];

    /// <summary>What happens when it runs, as short plain sentences in order.</summary>
    public IReadOnlyList<string> Overview { get; init; } = [];

    public IReadOnlyDictionary<string, TemplateLocale> Locales { get; init; } = new Dictionary<string, TemplateLocale>();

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
            if (key is not ("format" or "version" or "id" or "name" or "description" or "resources" or "definition" or "layout"
                or "icon" or "category" or "keywords" or "capabilities" or "overview" or "inputs" or "locales"))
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
        var inputs = ParseInputs(o["inputs"], issues);
        var icon = Str(o["icon"]);
        if (o["icon"] is not null && (icon is null || !IconPattern().IsMatch(icon)))
        {
            issues.Add(ValidationIssue.Error("template_icon_invalid", "icon must be a Lucide icon name, such as receipt.", path: "/icon"));
        }
        var category = Str(o["category"]);
        if (o["category"] is not null && (category is null || !TemplateCategories.All.Contains(category)))
        {
            issues.Add(ValidationIssue.Error("template_category_invalid", $"category must be one of {string.Join(", ", TemplateCategories.All)}.", path: "/category"));
        }
        var keywords = Texts(o["keywords"], MaxKeywords, 40, "/keywords", "keywords", issues);
        var capabilities = Texts(o["capabilities"], 10, 30, "/capabilities", "capabilities", issues);
        if (capabilities.Any(c => !CapabilityPattern().IsMatch(c)))
        {
            issues.Add(ValidationIssue.Error("template_capabilities_invalid", "capabilities are lowercase words, such as ai or ocr.", path: "/capabilities"));
        }
        var overview = Texts(o["overview"], MaxOverview, 200, "/overview", "overview", issues);
        var locales = ParseLocales(o["locales"], resources, inputs, issues);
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
            Inputs = inputs,
            Icon = icon,
            Category = category,
            Keywords = keywords,
            Capabilities = capabilities,
            Overview = overview,
            Locales = locales,
        };
    }

    private static List<string> Texts(JsonNode? node, int max, int length, string path, string name, List<ValidationIssue> issues)
    {
        if (node is null)
        {
            return [];
        }
        if (node is JsonArray array && array.Count <= max && array.All(i => Str(i)?.Trim() is { Length: > 0 } t && t.Length <= length))
        {
            return [.. array.Select(i => Str(i)!.Trim())];
        }
        issues.Add(ValidationIssue.Error($"template_{name}_invalid", $"{name} must be a list of at most {max} texts of up to {length} characters.", path: path));
        return [];
    }

    private static List<TemplateInput> ParseInputs(JsonNode? node, List<ValidationIssue> issues)
    {
        var inputs = new List<TemplateInput>();
        if (node is null)
        {
            return inputs;
        }
        if (node is not JsonArray array || array.Count > MaxInputs)
        {
            issues.Add(ValidationIssue.Error("template_inputs_invalid", $"inputs must be a list of at most {MaxInputs}.", path: "/inputs"));
            return inputs;
        }
        for (var i = 0; i < array.Count; i++)
        {
            var path = $"/inputs/{i}";
            if (array[i] is not JsonObject r)
            {
                issues.Add(ValidationIssue.Error("template_input_invalid", "Each input must be an object.", path: path));
                continue;
            }
            foreach (var (key, _) in r)
            {
                if (key is not ("key" or "type" or "name" or "description" or "required" or "default" or "options" or "min" or "max" or "integer" or "maxLength"))
                {
                    issues.Add(ValidationIssue.Error("unknown_field", $"Unknown field '{key}'.", path: $"{path}/{key}"));
                }
            }
            var inputKey = Str(r["key"]);
            if (inputKey is null || !KeyPattern().IsMatch(inputKey))
            {
                issues.Add(ValidationIssue.Error("template_input_key_invalid", "key must start with a lowercase letter and use lowercase letters, digits and dashes, up to 40.", path: $"{path}/key"));
                continue;
            }
            if (inputs.Any(x => x.Key == inputKey))
            {
                issues.Add(ValidationIssue.Error("template_input_key_duplicate", $"Two inputs use the key '{inputKey}'.", path: $"{path}/key"));
                continue;
            }
            var type = Str(r["type"]);
            if (type is null || !TemplateInputTypes.All.Contains(type))
            {
                issues.Add(ValidationIssue.Error("template_input_type_invalid", $"type must be one of {string.Join(", ", TemplateInputTypes.All)}. Choose folders, tags, fields and connections with resources.", path: $"{path}/type"));
                continue;
            }
            var name = Str(r["name"])?.Trim();
            if (string.IsNullOrEmpty(name) || name.Length > 100)
            {
                issues.Add(ValidationIssue.Error("template_input_name_invalid", "name must be 1 to 100 characters.", path: $"{path}/name"));
                continue;
            }
            var description = Str(r["description"])?.Trim();
            if ((r["description"] is not null && description is null) || description?.Length > 300)
            {
                issues.Add(ValidationIssue.Error("template_input_description_invalid", "description must be text of at most 300 characters.", path: $"{path}/description"));
            }
            var required = true;
            if (r["required"] is not null && !(r["required"] is JsonValue req && req.TryGetValue(out required)))
            {
                issues.Add(ValidationIssue.Error("template_input_required_invalid", "required must be true or false.", path: $"{path}/required"));
            }
            double? min = Number(r["min"], $"{path}/min", issues), max = Number(r["max"], $"{path}/max", issues);
            var integer = false;
            if (r["integer"] is not null && !(r["integer"] is JsonValue whole && whole.TryGetValue(out integer)))
            {
                issues.Add(ValidationIssue.Error("template_input_integer_invalid", "integer must be true or false.", path: $"{path}/integer"));
            }
            int? maxLength = null;
            if (r["maxLength"] is JsonValue ml && ml.TryGetValue<int>(out var length) && length is > 0 and <= TemplateInput.TextLimit)
            {
                maxLength = length;
            }
            else if (r["maxLength"] is not null)
            {
                issues.Add(ValidationIssue.Error("template_input_max_length_invalid", $"maxLength must be a whole number from 1 to {TemplateInput.TextLimit}.", path: $"{path}/maxLength"));
            }
            if ((min is not null || max is not null || r["integer"] is not null) && type != TemplateInputTypes.Number)
            {
                issues.Add(ValidationIssue.Error("template_input_invalid", "Only number inputs take min, max and integer.", path: path));
            }
            if (maxLength is not null && type != TemplateInputTypes.Text)
            {
                issues.Add(ValidationIssue.Error("template_input_invalid", "Only text inputs take maxLength.", path: path));
            }
            List<TemplateInputOption>? options = null;
            if (type == TemplateInputTypes.Choice)
            {
                if (r["options"] is JsonArray list && list.Count is > 0 and <= 50 && list.All(x => x is JsonObject { Count: 2 } opt && Str(opt["value"]) is { Length: > 0 and <= 100 } && Str(opt["label"]) is { Length: > 0 and <= 100 }))
                {
                    options = [.. list.Select(x => new TemplateInputOption(Str(x!["value"])!, Str(x["label"])!))];
                    if (options.Select(x => x.Value).Distinct().Count() != options.Count)
                    {
                        issues.Add(ValidationIssue.Error("template_input_options_invalid", "Two options use the same value.", path: $"{path}/options"));
                    }
                }
                else
                {
                    issues.Add(ValidationIssue.Error("template_input_options_invalid", "A choice input needs options: a list of up to 50 objects with value and label.", path: $"{path}/options"));
                }
            }
            else if (r["options"] is not null)
            {
                issues.Add(ValidationIssue.Error("template_input_invalid", "Only choice inputs take options.", path: path));
            }
            var input = new TemplateInput(inputKey, type, name, string.IsNullOrEmpty(description) ? null : description, required, r["default"]?.DeepClone(), options, min, max, integer, maxLength);
            if (input.Default is { } fallback && input.Problem(fallback) is { } problem)
            {
                issues.Add(ValidationIssue.Error("template_input_default_invalid", $"default doesn't fit the input: {problem}", path: $"{path}/default"));
            }
            inputs.Add(input);
        }
        return inputs;
    }

    private static double? Number(JsonNode? node, string path, List<ValidationIssue> issues)
    {
        if (node is null)
        {
            return null;
        }
        if (node is JsonValue v && v.TryGetValue<double>(out var n) && double.IsFinite(n))
        {
            return n;
        }
        issues.Add(ValidationIssue.Error("template_input_number_invalid", "min and max must be numbers.", path: path));
        return null;
    }

    private static Dictionary<string, TemplateLocale> ParseLocales(JsonNode? node, List<TemplateResource> resources, List<TemplateInput> inputs, List<ValidationIssue> issues)
    {
        var locales = new Dictionary<string, TemplateLocale>(StringComparer.OrdinalIgnoreCase);
        if (node is null)
        {
            return locales;
        }
        if (node is not JsonObject o || o.Count > MaxLocales)
        {
            issues.Add(ValidationIssue.Error("template_locales_invalid", $"locales must be an object with up to {MaxLocales} languages.", path: "/locales"));
            return locales;
        }
        foreach (var (language, value) in o)
        {
            var path = $"/locales/{language}";
            if (!LanguagePattern().IsMatch(language) || value is not JsonObject l)
            {
                issues.Add(ValidationIssue.Error("template_locale_invalid", "Each locale is a language tag, such as de or pt-BR, with an object of translated text.", path: path));
                continue;
            }
            foreach (var (key, _) in l)
            {
                if (key is not ("name" or "description" or "keywords" or "overview" or "resources" or "inputs"))
                {
                    issues.Add(ValidationIssue.Error("unknown_field", $"Unknown field '{key}'.", path: $"{path}/{key}"));
                }
            }
            var name = Str(l["name"])?.Trim();
            if ((l["name"] is not null && string.IsNullOrEmpty(name)) || name?.Length > 100)
            {
                issues.Add(ValidationIssue.Error("template_name_invalid", "name must be 1 to 100 characters.", path: $"{path}/name"));
            }
            var description = Str(l["description"])?.Trim();
            if ((l["description"] is not null && description is null) || description?.Length > 500)
            {
                issues.Add(ValidationIssue.Error("template_description_invalid", "description must be text of at most 500 characters.", path: $"{path}/description"));
            }
            locales[language] = new TemplateLocale(
                name, description,
                l["keywords"] is null ? null : Texts(l["keywords"], MaxKeywords, 40, $"{path}/keywords", "keywords", issues),
                l["overview"] is null ? null : Texts(l["overview"], MaxOverview, 200, $"{path}/overview", "overview", issues),
                Overrides(l["resources"], resources.Select(r => r.Key), _ => [], $"{path}/resources", issues),
                Overrides(l["inputs"], inputs.Select(i => i.Key), k => inputs.First(i => i.Key == k).Options?.Select(x => x.Value) ?? [], $"{path}/inputs", issues));
        }
        return locales;
    }

    private static Dictionary<string, TemplateTextOverride> Overrides(JsonNode? node, IEnumerable<string> keys, Func<string, IEnumerable<string>> optionsOf, string path, List<ValidationIssue> issues)
    {
        var result = new Dictionary<string, TemplateTextOverride>();
        if (node is null)
        {
            return result;
        }
        var known = keys.ToHashSet();
        if (node is not JsonObject o)
        {
            issues.Add(ValidationIssue.Error("template_locale_invalid", "Translations are an object by key.", path: path));
            return result;
        }
        foreach (var (key, value) in o)
        {
            if (!known.Contains(key) || value is not JsonObject t || t.Any(p => p.Key is not ("name" or "description" or "options")))
            {
                issues.Add(ValidationIssue.Error("template_locale_invalid", $"'{key}' isn't a key of the template, or its translation has fields other than name, description and options.", path: $"{path}/{key}"));
                continue;
            }
            Dictionary<string, string>? options = null;
            if (t["options"] is JsonObject opts)
            {
                var values = optionsOf(key).ToHashSet();
                if (opts.Any(p => !values.Contains(p.Key) || Str(p.Value) is not { Length: > 0 and <= 100 }))
                {
                    issues.Add(ValidationIssue.Error("template_locale_invalid", "Option translations map an option's value to its label.", path: $"{path}/{key}/options"));
                }
                else
                {
                    options = opts.ToDictionary(p => p.Key, p => Str(p.Value)!);
                }
            }
            else if (t["options"] is not null)
            {
                issues.Add(ValidationIssue.Error("template_locale_invalid", "Option translations map an option's value to its label.", path: $"{path}/{key}/options"));
            }
            var name = Str(t["name"])?.Trim();
            var description = Str(t["description"])?.Trim();
            if ((t["name"] is not null && name is not { Length: > 0 and <= 100 }) || (t["description"] is not null && description is not { Length: <= 300 }))
            {
                issues.Add(ValidationIssue.Error("template_locale_invalid", "Translated names are 1 to 100 characters and descriptions up to 300.", path: $"{path}/{key}"));
            }
            result[key] = new TemplateTextOverride(name, description, options);
        }
        return result;
    }

    /// <summary>
    /// The template with its text in the language, falling back from <c>pt-BR</c> to <c>pt</c> and then to the English
    /// in the template itself. Keys, types and the definition never change.
    /// </summary>
    public WorkflowTemplate Localized(string? language)
    {
        if (string.IsNullOrEmpty(language) || Locales.Count == 0)
        {
            return this;
        }
        var locale = Locales.GetValueOrDefault(language) ?? Locales.GetValueOrDefault(language.Split('-')[0]);
        if (locale is null)
        {
            return this;
        }
        return new WorkflowTemplate
        {
            Id = Id,
            Name = locale.Name ?? Name,
            Description = locale.Description ?? Description,
            Kind = Kind,
            Definition = Definition,
            Layout = Layout,
            Resources = [.. Resources.Select(r => locale.Resources.GetValueOrDefault(r.Key) is { } t ? r with { Name = t.Name ?? r.Name, Description = t.Description ?? r.Description } : r)],
            Inputs = [.. Inputs.Select(i => locale.Inputs.GetValueOrDefault(i.Key) is { } t
                ? i with
                {
                    Name = t.Name ?? i.Name,
                    Description = t.Description ?? i.Description,
                    Options = i.Options?.Select(o => o with { Label = t.Options?.GetValueOrDefault(o.Value) ?? o.Label }).ToList(),
                }
                : i)],
            Icon = Icon,
            Category = Category,
            Keywords = [.. Keywords.Union(locale.Keywords ?? [])],
            Capabilities = Capabilities,
            Overview = locale.Overview ?? Overview,
            Locales = Locales,
        };
    }

    /// <summary>What the template needs, from its declared capabilities, its steps' plugins and its connections.</summary>
    public IReadOnlyList<string> CapabilitiesFor(IReadOnlyDictionary<string, TemplateConnectionNeed> needs)
    {
        var found = new List<string>(Capabilities);
        IEnumerable<JsonNode?> steps = [Definition["trigger"], .. Definition["steps"] as JsonArray ?? []];
        foreach (var type in steps.Select(s => Str(s?["type"])).OfType<string>())
        {
            if (type.StartsWith("avenvail.ai.", StringComparison.Ordinal))
            {
                found.Add("ai");
            }
            else if (type.StartsWith("avenvail.ocr.", StringComparison.Ordinal))
            {
                found.Add("ocr");
            }
        }
        foreach (var need in needs.Values)
        {
            found.Add(need.Capability switch
            {
                var c when c.StartsWith("ai.", StringComparison.Ordinal) => "ai",
                "notify" or "chat" => "notification",
                var c => c,
            });
        }
        string[] order = ["ai", "ocr", "notification", "email"];
        return [.. found.Distinct().OrderBy(c => Array.IndexOf(order, c) is var i and >= 0 ? i : order.Length).ThenBy(c => c, StringComparer.Ordinal)];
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
                if (key is not ("key" or "type" or "name" or "description" or "required" or "fieldKey" or "fieldType" or "fieldOptions"))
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
            var description = Str(r["description"])?.Trim();
            if ((r["description"] is not null && description is null) || description?.Length > 300)
            {
                issues.Add(ValidationIssue.Error("template_resource_description_invalid", "description must be text of at most 300 characters.", path: $"{path}/description"));
            }
            var required = true;
            if (r["required"] is not null && !(r["required"] is JsonValue req && req.TryGetValue(out required)))
            {
                issues.Add(ValidationIssue.Error("template_resource_required_invalid", "required must be true or false.", path: $"{path}/required"));
            }
            resources.Add(new TemplateResource(resourceKey, type, name, fieldKey, fieldType, options, string.IsNullOrEmpty(description) ? null : description, required));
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
        var inputs = Inputs.Select(i => i.Key).ToHashSet();
        VisitInputs(Definition, (key, stepId) =>
        {
            if (!inputs.Contains(key))
            {
                issues.Add(ValidationIssue.Error("template_input_unknown", $"'{key}' isn't one of the template's inputs.", stepId));
            }
            return null;
        });
    }

    /// <summary>
    /// Calls the visitor for each <c>{"input": "key"}</c> in the steps' settings, and puts what it returns in its place.
    /// When it returns null, the setting or list item is left out.
    /// </summary>
    private static void VisitInputs(JsonObject definition, Func<string, string, JsonNode?> visit, bool replace = false)
    {
        IEnumerable<JsonNode?> steps = [definition["trigger"], .. definition["steps"] as JsonArray ?? []];
        foreach (var step in steps.OfType<JsonObject>())
        {
            if (step["settings"] is JsonObject settings)
            {
                Visit(settings, Str(step["id"]) ?? WorkflowDefinition.TriggerId);
            }
        }

        void Visit(JsonNode node, string stepId)
        {
            switch (node)
            {
                case JsonObject o:
                    foreach (var (key, child) in o.ToList())
                    {
                        if (InputPlaceholder(child) is { } input)
                        {
                            var next = visit(input, stepId);
                            if (!replace)
                            {
                                continue;
                            }
                            if (next is null)
                            {
                                o.Remove(key);
                            }
                            else
                            {
                                o[key] = next;
                            }
                        }
                        else if (child is not null)
                        {
                            Visit(child, stepId);
                        }
                    }
                    break;
                case JsonArray a:
                    for (var i = a.Count - 1; i >= 0; i--)
                    {
                        if (InputPlaceholder(a[i]) is { } input)
                        {
                            var next = visit(input, stepId);
                            if (!replace)
                            {
                                continue;
                            }
                            if (next is null)
                            {
                                a.RemoveAt(i);
                            }
                            else
                            {
                                a[i] = next;
                            }
                        }
                        else if (a[i] is { } child)
                        {
                            Visit(child, stepId);
                        }
                    }
                    break;
            }
        }
    }

    public static string? InputPlaceholder(JsonNode? value) =>
        value is JsonObject { Count: 1 } o && Str(o["input"]) is { } key ? key : null;

    /// <summary>The values for the inputs, with defaults filled in, or the problems with them.</summary>
    public Dictionary<string, JsonNode?> InputValues(IReadOnlyDictionary<string, JsonNode?>? given, List<string> problems)
    {
        var values = new Dictionary<string, JsonNode?>();
        foreach (var (key, _) in given ?? new Dictionary<string, JsonNode?>())
        {
            if (Inputs.All(i => i.Key != key))
            {
                problems.Add($"'{key}' isn't one of the template's inputs.");
            }
        }
        foreach (var input in Inputs)
        {
            var value = given is not null && given.TryGetValue(input.Key, out var v) ? v : input.Default;
            if (input.IsEmpty(value))
            {
                if (input.Required)
                {
                    problems.Add($"“{input.Name}” is required.");
                }
                values[input.Key] = null;
                continue;
            }
            if (input.Problem(value!) is { } problem)
            {
                problems.Add(problem);
                continue;
            }
            values[input.Key] = input.Type == TemplateInputTypes.Text ? JsonValue.Create(value!.GetValue<string>().Trim()) : value!.DeepClone();
        }
        return values;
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

    /// <summary>
    /// The list each text input can be picked from, for inputs used in settings with
    /// <see cref="Avenvail.Plugins.Connections.ConnectionOptionsAttribute"/>. An input whose settings name different
    /// lists has none.
    /// </summary>
    public Dictionary<string, TemplateInputSuggestions> InputSuggestions(NodeRegistry registry)
    {
        var texts = Inputs.Where(i => i.Type == TemplateInputTypes.Text).Select(i => i.Key).ToHashSet();
        var found = new Dictionary<string, HashSet<TemplateInputSuggestions>>();
        foreach (var (step, node) in Steps(registry, Definition, []))
        {
            if (step["settings"] is not JsonObject settings)
            {
                continue;
            }
            foreach (var spec in registry.Settings(node))
            {
                if (spec.Suggestions is not { } options || Placeholder(settings[options.Connection]) is not { } resource)
                {
                    continue;
                }
                var filter = options.FilterBy is { } setting && Str(settings[setting])?.Trim() is { Length: > 0 } text ? text : null;
                var value = settings[spec.Name];
                IEnumerable<JsonNode?> values = value is JsonArray items ? items : new[] { value };
                foreach (var key in values.Select(InputPlaceholder).OfType<string>().Where(texts.Contains))
                {
                    if (!found.TryGetValue(key, out var lists))
                    {
                        found[key] = lists = [];
                    }
                    lists.Add(new TemplateInputSuggestions(resource, options.List, filter, options.IgnoreCase));
                }
            }
        }
        return found.Where(f => f.Value.Count == 1).ToDictionary(f => f.Key, f => f.Value.Single());
    }

    /// <summary>
    /// The definition with each placeholder replaced by its chosen id, and each input by its value from
    /// <see cref="InputValues"/>. Settings whose resource wasn't chosen, or whose input is empty, are left out.
    /// </summary>
    public JsonObject Instantiate(NodeRegistry registry, IReadOnlyDictionary<string, Guid> chosen, IReadOnlyDictionary<string, JsonNode?> inputs)
    {
        var definition = (JsonObject)Definition.DeepClone();
        Rewrite(registry, definition, [], (_, value, _, _) =>
            Placeholder(value) is { } key && chosen.TryGetValue(key, out var id) ? new JsonObject { ["id"] = id.ToString() } : null);
        VisitInputs(definition, (key, _) => inputs.GetValueOrDefault(key)?.DeepClone(), replace: true);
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
        if (Icon is not null)
        {
            o["icon"] = Icon;
        }
        if (Category is not null)
        {
            o["category"] = Category;
        }
        if (Keywords.Count > 0)
        {
            o["keywords"] = new JsonArray([.. Keywords.Select(k => (JsonNode)k)]);
        }
        if (Capabilities.Count > 0)
        {
            o["capabilities"] = new JsonArray([.. Capabilities.Select(k => (JsonNode)k)]);
        }
        if (Overview.Count > 0)
        {
            o["overview"] = new JsonArray([.. Overview.Select(k => (JsonNode)k)]);
        }
        o["resources"] = new JsonArray([.. Resources.Select(r =>
        {
            var item = new JsonObject { ["key"] = r.Key, ["type"] = r.Type, ["name"] = r.Name };
            if (r.Description is not null)
            {
                item["description"] = r.Description;
            }
            if (!r.Required)
            {
                item["required"] = false;
            }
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
        if (Inputs.Count > 0)
        {
            o["inputs"] = new JsonArray([.. Inputs.Select(i =>
            {
                var item = new JsonObject { ["key"] = i.Key, ["type"] = i.Type, ["name"] = i.Name };
                if (i.Description is not null)
                {
                    item["description"] = i.Description;
                }
                if (!i.Required)
                {
                    item["required"] = false;
                }
                if (i.Default is not null)
                {
                    item["default"] = i.Default.DeepClone();
                }
                if (i.Options is { } options)
                {
                    item["options"] = new JsonArray([.. options.Select(x => (JsonNode)new JsonObject { ["value"] = x.Value, ["label"] = x.Label })]);
                }
                if (i.Min is { } min)
                {
                    item["min"] = min;
                }
                if (i.Max is { } max)
                {
                    item["max"] = max;
                }
                if (i.Integer)
                {
                    item["integer"] = true;
                }
                if (i.MaxLength is { } maxLength)
                {
                    item["maxLength"] = maxLength;
                }
                return (JsonNode)item;
            })]);
        }
        o["definition"] = Definition.DeepClone();
        if (Layout is not null)
        {
            o["layout"] = Layout.DeepClone();
        }
        return o;
    }

    /// <summary>
    /// The resources the trigger's settings use, such as the folder it watches. Left out, the trigger would start on
    /// more files than the template means, so a required one has to be chosen when the template is added.
    /// </summary>
    public HashSet<string> TriggerResources(NodeRegistry registry)
    {
        var keys = new HashSet<string>();
        Rewrite(registry, (JsonObject)Definition.DeepClone(), [], (_, value, stepId, _) =>
        {
            if (stepId == WorkflowDefinition.TriggerId && Placeholder(value) is { } key)
            {
                keys.Add(key);
            }
            return value;
        });
        return keys;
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

    [GeneratedRegex("^[a-z0-9]+(-[a-z0-9]+)*$")]
    private static partial Regex IconPattern();

    [GeneratedRegex("^[a-z][a-z0-9-]{0,29}$")]
    private static partial Regex CapabilityPattern();

    [GeneratedRegex("^[a-z]{2,3}(-[A-Za-z0-9]{2,8})*$")]
    private static partial Regex LanguagePattern();
}

/// <summary>A template a plugin or the workflow library offers. <paramref name="PluginEnabled"/> is false when its plugin is turned off or not installed.</summary>
public sealed record WorkflowTemplateRegistration(string PluginId, WorkflowTemplate Template, string? Slug = null, bool PluginEnabled = true)
{
    /// <summary>The template's web address: its library folder, or its id with dashes for dots.</summary>
    public string Address => Slug ?? Template.Id!.Replace('.', '-');
}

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
            if (_templates.Any(t => t.Registration.Address == r.Address))
            {
                throw new InvalidOperationException($"Two workflow templates use the address '{r.Address}'.");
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

    /// <summary>Why a template can't be added: <c>plugin-off</c> or <c>steps-missing</c>, or null when it can.</summary>
    public static string? Unavailable(bool pluginEnabled, IReadOnlyList<string> missing) =>
        !pluginEnabled ? "plugin-off" : missing.Count > 0 ? "steps-missing" : null;

    public (WorkflowTemplateRegistration Registration, IReadOnlyList<string> Missing)? FindEntry(string id) =>
        _templates.FirstOrDefault(t => t.Registration.Template.Id == id) is { Registration: not null } found ? found : null;

    public WorkflowTemplate? Find(string id) => _templates.FirstOrDefault(t => t.Registration.Template.Id == id).Registration?.Template;

    public (WorkflowTemplateRegistration Registration, IReadOnlyList<string> Missing)? FindAddress(string address) =>
        _templates.FirstOrDefault(t => t.Registration.Address == address) is { Registration: not null } found ? found : null;
}
