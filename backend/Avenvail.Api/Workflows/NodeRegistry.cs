using System.Collections;
using System.ComponentModel.DataAnnotations;
using System.Reflection;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Avenvail.Plugins.Workflows;

namespace Avenvail.Api.Workflows;

public sealed record NodeRegistration(string PluginId, string PluginRelease, NodeDescriptor Descriptor, Type? ExecutorType)
{
    public string TypeKey => $"{Descriptor.Id}@{Descriptor.Version}";
}

public sealed record SettingSpec(
    string Name,
    WorkflowType Type,
    bool Required,
    bool Nullable,
    bool Bindable,
    bool Advanced,
    bool Multiline,
    JsonNode? Default,
    string? Label,
    string? Help,
    IReadOnlyList<string>? Options,
    double? Min,
    double? Max,
    int? MaxLength,
    IReadOnlyList<SettingSpec>? Fields,
    string? Pattern = null,
    bool Secret = false,
    Avenvail.Plugins.Connections.ConnectionAttribute? Connection = null,
    SettingPresentation? Presentation = null,
    IReadOnlyList<ConnectionWhen>? ConnectionsWhen = null,
    IReadOnlyList<string>? Accepts = null,
    bool Integer = false,
    Avenvail.Plugins.Connections.ConnectionOptionsAttribute? Suggestions = null)
{
    public bool HasDefault => Default is not null || !Required;

    /// <summary>Every capability this connection setting may ask for.</summary>
    public IEnumerable<Avenvail.Plugins.Connections.ConnectionAttribute> ConnectionOptions =>
        Connection is null ? [] : [Connection, .. (ConnectionsWhen ?? []).Select(w => w.Connection)];

    /// <summary>What this connection setting asks for with these settings: the first matching <see cref="ConnectionsWhen"/>, or <see cref="Connection"/>.</summary>
    public Avenvail.Plugins.Connections.ConnectionAttribute ConnectionFor(IReadOnlyList<SettingSpec> siblings, JsonObject settings)
    {
        foreach (var when in ConnectionsWhen ?? [])
        {
            var value = settings[when.Setting] ?? siblings.FirstOrDefault(s => s.Name == when.Setting)?.Default;
            if (JsonNode.DeepEquals(value, when.Value))
            {
                return when.Connection;
            }
        }
        return Connection ?? throw new InvalidOperationException($"Setting '{Name}' doesn't name a connection.");
    }
}

/// <summary>A capability a connection setting asks for instead of its own while another setting has a value.</summary>
public sealed record ConnectionWhen(string Setting, JsonNode? Value, Avenvail.Plugins.Connections.ConnectionAttribute Connection);

/// <summary>How the inspector shows a setting. None of it changes what the setting accepts.</summary>
public sealed record SettingPresentation(
    string? Editor = null,
    IReadOnlyList<string>? EditorWith = null,
    string? Group = null,
    string? VisibleWhenSetting = null,
    JsonNode? VisibleWhenValue = null,
    string? Placeholder = null,
    IReadOnlyList<(JsonNode? Value, string Label, string? Help, string? WorkflowKind)>? Choices = null,
    IReadOnlyList<(string Setting, JsonNode? Value, string Text)>? PlaceholdersWhen = null,
    bool Summary = false,
    TextFormatAttribute? Format = null,
    string? Unit = null,
    SettingSpan Span = SettingSpan.Full)
{
    public static SettingPresentation? From(EditorAttribute? editor, GroupAttribute? group, VisibleWhenAttribute? visibleWhen, SettingAttribute? setting, IReadOnlyList<ChoiceAttribute> choices, IReadOnlyList<PlaceholderWhenAttribute> placeholders, bool summary = false, TextFormatAttribute? format = null)
    {
        if (editor is null && group is null && visibleWhen is null && setting?.Placeholder is null && setting?.Unit is null && setting?.Span is null or SettingSpan.Full && choices.Count == 0 && placeholders.Count == 0 && !summary && format is null)
        {
            return null;
        }
        return new SettingPresentation(
            editor?.Editor,
            editor is { With.Length: > 0 } ? editor.With : null,
            group?.Id,
            visibleWhen?.Setting,
            visibleWhen is null ? null : Literal(visibleWhen.Value),
            setting?.Placeholder,
            choices.Count == 0 ? null : [.. choices.Select(c => (Literal(c.Value), c.Label, c.Help, c.WorkflowKind))],
            placeholders.Count == 0 ? null : [.. placeholders.Select(p => (p.Setting, Literal(p.Value), p.Text))],
            summary,
            format,
            setting?.Unit,
            setting?.Span ?? SettingSpan.Full);
    }

    internal static JsonNode? Literal(object? value) => value switch
    {
        null => null,
        Enum e => JsonValue.Create(JsonNamingPolicy.KebabCaseLower.ConvertName(e.ToString())),
        _ => JsonSerializer.SerializeToNode(value, value.GetType(), WorkflowJson.Options),
    };
}

public static class NodeServiceCollectionExtensions
{
    public static IServiceCollection AddWorkflowNode(this IServiceCollection services, NodeRegistration registration)
    {
        if (registration.ExecutorType is { } executor)
        {
            var expected = typeof(INodeExecutor<>).MakeGenericType(registration.Descriptor.SettingsType);
            if (!expected.IsAssignableFrom(executor))
            {
                throw new InvalidOperationException($"Executor {executor.Name} for node '{registration.Descriptor.Id}' must implement INodeExecutor<{registration.Descriptor.SettingsType.Name}>.");
            }
            services.TryAddScoped(executor);
        }
        if (registration.Descriptor is { LongRunning: false, Timeout: var timeout } && timeout > NodeDescriptor.MaxTimeout)
        {
            throw new InvalidOperationException($"Node '{registration.Descriptor.Id}' may declare a timeout of at most 10 minutes.");
        }
        if (registration.Descriptor.Timeout > NodeDescriptor.MaxLongTimeout)
        {
            throw new InvalidOperationException($"Node '{registration.Descriptor.Id}' may declare a timeout of at most 6 hours.");
        }
        services.AddSingleton(registration);
        return services;
    }
}

/// <summary>Every registered node type, by id and major version, with its settings schema.</summary>
public sealed class NodeRegistry
{
    private readonly Dictionary<string, NodeRegistration> _nodes = [];
    private readonly Dictionary<string, IReadOnlyList<SettingSpec>> _settings = [];

    public NodeRegistry(IEnumerable<NodeRegistration> registrations)
    {
        foreach (var r in registrations)
        {
            if (!_nodes.TryAdd(r.TypeKey, r))
            {
                throw new InvalidOperationException($"Two nodes are registered as '{r.TypeKey}'.");
            }
            _settings[r.TypeKey] = SettingsSchema.For(r.Descriptor.SettingsType);
            CheckPresentation(r, _settings[r.TypeKey]);
        }
    }

    private static void CheckPresentation(NodeRegistration node, IReadOnlyList<SettingSpec> settings)
    {
        var groups = node.Descriptor.Groups.Select(g => g.Id).ToList();
        if (groups.Count != groups.Distinct(StringComparer.Ordinal).Count())
        {
            throw new InvalidOperationException($"Node '{node.TypeKey}' declares a settings group twice.");
        }
        if (settings.FirstOrDefault(s => s.Presentation?.Span is SettingSpan.Half && (s.Multiline || s.Type is WorkflowType.List or WorkflowType.Object)) is { } wide)
        {
            throw new InvalidOperationException($"Setting '{wide.Name}' of node '{node.TypeKey}' is half width, but long text, lists and objects need a full row.");
        }
        if (node.Descriptor.SuggestedNext.ContainsKey(NodeDescriptor.ErrorPort))
        {
            throw new InvalidOperationException($"Node '{node.TypeKey}' suggests steps for its error port. Suggest steps only for ports a successful run takes.");
        }
        var names = settings.Select(s => s.Name).ToHashSet(StringComparer.Ordinal);
        foreach (var s in settings)
        {
            if ((s.ConnectionsWhen ?? []).FirstOrDefault(w => w.Setting == s.Name || !names.Contains(w.Setting)) is { } when)
            {
                throw new InvalidOperationException($"Setting '{s.Name}' of node '{node.TypeKey}' refers to '{when.Setting}', which isn't another of its settings.");
            }
            if (s.Suggestions is { } suggest)
            {
                if (suggest.List.Length is 0 or > 64 || !suggest.List.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_'))
                {
                    throw new InvalidOperationException($"Setting '{s.Name}' of node '{node.TypeKey}' asks for options list '{suggest.List}'. Use up to 64 letters, digits, '-' and '_'.");
                }
                if (settings.FirstOrDefault(o => o.Name == suggest.Connection) is not { Type: WorkflowType.Connection })
                {
                    throw new InvalidOperationException($"Setting '{s.Name}' of node '{node.TypeKey}' takes options from '{suggest.Connection}', which isn't one of its connection settings.");
                }
                if (suggest.FilterBy is { } by && (by == s.Name || !names.Contains(by)))
                {
                    throw new InvalidOperationException($"Setting '{s.Name}' of node '{node.TypeKey}' refers to '{by}', which isn't another of its settings.");
                }
            }
            if (s.Presentation is not { } view)
            {
                continue;
            }
            if (view.Group is { } group && !groups.Contains(group))
            {
                throw new InvalidOperationException($"Setting '{s.Name}' of node '{node.TypeKey}' is in group '{group}', which the node doesn't declare.");
            }
            if (view.Format is { } format && format.Format is not (TextFormatAttribute.Plain or TextFormatAttribute.Markdown or TextFormatAttribute.Json))
            {
                throw new InvalidOperationException($"Setting '{s.Name}' of node '{node.TypeKey}' has text format '{format.Format}'. Use plain, markdown or json.");
            }
            foreach (var other in (view.EditorWith ?? []).Append(view.VisibleWhenSetting).Append(view.Format?.Connection).Concat((view.PlaceholdersWhen ?? []).Select(p => p.Setting)).OfType<string>())
            {
                if (other == s.Name || !names.Contains(other))
                {
                    throw new InvalidOperationException($"Setting '{s.Name}' of node '{node.TypeKey}' refers to '{other}', which isn't another of its settings.");
                }
            }
        }
    }

    public IEnumerable<NodeRegistration> All => _nodes.Values.OrderBy(n => n.TypeKey, StringComparer.Ordinal);

    public NodeRegistration? Find(string typeKey) => _nodes.GetValueOrDefault(typeKey);

    public NodeRegistration? Find(string id, int version) => Find($"{id}@{version}");

    public IReadOnlyList<SettingSpec> Settings(NodeRegistration node) => _settings[node.TypeKey];

    public int? LatestVersion(string id) => _nodes.Values.Where(n => n.Descriptor.Id == id).Select(n => (int?)n.Descriptor.Version).Max();
}

/// <summary>Derives setting specs from a settings record, so every node's form and validation come from one place.</summary>
public static class SettingsSchema
{
    private const int MaxDepth = 3;
    /// <summary>NullabilityInfoContext isn't thread-safe, and test hosts build registries in parallel, so each call gets its own.</summary>
    public static IReadOnlyList<SettingSpec> For(Type type) => Fields(type, 0, new NullabilityInfoContext());

    private static List<SettingSpec> Fields(Type type, int depth, NullabilityInfoContext nullability)
    {
        if (depth > MaxDepth)
        {
            return [];
        }
        var ctor = type.GetConstructors().OrderByDescending(c => c.GetParameters().Length).FirstOrDefault();
        var parameters = ctor?.GetParameters().ToDictionary(p => p.Name!, StringComparer.OrdinalIgnoreCase) ?? [];
        var specs = new List<SettingSpec>();
        foreach (var property in type.GetProperties(BindingFlags.Public | BindingFlags.Instance).Where(p => p.CanRead && p.GetIndexParameters().Length == 0))
        {
            if (property.Name == "EqualityContract")
            {
                continue;
            }
            parameters.TryGetValue(property.Name, out var parameter);
            T? Attr<T>() where T : Attribute => property.GetCustomAttribute<T>() ?? parameter?.GetCustomAttribute<T>();

            var nullable = parameter is not null
                ? nullability.Create(parameter).WriteState == NullabilityState.Nullable
                : nullability.Create(property).ReadState == NullabilityState.Nullable;
            var clr = Nullable.GetUnderlyingType(property.PropertyType) ?? property.PropertyType;
            var (kind, options, fields) = Map(clr, depth, nullability);
            JsonNode? defaultValue = null;
            if (parameter is { HasDefaultValue: true, DefaultValue: { } value })
            {
                defaultValue = JsonSerializer.SerializeToNode(value, clr, WorkflowJson.Options);
            }
            var range = Attr<RangeAttribute>();
            specs.Add(new SettingSpec(
                JsonNamingPolicy.CamelCase.ConvertName(property.Name),
                kind,
                Required: Attr<RequiredAttribute>() is not null,
                Nullable: nullable || kind == WorkflowType.Any,
                Bindable: Attr<BindableAttribute>() is not null,
                Advanced: Attr<AdvancedAttribute>() is not null,
                Multiline: Attr<MultilineAttribute>() is not null,
                defaultValue,
                Attr<SettingAttribute>()?.Label,
                Attr<SettingAttribute>()?.Help,
                options,
                range is null ? null : Convert.ToDouble(range.Minimum, System.Globalization.CultureInfo.InvariantCulture),
                range is null ? null : Convert.ToDouble(range.Maximum, System.Globalization.CultureInfo.InvariantCulture),
                Attr<MaxLengthAttribute>()?.Length,
                fields,
                Attr<RegularExpressionAttribute>()?.Pattern,
                Attr<Avenvail.Plugins.Connections.SecretAttribute>() is not null,
                kind == WorkflowType.Connection ? Attr<Avenvail.Plugins.Connections.ConnectionAttribute>()
                    ?? throw new InvalidOperationException($"Setting '{property.Name}' of {type.Name} names a connection, so it needs a [Connection] attribute.") : null,
                SettingPresentation.From(Attr<EditorAttribute>(), Attr<GroupAttribute>(), Attr<VisibleWhenAttribute>(), Attr<SettingAttribute>(),
                    [.. property.GetCustomAttributes<ChoiceAttribute>(), .. parameter?.GetCustomAttributes<ChoiceAttribute>() ?? []],
                    [.. property.GetCustomAttributes<PlaceholderWhenAttribute>(), .. parameter?.GetCustomAttributes<PlaceholderWhenAttribute>() ?? []],
                    Attr<SummaryAttribute>() is not null,
                    Attr<TextFormatAttribute>()),
                ConnectionsWhen(kind, [.. property.GetCustomAttributes<Avenvail.Plugins.Connections.ConnectionWhenAttribute>(), .. parameter?.GetCustomAttributes<Avenvail.Plugins.Connections.ConnectionWhenAttribute>() ?? []]),
                Accepts(kind, Attr<AcceptsAttribute>()),
                Integer: clr == typeof(int),
                Suggestions: Suggestions(kind, Attr<Avenvail.Plugins.Connections.ConnectionOptionsAttribute>())));
        }
        return specs;
    }

    private static IReadOnlyList<string>? Accepts(WorkflowType kind, AcceptsAttribute? accepts)
    {
        if (accepts is null)
        {
            return null;
        }
        if (kind is not (WorkflowType.Content or WorkflowType.WorkingAttachment or WorkflowType.Text) || accepts.Formats.Count == 0)
        {
            throw new InvalidOperationException("[Accepts] names at least one format, on a content, working attachment or text setting.");
        }
        return accepts.Formats;
    }

    private static Avenvail.Plugins.Connections.ConnectionOptionsAttribute? Suggestions(WorkflowType kind, Avenvail.Plugins.Connections.ConnectionOptionsAttribute? options) =>
        options is null || kind is WorkflowType.String or WorkflowType.StringList
            ? options
            : throw new InvalidOperationException("[ConnectionOptions] only applies to string and string list settings.");

    private static IReadOnlyList<ConnectionWhen>? ConnectionsWhen(WorkflowType kind, IReadOnlyList<Avenvail.Plugins.Connections.ConnectionWhenAttribute> attributes)
    {
        if (attributes.Count == 0)
        {
            return null;
        }
        if (kind != WorkflowType.Connection)
        {
            throw new InvalidOperationException("[ConnectionWhen] only applies to connection settings.");
        }
        return [.. attributes.Select(a => new ConnectionWhen(a.Setting, SettingPresentation.Literal(a.Value), a.Connection))];
    }

    private static (WorkflowType, IReadOnlyList<string>?, IReadOnlyList<SettingSpec>?) Map(Type clr, int depth, NullabilityInfoContext nullability)
    {
        if (clr == typeof(string) || clr == typeof(Guid))
        {
            return (WorkflowType.String, null, null);
        }
        if (clr == typeof(bool))
        {
            return (WorkflowType.Boolean, null, null);
        }
        if (clr == typeof(int) || clr == typeof(long) || clr == typeof(double) || clr == typeof(decimal) || clr == typeof(float))
        {
            return (WorkflowType.Number, null, null);
        }
        if (clr == typeof(DateTime) || clr == typeof(DateTimeOffset))
        {
            return (WorkflowType.DateTime, null, null);
        }
        if (clr == typeof(TimeSpan))
        {
            return (WorkflowType.Duration, null, null);
        }
        if (clr == typeof(FileRef))
        {
            return (WorkflowType.File, null, null);
        }
        if (clr == typeof(FolderRef))
        {
            return (WorkflowType.Folder, null, null);
        }
        if (clr == typeof(TagRef))
        {
            return (WorkflowType.Tag, null, null);
        }
        if (clr == typeof(ContentRef))
        {
            return (WorkflowType.Content, null, null);
        }
        if (clr == typeof(FieldRef))
        {
            return (WorkflowType.Field, null, null);
        }
        if (clr == typeof(TextInput))
        {
            return (WorkflowType.Text, null, null);
        }
        if (clr == typeof(AttachmentRef))
        {
            return (WorkflowType.Attachment, null, null);
        }
        if (clr == typeof(WorkingAttachmentRef))
        {
            return (WorkflowType.WorkingAttachment, null, null);
        }
        if (clr == typeof(Avenvail.Plugins.Connections.ConnectionRef))
        {
            return (WorkflowType.Connection, null, null);
        }
        if (clr == typeof(JsonElement) || clr == typeof(JsonNode))
        {
            return (WorkflowType.Any, null, null);
        }
        if (clr.IsEnum)
        {
            return (WorkflowType.String, [.. Enum.GetNames(clr).Select(JsonNamingPolicy.KebabCaseLower.ConvertName)], null);
        }
        if (clr != typeof(string) && typeof(IEnumerable).IsAssignableFrom(clr))
        {
            var item = clr.IsArray ? clr.GetElementType()! : clr.GetGenericArguments().FirstOrDefault() ?? typeof(object);
            if (item == typeof(string))
            {
                return (WorkflowType.StringList, null, null);
            }
            var (itemKind, _, itemFields) = Map(item, depth + 1, nullability);
            return (WorkflowType.List, null, itemFields ?? [new SettingSpec("item", itemKind, true, false, false, false, false, null, null, null, null, null, null, null, null)]);
        }
        return (WorkflowType.Object, null, Fields(clr, depth + 1, nullability));
    }

    /// <summary>The settings as JSON Schema, with the editor's hints under <c>x-</c> keys.</summary>
    public static JsonObject ToJsonSchema(IReadOnlyList<SettingSpec> specs)
    {
        var properties = new JsonObject();
        var required = new JsonArray();
        foreach (var s in specs)
        {
            properties[s.Name] = Property(s);
            if (s.Required)
            {
                required.Add(s.Name);
            }
        }
        return new JsonObject
        {
            ["type"] = "object",
            ["additionalProperties"] = false,
            ["properties"] = properties,
            ["required"] = required,
        };
    }

    private static JsonObject Property(SettingSpec s)
    {
        var p = new JsonObject { ["x-type"] = JsonNamingPolicy.KebabCaseLower.ConvertName(s.Type.ToString()) };
        switch (s.Type)
        {
            case WorkflowType.String:
            case WorkflowType.Duration:
            case WorkflowType.DateTime:
            case WorkflowType.Text:
                p["type"] = "string";
                break;
            case WorkflowType.Number:
                p["type"] = "number";
                break;
            case WorkflowType.Boolean:
                p["type"] = "boolean";
                break;
            case WorkflowType.StringList:
                p["type"] = "array";
                p["items"] = new JsonObject { ["type"] = "string" };
                break;
            case WorkflowType.List:
                p["type"] = "array";
                p["items"] = ToJsonSchema(s.Fields ?? []);
                break;
            case WorkflowType.Object:
                foreach (var (k, v) in ToJsonSchema(s.Fields ?? []))
                {
                    p[k] = v?.DeepClone();
                }
                break;
            case WorkflowType.File:
            case WorkflowType.Folder:
            case WorkflowType.Tag:
            case WorkflowType.Content:
            case WorkflowType.Field:
            case WorkflowType.Attachment:
            case WorkflowType.WorkingAttachment:
            case WorkflowType.Connection:
                p["type"] = "object";
                p["properties"] = new JsonObject { ["id"] = new JsonObject { ["type"] = "string", ["format"] = "uuid" } };
                break;
        }
        if (s.Suggestions is { } suggest)
        {
            p["x-connection-options"] = new JsonObject { ["list"] = suggest.List, ["connection"] = suggest.Connection, ["filterBy"] = suggest.FilterBy, ["ignoreCase"] = suggest.IgnoreCase };
        }
        if (s.Connection is { } connection)
        {
            p["x-capability"] = connection.Capability;
            p["x-capability-version"] = connection.Version;
            p["x-features"] = new JsonArray([.. connection.Features.Select(f => (JsonNode)f)]);
            if (s.ConnectionsWhen is { } alternatives)
            {
                p["x-capability-when"] = new JsonArray([.. alternatives.Select(w => (JsonNode)new JsonObject
                {
                    ["setting"] = w.Setting,
                    ["equals"] = w.Value?.DeepClone(),
                    ["capability"] = w.Connection.Capability,
                    ["version"] = w.Connection.Version,
                    ["features"] = new JsonArray([.. w.Connection.Features.Select(f => (JsonNode)f)]),
                })]);
            }
        }
        if (s.Secret)
        {
            p["x-secret"] = true;
        }
        if (s.Options is { } options)
        {
            p["enum"] = new JsonArray([.. options.Select(o => (JsonNode)o)]);
        }
        if (s.Min is { } min)
        {
            p["minimum"] = min;
        }
        if (s.Max is { } max)
        {
            p["maximum"] = max;
        }
        if (s.MaxLength is { } len)
        {
            p[s.Type is WorkflowType.List or WorkflowType.StringList ? "maxItems" : "maxLength"] = len;
        }
        if (s.Pattern is { } pattern)
        {
            p["pattern"] = pattern;
        }
        if (s.Default is { } d)
        {
            p["default"] = d.DeepClone();
        }
        if (s.Label is { } label)
        {
            p["title"] = label;
        }
        if (s.Help is { } help)
        {
            p["description"] = help;
        }
        if (s.Accepts is { } accepts)
        {
            p["x-accepts"] = new JsonArray([.. accepts.Select(a => (JsonNode)a)]);
        }
        p["x-nullable"] = s.Nullable;
        p["x-bindable"] = s.Bindable;
        p["x-advanced"] = s.Advanced;
        if (s.Multiline)
        {
            p["x-multiline"] = true;
        }
        if (s.Presentation is { } view)
        {
            if (view.Editor is { } editor)
            {
                p["x-editor"] = editor;
            }
            if (view.EditorWith is { } with)
            {
                p["x-editor-with"] = new JsonArray([.. with.Select(w => (JsonNode)w)]);
            }
            if (view.Group is { } group)
            {
                p["x-group"] = group;
            }
            if (view.VisibleWhenSetting is { } when)
            {
                p["x-visible-when"] = new JsonObject { ["setting"] = when, ["equals"] = view.VisibleWhenValue?.DeepClone() };
            }
            if (view.Placeholder is { } placeholder)
            {
                p["x-placeholder"] = placeholder;
            }
            if (view.PlaceholdersWhen is { } placeholders)
            {
                p["x-placeholder-when"] = new JsonArray([.. placeholders.Select(w => (JsonNode)new JsonObject { ["setting"] = w.Setting, ["equals"] = w.Value?.DeepClone(), ["text"] = w.Text })]);
            }
            if (view.Unit is { } unit)
            {
                p["x-unit"] = unit;
            }
            if (view.Span is SettingSpan.Half)
            {
                p["x-span"] = "half";
            }
            if (view.Summary)
            {
                p["x-summary"] = true;
            }
            if (view.Format is { } format)
            {
                p["x-format"] = format.Format;
                if (format.Connection is { } formatConnection)
                {
                    p["x-format-when"] = new JsonObject { ["connection"] = formatConnection, ["feature"] = format.Feature };
                }
            }
            if (view.Choices is { } choices)
            {
                p["x-choices"] = new JsonArray([.. choices.Select(c => (JsonNode)new JsonObject { ["value"] = c.Value?.DeepClone(), ["label"] = c.Label, ["help"] = c.Help, ["workflowKind"] = c.WorkflowKind })]);
            }
        }
        return p;
    }
}
