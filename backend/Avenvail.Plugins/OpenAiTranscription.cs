using System.Net.Http.Headers;
using System.Text.Json.Nodes;
using Avenvail.Plugins.Connections;
using Avenvail.Plugins.Workflows;

namespace Avenvail.Plugins.Capabilities;

/// <summary>How much timing a speech server's <c>verbose_json</c> answers carry.</summary>
public enum TranscriptionTimestamps
{
    /// <summary>Text only: the server is asked for plain <c>json</c>.</summary>
    None,
    Segments,
    Words,
}

/// <summary>How a speech server translates to English, if it does.</summary>
public enum TranscriptionTranslation
{
    None,

    /// <summary>OpenAI's <c>/audio/translations</c>, as OpenAI, Groq and Speaches serve it.</summary>
    Endpoint,

    /// <summary>A <c>translate=true</c> field on <c>/audio/transcriptions</c>, as LocalAI and the whisper.cpp server take it.</summary>
    Field,
}

/// <param name="BaseUrl">The API's base address, usually ending in <c>/v1</c>.</param>
/// <param name="Model">Sent as <c>model</c>; servers that serve one model may ignore it. Empty leaves it out.</param>
/// <param name="MaxUploadBytes">The provider's documented upload limit, or null when it sets none.</param>
public sealed record OpenAiTranscriptionOptions(string BaseUrl, string? ApiKey, string? Model, TranscriptionTimestamps Timestamps, TranscriptionTranslation Translation, long? MaxUploadBytes);

/// <summary>
/// The audio API OpenAI defined (<c>/audio/transcriptions</c> and <c>/audio/translations</c>) that Groq, Speaches, LocalAI and the
/// whisper.cpp server copy. It answers in the request, so a job is submitted and completed at once; there is nothing to check on
/// or cancel afterwards.
/// </summary>
public sealed class OpenAiTranscriptionClient(HttpClient http, OpenAiTranscriptionOptions options) : ITranscriptionClient
{
    public const int MaxResultBytes = 16 * 1024 * 1024;

    /// <summary>The audio types OpenAI documents: flac, mp3, mp4, mpeg, mpga, m4a, ogg, wav and webm.</summary>
    public static readonly IReadOnlyCollection<string> AudioTypes =
    [
        "audio/flac", "audio/x-flac", "audio/mpeg", "audio/mp3", "audio/mp4", "audio/x-m4a", "audio/m4a", "audio/aac",
        "audio/ogg", "audio/opus", "audio/wav", "audio/x-wav", "audio/wave", "audio/vnd.wave", "audio/webm",
    ];

    private static readonly Dictionary<string, string> Extensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ["audio/flac"] = "flac",
        ["audio/x-flac"] = "flac",
        ["audio/mpeg"] = "mp3",
        ["audio/mp3"] = "mp3",
        ["audio/mp4"] = "m4a",
        ["audio/x-m4a"] = "m4a",
        ["audio/m4a"] = "m4a",
        ["audio/aac"] = "m4a",
        ["audio/ogg"] = "ogg",
        ["audio/opus"] = "ogg",
        ["audio/wav"] = "wav",
        ["audio/x-wav"] = "wav",
        ["audio/wave"] = "wav",
        ["audio/vnd.wave"] = "wav",
        ["audio/webm"] = "webm",
    };

    public IReadOnlyCollection<string>? MediaTypes => AudioTypes;

    public long? MaxUploadBytes => options.MaxUploadBytes;

    /// <summary>The features a server with these settings gives, for a connection type's <c>FeaturesOf</c>.</summary>
    public static IReadOnlyList<string> FeaturesFor(TranscriptionTimestamps timestamps, TranscriptionTranslation translation)
    {
        List<string> features = [SpeechTranscription.LanguageDetection];
        if (timestamps != TranscriptionTimestamps.None)
        {
            features.Add(SpeechTranscription.Segments);
        }
        if (timestamps == TranscriptionTimestamps.Words)
        {
            features.Add(SpeechTranscription.Words);
        }
        if (translation != TranscriptionTranslation.None)
        {
            features.Add(SpeechTranscription.Translate);
        }
        return features;
    }

    public async Task<TranscriptionJobStatus> SubmitAsync(TranscriptionRequest request, CancellationToken ct)
    {
        var translating = request.Translate && options.Translation != TranscriptionTranslation.None;
        var path = translating && options.Translation == TranscriptionTranslation.Endpoint ? "audio/translations" : "audio/transcriptions";
        var form = new MultipartFormDataContent();
        var file = Outbound.FileContent(request.File);
        file.Headers.ContentType = MediaTypeHeaderValue.TryParse(request.File.MediaType, out var type) ? type : new MediaTypeHeaderValue("application/octet-stream");
        form.Add(file, "file", FileName(request.File));
        if (!string.IsNullOrWhiteSpace(options.Model))
        {
            form.Add(new StringContent(options.Model.Trim()), "model");
        }
        var verbose = options.Timestamps != TranscriptionTimestamps.None;
        form.Add(new StringContent(verbose ? "verbose_json" : "json"), "response_format");
        if (!translating && request.Language is { Length: > 0 } language)
        {
            form.Add(new StringContent(language.Split('-')[0].ToLowerInvariant()), "language");
        }
        if (translating && options.Translation == TranscriptionTranslation.Field)
        {
            form.Add(new StringContent("true"), "translate");
        }
        if (verbose && !(translating && options.Translation == TranscriptionTranslation.Endpoint))
        {
            form.Add(new StringContent("segment"), "timestamp_granularities[]");
            if (options.Timestamps == TranscriptionTimestamps.Words)
            {
                form.Add(new StringContent("word"), "timestamp_granularities[]");
            }
        }
        using var message = new HttpRequestMessage(HttpMethod.Post, Join(options.BaseUrl, path)) { Content = form };
        if (!string.IsNullOrEmpty(options.ApiKey))
        {
            message.Headers.Authorization = new AuthenticationHeaderValue("Bearer", options.ApiKey);
        }
        HttpResponseMessage response;
        try
        {
            response = await http.SendAsync(message, HttpCompletionOption.ResponseHeadersRead, ct);
        }
        catch (Exception e) when (Outbound.Failure(e, ct) is { } failure)
        {
            throw failure;
        }
        using (response)
        {
            if ((int)response.StatusCode == 413)
            {
                throw Outbound.Classified(TranscriptionErrors.UploadTooLarge,
                    $"The service refused the recording as too large ({request.File.Length:N0} bytes). Lower the connection's max upload size to match the service.",
                    ExternalOutcome.Rejected, retryable: false);
            }
            await Outbound.EnsureSuccessAsync(response, ct, [400, 404, 413, 415, 422]);
            var body = await Outbound.ReadBodyAsync(response, MaxResultBytes, ct);
            var result = Parse(body, translating);
            return new TranscriptionJobStatus(request.IdempotencyKey, TranscriptionJobStates.Completed, 1, result);
        }
    }

    /// <summary>Nothing runs after the answer, so a job the engine is asked about is one it never knew.</summary>
    public Task<TranscriptionJobStatus> GetAsync(string jobId, CancellationToken ct) =>
        throw new NodeException(TranscriptionErrors.JobLost, "This service answers in the request and keeps no jobs.");

    public Task CancelAsync(string jobId, CancellationToken ct) => Task.CompletedTask;

    /// <summary>Maps a <c>json</c> or <c>verbose_json</c> answer, or plain text, into the contract.</summary>
    public static TranscriptionResult Parse(JsonNode? body, bool translated)
    {
        if (body is JsonValue value && value.TryGetValue<string>(out var plain))
        {
            return new TranscriptionResult(plain.Trim(), null, null, translated ? "en" : null, null, [], null);
        }
        if (body is not JsonObject json || json["text"] is not JsonValue textValue || !textValue.TryGetValue<string>(out var text))
        {
            throw Outbound.Classified("provider_invalid_response", "The service's answer has no transcript.", ExternalOutcome.Uncertain);
        }
        var language = WhisperLanguages.ToBcp47(Text(json["language"]));
        var duration = Number(json["duration"]) is double d and >= 0 ? d : (double?)null;
        var probability = Number(json["detected_language_probability"]) is double p and >= 0 and <= 1 ? p : (double?)null;
        var looseWords = Words(json["words"]);
        List<TranscriptionSegment> segments = [];
        if (json["segments"] is JsonArray items)
        {
            foreach (var item in items.OfType<JsonObject>())
            {
                if (Number(item["start"]) is not double start || Number(item["end"]) is not double end || Text(item["text"]) is not { } segmentText)
                {
                    continue;
                }
                var words = Words(item["words"]);
                segments.Add(new TranscriptionSegment(Math.Max(0, start), Math.Max(start, end), segmentText.Trim(), Text(item["speaker"]) is { Length: > 0 } speaker ? speaker : null,
                    null, words.Count > 0 ? words : null));
            }
        }
        if (looseWords.Count > 0 && segments.Count > 0 && segments.All(s => s.Words is null))
        {
            segments = Assign(segments, looseWords);
        }
        return new TranscriptionResult(text.Trim(), language, probability, translated ? "en" : language, duration, segments, null);
    }

    /// <summary>Gives each segment the words that start inside it; words past the last segment go to it.</summary>
    private static List<TranscriptionSegment> Assign(List<TranscriptionSegment> segments, List<TranscriptionWord> words)
    {
        var result = new List<TranscriptionSegment>(segments.Count);
        var next = 0;
        for (var i = 0; i < segments.Count; i++)
        {
            var last = i == segments.Count - 1;
            var mine = new List<TranscriptionWord>();
            while (next < words.Count && (last || words[next].Start < segments[i].End))
            {
                mine.Add(words[next++]);
            }
            result.Add(segments[i] with { Words = mine.Count > 0 ? mine : null });
        }
        return result;
    }

    private static List<TranscriptionWord> Words(JsonNode? node)
    {
        List<TranscriptionWord> words = [];
        if (node is not JsonArray items)
        {
            return words;
        }
        foreach (var item in items.OfType<JsonObject>())
        {
            if (Number(item["start"]) is double start && Number(item["end"]) is double end && (Text(item["word"]) ?? Text(item["text"])) is { } word && word.Trim().Length > 0)
            {
                var confidence = Number(item["probability"]) is double p and >= 0 and <= 1 ? p : (double?)null;
                words.Add(new TranscriptionWord(Math.Max(0, start), Math.Max(start, end), word.Trim(), confidence));
            }
        }
        return words;
    }

    private static string? Text(JsonNode? node) => node is JsonValue v && v.TryGetValue<string>(out var s) ? s : null;

    private static double? Number(JsonNode? node) =>
        node is JsonValue v && v.TryGetValue<double>(out var n) && double.IsFinite(n) ? n : null;

    private static string FileName(OutboundFile file)
    {
        var extension = Extensions.GetValueOrDefault(file.MediaType.Split(';')[0].Trim());
        var name = Path.GetFileNameWithoutExtension(file.Name);
        name = new string([.. name.Where(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_')]);
        return $"{(name.Length is > 0 and <= 60 ? name : "recording")}.{extension ?? Path.GetExtension(file.Name).TrimStart('.').ToLowerInvariant() switch { { Length: > 0 and <= 5 } e => e, _ => "bin" }}";
    }

    private static Uri Join(string baseUrl, string path) => new(baseUrl.TrimEnd('/') + "/" + path);
}

/// <summary>Whisper's languages, which speech servers name either by code or by English name.</summary>
public static class WhisperLanguages
{
    private static readonly Dictionary<string, string> ByName = new(StringComparer.OrdinalIgnoreCase)
    {
        ["english"] = "en",
        ["chinese"] = "zh",
        ["german"] = "de",
        ["spanish"] = "es",
        ["russian"] = "ru",
        ["korean"] = "ko",
        ["french"] = "fr",
        ["japanese"] = "ja",
        ["portuguese"] = "pt",
        ["turkish"] = "tr",
        ["polish"] = "pl",
        ["catalan"] = "ca",
        ["dutch"] = "nl",
        ["arabic"] = "ar",
        ["swedish"] = "sv",
        ["italian"] = "it",
        ["indonesian"] = "id",
        ["hindi"] = "hi",
        ["finnish"] = "fi",
        ["vietnamese"] = "vi",
        ["hebrew"] = "he",
        ["ukrainian"] = "uk",
        ["greek"] = "el",
        ["malay"] = "ms",
        ["czech"] = "cs",
        ["romanian"] = "ro",
        ["danish"] = "da",
        ["hungarian"] = "hu",
        ["tamil"] = "ta",
        ["norwegian"] = "no",
        ["thai"] = "th",
        ["urdu"] = "ur",
        ["croatian"] = "hr",
        ["bulgarian"] = "bg",
        ["lithuanian"] = "lt",
        ["latin"] = "la",
        ["maori"] = "mi",
        ["malayalam"] = "ml",
        ["welsh"] = "cy",
        ["slovak"] = "sk",
        ["telugu"] = "te",
        ["persian"] = "fa",
        ["latvian"] = "lv",
        ["bengali"] = "bn",
        ["serbian"] = "sr",
        ["azerbaijani"] = "az",
        ["slovenian"] = "sl",
        ["kannada"] = "kn",
        ["estonian"] = "et",
        ["macedonian"] = "mk",
        ["breton"] = "br",
        ["basque"] = "eu",
        ["icelandic"] = "is",
        ["armenian"] = "hy",
        ["nepali"] = "ne",
        ["mongolian"] = "mn",
        ["bosnian"] = "bs",
        ["kazakh"] = "kk",
        ["albanian"] = "sq",
        ["swahili"] = "sw",
        ["galician"] = "gl",
        ["marathi"] = "mr",
        ["punjabi"] = "pa",
        ["sinhala"] = "si",
        ["khmer"] = "km",
        ["shona"] = "sn",
        ["yoruba"] = "yo",
        ["somali"] = "so",
        ["afrikaans"] = "af",
        ["occitan"] = "oc",
        ["georgian"] = "ka",
        ["belarusian"] = "be",
        ["tajik"] = "tg",
        ["sindhi"] = "sd",
        ["gujarati"] = "gu",
        ["amharic"] = "am",
        ["yiddish"] = "yi",
        ["lao"] = "lo",
        ["uzbek"] = "uz",
        ["faroese"] = "fo",
        ["haitian creole"] = "ht",
        ["pashto"] = "ps",
        ["turkmen"] = "tk",
        ["nynorsk"] = "nn",
        ["maltese"] = "mt",
        ["sanskrit"] = "sa",
        ["luxembourgish"] = "lb",
        ["myanmar"] = "my",
        ["tibetan"] = "bo",
        ["tagalog"] = "tl",
        ["malagasy"] = "mg",
        ["assamese"] = "as",
        ["tatar"] = "tt",
        ["hawaiian"] = "haw",
        ["lingala"] = "ln",
        ["hausa"] = "ha",
        ["bashkir"] = "ba",
        ["javanese"] = "jv",
        ["sundanese"] = "su",
        ["cantonese"] = "yue",
        ["burmese"] = "my",
        ["valencian"] = "ca",
        ["flemish"] = "nl",
        ["haitian"] = "ht",
        ["letzeburgesch"] = "lb",
        ["pushto"] = "ps",
        ["panjabi"] = "pa",
        ["moldavian"] = "ro",
        ["moldovan"] = "ro",
        ["sinhalese"] = "si",
        ["castilian"] = "es",
        ["mandarin"] = "zh",
    };

    /// <summary>A BCP 47 tag for a code or English name, or null when it isn't one (such as "unknown").</summary>
    public static string? ToBcp47(string? language)
    {
        if (string.IsNullOrWhiteSpace(language))
        {
            return null;
        }
        var value = language.Trim();
        if (ByName.TryGetValue(value, out var code))
        {
            return code;
        }
        if (value.Equals("jw", StringComparison.OrdinalIgnoreCase))
        {
            return "jv";
        }
        return value.Length is 2 or 3 && value.All(char.IsAsciiLetter) ? value.ToLowerInvariant() : null;
    }
}
