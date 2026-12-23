using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Avenvail.Api.Data;
using Avenvail.Api.Workflows;
using Avenvail.Plugins.Connections;
using Avenvail.Plugins.Workflows;

namespace Avenvail.Api.Connections;

/// <summary>A connection with its settings decrypted and bound, ready to make clients.</summary>
public sealed record ResolvedConnection(
    Connection Entity,
    ConnectionTypeRegistration Type,
    object Settings,
    IReadOnlyDictionary<string, IReadOnlyList<string>> Features,
    IReadOnlyList<string> Secrets,
    Uri? Endpoint,
    OutboundOrigins Origins,
    bool OwnerIsAdmin,
    string ServerMark,
    bool Metered = true);

/// <summary>The random text this server's emails carry, made the first time it's needed.</summary>
public static class ServerMark
{
    public const string SettingKey = "email.server-mark";

    public static async Task<string> GetAsync(AvenvailDbContext db, CancellationToken ct)
    {
        if (await StoredAsync(db, ct) is { Length: > 0 } stored)
        {
            return stored;
        }
        var made = Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(16));
        var now = DateTime.UtcNow;
        await db.Database.ExecuteSqlAsync($"""
            INSERT INTO "InstanceSettings" ("Key", "Value", "UpdatedAt") VALUES ({SettingKey}, {made}, {now}) ON CONFLICT ("Key") DO UPDATE SET "Value" = excluded."Value" WHERE "Value" = ''
            """, ct);
        return (await StoredAsync(db, ct))!;
    }

    private static Task<string?> StoredAsync(AvenvailDbContext db, CancellationToken ct) =>
        db.InstanceSettings.Where(s => s.Key == SettingKey).Select(s => s.Value).SingleOrDefaultAsync(ct);
}

/// <summary>Stores connections with their secrets encrypted, and creates their clients and tests.</summary>
public sealed class ConnectionService(
    AvenvailDbContext db,
    ConnectionRegistry registry,
    OutboundHttp outbound,
    ConnectionLimiter limiter,
    IDataProtectionProvider protection,
    IServiceProvider services)
{
    public const string ProtectorPurpose = "Avenvail.Connections.v1";
    public static readonly TimeSpan MaxTestDuration = TimeSpan.FromMinutes(2);

    private IDataProtector Protector => protection.CreateProtector(ProtectorPurpose);

    public ConnectionRegistry Registry => registry;

    /// <summary>Every setting with secrets in plain text. Never send the result to the browser.</summary>
    public JsonObject Values(Connection connection)
    {
        var values = JsonNode.Parse(connection.Settings) as JsonObject ?? [];
        if (connection.Secrets is { } protectedSecrets && JsonNode.Parse(Protector.Unprotect(protectedSecrets)) is JsonObject secrets)
        {
            foreach (var (key, value) in secrets)
            {
                values[key] = value?.DeepClone();
            }
        }
        return values;
    }

    /// <summary>The settings as the browser sees them: each secret is <c>{"set": true}</c> or <c>{"set": false}</c>.</summary>
    public JsonObject PublicSettings(Connection connection, ConnectionTypeRegistration? type)
    {
        var values = JsonNode.Parse(connection.Settings) as JsonObject ?? [];
        var secrets = connection.Secrets is null ? [] : JsonNode.Parse(Protector.Unprotect(connection.Secrets)) as JsonObject ?? [];
        foreach (var spec in type is null ? [] : registry.Settings(type).Where(s => s.Secret))
        {
            values[spec.Name] = new JsonObject { ["set"] = secrets.ContainsKey(spec.Name) };
        }
        return values;
    }

    /// <summary>
    /// Applies settings from the browser. A secret left out or sent as an empty string keeps the stored one, and a
    /// secret sent as null clears it. When the address changes, a type with
    /// <see cref="ConnectionTypeDescriptor.SecretsBoundToEndpoint"/> needs its secrets again. Returns the problems, or none once the settings are stored.
    /// </summary>
    public List<ValidationIssue> Apply(Connection connection, ConnectionTypeRegistration type, JsonObject? input)
    {
        var specs = registry.Settings(type);
        var merged = Values(connection);
        var kept = type.Descriptor.SecretsBoundToEndpoint ? specs.Where(s => s.Secret && merged[s.Name] is not null).Select(s => s.Name).ToHashSet() : [];
        var issues = new List<ValidationIssue>();
        foreach (var (key, value) in input ?? [])
        {
            if (specs.FirstOrDefault(s => s.Name == key) is not { } spec)
            {
                issues.Add(ValidationIssue.Error("unknown_setting", $"Unknown setting '{key}'.", null, $"/{key}"));
                continue;
            }
            if (spec.Secret && value is JsonValue v && v.TryGetValue<string>(out var text) && text.Length == 0)
            {
                continue;
            }
            if (spec.Secret && value is JsonObject)
            {
                continue;
            }
            kept.Remove(key);
            if (value is null)
            {
                merged.Remove(key);
            }
            else
            {
                merged[key] = value.DeepClone();
            }
        }
        if (issues.Count > 0)
        {
            return issues;
        }
        SettingsCheck.Object(specs, merged, "", null, issues, null);
        if (issues.Count > 0)
        {
            return issues;
        }
        object settings;
        Uri? endpoint;
        string? problem;
        try
        {
            settings = SettingsBinder.Bind(type.Descriptor.SettingsType, specs, merged);
            endpoint = type.Descriptor.Endpoint(settings);
            problem = type.Descriptor.Problem(settings);
        }
        catch (Exception e) when (e is NodeException or ArgumentException or FormatException or UriFormatException)
        {
            return [ValidationIssue.Error("connection_settings_invalid", "The settings don't fit this kind of connection.")];
        }
        if (problem is not null)
        {
            return [ValidationIssue.Error("connection_settings_invalid", problem)];
        }
        if (endpoint is not null && (!endpoint.IsAbsoluteUri || !type.Descriptor.EndpointSchemes.Contains(endpoint.Scheme)))
        {
            return [ValidationIssue.Error("connection_settings_invalid", $"The connection's address must start with {string.Join(" or ", type.Descriptor.EndpointSchemes.Select(s => s + "://"))}.")];
        }
        if (kept.Count > 0 && endpoint != EndpointOf(connection, type))
        {
            return [.. specs.Where(s => kept.Contains(s.Name)).Select(s => ValidationIssue.Error(
                "secret_required_again", "Enter this again. The saved one is only sent to the server it was saved for.", null, $"/{s.Name}"))];
        }
        Store(connection, specs, merged);
        connection.Features = JsonSerializer.Serialize(Declared(type, type.Descriptor.Features(settings)));
        connection.SettingsVersion = type.Descriptor.SettingsVersion;
        return [];
    }

    public Task<Connection?> EntityAsync(Guid ownerId, Guid id, CancellationToken ct) =>
        db.Set<Connection>().AsNoTracking().SingleOrDefaultAsync(c => c.Id == id && c.OwnerId == ownerId, ct);

    public async Task<ResolvedConnection?> FindAsync(Guid ownerId, Guid id, CancellationToken ct)
    {
        var connection = await db.Set<Connection>().AsNoTracking().SingleOrDefaultAsync(c => c.Id == id && c.OwnerId == ownerId, ct);
        return connection is null ? null : await ResolveAsync(connection, ct);
    }

    /// <summary>
    /// The connection ready to use, or null when its type isn't installed or its settings can't be used: stored by a
    /// newer version of the type, or older ones the type can't migrate. Migrated settings are stored.
    /// </summary>
    /// <param name="metered">False for a connection that isn't stored, whose requests can't be counted.</param>
    public async Task<ResolvedConnection?> ResolveAsync(Connection connection, CancellationToken ct, bool metered = true)
    {
        if (registry.Type(connection.TypeId) is not { } type || connection.SettingsVersion > type.Descriptor.SettingsVersion)
        {
            return null;
        }
        var values = Values(connection);
        if (connection.SettingsVersion < type.Descriptor.SettingsVersion)
        {
            if (await MigrateAsync(connection, type, values, ct) is not { } migrated)
            {
                return null;
            }
            values = migrated;
        }
        object settings;
        try
        {
            settings = SettingsBinder.Bind(type.Descriptor.SettingsType, registry.Settings(type), values);
        }
        catch (Exception e) when (e is NodeException or ArgumentException or FormatException)
        {
            return null;
        }
        var admin = await db.Users.AnyAsync(u => u.Id == connection.OwnerId && u.Role == UserRole.Admin, ct);
        return new ResolvedConnection(connection, type, settings, FeaturesOf(connection), SecretsOf(type, values), Endpoint(type, settings), Origins(type, settings), admin, await ServerMark.GetAsync(db, ct), metered);
    }

    private async Task<JsonObject?> MigrateAsync(Connection connection, ConnectionTypeRegistration type, JsonObject values, CancellationToken ct)
    {
        JsonObject? migrated;
        try
        {
            migrated = type.Descriptor.MigrateSettings(connection.SettingsVersion, (JsonObject)values.DeepClone());
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            migrated = null;
        }
        if (migrated is null)
        {
            return null;
        }
        var stored = await db.Set<Connection>().SingleOrDefaultAsync(c => c.Id == connection.Id && c.Revision == connection.Revision, ct);
        if (stored is null)
        {
            return null;
        }
        var specs = registry.Settings(type);
        var issues = new List<ValidationIssue>();
        SettingsCheck.Object(specs, migrated, "", null, issues, null);
        if (issues.Count > 0)
        {
            return null;
        }
        Store(stored, specs, migrated);
        stored.Features = JsonSerializer.Serialize(Declared(type, type.Descriptor.Features(SettingsBinder.Bind(type.Descriptor.SettingsType, specs, migrated))));
        stored.SettingsVersion = type.Descriptor.SettingsVersion;
        stored.Revision++;
        stored.UpdatedAt = DateTime.UtcNow;
        await db.SaveChangesAsync(ct);
        connection.Settings = stored.Settings;
        connection.Secrets = stored.Secrets;
        connection.SettingsVersion = stored.SettingsVersion;
        connection.Features = stored.Features;
        connection.Revision = stored.Revision;
        return migrated;
    }

    private void Store(Connection connection, IReadOnlyList<SettingSpec> specs, JsonObject values)
    {
        var plain = new JsonObject();
        var secret = new JsonObject();
        foreach (var spec in specs)
        {
            if (values.TryGetPropertyValue(spec.Name, out var value))
            {
                (spec.Secret ? secret : plain)[spec.Name] = value?.DeepClone();
            }
        }
        connection.Settings = plain.ToJsonString();
        connection.Secrets = secret.Count == 0 ? null : Protector.Protect(secret.ToJsonString());
    }

    /// <summary>
    /// Whether the connection offers the capability: its type provides it, and its settings didn't leave it out of
    /// <see cref="ConnectionTypeDescriptor.Features"/>.
    /// </summary>
    public static bool Offers(ConnectionTypeRegistration type, Connection connection, string capabilityKey) =>
        ConnectionRegistry.Provides(type.Descriptor, capabilityKey) && FeaturesOf(connection).ContainsKey(capabilityKey);

    public static IReadOnlyDictionary<string, IReadOnlyList<string>> FeaturesOf(Connection connection) =>
        JsonSerializer.Deserialize<Dictionary<string, List<string>>>(connection.Features)?.ToDictionary(p => p.Key, p => (IReadOnlyList<string>)p.Value) ?? [];

    public OutboundPolicy Policy(ResolvedConnection connection, Func<CancellationToken, Task>? beforeSend = null)
    {
        var c = connection.Entity;
        var d = connection.Type.Descriptor;
        return new OutboundPolicy(
            c.AllowPrivateNetwork && connection.OwnerIsAdmin,
            Timeout(c, d),
            connection.Origins,
            d.MaxRequestBytes,
            new UsageHandler(limiter, Limits(connection)),
            beforeSend,
            d.MaxResponseBytes,
            d.MaxUploadBytes,
            MaxDownloadBytes: d.MaxDownloadBytes);
    }

    private static ConnectionLimits Limits(ResolvedConnection connection)
    {
        var c = connection.Entity;
        return new ConnectionLimits(c.Id, c.Revision, c.MaxRequestsPerMinute, c.MaxRequestsPerDay, c.MaxConcurrent, c.MaxTokensPerDay, connection.Metered);
    }

    /// <summary>A guarded TCP connection for <see cref="ConnectionContext{TSettings}.Connect"/>, holding a usage slot until it's disposed.</summary>
    private async Task<Stream> ConnectAsync(ResolvedConnection connection, Func<CancellationToken, Task>? beforeSend, string host, int port, CancellationToken ct)
    {
        var slot = await limiter.EnterAsync(Limits(connection), ct);
        try
        {
            if (beforeSend is not null)
            {
                await beforeSend(ct);
            }
            return new HoldingStream(await outbound.OpenAsync(Policy(connection), host, port, ct), slot);
        }
        catch
        {
            slot.Dispose();
            throw;
        }
    }

    /// <summary>The connection's own timeout when it's shorter than the type's.</summary>
    public static TimeSpan Timeout(Connection connection, ConnectionTypeDescriptor type) =>
        connection.TimeoutSeconds is { } seconds && TimeSpan.FromSeconds(seconds) < type.Timeout ? TimeSpan.FromSeconds(seconds) : type.Timeout;

    /// <summary>The connection's guarded client. <paramref name="beforeSend"/> runs before each request goes out.</summary>
    public HttpClient Http(ResolvedConnection connection, Func<CancellationToken, Task>? beforeSend = null) => outbound.Create(Policy(connection, beforeSend));

    public object CreateClient(ResolvedConnection connection, Capability capability, HttpClient http, Func<CancellationToken, Task>? beforeSend = null)
    {
        if (!ConnectionRegistry.Provides(connection.Type.Descriptor, capability.Key))
        {
            throw new InvalidOperationException($"Connection type '{connection.Type.Descriptor.Id}' doesn't provide '{capability.Key}'.");
        }
        var client = TypedOf(connection).Create(services.GetRequiredService(connection.Type.ImplementationType), Context(connection, http, beforeSend), capability);
        if (client is null || !capability.ClientType.IsInstanceOfType(client))
        {
            (client as IDisposable)?.Dispose();
            throw new InvalidOperationException($"Connection type '{connection.Type.Descriptor.Id}' returned {client?.GetType().Name ?? "nothing"} for '{capability.Key}', which needs {capability.ClientType.Name}.");
        }
        return client;
    }

    /// <summary>Tests the connection without changing anything outside, and stores the result. Messages have the connection's secrets removed.</summary>
    public async Task<ConnectionTestResult> TestAsync(Connection entity, ResolvedConnection connection, CancellationToken ct)
    {
        ConnectionTestResult result;
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
        limit.CancelAfter(MaxTestDuration);
        using (var http = Http(connection))
        {
            try
            {
                result = await TypedOf(connection).Test(services.GetRequiredService(connection.Type.ImplementationType), Context(connection, http), limit.Token);
            }
            catch (RetryLaterException e)
            {
                result = new ConnectionTestResult([new ConnectionCheck("limit", "Usage limits", CheckStatus.Failed, e.Message)]);
            }
            catch (Exception e) when (Outbound.Failure(e, limit.Token) is { } failure)
            {
                result = Failed(Redactor.Describe(failure, connection.Secrets));
            }
            catch (NodeException e)
            {
                result = Failed(Redactor.Describe(e, connection.Secrets));
            }
        }
        var detected = result.DetectedFeatures is { } found ? Declared(connection.Type, found) : null;
        result = new ConnectionTestResult(
            [.. result.Checks.Select(c => c with { Message = c.Message is null ? null : Redactor.Redact(c.Message, connection.Secrets) })],
            detected);
        entity.LastTestedAt = DateTime.UtcNow;
        entity.LastTestStatus = result.Status.ToString().ToLowerInvariant();
        entity.LastTest = JsonSerializer.Serialize(result.Checks, WorkflowJson.Options);
        if (detected is not null)
        {
            var features = FeaturesOf(entity).ToDictionary(p => p.Key, p => p.Value);
            foreach (var (capability, offered) in detected)
            {
                features[capability] = offered;
            }
            entity.Features = JsonSerializer.Serialize(features);
        }
        return result;
    }

    /// <summary>
    /// Sends one test message through the first capability that can, only because the user asked. Returns what
    /// happened, with secrets removed. Counts against usage like any request.
    /// </summary>
    public async Task<string> SendTestAsync(ResolvedConnection connection, CancellationToken ct)
    {
        var capability = connection.Type.Descriptor.Provides.Select(p => registry.Capability(p.Key)).FirstOrDefault(c => c?.CanSendTest == true)
            ?? throw new NodeException("connection_test_message_unsupported", "This kind of connection can't send a test message.");
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
        limit.CancelAfter(MaxTestDuration);
        using var http = Http(connection);
        var client = CreateClient(connection, capability, http);
        try
        {
            return Redactor.Redact(await capability.SendTestAsync(client, limit.Token), connection.Secrets);
        }
        catch (Exception e) when (e is not NodeException && Outbound.Failure(e, limit.Token) is { } failure)
        {
            throw Redactor.Describe(failure, connection.Secrets);
        }
        catch (NodeException e)
        {
            throw Redactor.Describe(e, connection.Secrets);
        }
        catch (RetryLaterException e)
        {
            throw new NodeException(e.Code, e.Message);
        }
        finally
        {
            await StepConnections.DisposeClientAsync(client);
        }
    }

    private static ConnectionTestResult Failed(NodeException e) => new([
        e.Code == "connection_auth_failed"
            ? new ConnectionCheck(ConnectionChecks.Auth, "Credentials", CheckStatus.Failed, e.Message)
            : new ConnectionCheck(ConnectionChecks.Reachable, "Reachable", CheckStatus.Failed, e.Message),
    ]);

    /// <summary>Only the capabilities and features the type declares.</summary>
    private static Dictionary<string, IReadOnlyList<string>> Declared(ConnectionTypeRegistration type, IReadOnlyDictionary<string, IReadOnlyList<string>> features) =>
        type.Descriptor.Provides
            .Where(p => features.ContainsKey(p.Key))
            .ToDictionary(p => p.Key, p => (IReadOnlyList<string>)[.. features[p.Key].Where(f => p.Features?.Contains(f) == true).Distinct()]);

    private static OutboundOrigins Origins(ConnectionTypeRegistration type, object settings)
    {
        if (type.Descriptor.AnyOrigin)
        {
            return OutboundOrigins.Any;
        }
        try
        {
            return OutboundOrigins.Of(type.Descriptor.Origins(settings));
        }
        catch (Exception e) when (e is ArgumentException or FormatException or UriFormatException)
        {
            return OutboundOrigins.Of([]);
        }
    }

    /// <summary>The address the connection's stored settings point at, or null when they have none or don't bind.</summary>
    public Uri? EndpointOf(Connection connection, ConnectionTypeRegistration type)
    {
        try
        {
            return type.Descriptor.Endpoint(SettingsBinder.Bind(type.Descriptor.SettingsType, registry.Settings(type), Values(connection)));
        }
        catch (Exception e) when (e is ArgumentException or FormatException or UriFormatException or NodeException)
        {
            return null;
        }
    }

    private static Uri? Endpoint(ConnectionTypeRegistration type, object settings)
    {
        try
        {
            return type.Descriptor.Endpoint(settings);
        }
        catch (Exception e) when (e is ArgumentException or FormatException or UriFormatException)
        {
            return null;
        }
    }

    private List<string> SecretsOf(ConnectionTypeRegistration type, JsonObject values)
    {
        var secrets = new List<string>();
        foreach (var spec in registry.Settings(type).Where(s => s.Secret))
        {
            if (values[spec.Name] is JsonValue v && v.TryGetValue<string>(out var text))
            {
                secrets.AddRange(Redactor.Parts(text));
            }
        }
        return secrets;
    }

    private object Context(ResolvedConnection c, HttpClient http, Func<CancellationToken, Task>? beforeSend = null) => TypedOf(c).Context(
        c, http, c.Metered ? new ConnectionUsageReporter(limiter, c.Entity.Id, c.Entity.MaxTokensPerDay) : UnmeteredUsage.Instance, (address, ct) => outbound.ReachAsync(Policy(c), address, ct),
        (host, port, ct) => ConnectAsync(c, beforeSend, host, port, ct), Timeout(c.Entity, c.Type.Descriptor));

    private static ITyped TypedOf(ResolvedConnection c) => (ITyped)Activator.CreateInstance(typeof(Typed<>).MakeGenericType(c.Type.Descriptor.SettingsType))!;

    private interface ITyped
    {
        object Context(ResolvedConnection connection, HttpClient http, IConnectionUsage usage, Func<Uri, CancellationToken, Task> reach, Func<string, int, CancellationToken, Task<Stream>> connect, TimeSpan timeout);

        object Create(object implementation, object context, Capability capability);

        Task<ConnectionTestResult> Test(object implementation, object context, CancellationToken ct);
    }

    private sealed class Typed<TSettings> : ITyped
        where TSettings : class
    {
        public object Context(ResolvedConnection connection, HttpClient http, IConnectionUsage usage, Func<Uri, CancellationToken, Task> reach, Func<string, int, CancellationToken, Task<Stream>> connect, TimeSpan timeout) => new ConnectionContext<TSettings>
        {
            Id = connection.Entity.Id,
            Revision = connection.Entity.Revision,
            Name = connection.Entity.Name,
            Settings = (TSettings)connection.Settings,
            Features = connection.Features,
            Http = http,
            Usage = usage,
            Reach = reach,
            Connect = connect,
            Timeout = timeout,
            ServerMark = connection.ServerMark,
        };

        public object Create(object implementation, object context, Capability capability) =>
            ((IConnectionType<TSettings>)implementation).CreateClient((ConnectionContext<TSettings>)context, capability);

        public Task<ConnectionTestResult> Test(object implementation, object context, CancellationToken ct) =>
            ((IConnectionType<TSettings>)implementation).TestAsync((ConnectionContext<TSettings>)context, ct);
    }
}

/// <summary>Removes secret values from text that may reach a log, an error message or an output.</summary>
public static class Redactor
{
    public const string Mask = "[redacted]";
    private const int MinLength = 6;
    private const int TokenLength = 12;
    private const int Window = 8;

    public static string Redact(string text, IReadOnlyCollection<string> secrets)
    {
        foreach (var secret in secrets.OrderByDescending(s => s.Length))
        {
            text = text.Replace(secret, Mask, StringComparison.OrdinalIgnoreCase);
        }
        return text;
    }

    /// <summary>
    /// The error with secrets removed from its message, followed by the provider's <see cref="NodeException.Detail"/>
    /// only when no part of a secret is left in it.
    /// </summary>
    public static NodeException Describe(NodeException e, IReadOnlyCollection<string> secrets)
    {
        var message = Redact(e.Message, secrets);
        if (e.Detail is { } detail && Redact(detail, secrets) is var safe && !Overlaps(safe, secrets))
        {
            message = $"{message} {safe}";
        }
        return new NodeException(e.Code, message, e.Retryable, e.InnerException)
        {
            Outcome = e.Outcome,
            RetryAfter = e.RetryAfter,
            RetryAt = e.RetryAt,
        };
    }

    /// <summary>Whether the text holds a stretch of a key-like piece of a secret, as a provider might echo part of one.</summary>
    private static bool Overlaps(string text, IReadOnlyCollection<string> secrets) =>
        secrets
            .SelectMany(s => System.Text.RegularExpressions.Regex.Split(s, "[^A-Za-z0-9_-]+"))
            .Where(t => t.Length >= TokenLength && t.Any(char.IsDigit))
            .Any(t => Enumerable.Range(0, t.Length - Window + 1).Any(i => text.Contains(t.AsSpan(i, Window), StringComparison.OrdinalIgnoreCase)));

    /// <summary>
    /// The secret, each of its lines, each header value in it, its URL's path and query, and their URL- and
    /// JSON-escaped forms, so partial and encoded echoes are caught too.
    /// </summary>
    public static IEnumerable<string> Parts(string secret)
    {
        var parts = new HashSet<string> { secret };
        foreach (var line in secret.Split('\n', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries))
        {
            parts.Add(line);
            if (line.IndexOf(':') is var colon and > 0 && !line.Contains("://"))
            {
                parts.Add(line[(colon + 1)..].Trim());
            }
        }
        if (Uri.TryCreate(secret.Trim(), UriKind.Absolute, out var uri))
        {
            parts.Add(uri.PathAndQuery);
            parts.Add(Uri.UnescapeDataString(uri.PathAndQuery));
        }
        foreach (var part in parts.ToList())
        {
            parts.Add(Uri.EscapeDataString(part));
            parts.Add(System.Text.Json.JsonEncodedText.Encode(part).ToString());
        }
        return parts.Where(p => p.Length >= MinLength && p != "/");
    }
}

/// <summary>What a step's connection setting asks for: one capability, and the features its settings need.</summary>
public sealed record ConnectionRequirement(string CapabilityKey, IReadOnlyList<string> Features);

/// <summary>
/// The connections one step may use: the owner's, checked for the capability its setting declares and the features
/// its settings ask for. Clients belong to the step and are disposed with it.
/// </summary>
public sealed class StepConnections(
    ConnectionService service,
    ConnectionRegistry registry,
    Guid ownerId,
    IReadOnlyDictionary<Guid, IReadOnlyList<ConnectionRequirement>> required,
    Action<string> log,
    Func<CancellationToken, Task>? beforeSend) : IWorkflowConnections, IAsyncDisposable
{
    private readonly List<object> _owned = [];

    public HashSet<string> Secrets { get; } = [];

    public async Task<TClient> GetAsync<TClient>(ConnectionRef connection, CancellationToken ct)
        where TClient : class
    {
        var capability = Capability<TClient>(connection);
        var resolved = await ResolveAsync(connection, ct);
        var name = resolved.Entity.Name;
        if (!resolved.Features.ContainsKey(capability.Key) || !ConnectionRegistry.Provides(resolved.Type.Descriptor, capability.Key))
        {
            throw new NodeException("connection_unavailable", $"The connection “{name}” doesn't provide {capability.Name}.");
        }
        var offered = resolved.Features.GetValueOrDefault(capability.Key) ?? [];
        var needed = required.GetValueOrDefault(connection.Id)?.Where(r => r.CapabilityKey == capability.Key).SelectMany(r => r.Features) ?? [];
        if (needed.FirstOrDefault(f => !offered.Contains(f)) is { } missing)
        {
            var feature = capability.Features.FirstOrDefault(f => f.Id == missing)?.Name ?? missing;
            throw new NodeException("connection_missing_feature", $"The connection “{name}” doesn't offer “{feature}”, which this step needs.");
        }
        Secrets.UnionWith(resolved.Secrets);
        log(resolved.Endpoint is { } endpoint ? $"Using the connection “{name}” ({endpoint.Host})." : $"Using the connection “{name}”.");
        var http = service.Http(resolved, beforeSend);
        _owned.Add(http);
        var client = service.CreateClient(resolved, capability, http, beforeSend);
        _owned.Add(client);
        return (TClient)client;
    }

    public async Task<IReadOnlyList<string>> FeaturesAsync<TClient>(ConnectionRef connection, CancellationToken ct)
        where TClient : class =>
        (await ResolveAsync(connection, ct)).Features.GetValueOrDefault(Capability<TClient>(connection).Key) ?? [];

    /// <summary>The capability for <typeparamref name="TClient"/>, which must be the one the step's setting declares for this connection.</summary>
    private Capability Capability<TClient>(ConnectionRef connection)
    {
        var capability = registry.CapabilityFor(typeof(TClient))
            ?? throw new InvalidOperationException($"No capability uses the client interface {typeof(TClient).Name}.");
        if (required.GetValueOrDefault(connection.Id) is not { } declared || declared.All(r => r.CapabilityKey != capability.Key))
        {
            throw new InvalidOperationException($"The step asked for {capability.Key} from a connection that no setting declares for it.");
        }
        return capability;
    }

    private async Task<ResolvedConnection> ResolveAsync(ConnectionRef connection, CancellationToken ct) =>
        await service.FindAsync(ownerId, connection.Id, ct)
            ?? throw new NodeException("connection_unavailable", "The step's connection was deleted, its kind of connection isn't installed, or it needs setting up again.");

    public async ValueTask DisposeAsync()
    {
        foreach (var owned in Enumerable.Reverse(_owned))
        {
            await DisposeClientAsync(owned);
        }
        _owned.Clear();
    }

    public static async ValueTask DisposeClientAsync(object client)
    {
        switch (client)
        {
            case IAsyncDisposable a:
                await a.DisposeAsync();
                break;
            case IDisposable d:
                d.Dispose();
                break;
        }
    }
}
