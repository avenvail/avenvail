using Avenvail.Workers.Shared;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using Whisper.net;

namespace Avenvail.Transcribe.Worker.Tests;

public sealed class ModelHostTests
{
    private static ModelHost Host(FakeEngine engine, TimeProvider? time = null) =>
        new(engine, new WorkerSettings { Token = null, ModelIdleTimeout = TimeSpan.FromMinutes(10) }, time ?? TimeProvider.System, NullLogger<ModelHost>.Instance);

    [Fact]
    public async Task JobsForAnotherModelNeverUnloadOneInUse()
    {
        var engine = new FakeEngine { Gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously) };
        using var host = Host(engine);
        var samples = new float[16000];

        var alpha = await host.AcquireAsync("alpha", "/models/alpha.bin", default);
        var first = alpha.Model.TranscribeAsync(samples, new EngineOptions(null, false, 1), _ => { }, default);
        var betaLease = host.AcquireAsync("beta", "/models/beta.bin", default);
        await Task.Delay(100);
        var secondAlpha = host.AcquireAsync("alpha", "/models/alpha.bin", default);
        await Task.Delay(100);

        Assert.False(betaLease.IsCompleted);
        Assert.False(secondAlpha.IsCompleted);
        Assert.DoesNotContain("unload alpha", engine.Events);

        engine.Gate.SetResult();
        await first;
        alpha.Dispose();
        using (var beta = await betaLease)
        {
            await beta.Model.TranscribeAsync(samples, new EngineOptions(null, false, 1), _ => { }, default);
            Assert.False(secondAlpha.IsCompleted);
        }
        using (await secondAlpha)
        {
        }

        Assert.Equal(["load alpha", "start alpha", "end alpha", "unload alpha", "load beta", "start beta", "end beta", "unload beta", "load alpha"], engine.Events);
    }

    [Fact]
    public async Task TwoJobsWaitingForTheSameModelBothGetIt()
    {
        var engine = new FakeEngine();
        using var host = Host(engine);

        var alpha = await host.AcquireAsync("alpha", "/models/alpha.bin", default);
        var firstBeta = host.AcquireAsync("beta", "/models/beta.bin", default);
        var secondBeta = host.AcquireAsync("beta", "/models/beta.bin", default);
        await Task.Delay(100);
        Assert.False(firstBeta.IsCompleted);
        Assert.False(secondBeta.IsCompleted);

        alpha.Dispose();
        using var one = await firstBeta.WaitAsync(TimeSpan.FromSeconds(5));
        using var two = await secondBeta.WaitAsync(TimeSpan.FromSeconds(5));

        Assert.Same(one.Model, two.Model);
        Assert.Equal(["load alpha", "unload alpha", "load beta"], engine.Events);
    }

    [Fact]
    public async Task TheSecondJobForTheSameModelGetsItAfterTheFirstFinished()
    {
        var engine = new FakeEngine();
        using var host = Host(engine);

        var alpha = await host.AcquireAsync("alpha", "/models/alpha.bin", default);
        var firstBeta = host.AcquireAsync("beta", "/models/beta.bin", default);
        var secondBeta = host.AcquireAsync("beta", "/models/beta.bin", default);
        await Task.Delay(100);

        alpha.Dispose();
        (await firstBeta.WaitAsync(TimeSpan.FromSeconds(5))).Dispose();
        using var two = await secondBeta.WaitAsync(TimeSpan.FromSeconds(5));

        Assert.Equal("beta", host.LoadedModel);
        Assert.True(host.IsLeased("beta"));
        Assert.Equal(["load alpha", "unload alpha", "load beta"], engine.Events);
    }

    [Fact]
    public async Task JobsForTwoOtherModelsLoadThemInTurn()
    {
        var engine = new FakeEngine();
        using var host = Host(engine);

        var alpha = await host.AcquireAsync("alpha", "/models/alpha.bin", default);
        var betaLease = host.AcquireAsync("beta", "/models/beta.bin", default);
        await Task.Delay(50);
        var gammaLease = host.AcquireAsync("gamma", "/models/gamma.bin", default);
        await Task.Delay(100);

        alpha.Dispose();
        var beta = await betaLease.WaitAsync(TimeSpan.FromSeconds(5));
        await Task.Delay(100);
        Assert.False(gammaLease.IsCompleted);
        var lateBeta = host.AcquireAsync("beta", "/models/beta.bin", default);
        await Task.Delay(100);
        Assert.False(lateBeta.IsCompleted);

        beta.Dispose();
        (await gammaLease.WaitAsync(TimeSpan.FromSeconds(5))).Dispose();
        (await lateBeta.WaitAsync(TimeSpan.FromSeconds(5))).Dispose();

        Assert.Equal(["load alpha", "unload alpha", "load beta", "unload beta", "load gamma", "unload gamma", "load beta"], engine.Events);
    }

    [Fact]
    public async Task JobsForTheLoadedModelShareIt()
    {
        var engine = new FakeEngine();
        using var host = Host(engine);

        using var one = await host.AcquireAsync("alpha", "/models/alpha.bin", default);
        using var two = await host.AcquireAsync("alpha", "/models/alpha.bin", default);

        Assert.Same(one.Model, two.Model);
        Assert.Equal(["load alpha"], engine.Events);
        Assert.False(await host.UnloadIfIdleAsync("alpha"));
    }

    [Fact]
    public async Task UnloadsAfterTheIdleTimeout()
    {
        var engine = new FakeEngine();
        var time = new FakeTimeProvider();
        using var host = Host(engine, time);

        (await host.AcquireAsync("alpha", "/models/alpha.bin", default)).Dispose();
        time.Advance(TimeSpan.FromMinutes(9));
        Assert.Equal("alpha", host.LoadedModel);
        time.Advance(TimeSpan.FromMinutes(1));

        Assert.Null(host.LoadedModel);
        Assert.Equal(["load alpha", "unload alpha"], engine.Events);
    }

    [Fact]
    public async Task AWaiterThatGivesUpDoesNotBlockOthers()
    {
        var engine = new FakeEngine();
        using var host = Host(engine);
        var alpha = await host.AcquireAsync("alpha", "/models/alpha.bin", default);
        using var cancel = new CancellationTokenSource(100);

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => host.AcquireAsync("beta", "/models/beta.bin", cancel.Token));
        using var again = await host.AcquireAsync("alpha", "/models/alpha.bin", default).WaitAsync(TimeSpan.FromSeconds(2));
        alpha.Dispose();

        Assert.Equal(["load alpha"], engine.Events);
    }

    [Fact]
    public async Task JobsWaitingBehindASwapThatIsAbandonedGoAhead()
    {
        var engine = new FakeEngine();
        using var host = Host(engine);
        using var alpha = await host.AcquireAsync("alpha", "/models/alpha.bin", default);
        using var cancel = new CancellationTokenSource();
        var beta = host.AcquireAsync("beta", "/models/beta.bin", cancel.Token);
        await Task.Delay(50);
        var secondAlpha = host.AcquireAsync("alpha", "/models/alpha.bin", default);
        await Task.Delay(50);
        Assert.False(secondAlpha.IsCompleted);

        await cancel.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => beta);
        using var lease = await secondAlpha.WaitAsync(TimeSpan.FromSeconds(2));

        Assert.Same(alpha.Model, lease.Model);
    }

    [Fact]
    public async Task OnlyJobsAheadForAnotherModelHoldBackAJobForTheLoadedOne()
    {
        var engine = new FakeEngine();
        using var host = Host(engine);
        using var alpha = await host.AcquireAsync("alpha", "/models/alpha.bin", default);
        using var cancel = new CancellationTokenSource();
        var gamma = host.AcquireAsync("gamma", "/models/gamma.bin", cancel.Token);
        await Task.Delay(50);
        var secondAlpha = host.AcquireAsync("alpha", "/models/alpha.bin", default);
        await Task.Delay(50);
        var beta = host.AcquireAsync("beta", "/models/beta.bin", default);
        await Task.Delay(50);

        await cancel.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => gamma);
        using var lease = await secondAlpha.WaitAsync(TimeSpan.FromSeconds(2));

        Assert.Same(alpha.Model, lease.Model);
        Assert.False(beta.IsCompleted);
    }

    [Fact]
    public async Task StoppingNeverUnloadsAModelInUse()
    {
        var engine = new FakeEngine();
        var host = Host(engine);
        var alpha = await host.AcquireAsync("alpha", "/models/alpha.bin", default);

        host.Dispose();
        Assert.Equal(["load alpha"], engine.Events);
        alpha.Dispose();

        Assert.Equal(["load alpha", "unload alpha"], engine.Events);
        await Assert.ThrowsAsync<ObjectDisposedException>(() => host.AcquireAsync("alpha", "/models/alpha.bin", default));
    }

    [Fact]
    public async Task AnIdleTimerFromAnEarlierReleaseNeverUnloadsAModelUsedSince()
    {
        var engine = new FakeEngine();
        var time = new FakeTimeProvider();
        using var host = Host(engine, time);

        (await host.AcquireAsync("alpha", "/models/alpha.bin", default)).Dispose();
        time.Advance(TimeSpan.FromMinutes(6));
        (await host.AcquireAsync("alpha", "/models/alpha.bin", default)).Dispose();
        time.Advance(TimeSpan.FromMinutes(6));

        Assert.Equal("alpha", host.LoadedModel);
        time.Advance(TimeSpan.FromMinutes(4));
        Assert.Null(host.LoadedModel);
    }
}

public sealed class SettingsTests
{
    private static WorkerSettings From(Dictionary<string, string?> values) =>
        WorkerSettings.From(new ConfigurationBuilder().AddInMemoryCollection(values).Build());

    [Fact]
    public void DefaultsMatchTheSpec()
    {
        var settings = From(new() { ["TRANSCRIBE_TOKEN"] = "0123456789abcdef" });

        Assert.Equal(TimeSpan.FromHours(4), settings.MaxDuration);
        Assert.Equal(1, settings.Concurrency);
        Assert.Equal(TimeSpan.FromMinutes(10), settings.ModelIdleTimeout);
        Assert.Equal(TimeSpan.FromHours(1), settings.ResultTtl);
        Assert.Equal(6L << 30, settings.ScratchBytes);
        Assert.Equal(4L << 30, settings.MaxUploadBytes);
        Assert.Equal(Environment.ProcessorCount, settings.Threads);
    }

    [Theory]
    [InlineData("90", 90)]
    [InlineData("90s", 90)]
    [InlineData("15m", 900)]
    [InlineData("2.5h", 9000)]
    public void ReadsDurations(string text, double seconds)
    {
        var settings = From(new() { ["TRANSCRIBE_TOKEN"] = "0123456789abcdef", ["TRANSCRIBE_MAX_DURATION"] = text });

        Assert.Equal(TimeSpan.FromSeconds(seconds), settings.MaxDuration);
    }

    [Fact]
    public void ZeroIdleTimeoutKeepsTheModelLoaded() =>
        Assert.Equal(TimeSpan.Zero, From(new() { ["TRANSCRIBE_TOKEN"] = "0123456789abcdef", ["TRANSCRIBE_MODEL_IDLE_TIMEOUT"] = "0" }).ModelIdleTimeout);

    [Theory]
    [InlineData("TRANSCRIBE_TOKEN", "short")]
    [InlineData("TRANSCRIBE_MAX_DURATION", "0")]
    [InlineData("TRANSCRIBE_MAX_DURATION", "25h")]
    [InlineData("TRANSCRIBE_MAX_DURATION", "soon")]
    [InlineData("TRANSCRIBE_MAX_DURATION", "NaN")]
    [InlineData("TRANSCRIBE_MODEL_IDLE_TIMEOUT", "NaNm")]
    [InlineData("TRANSCRIBE_MODEL_IDLE_TIMEOUT", "1200h")]
    [InlineData("TRANSCRIBE_SWEEP_INTERVAL", "1200h")]
    [InlineData("TRANSCRIBE_CONCURRENCY", "0")]
    public void RefusesBadValues(string key, string value)
    {
        var values = new Dictionary<string, string?> { ["TRANSCRIBE_TOKEN"] = "0123456789abcdef", [key] = value };

        Assert.Throws<InvalidOperationException>(() => From(values));
    }

    [Fact]
    public void SplitsThreadsBetweenConcurrentJobs() =>
        Assert.Equal(Math.Max(1, Environment.ProcessorCount / 2), From(new() { ["TRANSCRIBE_TOKEN"] = "0123456789abcdef", ["TRANSCRIBE_CONCURRENCY"] = "2" }).Threads);
}

public sealed class ResultTests
{
    [Theory]
    [InlineData(null, null)]
    [InlineData("", null)]
    [InlineData("auto", null)]
    [InlineData("en-US", "en")]
    [InlineData("pt-BR", "pt")]
    [InlineData("jv", "jw")]
    [InlineData("nb", "no")]
    [InlineData("haw", "haw")]
    public void MapsRequestedLanguagesToWhisper(string? tag, string? whisper) =>
        Assert.Equal(whisper, Languages.FromRequest(tag));

    [Fact]
    public void RefusesLanguagesWhisperDoesNotKnow() =>
        Assert.Equal("language_unsupported", Assert.Throws<WorkerException>(() => Languages.FromRequest("tlh")).Code);

    [Fact]
    public void BuildsWordsFromTokensAndDropsSpecialOnes()
    {
        var segment = new SegmentData(" Hello, world.", TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(2.5), 0.5f, 0.99f, 0.8f, 0.01f, "en",
        [
            Token("[_BEG_]", 100, 100, 0.9f),
            Token(" Hel", 100, 130, 0.9f),
            Token("lo", 130, 150, 0.7f),
            Token(",", 150, 152, 0.8f),
            Token(" world", 160, 220, 0.6f),
            Token(".", 220, 230, 0.9f),
            Token("[_TT_125]", 250, 250, 0.9f),
        ]);

        var converted = WhisperSegments.Convert(segment)!;

        Assert.Equal("Hello, world.", converted.Text);
        Assert.Equal(1, converted.Start);
        Assert.Equal(2.5, converted.End);
        Assert.Equal(0.8, converted.Confidence);
        Assert.Equal(["Hello,", "world."], converted.Words!.Select(w => w.Text));
        Assert.Equal(1.0, converted.Words![0].Start);
        Assert.Equal(1.52, converted.Words![0].End);
        Assert.Equal(0.8, converted.Words![0].Confidence);
        Assert.Equal(2.3, converted.Words![1].End);
    }

    [Theory]
    [InlineData(" [BLANK_AUDIO]")]
    [InlineData("(music)")]
    [InlineData(" [Music] ")]
    [InlineData("*silence*")]
    [InlineData("   ")]
    public void DropsSegmentsThatAreOnlyANoteAboutTheSound(string text) =>
        Assert.Null(WhisperSegments.Convert(new SegmentData(text, TimeSpan.Zero, TimeSpan.FromSeconds(1), 0, 0, 0, 0.9f, "en", [])));

    [Fact]
    public void KeepsSpeechThatMentionsASound() =>
        Assert.NotNull(WhisperSegments.Convert(new SegmentData("(laughs) That's funny.", TimeSpan.Zero, TimeSpan.FromSeconds(1), 0, 0, 0.5f, 0.1f, "en", [])));

    [Fact]
    public void NoSpeechIsASuccessWithEmptyText()
    {
        var result = Jobs.BuildResult(new EngineOutput([], null), 12.5, new JobRequest("small", null, null, false, null, "k"));

        Assert.Equal("", result.Text);
        Assert.Empty(result.Segments);
        Assert.Null(result.Language);
        Assert.Null(result.Confidence);
        Assert.Equal(12.5, result.Duration);
    }

    [Fact]
    public void TranslationsAreEnglishAndTimesStayWithinTheRecording()
    {
        var output = new EngineOutput([new TranscriptionSegment(9.5, 10.4, "Good morning", null, 0.7, [new TranscriptionWord(9.9, 10.4, "morning", 0.7)])], "de");

        var result = Jobs.BuildResult(output, 10.2, new JobRequest("small", null, null, true, null, "k"));

        Assert.Equal("de", result.Language);
        Assert.Equal("en", result.OutputLanguage);
        Assert.Equal(10.2, result.Segments[0].End);
        Assert.Equal(10.2, result.Segments[0].Words![0].End);
    }

    [Fact]
    public void ReportsJavaneseInBcp47()
    {
        var result = Jobs.BuildResult(new EngineOutput([new TranscriptionSegment(0, 1, "Sugeng enjing", null, null, [])], "jw"), 1, new JobRequest("small", null, null, false, null, "k"));

        Assert.Equal("jv", result.Language);
        Assert.Equal("jv", result.OutputLanguage);
    }

    [Fact]
    public void ProbesTheFileForItsFormatAndSound()
    {
        Assert.Equal("format_not_allowed", Assert.Throws<WorkerException>(() => AudioDecoder.Parse("""{"format":{"format_name":"hls"}}""")).Code);
        Assert.Equal("no_audio", Assert.Throws<WorkerException>(() => AudioDecoder.Parse("""{"format":{"format_name":"mov,mp4"},"streams":[{"codec_type":"video"}]}""")).Code);
        var probe = AudioDecoder.Parse("""{"format":{"format_name":"ogg","duration":"61.5"},"streams":[{"codec_type":"audio"}]}""");
        Assert.Equal(new Probe("ogg", 61.5), probe);
        Assert.Null(AudioDecoder.Parse("""{"format":{"format_name":"ogg","duration":"NaN"},"streams":[{"codec_type":"audio"}]}""").Duration);
        Assert.Equal("media_unreadable", Assert.Throws<WorkerException>(() =>
            AudioDecoder.Parse("""{"format":{"format_name":"ogg","duration":"100000000"},"streams":[{"codec_type":"audio"}]}""")).Code);
    }

    [Theory]
    [InlineData(double.NaN, null)]
    [InlineData(double.PositiveInfinity, null)]
    [InlineData(1.2, 1.0)]
    [InlineData(-0.1, 0.0)]
    [InlineData(0.12345, 0.123)]
    public void ScoresAreFiniteAndBetweenZeroAndOne(double probability, double? score) =>
        Assert.Equal(score, WhisperSegments.Score(probability));

    [Theory]
    [InlineData(3600, "1-hour")]
    [InlineData(14400, "4-hour")]
    [InlineData(5400, "90-minute")]
    [InlineData(10, "10-second")]
    public void DescribesLimits(int seconds, string text) =>
        Assert.Equal(text, AudioDecoder.Describe(TimeSpan.FromSeconds(seconds)));

    private static WhisperToken Token(string text, long start, long end, float probability) =>
        new() { Text = text, Start = start, End = end, Probability = probability };
}

public sealed class TranscriptionScratchTests
{
    [Fact]
    public void StartupOnlyRemovesTranscriptionFilesWhileHoldingTheLock()
    {
        var root = Directory.CreateTempSubdirectory();
        try
        {
            var folder = root.CreateSubdirectory(TranscriptionScratch.Folder);
            var id = Guid.NewGuid().ToString("N");
            foreach (var name in new[] { id + ".in", id + ".pcm", id + ".mp4", "notes.in" })
            {
                File.WriteAllText(Path.Combine(folder.FullName, name), "test");
            }
            using (var space = TranscriptionScratch.Open(root.FullName))
            {
                Assert.False(File.Exists(space.FileFor(id, ".in")));
                Assert.False(File.Exists(space.FileFor(id, ".pcm")));
                Assert.True(File.Exists(space.FileFor(id, ".mp4")));
                Assert.True(File.Exists(space.FileFor("notes", ".in")));
                File.WriteAllText(space.FileFor(id, ".in"), "active");
                Assert.Throws<InvalidOperationException>(() => TranscriptionScratch.Open(root.FullName));
                Assert.True(File.Exists(space.FileFor(id, ".in")));
            }
            using var reopened = TranscriptionScratch.Open(root.FullName);
            Assert.False(File.Exists(reopened.FileFor(id, ".in")));
        }
        finally
        {
            root.Delete(recursive: true);
        }
    }
}
