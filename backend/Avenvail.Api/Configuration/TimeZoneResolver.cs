using System.Collections.Frozen;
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
    // Windows enumerates Windows IDs. Use the same IANA names on every host, limited to installed rules.
    private static readonly FrozenDictionary<string, TimeZoneInfo> Zones = TZConvert.KnownIanaTimeZoneNames
        .Where(id => id.Contains('/') && !id.StartsWith("Etc/", StringComparison.Ordinal))
        .Append("UTC")
        .Select(id => TimeZoneInfo.TryFindSystemTimeZoneById(id, out var zone) ? zone : null)
        .OfType<TimeZoneInfo>()
        .ToFrozenDictionary(zone => zone.Id, StringComparer.Ordinal);

    private static readonly ResolvedTimeZone Fallback = new(TimeZoneInfo.Utc, "fallback");

    public static IReadOnlyList<TimeZoneInfo> Supported { get; } = Zones.Values.OrderBy(z => z.Id, StringComparer.Ordinal).ToArray();

    public static bool IsSupported(string id) => Zones.ContainsKey(id);

    // Previously published revisions can contain system aliases that are no longer offered for new settings.
    public static TimeZoneInfo FromSnapshot(string id) =>
        TimeZoneInfo.TryFindSystemTimeZoneById(id, out var zone) ? zone : TimeZoneInfo.Utc;

    public ResolvedTimeZone Server { get; } = options.Value.DefaultTimeZone is { Length: > 0 } id
        ? new(Zones[id], "server") : Fallback;

    public ResolvedTimeZone ForAccount(string? accountZone) =>
        accountZone is not null && Zones.TryGetValue(accountZone, out var zone) ? new(zone, "account") : Server;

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
