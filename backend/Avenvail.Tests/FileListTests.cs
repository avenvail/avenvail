using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using Avenvail.Api.Security;

namespace Avenvail.Tests;

public sealed class FileListTests : IDisposable
{
    private static readonly byte[] Png = [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A, 0, 0, 0, 13, 0x49, 0x48, 0x44, 0x52, 1, 2, 3, 4];

    private readonly AvenvailFactory _factory = new();

    public void Dispose() => _factory.Dispose();

    private HttpClient Owner() => _factory.TokenClient(_factory.IssueToken([.. AvenvailClaims.AllScopes]));

    private async Task UploadAsync(string fileName, byte[] bytes)
    {
        using var client = _factory.TokenClient();
        var content = new MultipartFormDataContent();
        var file = new ByteArrayContent(bytes);
        file.Headers.ContentType = new MediaTypeHeaderValue("application/octet-stream");
        content.Add(file, "file", fileName);
        Assert.Equal(HttpStatusCode.Created, (await client.PostAsync("/api/v1/uploads", content)).StatusCode);
    }

    private static byte[] Text(int length) => Encoding.UTF8.GetBytes(new string('x', length));

    private static async Task<(List<string> Names, string? Next)> PageAsync(HttpClient client, string query)
    {
        var response = await client.GetAsync($"/api/v1/files?{query}");
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var json = await response.Content.ReadFromJsonAsync<JsonElement>();
        var names = json.GetProperty("items").EnumerateArray().Select(f => f.GetProperty("name").GetString()!).ToList();
        var next = json.GetProperty("nextCursor");
        return (names, next.ValueKind == JsonValueKind.Null ? null : next.GetString());
    }

    private static async Task<List<string>> AllPagesAsync(HttpClient client, string query)
    {
        var all = new List<string>();
        string? cursor = null;
        do
        {
            var (names, next) = await PageAsync(client, cursor is null ? query : $"{query}&cursor={Uri.EscapeDataString(cursor)}");
            all.AddRange(names);
            cursor = next;
        }
        while (cursor is not null);
        return all;
    }

    [Fact]
    public async Task Newest_first_pages_through_every_file_once()
    {
        for (var i = 0; i < 5; i++)
        {
            await UploadAsync($"file-{i}.txt", Text(i + 1));
        }
        using var client = Owner();

        var (first, next) = await PageAsync(client, "limit=2");
        Assert.Equal(["file-4.txt", "file-3.txt"], first);
        Assert.NotNull(next);

        Assert.Equal(["file-4.txt", "file-3.txt", "file-2.txt", "file-1.txt", "file-0.txt"], await AllPagesAsync(client, "limit=2"));
        Assert.Equal(["file-0.txt", "file-1.txt", "file-2.txt", "file-3.txt", "file-4.txt"], await AllPagesAsync(client, "sort=oldest&limit=2"));
    }

    [Fact]
    public async Task Name_sort_ignores_case_and_size_sort_breaks_ties_by_id()
    {
        await UploadAsync("b.txt", Text(10));
        await UploadAsync("A.txt", Text(30));
        await UploadAsync("c.txt", Text(10));
        await UploadAsync("a.txt", Text(20));
        using var client = Owner();

        Assert.Equal(["A.txt", "a.txt", "b.txt", "c.txt"], await AllPagesAsync(client, "sort=name&limit=1"));
        Assert.Equal(["A.txt", "a.txt", "c.txt", "b.txt"], await AllPagesAsync(client, "sort=size&limit=1"));
    }

    [Fact]
    public async Task Search_matches_part_of_the_name_and_escapes_wildcards()
    {
        await UploadAsync("Invoice March.txt", Text(1));
        await UploadAsync("screenshot_100%.txt", Text(1));
        await UploadAsync("screenshot-2.txt", Text(1));
        using var client = Owner();

        Assert.Equal(["Invoice March.txt"], (await PageAsync(client, "q=invoice")).Names);
        Assert.Equal(["screenshot_100%.txt"], (await PageAsync(client, "q=_")).Names);
        Assert.Equal(["screenshot_100%.txt"], (await PageAsync(client, "q=%25")).Names);
        Assert.Empty((await PageAsync(client, "q=nothing")).Names);
    }

    [Fact]
    public async Task Type_filter_uses_the_detected_type()
    {
        await UploadAsync("picture.txt", Png);
        await UploadAsync("notes.png", Text(5));
        using var client = Owner();

        Assert.Equal(["picture.txt"], (await PageAsync(client, "type=image")).Names);
        Assert.Equal(["notes.png"], (await PageAsync(client, "type=text")).Names);
    }

    [Theory]
    [InlineData("sort=random")]
    [InlineData("type=spreadsheet")]
    [InlineData("cursor=not-a-cursor")]
    public async Task Invalid_parameters_are_rejected(string query)
    {
        using var client = Owner();
        var response = await client.GetAsync($"/api/v1/files?{query}");
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
    }

    [Fact]
    public async Task A_cursor_from_another_sort_is_rejected()
    {
        await UploadAsync("one.txt", Text(1));
        await UploadAsync("two.txt", Text(1));
        using var client = Owner();
        var (_, next) = await PageAsync(client, "limit=1");

        var response = await client.GetAsync($"/api/v1/files?sort=name&cursor={next}");
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
    }
}
