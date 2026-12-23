using System.Text.Json.Nodes;
using Microsoft.EntityFrameworkCore;
using Avenvail.Api.Data;
using Avenvail.Api.Workflows;
using Avenvail.Plugins.Assistant;

namespace Avenvail.Api.Assistant;

/// <param name="MayRunWorkflows">False when the token used didn't carry workflows:run, such as an OAuth access token narrowed below its app's grant.</param>
public sealed record AssistantCause(Guid TokenId, bool MayRunWorkflows = true);

/// <summary>
/// Marks work an AI assistant caused, so workflows it would start can be held to the owner's opt-in. While a tool runs,
/// or a step of a run an assistant started, every event saved carries the assistant token in its origin, and
/// processing rounds keep it for the events they finish with.
/// </summary>
public static class AssistantOrigin
{
    public const string Key = "assistantTokenId";

    /// <summary>Set to true beside <see cref="Key"/> when the token used couldn't run workflows.</summary>
    public const string NoWorkflowsKey = "assistantNoWorkflows";

    private static readonly AsyncLocal<AssistantCause?> Current = new();

    public static AssistantCause? Cause => Current.Value;

    public static Guid? TokenId => Current.Value?.TokenId;

    public static IDisposable Begin(AssistantCause? cause)
    {
        var previous = Current.Value;
        Current.Value = cause;
        return new Restore(previous);
    }

    /// <summary>The assistant an event's origin names, if any.</summary>
    public static AssistantCause? Read(JsonNode? origin) =>
        origin is JsonObject o && o[Key] is JsonValue v && v.TryGetValue<string>(out var text) && Guid.TryParse(text, out var id)
            ? new AssistantCause(id, o[NoWorkflowsKey] is null)
            : null;

    /// <summary><paramref name="origin"/> with the current assistant token added, or unchanged outside assistant work.</summary>
    public static JsonObject? With(JsonObject? origin)
    {
        if (Cause is not { } cause)
        {
            return origin;
        }
        origin ??= [];
        if (origin[Key] is null)
        {
            origin[Key] = cause.TokenId.ToString();
            if (!cause.MayRunWorkflows)
            {
                origin[NoWorkflowsKey] = true;
            }
        }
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
    public static void Enter(Guid? tokenId) => Current.Value = tokenId is { } id ? new AssistantCause(id) : null;

    private sealed class Restore(AssistantCause? previous) : IDisposable
    {
        public void Dispose() => Current.Value = previous;
    }
}

/// <summary>Whether an assistant may start a workflow: the owner opted the workflow in, and both the token used and its current grant include workflows:run.</summary>
public static class AssistantRuns
{
    public static async Task<bool> AllowedAsync(AvenvailDbContext db, Workflow workflow, AssistantCause cause, CancellationToken ct)
    {
        if (!workflow.AllowAssistants || !cause.MayRunWorkflows)
        {
            return false;
        }
        var now = DateTime.UtcNow;
        var scopes = await db.ApiTokens.AsNoTracking()
            .Where(t => t.Id == cause.TokenId && t.OwnerId == workflow.OwnerId && t.Kind == ApiTokenKinds.Assistant && t.RevokedAt == null && (t.ExpiresAt == null || t.ExpiresAt > now)
                && t.Owner.DisabledAt == null && t.Owner.DeletedAt == null)
            .Select(t => t.Scopes)
            .SingleOrDefaultAsync(ct);
        return scopes is not null && scopes.Split(' ').Contains(AssistantScopes.WorkflowsRun);
    }
}
