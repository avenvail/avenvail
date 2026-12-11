using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.EntityFrameworkCore;
using Avenvail.Api.ApiDocs;
using Avenvail.Api.Connections;
using Avenvail.Api.Data;
using Avenvail.Plugins.Capabilities;
using Avenvail.Plugins.Connections;
using Avenvail.Plugins.Workflows;

namespace Avenvail.Api.Ai;

/// <summary>
/// The models an AI connection's provider listed when last asked, kept when a later refresh fails, with the user's
/// own feature settings and the results of feature checks the user ran.
/// </summary>
public sealed class AiModelCatalog
{
    public Guid ConnectionId { get; init; }

    /// <summary>The listed models (<see cref="AiModel"/>), as JSON.</summary>
    public string Models { get; set; } = "[]";

    public DateTime? FetchedAt { get; set; }

    /// <summary>Why the last refresh failed, when it did after <see cref="FetchedAt"/>.</summary>
    public string? Error { get; set; }

    public DateTime? ErrorAt { get; set; }

    /// <summary>The user's settings, by model and feature, as JSON.</summary>
    public string Overrides { get; set; } = "{}";

    /// <summary>Feature check results, by model and feature, as JSON.</summary>
    public string Tested { get; set; } = "{}";

    public static void Configure(ModelBuilder model) => model.Entity<AiModelCatalog>(c =>
    {
        c.ToTable("AiModelCatalogs");
        c.HasKey(x => x.ConnectionId);
        c.HasOne<Connection>().WithMany().HasForeignKey(x => x.ConnectionId).OnDelete(DeleteBehavior.Cascade);
        c.Property(x => x.Error).HasMaxLength(500);
    });
}

public sealed record AiFeatureItem(bool? Supported, [property: ApiValues("provider", "inferred", "tested", "user", "unknown", "connection")] string Source, DateTime? CheckedAt = null);

public sealed record AiModelItem(string Id, string? Name, bool Listed, int? ContextTokens, int? MaxOutputTokens, AiModelKind? Kind, IReadOnlyDictionary<string, AiFeatureItem> Features);

/// <param name="Stale">The last refresh failed, so the list may be out of date.</param>
/// <param name="DefaultDecisionModel">The connection's default decision model, when it offers decision models.</param>
/// <param name="DefaultExtractionModel">The connection's default extraction model, when it offers extraction models.</param>
public sealed record AiCatalogItem(
    string? DefaultModel, string? DefaultDecisionModel, string? DefaultExtractionModel, bool CanList, DateTime? FetchedAt, string? Error, DateTime? ErrorAt, bool Stale,
    IReadOnlyList<string> ConnectionFeatures, IReadOnlyList<AiModelItem> Models);

/// <summary>One feature check: whether a small real request using the feature succeeded.</summary>
public sealed record AiCheckItem(string Feature, bool? Supported, string? Message);

public sealed class AiCatalogService(AvenvailDbContext db, ConnectionService connections, ConnectionRegistry registry, TimeProvider time) : IAiModels
{
    public const int MaxModels = 5_000;
    public static readonly TimeSpan MaxRefreshDuration = TimeSpan.FromMinutes(1);
    private static readonly byte[] Pixel = Convert.FromBase64String("iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAYAAAAfFcSJAAAADUlEQVR42mP8/x8AAwMCAO+ip1sAAAAASUVORK5CYII=");

    public async Task<AiCatalogModel?> FindAsync(ConnectionRef connection, string model, CancellationToken ct)
    {
        var catalog = await db.Set<AiModelCatalog>().AsNoTracking().SingleOrDefaultAsync(c => c.ConnectionId == connection.Id, ct);
        if (catalog is null)
        {
            return null;
        }
        var listed = Listed(catalog).FirstOrDefault(m => m.Id == model);
        var features = new Dictionary<string, AiModelFeature>();
        foreach (var f in listed?.Features ?? [])
        {
            features[f.Id] = f;
        }
        foreach (var (id, state) in States(catalog.Tested).GetValueOrDefault(model) ?? [])
        {
            features[id] = new AiModelFeature(id, state.Supported, AiFeatureSource.Tested);
        }
        foreach (var (id, supported) in Overrides(catalog).GetValueOrDefault(model) ?? [])
        {
            features[id] = new AiModelFeature(id, supported, AiFeatureSource.User);
        }
        return listed is null && features.Count == 0 && catalog.FetchedAt is null ? null : new AiCatalogModel(listed, [.. features.Values], catalog.FetchedAt is not null);
    }

    public static bool IsAi(ConnectionTypeRegistration type) => ConnectionRegistry.Provides(type.Descriptor, AiChat.CapabilityKey);

    /// <summary>The catalog as the editor shows it: every listed model, and any other model the user set or checked.</summary>
    public async Task<AiCatalogItem> ItemAsync(ResolvedConnection connection, CancellationToken ct)
    {
        var catalog = await db.Set<AiModelCatalog>().AsNoTracking().SingleOrDefaultAsync(c => c.ConnectionId == connection.Entity.Id, ct) ?? new AiModelCatalog();
        return Item(connection, catalog);
    }

    /// <summary>
    /// The models of a connection that isn't saved, or of a saved one with changed settings, listed now and stored
    /// nowhere. A failure comes back as the catalog's error.
    /// </summary>
    public async Task<AiCatalogItem> PreviewAsync(ResolvedConnection connection, CancellationToken ct)
    {
        var catalog = new AiModelCatalog { ConnectionId = connection.Entity.Id };
        if (connection.Metered && await db.Set<AiModelCatalog>().AsNoTracking().SingleOrDefaultAsync(c => c.ConnectionId == connection.Entity.Id, ct) is { } stored)
        {
            catalog.Overrides = stored.Overrides;
            catalog.Tested = stored.Tested;
        }
        await ListAsync(connection, catalog, ct);
        return Item(connection, catalog);
    }

    private AiCatalogItem Item(ResolvedConnection connection, AiModelCatalog catalog)
    {
        var client = Client(connection, out var http);
        using (http)
        {
            var adapter = connection.Features.GetValueOrDefault(AiChat.CapabilityKey) ?? [];
            var overrides = Overrides(catalog);
            var tested = States(catalog.Tested);
            var listed = Listed(catalog);
            var ids = listed.Select(m => m.Id).Concat(overrides.Keys).Concat(tested.Keys).Distinct().ToList();
            var items = ids.Select(id =>
            {
                var model = listed.FirstOrDefault(m => m.Id == id);
                var known = client.Infer(id).ToDictionary(f => f.Id, f => new AiFeatureItem(f.Supported, Source(f.Source)));
                foreach (var f in model?.Features ?? [])
                {
                    known[f.Id] = new AiFeatureItem(f.Supported, Source(f.Source));
                }
                foreach (var (f, state) in tested.GetValueOrDefault(id) ?? [])
                {
                    known[f] = new AiFeatureItem(state.Supported, "tested", state.At);
                }
                foreach (var (f, supported) in overrides.GetValueOrDefault(id) ?? [])
                {
                    known[f] = new AiFeatureItem(supported, "user");
                }
                var features = AiChat.ModelFeatures.ToDictionary(
                    f => f,
                    f => !adapter.Contains(f) ? new AiFeatureItem(false, "connection") : known.GetValueOrDefault(f) ?? new AiFeatureItem(null, "unknown"));
                return new AiModelItem(id, model?.Name, model is not null, model?.ContextTokens, model?.MaxOutputTokens, model?.Kind, features);
            }).OrderBy(m => m.Id, StringComparer.OrdinalIgnoreCase).ToList();
            return new AiCatalogItem(
                client.Defaults.Model,
                DefaultsOf(connection, AiDecide.CapabilityKey, c => ((IAiDecisionClient)c).Defaults)?.Model,
                DefaultsOf(connection, AiExtract.CapabilityKey, c => ((IAiExtractionClient)c).Defaults)?.Model,
                adapter.Contains(AiChat.ModelList), catalog.FetchedAt, catalog.Error, catalog.ErrorAt,
                catalog.ErrorAt is { } failed && (catalog.FetchedAt is null || failed > catalog.FetchedAt), adapter, items);
        }
    }

    /// <summary>
    /// Asks the provider for its models. A failure is recorded next to the previous list, which stays; nothing else
    /// about the connection changes.
    /// </summary>
    public async Task RefreshAsync(ResolvedConnection connection, CancellationToken ct)
    {
        var listed = new AiModelCatalog { ConnectionId = connection.Entity.Id };
        await ListAsync(connection, listed, ct);
        await SaveAsync(connection, catalog =>
        {
            if (listed.FetchedAt is not null)
            {
                catalog.Models = listed.Models;
                catalog.FetchedAt = listed.FetchedAt;
            }
            catalog.Error = listed.Error;
            catalog.ErrorAt = listed.ErrorAt;
        }, ct);
    }

    /// <summary>
    /// Stores what the provider answered, unless the connection's address changed while it was asked: then the answer
    /// describes another server, and is dropped. The check and the write share one write transaction.
    /// </summary>
    private async Task SaveAsync(ResolvedConnection connection, Action<AiModelCatalog> apply, CancellationToken ct)
    {
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        var stored = await db.Set<Connection>().AsNoTracking().SingleOrDefaultAsync(c => c.Id == connection.Entity.Id, ct);
        if (stored is null || connections.EndpointOf(stored, connection.Type) != connection.Endpoint)
        {
            return;
        }
        apply(await TrackedAsync(connection.Entity.Id, ct));
        await db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);
    }

    private async Task ListAsync(ResolvedConnection connection, AiModelCatalog catalog, CancellationToken ct)
    {
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
        limit.CancelAfter(MaxRefreshDuration);
        var client = Client(connection, out var http);
        using (http)
        {
            try
            {
                var models = await client.ListModelsAsync(limit.Token);
                catalog.Models = JsonSerializer.Serialize(models.Take(MaxModels).ToList(), WorkflowJson.Options);
                catalog.FetchedAt = time.GetUtcNow().UtcDateTime;
                catalog.Error = null;
                catalog.ErrorAt = null;
            }
            catch (Exception e) when (Classify(e, limit.Token, connection) is { } failure)
            {
                catalog.Error = failure.Message.Length > 500 ? failure.Message[..500] : failure.Message;
                catalog.ErrorAt = time.GetUtcNow().UtcDateTime;
            }
            catch (RetryLaterException e)
            {
                catalog.Error = e.Message;
                catalog.ErrorAt = time.GetUtcNow().UtcDateTime;
            }
        }
    }

    /// <summary>
    /// Drops the listed models and feature checks, which came from the connection's previous address, so their limits
    /// and features aren't applied to another server. The user's own feature settings stay.
    /// </summary>
    public static async Task ForgetListAsync(AvenvailDbContext db, Guid connectionId, CancellationToken ct)
    {
        if (await db.Set<AiModelCatalog>().SingleOrDefaultAsync(c => c.ConnectionId == connectionId, ct) is { } catalog)
        {
            catalog.Models = "[]";
            catalog.Tested = "{}";
            catalog.FetchedAt = null;
            catalog.Error = null;
            catalog.ErrorAt = null;
        }
    }

    /// <summary>Sets or clears (null) the user's word on a model's features.</summary>
    public async Task SetFeaturesAsync(Guid connectionId, string model, IReadOnlyDictionary<string, bool?> features, CancellationToken ct)
    {
        var catalog = await TrackedAsync(connectionId, ct);
        var overrides = Overrides(catalog);
        var current = overrides.GetValueOrDefault(model) ?? [];
        foreach (var (feature, supported) in features)
        {
            if (supported is { } value)
            {
                current[feature] = value;
            }
            else
            {
                current.Remove(feature);
            }
        }
        if (current.Count == 0)
        {
            overrides.Remove(model);
        }
        else
        {
            overrides[model] = current;
        }
        catalog.Overrides = JsonSerializer.Serialize(overrides);
        await db.SaveChangesAsync(ct);
    }

    /// <summary>
    /// Sends one small request per feature the connection type offers, because the user asked. A feature the provider
    /// refuses is recorded as unsupported; any other failure leaves it as it was.
    /// </summary>
    public async Task<List<AiCheckItem>> CheckAsync(ResolvedConnection connection, string model, CancellationToken ct)
    {
        var adapter = connection.Features.GetValueOrDefault(AiChat.CapabilityKey) ?? [];
        var results = new List<AiCheckItem>();
        var client = Client(connection, out var http);
        using (http)
        {
            using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
            limit.CancelAfter(ConnectionService.MaxTestDuration);
            var schema = new JsonObject
            {
                ["type"] = "object",
                ["properties"] = new JsonObject { ["ok"] = new JsonObject { ["type"] = "boolean" } },
                ["required"] = new JsonArray("ok"),
                ["additionalProperties"] = false,
            };
            var text = new AiPart.Text("Reply with the JSON object {\"ok\": true}.");
            var probes = new (string Feature, Func<AiChatRequest> Request)[]
            {
                (AiChat.StructuredOutput, () => new(model, "Answer briefly.", [new AiPart.Text("Say hello.")], new AiGeneration(256), new AiOutputFormat("check", schema, AiOutputMode.Native))),
                (AiChat.JsonMode, () => new(model, "You answer in JSON.", [text], new AiGeneration(256), new AiOutputFormat("check", schema, AiOutputMode.JsonMode))),
                (AiChat.Images, () => new(model, "Answer in one word.", [new AiPart.Image("image/png", Pixel), new AiPart.Text("What colour is this image?")], new AiGeneration(256))),
                (AiChat.Temperature, () => new(model, "Answer in one word.", [new AiPart.Text("Say hello.")], new AiGeneration(256, 0.2))),
            };
            foreach (var (feature, request) in probes.Where(p => adapter.Contains(p.Feature)))
            {
                try
                {
                    var response = await client.CompleteAsync(request(), limit.Token);
                    var supported = feature is AiChat.StructuredOutput or AiChat.JsonMode
                        ? response.Finish != AiFinish.Length && LooksLikeJson(response.Text)
                        : response.Finish is AiFinish.Complete or AiFinish.Length;
                    results.Add(new AiCheckItem(feature, supported, supported ? null : "The answer didn't use the feature."));
                }
                catch (Exception e) when (Classify(e, limit.Token, connection) is { } failure)
                {
                    if (failure.Code is "ai_model_unavailable" or "connection_auth_failed" or "connection_limit_reached")
                    {
                        results.Add(new AiCheckItem(feature, null, failure.Message));
                        break;
                    }
                    results.Add(new AiCheckItem(feature, failure.Code == "provider_rejected" ? false : null, failure.Message));
                }
                catch (RetryLaterException e)
                {
                    results.Add(new AiCheckItem(feature, null, e.Message));
                    break;
                }
            }
        }
        await SaveAsync(connection, catalog =>
        {
            var tested = States(catalog.Tested);
            var current = tested.GetValueOrDefault(model) ?? [];
            foreach (var r in results.Where(r => r.Supported is not null))
            {
                current[r.Feature] = new TestedState(r.Supported!.Value, time.GetUtcNow().UtcDateTime);
            }
            if (current.Count > 0)
            {
                tested[model] = current;
            }
            catalog.Tested = JsonSerializer.Serialize(tested);
        }, ct);
        return results;
    }

    private IAiChatClient Client(ResolvedConnection connection, out HttpClient http)
    {
        var capability = registry.Capability(AiChat.CapabilityKey)!;
        http = connections.Http(connection);
        return (IAiChatClient)connections.CreateClient(connection, capability, http);
    }

    /// <summary>The connection's defaults for another kind of model, when it offers that capability.</summary>
    private AiDefaults? DefaultsOf(ResolvedConnection connection, string capabilityKey, Func<object, AiDefaults> defaults)
    {
        if (!connection.Features.ContainsKey(capabilityKey) || !ConnectionRegistry.Provides(connection.Type.Descriptor, capabilityKey))
        {
            return null;
        }
        using var http = connections.Http(connection);
        var client = connections.CreateClient(connection, registry.Capability(capabilityKey)!, http);
        try
        {
            return defaults(client);
        }
        finally
        {
            (client as IDisposable)?.Dispose();
        }
    }

    private static NodeException? Classify(Exception e, CancellationToken ct, ResolvedConnection connection) =>
        e is NodeException n ? Redactor.Describe(n, connection.Secrets)
        : Outbound.Failure(e, ct) is { } failure ? Redactor.Describe(failure, connection.Secrets)
        : null;

    private static bool LooksLikeJson(string text)
    {
        try
        {
            return JsonNode.Parse(text.Trim()) is JsonObject;
        }
        catch (JsonException)
        {
            return false;
        }
    }

    private async Task<AiModelCatalog> TrackedAsync(Guid connectionId, CancellationToken ct)
    {
        var catalog = await db.Set<AiModelCatalog>().SingleOrDefaultAsync(c => c.ConnectionId == connectionId, ct);
        if (catalog is null)
        {
            catalog = new AiModelCatalog { ConnectionId = connectionId };
            db.Add(catalog);
        }
        return catalog;
    }

    private static string Source(AiFeatureSource source) => source.ToString().ToLowerInvariant();

    private static List<AiModel> Listed(AiModelCatalog catalog) =>
        JsonSerializer.Deserialize<List<AiModel>>(catalog.Models, WorkflowJson.Options) ?? [];

    private static Dictionary<string, Dictionary<string, bool>> Overrides(AiModelCatalog catalog) =>
        JsonSerializer.Deserialize<Dictionary<string, Dictionary<string, bool>>>(catalog.Overrides) ?? [];

    private static Dictionary<string, Dictionary<string, TestedState>> States(string json) =>
        JsonSerializer.Deserialize<Dictionary<string, Dictionary<string, TestedState>>>(json) ?? [];

    private sealed record TestedState(bool Supported, DateTime At);
}
