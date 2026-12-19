using System.Diagnostics;
using System.Globalization;
using System.Reflection;
using System.Text.Json;
using Avenvail.Media.Worker;
using Avenvail.Workers.Shared;

if (args is ["healthcheck"])
{
    return await HealthProbe.RunAsync();
}

var builder = WebApplication.CreateSlimBuilder(args);
var settings = WorkerSettings.From(builder.Configuration);
builder.Services.AddSingleton(settings);
builder.Services.AddSingleton<Ffmpeg>();
builder.Services.AddSingleton(new ScratchBudget(settings.ScratchBytes));
builder.Services.AddSingleton(new EncodeBudget(new ScratchBudget(settings.EncodeScratchBytes)));
builder.Services.AddSingleton(_ => MediaScratch.Open(settings.ScratchDirectory));
builder.Services.AddSingleton<Func<string, (long Free, long Total)?>>(ScratchDisk.Measure);
builder.Services.AddSingleton<ScratchDisk>();
builder.Services.AddSingleton<EncodeJobs>();
builder.Services.AddHostedService(s => s.GetRequiredService<EncodeJobs>());
builder.Services.AddSingleton(new Slots(new SemaphoreSlim(settings.Concurrency), new SemaphoreSlim(settings.MaxUploads)));
builder.Services.ConfigureHttpJsonOptions(o => o.SerializerOptions.PropertyNamingPolicy = JsonNamingPolicy.CamelCase);
builder.WebHost.ConfigureKestrel(k => k.Limits.MaxRequestBodySize = settings.MaxInputBytes);

var app = builder.Build();
var space = app.Services.GetRequiredService<ScratchSpace>();
await app.Services.GetRequiredService<Ffmpeg>().StartAsync(app.Lifetime.ApplicationStopping);
if (app.Services.GetRequiredService<Func<string, (long Free, long Total)?>>()(space.Path) is { } disk && settings.ScratchBytes + settings.EncodeScratchBytes > disk.Free)
{
    app.Logger.LogWarning("The scratch budgets add up to {Budgets:0.#} GiB, but {Path} has {Free:0.#} GiB free. Jobs are refused when the disk is full, whatever the budgets allow.",
        (settings.ScratchBytes + settings.EncodeScratchBytes) / Gib, space.Path, disk.Free / Gib);
}
if (settings.Token is null)
{
    app.Logger.LogWarning("MEDIA_AUTH is off: anything that can reach this worker can use it. Only do this on a private network.");
}

var instanceId = Guid.NewGuid().ToString("N");
var version = typeof(Protocol).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion.Split('+')[0] ?? "0.0.0";

app.UseWorkerProtocol(settings.Token, "MEDIA_TOKEN");
app.Use(async (context, next) =>
{
    try
    {
        await next(context);
    }
    catch (OperationCanceledException) when (!context.RequestAborted.IsCancellationRequested && !context.Response.HasStarted)
    {
        context.Response.StatusCode = 504;
        await context.Response.WriteAsJsonAsync(new ErrorBody(new ErrorDetail("timeout", $"The file took longer than {settings.Timeout.TotalSeconds:0} seconds.", false)), context.RequestAborted);
    }
});

app.MapGet("/health", () => "ok");

app.MapGet("/v1/manifest", (Ffmpeg ffmpeg, ScratchDisk scratchDisk) => new Manifest(Protocol.Id, version, Protocol.Version, ffmpeg.Engine, Protocol.Operations, Ffmpeg.Formats,
    new ManifestLimits(settings.MaxInputBytes, settings.ScratchBytes, settings.Concurrency, settings.MaxUploads, (int)settings.Timeout.TotalSeconds, settings.MaxPosterSide, settings.MaxAudioBytes,
        settings.EncodeScratchBytes, settings.MaxEncodeOutputBytes, settings.EncodeConcurrency, settings.MaxJobs, settings.MaxEncodeTime.TotalSeconds, settings.MaxDuration.TotalSeconds,
        settings.ResultTtl.TotalSeconds),
    instanceId, new EncodeManifest(Recipe.Containers, ffmpeg.Encode.VideoCodecs, ffmpeg.Encode.AudioCodecs, settings.MemoryBytes), scratchDisk.FreeBytes));

EncodeEndpoints.Map(app, settings);

app.MapPost("/v1/probe", async (HttpContext context, Ffmpeg ffmpeg, ScratchBudget scratch, ScratchDisk disk, ScratchSpace space, Slots slots, ILogger<Program> logger) =>
{
    var stopwatch = Stopwatch.StartNew();
    await using var work = await Work.StartAsync(context, settings, scratch, disk, space, slots, outputBytes: 0);
    var probe = await ffmpeg.WithPeakAsync(await ffmpeg.ProbeAsync(work.Input, work.Token), work.Input, work.Token, maxDuration: null, keepTimes: false);
    logger.LogInformation("Probed {Bytes} bytes as {Format} in {Ms} ms", work.Length, probe.Demuxer, stopwatch.ElapsedMilliseconds);
    return Results.Json(probe.Facts);
});

app.MapPost("/v1/poster", async (HttpContext context, Ffmpeg ffmpeg, ScratchBudget scratch, ScratchDisk disk, ScratchSpace space, Slots slots, ILogger<Program> logger) =>
{
    var size = context.Request.Query["size"].ToString() switch
    {
        "" => Math.Min(1280, settings.MaxPosterSide),
        var s when int.TryParse(s, NumberStyles.Integer, CultureInfo.InvariantCulture, out var n) && n is >= 32 and <= 16384 => Math.Min(n, settings.MaxPosterSide),
        _ => throw new WorkerException(400, "request_invalid", "size is a number of pixels from 32 to 16384. Sizes over the worker's MEDIA_MAX_POSTER_SIDE are made at that size."),
    };
    var stopwatch = Stopwatch.StartNew();
    await using var work = await Work.StartAsync(context, settings, scratch, disk, space, slots, outputBytes: settings.MaxOutputBytes);
    var probe = await ffmpeg.ProbeAsync(work.Input, work.Token);
    var poster = await ffmpeg.PosterAsync(probe, work.Input, work.Output, size, work.Token);
    logger.LogInformation("Made a {Width}×{Height} poster ({Source}) from {Bytes} bytes of {Format} in {Ms} ms",
        poster.Width, poster.Height, poster.Source, work.Length, probe.Demuxer, stopwatch.ElapsedMilliseconds);
    context.Response.Headers["Avenvail-Width"] = poster.Width.ToString(CultureInfo.InvariantCulture);
    context.Response.Headers["Avenvail-Height"] = poster.Height.ToString(CultureInfo.InvariantCulture);
    context.Response.Headers["Avenvail-Source"] = poster.Source;
    return Results.Bytes(poster.Content, "image/webp");
});

app.MapPost("/v1/audio", async (HttpContext context, Ffmpeg ffmpeg, ScratchBudget scratch, ScratchDisk disk, ScratchSpace space, Slots slots, ILogger<Program> logger) =>
{
    var request = AudioRequest.Parse(context.Request.Query, settings.MaxAudioBytes);
    var stopwatch = Stopwatch.StartNew();
    await using var work = await Work.StartAsync(context, settings, scratch, disk, space, slots, outputBytes: request.MaxBytes);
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

public partial class Program
{
    private const double Gib = 1024.0 * 1024 * 1024;
}
