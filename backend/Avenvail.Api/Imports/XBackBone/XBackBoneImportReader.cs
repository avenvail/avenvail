using System.Data.Common;
using System.Globalization;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Options;
using MySqlConnector;
using Avenvail.Api.Configuration;

namespace Avenvail.Api.Imports.XBackBone;

/// <summary>Where XBackBone's database is: an SQLite file under an import root, or a MySQL server.</summary>
public sealed record XBackBoneDatabaseSettings(
    string Type, string? Root = null, string? Path = null, string? Host = null, int Port = 3306, string? Database = null, string? User = null);

public sealed record XBackBoneSourceSettings(XBackBoneDatabaseSettings Database, SourceStorageSettings Storage);

public sealed record XBackBoneSecrets(string? DatabasePassword, StorageKeys? Storage);

public sealed record XBackBoneRunOptions(long UserId, string Visibility, IReadOnlyList<string> Hostnames, string BasePath);

public sealed record XBackBoneUser(long Id, string Username, string? UserCode, int Uploads);

public sealed record XBackBoneUpload(long Id, string Code, string Filename, string StoragePath, bool Published, DateTime? CreatedAt);

/// <summary>Reads an XBackBone 3.x database. Only the columns an import needs are selected; passwords and tokens never are.</summary>
public sealed class XBackBoneDatabase(FolderImportReader folders)
{
    private static readonly string[] UploadColumns = ["id", "user_id", "code", "filename", "storage_path", "published", "timestamp"];
    private static readonly string[] UserColumns = ["id", "username", "user_code"];

    /// <summary>The SQLite file a setting points at, checked to be a regular file inside its import root.</summary>
    public string ResolveFile(XBackBoneDatabaseSettings settings)
    {
        var relative = (settings.Path ?? "").Replace('\\', '/').Trim().Trim('/');
        var slash = relative.LastIndexOf('/');
        var directory = folders.ResolveDirectory(settings.Root ?? "", slash < 0 ? "" : relative[..slash]);
        var name = slash < 0 ? relative : relative[(slash + 1)..];
        if (name.Length == 0)
        {
            throw new ImportSourceException("xbackbone_database_missing", "Enter the path of XBackBone's database file inside the import root.");
        }
        string file;
        try
        {
            file = ImportPaths.Resolve(directory, name);
        }
        catch (ImportPaths.UnsafePathException e)
        {
            throw new ImportSourceException("path_unsafe", e.Message);
        }
        if (ImportPaths.Kind(file) != EntryKind.File)
        {
            throw new ImportSourceException("xbackbone_database_missing", "There is no database file at that path.");
        }
        foreach (var suffix in new[] { "-wal", "-journal" })
        {
            if (new FileInfo(file + suffix) is { Exists: true, Length: > 0 })
            {
                throw new ImportSourceException("xbackbone_snapshot_required", $"The database has changes in its {suffix} file that aren't in the main file yet. Make a snapshot with sqlite3 and import that.");
            }
        }
        return file;
    }

    /// <summary>Opens the database read-only. MySQL sessions use UTC and a read-only transaction over one consistent snapshot.</summary>
    public async Task<(DbConnection Connection, DbTransaction? Transaction)> OpenAsync(XBackBoneDatabaseSettings settings, string? password, CancellationToken ct)
    {
        DbConnection connection;
        if (settings.Type == "sqlite")
        {
            var file = ResolveFile(settings);
            connection = new SqliteConnection(new SqliteConnectionStringBuilder
            {
                DataSource = new Uri(file).AbsoluteUri + "?immutable=1",
                Mode = SqliteOpenMode.ReadOnly,
                Pooling = false,
            }.ConnectionString);
        }
        else if (settings.Type == "mysql")
        {
            connection = new MySqlConnection(new MySqlConnectionStringBuilder
            {
                Server = settings.Host,
                Port = (uint)settings.Port,
                Database = settings.Database,
                UserID = settings.User,
                Password = password ?? "",
                SslMode = MySqlSslMode.Preferred,
                ConnectionTimeout = 15,
                ConvertZeroDateTime = true,
                Pooling = false,
            }.ConnectionString);
        }
        else
        {
            throw new ImportSourceException("source_invalid", "Choose where XBackBone's database is.");
        }

        try
        {
            await connection.OpenAsync(ct);
            DbTransaction? transaction = null;
            if (connection is MySqlConnection)
            {
                await ExecuteAsync(connection, null, "SET SESSION time_zone = '+00:00'", ct);
                await ExecuteAsync(connection, null, "START TRANSACTION WITH CONSISTENT SNAPSHOT, READ ONLY", ct);
            }
            await CheckSchemaAsync(connection, transaction, ct);
            return (connection, transaction);
        }
        catch (DbException e)
        {
            await connection.DisposeAsync();
            throw new ImportSourceException("xbackbone_database_unreachable", $"Avenvail can't read the database: {e.Message}");
        }
        catch
        {
            await connection.DisposeAsync();
            throw;
        }
    }

    private static async Task CheckSchemaAsync(DbConnection connection, DbTransaction? transaction, CancellationToken ct)
    {
        foreach (var (table, required) in new[] { ("uploads", UploadColumns), ("users", UserColumns) })
        {
            HashSet<string> columns;
            try
            {
                columns = await ColumnsAsync(connection, transaction, table, ct);
            }
            catch (DbException)
            {
                columns = [];
            }
            if (!required.All(columns.Contains))
            {
                throw new ImportSourceException("xbackbone_database_invalid", "That isn't an XBackBone 3.x database. Avenvail reads the uploads and users tables of XBackBone 3.");
            }
        }
    }

    private static async Task<HashSet<string>> ColumnsAsync(DbConnection connection, DbTransaction? transaction, string table, CancellationToken ct)
    {
        await using var command = Command(connection, transaction, $"SELECT * FROM `{table}` LIMIT 0");
        await using var reader = await command.ExecuteReaderAsync(ct);
        return [.. Enumerable.Range(0, reader.FieldCount).Select(i => reader.GetName(i).ToLowerInvariant())];
    }

    public static async Task<List<XBackBoneUser>> UsersAsync(DbConnection connection, DbTransaction? transaction, CancellationToken ct)
    {
        var users = new List<XBackBoneUser>();
        await using var command = Command(connection, transaction,
            "SELECT `users`.`id`, `users`.`username`, `users`.`user_code`, COUNT(`uploads`.`id`) FROM `users` LEFT JOIN `uploads` ON `uploads`.`user_id` = `users`.`id` GROUP BY `users`.`id`, `users`.`username`, `users`.`user_code` ORDER BY `users`.`username`");
        await using var reader = await command.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct))
        {
            users.Add(new XBackBoneUser(
                Convert.ToInt64(reader.GetValue(0), CultureInfo.InvariantCulture),
                Text(reader, 1) ?? "",
                Text(reader, 2),
                Convert.ToInt32(reader.GetValue(3), CultureInfo.InvariantCulture)));
        }
        return users;
    }

    public static async Task<List<XBackBoneUpload>> UploadsAsync(DbConnection connection, DbTransaction? transaction, long userId, CancellationToken ct)
    {
        var uploads = new List<XBackBoneUpload>();
        await using var command = Command(connection, transaction,
            "SELECT `id`, `code`, `filename`, `storage_path`, `published`, `timestamp` FROM `uploads` WHERE `user_id` = @user ORDER BY `id`");
        Parameter(command, "@user", userId);
        await using var reader = await command.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct))
        {
            uploads.Add(new XBackBoneUpload(
                Convert.ToInt64(reader.GetValue(0), CultureInfo.InvariantCulture),
                Text(reader, 1) ?? "",
                Text(reader, 2) ?? "",
                Text(reader, 3) ?? "",
                !reader.IsDBNull(4) && Convert.ToInt64(reader.GetValue(4), CultureInfo.InvariantCulture) != 0,
                Timestamp(reader.IsDBNull(5) ? null : reader.GetValue(5))));
        }
        return uploads;
    }

    /// <summary>Tag names per upload. Tags arrived in XBackBone 3.1, so an older database has none.</summary>
    public static async Task<Dictionary<long, List<string>>> TagsAsync(DbConnection connection, DbTransaction? transaction, long userId, CancellationToken ct)
    {
        var tags = new Dictionary<long, List<string>>();
        try
        {
            await using var command = Command(connection, transaction,
                "SELECT `uploads_tags`.`upload_id`, `tags`.`name` FROM `uploads_tags` INNER JOIN `tags` ON `tags`.`id` = `uploads_tags`.`tag_id` INNER JOIN `uploads` ON `uploads`.`id` = `uploads_tags`.`upload_id` WHERE `uploads`.`user_id` = @user ORDER BY `tags`.`name`");
            Parameter(command, "@user", userId);
            await using var reader = await command.ExecuteReaderAsync(ct);
            while (await reader.ReadAsync(ct))
            {
                var id = Convert.ToInt64(reader.GetValue(0), CultureInfo.InvariantCulture);
                if (Text(reader, 1) is { Length: > 0 } name)
                {
                    (tags.TryGetValue(id, out var list) ? list : tags[id] = []).Add(name);
                }
            }
        }
        catch (DbException) when (tags.Count == 0)
        {
            return [];
        }
        return tags;
    }

    /// <summary>XBackBone writes CURRENT_TIMESTAMP, which is UTC in SQLite and in a MySQL session set to UTC.</summary>
    public static DateTime? Timestamp(object? value) => value switch
    {
        DateTime d when d > DateTime.MinValue => DateTime.SpecifyKind(d, DateTimeKind.Utc),
        string s when DateTime.TryParse(s, CultureInfo.InvariantCulture, DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal, out var d) => d,
        _ => null,
    };

    private static string? Text(DbDataReader reader, int i) => reader.IsDBNull(i) ? null : Convert.ToString(reader.GetValue(i), CultureInfo.InvariantCulture);

    private static DbCommand Command(DbConnection connection, DbTransaction? transaction, string sql)
    {
        var command = connection.CreateCommand();
        command.CommandText = sql;
        command.Transaction = transaction;
        return command;
    }

    private static void Parameter(DbCommand command, string name, object value)
    {
        var parameter = command.CreateParameter();
        parameter.ParameterName = name;
        parameter.Value = value;
        command.Parameters.Add(parameter);
    }

    private static async Task ExecuteAsync(DbConnection connection, DbTransaction? transaction, string sql, CancellationToken ct)
    {
        await using var command = Command(connection, transaction, sql);
        await command.ExecuteNonQueryAsync(ct);
    }
}

/// <summary>Imports one XBackBone 3.x user's uploads and tags from its database and file storage.</summary>
public sealed class XBackBoneImportReader(
    XBackBoneDatabase database,
    SourceStorage storage,
    ImportSecrets secrets,
    IOptions<AvenvailOptions> options) : IImportReader
{
    public const string KindName = "xbackbone";

    public string Kind => KindName;

    public bool Available => true;

    public static XBackBoneSourceSettings Settings(ImportSource source) =>
        JsonSerializer.Deserialize<XBackBoneSourceSettings>(source.Settings, JsonSerializerOptions.Web) ?? throw new ImportSourceException("source_invalid", "The source settings are missing.");

    public static XBackBoneRunOptions RunOptions(ImportRun run) =>
        JsonSerializer.Deserialize<XBackBoneRunOptions>(run.Options, JsonSerializerOptions.Web) ?? throw new ImportSourceException("source_invalid", "The import options are missing.");

    /// <summary>Whether running this source again needs credentials it no longer has.</summary>
    public static bool NeedsSecrets(ImportSource source)
    {
        var settings = Settings(source);
        return source.Secrets is null && (settings.Database.Type == "mysql" || settings.Storage.Type == "s3");
    }

    public async Task<List<XBackBoneUser>> InspectAsync(XBackBoneDatabaseSettings settings, string? password, CancellationToken ct)
    {
        var (connection, transaction) = await database.OpenAsync(settings, password, ct);
        await using (connection)
        {
            try
            {
                return await XBackBoneDatabase.UsersAsync(connection, transaction, ct);
            }
            catch (DbException e)
            {
                throw new ImportSourceException("xbackbone_database_unreachable", $"Avenvail can't read the database: {e.Message}");
            }
        }
    }

    public async IAsyncEnumerable<ScannedItem> ScanAsync(ImportRun run, [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken ct)
    {
        var settings = Settings(run.Source);
        var runOptions = RunOptions(run);
        var keys = secrets.Unprotect<XBackBoneSecrets>(run.Source);
        if (NeedsSecrets(run.Source))
        {
            throw new ImportSourceException("credentials_missing", "The credentials for this import were removed. Start a new import with them.");
        }
        var (user, uploads, tags) = await LoadAsync(settings.Database, keys?.DatabasePassword, runOptions.UserId, ct);

        var sizes = new Dictionary<string, long>(StringComparer.Ordinal);
        foreach (var directory in uploads.Where(u => SourceStorage.SafePath(u.StoragePath)).Select(u => Directory(u.StoragePath)).Distinct())
        {
            foreach (var (name, size) in await storage.ListAsync(settings.Storage, keys?.Storage, directory, ct))
            {
                sizes[name] = size;
            }
        }
        if (uploads.Count > 0 && !uploads.Any(u => sizes.ContainsKey(u.StoragePath)))
        {
            throw new ImportSourceException("storage_mismatch", $"Avenvail can't find {uploads[0].StoragePath} in that storage. Check the folder, or the bucket and prefix, XBackBone stored its uploads in.");
        }

        var withLinks = runOptions.Visibility == ImportVisibility.Links;
        var maxBytes = options.Value.MaxUploadBytes;
        foreach (var upload in uploads)
        {
            ct.ThrowIfCancellationRequested();
            var size = sizes.GetValueOrDefault(upload.StoragePath, -1);
            string? skip = !SourceStorage.SafePath(upload.StoragePath) ? "unsafe_path"
                : size < 0 ? "source_missing"
                : size > maxBytes ? "too_large"
                : null;
            string? privately = runOptions.Visibility == ImportVisibility.Private ? "private_option"
                : !upload.Published ? "unpublished"
                : null;
            var uploadTags = tags.GetValueOrDefault(upload.Id);
            var details = new ImportDetails(
                StorageName: upload.StoragePath,
                Tags: uploadTags is { Count: > 0 } ? uploadTags : null,
                Share: privately is null,
                Links: privately is null && withLinks ? Links(runOptions, user, upload) : null);
            var name = string.IsNullOrWhiteSpace(upload.Filename) ? upload.Code : upload.Filename;
            yield return new ScannedItem(ImportItemKind.File, upload.Id.ToString(CultureInfo.InvariantCulture), null, name, Math.Max(size, 0),
                upload.CreatedAt, upload.CreatedAt, skip, privately, details);
        }
    }

    private async Task<(XBackBoneUser User, List<XBackBoneUpload> Uploads, Dictionary<long, List<string>> Tags)> LoadAsync(
        XBackBoneDatabaseSettings settings, string? password, long userId, CancellationToken ct)
    {
        var (connection, transaction) = await database.OpenAsync(settings, password, ct);
        await using (connection)
        {
            try
            {
                var user = (await XBackBoneDatabase.UsersAsync(connection, transaction, ct)).FirstOrDefault(u => u.Id == userId)
                    ?? throw new ImportSourceException("xbackbone_user", "That XBackBone user isn't in the database.");
                var uploads = await XBackBoneDatabase.UploadsAsync(connection, transaction, userId, ct);
                var tags = await XBackBoneDatabase.TagsAsync(connection, transaction, userId, ct);
                return (user, uploads, tags);
            }
            catch (DbException e)
            {
                throw new ImportSourceException("xbackbone_database_unreachable", $"Avenvail can't read the database: {e.Message}");
            }
        }
    }

    private static string Directory(string storagePath) => storagePath.LastIndexOf('/') is var slash and >= 0 ? storagePath[..slash] : "";

    /// <summary>
    /// The extension XBackBone checks raw links against: PHP's pathinfo extension of the original file name, which is
    /// also the one its upload response put in links.
    /// </summary>
    public static string Extension(string filename) => filename.LastIndexOf('.') is var dot and >= 0 ? filename[(dot + 1)..] : "";

    /// <summary>
    /// The addresses XBackBone answered for an upload. It strips the last extension from the code segment before looking
    /// the code up, so a code with a dot only resolves with an extension after it. Any extension worked on the page; the
    /// file's own is the one links were shared with.
    /// </summary>
    public static List<LegacyPath> Links(XBackBoneRunOptions settings, XBackBoneUser user, XBackBoneUpload upload)
    {
        if (user.UserCode is not { } userCode || !SourceStorage.SafeName(userCode) || !SourceStorage.SafeName(upload.Code))
        {
            return [];
        }
        var ext = Extension(upload.Filename);
        var codes = new List<string>();
        if (!upload.Code.Contains('.'))
        {
            codes.Add(upload.Code);
        }
        if (!ext.Contains('/') && !ext.Any(char.IsControl))
        {
            codes.Add(upload.Code + "." + ext);
        }
        var prefix = settings.BasePath.TrimEnd('/') + "/" + userCode + "/";
        var paths = new List<(string Path, LegacyLinkTarget Target)>();
        foreach (var code in codes)
        {
            paths.Add((prefix + code, LegacyLinkTarget.Page));
            paths.Add((prefix + code + "/raw", LegacyLinkTarget.Raw));
            if (ext.Length > 0)
            {
                paths.Add((prefix + code + "/raw." + ext, LegacyLinkTarget.Raw));
            }
            paths.Add((prefix + code + "/download", LegacyLinkTarget.Download));
        }
        return [.. settings.Hostnames.SelectMany(h => paths.Where(p => p.Path.Length <= LegacyLinkModel.MaxPathLength).Select(p => new LegacyPath(h, p.Path, p.Target)))];
    }

    public async Task<SourceFile> OpenAsync(ImportSource source, ImportItem item, CancellationToken ct)
    {
        var details = ImportDetails.Parse(item.Details);
        if (details?.StorageName is not { } name)
        {
            throw new SourceItemException("unsafe_path", "The file's stored name isn't safe to read.");
        }
        var opened = await storage.OpenAsync(Settings(source).Storage, secrets.Unprotect<XBackBoneSecrets>(source)?.Storage, name, ct);
        if (opened.Size != item.Size)
        {
            await opened.Content.DisposeAsync();
            throw new SourceItemException("changed_since_scan", "The stored file changed after the scan. Import new files to pick it up.");
        }
        return opened;
    }
}
