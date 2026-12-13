using System.Globalization;
using Microsoft.Extensions.Configuration;

namespace Avenvail.Workers.Shared;

public static class WorkerConfiguration
{
    /// <summary>Reads a duration such as 90, 90s, 15m or 4h; a bare number is seconds.</summary>
    public static TimeSpan? Duration(IConfiguration config, string key, bool allowZero)
    {
        if (config[key] is not { Length: > 0 } text)
        {
            return null;
        }
        var unit = char.ToLowerInvariant(text[^1]) switch
        {
            's' => 1,
            'm' => 60,
            'h' => 3600,
            _ => 0,
        };
        var number = unit == 0 ? text : text[..^1];
        if (!double.TryParse(number, NumberStyles.Float, CultureInfo.InvariantCulture, out var value) || value < 0 || (value == 0 && !allowZero) || double.IsInfinity(value))
        {
            throw new InvalidOperationException($"{key} must be a duration such as 90s, 15m or 4h{(allowZero ? ", or 0" : "")}.");
        }
        return TimeSpan.FromSeconds(value * Math.Max(unit, 1));
    }

    public static int? Int(IConfiguration config, string key, int min, int max) =>
        Long(config, key) is not { } value ? null
            : value >= min && value <= max ? (int)value
            : throw new InvalidOperationException($"{key} must be a whole number from {min} to {max}.");

    public static long? Long(IConfiguration config, string key) =>
        config[key] is { Length: > 0 } value
            ? long.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed) && parsed > 0 ? parsed : throw new InvalidOperationException($"{key} must be a positive whole number.")
            : null;
}
