using System.ComponentModel.DataAnnotations;
using System.Diagnostics;
using System.Text.Json.Nodes;
using Avenvail.Plugins.Capabilities;
using Avenvail.Plugins.Connections;
using Avenvail.Plugins.Workflows;

namespace Avenvail.Plugins.Ocr;

public sealed class AzureDocumentIntelligenceConnection : ConnectionTypeDescriptor<AzureDocumentIntelligenceConnection.Settings>
{
    public const string DefaultModel = "prebuilt-read";
    public const string DefaultApiVersion = "2024-11-30";
    public const long MaxImageBytes = 20 * 1024 * 1024;

    public sealed record Settings(
        [property: Setting("Endpoint", Help = "Your Document Intelligence resource's endpoint, such as https://NAME.cognitiveservices.azure.com.", Placeholder = "https://NAME.cognitiveservices.azure.com"), Required, MaxLength(500), RegularExpression(CloudOcr.AddressPattern)] string Endpoint,
        [property: Setting("API key", Help = "Either key from the resource's Keys and Endpoint page. Encrypted, and never shown again."), Required, Secret, MaxLength(500)] string ApiKey,
        [property: Setting("Model", Help = "prebuilt-read reads printed and handwritten text. prebuilt-layout also finds tables.", Placeholder = DefaultModel), Advanced, MaxLength(200), RegularExpression(@"^[A-Za-z0-9][A-Za-z0-9._~-]*$")] string? Model = null,
        [property: Setting("API version", Placeholder = DefaultApiVersion), Advanced, MaxLength(40), RegularExpression(@"^\d{4}-\d{2}-\d{2}(-preview)?$")] string? ApiVersion = null);

    public override string Id => "avenvail.ocr.azure-document-intelligence";
    public override string Name => "Azure Document Intelligence";
    public override string Description => "Scans, PDFs and Office files";
    public override string Icon => "i-lucide-cloud";
    public override string? Logo => "i-simple-icons-microsoftazure";
    public override string Category => ConnectionCategories.Ocr;
    public override string? SetupUrl => "https://portal.azure.com/#create/Microsoft.CognitiveServicesFormRecognizer";
    public override IReadOnlyList<string> Keywords => ["ocr", "azure", "microsoft", "form recognizer", "read", "document intelligence", "hosted"];
    public override IReadOnlyList<ProvidedCapability> Provides => [new(TextRecognition.CapabilityId, TextRecognition.CapabilityVersion, [])];

    public override IReadOnlyList<ConnectionPreset> Presets =>
    [
        new("azure-document-intelligence", "Azure Document Intelligence", "Scans, PDFs and Office files", "i-lucide-cloud", new JsonObject(), ConnectionHosting.Hosted)
        {
            DocsPath = "/ocr/hosted#azure-document-intelligence",
            Logo = "i-simple-icons-microsoftazure",
            SetupUrl = "https://portal.azure.com/#create/Microsoft.CognitiveServicesFormRecognizer",
            Keywords = ["ocr", "azure", "microsoft", "form recognizer", "read", "document intelligence", "hosted"],
            Setup = "Create a Document Intelligence resource, then copy its endpoint and a key from Keys and Endpoint. Reads PNG, JPEG and BMP images, PDFs and Word, Excel and PowerPoint files.",
        },
    ];

    public override TimeSpan Timeout => TimeSpan.FromMinutes(1);
    public override int MaxRequestBytes => 32 * 1024 * 1024;
    public override int MaxResponseBytes => 16 * 1024 * 1024;

    protected override Uri? EndpointOf(Settings settings) => new(settings.Endpoint);
}

public sealed class AzureDocumentIntelligenceConnectionType : IConnectionType<AzureDocumentIntelligenceConnection.Settings>
{
    public const string Service = "Azure Document Intelligence";

    public object CreateClient(ConnectionContext<AzureDocumentIntelligenceConnection.Settings> connection, Capability capability) => new Client(connection);

    /// <summary>Reads the model's description, which analyzes nothing.</summary>
    public async Task<ConnectionTestResult> TestAsync(ConnectionContext<AzureDocumentIntelligenceConnection.Settings> connection, CancellationToken ct)
    {
        var client = new Client(connection);
        using var request = client.Request(HttpMethod.Get, $"documentintelligence/documentModels/{client.Model}");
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
            var reachable = new ConnectionCheck(ConnectionChecks.Reachable, "Reachable", CheckStatus.Passed, "Azure answered.");
            var status = (int)response.StatusCode;
            if (status is 401 or 403)
            {
                return new ConnectionTestResult([reachable, new ConnectionCheck(ConnectionChecks.Auth, "API key", CheckStatus.Failed, "Azure refused the API key. Use a key of this resource.")]);
            }
            if (status == 404)
            {
                var body = Outbound.IsJson(response.Content.Headers.ContentType) ? await Outbound.ReadJsonAsync(response, 64 * 1024, ct) : null;
                return body?["error"] is JsonObject
                    ? new ConnectionTestResult([reachable, new ConnectionCheck(ConnectionChecks.Auth, "API key", CheckStatus.Passed, "Azure accepted the API key."),
                        new ConnectionCheck(ConnectionChecks.Model, "Model", CheckStatus.Failed, $"This resource has no model called {client.Model}.")])
                    : new ConnectionTestResult([new ConnectionCheck(ConnectionChecks.Reachable, "Reachable", CheckStatus.Failed, "This address isn't a Document Intelligence endpoint. Copy it from the resource's Keys and Endpoint page.")]);
            }
            if (!response.IsSuccessStatusCode)
            {
                return new ConnectionTestResult([new ConnectionCheck(ConnectionChecks.Reachable, "Reachable", CheckStatus.Failed, CloudOcr.Invariant($"Azure answered {status}. Check the endpoint and API version."))]);
            }
            return new ConnectionTestResult([reachable,
                new ConnectionCheck(ConnectionChecks.Auth, "API key", CheckStatus.Passed, "Azure accepted the API key."),
                new ConnectionCheck(ConnectionChecks.Model, "Model", CheckStatus.Passed, $"{client.Model} is available.")]);
        }
    }

    /// <summary>The first page's words, in pixels, numbered by the line whose text spans them.</summary>
    internal static (IReadOnlyList<OcrWord> Words, int Width, int Height) Words(JsonObject analysis, int? width, int? height)
    {
        if ((analysis["pages"] as JsonArray)?.FirstOrDefault() is not JsonObject page)
        {
            return ([], width ?? 0, height ?? 0);
        }
        var pageWidth = (double?)page["width"] ?? 0;
        var pageHeight = (double?)page["height"] ?? 0;
        var pixels = (string?)page["unit"] is null or "pixel";
        var scaleX = pixels || pageWidth <= 0 || width is null ? 1 : width.Value / pageWidth;
        var scaleY = pixels || pageHeight <= 0 || height is null ? 1 : height.Value / pageHeight;
        var lines = (page["lines"] as JsonArray ?? []).OfType<JsonObject>()
            .Select((l, i) => (Index: i, Spans: (l["spans"] as JsonArray ?? []).OfType<JsonObject>().Select(s => ((int?)s["offset"] ?? 0, (int?)s["length"] ?? 0)).ToList()))
            .ToList();
        var words = new List<OcrWord>();
        var previous = 0;
        foreach (var word in (page["words"] as JsonArray ?? []).OfType<JsonObject>())
        {
            var text = (string?)word["content"] ?? "";
            if (text.Length == 0)
            {
                continue;
            }
            var offset = (int?)word["span"]?["offset"];
            var line = offset is { } o ? lines.FirstOrDefault(l => l.Spans.Any(s => o >= s.Item1 && o < s.Item1 + s.Item2), (previous, [])).Index : previous;
            previous = line;
            var polygon = (word["polygon"] as JsonArray ?? []).Select(v => (double?)v ?? 0).ToList();
            var xs = polygon.Where((_, i) => i % 2 == 0).Select(x => x * scaleX).DefaultIfEmpty(0).ToList();
            var ys = polygon.Where((_, i) => i % 2 == 1).Select(y => y * scaleY).DefaultIfEmpty(0).ToList();
            words.Add(new OcrWord(text, (double?)word["confidence"] ?? 0,
                CloudOcr.Pixels(xs.Min()), CloudOcr.Pixels(ys.Min()), CloudOcr.Pixels(xs.Max() - xs.Min()), CloudOcr.Pixels(ys.Max() - ys.Min()), line));
        }
        return (words, pixels ? CloudOcr.Pixels(pageWidth) : width ?? 0, pixels ? CloudOcr.Pixels(pageHeight) : height ?? 0);
    }

    internal sealed class Client(ConnectionContext<AzureDocumentIntelligenceConnection.Settings> connection) : IOcrClient
    {
        private static readonly string[] Types = ["image/png", "image/jpeg", "image/bmp", OcrMediaTypes.Pdf, OcrMediaTypes.Docx, OcrMediaTypes.Xlsx, OcrMediaTypes.Pptx];

        private readonly Uri _base = new(connection.Settings.Endpoint.TrimEnd('/') + "/");

        public string Model => string.IsNullOrWhiteSpace(connection.Settings.Model) ? AzureDocumentIntelligenceConnection.DefaultModel : connection.Settings.Model.Trim();

        private string ApiVersion => string.IsNullOrWhiteSpace(connection.Settings.ApiVersion) ? AzureDocumentIntelligenceConnection.DefaultApiVersion : connection.Settings.ApiVersion.Trim();

        public IReadOnlyList<string> DefaultLanguages => [];

        public IReadOnlyCollection<string>? MediaTypes => Types;

        public Task<IReadOnlyList<OcrLanguage>> ListLanguagesAsync(CancellationToken ct) => Task.FromResult<IReadOnlyList<OcrLanguage>>([]);

        public HttpRequestMessage Request(HttpMethod method, string path) => Authorized(new HttpRequestMessage(method, new Uri(_base, $"{path}?api-version={Uri.EscapeDataString(ApiVersion)}")));

        private HttpRequestMessage Authorized(HttpRequestMessage request)
        {
            request.Headers.TryAddWithoutValidation("Ocp-Apim-Subscription-Key", connection.Settings.ApiKey);
            return request;
        }

        public async Task<OcrResult> RecognizeAsync(OcrRequest request, CancellationToken ct)
        {
            var elapsed = Stopwatch.StartNew();
            var image = await CloudOcr.ReadAsync(request, AzureDocumentIntelligenceConnection.MaxImageBytes, Service, ct);
            Uri operation;
            TimeSpan? after;
            using (var message = Request(HttpMethod.Post, $"documentintelligence/documentModels/{Model}:analyze"))
            {
                message.Content = CloudOcr.JsonContent(new JsonObject { ["base64Source"] = Convert.ToBase64String(image) });
                using var response = await CloudOcr.SendAsync(connection.Http, message, ct);
                operation = response.Headers.TryGetValues("Operation-Location", out var values) && Uri.TryCreate(values.FirstOrDefault(), UriKind.Absolute, out var location)
                    ? location
                    : throw CloudOcr.Invalid(Service, "it gave no Operation-Location.");
                after = response.Headers.RetryAfter?.Delta;
            }
            for (var attempt = 0; ; attempt++)
            {
                await CloudOcr.WaitAsync(attempt, after, elapsed, request.Timeout, Service, ct);
                using var poll = Authorized(new HttpRequestMessage(HttpMethod.Get, operation));
                using var response = await CloudOcr.SendAsync(connection.Http, poll, ct);
                after = response.Headers.RetryAfter?.Delta;
                var body = await Outbound.ReadJsonAsync(response, 16 * 1024 * 1024, ct) as JsonObject ?? throw CloudOcr.Invalid(Service);
                switch ((string?)body["status"])
                {
                    case "succeeded":
                        return Read(body, request, elapsed.Elapsed);
                    case "failed" or "canceled":
                        throw Outbound.Classified("ocr_failed", "Azure Document Intelligence couldn't read the file.", ExternalOutcome.Rejected,
                            detail: Outbound.Sanitize((string?)body["error"]?["innererror"]?["message"] ?? (string?)body["error"]?["message"]));
                }
            }
        }

        internal static OcrResult Read(JsonObject body, OcrRequest request, TimeSpan duration)
        {
            var analysis = body["analyzeResult"] as JsonObject ?? throw CloudOcr.Invalid(Service, "it has no analyzeResult.");
            var languages = (analysis["languages"] as JsonArray ?? []).Select(l => (string?)l?["locale"]).OfType<string>().Distinct().ToList();
            if (!OcrMediaTypes.IsImage(request.MediaType))
            {
                var pages = (analysis["pages"] as JsonArray)?.Count;
                return new OcrResult((string?)analysis["content"] ?? "", null, [], languages, 0, 0, duration) { Pages = pages };
            }
            var (words, width, height) = Words(analysis, request.Width, request.Height);
            return new OcrResult((string?)analysis["content"] ?? CloudOcr.Text(words), CloudOcr.Confidence(words), words, languages, width, height, duration) { Pages = 1 };
        }
    }
}
