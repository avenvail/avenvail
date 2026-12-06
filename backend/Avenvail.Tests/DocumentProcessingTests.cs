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
using Avenvail.Api.Security;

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
        Assert.Equal("ab", FileProcessorJob.Cut("abc", 2));
        Assert.Equal("a", FileProcessorJob.Cut("aé", 2));
        Assert.Equal("a😀", FileProcessorJob.Cut("a😀b", 5));
        Assert.Equal("a", FileProcessorJob.Cut("a😀b", 4));
    }

    private async Task<T> WithDb<T>(Func<AvenvailDbContext, Task<T>> action)
    {
        using var scope = _factory.Services.CreateScope();
        return await action(scope.ServiceProvider.GetRequiredService<AvenvailDbContext>());
    }
}
