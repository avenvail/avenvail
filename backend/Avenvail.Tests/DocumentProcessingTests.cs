using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Avenvail.Api.Data;
using Avenvail.Api.FileData;
using Avenvail.Api.Jobs;
using Avenvail.Api.Processing;
using Avenvail.Api.Files;
using Avenvail.Api.Library;
using Avenvail.Api.Security;
using Avenvail.Api.Workflows;
using Avenvail.Plugins;
using Avenvail.Plugins.Workflows;
using Avenvail.Plugins.Documents;

namespace Avenvail.Tests;

/// <summary>Document text read on upload and stored as a searchable attachment.</summary>
public sealed class DocumentProcessingTests : IDisposable
{
    private const string Processor = "avenvail.documents.text";

    private readonly AvenvailFactory _factory = new();
    private readonly HttpClient _client;

    public DocumentProcessingTests() => _client = _factory.TokenClient(_factory.IssueToken([.. AvenvailClaims.AllScopes]));

    public void Dispose()
    {
        _client.Dispose();
        _factory.Dispose();
    }

    private async Task<string> UploadAsync(byte[] bytes, string name)
    {
        var content = new MultipartFormDataContent();
        var file = new ByteArrayContent(bytes);
        file.Headers.ContentType = new MediaTypeHeaderValue("application/octet-stream");
        content.Add(file, "file", name);
        var response = await _client.PostAsync("/api/v1/uploads", content);
        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        var id = (await response.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("id").GetString()!;
        await RunJobsAsync();
        return id;
    }

    private async Task RunJobsAsync()
    {
        var runner = _factory.Services.GetRequiredService<JobRunner>();
        while (await runner.ClaimAsync("test", CancellationToken.None) is { } job)
        {
            await runner.RunAsync(job, CancellationToken.None);
        }
    }

    private async Task<JsonElement[]> AttachmentsAsync(string fileId) =>
        [.. (await _client.GetFromJsonAsync<JsonElement>($"/api/v1/files/{fileId}/attachments")).EnumerateArray()];

    private async Task<string> TextAsync(string fileId, JsonElement attachment) =>
        await _client.GetStringAsync($"/api/v1/files/{fileId}/attachments/{attachment.GetProperty("id").GetString()}/content");

    private async Task<JsonElement> RunAsync(string fileId) =>
        (await _client.GetFromJsonAsync<JsonElement>($"/api/v1/files/{fileId}")).GetProperty("processing").EnumerateArray()
            .Single(p => p.GetProperty("processor").GetString() == Processor);

    private async Task<string[]> SearchAsync(string q) =>
        [.. (await _client.GetFromJsonAsync<JsonElement>($"/api/v1/files?q={Uri.EscapeDataString(q)}")).GetProperty("items").EnumerateArray().Select(i => i.GetProperty("id").GetString()!)];

    [Fact]
    public async Task A_word_document_s_text_is_stored_as_an_attachment_that_search_finds()
    {
        var file = await UploadAsync(TestDocuments.Word("Lease agreement for Flat 4B", "Rent is due on the first"), "lease.docx");

        var attachment = Assert.Single(await AttachmentsAsync(file));
        Assert.Equal("Document text", attachment.GetProperty("name").GetString());
        Assert.Equal("text", attachment.GetProperty("kind").GetString());
        Assert.Equal("processor", attachment.GetProperty("provenance").GetProperty("source").GetString());
        Assert.Equal("Lease agreement for Flat 4B\nRent is due on the first", await TextAsync(file, attachment));
        Assert.Equal("succeeded", (await RunAsync(file)).GetProperty("state").GetString());

        Assert.Equal([file], await SearchAsync("rent due"));
        var match = (await _client.GetFromJsonAsync<JsonElement>("/api/v1/files?q=lease+agreement")).GetProperty("items")[0]
            .GetProperty("matches").EnumerateArray().Single(m => m.GetProperty("kind").GetString() == "attachment");
        Assert.Equal("Document text", match.GetProperty("sourceName").GetString());
    }

    [Fact]
    public async Task The_file_list_links_each_document_to_its_text_and_serves_the_start_of_it()
    {
        var lease = await UploadAsync(TestDocuments.Word("Lease agreement for Flat 4B", "Rent is due on the first"), "lease.docx");
        var scan = await UploadAsync(TestDocuments.Pdf(""), "scan.pdf");

        var items = (await _client.GetFromJsonAsync<JsonElement>("/api/v1/files")).GetProperty("items").EnumerateArray().ToList();
        var attachment = Assert.Single(await AttachmentsAsync(lease));
        var textUrl = items.Single(i => i.GetProperty("id").GetString() == lease).GetProperty("textUrl").GetString();
        Assert.Equal(attachment.GetProperty("contentUrl").GetString(), textUrl);
        Assert.Equal(JsonValueKind.Null, items.Single(i => i.GetProperty("id").GetString() == scan).GetProperty("textUrl").ValueKind);

        using var request = new HttpRequestMessage(HttpMethod.Get, textUrl);
        request.Headers.Range = new RangeHeaderValue(0, 4);
        using var response = await _client.SendAsync(request);
        Assert.Equal(HttpStatusCode.PartialContent, response.StatusCode);
        Assert.Equal("Lease", await response.Content.ReadAsStringAsync());
        Assert.Equal("bytes 0-4/52", response.Content.Headers.ContentRange?.ToString());
        Assert.Equal("text/plain; charset=utf-8", response.Content.Headers.ContentType?.ToString());

        using var beyond = new HttpRequestMessage(HttpMethod.Get, textUrl);
        beyond.Headers.Range = new RangeHeaderValue(500, null);
        using var whole = await _client.SendAsync(beyond);
        Assert.Equal(HttpStatusCode.OK, whole.StatusCode);
        Assert.Equal("Lease agreement for Flat 4B\nRent is due on the first", await whole.Content.ReadAsStringAsync());
    }

    [Fact]
    public async Task Pdf_text_layers_are_searchable_and_scanned_pages_store_nothing()
    {
        var report = await UploadAsync(TestDocuments.Pdf("Invoice 48213 from Acme"), "invoice.pdf");
        var scan = await UploadAsync(TestDocuments.Pdf(""), "scan.pdf");

        Assert.Equal([report], await SearchAsync("48213"));
        Assert.Empty(await AttachmentsAsync(scan));
        Assert.Equal("succeeded", (await RunAsync(scan)).GetProperty("state").GetString());
    }

    [Fact]
    public async Task Processing_again_replaces_the_text_and_leaves_other_attachments_alone()
    {
        var file = await UploadAsync("Meeting notes about the budget"u8.ToArray(), "notes.md");
        var note = await _client.PostAsJsonAsync($"/api/v1/files/{file}/attachments", new { name = "Summary", kind = "text", text = "Budget meeting" });
        Assert.Equal(HttpStatusCode.Created, note.StatusCode);

        Assert.Equal(HttpStatusCode.OK, (await _client.PostAsync($"/api/v1/files/{file}/reprocess", null)).StatusCode);
        await RunJobsAsync();

        var attachments = await AttachmentsAsync(file);
        Assert.Equal(["Document text", "Summary"], attachments.Select(a => a.GetProperty("name").GetString()).Order());
        Assert.Equal(1, await WithDb(db => db.Set<Attachment>().CountAsync(a => a.Source == ProvenanceSources.Processor)));
        Assert.Equal(0, await WithDb(db => db.Blobs.CountAsync(b => b.State == BlobState.Pending || b.State == BlobState.PendingDelete)));
    }

    [Fact]
    public async Task An_attachment_named_document_text_from_someone_else_is_kept()
    {
        var file = await UploadAsync("first version"u8.ToArray(), "draft.txt");
        var own = Assert.Single(await AttachmentsAsync(file));
        Assert.Equal(HttpStatusCode.NoContent, (await _client.DeleteAsync($"/api/v1/files/{file}/attachments/{own.GetProperty("id").GetString()}")).StatusCode);
        var mine = await _client.PostAsJsonAsync($"/api/v1/files/{file}/attachments", new { name = "Document text", kind = "text", text = "My own words" });
        Assert.Equal(HttpStatusCode.Created, mine.StatusCode);

        Assert.Equal(HttpStatusCode.OK, (await _client.PostAsync($"/api/v1/files/{file}/reprocess", null)).StatusCode);
        await RunJobsAsync();

        var attachment = Assert.Single(await AttachmentsAsync(file));
        Assert.Equal("My own words", await TextAsync(file, attachment));
        Assert.Equal("succeeded", (await RunAsync(file)).GetProperty("state").GetString());
        Assert.Equal(0, await WithDb(db => db.Blobs.CountAsync(b => b.State == BlobState.Pending || b.State == BlobState.PendingDelete)));
    }

    [Fact]
    public async Task A_damaged_document_shows_why_on_the_file()
    {
        var file = await UploadAsync(TestDocuments.Zip(("word/other.xml", "<a/>")), "broken.docx");

        var run = await RunAsync(file);
        Assert.Equal("failed", run.GetProperty("state").GetString());
        Assert.Equal("The document has no body.", run.GetProperty("error").GetString());
        Assert.Empty(await AttachmentsAsync(file));
    }

    [Fact]
    public async Task Images_and_archives_are_skipped()
    {
        var image = await UploadAsync(ProcessingTests.Png(4, 4), "a.png");
        var archive = await UploadAsync(TestDocuments.Zip(("a.txt", "inside")), "a.zip");

        foreach (var file in new[] { image, archive })
        {
            var processing = (await _client.GetFromJsonAsync<JsonElement>($"/api/v1/files/{file}")).GetProperty("processing").EnumerateArray();
            Assert.DoesNotContain(processing, p => p.GetProperty("processor").GetString() == Processor);
        }
        Assert.Equal(0, await WithDb(db => db.ProcessorRuns.CountAsync(r => r.Processor == Processor && r.State != ProcessorRunState.Skipped)));
    }

    [Fact]
    public void Text_is_cut_on_a_character_boundary()
    {
        Assert.Equal("ab", TextLimits.CutUtf8("abc", 2));
        Assert.Equal("a", TextLimits.CutUtf8("aé", 2));
        Assert.Equal("a😀", TextLimits.CutUtf8("a😀b", 5));
        Assert.Equal("a", TextLimits.CutUtf8("a😀b", 4));
        Assert.Equal("a", TextLimits.Preview("a😀b", 2));
        Assert.Equal("a😀", TextLimits.Preview("a😀b", 3));
        Assert.Equal("ab", TextLimits.Preview("ab", 5));
    }

    [Theory]
    [InlineData(new byte[] { 0xFF, 0xFE, (byte)'h', 0, (byte)'i', 0 }, ContentTypes.Utf16LeText)]
    [InlineData(new byte[] { 0xFE, 0xFF, 0, (byte)'h', 0, (byte)'i' }, ContentTypes.Utf16BeText)]
    [InlineData(new byte[] { (byte)'G', (byte)'r', 0xFC, 0xDF, (byte)'e', 0x0A }, ContentTypes.Latin1Text)]
    [InlineData(new byte[] { (byte)'p', (byte)'l', (byte)'a', (byte)'i', (byte)'n' }, ContentTypes.PlainText)]
    [InlineData(new byte[] { 0xFE, 0xFF, 0x00, 0x01, 0x00, 0x02 }, ContentTypes.OctetStream)]
    [InlineData(new byte[] { 0x80, 0x81, 0x01, 0x02 }, ContentTypes.OctetStream)]
    [InlineData(new byte[] { 0, 1, 2 }, ContentTypes.OctetStream)]
    public void Text_in_other_encodings_is_detected_but_never_served_inline(byte[] prefix, string expected)
    {
        Assert.Equal(expected, ContentTypes.Detect(prefix, "notes.txt"));
        if (expected != ContentTypes.PlainText)
        {
            Assert.False(ContentTypes.ServingPolicy(expected).Inline);
        }
    }

    [Theory]
    [InlineData("bill.eml", "Subject: Your bill\r\n\r\nDue Friday", "utf-8", ContentTypes.Email)]
    [InlineData("BILL.EML", "Subject: Your bill\r\n\r\nDue Friday", "utf-8", ContentTypes.Email)]
    [InlineData("bill.eml", "Subject: Café\r\n\r\nDue Friday", "utf-8", ContentTypes.Email)]
    [InlineData("bill.eml", "Subject: Café\r\n\r\nDue Friday", "iso-8859-1", ContentTypes.Email)]
    [InlineData("bill.eml", "\uFEFFSubject: Café", "utf-16", ContentTypes.Utf16LeText)]
    [InlineData("bill.txt", "Subject: Your bill\r\n\r\nDue Friday", "utf-8", ContentTypes.PlainText)]
    [InlineData("bill.eml", "\0\u0001\u0002", "utf-8", ContentTypes.OctetStream)]
    [InlineData("bill.eml", "%PDF-1.7", "utf-8", "application/pdf")]
    public void Emails_are_recognized_by_their_extension(string name, string content, string encoding, string expected) =>
        Assert.Equal(expected, ContentTypes.Detect(System.Text.Encoding.GetEncoding(encoding).GetBytes(content), name));

    [Fact]
    public void Emails_are_never_served_inline() =>
        Assert.Equal((ContentTypes.OctetStream, false), ContentTypes.ServingPolicy(ContentTypes.Email));

    [Fact]
    public async Task Latin1_emails_keep_their_accents_on_share_pages_in_workflows_and_for_assistants()
    {
        var bytes = System.Text.Encoding.Latin1.GetBytes("Subject: Bill\r\nContent-Type: text/plain; charset=iso-8859-1\r\n\r\nCafé Zoë, due Friday\r\n");
        var id = await UploadAsync(bytes, "cafe.eml");
        var share = await (await _client.PostAsJsonAsync($"/api/v1/files/{id}/shares", new { })).Content.ReadFromJsonAsync<JsonElement>();
        using var visitor = _factory.AnonymousClient();
        var page = WebUtility.HtmlDecode(await visitor.GetStringAsync(new Uri(share.GetProperty("url").GetString()!).AbsolutePath));
        Assert.Contains("Café Zoë, due Friday", page);

        using var scope = _factory.Services.CreateScope();
        var run = new RunIdentity(Guid.NewGuid(), Guid.NewGuid(), _factory.AdminId(), 0, [], "read");
        var workflow = await TextSources.ReadAsync(scope.ServiceProvider, run, new TextInput { File = new FileRef(Guid.Parse(id)) }, 1000, CancellationToken.None);
        Assert.Contains("Café Zoë, due Friday", workflow.Text);

        var library = scope.ServiceProvider.GetRequiredService<LibraryContent>();
        var actor = new LibraryActor(_factory.AdminId(), null);
        var read = (await library.ReadTextAsync(actor, Guid.Parse(id), null, 0, 1000, CancellationToken.None)).Value!;
        Assert.Equal(TextSourceKinds.Attachment, read.Source);
        Assert.Contains("Café Zoë, due Friday", read.Text);
        Assert.DoesNotContain("Content-Type", read.Text);

        var attachment = Assert.Single(await AttachmentsAsync(id)).GetProperty("id").GetString();
        Assert.Equal(HttpStatusCode.NoContent, (await _client.DeleteAsync($"/api/v1/files/{id}/attachments/{attachment}")).StatusCode);
        var source = (await library.ReadTextAsync(actor, Guid.Parse(id), null, 0, 1000, CancellationToken.None)).Value!;
        Assert.Equal(TextSourceKinds.File, source.Source);
        Assert.Contains("Café Zoë, due Friday", source.Text);
    }

    [Fact]
    public async Task An_email_is_a_searchable_document_that_only_downloads()
    {
        var email = await UploadAsync(TestDocuments.Email("Water bill", "<p onclick=\"alert(1)\">Due Friday</p>", "text/html"), "water.eml");
        var note = await UploadAsync(TestDocuments.Email("Water note", "Due Friday"), "water.txt");

        Assert.Equal(ContentTypes.Email, (await _client.GetFromJsonAsync<JsonElement>($"/api/v1/files/{email}")).GetProperty("mimeType").GetString());
        Assert.Contains("Due Friday", await TextAsync(email, Assert.Single(await AttachmentsAsync(email))));
        Assert.Equal([email], await SearchAsync("friday type:document"));
        Assert.Equal([note], await SearchAsync("friday type:text"));

        var content = await _client.GetAsync($"/api/v1/files/{email}/content");
        Assert.Equal("application/octet-stream", content.Content.Headers.ContentType?.MediaType);
        Assert.Equal("attachment", content.Content.Headers.ContentDisposition?.DispositionType);

        var share = await (await _client.PostAsJsonAsync($"/api/v1/files/{email}/shares", new { })).Content.ReadFromJsonAsync<JsonElement>();
        var url = new Uri(share.GetProperty("url").GetString()!).AbsolutePath;
        using var visitor = _factory.AnonymousClient();
        var page = await visitor.GetStringAsync(url);
        Assert.Contains("Subject: Water bill", page);
        Assert.DoesNotContain("<p onclick", page);
        var raw = await visitor.GetAsync($"{url}/raw");
        Assert.Equal("application/octet-stream", raw.Content.Headers.ContentType?.MediaType);
        Assert.Equal("attachment", raw.Content.Headers.ContentDisposition?.DispositionType);
    }

    [Fact]
    public void Utf16_markup_keeps_its_html_type_with_its_charset()
    {
        byte[] html = [0xFF, 0xFE, .. System.Text.Encoding.Unicode.GetBytes("<p>Hi</p>")];

        Assert.Equal("text/html; charset=utf-16le", ContentTypes.Detect(html, "page.html"));
        Assert.Equal(ContentTypes.Utf16LeText, ContentTypes.Detect(html, "page.txt"));
        Assert.False(ContentTypes.ServingPolicy("text/html; charset=utf-16le").Inline);
    }

    [Fact]
    public async Task A_utf16_web_page_stores_its_visible_text_not_its_markup()
    {
        var page = await UploadAsync([0xFF, 0xFE, .. System.Text.Encoding.Unicode.GetBytes("<html><head><style>p{}</style></head><body><p>Quarterly memo</p></body></html>")], "memo.html");

        Assert.Equal("Quarterly memo", await TextAsync(page, Assert.Single(await AttachmentsAsync(page))));
    }

    [Fact]
    public async Task Utf16_and_latin1_text_files_are_read_and_searchable()
    {
        var utf16 = await UploadAsync([0xFF, 0xFE, .. System.Text.Encoding.Unicode.GetBytes("Grüße aus der Buchhaltung")], "utf16.txt");
        var latin1 = await UploadAsync(System.Text.Encoding.Latin1.GetBytes("Café receipt for Zoë\n"), "latin1.txt");

        Assert.Equal([utf16], await SearchAsync("buchhaltung"));
        Assert.Equal([latin1], await SearchAsync("zoë"));
        Assert.Equal("Grüße aus der Buchhaltung", await TextAsync(utf16, Assert.Single(await AttachmentsAsync(utf16))));
        Assert.Equal(ContentTypes.Utf16LeText, (await _client.GetFromJsonAsync<JsonElement>($"/api/v1/files/{utf16}")).GetProperty("mimeType").GetString());
        var download = await _client.GetAsync($"/api/v1/files/{latin1}/content");
        Assert.Equal("application/octet-stream", download.Content.Headers.ContentType?.MediaType);
    }

    [Fact]
    public async Task A_file_with_the_most_attachments_still_processes_without_its_text()
    {
        var file = await UploadAsync("Quarterly numbers"u8.ToArray(), "numbers.txt");
        var own = Assert.Single(await AttachmentsAsync(file));
        Assert.Equal(HttpStatusCode.NoContent, (await _client.DeleteAsync($"/api/v1/files/{file}/attachments/{own.GetProperty("id").GetString()}")).StatusCode);
        for (var i = 0; i < Attachments.MaxPerFile; i++)
        {
            Assert.Equal(HttpStatusCode.Created, (await _client.PostAsJsonAsync($"/api/v1/files/{file}/attachments", new { name = $"Note {i}", kind = "text", text = "x" })).StatusCode);
        }

        Assert.Equal(HttpStatusCode.OK, (await _client.PostAsync($"/api/v1/files/{file}/reprocess", null)).StatusCode);
        await RunJobsAsync();

        Assert.Equal(Attachments.MaxPerFile, (await AttachmentsAsync(file)).Length);
        Assert.DoesNotContain(await AttachmentsAsync(file), a => a.GetProperty("name").GetString() == "Document text");
        Assert.Equal("succeeded", (await RunAsync(file)).GetProperty("state").GetString());
        Assert.Equal(0, await WithDb(db => db.Blobs.CountAsync(b => b.State == BlobState.Pending || b.State == BlobState.PendingDelete)));
    }

    [Fact]
    public async Task Documents_uploaded_before_the_processor_existed_are_read_by_the_backlog()
    {
        var file = await UploadAsync(TestDocuments.Word("Signed lease from 2024"), "old-lease.docx");
        var text = Assert.Single(await AttachmentsAsync(file));
        Assert.Equal(HttpStatusCode.NoContent, (await _client.DeleteAsync($"/api/v1/files/{file}/attachments/{text.GetProperty("id").GetString()}")).StatusCode);
        await WithDb(db => db.ProcessorRuns.Where(r => r.Processor == Processor).ExecuteDeleteAsync());
        Assert.Empty(await SearchAsync("signed"));

        using (var scope = _factory.Services.CreateScope())
        {
            await scope.ServiceProvider.GetRequiredService<JobQueue>().EnqueueAsync(ProcessBacklogJob.Type);
        }
        await RunJobsAsync();

        Assert.Equal([file], await SearchAsync("signed"));
        Assert.Equal("succeeded", (await RunAsync(file)).GetProperty("state").GetString());
    }

    [Fact]
    public async Task The_processor_stops_when_its_job_is_cancelled()
    {
        using var cts = new CancellationTokenSource();
        await cts.CancelAsync();
        using var content = new MemoryStream(TestDocuments.Word("Some text"));

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            new DocumentTextProcessor().ProcessAsync(new ProcessorFile(Guid.NewGuid(), "a.docx", TestDocuments.Docx, content.Length), content, cts.Token));
    }

    private async Task<T> WithDb<T>(Func<AvenvailDbContext, Task<T>> action)
    {
        using var scope = _factory.Services.CreateScope();
        return await action(scope.ServiceProvider.GetRequiredService<AvenvailDbContext>());
    }
}
