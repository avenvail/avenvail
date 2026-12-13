using Avenvail.Workers.Shared;

namespace Avenvail.Transcribe.Worker;

/// <summary>Whisper's languages, and the mapping between its codes and the BCP 47 tags the protocol uses.</summary>
public static class Languages
{
    /// <summary>The languages whisper's multilingual models know, by whisper code, in whisper's order.</summary>
    public static readonly IReadOnlyList<string> Whisper =
    [
        "en", "zh", "de", "es", "ru", "ko", "fr", "ja", "pt", "tr", "pl", "ca", "nl", "ar", "sv", "it", "id", "hi", "fi", "vi",
        "he", "uk", "el", "ms", "cs", "ro", "da", "hu", "ta", "no", "th", "ur", "hr", "bg", "lt", "la", "mi", "ml", "cy", "sk",
        "te", "fa", "lv", "bn", "sr", "az", "sl", "kn", "et", "mk", "br", "eu", "is", "hy", "ne", "mn", "bs", "kk", "sq", "sw",
        "gl", "mr", "pa", "si", "km", "sn", "yo", "so", "af", "oc", "ka", "be", "tg", "sd", "gu", "am", "yi", "lo", "uz", "fo",
        "ht", "ps", "tk", "nn", "mt", "sa", "lb", "my", "bo", "tl", "mg", "as", "tt", "haw", "ln", "ha", "ba", "jw", "su",
    ];

    public static IReadOnlyList<string> Bcp47 { get; } = [.. Whisper.Select(ToBcp47)];

    /// <summary>Whisper's code for a BCP 47 tag such as en-US, or null for auto-detection. Unknown languages are refused.</summary>
    public static string? FromRequest(string? tag)
    {
        if (string.IsNullOrWhiteSpace(tag) || tag.Equals("auto", StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }
        var primary = tag.Split('-', '_')[0].ToLowerInvariant() switch
        {
            "jv" => "jw",
            "nb" => "no",
            "iw" => "he",
            "fil" => "tl",
            var p => p,
        };
        return Whisper.Contains(primary)
            ? primary
            : throw new WorkerException(422, "language_unsupported", $"Whisper doesn't know the language '{tag}'. Leave it empty to detect the language.");
    }

    public static string ToBcp47(string whisperCode) => whisperCode switch
    {
        "jw" => "jv",
        _ => whisperCode,
    };
}
