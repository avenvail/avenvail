using System.Net;
using System.Text;
using Microsoft.EntityFrameworkCore;

namespace Avenvail.Tests;

/// <summary>The workflow library templates that save new email, set up from the gallery and fed by a mailbox.</summary>
public sealed partial class MailboxTests
{
    private const string Logo = "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAYAAAAfFcSJAAAADUlEQVR42mNk+M9QDwADhgGAWjR9awAAAABJRU5ErkJggg==";

    private async Task<Guid> AddTemplateAsync(string templateId, object resources, object inputs)
    {
        var id = (await ApiAsync(HttpMethod.Post, "/api/v1/workflows/import", new { templateId, resources, inputs }, HttpStatusCode.Created)).GetProperty("id").GetGuid();
        Assert.Empty((await ApiAsync(HttpMethod.Post, $"/api/v1/workflows/{id}/validate")).GetProperty("issues").EnumerateArray());
        await ApiAsync(HttpMethod.Post, $"/api/v1/workflows/{id}/publish");
        await ApiAsync(HttpMethod.Post, $"/api/v1/workflows/{id}/enable");
        return id;
    }

    private async Task<(object Mailbox, object Folder)> TemplateResourcesAsync() => (new { id = await ConnectAsync() }, new { create = true });

    private Task<List<string>> SavedAsync() => WithDb(db => db.Files.AsNoTracking()
        .Select(f => db.Folders.Where(d => d.Id == f.FolderId).Select(d => d.Name).FirstOrDefault() + "/" + f.DisplayName).OrderBy(n => n).ToListAsync());

    private static string Html(string from, string subject, string html) =>
        $"From: {from}\r\nTo: me@example.com\r\nSubject: {subject}\r\nMIME-Version: 1.0\r\nContent-Type: text/html; charset=utf-8\r\n\r\n{html}\r\n";

    private static string HtmlWithALogo(string from, string subject) => $"""
        From: {from}
        To: me@example.com
        Subject: {subject}
        MIME-Version: 1.0
        Content-Type: multipart/related; boundary=related

        --related
        Content-Type: text/html; charset=utf-8

        <p>Amount due: $52.00</p><img src="cid:logo">
        --related
        Content-Type: image/png
        Content-ID: <logo>
        Content-Disposition: inline; filename="logo.png"
        Content-Transfer-Encoding: base64

        {Logo}
        --related--

        """.ReplaceLineEndings("\r\n");

    private static string TwoPdfsAndALogo(string from, string subject)
    {
        static string Pdf(string name, string text) =>
            $"--mixed\r\nContent-Type: application/pdf\r\nContent-Disposition: attachment; filename=\"{name}\"\r\nContent-Transfer-Encoding: base64\r\n\r\n{Convert.ToBase64String(TestDocuments.Pdf(text))}\r\n";
        return $"""
            From: {from}
            To: me@example.com
            Subject: {subject}
            MIME-Version: 1.0
            Content-Type: multipart/mixed; boundary=mixed

            --mixed
            Content-Type: multipart/related; boundary=related

            --related
            Content-Type: text/html; charset=utf-8

            <p>Two statements are attached.</p><img src="cid:logo">
            --related
            Content-Type: image/png
            Content-ID: <logo>
            Content-Disposition: inline; filename="logo.png"
            Content-Transfer-Encoding: base64

            {Logo}
            --related--

            """.ReplaceLineEndings("\r\n") + Pdf("water.pdf", "Water bill") + Pdf("sewer.pdf", "Sewer bill") + "--mixed--\r\n";
    }

    [Fact]
    public async Task The_email_templates_save_a_bill_and_two_pdfs_without_the_promotion_or_the_logo()
    {
        var (mailbox, folder) = await TemplateResourcesAsync();
        await AddTemplateAsync("avenvail.email.save-emails", new { mailbox, emails = folder }, new Dictionary<string, object?>
        {
            ["mailbox-folder"] = "Bills",
            ["from"] = "example.com",
            ["subject"] = "bill",
            ["attachments"] = "without",
        });
        await AddTemplateAsync("avenvail.email.save-pdf-attachments", new { mailbox, bills = folder }, new Dictionary<string, object?> { ["mailbox-folder"] = "Bills" });
        await CheckAsync();

        _box.Add("Your power bill", raw: Html("billing@example.com", "Your power bill", "<h1>Example Power</h1><p>Amount due: <b>$84.20</b></p>"));
        _box.Add("Your gas bill", raw: HtmlWithALogo("billing@example.com", "Your gas bill"));
        _box.Add("Your other bill", from: "billing@other.example", raw: Html("billing@other.example", "Your other bill", "<p>Amount due: $10</p>"));
        _box.Add("20% off this week", raw: Html("billing@example.com", "20% off this week", "<p>Save now</p>"));
        _box.Add("Your water bill", raw: TwoPdfsAndALogo("billing@example.com", "Your water bill"));
        await CheckAsync();
        await CheckAsync();

        Assert.Equal(["Bills/sewer.pdf", "Bills/water.pdf", "Emails/Your gas bill.eml", "Emails/Your power bill.eml"], await SavedAsync());
        var found = await ApiAsync(HttpMethod.Get, "/api/v1/files?q=84.20");
        Assert.Equal("Your power bill.eml", Assert.Single(found.GetProperty("items").EnumerateArray()).GetProperty("name").GetString());
    }

    [Fact]
    public async Task The_save_emails_template_saves_every_new_email_when_the_filters_are_empty()
    {
        var (mailbox, folder) = await TemplateResourcesAsync();
        await AddTemplateAsync("avenvail.email.save-emails", new { mailbox, emails = folder }, new Dictionary<string, object?> { ["mailbox-folder"] = "Bills" });
        _box.Add("Before");
        await CheckAsync();
        var raw = TwoPdfsAndALogo("ada@example.org", "Statements");
        _box.Add("Statements", from: "ada@example.org", raw: raw);
        _box.Add("Hello");
        await CheckAsync();

        Assert.Equal(["Emails/Hello.eml", "Emails/Statements.eml"], await SavedAsync());
        Assert.Equal(Encoding.UTF8.GetByteCount(raw), await WithDb(db => db.Files.Where(f => f.DisplayName == "Statements.eml").Select(f => f.Size).SingleAsync()));
    }

    [Fact]
    public async Task The_email_templates_need_a_mailbox_and_its_folder()
    {
        var needsFolder = await ApiAsync(HttpMethod.Post, "/api/v1/workflows/import",
            new { templateId = "avenvail.email.save-pdf-attachments", resources = new { mailbox = new { id = await ConnectAsync() } } }, HttpStatusCode.BadRequest);
        var needsMailbox = await ApiAsync(HttpMethod.Post, "/api/v1/workflows/import",
            new { templateId = "avenvail.email.save-pdf-attachments", inputs = new Dictionary<string, object?> { ["mailbox-folder"] = "Bills" } }, HttpStatusCode.BadRequest);

        Assert.Equal("template_input_invalid", needsFolder.GetProperty("code").GetString());
        Assert.Equal("template_resource_required", needsMailbox.GetProperty("code").GetString());
    }
}
