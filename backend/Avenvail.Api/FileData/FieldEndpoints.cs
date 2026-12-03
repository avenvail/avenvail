using System.Security.Claims;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Avenvail.Api.ApiDocs;
using Avenvail.Api.Common;
using Avenvail.Api.Data;
using Avenvail.Api.Files;
using Avenvail.Api.Security;
using Avenvail.Plugins.Workflows;

namespace Avenvail.Api.FileData;

public static class FieldEndpoints
{
    public const int MaxFieldsPerUser = 100;

    public static void MapFieldEndpoints(this IEndpointRouteBuilder app)
    {
        var fields = app.MapGroup("/api/v1/fields");
        fields.MapGet("/", ListAsync).RequireAuthorization(AuthPolicies.FilesRead).WithName("ListFields").WithSummary("List fields").Produces<IReadOnlyList<FieldItem>>();
        fields.MapPost("/", CreateAsync).RequireAuthorization(AuthPolicies.FilesWrite).DisableAntiforgery().WithName("CreateField").WithSummary("Create a field").Produces<FieldItem>(StatusCodes.Status201Created);
        fields.MapPatch("/{id:guid}", UpdateAsync).RequireAuthorization(AuthPolicies.FilesWrite).DisableAntiforgery().WithName("UpdateField").WithSummary("Update a field").Produces<FieldItem>();
        fields.MapDelete("/{id:guid}", DeleteAsync).RequireAuthorization(AuthPolicies.FilesWrite).DisableAntiforgery().WithName("DeleteField").WithSummary("Delete a field").Produces(StatusCodes.Status204NoContent);

        var files = app.MapGroup("/api/v1/files/{fileId:guid}/fields");
        files.MapGet("/", FileFieldsAsync).RequireAuthorization(AuthPolicies.FilesRead).WithName("ListFileFields").WithSummary("List a file's field values").Produces<IReadOnlyList<FileFieldItem>>();
        files.MapPut("/{fieldId:guid}", SetAsync).RequireAuthorization(AuthPolicies.FilesWrite).DisableAntiforgery().WithName("SetFileField").WithSummary("Set a file's field value").Produces<IReadOnlyList<FileFieldItem>>();
        files.MapDelete("/{fieldId:guid}", ClearAsync).RequireAuthorization(AuthPolicies.FilesWrite).DisableAntiforgery().WithName("ClearFileField").WithSummary("Clear a file's field value").Produces<IReadOnlyList<FileFieldItem>>();
    }

    public sealed record FieldItem(Guid Id, string Key, string Label, [property: ApiValues(typeof(FieldTypes))] string Type, IReadOnlyList<string> Options, bool ShowOnShares, bool Searchable, string? PluginId, int FileCount, DateTime CreatedAt);

    /// <param name="Searchable">Whether search matches words in the field's values; on by default except for links.</param>
    public sealed record CreateFieldRequest(string? Key, string? Label, string? Type, IReadOnlyList<string>? Options, bool? ShowOnShares, bool? Searchable);

    /// <param name="DropIncompatible">Clears values that don't fit a new type or choice list instead of refusing the change.</param>
    public sealed record UpdateFieldRequest(string? Key, string? Label, string? Type, IReadOnlyList<string>? Options, bool? ShowOnShares, bool? Searchable, bool? DropIncompatible);

    public sealed record ProvenanceItem([property: ApiValues(typeof(ProvenanceSources))] string Source, Guid? TokenId, Guid? WorkflowId, string? WorkflowName, Guid? RunId, string? StepId, DateTime At);

    public sealed record FileFieldItem(Guid FieldId, string Key, string Label, [property: ApiValues(typeof(FieldTypes))] string Type, JsonNode? Value, ProvenanceItem Provenance);

    public sealed record SetFieldRequest(JsonNode? Value);

    private static async Task<IResult> ListAsync(ClaimsPrincipal user, AvenvailDbContext db, CancellationToken ct)
    {
        var ownerId = FileEndpoints.OwnerId(user);
        var rows = await db.Set<FieldDefinition>().Where(f => f.OwnerId == ownerId)
            .OrderBy(f => f.Label)
            .Select(f => new
            {
                Field = f,
                Count = db.Set<FileField>().Count(v => v.FieldId == f.Id && db.Files.Any(x => x.Id == v.FileId && x.State == FileState.Active)),
            })
            .ToListAsync(ct);
        return Results.Ok(rows.Select(r => Item(r.Field, r.Count)).ToList());
    }

    private static async Task<IResult> CreateAsync(CreateFieldRequest body, ClaimsPrincipal user, AvenvailDbContext db, CancellationToken ct)
    {
        var ownerId = FileEndpoints.OwnerId(user);
        var label = body.Label?.Trim();
        if (string.IsNullOrEmpty(label) || label.Length > FieldTypes.MaxLabelLength)
        {
            return LabelInvalid();
        }
        var type = body.Type ?? FieldTypes.Text;
        if (!FieldTypes.All.Contains(type))
        {
            return TypeInvalid();
        }
        var key = body.Key?.Trim() ?? FieldTypes.KeyFrom(label);
        if (!FieldTypes.KeyPattern().IsMatch(key))
        {
            return KeyInvalid();
        }
        if (FieldTypes.IsReserved(key))
        {
            return KeyReserved(key);
        }
        if (CleanChoices(type, body.Options) is not { } options)
        {
            return ChoicesInvalid();
        }
        if (await db.Set<FieldDefinition>().CountAsync(f => f.OwnerId == ownerId, ct) >= MaxFieldsPerUser)
        {
            return ApiProblems.Result(StatusCodes.Status409Conflict, "field_limit", $"You can have at most {MaxFieldsPerUser} fields.", new { max = MaxFieldsPerUser });
        }
        if (body.Key is null)
        {
            key = await FreeKeyAsync(db, ownerId, key, ct);
        }
        var field = new FieldDefinition
        {
            OwnerId = ownerId,
            Key = key,
            Label = label,
            Type = type,
            Options = options.Count > 0 ? JsonSerializer.Serialize(options) : null,
            ShowOnShares = body.ShowOnShares ?? false,
            Searchable = body.Searchable ?? FieldTypes.SearchableByDefault(type),
        };
        db.Add(field);
        if (await SaveAsync(db, ct) is { } conflict)
        {
            return conflict;
        }
        return Results.Created($"/api/v1/fields/{field.Id}", Item(field, 0));
    }

    /// <summary>
    /// Changes a field. A new type or choice list converts every existing value; values that can't be converted
    /// refuse the change with <c>field_values_incompatible</c>, unless <c>dropIncompatible</c> clears them.
    /// </summary>
    private static async Task<IResult> UpdateAsync(Guid id, UpdateFieldRequest body, ClaimsPrincipal user, AvenvailDbContext db, CancellationToken ct)
    {
        var ownerId = FileEndpoints.OwnerId(user);
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        var field = await db.Set<FieldDefinition>().SingleOrDefaultAsync(f => f.Id == id && f.OwnerId == ownerId, ct);
        if (field is null)
        {
            return FieldNotFound();
        }
        if (body.Label is not null)
        {
            var label = body.Label.Trim();
            if (label.Length == 0 || label.Length > FieldTypes.MaxLabelLength)
            {
                return LabelInvalid();
            }
            field.Label = label;
        }
        if (body.Key is not null)
        {
            if (!FieldTypes.KeyPattern().IsMatch(body.Key))
            {
                return KeyInvalid();
            }
            if (body.Key != field.Key && FieldTypes.IsReserved(body.Key))
            {
                return KeyReserved(body.Key);
            }
            field.Key = body.Key;
        }
        if (body.ShowOnShares is { } show)
        {
            field.ShowOnShares = show;
        }
        if (body.Searchable is { } searchable)
        {
            field.Searchable = searchable;
        }
        var type = body.Type ?? field.Type;
        if (!FieldTypes.All.Contains(type))
        {
            return TypeInvalid();
        }
        var choices = body.Options is null && type == field.Type ? FieldTypes.Choices(field.Options) : CleanChoices(type, body.Options ?? FieldTypes.Choices(field.Options));
        if (choices is null)
        {
            return ChoicesInvalid();
        }
        var definitionChanged = type != field.Type || !choices.SequenceEqual(FieldTypes.Choices(field.Options));
        if (definitionChanged)
        {
            var rows = await db.Set<FileField>().Where(v => v.FieldId == id).ToListAsync(ct);
            var incompatible = new List<FileField>();
            foreach (var row in rows)
            {
                if (FieldTypes.Normalize(type, choices, JsonNode.Parse(row.Value)!, out _) is { } converted)
                {
                    FieldTypes.Index(row, type, converted);
                }
                else
                {
                    incompatible.Add(row);
                }
            }
            if (incompatible.Count > 0 && body.DropIncompatible != true)
            {
                return ApiProblems.Result(StatusCodes.Status409Conflict, "field_values_incompatible",
                    $"{incompatible.Count} file(s) have values that don't fit the new type or choices. Clear them to continue.",
                    new { count = incompatible.Count });
            }
            db.RemoveRange(incompatible);
            field.Type = type;
            field.Options = choices.Count > 0 ? JsonSerializer.Serialize(choices) : null;
        }
        field.UpdatedAt = DateTime.UtcNow;
        if (await SaveAsync(db, ct) is { } conflict)
        {
            return conflict;
        }
        await tx.CommitAsync(ct);
        var count = await db.Set<FileField>().CountAsync(v => v.FieldId == id && db.Files.Any(x => x.Id == v.FileId && x.State == FileState.Active), ct);
        return Results.Ok(Item(field, count));
    }

    /// <summary>Deletes the field and its value on every file. Workflows that use it fail to validate until they're changed.</summary>
    private static async Task<IResult> DeleteAsync(Guid id, ClaimsPrincipal user, AvenvailDbContext db, CancellationToken ct)
    {
        var ownerId = FileEndpoints.OwnerId(user);
        var field = await db.Set<FieldDefinition>().SingleOrDefaultAsync(f => f.Id == id && f.OwnerId == ownerId, ct);
        if (field is null)
        {
            return FieldNotFound();
        }
        db.Remove(field);
        db.OutboxEvents.Add(new OutboxEvent { Type = "field.deleted", Payload = JsonSerializer.Serialize(new { fieldId = id, ownerId }) });
        await db.SaveChangesAsync(ct);
        return Results.NoContent();
    }

    private static async Task<IResult> FileFieldsAsync(Guid fileId, ClaimsPrincipal user, AvenvailDbContext db, CancellationToken ct)
    {
        var ownerId = FileEndpoints.OwnerId(user);
        if (!await db.Files.AnyAsync(f => f.Id == fileId && f.OwnerId == ownerId && f.State == FileState.Active, ct))
        {
            return ApiProblems.NotFound();
        }
        return Results.Ok(await ForFileAsync(db, fileId, ct));
    }

    private static async Task<IResult> SetAsync(Guid fileId, Guid fieldId, SetFieldRequest body, ClaimsPrincipal user, AvenvailDbContext db, CancellationToken ct) =>
        await WriteAsync(fileId, fieldId, body.Value, user, db, ct);

    private static async Task<IResult> ClearAsync(Guid fileId, Guid fieldId, ClaimsPrincipal user, AvenvailDbContext db, CancellationToken ct) =>
        await WriteAsync(fileId, fieldId, null, user, db, ct);

    private static async Task<IResult> WriteAsync(Guid fileId, Guid fieldId, JsonNode? value, ClaimsPrincipal user, AvenvailDbContext db, CancellationToken ct)
    {
        var ownerId = FileEndpoints.OwnerId(user);
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        if (!await db.Files.AnyAsync(f => f.Id == fileId && f.OwnerId == ownerId && f.State == FileState.Active, ct))
        {
            return ApiProblems.NotFound();
        }
        var field = await db.Set<FieldDefinition>().SingleOrDefaultAsync(f => f.Id == fieldId && f.OwnerId == ownerId, ct);
        if (field is null)
        {
            return FieldNotFound();
        }
        var (source, provenance) = SourceOf(user);
        try
        {
            await FieldStore.WriteAsync(db, fileId, ownerId, field, value, FieldWriteMode.Overwrite, source, provenance,
                payload => db.OutboxEvents.Add(new OutboxEvent { Type = FieldStore.ChangedEvent, Payload = payload.ToJsonString() }), ct);
        }
        catch (FieldWriteException e)
        {
            return ApiProblems.Result(StatusCodes.Status400BadRequest, e.Code, e.Message, new { label = field.Label });
        }
        await db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);
        return Results.Ok(await ForFileAsync(db, fileId, ct));
    }

    /// <summary>Who is writing: a person in the app, or an API token.</summary>
    public static (string Source, string? Provenance) SourceOf(ClaimsPrincipal user) =>
        user.FindFirstValue(AvenvailClaims.TokenId) is { } tokenId
            ? (ProvenanceSources.Api, new JsonObject { ["tokenId"] = tokenId }.ToJsonString())
            : (ProvenanceSources.User, null);

    public static async Task<IReadOnlyList<FileFieldItem>> ForFileAsync(AvenvailDbContext db, Guid fileId, CancellationToken ct)
    {
        var rows = await db.Set<FileField>().AsNoTracking()
            .Where(v => v.FileId == fileId)
            .Join(db.Set<FieldDefinition>(), v => v.FieldId, f => f.Id, (v, f) => new { v, f })
            .OrderBy(x => x.f.Label)
            .ToListAsync(ct);
        var provenance = await ProvenanceAsync(db, rows.Select(r => (r.v.Source, r.v.Provenance, r.v.UpdatedAt)), ct);
        return [.. rows.Select((r, i) => new FileFieldItem(r.f.Id, r.f.Key, r.f.Label, r.f.Type, JsonNode.Parse(r.v.Value), provenance[i]))];
    }

    /// <summary>Provenance for display, with each workflow's current name.</summary>
    public static async Task<IReadOnlyList<ProvenanceItem>> ProvenanceAsync(AvenvailDbContext db, IEnumerable<(string Source, string? Details, DateTime At)> items, CancellationToken ct)
    {
        var parsed = items.Select(i => (i.Source, Details: i.Details is null ? null : JsonNode.Parse(i.Details) as JsonObject, i.At)).ToList();
        var workflowIds = parsed.Select(p => p.Details is { } d ? Workflows.JsonIds.Read(d["workflowId"]) : null).OfType<Guid>().Distinct().ToList();
        var names = await db.Workflows.AsNoTracking().Where(w => workflowIds.Contains(w.Id)).ToDictionaryAsync(w => w.Id, w => w.Name, ct);
        return [.. parsed.Select(p =>
        {
            var d = p.Details;
            var workflowId = d is null ? null : Workflows.JsonIds.Read(d["workflowId"]);
            return new ProvenanceItem(
                p.Source,
                d is null ? null : Workflows.JsonIds.Read(d["tokenId"]),
                workflowId,
                workflowId is { } w ? names.GetValueOrDefault(w) : null,
                d is null ? null : Workflows.JsonIds.Read(d["runId"]),
                d?["stepId"]?.GetValue<string>(),
                p.At);
        })];
    }

    private static List<string>? CleanChoices(string type, IReadOnlyList<string>? options)
    {
        if (type != FieldTypes.Choice)
        {
            return [];
        }
        var clean = (options ?? []).Select(o => o.Trim()).Where(o => o.Length > 0).DistinctBy(o => o.ToLowerInvariant()).ToList();
        return clean.Count is 0 or > FieldTypes.MaxChoices || clean.Any(o => o.Length > FieldTypes.MaxChoiceLength) ? null : clean;
    }

    private static async Task<string> FreeKeyAsync(AvenvailDbContext db, Guid ownerId, string key, CancellationToken ct)
    {
        var taken = await db.Set<FieldDefinition>().Where(f => f.OwnerId == ownerId && f.Key.StartsWith(key)).Select(f => f.Key).ToListAsync(ct);
        if (!taken.Contains(key))
        {
            return key;
        }
        for (var i = 2; ; i++)
        {
            var suffix = $"-{i}";
            var candidate = (key.Length + suffix.Length > FieldTypes.MaxKeyLength ? key[..(FieldTypes.MaxKeyLength - suffix.Length)] : key) + suffix;
            if (!taken.Contains(candidate))
            {
                return candidate;
            }
        }
    }

    private static FieldItem Item(FieldDefinition f, int count) =>
        new(f.Id, f.Key, f.Label, f.Type, FieldTypes.Choices(f.Options), f.ShowOnShares, f.Searchable, f.PluginId, count, f.CreatedAt);

    private static async Task<IResult?> SaveAsync(AvenvailDbContext db, CancellationToken ct)
    {
        try
        {
            await db.SaveChangesAsync(ct);
            return null;
        }
        catch (DbUpdateException e) when (e.InnerException is SqliteException { SqliteErrorCode: 19 })
        {
            return ApiProblems.Result(StatusCodes.Status409Conflict, "field_key_taken", "Another field already uses that key.");
        }
    }

    internal static IResult FieldNotFound() =>
        ApiProblems.Result(StatusCodes.Status404NotFound, "field_not_found", "That field no longer exists.");

    private static IResult LabelInvalid() =>
        ApiProblems.Result(StatusCodes.Status400BadRequest, "field_label_invalid", $"Field names must be 1 to {FieldTypes.MaxLabelLength} characters.", new { maxLength = FieldTypes.MaxLabelLength });

    private static IResult KeyReserved(string key) =>
        ApiProblems.Result(StatusCodes.Status400BadRequest, "field_key_reserved", $"Search uses {key}: itself, so a field can't have the key {key}.", new { key });

    private static IResult KeyInvalid() =>
        ApiProblems.Result(StatusCodes.Status400BadRequest, "field_key_invalid", "Keys use lowercase letters, digits, - and _, start with a letter or digit, and have at most 40 characters.");

    private static IResult TypeInvalid() =>
        ApiProblems.Result(StatusCodes.Status400BadRequest, "field_type_invalid", $"Type must be one of: {string.Join(", ", FieldTypes.All)}.");

    private static IResult ChoicesInvalid() =>
        ApiProblems.Result(StatusCodes.Status400BadRequest, "field_choices_invalid",
            $"A choice field needs 1 to {FieldTypes.MaxChoices} different choices of at most {FieldTypes.MaxChoiceLength} characters.");
}
