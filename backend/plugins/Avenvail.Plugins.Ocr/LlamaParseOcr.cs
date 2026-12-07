using System.ComponentModel.DataAnnotations;
using System.Diagnostics;
using System.Net.Http.Headers;
using System.Text.Json.Nodes;
using Avenvail.Plugins.Capabilities;
using Avenvail.Plugins.Connections;
using Avenvail.Plugins.Workflows;

namespace Avenvail.Plugins.Ocr;

public enum LlamaParseRegion
{
    NorthAmerica,
    Europe,
}

public enum LlamaParseTier
{
    Fast,
    CostEffective,
    Agentic,
    AgenticPlus,
}

public sealed class LlamaParseConnection : ConnectionTypeDescriptor<LlamaParseConnection.Settings>
{
    public const long MaxImageBytes = 30 * 1024 * 1024;

    public sealed record Settings(
        [property: Setting("API key", Help = "From LlamaCloud, under API keys. Encrypted, and never shown again."), Required, Secret, MaxLength(500)] string ApiKey,
        [property: Setting("Region", Help = "Where your LlamaCloud account lives."),
            Choice(LlamaParseRegion.NorthAmerica, "North America", Help = "cloud.llamaindex.ai"),
            Choice(LlamaParseRegion.Europe, "Europe", Help = "cloud.eu.llamaindex.ai")] LlamaParseRegion Region = LlamaParseRegion.NorthAmerica,
        [property: Setting("Tier", Help = "How much model help each page gets. Higher tiers read hard images better and cost more credits."),
            Choice(LlamaParseTier.Fast, "Fast", Help = "Plain text extraction, the fewest credits."),
            Choice(LlamaParseTier.CostEffective, "Cost effective", Help = "Model-assisted parsing for everyday images."),
            Choice(LlamaParseTier.Agentic, "Agentic", Help = "For complex layouts, handwriting and charts."),
            Choice(LlamaParseTier.AgenticPlus, "Agentic Plus", Help = "The most accurate, for the hardest images.")] LlamaParseTier Tier = LlamaParseTier.CostEffective,
        [property: Setting("Address", Help = CloudOcr.AddressHelp, Placeholder = "Region default"), Advanced, MaxLength(500), RegularExpression(CloudOcr.AddressPattern)] string? Url = null);

    public override string Id => "avenvail.ocr.llamaparse";
    public override string Name => "LlamaParse";
    public override string Description => "Layout-aware parsing of complex documents";
    public override string Icon => "i-lucide-cloud";
    public override string? Logo => "i-lucide-file-search";
    public override string Category => ConnectionCategories.Ocr;
    public override string? SetupUrl => "https://cloud.llamaindex.ai/api-key";
    public override IReadOnlyList<string> Keywords => ["ocr", "llamaparse", "llamaindex", "llamacloud", "document parsing", "hosted"];
    public override IReadOnlyList<ProvidedCapability> Provides => [new(TextRecognition.CapabilityId, TextRecognition.CapabilityVersion, [])];

    public override IReadOnlyList<ConnectionPreset> Presets =>
    [
        new("llamaparse", "LlamaParse", "Layout-aware parsing of complex documents", "i-lucide-cloud", new JsonObject(), ConnectionHosting.Hosted)
        {
            DocsPath = "/ocr/hosted#llamaparse",
            Logo = "i-lucide-file-search",
            SetupUrl = "https://cloud.llamaindex.ai/api-key",
            Keywords = ["ocr", "llamaparse", "llamaindex", "llamacloud", "document parsing", "hosted"],
            Setup = "Create an API key in LlamaCloud and choose the Region your account is in. Reads images, PDFs and Office, OpenDocument, EPUB and RTF files. Each page uses credits by tier.",
        },
    ];

    public override TimeSpan Timeout => TimeSpan.FromMinutes(1);
    public override int MaxResponseBytes => 16 * 1024 * 1024;
    public override int MaxRequestBytes => 32 * 1024 * 1024;

    protected override Uri? EndpointOf(Settings settings) => Base(settings);

    public static Uri Base(Settings settings) => new((string.IsNullOrWhiteSpace(settings.Url)
        ? settings.Region == LlamaParseRegion.Europe ? "https://api.cloud.eu.llamaindex.ai" : "https://api.cloud.llamaindex.ai"
        : settings.Url.Trim()).TrimEnd('/') + "/");

    public static string TierOf(LlamaParseTier tier) => tier switch
    {
        LlamaParseTier.Fast => "fast",
        LlamaParseTier.Agentic => "agentic",
        LlamaParseTier.AgenticPlus => "agentic_plus",
        _ => "cost_effective",
    };
}

public sealed class LlamaParseConnectionType : IConnectionType<LlamaParseConnection.Settings>
{
    public const string Service = "LlamaParse";

    public object CreateClient(ConnectionContext<LlamaParseConnection.Settings> connection, Capability capability) => new Client(connection);

    /// <summary>Lists one parse job, which parses nothing and costs no credits.</summary>
    public async Task<ConnectionTestResult> TestAsync(ConnectionContext<LlamaParseConnection.Settings> connection, CancellationToken ct)
    {
        var client = new Client(connection);
        using var request = client.Request(HttpMethod.Get, "api/v2/parse?page_size=1");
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
            var reachable = new ConnectionCheck(ConnectionChecks.Reachable, "Reachable", CheckStatus.Passed, "LlamaCloud answered.");
            if ((int)response.StatusCode is 401 or 403)
            {
                return new ConnectionTestResult([reachable, new ConnectionCheck(ConnectionChecks.Auth, "API key", CheckStatus.Failed,
                    "LlamaCloud refused the API key. Check that the Region matches your account.")]);
            }
            if (!response.IsSuccessStatusCode)
            {
                return new ConnectionTestResult([new ConnectionCheck(ConnectionChecks.Reachable, "Reachable", CheckStatus.Failed, CloudOcr.Invariant($"LlamaCloud answered {(int)response.StatusCode}. Check the address."))]);
            }
            return new ConnectionTestResult([reachable, new ConnectionCheck(ConnectionChecks.Auth, "API key", CheckStatus.Passed, "LlamaCloud accepted the API key.")]);
        }
    }

    internal sealed class Client(ConnectionContext<LlamaParseConnection.Settings> connection) : IOcrClient
    {
        private readonly Uri _base = LlamaParseConnection.Base(connection.Settings);

        /// <summary>The file types Avenvail sends, by the name LlamaParse needs to pick a parser.</summary>
        internal static readonly Dictionary<string, string> Extensions = new(StringComparer.OrdinalIgnoreCase)
        {
            ["image/png"] = "png",
            ["image/jpeg"] = "jpg",
            ["image/webp"] = "webp",
            ["image/gif"] = "gif",
            ["image/bmp"] = "bmp",
            [OcrMediaTypes.Pdf] = "pdf",
            [OcrMediaTypes.Docx] = "docx",
            [OcrMediaTypes.Xlsx] = "xlsx",
            [OcrMediaTypes.Pptx] = "pptx",
            ["application/vnd.oasis.opendocument.text"] = "odt",
            ["application/vnd.oasis.opendocument.spreadsheet"] = "ods",
            ["application/vnd.oasis.opendocument.presentation"] = "odp",
            ["application/epub+zip"] = "epub",
            ["application/rtf"] = "rtf",
        };

        public IReadOnlyList<string> DefaultLanguages => [];

        public IReadOnlyCollection<string>? MediaTypes => Extensions.Keys;

        public Task<IReadOnlyList<OcrLanguage>> ListLanguagesAsync(CancellationToken ct) => Task.FromResult<IReadOnlyList<OcrLanguage>>([]);

        public HttpRequestMessage Request(HttpMethod method, string path)
        {
            var request = new HttpRequestMessage(method, new Uri(_base, path));
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", connection.Settings.ApiKey);
            return request;
        }

        public JsonObject Configuration() => new() { ["tier"] = LlamaParseConnection.TierOf(connection.Settings.Tier), ["version"] = "latest" };

        public async Task<OcrResult> RecognizeAsync(OcrRequest request, CancellationToken ct)
        {
            var elapsed = Stopwatch.StartNew();
            var image = await CloudOcr.ReadAsync(request, LlamaParseConnection.MaxImageBytes, Service, ct);
            string job;
            using (var upload = Request(HttpMethod.Post, "api/v2/parse/upload"))
            {
                var extension = Extensions.GetValueOrDefault(request.MediaType, request.MediaType.Split('/').Last());
                var form = new MultipartFormDataContent
                {
                    { new StringContent(Configuration().ToJsonString()), "configuration" },
                };
                var file = new ByteArrayContent(image);
                file.Headers.ContentType = MediaTypeHeaderValue.TryParse(request.MediaType, out var type) ? type : new MediaTypeHeaderValue("application/octet-stream");
                form.Add(file, "file", $"{(OcrMediaTypes.IsImage(request.MediaType) ? "image" : "document")}.{extension}");
                upload.Content = form;
                using var response = await CloudOcr.SendAsync(connection.Http, upload, ct);
                var created = await Outbound.ReadJsonAsync(response, 64 * 1024, ct);
                job = (string?)created?["id"] ?? (string?)created?["job"]?["id"] ?? throw CloudOcr.Invalid(Service, "it gave no job id.");
            }
            for (var attempt = 0; ; attempt++)
            {
                await CloudOcr.WaitAsync(attempt, null, elapsed, request.Timeout, Service, ct);
                using var poll = Request(HttpMethod.Get, $"api/v2/parse/{Uri.EscapeDataString(job)}?expand=text_full");
                using var response = await CloudOcr.SendAsync(connection.Http, poll, ct);
                var body = await Outbound.ReadJsonAsync(response, 16 * 1024 * 1024, ct) ?? throw CloudOcr.Invalid(Service);
                switch ((string?)body["job"]?["status"])
                {
                    case "COMPLETED":
                        return new OcrResult(((string?)body["text_full"] ?? "").Trim(), null, [], [], request.Width ?? 0, request.Height ?? 0, elapsed.Elapsed);
                    case "FAILED" or "CANCELLED":
                        throw Outbound.Classified("ocr_failed", "LlamaParse couldn't read the file.", ExternalOutcome.Rejected,
                            detail: Outbound.Sanitize((string?)body["job"]?["error_message"]));
                }
            }
        }
    }
}
