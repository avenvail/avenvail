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
                try
                {
                    System.IO.File.Delete(path);
                }
                catch (IOException)
                {
                }
            }
            return ValueTask.CompletedTask;
        }
    }

    /// <summary>Why the recording can't go as it is, or null when it can.</summary>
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
    internal static IReadOnlyList<int> Ladder(double? seconds, long limit) =>
        seconds is { } s and > 0 ? [.. Bitrates.Where(k => Estimate(s, k) <= limit)] : Bitrates;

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
        if (Reason(file, client, connectionName) is not { } reason)
        {
            return new Prepared(file, null, null);
        }
        if (FormatFor(client.MediaTypes!) is not { } format)
        {
            throw new NodeException(TranscriptionErrors.Unreadable, $"{reason}, and it takes none of the audio formats Avenvail converts to (WebM, Ogg or MP3).");
        }
        await using var lease = await media.GetAsync<IMediaClient>(MediaProcessing.Audio, ct)
            ?? throw new NodeException(NeedsMedia,
                $"{reason}. Avenvail converts it with the media worker, which isn't set up: start it with docker compose --profile media up -d, then add an Avenvail Media connection as an admin. See https://docs.avenvail.dev/media.");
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
            if (ladder.Count == 0)
            {
                throw TooLarge(file, seconds, limit, connectionName);
            }
            Directory.CreateDirectory(working.Full(Folder));
            var path = working.Full($"{Folder}/{key}.{format.Format}");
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
                catch (NodeException e) when (e.Code == "media_no_audio")
                {
                    Delete(path);
                    throw new NodeException(TranscriptionErrors.Unreadable, "The recording has no sound to transcribe.");
                }
                catch
                {
                    Delete(path);
                    throw;
                }
                var length = new FileInfo(path).Length;
                if (length > limit || length != audio.Length)
                {
                    continue;
                }
                var name = Path.GetFileNameWithoutExtension(file.Name) + "." + format.Format;
                var note = string.Create(CultureInfo.InvariantCulture, $"{reason}: sent {kilobits} kbps {(format.Format == "mp3" ? "MP3" : "Opus")} audio ({Size(length)})");
                return new Prepared(new OutboundFile(name, format.MediaType, length, _ =>
                    Task.FromResult<Stream>(new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 81920, FileOptions.Asynchronous | FileOptions.SequentialScan))), path, note);
            }
            Delete(path);
            throw TooLarge(file, seconds, limit, connectionName);
        }
        catch (NodeException e) when (e.Code == "connection_auth_failed")
        {
            throw new NodeException(NeedsMedia, $"{reason}, and the media worker refused its connection's API key ({lease.ConnectionName}). Fix the media connection to transcribe it.");
        }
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
