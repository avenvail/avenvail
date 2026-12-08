using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using Microsoft.Extensions.AI;
using Avenvail.Plugins.Assistant;

namespace Avenvail.Api.Assistant;

/// <summary>A tool class registered with <see cref="AssistantToolServices.AddAssistantTool{T}"/>.</summary>
/// <param name="PluginId">The plugin that registered it, or null for Avenvail's own tools.</param>
public sealed record AssistantToolType(Type Type, string? PluginId = null);

/// <summary>What Avenvail knows about a tool without running it.</summary>
public sealed record AssistantToolDescriptor(
    string Name, string Description, string Scope, ToolEffect Effect, bool ReachesOutside, Type ToolType, Type InputType, JsonElement InputSchema, JsonElement OutputSchema,
    string? PluginId = null);

/// <summary>Every assistant tool, checked once at startup the way workflow nodes are.</summary>
public sealed partial class AssistantToolRegistry
{
    public static readonly JsonSerializerOptions Json = CreateJson();

    private readonly Dictionary<string, AssistantToolDescriptor> _byName;

    public AssistantToolRegistry(IEnumerable<AssistantToolType> types)
    {
        var tools = types.Select(t => Describe(t.Type, t.PluginId)).OrderBy(t => t.Name, StringComparer.Ordinal).ToList();
        var duplicate = tools.GroupBy(t => t.Name).FirstOrDefault(g => g.Count() > 1);
        if (duplicate is not null)
        {
            var owners = duplicate.Select(t => t.PluginId is { } plugin ? $"plugin '{plugin}'" : "Avenvail").Distinct();
            throw new InvalidOperationException($"Two assistant tools are named {duplicate.Key}, from {string.Join(" and ", owners)}. Rename one of them.");
        }
        Tools = tools;
        _byName = tools.ToDictionary(t => t.Name, StringComparer.Ordinal);
        Scopes = [.. AssistantScopes.All.Where(s => tools.Any(t => t.Scope == s))];
    }

    public IReadOnlyList<AssistantToolDescriptor> Tools { get; }

    /// <summary>The scopes at least one tool needs: the ones an assistant token can usefully be given.</summary>
    public IReadOnlyList<string> Scopes { get; }

    public AssistantToolDescriptor? Find(string name) => _byName.GetValueOrDefault(name);

    /// <summary>The published tool reference, written to <c>docs-site/public/mcp-tools.json</c>.</summary>
    public JsonObject Catalogue() => new()
    {
        ["tools"] = new JsonArray([.. Tools.Select(t => (JsonNode)WithPlugin(t.PluginId, new JsonObject
        {
            ["name"] = t.Name,
            ["description"] = t.Description,
            ["scope"] = t.Scope,
            ["effect"] = JsonNamingPolicy.CamelCase.ConvertName(t.Effect.ToString()),
            ["reachesOutside"] = t.ReachesOutside,
            ["inputSchema"] = JsonNode.Parse(t.InputSchema.GetRawText()),
            ["outputSchema"] = JsonNode.Parse(t.OutputSchema.GetRawText()),
        }))]),
    };

    private static JsonObject WithPlugin(string? pluginId, JsonObject tool)
    {
        if (pluginId is not null)
        {
            tool.Insert(1, "plugin", pluginId);
        }
        return tool;
    }

    /// <summary>The start of every tool name of a plugin: its id with dots and hyphens as underscores, and a trailing underscore.</summary>
    public static string Prefix(string pluginId) => pluginId.Replace('.', '_').Replace('-', '_') + "_";

    internal static AssistantToolDescriptor Describe(Type type, string? pluginId)
    {
        if (!typeof(IAssistantTool).IsAssignableFrom(type) || type.IsAbstract)
        {
            throw new InvalidOperationException($"{type.Name} isn't an assistant tool.");
        }
        // The metadata properties are constants by contract, so they can be read without the tool's dependencies.
        var tool = (IAssistantTool)RuntimeHelpers.GetUninitializedObject(type);
        if (!NamePattern().IsMatch(tool.Name))
        {
            throw new InvalidOperationException($"Assistant tool {type.Name} has the name '{tool.Name}'; use 3 to 64 lowercase letters, digits and underscores.");
        }
        if (pluginId is not null && (!tool.Name.StartsWith(Prefix(pluginId), StringComparison.Ordinal) || tool.Name.Length == Prefix(pluginId).Length))
        {
            throw new InvalidOperationException($"Assistant tool '{tool.Name}' of plugin '{pluginId}' must be named {Prefix(pluginId)}something.");
        }
        if (string.IsNullOrWhiteSpace(tool.Description) || tool.Description.Length > 1024)
        {
            throw new InvalidOperationException($"Assistant tool {tool.Name} needs a description of 1 to 1024 characters.");
        }
        if (!AssistantScopes.All.Contains(tool.Scope))
        {
            throw new InvalidOperationException($"Assistant tool {tool.Name} needs one of the scopes {string.Join(", ", AssistantScopes.All)}.");
        }
        if (!Enum.IsDefined(tool.Effect))
        {
            throw new InvalidOperationException($"Assistant tool {tool.Name} has an unknown effect.");
        }
        return new AssistantToolDescriptor(tool.Name, tool.Description, tool.Scope, tool.Effect, tool.ReachesOutside, type, tool.InputType,
            ObjectSchema(tool.InputType, tool.Name, "input"), ObjectSchema(tool.OutputType, tool.Name, "output"), pluginId);
    }

    private static JsonElement ObjectSchema(Type type, string tool, string role)
    {
        var schema = AIJsonUtilities.CreateJsonSchema(type, serializerOptions: Json);
        if (schema.ValueKind != JsonValueKind.Object || !schema.TryGetProperty("type", out var kind) || kind.GetString() != "object")
        {
            throw new InvalidOperationException($"Assistant tool {tool} needs a record as its {role}.");
        }
        return schema;
    }

    private static JsonSerializerOptions CreateJson()
    {
        var options = new JsonSerializerOptions(JsonSerializerDefaults.Web)
        {
            TypeInfoResolver = new System.Text.Json.Serialization.Metadata.DefaultJsonTypeInfoResolver(),
            RespectRequiredConstructorParameters = true,
            RespectNullableAnnotations = true,
        };
        options.Converters.Add(new JsonStringEnumConverter(JsonNamingPolicy.CamelCase));
        options.MakeReadOnly();
        return options;
    }

    [GeneratedRegex("^[a-z][a-z0-9_]{2,63}$")]
    private static partial Regex NamePattern();
}

public static class AssistantToolServices
{
    /// <summary>Registers an assistant tool. It is resolved from the request's services for each call.</summary>
    public static IServiceCollection AddAssistantTool<T>(this IServiceCollection services, string? pluginId = null) where T : class, IAssistantTool
    {
        services.AddScoped<T>();
        services.AddSingleton(new AssistantToolType(typeof(T), pluginId));
        return services;
    }
}
