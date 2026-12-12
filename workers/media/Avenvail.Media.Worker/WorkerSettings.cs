namespace Avenvail.Media.Worker;

public sealed record WorkerSettings
{
    /// <summary>Null only when <c>MEDIA_AUTH=off</c>.</summary>
    public required string? Token { get; init; }
    public string Ffmpeg { get; init; } = "ffmpeg";
    public string Ffprobe { get; init; } = "ffprobe";
    public long MaxInputBytes { get; init; } = 4L * 1024 * 1024 * 1024;

    /// <summary>Disk space for files being received and processed, all requests together.</summary>
    public long ScratchBytes { get; init; } = 8L * 1024 * 1024 * 1024;
    public string ScratchDirectory { get; init; } = Path.Combine(Path.GetTempPath(), "avenvail-media");

    /// <summary>How many files are processed at once.</summary>
    public int Concurrency { get; init; } = Math.Max(1, Environment.ProcessorCount / 2);

    /// <summary>How many files may be received at once; more are refused right away.</summary>
    public int MaxUploads { get; init; } = Math.Max(2, Environment.ProcessorCount);

    /// <summary>Threads each ffmpeg run may use.</summary>
    public int Threads { get; init; } = 2;
    public TimeSpan QueueTimeout { get; init; } = TimeSpan.FromSeconds(30);
    public TimeSpan Timeout { get; init; } = TimeSpan.FromSeconds(120);
    public int MaxPosterSide { get; init; } = 1920;

    /// <summary>The largest poster or tool output kept in memory.</summary>
    public int MaxOutputBytes { get; init; } = 16 * 1024 * 1024;

    /// <summary>The largest audio file <c>/v1/audio</c> makes. It's streamed back from scratch space, not kept in memory.</summary>
    public long MaxAudioBytes { get; init; } = 512L * 1024 * 1024;

    public static WorkerSettings From(IConfiguration config)
    {
        var token = config["MEDIA_TOKEN"];
        var authOff = string.Equals(config["MEDIA_AUTH"], "off", StringComparison.OrdinalIgnoreCase);
        if (!authOff && (string.IsNullOrWhiteSpace(token) || token.Length < 16))
        {
            throw new InvalidOperationException("Set MEDIA_TOKEN to a secret of at least 16 characters. Avenvail's media connection uses the same value.");
        }
        var defaults = new WorkerSettings { Token = authOff ? null : token };
        var concurrency = Int(config, "MEDIA_CONCURRENCY", 1, 256) ?? defaults.Concurrency;
        var settings = defaults with
        {
            Ffmpeg = config["MEDIA_FFMPEG"] ?? defaults.Ffmpeg,
            Ffprobe = config["MEDIA_FFPROBE"] ?? defaults.Ffprobe,
            MaxInputBytes = Long(config, "MEDIA_MAX_INPUT_BYTES") ?? defaults.MaxInputBytes,
            ScratchBytes = Long(config, "MEDIA_SCRATCH_BYTES") ?? defaults.ScratchBytes,
            ScratchDirectory = config["MEDIA_SCRATCH_DIRECTORY"] ?? defaults.ScratchDirectory,
            Concurrency = concurrency,
            MaxUploads = Int(config, "MEDIA_MAX_UPLOADS", 1, 1024) ?? Math.Max(defaults.MaxUploads, concurrency),
            Threads = Int(config, "MEDIA_THREADS", 1, 64) ?? defaults.Threads,
            QueueTimeout = Int(config, "MEDIA_QUEUE_SECONDS", 1, 120) is { } queue ? TimeSpan.FromSeconds(queue) : defaults.QueueTimeout,
            Timeout = Int(config, "MEDIA_TIMEOUT_SECONDS", 1, 240) is { } timeout ? TimeSpan.FromSeconds(timeout) : defaults.Timeout,
            MaxPosterSide = Int(config, "MEDIA_MAX_POSTER_SIDE", 32, 16384) ?? defaults.MaxPosterSide,
            MaxAudioBytes = Long(config, "MEDIA_MAX_AUDIO_BYTES") ?? defaults.MaxAudioBytes,
        };
        if (settings.MaxUploads < settings.Concurrency)
        {
            throw new InvalidOperationException("MEDIA_MAX_UPLOADS must be at least MEDIA_CONCURRENCY, or files that are waiting to be processed would hold every upload slot.");
        }
        if (settings.QueueTimeout + settings.Timeout > AnswerDeadline)
        {
            throw new InvalidOperationException($"MEDIA_QUEUE_SECONDS and MEDIA_TIMEOUT_SECONDS together must be at most {AnswerDeadline.TotalSeconds:0}, so the worker answers before Avenvail stops waiting.");
        }
        return settings;
    }

    /// <summary>How long a file may wait and be worked on in all, within the five minutes Avenvail waits for an answer.</summary>
    public static readonly TimeSpan AnswerDeadline = TimeSpan.FromSeconds(270);

    private static int? Int(IConfiguration config, string key, int min, int max) =>
        Long(config, key) is not { } value ? null
            : value >= min && value <= max ? (int)value
            : throw new InvalidOperationException($"{key} must be a whole number from {min} to {max}.");

    private static long? Long(IConfiguration config, string key) =>
        config[key] is { Length: > 0 } value
            ? long.TryParse(value, out var parsed) && parsed > 0 ? parsed : throw new InvalidOperationException($"{key} must be a positive whole number.")
            : null;
}
