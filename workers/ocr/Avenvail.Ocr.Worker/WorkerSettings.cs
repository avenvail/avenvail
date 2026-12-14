namespace Avenvail.Ocr.Worker;

public sealed record WorkerSettings
{
    public required string Token { get; init; }
    public string Tesseract { get; init; } = "tesseract";
    public long MaxImageBytes { get; init; } = 20 * 1024 * 1024;
    public long MaxPixels { get; init; } = 40_000_000;
    public long MaxScaledPixels { get; init; } = 60_000_000;
    public int Concurrency { get; init; } = Math.Max(1, Environment.ProcessorCount / 2);

    /// <summary>Images held in memory at once, while they're received, wait in line or are read.</summary>
    public int MaxImages { get; init; } = Math.Max(2, Environment.ProcessorCount);
    public TimeSpan QueueTimeout { get; init; } = TimeSpan.FromSeconds(30);
    public TimeSpan Timeout { get; init; } = TimeSpan.FromSeconds(50);
    public string TempDirectory { get; init; } = Path.Combine(Path.GetTempPath(), "avenvail-ocr");
    public long MaxTempBytes { get; init; } = 192L * 1024 * 1024;

    /// <summary>The language data that comes with the image.</summary>
    public string Tessdata { get; init; } = "/usr/share/tesseract-ocr/5/tessdata";

    /// <summary>A folder of <c>.traineddata</c> files to add to <see cref="Tessdata"/>, such as a mounted volume.</summary>
    public string ExtraTessdata { get; init; } = "/tessdata";
    public int MaxOutputBytes { get; init; } = 16 * 1024 * 1024;

    public static WorkerSettings From(IConfiguration config)
    {
        var token = config["OCR_TOKEN"];
        if (string.IsNullOrWhiteSpace(token) || token.Length < 16)
        {
            throw new InvalidOperationException("Set OCR_TOKEN to a secret of at least 16 characters. Avenvail's OCR connection uses the same value.");
        }
        var defaults = new WorkerSettings { Token = token };
        var settings = defaults with
        {
            Tesseract = config["OCR_TESSERACT"] ?? defaults.Tesseract,
            MaxImageBytes = Long(config, "OCR_MAX_IMAGE_BYTES") ?? defaults.MaxImageBytes,
            MaxPixels = Long(config, "OCR_MAX_PIXELS") ?? defaults.MaxPixels,
            MaxScaledPixels = Long(config, "OCR_MAX_SCALED_PIXELS") ?? defaults.MaxScaledPixels,
            Concurrency = (int?)Long(config, "OCR_CONCURRENCY") ?? defaults.Concurrency,
            MaxImages = (int?)Long(config, "OCR_MAX_IMAGES") ?? Math.Max(defaults.MaxImages, (int?)Long(config, "OCR_CONCURRENCY") ?? 0),
            QueueTimeout = Long(config, "OCR_QUEUE_SECONDS") is { } queue ? TimeSpan.FromSeconds(queue) : defaults.QueueTimeout,
            Timeout = Long(config, "OCR_TIMEOUT_SECONDS") is { } timeout ? TimeSpan.FromSeconds(timeout) : defaults.Timeout,
            TempDirectory = config["OCR_TEMP_DIRECTORY"] ?? defaults.TempDirectory,
            MaxTempBytes = Long(config, "OCR_MAX_TEMP_BYTES") ?? defaults.MaxTempBytes,
            MaxOutputBytes = (int?)Long(config, "OCR_MAX_OUTPUT_BYTES") ?? defaults.MaxOutputBytes,
            Tessdata = config["OCR_TESSDATA"] ?? defaults.Tessdata,
            ExtraTessdata = config["OCR_EXTRA_TESSDATA"] ?? defaults.ExtraTessdata,
        };
        if (settings.MaxImages < settings.Concurrency)
        {
            throw new InvalidOperationException("OCR_MAX_IMAGES must be at least OCR_CONCURRENCY, or images waiting in line would hold every slot.");
        }
        return settings;
    }

    private static long? Long(IConfiguration config, string key) =>
        config[key] is { Length: > 0 } value
            ? long.TryParse(value, out var parsed) && parsed > 0 ? parsed : throw new InvalidOperationException($"{key} must be a positive whole number.")
            : null;
}
