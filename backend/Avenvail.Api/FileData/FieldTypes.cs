using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Avenvail.Plugins.Workflows;

namespace Avenvail.Api.FileData;

/// <summary>Field types and how values of each are checked and normalized.</summary>
public static partial class FieldTypes
{
    public const string Text = "text";
    public const string LongText = "long-text";
    public const string Number = "number";
    public const string Date = "date";
    public const string Boolean = "boolean";
    public const string Choice = "choice";
    public const string List = "list";
    public const string Link = "link";

    public static readonly string[] All = [Text, LongText, Number, Date, Boolean, Choice, List, Link];

    /// <summary>Types whose values search can match by word. Keep in step with the search index's SQL.</summary>
    public static readonly string[] Indexable = [Text, LongText, Choice, List, Link];

    public static bool SearchableByDefault(string type) => type != Link;

    public const int MaxKeyLength = 40;
    public const int MaxLabelLength = 100;
    public const int MaxTextLength = 1000;
    public const int MaxLongTextLength = 20_000;
    public const int MaxLinkLength = 2048;
    public const int MaxListItems = 50;
    public const int MaxListItemLength = 200;
    public const int MaxChoices = 50;
    public const int MaxChoiceLength = 100;

    [GeneratedRegex("^[a-z0-9][a-z0-9_-]{0,39}$")]
    public static partial Regex KeyPattern();

    public static string KeyFrom(string label)
    {
        var slug = SlugPattern().Replace(label.Trim().ToLowerInvariant(), "-").Trim('-');
        slug = slug.Length > MaxKeyLength ? slug[..MaxKeyLength].TrimEnd('-') : slug;
        return slug.Length == 0 ? "field" : IsReserved(slug) ? slug + "-field" : slug;
    }

    /// <summary>Keys the search syntax uses itself, such as <c>tag</c>, which fields can't take.</summary>
    public static bool IsReserved(string key) => SearchProperties.Reserved.Contains(key);

    [GeneratedRegex("[^a-z0-9_]+")]
    private static partial Regex SlugPattern();

    /// <summary>
    /// The value in its stored form for a field of <paramref name="type"/>, or null with a reason when it doesn't fit.
    /// Text that reads as the type is accepted (a number in a string, "yes" for a yes/no field), so values from other
    /// fields, templates and models convert.
    /// </summary>
    public static JsonNode? Normalize(string type, IReadOnlyList<string> choices, JsonNode value, out string? error, TimeZoneInfo? calendarZone = null)
    {
        error = null;
        var text = AsText(value);
        switch (type)
        {
            case Text or LongText:
                if (text is null)
                {
                    error = "must be text";
                    return null;
                }
                var max = type == Text ? MaxTextLength : MaxLongTextLength;
                if (text.Length > max)
                {
                    error = $"can be at most {max} characters";
                    return null;
                }
                return text;
            case Number:
                if (value is JsonValue v && v.GetValueKind() == JsonValueKind.Number && double.IsFinite(v.GetValue<double>()))
                {
                    return v.GetValue<double>();
                }
                if (value is JsonValue sv && sv.TryGetValue<string>(out var s)
                    && double.TryParse(s.Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out var n) && double.IsFinite(n))
                {
                    return n;
                }
                error = "must be a number";
                return null;
            case Date:
                if (calendarZone is not null && text is not null && WorkflowDate.TryParse(text, out var date))
                {
                    return date.Day(calendarZone).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
                }
                if (text is not null && DateOnly.TryParseExact(text.Trim(), "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var d))
                {
                    return d.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
                }
                if (text is not null && DateTimeOffset.TryParse(text.Trim(), CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var dt))
                {
                    return DateOnly.FromDateTime(dt.DateTime).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
                }
                error = "must be a date, such as 2026-12-01";
                return null;
            case Boolean:
                if (value is JsonValue b && b.GetValueKind() is JsonValueKind.True or JsonValueKind.False)
                {
                    return b.GetValue<bool>();
                }
                switch (text?.Trim().ToLowerInvariant())
                {
                    case "true" or "yes" or "1":
                        return true;
                    case "false" or "no" or "0":
                        return false;
                }
                error = "must be yes or no";
                return null;
            case Choice:
                var choice = text is null ? null : choices.FirstOrDefault(c => string.Equals(c, text.Trim(), StringComparison.OrdinalIgnoreCase));
                if (choice is null)
                {
                    error = choices.Count == 0 ? "has no choices yet" : $"must be one of: {string.Join(", ", choices)}";
                    return null;
                }
                return choice;
            case List:
                var items = value is JsonArray a ? a.Select(AsText).ToList() : [text];
                if (items.Any(i => i is null))
                {
                    error = "must be a list of text";
                    return null;
                }
                var clean = items.Select(i => i!.Trim()).Where(i => i.Length > 0).DistinctBy(i => i.ToLowerInvariant()).ToList();
                if (clean.Count > MaxListItems || clean.Any(i => i.Length > MaxListItemLength))
                {
                    error = $"can have at most {MaxListItems} items of at most {MaxListItemLength} characters";
                    return null;
                }
                return new JsonArray([.. clean.Select(i => (JsonNode)i)]);
            case Link:
                if (text is not null && text.Trim().Length <= MaxLinkLength
                    && Uri.TryCreate(text.Trim(), UriKind.Absolute, out var uri) && uri.Scheme is "http" or "https")
                {
                    return uri.ToString();
                }
                error = "must be a web address starting with http:// or https://";
                return null;
        }
        error = "has an unknown type";
        return null;
    }

    private static string? AsText(JsonNode? value) => value switch
    {
        JsonValue v when v.TryGetValue<string>(out var s) => s,
        JsonValue v when v.GetValueKind() == JsonValueKind.Number => v.GetValue<double>().ToString(CultureInfo.InvariantCulture),
        JsonValue v when v.GetValueKind() is JsonValueKind.True or JsonValueKind.False => v.GetValue<bool>() ? "true" : "false",
        JsonArray a when a.All(i => i is JsonValue iv && iv.TryGetValue<string>(out _)) => string.Join(", ", a.Select(i => i!.GetValue<string>())),
        _ => null,
    };

    public static bool IsEmpty(JsonNode? value) => value switch
    {
        null => true,
        JsonValue v when v.TryGetValue<string>(out var s) => s.Length == 0,
        JsonArray a => a.Count == 0,
        _ => false,
    };

    public static IReadOnlyList<string> Choices(string? options) =>
        options is null ? [] : JsonSerializer.Deserialize<List<string>>(options) ?? [];

    /// <summary>Fills the columns used to filter on a stored value.</summary>
    public static void Index(FileField row, string type, JsonNode value)
    {
        row.Value = value.ToJsonString();
        row.FilterText = null;
        row.NumberValue = null;
        row.DateValue = null;
        switch (type)
        {
            case Number:
                row.NumberValue = value.GetValue<double>();
                break;
            case Date:
                row.DateValue = DateTime.SpecifyKind(DateOnly.ParseExact(value.GetValue<string>(), "yyyy-MM-dd", CultureInfo.InvariantCulture).ToDateTime(TimeOnly.MinValue), DateTimeKind.Utc);
                break;
            case Boolean:
                row.FilterText = value.GetValue<bool>() ? "true" : "false";
                break;
            case List:
                row.FilterText = "\n" + string.Join("\n", value.AsArray().Select(i => i!.GetValue<string>().ToLowerInvariant())) + "\n";
                break;
            default:
                var text = value.GetValue<string>().ToLowerInvariant();
                row.FilterText = text.Length > 500 ? text[..500] : text;
                break;
        }
    }
}
