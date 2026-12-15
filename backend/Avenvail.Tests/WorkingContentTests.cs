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
}
