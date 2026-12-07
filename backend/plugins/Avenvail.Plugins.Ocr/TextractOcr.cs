using System.ComponentModel.DataAnnotations;
using System.Diagnostics;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using Avenvail.Plugins.Capabilities;
using Avenvail.Plugins.Connections;
using Avenvail.Plugins.Workflows;

namespace Avenvail.Plugins.Ocr;

public sealed class TextractConnection : ConnectionTypeDescriptor<TextractConnection.Settings>
{
    public const string RegionPattern = @"^[a-z]{2}(-[a-z]+)+-\d+$";
    public const long MaxImageBytes = 10 * 1024 * 1024;

    public sealed record Settings(
        [property: Setting("Region", Help = "The AWS Region to use, such as us-east-1.", Placeholder = "us-east-1"), Required, MaxLength(30), RegularExpression(RegionPattern)] string Region,
        [property: Setting("Access key ID", Help = "An IAM user's access key with the textract:DetectDocumentText permission."), Required, MaxLength(128), RegularExpression(@"^[A-Z0-9]{16,128}$")] string AccessKeyId,
        [property: Setting("Secret access key", Help = "Encrypted, and never shown again."), Required, Secret, MaxLength(256)] string SecretAccessKey,
        [property: Setting("Address", Help = "Change only for a VPC or FIPS endpoint. Leave empty for the Region's own.", Placeholder = "https://textract.REGION.amazonaws.com"), Advanced, MaxLength(500), RegularExpression(CloudOcr.AddressPattern)] string? Url = null);

    public override string Id => "avenvail.ocr.aws-textract";
    public override string Name => "Amazon Textract";
    public override string Description => "Hosted text detection";
    public override string Icon => "i-lucide-cloud";
    public override string? Logo => "i-simple-icons-amazonwebservices";
    public override string Category => ConnectionCategories.Ocr;
    public override string? SetupUrl => "https://console.aws.amazon.com/iam/home#/security_credentials";
    public override IReadOnlyList<string> Keywords => ["ocr", "aws", "amazon", "textract", "text detection", "hosted"];
    public override IReadOnlyList<ProvidedCapability> Provides => [new(TextRecognition.CapabilityId, TextRecognition.CapabilityVersion, [])];

    public override IReadOnlyList<ConnectionPreset> Presets =>
    [
        new("aws-textract", "Amazon Textract", "Hosted text detection", "i-lucide-cloud", new JsonObject(), ConnectionHosting.Hosted)
        {
            DocsPath = "/ocr/hosted#amazon-textract",
            Logo = "i-simple-icons-amazonwebservices",
            SetupUrl = "https://console.aws.amazon.com/iam/home#/security_credentials",
            Keywords = ["ocr", "aws", "amazon", "textract", "text detection", "hosted"],
            Setup = "Use an IAM user's access key that may call textract:DetectDocumentText. Reads PNG and JPEG images and one-page PDFs up to 10 MiB.",
        },
    ];

    public override TimeSpan Timeout => TimeSpan.FromMinutes(1);
    public override int MaxRequestBytes => 16 * 1024 * 1024;
    public override int MaxResponseBytes => 16 * 1024 * 1024;

    protected override Uri? EndpointOf(Settings settings) => Address(settings);

    public static Uri Address(Settings settings) => new(string.IsNullOrWhiteSpace(settings.Url) ? $"https://textract.{settings.Region}.amazonaws.com/" : settings.Url.TrimEnd('/') + "/");
}

public sealed class TextractConnectionType : IConnectionType<TextractConnection.Settings>
{
    public const string Service = "Amazon Textract";
    public const string Target = "Textract.DetectDocumentText";

    private static readonly HashSet<string> AuthErrors = new(StringComparer.Ordinal)
    {
        "UnrecognizedClientException", "InvalidSignatureException", "AccessDeniedException", "IncompleteSignature", "MissingAuthenticationToken",
        "InvalidClientTokenId", "ExpiredTokenException", "SignatureDoesNotMatch",
    };

    private static readonly HashSet<string> Throttled = new(StringComparer.Ordinal)
    {
        "ThrottlingException", "ProvisionedThroughputExceededException", "LimitExceededException",
    };

    public object CreateClient(ConnectionContext<TextractConnection.Settings> connection, Capability capability) => new Client(connection);

    /// <summary>Sends an empty document, which Textract refuses after checking the credentials, so nothing is read or billed.</summary>
    public async Task<ConnectionTestResult> TestAsync(ConnectionContext<TextractConnection.Settings> connection, CancellationToken ct)
    {
        var client = new Client(connection);
        using var request = client.Request(new JsonObject { ["Document"] = new JsonObject { ["Bytes"] = "" } }, DateTime.UtcNow);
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
            var reachable = new ConnectionCheck(ConnectionChecks.Reachable, "Reachable", CheckStatus.Passed, "AWS answered.");
            var error = response.IsSuccessStatusCode ? null : ErrorType(await ReadErrorAsync(response, ct));
            if (error is not null && AuthErrors.Contains(error))
            {
                return new ConnectionTestResult([reachable, new ConnectionCheck(ConnectionChecks.Auth, "Access key", CheckStatus.Failed, error == "AccessDeniedException"
                    ? "AWS accepted the key, but it may not use Textract. Allow textract:DetectDocumentText for this user."
                    : "AWS refused the access key. Check the key ID, the secret and the Region.")]);
            }
            if (error is null && !response.IsSuccessStatusCode)
            {
                return new ConnectionTestResult([new ConnectionCheck(ConnectionChecks.Reachable, "Reachable", CheckStatus.Failed, CloudOcr.Invariant($"AWS answered {(int)response.StatusCode}. Check the Region and the address."))]);
            }
            return new ConnectionTestResult([reachable, new ConnectionCheck(ConnectionChecks.Auth, "Access key", CheckStatus.Passed, "AWS accepted the access key for Textract.")]);
        }
    }

    private static async Task<JsonNode?> ReadErrorAsync(HttpResponseMessage response, CancellationToken ct)
    {
        try
        {
            return await Outbound.ReadJsonAsync(response, 64 * 1024, ct);
        }
        catch (NodeException)
        {
            return null;
        }
    }

    /// <summary>The exception's name, from a <c>__type</c> such as <c>com.amazonaws.textract#BadDocumentException</c>.</summary>
    internal static string? ErrorType(JsonNode? body) =>
        (string?)body?["__type"] is { } type ? type[(type.LastIndexOf('#') + 1)..].Split(':')[0] : null;

    /// <summary>Textract's LINE blocks as text, and its WORD blocks in pixels, numbered by the line that holds them.</summary>
    internal static OcrResult Read(JsonNode body, OcrRequest request, TimeSpan duration)
    {
        var blocks = (body["Blocks"] as JsonArray ?? []).OfType<JsonObject>().ToList();
        var lines = blocks.Where(b => (string?)b["BlockType"] == "LINE").ToList();
        var lineOf = new Dictionary<string, int>(StringComparer.Ordinal);
        for (var i = 0; i < lines.Count; i++)
        {
            foreach (var id in (lines[i]["Relationships"] as JsonArray ?? []).Where(r => (string?)r?["Type"] == "CHILD").SelectMany(r => r?["Ids"] as JsonArray ?? []))
            {
                if ((string?)id is { } wordId)
                {
                    lineOf.TryAdd(wordId, i);
                }
            }
        }
        var width = request.Width ?? 0;
        var height = request.Height ?? 0;
        var words = blocks.Where(b => (string?)b["BlockType"] == "WORD" && !string.IsNullOrEmpty((string?)b["Text"])).Select(b =>
        {
            var box = b["Geometry"]?["BoundingBox"];
            return new OcrWord((string)b["Text"]!, Math.Round(((double?)b["Confidence"] ?? 0) / 100, 4),
                CloudOcr.Pixels(((double?)box?["Left"] ?? 0) * width), CloudOcr.Pixels(((double?)box?["Top"] ?? 0) * height),
                CloudOcr.Pixels(((double?)box?["Width"] ?? 0) * width), CloudOcr.Pixels(((double?)box?["Height"] ?? 0) * height),
                (string?)b["Id"] is { } id && lineOf.TryGetValue(id, out var line) ? line : lines.Count);
        }).ToList();
        var text = string.Join('\n', lines.Select(l => (string?)l["Text"] ?? ""));
        var pages = (int?)body["DocumentMetadata"]?["Pages"] ?? 1;
        if (!OcrMediaTypes.IsImage(request.MediaType))
        {
            return new OcrResult(text, CloudOcr.Confidence(words), [], [], 0, 0, duration) { Pages = pages };
        }
        return new OcrResult(text, CloudOcr.Confidence(words), words, [], width, height, duration) { Pages = pages };
    }

    internal sealed class Client(ConnectionContext<TextractConnection.Settings> connection) : IOcrClient
    {
        private static readonly string[] Types = ["image/png", "image/jpeg", OcrMediaTypes.Pdf];

        private readonly Uri _address = TextractConnection.Address(connection.Settings);

        public IReadOnlyList<string> DefaultLanguages => [];

        public IReadOnlyCollection<string>? MediaTypes => Types;

        public Task<IReadOnlyList<OcrLanguage>> ListLanguagesAsync(CancellationToken ct) => Task.FromResult<IReadOnlyList<OcrLanguage>>([]);

        /// <summary>A DetectDocumentText request signed with Signature Version 4.</summary>
        public HttpRequestMessage Request(JsonObject body, DateTime now)
        {
            var payload = Encoding.UTF8.GetBytes(body.ToJsonString());
            var request = new HttpRequestMessage(HttpMethod.Post, _address) { Content = new ByteArrayContent(payload) };
            request.Content.Headers.ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue("application/x-amz-json-1.1");
            var date = now.ToString("yyyyMMdd'T'HHmmss'Z'", CultureInfo.InvariantCulture);
            request.Headers.TryAddWithoutValidation("X-Amz-Date", date);
            request.Headers.TryAddWithoutValidation("X-Amz-Target", Target);
            request.Headers.TryAddWithoutValidation("Authorization", Authorization(_address, payload, date, connection.Settings.Region, connection.Settings.AccessKeyId, connection.Settings.SecretAccessKey));
            return request;
        }

        internal static string Authorization(Uri address, byte[] payload, string date, string region, string keyId, string secret)
        {
            const string signed = "content-type;host;x-amz-date;x-amz-target";
            var host = address.IsDefaultPort ? address.Host : $"{address.Host}:{address.Port}";
            var canonical = $"POST\n{address.AbsolutePath}\n\ncontent-type:application/x-amz-json-1.1\nhost:{host}\nx-amz-date:{date}\nx-amz-target:{Target}\n\n{signed}\n{Hex(SHA256.HashData(payload))}";
            var scope = $"{date[..8]}/{region}/textract/aws4_request";
            var toSign = $"AWS4-HMAC-SHA256\n{date}\n{scope}\n{Hex(SHA256.HashData(Encoding.UTF8.GetBytes(canonical)))}";
            var key = Encoding.UTF8.GetBytes("AWS4" + secret);
            foreach (var part in new[] { date[..8], region, "textract", "aws4_request" })
            {
                key = HMACSHA256.HashData(key, Encoding.UTF8.GetBytes(part));
            }
            var signature = Hex(HMACSHA256.HashData(key, Encoding.UTF8.GetBytes(toSign)));
            return $"AWS4-HMAC-SHA256 Credential={keyId}/{scope}, SignedHeaders={signed}, Signature={signature}";
        }

        private static string Hex(byte[] bytes) => Convert.ToHexStringLower(bytes);

        public async Task<OcrResult> RecognizeAsync(OcrRequest request, CancellationToken ct)
        {
            var elapsed = Stopwatch.StartNew();
            var image = await CloudOcr.ReadAsync(request, TextractConnection.MaxImageBytes, Service, ct);
            using var message = Request(new JsonObject { ["Document"] = new JsonObject { ["Bytes"] = Convert.ToBase64String(image) } }, DateTime.UtcNow);
            HttpResponseMessage response;
            try
            {
                response = await connection.Http.SendAsync(message, HttpCompletionOption.ResponseHeadersRead, ct);
            }
            catch (Exception e) when (Outbound.Failure(e, ct) is { } failure)
            {
                throw failure;
            }
            using (response)
            {
                if (!response.IsSuccessStatusCode)
                {
                    throw await FailureAsync(response, request.MediaType, ct);
                }
                var body = await Outbound.ReadJsonAsync(response, 16 * 1024 * 1024, ct) ?? throw CloudOcr.Invalid(Service);
                return Read(body, request, elapsed.Elapsed);
            }
        }

        private static async Task<NodeException> FailureAsync(HttpResponseMessage response, string mediaType, CancellationToken ct)
        {
            var status = (int)response.StatusCode;
            var body = await ReadErrorAsync(response, ct);
            var type = ErrorType(body);
            var detail = Outbound.Sanitize((string?)body?["message"] ?? (string?)body?["Message"]);
            return type switch
            {
                _ when type is not null && AuthErrors.Contains(type) => Outbound.Classified("connection_auth_failed", "AWS refused the access key, or it may not use Textract.", ExternalOutcome.Rejected, detail: detail),
                _ when type is not null && Throttled.Contains(type) => Outbound.Classified("provider_throttled", "Textract asked to slow down.", ExternalOutcome.Uncertain, TimeSpan.FromSeconds(30), detail: detail),
                "UnsupportedDocumentException" when mediaType == OcrMediaTypes.Pdf =>
                    Outbound.Classified("ocr_unsupported_document", "Textract reads only one-page PDFs here. For longer PDFs, use Azure Document Intelligence, Mistral OCR or LlamaParse.", ExternalOutcome.Rejected, retryable: false, detail: detail),
                "BadDocumentException" or "UnsupportedDocumentException" or "DocumentTooLargeException" or "InvalidParameterException" =>
                    Outbound.Classified("ocr_" + Snake(type!), "Textract couldn't read the file.", ExternalOutcome.Rejected, retryable: false, detail: detail),
                _ when status >= 500 => Outbound.Classified("provider_error", CloudOcr.Invariant($"Textract failed ({status})."), ExternalOutcome.Uncertain, detail: detail),
                _ => Outbound.Classified("provider_rejected", CloudOcr.Invariant($"Textract refused the request ({status})."), ExternalOutcome.Rejected, retryable: false, detail: detail),
            };
        }

        private static string Snake(string type)
        {
            var name = type.EndsWith("Exception", StringComparison.Ordinal) ? type[..^"Exception".Length] : type;
            return string.Concat(name.Select((c, i) => char.IsUpper(c) && i > 0 ? "_" + char.ToLowerInvariant(c) : char.ToLowerInvariant(c).ToString()));
        }
    }
}
