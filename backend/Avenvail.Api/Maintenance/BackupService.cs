using System.Formats.Tar;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Avenvail.Api.Configuration;
using Avenvail.Api.Data;
using Avenvail.Api.FileData;
using Avenvail.Api.Files;
using Avenvail.Api.Instance;
using Avenvail.Api.Sharing;
using Avenvail.Api.Storage;

namespace Avenvail.Api.Maintenance;

public sealed class BackupException(string message) : Exception(message);

public sealed record BackupEntry(string Path, long Size, string Sha256);

public sealed record BackupCounts(int Users, int Files, int Shares, int Objects);

public sealed class BackupManifest
{
    public const string FormatName = "avenvail-backup";
    public const int CurrentFormatVersion = 1;

    public string Format { get; init; } = FormatName;
    public int FormatVersion { get; init; } = CurrentFormatVersion;
    public DateTime CreatedAt { get; init; }
    public string AppVersion { get; init; } = "";
    public string Schema { get; init; } = "";
    public string StorageProvider { get; init; } = "";
    public bool ObjectsIncluded { get; init; }
    public BackupCounts Counts { get; init; } = new(0, 0, 0, 0);
    public List<BackupEntry> Entries { get; init; } = [];
}

public sealed record RestoreResult(BackupManifest Manifest, int ObjectsWritten, IReadOnlyList<string> Problems);

/// <summary>
/// Backup archives (ADR 0008): one tar holding a consistent SQLite snapshot, the Data Protection
/// key ring, the objects of active blobs and a manifest of SHA-256 checksums.
/// </summary>
public sealed partial class BackupService(string dataDir, IStorageProvider storage, AvenvailOptions options, TextWriter output)
{
    public const string FilePrefix = "avenvail-backup-";
    private const string ManifestPath = "manifest.json";
    private const string DatabasePath = "db/avenvail.db";
    private const string KeysPrefix = "keys/";
    private const string ObjectsPrefix = "objects/";
    private const int SampleSize = 10;
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web) { WriteIndented = true };

    private string DbDir => Path.Combine(dataDir, "db");
    private string LiveDb => Path.Combine(DbDir, "avenvail.db");
    private string KeysDir => Path.Combine(dataDir, "keys");

    /// <summary>Runs between the database snapshot and copying objects. Tests use it to race a delete.</summary>
    internal Func<Task>? AfterSnapshot { get; init; }

    public async Task<string> CreateAsync(string target, bool includeObjects, int? keep, CancellationToken ct)
    {
        if (!File.Exists(LiveDb))
        {
            throw new BackupException($"There is no database in {DbDir}, so there is nothing to back up.");
        }
        var (path, isDirectory) = ResolveOutput(target);
        var partial = path + ".partial";
        var work = CreateWorkDir("backup");
        try
        {
            var snapshot = Path.Combine(work, "avenvail.db");
            Snapshot(LiveDb, snapshot);
            if (AfterSnapshot is not null)
            {
                await AfterSnapshot();
            }

            var entries = new List<BackupEntry>();
            BackupCounts counts;
            string schema;
            await using (var file = CreatePrivateFile(partial))
            await using (var tar = new TarWriter(file, TarEntryFormat.Pax, leaveOpen: true))
            {
                using (var db = Open(snapshot))
                {
                    schema = db.Database.GetAppliedMigrations().LastOrDefault()
                        ?? throw new BackupException("The database has no migration history, so it cannot be backed up.");
                    var objects = 0;
                    if (includeObjects)
                    {
                        objects = await WriteObjectsAsync(tar, db, entries, ct);
                    }
                    counts = new BackupCounts(
                        await db.Users.CountAsync(ct),
                        await db.Files.CountAsync(f => f.State == FileState.Active, ct),
                        await db.Shares.CountAsync(s => s.RevokedAt == null && (s.FileId == null || s.File!.State == FileState.Active), ct),
                        objects);
                }

                entries.Add(await WriteFileAsync(tar, snapshot, DatabasePath, ct));
                if (Directory.Exists(KeysDir))
                {
                    foreach (var key in Directory.EnumerateFiles(KeysDir).Order(StringComparer.Ordinal))
                    {
                        entries.Add(await WriteFileAsync(tar, key, KeysPrefix + Path.GetFileName(key), ct));
                    }
                }

                var manifest = new BackupManifest
                {
                    CreatedAt = DateTime.UtcNow,
                    AppVersion = InstanceEndpoints.Version,
                    Schema = schema,
                    StorageProvider = storage.Id,
                    ObjectsIncluded = includeObjects,
                    Counts = counts,
                    Entries = entries,
                };
                using var json = new MemoryStream(JsonSerializer.SerializeToUtf8Bytes(manifest, Json));
                await tar.WriteEntryAsync(new PaxTarEntry(TarEntryType.RegularFile, ManifestPath) { DataStream = json, Mode = PrivateMode }, ct);
            }

            File.Move(partial, path);
            await output.WriteLineAsync($"Backup written to {path} ({new FileInfo(path).Length:N0} bytes).");
            await output.WriteLineAsync($"  {Describe(counts)}{(includeObjects ? "" : $". Objects were not included; back up the {storage.Id} storage separately")}.");
            if (keep is { } count && isDirectory)
            {
                Prune(Path.GetDirectoryName(path)!, count);
            }
            return path;
        }
        finally
        {
            TryDelete(partial);
            TryDeleteDirectory(work);
        }
    }

    public async Task<BackupManifest> VerifyAsync(string archive, CancellationToken ct)
    {
        var work = CreateWorkDir("verify");
        try
        {
            var manifest = await ReadArchiveAsync(archive, work, ct);
            var newer = NewerSchema(Path.Combine(work, "avenvail.db"));
            await output.WriteLineAsync($"{archive} is a complete backup: every checksum matches.");
            await output.WriteLineAsync($"  Made {manifest.CreatedAt:yyyy-MM-dd HH:mm} UTC by Avenvail {manifest.AppVersion} from {manifest.StorageProvider} storage.");
            await output.WriteLineAsync($"  {Describe(manifest.Counts)}{(manifest.ObjectsIncluded ? "" : ". Objects are not included")}.");
            if (newer)
            {
                await output.WriteLineAsync("  It was made by a newer version of Avenvail than this one, so this version cannot restore it.");
            }
            return manifest;
        }
        finally
        {
            TryDeleteDirectory(work);
        }
    }

    public async Task<RestoreResult> RestoreAsync(string archive, bool force, CancellationToken ct)
    {
        using var dataLock = DataDirectoryLock.Acquire(dataDir,
            "Avenvail is running on this data directory. Stop it before restoring (for example `docker compose stop avenvail`).");
        var work = CreateWorkDir("restore");
        try
        {
            var manifest = await ReadArchiveAsync(archive, work, ct);
            var restoredDb = Path.Combine(work, "avenvail.db");
            if (NewerSchema(restoredDb))
            {
                throw new BackupException($"This backup was made by a newer version of Avenvail ({manifest.AppVersion}). Restore it with that version or later.");
            }

            var existing = DescribeExisting();
            if (existing is not null && !force)
            {
                throw new BackupException(
                    $"This data directory already holds an installation ({existing}). Restoring replaces its database and keys. " +
                    "Run the restore again with --force to continue; the current database and keys are moved aside first, not deleted.");
            }

            var (written, present) = (0, 0);
            if (manifest.ObjectsIncluded)
            {
                (written, present) = await RestoreObjectsAsync(archive, ct);
            }
            else
            {
                await CheckObjectsExistAsync(restoredDb, ct);
            }
            await PrepareDatabaseAsync(restoredDb, manifest.ObjectsIncluded, ct);

            SqliteConnection.ClearAllPools();
            var aside = SwapIn(work, keepExisting: existing is not null);

            using (var db = Open(LiveDb))
            {
                DatabaseMigrator.Migrate(db);
            }
            await output.WriteLineAsync($"Restored the backup made {manifest.CreatedAt:yyyy-MM-dd HH:mm} UTC by Avenvail {manifest.AppVersion}.");
            await output.WriteLineAsync($"  {Describe(manifest.Counts)}. {(manifest.ObjectsIncluded ? $"{written:N0} object(s) written to {storage.Id} storage{(present > 0 ? $", {present:N0} already there" : "")}" : $"Objects were already in {storage.Id} storage")}.");
            if (aside is not null)
            {
                await output.WriteLineAsync($"  The replaced database and keys are in {aside}. Delete that folder once you are happy with the restore.");
            }
            var problems = await CheckRestoredAsync(ct);
            using (var db = Open(LiveDb))
            {
                await new StorageReconciler(db, storage, Options.Create(options), NullLogger<StorageReconciler>.Instance).RunAsync(ct);
                var indexed = await db.Search.RebuildAsync(db, storage, NullLogger.Instance, ct);
                if (indexed.FilesRefreshed + indexed.AttachmentsAdded > 0)
                {
                    await output.WriteLineAsync($"  Rebuilt the search index for {indexed.FilesRefreshed:N0} file(s) and {indexed.AttachmentsAdded:N0} attachment(s).");
                }
            }
            await output.WriteLineAsync("Start Avenvail again to use the restored installation.");
            return new RestoreResult(manifest, written, problems);
        }
        finally
        {
            TryDeleteDirectory(work);
        }
    }

    private async Task<int> WriteObjectsAsync(TarWriter tar, AvenvailDbContext snapshot, List<BackupEntry> entries, CancellationToken ct)
    {
        var blobs = await snapshot.Blobs.AsNoTracking().Where(b => b.State == BlobState.Active).OrderBy(b => b.Id).ToListAsync(ct);
        var deletedMeanwhile = new List<Guid>();
        var problems = new List<string>();
        foreach (var blob in blobs)
        {
            if (blob.ProviderId != storage.Id)
            {
                problems.Add($"{await NamesAsync(snapshot, blob.Id, ct)}: stored in {blob.ProviderId} storage, but this installation uses {storage.Id}.");
                continue;
            }

            Stream source;
            try
            {
                source = await storage.OpenReadAsync(blob.ObjectKey, null, ct);
            }
            catch (StorageObjectNotFoundException)
            {
                if (DeletedSinceSnapshot(blob.Id))
                {
                    deletedMeanwhile.Add(blob.Id);
                }
                else
                {
                    problems.Add($"{await NamesAsync(snapshot, blob.Id, ct)}: missing from storage ({blob.ObjectKey}).");
                }
                continue;
            }

            await using (source)
            {
                using var hashing = new HashingReadStream(source, blob.Size);
                var name = ObjectsPrefix + blob.ObjectKey;
                await tar.WriteEntryAsync(new PaxTarEntry(TarEntryType.RegularFile, name) { DataStream = hashing, Mode = PrivateMode, ModificationTime = blob.CreatedAt }, ct);
                var complete = hashing.BytesRead == blob.Size && await source.ReadAsync(new byte[1], ct) == 0;
                var hash = hashing.GetHash();
                if (!complete || !hash.AsSpan().SequenceEqual(blob.Sha256))
                {
                    problems.Add($"{await NamesAsync(snapshot, blob.Id, ct)}: the stored bytes do not match the checksum recorded at upload ({blob.ObjectKey}).");
                    continue;
                }
                entries.Add(new BackupEntry(name, blob.Size, Convert.ToHexStringLower(hash)));
            }
        }

        if (problems.Count > 0)
        {
            throw new BackupException(
                $"The backup was not written because {problems.Count} file(s) could not be read correctly:" + Environment.NewLine +
                string.Join(Environment.NewLine, problems.Select(p => " - " + p)) + Environment.NewLine +
                "Restore those objects from another copy, or delete the files in Avenvail, then run the backup again.");
        }

        // A file deleted after the snapshot was taken: record it as deleted, as a later snapshot would have.
        if (deletedMeanwhile.Count > 0)
        {
            var now = DateTime.UtcNow;
            var files = await snapshot.Files.Include(f => f.Shares).Where(f => f.BlobId != null && deletedMeanwhile.Contains(f.BlobId.Value)).ToListAsync(ct);
            foreach (var file in files.Where(f => f.State != FileState.Deleted))
            {
                file.State = FileState.Deleted;
                file.DeletedAt = now;
                file.Revision++;
                foreach (var share in file.Shares.Where(s => s.RevokedAt is null))
                {
                    share.RevokedAt = now;
                }
            }
            await snapshot.SaveChangesAsync(ct);
            await snapshot.FileEmails.Where(e => snapshot.Files.Any(f => f.Id == e.FileId && f.State == FileState.Deleted)).ExecuteDeleteAsync(ct);
            await snapshot.Blobs.Where(b => deletedMeanwhile.Contains(b.Id))
                .ExecuteUpdateAsync(s => s.SetProperty(b => b.State, BlobState.PendingDelete), ct);
        }
        return blobs.Count - deletedMeanwhile.Count;
    }

    private bool DeletedSinceSnapshot(Guid blobId)
    {
        using var live = Open(LiveDb);
        var state = live.Blobs.Where(b => b.Id == blobId).Select(b => (BlobState?)b.State).SingleOrDefault();
        return state is BlobState.PendingDelete or BlobState.Deleted;
    }

    private static async Task<string> NamesAsync(AvenvailDbContext db, Guid blobId, CancellationToken ct)
    {
        var names = await db.Files.Where(f => f.BlobId == blobId && f.State != FileState.Deleted).Select(f => f.DisplayName).ToListAsync(ct);
        return names.Count == 0 ? $"blob {blobId}" : string.Join(", ", names.Select(n => $"\"{n}\""));
    }

    /// <summary>Reads every entry, checks it against the manifest and extracts the manifest, database and keys into <paramref name="work"/>.</summary>
    private async Task<BackupManifest> ReadArchiveAsync(string archive, string work, CancellationToken ct)
    {
        if (!File.Exists(archive))
        {
            throw new BackupException($"{archive} does not exist.");
        }
        var found = new Dictionary<string, (long Size, string Sha256)>(StringComparer.Ordinal);
        var keysDir = Directory.CreateDirectory(Path.Combine(work, "keys")).FullName;
        await using (var file = File.OpenRead(archive))
        {
            TarReader tar;
            try
            {
                tar = new TarReader(file);
            }
            catch (Exception e) when (e is InvalidDataException or FormatException)
            {
                throw new BackupException($"{archive} is not an Avenvail backup.");
            }
            await using (tar)
            {
                while (await NextEntryAsync(tar, archive, ct) is { } entry)
                {
                    if (entry.EntryType is TarEntryType.Directory)
                    {
                        continue;
                    }
                    var name = entry.Name;
                    if (entry.EntryType is not (TarEntryType.RegularFile or TarEntryType.V7RegularFile) || !IsAllowedEntry(name))
                    {
                        throw new BackupException($"{archive} contains an unexpected entry ({name}), so it is not an Avenvail backup.");
                    }
                    if (found.ContainsKey(name))
                    {
                        throw new BackupException($"{archive} contains {name} twice.");
                    }
                    var extractTo = name switch
                    {
                        ManifestPath => Path.Combine(work, ManifestPath),
                        DatabasePath => Path.Combine(work, "avenvail.db"),
                        _ when name.StartsWith(KeysPrefix, StringComparison.Ordinal) => Path.Combine(keysDir, name[KeysPrefix.Length..]),
                        _ => null,
                    };
                    found[name] = await HashEntryAsync(entry.DataStream ?? Stream.Null, extractTo, ct);
                }
            }
        }

        if (!found.ContainsKey(ManifestPath))
        {
            throw new BackupException($"{archive} has no manifest, so it is not a complete Avenvail backup.");
        }
        BackupManifest manifest;
        try
        {
            manifest = JsonSerializer.Deserialize<BackupManifest>(await File.ReadAllBytesAsync(Path.Combine(work, ManifestPath), ct), Json)
                ?? throw new JsonException();
        }
        catch (JsonException)
        {
            throw new BackupException($"{archive} has an unreadable manifest.");
        }
        if (manifest.Format != BackupManifest.FormatName)
        {
            throw new BackupException($"{archive} is not an Avenvail backup.");
        }
        if (manifest.FormatVersion > BackupManifest.CurrentFormatVersion)
        {
            throw new BackupException($"{archive} uses backup format {manifest.FormatVersion}, which this version of Avenvail does not understand. Use Avenvail {manifest.AppVersion} or later.");
        }

        var problems = new List<string>();
        foreach (var expected in manifest.Entries)
        {
            if (!found.TryGetValue(expected.Path, out var actual))
            {
                problems.Add($"{expected.Path} is missing.");
            }
            else if (actual.Size != expected.Size || actual.Sha256 != expected.Sha256)
            {
                problems.Add($"{expected.Path} does not match its checksum.");
            }
        }
        var listed = manifest.Entries.Select(e => e.Path).ToHashSet(StringComparer.Ordinal);
        problems.AddRange(found.Keys.Where(k => k != ManifestPath && !listed.Contains(k)).Select(k => $"{k} is not listed in the manifest."));
        if (!found.ContainsKey(DatabasePath))
        {
            problems.Add($"{DatabasePath} is missing.");
        }
        if (problems.Count == 0)
        {
            problems.AddRange(CheckDatabase(Path.Combine(work, "avenvail.db"), manifest.ObjectsIncluded ? found : null));
        }
        if (problems.Count > 0)
        {
            throw new BackupException(
                $"{archive} is damaged or incomplete:" + Environment.NewLine +
                string.Join(Environment.NewLine, problems.Take(20).Select(p => " - " + p)) +
                (problems.Count > 20 ? $"{Environment.NewLine} - and {problems.Count - 20} more" : ""));
        }
        return manifest;
    }

    private static async Task<TarEntry?> NextEntryAsync(TarReader tar, string archive, CancellationToken ct)
    {
        try
        {
            return await tar.GetNextEntryAsync(copyData: false, ct);
        }
        catch (Exception e) when (e is InvalidDataException or FormatException or EndOfStreamException)
        {
            throw new BackupException($"{archive} is truncated or is not an Avenvail backup.");
        }
    }

    private static List<string> CheckDatabase(string path, Dictionary<string, (long Size, string Sha256)>? objects)
    {
        var problems = new List<string>();
        using (var connection = new SqliteConnection(ConnectionString(path)))
        {
            connection.Open();
            using var check = connection.CreateCommand();
            check.CommandText = "PRAGMA quick_check;";
            if (check.ExecuteScalar() as string != "ok")
            {
                problems.Add("The database fails SQLite's integrity check.");
                return problems;
            }
        }
        if (objects is null)
        {
            return problems;
        }
        using var db = Open(path);
        foreach (var blob in db.Blobs.AsNoTracking().Where(b => b.State == BlobState.Active))
        {
            if (!objects.TryGetValue(ObjectsPrefix + blob.ObjectKey, out var entry))
            {
                problems.Add($"The object for blob {blob.Id} is missing.");
            }
            else if (entry.Size != blob.Size || entry.Sha256 != Convert.ToHexStringLower(blob.Sha256))
            {
                problems.Add($"The object for blob {blob.Id} does not match the database.");
            }
        }
        return problems;
    }

    private async Task<(int Written, int Present)> RestoreObjectsAsync(string archive, CancellationToken ct)
    {
        var (written, present) = (0, 0);
        await using var file = File.OpenRead(archive);
        await using var tar = new TarReader(file);
        while (await tar.GetNextEntryAsync(copyData: false, ct) is { } entry)
        {
            if (!entry.Name.StartsWith(ObjectsPrefix, StringComparison.Ordinal))
            {
                continue;
            }
            var key = entry.Name[ObjectsPrefix.Length..];
            try
            {
                await storage.PutAsync(key, entry.DataStream ?? Stream.Null, ct);
                written++;
            }
            catch (StorageObjectExistsException)
            {
                var stat = await storage.StatAsync(key, ct);
                if (stat.Size != entry.Length)
                {
                    throw new BackupException($"Storage already holds a different object at {key}. Restore into empty storage, or move that object out of the way.");
                }
                present++;
            }
        }
        return (written, present);
    }

    private async Task CheckObjectsExistAsync(string path, CancellationToken ct)
    {
        using var db = Open(path);
        var problems = new List<string>();
        var blobs = await db.Blobs.AsNoTracking().Where(b => b.State == BlobState.Active).ToListAsync(ct);
        foreach (var blob in blobs)
        {
            if (blob.ProviderId != storage.Id)
            {
                problems.Add($"{blob.ObjectKey} is in {blob.ProviderId} storage, but this installation uses {storage.Id}.");
                continue;
            }
            try
            {
                if ((await storage.StatAsync(blob.ObjectKey, ct)).Size != blob.Size)
                {
                    problems.Add($"{blob.ObjectKey} has the wrong size.");
                }
            }
            catch (StorageObjectNotFoundException)
            {
                problems.Add($"{blob.ObjectKey} is missing.");
            }
        }
        if (problems.Count > 0)
        {
            throw new BackupException(
                $"This backup does not include objects, and {problems.Count} of the {blobs.Count} it needs are not in {storage.Id} storage:" + Environment.NewLine +
                string.Join(Environment.NewLine, problems.Take(20).Select(p => " - " + p)) + Environment.NewLine +
                "Restore the storage from its own backup first, or use a backup made without --no-blobs. Nothing was changed.");
        }
    }

    private async Task PrepareDatabaseAsync(string path, bool objectsIncluded, CancellationToken ct)
    {
        using var db = Open(path);
        // Uploads in flight when the backup ran never committed.
        await db.Blobs.Where(b => b.State == BlobState.Pending)
            .ExecuteUpdateAsync(s => s.SetProperty(b => b.State, BlobState.PendingDelete), ct);
        if (objectsIncluded)
        {
            await db.Blobs.Where(b => b.State != BlobState.Deleted && b.ProviderId != storage.Id)
                .ExecuteUpdateAsync(s => s.SetProperty(b => b.ProviderId, storage.Id), ct);
        }
    }

    private string? SwapIn(string work, bool keepExisting)
    {
        string? aside = null;
        var dbFiles = new[] { "avenvail.db", "avenvail.db-wal", "avenvail.db-shm" }.Select(f => Path.Combine(DbDir, f)).Where(File.Exists).ToList();
        Directory.CreateDirectory(KeysDir);
        var keyFiles = Directory.EnumerateFiles(KeysDir).ToList();
        if (keepExisting)
        {
            aside = CreatePrivateDirectory(Path.Combine(dataDir, $"pre-restore-{DateTime.UtcNow:yyyyMMdd'T'HHmmss'Z'}"));
            var asideDb = Directory.CreateDirectory(Path.Combine(aside, "db")).FullName;
            var asideKeys = Directory.CreateDirectory(Path.Combine(aside, "keys")).FullName;
            dbFiles.ForEach(f => File.Move(f, Path.Combine(asideDb, Path.GetFileName(f))));
            keyFiles.ForEach(f => File.Move(f, Path.Combine(asideKeys, Path.GetFileName(f))));
        }
        else
        {
            dbFiles.ForEach(File.Delete);
            keyFiles.ForEach(File.Delete);
        }

        Directory.CreateDirectory(DbDir);
        File.Move(Path.Combine(work, "avenvail.db"), LiveDb);
        foreach (var key in Directory.EnumerateFiles(Path.Combine(work, "keys")))
        {
            File.Move(key, Path.Combine(KeysDir, Path.GetFileName(key)));
        }
        TryDelete(Path.Combine(dataDir, Auth.Bootstrap.FileName));
        return aside;
    }

    /// <summary>Hashes a sample of restored files from storage and prints share links to spot-check.</summary>
    private async Task<List<string>> CheckRestoredAsync(CancellationToken ct)
    {
        var problems = new List<string>();
        using var db = Open(LiveDb);
        var sample = await db.Files.AsNoTracking().Include(f => f.Blob)
            .Where(f => f.State == FileState.Active)
            .OrderByDescending(f => f.CreatedAt).ThenByDescending(f => f.Id)
            .Take(SampleSize)
            .ToListAsync(ct);
        foreach (var file in sample)
        {
            try
            {
                await using var stream = await storage.OpenReadAsync(file.Blob!.ObjectKey, null, ct);
                if (!(await SHA256.HashDataAsync(stream, ct)).AsSpan().SequenceEqual(file.Blob!.Sha256))
                {
                    problems.Add($"\"{file.DisplayName}\" does not match its checksum.");
                }
            }
            catch (StorageObjectNotFoundException)
            {
                problems.Add($"\"{file.DisplayName}\" is missing from storage.");
            }
        }

        var now = DateTime.UtcNow;
        var shares = await db.Shares.AsNoTracking().Include(s => s.File).ThenInclude(f => f!.Blob)
            .Where(s => s.RevokedAt == null && (s.ExpiresAt == null || s.ExpiresAt > now) && s.File!.State == FileState.Active)
            .OrderByDescending(s => s.CreatedAt).ThenByDescending(s => s.Id)
            .Take(5)
            .ToListAsync(ct);
        var links = new List<string>();
        var protector = DataProtectionProvider.Create(new DirectoryInfo(KeysDir), b => b.SetApplicationName("Avenvail")).CreateProtector(ShareIssuer.TokenPurpose);
        foreach (var share in shares)
        {
            try
            {
                links.Add($"  {options.Url($"/s/{protector.Unprotect(share.ProtectedToken)}/raw")}  sha256 {Convert.ToHexStringLower(share.File!.Blob!.Sha256)}");
            }
            catch (CryptographicException)
            {
                problems.Add("Share links cannot be decrypted with the restored keys, so the dashboard cannot show them again. The links themselves still work.");
                break;
            }
        }

        await output.WriteLineAsync(problems.Count == 0
            ? $"Checked the {sample.Count} newest files against the checksums recorded at upload: all match."
            : "Problems found after restoring:" + Environment.NewLine + string.Join(Environment.NewLine, problems.Select(p => " - " + p)));
        if (links.Count > 0)
        {
            await output.WriteLineAsync("After starting Avenvail, these share links should download files with the listed SHA-256:");
            foreach (var link in links)
            {
                await output.WriteLineAsync(link);
            }
        }
        return problems;
    }

    private static bool NewerSchema(string path)
    {
        using var db = Open(path);
        var known = db.Database.GetMigrations().ToHashSet(StringComparer.Ordinal);
        return db.Database.GetAppliedMigrations().Any(m => !known.Contains(m));
    }

    private string? DescribeExisting()
    {
        if (!File.Exists(LiveDb))
        {
            return null;
        }
        try
        {
            using var connection = new SqliteConnection(ConnectionString(LiveDb));
            connection.Open();
            using var command = connection.CreateCommand();
            command.CommandText = "SELECT (SELECT COUNT(*) FROM Users), (SELECT COUNT(*) FROM Files);";
            using var reader = command.ExecuteReader();
            reader.Read();
            var (users, files) = (reader.GetInt64(0), reader.GetInt64(1));
            return users == 0 && files == 0 ? null : $"{users} user(s), {files} file(s)";
        }
        catch (SqliteException)
        {
            return "a database Avenvail cannot read";
        }
    }

    private static void Snapshot(string source, string destination)
    {
        using var from = new SqliteConnection(ConnectionString(source, SqliteOpenMode.ReadWrite));
        using var to = new SqliteConnection(ConnectionString(destination));
        from.Open();
        to.Open();
        from.BackupDatabase(to);
        using var command = to.CreateCommand();
        command.CommandText = "PRAGMA journal_mode=DELETE;";
        command.ExecuteNonQuery();
    }

    private (string Path, bool IsDirectory) ResolveOutput(string target)
    {
        var full = Path.GetFullPath(target);
        var isDirectory = Directory.Exists(full) || target.EndsWith('/') || target.EndsWith(Path.DirectorySeparatorChar);
        if (isDirectory)
        {
            Directory.CreateDirectory(full);
            full = Path.Combine(full, $"{FilePrefix}{DateTime.UtcNow:yyyyMMdd'T'HHmmss'Z'}.tar");
        }
        else if (!Directory.Exists(Path.GetDirectoryName(full)))
        {
            throw new BackupException($"The folder {Path.GetDirectoryName(full)} does not exist.");
        }
        if (File.Exists(full))
        {
            throw new BackupException($"{full} already exists.");
        }
        return (full, isDirectory);
    }

    private void Prune(string directory, int keep)
    {
        var old = Directory.EnumerateFiles(directory, $"{FilePrefix}*.tar")
            .Where(f => BackupFileName().IsMatch(Path.GetFileName(f)))
            .OrderDescending(StringComparer.Ordinal)
            .Skip(keep)
            .ToList();
        foreach (var file in old)
        {
            File.Delete(file);
            output.WriteLine($"Deleted old backup {file}.");
        }
    }

    private static async Task<BackupEntry> WriteFileAsync(TarWriter tar, string path, string name, CancellationToken ct)
    {
        await using var stream = File.OpenRead(path);
        using var hashing = new HashingReadStream(stream, stream.Length);
        await tar.WriteEntryAsync(new PaxTarEntry(TarEntryType.RegularFile, name) { DataStream = hashing, Mode = PrivateMode, ModificationTime = File.GetLastWriteTimeUtc(path) }, ct);
        return new BackupEntry(name, hashing.BytesRead, Convert.ToHexStringLower(hashing.GetHash()));
    }

    private static async Task<(long, string)> HashEntryAsync(Stream data, string? extractTo, CancellationToken ct)
    {
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        await using var target = extractTo is null ? null : CreatePrivateFile(extractTo);
        var buffer = new byte[81920];
        long size = 0;
        int read;
        while ((read = await data.ReadAsync(buffer, ct)) > 0)
        {
            hash.AppendData(buffer, 0, read);
            if (target is not null)
            {
                await target.WriteAsync(buffer.AsMemory(0, read), ct);
            }
            size += read;
        }
        return (size, Convert.ToHexStringLower(hash.GetHashAndReset()));
    }

    private static bool IsAllowedEntry(string name)
    {
        if (name is ManifestPath or DatabasePath)
        {
            return true;
        }
        if (name.StartsWith(KeysPrefix, StringComparison.Ordinal))
        {
            return KeyFileName().IsMatch(name[KeysPrefix.Length..]);
        }
        if (name.StartsWith(ObjectsPrefix, StringComparison.Ordinal))
        {
            try
            {
                StorageKeys.Validate(name[ObjectsPrefix.Length..]);
                return true;
            }
            catch (ArgumentException)
            {
                return false;
            }
        }
        return false;
    }

    private string CreateWorkDir(string kind) =>
        CreatePrivateDirectory(Path.Combine(Directory.CreateDirectory(Path.Combine(dataDir, "temp")).FullName, $"{kind}-{Guid.NewGuid():N}"));

    private static string CreatePrivateDirectory(string path) =>
        (OperatingSystem.IsWindows()
            ? Directory.CreateDirectory(path)
            : Directory.CreateDirectory(path, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute)).FullName;

    private static FileStream CreatePrivateFile(string path)
    {
        var o = new FileStreamOptions { Mode = FileMode.CreateNew, Access = FileAccess.Write, Options = FileOptions.Asynchronous };
        if (!OperatingSystem.IsWindows())
        {
            o.UnixCreateMode = PrivateMode;
        }
        return new FileStream(path, o);
    }

    private const UnixFileMode PrivateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;

    private static string Describe(BackupCounts c) =>
        $"{c.Users:N0} user(s), {c.Files:N0} file(s), {c.Shares:N0} share link(s), {c.Objects:N0} object(s)";

    private static string ConnectionString(string path, SqliteOpenMode mode = SqliteOpenMode.ReadWriteCreate) =>
        new SqliteConnectionStringBuilder { DataSource = path, Mode = mode, Pooling = false }.ToString();

    private static AvenvailDbContext Open(string path) =>
        new(new DbContextOptionsBuilder<AvenvailDbContext>().UseSqlite(ConnectionString(path)).Options);

    private static void TryDelete(string path)
    {
        try
        {
            File.Delete(path);
        }
        catch (IOException)
        {
        }
    }

    private static void TryDeleteDirectory(string path)
    {
        try
        {
            Directory.Delete(path, recursive: true);
        }
        catch (IOException)
        {
        }
    }

    [GeneratedRegex(@"^[A-Za-z0-9_-][A-Za-z0-9._-]*\z")]
    private static partial Regex KeyFileName();

    [GeneratedRegex(@"^avenvail-backup-\d{8}T\d{6}Z\.tar\z")]
    private static partial Regex BackupFileName();
}

/// <summary>Hashes what it reads and reports a fixed length up front, so TarWriter can size an entry from a non-seekable source.</summary>
internal sealed class HashingReadStream(Stream inner, long length) : Stream
{
    private readonly IncrementalHash _hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);

    public long BytesRead { get; private set; }

    public byte[] GetHash() => _hash.GetHashAndReset();

    public override bool CanRead => true;
    public override bool CanSeek => true;
    public override bool CanWrite => false;
    public override long Length => length;

    public override long Position
    {
        get => BytesRead;
        set => Seek(value, SeekOrigin.Begin);
    }

    public override int Read(byte[] buffer, int offset, int count) => Read(buffer.AsSpan(offset, count));

    public override int Read(Span<byte> buffer)
    {
        var max = (int)Math.Min(buffer.Length, length - BytesRead);
        if (max <= 0)
        {
            return 0;
        }
        var read = inner.Read(buffer[..max]);
        _hash.AppendData(buffer[..read]);
        BytesRead += read;
        return read;
    }

    public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
    {
        var max = (int)Math.Min(buffer.Length, length - BytesRead);
        if (max <= 0)
        {
            return 0;
        }
        var read = await inner.ReadAsync(buffer[..max], cancellationToken);
        _hash.AppendData(buffer.Span[..read]);
        BytesRead += read;
        return read;
    }

    public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
        ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

    public override long Seek(long offset, SeekOrigin origin)
    {
        var target = origin switch
        {
            SeekOrigin.Begin => offset,
            SeekOrigin.Current => BytesRead + offset,
            _ => length + offset,
        };
        return target == BytesRead ? BytesRead : throw new NotSupportedException();
    }

    public override void Flush()
    {
    }

    public override void SetLength(long value) => throw new NotSupportedException();

    public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            _hash.Dispose();
        }
        base.Dispose(disposing);
    }
}
