using System.Diagnostics;
using System.Globalization;
using Avenvail.Plugins.Capabilities;
using Avenvail.Plugins.Connections;
using Avenvail.Plugins.Workflows;

namespace Avenvail.Plugins.Ocr;

/// <summary>What the hosted OCR connection types share.</summary>
public static class CloudOcr
{
    public const string AddressPattern = @"^https?://\S+$";
    public const string AddressHelp = "Change only to use a proxy in front of the service.";

    /// <summary>Statuses hosted OCR services answer without reading the image.</summary>
    public static readonly int[] Refused = [400, 401, 403, 404, 413, 415, 422];

    private static readonly Dictionary<string, string> Names = new(StringComparer.OrdinalIgnoreCase)
    {
        ["image/png"] = "PNG",
        ["image/jpeg"] = "JPEG",
        ["image/webp"] = "WebP",
        ["image/gif"] = "GIF",
        ["image/bmp"] = "BMP",
        ["image/tiff"] = "TIFF",
        ["image/avif"] = "AVIF",
        [OcrMediaTypes.Pdf] = "PDF",
        [OcrMediaTypes.Docx] = "Word (DOCX)",
        [OcrMediaTypes.Xlsx] = "Excel (XLSX)",
        [OcrMediaTypes.Pptx] = "PowerPoint (PPTX)",
        ["application/vnd.oasis.opendocument.text"] = "ODT",
        ["application/vnd.oasis.opendocument.spreadsheet"] = "ODS",
        ["application/vnd.oasis.opendocument.presentation"] = "ODP",
        ["application/epub+zip"] = "EPUB",
        ["application/rtf"] = "RTF",
    };

    /// <summary>The images every hosted service here reads, plus PDF.</summary>
    public static readonly string[] ImagesAndPdf = [.. OcrMediaTypes.Images, OcrMediaTypes.Pdf];

    public static string Describe(string type) => Names.GetValueOrDefault(type, type);

    public static string Describe(IEnumerable<string> types)
    {
        var names = types.Select(t => Names.GetValueOrDefault(t, t)).Distinct().ToList();
        return names.Count <= 1 ? string.Join("", names) : string.Join(", ", names[..^1]) + " and " + names[^1];
    }

    /// <summary>The file's bytes, refusing one larger than <paramref name="maxBytes"/> before anything is sent.</summary>
    public static async Task<byte[]> ReadAsync(OcrRequest request, long maxBytes, string service, CancellationToken ct)
    {
        if (request.Length > maxBytes)
        {
            throw TooLarge(maxBytes, service);
        }
        using var buffer = new MemoryStream((int)Math.Max(0, request.Length));
        await request.Content.CopyToAsync(buffer, ct);
        if (buffer.Length > maxBytes)
        {
            throw TooLarge(maxBytes, service);
        }
        return buffer.ToArray();
    }

    private static NodeException TooLarge(long maxBytes, string service) =>
        Outbound.Classified("ocr_image_too_large", Invariant($"{service} reads files up to {maxBytes / (1024 * 1024)} MiB. Resize or compress the file first, or split the document."), ExternalOutcome.NotSent, retryable: false);

    /// <summary>Leaves base64's <c>+</c> unescaped, which the default encoder writes as six bytes.</summary>
    private static readonly System.Text.Json.JsonSerializerOptions Unescaped = new() { Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    public static byte[] JsonBytes(System.Text.Json.Nodes.JsonNode body) => System.Text.Encoding.UTF8.GetBytes(body.ToJsonString(Unescaped));

    public static ByteArrayContent JsonContent(System.Text.Json.Nodes.JsonNode body) => JsonContent(JsonBytes(body));

    public static ByteArrayContent JsonContent(byte[] json)
    {
        var content = new ByteArrayContent(json);
        content.Headers.ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue("application/json") { CharSet = "utf-8" };
        return content;
    }

    public static string DataUrl(OcrRequest request, byte[] bytes) => $"data:{request.MediaType};base64,{Convert.ToBase64String(bytes)}";

    /// <summary>The words' confidence, weighted by their length, or null without words.</summary>
    public static double? Confidence(IReadOnlyList<OcrWord> words)
    {
        var total = words.Sum(w => Math.Max(1, w.Text.Length));
        return total == 0 ? null : Math.Round(words.Sum(w => w.Confidence * Math.Max(1, w.Text.Length)) / total, 4);
    }

    /// <summary>Sends the request, classifying failures, with the statuses in <see cref="Refused"/> as not acted on.</summary>
    public static Task<HttpResponseMessage> SendAsync(HttpClient http, HttpRequestMessage request, CancellationToken ct) =>
        Outbound.SendAsync(http, request, ct, Refused);

    /// <summary>A step error for an answer the service sent that Avenvail can't use.</summary>
    public static NodeException Invalid(string service, string? why = null) =>
        Outbound.Classified("provider_invalid_response", why is null ? $"{service}'s answer couldn't be read." : $"{service}'s answer couldn't be read: {why}", ExternalOutcome.Uncertain);

    /// <summary>
    /// Waits between polls of a job the service runs in the background: <paramref name="after"/> when it asked for a
    /// delay, otherwise from half a second up to five. Fails with <c>ocr_timeout</c> once the step's time is up.
    /// </summary>
    public static async Task WaitAsync(int attempt, TimeSpan? after, Stopwatch elapsed, TimeSpan? limit, string service, CancellationToken ct)
    {
        var delay = after is { } a && a >= TimeSpan.Zero ? (a > TimeSpan.FromSeconds(10) ? TimeSpan.FromSeconds(10) : a)
            : attempt < 2 ? TimeSpan.FromMilliseconds(500) : TimeSpan.FromSeconds(Math.Min(5, attempt / 2));
        if (limit is { } l && elapsed.Elapsed + delay > l)
        {
            throw Outbound.Classified("ocr_timeout", $"{service} didn't finish reading the image in time.", ExternalOutcome.Uncertain);
        }
        await Task.Delay(delay, ct);
    }

    /// <summary>The pages' text, a blank line between pages.</summary>
    public static string JoinPages(IEnumerable<string> pages) => string.Join("\n\n", pages.Select(p => p.Trim()).Where(p => p.Length > 0));

    /// <summary>Lines of text from words that carry line numbers.</summary>
    public static string Text(IEnumerable<OcrWord> words) =>
        string.Join('\n', words.GroupBy(w => w.Line).OrderBy(g => g.Key).Select(g => string.Join(' ', g.Select(w => w.Text))));

    public static int Pixels(double value) => (int)Math.Round(value, MidpointRounding.AwayFromZero);

    public static string Invariant(FormattableString value) => value.ToString(CultureInfo.InvariantCulture);
}
