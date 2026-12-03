using System.Text;
using Microsoft.EntityFrameworkCore;
using Tessra.Api.Data;
using Tessra.Api.Files;

namespace Tessra.Api.Imports;

/// <summary>Decides what a run will do with each scanned item, from what earlier runs imported and what the library holds now.</summary>
public sealed class ImportPlanner
{
    private readonly TessraDbContext _db;
    private readonly ImportRun _run;
    private readonly Dictionary<(ImportItemKind, string), ImportedRecord> _records;
    private readonly Dictionary<Guid, FileState> _files;
    private readonly HashSet<Guid> _activeFolders;

    /// <summary>Folder keys that map to a folder already in the library, so their children may merge into it.</summary>
    private readonly Dictionary<string, Guid> _existing = new(StringComparer.Ordinal);
    private readonly bool _destinationExists;
    private readonly Guid? _destination;

    private ImportPlanner(TessraDbContext db, ImportRun run, Dictionary<(ImportItemKind, string), ImportedRecord> records,
        Dictionary<Guid, FileState> files, HashSet<Guid> activeFolders, bool destinationExists, Guid? destination)
    {
        _db = db;
        _run = run;
        _records = records;
        _files = files;
        _activeFolders = activeFolders;
        _destinationExists = destinationExists;
        _destination = destination;
    }

    public static async Task<ImportPlanner> CreateAsync(TessraDbContext db, ImportRun run, CancellationToken ct)
    {
        var records = await db.ImportedRecords.AsNoTracking()
            .Where(r => r.SourceId == run.SourceId && r.TargetUserId == run.TargetUserId)
            .ToDictionaryAsync(r => (r.Kind, r.Key), ct);
        var fileIds = records.Values.Where(r => r.Kind == ImportItemKind.File).Select(r => r.TargetId).ToHashSet();
        var files = await db.Files.AsNoTracking()
            .Where(f => f.OwnerId == run.TargetUserId && fileIds.Contains(f.Id))
            .ToDictionaryAsync(f => f.Id, f => f.State, ct);
        var folderIds = records.Values.Where(r => r.Kind == ImportItemKind.Folder).Select(r => r.TargetId).ToHashSet();
        var activeFolders = (await db.Folders.AsNoTracking()
            .Where(f => f.OwnerId == run.TargetUserId && f.State == FolderState.Active && folderIds.Contains(f.Id))
            .Select(f => f.Id)
            .ToListAsync(ct)).ToHashSet();

        Guid? destination = null;
        var destinationExists = true;
        if (run.TargetFolderName is { } name)
        {
            var normalized = FolderNames.Normalize(name);
            destination = await db.Folders.AsNoTracking()
                .Where(f => f.OwnerId == run.TargetUserId && f.ParentId == null && f.State == FolderState.Active && f.NormalizedName == normalized)
                .Select(f => (Guid?)f.Id)
                .FirstOrDefaultAsync(ct);
            destinationExists = destination is not null;
        }
        return new ImportPlanner(db, run, records, files, activeFolders, destinationExists, destination);
    }

    public async Task<ImportItem> PlanAsync(ScannedItem scanned, int sequence, CancellationToken ct)
    {
        var (plan, reason) = scanned.SkipReason is { } skip
            ? (ImportPlan.Skip, skip)
            : scanned.Kind == ImportItemKind.Folder ? await PlanFolderAsync(scanned, ct) : PlanFile(scanned);
        return new ImportItem
        {
            RunId = _run.Id,
            Sequence = sequence,
            Kind = scanned.Kind,
            Key = scanned.Key,
            ParentKey = scanned.ParentKey,
            Name = scanned.Name,
            Size = scanned.Size,
            SourceCreatedAt = scanned.CreatedAt,
            SourceModifiedAt = scanned.ModifiedAt,
            Plan = plan,
            Reason = reason,
        };
    }

    private (ImportPlan, string?) PlanFile(ScannedItem scanned)
    {
        if (!_records.TryGetValue((ImportItemKind.File, scanned.Key), out var record))
        {
            return (ImportPlan.Import, null);
        }
        if (!_files.TryGetValue(record.TargetId, out var state) || state is FileState.Deleted or FileState.Trashed)
        {
            return (ImportPlan.Skip, "deleted_in_tessra");
        }
        return record.SourceSize == scanned.Size && record.SourceModifiedAt == scanned.ModifiedAt
            ? (ImportPlan.Skip, "already_imported")
            : (ImportPlan.Skip, "changed_since_import");
    }

    private async Task<(ImportPlan, string?)> PlanFolderAsync(ScannedItem scanned, CancellationToken ct)
    {
        if (_records.TryGetValue((ImportItemKind.Folder, scanned.Key), out var record) && _activeFolders.Contains(record.TargetId))
        {
            _existing[scanned.Key] = record.TargetId;
            return (ImportPlan.Reuse, "already_imported");
        }
        Guid? parent;
        if (scanned.ParentKey is null)
        {
            if (!_destinationExists)
            {
                return (ImportPlan.Import, null);
            }
            parent = _destination;
        }
        else if (_existing.TryGetValue(scanned.ParentKey, out var id))
        {
            parent = id;
        }
        else
        {
            return (ImportPlan.Import, null);
        }
        var normalized = FolderNames.Normalize(FolderName(scanned.Name));
        var match = await _db.Folders.AsNoTracking()
            .Where(f => f.OwnerId == _run.TargetUserId && f.ParentId == parent && f.State == FolderState.Active && f.NormalizedName == normalized)
            .Select(f => (Guid?)f.Id)
            .FirstOrDefaultAsync(ct);
        if (match is { } existing)
        {
            _existing[scanned.Key] = existing;
            return (ImportPlan.Reuse, "merges_existing");
        }
        return (ImportPlan.Import, null);
    }

    /// <summary>A valid folder name for a source name: path and control characters become underscores.</summary>
    public static string FolderName(string name)
    {
        if (FolderNames.Clean(name) is { } clean)
        {
            return clean;
        }
        var builder = new StringBuilder();
        foreach (var c in name.Normalize(NormalizationForm.FormC))
        {
            builder.Append(c is '/' or '\\' || char.IsControl(c) ? '_' : c);
        }
        var fixedName = builder.ToString().Trim();
        if (fixedName.Length > FolderNames.MaxLength)
        {
            fixedName = fixedName[..FolderNames.MaxLength];
        }
        return FolderNames.Clean(fixedName) ?? "Folder";
    }
}
