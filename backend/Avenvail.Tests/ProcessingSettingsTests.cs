using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Avenvail.Api.Data;
using Avenvail.Api.Jobs;
using Avenvail.Api.Processing;
using Avenvail.Plugins;

namespace Avenvail.Tests;

public sealed class ProcessingSettingsTests : IDisposable
{
    private const string Thumbnails = "avenvail.images.thumbnails";
    private const string DocumentText = "avenvail.documents.text";

    private readonly AvenvailFactory _factory = new();

    public void Dispose() => _factory.Dispose();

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

    private async Task<HttpResponseMessage> SendAsync(HttpMethod method, string path, object? body = null, string? cookie = null)
    {
        cookie ??= await _factory.LoginAsync();
        using var client = _factory.AnonymousClient();
        return await client.SendAsync(AvenvailFactory.SameOrigin(method, path, body is null ? null : JsonContent.Create(body), cookie));
    }

    private async Task<JsonElement> SetAsync(string processor, bool enabled, long? maxInputBytes = null)
    {
        var response = await SendAsync(HttpMethod.Put, $"/api/v1/processing/processors/{processor}", new { enabled, maxInputBytes });
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        return await response.Content.ReadFromJsonAsync<JsonElement>();
    }

    private Task<ProcessorRun?> RunAsync(Guid fileId, string processor) =>
        WithDb(db => db.ProcessorRuns.AsNoTracking().SingleOrDefaultAsync(r => r.FileId == fileId && r.Processor == processor));

    private Task<int> ThumbnailCountAsync(Guid fileId) => WithDb(db => db.Derivatives.CountAsync(d => d.FileId == fileId));

    [Fact]
    public async Task Lists_every_processor_with_its_defaults()
    {
        var response = await SendAsync(HttpMethod.Get, "/api/v1/processing/processors");
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var items = (await response.Content.ReadFromJsonAsync<JsonElement>()).EnumerateArray().ToDictionary(i => i.GetProperty("id").GetString()!);

        var thumbnails = items[Thumbnails];
        Assert.Equal("Image thumbnails", thumbnails.GetProperty("name").GetString());
        Assert.True(thumbnails.GetProperty("enabled").GetBoolean());
        Assert.True(thumbnails.GetProperty("enabledByDefault").GetBoolean());
        Assert.False(thumbnails.GetProperty("customized").GetBoolean());
        Assert.Equal(JsonValueKind.Null, thumbnails.GetProperty("maxInputLimit").ValueKind);

        var text = items[DocumentText];
        Assert.Equal(100L * 1024 * 1024, text.GetProperty("maxInputLimit").GetInt64());
        Assert.Equal(100L * 1024 * 1024, text.GetProperty("maxInputBytes").GetInt64());
        Assert.Contains("avenvail.documents.pdf-thumbnail", items.Keys);
    }

    [Fact]
    public async Task Only_administrators_see_or_change_processing_settings()
    {
        _factory.CreateUser("bob");
        var cookie = await _factory.LoginAsync("bob");

        Assert.Equal(HttpStatusCode.Forbidden, (await SendAsync(HttpMethod.Get, "/api/v1/processing/processors", cookie: cookie)).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await SendAsync(HttpMethod.Put, $"/api/v1/processing/processors/{Thumbnails}", new { enabled = false }, cookie)).StatusCode);

        using var token = _factory.TokenClient();
        Assert.NotEqual(HttpStatusCode.OK, (await token.GetAsync("/api/v1/processing/processors")).StatusCode);
    }

    [Fact]
    public async Task Turning_a_processor_off_skips_new_files_and_turning_it_on_processes_them()
    {
        var item = await SetAsync(Thumbnails, enabled: false);
        Assert.False(item.GetProperty("enabled").GetBoolean());
        Assert.True(item.GetProperty("customized").GetBoolean());

        var id = await UploadAsync(ProcessingTests.Png(40, 20), "off.png");
        await RunJobsAsync();

        var run = await RunAsync(id, Thumbnails);
        Assert.Equal(ProcessorRunState.Skipped, run!.State);
        Assert.Equal(ProcessorSkipReasons.Disabled, run.SkipReason);
        Assert.Equal(0, await ThumbnailCountAsync(id));

        await SetAsync(Thumbnails, enabled: true);
        await RunJobsAsync();

        Assert.Equal(ProcessorRunState.Succeeded, (await RunAsync(id, Thumbnails))!.State);
        Assert.Equal(1, await ThumbnailCountAsync(id));
    }

    [Fact]
    public async Task A_file_queued_before_the_processor_was_turned_off_is_skipped()
    {
        var id = await UploadAsync(ProcessingTests.Png(40, 20), "queued.png");
        await SetAsync(Thumbnails, enabled: false);

        await RunJobsAsync();

        Assert.Equal(ProcessorSkipReasons.Disabled, (await RunAsync(id, Thumbnails))!.SkipReason);
        Assert.Equal(0, await ThumbnailCountAsync(id));
    }

    [Fact]
    public async Task Files_over_the_automatic_limit_are_skipped_and_reconsidered_when_it_is_raised()
    {
        var bytes = ProcessingTests.Png(400, 400);
        await SetAsync(Thumbnails, enabled: true, maxInputBytes: 100);
        var id = await UploadAsync(bytes, "big.png");
        await RunJobsAsync();
        Assert.Equal(ProcessorSkipReasons.TooLarge, (await RunAsync(id, Thumbnails))!.SkipReason);

        await SetAsync(Thumbnails, enabled: true, maxInputBytes: 200);
        await RunJobsAsync();
        Assert.Equal(ProcessorSkipReasons.TooLarge, (await RunAsync(id, Thumbnails))!.SkipReason);

        await SetAsync(Thumbnails, enabled: true, maxInputBytes: null);
        await RunJobsAsync();
        Assert.Equal(ProcessorRunState.Succeeded, (await RunAsync(id, Thumbnails))!.State);
    }

    [Fact]
    public async Task Changing_settings_never_regenerates_existing_results()
    {
        var id = await UploadAsync(ProcessingTests.Png(40, 20), "done.png");
        await RunJobsAsync();
        var derivative = await WithDb(db => db.Derivatives.AsNoTracking().SingleAsync(d => d.FileId == id));

        await SetAsync(Thumbnails, enabled: false);
        await SetAsync(Thumbnails, enabled: true, maxInputBytes: 10);
        await SetAsync(Thumbnails, enabled: true, maxInputBytes: null);
        await RunJobsAsync();

        var after = await WithDb(db => db.Derivatives.AsNoTracking().SingleAsync(d => d.FileId == id));
        Assert.Equal(derivative.Id, after.Id);
        Assert.Equal(ProcessorRunState.Succeeded, (await RunAsync(id, Thumbnails))!.State);
    }

    [Fact]
    public async Task A_processor_can_be_run_by_hand_on_a_file_while_automatic_processing_is_off()
    {
        await SetAsync(Thumbnails, enabled: false);
        var id = await UploadAsync(ProcessingTests.Png(40, 20), "manual.png");
        await RunJobsAsync();
        Assert.Equal(0, await ThumbnailCountAsync(id));

        var response = await SendAsync(HttpMethod.Post, $"/api/v1/files/{id}/reprocess?processor={Thumbnails}");
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        await RunJobsAsync();

        Assert.Equal(ProcessorRunState.Succeeded, (await RunAsync(id, Thumbnails))!.State);
        Assert.Equal(1, await ThumbnailCountAsync(id));
    }

    [Fact]
    public async Task Reprocessing_every_processor_still_follows_the_settings()
    {
        await SetAsync(Thumbnails, enabled: false);
        var id = await UploadAsync(ProcessingTests.Png(40, 20), "auto.png");
        await RunJobsAsync();

        Assert.Equal(HttpStatusCode.OK, (await SendAsync(HttpMethod.Post, $"/api/v1/files/{id}/reprocess")).StatusCode);
        await RunJobsAsync();

        Assert.Equal(0, await ThumbnailCountAsync(id));
    }

    [Fact]
    public async Task Running_a_processor_by_hand_needs_one_that_handles_the_file()
    {
        var id = await UploadAsync(ProcessingTests.Png(40, 20), "photo.png");

        Assert.Equal(HttpStatusCode.NotFound, (await SendAsync(HttpMethod.Post, $"/api/v1/files/{id}/reprocess?processor=example.nope")).StatusCode);
        var unsupported = await SendAsync(HttpMethod.Post, $"/api/v1/files/{id}/reprocess?processor={DocumentText}");
        Assert.Equal(HttpStatusCode.BadRequest, unsupported.StatusCode);
        Assert.Equal("processor_unsupported", (await unsupported.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("code").GetString());
    }

    [Fact]
    public async Task Limits_must_be_positive_and_within_the_processors_own()
    {
        var zero = await SendAsync(HttpMethod.Put, $"/api/v1/processing/processors/{DocumentText}", new { enabled = true, maxInputBytes = 0 });
        Assert.Equal(HttpStatusCode.BadRequest, zero.StatusCode);
        Assert.Equal("processor_limit_invalid", (await zero.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("code").GetString());

        var high = await SendAsync(HttpMethod.Put, $"/api/v1/processing/processors/{DocumentText}", new { enabled = true, maxInputBytes = 200L * 1024 * 1024 });
        Assert.Equal(HttpStatusCode.BadRequest, high.StatusCode);
        Assert.Equal("processor_limit_too_high", (await high.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("code").GetString());

        Assert.Equal(HttpStatusCode.NotFound, (await SendAsync(HttpMethod.Put, "/api/v1/processing/processors/example.nope", new { enabled = true })).StatusCode);

        var lower = await SetAsync(DocumentText, enabled: true, maxInputBytes: 1024);
        Assert.Equal(1024, lower.GetProperty("maxInputBytes").GetInt64());
    }

    [Fact]
    public async Task Restoring_defaults_removes_the_setting_and_reconsiders_skipped_files()
    {
        await SetAsync(Thumbnails, enabled: false);
        var id = await UploadAsync(ProcessingTests.Png(40, 20), "reset.png");
        await RunJobsAsync();

        var response = await SendAsync(HttpMethod.Delete, $"/api/v1/processing/processors/{Thumbnails}");
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var item = await response.Content.ReadFromJsonAsync<JsonElement>();
        Assert.True(item.GetProperty("enabled").GetBoolean());
        Assert.False(item.GetProperty("customized").GetBoolean());
        Assert.Equal(0, await WithDb(db => db.ProcessorSettings.CountAsync()));

        await RunJobsAsync();
        Assert.Equal(1, await ThumbnailCountAsync(id));
    }

    [Fact]
    public async Task Processing_again_while_off_keeps_the_output_and_turning_on_does_not_redo_it()
    {
        var id = await UploadAsync(ProcessingTests.Png(40, 20), "kept.png");
        await RunJobsAsync();
        var derivative = await WithDb(db => db.Derivatives.AsNoTracking().SingleAsync(d => d.FileId == id));

        await SetAsync(Thumbnails, enabled: false);
        Assert.Equal(HttpStatusCode.OK, (await SendAsync(HttpMethod.Post, $"/api/v1/files/{id}/reprocess")).StatusCode);
        await RunJobsAsync();
        Assert.Equal(ProcessorRunState.Succeeded, (await RunAsync(id, Thumbnails))!.State);

        await SetAsync(Thumbnails, enabled: true);
        await RunJobsAsync();

        Assert.Equal(derivative.Id, (await WithDb(db => db.Derivatives.AsNoTracking().SingleAsync(d => d.FileId == id))).Id);
        Assert.Equal(0, await WithDb(db => db.Jobs.CountAsync(j => j.Type == FileProcessorJob.TypeFor(Thumbnails) && j.CreatedAt > derivative.CreatedAt)));
    }

    [Fact]
    public async Task A_manual_request_while_a_job_is_claimed_gets_its_own_attempt()
    {
        var id = await UploadAsync(ProcessingTests.Png(40, 20), "claimed.png");
        await SetAsync(Thumbnails, enabled: false);
        var runner = _factory.Services.GetRequiredService<JobRunner>();
        ClaimedJob? claimed = null;
        while (await runner.ClaimAsync("test", CancellationToken.None) is { } job)
        {
            if (job.Type == FileProcessorJob.TypeFor(Thumbnails))
            {
                claimed = job;
                break;
            }
            await runner.RunAsync(job, CancellationToken.None);
        }
        Assert.NotNull(claimed);

        Assert.Equal(HttpStatusCode.OK, (await SendAsync(HttpMethod.Post, $"/api/v1/files/{id}/reprocess?processor={Thumbnails}")).StatusCode);
        await runner.RunAsync(claimed, CancellationToken.None);
        Assert.Equal(ProcessorRunState.Queued, (await RunAsync(id, Thumbnails))!.State);
        await RunJobsAsync();

        var run = await RunAsync(id, Thumbnails);
        Assert.Equal(ProcessorRunState.Succeeded, run!.State);
        Assert.False(run.ManualRequested);
        Assert.Equal(1, await ThumbnailCountAsync(id));
    }

    [Fact]
    public async Task A_manual_request_after_a_running_job_decided_to_skip_gets_its_own_job()
    {
        var id = await UploadAsync(ProcessingTests.Png(40, 20), "decided.png");
        await SetAsync(Thumbnails, enabled: false);
        var runner = _factory.Services.GetRequiredService<JobRunner>();
        ClaimedJob? claimed = null;
        while (await runner.ClaimAsync("test", CancellationToken.None) is { } job)
        {
            if (job.Type == FileProcessorJob.TypeFor(Thumbnails))
            {
                claimed = job;
                break;
            }
            await runner.RunAsync(job, CancellationToken.None);
        }
        Assert.NotNull(claimed);
        // The claimed job has recorded its skip but hasn't been marked complete yet.
        await WithDb(db => db.ProcessorRuns.Where(r => r.FileId == id && r.Processor == Thumbnails).ExecuteUpdateAsync(s => s
            .SetProperty(r => r.State, ProcessorRunState.Skipped)
            .SetProperty(r => r.SkipReason, ProcessorSkipReasons.Disabled)));

        Assert.Equal(HttpStatusCode.OK, (await SendAsync(HttpMethod.Post, $"/api/v1/files/{id}/reprocess?processor={Thumbnails}")).StatusCode);
        Assert.Equal(1, await WithDb(db => db.Jobs.CountAsync(j => j.State == JobState.Queued && j.DedupKey!.StartsWith(FileProcessing.DedupKey(Thumbnails, id) + ":"))));

        await RunJobsAsync();
        Assert.Equal(ProcessorRunState.Succeeded, (await RunAsync(id, Thumbnails))!.State);
        Assert.Equal(1, await ThumbnailCountAsync(id));
    }

    [Fact]
    public async Task A_backlog_scan_after_a_running_job_decided_to_skip_queues_a_follow_up()
    {
        var id = await UploadAsync(ProcessingTests.Png(40, 20), "scan-race.png");
        await SetAsync(Thumbnails, enabled: false);
        var runner = _factory.Services.GetRequiredService<JobRunner>();
        ClaimedJob? claimed = null;
        while (await runner.ClaimAsync("test", CancellationToken.None) is { } job)
        {
            if (job.Type == FileProcessorJob.TypeFor(Thumbnails))
            {
                claimed = job;
                break;
            }
            await runner.RunAsync(job, CancellationToken.None);
        }
        Assert.NotNull(claimed);
        // The claimed job has recorded its skip under the old settings but hasn't been marked complete yet.
        var stale = await WithDb(db => db.ProcessorSettings.AsNoTracking().Select(s => s.UpdatedAt).SingleAsync());
        await WithDb(db => db.ProcessorRuns.Where(r => r.FileId == id && r.Processor == Thumbnails).ExecuteUpdateAsync(s => s
            .SetProperty(r => r.State, ProcessorRunState.Skipped)
            .SetProperty(r => r.SkipReason, ProcessorSkipReasons.Disabled)
            .SetProperty(r => r.SettingsStamp, stale.Ticks)));

        await SetAsync(Thumbnails, enabled: true);
        while (await runner.ClaimAsync("test", CancellationToken.None) is { } job)
        {
            await runner.RunAsync(job, CancellationToken.None);
        }

        Assert.Equal(ProcessorRunState.Succeeded, (await RunAsync(id, Thumbnails))!.State);
        Assert.Equal(1, await ThumbnailCountAsync(id));
    }

    [Fact]
    public async Task Overlapping_backlog_scans_queue_each_skipped_file_once()
    {
        await SetAsync(Thumbnails, enabled: false);
        var ids = new List<Guid>();
        for (var i = 0; i < 3; i++)
        {
            ids.Add(await UploadAsync(ProcessingTests.Png(40 + i, 20), $"skip-{i}.png"));
        }
        await RunJobsAsync();
        await WithDb(db => db.ProcessorSettings.Where(s => s.Processor == Thumbnails).ExecuteUpdateAsync(s => s
            .SetProperty(x => x.Enabled, true).SetProperty(x => x.UpdatedAt, DateTime.UtcNow)));
        var before = await WithDb(db => db.Jobs.CountAsync(j => j.Type == FileProcessorJob.TypeFor(Thumbnails)));

        using (var scope = _factory.Services.CreateScope())
        {
            var queue = scope.ServiceProvider.GetRequiredService<JobQueue>();
            queue.Add(ProcessBacklogJob.Type);
            queue.Add(ProcessBacklogJob.Type);
            await scope.ServiceProvider.GetRequiredService<AvenvailDbContext>().SaveChangesAsync();
        }
        var runner = _factory.Services.GetRequiredService<JobRunner>();
        var scans = new List<ClaimedJob>();
        while (scans.Count < 2 && await runner.ClaimAsync("test", CancellationToken.None) is { } job)
        {
            if (job.Type == ProcessBacklogJob.Type)
            {
                scans.Add(job);
            }
        }
        await Task.WhenAll(scans.Select(j => runner.RunAsync(j, CancellationToken.None)));

        Assert.Equal(before + ids.Count, await WithDb(db => db.Jobs.CountAsync(j => j.Type == FileProcessorJob.TypeFor(Thumbnails))));
        await RunJobsAsync();
        foreach (var id in ids)
        {
            Assert.Equal(1, await ThumbnailCountAsync(id));
        }
    }

    [Fact]
    public async Task Saving_settings_queues_at_most_one_waiting_scan()
    {
        await SetAsync(Thumbnails, enabled: false);
        await SetAsync(Thumbnails, enabled: true);
        await SetAsync(Thumbnails, enabled: true, maxInputBytes: 1024);

        var now = DateTime.UtcNow;
        Assert.Equal(1, await WithDb(db => db.Jobs.CountAsync(j => j.Type == ProcessBacklogJob.Type && j.State == JobState.Queued && j.DueAt <= now)));
    }

    [Fact]
    public async Task A_skip_decided_under_older_settings_is_reconsidered_by_the_next_backlog_run()
    {
        await SetAsync(Thumbnails, enabled: false);
        var id = await UploadAsync(ProcessingTests.Png(40, 20), "stale.png");
        await RunJobsAsync();
        var stale = (await RunAsync(id, Thumbnails))!.SettingsStamp;

        // Another request turned the processor on while a backlog scan kept skipping with the old settings.
        await SetAsync(Thumbnails, enabled: true);
        await WithDb(async db =>
        {
            await db.Jobs.Where(j => j.State == JobState.Queued).ExecuteDeleteAsync();
            return await db.ProcessorRuns.Where(r => r.FileId == id).ExecuteUpdateAsync(s => s
                .SetProperty(r => r.State, ProcessorRunState.Skipped)
                .SetProperty(r => r.SkipReason, ProcessorSkipReasons.Disabled)
                .SetProperty(r => r.SettingsStamp, stale));
        });

        using (var scope = _factory.Services.CreateScope())
        {
            scope.ServiceProvider.GetRequiredService<JobQueue>().Add(ProcessBacklogJob.Type);
            await scope.ServiceProvider.GetRequiredService<AvenvailDbContext>().SaveChangesAsync();
        }
        await RunJobsAsync();

        Assert.Equal(ProcessorRunState.Succeeded, (await RunAsync(id, Thumbnails))!.State);
        Assert.Equal(1, await ThumbnailCountAsync(id));
    }

    [Fact]
    public async Task A_long_job_reads_settings_again_after_a_refresh()
    {
        using var scope = _factory.Services.CreateScope();
        var processing = scope.ServiceProvider.GetRequiredService<FileProcessing>();
        var processor = processing.Processors.Single(p => p.Id == Thumbnails);
        Assert.True((await processing.SettingAsync(processor, CancellationToken.None)).Setting.Enabled);

        await SetAsync(Thumbnails, enabled: false);
        Assert.True((await processing.SettingAsync(processor, CancellationToken.None)).Setting.Enabled);
        processing.RefreshSettings();
        Assert.False((await processing.SettingAsync(processor, CancellationToken.None)).Setting.Enabled);
    }

    [Fact]
    public async Task Simultaneous_updates_all_succeed_and_the_last_one_wins()
    {
        var cookie = await _factory.LoginAsync();
        var limits = Enumerable.Range(1, 8).Select(i => (long)i * 1024 * 1024).ToList();
        var responses = await Task.WhenAll(limits.Select(limit =>
            SendAsync(HttpMethod.Put, $"/api/v1/processing/processors/{DocumentText}", new { enabled = true, maxInputBytes = limit }, cookie)));

        Assert.All(responses, r => Assert.Equal(HttpStatusCode.OK, r.StatusCode));
        var setting = await WithDb(db => db.ProcessorSettings.AsNoTracking().SingleAsync(s => s.Processor == DocumentText));
        Assert.Contains(setting.MaxInputBytes!.Value, limits);

        var both = await Task.WhenAll(
            SendAsync(HttpMethod.Put, $"/api/v1/processing/processors/{Thumbnails}", new { enabled = false }, cookie),
            SendAsync(HttpMethod.Delete, $"/api/v1/processing/processors/{DocumentText}", cookie: cookie));
        Assert.All(both, r => Assert.Equal(HttpStatusCode.OK, r.StatusCode));
        Assert.Equal([Thumbnails], await WithDb(db => db.ProcessorSettings.Select(s => s.Processor).ToListAsync()));
    }

    [Fact]
    public void Effective_settings_never_exceed_the_processors_own_limit()
    {
        var processor = new Avenvail.Plugins.Documents.DocumentTextProcessor();
        var limit = processor.Info.MaxInputBytes;

        Assert.Equal(new EffectiveProcessorSetting(true, limit), FileProcessing.Effective(processor, null));
        Assert.Equal(new EffectiveProcessorSetting(false, limit), FileProcessing.Effective(processor, new ProcessorSetting { Processor = processor.Id, Enabled = false }));
        Assert.Equal(new EffectiveProcessorSetting(true, 10), FileProcessing.Effective(processor, new ProcessorSetting { Processor = processor.Id, Enabled = true, MaxInputBytes = 10 }));
        Assert.Equal(new EffectiveProcessorSetting(true, limit), FileProcessing.Effective(processor, new ProcessorSetting { Processor = processor.Id, Enabled = true, MaxInputBytes = long.MaxValue }));
    }

    [Fact]
    public void Asking_by_hand_overrides_the_administrators_limit_but_not_the_processors_own()
    {
        var processor = new LimitedProcessor();
        var setting = new EffectiveProcessorSetting(true, 5);

        Assert.Equal(ProcessorSkipReasons.TooLarge, FileProcessing.SkipReason(processor, setting, File(10), ProcessingMode.Automatic));
        Assert.Null(FileProcessing.SkipReason(processor, setting, File(10), ProcessingMode.Manual));
        Assert.Equal(ProcessorSkipReasons.OverProcessorLimit, FileProcessing.SkipReason(processor, setting, File(11), ProcessingMode.Manual));
        Assert.Equal(ProcessorSkipReasons.Unsupported, FileProcessing.SkipReason(new Avenvail.Plugins.Documents.DocumentTextProcessor(), setting, File(long.MaxValue), ProcessingMode.Manual));
        Assert.False(FileProcessing.Handles(processor, File(11)));

        static ProcessorFile File(long size) => new(Guid.NewGuid(), "a.bin", "application/octet-stream", size);
    }

    private sealed class LimitedProcessor : IFileProcessor
    {
        public string Id => "example.limited";
        public int Version => 1;
        public ProcessorInfo Info => new("Limited", "", MaxInputBytes: 10);
        public bool Accepts(ProcessorFile file) => true;
        public Task<ProcessorResult> ProcessAsync(ProcessorFile file, Stream content, CancellationToken ct) => throw new NotSupportedException();
    }
}
