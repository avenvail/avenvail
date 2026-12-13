using System.Text.Json;
using Avenvail.Workers.Shared;
using Avenvail.Transcribe.Worker;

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
builder.Services.AddSingleton(new ScratchBudget(settings.ScratchBytes));
builder.Services.AddSingleton(_ => TranscriptionScratch.Open(settings.ScratchDirectory));
builder.Services.AddSingleton<Jobs>();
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
_ = Task.Run(async () =>
{
    await store.RefreshAsync(app.Lifetime.ApplicationStopping);
    var installed = store.Installed();
    if (installed.Count == 0)
    {
        app.Logger.LogInformation("No models installed yet. Download one from the connection's Models section in Avenvail, or run: docker compose exec avenvail-transcribe models download {Model}", store.Catalog.Default.Id);
    }
    else
    {
        app.Logger.LogInformation("Installed models: {Models}", string.Join(", ", installed.Select(m => m.Id)));
    }
});
app.Services.GetRequiredService<Jobs>().Start();
app.Logger.LogInformation("{Ffmpeg}, {Engine} ({Variant} image)", decoder.Version, app.Services.GetRequiredService<ISpeechEngine>().Version, settings.Variant);
if (settings.Token is null)
{
    app.Logger.LogWarning("TRANSCRIBE_AUTH is off: anything that can reach this worker can use it. Only do this on a private network.");
}

app.UseWorkerProtocol(settings.Token, "TRANSCRIBE_TOKEN");
Endpoints.Map(app, settings);

await app.RunAsync();
return 0;

public partial class Program;
