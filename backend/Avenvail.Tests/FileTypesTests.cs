using System.Text.Json.Nodes;
using Avenvail.Api.Files;
using Avenvail.Api.Workflows;

namespace Avenvail.Tests;

public sealed class FileTypesTests
{
    [Theory]
    [InlineData("image", "image/png", true)]
    [InlineData("image", "video/mp4", false)]
    [InlineData("document", "application/pdf", true)]
    [InlineData("document", "application/vnd.openxmlformats-officedocument.wordprocessingml.document", true)]
    [InlineData("document", "message/rfc822", true)]
    [InlineData("text", "message/rfc822", false)]
    [InlineData("text", "text/plain; charset=utf-8", true)]
    [InlineData("archive", "application/zip", true)]
    [InlineData("image/*", "image/webp", true)]
    [InlineData("image/*", "imagex/webp", false)]
    [InlineData("application/pdf", "APPLICATION/PDF", true)]
    [InlineData("application/pdf", "application/zip", false)]
    public void Kinds_and_mime_types_match_the_detected_type(string pattern, string mime, bool matches) =>
        Assert.Equal(matches, FileTypes.Matches([pattern], mime));

    [Fact]
    public void An_empty_list_matches_everything() =>
        Assert.True(FileTypes.Matches(null, "application/octet-stream") && FileTypes.Matches([], "video/mp4"));

    [Theory]
    [InlineData("image", true)]
    [InlineData("image/png", true)]
    [InlineData("image/*", true)]
    [InlineData("application/vnd.ms-excel", true)]
    [InlineData("other", false)]
    [InlineData("*/*", false)]
    [InlineData("image/", false)]
    [InlineData(".png", false)]
    [InlineData("images", false)]
    public void Only_kinds_and_mime_types_are_valid(string pattern, bool valid) => Assert.Equal(valid, FileTypes.IsValid(pattern));

    [Fact]
    public void Lists_are_trimmed_deduplicated_and_checked()
    {
        Assert.Equal(["image", "application/pdf"], FileTypes.Normalize([" Image ", "application/pdf", "", null, "IMAGE"]));
        Assert.Null(FileTypes.Normalize(["  "]));
        Assert.Null(FileTypes.Problem(["image", "text/*"]));
        Assert.Contains("\"png\"", FileTypes.Problem(["png"]), StringComparison.Ordinal);
        Assert.NotNull(FileTypes.Problem([.. Enumerable.Repeat("image", FileTypes.MaxCount + 1)]));
    }

    [Fact]
    public void The_picker_hint_covers_each_kind()
    {
        Assert.Equal("image/*,application/pdf", FileTypes.Accept(["image", "application/pdf"]));
        Assert.Contains(".eml", FileTypes.Accept(["document"])!.Split(','));
    }

    [Fact]
    public void Intake_triggers_accept_kinds_of_files()
    {
        var settings = new JsonObject { ["mimeTypes"] = new JsonArray("image", "application/pdf") };
        Assert.True(FileReceivedTrigger.Matches(settings, "image/png", 10, null, explicitly: false));
        Assert.True(FileReceivedTrigger.Matches(settings, "application/pdf", 10, null, explicitly: false));
        Assert.False(FileReceivedTrigger.Matches(settings, "video/mp4", 10, null, explicitly: false));
    }
}
