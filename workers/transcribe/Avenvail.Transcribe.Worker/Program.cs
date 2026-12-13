using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Avenvail.Transcribe.Worker;

if (args is ["healthcheck"])
{
    using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(5) };
    var port = Environment.GetEnvironmentVariable("ASPNETCORE_HTTP_PORTS")?.Split(';')[0] ?? "8080";
    try
    {
        return (await http.GetAsync(new Uri($"http://127.0.0.1:{port}/health"))).IsSuccessStatusCode ? 0 : 1;
    }
    catch (Exception e) when (e is HttpRequestException or TaskCanceledException)
    {
        return 1;
    }
}

if (args is ["models", .. var command])
{
    return await ModelsCli.RunAsync(command, new ConfigurationBuilder().AddEnvironmentVariables().Build(), Console.Out, Console.Error);
}

var builder = WebApplication.CreateSlimBuilder(args);
var settings = WorkerSettings.From(builder.Configuration);
builder.Services.AddSingleton(settings);
builder.Services.AddSingleton(_ => Catalog.Load());
builder.Services.AddSingleton(_ => ModelDownloadClient.CreateDefault());
builder.Services.AddSingleton<ISpeechEngine, WhisperEngine>();
builder.Services.AddSingleton(s => new ModelStore(settings.ModelsDirectory, s.GetRequiredService<Catalog>(), s.GetRequiredService<ModelDownloadClient>(), s.GetRequiredService<ILogger<ModelStore>>()));
builder.Services.AddSingleton<ModelHost>();
builder.Services.AddSingleton<AudioDecoder>();
builder.Services.AddSingleton<ScratchBudget>();
builder.Services.AddSingleton(_ => ScratchSpace.Open(settings.ScratchDirectory));
builder.Services.AddSingleton<Jobs>();
builder.Services.AddHostedService(s => s.GetRequiredService<Jobs>());
builder.Services.AddSingleton(new UploadSlots(new SemaphoreSlim(settings.MaxUploads)));
builder.Services.ConfigureHttpJsonOptions(o => o.SerializerOptions.PropertyNamingPolicy = JsonNamingPolicy.CamelCase);
builder.WebHost.ConfigureKestrel(k => k.Limits.MaxRequestBodySize = settings.MaxUploadBytes);

var app = builder.Build();
var modelsLock = await ModelsLock.AcquireAsync(settings.ModelsDirectory, app.Logger, app.Lifetime.ApplicationStopping);
app.Lifetime.ApplicationStopped.Register(modelsLock.Dispose);
app.Services.GetRequiredService<ScratchSpace>();
var decoder = app.Services.GetRequiredService<AudioDecoder>();
await decoder.StartAsync(app.Lifetime.ApplicationStopping);
var store = app.Services.GetRequiredService<ModelStore>();
store.StartRefresh(() =>
{
    var installed = store.Installed();
    if (installed.Count == 0)
    {
        app.Logger.LogInformation("No models installed yet. Download one from the connection's Models section in Avenvail, or run: docker compose exec avenvail-transcribe models download {Model}", store.Catalog.Default.Id);
    }
    else
    {
        app.Logger.LogInformation("Installed models: {Models}", string.Join(", ", installed.Select(m => m.Id)));
    }
}, app.Lifetime.ApplicationStopping);
app.Services.GetRequiredService<Jobs>().Start();
app.Logger.LogInformation("{Ffmpeg}, {Engine} ({Variant} image)", decoder.Version, app.Services.GetRequiredService<ISpeechEngine>().Version, settings.Variant);
if (settings.Token is null)
{
    app.Logger.LogWarning("TRANSCRIBE_AUTH is off: anything that can reach this worker can use it. Only do this on a private network.");
}

var token = settings.Token is null ? null : Encoding.UTF8.GetBytes(settings.Token);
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
                throw new TranscribeException(401, "unauthorized", "The token doesn't match this worker's TRANSCRIBE_TOKEN.");
            }
        }
        await next(context);
    }
    catch (TranscribeException e) when (!context.Response.HasStarted)
    {
        if (e.Retryable)
        {
            context.Response.Headers.RetryAfter = "10";
        }
        context.Response.StatusCode = e.Status;
        await context.Response.WriteAsJsonAsync(new ErrorBody(e.Detail), context.RequestAborted);
    }
});

Endpoints.Map(app, settings);

await app.RunAsync();
return 0;

public partial class Program;
