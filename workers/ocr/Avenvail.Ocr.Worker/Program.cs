using System.Diagnostics;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Avenvail.Ocr.Worker;

if (args is ["healthcheck"])
{
    using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(5) };
    var port = Environment.GetEnvironmentVariable("ASPNETCORE_HTTP_PORTS")?.Split(';')[0] ?? "8080";
    try
    {
        return (await http.GetAsync(new Uri($"http://127.0.0.1:{port}/health"))).IsSuccessStatusCode ? 0 : 1;
    }
    catch (HttpRequestException)
    {
        return 1;
    }
}

var builder = WebApplication.CreateSlimBuilder(args);
var settings = WorkerSettings.From(builder.Configuration);
builder.Services.AddSingleton(settings);
builder.Services.AddSingleton<Tesseract>();
builder.Services.AddSingleton(new SemaphoreSlim(settings.Concurrency));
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

var token = Encoding.UTF8.GetBytes(settings.Token);
var version = typeof(Protocol).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion.Split('+')[0] ?? "0.0.0";

app.Use(async (context, next) =>
{
    try
    {
        if (context.Request.Path.StartsWithSegments("/v1"))
        {
            var header = context.Request.Headers.Authorization.ToString();
            var given = Encoding.UTF8.GetBytes(header.StartsWith("Bearer ", StringComparison.Ordinal) ? header[7..] : "");
            if (!CryptographicOperations.FixedTimeEquals(given, token))
            {
                throw new OcrException(401, "unauthorized", "The token doesn't match this worker's OCR_TOKEN.");
            }
        }
        await next(context);
    }
    catch (OcrException e) when (!context.Response.HasStarted)
    {
        if (e.Retryable)
        {
            context.Response.Headers.RetryAfter = "5";
        }
        context.Response.StatusCode = e.Status;
        await context.Response.WriteAsJsonAsync(new ErrorBody(new ErrorDetail(e.Code, e.Message, e.Retryable)), context.RequestAborted);
    }
});

app.MapGet("/health", () => "ok");

app.MapGet("/v1/manifest", (Tesseract tesseract) => new Manifest(Protocol.Id, version, Protocol.Version, tesseract.Engine, tesseract.Languages,
    [.. Enum.GetNames<Preset>().Select(p => p.ToLowerInvariant())],
    ["image/png", "image/jpeg", "image/webp", "image/gif", "image/bmp"],
    new ManifestLimits(settings.MaxImageBytes, settings.MaxPixels, settings.MaxScaledPixels, settings.MaxOutputBytes, settings.Concurrency, (int)settings.Timeout.TotalSeconds)));

app.MapGet("/v1/languages", (Tesseract tesseract) => tesseract.Languages);

app.MapPost("/v1/ocr", async (HttpContext context, Tesseract tesseract, SemaphoreSlim slots, TempBudget temp, ILogger<Program> logger) =>
{
    var request = context.Request;
    var options = OcrOptions.Parse(request.Query);
    tesseract.CheckLanguages(options.Languages);
    if (request.ContentLength > settings.MaxImageBytes)
    {
        throw new OcrException(413, "image_too_large", $"The image is larger than this worker's limit of {settings.MaxImageBytes / (1024.0 * 1024):0.#} MiB.");
    }
    var image = await ReadBodyAsync(request, settings.MaxImageBytes, context.RequestAborted);
    var (width, height) = ImagePreparer.Measure(image, settings);
    var scale = ImagePreparer.ScaleFor(width, height, options, settings);

    using var timeout = CancellationTokenSource.CreateLinkedTokenSource(context.RequestAborted);
    var deadline = options.Timeout is { } asked && asked < settings.Timeout ? asked : settings.Timeout;
    timeout.CancelAfter(deadline);
    var acquired = false;
    try
    {
        acquired = await slots.WaitAsync(settings.QueueTimeout, timeout.Token);
    }
    catch (OperationCanceledException) when (!context.RequestAborted.IsCancellationRequested)
    {
    }
    if (!acquired)
    {
        throw new OcrException(503, "busy", "The worker is busy. Try again shortly.", retryable: true);
    }
    var stopwatch = Stopwatch.StartNew();
    try
    {
        using var reservation = temp.Reserve((long)width * height * scale * scale + 1024 * 1024);
        var path = Path.Combine(settings.TempDirectory, $"{Guid.NewGuid():N}.png");
        try
        {
            var prepared = ImagePreparer.Prepare(image, options, settings, path);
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
        throw new OcrException(504, "timeout", $"Reading the image took longer than {deadline.TotalSeconds:0} seconds.", retryable: false);
    }
    finally
    {
        slots.Release();
    }
});

await app.RunAsync();
return 0;

static async Task<byte[]> ReadBodyAsync(HttpRequest request, long max, CancellationToken ct)
{
    using var buffer = new MemoryStream();
    var chunk = new byte[81920];
    int read;
    while ((read = await request.Body.ReadAsync(chunk, ct)) > 0)
    {
        if (buffer.Length + read > max)
        {
            throw new OcrException(413, "image_too_large", $"The image is larger than this worker's limit of {max / (1024.0 * 1024):0.#} MiB.");
        }
        buffer.Write(chunk, 0, read);
    }
    if (buffer.Length == 0)
    {
        throw new OcrException(400, "request_invalid", "Send the image as the request body.");
    }
    return buffer.ToArray();
}

public partial class Program;
