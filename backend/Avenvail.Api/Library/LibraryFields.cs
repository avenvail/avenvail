using System.Text.Json.Nodes;
using Microsoft.EntityFrameworkCore;
using Avenvail.Api.Data;
using Avenvail.Api.FileData;
using Avenvail.Plugins.Workflows;
using static Avenvail.Api.FileData.FieldEndpoints;

namespace Avenvail.Api.Library;

/// <summary>A person's fields, and the field values on their files.</summary>
public sealed class LibraryFields(IServiceScopeFactory scopes, AvenvailDbContext db)
{
    public Task<IReadOnlyList<FieldItem>> ListAsync(LibraryActor actor, CancellationToken ct) => scopes.InOwnScopeAsync((LibraryFields s) => s.ListCoreAsync(actor, ct));

    internal async Task<IReadOnlyList<FieldItem>> ListCoreAsync(LibraryActor actor, CancellationToken ct)
    {
        var ownerId = actor.OwnerId;
        var rows = await db.Set<FieldDefinition>().Where(f => f.OwnerId == ownerId)
            .OrderBy(f => f.Label)
            .Select(f => new
            {
                Field = f,
                Count = db.Set<FileField>().Count(v => v.FieldId == f.Id && db.Files.Any(x => x.Id == v.FileId && x.State == FileState.Active)),
            })
            .ToListAsync(ct);
        return [.. rows.Select(r => Item(r.Field, r.Count))];
    }

    public Task<LibraryResult<IReadOnlyList<FileFieldItem>>> ForFileAsync(LibraryActor actor, Guid fileId, CancellationToken ct) => scopes.InOwnScopeAsync((LibraryFields s) => s.ForFileCoreAsync(actor, fileId, ct));


    internal async Task<LibraryResult<IReadOnlyList<FileFieldItem>>> ForFileCoreAsync(LibraryActor actor, Guid fileId, CancellationToken ct)
    {
        if (!await ActiveFileAsync(fileId, actor.OwnerId, ct))
        {
            return LibraryProblems.NotFound;
        }
        return LibraryResult<IReadOnlyList<FileFieldItem>>.Ok(await FieldEndpoints.ForFileAsync(db, fileId, ct));
    }

    /// <summary>Sets the file's value for the field, checked against its type; a null value clears it.</summary>
    public Task<LibraryResult<IReadOnlyList<FileFieldItem>>> SetAsync(LibraryActor actor, Guid fileId, Guid fieldId, JsonNode? value, CancellationToken ct) => scopes.InOwnScopeAsync((LibraryFields s) => s.SetCoreAsync(actor, fileId, fieldId, value, ct));

    internal async Task<LibraryResult<IReadOnlyList<FileFieldItem>>> SetCoreAsync(LibraryActor actor, Guid fileId, Guid fieldId, JsonNode? value, CancellationToken ct)
    {
        var ownerId = actor.OwnerId;
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        if (!await ActiveFileAsync(fileId, ownerId, ct))
        {
            return LibraryProblems.NotFound;
        }
        var field = await db.Set<FieldDefinition>().SingleOrDefaultAsync(f => f.Id == fieldId && f.OwnerId == ownerId, ct);
        if (field is null)
        {
            return LibraryProblems.FieldNotFound;
        }
        var (source, provenance) = actor.Provenance;
        try
        {
            await FieldStore.WriteAsync(db, fileId, ownerId, field, value, FieldWriteMode.Overwrite, source, provenance,
                payload => db.OutboxEvents.Add(new OutboxEvent { Type = FieldStore.ChangedEvent, Payload = payload.ToJsonString() }), ct);
        }
        catch (FieldWriteException e)
        {
            return new LibraryProblem(StatusCodes.Status400BadRequest, e.Code, e.Message, new { label = field.Label });
        }
        await db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);
        return LibraryResult<IReadOnlyList<FileFieldItem>>.Ok(await FieldEndpoints.ForFileAsync(db, fileId, ct));
    }

    internal static FieldItem Item(FieldDefinition f, int count) =>
        new(f.Id, f.Key, f.Label, f.Type, FieldTypes.Choices(f.Options), f.ShowOnShares, f.Searchable, f.PluginId, count, f.CreatedAt);

    private Task<bool> ActiveFileAsync(Guid fileId, Guid ownerId, CancellationToken ct) =>
        db.Files.AnyAsync(f => f.Id == fileId && f.OwnerId == ownerId && f.State == FileState.Active, ct);
}
