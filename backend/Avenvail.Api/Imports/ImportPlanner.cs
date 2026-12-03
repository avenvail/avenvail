using System.Text;
using Microsoft.EntityFrameworkCore;
using Avenvail.Api.Data;
using Avenvail.Api.Files;

namespace Avenvail.Api.Imports;

/// <summary>Decides what a run will do with each scanned item, from what earlier runs imported and what the library holds now.</summary>
public sealed class ImportPlanner
{
    private readonly AvenvailDbContext _db;
    private readonly ImportRun _run;
    private readonly Dictionary<(ImportItemKind, string), ImportedRecord> _records;
    private readonly Dictionary<Guid, FileState> _files;
    private readonly HashSet<Guid> _activeFolders;

    /// <summary>Folder keys that map to a folder already in the library, so their children may merge into it.</summary>
    private readonly Dictionary<string, Guid> _existing = new(StringComparer.Ordinal);
    private readonly bool _destinationExists;
    private readonly Guid? _destination;

    /// <summary>Legacy addresses items of this run claimed, so two items never get the same one.</summary>
    private readonly HashSet<(string Host, string Path)> _claimed = [];
    private ReservedPaths? _reserved;
    private string? _ownHost;

    private ImportPlanner(AvenvailDbContext db, ImportRun run, Dictionary<(ImportItemKind, string), ImportedRecord> records,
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

    public static async Task<ImportPlanner> CreateAsync(AvenvailDbContext db, ImportRun run, ReservedPaths reserved, string? ownHost, CancellationToken ct)
    {
        var planner = await CreateAsync(db, run, ct);
        planner._reserved = reserved;
        planner._ownHost = ownHost;
        return planner;
    }

    public static async Task<ImportPlanner> CreateAsync(AvenvailDbContext db, ImportRun run, CancellationToken ct)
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
        if (plan == ImportPlan.Import && scanned.Kind == ImportItemKind.File && scanned.PrivateReason is { } privately)
        {
            (plan, reason) = (ImportPlan.ImportPrivately, privately);
        }
        var details = scanned.Details;
        var conflicts = 0;
        if (details?.Links is { Count: > 0 } links)
        {
            List<LegacyPath> kept = [];
            if (plan == ImportPlan.Import)
            {
                (kept, conflicts) = await ClaimLinksAsync(scanned.Key, links, ct);
                if (scanned.Kind == ImportItemKind.Link && kept.Count == 0)
                {
                    (plan, reason) = (ImportPlan.Skip, "link_conflict");
                }
                else if (conflicts > 0)
                {
                    reason ??= "link_conflict";
                }
            }
            details = details with { Links = kept };
        }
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
            CreatesShare = plan == ImportPlan.Import && details?.Share == true,
            LinkCount = plan == ImportPlan.Import ? details?.Links?.Count ?? 0 : 0,
            LinkConflicts = conflicts,
            Details = details?.ToJson(),
        };
    }

    /// <summary>
    /// The legacy addresses an item can have. An address is lost to a conflict when it is one of Avenvail's own routes,
    /// another item of this run took it, or a link from another source item already answers it; links are never replaced.
    /// </summary>
    private async Task<(List<LegacyPath> Kept, int Conflicts)> ClaimLinksAsync(string key, IReadOnlyList<LegacyPath> links, CancellationToken ct)
    {
        var hosts = links.Select(l => l.Host).Distinct().ToList();
        var paths = links.Select(l => l.Path).Distinct().ToList();
        var existing = (await _db.LegacyLinks.AsNoTracking()
            .Where(l => hosts.Contains(l.Host) && paths.Contains(l.Path))
            .Select(l => new { l.Host, l.Path, l.SourceId, l.SourceKey })
            .ToListAsync(ct))
            .ToDictionary(l => (l.Host, l.Path), l => l.SourceId == _run.SourceId && l.SourceKey == key);
        var kept = new List<LegacyPath>();
        var conflicts = 0;
        foreach (var link in links)
        {
            if (existing.TryGetValue((link.Host, link.Path), out var same) && same)
            {
                continue;
            }
            if (existing.ContainsKey((link.Host, link.Path)) || link.Path.Length > LegacyLinkModel.MaxPathLength
                || (link.Host == _ownHost && _reserved?.IsReserved(link.Path) != false)
                || !_claimed.Add((link.Host, link.Path)))
            {
                conflicts++;
                continue;
            }
            kept.Add(link);
        }
        return (kept, conflicts);
    }

    private (ImportPlan, string?) PlanFile(ScannedItem scanned)
    {
        if (!_records.TryGetValue((scanned.Kind, scanned.Key), out var record))
        {
            return (ImportPlan.Import, null);
        }
        if (scanned.Kind == ImportItemKind.Link)
        {
            return (ImportPlan.Skip, "already_imported");
        }
        if (!_files.TryGetValue(record.TargetId, out var state) || state is FileState.Deleted or FileState.Trashed)
        {
            return (ImportPlan.Skip, "deleted_in_library");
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
