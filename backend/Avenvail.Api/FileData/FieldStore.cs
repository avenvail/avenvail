using System.Text.Json.Nodes;
using Microsoft.EntityFrameworkCore;
using Avenvail.Api.Data;
using Avenvail.Plugins.Workflows;

namespace Avenvail.Api.FileData;

public sealed class FieldWriteException(string code, string message) : Exception(message)
{
    public string Code { get; } = code;
}

/// <summary>Writes field values for people, API tokens and workflows alike, so checks and events are the same.</summary>
public static class FieldStore
{
    public const string ChangedEvent = Avenvail.Plugins.AvenvailEvents.FileFieldChanged;

    public sealed record Outcome(JsonNode? Value, bool Written);

    /// <summary>
    /// Sets (or with a null <paramref name="value"/>, clears) the field on the file, in <paramref name="db"/>'s
    /// unit of work. Writing the value the field already has changes nothing and writes no event.
    /// </summary>
    public static async Task<Outcome> WriteAsync(
        AvenvailDbContext db,
        Guid fileId,
        Guid ownerId,
        FieldDefinition field,
        JsonNode? value,
        FieldWriteMode mode,
        string source,
        string? provenance,
        Action<JsonObject> addEvent,
        CancellationToken ct,
        TimeZoneInfo? calendarZone = null)
    {
        var row = await db.Set<FileField>().SingleOrDefaultAsync(f => f.FileId == fileId && f.FieldId == field.Id, ct);
        var current = row is null ? null : JsonNode.Parse(row.Value);
        var outcome = Decide(field, current, row?.Source, value, mode, calendarZone);
        if (!outcome.Written)
        {
            return outcome;
        }
        var next = outcome.Value;
        if (next is null)
        {
            db.Remove(row!);
        }
        else
        {
            if (row is null)
            {
                row = new FileField { FileId = fileId, FieldId = field.Id, Value = "", Source = source };
                db.Add(row);
            }
            FieldTypes.Index(row, field.Type, next);
            row.Source = source;
            row.Provenance = provenance;
            row.UpdatedAt = DateTime.UtcNow;
        }
        addEvent(new JsonObject
        {
            ["fileId"] = fileId,
            ["ownerId"] = ownerId,
            ["fieldId"] = field.Id,
            ["value"] = next?.DeepClone(),
            ["previous"] = current?.DeepClone(),
        });
        return outcome;
    }

    /// <summary>
    /// What a write of <paramref name="value"/> (null clears) does to a field holding <paramref name="current"/>, set by
    /// <paramref name="currentSource"/>. Not written when the mode keeps the current value or nothing would change.
    /// </summary>
    public static Outcome Decide(FieldDefinition field, JsonNode? current, string? currentSource, JsonNode? value, FieldWriteMode mode, TimeZoneInfo? calendarZone = null)
    {
        var isSet = !FieldTypes.IsEmpty(current);
        if (mode == FieldWriteMode.Append && field.Type != FieldTypes.List)
        {
            throw new FieldWriteException("field_mode_invalid", $"Only list fields can be appended to, and '{field.Label}' isn't a list.");
        }
        if (mode == FieldWriteMode.FailIfSet && isSet)
        {
            throw new FieldWriteException("field_already_set", $"'{field.Label}' already has a value.");
        }
        if ((mode == FieldWriteMode.IfEmpty && isSet) || (mode == FieldWriteMode.KeepUserValues && isSet && currentSource == ProvenanceSources.User))
        {
            return new Outcome(current, false);
        }
        JsonNode? next = null;
        if (value is not null)
        {
            next = FieldTypes.Normalize(field.Type, FieldTypes.Choices(field.Options), value, out var error, calendarZone)
                ?? throw new FieldWriteException("field_value_invalid", $"'{field.Label}' {error}.");
            if (mode == FieldWriteMode.Append && current is JsonArray existing)
            {
                var merged = existing.Select(i => i!.GetValue<string>()).ToList();
                merged.AddRange(next.AsArray().Select(i => i!.GetValue<string>()).Where(i => !merged.Contains(i, StringComparer.OrdinalIgnoreCase)));
                next = FieldTypes.Normalize(field.Type, [], new JsonArray([.. merged.Select(i => (JsonNode)i)]), out error)
                    ?? throw new FieldWriteException("field_value_invalid", $"'{field.Label}' {error}.");
            }
        }
        else if (mode == FieldWriteMode.Append)
        {
            return new Outcome(current, false);
        }
        return JsonNode.DeepEquals(current, next) ? new Outcome(current, false) : new Outcome(next, true);
    }

    /// <summary>A file's fields as workflows see them: values keyed by field id.</summary>
    public static async Task<Dictionary<string, JsonNode?>> ValuesAsync(AvenvailDbContext db, Guid fileId, CancellationToken ct)
    {
        var rows = await db.Set<FileField>().AsNoTracking().Where(f => f.FileId == fileId).Select(f => new { f.FieldId, f.Value }).ToListAsync(ct);
        return rows.ToDictionary(r => r.FieldId.ToString(), r => JsonNode.Parse(r.Value));
    }
}
