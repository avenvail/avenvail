using System.ComponentModel.DataAnnotations;
using System.Globalization;
using System.Net;
using System.Text;
using System.Text.Json.Nodes;
using Avenvail.Plugins.Capabilities;
using Avenvail.Plugins.Connections;
using Avenvail.Plugins.Workflows;

namespace Avenvail.Plugins.Immich;

public sealed class ImmichPlugin : IAvenvailPlugin
{
    public string Id => "avenvail.immich";

    public void Configure(IAvenvailPluginBuilder plugin)
    {
        plugin.AddCapability<ImmichPhotos>();
        plugin.AddConnectionType<ImmichConnection, ImmichConnectionType>();
        plugin.AddNode<UploadToImmichNode, UploadToImmichExecutor>();
        plugin.AddNode<AddToImmichAlbumNode, AddToImmichAlbumExecutor>();
    }
}

/// <summary>Uploads photos and videos to Immich and organizes them in albums.</summary>
public sealed class ImmichPhotos : Capability<IImmichClient>
{
    public const string CapabilityId = "avenvail.immich.photos";
    public const int CapabilityVersion = 1;
    public static readonly string CapabilityKey = KeyOf(CapabilityId, CapabilityVersion);

    public override string Id => CapabilityId;

    public override int Version => CapabilityVersion;

    public override string Name => "Immich photos";
}

/// <param name="DeviceAssetId">Stable for the same file, so Immich can tell repeats apart.</param>
public sealed record ImmichUpload(OutboundFile File, string DeviceAssetId, DateTime TakenAt, DateTime ModifiedAt, bool Favorite);

/// <param name="Duplicate">Immich already had the file and returned the existing asset.</param>
public sealed record ImmichAsset(string Id, bool Duplicate);

/// <param name="Created">The album was created for this request.</param>
public sealed record ImmichAlbum(string Id, string Name, bool Created);

/// <summary>What <see cref="ImmichConnectionType"/> lists for step settings.</summary>
public static class ImmichLists
{
    public const string Albums = "albums";
}

public interface IImmichClient
{
    Task<ImmichAsset> UploadAsync(ImmichUpload upload, CancellationToken ct);

    /// <summary>
    /// Adds the asset to the album with this name, ignoring case, creating it when missing and <paramref name="create"/>
    /// is set, otherwise failing with <c>immich_album_not_found</c>. An asset already in the album is fine.
    /// </summary>
    Task<ImmichAlbum> AddToAlbumAsync(string assetId, string album, bool create, CancellationToken ct);

    /// <summary>The asset's page in the Immich web app.</summary>
    Uri AssetUrl(string id);
}

public sealed class ImmichConnection : ConnectionTypeDescriptor<ImmichConnection.Settings>
{
    public sealed record Settings(
        [property: Setting("Address", Help = "Where you open Immich in the browser, such as https://photos.example.com."), Required, MaxLength(2000), RegularExpression(@"^https?://\S+$")] string Url,
        [property: Setting("API key", Help = "In Immich: Account Settings › API Keys. Encrypted, and never shown again."), Required, Secret, MaxLength(500)] string ApiKey);

    public override string Id => "avenvail.immich.server";
    public override string Name => "Immich";
    public override string Description => "Self-hosted photo and video backup";
    public override string Icon => "i-lucide-images";
    public override string? Logo => "i-simple-icons-immich";
    public override string Category => ConnectionCategories.Libraries;
    public override string? SetupUrl => "https://immich.app/docs/features/command-line-interface#obtain-the-api-key";
    public override IReadOnlyList<string> Keywords => ["immich", "photos", "videos", "albums", "gallery", "google photos"];
    public override IReadOnlyList<ProvidedCapability> Provides => [new(ImmichPhotos.CapabilityId, ImmichPhotos.CapabilityVersion)];
    public override TimeSpan Timeout => TimeSpan.FromSeconds(30);
    public override int MaxResponseBytes => 4 * 1024 * 1024;
    public override long MaxUploadBytes => 20L * 1024 * 1024 * 1024;

    protected override Uri? EndpointOf(Settings settings) => new(settings.Url);

    public static Uri Base(Settings settings) => new(settings.Url.TrimEnd('/') + "/");
}

public sealed class ImmichConnectionType : IConnectionType<ImmichConnection.Settings>
{
    public const string DeviceId = "avenvail";

    /// <summary>Statuses Immich answers without storing anything.</summary>
    private static readonly int[] NotStored = [400, 401, 403, 404, 413, 415];

    public object CreateClient(ConnectionContext<ImmichConnection.Settings> connection, Capability capability) => new Client(connection);

    /// <summary>Reads the key's user, which changes nothing.</summary>
    public async Task<ConnectionTestResult> TestAsync(ConnectionContext<ImmichConnection.Settings> connection, CancellationToken ct)
    {
        var client = new Client(connection);
        HttpResponseMessage response;
        try
        {
            using var request = client.Request(HttpMethod.Get, "api/users/me");
            response = await connection.Http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct);
        }
        catch (Exception e) when (Outbound.Failure(e, ct) is { } failure)
        {
            return new ConnectionTestResult([new ConnectionCheck(ConnectionChecks.Reachable, "Reachable", CheckStatus.Failed, failure.Message)]);
        }
        using (response)
        {
            var reachable = new ConnectionCheck(ConnectionChecks.Reachable, "Reachable", CheckStatus.Passed, "Immich answered.");
            switch (response.StatusCode)
            {
                case HttpStatusCode.Unauthorized:
                    return new ConnectionTestResult([reachable, new ConnectionCheck(ConnectionChecks.Auth, "API key", CheckStatus.Failed, "Immich refused the API key.")]);
                case HttpStatusCode.Forbidden:
                    return new ConnectionTestResult([reachable, new ConnectionCheck(ConnectionChecks.Auth, "API key", CheckStatus.Warning,
                        "Immich accepted the key, but it can't read your user. Make sure it can upload assets and read, create and add to albums.")]);
            }
            if (!response.IsSuccessStatusCode || !Outbound.IsJson(response.Content.Headers.ContentType))
            {
                return new ConnectionTestResult([new ConnectionCheck(ConnectionChecks.Reachable, "Reachable", CheckStatus.Failed,
                    string.Create(CultureInfo.InvariantCulture, $"This address doesn't look like Immich ({(int)response.StatusCode}). Use the address you open Immich at, without /api."))]);
            }
            var user = await Outbound.ReadJsonAsync(response, 64 * 1024, ct);
            var name = (string?)user?["name"] ?? (string?)user?["email"];
            return new ConnectionTestResult([reachable,
                new ConnectionCheck(ConnectionChecks.Auth, "API key", CheckStatus.Passed, name is null ? "Immich accepted the API key." : $"Uploads as {name}.")]);
        }
    }

    internal sealed class Client(ConnectionContext<ImmichConnection.Settings> connection) : IImmichClient, IConnectionOptions
    {
        private readonly Uri _base = ImmichConnection.Base(connection.Settings);

        public Uri AssetUrl(string id) => new(_base, "photos/" + Uri.EscapeDataString(id));

        public async Task<ImmichAsset> UploadAsync(ImmichUpload upload, CancellationToken ct)
        {
            var form = new MultipartFormDataContent
            {
                { new StringContent(upload.DeviceAssetId), "deviceAssetId" },
                { new StringContent(DeviceId), "deviceId" },
                { new StringContent(Iso(upload.TakenAt)), "fileCreatedAt" },
                { new StringContent(Iso(upload.ModifiedAt)), "fileModifiedAt" },
                { new StringContent(upload.Favorite ? "true" : "false"), "isFavorite" },
                { Outbound.FileContent(upload.File), "assetData", upload.File.Name },
            };
            using var request = Request(HttpMethod.Post, "api/assets");
            request.Content = form;
            using var response = await Outbound.SendAsync(connection.Http, request, ct, NotStored);
            var body = await Outbound.ReadJsonAsync(response, 64 * 1024, ct);
            var id = (string?)body?["id"]
                ?? throw Outbound.Classified("provider_invalid_response", "Immich accepted the file but didn't return its id.", ExternalOutcome.Uncertain, retryable: false);
            var duplicate = (string?)body?["status"] == "duplicate" || (body?["duplicate"] is JsonValue d && d.TryGetValue<bool>(out var dup) && dup);
            return new ImmichAsset(id, duplicate);
        }

        public async Task<ImmichAlbum> AddToAlbumAsync(string assetId, string album, bool create, CancellationToken ct)
        {
            var match = (await AlbumsAsync(ct))?.OfType<JsonObject>()
                .FirstOrDefault(a => string.Equals(TextOf(a["albumName"])?.Trim(), album, StringComparison.OrdinalIgnoreCase));
            if (match is not null && TextOf(match["id"]) is { } existing)
            {
                using var add = Request(HttpMethod.Put, $"api/albums/{Uri.EscapeDataString(existing)}/assets");
                add.Content = Json(new JsonObject { ["ids"] = new JsonArray(assetId) });
                using var response = await Outbound.SendAsync(connection.Http, add, ct, NotStored);
                var results = await Outbound.ReadJsonAsync(response, 64 * 1024, ct);
                if (results is JsonArray list && list.OfType<JsonObject>().FirstOrDefault() is { } result
                    && (bool?)result["success"] == false && (string?)result["error"] is { } error && error != "duplicate")
                {
                    throw new NodeException("immich_album_failed", $"Immich didn't add the asset to “{album}”: {Outbound.Sanitize(error)}.");
                }
                return new ImmichAlbum(existing, TextOf(match["albumName"]) ?? album, false);
            }
            if (!create)
            {
                throw new NodeException("immich_album_not_found", $"Immich has no album called “{album}”.");
            }
            using var created = Request(HttpMethod.Post, "api/albums");
            created.Content = Json(new JsonObject { ["albumName"] = album, ["assetIds"] = new JsonArray(assetId) });
            using var answer = await Outbound.SendAsync(connection.Http, created, ct, NotStored);
            var body = await Outbound.ReadJsonAsync(answer, 256 * 1024, ct);
            return new ImmichAlbum((string?)body?["id"]
                ?? throw Outbound.Classified("provider_invalid_response", "Immich didn't return the new album's id.", ExternalOutcome.Uncertain, retryable: false), album, true);
        }

        /// <summary>Album names, once each: steps take a name, not an id.</summary>
        public async Task<IReadOnlyList<ConnectionOption>> ListOptionsAsync(string list, string? filter, CancellationToken ct)
        {
            if (list != ImmichLists.Albums)
            {
                return [];
            }
            var albums = await AlbumsAsync(ct)
                ?? throw Outbound.Classified("provider_invalid_response", "Immich didn't return a list of albums.", ExternalOutcome.Rejected, retryable: false);
            return [.. albums.OfType<JsonObject>()
                .Select(a => TextOf(a["albumName"])?.Trim()).OfType<string>()
                .Where(n => n.Length is > 0 and <= UploadToImmichNode.MaxAlbum)
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .Order(StringComparer.OrdinalIgnoreCase)
                .Select(n => new ConnectionOption(n, n))];
        }

        private static string? TextOf(JsonNode? node) => node is JsonValue v && v.TryGetValue<string>(out var text) ? text : null;

        private async Task<JsonArray?> AlbumsAsync(CancellationToken ct)
        {
            using var request = Request(HttpMethod.Get, "api/albums");
            using var response = await Outbound.SendAsync(connection.Http, request, ct, NotStored);
            return await Outbound.ReadJsonAsync(response, 4 * 1024 * 1024, ct) as JsonArray;
        }

        private static StringContent Json(JsonNode body) => new(body.ToJsonString(), Encoding.UTF8, "application/json");

        private static string Iso(DateTime value) =>
            DateTime.SpecifyKind(value, value.Kind == DateTimeKind.Unspecified ? DateTimeKind.Utc : value.Kind).ToUniversalTime().ToString("yyyy-MM-ddTHH:mm:ss.fffZ", CultureInfo.InvariantCulture);

        internal HttpRequestMessage Request(HttpMethod method, string path)
        {
            var request = new HttpRequestMessage(method, new Uri(_base, path));
            request.Headers.TryAddWithoutValidation("x-api-key", connection.Settings.ApiKey);
            request.Headers.Accept.ParseAdd("application/json");
            return request;
        }
    }
}
