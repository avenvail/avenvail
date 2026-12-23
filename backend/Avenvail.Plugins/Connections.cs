using System.Net;
using System.Net.Http.Headers;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Avenvail.Plugins.Workflows;

namespace Avenvail.Plugins.Connections;

// Experimental version 1 of the connection contract (https://docs.avenvail.dev/development/plugins#connections). It may change before 1.0.
//
// Lifetimes and ownership:
// - An IConnectionType implementation is resolved from the step's (or the test's) dependency injection scope.
// - A client returned by CreateClient belongs to one step or one test. Avenvail disposes it, and its HttpClient, when
//   the step ends; implement IDisposable or IAsyncDisposable if it holds anything. Never cache clients or HttpClients:
//   settings, secrets and limits can change between steps.
// - ConnectionContext.Http shares Avenvail's pooled connections. Don't dispose it and don't change its defaults.
// - A client creates and disposes its own HttpRequestMessage and HttpResponseMessage. Request values passed in by a
//   node (bodies, attachments) are read-only; a client opens their streams itself and disposes each one it opens.
// - Responses returned to nodes are fully read values. Nothing returned may hold a stream or a connection. A JsonNode
//   in a response is mutable and belongs to the caller from then on: the client must not keep, share or change it.

/// <summary>
/// A kind of outside service that nodes ask for, such as <c>notify</c> or <c>ai.chat</c>. Capabilities are versioned
/// on their own: a breaking change to the client interface is a new <see cref="Version"/>, registered next to the old
/// one, so nodes and connection types move over independently. Everything is keyed by <see cref="Key"/>.
/// </summary>
public abstract class Capability
{
    /// <summary>Core capabilities have short ids (<c>notify</c>); a plugin's own start with its plugin id.</summary>
    public abstract string Id { get; }

    /// <summary>The major version of the client interface, from 1.</summary>
    public abstract int Version { get; }

    public abstract string Name { get; }

    /// <summary>The interface a connection's client implements for this capability.</summary>
    public abstract Type ClientType { get; }

    /// <summary>Optional abilities a connection may or may not have, such as image input for a chat model.</summary>
    public virtual IReadOnlyList<CapabilityFeature> Features => [];

    /// <summary>The versioned identity, <c>id@version</c>, such as <c>notify@1</c>.</summary>
    public string Key => KeyOf(Id, Version);

    /// <summary>True when <see cref="SendTestAsync"/> is implemented.</summary>
    public virtual bool CanSendTest => false;

    /// <summary>
    /// Sends one harmless message through <paramref name="client"/>, only when the user asks for it. Returns what
    /// happened, for the user. Testing a connection never calls this.
    /// </summary>
    public virtual Task<string> SendTestAsync(object client, CancellationToken ct) => throw new NotSupportedException();

    public static string KeyOf(string id, int version) => $"{id}@{version}";
}

public abstract class Capability<TClient> : Capability
    where TClient : class
{
    public sealed override Type ClientType => typeof(TClient);

    public sealed override Task<string> SendTestAsync(object client, CancellationToken ct) => SendTestAsync((TClient)client, ct);

    protected virtual Task<string> SendTestAsync(TClient client, CancellationToken ct) => throw new NotSupportedException();
}

public sealed record CapabilityFeature(string Id, string Name, string Description = "");

/// <summary>A capability a connection type implements, and the features it can offer.</summary>
public sealed record ProvidedCapability(string Id, int Version, IReadOnlyList<string>? Features = null)
{
    public string Key => Capability.KeyOf(Id, Version);
}

/// <summary>Describes a connection type. Like node descriptors, these are data: forms and validation come from them.</summary>
public abstract class ConnectionTypeDescriptor
{
    public const int DefaultMaxRequestBytes = 256 * 1024;
    public const int DefaultMaxResponseBytes = 1024 * 1024;

    /// <summary>Lowercase and dot-separated, starting with the plugin id.</summary>
    public abstract string Id { get; }

    public abstract string Name { get; }

    public virtual string Description => "";

    /// <summary>A Lucide icon name.</summary>
    public virtual string Icon => "i-lucide-plug";

    public abstract IReadOnlyList<ProvidedCapability> Provides { get; }

    /// <summary>How long one request may take, including reading its response. At most 5 minutes.</summary>
    public virtual TimeSpan Timeout => TimeSpan.FromSeconds(10);

    /// <summary>The largest request body a client may send. At most 32 MiB.</summary>
    public virtual int MaxRequestBytes => DefaultMaxRequestBytes;

    /// <summary>The largest response a client may read. At most 16 MiB.</summary>
    public virtual int MaxResponseBytes => DefaultMaxResponseBytes;

    /// <summary>
    /// The largest file a client may stream in one request with <see cref="Outbound.FileContent"/>, or 0 when it
    /// streams none. Streamed files don't count against <see cref="MaxRequestBytes"/>, and each adds time to
    /// <see cref="Timeout"/> at <see cref="Outbound.MinUploadBytesPerSecond"/>.
    /// </summary>
    public virtual long MaxUploadBytes => 0;

    /// <summary>
    /// The largest response a client may stream to a file instead of reading into memory, such as audio a worker makes, or 0
    /// for none beyond <see cref="MaxResponseBytes"/>. At most 4 GiB. Clients still pass their own limit to each read.
    /// </summary>
    public virtual long MaxDownloadBytes => 0;

    /// <summary>
    /// The version of the settings record, from 1. Raise it when stored settings need changing to bind, and handle
    /// the older versions in <see cref="MigrateSettings"/>. Independent of capability versions.
    /// </summary>
    public virtual int SettingsVersion => 1;

    /// <summary>A record whose properties are the connection's settings. Mark secrets with <see cref="SecretAttribute"/>.</summary>
    public abstract Type SettingsType { get; }

    /// <summary>
    /// Stored settings (secrets included, as plain values) from <paramref name="fromVersion"/> brought up to
    /// <see cref="SettingsVersion"/>. Avenvail stores the result. Return null when they can't be migrated; the user
    /// is then asked to set the connection up again.
    /// </summary>
    public virtual JsonObject? MigrateSettings(int fromVersion, JsonObject settings) => null;

    /// <summary>The address requests go to, shown to the user and used to tell local from remote. Never include secrets.</summary>
    public abstract Uri? Endpoint(object settings);

    /// <summary>The schemes <see cref="Endpoint"/> may use. Requests only go to http and https; a type that connects with <see cref="ConnectionContext{TSettings}.ConnectAsync"/> adds its own.</summary>
    public virtual IReadOnlyList<string> EndpointSchemes => ["http", "https"];

    /// <summary>
    /// The only origins (scheme, host and port) the connection may send to, on every request, redirect and
    /// <see cref="ConnectionContext{TSettings}.ReachAsync"/>, on top of the outbound rules. By default the endpoint's
    /// origin. Empty sends nowhere.
    /// </summary>
    public abstract IReadOnlyList<Uri> Origins(object settings);

    /// <summary>
    /// Sends to any address the outbound rules allow, ignoring <see cref="Origins"/>. Only for types without secret
    /// settings: registration refuses a type that has secrets and sets this.
    /// </summary>
    public virtual bool AnyOrigin => false;

    /// <summary>
    /// Asks for the secrets again when <see cref="Endpoint"/> changes, instead of sending the stored ones to the new
    /// address. For credentials that open more than Avenvail uses, such as a mailbox's password.
    /// </summary>
    public virtual bool SecretsBoundToEndpoint => false;

    /// <summary>The features a connection with these settings provides, by capability key. All the declared ones unless overridden.</summary>
    public abstract IReadOnlyDictionary<string, IReadOnlyList<string>> Features(object settings);

    /// <summary>
    /// A message for the user when settings that pass their attributes still can't be used together, such as an address
    /// that doesn't parse. Checked when a connection is saved. Null when they're fine.
    /// </summary>
    public virtual string? Problem(object settings) => null;

    /// <summary>
    /// Ready-made starting points for this type, such as one provider's address, shown when adding a connection. A
    /// preset only fills in settings; the connection works the same as one set up by hand.
    /// </summary>
    public virtual IReadOnlyList<ConnectionPreset> Presets => [];

    /// <summary>Where the service is listed when adding a connection, by what it's for. One of <see cref="ConnectionCategories"/>, or a new id of your own.</summary>
    public virtual string Category => ConnectionCategories.Other;

    /// <summary>
    /// The subheading the service is listed under within its category, by how it runs. One of <see cref="ConnectionGroups"/>,
    /// or null for none. <see cref="ConnectionGroups.Custom"/> marks generic connections to an API of your own, listed last.
    /// </summary>
    public virtual string? Group => null;

    /// <summary>The service's logo as an icon name, such as <c>i-simple-icons-discord</c>. <see cref="Icon"/> when null.</summary>
    public virtual string? Logo => null;

    /// <summary>Where users find the credentials or setup steps the service needs.</summary>
    public virtual string? SetupUrl => null;

    /// <summary>Other words people search for the service by.</summary>
    public virtual IReadOnlyList<string> Keywords => [];

    /// <summary>Lists the type itself when adding a connection. By default only types without presets are listed; presets always are.</summary>
    public virtual bool Listed => Presets.Count == 0;
}

/// <summary>The categories services are listed in when adding a connection, by what they're for. Listed in this order.</summary>
public static class ConnectionCategories
{
    public const string Ai = "ai";
    public const string Ocr = "ocr";
    public const string Media = "media";
    public const string Transcription = "transcription";
    public const string Notifications = "notifications";
    public const string Email = "email";
    public const string Storage = "storage";
    public const string Libraries = "libraries";
    public const string SmartHome = "smart-home";
    public const string Webhooks = "webhooks";
    public const string Other = "other";
}

/// <summary>Subheadings within a category, by how the service runs.</summary>
public static class ConnectionGroups
{
    public const string Hosted = "hosted";
    public const string Local = "local";
    public const string Gateways = "gateways";

    /// <summary>A generic connection to an API of your own, such as any OpenAI-compatible endpoint. Always listed last.</summary>
    public const string Custom = "custom";
}

/// <summary>A starting point for a connection: a name, an icon and some settings, such as a provider's address.</summary>
/// <param name="Id">Lowercase, unique within the type.</param>
/// <param name="Settings">Values for some of the type's settings. Never secrets.</param>
/// <param name="Hosting">Where the service usually runs. Shown to the user as a hint only: the address decides.</param>
public sealed record ConnectionPreset(string Id, string Name, string Description, string Icon, JsonObject Settings, ConnectionHosting Hosting)
{
    /// <summary>A path on the docs site that explains this preset, such as <c>/connections/ai-providers#ollama</c>.</summary>
    public string? DocsPath { get; init; }

    /// <summary>Where the preset is listed when adding a connection. The type's <see cref="ConnectionTypeDescriptor.Category"/> when null.</summary>
    public string? Category { get; init; }

    /// <summary>The subheading the preset is listed under. The type's <see cref="ConnectionTypeDescriptor.Group"/> when null.</summary>
    public string? Group { get; init; }

    /// <summary>The service's logo as an icon name. <see cref="Icon"/> when null.</summary>
    public string? Logo { get; init; }

    /// <summary>Where users find the credentials or setup steps the service needs, such as its API keys page.</summary>
    public string? SetupUrl { get; init; }

    public IReadOnlyList<string> Keywords { get; init; } = [];

    /// <summary>Setup notes shown on the service's configuration screen, such as which model names it takes. The listing shows only <see cref="Description"/>.</summary>
    public string? Setup { get; init; }

    /// <summary>Settings shown under Advanced for this preset, such as a hosted provider's fixed address.</summary>
    public IReadOnlyList<string> Advanced { get; init; } = [];

    /// <summary>Advanced settings shown with the main ones for this preset.</summary>
    public IReadOnlyList<string> Primary { get; init; } = [];

    /// <summary>Optional settings this preset can't work without, such as a hosted provider's API key. Checked when adding a connection.</summary>
    public IReadOnlyList<string> Required { get; init; } = [];
}

/// <summary>
/// Where a preset's service usually runs. Informational: Avenvail never relies on it, and privacy notices name the
/// connection's actual address.
/// </summary>
public enum ConnectionHosting
{
    /// <summary>On the same machine or network as Avenvail, such as Ollama.</summary>
    Local,

    /// <summary>Software the user runs on their own servers, such as vLLM.</summary>
    SelfHosted,

    /// <summary>A provider's own service, such as OpenAI.</summary>
    Hosted,

    /// <summary>A service that routes requests on to other providers, such as OpenRouter.</summary>
    Gateway,
}

public abstract class ConnectionTypeDescriptor<TSettings> : ConnectionTypeDescriptor
    where TSettings : class
{
    public sealed override Type SettingsType => typeof(TSettings);

    public sealed override Uri? Endpoint(object settings) => EndpointOf((TSettings)settings);

    public sealed override IReadOnlyList<Uri> Origins(object settings) => OriginsOf((TSettings)settings);

    public sealed override IReadOnlyDictionary<string, IReadOnlyList<string>> Features(object settings) => FeaturesOf((TSettings)settings);

    public sealed override string? Problem(object settings) => ProblemOf((TSettings)settings);

    protected virtual string? ProblemOf(TSettings settings) => null;

    protected abstract Uri? EndpointOf(TSettings settings);

    protected virtual IReadOnlyList<Uri> OriginsOf(TSettings settings) => EndpointOf(settings) is { } endpoint ? [new Uri(endpoint.GetLeftPart(UriPartial.Authority))] : [];

    protected virtual IReadOnlyDictionary<string, IReadOnlyList<string>> FeaturesOf(TSettings settings) =>
        Provides.ToDictionary(p => p.Key, p => p.Features ?? []);
}

/// <summary>Marker for <see cref="IConnectionType{TSettings}"/>.</summary>
public interface IConnectionType;

/// <summary>The implementation of a connection type. Resolved from the step's (or the test's) dependency injection scope.</summary>
public interface IConnectionType<TSettings> : IConnectionType
    where TSettings : class
{
    /// <summary>A new client for <paramref name="capability"/>, implementing its <see cref="Capability.ClientType"/>.</summary>
    object CreateClient(ConnectionContext<TSettings> connection, Capability capability);

    /// <summary>
    /// Checks the connection without changing anything outside: no messages, no deliveries, nothing a receiver could
    /// act on. Use <see cref="ConnectionContext{TSettings}.ReachAsync"/> when a request could do that. Report each part
    /// with <see cref="ConnectionChecks"/>.
    /// </summary>
    Task<ConnectionTestResult> TestAsync(ConnectionContext<TSettings> connection, CancellationToken ct);
}

/// <summary>What a connection type's client gets: the decrypted settings and the only route to the network.</summary>
public sealed class ConnectionContext<TSettings>
    where TSettings : class
{
    public required Guid Id { get; init; }

    public required int Revision { get; init; }

    public required string Name { get; init; }

    /// <summary>With secrets decrypted. Never put them in outputs, logs or exception messages.</summary>
    public required TSettings Settings { get; init; }

    /// <summary>The features this connection provides, by capability key.</summary>
    public required IReadOnlyDictionary<string, IReadOnlyList<string>> Features { get; init; }

    /// <summary>
    /// Applies the outbound rules, the connection's origins, the type's timeout and request size, and the connection's
    /// usage limits, and counts every request, retries and probes included. Owned by Avenvail: don't dispose it.
    /// </summary>
    public required HttpClient Http { get; init; }

    public required IConnectionUsage Usage { get; init; }

    /// <summary>
    /// Opens a connection to the address (with TLS for https) and closes it without sending a request, under the same
    /// origins, address rules and timeout as <see cref="Http"/>.
    /// </summary>
    public required Func<Uri, CancellationToken, Task> Reach { get; init; }

    public Task ReachAsync(Uri address, CancellationToken ct) => Reach(address, ct);

    /// <summary>
    /// Opens a TCP connection to the host and port, for a service that doesn't speak HTTP such as SMTP, under the same
    /// address rules and usage limits as <see cref="Http"/>. The origins must include the host and port, whatever their
    /// scheme. It counts as one request, and connecting is limited to <see cref="Timeout"/>. The client disposes the stream.
    /// </summary>
    public Func<string, int, CancellationToken, Task<Stream>> Connect { get; init; } = (_, _, _) => throw new NotSupportedException("This connection can't open TCP connections.");

    public Task<Stream> ConnectAsync(string host, int port, CancellationToken ct) => Connect(host, port, ct);

    /// <summary>How long one request may take: the type's timeout, or the connection's own when it's shorter.</summary>
    public TimeSpan Timeout { get; init; } = TimeSpan.FromSeconds(10);

    /// <summary>
    /// Random text that stands for this server and says nothing about it. Emails carry it in
    /// <see cref="Capabilities.Email.ServerMarkHeader"/>.
    /// </summary>
    public string ServerMark { get; init; } = "";

    public bool Has(Capability capability, string feature) => Features.TryGetValue(capability.Key, out var f) && f.Contains(feature);
}

/// <summary>Usage a client reports beyond the request count, which is kept automatically.</summary>
public interface IConnectionUsage
{
    /// <summary>
    /// Reserves <paramref name="estimate"/> tokens against the connection's daily token budget before a request, and
    /// fails with <c>connection_limit_reached</c> (the step waits) when it doesn't fit. Then call exactly one of
    /// <see cref="ITokenReservation.SettleAsync"/> or <see cref="ITokenReservation.ReleaseAsync"/>; later calls do
    /// nothing. A reservation left open, settled with an unknown count, or for a request whose outcome is
    /// <see cref="ExternalOutcome.Uncertain"/>, stays charged at the estimate.
    /// </summary>
    Task<ITokenReservation> ReserveTokensAsync(int estimate, CancellationToken ct);

    /// <summary>The connection's daily token budget, or null when it has none.</summary>
    long? TokenBudget { get; }
}

/// <summary>Settles to the day it was reserved on, whenever it is settled.</summary>
public interface ITokenReservation
{
    /// <summary>The provider's counts for the request. Pass null for a count it didn't report; it is shown as unknown and the estimate stays charged.</summary>
    Task SettleAsync(int? input, int? output, CancellationToken ct);

    /// <summary>Gives the estimate back. Only for a request that wasn't sent (<see cref="ExternalOutcome.NotSent"/>).</summary>
    Task ReleaseAsync(CancellationToken ct);
}

/// <summary>How a connection test went. Only required checks decide whether the connection is verified.</summary>
public enum ConnectionTestStatus
{
    /// <summary>Every required check passed.</summary>
    Passed,

    /// <summary>The required checks passed, with a warning or a failed optional probe.</summary>
    Warning,

    /// <summary>A required check failed.</summary>
    Failed,

    /// <summary>Nothing required was checked, or a required check was skipped. Not a success.</summary>
    Unverified,
}

public sealed record ConnectionTestResult(IReadOnlyList<ConnectionCheck> Checks, IReadOnlyDictionary<string, IReadOnlyList<string>>? DetectedFeatures = null)
{
    public ConnectionTestStatus Status
    {
        get
        {
            var required = Checks.Where(c => !c.Optional).ToList();
            if (required.Any(c => c.Status == CheckStatus.Failed))
            {
                return ConnectionTestStatus.Failed;
            }
            if (required.Count == 0 || required.Any(c => c.Status == CheckStatus.Skipped))
            {
                return ConnectionTestStatus.Unverified;
            }
            return Checks.Any(c => c.Status == CheckStatus.Warning || (c.Optional && c.Status == CheckStatus.Failed))
                ? ConnectionTestStatus.Warning
                : ConnectionTestStatus.Passed;
        }
    }

    public bool Passed => Status is ConnectionTestStatus.Passed or ConnectionTestStatus.Warning;
}

/// <param name="Optional">A capability probe, such as one feature, rather than something the connection needs to work.</param>
public sealed record ConnectionCheck(string Id, string Name, CheckStatus Status, string? Message = null, bool Optional = false);

public enum CheckStatus
{
    Passed,
    Warning,
    Failed,
    Skipped,
}

/// <summary>Standard check ids, so the app can show each part of a connection test the same way for every type.</summary>
public static class ConnectionChecks
{
    /// <summary>The service answered at all.</summary>
    public const string Reachable = "reachable";

    /// <summary>The credentials were accepted.</summary>
    public const string Auth = "auth";

    /// <summary>The mailbox's folders can be listed.</summary>
    public const string Folders = "folders";

    /// <summary>The configured model or resource exists.</summary>
    public const string Model = "model";

    /// <summary>One feature of one capability works, such as <c>feature:http@1/deduplicates</c>. Optional.</summary>
    public static string Feature(Capability capability, string feature) => Feature(capability.Key, feature);

    public static string Feature(string capabilityKey, string feature) => $"feature:{capabilityKey}/{feature}";
}

/// <summary>A connection setting that is a secret: encrypted at rest, never sent back to the browser, and redacted from records.</summary>
[AttributeUsage(AttributeTargets.Property | AttributeTargets.Parameter)]
public sealed class SecretAttribute : Attribute;

/// <summary>A node setting naming a connection that provides <paramref name="capability"/> with every one of <see cref="Features"/>.</summary>
[AttributeUsage(AttributeTargets.Property | AttributeTargets.Parameter)]
public sealed class ConnectionAttribute(string capability, int version = 1) : Attribute
{
    public string Capability { get; } = capability;

    public int Version { get; } = version;

    public string[] Features { get; init; } = [];

    public string Key => Connections.Capability.KeyOf(Capability, Version);
}

/// <summary>
/// Asks for another capability instead of the setting's <see cref="ConnectionAttribute"/> while another setting has
/// this value, such as a method choice between two kinds of model. The first one that matches applies.
/// </summary>
[AttributeUsage(AttributeTargets.Property | AttributeTargets.Parameter, AllowMultiple = true)]
public sealed class ConnectionWhenAttribute(string setting, object? value, string capability, int version = 1) : Attribute
{
    /// <summary>The other setting's name, in camelCase.</summary>
    public string Setting { get; } = setting;

    public object? Value { get; } = value;

    public string Capability { get; } = capability;

    public int Version { get; } = version;

    public string[] Features { get; init; } = [];

    public ConnectionAttribute Connection => new(Capability, Version) { Features = Features };
}

/// <summary>
/// Offers values for a string or string list setting from the connection in another setting of the same step, such as
/// the entities on a Home Assistant server. The connection's client implements <see cref="IConnectionOptions"/>. The
/// editor suggests them but still takes any text, so the setting validates its values itself.
/// </summary>
[AttributeUsage(AttributeTargets.Property | AttributeTargets.Parameter)]
public sealed class ConnectionOptionsAttribute(string list) : Attribute
{
    /// <summary>Which list to ask the connection for, such as <c>entities</c>.</summary>
    public string List { get; } = list;

    /// <summary>The connection setting's name, in camelCase.</summary>
    public string Connection { get; init; } = "connection";

    /// <summary>Another setting, in camelCase, whose value narrows the list, such as the action whose targets are listed.</summary>
    public string? FilterBy { get; init; }

    /// <summary>The step matches values ignoring case, such as album names. Ids that must match exactly leave it off.</summary>
    public bool IgnoreCase { get; init; }
}

/// <summary>Lists values a setting with <see cref="ConnectionOptionsAttribute"/> can take. Must change nothing outside.</summary>
public interface IConnectionOptions
{
    /// <param name="list">The attribute's <see cref="ConnectionOptionsAttribute.List"/>.</param>
    /// <param name="filter">The value of the <see cref="ConnectionOptionsAttribute.FilterBy"/> setting, or null.</param>
    Task<IReadOnlyList<ConnectionOption>> ListOptionsAsync(string list, string? filter, CancellationToken ct);
}

/// <param name="Value">What the setting stores.</param>
/// <param name="Group">A heading the option is listed under, such as a domain.</param>
public sealed record ConnectionOption(string Value, string Label, string? Description = null, string? Group = null);

public sealed record ConnectionRef(Guid Id);

/// <summary>Resolves connections for a step. Checks the owner's access, the capability, features and usage limits.</summary>
public interface IWorkflowConnections
{
    /// <summary>
    /// A new client for the capability whose client interface is <typeparamref name="TClient"/>, which must be the one
    /// the setting naming <paramref name="connection"/> declares. Fails with <c>connection_unavailable</c> or
    /// <c>connection_missing_feature</c>. Avenvail disposes it when the step ends.
    /// </summary>
    Task<TClient> GetAsync<TClient>(ConnectionRef connection, CancellationToken ct)
        where TClient : class;

    /// <summary>The features the connection provides right now for the capability whose client is <typeparamref name="TClient"/>.</summary>
    Task<IReadOnlyList<string>> FeaturesAsync<TClient>(ConnectionRef connection, CancellationToken ct)
        where TClient : class;
}

/// <summary>What is known about whether a service acted on a request that failed. When in doubt, it is <see cref="Uncertain"/>.</summary>
public enum ExternalOutcome
{
    /// <summary>
    /// None of the request left Avenvail: the outbound rules refused it, it was too large, or the connection failed
    /// before any of it was written.
    /// </summary>
    NotSent,

    /// <summary>
    /// The service established that it didn't act on the request. Avenvail never infers this from a status code; only a
    /// connection type that knows its service claims it, as with <see cref="Outbound.EnsureSuccessAsync"/>'s
    /// <c>rejected</c> statuses.
    /// </summary>
    Rejected,

    /// <summary>Anything else: the service may have acted, as after any error status, a timeout or a dropped connection.</summary>
    Uncertain,
}

/// <summary>
/// Classifies outbound failures the same way for every plugin. It says only what happened to the request; whether the
/// step retries, waits or asks the user is the engine's decision, from the outcome and the node's retry safety.
/// </summary>
public static class Outbound
{
    public const int MaxErrorDetailBytes = 4 * 1024;
    public const int MaxErrorDetailCharacters = 200;

    /// <summary>The slowest upload a streamed file is given time for, on top of the connection's timeout.</summary>
    public const int MinUploadBytesPerSecond = 256 * 1024;

    /// <summary>
    /// A request body, or a multipart part, that streams <paramref name="file"/> instead of buffering it. Only for
    /// connection types with a <see cref="ConnectionTypeDescriptor.MaxUploadBytes"/>. The file is opened each time
    /// the body is sent, so a redirect that keeps the body sends it again.
    /// </summary>
    public static HttpContent FileContent(Capabilities.OutboundFile file) => new OutboundFileContent(file);

    /// <summary>
    /// Throws the classified step error when the response isn't a success. Its outcome is
    /// <see cref="ExternalOutcome.Uncertain"/> unless the status is in <paramref name="rejected"/>: statuses the
    /// service documents as not acting on the request. The provider's own message, sanitized, goes in
    /// <see cref="NodeException.Detail"/>.
    /// </summary>
    public static async Task EnsureSuccessAsync(HttpResponseMessage response, CancellationToken ct, IReadOnlyCollection<int>? rejected = null)
    {
        if (response.IsSuccessStatusCode)
        {
            return;
        }
        var status = (int)response.StatusCode;
        var detail = await ReadDetailAsync(response, ct);
        var outcome = rejected?.Contains(status) == true ? ExternalOutcome.Rejected : ExternalOutcome.Uncertain;
        var (after, at) = RetryAfter(response.Headers.RetryAfter);
        throw status switch
        {
            429 => Classified("provider_throttled", $"The service asked to slow down ({status}).", outcome, after ?? (at is null ? TimeSpan.FromSeconds(30) : null), retryAt: at, detail: detail),
            401 or 403 => Classified("connection_auth_failed", $"The service refused the credentials ({status}).", outcome, retryable: false, detail: detail),
            >= 500 or 408 or 425 => Classified("provider_error", $"The service failed ({status}).", outcome, after, retryAt: at, detail: detail),
            _ => Classified("provider_rejected", $"The service refused the request ({status}).", outcome, retryable: false, detail: detail),
        };
    }

    /// <summary>
    /// The classified step error for an exception from sending a request or reading its response, or null when it
    /// isn't one. <see cref="ExternalOutcome.NotSent"/> only when Avenvail knows none of the request was written.
    /// Messages never include the exception's own text.
    /// </summary>
    public static NodeException? Failure(Exception e, CancellationToken ct)
    {
        bool? sent = null;
        HttpRequestError? error = null;
        var timedOut = false;
        var transport = false;
        for (var inner = e; inner is not null; inner = inner.InnerException)
        {
            switch (inner)
            {
                case NodeException { Outcome: not null } classified:
                    return classified;
                case OutboundSendException s:
                    sent ??= s.Sent;
                    break;
                case OutboundBlockedException b:
                    return Classified("outbound_blocked", b.Message, sent == true ? ExternalOutcome.Uncertain : ExternalOutcome.NotSent, retryable: false);
                case OutboundLimitException { Request: true } l:
                    return Classified("request_too_large", l.Message, ExternalOutcome.NotSent, retryable: false);
                case OutboundLimitException l:
                    return Classified("response_too_large", l.Message, ExternalOutcome.Uncertain);
                case TimeoutException:
                    timedOut = true;
                    break;
                case OperationCanceledException when ct.IsCancellationRequested:
                    return null;
                case OperationCanceledException:
                    timedOut = true;
                    break;
                case HttpRequestException h:
                    transport = true;
                    error ??= h.HttpRequestError;
                    break;
                case IOException or SocketException:
                    transport = true;
                    break;
            }
        }
        if (!timedOut && !transport)
        {
            return null;
        }
        if (sent == false)
        {
            return timedOut
                ? Classified("connection_timeout", "The service didn't accept the connection in time.", ExternalOutcome.NotSent)
                : Classified("connection_unreachable", error switch
                {
                    HttpRequestError.NameResolutionError => "The service's address couldn't be found.",
                    HttpRequestError.SecureConnectionError => "A secure connection to the service couldn't be made.",
                    _ => "Couldn't connect to the service.",
                }, ExternalOutcome.NotSent);
        }
        return timedOut
            ? Classified("connection_timeout", "The service didn't finish answering in time.", ExternalOutcome.Uncertain)
            : Classified("connection_lost", "The connection to the service failed. It may have received the request.", ExternalOutcome.Uncertain);
    }

    /// <summary>Sends the request and classifies failures with <see cref="Failure"/> and <see cref="EnsureSuccessAsync"/>.</summary>
    public static async Task<HttpResponseMessage> SendAsync(HttpClient http, HttpRequestMessage request, CancellationToken ct, IReadOnlyCollection<int>? rejected = null)
    {
        HttpResponseMessage response;
        try
        {
            response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct);
        }
        catch (Exception e) when (Failure(e, ct) is { } failure)
        {
            throw failure;
        }
        try
        {
            await EnsureSuccessAsync(response, ct, rejected);
        }
        catch
        {
            response.Dispose();
            throw;
        }
        return response;
    }

    /// <summary>
    /// Sends a request for a connection test: the response whatever its status, or the classified failure's message
    /// when it couldn't be sent. The caller disposes the response.
    /// </summary>
    public static async Task<(HttpResponseMessage? Response, string? Failure)> ProbeAsync(HttpClient http, HttpRequestMessage request, CancellationToken ct)
    {
        try
        {
            return (await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct), null);
        }
        catch (Exception e) when (Failure(e, ct) is { } failure)
        {
            return (null, failure.Message);
        }
    }

    /// <summary>
    /// The response body as text, reading at most <paramref name="maxBytes"/>. A longer body fails with
    /// <c>response_too_large</c>; it is never cut.
    /// </summary>
    public static async Task<string> ReadTextAsync(HttpResponseMessage response, int maxBytes, CancellationToken ct)
    {
        var bytes = await ReadBytesAsync(response, maxBytes, ct);
        return Encoding(response).GetString(bytes);
    }

    /// <summary>
    /// The response body as JSON, or null when it is empty. A body over <paramref name="maxBytes"/> fails with
    /// <c>response_too_large</c> and one that isn't valid JSON with <c>provider_invalid_response</c>. The result
    /// belongs to the caller.
    /// </summary>
    public static async Task<JsonNode?> ReadJsonAsync(HttpResponseMessage response, int maxBytes, CancellationToken ct)
    {
        var bytes = await ReadBytesAsync(response, maxBytes, ct);
        if (bytes.Length == 0)
        {
            return null;
        }
        try
        {
            return JsonNode.Parse(bytes);
        }
        catch (JsonException)
        {
            throw Classified("provider_invalid_response", "The service's answer isn't valid JSON.", ExternalOutcome.Uncertain);
        }
    }

    /// <summary>JSON when the response says it is JSON, otherwise text, under the same rules as <see cref="ReadJsonAsync"/>.</summary>
    public static async Task<JsonNode?> ReadBodyAsync(HttpResponseMessage response, int maxBytes, CancellationToken ct) =>
        IsJson(response.Content.Headers.ContentType)
            ? await ReadJsonAsync(response, maxBytes, ct)
            : await ReadTextAsync(response, maxBytes, ct) is { Length: > 0 } text ? JsonValue.Create(text) : null;

    public static bool IsJson(MediaTypeHeaderValue? type) =>
        type?.MediaType is { } media && (media.Equals("application/json", StringComparison.OrdinalIgnoreCase) || media.EndsWith("+json", StringComparison.OrdinalIgnoreCase));

    /// <summary>
    /// A short excerpt of a provider's error: cut to <see cref="MaxErrorDetailCharacters"/>, without control
    /// characters, addresses' queries or anything that looks like a key or token. Avenvail also removes the
    /// connection's own secrets, and drops the excerpt when it still contains part of one.
    /// </summary>
    public static string? Sanitize(string? message)
    {
        if (string.IsNullOrWhiteSpace(message))
        {
            return null;
        }
        var text = string.Join(' ', message.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
        text = new string([.. text.Where(c => !char.IsControl(c))]);
        text = System.Text.RegularExpressions.Regex.Replace(text, @"(https?://[^\s?#]+)[?#]\S*", "$1?…");
        text = System.Text.RegularExpressions.Regex.Replace(text, @"(?i)\b(bearer|basic|token|key|secret|password)([\s:=""']+)\S+", "$1$2[redacted]");
        text = System.Text.RegularExpressions.Regex.Replace(text, @"[A-Za-z0-9_\-\.]{32,}", "[redacted]");
        return text.Length > MaxErrorDetailCharacters ? text[..MaxErrorDetailCharacters] + "…" : text;
    }

    /// <param name="retryAfter">How long the service asked to wait.</param>
    /// <param name="retryAt">When the service asked to be tried again. The engine bounds both.</param>
    /// <param name="detail">The provider's own words, already passed through <see cref="Sanitize"/>.</param>
    public static NodeException Classified(string code, string message, ExternalOutcome outcome, TimeSpan? retryAfter = null, bool retryable = true, DateTimeOffset? retryAt = null, string? detail = null) =>
        new(code, message, retryable && outcome != ExternalOutcome.Rejected) { Outcome = outcome, RetryAfter = retryAfter, RetryAt = retryAt, Detail = detail };

    /// <summary>
    /// The response body, reading at most <paramref name="maxBytes"/>. A longer body fails with <c>response_too_large</c>;
    /// it is never cut. Counts the bytes actually read; a declared length only refuses early.
    /// </summary>
    /// <summary>Streams the response into <paramref name="destination"/>, failing once it passes <paramref name="maxBytes"/>.</summary>
    /// <returns>The bytes written.</returns>
    public static async Task<long> CopyToAsync(HttpResponseMessage response, Stream destination, long maxBytes, CancellationToken ct)
    {
        try
        {
            if (response.Content.Headers.ContentLength > maxBytes)
            {
                throw new OutboundLimitException($"The service's response is larger than {Size(maxBytes)}.");
            }
            await using var stream = await response.Content.ReadAsStreamAsync(ct);
            var chunk = new byte[81920];
            long total = 0;
            int read;
            while ((read = await stream.ReadAsync(chunk, ct)) > 0)
            {
                total += read;
                if (total > maxBytes)
                {
                    throw new OutboundLimitException($"The service's response is larger than {Size(maxBytes)}.");
                }
                await destination.WriteAsync(chunk.AsMemory(0, read), ct);
            }
            return total;
        }
        catch (Exception e) when (e is not NodeException && Failure(e, ct) is { } failure)
        {
            throw failure;
        }
    }

    public static async Task<byte[]> ReadBytesAsync(HttpResponseMessage response, int maxBytes, CancellationToken ct)
    {
        try
        {
            if (response.Content.Headers.ContentLength > maxBytes)
            {
                throw new OutboundLimitException($"The service's response is larger than {Size(maxBytes)}.");
            }
            await using var stream = await response.Content.ReadAsStreamAsync(ct);
            using var buffer = new MemoryStream();
            var chunk = new byte[16 * 1024];
            int read;
            while ((read = await stream.ReadAsync(chunk, ct)) > 0)
            {
                if (buffer.Length + read > maxBytes)
                {
                    throw new OutboundLimitException($"The service's response is larger than {Size(maxBytes)}.");
                }
                buffer.Write(chunk, 0, read);
            }
            return buffer.ToArray();
        }
        catch (Exception e) when (e is not NodeException && Failure(e, ct) is { } failure)
        {
            throw failure;
        }
    }

    private static Encoding Encoding(HttpResponseMessage response)
    {
        try
        {
            return response.Content.Headers.ContentType?.CharSet is { Length: > 0 } charset ? System.Text.Encoding.GetEncoding(charset.Trim('"')) : System.Text.Encoding.UTF8;
        }
        catch (ArgumentException)
        {
            return System.Text.Encoding.UTF8;
        }
    }

    private static (TimeSpan? After, DateTimeOffset? At) RetryAfter(RetryConditionHeaderValue? retryAfter) => retryAfter switch
    {
        { Delta: { } delta } => (delta, null),
        { Date: { } date } => (null, date),
        _ => (null, null),
    };

    private static async Task<string?> ReadDetailAsync(HttpResponseMessage response, CancellationToken ct)
    {
        if (!IsJson(response.Content.Headers.ContentType))
        {
            return null;
        }
        try
        {
            var json = await ReadJsonAsync(response, MaxErrorDetailBytes, ct);
            return Sanitize(Message(json, 0));
        }
        catch (Exception e) when (e is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            return null;
        }
    }

    /// <summary>A string, or the first message field of an object or of its <c>error</c>. Arrays, numbers and anything malformed give nothing.</summary>
    private static string? Message(JsonNode? node, int depth)
    {
        switch (node)
        {
            case JsonValue v when v.GetValueKind() == JsonValueKind.String:
                return v.GetValue<string>();
            case JsonObject o:
                foreach (var key in new[] { "message", "error_description", "detail", "title" })
                {
                    if (o.TryGetPropertyValue(key, out var field) && field is JsonValue f && f.GetValueKind() == JsonValueKind.String)
                    {
                        return f.GetValue<string>();
                    }
                }
                return depth == 0 && o.TryGetPropertyValue("error", out var error) ? Message(error, 1) : null;
            default:
                return null;
        }
    }

    private static string Size(long bytes) => bytes >= 1024 * 1024 ? $"{bytes / (1024 * 1024)} MiB" : $"{bytes / 1024} KiB";
}

/// <summary>Streams an <see cref="Capabilities.OutboundFile"/> as it's sent. Made with <see cref="Outbound.FileContent"/>.</summary>
public sealed class OutboundFileContent : HttpContent
{
    public OutboundFileContent(Capabilities.OutboundFile file)
    {
        File = file;
        Headers.ContentType = MediaTypeHeaderValue.TryParse(file.MediaType, out var type) ? type : new MediaTypeHeaderValue("application/octet-stream");
    }

    public Capabilities.OutboundFile File { get; }

    protected override Task SerializeToStreamAsync(Stream stream, TransportContext? context) => SerializeToStreamAsync(stream, context, CancellationToken.None);

    protected override async Task SerializeToStreamAsync(Stream stream, TransportContext? context, CancellationToken cancellationToken)
    {
        await using var source = await File.OpenAsync(cancellationToken);
        var buffer = new byte[81920];
        long total = 0;
        int read;
        while ((read = await source.ReadAsync(buffer, cancellationToken)) > 0)
        {
            total += read;
            if (total > File.Length)
            {
                throw new IOException($"“{File.Name}” is larger than its stated size.");
            }
            await stream.WriteAsync(buffer.AsMemory(0, read), cancellationToken);
        }
        if (total != File.Length)
        {
            throw new IOException($"“{File.Name}” is smaller than its stated size.");
        }
    }

    protected override bool TryComputeLength(out long length)
    {
        length = File.Length;
        return true;
    }
}

/// <summary>The outbound rules refused the address, such as a private network address or one outside the connection's origins.</summary>
public sealed class OutboundBlockedException(string message) : Exception(message);

/// <summary>A request or response was larger than the outbound limits allow.</summary>
/// <param name="request">The request was too large, so nothing was sent.</param>
public sealed class OutboundLimitException(string message, bool request = false) : Exception(message)
{
    public bool Request { get; } = request;
}

/// <summary>A request through a connection failed. Avenvail wraps every transport failure in one, to say whether any of it was written.</summary>
/// <param name="sent">Some of the request may have reached the service. False only when none of it was written.</param>
public sealed class OutboundSendException(bool sent, Exception inner)
    : HttpRequestException((inner as HttpRequestException)?.HttpRequestError ?? HttpRequestError.Unknown, inner.Message, inner)
{
    public bool Sent { get; } = sent;
}
