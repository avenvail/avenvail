using System.Text.Json;
using System.Text.Json.Serialization;

namespace Avenvail.Media.Worker;

/// <summary>
/// What an encode job makes, sent as JSON in the <c>Avenvail-Recipe</c> header. Callers never send ffmpeg arguments:
/// the worker turns a recipe into them, so only what the recipe can say can be asked for.
/// </summary>
/// <param name="Goal">
/// <c>smaller</c>: the result is only worth keeping if it's smaller than the input, so the encode stops at the input's
/// size and the job ends skipped. <c>transform</c>: the result is wanted whatever its size. A <c>smaller</c> job is
/// treated as <c>transform</c> when the input doesn't already meet one of the recipe's edits, so an edit is never thrown away.
/// </param>
/// <param name="MaxOutputBytes">The largest result the caller can use, such as what a workflow run can still hold.</param>
/// <param name="Container">
/// mp4, mov or mkv; for sound only, mp3, flac, wav or ogg; for a still picture from <paramref name="Frame"/>, jpeg, png or webp.
/// </param>
/// <param name="Video">How to make the picture, or null for none. Required, so a picture is never left out by omission.</param>
/// <param name="Frame">One still picture from the video instead of a video, for the image containers.</param>
/// <param name="StripLocation">Location and device tags must go: a required edit, unlike the cleanup every encode does anyway.</param>
/// <param name="KeepMetadata">Keep every tag, location included, instead of only the creation time and title.</param>
/// <param name="RemoveAllMetadata">No tags at all, not even the creation time and title: always a required edit, since a file can hold any tag.</param>
public sealed record Recipe(
    string Goal,
    long MaxOutputBytes,
    string Container,
    VideoRecipe? Video,
    AudioRecipe? Audio = null,
    TrimRecipe? Trim = null,
    bool StripLocation = false,
    bool KeepMetadata = false,
    bool RemoveAllMetadata = false,
    FrameRecipe? Frame = null)
{
    public const string HeaderName = "Avenvail-Recipe";

    public static readonly IReadOnlyList<string> Goals = ["smaller", "transform"];
    public static readonly IReadOnlyList<string> Containers = ["mp4", "mov", "mkv", "mp3", "flac", "wav", "ogg", "jpeg", "png", "webp"];

    /// <summary>Containers for sound only: kept in its own codec, or encoded in a codec the container holds.</summary>
    public static readonly IReadOnlyList<string> AudioContainers = ["mp3", "flac", "wav", "ogg"];

    /// <summary>Containers for one still picture, made from <see cref="Frame"/>.</summary>
    public static readonly IReadOnlyList<string> ImageContainers = ["jpeg", "png", "webp"];

    /// <summary>The containers each sound codec can be encoded into.</summary>
    public static readonly IReadOnlyDictionary<string, string[]> AudioCodecContainers = new Dictionary<string, string[]>
    {
        ["aac"] = ["mp4", "mov", "mkv"],
        ["mp3"] = ["mp4", "mov", "mkv", "mp3"],
        ["opus"] = ["mkv", "ogg"],
        ["flac"] = ["mp4", "mkv", "flac", "ogg"],
        ["pcm"] = ["mov", "mkv", "wav"],
    };

    public AudioRecipe AudioOrDefault => Audio ?? new AudioRecipe();

    private static readonly JsonSerializerOptions Options = new(JsonSerializerDefaults.Web)
    {
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        RespectNullableAnnotations = true,
        RespectRequiredConstructorParameters = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };

    /// <summary>The recipe as the worker understood it, the same text for the same recipe however it was written.</summary>
    public string Canonical() => JsonSerializer.Serialize(this, Options);

    public static Recipe Parse(string? header)
    {
        if (string.IsNullOrWhiteSpace(header))
        {
            throw Invalid($"Send the recipe as JSON in the {HeaderName} header.");
        }
        Recipe? recipe;
        try
        {
            recipe = JsonSerializer.Deserialize<Recipe>(header, Options);
        }
        catch (JsonException e)
        {
            throw Invalid($"The recipe isn't valid: {e.Message}");
        }
        return (recipe ?? throw Invalid("The recipe is empty.")).Validate();
    }

    private Recipe Validate()
    {
        OneOf(Goal, Goals, "goal");
        OneOf(Container, Containers, "container");
        if (MaxOutputBytes <= 0)
        {
            throw Invalid("maxOutputBytes is a positive number of bytes.");
        }
        if (KeepMetadata && (StripLocation || RemoveAllMetadata))
        {
            throw Invalid("keepMetadata can't be on with stripLocation or removeAllMetadata.");
        }
        if (ImageContainers.Contains(Container) != Frame is not null)
        {
            throw Invalid("A frame is made into jpeg, png or webp, and those containers only hold a frame.");
        }
        if (Frame is { } frame)
        {
            if (Video is not null || Audio is not null || KeepMetadata)
            {
                throw Invalid("A frame is a picture alone: video and audio are null, and it keeps no metadata.");
            }
            OneOf(frame.Position, FrameRecipe.Positions, "frame.position");
            if (frame.Position == "time" && frame.Seconds is not (>= 0 and < 1e7))
            {
                throw Invalid("frame.seconds is a time from the beginning, in seconds.");
            }
            if (frame.Position == "percent" && frame.Percent is not (>= 0 and <= 100))
            {
                throw Invalid("frame.percent is from 0 to 100.");
            }
            if (frame.MaxWidth is not (null or (>= 16 and <= 16384)) || frame.MaxHeight is not (null or (>= 16 and <= 16384)))
            {
                throw Invalid("frame.maxWidth and frame.maxHeight are from 16 to 16384 pixels.");
            }
        }
        var audio = AudioOrDefault;
        OneOf(audio.Mode, AudioRecipe.Modes, "audio.mode");
        if (AudioContainers.Contains(Container) && (Video is not null || audio.Mode == "remove"))
        {
            throw Invalid($"A {Container} result is sound only: video is null, and audio.mode is keep or encode.");
        }
        if (Video is null && Frame is null && audio.Mode == "remove")
        {
            throw Invalid("A result needs a picture or sound: video is null and audio.mode is remove.");
        }
        if (audio.Mode == "encode" && Frame is null)
        {
            OneOf(audio.Codec, AudioRecipe.Codecs, "audio.codec");
            if (!AudioCodecContainers[audio.Codec].Contains(Container))
            {
                throw Invalid($"{audio.Codec} sound goes in {string.Join(", ", AudioCodecContainers[audio.Codec])}, not {Container}.");
            }
            if (audio.Kilobits is not (null or (>= 16 and <= 512)) || audio.Codec == "mp3" && audio.Kilobits > 320)
            {
                throw Invalid("audio.kilobits is from 16 to 512, and at most 320 for mp3.");
            }
        }
        if (Video is { } video)
        {
            OneOf(video.Codec, VideoRecipe.Codecs, "video.codec");
            OneOf(video.Quality, VideoRecipe.Qualities, "video.quality");
            OneOf(video.Speed, VideoRecipe.Speeds, "video.speed");
            if (video.Crf is not (null or (>= 0 and <= 51)))
            {
                throw Invalid("video.crf is from 0 to 51.");
            }
            if (video.MaxWidth is not (null or (>= 16 and <= 16384)) || video.MaxHeight is not (null or (>= 16 and <= 16384)))
            {
                throw Invalid("video.maxWidth and video.maxHeight are from 16 to 16384 pixels.");
            }
            if (video.MaxFrameRate is not (null or (>= 1 and <= 240)))
            {
                throw Invalid("video.maxFrameRate is from 1 to 240.");
            }
            if (video.Codec == "copy" && (video.MaxWidth is not null || video.MaxHeight is not null || video.MaxFrameRate is not null || video.Crf is not null))
            {
                throw Invalid("A copied picture can't be resized, have its frame rate capped or its quality changed.");
            }
            if (video.Codec == "copy" && video.CopyWhenSame)
            {
                throw Invalid("video.copyWhenSame is for an encoded codec: a copied picture is always the same.");
            }
            if (video.Codec == "copy" && Trim is { Mode: "exact" })
            {
                throw Invalid("A copied picture can only be trimmed at keyframes: use trim.mode fast, or encode it.");
            }
        }
        if (Trim is { } trim)
        {
            OneOf(trim.Mode, TrimRecipe.Modes, "trim.mode");
            if (trim.Start is < 0 || trim.End is <= 0 || (trim.Start is { } s && trim.End is { } e && e <= s)
                || trim.Start is { } start && !double.IsFinite(start) || trim.End is { } end && !double.IsFinite(end))
            {
                throw Invalid("trim.start and trim.end are seconds from the beginning, and end comes after start.");
            }
        }
        return this;
    }

    private static void OneOf(string value, IReadOnlyList<string> allowed, string name)
    {
        if (!allowed.Contains(value))
        {
            throw Invalid($"{name} is one of {string.Join(", ", allowed)}.");
        }
    }

    private static WorkerException Invalid(string message) => new(400, "recipe_invalid", message);
}

/// <param name="Codec">h264, or copy to keep the picture as it is.</param>
/// <param name="Quality">smaller, balanced or higher; <paramref name="Crf"/> overrides it.</param>
/// <param name="Speed">How long the encoder may spend for a smaller file at the same quality.</param>
/// <param name="MaxWidth">Of the picture as it's shown, after turning it upright.</param>
/// <param name="Enlarge">Scale smaller pictures up to the maximum size too.</param>
/// <param name="CopyWhenSame">
/// Copy the picture as it is when it already is this codec in a form every player shows (8-bit 4:2:0, not HDR) and nothing
/// in the recipe changes it, instead of encoding it again.
/// </param>
public sealed record VideoRecipe(
    string Codec,
    string Quality = "balanced",
    int? Crf = null,
    string Speed = "medium",
    int? MaxWidth = null,
    int? MaxHeight = null,
    bool Enlarge = false,
    double? MaxFrameRate = null,
    bool CopyWhenSame = false)
{
    public static readonly IReadOnlyList<string> Codecs = ["h264", "copy"];
    public static readonly IReadOnlyList<string> Qualities = ["smaller", "balanced", "higher"];
    public static readonly IReadOnlyList<string> Speeds = ["faster", "fast", "medium", "slow", "slower"];
}

/// <param name="Mode">keep (copied when the container can hold it), encode, or remove.</param>
/// <param name="Codec">
/// For encode: aac, mp3, opus, flac or pcm. A track already in the codec is copied, unless it's over <paramref name="Kilobits"/>
/// or a cut needs it encoded.
/// </param>
/// <param name="Kilobits">Kilobits per second for lossy codecs. Null keeps a track already in the codec at its own bitrate.</param>
/// <param name="AllTracks">Keep every sound track instead of only the default one.</param>
public sealed record AudioRecipe(string Mode = "keep", string Codec = "aac", int? Kilobits = null, bool AllTracks = false)
{
    public static readonly IReadOnlyList<string> Modes = ["keep", "encode", "remove"];
    public static readonly IReadOnlyList<string> Codecs = ["aac", "mp3", "opus", "flac", "pcm"];

    public const int DefaultKilobits = 160;

    /// <summary>The bitrate a lossy codec is encoded at when the recipe doesn't say.</summary>
    public static int DefaultFor(string codec) => codec switch
    {
        "mp3" => 192,
        "opus" => 128,
        _ => DefaultKilobits,
    };

    /// <summary>Whether a track's codec is the one asked for: any PCM layout is pcm.</summary>
    public bool Same(string trackCodec) => Codec == "pcm" ? trackCodec.StartsWith("pcm_", StringComparison.Ordinal) : trackCodec == Codec;

    public bool Lossless => Codec is "flac" or "pcm";
}

/// <param name="Position">time, percent, or best: a clear, typical frame a little way in, like a poster.</param>
/// <param name="Seconds">For time: from the beginning, after any trim.</param>
/// <param name="Percent">For percent: from 0 to 100 of the length, after any trim.</param>
/// <param name="MaxWidth">Of the picture as it's shown, after turning it upright. The shape is kept and it's never enlarged.</param>
public sealed record FrameRecipe(string Position = "best", double? Seconds = null, double? Percent = null, int? MaxWidth = null, int? MaxHeight = null)
{
    public static readonly IReadOnlyList<string> Positions = ["time", "percent", "best"];
}

/// <param name="Start">Seconds from the beginning; null starts at the beginning.</param>
/// <param name="End">Seconds from the beginning; null runs to the end.</param>
/// <param name="Mode">exact cuts at the frame; fast cuts at the keyframe before, which a copied picture needs.</param>
public sealed record TrimRecipe(double? Start = null, double? End = null, string Mode = "exact")
{
    public static readonly IReadOnlyList<string> Modes = ["exact", "fast"];
}
