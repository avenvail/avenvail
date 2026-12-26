using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using System.Xml;
using Microsoft.EntityFrameworkCore;
using Avenvail.Api.Data;
using Avenvail.Api.FileData;
using Avenvail.Api.Files;
using Avenvail.Plugins.Workflows;

namespace Avenvail.Api.Workflows;

/// <summary>A value looked up in a run: missing, null, or a value. Missing and null are never the same.</summary>
public readonly record struct Lookup(bool Found, JsonNode? Value)
{
    public static readonly Lookup Missing = new(false, null);

    public bool IsNull => Found && Value is null;
}

public static class JsonIds
{
    public static Guid? Read(JsonNode? node) => node switch
    {
        JsonValue v when v.TryGetValue<Guid>(out var g) => g,
        JsonValue v when v.TryGetValue<string>(out var s) && Guid.TryParse(s, out var g) => g,
        _ => null,
    };
}

public static class FileValues
{
    /// <summary>The file as workflows see it, or null when it isn't an active file of the owner.</summary>
    public static async Task<JsonObject?> LoadAsync(AvenvailDbContext db, Guid fileId, Guid ownerId, CancellationToken ct)
    {
        var file = await db.Files.AsNoTracking()
            .Where(f => f.Id == fileId && f.OwnerId == ownerId && f.State == FileState.Active)
            .Select(f => new { f.Id, f.DisplayName, f.OriginalName, f.MimeType, f.Size, f.CreatedAt, f.TakenAt, f.Width, f.Height, f.FolderId, f.Revision })
            .SingleOrDefaultAsync(ct);
        if (file is null)
        {
            return null;
        }
        var tags = await db.FileTags.AsNoTracking().Where(t => t.FileId == fileId)
            .OrderBy(t => t.Tag.NormalizedName)
            .Select(t => new TagValue(t.TagId, t.Tag.Name))
            .ToListAsync(ct);
        var folder = file.FolderId is { } folderId ? await FolderAsync(db, folderId, ct) : null;
        var email = await db.FileEmails.AsNoTracking().SingleOrDefaultAsync(e => e.FileId == fileId && e.OwnerId == ownerId, ct);
        var value = new WorkflowFile(
            file.Id,
            file.DisplayName,
            file.OriginalName,
            Path.GetExtension(file.DisplayName).TrimStart('.').ToLowerInvariant(),
            file.MimeType,
            FileCategories.Of(file.MimeType),
            file.Size,
            file.CreatedAt,
            file.TakenAt,
            file.Width,
            file.Height,
            folder,
            tags,
            file.Revision,
            (await FieldStore.ValuesAsync(db, fileId, ct)).ToDictionary(f => f.Key, f => FieldValueNodes.ToElement(f.Value)),
            await Attachments.ValuesAsync(db, fileId, ct),
            email?.ToValue());
        return (JsonObject)JsonSerializer.SerializeToNode(value, WorkflowJson.Options)!;
    }

    public static async Task<FolderValue?> FolderAsync(AvenvailDbContext db, Guid folderId, CancellationToken ct)
    {
        var names = new List<string>();
        Guid? current = folderId;
        FolderValue? result = null;
        for (var i = 0; current is { } id && i < 64; i++)
        {
            var f = await db.Folders.AsNoTracking().Where(x => x.Id == id).Select(x => new { x.Name, x.ParentId }).SingleOrDefaultAsync(ct);
            if (f is null)
            {
                break;
            }
            names.Insert(0, f.Name);
            if (i == 0)
            {
                result = new FolderValue(id, f.Name, "");
            }
            current = f.ParentId;
        }
        return result is null ? null : result with { Path = string.Join('/', names) };
    }
}

/// <summary>Everything a step can read: trigger, subject, ancestor outputs, run and owner.</summary>
public sealed partial class RunValues(JsonObject root, int definitionVersion = 1)
{
    public const int MaxPathDepth = 12;

    public JsonObject Root { get; } = root;
    public int DefinitionVersion { get; } = definitionVersion;

    public Lookup Get(string path)
    {
        if (!PathPattern().IsMatch(path))
        {
            return Lookup.Missing;
        }
        JsonNode? node = Root;
        foreach (var segment in path.Split('.'))
        {
            switch (node)
            {
                case JsonObject o when o.TryGetPropertyValue(segment, out var next):
                    node = next;
                    break;
                case JsonArray a when int.TryParse(segment, NumberStyles.None, CultureInfo.InvariantCulture, out var i) && i < a.Count:
                    node = a[i];
                    break;
                default:
                    return Lookup.Missing;
            }
        }
        return new Lookup(true, node);
    }

    [GeneratedRegex("^(trigger|subject|run|owner|steps\\.[a-z0-9][a-z0-9-]*)(\\.[A-Za-z0-9_-]+){0,12}$")]
    public static partial Regex PathPattern();
}

/// <summary>Logic-free templates: <c>{{ path | filter: arg }}</c>.</summary>
public static partial class Templates
{
    public const int MaxOutput = 4096;
    public static readonly string[] Filters = ["date", "lower", "upper", "slug", "truncate", "replace", "default", "optional", "size", "join", "json", "add"];

    public sealed record Placeholder(string Path, IReadOnlyList<(string Name, IReadOnlyList<string> Args)> Filters);

    /// <summary>The placeholders, or null and an error message when the template doesn't parse.</summary>
    public static IReadOnlyList<Placeholder>? Parse(string template, out string? error)
    {
        error = null;
        var result = new List<Placeholder>();
        foreach (Match m in PlaceholderPattern().Matches(template))
        {
            var parts = SplitPipes(m.Groups[1].Value);
            var path = parts[0].Trim();
            if (!RunValues.PathPattern().IsMatch(path))
            {
                error = $"'{path}' isn't a value path.";
                return null;
            }
            var filters = new List<(string, IReadOnlyList<string>)>();
            foreach (var f in parts.Skip(1))
            {
                var colon = f.IndexOf(':');
                var name = (colon < 0 ? f : f[..colon]).Trim();
                if (!Filters.Contains(name))
                {
                    error = $"Unknown filter '{name}'.";
                    return null;
                }
                var args = new List<string>();
                if (colon >= 0)
                {
                    foreach (Match a in ArgPattern().Matches(f[(colon + 1)..]))
                    {
                        args.Add(a.Groups["s"].Success ? a.Groups["s"].Value : a.Groups["d"].Success ? a.Groups["d"].Value : a.Groups["n"].Value);
                    }
                }
                if (name == "add" && AddError(args, colon < 0 ? "" : f[(colon + 1)..]) is { } addError)
                {
                    error = addError;
                    return null;
                }
                filters.Add((name, args));
            }
            result.Add(new Placeholder(path, filters));
        }
        var stripped = PlaceholderPattern().Replace(template, "");
        if (stripped.Contains("{{", StringComparison.Ordinal) || stripped.Contains("}}", StringComparison.Ordinal))
        {
            error = "A placeholder isn't closed.";
            return null;
        }
        return result;
    }

    public static string Render(string template, RunValues values, TimeZoneInfo zone)
    {
        if (Parse(template, out var error) is null)
        {
            throw new NodeException("template_invalid", error!);
        }
        var output = PlaceholderPattern().Replace(template, m =>
        {
            var parts = SplitPipes(m.Groups[1].Value);
            var path = parts[0].Trim();
            var lookup = values.Get(path);
            var lenient = false;
            foreach (var f in parts.Skip(1))
            {
                var colon = f.IndexOf(':');
                var name = (colon < 0 ? f : f[..colon]).Trim();
                var args = colon < 0 ? [] : ArgPattern().Matches(f[(colon + 1)..])
                    .Select(a => a.Groups["s"].Success ? a.Groups["s"].Value : a.Groups["d"].Success ? a.Groups["d"].Value : a.Groups["n"].Value).ToList();
                if (name == "default")
                {
                    if (!lookup.Found || lookup.Value is null)
                    {
                        lookup = new Lookup(true, JsonValue.Create(args.FirstOrDefault() ?? ""));
                    }
                    lenient = true;
                    continue;
                }
                if (name == "optional")
                {
                    if (!lookup.Found || lookup.Value is null)
                    {
                        lookup = new Lookup(true, JsonValue.Create(""));
                    }
                    lenient = true;
                    continue;
                }
                if (!lookup.Found || lookup.Value is null)
                {
                    break;
                }
                lookup = new Lookup(true, Apply(name, args, lookup.Value, zone, values.DefinitionVersion));
            }
            if (!lookup.Found || lookup.Value is null)
            {
                if (lenient)
                {
                    return "";
                }
                throw new NodeException("input_missing", $"The template needs '{path}', which has no value in this run. Add '| default' or '| optional' to allow that.");
            }
            return Text(lookup.Value);
        });
        if (output.Length > MaxOutput)
        {
            throw new NodeException("template_too_long", $"The rendered text is longer than {MaxOutput} characters.");
        }
        return output;
    }

    /// <summary>Writes values for the <c>json</c> filter: valid JSON, with only what JSON requires escaped, so names stay readable.</summary>
    private static readonly JsonSerializerOptions JsonLiteral = new() { Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    private static readonly string[] AddUnits = ["days", "weeks", "months", "years"];

    private static string? AddError(List<string> args, string text) =>
        ArgPattern().Replace(text, "").Any(c => c != ',' && !char.IsWhiteSpace(c))
            ? "Put the unit in quotes, such as add: -1, 'months'."
            : args.Count is < 1 or > 2 || !int.TryParse(args[0], NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var n) || n is < -10_000 or > 10_000
                ? "'add' takes a whole number, such as add: -30 or add: 1, 'years'."
                : args.Count == 2 && !AddUnits.Contains(args[1])
                    ? $"'add' counts days, weeks, months or years, not '{args[1]}'."
                    : null;

    /// <summary>
    /// Moves a date by whole days, weeks, months or years. A date without a time stays a date, so it can't shift a day
    /// across time zones; a date and time keeps its offset, or stays without one. Months and years end on the month's last day when needed.
    /// </summary>
    private static string Add(string s, List<string> args)
    {
        var n = int.Parse(args[0], NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture);
        var unit = args.ElementAtOrDefault(1) ?? "days";
        s = s.Trim();
        if (!WorkflowDate.IsIso(s))
        {
            throw new NodeException("template_value_invalid", $"'{s}' isn't a date.");
        }
        if (DateOnly.TryParseExact(s, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var day))
        {
            return Move(day.ToDateTime(TimeOnly.MinValue), n, unit).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
        }
        if (DateTime.TryParse(s, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var local) && local.Kind == DateTimeKind.Unspecified)
        {
            return Move(local, n, unit).ToString("yyyy-MM-dd'T'HH:mm:ss", CultureInfo.InvariantCulture);
        }
        if (DateTimeOffset.TryParse(s, CultureInfo.InvariantCulture, DateTimeStyles.None, out var at))
        {
            var moved = Move(at.DateTime, n, unit);
            try
            {
                return new DateTimeOffset(moved, at.Offset).ToString("yyyy-MM-dd'T'HH:mm:sszzz", CultureInfo.InvariantCulture);
            }
            catch (ArgumentOutOfRangeException)
            {
                throw new NodeException("template_value_invalid", "The date moves outside the years 1 to 9999.");
            }
        }
        throw new NodeException("template_value_invalid", $"'{s}' isn't a date.");
    }

    private static DateTime Move(DateTime value, int n, string unit)
    {
        try
        {
            return unit switch
            {
                "weeks" => value.AddDays(7.0 * n),
                "months" => value.AddMonths(n),
                "years" => value.AddYears(n),
                _ => value.AddDays(n),
            };
        }
        catch (ArgumentOutOfRangeException)
        {
            throw new NodeException("template_value_invalid", "The date moves outside the years 1 to 9999.");
        }
    }

    private static JsonNode Apply(string name, List<string> args, JsonNode value, TimeZoneInfo zone, int definitionVersion)
    {
        if (name == "json")
        {
            return value.ToJsonString(JsonLiteral);
        }
        var s = Text(value);
        return name switch
        {
            "lower" => s.ToLowerInvariant(),
            "upper" => s.ToUpperInvariant(),
            "slug" => Slug(s),
            "truncate" => int.TryParse(args.FirstOrDefault(), NumberStyles.None, CultureInfo.InvariantCulture, out var n) && s.Length > n ? s[..n] : s,
            "replace" => args.Count >= 1 && args[0].Length > 0 ? s.Replace(args[0], args.ElementAtOrDefault(1) ?? "", StringComparison.Ordinal) : s,
            "date" when s.Length == 0 => s,
            "date" when DateOnly.TryParseExact(s.Trim(), "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var day) =>
                day.ToDateTime(TimeOnly.MinValue).ToString(args.FirstOrDefault() ?? "yyyy-MM-dd", CultureInfo.InvariantCulture),
            "date" when definitionVersion >= 2 && WorkflowDate.TryParse(s, out var date) && date.Value.Kind == DateTimeKind.Unspecified =>
                date.Value.ToString(args.FirstOrDefault() ?? "yyyy-MM-dd", CultureInfo.InvariantCulture),
            "date" => DateTimeOffset.TryParse(s, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var d)
                ? TimeZoneInfo.ConvertTime(d, zone).ToString(args.FirstOrDefault() ?? "yyyy-MM-dd", CultureInfo.InvariantCulture)
                : throw new NodeException("template_value_invalid", $"'{s}' isn't a date."),
            "size" => value is JsonValue v && v.TryGetValue<double>(out var bytes) ? Size(bytes) : s,
            "add" when s.Length == 0 => s,
            "add" => Add(s, args),
            "join" => value is JsonArray a ? string.Join(args.FirstOrDefault() ?? ", ", a.Select(i => i is null ? "" : Text(i))) : s,
            _ => s,
        };
    }

    public static string Text(JsonNode value) => value switch
    {
        JsonValue v when v.TryGetValue<string>(out var str) => str,
        JsonValue v when v.GetValueKind() is JsonValueKind.True or JsonValueKind.False => v.GetValue<bool>() ? "true" : "false",
        JsonValue v when v.TryGetValue<double>(out var d) => d.ToString(CultureInfo.InvariantCulture),
        JsonObject o when o["name"] is JsonValue name && name.TryGetValue<string>(out var n) => n,
        JsonArray a => string.Join(", ", a.Select(i => i is null ? "" : Text(i))),
        _ => value.ToJsonString(),
    };

    private static string Slug(string s)
    {
        var sb = new StringBuilder();
        foreach (var c in s.Normalize(NormalizationForm.FormD).ToLowerInvariant())
        {
            if (CharUnicodeInfo.GetUnicodeCategory(c) == UnicodeCategory.NonSpacingMark)
            {
                continue;
            }
            if (char.IsAsciiLetterOrDigit(c))
            {
                sb.Append(c);
            }
            else if (sb.Length > 0 && sb[^1] != '-')
            {
                sb.Append('-');
            }
        }
        return sb.ToString().Trim('-');
    }

    private static string Size(double bytes)
    {
        string[] units = ["B", "KB", "MB", "GB", "TB"];
        var i = 0;
        while (bytes >= 1024 && i < units.Length - 1)
        {
            bytes /= 1024;
            i++;
        }
        return i == 0 ? $"{bytes:0} B" : string.Create(CultureInfo.InvariantCulture, $"{bytes:0.#} {units[i]}");
    }

    private static List<string> SplitPipes(string inner)
    {
        var parts = new List<string>();
        var sb = new StringBuilder();
        char? quote = null;
        foreach (var c in inner)
        {
            if (quote is null && c is '\'' or '"')
            {
                quote = c;
            }
            else if (quote == c)
            {
                quote = null;
            }
            if (c == '|' && quote is null)
            {
                parts.Add(sb.ToString());
                sb.Clear();
                continue;
            }
            sb.Append(c);
        }
        parts.Add(sb.ToString());
        return parts;
    }

    [GeneratedRegex("\\{\\{(.*?)\\}\\}", RegexOptions.Singleline)]
    private static partial Regex PlaceholderPattern();

    [GeneratedRegex("'(?<s>[^']*)'|\"(?<d>[^\"]*)\"|(?<n>-?[0-9]+(\\.[0-9]+)?)")]
    private static partial Regex ArgPattern();
}

/// <summary>Checks setting values against their specs, for literals at publish and resolved values at run time.</summary>
public static class SettingsCheck
{
    public static bool IsBinding(JsonNode? node, out string? reference, out string? template)
    {
        reference = null;
        template = null;
        if (node is JsonObject { Count: 1 } o)
        {
            if (o["ref"] is JsonValue r && r.TryGetValue<string>(out var rs))
            {
                reference = rs;
                return true;
            }
            if (o["template"] is JsonValue t && t.TryGetValue<string>(out var ts))
            {
                template = ts;
                return true;
            }
        }
        return false;
    }

    /// <summary>
    /// Checks <paramref name="settings"/> against <paramref name="specs"/>. Bindings are passed to <paramref name="onBinding"/>;
    /// at run time there are none left, and resource values may carry more than their id.
    /// </summary>
    public static void Object(
        IReadOnlyList<SettingSpec> specs,
        JsonObject settings,
        string path,
        string? stepId,
        List<ValidationIssue> issues,
        Action<SettingSpec, string, JsonObject>? onBinding)
    {
        foreach (var (key, _) in settings)
        {
            if (!specs.Any(s => s.Name == key))
            {
                issues.Add(ValidationIssue.Error("unknown_setting", $"Unknown setting '{key}'.", stepId, $"{path}/{key}"));
            }
        }
        foreach (var spec in specs)
        {
            var p = $"{path}/{spec.Name}";
            if (!settings.TryGetPropertyValue(spec.Name, out var value))
            {
                if (spec.Required)
                {
                    issues.Add(ValidationIssue.Error("setting_required", $"{spec.Label ?? spec.Name} is required.", stepId, p));
                }
                continue;
            }
            Value(spec, value, p, stepId, issues, onBinding);
        }
    }

    public static void Value(SettingSpec spec, JsonNode? value, string path, string? stepId, List<ValidationIssue> issues, Action<SettingSpec, string, JsonObject>? onBinding)
    {
        if (IsBinding(value, out _, out var template))
        {
            if (onBinding is null)
            {
                issues.Add(ValidationIssue.Error("setting_invalid", "This setting wasn't resolved.", stepId, path));
            }
            else if (!spec.Bindable)
            {
                issues.Add(ValidationIssue.Error("setting_not_bindable", $"{spec.Label ?? spec.Name} only takes a fixed value.", stepId, path));
            }
            else if (template is not null && spec.Type is not (WorkflowType.String or WorkflowType.Text or WorkflowType.Any))
            {
                issues.Add(ValidationIssue.Error("template_not_string", "Templates are only for text settings.", stepId, path));
            }
            else
            {
                onBinding(spec, path, (JsonObject)value!);
            }
            return;
        }
        if (value is null)
        {
            if (!spec.Nullable)
            {
                issues.Add(ValidationIssue.Error("setting_null", $"{spec.Label ?? spec.Name} can't be empty.", stepId, path));
            }
            return;
        }
        var ok = spec.Type switch
        {
            WorkflowType.Any => true,
            WorkflowType.String => value is JsonValue v && v.TryGetValue<string>(out _),
            WorkflowType.Number => value is JsonValue v && v.GetValueKind() == JsonValueKind.Number,
            WorkflowType.Boolean => value is JsonValue v && v.GetValueKind() is JsonValueKind.True or JsonValueKind.False,
            WorkflowType.DateTime => value is JsonValue v && v.TryGetValue<string>(out var s) && DateTimeOffset.TryParse(s, CultureInfo.InvariantCulture, DateTimeStyles.None, out _),
            WorkflowType.Duration => value is JsonValue v && v.TryGetValue<string>(out var s) && Duration(s) is not null,
            WorkflowType.StringList => value is JsonArray a && a.All(i => i is JsonValue iv && iv.TryGetValue<string>(out _)),
            WorkflowType.List => value is JsonArray,
            WorkflowType.Object => value is JsonObject,
            WorkflowType.File or WorkflowType.Folder or WorkflowType.Tag or WorkflowType.Content or WorkflowType.Field
                or WorkflowType.Attachment or WorkflowType.WorkingAttachment or WorkflowType.Connection =>
                value is JsonObject o && o["id"] is JsonValue id && id.TryGetValue<string>(out var g) && Guid.TryParse(g, out _),
            WorkflowType.Text => value is JsonValue tv && tv.TryGetValue<string>(out _)
                || (onBinding is null && value is JsonObject to && to["type"] is JsonValue tt && tt.TryGetValue<string>(out var kind)
                    && kind is "attachment" or "working-attachment" or "file" && to["id"] is JsonValue tid && tid.TryGetValue<string>(out var tg) && Guid.TryParse(tg, out _)),
            _ => false,
        };
        if (!ok)
        {
            issues.Add(ValidationIssue.Error("setting_type_invalid", $"{spec.Label ?? spec.Name} must be {Describe(spec.Type)}.", stepId, path));
            return;
        }
        switch (spec.Type)
        {
            case WorkflowType.String:
                var str = value.GetValue<string>();
                if (spec.Options is { } options && !options.Contains(str))
                {
                    issues.Add(ValidationIssue.Error("setting_option_invalid", $"{spec.Label ?? spec.Name} must be one of: {string.Join(", ", options)}.", stepId, path));
                }
                if (spec.Pattern is { } pattern && !Regex.IsMatch(str, pattern, RegexOptions.NonBacktracking, TimeSpan.FromMilliseconds(50)))
                {
                    issues.Add(ValidationIssue.Error("setting_pattern_invalid", $"{spec.Label ?? spec.Name} isn't in the expected form.", stepId, path));
                }
                if (spec.MaxLength is { } max && str.Length > max)
                {
                    issues.Add(ValidationIssue.Error("setting_too_long", $"{spec.Label ?? spec.Name} can be at most {max} characters.", stepId, path));
                }
                break;
            case WorkflowType.Number:
                if (spec.Integer && !value.AsValue().TryGetValue<int>(out _))
                {
                    issues.Add(ValidationIssue.Error("setting_type_invalid", $"{spec.Label ?? spec.Name} must be a whole number.", stepId, path));
                    break;
                }
                var n = JsonSerializer.Deserialize<double>(value);
                if ((spec.Min is { } min && n < min) || (spec.Max is { } mx && n > mx))
                {
                    issues.Add(ValidationIssue.Error("setting_out_of_range", $"{spec.Label ?? spec.Name} must be between {spec.Min} and {spec.Max}.", stepId, path));
                }
                break;
            case WorkflowType.StringList:
                if (spec.MaxLength is { } maxItems && value.AsArray().Count > maxItems)
                {
                    issues.Add(ValidationIssue.Error("setting_too_long", $"{spec.Label ?? spec.Name} can have at most {maxItems} items.", stepId, path));
                }
                break;
            case WorkflowType.List:
                var list = value.AsArray();
                if (spec.MaxLength is { } maxList && list.Count > maxList)
                {
                    issues.Add(ValidationIssue.Error("setting_too_long", $"{spec.Label ?? spec.Name} can have at most {maxList} items.", stepId, path));
                }
                for (var i = 0; i < list.Count; i++)
                {
                    if (spec.Fields is [{ Name: "item" } item])
                    {
                        Value(item, list[i], $"{path}/{i}", stepId, issues, onBinding);
                    }
                    else if (list[i] is JsonObject itemObject)
                    {
                        Object(spec.Fields ?? [], itemObject, $"{path}/{i}", stepId, issues, onBinding);
                    }
                    else
                    {
                        issues.Add(ValidationIssue.Error("setting_type_invalid", "Each item must be an object.", stepId, $"{path}/{i}"));
                    }
                }
                break;
            case WorkflowType.Object:
                Object(spec.Fields ?? [], value.AsObject(), path, stepId, issues, onBinding);
                break;
            case WorkflowType.Text when value is JsonValue:
                if (spec.MaxLength is { } maxText && value.GetValue<string>().Length > maxText)
                {
                    issues.Add(ValidationIssue.Error("setting_too_long", $"{spec.Label ?? spec.Name} can be at most {maxText} characters.", stepId, path));
                }
                break;
            case WorkflowType.Content or WorkflowType.Attachment or WorkflowType.WorkingAttachment when onBinding is not null:
                issues.Add(ValidationIssue.Error("content_not_bound", $"{spec.Label ?? spec.Name} takes content from the trigger or an earlier step.", stepId, path));
                break;
            case WorkflowType.File or WorkflowType.Folder or WorkflowType.Tag or WorkflowType.Field or WorkflowType.Connection when onBinding is not null:
                foreach (var (key, _) in value.AsObject())
                {
                    if (key != "id")
                    {
                        issues.Add(ValidationIssue.Error("unknown_setting", $"Unknown setting '{key}'.", stepId, $"{path}/{key}"));
                    }
                }
                break;
        }
    }

    public static TimeSpan? Duration(string iso)
    {
        if (!iso.StartsWith('P'))
        {
            return null;
        }
        try
        {
            return XmlConvert.ToTimeSpan(iso);
        }
        catch (FormatException)
        {
            return null;
        }
    }

    private static string Describe(WorkflowType type) => type switch
    {
        WorkflowType.String => "text",
        WorkflowType.Number => "a number",
        WorkflowType.Boolean => "true or false",
        WorkflowType.DateTime => "a date and time",
        WorkflowType.Duration => "an ISO 8601 duration, such as PT5M",
        WorkflowType.StringList => "a list of text",
        WorkflowType.List => "a list",
        WorkflowType.Object => "an object",
        WorkflowType.File => "a file",
        WorkflowType.Folder => "a folder",
        WorkflowType.Tag => "a tag",
        WorkflowType.Content => "content",
        WorkflowType.Field => "a field",
        WorkflowType.Text => "text, a text attachment or a text file",
        WorkflowType.Attachment => "an attachment",
        WorkflowType.WorkingAttachment => "a working attachment",
        WorkflowType.Connection => "a connection",
        _ => "a value",
    };
}

/// <summary>Resolves a step's settings against a run and turns them into the node's settings record.</summary>
public static class SettingsBinder
{
    public static JsonObject Resolve(IReadOnlyList<SettingSpec> specs, JsonObject settings, RunValues values, TimeZoneInfo zone)
    {
        var resolved = ResolveObject(specs, settings, values, zone, "");
        var issues = new List<ValidationIssue>();
        SettingsCheck.Object(specs, resolved, "", null, issues, null);
        if (issues.FirstOrDefault() is { } issue)
        {
            throw new NodeException(issue.Code switch
            {
                "setting_required" => "input_missing",
                "setting_null" => "input_null",
                _ => "input_invalid",
            }, $"{issue.Message} ({issue.Path})");
        }
        return resolved;
    }

    public static object Bind(Type settingsType, IReadOnlyList<SettingSpec> specs, JsonObject resolved)
    {
        var copy = (JsonObject)resolved.DeepClone();
        ConvertDurations(specs, copy);
        try
        {
            return copy.Deserialize(settingsType, WorkflowJson.Options) ?? throw new NodeException("input_invalid", "The settings are empty.");
        }
        catch (JsonException e)
        {
            throw new NodeException("input_invalid", $"The settings don't fit this node: {e.Message}");
        }
    }

    private static JsonObject ResolveObject(IReadOnlyList<SettingSpec> specs, JsonObject settings, RunValues values, TimeZoneInfo zone, string path)
    {
        var result = new JsonObject();
        foreach (var (key, value) in settings)
        {
            var spec = specs.FirstOrDefault(s => s.Name == key);
            if (spec is null)
            {
                result[key] = value?.DeepClone();
                continue;
            }
            var p = $"{path}/{key}";
            if (SettingsCheck.IsBinding(value, out var reference, out var template))
            {
                if (template is not null)
                {
                    result[key] = Templates.Render(template, values, zone);
                    continue;
                }
                var lookup = values.Get(reference!);
                if (!lookup.Found)
                {
                    if (spec.Required)
                    {
                        throw new NodeException("input_missing", $"'{reference}' has no value in this run, and {spec.Label ?? spec.Name} is required ({p}).");
                    }
                    continue;
                }
                if (lookup.Value is null)
                {
                    if (!spec.Nullable)
                    {
                        if (spec.Required)
                        {
                            throw new NodeException("input_null", $"'{reference}' is empty, and {spec.Label ?? spec.Name} can't be ({p}).");
                        }
                        continue;
                    }
                    result[key] = null;
                    continue;
                }
                result[key] = lookup.Value.DeepClone();
                continue;
            }
            result[key] = spec.Type switch
            {
                WorkflowType.Object when value is JsonObject o => ResolveObject(spec.Fields ?? [], o, values, zone, p),
                WorkflowType.List when value is JsonArray a => ResolveList(spec, a, values, zone, p),
                _ => value?.DeepClone(),
            };
        }
        return result;
    }

    private static JsonArray ResolveList(SettingSpec spec, JsonArray items, RunValues values, TimeZoneInfo zone, string path)
    {
        var result = new JsonArray();
        for (var i = 0; i < items.Count; i++)
        {
            if (spec.Fields is [{ Name: "item" } item])
            {
                var wrapped = ResolveObject([item], new JsonObject { ["item"] = items[i]?.DeepClone() }, values, zone, $"{path}/{i}");
                result.Add(wrapped["item"]?.DeepClone());
            }
            else
            {
                result.Add(items[i] is JsonObject o ? ResolveObject(spec.Fields ?? [], o, values, zone, $"{path}/{i}") : items[i]?.DeepClone());
            }
        }
        return result;
    }

    private static void ConvertDurations(IReadOnlyList<SettingSpec> specs, JsonObject settings)
    {
        foreach (var spec in specs)
        {
            if (!settings.TryGetPropertyValue(spec.Name, out var value) || value is null)
            {
                continue;
            }
            switch (spec.Type)
            {
                case WorkflowType.Duration when value is JsonValue v && v.TryGetValue<string>(out var iso) && SettingsCheck.Duration(iso) is { } d:
                    settings[spec.Name] = d.ToString("c", CultureInfo.InvariantCulture);
                    break;
                case WorkflowType.Object when value is JsonObject o:
                    ConvertDurations(spec.Fields ?? [], o);
                    break;
                case WorkflowType.List when value is JsonArray a && spec.Fields is not [{ Name: "item" }]:
                    foreach (var item in a.OfType<JsonObject>())
                    {
                        ConvertDurations(spec.Fields ?? [], item);
                    }
                    break;
            }
        }
    }
}
