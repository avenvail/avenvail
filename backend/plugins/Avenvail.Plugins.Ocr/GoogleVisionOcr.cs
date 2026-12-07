using System.ComponentModel.DataAnnotations;
using System.Diagnostics;
using System.Text.Json.Nodes;
using Avenvail.Plugins.Capabilities;
using Avenvail.Plugins.Connections;
using Avenvail.Plugins.Workflows;

namespace Avenvail.Plugins.Ocr;

public sealed class GoogleVisionConnection : ConnectionTypeDescriptor<GoogleVisionConnection.Settings>
{
    public const string DefaultBaseUrl = "https://vision.googleapis.com/v1";
    /// <summary>
    /// Google takes files up to 20 MB, but sent inline as base64 they must fit its 10 MB JSON request limit, which
    /// leaves about 7 MiB of file.
    /// </summary>
    public const long MaxImageBytes = 7 * 1024 * 1024;

    /// <summary>Google's limit on a JSON request, checked on the encoded request before it is sent.</summary>
    public const int MaxJsonBytes = 10_000_000;

    /// <summary>The PDF pages one files:annotate request may name.</summary>
    public const int PagesPerRequest = 5;

    /// <summary>The PDF pages read before stopping, each batch of five a separate request.</summary>
    public const int MaxPages = 50;

    public sealed record Settings(
        [property: Setting("API key", Help = "A Google Cloud API key allowed to use the Cloud Vision API. Encrypted, and never shown again."), Required, Secret, MaxLength(500)] string ApiKey,
        [property: Setting("Address", Help = CloudOcr.AddressHelp), Advanced, MaxLength(500), RegularExpression(CloudOcr.AddressPattern)] string BaseUrl = DefaultBaseUrl);

    public override string Id => "avenvail.ocr.google-vision";
    public override string Name => "Google Cloud Vision";
    public override string Description => "Text in photos and screenshots";
    public override string Icon => "i-lucide-cloud";
    public override string? Logo => "i-simple-icons-googlecloud";
    public override string Category => ConnectionCategories.Ocr;
    public override string? SetupUrl => "https://console.cloud.google.com/apis/credentials";
    public override IReadOnlyList<string> Keywords => ["ocr", "google", "gcp", "cloud vision", "text detection", "hosted"];
    public override IReadOnlyList<ProvidedCapability> Provides => [new(TextRecognition.CapabilityId, TextRecognition.CapabilityVersion, [])];

    public override IReadOnlyList<ConnectionPreset> Presets =>
    [
        new("google-vision", "Google Cloud Vision", "Text in photos and screenshots", "i-lucide-cloud", new JsonObject(), ConnectionHosting.Hosted)
        {
            DocsPath = "/ocr/hosted#google-cloud-vision",
            Logo = "i-simple-icons-googlecloud",
            SetupUrl = "https://console.cloud.google.com/apis/credentials",
            Keywords = ["ocr", "google", "gcp", "cloud vision", "text detection", "hosted"],
            Setup = "Turn on the Cloud Vision API in a Google Cloud project with billing, then create an API key restricted to it. Reads images and PDFs up to 7 MiB, and the first 50 pages of a PDF.",
        },
    ];

    public override TimeSpan Timeout => TimeSpan.FromMinutes(2);
    public override int MaxRequestBytes => 32 * 1024 * 1024;
    public override int MaxResponseBytes => 16 * 1024 * 1024;

    protected override Uri? EndpointOf(Settings settings) => new(settings.BaseUrl);
}

public sealed class GoogleVisionConnectionType : IConnectionType<GoogleVisionConnection.Settings>
{
    public const string Service = "Google Cloud Vision";

    private static readonly HashSet<string> KeyProblems = new(StringComparer.Ordinal)
    {
        "API_KEY_INVALID", "API_KEY_SERVICE_BLOCKED", "API_KEY_HTTP_REFERRER_BLOCKED", "API_KEY_IP_ADDRESS_BLOCKED", "SERVICE_DISABLED", "BILLING_DISABLED", "CONSUMER_INVALID",
    };

    public object CreateClient(ConnectionContext<GoogleVisionConnection.Settings> connection, Capability capability) => new Client(connection);

    /// <summary>Sends an empty batch, which reads no image and isn't billed but still checks the key and the API.</summary>
    public async Task<ConnectionTestResult> TestAsync(ConnectionContext<GoogleVisionConnection.Settings> connection, CancellationToken ct)
    {
        var client = new Client(connection);
        using var request = client.Annotate(new JsonObject { ["requests"] = new JsonArray() });
        HttpResponseMessage response;
        try
        {
            response = await connection.Http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct);
        }
        catch (Exception e) when (Outbound.Failure(e, ct) is { } failure)
        {
            return new ConnectionTestResult([new ConnectionCheck(ConnectionChecks.Reachable, "Reachable", CheckStatus.Failed, failure.Message)]);
        }
        using (response)
        {
            var reachable = new ConnectionCheck(ConnectionChecks.Reachable, "Reachable", CheckStatus.Passed, "Google answered.");
            var status = (int)response.StatusCode;
            if (response.IsSuccessStatusCode)
            {
                return new ConnectionTestResult([reachable, new ConnectionCheck(ConnectionChecks.Auth, "API key", CheckStatus.Passed, "Google accepted the API key for the Cloud Vision API.")]);
            }
            JsonNode? body = null;
            try
            {
                body = await Outbound.ReadJsonAsync(response, 64 * 1024, ct);
            }
            catch (NodeException)
            {
            }
            var reason = Reason(body);
            if (status is 401 or 403 || (reason is not null && KeyProblems.Contains(reason)))
            {
                return new ConnectionTestResult([reachable, new ConnectionCheck(ConnectionChecks.Auth, "API key", CheckStatus.Failed, reason switch
                {
                    "SERVICE_DISABLED" => "The Cloud Vision API isn't turned on for this key's project. Turn it on in the Google Cloud console.",
                    "BILLING_DISABLED" => "The key's project has no billing account. Cloud Vision needs one, even within the free tier.",
                    "API_KEY_SERVICE_BLOCKED" => "The API key isn't allowed to use the Cloud Vision API. Add it to the key's API restrictions.",
                    _ => "Google refused the API key.",
                })]);
            }
            if (status == 400 && body?["error"] is not null)
            {
                return new ConnectionTestResult([reachable, new ConnectionCheck(ConnectionChecks.Auth, "API key", CheckStatus.Passed, "Google accepted the API key for the Cloud Vision API.")]);
            }
            return new ConnectionTestResult([new ConnectionCheck(ConnectionChecks.Reachable, "Reachable", CheckStatus.Failed, CloudOcr.Invariant($"Google answered {status}. Check the address."))]);
        }
    }

    private static string? Reason(JsonNode? body) =>
        body?["error"]?["details"] is JsonArray details ? details.Select(d => (string?)d?["reason"]).FirstOrDefault(r => r is not null) : null;

    /// <summary>The words of Google's full text annotation, numbered by the line breaks Google detected.</summary>
    internal static IReadOnlyList<OcrWord> Words(JsonObject annotation)
    {
        var words = new List<OcrWord>();
        var line = 0;
        foreach (var block in (annotation["pages"] as JsonArray ?? []).SelectMany(p => p?["blocks"] as JsonArray ?? []))
        {
            foreach (var paragraph in block?["paragraphs"] as JsonArray ?? [])
            {
                var paragraphWords = paragraph?["words"] as JsonArray ?? [];
                foreach (var word in paragraphWords.OfType<JsonObject>())
                {
                    var symbols = (word["symbols"] as JsonArray ?? []).OfType<JsonObject>().ToList();
                    var text = string.Concat(symbols.Select(s => (string?)s["text"]));
                    var vertices = (word["boundingBox"]?["vertices"] as JsonArray ?? []).OfType<JsonObject>().Select(v => ((int?)v["x"] ?? 0, (int?)v["y"] ?? 0)).ToList();
                    if (text.Length > 0)
                    {
                        var (left, top, right, bottom) = vertices.Count == 0 ? (0, 0, 0, 0) : (vertices.Min(v => v.Item1), vertices.Min(v => v.Item2), vertices.Max(v => v.Item1), vertices.Max(v => v.Item2));
                        words.Add(new OcrWord(text, (double?)word["confidence"] ?? 0, left, top, right - left, bottom - top, line));
                    }
                    var end = (string?)symbols.LastOrDefault()?["property"]?["detectedBreak"]?["type"];
                    if (end is "EOL_SURE_SPACE" or "LINE_BREAK" or "HYPHEN")
                    {
                        line++;
                    }
                }
                if (words.Count > 0 && words[^1].Line == line)
                {
                    line++;
                }
            }
        }
        return words;
    }

    internal sealed class Client(ConnectionContext<GoogleVisionConnection.Settings> connection) : IOcrClient
    {
        private readonly Uri _base = new(connection.Settings.BaseUrl.TrimEnd('/') + "/");

        public IReadOnlyList<string> DefaultLanguages => [];

        public IReadOnlyCollection<string>? MediaTypes => CloudOcr.ImagesAndPdf;

        public Task<IReadOnlyList<OcrLanguage>> ListLanguagesAsync(CancellationToken ct) => Task.FromResult<IReadOnlyList<OcrLanguage>>([]);

        public HttpRequestMessage Annotate(JsonObject body, string method = "images:annotate")
        {
            var json = CloudOcr.JsonBytes(body);
            if (json.Length > GoogleVisionConnection.MaxJsonBytes)
            {
                throw Outbound.Classified("ocr_image_too_large", "The file is too large for Google Cloud Vision once encoded: requests are limited to 10 MB. Compress the file first, or use another connection.",
                    ExternalOutcome.NotSent, retryable: false);
            }
            var request = new HttpRequestMessage(HttpMethod.Post, new Uri(_base, "./" + method)) { Content = CloudOcr.JsonContent(json) };
            request.Headers.TryAddWithoutValidation("x-goog-api-key", connection.Settings.ApiKey);
            return request;
        }

        /// <summary>Scene text detection for sparse text, dense document detection for the rest.</summary>
        public static JsonObject Body(OcrRequest request, byte[] image) => new()
        {
            ["requests"] = new JsonArray(new JsonObject
            {
                ["image"] = new JsonObject { ["content"] = Convert.ToBase64String(image) },
                ["features"] = Features(request),
            }),
        };

        private static JsonArray Features(OcrRequest request) =>
            new(new JsonObject { ["type"] = request.Preset == OcrPreset.Sparse ? "TEXT_DETECTION" : "DOCUMENT_TEXT_DETECTION" });

        /// <summary>
        /// A files:annotate request for pages <paramref name="first"/> to <paramref name="last"/>. The first request names
        /// none, so Google reads the first five, or fewer when the PDF is shorter, and says how many there are.
        /// </summary>
        public static JsonObject FileBody(OcrRequest request, byte[] file, int first, int last)
        {
            var annotate = new JsonObject
            {
                ["inputConfig"] = new JsonObject { ["content"] = Convert.ToBase64String(file), ["mimeType"] = request.MediaType },
                ["features"] = Features(request),
            };
            if (first > 1)
            {
                annotate["pages"] = new JsonArray([.. Enumerable.Range(first, last - first + 1).Select(p => (JsonNode)p)]);
            }
            return new JsonObject { ["requests"] = new JsonArray(annotate) };
        }

        public async Task<OcrResult> RecognizeAsync(OcrRequest request, CancellationToken ct)
        {
            var elapsed = Stopwatch.StartNew();
            var image = await CloudOcr.ReadAsync(request, GoogleVisionConnection.MaxImageBytes, Service, ct);
            if (!OcrMediaTypes.IsImage(request.MediaType))
            {
                return await ReadDocumentAsync(request, image, elapsed, ct);
            }
            using var message = Annotate(Body(request, image));
            using var response = await CloudOcr.SendAsync(connection.Http, message, ct);
            var body = await Outbound.ReadJsonAsync(response, 16 * 1024 * 1024, ct);
            return Read(body, request, elapsed.Elapsed);
        }

        /// <summary>
        /// Reads the PDF five pages at a time, as files:annotate allows, up to <see cref="GoogleVisionConnection.MaxPages"/>.
        /// Every page asked for must come back, blank or not; a batch missing one fails rather than reporting it read.
        /// </summary>
        private async Task<OcrResult> ReadDocumentAsync(OcrRequest request, byte[] file, Stopwatch elapsed, CancellationToken ct)
        {
            var pages = new SortedDictionary<int, string>();
            var languages = new List<string>();
            int? total = null;
            for (var first = 1; first <= Math.Min(total ?? GoogleVisionConnection.PagesPerRequest, GoogleVisionConnection.MaxPages); first += GoogleVisionConnection.PagesPerRequest)
            {
                var last = Math.Min(first + GoogleVisionConnection.PagesPerRequest - 1, Math.Min(total ?? int.MaxValue, GoogleVisionConnection.MaxPages));
                using var message = Annotate(FileBody(request, file, first, last), "files:annotate");
                using var response = await CloudOcr.SendAsync(connection.Http, message, ct);
                var body = await Outbound.ReadJsonAsync(response, 16 * 1024 * 1024, ct);
                var batch = ReadFile(body, first);
                total ??= batch.Total ?? throw CloudOcr.Invalid(Service, "it didn't say how many pages the PDF has.");
                var expected = Enumerable.Range(first, Math.Min(last, total.Value) - first + 1).ToList();
                var missing = expected.Where(p => !batch.Pages.ContainsKey(p)).ToList();
                if (missing.Count > 0)
                {
                    throw CloudOcr.Invalid(Service, CloudOcr.Invariant($"it returned no result for page {string.Join(", ", missing)}."));
                }
                foreach (var page in expected)
                {
                    pages[page] = batch.Pages[page];
                }
                languages.AddRange(batch.Languages);
            }
            return new OcrResult(CloudOcr.JoinPages(pages.Values), null, [], [.. languages.Distinct()], 0, 0, elapsed.Elapsed)
            {
                Pages = pages.Count,
                PageCount = total,
            };
        }

        /// <summary>
        /// Each page's text by page number, empty for a blank page, the languages found, and the PDF's page count.
        /// Pages without a number are taken in order from <paramref name="first"/>.
        /// </summary>
        internal static (IReadOnlyDictionary<int, string> Pages, IReadOnlyList<string> Languages, int? Total) ReadFile(JsonNode? body, int first = 1)
        {
            var file = (body?["responses"] as JsonArray)?.FirstOrDefault() as JsonObject ?? throw CloudOcr.Invalid(Service);
            if (file["error"] is JsonObject error)
            {
                throw Failed(error);
            }
            var pages = new Dictionary<int, string>();
            var languages = new List<string>();
            var index = 0;
            foreach (var page in (file["responses"] as JsonArray ?? []).OfType<JsonObject>())
            {
                if (page["error"] is JsonObject pageError)
                {
                    throw Failed(pageError);
                }
                var number = (int?)page["context"]?["pageNumber"] ?? first + index;
                index++;
                if (page["fullTextAnnotation"] is JsonObject annotation)
                {
                    pages[number] = (string?)annotation["text"] ?? CloudOcr.Text(Words(annotation));
                    languages.AddRange(((annotation["pages"] as JsonArray)?.FirstOrDefault()?["property"]?["detectedLanguages"] as JsonArray ?? [])
                        .Select(l => (string?)l?["languageCode"]).OfType<string>());
                }
                else
                {
                    pages[number] = "";
                }
            }
            return (pages, languages, (int?)file["totalPages"]);
        }

        private static NodeException Failed(JsonObject error) =>
            Outbound.Classified("ocr_" + ((string?)error["status"] ?? "failed").ToLowerInvariant(), "Google Cloud Vision couldn't read the file.", ExternalOutcome.Rejected,
                detail: Outbound.Sanitize((string?)error["message"]));

        internal static OcrResult Read(JsonNode? body, OcrRequest request, TimeSpan duration)
        {
            var result = (body?["responses"] as JsonArray)?.FirstOrDefault() as JsonObject ?? throw CloudOcr.Invalid(Service);
            if (result["error"] is JsonObject error)
            {
                throw Failed(error);
            }
            if (result["fullTextAnnotation"] is not JsonObject annotation)
            {
                return new OcrResult("", null, [], [], request.Width ?? 0, request.Height ?? 0, duration);
            }
            var words = Words(annotation);
            var page = (annotation["pages"] as JsonArray)?.FirstOrDefault();
            var languages = (page?["property"]?["detectedLanguages"] as JsonArray ?? []).Select(l => (string?)l?["languageCode"]).OfType<string>().ToList();
            return new OcrResult((string?)annotation["text"] ?? CloudOcr.Text(words), CloudOcr.Confidence(words), words, languages,
                (int?)page?["width"] ?? request.Width ?? 0, (int?)page?["height"] ?? request.Height ?? 0, duration);
        }
    }
}
