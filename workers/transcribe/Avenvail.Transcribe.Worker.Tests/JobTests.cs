using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Avenvail.Workers.Shared;
using Microsoft.Extensions.DependencyInjection;

namespace Avenvail.Transcribe.Worker.Tests;

public sealed class JobTests : IAsyncLifetime
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    private readonly WorkerFactory _factory = new();

    public async Task InitializeAsync()
    {
        await _factory.InstallAsync("alpha.bin", TestModels.Alpha);
        await _factory.InstallAsync("beta.bin", TestModels.Beta);
    }

    public Task DisposeAsync()
    {
        _factory.Engine.Gate.TrySetResult();
        _factory.Dispose();
        return Task.CompletedTask;
    }

    private static async Task<ErrorDetail> ErrorAsync(HttpResponseMessage response) =>
        (await response.Content.ReadFromJsonAsync<ErrorBody>(Json))!.Error;

    private static async Task<JobStatus> AcceptedAsync(HttpResponseMessage response)
    {
        Assert.True(response.StatusCode == HttpStatusCode.Accepted, await response.Content.ReadAsStringAsync());
        return (await response.Content.ReadFromJsonAsync<JobStatus>(Json))!;
    }

    [FfmpegFact]
    public async Task ATranscriptionMovesThroughItsStates()
    {
        _factory.Engine.Gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        var response = await _factory.SubmitAsync("tone.ogg", "model=alpha&language=en-US&translate=true");
        var queued = await AcceptedAsync(response);
        Assert.Equal($"/v1/jobs/{queued.Id}", response.Headers.Location?.OriginalString);
        var transcribing = await _factory.WaitAsync(queued.Id, s => s.State == JobStates.Transcribing && s.Progress > 0.5);
        var early = await _factory.Authorized().GetAsync(new Uri($"/v1/jobs/{queued.Id}/result", UriKind.Relative));
        _factory.Engine.Gate.SetResult();
        var done = await _factory.FinishedAsync(queued.Id);
        var result = (await _factory.Authorized().GetFromJsonAsync<TranscriptionResult>(new Uri($"/v1/jobs/{queued.Id}/result", UriKind.Relative), Json))!;

        Assert.Equal(JobStates.Queued, queued.State);
        Assert.Equal(0.55, transcribing.Progress);
        Assert.Equal(HttpStatusCode.Conflict, early.StatusCode);
        Assert.Equal(JobStates.Completed, done.State);
        Assert.Equal(1, done.Progress);
        Assert.Equal(3, done.Duration!.Value, 1);
        Assert.Equal("second 1 second 2 second 3", result.Text);
        Assert.Equal("en", result.Language);
        Assert.Equal("en", result.OutputLanguage);
        Assert.Equal("alpha", result.Model);
        Assert.Equal("whisper.cpp", result.Engine);
        Assert.Equal(3, result.Segments.Count);
        Assert.Equal(2, result.Segments[1].Words!.Count);
        Assert.Equal(0.9, result.Confidence);
        Assert.Empty(_factory.WorkFiles());
    }

    [FfmpegFact]
    public async Task ReadsTheSoundOfAVideo()
    {
        var job = await AcceptedAsync(await _factory.SubmitAsync("clip.mp4", "model=alpha"));

        var done = await _factory.FinishedAsync(job.Id);

        Assert.Equal(JobStates.Completed, done.State);
        Assert.Equal(2, done.Duration!.Value, 1);
    }

    [FfmpegFact]
    public async Task RefusesFilesWithoutSoundOrInOtherFormats()
    {
        var silent = await _factory.SubmitAsync("silent-video.mp4", "model=alpha");
        var text = await _factory.SubmitAsync("notes.txt", "model=alpha");
        var playlist = await _factory.SubmitAsync("playlist.m3u8", "model=alpha");

        Assert.Equal("no_audio", (await ErrorAsync(silent)).Code);
        Assert.Equal(HttpStatusCode.UnprocessableEntity, text.StatusCode);
        Assert.Equal(HttpStatusCode.UnprocessableEntity, playlist.StatusCode);
        Assert.Empty(_factory.WorkFiles());
    }

    [FfmpegFact]
    public async Task TheSameIdempotencyKeyReturnsTheSameJob()
    {
        _factory.Engine.Gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        var first = await AcceptedAsync(await _factory.SubmitAsync("tone.ogg", "model=alpha", key: "file-1:rev-1"));
        var retry = await _factory.SubmitAsync("tone.ogg", "model=alpha", key: "file-1:rev-1");
        var other = await _factory.SubmitAsync("tone.ogg", "model=beta", key: "file-1:rev-1");
        _factory.Engine.Gate.SetResult();

        Assert.Equal(HttpStatusCode.OK, retry.StatusCode);
        Assert.Equal(first.Id, (await retry.Content.ReadFromJsonAsync<JobStatus>(Json))!.Id);
        Assert.Equal("idempotency_conflict", (await ErrorAsync(other)).Code);
        await _factory.FinishedAsync(first.Id);
        Assert.Empty(_factory.WorkFiles());
    }

    [FfmpegFact]
    public async Task RefusesWhatItCantDoBeforeReceivingTheRecording()
    {
        var translate = await _factory.SubmitAsync("tone.ogg", "model=beta&translate=true");
        var unknownModel = await _factory.SubmitAsync("tone.ogg", "model=gamma");
        var language = await _factory.SubmitAsync("tone.ogg", "model=alpha&language=tlh");
        var noKey = await _factory.Authorized().PostAsync(new Uri("/v1/jobs?model=alpha", UriKind.Relative), WorkerFactory.Recording("tone.ogg"));
        await _factory.Authorized().DeleteAsync(new Uri("/v1/models/beta", UriKind.Relative));
        var missing = await _factory.SubmitAsync("tone.ogg", "model=beta");

        Assert.Equal("translate_unsupported", (await ErrorAsync(translate)).Code);
        Assert.Equal("model_unknown", (await ErrorAsync(unknownModel)).Code);
        Assert.Equal("language_unsupported", (await ErrorAsync(language)).Code);
        Assert.Equal(HttpStatusCode.BadRequest, noKey.StatusCode);
        Assert.Equal(HttpStatusCode.Conflict, missing.StatusCode);
        Assert.Equal("model_not_installed", (await ErrorAsync(missing)).Code);
    }

    [FfmpegFact]
    public async Task RefusesARecordingLongerThanTheJobAllows()
    {
        var response = await _factory.SubmitAsync("twelve-seconds.mkv", "model=alpha&maxDuration=10");

        var error = await ErrorAsync(response);
        Assert.Equal("too_long", error.Code);
        Assert.Contains("10-second", error.Message, StringComparison.Ordinal);
        Assert.Empty(_factory.WorkFiles());
    }

    [FfmpegFact]
    public async Task StopsWhileDecodingAFileThatUnderstatesItsLength()
    {
        var job = await AcceptedAsync(await _factory.SubmitAsync("understated.mkv", "model=alpha&maxDuration=5"));

        var done = await _factory.FinishedAsync(job.Id);

        Assert.Equal(1.0, (await new AudioDecoder(new WorkerSettings { Token = null }).ProbeAsync(Fixtures.PathOf("understated.mkv"), default)).Duration!.Value, 1);
        Assert.Equal(JobStates.Failed, done.State);
        Assert.Equal("too_long", done.Error!.Code);
        Assert.Empty(_factory.Engine.Events);
        Assert.Empty(_factory.WorkFiles());
    }

    [FfmpegFact]
    public async Task CancellingARunningJobStopsIt()
    {
        _factory.Engine.Gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var job = await AcceptedAsync(await _factory.SubmitAsync("tone.ogg", "model=alpha"));
        await _factory.WaitAsync(job.Id, s => s.State == JobStates.Transcribing);

        var cancel = await _factory.Authorized().DeleteAsync(new Uri($"/v1/jobs/{job.Id}", UriKind.Relative));
        var done = await _factory.FinishedAsync(job.Id);
        var forget = await _factory.Authorized().DeleteAsync(new Uri($"/v1/jobs/{job.Id}", UriKind.Relative));

        Assert.Equal(HttpStatusCode.Accepted, cancel.StatusCode);
        Assert.Equal(JobStates.Cancelled, done.State);
        Assert.Equal(HttpStatusCode.NoContent, forget.StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await _factory.Authorized().GetAsync(new Uri($"/v1/jobs/{job.Id}", UriKind.Relative))).StatusCode);
        Assert.Empty(_factory.WorkFiles());
        // Forgetting the last job stops the expiry sweep right away, without waiting for it to find nothing.
        Assert.False(_factory.Services.GetRequiredService<Jobs>().Sweeping);
    }

    [FfmpegFact]
    public async Task StoppingTheWorkerCancelsRunningJobsAndWaitsForThem()
    {
        _factory.Engine.Gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var job = await AcceptedAsync(await _factory.SubmitAsync("tone.ogg", "model=alpha"));
        await _factory.WaitAsync(job.Id, s => s.State == JobStates.Transcribing);
        var jobs = _factory.Services.GetRequiredService<Jobs>();

        await jobs.StopAsync(default).WaitAsync(TimeSpan.FromSeconds(10));

        Assert.Equal(JobStates.Cancelled, jobs.Find(job.Id)!.State);
        Assert.Equal(0, _factory.Engine.Running);
        Assert.Contains("end alpha", _factory.Engine.Events);
        Assert.Empty(_factory.WorkFiles());
    }

    [FfmpegFact]
    public async Task AWorkerThatIsStoppingRefusesNewJobsAsRetryable()
    {
        await _factory.Services.GetRequiredService<Jobs>().StopAsync(default).WaitAsync(TimeSpan.FromSeconds(10));

        var response = await _factory.SubmitAsync("tone.ogg", "model=alpha");

        Assert.Equal(HttpStatusCode.ServiceUnavailable, response.StatusCode);
        Assert.Equal("stopping", (await ErrorAsync(response)).Code);
        Assert.Empty(_factory.WorkFiles());
    }

    [FfmpegFact]
    public async Task RemovingAModelAJobUsesIsRefused()
    {
        _factory.Engine.Gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var job = await AcceptedAsync(await _factory.SubmitAsync("tone.ogg", "model=alpha"));
        await _factory.WaitAsync(job.Id, s => s.State == JobStates.Transcribing);

        var removal = await _factory.Authorized().DeleteAsync(new Uri("/v1/models/alpha", UriKind.Relative));
        var listed = (await _factory.ModelsAsync()).Models.Single(m => m.Id == "alpha");
        _factory.Engine.Gate.SetResult();
        await _factory.FinishedAsync(job.Id);
        var later = await _factory.Authorized().DeleteAsync(new Uri("/v1/models/alpha", UriKind.Relative));

        Assert.Equal("model_in_use", (await ErrorAsync(removal)).Code);
        Assert.True(listed.InUse);
        Assert.True(listed.Loaded);
        Assert.Equal(HttpStatusCode.NoContent, later.StatusCode);
        Assert.Contains("unload alpha", _factory.Engine.Events);
    }

    [FfmpegFact]
    public async Task ExtraJobsWaitTheirTurn()
    {
        _factory.Engine.Gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        var first = await AcceptedAsync(await _factory.SubmitAsync("tone.ogg", "model=alpha"));
        var second = await AcceptedAsync(await _factory.SubmitAsync("tone.ogg", "model=beta"));
        await _factory.WaitAsync(first.Id, s => s.State == JobStates.Transcribing);
        var waiting = await _factory.StatusAsync(second.Id);
        var cancelQueued = await _factory.Authorized().DeleteAsync(new Uri($"/v1/jobs/{second.Id}", UriKind.Relative));
        _factory.Engine.Gate.SetResult();

        Assert.Equal(JobStates.Queued, waiting.State);
        Assert.Equal(JobStates.Cancelled, (await _factory.StatusAsync(second.Id)).State);
        Assert.Equal(HttpStatusCode.Accepted, cancelQueued.StatusCode);
        Assert.Equal(JobStates.Completed, (await _factory.FinishedAsync(first.Id)).State);
        Assert.DoesNotContain("load beta", _factory.Engine.Events);
    }
}

/// <summary>A worker whose ffmpeg hangs instead of decoding, and whose jobs expire within seconds.</summary>
public sealed class ShortLivedWorkerFactory : WorkerFactory
{
    public string Script { get; } = Path.Combine(Path.GetTempPath(), $"slow-ffmpeg-{Guid.NewGuid():N}.sh");

    public ShortLivedWorkerFactory()
    {
        File.WriteAllText(Script, """
            #!/bin/sh
            case "$*" in
              *-version*) echo "ffmpeg version 9.9"; exit 0 ;;
            esac
            echo $$ >> "$0.pids"
            exec sleep 30
            """.ReplaceLineEndings("\n"));
        if (OperatingSystem.IsLinux())
        {
            File.SetUnixFileMode(Script, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }
    }

    protected override Dictionary<string, string> Settings => new()
    {
        ["TRANSCRIBE_FFMPEG"] = Script,
        ["TRANSCRIBE_RESULT_TTL"] = "2s",
        ["TRANSCRIBE_SWEEP_INTERVAL"] = "0.2s",
    };

    public IEnumerable<int> Pids => File.Exists(Script + ".pids")
        ? File.ReadAllLines(Script + ".pids").Select(l => int.Parse(l, CultureInfo.InvariantCulture))
        : [];
}

public sealed class ExpiryTests : IAsyncLifetime
{
    private readonly ShortLivedWorkerFactory _factory = new();

    public Task InitializeAsync() => _factory.InstallAsync("alpha.bin", TestModels.Alpha);

    public Task DisposeAsync()
    {
        _factory.Dispose();
        return Task.CompletedTask;
    }

    private static bool IsRunning(int pid)
    {
        try
        {
            using var process = Process.GetProcessById(pid);
            return !process.HasExited;
        }
        catch (ArgumentException)
        {
            return false;
        }
    }

    [FfmpegFact]
    public async Task CancellingWhileDecodingKillsFfmpeg()
    {
        var response = await _factory.SubmitAsync("tone.ogg", "model=alpha");
        var job = (await response.Content.ReadFromJsonAsync<JobStatus>(new JsonSerializerOptions(JsonSerializerDefaults.Web)))!;
        await _factory.WaitAsync(job.Id, s => s.State == JobStates.Decoding && _factory.Pids.Any());

        await _factory.Authorized().DeleteAsync(new Uri($"/v1/jobs/{job.Id}", UriKind.Relative));
        var done = await _factory.FinishedAsync(job.Id);

        Assert.Equal(JobStates.Cancelled, done.State);
        var deadline = DateTime.UtcNow.AddSeconds(5);
        while (_factory.Pids.Any(IsRunning) && DateTime.UtcNow < deadline)
        {
            await Task.Delay(50);
        }
        Assert.DoesNotContain(_factory.Pids, IsRunning);
        Assert.Empty(_factory.WorkFiles());
    }

    [FfmpegFact]
    public async Task JobsNobodyAsksAboutAreCancelledAndForgotten()
    {
        var response = await _factory.SubmitAsync("tone.ogg", "model=alpha");
        var job = (await response.Content.ReadFromJsonAsync<JobStatus>(new JsonSerializerOptions(JsonSerializerDefaults.Web)))!;

        await Task.Delay(TimeSpan.FromSeconds(3.5));
        var status = await _factory.Authorized().GetAsync(new Uri($"/v1/jobs/{job.Id}", UriKind.Relative));

        Assert.Equal(HttpStatusCode.NotFound, status.StatusCode);
        Assert.Contains(_factory.Logs, l => l.Contains("nobody asked about it", StringComparison.Ordinal));
        var deadline = DateTime.UtcNow.AddSeconds(5);
        while (_factory.Pids.Any(IsRunning) && DateTime.UtcNow < deadline)
        {
            await Task.Delay(50);
        }
        Assert.DoesNotContain(_factory.Pids, IsRunning);
        Assert.Empty(_factory.WorkFiles());
    }
}

public sealed class ExpiringWorkerFactory : WorkerFactory
{
    protected override Dictionary<string, string> Settings => new()
    {
        ["TRANSCRIBE_RESULT_TTL"] = "1s",
        ["TRANSCRIBE_SWEEP_INTERVAL"] = "0.2s",
    };
}

public sealed class ResultExpiryTests : IAsyncLifetime
{
    private readonly ExpiringWorkerFactory _factory = new();

    public Task InitializeAsync() => _factory.InstallAsync("alpha.bin", TestModels.Alpha);

    public Task DisposeAsync()
    {
        _factory.Dispose();
        return Task.CompletedTask;
    }

    [FfmpegFact]
    public async Task FinishedResultsExpire()
    {
        var jobs = _factory.Services.GetRequiredService<Jobs>();
        Assert.False(jobs.Sweeping);

        var response = await _factory.SubmitAsync("tone.ogg", "model=alpha");
        Assert.True(jobs.Sweeping);
        var job = (await response.Content.ReadFromJsonAsync<JobStatus>(new JsonSerializerOptions(JsonSerializerDefaults.Web)))!;
        Assert.Equal(JobStates.Completed, (await _factory.FinishedAsync(job.Id)).State);

        await Task.Delay(TimeSpan.FromSeconds(2));

        Assert.Equal(HttpStatusCode.NotFound, (await _factory.Authorized().GetAsync(new Uri($"/v1/jobs/{job.Id}/result", UriKind.Relative))).StatusCode);
        Assert.Empty(_factory.WorkFiles());
        Assert.False(jobs.Sweeping);
    }
}

public sealed class ConfiguredWorkerFactory(Dictionary<string, string> settings) : WorkerFactory
{
    protected override Dictionary<string, string> Settings => settings;
}

public sealed class AdmissionTests
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    private static async Task<ConfiguredWorkerFactory> StartAsync(Dictionary<string, string> settings)
    {
        var factory = new ConfiguredWorkerFactory(settings);
        await factory.InstallAsync("alpha.bin", TestModels.Alpha);
        return factory;
    }

    private static async Task<ErrorDetail> ErrorAsync(HttpResponseMessage response) =>
        (await response.Content.ReadFromJsonAsync<ErrorBody>(Json))!.Error;

    [FfmpegFact]
    public async Task ScratchIsReservedForTheLongestDecodeTheLimitAllowsWhateverTheFileClaims()
    {
        using var factory = await StartAsync(new() { ["TRANSCRIBE_MAX_DURATION"] = "60s" });
        factory.Engine.Gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var budget = factory.Services.GetRequiredService<ScratchBudget>();
        var length = Fixtures.Read("understated.mkv").LongLength;

        var job = (await (await factory.SubmitAsync("understated.mkv", "model=alpha")).Content.ReadFromJsonAsync<JobStatus>(Json))!;
        await factory.WaitAsync(job.Id, s => s.State != JobStates.Queued);

        Assert.Equal(length + AudioDecoder.MaxDecodedBytes(TimeSpan.FromSeconds(60)), budget.Used);
        factory.Engine.Gate.SetResult();
        await factory.FinishedAsync(job.Id);
        Assert.Equal(0, budget.Used);
    }

    [FfmpegFact]
    public async Task AJobThatCanNeverFitIsRefusedAndOneThatWaitsForRoomIsBusy()
    {
        var room = AudioDecoder.MaxDecodedBytes(TimeSpan.FromSeconds(60)) + (1L << 20);
        using var factory = await StartAsync(new() { ["TRANSCRIBE_SCRATCH_BYTES"] = room.ToString(CultureInfo.InvariantCulture) });
        factory.Engine.Gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        var tooLarge = await factory.SubmitAsync("tone.ogg", "model=alpha");
        var first = await factory.SubmitAsync("tone.ogg", "model=alpha&maxDuration=60");
        var second = await factory.SubmitAsync("tone.ogg", "model=alpha&maxDuration=60");

        Assert.Equal(HttpStatusCode.RequestEntityTooLarge, tooLarge.StatusCode);
        var never = await ErrorAsync(tooLarge);
        Assert.Equal("input_too_large", never.Code);
        Assert.False(never.Retryable);
        Assert.Contains("4-hour limit", never.Message, StringComparison.Ordinal);
        Assert.Equal(HttpStatusCode.Accepted, first.StatusCode);
        Assert.Equal((HttpStatusCode)507, second.StatusCode);
        var full = await ErrorAsync(second);
        Assert.Equal("scratch_full", full.Code);
        Assert.True(full.Retryable);

        factory.Engine.Gate.SetResult();
        await factory.FinishedAsync((await first.Content.ReadFromJsonAsync<JobStatus>(Json))!.Id);
        Assert.Equal(HttpStatusCode.Accepted, (await factory.SubmitAsync("tone.ogg", "model=alpha&maxDuration=60")).StatusCode);
    }

    [Fact]
    public async Task TheJobLimitHoldsForRecordingsAdmittedAtTheSameTime()
    {
        using var factory = await StartAsync(new() { ["TRANSCRIBE_MAX_JOBS"] = "1" });
        factory.Engine.Gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var jobs = factory.Services.GetRequiredService<Jobs>();
        var first = new JobRequest("alpha", null, null, false, null, "first");
        var second = first with { IdempotencyKey = "second" };

        jobs.CheckAdmission(first);
        jobs.CheckAdmission(second);
        jobs.Add(first, "/nonexistent/first.in", "/nonexistent/first.pcm", new Probe("ogg", 1), Stream.Null);
        var refused = Assert.Throws<WorkerException>(() => jobs.Add(second, "/nonexistent/second.in", "/nonexistent/second.pcm", new Probe("ogg", 1), Stream.Null));

        Assert.Equal(429, refused.Status);
        Assert.Equal("busy", refused.Code);
        factory.Engine.Gate.SetResult();
    }
}
