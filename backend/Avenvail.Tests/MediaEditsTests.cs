using Avenvail.Api.Media;
using Avenvail.Api.Workflows;
using Avenvail.Plugins;
using Avenvail.Plugins.Capabilities;
using Avenvail.Plugins.Workflows;

namespace Avenvail.Tests;

public sealed class MediaEditsTests
{
    [Fact]
    public void A_later_trim_is_within_the_earlier_ones_timeline_and_keeps_the_exact_cut_if_either_asked_for_it()
    {
        var edits = new MediaEdits(new MediaTrimEdit(5, null, Fast: true)).Then(new MediaEdits(new MediaTrimEdit(2, 5, Fast: false)));
        Assert.Equal(new MediaTrimEdit(7, 10, Fast: false), edits.Trim);

        var cut = new MediaEdits(new MediaTrimEdit(0, 10, Fast: true)).Then(new MediaEdits(new MediaTrimEdit(4, 20, Fast: true)));
        Assert.Equal(new MediaTrimEdit(4, 10, Fast: true), cut.Trim);

        var empty = Assert.Throws<NodeException>(() => new MediaEdits(new MediaTrimEdit(0, 10)).Then(new MediaEdits(new MediaTrimEdit(12, null))));
        Assert.Equal("trim_empty", empty.Code);
    }

    [Fact]
    public void The_smaller_size_and_lower_frame_rate_win_and_removals_are_never_undone()
    {
        var edits = new MediaEdits(MaxWidth: 1920, MaxFrameRate: 30, Metadata: MediaMetadataEdit.All, Audio: new MediaAudioEdit(true))
            .Then(new MediaEdits(MaxWidth: 1280, MaxHeight: 1080, MaxFrameRate: 60, Metadata: MediaMetadataEdit.Location, Audio: new MediaAudioEdit(false, 96)));
        Assert.Equal((1280, 1080, 30.0, MediaMetadataEdit.All, new MediaAudioEdit(true)), (edits.MaxWidth, edits.MaxHeight, edits.MaxFrameRate, edits.Metadata, edits.Audio));

        var enlarged = new MediaEdits(MaxWidth: 640).Then(new MediaEdits(MaxWidth: 1920, Enlarge: true));
        Assert.Equal((1920, true), (enlarged.MaxWidth, enlarged.Enlarge));

        var bitrate = new MediaEdits(Audio: new MediaAudioEdit(false, 128)).Then(new MediaEdits(Audio: new MediaAudioEdit(false, 64)));
        Assert.Equal(64, bitrate.Audio!.Kilobits);
        Assert.True(MediaEdits.None.Then(MediaEdits.None).IsEmpty);
    }

    [Fact]
    public void Only_resizing_capping_the_frame_rate_or_an_exact_trim_encodes_the_picture_again()
    {
        Assert.False(new MediaEdits(new MediaTrimEdit(2, null, Fast: true), Audio: new MediaAudioEdit(true), Metadata: MediaMetadataEdit.All).EncodesVideo);
        Assert.True(new MediaEdits(new MediaTrimEdit(2, null)).EncodesVideo);
        Assert.True(new MediaEdits(MaxHeight: 720).EncodesVideo);
        Assert.True(new MediaEdits(MaxFrameRate: 30).EncodesVideo);
    }

    [Fact]
    public void Edits_are_described_for_people()
    {
        Assert.Equal("Trimmed 0:05 to 1:02:03.5, resized to fit 1280×720, frame rate capped at 29.97, audio re-encoded at 160 kbit/s, all metadata removed",
            new MediaEdits(new MediaTrimEdit(5, 3723.5), 1280, 720, MaxFrameRate: 29.97, Audio: new MediaAudioEdit(false), Metadata: MediaMetadataEdit.All).Describe());
        Assert.Equal("Trimmed to the first 0:30, resized to 720 high", new MediaEdits(new MediaTrimEdit(0, 30), MaxHeight: 720).Describe());
        Assert.Equal("Trimmed from 0:10, audio removed, location and device tags removed",
            new MediaEdits(new MediaTrimEdit(10, null), Audio: new MediaAudioEdit(true), Metadata: MediaMetadataEdit.Location).Describe());
        Assert.Equal("", MediaEdits.None.Describe());
    }

    [Fact]
    public void Whats_known_of_a_video_follows_its_edits()
    {
        var before = new FileMedia(false, TimeSpan.FromSeconds(60), 1920, 1080, new MediaDetails(FrameRate: 59.94, HasAudio: true));
        var after = new MediaEdits(new MediaTrimEdit(50, 90), MaxHeight: 720, MaxFrameRate: 30, Audio: new MediaAudioEdit(true)).Project(before);
        Assert.Equal((TimeSpan.FromSeconds(10), 1280, 720, 30.0, false), (after.Duration, after.Width, after.Height, after.Details!.FrameRate, after.Details.HasAudio));

        var recording = new FileMedia(false, TimeSpan.FromSeconds(60), 1920, 1080, new MediaDetails(FrameRate: 2, PeakFrameRate: 60));
        Assert.Equal((2.0, 12.0), (new MediaEdits(MaxFrameRate: 12).Project(recording).Details!.FrameRate, new MediaEdits(MaxFrameRate: 12).Project(recording).Details!.PeakFrameRate));

        var small = new MediaEdits(MaxWidth: 3840).Project(before);
        Assert.Equal((1920, 1080), (small.Width, small.Height));
    }

    [Fact]
    public void Edits_on_their_own_copy_the_streams_when_they_can_and_otherwise_encode_close_to_the_original()
    {
        var copy = WorkflowMediaEdits.Recipe(new MediaEdits(new MediaTrimEdit(2, null, Fast: true), Metadata: MediaMetadataEdit.All), "video/quicktime", "IMG_0042.MOV");
        Assert.Equal(("transform", "mov", new MediaVideoRecipe("copy"), new MediaTrimRecipe(2, null, "fast"), true, true),
            (copy.Goal, copy.Container, copy.Video, copy.Trim, copy.StripLocation, copy.RemoveAllMetadata));
        Assert.Equal(new MediaAudioRecipe(AllTracks: true), copy.Audio);
        Assert.Equal("IMG_0042.MOV", WorkflowMediaEdits.Name("IMG_0042.MOV", "video/quicktime", copy));

        var encode = WorkflowMediaEdits.Recipe(new MediaEdits(MaxWidth: 1280, Audio: new MediaAudioEdit(true)), "video/quicktime", "IMG_0042.MOV");
        Assert.Equal(("mp4", new MediaVideoRecipe("h264", "higher", WorkflowMediaEdits.ApplyCrf, "medium", 1280), new MediaAudioRecipe("remove")),
            (encode.Container, encode.Video, encode.Audio));
        Assert.Equal("IMG_0042.mp4", WorkflowMediaEdits.Name("IMG_0042.MOV", "video/quicktime", encode));

        var trim = WorkflowMediaEdits.Recipe(new MediaEdits(new MediaTrimEdit(0, 30)), "video/mp4", "clip.mp4");
        Assert.Equal(("smaller", "mp4", new MediaAudioRecipe(AllTracks: true)), (trim.Goal, trim.Container, trim.Audio));
    }

    [Theory]
    [InlineData("clip.mp4", "video/mp4", "mp4", "clip.mp4")]
    [InlineData("clip.m4v", "video/x-m4v", "mp4", "clip.m4v")]
    [InlineData("IMG_0042.MOV", "video/quicktime", "mov", "IMG_0042.MOV")]
    [InlineData("talk.webm", "video/webm", "webm", "talk.webm")]
    [InlineData("home.avi", "video/x-msvideo", "mkv", "home.mkv")]
    [InlineData("old.wmv", "video/x-ms-wmv", "mkv", "old.mkv")]
    [InlineData("stream.ts", "video/mp2t", "mkv", "stream.mkv")]
    [InlineData("clip.ogv", "video/ogg", "mkv", "clip.mkv")]
    [InlineData("noext", "video/mp4", "mp4", "noext.mp4")]
    public void Copied_videos_keep_their_format_or_move_to_matroska(string name, string mimeType, string container, string result)
    {
        var recipe = WorkflowMediaEdits.Recipe(new MediaEdits(Metadata: MediaMetadataEdit.Location), mimeType, name);
        Assert.Equal((container, new MediaVideoRecipe("copy")), (recipe.Container, recipe.Video));
        Assert.Equal(result, WorkflowMediaEdits.Name(name, mimeType, recipe));
    }

    [Theory]
    [InlineData("memo.mp3", "audio/mpeg", "mp3", "memo.mp3")]
    [InlineData("take.WAV", "audio/wav", "wav", "take.WAV")]
    [InlineData("album.flac", "audio/flac", "flac", "album.flac")]
    [InlineData("voice.opus", "audio/ogg", "ogg", "voice.opus")]
    [InlineData("note.m4a", "audio/mp4", "mp4", "note.m4a")]
    [InlineData("radio.aac", "audio/aac", "mp4", "radio.m4a")]
    [InlineData("old.wma", "audio/x-ms-wma", "mkv", "old.mka")]
    public void Sound_files_keep_their_own_format(string name, string mimeType, string container, string result)
    {
        var recipe = WorkflowMediaEdits.Recipe(new MediaEdits(new MediaTrimEdit(0, 30), Metadata: MediaMetadataEdit.All), mimeType, name);
        Assert.Equal((container, null, "transform", new MediaAudioRecipe(AllTracks: true)), (recipe.Container, recipe.Video, recipe.Goal, recipe.Audio));
        Assert.Equal(result, WorkflowMediaEdits.Name(name, mimeType, recipe));
    }

    [Fact]
    public void Edits_are_stored_compactly_and_read_back_whole()
    {
        var edits = new MediaEdits(new MediaTrimEdit(1.5, 9, true), MaxHeight: 720, Audio: new MediaAudioEdit(false, 96), Metadata: MediaMetadataEdit.Location);
        var json = MediaEditsJson.Write(edits);
        Assert.DoesNotContain("maxWidth", json);
        Assert.Contains("\"metadata\":\"location\"", json);
        Assert.Equal(edits, MediaEditsJson.Parse(json));
        Assert.Equal(MediaEdits.None, MediaEditsJson.Parse(MediaEditsJson.Write(MediaEdits.None)));
    }

    [Theory]
    [InlineData(30.0, null, 30.0, "It's already at 30 frames per second.")]
    [InlineData(29.97, 30.0, 30.0, "It's already at 29.97 frames per second.")]
    [InlineData(2.0, 13.0, 12.0, "It's already at 2 frames per second, and at most 13 in any one second.")]
    [InlineData(2.0, 60.0, 12.0, null)]
    [InlineData(59.94, 60.0, 30.0, null)]
    [InlineData(null, null, 30.0, null)]
    [InlineData(29.906, 31.0, 29.97, "It's already at 29.91 frames per second, and at most 31 in any one second.")]
    [InlineData(10.0, 26.0, 23.976, null)]
    public void Change_frame_rate_skips_a_video_only_when_its_busiest_second_fits_too(double? average, double? peak, double cap, string? reason) =>
        Assert.Equal(reason, Avenvail.Plugins.Media.ChangeFrameRateExecutor.AlreadyFits(cap, new MediaDetails(FrameRate: average, PeakFrameRate: peak)));

}
