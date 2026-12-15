using System.Diagnostics;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.Logging.Abstractions;

namespace Avenvail.Ocr.Worker.Tests;

public class WorkerFactory : WebApplicationFactory<Program>
{
    public const string Token = "test-token-0123456789";

    protected virtual Dictionary<string, string> Settings => [];

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        builder.UseSetting("OCR_TOKEN", Token);
        builder.UseSetting("OCR_TEMP_DIRECTORY", Path.Combine(Path.GetTempPath(), $"avenvail-ocr-tests-{Guid.NewGuid():N}"));
        foreach (var (key, value) in Settings)
        {
            builder.UseSetting(key, value);
        }
    }

    public HttpClient Authorized()
    {
        var client = CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", Token);
        return client;
    }
}

[CollectionDefinition("worker")]
public sealed class WorkerCollection : ICollectionFixture<WorkerFactory>;

[Collection("worker")]
public sealed class WorkerTests(WorkerFactory factory)
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    private static ByteArrayContent Image(string name)
    {
        var content = new ByteArrayContent(File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "Fixtures", name)));
        content.Headers.ContentType = new MediaTypeHeaderValue("image/png");
        return content;
    }

    private static async Task<ErrorDetail> ErrorAsync(HttpResponseMessage response) =>
        (await response.Content.ReadFromJsonAsync<ErrorBody>(Json))!.Error;

    [TesseractFact]
    public async Task Requests_need_the_token()
    {
        var response = await factory.CreateClient().GetAsync(new Uri("/v1/manifest", UriKind.Relative));
        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
        Assert.Equal("unauthorized", (await ErrorAsync(response)).Code);
        Assert.Equal(HttpStatusCode.OK, (await factory.CreateClient().GetAsync(new Uri("/health", UriKind.Relative))).StatusCode);
    }

    [TesseractFact]
    public async Task Manifest_lists_installed_languages()
    {
        var manifest = await factory.Authorized().GetFromJsonAsync<Manifest>("/v1/manifest", Json);
        Assert.Equal("avenvail.ocr", manifest!.Id);
        Assert.Equal(1, manifest.Protocol);
        Assert.StartsWith("tesseract 5", manifest.Engine);
        Assert.Contains(manifest.Languages, l => l is { Code: "eng", Name: "English" });
        Assert.DoesNotContain(manifest.Languages, l => l.Code == "osd");
        Assert.Contains("screenshot", manifest.Presets);
    }

    [TesseractTheory]
    [InlineData("light.png", "screenshot")]
    [InlineData("dark.png", "screenshot")]
    [InlineData("light.png", "auto")]
    [InlineData("dark.png", "auto")]
    [InlineData("dark.png", "sparse")]
    public async Task Reads_text_from_screenshots(string image, string preset)
    {
        var response = await factory.Authorized().PostAsync(new Uri($"/v1/ocr?languages=eng&preset={preset}", UriKind.Relative), Image(image));
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var result = (await response.Content.ReadFromJsonAsync<OcrResponse>(Json))!;
        Assert.Contains("Invoice reminder", result.Text);
        Assert.Contains("order 48213 ships on Friday.", result.Text);
        Assert.Contains("129.50", result.Text);
        Assert.True(result.Confidence > 0.8, $"Confidence {result.Confidence}");
        Assert.Equal((640, 220), (result.Width, result.Height));
        Assert.Equal(2, result.Scale);
        var order = Assert.Single(result.Words, w => w.Text == "48213");
        Assert.InRange(order.Left, 50, 300);
        Assert.InRange(order.Top, 40, 140);
        Assert.InRange(order.Height, 6, 30);
    }

    [TesseractFact]
    public async Task Overrides_change_the_preset()
    {
        var response = await factory.Authorized().PostAsync(new Uri("/v1/ocr?preset=document&scale=1&invert=on&threshold=true&segmentation=sparse", UriKind.Relative), Image("dark.png"));
        var result = (await response.Content.ReadFromJsonAsync<OcrResponse>(Json))!;
        Assert.Equal(1, result.Scale);
        Assert.Contains("48213", result.Text);
    }

    [TesseractTheory]
    [InlineData("languages=xyz", HttpStatusCode.UnprocessableEntity, "language_unavailable")]
    [InlineData("languages=../etc", HttpStatusCode.UnprocessableEntity, "language_unavailable")]
    [InlineData("preset=fancy", HttpStatusCode.BadRequest, "request_invalid")]
    [InlineData("scale=9", HttpStatusCode.BadRequest, "request_invalid")]
    [InlineData("segmentation=1", HttpStatusCode.BadRequest, "request_invalid")]
    public async Task Rejects_bad_options(string query, HttpStatusCode status, string code)
    {
        var response = await factory.Authorized().PostAsync(new Uri($"/v1/ocr?{query}", UriKind.Relative), Image("light.png"));
        Assert.Equal(status, response.StatusCode);
        var error = await ErrorAsync(response);
        Assert.Equal(code, error.Code);
        Assert.False(error.Retryable);
    }

    [TesseractFact]
    public async Task Images_without_text_succeed_with_no_words()
    {
        var response = await factory.Authorized().PostAsync(new Uri("/v1/ocr", UriKind.Relative), Image("blank.png"));
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var result = (await response.Content.ReadFromJsonAsync<OcrResponse>(Json))!;
        Assert.Equal("", result.Text);
        Assert.Empty(result.Words);
        Assert.Null(result.Confidence);
    }

    [TesseractFact]
    public async Task Reads_other_installed_languages()
    {
        var manifest = await factory.Authorized().GetFromJsonAsync<Manifest>("/v1/manifest", Json);
        if (manifest!.Languages.All(l => l.Code != "deu"))
        {
            return;
        }
        var response = await factory.Authorized().PostAsync(new Uri("/v1/ocr?languages=deu", UriKind.Relative), Image("german.png"));
        var result = (await response.Content.ReadFromJsonAsync<OcrResponse>(Json))!;
        Assert.Contains("Die Größe der Datei ist zu groß.", result.Text);
        Assert.Contains("Übersicht für Müller und Söhne", result.Text);
        var languages = await factory.Authorized().GetFromJsonAsync<List<Language>>("/v1/languages", Json);
        Assert.Contains(languages!, l => l is { Code: "deu", Name: "German" });
    }

    [TesseractFact]
    public async Task Mounted_language_data_adds_languages()
    {
        var root = Path.Combine(Path.GetTempPath(), $"tessdata-{Guid.NewGuid():N}");
        var builtIn = Directory.CreateDirectory(Path.Combine(root, "image")).FullName;
        var mounted = Directory.CreateDirectory(Path.Combine(root, "mounted")).FullName;
        const string system = "/usr/share/tesseract-ocr/5/tessdata";
        File.Copy(Path.Combine(system, "eng.traineddata"), Path.Combine(builtIn, "eng.traineddata"));
        var tesseract = new Tesseract(new WorkerSettings { Token = WorkerFactory.Token, Tessdata = builtIn, ExtraTessdata = mounted, TempDirectory = Path.Combine(root, "temp") }, NullLogger<Tesseract>.Instance);
        await tesseract.StartAsync(CancellationToken.None);
        Assert.Equal(["eng"], tesseract.Languages.Select(l => l.Code));
        if (File.Exists(Path.Combine(system, "deu.traineddata")))
        {
            File.Copy(Path.Combine(system, "deu.traineddata"), Path.Combine(mounted, "deu.traineddata"));
            await tesseract.StartAsync(CancellationToken.None);
            Assert.Equal(["deu", "eng"], tesseract.Languages.Select(l => l.Code));
        }
        Directory.Delete(root, recursive: true);
    }

    [TesseractFact]
    public async Task Oversized_bodies_are_refused()
    {
        var response = await factory.Authorized().PostAsync(new Uri("/v1/ocr", UriKind.Relative), new ByteArrayContent(new byte[21 * 1024 * 1024]));
        Assert.Equal(HttpStatusCode.RequestEntityTooLarge, response.StatusCode);
        Assert.Equal("image_too_large", (await ErrorAsync(response)).Code);
    }

    [TesseractFact]
    public async Task Rejects_what_isnt_an_image()
    {
        var response = await factory.Authorized().PostAsync(new Uri("/v1/ocr", UriKind.Relative), new ByteArrayContent("not an image"u8.ToArray()));
        Assert.Equal(HttpStatusCode.UnprocessableEntity, response.StatusCode);
        Assert.Equal("image_invalid", (await ErrorAsync(response)).Code);
    }

    [Fact]
    public void Images_over_the_pixel_limit_are_refused_before_decoding()
    {
        var image = File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "Fixtures", "light.png"));
        var settings = new WorkerSettings { Token = WorkerFactory.Token, MaxPixels = 100_000 };
        using var codec = SkiaSharp.SKCodec.Create(new MemoryStream(image));
        var e = Assert.Throws<WorkerException>(() => ImagePreparer.Measure(codec, settings));
        Assert.Equal((413, "image_too_large"), (e.Status, e.Code));
    }

    [Fact]
    public void Scaling_stays_under_the_scaled_pixel_limit()
    {
        var settings = new WorkerSettings { Token = WorkerFactory.Token, MaxScaledPixels = 1_000_000 };
        var options = new OcrOptions(["eng"], Preset.Screenshot, Scale: 4);
        Assert.Equal(1, ImagePreparer.ScaleFor(640, 400, options, settings));
        Assert.Equal(2, ImagePreparer.ScaleFor(640, 220, options, settings));
        var unbounded = settings with { MaxScaledPixels = 60_000_000 };
        Assert.Equal(2, ImagePreparer.ScaleFor(2000, 1200, options with { Scale = null }, unbounded));
        Assert.Equal(1, ImagePreparer.ScaleFor(2000, 1200, options with { Scale = null, Preset = Preset.Auto }, unbounded));
        Assert.Equal(1, ImagePreparer.ScaleFor(1200, 900, options with { Scale = null, Preset = Preset.Document }, unbounded));
    }

    [Fact]
    public void Text_keeps_lines_and_blocks()
    {
        const string tsv = "level\tpage_num\tblock_num\tpar_num\tline_num\tword_num\tleft\ttop\twidth\theight\tconf\ttext\n"
            + "5\t1\t1\t1\t1\t1\t10\t10\t40\t12\t96.5\tHello\n"
            + "5\t1\t1\t1\t1\t2\t60\t10\t40\t12\t90\tthere\n"
            + "5\t1\t1\t1\t2\t1\t10\t30\t40\t12\t80\tagain\n"
            + "5\t1\t1\t1\t2\t2\t60\t30\t40\t12\t-1\t \n"
            + "5\t1\t2\t1\t1\t1\t10\t60\t40\t12\t70\tBye\n";
        var words = Tesseract.ParseTsv(tsv);
        Assert.Equal("Hello there\nagain\n\nBye", Tesseract.TextOf(words));
        Assert.Equal([0, 0, 1, 2], words.Select(w => w.Line));
        Assert.Equal(0.965, words[0].Confidence);
        Assert.Equal(0.857, Tesseract.ConfidenceOf(words));
        Assert.Null(Tesseract.ConfidenceOf([]));
    }

    [TesseractFact]
    public async Task Cancelling_kills_tesseract()
    {
        var script = Path.Combine(Path.GetTempPath(), $"slow-tesseract-{Guid.NewGuid():N}.sh");
        await File.WriteAllTextAsync(script, "#!/bin/sh\necho $$ > \"$0.pid\"\nexec sleep 30\n");
        if (!OperatingSystem.IsLinux())
        {
            return;
        }
        File.SetUnixFileMode(script, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        var tesseract = new Tesseract(new WorkerSettings { Token = WorkerFactory.Token, Tesseract = script }, NullLogger<Tesseract>.Instance);
        using var cancel = new CancellationTokenSource(TimeSpan.FromMilliseconds(500));
        var stopwatch = Stopwatch.StartNew();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => tesseract.RecognizeAsync("image.png", new OcrOptions(["eng"], Preset.Screenshot), cancel.Token));
        Assert.True(stopwatch.Elapsed < TimeSpan.FromSeconds(10));
        var pid = int.Parse((await File.ReadAllTextAsync(script + ".pid")).Trim(), System.Globalization.CultureInfo.InvariantCulture);
        Assert.False(Directory.Exists($"/proc/{pid}"), "The process should have been killed.");
        File.Delete(script);
        File.Delete(script + ".pid");
    }
}
