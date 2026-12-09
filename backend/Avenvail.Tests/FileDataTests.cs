using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Avenvail.Api.Data;
using Avenvail.Api.FileData;
using Avenvail.Api.Security;
using Avenvail.Api.Storage;

namespace Avenvail.Tests;

public sealed class FileDataTests : IDisposable
{
    private readonly AvenvailFactory _factory = new();
    private readonly HttpClient _client;

    public FileDataTests() => _client = _factory.TokenClient(_factory.IssueToken([.. AvenvailClaims.AllScopes]));

    public void Dispose()
    {
        _client.Dispose();
        _factory.Dispose();
    }

    private async Task<string> UploadAsync(string fileName, string body = "hello")
    {
        using var client = _factory.TokenClient();
        var content = new MultipartFormDataContent();
        var file = new ByteArrayContent(System.Text.Encoding.UTF8.GetBytes(body));
        file.Headers.ContentType = new MediaTypeHeaderValue("application/octet-stream");
        content.Add(file, "file", fileName);
        var response = await client.PostAsync("/api/v1/uploads", content);
        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        return (await Json(response)).GetProperty("id").GetString()!;
    }

    private async Task<string> FieldAsync(string label, string type, string[]? options = null)
    {
        var response = await _client.PostAsJsonAsync("/api/v1/fields", new { label, type, options });
        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        return (await Json(response)).GetProperty("id").GetString()!;
    }

    private Task<HttpResponseMessage> SetAsync(string fileId, string fieldId, object? value) =>
        _client.PutAsJsonAsync($"/api/v1/files/{fileId}/fields/{fieldId}", new { value });

    private async Task<JsonElement> ValueAsync(string fileId, string fieldId)
    {
        var detail = await Json(await _client.GetAsync($"/api/v1/files/{fileId}"));
        var field = detail.GetProperty("fields").EnumerateArray().SingleOrDefault(f => f.GetProperty("fieldId").GetString() == fieldId);
        return field.ValueKind == JsonValueKind.Undefined ? default : field.GetProperty("value");
    }

    private Task<HttpResponseMessage> AttachAsync(string fileId, string name, string text, string kind = "text", string? onConflict = null) =>
        _client.PostAsJsonAsync($"/api/v1/files/{fileId}/attachments", new { name, kind, text, onConflict });

    private async Task<JsonElement[]> AttachmentsAsync(string fileId) =>
        [.. (await Json(await _client.GetAsync($"/api/v1/files/{fileId}/attachments"))).EnumerateArray()];

    private async Task<JsonElement> PageAsync(string query) => await Json(await _client.GetAsync($"/api/v1/files?{query}"));

    private async Task<string[]> NamesAsync(string query) =>
        [.. (await PageAsync(query)).GetProperty("items").EnumerateArray().Select(i => i.GetProperty("name").GetString()!).Order()];

    private async Task<T> WithDb<T>(Func<AvenvailDbContext, Task<T>> action)
    {
        using var scope = _factory.Services.CreateScope();
        return await action(scope.ServiceProvider.GetRequiredService<AvenvailDbContext>());
    }

    private static async Task<JsonElement> Json(HttpResponseMessage response) => await response.Content.ReadFromJsonAsync<JsonElement>();

    private static async Task<string?> Code(HttpResponseMessage response) => (await Json(response)).GetProperty("code").GetString();

    [Fact]
    public async Task Fields_coerce_values_record_provenance_and_filter_the_library()
    {
        var a = await UploadAsync("a.txt");
        var b = await UploadAsync("b.txt");
        var amount = await FieldAsync("Amount", "number");
        var due = await FieldAsync("Due date", "date");
        var labels = await FieldAsync("Labels", "list");
        var status = await FieldAsync("Status", "choice", ["Open", "Paid"]);

        Assert.Equal(HttpStatusCode.OK, (await SetAsync(a, amount, "12.50")).StatusCode);
        Assert.Equal(12.5, (await ValueAsync(a, amount)).GetDouble());
        Assert.Equal(HttpStatusCode.OK, (await SetAsync(a, due, "2026-12-01")).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await SetAsync(a, labels, new[] { "Tax", "Home" })).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await SetAsync(a, status, "paid")).StatusCode);
        Assert.Equal("Paid", (await ValueAsync(a, status)).GetString());
        Assert.Equal(HttpStatusCode.OK, (await SetAsync(b, amount, 7)).StatusCode);
        Assert.Equal("field_value_invalid", await Code(await SetAsync(b, amount, "lots")));
        Assert.Equal("field_value_invalid", await Code(await SetAsync(b, status, "Maybe")));

        var detail = await Json(await _client.GetAsync($"/api/v1/files/{a}"));
        var provenance = detail.GetProperty("fields").EnumerateArray().First().GetProperty("provenance");
        Assert.Equal("api", provenance.GetProperty("source").GetString());

        Assert.Equal(["a.txt"], await NamesAsync($"field.{amount}=12.5"));
        Assert.Equal(["a.txt", "b.txt"], await NamesAsync($"field.{amount}="));
        Assert.Equal(["a.txt"], await NamesAsync($"field.{due}=2026-12-01"));
        Assert.Equal(["a.txt"], await NamesAsync($"field.{labels}=tax"));
        Assert.Equal(["a.txt"], await NamesAsync($"field.{status}=PAID&field.{amount}=12.5"));
        Assert.Empty(await NamesAsync($"field.{status}=open"));
        Assert.Equal(HttpStatusCode.BadRequest, (await _client.GetAsync($"/api/v1/files?field.{amount}=many")).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await _client.GetAsync($"/api/v1/files?field.{due}=01/12/2026")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await _client.GetAsync($"/api/v1/files?field.{Guid.NewGuid()}=1")).StatusCode);

        Assert.Equal(HttpStatusCode.OK, (await _client.DeleteAsync($"/api/v1/files/{a}/fields/{amount}")).StatusCode);
        Assert.Equal(JsonValueKind.Undefined, (await ValueAsync(a, amount)).ValueKind);
    }

    [Fact]
    public async Task Field_keys_are_unique_and_derived_from_labels()
    {
        var created = await Json(await _client.PostAsJsonAsync("/api/v1/fields", new { label = "Invoice Number", type = "text" }));
        Assert.Equal("invoice-number", created.GetProperty("key").GetString());
        var second = await Json(await _client.PostAsJsonAsync("/api/v1/fields", new { label = "Invoice number", type = "text" }));
        Assert.Equal("invoice-number-2", second.GetProperty("key").GetString());
        var taken = await _client.PostAsJsonAsync("/api/v1/fields", new { label = "Other", key = "invoice-number", type = "text" });
        Assert.Equal(HttpStatusCode.Conflict, taken.StatusCode);
        Assert.Equal("field_key_taken", await Code(taken));
        Assert.Equal("field_type_invalid", await Code(await _client.PostAsJsonAsync("/api/v1/fields", new { label = "X", type = "colour" })));
        Assert.Equal("field_choices_invalid", await Code(await _client.PostAsJsonAsync("/api/v1/fields", new { label = "Y", type = "choice" })));
    }

    [Fact]
    public async Task Changing_a_field_type_converts_values_or_reports_the_ones_that_cannot()
    {
        var a = await UploadAsync("a.txt");
        var b = await UploadAsync("b.txt");
        var field = await FieldAsync("Count", "text");
        await SetAsync(a, field, "42");
        await SetAsync(b, field, "forty");

        var refused = await _client.PatchAsJsonAsync($"/api/v1/fields/{field}", new { type = "number" });
        Assert.Equal(HttpStatusCode.Conflict, refused.StatusCode);
        var problem = await Json(refused);
        Assert.Equal("field_values_incompatible", problem.GetProperty("code").GetString());
        Assert.Equal("forty", (await ValueAsync(b, field)).GetString());

        Assert.Equal(HttpStatusCode.OK, (await _client.PatchAsJsonAsync($"/api/v1/fields/{field}", new { type = "number", dropIncompatible = true })).StatusCode);
        Assert.Equal(42, (await ValueAsync(a, field)).GetDouble());
        Assert.Equal(JsonValueKind.Undefined, (await ValueAsync(b, field)).ValueKind);
        Assert.Equal(["a.txt"], await NamesAsync($"field.{field}=42"));

        Assert.Equal(HttpStatusCode.OK, (await _client.PatchAsJsonAsync($"/api/v1/fields/{field}", new { type = "list" })).StatusCode);
        Assert.Equal("42", (await ValueAsync(a, field))[0].GetString());
    }

    [Theory]
    [InlineData(FieldWriteModeName.Overwrite, "user", "new", true)]
    [InlineData(FieldWriteModeName.KeepUserValues, "user", "old", false)]
    [InlineData(FieldWriteModeName.KeepUserValues, "workflow", "new", true)]
    [InlineData(FieldWriteModeName.IfEmpty, "workflow", "old", false)]
    public void Write_modes_decide_whether_a_value_is_replaced(string mode, string currentSource, string expected, bool written)
    {
        var field = new FieldDefinition { Label = "Note", Key = "note", Type = FieldTypes.Text };
        var current = JsonNode.Parse("\"old\"");
        var decision = FieldStore.Decide(field, current, currentSource, JsonNode.Parse("\"new\""), Parse(mode));
        Assert.Equal(written, decision.Written);
        Assert.Equal(expected, decision.Value!.GetValue<string>());
    }

    [Fact]
    public void Fail_if_set_and_append_follow_their_rules()
    {
        var text = new FieldDefinition { Label = "Note", Key = "note", Type = FieldTypes.Text };
        var list = new FieldDefinition { Label = "Labels", Key = "labels", Type = FieldTypes.List };
        var old = JsonNode.Parse("\"old\"");
        Assert.Equal("field_already_set", Assert.Throws<FieldWriteException>(() => FieldStore.Decide(text, old, "user", JsonNode.Parse("\"new\""), Avenvail.Plugins.Workflows.FieldWriteMode.FailIfSet)).Code);
        Assert.Equal("field_mode_invalid", Assert.Throws<FieldWriteException>(() => FieldStore.Decide(text, old, "user", JsonNode.Parse("\"new\""), Avenvail.Plugins.Workflows.FieldWriteMode.Append)).Code);

        var appended = FieldStore.Decide(list, JsonNode.Parse("""["a","b"]"""), "user", JsonNode.Parse("""["B","c"]"""), Avenvail.Plugins.Workflows.FieldWriteMode.Append);
        Assert.True(appended.Written);
        Assert.Equal(["a", "b", "c"], appended.Value!.AsArray().Select(v => v!.GetValue<string>()));

        var same = FieldStore.Decide(text, old, "workflow", JsonNode.Parse("\"old\""), Avenvail.Plugins.Workflows.FieldWriteMode.Overwrite);
        Assert.False(same.Written);
    }

    private static class FieldWriteModeName
    {
        public const string Overwrite = "overwrite";
        public const string KeepUserValues = "keep-user-values";
        public const string IfEmpty = "if-empty";
    }

    private static Avenvail.Plugins.Workflows.FieldWriteMode Parse(string mode) => mode switch
    {
        FieldWriteModeName.Overwrite => Avenvail.Plugins.Workflows.FieldWriteMode.Overwrite,
        FieldWriteModeName.KeepUserValues => Avenvail.Plugins.Workflows.FieldWriteMode.KeepUserValues,
        _ => Avenvail.Plugins.Workflows.FieldWriteMode.IfEmpty,
    };

    [Fact]
    public async Task Attachment_name_conflicts_follow_the_chosen_rule()
    {
        var file = await UploadAsync("scan.png");
        var created = await AttachAsync(file, "OCR text", "first");
        Assert.Equal(HttpStatusCode.Created, created.StatusCode);

        Assert.Equal(HttpStatusCode.Created, (await AttachAsync(file, "ocr text", "second")).StatusCode);
        var kept = await AttachAsync(file, "OCR TEXT", "third", onConflict: "keep-existing");
        Assert.Equal(HttpStatusCode.OK, kept.StatusCode);
        var renamed = await AttachAsync(file, "OCR text", "fourth", onConflict: "rename");
        Assert.Equal("OCR text (2)", (await Json(renamed)).GetProperty("name").GetString());
        var failed = await AttachAsync(file, "OCR text", "fifth", onConflict: "fail");
        Assert.Equal(HttpStatusCode.Conflict, failed.StatusCode);
        Assert.Equal("attachment_exists", await Code(failed));

        var items = await AttachmentsAsync(file);
        Assert.Equal(["ocr text", "OCR text (2)"], items.Select(i => i.GetProperty("name").GetString()));
        var content = await _client.GetAsync(items[0].GetProperty("contentUrl").GetString());
        Assert.Equal("second", await content.Content.ReadAsStringAsync());
        Assert.Equal("text/plain", content.Content.Headers.ContentType!.MediaType);
        Assert.Equal("nosniff", content.Headers.GetValues("X-Content-Type-Options").Single());
        Assert.Contains("sandbox", content.Headers.GetValues("Content-Security-Policy").Single(), StringComparison.Ordinal);

        Assert.Equal(2, await WithDb(db => db.Blobs.CountAsync(b => b.State == BlobState.Active && db.Set<Attachment>().Any(a => a.BlobId == b.Id))));
        Assert.Equal("attachment_json_invalid", await Code(await AttachAsync(file, "data", "{nope", "json")));
        Assert.Equal("attachment_kind_invalid", await Code(await AttachAsync(file, "data", "x", "html")));
    }

    [Fact]
    public async Task Search_matches_names_and_attachment_words_once_each_with_snippets()
    {
        var receipt = await UploadAsync("receipt.png");
        var both = await UploadAsync("invoice-receipt.png");
        var other = await UploadAsync("holiday.png");
        await AttachAsync(receipt, "OCR text", "Total due for the plumbing invoice: 120 EUR");
        await AttachAsync(both, "OCR text", "invoice invoice invoice");
        await AttachAsync(both, "Notes", "another invoice note", "markdown");
        await AttachAsync(other, "Data", """{"invoice": true}""", "json");

        var page = await PageAsync("q=invoice");
        var items = page.GetProperty("items").EnumerateArray().ToList();
        Assert.Equal(["invoice-receipt.png", "receipt.png"], items.Select(i => i.GetProperty("name").GetString()).Order());
        Assert.Equal(2, page.GetProperty("total").GetInt32());
        var match = items.Single(i => i.GetProperty("name").GetString() == "receipt.png").GetProperty("matches").EnumerateArray()
            .Single(m => m.GetProperty("kind").GetString() == "attachment");
        Assert.Equal("OCR text", match.GetProperty("sourceName").GetString());
        Assert.Contains(match.GetProperty("parts").EnumerateArray(), p => p.GetProperty("hit").GetBoolean() && p.GetProperty("text").GetString() == "invoice");

        Assert.Equal(["invoice-receipt.png", "receipt.png"], await NamesAsync("q=ceipt"));
        Assert.Equal(["receipt.png"], await NamesAsync("q=plumb"));
        Assert.Equal(["invoice-receipt.png", "receipt.png"], await NamesAsync("q=%22invoice"));
        Assert.Equal(["receipt.png"], await NamesAsync("q=.png&sort=name&limit=1&cursor=" + Uri.EscapeDataString((await PageAsync("q=.png&sort=name&limit=2")).GetProperty("nextCursor").GetString()!)));

        var folder = (await Json(await _client.PostAsJsonAsync("/api/v1/folders", new { name = "Bills" }))).GetProperty("id").GetString();
        Assert.Equal(HttpStatusCode.OK, (await _client.PostAsJsonAsync($"/api/v1/files/{receipt}/move", new { folderId = folder, revision = (await Json(await _client.GetAsync($"/api/v1/files/{receipt}"))).GetProperty("revision").GetInt32() })).StatusCode);
        Assert.Equal(["receipt.png"], await NamesAsync($"q=plumbing&folder={folder}"));
        Assert.Empty(await NamesAsync("q=plumbing&folder=root"));
    }

    [Fact]
    public async Task Removed_attachments_and_deleted_files_leave_the_index()
    {
        var file = await UploadAsync("scan.png");
        var created = await Json(await AttachAsync(file, "OCR text", "zebra crossing"));
        Assert.Equal(["scan.png"], await NamesAsync("q=zebra"));

        Assert.Equal(HttpStatusCode.NoContent, (await _client.DeleteAsync($"/api/v1/files/{file}/attachments/{created.GetProperty("id").GetString()}")).StatusCode);
        Assert.Empty(await NamesAsync("q=zebra"));

        await AttachAsync(file, "OCR text", "zebra again");
        Assert.Equal(HttpStatusCode.NoContent, (await _client.DeleteAsync($"/api/v1/files/{file}")).StatusCode);
        Assert.Empty(await NamesAsync("q=zebra"));
        Assert.Equal(HttpStatusCode.NoContent, (await _client.DeleteAsync($"/api/v1/trash/{file}")).StatusCode);
        Assert.Equal(0, await IndexCountAsync());
        Assert.False(await WithDb(db => db.Set<Attachment>().AnyAsync()));
    }

    private Task<int> IndexCountAsync() =>
        WithDb(db => db.Database.SqlQuery<int>($"""SELECT COUNT(*) AS "Value" FROM "SearchEntries" WHERE "Source" = 'attachment'""").SingleAsync());

    [Fact]
    public async Task Reconcile_and_rebuild_repair_a_drifted_index()
    {
        var file = await UploadAsync("scan.png");
        await AttachAsync(file, "OCR text", "giraffe");
        await AttachAsync(file, "Notes", "elephant");
        var fileId = Guid.Parse(file);
        await WithDb(async db =>
        {
            await db.Database.ExecuteSqlAsync($"""DELETE FROM "SearchEntries" WHERE "Id" IN (SELECT "Id" FROM "SearchEntryTexts" WHERE "Body" = 'giraffe')""");
            await db.Search.AddAttachmentAsync(db, Guid.NewGuid(), fileId, "ghost", CancellationToken.None);
            return 0;
        });
        Assert.Empty(await NamesAsync("q=giraffe"));
        Assert.Equal(["scan.png"], await NamesAsync("q=ghost"));

        var repair = await WithDb(db => db.Search.ReconcileAsync(db, _factory.Services.GetRequiredService<IStorageProvider>(), NullLogger.Instance, CancellationToken.None));
        Assert.Equal((0, 1, 1), (repair.FilesRefreshed, repair.AttachmentsRemoved, repair.AttachmentsAdded));
        Assert.Equal(["scan.png"], await NamesAsync("q=giraffe"));
        Assert.Empty(await NamesAsync("q=ghost"));

        var rebuilt = await WithDb(db => db.Search.RebuildAsync(db, _factory.Services.GetRequiredService<IStorageProvider>(), NullLogger.Instance, CancellationToken.None));
        Assert.Equal((1, 2), (rebuilt.FilesRefreshed, rebuilt.AttachmentsAdded));
        Assert.Equal(2, await IndexCountAsync());
        Assert.Equal(["scan.png"], await NamesAsync("q=elephant"));
    }

    [Fact]
    public async Task Share_pages_show_neither_fields_nor_attachments()
    {
        var file = await UploadAsync("secret.txt");
        var field = await FieldAsync("Client", "text");
        await SetAsync(file, field, "Acme Hidden Value");
        await AttachAsync(file, "OCR text", "confidential attachment words");
        var share = await Json(await _client.PostAsJsonAsync($"/api/v1/files/{file}/shares", new { }));
        using var anon = _factory.AnonymousClient();
        var page = await anon.GetStringAsync(new Uri(share.GetProperty("url").GetString()!).PathAndQuery);
        Assert.DoesNotContain("Acme Hidden Value", page, StringComparison.Ordinal);
        Assert.DoesNotContain("confidential", page, StringComparison.Ordinal);
        Assert.DoesNotContain("OCR text", page, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Other_users_cannot_read_or_write_fields_and_attachments()
    {
        var file = await UploadAsync("mine.txt");
        var field = await FieldAsync("Note", "text");
        var attachment = await Json(await AttachAsync(file, "OCR text", "private"));
        var other = _factory.CreateUser("other");
        using var client = _factory.TokenClient(_factory.IssueToken(other, [.. AvenvailClaims.AllScopes]));

        Assert.Equal(HttpStatusCode.NotFound, (await client.GetAsync($"/api/v1/files/{file}/attachments")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await client.GetAsync(attachment.GetProperty("contentUrl").GetString())).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await client.PutAsJsonAsync($"/api/v1/files/{file}/fields/{field}", new { value = "x" })).StatusCode);
        Assert.Empty((await Json(await client.GetAsync("/api/v1/fields"))).EnumerateArray());
        Assert.Empty((await Json(await client.GetAsync("/api/v1/files?q=private"))).GetProperty("items").EnumerateArray());
    }
}
