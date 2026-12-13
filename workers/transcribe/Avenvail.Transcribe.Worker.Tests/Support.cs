using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Avenvail.Transcribe.Worker.Tests;

/// <summary>Skipped where ffmpeg isn't installed, such as on Windows. CI and the worker's image have it.</summary>
public static class Installed
{
    public static readonly bool Ffmpeg = OperatingSystem.IsLinux()
        && (Environment.GetEnvironmentVariable("PATH") ?? "").Split(':').Any(dir => File.Exists(Path.Combine(dir, "ffmpeg")) && File.Exists(Path.Combine(dir, "ffprobe")));

    public const string Skip = "ffmpeg isn't installed.";
}

public sealed class FfmpegFactAttribute : FactAttribute
{
    public FfmpegFactAttribute()
    {
        if (!Installed.Ffmpeg)
        {
            Skip = Installed.Skip;
        }
    }
}

/// <summary>Small recordings made with ffmpeg's own test sources, so none are checked in.</summary>
public static class Fixtures
{
    private static readonly Lazy<string> Folder = new(Make);

    public static string PathOf(string name) => Path.Combine(Folder.Value, name);

    public static byte[] Read(string name) => File.ReadAllBytes(PathOf(name));

    public static void Ffmpeg(string dir, params string[] args)
    {
        var start = new ProcessStartInfo("ffmpeg") { WorkingDirectory = dir, RedirectStandardError = true, UseShellExecute = false };
        foreach (var a in (string[])["-v", "error", "-y", .. args])
        {
            start.ArgumentList.Add(a);
        }
        using var p = Process.Start(start)!;
        var error = p.StandardError.ReadToEnd();
        p.WaitForExit();
        if (p.ExitCode != 0)
        {
            throw new InvalidOperationException($"ffmpeg {string.Join(' ', args)}: {error}");
        }
    }

    private static string Make()
    {
        var dir = Path.Combine(Path.GetTempPath(), $"avenvail-transcribe-fixtures-{Guid.NewGuid():N}");
        Directory.CreateDirectory(dir);
        Ffmpeg(dir, "-f", "lavfi", "-i", "sine=frequency=440:duration=3", "-c:a", "libopus", "-b:a", "24k", "tone.ogg");
        Ffmpeg(dir, "-f", "lavfi", "-i", "testsrc2=size=160x120:rate=10:duration=2", "-f", "lavfi", "-i", "sine=duration=2",
            "-c:v", "libx264", "-pix_fmt", "yuv420p", "-c:a", "aac", "-shortest", "clip.mp4");
        Ffmpeg(dir, "-f", "lavfi", "-i", "testsrc2=size=160x120:rate=10:duration=1", "-c:v", "libx264", "-pix_fmt", "yuv420p", "silent-video.mp4");
        Ffmpeg(dir, "-f", "lavfi", "-i", "sine=frequency=300:duration=12", "-c:a", "pcm_s16le", "twelve-seconds.mkv");
        Ffmpeg(dir, "-f", "lavfi", "-i", "anoisesrc=duration=600:amplitude=0.1", "-c:a", "libopus", "-b:a", "6k", "ten-minutes.ogg");
        File.WriteAllBytes(Path.Combine(dir, "understated.mkv"), Understate(File.ReadAllBytes(Path.Combine(dir, "twelve-seconds.mkv")), 1000));
        File.WriteAllText(Path.Combine(dir, "notes.txt"), "Not a recording at all.\n");
        File.WriteAllText(Path.Combine(dir, "playlist.m3u8"), "#EXTM3U\n#EXT-X-TARGETDURATION:2\n#EXTINF:2,\nhttp://127.0.0.1:9/segment.ts\n#EXT-X-ENDLIST\n");
        return dir;
    }

    /// <summary>Rewrites a Matroska file's Duration element (0x4489, a big-endian double in milliseconds) to claim less than it holds.</summary>
    public static byte[] Understate(byte[] mkv, double milliseconds)
    {
        for (var i = 0; i < mkv.Length - 11; i++)
        {
            if (mkv[i] == 0x44 && mkv[i + 1] == 0x89 && mkv[i + 2] == 0x88)
            {
                var value = BitConverter.GetBytes(milliseconds);
                if (BitConverter.IsLittleEndian)
                {
                    Array.Reverse(value);
                }
                value.CopyTo(mkv, i + 3);
                return mkv;
            }
        }
        throw new InvalidOperationException("No 8-byte Duration element found.");
    }
}

/// <summary>A catalog of two tiny made-up models, served by <see cref="FakeHuggingFace"/>.</summary>
public static class TestModels
{
    public static readonly byte[] Alpha = Encoding.ASCII.GetBytes(new string('a', 4096));
    public static readonly byte[] Beta = Encoding.ASCII.GetBytes(new string('b', 8192));
    public const string Revision = "0123456789abcdef0123456789abcdef01234567";

    public static Uri UrlOf(string file) => new($"https://huggingface.co/test/models/resolve/{Revision}/{file}");

    public static Catalog Catalog { get; } = new(
    [
        Model("alpha", "Alpha", "alpha.bin", Alpha, translate: true, recommended: true),
        Model("beta", "Beta", "beta.bin", Beta, translate: false, recommended: false),
    ]);

    private static CatalogModel Model(string id, string label, string file, byte[] content, bool translate, bool recommended) =>
        new(id, label, $"{label} test model", file, UrlOf(file), Convert.ToHexStringLower(SHA256.HashData(content)), content.Length, "q8_0", translate, recommended, new PeakMemory(null, null));
}

/// <summary>Answers model downloads as Hugging Face would, or as it's told to misbehave.</summary>
public sealed class FakeHuggingFace : HttpMessageHandler
{
    public ConcurrentDictionary<string, Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>>> Routes { get; } = new();

    public ConcurrentQueue<Uri> Requests { get; } = new();

    public FakeHuggingFace()
    {
        Serve("alpha.bin", TestModels.Alpha);
        Serve("beta.bin", TestModels.Beta);
    }

    public void Serve(string file, byte[] content) =>
        Routes[TestModels.UrlOf(file).AbsoluteUri] = (_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(content) });

    public void Hang(string file, byte[] start) =>
        Routes[TestModels.UrlOf(file).AbsoluteUri] = (_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StreamContent(new HangingStream(start)) });

    public void Redirect(string file, string location) =>
        Routes[TestModels.UrlOf(file).AbsoluteUri] = (_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.Found) { Headers = { Location = new Uri(location) } });

    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        Requests.Enqueue(request.RequestUri!);
        return Routes.TryGetValue(request.RequestUri!.AbsoluteUri, out var route)
            ? route(request, cancellationToken)
            : Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));
    }

    /// <summary>Returns some bytes, then waits until the reader gives up.</summary>
    private sealed class HangingStream(byte[] start) : Stream
    {
        private int _position;

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => _position; set => throw new NotSupportedException(); }

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            if (_position < start.Length)
            {
                var count = Math.Min(buffer.Length, start.Length - _position);
                start.AsMemory(_position, count).CopyTo(buffer);
                _position += count;
                return count;
            }
            await Task.Delay(Timeout.Infinite, cancellationToken);
            return 0;
        }

        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override void Flush() => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }
}

/// <summary>
/// Stands in for whisper. Each transcription returns one segment per second of audio; a test can hold transcriptions
/// open with <see cref="Gate"/> to see what happens while they run.
/// </summary>
public sealed class FakeEngine : ISpeechEngine
{
    public ConcurrentQueue<string> Events { get; } = new();

    public TaskCompletionSource Gate { get; set; } = Open();

    public int Running;

    public string Version => "fake 1.0";

    public string? Runtime => "Fake";

    public static TaskCompletionSource Open()
    {
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        gate.SetResult();
        return gate;
    }

    public ILoadedModel Load(string path)
    {
        var name = Path.GetFileNameWithoutExtension(path);
        Events.Enqueue("load " + name);
        return new Model(this, name);
    }

    private sealed class Model(FakeEngine engine, string name) : ILoadedModel
    {
        private int _disposed;

        public async Task<EngineOutput> TranscribeAsync(ReadOnlyMemory<float> samples, EngineOptions options, Action<double> progress, CancellationToken ct)
        {
            if (Volatile.Read(ref _disposed) == 1)
            {
                throw new ObjectDisposedException(name);
            }
            Interlocked.Increment(ref engine.Running);
            engine.Events.Enqueue("start " + name);
            try
            {
                progress(0.5);
                await engine.Gate.Task.WaitAsync(ct);
                if (Volatile.Read(ref _disposed) == 1)
                {
                    throw new InvalidOperationException($"{name} was unloaded while in use.");
                }
                var seconds = samples.Length / 16000;
                var segments = Enumerable.Range(0, seconds)
                    .Select(i => new TranscriptionSegment(i, i + 1, $"second {i + 1}", null, 0.9, [new TranscriptionWord(i, i + 0.5, "second", 0.9), new TranscriptionWord(i + 0.5, i + 1, $"{i + 1}", 0.9)]))
                    .ToList();
                return new EngineOutput(segments, options.Language ?? "en");
            }
            finally
            {
                Interlocked.Decrement(ref engine.Running);
                engine.Events.Enqueue("end " + name);
            }
        }

        public void Dispose()
        {
            Volatile.Write(ref _disposed, 1);
            engine.Events.Enqueue("unload " + name);
        }
    }
}

public class WorkerFactory : WebApplicationFactory<Program>
{
    public const string Token = "test-token-0123456789";
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    public string Root { get; } = Path.Combine(Path.GetTempPath(), $"avenvail-transcribe-tests-{Guid.NewGuid():N}");

    public string Models => Path.Combine(Root, "models");

    public string Scratch => Path.Combine(Root, "scratch");

    public FakeEngine Engine { get; } = new();

    public FakeHuggingFace HuggingFace { get; } = new();

    public ConcurrentQueue<string> Logs { get; } = new();

    protected virtual Dictionary<string, string> Settings => [];

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        builder.UseSetting("TRANSCRIBE_TOKEN", Token);
        builder.UseSetting("TRANSCRIBE_MODELS_DIRECTORY", Models);
        builder.UseSetting("TRANSCRIBE_SCRATCH_DIRECTORY", Scratch);
        foreach (var (key, value) in Settings)
        {
            builder.UseSetting(key, value);
        }
        builder.ConfigureServices(s =>
        {
            s.AddSingleton<ILoggerProvider>(new ListLogger(Logs));
            s.AddSingleton(TestModels.Catalog);
            s.AddSingleton<ISpeechEngine>(Engine);
            s.AddSingleton(new ModelDownloadClient(HuggingFace));
        });
    }

    public IEnumerable<string> WorkFiles() => Directory.EnumerateFiles(Path.Combine(Scratch, TranscriptionScratch.Folder)).Where(f => Path.GetFileName(f) != ".lock");

    public HttpClient Authorized()
    {
        var client = CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", Token);
        return client;
    }

    /// <summary>Puts a model in place as if it had been copied in by hand, and has the worker check it.</summary>
    public async Task InstallAsync(string file, byte[] content)
    {
        Directory.CreateDirectory(Models);
        await File.WriteAllBytesAsync(Path.Combine(Models, file), content);
        (await Authorized().PostAsync(new Uri("/v1/models/refresh", UriKind.Relative), null)).EnsureSuccessStatusCode();
    }

    public async Task<ModelList> ModelsAsync() =>
        (await Authorized().GetFromJsonAsync<ModelList>(new Uri("/v1/models", UriKind.Relative), Json))!;

    public static ByteArrayContent Recording(string name) => new(Fixtures.Read(name)) { Headers = { ContentType = new MediaTypeHeaderValue("application/octet-stream") } };

    public async Task<HttpResponseMessage> SubmitAsync(string name, string query, string? key = null)
    {
        var request = new HttpRequestMessage(HttpMethod.Post, new Uri("/v1/jobs?" + query, UriKind.Relative)) { Content = Recording(name) };
        request.Headers.Add("Idempotency-Key", key ?? Guid.NewGuid().ToString("N"));
        return await Authorized().SendAsync(request);
    }

    public async Task<JobStatus> StatusAsync(string id) =>
        (await Authorized().GetFromJsonAsync<JobStatus>(new Uri($"/v1/jobs/{id}", UriKind.Relative), Json))!;

    public async Task<JobStatus> WaitAsync(string id, Func<JobStatus, bool> until, int seconds = 20)
    {
        var deadline = DateTime.UtcNow.AddSeconds(seconds);
        while (true)
        {
            var status = await StatusAsync(id);
            if (until(status))
            {
                return status;
            }
            if (DateTime.UtcNow > deadline)
            {
                throw new TimeoutException($"Job {id} is still {status.State}.");
            }
            await Task.Delay(50);
        }
    }

    public Task<JobStatus> FinishedAsync(string id) => WaitAsync(id, s => JobStates.IsFinished(s.State));

    protected override void Dispose(bool disposing)
    {
        base.Dispose(disposing);
        try
        {
            Directory.Delete(Root, recursive: true);
        }
        catch (IOException)
        {
        }
    }

    private sealed class ListLogger(ConcurrentQueue<string> logs) : ILoggerProvider, ILogger
    {
        public ILogger CreateLogger(string categoryName) => this;

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) =>
            logs.Enqueue(formatter(state, exception) + exception);

        public void Dispose()
        {
        }
    }
}
