using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using Avenvail.Plugins.Capabilities;
using Microsoft.EntityFrameworkCore;

namespace Avenvail.Tests;

/// <summary>The video templates in the workflow library, end to end against the fake media worker and encoder.</summary>
public sealed partial class MediaEncodeTests
{
    private static MediaFacts PhoneVideo(string codec) => new("mov", TimeSpan.FromSeconds(12), 8_000_000, null,
        new MediaVideo(codec, 1080, 1920, 29.97, 90, false), new MediaAudio("aac", 2, 48000));

    private async Task<Guid> ImportTemplateAsync(string templateId, object resources, Dictionary<string, object>? inputs = null)
    {
        var imported = await ApiAsync(HttpMethod.Post, "/api/v1/workflows/import", new { templateId, resources, inputs = inputs ?? [] }, HttpStatusCode.Created);
        var workflow = imported.GetProperty("id").GetGuid();
        await ApiAsync(HttpMethod.Post, $"/api/v1/workflows/{workflow}/publish");
        await ApiAsync(HttpMethod.Post, $"/api/v1/workflows/{workflow}/enable");
        return workflow;
    }

    private async Task ConnectMediaAsync(string codec)
    {
        FakeMediaConnectionType.Poster = () => new MediaPoster(ProcessingTests.Png(16, 9), "image/png", 16, 9, false);
        FakeMediaConnectionType.Facts = () => PhoneVideo(codec);
        await ApiAsync(HttpMethod.Post, "/api/v1/connections", new { typeId = "example.media.fake", name = "Media", settings = new { } }, HttpStatusCode.Created);
        await ApiAsync(HttpMethod.Post, "/api/v1/connections", new { typeId = "example.encoder.fake", name = "Encoder", settings = new { } }, HttpStatusCode.Created);
    }

    private async Task<Guid> UploadVideoIntoAsync(string text, string name, Guid? folderId = null, byte[]? bytes = null)
    {
        var content = new MultipartFormDataContent { { new ByteArrayContent(bytes ?? Video(text)), "file", name } };
        using var client = _factory.TokenClient();
        var response = await client.PostAsync($"/api/v1/uploads{(folderId is { } folder ? $"?folderId={folder}" : "")}", content);
        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        return (await response.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("id").GetGuid();
    }

    private async Task<string> ContentAsync(Guid fileId)
    {
        _cookie ??= await _factory.LoginAsync();
        using var client = _factory.AnonymousClient();
        var response = await client.SendAsync(AvenvailFactory.SameOrigin(HttpMethod.Get, $"/api/v1/files/{fileId}/content", cookie: _cookie));
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        return await response.Content.ReadAsStringAsync();
    }

    private sealed record SavedFile(Guid Id, string Name, string? Folder);

    private Task<List<SavedFile>> FilesMadeByAsync(Guid workflow) => WithDb(db => db.Files
        .Where(f => f.CreatedByWorkflowId == workflow)
        .Select(f => new SavedFile(f.Id, f.DisplayName, db.Folders.Where(d => d.Id == f.FolderId).Select(d => d.Name).SingleOrDefault()))
        .ToListAsync());

    private async Task FinishEncodeAsync(FakeEncoderConnectionType.RemoteJob remote, string result)
    {
        remote.State = MediaEncodeStates.Completed;
        remote.Result = Encoding.UTF8.GetBytes(result);
        await ResumeAsync();
    }

    [Fact]
    public async Task The_shrink_template_compresses_uploads_as_h265_within_1080p_and_saves_the_result_as_the_upload()
    {
        await ApiAsync(HttpMethod.Post, "/api/v1/connections", new { typeId = "example.encoder.fake", name = "Encoder", settings = new { } }, HttpStatusCode.Created);
        await ImportTemplateAsync("avenvail.media.shrink-videos", new { });

        var id = await UploadVideoIntoAsync("4K phone video", "IMG_4021.mov");
        await DrainAsync();

        var remote = Assert.Single(FakeEncoderConnectionType.Submitted);
        Assert.Equal(("smaller", "mp4", false), (remote.Recipe.Goal, remote.Recipe.Container, remote.Recipe.KeepMetadata));
        Assert.Equal(new MediaVideoRecipe("h265", MaxWidth: 1920, MaxHeight: 1920), remote.Recipe.Video);
        await FinishEncodeAsync(remote, "1080p video");

        Assert.Equal("1080p video", await ContentAsync(id));
        Assert.Equal("IMG_4021.mp4", await WithDb(db => db.Files.Where(f => f.Id == id).Select(f => f.DisplayName).SingleAsync()));
    }

    [Fact]
    public async Task The_playable_videos_template_saves_an_h264_mp4_copy_of_videos_that_arent_one_only()
    {
        await ConnectMediaAsync("hevc");
        var workflow = await ImportTemplateAsync("avenvail.media.playable-videos", new { playable = new { create = true } });

        var hevc = await UploadVideoIntoAsync("hevc video", "IMG_4021.mov");
        await DrainAsync();
        var remote = Assert.Single(FakeEncoderConnectionType.Submitted);
        Assert.Equal(("transform", "mp4", "h264", true), (remote.Recipe.Goal, remote.Recipe.Container, remote.Recipe.Video!.Codec, remote.Recipe.Video.CopyWhenSame));
        await FinishEncodeAsync(remote, "h264 video");

        var copy = Assert.Single(await FilesMadeByAsync(workflow));
        Assert.Equal(("IMG_4021.mp4", "Playable videos"), (copy.Name, copy.Folder));
        Assert.Equal("h264 video", await ContentAsync(copy.Id));
        Assert.Equal(VideoText("hevc video"), await ContentAsync(hevc));

        FakeMediaConnectionType.Facts = () => PhoneVideo("h264");
        await UploadVideoIntoAsync("h264 mov", "IMG_4022.mov");
        await DrainAsync();
        Assert.Equal(2, FakeEncoderConnectionType.Submitted.Count);
        var mov = FakeEncoderConnectionType.Submitted[1];
        Assert.Equal(("mp4", "h264", true), (mov.Recipe.Container, mov.Recipe.Video!.Codec, mov.Recipe.Video.CopyWhenSame));
        await FinishEncodeAsync(mov, "h264 mp4");
        Assert.Contains(await FilesMadeByAsync(workflow), f => f.Name == "IMG_4022.mp4");

        await UploadVideoIntoAsync("", "IMG_4024.mp4", bytes: [0, 0, 0, 20, .. "ftypisom"u8, 0, 0, 2, 0, .. "isom"u8, .. "h264 mp4"u8]);
        await DrainAsync();
        Assert.Equal(2, FakeEncoderConnectionType.Submitted.Count);
        Assert.Equal(2, (await FilesMadeByAsync(workflow)).Count);
    }

    [Fact]
    public async Task The_recording_template_saves_an_animation_next_to_recordings_in_its_folder()
    {
        await ApiAsync(HttpMethod.Post, "/api/v1/connections", new { typeId = "example.encoder.fake", name = "Encoder", settings = new { } }, HttpStatusCode.Created);
        var workflow = await ImportTemplateAsync("avenvail.media.recordings-to-gifs", new { recordings = new { create = true } },
            new() { ["format"] = "animated-webp" });
        var folder = await WithDb(db => db.Folders.Where(f => f.Name == "Screen recordings").Select(f => f.Id).SingleAsync());

        await UploadVideoIntoAsync("elsewhere", "other.mov");
        await DrainAsync();
        Assert.Empty(FakeEncoderConnectionType.Submitted);

        await UploadVideoIntoAsync("recording", "Bug 412.mov", folder);
        await DrainAsync();
        var remote = Assert.Single(FakeEncoderConnectionType.Submitted);
        Assert.Equal("webp", remote.Recipe.Container);
        Assert.Equal(new MediaVideoRecipe("webp", MaxWidth: 800, MaxHeight: 800, MaxFrameRate: 12), remote.Recipe.Video);
        await FinishEncodeAsync(remote, "animation");

        var saved = Assert.Single(await FilesMadeByAsync(workflow));
        Assert.Equal(("Bug 412.webp", "Screen recordings"), (saved.Name, saved.Folder));
    }

    [Fact]
    public async Task The_location_template_shares_a_copy_without_location_and_sends_its_link()
    {
        await ConnectMediaAsync("h264");
        var notify = (await ApiAsync(HttpMethod.Post, "/api/v1/connections",
            new { typeId = "example.connections.notify", name = "Channel", settings = new { } }, HttpStatusCode.Created)).GetProperty("id").GetGuid();
        var workflow = await ImportTemplateAsync("avenvail.media.share-without-location",
            new { share = new { create = true }, shared = new { create = true }, notify = new { id = notify } });
        var id = await UploadVideoIntoAsync("video with gps", "IMG_4023.mov");
        await DrainAsync();
        var note = await UploadAsync(Encoding.UTF8.GetBytes("not a video"), "notes.txt");
        await ApiAsync(HttpMethod.Post, $"/api/v1/files/{note}/tags", new { name = "share video" });
        await DrainAsync();
        Assert.Empty(FakeEncoderConnectionType.Submitted);
        Assert.Empty(await FilesMadeByAsync(workflow));
        var noteRun = (await ApiAsync(HttpMethod.Get, $"/api/v1/workflows/{workflow}/runs")).GetProperty("items")[0].GetProperty("id").GetGuid();
        var steps = (await ApiAsync(HttpMethod.Get, $"/api/v1/workflow-runs/{noteRun}")).GetProperty("history").EnumerateArray()
            .ToDictionary(h => h.GetProperty("stepId").GetString()!, h => (h.GetProperty("state").GetString(), h.GetProperty("port").GetString()));
        Assert.Equal(("succeeded", "false"), steps["is-media"]);
        Assert.Equal(("skipped", null), steps["send"]);

        await ApiAsync(HttpMethod.Post, $"/api/v1/files/{id}/tags", new { name = "share video" });
        await DrainAsync();
        var remote = Assert.Single(FakeEncoderConnectionType.Submitted);
        Assert.Equal(("transform", true, false), (remote.Recipe.Goal, remote.Recipe.StripLocation, remote.Recipe.RemoveAllMetadata));
        await FinishEncodeAsync(remote, "video without gps");

        var copy = Assert.Single(await FilesMadeByAsync(workflow));
        Assert.Equal("Shared copies", copy.Folder);
        Assert.Equal("video without gps", await ContentAsync(copy.Id));
        Assert.True(await WithDb(db => db.Shares.AnyAsync(s => s.FileId == copy.Id && s.ExpiresAt != null)));
        var run = await ApiAsync(HttpMethod.Get, $"/api/v1/workflow-runs/{(await ApiAsync(HttpMethod.Get, $"/api/v1/workflows/{workflow}/runs")).GetProperty("items")[0].GetProperty("id").GetGuid()}");
        Assert.Equal("succeeded", run.GetProperty("run").GetProperty("state").GetString());
        var sent = run.GetProperty("history").EnumerateArray().Single(h => h.GetProperty("stepId").GetString() == "send");
        Assert.Contains("/s/", sent.GetProperty("settings").GetProperty("link").GetString());
    }
}
