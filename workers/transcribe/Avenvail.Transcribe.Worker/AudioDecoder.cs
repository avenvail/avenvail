using System.Globalization;
using System.Text.Json;
using Avenvail.Workers.Shared;

namespace Avenvail.Transcribe.Worker;

/// <param name="Demuxer">The format ffmpeg is told to read the file as, so it never guesses again.</param>
/// <param name="Duration">What the file's metadata claims, in seconds. Decoding checks it.</param>
public sealed record Probe(string Demuxer, double? Duration);

/// <summary>Reads recordings with ffprobe and ffmpeg: local files only, in formats on the allowlist only.</summary>
public sealed class AudioDecoder(WorkerSettings settings)
{
    public const int SampleRate = 16000;

    /// <summary>Decoded samples are 32-bit floats, as whisper reads them.</summary>
    public const int BytesPerSecond = SampleRate * sizeof(float);

    /// <summary>The most a decode can write for a limit: ffmpeg stops one second past it, whatever the file claims.</summary>
    public static long MaxDecodedBytes(TimeSpan limit) => (long)Math.Ceiling((limit.TotalSeconds + 2) * BytesPerSecond);

    public static readonly TimeSpan ProbeTimeout = TimeSpan.FromSeconds(30);

    /// <summary>Decoding never takes longer than the recording plays, so a decode that does is stuck.</summary>
    public static TimeSpan DecodeTimeout(TimeSpan limit) => limit + TimeSpan.FromMinutes(2);

    public string Version { get; private set; } = "ffmpeg";

    public async Task StartAsync(CancellationToken ct)
    {
        var version = await RunAsync(settings.Ffmpeg, ["-hide_banner", "-version"], "", ProbeTimeout, ct);
        var first = version.Split('\n', 2)[0].Split(' ');
        Version = first is ["ffmpeg", "version", var v, ..] ? $"ffmpeg {v}" : "ffmpeg";
        await RunAsync(settings.Ffprobe, ["-hide_banner", "-version"], "", ProbeTimeout, ct);
    }

    public async Task<Probe> ProbeAsync(string input, CancellationToken ct)
    {
        var json = await RunAsync(settings.Ffprobe,
            ["-v", "error", "-hide_banner", .. MediaFormats.InputRestrictions, "-print_format", "json", "-show_format", "-show_streams", "file:" + input], input, ProbeTimeout, ct);
        return Parse(json);
    }

    internal static Probe Parse(string json)
    {
        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;
        if (!root.TryGetProperty("format", out var format) || Text(format, "format_name") is not { Length: > 0 } formatName)
        {
            throw new TranscribeException(422, "media_unreadable", "ffprobe didn't recognize the file.");
        }
        var demuxer = formatName.Split(',')[0];
        if (!MediaFormats.Demuxers.Contains(demuxer))
        {
            throw new TranscribeException(422, "format_not_allowed", "The file's format isn't one this worker reads.");
        }
        var streams = root.TryGetProperty("streams", out var list) && list.ValueKind == JsonValueKind.Array ? list.EnumerateArray().ToList() : [];
        var audio = streams.Where(s => Text(s, "codec_type") == "audio").ToList();
        if (audio.Count == 0)
        {
            throw new TranscribeException(422, "no_audio", "The file has no sound to transcribe.");
        }
        var duration = Seconds(format) ?? audio.Select(Seconds).Max();
        return new Probe(demuxer, duration);
    }

    /// <summary>
    /// Decodes the first audio stream to 16 kHz mono samples on scratch space. ffmpeg stops a moment past the limit, so a
    /// file whose metadata understates its length is caught by what it actually decodes to, never cut silently.
    /// </summary>
    /// <returns>The number of samples decoded.</returns>
    public async Task<long> DecodeAsync(Probe probe, string input, string output, TimeSpan limit, Action<double> progress, CancellationToken ct)
    {
        var stop = (limit + TimeSpan.FromSeconds(1)).TotalSeconds.ToString("0.###", CultureInfo.InvariantCulture);
        IReadOnlyList<string> arguments =
        [
            "-nostdin", "-v", "error", "-hide_banner", "-threads", "2",
            .. MediaFormats.InputRestrictions, "-f", probe.Demuxer, "-i", "file:" + input,
            "-map", "0:a:0", "-vn", "-sn", "-dn", "-ac", "1", "-ar", SampleRate.ToString(CultureInfo.InvariantCulture),
            "-t", stop, "-fs", MaxDecodedBytes(limit).ToString(CultureInfo.InvariantCulture), "-f", "f32le", "-y", "file:" + output,
        ];
        using var watching = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var watcher = probe.Duration is { } expected && expected > 0
            ? WatchAsync(output, expected * BytesPerSecond, progress, watching.Token)
            : Task.CompletedTask;
        try
        {
            await RunAsync(settings.Ffmpeg, arguments, input, DecodeTimeout(limit), ct);
        }
        finally
        {
            await watching.CancelAsync();
            await watcher;
        }
        var samples = new FileInfo(output) is { Exists: true } file ? file.Length / sizeof(float) : 0;
        if (samples > limit.TotalSeconds * SampleRate)
        {
            throw TooLong(limit);
        }
        return samples;
    }

    public static TranscribeException TooLong(TimeSpan limit) =>
        new(422, "too_long", $"The recording is longer than the {Describe(limit)} limit.");

    internal static string Describe(TimeSpan duration) => duration switch
    {
        { TotalHours: >= 1 } when duration.Minutes == 0 && duration.Seconds == 0 => $"{duration.TotalHours:0.#}-hour",
        { TotalMinutes: >= 1 } when duration.Seconds == 0 => $"{duration.TotalMinutes:0}-minute",
        _ => $"{duration.TotalSeconds:0}-second",
    };

    private static async Task WatchAsync(string output, double expectedBytes, Action<double> progress, CancellationToken ct)
    {
        try
        {
            while (!ct.IsCancellationRequested)
            {
                await Task.Delay(500, ct);
                if (new FileInfo(output) is { Exists: true } file)
                {
                    progress(Math.Min(1, file.Length / expectedBytes));
                }
            }
        }
        catch (OperationCanceledException)
        {
        }
    }

    /// <summary>Runs a tool; its error output is never logged, since it can name the file's metadata.</summary>
    private static async Task<string> RunAsync(string tool, IReadOnlyList<string> arguments, string input, TimeSpan timeout, CancellationToken ct)
    {
        ToolResult result;
        using var limited = CancellationTokenSource.CreateLinkedTokenSource(ct);
        limited.CancelAfter(timeout);
        try
        {
            result = await ToolProcess.RunAsync(new ToolCommand(tool, arguments) { MaxOutputChars = 4 * 1024 * 1024 }, limited.Token);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            throw new TranscribeException(422, "media_unreadable", $"{Path.GetFileName(tool)} didn't finish reading the file within {timeout.TotalMinutes:0.#} minutes.");
        }
        catch (ToolOutputTooLargeException)
        {
            throw new TranscribeException(422, "media_unreadable", $"{Path.GetFileName(tool)} wrote more than the worker reads.");
        }
        catch (ToolStartException)
        {
            throw new TranscribeException(500, "engine_failed", $"{Path.GetFileName(tool)} didn't start.");
        }
        if (result.ExitCode != 0)
        {
            var reason = result.Reason;
            if (input.Length > 0)
            {
                reason = reason.Replace("file:" + input, "input", StringComparison.Ordinal).Replace(input, "input", StringComparison.Ordinal);
            }
            throw new TranscribeException(422, "media_unreadable", $"{Path.GetFileName(tool)} couldn't read the file: {(reason.Length <= 300 ? reason : reason[..300])}");
        }
        return result.Output;
    }

    private static string? Text(JsonElement element, string name) =>
        element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;

    private static double? Seconds(JsonElement element) =>
        Text(element, "duration") is { } text && double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out var s) && double.IsFinite(s) && s > 0
            ? s < 1e7 ? s : throw new TranscribeException(422, "media_unreadable", "The file claims an impossible length.")
            : null;
}
