using System.Formats.Tar;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Avenvail.Api.Configuration;
using Avenvail.Api.Maintenance;
using Avenvail.Api.Security;
using Avenvail.Api.Storage;

namespace Avenvail.Tests;

public sealed class BackupTests : IDisposable
{
    private readonly List<string> _dirs = [];
    private readonly StringWriter _output = new();

    public void Dispose()
    {
        foreach (var dir in _dirs)
        {
            try
            {
                Directory.Delete(dir, recursive: true);
            }
            catch (IOException)
            {
            }
        }
    }

    private string TempDir()
    {
        var dir = Directory.CreateTempSubdirectory("avenvail-backup-test-").FullName;
        _dirs.Add(dir);
        return dir;
    }

    private static AvenvailOptions Options(AvenvailFactory factory) => factory.Services.GetRequiredService<IOptions<AvenvailOptions>>().Value;

    private BackupService Service(AvenvailFactory factory, Func<Task>? afterSnapshot = null) =>
        new(factory.DataDir, factory.Services.GetRequiredService<IStorageProvider>(), Options(factory), _output) { AfterSnapshot = afterSnapshot };

    private BackupService LocalTarget(string dataDir) =>
        new(dataDir, new LocalStorageProvider(Path.Combine(dataDir, "blobs")), new AvenvailOptions { BaseUrl = AvenvailFactory.BaseUrl }, _output);

    private static async Task<JsonElement> UploadAsync(AvenvailFactory factory, string fileName, byte[] bytes)
    {
        using var client = factory.TokenClient();
        var file = new ByteArrayContent(bytes);
        file.Headers.ContentType = new MediaTypeHeaderValue("application/octet-stream");
        var response = await client.PostAsync("/api/v1/uploads", new MultipartFormDataContent { { file, "file", fileName } });
        Assert.True(response.StatusCode == HttpStatusCode.Created, await response.Content.ReadAsStringAsync());
        return await response.Content.ReadFromJsonAsync<JsonElement>();
    }

    private static byte[] Content(string marker) => Encoding.UTF8.GetBytes($"backup test content {marker} {Guid.NewGuid()}");

    private static string PathOf(JsonElement json, string property) => new Uri(json.GetProperty(property).GetString()!).PathAndQuery;

    private static async Task DeleteAsync(AvenvailFactory factory, JsonElement upload)
    {
        using var client = factory.TokenClient(factory.IssueToken([.. AvenvailClaims.AllScopes]));
        Assert.Equal(HttpStatusCode.NoContent, (await client.DeleteAsync($"/api/v1/files/{upload.GetProperty("id")}")).StatusCode);
        Assert.Equal(HttpStatusCode.NoContent, (await client.DeleteAsync($"/api/v1/trash/{upload.GetProperty("id")}")).StatusCode);
    }

    [Fact]
    public async Task Restore_into_a_fresh_installation_keeps_files_links_and_the_account()
    {
        var keep = Content("keep");
        var second = Content("second");
        string archive;
        JsonElement kept, other, deleted;
        string[] listedLinks;
        using (var source = new AvenvailFactory())
        {
            kept = await UploadAsync(source, "kept.png", keep);
            other = await UploadAsync(source, "notes.txt", second);
            deleted = await UploadAsync(source, "gone.txt", Content("gone"));
            await DeleteAsync(source, deleted);
            listedLinks = await ShareLinksAsync(source);
            archive = await Service(source).CreateAsync(TempDir() + "/", includeObjects: true, keep: null, CancellationToken.None);
        }

        await LocalTarget(TempDir()).VerifyAsync(archive, CancellationToken.None);

        var target = TempDir();
        var result = await LocalTarget(target).RestoreAsync(archive, force: false, CancellationToken.None);
        Assert.Empty(result.Problems);
        Assert.Equal(2, result.ObjectsWritten);
        Assert.Contains(PathOf(kept, "url"), _output.ToString(), StringComparison.Ordinal);

        using var restored = new AvenvailFactory(target) { SeedAdmin = false };
        using var anonymous = restored.AnonymousClient();
        Assert.Equal(keep, await anonymous.GetByteArrayAsync(PathOf(kept, "url")));
        Assert.Equal(second, await anonymous.GetByteArrayAsync(PathOf(other, "url")));
        Assert.Equal(HttpStatusCode.NotFound, (await anonymous.GetAsync(PathOf(deleted, "url"))).StatusCode);

        await restored.LoginAsync();
        Assert.Equal(listedLinks, await ShareLinksAsync(restored));
        var setup = await (await anonymous.GetAsync("/api/v1/setup")).Content.ReadFromJsonAsync<JsonElement>();
        Assert.False(setup.GetProperty("required").GetBoolean());
    }

    private static async Task<string[]> ShareLinksAsync(AvenvailFactory factory)
    {
        using var client = factory.TokenClient(factory.IssueToken([.. AvenvailClaims.AllScopes]));
        var list = await client.GetFromJsonAsync<JsonElement>("/api/v1/files");
        return [.. list.GetProperty("items").EnumerateArray().Select(f => f.GetProperty("shareUrl").GetString()!).Order(StringComparer.Ordinal)];
    }

    [Fact]
    public async Task A_file_deleted_while_the_backup_runs_is_restored_as_deleted()
    {
        var target = TempDir();
        string archive;
        JsonElement victim, survivor;
        using (var source = new AvenvailFactory())
        {
            victim = await UploadAsync(source, "victim.txt", Content("victim"));
            survivor = await UploadAsync(source, "survivor.txt", Content("survivor"));
            var service = Service(source, () => DeleteAsync(source, victim));
            archive = await service.CreateAsync(TempDir() + "/", includeObjects: true, keep: null, CancellationToken.None);
        }

        await LocalTarget(target).RestoreAsync(archive, force: false, CancellationToken.None);

        using var restored = new AvenvailFactory(target) { SeedAdmin = false };
        using var anonymous = restored.AnonymousClient();
        Assert.Equal(HttpStatusCode.NotFound, (await anonymous.GetAsync(PathOf(victim, "url"))).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await anonymous.GetAsync(PathOf(survivor, "url"))).StatusCode);
    }

    [Fact]
    public async Task Backup_refuses_when_an_object_is_missing()
    {
        using var source = new AvenvailFactory();
        await UploadAsync(source, "lost.txt", Content("lost"));
        File.Delete(source.StoredObjects().Single(f => !f.Contains(".staging", StringComparison.Ordinal)));
        var dir = TempDir();

        var e = await Assert.ThrowsAsync<BackupException>(() => Service(source).CreateAsync(dir + "/", true, null, CancellationToken.None));

        Assert.Contains("\"lost.txt\"", e.Message, StringComparison.Ordinal);
        Assert.Empty(Directory.EnumerateFiles(dir));
    }

    [Fact]
    public async Task Verify_rejects_a_changed_object()
    {
        string archive;
        using (var source = new AvenvailFactory())
        {
            await UploadAsync(source, "a.txt", Encoding.UTF8.GetBytes("ORIGINAL-CONTENT-0123456789"));
            archive = await Service(source).CreateAsync(TempDir() + "/", true, null, CancellationToken.None);
        }
        var bytes = await File.ReadAllBytesAsync(archive);
        var at = bytes.AsSpan().IndexOf("ORIGINAL"u8);
        "TAMPERED"u8.CopyTo(bytes.AsSpan(at));
        await File.WriteAllBytesAsync(archive, bytes);

        var e = await Assert.ThrowsAsync<BackupException>(() => LocalTarget(TempDir()).VerifyAsync(archive, CancellationToken.None));
        Assert.Contains("does not match its checksum", e.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Verify_rejects_entries_outside_the_backup_layout()
    {
        var archive = Path.Combine(TempDir(), "evil.tar");
        await using (var file = File.Create(archive))
        await using (var tar = new TarWriter(file, TarEntryFormat.Pax))
        {
            await tar.WriteEntryAsync(new PaxTarEntry(TarEntryType.RegularFile, "../escape") { DataStream = new MemoryStream([1]) });
        }

        var e = await Assert.ThrowsAsync<BackupException>(() => LocalTarget(TempDir()).VerifyAsync(archive, CancellationToken.None));
        Assert.Contains("unexpected entry", e.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Restore_refuses_while_Avenvail_is_running_on_the_data_directory()
    {
        string archive;
        using (var source = new AvenvailFactory())
        {
            archive = await Service(source).CreateAsync(TempDir() + "/", true, null, CancellationToken.None);
        }
        using var running = new AvenvailFactory();
        _ = running.Services;

        await Assert.ThrowsAsync<DataDirectoryLockedException>(() => LocalTarget(running.DataDir).RestoreAsync(archive, true, CancellationToken.None));
    }

    [Fact]
    public async Task Restore_over_an_installation_needs_force_and_moves_the_old_database_aside()
    {
        string archive;
        JsonElement backedUp;
        using (var source = new AvenvailFactory())
        {
            backedUp = await UploadAsync(source, "old.txt", Content("old"));
            archive = await Service(source).CreateAsync(TempDir() + "/", true, null, CancellationToken.None);
        }
        var target = TempDir();
        JsonElement newer;
        using (var existing = new AvenvailFactory(target) { KeepData = true })
        {
            newer = await UploadAsync(existing, "new.txt", Content("new"));
        }

        var e = await Assert.ThrowsAsync<BackupException>(() => LocalTarget(target).RestoreAsync(archive, false, CancellationToken.None));
        Assert.Contains("--force", e.Message, StringComparison.Ordinal);

        await LocalTarget(target).RestoreAsync(archive, true, CancellationToken.None);
        var aside = Assert.Single(Directory.EnumerateDirectories(target, "pre-restore-*"));
        Assert.True(File.Exists(Path.Combine(aside, "db", "avenvail.db")));

        using var restored = new AvenvailFactory(target) { SeedAdmin = false };
        using var anonymous = restored.AnonymousClient();
        Assert.Equal(HttpStatusCode.OK, (await anonymous.GetAsync(PathOf(backedUp, "url"))).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await anonymous.GetAsync(PathOf(newer, "url"))).StatusCode);
    }

    [Fact]
    public async Task Backup_into_a_folder_keeps_only_the_newest()
    {
        var dir = TempDir();
        foreach (var old in new[] { "20200101T000000Z", "20200102T000000Z" })
        {
            await File.WriteAllTextAsync(Path.Combine(dir, $"{BackupService.FilePrefix}{old}.tar"), "old");
        }
        await File.WriteAllTextAsync(Path.Combine(dir, "unrelated.tar"), "keep me");
        using var source = new AvenvailFactory();

        var created = await Service(source).CreateAsync(dir, true, keep: 2, CancellationToken.None);

        Assert.Equal(
            new[] { $"{BackupService.FilePrefix}20200102T000000Z.tar", Path.GetFileName(created), "unrelated.tar" },
            Directory.EnumerateFiles(dir).Select(f => Path.GetFileName(f)!).Order(StringComparer.Ordinal).ToArray());
    }

    [Fact]
    public async Task Admin_commands_back_up_verify_and_restore()
    {
        var dir = TempDir();
        string archive;
        using (var source = new AvenvailFactory())
        {
            await UploadAsync(source, "cli.txt", Content("cli"));
            Assert.Equal(0, await Api.Auth.AdminCommands.RunAsync(source.Services, source.DataDir, ["admin", "backup", dir, "--keep", "3"], _output));
            archive = Assert.Single(Directory.EnumerateFiles(dir));
            Assert.Equal(0, await Api.Auth.AdminCommands.RunAsync(source.Services, source.DataDir, ["admin", "verify-backup", archive], _output));
            Assert.Equal(2, await Api.Auth.AdminCommands.RunAsync(source.Services, source.DataDir, ["admin", "backup", dir, "--bogus"], _output));
            Assert.Equal(1, await Api.Auth.AdminCommands.RunAsync(source.Services, source.DataDir, ["admin", "restore", archive, "--force"], _output));
            Assert.Contains("Avenvail is running", _output.ToString(), StringComparison.Ordinal);
        }
        if (!OperatingSystem.IsWindows())
        {
            Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(archive));
        }
    }

    [Fact]
    public async Task S3_backup_with_blobs_restores_onto_local_storage()
    {
        if (S3TestEnvironment.Options is null)
        {
            return;
        }
        var prefix = $"backup-{Guid.NewGuid():N}";
        var bytes = Content("s3");
        string archive;
        JsonElement upload;
        try
        {
            await S3TestEnvironment.EnsureBucketAsync();
            using (var source = new AvenvailFactory { Settings = S3Settings(prefix) })
            {
                upload = await UploadAsync(source, "cloud.txt", bytes);
                archive = await Service(source).CreateAsync(TempDir() + "/", true, null, CancellationToken.None);
            }
        }
        finally
        {
            await S3TestEnvironment.DeletePrefixAsync(prefix);
        }

        var target = TempDir();
        await LocalTarget(target).RestoreAsync(archive, false, CancellationToken.None);

        using var restored = new AvenvailFactory(target) { SeedAdmin = false };
        using var anonymous = restored.AnonymousClient();
        Assert.Equal(bytes, await anonymous.GetByteArrayAsync(PathOf(upload, "url")));
    }

    [Fact]
    public async Task S3_backup_without_blobs_restores_against_the_same_bucket()
    {
        if (S3TestEnvironment.Options is null)
        {
            return;
        }
        var prefix = $"backup-{Guid.NewGuid():N}";
        try
        {
            await S3TestEnvironment.EnsureBucketAsync();
            var bytes = Content("bucket");
            string archive;
            JsonElement upload;
            using (var source = new AvenvailFactory { Settings = S3Settings(prefix) })
            {
                upload = await UploadAsync(source, "bucket.txt", bytes);
                archive = await Service(source).CreateAsync(TempDir() + "/", false, null, CancellationToken.None);
            }

            var target = TempDir();
            var o = S3TestEnvironment.Options;
            var s3 = new S3StorageProvider(new S3Options
            {
                ServiceUrl = o.ServiceUrl,
                Bucket = o.Bucket,
                Prefix = prefix,
                AccessKey = o.AccessKey,
                SecretKey = o.SecretKey,
                AllowInsecureHttp = true,
                ConditionalWrites = o.ConditionalWrites,
            });
            var result = await new BackupService(target, s3, new AvenvailOptions { BaseUrl = AvenvailFactory.BaseUrl }, _output)
                .RestoreAsync(archive, false, CancellationToken.None);
            Assert.Equal(0, result.ObjectsWritten);

            using var restored = new AvenvailFactory(target) { SeedAdmin = false, Settings = S3Settings(prefix) };
            using var anonymous = restored.AnonymousClient();
            Assert.Equal(bytes, await anonymous.GetByteArrayAsync(PathOf(upload, "url")));
        }
        finally
        {
            await S3TestEnvironment.DeletePrefixAsync(prefix);
        }
    }

    private static Dictionary<string, string> S3Settings(string prefix)
    {
        var o = S3TestEnvironment.Options!;
        return new Dictionary<string, string>
        {
            ["Avenvail:Storage:Provider"] = "s3",
            ["Avenvail:Storage:S3:ServiceUrl"] = o.ServiceUrl,
            ["Avenvail:Storage:S3:Region"] = o.Region,
            ["Avenvail:Storage:S3:Bucket"] = o.Bucket,
            ["Avenvail:Storage:S3:Prefix"] = prefix,
            ["Avenvail:Storage:S3:AccessKey"] = o.AccessKey,
            ["Avenvail:Storage:S3:SecretKey"] = o.SecretKey,
            ["Avenvail:Storage:S3:AllowInsecureHttp"] = "true",
            ["Avenvail:Storage:S3:ConditionalWrites"] = o.ConditionalWrites ? "true" : "false",
        };
    }

    [Fact]
    public void Hashes_match_sha256()
    {
        var data = RandomNumberGenerator.GetBytes(1000);
        using var stream = new HashingReadStream(new MemoryStream(data), data.Length);
        stream.CopyTo(Stream.Null);
        Assert.Equal(SHA256.HashData(data), stream.GetHash());
    }
}
