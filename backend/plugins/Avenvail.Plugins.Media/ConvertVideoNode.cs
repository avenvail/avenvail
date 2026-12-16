using System.ComponentModel.DataAnnotations;
using Avenvail.Plugins.Capabilities;
using Avenvail.Plugins.Connections;
using Avenvail.Plugins.Workflows;

namespace Avenvail.Plugins.Media;

public enum VideoContainer
{
    Mp4,
    Mov,
    Mkv,
}

public sealed class ConvertVideoNode : NodeDescriptor<ConvertVideoNode.Settings>
{
    public sealed record Settings(
        [property: Setting("Format"), Summary,
            Choice(VideoContainer.Mp4, "MP4", Help = "Plays almost everywhere."),
            Choice(VideoContainer.Mov, "MOV", Help = "QuickTime, as Apple devices record."),
            Choice(VideoContainer.Mkv, "MKV", Help = "Matroska, which holds any sound track and subtitles.")] VideoContainer Format = VideoContainer.Mp4,
        [property: Setting("Quality", Help = "Used when the picture is encoded again."),
            Choice(VideoQuality.Smaller, "Smaller file", Help = "The smallest file that still looks good on a phone."),
            Choice(VideoQuality.Balanced, "Balanced", Help = "Hard to tell from the original at a much smaller size."),
            Choice(VideoQuality.Higher, "Higher quality", Help = "Closest to the original, with less saving.")] VideoQuality Quality = VideoQuality.Balanced,
        [property: Setting("Video", Help = "The run's file unless you choose another."), Bindable, Advanced, Group("inputs")] FileRef? Target = null,
        [property: Setting("Workflow content", Help = "Convert content from an earlier step instead of a library file, such as a trimmed video."), Bindable, Accepts(ValueFormats.Video), Group("inputs")] ContentRef? Content = null,
        [property: Setting("Always encode the picture", Help = "Otherwise an H.264 picture that no edit changes is copied as it is, which is quicker and loses nothing."), Advanced] bool EncodeAlways = false,
        [property: Setting("Quality level (CRF)", Placeholder = "From the quality", Help = "Lower is better and larger: about 18 looks like the original, 28 is small. Overrides Quality."), Range(0, 51), Advanced] int? Crf = null,
        [property: Setting("Encoding speed", Help = "Slower encodes make smaller files at the same quality."), Advanced] EncodeSpeed Speed = EncodeSpeed.Medium,
        [property: Setting("Keep every sound track", Help = "Otherwise only the main sound track is kept, as most players play only that one."), Advanced] bool KeepAllSoundTracks = false,
        [property: Setting("Keep all metadata", Help = "Keeps the tags the format can hold, such as a phone's make, model and location. Otherwise the new file keeps only its creation time and title. A Remove media metadata step before this one wins."), Advanced] bool KeepAllMetadata = false,
        [property: Setting("Connection", Placeholder = "The first media worker", Help = "The media worker that converts. Leave empty to use the first one that can."),
            Connection(MediaProcessing.CapabilityId, MediaProcessing.CapabilityVersion, Features = [MediaProcessing.Encode]), Advanced] ConnectionRef? Connection = null);

    public override string Id => "avenvail.media.convert-video";
    public override int Version => 1;
    public override NodeKind Kind => NodeKind.Content;
    public override NodeCategory Category => NodeCategory.VideoAndAudio;
    public override bool ExternalProcessing => true;
    public override DataTransmitted DataTransmitted => DataTransmitted.FileContent;
    public override RetrySafety RetrySafety => RetrySafety.Safe;
    public override ResourceClass ResourceClass => ResourceClass.Io;
    public override bool LongRunning => true;
    public override TimeSpan Timeout => TimeSpan.FromHours(6);
    public override string Name => "Convert video";
    public override string Description => "Changes a video to MP4, MOV or MKV with an H.264 picture.";
    public override string Details =>
        "The video is converted on the media worker, and always comes out in the format chosen. An H.264 picture that no edit changes is copied as it is; " +
        "any other picture is encoded as H.264 at the quality chosen. Sound is copied where the format holds it, otherwise it's AAC, or lossless where it was lossless. " +
        "Edits from earlier steps, such as Trim video or Resize video, are applied in the same pass.";
    public override IReadOnlyDictionary<string, IReadOnlyList<string>> SuggestedNext => AfterNext("avenvail.core.save-file");
    public override string Icon => "i-lucide-arrow-right-left";
    public override IReadOnlyList<string> Aliases => ["Change video format", "Remux video", "MOV to MP4", "MKV to MP4"];
    public override IReadOnlyList<string> Keywords => ["video", "convert", "format", "mp4", "mov", "mkv", "h264", "ffmpeg", "remux"];

    public override bool AcceptsPendingEdits => true;

    public override IReadOnlyList<SettingGroup> Groups =>
    [
        new("inputs", "Which video?", EmptySummary: "The run's file"),
    ];

    public override IReadOnlyList<NodeOutput> Outputs =>
    [
        new("content", WorkflowType.Content, Description: "The converted video.", Format: ValueFormats.Video),
    ];
}

public sealed class ConvertVideoExecutor(IWorkflowMediaEncoding encoding, IWorkflowMediaEdits edits) : INodeExecutor<ConvertVideoNode.Settings>
{
    public async Task<NodeResult> ExecuteAsync(NodeContext<ConvertVideoNode.Settings> step, CancellationToken ct)
    {
        var s = step.Settings;
        var file = s.Content is null ? s.Target ?? step.Subject ?? throw new NodeException("target_missing", "This step has no video to convert. Choose a file.") : null;
        var source = await edits.SourceAsync(s.Content, file, step.Content, ct);
        if (source.IsAudio)
        {
            throw new NodeException("input_invalid", $"{source.Name} is audio, not a video.");
        }
        var recipe = Recipe(s, source.Edits);
        var result = await encoding.EncodeAsync(new StepEncodeRequest(step.OwnerId, step.RunId, step.StepId, s.Connection, source.File, source.Content, recipe), step.Content, ct);
        if (result.Content is null)
        {
            throw new NodeException("media_result_missing", "The media worker finished without a converted video.", retryable: true);
        }
        var content = await step.Content.GetAsync(result.Content, ct);
        step.Log($"Converted to {s.Format.ToString().ToUpperInvariant()}. {CompressVideoExecutor.Summary(result.InputBytes, result.OutputBytes, result.RequiredEdits)}");
        return NodeResult.Next(new { content });
    }

    /// <summary>
    /// The recipe the settings ask for, with the edits waiting on the video folded in. The result is always wanted, in the
    /// format chosen; the worker copies an H.264 picture nothing changes unless the step always encodes.
    /// </summary>
    public static MediaEncodeRecipe Recipe(ConvertVideoNode.Settings s, MediaEdits edits)
    {
        var video = new MediaVideoRecipe("h264", Lower(s.Quality), s.Crf, Lower(s.Speed), edits.MaxWidth, edits.MaxHeight, edits.Enlarge, edits.MaxFrameRate,
            CopyWhenSame: !s.EncodeAlways);
        var strip = edits.Metadata != MediaMetadataEdit.None;
        var audio = (edits.AudioRecipe() ?? new MediaAudioRecipe()) with { AllTracks = s.KeepAllSoundTracks };
        return new MediaEncodeRecipe("transform", long.MaxValue, Lower(s.Format), video, audio, edits.TrimRecipe(exact: false),
            StripLocation: strip, KeepMetadata: s.KeepAllMetadata && !strip, RemoveAllMetadata: edits.Metadata == MediaMetadataEdit.All);
    }

    private static string Lower<T>(T value) where T : struct, Enum => value.ToString().ToLowerInvariant();
}
