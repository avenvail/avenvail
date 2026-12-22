using System.ComponentModel.DataAnnotations;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Avenvail.Api.Data;
using Avenvail.Api.Files;
using Avenvail.Api.Jobs;
using Avenvail.Api.Plugins;
using Avenvail.Api.Storage;
using Avenvail.Api.Workflows;
using Avenvail.Plugins;
using Avenvail.Plugins.Workflows;

namespace Avenvail.Tests;

public sealed class ContentTestNodesPlugin : IAvenvailPlugin
{
    public string Id => "example.content";

    public void Configure(IAvenvailPluginBuilder plugin)
    {
        plugin.AddNode<AppendNode, AppendExecutor>();
        plugin.AddNode<InspectNode, InspectExecutor>();
        plugin.AddNode<WaitForNode, WaitForExecutor>();
    }
}

/// <summary>Makes new content: the input's bytes with a suffix.</summary>
public sealed class AppendNode : NodeDescriptor<AppendNode.Settings>
{
    public sealed record Settings([property: Bindable, Required] ContentRef Content, string Suffix = "!");

    public override string Id => "example.content.append";
    public override int Version => 1;
    public override NodeKind Kind => NodeKind.Content;
    public override string Name => "Append";
    public override IReadOnlyList<NodeOutput> Outputs => [new("content", WorkflowType.Content)];
}

public sealed class AppendExecutor : INodeExecutor<AppendNode.Settings>
{
    public async Task<NodeResult> ExecuteAsync(NodeContext<AppendNode.Settings> step, CancellationToken ct)
    {
        var content = await step.Content.CreateAsync("appended.txt", async (output, token) =>
        {
            await using var input = await step.Content.OpenReadAsync(step.Settings.Content, token);
            await input.CopyToAsync(output, token);
            await output.WriteAsync(System.Text.Encoding.UTF8.GetBytes(step.Settings.Suffix), token);
        }, ct);
        return NodeResult.Next(new { content });
    }
}

/// <summary>Reads content back and records where its working item keeps it, for tests to look at after the run.</summary>
public sealed class InspectNode : NodeDescriptor<InspectNode.Settings>
{
    public static readonly List<Seen> Records = [];

    public sealed record Settings([property: Bindable, Required] ContentRef Content);

    public sealed record Seen(string Text, Guid? BlobId, bool WorkingFileExists, string Sha256);

    public override string Id => "example.content.inspect";
    public override int Version => 1;
    public override NodeKind Kind => NodeKind.Transform;
    public override string Name => "Inspect";
    public override IReadOnlyList<NodeOutput> Outputs => [new("text", WorkflowType.String)];
}

public sealed class InspectExecutor(AvenvailDbContext db, WorkingStorage working) : INodeExecutor<InspectNode.Settings>
{
    public async Task<NodeResult> ExecuteAsync(NodeContext<InspectNode.Settings> step, CancellationToken ct)
    {
        string text;
        await using (var stream = await step.Content.OpenReadAsync(step.Settings.Content, ct))
        using (var reader = new StreamReader(stream))
        {
            text = await reader.ReadToEndAsync(ct);
        }
        var item = await db.WorkingItems.AsNoTracking().SingleAsync(i => i.Id == step.Settings.Content.Id, ct);
        lock (InspectNode.Records)
        {
            InspectNode.Records.Add(new InspectNode.Seen(text, item.BlobId, File.Exists(working.Full(item.Path)), item.Sha256));
        }
        return NodeResult.Next(new { text });
    }
}

/// <summary>Runs <see cref="During"/> once, while content is being inspected, for tests that race inspection.</summary>
public sealed class HookInspector : IContentInspector
{
    public static Action? During { get; set; }

    public bool Accepts(string mimeType) => During is not null;

    public FileFacts? Inspect(Stream content)
    {
        var during = During;
        During = null;
        during?.Invoke();
        return null;
    }
}

/// <summary>Waits on pretend outside work, reporting <see cref="Progress"/>, until a test sets <see cref="Done"/>.</summary>
public sealed class WaitForNode : NodeDescriptor<WaitForNode.Settings>
{
    public static volatile bool Done;
    public static double? Progress;

    public sealed record Settings(string Name = "work");

    public override string Id => "example.content.wait";
    public override int Version => 1;
    public override NodeKind Kind => NodeKind.Transform;
    public override string Name => "Wait for work";
    public override bool LongRunning => true;
    public override IReadOnlyList<NodeOutput> Outputs => [];
}

public sealed class WaitForExecutor : INodeExecutor<WaitForNode.Settings>
{
    public Task<NodeResult> ExecuteAsync(NodeContext<WaitForNode.Settings> step, CancellationToken ct) =>
        WaitForNode.Done
            ? Task.FromResult(NodeResult.Next(new { }))
            : throw new RetryLaterException("work_running", "Working.", DateTime.UtcNow.AddHours(1)) { Progress = WaitForNode.Progress };
}

public sealed class WorkingContentTests : IDisposable
{
    private readonly AvenvailFactory _factory;
    private string? _cookie;

    public WorkingContentTests()
    {
        _factory = new AvenvailFactory
        {
            Settings = new Dictionary<string, string> { ["Avenvail:Jobs:RetryDelay"] = "00:00:00", ["Avenvail:Workflows:MinRetryDelay"] = "00:00:00" },
            ExtraServices = s =>
            {
                s.AddAvenvailPlugins(new ConfigurationBuilder().Build(), typeof(ContentTestNodesPlugin));
                s.AddSingleton<IContentInspector, HookInspector>();
            },
        };
        lock (InspectNode.Records)
        {
            InspectNode.Records.Clear();
        }
    }

    public void Dispose() => _factory.Dispose();

    private JobRunner Runner => _factory.Services.GetRequiredService<JobRunner>();

    private async Task<JsonElement> ApiJsonAsync(HttpMethod method, string path, object? body = null, HttpStatusCode expected = HttpStatusCode.OK)
    {
        _cookie ??= await _factory.LoginAsync();
        using var client = _factory.AnonymousClient();
        var response = await client.SendAsync(AvenvailFactory.SameOrigin(method, path, body is null ? null : JsonContent.Create(body), _cookie));
        var text = await response.Content.ReadAsStringAsync();
        Assert.True(response.StatusCode == expected, $"{method} {path}: {(int)response.StatusCode} {text}");
        return text.Length == 0 ? default : JsonDocument.Parse(text).RootElement.Clone();
    }

    private async Task<T> WithDb<T>(Func<AvenvailDbContext, Task<T>> action)
    {
        using var scope = _factory.Services.CreateScope();
        return await action(scope.ServiceProvider.GetRequiredService<AvenvailDbContext>());
    }

    private async Task<Guid> UploadAsync(byte[] bytes, string name)
    {
        var content = new MultipartFormDataContent();
        var file = new ByteArrayContent(bytes);
        file.Headers.ContentType = new MediaTypeHeaderValue("application/octet-stream");
        content.Add(file, "file", name);
        using var client = _factory.TokenClient();
        var response = await client.PostAsync("/api/v1/uploads", content);
        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        return (await response.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("id").GetGuid();
    }

    private async Task DrainAsync()
    {
        for (var i = 0; i < 500; i++)
        {
            await Runner.DispatchOutboxAsync(CancellationToken.None);
            if (await Runner.ClaimAsync("test", CancellationToken.None) is not { } job)
            {
                if (await Runner.DispatchOutboxAsync(CancellationToken.None) == 0)
                {
                    return;
                }
                continue;
            }
            await Runner.RunAsync(job, CancellationToken.None);
        }
        Assert.Fail("Jobs kept coming.");
    }

    private async Task<Guid> RunAsync(string steps, string edges, Guid fileId)
    {
        var definition = $$"""{ "schemaVersion": 1, "kind": "library", "trigger": { "type": "avenvail.core.manual@1" }, "steps": [{{steps}}], "edges": [{{edges}}] }""";
        var created = await ApiJsonAsync(HttpMethod.Post, "/api/v1/workflows", new { name = "Content", definition = JsonNode.Parse(definition) }, HttpStatusCode.Created);
        var id = created.GetProperty("id").GetGuid();
        await ApiJsonAsync(HttpMethod.Post, $"/api/v1/workflows/{id}/publish");
        await ApiJsonAsync(HttpMethod.Post, $"/api/v1/workflows/{id}/enable");
        var result = await ApiJsonAsync(HttpMethod.Post, $"/api/v1/workflows/{id}/runs", new { fileIds = new[] { fileId } });
        var runId = result.GetProperty("runs")[0].GetProperty("runId").GetGuid();
        await DrainAsync();
        var run = await ApiJsonAsync(HttpMethod.Get, $"/api/v1/workflow-runs/{runId}");
        Assert.True(run.GetProperty("run").GetProperty("state").GetString() == "succeeded", run.ToString());
        return runId;
    }

    private static string Sha(string text) => Convert.ToHexStringLower(SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(text)));

    [Fact]
    public async Task Loaded_files_are_read_in_place_and_saved_outputs_move_into_storage()
    {
        var source = await UploadAsync("hello"u8.ToArray(), "notes.txt");
        await DrainAsync();
        var sourceBlob = await WithDb(db => db.Files.Where(f => f.Id == source).Select(f => f.BlobId).SingleAsync());

        await RunAsync("""
            { "id": "load", "type": "avenvail.core.load-content@1" },
            { "id": "see-loaded", "type": "example.content.inspect@1", "settings": { "content": { "ref": "steps.load.content" } } },
            { "id": "append", "type": "example.content.append@1", "settings": { "content": { "ref": "steps.load.content" } } },
            { "id": "save", "type": "avenvail.core.save-file@1", "settings": { "content": { "ref": "steps.append.content" }, "name": "copy" } },
            { "id": "see-saved", "type": "example.content.inspect@1", "settings": { "content": { "ref": "steps.append.content" } } }
            """, """
            { "from": "trigger", "to": "load" }, { "from": "load", "to": "see-loaded" }, { "from": "see-loaded", "to": "append" },
            { "from": "append", "to": "save" }, { "from": "save", "to": "see-saved" }
            """, source);

        var loaded = InspectNode.Records[0];
        Assert.Equal("hello", loaded.Text);
        Assert.Equal(sourceBlob, loaded.BlobId);
        Assert.False(loaded.WorkingFileExists);
        Assert.Equal(Sha("hello"), loaded.Sha256);

        var saved = InspectNode.Records[1];
        Assert.Equal("hello!", saved.Text);
        Assert.Equal(Sha("hello!"), saved.Sha256);
        Assert.False(saved.WorkingFileExists);
        var copy = await WithDb(db => db.Files.AsNoTracking().Include(f => f.Blob).SingleAsync(f => f.Id != source));
        Assert.Equal(saved.BlobId, copy.BlobId);
        Assert.Equal(BlobState.Active, copy.Blob!.State);
        Assert.Equal(Sha("hello!"), Convert.ToHexStringLower(copy.Blob.Sha256));
        Assert.Equal(6, copy.Blob.Size);
        await using var stored = await _factory.Services.GetRequiredService<IStorageProvider>().OpenReadAsync(copy.Blob.ObjectKey, null, CancellationToken.None);
        Assert.Equal("hello!", await new StreamReader(stored).ReadToEndAsync());

        Assert.Equal(0, await WithDb(db => db.WorkingItems.CountAsync()));
        Assert.Equal(0, await WithDb(db => db.Blobs.CountAsync(b => b.State != BlobState.Active)));
    }

    [Fact]
    public async Task Saving_the_same_output_twice_copies_it_from_storage_the_second_time()
    {
        var source = await UploadAsync("hello"u8.ToArray(), "notes.txt");
        await DrainAsync();

        await RunAsync("""
            { "id": "load", "type": "avenvail.core.load-content@1" },
            { "id": "append", "type": "example.content.append@1", "settings": { "content": { "ref": "steps.load.content" } } },
            { "id": "first", "type": "avenvail.core.save-file@1", "settings": { "content": { "ref": "steps.append.content" }, "name": "first" } },
            { "id": "second", "type": "avenvail.core.save-file@1", "settings": { "content": { "ref": "steps.append.content" }, "name": "second" } }
            """, """
            { "from": "trigger", "to": "load" }, { "from": "load", "to": "append" }, { "from": "append", "to": "first" }, { "from": "first", "to": "second" }
            """, source);

        var copies = await WithDb(db => db.Files.AsNoTracking().Include(f => f.Blob).Where(f => f.Id != source).ToListAsync());
        Assert.Equal(2, copies.Count);
        Assert.NotEqual(copies[0].BlobId, copies[1].BlobId);
        var storage = _factory.Services.GetRequiredService<IStorageProvider>();
        foreach (var copy in copies)
        {
            await using var stored = await storage.OpenReadAsync(copy.Blob!.ObjectKey, null, CancellationToken.None);
            Assert.Equal("hello!", await new StreamReader(stored).ReadToEndAsync());
        }
    }

    [Fact]
    public async Task A_file_deleted_for_good_while_it_loads_keeps_its_content_for_the_run()
    {
        var subject = await UploadAsync("subject"u8.ToArray(), "subject.txt");
        var other = await UploadAsync("hello"u8.ToArray(), "other.txt");
        await DrainAsync();
        bool? purged = null;
        HookInspector.During = () => purged = DeleteForGoodAsync(other).GetAwaiter().GetResult();

        await RunAsync($$"""
            { "id": "load", "type": "avenvail.core.load-content@1", "settings": { "target": { "id": "{{other}}" } } },
            { "id": "see-loaded", "type": "example.content.inspect@1", "settings": { "content": { "ref": "steps.load.content" } } }
            """, """{ "from": "trigger", "to": "load" }, { "from": "load", "to": "see-loaded" }""", subject);

        Assert.False(purged);
        Assert.Equal("hello", Assert.Single(InspectNode.Records).Text);
    }

    /// <summary>Deletes a file permanently, as emptying the trash does, and tries to purge its blob at once.</summary>
    private async Task<bool> DeleteForGoodAsync(Guid fileId)
    {
        var blobId = await WithDb(async db =>
        {
            var blob = await db.Files.Where(f => f.Id == fileId).Select(f => f.BlobId!.Value).SingleAsync();
            await db.Files.Where(f => f.Id == fileId).ExecuteUpdateAsync(u => u.SetProperty(f => f.State, FileState.Deleted));
            await db.Blobs.Where(b => b.Id == blob).ExecuteUpdateAsync(u => u.SetProperty(b => b.State, BlobState.PendingDelete));
            return blob;
        });
        using var scope = _factory.Services.CreateScope();
        return await scope.ServiceProvider.GetRequiredService<StorageReconciler>().TryPurgeAsync(blobId, CancellationToken.None);
    }

    [Fact]
    public async Task A_blob_a_working_item_reads_is_kept_until_the_item_is_gone()
    {
        var source = await UploadAsync("hello"u8.ToArray(), "notes.txt");
        await DrainAsync();
        var blobId = await WithDb(db => db.Files.Where(f => f.Id == source).Select(f => f.BlobId!.Value).SingleAsync());
        var runId = Guid.CreateVersion7();
        await WithDb(async db =>
        {
            var owner = await db.Files.Where(f => f.Id == source).Select(f => f.OwnerId).SingleAsync();
            db.Database.ExecuteSqlRaw("PRAGMA foreign_keys = OFF");
            db.WorkingItems.Add(new WorkingItem
            {
                RunId = runId,
                OwnerId = owner,
                Path = WorkingStorage.WorkingPath(runId, Guid.NewGuid()),
                Name = "notes.txt",
                MimeType = "text/plain",
                Size = 5,
                Sha256 = Sha("hello"),
                Baseline = true,
                BlobId = blobId,
            });
            await db.SaveChangesAsync();
            await db.Files.Where(f => f.Id == source).ExecuteUpdateAsync(u => u.SetProperty(f => f.State, FileState.Deleted));
            return await db.Blobs.Where(b => b.Id == blobId).ExecuteUpdateAsync(u => u.SetProperty(b => b.State, BlobState.PendingDelete));
        });

        using (var scope = _factory.Services.CreateScope())
        {
            Assert.False(await scope.ServiceProvider.GetRequiredService<StorageReconciler>().TryPurgeAsync(blobId, CancellationToken.None));
        }
        await WithDb(db => db.WorkingItems.Where(i => i.BlobId == blobId).ExecuteDeleteAsync());
        using (var scope = _factory.Services.CreateScope())
        {
            Assert.True(await scope.ServiceProvider.GetRequiredService<StorageReconciler>().TryPurgeAsync(blobId, CancellationToken.None));
        }
    }

    private async Task<Guid> FolderAsync(string name) =>
        (await ApiJsonAsync(HttpMethod.Post, "/api/v1/folders", new { name }, HttpStatusCode.Created)).GetProperty("id").GetGuid();

    private Task<int> PutInFolderAsync(Guid file, Guid folder) =>
        WithDb(db => db.Files.Where(f => f.Id == file).ExecuteUpdateAsync(u => u.SetProperty(f => f.FolderId, folder)));

    private Task<StoredFile> FileAsync(Guid id) =>
        WithDb(db => db.Files.AsNoTracking().Include(f => f.Blob).Include(f => f.Shares).Include(f => f.Tags).ThenInclude(t => t.Tag).AsSplitQuery().SingleAsync(f => f.Id == id));

    private async Task<string> ContentAsync(StoredFile file)
    {
        await using var stored = await _factory.Services.GetRequiredService<IStorageProvider>().OpenReadAsync(file.Blob!.ObjectKey, null, CancellationToken.None);
        return await new StreamReader(stored).ReadToEndAsync();
    }

    private static string Replace(string more = "") => $$"""
        { "id": "load", "type": "avenvail.core.load-content@1" },
        { "id": "append", "type": "example.content.append@1", "settings": { "content": { "ref": "steps.load.content" } } },
        { "id": "save", "type": "avenvail.core.save-file@1", "settings": { "content": { "ref": "steps.append.content" }, "replace": true{{more}} } }
        """;

    private const string LoadAppendSave = """{ "from": "trigger", "to": "load" }, { "from": "load", "to": "append" }, { "from": "append", "to": "save" }""";

    [Fact]
    public async Task Save_file_can_use_the_originals_folder_with_subfolders()
    {
        var source = await UploadAsync("hello"u8.ToArray(), "notes.txt");
        await DrainAsync();
        var folder = await FolderAsync("Photos");
        await PutInFolderAsync(source, folder);

        await RunAsync("""
            { "id": "load", "type": "avenvail.core.load-content@1" },
            { "id": "append", "type": "example.content.append@1", "settings": { "content": { "ref": "steps.load.content" } } },
            { "id": "beside", "type": "avenvail.core.save-file@1", "settings": { "content": { "ref": "steps.append.content" }, "name": "beside", "originalFolder": true } },
            { "id": "after", "type": "avenvail.core.save-file@1", "settings": { "content": { "ref": "steps.append.content" }, "name": "after", "originalFolder": true, "createPath": "Small" } }
            """, """
            { "from": "trigger", "to": "load" }, { "from": "load", "to": "append" }, { "from": "append", "to": "beside" },
            { "from": "beside", "to": "after" }
            """, source);

        Assert.Equal(folder, await WithDb(db => db.Files.Where(f => f.DisplayName == "beside.txt").Select(f => f.FolderId).SingleAsync()));
        var small = await WithDb(db => db.Folders.SingleAsync(f => f.Name == "Small"));
        Assert.Equal(folder, small.ParentId);
        Assert.Equal(small.Id, await WithDb(db => db.Files.Where(f => f.DisplayName == "after.txt").Select(f => f.FolderId).SingleAsync()));
    }

    [Fact]
    public async Task The_originals_folder_is_the_root_when_the_original_is_there()
    {
        var source = await UploadAsync("hello"u8.ToArray(), "notes.txt");
        var other = await UploadAsync("other"u8.ToArray(), "other.txt");
        await DrainAsync();
        await PutInFolderAsync(other, await FolderAsync("Elsewhere"));

        await RunAsync($$"""
            { "id": "move", "type": "avenvail.core.move-to-folder@1", "settings": { "originalFolder": true, "target": { "id": "{{other}}" } } }
            """, """{ "from": "trigger", "to": "move" }""", source);

        Assert.Null((await FileAsync(other)).FolderId);
    }

    [Fact]
    public async Task Move_to_folder_can_make_a_subfolder_beside_the_original()
    {
        var source = await UploadAsync("hello"u8.ToArray(), "notes.txt");
        await DrainAsync();
        var folder = await FolderAsync("Scans");
        await PutInFolderAsync(source, folder);

        await RunAsync("""{ "id": "move", "type": "avenvail.core.move-to-folder@1", "settings": { "originalFolder": true, "createPath": "Done" } }""",
            """{ "from": "trigger", "to": "move" }""", source);

        var done = await WithDb(db => db.Folders.SingleAsync(f => f.Name == "Done"));
        Assert.Equal(folder, done.ParentId);
        Assert.Equal(done.Id, (await FileAsync(source)).FolderId);
    }

    [Fact]
    public async Task Replacing_the_original_keeps_its_entry_and_puts_the_old_content_in_trash()
    {
        var source = await UploadAsync("hello"u8.ToArray(), "notes.md");
        await DrainAsync();
        var folder = await FolderAsync("Photos");
        await PutInFolderAsync(source, folder);
        await ApiJsonAsync(HttpMethod.Post, $"/api/v1/files/{source}/tags", new { name = "keep" });
        var field = (await ApiJsonAsync(HttpMethod.Post, "/api/v1/fields", new { label = "Note", type = "text" }, HttpStatusCode.Created)).GetProperty("id").GetGuid();
        await ApiJsonAsync(HttpMethod.Put, $"/api/v1/files/{source}/fields/{field}", new { value = "mine" });
        var url = (await ApiJsonAsync(HttpMethod.Post, $"/api/v1/files/{source}/shares", new { }, HttpStatusCode.Created)).GetProperty("url").GetString()!;
        await DrainAsync();
        var before = await FileAsync(source);

        await RunAsync(Replace(""", "tagNames": ["added"]"""), LoadAppendSave, source);

        var after = await FileAsync(source);
        Assert.Equal(FileState.Active, after.State);
        Assert.Equal("hello!", await ContentAsync(after));
        Assert.Equal(6, after.Size);
        Assert.Equal("notes.txt", after.DisplayName);
        Assert.Equal(before.OriginalName, after.OriginalName);
        Assert.Equal(before.CreatedAt, after.CreatedAt);
        Assert.Equal(folder, after.FolderId);
        Assert.True(after.Revision > before.Revision);
        Assert.Equal(["added", "keep"], after.Tags.Select(t => t.Tag.Name).Order());
        Assert.Equal(1, await WithDb(db => db.Set<Avenvail.Api.FileData.FileField>().CountAsync(f => f.FileId == source)));
        Assert.Equal(before.Shares.Select(s => s.Id).Order(), after.Shares.Select(s => s.Id).Order());
        Assert.All(after.Shares, s => Assert.Null(s.RevokedAt));
        using var anonymous = _factory.AnonymousClient();
        Assert.Equal("hello!", await anonymous.GetStringAsync(new Uri(url).AbsolutePath + "/raw"));

        var previous = await FileAsync(await WithDb(db => db.Files.Where(f => f.Id != source).Select(f => f.Id).SingleAsync()));
        Assert.Equal(FileState.Trashed, previous.State);
        Assert.Equal(before.BlobId, previous.BlobId);
        Assert.Equal("notes.md", previous.DisplayName);
        Assert.Equal(BlobState.Active, previous.Blob!.State);
        Assert.False(await WithDb(db => db.Jobs.AnyAsync(j => j.FileId == previous.Id)));
        Assert.True(await WithDb(db => db.ProcessorRuns.AnyAsync(r => r.FileId == previous.Id && r.SkipReason == ProcessorSkipReasons.Trashed)));

        await ApiJsonAsync(HttpMethod.Post, $"/api/v1/trash/{previous.Id}/restore");
        await DrainAsync();
        previous = await FileAsync(previous.Id);
        Assert.Equal(FileState.Active, previous.State);
        Assert.Equal(folder, previous.FolderId);
        Assert.Equal("hello", await ContentAsync(previous));
        Assert.Equal("hello!", await ContentAsync(await FileAsync(source)));
        Assert.False(await WithDb(db => db.ProcessorRuns.AnyAsync(r => r.FileId == previous.Id && r.SkipReason == ProcessorSkipReasons.Trashed)));
        Assert.True(await WithDb(db => db.ProcessorRuns.AnyAsync(r => r.FileId == previous.Id && r.State == ProcessorRunState.Succeeded)));
    }

    [Fact]
    public async Task Replacing_the_original_takes_a_new_name_and_folder_when_set()
    {
        var source = await UploadAsync("hello"u8.ToArray(), "notes.txt");
        await DrainAsync();
        var folder = await FolderAsync("Photos");
        await PutInFolderAsync(source, folder);

        await RunAsync(Replace(""", "name": "renamed", "createPath": "Small" """), LoadAppendSave, source);

        var after = await FileAsync(source);
        Assert.Equal("renamed.txt", after.DisplayName);
        var small = await WithDb(db => db.Folders.SingleAsync(f => f.Name == "Small"));
        Assert.Equal(folder, small.ParentId);
        Assert.Equal(small.Id, after.FolderId);
    }

    [Theory]
    [InlineData("avenvail.core.file-uploaded@1")]
    [InlineData("avenvail.core.file-processed@1")]
    public async Task A_workflow_that_replaces_its_file_does_not_start_itself_again(string trigger)
    {
        var definition = $$"""{ "schemaVersion": 1, "kind": "library", "trigger": { "type": "{{trigger}}" }, "steps": [{{Replace()}}], "edges": [{{LoadAppendSave}}] }""";
        var id = (await ApiJsonAsync(HttpMethod.Post, "/api/v1/workflows", new { name = "Replace", definition = JsonNode.Parse(definition) }, HttpStatusCode.Created)).GetProperty("id").GetGuid();
        await ApiJsonAsync(HttpMethod.Post, $"/api/v1/workflows/{id}/publish");
        await ApiJsonAsync(HttpMethod.Post, $"/api/v1/workflows/{id}/enable");

        var source = await UploadAsync("hello"u8.ToArray(), "notes.txt");
        await DrainAsync();
        var previous = await WithDb(db => db.Files.Where(f => f.Id != source).Select(f => f.Id).SingleAsync());
        await ApiJsonAsync(HttpMethod.Post, $"/api/v1/trash/{previous}/restore");
        await DrainAsync();

        Assert.Equal(1, await WithDb(db => db.WorkflowRuns.CountAsync()));
        Assert.Equal("hello!", await ContentAsync(await FileAsync(source)));
        Assert.Equal("hello", await ContentAsync(await FileAsync(previous)));
    }

    [Fact]
    public async Task A_test_replaces_the_original_only_in_its_workspace()
    {
        var source = await UploadAsync("hello"u8.ToArray(), "notes.md");
        await DrainAsync();
        var folder = await FolderAsync("Photos");
        await PutInFolderAsync(source, folder);
        var steps = """{ "id": "move", "type": "avenvail.core.move-to-folder@1", "settings": { "originalFolder": true, "createPath": "New" } }, """
            + Replace(""", "originalFolder": true""") + """
            , { "id": "again", "type": "avenvail.core.load-content@1" },
            { "id": "see", "type": "example.content.inspect@1", "settings": { "content": { "ref": "steps.again.content" } } },
            { "id": "values", "type": "avenvail.core.set-values@1", "settings": { "values": [{ "name": "file", "value": { "template": "{{ subject.folder.path }}/{{ subject.name }}" } }] } }
            """;
        var definition = $$"""{ "schemaVersion": 1, "kind": "library", "trigger": { "type": "avenvail.core.manual@1" }, "steps": [{{steps}}], "edges": [{ "from": "trigger", "to": "move" }, { "from": "move", "to": "load" }, { "from": "load", "to": "append" }, { "from": "append", "to": "save" }, { "from": "save", "to": "again" }, { "from": "again", "to": "see" }, { "from": "see", "to": "values" }] }""";
        var id = (await ApiJsonAsync(HttpMethod.Post, "/api/v1/workflows", new { name = "Replace", definition = JsonNode.Parse(definition) }, HttpStatusCode.Created)).GetProperty("id").GetGuid();
        var runId = (await ApiJsonAsync(HttpMethod.Post, $"/api/v1/workflows/{id}/test", new { fileId = source })).GetProperty("runId").GetGuid();
        await DrainAsync();

        var run = await ApiJsonAsync(HttpMethod.Get, $"/api/v1/workflow-runs/{runId}");
        Assert.True(run.GetProperty("run").GetProperty("state").GetString() == "succeeded", run.ToString());
        Assert.Contains("Photos/New/notes.txt", run.GetProperty("history").EnumerateArray().Last(h => h.GetProperty("stepId").GetString() == "values").GetProperty("outputs").ToString(), StringComparison.Ordinal);
        Assert.Equal("hello!", InspectNode.Records[^1].Text);
        var after = Assert.Single(await WithDb(db => db.Files.AsNoTracking().Include(f => f.Blob).ToListAsync()));
        Assert.Equal("notes.md", after.DisplayName);
        Assert.Equal(folder, after.FolderId);
        Assert.Equal("hello", await ContentAsync(after));
        Assert.False(await WithDb(db => db.Folders.AnyAsync(f => f.Name == "New")));
    }

    [Fact]
    public async Task An_intake_workflow_saves_an_extra_copy_in_the_uploads_folder()
    {
        const string Definition = """
            { "schemaVersion": 1, "kind": "intake", "trigger": { "type": "avenvail.core.file-received@1" },
              "steps": [
                { "id": "append", "type": "example.content.append@1", "settings": { "content": { "ref": "trigger.content" } } },
                { "id": "extra", "type": "avenvail.core.save-file@1", "settings": { "content": { "ref": "steps.append.content" }, "name": "extra", "originalFolder": true } },
                { "id": "save", "type": "avenvail.core.save-file@1", "settings": { "content": { "ref": "trigger.content" }, "primary": true } }],
              "edges": [{ "from": "trigger", "to": "append" }, { "from": "append", "to": "extra" }, { "from": "extra", "to": "save" }] }
            """;
        var id = (await ApiJsonAsync(HttpMethod.Post, "/api/v1/workflows", new { name = "Intake", kind = "intake", definition = JsonNode.Parse(Definition) }, HttpStatusCode.Created)).GetProperty("id").GetGuid();
        await ApiJsonAsync(HttpMethod.Post, $"/api/v1/workflows/{id}/publish");
        await ApiJsonAsync(HttpMethod.Post, $"/api/v1/workflows/{id}/enable");
        var folder = await FolderAsync("Inbox");

        var content = new MultipartFormDataContent { { new ByteArrayContent("hello"u8.ToArray()), "file", "notes.txt" } };
        using var client = _factory.TokenClient();
        (await client.PostAsync($"/api/v1/uploads?folderId={folder}", content)).EnsureSuccessStatusCode();
        await DrainAsync();

        Assert.Equal(["extra.txt", "notes.txt"], await WithDb(db => db.Files.Where(f => f.FolderId == folder && f.State == FileState.Active).Select(f => f.DisplayName).Order().ToListAsync()));
    }

    [Fact]
    public async Task Intake_workflows_cannot_replace_the_original()
    {
        const string Definition = """
            { "schemaVersion": 1, "kind": "intake", "trigger": { "type": "avenvail.core.file-received@1" },
              "steps": [
                { "id": "save", "type": "avenvail.core.save-file@1", "settings": { "content": { "ref": "trigger.content" }, "primary": true } },
                { "id": "swap", "type": "avenvail.core.save-file@1", "settings": { "content": { "ref": "trigger.content" }, "replace": true } }],
              "edges": [{ "from": "trigger", "to": "save" }, { "from": "save", "to": "swap" }] }
            """;
        var created = await ApiJsonAsync(HttpMethod.Post, "/api/v1/workflows", new { name = "Intake", kind = "intake", definition = JsonNode.Parse(Definition) }, HttpStatusCode.Created);
        var checkedDraft = await ApiJsonAsync(HttpMethod.Post, $"/api/v1/workflows/{created.GetProperty("id").GetGuid()}/validate");
        Assert.Contains("replace_not_allowed", checkedDraft.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task Replacing_the_original_remakes_what_was_made_from_it_and_keeps_the_date_taken()
    {
        var source = await UploadAsync(ProcessingTests.JpegWithExif(300, 200, orientation: 1, takenAt: "2024:05:01 10:20:30"), "phone.jpg");
        await DrainAsync();
        var before = await FileAsync(source);
        Assert.NotNull(before.TakenAt);
        var thumbnails = await WithDb(db => db.Derivatives.Where(d => d.FileId == source).Select(d => d.Id).ToListAsync());
        Assert.NotEmpty(thumbnails);
        await WithDb(db =>
        {
            db.Add(new Avenvail.Api.Transcription.Transcript { FileId = source, BlobId = before.BlobId!.Value, SourceBlobId = before.BlobId.Value, Edited = true });
            return db.SaveChangesAsync();
        });

        await RunAsync("""
            { "id": "load", "type": "avenvail.core.load-content@1" },
            { "id": "append", "type": "avenvail.images.strip-metadata@1", "settings": { "content": { "ref": "steps.load.content" } } },
            { "id": "save", "type": "avenvail.core.save-file@1", "settings": { "content": { "ref": "steps.append.content" }, "replace": true } }
            """, LoadAppendSave, source);

        var after = await FileAsync(source);
        Assert.NotEqual(before.BlobId, after.BlobId);
        Assert.Equal(before.TakenAt, after.TakenAt);
        var remade = await WithDb(db => db.Derivatives.Where(d => d.FileId == source).ToListAsync());
        Assert.NotEmpty(remade);
        Assert.All(remade, d => Assert.DoesNotContain(d.Id, thumbnails));
        Assert.All(remade, d => Assert.Equal(after.BlobId, d.SourceBlobId));
        Assert.Equal(Avenvail.Api.Transcription.TranscriptState.Outdated, (await WithDb(db => db.Set<Avenvail.Api.Transcription.Transcript>().SingleAsync(t => t.FileId == source))).State);
    }

    [Theory]
    [InlineData("photo.png", "content.webp", "photo.webp")]
    [InlineData(".env", "content", ".env")]
    [InlineData(".env", "content.txt", ".env")]
    [InlineData(".config.json", "content.txt", ".config.txt")]
    public void A_replaced_file_keeps_its_name_with_the_new_extension(string current, string content, string expected) =>
        Assert.Equal(expected, ReplacementName(current, content));

    [Fact]
    public void A_replaced_files_name_stays_within_the_limit()
    {
        var name = ReplacementName(new string('a', 251) + ".png", "content.webp");
        Assert.Equal(255, name.Length);
        Assert.EndsWith(".webp", name, StringComparison.Ordinal);
    }

    private static string ReplacementName(string current, string content) => WorkflowFiles.ReplacementName(
        new SaveFileRequest(new ContentRef(Guid.Empty)), new WorkingItem { Path = "", Name = content, MimeType = "text/plain", Sha256 = "" }, current);

    [Fact]
    public async Task The_originals_folder_is_unavailable_once_the_original_is_in_trash()
    {
        var source = await UploadAsync("hello"u8.ToArray(), "notes.txt");
        await DrainAsync();
        await ApiJsonAsync(HttpMethod.Delete, $"/api/v1/files/{source}", expected: HttpStatusCode.NoContent);

        var owner = (await FileAsync(source)).OwnerId;
        var error = await Assert.ThrowsAsync<NodeException>(() => WithDb(db => WorkflowFiles.FolderOfAsync(db, owner, source, CancellationToken.None)));
        Assert.Equal("resource_unavailable", error.Code);
    }

    [Fact]
    public async Task A_test_cannot_load_a_file_it_trashed()
    {
        var source = await UploadAsync("hello"u8.ToArray(), "notes.txt");
        var other = await UploadAsync("other"u8.ToArray(), "other.txt");
        await DrainAsync();

        var run = await TestAsync("avenvail.core.manual@1", $$"""
            { "id": "trash", "type": "avenvail.core.trash@1", "settings": { "target": { "id": "{{other}}" } } },
            { "id": "load", "type": "avenvail.core.load-content@1", "settings": { "target": { "id": "{{other}}" } } }
            """, """{ "from": "trigger", "to": "trash" }, { "from": "trash", "to": "load" }""", source);

        Assert.True(run.GetProperty("run").GetProperty("state").GetString() == "failed", run.ToString());
        Assert.Contains("resource_unavailable", run.ToString(), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("avenvail.core.save-file@1", "originalFolder")]
    [InlineData("avenvail.core.save-file@1", "replace")]
    [InlineData("avenvail.core.move-to-folder@1", "originalFolder")]
    public async Task A_run_without_a_file_has_no_original(string type, string setting)
    {
        var other = await UploadAsync("hello"u8.ToArray(), "notes.txt");
        await DrainAsync();
        var needs = type.Contains("save", StringComparison.Ordinal) ? """ "content": { "ref": "steps.load.content" } """ : $$""" "target": { "id": "{{other}}" } """;

        var run = await TestAsync("avenvail.core.webhook@1", $$"""
            { "id": "load", "type": "avenvail.core.load-content@1", "settings": { "target": { "id": "{{other}}" } } },
            { "id": "last", "type": "{{type}}", "settings": { {{needs}}, "{{setting}}": true } }
            """, """{ "from": "trigger", "to": "load" }, { "from": "load", "to": "last" }""", null);

        Assert.Equal("failed", run.GetProperty("run").GetProperty("state").GetString());
        Assert.Contains("target_missing", run.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task An_intake_test_uses_the_sample_files_folder()
    {
        var source = await UploadAsync("hello"u8.ToArray(), "notes.txt");
        await DrainAsync();
        await PutInFolderAsync(source, await FolderAsync("Inbox"));

        var run = await TestAsync("avenvail.core.file-received@1", """
            { "id": "append", "type": "example.content.append@1", "settings": { "content": { "ref": "trigger.content" } } },
            { "id": "extra", "type": "avenvail.core.save-file@1", "settings": { "content": { "ref": "steps.append.content" }, "name": "extra", "originalFolder": true } },
            { "id": "save", "type": "avenvail.core.save-file@1", "settings": { "content": { "ref": "trigger.content" }, "primary": true } },
            { "id": "values", "type": "avenvail.core.set-values@1", "settings": { "values": [{ "name": "files", "value": { "template": "{{ steps.extra.file.folder.path }}/{{ steps.extra.file.name }} {{ steps.save.file.folder.path }}/{{ steps.save.file.name }}" } }] } }
            """, """{ "from": "trigger", "to": "append" }, { "from": "append", "to": "extra" }, { "from": "extra", "to": "save" }, { "from": "save", "to": "values" }""", source, "intake");

        Assert.True(run.GetProperty("run").GetProperty("state").GetString() == "succeeded", run.ToString());
        Assert.Contains("Inbox/extra.txt Inbox/notes.txt", run.GetProperty("history").EnumerateArray().Last(h => h.GetProperty("stepId").GetString() == "values").GetProperty("outputs").ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task An_intake_test_that_only_saves_an_extra_copy_has_not_saved_the_upload()
    {
        var source = await UploadAsync("hello"u8.ToArray(), "notes.txt");
        await DrainAsync();

        var run = await TestAsync("avenvail.core.file-received@1", """
            { "id": "extra", "type": "avenvail.core.save-file@1", "settings": { "content": { "ref": "trigger.content" }, "name": "extra", "originalFolder": true } },
            { "id": "big", "type": "avenvail.core.condition@1", "settings": { "rules": [{ "value": { "ref": "trigger.content.size" }, "operator": "gte", "operand": 100 }] } },
            { "id": "save", "type": "avenvail.core.save-file@1", "settings": { "content": { "ref": "trigger.content" }, "primary": true } }
            """, """{ "from": "trigger", "to": "extra" }, { "from": "extra", "to": "big" }, { "from": "big", "port": "true", "to": "save" }""", source, "intake");

        Assert.Contains("primary_not_saved", run.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task Replacing_the_original_with_unchanged_content_warns_that_nothing_changes()
    {
        const string Definition = """
            { "schemaVersion": 1, "kind": "library", "trigger": { "type": "avenvail.core.manual@1" },
              "steps": [
                { "id": "load", "type": "avenvail.core.load-content@1" },
                { "id": "save", "type": "avenvail.core.save-file@1", "settings": { "content": { "ref": "steps.load.content" }, "replace": true } }],
              "edges": [{ "from": "trigger", "to": "load" }, { "from": "load", "to": "save" }] }
            """;
        var created = await ApiJsonAsync(HttpMethod.Post, "/api/v1/workflows", new { name = "Replace", definition = JsonNode.Parse(Definition) }, HttpStatusCode.Created);
        var issues = (await ApiJsonAsync(HttpMethod.Post, $"/api/v1/workflows/{created.GetProperty("id").GetGuid()}/validate")).GetProperty("issues");
        var warning = Assert.Single(issues.EnumerateArray(), i => i.GetProperty("code").GetString() == "save_unchanged_copy");
        Assert.StartsWith("This replaces the original file with content that hasn't been changed.", warning.GetProperty("message").GetString(), StringComparison.Ordinal);
    }

    private async Task<JsonElement> TestAsync(string trigger, string steps, string edges, Guid? fileId, string kind = "library")
    {
        var definition = $$"""{ "schemaVersion": 1, "kind": "{{kind}}", "trigger": { "type": "{{trigger}}" }, "steps": [{{steps}}], "edges": [{{edges}}] }""";
        var id = (await ApiJsonAsync(HttpMethod.Post, "/api/v1/workflows", new { name = "Test", kind, definition = JsonNode.Parse(definition) }, HttpStatusCode.Created)).GetProperty("id").GetGuid();
        var runId = (await ApiJsonAsync(HttpMethod.Post, $"/api/v1/workflows/{id}/test", new { fileId })).GetProperty("runId").GetGuid();
        await DrainAsync();
        return await ApiJsonAsync(HttpMethod.Get, $"/api/v1/workflow-runs/{runId}");
    }
}
