using System.Text.Json;
using System.Text.Json.Nodes;

namespace Avenvail.Plugins.Ai;

/// <summary>Builds the schemas AI steps ask for, and checks answers against them whatever the provider enforced.</summary>
internal static class AiJson
{
    private const int MaxErrors = 10;

    public static JsonObject Object(params (string Name, JsonObject Schema)[] properties)
    {
        var props = new JsonObject();
        var required = new JsonArray();
        foreach (var (name, schema) in properties)
        {
            props[name] = schema;
            required.Add(name);
        }
        return new JsonObject { ["type"] = "object", ["properties"] = props, ["required"] = required, ["additionalProperties"] = false };
    }

    public static JsonObject Type(string type, bool nullable = false, string? description = null)
    {
        var schema = new JsonObject { ["type"] = nullable ? new JsonArray(type, "null") : type };
        if (description is not null)
        {
            schema["description"] = description;
        }
        return schema;
    }

    public static JsonObject Enum(IEnumerable<string> values, bool nullable = false, string? description = null)
    {
        var schema = Type("string", nullable, description);
        var options = new JsonArray([.. values.Select(v => (JsonNode)v)]);
        if (nullable)
        {
            options.Add(null);
        }
        schema["enum"] = options;
        return schema;
    }

    public static JsonObject Array(JsonObject items, bool nullable = false, string? description = null)
    {
        var schema = Type("array", nullable, description);
        schema["items"] = items;
        return schema;
    }

    /// <summary>
    /// The answer as JSON: the whole text, or the object inside a Markdown code fence that models without enforced
    /// output sometimes add. Null when it isn't JSON.
    /// </summary>
    public static JsonNode? Parse(string text)
    {
        var trimmed = text.Trim();
        if (TryParse(trimmed) is { } whole)
        {
            return whole;
        }
        var fence = trimmed.IndexOf("```", StringComparison.Ordinal);
        if (fence >= 0)
        {
            var start = trimmed.IndexOf('\n', fence);
            var end = trimmed.IndexOf("```", fence + 3, StringComparison.Ordinal);
            if (start > 0 && end > start && TryParse(trimmed[(start + 1)..end].Trim()) is { } fenced)
            {
                return fenced;
            }
        }
        var open = trimmed.IndexOf('{');
        var close = trimmed.LastIndexOf('}');
        return open >= 0 && close > open ? TryParse(trimmed[open..(close + 1)]) : null;
    }

    private static JsonNode? TryParse(string text)
    {
        try
        {
            return JsonNode.Parse(text);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    /// <summary>Checks the subset of JSON Schema AI steps use. Returns the problems, at most ten.</summary>
    public static List<string> Validate(JsonNode? value, JsonObject schema)
    {
        var errors = new List<string>();
        Check(value, schema, "", errors);
        return errors;
    }

    private static void Check(JsonNode? value, JsonObject schema, string path, List<string> errors)
    {
        if (errors.Count >= MaxErrors)
        {
            return;
        }
        var where = path.Length == 0 ? "The answer" : path;
        var types = schema["type"] switch
        {
            JsonValue v => [v.GetValue<string>()],
            JsonArray a => a.Select(t => t!.GetValue<string>()).ToList(),
            _ => new List<string>(),
        };
        if (value is null)
        {
            if (types.Count > 0 && !types.Contains("null"))
            {
                errors.Add($"{where} is null, but must be {string.Join(" or ", types)}.");
            }
            return;
        }
        var kind = value.GetValueKind();
        var actual = kind switch
        {
            JsonValueKind.Object => "object",
            JsonValueKind.Array => "array",
            JsonValueKind.String => "string",
            JsonValueKind.True or JsonValueKind.False => "boolean",
            JsonValueKind.Number => value.AsValue().TryGetValue<double>(out var d) && d == Math.Floor(d) ? "integer" : "number",
            _ => "null",
        };
        if (types.Count > 0 && !types.Contains(actual) && !(actual == "integer" && types.Contains("number")))
        {
            errors.Add($"{where} is {(actual == "integer" ? "number" : actual)}, but must be {string.Join(" or ", types.Where(t => t != "null"))}.");
            return;
        }
        if (schema["enum"] is JsonArray options && !options.Any(o => JsonNode.DeepEquals(o, value)))
        {
            errors.Add($"{where} is “{Short(value)}”, which isn't one of the allowed values.");
        }
        switch (value)
        {
            case JsonObject obj when schema["properties"] is JsonObject properties:
                foreach (var name in (schema["required"] as JsonArray ?? []).Select(n => n!.GetValue<string>()))
                {
                    if (!obj.ContainsKey(name))
                    {
                        errors.Add($"{Join(path, name)} is missing.");
                    }
                }
                foreach (var (name, child) in obj)
                {
                    if (properties[name] is JsonObject childSchema)
                    {
                        Check(child, childSchema, Join(path, name), errors);
                    }
                    else if (schema["additionalProperties"] is JsonValue extra && extra.GetValueKind() == JsonValueKind.False)
                    {
                        errors.Add($"{Join(path, name)} isn't expected.");
                    }
                }
                break;
            case JsonArray array when schema["items"] is JsonObject items:
                for (var i = 0; i < array.Count; i++)
                {
                    Check(array[i], items, $"{(path.Length == 0 ? "answer" : path)}[{i}]", errors);
                }
                break;
        }
    }

    private static string Join(string path, string name) => path.Length == 0 ? name : $"{path}.{name}";

    private static string Short(JsonNode value)
    {
        var text = value.GetValueKind() == JsonValueKind.String ? value.GetValue<string>() : value.ToJsonString();
        return text.Length > 60 ? text[..60] + "…" : text;
    }
}
