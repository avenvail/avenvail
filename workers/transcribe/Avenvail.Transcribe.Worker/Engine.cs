using System.Buffers;
using System.IO.MemoryMappedFiles;
using System.Text;
using System.Text.RegularExpressions;
using Avenvail.Workers.Shared;
using Whisper.net;
using Whisper.net.LibraryLoader;

namespace Avenvail.Transcribe.Worker;

/// <param name="Language">A whisper language code, or null to detect it.</param>
public sealed record EngineOptions(string? Language, bool Translate, int Threads);

/// <summary>A speech-to-text engine that loads one model file at a time.</summary>
public interface ISpeechEngine
{
    string Version { get; }

    /// <summary>The native build that was loaded, such as Cpu or Cuda12, once a model has been.</summary>
    string? Runtime { get; }

    ILoadedModel Load(string path);
}

/// <param name="Language">The language detected or given, as a whisper code.</param>
public sealed record EngineOutput(IReadOnlyList<TranscriptionSegment> Segments, string? Language);

public interface ILoadedModel : IDisposable
{
    /// <summary>Transcribes 16 kHz mono samples. Progress is reported from 0 to 1.</summary>
    Task<EngineOutput> TranscribeAsync(ReadOnlyMemory<float> samples, EngineOptions options, Action<double> progress, CancellationToken ct);
}

public sealed class WhisperEngine : ISpeechEngine
{
    public string Version { get; } = "Whisper.net " + (typeof(WhisperFactory).Assembly.GetName().Version?.ToString(3) ?? "?");

    public string? Runtime => RuntimeOptions.LoadedLibrary?.ToString().ToLowerInvariant();

    public ILoadedModel Load(string path) => new WhisperModel(WhisperFactory.FromPath(path));

    private sealed class WhisperModel(WhisperFactory factory) : ILoadedModel
    {
        public async Task<EngineOutput> TranscribeAsync(ReadOnlyMemory<float> samples, EngineOptions options, Action<double> progress, CancellationToken ct)
        {
            var builder = factory.CreateBuilder()
                .WithThreads(options.Threads)
                .WithLanguage(options.Language ?? "auto")
                .WithProbabilities()
                .WithTokenTimestamps()
                .WithProgressHandler(p => progress(p / 100.0));
            if (options.Translate)
            {
                builder = builder.WithTranslate();
            }
            await using var processor = builder.Build();
            var segments = new List<TranscriptionSegment>();
            string? language = null;
            await foreach (var segment in processor.ProcessAsync(samples, ct))
            {
                language = segment.Language;
                if (WhisperSegments.Convert(segment) is { } converted)
                {
                    segments.Add(converted);
                }
            }
            return new EngineOutput(segments, language ?? options.Language);
        }

        public void Dispose() => factory.Dispose();
    }
}

internal static partial class WhisperSegments
{
    /// <summary>Whisper's segment, without its special tokens, with words built from the tokens that make them up.</summary>
    public static TranscriptionSegment? Convert(SegmentData segment)
    {
        var text = segment.Text.Trim();
        if (text.Length == 0 || NonSpeech().IsMatch(text))
        {
            return null;
        }
        var words = new List<TranscriptionWord>();
        StringBuilder? current = null;
        long start = 0, end = 0;
        double confidence = 0;
        var tokens = 0;
        void Flush()
        {
            if (current is { Length: > 0 } && current.ToString().Trim() is { Length: > 0 } word)
            {
                words.Add(new TranscriptionWord(start / 100.0, Math.Max(end, start) / 100.0, word, Score(confidence / tokens)));
            }
            current = null;
        }
        foreach (var token in segment.Tokens)
        {
            if (token.Text is not { Length: > 0 } piece || piece.StartsWith("[_", StringComparison.Ordinal) || piece.StartsWith("<|", StringComparison.Ordinal))
            {
                continue;
            }
            if (current is null || piece.StartsWith(' '))
            {
                Flush();
                current = new StringBuilder();
                start = token.Start;
                confidence = 0;
                tokens = 0;
            }
            current.Append(piece);
            end = token.End;
            confidence += token.Probability;
            tokens++;
        }
        Flush();
        return new TranscriptionSegment(segment.Start.TotalSeconds, segment.End.TotalSeconds, text, null,
            Score(segment.Probability), words);
    }

    internal static double? Score(double probability) =>
        double.IsFinite(probability) ? Math.Round(Math.Clamp(probability, 0, 1), 3) : null;

    /// <summary>A segment that is only a bracketed note, such as [BLANK_AUDIO] or (music), which whisper writes for silence and noise.</summary>
    [GeneratedRegex(@"^(\[[^\]]*\]|\([^)]*\)|\*[^*]*\*)$")]
    private static partial Regex NonSpeech();
}

/// <summary>
/// Decoded audio on scratch space, mapped into memory instead of read into it, so a four-hour recording's 900 MB of
/// samples are paged in from disk as whisper reaches them rather than held by the process.
/// </summary>
internal sealed unsafe class MappedSamples : MemoryManager<float>
{
    private readonly MemoryMappedFile? _file;
    private readonly MemoryMappedViewAccessor? _view;
    private readonly byte* _pointer;
    private readonly int _length;

    public MappedSamples(string path)
    {
        var bytes = new FileInfo(path).Length;
        if (bytes / sizeof(float) > int.MaxValue)
        {
            throw new WorkerException(422, "too_long", "The recording is too long to transcribe in one piece.");
        }
        _length = (int)(bytes / sizeof(float));
        if (_length == 0)
        {
            return;
        }
        _file = MemoryMappedFile.CreateFromFile(path, FileMode.Open, null, 0, MemoryMappedFileAccess.Read);
        _view = _file.CreateViewAccessor(0, bytes, MemoryMappedFileAccess.Read);
        byte* pointer = null;
        _view.SafeMemoryMappedViewHandle.AcquirePointer(ref pointer);
        _pointer = pointer + _view.PointerOffset;
    }

    public int Length => _length;

    public override Span<float> GetSpan() => _length == 0 ? [] : new Span<float>(_pointer, _length);

    public override MemoryHandle Pin(int elementIndex = 0) => new(_pointer + (elementIndex * sizeof(float)));

    public override void Unpin()
    {
    }

    protected override void Dispose(bool disposing)
    {
        if (_view is not null)
        {
            _view.SafeMemoryMappedViewHandle.ReleasePointer();
            _view.Dispose();
        }
        _file?.Dispose();
    }
}
