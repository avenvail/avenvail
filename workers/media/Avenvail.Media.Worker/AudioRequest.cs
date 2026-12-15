using System.Globalization;

namespace Avenvail.Media.Worker;

/// <param name="Kilobits">From 8 to 192.</param>
/// <param name="MaxBytes">The largest output the caller can use, at most the worker's MEDIA_MAX_AUDIO_BYTES.</param>
public sealed record AudioRequest(string Format, int Kilobits, long MaxBytes)
{
    public static AudioRequest Parse(IQueryCollection query, long workerLimit)
    {
        var format = query["format"].ToString() is { Length: > 0 } f ? f : "webm";
        if (!Protocol.AudioFormats.Contains(format))
        {
            throw new WorkerException(400, "request_invalid", $"format is one of {string.Join(", ", Protocol.AudioFormats)}.");
        }
        var kilobits = query["bitrate"].ToString() switch
        {
            "" => 32,
            var b when int.TryParse(b, NumberStyles.Integer, CultureInfo.InvariantCulture, out var n) && n is >= 8 and <= 192 => n,
            _ => throw new WorkerException(400, "request_invalid", "bitrate is kilobits per second, from 8 to 192."),
        };
        var max = query["maxBytes"].ToString() switch
        {
            "" => workerLimit,
            var m when long.TryParse(m, NumberStyles.Integer, CultureInfo.InvariantCulture, out var n) && n > 0 => Math.Min(n, workerLimit),
            _ => throw new WorkerException(400, "request_invalid", "maxBytes is a positive number of bytes."),
        };
        return new AudioRequest(format, kilobits, max);
    }

    public static string MediaType(string format) => format switch
    {
        "mp3" => "audio/mpeg",
        "ogg" => "audio/ogg",
        _ => "audio/webm",
    };
}
