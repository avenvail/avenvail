using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Avenvail.Api.Data;
using Avenvail.Api.Security;

namespace Avenvail.Tests;

/// <summary>Folder scope, recursion and filter combination for the file list, using the spec's Folder A example.</summary>
public sealed class FileScopeTests : IDisposable
{
    private static readonly byte[] Png = [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A, 0, 0, 0, 13, 0x49, 0x48, 0x44, 0x52, 1, 2, 3, 4];
    private static readonly byte[] Pdf = "%PDF-1.7\n"u8.ToArray();

    private readonly AvenvailFactory _factory = new();
    private readonly HttpClient _client;
    private string _a = "", _b = "", _c = "", _d = "", _lol = "", _dev = "";
    private readonly Dictionary<string, string> _files = [];

    public FileScopeTests() => _client = _factory.TokenClient(_factory.IssueToken([.. AvenvailClaims.AllScopes]));

    public void Dispose()
    {
        _client.Dispose();
        _factory.Dispose();
    }

    private async Task SeedAsync()
    {
        _a = await CreateAsync("Folder A");
        _b = await CreateAsync("Folder B", _a);
        _c = await CreateAsync("Folder C", _b);
        _d = await CreateAsync("Folder D");
        await UploadAsync("document.pdf", Pdf, _a);
        await UploadAsync("screenshot-1.png", Png, _a, "lol");
        await UploadAsync("screenshot-2.png", Png, _b, "lol", "dev");
        await UploadAsync("screenshot-3.png", Png, _c, "lol");
        await UploadAsync("screenshot-4.png", Png, _d, "lol");
        await UploadAsync("loose.png", Png, null, "dev");
        _lol = await TagIdAsync("lol");
        _dev = await TagIdAsync("dev");
    }

    private async Task<string> CreateAsync(string name, string? parentId = null)
    {
        var response = await _client.PostAsJsonAsync("/api/v1/folders", new { name, parentId });
        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        return (await Json(response)).GetProperty("id").GetString()!;
    }

    private async Task UploadAsync(string fileName, byte[] bytes, string? folderId, params string[] tags)
    {
        using var uploader = _factory.TokenClient();
        var content = new MultipartFormDataContent();
        var file = new ByteArrayContent(bytes);
        file.Headers.ContentType = new MediaTypeHeaderValue("application/octet-stream");
        content.Add(file, "file", fileName);
        var response = await uploader.PostAsync(folderId is null ? "/api/v1/uploads" : $"/api/v1/uploads?folderId={folderId}", content);
        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        var id = (await Json(response)).GetProperty("id").GetString()!;
        _files[fileName] = id;
        foreach (var tag in tags)
        {
            Assert.Equal(HttpStatusCode.OK, (await _client.PostAsJsonAsync($"/api/v1/files/{id}/tags", new { name = tag })).StatusCode);
        }
    }

    private async Task<string> TagIdAsync(string name) =>
        (await Json(await _client.GetAsync("/api/v1/tags"))).GetProperty("items").EnumerateArray()
            .Single(t => t.GetProperty("name").GetString() == name).GetProperty("id").GetString()!;

    private async Task<string[]> NamesAsync(string query)
    {
        var response = await _client.GetAsync($"/api/v1/files?{query}");
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var page = await Json(response);
        return [.. page.GetProperty("items").EnumerateArray().Select(i => i.GetProperty("name").GetString()!).Order()];
    }

    private async Task<int> TotalAsync(string query) => (await Json(await _client.GetAsync($"/api/v1/files?{query}"))).GetProperty("total").GetInt32();

    private static async Task<JsonElement> Json(HttpResponseMessage response) => await response.Content.ReadFromJsonAsync<JsonElement>();

    [Fact]
    public async Task Browsing_a_folder_lists_only_its_direct_files()
    {
        await SeedAsync();

        Assert.Equal(["document.pdf", "screenshot-1.png"], await NamesAsync($"folder={_a}"));
        Assert.Equal(["document.pdf", "screenshot-1.png"], await NamesAsync($"folder={_a}&recursive=false"));
        Assert.Equal(["loose.png"], await NamesAsync("folder=root"));
    }

    [Fact]
    public async Task Recursive_scope_includes_every_descendant_but_not_siblings()
    {
        await SeedAsync();

        Assert.Equal(["screenshot-1.png", "screenshot-2.png", "screenshot-3.png"], await NamesAsync($"folder={_a}&recursive=true&tag={_lol}"));
        Assert.Equal(["screenshot-1.png"], await NamesAsync($"folder={_a}&recursive=false&tag={_lol}"));
        Assert.Equal(["screenshot-2.png", "screenshot-3.png"], await NamesAsync($"folder={_b}&recursive=true&tag={_lol}"));
        Assert.Equal(3, await TotalAsync($"folder={_a}&recursive=true&tag={_lol}"));
    }

    [Fact]
    public async Task Without_a_folder_the_whole_library_is_listed_once()
    {
        await SeedAsync();

        Assert.Equal(
            ["document.pdf", "loose.png", "screenshot-1.png", "screenshot-2.png", "screenshot-3.png", "screenshot-4.png"],
            await NamesAsync(""));
        Assert.Equal(["screenshot-1.png", "screenshot-2.png", "screenshot-3.png", "screenshot-4.png"], await NamesAsync($"tag={_lol}"));
        Assert.Equal(5, await TotalAsync($"match=any&tag={_lol}&tag={_dev}"));
    }

    [Fact]
    public async Task Tag_matching_supports_all_and_any()
    {
        await SeedAsync();

        Assert.Equal(["screenshot-2.png"], await NamesAsync($"tag={_lol}&tag={_dev}"));
        Assert.Equal(["screenshot-2.png"], await NamesAsync($"tag={_lol}&tag={_dev}&match=all"));
        Assert.Equal(
            ["screenshot-1.png", "screenshot-2.png", "screenshot-3.png"],
            await NamesAsync($"folder={_a}&recursive=true&tag={_lol}&tag={_dev}&match=any"));
        Assert.Equal(HttpStatusCode.BadRequest, (await _client.GetAsync($"/api/v1/files?tag={_lol}&match=some")).StatusCode);
    }

    [Fact]
    public async Task Filter_categories_combine_with_and()
    {
        await SeedAsync();

        Assert.Equal(["screenshot-2.png"], await NamesAsync($"folder={_a}&recursive=true&q=SCREENSHOT-2&type=image&tag={_lol}"));
        Assert.Equal(["screenshot-1.png", "screenshot-2.png", "screenshot-3.png"], await NamesAsync($"folder={_a}&recursive=true&q=screenshot&type=image"));
        Assert.Equal(["document.pdf"], await NamesAsync($"folder={_a}&recursive=true&type=document"));
        Assert.Equal(["document.pdf", "screenshot-1.png"], await NamesAsync($"folder={_a}&type=document&type=image"));
        Assert.Empty(await NamesAsync($"folder={_a}&recursive=true&type=document&tag={_lol}"));
    }

    [Fact]
    public async Task Recursion_skips_trashed_descendants()
    {
        await SeedAsync();
        Assert.Equal(HttpStatusCode.NoContent, (await _client.DeleteAsync($"/api/v1/folders/{_c}")).StatusCode);

        Assert.Equal(["screenshot-1.png", "screenshot-2.png"], await NamesAsync($"folder={_a}&recursive=true&tag={_lol}"));
    }

    [Fact]
    public async Task Recursion_never_reaches_another_users_folders()
    {
        await SeedAsync();
        using (var scope = _factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AvenvailDbContext>();
            var other = new User { UserName = "other" };
            db.Users.Add(other);
            db.SaveChanges();
            var c = Guid.Parse(_c);
            var three = Guid.Parse(_files["screenshot-3.png"]);
            db.Folders.Where(f => f.Id == c).ExecuteUpdate(s => s.SetProperty(f => f.OwnerId, other.Id));
            db.Files.Where(f => f.Id == three).ExecuteUpdate(s => s.SetProperty(f => f.OwnerId, other.Id));
        }

        Assert.Equal(["screenshot-1.png", "screenshot-2.png"], await NamesAsync($"folder={_a}&recursive=true&tag={_lol}"));
        Assert.Equal(HttpStatusCode.NotFound, (await _client.GetAsync($"/api/v1/files?folder={_c}&recursive=true")).StatusCode);
    }

    [Fact]
    public async Task Id_filter_reports_whether_given_files_still_match()
    {
        await SeedAsync();
        var one = _files["screenshot-1.png"];
        var four = _files["screenshot-4.png"];

        Assert.Equal(["screenshot-1.png"], await NamesAsync($"folder={_a}&recursive=true&tag={_lol}&id={one}&id={four}"));
    }

    [Fact]
    public async Task Recursive_results_page_without_gaps_or_repeats()
    {
        await SeedAsync();
        var names = new List<string>();
        string? cursor = null;
        do
        {
            var page = await Json(await _client.GetAsync($"/api/v1/files?folder={_a}&recursive=true&sort=name-desc&limit=1" + (cursor is null ? "" : $"&cursor={Uri.EscapeDataString(cursor)}")));
            names.AddRange(page.GetProperty("items").EnumerateArray().Select(i => i.GetProperty("name").GetString()!));
            var next = page.GetProperty("nextCursor");
            cursor = next.ValueKind == JsonValueKind.Null ? null : next.GetString();
        }
        while (cursor is not null);

        Assert.Equal(["screenshot-3.png", "screenshot-2.png", "screenshot-1.png", "document.pdf"], names);
    }
}
