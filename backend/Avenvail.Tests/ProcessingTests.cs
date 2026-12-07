using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using SkiaSharp;
using Avenvail.Api.Data;
using Avenvail.Api.Jobs;
using Avenvail.Api.Plugins;
using Avenvail.Api.Processing;
using Avenvail.Plugins;

namespace Avenvail.Tests;

/// <summary>A third-party style plugin: writes a PNG "derivative" for text files.</summary>
public sealed class TextBadgePlugin : IAvenvailPlugin
{
    public string Id => "example.text";

    public void Configure(IAvenvailPluginBuilder plugin) => plugin.AddFileProcessor<TextBadgeProcessor>();
}

public sealed class TextBadgeProcessor : IFileProcessor
{
    public static string ContentType { get; set; } = "image/png";

    public string Id => "example.text.badge";

    public int Version => 1;

    public bool Accepts(ProcessorFile file) => file.MimeType.StartsWith("text/plain", StringComparison.Ordinal);

    public Task<ProcessorResult> ProcessAsync(ProcessorFile file, Stream content, CancellationToken ct)
    {
        var result = new ProcessorResult();
        result.Derivatives.Add(new DerivativeOutput(DerivativeKinds.Thumbnail, ContentType, ProcessingTests.Png(8, 8), 8, 8));
        return Task.FromResult(result);
    }
}

public sealed class ProcessingTests : IDisposable
{
    private readonly AvenvailFactory _factory = new();

    public void Dispose() => _factory.Dispose();

    public static byte[] Png(int width, int height) => Encode(width, height, SKEncodedImageFormat.Png);

    private static byte[] Encode(int width, int height, SKEncodedImageFormat format)
    {
        using var bitmap = new SKBitmap(width, height);
        using (var canvas = new SKCanvas(bitmap))
        {
            canvas.Clear(SKColors.SteelBlue);
            using var paint = new SKPaint { Color = SKColors.Orange };
            canvas.DrawRect(0, 0, width / 2f, height / 2f, paint);
        }
        using var image = SKImage.FromBitmap(bitmap);
        return image.Encode(format, 90).ToArray();
    }

    /// <summary>A JPEG with an EXIF block holding an orientation and a date taken.</summary>
    internal static byte[] JpegWithExif(int width, int height, ushort orientation, string takenAt)
    {
        var jpeg = Encode(width, height, SKEncodedImageFormat.Jpeg);
        var tiff = new List<byte>();
        void U16(int v) => tiff.AddRange([(byte)v, (byte)(v >> 8)]);
        void U32(int v) => tiff.AddRange([(byte)v, (byte)(v >> 8), (byte)(v >> 16), (byte)(v >> 24)]);
        tiff.AddRange("II"u8.ToArray());
        U16(42);
        U32(8);
        U16(2);
        U16(0x0112); U16(3); U32(1); U16(orientation); U16(0);
        U16(0x8769); U16(4); U32(1); U32(8 + 2 + (2 * 12) + 4);
        U32(0);
        U16(1);
        U16(0x9003); U16(2); U32(20); U32(8 + 2 + (2 * 12) + 4 + 2 + 12 + 4);
        U32(0);
        tiff.AddRange(Encoding.ASCII.GetBytes(takenAt + "\0"));
        var payload = "Exif\0\0"u8.ToArray().Concat(tiff).ToArray();
        var segment = new List<byte> { 0xFF, 0xE1, (byte)((payload.Length + 2) >> 8), (byte)(payload.Length + 2) };
        segment.AddRange(payload);
        return [.. jpeg[..2], .. segment, .. jpeg[2..]];
    }

    private async Task<JsonElement> UploadAsync(byte[] bytes, string name, string? visibility = null)
    {
        var content = new MultipartFormDataContent();
        var file = new ByteArrayContent(bytes);
        file.Headers.ContentType = new MediaTypeHeaderValue("application/octet-stream");
        content.Add(file, "file", name);
        using var client = _factory.TokenClient();
        var response = await client.PostAsync(visibility is null ? "/api/v1/uploads" : $"/api/v1/uploads?visibility={visibility}", content);
        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        return await response.Content.ReadFromJsonAsync<JsonElement>();
    }

    private async Task RunJobsAsync(AvenvailFactory? factory = null)
    {
        var runner = (factory ?? _factory).Services.GetRequiredService<JobRunner>();
        while (await runner.ClaimAsync("test", CancellationToken.None) is { } job)
        {
            await runner.RunAsync(job, CancellationToken.None);
        }
    }

    private async Task<T> WithDb<T>(Func<AvenvailDbContext, Task<T>> action, AvenvailFactory? factory = null)
    {
        using var scope = (factory ?? _factory).Services.CreateScope();
        return await action(scope.ServiceProvider.GetRequiredService<AvenvailDbContext>());
    }

    private async Task<JsonElement> GetFileAsync(Guid id, string cookie)
    {
        using var client = _factory.AnonymousClient();
        var response = await client.SendAsync(AvenvailFactory.SameOrigin(HttpMethod.Get, $"/api/v1/files/{id}", cookie: cookie));
        return await response.Content.ReadFromJsonAsync<JsonElement>();
    }

    private static Guid Id(JsonElement upload) => upload.GetProperty("id").GetGuid();

    [Fact]
    public async Task Image_upload_gets_a_webp_thumbnail_and_its_size()
    {
        var upload = await UploadAsync(Png(2000, 1000), "wide.png");
        var id = Id(upload);

        await RunJobsAsync();

        var cookie = await _factory.LoginAsync();
        var file = await GetFileAsync(id, cookie);
        Assert.Equal(2000, file.GetProperty("width").GetInt32());
        Assert.Equal(1000, file.GetProperty("height").GetInt32());
        var thumbnailUrl = file.GetProperty("thumbnailUrl").GetString()!;
        Assert.StartsWith($"/api/v1/files/{id}/thumbnail?v=", thumbnailUrl, StringComparison.Ordinal);
        Assert.Equal("succeeded", file.GetProperty("processing")[0].GetProperty("state").GetString());

        using var client = _factory.AnonymousClient();
        var response = await client.SendAsync(AvenvailFactory.SameOrigin(HttpMethod.Get, thumbnailUrl, cookie: cookie));
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("image/webp", response.Content.Headers.ContentType!.MediaType);
        Assert.Equal("sandbox", response.Headers.GetValues("Content-Security-Policy").Single());
        using var thumb = SKBitmap.Decode(await response.Content.ReadAsByteArrayAsync());
        Assert.Equal(800, thumb.Width);
        Assert.Equal(400, thumb.Height);

        var list = await (await client.SendAsync(AvenvailFactory.SameOrigin(HttpMethod.Get, "/api/v1/files", cookie: cookie))).Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal(thumbnailUrl, list.GetProperty("items")[0].GetProperty("thumbnailUrl").GetString());
    }

    [Fact]
    public async Task Malformed_image_metadata_is_a_file_outcome_not_a_failed_job()
    {
        var bytes = Convert.FromBase64String("iVBORw0KGgoAAAANSUhEUgAAAAIAAAACCAYAAABytg0kAAAAFklEQVR4nGNgYPj/n4GBgYmBgYEBAB0EAwFBgnSWAAAAAElFTkSuQmCC");
        var id = Id(await UploadAsync(bytes, "short-chunk.png"));

        await RunJobsAsync();

        var file = await GetFileAsync(id, await _factory.LoginAsync());
        Assert.Equal("failed", file.GetProperty("processing")[0].GetProperty("state").GetString());
        Assert.Equal(0, await WithDb(db => db.Jobs.CountAsync(j => j.State == JobState.Failed || j.State == JobState.Queued)));
    }

    [Fact]
    public async Task Exif_orientation_and_date_taken_are_applied_and_the_thumbnail_has_no_metadata()
    {
        var upload = await UploadAsync(JpegWithExif(200, 100, orientation: 6, takenAt: "2024:05:01 10:20:30"), "phone.jpg");

        await RunJobsAsync();

        var file = await WithDb(db => db.Files.AsNoTracking().SingleAsync(f => f.Id == Id(upload)));
        Assert.Equal(100, file.Width);
        Assert.Equal(200, file.Height);
        Assert.Equal(new DateTime(2024, 5, 1, 10, 20, 30, DateTimeKind.Utc), file.TakenAt);

        var derivative = await WithDb(db => db.Derivatives.Include(d => d.Blob).AsNoTracking().SingleAsync(d => d.FileId == file.Id));
        Assert.Equal((100, 200), (derivative.Width, derivative.Height));
        var bytes = await File.ReadAllBytesAsync(_factory.StoredObjects().Single(p => p.Contains("derivatives", StringComparison.Ordinal)));
        Assert.DoesNotContain("Exif", Encoding.ASCII.GetString(bytes), StringComparison.Ordinal);
        Assert.DoesNotContain("2024:05:01", Encoding.ASCII.GetString(bytes), StringComparison.Ordinal);
    }

    [Fact]
    public async Task Original_is_never_modified()
    {
        var bytes = JpegWithExif(300, 200, orientation: 3, takenAt: "2020:01:02 03:04:05");
        var upload = await UploadAsync(bytes, "a.jpg");

        await RunJobsAsync();

        var cookie = await _factory.LoginAsync();
        using var client = _factory.AnonymousClient();
        var original = await client.SendAsync(AvenvailFactory.SameOrigin(HttpMethod.Get, $"/api/v1/files/{Id(upload)}/content", cookie: cookie));
        Assert.Equal(bytes, await original.Content.ReadAsByteArrayAsync());
    }

    [Fact]
    public async Task Files_without_a_processor_are_skipped_and_have_no_thumbnail()
    {
        var upload = await UploadAsync([0, 1, 2], "data.bin");

        await RunJobsAsync();

        var cookie = await _factory.LoginAsync();
        var file = await GetFileAsync(Id(upload), cookie);
        Assert.Equal(JsonValueKind.Null, file.GetProperty("thumbnailUrl").ValueKind);
        Assert.Equal(0, file.GetProperty("processing").GetArrayLength());
        using var client = _factory.AnonymousClient();
        var thumb = await client.SendAsync(AvenvailFactory.SameOrigin(HttpMethod.Get, $"/api/v1/files/{Id(upload)}/thumbnail", cookie: cookie));
        Assert.Equal(HttpStatusCode.NotFound, thumb.StatusCode);
        Assert.All(await WithDb(db => db.ProcessorRuns.Select(r => r.State).ToListAsync()), state => Assert.Equal(ProcessorRunState.Skipped, state));
    }

    [Fact]
    public async Task Unreadable_image_fails_without_breaking_the_file_and_can_be_retried()
    {
        byte[] broken = [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A, 1, 2, 3, 4, 5, 6, 7, 8];
        var upload = await UploadAsync(broken, "broken.png", "unlisted");
        var id = Id(upload);

        await RunJobsAsync();

        var cookie = await _factory.LoginAsync();
        var file = await GetFileAsync(id, cookie);
        var run = file.GetProperty("processing")[0];
        Assert.Equal("failed", run.GetProperty("state").GetString());
        Assert.Equal("The image could not be read.", run.GetProperty("error").GetString());
        Assert.Equal(JsonValueKind.Null, file.GetProperty("thumbnailUrl").ValueKind);

        using var client = _factory.AnonymousClient();
        var fallback = await client.SendAsync(AvenvailFactory.SameOrigin(HttpMethod.Get, $"/api/v1/files/{id}/thumbnail", cookie: cookie));
        Assert.Equal(HttpStatusCode.OK, fallback.StatusCode);
        Assert.Equal(broken, await fallback.Content.ReadAsByteArrayAsync());
        var raw = await client.GetAsync(upload.GetProperty("url").GetString());
        Assert.Equal(HttpStatusCode.OK, raw.StatusCode);

        var retry = await client.SendAsync(AvenvailFactory.SameOrigin(HttpMethod.Post, $"/api/v1/files/{id}/reprocess", cookie: cookie));
        Assert.Equal(HttpStatusCode.OK, retry.StatusCode);
        Assert.Equal("queued", (await retry.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("processing")[0].GetProperty("state").GetString());
        Assert.Equal(1, await WithDb(db => db.Jobs.CountAsync(j => j.State == JobState.Queued)));
    }

    [Fact]
    public async Task Share_links_serve_the_thumbnail_and_previews_show_the_full_image()
    {
        var upload = await UploadAsync(Png(1200, 900), "shot.png", "unlisted");
        Assert.EndsWith("/thumbnail", upload.GetProperty("thumbnailUrl").GetString(), StringComparison.Ordinal);
        var shareUrl = upload.GetProperty("shareUrl").GetString()!;
        using var client = _factory.AnonymousClient();

        var before = await client.GetAsync(shareUrl + "/thumbnail");
        Assert.Equal("image/png", before.Content.Headers.ContentType!.MediaType);

        await RunJobsAsync();

        var after = await client.GetAsync(shareUrl + "/thumbnail");
        Assert.Equal(HttpStatusCode.OK, after.StatusCode);
        Assert.Equal("image/webp", after.Content.Headers.ContentType!.MediaType);
        Assert.Equal("cross-origin", after.Headers.GetValues("Cross-Origin-Resource-Policy").Single());
        var page = await client.GetStringAsync(shareUrl);
        Assert.Contains($"<meta property=\"og:image\" content=\"{shareUrl}/raw/shot.png\">", page, StringComparison.Ordinal);
        Assert.Contains("<meta property=\"og:image:width\" content=\"1200\">", page, StringComparison.Ordinal);

        var token = shareUrl.Split('/')[^1];
        await WithDb(db => db.Shares.ExecuteUpdateAsync(s => s.SetProperty(x => x.RevokedAt, DateTime.UtcNow)));
        Assert.Equal(HttpStatusCode.NotFound, (await client.GetAsync($"/s/{token}/thumbnail")).StatusCode);
    }

    [Fact]
    public async Task Deleting_a_file_deletes_its_derivatives()
    {
        var upload = await UploadAsync(Png(50, 50), "small.png");
        await RunJobsAsync();
        Assert.Equal(2, _factory.StoredObjects().Count());

        using (var scope = _factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AvenvailDbContext>();
            var file = await db.Files.Include(f => f.Blob).Include(f => f.Shares).SingleAsync(f => f.Id == Id(upload));
            await scope.ServiceProvider.GetRequiredService<Avenvail.Api.Files.FileLifecycleService>().DeleteAsync([file], CancellationToken.None);
        }

        Assert.Empty(_factory.StoredObjects());
        Assert.Equal(0, await WithDb(db => db.Derivatives.CountAsync()));
    }

    [Fact]
    public async Task Reprocessing_replaces_the_old_thumbnail()
    {
        var upload = await UploadAsync(Png(300, 300), "square.png");
        await RunJobsAsync();
        var first = await WithDb(db => db.Derivatives.Select(d => d.BlobId).SingleAsync());

        var cookie = await _factory.LoginAsync();
        using var client = _factory.AnonymousClient();
        await client.SendAsync(AvenvailFactory.SameOrigin(HttpMethod.Post, $"/api/v1/files/{Id(upload)}/reprocess", cookie: cookie));
        await RunJobsAsync();

        var second = await WithDb(db => db.Derivatives.Select(d => d.BlobId).SingleAsync());
        Assert.NotEqual(first, second);
        Assert.Equal(BlobState.Deleted, await WithDb(db => db.Blobs.Where(b => b.Id == first).Select(b => b.State).SingleAsync()));
        Assert.Equal(2, _factory.StoredObjects().Count());
    }

    [Fact]
    public async Task Backlog_queues_files_a_processor_has_not_seen()
    {
        var upload = await UploadAsync(Png(40, 40), "old.png");
        await WithDb(async db =>
        {
            await db.Jobs.ExecuteDeleteAsync();
            return await db.ProcessorRuns.ExecuteDeleteAsync();
        });

        using (var scope = _factory.Services.CreateScope())
        {
            await scope.ServiceProvider.GetRequiredService<JobQueue>().EnqueueAsync(ProcessBacklogJob.Type);
        }
        await RunJobsAsync();

        Assert.Equal(1, await WithDb(db => db.Derivatives.CountAsync(d => d.FileId == Id(upload))));
        Assert.Equal(ProcessorRunState.Succeeded, await WithDb(db => db.ProcessorRuns.Where(r => r.Processor == "avenvail.images.thumbnails").Select(r => r.State).SingleAsync()));
    }

    [Fact]
    public async Task A_plugin_processor_runs_like_a_built_in_one()
    {
        using var factory = new AvenvailFactory
        {
            ExtraServices = s => s.AddAvenvailPlugins(new ConfigurationBuilder().Build(), typeof(TextBadgePlugin)),
        };
        var content = new MultipartFormDataContent { { new ByteArrayContent("hello"u8.ToArray()), "file", "a.txt" } };
        using var client = factory.TokenClient();
        Assert.Equal(HttpStatusCode.Created, (await client.PostAsync("/api/v1/uploads", content)).StatusCode);

        await RunJobsAsync(factory);

        var derivative = await WithDb(db => db.Derivatives.SingleAsync(), factory);
        Assert.Equal("example.text.badge", derivative.Processor);
        Assert.Equal("image/png", derivative.ContentType);
    }

    [Fact]
    public async Task Processor_output_is_validated()
    {
        TextBadgeProcessor.ContentType = "text/html";
        try
        {
            using var factory = new AvenvailFactory
            {
                ExtraServices = s => s.AddAvenvailPlugins(new ConfigurationBuilder().Build(), typeof(TextBadgePlugin)),
            };
            var content = new MultipartFormDataContent { { new ByteArrayContent("hello"u8.ToArray()), "file", "a.txt" } };
            using var client = factory.TokenClient();
            await client.PostAsync("/api/v1/uploads", content);

            await RunJobsAsync(factory);

            var run = await WithDb(db => db.ProcessorRuns.SingleAsync(r => r.Processor == "example.text.badge"), factory);
            Assert.Equal(ProcessorRunState.Failed, run.State);
            Assert.Equal("Derivative type 'text/html' is not allowed.", run.Error);
            Assert.Equal(0, await WithDb(db => db.Derivatives.CountAsync(), factory));
        }
        finally
        {
            TextBadgeProcessor.ContentType = "image/png";
        }
    }

    [Fact]
    public void Plugins_are_found_validated_and_can_be_disabled()
    {
        var services = new ServiceCollection();
        var loaded = services.AddAvenvailPlugins(new ConfigurationBuilder().Build());
        Assert.Contains(loaded, p => p.Id == "avenvail.images");

        var disabled = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> { ["Avenvail:Plugins:avenvail.images:Enabled"] = "false" }).Build();
        Assert.DoesNotContain(new ServiceCollection().AddAvenvailPlugins(disabled), p => p.Id == "avenvail.images");

        var error = Assert.Throws<InvalidOperationException>(() =>
            new ServiceCollection().AddAvenvailPlugins(new ConfigurationBuilder().Build(), typeof(BadJobPlugin)));
        Assert.Contains("must start with 'example.bad.'", error.Message, StringComparison.Ordinal);

        error = Assert.Throws<InvalidOperationException>(() =>
            new ServiceCollection().AddAvenvailPlugins(new ConfigurationBuilder().Build(), typeof(BadTemplatePlugin)));
        Assert.Contains("Workflow template 'avenvail.ai.other' must start with 'example.bad.'", error.Message, StringComparison.Ordinal);
    }
}

public sealed class BadTemplatePlugin : IAvenvailPlugin
{
    public string Id => "example.bad";

    public void Configure(IAvenvailPluginBuilder plugin) => plugin.AddWorkflowTemplate(
        """{"format":"avenvail.workflow-template","version":1,"id":"avenvail.ai.other","name":"Other","definition":{"schemaVersion":1,"kind":"library","trigger":{"type":"avenvail.core.manual@1"},"steps":[],"edges":[]}}""");
}

public sealed class BadJobPlugin : IAvenvailPlugin
{
    public string Id => "example.bad";

    public void Configure(IAvenvailPluginBuilder plugin) => plugin.AddJob<ProbeJob>("not-mine");
}
