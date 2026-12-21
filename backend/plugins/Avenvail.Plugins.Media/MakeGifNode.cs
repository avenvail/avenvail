using System.ComponentModel.DataAnnotations;
using Avenvail.Plugins.Capabilities;
using Avenvail.Plugins.Connections;
using Avenvail.Plugins.Workflows;

namespace Avenvail.Plugins.Media;

public enum AnimationFormat
{
    Gif,
    AnimatedWebp,
}

public sealed class MakeGifNode : NodeDescriptor<MakeGifNode.Settings>
{
    public const int DefaultSide = 480;
    public const double DefaultFrameRate = 12;
    public static readonly TimeSpan DefaultLength = TimeSpan.FromSeconds(30);
    public static readonly TimeSpan MaxLength = TimeSpan.FromMinutes(5);
    public const int DefaultMegabytes = 256;

    public sealed record Settings(
        [property: Setting("Format"), Summary,
            Choice(AnimationFormat.Gif, "GIF", Help = "Plays everywhere, even in old apps and email."),
            Choice(AnimationFormat.AnimatedWebp, "Animated WebP", Help = "Many times smaller with better colours. Plays in browsers and most chat apps.")] AnimationFormat Format = AnimationFormat.Gif,
        [property: Setting("Longest", Unit = "seconds", Placeholder = "30 seconds", Help = "Only this much of the video is used, from its start or an earlier trim's start. At most 5 minutes."), Bindable, Summary] TimeSpan? Length = null,
        [property: Setting("Max side", Placeholder = "480", Help = "The longest side in pixels. Smaller videos keep their size.", Span = SettingSpan.Half), Range(16, 1920)] int? MaxSide = null,
        [property: Setting("Frames per second", Placeholder = "12", Help = "Fewer make a smaller file; 12 to 15 looks smooth enough for most clips.", Span = SettingSpan.Half), Range(1, 30)] double? FrameRate = null,
        [property: Setting("Quality", Help = "For a GIF, how many colours and how they're blended; for WebP, how closely it matches the video."), Advanced,
            Choice(VideoQuality.Smaller, "Smaller file"),
            Choice(VideoQuality.Balanced, "Balanced"),
            Choice(VideoQuality.Higher, "Higher quality")] VideoQuality Quality = VideoQuality.Balanced,
        [property: Setting("Largest file (MB)", Placeholder = "256", Help = "A bigger result fails instead of being kept. At most 512 MB."), Range(1, 512), Advanced] int? MaxMegabytes = null,
        [property: Setting("Video", Help = "The run's file unless you choose another."), Bindable, Advanced, Group("inputs")] FileRef? Target = null,
        [property: Setting("Workflow content", Help = "Use content from an earlier step instead of a library file, such as a trimmed video."), Bindable, Accepts(ValueFormats.Video), Group("inputs")] ContentRef? Content = null,
        [property: Setting("Connection", Placeholder = "The first media worker", Help = "The media worker that makes it. Leave empty to use the first one that can."),
            Connection(MediaProcessing.CapabilityId, MediaProcessing.CapabilityVersion, Features = [MediaProcessing.Encode]), Advanced] ConnectionRef? Connection = null);

    public override IReadOnlyList<SettingProblem> Check(System.Text.Json.Nodes.JsonObject settings) =>
        ConvertVideoNode.Duration(settings, "length") is { } length && (length <= TimeSpan.Zero || length > MaxLength)
            ? [new SettingProblem("length", "length_invalid", "An animation lasts more than no time and at most 5 minutes.")]
            : [];

    public override string Id => "avenvail.media.make-gif";
    public override int Version => 1;
    public override NodeKind Kind => NodeKind.Content;
    public override NodeCategory Category => NodeCategory.VideoAndAudio;
    public override bool ExternalProcessing => true;
    public override DataTransmitted DataTransmitted => DataTransmitted.FileContent;
    public override RetrySafety RetrySafety => RetrySafety.Safe;
    public override ResourceClass ResourceClass => ResourceClass.Io;
    public override bool LongRunning => true;
    public override TimeSpan Timeout => TimeSpan.FromHours(2);
    public override string Name => "Make GIF";
    public override string Description => "Turns a short video into a looping GIF or animated WebP.";
    public override string Details => "Uses up to 30 seconds by default, starting at the beginning or an earlier trim's start. Sound is removed.";
    public override IReadOnlyDictionary<string, IReadOnlyList<string>> SuggestedNext => AfterNext("avenvail.core.save-file");
    public override string Icon => "i-lucide-image-play";
    public override IReadOnlyList<string> Aliases => ["Video to GIF", "Make animated GIF", "Make animated WebP", "Make animation"];
    public override IReadOnlyList<string> Keywords => ["video", "gif", "animated", "animation", "webp", "loop", "clip", "meme", "ffmpeg"];

    public override ConfigurationSurface Surface => ConfigurationSurface.Expanded;
    public override bool AcceptsPendingEdits => true;

    public override IReadOnlyList<SettingGroup> Groups =>
    [
        new("inputs", "Which video?", EmptySummary: "The run's file"),
    ];

    public override IReadOnlyList<NodeOutput> Outputs =>
    [
        new("content", WorkflowType.Content, Description: "The animation, as a picture.", Format: ValueFormats.Image),
    ];
}

public sealed class MakeGifExecutor(IWorkflowMediaEncoding encoding, IWorkflowMediaEdits edits) : INodeExecutor<MakeGifNode.Settings>
{
    public async Task<NodeResult> ExecuteAsync(NodeContext<MakeGifNode.Settings> step, CancellationToken ct)
    {
        var s = step.Settings;
        if (s.Length is { } length && (length <= TimeSpan.Zero || length > MakeGifNode.MaxLength))
        {
            throw new NodeException("settings_invalid", "Longest is from a fraction of a second to 5 minutes.");
        }
        var file = s.Content is null ? s.Target ?? step.Subject ?? throw new NodeException("target_missing", "This step has no video to make an animation of. Choose a file.") : null;
        var source = await edits.SourceAsync(s.Content, file, step.Content, ct);
        if (source.IsAudio)
        {
            throw new NodeException("input_invalid", $"{source.Name} is audio, not a video.");
        }
        var recipe = Recipe(s, source.Edits);
        var result = await encoding.EncodeAsync(new StepEncodeRequest(step.OwnerId, step.RunId, step.StepId, s.Connection, source.File, source.Content, recipe,
            Name(source.Name, s.Format)), step.Content, ct);
        if (result.Content is null)
        {
            throw new NodeException("media_result_missing", "The media worker finished without the animation.", retryable: true);
        }
        var content = await step.Content.GetAsync(result.Content, ct);
        var kind = s.Format == AnimationFormat.Gif ? "GIF" : "animated WebP";
        step.Log(result.Width is { } w && result.Height is { } h
            ? $"Made a {w}×{h} {kind}{(result.Duration is { } d ? $" of {MediaEdits.Time(d.TotalSeconds)}" : "")}."
            : $"Made an {kind}.");
        return NodeResult.Next(new { content });
    }

    /// <summary>
    /// The recipe for the animation. It starts where a trim waiting on the video starts and lasts at most Longest; a resize or
    /// frame rate waiting on it lowers the size and frame rate further. It has no sound and keeps no metadata.
    /// </summary>
    public static MediaEncodeRecipe Recipe(MakeGifNode.Settings s, MediaEdits edits)
    {
        var side = s.MaxSide ?? MakeGifNode.DefaultSide;
        var start = edits.Trim?.Start ?? 0;
        var longest = (s.Length ?? MakeGifNode.DefaultLength).TotalSeconds;
        var end = edits.Trim?.End is { } e ? Math.Min(e, start + longest) : start + longest;
        var codec = s.Format == AnimationFormat.Gif ? "gif" : "webp";
        var video = new MediaVideoRecipe(codec, Lower(s.Quality), null, "medium", Math.Min(side, edits.MaxWidth ?? side), Math.Min(side, edits.MaxHeight ?? side),
            MaxFrameRate: Math.Min(s.FrameRate ?? MakeGifNode.DefaultFrameRate, edits.MaxFrameRate ?? double.MaxValue));
        return new MediaEncodeRecipe("transform", (long)(s.MaxMegabytes ?? MakeGifNode.DefaultMegabytes) * 1024 * 1024, codec, video, new MediaAudioRecipe("remove"),
            new MediaTrimRecipe(start > 0 ? start : null, end, "exact"));
    }

    /// <summary>The video's name with the animation's extension, such as <c>clip.gif</c>.</summary>
    public static string Name(string input, AnimationFormat format)
    {
        var stem = Path.GetFileNameWithoutExtension(input);
        return $"{(stem.Length > 0 ? stem : "animation")}{(format == AnimationFormat.Gif ? ".gif" : ".webp")}";
    }

    private static string Lower<T>(T value) where T : struct, Enum => value.ToString().ToLowerInvariant();
}
