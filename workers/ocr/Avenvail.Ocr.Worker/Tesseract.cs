using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace Avenvail.Ocr.Worker;

public sealed partial class Tesseract(WorkerSettings settings, ILogger<Tesseract> logger)
{
    private static readonly Dictionary<string, string> Names = new()
    {
        ["eng"] = "English",
        ["deu"] = "German",
        ["fra"] = "French",
        ["spa"] = "Spanish",
        ["ita"] = "Italian",
        ["por"] = "Portuguese",
        ["nld"] = "Dutch",
        ["pol"] = "Polish",
        ["swe"] = "Swedish",
        ["dan"] = "Danish",
        ["nor"] = "Norwegian",
        ["fin"] = "Finnish",
        ["ces"] = "Czech",
        ["tur"] = "Turkish",
        ["rus"] = "Russian",
        ["ukr"] = "Ukrainian",
        ["ell"] = "Greek",
        ["ara"] = "Arabic",
        ["heb"] = "Hebrew",
        ["hin"] = "Hindi",
        ["jpn"] = "Japanese",
        ["kor"] = "Korean",
        ["chi_sim"] = "Chinese (simplified)",
        ["chi_tra"] = "Chinese (traditional)",
        ["vie"] = "Vietnamese",
        ["tha"] = "Thai",
        ["ind"] = "Indonesian",
        ["ron"] = "Romanian",
        ["hun"] = "Hungarian",
    };

    public string Engine { get; private set; } = "tesseract";

    public IReadOnlyList<Language> Languages { get; private set; } = [];

    private string? _tessdata;

    /// <summary>
    /// Links the image's language data and any added with <see cref="WorkerSettings.ExtraTessdata"/> into one folder
    /// under the temporary directory, since Tesseract reads from one. Added files take precedence.
    /// </summary>
    public async Task StartAsync(CancellationToken ct)
    {
        var merged = Path.Combine(settings.TempDirectory, "tessdata");
        if (Directory.Exists(merged))
        {
            Directory.Delete(merged, recursive: true);
        }
        Directory.CreateDirectory(merged);
        foreach (var source in (string[])[settings.Tessdata, settings.ExtraTessdata])
        {
            if (!Directory.Exists(source))
            {
                continue;
            }
            foreach (var entry in Directory.EnumerateFileSystemEntries(source))
            {
                var link = Path.Combine(merged, Path.GetFileName(entry));
                if (Path.Exists(link))
                {
                    File.Delete(link);
                }
                File.CreateSymbolicLink(link, entry);
            }
        }
        _tessdata = merged;
        var version = await RunAsync(["--version"], ct);
        Engine = version.Split('\n', StringSplitOptions.TrimEntries).FirstOrDefault(l => l.StartsWith("tesseract", StringComparison.Ordinal)) ?? "tesseract";
        var list = await RunAsync(["--tessdata-dir", merged, "--list-langs"], ct);
        Languages = [.. list.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Skip(1)
            .Where(code => LanguageCode().IsMatch(code) && code != "osd")
            .Order(StringComparer.Ordinal)
            .Select(code => new Language(code, Names.GetValueOrDefault(code, code)))];
        if (Languages.Count == 0)
        {
            throw new InvalidOperationException("Tesseract has no languages installed.");
        }
        logger.LogInformation("{Engine} with {Languages}", Engine, string.Join(", ", Languages.Select(l => l.Code)));
    }

    public void CheckLanguages(IReadOnlyList<string> requested)
    {
        var missing = requested.Where(code => !LanguageCode().IsMatch(code) || Languages.All(l => l.Code != code)).ToList();
        if (missing.Count > 0)
        {
            throw new OcrException(422, "language_unavailable",
                $"This worker doesn't have {string.Join(", ", missing)}. It has {string.Join(", ", Languages.Select(l => l.Code))}. Add languages with the OCR_LANGUAGES build argument.");
        }
    }

    public async Task<IReadOnlyList<Word>> RecognizeAsync(string path, OcrOptions options, CancellationToken ct)
    {
        var psm = options.EffectiveSegmentation switch
        {
            Segmentation.Block => "6",
            Segmentation.Sparse => "11",
            Segmentation.Line => "7",
            _ => "3",
        };
        var tsv = await RunAsync([path, "stdout", "--tessdata-dir", _tessdata ?? settings.Tessdata, "-l", string.Join('+', options.Languages), "--psm", psm, "tsv"], ct);
        return ParseTsv(tsv);
    }

    internal static List<Word> ParseTsv(string tsv)
    {
        var words = new List<Word>();
        foreach (var row in tsv.Split('\n'))
        {
            var columns = row.TrimEnd('\r').Split('\t');
            if (columns.Length < 12 || columns[0] != "5")
            {
                continue;
            }
            var text = columns[11].Trim();
            if (text.Length == 0 || !double.TryParse(columns[10], NumberStyles.Float, CultureInfo.InvariantCulture, out var confidence) || confidence < 0)
            {
                continue;
            }
            int Column(int i) => int.Parse(columns[i], CultureInfo.InvariantCulture);
            words.Add(new Word(text, Math.Round(confidence / 100, 3), Column(6), Column(7), Column(8), Column(9),
                Column(2), Column(2) * 1_000_000 + Column(3) * 1_000 + Column(4)));
        }
        var lines = words.Select(w => w.Line).Distinct().Select((line, index) => (line, index)).ToDictionary(x => x.line, x => x.index);
        return [.. words.Select(w => w with { Line = lines[w.Line] })];
    }

    /// <summary>Lines in reading order, with a blank line between blocks.</summary>
    internal static string TextOf(IReadOnlyList<Word> words)
    {
        var text = new StringBuilder();
        Word? previous = null;
        foreach (var word in words)
        {
            if (previous is not null)
            {
                text.Append(word.Block != previous.Block ? "\n\n" : word.Line != previous.Line ? "\n" : " ");
            }
            text.Append(word.Text);
            previous = word;
        }
        return text.ToString();
    }

    internal static double? ConfidenceOf(IReadOnlyList<Word> words)
    {
        var weight = words.Sum(w => w.Text.Length);
        return weight == 0 ? null : Math.Round(words.Sum(w => w.Confidence * w.Text.Length) / weight, 3);
    }

    private async Task<string> RunAsync(IReadOnlyList<string> arguments, CancellationToken ct)
    {
        var start = new ProcessStartInfo(settings.Tesseract)
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            StandardOutputEncoding = Encoding.UTF8,
        };
        foreach (var argument in arguments)
        {
            start.ArgumentList.Add(argument);
        }
        start.Environment["OMP_THREAD_LIMIT"] = "1";
        using var process = Process.Start(start) ?? throw new OcrException(500, "engine_failed", "Tesseract didn't start.");
        try
        {
            var output = ReadAsync(process.StandardOutput, settings.MaxOutputBytes, ct);
            var error = ReadAsync(process.StandardError, 64 * 1024, ct);
            await process.WaitForExitAsync(ct);
            var (stdout, stderr) = (await output, await error);
            if (process.ExitCode != 0)
            {
                var reason = stderr.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).LastOrDefault() ?? $"exit code {process.ExitCode}";
                throw new OcrException(500, "engine_failed", $"Tesseract failed: {reason}");
            }
            return stdout;
        }
        finally
        {
            if (!process.HasExited)
            {
                process.Kill(entireProcessTree: true);
                await process.WaitForExitAsync(CancellationToken.None);
            }
        }
    }

    private static async Task<string> ReadAsync(StreamReader reader, int maxChars, CancellationToken ct)
    {
        var text = new StringBuilder();
        var buffer = new char[8192];
        int read;
        while ((read = await reader.ReadAsync(buffer, ct)) > 0)
        {
            if (text.Length + read > maxChars)
            {
                throw new OcrException(500, "engine_failed", "Tesseract's output is too large.");
            }
            text.Append(buffer, 0, read);
        }
        return text.ToString();
    }

    [GeneratedRegex("^[a-z]{3}(_[a-z]+)?$")]
    private static partial Regex LanguageCode();
}
