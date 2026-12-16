using static Avenvail.Workers.Shared.WorkerConfiguration;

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

    /// <summary>Disk space for encode jobs, kept apart from <see cref="ScratchBytes"/> so a large encode never holds up posters and probes.</summary>
    public long EncodeScratchBytes { get; init; } = 10L * 1024 * 1024 * 1024;

    /// <summary>The largest result an encode job may make, whatever the caller allows.</summary>
    public long MaxEncodeOutputBytes { get; init; } = 6L * 1024 * 1024 * 1024;

    /// <summary>How many encodes run at once.</summary>
    public int EncodeConcurrency { get; init; } = 1;

    /// <summary>Threads each encode may use: one fewer than the cores, so posters and media details for new uploads keep a core.</summary>
    public int EncodeThreads { get; init; } = Math.Max(1, Environment.ProcessorCount - 1);

    /// <summary>Encode jobs being received, waiting or running; finished ones don't count.</summary>
    public int MaxJobs { get; init; } = 4;

    public TimeSpan MaxEncodeTime { get; init; } = TimeSpan.FromHours(2);

    /// <summary>The longest input an encode job takes.</summary>
    public TimeSpan MaxDuration { get; init; } = TimeSpan.FromHours(4);

    /// <summary>How long a job is kept after its last status check or download.</summary>
    public TimeSpan ResultTtl { get; init; } = TimeSpan.FromHours(1);

    public TimeSpan SweepInterval { get; init; } = TimeSpan.FromSeconds(30);

    /// <summary>The memory the worker may use: its container's limit, or the machine's memory without one, unless set.</summary>
    public long MemoryBytes { get; init; } = GC.GetGCMemoryInfo().TotalAvailableMemoryBytes;

    /// <summary>Memory kept for the worker itself and the posters and probes that run during an encode.</summary>
    public const long MemoryHeadroom = 160L * 1024 * 1024;

    /// <summary>Free space left on the scratch volume, whatever the budgets allow.</summary>
    public const long DiskMargin = 512L * 1024 * 1024;

    /// <summary>The longest delay a .NET timer accepts.</summary>
    internal static readonly TimeSpan MaxTimerDelay = TimeSpan.FromMilliseconds(uint.MaxValue - 1);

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
            EncodeScratchBytes = Long(config, "MEDIA_ENCODE_SCRATCH_BYTES") ?? defaults.EncodeScratchBytes,
            MaxEncodeOutputBytes = Long(config, "MEDIA_MAX_OUTPUT_BYTES") ?? defaults.MaxEncodeOutputBytes,
            EncodeConcurrency = Int(config, "MEDIA_ENCODE_CONCURRENCY", 1, 16) ?? defaults.EncodeConcurrency,
            EncodeThreads = Int(config, "MEDIA_ENCODE_THREADS", 1, 64) ?? defaults.EncodeThreads,
            MaxJobs = Int(config, "MEDIA_MAX_JOBS", 1, 1000) ?? defaults.MaxJobs,
            MaxEncodeTime = Int(config, "MEDIA_MAX_ENCODE_SECONDS", 60, 7 * 24 * 3600) is { } encode ? TimeSpan.FromSeconds(encode) : defaults.MaxEncodeTime,
            MaxDuration = Duration(config, "MEDIA_MAX_DURATION", allowZero: false) ?? defaults.MaxDuration,
            ResultTtl = Duration(config, "MEDIA_RESULT_TTL", allowZero: false) ?? defaults.ResultTtl,
            SweepInterval = Duration(config, "MEDIA_SWEEP_INTERVAL", allowZero: false) ?? defaults.SweepInterval,
            MemoryBytes = Long(config, "MEDIA_MEMORY_BYTES") ?? defaults.MemoryBytes,
        };
        if (settings.MaxUploads < settings.Concurrency)
        {
            throw new InvalidOperationException("MEDIA_MAX_UPLOADS must be at least MEDIA_CONCURRENCY, or files that are waiting to be processed would hold every upload slot.");
        }
        if (settings.QueueTimeout + settings.Timeout > AnswerDeadline)
        {
            throw new InvalidOperationException($"MEDIA_QUEUE_SECONDS and MEDIA_TIMEOUT_SECONDS together must be at most {AnswerDeadline.TotalSeconds:0}, so the worker answers before Avenvail stops waiting.");
        }
        if (settings.MaxJobs < settings.EncodeConcurrency)
        {
            throw new InvalidOperationException("MEDIA_MAX_JOBS must be at least MEDIA_ENCODE_CONCURRENCY.");
        }
        if (settings.ResultTtl > MaxTimerDelay || settings.SweepInterval > MaxTimerDelay)
        {
            throw new InvalidOperationException("MEDIA_RESULT_TTL and MEDIA_SWEEP_INTERVAL can be at most 49 days.");
        }
        return settings;
    }

    /// <summary>How long a file may wait and be worked on in all, within the five minutes Avenvail waits for an answer.</summary>
    public static readonly TimeSpan AnswerDeadline = TimeSpan.FromSeconds(270);
}
