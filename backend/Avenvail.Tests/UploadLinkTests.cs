using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Avenvail.Api.Data;
using Avenvail.Api.Files;
using Avenvail.Api.Imports;
using Avenvail.Api.Security;
using Avenvail.Api.Sharing;

namespace Avenvail.Tests;

/// <summary>Upload requests: links that let people without an account send files to the owner.</summary>
public sealed class UploadLinkTests
{
    private static async Task<JsonElement> CreateAsync(HttpClient owner, object body)
    {
        var response = await owner.PostAsJsonAsync("/api/v1/upload-links", body);
        Assert.True(response.StatusCode == HttpStatusCode.Created, await response.Content.ReadAsStringAsync());
        return await response.Content.ReadFromJsonAsync<JsonElement>();
    }

    private static string PathOf(JsonElement link) => new Uri(link.GetProperty("url").GetString()!).AbsolutePath;

    private static MultipartFormDataContent Files(params (string Name, string Text)[] files)
    {
        var form = new MultipartFormDataContent();
        foreach (var (name, text) in files)
        {
            form.Add(new ByteArrayContent(Encoding.UTF8.GetBytes(text)), "file", name);
        }
        return form;
    }

    private static async Task<List<StoredFile>> FilesAsync(AvenvailFactory factory)
    {
        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AvenvailDbContext>();
        return await db.Files.AsNoTracking().Include(f => f.Shares).OrderBy(f => f.CreatedAt).ToListAsync();
    }

    private static async Task<JsonElement> ListedAsync(HttpClient owner, string id) =>
        (await owner.GetFromJsonAsync<JsonElement>("/api/v1/upload-links")).GetProperty("items").EnumerateArray().Single(i => i.GetProperty("id").GetString() == id);

    [Fact]
    public async Task Uploads_land_privately_in_the_chosen_folder()
    {
        await using var factory = new AvenvailFactory();
        using var owner = factory.TokenClient(factory.IssueToken([.. AvenvailClaims.AllScopes]));
        using var anon = factory.AnonymousClient();
        var folder = await (await owner.PostAsJsonAsync("/api/v1/folders", new { name = "From Alex" })).Content.ReadFromJsonAsync<JsonElement>();
        var link = await CreateAsync(owner, new { title = "Tax papers for 2026", message = "Anything from the bank, please.\nThanks!", folderId = folder.GetProperty("id").GetString() });
        var path = PathOf(link);
        Assert.StartsWith("/u/", path, StringComparison.Ordinal);

        var page = await anon.GetAsync(path);
        Assert.Equal(HttpStatusCode.OK, page.StatusCode);
        var html = await page.Content.ReadAsStringAsync();
        Assert.Contains("<h1>Tax papers for 2026</h1>", html, StringComparison.Ordinal);
        Assert.Contains("enctype=\"multipart/form-data\"", html, StringComparison.Ordinal);
        Assert.Contains("default-src 'none'", page.Headers.GetValues("Content-Security-Policy").Single(), StringComparison.Ordinal);

        var sent = await anon.PostAsync(path, Files(("statement.txt", "balance"), ("../../evil.txt", "x")));
        Assert.Equal(HttpStatusCode.OK, sent.StatusCode);
        Assert.Contains("2 files sent", await sent.Content.ReadAsStringAsync(), StringComparison.Ordinal);

        var files = await FilesAsync(factory);
        Assert.Equal(["statement.txt", "evil.txt"], files.Select(f => f.DisplayName));
        Assert.All(files, f =>
        {
            Assert.Equal(folder.GetProperty("id").GetGuid(), f.FolderId);
            Assert.Empty(f.Shares);
            Assert.Equal(factory.AdminId(), f.OwnerId);
        });
        var listed = await ListedAsync(owner, link.GetProperty("id").GetString()!);
        Assert.Equal(2, listed.GetProperty("files").GetInt32());
        Assert.Equal(8, listed.GetProperty("bytes").GetInt64());
        Assert.Equal(0, listed.GetProperty("arriving").GetInt32());
        Assert.NotEqual(JsonValueKind.Null, listed.GetProperty("lastUsedAt").ValueKind);
    }

    [Fact]
    public async Task File_limits_hold_across_and_within_requests()
    {
        await using var factory = new AvenvailFactory();
        using var owner = factory.TokenClient(factory.IssueToken([.. AvenvailClaims.AllScopes]));
        using var anon = factory.AnonymousClient();
        var link = await CreateAsync(owner, new { title = "Two files", maxFiles = 2 });
        var path = PathOf(link);

        Assert.Contains("2 more files accepted", await anon.GetStringAsync(path), StringComparison.Ordinal);
        Assert.Equal(HttpStatusCode.OK, (await anon.PostAsync(path, Files(("a.txt", "a")))).StatusCode);
        var second = await anon.PostAsync(path, Files(("b.txt", "b"), ("c.txt", "c")));
        Assert.Equal(HttpStatusCode.OK, second.StatusCode);
        var html = await second.Content.ReadAsStringAsync();
        Assert.Contains("1 file sent", html, StringComparison.Ordinal);
        Assert.Contains("role=\"alert\"", html, StringComparison.Ordinal);

        Assert.Equal(HttpStatusCode.Gone, (await anon.GetAsync(path)).StatusCode);
        Assert.Equal(HttpStatusCode.Gone, (await anon.PostAsync(path, Files(("d.txt", "d")))).StatusCode);
        Assert.Equal(["a.txt", "b.txt"], (await FilesAsync(factory)).Select(f => f.DisplayName));
        Assert.False((await ListedAsync(owner, link.GetProperty("id").GetString()!)).GetProperty("active").GetBoolean());
    }

    [Fact]
    public async Task Files_over_the_size_limit_are_refused_and_not_counted()
    {
        await using var factory = new AvenvailFactory();
        using var owner = factory.TokenClient(factory.IssueToken([.. AvenvailClaims.AllScopes]));
        using var anon = factory.AnonymousClient();
        var link = await CreateAsync(owner, new { title = "Small", maxFiles = 1, maxFileBytes = 10 });
        var path = PathOf(link);

        var refused = await anon.PostAsync(path, Files(("big.txt", new string('x', 11))));
        Assert.Equal(HttpStatusCode.UnprocessableEntity, refused.StatusCode);
        Assert.Contains("larger than 10 bytes", await refused.Content.ReadAsStringAsync(), StringComparison.Ordinal);
        Assert.Empty(await FilesAsync(factory));
        Assert.Equal(0, (await ListedAsync(owner, link.GetProperty("id").GetString()!)).GetProperty("files").GetInt32());

        Assert.Equal(HttpStatusCode.OK, (await anon.PostAsync(path, Files(("ok.txt", "0123456789")))).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await anon.PostAsync(PathOf(await CreateAsync(owner, new { title = "Empty" })), new FormUrlEncodedContent([]))).StatusCode);
    }

    [Fact]
    public async Task The_total_size_limit_shrinks_each_file_and_closes_the_link()
    {
        await using var factory = new AvenvailFactory();
        using var owner = factory.TokenClient(factory.IssueToken([.. AvenvailClaims.AllScopes]));
        using var anon = factory.AnonymousClient();
        var link = await CreateAsync(owner, new { title = "Budget", maxTotalBytes = 10 });
        Assert.Equal(10, link.GetProperty("maxTotalBytes").GetInt64());
        var path = PathOf(link);
        var opened = await anon.GetStringAsync(path);
        Assert.Contains("10 bytes left in total", opened, StringComparison.Ordinal);
        Assert.Contains("Up to 10 bytes each", opened, StringComparison.Ordinal);

        var first = await anon.PostAsync(path, Files(("a.txt", "123456"), ("b.txt", "12345")));
        Assert.Equal(HttpStatusCode.OK, first.StatusCode);
        var html = await first.Content.ReadAsStringAsync();
        Assert.Contains("1 file sent", html, StringComparison.Ordinal);
        Assert.Contains("larger than the 4 bytes this link has room for", html, StringComparison.Ordinal);
        Assert.Contains("4 bytes left in total", await anon.GetStringAsync(path), StringComparison.Ordinal);

        Assert.Equal(HttpStatusCode.OK, (await anon.PostAsync(path, Files(("c.txt", "1234")))).StatusCode);
        Assert.Equal(HttpStatusCode.Gone, (await anon.GetAsync(path)).StatusCode);
        Assert.Equal(HttpStatusCode.Gone, (await anon.PostAsync(path, Files(("d.txt", "1")))).StatusCode);
        Assert.Equal(["a.txt", "c.txt"], (await FilesAsync(factory)).Select(f => f.DisplayName));
        var listed = await ListedAsync(owner, link.GetProperty("id").GetString()!);
        Assert.Equal(10, listed.GetProperty("bytes").GetInt64());
        Assert.False(listed.GetProperty("active").GetBoolean());
    }

    [Fact]
    public async Task Files_still_arriving_hold_their_share_of_the_total()
    {
        await using var factory = new AvenvailFactory();
        using var owner = factory.TokenClient(factory.IssueToken([.. AvenvailClaims.AllScopes]));
        using var anon = factory.AnonymousClient();
        var link = await CreateAsync(owner, new { title = "Held", maxTotalBytes = 10, maxFileBytes = 6 });
        var id = link.GetProperty("id").GetGuid();

        var held = await WithDbAsync(factory, async db => await UploadLinkReceipts.ReserveAsync(db, await db.UploadLinks.SingleAsync(u => u.Id == id), 6, default));
        Assert.Equal(6, held.Budget);
        var second = await WithDbAsync(factory, async db => await UploadLinkReceipts.ReserveAsync(db, await db.UploadLinks.SingleAsync(u => u.Id == id), 6, default));
        Assert.Equal(4, second.Budget);

        var busy = await anon.PostAsync(PathOf(link), Files(("late.txt", "x")));
        Assert.Equal(HttpStatusCode.UnprocessableEntity, busy.StatusCode);
        Assert.Contains("files still arriving", await busy.Content.ReadAsStringAsync(), StringComparison.Ordinal);

        Assert.True(await WithDbAsync(factory, db => UploadLinkReceipts.ReleaseAsync(db, held.Receipt!.Id, default)));
        Assert.Equal(HttpStatusCode.OK, (await anon.PostAsync(PathOf(link), Files(("late.txt", "x")))).StatusCode);
    }

    [Fact]
    public async Task A_file_squeezed_out_by_files_still_arriving_can_be_sent_again_later()
    {
        await using var factory = new AvenvailFactory();
        using var owner = factory.TokenClient(factory.IssueToken([.. AvenvailClaims.AllScopes]));
        using var anon = factory.AnonymousClient();
        var link = await CreateAsync(owner, new { title = "Partly held", maxTotalBytes = 10, maxFileBytes = 6 });
        var id = link.GetProperty("id").GetGuid();
        var held = await WithDbAsync(factory, async db => await UploadLinkReceipts.ReserveAsync(db, await db.UploadLinks.SingleAsync(u => u.Id == id), 6, default));

        var squeezed = await anon.PostAsync(PathOf(link), Files(("five.txt", "12345")));
        Assert.Equal(HttpStatusCode.UnprocessableEntity, squeezed.StatusCode);
        var html = await squeezed.Content.ReadAsStringAsync();
        Assert.Contains("other files are still arriving", html, StringComparison.Ordinal);
        Assert.DoesNotContain("has room for", html, StringComparison.Ordinal);

        Assert.True(await WithDbAsync(factory, db => UploadLinkReceipts.ReleaseAsync(db, held.Receipt!.Id, default)));
        Assert.Equal(HttpStatusCode.OK, (await anon.PostAsync(PathOf(link), Files(("five.txt", "12345")))).StatusCode);
        Assert.Contains("Up to 5 bytes each", await anon.GetStringAsync(PathOf(link)), StringComparison.Ordinal);
    }

    [Fact]
    public async Task Concurrent_uploads_cannot_pass_the_total_size_limit()
    {
        await using var factory = new AvenvailFactory();
        using var owner = factory.TokenClient(factory.IssueToken([.. AvenvailClaims.AllScopes]));
        using var anon = factory.AnonymousClient();
        var link = await CreateAsync(owner, new { title = "Race", maxTotalBytes = 5 });
        var path = PathOf(link);

        await Task.WhenAll(Enumerable.Range(0, 6).Select(i => anon.PostAsync(path, Files(($"{i}.txt", "xx")))));

        var total = await WithDbAsync(factory, db => db.UploadLinkReceipts.SumAsync(r => r.Bytes));
        Assert.InRange(total, 2, 5);
        Assert.Equal(total, (await FilesAsync(factory)).Sum(f => f.Size));
    }

    [Fact]
    public async Task Revoked_expired_and_disabled_links_take_nothing()
    {
        await using var factory = new AvenvailFactory();
        using var owner = factory.TokenClient(factory.IssueToken([.. AvenvailClaims.AllScopes]));
        using var anon = factory.AnonymousClient();
        var revoked = await CreateAsync(owner, new { title = "Revoked" });
        Assert.Equal(HttpStatusCode.NoContent, (await owner.DeleteAsync($"/api/v1/upload-links/{revoked.GetProperty("id").GetString()}")).StatusCode);
        var expired = await CreateAsync(owner, new { title = "Expired", expiresAt = DateTime.UtcNow.AddHours(1) });
        using (var scope = factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AvenvailDbContext>();
            var id = expired.GetProperty("id").GetGuid();
            await db.UploadLinks.Where(u => u.Id == id).ExecuteUpdateAsync(s => s.SetProperty(u => u.ExpiresAt, DateTime.UtcNow.AddSeconds(-1)));
        }

        foreach (var link in new[] { revoked, expired })
        {
            Assert.Equal(HttpStatusCode.NotFound, (await anon.GetAsync(PathOf(link))).StatusCode);
            Assert.Equal(HttpStatusCode.NotFound, (await anon.PostAsync(PathOf(link), Files(("a.txt", "a")))).StatusCode);
        }
        Assert.Equal(HttpStatusCode.NotFound, (await anon.GetAsync("/u/" + new string('A', 43))).StatusCode);
        Assert.Empty(await FilesAsync(factory));
    }

    [Fact]
    public async Task Uploads_are_rate_limited_per_address()
    {
        await using var factory = new AvenvailFactory();
        using var owner = factory.TokenClient(factory.IssueToken([.. AvenvailClaims.AllScopes]));
        using var anon = factory.AnonymousClient();
        var path = PathOf(await CreateAsync(owner, new { title = "Busy" }));
        for (var i = 0; i < UploadLinkEndpoints.RequestsPerMinute; i++)
        {
            Assert.Equal(HttpStatusCode.OK, (await anon.PostAsync(path, Files(($"{i}.txt", "x")))).StatusCode);
        }
        Assert.Equal(HttpStatusCode.TooManyRequests, (await anon.PostAsync(path, Files(("late.txt", "x")))).StatusCode);
    }

    [Theory]
    [InlineData("{\"title\":\"\"}")]
    [InlineData("{\"title\":\"x\",\"maxFiles\":0}")]
    [InlineData("{\"title\":\"x\",\"maxFileBytes\":0}")]
    [InlineData("{\"title\":\"x\",\"maxFileBytes\":999999999999}")]
    [InlineData("{\"title\":\"x\",\"maxTotalBytes\":0}")]
    [InlineData("{\"title\":\"x\",\"expiresAt\":\"2020-01-01T00:00:00Z\"}")]
    [InlineData("{\"title\":\"x\",\"folderId\":\"0195f0a0-0000-7000-8000-000000000000\"}")]
    [InlineData("{\"title\":\"x\",\"fileTypes\":[\"png\"]}")]
    public async Task Invalid_requests_are_refused(string body)
    {
        await using var factory = new AvenvailFactory();
        using var owner = factory.TokenClient(factory.IssueToken([.. AvenvailClaims.AllScopes]));
        var response = await owner.PostAsync("/api/v1/upload-links", new StringContent(body, Encoding.UTF8, "application/json"));
        Assert.True(response.StatusCode is HttpStatusCode.BadRequest or HttpStatusCode.NotFound, response.StatusCode.ToString());
    }

    [Fact]
    public async Task Other_users_cannot_see_or_revoke_a_link()
    {
        await using var factory = new AvenvailFactory();
        using var owner = factory.TokenClient(factory.IssueToken([.. AvenvailClaims.AllScopes]));
        var link = await CreateAsync(owner, new { title = "Mine" });
        var otherId = factory.CreateUser("other");
        using var other = factory.TokenClient(factory.IssueToken(otherId, [.. AvenvailClaims.AllScopes]));
        Assert.Empty((await other.GetFromJsonAsync<JsonElement>("/api/v1/upload-links")).GetProperty("items").EnumerateArray());
        Assert.Equal(HttpStatusCode.NotFound, (await other.DeleteAsync($"/api/v1/upload-links/{link.GetProperty("id").GetString()}")).StatusCode);
    }

    private static async Task<T> WithDbAsync<T>(AvenvailFactory factory, Func<AvenvailDbContext, Task<T>> action)
    {
        using var scope = factory.Services.CreateScope();
        return await action(scope.ServiceProvider.GetRequiredService<AvenvailDbContext>());
    }

    private static readonly byte[] Png = [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A, 0, 0, 0, 13, 0x49, 0x48, 0x44, 0x52];

    [Fact]
    public async Task Only_the_chosen_file_types_are_kept()
    {
        await using var factory = new AvenvailFactory();
        using var owner = factory.TokenClient(factory.IssueToken([.. AvenvailClaims.AllScopes]));
        using var anon = factory.AnonymousClient();
        var link = await CreateAsync(owner, new { title = "Photos", maxFiles = 5, fileTypes = new[] { " Image ", "application/pdf" } });
        Assert.Equal(["image", "application/pdf"], link.GetProperty("fileTypes").EnumerateArray().Select(t => t.GetString()));
        var path = PathOf(link);

        var page = await anon.GetStringAsync(path);
        Assert.Contains("accept=\"image/*,application/pdf\"", page, StringComparison.Ordinal);
        Assert.Contains("Only images, application/pdf", page, StringComparison.Ordinal);

        var form = Files(("notes.txt", "hello"));
        form.Add(new ByteArrayContent(Png), "file", "photo.png");
        var sent = await anon.PostAsync(path, form);
        var html = await sent.Content.ReadAsStringAsync();
        Assert.Equal(HttpStatusCode.OK, sent.StatusCode);
        Assert.Contains("1 file sent", html, StringComparison.Ordinal);
        Assert.Contains("Not sent: notes.txt. This link only takes images, application/pdf.", html, StringComparison.Ordinal);

        Assert.Equal(["photo.png"], (await FilesAsync(factory)).Select(f => f.DisplayName));
        var listed = await ListedAsync(owner, link.GetProperty("id").GetString()!);
        Assert.Equal(1, listed.GetProperty("files").GetInt32());
        Assert.Equal(1, await WithDbAsync(factory, db => db.UploadLinks.Select(u => u.FileCount).SingleAsync()));
        Assert.Single(factory.StoredObjects(), f => !f.Contains(".staging", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Concurrent_uploads_cannot_pass_the_last_slot()
    {
        await using var factory = new AvenvailFactory();
        using var owner = factory.TokenClient(factory.IssueToken([.. AvenvailClaims.AllScopes]));
        using var anon = factory.AnonymousClient();
        var link = await CreateAsync(owner, new { title = "One", maxFiles = 1 });
        var path = PathOf(link);

        var responses = await Task.WhenAll(Enumerable.Range(0, 6).Select(i => anon.PostAsync(path, Files(($"{i}.txt", "x")))));

        Assert.Single(responses, r => r.StatusCode == HttpStatusCode.OK);
        Assert.Single(await FilesAsync(factory));
        var listed = await ListedAsync(owner, link.GetProperty("id").GetString()!);
        Assert.Equal(1, listed.GetProperty("files").GetInt32());
        Assert.Equal(0, listed.GetProperty("arriving").GetInt32());
        Assert.Equal(1, await WithDbAsync(factory, db => db.UploadLinks.Select(u => u.FileCount).SingleAsync()));
    }

    [Fact]
    public async Task Abandoned_reservations_are_released_by_the_reconciler()
    {
        await using var factory = new AvenvailFactory();
        using var owner = factory.TokenClient(factory.IssueToken([.. AvenvailClaims.AllScopes]));
        using var anon = factory.AnonymousClient();
        var link = await CreateAsync(owner, new { title = "Crash", maxFiles = 1 });
        var id = link.GetProperty("id").GetGuid();

        await WithDbAsync(factory, async db =>
        {
            Assert.NotNull((await UploadLinkReceipts.ReserveAsync(db, await db.UploadLinks.SingleAsync(u => u.Id == id), long.MaxValue, default)).Receipt);
            return 0;
        });
        var waiting = await ListedAsync(owner, id.ToString());
        Assert.False(waiting.GetProperty("active").GetBoolean());
        Assert.Equal(1, waiting.GetProperty("arriving").GetInt32());
        Assert.Equal(HttpStatusCode.Gone, (await anon.GetAsync(PathOf(link))).StatusCode);

        Assert.Equal(0, (await factory.ReconcileAsync()).AbandonedUploadRequestFiles);
        await WithDbAsync(factory, db => db.UploadLinkReceipts.ExecuteUpdateAsync(s => s.SetProperty(r => r.CreatedAt, DateTime.UtcNow.AddDays(-2))));
        Assert.Equal(1, (await factory.ReconcileAsync()).AbandonedUploadRequestFiles);

        var reopened = await ListedAsync(owner, id.ToString());
        Assert.True(reopened.GetProperty("active").GetBoolean());
        Assert.Equal(0, reopened.GetProperty("arriving").GetInt32());
        Assert.Equal(HttpStatusCode.OK, (await anon.PostAsync(PathOf(link), Files(("late.txt", "x")))).StatusCode);
        Assert.Equal(1, (await ListedAsync(owner, id.ToString())).GetProperty("files").GetInt32());
    }

    [Fact]
    public async Task An_upload_whose_reservation_was_released_rolls_back()
    {
        await using var factory = new AvenvailFactory();
        using var owner = factory.TokenClient(factory.IssueToken([.. AvenvailClaims.AllScopes]));
        var id = (await CreateAsync(owner, new { title = "Slow" })).GetProperty("id").GetGuid();

        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AvenvailDbContext>();
        var link = await db.UploadLinks.AsNoTracking().SingleAsync(u => u.Id == id);
        var receipt = (await UploadLinkReceipts.ReserveAsync(db, link, long.MaxValue, default)).Receipt!;
        using (var other = factory.Services.CreateScope())
        {
            Assert.True(await UploadLinkReceipts.ReleaseAsync(other.ServiceProvider.GetRequiredService<AvenvailDbContext>(), receipt.Id, default));
        }

        var uploads = scope.ServiceProvider.GetRequiredService<UploadService>();
        await Assert.ThrowsAnyAsync<DbUpdateException>(() => uploads.UploadAsync(
            new UploadRequest(link.OwnerId, "late.txt", new MemoryStream("x"u8.ToArray()), UploadVisibility.Private, OnCommit: UploadLinkReceipts.Complete(db, receipt)), default));
        Assert.Empty(await FilesAsync(factory));
        Assert.Equal(0, await WithDbAsync(factory, d => d.UploadLinks.Select(u => u.FileCount).SingleAsync()));
    }

    [Fact]
    public async Task Uploads_go_through_intake_workflows()
    {
        await using var factory = new AvenvailFactory();
        using var owner = factory.TokenClient(factory.IssueToken([.. AvenvailClaims.AllScopes]));
        using var anon = factory.AnonymousClient();
        var definition = """
            { "schemaVersion": 1, "kind": "intake", "trigger": { "type": "avenvail.core.file-received@1", "settings": { "mimeTypes": ["text/*"] } },
              "steps": [{ "id": "save", "type": "avenvail.core.save-file@1", "settings": { "content": { "ref": "trigger.content" }, "primary": true } }],
              "edges": [{ "from": "trigger", "to": "save" }], "options": {} }
            """;
        var cookie = await factory.ConfirmedLoginAsync();
        async Task<JsonElement> Send(string path, object? body = null)
        {
            var response = await anon.SendAsync(AvenvailFactory.SameOrigin(HttpMethod.Post, path, body is null ? null : JsonContent.Create(body), cookie));
            var text = await response.Content.ReadAsStringAsync();
            Assert.True(response.IsSuccessStatusCode, $"{path}: {(int)response.StatusCode} {text}");
            return text.Length == 0 ? default : JsonDocument.Parse(text).RootElement.Clone();
        }
        var workflowId = (await Send("/api/v1/workflows", new { name = "Intake", kind = "intake", definition = System.Text.Json.Nodes.JsonNode.Parse(definition) })).GetProperty("id").GetString();
        await Send($"/api/v1/workflows/{workflowId}/publish");
        await Send($"/api/v1/workflows/{workflowId}/enable");
        var link = await CreateAsync(owner, new { title = "Through intake", maxFiles = 5 });

        Assert.Equal(HttpStatusCode.OK, (await anon.PostAsync(PathOf(link), Files(("note.txt", "hello")))).StatusCode);
        var typed = await CreateAsync(owner, new { title = "Text only", fileTypes = new[] { "image" } });
        var refused = await anon.PostAsync(PathOf(typed), Files(("other.txt", "nope")));
        Assert.Contains("Not sent: other.txt", await refused.Content.ReadAsStringAsync(), StringComparison.Ordinal);

        var file = Assert.Single(await FilesAsync(factory));
        Assert.NotNull(await WithDbAsync(factory, db => db.IntakeReservations.AsNoTracking().SingleOrDefaultAsync(r => r.FileId == file.Id)));
        var receipt = await WithDbAsync(factory, db => db.UploadLinkReceipts.AsNoTracking().SingleAsync());
        Assert.Equal(file.Id, receipt.FileId);
        Assert.NotNull(receipt.CompletedAt);
        var listed = await ListedAsync(owner, link.GetProperty("id").GetString()!);
        Assert.Equal(1, listed.GetProperty("files").GetInt32());
        Assert.Equal(0, listed.GetProperty("arriving").GetInt32());
    }

    [Fact]
    public async Task Files_past_the_per_request_limit_are_reported()
    {
        await using var factory = new AvenvailFactory();
        using var owner = factory.TokenClient(factory.IssueToken([.. AvenvailClaims.AllScopes]));
        using var anon = factory.AnonymousClient();
        var path = PathOf(await CreateAsync(owner, new { title = "Photos" }));
        Assert.Contains($"Up to {UploadLinkEndpoints.MaxFilesPerRequest} files at a time", await anon.GetStringAsync(path), StringComparison.Ordinal);

        var sent = await anon.PostAsync(path, Files([.. Enumerable.Range(0, UploadLinkEndpoints.MaxFilesPerRequest + 2).Select(i => ($"{i}.jpg", "x"))]));

        var html = await sent.Content.ReadAsStringAsync();
        Assert.Equal(HttpStatusCode.OK, sent.StatusCode);
        Assert.Contains($"{UploadLinkEndpoints.MaxFilesPerRequest} files sent", html, StringComparison.Ordinal);
        Assert.Contains("2 files weren&#x27;t sent", html, StringComparison.Ordinal);
        Assert.Equal(UploadLinkEndpoints.MaxFilesPerRequest, (await FilesAsync(factory)).Count);
    }

    [Fact]
    public async Task Batches_over_the_request_limit_say_so()
    {
        await using var factory = new AvenvailFactory();
        using var owner = factory.TokenClient(factory.IssueToken([.. AvenvailClaims.AllScopes]));
        using var anon = factory.AnonymousClient();
        var path = PathOf(await CreateAsync(owner, new { title = "Small", maxFileBytes = 10 }));
        var form = new MultipartFormDataContent();
        for (var i = 0; i < 30; i++)
        {
            form.Add(new ByteArrayContent(new byte[64 * 1024]), "file", $"{i}.bin");
        }

        var refused = await anon.PostAsync(path, form);

        Assert.Equal(HttpStatusCode.RequestEntityTooLarge, refused.StatusCode);
        var html = await refused.Content.ReadAsStringAsync();
        Assert.Contains("Send them in smaller batches", html, StringComparison.Ordinal);
        Assert.DoesNotContain("Choose at least one file", html, StringComparison.Ordinal);
        Assert.Empty(await FilesAsync(factory));
    }

    [Fact]
    public async Task Requests_with_uploads_in_progress_can_be_revoked()
    {
        await using var factory = new AvenvailFactory();
        using var owner = factory.TokenClient(factory.IssueToken([.. AvenvailClaims.AllScopes]));
        using var anon = factory.AnonymousClient();
        var link = await CreateAsync(owner, new { title = "Busy", maxFiles = 1 });
        var id = link.GetProperty("id").GetGuid();
        var receipt = await WithDbAsync(factory, async db => (await UploadLinkReceipts.ReserveAsync(db, await db.UploadLinks.SingleAsync(u => u.Id == id), long.MaxValue, default)).Receipt!);

        Assert.Equal(HttpStatusCode.NoContent, (await owner.DeleteAsync($"/api/v1/upload-links/{id}")).StatusCode);
        Assert.True(await WithDbAsync(factory, db => UploadLinkReceipts.ReleaseAsync(db, receipt.Id, default)));

        var listed = await ListedAsync(owner, id.ToString());
        Assert.NotEqual(JsonValueKind.Null, listed.GetProperty("revokedAt").ValueKind);
        Assert.False(listed.GetProperty("active").GetBoolean());
        Assert.Equal(HttpStatusCode.NotFound, (await anon.PostAsync(PathOf(link), Files(("a.txt", "a")))).StatusCode);
    }

    [Fact]
    public async Task Upload_request_routes_win_over_imported_links()
    {
        await using var factory = new AvenvailFactory();
        using var anon = factory.AnonymousClient();
        await WithDbAsync(factory, async db =>
        {
            await db.Database.OpenConnectionAsync();
            await db.Database.ExecuteSqlRawAsync("PRAGMA foreign_keys = OFF");
            foreach (var path in new[] { "/upload-requests", "/u/old-link" })
            {
                db.LegacyLinks.Add(new LegacyLink { Host = "avenvail.test", Path = path, Target = LegacyLinkTarget.External, Destination = "https://elsewhere.example/", SourceKey = path, SourceId = Guid.NewGuid(), RunId = Guid.NewGuid() });
            }
            await db.SaveChangesAsync();
            await db.Database.ExecuteSqlRawAsync("PRAGMA foreign_keys = ON");
            return 0;
        });
        factory.Services.GetRequiredService<LegacyHosts>().Invalidate();

        Assert.Equal(HttpStatusCode.NotFound, (await anon.GetAsync("/u/old-link")).StatusCode);
        Assert.NotEqual(HttpStatusCode.Found, (await anon.GetAsync("/upload-requests")).StatusCode);
        var reserved = factory.Services.GetRequiredService<ReservedPaths>();
        Assert.True(reserved.IsReserved("/u/anything"));
        Assert.True(reserved.IsReserved("/upload-requests"));
        Assert.True(reserved.IsReserved("/mcp"));
        Assert.True(reserved.IsReserved("/oauth/authorize"));
        Assert.True(reserved.IsReserved("/.well-known/oauth-protected-resource/mcp"));
    }

    [Fact]
    public async Task Every_dashboard_page_is_reserved_from_imported_links()
    {
        await using var factory = new AvenvailFactory();
        var pages = Path.Combine(DocsStepCatalogTests.RepositoryRoot(), "frontend", "app", "pages");
        var reserved = factory.Services.GetRequiredService<ReservedPaths>();
        foreach (var entry in Directory.EnumerateFileSystemEntries(pages))
        {
            var name = Path.GetFileNameWithoutExtension(entry);
            if (name != "index")
            {
                Assert.True(reserved.IsReserved("/" + name), $"/{name} is a dashboard page but imported links could take it. Add it to ReservedPaths.");
            }
        }
    }
}
