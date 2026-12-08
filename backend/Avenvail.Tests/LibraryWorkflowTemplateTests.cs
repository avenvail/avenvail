using System.Net;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Avenvail.Api.FileData;

namespace Avenvail.Tests;

/// <summary>The longer workflow library templates, end to end against the fake AI, OCR, Immich and notification services.</summary>
public sealed partial class AiWorkflowTests
{
    private async Task<Guid> NotifyConnectionAsync(bool attachments = false) =>
        (await ApiAsync(HttpMethod.Post, "/api/v1/connections",
            new { typeId = "example.connections.notify", name = $"Channel {Guid.NewGuid():N}"[..16], settings = new { attachments } }, HttpStatusCode.Created)).GetProperty("id").GetGuid();

    private Task<Guid> FolderIdAsync(string name) => WithDbAsync(db => db.Folders.Where(f => f.Name == name).Select(f => f.Id).SingleAsync());

    private Task<string?> FolderPathAsync(Guid file) => WithDbAsync(async db =>
    {
        var parts = new List<string>();
        for (var id = await db.Files.Where(f => f.Id == file).Select(f => f.FolderId).SingleAsync(); id is not null;)
        {
            var folder = await db.Folders.SingleAsync(f => f.Id == id);
            parts.Insert(0, folder.Name);
            id = folder.ParentId;
        }
        return parts.Count == 0 ? null : string.Join('/', parts);
    });

    private Task<List<string>> TagNamesAsync(Guid file) => WithDbAsync(db => db.FileTags.Where(t => t.FileId == file).Select(t => t.Tag.Name).ToListAsync());

    private async Task<List<JsonElement>> RunsOfAsync(Guid workflow) =>
        [.. (await ApiAsync(HttpMethod.Get, $"/api/v1/workflows/{workflow}/runs")).GetProperty("items").EnumerateArray()];

    [Fact]
    public async Task The_phone_receipt_template_fills_names_files_and_reports_receipts_and_tags_unsure_photos()
    {
        var id = await ConnectionAsync(defaultModel: "qwen2.5vl:7b");
        var notify = await NotifyConnectionAsync();
        var workflow = await ImportAsync("avenvail.ai.phone-receipts", new
        {
            ai = new { id }, notify = new { id = notify }, camera = new { create = true }, receipts = new { create = true },
            merchant = new { create = true }, date = new { create = true }, total = new { create = true }, check = new { create = true },
        });
        var camera = await FolderIdAsync("Phone camera");
        var merchant = $"Bakery {Guid.NewGuid():N}"[..14];

        _answers.Enqueue("""{"answer":"yes","confidence":0.95,"reason":"It lists items and a total."}""");
        _answers.Enqueue($$"""{"merchant":"{{merchant}}","date":"2026-11-30","total":7.4}""");
        var receipt = await UploadDocumentAsync(Pixel, "IMG_4182.png", camera);
        _answers.Enqueue("""{"answer":"unsure","confidence":0.5,"reason":"Too blurry."}""");
        var blurry = await UploadDocumentAsync(Pixel, "IMG_4183.png", camera);
        await UploadDocumentAsync(Pixel, "elsewhere.png");

        Assert.Equal(2, (await RunsOfAsync(workflow)).Count);
        Assert.Equal($"2026-11-30 {merchant} receipt.png", await WithDbAsync(db => db.Files.Where(f => f.Id == receipt).Select(f => f.DisplayName).SingleAsync()));
        Assert.Equal("Receipts/2026", await FolderPathAsync(receipt));
        Assert.Equal(3, await WithDbAsync(db => db.Set<FileField>().CountAsync(f => f.FileId == receipt)));
        Assert.Contains(RecordingNotifyConnectionType.Sent, s => s.Text.Contains($"Saved as 2026-11-30 {merchant} receipt.png in Receipts/2026") && s.Text.Contains("Total 7.4, Nov 30, 2026"));

        Assert.Equal("Phone camera", await FolderPathAsync(blurry));
        Assert.Equal(["check-receipt"], await TagNamesAsync(blurry));
    }

    [Fact]
    public async Task The_bill_template_saves_the_details_tells_you_and_reminds_you_when_its_due()
    {
        var id = await ConnectionAsync(defaultModel: "llama3.1:8b");
        var notify = await NotifyConnectionAsync();
        var workflow = await ImportAsync("avenvail.ai.bill-reminders", new
        {
            ai = new { id }, notify = new { id = notify }, bills = new { create = true },
            payee = new { create = true }, amount = new { create = true }, due = new { create = true },
        });
        var bills = await FolderIdAsync("Bills");
        var soon = $"Power {Guid.NewGuid():N}"[..13];
        var later = $"Water {Guid.NewGuid():N}"[..13];

        _answers.Enqueue($$"""{"payee":"{{soon}}","amount":84.2,"dueDate":"{{DateTime.UtcNow.AddDays(-1):yyyy-MM-dd}}"}""");
        var bill = await UploadDocumentAsync(TestDocuments.Word("Northside Power", "Amount due 84.20"), "power.docx", bills);
        _answers.Enqueue($$"""{"payee":"{{later}}","amount":31,"dueDate":"{{DateTime.UtcNow.AddDays(90):yyyy-MM-dd}}"}""");
        await UploadDocumentAsync(TestDocuments.Word("City Water", "Amount due 31.00"), "water.docx", bills);
        await DrainAsync();

        Assert.Equal(3, await WithDbAsync(db => db.Set<FileField>().CountAsync(f => f.FileId == bill)));
        var sent = RecordingNotifyConnectionType.Sent.Select(s => s.Text).ToList();
        Assert.Contains(sent, s => s.StartsWith("84.2 due ") && s.EndsWith("You'll get a reminder on the due date."));
        Assert.Contains(sent, s => s == $"84.2 is due {DateTime.UtcNow.AddDays(-1):MMM d, yyyy}. The bill is power.docx in Avenvail.");
        Assert.Contains(sent, s => s.StartsWith("31 due "));
        Assert.Contains(sent, s => s.EndsWith("more than 30 days away, so Avenvail can't wait that long to remind you."));
        Assert.All(await RunsOfAsync(workflow), r => Assert.NotEqual("failed", r.GetProperty("state").GetString()));
    }

    [Fact]
    public async Task The_phone_backup_template_uploads_new_photos_to_immich_files_them_and_trashes_copies()
    {
        var immich = await ImmichConnectionAsync();
        var workflow = await ImportAsync("avenvail.immich.phone-backup", new { immich = new { id = immich }, camera = new { create = true }, photos = new { create = true } });
        var camera = await FolderIdAsync("Phone camera");

        var first = await UploadDocumentAsync(Pixel, "IMG_0001.png", camera);
        var copy = await UploadDocumentAsync(Pixel, "IMG_0001 (1).png", camera);

        Assert.All(await RunsOfAsync(workflow), r => Assert.Equal("succeeded", r.GetProperty("state").GetString()));
        Assert.Equal($"Photos/{DateTime.UtcNow:yyyy}/{DateTime.UtcNow:MM}", await FolderPathAsync(first));
        Assert.Equal("Phone", Assert.Single(_immichAlbums).Value.Name);
        Assert.Single(_immichAssets);
        Assert.NotNull(await WithDbAsync(db => db.Files.Where(f => f.Id == copy).Select(f => f.TrashedAt).SingleAsync()));
        Assert.Null(await WithDbAsync(db => db.Files.Where(f => f.Id == first).Select(f => f.TrashedAt).SingleAsync()));
    }

    [Fact]
    public async Task The_error_screenshot_template_posts_only_screenshots_that_show_an_error()
    {
        var ocr = await OcrConnectionAsync();
        var chat = await NotifyConnectionAsync(attachments: true);
        var workflow = await ImportAsync("avenvail.ocr.error-screenshots", new { ocr = new { id = ocr }, chat = new { id = chat }, error = new { create = true } });
        var marker = Guid.NewGuid().ToString("N");

        _ocrText = $"Build {marker}\nUnhandled exception: NullReferenceException";
        var broken = await UploadAsync(png: true);
        _ocrText = "Lunch menu\nSoup of the day";
        var lunch = await UploadAsync(png: true);

        Assert.All(await RunsOfAsync(workflow), r => Assert.Equal("succeeded", r.GetProperty("state").GetString()));
        Assert.Equal(["error"], await TagNamesAsync(broken));
        Assert.Empty(await TagNamesAsync(lunch));
        var post = Assert.Single(RecordingNotifyConnectionType.Sent, s => s.Text.Contains(marker));
        Assert.StartsWith("Error screenshot: pixel.png", post.Text);
        Assert.Contains("Unhandled exception", post.Text);
        Assert.Equal("pixel.png", Assert.Single(post.Files).Name);
        Assert.DoesNotContain(RecordingNotifyConnectionType.Sent, s => s.Text.Contains("Soup of the day"));
        Assert.Equal(2, await WithDbAsync(db => db.Set<Attachment>().CountAsync(a => a.Name == "OCR text" && (a.FileId == broken || a.FileId == lunch))));
    }
}
