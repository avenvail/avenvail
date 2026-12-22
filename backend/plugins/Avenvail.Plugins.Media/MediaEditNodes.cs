using System.ComponentModel.DataAnnotations;
using System.Globalization;
using Avenvail.Plugins.Capabilities;
using Avenvail.Plugins.Workflows;

namespace Avenvail.Plugins.Media;

public enum TrimMode
{
    Exact,
    Fast,
}

public enum AudioChange
{
    Remove,
    Reencode,
}

public enum MetadataRemoval
{
    Location,
    All,
}

/// <summary>
/// A step that adds one media edit to a video and finishes at once. Nothing is encoded here: the edit waits on the content,
/// and Compress video, Convert video and the Extract steps fold it into their encode, or it's applied before a step that needs the file.
/// </summary>
public abstract class MediaEditNode<TSettings> : NodeDescriptor<TSettings> where TSettings : class
{
    public override NodeKind Kind => NodeKind.Content;
    public override NodeCategory Category => NodeCategory.VideoAndAudio;
    public override bool ExternalProcessing => true;
    public override DataTransmitted DataTransmitted => DataTransmitted.FileContent;
    public override RetrySafety RetrySafety => RetrySafety.Safe;
    public override bool AcceptsPendingEdits => true;

    /// <summary>The format the content comes out in: video, or null for steps that also take sound only, which stays sound.</summary>
    protected virtual string? OutputFormat => ValueFormats.Video;

    public override string Details => "Applied when a later step needs the file, together with the other edits in one encode.";

    public override IReadOnlyDictionary<string, IReadOnlyList<string>> SuggestedNext => AfterNext("avenvail.media.compress-video", "avenvail.core.save-file");

    public override IReadOnlyList<SettingGroup> Groups =>
    [
        new("inputs", "Which video?", EmptySummary: "The run's file"),
    ];

    public override IReadOnlyList<NodeOutput> Outputs =>
    [
        new("content", WorkflowType.Content, Description: "The video with the edit waiting on it, or the input when the edit would change nothing.", Format: OutputFormat),
        new("skipped", WorkflowType.Boolean, Label: "Changed nothing", Description: "True when what's known of the video shows the edit would change nothing."),
        new("skipReason", WorkflowType.String, Label: "Why nothing changed", Description: "Empty when the edit was added.", MayBeEmpty: true),
    ];
}

/// <summary>Runs an edit step: finds the video and the edits already on it, then adds one more unless it would change nothing.</summary>
public abstract class MediaEditExecutor<TSettings>(IWorkflowMediaEdits edits) : INodeExecutor<TSettings> where TSettings : class
{
    protected abstract (ContentRef? Content, FileRef? File) Input(TSettings settings);

    /// <summary>Whether the step takes audio files too.</summary>
    protected virtual bool AcceptsAudio => false;

    /// <summary>The edit, or the reason it would change nothing, from what's known of the video.</summary>
    protected abstract (MediaEdits? Edit, string? Unchanged) Edit(TSettings settings, MediaEditSource source);

    public async Task<NodeResult> ExecuteAsync(NodeContext<TSettings> step, CancellationToken ct)
    {
        var (content, file) = Input(step.Settings);
        if (content is null)
        {
            file ??= step.Subject ?? throw new NodeException("target_missing", "This step has no video. Choose a file.");
        }
        var source = await edits.SourceAsync(content, file, step.Content, ct);
        if (source.IsAudio && !AcceptsAudio)
        {
            throw new NodeException("input_invalid", $"{source.Name} is audio, not a video.");
        }
        var (edit, unchanged) = Edit(step.Settings, source);
        if (edit is null)
        {
            var input = content is not null ? await step.Content.GetAsync(content, ct) : await step.Content.LoadAsync(file!, ct);
            step.Log(unchanged!);
            return NodeResult.Next(new { content = input, skipped = true, skipReason = unchanged });
        }
        var result = await edits.AddAsync(source, edit, step.Content, ct);
        step.Log(result.Pending is { Length: > 0 } pending ? $"Waiting to be applied: {pending}." : "Added the edit.");
        return NodeResult.Next(new { content = result, skipped = false, skipReason = (string?)null });
    }

    protected static string Seconds(double value) => MediaEdits.Time(value);
}

public sealed class TrimVideoNode : MediaEditNode<TrimVideoNode.Settings>
{
    public sealed record Settings(
        [property: Setting("Start", Unit = "seconds", Placeholder = "The beginning", Help = "Keep from this point.", Span = SettingSpan.Half), Bindable, Summary] TimeSpan? Start = null,
        [property: Setting("End", Unit = "seconds", Placeholder = "The end", Help = "Keep up to this point.", Span = SettingSpan.Half), Bindable, Summary] TimeSpan? End = null,
        [property: Setting("Length", Unit = "seconds", Placeholder = "To the end", Help = "Keep this much from the start, instead of an end."), Bindable] TimeSpan? Length = null,
        [property: Setting("Cut"), Advanced,
            Choice(TrimMode.Exact, "At the exact frame", Help = "The picture is encoded again from the cut."),
            Choice(TrimMode.Fast, "At the nearest keyframe", Help = "Starts up to a few seconds early, but with no other edits the picture is copied, not encoded again.")] TrimMode Mode = TrimMode.Exact,
        [property: Setting("Video or audio", Help = "The run's file unless you choose another."), Bindable, Advanced, Group("inputs")] FileRef? Target = null,
        [property: Setting("Workflow content", Help = "Trim content from an earlier step instead of a library file."), Bindable, Accepts(ValueFormats.Video, ValueFormats.Audio), Group("inputs")] ContentRef? Content = null);

    public override string Id => "avenvail.media.trim-video";
    public override int Version => 1;
    protected override string? OutputFormat => null;
    public override string Name => "Trim video";
    public override string Description => "Keeps part of a video or audio file.";
    public override string Icon => "i-lucide-scissors";

    public override IReadOnlyList<SettingGroup> Groups =>
    [
        new("inputs", "Which file?", EmptySummary: "The run's file"),
    ];
    public override IReadOnlyList<string> Aliases => ["Cut video", "Shorten video", "Trim audio", "Clip video"];
    public override IReadOnlyList<string> Keywords => ["video", "audio", "trim", "cut", "clip", "start", "end", "length", "shorten"];

    public override IReadOnlyList<SettingProblem> Check(System.Text.Json.Nodes.JsonObject settings)
    {
        if (settings["end"] is not null && settings["length"] is not null)
        {
            return [new SettingProblem("length", "trim_conflict", "Set an end or a length, not both.")];
        }
        var start = ConvertVideoNode.Duration(settings, "start") ?? TimeSpan.Zero;
        if (ConvertVideoNode.Duration(settings, "end") is { } end && end <= start)
        {
            return [new SettingProblem("end", "trim_empty", "The end comes after the start.")];
        }
        if (ConvertVideoNode.Duration(settings, "length") is { } length && length <= TimeSpan.Zero)
        {
            return [new SettingProblem("length", "trim_empty", "Keep more than no time at all.")];
        }
        return [];
    }
}

public sealed class TrimVideoExecutor(IWorkflowMediaEdits edits) : MediaEditExecutor<TrimVideoNode.Settings>(edits)
{
    protected override (ContentRef?, FileRef?) Input(TrimVideoNode.Settings s) => (s.Content, s.Target);

    protected override bool AcceptsAudio => true;

    protected override (MediaEdits?, string?) Edit(TrimVideoNode.Settings s, MediaEditSource source)
    {
        if (s.End is not null && s.Length is not null)
        {
            throw new NodeException("settings_invalid", "Set an end or a length for the trim, not both.");
        }
        var start = s.Start?.TotalSeconds ?? 0;
        var end = s.End?.TotalSeconds ?? (s.Length is { } length ? start + length.TotalSeconds : null);
        if (start < 0 || end is <= 0 || end is { } e && e <= start)
        {
            throw new NodeException("settings_invalid", "The trim's end must come after its start.");
        }
        var duration = source.Media?.Duration?.TotalSeconds;
        if (duration is { } d && start >= d)
        {
            throw new NodeException("trim_out_of_range", $"The trim starts at {Seconds(start)}, but the video is {Seconds(d)} long.");
        }
        if (start <= 0 && (end is null || duration is { } whole && end >= whole))
        {
            return (null, "The trim keeps the whole video.");
        }
        return (new MediaEdits(Trim: new MediaTrimEdit(start, end, s.Mode == TrimMode.Fast)), null);
    }
}

public sealed class ResizeVideoNode : MediaEditNode<ResizeVideoNode.Settings>
{
    public sealed record Settings(
        [property: Setting("Max width", Placeholder = "Any width", Help = "Of the picture as it's shown, after turning it upright. The shape is kept.", Span = SettingSpan.Half), Bindable, Range(16, 16384), Summary] int? MaxWidth = null,
        [property: Setting("Max height", Placeholder = "Any height", Span = SettingSpan.Half), Bindable, Range(16, 16384), Summary] int? MaxHeight = null,
        [property: Setting("Enlarge smaller videos", Help = "Scales videos smaller than the maximum up to it too."), Advanced] bool Enlarge = false,
        [property: Setting("Video", Help = "The run's file unless you choose another."), Bindable, Advanced, Group("inputs")] FileRef? Target = null,
        [property: Setting("Workflow content", Help = "Resize content from an earlier step instead of a library file."), Bindable, Accepts(ValueFormats.Video), Group("inputs")] ContentRef? Content = null);

    public override string Id => "avenvail.media.resize-video";
    public override int Version => 1;
    public override string Name => "Resize video";
    public override string Description => "Makes a video's picture fit a maximum width and height, keeping its shape.";
    public override string Icon => "i-lucide-scaling";
    public override IReadOnlyList<string> Aliases => ["Scale video", "Shrink video resolution", "Downscale video"];
    public override IReadOnlyList<string> Keywords => ["video", "resize", "scale", "resolution", "width", "height", "1080p", "720p", "4k"];

    public override IReadOnlyList<SettingProblem> Check(System.Text.Json.Nodes.JsonObject settings) =>
        settings["maxWidth"] is null && settings["maxHeight"] is null
            ? [new SettingProblem("maxWidth", "size_required", "Set a max width, a max height, or both.")]
            : [];
}

public sealed class ResizeVideoExecutor(IWorkflowMediaEdits edits) : MediaEditExecutor<ResizeVideoNode.Settings>(edits)
{
    protected override (ContentRef?, FileRef?) Input(ResizeVideoNode.Settings s) => (s.Content, s.Target);

    protected override (MediaEdits?, string?) Edit(ResizeVideoNode.Settings s, MediaEditSource source)
    {
        if (s.MaxWidth is null && s.MaxHeight is null)
        {
            throw new NodeException("settings_invalid", "Set a max width, a max height, or both.");
        }
        if (!s.Enlarge && source.Media is { Width: { } width, Height: { } height } && width <= (s.MaxWidth ?? int.MaxValue) && height <= (s.MaxHeight ?? int.MaxValue))
        {
            return (null, $"It's already {width}×{height}, which fits.");
        }
        return (new MediaEdits(MaxWidth: s.MaxWidth, MaxHeight: s.MaxHeight, Enlarge: s.Enlarge), null);
    }
}

public sealed class ChangeFrameRateNode : MediaEditNode<ChangeFrameRateNode.Settings>
{
    public sealed record Settings(
        [property: Setting("Max frame rate", Placeholder = "30", Help = "Frames per second. Videos at a lower rate keep theirs."), Bindable, Required, Range(1, 240), Summary] double? MaxFrameRate = null,
        [property: Setting("Video", Help = "The run's file unless you choose another."), Bindable, Advanced, Group("inputs")] FileRef? Target = null,
        [property: Setting("Workflow content", Help = "Change content from an earlier step instead of a library file."), Bindable, Accepts(ValueFormats.Video), Group("inputs")] ContentRef? Content = null);

    public override string Id => "avenvail.media.change-frame-rate";
    public override int Version => 1;
    public override string Name => "Change frame rate";
    public override string Description => "Lowers a video's frame rate to a maximum, such as 30 frames per second.";
    public override string Icon => "i-lucide-gauge";
    public override IReadOnlyList<string> Aliases => ["Lower frame rate", "Set fps", "Cap frame rate"];
    public override IReadOnlyList<string> Keywords => ["video", "frame rate", "fps", "60fps", "30fps", "smooth"];
}

public sealed class ChangeFrameRateExecutor(IWorkflowMediaEdits edits) : MediaEditExecutor<ChangeFrameRateNode.Settings>(edits)
{
    protected override (ContentRef?, FileRef?) Input(ChangeFrameRateNode.Settings s) => (s.Content, s.Target);

    protected override (MediaEdits?, string?) Edit(ChangeFrameRateNode.Settings s, MediaEditSource source)
    {
        var cap = s.MaxFrameRate ?? throw new NodeException("settings_invalid", "Set the max frame rate.");
        return AlreadyFits(cap, source.Media?.Details) is { } reason ? (null, reason) : (new MediaEdits(MaxFrameRate: cap), null);
    }

    /// <summary>
    /// Why the video already fits <paramref name="cap"/>, or null when it needs the edit: its average and its busiest second
    /// are within it, the second allowed one frame over the whole frames the cap rounds up to, as the worker decides. Facts read before 0.17 have no busiest
    /// second and go by the average.
    /// </summary>
    internal static string? AlreadyFits(double cap, MediaDetails? details)
    {
        if (details is not { FrameRate: { } rate } || rate > cap + 0.01 || details.PeakFrameRate is { } peak && peak > Math.Ceiling(cap - 1e-9) + 1)
        {
            return null;
        }
        return details.PeakFrameRate is { } most && most > rate + 1
            ? $"It's already at {Rate(rate)} frames per second, and at most {Rate(most)} in any one second."
            : $"It's already at {Rate(rate)} frames per second.";
    }

    private static string Rate(double rate) => rate.ToString("0.##", CultureInfo.InvariantCulture);
}

public sealed class ModifyAudioNode : MediaEditNode<ModifyAudioNode.Settings>
{
    public sealed record Settings(
        [property: Setting("Sound"), Summary,
            Choice(AudioChange.Remove, "Remove it", Help = "A silent video. With no other edits the picture is copied, not encoded again."),
            Choice(AudioChange.Reencode, "Re-encode it", Help = "AAC at the bitrate below, keeping the default sound track.")] AudioChange Change = AudioChange.Remove,
        [property: Setting("Audio bitrate", Placeholder = "160 kbit/s", Help = "Kilobits per second."), Range(16, 512), VisibleWhen("change", AudioChange.Reencode)] int? Kilobits = null,
        [property: Setting("Video", Help = "The run's file unless you choose another."), Bindable, Advanced, Group("inputs")] FileRef? Target = null,
        [property: Setting("Workflow content", Help = "Change content from an earlier step instead of a library file."), Bindable, Accepts(ValueFormats.Video), Group("inputs")] ContentRef? Content = null);

    public override string Id => "avenvail.media.modify-audio";
    public override int Version => 1;
    public override string Name => "Edit audio";
    public override string Description => "Removes a video's sound, or re-encodes it at a lower bitrate.";
    public override string Icon => "i-lucide-volume-x";
    public override IReadOnlyList<string> Aliases => ["Modify audio", "Remove audio", "Mute video", "Remove sound", "Change audio bitrate"];
    public override IReadOnlyList<string> Keywords => ["video", "audio", "sound", "mute", "silent", "bitrate", "aac"];
}

public sealed class ModifyAudioExecutor(IWorkflowMediaEdits edits) : MediaEditExecutor<ModifyAudioNode.Settings>(edits)
{
    protected override (ContentRef?, FileRef?) Input(ModifyAudioNode.Settings s) => (s.Content, s.Target);

    protected override (MediaEdits?, string?) Edit(ModifyAudioNode.Settings s, MediaEditSource source)
    {
        if (source.Edits.Audio is { Remove: true } || source.Media?.Details?.HasAudio == false)
        {
            return (null, source.Edits.Audio is { Remove: true } ? "The sound was already removed." : "It has no sound.");
        }
        return (new MediaEdits(Audio: s.Change == AudioChange.Remove ? new MediaAudioEdit(true) : new MediaAudioEdit(false, s.Kilobits)), null);
    }
}

public sealed class RemoveMetadataNode : MediaEditNode<RemoveMetadataNode.Settings>
{
    public sealed record Settings(
        [property: Setting("Remove"), Summary,
            Choice(MetadataRemoval.Location, "Location and device tags", Help = "Where it was recorded and the phone or camera's make and model. The creation time and title stay."),
            Choice(MetadataRemoval.All, "All metadata", Help = "Every tag, the creation time, title, track languages and chapters included.")] MetadataRemoval Remove = MetadataRemoval.Location,
        [property: Setting("Video or audio", Help = "The run's file unless you choose another."), Bindable, Advanced, Group("inputs")] FileRef? Target = null,
        [property: Setting("Workflow content", Help = "Clean content from an earlier step instead of a library file."), Bindable, Accepts(ValueFormats.Video, ValueFormats.Audio), Group("inputs")] ContentRef? Content = null);

    public override string Id => "avenvail.media.remove-metadata";
    public override int Version => 1;
    protected override string? OutputFormat => null;
    public override string Name => "Remove media metadata";
    public override string Description => "Removes location and device tags, or all metadata, from a video or audio file.";
    public override string Details => "With no other edits the streams are copied into the same format, or into MKV for formats such as AVI. " + base.Details;
    public override string Icon => "i-lucide-map-pin-off";
    public override IReadOnlyList<string> Aliases => ["Remove metadata", "Strip metadata", "Remove location", "Remove GPS"];
    public override IReadOnlyList<string> Keywords => ["video", "audio", "metadata", "location", "gps", "privacy", "tags", "exif"];

    public override IReadOnlyList<SettingGroup> Groups =>
    [
        new("inputs", "Which file?", EmptySummary: "The run's file"),
    ];
}

public sealed class RemoveMetadataExecutor(IWorkflowMediaEdits edits) : MediaEditExecutor<RemoveMetadataNode.Settings>(edits)
{
    protected override (ContentRef?, FileRef?) Input(RemoveMetadataNode.Settings s) => (s.Content, s.Target);

    protected override bool AcceptsAudio => true;

    protected override (MediaEdits?, string?) Edit(RemoveMetadataNode.Settings s, MediaEditSource source) =>
        (new MediaEdits(Metadata: s.Remove == MetadataRemoval.All ? MediaMetadataEdit.All : MediaMetadataEdit.Location), null);
}
