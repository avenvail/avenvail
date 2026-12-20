using System.ComponentModel.DataAnnotations;
using Avenvail.Plugins.Capabilities;
using Avenvail.Plugins.Connections;
using Avenvail.Plugins.Workflows;

namespace Avenvail.Plugins.Media;

public enum FramePosition
{
    Best,
    Time,
    Percentage,
}

public enum FrameFormat
{
    Jpeg,
    Png,
    Webp,
}

public sealed class ExtractVideoFrameNode : NodeDescriptor<ExtractVideoFrameNode.Settings>
{
    public sealed record Settings(
        [property: Setting("Frame"), Summary,
            Choice(FramePosition.Best, "A good frame near the start", Help = "A clear, typical frame a little way in, as for the video's thumbnail."),
            Choice(FramePosition.Time, "At a time"),
            Choice(FramePosition.Percentage, "Part way through")] FramePosition Position = FramePosition.Best,
        [property: Setting("Time", Unit = "seconds", Placeholder = "The first frame", Help = "From the start of the video, after any trim."), Bindable, VisibleWhen("position", FramePosition.Time)] TimeSpan? At = null,
        [property: Setting("Percentage", Placeholder = "50", Help = "How far through: 0 is the first frame and 100 the last."), Bindable, Range(0, 100), VisibleWhen("position", FramePosition.Percentage)] double? Percent = null,
        [property: Setting("Format"), Summary,
            Choice(FrameFormat.Jpeg, "JPEG", Help = "Small, and opens anywhere."),
            Choice(FrameFormat.Png, "PNG", Help = "Lossless, so larger."),
            Choice(FrameFormat.Webp, "WebP", Help = "Smaller than JPEG at the same quality.")] FrameFormat Format = FrameFormat.Jpeg,
        [property: Setting("Max side", Placeholder = "Full size", Help = "The longest side in pixels. Smaller frames keep their size."), Range(16, 16384)] int? MaxSide = null,
        [property: Setting("Video", Help = "The run's file unless you choose another."), Bindable, Advanced, Group("inputs")] FileRef? Target = null,
        [property: Setting("Workflow content", Help = "Take a frame of content from an earlier step instead of a library file, such as a trimmed video."), Bindable, Accepts(ValueFormats.Video), Group("inputs")] ContentRef? Content = null,
        [property: Setting("Connection", Placeholder = "The first media worker", Help = "The media worker that takes the frame. Leave empty to use the first one that can."),
            Connection(MediaProcessing.CapabilityId, MediaProcessing.CapabilityVersion, Features = [MediaProcessing.Encode]), Advanced] ConnectionRef? Connection = null);

    /// <summary>The latest time a frame can be asked for, as the media worker takes it.</summary>
    public static readonly TimeSpan LatestTime = TimeSpan.FromSeconds(1e7);

    public override IReadOnlyList<SettingProblem> Check(System.Text.Json.Nodes.JsonObject settings) =>
        settings["position"] is System.Text.Json.Nodes.JsonValue position && position.TryGetValue<string>(out var chosen)
            && string.Equals(chosen, "time", StringComparison.OrdinalIgnoreCase)
            && ConvertVideoNode.Duration(settings, "at") is { } at && (at < TimeSpan.Zero || at >= LatestTime)
            ? [new SettingProblem("at", "time_invalid", "Choose a time within the video.")]
            : [];

    public override string Id => "avenvail.media.extract-video-frame";
    public override int Version => 1;
    public override NodeKind Kind => NodeKind.Content;
    public override NodeCategory Category => NodeCategory.VideoAndAudio;
    public override bool ExternalProcessing => true;
    public override DataTransmitted DataTransmitted => DataTransmitted.FileContent;
    public override RetrySafety RetrySafety => RetrySafety.Safe;
    public override ResourceClass ResourceClass => ResourceClass.Io;
    public override bool LongRunning => true;
    public override TimeSpan Timeout => TimeSpan.FromHours(1);
    public override string Name => "Extract video frame";
    public override string Description => "Takes one frame of a video as a picture.";
    public override string Details => "The picture comes out upright, in standard range, and without metadata.";
    public override IReadOnlyDictionary<string, IReadOnlyList<string>> SuggestedNext => AfterNext("avenvail.core.save-file");
    public override string Icon => "i-lucide-image-down";
    public override IReadOnlyList<string> Aliases => ["Video screenshot", "Video thumbnail", "Video to image", "Grab frame"];
    public override IReadOnlyList<string> Keywords => ["video", "frame", "still", "screenshot", "thumbnail", "poster", "image", "jpeg", "png", "webp"];

    public override ConfigurationSurface Surface => ConfigurationSurface.Expanded;
    public override bool AcceptsPendingEdits => true;

    public override IReadOnlyList<SettingGroup> Groups =>
    [
        new("inputs", "Which video?", EmptySummary: "The run's file"),
    ];

    public override IReadOnlyList<NodeOutput> Outputs =>
    [
        new("content", WorkflowType.Content, Description: "The frame, as a picture.", Format: ValueFormats.Image),
    ];
}

public sealed class ExtractVideoFrameExecutor(IWorkflowMediaEncoding encoding, IWorkflowMediaEdits edits) : INodeExecutor<ExtractVideoFrameNode.Settings>
{
    public async Task<NodeResult> ExecuteAsync(NodeContext<ExtractVideoFrameNode.Settings> step, CancellationToken ct)
    {
        var s = step.Settings;
        var file = s.Content is null ? s.Target ?? step.Subject ?? throw new NodeException("target_missing", "This step has no video to take a frame of. Choose a file.") : null;
        var source = await edits.SourceAsync(s.Content, file, step.Content, ct);
        if (source.IsAudio)
        {
            throw new NodeException("input_invalid", $"{source.Name} is audio, not a video.");
        }
        if (s.Position == FramePosition.Time && s.At is { } late && (late < TimeSpan.Zero || late >= ExtractVideoFrameNode.LatestTime))
        {
            throw new NodeException("settings_invalid", "Choose a time within the video.");
        }
        if (s.Position == FramePosition.Time && s.At is { } at && source.Media?.Duration is { } length && at >= length)
        {
            throw new NodeException("media_frame_out_of_range", $"The frame at {MediaEdits.Time(at.TotalSeconds)} is past the end: the video is {MediaEdits.Time(length.TotalSeconds)} long.");
        }
        var recipe = Recipe(s, source.Edits);
        var result = await encoding.EncodeAsync(new StepEncodeRequest(step.OwnerId, step.RunId, step.StepId, s.Connection, source.File, source.Content, recipe,
            Name(source.Name, s.Format)), step.Content, ct);
        if (result.Content is null)
        {
            throw new NodeException("media_result_missing", "The media worker finished without the frame.", retryable: true);
        }
        var content = await step.Content.GetAsync(result.Content, ct);
        step.Log(result.Width is { } w && result.Height is { } h ? $"Took a {w}×{h} frame." : "Took a frame.");
        return NodeResult.Next(new { content });
    }

    /// <summary>
    /// The recipe for one frame. A trim waiting on the video sets the timeline the position is on; a resize waiting on it
    /// limits the frame's size along with Max side. Other edits don't change a still picture.
    /// </summary>
    public static MediaEncodeRecipe Recipe(ExtractVideoFrameNode.Settings s, MediaEdits edits)
    {
        var frame = s.Position switch
        {
            FramePosition.Time => new MediaFrameRecipe("time", Seconds: s.At?.TotalSeconds ?? 0),
            FramePosition.Percentage => new MediaFrameRecipe("percent", Percent: s.Percent ?? 50),
            _ => new MediaFrameRecipe(),
        };
        frame = frame with { MaxWidth = Min(s.MaxSide, edits.MaxWidth), MaxHeight = Min(s.MaxSide, edits.MaxHeight) };
        return new MediaEncodeRecipe("transform", long.MaxValue, Lower(s.Format), null, Trim: edits.TrimRecipe(exact: true), Frame: frame);
    }

    /// <summary>The video's name with the picture's extension, such as <c>clip.jpg</c>.</summary>
    public static string Name(string input, FrameFormat format)
    {
        var stem = Path.GetFileNameWithoutExtension(input);
        return $"{(stem.Length > 0 ? stem : "frame")}{format switch { FrameFormat.Png => ".png", FrameFormat.Webp => ".webp", _ => ".jpg" }}";
    }

    private static int? Min(int? a, int? b) => a is null ? b : b is null ? a : Math.Min(a.Value, b.Value);

    private static string Lower<T>(T value) where T : struct, Enum => value.ToString().ToLowerInvariant();
}
