using System.Text.Json;
using Microsoft.Extensions.Options;
using Avenvail.Api.Configuration;

namespace Avenvail.Api.Imports.Zipline;

/// <summary>The parts of a Zipline export an import uses. Password hashes, tokens, environment and settings beyond routes are never kept.</summary>
public sealed record ZiplineSnapshot(
    string Version,
    string FilesRoute,
    string UrlsRoute,
    bool Extensionless,
    IReadOnlyList<string> Domains,
    IReadOnlyList<ZiplineUser> Users,
    IReadOnlyList<ZiplineFolder> Folders,
    IReadOnlyList<ZiplineFile> Files,
    IReadOnlyList<ZiplineTag> Tags,
    IReadOnlyList<ZiplineUrl> Urls);

public sealed record ZiplineUser(string Id, string Username, bool ViewEnabled);

public sealed record ZiplineFolder(string Id, string Name, string UserId, string? ParentId, DateTime CreatedAt);

public sealed record ZiplineFile(
    string Id, string Name, string? OriginalName, long Size, string Type, DateTime CreatedAt, DateTime? DeletesAt,
    long Views, long? MaxViews, bool Favorite, bool HasPassword, string? UserId, string? FolderId);

public sealed record ZiplineTag(string Name, string UserId, IReadOnlyList<string> Files);

public sealed record ZiplineUrl(
    string Id, string Code, string? Vanity, string Destination, long? MaxViews, bool HasPassword, bool Enabled, string? UserId, DateTime CreatedAt);

public sealed record ZiplineExportUser(string Id, string Username, int Files, long Bytes, int Folders, int Urls);

public sealed record ZiplineExportSummary(
    Guid ExportId, string Version, string FilesRoute, string UrlsRoute, bool Extensionless, IReadOnlyList<string> Domains, IReadOnlyList<ZiplineExportUser> Users);

/// <summary>
/// Reads uploaded Zipline exports into <see cref="ZiplineSnapshot"/>s kept under the data directory's temp folder: one per
/// upload until a run is created from it, then one per run until its scan ends. The export itself is never written.
/// </summary>
public sealed class ZiplineExports(IOptions<AvenvailOptions> options, ILogger<ZiplineExports> logger)
{
    public static readonly Version MinimumVersion = new(4, 4, 0);
    private static readonly TimeSpan UploadLifetime = TimeSpan.FromDays(1);

    private string Directory => Path.Combine(options.Value.DataDirectory, "temp", "imports");

    private string UploadPath(Guid id) => Path.Combine(Directory, $"zipline-{id:N}.json");

    private string RunPath(Guid runId) => Path.Combine(Directory, $"run-{runId:N}.json");

    public async Task<ZiplineExportSummary> ReadAsync(Stream body, CancellationToken ct)
    {
        Prune();
        ExportDto? export;
        try
        {
            export = await JsonSerializer.DeserializeAsync<ExportDto>(body, JsonSerializerOptions.Web, ct);
        }
        catch (JsonException e)
        {
            throw new ImportSourceException("zipline_export_invalid", $"That isn't a Zipline export: {e.Message}");
        }
        var snapshot = Snapshot(export);
        var id = Guid.NewGuid();
        System.IO.Directory.CreateDirectory(Directory);
        await WriteAsync(UploadPath(id), snapshot, ct);
        return Summarize(id, snapshot);
    }

    public static ZiplineSnapshot Snapshot(ExportDto? export)
    {
        if (export?.Versions?.Export is not { } format || export.Data is not { } data)
        {
            throw new ImportSourceException("zipline_export_invalid", "That isn't a Zipline export.");
        }
        if (format != "4")
        {
            throw new ImportSourceException("zipline_version", $"Avenvail reads Zipline exports in format 4, not {format}.");
        }
        if (ParseVersion(export.Versions.Zipline) is not { } version || version < MinimumVersion)
        {
            throw new ImportSourceException("zipline_version", $"Avenvail imports exports from Zipline {MinimumVersion.ToString(3)} or later. Upgrade Zipline and export again.");
        }
        var settings = data.Settings ?? new SettingsDto();
        var domains = (settings.Domains ?? []).Append(settings.CoreDefaultDomain)
            .Select(LegacyHostnames.Normalize).OfType<string>().Distinct().ToList();
        try
        {
            return new ZiplineSnapshot(
                export.Versions.Zipline!,
                Route(settings.FilesRoute, "/u"),
                Route(settings.UrlsRoute, "/go"),
                settings.FilesExtensionlessUrls ?? false,
                domains,
                [.. (data.Users ?? []).Select(u => new ZiplineUser(Required(u.Id), Required(u.Username), u.View?.Enabled ?? false))],
                [.. (data.Folders ?? []).Select(f => new ZiplineFolder(Required(f.Id), Required(f.Name), Required(f.UserId), f.ParentId, Utc(f.CreatedAt)))],
                [.. (data.Files ?? []).Select(f => new ZiplineFile(
                    Required(f.Id), Required(f.Name), f.OriginalName, f.Size, f.Type ?? "application/octet-stream", Utc(f.CreatedAt),
                    f.DeletesAt is { } d ? Utc(d) : null, f.Views, f.MaxViews, f.Favorite, !string.IsNullOrEmpty(f.Password), f.UserId, f.FolderId))],
                [.. (data.UserTags ?? []).Select(t => new ZiplineTag(Required(t.Name), Required(t.UserId), t.Files ?? []))],
                [.. (data.Urls ?? []).Select(u => new ZiplineUrl(
                    Required(u.Id), Required(u.Code), u.Vanity, Required(u.Destination), u.MaxViews, !string.IsNullOrEmpty(u.Password),
                    u.Enabled ?? true, u.UserId, Utc(u.CreatedAt)))]);
        }
        catch (ArgumentException e)
        {
            throw new ImportSourceException("zipline_export_invalid", $"The export is incomplete: {e.Message}");
        }
    }

    public static Version? ParseVersion(string? value)
    {
        var core = value?.Trim().TrimStart('v').Split('-', '+')[0];
        return Version.TryParse(core, out var version) ? version : null;
    }

    private static string Route(string? route, string fallback)
    {
        var value = string.IsNullOrWhiteSpace(route) ? fallback : route.Trim();
        return value.StartsWith('/') ? value : "/" + value;
    }

    private static string Required(string? value) =>
        string.IsNullOrEmpty(value) ? throw new ArgumentException("a required value is missing") : value;

    private static DateTime Utc(DateTime value) => value.Kind switch
    {
        DateTimeKind.Utc => value,
        DateTimeKind.Local => value.ToUniversalTime(),
        _ => DateTime.SpecifyKind(value, DateTimeKind.Utc),
    };

    public static ZiplineExportSummary Summarize(Guid id, ZiplineSnapshot s) =>
        new(id, s.Version, s.FilesRoute, s.UrlsRoute, s.Extensionless, s.Domains,
            [.. s.Users.Select(u => new ZiplineExportUser(u.Id, u.Username,
                s.Files.Count(f => f.UserId == u.Id), s.Files.Where(f => f.UserId == u.Id).Sum(f => f.Size),
                s.Folders.Count(f => f.UserId == u.Id), s.Urls.Count(x => x.UserId == u.Id)))]);

    public async Task<ZiplineSnapshot?> LoadUploadAsync(Guid id, CancellationToken ct) => await LoadAsync(UploadPath(id), ct);

    public async Task<ZiplineSnapshot?> LoadRunAsync(Guid runId, CancellationToken ct) => await LoadAsync(RunPath(runId), ct);

    /// <summary>Moves an uploaded snapshot to a run, which keeps it until its scan ends.</summary>
    public void AssignToRun(Guid exportId, Guid runId)
    {
        System.IO.Directory.CreateDirectory(Directory);
        File.Move(UploadPath(exportId), RunPath(runId), overwrite: true);
    }

    public void DeleteRun(Guid runId) => Delete(RunPath(runId));

    private void Delete(string path)
    {
        try
        {
            File.Delete(path);
        }
        catch (IOException e)
        {
            logger.LogWarning(e, "Could not delete {Path}", path);
        }
    }

    /// <summary>Removes uploads no run was created from.</summary>
    private void Prune()
    {
        if (!System.IO.Directory.Exists(Directory))
        {
            return;
        }
        foreach (var file in System.IO.Directory.EnumerateFiles(Directory, "zipline-*.json"))
        {
            if (File.GetLastWriteTimeUtc(file) < DateTime.UtcNow - UploadLifetime)
            {
                Delete(file);
            }
        }
    }

    private static async Task WriteAsync(string path, ZiplineSnapshot snapshot, CancellationToken ct)
    {
        var temp = path + ".tmp";
        await using (var stream = File.Create(temp))
        {
            await JsonSerializer.SerializeAsync(stream, snapshot, JsonSerializerOptions.Web, ct);
        }
        File.Move(temp, path, overwrite: true);
    }

    private static async Task<ZiplineSnapshot?> LoadAsync(string path, CancellationToken ct)
    {
        if (!File.Exists(path))
        {
            return null;
        }
        await using var stream = File.OpenRead(path);
        return await JsonSerializer.DeserializeAsync<ZiplineSnapshot>(stream, JsonSerializerOptions.Web, ct);
    }

    public sealed class ExportDto
    {
        public VersionsDto? Versions { get; set; }
        public DataDto? Data { get; set; }
    }

    public sealed class VersionsDto
    {
        public string? Zipline { get; set; }
        public string? Export { get; set; }
    }

    public sealed class DataDto
    {
        public SettingsDto? Settings { get; set; }
        public List<UserDto>? Users { get; set; }
        public List<TagDto>? UserTags { get; set; }
        public List<FolderDto>? Folders { get; set; }
        public List<UrlDto>? Urls { get; set; }
        public List<FileDto>? Files { get; set; }
    }

    public sealed class SettingsDto
    {
        public string? FilesRoute { get; set; }
        public string? UrlsRoute { get; set; }
        public bool? FilesExtensionlessUrls { get; set; }
        public List<string>? Domains { get; set; }
        public string? CoreDefaultDomain { get; set; }
    }

    public sealed class UserDto
    {
        public string? Id { get; set; }
        public string? Username { get; set; }
        public ViewDto? View { get; set; }
    }

    public sealed class ViewDto
    {
        public bool? Enabled { get; set; }
    }

    public sealed class TagDto
    {
        public string? Name { get; set; }
        public string? UserId { get; set; }
        public List<string>? Files { get; set; }
    }

    public sealed class FolderDto
    {
        public string? Id { get; set; }
        public DateTime CreatedAt { get; set; }
        public string? Name { get; set; }
        public string? UserId { get; set; }
        public string? ParentId { get; set; }
    }

    public sealed class UrlDto
    {
        public string? Id { get; set; }
        public DateTime CreatedAt { get; set; }
        public string? Code { get; set; }
        public string? Vanity { get; set; }
        public string? Destination { get; set; }
        public long? MaxViews { get; set; }
        public string? Password { get; set; }
        public bool? Enabled { get; set; }
        public string? UserId { get; set; }
    }

    public sealed class FileDto
    {
        public string? Id { get; set; }
        public DateTime CreatedAt { get; set; }
        public DateTime? DeletesAt { get; set; }
        public string? Name { get; set; }
        public string? OriginalName { get; set; }
        public long Size { get; set; }
        public string? Type { get; set; }
        public long Views { get; set; }
        public long? MaxViews { get; set; }
        public bool Favorite { get; set; }
        public string? Password { get; set; }
        public string? UserId { get; set; }
        public string? FolderId { get; set; }
    }
}
