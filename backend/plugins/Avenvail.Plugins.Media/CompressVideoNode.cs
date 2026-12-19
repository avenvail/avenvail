using System.ComponentModel.DataAnnotations;
using System.Globalization;
using Avenvail.Plugins.Capabilities;
using Avenvail.Plugins.Connections;
using Avenvail.Plugins.Workflows;

namespace Avenvail.Plugins.Media;

public enum VideoQuality
{
    Smaller,
    Balanced,
    Higher,
}

public enum EncodeSpeed
{
    Faster,
    Fast,
    Medium,
    Slow,
    Slower,
}

public sealed class CompressVideoNode : NodeDescriptor<CompressVideoNode.Settings>
{
    /// <summary>The CRF setting's help, which every codec's step shares.</summary>
    public const string CrfHelp = "Lower is better and larger. Overrides Quality. Each codec has its own scale: H.264 and H.265 go up to 51, where about 18 looks like the original; AV1 and VP9 go up to 63.";

    public sealed record Settings(
        [property: Setting("Quality"), Summary,
            Choice(VideoQuality.Smaller, "Smaller file", Help = "The smallest file that still looks good on a phone."),
            Choice(VideoQuality.Balanced, "Balanced", Help = "Hard to tell from the original at a much smaller size."),
            Choice(VideoQuality.Higher, "Higher quality", Help = "Closest to the original, with less saving.")] VideoQuality Quality = VideoQuality.Balanced,
        [property: Setting("Codec", Help = "H.265 and AV1 make much smaller files at the same quality and keep HDR, but take longer to encode."),
            Choice(VideoCodec.H264, "H.264", Help = "Plays on every device."),
            Choice(VideoCodec.H265, "H.265 (HEVC)", Help = "About a third smaller than H.264. Plays on phones, Macs and most TVs."),
            Choice(VideoCodec.Av1, "AV1", Help = "About half the size of H.264. Plays in browsers and on newer devices.")] VideoCodec Codec = VideoCodec.H264,
        [property: Setting("Video", Help = "The run's file unless you choose another."), Bindable, Advanced, Group("inputs")] FileRef? Target = null,
        [property: Setting("Workflow content", Help = "Compress content from an earlier step instead of a library file, such as a trimmed video."), Bindable, Accepts(ValueFormats.Video), Group("inputs")] ContentRef? Content = null,
        [property: Setting("Quality level (CRF)", Placeholder = "From the quality", Help = CrfHelp), Range(0, 63), Advanced] int? Crf = null,
        [property: Setting("Encoding speed", Help = "Slower encodes make smaller files at the same quality."), Advanced] EncodeSpeed Speed = EncodeSpeed.Medium,
        [property: Setting("Keep all metadata", Help = "Keeps the tags MP4 can hold, such as a phone's make, model and location. Otherwise a new file keeps only its creation time and title. A Remove media metadata step before this one wins."), Advanced] bool KeepAllMetadata = false,
        [property: Setting("Connection", Placeholder = "The first media worker", Help = "The media worker that encodes. Leave empty to use the first one that can."),
            Connection(MediaProcessing.CapabilityId, MediaProcessing.CapabilityVersion, Features = [MediaProcessing.Encode]), Advanced] ConnectionRef? Connection = null);

    public override string Id => "avenvail.media.compress-video";
    public override int Version => 1;
    public override NodeKind Kind => NodeKind.Content;
    public override NodeCategory Category => NodeCategory.VideoAndAudio;
    public override bool ExternalProcessing => true;
    public override DataTransmitted DataTransmitted => DataTransmitted.FileContent;
    public override RetrySafety RetrySafety => RetrySafety.Safe;
    public override ResourceClass ResourceClass => ResourceClass.Io;
    public override bool LongRunning => true;
    public override TimeSpan Timeout => TimeSpan.FromHours(6);
    public override string Name => "Compress video";
    public override string Description => "Makes a video smaller by converting it to MP4 with H.264, H.265 or AV1.";
    public override string Details =>
        "The video is encoded on the media worker. Edits from earlier steps, such as Trim video or Resize video, are applied in the same encode. " +
        "When compressing doesn't make it smaller and no edit changes anything, the original is kept as it is, metadata included.";
    public override IReadOnlyDictionary<string, IReadOnlyList<string>> SuggestedNext => AfterNext("avenvail.core.save-file");
    public override string Icon => "i-lucide-file-video";
    public override IReadOnlyList<string> Aliases => ["Shrink video", "Reduce video size", "Transcode video"];
    public override IReadOnlyList<string> Keywords => ["video", "compress", "smaller", "size", "mp4", "h264", "h265", "hevc", "av1", "ffmpeg", "phone"];

    public override ConfigurationSurface Surface => ConfigurationSurface.Expanded;
    public override bool AcceptsPendingEdits => true;

    public override IReadOnlyList<SettingGroup> Groups =>
    [
        new("inputs", "Which video?", EmptySummary: "The run's file"),
    ];

    public override IReadOnlyList<NodeOutput> Outputs =>
    [
        new("content", WorkflowType.Content, Description: "The compressed video, or the original when it was kept.", Format: ValueFormats.Video),
        new("skipped", WorkflowType.Boolean, Label: "Kept the original", Description: "True when the original was kept because compressing didn't make it smaller and no edit changed anything."),
        new("skipReason", WorkflowType.String, Label: "Why it was kept", Description: "Why the original was kept. Empty when the video was compressed.", MayBeEmpty: true,
            Example: "Compressing didn't make it smaller."),
    ];

    public override IReadOnlyList<SettingProblem> Check(System.Text.Json.Nodes.JsonObject settings)
    {
        var codec = ConvertVideoNode.Enum(settings, "codec", VideoCodec.H264);
        if (codec == VideoCodec.Vp9)
        {
            return [new SettingProblem("codec", "codec_unsupported", "Compress video makes H.264, H.265 or AV1. Use Convert video for VP9.")];
        }
        return CompressVideoExecutor.CrfProblem(codec, ConvertVideoNode.Int(settings, "crf")) is { } problem ? [problem] : [];
    }
}

public sealed class CompressVideoExecutor(IWorkflowMediaEncoding encoding, IWorkflowMediaEdits edits) : INodeExecutor<CompressVideoNode.Settings>
{
    public async Task<NodeResult> ExecuteAsync(NodeContext<CompressVideoNode.Settings> step, CancellationToken ct)
    {
        var s = step.Settings;
        var file = s.Content is null ? s.Target ?? step.Subject ?? throw new NodeException("target_missing", "This step has no video to compress. Choose a file.") : null;
        var source = await edits.SourceAsync(s.Content, file, step.Content, ct);
        if (source.IsAudio)
        {
            throw new NodeException("input_invalid", $"{source.Name} is audio, not a video.");
        }
        if (s.Codec == VideoCodec.Vp9 || CrfProblem(s.Codec, s.Crf) is not null)
        {
            throw new NodeException("settings_invalid", s.Codec == VideoCodec.Vp9 ? "Compress video makes H.264, H.265 or AV1." : CrfProblem(s.Codec, s.Crf)!.Message);
        }
        var recipe = Recipe(s, source.Edits);
        var result = await encoding.EncodeAsync(new StepEncodeRequest(step.OwnerId, step.RunId, step.StepId, s.Connection, source.File, source.Content, recipe, null), step.Content, ct);
        if (result.Skipped)
        {
            var original = source.Content is { } c ? await step.Content.GetAsync(c, ct) : await step.Content.LoadAsync(source.File!, ct);
            var reason = SkipReason(result.SkipReason);
            step.Log($"{reason} The original was kept as it is.");
            return NodeResult.Next(new { content = original, skipped = true, skipReason = reason });
        }
        var content = await step.Content.GetAsync(result.Content!, ct);
        step.Log(Summary(result.InputBytes, result.OutputBytes, result.RequiredEdits));
        return NodeResult.Next(new { content, skipped = false, skipReason = (string?)null });
    }

    /// <summary>
    /// The recipe the settings ask for, with the edits waiting on the video folded in. Compressing aims for a smaller file; the
    /// worker keeps any edit the original doesn't already meet, and removing metadata always makes a new file.
    /// </summary>
    public static MediaEncodeRecipe Recipe(CompressVideoNode.Settings s, MediaEdits edits)
    {
        var video = new MediaVideoRecipe(ConvertVideoExecutor.RecipeCodec(s.Codec), Lower(s.Quality), s.Crf, Lower(s.Speed), edits.MaxWidth, edits.MaxHeight, edits.Enlarge, edits.MaxFrameRate);
        var strip = edits.Metadata != MediaMetadataEdit.None;
        return new MediaEncodeRecipe(strip ? "transform" : "smaller", long.MaxValue, "mp4", video, edits.AudioRecipe(), edits.TrimRecipe(exact: true),
            StripLocation: strip, KeepMetadata: s.KeepAllMetadata && !strip, RemoveAllMetadata: edits.Metadata == MediaMetadataEdit.All);
    }

    /// <summary>A quality level past the codec's scale: H.264 and H.265 stop at 51.</summary>
    public static SettingProblem? CrfProblem(VideoCodec codec, int? crf) =>
        crf > 51 && codec is VideoCodec.H264 or VideoCodec.H265
            ? new SettingProblem("crf", "crf_out_of_range", $"{ConvertVideoExecutor.CodecName(codec)} quality levels go from 0 to 51.")
            : null;

    /// <summary>What the encode did to the size, in the right direction: a required edit can make the file larger.</summary>
    public static string Summary(long inputBytes, long? outputBytes, IReadOnlyList<string> edits)
    {
        if (inputBytes <= 0 || outputBytes is not { } output)
        {
            return "Compressed the video.";
        }
        var change = (double)output / inputBytes - 1;
        var percent = Math.Round(Math.Abs(change) * 100);
        var direction = percent == 0 ? "about the same size" : string.Create(CultureInfo.InvariantCulture, $"{percent}% {(change < 0 ? "smaller" : "larger")}");
        return $"Encoded {Size(inputBytes)} to {Size(output)} ({direction}){Edits(edits)}.";
    }

    public static string SkipReason(string? code) => code switch
    {
        "over_limit" => "Compressing made it larger than this run can hold, and no edit changed anything.",
        _ => "Compressing didn't make it smaller.",
    };

    private static string Lower<T>(T value) where T : struct, Enum => value.ToString().ToLowerInvariant();

    private static string Edits(IReadOnlyList<string> edits) => edits.Count == 0 ? "" : $", applying {string.Join(", ", edits)}";

    private static string Size(long bytes) => bytes switch
    {
        >= 1L << 30 => string.Create(CultureInfo.InvariantCulture, $"{bytes / (double)(1L << 30):0.##} GiB"),
        >= 1L << 20 => string.Create(CultureInfo.InvariantCulture, $"{bytes / (double)(1L << 20):0.#} MiB"),
        _ => string.Create(CultureInfo.InvariantCulture, $"{bytes / 1024.0:0.#} KiB"),
    };
}
