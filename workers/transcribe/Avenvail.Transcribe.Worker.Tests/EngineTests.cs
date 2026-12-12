using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace Avenvail.Transcribe.Worker.Tests;

/// <summary>
/// Runs only where TRANSCRIBE_TEST_MODEL names whisper.cpp's tiny test model (models/for-tests-ggml-tiny.bin in its
/// repository), as the image's test stage does. Its weights are random, so these check the engine runs, not what it hears.
/// </summary>
public sealed class WhisperFactAttribute : FactAttribute
{
    public static readonly string? Model = Environment.GetEnvironmentVariable("TRANSCRIBE_TEST_MODEL") is { Length: > 0 } path && File.Exists(path) ? path : null;

    public WhisperFactAttribute()
    {
        if (Model is null)
        {
            Skip = "TRANSCRIBE_TEST_MODEL isn't set.";
        }
        else if (!Installed.Ffmpeg)
        {
            Skip = Installed.Skip;
        }
    }
}

public sealed class RealEngineFactory : WorkerFactory
{
    public static readonly CatalogModel TestModel = new("tiny-test", "Test", "whisper.cpp's test model", "for-tests-ggml-tiny.bin",
        new Uri($"https://huggingface.co/test/models/resolve/{TestModels.Revision}/for-tests-ggml-tiny.bin"),
        "c486fb9f14a28b1c1dc252741a431646cc573450c900b9d9c406e10294aa01e6", 575451, "f16", true, true, new PeakMemory(null, null));

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        base.ConfigureWebHost(builder);
        builder.ConfigureServices(s =>
        {
            s.AddSingleton(new Catalog([TestModel]));
            s.AddSingleton<ISpeechEngine, WhisperEngine>();
        });
    }
}

public sealed class EngineTests : IDisposable
{
    private readonly RealEngineFactory _factory = new();

    public void Dispose() => _factory.Dispose();

    [WhisperFact]
    public async Task TranscribesWithWhisperCpp()
    {
        await _factory.InstallAsync(RealEngineFactory.TestModel.FileName, await File.ReadAllBytesAsync(WhisperFactAttribute.Model!));
        var response = await _factory.SubmitAsync("tone.ogg", "model=tiny-test&language=en");
        Assert.Equal(HttpStatusCode.Accepted, response.StatusCode);
        var job = (await response.Content.ReadFromJsonAsync<JobStatus>(new JsonSerializerOptions(JsonSerializerDefaults.Web)))!;

        var done = await _factory.WaitAsync(job.Id, s => JobStates.IsFinished(s.State), seconds: 120);
        var manifest = (await _factory.Authorized().GetFromJsonAsync<Manifest>(new Uri("/v1/manifest", UriKind.Relative), new JsonSerializerOptions(JsonSerializerDefaults.Web)))!;

        Assert.True(done.State == JobStates.Completed, done.Error?.Message);
        Assert.Equal("tiny-test", manifest.LoadedModel);
        Assert.NotNull(manifest.Runtime);
        Assert.Empty(_factory.WorkFiles());
    }

    [WhisperFact]
    public async Task StopsWhenCancelled()
    {
        var engine = new WhisperEngine();
        using var model = engine.Load(WhisperFactAttribute.Model!);
        using var cancelled = new CancellationTokenSource();
        await cancelled.CancelAsync();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => model.TranscribeAsync(new float[16000 * 5], new EngineOptions(null, false, 2), _ => { }, cancelled.Token));
    }
}

public sealed class CliTests : IDisposable
{
    private readonly WorkerFactory _factory = new();
    private readonly StringWriter _output = new();
    private readonly StringWriter _error = new();

    public void Dispose() => _factory.Dispose();

    private IConfiguration Config(string? models = null) => new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
    {
        ["TRANSCRIBE_TOKEN"] = WorkerFactory.Token,
        ["TRANSCRIBE_MODELS_DIRECTORY"] = models ?? _factory.Models,
    }).Build();

    private Task<int> ThroughWorkerAsync(params string[] args) =>
        ModelsCli.RunAsync(args, Config(), _output, _error, _factory.Server.CreateHandler(), catalog: TestModels.Catalog);

    private Task<int> DirectlyAsync(string models, params string[] args) =>
        ModelsCli.RunAsync(args, Config(models), _output, _error, new Unreachable(), new ModelDownloadClient(new FakeHuggingFace()), TestModels.Catalog);

    [Fact]
    public async Task DownloadsThroughTheRunningWorker()
    {
        var code = await ThroughWorkerAsync("download", "alpha");

        Assert.True(code == 0, _error.ToString());
        Assert.Contains("Installed alpha.", _output.ToString(), StringComparison.Ordinal);
        Assert.Equal(ModelStatuses.Installed, (await _factory.ModelsAsync()).Models.Single(m => m.Id == "alpha").Status);
        Assert.Equal(0, await ThroughWorkerAsync("list"));
        Assert.Matches(@"alpha\s+Alpha\s+0 MiB\s+installed, recommended", _output.ToString());
    }

    [FfmpegFact]
    public async Task CantRemoveAModelInUse()
    {
        await _factory.InstallAsync("alpha.bin", TestModels.Alpha);
        _factory.Engine.Gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var job = (await (await _factory.SubmitAsync("tone.ogg", "model=alpha")).Content.ReadFromJsonAsync<JobStatus>(new JsonSerializerOptions(JsonSerializerDefaults.Web)))!;
        await _factory.WaitAsync(job.Id, s => s.State == JobStates.Transcribing);

        var code = await ThroughWorkerAsync("remove", "alpha");
        _factory.Engine.Gate.SetResult();

        Assert.Equal(1, code);
        Assert.Contains("is using alpha", _error.ToString(), StringComparison.Ordinal);
        Assert.True(File.Exists(Path.Combine(_factory.Models, "alpha.bin")));
    }

    [Fact]
    public async Task WorksOnTheVolumeWhenNoWorkerRuns()
    {
        var models = Path.Combine(_factory.Root, "offline");
        Directory.CreateDirectory(models);
        await File.WriteAllBytesAsync(Path.Combine(models, "beta.bin"), TestModels.Beta);

        Assert.Equal(0, await DirectlyAsync(models, "refresh"));
        Assert.Matches(@"beta\s+Beta\s+0 MiB\s+installed", _output.ToString());
        Assert.Equal(0, await DirectlyAsync(models, "download", "alpha"));
        Assert.Equal(TestModels.Alpha, await File.ReadAllBytesAsync(Path.Combine(models, "alpha.bin")));
        Assert.Equal(0, await DirectlyAsync(models, "remove", "beta"));
        Assert.False(File.Exists(Path.Combine(models, "beta.bin")));
    }

    [Fact]
    public async Task LeavesAVolumeAnotherContainerHolds()
    {
        var models = Path.Combine(_factory.Root, "held");
        using var held = ModelsLock.TryAcquire(models);
        Assert.NotNull(held);

        var code = await DirectlyAsync(models, "list");

        Assert.Equal(1, code);
        Assert.Contains("Another container is using", _error.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task ExplainsItsCommands()
    {
        Assert.Equal(2, await ModelsCli.RunAsync(["download"], Config(), _output, _error, catalog: TestModels.Catalog));
        Assert.Contains("Models: alpha, beta", _error.ToString(), StringComparison.Ordinal);
    }

    private sealed class Unreachable : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            throw new HttpRequestException("Connection refused");
    }
}
