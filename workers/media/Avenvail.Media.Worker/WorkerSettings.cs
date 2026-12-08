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

    public static WorkerSettings From(IConfiguration config)
    {
        var token = config["MEDIA_TOKEN"];
        var authOff = string.Equals(config["MEDIA_AUTH"], "off", StringComparison.OrdinalIgnoreCase);
        if (!authOff && (string.IsNullOrWhiteSpace(token) || token.Length < 16))
        {
            throw new InvalidOperationException("Set MEDIA_TOKEN to a secret of at least 16 characters. Avenvail's media connection uses the same value.");
        }
        var defaults = new WorkerSettings { Token = authOff ? null : token };
        var concurrency = (int?)Long(config, "MEDIA_CONCURRENCY") ?? defaults.Concurrency;
        return defaults with
        {
            Ffmpeg = config["MEDIA_FFMPEG"] ?? defaults.Ffmpeg,
            Ffprobe = config["MEDIA_FFPROBE"] ?? defaults.Ffprobe,
            MaxInputBytes = Long(config, "MEDIA_MAX_INPUT_BYTES") ?? defaults.MaxInputBytes,
            ScratchBytes = Long(config, "MEDIA_SCRATCH_BYTES") ?? defaults.ScratchBytes,
            ScratchDirectory = config["MEDIA_SCRATCH_DIRECTORY"] ?? defaults.ScratchDirectory,
            Concurrency = concurrency,
            MaxUploads = (int?)Long(config, "MEDIA_MAX_UPLOADS") ?? Math.Max(defaults.MaxUploads, concurrency),
            Threads = (int?)Long(config, "MEDIA_THREADS") ?? defaults.Threads,
            QueueTimeout = Long(config, "MEDIA_QUEUE_SECONDS") is { } queue ? TimeSpan.FromSeconds(queue) : defaults.QueueTimeout,
            Timeout = Long(config, "MEDIA_TIMEOUT_SECONDS") is { } timeout ? TimeSpan.FromSeconds(timeout) : defaults.Timeout,
            MaxPosterSide = (int?)Long(config, "MEDIA_MAX_POSTER_SIDE") ?? defaults.MaxPosterSide,
        };
    }

    private static long? Long(IConfiguration config, string key) =>
        config[key] is { Length: > 0 } value
            ? long.TryParse(value, out var parsed) && parsed > 0 ? parsed : throw new InvalidOperationException($"{key} must be a positive whole number.")
            : null;
}
