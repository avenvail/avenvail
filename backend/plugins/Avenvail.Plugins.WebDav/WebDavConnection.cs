using System.ComponentModel.DataAnnotations;
using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json.Nodes;
using Avenvail.Plugins.Capabilities;
using Avenvail.Plugins.Connections;
using Avenvail.Plugins.Workflows;

namespace Avenvail.Plugins.WebDav;

public sealed class WebDavConnection : ConnectionTypeDescriptor<WebDavConnection.Settings>
{
    public sealed record Settings(
        [property: Setting("Folder address", Help = "The WebDAV address of the folder files go into, such as https://cloud.example.com/remote.php/dav/files/alex/Avenvail/."), Required, MaxLength(2000), RegularExpression(@"^https?://\S+$")] string Url,
        [property: Setting("User name"), Required, MaxLength(200)] string Username,
        [property: Setting("Password", Help = "Use an app password where the server offers one. Encrypted, and never shown again."), Required, Secret, MaxLength(500)] string Password);

    public override string Id => "avenvail.webdav.server";
    public override string Name => "WebDAV";
    public override string Description => "Any WebDAV server";
    public override string Icon => "i-lucide-hard-drive-upload";
    public override string Category => ConnectionCategories.Storage;
    public override IReadOnlyList<string> Keywords => ["webdav", "nas", "backup", "files", "folder"];
    public override IReadOnlyList<ProvidedCapability> Provides => [new(WebDavFiles.CapabilityId, WebDavFiles.CapabilityVersion)];
    public override TimeSpan Timeout => TimeSpan.FromSeconds(30);
    public override int MaxResponseBytes => 256 * 1024;
    public override long MaxUploadBytes => 20L * 1024 * 1024 * 1024;

    public override IReadOnlyList<ConnectionPreset> Presets =>
    [
        new("nextcloud", "Nextcloud", "Files in your Nextcloud", "i-lucide-cloud", new JsonObject(), ConnectionHosting.SelfHosted)
        {
            Logo = "i-simple-icons-nextcloud",
            DocsPath = "/connections/storage#nextcloud",
            SetupUrl = "https://docs.nextcloud.com/server/latest/user_manual/en/files/access_webdav.html",
            Keywords = ["nextcloud", "webdav", "cloud"],
            Setup = "The folder address is https://your-cloud/remote.php/dav/files/USER/ followed by the folder, such as Avenvail/. Create an app password under Personal settings › Security and use it as the password.",
        },
        new("owncloud", "ownCloud", "Files in your ownCloud", "i-lucide-cloud", new JsonObject(), ConnectionHosting.SelfHosted)
        {
            Logo = "i-simple-icons-owncloud",
            DocsPath = "/connections/storage#owncloud",
            Keywords = ["owncloud", "webdav", "cloud"],
            Setup = "The folder address is https://your-server/remote.php/dav/files/USER/ followed by the folder. Use an app password from Settings › Security.",
        },
        new("synology", "Synology NAS", "Shared folders on a Synology NAS", "i-lucide-server", new JsonObject(), ConnectionHosting.Local)
        {
            Logo = "i-simple-icons-synology",
            DocsPath = "/connections/storage#synology",
            Keywords = ["synology", "nas", "diskstation", "webdav"],
            Setup = "Install WebDAV Server from Package Center and turn on HTTPS. The folder address is https://your-nas:5006/ followed by a shared folder, such as home/Avenvail/.",
        },
        new("webdav", "WebDAV", "Any WebDAV server", "i-lucide-hard-drive-upload", new JsonObject(), ConnectionHosting.SelfHosted)
        {
            DocsPath = "/connections/storage#webdav",
            Keywords = ["webdav", "nas", "seafile", "rclone", "apache", "nginx"],
        },
    ];

    protected override Uri? EndpointOf(Settings settings) => new(settings.Url);

    /// <summary>The folder address with a trailing slash, so paths resolve inside it.</summary>
    public static Uri Folder(Settings settings) => new(settings.Url.TrimEnd('/') + "/");
}

public sealed class WebDavConnectionType : IConnectionType<WebDavConnection.Settings>
{
    public const int MaxRenames = 99;

    private static readonly HttpMethod PropFind = new("PROPFIND");
    private static readonly HttpMethod MkCol = new("MKCOL");

    /// <summary>Statuses WebDAV servers answer without storing anything.</summary>
    private static readonly int[] NotStored = [400, 401, 403, 404, 405, 409, 412, 413, 415, 423, 507];

    public object CreateClient(ConnectionContext<WebDavConnection.Settings> connection, Capability capability) => new Client(connection);

    /// <summary>Reads the folder's properties, which changes nothing.</summary>
    public async Task<ConnectionTestResult> TestAsync(ConnectionContext<WebDavConnection.Settings> connection, CancellationToken ct)
    {
        var client = new Client(connection);
        HttpStatusCode status;
        try
        {
            status = await client.PropFindAsync(WebDavConnection.Folder(connection.Settings), ct);
        }
        catch (Exception e) when (Outbound.Failure(e, ct) is { } failure)
        {
            return new ConnectionTestResult([new ConnectionCheck(ConnectionChecks.Reachable, "Reachable", CheckStatus.Failed, failure.Message)]);
        }
        var reachable = new ConnectionCheck(ConnectionChecks.Reachable, "Reachable", CheckStatus.Passed, "The server answered.");
        return status switch
        {
            HttpStatusCode.MultiStatus => new ConnectionTestResult([reachable,
                new ConnectionCheck(ConnectionChecks.Auth, "Credentials", CheckStatus.Passed, "The server accepted the user name and password."),
                new ConnectionCheck(ConnectionChecks.Model, "Folder", CheckStatus.Passed, "The folder exists.")]),
            HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden => new ConnectionTestResult([reachable,
                new ConnectionCheck(ConnectionChecks.Auth, "Credentials", CheckStatus.Failed, "The server refused the user name or password. Some servers need an app password.")]),
            HttpStatusCode.NotFound => new ConnectionTestResult([reachable,
                new ConnectionCheck(ConnectionChecks.Auth, "Credentials", CheckStatus.Passed),
                new ConnectionCheck(ConnectionChecks.Model, "Folder", CheckStatus.Failed, "The folder doesn't exist. Create it, or check the address.")]),
            HttpStatusCode.MethodNotAllowed or HttpStatusCode.NotImplemented => new ConnectionTestResult([reachable,
                new ConnectionCheck("webdav", "WebDAV", CheckStatus.Failed, "This address doesn't speak WebDAV. Check the path, such as /remote.php/dav/files/USER/ for Nextcloud.")]),
            _ => new ConnectionTestResult([new ConnectionCheck(ConnectionChecks.Reachable, "Reachable", CheckStatus.Failed,
                string.Create(CultureInfo.InvariantCulture, $"The server answered with {(int)status}."))]),
        };
    }

    internal sealed class Client(ConnectionContext<WebDavConnection.Settings> connection) : IWebDavClient
    {
        private readonly Uri _folder = WebDavConnection.Folder(connection.Settings);

        public async Task<WebDavResult> PutAsync(IReadOnlyList<string> folder, string name, OutboundFile file, WebDavConflict conflict, CancellationToken ct)
        {
            var directory = _folder;
            foreach (var segment in folder)
            {
                directory = new Uri(directory, Uri.EscapeDataString(segment) + "/");
            }
            if (folder.Count > 0 && await PropFindAsync(directory, ct) == HttpStatusCode.NotFound)
            {
                await CreateFoldersAsync(folder, ct);
            }
            var candidate = name;
            for (var attempt = 1; ; attempt++)
            {
                var address = new Uri(directory, Uri.EscapeDataString(candidate));
                var path = "/" + string.Join('/', [.. folder, candidate]);
                if (conflict == WebDavConflict.Replace)
                {
                    await SendAsync(HttpMethod.Put, address, ct, Outbound.FileContent(file));
                    return new WebDavResult(path, address, true);
                }
                if (!await ExistsAsync(address, ct) && await TryCreateAsync(address, file, ct))
                {
                    return new WebDavResult(path, address, true);
                }
                switch (conflict)
                {
                    case WebDavConflict.Skip:
                        return new WebDavResult(path, address, false);
                    case WebDavConflict.Fail:
                        throw new NodeException("webdav_file_exists", $"“{path}” already exists.");
                }
                if (attempt > MaxRenames)
                {
                    throw new NodeException("webdav_file_exists", string.Create(CultureInfo.InvariantCulture, $"“{name}” and {MaxRenames} numbered copies already exist."));
                }
                candidate = Numbered(name, attempt + 1);
            }
        }

        internal static string Numbered(string name, int n)
        {
            var dot = name.LastIndexOf('.');
            return dot > 0
                ? string.Create(CultureInfo.InvariantCulture, $"{name[..dot]} ({n}){name[dot..]}")
                : string.Create(CultureInfo.InvariantCulture, $"{name} ({n})");
        }

        /// <summary>Puts with If-None-Match, so a file created since the check is never overwritten. False when the name was taken.</summary>
        private async Task<bool> TryCreateAsync(Uri address, OutboundFile file, CancellationToken ct)
        {
            using var request = Request(HttpMethod.Put, address);
            request.Content = Outbound.FileContent(file);
            request.Headers.IfNoneMatch.Add(EntityTagHeaderValue.Any);
            using var response = await RawAsync(request, ct);
            if (response.StatusCode == HttpStatusCode.PreconditionFailed)
            {
                return false;
            }
            await Outbound.EnsureSuccessAsync(response, ct, NotStored);
            return true;
        }

        private async Task CreateFoldersAsync(IReadOnlyList<string> folder, CancellationToken ct)
        {
            var directory = _folder;
            foreach (var segment in folder)
            {
                directory = new Uri(directory, Uri.EscapeDataString(segment) + "/");
                using var request = Request(MkCol, directory);
                using var response = await RawAsync(request, ct);
                if (response.StatusCode is HttpStatusCode.Created or HttpStatusCode.MethodNotAllowed)
                {
                    continue;
                }
                if (response.StatusCode == HttpStatusCode.Conflict)
                {
                    throw Outbound.Classified("webdav_folder_missing", "The connection's folder doesn't exist on the server.", ExternalOutcome.Rejected, retryable: false);
                }
                await Outbound.EnsureSuccessAsync(response, ct, NotStored);
            }
        }

        private async Task<bool> ExistsAsync(Uri address, CancellationToken ct)
        {
            using var request = Request(HttpMethod.Head, address);
            using var response = await RawAsync(request, ct);
            if (response.StatusCode == HttpStatusCode.NotFound)
            {
                return false;
            }
            await Outbound.EnsureSuccessAsync(response, ct, NotStored);
            return true;
        }

        internal async Task<HttpStatusCode> PropFindAsync(Uri address, CancellationToken ct)
        {
            using var request = Request(PropFind, address);
            request.Headers.TryAddWithoutValidation("Depth", "0");
            request.Content = new StringContent("""<?xml version="1.0"?><d:propfind xmlns:d="DAV:"><d:prop><d:resourcetype/></d:prop></d:propfind>""", Encoding.UTF8, "application/xml");
            using var response = await RawAsync(request, ct);
            return response.StatusCode;
        }

        private async Task SendAsync(HttpMethod method, Uri address, CancellationToken ct, HttpContent? content = null)
        {
            using var request = Request(method, address);
            request.Content = content;
            using var response = await Outbound.SendAsync(connection.Http, request, ct, NotStored);
        }

        private async Task<HttpResponseMessage> RawAsync(HttpRequestMessage request, CancellationToken ct)
        {
            try
            {
                return await connection.Http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct);
            }
            catch (Exception e) when (Outbound.Failure(e, ct) is { } failure)
            {
                throw failure;
            }
        }

        private HttpRequestMessage Request(HttpMethod method, Uri address)
        {
            var request = new HttpRequestMessage(method, address);
            var credentials = Convert.ToBase64String(Encoding.UTF8.GetBytes($"{connection.Settings.Username}:{connection.Settings.Password}"));
            request.Headers.Authorization = new AuthenticationHeaderValue("Basic", credentials);
            return request;
        }
    }
}
