using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Avenvail.Api.Data;
using Avenvail.Api.Files;
using Avenvail.Api.Security;
using Avenvail.Plugins;

namespace Avenvail.Tests;

public sealed class ResumableUploadTests : IDisposable
{
    private const int Chunk = 4096;

    private readonly AvenvailFactory _factory = new()
    {
        Settings = new Dictionary<string, string> { ["Avenvail:ResumableUploads:ChunkBytes"] = Chunk.ToString(System.Globalization.CultureInfo.InvariantCulture) },
    };

    public void Dispose() => _factory.Dispose();

    private string StagingDir => Path.Combine(_factory.DataDir, "temp", "uploads");

    private static byte[] Payload(int length)
    {
        var bytes = RandomNumberGenerator.GetBytes(length);
        "%PDF-1.7\n"u8.CopyTo(bytes);
        return bytes;
    }

    private static async Task<JsonElement> Json(HttpResponseMessage response) => await response.Content.ReadFromJsonAsync<JsonElement>();

    private static async Task<string?> Code(HttpResponseMessage response) => (await Json(response)).GetProperty("code").GetString();

    private static async Task<JsonElement> CreateAsync(HttpClient client, string name, long size, Guid? folderId = null)
    {
        var response = await client.PostAsJsonAsync("/api/v1/upload-sessions", new { name, size, folderId });
        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        return await Json(response);
    }

    private static Task<HttpResponseMessage> PatchAsync(HttpClient client, Guid id, long offset, ReadOnlyMemory<byte> bytes)
    {
        var request = new HttpRequestMessage(HttpMethod.Patch, $"/api/v1/upload-sessions/{id}") { Content = new ReadOnlyMemoryContent(bytes) };
        request.Headers.Add("Upload-Offset", offset.ToString(System.Globalization.CultureInfo.InvariantCulture));
        return client.SendAsync(request);
    }

    private static async Task SendAllAsync(HttpClient client, Guid id, byte[] data, long from = 0)
    {
        for (var offset = from; offset < data.Length; offset += Chunk)
        {
            var response = await PatchAsync(client, id, offset, data.AsMemory((int)offset, (int)Math.Min(Chunk, data.Length - offset)));
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        }
    }

    private static Task<HttpResponseMessage> CompleteAsync(HttpClient client, Guid id) =>
        client.PostAsync($"/api/v1/upload-sessions/{id}/complete", null);

    [Fact]
    public async Task Sessions_mark_pastes_and_refuse_unknown_origins()
    {
        var data = "print('hi')\n"u8.ToArray();
        using var client = _factory.TokenClient();
        var bad = await client.PostAsJsonAsync("/api/v1/upload-sessions", new { name = "a.py", size = data.Length, origin = "clipboard" });
        Assert.Equal(HttpStatusCode.BadRequest, bad.StatusCode);

        var response = await client.PostAsJsonAsync("/api/v1/upload-sessions", new { name = "a.py", size = data.Length, origin = "paste" });
        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        var id = (await Json(response)).GetProperty("id").GetGuid();
        await SendAllAsync(client, id, data);
        var fileId = (await Json(await CompleteAsync(client, id))).GetProperty("id").GetGuid();

        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AvenvailDbContext>();
        Assert.Equal(FileOrigins.Paste, (await db.Files.SingleAsync(f => f.Id == fileId)).Origin);
    }

    [Fact]
    public async Task Chunks_assemble_into_one_file_with_a_share_link()
    {
        var data = Payload(Chunk * 2 + 1000);
        using var client = _factory.TokenClient();
        var session = await CreateAsync(client, "report.pdf", data.Length);
        var id = session.GetProperty("id").GetGuid();
        Assert.Equal(0, session.GetProperty("offset").GetInt64());
        Assert.Equal(Chunk, session.GetProperty("chunkSize").GetInt64());

        await SendAllAsync(client, id, data);
        var complete = await CompleteAsync(client, id);

        Assert.Equal(HttpStatusCode.Created, complete.StatusCode);
        var file = await Json(complete);
        Assert.Equal("report.pdf", file.GetProperty("name").GetString());
        Assert.Equal("application/pdf", file.GetProperty("mimeType").GetString());
        Assert.Equal(data.Length, file.GetProperty("size").GetInt64());
        Assert.NotNull(file.GetProperty("shareUrl").GetString());
        Assert.Equal(data, await client.GetByteArrayAsync(new Uri(file.GetProperty("url").GetString()!).PathAndQuery));
        Assert.Empty(Directory.EnumerateFiles(StagingDir));

        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AvenvailDbContext>();
        var blob = await db.Files.Where(f => f.Id == file.GetProperty("id").GetGuid()).Select(f => f.Blob).SingleAsync();
        Assert.Equal(SHA256.HashData(data), blob!.Sha256);
        Assert.Equal(BlobState.Active, blob.State);
    }

    [Fact]
    public async Task Completing_again_returns_the_same_file()
    {
        var data = Payload(100);
        using var client = _factory.TokenClient();
        var id = (await CreateAsync(client, "a.pdf", data.Length)).GetProperty("id").GetGuid();
        await SendAllAsync(client, id, data);
        var first = await Json(await CompleteAsync(client, id));

        var again = await CompleteAsync(client, id);
        var status = await Json(await client.GetAsync($"/api/v1/upload-sessions/{id}"));

        Assert.Equal(HttpStatusCode.OK, again.StatusCode);
        var repeated = await Json(again);
        Assert.Equal(first.GetProperty("id").GetGuid(), repeated.GetProperty("id").GetGuid());
        Assert.Equal(first.GetProperty("deletionUrl").GetString(), repeated.GetProperty("deletionUrl").GetString());
        Assert.Equal("completed", status.GetProperty("state").GetString());
        Assert.Equal(first.GetProperty("id").GetGuid(), status.GetProperty("file").GetProperty("id").GetGuid());
        using var scope = _factory.Services.CreateScope();
        Assert.Equal(1, await scope.ServiceProvider.GetRequiredService<AvenvailDbContext>().Files.CountAsync());
    }

    [Fact]
    public async Task A_chunk_at_the_wrong_offset_is_refused_with_the_offset_to_resume_from()
    {
        var data = Payload(Chunk * 2);
        using var client = _factory.TokenClient();
        var id = (await CreateAsync(client, "a.pdf", data.Length)).GetProperty("id").GetGuid();
        await PatchAsync(client, id, 0, data.AsMemory(0, Chunk));

        var skipped = await PatchAsync(client, id, Chunk + 10, data.AsMemory(Chunk + 10, 10));
        var repeated = await PatchAsync(client, id, 0, data.AsMemory(0, Chunk));

        Assert.Equal(HttpStatusCode.Conflict, skipped.StatusCode);
        Assert.Equal("upload_offset_mismatch", await Code(skipped));
        Assert.Equal(Chunk, (await Json(repeated)).GetProperty("args").GetProperty("offset").GetInt64());
        Assert.Equal(Chunk.ToString(System.Globalization.CultureInfo.InvariantCulture), repeated.Headers.GetValues("Upload-Offset").Single());
    }

    [Fact]
    public async Task Bytes_left_past_the_offset_by_a_dropped_chunk_are_overwritten()
    {
        var data = Payload(Chunk * 2);
        using var client = _factory.TokenClient();
        var id = (await CreateAsync(client, "a.pdf", data.Length)).GetProperty("id").GetGuid();
        await PatchAsync(client, id, 0, data.AsMemory(0, Chunk));
        await using (var staged = File.OpenWrite(Path.Combine(StagingDir, id.ToString("N"))))
        {
            staged.Seek(0, SeekOrigin.End);
            staged.Write(new byte[1500]);
        }

        Assert.Equal(Chunk, (await Json(await client.GetAsync($"/api/v1/upload-sessions/{id}"))).GetProperty("offset").GetInt64());
        await SendAllAsync(client, id, data, from: Chunk);
        var file = await Json(await CompleteAsync(client, id));

        Assert.Equal(data, await client.GetByteArrayAsync(new Uri(file.GetProperty("url").GetString()!).PathAndQuery));
    }

    [Fact]
    public async Task Chunks_are_limited_to_the_chunk_size_and_the_declared_size()
    {
        using var client = _factory.TokenClient();
        var id = (await CreateAsync(client, "a.bin", Chunk * 2 + 100)).GetProperty("id").GetGuid();

        var tooLarge = await PatchAsync(client, id, 0, new byte[Chunk + 1]);
        await PatchAsync(client, id, 0, new byte[Chunk]);
        await PatchAsync(client, id, Chunk, new byte[Chunk]);
        var pastEnd = await PatchAsync(client, id, Chunk * 2, new byte[200]);

        Assert.Equal(HttpStatusCode.RequestEntityTooLarge, tooLarge.StatusCode);
        Assert.Equal("chunk_too_large", await Code(tooLarge));
        Assert.Equal(HttpStatusCode.BadRequest, pastEnd.StatusCode);
        Assert.Equal("chunk_past_end", await Code(pastEnd));
        Assert.Equal(Chunk * 2, (await Json(await client.GetAsync($"/api/v1/upload-sessions/{id}"))).GetProperty("offset").GetInt64());
    }

    [Fact]
    public async Task Missing_offset_header_is_refused()
    {
        using var client = _factory.TokenClient();
        var id = (await CreateAsync(client, "a.bin", 10)).GetProperty("id").GetGuid();

        var response = await client.PatchAsync($"/api/v1/upload-sessions/{id}", new ByteArrayContent(new byte[10]));

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Equal("upload_offset_required", await Code(response));
    }

    [Fact]
    public async Task Completing_before_every_byte_arrives_is_refused()
    {
        using var client = _factory.TokenClient();
        var id = (await CreateAsync(client, "a.bin", 100)).GetProperty("id").GetGuid();
        await PatchAsync(client, id, 0, new byte[60]);

        var response = await CompleteAsync(client, id);

        Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
        var problem = await Json(response);
        Assert.Equal("upload_incomplete", problem.GetProperty("code").GetString());
        Assert.Equal(60, problem.GetProperty("args").GetProperty("offset").GetInt64());
    }

    [Fact]
    public async Task Sessions_over_the_upload_limit_are_refused()
    {
        using var client = _factory.TokenClient();

        var response = await client.PostAsJsonAsync("/api/v1/upload-sessions", new { name = "big.bin", size = _factory.MaxUploadBytes + 1 });

        Assert.Equal(HttpStatusCode.RequestEntityTooLarge, response.StatusCode);
        Assert.Equal("upload_too_large", await Code(response));
    }

    [Fact]
    public async Task Empty_files_complete_without_chunks()
    {
        using var client = _factory.TokenClient();
        var id = (await CreateAsync(client, "empty.txt", 0)).GetProperty("id").GetGuid();

        var response = await CompleteAsync(client, id);

        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        Assert.Equal(0, (await Json(response)).GetProperty("size").GetInt64());
    }

    [Fact]
    public async Task Sessions_belong_to_their_owner()
    {
        using var client = _factory.TokenClient();
        var id = (await CreateAsync(client, "a.bin", 10)).GetProperty("id").GetGuid();
        var other = _factory.CreateUser("other");
        using var stranger = _factory.TokenClient(_factory.IssueToken(other, AvenvailClaims.UploadCreate));

        Assert.Equal(HttpStatusCode.NotFound, (await stranger.GetAsync($"/api/v1/upload-sessions/{id}")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await PatchAsync(stranger, id, 0, new byte[10])).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await CompleteAsync(stranger, id)).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await stranger.DeleteAsync($"/api/v1/upload-sessions/{id}")).StatusCode);
        Assert.Empty((await Json(await stranger.GetAsync("/api/v1/upload-sessions"))).GetProperty("items").EnumerateArray());
        Assert.Single((await Json(await client.GetAsync("/api/v1/upload-sessions"))).GetProperty("items").EnumerateArray());
    }

    [Fact]
    public async Task Canceling_removes_the_session_and_its_bytes()
    {
        using var client = _factory.TokenClient();
        var id = (await CreateAsync(client, "a.bin", 100)).GetProperty("id").GetGuid();
        await PatchAsync(client, id, 0, new byte[50]);

        var response = await client.DeleteAsync($"/api/v1/upload-sessions/{id}");

        Assert.Equal(HttpStatusCode.NoContent, response.StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await client.GetAsync($"/api/v1/upload-sessions/{id}")).StatusCode);
        Assert.Empty(Directory.EnumerateFiles(StagingDir));
    }

    [Fact]
    public async Task Browser_uploads_are_private_and_go_into_the_chosen_folder()
    {
        var cookie = await _factory.LoginAsync();
        using var client = _factory.AnonymousClient();
        async Task<HttpResponseMessage> Send(HttpMethod method, string path, HttpContent? content = null, long? offset = null)
        {
            var request = AvenvailFactory.SameOrigin(method, path, content, cookie);
            if (offset is { } o)
            {
                request.Headers.Add("Upload-Offset", o.ToString(System.Globalization.CultureInfo.InvariantCulture));
            }
            return await client.SendAsync(request);
        }
        var folder = await Json(await Send(HttpMethod.Post, "/api/v1/folders", JsonContent.Create(new { name = "Docs" })));
        var folderId = folder.GetProperty("id").GetGuid();
        var data = Payload(Chunk + 5);

        var session = await Json(await Send(HttpMethod.Post, "/api/v1/upload-sessions", JsonContent.Create(new { name = "a.pdf", size = data.Length, folderId })));
        var id = session.GetProperty("id").GetGuid();
        await Send(HttpMethod.Patch, $"/api/v1/upload-sessions/{id}", new ByteArrayContent(data, 0, Chunk), 0);
        await Send(HttpMethod.Patch, $"/api/v1/upload-sessions/{id}", new ByteArrayContent(data, Chunk, 5), Chunk);
        var file = await Json(await Send(HttpMethod.Post, $"/api/v1/upload-sessions/{id}/complete"));

        Assert.Equal(JsonValueKind.Null, file.GetProperty("shareUrl").ValueKind);
        var detail = await Json(await Send(HttpMethod.Get, $"/api/v1/files/{file.GetProperty("id")}"));
        Assert.Equal(folderId, detail.GetProperty("folderId").GetGuid());
    }

    [Fact]
    public async Task Cleanup_removes_expired_sessions_and_orphaned_bytes()
    {
        using var client = _factory.TokenClient();
        var live = (await CreateAsync(client, "live.bin", 10)).GetProperty("id").GetGuid();
        var stale = (await CreateAsync(client, "stale.bin", 10)).GetProperty("id").GetGuid();
        await PatchAsync(client, stale, 0, new byte[5]);
        var orphan = Path.Combine(StagingDir, Guid.CreateVersion7().ToString("N"));
        await File.WriteAllBytesAsync(orphan, new byte[3]);
        File.SetLastWriteTimeUtc(orphan, DateTime.UtcNow.AddHours(-2));

        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AvenvailDbContext>();
        await db.UploadSessions.Where(s => s.Id == stale).ExecuteUpdateAsync(s => s.SetProperty(x => x.ExpiresAt, DateTime.UtcNow.AddMinutes(-1)));
        await scope.ServiceProvider.GetRequiredService<PruneUploadSessionsJob>()
            .RunAsync(new JobContext(Guid.NewGuid(), PruneUploadSessionsJob.Type, "{}", 1, 3), CancellationToken.None);

        Assert.Equal([live], await db.UploadSessions.Select(s => s.Id).ToListAsync());
        Assert.Equal([live.ToString("N")], Directory.EnumerateFiles(StagingDir).Select(Path.GetFileName));
        Assert.Equal(HttpStatusCode.NotFound, (await client.GetAsync($"/api/v1/upload-sessions/{stale}")).StatusCode);
    }

    [Fact]
    public async Task Expired_sessions_cannot_be_resumed()
    {
        using var client = _factory.TokenClient();
        var id = (await CreateAsync(client, "a.bin", 10)).GetProperty("id").GetGuid();
        using (var scope = _factory.Services.CreateScope())
        {
            await scope.ServiceProvider.GetRequiredService<AvenvailDbContext>().UploadSessions
                .ExecuteUpdateAsync(s => s.SetProperty(x => x.ExpiresAt, DateTime.UtcNow.AddMinutes(-1)));
        }

        Assert.Equal(HttpStatusCode.NotFound, (await PatchAsync(client, id, 0, new byte[10])).StatusCode);
    }
}
