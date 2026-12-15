using System.Diagnostics;
using System.Reflection;
using System.Text.Json;
using Avenvail.Ocr.Worker;
using Avenvail.Workers.Shared;
using SkiaSharp;

if (args is ["healthcheck"])
{
    return await HealthProbe.RunAsync();
}

var builder = WebApplication.CreateSlimBuilder(args);
var settings = WorkerSettings.From(builder.Configuration);
builder.Services.AddSingleton(settings);
builder.Services.AddSingleton<Tesseract>();
builder.Services.AddSingleton(new Slots(new SemaphoreSlim(settings.Concurrency), new SemaphoreSlim(settings.MaxImages)));
builder.Services.AddSingleton<TempBudget>();
builder.Services.ConfigureHttpJsonOptions(o =>
{
    o.SerializerOptions.PropertyNamingPolicy = JsonNamingPolicy.CamelCase;
    o.SerializerOptions.Converters.Add(new System.Text.Json.Serialization.JsonStringEnumConverter(JsonNamingPolicy.CamelCase));
});
builder.WebHost.ConfigureKestrel(k => k.Limits.MaxRequestBodySize = settings.MaxImageBytes);

var app = builder.Build();
Directory.CreateDirectory(settings.TempDirectory);
foreach (var stale in Directory.EnumerateFiles(settings.TempDirectory))
{
    File.Delete(stale);
}
await app.Services.GetRequiredService<Tesseract>().StartAsync(app.Lifetime.ApplicationStopping);

var version = typeof(Protocol).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion.Split('+')[0] ?? "0.0.0";

app.UseWorkerProtocol(settings.Token, "OCR_TOKEN", retryAfterSeconds: 5);

app.MapGet("/health", () => "ok");

app.MapGet("/v1/manifest", (Tesseract tesseract) => new Manifest(Protocol.Id, version, Protocol.Version, tesseract.Engine, tesseract.Languages,
    [.. Enum.GetNames<Preset>().Select(p => p.ToLowerInvariant())],
    ["image/png", "image/jpeg", "image/webp", "image/gif", "image/bmp"],
    new ManifestLimits(settings.MaxImageBytes, settings.MaxPixels, settings.MaxScaledPixels, settings.MaxOutputBytes, settings.Concurrency, (int)settings.Timeout.TotalSeconds)));

app.MapGet("/v1/languages", (Tesseract tesseract) => tesseract.Languages);

app.MapPost("/v1/ocr", async (HttpContext context, Tesseract tesseract, Slots slots, TempBudget temp, ILogger<Program> logger) =>
{
    var request = context.Request;
    var options = OcrOptions.Parse(request.Query);
    tesseract.CheckLanguages(options.Languages);
    if (request.ContentLength > settings.MaxImageBytes)
    {
        throw new WorkerException(413, "image_too_large", $"The image is larger than this worker's limit of {settings.MaxImageBytes / (1024.0 * 1024):0.#} MiB.");
    }
    if (!slots.Images.Wait(0, context.RequestAborted))
    {
        throw new WorkerException(503, "busy", "The worker is holding as many images as it takes at once. Try again shortly.", retryable: true);
    }
    using var release = new Release(slots.Images);
    using var image = await ReadBodyAsync(request, settings.MaxImageBytes, context.RequestAborted);
    using var codec = SKCodec.Create(image) ?? throw new WorkerException(422, "image_invalid", "The image can't be read. Send a PNG, JPEG, WebP, GIF or BMP image.");
    var (width, height) = ImagePreparer.Measure(codec, settings);
    var scale = ImagePreparer.ScaleFor(width, height, options, settings);

    using var timeout = CancellationTokenSource.CreateLinkedTokenSource(context.RequestAborted);
    var deadline = options.Timeout is { } asked && asked < settings.Timeout ? asked : settings.Timeout;
    timeout.CancelAfter(deadline);
    var acquired = false;
    try
    {
        acquired = await slots.Reading.WaitAsync(settings.QueueTimeout, timeout.Token);
    }
    catch (OperationCanceledException) when (!context.RequestAborted.IsCancellationRequested)
    {
    }
    if (!acquired)
    {
        throw new WorkerException(503, "busy", "The worker is busy. Try again shortly.", retryable: true);
    }
    var stopwatch = Stopwatch.StartNew();
    try
    {
        using var reservation = temp.Reserve((long)width * height * scale * scale + 1024 * 1024);
        var path = Path.Combine(settings.TempDirectory, $"{Guid.NewGuid():N}.png");
        try
        {
            var prepared = ImagePreparer.Prepare(codec, options, scale, path);
            var words = await tesseract.RecognizeAsync(path, options, timeout.Token);
            words = [.. words.Select(w => w with
            {
                Left = w.Left / prepared.Scale,
                Top = w.Top / prepared.Scale,
                Width = Math.Max(1, w.Width / prepared.Scale),
                Height = Math.Max(1, w.Height / prepared.Scale),
            })];
            logger.LogInformation("Read {Words} words from a {Width}×{Height} image in {Ms} ms (run {Run}, step {Step}, key {Key})",
                words.Count, prepared.Width, prepared.Height, stopwatch.ElapsedMilliseconds,
                request.Headers["Avenvail-Run"].ToString(), request.Headers["Avenvail-Step"].ToString(), request.Headers["Idempotency-Key"].ToString());
            return Results.Json(new OcrResponse(Tesseract.TextOf(words), Tesseract.ConfidenceOf(words), words, prepared.Width, prepared.Height, prepared.Scale, stopwatch.ElapsedMilliseconds));
        }
        finally
        {
            File.Delete(path);
        }
    }
    catch (OperationCanceledException) when (!context.RequestAborted.IsCancellationRequested)
    {
        throw new WorkerException(504, "timeout", $"Reading the image took longer than {deadline.TotalSeconds:0} seconds.", retryable: false);
    }
    finally
    {
        slots.Reading.Release();
    }
});

await app.RunAsync();
return 0;

static async Task<MemoryStream> ReadBodyAsync(HttpRequest request, long max, CancellationToken ct)
{
    var buffer = new MemoryStream(request.ContentLength is > 0 and var length && length <= Math.Min(max, Array.MaxLength) ? (int)length : 0);
    if (await Upload.CopyAsync(request.Body, buffer, max, ct) > max)
    {
        throw new WorkerException(413, "image_too_large", $"The image is larger than this worker's limit of {max / (1024.0 * 1024):0.#} MiB.");
    }
    if (buffer.Length == 0)
    {
        throw new WorkerException(400, "request_invalid", "Send the image as the request body.");
    }
    buffer.Position = 0;
    return buffer;
}

public partial class Program;
