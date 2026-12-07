using System.ComponentModel.DataAnnotations;
using System.Globalization;
using System.Net.Http.Headers;
using System.Text.Json.Nodes;
using Avenvail.Plugins.Capabilities;
using Avenvail.Plugins.Connections;
using Avenvail.Plugins.Workflows;

namespace Avenvail.Plugins.Ocr;

public sealed class AvenvailOcrConnection : ConnectionTypeDescriptor<AvenvailOcrConnection.Settings>
{
    public const string ComposeAddress = "http://avenvail-ocr:8080";
    public const string LanguagesPattern = @"^\s*[a-z]{3}(_[a-z]+)?(\s*[+,]\s*[a-z]{3}(_[a-z]+)?){0,4}\s*$";

    public sealed record Settings(
        [property: Setting("Worker address", Help = "Where Avenvail reaches the OCR worker. With Docker Compose it's http://avenvail-ocr:8080."), Required, MaxLength(2000), RegularExpression(@"^https?://\S+$")] string Url,
        [property: Setting("API key", Help = "The worker's OCR_TOKEN. Encrypted, and never shown again."), Required, Secret, MaxLength(500)] string ApiKey,
        [property: Setting("Default language", Help = "Tesseract language codes, such as eng, or eng+deu for more than one. Steps can choose their own.", Placeholder = "eng"), MaxLength(100), RegularExpression(LanguagesPattern)] string? DefaultLanguage = null);

    public override string Id => "avenvail.ocr.worker";
    public override string Name => "Avenvail OCR";
    public override string Description => "Private text recognition on your server";
    public override string Icon => "i-lucide-scan-text";
    public override string Category => ConnectionCategories.Ocr;
    public override string? SetupUrl => "https://docs.avenvail.dev/ocr";
    public override IReadOnlyList<string> Keywords => ["ocr", "tesseract", "text recognition", "scan", "screenshots"];
    public override IReadOnlyList<ProvidedCapability> Provides => [new(TextRecognition.CapabilityId, TextRecognition.CapabilityVersion, [TextRecognition.Preprocessing, TextRecognition.Languages])];
    public override TimeSpan Timeout => TimeSpan.FromMinutes(2);
    public override int MaxRequestBytes => 32 * 1024 * 1024;
    public override int MaxResponseBytes => 16 * 1024 * 1024;

    public override IReadOnlyList<ConnectionPreset> Presets =>
    [
        new("avenvail-ocr", "Avenvail OCR", "Private text recognition on your server", "i-lucide-scan-text", new JsonObject { ["url"] = ComposeAddress }, ConnectionHosting.Local)
        {
            DocsPath = "/ocr",
            SetupUrl = "https://docs.avenvail.dev/ocr",
            Keywords = ["ocr", "tesseract", "text recognition", "scan", "screenshots"],
            Setup = "Runs Tesseract in a container next to Avenvail, so images never leave your server. Start it with docker compose --profile ocr up -d, then use its AVENVAIL_OCR_TOKEN value as the API key.",
        },
    ];

    protected override Uri? EndpointOf(Settings settings) => new(new Uri(settings.Url).GetLeftPart(UriPartial.Authority));

    public static IReadOnlyList<string> LanguagesOf(string? value) =>
        string.IsNullOrWhiteSpace(value) ? ["eng"] : [.. value.Split(['+', ','], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)];
}

public sealed class AvenvailOcrConnectionType : IConnectionType<AvenvailOcrConnection.Settings>
{
    public const int Protocol = 1;
    public const int MaxManifestBytes = 256 * 1024;
    public const int MaxResultBytes = 16 * 1024 * 1024;

    public object CreateClient(ConnectionContext<AvenvailOcrConnection.Settings> connection, Capability capability) => new Client(connection);

    public async Task<ConnectionTestResult> TestAsync(ConnectionContext<AvenvailOcrConnection.Settings> connection, CancellationToken ct)
    {
        var client = new Client(connection);
        JsonNode manifest;
        try
        {
            manifest = await client.ManifestAsync(ct);
        }
        catch (NodeException e) when (e.Code == "connection_auth_failed")
        {
            return new ConnectionTestResult([
                new ConnectionCheck(ConnectionChecks.Reachable, "Reachable", CheckStatus.Passed, "The worker answered."),
                new ConnectionCheck(ConnectionChecks.Auth, "API key", CheckStatus.Failed, "The worker refused the API key. Use the value of its OCR_TOKEN."),
            ]);
        }
        var checks = new List<ConnectionCheck>
        {
            new(ConnectionChecks.Reachable, "Reachable", CheckStatus.Passed, "The worker answered."),
            new(ConnectionChecks.Auth, "API key", CheckStatus.Passed, "The worker accepted the API key."),
        };
        var id = (string?)manifest["id"];
        var protocol = (int?)manifest["protocol"];
        var version = (string?)manifest["version"] ?? "unknown";
        checks.Add(id == "avenvail.ocr" && protocol == Protocol
            ? new ConnectionCheck("compatible", "Compatible", CheckStatus.Passed, $"Avenvail OCR {version}, {(string?)manifest["engine"] ?? "tesseract"}.")
            : new ConnectionCheck("compatible", "Compatible", CheckStatus.Failed, id == "avenvail.ocr"
                ? $"The worker speaks version {protocol} of the OCR protocol, and this Avenvail speaks {Protocol}. Run matching versions."
                : "This address isn't an Avenvail OCR worker."));
        var installed = Client.Languages(manifest).Select(l => l.Code).ToHashSet();
        var wanted = AvenvailOcrConnection.LanguagesOf(connection.Settings.DefaultLanguage);
        var missing = wanted.Where(l => !installed.Contains(l)).ToList();
        checks.Add(missing.Count == 0
            ? new ConnectionCheck(ConnectionChecks.Model, "Languages", CheckStatus.Passed, $"Installed: {string.Join(", ", installed.Order(StringComparer.Ordinal))}.")
            : new ConnectionCheck(ConnectionChecks.Model, "Languages", CheckStatus.Failed,
                $"The worker doesn't have {string.Join(", ", missing)}. It has {string.Join(", ", installed.Order(StringComparer.Ordinal))}. Add language data to the worker, or change the default language."));
        if (manifest["limits"] is JsonObject limits)
        {
            var bytes = (long?)limits["maxImageBytes"] ?? 0;
            var pixels = (long?)limits["maxPixels"] ?? 0;
            checks.Add(new ConnectionCheck("limits", "Limits", CheckStatus.Passed, string.Create(CultureInfo.InvariantCulture,
                $"Images up to {bytes / (1024.0 * 1024):0.#} MiB and {pixels / 1_000_000.0:0.#} megapixels, {(int?)limits["concurrency"] ?? 1} at a time, {(int?)limits["timeoutSeconds"] ?? 0} seconds each."), Optional: true));
        }
        return new ConnectionTestResult(checks);
    }

    internal sealed class Client(ConnectionContext<AvenvailOcrConnection.Settings> connection) : IOcrClient
    {
        private readonly Uri _base = new(connection.Settings.Url.TrimEnd('/') + "/");

        public IReadOnlyList<string> DefaultLanguages => AvenvailOcrConnection.LanguagesOf(connection.Settings.DefaultLanguage);

        public async Task<JsonNode> ManifestAsync(CancellationToken ct)
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, new Uri(_base, "v1/manifest"));
            using var response = await SendAsync(request, ct);
            return await Outbound.ReadJsonAsync(response, MaxManifestBytes, ct)
                ?? throw Outbound.Classified("provider_invalid_response", "The worker's manifest is empty.", ExternalOutcome.Rejected);
        }

        public async Task<IReadOnlyList<OcrLanguage>> ListLanguagesAsync(CancellationToken ct) => Languages(await ManifestAsync(ct));

        internal static IReadOnlyList<OcrLanguage> Languages(JsonNode manifest) =>
            manifest["languages"] is JsonArray languages
                ? [.. languages.OfType<JsonObject>().Select(l => new OcrLanguage((string?)l["code"] ?? "", (string?)l["name"] ?? (string?)l["code"] ?? "")).Where(l => l.Code.Length > 0)]
                : [];

        public async Task<OcrResult> RecognizeAsync(OcrRequest request, CancellationToken ct)
        {
            var languages = request.Languages.Count > 0 ? request.Languages : DefaultLanguages;
            var query = new List<string>
            {
                "languages=" + Uri.EscapeDataString(string.Join('+', languages)),
                "preset=" + request.Preset.ToString().ToLowerInvariant(),
            };
            if (request.Advanced is { } a)
            {
                if (a.Segmentation is { } segmentation)
                {
                    query.Add("segmentation=" + segmentation.ToString().ToLowerInvariant());
                }
                if (a.Scale is { } scale)
                {
                    query.Add("scale=" + scale.ToString(CultureInfo.InvariantCulture));
                }
                if (a.Invert is { } invert)
                {
                    query.Add("invert=" + (invert ? "on" : "off"));
                }
                if (a.Threshold is { } threshold)
                {
                    query.Add("threshold=" + (threshold ? "true" : "false"));
                }
            }
            if (request.Timeout is { } timeout)
            {
                query.Add("timeout=" + Math.Max(1, (int)timeout.TotalSeconds).ToString(CultureInfo.InvariantCulture));
            }
            using var message = new HttpRequestMessage(HttpMethod.Post, new Uri(_base, "v1/ocr?" + string.Join('&', query)));
            message.Content = new StreamContent(request.Content);
            message.Content.Headers.ContentType = MediaTypeHeaderValue.TryParse(request.MediaType, out var type) ? type : new MediaTypeHeaderValue("application/octet-stream");
            message.Content.Headers.ContentLength = request.Length;
            message.Headers.TryAddWithoutValidation("Idempotency-Key", request.IdempotencyKey);
            if (request.RunId is { } run)
            {
                message.Headers.TryAddWithoutValidation("Avenvail-Run", run.ToString());
            }
            if (request.StepId is { } step)
            {
                message.Headers.TryAddWithoutValidation("Avenvail-Step", step);
            }
            using var response = await SendAsync(message, ct);
            var body = await Outbound.ReadJsonAsync(response, MaxResultBytes, ct) as JsonObject
                ?? throw Outbound.Classified("provider_invalid_response", "The worker's answer is empty.", ExternalOutcome.Rejected);
            var words = body["words"] is JsonArray list
                ? list.OfType<JsonObject>().Select(w => new OcrWord(
                    (string?)w["text"] ?? "", (double?)w["confidence"] ?? 0,
                    (int?)w["left"] ?? 0, (int?)w["top"] ?? 0, (int?)w["width"] ?? 0, (int?)w["height"] ?? 0, (int?)w["line"] ?? 0)).ToList()
                : [];
            return new OcrResult((string?)body["text"] ?? "", (double?)body["confidence"], words, languages,
                (int?)body["width"] ?? 0, (int?)body["height"] ?? 0, TimeSpan.FromMilliseconds((long?)body["durationMs"] ?? 0));
        }

        private async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", connection.Settings.ApiKey);
            HttpResponseMessage response;
            try
            {
                response = await connection.Http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct);
            }
            catch (Exception e) when (Outbound.Failure(e, ct) is { } failure)
            {
                throw failure;
            }
            if (response.IsSuccessStatusCode)
            {
                return response;
            }
            using (response)
            {
                JsonNode? body = null;
                try
                {
                    body = await Outbound.ReadJsonAsync(response, 64 * 1024, ct);
                }
                catch (NodeException)
                {
                }
                var status = (int)response.StatusCode;
                var code = (string?)body?["error"]?["code"];
                var message = (string?)body?["error"]?["message"];
                var retryable = (bool?)body?["error"]?["retryable"] ?? false;
                var after = response.Headers.RetryAfter?.Delta;
                throw (status, code) switch
                {
                    (401 or 403, _) => Outbound.Classified("connection_auth_failed", "The OCR worker refused the API key. Use the value of its OCR_TOKEN.", ExternalOutcome.Rejected),
                    (_, null) when status >= 500 => Outbound.Classified("provider_error", $"The OCR worker failed ({status}).", ExternalOutcome.Uncertain, after),
                    (_, null) => Outbound.Classified("provider_rejected", $"The OCR worker refused the request ({status}).", ExternalOutcome.Rejected),
                    _ => Outbound.Classified("ocr_" + code, message ?? $"The OCR worker failed ({status}).", retryable ? ExternalOutcome.Uncertain : ExternalOutcome.Rejected, after, retryable),
                };
            }
        }
    }
}
