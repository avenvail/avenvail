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

public enum VideoAudio
{
    Keep,
    Encode,
    Remove,
}

public enum VideoMetadata
{
    Basic,
    Remove,
    Keep,
}

public sealed class CompressVideoNode : NodeDescriptor<CompressVideoNode.Settings>
{
    public sealed record Settings(
        [property: Setting("Quality"), Summary,
            Choice(VideoQuality.Smaller, "Smaller file", Help = "The smallest file that still looks good on a phone."),
            Choice(VideoQuality.Balanced, "Balanced", Help = "Hard to tell from the original at a much smaller size."),
            Choice(VideoQuality.Higher, "Higher quality", Help = "Closest to the original, with less saving.")] VideoQuality Quality = VideoQuality.Balanced,
        [property: Setting("Video", Help = "The run's file unless you choose another."), Bindable, Advanced, Group("inputs")] FileRef? Target = null,
        [property: Setting("Workflow content", Help = "Compress content from an earlier step instead of a library file."), Bindable, Group("inputs")] ContentRef? Content = null,
        [property: Setting("Start", Unit = "seconds", Placeholder = "The beginning", Help = "Keep the video from this point."), Bindable, Group("trim")] TimeSpan? Start = null,
        [property: Setting("End", Unit = "seconds", Placeholder = "The end", Help = "Keep the video up to this point."), Bindable, Group("trim")] TimeSpan? End = null,
        [property: Setting("Length", Unit = "seconds", Placeholder = "To the end", Help = "Keep this much from the start, instead of an end."), Bindable, Group("trim")] TimeSpan? Length = null,
        [property: Setting("Max width", Placeholder = "Keep the width", Help = "Of the picture as it's shown, after turning it upright."), Bindable, Range(16, 16384), Group("size")] int? MaxWidth = null,
        [property: Setting("Max height", Placeholder = "Keep the height"), Bindable, Range(16, 16384), Group("size")] int? MaxHeight = null,
        [property: Setting("Max frame rate", Placeholder = "Keep the frame rate", Help = "Frames per second, such as 30. Videos at a lower rate keep theirs."), Bindable, Range(1, 240), Group("size")] double? MaxFrameRate = null,
        [property: Setting("Sound"), Group("audio"),
            Choice(VideoAudio.Keep, "Keep it", Help = "The default sound track, copied as it is when the format allows. Other tracks, such as other languages or commentary, are left out."),
            Choice(VideoAudio.Encode, "Re-encode", Help = "AAC at the bitrate below."),
            Choice(VideoAudio.Remove, "Remove it")] VideoAudio Audio = VideoAudio.Keep,
        [property: Setting("Audio bitrate", Placeholder = "160 kbit/s", Help = "Kilobits per second."), Range(16, 512), Group("audio"), VisibleWhen("audio", VideoAudio.Encode)] int? AudioKilobits = null,
        [property: Setting("Metadata"), Group("metadata"),
            Choice(VideoMetadata.Basic, "Creation time and title", Help = "A new file keeps only these. When the original is kept, it stays as it is, location included."),
            Choice(VideoMetadata.Remove, "Always remove location and device tags", Help = "Always makes a new file without them, even when compressing doesn't make it smaller."),
            Choice(VideoMetadata.Keep, "Keep all tags", Help = "Keeps the tags MP4 can hold, such as a phone's make, model and location.")] VideoMetadata Metadata = VideoMetadata.Basic,
        [property: Setting("Quality level (CRF)", Placeholder = "From the quality", Help = "Lower is better and larger: about 18 looks like the original, 28 is small. Overrides Quality."), Range(0, 51), Advanced] int? Crf = null,
        [property: Setting("Encoding speed", Help = "Slower encodes make smaller files at the same quality."), Advanced] EncodeSpeed Speed = EncodeSpeed.Medium,
        [property: Setting("Connection", Placeholder = "The first media worker", Help = "The media worker that encodes. Leave empty to use the first one that can."),
            Connection(MediaProcessing.CapabilityId, MediaProcessing.CapabilityVersion, Features = [MediaProcessing.Encode]), Advanced] ConnectionRef? Connection = null);

    public override string Id => "avenvail.media.compress-video";
    public override int Version => 1;
    public override NodeKind Kind => NodeKind.Content;
    public override NodeCategory Category => NodeCategory.Content;
    public override bool ExternalProcessing => true;
    public override DataTransmitted DataTransmitted => DataTransmitted.FileContent;
    public override RetrySafety RetrySafety => RetrySafety.Safe;
    public override ResourceClass ResourceClass => ResourceClass.Io;
    public override bool LongRunning => true;
    public override ConfigurationSurface Surface => ConfigurationSurface.Expanded;
    public override TimeSpan Timeout => TimeSpan.FromHours(6);
    public override string Name => "Compress video";
    public override string Description =>
        "Makes a video smaller as an MP4 on the media worker, and can trim, shrink, cap the frame rate and change the sound in the same encode. " +
        "When compressing alone doesn't make it smaller, the original is kept as it is, metadata included.";
    public override string Icon => "i-lucide-file-video";
    public override IReadOnlyList<string> Aliases => ["Shrink video", "Reduce video size", "Transcode video"];
    public override IReadOnlyList<string> Keywords => ["video", "compress", "smaller", "size", "mp4", "h264", "ffmpeg", "trim", "resize", "1080p", "720p", "frame rate", "phone"];

    public override IReadOnlyList<SettingGroup> Groups =>
    [
        new("inputs", "Which video?", EmptySummary: "The run's file"),
        new("trim", "Trim", EmptySummary: "The whole video", Columns: 2),
        new("size", "Size and frame rate", EmptySummary: "As it is", Columns: 2),
        new("audio", "Sound", EmptySummary: "Kept"),
        new("metadata", "Metadata", EmptySummary: "Creation time and title"),
    ];

    public override IReadOnlyList<NodeOutput> Outputs =>
    [
        new("content", WorkflowType.Content, Description: "The compressed video, or the original when it was kept."),
        new("skipped", WorkflowType.Boolean, Label: "Kept the original", Description: "True when the original was kept because compressing didn't make it smaller."),
        new("skipReason", WorkflowType.String, Label: "Why it was kept", Description: "Why the original was kept. Empty when the video was compressed.", MayBeEmpty: true,
            Example: "Compressing didn't make it smaller."),
    ];
}

public sealed class CompressVideoExecutor(IWorkflowMediaEncoding encoding) : INodeExecutor<CompressVideoNode.Settings>
{
    public async Task<NodeResult> ExecuteAsync(NodeContext<CompressVideoNode.Settings> step, CancellationToken ct)
    {
        var s = step.Settings;
        var file = s.Content is null ? s.Target ?? step.Subject ?? throw new NodeException("target_missing", "This step has no video to compress. Choose a file.") : null;
        var recipe = Recipe(s);
        var result = await encoding.EncodeAsync(new StepEncodeRequest(step.OwnerId, step.RunId, step.StepId, s.Connection, file, s.Content, recipe, null), step.Content, ct);
        if (result.Skipped)
        {
            var original = s.Content is { } c ? await step.Content.GetAsync(c, ct) : await step.Content.LoadAsync(file!, ct);
            var reason = SkipReason(result.SkipReason);
            step.Log($"{reason} The original was kept as it is.");
            return NodeResult.Next(new { content = original, skipped = true, skipReason = reason });
        }
        var content = await step.Content.GetAsync(result.Content!, ct);
        step.Log(Summary(result.InputBytes, result.OutputBytes, result.RequiredEdits));
        return NodeResult.Next(new { content, skipped = false, skipReason = (string?)null });
    }

    /// <summary>The recipe the settings ask for. Compressing aims for a smaller file; the worker keeps any edit the original doesn't already meet.</summary>
    public static MediaEncodeRecipe Recipe(CompressVideoNode.Settings s)
    {
        if (s.End is not null && s.Length is not null)
        {
            throw new NodeException("settings_invalid", "Set an end or a length for the trim, not both.");
        }
        var start = s.Start?.TotalSeconds;
        var end = s.End?.TotalSeconds ?? (s.Length is { } length ? (start ?? 0) + length.TotalSeconds : null);
        if (start is < 0 || end is <= 0 || start is { } a && end is { } b && b <= a)
        {
            throw new NodeException("settings_invalid", "The trim's end must come after its start.");
        }
        var trim = start is > 0 || end is not null ? new MediaTrimRecipe(start is > 0 ? start : null, end) : null;
        var audio = s.Audio switch
        {
            VideoAudio.Encode => new MediaAudioRecipe("encode", Kilobits: s.AudioKilobits),
            VideoAudio.Remove => new MediaAudioRecipe("remove"),
            _ => null,
        };
        var video = new MediaVideoRecipe("h264", Lower(s.Quality), s.Crf, Lower(s.Speed), s.MaxWidth, s.MaxHeight, MaxFrameRate: s.MaxFrameRate);
        var goal = s.Metadata == VideoMetadata.Remove ? "transform" : "smaller";
        return new MediaEncodeRecipe(goal, long.MaxValue, "mp4", video, audio, trim, s.Metadata == VideoMetadata.Remove, s.Metadata == VideoMetadata.Keep);
    }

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
        "over_limit" => "Compressing made it larger than this run can hold, and the original already meets every setting.",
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
