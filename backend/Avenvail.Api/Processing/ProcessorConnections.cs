using Microsoft.EntityFrameworkCore;
using Avenvail.Api.Connections;
using Avenvail.Api.Data;
using Avenvail.Plugins;
using Avenvail.Plugins.Connections;

namespace Avenvail.Api.Processing;

/// <summary>
/// The connections processors use. Processing runs for the whole instance, so only administrators' connections count:
/// of those that provide the capability (and the feature, when one is named), one whose last test didn't fail, oldest first.
/// </summary>
public sealed class ProcessorConnections(IServiceScopeFactory scopes, ConnectionRegistry registry) : IProcessorConnections
{
    public async Task<ProcessorClient<TClient>?> GetAsync<TClient>(CancellationToken ct)
        where TClient : class
    {
        var capability = registry.CapabilityFor(typeof(TClient))
            ?? throw new InvalidOperationException($"No capability uses the client interface {typeof(TClient).Name}.");
        var scope = scopes.CreateAsyncScope();
        try
        {
            var service = scope.ServiceProvider.GetRequiredService<ConnectionService>();
            var db = scope.ServiceProvider.GetRequiredService<AvenvailDbContext>();
            foreach (var entity in await CandidatesAsync(db, capability.Key, null, ct))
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
                return new ProcessorClient<TClient>((TClient)client, entity.Name, async () =>
                {
                    await StepConnections.DisposeClientAsync(client);
                    http.Dispose();
                    await owned.DisposeAsync();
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

    /// <summary>Whether a processor needing <paramref name="capabilityKey"/> has a connection to use.</summary>
    public async Task<bool> AvailableAsync(AvenvailDbContext db, string capabilityKey, string? feature, CancellationToken ct) =>
        (await CandidatesAsync(db, capabilityKey, feature, ct)).Count > 0;

    private async Task<List<Connection>> CandidatesAsync(AvenvailDbContext db, string capabilityKey, string? feature, CancellationToken ct)
    {
        var types = registry.Types.Where(t => ConnectionRegistry.Provides(t.Descriptor, capabilityKey)).Select(t => t.Descriptor.Id).ToList();
        if (types.Count == 0)
        {
            return [];
        }
        var connections = await db.Set<Connection>().AsNoTracking()
            .Where(c => types.Contains(c.TypeId) && db.Users.Any(u => u.Id == c.OwnerId && u.Role == UserRole.Admin && u.DisabledAt == null))
            .ToListAsync(ct);
        return [.. connections
            .Where(c => ConnectionService.FeaturesOf(c).TryGetValue(capabilityKey, out var offered) && (feature is null || offered.Contains(feature)))
            .OrderBy(c => c.LastTestStatus == "failed")
            .ThenBy(c => c.CreatedAt)];
    }
}
