using static Avenvail.Workers.Shared.WorkerConfiguration;

namespace Avenvail.Transcribe.Worker;

public sealed record WorkerSettings
{
    /// <summary>Null only when <c>TRANSCRIBE_AUTH=off</c>, or for the models command, which may run without one.</summary>
    public required string? Token { get; init; }
    public string Ffmpeg { get; init; } = "ffmpeg";
    public string Ffprobe { get; init; } = "ffprobe";
    public string ModelsDirectory { get; init; } = Path.Combine(Path.GetTempPath(), "avenvail-transcribe-models");
    public string ScratchDirectory { get; init; } = Path.Combine(Path.GetTempPath(), "avenvail-transcribe-scratch");

    /// <summary>Disk space for recordings and their decoded audio, all jobs together. A budget, never allocated up front.</summary>
    public long ScratchBytes { get; init; } = 6L * 1024 * 1024 * 1024;
    public long MaxUploadBytes { get; init; } = 4L * 1024 * 1024 * 1024;
    public TimeSpan MaxDuration { get; init; } = TimeSpan.FromHours(4);

    /// <summary>How many jobs are transcribed at once.</summary>
    public int Concurrency { get; init; } = 1;

    /// <summary>How many recordings may be received at once; more are refused right away.</summary>
    public int MaxUploads { get; init; } = 2;

    /// <summary>Threads each transcription uses. By default the CPUs the container may use, shared between concurrent jobs.</summary>
    public int Threads { get; init; } = Environment.ProcessorCount;
    public TimeSpan ModelIdleTimeout { get; init; } = TimeSpan.FromMinutes(10);
    public TimeSpan ResultTtl { get; init; } = TimeSpan.FromHours(1);

    /// <summary>How often expired jobs are looked for.</summary>
    public TimeSpan SweepInterval { get; init; } = TimeSpan.FromSeconds(30);

    /// <summary>The longest delay a .NET timer accepts.</summary>
    internal static readonly TimeSpan MaxTimerDelay = TimeSpan.FromMilliseconds(uint.MaxValue - 1);

    /// <summary>The image the worker runs in, cpu or cuda, as shown in the manifest.</summary>
    public string Variant { get; init; } = "cpu";

    /// <summary>The most jobs held at once, finished ones included until they expire.</summary>
    public int MaxJobs { get; init; } = 200;

    public static WorkerSettings From(IConfiguration config, bool requireToken = true)
    {
        var token = config["TRANSCRIBE_TOKEN"];
        var authOff = string.Equals(config["TRANSCRIBE_AUTH"], "off", StringComparison.OrdinalIgnoreCase);
        if (string.IsNullOrWhiteSpace(token))
        {
            token = null;
        }
        if (requireToken && !authOff && (token is null || token.Length < 16))
        {
            throw new InvalidOperationException("Set TRANSCRIBE_TOKEN to a secret of at least 16 characters. Avenvail's transcription connection uses the same value.");
        }
        var concurrency = Int(config, "TRANSCRIBE_CONCURRENCY", 1, 16) ?? 1;
        var defaults = new WorkerSettings { Token = authOff ? null : token };
        var settings = defaults with
        {
            Ffmpeg = config["TRANSCRIBE_FFMPEG"] ?? defaults.Ffmpeg,
            Ffprobe = config["TRANSCRIBE_FFPROBE"] ?? defaults.Ffprobe,
            ModelsDirectory = config["TRANSCRIBE_MODELS_DIRECTORY"] ?? defaults.ModelsDirectory,
            ScratchDirectory = config["TRANSCRIBE_SCRATCH_DIRECTORY"] ?? defaults.ScratchDirectory,
            ScratchBytes = Long(config, "TRANSCRIBE_SCRATCH_BYTES") ?? defaults.ScratchBytes,
            MaxUploadBytes = Long(config, "TRANSCRIBE_MAX_UPLOAD_BYTES") ?? defaults.MaxUploadBytes,
            MaxDuration = Duration(config, "TRANSCRIBE_MAX_DURATION", allowZero: false) ?? defaults.MaxDuration,
            Concurrency = concurrency,
            MaxUploads = Int(config, "TRANSCRIBE_MAX_UPLOADS", 1, 64) ?? defaults.MaxUploads,
            MaxJobs = Int(config, "TRANSCRIBE_MAX_JOBS", 1, 10000) ?? defaults.MaxJobs,
            Threads = Int(config, "TRANSCRIBE_THREADS", 1, 256) ?? Math.Max(1, Environment.ProcessorCount / concurrency),
            ModelIdleTimeout = Duration(config, "TRANSCRIBE_MODEL_IDLE_TIMEOUT", allowZero: true) ?? defaults.ModelIdleTimeout,
            ResultTtl = Duration(config, "TRANSCRIBE_RESULT_TTL", allowZero: false) ?? defaults.ResultTtl,
            SweepInterval = Duration(config, "TRANSCRIBE_SWEEP_INTERVAL", allowZero: false) ?? defaults.SweepInterval,
            Variant = config["TRANSCRIBE_VARIANT"] is { Length: > 0 } variant ? variant : defaults.Variant,
        };
        if (settings.MaxDuration > TimeSpan.FromHours(24))
        {
            throw new InvalidOperationException("TRANSCRIBE_MAX_DURATION can be at most 24 hours.");
        }
        // Both arm timers, which take at most about 49 days. Refusing longer values here
        // keeps a bad setting from failing later, in the middle of a request.
        if (settings.SweepInterval > MaxTimerDelay)
        {
            throw new InvalidOperationException("TRANSCRIBE_SWEEP_INTERVAL can be at most 49 days.");
        }
        if (settings.ModelIdleTimeout > MaxTimerDelay)
        {
            throw new InvalidOperationException("TRANSCRIBE_MODEL_IDLE_TIMEOUT can be at most 49 days.");
        }
        return settings;
    }

}
