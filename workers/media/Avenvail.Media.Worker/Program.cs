using System.Diagnostics;
using System.Globalization;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Avenvail.Media.Worker;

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
builder.Services.AddSingleton<Ffmpeg>();
builder.Services.AddSingleton<ScratchBudget>();
builder.Services.AddSingleton(_ => ScratchSpace.Open(settings.ScratchDirectory));
builder.Services.AddSingleton(new Slots(new SemaphoreSlim(settings.Concurrency), new SemaphoreSlim(settings.MaxUploads)));
builder.Services.ConfigureHttpJsonOptions(o => o.SerializerOptions.PropertyNamingPolicy = JsonNamingPolicy.CamelCase);
builder.WebHost.ConfigureKestrel(k => k.Limits.MaxRequestBodySize = settings.MaxInputBytes);

var app = builder.Build();
app.Services.GetRequiredService<ScratchSpace>();
await app.Services.GetRequiredService<Ffmpeg>().StartAsync(app.Lifetime.ApplicationStopping);
if (settings.Token is null)
{
    app.Logger.LogWarning("MEDIA_AUTH is off: anything that can reach this worker can use it. Only do this on a private network.");
}

var token = settings.Token is null ? null : Encoding.UTF8.GetBytes(settings.Token);
var version = typeof(Protocol).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion.Split('+')[0] ?? "0.0.0";

app.Use(async (context, next) =>
{
    try
    {
        if (token is not null && context.Request.Path.StartsWithSegments("/v1"))
        {
            var header = context.Request.Headers.Authorization.ToString();
            var given = Encoding.UTF8.GetBytes(header.StartsWith("Bearer ", StringComparison.Ordinal) ? header[7..] : "");
            if (!CryptographicOperations.FixedTimeEquals(given, token))
            {
                throw new MediaException(401, "unauthorized", "The token doesn't match this worker's MEDIA_TOKEN.");
            }
        }
        await next(context);
    }
    catch (MediaException e) when (!context.Response.HasStarted)
    {
        if (e.Retryable)
        {
            context.Response.Headers.RetryAfter = "10";
        }
        context.Response.StatusCode = e.Status;
        await context.Response.WriteAsJsonAsync(new ErrorBody(new ErrorDetail(e.Code, e.Message, e.Retryable)), context.RequestAborted);
    }
    catch (OperationCanceledException) when (!context.RequestAborted.IsCancellationRequested && !context.Response.HasStarted)
    {
        context.Response.StatusCode = 504;
        await context.Response.WriteAsJsonAsync(new ErrorBody(new ErrorDetail("timeout", $"The file took longer than {settings.Timeout.TotalSeconds:0} seconds.", false)), context.RequestAborted);
    }
});

app.MapGet("/health", () => "ok");

app.MapGet("/v1/manifest", (Ffmpeg ffmpeg) => new Manifest(Protocol.Id, version, Protocol.Version, ffmpeg.Engine, Protocol.Operations, Ffmpeg.Formats,
    new ManifestLimits(settings.MaxInputBytes, settings.ScratchBytes, settings.Concurrency, settings.MaxUploads, (int)settings.Timeout.TotalSeconds, settings.MaxPosterSide, settings.MaxAudioBytes)));

app.MapPost("/v1/probe", async (HttpContext context, Ffmpeg ffmpeg, ScratchBudget scratch, ScratchSpace space, Slots slots, ILogger<Program> logger) =>
{
    var stopwatch = Stopwatch.StartNew();
    await using var work = await Work.StartAsync(context, settings, scratch, space, slots, outputBytes: 0);
    var probe = await ffmpeg.ProbeAsync(work.Input, work.Token);
    logger.LogInformation("Probed {Bytes} bytes as {Format} in {Ms} ms", work.Length, probe.Demuxer, stopwatch.ElapsedMilliseconds);
    return Results.Json(probe.Facts);
});

app.MapPost("/v1/poster", async (HttpContext context, Ffmpeg ffmpeg, ScratchBudget scratch, ScratchSpace space, Slots slots, ILogger<Program> logger) =>
{
    var size = context.Request.Query["size"].ToString() switch
    {
        "" => Math.Min(1280, settings.MaxPosterSide),
        var s when int.TryParse(s, NumberStyles.Integer, CultureInfo.InvariantCulture, out var n) && n is >= 32 and <= 16384 => Math.Min(n, settings.MaxPosterSide),
        _ => throw new MediaException(400, "request_invalid", "size is a number of pixels from 32 to 16384. Sizes over the worker's MEDIA_MAX_POSTER_SIDE are made at that size."),
    };
    var stopwatch = Stopwatch.StartNew();
    await using var work = await Work.StartAsync(context, settings, scratch, space, slots, outputBytes: settings.MaxOutputBytes);
    var probe = await ffmpeg.ProbeAsync(work.Input, work.Token);
    var poster = await ffmpeg.PosterAsync(probe, work.Input, work.Output, size, work.Token);
    logger.LogInformation("Made a {Width}×{Height} poster ({Source}) from {Bytes} bytes of {Format} in {Ms} ms",
        poster.Width, poster.Height, poster.Source, work.Length, probe.Demuxer, stopwatch.ElapsedMilliseconds);
    context.Response.Headers["Avenvail-Width"] = poster.Width.ToString(CultureInfo.InvariantCulture);
    context.Response.Headers["Avenvail-Height"] = poster.Height.ToString(CultureInfo.InvariantCulture);
    context.Response.Headers["Avenvail-Source"] = poster.Source;
    return Results.Bytes(poster.Content, "image/webp");
});

app.MapPost("/v1/audio", async (HttpContext context, Ffmpeg ffmpeg, ScratchBudget scratch, ScratchSpace space, Slots slots, ILogger<Program> logger) =>
{
    var request = AudioRequest.Parse(context.Request.Query, settings.MaxAudioBytes);
    var stopwatch = Stopwatch.StartNew();
    await using var work = await Work.StartAsync(context, settings, scratch, space, slots, outputBytes: request.MaxBytes);
    var probe = await ffmpeg.ProbeAsync(work.Input, work.Token);
    var length = await ffmpeg.AudioAsync(probe, work.Input, work.Output, request, work.Token);
    logger.LogInformation("Made {Bytes} bytes of {Format} audio at {Bitrate} kbps from {Input} bytes of {Source} in {Ms} ms",
        length, request.Format, request.Kilobits, work.Length, probe.Demuxer, stopwatch.ElapsedMilliseconds);
    context.Response.ContentType = AudioRequest.MediaType(request.Format);
    context.Response.ContentLength = length;
    if (probe.Facts.DurationMs is { } duration)
    {
        context.Response.Headers["Avenvail-Duration-Ms"] = duration.ToString(CultureInfo.InvariantCulture);
    }
    await using (var output = new FileStream(work.Output, FileMode.Open, FileAccess.Read, FileShare.Read, 81920, FileOptions.Asynchronous | FileOptions.SequentialScan))
    {
        await output.CopyToAsync(context.Response.Body, context.RequestAborted);
    }
    return Results.Empty;
});

await app.RunAsync();
return 0;

public partial class Program;
