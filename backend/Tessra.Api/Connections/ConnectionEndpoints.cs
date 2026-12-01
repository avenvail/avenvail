using System.Security.Claims;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.EntityFrameworkCore;
using Tessra.Api.Common;
using Tessra.Api.Data;
using Tessra.Api.Files;
using Tessra.Api.Security;
using Tessra.Api.Workflows;
using Tessra.Plugins.Connections;
using Tessra.Plugins.Workflows;

namespace Tessra.Api.Connections;

public static class ConnectionEndpoints
{
    public const int MaxConnectionsPerUser = 50;
    public const int MaxNameLength = 100;

    public sealed record CapabilityItem(string Key, string Id, int Version, string Name, IReadOnlyList<CapabilityFeature> Features, bool CanSendTest);

    public sealed record ProvidedItem(string Key, string Id, int Version, string Name, IReadOnlyList<string> Features);

    public sealed record TypeItem(
        string Id, string Name, string Description, string Icon, string PluginId, string PluginRelease, int TimeoutSeconds, int SettingsVersion,
        bool CanSendTest, IReadOnlyList<ProvidedItem> Provides, JsonObject Settings, IReadOnlyList<PresetItem> Presets);

    /// <param name="Hosting">Informational only: the connection's address decides where data goes.</param>
    public sealed record PresetItem(string Id, string Name, string Description, string Icon, JsonObject Settings, ConnectionHosting Hosting, string? DocsPath);

    public sealed record LimitsItem(int? PerMinute, int? PerDay, int? Concurrent, long? TokensPerDay = null);

    /// <param name="Status"><c>passed</c>, <c>warning</c>, <c>failed</c> or <c>unverified</c>.</param>
    public sealed record TestItem(DateTime At, string Status, bool Passed, JsonNode? Checks);

    public sealed record UsageItem(string Day, int Requests, long InputTokens, long OutputTokens, long ChargedTokens, int UnknownTokenRequests);

    public sealed record UsedByItem(Guid WorkflowId, string Name);

    public sealed record ConnectionItem(
        Guid Id, string TypeId, string? PresetId, ConnectionHosting? Hosting, bool Installed, string Name, JsonObject Settings, IReadOnlyDictionary<string, IReadOnlyList<string>> Features,
        IReadOnlyList<ProvidedItem> Provides, string? Endpoint, bool AllowPrivateNetwork, LimitsItem Limits, TestItem? LastTest,
        UsageItem? Today, IReadOnlyList<UsedByItem> UsedBy, int Revision, DateTime CreatedAt, DateTime UpdatedAt);

    public sealed record CreateRequest(string? TypeId, string? Name, JsonObject? Settings, LimitsItem? Limits, bool? AllowPrivateNetwork, string? PresetId = null);

    public sealed record UpdateRequest(string? Name, JsonObject? Settings, LimitsItem? Limits, bool? AllowPrivateNetwork);

    public static void MapConnectionEndpoints(this IEndpointRouteBuilder app)
    {
        app.MapGet("/api/v1/connection-types", Types).RequireAuthorization(AuthPolicies.Session);
        var connections = app.MapGroup("/api/v1/connections").RequireAuthorization(AuthPolicies.Session);
        connections.MapGet("/", ListAsync);
        connections.MapPost("/", CreateAsync).DisableAntiforgery();
        connections.MapGet("/{id:guid}", GetAsync);
        connections.MapPatch("/{id:guid}", UpdateAsync).DisableAntiforgery();
        connections.MapDelete("/{id:guid}", DeleteAsync).DisableAntiforgery();
        connections.MapPost("/{id:guid}/test", TestAsync).DisableAntiforgery();
        connections.MapPost("/{id:guid}/send-test", SendTestAsync).DisableAntiforgery();
        connections.MapGet("/{id:guid}/usage", UsageAsync);
    }

    private static IResult Types(ConnectionRegistry registry) => Results.Json(new
    {
        items = registry.Types.Select(t => new TypeItem(
            t.Descriptor.Id, t.Descriptor.Name, t.Descriptor.Description, t.Descriptor.Icon, t.PluginId, t.PluginRelease,
            (int)t.Descriptor.Timeout.TotalSeconds, t.Descriptor.SettingsVersion, CanSendTest(registry, t.Descriptor),
            Provided(registry, t.Descriptor, t.Descriptor.Provides.ToDictionary(p => p.Key, p => p.Features ?? [])),
            SettingsSchema.ToJsonSchema(registry.Settings(t)),
            [.. t.Descriptor.Presets.Select(p => new PresetItem(p.Id, p.Name, p.Description, p.Icon, (JsonObject)p.Settings.DeepClone(), p.Hosting, p.DocsPath))])).ToList(),
        capabilities = registry.Capabilities.Select(c => new CapabilityItem(c.Capability.Key, c.Capability.Id, c.Capability.Version, c.Capability.Name, c.Capability.Features, c.Capability.CanSendTest)).ToList(),
    }, WorkflowJson.Options);

    private static async Task<IResult> ListAsync(ClaimsPrincipal user, TessraDbContext db, ConnectionService service, ConnectionRegistry registry, CancellationToken ct)
    {
        var ownerId = FileEndpoints.OwnerId(user);
        var connections = await db.Set<Connection>().AsNoTracking().Where(c => c.OwnerId == ownerId).OrderBy(c => c.Name).ToListAsync(ct);
        var items = new List<ConnectionItem>();
        foreach (var c in connections)
        {
            items.Add(await ItemAsync(db, service, registry, c, ct));
        }
        return Results.Json(new { items }, WorkflowJson.Options);
    }

    private static async Task<IResult> GetAsync(Guid id, ClaimsPrincipal user, TessraDbContext db, ConnectionService service, ConnectionRegistry registry, CancellationToken ct) =>
        await FindAsync(db, id, user, ct) is { } c ? Results.Json(await ItemAsync(db, service, registry, c, ct), WorkflowJson.Options) : NotFound();

    private static async Task<IResult> CreateAsync(CreateRequest body, ClaimsPrincipal user, TessraDbContext db, ConnectionService service, ConnectionRegistry registry, CancellationToken ct)
    {
        var ownerId = FileEndpoints.OwnerId(user);
        if (body.TypeId is null || registry.Type(body.TypeId) is not { } type)
        {
            return ApiProblems.Result(StatusCodes.Status400BadRequest, "connection_type_unknown", "That kind of connection isn't installed.");
        }
        if (CheckName(body.Name) is { } nameProblem)
        {
            return nameProblem;
        }
        if (CheckLimits(body.Limits) is { } limitsProblem)
        {
            return limitsProblem;
        }
        if (body.AllowPrivateNetwork == true && !AuthPolicies.IsAdmin(user))
        {
            return PrivateNetworkAdminOnly();
        }
        if (await db.Set<Connection>().CountAsync(c => c.OwnerId == ownerId, ct) >= MaxConnectionsPerUser)
        {
            return ApiProblems.Result(StatusCodes.Status409Conflict, "connection_limit", $"You can have at most {MaxConnectionsPerUser} connections.", new { max = MaxConnectionsPerUser });
        }
        var settings = body.Settings;
        if (body.PresetId is { } presetId)
        {
            if (type.Descriptor.Presets.FirstOrDefault(p => p.Id == presetId) is not { } preset)
            {
                return ApiProblems.Result(StatusCodes.Status400BadRequest, "connection_preset_unknown", "That preset isn't available for this kind of connection.");
            }
            settings = (JsonObject)preset.Settings.DeepClone();
            foreach (var (key, value) in body.Settings ?? [])
            {
                settings[key] = value?.DeepClone();
            }
        }
        var connection = new Connection { OwnerId = ownerId, TypeId = type.Descriptor.Id, PresetId = body.PresetId, Name = body.Name!.Trim(), AllowPrivateNetwork = body.AllowPrivateNetwork ?? false };
        SetLimits(connection, body.Limits);
        if (service.Apply(connection, type, settings) is { Count: > 0 } issues)
        {
            return SettingsInvalid(issues);
        }
        db.Add(connection);
        await db.SaveChangesAsync(ct);
        return Results.Json(await ItemAsync(db, service, registry, connection, ct), WorkflowJson.Options, statusCode: StatusCodes.Status201Created);
    }

    private static async Task<IResult> UpdateAsync(Guid id, UpdateRequest body, ClaimsPrincipal user, TessraDbContext db, ConnectionService service, ConnectionRegistry registry, CancellationToken ct)
    {
        if (await FindAsync(db, id, user, ct) is not { } connection)
        {
            return NotFound();
        }
        if (registry.Type(connection.TypeId) is not { } type)
        {
            return TypeMissing();
        }
        if (body.Name is not null)
        {
            if (CheckName(body.Name) is { } nameProblem)
            {
                return nameProblem;
            }
            connection.Name = body.Name.Trim();
        }
        if (body.Limits is not null)
        {
            if (CheckLimits(body.Limits) is { } limitsProblem)
            {
                return limitsProblem;
            }
            SetLimits(connection, body.Limits);
        }
        if (body.AllowPrivateNetwork is { } allow)
        {
            if (allow && !AuthPolicies.IsAdmin(user))
            {
                return PrivateNetworkAdminOnly();
            }
            connection.AllowPrivateNetwork = allow;
        }
        if (body.Settings is not null)
        {
            if (service.Apply(connection, type, body.Settings) is { Count: > 0 } issues)
            {
                return SettingsInvalid(issues);
            }
            connection.LastTestedAt = null;
            connection.LastTestStatus = null;
            connection.LastTest = null;
        }
        connection.Revision++;
        connection.UpdatedAt = DateTime.UtcNow;
        try
        {
            await db.SaveChangesAsync(ct);
        }
        catch (DbUpdateConcurrencyException)
        {
            return ApiProblems.Result(StatusCodes.Status409Conflict, "connection_changed", "The connection changed in the meantime. Reload it and try again.");
        }
        return Results.Json(await ItemAsync(db, service, registry, connection, ct), WorkflowJson.Options);
    }

    /// <summary>Refused while a published workflow uses the connection. Drafts that use it fail to validate afterwards.</summary>
    private static async Task<IResult> DeleteAsync(Guid id, ClaimsPrincipal user, TessraDbContext db, CancellationToken ct)
    {
        if (await FindAsync(db, id, user, ct) is not { } connection)
        {
            return NotFound();
        }
        var users = await UsedByAsync(db, id, ct);
        if (users.Count > 0)
        {
            return ApiProblems.Result(StatusCodes.Status409Conflict, "connection_in_use",
                $"Published workflows use this connection: {string.Join(", ", users.Select(u => u.Name))}. Change them first.",
                new { workflows = string.Join(", ", users.Select(u => u.Name)), count = users.Count });
        }
        db.Remove(connection);
        await db.SaveChangesAsync(ct);
        return Results.NoContent();
    }

    private static async Task<IResult> TestAsync(Guid id, ClaimsPrincipal user, TessraDbContext db, ConnectionService service, ConnectionRegistry registry, CancellationToken ct)
    {
        if (await FindAsync(db, id, user, ct) is not { } connection)
        {
            return NotFound();
        }
        if (await service.ResolveAsync(connection, ct) is not { } resolved)
        {
            return Unusable(registry, connection);
        }
        await service.TestAsync(connection, resolved, ct);
        await db.SaveChangesAsync(ct);
        return Results.Json(await ItemAsync(db, service, registry, connection, ct), WorkflowJson.Options);
    }

    /// <summary>Sends one test message or delivery, because the user asked. Testing a connection never does this.</summary>
    private static async Task<IResult> SendTestAsync(Guid id, ClaimsPrincipal user, TessraDbContext db, ConnectionService service, ConnectionRegistry registry, CancellationToken ct)
    {
        if (await FindAsync(db, id, user, ct) is not { } connection)
        {
            return NotFound();
        }
        if (await service.ResolveAsync(connection, ct) is not { } resolved)
        {
            return Unusable(registry, connection);
        }
        try
        {
            return Results.Json(new { message = await service.SendTestAsync(resolved, ct) }, WorkflowJson.Options);
        }
        catch (NodeException e)
        {
            var status = e.Code == "connection_test_message_unsupported" ? StatusCodes.Status400BadRequest
                : e.Code == "connection_limit_reached" ? StatusCodes.Status429TooManyRequests
                : StatusCodes.Status502BadGateway;
            return ApiProblems.Result(status, e.Code, e.Message);
        }
    }

    private static bool CanSendTest(ConnectionRegistry registry, ConnectionTypeDescriptor type) =>
        type.Provides.Any(p => registry.Capability(p.Key)?.CanSendTest == true);

    private static IResult Unusable(ConnectionRegistry registry, Connection connection) =>
        registry.Type(connection.TypeId) is null
            ? TypeMissing()
            : ApiProblems.Result(StatusCodes.Status409Conflict, "connection_needs_setup", "This connection's settings can't be used any more. Enter them again.");

    private static async Task<IResult> UsageAsync(Guid id, int? days, ClaimsPrincipal user, TessraDbContext db, CancellationToken ct)
    {
        if (await FindAsync(db, id, user, ct) is null)
        {
            return NotFound();
        }
        var since = DateOnly.FromDateTime(DateTime.UtcNow).AddDays(-Math.Clamp(days ?? 30, 1, 90) + 1);
        var rows = await db.Set<ConnectionUsage>().AsNoTracking().Where(u => u.ConnectionId == id && u.Day >= since).OrderBy(u => u.Day).ToListAsync(ct);
        return Results.Json(new { items = rows.Select(Usage).ToList() }, WorkflowJson.Options);
    }

    public static async Task<List<UsedByItem>> UsedByAsync(TessraDbContext db, Guid connectionId, CancellationToken ct) =>
        await db.Set<WorkflowRevisionConnection>()
            .Where(r => r.ConnectionId == connectionId)
            .Join(db.Workflows, r => (Guid?)r.RevisionId, w => w.PublishedRevisionId, (r, w) => w)
            .Where(w => w.DeletedAt == null)
            .OrderBy(w => w.Name)
            .Select(w => new UsedByItem(w.Id, w.Name))
            .ToListAsync(ct);

    private static async Task<ConnectionItem> ItemAsync(TessraDbContext db, ConnectionService service, ConnectionRegistry registry, Connection c, CancellationToken ct)
    {
        var type = registry.Type(c.TypeId);
        var features = ConnectionService.FeaturesOf(c);
        var today = DateOnly.FromDateTime(DateTime.UtcNow);
        var usage = await db.Set<ConnectionUsage>().AsNoTracking().SingleOrDefaultAsync(u => u.ConnectionId == c.Id && u.Day == today, ct);
        string? endpoint = null;
        if (type is not null)
        {
            try
            {
                endpoint = type.Descriptor.Endpoint(SettingsBinder.Bind(type.Descriptor.SettingsType, registry.Settings(type), service.Values(c)))?.ToString();
            }
            catch (Exception e) when (e is ArgumentException or FormatException or Tessra.Plugins.Workflows.NodeException)
            {
                endpoint = null;
            }
        }
        var preset = type?.Descriptor.Presets.FirstOrDefault(p => p.Id == c.PresetId);
        return new ConnectionItem(
            c.Id, c.TypeId, preset?.Id, preset?.Hosting, type is not null, c.Name, service.PublicSettings(c, type), features,
            type is null ? [] : Provided(registry, type.Descriptor, features), endpoint, c.AllowPrivateNetwork,
            new LimitsItem(c.MaxRequestsPerMinute, c.MaxRequestsPerDay, c.MaxConcurrent, c.MaxTokensPerDay),
            c.LastTestedAt is { } at ? new TestItem(at, c.LastTestStatus ?? "unverified", c.LastTestStatus is "passed" or "warning", c.LastTest is null ? null : JsonNode.Parse(c.LastTest)) : null,
            usage is null ? null : Usage(usage), await UsedByAsync(db, c.Id, ct), c.Revision, c.CreatedAt, c.UpdatedAt);
    }

    private static List<ProvidedItem> Provided(ConnectionRegistry registry, ConnectionTypeDescriptor type, IReadOnlyDictionary<string, IReadOnlyList<string>> features) =>
        [.. type.Provides
            .Where(p => features.ContainsKey(p.Key))
            .Select(p => new ProvidedItem(p.Key, p.Id, p.Version, registry.Capability(p.Key)?.Name ?? p.Id, features[p.Key]))];

    private static UsageItem Usage(ConnectionUsage u) => new(u.Day.ToString("yyyy-MM-dd"), u.Requests, u.InputTokens, u.OutputTokens, u.ChargedTokens, u.UnknownTokenRequests);

    private static IResult? CheckName(string? name)
    {
        var trimmed = name?.Trim();
        return string.IsNullOrEmpty(trimmed) || trimmed.Length > MaxNameLength
            ? ApiProblems.Result(StatusCodes.Status400BadRequest, "connection_name_invalid", $"Give the connection a name of at most {MaxNameLength} characters.", new { max = MaxNameLength })
            : null;
    }

    private static IResult? CheckLimits(LimitsItem? limits) =>
        limits is not null && (limits.PerMinute is < 1 or > 10_000 || limits.PerDay is < 1 or > 1_000_000 || limits.Concurrent is < 1 or > 16 || limits.TokensPerDay is < 1 or > 1_000_000_000)
            ? ApiProblems.Result(StatusCodes.Status400BadRequest, "connection_limits_invalid", "Limits must be whole numbers above zero: at most 10,000 a minute, 1,000,000 a day, 16 at once and 1,000,000,000 tokens a day.")
            : null;

    private static void SetLimits(Connection connection, LimitsItem? limits)
    {
        connection.MaxRequestsPerMinute = limits?.PerMinute;
        connection.MaxRequestsPerDay = limits?.PerDay;
        connection.MaxConcurrent = limits?.Concurrent;
        connection.MaxTokensPerDay = limits?.TokensPerDay;
    }

    private static Task<Connection?> FindAsync(TessraDbContext db, Guid id, ClaimsPrincipal user, CancellationToken ct)
    {
        var ownerId = FileEndpoints.OwnerId(user);
        return db.Set<Connection>().SingleOrDefaultAsync(c => c.Id == id && c.OwnerId == ownerId, ct);
    }

    private static IResult SettingsInvalid(List<ValidationIssue> issues) =>
        ApiProblems.Result(StatusCodes.Status422UnprocessableEntity, "connection_settings_invalid", issues[0].Message, new { issues });

    private static IResult NotFound() => ApiProblems.Result(StatusCodes.Status404NotFound, "connection_not_found", "That connection no longer exists.");

    private static IResult TypeMissing() =>
        ApiProblems.Result(StatusCodes.Status409Conflict, "connection_type_missing", "This kind of connection is no longer installed, so the connection can only be deleted.");

    private static IResult PrivateNetworkAdminOnly() =>
        ApiProblems.Result(StatusCodes.Status403Forbidden, "connection_private_network_admin_only", "Only admins can let a connection reach private networks.");
}
