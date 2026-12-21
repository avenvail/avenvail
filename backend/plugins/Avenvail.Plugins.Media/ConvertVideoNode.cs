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
    Webm,
}

public enum VideoCodec
{
    H264,
    H265,
    Av1,
    Vp9,
}

public sealed class ConvertVideoNode : NodeDescriptor<ConvertVideoNode.Settings>
{
    public sealed record Settings(
        [property: Setting("Format"), Summary,
            Choice(VideoContainer.Mp4, "MP4", Help = "Plays almost everywhere."),
            Choice(VideoContainer.Mov, "MOV", Help = "QuickTime, as Apple devices record."),
            Choice(VideoContainer.Mkv, "MKV", Help = "Matroska, which holds any sound track and subtitles."),
            Choice(VideoContainer.Webm, "WebM", Help = "For the web, with a VP9 or AV1 picture and Opus sound.")] VideoContainer Format = VideoContainer.Mp4,
        [property: Setting("Codec", Help = "How the picture is compressed. MOV holds H.264 or H.265; WebM holds VP9 or AV1."), Summary,
            Choice(VideoCodec.H264, "H.264", Help = "Plays on every device."),
            Choice(VideoCodec.H265, "H.265 (HEVC)", Help = "About a third smaller than H.264 at the same quality, and keeps HDR. Plays on phones, Macs and most TVs."),
            Choice(VideoCodec.Av1, "AV1", Help = "About half the size of H.264, and keeps HDR. Plays in browsers and on newer devices."),
            Choice(VideoCodec.Vp9, "VP9", Help = "About a quarter smaller than H.264, and keeps HDR. Plays in browsers and on Android.")] VideoCodec Codec = VideoCodec.H264,
        [property: Setting("Quality", Help = "Used when the picture is encoded again."),
            Choice(VideoQuality.Smaller, "Smaller file", Help = "The smallest file that still looks good on a phone."),
            Choice(VideoQuality.Balanced, "Balanced", Help = "Hard to tell from the original at a much smaller size."),
            Choice(VideoQuality.Higher, "Higher quality", Help = "Closest to the original, with less saving.")] VideoQuality Quality = VideoQuality.Balanced,
        [property: Setting("Video", Help = "The run's file unless you choose another."), Bindable, Advanced, Group("inputs")] FileRef? Target = null,
        [property: Setting("Workflow content", Help = "Convert content from an earlier step instead of a library file, such as a trimmed video."), Bindable, Accepts(ValueFormats.Video), Group("inputs")] ContentRef? Content = null,
        [property: Setting("Always encode the picture", Help = "Otherwise a picture already in the codec chosen that no edit changes is copied as it is, which is quicker and loses nothing."), Advanced] bool EncodeAlways = false,
        [property: Setting("Quality level (CRF)", Placeholder = "From the quality", Help = CompressVideoNode.CrfHelp, Span = SettingSpan.Half), Range(0, 63), Advanced] int? Crf = null,
        [property: Setting("Encoding speed", Help = "Slower encodes make smaller files at the same quality.", Span = SettingSpan.Half), Advanced] EncodeSpeed Speed = EncodeSpeed.Medium,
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
    public override string Description => "Changes a video to MP4, MOV, MKV or WebM, with an H.264, H.265, AV1 or VP9 picture.";
    public override string Details => "By default, video already in the chosen codec is copied unless edits require re-encoding.";
    public override IReadOnlyDictionary<string, IReadOnlyList<string>> SuggestedNext => AfterNext("avenvail.core.save-file");
    public override string Icon => "i-lucide-arrow-right-left";
    public override IReadOnlyList<string> Aliases => ["Change video format", "Remux video", "MOV to MP4", "MKV to MP4", "Video to WebM", "Convert to HEVC", "Convert to AV1"];
    public override IReadOnlyList<string> Keywords => ["video", "convert", "format", "mp4", "mov", "mkv", "webm", "h264", "h265", "hevc", "av1", "vp9", "ffmpeg", "remux"];

    public override ConfigurationSurface Surface => ConfigurationSurface.Expanded;
    public override bool AcceptsPendingEdits => true;

    public override IReadOnlyList<SettingGroup> Groups =>
    [
        new("inputs", "Which video?", EmptySummary: "The run's file"),
    ];

    public override IReadOnlyList<NodeOutput> Outputs =>
    [
        new("content", WorkflowType.Content, Description: "The converted video.", Format: ValueFormats.Video),
    ];

    public override IReadOnlyList<SettingProblem> Check(System.Text.Json.Nodes.JsonObject settings) =>
        ConvertVideoExecutor.Problem(Enum(settings, "format", VideoContainer.Mp4), Enum(settings, "codec", VideoCodec.H264), Int(settings, "crf")) is { } problem
            ? [problem]
            : [];

    /// <summary>A whole number setting, or null for anything else, which the settings' own checks report.</summary>
    internal static int? Int(System.Text.Json.Nodes.JsonObject settings, string name) =>
        settings[name] is System.Text.Json.Nodes.JsonValue value && value.TryGetValue<int>(out var number) ? number : null;

    /// <summary>A duration typed into the settings, or null when it's empty, bound to a value or not a duration.</summary>
    internal static TimeSpan? Duration(System.Text.Json.Nodes.JsonObject settings, string name)
    {
        if (settings[name] is not System.Text.Json.Nodes.JsonValue value || !value.TryGetValue<string>(out var text) || string.IsNullOrWhiteSpace(text))
        {
            return null;
        }
        try
        {
            return System.Xml.XmlConvert.ToTimeSpan(text);
        }
        catch (FormatException)
        {
            return null;
        }
        catch (OverflowException)
        {
            return null;
        }
    }

    internal static T Enum<T>(System.Text.Json.Nodes.JsonObject settings, string name, T fallback) where T : struct, Enum =>
        settings[name]?.GetValueKind() == System.Text.Json.JsonValueKind.String && System.Enum.TryParse<T>(((string)settings[name]!).Replace("-", ""), ignoreCase: true, out var value) ? value : fallback;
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
        if (Problem(s.Format, s.Codec, s.Crf) is { } problem)
        {
            throw new NodeException("settings_invalid", problem.Message);
        }
        var recipe = Recipe(s, source.Edits);
        var result = await encoding.EncodeAsync(new StepEncodeRequest(step.OwnerId, step.RunId, step.StepId, s.Connection, source.File, source.Content, recipe), step.Content, ct);
        if (result.Content is null)
        {
            throw new NodeException("media_result_missing", "The media worker finished without a converted video.", retryable: true);
        }
        var content = await step.Content.GetAsync(result.Content, ct);
        step.Log($"Converted to {FormatName(s.Format)} with {CodecName(s.Codec)}. {CompressVideoExecutor.Summary(result.InputBytes, result.OutputBytes, result.RequiredEdits)}");
        return NodeResult.Next(new { content });
    }

    /// <summary>A codec the format can't hold, or a quality level past the codec's scale.</summary>
    public static SettingProblem? Problem(VideoContainer format, VideoCodec codec, int? crf)
    {
        var holds = format switch
        {
            VideoContainer.Mov => codec is VideoCodec.H264 or VideoCodec.H265,
            VideoContainer.Webm => codec is VideoCodec.Vp9 or VideoCodec.Av1,
            _ => true,
        };
        if (!holds)
        {
            return new SettingProblem("codec", "codec_format_mismatch", $"{FormatName(format)} can't hold {CodecName(codec)}. " +
                (format == VideoContainer.Mov ? "Choose H.264 or H.265, or MP4 or MKV." : "Choose VP9 or AV1, or MP4 or MKV."));
        }
        return CompressVideoExecutor.CrfProblem(codec, crf);
    }

    public static string FormatName(VideoContainer format) => format == VideoContainer.Webm ? "WebM" : format.ToString().ToUpperInvariant();

    public static string CodecName(VideoCodec codec) => codec switch
    {
        VideoCodec.H265 => "H.265",
        VideoCodec.Av1 => "AV1",
        VideoCodec.Vp9 => "VP9",
        _ => "H.264",
    };

    /// <summary>The codec as the media worker's recipe names it.</summary>
    public static string RecipeCodec(VideoCodec codec) => codec.ToString().ToLowerInvariant();

    /// <summary>
    /// The recipe the settings ask for, with the edits waiting on the video folded in. The result is always wanted, in the
    /// format and codec chosen; the worker copies a picture already in that codec that nothing changes, unless the step always
    /// encodes. Sound an earlier Edit audio step re-encodes is Opus in WebM, which holds no AAC.
    /// </summary>
    public static MediaEncodeRecipe Recipe(ConvertVideoNode.Settings s, MediaEdits edits)
    {
        var video = new MediaVideoRecipe(RecipeCodec(s.Codec), Lower(s.Quality), s.Crf, Lower(s.Speed), edits.MaxWidth, edits.MaxHeight, edits.Enlarge, edits.MaxFrameRate,
            CopyWhenSame: !s.EncodeAlways);
        var strip = edits.Metadata != MediaMetadataEdit.None;
        var audio = (edits.AudioRecipe() ?? new MediaAudioRecipe()) with { AllTracks = s.KeepAllSoundTracks };
        if (s.Format == VideoContainer.Webm && audio.Mode == "encode")
        {
            audio = audio with { Codec = "opus" };
        }
        return new MediaEncodeRecipe("transform", long.MaxValue, Lower(s.Format), video, audio, edits.TrimRecipe(exact: false),
            StripLocation: strip, KeepMetadata: s.KeepAllMetadata && !strip, RemoveAllMetadata: edits.Metadata == MediaMetadataEdit.All);
    }

    private static string Lower<T>(T value) where T : struct, Enum => value.ToString().ToLowerInvariant();
}
