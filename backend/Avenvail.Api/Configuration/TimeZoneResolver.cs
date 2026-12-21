using System.Text.Json.Nodes;
using Microsoft.Extensions.Options;
using TimeZoneConverter;
using Avenvail.Api.Workflows;

namespace Avenvail.Api.Configuration;

public sealed record ResolvedTimeZone(TimeZoneInfo Zone, string Source)
{
    public string Id => Zone.Id;
}

public sealed class TimeZoneResolver(IOptions<AvenvailOptions> options)
{
    // Offer regional names and UTC in the picker. Existing settings may use other installed IANA names.
    public static IReadOnlyList<TimeZoneInfo> PickerZones { get; } = TZConvert.KnownIanaTimeZoneNames
        .Where(id => id.Contains('/') && !id.StartsWith("Etc/", StringComparison.Ordinal))
        .Append("UTC")
        .Select(FindIana)
        .OfType<TimeZoneInfo>()
        .OrderBy(zone => zone.Id, StringComparer.Ordinal)
        .ToArray();

    private static readonly ResolvedTimeZone Fallback = new(TimeZoneInfo.Utc, "fallback");

    public static bool IsSupported(string id) => FindIana(id) is not null;

    private static TimeZoneInfo? FindIana(string? id)
    {
        // On Unix the system lookup also recognizes local files and alternate zoneinfo trees.
        if (id is null or "" or "localtime" or "posixrules" || id.StartsWith("right/", StringComparison.Ordinal)
            || id.StartsWith("posix/", StringComparison.Ordinal) || id.Contains('.') || id.Contains("//", StringComparison.Ordinal))
        {
            return null;
        }
        return TimeZoneInfo.TryFindSystemTimeZoneById(id, out var zone) && zone.HasIanaId ? zone : null;
    }

    // Previously published revisions can contain system aliases that are no longer offered for new settings.
    public static TimeZoneInfo FromSnapshot(string id) =>
        TimeZoneInfo.TryFindSystemTimeZoneById(id, out var zone) ? zone : TimeZoneInfo.Utc;

    public ResolvedTimeZone Server { get; } = FindIana(options.Value.DefaultTimeZone) is { } zone
        ? new(zone, "server") : Fallback;

    public ResolvedTimeZone ForAccount(string? accountZone) =>
        FindIana(accountZone) is { } zone ? new(zone, "account") : Server;

    public ResolvedTimeZone Resolve(WorkflowDefinition definition, string? accountZone) =>
        definition.Options.TimeZone is { Length: > 0 } id ? new(FromSnapshot(id), "workflow")
            : definition.Version == 1 ? Fallback : ForAccount(accountZone);

    public ResolvedTimeZone ForSchedule(WorkflowDefinition definition, string? accountZone)
    {
        var setting = definition.Trigger.Settings["timeZone"];
        var id = setting is JsonValue value && value.TryGetValue<string>(out var name) ? name : null;
        return ScheduleZone(id, definition.Version == 1 ? Fallback : Resolve(definition, accountZone));
    }

    internal static ResolvedTimeZone ScheduleZone(string? id, ResolvedTimeZone? inherited = null) =>
        id is { Length: > 0 } ? new(FromSnapshot(id), "schedule") : inherited ?? Fallback;
}
