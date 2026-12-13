using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Avenvail.Plugins.Capabilities;

namespace Avenvail.Api.Transcription;

/// <summary>
/// The canonical transcript, stored as JSON (schema 1). <see cref="Text"/> is always present: with timed segments it is
/// derived from them, so edits flow into it; without segments it is the engine's plain text.
/// </summary>
public sealed record TranscriptDocument
{
    public const int CurrentSchema = 1;

    public int Schema { get; init; } = CurrentSchema;
    public string? Engine { get; init; }
    public string? Model { get; init; }
    public string? Connection { get; init; }
    public Guid? SourceBlobId { get; init; }
    public DateTime CreatedAt { get; init; } = DateTime.UtcNow;
    public string? Language { get; init; }
    public double? LanguageProbability { get; init; }
    public string? OutputLanguage { get; init; }
    public double? Duration { get; init; }
    public double? Confidence { get; init; }
    public string Text { get; init; } = "";
    public IReadOnlyList<TranscriptSegment> Segments { get; init; } = [];

    [JsonIgnore]
    public bool HasTimings => Segments.Count > 0;

    [JsonIgnore]
    public bool NoSpeech => string.IsNullOrWhiteSpace(Text);

    public static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.Never,
    };

    public static TranscriptDocument From(TranscriptionResult result, string? connectionName, Guid? sourceBlobId)
    {
        var segments = result.Segments
            .Select((s, i) => new TranscriptSegment(i, Clean(s.Start), Math.Max(Clean(s.Start), Clean(s.End)), s.Text.Trim(), s.Speaker, s.Confidence,
                s.Words?.Select(w => new TranscriptWord(Clean(w.Start), Math.Max(Clean(w.Start), Clean(w.End)), w.Text, w.Confidence)).ToList()))
            .ToList();
        var document = new TranscriptDocument
        {
            Engine = result.Engine,
            Model = result.Model,
            Connection = connectionName,
            SourceBlobId = sourceBlobId,
            Language = result.Language,
            LanguageProbability = result.LanguageProbability,
            OutputLanguage = result.OutputLanguage,
            Duration = result.Duration,
            Confidence = result.Confidence,
            Segments = segments,
        };
        return document with { Text = segments.Count > 0 ? TextOf(segments) : result.Text.Trim() };
    }

    public byte[] ToBytes() => JsonSerializer.SerializeToUtf8Bytes(this, Json);

    public static TranscriptDocument Parse(ReadOnlySpan<byte> json) => Validated(JsonSerializer.Deserialize<TranscriptDocument>(json, Json));

    public static async Task<TranscriptDocument> ParseAsync(Stream json, CancellationToken ct) =>
        Validated(await JsonSerializer.DeserializeAsync<TranscriptDocument>(json, Json, ct));

    private static TranscriptDocument Validated(TranscriptDocument? document)
    {
        if (document is null)
        {
            throw new JsonException("The transcript is empty.");
        }
        if (document.Schema != CurrentSchema)
        {
            throw new JsonException($"Transcript schema {document.Schema} isn't supported.");
        }
        if (document.Text is null)
        {
            throw new JsonException("The transcript has no text.");
        }
        if (document.Segments is null || document.Segments.Any(s => s is null || s.Text is null || (s.Words is { } words && words.Any(w => w is null || w.Text is null))))
        {
            throw new JsonException("The transcript has a missing segment or word.");
        }
        return document;
    }

    /// <summary>Plain paragraphs for search and reading: a new paragraph at a pause of two seconds or more, a new speaker, or after about 600 characters.</summary>
    public static string TextOf(IReadOnlyList<TranscriptSegment> segments)
    {
        var text = new StringBuilder();
        var paragraph = 0;
        TranscriptSegment? previous = null;
        foreach (var segment in segments)
        {
            if (segment.Text.Length == 0)
            {
                continue;
            }
            if (previous is not null)
            {
                var pause = segment.Start - previous.End >= 2;
                var speaker = segment.Speaker != previous.Speaker;
                if (pause || speaker || paragraph >= 600)
                {
                    text.Append("\n\n");
                    paragraph = 0;
                }
                else
                {
                    text.Append(' ');
                }
            }
            text.Append(segment.Text);
            paragraph += segment.Text.Length;
            previous = segment;
        }
        return text.ToString();
    }

    private static double Clean(double seconds) => double.IsFinite(seconds) && seconds > 0 ? seconds : 0;
}

/// <param name="Edited">A person corrected the text; its word timings and confidence were dropped then.</param>
public sealed record TranscriptSegment(int Id, double Start, double End, string Text, string? Speaker = null, double? Confidence = null, IReadOnlyList<TranscriptWord>? Words = null, bool Edited = false);

public sealed record TranscriptWord(double Start, double End, string Text, double? Confidence = null);

/// <summary>Subtitles built from a transcript's segments. Cue text is plain text: anything a player could read as markup is escaped.</summary>
public static class Subtitles
{
    public static string WebVtt(TranscriptDocument document)
    {
        var vtt = new StringBuilder("WEBVTT\n");
        foreach (var segment in Cues(document))
        {
            vtt.Append('\n').Append(VttTime(segment.Start)).Append(" --> ").Append(VttTime(segment.End)).Append('\n');
            var text = Escape(OneBlock(segment.Text));
            vtt.Append(Speaker(segment) is { } speaker ? $"<v {Escape(speaker)}>{text}" : text).Append('\n');
        }
        return vtt.ToString();
    }

    public static string Srt(TranscriptDocument document)
    {
        var srt = new StringBuilder();
        var index = 1;
        foreach (var segment in Cues(document))
        {
            if (index > 1)
            {
                srt.Append('\n');
            }
            srt.Append(index++).Append('\n').Append(SrtTime(segment.Start)).Append(" --> ").Append(SrtTime(segment.End)).Append('\n');
            var text = SrtSafe(OneBlock(segment.Text));
            srt.Append(Speaker(segment) is { } speaker ? $"{SrtSafe(speaker)}: {text}" : text).Append('\n');
        }
        return srt.ToString();
    }

    private static IEnumerable<TranscriptSegment> Cues(TranscriptDocument document) =>
        document.Segments.Where(s => !string.IsNullOrWhiteSpace(s.Text)).OrderBy(s => s.Start).ThenBy(s => s.Id);

    private static string? Speaker(TranscriptSegment segment) => segment.Speaker is { } speaker && OneLine(speaker) is { Length: > 0 } line ? line : null;

    private static string SrtSafe(string text) =>
        text.Replace("-->", "\u2192", StringComparison.Ordinal).Replace("<", "‹", StringComparison.Ordinal).Replace(">", "›", StringComparison.Ordinal);

    private static string Escape(string text) => text.Replace("&", "&amp;", StringComparison.Ordinal).Replace("<", "&lt;", StringComparison.Ordinal).Replace(">", "&gt;", StringComparison.Ordinal);

    /// <summary>A blank line would end the cue early, so text keeps single line breaks only.</summary>
    private static string OneBlock(string text) =>
        string.Join('\n', text.Replace("\r", "", StringComparison.Ordinal).Split('\n').Select(l => l.Trim()).Where(l => l.Length > 0));

    private static string OneLine(string text) => string.Join(' ', text.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries));

    /// <summary>Just under 100 hours, the longest time the two-digit hours of a cue can show.</summary>
    private const double MaxSeconds = 359_999.999;

    private static string VttTime(double seconds) => Time(seconds, '.');

    private static string SrtTime(double seconds) => Time(seconds, ',');

    private static string Time(double seconds, char separator)
    {
        var ms = (long)Math.Round(Math.Clamp(double.IsFinite(seconds) ? seconds : 0, 0, MaxSeconds) * 1000, MidpointRounding.AwayFromZero);
        var hours = ms / 3_600_000;
        var minutes = ms / 60_000 % 60;
        var secs = ms / 1000 % 60;
        var millis = ms % 1000;
        return string.Create(CultureInfo.InvariantCulture, $"{hours:00}:{minutes:00}:{secs:00}{separator}{millis:000}");
    }
}
