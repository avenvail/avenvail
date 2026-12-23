using System.Collections.Concurrent;
using System.Net;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;

namespace Avenvail.Tests;

/// <summary>The Immich connection and the Upload to Immich and Add to Immich album steps, against a fake Immich.</summary>
public sealed partial class AiWorkflowTests
{
    private const string ImmichKey = "immich-key-0123456789";

    private Receiver? _immich;

    /// <summary>Albums on the fake Immich, by id: name and asset ids.</summary>
    private readonly ConcurrentDictionary<string, (string Name, HashSet<string> Assets)> _immichAlbums = new();

    /// <summary>Uploaded assets by device asset id, so a repeat is a duplicate.</summary>
    private readonly ConcurrentDictionary<string, string> _immichAssets = new();

    private async Task<Receiver> ImmichAsync()
    {
        if (_immich is not null)
        {
            return _immich;
        }
        _immich = await Receiver.StartAsync();
        _immich.Handle = async ctx =>
        {
            if (ctx.Request.Headers["x-api-key"] != ImmichKey)
            {
                ctx.Response.StatusCode = 401;
                await ctx.Response.WriteAsJsonAsync(new { message = "Invalid API key" });
                return;
            }
            var path = ctx.Request.Path.Value!;
            var body = _immich!.Requests.Last().Body;
            switch (ctx.Request.Method, path)
            {
                case ("GET", "/api/users/me"):
                    await ctx.Response.WriteAsJsonAsync(new { id = "u1", name = "Alex", email = "alex@example.com" });
                    return;
                case ("POST", "/api/assets"):
                    var device = System.Text.RegularExpressions.Regex.Match(body, "name=deviceAssetId\r\n\r\n([^\r]+)").Groups[1].Value;
                    var duplicate = _immichAssets.ContainsKey(device);
                    var id = _immichAssets.GetOrAdd(device, _ => Guid.NewGuid().ToString());
                    ctx.Response.StatusCode = duplicate ? 200 : 201;
                    await ctx.Response.WriteAsJsonAsync(new { id, status = duplicate ? "duplicate" : "created" });
                    return;
                case ("GET", "/api/albums"):
                    await ctx.Response.WriteAsJsonAsync(_immichAlbums.Select(a => new { id = a.Key, albumName = a.Value.Name }));
                    return;
                case ("POST", "/api/albums"):
                    var album = JsonNode.Parse(body)!;
                    var albumId = Guid.NewGuid().ToString();
                    _immichAlbums[albumId] = ((string)album["albumName"]!, [.. album["assetIds"]!.AsArray().Select(a => (string)a!)]);
                    ctx.Response.StatusCode = 201;
                    await ctx.Response.WriteAsJsonAsync(new { id = albumId });
                    return;
                case ("PUT", _) when path.StartsWith("/api/albums/", StringComparison.Ordinal) && path.EndsWith("/assets", StringComparison.Ordinal):
                    var target = _immichAlbums[path.Split('/')[3]];
                    var asset = (string)JsonNode.Parse(body)!["ids"]![0]!;
                    var added = target.Assets.Add(asset);
                    await ctx.Response.WriteAsJsonAsync(new[] { new { id = asset, success = added, error = added ? null : "duplicate" } });
                    return;
                default:
                    ctx.Response.StatusCode = 404;
                    return;
            }
        };
        return _immich;
    }

    private async Task<Guid> ImmichConnectionAsync(string key = ImmichKey)
    {
        var server = await ImmichAsync();
        var created = await ApiAsync(HttpMethod.Post, "/api/v1/connections", new
        {
            typeId = "avenvail.immich.server",
            name = $"Immich {Guid.NewGuid():N}"[..14],
            settings = new { url = server.Url, apiKey = key },
        }, HttpStatusCode.Created);
        return created.GetProperty("id").GetGuid();
    }

    [Fact]
    public async Task Immich_lists_each_album_name_once_in_steps_and_template_setup()
    {
        var connection = await ImmichConnectionAsync();
        _immichAlbums["a1"] = ("Trips", []);
        _immichAlbums["a2"] = ("family ", []);
        _immichAlbums["a3"] = ("trips", []);
        _immichAlbums["a4"] = (" ", []);
        _immichAlbums["a5"] = (new string('x', 201), []);

        var albums = await OptionValuesAsync(connection, "albums");
        Assert.Equal(["family", "trips"], albums.Select(a => a.ToLowerInvariant()));
        Assert.Empty(await OptionValuesAsync(connection, "unknown"));

        var refused = await ApiAsync(HttpMethod.Get, $"/api/v1/connections/{await ImmichConnectionAsync("wrong-key-0123456789")}/options/albums", expected: HttpStatusCode.BadGateway);
        Assert.Equal("connection_auth_failed", refused.GetProperty("code").GetString());

        var templates = (await ApiAsync(HttpMethod.Get, "/api/v1/workflow-templates")).GetProperty("items").EnumerateArray()
            .Where(t => t.GetProperty("capabilities").EnumerateArray().Any(c => c.GetString() == "avenvail.immich.photos")).ToList();
        Assert.Equal(2, templates.Count);
        Assert.All(templates, t => Assert.Equal("albums",
            t.GetProperty("inputs").EnumerateArray().Single(i => i.GetProperty("key").GetString() == "album").GetProperty("suggestions").GetProperty("list").GetString()));
        Assert.All(templates, t => Assert.True(t.GetProperty("inputs").EnumerateArray().Single(i => i.GetProperty("key").GetString() == "album").GetProperty("suggestions").GetProperty("ignoreCase").GetBoolean()));
    }

    [Theory]
    [InlineData("{}", null)]
    [InlineData("""[{"albumName":5},"x",{"albumName":"Pets"}]""", "Pets")]
    public async Task Immich_albums_survive_unexpected_answers(string answer, string? names)
    {
        var connection = await ImmichConnectionAsync();
        _immich!.Handle = ctx => RawJsonAsync(ctx, answer);
        await AssertOptionsAsync(connection, "albums", names);
    }

    [Fact]
    public async Task Testing_an_Immich_connection_reads_the_keys_user()
    {
        var good = await ApiAsync(HttpMethod.Post, $"/api/v1/connections/{await ImmichConnectionAsync()}/test");
        Assert.Equal("passed", good.GetProperty("lastTest").GetProperty("status").GetString());
        Assert.Contains("Alex", good.GetProperty("lastTest").GetProperty("checks").EnumerateArray().Single(c => c.GetProperty("id").GetString() == "auth").GetProperty("message").GetString());

        var bad = await ApiAsync(HttpMethod.Post, $"/api/v1/connections/{await ImmichConnectionAsync("wrong-key-0123456789")}/test");
        Assert.Equal("failed", bad.GetProperty("lastTest").GetProperty("status").GetString());
    }

    [Fact]
    public async Task Upload_to_Immich_uploads_once_creates_the_album_and_saves_the_link()
    {
        var connection = await ImmichConnectionAsync();
        var field = (await ApiAsync(HttpMethod.Post, "/api/v1/fields", new { label = "Immich", type = "link" }, HttpStatusCode.Created)).GetProperty("id").GetString();
        var workflow = await WorkflowAsync("Immich", new { connection = new { id = connection }, album = "Screenshots", favorite = true, linkField = new { id = field } }, "avenvail.immich.upload@1");
        var file = await UploadAsync(png: true);

        var run = await StartAsync(workflow, file);
        Assert.Equal("succeeded", run.GetProperty("run").GetProperty("state").GetString());
        var outputs = Outputs(run);
        var asset = outputs.GetProperty("assetId").GetString()!;
        Assert.False(outputs.GetProperty("duplicate").GetBoolean());
        Assert.Equal($"{_immich!.Url.TrimEnd('/')}/photos/{asset}", outputs.GetProperty("url").GetString());
        var album = Assert.Single(_immichAlbums);
        Assert.Equal(("Screenshots", true), (album.Value.Name, album.Value.Assets.Contains(asset)));

        var upload = _immich.Requests.Single(r => r.Path == "/api/assets");
        Assert.Contains($"name=deviceAssetId\r\n\r\navenvail-{file:N}", upload.Body);
        Assert.Contains("name=deviceId\r\n\r\navenvail", upload.Body);
        Assert.Contains("name=isFavorite\r\n\r\ntrue", upload.Body);
        Assert.Contains("name=assetData; filename=pixel.png", upload.Body);

        var detail = await ApiAsync(HttpMethod.Get, $"/api/v1/files/{file}");
        Assert.Equal(outputs.GetProperty("url").GetString(), detail.GetProperty("fields").EnumerateArray().Single(f => f.GetProperty("fieldId").GetString() == field).GetProperty("value").GetString());

        var again = await StartAsync(workflow, file);
        Assert.True(Outputs(again).GetProperty("duplicate").GetBoolean());
        Assert.Equal(asset, Outputs(again).GetProperty("assetId").GetString());
        Assert.Single(_immichAlbums);
    }

    [Fact]
    public async Task Upload_to_Immich_can_move_the_file_to_the_trash()
    {
        var connection = await ImmichConnectionAsync();
        var workflow = await WorkflowAsync("Immich trash", new { connection = new { id = connection }, after = "trash" }, "avenvail.immich.upload@1");
        var file = await UploadAsync(png: true);
        var run = await StartAsync(workflow, file);
        Assert.Equal("succeeded", run.GetProperty("run").GetProperty("state").GetString());
        Assert.Equal("Trashed", await WithDbAsync(db => db.Files.Where(f => f.Id == file).Select(f => f.State.ToString()).SingleAsync()));
    }

    [Fact]
    public async Task Add_to_Immich_album_uses_an_existing_album_or_fails_without_creating_one()
    {
        var connection = await ImmichConnectionAsync();
        _immichAlbums["a1"] = ("Holidays", []);
        var steps = new JsonArray(
            new JsonObject { ["id"] = "upload", ["type"] = "avenvail.immich.upload@1", ["settings"] = JsonSerializer.SerializeToNode(new { connection = new { id = connection } }) },
            new JsonObject { ["id"] = "ai", ["type"] = "avenvail.immich.add-to-album@1", ["settings"] = JsonSerializer.SerializeToNode(new { connection = new { id = connection }, assetId = new { @ref = "steps.upload.assetId" }, album = "holidays", createAlbum = false }) });
        var run = await StartAsync(await WorkflowAsync("Album", steps, new JsonArray(new JsonObject { ["from"] = "upload", ["to"] = "ai" })), await UploadAsync(png: true));
        Assert.Equal("succeeded", run.GetProperty("run").GetProperty("state").GetString());
        Assert.Equal("a1", Outputs(run).GetProperty("albumId").GetString());
        Assert.False(Outputs(run).GetProperty("created").GetBoolean());
        Assert.Single(_immichAlbums["a1"].Assets);

        var missing = await RunAsync(connection, new { connection = new { id = connection }, assetId = Guid.NewGuid().ToString(), album = "Nowhere", createAlbum = false }, "avenvail.immich.add-to-album@1");
        Assert.Equal("immich_album_not_found", Step(missing).GetProperty("errorCode").GetString());

        var calls = _immich!.Requests.Count;
        var invalid = await RunAsync(connection, new { connection = new { id = connection }, assetId = "trash", album = "Holidays" }, "avenvail.immich.add-to-album@1");
        Assert.Equal("immich_asset_invalid", Step(invalid).GetProperty("errorCode").GetString());
        Assert.Equal(calls, _immich.Requests.Count);
    }
}
