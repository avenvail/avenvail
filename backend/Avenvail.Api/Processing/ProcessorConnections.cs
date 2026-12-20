using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Avenvail.Plugins.Workflows;
using Avenvail.Api.Connections;
using Avenvail.Api.Data;
using Avenvail.Plugins;
using Avenvail.Plugins.Connections;

namespace Avenvail.Api.Processing;

/// <summary>
/// The connections processors use. Processing runs for the whole instance, so only administrators' connections count:
/// of those that provide the capability (and the feature, when one is named) and whose last test didn't fail, the oldest.
/// A connection whose settings change is tested afresh, so fixing one makes it usable again.
/// </summary>
public sealed class ProcessorConnections(IServiceScopeFactory scopes, ConnectionRegistry registry) : IProcessorConnections
{
    public async Task<ProcessorClient<TClient>?> GetAsync<TClient>(string? feature, CancellationToken ct)
        where TClient : class
    {
        var capability = registry.CapabilityFor(typeof(TClient))
            ?? throw new InvalidOperationException($"No capability uses the client interface {typeof(TClient).Name}.");
        var scope = scopes.CreateAsyncScope();
        try
        {
            var service = scope.ServiceProvider.GetRequiredService<ConnectionService>();
            var db = scope.ServiceProvider.GetRequiredService<AvenvailDbContext>();
            foreach (var entity in await CandidatesAsync(db, capability.Key, feature, ct))
            {
                if (await service.ResolveAsync(entity, ct) is not { } resolved)
                {
                    continue;
                }
                var http = service.Http(resolved);
                object client;
                try
                {
                    client = service.CreateClient(resolved, capability, http);
                }
                catch
                {
                    http.Dispose();
                    throw;
                }
                var owned = scope;
                return new ProcessorClient<TClient>((TClient)client, entity.Id, entity.Revision, entity.Name, async () =>
                {
                    try
                    {
                        await StepConnections.DisposeClientAsync(client);
                    }
                    finally
                    {
                        try
                        {
                            http.Dispose();
                        }
                        finally
                        {
                            await owned.DisposeAsync();
                        }
                    }
                });
            }
        }
        catch
        {
            await scope.DisposeAsync();
            throw;
        }
        await scope.DisposeAsync();
        return null;
    }

    /// <summary>The connection processing would use for <paramref name="capabilityKey"/> and <paramref name="feature"/>, or null.</summary>
    public async Task<Connection?> FirstAsync(AvenvailDbContext db, string capabilityKey, string? feature, CancellationToken ct) =>
        (await CandidatesAsync(db, capabilityKey, feature, ct)).FirstOrDefault();

    /// <summary>The features each connection a processor or a step left on its default could use for <paramref name="capabilityKey"/> offers.</summary>
    public async Task<List<IReadOnlyList<string>>> OffersAsync(AvenvailDbContext db, string capabilityKey, CancellationToken ct) =>
        [.. (await CandidatesAsync(db, capabilityKey, null, ct)).Select(c => ConnectionService.FeaturesOf(c)[capabilityKey])];

    /// <summary>Whether a processor needing <paramref name="capabilityKey"/> has a connection to use.</summary>
    public async Task<bool> AvailableAsync(AvenvailDbContext db, string capabilityKey, string? feature, CancellationToken ct) =>
        (await CandidatesAsync(db, capabilityKey, feature, ct)).Count > 0;

    /// <summary>
    /// The connection an administrator chose for a processor, while it still belongs to an active administrator and its type
    /// provides <paramref name="capabilityKey"/>. Its model and hosting are the processor's to check.
    /// </summary>
    public async Task<Connection?> ChosenAsync(AvenvailDbContext db, Guid connectionId, string capabilityKey, CancellationToken ct)
    {
        var connection = await db.Set<Connection>().AsNoTracking()
            .SingleOrDefaultAsync(c => c.Id == connectionId && db.Users.Any(u => u.Id == c.OwnerId && u.Role == UserRole.Admin && u.DisabledAt == null), ct);
        return connection is not null && registry.Type(connection.TypeId) is { } type && ConnectionRegistry.Provides(type.Descriptor, capabilityKey) ? connection : null;
    }

    private async Task<List<Connection>> CandidatesAsync(AvenvailDbContext db, string capabilityKey, string? feature, CancellationToken ct)
    {
        var types = registry.Types.Where(t => ConnectionRegistry.Provides(t.Descriptor, capabilityKey)).Select(t => t.Descriptor.Id).ToList();
        if (types.Count == 0)
        {
            return [];
        }
        var connections = await db.Set<Connection>().AsNoTracking()
            .Where(c => types.Contains(c.TypeId) && c.LastTestStatus != "failed" && db.Users.Any(u => u.Id == c.OwnerId && u.Role == UserRole.Admin && u.DisabledAt == null))
            .ToListAsync(ct);
        return [.. connections
            .Where(c => ConnectionService.FeaturesOf(c).TryGetValue(capabilityKey, out var offered) && (feature is null || offered.Contains(feature)))
            .OrderBy(c => c.CreatedAt)];
    }

    /// <summary>
    /// Marks the connection as failing, as a failed test would, unless it was changed since the processor borrowed it.
    /// Returns whether it was marked.
    /// </summary>
    public static async Task<bool> MarkUnusableAsync(AvenvailDbContext db, Guid connectionId, int revision, string message, CancellationToken ct)
    {
        var now = DateTime.UtcNow;
        var checks = JsonSerializer.Serialize(new[] { new ConnectionCheck("processing", "Processing", CheckStatus.Failed, message) }, WorkflowJson.Options);
        return await db.Set<Connection>()
            .Where(c => c.Id == connectionId && c.Revision == revision)
            .ExecuteUpdateAsync(s => s
                .SetProperty(c => c.LastTestStatus, "failed")
                .SetProperty(c => c.LastTestedAt, now)
                .SetProperty(c => c.LastTest, checks), ct) > 0;
    }
}
