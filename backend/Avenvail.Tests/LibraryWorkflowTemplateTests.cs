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
            ai = new { id },
            notify = new { id = notify },
            camera = new { create = true },
            receipts = new { create = true },
            merchant = new { create = true },
            date = new { create = true },
            total = new { create = true },
            check = new { create = true },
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
            ai = new { id },
            notify = new { id = notify },
            bills = new { create = true },
            payee = new { create = true },
            amount = new { create = true },
            due = new { create = true },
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
    public async Task The_bill_template_says_when_it_cant_find_the_due_date()
    {
        var id = await ConnectionAsync(defaultModel: "llama3.1:8b");
        var notify = await NotifyConnectionAsync();
        var workflow = await ImportAsync("avenvail.ai.bill-reminders", new
        {
            ai = new { id },
            notify = new { id = notify },
            bills = new { create = true },
            payee = new { create = true },
            amount = new { create = true },
            due = new { create = true },
        });
        var payee = $"Gas {Guid.NewGuid():N}"[..11];

        _answers.Enqueue($$"""{"payee":"{{payee}}","amount":52,"dueDate":null}""");
        await UploadDocumentAsync(TestDocuments.Word("Gas company", "Amount due 52.00"), "gas.docx", await FolderIdAsync("Bills"));
        await DrainAsync();

        var sent = RecordingNotifyConnectionType.Sent.Where(s => s.Text.Contains("gas.docx")).Select(s => s.Text).ToList();
        Assert.Equal(["52 due, but Avenvail couldn't find the due date, so there's no reminder for this one. The bill is gas.docx in Avenvail."], sent);
        Assert.Equal("succeeded", Assert.Single(await RunsOfAsync(workflow)).GetProperty("state").GetString());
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
    public async Task The_phone_backup_template_keeps_the_oldest_when_copies_arrive_together()
    {
        var immich = await ImmichConnectionAsync();
        await ImportAsync("avenvail.immich.phone-backup", new { immich = new { id = immich }, camera = new { create = true }, photos = new { create = true } });
        var camera = await FolderIdAsync("Phone camera");

        var first = await UploadDocumentAsync(Pixel, "IMG_0002.png", camera, drain: false);
        var second = await UploadDocumentAsync(Pixel, "IMG_0002 (1).png", camera, drain: false);
        var third = await UploadDocumentAsync(Pixel, "IMG_0002 (2).png", camera, drain: false);
        await DrainAsync();

        Assert.Single(_immichAssets);
        var copies = await WithDbAsync(db => db.Files.Where(f => f.Id == first || f.Id == second || f.Id == third)
            .OrderBy(f => f.CreatedAt).ThenBy(f => f.Id).Select(f => new { f.Id, Trashed = f.TrashedAt != null }).ToListAsync());
        Assert.Equal([false, true, true], copies.Select(c => c.Trashed));
        Assert.StartsWith("Photos/", await FolderPathAsync(copies[0].Id));
    }

    [Fact]
    public async Task The_error_screenshot_template_posts_only_screenshots_that_show_an_error()
    {
        var ocr = await OcrConnectionAsync();
        var chat = await NotifyConnectionAsync(attachments: true);
        var workflow = await ImportAsync("avenvail.ocr.error-screenshots", new { screenshots = new { create = true }, ocr = new { id = ocr }, chat = new { id = chat }, error = new { create = true } });
        var screenshots = await FolderIdAsync("Screenshots");
        var marker = Guid.NewGuid().ToString("N");

        _ocrText = $"Build {marker}\nUnhandled exception: NullReferenceException";
        var broken = await UploadDocumentAsync(Pixel, "pixel.png", screenshots);
        _ocrText = $"Build log {marker}-late\n{string.Concat(Enumerable.Repeat("Compiling module ok\n", 60))}fatal error: linker failed";
        var late = await UploadDocumentAsync(Pixel, "late.png", screenshots);
        _ocrText = "Lunch menu\nSoup of the day";
        var lunch = await UploadDocumentAsync(Pixel, "lunch.png", screenshots);
        _ocrText = $"Private letter {marker}-private\nPayment failed";
        var elsewhere = await UploadDocumentAsync(Pixel, "letter.png");

        Assert.Equal(3, (await RunsOfAsync(workflow)).Count);
        Assert.All(await RunsOfAsync(workflow), r => Assert.Equal("succeeded", r.GetProperty("state").GetString()));
        Assert.Equal(["error"], await TagNamesAsync(broken));
        Assert.Equal(["error"], await TagNamesAsync(late));
        Assert.Empty(await TagNamesAsync(lunch));
        Assert.Empty(await TagNamesAsync(elsewhere));
        var post = Assert.Single(RecordingNotifyConnectionType.Sent, s => s.Text.Contains(marker) && !s.Text.Contains($"{marker}-"));
        Assert.StartsWith("Error screenshot: pixel.png", post.Text);
        Assert.Contains("Unhandled exception", post.Text);
        Assert.Equal("pixel.png", Assert.Single(post.Files).Name);
        Assert.Single(RecordingNotifyConnectionType.Sent, s => s.Text.Contains($"{marker}-late"));
        Assert.DoesNotContain(RecordingNotifyConnectionType.Sent, s => s.Text.Contains("Soup of the day") || s.Text.Contains($"{marker}-private"));
        Assert.Equal(3, await WithDbAsync(db => db.Set<Attachment>().CountAsync(a => a.Name == "OCR text" && (a.FileId == broken || a.FileId == late || a.FileId == lunch))));
    }

    [Fact]
    public async Task Templates_refuse_to_leave_out_the_folder_their_trigger_watches()
    {
        var ocr = await OcrConnectionAsync();
        var chat = await NotifyConnectionAsync(attachments: true);

        var item = await ApiAsync(HttpMethod.Get, "/api/v1/workflow-templates/post-error-screenshots-to-chat");
        var resources = item.GetProperty("resources").EnumerateArray().ToDictionary(r => r.GetProperty("key").GetString()!, r => r.GetProperty("limitsTrigger").GetBoolean());
        Assert.True(resources["screenshots"]);
        Assert.False(resources["chat"]);

        var refused = await ApiAsync(HttpMethod.Post, "/api/v1/workflows/import",
            new { templateId = "avenvail.ocr.error-screenshots", resources = new { ocr = new { id = ocr }, chat = new { id = chat } } }, HttpStatusCode.BadRequest);
        Assert.Equal("template_resource_required", refused.GetProperty("code").GetString());
        Assert.Equal("screenshots", refused.GetProperty("args").GetProperty("key").GetString());

        await ApiAsync(HttpMethod.Post, "/api/v1/workflows/import",
            new { templateId = "avenvail.ocr.error-screenshots", resources = new { screenshots = new { create = true } } }, HttpStatusCode.Created);
    }
}
