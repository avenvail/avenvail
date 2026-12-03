using System.Diagnostics;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Avenvail.Api.Data;
using Avenvail.Api.Imports;
using Avenvail.Api.Jobs;
using Avenvail.Api.Live;

namespace Avenvail.Tests;

public sealed class ImportTests : IDisposable
{
    private readonly string _root;
    private readonly string _outside;
    private readonly AvenvailFactory _factory;
    private string? _cookie;

    public ImportTests()
    {
        _root = Directory.CreateTempSubdirectory("avenvail-import-root-").FullName;
        _outside = Directory.CreateTempSubdirectory("avenvail-import-outside-").FullName;
        _factory = new AvenvailFactory
        {
            Settings = new Dictionary<string, string>
            {
                ["Avenvail:Imports:Roots:0"] = _root,
                ["Avenvail:Imports:BatchItems"] = "3",
            },
        };
    }

    public void Dispose()
    {
        _factory.Dispose();
        Directory.Delete(_root, recursive: true);
        Directory.Delete(_outside, recursive: true);
    }

    private static readonly DateTime Old = new(2019, 5, 4, 3, 2, 1, DateTimeKind.Utc);

    private string Write(string relative, string content = "hello", DateTime? modified = null)
    {
        var path = Path.Combine(_root, relative);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, content);
        File.SetLastWriteTimeUtc(path, modified ?? Old);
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

    private async Task<Guid> ScanAsync(string path = "", string? folder = null, Guid? user = null)
    {
        var run = await JsonAsync(HttpMethod.Post, "/api/v1/imports",
            new { kind = "folder", folder = new { root = _root, path }, targetUserId = user ?? _factory.AdminId(), targetFolderName = folder },
            HttpStatusCode.Created);
        await RunJobsAsync();
        return run.GetProperty("id").GetGuid();
    }

    private async Task<Guid> ImportAsync(string path = "", string? folder = null, Guid? user = null)
    {
        var id = await ScanAsync(path, folder, user);
        await PostAsync($"/api/v1/imports/{id}/start");
        await RunJobsAsync();
        return id;
    }

    private async Task PostAsync(string path, HttpStatusCode expect = HttpStatusCode.NoContent) =>
        Assert.Equal(expect, (await SendAsync(HttpMethod.Post, path)).StatusCode);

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

    private Task<List<ImportItem>> ItemsAsync(Guid runId) =>
        WithDb(db => db.ImportItems.AsNoTracking().Where(i => i.RunId == runId).OrderBy(i => i.Sequence).ToListAsync());

    private Task<ImportRun> RunAsync(Guid runId) => WithDb(db => db.ImportRuns.AsNoTracking().SingleAsync(r => r.Id == runId));

    private Task<List<StoredFile>> FilesAsync() =>
        WithDb(db => db.Files.AsNoTracking().Where(f => f.State == FileState.Active).OrderBy(f => f.DisplayName).ToListAsync());

    private Task<List<Folder>> FoldersAsync() =>
        WithDb(db => db.Folders.AsNoTracking().Where(f => f.State == FolderState.Active).ToListAsync());

    [Fact]
    public async Task Folder_import_rebuilds_the_tree_and_keeps_dates()
    {
        Write("Screenshots/2019/one.png", "one");
        Write("Screenshots/two.txt", "two two", new DateTime(2020, 1, 2, 3, 4, 5, DateTimeKind.Utc));
        Write("top.txt", "top");
        Directory.CreateDirectory(Path.Combine(_root, "Empty"));
        Write(".hidden", "secret");
        Write(".git/config", "x");
        Write("Thumbs.db", "x");

        var id = await ScanAsync(folder: "Imported");
        var detail = await JsonAsync(HttpMethod.Get, $"/api/v1/imports/{id}");
        Assert.Equal("ready", detail.GetProperty("run").GetProperty("state").GetString());
        Assert.Equal(13, detail.GetProperty("bytesPlanned").GetInt64());
        Assert.Empty(await FilesAsync());

        using var live = _factory.Services.GetRequiredService<LiveEvents>().TryOpen(_factory.AdminId(), null, out _)!;
        await PostAsync($"/api/v1/imports/{id}/start");
        await RunJobsAsync();

        Assert.Equal(ImportRunState.Completed, (await RunAsync(id)).State);
        var changes = live.Drain().ToDictionary(e => e.Event, e => e.Data);
        Assert.Contains(id.ToString(), changes[LiveEventNames.ImportsChanged]);
        Assert.Contains("imported", changes[LiveEventNames.FilesChanged]);
        Assert.True(changes.ContainsKey(LiveEventNames.FoldersChanged));
        var items = await ItemsAsync(id);
        Assert.All(items, i => Assert.NotEqual(ImportItemState.Pending, i.State));
        Assert.Equal(["system_file", "system_file", "system_file"],
            items.Where(i => i.State == ImportItemState.Skipped).Select(i => i.Reason!).Order());

        var folders = await FoldersAsync();
        var imported = Assert.Single(folders, f => f.Name == "Imported" && f.ParentId == null);
        var screenshots = Assert.Single(folders, f => f.Name == "Screenshots");
        Assert.Equal(imported.Id, screenshots.ParentId);
        Assert.Equal(screenshots.Id, Assert.Single(folders, f => f.Name == "2019").ParentId);
        Assert.Equal(imported.Id, Assert.Single(folders, f => f.Name == "Empty").ParentId);

        var files = await FilesAsync();
        Assert.Equal(["one.png", "top.txt", "two.txt"], files.Select(f => f.DisplayName));
        var two = files.Single(f => f.DisplayName == "two.txt");
        Assert.Equal(new DateTime(2020, 1, 2, 3, 4, 5, DateTimeKind.Utc), two.CreatedAt);
        Assert.Equal(screenshots.Id, two.FolderId);
        Assert.Equal(Old, files.Single(f => f.DisplayName == "top.txt").CreatedAt);
        Assert.Equal(imported.Id, files.Single(f => f.DisplayName == "top.txt").FolderId);
        Assert.Equal(13, (await RunAsync(id)).BytesDone);

        Assert.Equal(0, await WithDb(db => db.OutboxEvents.CountAsync(e => e.Type == "file.uploaded")));
        Assert.Equal(0, await WithDb(db => db.Shares.CountAsync()));
        Assert.True(await WithDb(db => db.ProcessorRuns.AnyAsync(r => r.FileId == two.Id)));
        var search = await JsonAsync(HttpMethod.Get, "/api/v1/files?q=two");
        Assert.Equal("two.txt", Assert.Single(search.GetProperty("items").EnumerateArray()).GetProperty("name").GetString());
    }

    [Fact]
    public async Task Links_special_files_and_oversized_files_are_skipped()
    {
        Write("keep.txt");
        File.WriteAllBytes(Path.Combine(_root, "big.bin"), new byte[_factory.MaxUploadBytes + 1]);
        File.WriteAllText(Path.Combine(_outside, "secret.txt"), "outside");
        File.CreateSymbolicLink(Path.Combine(_root, "link.txt"), Path.Combine(_outside, "secret.txt"));
        Directory.CreateSymbolicLink(Path.Combine(_root, "linkdir"), _outside);
        Directory.CreateSymbolicLink(Path.Combine(_root, "loop"), _root);
        if (OperatingSystem.IsLinux())
        {
            using var mkfifo = Process.Start("mkfifo", Path.Combine(_root, "pipe"));
            await mkfifo.WaitForExitAsync();
        }

        var id = await ImportAsync();

        var items = await ItemsAsync(id);
        var reasons = items.ToDictionary(i => i.Key, i => i.Reason);
        Assert.Equal("too_large", reasons["big.bin"]);
        Assert.Equal("symlink", reasons["link.txt"]);
        Assert.Equal("symlink", reasons["linkdir"]);
        Assert.Equal("symlink", reasons["loop"]);
        if (OperatingSystem.IsLinux())
        {
            Assert.Equal("special_file", reasons["pipe"]);
        }
        Assert.Equal(["keep.txt"], (await FilesAsync()).Select(f => f.DisplayName));
    }

    [Theory]
    [InlineData("../", "import_path_unsafe")]
    [InlineData("a/../../x", "import_path_unsafe")]
    [InlineData("/etc", "import_path_unsafe")]
    [InlineData("missing", "import_path_missing")]
    [InlineData("through/inner", "import_path_unsafe")]
    public async Task Paths_must_stay_inside_the_root(string path, string code)
    {
        Directory.CreateDirectory(Path.Combine(_outside, "inner"));
        Directory.CreateSymbolicLink(Path.Combine(_root, "through"), _outside);
        var response = await SendAsync(HttpMethod.Post, "/api/v1/imports",
            new { kind = "folder", folder = new { root = _root, path }, targetUserId = _factory.AdminId() });
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Equal(code, (await response.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("code").GetString());
    }

    [Fact]
    public async Task Only_configured_roots_can_be_read()
    {
        var response = await SendAsync(HttpMethod.Post, "/api/v1/imports",
            new { kind = "folder", folder = new { root = _outside, path = "" }, targetUserId = _factory.AdminId() });
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Equal("import_root_unknown", (await response.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("code").GetString());
    }

    [Fact]
    public async Task Imports_are_for_administrators_only()
    {
        _factory.CreateUser("bob");
        var bob = await _factory.LoginAsync("bob");
        Assert.Equal(HttpStatusCode.Forbidden, (await SendAsync(HttpMethod.Get, "/api/v1/imports", cookie: bob)).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await SendAsync(HttpMethod.Post, "/api/v1/imports",
            new { kind = "folder", folder = new { root = _root, path = "" }, targetUserId = _factory.AdminId() }, bob)).StatusCode);
        using var token = _factory.TokenClient(_factory.IssueToken("files:read", "files:write", "upload:create"));
        Assert.Equal(HttpStatusCode.Forbidden, (await token.GetAsync("/api/v1/imports")).StatusCode);
    }

    [Fact]
    public async Task Importing_again_only_brings_new_files()
    {
        Write("a.txt", "a");
        Write("dir/b.txt", "b");
        Write("dir/c.txt", "c");
        var first = await ImportAsync();
        var source = (await RunAsync(first)).SourceId;
        Assert.Equal(3, (await FilesAsync()).Count);

        Write("new.txt", "new");
        Write("dir/b.txt", "changed", new DateTime(2024, 1, 1, 0, 0, 0, DateTimeKind.Utc));
        var c = (await FilesAsync()).Single(f => f.DisplayName == "c.txt");
        Assert.Equal(HttpStatusCode.NoContent, (await SendAsync(HttpMethod.Delete, $"/api/v1/files/{c.Id}")).StatusCode);

        var second = (await JsonAsync(HttpMethod.Post, $"/api/v1/imports/sources/{source}/runs", new { }, HttpStatusCode.Created)).GetProperty("id").GetGuid();
        await RunJobsAsync();
        Assert.Equal(source, (await RunAsync(second)).SourceId);
        var plan = (await ItemsAsync(second)).ToDictionary(i => i.Key, i => (i.Plan, i.Reason));
        Assert.Equal((ImportPlan.Skip, "already_imported"), plan["a.txt"]);
        Assert.Equal((ImportPlan.Skip, "changed_since_import"), plan["dir/b.txt"]);
        Assert.Equal((ImportPlan.Skip, "deleted_in_library"), plan["dir/c.txt"]);
        Assert.Equal((ImportPlan.Reuse, "already_imported"), plan["dir"]);
        Assert.Equal((ImportPlan.Import, null), plan["new.txt"]);

        await PostAsync($"/api/v1/imports/{second}/start");
        await RunJobsAsync();
        Assert.Equal(["a.txt", "b.txt", "new.txt"], (await FilesAsync()).Select(f => f.DisplayName));
        Assert.Single(await FoldersAsync());
        Assert.Equal(1, await WithDb(db => db.ImportSources.CountAsync()));
    }

    [Fact]
    public async Task Another_user_gets_their_own_copy()
    {
        Write("a.txt");
        await ImportAsync();
        var bob = _factory.CreateUser("bob");
        var id = await ImportAsync(user: bob);
        Assert.Equal(ImportItemState.Imported, Assert.Single(await ItemsAsync(id)).State);
        var files = await FilesAsync();
        Assert.Equal(2, files.Count);
        Assert.Contains(files, f => f.OwnerId == bob);
    }

    [Fact]
    public async Task Existing_folders_are_merged_not_duplicated()
    {
        Write("Photos/a.txt");
        Assert.Equal(HttpStatusCode.Created, (await SendAsync(HttpMethod.Post, "/api/v1/folders", new { name = "photos" })).StatusCode);
        var id = await ImportAsync();
        Assert.Equal("merges_existing", (await ItemsAsync(id)).Single(i => i.Key == "Photos").Reason);
        var folder = Assert.Single(await FoldersAsync());
        Assert.Equal("photos", folder.Name);
        Assert.Equal(folder.Id, Assert.Single(await FilesAsync()).FolderId);
    }

    [Fact]
    public async Task Files_changed_or_removed_after_the_scan_fail_and_can_be_retried()
    {
        Write("changes.txt", "before");
        var gone = Write("gone.txt");
        Write("fine.txt");
        var id = await ScanAsync();
        Write("changes.txt", "after!!", DateTime.UtcNow);
        File.Delete(gone);
        await PostAsync($"/api/v1/imports/{id}/start");
        await RunJobsAsync();

        var items = (await ItemsAsync(id)).ToDictionary(i => i.Key);
        Assert.Equal((ImportItemState.Failed, "changed_since_scan"), (items["changes.txt"].State, items["changes.txt"].Reason));
        Assert.Equal((ImportItemState.Failed, "source_missing"), (items["gone.txt"].State, items["gone.txt"].Reason));
        Assert.Equal(ImportItemState.Imported, items["fine.txt"].State);
        Assert.Equal(ImportRunState.Completed, (await RunAsync(id)).State);
        var listed = await JsonAsync(HttpMethod.Get, "/api/v1/imports");
        Assert.Contains("retry_failed", listed[0].GetProperty("actions").EnumerateArray().Select(a => a.GetString()));

        Write("gone.txt");
        await PostAsync($"/api/v1/imports/{id}/retry-failed");
        await RunJobsAsync();
        items = (await ItemsAsync(id)).ToDictionary(i => i.Key);
        Assert.Equal(ImportItemState.Imported, items["gone.txt"].State);
        Assert.Equal(ImportItemState.Failed, items["changes.txt"].State);
        Assert.Equal(["fine.txt", "gone.txt"], (await FilesAsync()).Select(f => f.DisplayName));
    }

    [Fact]
    public async Task Pause_and_cancel_keep_what_was_imported()
    {
        for (var i = 0; i < 8; i++)
        {
            Write($"f{i}.txt", $"file {i}");
        }
        var id = await ScanAsync();
        await PostAsync($"/api/v1/imports/{id}/start");
        await RunOneJobAsync();
        Assert.Equal(3, (await FilesAsync()).Count);

        await PostAsync($"/api/v1/imports/{id}/pause");
        await RunJobsAsync();
        Assert.Equal(ImportRunState.Paused, (await RunAsync(id)).State);
        Assert.Equal(3, (await FilesAsync()).Count);

        await PostAsync($"/api/v1/imports/{id}/resume");
        await RunOneJobAsync();
        Assert.Equal(6, (await FilesAsync()).Count);

        await PostAsync($"/api/v1/imports/{id}/cancel");
        await RunJobsAsync();
        Assert.Equal(ImportRunState.Canceled, (await RunAsync(id)).State);
        Assert.Equal(6, (await FilesAsync()).Count);
        Assert.Equal(2, (await ItemsAsync(id)).Count(i => i.State == ImportItemState.Canceled));
        await PostAsync($"/api/v1/imports/{id}/resume", HttpStatusCode.Conflict);
    }

    private async Task RunOneJobAsync()
    {
        var runner = _factory.Services.GetRequiredService<JobRunner>();
        var job = await runner.ClaimAsync("test", CancellationToken.None);
        Assert.NotNull(job);
        await runner.RunAsync(job, CancellationToken.None);
    }

    [Fact]
    public async Task Only_one_import_runs_at_a_time()
    {
        Write("a.txt");
        await JsonAsync(HttpMethod.Post, "/api/v1/imports",
            new { kind = "folder", folder = new { root = _root, path = "" }, targetUserId = _factory.AdminId() }, HttpStatusCode.Created);
        var second = await SendAsync(HttpMethod.Post, "/api/v1/imports",
            new { kind = "folder", folder = new { root = _root, path = "" }, targetUserId = _factory.AdminId() });
        Assert.Equal(HttpStatusCode.Conflict, second.StatusCode);
        Assert.Equal("import_busy", (await second.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("code").GetString());
    }

    [Fact]
    public async Task A_worker_that_lost_its_lease_after_writing_storage_leaves_nothing_behind()
    {
        Write("a.txt", "abc");
        var id = await ScanAsync();
        await PostAsync($"/api/v1/imports/{id}/start");

        var runner = _factory.Services.GetRequiredService<JobRunner>();
        var job = await runner.ClaimAsync("test", CancellationToken.None);
        Assert.NotNull(job);
        await WithDb(db => db.Jobs.Where(j => j.Id == job.Id).ExecuteUpdateAsync(s => s.SetProperty(j => j.LeaseToken, j => j.LeaseToken + 1)));
        await runner.RunAsync(job, CancellationToken.None);

        Assert.Empty(await FilesAsync());
        Assert.Equal(0, await WithDb(db => db.ImportedRecords.CountAsync()));
        Assert.Equal(0, await WithDb(db => db.Blobs.CountAsync(b => b.State == BlobState.Pending || b.State == BlobState.Active)));
        Assert.Empty(_factory.StoredObjects());
        Assert.Equal(ImportItemState.Pending, Assert.Single(await ItemsAsync(id)).State);

        await WithDb(db => db.Jobs.Where(j => j.Id == job.Id).ExecuteUpdateAsync(s => s
            .SetProperty(j => j.State, JobState.Queued)
            .SetProperty(j => j.LeaseExpiresAt, (DateTime?)null)));
        await RunJobsAsync();
        Assert.Single(await FilesAsync());
        Assert.Equal(ImportRunState.Completed, (await RunAsync(id)).State);
    }

    [Fact]
    public async Task Repeating_a_committed_item_does_not_duplicate_it()
    {
        Write("a.txt");
        var id = await ImportAsync();
        await WithDb(async db =>
        {
            await db.ImportItems.Where(i => i.RunId == id).ExecuteUpdateAsync(s => s.SetProperty(i => i.State, ImportItemState.Pending));
            return await db.ImportRuns.Where(r => r.Id == id).ExecuteUpdateAsync(s => s.SetProperty(r => r.State, ImportRunState.Running));
        });
        await PostAsync($"/api/v1/imports/{id}/resume");
        await RunJobsAsync();
        Assert.Single(await FilesAsync());
        Assert.Equal("already_imported", Assert.Single(await ItemsAsync(id)).Reason);
    }

    [Fact]
    public async Task Interrupted_runs_offer_resume()
    {
        Write("a.txt");
        var id = await ScanAsync();
        await PostAsync($"/api/v1/imports/{id}/start");
        await WithDb(db => db.Jobs.Where(j => j.Type == ImportJob.Type).ExecuteUpdateAsync(s => s.SetProperty(j => j.State, JobState.Failed)));

        var run = (await JsonAsync(HttpMethod.Get, $"/api/v1/imports/{id}")).GetProperty("run");
        Assert.True(run.GetProperty("interrupted").GetBoolean());
        Assert.Contains("resume", run.GetProperty("actions").EnumerateArray().Select(a => a.GetString()));

        await PostAsync($"/api/v1/imports/{id}/resume");
        await RunJobsAsync();
        Assert.Equal(ImportRunState.Completed, (await RunAsync(id)).State);
    }

    [Fact]
    public async Task The_report_lists_every_item()
    {
        Write("a.txt");
        Write("=cmd.txt");
        var id = await ImportAsync();
        var csv = await (await SendAsync(HttpMethod.Get, $"/api/v1/imports/{id}/report.csv")).Content.ReadAsStringAsync();
        var lines = csv.Trim().Split('\n');
        Assert.Equal("kind,key,name,size,plan,state,reason,error,avenvail_id,share,links,link_conflicts", lines[0]);
        Assert.Equal(3, lines.Length);
        Assert.Contains(lines, l => l.StartsWith("file,'=cmd.txt,'=cmd.txt,", StringComparison.Ordinal));
    }
}
