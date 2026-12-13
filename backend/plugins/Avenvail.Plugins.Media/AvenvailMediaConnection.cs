using System.ComponentModel.DataAnnotations;
using System.Globalization;
using System.Net.Http.Headers;
using System.Text.Json.Nodes;
using Avenvail.Plugins.Capabilities;
using Avenvail.Plugins.Connections;
using Avenvail.Plugins.Workflows;

namespace Avenvail.Plugins.Media;

public sealed class AvenvailMediaConnection : ConnectionTypeDescriptor<AvenvailMediaConnection.Settings>
{
    public const string ComposeAddress = "http://avenvail-media:8080";

    public sealed record Settings(
        [property: Setting("Worker address", Help = "Where Avenvail reaches the media worker. With Docker Compose it's http://avenvail-media:8080."), Required, MaxLength(2000), RegularExpression(@"^https?://\S+$")] string Url,
        [property: Setting("API key", Help = "The worker's MEDIA_TOKEN. Encrypted, and never shown again."), Required, Secret, MaxLength(500)] string ApiKey);

    public override string Id => "avenvail.media.worker";
    public override string Name => "Avenvail Media";
    public override string Description => "Video posters and media details, on your server";
    public override string Icon => "i-lucide-clapperboard";
    public override string Category => ConnectionCategories.Media;
    public override string? SetupUrl => "https://docs.avenvail.dev/media";
    public override IReadOnlyList<string> Keywords => ["media", "video", "audio", "ffmpeg", "thumbnails", "posters"];
    public override IReadOnlyList<ProvidedCapability> Provides => [new(MediaProcessing.CapabilityId, MediaProcessing.CapabilityVersion, [MediaProcessing.Probe, MediaProcessing.Poster, MediaProcessing.Audio])];
    public override TimeSpan Timeout => TimeSpan.FromMinutes(5);
    public override int MaxResponseBytes => AvenvailMediaConnectionType.MaxPosterBytes;
    public override long MaxDownloadBytes => AvenvailMediaConnectionType.MaxAudioBytes;
    public override long MaxUploadBytes => MediaProcessors.MaxInputBytes;

    public override IReadOnlyList<ConnectionPreset> Presets =>
    [
        new("avenvail-media", "Avenvail Media", "Video posters and media details, on your server", "i-lucide-clapperboard", new JsonObject { ["url"] = ComposeAddress }, ConnectionHosting.Local)
        {
            DocsPath = "/media",
            SetupUrl = "https://docs.avenvail.dev/media",
            Keywords = ["media", "video", "audio", "ffmpeg", "thumbnails", "posters"],
            Setup = "Runs ffmpeg in a container next to Avenvail, so files never leave your server. Start it with docker compose --profile media up -d, then use its AVENVAIL_MEDIA_TOKEN value as the API key. Which media processing runs automatically is chosen under Settings > Processing.",
        },
    ];

    protected override Uri? EndpointOf(Settings settings) => new(new Uri(settings.Url).GetLeftPart(UriPartial.Authority));
}

public sealed class AvenvailMediaConnectionType : IConnectionType<AvenvailMediaConnection.Settings>
{
    public const int Protocol = 1;
    public const int MaxManifestBytes = 256 * 1024;
    public const int MaxFactsBytes = 256 * 1024;
    public const int MaxPosterBytes = 10 * 1024 * 1024;
    public const long MaxAudioBytes = 512L * 1024 * 1024;

    public object CreateClient(ConnectionContext<AvenvailMediaConnection.Settings> connection, Capability capability) => new Client(connection);

    public async Task<ConnectionTestResult> TestAsync(ConnectionContext<AvenvailMediaConnection.Settings> connection, CancellationToken ct)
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
                new ConnectionCheck(ConnectionChecks.Auth, "API key", CheckStatus.Failed, "The worker refused the API key. Use the value of its MEDIA_TOKEN."),
            ]);
        }
        var checks = new List<ConnectionCheck>
        {
            new(ConnectionChecks.Reachable, "Reachable", CheckStatus.Passed, "The worker answered."),
            new(ConnectionChecks.Auth, "API key", CheckStatus.Passed, "The worker accepted the API key."),
        };
        var id = JsonRead.String(manifest.Get("id"));
        var protocol = JsonRead.Int(manifest.Get("protocol"));
        var version = JsonRead.String(manifest.Get("version")) ?? "unknown";
        var compatible = id == "avenvail.media" && protocol == Protocol;
        checks.Add(compatible
            ? new ConnectionCheck("compatible", "Compatible", CheckStatus.Passed, $"Avenvail Media {version}, {JsonRead.String(manifest.Get("engine")) ?? "ffmpeg"}.")
            : new ConnectionCheck("compatible", "Compatible", CheckStatus.Failed, id == "avenvail.media"
                ? $"The worker speaks version {protocol} of the media protocol, and this Avenvail speaks {Protocol}. Run matching versions."
                : "This address isn't an Avenvail Media worker."));
        if (manifest["limits"] is JsonObject limits)
        {
            var input = JsonRead.Long(limits.Get("maxInputBytes")) ?? 0;
            var scratch = JsonRead.Long(limits.Get("scratchBytes")) ?? 0;
            checks.Add(new ConnectionCheck("limits", "Limits", CheckStatus.Passed, string.Create(CultureInfo.InvariantCulture,
                $"Files up to {input / (1024.0 * 1024 * 1024):0.#} GiB, {scratch / (1024.0 * 1024 * 1024):0.#} GiB of scratch space, {JsonRead.Int(limits.Get("concurrency")) ?? 1} at a time, {JsonRead.Int(limits.Get("timeoutSeconds")) ?? 0} seconds each."), Optional: true));
        }
        if (!compatible)
        {
            return new ConnectionTestResult(checks);
        }
        var operations = Operations(manifest);
        if (!operations.Contains(MediaProcessing.Audio))
        {
            checks.Add(new ConnectionCheck("operations", "Audio extraction", CheckStatus.Warning,
                $"Avenvail Media {version} can't extract audio, so recordings can't be prepared for transcription services. Update it to the latest avenvail-media image.", Optional: true));
        }
        return new ConnectionTestResult(checks, new Dictionary<string, IReadOnlyList<string>> { [MediaProcessing.CapabilityKey] = operations });
    }

    /// <summary>The operations this Avenvail uses that the worker's manifest lists. Workers older than the list did probe and poster.</summary>
    internal static IReadOnlyList<string> Operations(JsonNode manifest)
    {
        IReadOnlyList<string> known = [MediaProcessing.Probe, MediaProcessing.Poster, MediaProcessing.Audio];
        if (manifest["operations"] is not JsonArray listed)
        {
            return [MediaProcessing.Probe, MediaProcessing.Poster];
        }
        var names = listed.Select(n => n is JsonValue v && v.TryGetValue<string>(out var name) ? name : null).ToHashSet(StringComparer.Ordinal);
        return [.. known.Where(names.Contains)];
    }

    internal sealed class Client(ConnectionContext<AvenvailMediaConnection.Settings> connection) : IMediaClient
    {
        private readonly Uri _base = new(connection.Settings.Url.TrimEnd('/') + "/");

        public async Task<JsonNode> ManifestAsync(CancellationToken ct)
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, new Uri(_base, "v1/manifest"));
            using var response = await SendAsync(request, ct);
            return await Outbound.ReadJsonAsync(response, MaxManifestBytes, ct)
                ?? throw Outbound.Classified("provider_invalid_response", "The worker's manifest is empty.", ExternalOutcome.Rejected);
        }

        public async Task<MediaFacts> ProbeAsync(OutboundFile file, CancellationToken ct)
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, new Uri(_base, "v1/probe")) { Content = Outbound.FileContent(file) };
            using var response = await SendAsync(request, ct);
            var body = await Outbound.ReadJsonAsync(response, MaxFactsBytes, ct) as JsonObject
                ?? throw Outbound.Classified("provider_invalid_response", "The worker's answer is empty.", ExternalOutcome.Rejected);
            return Facts(body);
        }

        internal static MediaFacts Facts(JsonObject body)
        {
            MediaVideo? video = null;
            if (body["video"] is JsonObject v && JsonRead.Int(v.Get("width")) is int width and > 0 && JsonRead.Int(v.Get("height")) is int height and > 0)
            {
                var rate = JsonRead.Double(v.Get("frameRate")) is double r and > 0 and <= 1000 ? r : (double?)null;
                var rotation = JsonRead.Int(v.Get("rotation")) is int turn and (90 or 180 or 270) ? turn : 0;
                video = new MediaVideo(Short(JsonRead.String(v.Get("codec"))) ?? "unknown", width, height, rate, rotation, JsonRead.Bool(v.Get("coverArt")) ?? false);
            }
            MediaAudio? audio = null;
            if (body["audio"] is JsonObject a)
            {
                var channels = JsonRead.Int(a.Get("channels")) is int c and > 0 and <= 64 ? c : (int?)null;
                var sampleRate = JsonRead.Int(a.Get("sampleRate")) is int hz and > 0 ? hz : (int?)null;
                audio = new MediaAudio(Short(JsonRead.String(a.Get("codec"))) ?? "unknown", channels, sampleRate);
            }
            var duration = JsonRead.Long(body.Get("durationMs")) is long ms and > 0 && ms < TimeSpan.FromDays(30).TotalMilliseconds ? TimeSpan.FromMilliseconds(ms) : (TimeSpan?)null;
            var created = (DateTime?)body["createdAt"] is DateTime at ? DateTime.SpecifyKind(at.ToUniversalTime(), DateTimeKind.Utc) : (DateTime?)null;
            var bitrate = JsonRead.Long(body.Get("bitrate")) is long bits and > 0 ? bits : (long?)null;
            return new MediaFacts(Short(JsonRead.String(body.Get("format"))) ?? "unknown", duration, bitrate, created, video, audio);
        }

        private static string? Short(string? value) => value is { Length: > 0 and <= 40 } ? value : null;

        public async Task<MediaPoster> PosterAsync(OutboundFile file, int maxSide, CancellationToken ct)
        {
            var size = Math.Clamp(maxSide, 32, 1920).ToString(CultureInfo.InvariantCulture);
            using var request = new HttpRequestMessage(HttpMethod.Post, new Uri(_base, "v1/poster?size=" + size)) { Content = Outbound.FileContent(file) };
            using var response = await SendAsync(request, ct);
            if (response.Content.Headers.ContentType?.MediaType != "image/webp")
            {
                throw Outbound.Classified("provider_invalid_response", "The worker's poster isn't a WebP image.", ExternalOutcome.Rejected);
            }
            var content = await Outbound.ReadBytesAsync(response, MaxPosterBytes, ct);
            int? Header(string name) => response.Headers.TryGetValues(name, out var values) && int.TryParse(values.FirstOrDefault(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var n) && n > 0 ? n : null;
            if (content.Length == 0 || Header("Avenvail-Width") is not { } width || Header("Avenvail-Height") is not { } height)
            {
                throw Outbound.Classified("provider_invalid_response", "The worker's poster has no size.", ExternalOutcome.Rejected);
            }
            var cover = response.Headers.TryGetValues("Avenvail-Source", out var source) && source.FirstOrDefault() == "cover";
            return new MediaPoster(content, "image/webp", width, height, cover);
        }

        public async Task<MediaAudioFile> AudioAsync(OutboundFile file, MediaAudioRequest audio, Stream destination, CancellationToken ct)
        {
            var max = Math.Min(audio.MaxBytes, MaxAudioBytes);
            var query = string.Create(CultureInfo.InvariantCulture, $"v1/audio?format={Uri.EscapeDataString(audio.Format)}&bitrate={audio.Kilobits}&maxBytes={max}");
            using var request = new HttpRequestMessage(HttpMethod.Post, new Uri(_base, query)) { Content = Outbound.FileContent(file) };
            using var response = await SendAsync(request, ct);
            var type = response.Content.Headers.ContentType?.MediaType;
            if (type is not ("audio/webm" or "audio/ogg" or "audio/mpeg"))
            {
                throw Outbound.Classified("provider_invalid_response", "The worker's answer isn't audio.", ExternalOutcome.Rejected);
            }
            var length = await Outbound.CopyToAsync(response, destination, max, ct);
            if (length == 0 || (response.Content.Headers.ContentLength is { } declared && declared != length))
            {
                throw Outbound.Classified("provider_invalid_response", "The worker's audio ended early.", ExternalOutcome.Uncertain);
            }
            var duration = response.Headers.TryGetValues("Avenvail-Duration-Ms", out var values) && long.TryParse(values.FirstOrDefault(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var ms) && ms > 0
                ? TimeSpan.FromMilliseconds(ms) : (TimeSpan?)null;
            return new MediaAudioFile(type, length, duration);
        }

        private async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", connection.Settings.ApiKey.Trim());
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
                var code = JsonRead.String(body.Get("error").Get("code")) is { } given && JsonRead.IsCode(given) ? given : null;
                var message = Outbound.Sanitize(JsonRead.String(body.Get("error").Get("message")));
                var retryable = JsonRead.Bool(body.Get("error").Get("retryable")) ?? false;
                var after = response.Headers.RetryAfter?.Delta;
                throw (status, code) switch
                {
                    (401 or 403, _) => Outbound.Classified("connection_auth_failed", "The media worker refused the API key. Use the value of its MEDIA_TOKEN.", ExternalOutcome.Rejected),
                    (404, null) => Outbound.Classified("media_operation_unsupported", "This media worker is older than Avenvail and can't do that yet. Update it to the same version as Avenvail.", ExternalOutcome.Rejected),
                    (_, null) when status >= 500 || status == 429 => Outbound.Classified("provider_error", $"The media worker failed ({status}).", ExternalOutcome.Uncertain, after),
                    (_, null) => Outbound.Classified("provider_rejected", $"The media worker refused the request ({status}).", ExternalOutcome.Rejected),
                    _ => Outbound.Classified("media_" + code, message ?? $"The media worker failed ({status}).", retryable ? ExternalOutcome.Uncertain : ExternalOutcome.Rejected, after, retryable),
                };
            }
        }
    }
}
