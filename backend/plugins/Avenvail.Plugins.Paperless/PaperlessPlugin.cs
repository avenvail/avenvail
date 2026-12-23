using System.ComponentModel.DataAnnotations;
using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Avenvail.Plugins.Capabilities;
using Avenvail.Plugins.Connections;
using Avenvail.Plugins.Workflows;

namespace Avenvail.Plugins.Paperless;

public sealed class PaperlessPlugin : IAvenvailPlugin
{
    public string Id => "avenvail.paperless";

    public void Configure(IAvenvailPluginBuilder plugin)
    {
        plugin.AddCapability<PaperlessDocuments>();
        plugin.AddConnectionType<PaperlessConnection, PaperlessConnectionType>();
        plugin.AddNode<SendToPaperlessNode, SendToPaperlessExecutor>();
    }
}

/// <summary>Files documents in Paperless-ngx.</summary>
public sealed class PaperlessDocuments : Capability<IPaperlessClient>
{
    public const string CapabilityId = "avenvail.paperless.documents";
    public const int CapabilityVersion = 1;
    public static readonly string CapabilityKey = KeyOf(CapabilityId, CapabilityVersion);

    public override string Id => CapabilityId;

    public override int Version => CapabilityVersion;

    public override string Name => "Paperless-ngx documents";
}

public enum PaperlessKind
{
    Tag,
    Correspondent,
    DocumentType,
}

/// <param name="Created">The document's date, when known.</param>
public sealed record PaperlessDocument(OutboundFile File, string? Title, DateOnly? Created, int? Correspondent, int? DocumentType, IReadOnlyList<int> Tags);

/// <param name="Status">PENDING, STARTED, SUCCESS, FAILURE or another Celery state, as Paperless reports it.</param>
/// <param name="DocumentId">The document consumption created, or the one it duplicates.</param>
public sealed record PaperlessTask(string Status, int? DocumentId, string? Result);

/// <summary>What <see cref="PaperlessConnectionType"/> lists for step settings.</summary>
public static class PaperlessLists
{
    public const string Tags = "tags";
    public const string Correspondents = "correspondents";
    public const string DocumentTypes = "document-types";
}

public interface IPaperlessClient
{
    /// <summary>The id of the tag, correspondent or document type with this name, ignoring case. Creates it when missing and <paramref name="create"/> is set, otherwise fails with <c>paperless_not_found</c>.</summary>
    Task<int> ResolveAsync(PaperlessKind kind, string name, bool create, CancellationToken ct);

    /// <summary>Uploads the document for consumption and returns the consumption task's id.</summary>
    Task<string> UploadAsync(PaperlessDocument document, CancellationToken ct);

    /// <summary>The consumption task, or null when Paperless doesn't know it yet.</summary>
    Task<PaperlessTask?> GetTaskAsync(string taskId, CancellationToken ct);

    /// <summary>The document's page in the Paperless web app.</summary>
    Uri DocumentUrl(int id);
}

public sealed class PaperlessConnection : ConnectionTypeDescriptor<PaperlessConnection.Settings>
{
    public sealed record Settings(
        [property: Setting("Address", Help = "Where you open Paperless in the browser, such as https://paperless.example.com."), Required, MaxLength(2000), RegularExpression(@"^https?://\S+$")] string Url,
        [property: Setting("API token", Help = "In Paperless: your profile › API Auth Token. Encrypted, and never shown again."), Required, Secret, MaxLength(500)] string Token);

    public override string Id => "avenvail.paperless.server";
    public override string Name => "Paperless-ngx";
    public override string Description => "Searchable archive for scanned documents";
    public override string Icon => "i-lucide-file-text";
    public override string? Logo => "i-simple-icons-paperlessngx";
    public override string Category => ConnectionCategories.Libraries;
    public override string? SetupUrl => "https://docs.paperless-ngx.com/api/#authorization";
    public override IReadOnlyList<string> Keywords => ["paperless", "paperless-ngx", "documents", "scans", "receipts", "dms"];
    public override IReadOnlyList<ProvidedCapability> Provides => [new(PaperlessDocuments.CapabilityId, PaperlessDocuments.CapabilityVersion)];
    public override TimeSpan Timeout => TimeSpan.FromSeconds(30);
    public override int MaxResponseBytes => 1024 * 1024;
    public override long MaxUploadBytes => 2L * 1024 * 1024 * 1024;

    protected override Uri? EndpointOf(Settings settings) => new(settings.Url);

    public static Uri Base(Settings settings) => new(settings.Url.TrimEnd('/') + "/");
}

public sealed partial class PaperlessConnectionType : IConnectionType<PaperlessConnection.Settings>
{
    /// <summary>Statuses Paperless answers without consuming anything.</summary>
    private static readonly int[] NotStored = [400, 401, 403, 404, 405, 413, 415];

    public object CreateClient(ConnectionContext<PaperlessConnection.Settings> connection, Capability capability) => new Client(connection);

    /// <summary>Lists one tag, which changes nothing.</summary>
    public async Task<ConnectionTestResult> TestAsync(ConnectionContext<PaperlessConnection.Settings> connection, CancellationToken ct)
    {
        var client = new Client(connection);
        HttpResponseMessage response;
        try
        {
            response = await client.RawAsync(client.Request(HttpMethod.Get, "api/tags/?page_size=1"), ct);
        }
        catch (Exception e) when (Outbound.Failure(e, ct) is { } failure)
        {
            return new ConnectionTestResult([new ConnectionCheck(ConnectionChecks.Reachable, "Reachable", CheckStatus.Failed, failure.Message)]);
        }
        using (response)
        {
            var reachable = new ConnectionCheck(ConnectionChecks.Reachable, "Reachable", CheckStatus.Passed, "Paperless answered.");
            if (response.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
            {
                return new ConnectionTestResult([reachable, new ConnectionCheck(ConnectionChecks.Auth, "API token", CheckStatus.Failed, "Paperless refused the API token.")]);
            }
            if (!response.IsSuccessStatusCode || !Outbound.IsJson(response.Content.Headers.ContentType))
            {
                return new ConnectionTestResult([new ConnectionCheck(ConnectionChecks.Reachable, "Reachable", CheckStatus.Failed,
                    string.Create(CultureInfo.InvariantCulture, $"This address doesn't look like Paperless-ngx ({(int)response.StatusCode}). Use the address you open Paperless at, without /api."))]);
            }
            var version = response.Headers.TryGetValues("X-Version", out var values) ? values.FirstOrDefault() : null;
            return new ConnectionTestResult([reachable,
                new ConnectionCheck(ConnectionChecks.Auth, "API token", CheckStatus.Passed, version is null ? "Paperless accepted the API token." : $"Paperless-ngx {version} accepted the API token.")]);
        }
    }

    [GeneratedRegex(@"#(\d+)\)?")]
    internal static partial Regex DocumentNumber();

    internal sealed class Client(ConnectionContext<PaperlessConnection.Settings> connection) : IPaperlessClient, IConnectionOptions
    {
        private readonly Uri _base = PaperlessConnection.Base(connection.Settings);

        public Uri DocumentUrl(int id) => new(_base, string.Create(CultureInfo.InvariantCulture, $"documents/{id}/details"));

        public async Task<int> ResolveAsync(PaperlessKind kind, string name, bool create, CancellationToken ct)
        {
            var path = PathOf(kind);
            using (var response = await Outbound.SendAsync(connection.Http, Request(HttpMethod.Get, $"{path}?name__iexact={Uri.EscapeDataString(name)}"), ct, NotStored))
            {
                var found = await Outbound.ReadJsonAsync(response, 256 * 1024, ct);
                if (found?["results"] is JsonArray results && results.OfType<JsonObject>().FirstOrDefault() is { } match && (int?)match["id"] is { } id)
                {
                    return id;
                }
            }
            if (!create)
            {
                throw new NodeException("paperless_not_found", $"Paperless has no {Name(kind)} called “{name}”.");
            }
            var request = Request(HttpMethod.Post, path);
            request.Content = new StringContent(new JsonObject { ["name"] = name, ["matching_algorithm"] = 0 }.ToJsonString(), Encoding.UTF8, "application/json");
            using var created = await Outbound.SendAsync(connection.Http, request, ct, NotStored);
            return (int?)(await Outbound.ReadJsonAsync(created, 64 * 1024, ct))?["id"]
                ?? throw Outbound.Classified("provider_invalid_response", $"Paperless didn't return the new {Name(kind)}'s id.", ExternalOutcome.Uncertain, retryable: false);
        }

        private const int ListPageSize = 500;
        private const int MaxListPages = 4;

        public async Task<IReadOnlyList<ConnectionOption>> ListOptionsAsync(string list, string? filter, CancellationToken ct)
        {
            PaperlessKind? kind = list switch
            {
                PaperlessLists.Tags => PaperlessKind.Tag,
                PaperlessLists.Correspondents => PaperlessKind.Correspondent,
                PaperlessLists.DocumentTypes => PaperlessKind.DocumentType,
                _ => null,
            };
            if (kind is null)
            {
                return [];
            }
            var names = new List<string>();
            for (var page = 1; page <= MaxListPages; page++)
            {
                using var request = Request(HttpMethod.Get, string.Create(CultureInfo.InvariantCulture, $"{PathOf(kind.Value)}?ordering=name&page_size={ListPageSize}&page={page}"));
                using var response = await Outbound.SendAsync(connection.Http, request, ct, NotStored);
                if (await Outbound.ReadJsonAsync(response, 1024 * 1024, ct) is not JsonObject body || body["results"] is not JsonArray results)
                {
                    throw Outbound.Classified("provider_invalid_response", $"Paperless didn't return a list of {Name(kind.Value)}s.", ExternalOutcome.Rejected, retryable: false);
                }
                names.AddRange(results.OfType<JsonObject>().Select(r => TextOf(r["name"])?.Trim()).OfType<string>().Where(n => n.Length is > 0 and <= SendToPaperlessNode.MaxName));
                if (results.Count == 0 || string.IsNullOrWhiteSpace(TextOf(body["next"])))
                {
                    break;
                }
            }
            return [.. names.Distinct(StringComparer.OrdinalIgnoreCase).Order(StringComparer.OrdinalIgnoreCase).Select(n => new ConnectionOption(n, n))];
        }

        private static string? TextOf(JsonNode? node) => node is JsonValue v && v.TryGetValue<string>(out var text) ? text : null;

        private static string PathOf(PaperlessKind kind) => kind switch
        {
            PaperlessKind.Tag => "api/tags/",
            PaperlessKind.Correspondent => "api/correspondents/",
            _ => "api/document_types/",
        };

        private static string Name(PaperlessKind kind) => kind switch
        {
            PaperlessKind.Tag => "tag",
            PaperlessKind.Correspondent => "correspondent",
            _ => "document type",
        };

        public async Task<string> UploadAsync(PaperlessDocument document, CancellationToken ct)
        {
            var form = new MultipartFormDataContent();
            var file = Outbound.FileContent(document.File);
            form.Add(file, "document", document.File.Name);
            if (!string.IsNullOrWhiteSpace(document.Title))
            {
                form.Add(new StringContent(document.Title), "title");
            }
            if (document.Created is { } created)
            {
                form.Add(new StringContent(created.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)), "created");
            }
            if (document.Correspondent is { } correspondent)
            {
                form.Add(new StringContent(correspondent.ToString(CultureInfo.InvariantCulture)), "correspondent");
            }
            if (document.DocumentType is { } type)
            {
                form.Add(new StringContent(type.ToString(CultureInfo.InvariantCulture)), "document_type");
            }
            foreach (var tag in document.Tags)
            {
                form.Add(new StringContent(tag.ToString(CultureInfo.InvariantCulture)), "tags");
            }
            var request = Request(HttpMethod.Post, "api/documents/post_document/");
            request.Content = form;
            using var response = await Outbound.SendAsync(connection.Http, request, ct, NotStored);
            var body = await Outbound.ReadBodyAsync(response, 16 * 1024, ct);
            var id = body switch
            {
                JsonValue v when v.TryGetValue<string>(out var s) => s,
                JsonObject o => (string?)o["task_id"],
                _ => null,
            };
            return string.IsNullOrWhiteSpace(id)
                ? throw Outbound.Classified("provider_invalid_response", "Paperless accepted the document but didn't return a task id.", ExternalOutcome.Uncertain, retryable: false)
                : id.Trim().Trim('"');
        }

        public async Task<PaperlessTask?> GetTaskAsync(string taskId, CancellationToken ct)
        {
            using var response = await Outbound.SendAsync(connection.Http, Request(HttpMethod.Get, $"api/tasks/?task_id={Uri.EscapeDataString(taskId)}"), ct, NotStored);
            var body = await Outbound.ReadJsonAsync(response, 256 * 1024, ct);
            var task = (body as JsonArray ?? body?["results"] as JsonArray)?.OfType<JsonObject>().FirstOrDefault();
            if (task is null)
            {
                return null;
            }
            // Paperless-ngx 3 answers lower-case statuses with result_data and related_document_ids; 2.x uses result and related_document.
            var data = task["result_data"] as JsonObject;
            var result = task["result"] is JsonValue r && r.TryGetValue<string>(out var text) ? text
                : data is null ? null : (string?)data["error"] ?? (string?)data["message"] ?? data.ToJsonString();
            var document = Number(task["related_document"]) ?? Number((task["related_document_ids"] as JsonArray)?.FirstOrDefault()) ?? Number(data?["document_id"]);
            if (document is null && result is not null && DocumentNumber().Match(result) is { Success: true } m)
            {
                document = int.Parse(m.Groups[1].Value, CultureInfo.InvariantCulture);
            }
            return new PaperlessTask(((string?)task["status"] ?? "PENDING").ToUpperInvariant(), document, result);
        }

        private static int? Number(JsonNode? node) => node switch
        {
            JsonValue v when v.TryGetValue<int>(out var n) => n,
            JsonValue v when v.TryGetValue<string>(out var s) && int.TryParse(s, CultureInfo.InvariantCulture, out var n) => n,
            _ => null,
        };

        internal HttpRequestMessage Request(HttpMethod method, string path)
        {
            var request = new HttpRequestMessage(method, new Uri(_base, path));
            request.Headers.Authorization = new AuthenticationHeaderValue("Token", connection.Settings.Token);
            // No version pin: Paperless-ngx 3 refuses the old ones, and these endpoints answer the same in every version.
            request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
            return request;
        }

        internal async Task<HttpResponseMessage> RawAsync(HttpRequestMessage request, CancellationToken ct)
        {
            using (request)
            {
                return await connection.Http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct);
            }
        }
    }
}
