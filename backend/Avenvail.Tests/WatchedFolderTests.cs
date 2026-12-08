using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Avenvail.Api.Data;
using Avenvail.Api.Jobs;
using Avenvail.Api.Watching;

namespace Avenvail.Tests;

public sealed class WatchedFolderTests : IDisposable
{
    private readonly string _root;
    private readonly AvenvailFactory _factory;
    private string? _cookie;

    public WatchedFolderTests()
    {
        _root = Directory.CreateTempSubdirectory("avenvail-watch-root-").FullName;
        _factory = new AvenvailFactory
        {
            Settings = new Dictionary<string, string>
            {
                ["Avenvail:WatchedFolders:Roots:0"] = _root,
                ["Avenvail:WatchedFolders:SettleTime"] = "00:00:05",
            },
        };
    }

    public void Dispose()
    {
        _factory.Dispose();
        Directory.Delete(_root, recursive: true);
    }

    private static readonly DateTime Settled = DateTime.UtcNow.AddMinutes(-5);

    private string Write(string relative, string content = "hello", DateTime? modified = null)
    {
        var path = Path.Combine(_root, relative);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, content);
        File.SetLastWriteTimeUtc(path, modified ?? Settled);
        return path;
    }

    private async Task<HttpResponseMessage> SendAsync(HttpMethod method, string path, object? body = null, string? cookie = null)
    {
        _cookie ??= await _factory.LoginAsync();
        using var client = _factory.AnonymousClient();
        return await client.SendAsync(AvenvailFactory.SameOrigin(method, path, body is null ? null : JsonContent.Create(body), cookie ?? _cookie));
    }

    private async Task<JsonElement> JsonAsync(HttpMethod method, string path, object? body = null, HttpStatusCode expect = HttpStatusCode.OK)
    {
        var response = await SendAsync(method, path, body);
        Assert.Equal(expect, response.StatusCode);
        return await response.Content.ReadFromJsonAsync<JsonElement>();
    }

    private async Task<Guid> WatchAsync(string path = "inbox", string afterImport = "delete", string? target = "Phone", bool keepSubfolders = true, bool skipDuplicates = true)
    {
        var created = await JsonAsync(HttpMethod.Post, "/api/v1/watched-folders",
            new { root = _root, path, ownerId = _factory.AdminId(), targetFolderName = target, keepSubfolders, afterImport, skipDuplicates, intakeMode = "bypass" },
            HttpStatusCode.Created);
        await RunJobsAsync();
        return created.GetProperty("id").GetGuid();
    }

    private async Task CheckAsync()
    {
        using (var scope = _factory.Services.CreateScope())
        {
            await scope.ServiceProvider.GetRequiredService<WatchedFolders>().CheckAsync(DateTime.UtcNow, CancellationToken.None);
        }
        await RunJobsAsync();
    }

    private async Task RunJobsAsync()
    {
        var runner = _factory.Services.GetRequiredService<JobRunner>();
        while (await runner.ClaimAsync("test", CancellationToken.None) is { } job)
        {
            await runner.RunAsync(job, CancellationToken.None);
        }
    }

    private async Task<T> WithDb<T>(Func<AvenvailDbContext, Task<T>> action)
    {
        using var scope = _factory.Services.CreateScope();
        return await action(scope.ServiceProvider.GetRequiredService<AvenvailDbContext>());
    }

    private Task<List<StoredFile>> FilesAsync() =>
        WithDb(db => db.Files.AsNoTracking().Where(f => f.State == FileState.Active).OrderBy(f => f.DisplayName).ToListAsync());

    private Task<string> PathOfAsync(Guid? folderId) => WithDb(async db =>
    {
        var parts = new List<string>();
        while (folderId is { } id)
        {
            var folder = await db.Folders.AsNoTracking().SingleAsync(f => f.Id == id);
            parts.Insert(0, folder.Name);
            folderId = folder.ParentId;
        }
        return string.Join('/', parts);
    });

    [Fact]
    public async Task New_files_go_into_the_library_with_their_subfolders_and_are_deleted()
    {
        Directory.CreateDirectory(Path.Combine(_root, "inbox"));
        await WatchAsync();
        var top = Write("inbox/one.txt", "one");
        var nested = Write("inbox/Camera/2026/two.txt", "two");

        await CheckAsync();

        var files = await FilesAsync();
        Assert.Equal(["one.txt", "two.txt"], files.Select(f => f.DisplayName));
        Assert.Equal("Phone", await PathOfAsync(files[0].FolderId));
        Assert.Equal("Phone/Camera/2026", await PathOfAsync(files[1].FolderId));
        Assert.False(File.Exists(top));
        Assert.False(File.Exists(nested));

        var list = await JsonAsync(HttpMethod.Get, "/api/v1/watched-folders");
        var item = list.GetProperty("items")[0];
        Assert.Equal(2, item.GetProperty("importedCount").GetInt32());
        Assert.Equal("inbox", item.GetProperty("name").GetString());
        Assert.Equal(JsonValueKind.Null, item.GetProperty("error").ValueKind);
    }

    [Fact]
    public async Task The_watched_folder_is_created_when_missing()
    {
        await WatchAsync("phone/camera");
        Assert.True(Directory.Exists(Path.Combine(_root, "phone", "camera")));
    }

    [Fact]
    public async Task Files_still_changing_hidden_files_and_partial_downloads_are_left_alone()
    {
        await WatchAsync();
        var fresh = Write("inbox/fresh.txt", "fresh", DateTime.UtcNow);
        var hidden = Write("inbox/.syncthing.photo.jpg.tmp", "hidden");
        var partial = Write("inbox/video.mp4.part", "partial");
        var inHidden = Write("inbox/.stversions/old.txt", "old");

        await CheckAsync();

        Assert.Empty(await FilesAsync());
        Assert.True(File.Exists(fresh) && File.Exists(hidden) && File.Exists(partial) && File.Exists(inHidden));

        File.SetLastWriteTimeUtc(fresh, Settled);
        await CheckAsync();
        Assert.Equal("fresh.txt", Assert.Single(await FilesAsync()).DisplayName);
    }

    [Fact]
    public async Task Move_puts_imported_files_in_the_done_folder()
    {
        await WatchAsync(afterImport: "move", target: null);
        Write("inbox/sub/a.txt", "first");
        Write("inbox/.avenvail-done/sub/a.txt", "earlier");

        await CheckAsync();

        var file = Assert.Single(await FilesAsync());
        Assert.Equal("sub", await PathOfAsync(file.FolderId));
        Assert.Equal("first", File.ReadAllText(Path.Combine(_root, "inbox/.avenvail-done/sub/a (2).txt")));
        Assert.False(File.Exists(Path.Combine(_root, "inbox/sub/a.txt")));
    }

    [Fact]
    public async Task Keep_leaves_files_and_imports_them_again_only_when_they_change()
    {
        await WatchAsync(afterImport: "keep", keepSubfolders: false, skipDuplicates: false);
        var path = Write("inbox/sub/notes.txt", "v1");

        await CheckAsync();
        await CheckAsync();

        var file = Assert.Single(await FilesAsync());
        Assert.Equal("Phone", await PathOfAsync(file.FolderId));
        Assert.True(File.Exists(path));

        File.WriteAllText(path, "version two");
        File.SetLastWriteTimeUtc(path, Settled.AddMinutes(1));
        await CheckAsync();
        Assert.Equal(2, (await FilesAsync()).Count);

        File.Delete(path);
        await CheckAsync();
        Assert.Equal(0, await WithDb(db => db.WatchedFolderEntries.CountAsync()));
    }

    [Fact]
    public async Task Files_already_in_the_library_are_skipped_and_removed()
    {
        await WatchAsync();
        Write("inbox/first.txt", "same bytes");
        await CheckAsync();
        var again = Write("inbox/again.txt", "same bytes");

        await CheckAsync();

        Assert.Equal("first.txt", Assert.Single(await FilesAsync()).DisplayName);
        Assert.False(File.Exists(again));
        var item = (await JsonAsync(HttpMethod.Get, "/api/v1/watched-folders")).GetProperty("items")[0];
        Assert.Equal(1, item.GetProperty("skippedCount").GetInt32());
    }

    [Fact]
    public async Task Files_that_fail_stay_put_are_listed_and_can_be_retried()
    {
        var id = await WatchAsync();
        var big = Write("inbox/big.bin", new string('x', (int)_factory.MaxUploadBytes + 1));

        await CheckAsync();
        await CheckAsync();

        Assert.Empty(await FilesAsync());
        Assert.True(File.Exists(big));
        var problem = Assert.Single((await JsonAsync(HttpMethod.Get, $"/api/v1/watched-folders/{id}/problems")).EnumerateArray());
        Assert.Equal("big.bin", problem.GetProperty("path").GetString());
        Assert.Equal("too_large", problem.GetProperty("reason").GetString());
        Assert.Equal(1, (await JsonAsync(HttpMethod.Get, "/api/v1/watched-folders")).GetProperty("items")[0].GetProperty("failedCount").GetInt32());

        File.WriteAllText(big, "small now");
        File.SetLastWriteTimeUtc(big, Settled);
        Assert.Equal(HttpStatusCode.NoContent, (await SendAsync(HttpMethod.Post, $"/api/v1/watched-folders/{id}/retry")).StatusCode);
        await RunJobsAsync();
        Assert.Equal("big.bin", Assert.Single(await FilesAsync()).DisplayName);
        Assert.Empty((await JsonAsync(HttpMethod.Get, $"/api/v1/watched-folders/{id}/problems")).EnumerateArray());
    }

    [Fact]
    public async Task A_missing_folder_is_reported_and_recovers()
    {
        await WatchAsync();
        Directory.Delete(Path.Combine(_root, "inbox"));

        await CheckAsync();
        var item = (await JsonAsync(HttpMethod.Get, "/api/v1/watched-folders")).GetProperty("items")[0];
        Assert.Contains("no folder", item.GetProperty("error").GetString());

        Write("inbox/back.txt");
        await CheckAsync();
        item = (await JsonAsync(HttpMethod.Get, "/api/v1/watched-folders")).GetProperty("items")[0];
        Assert.Equal(JsonValueKind.Null, item.GetProperty("error").ValueKind);
        Assert.Single(await FilesAsync());
    }

    [Fact]
    public async Task Disabled_folders_and_disabled_owners_are_not_picked_up()
    {
        var id = await WatchAsync();
        Write("inbox/a.txt");
        await JsonAsync(HttpMethod.Put, $"/api/v1/watched-folders/{id}",
            new { root = _root, path = "inbox", ownerId = _factory.AdminId(), afterImport = "delete", intakeMode = "bypass", enabled = false });

        await CheckAsync();
        Assert.Empty(await FilesAsync());
    }

    [Fact]
    public async Task Paths_must_stay_inside_a_configured_root_and_not_overlap()
    {
        var outside = await SendAsync(HttpMethod.Post, "/api/v1/watched-folders", new { root = "/tmp", path = "", ownerId = _factory.AdminId() });
        Assert.Equal(HttpStatusCode.BadRequest, outside.StatusCode);
        Assert.Contains("watched_folder_root_unknown", await outside.Content.ReadAsStringAsync());

        var escape = await SendAsync(HttpMethod.Post, "/api/v1/watched-folders", new { root = _root, path = "../etc", ownerId = _factory.AdminId() });
        Assert.Equal(HttpStatusCode.BadRequest, escape.StatusCode);

        Directory.CreateDirectory(Path.Combine(_root, "real"));
        File.CreateSymbolicLink(Path.Combine(_root, "link"), Path.Combine(_root, "real"));
        var link = await SendAsync(HttpMethod.Post, "/api/v1/watched-folders", new { root = _root, path = "link/x", ownerId = _factory.AdminId() });
        Assert.Equal(HttpStatusCode.BadRequest, link.StatusCode);

        await WatchAsync("phone");
        var inside = await SendAsync(HttpMethod.Post, "/api/v1/watched-folders", new { root = _root, path = "phone/camera", ownerId = _factory.AdminId() });
        Assert.Equal(HttpStatusCode.Conflict, inside.StatusCode);
        var around = await SendAsync(HttpMethod.Post, "/api/v1/watched-folders", new { root = _root, path = "", ownerId = _factory.AdminId() });
        Assert.Equal(HttpStatusCode.Conflict, around.StatusCode);

        var badAction = await SendAsync(HttpMethod.Post, "/api/v1/watched-folders", new { root = _root, path = "other", ownerId = _factory.AdminId(), afterImport = "shred" });
        Assert.Equal(HttpStatusCode.BadRequest, badAction.StatusCode);
    }

    [Fact]
    public async Task Only_administrators_manage_watched_folders()
    {
        _factory.CreateUser("member");
        var cookie = await _factory.LoginAsync("member");
        Assert.Equal(HttpStatusCode.Forbidden, (await SendAsync(HttpMethod.Get, "/api/v1/watched-folders", cookie: cookie)).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await SendAsync(HttpMethod.Post, "/api/v1/watched-folders",
            new { root = _root, path = "x", ownerId = _factory.AdminId() }, cookie)).StatusCode);
    }

    [Fact]
    public async Task Files_go_to_the_chosen_owner()
    {
        var member = _factory.CreateUser("member");
        await JsonAsync(HttpMethod.Post, "/api/v1/watched-folders",
            new { root = _root, path = "theirs", ownerId = member, intakeMode = "bypass" }, HttpStatusCode.Created);
        Write("theirs/photo.txt");

        await CheckAsync();

        Assert.Equal(member, Assert.Single(await FilesAsync()).OwnerId);
    }
}
