using System.ComponentModel.DataAnnotations;
using Avenvail.Plugins.Capabilities;
using Avenvail.Plugins.Connections;
using Avenvail.Plugins.Workflows;

namespace Avenvail.Plugins.Media;

public enum AudioFormat
{
    M4a,
    Mp3,
    Opus,
    Wav,
    Flac,
}

public sealed class ExtractAudioNode : NodeDescriptor<ExtractAudioNode.Settings>
{
    public sealed record Settings(
        [property: Setting("Format"), Summary,
            Choice(AudioFormat.M4a, "M4A (AAC)", Help = "Small, and plays almost everywhere."),
            Choice(AudioFormat.Mp3, "MP3", Help = "Plays on anything, even old players."),
            Choice(AudioFormat.Opus, "Opus", Help = "The smallest at the same quality, for newer players."),
            Choice(AudioFormat.Wav, "WAV", Help = "Uncompressed and lossless, so large."),
            Choice(AudioFormat.Flac, "FLAC", Help = "Lossless at about half the size of WAV.")] AudioFormat Format = AudioFormat.M4a,
        [property: Setting("Bitrate", Placeholder = "Keep the original's", Help = "Kilobits per second, for M4A, MP3 and Opus. Empty keeps sound already in the format as it is, and encodes other sound at 160 (M4A), 192 (MP3) or 128 (Opus)."),
            Range(ExtractAudioExecutor.MinKilobits, ExtractAudioExecutor.MaxKilobits)] int? Kilobits = null,
        [property: Setting("File", Help = "The run's file unless you choose another."), Bindable, Advanced, Group("inputs")] FileRef? Target = null,
        [property: Setting("Workflow content", Help = "Take the sound of content from an earlier step instead of a library file, such as a trimmed video."), Bindable, Accepts(ValueFormats.Video, ValueFormats.Audio), Group("inputs")] ContentRef? Content = null,
        [property: Setting("Keep all metadata", Help = "Keeps the tags the format can hold, such as an artist and album, or a phone's location. Otherwise the sound keeps only its creation time and title. A song's cover is kept either way."), Advanced] bool KeepAllMetadata = false,
        [property: Setting("Connection", Placeholder = "The first media worker", Help = "The media worker that extracts. Leave empty to use the first one that can."),
            Connection(MediaProcessing.CapabilityId, MediaProcessing.CapabilityVersion, Features = [MediaProcessing.Encode]), Advanced] ConnectionRef? Connection = null);

    public override string Id => "avenvail.media.extract-audio";
    public override int Version => 1;
    public override NodeKind Kind => NodeKind.Content;
    public override NodeCategory Category => NodeCategory.VideoAndAudio;
    public override bool ExternalProcessing => true;
    public override DataTransmitted DataTransmitted => DataTransmitted.FileContent;
    public override RetrySafety RetrySafety => RetrySafety.Safe;
    public override ResourceClass ResourceClass => ResourceClass.Io;
    public override bool LongRunning => true;
    public override TimeSpan Timeout => TimeSpan.FromHours(6);
    public override string Name => "Extract audio";
    public override string Description => "Takes the sound of a video or audio file as M4A, MP3, Opus, WAV or FLAC.";
    public override string Details =>
        "The sound is extracted on the media worker, from the main sound track. Sound already in the format chosen is copied as it is, unless it's over the bitrate. " +
        "Trims from earlier steps are applied in the same pass. A file with no sound fails.";
    public override IReadOnlyDictionary<string, IReadOnlyList<string>> SuggestedNext => AfterNext("avenvail.core.save-file", "avenvail.transcription.transcribe");
    public override string Icon => "i-lucide-music";
    public override IReadOnlyList<string> Aliases => ["Video to audio", "Video to MP3", "Convert audio", "Rip audio"];
    public override IReadOnlyList<string> Keywords => ["audio", "sound", "music", "extract", "mp3", "m4a", "aac", "opus", "wav", "flac", "convert", "ffmpeg"];

    public override ConfigurationSurface Surface => ConfigurationSurface.Expanded;
    public override bool AcceptsPendingEdits => true;

    public override IReadOnlyList<SettingGroup> Groups =>
    [
        new("inputs", "Which file?", EmptySummary: "The run's file"),
    ];

    public override IReadOnlyList<NodeOutput> Outputs =>
    [
        new("content", WorkflowType.Content, Description: "The sound, as an audio file.", Format: ValueFormats.Audio),
    ];
}

public sealed class ExtractAudioExecutor(IWorkflowMediaEncoding encoding, IWorkflowMediaEdits edits) : INodeExecutor<ExtractAudioNode.Settings>
{
    /// <summary>The bitrates every format takes, MP3's limit at the top.</summary>
    public const int MinKilobits = 16, MaxKilobits = 320;

    public async Task<NodeResult> ExecuteAsync(NodeContext<ExtractAudioNode.Settings> step, CancellationToken ct)
    {
        var s = step.Settings;
        var file = s.Content is null ? s.Target ?? step.Subject ?? throw new NodeException("target_missing", "This step has no file to take the sound of. Choose a file.") : null;
        var source = await edits.SourceAsync(s.Content, file, step.Content, ct);
        if (source.Edits.Audio is { Remove: true })
        {
            throw new NodeException("media_no_audio", "An earlier step removed the sound, so there's none to extract.");
        }
        if (source.Media?.Details is { HasAudio: false })
        {
            throw new NodeException("media_no_audio", $"{source.Name} has no sound.");
        }
        var recipe = Recipe(s, source.Edits);
        var result = await encoding.EncodeAsync(new StepEncodeRequest(step.OwnerId, step.RunId, step.StepId, s.Connection, source.File, source.Content, recipe,
            Name(source.Name, s.Format)), step.Content, ct);
        if (result.Content is null)
        {
            throw new NodeException("media_result_missing", "The media worker finished without the sound.", retryable: true);
        }
        var content = await step.Content.GetAsync(result.Content, ct);
        step.Log($"Extracted the sound as {Label(s.Format)}.");
        return NodeResult.Next(new { content });
    }

    /// <summary>
    /// The recipe for the sound alone, in the format's codec, with a trim waiting on the content folded in. Lossless formats
    /// take no bitrate; a bitrate from Modify audio is used when the step doesn't set one, within this step's own range,
    /// which every format can take.
    /// </summary>
    public static MediaEncodeRecipe Recipe(ExtractAudioNode.Settings s, MediaEdits edits)
    {
        var (container, codec, _) = Target(s.Format);
        var lossless = s.Format is AudioFormat.Wav or AudioFormat.Flac;
        var strip = edits.Metadata != MediaMetadataEdit.None;
        var kilobits = s.Kilobits ?? (edits.Audio?.Kilobits is { } inherited ? Math.Clamp(inherited, MinKilobits, MaxKilobits) : null);
        return new MediaEncodeRecipe("transform", long.MaxValue, container, null, new MediaAudioRecipe("encode", codec, lossless ? null : kilobits),
            edits.TrimRecipe(exact: false), StripLocation: strip, KeepMetadata: s.KeepAllMetadata && !strip, RemoveAllMetadata: edits.Metadata == MediaMetadataEdit.All);
    }

    /// <summary>The input's name with the format's extension, such as <c>clip.m4a</c>.</summary>
    public static string Name(string input, AudioFormat format)
    {
        var stem = Path.GetFileNameWithoutExtension(input);
        return $"{(stem.Length > 0 ? stem : "audio")}{Target(format).Extension}";
    }

    private static (string Container, string Codec, string Extension) Target(AudioFormat format) => format switch
    {
        AudioFormat.Mp3 => ("mp3", "mp3", ".mp3"),
        AudioFormat.Opus => ("ogg", "opus", ".opus"),
        AudioFormat.Wav => ("wav", "pcm", ".wav"),
        AudioFormat.Flac => ("flac", "flac", ".flac"),
        _ => ("mp4", "aac", ".m4a"),
    };

    private static string Label(AudioFormat format) => format == AudioFormat.M4a ? "M4A" : format.ToString().ToUpperInvariant();
}
