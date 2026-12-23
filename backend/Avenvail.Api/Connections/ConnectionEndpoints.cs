using System.Security.Claims;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Avenvail.Api.ApiDocs;
using Avenvail.Api.Common;
using Avenvail.Api.Data;
using Avenvail.Api.Files;
using Avenvail.Api.Jobs;
using Avenvail.Api.Processing;
using Avenvail.Api.Security;
using Avenvail.Api.Workflows;
using Avenvail.Plugins;
using Avenvail.Plugins.Connections;
using Avenvail.Plugins.Workflows;

namespace Avenvail.Api.Connections;

public static class ConnectionEndpoints
{
    public const int MaxConnectionsPerUser = 50;
    public const int MaxNameLength = 100;

    public sealed record CapabilityItem(string Key, string Id, int Version, string Name, IReadOnlyList<CapabilityFeature> Features, bool CanSendTest);

    public sealed record ProvidedItem(string Key, string Id, int Version, string Name, IReadOnlyList<string> Features);

    public sealed record TypeItem(
        string Id, string Name, string Description, string Icon, string PluginId, string PluginRelease, int TimeoutSeconds, int SettingsVersion,
        bool CanSendTest, IReadOnlyList<ProvidedItem> Provides, JsonObject Settings, IReadOnlyList<PresetItem> Presets,
        string Category, string? Logo, string? SetupUrl, IReadOnlyList<string> Keywords, bool Listed, string? Group);

    /// <param name="Hosting">Informational only: the connection's address decides where data goes.</param>
    public sealed record PresetItem(
        string Id, string Name, string Description, string Icon, JsonObject Settings, ConnectionHosting Hosting, string? DocsPath,
        string Category, string? Logo, string? SetupUrl, IReadOnlyList<string> Keywords, IReadOnlyList<string> Advanced, IReadOnlyList<string> Primary,
        IReadOnlyList<string> Required, string? Setup, IReadOnlyList<string>? Capabilities, string? Group);

    public sealed record LimitsItem(int? PerMinute, int? PerDay, int? Concurrent, long? TokensPerDay = null);

    /// <param name="Status"><c>passed</c>, <c>warning</c>, <c>failed</c> or <c>unverified</c>.</param>
    public sealed record TestItem(DateTime At, [property: ApiValues(typeof(ConnectionTestStatus))] string Status, bool Passed, JsonNode? Checks);

    public sealed record UsageItem(string Day, int Requests, long InputTokens, long OutputTokens, long ChargedTokens, int UnknownTokenRequests);

    public sealed record TypesResponse(IReadOnlyList<TypeItem> Items, IReadOnlyList<CapabilityItem> Capabilities);

    public sealed record SendTestResponse(string Message);

    public sealed record UsedByItem(Guid WorkflowId, string Name);

    public sealed record ConnectionItem(
        Guid Id, string TypeId, string? PresetId, ConnectionHosting? Hosting, bool Installed, string Name, JsonObject Settings, IReadOnlyDictionary<string, IReadOnlyList<string>> Features,
        IReadOnlyList<ProvidedItem> Provides, string? Endpoint, bool AllowPrivateNetwork, LimitsItem Limits, TestItem? LastTest,
        UsageItem? Today, IReadOnlyList<UsedByItem> UsedBy, int Revision, DateTime CreatedAt, DateTime UpdatedAt, int? TimeoutSeconds = null, DestinationItem? Destination = null);

    /// <summary>Where the connection sends data. <paramref name="Hosted"/> is false only for loopback, private ranges and single-label names such as Compose services.</summary>
    public sealed record DestinationItem(string Origin, string Host, bool Hosted);

    /// <param name="TimeoutSeconds">Shorter than the type's timeout, or null for the type's.</param>
    public sealed record CreateRequest(string? TypeId, string? Name, JsonObject? Settings, LimitsItem? Limits, bool? AllowPrivateNetwork, string? PresetId = null, int? TimeoutSeconds = null);

    /// <param name="TimeoutSeconds">0 goes back to the type's timeout; null leaves it.</param>
    public sealed record UpdateRequest(string? Name, JsonObject? Settings, LimitsItem? Limits, bool? AllowPrivateNetwork, int? TimeoutSeconds = null);

    /// <summary>Settings not yet saved, to test or list models with. <paramref name="ConnectionId"/> fills in the stored secrets left out.</summary>
    public sealed record DraftRequest(string? TypeId, string? PresetId, Guid? ConnectionId, JsonObject? Settings, bool? AllowPrivateNetwork, int? TimeoutSeconds = null);

    public static void MapConnectionEndpoints(this IEndpointRouteBuilder app)
    {
        app.MapGet("/api/v1/connection-types", Types).RequireAuthorization(AuthPolicies.Session).WithName("ListConnectionTypes").WithSummary("List connection types").Produces<TypesResponse>();
        var connections = app.MapGroup("/api/v1/connections").RequireAuthorization(AuthPolicies.Session);
        connections.MapGet("/", ListAsync).WithName("ListConnections").WithSummary("List connections").Produces<ItemList<ConnectionItem>>();
        connections.MapPost("/", CreateAsync).DisableAntiforgery().WithName("CreateConnection").WithSummary("Create a connection").Produces<ConnectionItem>(StatusCodes.Status201Created);
        connections.MapGet("/{id:guid}", GetAsync).WithName("GetConnection").WithSummary("Get a connection").Produces<ConnectionItem>();
        connections.MapPatch("/{id:guid}", UpdateAsync).DisableAntiforgery().WithName("UpdateConnection").WithSummary("Update a connection").Produces<ConnectionItem>();
        connections.MapDelete("/{id:guid}", DeleteAsync).DisableAntiforgery().WithName("DeleteConnection").WithSummary("Delete a connection").Produces(StatusCodes.Status204NoContent);
        connections.MapPost("/{id:guid}/test", TestAsync).DisableAntiforgery().WithName("TestConnection").WithSummary("Test a connection").Produces<ConnectionItem>();
        connections.MapPost("/{id:guid}/send-test", SendTestAsync).DisableAntiforgery().WithName("SendConnectionTest").WithSummary("Send a test message").Produces<SendTestResponse>();
        connections.MapGet("/{id:guid}/options/{list}", OptionsAsync).WithName("ListConnectionOptions").WithSummary("List values a connection offers for a setting")
            .WithDescription("For step settings with x-connection-options: the values the connection suggests, such as a Home Assistant server's entities. Any other value can still be typed.")
            .Produces<ItemList<ConnectionOption>>().ProducesProblem(StatusCodes.Status502BadGateway);
        connections.MapGet("/{id:guid}/usage", UsageAsync).WithName("GetConnectionUsage").WithSummary("Get a connection's usage").Produces<ItemList<UsageItem>>();
        connections.MapPost("/draft/test", TestDraftAsync).DisableAntiforgery().WithName("TestDraftConnection").WithSummary("Test an unsaved connection").Produces<TestItem>();
    }

    private static IResult Types(ConnectionRegistry registry) => Results.Json(new TypesResponse(
        [.. registry.Types.Select(t => new TypeItem(
            t.Descriptor.Id, t.Descriptor.Name, t.Descriptor.Description, t.Descriptor.Icon, t.PluginId, t.PluginRelease,
            (int)t.Descriptor.Timeout.TotalSeconds, t.Descriptor.SettingsVersion, CanSendTest(registry, t.Descriptor),
            Provided(registry, t.Descriptor, t.Descriptor.Provides.ToDictionary(p => p.Key, p => p.Features ?? [])),
            SettingsSchema.ToJsonSchema(registry.Settings(t)),
            [.. t.Descriptor.Presets.Select(p => new PresetItem(
                p.Id, p.Name, p.Description, p.Icon, (JsonObject)p.Settings.DeepClone(), p.Hosting, p.DocsPath,
                p.Category ?? t.Descriptor.Category, p.Logo, p.SetupUrl, p.Keywords, p.Advanced, p.Primary, p.Required, p.Setup, PresetCapabilities(registry, t, p), p.Group ?? t.Descriptor.Group))],
            t.Descriptor.Category, t.Descriptor.Logo, t.Descriptor.SetupUrl, t.Descriptor.Keywords, t.Descriptor.Listed, t.Descriptor.Group))],
        [.. registry.Capabilities.Select(c => new CapabilityItem(c.Capability.Key, c.Capability.Id, c.Capability.Version, c.Capability.Name, c.Capability.Features, c.Capability.CanSendTest))]), WorkflowJson.Options);

    private static async Task<IResult> ListAsync(ClaimsPrincipal user, AvenvailDbContext db, ConnectionService service, ConnectionRegistry registry, CancellationToken ct)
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

    private static async Task<IResult> GetAsync(Guid id, ClaimsPrincipal user, AvenvailDbContext db, ConnectionService service, ConnectionRegistry registry, CancellationToken ct) =>
        await FindAsync(db, id, user, ct) is { } c ? Results.Json(await ItemAsync(db, service, registry, c, ct), WorkflowJson.Options) : NotFound();

    private static async Task<IResult> CreateAsync(CreateRequest body, ClaimsPrincipal user, AvenvailDbContext db, ConnectionService service, ConnectionRegistry registry, JobQueue queue, [FromServices] IEnumerable<IFileProcessor> processors, CancellationToken ct)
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
        if (CheckTimeout(type, body.TimeoutSeconds, false) is { } timeoutProblem)
        {
            return timeoutProblem;
        }
        if (body.AllowPrivateNetwork == true && !AuthPolicies.IsAdmin(user))
        {
            return PrivateNetworkAdminOnly();
        }
        if (await db.Set<Connection>().CountAsync(c => c.OwnerId == ownerId, ct) >= MaxConnectionsPerUser)
        {
            return ApiProblems.Result(StatusCodes.Status409Conflict, "connection_limit", $"You can have at most {MaxConnectionsPerUser} connections.", new { max = MaxConnectionsPerUser });
        }
        if (WithPreset(type, body.PresetId, body.Settings) is not { } settings)
        {
            return PresetUnknown();
        }
        if (MissingForPreset(type, body.PresetId, settings) is { Count: > 0 } missing)
        {
            return SettingsInvalid(missing);
        }
        var connection = new Connection
        {
            OwnerId = ownerId,
            TypeId = type.Descriptor.Id,
            PresetId = body.PresetId,
            Name = body.Name!.Trim(),
            AllowPrivateNetwork = body.AllowPrivateNetwork ?? false,
            TimeoutSeconds = body.TimeoutSeconds,
        };
        SetLimits(connection, body.Limits);
        if (service.Apply(connection, type, settings) is { Count: > 0 } issues)
        {
            return SettingsInvalid(issues);
        }
        db.Add(connection);
        await ProcessBacklogJob.QueueForConnectionAsync(db, queue, processors, type.Descriptor, connection.Id, AuthPolicies.IsAdmin(user), ct);
        await db.SaveChangesAsync(ct);
        return Results.Json(await ItemAsync(db, service, registry, connection, ct), WorkflowJson.Options, statusCode: StatusCodes.Status201Created);
    }

    private static async Task<IResult> UpdateAsync(Guid id, UpdateRequest body, ClaimsPrincipal user, AvenvailDbContext db, ConnectionService service, ConnectionRegistry registry, JobQueue queue, [FromServices] IEnumerable<IFileProcessor> processors, MailboxSignal mailboxes, CancellationToken ct)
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
        if (body.TimeoutSeconds is { } timeout)
        {
            if (CheckTimeout(type, timeout, true) is { } timeoutProblem)
            {
                return timeoutProblem;
            }
            connection.TimeoutSeconds = timeout == 0 ? null : timeout;
        }
        if (body.Settings is not null)
        {
            var endpoint = service.EndpointOf(connection, type);
            if (service.Apply(connection, type, body.Settings) is { Count: > 0 } issues)
            {
                return SettingsInvalid(issues);
            }
            var changed = service.EndpointOf(connection, type);
            if (changed != endpoint)
            {
                await Avenvail.Api.Ai.AiCatalogService.ForgetListAsync(db, connection.Id, ct);
            }
            if (EffectiveDestination.Of(changed)?.Origin != EffectiveDestination.Of(endpoint)?.Origin)
            {
                await HostedAuthorizations.ForgetDestinationsAsync(db, connection.Id, ct);
            }
            connection.LastTestedAt = null;
            connection.LastTestStatus = null;
            connection.LastTest = null;
        }
        connection.Revision++;
        connection.UpdatedAt = DateTime.UtcNow;
        await ProcessBacklogJob.QueueForConnectionAsync(db, queue, processors, type.Descriptor, connection.Id, AuthPolicies.IsAdmin(user), ct);
        try
        {
            await db.SaveChangesAsync(ct);
        }
        catch (DbUpdateConcurrencyException)
        {
            return ApiProblems.Result(StatusCodes.Status409Conflict, "connection_changed", "The connection changed in the meantime. Reload it and try again.");
        }
        WakeMailboxes(type, mailboxes);
        return Results.Json(await ItemAsync(db, service, registry, connection, ct), WorkflowJson.Options);
    }

    /// <summary>Refused while a published workflow uses the connection. Drafts that use it fail to validate afterwards.</summary>
    private static async Task<IResult> DeleteAsync(Guid id, ClaimsPrincipal user, AvenvailDbContext db, CancellationToken ct)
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

    private static async Task<IResult> TestAsync(Guid id, ClaimsPrincipal user, AvenvailDbContext db, ConnectionService service, ConnectionRegistry registry, JobQueue queue, [FromServices] IEnumerable<IFileProcessor> processors, MailboxSignal mailboxes, CancellationToken ct)
    {
        if (await FindAsync(db, id, user, ct) is not { } connection)
        {
            return NotFound();
        }
        if (await service.ResolveAsync(connection, ct) is not { } resolved)
        {
            return Unusable(registry, connection);
        }
        var result = await service.TestAsync(connection, resolved, ct);
        if (result.Status != ConnectionTestStatus.Failed)
        {
            await ProcessBacklogJob.QueueForConnectionAsync(db, queue, processors, resolved.Type.Descriptor, connection.Id, AuthPolicies.IsAdmin(user), ct);
            if (AuthPolicies.IsAdmin(user))
            {
                await ProcessBacklogJob.QueueForChosenConnectionAsync(db, queue, connection.Id, ct);
            }
        }
        await db.SaveChangesAsync(ct);
        WakeMailboxes(resolved.Type, mailboxes);
        return Results.Json(await ItemAsync(db, service, registry, connection, ct), WorkflowJson.Options);
    }

    /// <summary>A paused mailbox may be fixed now.</summary>
    private static void WakeMailboxes(ConnectionTypeRegistration type, MailboxSignal mailboxes)
    {
        if (type.Descriptor.Provides.Any(p => p.Key == Avenvail.Plugins.Capabilities.EmailInbox.CapabilityKey))
        {
            mailboxes.Wake();
        }
    }

    /// <summary>
    /// Tests settings that aren't saved yet, such as a new connection's, without storing anything. A saved
    /// connection's usage limits apply and its requests count; a new connection's requests aren't counted anywhere.
    /// </summary>
    private static async Task<IResult> TestDraftAsync(DraftRequest body, ClaimsPrincipal user, ConnectionService service, CancellationToken ct)
    {
        var draft = await DraftAsync(body, user, service, ct);
        if (draft.Problem is { } problem)
        {
            return problem;
        }
        var entity = draft.Connection!.Entity;
        var result = await service.TestAsync(entity, draft.Connection, ct);
        return Results.Json(new TestItem(entity.LastTestedAt ?? DateTime.UtcNow, entity.LastTestStatus ?? "unverified", result.Status is ConnectionTestStatus.Passed or ConnectionTestStatus.Warning, JsonNode.Parse(entity.LastTest ?? "[]")), WorkflowJson.Options);
    }

    public sealed record Draft(ResolvedConnection? Connection, IResult? Problem);

    /// <summary>The draft resolved as a connection that is never stored, or the problem with it.</summary>
    public static async Task<Draft> DraftAsync(DraftRequest body, ClaimsPrincipal user, ConnectionService service, CancellationToken ct)
    {
        var ownerId = FileEndpoints.OwnerId(user);
        Connection? stored = null;
        if (body.ConnectionId is { } id && (stored = await service.EntityAsync(ownerId, id, ct)) is null)
        {
            return new(null, NotFound());
        }
        var typeId = stored?.TypeId ?? body.TypeId;
        if (typeId is null || service.Registry.Type(typeId) is not { } type)
        {
            return new(null, ApiProblems.Result(StatusCodes.Status400BadRequest, "connection_type_unknown", "That kind of connection isn't installed."));
        }
        if (CheckTimeout(type, body.TimeoutSeconds, true) is { } timeoutProblem)
        {
            return new(null, timeoutProblem);
        }
        if (body.AllowPrivateNetwork == true && !AuthPolicies.IsAdmin(user))
        {
            return new(null, PrivateNetworkAdminOnly());
        }
        var settings = stored is null ? WithPreset(type, body.PresetId, body.Settings) : body.Settings ?? [];
        if (settings is null)
        {
            return new(null, PresetUnknown());
        }
        var draft = stored is null
            ? new Connection { OwnerId = ownerId, TypeId = type.Descriptor.Id, Name = "draft" }
            : new Connection
            {
                Id = stored.Id,
                OwnerId = ownerId,
                TypeId = stored.TypeId,
                Name = stored.Name,
                Settings = stored.Settings,
                Secrets = stored.Secrets,
                SettingsVersion = stored.SettingsVersion,
                Revision = stored.Revision,
                MaxRequestsPerMinute = stored.MaxRequestsPerMinute,
                MaxRequestsPerDay = stored.MaxRequestsPerDay,
                MaxConcurrent = stored.MaxConcurrent,
                MaxTokensPerDay = stored.MaxTokensPerDay,
            };
        draft.AllowPrivateNetwork = body.AllowPrivateNetwork ?? stored?.AllowPrivateNetwork ?? false;
        draft.TimeoutSeconds = body.TimeoutSeconds is 0 ? null : body.TimeoutSeconds ?? stored?.TimeoutSeconds;
        if (stored is not null && stored.SettingsVersion != type.Descriptor.SettingsVersion)
        {
            return new(null, Unusable(service.Registry, stored));
        }
        if (service.Apply(draft, type, settings) is { Count: > 0 } issues)
        {
            return new(null, SettingsInvalid(issues));
        }
        return await service.ResolveAsync(draft, ct, metered: stored is not null) is { } resolved
            ? new(resolved, null)
            : new(null, Unusable(service.Registry, draft));
    }

    private static List<ValidationIssue> MissingForPreset(ConnectionTypeRegistration type, string? presetId, JsonObject settings)
    {
        var preset = type.Descriptor.Presets.FirstOrDefault(p => p.Id == presetId);
        return [.. (preset?.Required ?? [])
            .Where(key => settings[key] is not JsonValue v || (v.TryGetValue<string>(out var text) && string.IsNullOrWhiteSpace(text)))
            .Select(key => ValidationIssue.Error("required", $"{preset!.Name} needs this setting.", null, $"/{key}"))];
    }

    private static JsonObject? WithPreset(ConnectionTypeRegistration type, string? presetId, JsonObject? input)
    {
        if (presetId is null)
        {
            return input;
        }
        if (type.Descriptor.Presets.FirstOrDefault(p => p.Id == presetId) is not { } preset)
        {
            return null;
        }
        var settings = (JsonObject)preset.Settings.DeepClone();
        foreach (var (key, value) in input ?? [])
        {
            settings[key] = value?.DeepClone();
        }
        return settings;
    }

    /// <summary>Sends one test message or delivery, because the user asked. Testing a connection never does this.</summary>
    private static async Task<IResult> SendTestAsync(Guid id, ClaimsPrincipal user, AvenvailDbContext db, ConnectionService service, ConnectionRegistry registry, CancellationToken ct)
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
            return Results.Json(new SendTestResponse(await service.SendTestAsync(resolved, ct)), WorkflowJson.Options);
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

    public const int MaxOptions = 2000;
    private static readonly TimeSpan OptionsTimeout = TimeSpan.FromSeconds(20);

    private static async Task<IResult> OptionsAsync(Guid id, string list, string? filter, ClaimsPrincipal user, AvenvailDbContext db, ConnectionService service, ConnectionRegistry registry, CancellationToken ct)
    {
        if (await FindAsync(db, id, user, ct) is not { } connection)
        {
            return NotFound();
        }
        if (await service.ResolveAsync(connection, ct) is not { } resolved)
        {
            return Unusable(registry, connection);
        }
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
        limit.CancelAfter(OptionsTimeout);
        foreach (var provided in resolved.Type.Descriptor.Provides)
        {
            if (registry.Capability(provided.Key) is not { } capability)
            {
                continue;
            }
            await using var lease = ConnectionClientLease.Create(service, resolved, capability);
            if (lease.Client is not IConnectionOptions options)
            {
                continue;
            }
            try
            {
                var items = await options.ListOptionsAsync(list, string.IsNullOrWhiteSpace(filter) ? null : filter.Trim(), limit.Token);
                return Results.Json(new ItemList<ConnectionOption>([.. items.Take(MaxOptions)]), WorkflowJson.Options);
            }
            catch (RetryLaterException e)
            {
                return ApiProblems.Result(StatusCodes.Status429TooManyRequests, e.Code, e.Message);
            }
            catch (Exception e) when ((e as NodeException ?? Outbound.Failure(e, ct)) is { } failure)
            {
                var described = Redactor.Describe(failure, resolved.Secrets);
                return ApiProblems.Result(StatusCodes.Status502BadGateway, described.Code, described.Message);
            }
        }
        return ApiProblems.Result(StatusCodes.Status400BadRequest, "connection_no_options", "This connection doesn't suggest values.");
    }

    private static IResult Unusable(ConnectionRegistry registry, Connection connection) =>
        registry.Type(connection.TypeId) is null
            ? TypeMissing()
            : ApiProblems.Result(StatusCodes.Status409Conflict, "connection_needs_setup", "This connection's settings can't be used any more. Enter them again.");

    private static async Task<IResult> UsageAsync(Guid id, int? days, ClaimsPrincipal user, AvenvailDbContext db, CancellationToken ct)
    {
        if (await FindAsync(db, id, user, ct) is null)
        {
            return NotFound();
        }
        var since = DateOnly.FromDateTime(DateTime.UtcNow).AddDays(-Math.Clamp(days ?? 30, 1, 90) + 1);
        var rows = await db.Set<ConnectionUsage>().AsNoTracking().Where(u => u.ConnectionId == id && u.Day >= since).OrderBy(u => u.Day).ToListAsync(ct);
        return Results.Json(new { items = rows.Select(Usage).ToList() }, WorkflowJson.Options);
    }

    public static async Task<List<UsedByItem>> UsedByAsync(AvenvailDbContext db, Guid connectionId, CancellationToken ct) =>
        await db.Set<WorkflowRevisionConnection>()
            .Where(r => r.ConnectionId == connectionId)
            .Join(db.Workflows, r => (Guid?)r.RevisionId, w => w.PublishedRevisionId, (r, w) => w)
            .Where(w => w.DeletedAt == null)
            .OrderBy(w => w.Name)
            .Select(w => new UsedByItem(w.Id, w.Name))
            .ToListAsync(ct);

    private static async Task<ConnectionItem> ItemAsync(AvenvailDbContext db, ConnectionService service, ConnectionRegistry registry, Connection c, CancellationToken ct)
    {
        var type = registry.Type(c.TypeId);
        var features = ConnectionService.FeaturesOf(c);
        var today = DateOnly.FromDateTime(DateTime.UtcNow);
        var usage = await db.Set<ConnectionUsage>().AsNoTracking().SingleOrDefaultAsync(u => u.ConnectionId == c.Id && u.Day == today, ct);
        var uri = type is null ? null : service.EndpointOf(c, type);
        var endpoint = uri?.ToString();
        var destination = EffectiveDestination.Of(uri);
        var preset = type?.Descriptor.Presets.FirstOrDefault(p => p.Id == c.PresetId);
        return new ConnectionItem(
            c.Id, c.TypeId, preset?.Id, preset?.Hosting, type is not null, c.Name, service.PublicSettings(c, type), features,
            type is null ? [] : Provided(registry, type.Descriptor, features), endpoint, c.AllowPrivateNetwork,
            new LimitsItem(c.MaxRequestsPerMinute, c.MaxRequestsPerDay, c.MaxConcurrent, c.MaxTokensPerDay),
            c.LastTestedAt is { } at ? new TestItem(at, c.LastTestStatus ?? "unverified", c.LastTestStatus is "passed" or "warning", c.LastTest is null ? null : JsonNode.Parse(c.LastTest)) : null,
            usage is null ? null : Usage(usage), await UsedByAsync(db, c.Id, ct), c.Revision, c.CreatedAt, c.UpdatedAt, c.TimeoutSeconds,
            destination is null ? null : new DestinationItem(destination.Origin, destination.Host, destination.Hosted));
    }

    /// <summary>The capabilities a connection made from the preset offers, or null when that depends on settings the preset leaves to the user.</summary>
    private static IReadOnlyList<string>? PresetCapabilities(ConnectionRegistry registry, ConnectionTypeRegistration type, ConnectionPreset preset)
    {
        try
        {
            var settings = SettingsBinder.Bind(type.Descriptor.SettingsType, registry.Settings(type), (JsonObject)preset.Settings.DeepClone());
            return [.. type.Descriptor.Features(settings).Keys.Where(k => ConnectionRegistry.Provides(type.Descriptor, k))];
        }
        catch (Exception e) when (e is NodeException or ArgumentException or FormatException or InvalidOperationException)
        {
            return null;
        }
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

    private static IResult? CheckTimeout(ConnectionTypeRegistration type, int? seconds, bool allowZero)
    {
        var max = (int)type.Descriptor.Timeout.TotalSeconds;
        return seconds is null || (allowZero && seconds == 0) || (seconds >= 1 && seconds <= max)
            ? null
            : ApiProblems.Result(StatusCodes.Status400BadRequest, "connection_timeout_invalid", $"The request timeout must be from 1 to {max} seconds.", new { max });
    }

    private static IResult PresetUnknown() =>
        ApiProblems.Result(StatusCodes.Status400BadRequest, "connection_preset_unknown", "That preset isn't available for this kind of connection.");

    private static void SetLimits(Connection connection, LimitsItem? limits)
    {
        connection.MaxRequestsPerMinute = limits?.PerMinute;
        connection.MaxRequestsPerDay = limits?.PerDay;
        connection.MaxConcurrent = limits?.Concurrent;
        connection.MaxTokensPerDay = limits?.TokensPerDay;
    }

    private static Task<Connection?> FindAsync(AvenvailDbContext db, Guid id, ClaimsPrincipal user, CancellationToken ct)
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
