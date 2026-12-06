using System.Collections.Concurrent;
using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using Avenvail.Api.Data;

namespace Avenvail.Tests;

/// <summary>The WebDAV connection and the Copy and Move to WebDAV steps, against a fake WebDAV server.</summary>
public sealed partial class AiWorkflowTests
{
    private Receiver? _dav;

    /// <summary>Folders and files on the fake server, by decoded path.</summary>
    private readonly ConcurrentDictionary<string, bool> _davItems = new(StringComparer.Ordinal) { ["/dav/"] = true };

    private async Task<Receiver> WebDavServerAsync()
    {
        if (_dav is not null)
        {
            return _dav;
        }
        _dav = await Receiver.StartAsync();
        _dav.Handle = ctx =>
        {
            var expected = "Basic " + Convert.ToBase64String(Encoding.UTF8.GetBytes("alex:app-password"));
            if (ctx.Request.Headers.Authorization != expected)
            {
                ctx.Response.StatusCode = 401;
                return Task.CompletedTask;
            }
            var path = Uri.UnescapeDataString(ctx.Request.Path.Value!);
            var exists = _davItems.ContainsKey(path);
            ctx.Response.StatusCode = ctx.Request.Method switch
            {
                "PROPFIND" => exists ? 207 : 404,
                "MKCOL" when exists => 405,
                "MKCOL" => _davItems.TryAdd(path, true) ? 201 : 405,
                "HEAD" => exists ? 200 : 404,
                "PUT" when exists && ctx.Request.Headers.IfNoneMatch == "*" => 412,
                "PUT" => Put(path, exists),
                _ => 405,
            };
            if (ctx.Request.Method == "HEAD" && exists)
            {
                ctx.Response.ContentLength = 50L * 1024 * 1024;
            }
            return Task.CompletedTask;
        };
        return _dav;

        int Put(string path, bool exists)
        {
            var parent = path[..(path.LastIndexOf('/') + 1)];
            if (!_davItems.ContainsKey(parent))
            {
                return 409;
            }
            _davItems[path] = false;
            return exists ? 204 : 201;
        }
    }

    private async Task<Guid> WebDavConnectionAsync(string password = "app-password", string folder = "dav/")
    {
        var server = await WebDavServerAsync();
        var created = await ApiAsync(HttpMethod.Post, "/api/v1/connections", new
        {
            typeId = "avenvail.webdav.server",
            presetId = "nextcloud",
            name = $"Cloud {Guid.NewGuid():N}"[..14],
            settings = new { url = $"{server.Url.TrimEnd('/')}/{folder}", username = "alex", password },
        }, HttpStatusCode.Created);
        return created.GetProperty("id").GetGuid();
    }

    private async Task<(JsonElement Run, Guid File)> WebDavRunAsync(string type, object settings)
    {
        var workflow = await WorkflowAsync($"DAV {Guid.NewGuid():N}"[..12], settings, type);
        var file = await UploadAsync();
        return (await StartAsync(workflow, file), file);
    }

    [Fact]
    public async Task WebDAV_connections_are_listed_under_storage_with_presets()
    {
        var types = await ApiAsync(HttpMethod.Get, "/api/v1/connection-types");
        var dav = types.GetProperty("items").EnumerateArray().Single(t => t.GetProperty("id").GetString() == "avenvail.webdav.server");
        Assert.Equal("storage", dav.GetProperty("category").GetString());
        Assert.Equal(["nextcloud", "owncloud", "synology", "webdav"], dav.GetProperty("presets").EnumerateArray().Select(p => p.GetProperty("id").GetString()));
    }

    [Fact]
    public async Task Testing_a_WebDAV_connection_reads_the_folder_and_checks_the_password()
    {
        var good = await ApiAsync(HttpMethod.Post, $"/api/v1/connections/{await WebDavConnectionAsync()}/test");
        Assert.Equal("passed", good.GetProperty("lastTest").GetProperty("status").GetString());
        Assert.Equal("PROPFIND", _dav!.Requests.Last().Method);
        Assert.Equal("0", _dav.Requests.Last().Headers["Depth"]);

        var badPassword = await ApiAsync(HttpMethod.Post, $"/api/v1/connections/{await WebDavConnectionAsync(password: "wrong")}/test");
        Assert.Equal("failed", badPassword.GetProperty("lastTest").GetProperty("checks").EnumerateArray().Single(c => c.GetProperty("id").GetString() == "auth").GetProperty("status").GetString());

        var missing = await ApiAsync(HttpMethod.Post, $"/api/v1/connections/{await WebDavConnectionAsync(folder: "nowhere/")}/test");
        Assert.Equal("failed", missing.GetProperty("lastTest").GetProperty("checks").EnumerateArray().Single(c => c.GetProperty("id").GetString() == "model").GetProperty("status").GetString());
    }

    [Fact]
    public async Task Copy_to_WebDAV_creates_folders_and_streams_the_file()
    {
        var connection = await WebDavConnectionAsync();
        var (run, file) = await WebDavRunAsync("avenvail.webdav.copy@1", new { connection = new { id = connection }, folder = "Uploads / 2026", name = new { template = "{{ subject.name | upper }}" } });
        Assert.Equal("succeeded", run.GetProperty("run").GetProperty("state").GetString());
        var outputs = Outputs(run);
        Assert.Equal("/Uploads/2026/HELLO.TXT", outputs.GetProperty("path").GetString());
        Assert.EndsWith("/dav/Uploads/2026/HELLO.TXT", outputs.GetProperty("url").GetString());
        Assert.True(outputs.GetProperty("written").GetBoolean());

        Assert.True(_davItems.ContainsKey("/dav/Uploads/"));
        Assert.True(_davItems.ContainsKey("/dav/Uploads/2026/"));
        var put = _dav!.Requests.Single(r => r.Method == "PUT");
        Assert.Equal("hello", put.Body);
        Assert.Equal("*", put.Headers["If-None-Match"]);
        Assert.StartsWith("text/plain", put.Headers["Content-Type"]);
        Assert.Equal("Active", await WithDbAsync(db => db.Files.Where(f => f.Id == file).Select(f => f.State.ToString()).SingleAsync()));
    }

    [Fact]
    public async Task Copy_to_WebDAV_numbers_leaves_or_fails_on_a_taken_name()
    {
        var connection = await WebDavConnectionAsync();
        _davItems["/dav/hello.txt"] = false;
        _davItems["/dav/hello (2).txt"] = false;

        var (renamed, _) = await WebDavRunAsync("avenvail.webdav.copy@1", new { connection = new { id = connection } });
        Assert.Equal("/hello (3).txt", Outputs(renamed).GetProperty("path").GetString());

        var (left, _) = await WebDavRunAsync("avenvail.webdav.copy@1", new { connection = new { id = connection }, onConflict = "skip" });
        Assert.False(Outputs(left).GetProperty("written").GetBoolean());
        Assert.Equal("/hello.txt", Outputs(left).GetProperty("path").GetString());

        var (failed, _) = await WebDavRunAsync("avenvail.webdav.copy@1", new { connection = new { id = connection }, onConflict = "fail" });
        Assert.Equal("webdav_file_exists", Step(failed).GetProperty("errorCode").GetString());

        var (replaced, _) = await WebDavRunAsync("avenvail.webdav.copy@1", new { connection = new { id = connection }, onConflict = "replace" });
        Assert.Equal("/hello.txt", Outputs(replaced).GetProperty("path").GetString());
        Assert.False(_dav!.Requests.Last().Headers.ContainsKey("If-None-Match"));
    }

    [Fact]
    public async Task Move_to_WebDAV_trashes_the_file_only_after_it_is_stored()
    {
        var connection = await WebDavConnectionAsync();
        var (moved, file) = await WebDavRunAsync("avenvail.webdav.move@1", new { connection = new { id = connection }, folder = "Archive" });
        Assert.Equal("succeeded", moved.GetProperty("run").GetProperty("state").GetString());
        Assert.Equal("Trashed", await WithDbAsync(db => db.Files.Where(f => f.Id == file).Select(f => f.State.ToString()).SingleAsync()));

        var broken = await WebDavConnectionAsync(password: "wrong");
        var (failed, kept) = await WebDavRunAsync("avenvail.webdav.move@1", new { connection = new { id = broken } });
        Assert.NotEqual("succeeded", failed.GetProperty("run").GetProperty("state").GetString());
        Assert.Equal("Active", await WithDbAsync(db => db.Files.Where(f => f.Id == kept).Select(f => f.State.ToString()).SingleAsync()));
    }

    [Fact]
    public async Task Move_to_WebDAV_keeps_the_file_when_it_leaves_an_existing_one()
    {
        var connection = await WebDavConnectionAsync();
        _davItems["/dav/hello.txt"] = false;
        var (left, file) = await WebDavRunAsync("avenvail.webdav.move@1", new { connection = new { id = connection }, onConflict = "skip" });
        Assert.False(Outputs(left).GetProperty("written").GetBoolean());
        Assert.Equal("Active", await WithDbAsync(db => db.Files.Where(f => f.Id == file).Select(f => f.State.ToString()).SingleAsync()));
    }

    [Fact]
    public async Task WebDAV_folders_and_names_cannot_climb_out_of_the_connection_folder()
    {
        var connection = await WebDavConnectionAsync();
        var (run, _) = await WebDavRunAsync("avenvail.webdav.copy@1", new { connection = new { id = connection }, folder = "../secrets" });
        Assert.Equal("input_invalid", Step(run).GetProperty("errorCode").GetString());
        var (named, _) = await WebDavRunAsync("avenvail.webdav.copy@1", new { connection = new { id = connection }, name = "a/b.txt" });
        Assert.Equal("input_invalid", Step(named).GetProperty("errorCode").GetString());
        Assert.DoesNotContain(_dav!.Requests, r => r.Method == "PUT");
    }
}
