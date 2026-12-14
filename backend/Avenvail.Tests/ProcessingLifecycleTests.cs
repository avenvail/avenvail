using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Avenvail.Api.Data;
using Avenvail.Api.FileData;
using Avenvail.Api.Jobs;
using Avenvail.Api.Plugins;
using Avenvail.Api.Processing;
using Avenvail.Api.Storage;
using Avenvail.Plugins;

namespace Avenvail.Tests;

public sealed class LifecyclePlugin : IAvenvailPlugin
{
    public string Id => "example.lifecycle";

    public void Configure(IAvenvailPluginBuilder plugin) => plugin.AddFileProcessor<ScriptedProcessor>();
}

/// <summary>Makes a thumbnail and a text attachment for text files; tests script what happens while it runs.</summary>
public sealed class ScriptedProcessor : IFileProcessor
{
    public const string ProcessorId = "example.lifecycle.scripted";

    public static Func<ProcessorFile, Task>? During { get; set; }

    public static Action<Stream>? Inspect { get; set; }

    public static int CurrentVersion { get; set; } = 1;

    public string Id => ProcessorId;

    public int Version => CurrentVersion;

    public ProcessorInfo Info => new("Scripted", "Test processor.");

    public bool Accepts(ProcessorFile file) => file.MimeType.StartsWith("text/plain", StringComparison.Ordinal);

    public async Task<ProcessorResult> ProcessAsync(ProcessorFile file, Stream content, CancellationToken ct)
    {
        if (During is { } during)
        {
            await during(file);
        }
        Inspect?.Invoke(content);
        var result = new ProcessorResult { Text = new TextOutput("Scripted text", "words from " + file.Name) };
        result.Derivatives.Add(new DerivativeOutput(DerivativeKinds.Thumbnail, "image/png", ProcessingTests.Png(8, 8), 8, 8));
        return result;
    }
}

/// <summary>Storage that fails writes of processor output while a test asks it to.</summary>
public sealed class FlakyStorage(IStorageProvider inner) : IStorageProvider
{
    public static bool FailDerivatives { get; set; }

    public static bool Unseekable { get; set; }

    public static ForwardOnly? Opened { get; set; }

    public string Id => inner.Id;

    public Task<StoredObject> PutAsync(string key, Stream content, CancellationToken ct) =>
        FailDerivatives && key.StartsWith("derivatives/", StringComparison.Ordinal)
            ? throw new IOException("The disk is full.")
            : inner.PutAsync(key, content, ct);

    public async Task<Stream> OpenReadAsync(string key, ReadRange? range, CancellationToken ct)
    {
        var stream = await inner.OpenReadAsync(key, range, ct);
        return Unseekable ? Opened = new ForwardOnly(stream) : stream;
    }

    public Task<ObjectMetadata> StatAsync(string key, CancellationToken ct) => inner.StatAsync(key, ct);

    public Task DeleteAsync(string key, CancellationToken ct) => inner.DeleteAsync(key, ct);
}

/// <summary>A read stream that can't seek, as remote storage returns.</summary>
public sealed class ForwardOnly(Stream inner) : Stream
{
    public bool Disposed { get; private set; }

    public override bool CanRead => true;

    public override bool CanSeek => false;

    public override bool CanWrite => false;

    public override long Length => throw new NotSupportedException();

    public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }

    public override int Read(byte[] buffer, int offset, int count) => inner.Read(buffer, offset, count);

    public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default) => inner.ReadAsync(buffer, cancellationToken);

    public override void Flush()
    {
    }

    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

    public override void SetLength(long value) => throw new NotSupportedException();

    public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            inner.Dispose();
            Disposed = true;
        }
        base.Dispose(disposing);
    }
}

public sealed class ProcessingLifecycleTests : IDisposable
{
    private const string Scripted = ScriptedProcessor.ProcessorId;

    private readonly AvenvailFactory _factory = new()
    {
        ExtraServices = s =>
        {
            s.AddAvenvailPlugins(new ConfigurationBuilder().Build(), typeof(LifecyclePlugin));
            var storage = s.Last(d => d.ServiceType == typeof(IStorageProvider));
            s.AddSingleton<IStorageProvider>(sp => new FlakyStorage((IStorageProvider)storage.ImplementationFactory!(sp)));
        },
    };

    public void Dispose()
    {
        ScriptedProcessor.During = null;
        ScriptedProcessor.Inspect = null;
        FlakyStorage.Unseekable = false;
        FlakyStorage.Opened = null;
        ScriptedProcessor.CurrentVersion = 1;
        FlakyStorage.FailDerivatives = false;
        _factory.Dispose();
    }

    private async Task<Guid> UploadAsync(string name, string text = "hello")
    {
        var content = new MultipartFormDataContent { { new ByteArrayContent(System.Text.Encoding.UTF8.GetBytes(text)), "file", name } };
        using var client = _factory.TokenClient();
        var response = await client.PostAsync("/api/v1/uploads", content);
        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        return (await response.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("id").GetGuid();
    }

    /// <summary>Runs every job, including retries that would otherwise wait for their backoff.</summary>
    private async Task RunJobsAsync()
    {
        var runner = _factory.Services.GetRequiredService<JobRunner>();
        while (true)
        {
            while (await runner.ClaimAsync("test", CancellationToken.None) is { } job)
            {
                await runner.RunAsync(job, CancellationToken.None);
            }
            var now = DateTime.UtcNow;
            var retries = await WithDb(db => db.Jobs
                .Where(j => j.State == JobState.Queued && j.DueAt > now && j.Type.StartsWith(FileProcessorJob.Prefix))
                .ExecuteUpdateAsync(s => s.SetProperty(j => j.DueAt, now)));
            if (retries == 0)
            {
                return;
            }
        }
    }

    private async Task<T> WithDb<T>(Func<AvenvailDbContext, Task<T>> action)
    {
        using var scope = _factory.Services.CreateScope();
        return await action(scope.ServiceProvider.GetRequiredService<AvenvailDbContext>());
    }

    private async Task<HttpResponseMessage> SendAsync(HttpMethod method, string path, object? body = null, string? cookie = null)
    {
        cookie ??= await _factory.LoginAsync();
        using var client = _factory.AnonymousClient();
        return await client.SendAsync(AvenvailFactory.SameOrigin(method, path, body is null ? null : JsonContent.Create(body), cookie));
    }

    private Task<ProcessorRun> RunAsync(Guid fileId) =>
        WithDb(db => db.ProcessorRuns.AsNoTracking().SingleAsync(r => r.FileId == fileId && r.Processor == Scripted));

    private Task<int> OutputCountAsync(Guid fileId) =>
        WithDb(async db => await db.Derivatives.CountAsync(d => d.FileId == fileId && d.Processor == Scripted)
            + await db.Set<Attachment>().CountAsync(a => a.FileId == fileId && a.Provenance == ProcessorOutputs.Provenance(Scripted)));

    private async Task<JsonElement> StatusAsync()
    {
        var response = await SendAsync(HttpMethod.Get, "/api/v1/processing/processors/status");
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        return (await response.Content.ReadFromJsonAsync<JsonElement>()).EnumerateArray().Single(s => s.GetProperty("id").GetString() == Scripted);
    }

    private async Task<JsonElement> StartAsync(string action)
    {
        var response = await SendAsync(HttpMethod.Post, $"/api/v1/processing/processors/{Scripted}/actions/{action}");
        Assert.Equal(HttpStatusCode.Accepted, response.StatusCode);
        return await response.Content.ReadFromJsonAsync<JsonElement>();
    }

    [Fact]
    public async Task Output_made_from_content_that_was_replaced_meanwhile_is_discarded()
    {
        var other = await UploadAsync("other.txt", "other");
        await RunJobsAsync();
        var otherBlob = await WithDb(db => db.Files.Where(f => f.Id == other).Select(f => f.BlobId).SingleAsync());
        var id = await UploadAsync("a.txt");
        ScriptedProcessor.During = file => file.Id == id
            ? WithDb(db => db.Files.Where(f => f.Id == id).ExecuteUpdateAsync(s => s.SetProperty(f => f.BlobId, otherBlob)))
            : Task.CompletedTask;

        await RunJobsAsync();

        Assert.Equal(0, await OutputCountAsync(id));
        Assert.NotEqual(ProcessorRunState.Succeeded, (await RunAsync(id)).State);
        Assert.Equal(0, await WithDb(db => db.Blobs.CountAsync(b => b.State == BlobState.Pending)));
    }

    [Fact]
    public async Task Output_records_the_content_it_was_made_from()
    {
        var id = await UploadAsync("a.txt");
        await RunJobsAsync();

        var blob = await WithDb(db => db.Files.Where(f => f.Id == id).Select(f => f.BlobId).SingleAsync());
        var run = await RunAsync(id);
        Assert.Equal(ProcessorRunState.Succeeded, run.State);
        Assert.Equal(blob, run.SourceBlobId);
        Assert.Equal(blob, await WithDb(db => db.Derivatives.Where(d => d.FileId == id).Select(d => d.SourceBlobId).SingleAsync()));
    }

    [Fact]
    public async Task Replacing_content_removes_old_output_and_forgets_success()
    {
        var id = await UploadAsync("a.txt");
        await RunJobsAsync();
        Assert.Equal(2, await OutputCountAsync(id));

        using (var scope = _factory.Services.CreateScope())
        {
            var processing = scope.ServiceProvider.GetRequiredService<FileProcessing>();
            await processing.ContentReplacedAsync(id, CancellationToken.None);
            await scope.ServiceProvider.GetRequiredService<AvenvailDbContext>().SaveChangesAsync();
        }

        Assert.Equal(0, await OutputCountAsync(id));
        var run = await RunAsync(id);
        Assert.Null(run.SucceededVersion);
        Assert.Null(run.SourceBlobId);
    }

    [Fact]
    public async Task A_file_trashed_before_processing_is_skipped_and_processed_after_restore()
    {
        var id = await UploadAsync("a.txt");
        Assert.Equal(HttpStatusCode.NoContent, (await SendAsync(HttpMethod.Delete, $"/api/v1/files/{id}")).StatusCode);
        await RunJobsAsync();

        var run = await RunAsync(id);
        Assert.Equal(ProcessorRunState.Skipped, run.State);
        Assert.Equal(ProcessorSkipReasons.Trashed, run.SkipReason);
        Assert.Equal(0, await OutputCountAsync(id));

        Assert.Equal(HttpStatusCode.OK, (await SendAsync(HttpMethod.Post, $"/api/v1/trash/{id}/restore")).StatusCode);
        await RunJobsAsync();

        Assert.Equal(ProcessorRunState.Succeeded, (await RunAsync(id)).State);
        Assert.Equal(2, await OutputCountAsync(id));
    }

    [Fact]
    public async Task Failures_say_whether_retrying_can_help()
    {
        var bad = await UploadAsync("bad.txt");
        var flaky = await UploadAsync("flaky.txt");
        ScriptedProcessor.During = file => file.Name switch
        {
            "bad.txt" => throw new PermanentJobException("Can't read this file."),
            "flaky.txt" => throw new IOException("Connection reset."),
            _ => Task.CompletedTask,
        };

        await RunJobsAsync();

        var permanent = await RunAsync(bad);
        Assert.Equal(ProcessorRunState.Failed, permanent.State);
        Assert.Equal(ProcessorErrorKinds.Permanent, permanent.ErrorKind);
        var transient = await RunAsync(flaky);
        Assert.Equal(ProcessorRunState.Failed, transient.State);
        Assert.Equal(ProcessorErrorKinds.Transient, transient.ErrorKind);
        Assert.Equal("IOException: Connection reset.", transient.Error);

        var detail = await (await SendAsync(HttpMethod.Get, $"/api/v1/files/{flaky}")).Content.ReadFromJsonAsync<JsonElement>();
        var item = detail.GetProperty("processing").EnumerateArray().Single(p => p.GetProperty("processor").GetString() == Scripted);
        Assert.Equal("transient", item.GetProperty("errorKind").GetString());
        Assert.Equal("Scripted", item.GetProperty("name").GetString());
    }

    [Fact]
    public async Task Retry_failed_processes_only_the_failed_files_again()
    {
        var good = await UploadAsync("good.txt");
        var bad = await UploadAsync("bad.txt");
        var calls = new List<string>();
        ScriptedProcessor.During = file =>
        {
            calls.Add(file.Name);
            return file.Name == "bad.txt" && calls.Count(c => c == "bad.txt") == 1 ? throw new PermanentJobException("Not yet.") : Task.CompletedTask;
        };
        await RunJobsAsync();
        Assert.Equal(1, (await StatusAsync()).GetProperty("failed").GetInt32());

        var started = await StartAsync(ProcessBulkJob.Actions.RetryFailed);
        Assert.Equal([ProcessBulkJob.Actions.RetryFailed], started.GetProperty("pending").EnumerateArray().Select(a => a.GetString()));
        await RunJobsAsync();

        Assert.Equal(ProcessorRunState.Succeeded, (await RunAsync(bad)).State);
        Assert.Equal(1, calls.Count(c => c == "good.txt"));
        Assert.Equal(2, calls.Count(c => c == "bad.txt"));
        Assert.Equal(ProcessorRunState.Succeeded, (await RunAsync(good)).State);
        var status = await StatusAsync();
        Assert.Equal(2, status.GetProperty("succeeded").GetInt32());
        Assert.Equal(0, status.GetProperty("failed").GetInt32());
        Assert.Empty(status.GetProperty("pending").EnumerateArray());
    }

    [Fact]
    public async Task Regenerate_makes_output_again_even_while_the_processor_is_off()
    {
        var id = await UploadAsync("a.txt");
        await RunJobsAsync();
        var first = await WithDb(db => db.Derivatives.Where(d => d.FileId == id).Select(d => d.BlobId).SingleAsync());
        Assert.Equal(HttpStatusCode.OK, (await SendAsync(HttpMethod.Put, $"/api/v1/processing/processors/{Scripted}", new { enabled = false })).StatusCode);
        await RunJobsAsync();

        await StartAsync(ProcessBulkJob.Actions.Regenerate);
        await RunJobsAsync();

        var second = await WithDb(db => db.Derivatives.Where(d => d.FileId == id).Select(d => d.BlobId).SingleAsync());
        Assert.NotEqual(first, second);
        Assert.Equal(ProcessorRunState.Succeeded, (await RunAsync(id)).State);
    }

    [Fact]
    public async Task Deleting_output_frees_storage_and_keeps_it_deleted_until_made_again()
    {
        var a = await UploadAsync("a.txt");
        var trashed = await UploadAsync("b.txt");
        await RunJobsAsync();
        Assert.Equal(HttpStatusCode.NoContent, (await SendAsync(HttpMethod.Delete, $"/api/v1/files/{trashed}")).StatusCode);
        var before = await StatusAsync();
        Assert.Equal(2, before.GetProperty("outputFiles").GetInt32());
        Assert.True(before.GetProperty("outputBytes").GetInt64() > 0);
        var blobs = await WithDb(db => db.Derivatives.Where(d => d.Processor == Scripted).Select(d => d.Blob.ObjectKey).ToListAsync());
        Assert.Equal(2, blobs.Count);

        await StartAsync(ProcessBulkJob.Actions.RemoveOutput);
        await RunJobsAsync();

        Assert.Equal(0, await OutputCountAsync(a));
        Assert.Equal(0, await OutputCountAsync(trashed));
        Assert.DoesNotContain(_factory.StoredObjects(), o => blobs.Any(b => o.EndsWith(b, StringComparison.Ordinal)));
        var run = await RunAsync(a);
        Assert.Equal(ProcessorRunState.Skipped, run.State);
        Assert.Equal(ProcessorSkipReasons.Removed, run.SkipReason);
        var after = await StatusAsync();
        Assert.Equal(0, after.GetProperty("outputFiles").GetInt32());
        Assert.Equal(1, after.GetProperty("skipped").GetInt32());

        using (var scope = _factory.Services.CreateScope())
        {
            scope.ServiceProvider.GetRequiredService<JobQueue>().Add(ProcessBacklogJob.Type);
            await scope.ServiceProvider.GetRequiredService<AvenvailDbContext>().SaveChangesAsync();
        }
        await RunJobsAsync();
        Assert.Equal(0, await OutputCountAsync(a));

        await StartAsync(ProcessBulkJob.Actions.Regenerate);
        await RunJobsAsync();
        Assert.Equal(2, await OutputCountAsync(a));
        Assert.Equal(ProcessorRunState.Succeeded, (await RunAsync(a)).State);
    }

    [Fact]
    public async Task File_details_show_why_a_processor_skipped_the_file()
    {
        Assert.Equal(HttpStatusCode.OK, (await SendAsync(HttpMethod.Put, $"/api/v1/processing/processors/{Scripted}", new { enabled = false })).StatusCode);
        var id = await UploadAsync("a.txt");
        await RunJobsAsync();

        var detail = await (await SendAsync(HttpMethod.Get, $"/api/v1/files/{id}")).Content.ReadFromJsonAsync<JsonElement>();
        var item = detail.GetProperty("processing").EnumerateArray().Single(p => p.GetProperty("processor").GetString() == Scripted);
        Assert.Equal("skipped", item.GetProperty("state").GetString());
        Assert.Equal("disabled", item.GetProperty("skipReason").GetString());
    }

    [Fact]
    public async Task Starting_an_action_twice_runs_it_once()
    {
        await StartAsync(ProcessBulkJob.Actions.Regenerate);
        await StartAsync(ProcessBulkJob.Actions.Regenerate);

        Assert.Equal(1, await WithDb(db => db.Jobs.CountAsync(j => j.Type == ProcessBulkJob.Type)));
    }

    [Fact]
    public async Task Actions_are_checked_and_only_for_administrators()
    {
        var unknown = await SendAsync(HttpMethod.Post, $"/api/v1/processing/processors/{Scripted}/actions/explode");
        Assert.Equal(HttpStatusCode.BadRequest, unknown.StatusCode);
        Assert.Contains("processor_action_unknown", await unknown.Content.ReadAsStringAsync());
        Assert.Equal(HttpStatusCode.NotFound, (await SendAsync(HttpMethod.Post, "/api/v1/processing/processors/nope/actions/regenerate")).StatusCode);

        _factory.CreateUser("bob");
        var cookie = await _factory.LoginAsync("bob");
        Assert.Equal(HttpStatusCode.Forbidden, (await SendAsync(HttpMethod.Get, "/api/v1/processing/processors/status", cookie: cookie)).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await SendAsync(HttpMethod.Post, $"/api/v1/processing/processors/{Scripted}/actions/regenerate", cookie: cookie)).StatusCode);
    }

    [Fact]
    public async Task Processors_read_local_originals_in_place()
    {
        string? path = null;
        ScriptedProcessor.Inspect = content => path = Read(content);
        var id = await UploadAsync("direct.txt", "direct content");

        await RunJobsAsync();

        Assert.Equal(ProcessorRunState.Succeeded, (await RunAsync(id)).State);
        Assert.NotNull(path);
        Assert.StartsWith(Path.GetFullPath(_factory.DataDir), Path.GetFullPath(path));
    }

    [Fact]
    public async Task Processors_get_a_seekable_copy_when_storage_streams_only_forward()
    {
        FlakyStorage.Unseekable = true;
        string? path = null;
        bool? released = null;
        ScriptedProcessor.Inspect = content =>
        {
            path = Read(content);
            released = FlakyStorage.Opened?.Disposed;
        };
        var id = await UploadAsync("copied.txt", "direct content");

        await RunJobsAsync();

        Assert.Equal(ProcessorRunState.Succeeded, (await RunAsync(id)).State);
        Assert.NotNull(path);
        Assert.DoesNotContain(Path.GetFullPath(_factory.DataDir), Path.GetFullPath(path));
        Assert.True(released);
        Assert.False(File.Exists(path));
    }

    /// <summary>Checks the stream reads the original twice from the start, and returns the file it reads from.</summary>
    private static string Read(Stream content)
    {
        Assert.True(content.CanSeek);
        Assert.False(content.CanWrite);
        Assert.Equal(0, content.Position);
        for (var i = 0; i < 2; i++)
        {
            content.Position = 0;
            using var reader = new StreamReader(content, leaveOpen: true);
            Assert.Equal("direct content", reader.ReadToEnd());
        }
        content.Position = 0;
        return Assert.IsType<FileStream>(content).Name;
    }

    /// <summary>Gives the file new content the way a workflow writing into a reserved upload does.</summary>
    private async Task ReplaceContentAsync(Guid fileId, Guid blobId)
    {
        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AvenvailDbContext>();
        var processing = scope.ServiceProvider.GetRequiredService<FileProcessing>();
        var file = await db.Files.SingleAsync(f => f.Id == fileId);
        file.BlobId = blobId;
        await processing.ContentReplacedAsync(fileId, CancellationToken.None);
        await processing.QueueAsync(file, ct: CancellationToken.None);
        await db.SaveChangesAsync();
    }

    private async Task<Guid> OtherBlobAsync()
    {
        var other = await UploadAsync("other.txt", "other content");
        await RunJobsAsync();
        return await WithDb(db => db.Files.Where(f => f.Id == other).Select(f => f.BlobId).SingleAsync()) ?? throw new InvalidOperationException("no blob");
    }

    [Fact]
    public async Task Content_replaced_during_processing_is_processed_after_all()
    {
        var replacement = await OtherBlobAsync();
        var id = await UploadAsync("a.txt");
        var calls = 0;
        ScriptedProcessor.During = async file =>
        {
            if (file.Id == id && calls++ == 0)
            {
                await ReplaceContentAsync(id, replacement);
            }
        };

        await RunJobsAsync();

        Assert.Equal(2, calls);
        var run = await RunAsync(id);
        Assert.Equal(ProcessorRunState.Succeeded, run.State);
        Assert.Equal(replacement, run.SourceBlobId);
        Assert.Equal(replacement, await WithDb(db => db.Derivatives.Where(d => d.FileId == id).Select(d => d.SourceBlobId).SingleAsync()));
    }

    [Fact]
    public async Task A_failure_on_replaced_content_is_discarded()
    {
        var replacement = await OtherBlobAsync();
        var id = await UploadAsync("a.txt");
        var calls = 0;
        ScriptedProcessor.During = async file =>
        {
            if (file.Id == id && calls++ == 0)
            {
                await ReplaceContentAsync(id, replacement);
                throw new PermanentJobException("The old content is damaged.");
            }
        };

        await RunJobsAsync();

        var run = await RunAsync(id);
        Assert.Equal(ProcessorRunState.Succeeded, run.State);
        Assert.Null(run.Error);
        Assert.Equal(replacement, run.SourceBlobId);
    }

    [Fact]
    public async Task A_file_trashed_during_processing_is_processed_after_restore()
    {
        var id = await UploadAsync("a.txt");
        var calls = 0;
        ScriptedProcessor.During = async file =>
        {
            if (calls++ == 0)
            {
                Assert.Equal(HttpStatusCode.NoContent, (await SendAsync(HttpMethod.Delete, $"/api/v1/files/{id}")).StatusCode);
            }
        };
        await RunJobsAsync();

        var run = await RunAsync(id);
        Assert.Equal(ProcessorRunState.Skipped, run.State);
        Assert.Equal(ProcessorSkipReasons.Trashed, run.SkipReason);
        Assert.Equal(0, await OutputCountAsync(id));

        Assert.Equal(HttpStatusCode.OK, (await SendAsync(HttpMethod.Post, $"/api/v1/trash/{id}/restore")).StatusCode);
        await RunJobsAsync();

        Assert.Equal(ProcessorRunState.Succeeded, (await RunAsync(id)).State);
        Assert.Equal(2, await OutputCountAsync(id));
    }

    [Fact]
    public async Task Output_deleted_during_processing_stays_deleted()
    {
        var id = await UploadAsync("a.txt");
        await RunJobsAsync();
        var runner = _factory.Services.GetRequiredService<JobRunner>();
        ScriptedProcessor.During = async _ =>
        {
            ScriptedProcessor.During = null;
            await StartAsync(ProcessBulkJob.Actions.RemoveOutput);
            while (await runner.ClaimAsync("nested", CancellationToken.None) is { } job)
            {
                Assert.Equal(ProcessBulkJob.Type, job.Type);
                await runner.RunAsync(job, CancellationToken.None);
            }
        };

        await StartAsync(ProcessBulkJob.Actions.Regenerate);
        await RunJobsAsync();

        Assert.Equal(0, await OutputCountAsync(id));
        var run = await RunAsync(id);
        Assert.Equal(ProcessorRunState.Skipped, run.State);
        Assert.Equal(ProcessorSkipReasons.Removed, run.SkipReason);
        Assert.Equal(0, await WithDb(db => db.Blobs.CountAsync(b => b.State == BlobState.Pending)));
    }

    [Fact]
    public async Task Deleted_output_stays_deleted_after_a_processor_upgrade()
    {
        var id = await UploadAsync("a.txt");
        await RunJobsAsync();
        await StartAsync(ProcessBulkJob.Actions.RemoveOutput);
        await RunJobsAsync();

        ScriptedProcessor.CurrentVersion = 2;
        using (var scope = _factory.Services.CreateScope())
        {
            scope.ServiceProvider.GetRequiredService<JobQueue>().Add(ProcessBacklogJob.Type);
            await scope.ServiceProvider.GetRequiredService<AvenvailDbContext>().SaveChangesAsync();
        }
        await RunJobsAsync();

        Assert.Equal(0, await OutputCountAsync(id));
        Assert.Equal(ProcessorSkipReasons.Removed, (await RunAsync(id)).SkipReason);
    }

    [Fact]
    public async Task Storage_failing_to_save_output_is_recorded_as_a_failure_once_retries_run_out()
    {
        FlakyStorage.FailDerivatives = true;
        var id = await UploadAsync("a.txt");

        await RunJobsAsync();

        var run = await RunAsync(id);
        Assert.Equal(ProcessorRunState.Failed, run.State);
        Assert.Equal(ProcessorErrorKinds.Transient, run.ErrorKind);
        Assert.Equal("IOException: The disk is full.", run.Error);
        Assert.Equal(0, await OutputCountAsync(id));
        Assert.Equal(0, await WithDb(db => db.Blobs.CountAsync(b => b.State == BlobState.Pending)));
    }

    [Fact]
    public async Task A_waiting_run_whose_job_is_gone_is_queued_again()
    {
        var id = await UploadAsync("a.txt");
        await WithDb(db => db.Jobs.Where(j => j.Type == FileProcessorJob.TypeFor(Scripted)).ExecuteDeleteAsync());
        Assert.Equal(ProcessorRunState.Queued, (await RunAsync(id)).State);

        using (var scope = _factory.Services.CreateScope())
        {
            scope.ServiceProvider.GetRequiredService<JobQueue>().Add(ProcessBacklogJob.Type);
            await scope.ServiceProvider.GetRequiredService<AvenvailDbContext>().SaveChangesAsync();
        }
        await RunJobsAsync();

        Assert.Equal(ProcessorRunState.Succeeded, (await RunAsync(id)).State);
    }

    private async Task AddLegacyJobAsync(Guid fileId)
    {
        using var scope = _factory.Services.CreateScope();
        scope.ServiceProvider.GetRequiredService<JobQueue>().AddJson(FileProcessorJob.TypeFor(Scripted), JsonSerializer.Serialize(new { fileId }),
            FileProcessing.DedupKey(Scripted, fileId));
        await scope.ServiceProvider.GetRequiredService<AvenvailDbContext>().SaveChangesAsync();
    }

    [Fact]
    public async Task A_job_from_before_attempts_does_not_act_for_a_newer_attempt()
    {
        var id = await UploadAsync("a.txt");
        await RunJobsAsync();
        await StartAsync(ProcessBulkJob.Actions.RemoveOutput);
        await RunJobsAsync();

        await AddLegacyJobAsync(id);
        await RunJobsAsync();

        Assert.Equal(0, await OutputCountAsync(id));
        Assert.Equal(ProcessorSkipReasons.Removed, (await RunAsync(id)).SkipReason);
    }

    [Fact]
    public async Task A_job_from_before_attempts_processes_a_run_that_never_had_one()
    {
        var id = await UploadAsync("a.txt");
        await WithDb(db => db.Jobs.Where(j => j.Type == FileProcessorJob.TypeFor(Scripted)).ExecuteDeleteAsync());
        await WithDb(db => db.ProcessorRuns.Where(r => r.FileId == id).ExecuteUpdateAsync(s => s.SetProperty(r => r.Attempt, (Guid?)null)));

        await AddLegacyJobAsync(id);
        await RunJobsAsync();

        Assert.Equal(ProcessorRunState.Succeeded, (await RunAsync(id)).State);
        Assert.Equal(2, await OutputCountAsync(id));
    }
}
