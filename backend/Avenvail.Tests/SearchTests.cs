using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Avenvail.Api.Data;
using Avenvail.Api.FileData;
using Avenvail.Api.Security;
using Avenvail.Api.Storage;

namespace Avenvail.Tests;

public sealed class SearchTests : IDisposable
{
    private readonly AvenvailFactory _factory = new();
    private readonly HttpClient _client;

    public SearchTests() => _client = _factory.TokenClient(_factory.IssueToken([.. AvenvailClaims.AllScopes]));

    public void Dispose()
    {
        _client.Dispose();
        _factory.Dispose();
    }

    private static async Task<string> UploadAsync(HttpClient client, string fileName)
    {
        var content = new MultipartFormDataContent();
        var file = new ByteArrayContent("hello"u8.ToArray());
        file.Headers.ContentType = new MediaTypeHeaderValue("application/octet-stream");
        content.Add(file, "file", fileName);
        var response = await client.PostAsync("/api/v1/uploads", content);
        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        return (await Json(response)).GetProperty("id").GetString()!;
    }

    private Task<string> UploadAsync(string fileName) => UploadAsync(_client, fileName);

    private static async Task<string> FieldAsync(HttpClient client, string label, string type, string? key = null, bool? searchable = null)
    {
        var response = await client.PostAsJsonAsync("/api/v1/fields", new { label, type, key, searchable });
        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        return (await Json(response)).GetProperty("id").GetString()!;
    }

    private Task<string> FieldAsync(string label, string type, string? key = null, bool? searchable = null) => FieldAsync(_client, label, type, key, searchable);

    private static async Task SetAsync(HttpClient client, string fileId, string fieldId, object? value) =>
        Assert.Equal(HttpStatusCode.OK, (await client.PutAsJsonAsync($"/api/v1/files/{fileId}/fields/{fieldId}", new { value })).StatusCode);

    private Task SetAsync(string fileId, string fieldId, object? value) => SetAsync(_client, fileId, fieldId, value);

    private static async Task<string> TagAsync(HttpClient client, string fileId, string name)
    {
        var response = await client.PostAsJsonAsync($"/api/v1/files/{fileId}/tags", new { name });
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        return (await Json(response)).GetProperty("tags").EnumerateArray().Single(t => t.GetProperty("name").GetString() == name).GetProperty("id").GetString()!;
    }

    private Task<string> TagAsync(string fileId, string name) => TagAsync(_client, fileId, name);

    private async Task<string> AttachAsync(string fileId, string name, string text)
    {
        var response = await _client.PostAsJsonAsync($"/api/v1/files/{fileId}/attachments", new { name, kind = "text", text, onConflict = "replace" });
        Assert.True(response.IsSuccessStatusCode, await response.Content.ReadAsStringAsync());
        return (await Json(response)).GetProperty("id").GetString()!;
    }

    private static async Task<JsonElement> PageAsync(HttpClient client, string q, string extra = "") =>
        await Json(await client.GetAsync($"/api/v1/files?q={Uri.EscapeDataString(q)}{extra}"));

    private static async Task<string[]> NamesAsync(HttpClient client, string q, string extra = "") =>
        [.. (await PageAsync(client, q, extra)).GetProperty("items").EnumerateArray().Select(i => i.GetProperty("name").GetString()!).Order()];

    private Task<string[]> NamesAsync(string q, string extra = "") => NamesAsync(_client, q, extra);

    private async Task<T> WithDb<T>(Func<AvenvailDbContext, Task<T>> action)
    {
        using var scope = _factory.Services.CreateScope();
        return await action(scope.ServiceProvider.GetRequiredService<AvenvailDbContext>());
    }

    private Task<SearchRepair> ReconcileAsync() =>
        WithDb(db => db.Search.ReconcileAsync(db, _factory.Services.GetRequiredService<IStorageProvider>(), NullLogger.Instance, CancellationToken.None));

    private Task<int> EntryCountAsync(string fileId) =>
        WithDb(db => db.Database.SqlQuery<int>($"""SELECT COUNT(*) AS "Value" FROM "SearchEntries" WHERE "FileId" = {Guid.Parse(fileId)}""").SingleAsync());

    private static async Task<JsonElement> Json(HttpResponseMessage response) => await response.Content.ReadFromJsonAsync<JsonElement>();

    private async Task<int> RevisionAsync(string fileId) => (await Json(await _client.GetAsync($"/api/v1/files/{fileId}"))).GetProperty("revision").GetInt32();

    [Fact]
    public async Task Words_can_match_in_different_sources_of_one_file()
    {
        var both = await UploadAsync("server.log");
        await TagAsync(both, "docker");
        await AttachAsync(both, "Output", "dial tcp: connection refused");
        var tagOnly = await UploadAsync("other.log");
        await TagAsync(tagOnly, "docker");

        var page = await PageAsync(_client, "docker connection refused");
        var item = Assert.Single(page.GetProperty("items").EnumerateArray());
        Assert.Equal("server.log", item.GetProperty("name").GetString());
        Assert.Equal(1, page.GetProperty("total").GetInt32());
        var kinds = item.GetProperty("matches").EnumerateArray().Select(m => m.GetProperty("kind").GetString()).ToList();
        Assert.Contains("tag", kinds);
        Assert.Contains("attachment", kinds);
        Assert.Equal(kinds.Count, kinds.Distinct().Count());

        Assert.Equal(["other.log", "server.log"], await NamesAsync("dock"));
    }

    [Fact]
    public async Task Phrases_match_within_one_source_and_exclusions_cover_every_source()
    {
        var split = await UploadAsync("split.txt");
        await TagAsync(split, "connection");
        var note = await FieldAsync("Note", "text");
        await SetAsync(split, note, "refused by the host");
        var whole = await UploadAsync("whole.txt");
        await AttachAsync(whole, "Log", "the connection refused twice");

        Assert.Equal(["split.txt", "whole.txt"], await NamesAsync("connection refused"));
        Assert.Equal(["whole.txt"], await NamesAsync("\"connection refused\""));
        Assert.Empty(await NamesAsync("\"refused connection\""));

        Assert.Equal(["whole.txt"], await NamesAsync("connection -host"));
        Assert.Equal(["split.txt"], await NamesAsync("connection -twice"));
        Assert.Equal(["whole.txt"], await NamesAsync("refused -\"by the host\""));
        Assert.Equal(["split.txt"], await NamesAsync("-twice"));
    }

    [Fact]
    public async Task A_file_matching_in_many_sources_is_listed_once_with_its_reasons()
    {
        var file = await UploadAsync("invoice.pdf");
        await TagAsync(file, "invoice-2026");
        var note = await FieldAsync("Note", "long-text");
        await SetAsync(file, note, "Invoice for the kitchen");
        await AttachAsync(file, "OCR text", "INVOICE total 120");
        await AttachAsync(file, "Summary", "an invoice from the plumber");

        var page = await PageAsync(_client, "invoice");
        var item = Assert.Single(page.GetProperty("items").EnumerateArray());
        Assert.Equal(1, page.GetProperty("total").GetInt32());
        var matches = item.GetProperty("matches").EnumerateArray().ToList();
        Assert.InRange(matches.Count, 1, 3);
        foreach (var match in matches)
        {
            Assert.Contains(match.GetProperty("parts").EnumerateArray(), p => p.GetProperty("hit").GetBoolean());
            Assert.True(match.GetProperty("parts").EnumerateArray().Sum(p => p.GetProperty("text").GetString()!.Length) <= SqliteSearchIndex.MaxSnippetLength + 1);
        }
        var field = await PageAsync(_client, "kitchen");
        var reason = Assert.Single(Assert.Single(field.GetProperty("items").EnumerateArray()).GetProperty("matches").EnumerateArray());
        Assert.Equal("field", reason.GetProperty("kind").GetString());
        Assert.Equal(note, reason.GetProperty("sourceId").GetString());
        Assert.Equal("Note", reason.GetProperty("sourceName").GetString());
    }

    [Fact]
    public async Task Long_attachments_return_a_bounded_snippet_not_the_whole_text()
    {
        var file = await UploadAsync("book.txt");
        var text = string.Join(' ', Enumerable.Repeat("filler words here", 2000)) + " needle " + string.Join(' ', Enumerable.Repeat("more text", 2000));
        await AttachAsync(file, "Text", text);
        var item = Assert.Single((await PageAsync(_client, "needle")).GetProperty("items").EnumerateArray());
        var match = Assert.Single(item.GetProperty("matches").EnumerateArray());
        var shown = string.Concat(match.GetProperty("parts").EnumerateArray().Select(p => p.GetProperty("text").GetString()));
        Assert.Contains("needle", shown, StringComparison.Ordinal);
        Assert.True(shown.Length <= SqliteSearchIndex.MaxSnippetLength + 1);
    }

    private static string Page(string word, int words) => string.Join(' ', Enumerable.Repeat(word, words));

    private Task<long[]> AttachmentEntryIdsAsync(string attachmentId) =>
        WithDb(async db => (await db.Database.SqlQuery<long>($"""SELECT "Id" AS "Value" FROM "SearchEntries" WHERE "Source" = 'attachment' AND "SourceId" = {Guid.Parse(attachmentId)} ORDER BY "Id" """).ToListAsync()).ToArray());

    /// <summary>An attachment as the document text processor stores it: only processors are trusted to mark pages.</summary>
    private async Task<string> ProcessorAttachAsync(string fileId, string name, string text)
    {
        var id = await AttachAsync(fileId, name, text);
        await WithDb(async db =>
        {
            await db.Database.ExecuteSqlAsync($"""UPDATE "Attachments" SET "Source" = 'processor' WHERE "Id" = {Guid.Parse(id)}""");
            await db.Search.RemoveAttachmentAsync(db, Guid.Parse(id), CancellationToken.None);
            await db.Search.AddAttachmentAsync(db, Guid.Parse(id), Guid.Parse(fileId), text, true, CancellationToken.None);
            return 0;
        });
        return id;
    }

    private async Task<JsonElement> MatchAsync(string q) =>
        Assert.Single(Assert.Single((await PageAsync(_client, q)).GetProperty("items").EnumerateArray()).GetProperty("matches").EnumerateArray());

    private static int? PageOf(JsonElement match) =>
        match.TryGetProperty("page", out var page) && page.ValueKind == JsonValueKind.Number ? page.GetInt32() : null;

    [Fact]
    public async Task Paged_text_is_indexed_per_page_and_matches_say_which_page()
    {
        var file = await UploadAsync("manual.pdf");
        var pages = Enumerable.Range(1, 40).Select(i => i == 27 ? Page("filler", 300) + " the torque wrench settings " + Page("filler", 300) : Page("filler", 700));
        var attachment = await ProcessorAttachAsync(file, "Document text", string.Join("\n\f\n", pages));

        Assert.True((await AttachmentEntryIdsAsync(attachment)).Length >= 40);
        var item = Assert.Single((await PageAsync(_client, "torque")).GetProperty("items").EnumerateArray());
        var match = Assert.Single(item.GetProperty("matches").EnumerateArray());
        Assert.Equal(27, PageOf(match));
        var shown = string.Concat(match.GetProperty("parts").EnumerateArray().Select(p => p.GetProperty("text").GetString()));
        Assert.Contains("torque", shown, StringComparison.Ordinal);
        Assert.Equal(["manual.pdf"], await NamesAsync("\"torque wrench settings\" filler"));
    }

    [Fact]
    public async Task A_phrase_across_a_page_ending_in_a_punctuated_list_is_found()
    {
        var file = await UploadAsync("annual.pdf");
        var list = string.Join(',', Enumerable.Range(0, 200).Select(i => "item" + i));
        await ProcessorAttachAsync(file, "Document text", Page("intro", 100) + " annual\n\f\nreport," + list + "\n\f");

        Assert.Equal(1, PageOf(await MatchAsync("\"annual report\"")));
    }

    [Fact]
    public async Task A_one_page_document_says_page_one()
    {
        var file = await UploadAsync("letter.pdf");
        await ProcessorAttachAsync(file, "Document text", "Dear tenant, the boiler is fixed.\n\f");

        Assert.Equal(1, PageOf(await MatchAsync("boiler")));
    }

    [Fact]
    public async Task Best_match_paging_is_not_moved_by_another_users_uploads()
    {
        var other = _factory.CreateUser("other");
        using var otherClient = _factory.TokenClient(_factory.IssueToken(other, [.. AvenvailClaims.AllScopes]));
        await AttachAsync(await UploadAsync("first.bin"), "Text", "walrus walrus tusk");
        await AttachAsync(await UploadAsync("second.bin"), "Text", "walrus " + Page("ice", 30));

        var page1 = await Json(await _client.GetAsync("/api/v1/files?sort=best&q=walrus&limit=1"));
        Assert.Equal("first.bin", page1.GetProperty("items")[0].GetProperty("name").GetString());
        var cursor = page1.GetProperty("nextCursor").GetString();

        for (var i = 0; i < 6; i++)
        {
            var theirs = await UploadAsync(otherClient, $"theirs-{i}.bin");
            var added = await otherClient.PostAsJsonAsync($"/api/v1/files/{theirs}/attachments", new { name = "Text", kind = "text", text = "walrus " + Page("noise", 5 + i) });
            Assert.True(added.IsSuccessStatusCode);
        }

        var page2 = await Json(await _client.GetAsync($"/api/v1/files?sort=best&q=walrus&limit=1&cursor={cursor}"));
        Assert.Equal("second.bin", Assert.Single(page2.GetProperty("items").EnumerateArray()).GetProperty("name").GetString());
    }

    [Fact]
    public async Task Form_feeds_in_other_attachments_are_not_pages()
    {
        var file = await UploadAsync("notes.txt");
        await AttachAsync(file, "Notes", "first\f\nsecond page heron");
        Assert.Null(PageOf(await MatchAsync("heron")));
    }

    [Fact]
    public async Task A_word_near_the_end_of_a_page_is_attributed_to_that_page_not_the_next()
    {
        var file = await UploadAsync("guide.pdf");
        await ProcessorAttachAsync(file, "Document text", Page("intro", 600) + " zebra crossing\n\f\nshort second page");

        Assert.Equal(1, PageOf(await MatchAsync("zebra")));
        Assert.Equal(1, PageOf(await MatchAsync("\"crossing short second\"")));
        Assert.Equal(2, PageOf(await MatchAsync("second")));
    }

    [Fact]
    public async Task Best_match_tells_apart_files_by_relevance_even_for_a_word_on_most_entries()
    {
        for (var i = 0; i < 12; i++)
        {
            await AttachAsync(await UploadAsync($"other-{i}.bin"), "Text", "common word here " + Page("pad", 40 + i));
        }
        var dense = await UploadAsync("dense.bin");
        await AttachAsync(dense, "Text", "common common common common");
        var sparse = await UploadAsync("sparse.bin");
        await AttachAsync(sparse, "Text", "common " + Page("pad", 400));

        var seen = new List<string>();
        string? cursor = null;
        do
        {
            var page = await Json(await _client.GetAsync($"/api/v1/files?sort=best&q=common&limit=5{(cursor is null ? "" : $"&cursor={cursor}")}"));
            seen.AddRange(page.GetProperty("items").EnumerateArray().Select(i => i.GetProperty("name").GetString()!));
            cursor = page.GetProperty("nextCursor").GetString();
        }
        while (cursor is not null);
        Assert.Equal(14, seen.Count);
        Assert.Equal(14, seen.Distinct().Count());
        Assert.Equal("dense.bin", seen[0]);
        Assert.Equal("sparse.bin", seen[^1]);
    }

    [Fact]
    public async Task A_phrase_across_a_split_is_still_found_and_a_file_is_listed_once()
    {
        var file = await UploadAsync("long.txt");
        var text = Page("lorem", 664) + " quarterly revenue forecast " + Page("ipsum", 2000);
        await AttachAsync(file, "Text", text);

        Assert.Null(PageOf(await MatchAsync("\"quarterly revenue forecast\"")));
        Assert.Equal(["long.txt"], await NamesAsync("lorem ipsum"));
    }

    [Fact]
    public async Task Replacing_an_attachment_with_the_same_text_keeps_its_index_entries()
    {
        var file = await UploadAsync("scan.pdf");
        var text = Page("receipt", 2000) + " kumquat";
        var first = await AttachAsync(file, "Document text", text);
        var before = await AttachmentEntryIdsAsync(first);

        var second = await AttachAsync(file, "Document text", text);
        Assert.NotEqual(first, second);
        Assert.Equal(before, await AttachmentEntryIdsAsync(second));
        Assert.Empty(await AttachmentEntryIdsAsync(first));

        var third = await AttachAsync(file, "Document text", "rewritten durian");
        Assert.Empty(await AttachmentEntryIdsAsync(second));
        Assert.Single(await AttachmentEntryIdsAsync(third));
        Assert.Empty(await NamesAsync("kumquat"));
        Assert.Equal(["scan.pdf"], await NamesAsync("durian"));
        Assert.Equal(0, (await ReconcileAsync()).Total);
    }

    [Fact]
    public async Task Reconcile_splits_entries_indexed_whole_before_chunking()
    {
        var file = await UploadAsync("legacy.pdf");
        var text = string.Join("\n\f\n", Page("old", 1500), Page("older", 1500) + " pomegranate");
        var attachment = await ProcessorAttachAsync(file, "Document text", text);
        await WithDb(db => db.Database.ExecuteSqlAsync($"""
            DELETE FROM "SearchEntries" WHERE "SourceId" = {Guid.Parse(attachment)};
            INSERT INTO "SearchEntries" ("FileId", "OwnerId", "Source", "SourceId", "Body")
            SELECT "Id", "OwnerId", 'attachment', {Guid.Parse(attachment)}, {text} FROM "Files" WHERE "Id" = {Guid.Parse(file)};
            """));
        Assert.Single(await AttachmentEntryIdsAsync(attachment));
        Assert.Equal(["legacy.pdf"], await NamesAsync("pomegranate"));

        var repair = await ReconcileAsync();
        Assert.Equal(1, repair.AttachmentsSplit);
        Assert.True((await AttachmentEntryIdsAsync(attachment)).Length >= 2);
        Assert.Equal(2, PageOf(await MatchAsync("pomegranate")));
        Assert.Equal(0, (await ReconcileAsync()).Total);
    }

    [Fact]
    public async Task Best_match_puts_a_note_about_the_topic_above_a_long_document_mentioning_it_once()
    {
        var book = await UploadAsync("book.txt");
        await AttachAsync(book, "Text", Page("chapter", 3000) + " roofing " + Page("chapter", 3000));
        var note = await UploadAsync("note.txt");
        await AttachAsync(note, "Text", "roofing quote: roofing repair, roofing materials");
        await UploadAsync("roofing.txt");

        var response = await Json(await _client.GetAsync("/api/v1/files?sort=best&q=roofing"));
        var order = response.GetProperty("items").EnumerateArray().Select(i => i.GetProperty("name").GetString()!).ToArray();
        Assert.Equal(["roofing.txt", "note.txt", "book.txt"], order);
    }

    [Fact]
    public async Task Text_choice_and_list_fields_are_searchable_but_links_and_numbers_are_not_by_default()
    {
        var file = await UploadAsync("photo.png");
        var alt = await FieldAsync("Alt text", "long-text", "alt-text");
        var labels = await FieldAsync("Labels", "list");
        var link = await FieldAsync("Source", "link");
        var amount = await FieldAsync("Amount", "number");
        await SetAsync(file, alt, "A tabby cat asleep on a sofa");
        await SetAsync(file, labels, new[] { "pets", "living room" });
        await SetAsync(file, link, "https://example.com/zebrapage");
        await SetAsync(file, amount, 4242);

        Assert.Equal(["photo.png"], await NamesAsync("tabby sofa"));
        Assert.Equal(["photo.png"], await NamesAsync("living"));
        Assert.Empty(await NamesAsync("zebrapage"));
        Assert.Empty(await NamesAsync("4242"));

        var fields = await Json(await _client.GetAsync("/api/v1/fields"));
        Assert.False(fields.EnumerateArray().Single(f => f.GetProperty("id").GetString() == link).GetProperty("searchable").GetBoolean());
        Assert.True(fields.EnumerateArray().Single(f => f.GetProperty("id").GetString() == alt).GetProperty("searchable").GetBoolean());
    }

    [Fact]
    public async Task Include_in_search_controls_indexing_but_not_field_filters()
    {
        var file = await UploadAsync("photo.png");
        var alt = await FieldAsync("Alt text", "text");
        var link = await FieldAsync("Source", "link");
        await SetAsync(file, alt, "golden retriever");
        await SetAsync(file, link, "https://example.com/kennel");

        Assert.Equal(HttpStatusCode.OK, (await _client.PatchAsJsonAsync($"/api/v1/fields/{alt}", new { searchable = false })).StatusCode);
        Assert.Empty(await NamesAsync("retriever"));
        Assert.Equal(["photo.png"], await NamesAsync("", $"&field.{alt}=golden%20retriever"));
        await SetAsync(file, alt, "golden retriever puppy");
        Assert.Empty(await NamesAsync("puppy"));

        Assert.Equal(HttpStatusCode.OK, (await _client.PatchAsJsonAsync($"/api/v1/fields/{alt}", new { searchable = true })).StatusCode);
        Assert.Equal(["photo.png"], await NamesAsync("puppy"));

        Assert.Equal(HttpStatusCode.OK, (await _client.PatchAsJsonAsync($"/api/v1/fields/{link}", new { searchable = true })).StatusCode);
        Assert.Equal(["photo.png"], await NamesAsync("kennel"));
        Assert.Equal(0, (await ReconcileAsync()).Total);
    }

    [Fact]
    public async Task Tag_rename_merge_and_delete_update_the_index()
    {
        var a = await UploadAsync("a.txt");
        var b = await UploadAsync("b.txt");
        var holiday = await TagAsync(a, "holiday");
        var trip = await TagAsync(b, "trip");

        Assert.Equal(HttpStatusCode.OK, (await _client.PatchAsJsonAsync($"/api/v1/tags/{holiday}", new { name = "vacation" })).StatusCode);
        Assert.Empty(await NamesAsync("holiday"));
        Assert.Equal(["a.txt"], await NamesAsync("vacation"));

        Assert.True((await _client.PostAsJsonAsync($"/api/v1/tags/{trip}/merge", new { into = holiday })).IsSuccessStatusCode);
        Assert.Empty(await NamesAsync("trip"));
        Assert.Equal(["a.txt", "b.txt"], await NamesAsync("vacation"));

        Assert.Equal(HttpStatusCode.NoContent, (await _client.DeleteAsync($"/api/v1/tags/{holiday}")).StatusCode);
        Assert.Empty(await NamesAsync("vacation"));
        Assert.Equal(0, (await ReconcileAsync()).Total);
    }

    [Fact]
    public async Task Bulk_tagging_and_untagging_update_the_index()
    {
        var a = await UploadAsync("a.txt");
        var b = await UploadAsync("b.txt");
        var tagged = await Json(await _client.PostAsJsonAsync("/api/v1/files/bulk", new { action = "tag", ids = new[] { a, b }, tag = "receipts" }));
        Assert.Equal(["a.txt", "b.txt"], await NamesAsync("receipts"));
        var tagId = tagged.GetProperty("tag").GetProperty("id").GetString();
        Assert.True((await _client.PostAsJsonAsync("/api/v1/files/bulk", new { action = "untag", ids = new[] { a }, tagId })).IsSuccessStatusCode);
        Assert.Equal(["b.txt"], await NamesAsync("receipts"));
        Assert.Equal(0, (await ReconcileAsync()).Total);
    }

    [Fact]
    public async Task Field_deletion_and_type_changes_update_the_index()
    {
        var file = await UploadAsync("a.txt");
        var note = await FieldAsync("Note", "text");
        var code = await FieldAsync("Code", "text");
        await SetAsync(file, note, "pineapple");
        await SetAsync(file, code, "1234");
        Assert.Equal(["a.txt"], await NamesAsync("pineapple"));
        Assert.Equal(["a.txt"], await NamesAsync("1234"));

        Assert.Equal(HttpStatusCode.OK, (await _client.PatchAsJsonAsync($"/api/v1/fields/{code}", new { type = "number" })).StatusCode);
        Assert.Empty(await NamesAsync("1234"));
        Assert.Equal(HttpStatusCode.OK, (await _client.PatchAsJsonAsync($"/api/v1/fields/{code}", new { type = "list" })).StatusCode);
        Assert.Equal(["a.txt"], await NamesAsync("1234"));

        Assert.Equal(HttpStatusCode.NoContent, (await _client.DeleteAsync($"/api/v1/fields/{note}")).StatusCode);
        Assert.Empty(await NamesAsync("pineapple"));
        Assert.Equal(0, (await ReconcileAsync()).Total);
    }

    [Fact]
    public async Task Renames_attachment_replacement_trash_and_permanent_deletion_update_the_index()
    {
        var file = await UploadAsync("draft.txt");
        await TagAsync(file, "marmalade");
        await AttachAsync(file, "Notes", "first version quokka");
        await AttachAsync(file, "Notes", "second version wombat");
        Assert.Empty(await NamesAsync("quokka"));
        Assert.Equal(["draft.txt"], await NamesAsync("wombat"));

        var renamed = await _client.PatchAsJsonAsync($"/api/v1/files/{file}", new { name = "final report.txt", revision = await RevisionAsync(file) });
        Assert.Equal(HttpStatusCode.OK, renamed.StatusCode);
        Assert.Equal(["final report.txt"], await NamesAsync("report"));
        Assert.Empty(await NamesAsync("draft"));

        Assert.Equal(HttpStatusCode.NoContent, (await _client.DeleteAsync($"/api/v1/files/{file}")).StatusCode);
        Assert.Empty(await NamesAsync("marmalade"));
        Assert.Equal(HttpStatusCode.OK, (await _client.PostAsync($"/api/v1/trash/{file}/restore", null)).StatusCode);
        Assert.Equal(["final report.txt"], await NamesAsync("marmalade wombat"));

        Assert.Equal(HttpStatusCode.NoContent, (await _client.DeleteAsync($"/api/v1/files/{file}")).StatusCode);
        Assert.Equal(HttpStatusCode.NoContent, (await _client.DeleteAsync($"/api/v1/trash/{file}")).StatusCode);
        Assert.Equal(0, await EntryCountAsync(file));
        Assert.Equal(0, (await ReconcileAsync()).Total);
    }

    [Fact]
    public async Task Search_keeps_folder_scope_and_type_filters()
    {
        var folder = (await Json(await _client.PostAsJsonAsync("/api/v1/folders", new { name = "Bills" }))).GetProperty("id").GetString();
        var inside = await UploadAsync("water.txt");
        var outside = await UploadAsync("power.txt");
        await TagAsync(inside, "utility");
        await TagAsync(outside, "utility");
        Assert.Equal(HttpStatusCode.OK, (await _client.PostAsJsonAsync($"/api/v1/files/{inside}/move", new { folderId = folder, revision = await RevisionAsync(inside) })).StatusCode);

        Assert.Equal(["power.txt", "water.txt"], await NamesAsync("utility"));
        Assert.Equal(["water.txt"], await NamesAsync("utility", $"&folder={folder}"));
        Assert.Equal(["power.txt"], await NamesAsync("utility", "&folder=root"));
        Assert.Equal(["power.txt"], await NamesAsync("-water", "&folder=root"));
    }

    [Fact]
    public async Task Search_never_crosses_users_even_with_the_same_field_keys_and_tags()
    {
        var other = _factory.CreateUser("other");
        using var otherClient = _factory.TokenClient(_factory.IssueToken(other, [.. AvenvailClaims.AllScopes]));

        var mine = await UploadAsync("mine.png");
        var myAlt = await FieldAsync("Alt text", "text", "alt-text");
        await SetAsync(mine, myAlt, "lighthouse at dusk");
        await TagAsync(mine, "shared-name");

        var theirs = await UploadAsync(otherClient, "theirs.png");
        var theirAlt = await FieldAsync(otherClient, "Alt text", "text", "alt-text");
        await SetAsync(otherClient, theirs, theirAlt, "volcano at dawn");
        await TagAsync(otherClient, theirs, "shared-name");

        Assert.Equal(["mine.png"], await NamesAsync("lighthouse"));
        Assert.Empty(await NamesAsync("volcano"));
        Assert.Equal(["theirs.png"], await NamesAsync(otherClient, "volcano"));
        Assert.Empty(await NamesAsync(otherClient, "lighthouse"));
        Assert.Equal(["mine.png"], await NamesAsync("shared-name"));
        Assert.Equal(["theirs.png"], await NamesAsync(otherClient, "shared-name"));
        Assert.Equal(["mine.png"], await NamesAsync("at -volcano"));

        var item = Assert.Single((await PageAsync(_client, "at")).GetProperty("items").EnumerateArray());
        var reason = Assert.Single(item.GetProperty("matches").EnumerateArray());
        Assert.Equal(myAlt, reason.GetProperty("sourceId").GetString());
        Assert.DoesNotContain("volcano", reason.GetRawText(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task Index_entries_with_the_wrong_owner_are_never_returned_or_explained()
    {
        var mine = await UploadAsync("mine.txt");
        await TagAsync(mine, "ordinary");
        var other = _factory.CreateUser("other");
        using var otherClient = _factory.TokenClient(_factory.IssueToken(other, [.. AvenvailClaims.AllScopes]));
        var otherId = other.ToString().ToUpperInvariant();
        await WithDb(db => db.Database.ExecuteSqlAsync($"""
            INSERT INTO "SearchEntries" ("FileId", "OwnerId", "Source", "SourceId", "Body")
            VALUES ({Guid.Parse(mine)}, {otherId}, 'attachment', {Guid.NewGuid()}, 'planted secret')
            """));

        Assert.Empty(await NamesAsync(otherClient, "planted"));
        Assert.Empty(await NamesAsync(otherClient, "ordinary"));
        Assert.Empty(await NamesAsync("planted"));
        Assert.Equal(1, (await ReconcileAsync()).AttachmentsRemoved);
    }

    [Fact]
    public async Task Reconcile_finds_missing_stale_duplicate_and_orphaned_entries()
    {
        var a = await UploadAsync("alpha.txt");
        var b = await UploadAsync("beta.txt");
        var c = await UploadAsync("gamma.txt");
        await TagAsync(a, "kiwi");
        await TagAsync(b, "mango");
        await TagAsync(c, "papaya");
        var orphan = Guid.NewGuid();
        await WithDb(async db =>
        {
            await db.Database.ExecuteSqlAsync($"""DELETE FROM "SearchEntries" WHERE "Body" = 'kiwi'""");
            await db.Database.ExecuteSqlAsync($"""UPDATE "SearchEntries" SET "Body" = 'stale' WHERE "Body" = 'mango'""");
            await db.Database.ExecuteSqlAsync($"""INSERT INTO "SearchEntries" ("FileId", "OwnerId", "Source", "SourceId", "Body") SELECT "FileId", "OwnerId", "Source", "SourceId", "Body" FROM "SearchEntries" WHERE "Body" = 'papaya'""");
            await db.Database.ExecuteSqlAsync($"""INSERT INTO "SearchEntries" ("FileId", "OwnerId", "Source", "SourceId", "Body") SELECT "FileId", "OwnerId", 'tag', {orphan}, 'ghost' FROM "SearchEntries" WHERE "Body" = 'alpha.txt'""");
            await db.Database.ExecuteSqlAsync($"""INSERT INTO "SearchEntries" ("FileId", "OwnerId", "Source", "SourceId", "Body") VALUES ({orphan}, {orphan}, 'name', NULL, 'nofile')""");
            return 0;
        });
        Assert.Empty(await NamesAsync("kiwi"));
        Assert.Equal(["beta.txt"], await NamesAsync("stale"));

        var repair = await ReconcileAsync();
        Assert.Equal(4, repair.FilesRefreshed);
        Assert.Equal(["alpha.txt"], await NamesAsync("kiwi"));
        Assert.Equal(["beta.txt"], await NamesAsync("mango"));
        Assert.Empty(await NamesAsync("stale"));
        Assert.Empty(await NamesAsync("ghost"));
        Assert.Equal(2, await EntryCountAsync(c));
        Assert.Equal(0, await EntryCountAsync(orphan.ToString()));
        Assert.Equal(0, (await ReconcileAsync()).Total);
    }

    [Fact]
    public async Task Rebuild_restores_every_source()
    {
        var file = await UploadAsync("report.txt");
        await TagAsync(file, "quarterly");
        var note = await FieldAsync("Note", "text");
        await SetAsync(file, note, "reviewed by finance");
        await AttachAsync(file, "OCR text", "revenue grew");
        await WithDb(db => db.Database.ExecuteSqlAsync($"""DELETE FROM "SearchEntries" """));
        Assert.Empty(await NamesAsync("quarterly"));

        var repair = await WithDb(db => db.Search.RebuildAsync(db, _factory.Services.GetRequiredService<IStorageProvider>(), NullLogger.Instance, CancellationToken.None));
        Assert.Equal((1, 1), (repair.FilesRefreshed, repair.AttachmentsAdded));
        Assert.Equal(["report.txt"], await NamesAsync("quarterly finance revenue report"));
        Assert.Equal(0, (await ReconcileAsync()).Total);
    }

    [Theory]
    [InlineData("plain words", new[] { "\"plain\"*", "\"words\"*" }, new string[0], "plain words")]
    [InlineData("\"exact phrase\" more", new[] { "\"exact phrase\"", "\"more\"*" }, new string[0], "exact phrase more")]
    [InlineData("keep -drop -\"two words\"", new[] { "\"keep\"*" }, new[] { "\"drop\"*", "\"two words\"" }, "keep")]
    [InlineData("receipt.png", new[] { "\"receipt\"*", "\"png\"*" }, new string[0], "receipt.png")]
    [InlineData("a - b", new[] { "\"a\"*", "\"b\"*" }, new string[0], "a - b")]
    [InlineData("\"unterminated phrase", new[] { "\"unterminated phrase\"" }, new string[0], "unterminated phrase")]
    [InlineData("NEAR(x) OR y*", new[] { "\"NEAR\"*", "\"x\"*", "\"OR\"*", "\"y\"*" }, new string[0], "NEAR(x) OR y*")]
    [InlineData("%_", new string[0], new string[0], "%_")]
    public void Queries_parse_into_safe_terms(string q, string[] include, string[] exclude, string name)
    {
        var query = SearchQuery.Parse(q);
        Assert.Equal(include, query.Include.Select(t => t.Fts));
        Assert.Equal(exclude, query.Exclude.Select(t => t.Fts));
        Assert.Equal(name, query.NameText);
    }

    [Fact]
    public void Queries_use_at_most_eight_terms()
    {
        var query = SearchQuery.Parse(string.Join(' ', Enumerable.Range(0, 20).Select(i => $"w{i}")) + " -x");
        Assert.Equal(SearchQuery.MaxTerms, query.Include.Count + query.Exclude.Count);
    }

    [Fact]
    public async Task Search_input_that_looks_like_operators_or_wildcards_is_harmless()
    {
        var file = await UploadAsync("100%_done.txt");
        await TagAsync(file, "near");
        foreach (var q in new[] { "NEAR(a b)", "\"", "-", "*", "a OR", "^x", "{Body}: x", "100%_", "'; DROP TABLE x; --" })
        {
            Assert.Equal(HttpStatusCode.OK, (await _client.GetAsync($"/api/v1/files?q={Uri.EscapeDataString(q)}")).StatusCode);
        }
        Assert.Equal(["100%_done.txt"], await NamesAsync("100%_"));
    }
}
