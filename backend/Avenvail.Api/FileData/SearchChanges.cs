using Microsoft.EntityFrameworkCore;
using Avenvail.Api.Data;

namespace Avenvail.Api.FileData;

/// <summary>
/// Finds the files whose search entries a pending save changes: renamed, trashed, restored or deleted files, tags
/// added to or removed from files, renamed or deleted tags, field values, and fields whose type or Include in search
/// setting changed, or that were deleted.
/// </summary>
public static class SearchChanges
{
    private static readonly string[] FileProperties = [nameof(StoredFile.DisplayName), nameof(StoredFile.State), nameof(StoredFile.OwnerId)];
    private static readonly string[] FieldProperties = [nameof(FieldDefinition.Type), nameof(FieldDefinition.Searchable)];

    public static SearchRefresh Collect(AvenvailDbContext db)
    {
        var files = new HashSet<Guid>();
        var tags = new HashSet<Guid>();
        var fields = new HashSet<Guid>();
        var pending = new SearchRefresh(files, tags, fields);
        if (!db.ChangeTracker.HasChanges())
        {
            return pending;
        }
        foreach (var entry in db.ChangeTracker.Entries())
        {
            if (entry.State is EntityState.Unchanged or EntityState.Detached)
            {
                continue;
            }
            var changed = entry.State is EntityState.Added or EntityState.Deleted;
            switch (entry.Entity)
            {
                case StoredFile file when changed || FileProperties.Any(p => entry.Property(p).IsModified):
                    files.Add(file.Id);
                    break;
                case FileTag link:
                    files.Add(link.FileId);
                    break;
                case Tag tag when entry.State is EntityState.Deleted || (entry.State is EntityState.Modified && entry.Property(nameof(Tag.Name)).IsModified):
                    tags.Add(tag.Id);
                    break;
                case FileField value:
                    files.Add(value.FileId);
                    break;
                case FieldDefinition field when entry.State is EntityState.Deleted || (entry.State is EntityState.Modified && FieldProperties.Any(p => entry.Property(p).IsModified)):
                    fields.Add(field.Id);
                    break;
            }
        }
        return pending;
    }
}
