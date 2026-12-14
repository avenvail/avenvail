using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.Extensions.Configuration;

namespace Avenvail.Ocr.Worker.Tests;

/// <summary>A worker whose Tesseract takes 30 seconds to read anything, with one slot and a short queue.</summary>
public class SlowWorkerFactory : WorkerFactory
{
    public string Script { get; } = Path.Combine(Path.GetTempPath(), $"slow-tesseract-{Guid.NewGuid():N}.sh");

    public SlowWorkerFactory()
    {
        File.WriteAllText(Script, """
            #!/bin/sh
            case "$*" in
              *--version*) echo "tesseract 5.9.9"; exit 0 ;;
              *--list-langs*) printf 'List of available languages (1):\neng\n'; exit 0 ;;
            esac
            echo $$ >> "$0.pids"
            exec sleep 30
            """);
        if (OperatingSystem.IsLinux())
        {
            File.SetUnixFileMode(Script, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }
    }

    protected override Dictionary<string, string> Settings => new()
    {
        ["OCR_TESSERACT"] = Script,
        ["OCR_MAX_IMAGES"] = MaxImages,
        ["OCR_CONCURRENCY"] = "1",
        ["OCR_QUEUE_SECONDS"] = "1",
        ["OCR_TIMEOUT_SECONDS"] = "3",
    };

    protected virtual string MaxImages => "4";

    public IEnumerable<int> Pids => File.Exists(Script + ".pids")
        ? File.ReadAllLines(Script + ".pids").Select(l => int.Parse(l, System.Globalization.CultureInfo.InvariantCulture))
        : [];
}

/// <summary>A slow worker that holds only one image at once.</summary>
public sealed class OneImageWorkerFactory : SlowWorkerFactory
{
    protected override string MaxImages => "1";
}

public sealed class LimitTests(SlowWorkerFactory factory) : IClassFixture<SlowWorkerFactory>
{
    private static ByteArrayContent Image()
    {
        var content = new ByteArrayContent(File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "Fixtures", "light.png")));
        content.Headers.ContentType = new MediaTypeHeaderValue("image/png");
        return content;
    }

    private async Task WaitForTesseract()
    {
        var waited = System.Diagnostics.Stopwatch.StartNew();
        while (!factory.Pids.Any())
        {
            Assert.True(waited.Elapsed < TimeSpan.FromSeconds(10), "Tesseract never started.");
            await Task.Delay(20);
        }
    }

    [TesseractFact]
    public async Task Busy_workers_refuse_and_slow_reads_time_out_and_are_killed()
    {
        var client = factory.Authorized();
        var first = client.PostAsync(new Uri("/v1/ocr", UriKind.Relative), Image());
        await WaitForTesseract();
        var second = await client.PostAsync(new Uri("/v1/ocr", UriKind.Relative), Image());
        Assert.Equal(HttpStatusCode.ServiceUnavailable, second.StatusCode);
        Assert.NotNull(second.Headers.RetryAfter);
        var busy = (await second.Content.ReadFromJsonAsync<ErrorBody>(new JsonSerializerOptions(JsonSerializerDefaults.Web)))!.Error;
        Assert.Equal(("busy", true), (busy.Code, busy.Retryable));

        var timedOut = await first;
        Assert.Equal(HttpStatusCode.GatewayTimeout, timedOut.StatusCode);
        Assert.Equal("timeout", (await timedOut.Content.ReadFromJsonAsync<ErrorBody>(new JsonSerializerOptions(JsonSerializerDefaults.Web)))!.Error.Code);
        var pid = Assert.Single(factory.Pids);
        Assert.False(Directory.Exists($"/proc/{pid}"), "Tesseract should have been killed.");

        var shorter = await client.PostAsync(new Uri("/v1/ocr?timeout=1", UriKind.Relative), Image());
        Assert.Equal(HttpStatusCode.GatewayTimeout, shorter.StatusCode);
        Assert.Contains("1 seconds", await shorter.Content.ReadAsStringAsync());
    }
}

public sealed class ImageLimitTests(OneImageWorkerFactory factory) : IClassFixture<OneImageWorkerFactory>
{
    [TesseractFact]
    public async Task Images_over_the_held_limit_are_refused_before_they_wait_in_line()
    {
        var client = factory.Authorized();
        using var image = File.OpenRead(Path.Combine(AppContext.BaseDirectory, "Fixtures", "light.png"));
        var first = client.PostAsync(new Uri("/v1/ocr", UriKind.Relative), new StreamContent(image) { Headers = { ContentType = new MediaTypeHeaderValue("image/png") } });
        var waited = System.Diagnostics.Stopwatch.StartNew();
        while (!factory.Pids.Any())
        {
            Assert.True(waited.Elapsed < TimeSpan.FromSeconds(10), "Tesseract never started.");
            await Task.Delay(20);
        }

        var refused = System.Diagnostics.Stopwatch.StartNew();
        var content = new ByteArrayContent(File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "Fixtures", "light.png")));
        content.Headers.ContentType = new MediaTypeHeaderValue("image/png");
        var second = await client.PostAsync(new Uri("/v1/ocr", UriKind.Relative), content);
        Assert.Equal(HttpStatusCode.ServiceUnavailable, second.StatusCode);
        Assert.True(refused.Elapsed < TimeSpan.FromSeconds(1), "The second image should be refused without waiting in line.");
        var busy = (await second.Content.ReadFromJsonAsync<ErrorBody>(new JsonSerializerOptions(JsonSerializerDefaults.Web)))!.Error;
        Assert.Equal(("busy", true), (busy.Code, busy.Retryable));

        Assert.Equal(HttpStatusCode.GatewayTimeout, (await first).StatusCode);
    }

    [Fact]
    public void Holding_fewer_images_than_are_read_at_once_is_refused()
    {
        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["OCR_TOKEN"] = WorkerFactory.Token,
            ["OCR_CONCURRENCY"] = "4",
            ["OCR_MAX_IMAGES"] = "2",
        }).Build();
        Assert.Throws<InvalidOperationException>(() => WorkerSettings.From(config));
    }

    [Fact]
    public void Images_held_default_to_at_least_the_concurrency()
    {
        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["OCR_TOKEN"] = WorkerFactory.Token,
            ["OCR_CONCURRENCY"] = "512",
        }).Build();
        Assert.Equal(512, WorkerSettings.From(config).MaxImages);
    }
}
