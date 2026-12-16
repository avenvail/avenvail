using System.Xml;
using Avenvail.Plugins.Workflows;

namespace Avenvail.Plugins.Media;

public sealed class ReadMediaMetadataNode : NodeDescriptor<ReadMediaMetadataNode.Settings>
{
    public static readonly TimeSpan PollInterval = TimeSpan.FromSeconds(30);

    public sealed record Settings(
        [property: Setting("File", Help = "The run's file unless you choose another."), Bindable, Advanced] FileRef? Target = null,
        [property: Setting("Wait for processing", Help = "While the file is still being processed, wait for its details instead of going on without them.")] bool Wait = true);

    public override string Id => "avenvail.media.read-metadata";
    public override int Version => 1;
    public override NodeKind Kind => NodeKind.Transform;
    public override NodeCategory Category => NodeCategory.VideoAndAudio;
    public override string Name => "Read media metadata";
    public override string Description => "Reads a video or audio file's duration, resolution and codecs, so later steps can branch on them.";
    public override IReadOnlyDictionary<string, IReadOnlyList<string>> SuggestedNext => AfterNext("avenvail.core.condition", "avenvail.core.switch");
    public override string Icon => "i-lucide-clapperboard";
    public override IReadOnlyList<string> Aliases => ["Media details", "Video details", "Get duration"];
    public override IReadOnlyList<string> Keywords => ["video", "audio", "duration", "length", "resolution", "codec", "frame rate", "fps", "bitrate", "ffprobe", "metadata"];

    public override IReadOnlyList<NodeOutput> Outputs =>
    [
        new("found", WorkflowType.Boolean, Label: "Has details", Description: "Whether processing read details from the file. False for files that aren't video or audio, or when there's no media connection."),
        new("duration", WorkflowType.Duration, Description: "How long it plays.", MayBeEmpty: true, Example: "PT1M32.5S"),
        new("seconds", WorkflowType.Number, Label: "Duration in seconds", MayBeEmpty: true, Example: "92.5"),
        new("width", WorkflowType.Number, Description: "Displayed width in pixels, after rotation.", MayBeEmpty: true, Example: "1920"),
        new("height", WorkflowType.Number, Description: "Displayed height in pixels, after rotation.", MayBeEmpty: true, Example: "1080"),
        new("orientation", WorkflowType.String, Description: "landscape, portrait or square.", MayBeEmpty: true, Example: "portrait"),
        new("hasVideo", WorkflowType.Boolean, Label: "Has video", Description: "False for audio, including songs with cover art."),
        new("hasAudio", WorkflowType.Boolean, Label: "Has audio"),
        new("format", WorkflowType.String, Label: "Container", MayBeEmpty: true, Example: "mov"),
        new("videoCodec", WorkflowType.String, Label: "Video codec", MayBeEmpty: true, Example: "h264"),
        new("audioCodec", WorkflowType.String, Label: "Audio codec", MayBeEmpty: true, Example: "aac"),
        new("frameRate", WorkflowType.Number, Label: "Frame rate", Description: "Frames per second.", MayBeEmpty: true, Example: "29.97"),
        new("bitrate", WorkflowType.Number, Description: "Bits per second over the whole file.", MayBeEmpty: true, Example: "8000000"),
        new("rotation", WorkflowType.Number, Description: "Clockwise degrees a player turns the picture: 0, 90, 180 or 270.", MayBeEmpty: true),
        new("audioChannels", WorkflowType.Number, Label: "Audio channels", MayBeEmpty: true, Example: "2"),
        new("sampleRate", WorkflowType.Number, Label: "Sample rate", Description: "Audio samples per second.", MayBeEmpty: true, Example: "48000"),
    ];
}

public sealed class ReadMediaMetadataExecutor : INodeExecutor<ReadMediaMetadataNode.Settings>
{
    public async Task<NodeResult> ExecuteAsync(NodeContext<ReadMediaMetadataNode.Settings> step, CancellationToken ct)
    {
        var target = step.Settings.Target ?? step.Subject ?? throw new NodeException("target_missing", "This step has no file to read. Choose a file.");
        var media = await step.Files.GetMediaAsync(target, ct);
        var found = media.Duration is not null || media.Details is not null;
        if (!found && media.Processing && step.Settings.Wait)
        {
            throw new RetryLaterException("media_processing", "The file is still being processed.", DateTime.UtcNow + ReadMediaMetadataNode.PollInterval);
        }
        step.Log(found ? "Read the file's media details." : media.Processing ? "The file is still being processed; going on without its details." : "The file has no media details.");
        return NodeResult.Next(Outputs(media));
    }

    internal static object Outputs(FileMedia media)
    {
        var d = media.Details;
        var hasVideo = d?.VideoCodec is not null;
        int? width = hasVideo ? media.Width : null;
        int? height = hasVideo ? media.Height : null;
        return new
        {
            found = media.Duration is not null || d is not null,
            duration = media.Duration is { } duration ? XmlConvert.ToString(duration) : null,
            seconds = media.Duration?.TotalSeconds,
            width,
            height,
            orientation = (width, height) switch
            {
                ({ } w, { } h) when w > h => "landscape",
                ({ } w, { } h) when w < h => "portrait",
                ({ }, { }) => "square",
                _ => null,
            },
            hasVideo,
            hasAudio = d?.HasAudio ?? d?.AudioCodec is not null,
            format = d?.Format,
            videoCodec = d?.VideoCodec,
            audioCodec = d?.AudioCodec,
            frameRate = d?.FrameRate,
            bitrate = d?.Bitrate,
            rotation = d?.Rotation,
            audioChannels = d?.AudioChannels,
            sampleRate = d?.SampleRate,
        };
    }
}
