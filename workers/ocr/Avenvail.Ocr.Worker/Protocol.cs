namespace Avenvail.Ocr.Worker;

public static class Protocol
{
    public const int Version = 1;
    public const string Id = "avenvail.ocr";
}

public sealed record Manifest(string Id, string Version, int Protocol, string Engine, IReadOnlyList<Language> Languages, IReadOnlyList<string> Presets, IReadOnlyList<string> Formats, ManifestLimits Limits);

public sealed record Language(string Code, string Name);

public sealed record ManifestLimits(long MaxImageBytes, long MaxPixels, long MaxScaledPixels, int MaxOutputBytes, int Concurrency, int TimeoutSeconds);

/// <param name="Confidence">From 0 to 1, weighted by word length. Null when no words were found.</param>
/// <param name="Scale">How much the image was enlarged before recognition. Word boxes are in the original image's pixels.</param>
public sealed record OcrResponse(string Text, double? Confidence, IReadOnlyList<Word> Words, int Width, int Height, int Scale, long DurationMs);

public sealed record Word(string Text, double Confidence, int Left, int Top, int Width, int Height, int Block, int Line);

public sealed record ErrorBody(ErrorDetail Error);

public sealed record ErrorDetail(string Code, string Message, bool Retryable);

public sealed class OcrException(int status, string code, string message, bool retryable = false) : Exception(message)
{
    public int Status { get; } = status;
    public string Code { get; } = code;
    public bool Retryable { get; } = retryable;
}

public enum Preset
{
    Auto,
    Screenshot,
    Document,
    Sparse,
}

public enum Segmentation
{
    Auto,
    Block,
    Sparse,
    Line,
}

public enum Toggle
{
    Auto,
    On,
    Off,
}

/// <param name="Scale">1 to 4, or null to enlarge small images.</param>
/// <param name="Timeout">The caller's deadline, shortened to the worker's own when longer.</param>
public sealed record OcrOptions(IReadOnlyList<string> Languages, Preset Preset, Segmentation? Segmentation = null, int? Scale = null, Toggle? Invert = null, bool? Threshold = null, TimeSpan? Timeout = null)
{
    public Segmentation EffectiveSegmentation => Segmentation ?? Preset switch
    {
        Preset.Sparse => Worker.Segmentation.Sparse,
        Preset.Document => Worker.Segmentation.Block,
        _ => Worker.Segmentation.Auto,
    };

    public Toggle EffectiveInvert => Invert ?? (Preset == Preset.Document ? Toggle.Off : Toggle.Auto);

    public bool EffectiveThreshold => Threshold ?? false;

    /// <summary>Contrast is stretched for sparse text, which is often a photo or a busy image.</summary>
    public bool Stretch => Preset == Preset.Sparse;

    /// <summary>Images whose longest side is shorter than this are doubled, so small text gets large enough to read.</summary>
    public int SmallSide => Preset switch
    {
        Preset.Screenshot => 2600,
        Preset.Document => 1000,
        _ => 1600,
    };

    public static OcrOptions Parse(IQueryCollection query)
    {
        var languages = ((string?)query["languages"] ?? "eng").Split(['+', ','], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (languages.Length is 0 or > 5)
        {
            throw new OcrException(400, "request_invalid", "Give one to five languages.");
        }
        return new OcrOptions(
            languages,
            Enum<Preset>(query, "preset") ?? Preset.Auto,
            Enum<Segmentation>(query, "segmentation"),
            ScaleOf(query["scale"]),
            Enum<Toggle>(query, "invert"),
            query["threshold"].ToString() switch
            {
                "" => null,
                "true" => true,
                "false" => false,
                _ => throw new OcrException(400, "request_invalid", "threshold is true or false."),
            },
            query["timeout"].ToString() switch
            {
                "" => null,
                var t when int.TryParse(t, out var seconds) && seconds is >= 1 and <= 3600 => TimeSpan.FromSeconds(seconds),
                _ => throw new OcrException(400, "request_invalid", "timeout is a number of seconds from 1 to 3600."),
            });
    }

    private static T? Enum<T>(IQueryCollection query, string name) where T : struct, Enum
    {
        var value = query[name].ToString();
        if (value.Length == 0)
        {
            return null;
        }
        return System.Enum.TryParse<T>(value, ignoreCase: true, out var parsed) && !int.TryParse(value, out _)
            ? parsed
            : throw new OcrException(400, "request_invalid", $"{name} can't be {value}.");
    }

    private static int? ScaleOf(string? value) => value switch
    {
        null or "" or "auto" => null,
        _ when int.TryParse(value, out var scale) && scale is >= 1 and <= 4 => scale,
        _ => throw new OcrException(400, "request_invalid", "scale is auto or 1 to 4."),
    };
}
