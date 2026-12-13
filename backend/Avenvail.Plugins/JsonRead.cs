using System.Text.Json.Nodes;

namespace Avenvail.Plugins;

/// <summary>
/// Reads values out of JSON a service sent without trusting its shape: a property of something that isn't an object, or a
/// value of another type than asked for, reads as null instead of throwing.
/// </summary>
public static class JsonRead
{
    /// <summary>The property when <paramref name="node"/> is an object, otherwise null.</summary>
    public static JsonNode? Get(this JsonNode? node, string name) => node is JsonObject json ? json[name] : null;

    public static string? String(JsonNode? node) => node is JsonValue value && value.TryGetValue<string>(out var text) ? text : null;

    public static bool? Bool(JsonNode? node) => node is JsonValue value && value.TryGetValue<bool>(out var flag) ? flag : null;

    public static int? Int(JsonNode? node) => Long(node) is { } number && number is >= int.MinValue and <= int.MaxValue ? (int)number : null;

    public static long? Long(JsonNode? node) =>
        node is not JsonValue value ? null
        : value.TryGetValue<long>(out var number) ? number
        : value.TryGetValue<double>(out var real) && double.IsFinite(real) && real == Math.Floor(real) && Math.Abs(real) < 9e15 ? (long)real
        : null;

    /// <summary>Whether a service's error code is safe to build Avenvail's own code from: lowercase letters, digits and underscores.</summary>
    public static bool IsCode(string code) => code.Length is > 0 and <= 64 && code.All(c => c is (>= 'a' and <= 'z') or (>= '0' and <= '9') or '_');

    /// <summary>An ISO 8601 time, in UTC.</summary>
    public static DateTime? DateTime(JsonNode? node) =>
        String(node) is { } text && DateTimeOffset.TryParse(text, System.Globalization.CultureInfo.InvariantCulture,
            System.Globalization.DateTimeStyles.AssumeUniversal, out var at) ? at.UtcDateTime : null;

    public static double? Double(JsonNode? node) => node is JsonValue value && value.TryGetValue<double>(out var number) && double.IsFinite(number) ? number : null;
}
