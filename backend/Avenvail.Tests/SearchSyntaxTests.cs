using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using Avenvail.Api.FileData;
using Avenvail.Api.Security;

namespace Avenvail.Tests;

public sealed class SearchSyntaxTests : IDisposable
{
    private readonly AvenvailFactory _factory = new();
    private readonly HttpClient _client;

    public SearchSyntaxTests() => _client = _factory.TokenClient(_factory.IssueToken([.. AvenvailClaims.AllScopes]));

    public void Dispose()
    {
        _client.Dispose();
        _factory.Dispose();
    }

    private static string Describe(SyntaxPart p) =>
        (p.Negated ? "-" : "") + p.Kind + (p.Key is null ? "" : $" {p.Key}{p.Op}") + " [" + string.Join("|", p.Values.Select((v, i) => p.Quoted[i] ? $"\"{v}\"" : v)) + "]";

    [Theory]
    [InlineData("cat sofa", "word [cat]; word [sofa]")]
    [InlineData("\"black cat\" -dog -\"wet dog\"", "phrase [\"black cat\"]; -word [dog]; -phrase [\"wet dog\"]")]
    [InlineData("alt-text:cat", "filter alt-text: [cat]")]
    [InlineData("alt-text", "word [alt-text]")]
    [InlineData("Alt-Text:\"black cat\"", "filter alt-text: [\"black cat\"]")]
    [InlineData("alt-text:", "filter alt-text: []")]
    [InlineData("-alt-text:", "-filter alt-text: []")]
    [InlineData("tag:a,b,\"c, d\"", "filter tag: [a|b|\"c, d\"]")]
    [InlineData("rating>3 rating:>=4 due<2026-06-01 due:<=2026-06-01", "filter rating> [3]; filter rating>= [4]; filter due< [2026-06-01]; filter due<= [2026-06-01]")]
    [InlineData("rating>", "filter rating> []")]
    [InlineData("in:\"Tax \\\"returns\\\" \\\\ 2026\"", "filter in: [\"Tax \"returns\" \\ 2026\"]")]
    [InlineData("\"10:30\" 10:30", "phrase [\"10:30\"]; filter 10: [30]")]
    [InlineData("a - b", "word [a]; word [-]; word [b]")]
    [InlineData("\"unclosed phrase", "phrase [\"unclosed phrase\"]")]
    [InlineData("tag:\"unclosed", "filter tag: [\"unclosed\"]")]
    [InlineData("C# https://x", "word [C#]; filter https: [//x]")]
    [InlineData("", "")]
    public void Parser_follows_the_grammar(string q, string expected) =>
        Assert.Equal(expected, string.Join("; ", SearchSyntax.Parse(q).Select(Describe)));

    [Theory]
    [InlineData("cat")]
    [InlineData("black cat")]
    [InlineData("a,b")]
    [InlineData(">3")]
    [InlineData("say \"hi\" \\ bye")]
    [InlineData("-x")]
    public void Quoted_values_read_back_unchanged(string value)
    {
        var part = Assert.Single(SearchSyntax.Parse("tag:" + SearchSyntax.Quote(value)));
        Assert.Equal(":", part.Op);
        Assert.Equal([value], part.Values);
    }

    [Fact]
    public void Positions_cover_each_part()
    {
        const string q = "  cat -tag:\"a b\" rating>3 ";
        var parts = SearchSyntax.Parse(q);
        Assert.Equal(["cat", "-tag:\"a b\"", "rating>3"], parts.Select(p => q.Substring(p.Start, p.Length)));
    }

    private static readonly byte[] Png = [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A, 0, 0, 0, 13, 0x49, 0x48, 0x44, 0x52, 1, 2, 3, 4];
    private static readonly byte[] Pdf = "%PDF-1.7\n"u8.ToArray();

    private async Task<string> UploadAsync(string fileName, string? folderId = null, byte[]? bytes = null)
    {
        var content = new MultipartFormDataContent();
        var file = new ByteArrayContent(bytes ?? "hello"u8.ToArray());
        file.Headers.ContentType = new MediaTypeHeaderValue("application/octet-stream");
        content.Add(file, "file", fileName);
        var response = await _client.PostAsync(folderId is null ? "/api/v1/uploads" : $"/api/v1/uploads?folderId={folderId}", content);
        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        return (await Json(response)).GetProperty("id").GetString()!;
    }

    private async Task<string> FieldAsync(string label, string type, string key, object? options = null, bool? searchable = null)
    {
        var response = await _client.PostAsJsonAsync("/api/v1/fields", new { label, type, key, options, searchable });
        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        return (await Json(response)).GetProperty("id").GetString()!;
    }

    private async Task SetAsync(string fileId, string fieldId, object? value) =>
        Assert.Equal(HttpStatusCode.OK, (await _client.PutAsJsonAsync($"/api/v1/files/{fileId}/fields/{fieldId}", new { value })).StatusCode);

    private async Task TagAsync(string fileId, string name) =>
        Assert.Equal(HttpStatusCode.OK, (await _client.PostAsJsonAsync($"/api/v1/files/{fileId}/tags", new { name })).StatusCode);

    private async Task<string> FolderAsync(string name, string? parentId = null)
    {
        var response = await _client.PostAsJsonAsync("/api/v1/folders", new { name, parentId });
        Assert.True(response.IsSuccessStatusCode, await response.Content.ReadAsStringAsync());
        return (await Json(response)).GetProperty("id").GetString()!;
    }

    private static async Task<JsonElement> Json(HttpResponseMessage response) => await response.Content.ReadFromJsonAsync<JsonElement>();

    private async Task<string[]> NamesAsync(string q, string extra = "")
    {
        var response = await _client.GetAsync($"/api/v1/files?q={Uri.EscapeDataString(q)}{extra}");
        Assert.True(response.IsSuccessStatusCode, $"{q}: {await response.Content.ReadAsStringAsync()}");
        return [.. (await Json(response)).GetProperty("items").EnumerateArray().Select(i => i.GetProperty("name").GetString()!).Order()];
    }

    private async Task<string[]> RankedAsync(string q, string extra = "")
    {
        var response = await _client.GetAsync($"/api/v1/files?sort=best&q={Uri.EscapeDataString(q)}{extra}");
        Assert.True(response.IsSuccessStatusCode, await response.Content.ReadAsStringAsync());
        return [.. (await Json(response)).GetProperty("items").EnumerateArray().Select(i => i.GetProperty("name").GetString()!)];
    }

    private async Task<string[]> ProblemsAsync(string q)
    {
        var response = await _client.GetAsync($"/api/v1/files?q={Uri.EscapeDataString(q)}");
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        var body = await Json(response);
        Assert.Equal("search_invalid", body.GetProperty("code").GetString());
        return [.. body.GetProperty("args").GetProperty("problems").EnumerateArray().Select(p => p.GetProperty("code").GetString()!)];
    }

    [Fact]
    public async Task Field_filters_match_by_type()
    {
        var alt = await FieldAsync("Alt text", "long-text", "alt-text");
        var note = await FieldAsync("Note", "text", "note", searchable: false);
        var status = await FieldAsync("Status", "choice", "status", options: new[] { "Draft", "Done" });
        var people = await FieldAsync("People", "list", "people");
        var rating = await FieldAsync("Rating", "number", "rating");
        var due = await FieldAsync("Due", "date", "due");
        var ok = await FieldAsync("Reviewed", "boolean", "reviewed");

        var a = await UploadAsync("a.jpg");
        await SetAsync(a, alt, "A black cat asleep on a sofa");
        await SetAsync(a, note, "keep forever");
        await SetAsync(a, status, "Done");
        await SetAsync(a, people, new[] { "Ana", "Ben" });
        await SetAsync(a, rating, 4);
        await SetAsync(a, due, "2026-06-01");
        await SetAsync(a, ok, true);
        var b = await UploadAsync("b.jpg");
        await SetAsync(b, alt, "A dog with a cat toy");
        await SetAsync(b, status, "Draft");
        await SetAsync(b, people, new[] { "Cy" });
        await SetAsync(b, rating, 2);
        await SetAsync(b, due, "2026-07-01");
        await SetAsync(b, ok, false);
        await UploadAsync("c.jpg");

        Assert.Equal(["a.jpg", "b.jpg"], await NamesAsync("alt-text:cat"));
        Assert.Equal(["a.jpg"], await NamesAsync("alt-text:\"black cat\""));
        Assert.Equal(["a.jpg"], await NamesAsync("alt-text:\"black cat\",nothing"));
        Assert.Equal(["b.jpg"], await NamesAsync("alt-text:dog,horse"));
        Assert.Equal(["a.jpg"], await NamesAsync("note:EVER"));
        Assert.Equal(["a.jpg"], await NamesAsync("status:done"));
        Assert.Equal(["a.jpg", "b.jpg"], await NamesAsync("status:done,draft"));
        Assert.Equal(["a.jpg"], await NamesAsync("people:ben"));
        Assert.Equal(["a.jpg", "b.jpg"], await NamesAsync("people:ben,cy"));
        Assert.Equal(["a.jpg"], await NamesAsync("rating>3"));
        Assert.Equal(["a.jpg"], await NamesAsync("rating:>=4"));
        Assert.Equal(["b.jpg"], await NamesAsync("rating<=2"));
        Assert.Equal(["b.jpg"], await NamesAsync("rating:2"));
        Assert.Equal(["a.jpg"], await NamesAsync("due<2026-07-01"));
        Assert.Equal(["b.jpg"], await NamesAsync("due:2026-07-01"));
        Assert.Equal(["a.jpg"], await NamesAsync("reviewed:yes"));
        Assert.Equal(["b.jpg"], await NamesAsync("reviewed:false"));
        Assert.Equal(["a.jpg"], await NamesAsync("note:"));
        Assert.Equal(["b.jpg", "c.jpg"], await NamesAsync("-note:"));
        Assert.Equal(["b.jpg", "c.jpg"], await NamesAsync("-rating>3"));
        Assert.Equal(["a.jpg"], await NamesAsync("alt-text:cat rating>3 status:done"));
        Assert.Equal(["a.jpg"], await NamesAsync("sofa alt-text:cat"));

        var page = await Json(await _client.GetAsync($"/api/v1/files?q={Uri.EscapeDataString("alt-text:\"black cat\"")}"));
        var match = Assert.Single(page.GetProperty("items")[0].GetProperty("matches").EnumerateArray());
        Assert.Equal("Alt text", match.GetProperty("sourceName").GetString());
        Assert.Equal(["black cat"], match.GetProperty("parts").EnumerateArray().Where(x => x.GetProperty("hit").GetBoolean()).Select(x => x.GetProperty("text").GetString()));
    }

    [Fact]
    public async Task Built_in_filters_cover_tags_types_and_folders()
    {
        var work = await FolderAsync("Work");
        var shots = await FolderAsync("Screenshots", work);
        var nested = await FolderAsync("Old", shots);
        var home = await FolderAsync("Home");
        var homeShots = await FolderAsync("Screenshots", home);

        var a = await UploadAsync("a.png", shots, Png);
        await TagAsync(a, "receipts");
        await TagAsync(a, "Tax Year");
        var b = await UploadAsync("b.txt", nested);
        await TagAsync(b, "receipts");
        var c = await UploadAsync("c.png", homeShots, Png);
        await UploadAsync("d.pdf", bytes: Pdf);

        Assert.Equal(["a.png", "b.txt"], await NamesAsync("tag:RECEIPTS"));
        Assert.Equal(["a.png"], await NamesAsync("tag:receipts tag:\"tax year\""));
        Assert.Equal(["a.png", "b.txt"], await NamesAsync("tag:\"tax year\",receipts"));
        Assert.Equal(["c.png", "d.pdf"], await NamesAsync("-tag:receipts"));
        Assert.Equal(["a.png", "b.txt"], await NamesAsync("tag:"));
        Assert.Equal(["c.png", "d.pdf"], await NamesAsync("-tag:"));
        Assert.Equal(["a.png", "c.png"], await NamesAsync("type:image"));
        Assert.Equal(["a.png", "b.txt", "c.png"], await NamesAsync("type:image,text"));
        Assert.Equal(["b.txt", "d.pdf"], await NamesAsync("-type:image"));
        Assert.Equal(["a.png", "b.txt"], await NamesAsync("in:work"));
        Assert.Equal(["a.png", "b.txt"], await NamesAsync("in:\"Work/Screenshots\""));
        Assert.Equal(["c.png"], await NamesAsync("in:Home/Screenshots"));
        Assert.Equal(["b.txt"], await NamesAsync("in:old"));
        Assert.Equal(["c.png", "d.pdf"], await NamesAsync("-in:work"));
        Assert.Equal(["a.png"], await NamesAsync("in:work type:image", $"&folder={shots}"));

        var parse = await Json(await _client.GetAsync($"/api/v1/files/search-query?q={Uri.EscapeDataString("in:Screenshots")}"));
        var problem = parse.GetProperty("parts")[0].GetProperty("problem");
        Assert.Equal("search_folder_ambiguous", problem.GetProperty("code").GetString());
        Assert.Equal("Home/Screenshots, Work/Screenshots", problem.GetProperty("args").GetProperty("paths").GetString());
    }

    [Fact]
    public async Task Invalid_filters_are_reported_and_never_run()
    {
        await FieldAsync("Notes", "text", "notes");
        await FieldAsync("Rating", "number", "rating");
        await FieldAsync("Due", "date", "due");
        await FieldAsync("Reviewed", "boolean", "reviewed");
        await FieldAsync("Status", "choice", "status", options: new[] { "Draft" });
        await UploadAsync("a.txt");

        Assert.Equal(["search_field_unknown"], await ProblemsAsync("alt-txt:cat"));
        Assert.Equal(["search_field_unknown"], await ProblemsAsync("10:30"));
        Assert.Equal(["search_comparison_unsupported"], await ProblemsAsync("notes>3"));
        Assert.Equal(["search_comparison_unsupported"], await ProblemsAsync("tag>3"));
        Assert.Equal(["search_number_invalid"], await ProblemsAsync("rating:lots"));
        Assert.Equal(["search_date_invalid"], await ProblemsAsync("due<tomorrow"));
        Assert.Equal(["search_boolean_invalid"], await ProblemsAsync("reviewed:maybe"));
        Assert.Equal(["search_choice_unknown"], await ProblemsAsync("status:done"));
        Assert.Equal(["search_tag_unknown"], await ProblemsAsync("a tag:nope"));
        Assert.Equal(["search_type_unknown"], await ProblemsAsync("type:picture"));
        Assert.Equal(["search_folder_unknown"], await ProblemsAsync("in:nowhere"));
        Assert.Equal(["search_value_required"], await ProblemsAsync("type:"));
        Assert.Equal(["search_value_required"], await ProblemsAsync("rating>"));
        Assert.Equal(["search_value_no_words"], await ProblemsAsync("notes:\"!!\""));
        Assert.Equal(["search_too_many_filters"], await ProblemsAsync(string.Join(' ', Enumerable.Repeat("tag:", 11))));

        Assert.Empty(await NamesAsync("\"10:30\""));
        var parse = await Json(await _client.GetAsync($"/api/v1/files/search-query?q={Uri.EscapeDataString("cat notes:x alt:y")}"));
        var parts = parse.GetProperty("parts").EnumerateArray().ToList();
        Assert.Equal(3, parts.Count);
        Assert.Equal(JsonValueKind.Null, parts[1].GetProperty("problem").ValueKind);
        Assert.Equal("Notes", parts[1].GetProperty("label").GetString());
        Assert.Equal("search_field_unknown", parts[2].GetProperty("problem").GetProperty("code").GetString());
        Assert.Equal(12, parts[2].GetProperty("start").GetInt32());
    }

    [Fact]
    public async Task Field_keys_resolve_to_the_callers_own_fields()
    {
        var mine = await FieldAsync("Alt text", "text", "alt-text");
        var a = await UploadAsync("mine.jpg");
        await SetAsync(a, mine, "cat");

        var other = _factory.CreateUser("other");
        using var otherClient = _factory.TokenClient(_factory.IssueToken(other, [.. AvenvailClaims.AllScopes]));
        var theirs = (await Json(await otherClient.PostAsJsonAsync("/api/v1/fields", new { label = "Alt text", type = "text", key = "alt-text" }))).GetProperty("id").GetString()!;
        var upload = new MultipartFormDataContent { { new ByteArrayContent("x"u8.ToArray()), "file", "theirs.jpg" } };
        var b = (await Json(await otherClient.PostAsync("/api/v1/uploads", upload))).GetProperty("id").GetString()!;
        Assert.Equal(HttpStatusCode.OK, (await otherClient.PutAsJsonAsync($"/api/v1/files/{b}/fields/{theirs}", new { value = "cat" })).StatusCode);
        await otherClient.PostAsJsonAsync($"/api/v1/files/{b}/tags", new { name = "secret" });

        Assert.Equal(["mine.jpg"], await NamesAsync("alt-text:cat"));
        var theirNames = (await Json(await otherClient.GetAsync("/api/v1/files?q=alt-text:cat"))).GetProperty("items").EnumerateArray().Select(i => i.GetProperty("name").GetString()).ToList();
        Assert.Equal(["theirs.jpg"], theirNames);
        Assert.Equal(["search_tag_unknown"], await ProblemsAsync("tag:secret"));
        var parsed = await Json(await _client.GetAsync("/api/v1/files/search-query?q=alt-text:cat"));
        Assert.Equal(mine, parsed.GetProperty("parts")[0].GetProperty("fieldId").GetString());
    }

    [Fact]
    public async Task Reserved_keys_are_kept_for_search()
    {
        var response = await _client.PostAsJsonAsync("/api/v1/fields", new { label = "Type", type = "text", key = "type" });
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Equal("field_key_reserved", (await Json(response)).GetProperty("code").GetString());
        var auto = await Json(await _client.PostAsJsonAsync("/api/v1/fields", new { label = "Type", type = "text" }));
        Assert.Equal("type-field", auto.GetProperty("key").GetString());
    }

    [Fact]
    public async Task Best_match_favors_names_then_tags_then_fields_then_attachments()
    {
        var alt = await FieldAsync("Alt text", "text", "alt-text");
        var attachment = await UploadAsync("notes.txt");
        await _client.PostAsJsonAsync($"/api/v1/files/{attachment}/attachments", new { name = "OCR", kind = "text", text = "an invoice from the plumber" });
        var field = await UploadAsync("scan.jpg");
        await SetAsync(field, alt, "a paper invoice");
        var tag = await UploadAsync("photo.jpg");
        await TagAsync(tag, "invoices");
        var exactTag = await UploadAsync("photo2.jpg");
        await TagAsync(exactTag, "invoice");
        await UploadAsync("invoice-2026.pdf", bytes: Pdf);
        await UploadAsync("invoice.pdf", bytes: Pdf);
        await UploadAsync("old invoice.pdf", bytes: Pdf);

        Assert.Equal(["invoice.pdf", "invoice-2026.pdf", "old invoice.pdf", "photo2.jpg", "photo.jpg", "scan.jpg", "notes.txt"], await RankedAsync("invoice"));

        var many = await UploadAsync("many.txt");
        await SetAsync(many, alt, "plumber");
        await _client.PostAsJsonAsync($"/api/v1/files/{many}/attachments", new { name = "A", kind = "text", text = "plumber plumber" });
        await TagAsync(many, "plumbing");
        await UploadAsync("plumber.txt");
        Assert.Equal("plumber.txt", (await RankedAsync("plumber"))[0]);
        Assert.Equal(["invoice.pdf", "invoice-2026.pdf", "old invoice.pdf"], await RankedAsync("invoice type:document"));
    }

    [Fact]
    public async Task Best_match_pages_without_gaps_or_repeats()
    {
        var alt = await FieldAsync("Alt text", "text", "alt-text");
        for (var i = 0; i < 7; i++)
        {
            var id = await UploadAsync($"photo-{i}.jpg");
            if (i % 2 == 0)
            {
                await SetAsync(id, alt, "cat");
            }
            else
            {
                await _client.PostAsJsonAsync($"/api/v1/files/{id}/attachments", new { name = "OCR", kind = "text", text = "a cat" });
            }
        }
        var seen = new List<string>();
        string? cursor = null;
        do
        {
            var page = await Json(await _client.GetAsync($"/api/v1/files?sort=best&q=cat&limit=2{(cursor is null ? "" : $"&cursor={cursor}")}"));
            seen.AddRange(page.GetProperty("items").EnumerateArray().Select(i => i.GetProperty("name").GetString()!));
            cursor = page.GetProperty("nextCursor").GetString();
        }
        while (cursor is not null);
        Assert.Equal(7, seen.Count);
        Assert.Equal(7, seen.Distinct().Count());
        Assert.Equal(["photo-6.jpg", "photo-4.jpg", "photo-2.jpg", "photo-0.jpg", "photo-5.jpg", "photo-3.jpg", "photo-1.jpg"], seen);
        Assert.Equal("photo-6.jpg", (await RankedAsync(""))[0]);
    }
}
