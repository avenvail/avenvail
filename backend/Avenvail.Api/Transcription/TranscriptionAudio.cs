using System.Globalization;
using Avenvail.Api.Workflows;
using Avenvail.Plugins;
using Avenvail.Plugins.Capabilities;
using Avenvail.Plugins.Workflows;

namespace Avenvail.Api.Transcription;

/// <summary>
/// Gets a recording ready for an external transcription service: video always becomes audio only, formats the service doesn't
/// take are converted, and audio over its upload limit is compressed to mono Opus (or MP3) at 32, 24 and then 16 kbps. Nothing
/// is cut: audio still over the limit at 16 kbps fails with the real numbers. Engines that read any media, such as
/// Avenvail Transcription, get the original.
/// </summary>
public sealed class TranscriptionAudio(IProcessorConnections media, WorkingStorage working, ILogger<TranscriptionAudio> logger)
{
    public const string Folder = "temp/transcription";

    public const string NeedsMedia = "transcription_needs_media";

    public static readonly IReadOnlyList<int> Bitrates = [32, 24, 16];

    /// <summary>The largest converted file kept, for services that set no upload limit.</summary>
    public const long MaxConvertedBytes = 512L * 1024 * 1024;

    /// <summary>Container overhead and the encoder's swings around its target bitrate.</summary>
    public const double Headroom = 1.08;

    public const long OverheadBytes = 64 * 1024;

    /// <summary>The audio a service gets: the original, or a converted file that's deleted on dispose.</summary>
    public sealed class Prepared(OutboundFile file, string? path, string? note) : IAsyncDisposable
    {
        public OutboundFile File { get; } = file;

        /// <summary>What was done, such as "audio only, 24 kbps Opus", for logs and the job's history.</summary>
        public string? Note { get; } = note;

        public ValueTask DisposeAsync()
        {
            if (path is not null)
            {
                Delete(path);
            }
            return ValueTask.CompletedTask;
        }
    }

    /// <summary>A converted file that is deleted on dispose unless <see cref="Keep"/> handed it on.</summary>
    private sealed class ScratchFile(string path) : IDisposable
    {
        private bool _kept;

        public string Path => path;

        public string Keep()
        {
            _kept = true;
            return path;
        }

        public void Dispose()
        {
            if (!_kept)
            {
                Delete(path);
            }
        }
    }

    /// <summary>Formats that only ever hold sound. Any other audio type, such as Ogg, WebM or MP4, can also carry video.</summary>
    private static readonly HashSet<string> SoundOnlyTypes = new(StringComparer.OrdinalIgnoreCase)
    {
        "audio/mpeg", "audio/mp3", "audio/wav", "audio/x-wav", "audio/wave", "audio/flac", "audio/x-flac", "audio/aac",
        "audio/aiff", "audio/x-aiff", "audio/amr", "audio/x-wavpack", "audio/x-ape", "audio/x-w64", "audio/x-caf",
    };

    /// <summary>Whether the media type alone can't rule out video, so the streams have to be checked first.</summary>
    internal static bool MayHoldVideo(string mediaType) => !SoundOnlyTypes.Contains(mediaType);

    /// <summary>Why the recording can't go as it is, or null when it can as far as its media type shows.</summary>
    internal static string? Reason(OutboundFile file, ITranscriptionClient client, string connectionName)
    {
        if (client.MediaTypes is not { } types)
        {
            return null;
        }
        if (file.MediaType.StartsWith("video/", StringComparison.OrdinalIgnoreCase))
        {
            return "The recording is a video, and only its sound is sent";
        }
        if (!types.Contains(file.MediaType, StringComparer.OrdinalIgnoreCase))
        {
            return $"{connectionName} doesn't read {file.MediaType} files";
        }
        if (client.MaxUploadBytes is { } max && file.Length > max)
        {
            return $"The recording is {Size(file.Length)}, over the {Size(max)} {connectionName} takes";
        }
        return null;
    }

    /// <summary>The bitrates worth trying for a recording of <paramref name="seconds"/> under <paramref name="limit"/> bytes, best first.</summary>
    /// <remarks>
    /// The estimate is deliberately cautious, so when it rules out every bitrate the lowest is still tried: the worker's bounded
    /// output and the real size decide.
    /// </remarks>
    internal static IReadOnlyList<int> Ladder(double? seconds, long limit)
    {
        if (seconds is not { } s || s <= 0)
        {
            return Bitrates;
        }
        IReadOnlyList<int> fitting = [.. Bitrates.Where(k => Estimate(s, k) <= limit)];
        return fitting.Count > 0 ? fitting : [Bitrates[^1]];
    }

    internal static long Estimate(double seconds, int kilobits) => (long)Math.Ceiling(seconds * kilobits * 1000 / 8 * Headroom) + OverheadBytes;

    /// <summary>Opus in WebM, or in Ogg, or MP3, whichever the service takes first.</summary>
    internal static (string Format, string MediaType)? FormatFor(IReadOnlyCollection<string> types)
    {
        if (types.Contains("audio/webm", StringComparer.OrdinalIgnoreCase))
        {
            return ("webm", "audio/webm");
        }
        if (types.Contains("audio/ogg", StringComparer.OrdinalIgnoreCase) || types.Contains("audio/opus", StringComparer.OrdinalIgnoreCase))
        {
            return ("ogg", "audio/ogg");
        }
        if (types.Contains("audio/mpeg", StringComparer.OrdinalIgnoreCase) || types.Contains("audio/mp3", StringComparer.OrdinalIgnoreCase))
        {
            return ("mp3", "audio/mpeg");
        }
        return null;
    }

    /// <param name="key">Names the converted file, so a retry replaces it.</param>
    /// <param name="seconds">The recording's length when Avenvail already knows it; otherwise the media worker is asked.</param>
    public async Task<Prepared> PrepareAsync(OutboundFile file, ITranscriptionClient client, string connectionName, string key, double? seconds, CancellationToken ct)
    {
        var reason = Reason(file, client, connectionName);
        if (reason is null)
        {
            if (client.MediaTypes is null || !MayHoldVideo(file.MediaType))
            {
                return new Prepared(file, null, null);
            }
            var facts = await CheckStreamsAsync(file, connectionName, ct);
            if (facts.Video is not { CoverArt: false })
            {
                return new Prepared(file, null, null);
            }
            reason = "The recording holds video as well as sound, and only its sound is sent";
            seconds ??= facts.Duration?.TotalSeconds;
        }
        if (FormatFor(client.MediaTypes!) is not { } format)
        {
            throw new NodeException(TranscriptionErrors.Unreadable, $"{reason}, and it takes none of the audio formats Avenvail converts to (WebM, Ogg or MP3).");
        }
        await using var lease = await media.GetAsync<IMediaClient>(MediaProcessing.Audio, ct)
            ?? throw await MissingAudioAsync(reason, ct);
        var limit = Math.Min(client.MaxUploadBytes ?? long.MaxValue, MaxConvertedBytes);
        try
        {
            if (seconds is null && client.MaxUploadBytes is not null)
            {
                try
                {
                    seconds = (await lease.Client.ProbeAsync(file, ct)).Duration?.TotalSeconds;
                }
                catch (NodeException e) when (e.Retryable is false && !ct.IsCancellationRequested)
                {
                    logger.LogInformation("Couldn't read the recording's length before converting it: {Code}", e.Code);
                }
            }
            var ladder = Ladder(seconds, limit);
            Directory.CreateDirectory(working.Full(Folder));
            using var scratch = new ScratchFile(working.Full($"{Folder}/{key}.{format.Format}"));
            var path = scratch.Path;
            foreach (var kilobits in ladder)
            {
                MediaAudioFile audio;
                try
                {
                    await using var output = new FileStream(path, FileMode.Create, FileAccess.Write, FileShare.None, 81920, FileOptions.Asynchronous);
                    audio = await lease.Client.AudioAsync(file, new MediaAudioRequest(format.Format, kilobits, limit), output, ct);
                }
                catch (NodeException e) when (e.Code is "media_output_too_large" or "response_too_large")
                {
                    continue;
                }
                catch (NodeException e) when (e.Code == "media_operation_unsupported")
                {
                    throw new NodeException(NeedsMedia, $"{reason}, and the media worker behind {lease.ConnectionName} is too old to extract audio. Update it to the latest avenvail-media image, then test the connection.");
                }
                catch (NodeException e) when (e.Code == "media_no_audio")
                {
                    throw new NodeException(TranscriptionErrors.Unreadable, "The recording has no sound to transcribe.");
                }
                var length = new FileInfo(path).Length;
                if (length > limit || length != audio.Length)
                {
                    continue;
                }
                var name = Path.GetFileNameWithoutExtension(file.Name) + "." + format.Format;
                var note = string.Create(CultureInfo.InvariantCulture, $"{reason}: sent {kilobits} kbps {(format.Format == "mp3" ? "MP3" : "Opus")} audio ({Size(length)})");
                return new Prepared(new OutboundFile(name, format.MediaType, length, _ =>
                    Task.FromResult<Stream>(new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 81920, FileOptions.Asynchronous | FileOptions.SequentialScan))), scratch.Keep(), note);
            }
            throw TooLarge(file, seconds, limit, connectionName);
        }
        catch (NodeException e) when (e.Code == "connection_auth_failed")
        {
            throw new NodeException(NeedsMedia, $"{reason}, and the media worker refused its connection's API key ({lease.ConnectionName}). Fix the media connection to transcribe it.");
        }
    }

    /// <summary>Probes the streams of a container whose media type can't rule out video. Without a media worker it fails rather than guess.</summary>
    private async Task<MediaFacts> CheckStreamsAsync(OutboundFile file, string connectionName, CancellationToken ct)
    {
        var why = $"{file.MediaType} files can hold video as well as sound, so Avenvail checks them with the media worker before sending them to {connectionName}";
        await using var lease = await media.GetAsync<IMediaClient>(MediaProcessing.Probe, ct)
            ?? throw new NodeException(NeedsMedia,
                $"{why}, and it isn't set up: start it with docker compose --profile media up -d, then add an Avenvail Media connection as an admin. See https://docs.avenvail.dev/media.");
        try
        {
            return await lease.Client.ProbeAsync(file, ct);
        }
        catch (NodeException e) when (e.Code == "connection_auth_failed")
        {
            throw new NodeException(NeedsMedia, $"{why}, and it refused its connection's API key ({lease.ConnectionName}). Fix the media connection to transcribe it.");
        }
        catch (NodeException e) when (e.Retryable is false && !ct.IsCancellationRequested)
        {
            throw new NodeException(TranscriptionErrors.Unreadable, $"{why}, and it couldn't read this one, so nothing was sent: {e.Message}");
        }
    }

    private async Task<NodeException> MissingAudioAsync(string reason, CancellationToken ct)
    {
        await using var probe = await media.GetAsync<IMediaClient>(MediaProcessing.Probe, ct);
        return probe is null
            ? new NodeException(NeedsMedia,
                $"{reason}. Avenvail converts it with the media worker, which isn't set up: start it with docker compose --profile media up -d, then add an Avenvail Media connection as an admin. See https://docs.avenvail.dev/media.")
            : new NodeException(NeedsMedia,
                $"{reason}. Avenvail converts it with the media worker, but the one behind {probe.ConnectionName} is too old to extract audio. Update it to the latest avenvail-media image, then test the connection.");
    }

    private static NodeException TooLarge(OutboundFile file, double? seconds, long limit, string connectionName)
    {
        var length = seconds is { } s ? $", {Duration(s)} long," : "";
        return new NodeException(TranscriptionErrors.UploadTooLarge,
            $"The recording is {Size(file.Length)}{length} and its audio is still over the {Size(limit)} {connectionName} takes at 16 kbps, the lowest Avenvail uses. Nothing was cut: transcribe it with a connection that takes larger uploads, such as Avenvail Transcription.");
    }

    internal static string Size(long bytes) => bytes switch
    {
        >= 1000L * 1000 * 1000 => string.Create(CultureInfo.InvariantCulture, $"{bytes / 1e9:0.##} GB"),
        >= 1000 * 1000 => string.Create(CultureInfo.InvariantCulture, $"{bytes / 1e6:0.#} MB"),
        _ => string.Create(CultureInfo.InvariantCulture, $"{bytes / 1e3:0.#} KB"),
    };

    private static string Duration(double seconds)
    {
        var t = TimeSpan.FromSeconds(Math.Round(seconds));
        return t.TotalHours >= 1 ? $"{(int)t.TotalHours} h {t.Minutes} min" : $"{t.Minutes} min {t.Seconds} s";
    }

    private static void Delete(string path)
    {
        try
        {
            File.Delete(path);
        }
        catch (IOException)
        {
        }
    }

    /// <summary>Removes converted files a crash left behind.</summary>
    public void Sweep(TimeSpan olderThan)
    {
        var folder = working.Full(Folder);
        if (!Directory.Exists(folder))
        {
            return;
        }
        foreach (var path in Directory.EnumerateFiles(folder))
        {
            if (File.GetLastWriteTimeUtc(path) < DateTime.UtcNow - olderThan)
            {
                Delete(path);
            }
        }
    }
}
