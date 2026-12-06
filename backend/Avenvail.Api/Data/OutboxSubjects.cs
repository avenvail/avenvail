using System.Text.Json;
using Microsoft.EntityFrameworkCore;

namespace Avenvail.Api.Data;

/// <summary>Copies ownerId and fileId from new outbox events' payloads into their columns.</summary>
internal static class OutboxSubjects
{
    public static void Fill(DbContext db)
    {
        foreach (var entry in db.ChangeTracker.Entries<OutboxEvent>())
        {
            if (entry.State != EntityState.Added || entry.Entity is { OwnerId: not null } or { FileId: not null })
            {
                continue;
            }
            (entry.Entity.OwnerId, entry.Entity.FileId) = Read(entry.Entity.Payload);
        }
    }

    public static (Guid? OwnerId, Guid? FileId) Read(string payload)
    {
        try
        {
            using var doc = JsonDocument.Parse(payload);
            return doc.RootElement.ValueKind == JsonValueKind.Object ? (Id(doc.RootElement, "ownerId"), Id(doc.RootElement, "fileId")) : (null, null);
        }
        catch (JsonException)
        {
            return (null, null);
        }
    }

    private static Guid? Id(JsonElement root, string name) =>
        root.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String && v.TryGetGuid(out var id) ? id : null;
}
