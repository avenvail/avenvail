using System.Diagnostics;
using Avenvail.Workers.Shared;

namespace Avenvail.Workers.Shared.Tests;

/// <summary>Runs where the POSIX tools the tests use, <c>/bin/sh</c> and <c>yes</c>, exist; elsewhere, such as Windows, it's skipped.</summary>
public sealed class PosixFactAttribute : FactAttribute
{
    public static readonly bool Available = File.Exists("/bin/sh")
        && (Environment.GetEnvironmentVariable("PATH") ?? "").Split(Path.PathSeparator).Any(d => File.Exists(Path.Combine(d, "yes")));

    public PosixFactAttribute()
    {
        if (!Available)
        {
            Skip = "Needs /bin/sh and yes.";
        }
    }
}

public sealed class ToolProcessTests
{
    private static ToolCommand Shell(string script) => new("/bin/sh", ["-c", script]);

    [PosixFact]
    public async Task Returns_the_output_exit_code_and_last_error_line()
    {
        var result = await ToolProcess.RunAsync(Shell("printf 'hello'; echo first >&2; echo 'last words' >&2; exit 3"), CancellationToken.None);

        Assert.Equal((3, "hello"), (result.ExitCode, result.Output));
        Assert.Equal("last words", result.Reason);
    }

    [PosixFact]
    public async Task Hands_over_output_line_by_line_and_the_process_id()
    {
        List<string> lines = [];
        var pid = 0;
        var result = await ToolProcess.RunAsync(Shell("echo $$; printf 'progress=continue\nprogress=end'") with { OutputLine = lines.Add, Started = id => pid = id },
            CancellationToken.None);

        Assert.Equal("", result.Output);
        Assert.Equal([pid.ToString(System.Globalization.CultureInfo.InvariantCulture), "progress=continue", "progress=end"], lines);
    }

    [PosixFact]
    public async Task Passes_arguments_as_they_are_and_the_environment()
    {
        var result = await ToolProcess.RunAsync(
            new ToolCommand("/bin/sh", ["-c", "printf '%s|%s' \"$1\" \"$TOOL_SETTING\"", "sh", "a b; $(rm -rf /)"]) { Environment = new Dictionary<string, string> { ["TOOL_SETTING"] = "1" } },
            CancellationToken.None);

        Assert.Equal("a b; $(rm -rf /)|1", result.Output);
    }

    [PosixFact]
    public async Task Stops_a_tool_as_soon_as_its_output_is_too_large()
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var watch = Stopwatch.StartNew();

        await Assert.ThrowsAsync<ToolOutputTooLargeException>(() => ToolProcess.RunAsync(new ToolCommand("yes", []) { MaxOutputChars = 1024 * 1024 }, deadline.Token));

        Assert.True(watch.Elapsed < TimeSpan.FromSeconds(10));
        Assert.False(deadline.IsCancellationRequested);
    }

    [PosixFact]
    public async Task Keeps_only_the_end_of_a_long_error_output_instead_of_failing()
    {
        var result = await ToolProcess.RunAsync(Shell("yes noise | head -c 2000000 >&2; echo 'the real reason' >&2"), CancellationToken.None);

        Assert.Equal(0, result.ExitCode);
        Assert.True(result.ErrorTail.Length <= 16 * 1024);
        Assert.Equal("the real reason", result.Reason);
    }

    [PosixFact]
    public async Task Kills_the_tool_and_its_children_when_cancelled()
    {
        var marker = Path.Combine(Path.GetTempPath(), $"tool-{Guid.NewGuid():N}");
        using var cancel = new CancellationTokenSource(TimeSpan.FromMilliseconds(300));

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => ToolProcess.RunAsync(Shell($"(sleep 2; touch {marker}) & sleep 30"), cancel.Token));

        await Task.Delay(TimeSpan.FromSeconds(3));
        Assert.False(File.Exists(marker));
    }

    [Fact]
    public async Task A_missing_tool_fails_to_start()
    {
        await Assert.ThrowsAsync<ToolStartException>(() => ToolProcess.RunAsync(new ToolCommand("/nonexistent/tool", []), CancellationToken.None));
    }
}
