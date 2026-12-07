using System.ComponentModel.DataAnnotations;
using System.Diagnostics;
using System.Net.Http.Headers;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Avenvail.Plugins.Capabilities;
using Avenvail.Plugins.Connections;
using Avenvail.Plugins.Workflows;

namespace Avenvail.Plugins.Ocr;

public sealed class MistralOcrConnection : ConnectionTypeDescriptor<MistralOcrConnection.Settings>
{
    public const string DefaultBaseUrl = "https://api.mistral.ai/v1";
    public const string DefaultModel = "mistral-ocr-latest";
    public const long MaxImageBytes = 20 * 1024 * 1024;

    public sealed record Settings(
        [property: Setting("API key", Help = "From Mistral AI Studio, under API keys. Encrypted, and never shown again."), Required, Secret, MaxLength(500)] string ApiKey,
        [property: Setting("Model", Help = "The OCR model. mistral-ocr-latest follows Mistral's newest.", Placeholder = DefaultModel), MaxLength(200)] string? Model = null,
        [property: Setting("Address", Help = CloudOcr.AddressHelp), Advanced, MaxLength(500), RegularExpression(CloudOcr.AddressPattern)] string BaseUrl = DefaultBaseUrl);

    public override string Id => "avenvail.ocr.mistral";
    public override string Name => "Mistral OCR";
    public override string Description => "Documents to Markdown, keeping layout";
    public override string Icon => "i-lucide-cloud";
    public override string? Logo => "i-simple-icons-mistralai";
    public override string Category => ConnectionCategories.Ocr;
    public override string? SetupUrl => "https://console.mistral.ai/api-keys";
    public override IReadOnlyList<string> Keywords => ["ocr", "mistral", "document ai", "text recognition", "hosted"];
    public override IReadOnlyList<ProvidedCapability> Provides => [new(TextRecognition.CapabilityId, TextRecognition.CapabilityVersion, [])];

    public override IReadOnlyList<ConnectionPreset> Presets =>
    [
        new("mistral-ocr", "Mistral OCR", "Documents to Markdown, keeping layout", "i-lucide-cloud", new JsonObject(), ConnectionHosting.Hosted)
        {
            DocsPath = "/ocr/hosted#mistral-ocr",
            Logo = "i-simple-icons-mistralai",
            SetupUrl = "https://console.mistral.ai/api-keys",
            Keywords = ["ocr", "mistral", "document ai", "text recognition", "hosted"],
            Setup = "Create an API key in Mistral AI Studio. Reads images and PDFs up to 20 MiB. Text comes back as Markdown, so tables keep their rows and columns.",
        },
    ];

    public override TimeSpan Timeout => TimeSpan.FromMinutes(2);
    public override int MaxRequestBytes => 32 * 1024 * 1024;
    public override int MaxResponseBytes => 16 * 1024 * 1024;

    protected override Uri? EndpointOf(Settings settings) => new(settings.BaseUrl);
}

public sealed partial class MistralOcrConnectionType : IConnectionType<MistralOcrConnection.Settings>
{
    public const string Service = "Mistral OCR";

    public object CreateClient(ConnectionContext<MistralOcrConnection.Settings> connection, Capability capability) => new Client(connection);

    /// <summary>Lists the models, which reads nothing and costs nothing.</summary>
    public async Task<ConnectionTestResult> TestAsync(ConnectionContext<MistralOcrConnection.Settings> connection, CancellationToken ct)
    {
        var client = new Client(connection);
        using var request = client.Request(HttpMethod.Get, "models");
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
            var reachable = new ConnectionCheck(ConnectionChecks.Reachable, "Reachable", CheckStatus.Passed, "Mistral answered.");
            if ((int)response.StatusCode is 401 or 403)
            {
                return new ConnectionTestResult([reachable, new ConnectionCheck(ConnectionChecks.Auth, "API key", CheckStatus.Failed, "Mistral refused the API key.")]);
            }
            if (!response.IsSuccessStatusCode)
            {
                return new ConnectionTestResult([new ConnectionCheck(ConnectionChecks.Reachable, "Reachable", CheckStatus.Failed, CloudOcr.Invariant($"Mistral answered {(int)response.StatusCode}. Check the address."))]);
            }
            var checks = new List<ConnectionCheck> { reachable, new(ConnectionChecks.Auth, "API key", CheckStatus.Passed, "Mistral accepted the API key.") };
            var model = client.Model;
            var ids = (await Outbound.ReadJsonAsync(response, 4 * 1024 * 1024, ct))?["data"] is JsonArray data
                ? data.OfType<JsonObject>().SelectMany(m => new[] { (string?)m["id"] }.Concat(m["aliases"] is JsonArray a ? a.Select(x => (string?)x) : [])).OfType<string>().ToHashSet(StringComparer.Ordinal)
                : [];
            if (ids.Count > 0)
            {
                checks.Add(ids.Contains(model)
                    ? new ConnectionCheck(ConnectionChecks.Model, "Model", CheckStatus.Passed, $"{model} is available.")
                    : new ConnectionCheck(ConnectionChecks.Model, "Model", CheckStatus.Warning, $"Mistral doesn't list {model} for this key. Check the model name."));
            }
            return new ConnectionTestResult(checks);
        }
    }

    [GeneratedRegex(@"!\[[^\]]*\]\([^)]*\)")]
    private static partial Regex ImageLink();

    [GeneratedRegex(@"\n{3,}")]
    private static partial Regex BlankLines();

    /// <summary>The pages' Markdown without links to the images Mistral cut out, which Avenvail doesn't ask for.</summary>
    internal static string Text(JsonNode body) =>
        body["pages"] is JsonArray pages
            ? BlankLines().Replace(ImageLink().Replace(string.Join("\n\n", pages.OfType<JsonObject>().Select(p => (string?)p["markdown"] ?? "")), ""), "\n\n").Trim()
            : throw CloudOcr.Invalid(Service, "it has no pages.");

    internal sealed class Client(ConnectionContext<MistralOcrConnection.Settings> connection) : IOcrClient
    {
        private readonly Uri _base = new(connection.Settings.BaseUrl.TrimEnd('/') + "/");

        public string Model => string.IsNullOrWhiteSpace(connection.Settings.Model) ? MistralOcrConnection.DefaultModel : connection.Settings.Model.Trim();

        private static readonly string[] Types = [.. CloudOcr.ImagesAndPdf, "image/avif"];

        public IReadOnlyList<string> DefaultLanguages => [];

        public IReadOnlyCollection<string>? MediaTypes => Types;

        public Task<IReadOnlyList<OcrLanguage>> ListLanguagesAsync(CancellationToken ct) => Task.FromResult<IReadOnlyList<OcrLanguage>>([]);

        public HttpRequestMessage Request(HttpMethod method, string path)
        {
            var request = new HttpRequestMessage(method, new Uri(_base, path));
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", connection.Settings.ApiKey);
            return request;
        }

        public JsonObject Body(OcrRequest request, byte[] image) => new()
        {
            ["model"] = Model,
            ["document"] = OcrMediaTypes.IsImage(request.MediaType)
                ? new JsonObject { ["type"] = "image_url", ["image_url"] = CloudOcr.DataUrl(request, image) }
                : new JsonObject { ["type"] = "document_url", ["document_url"] = CloudOcr.DataUrl(request, image) },
            ["include_image_base64"] = false,
        };

        public async Task<OcrResult> RecognizeAsync(OcrRequest request, CancellationToken ct)
        {
            var elapsed = Stopwatch.StartNew();
            var image = await CloudOcr.ReadAsync(request, MistralOcrConnection.MaxImageBytes, Service, ct);
            using var message = Request(HttpMethod.Post, "ocr");
            message.Content = CloudOcr.JsonContent(Body(request, image));
            using var response = await CloudOcr.SendAsync(connection.Http, message, ct);
            var body = await Outbound.ReadJsonAsync(response, 16 * 1024 * 1024, ct) ?? throw CloudOcr.Invalid(Service);
            return Read(body, request, elapsed.Elapsed);
        }

        internal static OcrResult Read(JsonNode body, OcrRequest request, TimeSpan duration)
        {
            var pages = body["pages"] as JsonArray;
            if (!OcrMediaTypes.IsImage(request.MediaType))
            {
                return new OcrResult(Text(body), null, [], [], 0, 0, duration) { Pages = pages?.Count };
            }
            var page = pages?.FirstOrDefault()?["dimensions"];
            return new OcrResult(Text(body), null, [], [], (int?)page?["width"] ?? request.Width ?? 0, (int?)page?["height"] ?? request.Height ?? 0, duration) { Pages = 1 };
        }
    }
}
