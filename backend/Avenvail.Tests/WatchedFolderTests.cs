using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using System.ComponentModel.DataAnnotations;
using System.Text.Json.Nodes;
using Microsoft.Extensions.Configuration;
using Avenvail.Api.Data;
using Avenvail.Api.Jobs;
using Avenvail.Api.Plugins;
using Avenvail.Api.Watching;
using Avenvail.Api.Workflows;
using Avenvail.Plugins;
using Avenvail.Plugins.Workflows;

namespace Avenvail.Tests;

public sealed class WatchTestPlugin : IAvenvailPlugin
{
    public string Id => "example.watch";

    public void Configure(IAvenvailPluginBuilder plugin) => plugin.AddNode<AlwaysFailNode, AlwaysFailExecutor>();
}

public sealed class AlwaysFailNode : NodeDescriptor<AlwaysFailNode.Settings>
{
    public sealed record Settings([property: Bindable, Required] ContentRef Content);

    public override string Id => "example.watch.fail";
    public override int Version => 1;
    public override NodeKind Kind => NodeKind.Content;
    public override string Name => "Always fail";
    public override IReadOnlyList<NodeOutput> Outputs => [new("content", WorkflowType.Content)];
}

public sealed class AlwaysFailExecutor : INodeExecutor<AlwaysFailNode.Settings>
{
    public Task<NodeResult> ExecuteAsync(NodeContext<AlwaysFailNode.Settings> step, CancellationToken ct) =>
        throw new NodeException("broken", "Failed on purpose.");
}

public sealed class WatchedFolderTests : IDisposable
{
    private readonly string _root;
    private readonly AvenvailFactory _factory;
    private readonly ManualTime _clock = new(DateTimeOffset.UtcNow);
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
                ["Avenvail:Jobs:RetryDelay"] = "00:00:00",
                ["Avenvail:Workflows:MinRetryDelay"] = "00:00:00",
            },
            ExtraServices = s =>
            {
                s.AddSingleton<TimeProvider>(_clock);
                s.AddAvenvailPlugins(new ConfigurationBuilder().Build(), typeof(WatchTestPlugin));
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

    /// <summary>Two checks the settle time apart, so files that didn't change in between are picked up.</summary>
    private async Task CheckAsync()
    {
        await ObserveAsync();
        _clock.Now += TimeSpan.FromSeconds(6);
        await ObserveAsync();
    }

    private async Task ObserveAsync()
    {
        using (var scope = _factory.Services.CreateScope())
        {
            await scope.ServiceProvider.GetRequiredService<WatchedFolders>().CheckAsync(CancellationToken.None);
        }
        await RunJobsAsync();
    }

    private async Task RunJobsAsync()
    {
        var runner = _factory.Services.GetRequiredService<JobRunner>();
        for (var i = 0; i < 500; i++)
        {
            await runner.DispatchOutboxAsync(CancellationToken.None);
            if (await runner.ClaimAsync("test", CancellationToken.None) is not { } job)
            {
                if (await runner.DispatchOutboxAsync(CancellationToken.None) == 0)
                {
                    return;
                }
                continue;
            }
            await runner.RunAsync(job, CancellationToken.None);
        }
        Assert.Fail("Jobs kept coming.");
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
    public async Task Files_are_picked_up_only_after_staying_unchanged_and_hidden_files_and_partial_downloads_never()
    {
        await WatchAsync();
        var old = Write("inbox/copied-with-old-date.txt", "old date", Settled.AddYears(-3));
        var hidden = Write("inbox/.syncthing.photo.jpg.tmp", "hidden");
        var partial = Write("inbox/video.mp4.part", "partial");
        var inHidden = Write("inbox/.stversions/old.txt", "old");

        await ObserveAsync();
        Assert.Empty(await FilesAsync());

        _clock.Now += TimeSpan.FromSeconds(3);
        File.AppendAllText(old, " and more");
        File.SetLastWriteTimeUtc(old, Settled.AddYears(-3));
        await ObserveAsync();
        _clock.Now += TimeSpan.FromSeconds(3);
        await ObserveAsync();
        Assert.Empty(await FilesAsync());

        _clock.Now += TimeSpan.FromSeconds(3);
        await ObserveAsync();
        Assert.Equal("copied-with-old-date.txt", Assert.Single(await FilesAsync()).DisplayName);
        Assert.True(File.Exists(hidden) && File.Exists(partial) && File.Exists(inHidden));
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
        await ObserveAsync();
        _clock.Now += TimeSpan.FromSeconds(6);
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

    private async Task<Guid> IntakeWorkflowAsync(string onFailure, bool fail)
    {
        var steps = fail
            ? """{ "id": "fail", "type": "example.watch.fail@1", "settings": { "content": { "ref": "trigger.content" } } }, { "id": "save", "type": "avenvail.core.save-file@1", "settings": { "content": { "ref": "steps.fail.content" }, "primary": true } }"""
            : """{ "id": "save", "type": "avenvail.core.save-file@1", "settings": { "content": { "ref": "trigger.content" }, "primary": true } }""";
        var edges = fail ? """{ "from": "trigger", "to": "fail" }, { "from": "fail", "to": "save" }""" : """{ "from": "trigger", "to": "save" }""";
        var definition = $$"""{ "schemaVersion": 1, "kind": "intake", "trigger": { "type": "avenvail.core.file-received@1", "settings": { "mimeTypes": ["text/*"] } }, "steps": [{{steps}}], "edges": [{{edges}}], "options": { "onFailure": "{{onFailure}}" } }""";
        var created = await JsonAsync(HttpMethod.Post, "/api/v1/workflows", new { name = $"Intake {onFailure}", kind = "intake", definition = JsonNode.Parse(definition) }, HttpStatusCode.Created);
        var id = created.GetProperty("id").GetGuid();
        await JsonAsync(HttpMethod.Post, $"/api/v1/workflows/{id}/publish");
        await JsonAsync(HttpMethod.Post, $"/api/v1/workflows/{id}/enable");
        return id;
    }

    private Task<Guid> WatchThroughIntakeAsync() => JsonAsync(HttpMethod.Post, "/api/v1/watched-folders",
            new { root = _root, path = "inbox", ownerId = _factory.AdminId(), afterImport = "delete", skipDuplicates = false, intakeMode = "automatic" },
            HttpStatusCode.Created)
        .ContinueWith(t => t.Result.GetProperty("id").GetGuid());

    [Fact]
    public async Task A_file_intake_discards_is_put_back_instead_of_deleted()
    {
        await IntakeWorkflowAsync("discard", fail: true);
        var id = await WatchThroughIntakeAsync();
        var path = Write("inbox/scan.txt", "only copy");

        await CheckAsync();
        await ObserveAsync();

        Assert.Empty(await FilesAsync());
        Assert.Equal("only copy", File.ReadAllText(path));
        var problem = Assert.Single((await JsonAsync(HttpMethod.Get, $"/api/v1/watched-folders/{id}/problems")).EnumerateArray());
        Assert.Equal("intake_discarded", problem.GetProperty("reason").GetString());

        await ObserveAsync();
        Assert.True(File.Exists(path));
    }

    [Fact]
    public async Task The_source_stays_while_intake_holds_the_file_and_goes_once_it_is_saved()
    {
        await IntakeWorkflowAsync("quarantine", fail: true);
        await WatchThroughIntakeAsync();
        var path = Write("inbox/scan.txt", "first");

        await CheckAsync();

        Assert.False(File.Exists(path));
        var claimed = Assert.Single(Directory.GetFiles(Path.Combine(_root, "inbox", WatchedFolderScanner.ClaimFolder)));
        Assert.Equal("first", File.ReadAllText(claimed));
        var reservation = await WithDb(db => db.IntakeReservations.AsNoTracking().SingleAsync());
        Assert.Equal(ReservationStates.Quarantined, reservation.State);

        var replacement = Write("inbox/scan.txt", "second");
        await CheckAsync();
        Assert.Equal("second", File.ReadAllText(replacement));
        Assert.True(File.Exists(claimed));

        Assert.Equal(HttpStatusCode.NoContent, (await SendAsync(HttpMethod.Post, $"/api/v1/quarantine/{reservation.FileId}/release")).StatusCode);
        await RunJobsAsync();
        await CheckAsync();

        Assert.False(File.Exists(claimed));
        Assert.Equal(reservation.FileId, Assert.Single(await FilesAsync()).Id);
        Assert.Equal(1, (await JsonAsync(HttpMethod.Get, "/api/v1/watched-folders")).GetProperty("items")[0].GetProperty("importedCount").GetInt32());

        Assert.False(File.Exists(replacement));
        Assert.Equal("second", File.ReadAllText(Assert.Single(Directory.GetFiles(Path.Combine(_root, "inbox", WatchedFolderScanner.ClaimFolder)))));
    }

    [Fact]
    public async Task Moves_never_follow_a_link_out_of_the_root()
    {
        var outside = Directory.CreateTempSubdirectory("avenvail-watch-outside-").FullName;
        try
        {
            var id = await WatchAsync(afterImport: "move", target: null);
            File.CreateSymbolicLink(Path.Combine(_root, "inbox", WatchedFolderScanner.DoneFolder), outside);
            Write("inbox/a.txt", "a");

            await CheckAsync();

            Assert.Single(await FilesAsync());
            Assert.Empty(Directory.GetFileSystemEntries(outside));
            var problem = Assert.Single((await JsonAsync(HttpMethod.Get, $"/api/v1/watched-folders/{id}/problems")).EnumerateArray());
            Assert.Equal("not_removed", problem.GetProperty("reason").GetString());
            Assert.Single(Directory.GetFiles(Path.Combine(_root, "inbox", WatchedFolderScanner.ClaimFolder)));

            await CheckAsync();
            Assert.Single((await JsonAsync(HttpMethod.Get, $"/api/v1/watched-folders/{id}/problems")).EnumerateArray());

            File.Delete(Path.Combine(_root, "inbox", WatchedFolderScanner.DoneFolder));
            await CheckAsync();

            Assert.Empty((await JsonAsync(HttpMethod.Get, $"/api/v1/watched-folders/{id}/problems")).EnumerateArray());
            Assert.Empty(Directory.GetFiles(Path.Combine(_root, "inbox", WatchedFolderScanner.ClaimFolder)));
            Assert.Equal("a", File.ReadAllText(Path.Combine(_root, "inbox", WatchedFolderScanner.DoneFolder, "a.txt")));
            Assert.Single(await FilesAsync());
            Assert.Empty(Directory.GetFileSystemEntries(outside));
        }
        finally
        {
            Directory.Delete(outside, recursive: true);
        }
    }

    [Fact]
    public void Files_in_folders_that_could_not_be_listed_are_not_reported_absent()
    {
        Write("deep/a/b/c.txt");
        Write("deep/top.txt");

        var scan = WatchedFolderScanner.Scan(Path.Combine(_root, "deep"), maxDepth: 1);

        Assert.Equal(["top.txt"], scan.Files.Select(f => f.Path));
        Assert.False(scan.Absent("a/b/c.txt"));
        Assert.True(scan.Absent("gone.txt"));
    }

    [Fact]
    public async Task Stopping_watching_puts_claimed_files_back()
    {
        await IntakeWorkflowAsync("quarantine", fail: true);
        var id = await WatchThroughIntakeAsync();
        var path = Write("inbox/scan.txt", "keep me");
        await CheckAsync();
        Assert.False(File.Exists(path));

        Assert.Equal(HttpStatusCode.NoContent, (await SendAsync(HttpMethod.Delete, $"/api/v1/watched-folders/{id}")).StatusCode);

        Assert.Equal("keep me", File.ReadAllText(path));
    }

    [Fact]
    public async Task The_upload_and_the_pending_record_commit_together()
    {
        await IntakeWorkflowAsync("quarantine", fail: true);
        await WatchThroughIntakeAsync();
        Write("inbox/scan.txt", "first");

        await CheckAsync();

        var reservation = await WithDb(db => db.IntakeReservations.AsNoTracking().SingleAsync());
        var entry = await WithDb(db => db.WatchedFolderEntries.AsNoTracking().SingleAsync());
        Assert.Equal(WatchedEntryStates.Pending, entry.State);
        Assert.Equal(reservation.FileId, entry.FileId);
    }

    [Fact]
    public async Task A_discarded_file_put_back_under_another_name_is_not_sent_to_intake_again()
    {
        await IntakeWorkflowAsync("discard", fail: true);
        var id = await WatchThroughIntakeAsync();
        Write("inbox/scan.txt", "first");
        await CheckAsync();
        Write("inbox/scan.txt", "second");

        for (var i = 0; i < 4; i++)
        {
            await CheckAsync();
        }

        Assert.Equal(2, await WithDb(db => db.IntakeReservations.CountAsync()));
        var contents = new[] { "scan.txt", "scan (2).txt" }.Select(n => File.ReadAllText(Path.Combine(_root, "inbox", n))).Order();
        Assert.Equal(["first", "second"], contents);
        var problems = (await JsonAsync(HttpMethod.Get, $"/api/v1/watched-folders/{id}/problems")).EnumerateArray().Select(p => p.GetProperty("path").GetString()).Order();
        Assert.Equal(["scan (2).txt", "scan.txt"], problems);
    }

    [Fact]
    public async Task Stopping_watching_is_refused_while_a_claimed_file_cannot_be_put_back()
    {
        var outside = Directory.CreateTempSubdirectory("avenvail-watch-outside-").FullName;
        try
        {
            await IntakeWorkflowAsync("quarantine", fail: true);
            var id = await WatchThroughIntakeAsync();
            Write("inbox/sub/scan.txt", "only copy");
            await CheckAsync();
            var sub = Path.Combine(_root, "inbox", "sub");
            Directory.Delete(sub);
            File.CreateSymbolicLink(sub, outside);

            var refused = await SendAsync(HttpMethod.Delete, $"/api/v1/watched-folders/{id}");

            Assert.Equal(HttpStatusCode.Conflict, refused.StatusCode);
            Assert.Contains("watched_folder_not_restored", await refused.Content.ReadAsStringAsync());
            Assert.Empty(Directory.GetFileSystemEntries(outside));
            Assert.Single(Directory.GetFiles(Path.Combine(_root, "inbox", WatchedFolderScanner.ClaimFolder)));
            Assert.Equal("not_restored", Assert.Single((await JsonAsync(HttpMethod.Get, $"/api/v1/watched-folders/{id}/problems")).EnumerateArray()).GetProperty("reason").GetString());
            Assert.Equal(WatchedEntryStates.Pending, (await WithDb(db => db.WatchedFolderEntries.AsNoTracking().SingleAsync())).State);

            File.Delete(sub);
            Assert.Equal(HttpStatusCode.NoContent, (await SendAsync(HttpMethod.Delete, $"/api/v1/watched-folders/{id}")).StatusCode);
            Assert.Equal("only copy", File.ReadAllText(Path.Combine(sub, "scan.txt")));
        }
        finally
        {
            Directory.Delete(outside, recursive: true);
        }
    }

    [Fact]
    public async Task A_settings_change_waits_for_the_pickup_and_asks_it_to_stop()
    {
        var locks = new WatchedFolderLocks();
        var id = Guid.NewGuid();
        var run = locks.TryEnter(id)!;

        var change = locks.EnterForChangeAsync(id, TimeSpan.FromSeconds(5), CancellationToken.None);
        Assert.True(run.StopRequested);
        Assert.False(change.IsCompleted);
        Assert.Null(locks.TryEnter(id));

        run.Dispose();
        using (var held = await change)
        {
            Assert.NotNull(held);
            Assert.Null(locks.TryEnter(id));
        }
        using var next = locks.TryEnter(id);
        Assert.NotNull(next);
        Assert.False(next.StopRequested);
    }

    [Fact]
    public void Moves_go_through_the_folder_that_was_opened_even_if_it_is_swapped_for_a_link()
    {
        var outside = Directory.CreateTempSubdirectory("avenvail-watch-outside-").FullName;
        try
        {
            Write("box/a.txt", "a");
            Directory.CreateDirectory(Path.Combine(_root, "done"));
            using var root = FolderHandle.OpenRoot(_root);
            using var box = root.Open("box", create: false);
            using var done = root.Open("done", create: false);
            Directory.Move(Path.Combine(_root, "done"), Path.Combine(_root, "done-real"));
            File.CreateSymbolicLink(Path.Combine(_root, "done"), outside);

            box.Move("a.txt", done, "a.txt");

            Assert.Empty(Directory.GetFileSystemEntries(outside));
            Assert.Equal("a", File.ReadAllText(Path.Combine(_root, "done-real", "a.txt")));
            Assert.Throws<IOException>(() => root.Open("done/x", create: true));
            Assert.Empty(Directory.GetFileSystemEntries(outside));
            File.CreateSymbolicLink(Path.Combine(_root, "box", "link.txt"), Path.Combine(outside, "secret"));
            Assert.ThrowsAny<IOException>(() => box.OpenRead("link.txt"));
        }
        finally
        {
            Directory.Delete(outside, recursive: true);
        }
    }

    [Fact]
    public async Task A_put_back_that_fails_keeps_its_outcome_and_finishes_later()
    {
        var outside = Directory.CreateTempSubdirectory("avenvail-watch-outside-").FullName;
        try
        {
            await IntakeWorkflowAsync("discard", fail: true);
            var id = await WatchThroughIntakeAsync();
            Write("inbox/sub/scan.txt", "only copy");
            var sub = Path.Combine(_root, "inbox", "sub");
            await ObserveAsync();
            _clock.Now += TimeSpan.FromSeconds(6);
            using (var scope = _factory.Services.CreateScope())
            {
                await scope.ServiceProvider.GetRequiredService<WatchedFolders>().RunAsync(id, CancellationToken.None);
            }
            await RunJobsAsync();
            Directory.Delete(sub);
            File.CreateSymbolicLink(sub, outside);

            await CheckAsync();
            await CheckAsync();

            var entry = await WithDb(db => db.WatchedFolderEntries.AsNoTracking().SingleAsync());
            Assert.Equal(WatchedEntryStates.Restoring, entry.State);
            Assert.Equal("intake_discarded", entry.Reason);
            Assert.Equal("not_restored", Assert.Single((await JsonAsync(HttpMethod.Get, $"/api/v1/watched-folders/{id}/problems")).EnumerateArray()).GetProperty("reason").GetString());
            Assert.Empty(Directory.GetFileSystemEntries(outside));

            File.Delete(sub);
            await CheckAsync();
            await CheckAsync();

            Assert.Equal("only copy", File.ReadAllText(Path.Combine(sub, "scan.txt")));
            Assert.Equal("intake_discarded", Assert.Single((await JsonAsync(HttpMethod.Get, $"/api/v1/watched-folders/{id}/problems")).EnumerateArray()).GetProperty("reason").GetString());
            Assert.Equal(1, await WithDb(db => db.IntakeReservations.CountAsync()));
        }
        finally
        {
            Directory.Delete(outside, recursive: true);
        }
    }

    [Fact]
    public async Task A_rejected_settings_change_leaves_claimed_files_alone()
    {
        await IntakeWorkflowAsync("quarantine", fail: true);
        var id = await WatchThroughIntakeAsync();
        Write("inbox/scan.txt", "first");
        await CheckAsync();

        var rejected = await SendAsync(HttpMethod.Put, $"/api/v1/watched-folders/{id}",
            new { root = "/nowhere", path = "elsewhere", ownerId = _factory.AdminId(), afterImport = "delete", intakeMode = "automatic" });

        Assert.Equal(HttpStatusCode.BadRequest, rejected.StatusCode);
        Assert.False(File.Exists(Path.Combine(_root, "inbox", "scan.txt")));
        Assert.Single(Directory.GetFiles(Path.Combine(_root, "inbox", WatchedFolderScanner.ClaimFolder)));
        Assert.Equal(WatchedEntryStates.Pending, (await WithDb(db => db.WatchedFolderEntries.AsNoTracking().SingleAsync())).State);
    }

    [Fact]
    public async Task A_claim_that_turned_out_to_be_a_folder_is_put_back()
    {
        var id = await WatchAsync(target: null);
        var claims = Path.Combine(_root, "inbox", WatchedFolderScanner.ClaimFolder);
        var entry = new WatchedFolderEntry { WatchedFolderId = id, Path = "album", State = WatchedEntryStates.Claimed };
        await WithDb(async db =>
        {
            db.WatchedFolderEntries.Add(entry);
            return await db.SaveChangesAsync();
        });
        Directory.CreateDirectory(Path.Combine(claims, entry.Id.ToString("N")));
        File.WriteAllText(Path.Combine(claims, entry.Id.ToString("N"), "inside.txt"), "inside");

        await ObserveAsync();
        Assert.Equal(HttpStatusCode.NoContent, (await SendAsync(HttpMethod.Post, $"/api/v1/watched-folders/{id}/check")).StatusCode);
        await RunJobsAsync();

        Assert.Equal("inside", File.ReadAllText(Path.Combine(_root, "inbox", "album", "inside.txt")));
        Assert.Empty(Directory.GetFileSystemEntries(claims));
    }

    [Fact]
    public void Looking_up_a_name_fails_loudly_on_errors_other_than_missing()
    {
        Directory.CreateDirectory(Path.Combine(_root, "box"));
        using var root = FolderHandle.OpenRoot(_root);
        using var box = root.Open("box", create: false);

        Assert.False(box.Exists("missing.txt"));
        Assert.ThrowsAny<IOException>(() => box.Exists(new string('x', 300)));
    }

    [Fact]
    public async Task An_interrupted_put_back_under_another_name_is_finished_where_it_went()
    {
        var id = await WatchAsync(target: null);
        var entry = new WatchedFolderEntry
        {
            WatchedFolderId = id,
            Path = "scan.txt",
            State = WatchedEntryStates.Restoring,
            Reason = "intake_discarded",
            RestorePath = "scan (2).txt",
            Size = "discarded earlier".Length,
            ModifiedAt = Settled,
        };
        await WithDb(async db =>
        {
            db.WatchedFolderEntries.Add(entry);
            return await db.SaveChangesAsync();
        });
        Write("inbox/scan (2).txt", "discarded earlier");
        Write("inbox/scan.txt", "replacement");

        await CheckAsync();
        await CheckAsync();

        Assert.Equal("scan.txt", Assert.Single(await FilesAsync()).DisplayName);
        Assert.Equal("discarded earlier", File.ReadAllText(Path.Combine(_root, "inbox", "scan (2).txt")));
        var problem = Assert.Single((await JsonAsync(HttpMethod.Get, $"/api/v1/watched-folders/{id}/problems")).EnumerateArray());
        Assert.Equal("scan (2).txt", problem.GetProperty("path").GetString());
        Assert.Equal("intake_discarded", problem.GetProperty("reason").GetString());
    }

    [Fact]
    public async Task A_refused_change_keeps_following_the_intake_of_files_it_did_put_back()
    {
        var outside = Directory.CreateTempSubdirectory("avenvail-watch-outside-").FullName;
        try
        {
            await IntakeWorkflowAsync("quarantine", fail: true);
            var id = await WatchThroughIntakeAsync();
            Write("inbox/a.txt", "put back");
            Write("inbox/sub/b.txt", "stuck");
            await CheckAsync();
            Assert.Equal(2, await WithDb(db => db.IntakeReservations.CountAsync()));
            var sub = Path.Combine(_root, "inbox", "sub");
            Directory.Delete(sub);
            File.CreateSymbolicLink(sub, outside);

            Assert.Equal(HttpStatusCode.Conflict, (await SendAsync(HttpMethod.Delete, $"/api/v1/watched-folders/{id}")).StatusCode);

            Assert.Equal("put back", File.ReadAllText(Path.Combine(_root, "inbox", "a.txt")));
            var released = await WithDb(db => db.WatchedFolderEntries.AsNoTracking().SingleAsync(e => e.Path == "a.txt"));
            Assert.Equal(WatchedEntryStates.Released, released.State);

            await CheckAsync();
            await CheckAsync();
            Assert.Equal(2, await WithDb(db => db.IntakeReservations.CountAsync()));
            Assert.True(File.Exists(Path.Combine(_root, "inbox", "a.txt")));

            Assert.Equal(HttpStatusCode.NoContent, (await SendAsync(HttpMethod.Post, $"/api/v1/quarantine/{released.FileId}/release")).StatusCode);
            await RunJobsAsync();
            await CheckAsync();
            Assert.Equal(WatchedEntryStates.Imported, (await WithDb(db => db.WatchedFolderEntries.AsNoTracking().SingleAsync(e => e.Path == "a.txt"))).State);
            await CheckAsync();
            Assert.Equal(2, await WithDb(db => db.IntakeReservations.CountAsync()));
        }
        finally
        {
            Directory.Delete(outside, recursive: true);
        }
    }

    [Fact]
    public async Task File_systems_without_rename_without_replace_still_work()
    {
        FolderHandle.PretendNoReplaceUnsupported = true;
        try
        {
            await WatchAsync(afterImport: "move", target: null);
            Write("inbox/a.txt", "first");
            Write("inbox/.avenvail-done/a.txt", "earlier");

            await CheckAsync();

            Assert.Single(await FilesAsync());
            Assert.Equal("first", File.ReadAllText(Path.Combine(_root, "inbox/.avenvail-done/a (2).txt")));
            Assert.Equal("earlier", File.ReadAllText(Path.Combine(_root, "inbox/.avenvail-done/a.txt")));
            Assert.Empty(Directory.GetFiles(Path.Combine(_root, "inbox", WatchedFolderScanner.ClaimFolder)));
        }
        finally
        {
            FolderHandle.PretendNoReplaceUnsupported = false;
        }
    }

    [Fact]
    public async Task Without_rename_without_replace_a_put_back_never_replaces_a_new_file()
    {
        FolderHandle.PretendNoReplaceUnsupported = true;
        try
        {
            await IntakeWorkflowAsync("discard", fail: true);
            await WatchThroughIntakeAsync();
            Write("inbox/scan.txt", "first");
            await CheckAsync();
            Write("inbox/scan.txt", "second");
            await CheckAsync();
            await CheckAsync();

            var contents = new[] { "scan.txt", "scan (2).txt" }.Select(n => File.ReadAllText(Path.Combine(_root, "inbox", n))).Order();
            Assert.Equal(["first", "second"], contents);
        }
        finally
        {
            FolderHandle.PretendNoReplaceUnsupported = false;
        }
    }
}
