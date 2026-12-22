using System.Globalization;
using System.Text.RegularExpressions;

namespace Avenvail.Plugins.Workflows;

/// <summary>A calendar date or wall time (unspecified), or an instant (UTC). Keep the distinction until an operation needs a day or instant.</summary>
public readonly partial record struct WorkflowDate(DateTime Value, bool IsDate)
{
    [GeneratedRegex("^[0-9]{4}-[0-9]{2}-[0-9]{2}(T[0-9]{2}:[0-9]{2}(:[0-9]{2}(\\.[0-9]{1,7})?)?(Z|[+-][0-9]{2}:[0-9]{2})?)?$")]
    private static partial Regex IsoDatePattern();

    public static bool IsIso(string text) => IsoDatePattern().IsMatch(text);

    public static bool TryParse(string text, out WorkflowDate date)
    {
        text = text.Trim();
        if (IsIso(text) && DateTime.TryParse(text, CultureInfo.InvariantCulture, DateTimeStyles.AdjustToUniversal, out var value))
        {
            date = new(value, text.Length == 10);
            return true;
        }
        date = default;
        return false;
    }

    public DateOnly Day(TimeZoneInfo zone) =>
        DateOnly.FromDateTime(Value.Kind == DateTimeKind.Utc ? TimeZoneInfo.ConvertTimeFromUtc(Value, zone) : Value);

    public int CompareTo(WorkflowDate other, TimeZoneInfo zone) =>
        IsDate || other.IsDate ? Day(zone).CompareTo(other.Day(zone)) : ToUtc(Value, zone).CompareTo(ToUtc(other.Value, zone));

    public static DateTime ToUtc(DateTime value, TimeZoneInfo zone, Action<string>? log = null)
    {
        // System.Text.Json reads explicit offsets as Local and Z as Utc. Both already identify an instant.
        if (value.Kind != DateTimeKind.Unspecified)
        {
            return value.ToUniversalTime();
        }
        var local = value;
        if (zone.IsInvalidTime(local))
        {
            // Find the start of the next valid minute, including zones with half-hour DST transitions.
            local = local.AddTicks(-(local.Ticks % TimeSpan.TicksPerMinute));
            do
            {
                local = local.AddMinutes(1);
            } while (zone.IsInvalidTime(local));
            var adjusted = new DateTimeOffset(local, zone.GetUtcOffset(local));
            log?.Invoke(FormattableString.Invariant($"{value:MMMM d, yyyy} at {value:h:mm tt} does not exist in {zone.Id} due to daylight saving time. Adjusted to {adjusted:h:mm tt} (UTC{adjusted:zzz})."));
        }
        // In the repeated hour the larger offset corresponds to the earlier instant.
        return zone.IsAmbiguousTime(local)
            ? new DateTimeOffset(local, zone.GetAmbiguousTimeOffsets(local).Max()).UtcDateTime
            : TimeZoneInfo.ConvertTimeToUtc(local, zone);
    }
}
