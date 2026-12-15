using System.Diagnostics;
using System.Text;

namespace Avenvail.Workers.Shared;

/// <summary>A command-line tool to run, with how much of its output to keep.</summary>
/// <param name="FileName">The tool's path or name.</param>
/// <param name="Arguments">Passed as separate arguments, never through a shell.</param>
public sealed record ToolCommand(string FileName, IReadOnlyList<string> Arguments)
{
    /// <summary>The most characters the tool may write to its output; more stops it at once.</summary>
    public int MaxOutputChars { get; init; } = 16 * 1024 * 1024;

    /// <summary>How many characters of its error output to keep, from the end, where tools say what went wrong.</summary>
    public int ErrorTailChars { get; init; } = 16 * 1024;

    public IReadOnlyDictionary<string, string>? Environment { get; init; }

    /// <summary>Receives the tool's output line by line as it's written, instead of it being kept, for tools that report progress there.</summary>
    public Action<string>? OutputLine { get; init; }

    /// <summary>Receives the tool's process id once it has started.</summary>
    public Action<int>? Started { get; init; }
}

/// <param name="ErrorTail">The end of what the tool wrote to its error output.</param>
public sealed record ToolResult(int ExitCode, string Output, string ErrorTail)
{
    /// <summary>The last line the tool wrote to its error output, or its exit code.</summary>
    public string Reason => ErrorTail.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).LastOrDefault() ?? $"exit code {ExitCode}";
}

/// <summary>The tool wrote more than <see cref="ToolCommand.MaxOutputChars"/>; it was stopped.</summary>
public sealed class ToolOutputTooLargeException(string tool) : Exception($"{tool} wrote more output than allowed.");

/// <summary>The tool couldn't be started.</summary>
public sealed class ToolStartException(string tool, Exception? inner = null) : Exception($"{tool} didn't start.", inner);

/// <summary>
/// Runs a worker's command-line tool. Output and error output are read at the same time, so neither can fill its pipe
/// and stall the tool. As soon as its output is too large, the token is cancelled, or anything else goes wrong, the tool
/// is killed before this returns, and so are its descendants as far as they can still be found from it: one that a
/// wrapper started and left behind after the wrapper itself exited isn't. Run the tools directly, not through a script.
/// </summary>
public static class ToolProcess
{
    public static async Task<ToolResult> RunAsync(ToolCommand command, CancellationToken ct)
    {
        var start = new ProcessStartInfo(command.FileName)
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            RedirectStandardInput = false,
            UseShellExecute = false,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8,
        };
        foreach (var argument in command.Arguments)
        {
            start.ArgumentList.Add(argument);
        }
        foreach (var (key, value) in command.Environment ?? new Dictionary<string, string>())
        {
            start.Environment[key] = value;
        }
        var name = Path.GetFileName(command.FileName);
        Process? started;
        try
        {
            started = Process.Start(start);
        }
        catch (Exception e) when (e is System.ComponentModel.Win32Exception or InvalidOperationException)
        {
            throw new ToolStartException(name, e);
        }
        using var process = started ?? throw new ToolStartException(name);
        command.Started?.Invoke(process.Id);
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(ct);
        try
        {
            var output = command.OutputLine is { } line
                ? ReadLinesAsync(process.StandardOutput, line, stop.Token)
                : ReadAllAsync(process.StandardOutput, command.MaxOutputChars, name, stop.Token);
            var error = ReadTailAsync(process.StandardError, command.ErrorTailChars, stop.Token);
            var readers = new List<Task> { output, error };
            while (readers.Count > 0)
            {
                var done = await Task.WhenAny(readers);
                readers.Remove(done);
                await done;
            }
            await process.WaitForExitAsync(ct);
            return new ToolResult(process.ExitCode, await output, await error);
        }
        finally
        {
            await stop.CancelAsync();
            if (!process.HasExited)
            {
                try
                {
                    process.Kill(entireProcessTree: true);
                }
                catch (InvalidOperationException)
                {
                }
                await process.WaitForExitAsync(CancellationToken.None);
            }
        }
    }

    private static async Task<string> ReadAllAsync(StreamReader reader, int maxChars, string tool, CancellationToken ct)
    {
        var text = new StringBuilder();
        var buffer = new char[8192];
        int read;
        while ((read = await reader.ReadAsync(buffer, ct)) > 0)
        {
            if (text.Length + read > maxChars)
            {
                throw new ToolOutputTooLargeException(tool);
            }
            text.Append(buffer, 0, read);
        }
        return text.ToString();
    }

    private static async Task<string> ReadLinesAsync(StreamReader reader, Action<string> line, CancellationToken ct)
    {
        while (await reader.ReadLineAsync(ct) is { } text)
        {
            line(text);
        }
        return "";
    }

    private static async Task<string> ReadTailAsync(StreamReader reader, int maxChars, CancellationToken ct)
    {
        var text = new StringBuilder();
        var buffer = new char[8192];
        int read;
        while ((read = await reader.ReadAsync(buffer, ct)) > 0)
        {
            text.Append(buffer, 0, read);
            if (text.Length > maxChars)
            {
                text.Remove(0, text.Length - maxChars);
            }
        }
        return text.ToString();
    }
}
