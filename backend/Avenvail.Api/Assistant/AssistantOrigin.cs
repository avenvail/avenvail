using System.Text.Json.Nodes;
using Microsoft.EntityFrameworkCore;
using Avenvail.Api.Data;
using Avenvail.Api.Workflows;
using Avenvail.Plugins.Assistant;

namespace Avenvail.Api.Assistant;

/// <summary>
/// Marks work an AI assistant caused, so workflows it would start can be held to the owner's opt-in. While a tool runs,
/// or a step of a run an assistant started, every event saved carries the assistant token in its origin, and
/// processing rounds keep it for the events they finish with.
/// </summary>
public static class AssistantOrigin
{
    public const string Key = "assistantTokenId";

    private static readonly AsyncLocal<Guid?> Current = new();

    public static Guid? TokenId => Current.Value;

    public static IDisposable Begin(Guid? tokenId)
    {
        var previous = Current.Value;
        Current.Value = tokenId;
        return new Restore(previous);
    }

    /// <summary>The assistant token an event's origin names, if any.</summary>
    public static Guid? Read(JsonNode? origin) =>
        origin is JsonObject o && o[Key] is JsonValue v && v.TryGetValue<string>(out var text) && Guid.TryParse(text, out var id) ? id : null;

    /// <summary><paramref name="origin"/> with the current assistant token added, or unchanged outside assistant work.</summary>
    public static JsonObject? With(JsonObject? origin)
    {
        if (TokenId is not { } id)
        {
            return origin;
        }
        origin ??= [];
        origin[Key] ??= id.ToString();
        return origin;
    }

    /// <summary>Adds the current assistant token to the origin of every event about to be saved.</summary>
    internal static void Stamp(DbContext db)
    {
        if (TokenId is null)
        {
            return;
        }
        foreach (var entry in db.ChangeTracker.Entries<OutboxEvent>())
        {
            if (entry.State != EntityState.Added || JsonNode.Parse(entry.Entity.Payload) is not JsonObject payload || Read(payload["origin"]) is not null)
            {
                continue;
            }
            payload["origin"] = With(payload["origin"] as JsonObject ?? []);
            entry.Property(e => e.Payload).CurrentValue = payload.ToJsonString();
        }
    }

    /// <summary>
    /// Marks the rest of the calling async method, and what it awaits, as an assistant's work. The value goes back when
    /// that method returns, because an async method's changes to async-local values don't reach its caller.
    /// </summary>
    public static void Enter(Guid? tokenId) => Current.Value = tokenId;

    private sealed class Restore(Guid? previous) : IDisposable
    {
        public void Dispose() => Current.Value = previous;
    }
}

/// <summary>Whether an assistant may start a workflow: the owner opted the workflow in, and the token still grants workflows:run.</summary>
public static class AssistantRuns
{
    public static async Task<bool> AllowedAsync(AvenvailDbContext db, Workflow workflow, Guid tokenId, CancellationToken ct)
    {
        if (!workflow.AllowAssistants)
        {
            return false;
        }
        var now = DateTime.UtcNow;
        var scopes = await db.ApiTokens.AsNoTracking()
            .Where(t => t.Id == tokenId && t.OwnerId == workflow.OwnerId && t.Kind == ApiTokenKinds.Assistant && t.RevokedAt == null && (t.ExpiresAt == null || t.ExpiresAt > now))
            .Select(t => t.Scopes)
            .SingleOrDefaultAsync(ct);
        return scopes is not null && scopes.Split(' ').Contains(AssistantScopes.WorkflowsRun);
    }
}
